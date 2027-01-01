using System;
using System.Collections.Generic;
using HarmonyLib;

namespace Potato;

public sealed partial class PatchRegistry
{
    public const string HarmonyId = "com.potato.adofai";
    private readonly Harmony harmony = new(HarmonyId);
    private readonly List<IPotatoModule> modules = new();
    private readonly List<IPotatoModule> applied = new();
    private readonly Dictionary<IPotatoModule, string> failures = new();

    public IReadOnlyList<IPotatoModule> Modules => modules;
    public IReadOnlyList<IPotatoModule> Applied => applied;
    public IReadOnlyDictionary<IPotatoModule, string> Failures => failures;
    public int PatchCount { get; private set; }

    public void Register(IPotatoModule module) => modules.Add(module);

    internal void RegisterAllModules()
    {
        RegisterLoadingAndScrub();
        RegisterGameplayAndVfx();
        RegisterRenderingAndDecos();
        RegisterAudioAndGc();
        Register(new VirtualTileModule());
    }

    partial void RegisterLoadingAndScrub();
    partial void RegisterGameplayAndVfx();
    partial void RegisterRenderingAndDecos();
    partial void RegisterAudioAndGc();

    internal void ApplyEnabled(PotatoContext ctx)
    {
        failures.Clear();
        // A module may throw after installing only some of its patches. Rebuild our
        // owner without that module so no partial patches survive, even on shared targets.
        while (true)
        {
            LevelLifecycle.Apply(harmony);
            bool retry = false;
            foreach (var module in modules)
            {
                if (failures.ContainsKey(module)) continue;
                try
                {
                    if (!module.IsEnabled(ctx.Settings)) continue;
                    module.Apply(harmony, ctx);
                    applied.Add(module);
                }
                catch (Exception ex)
                {
                    failures[module] = ex.GetBaseException().Message;
                    ctx.Entry?.Logger?.Error($"{module.Id}: {ex}");
                    UnpatchAll();
                    retry = true;
                    break;
                }
            }
            if (!retry) break;
        }

        LevelLifecycle.RefreshOwners();
        foreach (var method in harmony.GetPatchedMethods())
        {
            var info = Harmony.GetPatchInfo(method);
            CountOwned(info.Prefixes);
            CountOwned(info.Postfixes);
            CountOwned(info.Transpilers);
            CountOwned(info.Finalizers);
        }
    }

    private void CountOwned(IEnumerable<Patch> patches)
    {
        foreach (var patch in patches)
            if (patch.owner == HarmonyId) PatchCount++;
    }

    public void ResetAllCaches()
    {
        foreach (var module in modules)
        {
            try { module.OnResetCaches(); }
            catch (Exception ex) { Main.Warn($"{module.Id} reset: {ex}"); }
        }
    }

    public void UnpatchAll()
    {
        if (VirtualTileRuntime.Active || VirtualEditor.Busy) throw new InvalidOperationException("Leave the virtual level before unpatching.");
        try
        {
            FilterRenderOptModule.Shutdown();
            harmony.UnpatchAll(HarmonyId);
            VirtualModCompat.Reset();
            VirtualTileModule.installed = false;
            applied.Clear();
            PatchCount = 0;
        }
        finally
        {
            EditorSnapshotAndBatchModule.Unsubscribe();
            LevelLifecycle.ResetLevel();
        }
    }
}
