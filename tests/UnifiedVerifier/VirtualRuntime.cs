using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using ADOFAI;
using HarmonyLib;
using Potato;
using UnityEngine;

static partial class Program
{
    static bool SkipNative() => false;
    static bool Yes(ref bool __result) { __result = true; return false; }
    static bool arcEnabled;
    static bool ArcEnabled(ref bool __result) { __result = arcEnabled; return false; }
    static object arcSettings;
    static bool ArcSettings(ref object __result) { __result = arcSettings; return false; }

    static int visits;
    static void ForeignPrepare(List<scrFloor> __0) => Visit(__0);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static void Visit(List<scrFloor> floors)
    {
        visits = 0;
        foreach (var floor in floors) visits += floor.seqID;
    }

    static bool MockMaker(ref scrLevelMaker __result)
    {
        __result = (scrLevelMaker)FormatterServices.GetUninitializedObject(typeof(scrLevelMaker));
        return false;
    }

    static void ProxyLeases()
    {
        // Seed a resident directly: no GameObject constructor or prefab cloning under standalone Mono.
        T Shell<T>() => (T)FormatterServices.GetUninitializedObject(typeof(T));
        var pool = Shell<VirtualFloorProxyPool>();
        void Init(string name, object value) => AccessTools.Field(typeof(VirtualFloorProxyPool), name).SetValue(pool, value);
        var leases = new Dictionary<int, int>();
        var floor = Shell<scrFloor>();
        floor.seqID = 1;
        floor.floorRenderer = Shell<FloorMeshRenderer>();
        floor.floorRenderer.renderer = Shell<MeshRenderer>();
        floor.floorRenderer.material = Shell<Material>();
        floor.lastTaps = new() { 1.5 };
        floor.tapsNeeded = 3;
        floor.tapsSoFar = 2;
        floor.hasLit = floor.isTweening = floor.isFading = floor.isChangingGlowMult = true;
        floor.holdCompletion = .5f;
        Init("Slots", new List<scrFloor> { null, floor, null });
        Init("Residents", new List<scrFloor> { floor });
        Init("pending", new List<scrFloor>());
        Init("wanted", new HashSet<int>());
        Init("anchors", new HashSet<int>());
        Init("leases", leases);
        Init("spare", new Stack<scrFloor>());
        var h = new Harmony("tests.proxy");
        var runtime = typeof(VirtualTileRuntime);
        using var store = VirtualFixture.Tiny(0, 0);
        try
        {
            // The compilation cache checks scene ownership even during retiming.
            h.Patch(AccessTools.PropertyGetter(typeof(scrLevelMaker), "instance"),
                prefix: new HarmonyMethod(typeof(Program), nameof(MockMaker)));
            h.Patch(AccessTools.PropertySetter(typeof(Renderer), "sortingLayerName"), prefix: new HarmonyMethod(typeof(Program), nameof(SkipNative)));
            h.Patch(AccessTools.Method(typeof(Material), "SetFloat", new[] { typeof(string), typeof(float) }),
                prefix: new HarmonyMethod(typeof(Program), nameof(SkipNative)));
            AccessTools.Property(runtime, "Pool").SetValue(null, pool);
            AccessTools.Property(runtime, "Store").SetValue(null, store);
            AccessTools.Field(runtime, "history").SetValue(null, new byte[3]);
            ForeignPrepare(pool.Slots);
            Require(visits == 1 && pool.Slots.Count == 3, "Sparse foreach changed slot indexing");
            ForeignPrepare(new List<scrFloor> { floor, floor });
            Require(visits == 2, "Stock foreach changed");
            store.Add(VirtualFixture.Event(2, LevelEventType.Flash, new()), 0);
            VirtualFixture.Build(store);
            double Flash() => store.Commands.Single(e => e.Type == LevelEventType.Flash).StartTime;
            double before = Flash();
            floor.speed = 2;
            Require(store.ImportTiming(pool.Residents, 1, .5) && Math.Abs(before - Flash() - .25) < 1e-6 &&
                !store.ImportTiming(pool.Residents, 1, .5), "Sparse Flash retime");
            floor.speed = 1;
            Require(store.ImportTiming(pool.Residents, 1, .5) && Flash() == before, "Sparse Flash restore");
            Console.WriteLine("#13 generic sparse foreach, nonresident Flash retime and restore PASS");
            Require(ReferenceEquals(pool.Pin(1), floor) && ReferenceEquals(pool.Pin(1), floor) && leases[1] == 2,
                "Duplicate proxy lease");
            var stale = Shell<scrFloor>();
            stale.seqID = 1;
            pool.Release(stale);
            pool.Release(floor);
            pool.Window(Array.Empty<int>(), 0);
            Require(leases[1] == 1 && pool.Owns(floor) && !pool.Owns(stale), "Stale lease or premature eviction");
            VirtualTileRuntime.Capture(floor);
            VirtualTileRuntime.ResetAttempt();
            Require(!floor.hasLit && floor.tapsSoFar == 0 && floor.holdCompletion == 0 &&
                !floor.isTweening && !floor.isFading && !floor.isChangingGlowMult && floor.lastTaps.Count == 0 &&
                leases[1] == 1, "Proxy attempt state");
            pool.Release(floor);
            pool.Release(floor);
            Require(leases.Count == 0 && ReferenceEquals(pool.Anchor(1), floor), "Proxy release");
            pool.Window(Array.Empty<int>(), 0);
            Require(pool.Owns(floor), "Anchor evicted");
            pool.Clear();
            Require(!pool.Owns(floor) && pool.Residents.Count == 0 && leases.Count == 0, "Proxy clear");
            Console.WriteLine("Proxy leases, anchors, retry reset and clear PASS");
        }
        finally
        {
            AccessTools.Property(runtime, "Store").SetValue(null, null);
            AccessTools.Property(runtime, "Pool").SetValue(null, null);
            AccessTools.Field(runtime, "history").SetValue(null, null);
            h.UnpatchAll(h.Id);
        }
    }

    static bool Allow() => true;
    static IEnumerable<CodeInstruction> Identity(IEnumerable<CodeInstruction> instructions) => instructions;

    static void ForeignHooks(Harmony h)
    {
        HarmonyMethod Hook(string name) => new(typeof(Program), name);
        h.Patch(LevelLifecycle.Prepare, postfix: Hook(nameof(ForeignPrepare)));
        foreach (var target in new[] {
            AccessTools.DeclaredMethod(typeof(scnEditor), "OpenLevelCo"),
            AccessTools.DeclaredMethod(typeof(scnEditor), "SelectFloor"),
            AccessTools.DeclaredMethod(typeof(scnEditor), "OnSelectedFloorChange"),
            AccessTools.DeclaredMethod(typeof(scnEditor), "AddEventAtSelected"),
            AccessTools.DeclaredMethod(typeof(ADOFAI.Editor.Actions.CreateHeptagonEditorAction), "Execute"),
            AccessTools.DeclaredMethod(typeof(InspectorPanel), "ShowPanel"),
            AccessTools.DeclaredMethod(typeof(scnEditor), "SaveBackup"),
            AccessTools.DeclaredMethod(typeof(scnEditor), "Play"),
            AccessTools.DeclaredMethod(typeof(scnGame), "LoadLevel"),
            AccessTools.DeclaredMethod(typeof(scnGame), "LoadAndPlayLevel"),
            AccessTools.DeclaredMethod(typeof(scrController), "Hit") ?? AccessTools.DeclaredMethod(typeof(scrPlayer), "Hit") })
        {
            h.Patch(target, prefix: Hook(nameof(Observer)), postfix: Hook(nameof(Observer)), transpiler: Hook(nameof(Identity)));
            h.Patch(target, prefix: Hook(nameof(Allow)));
        }
    }

    static class EditorOpen
    {
        static string picked, loaded;
        static int reads, preloads, redirects, loads, clears, virtualCount, serialized, observations;
        static void Clear() => clears++;
        static bool Pick(ref string __result) { __result = picked; return false; }
        static bool Read(string __0)
        {
            if (!__0.EndsWith(".adofai", StringComparison.OrdinalIgnoreCase)) return true;
            reads++;
            return false;
        }
        static bool Preload() { preloads++; return false; }
        static bool Redirect() { redirects++; return false; }
        static void Load(string __0) { loads++; loaded = __0; }
        static void Serialize() => serialized++;
        static void Observe() => observations++;
        static int wrappers;
        static bool testPriority;
        public static void Early(ref IEnumerator __result)
        {
            if (testPriority) __result = OpenLevelCoProbe(__result);
        }
        static IEnumerator OpenLevelCoProbe(IEnumerator original)
        {
            File.ReadAllText(picked);
            while (original.MoveNext()) yield return original.Current;
        }
        static IEnumerator Wrap(IEnumerator inner)
        {
            wrappers++;
            while (inner.MoveNext()) yield return inner.Current;
        }
        static void Replace(ref IEnumerator __result) => __result = null;
        static bool Boundary() => throw new InvalidOperationException("Reached nested LoadLevel");
        static void StopStock() => throw new InvalidOperationException("Native stock load boundary");
        // Standalone Mono has no GameObject scene. The player suite runs the full install and rendering path.
        static bool OpenDocument(string __1, ref IEnumerator __result)
        {
            loaded = __1;
            __result = new EditorLoader().Open(__1, default, d =>
            {
                using (d) { VirtualFixture.Project(d); virtualCount = d.Count; }
            }, (_, reason, floors) => throw new Exception(reason));
            return false;
        }

        public static void Check(Type preloader, MethodInfo open)
        {
            bool off = preloader == null;
            using var objects = new UnityObjects();
            var editor = objects.Live<scnEditor>();
            var offsets = AccessTools.Field(typeof(scnEditor), "floorConnectorGOs");
            var connector = objects.Live<GameObject>();
            scnEditor.LevelState State() => (scnEditor.LevelState)FormatterServices.GetUninitializedObject(typeof(scnEditor.LevelState));
            var before = State();
            var after = State();
            var controller = AccessTools.Field(typeof(scrController), "_instance");
            var audio = AccessTools.Field(typeof(AudioManager), "_instance");
            var previous = (scnGame.instance, controller.GetValue(null), audio.GetValue(null));
            var chart = Path.Combine(Path.GetTempPath(), "test %27 " + Guid.NewGuid() + ".adofai");
            var h = new Harmony("tests.editor-open");
            HarmonyMethod Hook(string name) => new(typeof(EditorOpen), name);
            void Skip(Type type, string name, params Type[] args) => h.Patch(
                AccessTools.DeclaredMethod(type, name, args.Length == 0 ? null : args),
                prefix: new HarmonyMethod(typeof(Program), nameof(SkipNative)));
            void Run(string path, int count, bool dialog = false, string input = null)
            {
                wrappers = reads = preloads = redirects = loads = clears = virtualCount = serialized = observations = 0;
                loaded = null;
                picked = input ?? (dialog ? "file:" + Uri.EscapeUriString(path) : path);
                var undo = editor.undoStates = new() { before };
                var redo = editor.redoStates = new() { after };
                var connectors = new List<GameObject> { connector };
                offsets.SetValue(editor, connectors);
                editor.customLevel.levelPath = "original.adofai";
                var co = (IEnumerator)open.Invoke(editor, new object[] { dialog ? null : picked });
                VirtualFixture.Run(co);
                bool keep = count != 0;
                Require(wrappers == (keep ? 0 : 1), $"Foreign wrapper runs: {wrappers} for {count}");
                Require(keep
                    ? clears == 0 && ReferenceEquals(offsets.GetValue(editor), connectors) &&
                        ReferenceEquals(connectors.Single(), connector) && ReferenceEquals(editor.undoStates, undo) &&
                        ReferenceEquals(editor.redoStates, redo) && ReferenceEquals(undo.Single(), before) &&
                        ReferenceEquals(redo.Single(), after)
                    : clears == 1 && connectors.Count == 0 && undo.Count == 0 && redo.Count == 0,
                    $"OpenLevelCo {picked} dialog={dialog}: clears={clears}, offsets={connectors.Count}, undo={undo.Count}, redo={redo.Count}");
                Require(reads == (testPriority && !keep ? 1 : 0) && serialized == 0 && redirects == 0 && observations == 1 && (keep
                    ? preloads == 0 && loads == 0 && virtualCount == Math.Max(0, count) &&
                        (count < 0 || loaded == path) && editor.customLevel.levelPath == "original.adofai"
                    : preloads == (off ? 0 : 1) && loads == 1 && loaded == path),
                    $"OpenLevelCo {picked} dialog={dialog}: reads={reads}, preloads={preloads}, loads={loads}, redirects={redirects}, " +
                    $"observed={observations}, virtual={virtualCount}/{count}, loaded={loaded}, reason={VirtualTileRuntime.Reason}");
            }
            try
            {
                VirtualFixture.Metadata(h);
                editor.customLevel = scnGame.instance = objects.Live<scnGame>();
                controller.SetValue(null, objects.Live<scrController>());
                audio.SetValue(null, objects.Live<AudioManager>());
                if (!off)
                {
                    h.Patch(AccessTools.PropertyGetter(preloader, "Active"), prefix: new HarmonyMethod(typeof(Program), nameof(Yes)));
                    h.Patch(AccessTools.DeclaredMethod(preloader, "ShouldPreload"), prefix: Hook(nameof(Preload)));
                    var load = AccessTools.DeclaredMethod(typeof(scnGame), "LoadLevel");
                    h.Patch(load, prefix: Hook(nameof(Boundary)));
                    File.WriteAllText(chart, "{\"angleData\":[0],\"settings\":{\"version\":19}}");
                    foreach (var mode in new[] { VirtualTileMode.Off, VirtualTileMode.On })
                    {
                        Potato.Main.Settings.VirtualTileMode = mode;
                        preloads = 0;
                        try { scnGame.instance.LoadAndPlayLevel(chart); throw new Exception("Missed nested LoadLevel"); }
                        catch (InvalidOperationException ex) when (ex.Message == "Reached nested LoadLevel") { }
                        Require(preloads == (mode == VirtualTileMode.Off ? 1 : 0) && !LevelLifecycle.Loading(scnGame.instance),
                            "Standalone load preloader or lifecycle: " + mode);
                    }
                    h.Unpatch(load, AccessTools.DeclaredMethod(typeof(EditorOpen), nameof(Boundary)));
                }
                h.Patch(AccessTools.PropertyGetter(typeof(ADOBase), "isLevelEditor"),
                    prefix: new HarmonyMethod(typeof(Program), nameof(Yes)) { priority = Priority.First });
                h.Patch(AccessTools.DeclaredMethod(typeof(scrController), "LoadCustomLevel"), prefix: Hook(nameof(Redirect)));
                h.Patch(AccessTools.DeclaredMethod(typeof(scnGame), "LoadLevel"), prefix: Hook(nameof(Load)));
                h.Patch(AccessTools.DeclaredMethod(typeof(ADOBase), "FlushUnusedMemory"), prefix: Hook(nameof(StopStock)));
                h.Patch(AccessTools.DeclaredMethod(typeof(EditorSession), "Open"), prefix: Hook(nameof(OpenDocument)));
                h.Patch(open, prefix: Hook(nameof(Observe)), postfix: Hook(nameof(Wrap)));
                foreach (string name in new[] { "Encode", "Copy", "EncodeToDictionary" })
                    h.Patch(AccessTools.DeclaredMethod(typeof(LevelData), name), prefix: Hook(nameof(Serialize)));
                foreach (var type in new[] { typeof(File), typeof(RDFile) })
                    foreach (var read in type.GetMethods().Where(m => m.Name == "ReadAllText"))
                        h.Patch(read, prefix: Hook(nameof(Read)));
                h.Patch(AccessTools.DeclaredMethod(AccessTools.TypeByName("UnityFileDialog.FileBrowser") ??
                    Assembly.Load("UnityFileDialog").GetType("UnityFileDialog.FileBrowser"), "PickFile"), prefix: Hook(nameof(Pick)));
                Skip(typeof(AudioManager), "StopLoadingMP3File");
                Skip(typeof(UnityEngine.Object), "Destroy", typeof(UnityEngine.Object));
                h.Patch(AccessTools.DeclaredMethod(typeof(scnEditor), "ClearAllFloorOffsets"), prefix: Hook(nameof(Clear)));
                Skip(typeof(scnEditor), "CloseAllPanels");
                Skip(typeof(scnEditor), "ShowNotificationPopup", typeof(string), typeof(scnEditor.NotificationAction[]), typeof(string));
                Skip(typeof(scnEditor), "ShowImageLoadResult");
                Skip(typeof(Debug), "Log", typeof(object));
                foreach (string name in new[] { "GetLastUsedFolder", "UpdateLastUsedFolder", "UpdateLastOpenedLevel" })
                    Skip(typeof(Persistence), name);
                if (!off)
                {
                    Potato.Main.Settings.VirtualTileMode = VirtualTileMode.On;
                    testPriority = true;
                    foreach (int count in new[] { 4, 10000 })
                    {
                        File.WriteAllText(chart, "{\"angleData\":[" + string.Join(",", Enumerable.Repeat("0", count - 1)) +
                            "],\"settings\":{\"version\":19,\"bpm\":120},\"actions\":[],\"decorations\":[]}");
                        Run(chart, count);
                    }
                    testPriority = false;
                    Console.WriteLine("4.1 Priority.First wrapper: small and 10k virtual 0 reads PASS");
                }
                foreach (int n in new[] { 1, 9999, 10000, 10001, 49999, 50000 })
                foreach (bool padded in new[] { false, true })
                {
                    File.WriteAllText(chart, "{\"angleData\":[" + string.Join(",", Enumerable.Repeat("0", n - 1)) +
                        "],\"settings\":{\"version\":19,\"bpm\":120},\"actions\":[{\"eventType\":\"Bookmark\",\"floor\":0}]," +
                        "\"decorations\":[{\"floor\":0,\"eventType\":\"AddText\",\"depth\":0,\"decText\":\"test\"}" +
                        (padded ? new string(' ', 16 << 20) : "") + "]}");
                    Run(chart, off ? 0 : n);
                    if (!off && n == 9999 && !padded)
                        Run(chart, n, dialog: true, input: new Uri(chart).AbsoluteUri);
                }
                if (off)
                {
                    Console.WriteLine("Off: 12 OpenLevelCo boundaries with virtual hooks uninstalled PASS");
                    return;
                }
                string uri = "file://" + chart.Replace("%", "%25").Replace(" ", "%20");
                Run(chart, 50000, true, uri);
                Run(chart, 50000, false, uri);
                Run(chart, 50000, true, uri.Replace("file://", "file:"));
                Run(chart, -1, true, "");
                bool seedbean = !VirtualFixture.Without("SeedbeanChart", "Seedbean dialog");
                if (seedbean)
                {
                    var seed = VirtualFixture.SeedbeanPath;
                    Run(seed, 6770913, dialog: true, input: new Uri(seed).AbsoluteUri.Replace("'", "%27"));
                }
                h.Patch(open, postfix: Hook(nameof(Replace)));
                Run(chart, 50000);
                Console.WriteLine("3.1.1 foreign prefixes, postfixes, transpilers, iterator replacement and standalone load PASS");
                File.WriteAllText(chart, "{\"angleData\":[1e-]}");
                Run(chart, -1);
                Console.WriteLine($"#13 OpenLevelCo + Quartz: 12 boundaries, {(seedbean ? "Seedbean dialog, " : "")}file:/, file:///, cancel, fault, observer + iterator PASS");
            }
            finally
            {
                h.UnpatchAll(h.Id);
                Potato.Main.Settings.VirtualTileMode = off ? VirtualTileMode.Off : VirtualTileMode.On;
                scnGame.instance = previous.Item1;
                controller.SetValue(null, previous.Item2);
                audio.SetValue(null, previous.Item3);
                File.Delete(chart);
            }
        }
    }

    static void InstalledHooks(Harmony h)
    {
        var mods = Path.Combine(Environment.GetEnvironmentVariable("GameDir"), "Mods");
        Assembly Load(string file)
        {
            string path = Path.Combine(mods, file);
            return Assembly.LoadFrom(File.Exists(path) ? path : path + ".disabled");
        }
        var calibration = Load("CalibrationFixer/CalibrationFixer.dll");
        foreach (string type in new[] { "ConductorLagPatch", "AudioSchedulePatch" })
            h.CreateClassProcessor(calibration.GetType("CalibrationFixer." + type, true)).Patch();
        Load("Overlayer/Overlayer.dll");
        var overlay = Load("Overlayer.Module.ADOFAI/Overlayer.Module.ADOFAI.dll");
        var timing = overlay.GetType("Overlayer.Module.ADOFAI.Patch.SP_RecordTiming", true);
        h.Patch(AccessTools.DeclaredMethod(typeof(scrPlanet), "SwitchChosen"),
            prefix: new HarmonyMethod(timing, "PrefixImpl"));
        var sapphire = Load("Sapphire/Sapphire.dll");
        h.CreateClassProcessor(sapphire.GetType("Sapphire.MagicShapePlayPatch", true)).Patch();
        var stats = Load("PeekingStats_Beyond_Linux/PeekingStats_Beyond.dll");
        var renderer = Load("ADOFAI Renderer/ADOFAIRenderer.Core.dll");
        foreach (var type in new[] {
            stats.GetType("PeekingStats_Beyond.Patches.IngameSyncPatches+ScrPlanet_MoveToNextFloor_FreeroamPatch", true),
            renderer.GetType("ADOFAIRenderer.Patch.Game.FreeroamMacroPatch+PlanetMoveToNextFloorPatch", true) })
            h.Patch(AccessTools.DeclaredMethod(typeof(scrPlanet), "MoveToNextFloor"), postfix: new HarmonyMethod(type, "Postfix"));
        Console.WriteLine("Installed hooks: CalibrationFixer, Overlayer.Module.ADOFAI, Sapphire, PeekingStats, ADOFAI Renderer");
    }

    static void CheckQuartz(PotatoContext ctx, bool first)
    {
        if (!first) Toggle(true);
        var fixture = Assembly.LoadFrom(Environment.GetEnvironmentVariable("QuartzFixture"));
        Console.WriteLine($"Quartz {fixture.Location} {(first ? "before" : "after")} Potato");
        Type Feature(string name) => fixture.GetType("Quartz.Features." + name, true);
        const string key = "KeyLimiter.ChartKeyLimiter";
        const string tracks = "Optimizer.TrackSequencePatches";
        const string preloader = "Optimizer.DecorationPreloadPatches";
        var quartz = new Harmony("tests.quartz");
        var engine = new Harmony("tests.quartz-engine");
        var foreign = new Harmony("tests.unrelated");
        var registered = AccessTools.Field(Feature(key), "registered");
        MethodInfo Method(string type, string name) => AccessTools.DeclaredMethod(Feature(type), name);
        HarmonyMethod Hook(string name) => new(typeof(Program), name);
        var parse = AccessTools.DeclaredMethod(typeof(RDUtils), "ParseEnum").MakeGenericMethod(typeof(LevelEventType));
        var update = AccessTools.DeclaredMethod(typeof(scrFloor), "Update");
        var sequence = Method(tracks + "+UpdatePatch", "Transpiler");
        var open = AccessTools.DeclaredMethod(typeof(scnEditor), "OpenLevelCo");
        var hooks = new[] {
            (parse, Method(key + "+ParseLevelEventTypePatch", "Prefix")),
            (AccessTools.DeclaredMethod(typeof(scnGame), "ApplyEvent"), Method(key + "+ApplyEventPatch", "Prefix")),
            (AccessTools.DeclaredMethod(typeof(scrPlanet), "SwitchChosen"), Method(key + "+SwitchChosenPatch", "Transpiler")),
            (AccessTools.DeclaredMethod(typeof(ffxFlashPlus), "StartEffect"), Method("EffectRemover.EffectRemover+SimpleFlashPatch", "Prefix")),
            (AccessTools.DeclaredMethod(typeof(FloorMesh), "GetPositions"), Method("TileArc.AllAngleArcCornersPatch", "Transpiler")),
            (AccessTools.DeclaredMethod(typeof(FloorMesh), "SmallestAngleBetweenTwoAngles"), Method("TileArc.CornerArcRadiusPatch", "Transpiler")),
            (update, sequence),
            (AccessTools.DeclaredMethod(typeof(scnGame), "LoadAndPlayLevel", new[] { typeof(string) }), Method(preloader + "+PlayLoadPatch", "Prefix")),
            (open, Method(preloader + "+EditorOpenPatch", "Postfix")),
            (open, Method("AprilFools.QuizGate+EditorOpenPatch", "Prefix"))
        };
        try
        {
            registered.SetValue(null, true);
            // Prevent Quartz from accessing settings files and Unity scene state.
            arcSettings = Activator.CreateInstance(Feature("TileArc.TileArcSettings"));
            arcEnabled = false;
            engine.Patch(Method("TileArc.TileArc", "get_Enabled"), prefix: Hook(nameof(ArcEnabled)));
            engine.Patch(Method("TileArc.TileArc", "get_Conf"), prefix: Hook(nameof(ArcSettings)));
            engine.Patch(Method("AprilFools.QuizGate", "get_Gated"), prefix: Hook(nameof(NoEngine)));
            foreach (string scene in new[] { "isScnGame", "isInternalLevel", "isBundleLevel", "isLevelEditor" })
                engine.Patch(AccessTools.PropertyGetter(typeof(ADOBase), scene), prefix: Hook(scene == "isScnGame" ? nameof(Yes) : nameof(NoEngine)));
            foreach (var (target, hook) in hooks)
            {
                if (hook.Name == "Prefix") quartz.Patch(target, prefix: new HarmonyMethod(hook));
                else if (hook.Name == "Postfix") quartz.Patch(target, postfix: new HarmonyMethod(hook));
                else quartz.Patch(target, transpiler: new HarmonyMethod(hook));
            }
            ForeignHooks(foreign);
            foreign.Patch(open, postfix: new HarmonyMethod(typeof(EditorOpen), nameof(EditorOpen.Early)) { priority = Priority.First });
            InstalledHooks(foreign);
            if (first) Toggle(true);
            LevelLifecycle.RefreshOwners();
            int patches = ctx.Registry.PatchCount;
            LevelLifecycle.RefreshOwners();
            Require(ctx.Registry.PatchCount == patches && patches == Harmony.GetAllPatchedMethods().Sum(m =>
            {
                var p = Harmony.GetPatchInfo(m);
                return p.Prefixes.Concat(p.Postfixes).Concat(p.Transpilers).Concat(p.Finalizers)
                    .Count(x => x.owner == PatchRegistry.HarmonyId);
            }), "Patch count changed during refresh");
            Require(ctx.Registry.Failures.Count == 0 && ctx.Registry.Applied.Count == 21 &&
                ctx.Registry.Applied.SequenceEqual(ctx.Registry.Modules) && ctx.Registry.Applied.Any(m => m is VolumeTrackZeroAllocModule),
                "Quartz module rollback: " + string.Join("; ", ctx.Registry.Failures.Values));
            var volume = AccessTools.DeclaredMethod(typeof(VolumeTrackZeroAllocModule), "Volume");
            var count = AccessTools.DeclaredMethod(typeof(VolumeTrackZeroAllocModule), "Count");
            var sequenceFor = Method(tracks, "SequenceFor");
            var order = PatchProcessor.GetSortedPatchMethods(update, Harmony.GetPatchInfo(update).Transpilers.ToArray());
            var body = PatchProcessor.GetCurrentInstructions(update);
            Require(order.SequenceEqual(first ? new[] { sequence, volume } : new[] { volume, sequence }) &&
                body.Count(c => c.Calls(sequenceFor)) == 1 && body.Any(c => c.Calls(count)) == !first,
                "Volume and TrackSequence patch order or rewrite");
            Console.WriteLine("3.0.1 Volume + TrackSequence: 21/21 applied, 0 failures, 0 rollbacks PASS");
            Require(VirtualModCompat.Observed, "Missing foreign judgment callbacks");
            ProxyLeases();
            CheckEditorEvents();
            foreach (var (index, name) in new[] { (2, "Validate"), (4, "ArcGate"), (5, "ApplyCornerArcOverride") })
                Require(PatchProcessor.GetCurrentInstructions(hooks[index].Item1).Any(c =>
                    c.operand is MethodInfo m && m.Module.Assembly == fixture && m.Name == name), "Quartz IL: " + name);
            var templates = new FloorTemplateCache();
            templates.BeginPass();
            Require(templates.Get(0, 90, .4125f, .75f, 40, false, false, false).Vertices.Length == 147, "Quartz geometry");
            FloorTemplateCache.Template Corner() => templates.Get(0, 135, .4125f, .75f, 40, false, false, false);
            var vanilla = Corner();
            arcEnabled = true;
            templates.BeginPass();
            var curved = Corner();
            Require(curved.Valid && !curved.Vertices.SequenceEqual(vanilla.Vertices) &&
                ReferenceEquals(curved, Corner()), "TileArc policy change");
            Require(!Harmony.GetAllPatchedMethods().Any(m => m.Module.Assembly == fixture &&
                Harmony.GetPatchInfo(m).Owners.Contains(PatchRegistry.HarmonyId)), "Patched another mod directly");
            EditorOpen.Check(Feature("Optimizer.DecorationPreloader"), open);
            Off(ctx.Registry);
            foreach (var (target, hook) in hooks)
            {
                var info = Harmony.GetPatchInfo(target);
                Require(info.Prefixes.Concat(info.Transpilers).Concat(info.Postfixes).Any(p => p.owner == quartz.Id && p.PatchMethod == hook),
                    "Quartz lost " + hook);
            }
            Console.WriteLine($"Quartz {(first ? "before" : "after")} Potato: KeyLimiter, Flash, TileArc, editor prefix + preloader PASS");
        }
        finally
        {
            quartz.UnpatchAll(quartz.Id);
            foreign.UnpatchAll(foreign.Id);
            engine.UnpatchAll(engine.Id);
            registered.SetValue(null, false);
            VirtualModCompat.RefreshOwners();
            Require(!VirtualModCompat.Observed, "Stale foreign hit owner");
        }
    }
}
