using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using HarmonyLib;
using Potato;
using UnityEngine;

static partial class Program
{
    static void Watch() { }
    static bool LimiterOn(ref bool __result) { __result = true; return false; }

    // Input work may only be left out while the game reads nothing of it and no other mod watches it.
    internal static void InputPaths()
    {
        mono_add_internal_call("UnityEngine.Input::get_anyKey", False);
        var module = typeof(InputAndPlayerZeroAllocModule);
        var other = new Harmony("tests.input");
        var watch = new HarmonyMethod(typeof(Program), nameof(Watch));
        var keys = new[] { KeyCode.A, KeyCode.B };
        KeyCode[] Held()
        {
            Invoke(module, "RefreshInputGuards");
            return (KeyCode[])Invoke(module, "Filter", keys, new HashSet<KeyCode>(), ButtonState.IsDown);
        }
        try
        {
            Require(Held().Length == 0, "no key is held");
            var read = AccessTools.DeclaredMethod(typeof(RDInputType_Keyboard), "MainIgnoreActive");
            var code = ((IEnumerable<CodeInstruction>)Invoke(module, "Keys", PatchProcessor.GetOriginalInstructions(read), read)).ToList();
            int filter = code.FindIndex(c => c.operand is System.Reflection.MethodInfo { Name: "Filter" });
            Require(filter > 0 && code[filter - 1].IsLdarg(1), "the filter sees the state");
            other.Patch(AccessTools.DeclaredMethod(typeof(RDInputType_Keyboard), "CheckKeyState"), prefix: watch);
            Require(Held().Length == 2, "a mod that patches the keys after Potato is asked for held keys");
            other.UnpatchAll(other.Id);

            var release = AccessTools.DeclaredMethod(typeof(scrPlayer), "ValidInputWasReleased");
            var held = AccessTools.DeclaredMethod(typeof(RDInput), "GetMainHeldKeys");
            code = ((IEnumerable<CodeInstruction>)Invoke(module, "Held", PatchProcessor.GetOriginalInstructions(release))).ToList();
            Require(!code.Any(c => c.Calls(held)) && code.Count(c => c.operand is System.Reflection.MethodInfo { Name: "ReadHeld" }) == 1, "held keys call");
            Held();
            var player = (scrPlayer)FormatterServices.GetUninitializedObject(typeof(scrPlayer));
            player.holdKeys = new();
            var list = new List<AnyKeyCode> { new(null) };
            Invoke(module, "ReadHeld", list, player);
            Require(list.Count == 1, "held keys are read without a hold");
            other.Patch(AccessTools.DeclaredMethod(typeof(RDInput), "GetMain"), prefix: watch);
            Held();
            Require(!Field<bool>(module, "fastRelease"), "a mod that watches the held keys");
            other.UnpatchAll(other.Id);
            Held();
            Require(Field<bool>(module, "fastRelease"), "nobody watches the held keys");

            var events = AccessTools.Field(module, "inputEvents");
            object before = events.GetValue(null);
            events.SetValue(null, false);
            var args = new object[] { false, false };
            var skip = AccessTools.DeclaredMethod(module, "NoInputEvent");
            Require(!(bool)skip.Invoke(null, args) && (bool)args[1], "a hit without input events counts");
            Invoke(module, "FoundInputEvent");
            args = new object[] { false, false };
            Require((bool)skip.Invoke(null, args), "a hit with input events takes the stock way");
            args = new object[] { true, false };
            Require(!(bool)skip.Invoke(null, args) && (bool)args[1], "an automatic hit counts");
            events.SetValue(null, false);
            other.Patch(AccessTools.DeclaredMethod(typeof(scrPlayer), "HitInputEvent"), prefix: watch);
            Held();
            args = new object[] { false, false };
            Require((bool)skip.Invoke(null, args), "a mod that watches hits sees them");
            other.UnpatchAll(other.Id);
            Held();
            events.SetValue(null, before);

            other.Patch(AccessTools.DeclaredMethod(typeof(scnGame), "Update"), prefix: watch);
            GcStutterManagerModule.CheckOwners();
            Require(!GcStutterManagerModule.HasConflict, "a mod in scnGame does not own the garbage collector");
            other.UnpatchAll(other.Id);
            GcStutterManagerModule.CheckOwners();

            var special = new List<AsyncKeyCode> { default };
            AsyncInputManager.keyDownMask.Add(default);
            Require((bool)Invoke(module, "NoSpecialAsync", special) && special.Count == 1, "a key went down");
            AsyncInputManager.keyDownMask.Clear();
            Require(!(bool)Invoke(module, "NoSpecialAsync", special) && special.Count == 0, "no key went down");
            other.Patch(AccessTools.DeclaredMethod(typeof(RDInputType_AsyncKeyboard), "CheckKeyState"), prefix: watch);
            Held();
            Require((bool)Invoke(module, "NoSpecialAsync", special), "a mod that watches async keys bypasses NoSpecialAsync");
            other.UnpatchAll(other.Id);
            Invoke(module, "FoundInputEvent");
            new InputAndPlayerZeroAllocModule().OnResetCaches();
            Require(events.GetValue(null) == null, "cache reset clears inputEvents");

            // Key-limiter Filter 1-slot cache + in-place HashSet mutation invalidation.
            other.Patch(AccessTools.PropertyGetter(typeof(RDInput), nameof(RDInput.useKeyLimiter)),
                prefix: new HarmonyMethod(typeof(Program), nameof(LimiterOn)));
            try
            {
                var allowed = new HashSet<KeyCode> { KeyCode.A };
                var f1 = (KeyCode[])Invoke(module, "Filter", keys, allowed, ButtonState.IsUp);
                var f2 = (KeyCode[])Invoke(module, "Filter", keys, allowed, ButtonState.IsUp);
                Require(f1.Length == 1 && f1[0] == KeyCode.A && ReferenceEquals(f1, f2), "Filter caches filtered keys");
                allowed.Add(KeyCode.B);
                var f3 = (KeyCode[])Invoke(module, "Filter", keys, allowed, ButtonState.IsUp);
                Require(f3.Length == 2 && f3[0] == KeyCode.A && f3[1] == KeyCode.B, "Filter invalidates on HashSet.Add");
                allowed.Remove(KeyCode.A);
                var f4 = (KeyCode[])Invoke(module, "Filter", keys, allowed, ButtonState.IsUp);
                Require(f4.Length == 1 && f4[0] == KeyCode.B, "Filter invalidates on HashSet.Remove");
                new InputAndPlayerZeroAllocModule().OnResetCaches();
                var f5 = (KeyCode[])Invoke(module, "Filter", keys, allowed, ButtonState.IsUp);
                Require(f5.Length == 1 && f5[0] == KeyCode.B, "Filter survives cache reset");
            }
            finally { other.UnpatchAll(other.Id); }

            // HitMarginHelper.IsFail, ToXScore, and WeightedHits parity.
            var tracker = (scrMarginTracker)FormatterServices.GetUninitializedObject(typeof(scrMarginTracker));
            tracker.hitMarginsCount = new int[32];
            int idx = 1;
            foreach (HitMargin m in Enum.GetValues(typeof(HitMargin)))
            {
                if ((int)m >= 0 && (int)m < tracker.hitMarginsCount.Length) tracker.hitMarginsCount[(int)m] = idx++;
                bool stockFail = HitMarginHelper.FailHitMargins.Contains(m);
                Require(m.IsFail() == stockFail, "IsFail parity " + m);
                int expectedX = HitMarginHelper.HitMarginXScores.TryGetValue(m, out int xs) ? xs : 0;
                Require(m.ToXScore() == expectedX, "ToXScore parity " + m);
            }
            var sampleMargins = new[] { HitMargin.XPerfect, HitMargin.EarlyPerfect, HitMargin.VeryLate, HitMargin.TooEarly, HitMargin.XPerfect, HitMargin.FailMiss };
            double expectedWeight = 0;
            foreach (var m in sampleMargins)
            {
                HitMarginHelper.PlayerHitMarginWeights.TryGetValue(m, out double w);
                expectedWeight += tracker.hitMarginsCount[(int)m] * w;
            }
            var wArgs = new object[] { tracker, sampleMargins, 0d };
            Require(!(bool)AccessTools.DeclaredMethod(module, "WeightedHits").Invoke(null, wArgs) &&
                Math.Abs((double)wArgs[2] - expectedWeight) < 1e-12, "WeightedHits parity");

            // ClsAndScalingOptModule.ScalePixels parity (bilinear + nearest, small + parallel).
            foreach (bool bilinear in new[] { true, false })
                foreach (var (sw, sh, dw, dh) in new[] { (7, 5, 11, 9), (33, 29, 48, 40), (700, 400, 333, 211) })
                {
                    var src = new Color[sw * sh];
                    for (int i = 0; i < src.Length; i++)
                        src[i] = new Color((i * 17 % 251) / 250f, (i * 31 % 251) / 250f, (i * 47 % 251) / 250f, (i * 61 % 251) / 250f);
                    var got = new Color[dw * dh];
                    ClsAndScalingOptModule.ScalePixels(src, sw, sh, got, dw, dh, bilinear);
                    float rx = bilinear ? 1f / ((float)dw / (sw - 1)) : (float)sw / dw;
                    float ry = bilinear ? 1f / ((float)dh / (sh - 1)) : (float)sh / dh;
                    for (int y = 0; y < dh; y++)
                        for (int x = 0; x < dw; x++)
                        {
                            Color exp;
                            if (!bilinear) exp = src[(int)((int)(ry * y) * sw + rx * x)];
                            else
                            {
                                int top = (int)Mathf.Floor(y * ry), left = (int)Mathf.Floor(x * rx);
                                float v = y * ry - top, u = x * rx - left;
                                int p = top * sw + left;
                                Color L(Color a, Color b, float t) => new(a.r + (b.r - a.r) * t, a.g + (b.g - a.g) * t, a.b + (b.b - a.b) * t, a.a + (b.a - a.a) * t);
                                exp = L(L(src[p], src[p + 1], u), L(src[p + sw], src[p + sw + 1], u), v);
                            }
                            var g = got[y * dw + x];
                            Require(g.Equals(exp),
                                $"ScalePixels {(bilinear ? "bilinear" : "point")} {sw}x{sh}->{dw}x{dh} at ({x},{y})");
                        }
                }

            // HitsoundFft (mul-free stages 1&2), HitsoundConvolver (silent skip & direct =), and HitsoundLeveler parity.
            foreach (int n in new[] { 16, 64, 2048 })
            {
                var fft = new HitsoundFft(n);
                var data = new float[n * 2];
                var orig = new float[n * 2];
                for (int i = 0; i < data.Length; i++) data[i] = orig[i] = (float)Math.Sin(i * 0.37 + 0.1) * 0.5f;
                fft.Run(data, false);
                if (n == 16)
                {
                    // Check DFT bin 3 explicitly against direct O(N^2) DFT.
                    double dr = 0, di = 0;
                    for (int m = 0; m < n; m++)
                    {
                        double ang = -2 * Math.PI * 3 * m / n;
                        double c = Math.Cos(ang), s = Math.Sin(ang);
                        dr += orig[m * 2] * c - orig[m * 2 + 1] * s;
                        di += orig[m * 2] * s + orig[m * 2 + 1] * c;
                    }
                    Require(Math.Abs(data[6] - dr) < 1e-4 && Math.Abs(data[7] - di) < 1e-4, "HitsoundFft forward bin 3");
                }
                fft.Run(data, true);
                for (int i = 0; i < data.Length; i++)
                    Require(Math.Abs(data[i] / n - orig[i]) < 1e-4f, $"HitsoundFft roundtrip N={n} at {i}");
                for (int at = 0; at < n; at += n < 2048 ? 1 : 97)
                {
                    Array.Clear(data, 0, data.Length);
                    data[at * 2] = .3f + at;
                    fft.Run(data, false);
                    for (int i = 0; i < orig.Length; i++) orig[i] = float.NaN;
                    fft.Impulse(orig, at, .3f + at);
                    Require(data.AsSpan().SequenceEqual(orig), $"HitsoundFft impulse N={n} at {at}");
                }
            }
            var pcm1 = new HitsoundPcm(new[] { 0.5f, -0.25f, 0.25f, 0.125f }, 2, 44100, 44100);
            var pcm2 = new HitsoundPcm(new[] { -0.125f, 0.5f, 0.75f, -0.5f }, 2, 44100, 44100);
            var t1 = new HitsoundTrain(pcm1); t1.Add(10, 1f, 1f); t1.Finish();
            var t2 = new HitsoundTrain(pcm2); t2.Add(11, 0.5f, 0.5f); t2.Finish();
            var conv = new HitsoundConvolver(new[] { t1, t2 }, 64, 44100);
            var silentBlock = new float[128];
            conv.Render(silentBlock, 2, 1000);
            Require(silentBlock.All(x => x == 0f), "HitsoundConvolver silent block");
            var mixBlock = new float[128];
            conv.Render(mixBlock, 2, 0);
            Require(Math.Abs(mixBlock[20] - 0.5f) < 1e-4f && Math.Abs(mixBlock[21] - (-0.25f)) < 1e-4f &&
                Math.Abs(mixBlock[22] - (0.25f - 0.0625f)) < 1e-4f && Math.Abs(mixBlock[23] - (0.125f + 0.25f)) < 1e-4f &&
                Math.Abs(mixBlock[24] - 0.375f) < 1e-4f && Math.Abs(mixBlock[25] - (-0.25f)) < 1e-4f, "HitsoundConvolver overlap parity");
            // A clip of five blocks with few hits holds one input buffer for each hit, also after a jump back.
            var longClip = new HitsoundPcm(Enumerable.Range(0, 300).Select(i => (float)Math.Sin(i * .7 + 1) * .2f).ToArray(), 1, 44100, 44100);
            var sparse = new HitsoundTrain(longClip);
            var sparseHits = new[] { 5, 70, 71, 400, 900 };
            foreach (int at in sparseHits) sparse.Add(at, 1, 1);
            sparse.Finish();
            var once = new HitsoundTrain(new HitsoundPcm(longClip.Samples, 1, 44100, 44100));
            once.Add(130, 1, 1);
            once.Finish();
            var sparseMix = new HitsoundConvolver(new[] { sparse, once }, 64, 44100);
            Require(sparse.Free.Length == 5 && once.Free.Length == 1, "HitsoundConvolver input buffers");
            foreach (int from in new[] { 0, 33, 640, 128 })
                for (int at = from; at < from + 1300; at += 64)
                {
                    Array.Clear(mixBlock, 0, mixBlock.Length);
                    sparseMix.Render(mixBlock, 2, at);
                    for (int i = 0; i < 64; i++)
                    {
                        float expected = 0;
                        foreach (int hit in sparseHits.Append(130))
                            if (at + i - hit is >= 0 and < 300) expected += longClip.Samples[at + i - hit];
                        Require(Math.Abs(mixBlock[i * 2] - expected) < 1e-4f && Math.Abs(mixBlock[i * 2 + 1] - expected) < 1e-4f,
                            $"HitsoundConvolver sparse frame {at + i} after {from}");
                    }
                }
            var offline = new OfflineHitsounds(44100);
            var mixBuffer = AccessTools.Field(typeof(OfflineHitsounds), "buffer");
            offline.Mix(0, new double[666], 2, 1);
            object firstBuffer = mixBuffer.GetValue(offline);
            offline.Mix(333, new double[668], 2, 1);
            offline.Mix(667, new double[666], 2, 1);
            Require(ReferenceEquals(firstBuffer, mixBuffer.GetValue(offline)), "OfflineHitsounds keeps both frame lengths");
            using (var lease = ScratchList<int>.Rent()) for (int i = 0; i < 5000; i++) lease.Value.Add(i);
            using (var lease = ScratchList<int>.Rent()) Require(lease.Value.Capacity >= 5000, "ScratchList keeps its capacity");
            var lvl = new HitsoundLeveler(44100);
            var zeros = new float[256];
            lvl.Run(zeros, 2);
            Require(zeros.All(x => x == 0f), "HitsoundLeveler silent skip");
            var impulse = new float[256];
            impulse[0] = 0.2f; impulse[1] = -0.2f;
            lvl.Run(impulse, 2);
            Require(Math.Abs(impulse[0] - 0.2f) < 1e-5f && Math.Abs(impulse[1] - (-0.2f)) < 1e-5f, "HitsoundLeveler unity fast path");

            // DOTweenBatchAndHudHandlesModule.FirstText takes the first free label, as stock does.
            var meshPool = new scrHitTextMesh[4];
            for (int i = 0; i < 4; i++)
            {
                meshPool[i] = (scrHitTextMesh)FormatterServices.GetUninitializedObject(typeof(scrHitTextMesh));
                meshPool[i].dead = i != 0;
            }
            var firstText = AccessTools.DeclaredMethod(typeof(DOTweenBatchAndHudHandlesModule), "FirstText");
            Func<scrHitTextMesh, bool> isDead = m => m.dead;
            var got1 = (scrHitTextMesh)firstText.Invoke(null, new object[] { meshPool, isDead, HitMargin.PerfectPlus, null, null });
            Require(ReferenceEquals(got1, meshPool[1]), "FirstText picks first available");
            got1.dead = false;
            var got2 = (scrHitTextMesh)firstText.Invoke(null, new object[] { meshPool, isDead, HitMargin.PerfectPlus, null, null });
            Require(ReferenceEquals(got2, meshPool[2]), "FirstText skips a label in use");
            meshPool[0].dead = true; meshPool[2].dead = false;
            var got3 = (scrHitTextMesh)firstText.Invoke(null, new object[] { meshPool, isDead, HitMargin.PerfectPlus, null, null });
            Require(ReferenceEquals(got3, meshPool[0]), "FirstText reuses the first free label");
            meshPool[0].dead = meshPool[3].dead = false;
            var got4 = (scrHitTextMesh)firstText.Invoke(null, new object[] { meshPool, isDead, HitMargin.PerfectPlus, null, null });
            Require(got4 == null, "FirstText returns null when pool exhausted");

            // DecorationRuntimeFastPathModule OrderedTags + TagUnion single/multi-tag cache & mutation invalidation.
            var decMgr = (scrDecorationManager)FormatterServices.GetUninitializedObject(typeof(scrDecorationManager));
            decMgr.taggedDecorations = new Dictionary<string, List<scrDecoration>>();
            var d1 = (scrDecoration)FormatterServices.GetUninitializedObject(typeof(scrVisualDecoration));
            var d2 = (scrDecoration)FormatterServices.GetUninitializedObject(typeof(scrVisualDecoration));
            var d3 = (scrDecoration)FormatterServices.GetUninitializedObject(typeof(scrVisualDecoration));
            decMgr.taggedDecorations["a"] = new List<scrDecoration> { d1 };
            decMgr.taggedDecorations["b"] = new List<scrDecoration> { d2 };
            for (int i = 0; i < 8; i++) decMgr.taggedDecorations["t" + i] = new List<scrDecoration> { d1 };
            var qa = new List<string> { "a" };
            var qab = new List<string> { "a", "b" };
            Require(DecorationRuntimeFastPathModule.OrderedTags(decMgr, qa).SequenceEqual(new[] { d1 }), "OrderedTags single hit");
            Require(ReferenceEquals(DecorationRuntimeFastPathModule.OrderedTags(decMgr, qa),
                DecorationRuntimeFastPathModule.OrderedTags(decMgr, qa)), "OrderedTags reuses TagQuery from ring");
            Require(DecorationRuntimeFastPathModule.OrderedTags(decMgr, qab).SequenceEqual(new[] { d1, d2 }), "OrderedTags multi hit");
            decMgr.taggedDecorations["a"].Add(d3);
            Require(DecorationRuntimeFastPathModule.OrderedTags(decMgr, qa).SequenceEqual(new[] { d1, d3 }), "OrderedTags invalidates single-tag on mutation");
            Require(DecorationRuntimeFastPathModule.OrderedTags(decMgr, qab).SequenceEqual(new[] { d1, d3, d2 }), "OrderedTags invalidates multi-tag on mutation");
            DecorationRuntimeFastPathModule.InvalidateTags();
        }
        finally
        {
            other.UnpatchAll(other.Id);
            Invoke(module, "RefreshInputGuards");
        }
        Console.WriteLine("Input paths PASS");
    }
}
