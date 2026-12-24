using System;
using HarmonyLib;
using Unity.Profiling;
using static Potato.PotatoStats;

namespace Potato;

public sealed class RenderTelemetryModule : IPotatoModule
{
    public string Id => nameof(PotatoSettings.RenderTelemetry);
    public string DisplayName => "Render telemetry";
    public string Category => "Rendering & Decos";
    public bool IsEnabled(PotatoSettings s) => s.EnableTelemetry && s.RenderTelemetry;

    private static ProfilerRecorder draws, batches, passes, triangles, gpu, cpu;
    private static bool running;
    private static readonly char[] buffer = new char[1536];
    private static int used;
    private static string label;

    public void Apply(Harmony harmony, PotatoContext ctx)
    {
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scnGame), "OnDestroy", Type.EmptyTypes),
            prefix: new HarmonyMethod(typeof(RenderTelemetryModule), nameof(Stop)));
        if (ctx.Entry != null) Start();
    }

    public void OnResetCaches()
    {
        if (!RenderGuard.Active<RenderTelemetryModule>()) Stop();
    }

    private static ProfilerRecorder Record(ProfilerCategory category, string name)
    {
        try { return ProfilerRecorder.StartNew(category, name, 1); }
        catch (Exception) { return default; } // Stripped player or unsupported counter.
    }

    private static void Start()
    {
        if (running) return;
        running = true;
        draws = Record(ProfilerCategory.Render, "Draw Calls Count");
        batches = Record(ProfilerCategory.Render, "Batches Count");
        passes = Record(ProfilerCategory.Render, "SetPass Calls Count");
        triangles = Record(ProfilerCategory.Render, "Triangles Count");
        gpu = Record(ProfilerCategory.Render, "GPU Frame Time");
        cpu = Record(ProfilerCategory.Internal, "Main Thread");
    }

    private static void Stop()
    {
        if (!running) return;
        running = false;
        Release(ref draws);
        Release(ref batches);
        Release(ref passes);
        Release(ref triangles);
        Release(ref gpu);
        Release(ref cpu);
    }

    private static void Release(ref ProfilerRecorder recorder)
    {
        try { recorder.Dispose(); }
        catch (Exception ex) { Main.Warn(ex.Message); }
        recorder = default;
    }

    private static void Text(string text)
    {
        text.CopyTo(0, buffer, used, text.Length);
        used += text.Length;
    }

    private static void Number(long value)
    {
        value.TryFormat(buffer.AsSpan(used), out int length);
        used += length;
    }

    private static void Read(ProfilerRecorder recorder, bool time = false)
    {
        try
        {
            if (recorder.Valid && recorder.Count != 0)
            {
                if (time)
                {
                    (recorder.LastValue / 1e6).TryFormat(buffer.AsSpan(used), out int length, "F2");
                    used += length;
                }
                else Number(recorder.LastValue);
                return;
            }
        }
        catch (Exception) { }
        Text("?");
    }

    // Only called by the cached telemetry refresh. Sampling uses native one-element buffers.
    internal static string Snapshot()
    {
        if (!RenderGuard.Active<RenderTelemetryModule>()) return "Render telemetry unavailable";
        Start();
        used = 0;
        Text("Render: draws "); Read(draws); Text("   batches "); Read(batches);
        Text("   passes "); Read(passes); Text("   triangles "); Read(triangles);
        Text("   Main "); Read(cpu, true); Text(" ms   GPU "); Read(gpu, true); Text(" ms");
        if (Main.Settings.TraceCameraPasses)
        {
            Text("\nCamera passes: auto "); Number(CameraAutoPasses); Text("   manual "); Number(CameraManualPasses);
            Text("   matching chains "); Number(CameraMatchingChains); Text("   suppressed "); Number(CameraPassesSuppressed);
        }
        // IMGUI requires an immutable string. Materialize only a changed label, at most four times a second.
        if (!label.AsSpan().SequenceEqual(buffer.AsSpan(0, used))) label = new string(buffer, 0, used);
        return label;
    }
}
