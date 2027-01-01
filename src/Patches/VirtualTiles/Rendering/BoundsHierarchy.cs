using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using ADOFAI;
using UnityEngine;
using static Potato.Scalar;

namespace Potato;

internal sealed partial class VirtualFloorStore
{
    internal bool SimpleBounds
    {
        get
        {
            if (!applied || runs.Count == 0 || holds.Count != 0 || regions.Count != 0 || descriptors.Count != 0) return false;
            int index = runs[0].Animation;
            if (animations.Count > 1)
                foreach (var run in runs)
                    if (run.Animation != index) return false;
            var anim = animations[index];
            return anim.In is TrackAnimationType.None or TrackAnimationType.Fade &&
                anim.Out is TrackAnimationType2.None or TrackAnimationType2.Fade && anim.Ahead >= 0 && anim.Behind >= 0;
        }
    }

    internal void RenderBounds(int first, int end, out Bounds box, out double earliest, out double latest)
    {
        if (editing && leaves != null) EditorBounds(first, end, out box);
        else
        {
            float left = x[first], right = left, bottom = y[first], top = bottom;
            for (int i = first + 1; i < end; i++)
            {
                float px = x[i], py = y[i];
                if (px < left) left = px;
                if (px > right) right = px;
                if (py < bottom) bottom = py;
                if (py > top) top = py;
            }
            float scale = 1, size = 1;
            int run = runIndex[first / Block];
            while (run + 1 < runs.Count && runs[run + 1].First <= first) run++;
            for (; run < runs.Count && runs[run].First < end; run++)
            {
                var a = runs[run];
                scale = Math.Max(scale, Math.Abs(a.Scale));
                size = Math.Max(size, Math.Max(Math.Abs(a.Length), Math.Abs(a.Width)));
            }
            float pad = 8 * tileSize * scale * size;
            box = default;
            box.SetMinMax(new Vector3(left - pad, bottom - pad, -pad), new Vector3(right + pad, top + pad, pad));
        }
        RenderWindow(first, end, out earliest, out latest);
    }

    // Same speed + same animation => monotone entry times and constant fade duration.
    internal void RenderWindow(int first, int end, out double earliest, out double latest)
    {
        earliest = double.NegativeInfinity;
        latest = double.PositiveInfinity;
        var anim = animations[runs[0].Animation];
        bool arrival = anim.In == TrackAnimationType.Fade, departure = anim.Out == TrackAnimationType2.Fade;
        // A departure before its arrival leaves the tile visible at any time.
        if (!arrival && !departure || arrival && departure && anim.Ahead + anim.Behind < 0) return;
        if (arrival) earliest = double.PositiveInfinity;
        if (departure) latest = double.NegativeInfinity;
        while (first < end)
        {
            int start = first++;
            float speedAtStart = speed[start];
            while (first < end && speed[first] == speedAtStart) first++;
            if (arrival) earliest = Math.Min(earliest, Times(start, anim).Appear);
            if (departure)
            {
                var t = Times(first - 1, anim);
                // The tween starts on the first frame after its threshold, so it can end late.
                latest = Math.Max(latest, t.Disappear + (t.OutDuration + .5) * songPitch);
            }
        }
    }
}

internal static class VirtualRenderLimits
{
    internal const int Priority = 256, Nodes = 4096, Samples = 8192, Bodies = 2048, Leaves = 1024;
    internal const int Vertices = 524288, Indices = 2097152, Draws = Bodies * 3 + 2;
}

// Coordinates are normalized to the active camera's viewport.
internal sealed class OverdrawBudgetGrid
{
    internal const int Columns = 32, Rows = 18, Depth = 8;
    private readonly byte[] bins = new byte[Columns * Rows];
    private double visibleCoverage;
    internal double Coverage { get; private set; }
    internal int BodiesSubmitted { get; private set; }
    internal int BodiesCulledByOverdraw { get; private set; }
    internal bool LodEngaged => BodiesCulledByOverdraw != 0;

    internal void Reset()
    {
        Array.Clear(bins, 0, bins.Length);
        visibleCoverage = Coverage = BodiesSubmitted = BodiesCulledByOverdraw = 0;
    }

    internal bool Admit(in Rect rect, bool priority = false, int passes = 1)
    {
        if (BodiesSubmitted >= VirtualRenderLimits.Bodies) return false;
        if (!priority)
        {
            float left = Math.Max(0, rect.xMin), right = Math.Min(1, rect.xMax);
            float bottom = Math.Max(0, rect.yMin), top = Math.Min(1, rect.yMax);
            if (!(right > left && top > bottom) || passes <= 0) return false;
            int x0 = Math.Min(Columns - 1, (int)(left * Columns));
            int x1 = Math.Min(Columns - 1, (int)(right * Columns));
            int y0 = Math.Min(Rows - 1, (int)(bottom * Rows));
            int y1 = Math.Min(Rows - 1, (int)(top * Rows));
            double next = Coverage + (double)(right - left) * (top - bottom) * passes;
            if (next > 4) return Reject();
            for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
                if (bins[y * Columns + x] >= Depth) return Reject();
            for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
                bins[y * Columns + x]++;
            Coverage = next;
        }
        BodiesSubmitted++;
        return true;
    }

    // A large translucent halo is not an occluder. Limit coincident subpixel
    // marks, not the number of distinct, readable floors touching one coarse bin.
    internal bool AdmitFloor(in Rect rect, bool priority, int width, int height)
    {
        if (priority || rect.width * width < 2 && rect.height * height < 2) return Admit(rect, priority);
        // Keep an absolute fill budget for dense piles of large, overlapping floors.
        double next = visibleCoverage + (double)rect.width * rect.height;
        if (next > 64) return Reject();
        visibleCoverage = next;
        return Admit(rect, true);
    }

    private bool Reject()
    {
        BodiesCulledByOverdraw++;
        return false;
    }
}

internal sealed class FrustumCull
{
    private struct PlaneData { internal double X, Y, Z, W, Eps, NegEps, L1; }
    private PlaneData p0, p1, p2, p3, p4, p5;
    private Matrix4x4 vp;
    private float a00, a01, a02, a10, a11, a12, a30, a31, a32, absT, orthoScale, orthoPad;
    private bool ortho, planar, aligned;

    internal void Set(in Matrix4x4 projectionView)
    {
        vp = projectionView;
        var r3 = vp.GetRow(3);
        var r0 = vp.GetRow(0);
        var r1 = vp.GetRow(1);
        var r2 = vp.GetRow(2);
        p0 = Make(r3 + r0); p1 = Make(r3 - r0);
        p2 = Make(r3 + r1); p3 = Make(r3 - r1);
        p4 = Make(r3 + r2); p5 = Make(r3 - r2);
        a00 = Abs(vp.m00); a01 = Abs(vp.m01); a02 = Abs(vp.m02);
        a10 = Abs(vp.m10); a11 = Abs(vp.m11); a12 = Abs(vp.m12);
        a30 = Abs(vp.m30); a31 = Abs(vp.m31); a32 = Abs(vp.m32);
        absT = Abs(vp.m03) + Abs(vp.m13);
        ortho = a30 == 0f && a31 == 0f && a32 == 0f && vp.m33 > 0f;
        orthoScale = ortho ? .5f / vp.m33 : 0f;
        orthoPad = ortho ? 1.2e-7f + 4.8e-7f * orthoScale * absT : 0f;
        planar = ortho && vp.m02 == 0f && vp.m12 == 0f && vp.m20 == 0f && vp.m21 == 0f;
        aligned = planar && vp.m01 == 0f && vp.m10 == 0f && vp.m00 > 0f && vp.m11 > 0f && vp.m22 < 0f;

        static PlaneData Make(Vector4 p)
        {
            double eps = 1e-5 * (1 + Abs(p.w));
            return new PlaneData
            {
                X = p.x, Y = p.y, Z = p.z, W = p.w,
                Eps = eps, NegEps = -eps,
                L1 = (double)Abs(p.x) + Abs(p.y) + Abs(p.z)
            };
        }
    }

    internal bool Outside(in Vector3 min, in Vector3 max)
    {
        if (planar && float.IsFinite(min.x + min.y + min.z + max.x + max.y + max.z))
        {
            if (aligned)
                return p0.X * max.x + p0.W < p0.NegEps || p1.X * min.x + p1.W < p1.NegEps ||
                    p2.Y * max.y + p2.W < p2.NegEps || p3.Y * min.y + p3.W < p3.NegEps ||
                    p4.Z * min.z + p4.W < p4.NegEps || p5.Z * max.z + p5.W < p5.NegEps;
            return Out2(in p0, min.x, max.x, min.y, max.y) || Out2(in p1, min.x, max.x, min.y, max.y) ||
                Out2(in p2, min.x, max.x, min.y, max.y) || Out2(in p3, min.x, max.x, min.y, max.y) ||
                p4.Z * (p4.Z < 0 ? min.z : max.z) + p4.W < p4.NegEps ||
                p5.Z * (p5.Z < 0 ? min.z : max.z) + p5.W < p5.NegEps;
        }
        return Out(in p0, in min, in max) || Out(in p1, in min, in max) ||
            Out(in p2, in min, in max) || Out(in p3, in min, in max) ||
            Out(in p4, in min, in max) || Out(in p5, in min, in max);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Out(in PlaneData p, in Vector3 min, in Vector3 max) =>
        p.X * (p.X < 0 ? min.x : max.x) + p.Y * (p.Y < 0 ? min.y : max.y) + p.Z * (p.Z < 0 ? min.z : max.z) + p.W < p.NegEps;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Out2(in PlaneData p, float minX, float maxX, float minY, float maxY) =>
        p.X * (p.X < 0 ? minX : maxX) + p.Y * (p.Y < 0 ? minY : maxY) + p.W < p.NegEps;

    // True only where Project is true for any box with this center.
    internal bool Contains(in Vector3 c)
    {
        float x = c.x, y = c.y, z = c.z;
        if (planar && float.IsFinite(x + y + z))
        {
            if (aligned)
                return p0.X * x + p0.W > p0.Eps && p1.X * x + p1.W > p1.Eps &&
                    p2.Y * y + p2.W > p2.Eps && p3.Y * y + p3.W > p3.Eps &&
                    p4.Z * z + p4.W > p4.Eps && p5.Z * z + p5.W > p5.Eps;
            return p0.X * x + p0.Y * y + p0.W > p0.Eps && p1.X * x + p1.Y * y + p1.W > p1.Eps &&
                p2.X * x + p2.Y * y + p2.W > p2.Eps && p3.X * x + p3.Y * y + p3.W > p3.Eps &&
                p4.Z * z + p4.W > p4.Eps && p5.Z * z + p5.W > p5.Eps;
        }
        return In(in p0, x, y, z) && In(in p1, x, y, z) && In(in p2, x, y, z) &&
            In(in p3, x, y, z) && In(in p4, x, y, z) && In(in p5, x, y, z);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool In(in PlaneData p, float x, float y, float z) =>
        p.X * x + p.Y * y + p.Z * z + p.W > p.Eps;

    // Points at z = 0 whose cube of this reach is not Outside.
    internal int Near(float[] x, float[] y, int first, int end, float reach, Span<int> ids)
    {
        double px0 = p0.X, py0 = p0.Y, pw0 = p0.W + p0.L1 * reach + p0.Eps;
        double px1 = p1.X, py1 = p1.Y, pw1 = p1.W + p1.L1 * reach + p1.Eps;
        double px2 = p2.X, py2 = p2.Y, pw2 = p2.W + p2.L1 * reach + p2.Eps;
        double px3 = p3.X, py3 = p3.Y, pw3 = p3.W + p3.L1 * reach + p3.Eps;
        double px4 = p4.X, py4 = p4.Y, pw4 = p4.W + p4.L1 * reach + p4.Eps;
        double px5 = p5.X, py5 = p5.Y, pw5 = p5.W + p5.L1 * reach + p5.Eps;
        int n = 0;
        if (planar && pw4 >= 0 && pw5 >= 0)
        {
            if (aligned)
            {
                for (int id = first; id < end; id++)
                {
                    double u = x[id], v = y[id];
                    if (px0 * u + pw0 < 0 || px1 * u + pw1 < 0 || py2 * v + pw2 < 0 || py3 * v + pw3 < 0) continue;
                    ids[n++] = id;
                }
                return n;
            }
            for (int id = first; id < end; id++)
            {
                double u = x[id], v = y[id];
                if (px0 * u + py0 * v + pw0 < 0 || px1 * u + py1 * v + pw1 < 0 ||
                    px2 * u + py2 * v + pw2 < 0 || px3 * u + py3 * v + pw3 < 0) continue;
                ids[n++] = id;
            }
            return n;
        }
        for (int id = first; id < end; id++)
        {
            double u = x[id], v = y[id];
            if (px0 * u + py0 * v + pw0 < 0 || px1 * u + py1 * v + pw1 < 0 ||
                px2 * u + py2 * v + pw2 < 0 || px3 * u + py3 * v + pw3 < 0 ||
                px4 * u + py4 * v + pw4 < 0 || px5 * u + py5 * v + pw5 < 0) continue;
            ids[n++] = id;
        }
        return n;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool Project(in Bounds box, out Rect rect, bool tested = false) =>
        Project(box.center, box.extents, out rect, tested);

    // Interval division encloses all eight perspective projections, including tilted cameras.
    internal bool Project(in Vector3 c, in Vector3 e, out Rect rect, bool tested = false)
    {
        rect = default;
        if (ortho)
        {
            if (!tested)
            {
                float minX = c.x - e.x, maxX = c.x + e.x;
                float minY = c.y - e.y, maxY = c.y + e.y;
                float minZ = c.z - e.z, maxZ = c.z + e.z;
                if (float.IsFinite(minX + maxX + minY + maxY + minZ + maxZ))
                {
                    if (aligned)
                    {
                        if (p0.X * maxX + p0.W < p0.NegEps || p1.X * minX + p1.W < p1.NegEps ||
                            p2.Y * maxY + p2.W < p2.NegEps || p3.Y * minY + p3.W < p3.NegEps ||
                            p4.Z * minZ + p4.W < p4.NegEps || p5.Z * maxZ + p5.W < p5.NegEps) return false;
                        return ProjectOrtho(in c, in e, out rect);
                    }
                    if (planar)
                    {
                        if (Out2(in p0, minX, maxX, minY, maxY) || Out2(in p1, minX, maxX, minY, maxY) ||
                            Out2(in p2, minX, maxX, minY, maxY) || Out2(in p3, minX, maxX, minY, maxY) ||
                            p4.Z * (p4.Z < 0 ? minZ : maxZ) + p4.W < p4.NegEps ||
                            p5.Z * (p5.Z < 0 ? minZ : maxZ) + p5.W < p5.NegEps) return false;
                        return ProjectOrtho(in c, in e, out rect);
                    }
                }
            }
            else if (float.IsFinite(c.x + c.y + c.z + e.x + e.y + e.z))
                return ProjectOrtho(in c, in e, out rect);
        }
        if (!tested && Outside(c - e, c + e)) return false;
        float w = vp.m30 * c.x + vp.m31 * c.y + vp.m32 * c.z + vp.m33;
        float dw = a30 * e.x + a31 * e.y + a32 * e.z;
        if (!(w > dw))
        {
            rect = new Rect(0, 0, 1, 1);
            return true;
        }
        float near = .5f / (w - dw), far = .5f / (w + dw);
        float cx = vp.m00 * c.x + vp.m01 * c.y + vp.m02 * c.z + vp.m03;
        float cy = vp.m10 * c.x + vp.m11 * c.y + vp.m12 * c.z + vp.m13;
        float dx = a00 * e.x + a01 * e.y + a02 * e.z;
        float dy = a10 * e.x + a11 * e.y + a12 * e.z;
        // Outward rounding keeps points and subpixel spans visible when both edges round to one float.
        // Account for cancellation between world coordinates and camera translation.
        float pad = 1.2e-7f + 4.8e-7f * near * absT;
        float left = .5f + (cx - dx) * (cx < dx ? near : far) - pad;
        float right = .5f + (cx + dx) * (cx > -dx ? near : far) + pad;
        if (!(right > 0f && left < 1f && right > left)) return false;
        float bottom = .5f + (cy - dy) * (cy < dy ? near : far) - pad;
        float top = .5f + (cy + dy) * (cy > -dy ? near : far) + pad;
        if (!(top > 0f && bottom < 1f && top > bottom)) return false;
        if (left < 0f) left = 0f; if (right > 1f) right = 1f;
        if (bottom < 0f) bottom = 0f; if (top > 1f) top = 1f;
        rect = new Rect(left, bottom, right - left, top - bottom);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool ProjectOrtho(in Vector3 c, in Vector3 e, out Rect rect)
    {
        float cx, cy, dx, dy;
        if (aligned)
        {
            cx = vp.m00 * c.x + vp.m03; dx = a00 * e.x;
            float left = .5f + (cx - dx) * orthoScale - orthoPad;
            float right = .5f + (cx + dx) * orthoScale + orthoPad;
            if (!(right > 0f && left < 1f && right > left)) { rect = default; return false; }
            cy = vp.m11 * c.y + vp.m13; dy = a11 * e.y;
            float bottom = .5f + (cy - dy) * orthoScale - orthoPad;
            float top = .5f + (cy + dy) * orthoScale + orthoPad;
            if (!(top > 0f && bottom < 1f && top > bottom)) { rect = default; return false; }
            if (left < 0f) left = 0f; if (right > 1f) right = 1f;
            if (bottom < 0f) bottom = 0f; if (top > 1f) top = 1f;
            rect = new Rect(left, bottom, right - left, top - bottom);
            return true;
        }
        if (planar)
        {
            cx = vp.m00 * c.x + vp.m01 * c.y + vp.m03; dx = a00 * e.x + a01 * e.y;
            cy = vp.m10 * c.x + vp.m11 * c.y + vp.m13; dy = a10 * e.x + a11 * e.y;
        }
        else
        {
            cx = vp.m00 * c.x + vp.m01 * c.y + vp.m02 * c.z + vp.m03; dx = a00 * e.x + a01 * e.y + a02 * e.z;
            cy = vp.m10 * c.x + vp.m11 * c.y + vp.m12 * c.z + vp.m13; dy = a10 * e.x + a11 * e.y + a12 * e.z;
        }
        float l = .5f + (cx - dx) * orthoScale - orthoPad;
        float r = .5f + (cx + dx) * orthoScale + orthoPad;
        if (!(r > 0f && l < 1f && r > l)) { rect = default; return false; }
        float b = .5f + (cy - dy) * orthoScale - orthoPad;
        float t = .5f + (cy + dy) * orthoScale + orthoPad;
        if (!(t > 0f && b < 1f && t > b)) { rect = default; return false; }
        if (l < 0f) l = 0f; if (r > 1f) r = 1f;
        if (b < 0f) b = 0f; if (t > 1f) t = 1f;
        rect = new Rect(l, b, r - l, t - b);
        return true;
    }

    internal bool Visible(in Vector3 c, in Vector3 e)
    {
        if (planar)
        {
            float minX = c.x - e.x, maxX = c.x + e.x;
            float minY = c.y - e.y, maxY = c.y + e.y;
            float minZ = c.z - e.z, maxZ = c.z + e.z;
            if (float.IsFinite(minX + maxX + minY + maxY + minZ + maxZ))
            {
                if (aligned)
                {
                    if (p0.X * maxX + p0.W < p0.NegEps || p1.X * minX + p1.W < p1.NegEps ||
                        p2.Y * maxY + p2.W < p2.NegEps || p3.Y * minY + p3.W < p3.NegEps ||
                        p4.Z * minZ + p4.W < p4.NegEps || p5.Z * maxZ + p5.W < p5.NegEps) return false;
                    float cx = vp.m00 * c.x + vp.m03, dx = a00 * e.x;
                    float l = .5f + (cx - dx) * orthoScale - orthoPad, r = .5f + (cx + dx) * orthoScale + orthoPad;
                    if (!(r > 0f && l < 1f && r > l)) return false;
                    float cy = vp.m11 * c.y + vp.m13, dy = a11 * e.y;
                    float b = .5f + (cy - dy) * orthoScale - orthoPad, t = .5f + (cy + dy) * orthoScale + orthoPad;
                    return t > 0f && b < 1f && t > b;
                }
                if (Out2(in p0, minX, maxX, minY, maxY) || Out2(in p1, minX, maxX, minY, maxY) ||
                    Out2(in p2, minX, maxX, minY, maxY) || Out2(in p3, minX, maxX, minY, maxY) ||
                    p4.Z * (p4.Z < 0 ? minZ : maxZ) + p4.W < p4.NegEps ||
                    p5.Z * (p5.Z < 0 ? minZ : maxZ) + p5.W < p5.NegEps) return false;
                float px = vp.m00 * c.x + vp.m01 * c.y + vp.m03, pdx = a00 * e.x + a01 * e.y;
                float pl = .5f + (px - pdx) * orthoScale - orthoPad, pr = .5f + (px + pdx) * orthoScale + orthoPad;
                if (!(pr > 0f && pl < 1f && pr > pl)) return false;
                float py = vp.m10 * c.x + vp.m11 * c.y + vp.m13, pdy = a10 * e.x + a11 * e.y;
                float pb = .5f + (py - pdy) * orthoScale - orthoPad, pt = .5f + (py + pdy) * orthoScale + orthoPad;
                return pt > 0f && pb < 1f && pt > pb;
            }
        }
        return Project(in c, in e, out _);
    }
}

internal sealed class BoundsHierarchy
{
    internal const int LeafSize = 256;
    internal delegate void ReadBounds(int first, int end, out Bounds swept, out double earliest, out double latest);

    private struct Node
    {
        internal Vector3 Min, Max;
        internal double Earliest, Latest;
        internal int First, End, Right, Skip;
    }

    private struct Candidate
    {
        internal int Index;
        internal float Score;
        internal bool Before(in Candidate other) =>
            Score > other.Score || Score == other.Score && Index < other.Index;
    }

    private Node[] nodes;
    private Vector3 previewDelta;
    private Candidate[] heap;
    internal bool FullDetail;
    private readonly int[] mandatory = new int[VirtualRenderLimits.Priority * 2];
    internal readonly FrustumCull Frustum = new();
    internal readonly int[] PriorityIds = new int[VirtualRenderLimits.Priority];
    private readonly (int First, int End)[] probed = new (int, int)[VirtualRenderLimits.Leaves + 1];
    private int probeCount, replay;
    private int focus, queued, priorityCount, priorityCursor, first, end, left, right;
    private double time;
    internal int NodeCount => nodes.Length;
    internal int RefitLeaves { get; private set; }
    internal int RefitParents { get; private set; }
    internal int NodesVisited { get; private set; }
    internal int Samples { get; private set; }
    internal bool LodEngaged { get; private set; }

    internal BoundsHierarchy(VirtualFloorStore store) : this(store.Count,
        store.SimpleBounds ? store.RenderBounds : store.GetBounds, true) { }

    internal void Retime(VirtualFloorStore store)
    {
        for (int i = nodes.Length - 1; i >= 0; i--)
        {
            ref var n = ref nodes[i];
            if (n.Right == 0) store.RenderWindow(n.First, n.End, out n.Earliest, out n.Latest);
            else
            {
                n.Earliest = Math.Min(nodes[i + 1].Earliest, nodes[n.Right].Earliest);
                n.Latest = Math.Max(nodes[i + 1].Latest, nodes[n.Right].Latest);
            }
        }
    }

    internal BoundsHierarchy(int count, ReadBounds read, bool parallel = false)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        int leaves = (int)((count + (long)LeafSize - 1) / LeafSize);
        // A heap frontier contains at most one ancestor per leaf.
        heap = new Candidate[Math.Max(1, leaves)];
        nodes = new Node[Math.Max(0, leaves * 2 - 1)];
        if (leaves != 0) Build(0, 0, count, leaves, read, parallel);
    }

    // Preorder: the left child always follows its parent; only the right index needs storing.
    private void Build(int index, int start, int stop, int leaves, ReadBounds read, bool parallel)
    {
        ref var n = ref nodes[index];
        n.Skip = index + 2 * leaves - 1;
        n.First = start;
        n.End = stop;
        if (leaves == 1)
        {
            read(start, stop, out var b, out n.Earliest, out n.Latest);
            n.Min = b.min;
            n.Max = b.max;
            var size = b.size;
            if (!float.IsFinite(size.x + size.y + size.z) || !float.IsFinite(b.center.x) ||
                !float.IsFinite(b.center.y) || !float.IsFinite(b.center.z))
            {
                n.Min = Vector3.negativeInfinity;
                n.Max = Vector3.positiveInfinity;
            }
            return;
        }
        int split = start + leaves / 2 * LeafSize;
        n.Right = index + 2 * (leaves / 2);
        int right = n.Right;
        // The store only reads its compiled floors here.
        if (parallel && leaves > 256)
            Parallel.Invoke(() => Build(index + 1, start, split, leaves / 2, read, true),
                () => Build(right, split, stop, leaves - leaves / 2, read, true));
        else
        {
            Build(index + 1, start, split, leaves / 2, read, false);
            Build(right, split, stop, leaves - leaves / 2, read, false);
        }
        Merge(index);
    }

    private void Merge(int index)
    {
        ref var n = ref nodes[index];
        ref var a = ref nodes[index + 1];
        ref var b2 = ref nodes[n.Right];
        n.Min = b2.End == 0 ? a.Min : Vector3.Min(a.Min, b2.Min);
        n.Max = b2.End == 0 ? a.Max : Vector3.Max(a.Max, b2.Max);
        n.Earliest = Math.Min(a.Earliest, b2.Earliest);
        n.Latest = Math.Max(a.Latest, b2.Latest);
    }

    // Reserve a complete tree so a splice at the tail never repartitions earlier leaves.
    internal BoundsHierarchy(IEditorDocument document)
    {
        nodes = Array.Empty<Node>();
        Refit(document, 0, document.Count);
    }

    internal void Refit(IEditorDocument document, int from, int to)
    {
        RefitLeaves = RefitParents = 0;
        int old = nodes.Length == 0 ? 0 : nodes[0].End;
        int count = document.Count, leaves = (nodes.Length + 1) / 2;
        if (old != count)
        {
            from = Math.Min(from, Math.Min(old, count));
            to = Math.Max(old, count);
        }
        if (leaves == 0 || count > (long)leaves * LeafSize)
        {
            int capacity = Math.Max(1, leaves);
            while ((long)capacity * LeafSize < count) capacity *= 2;
            var grown = new Node[2 * capacity - 1];
            heap = new Candidate[capacity];
            if (leaves != 0)
            {
                int shift = 0;
                for (int c = capacity; c > leaves; c /= 2) shift++;
                Array.Copy(nodes, 0, grown, shift, nodes.Length);
                for (int i = shift; i < shift + nodes.Length; i++)
                {
                    if (grown[i].Right != 0) grown[i].Right += shift;
                    grown[i].Skip += shift;
                }
            }
            leaves = capacity;
            nodes = grown;
        }
        if (from < to) Refit(document, 0, 0, leaves, from, to);
    }

    private void Refit(IEditorDocument doc, int index, int start, int leaves, int from, int to)
    {
        long limit = start + (long)leaves * LeafSize;
        ref var n = ref nodes[index];
        n.Skip = index + 2 * leaves - 1;
        // A partially regrown branch can still contain siblings from before the shrink.
        if (start >= doc.Count) { n.End = 0; return; }
        if (limit <= from || start >= to) return;
        n.First = start;
        n.End = (int)Math.Min(limit, doc.Count);
        n.Earliest = double.NegativeInfinity;
        n.Latest = double.PositiveInfinity;
        if (leaves == 1)
        {
            RefitLeaves++;
            doc.LeafBounds(start, n.End, out Bounds b);
            // Boundary-crossing holds and offset connectors must survive even if both ends are offscreen.
            if (start > 0)
            {
                doc.ReadEditor(start - 1, LevelEventType.None, out var before);
                b.Encapsulate(before.Pose.Position);
            }
            if (n.End < doc.Count)
            {
                doc.ReadEditor(n.End, LevelEventType.None, out var after);
                b.Encapsulate(after.Pose.Position);
            }
            n.Min = b.min;
            n.Max = b.max;
            return;
        }
        RefitParents++;
        n.Right = index + leaves;
        Refit(doc, index + 1, start, leaves / 2, from, to);
        Refit(doc, n.Right, start + leaves / 2 * LeafSize, leaves / 2, from, to);
        Merge(index);
    }

    // Preorder escape indices are a resumable stack. Queries never touch the draw heap or its budgets.
    internal struct Query
    {
        private readonly Node[] source;
        private readonly Rect box;
        private int index, cursor, stop;

        internal Query(BoundsHierarchy tree, Rect bounds)
        {
            source = tree.nodes;
            box = bounds;
            index = cursor = stop = 0;
        }

        internal bool Next(out int id) => Next(out id, long.MaxValue);

        internal bool Next(out int id, long deadline)
        {
            while (cursor == stop)
            {
                if (index >= source.Length) { id = -1; return false; }
                if (deadline != long.MaxValue && System.Diagnostics.Stopwatch.GetTimestamp() >= deadline)
                {
                    id = -1;
                    return true;
                }
                ref var node = ref source[index];
                if (node.End == 0 || node.Min.x > box.xMax || node.Min.y > box.yMax ||
                    node.Max.x < box.xMin || node.Max.y < box.yMin)
                {
                    index = Math.Max(index + 1, node.Skip);
                    continue;
                }
                index++;
                if (node.Right != 0) continue;
                cursor = node.First;
                stop = node.End;
            }
            id = cursor++;
            return true;
        }
    }

    internal Query Point(Vector2 point) => new(this, new Rect(point, Vector2.zero));
    internal Query Rectangle(Rect bounds) => new(this, bounds);
    internal void Preview(Vector3 delta) => previewDelta = delta;

    internal void Begin(in Matrix4x4 vp, double songTime, int focusId, int priorities = 0)
    {
        Frustum.Set(vp);
        focus = focusId;
        time = songTime;
        queued = probeCount = replay = priorityCount = priorityCursor = NodesVisited = Samples = 0;
        first = end = left = right = 0;
        sparse = false;
        leafWord = -1;
        LodEngaged = false;
        Array.Clear(mandatory, 0, mandatory.Length);
        if (nodes.Length == 0) return;
        Prioritize(priorities);
        Push(0);
    }

    internal bool ProbeLeaf(out int start, out int stop)
    {
        if (!NextLeaf(out start, out stop)) return false;
        probed[probeCount++] = (start, stop);
        return true;
    }

    // Forgets a probed leaf that is drawn as a whole. The others keep their order.
    internal void Drop(int start)
    {
        int i = 0;
        while (i < probeCount && probed[i].First != start) i++;
        if (i == probeCount) return;
        Array.Copy(probed, i + 1, probed, i, --probeCount - i);
    }

    // Packing only consumes leaves. A failed probe can replay them and continue the same heap.
    internal bool Resume(int focusId, int priorities)
    {
        if (focusId != focus || nodes.Length == 0) return false;
        Prioritize(priorities);
        return true;
    }

    private void Prioritize(int priorities)
    {
        if ((uint)priorities > PriorityIds.Length) throw new ArgumentOutOfRangeException(nameof(priorities));
        for (int i = 0; i < priorities; i++)
        {
            int id = PriorityIds[i];
            if ((uint)id >= nodes[0].End) continue;
            ref int slot = ref Find(id);
            if (slot != 0) continue;
            slot = id + 1;
            PriorityIds[priorityCount++] = id;
        }
    }

    private ref int Find(int id)
    {
        int mask = mandatory.Length - 1, slot = id & mask;
        while (mandatory[slot] != 0 && mandatory[slot] != id + 1) slot = (slot + 1) & mask;
        return ref mandatory[slot];
    }

    private uint[] wanted = Array.Empty<uint>();
    private bool sparse;
    private int leafWord = -1, leafFirst;
    internal ReadOnlySpan<(int First, int End)> Probed => probed.AsSpan(0, probeCount);

    // One bit for each floor of the probed leaves. The caller fills it, and Next then leaves out the floors without one.
    internal uint[] Want()
    {
        if (wanted.Length < probeCount * (LeafSize / 32)) wanted = new uint[probed.Length * (LeafSize / 32)];
        sparse = true;
        return wanted;
    }

    private bool Wanted(int leaf)
    {
        uint any = 0;
        for (int i = leaf * (LeafSize / 32), end = i + LeafSize / 32; i < end; i++) any |= wanted[i];
        return any != 0;
    }

    internal bool Next(out int id, out bool priority)
    {
        priority = priorityCursor < priorityCount;
        if (priority)
        {
            id = PriorityIds[priorityCursor++];
            Samples++;
            return true;
        }
        while (FullDetail || Samples < VirtualRenderLimits.Samples)
        {
            while (left > first || right < end)
            {
                id = left > first && (right >= end || focus - (left - 1) <= right - focus) ? --left : right++;
                if (leafWord >= 0 && (wanted[leafWord + (id - leafFirst >> 5)] >> (id - leafFirst & 31) & 1) == 0) continue;
                if (priorityCount > 0 && Find(id) != 0) continue;
                Samples++;
                return true;
            }
            leafWord = -1;
            if (replay < probeCount)
            {
                if (sparse && !Wanted(replay)) { replay++; continue; }
                if (sparse) leafWord = replay * (LeafSize / 32);
                (first, end) = probed[replay++];
                leafFirst = first;
            }
            else if (NextLeaf(out int start, out int stop)) { first = start; end = stop; }
            else break;
            left = right = Math.Max(first, Math.Min(end, focus));
        }
        LodEngaged |= queued != 0 || replay < probeCount || left > first || right < end;
        id = -1;
        return false;
    }

    private bool NextLeaf(out int start, out int stop)
    {
        while (queued > 0)
        {
            int index = Pop();
            ref var n = ref nodes[index];
            if (n.Right == 0)
            {
                start = n.First;
                stop = n.End;
                return true;
            }
            Push(index + 1);
            Push(n.Right);
        }
        start = stop = 0;
        return false;
    }

    private void Push(int index)
    {
        if (!FullDetail && NodesVisited == VirtualRenderLimits.Nodes) { LodEngaged = true; return; }
        NodesVisited++;
        ref var n = ref nodes[index];
        if (n.End == 0 || time < n.Earliest || time > n.Latest) return;
        var size = n.Max - n.Min;
        var rect = new Rect(0, 0, 1, 1);
        if (float.IsFinite(size.x + size.y + size.z))
        {
            // Cull against the original endpoints. Center/extents can lose the low bits at large positions.
            // A drag can leave a connector crossing the screen with both endpoints outside.
            if (Frustum.Outside(n.Min, n.Max) && (previewDelta == Vector3.zero ||
                Frustum.Outside(Vector3.Min(n.Min, n.Min + previewDelta), Vector3.Max(n.Max, n.Max + previewDelta)))) return;
            Frustum.Project(new Bounds(n.Min * .5f + n.Max * .5f, size), out rect, tested: true);
        }
        int distance = focus < n.First ? n.First - focus : focus >= n.End ? focus - n.End + 1 : 0;
        var item = new Candidate { Index = index, Score = (1 + rect.width * rect.height) / (1f + distance) };
        int k = queued++;
        while (k > 0 && item.Before(heap[(k - 1) / 2]))
        {
            heap[k] = heap[(k - 1) / 2];
            k = (k - 1) / 2;
        }
        heap[k] = item;
    }

    private int Pop()
    {
        int index = heap[0].Index;
        var tail = heap[--queued];
        int k = 0;
        while (2 * k + 1 < queued)
        {
            int child = 2 * k + 1;
            if (child + 1 < queued && heap[child + 1].Before(heap[child])) child++;
            if (!heap[child].Before(tail)) break;
            heap[k] = heap[child];
            k = child;
        }
        heap[k] = tail;
        return index;
    }
}
