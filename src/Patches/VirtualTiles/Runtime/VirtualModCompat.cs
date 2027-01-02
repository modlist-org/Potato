using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace Potato;

internal static class VirtualModCompat
{
    // Any foreign hook on a hit, recognised or not. The checks read it, and bursts use Unknown.
    internal static bool Observed { get; private set; }
    private static readonly HashSet<MethodInfo> inspected = new();
    internal static void Reset() => inspected.Clear();

    // A burst skips these too, but only in a virtual level.
    private static readonly MethodBase[] lights = { AccessTools.DeclaredMethod(typeof(scrFloor), "LightUp"),
        AccessTools.DeclaredMethod(typeof(scrFloor), "SetToRandomColor") };
    // An unrecognised hook on a skipped call. Physical bursts still light every tile, so they ignore the light hooks.
    internal static bool UnknownHit { get; private set; }
    internal static bool Unknown { get; private set; }
    // Hidden proxy renderers must stay current for a mod that reads or changes them.
    internal static bool NeedsRenderers { get; private set; }

    internal static void RefreshHooks()
    {
        QuartzHooks.Begin();
        UnknownHit = false;
        foreach (var method in PhysicalBurst.skipped) UnknownHit |= !QuartzHooks.Known(method);
        Unknown = UnknownHit;
        foreach (var method in lights) Unknown |= !QuartzHooks.Known(method);
        NeedsRenderers = Unknown || QuartzHooks.GlowHidden;
    }

    internal static void RefreshOwners()
    {
        RefreshHooks();
        Observed = false;
        if (Main.Settings.VirtualTileMode == VirtualTileMode.Off) return;
        foreach (var method in Harmony.GetAllPatchedMethods())
        {
            if (method.Name is not ("MoveToNextFloor" or "SwitchChosen" or "OttoHoldHit" or "Hit"
                or "LightUp" or "SetToRandomColor" or "AddHit" or "CalculatePercentAcc")) continue;
            if (RenderGuard.Exclusive(method)) continue;
            Observed = true;
            break;
        }
        if (!LevelLifecycle.MainThread || !VirtualTileModule.installed) return;
        foreach (var target in new[] { LevelLifecycle.Prepare, AccessTools.DeclaredMethod(typeof(scrController), "Start_Rewind"),
            AccessTools.DeclaredMethod(typeof(scrController), "WaitForStartCo") })
        {
            var info = Harmony.GetPatchInfo(target);
            if (info == null) continue;
            foreach (var hook in info.Prefixes.Concat(info.Postfixes))
                if (hook.owner != PatchRegistry.HarmonyId) AdaptLoops(hook.PatchMethod, 3);
        }
    }

    // Follow only local calls from floor setup hooks. Rewrite foreach, never Count or indexed access.
    private static void AdaptLoops(MethodInfo method, int depth)
    {
        if (!inspected.Add(method)) return;
        try
        {
            if (method.ContainsGenericParameters || method.GetMethodBody() == null) return;
            var code = PatchProcessor.GetOriginalInstructions(method);
            if (method.GetParameters().Any(p => p.ParameterType == typeof(List<scrFloor>)) &&
                code.Any(c => c.Calls(VirtualTileModule.enumerator)))
                Main.Context.Registry.AdaptFloorLoop(method);
            if (depth == 0) return;
            foreach (var c in code)
                if (c.operand is MethodInfo call && call.IsStatic && call.ReturnType == typeof(void) &&
                    call.Module == method.Module) AdaptLoops(call, depth - 1);
        }
        catch (Exception ex) { Main.Warn($"Floor iteration adapter skipped: {ex.Message}"); }
    }
}

public sealed partial class PatchRegistry
{
    internal void AdaptFloorLoop(MethodInfo method)
    {
        harmony.Patch(method, transpiler: new HarmonyMethod(typeof(VirtualTileModule), nameof(VirtualTileModule.ResidentLoops)));
        if (PatchCount != 0) PatchCount++;
    }
}


// The Quartz hooks a burst can skip or replay. Audited in 3.0.8-alpha-11 to alpha-14.
internal static class QuartzHooks
{
    [Flags]
    private enum Hook
    {
        None = 0, KeyLimiter = 1, Bpm = 2, UiHider = 4, Combo = 8, Judgement = 16, PlayCount = 32, DeathLimit = 64,
        Restriction = 128, Calibration = 256, Addons = 512, Otto = 1024, LightPrefix = 2048, LightPostfix = 4096, Color = 8192
    }

    // Autoplay turns RDC.auto on around each native hit, so the key limiter returns the margin unchanged. The UI hider
    // and Otto hooks set the same state on every call, so the last hit covers them. Play count and calibration only
    // act on failed hits, which a burst never contains.
    private static readonly (string Target, string Kind, string Type, uint Hash, Hook Id)[] hooks =
    {
        ("scrPlanet.SwitchChosen", "Transpiler", "Features.KeyLimiter.ChartKeyLimiter+SwitchChosenPatch", 0x82886991, Hook.KeyLimiter),
        ("scrPlanet.MoveToNextFloor", "Postfix", "Game.Stats.Bpm+MoveToNextFloorPatch", 0x23E1E044, Hook.Bpm),
        ("scrPlanet.MoveToNextFloor", "Postfix", "Features.UiHider.UiHider+HideHitErrorMeterPatches+MoveToNextFloorPatch", 0xF2DA8A5D, Hook.UiHider),
        ("scrMarginTracker.AddHit", "Postfix", "Features.Combo.Combo+AddHitPatch", 0xE9437FEF, Hook.Combo),
        ("scrMarginTracker.AddHit", "Postfix", "Features.Judgement.Judgement+AddHitPatch", 0x9D2E3CB6, Hook.Judgement),
        // Alpha-11 counts midspins too.
        ("scrMarginTracker.AddHit", "Postfix", "Features.Judgement.Judgement+AddHitPatch", 0x79CDC0CF, Hook.Judgement),
        ("scrMarginTracker.AddHit", "Postfix", "Features.PlayCount.PlayCount+AddHitPatch", 0x6FBFAD45, Hook.PlayCount),
        ("scrMarginTracker.AddHit", "Postfix", "Features.DeathLimit.DeathLimit+AddHitPatch", 0xC208A75B, Hook.DeathLimit),
        ("scrMarginTracker.AddHit", "Postfix", "Features.Restriction.Restriction+AddHitPatch", 0xE58393DB, Hook.Restriction),
        ("scrMarginTracker.AddHit", "Postfix", "Features.Calibration.CalibrationTiming+AddHitPatch", 0x2324AFF9, Hook.Calibration),
        ("scrMarginTracker.AddHit", "Postfix", "Addons.AddonEvents+AddHitPatch", 0xCC1F0BC7, Hook.Addons),
        ("scnEditor.OttoBlink", "Postfix", "Features.OttoIcon.OttoIcon+OttoBlinkPatch", 0xEE538093, Hook.Otto),
        ("scrFloor.LightUp", "Prefix", "Features.VisualTweaks.VisualTweaks+FloorLightUpPatch", 0x0FDF6BF8, Hook.LightPrefix),
        ("scrFloor.LightUp", "Postfix", "Features.VisualTweaks.VisualTweaks+FloorLightUpPatch", 0x98896996, Hook.LightPostfix),
        ("scrFloor.SetToRandomColor", "Prefix", "Features.VisualTweaks.VisualTweaks+FloorSetToRandomColorPatch", 0x8905FED0, Hook.Color)
    };

    // The hooks are thin. These hold the behaviour that the comments above rely on.
    private static readonly (string Type, string Method, uint Hash)[] bodies =
    {
        ("Core.MainCore", "get_IsModEnabled", 0xB339CFEA),
        ("Compat.Game.HitKinds", ".cctor", 0x5A91F31E),
        ("Compat.Game.HitKinds", "Classify", 0x04FA02FD),
        ("Compat.Game.HitKinds", "Of", 0xD1331C6D),
        ("Compat.Game.HitKinds", "IsMidspin", 0x4BFDBD8F),
        ("Features.KeyLimiter.ChartKeyLimiter+SwitchChosenPatch", "Validate", 0x2B972788),
        ("Features.UiHider.UiHider+HideHitErrorMeterPatches", "HideErrorMeter", 0x854D2B9E),
        ("Features.OttoIcon.OttoIcon", "Apply", 0xF5697FC7),
        ("Features.Combo.ComboRule", "EvaluateHit", 0xAAB0E7F1),
        ("Features.Combo.Combo", "Reset", 0x9A4FBA75),
        ("Features.DeathLimit.DeathLimit", "AfterAddHit", 0x2D026117),
        ("Features.DeathLimit.DeathLimit", "TriggerFail", 0xC0F17E0B),
        ("Features.Restriction.Restriction", "AfterAddHit", 0xEB8BCF1D),
        ("Features.Restriction.Restriction", "ShouldFailFor", 0x77C82EDA),
        ("Features.Restriction.Restriction", "TriggerFail", 0xA86D56E3),
        ("Features.VisualTweaks.VisualTweaks", "get_ShouldDisableTileHitGlow", 0x3D20B810)
    };

    private static readonly Dictionary<MethodInfo, uint> hashes = new();
    private static readonly HashSet<MethodInfo> reported = new();
    private static Assembly source;
    private static bool audited;
    private static Hook installed;

    private static Func<bool> enabled, hideGlow;
    private static Action moved;
    private static Queue<float> tileTimes;
    private static Action<HitMargin> combo, judgement;
    private static AccessTools.FieldRef<int> comboCount, misses, overloads;
    private static int[] tally, before;
    private static AccessTools.FieldRef<bool> deathFailed, restrictionFailed;
    private static Func<object> deathSettings, restrictionSettings;
    private static AccessTools.FieldRef<object, bool> deathOn, deathsOn, missesOn, overloadsOn, restrictionOn;
    private static AccessTools.FieldRef<object, int> maxDeaths, maxMisses, maxOverloads;
    private static Func<HitMargin, bool> restricts;
    private static AccessTools.FieldRef<Action<HitMargin>[]> addons;

    internal static bool Watching => installed != 0;
    internal static bool GlowHidden => (installed & (Hook.LightPrefix | Hook.LightPostfix | Hook.Color)) != 0 && enabled() && hideGlow();

    internal static void Begin() => installed = 0;

    // True when every foreign hook can be skipped or replayed during a burst.
    internal static bool Known(MethodBase target)
    {
        var info = target == null ? null : Harmony.GetPatchInfo(target);
        if (info == null) return target != null;
        // No short circuit: recognised hooks must register even after an unknown one.
        bool known = Known(target, "Prefix", info.Prefixes);
        known &= Known(target, "Postfix", info.Postfixes);
        known &= Known(target, "Transpiler", info.Transpilers);
        return known & Known(target, "Finalizer", info.Finalizers);
    }

    private static bool Known(MethodBase target, string kind, IEnumerable<Patch> patches)
    {
        bool known = true;
        var seen = Hook.None;
        foreach (var patch in patches)
        {
            if (patch.owner == PatchRegistry.HarmonyId) continue;
            if (RendererHook(target, kind, patch.PatchMethod)) continue;
            var id = Identify(target, kind, patch.PatchMethod);
            // The same hook installed twice runs twice per hit. A replay would count it once.
            if (id == 0 || (seen & id) != 0)
            {
                known = false;
                if (reported.Add(patch.PatchMethod))
                    Main.Warn($"Hits stay native. Unrecognised {kind} on {target.DeclaringType.Name}.{target.Name}: {patch.PatchMethod.DeclaringType}.{patch.PatchMethod.Name} ({patch.owner})");
            }
            seen |= id;
        }
        installed |= seen;
        return known;
    }

    private static bool RendererHook(MethodBase target, string kind, MethodInfo hook)
    {
        if (hook?.DeclaringType == null || hook.Name != kind || hook.Module.Assembly.GetName().Name != "ADOFAIRenderer.Core") return false;
        // The prefix only gates visible labels. The final native hit still goes through it.
        if (target.DeclaringType == typeof(scrHitTextManager) && target.Name == "ShowHitText" && kind == "Prefix")
            return hook.DeclaringType.FullName == "ADOFAIRenderer.Patch.Game.scrHitTextManagerPatch" && Hash(hook) == 0xCEABF53A;

        // Both burst paths stop before FreeRoam. Verify the callback too: the postfix only forwards to it.
        if (target.DeclaringType != typeof(scrPlanet) || target.Name != "MoveToNextFloor" || kind != "Postfix" ||
            hook.DeclaringType.FullName != "ADOFAIRenderer.Patch.Game.FreeroamMacroPatch+PlanetMoveToNextFloorPatch" ||
            Hash(hook) != 0x6092B47B) return false;
        var player = hook.Module.GetType("ADOFAIRenderer.Core.Freeroam.FreeroamMacroPlayer");
        var moved = player?.GetMethod("OnPlanetMovedToFloor", BindingFlags.Public | BindingFlags.Static,
            null, new[] { typeof(scrPlanet), typeof(scrFloor) }, null);
        return moved != null && Hash(moved) == 0x9C7D6E46;
    }

    private static Hook Identify(MethodBase target, string kind, MethodInfo hook)
    {
        if (hook?.DeclaringType == null || hook.Name != kind) return 0;
        string type = hook.DeclaringType.FullName, name = target.DeclaringType.Name + "." + target.Name;
        foreach (var known in hooks)
        {
            if (known.Kind != kind || known.Target != name || type != "Quartz." + known.Type) continue;
            if (Hash(hook) == known.Hash && Audit(hook.Module.Assembly)) return known.Id;
        }
        return 0;
    }

    private static uint Hash(MethodInfo method)
    {
        if (hashes.TryGetValue(method, out uint hash)) return hash;
        try { hash = LoadingIL.BodyHash(method); }
        catch (Exception ex) { Main.Warn($"Hook {method.DeclaringType}.{method.Name} is unreadable: {ex.Message}"); }
        return hashes[method] = hash;
    }

    private static bool Audit(Assembly assembly)
    {
        if (assembly == source) return audited;
        // Two loaded Quartz builds cannot share one set of bindings.
        if (source != null) return false;
        source = assembly;
        try
        {
            foreach (var (type, name, hash) in bodies)
            {
                var owner = Type(type);
                MethodBase method = name == ".cctor" ? owner.TypeInitializer : AccessTools.DeclaredMethod(owner, name);
                uint actual = LoadingIL.BodyHash(method);
                if (actual == hash) continue;
                Main.Warn($"Quartz {type}.{name} changed (0x{actual:X8}). Its hits stay native.");
                return false;
            }
            Bind();
            audited = true;
        }
        catch (Exception ex) { Main.Warn($"Quartz hooks are unreadable, so its hits stay native: {ex.GetBaseException().Message}"); }
        return audited;
    }

    private static Type Type(string name) => source.GetType("Quartz." + name, true);

    private static void Bind()
    {
        static T Call<T>(string type, string method) where T : Delegate =>
            (T)Delegate.CreateDelegate(typeof(T), AccessTools.DeclaredMethod(Type(type), method));
        static FieldInfo Field(string type, string name) => AccessTools.DeclaredField(Type(type), name) ?? throw new MissingFieldException(type, name);
        static AccessTools.FieldRef<T> Static<T>(string type, string name) => AccessTools.StaticFieldRefAccess<T>(Field(type, name));
        static AccessTools.FieldRef<object, T> Setting<T>(string type, string name) => AccessTools.FieldRefAccess<object, T>(Field(type, name));

        enabled = Call<Func<bool>>("Core.MainCore", "get_IsModEnabled");
        hideGlow = Call<Func<bool>>("Features.VisualTweaks.VisualTweaks", "get_ShouldDisableTileHitGlow");
        moved = Call<Action>("Game.Stats.Bpm+MoveToNextFloorPatch", "Postfix");
        tileTimes = (Queue<float>)Field("Game.Stats.Bpm", "autoTileTimes").GetValue(null);
        combo = Call<Action<HitMargin>>("Features.Combo.Combo+AddHitPatch", "Postfix");
        comboCount = Static<int>("Features.Combo.Combo", "Count");
        judgement = Call<Action<HitMargin>>("Features.Judgement.Judgement+AddHitPatch", "Postfix");
        const string judge = "Features.Judgement.Judgement";
        if (source.GetType("Quartz.Features.Judgement.JudgementTally") is { } counter)
        {
            if (LoadingIL.BodyHash(AccessTools.DeclaredMethod(counter, "Record")) != 0x73CA13F8)
                throw new InvalidOperationException("JudgementTally.Record changed");
            tally = (int[])AccessTools.DeclaredField(counter, "counts").GetValue(Field(judge, "tally").GetValue(null));
        }
        else tally = (int[])Field(judge, "counts").GetValue(null);
        before = new int[tally.Length];

        const string death = "Features.DeathLimit.DeathLimit", limits = death + "Settings";
        misses = Static<int>(death, "missCount");
        overloads = Static<int>(death, "overloadCount");
        deathFailed = Static<bool>(death, "failTriggered");
        deathSettings = Call<Func<object>>(death, "get_Conf");
        deathOn = Setting<bool>(limits, "DeathLimitEnabled");
        deathsOn = Setting<bool>(limits, "MaxDeathsOn");
        missesOn = Setting<bool>(limits, "MaxMissesOn");
        overloadsOn = Setting<bool>(limits, "MaxOverloadsOn");
        maxDeaths = Setting<int>(limits, "MaxDeaths");
        maxMisses = Setting<int>(limits, "MaxMisses");
        maxOverloads = Setting<int>(limits, "MaxOverloads");

        const string restriction = "Features.Restriction.Restriction";
        restrictionFailed = Static<bool>(restriction, "failTriggered");
        restrictionSettings = Call<Func<object>>(restriction, "get_Conf");
        restrictionOn = Setting<bool>(restriction + "Settings", "JRestrictEnabled");
        restricts = Call<Func<HitMargin, bool>>(restriction, "ShouldFailFor");
        addons = Static<Action<HitMargin>[]>("Addons.AddonEvents", "hitHandlers");
    }

    // True when a skipped hit could end the run or reach addon code. That hit must be native.
    // Perfect hits add no misses and never lower the accuracy, so one check covers the whole burst.
    internal static bool Stops(bool automatic)
    {
        if (installed == 0 || !enabled()) return false;
        if ((installed & Hook.Addons) != 0 && addons().Length != 0) return true;
        // Both limits ignore automatic tiles and midspins.
        if (automatic) return false;
        if ((installed & Hook.DeathLimit) != 0 && !deathFailed())
        {
            // Quartz loads its settings on the first native hit.
            if (deathSettings() is not { } s) return true;
            int missed = misses(), overloaded = overloads();
            if (deathOn(s) && (deathsOn(s) && missed + overloaded > maxDeaths(s) || missesOn(s) && missed > maxMisses(s) ||
                overloadsOn(s) && overloaded > maxOverloads(s))) return true;
        }
        if ((installed & Hook.Restriction) == 0 || restrictionFailed()) return false;
        // shortcut: ignores section limits, so a restriction that perfect hits break keeps the whole chart native.
        return restrictionSettings() is not { } r || restrictionOn(r) && restricts(HitMargin.XPerfect);
    }

    // Repeats the AddHit hooks for a run of equal margins. The first call goes to Quartz and shows what the rest would add.
    internal static void Replay(HitMargin margin, int count)
    {
        if (count == 0 || (installed & (Hook.Combo | Hook.Judgement)) == 0 || !enabled()) return;
        if ((installed & Hook.Combo) != 0)
        {
            int old = comboCount();
            combo(margin);
            if (comboCount() == old + 1) comboCount() += count - 1;
        }
        if ((installed & Hook.Judgement) == 0) return;
        Array.Copy(tally, before, tally.Length);
        judgement(margin);
        for (int i = 0; i < tally.Length; i++) tally[i] += (tally[i] - before[i]) * (count - 1);
    }

    // The auto KPS counter holds one timestamp for each tile of the last second.
    internal static void ReplayMoves(int count)
    {
        if (count == 0 || (installed & Hook.Bpm) == 0 || !enabled()) return;
        moved();
        float time = UnityEngine.Time.time;
        for (int i = 1; i < count; i++) tileTimes.Enqueue(time);
    }
}
