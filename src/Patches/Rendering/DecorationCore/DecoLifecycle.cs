using System;
using System.Collections.Generic;
using System.Linq;
using ADOFAI;
using ADOFAI.FloorFX;
using HarmonyLib;
using UnityEngine;

namespace Potato;

internal sealed partial class DecoStore
{
    private scrDecorationManager manager;
    private bool creating;
    private string replayFile;
    private static int typed;

    // These events change only objects or particles, so their tag lookups must not ask for native images.
    private static void BeginTyped(out bool __state)
    {
        typed++;
        __state = true;
    }

    private static void EndTyped(bool __state)
    {
        if (__state) typed--;
    }

    internal static void Install(Harmony h, System.Reflection.MethodInfo lookup)
    {
        HarmonyMethod Hook(string name) => new(typeof(DecoStore), name);
        var type = typeof(scrDecorationManager);
        h.Patch(AccessTools.DeclaredMethod(typeof(scnGame), "UpdateDecorationObjects"),
            prefix: Hook(nameof(Build)));
        h.Patch(AccessTools.DeclaredMethod(type, "FinishUpdateDecorations"), postfix: Hook(nameof(Finish)));
        h.Patch(AccessTools.DeclaredMethod(type, "ResetDecorations"), prefix: Hook(nameof(BeginReset)),
            postfix: Hook(nameof(Reset)), finalizer: Hook(nameof(EndReset)));
        h.Patch(AccessTools.DeclaredMethod(type, "ClearDecorations"), prefix: Hook(nameof(Clear)));
        h.Patch(AccessTools.DeclaredMethod(type, "UpdateDecorationTiling"), prefix: Hook(nameof(RequestTiling)));
        h.Patch(AccessTools.DeclaredMethod(typeof(scnGame), "OnDestroy"), prefix: Hook(nameof(Destroy)));
        h.Patch(AccessTools.DeclaredMethod(typeof(TextureManager), "Unload"), prefix: Hook(nameof(Unload)));
        h.Patch(AccessTools.DeclaredMethod(typeof(TextureManager), "GetOrAddSprite"), prefix: Hook(nameof(ReplaySprite)));
        h.Patch(AccessTools.DeclaredMethod(type, "GetDecoration", new[] { typeof(int) }), prefix: Hook(nameof(ByIndex)));
        h.Patch(AccessTools.DeclaredMethod(type, "GetDecoration", new[] { typeof(LevelEvent) }), prefix: Hook(nameof(BySource)));
        h.Patch(AccessTools.DeclaredMethod(type, "GetDecorationIndex"), prefix: Hook(nameof(IndexOf)));
        h.Patch(lookup, prefix: Hook(nameof(PublishTags)));
        var planet = new[] { typeof(scrPlanet) };
        foreach (var method in new[]
        {
            AccessTools.DeclaredMethod(typeof(ffxSetObjectPlus), "StartEffect", planet),
            AccessTools.DeclaredPropertyGetter(typeof(ffxSetObjectPlus), "eventTweens"),
            AccessTools.DeclaredMethod(typeof(ffxSetParticlePlus), "StartEffect", planet),
            AccessTools.DeclaredPropertyGetter(typeof(ffxSetParticlePlus), "eventTweens"),
            AccessTools.DeclaredMethod(typeof(ffxSetParticlePlus), "ScrubToTime"),
            AccessTools.DeclaredMethod(typeof(ffxEmitParticlePlus), "StartEffect", planet)
        }) h.Patch(method, prefix: Hook(nameof(BeginTyped)), finalizer: Hook(nameof(EndTyped)));
        h.Patch(AccessTools.DeclaredMethod(typeof(ffxSetObjectPlus), "StartEffect", planet), postfix: Hook(nameof(SetObjects)));
        h.Patch(AccessTools.DeclaredPropertyGetter(typeof(ffxSetObjectPlus), "eventTweens"), postfix: Hook(nameof(ObjectTweens)));
        h.Patch(AccessTools.DeclaredMethod(type, "LateUpdate"), postfix: Hook(nameof(LeaseStatic)));
        h.Patch(AccessTools.DeclaredMethod(type, "ShowHoverBorders"), prefix: Hook(nameof(Hover)));
        h.Patch(AccessTools.DeclaredMethod(type, "ClearDecorationBorders"), postfix: Hook(nameof(ClearBorders)));
        Main.RenderRestoreHook -= Release;
        Main.RenderRestoreHook += Release;
    }

    // The initial batch already counted this tile. A native-only rescan here
    // would lose repeats contributed by other virtual rows sharing the texture.
    private static bool RequestTiling(scrDecorationManager __instance, string __0) =>
        Current?.replayFile == null || Current.replayFile != __0 || !ReferenceEquals(Current.manager, __instance);

    // A delayed prefab must see the same asset as its original setup, even if
    // the file changed on disk during playback. Reload and reset still probe it.
    private static bool ReplaySprite(TextureManager __instance, string __0, ref LoadResult __2,
        ref TextureManager.CustomSprite __result)
    {
        var store = Current;
        if (store?.replayFile == null || store.replayFile != __0 ||
            !ReferenceEquals(__instance, store.manager.imageHolder) ||
            !__instance.customSprites.TryGetValue(__0, out var sprite) || sprite == null) return true;
        sprite.inUse = true;
        __result = sprite;
        __2 = LoadResult.Successful;
        return false;
    }

    private static void PublishTags(scrDecorationManager __instance, ref IEnumerable<string> __0)
    {
        var store = Current;
        if (store == null || store.creating || typed != 0 || __0 == null || !ReferenceEquals(store.manager, __instance)) return;
        if (__0 is not ICollection<string>) __0 = new List<string>(__0);
        foreach (var tag in __0)
            if (tag != null && store.tags.TryGetValue(tag, out var group))
                foreach (int id in group) store.Materialize(id);
    }

    private static bool ByIndex(int __0, ref scrDecoration __result)
    {
        if (Current == null) return true;
        __result = (uint)__0 < Current.Count ? Current.Lookup(__0) : null;
        return false;
    }

    private static bool IndexOf(LevelEvent __0, ref int __result)
    {
        if (Current == null) return true;
        __result = __0 != null && Current.sources.TryGetValue(__0, out int id) ? id : -1;
        return false;
    }

    private static bool BySource(LevelEvent __0, ref scrDecoration __result)
    {
        int index = -1;
        return IndexOf(__0, ref index) || ByIndex(index, ref __result);
    }

    private static void Clear(scrDecorationManager __instance)
    {
        if (ReferenceEquals(Current?.manager, __instance) || ReferenceEquals(scanned, __instance)) Release();
    }

    private static void Destroy(scnGame __instance)
    {
        if (ReferenceEquals(Current?.manager, __instance.decManager) || ReferenceEquals(scanned, __instance.decManager)) Release();
    }

    private static void Unload(TextureManager __instance, bool __0)
    {
        if (!__0 && ReferenceEquals(Current?.manager.imageHolder, __instance)) Release();
    }

    private static void Release()
    {
        ReleaseLeases();
        Current?.DropEdits();
        Current?.DestroyMasks();
        Current?.DestroyObjects();
        Discard(Current?.row);
        Unbind();
        Current = null;
    }

    private static void Unbind()
    {
        Camera.onPreCull -= Draw;
        Current?.OrderParticles(3000);
        DecoBatch.Clear();
    }

    private void Bind()
    {
        CheckOrder();
        CreateMasks();
        CreateObjects();
        if (ADOBase.controller.disableV15Features) OrderParticles(2998);
        DecoBatch.Bind(this);
        Camera.onPreCull += Draw;
    }

    [System.Diagnostics.Conditional("DEBUG")]
    private void CheckOrder()
    {
        if (manager is null) return; // OFF snapshots have no native list.
        var all = manager.allDecorations;
        int index = 0;
        for (int id = 0; id < Count; id++)
            if (states[id].Native is { } native && (index >= all.Count || !ReferenceEquals(native, all[index++])))
                throw new InvalidOperationException($"Decoration order changed at ID {id}");
        if (index != all.Count) throw new InvalidOperationException("Unexpected native decoration count");
    }

    private static void Draw(Camera camera) => DecoBatch.Draw(camera, Time.frameCount, 1);

    private static void Finish(scrDecorationManager __instance)
    {
        var store = Current;
        if (!ReferenceEquals(store?.manager, __instance)) return;
        store.PlaceEdits();
        for (int id = 0; id < store.Count; id++)
        {
            ref var s = ref store.states[id];
            if (s.Native is not null) continue;
            StartAt(ref s, s.Placement);
            s.Position = s.Start;
            store.initial[id].Start = store.initial[id].Position = s.Start;
            store.Mark(id, DecoDirty.Pose);
        }
    }

    private static void BeginReset(scrDecorationManager __instance, out DecoStore __state)
    {
        __state = ReferenceEquals(Current?.manager, __instance) ? Current : null;
        if (__state != null) __state.creating = true;
    }

    private static void EndReset(DecoStore __state)
    {
        if (__state != null) __state.creating = false;
    }

    private static void Reset(scrDecorationManager __instance)
    {
        var store = Current;
        if (!ReferenceEquals(store?.manager, __instance)) return;
        bool missingGroup = false;
        void Fallback(int id)
        {
            if (store.groups != null && store.groups[id] is { } group)
                missingGroup = group.Required = true;
            else store.CreateNative(id, false);
        }
        var refreshed = store.refreshed;
        refreshed.Clear();
        string directory = System.IO.Path.GetDirectoryName(ADOBase.levelPath);
        for (int id = 0; id < store.Count; id++)
        {
            ref var row = ref store.states[id];
            if (row.Native is not null) continue;
            if (row.External)
            {
                if (Editing || store.objects?[id] == null) { store.CreateNative(id, false); continue; }
                store.Restore(id);
                store.objects[id].Reset(row.Source);
                continue;
            }
            string file = DecorationImageField.Get<string>(row.Source);
            if (!refreshed.TryGetValue(file, out var image))
                refreshed[file] = image = __instance.imageHolder.GetOrAddSprite(file, System.IO.Path.Combine(directory, file), out _);
            if (image == null || !image.sprite)
            {
                Fallback(id);
                continue;
            }
            if (!ReferenceEquals(image.sprite, store.initial[id].Sprite))
            {
                ref var setup = ref store.initial[id];
                Setup(ref setup, image, setup.Legacy, VirtualTileRuntime.Store.Count);
                if (!DecoBatch.Supports(in setup)) { Fallback(id); continue; }
            }
            store.Restore(id);
        }
        if (missingGroup) store.PublishGroups(false);
        Finish(__instance);
        DecoBatch.RefreshWrap();
    }

    private static bool Admits(scnGame game) =>
        VirtualTileRuntime.Live && ReferenceEquals(VirtualTileRuntime.Game, game) &&
        (ADOBase.isLevelEditor ? EditorSession.Current is { } session && ReferenceEquals(VirtualTileRuntime.Borrower, session) &&
                session.Owns(session.Editor) && ReferenceEquals(session.Editor.customLevel, game)
            : VirtualTileRuntime.Borrower == null && ADOBase.isScnGame) &&
        !ADOBase.isInternalLevel && !ADOBase.isOfficialLevel && !ADOBase.isBundleLevel &&
        !(ADOBase.controller.visualQuality == VisualQuality.Low && Persistence.forceVisualSettings && !ADOBase.levelIsMikoSkip) &&
        string.IsNullOrEmpty(game.levelData.miscSettings.GetString("customClass"));

    private static DecoStore Load(scnGame game)
    {
        int count = 0;
        foreach (var e in game.decorations) if (Include(e)) count++;
        if (count == 0) return null;
        var store = new DecoStore(count) { manager = game.decManager };
        int next = 0;
        foreach (var e in game.decorations)
        {
            if (!Include(e)) continue;
            store.states[next].Source = e;
            store.sources.TryAdd(e, next);
            store.Index(next++, TagField.Get<string>(e));
        }
        return store;

        static bool Include(LevelEvent e) => e.active && (e.eventType != LevelEventType.AddDecoration ||
            !ADOBase.IsNotAMikoSkipMandatorySprite(DecorationImageField.Get<string>(e)));
    }

    private static bool Build(scnGame __instance, bool reloadDecorations)
    {
        var game = __instance;
        if (!reloadDecorations || !Admits(game)) return true;
        var floors = VirtualTileRuntime.Store;
        // The editor has no event program until Play compiles it.
        bool edit = ADOBase.isLevelEditor && !preparing.HasValue;
        var store = Load(game);
        if (store == null || Restrictions(floors, edit).Script) return true;
        int count = store.Count;
        var manager = game.decManager;
        manager.ClearDecorations();
        try
        {
            var eligible = store.Prepare(game, floors, edit);
            manifests.Remove(floors);
            int virtualCount = 0;
            for (int id = 0; id < count; id++)
            {
                ref var state = ref store.states[id];
                if (eligible[id])
                {
                    store.initial[id] = state;
                    virtualCount++;
                    continue;
                }
                int index = manager.allDecorations.Count;
                manager.CreateDecoration(state.Source, out _);
                if (manager.allDecorations.Count != index + 1)
                    throw new InvalidOperationException($"Unexpected decoration count at {id}");
                var native = manager.allDecorations[index];
                // Recreating a planet object at (0,0) spawns world-space core particles before it moves.
                if (native is scrObjectDecoration { objectType: ObjectDecorationType.Planet, planetRenderer.coreParticles: { } core } && core)
                {
                    var main = core.main;
                    main.playOnAwake = false;
                    core.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                }
                state = new DecoState { Source = state.Source, Native = native };
            }
            store.prepared = preparing;
            Current = store;
            store.Bind();
            Main.Log($"Decorations: {virtualCount} virtual, {count - virtualCount} native, {store.masks.Count} virtual masks, {store.objects?.Count(row => row != null) ?? 0} virtual floor objects");
            var rejected = new Dictionary<Reject, int>();
            foreach (var reason in store.Reasons)
            {
                if (reason == Reject.None) continue;
                rejected.TryGetValue(reason, out int total);
                rejected[reason] = total + 1;
            }
            if (rejected.Count != 0) Main.Log("Decoration exclusions: " + string.Join(", ", rejected));
            return false;
        }
        catch (Exception ex)
        {
            Release();
            Main.Warn($"Decoration setup failed; rebuilding native: {ex}");
            return true;
        }
    }

    private static (long, EditorClock, LevelEventType)? preparing;
    private (long, EditorClock, LevelEventType)? prepared;

    // Edit ignores events, so check the store against the compiled program once per revision.
    internal static void PreparePlay(scnGame game, long revision, EditorClock clock, LevelEventType filter)
    {
        var store = Current;
        if (store == null || !ReferenceEquals(store.manager, game.decManager)) return;
        var next = (revision, clock, filter);
        if (store.prepared.Equals(next)) return;
        var floors = VirtualTileRuntime.Store;
        preparing = next;
        try
        {
            CapturePreflight(floors);
            if (!store.Adopt(game, floors)) game.UpdateDecorationObjects();
        }
        finally
        {
            preparing = null;
            manifests.Remove(floors);
        }
    }

    // Slots, swaps and groups depend on events even when the native rows stay the same.
    private bool Adopt(scnGame game, VirtualFloorStore floors)
    {
        if (!Admits(game) || Restrictions(floors).Script) return false;
        var next = Load(game);
        if (next?.Count != Count) return false;
        var eligible = next.Prepare(game, floors, false);
        for (int id = 0; id < Count; id++)
        {
            ref var state = ref next.states[id];
            if (!ReferenceEquals(state.Source, states[id].Source) || eligible[id] != states[id].Native is null) return false;
            if (eligible[id]) next.initial[id] = state;
            else state = new DecoState { Source = state.Source, Native = states[id].Native };
        }
        next.prepared = preparing;
        (next.row, row) = (row, null);
        Release();
        Current = next;
        next.Bind();
        return true;
    }
}
