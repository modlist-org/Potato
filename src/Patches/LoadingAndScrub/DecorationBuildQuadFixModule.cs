using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using ADOFAI;
using HarmonyLib;
using UnityEngine;

namespace Potato;

public static class MaskTagBulkTracker
{
    public readonly struct Cursor<T>
    {
        internal readonly List<T> Group;
        internal readonly int Count, Version;
        internal readonly T Tail;
        internal Cursor(List<T> group, int version)
        {
            Group = group;
            Count = group.Count;
            Version = version;
            Tail = Count == 0 ? default : group[Count - 1];
        }
    }

    // A stock Add increments both counters once. RemoveAll, replacement and reorder invalidate the prefix.
    public static int Advance<T>(Dictionary<string, Cursor<T>> cursors, string tag, List<T> group, int version)
    {
        cursors.TryGetValue(tag, out var old);
        cursors[tag] = new Cursor<T>(group, version);
        if (old.Group != group || old.Count == 0 || old.Count > group.Count ||
            unchecked(version - old.Version) != group.Count - old.Count ||
            !EqualityComparer<T>.Default.Equals(group[old.Count - 1], old.Tail)) return 0;
        return old.Count;
    }
}

public sealed class DecorationBuildQuadFixModule : IPotatoModule
{
    public string Id => nameof(PotatoSettings.DecorationBuildQuadFix);
    public bool IsEnabled(PotatoSettings settings) => settings.DecorationBuildQuadFix;

    private static readonly AccessTools.FieldRef<List<scrDecoration>, int> GroupVersion =
        ListFields<scrDecoration>.Version;
    private static readonly AccessTools.FieldRef<List<scrVisualDecoration>, int> TextureVersion =
        ListFields<scrVisualDecoration>.Version;
    private static readonly Dictionary<List<scrVisualDecoration>, (HashSet<scrVisualDecoration> members, int version)> textures = new();
    private static readonly Dictionary<string, MaskTagBulkTracker.Cursor<scrDecoration>> cursors = new();
    private static scrDecorationManager owner;
    private static int bulkDepth, createDepth;
    private static bool suspended;

    private static readonly AccessTools.FieldRef<scrVisualDecoration, Material> visualMeshMat =
        AccessTools.FieldRefAccess<scrVisualDecoration, Material>("meshRendererMat");
    private static readonly AccessTools.FieldRef<List<SpriteAlphaMask>> maskCache =
        AccessTools.StaticFieldRefAccess<List<SpriteAlphaMask>>(AccessTools.DeclaredField(typeof(SpriteAlphaMaskUtils), "alphaMaskCache"));
    private static readonly AccessTools.FieldRef<Dictionary<string, List<SpriteAlphaMask>>> taggedMaskCache =
        AccessTools.StaticFieldRefAccess<Dictionary<string, List<SpriteAlphaMask>>>(AccessTools.DeclaredField(typeof(SpriteAlphaMaskUtils), "taggedAlphaMaskCache"));
    private static readonly AccessTools.FieldRef<int> lastMaskCache =
        AccessTools.StaticFieldRefAccess<int>(AccessTools.DeclaredField(typeof(SpriteAlphaMaskUtils), "lastCache"));
    private static readonly List<LevelEvent> borderScratch = new();

    public void OnResetCaches()
    {
        Clear();
        borderScratch.Clear();
    }

    public void Apply(Harmony harmony, PotatoContext ctx)
    {
        HarmonyMethod Hook(string name) => new(typeof(DecorationBuildQuadFixModule), name);
        var manager = typeof(scrDecorationManager);
        harmony.Patch(AccessTools.DeclaredMethod(manager, "TryAddDecorationToDictionary", new[] { typeof(scrVisualDecoration) }),
            transpiler: Hook(nameof(ReplaceContains)));
        harmony.Patch(AccessTools.DeclaredMethod(manager, "ClearDecorations", Type.EmptyTypes),
            prefix: Hook(nameof(Clear)), postfix: Hook(nameof(ClearHitboxes)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scrVisualDecoration), "OnDestroy", Type.EmptyTypes),
            postfix: Hook(nameof(CleanVisual)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scnGame), "OnDestroy", Type.EmptyTypes),
            postfix: Hook(nameof(ClearMaskCache)));
        harmony.Patch(AccessTools.DeclaredMethod(manager, "UpdateBordersSizes", Type.EmptyTypes),
            transpiler: Hook(nameof(ReuseBorderList)), finalizer: Hook(nameof(ReleaseBorderList)));
        harmony.Patch(AccessTools.DeclaredMethod(manager, "UpdateAlphaMaskCacheLateUpdate", Type.EmptyTypes),
            prefix: Hook(nameof(Invalidate)), finalizer: Hook(nameof(Invalidate)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scnGame), "UpdateDecorationObjects", new[] { typeof(bool) }),
            prefix: Hook(nameof(StartBulk)), finalizer: Hook(nameof(EndBulk)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(DecoStore), "PublishGroups", new[] { typeof(bool) }),
            prefix: Hook(nameof(StartBulk)), finalizer: Hook(nameof(EndBulk)));
        harmony.Patch(AccessTools.DeclaredMethod(manager, "ResetDecorations", Type.EmptyTypes),
            prefix: Hook(nameof(StartReset)), finalizer: Hook(nameof(EndBulk)));
        harmony.Patch(AccessTools.DeclaredMethod(manager, "CreateDecoration",
            new[] { typeof(LevelEvent), typeof(bool).MakeByRefType(), typeof(int) }),
            prefix: Hook(nameof(StartCreate)), finalizer: Hook(nameof(EndCreate)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scrVisualDecoration), "SetMaskingType", new[] { typeof(MaskingType) }),
            transpiler: Hook(nameof(ReplaceGroups)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scrVisualDecoration), "SetMaskingTarget", new[] { typeof(string) }),
            transpiler: Hook(nameof(ReplaceGroups)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(SpriteAlphaMaskUtils), "UpdateAlphaMaskCache",
            new[] { typeof(scrVisualDecoration), typeof(bool) }), prefix: Hook(nameof(EmptyMask)));
    }

    private static void Invalidate() { cursors.Clear(); owner = null; }
    private static void Clear() { textures.Clear(); Invalidate(); }

    private static void StartBulk()
    {
        Invalidate();
        suspended = ++bulkDepth != 1 || createDepth != 0 ||
            Harmony.GetPatchInfo(AccessTools.Method(typeof(scrDecorationManager), "ForceUpdateAlphaMaskCache"))?.Owners.Count > 0;
    }

    private static void EndBulk() { bulkDepth--; Invalidate(); }

    private static bool HasCustomSetup(LevelEvent e) =>
        e == null || e.GetData() == null || !string.IsNullOrEmpty(e.GetString("components"));

    private static void StartReset(scrDecorationManager __instance)
    {
        StartBulk();
        if (suspended || __instance.allDecorations == null) return;
        foreach (var d in __instance.allDecorations)
            if (!d || HasCustomSetup(d.sourceLevelEvent)) { suspended = true; break; }
    }

    private static void StartCreate(LevelEvent __0)
    {
        if (++createDepth > 1 || HasCustomSetup(__0))
        {
            suspended = true;
            Invalidate();
        }
    }

    private static void EndCreate() { createDepth--; }

    private static IEnumerable<CodeInstruction> ReplaceContains(IEnumerable<CodeInstruction> instructions)
    {
        var contains = AccessTools.Method(typeof(List<scrVisualDecoration>), "Contains");
        foreach (var c in instructions)
        {
            if (c.Calls(contains))
            {
                c.opcode = OpCodes.Call;
                c.operand = AccessTools.Method(typeof(DecorationBuildQuadFixModule), nameof(Contains));
            }
            yield return c;
        }
    }

    private static bool Contains(List<scrVisualDecoration> group, scrVisualDecoration item)
    {
        if (TextureVersion == null || !item) return group.Contains(item);
        int version = TextureVersion(group);
        if (!textures.TryGetValue(group, out var index) || version != index.version)
            index = (new HashSet<scrVisualDecoration>(group), version);
        bool present = !index.members.Add(item);
        // The sole writer immediately appends on a miss. Re-seed if that append didn't happen.
        textures[group] = (index.members, present ? version : unchecked(version + 1));
        return present;
    }

    private static IEnumerable<CodeInstruction> ReplaceGroups(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var c in instructions)
        {
            if (c.opcode == OpCodes.Callvirt && c.operand is MethodInfo m &&
                m.DeclaringType == typeof(scrDecorationManager) && m.Name == "GetTaggedDecorations" &&
                m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(string[]) &&
                (m.ReturnType == typeof(IEnumerable<scrVisualDecoration>) || m.ReturnType == typeof(IEnumerable<scrDecoration>)))
            {
                c.opcode = OpCodes.Call;
                c.operand = AccessTools.Method(typeof(DecorationBuildQuadFixModule),
                    m.IsGenericMethod ? nameof(Visuals) : nameof(Decorations));
            }
            yield return c;
        }
    }

    private static bool CanTrack(scrDecorationManager manager, string[] tags)
    {
        if (GroupVersion == null || bulkDepth != 1 || suspended || !manager || manager.taggedDecorations == null) return false;
        foreach (var tag in tags)
            if (tag == null || manager.taggedDecorations.TryGetValue(tag, out var list) && list == null) return false;
        if (!ReferenceEquals(owner, manager)) { Invalidate(); owner = manager; }
        return true;
    }

    private static IEnumerable<scrDecoration> Decorations(scrDecorationManager manager, string[] tags) =>
        CanTrack(manager, tags) ? Suffix(manager, tags) : manager.GetTaggedDecorations(tags);

    private static IEnumerable<scrVisualDecoration> Visuals(scrDecorationManager manager, string[] tags) =>
        CanTrack(manager, tags) ? Suffix(manager, tags) : manager.GetTaggedDecorations<scrVisualDecoration>(tags);

    private static IEnumerable<scrVisualDecoration> Suffix(scrDecorationManager manager, string[] tags)
    {
        // Both setters only add to the same HashSet, so overlapping tags retain first-seen order.
        foreach (var tag in tags)
        {
            if (!manager.taggedDecorations.TryGetValue(tag, out var group)) { cursors.Remove(tag); continue; }
            int first = MaskTagBulkTracker.Advance(cursors, tag, group, GroupVersion(group));
            for (int i = first; i < group.Count; i++)
                if (group[i] is scrVisualDecoration visual) yield return visual;
        }
    }

    private static bool EmptyMask(scrVisualDecoration __0, bool __1,
        Dictionary<string, List<SpriteAlphaMask>> ___taggedAlphaMaskCache)
    {
        if (!__0 || __0.tags == null || ___taggedAlphaMaskCache == null) return true;
        if (!__1 && __0.alphaMaskCache != null) return false;
        foreach (string tag in __0.tags)
            if (tag == null || ___taggedAlphaMaskCache.TryGetValue(tag, out var masks) && masks?.Count > 0) return true;
        __0.alphaMaskCache = new List<SpriteAlphaMask>();
        return false;
    }

    private static void ClearHitboxes(scrDecorationManager __instance) => __instance.hitboxCollidersToDecorations?.Clear();

    // Vanilla OnDestroy calls Release() without Destroy() on spareRT1/2, and leaks HideAndDontSave meshRendererMat and its RenderTexture.
    private static void CleanVisual(scrVisualDecoration __instance)
    {
        if (__instance.spareRT1) UnityEngine.Object.Destroy(__instance.spareRT1);
        __instance.spareRT1 = null;
        if (__instance.spareRT2) UnityEngine.Object.Destroy(__instance.spareRT2);
        __instance.spareRT2 = null;
        ref var mat = ref visualMeshMat(__instance);
        var shared = __instance.meshRenderer ? __instance.meshRenderer.sharedMaterial : null;
        if (shared && shared.mainTexture is RenderTexture rt && rt)
        {
            shared.mainTexture = null;
            rt.Release();
            UnityEngine.Object.Destroy(rt);
        }
        if (mat && mat != shared && mat.mainTexture is RenderTexture matRt && matRt)
        {
            mat.mainTexture = null;
            matRt.Release();
            UnityEngine.Object.Destroy(matRt);
        }
        if (mat) UnityEngine.Object.Destroy(mat);
        mat = null;
    }

    private static void ClearMaskCache()
    {
        maskCache()?.Clear();
        taggedMaskCache()?.Clear();
        lastMaskCache() = -1;
        SpriteAlphaMaskUtils.doRefreshMaskCache = false;
    }

    private static List<LevelEvent> BorrowBorderList()
    {
        borderScratch.Clear();
        return borderScratch;
    }

    private static void ReleaseBorderList() => borderScratch.Clear();

    private static IEnumerable<CodeInstruction> ReuseBorderList(IEnumerable<CodeInstruction> instructions)
    {
        var ctor = AccessTools.Constructor(typeof(List<LevelEvent>), Type.EmptyTypes);
        int replaced = 0;
        foreach (var c in instructions)
        {
            if (c.opcode == OpCodes.Newobj && Equals(c.operand, ctor))
            {
                c.opcode = OpCodes.Call;
                c.operand = AccessTools.DeclaredMethod(typeof(DecorationBuildQuadFixModule), nameof(BorrowBorderList));
                replaced++;
            }
            yield return c;
        }
        if (replaced != 1) throw new InvalidOperationException("Unexpected UpdateBordersSizes list IL");
    }
}
