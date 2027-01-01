using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using ADOFAI;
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
            Uploads45(1, 32);
            Uploads45(4, 256);
            Records45();
            SmallPrograms();
            OverdrawOpt45();
            Screens45();
            Guard45();
            Uniforms45();
            FocusSize();
            Hooks45();
            MaskBoxes();
            BlockParts();
            FastPaths45();
            ConstantLanes();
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
            Visible = true, Tile = Vector2.one, Color = Color.white, Opacity = 1, Layer = 7,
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

    // SpriteRenderer clamps its colour and draws it from whole bytes, halves rounded up. TUF 2247 sets a vignette to 4000% opacity.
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
            // 30% and 70% fall on a half, where Color32 rounds to the even byte.
            if (i % 10 == 2) (s.Color.a, s.Opacity) = (1, i % 20 == 2 ? .3f : .7f);
            var tint = convert(s);
            var stock = s.Color;
            stock.a *= s.Opacity;
            for (int c = 0; c < 4; c++)
                Check(tint[c] == (byte)(Math.Min(Math.Max(stock[c], 0), 1) * 255f + .5f) / 255f, "sprite tint " + i + " " + c);
        }
    }

    // Each buffer of a view must hold every record after its turn, whether one buffer takes all turns or several share them.
    private static void Uploads45(int buffers, int gap)
    {
        const int slots = 3001;
        var type = AccessTools.Inner(AccessTools.Inner(typeof(DecoBatch), "View"), "Edits");
        object edits = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { slots, gap, buffers }, null);
        var add = AccessTools.Method(type, "Add");
        var clear = AccessTools.Method(type, "Clear");
        var collect = AccessTools.Method(type, "Collect");
        var stale = AccessTools.Field(type, "Stale");
        var r = new System.Random(buffers);
        var data = new int[slots];
        var ring = Enumerable.Range(0, buffers).Select(_ => new int[slots]).ToArray();
        long sent = 0, edited = 0;
        for (int frame = 1, turn = 0; frame <= 400; frame++)
        {
            for (int n = r.Next(12); n > 0; n--)
            {
                int at = r.Next(slots), end = Math.Min(slots, at + r.Next(1, 40));
                for (; at < end; at++, edited++)
                {
                    data[at] = frame;
                    add.Invoke(edits, new object[] { turn, at });
                }
            }
            collect.Invoke(edits, null);
            var ranges = (DecoBatch.DecoPage.Ranges)stale.GetValue(edits);
            for (int i = 0; i < ranges.Count; i++)
            {
                var range = ranges.Items[i];
                Check(i == 0 || range.Start - ranges.Items[i - 1].End > gap, "upload gap " + frame);
                Array.Copy(data, range.Start, ring[turn], range.Start, range.End - range.Start);
                sent += range.End - range.Start;
            }
            Check(ring[turn].SequenceEqual(data), "upload " + buffers + " " + frame);
            turn = (turn + 1) % buffers;
            clear.Invoke(edits, new object[] { turn });
        }
        if (buffers == 1) Check(sent < edited * 2, "upload size " + sent + " " + edited);
    }

    private struct Model45
    {
        internal bool Active, Smooth, Swap;
        internal Texture2D Texture;
        internal DecoBatch.Quad Quad;
        internal Color Tint;
    }

    private static DecoBatch.Quad Quad45(System.Random r)
    {
        var p = new Vector3(Next45(r, -50, 50), Next45(r, -50, 50), 1);
        return new DecoBatch.Quad { A = p, B = p + new Vector3(0, 1), C = p + new Vector3(1, 1), D = p + new Vector3(1, 0) };
    }

    private static DecoBatch.Run Key45(in Model45 m) => new() { Texture = m.Texture, Smooth = m.Smooth, Tile = Vector2.one };

    private static void Records45()
    {
        foreach (int count in new[] { 1, 33, 700, 2100, 6000 })
        {
            var r = new System.Random(count);
            var textures = Enumerable.Range(0, 3).Select(_ => New45<Texture2D>()).ToArray();
            var model = Enumerable.Range(0, count).Select(i => new Model45 { Active = false, Smooth = i / 300 % 2 == 0,
                Swap = i % 97 == 5, Texture = textures[i / 90 % 3], Quad = Quad45(r), Tint = Color.white }).ToArray();
            var page = new DecoBatch.DecoPage(count, 1);
            void Compile() { for (int i = 0; i < count; i++) page.Compile(i, Key45(model[i]), model[i].Swap); }
            Compile();
            for (int i = 0; i < count; i++) page.Set(i, model[i].Active = true);
            var gpu = new DecoInstance[count];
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
                        else page.Write(i, model[i].Quad.A, model[i].Quad.B, model[i].Quad.C, model[i].Quad.D, model[i].Tint);
                    }
                }
                int records = 0;
                for (int i = 0; i < page.RecordRanges.Count; i++)
                {
                    var range = page.RecordRanges.Items[i];
                    Array.Copy(page.Records, range.Start, gpu, range.Start, range.End - range.Start);
                    records += range.End - range.Start;
                }
                page.Uploaded();
                Check(gpu.SequenceEqual(page.Records), "record ranges");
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
                    int used = page.Runs[n].Used;
                    for (int i = run.Start; i < run.End; i++)
                    {
                        var g = gpu[i];
                        bool area = !((Vector3)g.A).Equals((Vector3)g.B) || !((Vector3)g.A).Equals((Vector3)g.C);
                        Check(area == model[i].Active, "hidden record area");
                        if (!area) continue;
                        Check(run.Matches(Key45(model[i])), "run key");
                        Check(page.Index[i] < used && used <= DecoBatch.Run.Textures, "images of a draw");
                        var q = model[i].Quad;
                        var t = model[i].Tint;
                        Check(((Vector3)g.A).Equals(q.A) && ((Vector3)g.B).Equals(q.B) && ((Vector3)g.C).Equals(q.C) &&
                            ((Vector3)g.D).Equals(q.D) && g.A.w == t.a && g.B.w == t.r && g.C.w == t.g && g.D.w == t.b, "record contents");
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
            foreach (int i in new[] { 0, Math.Min(10, count - 1) })
            {
                model[i].Tint.a = .25f;
                page.Change(i);
            }
            Check(Update() == Math.Min(count, 2), "records between two edits are not sent");
            int runs = page.RunCount;
            for (int i = 0; i < count; i++)
            {
                model[i].Tint = new Color(Next45(r, 0, 1), Next45(r, 0, 1), Next45(r, 0, 1), Next45(r, 0, 1));
                page.Change(i);
            }
            Update();
            Check(page.RunCount == runs, "tint split a run");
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
                    switch (step % 40 == 0 ? 0 : r.Next(4))
                    {
                        case 0: page.Set(i, m.Active = step % 80 != 0 && !m.Active); break;
                        case 1: m.Quad = Quad45(r); page.Change(i); break;
                        case 2: m.Tint.a = Next45(r, 0, 1); page.Change(i); break;
                        case 3:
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

    private delegate int Small(in DecoBatch.Run run, int bound, bool hwBlend);

    // A draw gets the smallest program with room for its images. One that is large enough stays.
    private static void SmallPrograms()
    {
        var view = AccessTools.Inner(typeof(DecoBatch), "View");
        var small = AccessTools.MethodDelegate<Small>(AccessTools.DeclaredMethod(view, "Small"));
        var capacity = AccessTools.MethodDelegate<Func<int, DecorationBlendMode, int>>(AccessTools.DeclaredMethod(view, "Capacity"));
        FieldInfo programs = AccessTools.Field(typeof(DecoBatch), "smallPrograms"),
            blendCells = AccessTools.Field(typeof(DecoBatch), "blendCellPrograms"),
            cells = AccessTools.Field(typeof(DecoBatch), "cells");
        var slots = (Dictionary<int, int>)AccessTools.Field(typeof(DecoBatch), "cellSlots").GetValue(null);
        // Every second image has known empty parts.
        // The native side of a texture begins with its ID here.
        var natives = Marshal.AllocHGlobal(16 * sizeof(int));
        for (int i = 0; i < 16; i++) Marshal.WriteInt32(natives, i * sizeof(int), i + 1);
        var textures = Enumerable.Range(0, 16).Select(i => New45<Texture2D>((long)natives + i * sizeof(int))).ToArray();
        for (int i = 0; i < textures.Length; i++) slots.Add(textures[i].GetInstanceID(), i % 2 * (i + 1));
        try
        {
            cells.SetValue(null, New45<RenderTexture>(1));
            DecoBatch.Run Draw(int used, int empty)
            {
                var run = new DecoBatch.Run { Used = used, Keys = new DecoBatch.Run[DecoBatch.Run.Textures] };
                for (int i = 0; i < run.Keys.Length; i++)
                    run.Keys[i] = new DecoBatch.Run { Texture = textures[i * 2 + (i == used - 1 ? empty : 1)], Smooth = i < used, Tile = Vector2.one, End = 1 };
                for (int i = 0; i < used - 1; i++) run.Keys[i].Texture = textures[i * 2];
                return run;
            }
            Check(small(Draw(1, 0), 0, false) == 0, "image program without a bundle");
            programs.SetValue(null, new Shader[8]);
            blendCells.SetValue(null, new Shader[6]);
            for (int used = 1; used <= DecoBatch.Run.Textures; used++)
                for (int empty = 0; empty < 2; empty++)
                {
                    var run = Draw(used, empty);
                    int least = small(run, 0, false);
                    Check(least != 0 && capacity(least, DecorationBlendMode.None) >= used && capacity(least, DecorationBlendMode.None) < used * 2 && least > 4 == (empty == 1), $"image program {least} for {used} {empty}");
                    for (int bound = 1; bound <= 8; bound++)
                    {
                        bool fits = capacity(bound, DecorationBlendMode.None) >= used && (bound > 4 || empty == 0);
                        Check(small(run, bound, false) == (fits ? bound : least), $"bound image program {bound} for {used} {empty}");
                    }
                    run.Keys[used - 1].Smooth = false;
                    Check(small(run, 0, false) == 0 && small(run, 8, false) == 0, "point sampling needs the full program");
                    run.Keys[used - 1].Smooth = true;
                    Check(small(run with { Blend = DecorationBlendMode.Screen }, 0, false) == empty, "grab blend cells selection");
                    Check(small(run with { Blend = DecorationBlendMode.LinearDodge }, 0, true) == (used == 1 ? (empty == 1 ? 3 : 2) : (empty == 1 ? 5 : 4)), "hw add program selection");
                    Check(small(run with { Blend = DecorationBlendMode.Screen }, 0, true) == (empty == 1 ? 5 : 4), "hw screen program selection");
                }
            // A draw remembers how many keys its choice looked at, so one more image asks again.
            var slotsType = view.GetNestedType("Slots", AccessTools.all);
            var draws = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(slotsType);
            var parts = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(DecoBatch.DecoPage));
            AccessTools.Field(typeof(DecoBatch.DecoPage), "Runs").SetValue(parts, new[] { Draw(2, 1) });
            AccessTools.Field(slotsType, "page").SetValue(draws, parts);
            AccessTools.Field(slotsType, "looked").SetValue(draws, new int[0]);
            Check((int)AccessTools.DeclaredMethod(slotsType, "Program").Invoke(draws, new object[] { 0, 0 }) == 6 &&
                ((int[])AccessTools.Field(slotsType, "looked").GetValue(draws))[0] == 2, "program of a draw");
        }
        finally
        {
            programs.SetValue(null, null);
            blendCells.SetValue(null, null);
            cells.SetValue(null, null);
            slots.Clear();
            Marshal.FreeHGlobal(natives);
        }
    }

    private static void OverdrawOpt45()
    {
        var shape = new DecoBatch.Shape
        {
            Local = new DecoBatch.Quad { A = new(-2, -1), B = new(-2, 1), C = new(2, 1), D = new(2, -1) },
            A = new(0, 0), B = new(0, 1), C = new(1, 1), D = new(1, 0)
        };
        shape.Trim(new RectInt(16, 32, 32, 16));
        var cut = shape.Trimmed;
        Check(cut.TrimOrigin == new Vector2(.25f, .5f) && cut.TrimScale == new Vector2(.5f, .25f), "dyadic trim metadata");
        Check(cut.Local.A == new Vector3(-1, 0, 0) && cut.Local.C == new Vector3(1, .5f, 0), "dyadic trim local corners");
        Check(cut.A == new Vector2(.25f, .5f) && cut.C == new Vector2(.75f, .75f), "dyadic trim uv");
        shape.Trim(new RectInt(0, 0, 1, 1));
        Check(ReferenceEquals(shape.Trimmed, cut), "trim is idempotent");
        // An event can give a trimmed image to a row that repeats it or samples it by point.
        Check(shape.Local.A == new Vector3(-2, -1, 0) && shape.C == new Vector2(1, 1) && shape.TrimScale == Vector2.one, "the whole image stays");
        var plain = new DecoState { Smooth = true, Tile = Vector2.one };
        Check(ReferenceEquals(shape.For(plain), cut) && ReferenceEquals(cut.For(plain), cut), "a plain row leaves the border out");
        Check(ReferenceEquals(shape.For(plain with { Tile = new Vector2(2, 1) }), shape) && ReferenceEquals(shape.For(plain with { Tile = new Vector2(1, 2) }), shape) &&
            ReferenceEquals(shape.For(plain with { Smooth = false }), shape), "a repeating or point sampled row keeps the whole image");

        var view = AccessTools.Inner(typeof(DecoBatch), "View");
        var covers = AccessTools.DeclaredMethod(view, "CoversViewport");
        bool full = (bool)covers.Invoke(null, new object[] { -2f, -2f, 4f, 0f, 0f, 4f, 1f / 16f, .1f, .9f, .1f, .9f });
        bool partial = (bool)covers.Invoke(null, new object[] { -2f, -2f, 4f, 0f, 0f, 4f, 1f / 16f, .1f, .6f, .1f, .9f });
        Check(full && !partial, "viewport cover detection");

        var page = new DecoBatch.DecoPage(64, 1);
        page.Set(3, true);
        page.Set(35, true);
        Check(page.ActiveWord(0) == (1u << 3) && page.ActiveWord(1) == (1u << 3), "active word masks");
    }

    private delegate int LayerName45(ref (IntPtr Text, int Length) name);
    private static readonly LayerName45 layer45 = (ref (IntPtr Text, int Length) name) => name.Length;

    // A blended row reads the screen under its depth: natives between two depths and opaque rows must not change what it sees.
    private static void Screens45()
    {
        // "Bg" lies below "Default".
        mono_add_internal_call("UnityEngine.SortingLayer::GetLayerValueFromName_Injected", layer45);
        FieldInfo Field(string name) => AccessTools.Field(typeof(DecoBatch), name);
        var view = AccessTools.Inner(typeof(DecoBatch), "View");
        var slots = AccessTools.Inner(view, "Slots");
        // Rows 0 to 4 have the depths 40 to 0. Row 5 is a text between 40 and 30, row 6 a native blended image at 20.
        int[] depths = { 40, 30, 20, 10, 0, 35, 20 };
        var store = new DecoStore(depths.Length);
        var map = new Dictionary<int, HashSet<int>>();
        for (int i = 0; i < depths.Length; i++)
        {
            store.At(i) = new DecoState { Source = new LevelEvent(0, i == 5 ? LevelEventType.AddText : LevelEventType.AddDecoration), Color = Color.white, Opacity = 1, Tile = Vector2.one, Layer = 7 };
            int slot = DecoStore.Slot(depths[i]);
            if (!map.TryGetValue(slot, out var set)) map.Add(slot, set = new());
            set.Add(i);
        }
        AccessTools.Property(typeof(DecoStore), "Slots").SetValue(store, map);
        AccessTools.Field(typeof(DecoStore), "blending").SetValue(store, new[] { false, false, false, false, false, false, true });
        DecoBatch.owner = store;
        DecoBatch.rows = new DecoBatch.Row[depths.Length];
        for (int i = 0; i < 5; i++) DecoBatch.rows[i].Owned = true;
        Field("effective").SetValue(null, new uint[1]);
        Field("pending").SetValue(null, new int[depths.Length]);
        Field("marks").SetValue(null, new DecoDirty[depths.Length]);
        var occlusion = Field("occlusion");
        try
        {
            occlusion.SetValue(null, true);
            AccessTools.Method(typeof(DecoBatch), "CompileSlots").Invoke(null, new object[] { store });
            AccessTools.Method(typeof(DecoBatch), "CompileRanks").Invoke(null, null);
            string Barriers() => string.Concat(((bool[])Field("barrierBefore").GetValue(null)).Select(b => b ? '1' : '0'));
            Check(((int[])Field("ranks").GetValue(null)).SequenceEqual(Enumerable.Range(0, 5)), "depth ranks");
            Check(Barriers() == "11110", "natives between depths: " + Barriers());

            object eyes = FormatterServices.GetUninitializedObject(view);
            void Set(string name, object value) => AccessTools.Field(view, name).SetValue(eyes, value);
            var direct = Array.CreateInstance(slots, 5);
            for (int i = 0; i < 5; i++) direct.SetValue(FormatterServices.GetUninitializedObject(slots), i);
            Set("direct", direct);
            Set("index", Enumerable.Repeat(1, depths.Length).ToArray());
            Set("location", Enumerable.Range(1, depths.Length).Select(i => (i, 0)).ToArray());
            Set("mask", 1 << 7);
            var opaque = AccessTools.DeclaredMethod(view, "Opaque");
            string Opaque() => string.Concat(Enumerable.Range(0, 5).Select(i => (bool)opaque.Invoke(eyes, new object[] { i }) ? '1' : '0'));
            Check(Opaque() == "11011", "opaque rows beside a native blended one: " + Opaque());
            foreach (string name in new[] { "Visible", "wantsGrab" }) AccessTools.Field(slots, name).SetValue(direct.GetValue(1), true);
            Check(Opaque() == "10011", "opaque rows at a depth that copies the screen: " + Opaque());

            // The upper right corner of the screen is the lower left one of row 0, and row 1 lies beyond it.
            var quads = new DecoBatch.Quad[depths.Length];
            for (int i = 0; i < 2; i++) quads[i] = new() { A = new(i + .5f, i + .5f), B = new(i + .5f, i + 1.5f), C = new(i + 1.5f, i + 1.5f), D = new(i + 1.5f, i + .5f) };
            Set("quads", quads);
            Set("ids", new[] { 0, 1 });
            Set("used", 2);
            Set("screen", Matrix4x4.identity);
            var candidates = Array.CreateInstance(AccessTools.Inner(view, "Candidate"), 4);
            Set("candidates", candidates);
            AccessTools.DeclaredMethod(view, "Choose").Invoke(eyes, null);
            float Area(int i) => (float)AccessTools.Field(candidates.GetType().GetElementType(), "Area").GetValue(candidates.GetValue(i));
            Check(Area(0) == .0625f && Area(1) == 0, $"rows beyond the upper right corner: {Area(0)} {Area(1)}");

            ((System.Collections.IList)Field("views").GetValue(null)).Add(eyes);
            DecoBatch.Remove(4);
            Check(Barriers() == "11111" && ((bool[])Field("nativeAtSlot").GetValue(null))[4], "a row that turns native: " + Barriers());
            Check((bool)AccessTools.Field(slots, "moved").GetValue(direct.GetValue(4)), "its depth is checked again");

            // A quad covering the full viewport sets coverRank and emits no GPU depth quad; one below coverRank is skipped.
            var fullShape = (DecoBatch.Shape)FormatterServices.GetUninitializedObject(typeof(DecoBatch.Shape));
            fullShape.Extent = Vector2.one;
            fullShape.TrimScale = Vector2.one;
            fullShape.Opaque = new DecoBatch.OpaqueParts { Requested = true, Ready = true, Rects = new[] { new RectInt(0, 0, DecoBatch.OpaqueCells, DecoBatch.OpaqueCells) } };
            quads[2] = new() { A = new(-2, -2), B = new(-2, 2), C = new(2, 2), D = new(2, -2) };
            quads[3] = new() { A = new(0, 0), B = new(0, .5f), C = new(.5f, .5f), D = new(.5f, 0) };
            quads[1] = new() { A = new(0, 0), B = new(0, .5f), C = new(.5f, .5f), D = new(.5f, 0) };
            Set("corners", new Vector3[32]);
            Set("cornerCount", 0);
            var place = AccessTools.DeclaredMethod(view, "Place");
            var pArgs = new object[] { 3, fullShape, 500f, 500f, -1 };
            place.Invoke(eyes, pArgs);
            int afterTop = (int)AccessTools.Field(view, "cornerCount").GetValue(eyes);
            Check(afterTop == 4 && (int)pArgs[4] == -1, $"partial above cover emits 4 corners: {afterTop}");
            pArgs[0] = 2;
            place.Invoke(eyes, pArgs);
            int afterFull = (int)AccessTools.Field(view, "cornerCount").GetValue(eyes);
            Check(afterFull == 4 && (int)pArgs[4] == 2, $"full cover emits 0 corners and sets coverRank=2: {afterFull} {pArgs[4]}");
            pArgs[0] = 1;
            place.Invoke(eyes, pArgs);
            int afterBelow = (int)AccessTools.Field(view, "cornerCount").GetValue(eyes);
            Check(afterBelow == 4, $"below coverRank skipped: {afterBelow}");
        }
        finally
        {
            ((System.Collections.IList)Field("views").GetValue(null)).Clear();
            occlusion.SetValue(null, false);
            DecoBatch.Clear();
        }
    }

    private static void Guard45()
    {
        var modules = Registry45();
        bool Active() => RenderGuard.Active<FilterGpuPassModule>();
        Check(!Active(), "empty registry");
        IPotatoModule mask = new FilterGpuPassModule(), filter = new FilterRenderOptModule(), cull = new RenderCullingModule();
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

    // Every filter of the game writes its uniforms by number, with the values and the order of the game.
    private static void NumberedPatched()
    {
        var rewrite = AccessTools.Method(typeof(FilterRenderOptModule), "Rewrite");
        var ids = (Dictionary<string, int>)AccessTools.Field(typeof(FilterRenderOptModule), "ids").GetValue(null);
        int filters = 0;
        foreach (var type in typeof(CameraFilterPack_Glow_Glow).Assembly.GetTypes().Concat(typeof(scrCamera).Assembly.GetTypes()))
        {
            if (!typeof(MonoBehaviour).IsAssignableFrom(type) || FilterGpuPassModule.Render(type) is not { } method) continue;
            static bool Writes(CodeInstruction c) => c.operand is MethodInfo m && m.Name.StartsWith("Set") &&
                (m.DeclaringType == typeof(Material) || m.DeclaringType == typeof(FilterRenderOptModule));
            var stock = PatchProcessor.GetOriginalInstructions(method);
            var code = ((IEnumerable<CodeInstruction>)rewrite.Invoke(null,
                new object[] { PatchProcessor.GetOriginalInstructions(method), method, PatchProcessor.CreateILGenerator(method) })).ToList();
            var before = stock.Where(Writes).Select(c => ((MethodInfo)c.operand).Name).ToArray();
            if (before.Length == 0) continue;
            filters++;
            Check(before.SequenceEqual(code.Where(Writes).Select(c => ((MethodInfo)c.operand).Name)), type.Name + " writes");
            // A name that is put together keeps its text.
            Check(code.Any(c => c.operand is MethodInfo { Name: "Concat" }) ||
                !code.Any(c => Writes(c) && ((MethodInfo)c.operand).GetParameters()[0].ParameterType == typeof(string)), type.Name + " names");
            // The game's own constants count on both sides.
            int[] Numbers(List<CodeInstruction> list) => list.Select(c => c.operand is int id && c.opcode == System.Reflection.Emit.OpCodes.Ldc_I4 ? id :
                c.operand is string name && ids.TryGetValue(name, out int own) ? own : 0).Where(ids.ContainsValue).ToArray();
            Check(Numbers(stock).SequenceEqual(Numbers(code)), type.Name + " numbers");
        }
        Check(filters > 200, "filters numbered");
    }

    // The focus shaders add samples in steps of 0.2 until they reach their size, which the game rounds to such a step.
    // One compiled form of the shader adds the steps up, another multiplies: both must take the samples of the first one.
    internal static void FocusPatched()
    {
        foreach (var type in new[] { typeof(CameraFilterPack_Blur_Focus), typeof(CameraFilterPackLegacy_Blur_Focus) })
            Check(PatchProcessor.GetCurrentInstructions(AccessTools.DeclaredMethod(type, "OnRenderImage"))
                .Count(c => c.operand is System.Reflection.MethodInfo { Name: "SteadySize" }) == 1, type.Name + " size");
        // The uniform cache still covers its four plain numbers: both centres, size and circle.
        Check(PatchProcessor.GetCurrentInstructions(AccessTools.DeclaredMethod(typeof(CameraFilterPackLegacy_Blur_Focus), "OnRenderImage"))
            .Count(c => c.Calls(AccessTools.DeclaredMethod(typeof(FilterRenderOptModule), "SetFloat"))) == 4, "focus uniform cache");
    }

    // A filter may only rest when its hook can leave the pass out, and when the game's own method does nothing beside drawing
    // that a later frame would miss. FilterFusion advances TimeX itself.
    internal static void RestingPatched()
    {
        NumberedPatched();
        var ask = AccessTools.DeclaredMethod(typeof(FilterFusion), nameof(FilterFusion.Render));
        bool Asks(IEnumerable<CodeInstruction> code) => code.Any(c => c.Calls(ask));
        foreach (var type in FilterIdle.Rules.Keys)
        {
            var method = FilterGpuPassModule.Render(type);
            Check(Harmony.GetPatchInfo(method).Prefixes.Any(p => p.PatchMethod.Name == nameof(FilterRenderOptModule.Fuse)) !=
                PatchProcessor.GetCurrentInstructions(method).Any(c => c.Calls(ask) || c.operand is MethodInfo guard &&
                    guard.DeclaringType == typeof(FilterChain) && Asks(PatchProcessor.GetOriginalInstructions(guard))), type.Name + " asks once");
            // FilterChain.Remember does the rest of its work.
            if (type == typeof(UnityStandardAssets.ImageEffects.CameraMotionBlur)) continue;
            foreach (var code in PatchProcessor.GetOriginalInstructions(method))
                Check((code.opcode != System.Reflection.Emit.OpCodes.Stfld || ((FieldInfo)code.operand).Name == "TimeX") &&
                    code.opcode != System.Reflection.Emit.OpCodes.Stsfld &&
                    (code.operand as MethodBase)?.DeclaringType != typeof(UnityEngine.Random), $"{type.Name} keeps {code.operand}");
        }
    }

    private static int Hooked(int value) => value;
    private static void Adjusts(object __instance, out int __state) => __state = 1;
    private static void Restores(int __state) { }
    private static void Sees(int value) { }
    private static void Answers(ref int __result) => __result++;
    private static bool Skips() => true;
    private static IEnumerable<CodeInstruction> Rewrites(IEnumerable<CodeInstruction> code) => code;

    // Which hooks of another mod leave the arguments of a call to Potato.
    private static void Hooks45()
    {
        var target = AccessTools.DeclaredMethod(typeof(VirtualFixture), nameof(Hooked));
        var other = new Harmony("another.mod");
        void With(bool allowed, string prefix = null, string postfix = null, string transpiler = null)
        {
            static HarmonyMethod Hook(string name) => name == null ? null : new HarmonyMethod(typeof(VirtualFixture), name);
            other.Patch(target, Hook(prefix), Hook(postfix), Hook(transpiler));
            Check(RenderGuard.Private(target) == allowed && !RenderGuard.Exclusive(target), $"hooks {prefix} {postfix} {transpiler}");
            other.UnpatchAll(other.Id);
        }
        Check(RenderGuard.Private(target) && !RenderGuard.Private(null), "no hooks");
        With(true, nameof(Adjusts), nameof(Restores));
        With(false, nameof(Sees));
        With(false, nameof(Adjusts), nameof(Answers));
        With(false, nameof(Skips));
        With(false, transpiler: nameof(Rewrites));
        Check(RenderGuard.Private(target) && RenderGuard.Exclusive(target), "hooks removed");
    }

    private static void FocusSize()
    {
        int Added(float size)
        {
            int n = 0;
            for (float sum = 0; !(sum >= size); n++) sum = (float)(sum + .2f);
            return n;
        }
        int Multiplied(float size) => (int)Math.Ceiling((double)size / (double).2f);
        int unsure = 0;
        for (int step = 1; step <= 60; step++)
        {
            float size = Mathf.Round(step) * .2f, steady = FilterReflectionAndBlitFixModule.SteadySize(size);
            if (Multiplied(size) != Added(size)) unsure++;
            Check(Added(steady) == Added(size) && Multiplied(steady) == Added(size), $"focus samples {size}: {Added(steady)} and {Multiplied(steady)} of {Added(size)}");
            Check(Math.Abs(steady / size - 1) < 3e-5f, $"focus size {size} became {steady}");
        }
        Check(unsure == 27, $"focus sizes with two sample counts: {unsure}");
        foreach (float kept in new[] { 0f, -1f, .3f, 1.1f, 1e9f, float.NaN, float.PositiveInfinity })
            Check(FilterReflectionAndBlitFixModule.SteadySize(kept).Equals(kept), "focus size changed: " + kept);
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
    [DllImport("__Internal")]
    static extern void mono_add_internal_call(string name, LayerName45 callback);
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

    private static T New45<T>(long pointer = 0) where T : UnityEngine.Object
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

    private static void FastPaths45()
    {
        var r = new System.Random(145);
        var image = Shape45(1.37f, .61f, null);

        // 1. Identity parent Linear.Compile + Linear.Place parity (including rotation == 0 and -0f).
        var idPose = new DecoBatch.Pose
        {
            Camera = New45<Camera>(1), Pixels = new Rect(0, 0, 1280, 720), Eye = new Vector2(12.5f, -7.25f),
            Angle = 0, Ortho = 5, Zoom = 1, Aspect = 720f / 1280,
            Parent = Matrix4x4.identity, Inverse = Matrix4x4.identity, ParentRotation = Quaternion.identity,
            Affine = true, Identity = true
        };
        for (int i = 0; i < 400; i++)
        {
            var s = Row45(r, i);
            s.Placement = DecPlacementType.Global;
            s.ChildPosition = s.ChildRotation = s.ChildScale = false;
            if (i % 4 == 0) { s.StartRotation = 0; s.Rotation = 0; s.LockRotation = false; }
            if (i == 1) { s.Position = new Vector2(-0f, -0f); s.Offset = new Vector2(-0f, -0f); s.Parallax = Vector2.zero; }
            if (i == 2) { s.Scale = new Vector2(float.PositiveInfinity, 1); s.StartRotation = s.Rotation = 0; s.LockRotation = false; }
            var line = default(DecoBatch.Linear);
            line.Compile(s, image, idPose);
            var a = DecoBatch.Corners(s, image, idPose);
            var b = line.Corners(s, image, idPose);
            Check(Bits45(a.A, b.A) && Bits45(a.B, b.B) && Bits45(a.C, b.C) && Bits45(a.D, b.D), $"identity corners {i}");
        }

        // 2. Ortho 2D Intersects and Outside fast paths vs 6-plane reference.
        foreach (float angle in new[] { 0f, 37f, 90f, 180f })
        {
            var pose = Pose45(new Vector2(3, -4), angle, 5);
            var planes = Planes45(pose);
            for (int i = 0; i < 500; i++)
            {
                var p = new Vector3(Next45(r, -25, 25), Next45(r, -25, 25), i % 10 == 0 ? Next45(r, -1200, 1200) : 5f);
                var q = new DecoBatch.Quad
                {
                    A = p,
                    B = p + new Vector3(Next45(r, -8, 8), Next45(r, -8, 8), i % 7 == 0 ? Next45(r, -50, 50) : 0),
                    C = p + new Vector3(Next45(r, -8, 8), Next45(r, -8, 8), i % 7 == 0 ? Next45(r, -50, 50) : 0),
                    D = p + new Vector3(Next45(r, -8, 8), Next45(r, -8, 8), i % 7 == 0 ? Next45(r, -50, 50) : 0)
                };
                if (i == 0) q.A.x = float.NaN;
                if (i == 1) q.B.z = float.PositiveInfinity;
                bool refOutside = false;
                for (int pi = 0; pi < 6; pi++)
                {
                    var pl = planes[pi];
                    int outCount = (pl.GetDistanceToPoint(q.A) < -.001f ? 1 : 0) + (pl.GetDistanceToPoint(q.B) < -.001f ? 1 : 0) +
                        (pl.GetDistanceToPoint(q.C) < -.001f ? 1 : 0) + (pl.GetDistanceToPoint(q.D) < -.001f ? 1 : 0);
                    if (outCount == 4) { refOutside = true; break; }
                }
                if (refOutside) Check(!DecoBatch.Intersects(q, planes), $"ortho intersects reject {angle}/{i}");

                var node = new DecoBatch.Node
                {
                    Min = new Vector3(Next45(r, -25, 25), Next45(r, -25, 25), Next45(r, -1200, 1200)),
                    Max = new Vector3(Next45(r, -25, 25), Next45(r, -25, 25), Next45(r, -1200, 1200)),
                    Mask = 1
                };
                node.Max = Vector3.Max(node.Min, node.Max);
                bool expectedOut = false;
                for (int pi = 0; pi < 6; pi++)
                {
                    var pl = planes[pi];
                    var n = pl.normal;
                    if (n.x * (n.x < 0 ? node.Min.x : node.Max.x) + n.y * (n.y < 0 ? node.Min.y : node.Max.y) +
                        n.z * (n.z < 0 ? node.Min.z : node.Max.z) + pl.distance < 0) { expectedOut = true; break; }
                }
                Check(DecoBatch.Outside(node, DecoBatch.FixedRows, pose, planes) == expectedOut, $"ortho outside {angle}/{i}");
            }
        }

        // 3. DecoBatch.Pop, DecoPage.Bounds(zOnly) + MoveAll, and multi-slot FindOffset.
        for (int b = 0; b < 32; b++)
        {
            uint m = 1u << b;
            Check(DecoBatch.Pop(ref m) == b && m == 0, $"pop bit {b}");
        }
        var page = new DecoBatch.DecoPage(96, 1);
        var tex = New45<Texture2D>();
        for (int i = 0; i < 96; i++)
        {
            page.Compile(i, new DecoBatch.Run { Texture = tex, Smooth = true, Tile = Vector2.one }, false);
            page.Set(i, true);
            float z = (i - 48) * .5f;
            page.Write(i, new Vector3(i, 0, z), new Vector3(i, 1, z), new Vector3(i + 1, 1, z), new Vector3(i + 1, 0, z), Color.white);
        }
        var bz = page.Bounds(true);
        page.MoveAll();
        var bf = page.Bounds(false);
        Check(bz.center.z == bf.center.z && bz.size.z == bf.size.z, "planar zOnly bounds");
        page.Write(0, new Vector3(-500, 0, 0), new Vector3(-500, 1, 0), new Vector3(-499, 1, 0), new Vector3(-499, 0, 0), Color.white);
        var bz2 = page.Bounds(true);
        page.MoveAll();
        var bf2 = page.Bounds(false);
        Check(bz2.center.z == bf2.center.z && bz2.size.z == bf2.size.z && bf2.min.x < -499, "planar to full bounds transition");
        var slotStore = new DecoStore(3);
        var slotMap = new Dictionary<int, HashSet<int>>();
        for (int s = 0; s < 24; s++)
        {
            var set = new HashSet<int> { 2 };
            if (s < 5) set.Add(1);
            if (s == 0) set.Add(0);
            slotMap[s * 3 - 20] = set;
        }
        AccessTools.Property(typeof(DecoStore), "Slots").SetValue(slotStore, slotMap);
        DecoBatch.owner = slotStore;
        DecoBatch.rows = new DecoBatch.Row[3];
        for (int i = 0; i < 3; i++) DecoBatch.rows[i].Owned = true;
        AccessTools.Method(typeof(DecoBatch), "CompileSlots").Invoke(null, new object[] { slotStore });
        var findOffset = AccessTools.Method(typeof(DecoBatch), "FindOffset");
        for (int s = 0; s < 24; s++)
        {
            int key = s * 3 - 20;
            var got2 = ((int Page, int Offset))findOffset.Invoke(null, new object[] { 2, key });
            Check(got2.Page == s, $"binary FindOffset {s}");
            if (s < 5)
            {
                var got1 = ((int Page, int Offset))findOffset.Invoke(null, new object[] { 1, key });
                Check(got1.Page == s, $"linear FindOffset {s}");
            }
        }
        DecoBatch.Clear();

        // 4. VirtualDecorationScheduler fast paths vs VirtualTween.Sample.
        var schedType = typeof(VirtualDecorationScheduler);
        var sched = (VirtualDecorationScheduler)FormatterServices.GetUninitializedObject(schedType);
        void SetF(string k, object v) => AccessTools.Field(schedType, k).SetValue(sched, v);
        int width = (int)AccessTools.Field(schedType, "Width").GetRawConstantValue();
        int turn = (int)AccessTools.Field(schedType, "Turn").GetRawConstantValue();
        int resize = (int)AccessTools.Field(schedType, "Resize").GetRawConstantValue();
        int colorBit = (int)AccessTools.Field(schedType, "ColorBit").GetRawConstantValue();
        int opBit = (int)AccessTools.Field(schedType, "OpacityBit").GetRawConstantValue();
        int visBit = (int)AccessTools.Field(schedType, "Visibility").GetRawConstantValue();
        int parallaxBit = 1 << 11;
        int[] masks = { 3, 3, resize, resize, 3 | colorBit, 3 | colorBit, 3 | opBit, turn, turn | resize | colorBit | opBit, parallaxBit | visBit };
        var vstore = new DecoStore(masks.Length);
        var lanes = new VirtualTween[masks.Length * width];
        var pend = new int[masks.Length];
        var live = new int[masks.Length];
        var joints = Array.CreateInstance(schedType.GetNestedType("Joint", BindingFlags.NonPublic), masks.Length);
        for (int i = 0; i < masks.Length; i++)
        {
            live[i] = i;
            pend[i] = masks[i];
            for (int p = 0; p < width; p++)
            {
                if ((masks[i] & (1 << p)) == 0) continue;
                bool instant = i == 4;
                bool splitClock = i is 1 or 3 or 6 && (p == 1 || p == 8 || p == 10);
                lanes[i * width + p] = new VirtualTween
                {
                    From = new Vector4(i * .5f, p * .2f, .3f, .8f),
                    To = new Vector4(i * 1.5f + 2, p * .4f + .1f, .7f, .2f),
                    Start = splitClock ? .2 : .1,
                    Duration = instant ? 0f : splitClock ? .8f : .5f,
                    Ease = p == 10 ? DG.Tweening.Ease.OutQuad : DG.Tweening.Ease.InOutSine
                };
            }
        }
        SetF("logical", vstore); SetF("count", masks.Length); SetF("live", live);
        SetF("pending", pend); SetF("lanes", lanes); SetF("joints", joints);
        foreach (double song in new[] { 0.0, 0.35, 0.7, 2.0 })
        {
            sched.Tick(song);
            for (int i = 0; i < masks.Length; i++)
            {
                ref var row = ref vstore.At(i);
                int m = masks[i];
                if ((m & 1) != 0) Check(row.Position.x == lanes[i * width + 0].Sample(song, out _).x, $"sched X {song}/{i}");
                if ((m & 2) != 0) Check(row.Position.y == lanes[i * width + 1].Sample(song, out _).x, $"sched Y {song}/{i}");
                if ((m & (1 << 6)) != 0) Check(row.Rotation == lanes[i * width + 6].Sample(song, out _).x, $"sched Rot {song}/{i}");
                if ((m & (1 << 7)) != 0) Check(row.Scale.x == lanes[i * width + 7].Sample(song, out _).x, $"sched SX {song}/{i}");
                if ((m & (1 << 8)) != 0) Check(row.Scale.y == lanes[i * width + 8].Sample(song, out _).x, $"sched SY {song}/{i}");
                if ((m & colorBit) != 0) Check(row.Color.Equals((Color)lanes[i * width + 9].Sample(song, out _)), $"sched Color {song}/{i}");
                if ((m & opBit) != 0) Check(row.Opacity == lanes[i * width + 10].Sample(song, out _).x, $"sched Op {song}/{i}");
                if ((m & parallaxBit) != 0) Check(row.Parallax.Equals((Vector2)lanes[i * width + 11].Sample(song, out _)), $"sched Par {song}/{i}");
            }
        }
        for (int i = 0; i < masks.Length; i++) Check(pend[i] == 0, $"sched finished {i}");

        // 5. FrustumCull precomputed planes parity.
        var frustum = new FrustumCull();
        float f = 1f / Mathf.Tan(30f * Mathf.Deg2Rad), aspect = 16f / 9f, zn = .5f, zf = 200f;
        var proj = new Matrix4x4 { m00 = f / aspect, m11 = f, m22 = -(zf + zn) / (zf - zn), m23 = -2 * zf * zn / (zf - zn), m32 = -1 };
        Matrix4x4 vp = proj * Matrix4x4.TRS(new Vector3(4, -3, -15), Quaternion.Euler(10, -8, 15), Vector3.one).inverse;
        frustum.Set(in vp);
        var refPlanes = new Vector4[6];
        for (int i = 0; i < 3; i++) { refPlanes[2 * i] = vp.GetRow(3) + vp.GetRow(i); refPlanes[2 * i + 1] = vp.GetRow(3) - vp.GetRow(i); }
        for (int i = 0; i < 300; i++)
        {
            var min = new Vector3(Next45(r, -40, 40), Next45(r, -40, 40), Next45(r, -50, 250));
            var max = min + new Vector3(Next45(r, 0, 10), Next45(r, 0, 10), Next45(r, 0, 10));
            bool expOut = false;
            for (int p = 0; p < 6; p++)
            {
                var pl = refPlanes[p];
                double d = (double)pl.x * (pl.x < 0 ? min.x : max.x) + (double)pl.y * (pl.y < 0 ? min.y : max.y) + (double)pl.z * (pl.z < 0 ? min.z : max.z) + pl.w;
                if (d < -1e-5 * (1 + Math.Abs(pl.w))) { expOut = true; break; }
            }
            Check(frustum.Outside(in min, in max) == expOut, $"frustum outside {i}");
        }

        // 6. Scalar.PackColor32 bit-exact parity vs UnityEngine.Color32.op_Implicit(Color).
        float[] edgeFloats = { float.NaN, float.NegativeInfinity, -1f, -0.0001f, -0f, 0f, 1f / 510f, 1f / 255f, 0.5f, 254.5f / 255f, 1f, 1.001f, float.PositiveInfinity };
        foreach (float f0 in edgeFloats)
        {
            var c = new Color(f0, 1f - f0, f0 * 0.5f, f0);
            Color32 want = c, got = Scalar.PackColor32(in c);
            Check(want.r == got.r && want.g == got.g && want.b == got.b && want.a == got.a, $"PackColor32 edge {f0}");
        }
        for (int i = 0; i <= 510; i++)
        {
            float v = i / 510f;
            var c = new Color(v, v + 1e-6f, v - 1e-6f, Next45(r, -0.2f, 1.2f));
            Color32 want = c, got = Scalar.PackColor32(in c);
            Check(want.r == got.r && want.g == got.g && want.b == got.b && want.a == got.a, $"PackColor32 ramp {i}");
        }

        // 7. InputAndPlayerZeroAllocModule.Special replaces culture-sensitive string.StartsWith(string).
        var specialMethod = AccessTools.DeclaredMethod(typeof(InputAndPlayerZeroAllocModule), "Special");
        var cultureStarts = AccessTools.DeclaredMethod(typeof(string), nameof(string.StartsWith), new[] { typeof(string) });
        foreach (var target in new[]
        {
            AccessTools.DeclaredMethod(typeof(RDInputType_Keyboard), "CountSpecialInput"),
            AccessTools.DeclaredMethod(typeof(RDInputType_AsyncKeyboard), "GetSpecialInput", new[] { typeof(List<AsyncKeyCode>) })
        })
        {
            var il = PatchProcessor.GetOriginalInstructions(target);
            var gen = new System.Reflection.Emit.DynamicMethod("check", typeof(void), Type.EmptyTypes).GetILGenerator();
            var patched = ((IEnumerable<CodeInstruction>)specialMethod.Invoke(null, new object[] { il, target, gen })).ToList();
            Check(!patched.Any(op => op.Calls(cultureStarts)), $"Special left culture StartsWith on {target.Name}");
        }

        // 8. VirtualTween.Sample and VirtualDecorationScheduler Factor.Evaluate all-Ease parity (including Flash & Unset) vs live DOTween.
        var dtInit = AccessTools.Field(typeof(DG.Tweening.DOTween), "initialized");
        var dtTo = AccessTools.Method(typeof(DG.Tweening.DOTween), "To", new[]
        {
            typeof(DG.Tweening.Core.DOGetter<float>), typeof(DG.Tweening.Core.DOSetter<float>), typeof(float), typeof(float)
        });
        var dtEase = Array.Find(typeof(DG.Tweening.TweenSettingsExtensions).GetMethods(), m => m.Name == "SetEase" &&
            m.GetParameters().Length == 2 && m.GetParameters()[1].ParameterType == typeof(DG.Tweening.Ease)).MakeGenericMethod(typeof(DG.Tweening.Tween));
        bool oldDt = (bool)dtInit.GetValue(null);
        dtInit.SetValue(null, true);
        try
        {
            var eStore = new DecoStore(1);
            var eLanes = new VirtualTween[width];
            var ePend = new int[1];
            var eLive = new int[1];
            var eJoints = Array.CreateInstance(schedType.GetNestedType("Joint", BindingFlags.NonPublic), 1);
            SetF("logical", eStore); SetF("live", eLive); SetF("pending", ePend); SetF("lanes", eLanes); SetF("joints", eJoints);
            foreach (DG.Tweening.Ease ease in Enum.GetValues(typeof(DG.Tweening.Ease)))
            {
                if (ease is DG.Tweening.Ease.INTERNAL_Zero or DG.Tweening.Ease.INTERNAL_Custom) continue;
                float value = 0f;
                var tween = (DG.Tweening.Tween)dtTo.Invoke(null, new object[]
                {
                    (DG.Tweening.Core.DOGetter<float>)(() => value), (DG.Tweening.Core.DOSetter<float>)(x => value = x), 10f, 1f
                });
                dtEase.Invoke(null, new object[] { tween, ease });
                var vt = new VirtualTween { From = Vector4.zero, To = new Vector4(10f, 0, 0, 0), Start = 0, Duration = 1f, Ease = ease };
                eLanes[10] = vt;
                foreach (float t in new[] { 0.25f, 0.5f, 0.65f, 0.75f, 0.999f })
                {
                    DG.Tweening.TweenExtensions.Goto(tween, t);
                    float sample = vt.Sample(t, out _).x;
                    Check(Math.Abs(sample - value) < 1e-5f, $"VirtualTween.Sample {ease}@{t}: {sample} != {value}");
                    eLive[0] = 0; ePend[0] = opBit; SetF("count", 1);
                    eStore.At(0).Opacity = -1f;
                    sched.Tick(t);
                    Check(Math.Abs(eStore.At(0).Opacity - value) < 1e-5f, $"Factor.Evaluate {ease}@{t}: {eStore.At(0).Opacity} != {value}");
                }
                DG.Tweening.TweenExtensions.Kill(tween);
            }
        }
        finally { dtInit.SetValue(null, oldDt); }

        // 9. Closed-form Label.ScaleAt parity against iterative DOPunchScale reference.
        var label = new DOTweenBatchAndHudHandlesModule.Label();
        var scale0 = new Vector3(1.1f, 0.9f, 1f);
        var punch0 = new Vector3(0.35f, 0.25f, 0.1f);
        foreach (int vibrato in new[] { 2, 5, 10, 17 })
        foreach (float dur in new[] { 0.15f, 0.35f, 0.5f, 1f })
        foreach (float el in new[] { 0f, 0.5f, 1f })
        {
            int steps = Math.Max(2, (int)(vibrato * dur));
            float sum = 0f;
            for (int i = 1; i <= steps; i++) sum += dur * ((float)i / steps);
            float interval = dur / sum;
            label.scale = scale0; label.punch = punch0; label.duration = dur;
            label.steps = steps; label.elasticity = el; label.scaleU = (float)((double)steps * (steps + 1) / dur);
            for (int s = 0; s <= 40; s++)
            {
                float elapsed = dur * s / 40f;
                Vector3 got = label.ScaleAt(elapsed);
                Vector3 want = scale0;
                if (elapsed < dur)
                {
                    float total = 0f, amp = punch0.magnitude, dec = amp / steps;
                    Vector3 from = scale0;
                    for (int i = 0; i < steps; i++)
                    {
                        float len = dur * ((float)(i + 1) / steps) * interval;
                        Vector3 to = scale0 + (i == steps - 1 ? Vector3.zero : i == 0 ? punch0 :
                            (i & 1) != 0 ? -Vector3.ClampMagnitude(punch0, amp * el) : Vector3.ClampMagnitude(punch0, amp));
                        if (elapsed <= total + len)
                        {
                            float t = (elapsed - total) / len;
                            want = from + (to - from) * (-t * (t - 2f));
                            break;
                        }
                        from = to; total += len; amp -= dec;
                    }
                }
                Check((got - want).magnitude < 2e-6f, $"ScaleAt v={vibrato} d={dur} e={el} t={elapsed}: {got} != {want}");
            }
        }
        label.duration = 0f; label.scaleU = 0f;
        Check(label.ScaleAt(0f) == scale0 && label.ScaleAt(-1f) == scale0 && label.ScaleAt(1f) == scale0, "ScaleAt edge");

        // 10. DOTweenBatchAndHudHandlesModule.groups KeyComparer parity (string value equality, object reference equality).
        var keyCmp = (IEqualityComparer<object>)AccessTools.Field(
            typeof(DOTweenBatchAndHudHandlesModule).GetNestedType("KeyComparer", BindingFlags.NonPublic), "Instance").GetValue(null);
        string sa = new string(new[] { 't', 'i', 'c', 'k' }), sb = new string(new[] { 't', 'i', 'c', 'k' });
        object oa = new(), ob = new();
        Check(keyCmp.Equals(sa, sb) && keyCmp.GetHashCode(sa) == keyCmp.GetHashCode(sb), "KeyComparer string");
        Check(keyCmp.Equals(oa, oa) && !keyCmp.Equals(oa, ob) && !keyCmp.Equals(sa, oa), "KeyComparer object");

        // 11. AsciiIgnoreCase parity vs StringComparer.OrdinalIgnoreCase across ASCII, punctuation [..` and Unicode.
        string[] samples = { null, "", "a", "A", "tag_1", "TAG_1", "Tag_1", "[\\]^_`", "{|}~", "@", "abZ", "ABz",
            "한글Tag", "한글tag", "café", "CAFÉ", "Straße", "STRASSE", "\u212A", "k", "K", "\u017F", "s", "S", "İ", "i", "ı", "Ω", "ω" };
        foreach (var x in samples)
        foreach (var y in samples)
        {
            bool want = StringComparer.OrdinalIgnoreCase.Equals(x, y);
            bool got = AsciiIgnoreCase.Instance.Equals(x, y);
            Check(want == got, $"AsciiIgnoreCase.Equals({x}, {y}): {got} != {want}");
            if (want && x != null && y != null)
                Check(AsciiIgnoreCase.Instance.GetHashCode(x) == AsciiIgnoreCase.Instance.GetHashCode(y),
                    $"AsciiIgnoreCase.Hash({x}, {y})");
        }

        // 12. EventField 2-way hints, un-interned keys, missing keys, TrySwitch and custom-comparer fallback.
        Check(EventData.Works, "EventData.Works");
        static ADOFAI.LevelEvent MakeEv(ADOFAI.LevelEventType type, Dictionary<string, object> data, Dictionary<string, bool> disabled)
        {
            var e = (ADOFAI.LevelEvent)FormatterServices.GetUninitializedObject(typeof(ADOFAI.LevelEvent));
            e.eventType = type;
            EventData.Data(e) = data;
            e.disabled = disabled;
            return e;
        }
        var efTag = new EventField("tag");
        var efMissing = new EventField("nonexistentField");
        var efNum = new EventField("duration");
        var eA = MakeEv(ADOFAI.LevelEventType.MoveDecorations,
            new Dictionary<string, object> { ["a"] = 1, [new string(new[] { 't', 'a', 'g' })] = "first", ["duration"] = 2 },
            new Dictionary<string, bool> { ["tag"] = false });
        var eB = MakeEv(ADOFAI.LevelEventType.MoveDecorations,
            new Dictionary<string, object> { ["b"] = 1, ["c"] = 2, [new string(new[] { 't', 'a', 'g' })] = "second", ["duration"] = 3.5f },
            new Dictionary<string, bool> { ["x"] = true, ["tag"] = true });
        var eCustom = MakeEv(ADOFAI.LevelEventType.MoveDecorations,
            new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase) { ["TAG"] = "custom" },
            new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase) { ["TAG"] = false });
        for (int rep = 0; rep < 4; rep++)
        {
            Check(efTag.Get<string>(eA) == "first" && efTag.Get<string>(eB) == "second", $"EventField 2-way {rep}");
            Check(!efMissing.TryGet<string>(eA, out _) && efMissing.Get<string>(eA) == null, $"EventField missing {rep}");
            Check(efTag.Used(eA) && !efTag.Used(eB), $"EventField Used {rep}");
            Check(efNum.Get<float>(eA) == eA.Get<float>("duration") && efNum.Get<float>(eB) == 3.5f, $"EventField cast {rep}");
        }
        Check(efTag.Get<string>(eCustom) == "custom" && efTag.Used(eCustom), "EventField custom comparer");

        // 13. FrustumCull ortho/planar/aligned fast paths vs full general reference (Outside, Contains, Near, Project, Visible).
        var fc = new FrustumCull();
        float ox = 1f / 8.888f, oy = 1f / 5f, oz = -2f / 999.7f, ozt = -1000.3f / 999.7f;
        float cs = Mathf.Cos(37f * Mathf.Deg2Rad), sn = Mathf.Sin(37f * Mathf.Deg2Rad);
        var fcVps = new[]
        {
            new Matrix4x4 { m00 = ox, m03 = -1.5f * ox, m11 = oy, m13 = 0.7f * oy, m22 = oz, m23 = ozt - 10f * oz, m33 = 1f },
            new Matrix4x4 { m00 = ox * cs, m01 = ox * sn, m03 = -0.15f, m10 = -oy * sn, m11 = oy * cs, m13 = 0.12f, m22 = oz, m23 = ozt - 10f * oz, m33 = 1f },
            new Matrix4x4 { m00 = ox, m02 = 0.04f, m03 = 0.2f, m11 = oy, m12 = -0.03f, m13 = -0.1f, m20 = 0.01f, m22 = oz, m23 = ozt, m33 = 1f },
            vp
        };
        float[] nx = new float[64], ny = new float[64];
        for (int i = 0; i < 64; i++) { nx[i] = Next45(r, -25, 25); ny[i] = Next45(r, -20, 20); }
        Span<int> nearGot = stackalloc int[64];
        for (int vi = 0; vi < fcVps.Length; vi++)
        {
            var m = fcVps[vi];
            fc.Set(in m);
            var pls = new Vector4[6];
            for (int k = 0; k < 3; k++) { pls[2 * k] = m.GetRow(3) + m.GetRow(k); pls[2 * k + 1] = m.GetRow(3) - m.GetRow(k); }
            float ma00 = Mathf.Abs(m.m00), ma01 = Mathf.Abs(m.m01), ma02 = Mathf.Abs(m.m02);
            float ma10 = Mathf.Abs(m.m10), ma11 = Mathf.Abs(m.m11), ma12 = Mathf.Abs(m.m12);
            float ma30 = Mathf.Abs(m.m30), ma31 = Mathf.Abs(m.m31), ma32 = Mathf.Abs(m.m32);
            float mAbsT = Mathf.Abs(m.m03) + Mathf.Abs(m.m13);

            bool RefOut(in Vector3 lo, in Vector3 hi)
            {
                for (int p = 0; p < 6; p++)
                {
                    var pl = pls[p];
                    double d = (double)pl.x * (pl.x < 0 ? lo.x : hi.x) + (double)pl.y * (pl.y < 0 ? lo.y : hi.y) +
                        (double)pl.z * (pl.z < 0 ? lo.z : hi.z) + pl.w;
                    if (d < -1e-5 * (1 + Math.Abs(pl.w))) return true;
                }
                return false;
            }
            bool RefIn(in Vector3 c)
            {
                for (int p = 0; p < 6; p++)
                {
                    var pl = pls[p];
                    if (!((double)pl.x * c.x + (double)pl.y * c.y + (double)pl.z * c.z + pl.w > 1e-5 * (1 + Math.Abs(pl.w)))) return false;
                }
                return true;
            }
            bool RefProj(in Vector3 c, in Vector3 e, out Rect rr, bool tested)
            {
                rr = default;
                if (!tested && RefOut(c - e, c + e)) return false;
                float w = m.m30 * c.x + m.m31 * c.y + m.m32 * c.z + m.m33;
                float dw = ma30 * e.x + ma31 * e.y + ma32 * e.z;
                if (!(w > dw)) { rr = new Rect(0, 0, 1, 1); return true; }
                float near = .5f / (w - dw), far = .5f / (w + dw);
                float cx = m.m00 * c.x + m.m01 * c.y + m.m02 * c.z + m.m03;
                float cy = m.m10 * c.x + m.m11 * c.y + m.m12 * c.z + m.m13;
                float dx = ma00 * e.x + ma01 * e.y + ma02 * e.z;
                float dy = ma10 * e.x + ma11 * e.y + ma12 * e.z;
                float pad = 1.2e-7f + 4.8e-7f * near * mAbsT;
                float left = Math.Max(0, .5f + (cx - dx) * (cx < dx ? near : far) - pad);
                float right = Math.Min(1, .5f + (cx + dx) * (cx > -dx ? near : far) + pad);
                float bottom = Math.Max(0, .5f + (cy - dy) * (cy < dy ? near : far) - pad);
                float top = Math.Min(1, .5f + (cy + dy) * (cy > -dy ? near : far) + pad);
                if (!(right > left && top > bottom)) return false;
                rr = Rect.MinMaxRect(left, bottom, right, top);
                return true;
            }

            for (int i = 0; i < 160; i++)
            {
                Vector3 c, e;
                if (i == 0) { c = new Vector3(float.NaN, 0, 0); e = Vector3.one; }
                else if (i == 1) { c = new Vector3(0, 0, float.PositiveInfinity); e = Vector3.one; }
                else if (i == 2) { c = new Vector3(-2e38f, 0, 0); e = new Vector3(2e38f, 1, 1); }
                else
                {
                    c = new Vector3(Next45(r, -20, 20), Next45(r, -15, 15), Next45(r, -20, 150));
                    e = new Vector3(Next45(r, 0, 3), Next45(r, 0, 3), Next45(r, 0, 3));
                }
                var lo = c - e; var hi = c + e;
                Check(fc.Outside(in lo, in hi) == RefOut(in lo, in hi), $"fc Outside {vi}/{i}");
                Check(fc.Contains(in c) == RefIn(in c), $"fc Contains {vi}/{i}");
                bool rFalse = RefProj(in c, in e, out var rr0, false), gFalse = fc.Project(in c, in e, out var gr0, false);
                Check(rFalse == gFalse && (!rFalse || rr0.Equals(gr0)), $"fc Project(false) {vi}/{i}");
                bool rTrue = RefProj(in c, in e, out var rr1, true), gTrue = fc.Project(in c, in e, out var gr1, true);
                Check(rTrue == gTrue && (!rTrue || rr1.Equals(gr1)), $"fc Project(true) {vi}/{i}");
                Check(fc.Visible(in c, in e) == rFalse, $"fc Visible {vi}/{i}");
            }
            int gotN = fc.Near(nx, ny, 0, 64, 1.5f, nearGot);
            int refN = 0;
            for (int i = 0; i < 64; i++)
            {
                bool ok = true;
                for (int p = 0; p < 6; p++)
                {
                    var pl = pls[p];
                    double l1 = (double)Mathf.Abs(pl.x) + Mathf.Abs(pl.y) + Mathf.Abs(pl.z);
                    if ((double)pl.x * nx[i] + (double)pl.y * ny[i] + pl.w + l1 * 1.5f + 1e-5 * (1 + Math.Abs(pl.w)) < 0) { ok = false; break; }
                }
                if (ok) Check(refN < gotN && nearGot[refN++] == i, $"fc Near {vi}/{i}");
            }
            Check(refN == gotN, $"fc Near count {vi}: {gotN} != {refN}");
        }

        // 14. EventRouteTable.IsKnown parity, EventField.Get fallback, and white hex parity.
        for (int v = -2; v < 300; v++)
            Check(EventRouteTable.IsKnown((ADOFAI.LevelEventType)v) == Enum.IsDefined(typeof(ADOFAI.LevelEventType), (ADOFAI.LevelEventType)v),
                $"IsKnown {v}");
        Check(efMissing.Get(eA, 1.5f) == 1.5f && efNum.Get(eA, 9f) == eA.Get("duration", 9f) && efNum.Get(eB, 9f) == 3.5f, "EventField fallback");
        Check(RDUtils.HexToColor("ffffff").Equals(Color.white) && RDUtils.HexToColor("FFFFFF").Equals(Color.white), "white hex");
    }

    // A registry holding the given modules, without Unity or Harmony setup.
    private static List<IPotatoModule> Registry45()
    {
        var context = new PotatoContext(null, new PotatoSettings());
        typeof(Main).GetProperty("Context").SetValue(null, context);
        return (List<IPotatoModule>)AccessTools.Field(typeof(PatchRegistry), "applied").GetValue(context.Registry);
    }
}
