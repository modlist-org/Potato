using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using ADOFAI;
using GDMiniJSON;
using HarmonyLib;
using Potato;
using UnityEngine;
using Object = UnityEngine.Object;

static partial class Program
{
    [DllImport("__Internal")]
    static extern void mono_add_internal_call(string name, ShaderId callback);
    delegate int ShaderId(IntPtr name);
    static int id;
    static readonly ShaderId NextId = _ => ++id;
    static readonly ShaderId Readable = _ => 1, Dimension = _ => 32;
    [DllImport("__Internal")]
    static extern void mono_add_internal_call(string name, Flag callback);
    delegate int Flag();
    static readonly Flag False = () => 0;
    [DllImport("__Internal")]
    static extern void mono_add_internal_call(string name, Marker callback);
    delegate IntPtr Marker(IntPtr name, ushort category, ushort flags, int metadata);
    static readonly Marker ZeroMarker = (_, _, _, _) => IntPtr.Zero;

    static void Require(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    private delegate float CaptureDelta();
    [System.Runtime.InteropServices.DllImport("__Internal")]
    private static extern void mono_add_internal_call(string name, CaptureDelta callback);
    private static float captureDelta;
    private static readonly CaptureDelta Capture = () => captureDelta;

    static void Main(string[] args)
    {
        // Unity normally provides this native entry point for static field initialization.
        mono_add_internal_call("UnityEngine.Shader::PropertyToID_Injected", NextId);
        mono_add_internal_call("UnityEngine.Application::get_isPlaying", False);
        mono_add_internal_call("UnityEngine.Time::get_captureDeltaTime", Capture);
        mono_add_internal_call("UnityEngine.Application::get_isEditor", False);
        mono_add_internal_call("UnityEngine.Object::GetOffsetOfInstanceIDInCPlusPlusObject", False);
        mono_add_internal_call("UnityEngine.Texture2D::get_isReadable_Injected", Readable);
        mono_add_internal_call("UnityEngine.Texture::GetDataWidth_Injected", Dimension);
        mono_add_internal_call("UnityEngine.Texture::GetDataHeight_Injected", Dimension);
        mono_add_internal_call("Unity.Profiling.LowLevel.Unsafe.ProfilerUnsafeUtility::CreateMarker_Injected", ZeroMarker);
        if (args.Contains("cache"))
        {
            VirtualFixture.CacheChecks();
            return;
        }
        if (args.Contains("png"))
        {
            VirtualFixture.PngChecks();
            return;
        }
        var settings = new PotatoSettings();
        bool SkipScan(string text) => PatchRegistry.NoFreeRoam(
            new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)));
        Require(SkipScan(new string('0', 131072)) && !SkipScan(new string(' ', 65533) + "FreeRoam") &&
            !SkipScan(@"Free\u0052oam") && !SkipScan("F\0r\0"), "Renderer FreeRoam precheck");
        Require(PatchRegistry.HarmonyId == "com.potato.adofai" && settings.RenderCulling && settings.FilterPropertyIds &&
            settings.ExtraFilterLifetimeFix && settings.RenderTelemetry && !settings.ExperimentalDeferGcInPlay &&
            !settings.EnableTelemetryOverlay && settings.FilterResolutionScale == 1, "Unexpected defaults");
        Require(settings.CacheFilterResets && settings.CachePropertyEnums && settings.GuardBrokenSprites &&
            settings.PoolChartKeys && settings.ReuseTextMeasurements && settings.FastMoveTagLookup &&
            settings.SkipIdleBeatListeners && settings.PreloadBuiltInSounds && settings.ReleaseClosedEditor &&
            settings.RecordHitchTiles && !settings.BulkEditorPicking && !settings.PrewarmRecolorMeshes, "2.1 defaults");
        var ctx = (PotatoContext)Activator.CreateInstance(typeof(PotatoContext),
            BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { null, settings }, null);
        typeof(Potato.Main).GetProperty("Context").SetValue(null, ctx);
        var registry = ctx.Registry;
        AccessTools.Method(typeof(PatchRegistry), "RegisterAllModules").Invoke(registry, null);
        Require(settings.VirtualTileMode == VirtualTileMode.On && registry.Modules[20] is VirtualTileModule &&
            registry.Modules.Count == 21 && registry.Modules.Select(m => m.GetType()).Distinct().Count() == 21 &&
            registry.Modules.All(m => m.IsEnabled(settings)), "Expected 21 enabled modules");
        if (args.Contains("quartz"))
        {
            CheckQuartz(ctx, false);
            CheckQuartz(ctx, true);
            return;
        }
        if (args.Contains("sync44"))
        {
            VirtualFixture.EditorChecks(true);
            return;
        }
        NativeCodec.Folder = AppDomain.CurrentDomain.BaseDirectory;
        var onlyArg = args.FirstOrDefault(a => a.StartsWith("only=", StringComparison.OrdinalIgnoreCase));
        HashSet<string> only = onlyArg != null
            ? new HashSet<string>(onlyArg.Substring(5).Split(',', StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase)
            : null;
        bool timing = args.Contains("--time") || only != null;
        var times = new List<(string Name, long Ms)>();
        void RunSuite(string name, Action body, string group = null)
        {
            if (only != null && !only.Contains(name) && (group == null || !only.Contains(group))) return;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            body();
            long ms = sw.ElapsedMilliseconds;
            times.Add((name, ms));
            if (timing) Console.WriteLine($"[{name}: {ms}ms]");
        }
        RunSuite("synthetic", VirtualFixture.Synthetic);
        string stepShard = only?.FirstOrDefault(s => s.StartsWith("stepback:", StringComparison.OrdinalIgnoreCase));
        if (stepShard != null)
        {
            var p = stepShard.Substring(9).Split('/');
            RunSuite(stepShard, () => VirtualFixture.StepBack(int.Parse(p[0]), int.Parse(p[1])));
        }
        else RunSuite("stepback", () => VirtualFixture.StepBack());
        RunSuite("poseoracle", VirtualFixture.PoseOracle);
        RunSuite("v41", Verify41);
        RunSuite("v43", Verify43);
        RunSuite("bounds", TextureBounds.Check);
        RunSuite("padded", VirtualFixture.PaddedCheck);
        RunSuite("v40", Verify40);
        RunSuite("editor", () => VirtualFixture.EditorChecks());
        RunSuite("freeroam", FreeRoamCells.Check);
        RunSuite("particles", ParticleOpacity52.Check);
        RunSuite("idle", VirtualFixture.IdleWork);
        RunSuite("cameras", VirtualFixture.MergedCameras);
        RunSuite("blur", VirtualFixture.MotionBlur);
        RunSuite("rendering", VerifyRendering.Run);
        RunSuite("floor", VirtualFixture.FloorGpu45);
        RunSuite("deco", VirtualFixture.DecoGpu45);
        RunSuite("nexttile", VirtualFixture.NextTile45);
        int defaultCount = -1;
        RunSuite("patches-defaults", () =>
        {
            Console.WriteLine("Defaults / On");
            Require(!settings.FastMovieBlur && !settings.DrawFilledParts && settings.CompressTextures, "Lossy defaults");
            var old = new PotatoSettings { FastMovieBlur = true };
            old.Upgrade();
            var chosen = new PotatoSettings { FastMovieBlur = true, Revision = 1 };
            chosen.Upgrade();
            Require(!old.FastMovieBlur && chosen.FastMovieBlur, "Old default of FastMovieBlur");
            defaultCount = Verify(ctx);
            if (Environment.GetEnvironmentVariable("RendererFixture") is string renderer) CheckRenderer(renderer);
            CheckEditorRelease();
        }, "patches");
        RunSuite("patches-allon", () =>
        {
            settings.FastMovieBlur = settings.DrawFilledParts = settings.TraceCameraPasses =
                settings.BulkEditorPicking = settings.PrewarmRecolorMeshes =
                settings.EnableTelemetryOverlay = settings.ExperimentalDeferGcInPlay = settings.DisableRewired = settings.SmoothPlanets = true;
            settings.FilterResolutionScale = 0.5f;
            settings.VirtualTileMode = VirtualTileMode.On;
            Require(typeof(PotatoSettings).GetFields().Where(f => f.FieldType == typeof(bool) && !f.IsStatic)
                .All(f => (bool)f.GetValue(settings)), "Incomplete all-ON profile");
            Console.WriteLine("All switches ON / On, half-resolution intermediates");
            int allOn = Verify(ctx);
            Require(defaultCount < 0 ? allOn > 0 : allOn > defaultCount, "Missing opt-in patches");
        }, "patches");
        RunSuite("patches-coexist-quartz", () =>
        {
            settings.FilterResolutionScale = 0.5f;
            settings.VirtualTileMode = VirtualTileMode.On;
            Coexist(ctx, true);
        }, "patches");
        RunSuite("patches-coexist-potato", () =>
        {
            settings.FilterResolutionScale = 0.5f;
            settings.VirtualTileMode = VirtualTileMode.On;
            Coexist(ctx, false);
            if (!VirtualFixture.Without("QuartzFixture", "Quartz before and after Potato, installed companion mods, OpenLevelCo with virtual tiles on"))
            {
                CheckQuartz(ctx, false);
                CheckQuartz(ctx, true);
            }
        }, "patches");
        RunSuite("patches-off", () =>
        {
            for (int i = 0; i < 33; i++) Potato.Main.Warn($"probe {i}\nstack");
            Potato.Main.Warn("probe 32");
            Require(Potato.Main.WarningSnapshot().SequenceEqual(Enumerable.Range(1, 32).Select(i => $"probe {i}")),
                "Fallback history must be bounded, unique and omit stack traces");
            settings.VirtualTileMode = VirtualTileMode.Off;
            Apply(ctx, false);
            Require(registry.Applied.SequenceEqual(registry.Modules.Take(20)) && registry.Failures.Count == 0 &&
                !Harmony.GetAllPatchedMethods().Any(m => Harmony.GetPatchInfo(m).Prefixes
                    .Concat(Harmony.GetPatchInfo(m).Transpilers).Concat(Harmony.GetPatchInfo(m).Postfixes)
                    .Concat(Harmony.GetPatchInfo(m).Finalizers).Any(p => p.owner == PatchRegistry.HarmonyId &&
                        (p.PatchMethod.DeclaringType.Name.StartsWith("Virtual") ||
                         p.PatchMethod.DeclaringType == typeof(EditorHooks) || p.PatchMethod.DeclaringType == typeof(EditorSession)))),
                "Virtual hooks remain in Off mode");
            EditorOpen.Check(null, AccessTools.DeclaredMethod(typeof(scnEditor), "OpenLevelCo"));
            Off(registry);
            Console.WriteLine("VirtualTileMode.Off bypass: 20/20 PASS");
            foreach (var field in typeof(PotatoSettings).GetFields().Where(f => f.FieldType == typeof(bool) && !f.IsStatic))
                field.SetValue(settings, false);
            settings.FastJsonAndDecode = settings.CachePropertyEnums = true;
            Toggle(true);
            Require(registry.Failures.Count == 0 && registry.Applied.Count == 2 &&
                registry.Applied[0] is FastJsonAndDecodeModule && registry.Applied[1] is ClsAndScalingOptModule &&
                Calls(typeof(scnCLS), "CreateFloors", "SavedKeys") &&
                !Calls(typeof(TextureManager), "GetOrAddSprite", "GuardSprite") &&
                Calls(typeof(LevelEvent), "Decode", "BoxProperty"), "isolated property cache");
            Off(registry);
            Console.WriteLine("Isolated FastJson + property enum switch: 2/2 (decode + CLS) PASS");
        }, "patches");
        if (timing)
            Console.WriteLine("Timings: " + string.Join(", ", times.OrderByDescending(t => t.Ms).Select(t => $"{t.Name}={t.Ms}ms")));
    }

    static void Toggle(bool on) => Require((bool)AccessTools.Method(typeof(Potato.Main), "OnToggle")
        .Invoke(null, new object[] { null, on }), "Toggle failed");

    static void Off(PatchRegistry registry)
    {
        Toggle(false);
        Require(!PotatoHitsoundPremixer.Enabled, "premixer active after unpatch");
        Require(registry.Applied.Count == 0 && registry.PatchCount == 0 &&
            !Harmony.GetAllPatchedMethods().Any(m => Harmony.GetPatchInfo(m).Owners.Contains(PatchRegistry.HarmonyId)),
            "Patches remain after unpatch");
        CheckReserved();
        Require(!Field<bool>(typeof(EditorSnapshotAndBatchModule), "subscribed") &&
            !Field<bool>(typeof(GcStutterManagerModule), "manual") &&
            !Field<bool>(typeof(EditorSnapshotAndBatchModule), "picking") &&
            !Field<bool>(typeof(HoldRendererDirtyCacheModule), "topologySafe") &&
            Field<object>(typeof(BeatAndFloorFastPathModule), "parents") == null &&
            Field<object>(typeof(PrepVfxAndEventsFastModule), "byTag") == null &&
            !Field<bool>(typeof(EditorSnapshotAndBatchModule), "generating"), "Stale resource after OFF");
        Console.WriteLine("OFF: 0 owned patches");
    }

    // The encoder mixes late and in its own block size. A stop must cut at its sample, not when the encoder sees it.
    static void OfflineMix()
    {
        var pcm = new HitsoundPcm(Enumerable.Repeat(.25f, 3000).ToArray(), 1, 48000, 48000);
        var plan = new HitsoundTimeline(48000);
        plan.Add(pcm, 1000, 1);
        plan.Add(pcm, 6000, 1);
        plan.Finish();
        var sounds = new OfflineHitsounds(48000);
        sounds.Publish(0, plan);
        sounds.Publish(7000, null);
        var output = new double[10000 * 2];
        for (int at = 0; at < 10000; at += 735)
            sounds.Mix(at, output.AsSpan(at * 2, Math.Min(735, 10000 - at) * 2), 2, .5);
        for (int i = 0; i < output.Length; i++)
        {
            int frame = i / 2;
            double expected = frame is >= 1000 and < 4000 or >= 6000 and < 7000 ? .125 : 0;
            Require(Math.Abs(output[i] - expected) < 1e-6, $"offline hitsound sample {frame}: {output[i]} != {expected}");
        }
        Console.WriteLine("Offline hitsound mix PASS");
    }

    static void HitsoundLevels()
    {
        const int rate = 48000;
        // A 10 kHz tone keeps its level through the 44.1 kHz conversion.
        var toneRaw = Enumerable.Range(0, 44100).Select(i => (float)Math.Sin(2 * Math.PI * 10000 * i / 44100)).ToArray();
        var tone = new HitsoundPcm(toneRaw, 1, 44100, rate);
        double level = Math.Sqrt(tone.Samples.Skip(1000).Take(40000).Average(x => (double)x * x) * 2);
        Require(tone.Frames == rate && Math.Abs(level - 1) < .005, $"resampled tone level {level}");
        var toneCached = new HitsoundPcm(toneRaw, 1, 44100, rate);
        Require(toneCached.Samples.SequenceEqual(tone.Samples), "cached sinc kernel matches");
        var coprime = new HitsoundPcm(Enumerable.Range(0, 441).Select(i =>
            (float)Math.Sin(2 * Math.PI * 440 * i / 44101)).ToArray(), 1, 44101, rate);
        double coprimeLevel = Math.Sqrt(coprime.Samples.Skip(60).Take(320).Average(x => (double)x * x) * 2);
        Require(coprime.Frames == 480 && Math.Abs(coprimeLevel - 1) < .02, $"coprime resampled tone level {coprimeLevel}");

        // Live hits follow Unity, which draws a straight line between two samples.
        var line = new HitsoundPcm(new[] { 0f, 1f, 0f, -1f }, 1, 24000, rate, true);
        Require(line.Samples.SequenceEqual(new[] { 0f, .5f, 1f, .5f, 0f, -.5f, -1f, -.5f }), "live hits interpolate linearly");

        // One loud 60 Hz kick is untouched. A wall of them stays under the low cap.
        var kick = new HitsoundPcm(Enumerable.Range(0, 9600).Select(i =>
            (float)(.84 * Math.Sin(2 * Math.PI * 60 * i / rate) * Math.Exp(-i / 6000d))).ToArray(), 1, rate, rate);
        float[] Play(int hits, int gap, float volume)
        {
            var plan = new HitsoundTimeline(rate, true);
            for (int i = 0; i < hits; i++) plan.Add(kick, 1000 + i * gap, volume);
            plan.Finish(1024);
            var dsp = new HitsoundDsp();
            dsp.Publish(plan);
            var output = new float[48 * 1024];
            var block = new float[2048];
            for (int at = 0; at < output.Length; at += 1024)
            {
                dsp.Render(block, 2, at);
                for (int i = 0; i < 1024; i++) output[at + i] = block[i * 2];
            }
            return output;
        }
        double Rms(float[] x, int from, int count) => Math.Sqrt(x.Skip(from).Take(count).Average(v => (double)v * v));
        double dry = Rms(kick.Samples, 0, 9600);
        foreach (float volume in new[] { 1f, .5f })
        {
            double ratio = Rms(Play(1, 1, volume), 1000, 9600) / (dry * volume);
            Require(Math.Abs(ratio - 1) < .02, $"single kick at volume {volume} plays at {ratio}");
        }
        double wall = Rms(Play(50, 800, 1), 12000, 8000); // In phase, about six times one hit.
        Require(wall is > .4 and < .7, $"kick wall level {wall}");
        Console.WriteLine($"Hitsound levels: tone {level:F4}, wall {wall:F3} PASS");
    }

    static int Verify(PotatoContext ctx)
    {
        var first = Apply(ctx, true);
        int patches = ctx.Registry.PatchCount;
        Require(ctx.Settings.UseHitsoundPremixer && PotatoHitsoundPremixer.Enabled, "premixer default");
        captureDelta = 1f / 60;
        Require(!PotatoHitsoundPremixer.Enabled, "premixer active in a capture without the renderer mix");
        captureDelta = 0;
        OfflineMix();
        HitsoundLevels();
        foreach (bool on in new[] { false, true })
        {
            ctx.Settings.UseHitsoundPremixer = on;
            Toggle(true);
            Require(PotatoHitsoundPremixer.PremixerEnabled == on && PotatoHitsoundPremixer.Enabled == on &&
                ctx.Registry.PatchCount == patches, "premixer preference changed module ownership");
        }
        Console.WriteLine("4.0 premixer enabled / disabled / restored PASS");
        CheckSites(ctx.Settings);
        VirtualFixture.FocusPatched();
        VirtualFixture.RestingPatched();
        Check23Owners(false);
        LandingRetry.Check();
        CheckRendering();
        var extension = new Harmony("potato.tests.custom-event");
        var parse = AccessTools.DeclaredMethod(typeof(RDUtils), "ParseEnum").MakeGenericMethod(typeof(LevelEventType));
        extension.Patch(parse, prefix: new HarmonyMethod(typeof(Program), nameof(CustomEvent)));
        Require(!Harmony.GetAllPatchedMethods().Any(m => m.DeclaringType == typeof(RDUtils) && m.Name == "ParseEnum" &&
            Harmony.GetPatchInfo(m).Owners.Contains(PatchRegistry.HarmonyId)), "Potato must leave ParseEnum to event extensions");
        CheckEditorEvents();
        CheckChartReads();
        Off(ctx.Registry);
        CheckEditorEvents();
        Require(first.SequenceEqual(Apply(ctx, false)), "Patch set changed on reapply");
        CheckEditorEvents();
        extension.UnpatchAll(extension.Id);
        Console.WriteLine("ON: identical patch set");
        Off(ctx.Registry);
        return first.Length;
    }

    static void CheckRendering()
    {
        var filters = (Dictionary<Type, string[]>)AccessTools.Field(typeof(FilterGpuPassModule), "signatures").GetValue(null);
        int sites = 0;
        foreach (var pair in filters)
        {
            var method = AccessTools.DeclaredMethod(pair.Key, "OnRenderImage");
            var code = PatchProcessor.GetCurrentInstructions(method);
            var ids = code.Where(c => c.opcode == OpCodes.Ldsfld && c.operand is FieldInfo f &&
                f.DeclaringType == typeof(ShaderPropertyIds)).Select(c => "_" + ((FieldInfo)c.operand).Name);
            Require(ids.SequenceEqual(pair.Value), $"Incorrect property IDs in {pair.Key}");
            sites += pair.Value.Length;
        }
        Require(filters.Count == 6 && sites == 19, "Unexpected filter coverage");
        Console.WriteLine($"{sites} filter property sites PASS");
    }

    // A second owner registers a non-stock name after Potato, as in the editor startup log.
    const LevelEventType CustomType = (LevelEventType)35793570;
    static bool CustomEvent(string str, ref LevelEventType __result)
    {
        if (str != "KeyLimiter") return true;
        __result = CustomType;
        return false;
    }

    static void CheckEditorEvents()
    {
        const string json = "[{\"name\":\"Flash\",\"executionTime\":\"OnBar\",\"properties\":[]}," +
            "{\"name\":\"KeyLimiter\",\"executionTime\":\"OnBar\",\"properties\":[]}]";
        long before = PotatoStats.JsonFastParses;
        var events = ADOStartup.DecodeLevelEventInfoList((List<object>)Json.Deserialize(json));
        Require(events.Count == 2 && PotatoStats.JsonFastParses == before, "Editor metadata must use stock JSON");
        foreach (var info in events.Values)
        {
            var type = RDUtils.ParseEnum(info.name, LevelEventType.None);
            Require(type == info.type && type == (info.name == "Flash" ? LevelEventType.Flash : CustomType),
                $"Editor event {info.name} resolved to {type}");
        }
        Console.WriteLine("Quartz fixture: Flash + KeyLimiter PASS");
    }

    static void CheckChartReads()
    {
        const string chart = "{\"settings\":{\"artist\":\"Test\",\"song\":\"A\\u0042\"},\"actions\":[]}";
        // The complete level methods require Unity's native filesystem and scene state.
        var read = AccessTools.DeclaredMethod(typeof(FastJsonAndDecodeModule), "ParseChart");
        foreach (string name in new[] { "LoadLevel", "GetCustomLevelName" })
        {
            var code = PatchProcessor.GetCurrentInstructions(AccessTools.DeclaredMethod(typeof(LevelData), name));
            Require(code.Count(c => c.Calls(read)) == (name == "LoadLevel" ? 2 : 1), $"Missing chart read in {name}");
        }
        long before = PotatoStats.JsonFastParses;
        Json.DeserializePartially(chart, "settings");
        Require(PotatoStats.JsonFastParses == before, "Unexpected non-actions partial hook");
        var full = (Dictionary<string, object>)read.Invoke(null, new object[] { chart });
        Require((string)((Dictionary<string, object>)full["settings"])["song"] == "AB" && full.ContainsKey("actions") &&
            PotatoStats.JsonFastParses == before + 1, "Full chart read failed");
        var header = (Dictionary<string, object>)Json.DeserializePartially(chart, "actions");
        Require(header.ContainsKey("settings") && !header.ContainsKey("actions") &&
            PotatoStats.JsonFastParses == before + 2, "Chart header read failed");
        Console.WriteLine("Chart reads + partial JSON scope PASS");
    }

    static string[] Apply(PotatoContext ctx, bool verbose)
    {
        var registry = ctx.Registry;
        Toggle(true);
        foreach (var f in registry.Failures) Console.WriteLine($"{f.Key.Id}: {f.Value}");
        var enabled = registry.Modules.Where(m => m.IsEnabled(ctx.Settings)).ToArray();
        Require(registry.Failures.Count == 0 && registry.Applied.SequenceEqual(enabled), "Module binding failure");
        int methods = 0, shared = 0, transforms = 0;
        var inventory = new List<string>();
        var problems = new List<string>();
        var modules = new HashSet<Type>();
        foreach (var method in Harmony.GetAllPatchedMethods().OrderBy(m => m.FullDescription()))
        {
            var info = Harmony.GetPatchInfo(method);
            var hooks = new List<string>();
            var owners = new HashSet<Type>();
            bool canSkip = false;
            void Inspect(string kind, IEnumerable<Patch> patches)
            {
                foreach (var patch in patches.Where(p => p.owner == PatchRegistry.HarmonyId))
                {
                    var hook = patch.PatchMethod;
                    var type = hook.DeclaringType;
                    while (type.IsNested) type = type.DeclaringType;
                    modules.Add(type);
                    owners.Add(type);
                    canSkip |= kind == "prefix" && hook.ReturnType == typeof(bool);
                    hooks.Add($"{kind} {type.Name}.{hook.Name}");
                    inventory.Add($"{method.FullDescription()} {kind} {hook.FullDescription()}");
                }
            }
            Inspect("prefix", info.Prefixes);
            Inspect("postfix", info.Postfixes);
            Inspect("transpiler", info.Transpilers);
            Inspect("finalizer", info.Finalizers);
            if (hooks.Count == 0) continue;
            methods++;
            string name = method.DeclaringType.Name + "." + method.Name;
            if (owners.Count > 1)
            {
                shared++;
                if (verbose) Console.WriteLine($"{method.FullDescription()}: {string.Join("; ", hooks)}");
                if (canSkip && !VirtualGuard(method, name, info))
                    problems.Add("Shared skipping prefix: " + name);
                if (name == "scrLevelMaker.MakeLevel")
                    Require(PatchProcessor.GetSortedPatchMethods(method, info.Postfixes.ToArray())
                        .Select(p => p.Name).SequenceEqual(new[] { "ResetFloors", "Seed" }), "Floor index reset after seeding");
            }
            if (info.Transpilers.Count == 0) continue;
            var ordered = PatchProcessor.GetSortedPatchMethods(method, info.Transpilers.ToArray());
            if (ordered.Count > 1 && !CombinedRewrite(name, ordered)) problems.Add("Review multiple transpilers: " + name);
            var previous = PatchProcessor.GetCurrentInstructions(method, 0);
            for (int i = 0; i < ordered.Count; i++)
            {
                var next = PatchProcessor.GetCurrentInstructions(method, i + 1);
                if (previous.Select(c => c.ToString()).SequenceEqual(next.Select(c => c.ToString())))
                    problems.Add($"No IL change: {name} ({ordered[i].Name})");
                previous = next;
                transforms++;
            }
        }
        CheckReserved();
        Require(enabled.All(m => modules.Contains(m.GetType())), "Missing module hooks");
        Require(inventory.Distinct().Count() == inventory.Count, "Duplicate Harmony hook");
        Require(inventory.Count == registry.PatchCount, "Patch count mismatch");
        Require(problems.Count == 0, string.Join("\n", problems));
        Require(LoadingIL.ChangedBodies == 0, $"{LoadingIL.ChangedBodies} pinned bodies changed");
        Console.WriteLine($"{registry.Applied.Count}/{enabled.Length} applied, {registry.Failures.Count} failures, {methods} methods, " +
            $"{inventory.Count} owned patches, {shared} shared, {transforms} effective transpilers, 0 prefix conflicts");
        return inventory.OrderBy(x => x).ToArray();
    }

    static bool CombinedRewrite(string name, List<MethodInfo> ordered)
    {
        string expected = name switch
        {
            "scnGame.LoadLevel" => "LoadCall,Sweep",
            "scnGame.FinishCustomLevelLoading" or "scnGame.ResetScene" => "Components,Project",
            "scrConductor.Update" => "HitNames,Update",
            "scrController.Update" => "Combos,PlayerLoops",
            "scrPlanet.MoveToNextFloor" => "Landing,Project",
            "scrPlanet.ScrubToFloorNumber" => "Seek,PlanetSeek",
            "ffxCameraPlus.StartEffect" => "CameraIL,CameraReads",
            "scrObjectDecoration.SetDepth" => "ObjectDepth,ParentReads",
            "CameraFilterPackLegacy_Blur_Focus.OnRenderImage" => "Focus,Rewrite",
            _ => null
        };
        return string.Join(",", ordered.Select(m => m.Name)) == expected;
    }

    static bool VirtualGuard(MethodBase target, string name, Patches info)
    {
        // One conditional replacement may share a target with observers and stock-only rewrites.
        var skips = info.Prefixes.Where(p => p.PatchMethod.ReturnType == typeof(bool)).ToArray();
        // A resting focus takes a single sample, whose size the other module's rewrite leaves alone.
        if (name == "CameraFilterPackLegacy_Blur_Focus.OnRenderImage")
            return info.Prefixes.Single().PatchMethod == AccessTools.Method(typeof(FilterRenderOptModule), "Fuse") &&
                info.Postfixes.Count + info.Finalizers.Count == 0;
        // The divisor hook saves its state for a finalizer, so it has to run before the one that skips.
        if (name == "CameraFilterPack_Blur_Movie.OnRenderImage")
            return PatchProcessor.GetSortedPatchMethods(target, info.Prefixes.ToArray()).Select(m => m.Name).SequenceEqual(new[] { "BeginDivisor", "Fuse" });
        // The hook only stops the editor while another level opens. The rewrite is inside the stock body.
        if (name == "scnEditor.Update")
            return skips.Single().PatchMethod.Name == "UpdateEditor" && info.Transpilers.Single().PatchMethod.Name == "Scrolling" &&
                info.Postfixes.Count + info.Finalizers.Count == 0;
        // Physical bursts leave virtual levels alone, and virtual bursts leave physical ones alone.
        if (name == "scrPlayer.OttoHoldHit")
            return skips.Length == 2 && skips.Select(p => p.PatchMethod.DeclaringType).OrderBy(t => t.Name)
                .SequenceEqual(new[] { typeof(PhysicalBurst), typeof(VirtualGameplayStep) }) && !VirtualTileRuntime.Active &&
                skips.All(p => (bool)p.PatchMethod.Invoke(null, new object[] { null, null }));
        if (name is "scnGame.ResetScene" or "scnEditor.SaveState" or "scnEditor.ObjectsAtMouse" ||
            EditorOperations.Any(operation => name == "scnEditor." + operation))
        {
            var ordered = PatchProcessor.GetSortedPatchMethods(target, skips);
            var first = ordered.First();
            string expectedName = name switch { "scnGame.ResetScene" => "Reset", "scnEditor.SaveState" => "SaveState",
                "scnEditor.ObjectsAtMouse" => "Objects", _ => "Edit" };
            return first.Name == expectedName && first.DeclaringType == (expectedName is "Edit" or "Objects" ? typeof(EditorHooks) : typeof(EditorSession)) &&
                skips.Any(p => p.PatchMethod == first && p.priority == Priority.First) &&
                ordered.Skip(1).All(p => p.DeclaringType == typeof(EditorSnapshotAndBatchModule) &&
                    PatchProcessor.GetOriginalInstructions(p).Any(c => c.operand is MethodInfo m && m.DeclaringType == typeof(VirtualEditor)));
        }
        if (skips.Length != 1) return false;
        var hook = skips[0].PatchMethod;
        if (hook.DeclaringType == typeof(DecoStore))
        {
            if (name == "TextureManager.GetOrAddSprite")
                return hook.Name == "ReplaySprite" && info.Transpilers.Single().PatchMethod.Name == "Probe";
            return name == "scnGame.UpdateDecorationObjects" && hook.Name == "Build" &&
                info.Prefixes.Where(p => p.PatchMethod != hook).All(p => p.PatchMethod.ReturnType == typeof(void)) &&
                info.Finalizers.Select(p => p.PatchMethod.Name).OrderBy(n => n).SequenceEqual(new[] { "End", "EndBulk", "EndLoad" });
        }
        string expected = name switch
        {
            "LevelData.GetCustomLevelName" => "LevelName",
            "scnGame.LoadAndPlayLevel" => "LoadAndPlay",
            "scnGame.ApplyEventsToFloors" => "ApplyEvents",
            "scnGame.PrepVfx" => "Prep",
            "scrLevelMaker.MakeLevel" => "Make",
            "scrConductor.PlayHitTimes" => "Schedule",
            "scrController.Scrub" => "Scrub",
            "scrFloor.Reset" or "scrFloor.Update" => "NotProxy",
            "scrLevelMaker.DrawHolds" => "DrawHolds",
            "scrPlanet.ScrubToFloorNumber" or "scrPlayer.Revive" => "Focus",
            "scrVfxPlus.ScrubToTime" => "Seek",
            _ => null
        };
        if (hook.Name != expected || (hook.DeclaringType != typeof(VirtualTileModule) &&
            hook.DeclaringType != typeof(VirtualAudioBridge) && hook.DeclaringType != typeof(VirtualAttachmentsBridge))) return false;
        if (hook.Name == "LevelName") return Calls(typeof(LevelData), "GetCustomLevelName", "ParseChart");
        if (hook.Name == "LoadAndPlay") return info.Prefixes.Single(p => p.PatchMethod.Name == "BeginGame").priority > skips[0].priority;
        return !VirtualTileRuntime.Active && (bool)hook.Invoke(null, new object[hook.GetParameters().Length]);
    }

    static T Field<T>(Type type, string name) => (T)AccessTools.Field(type, name).GetValue(null);
    static bool Calls(Type type, string method, string name, params Type[] signature) =>
        PatchProcessor.GetCurrentInstructions(AccessTools.DeclaredMethod(type, method, signature.Length == 0 ? null : signature))
            .Any(c => c.operand is MethodInfo m && m.Name == name && m.DeclaringType.Assembly == typeof(PotatoSettings).Assembly);

    static void CheckReserved()
    {
        foreach (var method in Harmony.GetAllPatchedMethods())
            if ((method.DeclaringType == typeof(RDUtils) && method.Name == "ParseEnum") ||
                (method.DeclaringType == typeof(Json) && method.Name == "Deserialize"))
                Require(!Harmony.GetPatchInfo(method).Owners.Contains(PatchRegistry.HarmonyId), "Reserved method: " + method);
    }

    static void CheckSites(PotatoSettings s)
    {
        var decode = PatchProcessor.GetCurrentInstructions(AccessTools.DeclaredMethod(typeof(LevelEvent), "Decode"));
        Require(decode.Count(c => c.operand is MethodInfo m && m.Name == "ParseProperty") == 2 &&
            decode.Count(c => c.operand is MethodInfo m && m.Name == "BoxProperty") == 1 &&
            decode.Count(c => c.operand is MethodInfo m && m.Name == "ParseEnum" && m.DeclaringType == typeof(RDUtils)) == 1 &&
            Calls(typeof(TextureManager), "GetOrAddSprite", "GuardSprite") &&
            !Calls(typeof(TextureManager), "AddTexture", "GuardSprite") &&
            Calls(typeof(ffxSetFilterAdvancedPlus), "ResetFilters", "Resolve") &&
            Calls(typeof(scrConductor), "PropagateOnBeat", "Notify") &&
            Calls(typeof(ffxMoveDecorationsPlus), "StartEffect", "Tagged") &&
            Calls(typeof(scrHUDText), "Update", "SetShown") && Calls(typeof(scrHUDText), "Update", "SetShadow"), "Missing scoped call rewrite");
        CheckPadded();
        var iterator = AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(scrTextDecoration), "SetCollider", Type.EmptyTypes));
        Require(PatchProcessor.GetCurrentInstructions(iterator).Any(c => c.Calls(AccessTools.Method(
            typeof(DecorationRuntimeFastPathModule), "Acquire"))), "Text lease");
        var prep = Harmony.GetPatchInfo(Field<MethodInfo>(typeof(LevelLifecycle), "Prepare"));
        Require(prep.Postfixes.Any(p => p.PatchMethod.Name == "Prewarm" && p.priority == Priority.Last &&
            p.PatchMethod.ReturnType == typeof(void)) == s.PrewarmRecolorMeshes &&
            Calls(typeof(scnEditor), "ObjectsAtMouse", "Nearby") == s.BulkEditorPicking, "Editor pilots");
        Console.WriteLine("2.1 exact call sites + reserved owner checks PASS");
        Require(Calls(typeof(scnGame), "PrepVfx", "SortEffects", PrepSignature) &&
            Calls(typeof(scrPlanet), "MoveToNextFloor", "LandingDummies") &&
            Calls(typeof(ffxSetFilterAdvancedPlus), "OnDestroy", "ContainsAdded") &&
            Calls(typeof(scrHoldRenderer), "CreateMesh", "UploadTopology") &&
            Calls(typeof(scrObjectDecoration), "SetScale", "SetPolygon") &&
            Calls(typeof(scrObjectDecoration), "SetDepth", "ResolveAppearance") &&
            Calls(typeof(scrDecorationManager), "UpdateDecorationTilingLateUpdate", "SetWrap") &&
            Calls(typeof(FloorMesh), "GenerateMesh", "HexVertices") &&
            Calls(typeof(LevelData), "Decode", "FirstPause") &&
            Calls(typeof(scnCLS), "CreateFloors", "SavedKeys") && Calls(typeof(scnCLS), "SearchLevels", "BeginSearch") &&
            Calls(typeof(scnCLS), "SelectLevel", "TileIndex") && Calls(typeof(TextureScale), "ThreadedScale", "ScalePixels") &&
            Calls(typeof(scnEditor), "PasteFloors", "TryInsert"), "Missing 2.3 rewrite");
        foreach (string name in new[] { "PasteTrackColorSingleTile", "PasteHitsoundSingleTile" })
            Require(Calls(typeof(scnEditor), name, "TryPrevious"), name);
        foreach (string name in new[] { "DeleteSubsequentFloors", "DeletePrecedingFloors", "DeleteMultiSelection" })
            Require(Calls(typeof(scnEditor), name, "DeleteMiddle"), name);
        foreach (var (type, method, hook) in new[] {
            (typeof(ffxSetInputEventPlus), "PrepVfx", "BindInput"), (typeof(FloorMesh), "WeldConnectionsForVertices", "Weld"),
            (typeof(scnEditor), "MultiCopyFloors", "CopyFloors"), (typeof(scnEditor), "MultiCopyDecorations", "CopyDecorations"),
            (typeof(RDUtils), "RemoveRichTags", "Strip"), (typeof(RDString), "CharIsCJKPunctuation", "Punctuation") })
            Require(Harmony.GetPatchInfo(AccessTools.DeclaredMethod(type, method)).Prefixes
                .Any(p => p.owner == PatchRegistry.HarmonyId && p.PatchMethod.Name == hook), hook);
        Console.WriteLine("2.3 scoped rewrites and prefixes PASS");
    }

    // Every reader of an image's size, and everything that would show the extra texels of a padded texture.
    static void CheckPadded()
    {
        var asset = typeof(TextureManager.CustomSprite);
        bool Sides(MethodBase method) => PatchProcessor.GetCurrentInstructions(method).Where(c => c.operand is MethodInfo m && m.Name is "Width" or "Height" or "get_width" or "get_height" &&
            typeof(Texture).IsAssignableFrom(((MethodInfo)c.operand).GetParameters().FirstOrDefault()?.ParameterType ?? ((MethodInfo)c.operand).DeclaringType))
            .All(c => ((MethodInfo)c.operand).DeclaringType == typeof(PaddedImages));
        Require(Calls(typeof(TextureManager), "GetOrAddSprite", "LoadSprite") && !Calls(typeof(TextureManager), "AddTexture", "LoadSprite"), "Only sprites may take padded images");
        foreach (var method in new MethodBase[] { AccessTools.GetDeclaredConstructors(asset, false).Single(),
            AccessTools.DeclaredMethod(typeof(scrVisualDecoration), "SetTextureScaleMultiplier"), AccessTools.DeclaredMethod(typeof(scrVisualDecoration), "GetDecorationPixelsSizeInUnits") })
            Require(PatchProcessor.GetCurrentInstructions(method).Count(c => c.operand is MethodInfo { Name: "Width" or "Height" } m && m.DeclaringType == typeof(PaddedImages)) == 2 && Sides(method),
                "Image size in " + method);
        foreach (var (type, name, hook) in new[] { (typeof(scrVisualDecoration), "SetSprite", "Show"), (typeof(scrVisualDecoration), "SetTile", "Repeat"),
            (typeof(scrParticleDecoration), "SetSprite", "Whole"), (typeof(scrCustomBackgroundSprite), "SetCustomBG", "Whole"), (asset, "Dispose", "Release") })
        {
            var info = AccessTools.GetDeclaredMethods(type).Where(m => m.Name == name).Select(Harmony.GetPatchInfo).Where(p => p != null).ToArray();
            Require(info.SelectMany(p => p.Prefixes.Concat(p.Postfixes)).Any(p => p.PatchMethod.DeclaringType == typeof(PaddedImages) && p.PatchMethod.Name == hook), $"{type.Name}.{name}: {hook}");
        }
    }

    static readonly Type[] PrepSignature = { typeof(List<scrFloor>), typeof(int), typeof(List<LevelEvent>), typeof(bool) };
    static readonly string[] EditorOperations = { "PasteTrackColorSingleTile", "PasteHitsoundSingleTile",
        "MultiCopyFloors", "MultiCopyDecorations", "DeleteSubsequentFloors", "DeletePrecedingFloors",
        "DeleteMultiSelection", "PasteFloors" };
    static object Invoke(Type type, string method, params object[] args) =>
        AccessTools.DeclaredMethod(type, method).Invoke(null, args);

    sealed class UnityObjects : IDisposable
    {
        static readonly FieldInfo ptr = AccessTools.Field(typeof(Object), "m_CachedPtr");
        readonly List<Object> objects = new();
        GCHandle ids = GCHandle.Alloc(Enumerable.Range(1, 256).ToArray(), GCHandleType.Pinned);

        public T Live<T>() where T : Object => (T)Live(typeof(T));
        public Object Live(Type type)
        {
            Require(objects.Count < ((int[])ids.Target).Length, "Fixture exhausted pinned Unity IDs");
            var item = (Object)FormatterServices.GetUninitializedObject(type);
            ptr.SetValue(item, ids.AddrOfPinnedObject() + objects.Count * sizeof(int));
            objects.Add(item);
            return item;
        }

        public void Dispose()
        {
            foreach (var item in objects) ptr.SetValue(item, IntPtr.Zero);
            objects.Clear();
            ids.Free();
        }
    }

    static class FreeRoamCells
    {
        static FloorIcon? refreshed;
        static float alpha, icon;
        static readonly Dictionary<SpriteRenderer, float> sprites = new();
        static bool Refresh(scrFloor __instance) { refreshed = __instance.floorIcon; return false; }
        static bool MaterialAlpha(int __0, float __1)
        {
            Require(__0 == ShaderPropertyIds.Alpha, "FreeRoam material property must be _Alpha");
            alpha = __1;
            return false;
        }
        static bool IconAlpha(Color __0) { icon = __0.a; return false; }
        static bool SpriteAlpha(SpriteRenderer __instance, Color __0) { sprites[__instance] = __0.a; return false; }
        static bool MeshColor(FloorMeshRenderer __instance)
        {
            Require(__instance.material, "FreeRoam mesh color write without material");
            return false;
        }

        public static void Check()
        {
            using var store = VirtualFixture.Tiny(0, 0, 0);
            store.Add(VirtualFixture.Event(1, LevelEventType.FreeRoam, new() {
                ["duration"] = 4, ["size"] = new Vector2(2, 2) }), 0);
            store.Add(VirtualFixture.Event(1, LevelEventType.FreeRoamTwirl, new() { ["position"] = Vector2.right }), 1);
            var tile = Tuple.Create(1, TileRelativeTo.Start);
            store.Add(VirtualFixture.Event(0, LevelEventType.MoveTrack, new() {
                ["startTile"] = tile, ["endTile"] = tile, ["duration"] = 2f, ["opacity"] = 0f }), 2);
            VirtualFixture.Build(store);
            store.Seek(0, 0, new VirtualFixture());
            using var objects = new UnityObjects();
            var engine = new Harmony("tests.freeroam-cells");
            void Stub(Type type, string method, string hook, params Type[] args) =>
                engine.Patch(AccessTools.DeclaredMethod(type, method, args), prefix: new HarmonyMethod(typeof(FreeRoamCells), hook));
            try
            {
                Stub(typeof(scrFloor), "UpdateIconSprite", nameof(Refresh), typeof(bool));
                Stub(typeof(scrFloor), "SetIconColor", nameof(IconAlpha), typeof(Color));
                Stub(typeof(Material), "SetFloat", nameof(MaterialAlpha), typeof(int), typeof(float));
                Stub(typeof(SpriteRenderer), "set_color", nameof(SpriteAlpha), typeof(Color));
                Stub(typeof(FloorMeshRenderer), "set_color", nameof(MeshColor), typeof(Color));
                var cells = new scrFloor[4];
                for (int i = 0; i < cells.Length; i++)
                {
                    store.ReadCell(0, i, out var sample);
                    var cell = cells[i] = objects.Live<scrFloor>();
                    cell.isLandable = sample.Landable;
                    cell.isSwirl = i != 1;
                    cell.floorIcon = i == 1 ? FloorIcon.None : FloorIcon.Swirl;
                    refreshed = null;
                    VirtualAttachmentsBridge.ApplyCellIcon(cell, sample.Swirl);
                    var expected = i == 1 ? FloorIcon.Swirl : FloorIcon.None;
                    Require(cell.floorIcon == expected && refreshed == expected && cell.isSwirl == (i == 1),
                        $"FreeRoamTwirl [{i % 2},{i / 2}]");
                }

                var active = cells[1];
                active.outline = true;
                active.floorRenderer = objects.Live<FloorMeshRenderer>();
                active.floorRenderer.material = objects.Live<Material>();
                active.outlineSprite = objects.Live<SpriteRenderer>();
                active.topGlow = objects.Live<SpriteRenderer>();
                active.bottomGlow = objects.Live<SpriteRenderer>();
                foreach (var (time, opacity) in new[] { (0d, 1f), (.5, .5f), (1d, 0f) })
                {
                    store.EvalCell(0, 1, time, out var pose);
                    Require(pose.Opacity == opacity && pose.Glow == 1, "FreeRoam MoveTrack sample");
                    foreach (bool paused in new[] { false, true })
                    {
                        sprites.Clear();
                        alpha = icon = float.NaN;
                        VirtualAttachmentsBridge.ApplyCellVisuals(active, in pose, paused);
                        Require(active.opacity == opacity && alpha == opacity && (paused ? float.IsNaN(icon) : icon == opacity) &&
                            sprites[active.outlineSprite] == opacity && sprites[active.topGlow] == opacity * .8f &&
                            sprites[active.bottomGlow] == opacity * .8f, $"FreeRoam immediate fade {opacity}, paused={paused}");
                    }
                }
                store.EvalCell(0, 0, .5, out var bare);
                sprites.Clear();
                alpha = icon = float.NaN;
                VirtualAttachmentsBridge.ApplyCellVisuals(cells[0], in bare, false);
                Require(cells[0].opacity == .5f && float.IsNaN(alpha) && sprites.Count == 0, "FreeRoam missing renderer/sprites");
                active.floorRenderer.material = null;
                icon = float.NaN;
                VirtualAttachmentsBridge.ApplyCellVisuals(active, in bare, false);
                Require(float.IsNaN(alpha) && float.IsNaN(icon) && sprites[active.outlineSprite] == .5f,
                    "FreeRoam missing mesh material");
                Console.WriteLine("#32 FreeRoamTwirl [1,0], immediate MoveTrack alpha, pause and null guards PASS");
            }
            finally
            {
                engine.UnpatchAll(engine.Id);
                sprites.Clear();
            }
        }
    }

    // Drive the registered hooks in custom-level ResetScene order without a Unity player.
    static class LandingRetry
    {
        static readonly Dictionary<Component, Transform> transforms = new();
        static readonly Dictionary<Transform, Transform> parents = new();
        static readonly Dictionary<Component, GameObject> gameObjects = new();
        static readonly Dictionary<GameObject, Component> watches = new();
        static UnityObjects objects;
        static int attached, released;

        static bool TransformOf(Component __instance, ref Transform __result)
        { __result = transforms[__instance]; return false; }
        static bool ParentOf(Transform __instance, ref Transform __result)
        { __result = parents[__instance]; return false; }
        static bool GameObjectOf(Component __instance, ref GameObject __result)
        { __result = gameObjects[__instance]; return false; }
        static bool Active(ref bool __result) { __result = true; return false; }
        static bool Skip() => false;
        static bool Attach(GameObject __instance, Type __0, ref Component __result)
        {
            __result = (Component)objects.Live(__0);
            watches.Add(__instance, __result);
            gameObjects.Add(__result, __instance);
            attached++;
            return false;
        }
        static bool Release(Object __0)
        {
            Require(AccessTools.Field(__0.GetType(), "Invalidate").GetValue(__0) == null &&
                watches.Remove(gameObjects[(Component)__0]), "Watcher still subscribed or released twice");
            released++;
            return false;
        }

        public static void Check()
        {
            var engine = new Harmony("tests.landing-retry");
            void Stub(Type type, string method, string hook, params Type[] args) =>
                engine.Patch(AccessTools.DeclaredMethod(type, method, args), prefix: new HarmonyMethod(typeof(LandingRetry), hook));
            var instance = AccessTools.Field(typeof(scrController), "_instance");
            var previous = instance.GetValue(null);
            var module = typeof(BeatAndFloorFastPathModule);
            var draw = Harmony.GetPatchInfo(AccessTools.DeclaredMethod(typeof(scrLevelMaker), "DrawMultiPlanet", new[] { typeof(bool) }));
            var begin = draw.Prefixes.Single(p => p.PatchMethod.DeclaringType == module).PatchMethod;
            var end = draw.Postfixes.Single(p => p.PatchMethod.DeclaringType == module).PatchMethod;
            var lookup = PatchProcessor.GetCurrentInstructions(AccessTools.DeclaredMethod(typeof(scrPlanet), "MoveToNextFloor"))
                .Select(c => c.operand).OfType<MethodInfo>().Single(m => m.DeclaringType == module && m.Name == "LandingDummies");
            objects = new UnityObjects();
            try
            {
                Stub(typeof(RDC), "get_hideTaroGimmicks", nameof(Skip));
                Stub(typeof(ADOBase), "get_isLevelEditor", nameof(Skip));
                Stub(typeof(Component), "get_transform", nameof(TransformOf));
                Stub(typeof(Transform), "get_parent", nameof(ParentOf));
                Stub(typeof(Component), "get_gameObject", nameof(GameObjectOf));
                Stub(typeof(GameObject), "get_activeInHierarchy", nameof(Active));
                Stub(typeof(Behaviour), "get_isActiveAndEnabled", nameof(Active));
                Stub(typeof(GameObject), "AddComponent", nameof(Attach), typeof(Type));
                Stub(typeof(Object), "set_hideFlags", nameof(Skip), typeof(HideFlags));
                Stub(typeof(Object), "Destroy", nameof(Release), typeof(Object));
                var owner = objects.Live<scrController>();
                instance.SetValue(null, owner);
                T Make<T>() where T : Component
                {
                    var item = objects.Live<T>();
                    transforms[item] = objects.Live<Transform>();
                    return item;
                }
                var a = Make<scrFloor>();
                var b = Make<scrFloor>();
                var list = owner.dummyPlanets = Enumerable.Range(0, 32).Select(_ => Make<PlanetRenderer>()).ToList();
                foreach (var dummy in list) gameObjects[dummy] = objects.Live<GameObject>();
                object Index() => Field<object>(module, "parents");
                void Land(scrFloor floor)
                {
                    int calls = 0;
                    bool Match(PlanetRenderer item) => parents[transforms[item]] == transforms[floor];
                    Predicate<PlanetRenderer> predicate = item => { calls++; return Match(item); };
                    var result = (List<PlanetRenderer>)lookup.Invoke(null, new object[] { list, predicate, floor });
                    Require(result.SequenceEqual(list.Where(Match)) && calls == result.Count, "Landing bucket order or full scan");
                }
                for (int retry = 0; retry < 2; retry++)
                {
                    int before = attached;
                    begin.Invoke(null, null);
                    for (int i = 0; i < list.Count; i++) parents[transforms[list[i]]] = transforms[i % 2 == 0 ? a : b];
                    end.Invoke(null, new object[] { true });
                    Invoke(typeof(LevelLifecycle), "ResetDecorations");
                    Invoke(typeof(LevelLifecycle), "ResetLevel");
                    Require(Index() == null && attached == before, "Watchers built before first landing");
                    Land(a);
                    var index = Index();
                    Require(index != null && attached == before + list.Count, "First landing did not index all dummies");
                    Land(b);
                    Land(a);
                    Require(index == Index() && attached == before + list.Count && released == before,
                        "Retry did not reuse one parent index");
                    parents[transforms[list[0]]] = transforms[b];
                    var watch = watches[gameObjects[list[0]]];
                    AccessTools.Method(watch.GetType(), "OnTransformParentChanged").Invoke(watch, null);
                    Require(Index() == null, "Reparent kept stale index");
                    Land(b);
                    Require(Index() != null && attached == before + 2 * list.Count && released == before + list.Count,
                        "Reparent did not rebuild once");
                    Invoke(typeof(LevelLifecycle), "ResetLevel");
                    Require(Index() == null && watches.Count == 0 && released == attached, "Reset leaked watchers");
                }
                Console.WriteLine("#15 custom-level retries: lazy landing index, reuse, reparent and reset PASS");
            }
            finally
            {
                begin.Invoke(null, null);
                instance.SetValue(null, previous);
                engine.UnpatchAll(engine.Id);
                transforms.Clear();
                parents.Clear();
                gameObjects.Clear();
                watches.Clear();
                attached = released = 0;
                objects.Dispose();
                objects = null;
            }
        }
    }

    static void Check23Owners(bool veto)
    {
        var prep = typeof(PrepVfxAndEventsFastModule);
        Invoke(prep, "BeginPrep", AccessTools.DeclaredMethod(typeof(scnGame), "PrepVfx", PrepSignature), new List<scrFloor>(), true, false);
        try { Require(Field<bool>(prep, "canIndex") != veto, "Input tag owner"); }
        finally { Invoke(prep, "EndPrep", true); }
        Require((bool)Invoke(typeof(BeatAndFloorFastPathModule), "ParentageSafe") != veto, "Landing owner");
        Invoke(typeof(HoldRendererDirtyCacheModule), "CheckTopology");
        Require(Field<bool>(typeof(HoldRendererDirtyCacheModule), "topologySafe") != veto, "Hold topology owner");
        foreach (var flag in new[] { "polygonSafe", "appearanceSafe", "tilingSafe" })
            Require(Field<bool>(typeof(DecorationRuntimeFastPathModule), flag) != veto, flag);
        var index = default(FilterReflectionAndBlitFixModule.Membership<UnityEngine.GameObject>);
        try
        {
            var items = new List<UnityEngine.GameObject>(new UnityEngine.GameObject[32]);
            Require(FilterReflectionAndBlitFixModule.ContainsAdded(items, null, ref index) &&
                Field<bool>(typeof(ScratchLease<HashSet<UnityEngine.GameObject>>), "inUse") != veto, "Filter teardown owner");
        }
        finally { index.Dispose(); }

        var editor = typeof(EditorSnapshotAndBatchModule);
        var polygon = new List<UnityEngine.Vector2>(new UnityEngine.Vector2[4]);
        var inset = new List<UnityEngine.Vector2>(polygon);
        Require((bool)Invoke(editor, "Weld", polygon, new List<int> { 0, 1, 2, 3 }, inset, 1, 2) == veto &&
            inset.Count == (veto ? 4 : 2) && (bool)Invoke(editor, "StockGeometry") != veto, "TileArc weld/hexagon");
        Require((bool)Invoke(editor, "CanCopy") != veto && (bool)Invoke(editor, "UnobservedPath") != veto, "Editor copy/path");
        foreach (var op in EditorOperations)
            Require((bool)Invoke(editor, "EditorExclusive", (object)new[] { op }) != veto, "Editor owner: " + op);
        Require((Invoke(typeof(FastJsonAndDecodeModule), "BeginPauses") == null) == veto, "Legacy Pause owner");

        var cls = typeof(ClsAndScalingOptModule);
        var scene = (scnCLS)FormatterServices.GetUninitializedObject(typeof(scnCLS));
        scene.loadedLevels = new();
        scene.sortedLevelKeys = new() { "key" };
        Require((Invoke(cls, "BeginSearch", scene) == null) == veto, "CLS search owner");
        var tile = (CustomLevelTile)FormatterServices.GetUninitializedObject(typeof(CustomLevelTile));
        tile.levelKey = "key";
        var texture = (UnityEngine.Texture2D)FormatterServices.GetUninitializedObject(typeof(UnityEngine.Texture2D));
        var ptr = AccessTools.Field(typeof(UnityEngine.Object), "m_CachedPtr");
        var ids = GCHandle.Alloc(new[] { 1, 2 }, GCHandleType.Pinned);
        try
        {
            ptr.SetValue(tile, ids.AddrOfPinnedObject());
            ptr.SetValue(texture, ids.AddrOfPinnedObject() + sizeof(int));
            Invoke(cls, "Reindex", scene, true);
            var tiles = new Dictionary<string, CustomLevelTile> { ["key"] = tile };
            Require((int)Invoke(cls, "TileIndex", scene, tile, tiles) == (veto ? -1 : 0), "CLS select owner");
            Require((bool)Invoke(cls, "CanScale", null, texture, 16, 16, true) != veto, "Texture worker owner");
        }
        finally
        {
            ptr.SetValue(tile, IntPtr.Zero);
            ptr.SetValue(texture, IntPtr.Zero);
            ids.Free();
        }
        Console.WriteLine("2.3 input, planets, holds, filters, decorations, editor, mesh, Pause, CLS and scale " +
            (veto ? "vetoes" : "eligibility") + " PASS");
    }

    static void Observer() { }
    static int textObservations;
    static void ObserveText() => textObservations++;
    static readonly List<scnEditor> quitCalls = new();
    static bool ObserveQuit(scnEditor __instance, ref bool __result)
    {
        quitCalls.Add(__instance);
        __result = true;
        return false;
    }

    static void CheckEditorRelease()
    {
        var test = new Harmony("tests.editor-quit");
        var type = typeof(EditorSnapshotAndBatchModule);
        var quit = AccessTools.DeclaredMethod(typeof(scnEditor), "TryApplicationQuit");
        test.Patch(quit, prefix: new HarmonyMethod(typeof(Program), nameof(ObserveQuit)));
        var closed = (scnEditor)FormatterServices.GetUninitializedObject(typeof(scnEditor));
        var live = (scnEditor)FormatterServices.GetUninitializedObject(typeof(scnEditor));
        var ptr = AccessTools.Field(typeof(UnityEngine.Object), "m_CachedPtr");
        var id = GCHandle.Alloc(new int[] { 1 }, GCHandleType.Pinned);
        ptr.SetValue(live, id.AddrOfPinnedObject());
        var records = Field<List<(int,WeakReference<scnEditor>)>>(type, "editors");
        var first = (Func<bool>)quit.CreateDelegate(typeof(Func<bool>), closed);
        var second = (Func<bool>)quit.CreateDelegate(typeof(Func<bool>), live);
        int foreign = 0;
        Func<bool> extra = () => { foreign++; return true; };
        try
        {
            records.Add((0, new(closed)));
            records.Add((0, new(live)));
            records.Add((1, new(live)));
            UnityEngine.Application.wantsToQuit += first;
            UnityEngine.Application.wantsToQuit += second;
            UnityEngine.Application.wantsToQuit += extra;
            new EditorSnapshotAndBatchModule().OnResetCaches();
            AccessTools.Method(type, "Closed").Invoke(null, new object[] { default(UnityEngine.SceneManagement.Scene) });
            AccessTools.Method(typeof(UnityEngine.Application), "Internal_ApplicationWantsToQuit").Invoke(null, null);
            Require(records.Count == 1 && records[0].Item1 == 1 && quitCalls.Count == 1 &&
                ReferenceEquals(quitCalls[0], live) && foreign == 1, "quit handler identity");
            Console.WriteLine("A3 destroyed editor released, live/additive/foreign handlers preserved PASS");
        }
        finally
        {
            UnityEngine.Application.wantsToQuit -= first;
            UnityEngine.Application.wantsToQuit -= second;
            UnityEngine.Application.wantsToQuit -= extra;
            quitCalls.Clear();
            records.Clear();
            ptr.SetValue(live, IntPtr.Zero);
            id.Free();
            test.UnpatchAll(test.Id);
        }
    }
    static bool NoEngine(ref bool __result) { __result = false; return false; }
    static bool OfflinePath(ref string __result) { __result = "."; return false; }
    static void EncodeName(LevelEvent __instance, Dictionary<string,object> __result)
    {
        if (__instance.eventType == CustomType) __result["eventType"] = "KeyLimiter";
    }

    static void CheckRenderer(string path)
    {
        var assembly = Assembly.LoadFrom(path);
        var h = new Harmony("tests.renderer");
        var move = AccessTools.DeclaredMethod(typeof(scrPlanet), "MoveToNextFloor");
        var text = AccessTools.DeclaredMethod(typeof(scrHitTextManager), "ShowHitText");
        try
        {
            h.Patch(text, prefix: new HarmonyMethod(assembly.GetType("ADOFAIRenderer.Patch.Game.scrHitTextManagerPatch"), "Prefix"));
            h.Patch(move, postfix: new HarmonyMethod(assembly.GetType("ADOFAIRenderer.Patch.Game.FreeroamMacroPatch+PlanetMoveToNextFloorPatch"), "Postfix"));
            VirtualModCompat.RefreshHooks();
            Require(!VirtualModCompat.Unknown && !VirtualModCompat.UnknownHit && !QuartzHooks.Watching, "Renderer blocked bursts");
            h.Patch(move, postfix: new HarmonyMethod(typeof(Program), nameof(Observer)));
            VirtualModCompat.RefreshHooks();
            Require(VirtualModCompat.Unknown && VirtualModCompat.UnknownHit, "Renderer masked another hook");
            Console.WriteLine("Renderer hit text, FreeRoam and unknown hook fallback PASS");
        }
        finally { h.UnpatchAll(h.Id); VirtualModCompat.RefreshHooks(); }
    }

    static void Coexist(PotatoContext ctx, bool before)
    {
        Console.WriteLine("Mock Quartz installed " + (before ? "before" : "after") + " Potato");
        var key = new Harmony("quartz.module.keylimiter");
        var arc = new Harmony("quartz.module.tilearc");
        var opt = new Harmony("quartz.module.optimizer");
        var decode = new Harmony("quartz.module.strippedlevelsaveguard");
        var gc = new Harmony("quartz.tests.CollectOnLevelLoad");
        var observers = new Harmony("tests.other-observers");
        var engine = new Harmony("tests.offline");
        HarmonyMethod Hook(string name) => new(typeof(Program), name);
        void Observe(Harmony owner, Type type, string name) =>
            owner.Patch(AccessTools.DeclaredMethod(type, name), postfix: Hook(nameof(Observer)));
        void Install()
        {
            key.Patch(AccessTools.DeclaredMethod(typeof(RDUtils), "ParseEnum").MakeGenericMethod(typeof(LevelEventType)),
                prefix: Hook(nameof(CustomEvent)));
            key.Patch(AccessTools.DeclaredMethod(typeof(LevelEvent), "Encode"), postfix: Hook(nameof(EncodeName)));
            Observe(arc, typeof(FloorMesh), "GetPositions");
            Observe(opt, typeof(scrConductor), "PlayHitTimes");
            Observe(opt, typeof(scrFloor), "OnBeat");
            Observe(opt, typeof(scrFloor), "LateUpdate");
            Observe(opt, typeof(scrDecoration), "UpdatePosition");
            Observe(opt, typeof(scrVisualDecoration), "UpdateShader");
            Observe(opt, typeof(scrDecorationManager), "CreateDecoration");
            Observe(opt, typeof(scrParticleDecoration), "Update");
            Observe(gc, typeof(scnGame), "LoadLevel");
            Observe(decode, typeof(LevelData), "Decode");
            Observe(observers, typeof(ffxSetInputEventPlus), "PrepVfx");
            observers.Patch(AccessTools.DeclaredMethod(typeof(scrPlanet), "MoveToNextFloor"), prefix: Hook(nameof(Observer)));
            Observe(observers, typeof(scrHoldRenderer), "CreateMesh");
            Observe(observers, typeof(ffxSetFilterAdvancedPlus), "OnDestroy");
            Observe(observers, typeof(scrObjectDecoration), "SetScale");
            Observe(observers, typeof(scrObjectDecoration), "SetDepth");
            Observe(observers, typeof(scrDecorationManager), "UpdateDecorationTilingLateUpdate");
            Observe(observers, typeof(scnCLS), "SearchLevels");
            Observe(observers, typeof(scnCLS), "SelectLevel");
            Observe(observers, typeof(scnCLS), "CreateFloors");
            observers.Patch(AccessTools.DeclaredMethod(typeof(scnGame), "PrepVfx", PrepSignature), postfix: Hook(nameof(Observer)));
            observers.Patch(AccessTools.DeclaredMethod(typeof(RDUtils), "RemoveRichTags"), postfix: Hook(nameof(ObserveText)));
            observers.Patch(AccessTools.DeclaredMethod(typeof(RDString), "CharIsCJKPunctuation"), postfix: Hook(nameof(ObserveText)));
            Observe(observers, typeof(TextureScale), "BilinearScale");
            Observe(observers, typeof(scnEditor), "CopyEvent");
            Observe(observers, typeof(scnEditor), "OffsetFloorIDsInEvents");
            foreach (var name in EditorOperations)
                Observe(observers, typeof(scnEditor), name);
            observers.Patch(AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(scrTextDecoration), "SetCollider", Type.EmptyTypes)),
                postfix: Hook(nameof(Observer)));
            observers.Patch(Field<MethodInfo>(typeof(DecorationRuntimeFastPathModule), "lookup"), postfix: Hook(nameof(Observer)));
        }
        string[] Foreign() => Harmony.GetAllPatchedMethods().SelectMany(m =>
        {
            var p = Harmony.GetPatchInfo(m);
            return p.Prefixes.Concat(p.Postfixes).Concat(p.Transpilers).Concat(p.Finalizers)
                .Where(x => x.owner.StartsWith("quartz.") || x.owner == observers.Id)
                .Select(x => $"{m.FullDescription()}:{x.owner}:{x.PatchMethod.Name}");
        }).OrderBy(x => x).ToArray();
        void Guards(bool veto)
        {
            AccessTools.Method(typeof(LevelLifecycle), "RefreshOwners").Invoke(null, null);
            Require((bool)AccessTools.Method(typeof(EditorSnapshotAndBatchModule), "CanPrewarm").Invoke(null, null) != veto &&
                (bool)AccessTools.Method(typeof(AudioAndHitsoundOptModule), "CanPreload").Invoke(null, null) != veto &&
                Field<bool>(typeof(BeatAndFloorFastPathModule), "exclusive") != veto &&
                Field<bool>(typeof(DecorationRuntimeFastPathModule), "textSafe") != veto &&
                Field<bool>(typeof(DecorationRuntimeFastPathModule), "tagsSafe") != veto &&
                Field<bool>(typeof(GcStutterManagerModule), "conflict") == veto, "Owner veto mismatch");
        }
        if (!before) { Toggle(true); Guards(false); Check23Owners(false); }
        Install();
        var foreign = Foreign();
        engine.Patch(AccessTools.PropertyGetter(typeof(ADOBase), "isOfficialLevel"), prefix: Hook(nameof(NoEngine)));
        engine.Patch(AccessTools.PropertyGetter(typeof(LevelEvent), "enableProEvents"), prefix: Hook(nameof(NoEngine)));
        engine.Patch(AccessTools.PropertyGetter(typeof(Persistence), "DataPath"), prefix: Hook(nameof(OfflinePath)));
        engine.Patch(AccessTools.PropertyGetter(typeof(UnityEngine.Application), "dataPath"), prefix: Hook(nameof(OfflinePath)));
        if (before) Toggle(true);
        for (int i = 0; i < 2; i++)
        {
            Require(ctx.Registry.Applied.SequenceEqual(ctx.Registry.Modules) && ctx.Registry.Failures.Count == 0, "Coexistence binding failure");
            Guards(true);
            Check23Owners(true);
            textObservations = 0;
            Require(RDUtils.RemoveRichTags("a<b>c</b>") == "ac" &&
                (bool)Invoke(typeof(RDString), "CharIsCJKPunctuation", '。') && textObservations == 2 &&
                Calls(typeof(scnCLS), "CreateFloors", "SavedKeys") &&
                Calls(typeof(scnGame), "PrepVfx", "SortEffects", PrepSignature), "Pure hook coexistence");
            CheckReserved();
            CheckEditorEvents();
            RoundTrip(true);
            decode.UnpatchAll(decode.Id);
            RoundTrip();
            Observe(decode, typeof(LevelData), "Decode");
            Off(ctx.Registry);
            Require(foreign.SequenceEqual(Foreign()), "Foreign hooks changed after OFF");
            if (i == 0) Toggle(true);
        }
        opt.UnpatchAll(opt.Id);
        decode.UnpatchAll(decode.Id);
        arc.UnpatchAll(arc.Id);
        AccessTools.Method(typeof(GcStutterManagerModule), "CheckOwners").Invoke(null, null);
        Require(Field<bool>(typeof(GcStutterManagerModule), "conflict"), "Standalone GC owner not detected");
        gc.UnpatchAll(gc.Id);
        key.UnpatchAll(key.Id);
        engine.UnpatchAll(engine.Id);
        observers.UnpatchAll(observers.Id);
        Guards(false);
        Observe(observers, typeof(AudioManager), "FindOrLoadAudioClip");
        Observe(observers, typeof(FloorMesh), "UpdateMesh");
        Observe(observers, typeof(LevelEvent), "Decode");
        FastJsonAndDecodeModule.EnterDecode(out var previous);
        try
        {
            Require(Field<object>(typeof(FastJsonAndDecodeModule), "scope") == null &&
                !(bool)AccessTools.Method(typeof(AudioAndHitsoundOptModule), "CanPreload").Invoke(null, null) &&
                !(bool)AccessTools.Method(typeof(EditorSnapshotAndBatchModule), "CanPrewarm").Invoke(null, null),
                "Foreign loader, mesh cache or enum observer");
        }
        finally { FastJsonAndDecodeModule.LeaveDecode(previous); }
        observers.UnpatchAll(observers.Id);
        Guards(false);
        Toggle(true);
        Check23Owners(false);
        Off(ctx.Registry);
        Console.WriteLine("A1 text / A2 loader+scheduler / A5 geometry / B2 decode / B4 listener / B6 tags / B7 GC vetoes + owner removal PASS");
    }

    static void RoundTrip(bool veto = false)
    {
        const string metadata = "[{\"name\":\"Flash\",\"executionTime\":\"OnBar\",\"properties\":[]}," +
            "{\"name\":\"KeyLimiter\",\"executionTime\":\"OnBar\",\"properties\":[]}]";
        GCS.levelEventsInfo = ADOStartup.DecodeLevelEventInfoList((List<object>)Json.Deserialize(metadata));
        GCS.settingsInfo = new();
        GCS.levelEventTypeString = GCS.levelEventsInfo.Values.ToDictionary(v => v.type, v => v.name);
        foreach (string name in new[] { "SongSettings", "LevelSettings", "TrackSettings", "BackgroundSettings",
            "CameraSettings", "MiscSettings", "EventSettings", "DecorationSettings" })
        {
            var type = (LevelEventType)Enum.Parse(typeof(LevelEventType), name);
            GCS.levelEventTypeString[type] = name;
            GCS.settingsInfo[name] = new LevelEventInfo { name = name, type = type, propertiesInfo = new() };
        }
        var mods = (ADOFAI.PropertyInfo)FormatterServices.GetUninitializedObject(typeof(ADOFAI.PropertyInfo));
        mods.name = "requiredMods";
        mods.type = PropertyType.Array;
        mods.encode = true;
        GCS.settingsInfo["LevelSettings"].propertiesInfo.Add(mods.name, mods);
        var style = (ADOFAI.PropertyInfo)FormatterServices.GetUninitializedObject(typeof(ADOFAI.PropertyInfo));
        style.name = "trackStyle";
        style.type = PropertyType.Enum;
        style.enumType = typeof(TrackStyle);
        style.encode = true;
        GCS.settingsInfo["TrackSettings"].propertiesInfo.Add(style.name, style);
        GCS.levelEventsInfo["Flash"].propertiesInfo.Add(style.name, style);
        GCS.levelEventsInfo["KeyLimiter"].propertiesInfo.Add(style.name, style);
        const string chart = "{\"settings\":{\"version\":19,\"requiredMods\":[\"KeyLimiter\"]},\"angleData\":[0,90]," +
            "\"actions\":[{\"eventType\":\"Flash\",\"floor\":1},{\"eventType\":\"KeyLimiter\",\"floor\":2}]}";
        var data = new LevelData();
        var root = (Dictionary<string,object>)FastJsonParser.Parse(chart);
        ((Dictionary<string,object>)root["settings"])["trackStyle"] = "Basic";
        foreach (Dictionary<string,object> item in (List<object>)root["actions"]) item["trackStyle"] = "Basic";
        long hits = PotatoStats.EnumHits;
        data.Decode(root, out var result);
        Require(PotatoStats.EnumHits == hits + (veto ? 0 : 1) &&
            !ReferenceEquals(data.levelEvents[0]["trackStyle"], data.levelEvents[1]["trackStyle"]), "Foreign metadata cached");
        Require(result == LoadResult.Successful && data.levelEvents.Count == 2 &&
            data.levelEvents[0].eventType == LevelEventType.Flash && data.levelEvents[1].eventType == CustomType &&
            GCS.levelEventsInfo[GCS.levelEventTypeString[CustomType]] == data.levelEvents[1].info, "Chart/editor lookup");
        var encoded = data.EncodeToDictionary();
        var actions = (List<Dictionary<string,object>>)encoded["actions"];
        var settings = (Dictionary<string,object>)encoded["settings"];
        Require((string)actions[0]["eventType"] == "Flash" && (string)actions[1]["eventType"] == "KeyLimiter" &&
            (string)((object[])settings["requiredMods"])[0] == "KeyLimiter", "Chart encode");
        try { data.Decode(new(), out _); throw new Exception("Malformed decode unexpectedly succeeded"); }
        catch (KeyNotFoundException) { }
        Require(Field<object>(typeof(FastJsonAndDecodeModule), "scope") == null, "Decode scope leaked");
        Console.WriteLine("Flash / KeyLimiter 35793570 chart, requiredMods, editor metadata and throwing decode PASS");
    }
}
