using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using ADOFAI;
using HarmonyLib;
using UnityEngine;

namespace Potato;

public sealed class DecorationRuntimeFastPathModule : IPotatoModule
{
    public string Id => nameof(PotatoSettings.DecorationRuntimeFastPath);
    public string DisplayName => "Decoration, particle and background updates";
    public string Category => "Rendering & Decos";
    public bool IsEnabled(PotatoSettings settings) => settings.DecorationRuntimeFastPath;
    private static bool Gameplay => ADOBase.isScnGame && !ADOBase.isLevelEditor;
    private static readonly AccessTools.FieldRef<scrVisualDecoration, bool> meshEnabled =
        AccessTools.FieldRefAccess<scrVisualDecoration, bool>("meshRendererEnabled");
    private static bool shaderSafe;

    private static readonly List<int> detectors = new();
    private static readonly Dictionary<scrVisualDecoration, ImageState> images = new();
    private static readonly Dictionary<scrVisualDecoration, SpriteRenderer> empty = new();
    private static bool legacy;
    // On mostly moving charts a second full scan for order ties costs more than it saves.
    internal static bool ShouldScan(int count) => allowStatic && images.Count != 0 &&
        (!VirtualTileRuntime.Active || count <= 2048 || images.Count >= count / 8);
    private static readonly HashSet<string> movingTags = new();
    private static readonly Dictionary<ParticleSystem, ParticleSystemRenderer> particleRenderers = new();
    private static readonly Dictionary<ParticleSystem, Gradients> gradients = new();
    private static readonly AccessTools.FieldRef<scrVisualDecoration, MaskingType> masking =
        AccessTools.FieldRefAccess<scrVisualDecoration, MaskingType>("maskingType");
    private static readonly AccessTools.FieldRef<scrVisualDecoration, DecorationBlendMode> blend =
        AccessTools.FieldRefAccess<scrVisualDecoration, DecorationBlendMode>("blendMode");
    private static scrDecorationManager owner;
    private static int indexedCount = -1;
    private static bool classified, allowStatic;
    private static Camera camera;
    private static Matrix4x4 view, projection;
    private static Rect viewport;
    private static scrCustomBackgroundSprite background;
    private static Sprite backgroundSprite;
    private static Vector2 screenSize, imageSize, textureScale;
    private static Vector3 backgroundScale;
    private static bool tiled, looping, fitScreen;
    private static readonly Vector2[] coords = new Vector2[8];
    private static readonly SpriteRenderer[] loops = new SpriteRenderer[8];
    private static int loopCount;
    private static readonly MethodInfo collider = AccessTools.DeclaredMethod(typeof(scrTextDecoration), "SetCollider", Type.EmptyTypes);
    private static readonly MethodInfo iterator = AccessTools.EnumeratorMoveNext(collider);
    private static readonly MethodInfo move = AccessTools.DeclaredMethod(typeof(ffxMoveDecorationsPlus), "StartEffect", new[] { typeof(scrPlanet) });
    private static readonly MethodInfo lookup = AccessTools.GetDeclaredMethods(typeof(scrDecorationManager)).SingleOrDefault(m =>
        m.Name == "GetTaggedDecorations" && !m.IsGenericMethod && m.GetParameters().Length == 1 &&
        m.GetParameters()[0].ParameterType == typeof(IEnumerable<string>));
    private static bool textSafe, tagsSafe;
    private static bool polygonSafe, appearanceSafe, tilingSafe;
    private static ConditionalWeakTable<scrObjectDecoration, PolygonState> polygons = new();
    private static ConditionalWeakTable<PlanetRenderer, Appearance> appearances = new();
    private static TextGenerator generator;
    [ThreadStatic] private static int measurementDepth;
    [ThreadStatic] private static TagQuery lastQuery;
    [ThreadStatic] private static TagCursor spareCursor;
    [ThreadStatic] private static TagUnion[] unions;
    [ThreadStatic] private static int nextUnion;
    [ThreadStatic] private static int[] slots;
    private static readonly AccessTools.FieldRef<List<scrDecoration>, int> listVersion =
        ListFields<scrDecoration>.Version;

    internal static void CheckOwners()
    {
        textSafe = RenderGuard.Exclusive(collider) && RenderGuard.Exclusive(iterator);
        tagsSafe = RenderGuard.Exclusive(lookup) && RenderGuard.Exclusive(move);
        static bool Owned(string method) =>
            RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(scrObjectDecoration), method));
        polygonSafe = Owned("SetScale") && Owned("SetCollider") && Owned("SetType") && Owned("SetFloorAngle") &&
            Owned("SetFloorMidspin") && EditorSnapshotAndBatchModule.CanPrewarm() &&
            RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(FloorMesh), "GenerateCollider"));
        appearanceSafe = Owned("SetDepth") &&
            RenderGuard.Exclusive(AccessTools.PropertyGetter(typeof(PlanetRenderer), "appearanceRenderers"));
        tilingSafe = RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(scrDecorationManager), "UpdateDecorationTilingLateUpdate"));
        shaderSafe = RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(scrVisualDecoration), "UpdateShader")) &&
            RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(scrVisualDecoration), "GetVisible"));
        positionSafe = true;
        foreach (string name in new[] { "LogicUpdate", "UpdatePosition", "SetRotation", "SetScale" })
            positionSafe &= RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(scrDecoration), name));
        positionSafe &= Owned("SetScale") && RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(scrParticleDecoration), "SetScale")) &&
            RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(scrParallax), "SetTrans"));
        if (!polygonSafe) polygons = new();
        if (!appearanceSafe) appearances = new();
    }

    public void OnResetCaches()
    {
        RestoreLegacy();
        InvalidateTags();
        polygons = new();
        appearances = new();
        if (measurementDepth == 0 && LevelLifecycle.MainThread && generator != null) ((IDisposable)generator).Dispose();
        generator = null;
        slots = null;
        spareCursor = null;
        StaticRenderBatchModule.RestoreAll();
        owner = null;
        camera = null;
        background = null;
        backgroundSprite = null;
        Array.Clear(loops, 0, loops.Length);
        indexedCount = -1;
        cursor = -1;
        applied = Array.Empty<Applied>();
        StopRows();
        restless.Clear();
        classified = allowStatic = false;
        detectors.Clear();
        images.Clear();
        movingTags.Clear();
        gradients.Clear();
        particleRenderers.Clear();
    }

    public void Apply(Harmony harmony, PotatoContext ctx)
    {
        DecoStore.Install(harmony, lookup);
        Main.RenderRestoreHook -= RestoreLegacy;
        Main.RenderRestoreHook += RestoreLegacy;
        HarmonyMethod Patch(string name) => new(typeof(DecorationRuntimeFastPathModule), name);
        void Prefix(Type type, string target, string name) =>
            harmony.Patch(AccessTools.DeclaredMethod(type, target), prefix: Patch(name));
        var manager = typeof(scrDecorationManager);
        Prefix(manager, "Update", nameof(UpdateDetectors));
        Prefix(manager, "CreateDecoration", nameof(InvalidateTags));
        Prefix(manager, "ResetDecorations", nameof(InvalidateTags));
        Prefix(manager, "ClearDecorations", nameof(InvalidateTags));
        Prefix(typeof(scrDecoration), "Setup", nameof(Setup));
        Prefix(typeof(scrVisualDecoration), "UpdateHitbox", nameof(InvalidateIndex));
        Prefix(typeof(scrVisualDecoration), "UpdateHitbox", nameof(Dirty));
        Prefix(typeof(scrDecoration), "CheckHitboxHit", nameof(CheckHitbox));
        harmony.Patch(AccessTools.DeclaredMethod(manager, "LateUpdate"),
            prefix: Patch(nameof(CameraChanged)), transpiler: Patch(nameof(Logic)));
        harmony.Patch(AccessTools.DeclaredMethod(manager, "UpdateDecorationTilingLateUpdate"), transpiler: Patch(nameof(Tiling)));
        foreach (var name in new[] { "SetType", "SetFloorAngle", "SetFloorMidspin", "SetCollider" })
            Prefix(typeof(scrObjectDecoration), name, nameof(InvalidatePolygon));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scrObjectDecoration), "SetScale"), transpiler: Patch(nameof(ObjectScale)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scrObjectDecoration), "SetDepth"), transpiler: Patch(nameof(ObjectDepth)));
        foreach (var name in new[] { "SetPosition", "SetRotation", "SetScale", "SetColor", "SetOpacity", "SetPlacementType",
            "SetParallax", "SetParallaxOffsetX", "SetParallaxOffsetY" })
            Prefix(typeof(scrDecoration), name, nameof(Dirty));
        foreach (var name in new[] { "SetVisible", "SetTile", "SetDepth", "SetMaskingType", "SetMaskingTarget",
            "SetBlendMode", "SetTextureScaleMultiplier", "OnDestroy" })
            Prefix(typeof(scrVisualDecoration), name, nameof(Dirty));
        Prefix(typeof(scrObjectDecoration), "SetVisible", nameof(Wake));
        Prefix(typeof(scrTextDecoration), "SetVisible", nameof(Wake));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(ADOFAI.FloorFX.ffxSetParticlePlus), "StartEffect", new[] { typeof(scrPlanet) }),
            postfix: Patch(nameof(StopRows)));
        foreach (var method in AccessTools.GetDeclaredMethods(typeof(scrVisualDecoration)))
            if (method.Name is "SetSprite" or "SetMaskingDepth") harmony.Patch(method, prefix: Patch(nameof(Dirty)));
        Prefix(typeof(scrVisualDecoration), "UpdateShader", nameof(Shader));
        harmony.Patch(move, prefix: Patch(nameof(Move)), transpiler: ctx.Settings.FastMoveTagLookup ? Patch(nameof(MoveTags)) : null);
        if (ctx.Settings.ReuseTextMeasurements && iterator != null)
            harmony.Patch(iterator, prefix: Patch(nameof(BeginMeasure)), transpiler: Patch(nameof(Measure)), finalizer: Patch(nameof(EndMeasure)));
        Prefix(typeof(ffxSetTextPlus), "StartEffect", nameof(TextEffect));
        Prefix(typeof(scrTextDecoration), "SetText", nameof(Text));
        Prefix(typeof(scrParticleDecoration), "get_particleRenderer", nameof(Renderer));
        Prefix(typeof(scrParticleDecoration), "Update", nameof(Particle));
        Prefix(typeof(scrParticleDecoration), "SetScale", nameof(Scale));
        Prefix(typeof(PlanetRenderer), "SetTailColor", nameof(Tail));
        Prefix(typeof(PlanetRenderer), "SetExplosionColor", nameof(Explosion));
        Prefix(typeof(PlanetRenderer), "SetParticleSystemColor", nameof(ParticleColor));
        Prefix(typeof(scrCustomBackgroundSprite), "SetCustomBG", nameof(InvalidateLayout));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scrCustomBackgroundSprite), "LateUpdate"),
            transpiler: Patch(nameof(Background)));
    }

    private static void InvalidatePolygon(scrObjectDecoration __instance) => polygons.Remove(__instance);

    private static IEnumerable<CodeInstruction> ObjectScale(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var code = instructions.ToList();
        if (LoadingIL.Verified(original, code, 0xB0E4C95E))
            GameplayIL.Replace(code, 42, 43, new(OpCodes.Ldarg_0), new(OpCodes.Ldloc_0), new(OpCodes.Ldloc_1),
                CodeInstruction.Call(typeof(DecorationRuntimeFastPathModule), nameof(SetPolygon)));
        return code;
    }

    private sealed class PolygonState
    {
        internal PolygonCollider2D collider;
        internal FloorMesh floor;
        internal string key;
        internal Dictionary<string, FloorMesh.MeshCache> cache;
        internal FloorMesh.MeshCache entry;
        internal Mesh mesh;
        internal Vector2[] points;
    }

    public static bool SamePolygon(Vector2[] points, List<Vector2> path)
    {
        if (points.Length != path.Count) return false;
        for (int i = 0; i < points.Length; ++i)
        {
            var p = path[i];
            if (!HoldRendererDirtyCacheModule.SameBits(points[i].x, p.x) ||
                !HoldRendererDirtyCacheModule.SameBits(points[i].y, p.y)) return false;
        }
        return true;
    }

    private static void SetPolygon(PolygonCollider2D target, Vector2[] points, scrObjectDecoration owner,
        FloorMesh floor, FloorMesh.MeshCache entry)
    {
        if (!polygonSafe || !RenderGuard.Playing || !target || target.enabled || points == null || !floor || !entry.mesh ||
            owner.GetType() != typeof(scrObjectDecoration) || !target.transform.IsChildOf(owner.transform))
        {
            InvalidatePolygon(owner);
            target.points = points;
            return;
        }
        var state = polygons.GetOrCreateValue(owner);
        if (ReferenceEquals(state.collider, target) && ReferenceEquals(state.floor, floor) &&
            state.cache == FloorMesh.cache && state.key == floor.cacheKey && state.entry == entry &&
            ReferenceEquals(state.mesh, entry.mesh) &&
            state.points == points && target.pathCount == 1)
        {
            // Disabled colliders can have no physics shapes. Read the path to catch foreign edits even then.
            using var path = ScratchList<Vector2>.Rent();
            if (target.GetPath(0, path.Value) == points.Length && SamePolygon(points, path.Value)) return;
        }
        state.collider = null;
        target.points = points;
        state.collider = target;
        state.floor = floor;
        state.key = floor.cacheKey;
        state.cache = FloorMesh.cache;
        state.entry = entry;
        state.mesh = entry.mesh;
        state.points = points;
    }

    private static IEnumerable<CodeInstruction> ObjectDepth(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var code = instructions.ToList();
        if (LoadingIL.Verified(original, code, 0xAB8DD25A))
            code[67] = CodeInstruction.Call(typeof(DecorationRuntimeFastPathModule), nameof(ResolveAppearance));
        return code;
    }

    private sealed class Appearance
    {
        internal PlanetSprite sprite;
        internal ParticleSystem core, tail, sparks;
        internal Renderer[] renderers;
    }

    public static bool SameAppearance(PlanetRenderer p, PlanetSprite sprite, ParticleSystem core, ParticleSystem tail,
        ParticleSystem sparks, Renderer[] renderers) =>
        renderers is { Length: 6 } && p is not null && sprite is not null &&
        ReferenceEquals(sprite, p.sprite) && ReferenceEquals(core, p.coreParticles) &&
        ReferenceEquals(tail, p.tailParticles) && ReferenceEquals(sparks, p.sparks) &&
        ReferenceEquals(renderers[0], sprite.meshRenderer) && ReferenceEquals(renderers[4], p.ring) &&
        ReferenceEquals(renderers[5], p.glow);

    private static Renderer[] ResolveAppearance(PlanetRenderer p)
    {
        if (!appearanceSafe || !RenderGuard.Playing || !p || !p.sprite || !p.coreParticles || !p.tailParticles || !p.sparks)
            return p.appearanceRenderers;
        var state = appearances.GetOrCreateValue(p);
        if (SameAppearance(p, state.sprite, state.core, state.tail, state.sparks, state.renderers) &&
            Array.TrueForAll(state.renderers, static r => r)) return state.renderers;
        var resolved = p.appearanceRenderers;
        state.sprite = p.sprite;
        state.core = p.coreParticles;
        state.tail = p.tailParticles;
        state.sparks = p.sparks;
        return state.renderers = resolved;
    }

    private static IEnumerable<CodeInstruction> Tiling(IEnumerable<CodeInstruction> instructions, MethodBase original,
        ILGenerator generator)
    {
        var code = instructions.ToList();
        if (!LoadingIL.Verified(original, code, 0xB69CFA72)) return code;
        var pair = generator.DeclareLocal(typeof((Texture2D, TextureWrapMode, TextureWrapMode)));
        // Keep both mode expressions, the material getter, and all branches around missing sprites.
        code[71].opcode = code[77].opcode = OpCodes.Nop;
        code[77].operand = null;
        GameplayIL.Replace(code, 83, 84, new(OpCodes.Ldloca, pair),
            CodeInstruction.Call(typeof(DecorationRuntimeFastPathModule), nameof(SetWrap)));
        LoadingIL.Insert(code, 27, new(OpCodes.Ldloca, pair), new(OpCodes.Initobj, pair.LocalType));
        return code;
    }

    public static bool WrapChanged<T>(ref (T texture, TextureWrapMode u, TextureWrapMode v) last, T texture,
        TextureWrapMode u, TextureWrapMode v) where T : class
    {
        if (texture != null && ReferenceEquals(last.texture, texture) && last.u == u && last.v == v) return false;
        last = (texture, u, v);
        return true;
    }

    private static void SetWrap(Texture2D texture, TextureWrapMode u, TextureWrapMode v,
        ref (Texture2D, TextureWrapMode, TextureWrapMode) last)
    {
        if (tilingSafe && texture && !WrapChanged(ref last, texture, u, v) &&
            texture.wrapModeU == u && texture.wrapModeV == v) return;
        texture.wrapModeU = u;
        texture.wrapModeV = v;
    }

    private static void BeginMeasure(out bool __state)
    {
        measurementDepth++;
        __state = true;
    }

    private static void EndMeasure(bool __state)
    {
        if (__state) measurementDepth--;
    }

    private static bool CanReuse() => measurementDepth == 1 && textSafe && LevelLifecycle.MainThread;

    private static TextGenerator Acquire()
    {
        if (!CanReuse()) return new TextGenerator();
        if (generator == null) return generator = new TextGenerator();
        generator.Invalidate();
        PotatoStats.TextReuses++;
        return generator;
    }

    private static IEnumerable<CodeInstruction> Measure(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var ctor = AccessTools.Constructor(typeof(TextGenerator), Type.EmptyTypes);
        int i = code.FindIndex(c => c.opcode == OpCodes.Newobj && Equals(c.operand, ctor));
        if (i < 0 || code.Count(c => Equals(c.operand, ctor)) != 1 || code[i].blocks.Count != 0 || code[i].labels.Count != 0 ||
            !code.Skip(i).Any(c => c.Calls(AccessTools.Method(typeof(TextGenerator), "GetPreferredWidth"))) ||
            !code.Skip(i).Any(c => c.Calls(AccessTools.Method(typeof(TextGenerator), "GetPreferredHeight"))))
            Main.Warn("SetCollider: unexpected measurement sequence, using stock");
        else code[i] = CodeInstruction.Call(typeof(DecorationRuntimeFastPathModule), nameof(Acquire));
        return code;
    }

    private static IEnumerable<CodeInstruction> MoveTags(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        int i = code.FindIndex(c => c.Calls(lookup));
        if (i < 1 || i != code.FindLastIndex(c => c.Calls(lookup)) || code[i].blocks.Count != 0 || code[i].labels.Count != 0 ||
            !code[i-1].LoadsField(AccessTools.Field(typeof(ffxMoveDecorationsPlus), "targetTags")))
            Main.Warn("Move decorations: unexpected tag lookup, using stock");
        else code[i] = CodeInstruction.Call(typeof(DecorationRuntimeFastPathModule), nameof(Tagged));
        return code;
    }

    private static IEnumerable<scrDecoration> Tagged(scrDecorationManager manager, IEnumerable<string> tags) =>
        tagsSafe && manager?.GetType() == typeof(scrDecorationManager) && tags?.GetType() == typeof(List<string>) &&
        manager.taggedDecorations?.GetType() == typeof(Dictionary<string, List<scrDecoration>>) &&
        manager.taggedDecorations.Comparer == EqualityComparer<string>.Default
            ? OrderedTags(manager, (List<string>)tags) : manager.GetTaggedDecorations(tags);

    public static IEnumerable<scrDecoration> OrderedTags(scrDecorationManager manager, List<string> tags)
    {
        var query = lastQuery;
        if (query == null || !ReferenceEquals(query.Manager, manager) || query.Tags != tags)
            lastQuery = query = new TagQuery(manager, tags);
        return query;
    }

    private sealed class TagQuery : IEnumerable<scrDecoration>
    {
        internal readonly scrDecorationManager Manager;
        internal readonly List<string> Tags;

        internal TagQuery(scrDecorationManager manager, List<string> tags) => (Manager, Tags) = (manager, tags);

        public IEnumerator<scrDecoration> GetEnumerator()
        {
            var cursor = spareCursor ?? new TagCursor();
            spareCursor = null;
            cursor.Query = this;
            return cursor;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class TagUnion
    {
        internal readonly int Generation = LevelLifecycle.DecorationGeneration;
        internal readonly string[] Names;
        internal readonly (List<scrDecoration> Source, int Version, int End)[] Groups;
        internal scrDecoration[] Items;

        private TagUnion(List<string> tags)
        {
            Names = tags.ToArray();
            Groups = new (List<scrDecoration>, int, int)[tags.Count];
        }

        internal static TagUnion Find(TagQuery query)
        {
            var tags = query.Tags;
            if (listVersion == null || tags.Count > 128 || query.Manager.taggedDecorations.Comparer != EqualityComparer<string>.Default)
                return null;
            var cache = unions ??= new TagUnion[4];
            foreach (var entry in cache)
            {
                if (entry == null || entry.Generation != LevelLifecycle.DecorationGeneration ||
                    entry.Names.Length != tags.Count) continue;
                int i = 0;
                while (i < tags.Count && tags[i] == entry.Names[i]) i++;
                if (i == tags.Count) return entry;
            }

            var union = new TagUnion(tags);
            int total = 0;
            for (int i = 0; i < tags.Count; i++)
            {
                if (tags[i] == null) return null;
                if (!query.Manager.taggedDecorations.TryGetValue(tags[i], out var source)) continue;
                if (source == null || source.Count > 65536 - total) return null;
                total += source.Count;
                union.Groups[i] = (source, listVersion(source), 0);
            }

            // Store indices, never references, in the reusable open-addressed table.
            int size = 1;
            while (size < total * 2) size <<= 1;
            if (slots == null || slots.Length < size) slots = new int[size];
            else Array.Clear(slots, 0, size);
            using var lease = ScratchList<scrDecoration>.Rent();
            var items = lease.Value;
            for (int i = 0; i < tags.Count; i++)
            {
                ref var group = ref union.Groups[i];
                if (group.Source != null)
                    foreach (var item in group.Source)
                    {
                        // A mod subclass can implement stateful equality. Leave it to the live iterator.
                        var type = item?.GetType();
                        if (type != null && type != typeof(scrVisualDecoration) && type != typeof(scrTextDecoration) &&
                            type != typeof(scrObjectDecoration) && type != typeof(scrPrefabDecoration) &&
                            type != typeof(scrParticleDecoration) && type != typeof(scrDecoration)) return null;
                        // Keep Unity's hash and equality for distinct wrappers of the same object.
                        int slot = (item?.GetHashCode() ?? 0) & (size - 1);
                        while (slots[slot] != 0)
                        {
                            var other = items[slots[slot] - 1];
                            if (ReferenceEquals(other, item) || EqualityComparer<scrDecoration>.Default.Equals(other, item)) break;
                            slot = (slot + 1) & (size - 1);
                        }
                        if (slots[slot] != 0) continue;
                        items.Add(item);
                        slots[slot] = items.Count;
                    }
                group.End = items.Count;
            }
            union.Items = items.ToArray();
            cache[nextUnion++ & 3] = union;
            return union;
        }
    }

    private sealed class TagCursor : IEnumerator<scrDecoration>
    {
        internal TagQuery Query;
        private TagUnion union;
        private List<string>.Enumerator tags;
        private List<scrDecoration> active;
        private int version, group, index, end;
        private IEnumerator<scrDecoration> live;
        private HashSet<scrDecoration> seen;
        public scrDecoration Current => live == null ? union.Items[index - 1] : live.Current;
        object IEnumerator.Current => Current;

        public bool MoveNext()
        {
            if (active != null && listVersion(active) != version)
            {
                unions = null;
                throw new InvalidOperationException("Collection was modified; enumeration operation may not execute.");
            }
            if (index == end) return NextGroup();
            index++;
            return true;
        }

        private bool NextGroup()
        {
            if (live != null) return live.MoveNext();
            if (union == null)
            {
                PotatoStats.MoveLookups++;
                tags = Query.Tags.GetEnumerator();
                union = TagUnion.Find(Query);
            }
            active = null;
            while (tags.MoveNext())
            {
                // Resolve each tag only as it becomes active. Callbacks can replace later lists.
                bool found = Query.Manager.taggedDecorations.TryGetValue(tags.Current, out var source);
                if (union == null || union.Generation != LevelLifecycle.DecorationGeneration ||
                    union.Groups[group].Source != source || (found && (source == null || listVersion(source) != union.Groups[group].Version)))
                {
                    if (union != null && unions != null)
                        for (int i = 0; i < unions.Length; i++)
                            if (unions[i] == union) unions[i] = null;
                    live = Remaining().GetEnumerator();
                    return live.MoveNext();
                }
                var segment = union.Groups[group++];
                end = segment.End;
                if (index == end) continue;
                active = source;
                version = segment.Version;
                index++;
                return true;
            }
            return false;
        }

        private IEnumerable<scrDecoration> Remaining()
        {
            seen ??= new HashSet<scrDecoration>();
            for (int i = 0; i < index; i++) seen.Add(union.Items[i]);
            do
            {
                if (!Query.Manager.taggedDecorations.TryGetValue(tags.Current, out var matches)) continue;
                foreach (var decoration in matches)
                    if (seen.Add(decoration)) yield return decoration;
            } while (tags.MoveNext());
        }

        public void Reset() => throw new NotSupportedException();
        public void Dispose()
        {
            live?.Dispose();
            live = null;
            seen?.Clear();
            active = null;
            union = null;
            tags = default;
            Query = null;
            group = index = end = 0;
            spareCursor = this;
        }
    }

    internal static void InvalidateTags()
    {
        lastQuery = null;
        unions = null;
        InvalidateIndex();
    }

    private static void InvalidateIndex() => indexedCount = -1;

    private static void Setup(scrDecoration __instance)
    {
        if (__instance is scrObjectDecoration obj) InvalidatePolygon(obj);
        InvalidateTags();
        Dirty(__instance);
    }

    private static bool UpdateDetectors(scrDecorationManager __instance)
    {
        IdleScripts.TickParticles();
        if (!RenderGuard.Playing) return true;
        var all = __instance.allDecorations;
        if (owner != __instance || indexedCount != all.Count)
        {
            detectors.Clear();
            for (int i = 0; i < all.Count; i++)
                if (all[i].useHitbox && all[i].hitboxDetectTarget == HitboxDetectTarget.Decoration) detectors.Add(i);
            owner = __instance;
            indexedCount = all.Count;
        }
        int count = all.Count;
        for (int i = 0; i < detectors.Count; i++)
        {
            int index = detectors[i];
            all[index].CheckHitboxHit();
            // An event can reconfigure later hitboxes during the overlap callback.
            if (indexedCount == count) continue;
            for (int j = index + 1; j < count && j < all.Count; j++) all[j].CheckHitboxHit();
            break;
        }
        scrCamera.instance.lockCustomFrameUpdate = true;
        return false;
    }

    private static bool CheckHitbox(scrDecoration __instance, ContactFilter2D ___hitboxContactFilter)
    {
        if (!Gameplay) return true;
        var d = __instance;
        if (!d.useHitbox || d.hitboxDetectTarget != HitboxDetectTarget.Decoration) return false;
        using var lease = ScratchList<Collider2D>.Rent();
        d.activeCollider.Overlap(___hitboxContactFilter, lease.Value);
        var map = d.manager.hitboxCollidersToDecorations;
        foreach (var collider in lease.Value)
        {
            var other = map[collider];
            foreach (var tag in d.hitboxDecoTags)
            {
                if (!other.tags.Contains(tag)) continue;
                d.HitboxTriggerAction();
                break;
            }
        }
        return false;
    }

    private static void Dirty(scrDecoration __instance)
    {
        Wake(__instance);
        if (__instance is not scrVisualDecoration image) return;
        if (empty.Count != 0 && empty.TryGetValue(image, out var suppressed))
        {
            empty.Remove(image);
            if (suppressed) suppressed.forceRenderingOff = false;
        }
        DecoStore.ReleaseLease(image);
        StaticRenderBatchModule.BeforeImageChange(image);
        if (images.Count != 0) images.Remove(image);
    }

    private static void Move(ffxMoveDecorationsPlus __instance)
    {
        // Its tween writes the parallax fields without a setter.
        if (__instance.parallaxUsed && __instance.decManager)
            foreach (var d in __instance.decManager.GetTaggedDecorations(__instance.targetTags))
            {
                restless.Add(d);
                Wake(d);
            }
        if (!Gameplay) return;
        foreach (var tag in __instance.targetTags)
        {
            if (!movingTags.Add(tag) || __instance.decManager == null ||
                !__instance.decManager.taggedDecorations.TryGetValue(tag, out var matches)) continue;
            foreach (var d in matches) Dirty(d);
        }
    }

    private static void CameraChanged(scrDecorationManager __instance)
    {
        bool gameplay = RenderGuard.Playing && !ADOBase.isInternalLevel && !ADOBase.customLevel.isLoading;
        // Stock rewrites every row while the editor is paused, so an edit is never compared with old input.
        cursor = gameplay ? 0 : -1;
        if (!gameplay) applied = Array.Empty<Applied>();
        else
        {
            if (applied.Length != __instance.allDecorations.Count) applied = new Applied[__instance.allDecorations.Count];
            WatchCamera(ADOBase.controller.camy);
        }
        legacy = gameplay && Gameplay && ADOBase.controller.disableV15Features &&
            string.IsNullOrEmpty(ADOBase.customLevel.levelData.miscSettings.GetString("customClass"));
        if (!legacy) RestoreLegacy();
        allowStatic = gameplay && !ADOBase.controller.disableV15Features;
        if (!allowStatic)
        {
            StaticRenderBatchModule.RestoreAll();
            images.Clear();
            // The editor can change the events before the next playtest.
            if (ADOBase.isLevelEditor && classified)
            {
                classified = false;
                movingTags.Clear();
            }
            return;
        }
        if (!classified)
        {
            var level = ADOBase.customLevel;
            if (level.levelData.miscSettings.TryGet<string>("customClass", out var custom) && !string.IsNullOrEmpty(custom))
            {
                allowStatic = false;
                return;
            }
            // Compact commands don't instantiate ffxMoveDecorationsPlus or populate level.events.
            // Classify their original sources once, before any image can acquire a batch lease.
            var store = VirtualTileRuntime.Store;
            if (store != null)
                for (int i = 0; i < store.SourceCount; i++) Classify(store.Materialize(i));
            else
                foreach (var ev in level.events) Classify(ev);
            classified = true;

            static void Classify(LevelEvent ev)
            {
                if (ev?.eventType != LevelEventType.MoveDecorations) return;
                string tag = ev.GetString("tag");
                if (string.IsNullOrEmpty(tag)) movingTags.Add("NO TAG");
                else if (tag.IndexOf(' ') < 0) movingTags.Add(tag);
                else
                {
                    var tags = tag.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (tags.Length == 0) movingTags.Add("NO TAG");
                    else movingTags.UnionWith(tags);
                }
            }
        }
        var cam = ADOBase.controller.camy.camobj;
        var nextView = cam.worldToCameraMatrix;
        var nextProjection = cam.projectionMatrix;
        var rect = cam.pixelRect;
        if (cam != camera || !view.Equals(nextView) || !projection.Equals(nextProjection) || !viewport.Equals(rect))
        {
            StaticRenderBatchModule.RestoreAll();
            images.Clear();
        }
        camera = cam;
        view = nextView;
        projection = nextProjection;
        viewport = rect;
    }

    private static IEnumerable<CodeInstruction> Logic(IEnumerable<CodeInstruction> instructions)
    {
        var update = AccessTools.DeclaredMethod(typeof(scrDecoration), "LogicUpdate");
        var count = AccessTools.PropertyGetter(typeof(List<scrDecoration>), "Count");
        foreach (var code in instructions)
        {
            // Zero rows are left for the stock loop when the changed ones were already visited.
            if (code.Calls(count))
            {
                code.opcode = OpCodes.Call;
                code.operand = AccessTools.Method(typeof(DecorationRuntimeFastPathModule), nameof(VisitRows));
            }
            if (code.Calls(update))
            {
                code.opcode = OpCodes.Call;
                code.operand = AccessTools.Method(typeof(DecorationRuntimeFastPathModule), nameof(UpdateImage));
            }
            yield return code;
        }
    }

    private readonly struct ImageState
    {
        private readonly Sprite sprite;
        private readonly Material material;
        private readonly MeshRenderer renderer;
        private readonly Transform parent;
        private readonly Vector2 pivot, scale, multiplier, tile;
        private readonly float angle, start, opacity;
        private readonly Color color;
        private readonly Matrix4x4 world, meshWorld;
        private readonly int width, height;
        private readonly bool smoothing;
        private readonly FilterMode filter;
        private readonly TextureWrapMode wrapU, wrapV;

        public ImageState(scrVisualDecoration d)
        {
            sprite = d.spriteRenderer.sprite;
            renderer = d.meshRenderer;
            material = renderer.sharedMaterial;
            meshWorld = renderer.localToWorldMatrix;
            smoothing = d.smoothing;
            parent = d.pivotTrans.parent;
            pivot = d.pivotPosVec;
            scale = d.scaleVec;
            multiplier = d.trueScaleMultiplier;
            angle = d.rotAngle;
            start = d.startRot;
            opacity = d.opacity;
            color = d.color;
            tile = new Vector2(d.repeatX, d.repeatY);
            world = d.pivotTrans.localToWorldMatrix;
            var texture = sprite.texture;
            filter = texture.filterMode;
            wrapU = texture.wrapModeU;
            wrapV = texture.wrapModeV;
            width = texture.width;
            height = texture.height;
        }

        public bool Matches(scrVisualDecoration d)
        {
            if (smoothing != d.smoothing || !pivot.Equals(d.pivotPosVec) || !scale.Equals(d.scaleVec) || !multiplier.Equals(d.trueScaleMultiplier) ||
                angle != d.rotAngle || start != d.startRot || opacity != d.opacity || !color.Equals(d.color) ||
                tile.x != d.repeatX || tile.y != d.repeatY || sprite != d.spriteRenderer.sprite ||
                renderer != d.meshRenderer || material != renderer.sharedMaterial || parent != d.pivotTrans.parent ||
                !world.Equals(d.pivotTrans.localToWorldMatrix) || !d.meshRendererObj.activeSelf ||
                d.spriteRenderer.enabled || !StableMesh || renderer.HasPropertyBlock()) return false;
            var texture = sprite.texture;
            return texture && texture.width == width && texture.height == height && material.mainTexture == texture &&
                texture.filterMode == filter && texture.wrapModeU == wrapU && texture.wrapModeV == wrapV &&
                material.GetColor(ShaderPropertyIds.Color).Equals(color) && material.GetFloat(ShaderPropertyIds.Opacity) == opacity &&
                material.GetVector(ShaderPropertyIds.Tile).Equals(new Vector4(tile.x, tile.y, 0, 0));
        }

        public bool StableMesh => meshWorld.Equals(renderer.localToWorldMatrix);
    }

    private static bool Plain(scrVisualDecoration d) =>
        d.GetType() == typeof(scrVisualDecoration) && d.decType == DecorationType.Image &&
        (d.placementType == DecPlacementType.Global || d.placementType == DecPlacementType.Tile) &&
        d.parallax != null && d.parallax.multiplier_x == 0 && d.parallax.multiplier_y == 0 &&
        !d.lockScale && !d.lockRotation && !d.stickToFloor && !d.syncFloorDepth && !d.useHitbox &&
        !d.hasConditionalChange && d.followPlanet == null && d.hitEffects.Count == 0 && d.eventTweens.Count == 0 &&
        !d.parallax.enabled && !d.parallax.clampToScreen && !d.parallax.dontAlterX && !d.parallax.dontAlterY &&
        d.parallaxOffset.Equals(Vector2.zero) && d.pivotOffsetVec.Equals(Vector2.zero) && d.croppedPivotOffset.Equals(Vector2.zero) &&
        d.cfpCache is { Length: 0 } && masking(d) == MaskingType.None && blend(d) == DecorationBlendMode.None &&
        d.GetVisible() && d.spriteRenderer.sprite != null && d.meshRenderer.enabled &&
        d.meshRenderer.sharedMaterial != null && d.meshRenderer.sharedMaterial.shader == scrDecorationManager.visualDecoShader;

    internal static bool Clean(scrVisualDecoration image)
    {
        if (!allowStatic || !classified || image.tags == null || !images.TryGetValue(image, out var state) ||
            !Plain(image) || !state.Matches(image)) return false;
        foreach (var tag in image.tags)
            if (movingTags.Contains(tag)) return false;
        return true;
    }

    private static void UpdateImage(scrDecoration decoration, bool disable)
    {
        if (disable && legacy && decoration is scrVisualDecoration sprite)
        {
            if (DecoStore.Leased(sprite)) return;
            if (empty.Count != 0 && empty.ContainsKey(sprite) && sprite.GetAlpha() == 0f) return;
            UpdateRow(sprite, true);
            if (Empty(sprite.GetAlpha(), sprite.scaleVec) && !sprite.useHitbox && !sprite.stickToFloor &&
                !sprite.syncFloorDepth && !sprite.hasConditionalChange && sprite.followPlanet == null &&
                sprite.cfpCache is { Length: 0 } && sprite.hitEffects.Count == 0 &&
                masking(sprite) == MaskingType.None && blend(sprite) == DecorationBlendMode.None &&
                sprite.GetType() == typeof(scrVisualDecoration) && sprite.sourceLevelEvent != null &&
                DecoStore.Plain(sprite.sourceLevelEvent))
            {
                var r = sprite.spriteRenderer;
                if (r.enabled && !r.forceRenderingOff && r.sprite && r.maskInteraction == SpriteMaskInteraction.None &&
                    r.sharedMaterial && r.sharedMaterial.shader == scrDecorationManager.tileShader &&
                    r.color.a == sprite.GetAlpha() && !r.HasPropertyBlock())
                {
                    r.forceRenderingOff = true;
                    empty.Add(sprite, r);
                }
            }
            return;
        }
        if (!allowStatic || disable || decoration is not scrVisualDecoration image)
        {
            Dirty(decoration);
            UpdateRow(decoration, disable);
            return;
        }
        if (Clean(image))
        {
            PotatoStats.StaticDecoUpdatesSkipped++;
            return;
        }
        // Stock clears the mask texture of a hidden image every frame. It draws that texture again before showing it.
        if (shaderSafe && !image.useHitbox && !meshEnabled(image) && !image.GetVisible() && !image.spriteRenderer.enabled) return;
        Dirty(image);
        image.LogicUpdate(false);
        // A culled renderer can return before uploading its uniforms. Never mark that pass clean.
        if (!Plain(image) || !image.meshRenderer.isVisible || !image.meshRendererObj.activeSelf ||
            image.tags == null || image.sourceLevelEvent == null ||
            (image.sourceLevelEvent.TryGet<string>("components", out var extra) && !string.IsNullOrEmpty(extra))) return;
        foreach (var tag in image.tags)
            if (movingTags.Contains(tag)) return;
        images[image] = new ImageState(image);
    }

    [Flags]
    private enum Uses { None, Move = 1, Turn = 2, Zoom = 4, View = 8 }

    // What stock last applied to a native row's transforms. Only the row's own setters write those, and they store their input here too.
    private struct Applied
    {
        private scrDecoration row;
        private scrParallax parallax;
        private Vector2 position, scale, offset, multiplier, size, texture;
        private float angle, start;
        private Uses uses;
        private int camera;

        internal Applied(scrDecoration d)
        {
            row = d;
            parallax = d.parallax;
            position = d.pivotPosVec;
            scale = d.scaleVec;
            offset = d.parallaxOffset;
            multiplier = parallax.multiplier;
            size = d.trueScaleMultiplier;
            texture = d.textureScaleMultiplier;
            angle = d.rotAngle;
            start = d.startRot;
            uses = Needs(d);
            camera = cameraVersion;
        }

        // The parts of the camera that UpdatePosition reads for this row.
        private static Uses Needs(scrDecoration d) => (d.lockRotation ? Uses.Turn : 0) | (d.lockScale ? Uses.Zoom : 0) |
            (d.parallax.clampToScreen ? Uses.View : d.parallax.multiplier.Equals(Vector2.zero) ? 0 : Uses.Move);

        internal readonly bool Matches(scrDecoration d) => ReferenceEquals(row, d) && ReferenceEquals(parallax, d.parallax) &&
            position.Equals(d.pivotPosVec) && scale.Equals(d.scaleVec) && offset.Equals(d.parallaxOffset) &&
            multiplier.Equals(parallax.multiplier) && size.Equals(d.trueScaleMultiplier) &&
            texture.Equals(d.textureScaleMultiplier) && angle == d.rotAngle && start == d.startRot && uses == Needs(d);

        internal readonly bool FollowsCamera => uses != Uses.None;

        internal readonly bool Behind => camera != cameraVersion && (Changed(Uses.Move, movedAt) || Changed(Uses.Turn, turnedAt) ||
            Changed(Uses.Zoom, zoomedAt) || Changed(Uses.View, viewedAt));

        private readonly bool Changed(Uses part, int at) => (uses & part) != 0 && at > camera;

        // The rest of the transform is still in place.
        internal void Follow()
        {
            if (Behind)
            {
                bool zoomed = Changed(Uses.Zoom, zoomedAt);
                if (zoomed || Changed(Uses.Move, movedAt) || Changed(Uses.View, viewedAt)) parallax.SetTrans();
                if (Changed(Uses.Turn, turnedAt)) row.SetRotation(angle);
                if (zoomed) row.SetScale(scale);
            }
            camera = cameraVersion;
        }
    }
    private static Applied[] applied = Array.Empty<Applied>();
    private static int cursor = -1;
    private static bool positionSafe;
    private static int cameraVersion, movedAt, turnedAt, zoomedAt, viewedAt;
    private static Vector3 cameraPosition;
    private static Quaternion cameraTurn;
    private static Matrix4x4 rowView, rowProjection;
    private static Rect rowRect;

    private static void WatchCamera(scrCamera rig)
    {
        var cam = rig.camobj;
        var position = rig.transform.position;
        var turn = rig.transform.rotation;
        var nextView = cam.worldToCameraMatrix;
        var nextProjection = cam.projectionMatrix;
        var rect = cam.pixelRect;
        cameraVersion++;
        if (!cameraPosition.Equals(position)) movedAt = cameraVersion;
        if (!cameraTurn.Equals(turn)) turnedAt = cameraVersion;
        if (!rowProjection.Equals(nextProjection)) zoomedAt = cameraVersion;
        if (zoomedAt == cameraVersion || !rowView.Equals(nextView) || !rowRect.Equals(rect)) viewedAt = cameraVersion;
        cameraPosition = position;
        cameraTurn = turn;
        rowView = nextView;
        rowProjection = nextProjection;
        rowRect = rect;
    }

    // LogicUpdate without the writes that would repeat the last frame. The manager visits the rows in list order.
    private static void UpdateRow(scrDecoration d, bool disable)
    {
        int slot = cursor < 0 ? -1 : cursor++;
        if ((uint)slot >= (uint)applied.Length || !positionSafe || d.useHitbox || d.stickToFloor ||
            d.followPlanet is not null || !d.parallax || d.parallax.dontAlterX || d.parallax.dontAlterY)
        {
            d.LogicUpdate(disable);
            return;
        }
        if (d.GetVisible())
        {
            ref var last = ref applied[slot];
            if (last.Matches(d)) last.Follow();
            else
            {
                d.UpdatePosition();
                last = new Applied(d);
            }
        }
        // Without its mesh, a legacy image has nothing left to switch off.
        if (!disable || !shaderSafe || d is not scrVisualDecoration image || meshEnabled(image)) d.UpdateShader(disable);
    }

    // Charts without V15 features draw no mesh, so a row that nobody changed and no camera moves needs no visit.
    // Every setter wakes its row. Followed rows are visited when the camera changes, polled ones when their tile fades in.
    private enum Visit : byte { Asleep, Followed, Polled, Always }
    private sealed class SameRow : IEqualityComparer<scrDecoration>
    {
        public bool Equals(scrDecoration a, scrDecoration b) => ReferenceEquals(a, b);
        public int GetHashCode(scrDecoration d) => RuntimeHelpers.GetHashCode(d);
    }
    private static readonly Dictionary<scrDecoration, int> rowOf = new(new SameRow());
    private static readonly HashSet<scrDecoration> restless = new();
    private static readonly List<int> queue = new(), active = new();
    private static Visit[] visits = Array.Empty<Visit>();
    private static bool[] woken = Array.Empty<bool>(), listed = Array.Empty<bool>();
    private static List<scrDecoration> rowList;
    private static int rowVersion, audit;
    private static bool visiting;
    // The rows visited in the last LateUpdate, by list index. Null when it visited all of them.
    internal static List<int> Visited { get; private set; }
    private static readonly List<int> visited = new();
    private static readonly Action<scrDecoration> clamp =
        AccessTools.MethodDelegate<Action<scrDecoration>>(AccessTools.DeclaredMethod(typeof(scrDecoration), "UpdateScreenClamp"));

    private static void StopRows()
    {
        rowList = null;
        Visited = null;
        rowOf.Clear();
        queue.Clear();
        active.Clear();
    }

    internal static void Wake(scrDecoration __instance)
    {
        if (rowList == null || visiting || !rowOf.TryGetValue(__instance, out int i)) return;
        Enqueue(i);
    }

    private static void Enqueue(int i)
    {
        if (woken[i]) return;
        woken[i] = true;
        queue.Add(i);
    }

    // A move that LateUpdate applies once if the row shows. Particles and planets emit from their transform before that.
    internal static bool Defer(scrDecoration d, Vector2 position, Vector2 pivot, Vector2 scale, float angle)
    {
        if (rowList == null || !RenderGuard.Playing || d.useHitbox || d.stickToFloor || !pivot.Equals(d.pivotOffsetVec) ||
            !(d.GetType() == typeof(scrVisualDecoration) ||
                d is scrObjectDecoration { objectType: ObjectDecorationType.Floor } && d.GetType() == typeof(scrObjectDecoration)) ||
            !d.parallax || !rowOf.ContainsKey(d)) return false;
        d.pivotPosVec = position;
        d.scaleVec = scale;
        d.rotAngle = angle;
        clamp(d);
        Dirty(d);
        return true;
    }

    // Returns how many rows the stock loop still has to visit.
    private static int VisitRows(List<scrDecoration> all)
    {
        if (cursor != 0 || !positionSafe || !shaderSafe || listVersion == null || !ADOBase.controller.disableV15Features ||
            !RenderGuard.StockPlay())
        {
            StopRows();
            return all.Count;
        }
        if (rowList != all || rowVersion != listVersion(all))
        {
            StopRows();
            rowList = all;
            rowVersion = listVersion(all);
            visits = new Visit[all.Count];
            woken = new bool[all.Count];
            listed = new bool[all.Count];
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i] is not null) rowOf[all[i]] = i;
                Enqueue(i);
            }
        }
        // Another mod can write a field without its setter. This finds it within a second or so.
        for (int i = 0; i < 4 && all.Count != 0; i++) Enqueue(audit++ % all.Count);
        visited.Clear();
        Visited = visited;
        visiting = true;
        try
        {
            int kept = 0;
            for (int n = 0; n < active.Count; n++)
            {
                int i = active[n];
                bool due = visits[i] switch
                {
                    Visit.Followed => applied[i].Behind,
                    Visit.Polled => all[i].GetVisible(),
                    Visit.Asleep => false,
                    _ => true
                };
                if (due && !woken[i]) VisitRow(all[i], i);
                if (visits[i] == Visit.Asleep && !woken[i]) listed[i] = false;
                else active[kept++] = i;
            }
            active.RemoveRange(kept, active.Count - kept);
            foreach (int i in queue)
            {
                woken[i] = false;
                VisitRow(all[i], i);
                if (visits[i] == Visit.Asleep || listed[i]) continue;
                listed[i] = true;
                active.Add(i);
            }
            queue.Clear();
        }
        finally { visiting = false; }
        return 0;
    }

    private static void VisitRow(scrDecoration d, int i)
    {
        visited.Add(i);
        visits[i] = Visit.Asleep;
        if (!d) return;
        cursor = i;
        if (legacy) UpdateImage(d, true);
        else UpdateRow(d, true);
        var type = d.GetType();
        if (d.useHitbox || d.stickToFloor || d.followPlanet is not null || !d.parallax || d.parallax.dontAlterX || d.parallax.dontAlterY ||
            type != typeof(scrVisualDecoration) && type != typeof(scrObjectDecoration) && type != typeof(scrTextDecoration) &&
            type != typeof(scrParticleDecoration) || restless.Contains(d)) visits[i] = Visit.Always;
        else if (d.GetVisible())
        {
            if (applied[i].FollowsCamera) visits[i] = Visit.Followed;
        }
        // A tween can raise the opacity of its tile directly.
        else if (d is scrObjectDecoration) visits[i] = Visit.Polled;
    }

    internal static bool Empty(float alpha, Vector2 scale) => alpha == 0 || scale.x == 0 || scale.y == 0;

    private static void RestoreLegacy()
    {
        legacy = false;
        foreach (var r in empty.Values) if (r) r.forceRenderingOff = false;
        empty.Clear();
        DecoStore.ReleaseLeases();
    }

    private static bool Shader(scrVisualDecoration __instance, bool disable)
    {
        if (!disable && RenderGuard.Playing && Clean(__instance)) return false;
        Dirty(__instance);
        return true;
    }

    private static bool TextEffect(ffxSetTextPlus __instance)
    {
        if (!Gameplay) return true;
        if (ADOBase.controller.visualQuality == VisualQuality.Low && (ADOBase.isOfficialLevel || Persistence.forceVisualSettings))
            return false;
        __instance.AdjustDurationForHardbake();
        foreach (var text in __instance.decManager.GetTaggedDecorations<scrTextDecoration>(__instance.targetTags))
            text.SetText(__instance.targetString);
        return false;
    }

    private static bool Text(scrTextDecoration __instance, string newText)
    {
        if (!Gameplay || __instance.useHitbox || (__instance.editorCollider && __instance.editorCollider.isActiveAndEnabled) ||
            (__instance.selectionBordersObject && __instance.selectionBordersObject.activeInHierarchy)) return true;
        __instance.text.text = newText;
        return false;
    }

    private static bool Renderer(scrParticleDecoration __instance, ref ParticleSystemRenderer __result)
    {
        if (!RenderGuard.Playing || __instance.isPreview) return true;
        var ps = __instance.particleSystem;
        if (!particleRenderers.TryGetValue(ps, out __result) || !__result)
            particleRenderers[ps] = __result = ps.GetComponent<ParticleSystemRenderer>();
        return false;
    }

    private static void Shape(ParticleSystem ps, Vector3 scale)
    {
        var shape = ps.shape;
        if (!shape.scale.Equals(scale)) shape.scale = scale;
    }

    private static bool Scale(scrParticleDecoration __instance, Vector2 scale)
    {
        if (!Gameplay || __instance.isPreview) return true;
        __instance.scaleVec = scale;
        Shape(__instance.particleSystem, scale);
        __instance.scale = scale;
        var effective = Vector3.one * __instance.camScaleMultiplier;
        if (!__instance.particleTransform.localScale.Equals(effective)) __instance.particleTransform.localScale = effective;
        return false;
    }

    internal static bool Particle(scrParticleDecoration __instance)
    {
        if (!RenderGuard.Playing || __instance.isPreview) return true;
        if (ADOBase.isLevelEditor && __instance.gizmo && __instance.gizmo.activeSelf) __instance.gizmo.SetActive(false);
        var ps = __instance.particleSystem;
        if (__instance.atStart)
        {
            if (__instance.autoPlay && !ADOBase.controller.paused) ps.Play();
            __instance.autoPlay = false;
        }
        Shape(ps, __instance.scale);
        var main = ps.main;
        float speed = __instance.simulationSpeed * ADOBase.conductor.song.pitch;
        if (main.simulationSpeed != speed) main.simulationSpeed = speed;
        return false;
    }

    private sealed class Gradients
    {
        public readonly Gradient First = new(), Second = new();
        public readonly GradientColorKey[] Colors;
        public readonly GradientAlphaKey[] Alpha = new GradientAlphaKey[2];
        public Gradients(int count) => Colors = new GradientColorKey[count];

        public void Set(Gradient gradient, Color color, float alpha)
        {
            Colors[0] = new GradientColorKey(color, 0f);
            Colors[1] = new GradientColorKey(color * new Color(0.6f, 0.6f, 0.6f), 1f);
            Alpha[0] = new GradientAlphaKey(alpha, 0f);
            Alpha[1] = new GradientAlphaKey(0f, 1f);
            gradient.SetKeys(Colors, Alpha);
        }
    }

    private static Gradients Buffers(ParticleSystem ps, int count)
    {
        if (!gradients.TryGetValue(ps, out var data) || data.Colors.Length != count)
            gradients[ps] = data = new Gradients(count);
        return data;
    }

    private static bool Tail(PlanetRenderer __instance, Color color)
    {
        if (!Gameplay) return true;
        if (__instance.sprite != null)
        {
            ParticleColor(__instance, __instance.tailParticles, color, color * new Color(0.5f, 0.5f, 0.5f));
            __instance.SetExplosionColor(color);
        }
        return false;
    }

    private static bool Explosion(PlanetRenderer __instance, Color color, Color color2)
    {
        if (!Gameplay) return true;
        var ps = __instance.deathExplosion;
        var data = Buffers(ps, 3);
        data.Colors[0] = new GradientColorKey(color, 0f);
        data.Colors[1] = new GradientColorKey(color, 0.5f);
        data.Colors[2] = new GradientColorKey(color2 != Color.clear ? color2 : color, 1f);
        data.Alpha[0] = new GradientAlphaKey(1f, 0f);
        data.Alpha[1] = new GradientAlphaKey(1f, 1f);
        data.First.SetKeys(data.Colors, data.Alpha);
        data.First.mode = GradientMode.Fixed;
        var main = ps.main;
        main.startColor = new ParticleSystem.MinMaxGradient(data.First) { mode = ParticleSystemGradientMode.RandomColor };
        return false;
    }

    private static bool ParticleColor(PlanetRenderer __instance, ParticleSystem particleSystem, Color baseColor, Color startColor)
    {
        if (!Gameplay) return true;
        var main = particleSystem.main;
        main.startColor = new ParticleSystem.MinMaxGradient(startColor);
        var data = Buffers(particleSystem, 2);
        data.Set(data.First, baseColor, 0.4f);
        bool coop = particleSystem == __instance.tailParticlesCoop;
        if (!coop) data.Set(data.Second, Color.Lerp(baseColor, Color.black, 0.4f), 0.6f);
        var lifetime = particleSystem.colorOverLifetime;
        lifetime.color = new ParticleSystem.MinMaxGradient(data.First, coop ? data.First : data.Second)
            { mode = ParticleSystemGradientMode.TwoGradients };
        return false;
    }

    private static IEnumerable<CodeInstruction> Background(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var code = new List<CodeInstruction>(instructions);
        var size = AccessTools.PropertySetter(typeof(SpriteRenderer), "size");
        var mode = AccessTools.Field(typeof(scrCustomBackgroundSprite), "tiled");
        int first = code.FindIndex(c => c.Calls(size));
        int after = code.FindLastIndex(c => c.Calls(size)) + 1;
        int start = first > 0 ? code.FindLastIndex(first, c => c.LoadsField(mode)) - 1 : -1;
        if (start < 0 || code[start].opcode != OpCodes.Ldarg_0 || code[first - 1].opcode != OpCodes.Ldloc_2 ||
            after <= first || after + 1 >= code.Count || !code[after + 1].LoadsField(AccessTools.Field(typeof(scrCustomBackgroundSprite), "looping")))
            throw new InvalidOperationException("Unexpected background layout IL");
        var skip = generator.DefineLabel();
        code[after].labels.Add(skip);
        // Both the tiled size calculation and the wrap/rotation loop still run every frame.
        code.InsertRange(start, new[]
        {
            new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code[start]),
            code[first - 1].Clone(),
            CodeInstruction.Call(typeof(DecorationRuntimeFastPathModule), nameof(LayoutChanged)),
            new CodeInstruction(OpCodes.Brfalse, skip)
        });
        return code;
    }

    private static void InvalidateLayout() => background = null;

    private static bool LayoutChanged(scrCustomBackgroundSprite bg, Vector2 screen)
    {
        if (!Gameplay || ADOBase.isInternalLevel || bg.loopSprites.Length > loops.Length ||
            bg.loopCoords.Length < bg.loopSprites.Length) return true;
        var sprite = bg.displayedSprite.sprite;
        var scale = bg.transform.localScale;
        bool unchanged = background == bg && sprite == backgroundSprite && screenSize.Equals(screen) &&
            backgroundScale.Equals(scale) && textureScale.Equals(bg.textureScaleMultiplier) &&
            imageSize.Equals(bg.imgSize) && tiled == bg.tiled && looping == bg.looping && fitScreen == bg.fitScreen &&
            loopCount == bg.loopSprites.Length;
        for (int i = 0; unchanged && i < loopCount; i++)
            unchanged = ReferenceEquals(loops[i], bg.loopSprites[i]) && coords[i].Equals(bg.loopCoords[i]);
        if (unchanged) return false;
        loopCount = bg.loopSprites.Length;
        Array.Copy(bg.loopSprites, loops, loopCount);
        Array.Copy(bg.loopCoords, coords, loopCount);
        background = bg;
        backgroundSprite = sprite;
        backgroundScale = scale;
        screenSize = screen;
        imageSize = bg.imgSize;
        textureScale = bg.textureScaleMultiplier;
        tiled = bg.tiled;
        looping = bg.looping;
        fitScreen = bg.fitScreen;
        return true;
    }
}
