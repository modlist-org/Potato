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
            Corners45();
            Cull45();
            Tint45();
            Records45();
            Guard45();
            Uniforms45();
        }
        finally
        {
            DecoBatch.Clear();
            typeof(Main).GetProperty("Context").SetValue(null, context);
        }
        Console.WriteLine("4.5 cached corners, locked culling, sprite tint range, fixed slots, module lookup and glow uniforms PASS");
    }

    private static DecoState Row45(System.Random r, int i)
    {
        return new DecoState
        {
            Legacy = i % 2 == 0, Visible = true, Tile = Vector2.one, Color = Color.white, Opacity = 1, Layer = 7,
            Position = new Vector2(Next45(r, -60, 60), Next45(r, -60, 60)), Rotation = Next45(r, -720, 720),
            Scale = new Vector2(Next45(r, -3, 3), Next45(r, -3, 3)), StartRotation = Next45(r, -180, 180),
            Multiplier = Vector2.one * Next45(r, .2f, 3), TextureScale = new Vector2(Next45(r, .3f, 2), Next45(r, .3f, 2)),
            Pivot = new Vector2(Next45(r, -3, 3), Next45(r, -3, 3)), Crop = new Vector2(Next45(r, -1, 1), Next45(r, -1, 1)),
            Offset = new Vector2(Next45(r, -5, 5), Next45(r, -5, 5)),
            Parallax = r.Next(3) == 0 ? Vector2.zero : new Vector2(Next45(r, -1, 1), Next45(r, -1, 1)),
            // Preflight accepts a child scale lock only together with the migrated one.
            LockRotation = r.Next(3) == 0, LockScale = r.Next(3) == 0 | i % 37 == 0, ChildPosition = i % 41 == 0,
            ChildRotation = i % 43 == 0, ChildScale = i % 37 == 0,
            Placement = r.Next(5) switch { 0 => DecPlacementType.Camera, 1 => DecPlacementType.CameraAspect, _ => DecPlacementType.Global }
        };
    }

    private static DecoBatch.Pose RandomPose45(System.Random r, int step) => Pose45(
        new Vector2(Next45(r, -50, 50), Next45(r, -50, 50)), step % 3 == 0 ? 0 : Next45(r, -180, 180), Next45(r, .5f, 20));

    private static bool Bits45(Vector3 a, Vector3 b) =>
        a.x.GetHashCode() == b.x.GetHashCode() && a.y.GetHashCode() == b.y.GetHashCode() && a.z.GetHashCode() == b.z.GetHashCode();

    private static void Corners45()
    {
        var r = new System.Random(45);
        var image = Shape45(1.37f, .61f, null);
        var rows = Enumerable.Range(0, 2000).Select(i => Row45(r, i)).ToArray();
        var lines = new DecoBatch.Linear[rows.Length];
        int reused = 0;
        for (int step = 0; step < 30; step++)
        {
            var pose = RandomPose45(r, step);
            for (int i = 0; i < rows.Length; i++)
            {
                ref var line = ref lines[i];
                if (line.Current(pose)) reused++;
                else line.Compile(rows[i], image, pose);
                var a = DecoBatch.Corners(rows[i], image, pose);
                var b = line.Corners(rows[i], image, pose);
                Check(Bits45(a.A, b.A) && Bits45(a.B, b.B) && Bits45(a.C, b.C) && Bits45(a.D, b.D), $"cached corners {step}/{i}");
            }
        }
        Check(reused > 10000, "cached corners were recompiled");
    }

    private static void Cull45()
    {
        var r = new System.Random(46);
        var store = new DecoStore(3000);
        for (int i = 0; i < store.Count; i++) store.At(i) = Row45(r, i);
        Scene45(store, Shape45(1.37f, .61f, null), RandomPose45(r, 0));
        int drawn = 0, pruned = 0;
        for (int step = 0; step < 60; step++)
        {
            for (int n = 0; n < 40; n++)
            {
                int id = r.Next(store.Count);
                store.At(id) = Row45(r, id);
                DecoBatch.effective[id >> 5] ^= 1u << (id & 31);
                DecoBatch.Refit(id);
            }
            DecoBatch.Merge();
            var pose = DecoBatch.pose = RandomPose45(r, step);
            var planes = Planes45(pose);
            var seen = new uint[DecoBatch.effective.Length];
            for (int c = 0; c < DecoBatch.Cohorts; c++)
                if (DecoBatch.trees[c] != null) Query45(DecoBatch.trees[c], 1, c, planes, seen);
            for (int i = 0; i < store.Count; i++)
            {
                uint bit = 1u << (i & 31);
                int cohort = DecoBatch.Cohort(store.At(i));
                bool effective = (DecoBatch.effective[i >> 5] & bit) != 0;
                bool expected = effective && DecoBatch.Intersects(DecoBatch.Corners(store.At(i),
                    DecoBatch.rows[i].Image, pose), planes);
                Check(expected == ((seen[i >> 5] & bit) != 0), $"cull {step}/{i} cohort {cohort}");
                if (cohort is not (DecoBatch.LockedRows or DecoBatch.ScreenRows) || !effective) continue;
                if (expected) drawn++;
                else if (DecoBatch.Outside(DecoBatch.trees[cohort][DecoBatch.rows[i].Leaf], cohort, pose, planes)) pruned++;
            }
        }
        Check(drawn > 1000 && pruned > 10000, $"locked cull coverage {drawn}/{pruned}");
        DecoBatch.Clear();
    }

    private delegate Color Tint(in DecoState s);

    // SpriteRenderer clamps its colour when it packs the bytes. TUF 2247 sets a vignette to 4000% opacity.
    private static void Tint45()
    {
        var convert = AccessTools.MethodDelegate<Tint>(AccessTools.DeclaredMethod(AccessTools.Inner(typeof(DecoBatch), "View"), "Tint"));
        var r = new System.Random(2247);
        for (int i = 0; i < 4000; i++)
        {
            var s = Row45(r, i);
            s.Blend = i % 3 == 0 ? DecorationBlendMode.Screen : DecorationBlendMode.None;
            s.Mask = i % 5 == 0 ? MaskingType.VisibleInsideMask : MaskingType.None;
            bool wide = i % 4 < 2;
            s.Color = wide ? new Color(Next45(r, -1, 2), Next45(r, -1, 2), Next45(r, -1, 2), Next45(r, 0, 2)) :
                new Color(Next45(r, 0, 1), Next45(r, 0, 1), Next45(r, 0, 1), Next45(r, 0, 1));
            s.Opacity = wide ? Next45(r, 0, 40) : Next45(r, 0, 1);
            var tint = convert(s);
            // Stock hands the colour and opacity of a modern row to its material as they are.
            if (!s.Legacy) { Check(tint.Equals(s.Color), "modern tint " + i); continue; }
            var stock = s.Color;
            stock.a *= s.Opacity;
            Check(((Color32)tint).Equals((Color32)stock) && tint.r is >= 0 and <= 1 && tint.g is >= 0 and <= 1 &&
                tint.b is >= 0 and <= 1 && tint.a is >= 0 and <= 1, "sprite tint range " + i);
            if (!wide && s.Blend == DecorationBlendMode.None && s.Mask == MaskingType.None)
                Check(tint.Equals(stock), "ordinary tint " + i);
        }
    }

    private struct Model45
    {
        internal bool Active, Smooth, Swap;
        internal Texture2D Texture;
        internal DecoBatch.Quad Quad;
        internal Color Tint;
        internal float Opacity;
    }

    private static DecoBatch.Quad Quad45(System.Random r)
    {
        var p = new Vector3(Next45(r, -50, 50), Next45(r, -50, 50), 1);
        return new DecoBatch.Quad { A = p, B = p + new Vector3(0, 1), C = p + new Vector3(1, 1), D = p + new Vector3(1, 0) };
    }

    private static DecoBatch.Run Key45(in Model45 m) => new() { Texture = m.Texture, Legacy = false, Smooth = m.Smooth, Tile = Vector2.one };

    private static void Records45()
    {
        foreach (int count in new[] { 1, 33, 700, 2100, 6000 })
        {
            var r = new System.Random(count);
            var textures = Enumerable.Range(0, 3).Select(_ => New45<Texture2D>()).ToArray();
            var model = Enumerable.Range(0, count).Select(i => new Model45 { Active = false, Smooth = i / 300 % 2 == 0,
                Swap = i % 97 == 5, Texture = textures[i / 90 % 3], Quad = Quad45(r), Tint = Color.white, Opacity = 1 }).ToArray();
            var page = new DecoBatch.DecoPage(count, 1, true);
            void Compile() { for (int i = 0; i < count; i++) page.Compile(i, Key45(model[i]), model[i].Swap); }
            Compile();
            for (int i = 0; i < count; i++) page.Set(i, model[i].Active = true);
            var gpu = new DecoInstance[count];
            var fade = new float[count];
            var submitted = new List<DecoBatch.Run>();
            int Update()
            {
                for (int word = 0; word < page.Words; word++)
                {
                    uint bits = page.Take(word);
                    while (bits != 0)
                    {
                        int i = word * 32 + DecoBatch.Pop(ref bits);
                        if (!page.IsActive(i)) page.Hide(i);
                        else page.Write(i, model[i].Quad, model[i].Tint, model[i].Opacity);
                    }
                }
                int records = 0;
                for (int i = 0; i < page.RecordRanges.Count; i++)
                {
                    var range = page.RecordRanges.Items[i];
                    Array.Copy(page.Records, range.Start, gpu, range.Start, range.End - range.Start);
                    records += range.End - range.Start;
                }
                for (int i = 0; i < page.OpacityRanges.Count; i++)
                {
                    var range = page.OpacityRanges.Items[i];
                    Array.Copy(page.Opacity, range.Start, fade, range.Start, range.End - range.Start);
                }
                page.Uploaded();
                Check(gpu.SequenceEqual(page.Records) && fade.SequenceEqual(page.Opacity), "record ranges");
                if (!page.Layout()) return records;
                // Rebuild the submission from reported changes only.
                if (submitted.Count > page.RunCount) submitted.RemoveRange(page.RunCount, submitted.Count - page.RunCount);
                for (int i = 0; i < page.RunCount; i++)
                    if (i == submitted.Count) submitted.Add(page.Runs[i]);
                    else if (page.Changes[i] != 0) submitted[i] = page.Runs[i];
                return records;
            }
            void Verify()
            {
                var drawn = new List<int>();
                int end = 0;
                for (int n = 0; n < submitted.Count; n++)
                {
                    var run = submitted[n];
                    Check(run.Start >= end && run.End > run.Start && run.End <= count, "run order");
                    Check(n == 0 || !submitted[n - 1].Matches(run) || run.Start - submitted[n - 1].End >= DecoBatch.DecoPage.Skip, "adjacent equal runs");
                    end = run.End;
                    for (int i = run.Start; i < run.End; i++)
                    {
                        var g = gpu[i];
                        bool area = !((Vector3)g.A).Equals((Vector3)g.B) || !((Vector3)g.A).Equals((Vector3)g.C);
                        Check(area == model[i].Active, "hidden record area");
                        if (!area) continue;
                        Check(run.Matches(Key45(model[i])), "run key");
                        var q = model[i].Quad;
                        var t = model[i].Tint;
                        Check(((Vector3)g.A).Equals(q.A) && ((Vector3)g.B).Equals(q.B) && ((Vector3)g.C).Equals(q.C) &&
                            ((Vector3)g.D).Equals(q.D) && g.A.w == t.a && g.B.w == t.r && g.C.w == t.g && g.D.w == t.b &&
                            fade[i] == model[i].Opacity, "record contents");
                        drawn.Add(i);
                    }
                }
                Check(drawn.SequenceEqual(Enumerable.Range(0, count).Where(i => model[i].Active)), "painter order");
                Check(page.Active == drawn.Count, "active count");
                if (drawn.Count == 0) return;
                Vector3 min = model[drawn[0]].Quad.Min, max = model[drawn[0]].Quad.Max;
                foreach (int i in drawn) { min = Vector3.Min(min, model[i].Quad.Min); max = Vector3.Max(max, model[i].Quad.Max); }
                Check(page.Bounds().Equals(new Bounds((min + max) * .5f, max - min + Vector3.one * .002f)), "page bounds");
            }
            Update();
            Verify();
            foreach (bool show in new[] { false, true })
            {
                page.Set(0, model[0].Active = show);
                Check(Update() == 1, "one record per toggle");
                Verify();
            }
            int runs = page.RunCount;
            for (int i = 0; i < count; i++)
            {
                model[i].Tint = new Color(Next45(r, 0, 1), Next45(r, 0, 1), Next45(r, 0, 1), Next45(r, 0, 1));
                model[i].Opacity = Next45(r, 0, 1);
                page.Change(i);
            }
            Update();
            Check(page.RunCount == runs, "tint and opacity split a run");
            Verify();
            // Leave only a few members, far apart. The empty blocks between them are not submitted.
            for (int i = 0; i < count; i++) page.Set(i, model[i].Active = i % 2500 == 7);
            Update();
            Verify();
            int sent = submitted.Sum(x => x.End - x.Start);
            Check(sent <= 256 * page.Active, $"empty blocks submitted {sent}");
            for (int step = 0; step < 200; step++)
            {
                bool recompile = false;
                for (int n = step % 20 == 0 ? count : r.Next(1, 30); n > 0; n--)
                {
                    int i = step % 40 == 0 ? n - 1 : r.Next(count);
                    ref var m = ref model[i];
                    switch (step % 40 == 0 ? 0 : r.Next(5))
                    {
                        case 0: page.Set(i, m.Active = step % 80 != 0 && !m.Active); break;
                        case 1: m.Quad = Quad45(r); page.Change(i); break;
                        case 2: m.Tint.a = Next45(r, 0, 1); page.Change(i); break;
                        case 3: m.Opacity = Next45(r, 0, 1); page.Change(i); break;
                        case 4:
                            if (!m.Swap && r.Next(20) != 0) break;
                            m.Texture = textures[r.Next(3)];
                            bool kept = page.Rekey(i, Key45(m));
                            Check(kept || !m.Swap, "swap row recompiled the page");
                            recompile |= !kept;
                            break;
                    }
                }
                if (recompile) Compile();
                Update();
                Verify();
            }
        }
    }

    private static void Guard45()
    {
        var modules = Registry45();
        bool Active() => RenderGuard.Active<AlphaMaskObbZeroAllocModule>();
        Check(!Active(), "empty registry");
        IPotatoModule mask = new AlphaMaskObbZeroAllocModule(), filter = new FilterRenderOptModule(), cull = new RenderCullingModule();
        modules.AddRange(new[] { filter, cull, mask });
        Check(Active() && Active() && RenderGuard.Active<FilterRenderOptModule>(), "applied module");
        modules.Reverse();
        Check(Active() && RenderGuard.Active<FilterRenderOptModule>() && RenderGuard.Active<RenderCullingModule>(), "reordered module");
        modules.Remove(mask);
        Check(!Active() && RenderGuard.Active<RenderCullingModule>(), "removed module");
        modules.Clear();
        Check(!Active() && !RenderGuard.Active<RenderCullingModule>(), "unapplied registry");
        modules.Add(mask);
        Check(Active(), "reapplied module");
        Registry45();
        Check(!Active(), "replaced registry");
    }

    private static void Uniforms45()
    {
        var effects = new MonoBehaviour[] { New45<CameraFilterPack_Glow_Glow>(), New45<CameraFilterPack_Glow_Glow_Color>(),
            New45<CameraFilterPack_Blur_Tilt_Shift>(), New45<CameraFilterPack_Blur_Tilt_Shift_Hole>(), New45<CameraFilterPack_Blur_Tilt_Shift_V>() };
        Material direct = New45<Material>(1), gated = New45<Material>(2);
        foreach (var effect in effects)
        {
            var r = new System.Random(45);
            foreach (var values in uniforms45) values.Clear();
            var state = new FilterRenderOptModule.Uniforms();
            var v = new float[4];
            for (int step = 0; step < 200; step++)
            {
                bool change = step % 10 == 0;
                if (change) v[r.Next(4)] = r.Next(3) == 0 ? -0f : Next45(r, 0, 1);
                if (change && effect is CameraFilterPack_Glow_Glow_Color color) color.GlowColor = new Color(Next45(r, 0, 1), 0, 0, 1);
                if (change && effect is CameraFilterPack_Blur_Tilt_Shift_Hole hole) hole.PositionY = Next45(r, 0, 1);
                int divisor = 1 + step / 50;
                FilterReflectionAndBlitFixModule.Upload(effect, direct, null, step, divisor, v[0], v[1], v[2], v[3]);
                int before = writes45;
                FilterReflectionAndBlitFixModule.Upload(effect, gated, state, step, divisor, v[0], v[1], v[2], v[3]);
                Check(change || writes45 - before == 1, "unchanged uniforms were written");
                Check(uniforms45[0].Count >= 5 && uniforms45[0].Count == uniforms45[1].Count &&
                    uniforms45[0].All(p => uniforms45[1][p.Key].Equals(p.Value)), "gated uniform values");
            }
        }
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
