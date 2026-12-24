using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace Potato;

public sealed class MultiPlanetSeekIndexModule : IPotatoModule
{
    public string Id => nameof(PotatoSettings.MultiPlanetSeekIndex);
    public string DisplayName => "Multi-planet seek index";
    public string Category => "Loading & Scrub";
    public bool IsEnabled(PotatoSettings settings) => settings.MultiPlanetSeekIndex;
    public void OnResetCaches() { }

    public void Apply(Harmony harmony, PotatoContext ctx)
    {
        var target = AccessTools.DeclaredMethod(typeof(scrPlanet), nameof(scrPlanet.ScrubToFloorNumber),
            new[] { typeof(int), typeof(float?), typeof(bool), typeof(bool) });
        harmony.Patch(target, transpiler: new HarmonyMethod(typeof(MultiPlanetSeekIndexModule), nameof(Seek)));
    }

    private static IEnumerable<CodeInstruction> Seek(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var code = new List<CodeInstruction>(instructions);
        if (!LoadingIL.Verified(original, code, 0xCE47CEC5)) return code;
        // Enter just after the controller null check. Reuse its exit into currfloor assignment.
        LoadingIL.Insert(code, 11, new(OpCodes.Ldarg_1),
            CodeInstruction.Call(typeof(MultiPlanetSeekIndexModule), nameof(TryCleanup)),
            new(OpCodes.Brtrue, code[10].operand));
        return code;
    }

    private static bool TryCleanup(int last)
    {
        if (VirtualTileRuntime.Active) return !VirtualTileRuntime.Running || VirtualAttachmentsBridge.Cleanup(last);
        PotatoStats.BreakInterval();
        if (last <= 0) return true;
        var controller = scrController.instance;
        var planets = controller.dummyPlanets;
        var lines = controller.multiPlanetLines;
        var floors = scrLevelMaker.instance.listFloors;
        if (last >= floors.Count || planets == null || lines == null) return false;
        if (planets.Count + lines.Count == 0) return true;
        if (Harmony.GetPatchInfo(AccessTools.Method(typeof(PlanetRenderer), nameof(PlanetRenderer.Destroy)))?.Owners.Count > 0)
            return false;

        var parents = new Dictionary<Transform, int>(last + 1);
        var byFloor = new (List<PlanetRenderer> planets, List<LineRenderer> lines)[last + 1];
        for (int i = 0; i <= last; i++)
        {
            var floor = floors[i];
            if (!floor || floor.seqID != i || !parents.TryAdd(floor.transform, i)) return false;
        }
        using var scripts = ScratchList<MonoBehaviour>.Rent();
        foreach (var planet in planets)
        {
            if (!planet) return false;
            int id = planet.attachedDummyFloor;
            if (id < 0 || id >= floors.Count || !floors[id] || planet.transform.parent != floors[id].transform)
                return false;
            if (id == 0 || id > last) continue;
            if (!planet.ring || !planet.faceHolder || !planet.samuraiSprite) return false;
            // Destroy deactivates these two subtrees. Unknown OnDisable callbacks could reparent lines.
            if (planet.ring.enabled && (HasScripts(planet.faceHolder, scripts.Value) ||
                HasScripts(planet.samuraiSprite.transform, scripts.Value))) return false;
            (byFloor[id].planets ??= new()).Add(planet);
        }
        foreach (var line in lines)
        {
            if (!line) return false;
            var parent = line.transform.parent;
            if (!parent) return false;
            if (!parents.TryGetValue(parent, out int id))
            {
                var floor = parent.GetComponent<scrFloor>();
                if (!floor || floor.seqID <= last || floor.seqID >= floors.Count || floors[floor.seqID] != floor)
                    return false;
                continue;
            }
            if (id != 0) (byFloor[id].lines ??= new()).Add(line);
        }
        for (int i = 1; i <= last; i++)
        {
            var bucket = byFloor[i];
            if (bucket.planets != null)
                foreach (var planet in bucket.planets)
                    if (planet && planet.ring.enabled) planet.Destroy();
            if (bucket.lines != null)
                foreach (var line in bucket.lines)
                    if (line) line.enabled = false;
        }
        return true;
    }

    private static bool HasScripts(Transform root, List<MonoBehaviour> scratch)
    {
        if (!root.gameObject.activeInHierarchy) return false;
        root.GetComponentsInChildren(false, scratch);
        return scratch.Count != 0;
    }
}
