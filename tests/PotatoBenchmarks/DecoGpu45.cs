using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using HarmonyLib;
using Potato;
using UnityEngine;
using Main = Potato.Main;

internal sealed partial class VirtualFixture
{
    internal static void DecoGpu45()
    {
        Resolve45();
        var context = Main.Context;
        try
        {
            Pages45();
            Camera45();
            Cull45();
            Guard45();
            Uniforms45();
        }
        finally
        {
            DecoBatch.Clear();
            typeof(Main).GetProperty("Context").SetValue(null, context);
        }
    }

    private struct Row45
    {
        internal DecoBatch.Quad Quad;
        internal Color Tint;
        internal float Opacity;
        internal bool Active;
    }

    // Planned uploads and submitted state of one depth page.
    private abstract class Page45
    {
        internal Row45[] Rows;
        internal bool Legacy;
        internal long Bytes;
        internal int Runs;
        internal abstract void Set(int i, bool value);
        internal abstract void Change(int i, bool layout);
        internal abstract void Update();
        internal abstract (Vector3 Corner, float Alpha)[] Drawn();
    }

    private sealed class Fixed45 : Page45
    {
        private readonly DecoBatch.DecoPage page;

        internal Fixed45(Row45[] rows, bool legacy, Texture2D texture)
        {
            (Rows, Legacy) = (rows, legacy);
            page = new DecoBatch.DecoPage(rows.Length, 1, !legacy);
            for (int i = 0; i < rows.Length; i++)
                page.Compile(i, new DecoBatch.Run { Texture = texture, Legacy = legacy, Smooth = true, Tile = Vector2.one }, false);
        }

        internal override void Set(int i, bool value) => page.Set(i, value);
        internal override void Change(int i, bool layout) => page.Change(i);

        internal override void Update()
        {
            for (int word = 0; word < page.Words; word++)
            {
                uint bits = page.Take(word);
                while (bits != 0)
                {
                    int i = word * 32 + DecoBatch.Pop(ref bits);
                    if (!page.IsActive(i)) { page.Hide(i); continue; }
                    ref var row = ref Rows[i];
                    var tint = row.Tint;
                    if (Legacy) tint.a *= row.Opacity;
                    page.Write(i, row.Quad, tint, row.Opacity);
                }
            }
            for (int i = 0; i < page.RecordRanges.Count; i++)
                Bytes += (page.RecordRanges.Items[i].End - page.RecordRanges.Items[i].Start) * DecoInstance.Size;
            for (int i = 0; i < page.OpacityRanges.Count; i++)
                Bytes += (page.OpacityRanges.Items[i].End - page.OpacityRanges.Items[i].Start) * 4;
            page.Uploaded();
            page.Layout();
            Runs = page.RunCount;
            page.Bounds();
        }

        internal override (Vector3, float)[] Drawn() => Enumerable.Range(0, Rows.Length).Where(page.IsActive).SelectMany(i =>
        {
            var r = page.Records[i];
            float alpha = Legacy ? r.A.w : page.Opacity[i];
            return new (Vector3, float)[] { (r.A, alpha), (r.B, alpha), (r.C, alpha), (r.D, alpha) };
        }).ToArray();
    }

    // The managed half of v4.4's dense chunk, without its mesh calls.
    private sealed class Dense45 : Page45
    {
        private struct Span
        {
            private int first, end;
            internal bool Changed => end != 0;
            internal void Add(ref long bytes, int start, int stride)
            {
                if (end != 0 && start - end > 64) { Finish(ref bytes, stride); end = 0; }
                if (end == 0) first = start;
                end = start + 4;
            }
            internal void Finish(ref long bytes, int stride) { if (end != 0) bytes += (end - first) * stride; }
        }

        private readonly Texture2D texture;
        private readonly int[] dense;
        private readonly uint[] active, changed;
        private readonly bool[] moved;
        private readonly Vector3[] positions, minima, maxima;
        private readonly Color[] colors;
        private readonly Vector2[] uv;
        private readonly DecoBatch.Run[] runs;
        private bool topology;
        private int length;
        internal Bounds Bounds;

        internal Dense45(Row45[] rows, bool legacy, Texture2D texture)
        {
            (Rows, Legacy, this.texture) = (rows, legacy, texture);
            int n = rows.Length, words = (n + 31) >> 5;
            dense = new int[n];
            active = new uint[words];
            changed = new uint[words];
            moved = new bool[words];
            minima = new Vector3[words];
            maxima = new Vector3[words];
            positions = new Vector3[n * 4];
            colors = new Color[n * 4];
            uv = new Vector2[n * 4];
            runs = new DecoBatch.Run[n];
        }

        internal override void Set(int i, bool value)
        {
            if (value) active[i >> 5] |= 1u << (i & 31);
            else active[i >> 5] &= ~(1u << (i & 31));
            topology = true;
        }

        internal override void Change(int i, bool layout)
        {
            changed[i >> 5] |= 1u << (i & 31);
            topology |= layout;
        }

        internal override void Update()
        {
            int n = topology ? 0 : length, total = topology ? 0 : Runs;
            Span pos = default, color = default, tex = default;
            for (int word = 0; word < active.Length; word++)
            {
                uint bits = topology ? active[word] : changed[word] & active[word];
                changed[word] = 0;
                while (bits != 0)
                {
                    int id = word * 32 + DecoBatch.Pop(ref bits);
                    int i = topology ? dense[id] = n++ : dense[id];
                    ref var row = ref Rows[id];
                    if (topology)
                    {
                        var r = new DecoBatch.Run { Texture = texture, Legacy = Legacy, Smooth = true,
                            Tint = row.Tint, Opacity = row.Opacity, Tile = Vector2.one, Start = i };
                        if (i == 0 || !runs[total - 1].Matches(r)) runs[total++] = r;
                        runs[total - 1].End = i + 1;
                    }
                    Write(row, i, ref pos, ref color, ref tex);
                }
            }
            topology = false;
            pos.Finish(ref Bytes, 12);
            color.Finish(ref Bytes, 16);
            tex.Finish(ref Bytes, 8);
            if (n != 0 && (pos.Changed || length != n))
            {
                int blocks = (n + 31) >> 5;
                if (length != n) moved[blocks - 1] = true;
                Vector3 min = positions[0], max = min;
                for (int block = 0; block < blocks; block++)
                {
                    if (moved[block])
                    {
                        moved[block] = false;
                        int start = block * 128, end = Math.Min(n * 4, start + 128);
                        Vector3 low = positions[start], high = low;
                        for (int i = start + 1; i < end; i++)
                        {
                            low = Vector3.Min(low, positions[i]);
                            high = Vector3.Max(high, positions[i]);
                        }
                        minima[block] = low;
                        maxima[block] = high;
                    }
                    min = Vector3.Min(min, minima[block]);
                    max = Vector3.Max(max, maxima[block]);
                }
                Bounds = new Bounds((min + max) * .5f, max - min + Vector3.one * .002f);
            }
            Runs = total;
            length = n;
        }

        private void Write(in Row45 row, int i, ref Span pos, ref Span color, ref Span tex)
        {
            var q = row.Quad;
            if (Vector3.Cross(q.B - q.A, q.C - q.A).z > 0) (q.B, q.D) = (q.D, q.B);
            int j = i * 4;
            if (i >= length || !positions[j].Equals(q.A) || !positions[j + 1].Equals(q.B) ||
                !positions[j + 2].Equals(q.C) || !positions[j + 3].Equals(q.D))
            {
                positions[j] = q.A; positions[j + 1] = q.B; positions[j + 2] = q.C; positions[j + 3] = q.D;
                moved[i >> 5] = true;
                pos.Add(ref Bytes, j, 12);
            }
            var tint = Legacy ? row.Tint : Color.white;
            if (Legacy) tint.a *= row.Opacity;
            if (i >= length || !colors[j].Equals(tint))
            {
                colors[j] = colors[j + 1] = colors[j + 2] = colors[j + 3] = tint;
                color.Add(ref Bytes, j, 16);
            }
            Vector2 a = Vector2.zero, b = Vector2.up, c = Vector2.one, d = Vector2.right;
            if (i >= length || !uv[j].Equals(a) || !uv[j + 1].Equals(b) || !uv[j + 2].Equals(c) || !uv[j + 3].Equals(d))
            {
                uv[j] = a; uv[j + 1] = b; uv[j + 2] = c; uv[j + 3] = d;
                tex.Add(ref Bytes, j, 8);
            }
        }

        internal override (Vector3, float)[] Drawn()
        {
            var result = new (Vector3, float)[length * 4];
            for (int r = 0; r < Runs; r++)
                for (int j = runs[r].Start * 4; j < runs[r].End * 4; j++)
                    result[j] = (positions[j], Legacy ? colors[j].a : runs[r].Opacity);
            return result;
        }
    }

    private static void Deco45(string name, int count, bool legacy, int updates, Action<Page45, int> edit,
        Func<Page45, Page45, bool> gate, double speed)
    {
        var texture = New45<Texture2D>();
        double[] best = { double.MaxValue, double.MaxValue };
        long[] bytes = new long[2];
        Program.Bench45<Page45>("4.5 deco " + name, fast =>
        {
            var random = new System.Random(45);
            var rows = new Row45[count];
            for (int i = 0; i < count; i++)
            {
                var p = new Vector3(Next45(random, -50, 50), Next45(random, -50, 50), 1);
                rows[i] = new Row45 { Active = true, Opacity = 1, Tint = Color.white, Quad = new DecoBatch.Quad {
                    A = p, B = p + new Vector3(0, 1), C = p + new Vector3(1, 1), D = p + new Vector3(1, 0) } };
            }
            Page45 page = fast ? new Fixed45(rows, legacy, texture) : new Dense45(rows, legacy, texture);
            for (int i = 0; i < count; i++) { page.Set(i, true); page.Change(i, true); }
            page.Update();
            // The first edits size every range list.
            edit(page, -2); page.Update();
            edit(page, -1); page.Update();
            page.Bytes = 0;
            return () =>
            {
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                for (int i = 0; i < updates; i++) { edit(page, i); page.Update(); }
                best[fast ? 1 : 0] = Math.Min(best[fast ? 1 : 0], System.Diagnostics.Stopwatch.GetTimestamp() - start);
                bytes[fast ? 1 : 0] = page.Bytes / updates;
                return page;
            };
        }, (a, b) => gate(a, b) && a.Drawn().SequenceEqual(b.Drawn()), true);
        Console.WriteLine($"| 4.5 deco {name}, bytes per update | {bytes[0]:N0} B | {bytes[1]:N0} B | {(double)bytes[0] / bytes[1]:F2}\u00d7 | PASS |");
        Check(best[0] / best[1] >= speed, $"{name}: CPU ratio {best[0] / best[1]:F2} below {speed}");
    }

    private static void Pages45()
    {
        void Toggle(Page45 p, int i, bool value) { p.Rows[i].Active = value; p.Set(i, value); p.Change(i, true); }
        Deco45("hide first / 10,000", 10000, true, 21, (p, step) => Toggle(p, 0, (step & 1) != 0),
            (a, b) => a.Bytes >= b.Bytes * 100, 100);
        var picks = new int[8][];
        var random = new System.Random(45);
        for (int i = 0; i < picks.Length; i++) picks[i] = Enumerable.Range(0, 288).Select(_ => random.Next(28828)).Distinct().ToArray();
        Deco45("random visibility / 1% of 28,828", 28828, true, 20, (p, step) =>
        {
            foreach (int i in picks[step & 7]) Toggle(p, i, !p.Rows[i].Active);
        }, (a, b) => a.Bytes >= b.Bytes * 20, 1);
        foreach (bool legacy in new[] { true, false })
            // v4.4 sent v15+ opacity in one property block and one submesh per row, not in vertices.
            Deco45($"opacity / 14,269 {(legacy ? "legacy" : "v15+")}", 14269, legacy, 20, (p, step) =>
            {
                for (int i = 0; i < p.Rows.Length; i++)
                {
                    p.Rows[i].Opacity = .1f + ((i * 7 + step) & 255) / 300f;
                    p.Change(i, !p.Legacy);
                }
            }, (a, b) => b.Runs == 1 && (legacy ? a.Bytes >= b.Bytes : a.Runs == 14269), 1);
        void Move(Page45 p, int step)
        {
            var by = new Vector3((step & 1) == 0 ? .5f : -.5f, 0);
            for (int i = 0; i < p.Rows.Length; i++)
            {
                ref var q = ref p.Rows[i].Quad;
                q.A += by; q.B += by; q.C += by; q.D += by;
                p.Change(i, false);
            }
        }
        // A record always carries tint, so a pure move costs 64 B instead of 48 B.
        Deco45("position / 14,269", 14269, true, 20, Move, (a, b) => b.Bytes * 48 == a.Bytes * 64, 0);
        Deco45("all dirty / 28,828", 28828, true, 20, (p, step) =>
        {
            Move(p, step);
            for (int i = 0; i < p.Rows.Length; i++) { p.Rows[i].Opacity = .1f + ((i + step) & 255) / 300f; p.Change(i, false); }
        }, (a, b) => a.Bytes >= b.Bytes, 1);
    }

    private static DecoState State45(System.Random r, bool locked) => new()
    {
        Legacy = true, Visible = true, Tile = Vector2.one, Color = Color.white, Opacity = 1, Layer = 7,
        Position = new Vector2(Next45(r, -300, 300), Next45(r, -300, 300)), Rotation = Next45(r, -180, 180),
        Scale = new Vector2(Next45(r, .1f, 2), Next45(r, .1f, 2)), Multiplier = Vector2.one, TextureScale = Vector2.one,
        Pivot = new Vector2(Next45(r, -1, 1), Next45(r, -1, 1)), LockRotation = locked, LockScale = locked && r.Next(2) == 0,
        Parallax = new Vector2(Next45(r, -.5f, .5f), Next45(r, -.5f, .5f)), Placement = DecPlacementType.Global
    };

    private static void Camera45()
    {
        const int count = 4096, frames = 20;
        var r = new System.Random(45);
        var image = Shape45(1.37f, .61f, null);
        var rows = Enumerable.Range(0, count).Select(_ => State45(r, false)).ToArray();
        var pose = Pose45(Vector2.zero, 0, 5);
        var lines = new DecoBatch.Linear[count];
        for (int i = 0; i < count; i++) lines[i].Compile(rows[i], image, pose);
        double[] best = { double.MaxValue, double.MaxValue };
        Program.Bench45<DecoBatch.Quad[]>("4.5 deco camera parallax / 4,096", fast =>
        {
            var output = new DecoBatch.Quad[count];
            return () =>
            {
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                var p = pose;
                for (int frame = 0; frame < frames; frame++)
                {
                    p.Eye.x += .37f;
                    for (int i = 0; i < count; i++)
                        output[i] = fast ? lines[i].Corners(rows[i], image, p) : DecoBatch.Corners(rows[i], image, p);
                }
                best[fast ? 1 : 0] = Math.Min(best[fast ? 1 : 0], System.Diagnostics.Stopwatch.GetTimestamp() - start);
                return output;
            };
        }, (a, b) => MemoryMarshal.AsBytes<DecoBatch.Quad>(a).SequenceEqual(MemoryMarshal.AsBytes<DecoBatch.Quad>(b)), true);
        Check(best[0] / best[1] >= 3, $"cached corners CPU ratio {best[0] / best[1]:F2}");
    }

    private static void Cull45()
    {
        const int count = 28828;
        var r = new System.Random(45);
        var store = new DecoStore(count);
        for (int i = 0; i < count; i++) store.At(i) = State45(r, true);
        Scene45(store, Shape45(1.37f, .61f, null), Pose45(Vector2.zero, 0, 5));
        var poses = Enumerable.Range(0, 10).Select(i => Pose45(new Vector2(i * 9 - 45, i * 5 - 25), i * 13, 5 + i)).ToArray();
        var planes = poses.Select(p => Planes45(p)).ToArray();
        Program.Bench45<uint[]>("4.5 deco locked cull / 28,828", fast =>
        {
            int words = (count + 31) >> 5;
            var frames = poses.Select(_ => new uint[words]).ToArray();
            var output = new uint[words * poses.Length];
            // Zoom and angle changes recompile a visited row, as v4.4 did for all rows.
            return () =>
            {
                for (int f = 0; f < poses.Length; f++)
                {
                    DecoBatch.pose = poses[f];
                    if (fast) Query45(DecoBatch.trees[DecoBatch.LockedRows], 1, DecoBatch.LockedRows, planes[f], frames[f]);
                    else for (int i = 0; i < count; i++)
                        if (DecoBatch.Intersects(DecoBatch.Corners(store.At(i), DecoBatch.rows[i].Image, poses[f]), planes[f]))
                            frames[f][i >> 5] |= 1u << (i & 31);
                    Array.Copy(frames[f], 0, output, f * words, words);
                }
                return output;
            };
        }, (a, b) => a.SequenceEqual(b) && a.Any(x => x != 0), true);
        DecoBatch.Clear();
    }

    private static void Guard45()
    {
        var modules = Registry45();
        var registry = new PatchRegistry();
        AccessTools.Method(typeof(PatchRegistry), "RegisterAllModules").Invoke(registry, null);
        modules.AddRange(registry.Modules);
        Check(modules.Any(m => m is FilterRenderOptModule), "module fixture");
        static bool Scan()
        {
            if (Main.Context == null) return false;
            var applied = Main.Context.Registry.Applied;
            for (int i = 0; i < applied.Count; i++) if (applied[i] is FilterRenderOptModule) return true;
            return false;
        }
        Program.Bench45<int>("4.5 render guard / 1M", fast => () =>
        {
            int found = 0;
            for (int i = 0; i < 1000000; i++) if (fast ? RenderGuard.Active<FilterRenderOptModule>() : Scan()) found++;
            return found;
        }, (a, b) => a == b && a == 1000000, true);
    }

    private static void Uniforms45()
    {
        Program.Ids45();
        var effect = New45<CameraFilterPack_Glow_Glow>();
        Material[] materials = { New45<Material>(1), New45<Material>(2) };
        Program.Bench45<Dictionary<int, Vector4>>("4.5 glow uniforms / 100k", fast =>
        {
            var state = fast ? new FilterRenderOptModule.Uniforms() : null;
            var values = uniforms45[fast ? 1 : 0];
            var material = materials[fast ? 1 : 0];
            FilterReflectionAndBlitFixModule.Upload(effect, material, state, 0, 4, 4, .5f, .75f, .56f);
            return () =>
            {
                for (int i = 0; i < 100000; i++)
                    FilterReflectionAndBlitFixModule.Upload(effect, material, state, i, 4, 4, .5f + i / 1000, .75f, .56f);
                return values;
            };
        }, (a, b) => a.Count == 6 && a.Count == b.Count && a.All(p => b[p.Key].Equals(p.Value)), true);
        Check(writes45 != 0, "uniform fixture");
    }

    [DllImport("__Internal")]
    static extern void mono_add_internal_call(string name, Compose45 callback);
    [DllImport("__Internal")]
    static extern void mono_add_internal_call(string name, Euler45 callback);
    [DllImport("__Internal")]
    static extern void mono_add_internal_call(string name, Conjugate45 callback);
    [DllImport("__Internal")]
    static extern void mono_add_internal_call(string name, Invert45 callback);
    [DllImport("__Internal")]
    static extern void mono_add_internal_call(string name, Point45 callback);
    [DllImport("__Internal")]
    static extern void mono_add_internal_call(string name, Float45 callback);
    [DllImport("__Internal")]
    static extern void mono_add_internal_call(string name, Color45 callback);
    [DllImport("__Internal")]
    static extern void mono_add_internal_call(string name, Size45 callback);
    private delegate void Compose45(ref Vector3 p, ref Quaternion q, ref Vector3 s, out Matrix4x4 m);
    private delegate void Euler45(ref Vector3 radians, out Quaternion q);
    private delegate void Conjugate45(ref Quaternion a, out Quaternion q);
    private delegate void Invert45(ref Matrix4x4 a, out Matrix4x4 m);
    private delegate void Point45(IntPtr camera, ref Vector3 pixel, int eye, out Vector3 world);
    private delegate void Float45(IntPtr material, int id, float value);
    private delegate void Color45(IntPtr material, int id, ref Color value);
    private delegate int Size45();

    private static readonly Dictionary<int, Vector4>[] uniforms45 = { new(), new() };
    private static int writes45;
    private static Matrix4x4 view45;
    // Mono keeps the first resolved address, so this must run before any other fixture
    // registers a placeholder for the same Unity functions.
    private static readonly Delegate[] natives45 = Natives45();

    private static Delegate[] Natives45()
    {
        Compose45 trs = (ref Vector3 p, ref Quaternion q, ref Vector3 s, out Matrix4x4 m) =>
        {
            m = Matrix4x4.identity;
            m.m00 = (1 - 2 * (q.y * q.y + q.z * q.z)) * s.x; m.m01 = 2 * (q.x * q.y - q.z * q.w) * s.y; m.m02 = 2 * (q.x * q.z + q.y * q.w) * s.z;
            m.m10 = 2 * (q.x * q.y + q.z * q.w) * s.x; m.m11 = (1 - 2 * (q.x * q.x + q.z * q.z)) * s.y; m.m12 = 2 * (q.y * q.z - q.x * q.w) * s.z;
            m.m20 = 2 * (q.x * q.z - q.y * q.w) * s.x; m.m21 = 2 * (q.y * q.z + q.x * q.w) * s.y; m.m22 = (1 - 2 * (q.x * q.x + q.y * q.y)) * s.z;
            m.m03 = p.x; m.m13 = p.y; m.m23 = p.z;
        };
        // Decorations rotate around z only.
        Euler45 euler = (ref Vector3 r, out Quaternion q) => q = new Quaternion(0, 0, (float)Math.Sin(r.z / 2), (float)Math.Cos(r.z / 2));
        Conjugate45 conjugate = (ref Quaternion a, out Quaternion q) => q = new Quaternion(-a.x, -a.y, -a.z, a.w);
        Invert45 invert = (ref Matrix4x4 a, out Matrix4x4 m) =>
        {
            double c0 = (double)a.m11 * a.m22 - (double)a.m12 * a.m21, c1 = (double)a.m12 * a.m20 - (double)a.m10 * a.m22,
                c2 = (double)a.m10 * a.m21 - (double)a.m11 * a.m20, d = 1 / (a.m00 * c0 + a.m01 * c1 + a.m02 * c2);
            m = Matrix4x4.identity;
            m.m00 = (float)(c0 * d); m.m01 = (float)(((double)a.m02 * a.m21 - (double)a.m01 * a.m22) * d); m.m02 = (float)(((double)a.m01 * a.m12 - (double)a.m02 * a.m11) * d);
            m.m10 = (float)(c1 * d); m.m11 = (float)(((double)a.m00 * a.m22 - (double)a.m02 * a.m20) * d); m.m12 = (float)(((double)a.m02 * a.m10 - (double)a.m00 * a.m12) * d);
            m.m20 = (float)(c2 * d); m.m21 = (float)(((double)a.m01 * a.m20 - (double)a.m00 * a.m21) * d); m.m22 = (float)(((double)a.m00 * a.m11 - (double)a.m01 * a.m10) * d);
            m.m03 = -(m.m00 * a.m03 + m.m01 * a.m13 + m.m02 * a.m23);
            m.m13 = -(m.m10 * a.m03 + m.m11 * a.m13 + m.m12 * a.m23);
            m.m23 = -(m.m20 * a.m03 + m.m21 * a.m13 + m.m22 * a.m23);
        };
        Point45 point = (IntPtr _, ref Vector3 p, int _, out Vector3 world) => world = view45.MultiplyPoint3x4(p);
        Float45 number = (material, id, value) => { writes45++; uniforms45[(int)material - 1][id] = new Vector4(value, 0); };
        Color45 color = (IntPtr material, int id, ref Color value) => { writes45++; uniforms45[(int)material - 1][id] = value; };
        Size45 width = () => 1280, height = () => 720;
        mono_add_internal_call("UnityEngine.Matrix4x4::Internal_TRS_Injected", trs);
        mono_add_internal_call("UnityEngine.Matrix4x4::Internal_Inverse_Injected", invert);
        mono_add_internal_call("UnityEngine.Quaternion::Internal_FromEulerRad_Injected", euler);
        mono_add_internal_call("UnityEngine.Quaternion::Internal_Inverse_Injected", conjugate);
        mono_add_internal_call("UnityEngine.Camera::ScreenToWorldPoint_Injected", point);
        mono_add_internal_call("UnityEngine.Material::SetFloatImpl_Injected", number);
        mono_add_internal_call("UnityEngine.Material::SetColorImpl_Injected", color);
        mono_add_internal_call("UnityEngine.Screen::get_width", width);
        mono_add_internal_call("UnityEngine.Screen::get_height", height);
        // Another mode may already have compiled these calls as missing. DecoGpu45 checks again.
        try { Resolve45(); } catch (MissingMethodException) { }
        return new Delegate[] { trs, euler, conjugate, invert, point, number, color, width, height };
    }

    // Separate from the registration because the JIT resolves inlined native calls.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void Resolve45()
    {
        var m = Matrix4x4.TRS(Vector3.one, Quaternion.Inverse(Quaternion.Euler(0, 0, 90)), Vector3.one).inverse;
        if (Math.Abs(m.m01 + 1) > 1e-6 || Math.Abs(m.m03 - 1) > 1e-6) throw new Exception("Unity math emulation");
    }

    private static T New45<T>(int pointer = 0) where T : UnityEngine.Object
    {
        var result = (T)FormatterServices.GetUninitializedObject(typeof(T));
        if (pointer != 0) AccessTools.Field(typeof(UnityEngine.Object), "m_CachedPtr").SetValue(result, (IntPtr)pointer);
        return result;
    }

    private static float Next45(System.Random r, float low, float high) => low + (float)r.NextDouble() * (high - low);

    private static DecoBatch.Shape Shape45(float w, float h, Texture2D texture) => new()
    {
        Texture = texture, Size = new(w, h), A = Vector2.zero, B = Vector2.up, C = Vector2.one, D = Vector2.right,
        Local = new DecoBatch.Quad { A = new(-w / 2, -h / 2), B = new(-w / 2, h / 2), C = new(w / 2, h / 2), D = new(w / 2, -h / 2) }
    };

    private static DecoBatch.Pose Pose45(Vector2 eye, float angle, float size)
    {
        var parent = Matrix4x4.TRS(new Vector3(3, -2, 5), Quaternion.Euler(0, 0, 20), new Vector3(1.5f, .75f, 1));
        var pixels = new Rect(0, 0, 1280, 720);
        float half = size * 1280 / 720;
        view45 = Matrix4x4.TRS(eye, Quaternion.Euler(0, 0, angle), Vector3.one) *
            Matrix4x4.TRS(new Vector3(-half, -size, 0), Quaternion.identity, new Vector3(2 * half / 1280, 2 * size / 720, 1));
        var pose = new DecoBatch.Pose { Camera = New45<Camera>(1), Pixels = pixels, Eye = eye, Angle = angle, Ortho = size,
            Zoom = size * .2f, Aspect = 720f / 1280, Projection = view45, Parent = parent, Inverse = parent.inverse,
            ParentRotation = Quaternion.Inverse(Quaternion.Euler(0, 0, 20)), Affine = true };
        pose.ReadViewport();
        return pose;
    }

    // The orthographic frustum of Pose45.
    private static Plane[] Planes45(in DecoBatch.Pose p)
    {
        Vector3 x = p.Right.normalized, y = p.Up.normalized, a = p.Origin, b = p.Origin + p.Right + p.Up;
        return new[] { new Plane(x, a), new Plane(-x, b), new Plane(y, a), new Plane(-y, b),
            new Plane(Vector3.forward, new Vector3(0, 0, -1000)), new Plane(Vector3.back, new Vector3(0, 0, 1000)) };
    }

    private static void Scene45(DecoStore store, DecoBatch.Shape image, in DecoBatch.Pose pose)
    {
        DecoBatch.owner = store;
        DecoBatch.pose = pose;
        DecoBatch.rows = new DecoBatch.Row[store.Count];
        DecoBatch.effective = new uint[(store.Count + 31) >> 5];
        DecoBatch.BuildTrees(store.Count);
        for (int i = 0; i < store.Count; i++)
        {
            DecoBatch.rows[i].Owned = true;
            DecoBatch.rows[i].Image = image;
            DecoBatch.effective[i >> 5] |= 1u << (i & 31);
            DecoBatch.Refit(i);
        }
        DecoBatch.Merge();
    }

    private static void Query45(DecoBatch.Node[] tree, int n, int cohort, Plane[] planes, uint[] seen)
    {
        ref var node = ref tree[n];
        if (node.Mask == 0 || DecoBatch.Outside(node, cohort, DecoBatch.pose, planes)) return;
        if (n >= DecoBatch.capacity)
        {
            var q = cohort == DecoBatch.FixedRows ? DecoBatch.rows[node.Id].Fixed : DecoBatch.Evaluate(node.Id);
            if (DecoBatch.Intersects(q, planes)) seen[node.Id >> 5] |= 1u << (node.Id & 31);
            return;
        }
        Query45(tree, n * 2, cohort, planes, seen);
        Query45(tree, n * 2 + 1, cohort, planes, seen);
    }

    // A registry holding the given modules, without Unity or Harmony setup.
    private static List<IPotatoModule> Registry45()
    {
        var context = new PotatoContext(null, new PotatoSettings());
        typeof(Main).GetProperty("Context").SetValue(null, context);
        return (List<IPotatoModule>)AccessTools.Field(typeof(PatchRegistry), "applied").GetValue(context.Registry);
    }
}

static partial class Program
{
    internal static void Ids45() => mono_add_internal_call("UnityEngine.Shader::PropertyToID_Injected", NextId);

    internal static void Bench45<T>(string name, Func<bool, Func<T>> prepare, Func<T, T, bool> equal, bool zeroAlloc) =>
        Bench(name, prepare, equal, zeroAlloc);
}
