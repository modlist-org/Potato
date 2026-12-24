using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using System.Collections;
using System.Threading;
using HarmonyLib;
using ADOFAI;
using Potato;
using E = ADOFAI.LevelEventType;

internal sealed partial class VirtualFixture : IVirtualSink
{
    internal static string SeedbeanPath => Environment.GetEnvironmentVariable("SeedbeanChart") ?? Path.Combine(
        Environment.GetEnvironmentVariable("HOME"), "Documents/Seedbean - Won't You Make a Song with Me (Final_Fix)",
        "Won't you make a chart with me_MYC.adofai");

    // Leaves checks out only when the fixture is set to none. A missing file still fails.
    internal static bool Without(string fixture, string checks)
    {
        if (Environment.GetEnvironmentVariable(fixture) != "none") return false;
        Console.WriteLine($"NOT RUN ({fixture}=none): {checks}");
        return true;
    }

    private int emitted;
    static bool Enabled(ref bool __result) { __result = true; return false; }
    static bool Localize(string __0, ref string __result) { __result = __0; return false; }
    static bool DataPath(ref string __result) { __result = Path.GetTempPath(); return false; }

    internal static void Metadata(Harmony h)
    {
        foreach (var getter in new[] { AccessTools.PropertyGetter(typeof(Persistence), "DataPath"),
                     AccessTools.PropertyGetter(typeof(UnityEngine.Application), "dataPath") })
            h.Patch(getter, prefix: new HarmonyMethod(typeof(VirtualFixture), nameof(DataPath)));
        foreach (var getter in new[] { AccessTools.PropertyGetter(typeof(LevelEventInfo), "taroDLCCheck"),
                     AccessTools.PropertyGetter(typeof(LevelEvent), "enableProEvents") })
            h.Patch(getter, prefix: new HarmonyMethod(typeof(VirtualFixture), nameof(Enabled)));
        h.Patch(AccessTools.Method(typeof(RDString), "Get"), prefix: new HarmonyMethod(typeof(VirtualFixture), nameof(Localize)));
        var properties = (Dictionary<string, object>)GDMiniJSON.Json.Deserialize(
            File.ReadAllText(Environment.GetEnvironmentVariable("LevelEditorProperties")));
        GCS.levelEventsInfo = ADOStartup.DecodeLevelEventInfoList((List<object>)properties["levelEvents"]);
        GCS.settingsInfo = ADOStartup.DecodeLevelEventInfoList((List<object>)properties["settings"]);
        GCS.levelEventTypeString = new();
        foreach (E type in Enum.GetValues(typeof(E))) GCS.levelEventTypeString[type] = type.ToString();
    }

    internal static void Run(IEnumerator job)
    {
        using var dispose = job as IDisposable;
        while (job.MoveNext())
            if (job.Current is IEnumerator child) Run(child);
            else Thread.Sleep(1);
    }

    // Cache publication runs on the thread pool after Scan returns.
    internal static string WaitForCache(string path)
    {
        using var file = File.OpenRead(path);
        var cache = ChartBinaryCache.Open(file, File.GetLastWriteTimeUtc(path), true, default);
        var bin = (string)AccessTools.Field(typeof(ChartBinaryCache), "path").GetValue(cache);
        Check(SpinWait.SpinUntil(() => File.Exists(bin), 5000), "cache publication timeout");
        Check(cache.TryRead(out var hit), "cache miss");
        hit.Dispose();
        return bin;
    }

    internal static IEditorDocument Open(string path)
    {
        IEditorDocument doc = null;
        Run(new EditorLoader().Open(path, default, d => doc = d,
            (result, message) => throw new Exception($"{result}: {message}")));
        return doc ?? throw new Exception("No document");
    }

    internal static EditorClock Clock(IEditorDocument d)
    {
        var clock = new EditorClock { CountdownSpeed = 1, CustomTileSize = 1 };
        clock.Apply(d.Facade);
        return clock;
    }

    internal static void Project(IEditorDocument d, bool play = false)
    {
        var clock = Clock(d);
        clock.GameWorld = play;
        bool complete = false;
        Run(d.Project(play, clock, default, _ => complete = true, e => throw e));
        Check(complete, "project");
    }

    internal static EditImpact Commit(IEditorDocument d, IEditorEdit edit)
    {
        using (edit)
        {
            EditImpact? impact = null;
            Run(d.Commit(edit, Clock(d), default, (change, _) => impact = change, e => throw e));
            return impact ?? throw new Exception("unpublished edit");
        }
    }
    public bool Allows(in VirtualEvent item, VirtualPhase phase) => true;
    public void Emit(in VirtualEvent item, VirtualPhase phase) => emitted++;

    private static void Check(bool value, string description)
    {
        if (!value) throw new InvalidOperationException(description);
    }

    // Expected 13a routes indexed by the installed LevelEventType values.
    internal const string Routes = "SDDPSSSSSSSSPHDDDRRBBHHDHPDHHHDTHDDTHHDDHPHDDDDDDDDDDDDHHDBPHHBHHP";
    internal static void CheckRoutes(E[] types)
    {
        Check(types.Length == 66 && types.Length == Routes.Length, "Enum count");
        foreach (var type in types)
            if ("DRSHPBT"[(int)EventRouteTable.Route(type)] != Routes[(int)type])
                throw new InvalidOperationException("Event route: " + type);
    }

    private static readonly FieldInfo Data = typeof(LevelEvent).GetField("data", BindingFlags.Instance | BindingFlags.NonPublic);

    // The actual decoder depends on GCS, DLC and Unity. Supply its typed outputs to the same compiler.
    internal static LevelEvent Event(int id, E type, Dictionary<string, object> data)
    {
        var e = (LevelEvent)FormatterServices.GetUninitializedObject(typeof(LevelEvent));
        e.floor = id;
        e.eventType = type;
        e.active = true;
        e.disabled = new Dictionary<string, bool>();
        Data.SetValue(e, data);
        return e;
    }

    internal static VirtualFloorStore Tiny(params float[] angles)
    {
        int n = (angles.Length + 64) >> 6;
        return new VirtualFloorStore(new ChartDraft { Angles = angles, TwirlBits = new ulong[n], Presence = new ulong[n] });
    }

    internal static void Build(VirtualFloorStore s, float bpm = 120)
    {
        s.Seal();
        s.BuildPath(1);
        s.Apply(bpm, 1, 1, 1, 60d / bpm);
    }

    // scrPlanet.MoveToNextFloor: preserve the game's float exit and double accumulator.
    internal static void StockHit(double old, float exit, double speed, bool cw, double beat,
        in FloorSample prior, in FloorSample floor, ref double last, out double snapped, out double target)
    {
        double Correction(FloorSample f) => 3.1415926 * (f.NumPlanets - 2.0) / f.NumPlanets * (f.CCW ? -1 : 1);
        double offset = Correction(floor);
        if (prior.MidSpin && floor.NumPlanets > 2) offset -= 2 * Correction(prior);
        const double turn = 6.2831854820251465;
        snapped = ((exit + MathF.PI) % turn + turn) % turn + offset;
        target = snapped + floor.AngleLength * (floor.CCW ? -1 : 1);
        last += ((double)exit - old) * (cw ? 1 : -1) / 3.1415927410125732 * beat / speed;
    }
}
