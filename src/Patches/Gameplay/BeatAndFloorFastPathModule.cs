using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;
using static Potato.GameplayIL;

namespace Potato;

// Watching only the destination bucket misses dummies moved in from another floor.
internal sealed class DummyParentWatch : MonoBehaviour
{
    internal Action Invalidate;
    private void OnTransformParentChanged() => Invalidate?.Invoke();
    private void OnDisable() => Invalidate?.Invoke();
}

public sealed class BeatAndFloorFastPathModule : IPotatoModule
{
    public string Id => nameof(BeatAndFloorFastPathModule);
    public string DisplayName => "Beat and floor updates";
    public string Category => "Gameplay & VFX";
    public bool IsEnabled(PotatoSettings settings) => settings.BeatAndFloorFastPath;

    private static readonly AccessTools.FieldRef<List<scrFloor>, int> Version =
        ListFields<scrFloor>.Version;
    private static readonly AccessTools.FieldRef<scrFloor, scrVfx> Vfx =
        AccessTools.FieldRefAccess<scrFloor, scrVfx>("vfx");
    private static readonly AccessTools.FieldRef<scrPlanet, scrPlanet> Moving =
        AccessTools.FieldRefAccess<scrPlanet, scrPlanet>("movingToNext");
    private static readonly List<scrFloor> lit = new();
    private static List<scrFloor> source;
    private static int version;
    private static scrVfx effects;
    private static bool exclusive;
    private static readonly List<DummyParentWatch> watches = new();
    private static readonly List<PlanetRenderer> noDummies = new();
    private static Dictionary<Transform, List<PlanetRenderer>> parents;
    private static List<PlanetRenderer> dummies;
    private static scrController controller;
    private static bool drawReady;
    private static int dummyVersion, generation;
    internal static void CheckOwners()
    {
        exclusive = RenderGuard.Exclusive(Method<scrConductor>("PropagateOnBeat")) &&
            RenderGuard.Exclusive(Method<ADOBase>("OnBeat")) && RenderGuard.Exclusive(Method<scrFloor>("OnBeat")) &&
            QuartzHooks.Known(Method<scrFloor>("LightUp")) && RenderGuard.Exclusive(Method<scrFloor>("Reset")) &&
            QuartzHooks.Known(Method<scrFloor>("SetToRandomColor"));
        if (!exclusive) Dirty();
        if (parents != null && !ParentageSafe()) ReleaseDummies();
    }
    private static ConditionalWeakTable<Material, Style> styles = new();

    public void OnResetCaches()
    {
        Dirty();
        ReleaseDummies();
        styles = new();
        PhysicalBurst.Reset();
    }

    public void Apply(Harmony harmony, PotatoContext ctx)
    {
        static HarmonyMethod Patch(string name) => new(typeof(BeatAndFloorFastPathModule), name);
        var seed = Patch(nameof(Seed));
        seed.priority = Priority.Last;
        harmony.Patch(Method<scrLevelMaker>("MakeLevel"), prefix: Patch(nameof(Dirty)), postfix: seed);
        harmony.Patch(Method<scrFloor>("Reset"), prefix: Patch(nameof(ResetFloor)));
        harmony.Patch(Method<scrFloor>("LightUp"), prefix: Patch(nameof(Lighting)), transpiler: Patch(nameof(Glow)));
        harmony.Patch(Method<scrConductor>("PropagateOnBeat"), transpiler: Patch(nameof(Beat)));
        harmony.Patch(Method<scrVfxPlus>("Update"), transpiler: Patch(nameof(VisualSettings)));
        harmony.Patch(Method<scrFloor>("SetTrackStyle", typeof(TrackStyle), typeof(bool), typeof(Color?)),
            transpiler: Patch(nameof(TrackStyleBody)));
        harmony.Patch(Method<scrFloor>("UpdateMultitapTexture"), prefix: Patch(nameof(Multitap)));
        harmony.Patch(Method<FloorRenderer>("SetMaterial", typeof(Material)), prefix: Patch(nameof(ChangeMaterial)));
        harmony.Patch(Method<FloorSpriteRenderer>("set_color", typeof(Color)), prefix: Patch(nameof(SpriteColor)));
        harmony.Patch(Method<scrPlanet>("MoveToNextFloor", typeof(scrFloor), typeof(float)), transpiler: Patch(nameof(Landing)));
        var draw = Method<scrLevelMaker>("DrawMultiPlanet", typeof(bool));
        drawReady = false;
        if (LoadingIL.Verified(draw, PatchProcessor.GetOriginalInstructions(draw), 0x8CD81E39))
        {
            harmony.Patch(draw, prefix: Patch(nameof(BeginDraw)), postfix: Patch(nameof(EndDraw)));
            harmony.Patch(Method<scrPlayer>("Revive", typeof(int), typeof(scrPlayer)), prefix: Patch(nameof(ReleaseDummies)));
        }
        PhysicalBurst.Apply(harmony);
    }

    private static IEnumerable<CodeInstruction> VisualSettings(IEnumerable<CodeInstruction> instructions)
    {
        var read = AccessTools.PropertyGetter(typeof(Persistence), nameof(Persistence.forceVisualSettings));
        foreach (var op in instructions)
        {
            if (op.Calls(read))
            {
                yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(op);
                op.operand = AccessTools.Method(typeof(BeatAndFloorFastPathModule), nameof(ForceSettings));
            }
            yield return op;
        }
    }

    // With no native effects, quality flags are unused. Leave video playback and hooks intact.
    private static bool ForceSettings(scrVfxPlus vfx) => vfx.effects.Count != 0 && Persistence.forceVisualSettings;

    public static Dictionary<TKey, List<T>> IndexParents<T, TKey>(List<T> items, Func<T, TKey> parent)
    {
        var result = new Dictionary<TKey, List<T>>();
        foreach (var item in items)
        {
            var key = parent(item);
            if (!result.TryGetValue(key, out var group)) result.Add(key, group = new());
            group.Add(item);
        }
        return result;
    }

    private static void InvalidateDummies()
    {
        parents = null;
        controller = null;
        dummies = null;
    }

    private static void ReleaseDummies()
    {
        InvalidateDummies();
        foreach (var watch in watches)
        {
            watch.Invalidate = null;
            if (watch) UnityEngine.Object.Destroy(watch);
        }
        watches.Clear();
    }

    private static bool ParentageSafe()
    {
        // Landing observers still receive postfixes.
        var landing = Harmony.GetPatchInfo(Method<scrPlanet>("MoveToNextFloor", typeof(scrFloor), typeof(float)));
        if (landing == null) return false;
        foreach (var patch in landing.Prefixes)
            if (patch.owner != PatchRegistry.HarmonyId) return false;
        foreach (var patch in landing.Transpilers)
            if (patch.owner != PatchRegistry.HarmonyId) return false;
        return RenderGuard.Exclusive(Method<scrLevelMaker>("DrawMultiPlanet", typeof(bool))) &&
            RenderGuard.Exclusive(Method<PlanetarySystem>("SetNumPlanets", typeof(int), typeof(scrPlanet), typeof(int))) &&
            RenderGuard.Exclusive(Method<PlanetRenderer>("Destroy", typeof(bool)));
    }

    private static void BeginDraw()
    {
        drawReady = false;
        ReleaseDummies();
    }

    // Retry resets decorations and floors after drawing. Only this flag survives those resets.
    private static void EndDraw(bool __runOriginal) =>
        drawReady = __runOriginal && !VirtualTileRuntime.Active && LevelLifecycle.MainThread && !RDC.hideTaroGimmicks && !ADOBase.isLevelEditor;

    private static void IndexDummies(scrController owner, List<PlanetRenderer> list)
    {
        if (list.Count < 16 || ListFields<PlanetRenderer>.Version == null ||
            RDC.hideTaroGimmicks || ADOBase.isLevelEditor || !ParentageSafe()) return;
        int version = ListFields<PlanetRenderer>.Version(list);
        foreach (var dummy in list)
            if (!dummy || !dummy.transform.parent || !dummy.gameObject.activeInHierarchy) return;
        try
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (version != ListFields<PlanetRenderer>.Version(list)) return;
                var watch = list[i].gameObject.AddComponent<DummyParentWatch>();
                if (!watch) return;
                watches.Add(watch);
                if (!watch.isActiveAndEnabled) return;
                watch.hideFlags = HideFlags.HideInInspector;
                watch.Invalidate = InvalidateDummies;
            }
            if (version != ListFields<PlanetRenderer>.Version(list)) return;
            parents = IndexParents(list, static dummy => dummy.transform.parent);
            controller = owner;
            dummies = list;
            dummyVersion = version;
            generation = LevelLifecycle.FloorGeneration;
        }
        catch (UnityException) { InvalidateDummies(); }
        finally
        {
            if (parents == null) ReleaseDummies();
        }
    }

    private static List<PlanetRenderer> LandingDummies(List<PlanetRenderer> list, Predicate<PlanetRenderer> match, scrFloor floor)
    {
        if (!drawReady || !LevelLifecycle.MainThread || !floor) return list.FindAll(match);
        var owner = scrController.instance;
        if (!owner || !ReferenceEquals(owner.dummyPlanets, list)) goto fallback;
        if (parents == null || generation != LevelLifecycle.FloorGeneration ||
            !ReferenceEquals(controller, owner) || list != dummies || watches.Count != list.Count ||
            dummyVersion != ListFields<PlanetRenderer>.Version(list))
        {
            ReleaseDummies();
            IndexDummies(owner, list);
            if (parents == null) return list.FindAll(match);
        }
        if (!parents.TryGetValue(floor.transform, out var group)) return noDummies;
        // Buckets are immutable snapshots. Invalidation never clears one during a Destroy callback.
        foreach (var dummy in group)
            if (!dummy || !match(dummy)) goto fallback;
        return group;
    fallback:
        ReleaseDummies();
        return list.FindAll(match);
    }

    private static void Dirty()
    {
        source = null;
        effects = null;
        lit.Clear();
    }

    private static void Seed(List<scrFloor> __result)
    {
        Dirty();
        if (VirtualTileRuntime.Owns(__result)) return;
        if (Version == null || !exclusive || __result == null || __result.Count == 0 || !__result[0]) return;
        var vfx = Vfx(__result[0]);
        if (!vfx) return;
        if (lit.Capacity < __result.Count) lit.Capacity = __result.Count;
        for (int i = 0; i < __result.Count; ++i)
        {
            var f = __result[i];
            if (!f || f.GetType() != typeof(scrFloor) || f.seqID != i || !ReferenceEquals(Vfx(f), vfx))
            {
                Dirty();
                return;
            }
            if (f.hasLit) lit.Add(f);
        }
        effects = vfx;
        version = Version(__result);
        source = __result;
    }

    private static bool Lighting(scrFloor __instance)
    {
        if (exclusive && VirtualTileRuntime.Running && !QuartzHooks.GlowHidden && !GCS.typingMode &&
            VirtualTileRuntime.Pool.Owns(__instance) && __instance.targetDecorations.Count == 0 &&
            !VirtualTileRuntime.Pool.NeedsVisuals(__instance))
        {
            // The virtual pass reads hasLit. Keep RNG consumption, overrides and native attachments.
            var vfx = Vfx(__instance);
            if (vfx.tileFlashStyle != TileFlashStyle.Rando && vfx.overrideStyle != TileOverrideStyle.RandomChoice &&
                !vfx.overrideGlowSprites && !vfx.overrideTileSprites)
            {
                __instance.hasLit = true;
                return false;
            }
        }
        IndexLight(__instance);
        return true;
    }

    private static void IndexLight(scrFloor __instance)
    {
        int index = __instance.seqID;
        if (source == null || (uint)index >= (uint)source.Count || !ReferenceEquals(source[index], __instance)) return;
        if (lit.Count == 0 || lit[lit.Count - 1].seqID < index)
        {
            lit.Add(__instance);
            return;
        }
        int lo = 0, hi = lit.Count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (lit[mid].seqID < index) lo = mid + 1;
            else hi = mid;
        }
        if (lo == lit.Count || !ReferenceEquals(lit[lo], __instance)) lit.Insert(lo, __instance);
    }

    private static IEnumerable<CodeInstruction> Glow(IEnumerable<CodeInstruction> instructions)
    {
        var active = Method<GameObject>("SetActive", typeof(bool));
        foreach (var c in instructions)
        {
            if (c.Calls(active))
            {
                yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(c);
                c.opcode = OpCodes.Call;
                c.operand = Method<BeatAndFloorFastPathModule>(nameof(ActivateGlow), typeof(GameObject), typeof(bool), typeof(scrFloor));
            }
            yield return c;
        }
    }

    private static void ActivateGlow(GameObject glow, bool active, scrFloor floor)
    {
        if (VirtualTileRuntime.Active && !VirtualModCompat.NeedsRenderers && VirtualTileRuntime.Pool.Owns(floor)) return;
        if (glow.activeSelf != active) glow.SetActive(active);
    }

    private static List<scrFloor> Candidates(List<scrFloor> floors)
    {
        if (VirtualTileRuntime.Owns(floors)) return VirtualTileModule.BeatList(floors);
        if (!exclusive) return floors;
        if (source == null || !ReferenceEquals(source, floors) || version != Version(floors))
        {
            // A decoration reset can also clear the index during play.
            Seed(floors);
            return floors;
        }
        return !effects || effects.overrideTileSprites || lit.Count == floors.Count ? floors : lit;
    }

    private static IEnumerable<CodeInstruction> Beat(IEnumerable<CodeInstruction> instructions)
    {
        var c = new List<CodeInstruction>(instructions);
        int i = c.FindIndex(op => op.LoadsField(AccessTools.Field(typeof(scrLevelMaker), "listFloors")));
        var beat = Method<ADOBase>("OnBeat");
        int dispatch = c.FindIndex(op => op.Calls(beat));
        if (i < 1 || i + 3 >= c.Count || !c[i+1].IsStloc() ||
            !c[i+3].Calls(AccessTools.PropertyGetter(typeof(List<scrFloor>), "Count")) ||
            c[i].blocks.Count != 0 || c[i+1].labels.Count != 0 || dispatch < 1 || dispatch >= i ||
            c.FindAll(op => op.Calls(beat)).Count != 2 || c.FindLastIndex(op => op.Calls(beat)) <= i ||
            !c[dispatch-1].Calls(AccessTools.PropertyGetter(typeof(List<ADOBase>), "Item")) ||
            c[dispatch].labels.Count != 0 || c[dispatch].blocks.Count != 0)
        {
            Main.Warn("PropagateOnBeat: unexpected listener loops, using stock");
            return c;
        }
        if (Main.Settings.SkipIdleBeatListeners) c[dispatch] = Call<BeatAndFloorFastPathModule>(nameof(Notify));
        c.Insert(i + 1, Call<BeatAndFloorFastPathModule>(nameof(Candidates)));
        return c;
    }

    private static void Notify(ADOBase listener)
    {
        // Stock has just performed Unity's null/liveness check on this list entry.
        if (exclusive && listener is scrFloor f && f.GetType() == typeof(scrFloor) &&
            (f.dontChangeMySprite || (!f.hasLit && Vfx(f) is { } vfx && vfx && !vfx.overrideTileSprites)))
        {
            PotatoStats.IdleListeners++;
            return;
        }
        listener.OnBeat();
    }

    private static void ResetFloor(scrFloor __instance)
    {
        if (parents != null) ReleaseDummies();
        Dirty();
        if (__instance.floorRenderer && __instance.floorRenderer.material)
            styles.Remove(__instance.floorRenderer.material);
    }

    private static bool Multitap(scrFloor __instance)
    {
        if (__instance.initialTrackStyle != TrackStyle.Neon) return false;
        var material = __instance.floorRenderer.material;
        var gc = ADOBase.gc;
        var texture = __instance.tapsNeeded - __instance.tapsSoFar == 2 ? gc.tex_floorEdgeNeon2 : gc.tex_floorEdgeNeon;
        if (material.GetTexture(ShaderPropertyIds.MainTex) == texture) return false;
        styles.Remove(material);
        return true;
    }

    private static bool ChangeMaterial(FloorRenderer __instance, Material __0)
    {
        if (__0 && ReferenceEquals(__instance.material, __0) && __instance.renderer.sharedMaterial == __0) return false;
        if (__instance.material) styles.Remove(__instance.material);
        if (__0) styles.Remove(__0);
        return true;
    }

    private sealed class Style
    {
        internal FloorRenderer owner;
        internal bool valid;
        internal Texture main, tile, perlin;
        internal float scale, ratio, tune;
        internal Color shadow;
        internal int sprite;
    }

    private static Style OwnedStyle(Material material, scrFloor floor)
    {
        var r = floor.floorRenderer;
        if (!material || VirtualTileRuntime.Active && VirtualTileRuntime.Pool.Owns(floor)) return null;
        if (!r.renderer || !ReferenceEquals(r.renderer.sharedMaterial, material))
        {
            styles.Remove(material);
            return null;
        }
        var state = styles.GetOrCreateValue(material);
        if (ReferenceEquals(state.owner, null)) state.owner = r;
        if (ReferenceEquals(state.owner, r)) return state;
        state.valid = false;
        return null;
    }

    private static void TextureWrite(Material m, int id, Texture value, Style s)
    {
        if (s == null) { m.SetTexture(id, value); return; }
        ref Texture old = ref (id == ShaderPropertyIds.MainTex ? ref s.main :
            ref id == ShaderPropertyIds.TileTex ? ref s.tile : ref s.perlin);
        if (!s.valid || !ReferenceEquals(old, value)) m.SetTexture(id, value);
        old = value;
    }

    private static void FloatWrite(Material m, int id, float value, Style s)
    {
        if (s == null) { m.SetFloat(id, value); return; }
        ref float old = ref (id == ShaderPropertyIds.TileScale ? ref s.scale :
            ref id == ShaderPropertyIds.TextureRatio ? ref s.ratio : ref s.tune);
        if (!s.valid || !HoldRendererDirtyCacheModule.SameBits(old, value)) m.SetFloat(id, value);
        old = value;
    }

    private static void ColorWrite(Material m, int id, Color value, Style s)
    {
        if (s == null || !s.valid || !HoldRendererDirtyCacheModule.Same(s.shadow, value)) m.SetColor(id, value);
        if (s != null) s.shadow = value;
    }

    private static void SpriteWrite(Material m, int id, int value, Style s)
    {
        if (s == null || !s.valid || s.sprite != value) m.SetInt(id, value);
        if (s == null) return;
        s.sprite = value;
        s.valid = true;
    }

    private static IEnumerable<CodeInstruction> TrackStyleBody(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var c = new List<CodeInstruction>(instructions);
        PropertyIds(c, 8);
        var state = generator.DeclareLocal(typeof(Style));
        int material = c.FindIndex(op => op.LoadsField(AccessTools.Field(typeof(FloorRenderer), "material")));
        Require(material > 0, "style material");
        c.InsertRange(material + 1, new CodeInstruction[] { new(OpCodes.Dup), new(OpCodes.Ldarg_0),
            Call<BeatAndFloorFastPathModule>(nameof(OwnedStyle)), new(OpCodes.Stloc, state) });
        for (int i = material + 5; i < c.Count; ++i)
        {
            if (c[i].operand is not MethodInfo m || m.DeclaringType != typeof(Material)) continue;
            string name = m.Name switch
            {
                "SetTexture" => nameof(TextureWrite), "SetFloat" => nameof(FloatWrite),
                "SetColor" => nameof(ColorWrite), "SetInt" => nameof(SpriteWrite),
                _ => throw new InvalidOperationException(m.Name)
            };
            Replace(c, i, i + 1, new(OpCodes.Ldloc, state), Call<BeatAndFloorFastPathModule>(name));
            ++i;
        }
        return c;
    }

    private static bool SpriteColor(FloorSpriteRenderer __instance, Color __0)
    {
        __instance.spriteRenderer.color = __0;
        return false;
    }

    private static IEnumerable<CodeInstruction> Landing(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var c = new List<CodeInstruction>(instructions);
        bool verified = LoadingIL.Verified(original, c, 0x9BB05B71);
        if (verified)
        {
            Replace(c, 1181, 1191, c[1186], Call<BeatAndFloorFastPathModule>(nameof(TailVelocity)));
            Replace(c, 555, 556, new(OpCodes.Ldarg_1), Call<BeatAndFloorFastPathModule>(nameof(LandingDummies)));
        }
        int start = c.FindIndex(i => i.operand is MethodInfo m && m.Name == "GetComponents" && m.ReturnType == typeof(ffxPlusBase[]));
        int end = c.FindIndex(i => i.Calls(Method<scrPlanet>("HandlePause", typeof(scrFloor), typeof(scrPlanet), typeof(double), typeof(double)))) - 7;
        Require(start > 0 && end > start && c[end].IsLdarg(0) && c.GetRange(start, end-start)
            .FindAll(i => i.Calls(Method<scrPlanet>("DoFFX", typeof(ffxPlusBase)))).Count == 2, "floor effects");
        Replace(c, start, end, new(OpCodes.Ldarg_0), Call<BeatAndFloorFastPathModule>(nameof(Dispatch)));
        if (verified) DeferCapture(c);
        int light = c.FindIndex(i => i.Calls(Method<scrFloor>("LightUp")));
        if (light > 0 && light + 2 < c.Count && c[light - 1].IsLdarg(1) && c[light + 1].IsLdarg(1) &&
            c[light + 2].Calls(Method<scrFloor>("SetToRandomColor")))
            Replace(c, light + 2, light + 3, Call<BeatAndFloorFastPathModule>(nameof(RepeatColor)));
        return c;
    }

    private static void TailVelocity(ParticleSystem.VelocityOverLifetimeModule velocity, float value)
    {
        var radial = velocity.radial;
        if (HoldRendererDirtyCacheModule.SameBits(radial.constant, value)) return;
        radial.constant = value;
        velocity.radial = radial;
    }

    // The verified build captures `floor` at method entry even on a plain two-planet landing.
    // Read the argument directly; only tween and planet-count branches need the closure.
    private static void DeferCapture(List<CodeInstruction> code)
    {
        var setup = code.GetRange(0, 8);
        var floor = (FieldInfo)setup[7].operand;
        for (int i = code.Count - 1; i > 8; i--)
            if (code[i].LoadsField(floor))
            {
                Require(code[i - 1].opcode == OpCodes.Ldloc_0, "captured floor");
                Replace(code, i - 1, i + 1, new CodeInstruction(OpCodes.Ldarg_1));
            }
        for (int i = code.Count - 2; i >= 8; i--)
        {
            if (code[i].opcode != OpCodes.Ldloc_0) continue;
            // First delegate of each pair, or the cached FindAll predicate.
            if (code[i + 1].opcode != OpCodes.Ldfld &&
                !(code[i + 1].opcode == OpCodes.Ldftn && code[i + 1].operand is MethodInfo { ReturnType: var t } &&
                  t == typeof(float))) continue;
            var copy = setup.ConvertAll(op => op.Clone());
            copy[0].MoveLabelsFrom(code[i]);
            code.InsertRange(i, copy);
        }
        code.RemoveRange(0, setup.Count);
    }

    internal static void RepeatColor(scrFloor floor)
    {
        // LightUp already wrote the same colors unless an observer, decoration or RNG intervened.
        if (exclusive && !QuartzHooks.GlowHidden && GCS.hitMarginLimit != HitMarginLimit.PerfectsOnly && floor.targetDecorations.Count == 0)
        {
            var vfx = Vfx(floor);
            if (vfx.tileFlashStyle != TileFlashStyle.Rando && vfx.overrideStyle != TileOverrideStyle.RandomChoice &&
                !vfx.overrideGlowSprites && !vfx.overrideTileSprites) return;
        }
        floor.SetToRandomColor();
    }

    private static void Dispatch(scrFloor floor, scrPlanet planet)
    {
        if (!floor.TryGetComponent<ffxPlusBase>(out _)) return;
        using var lease = ScratchList<ffxPlusBase>.Rent();
        var list = lease.Value;
        floor.GetComponents(list);
        bool all = ADOBase.isFreeroamScene || ADOBase.isCLS;
        for (int i = 0; i < list.Count; ++i)
        {
            var item = list[i];
            if (all || (item.runOnHit && !item.triggered)) Moving(planet).DoFFX(item);
        }
    }
}
