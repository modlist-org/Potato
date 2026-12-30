using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using UnityEngine;
using static Potato.Scalar;

namespace Potato;

internal static partial class DecoBatch
{
    internal struct Quad
    {
        internal Vector3 A, B, C, D;
        internal Vector3 Min => new(Low(A.x, B.x, C.x, D.x), Low(A.y, B.y, C.y, D.y), Low(A.z, B.z, C.z, D.z));
        internal Vector3 Max => new(High(A.x, B.x, C.x, D.x), High(A.y, B.y, C.y, D.y), High(A.z, B.z, C.z, D.z));

        private static float Low(float a, float b, float c, float d)
        {
            if (!(a < b)) a = b;
            if (!(c < d)) c = d;
            return a < c ? a : c;
        }

        private static float High(float a, float b, float c, float d)
        {
            if (!(a > b)) a = b;
            if (!(c > d)) c = d;
            return a > c ? a : c;
        }
    }

    internal struct Pose
    {
        internal Camera Camera;
        internal Rect Pixels;
        internal Matrix4x4 Projection, Parent, Inverse;
        internal Quaternion ParentRotation;
        internal Vector2 Eye;
        internal float Angle, Zoom, Aspect, Ortho;
        // World position of the viewport origin and its two axes. Valid when Affine.
        internal Vector3 Origin, Right, Up;
        internal bool Affine, Identity;

        internal bool Same(in Pose p) => ReferenceEquals(Camera, p.Camera) && Pixels.Equals(p.Pixels) &&
            Projection.Equals(p.Projection) && Parent.Equals(p.Parent) && Eye.Equals(p.Eye) &&
            Angle == p.Angle && Zoom == p.Zoom && Aspect == p.Aspect && Ortho == p.Ortho;

        internal static Pose Read() => Read(parent);

        internal static Pose ReadPlacement(Transform parent)
        {
            var rig = ADOBase.controller.camy;
            var t = rig.transform;
            var c = rig.camobj;
            return new Pose
            {
                Camera = c, Pixels = c.pixelRect, Eye = t.position, Angle = t.rotation.eulerAngles.z,
                Ortho = c.orthographicSize, Zoom = c.orthographicSize * .2f / (ADOBase.customLevel.levelData.camZoom / 100f),
                Aspect = (float)Screen.height / Screen.width, Parent = parent.localToWorldMatrix
            };
        }

        internal static Pose Read(Transform parent)
        {
            var rig = ADOBase.controller.camy;
            var t = rig.transform;
            var c = rig.camobj;
            var localToWorld = parent.localToWorldMatrix;
            var worldToLocal = parent.worldToLocalMatrix;
            var parentRot = Quaternion.Inverse(parent.rotation);
            bool identity = parentRot.x == 0 && parentRot.y == 0 && parentRot.z == 0 && parentRot.w == 1 &&
                localToWorld.m00 == 1 && localToWorld.m11 == 1 && localToWorld.m22 == 1 && localToWorld.m33 == 1 &&
                localToWorld.m01 == 0 && localToWorld.m02 == 0 && localToWorld.m03 == 0 &&
                localToWorld.m10 == 0 && localToWorld.m12 == 0 && localToWorld.m13 == 0 &&
                localToWorld.m20 == 0 && localToWorld.m21 == 0 && localToWorld.m23 == 0 &&
                localToWorld.m30 == 0 && localToWorld.m31 == 0 && localToWorld.m32 == 0 &&
                worldToLocal.Equals(localToWorld);
            return new Pose
            {
                Camera = c, Pixels = c.pixelRect, Eye = t.position, Angle = t.rotation.eulerAngles.z,
                Ortho = c.orthographicSize, Zoom = c.orthographicSize * .2f / (ADOBase.customLevel.levelData.camZoom / 100f),
                Aspect = (float)Screen.height / Screen.width,
                Projection = c.projectionMatrix * c.worldToCameraMatrix,
                Parent = localToWorld, Inverse = worldToLocal,
                ParentRotation = parentRot, Affine = c.orthographic, Identity = identity
            };
        }

        internal void ReadViewport()
        {
            if (!Affine) return;
            Origin = Camera.ScreenToWorldPoint(new Vector2(Pixels.x, Pixels.y));
            Right = Camera.ScreenToWorldPoint(new Vector2(Pixels.x + Pixels.width, Pixels.y)) - Origin;
            Up = Camera.ScreenToWorldPoint(new Vector2(Pixels.x, Pixels.y + Pixels.height)) - Origin;
        }
    }

    private static bool ScreenSpace(in DecoState s) =>
        s.Placement is DecPlacementType.Camera or DecPlacementType.CameraAspect;

    private static Vector2 Viewport(in DecoState s, float aspect)
    {
        Vector2 v = s.Position + s.Pivot;
        if (s.Placement == DecPlacementType.CameraAspect) v.x *= aspect;
        return v / 20f + new Vector2(.5f, .5f);
    }

    private static Vector2 ScreenPoint(in DecoState s, float aspect, Rect rect)
    {
        Vector2 v = Viewport(s, aspect);
        return new Vector2(rect.x + rect.width * v.x, rect.y + rect.height * v.y);
    }

    // The pivot in world space, and the shift of the image from it in the pivot's own space.
    internal static void Place(in DecoState s, in Pose p, out Vector2 world, out Vector2 scale, out float angle, out Vector2 shift)
    {
        // Position already includes the initial Tile/Global placement. UpdatePosition
        // resets both startPosition and posCamAtStart to this same setter value.
        float textureX = s.TextureScale.x, textureY = s.TextureScale.y;
        float multX = (float)(s.Multiplier.x * textureX), multY = (float)(s.Multiplier.y * textureY);
        float unit = s.LockScale ? p.Zoom : 1f;
        float zoomX = (float)(unit * multX), zoomY = (float)(unit * multY);
        float wx, wy;
        if (ScreenSpace(s))
        {
            var pt = p.Camera.ScreenToWorldPoint(ScreenPoint(s, p.Aspect, p.Pixels));
            wx = pt.x; wy = pt.y;
        }
        else
        {
            var pos = s.World;
            wx = (float)((float)((float)(p.Eye.x - pos.x) * s.Parallax.x) + pos.x);
            wy = (float)((float)((float)(p.Eye.y - pos.y) * s.Parallax.y) + pos.y);
        }
        world.x = (float)(wx + (float)((float)(s.Offset.x * zoomX) / textureX));
        world.y = (float)(wy + (float)((float)(s.Offset.y * zoomY) / textureY));
        scale.x = (float)(s.Scale.x * zoomX);
        scale.y = (float)(s.Scale.y * zoomY);
        angle = s.StartRotation + s.Rotation;
        if (s.LockRotation) angle += p.Angle;
        shift.x = (float)((float)(s.Pivot.x + s.Crop.x) / multX);
        shift.y = (float)((float)(s.Pivot.y + s.Crop.y) / multY);
    }

    internal static Quad Corners(in DecoState s, Shape image, in Pose p)
    {
        Place(s, p, out var world, out var scale, out float angle, out var shift);
        var position = new Vector3(world.x, world.y, p.Parent.MultiplyPoint3x4(s.World).z);
        var rotation = p.ParentRotation * Quaternion.Euler(0, 0, angle);
        var pivot = p.Parent * Matrix4x4.TRS(p.Inverse.MultiplyPoint3x4(position), rotation,
            new Vector3(scale.x, scale.y, 1));
        var child = pivot * Matrix4x4.Translate(shift);
        // Legacy Setup also attaches scrLockToCamera to childTransform, after migration.
        if (s.ChildPosition || s.ChildRotation || s.ChildScale)
        {
            Vector3 offset = shift;
            if (s.ChildPosition) offset = pivot.inverse.MultiplyPoint3x4(new Vector3(p.Eye.x, p.Eye.y, child.m23));
            var local = s.ChildRotation ? Quaternion.Inverse(Quaternion.Euler(0, 0, angle)) *
                Quaternion.Euler(0, 0, p.Angle) : Quaternion.identity;
            child = pivot * Matrix4x4.TRS(offset, local, s.ChildScale ? (Vector3)(Vector2.one * (p.Ortho / 2f / 6f)) : Vector3.one);
        }
        Quad q = image.Local;
        return new Quad { A = child.MultiplyPoint3x4(q.A), B = child.MultiplyPoint3x4(q.B),
            C = child.MultiplyPoint3x4(q.C), D = child.MultiplyPoint3x4(q.D) };
    }

    // Everything in Corners that camera translation cannot change. The products stay
    // in double because the player's Mono keeps that precision inside an expression;
    // the final single rounding then matches Corners bit for bit on either runtime.
    internal struct Linear
    {
        internal bool Valid;
        internal int Layer;
        private bool original, screen, lockScale, lockRotation;
        private float zoom, angle, z, radius;
        private float positionX, positionY, parallaxX, parallaxY, offsetX, offsetY;
        private double tx, ty, tz, ax, ay, az, bx, by, bz, cx, cy, cz, dx, dy, dz;
        // Inputs of the matrix products. Position, parallax and offset are not among them.
        private int basis;
        private Shape shape;
        private float turn, scaleX, scaleY, shiftX, shiftY;

        // A nonzero version names one parent matrix. Rows that only moved keep their products.
        // Each cast is one of the float roundings that Corners makes when it stores a vector.
        internal void Compile(in DecoState s, Shape image, in Pose p, int version = 0)
        {
            Valid = true;
            Layer = s.Layer;
            original = s.ChildPosition || s.ChildRotation || s.ChildScale;
            if (original) return;
            screen = ScreenSpace(s);
            lockScale = s.LockScale;
            lockRotation = s.LockRotation;
            zoom = p.Zoom;
            angle = p.Angle;
            var position = s.World;
            positionX = position.x;
            positionY = position.y;
            parallaxX = s.Parallax.x;
            parallaxY = s.Parallax.y;
            ref readonly var m = ref p.Parent;
            z = p.Identity && float.IsFinite(positionX + positionY) ? 0f : (float)(m.m20 * positionX + m.m21 * positionY + m.m23);
            float textureX = s.TextureScale.x, textureY = s.TextureScale.y;
            float multiplierX = (float)(s.Multiplier.x * textureX), multiplierY = (float)(s.Multiplier.y * textureY);
            float unit = s.LockScale ? p.Zoom : 1f;
            float sizeX = (float)(unit * multiplierX), sizeY = (float)(unit * multiplierY);
            offsetX = (float)((float)(s.Offset.x * sizeX) / textureX);
            offsetY = (float)((float)(s.Offset.y * sizeY) / textureY);
            float nextX = (float)(s.Scale.x * sizeX), nextY = (float)(s.Scale.y * sizeY);
            float moveX = (float)((float)(s.Pivot.x + s.Crop.x) / multiplierX);
            float moveY = (float)((float)(s.Pivot.y + s.Crop.y) / multiplierY);
            float sum = s.StartRotation + s.Rotation;
            if (s.LockRotation) sum += p.Angle;
            float next = (float)sum;
            if (version != 0 && basis == version && ReferenceEquals(shape, image) && turn == next &&
                scaleX == nextX && scaleY == nextY && shiftX == moveX && shiftY == moveY) return;
            basis = version;
            // Mono's write barrier costs more than this test.
            if (!ReferenceEquals(shape, image)) shape = image;
            turn = next;
            scaleX = nextX;
            scaleY = nextY;
            shiftX = moveX;
            shiftY = moveY;
            float m00, m01, m10, m11, m20, m21;
            if (p.Identity && float.IsFinite(nextX + nextY))
            {
                if (next == 0)
                {
                    m00 = nextX; m01 = 0;
                    m10 = 0; m11 = nextY;
                }
                else
                {
                    var r = Matrix4x4.TRS(Vector3.zero, Quaternion.Euler(0, 0, next), new Vector3(nextX, nextY, 1));
                    m00 = r.m00; m01 = r.m01;
                    m10 = r.m10; m11 = r.m11;
                }
                m20 = 0; m21 = 0;
            }
            else
            {
                var r = Matrix4x4.TRS(Vector3.zero, p.ParentRotation * Quaternion.Euler(0, 0, next), new Vector3(nextX, nextY, 1));
                m00 = (float)(m.m00 * r.m00 + m.m01 * r.m10 + m.m02 * r.m20); m01 = (float)(m.m00 * r.m01 + m.m01 * r.m11 + m.m02 * r.m21);
                m10 = (float)(m.m10 * r.m00 + m.m11 * r.m10 + m.m12 * r.m20); m11 = (float)(m.m10 * r.m01 + m.m11 * r.m11 + m.m12 * r.m21);
                m20 = (float)(m.m20 * r.m00 + m.m21 * r.m10 + m.m22 * r.m20); m21 = (float)(m.m20 * r.m01 + m.m21 * r.m11 + m.m22 * r.m21);
            }
            tx = m00 * moveX + m01 * moveY;
            ty = m10 * moveX + m11 * moveY;
            // Image rejects sprites whose corners are not an axis-aligned rectangle.
            float x0 = image.Local.A.x, y0 = image.Local.A.y, x1 = image.Local.C.x, y1 = image.Local.C.y;
            ax = m00 * x0 + m01 * y0; ay = m10 * x0 + m11 * y0;
            bx = m00 * x0 + m01 * y1; by = m10 * x0 + m11 * y1;
            cx = m00 * x1 + m01 * y1; cy = m10 * x1 + m11 * y1;
            dx = m00 * x1 + m01 * y0; dy = m10 * x1 + m11 * y0;
            double a, b, c, d;
            if (m20 == 0 && m21 == 0 && float.IsFinite(moveX + moveY))
            {
                tz = az = bz = cz = dz = 0;
                a = ax * ax + ay * ay; b = bx * bx + by * by;
                c = cx * cx + cy * cy; d = dx * dx + dy * dy;
            }
            else
            {
                tz = m20 * moveX + m21 * moveY;
                az = m20 * x0 + m21 * y0; bz = m20 * x0 + m21 * y1; cz = m20 * x1 + m21 * y1; dz = m20 * x1 + m21 * y0;
                a = ax * ax + ay * ay + az * az; b = bx * bx + by * by + bz * bz;
                c = cx * cx + cy * cy + cz * cz; d = dx * dx + dy * dy + dz * dz;
            }
            // The zero product keeps a NaN or infinite corner from passing as a finite radius.
            radius = (float)(Math.Sqrt(Math.Max(Math.Max(a, b), Math.Max(c, d))) * 1.00001 + (a + b + c + d) * 0);
        }

        internal bool Current(in Pose p) => Valid && (!lockScale || zoom == p.Zoom) && (!lockRotation || angle == p.Angle);

        internal Quad Corners(in DecoState s, Shape image, in Pose p)
        {
            if (original) return DecoBatch.Corners(s, image, p);
            float worldX, worldY;
            if (screen)
            {
                var world = p.Camera.ScreenToWorldPoint(ScreenPoint(s, p.Aspect, p.Pixels));
                worldX = world.x;
                worldY = world.y;
            }
            else World(p, out worldX, out worldY);
            if (!Place(p, worldX, worldY, out float x, out float y, out float w)) return DecoBatch.Corners(s, image, p);
            Expand(x, y, w, out var q);
            return q;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void World(in Pose p, out float x, out float y)
        {
            x = (float)((float)((float)(p.Eye.x - positionX) * parallaxX) + positionX);
            y = (float)((float)((float)(p.Eye.y - positionY) * parallaxY) + positionY);
        }

        // The pivot in world space. False where infinity times a zero matrix element is NaN in the full product.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool Place(in Pose p, float worldX, float worldY, out float x, out float y, out float w)
        {
            worldX = (float)(worldX + offsetX);
            worldY = (float)(worldY + offsetY);
            if (!((worldX < 0 ? -worldX : worldX) + (worldY < 0 ? -worldY : worldY) < 1e30f)) { x = y = w = 0; return false; }
            if (p.Identity)
            {
                x = (float)(tx + (worldX + 0f));
                y = (float)(ty + (worldY + 0f));
                w = (float)(tz + (z + 0f));
                return true;
            }
            ref readonly var i = ref p.Inverse;
            ref readonly var m = ref p.Parent;
            float lx = (float)(i.m00 * worldX + i.m01 * worldY + i.m02 * z + i.m03);
            float ly = (float)(i.m10 * worldX + i.m11 * worldY + i.m12 * z + i.m13);
            float lz = (float)(i.m20 * worldX + i.m21 * worldY + i.m22 * z + i.m23);
            x = (float)(m.m00 * lx + m.m01 * ly + m.m02 * lz + m.m03);
            y = (float)(m.m10 * lx + m.m11 * ly + m.m12 * lz + m.m13);
            w = (float)(m.m20 * lx + m.m21 * ly + m.m22 * lz + m.m23);
            x = (float)(tx + x);
            y = (float)(ty + y);
            w = (float)(tz + w);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Expand(float x, float y, float w, out Quad q)
        {
            q.A.x = (float)(ax + x); q.A.y = (float)(ay + y); q.A.z = (float)(az + w);
            q.B.x = (float)(bx + x); q.B.y = (float)(by + y); q.B.z = (float)(bz + w);
            q.C.x = (float)(cx + x); q.C.y = (float)(cy + y); q.C.z = (float)(cz + w);
            q.D.x = (float)(dx + x); q.D.y = (float)(dy + y); q.D.z = (float)(dz + w);
        }

        // Runs on worker threads. Only Unity's thread-safe matrix functions are reachable here;
        // rows that need the camera are left to the main thread.
        internal unsafe Hit Trace(in DecoState s, Shape image, in Pose p, Plane* planes, in Sides view, ref Quad previous)
        {
            if (original || screen) return Hit.Deferred;
            World(p, out float worldX, out float worldY);
            Quad q;
            if (!Place(p, worldX, worldY, out float x, out float y, out float w))
            {
                q = DecoBatch.Corners(s, image, p);
                if (!Intersects(q, planes, view.Upright)) return Hit.Outside;
            }
            else
            {
                // A sphere around the pivot decides most rows. The slack covers rounding of
                // the corners and distances, so the answer is always that of Intersects.
                float reach = radius + ((x < 0 ? -x : x) + (y < 0 ? -y : y) + (w < 0 ? -w : w)) * .000002f;
                bool inside = true;
                float* f = (float*)planes;
                if (view.Upright)
                {
                    double u = view.Xx * x + view.Xy * y + view.X, v = view.Yx * x + view.Yy * y + view.Y, d = view.Zz * w + view.Z;
                    if (u < 0) u = -u;
                    if (v < 0) v = -v;
                    if (d < 0) d = -d;
                    double near = reach + .001;
                    if (u - view.Width > near || v - view.Height > near || d - view.Depth > near) return Hit.Outside;
                    inside = view.Width - u > reach && view.Height - v > reach && view.Depth - d > reach;
                }
                else
                    for (int i = 0; i < 6; i++, f += 4)
                    {
                        float distance = f[0] * x + f[1] * y + f[2] * w + f[3];
                        if (distance + reach < -.001f) return Hit.Outside;
                        if (!(distance > reach)) inside = false;
                    }
                Expand(x, y, w, out q);
                if (!inside && !Intersects(q, planes, view.Upright)) return Hit.Outside;
            }
            return Store(ref previous, q);
        }
    }

    internal enum Hit : byte { Outside, Same, Moved, Deferred, Written }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Hit Store(ref Quad a, in Quad b)
    {
        if (a.A.x == b.A.x && a.A.y == b.A.y && a.A.z == b.A.z && a.B.x == b.B.x && a.B.y == b.B.y && a.B.z == b.B.z &&
            a.C.x == b.C.x && a.C.y == b.C.y && a.C.z == b.C.z && a.D.x == b.D.x && a.D.y == b.D.y && a.D.z == b.D.z)
        {
            a = b;
            return Hit.Same;
        }
        a = b;
        return Hit.Moved;
    }

    // Farthest corner from the unscaled placement point, for any rotation. Camera
    // zoom multiplies this distance when the row locks its scale.
    internal static float Reach(in DecoState s, Shape image, in Matrix4x4 m)
    {
        Vector2 multiplier = s.Multiplier * s.TextureScale;
        Vector2 scale = s.Scale * multiplier, shift = (s.Pivot + s.Crop) / multiplier;
        Vector2 a = (Vector2)image.Local.A + shift, c = (Vector2)image.Local.C + shift;
        float x = Mathf.Max(Abs(a.x), Abs(c.x)), y = Mathf.Max(Abs(a.y), Abs(c.y));
        // The spectral norm is at most the root of the row norm times the column norm.
        float a0 = Abs(m.m00), a1 = Abs(m.m01), a2 = Abs(m.m02);
        float b0 = Abs(m.m10), b1 = Abs(m.m11), b2 = Abs(m.m12);
        float c0 = Abs(m.m20), c1 = Abs(m.m21), c2 = Abs(m.m22);
        float row = Mathf.Max(a0 + a1 + a2, Mathf.Max(b0 + b1 + b2, c0 + c1 + c2));
        float column = Mathf.Max(a0 + b0 + c0, Mathf.Max(a1 + b1 + c1, a2 + b2 + c2));
        var reach = new Vector2(scale.x * x, scale.y * y).magnitude * Mathf.Sqrt(row * column);
        return (reach + (s.Offset * multiplier / s.TextureScale).magnitude) * 1.0001f;
    }

    // Nodes bound intercepts and per-axis camera coefficients separately. Locked
    // rows add their reach, constant or per unit of zoom. Camera rows bound viewport
    // coordinates instead of world intercepts. Child locks have no finite envelope.
    internal const int FixedRows = 0, ParallaxRows = 1, LockedRows = 2, ScreenRows = 3, LeafRows = 4, Cohorts = 5;

    internal static int Cohort(in DecoState s) =>
        s.ChildRotation || s.ChildPosition || s.ChildScale && (s.LockRotation || s.LockScale || ScreenSpace(s)) ? LeafRows :
        ScreenSpace(s) ? ScreenRows : s.LockRotation || s.LockScale ? LockedRows :
        s.Parallax.x != 0 || s.Parallax.y != 0 ? ParallaxRows : FixedRows;

    internal struct Node
    {
        internal Vector3 Min, Max;
        internal Vector2 Low, High;
        internal float Reach, Zoomed;
        internal int Mask, Id;

        internal static void Merge(in Node a, in Node b, out Node o)
        {
            if (a.Mask == 0) { o = b; return; }
            if (b.Mask == 0) { o = a; return; }
            o.Mask = a.Mask | b.Mask;
            o.Id = 0;
            o.Min.x = a.Min.x < b.Min.x ? a.Min.x : b.Min.x;
            o.Min.y = a.Min.y < b.Min.y ? a.Min.y : b.Min.y;
            o.Min.z = a.Min.z < b.Min.z ? a.Min.z : b.Min.z;
            o.Max.x = a.Max.x > b.Max.x ? a.Max.x : b.Max.x;
            o.Max.y = a.Max.y > b.Max.y ? a.Max.y : b.Max.y;
            o.Max.z = a.Max.z > b.Max.z ? a.Max.z : b.Max.z;
            o.Low.x = a.Low.x < b.Low.x ? a.Low.x : b.Low.x;
            o.Low.y = a.Low.y < b.Low.y ? a.Low.y : b.Low.y;
            o.High.x = a.High.x > b.High.x ? a.High.x : b.High.x;
            o.High.y = a.High.y > b.High.y ? a.High.y : b.High.y;
            o.Reach = a.Reach > b.Reach ? a.Reach : b.Reach;
            o.Zoomed = a.Zoomed > b.Zoomed ? a.Zoomed : b.Zoomed;
        }
    }

    internal static Node[][] trees;
    internal static Linear[] linear;
    internal static int capacity;
    private static bool[] ancestors;
    private static int[] refits;
    private static int refitCount;
    internal static Pose pose;

    // Effective rows without holes, and each row's position in that list plus one. Up to
    // FlatRows of them are tested directly and the trees stay stale until the count grows.
    private const int FlatRows = 8192;
    private static int[] live, liveSlot;
    private static int liveCount, basis;
    private static bool flat;

    private static void SetLive(int id, bool value)
    {
        effective[id >> 5] ^= 1u << (id & 31);
        if (value)
        {
            live[liveCount++] = id;
            liveSlot[id] = liveCount;
            return;
        }
        int slot = liveSlot[id] - 1, tail = live[--liveCount];
        live[slot] = tail;
        liveSlot[tail] = slot + 1;
        liveSlot[id] = 0;
    }

    private static bool Effective(int id) => (effective[id >> 5] & (1u << (id & 31))) != 0;

    internal static void BuildTrees(int n)
    {
        live = new int[n];
        liveSlot = new int[owner.Count];
        liveCount = 0;
        basis = 1;
        flat = true;
        capacity = 1;
        while (capacity < n) capacity <<= 1;
        ancestors = new bool[capacity * Cohorts];
        refits = new int[ancestors.Length];
        refitCount = 0;
        trees = new Node[Cohorts][];
        linear = new Linear[owner.Count];
        var keys = new float[n];
        var ids = new int[n];
        int cursor = 0;
        for (int i = 0; i < owner.Count; i++)
        {
            ref var s = ref owner.At(i);
            if (!Draws(s)) continue;
            // A smaller chart never uses a tree.
            if (n > FlatRows) trees[Cohort(s)] ??= new Node[capacity * 2];
            keys[cursor] = s.Position.x - s.Position.x * s.Parallax.x;
            ids[cursor++] = i;
        }
        Array.Sort(keys, ids);
        for (int i = 0; i < n; i++) rows[ids[i]].Leaf = i + capacity;
    }

    internal static void Envelope(ref Node node, in DecoState s, Shape image, int cohort, in Pose p)
    {
        var position = s.World;
        Vector2 at = cohort == ScreenRows ? Viewport(s, p.Aspect) : position - position * s.Parallax;
        node.Min = node.Max = new Vector3(at.x, at.y, p.Parent.MultiplyPoint3x4(position).z);
        node.Low = node.High = cohort == ScreenRows ? Vector2.zero : s.Parallax;
        float reach = Reach(s, image, p.Parent);
        // Rounding in placement grows with its distance from the origin.
        node.Reach = position.magnitude * .00001f + (position * s.Parallax).magnitude * .000004f + .003f;
        if (s.LockScale) node.Zoomed = reach;
        else node.Reach += reach;
    }

    // The view of a 2D camera has three pairs of opposite planes, and only the last pair looks along z.
    // Then each pair is one axis, and the distance from its middle decides both planes.
    internal struct Sides
    {
        internal bool Upright;
        internal double Xx, Xy, X, Width, Yx, Yy, Y, Height, Zz, Z, Depth;

        internal unsafe Sides(Plane[] planes)
        {
            fixed (Plane* first = planes)
            {
                float* f = (float*)first;
                Upright = f[0] == -f[4] && f[1] == -f[5] && f[2] == 0 && f[6] == 0 &&
                    f[8] == -f[12] && f[9] == -f[13] && f[10] == 0 && f[14] == 0 &&
                    f[16] == 0 && f[17] == 0 && f[20] == 0 && f[21] == 0 && f[18] == -f[22];
                (Xx, Xy, Yx, Yy, Zz) = (f[0], f[1], f[8], f[9], f[18]);
                X = ((double)f[3] - f[7]) * .5; Width = ((double)f[3] + f[7]) * .5;
                Y = ((double)f[11] - f[15]) * .5; Height = ((double)f[11] + f[15]) * .5;
                Z = ((double)f[19] - f[23]) * .5; Depth = ((double)f[19] + f[23]) * .5;
            }
        }
    }

    internal static unsafe bool Outside(in Node node, int cohort, in Pose p, Plane[] planes)
    {
        fixed (Plane* first = planes) return Outside(node, cohort, p, first, new Sides(planes).Upright);
    }

    private static unsafe bool Outside(in Node node, int cohort, in Pose p, Plane* first, bool upright)
    {
        if (cohort == LeafRows || cohort == ScreenRows && !p.Affine) return false;
        float lx = node.Min.x, ly = node.Min.y, lz = node.Min.z, hx = node.Max.x, hy = node.Max.y, hz = node.Max.z;
        if (cohort != FixedRows)
        {
            float pad;
            if (cohort == ScreenRows)
            {
                float ax = p.Right.x * lx, bx = p.Right.x * hx, cx = p.Up.x * ly, dx = p.Up.x * hy;
                float ay = p.Right.y * lx, by = p.Right.y * hx, cy = p.Up.y * ly, dy = p.Up.y * hy;
                lx = (ax < bx ? ax : bx) + (cx < dx ? cx : dx);
                hx = (ax > bx ? ax : bx) + (cx > dx ? cx : dx);
                ly = (ay < by ? ay : by) + (cy < dy ? cy : dy);
                hy = (ay > by ? ay : by) + (cy > dy ? cy : dy);
                pad = (Abs(p.Origin.x) + Abs(p.Origin.y) + Abs(lx) + Abs(ly) + Abs(hx) + Abs(hy)) * .00002f;
                lx += p.Origin.x; hx += p.Origin.x;
                ly += p.Origin.y; hy += p.Origin.y;
            }
            else
            {
                float ax = p.Eye.x * node.Low.x, ay = p.Eye.y * node.Low.y, bx = p.Eye.x * node.High.x, by = p.Eye.y * node.High.y;
                pad = (Abs(ax) + Abs(ay) + Abs(bx) + Abs(by)) * .000004f;
                lx += ax < bx ? ax : bx; hx += ax > bx ? ax : bx;
                ly += ay < by ? ay : by; hy += ay > by ? ay : by;
            }
            if (cohort >= LockedRows) pad += node.Reach + node.Zoomed * Abs(p.Zoom);
            lx -= pad; ly -= pad; lz -= pad;
            hx += pad; hy += pad; hz += pad;
        }
        float* f = (float*)first;
        if (upright && float.IsFinite(lx + ly + lz + hx + hy + hz))
        {
            if (f[0] == 1 && f[1] == 0)
            {
                if (hx + f[3] < 0 || -lx + f[7] < 0) return true;
            }
            else
            {
                float nx = f[0], ny = f[1];
                float xlo = nx * lx, xhi = nx * hx, ylo = ny * ly, yhi = ny * hy;
                if ((nx < 0 ? xlo : xhi) + (ny < 0 ? ylo : yhi) + f[3] < 0) return true;
                if (-(nx < 0 ? xhi : xlo) - (ny < 0 ? yhi : ylo) + f[7] < 0) return true;
            }
            if (f[8] == 0 && f[9] == 1)
            {
                if (hy + f[11] < 0 || -ly + f[15] < 0) return true;
            }
            else
            {
                float nx = f[8], ny = f[9];
                float xlo = nx * lx, xhi = nx * hx, ylo = ny * ly, yhi = ny * hy;
                if ((nx < 0 ? xlo : xhi) + (ny < 0 ? ylo : yhi) + f[11] < 0) return true;
                if (-(nx < 0 ? xhi : xlo) - (ny < 0 ? yhi : ylo) + f[15] < 0) return true;
            }
            float nz = f[18];
            float zlo = nz * lz, zhi = nz * hz;
            if ((nz < 0 ? zlo : zhi) + f[19] < 0 || -(nz < 0 ? zhi : zlo) + f[23] < 0) return true;
            return false;
        }
        for (int i = 0; i < 6; i++, f += 4)
            if (f[0] * (f[0] < 0 ? lx : hx) + f[1] * (f[1] < 0 ? ly : hy) + f[2] * (f[2] < 0 ? lz : hz) + f[3] < 0) return true;
        return false;
    }

    internal static void Refit(int id)
    {
        ref var row = ref rows[id];
        int leaf = row.Leaf;
        ref var s = ref owner.At(id);
        int cohort = Effective(id) ? Cohort(s) : -1;
        // A placement change can introduce a cohort after the initial scan.
        if (cohort >= 0) trees[cohort] ??= new Node[capacity * 2];
        ref var line = ref linear[id];
        line.Valid = false;
        for (int i = 0; i < Cohorts; i++)
        {
            var tree = trees[i];
            if (tree == null || cohort != i && tree[leaf].Mask == 0) continue;
            tree[leaf] = default;
            if (cohort == i)
            {
                ref var node = ref tree[leaf];
                node.Mask = 1 << s.Layer;
                node.Id = id;
                if (cohort is LockedRows or ScreenRows) Envelope(ref node, s, row.Image, cohort, pose);
                else if (cohort != LeafRows)
                {
                    var zero = pose;
                    zero.Eye = default;
                    if (cohort == FixedRows) row.Fixed = Corners(s, row.Image, zero);
                    else
                    {
                        line.Compile(s, row.Image, zero, basis);
                        row.Fixed = line.Corners(s, row.Image, zero);
                    }
                    node.Min = row.Fixed.Min;
                    node.Max = row.Fixed.Max;
                    node.Low = node.High = s.Parallax;
                    // Account for cancellation in (eye - position) * parallax.
                    float error = (Abs(s.World.x * s.Parallax.x) + Abs(s.World.y * s.Parallax.y)) * .000004f + .001f;
                    node.Min.x -= error; node.Min.y -= error; node.Min.z -= error;
                    node.Max.x += error; node.Max.y += error; node.Max.z += error;
                }
            }
            QueueParent(i, leaf);
        }
    }

    private static void QueueParent(int tree, int node)
    {
        if (node <= 1) return;
        int key = tree * capacity + (node >> 1);
        if (ancestors[key]) return;
        ancestors[key] = true;
        refits[refitCount++] = key;
    }

    private static void Flush(View view)
    {
        DecoGpuStats.Begin(DecoGpuStats.Stage.Flush);
        var next = Pose.Read();
        // Camera-aspect rows store their viewport point, which depends on the window.
        bool moved = !pose.Parent.Equals(next.Parent) || pose.Aspect != next.Aspect;
        pose = next;
        if (moved) basis++;
        bool stale = flat;
        // The gap keeps a count near the limit from rebuilding the trees repeatedly.
        flat = liveCount <= (flat ? FlatRows : FlatRows * 3 / 4);
        bool rebuild = stale && !flat;
        if (rebuild) for (int i = 0; i < rows.Length; i++) Refit(i);
        else if (moved)
        {
            for (int i = 0; i < liveCount; i++)
                if (flat) linear[live[i]].Valid = false;
                else Refit(live[i]);
        }
        if (!flat)
        {
            if (!rebuild)
                for (int i = 0; i < count; i++)
                {
                    int id = pending[i];
                    if ((marks[id] & ~DecoDirty.Color) != 0 && (!moved || !Effective(id))) Refit(id);
                }
            Merge();
            if (trees[ScreenRows] != null && trees[ScreenRows][1].Mask != 0) pose.ReadViewport();
        }
        for (int i = 0; i < views.Count; i++) if (views[i] != view) views[i].Mark();
        view.Take();
        count = 0;
        DecoGpuStats.End(DecoGpuStats.Stage.Flush);
    }

    internal static void Merge()
    {
        // All leaves have the same depth. FIFO visits children before their parent.
        for (int i = 0; i < refitCount; i++)
        {
            int key = refits[i], tree = key / capacity, j = key % capacity;
            ancestors[key] = false;
            var nodes = trees[tree];
            Node.Merge(nodes[j * 2], nodes[j * 2 + 1], out nodes[j]);
            QueueParent(tree, j);
        }
        refitCount = 0;
    }

    private static int CameraMask()
    {
        int result = 0;
        for (int i = ParallaxRows; i < Cohorts; i++) if (trees[i] != null) result |= trees[i][1].Mask;
        return result;
    }

    // The rows of a list that a camera sees, after it was drawn.
    internal static void Seen(Camera camera, List<int> ids, List<DecoStore.MaskBox> boxes)
    {
        foreach (var view in views)
        {
            if (!ReferenceEquals(view.Camera, camera)) continue;
            foreach (int id in ids) view.Seen(id, boxes);
            return;
        }
    }

    private sealed partial class View
    {
        internal readonly Camera Camera;
        private readonly Plane[] planes = new Plane[6];
        private readonly Quad[] quads = new Quad[rows.Length];
        private readonly int[] ids = new int[pending.Length];
        private int[] changed = new int[pending.Length];
        private readonly int[] index = new int[rows.Length];
        private DecoDirty[] changes = new DecoDirty[rows.Length];
        // Rows of the current scan and their results, by position in the list.
        private readonly int[] retest = new int[pending.Length];
        private readonly Hit[] hits = new Hit[pending.Length];
        private readonly int[] written = new int[pending.Length];
        private Action<int, int> trace;
        private int[] list;
        private int mask, used, dirtyCount, scanned;
        private bool cameraChanged, moved;
        private Sides sides;
        private Matrix4x4 clip;
        private Pose last;

        internal void Mark()
        {
            for (int i = 0; i < count; i++)
            {
                int id = pending[i];
                if (changes[id] == 0) changed[dirtyCount++] = id;
                changes[id] |= marks[id];
            }
        }

        // The view that draws takes both lists and leaves its own, which are clear.
        internal void Take()
        {
            if (dirtyCount != 0)
            {
                Mark();
                for (int i = 0; i < count; i++) marks[pending[i]] = 0;
                return;
            }
            (pending, changed) = (changed, pending);
            (marks, changes) = (changes, marks);
            dirtyCount = count;
        }

        internal void Draw(int layers)
        {
            if (Begin(layers)) End();
            DecoGpuStats.Frame();
        }

        internal void Seen(int id, List<DecoStore.MaskBox> boxes)
        {
            if (index[id] == 0) return;
            ref var q = ref quads[id];
            long place = DecoStore.MaskBox.Place(rows[id].LayerValue, owner.At(id).Order);
            boxes.Add(new DecoStore.MaskBox { Min = q.Min, Max = q.Max, Back = place, Front = place });
        }

        // Reads the camera and gives the rows to the workers. Nothing that they read may change before End.
        internal bool Begin(int layers)
        {
            var matrix = Camera.cullingMatrix;
            cameraChanged = mask != layers || !clip.Equals(matrix);
            moved = !last.Parent.Equals(pose.Parent) ||
                ((flat ? liveCount != 0 : (CameraMask() & layers) != 0) && !last.Same(pose));
            if (!cameraChanged && !moved && dirtyCount == 0) return false;
            DecoGpuStats.Begin(DecoGpuStats.Stage.Query);
            if (cameraChanged)
            {
                mask = layers;
                clip = matrix;
                // Row 2 gives the sort distance. Without x and y in it, only the depth of a page matters.
                Flatten(depthSort && matrix.m20 == 0 && matrix.m21 == 0 && matrix.m30 == 0 && matrix.m31 == 0 && matrix.m32 == 0);
                GeometryUtility.CalculateFrustumPlanes(clip, planes);
                sides = new Sides(planes);
            }
            if (flat) Scan(cameraChanged || moved);
            DecoGpuStats.End(DecoGpuStats.Stage.Query);
            return true;
        }

        internal bool Resume() => mask != 0 && Begin(mask);

        internal void End()
        {
            DecoGpuStats.Begin(DecoGpuStats.Stage.Query);
            if (flat) Collect();
            else if (cameraChanged || moved)
            {
                // Keep sorted membership when only the pose changed. Mark previous
                // members negative until traversal confirms them again.
                for (int i = 0; i < used; i++) index[ids[i]] = -i - 1;
                VisitAll();
                for (int i = used - 1; i >= 0; i--)
                    if (index[ids[i]] < 0) Drop(ids[i]);
            }
            last = pose;
            for (int i = 0; i < dirtyCount; i++)
            {
                int id = changed[i];
                var dirty = changes[id];
                if (dirty == 0) continue;
                if (!flat && !cameraChanged && !moved && (dirty & ~DecoDirty.Color) != 0)
                {
                    int leaf = rows[id].Leaf;
                    bool found = false;
                    for (int j = 0; j < trees.Length; j++)
                        if (trees[j] != null && (trees[j][leaf].Mask & mask) != 0) { found = Test(id, j); break; }
                    if (!found && index[id] != 0) Drop(id);
                }
                if (index[id] != 0) Touch(id, dirty);
                changes[id] = 0;
            }
            DecoGpuStats.End(DecoGpuStats.Stage.Query);
            Submit();
            DecoGpuStats.Begin(DecoGpuStats.Stage.Occlude);
            Occlude();
            DecoGpuStats.End(DecoGpuStats.Stage.Occlude);
            ShareGrabs();
            dirtyCount = 0;
        }

        private void Scan(bool all)
        {
            int n = 0;
            for (int i = 0; i < dirtyCount; i++)
            {
                int id = changed[i];
                // Rows that appear or disappear carry every flag.
                if (all && (changes[id] & DecoDirty.Visibility) == 0) continue;
                if (!Effective(id)) { if (index[id] != 0) Drop(id); }
                else if (!all) retest[n++] = id;
            }
            list = retest;
            if (all) (list, n) = (live, liveCount);
            DecoGpuStats.Visited += n;
            DecoGpuStats.Tested += n;
            scanned = n;
            DecoWorkers.Begin(trace ??= Trace, n);
        }

        private void Collect()
        {
            DecoGpuStats.Begin(DecoGpuStats.Stage.Wait);
            DecoWorkers.End();
            DecoGpuStats.End(DecoGpuStats.Stage.Wait);
            for (int i = 0; i < scanned; i++)
            {
                var hit = hits[i];
                if (hit == Hit.Same) { if (index[list[i]] != 0) continue; }
                else if (hit == Hit.Written) { Edit(written[i]); continue; }
                int id = list[i];
                if (hit == Hit.Deferred)
                {
                    var q = Evaluate(id);
                    hit = Intersects(q, planes) ? Rewrite(id, Store(ref quads[id], q), out written[i]) : Hit.Outside;
                    if (hit == Hit.Written) { Edit(written[i]); continue; }
                }
                if (hit == Hit.Outside) { if (index[id] != 0) Drop(id); }
                else if (index[id] == 0)
                {
                    ids[used++] = id;
                    index[id] = used;
                    Touch(id, DecoDirty.All);
                }
                // Draw touches every dirty row afterwards.
                else if (hit == Hit.Moved && changes[id] == 0) Touch(id, DecoDirty.Pose);
            }
        }

        private unsafe void Trace(int from, int to)
        {
            fixed (Plane* first = planes)
                for (int i = from; i < to; i++)
                {
                    int id = list[i];
                    ref var line = ref linear[id];
                    ref var s = ref owner.At(id);
                    var image = rows[id].Image;
                    if ((changes[id] & ~DecoDirty.Color) != 0 || !line.Current(pose)) line.Compile(s, image, pose, basis);
                    var hit = (1 << line.Layer & mask) == 0 ? Hit.Outside : line.Trace(s, image, pose, first, sides, ref quads[id]);
                    hits[i] = hit is Hit.Same or Hit.Moved ? Rewrite(id, hit, out written[i]) : hit;
                }
        }

        private void Drop(int id)
        {
            int slot = Math.Abs(index[id]) - 1;
            int tail = ids[--used];
            ids[slot] = tail;
            index[tail] = slot + 1;
            index[id] = 0;
            Detach(id);
        }

        private unsafe void VisitAll()
        {
            fixed (Plane* first = planes)
                for (int i = 0; i < trees.Length; i++)
                    if (trees[i] != null) Visit(trees[i], 1, i, first);
        }

        private unsafe void Visit(Node[] tree, int n, int cohort, Plane* first)
        {
            ref var node = ref tree[n];
            if ((node.Mask & mask) == 0) return;
            DecoGpuStats.Visited++;
            if (Outside(node, cohort, pose, first, sides.Upright)) return;
            if (n >= capacity) { Test(node.Id, cohort, first); return; }
            Visit(tree, n * 2, cohort, first);
            Visit(tree, n * 2 + 1, cohort, first);
        }

        private unsafe bool Test(int id, int cohort)
        {
            fixed (Plane* first = planes) return Test(id, cohort, first);
        }

        private unsafe bool Test(int id, int cohort, Plane* first)
        {
            ref var row = ref rows[id];
            DecoGpuStats.Tested++;
            Quad q = cohort == FixedRows ? row.Fixed : Evaluate(id);
            if (!Intersects(q, first, sides.Upright)) return false;
            bool moved = Store(ref quads[id], q) == Hit.Moved;
            if (index[id] == 0)
            {
                ids[used++] = id;
                index[id] = used;
                Touch(id, DecoDirty.All);
            }
            else if (index[id] < 0) index[id] = -index[id];
            if (moved) Touch(id, DecoDirty.Pose);
            return true;
        }
    }

    internal static Quad Evaluate(int id)
    {
        ref var line = ref linear[id];
        ref var s = ref owner.At(id);
        if (!line.Current(pose)) line.Compile(s, rows[id].Image, pose, basis);
        return line.Corners(s, rows[id].Image, pose);
    }

    internal static unsafe bool Intersects(in Quad q, Plane[] planes)
    {
        fixed (Plane* first = planes) return Intersects(q, first, new Sides(planes).Upright);
    }

    // True when the quad contains the point halfway between two opposite pairs of side planes.
    private static unsafe bool Middle(in Quad q, Plane* planes)
    {
        float* f = (float*)planes;
        // Only parallel sides put that point inside the view.
        if (f[0] != -f[4] || f[1] != -f[5] || f[2] != -f[6] || f[8] != -f[12] || f[9] != -f[13] || f[10] != -f[14] ||
            !(f[3] + f[7] > 0 && f[11] + f[15] > 0)) return false;
        float u0 = f[0], u1 = f[1], u2 = f[2], u3 = (f[3] - f[7]) * .5f, v0 = f[8], v1 = f[9], v2 = f[10], v3 = (f[11] - f[15]) * .5f;
        float ax = u0 * q.A.x + u1 * q.A.y + u2 * q.A.z + u3, ay = v0 * q.A.x + v1 * q.A.y + v2 * q.A.z + v3;
        float bx = u0 * q.B.x + u1 * q.B.y + u2 * q.B.z + u3, by = v0 * q.B.x + v1 * q.B.y + v2 * q.B.z + v3;
        float cx = u0 * q.C.x + u1 * q.C.y + u2 * q.C.z + u3, cy = v0 * q.C.x + v1 * q.C.y + v2 * q.C.z + v3;
        float dx = u0 * q.D.x + u1 * q.D.y + u2 * q.D.z + u3, dy = v0 * q.D.x + v1 * q.D.y + v2 * q.D.z + v3;
        float ab = ax * by - ay * bx, bc = bx * cy - by * cx, cd = cx * dy - cy * dx, da = dx * ay - dy * ax;
        return ab > 0 && bc > 0 && cd > 0 && da > 0 || ab < 0 && bc < 0 && cd < 0 && da < 0;
    }

    private static unsafe bool Intersects(in Quad q, Plane* planes, bool upright)
    {
        int partial = 0;
        float* f = (float*)planes;
        if (upright && float.IsFinite(q.A.x + q.B.x + q.C.x + q.D.x + q.A.y + q.B.y + q.C.y + q.D.y + q.A.z + q.B.z + q.C.z + q.D.z))
        {
            float da, db, dc, dd;
            if (f[0] == 1 && f[1] == 0) { da = q.A.x; db = q.B.x; dc = q.C.x; dd = q.D.x; }
            else
            {
                float x = f[0], y = f[1];
                da = (float)(x * q.A.x + y * q.A.y);
                db = (float)(x * q.B.x + y * q.B.y);
                dc = (float)(x * q.C.x + y * q.C.y);
                dd = (float)(x * q.D.x + y * q.D.y);
            }
            float w0 = f[3], w1 = f[7];
            int o0 = ((float)(da + w0) < -.001f ? 1 : 0) + ((float)(db + w0) < -.001f ? 1 : 0) +
                ((float)(dc + w0) < -.001f ? 1 : 0) + ((float)(dd + w0) < -.001f ? 1 : 0);
            if (o0 == 4) return false;
            if (o0 != 0) partial |= 1;
            int o1 = ((float)(-da + w1) < -.001f ? 1 : 0) + ((float)(-db + w1) < -.001f ? 1 : 0) +
                ((float)(-dc + w1) < -.001f ? 1 : 0) + ((float)(-dd + w1) < -.001f ? 1 : 0);
            if (o1 == 4) return false;
            if (o1 != 0) partial |= 2;

            if (f[8] == 0 && f[9] == 1) { da = q.A.y; db = q.B.y; dc = q.C.y; dd = q.D.y; }
            else
            {
                float x = f[8], y = f[9];
                da = (float)(x * q.A.x + y * q.A.y);
                db = (float)(x * q.B.x + y * q.B.y);
                dc = (float)(x * q.C.x + y * q.C.y);
                dd = (float)(x * q.D.x + y * q.D.y);
            }
            float w2 = f[11], w3 = f[15];
            int o2 = ((float)(da + w2) < -.001f ? 1 : 0) + ((float)(db + w2) < -.001f ? 1 : 0) +
                ((float)(dc + w2) < -.001f ? 1 : 0) + ((float)(dd + w2) < -.001f ? 1 : 0);
            if (o2 == 4) return false;
            if (o2 != 0) partial |= 4;
            int o3 = ((float)(-da + w3) < -.001f ? 1 : 0) + ((float)(-db + w3) < -.001f ? 1 : 0) +
                ((float)(-dc + w3) < -.001f ? 1 : 0) + ((float)(-dd + w3) < -.001f ? 1 : 0);
            if (o3 == 4) return false;
            if (o3 != 0) partial |= 8;

            float nz = f[18], w4 = f[19], w5 = f[23];
            if (q.A.z == q.B.z && q.A.z == q.C.z && q.A.z == q.D.z)
            {
                float dz = (float)(nz * q.A.z);
                if ((float)(dz + w4) < -.001f || (float)(-dz + w5) < -.001f) return false;
            }
            else
            {
                da = (float)(nz * q.A.z); db = (float)(nz * q.B.z); dc = (float)(nz * q.C.z); dd = (float)(nz * q.D.z);
                int o4 = ((float)(da + w4) < -.001f ? 1 : 0) + ((float)(db + w4) < -.001f ? 1 : 0) +
                    ((float)(dc + w4) < -.001f ? 1 : 0) + ((float)(dd + w4) < -.001f ? 1 : 0);
                if (o4 == 4) return false;
                if (o4 != 0) partial |= 16;
                int o5 = ((float)(-da + w5) < -.001f ? 1 : 0) + ((float)(-db + w5) < -.001f ? 1 : 0) +
                    ((float)(-dc + w5) < -.001f ? 1 : 0) + ((float)(-dd + w5) < -.001f ? 1 : 0);
                if (o5 == 4) return false;
                if (o5 != 0) partial |= 32;
            }
        }
        else
        {
            for (int i = 0; i < 6; i++, f += 4)
            {
                // The casts repeat the two roundings of Plane.GetDistanceToPoint.
                float x = f[0], y = f[1], z = f[2], w = f[3];
                int outside = ((float)((float)(x * q.A.x + y * q.A.y + z * q.A.z) + w) < -.001f ? 1 : 0) +
                    ((float)((float)(x * q.B.x + y * q.B.y + z * q.B.z) + w) < -.001f ? 1 : 0) +
                    ((float)((float)(x * q.C.x + y * q.C.y + z * q.C.z) + w) < -.001f ? 1 : 0) +
                    ((float)((float)(x * q.D.x + y * q.D.y + z * q.D.z) + w) < -.001f ? 1 : 0);
                if (outside == 4) return false;
                if (outside != 0) partial |= 1 << i;
            }
        }
        if ((partial & (partial - 1)) == 0) return true;
        // Large rows straddle several planes and cover the middle of the view, which decides them without clipping.
        if ((partial & ~15) == 0 && Middle(q, planes)) return true;
        // A rotated quad can straddle two planes and still miss their corner.
        // Clipping a convex polygon adds at most one vertex per plane.
        Vector3* input = stackalloc Vector3[12];
        Vector3* output = stackalloc Vector3[12];
        input[0] = q.A; input[1] = q.B; input[2] = q.C; input[3] = q.D;
        int n = 4;
        for (int i = 0; i < 6; i++)
        {
            if ((partial & (1 << i)) == 0) continue;
            ref var p = ref planes[i];
            int size = 0;
            var a = input[n - 1];
            float da = p.GetDistanceToPoint(a) + .001f;
            for (int j = 0; j < n; j++)
            {
                if (size > 10) return true; // Numerical degeneracy: keep the draw.
                var b = input[j];
                float db = p.GetDistanceToPoint(b) + .001f;
                if ((da < 0) != (db < 0)) output[size++] = a + (b - a) * (da / (da - db));
                if (db >= 0) output[size++] = b;
                a = b;
                da = db;
            }
            if (size == 0) return false;
            n = size;
            var swap = input; input = output; output = swap;
        }
        return true;
    }
}

// Persistent threads that share row ranges with the main thread. The main thread takes ranges
// too and waits only for ranges already taken, so a worker that wakes late costs nothing.
internal static class DecoWorkers
{
    internal const int Threshold = 512, Size = 32;
    private static Thread[] threads;
    private static readonly object gate = new();
    private static bool local;
    private static volatile Exception error;
    private static Action<int, int> body;
    private static int length, open, round;
    // The round in the high half and the untaken ranges in the low half. A worker still
    // holding an old value therefore cannot take a range of the next round.
    private static long ticket;

    internal static void Start()
    {
        // Two threads per core share one cache, so half of them is enough.
        int n = Math.Max(Math.Min(4, Environment.ProcessorCount - 1), Math.Min(6, Environment.ProcessorCount / 2));
        if (threads != null || n < 1) return;
        threads = new Thread[n];
        for (int i = 0; i < n; i++)
        {
            threads[i] = new Thread(Work) { IsBackground = true, Name = "Potato decorations" };
            threads[i].Start();
        }
    }

    // The threads stay asleep until the next store. Ending them here held up Play for 0.3 s.
    internal static void Stop()
    {
        if (threads != null) Drain();
        body = null;
        error = null;
        local = false;
    }

    internal static void Begin(Action<int, int> action, int n)
    {
        body = action;
        length = n;
        if (n < Threshold || threads == null) { local = true; return; }
        int ranges = (n + Size - 1) / Size;
        Volatile.Write(ref open, ranges);
        Interlocked.Exchange(ref ticket, (long)++round << 32 | (uint)ranges);
        // Waking every thread from here costs this thread one system call each. Each one wakes two more instead.
        lock (gate) Monitor.Pulse(gate);
    }

    internal static void End()
    {
        if (local)
        {
            local = false;
            body(0, length);
            return;
        }
        Drain();
        if (error is not { } ex) return;
        error = null;
        throw new InvalidOperationException("Decoration worker failed", ex);
    }

    private static void Drain()
    {
        while (Take()) { }
        for (int i = 0; Volatile.Read(ref open) != 0; i++)
            if (i < 1000) Thread.SpinWait(10);
            else Thread.Yield();
    }

    private static bool Take()
    {
        long value = Volatile.Read(ref ticket);
        int range = (int)value - 1;
        if (range < 0) return false;
        if (Interlocked.CompareExchange(ref ticket, value - 1, value) != value) return true;
        try { body(range * Size, Math.Min(length, (range + 1) * Size)); }
        catch (Exception ex) { error = ex; }
        finally { Interlocked.Decrement(ref open); }
        return true;
    }

    private static void Work()
    {
        while (true)
        {
            lock (gate)
            {
                while ((int)Volatile.Read(ref ticket) == 0) Monitor.Wait(gate);
                if ((int)Volatile.Read(ref ticket) > 2) { Monitor.Pulse(gate); Monitor.Pulse(gate); }
            }
            while (Take()) { }
            Thread.SpinWait(20);
        }
    }
}
