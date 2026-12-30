using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;
using static Potato.GameplayIL;

namespace Potato;

public sealed class HoldRendererDirtyCacheModule : IPotatoModule
{
    public string Id => nameof(HoldRendererDirtyCacheModule);
    public bool IsEnabled(PotatoSettings settings) => settings.HoldRendererDirtyCache;

    private static readonly AccessTools.FieldRef<scrHoldRenderer, scrFloor> Head =
        AccessTools.FieldRefAccess<scrHoldRenderer, scrFloor>("headFloor");
    private static readonly AccessTools.FieldRef<scrHoldRenderer, scrFloor> Tail =
        AccessTools.FieldRefAccess<scrHoldRenderer, scrFloor>("tailFloor");
    private static readonly AccessTools.FieldRef<scrHoldRenderer, float> Extension =
        AccessTools.FieldRefAccess<scrHoldRenderer, float>("extendAlp");
    private static readonly AccessTools.FieldRef<scrHoldRenderer, LineRenderer> EndCircle =
        AccessTools.FieldRefAccess<scrHoldRenderer, LineRenderer>("endCircle");
    private static readonly AccessTools.FieldRef<scrLevelMaker, List<GameObject>> HoldObjects =
        AccessTools.FieldRefAccess<scrLevelMaker, List<GameObject>>("holdGOs");
    private static readonly AccessTools.FieldRef<scrLevelMaker, Material> SharedHoldMat =
        AccessTools.FieldRefAccess<scrLevelMaker, Material>("holdMaterial");

    private sealed class State
    {
        internal Mesh mesh;
        internal MeshRenderer renderer;
        internal Material material;
        internal scrFloor head, start, tail;
        internal Transform headAt, startAt, tailAt;
        private FloorRenderer headSkin, tailSkin;
        private Transform headSkinAt, tailSkinAt;
        internal bool geometry, color, fill, enabledKnown, enabled;
        internal Vector3 a, b, c, end;
        internal float widthA, widthC, tileSize, startScale, endScale, startSize, endSize;
        internal double angle;
        internal Color tint;
        internal float completion, startAlpha, endAlpha;
        internal Vector3[] circle;

        internal float HeadWidth(scrFloor h) => Width(ref headSkin, ref headSkinAt, h.floorRenderer);
        internal float TailWidth(scrFloor t) => Width(ref tailSkin, ref tailSkinAt, t.floorRenderer);

        private static float Width(ref FloorRenderer known, ref Transform at, FloorRenderer skin)
        {
            if (!ReferenceEquals(known, skin)) (known, at) = (skin, skin.transform);
            return at.localScale.x;
        }

        internal void Invalidate() => geometry = color = fill = enabledKnown = false;

        internal void Bind(scrHoldRenderer hold, scrFloor h, scrFloor t)
        {
            var r = hold.m_meshRenderer;
            if (!ReferenceEquals(renderer, r) || !material || !ReferenceEquals(material, r.sharedMaterial))
            {
                Invalidate();
                renderer = r;
                material = r.material;
            }
            if (ReferenceEquals(head, h) && ReferenceEquals(start, hold.startFloor) &&
                ReferenceEquals(tail, t) && ReferenceEquals(mesh, hold.m_mesh)) return;
            Invalidate();
            (headAt, startAt, tailAt) = (h.transform, hold.startFloor.transform, t.transform);
            head = h;
            start = hold.startFloor;
            tail = t;
            mesh = hold.m_mesh;
        }
    }

    private static ConditionalWeakTable<scrHoldRenderer, State> cache = new();
    private static readonly Dictionary<int, Topology> topologies = new();
    private static int cachedSegments;
    private static bool topologySafe, meshSafe;
    [ThreadStatic] private static scrHoldRenderer frameColor;
    [ThreadStatic] private static State frameState;
    public void OnResetCaches()
    {
        cache = new();
        topologies.Clear();
        cachedSegments = 0;
        topologySafe = false;
        frameColor = null;
        frameState = null;
        CheckMesh();
    }

    private static void CheckMesh() => meshSafe = RenderGuard.Exclusive(Method<scrHoldRenderer>("UpdateMesh"));

    public void Apply(Harmony harmony, PotatoContext ctx)
    {
        static HarmonyMethod Patch(string name) => new(typeof(HoldRendererDirtyCacheModule), name);
        harmony.Patch(Method<scrHoldRenderer>("Update"), transpiler: Patch(nameof(Frame)));
        harmony.Patch(Method<scrLevelMaker>("DrawHolds", typeof(bool)), prefix: Patch(nameof(BeforeDrawHolds)));
        harmony.Patch(Method<scrHoldRenderer>("CreateMesh"), prefix: Patch(nameof(Invalidate)), transpiler: Patch(nameof(Create)));
        harmony.Patch(Method<scrHoldRenderer>("UpdateMesh"), prefix: Patch(nameof(Geometry)));
        harmony.Patch(Method<scrHoldRenderer>("UpdateColor", typeof(Color), typeof(float)), transpiler: Patch(nameof(ColorBody)));
        harmony.Patch(Method<scrHoldRenderer>("DrawEndCircle", typeof(Color), typeof(float)), prefix: Patch(nameof(Circle)));
        CheckMesh();
    }

    private static void Invalidate(scrHoldRenderer __instance)
    {
        if (cache.TryGetValue(__instance, out var state)) state.Invalidate();
    }

    private static void CheckTopology() => topologySafe =
        RenderGuard.Exclusive(Method<scrHoldRenderer>("CreateMesh")) &&
        RenderGuard.Exclusive(Method<scrLevelMaker>("DrawHolds", typeof(bool)));

    private static void BeforeDrawHolds(scrLevelMaker __instance)
    {
        CheckTopology();
        if (!VirtualTileRuntime.Live && __instance)
            ReleaseHolds(HoldObjects(__instance), SharedHoldMat(__instance));
    }

    internal static void ReleaseHolds(List<GameObject> holdGos, Material sharedHoldMat)
    {
        if (holdGos == null || holdGos.Count == 0) return;
        for (int i = 0; i < holdGos.Count; i++)
        {
            var go = holdGos[i];
            if (!go) continue;
            var hold = go.GetComponent<scrHoldRenderer>();
            if (!hold) continue;
            if (hold.m_mesh) { UnityEngine.Object.Destroy(hold.m_mesh); hold.m_mesh = null; }
            if (hold.m_meshRenderer && hold.m_meshRenderer.sharedMaterial is { } mat && mat && mat != sharedHoldMat)
            {
                hold.m_meshRenderer.sharedMaterial = null;
                UnityEngine.Object.Destroy(mat);
            }
            var circle = EndCircle(hold);
            if (circle && circle.sharedMaterial is { } lineMat && lineMat)
            {
                circle.sharedMaterial = null;
                UnityEngine.Object.Destroy(lineMat);
            }
        }
    }

    public sealed class Topology
    {
        private readonly Vector3[] vertices;
        private readonly Vector2[] uv, uv2;
        private readonly int[] triangles;

        internal Topology(int segments)
        {
            int count = 2 + 2 * segments;
            vertices = new Vector3[count];
            uv = new Vector2[count];
            uv2 = new Vector2[count];
            triangles = new int[6 * segments];
            for (int i = 0; i <= segments; ++i)
            {
                int v = 2 * i;
                float y = i / 100f;
                uv[v] = new Vector2(0f, y);
                uv[v + 1] = new Vector2(1f, y);
                uv2[v].x = v;
                uv2[v + 1].x = v + 1;
                if (i == segments) break;
                int t = i * 6;
                triangles[t] = v;
                triangles[t + 1] = triangles[t + 4] = v + 1;
                triangles[t + 2] = triangles[t + 3] = v + 2;
                triangles[t + 5] = v + 3;
            }
        }

        internal void Upload(Mesh mesh)
        {
            mesh.SetVertices(vertices);
            mesh.SetUVs(0, uv);
            mesh.SetUVs(1, uv2);
            mesh.SetTriangles(triangles, 0);
        }
    }

    public static Topology GetTopology(int segments)
    {
        if ((uint)segments > 32768) throw new ArgumentOutOfRangeException(nameof(segments));
        if (topologies.TryGetValue(segments, out var topology)) return topology;
        // Bound both the number of tiny entries and the combined array payload (~2.5 MiB).
        if (topologies.Count == 128 || segments > 32768 - cachedSegments)
        {
            topologies.Clear();
            cachedSegments = 0;
        }
        topologies.Add(segments, topology = new Topology(segments));
        cachedSegments += segments;
        return topology;
    }

    private static bool UploadTopology(scrHoldRenderer hold, int segments)
    {
        if (!topologySafe || (uint)segments > 32768) return false;
        GetTopology(segments).Upload(hold.m_mesh);
        return true;
    }

    private static IEnumerable<CodeInstruction> Create(IEnumerable<CodeInstruction> instructions, ILGenerator generator, MethodBase original)
    {
        var c = new List<CodeInstruction>(instructions);
        if (LoadingIL.Verified(original, c, 0x3B4700AF))
        {
            // Read the final segment count, after all angle, midspin and added-loop adjustments.
            var uploaded = generator.DefineLabel();
            c[400].labels.Add(uploaded);
            LoadingIL.Insert(c, 218, new(OpCodes.Ldarg_0), c[219].Clone(),
                Call<HoldRendererDirtyCacheModule>(nameof(UploadTopology)), new(OpCodes.Brtrue, uploaded));
        }
        PropertyIds(c, 13);
        int v = c.FindIndex(i => i.Calls(AccessTools.PropertyGetter(typeof(Mesh), "vertices")));
        Require(v >= 0 && c[v + 1].opcode == OpCodes.Ldlen && c[v + 2].opcode == OpCodes.Conv_I4, "mesh vertices");
        Replace(c, v, v + 3, new CodeInstruction(OpCodes.Callvirt, AccessTools.PropertyGetter(typeof(Mesh), "vertexCount")));
        var material = generator.DeclareLocal(typeof(Material));
        var getter = AccessTools.PropertyGetter(typeof(Renderer), "material");
        int calls = 0;
        for (int i = 2; i < c.Count; i++)
        {
            if (!c[i].Calls(getter)) continue;
            Require(c[i - 1].LoadsField(AccessTools.Field(typeof(scrHoldRenderer), "m_meshRenderer")) &&
                    c[i - 2].IsLdarg(0), "hold material");
            if (++calls == 1)
            {
                c.Insert(++i, new(OpCodes.Dup));
                c.Insert(++i, new(OpCodes.Stloc, material));
            }
            else
            {
                Replace(c, i - 2, i + 1, new CodeInstruction(OpCodes.Ldloc, material));
                i -= 2;
            }
        }
        Require(calls == 13, "hold initialization");
        return c;
    }

    public static unsafe bool SameBits(float a, float b) => *(int*)&a == *(int*)&b;
    private static bool Same(Vector3 a, Vector3 b) => SameBits(a.x,b.x) && SameBits(a.y,b.y) && SameBits(a.z,b.z);
    internal static bool Same(Color a, Color b) => SameBits(a.r,b.r) && SameBits(a.g,b.g) && SameBits(a.b,b.b) && SameBits(a.a,b.a);

    private static bool Geometry(scrHoldRenderer __instance)
    {
        var hold = __instance;
        frameState = null;
        var tail = Tail(hold);
        if (!hold.m_mesh || !hold.m_meshRenderer || !tail) return false;
        var head = Head(hold);
        var start = hold.startFloor;
        var s = cache.GetOrCreateValue(hold);
        s.Bind(hold, head, tail);
        float size = scrController.instance.tileSize;
        Vector3 a = s.headAt.position, b = s.startAt.position, c = s.tailAt.position;
        float left = s.HeadWidth(head), right = s.TailWidth(tail);
        bool boundsDirty = !s.geometry || !Same(s.a, a) || !Same(s.b, b) || !Same(s.c, c);
        if (!boundsDirty && SameBits(s.widthA, left) && SameBits(s.widthC, right) && SameBits(s.tileSize, size) &&
            SameBits(s.startScale, start.radiusScale) && SameBits(s.endScale, tail.radiusScale) &&
            BitConverter.DoubleToInt64Bits(s.angle) == BitConverter.DoubleToInt64Bits(start.exitangle))
        {
            frameState = s;
            return false;
        }
        bool valid = s.geometry;
        s.geometry = false;
        var offset = size * tail.radiusScale * new Vector3(Mathf.Sin((float)start.exitangle), Mathf.Cos((float)start.exitangle), 0f);
        var end = c + offset * -1f;
        float startSize = size * start.radiusScale, endSize = size * tail.radiusScale;
        if (!valid || !SameBits(s.startSize, startSize)) s.material.SetFloat(ShaderPropertyIds.StartTileSize, startSize);
        if (!valid || !SameBits(s.endSize, endSize)) s.material.SetFloat(ShaderPropertyIds.EndTileSize, endSize);
        if (!valid || !Same(s.b, b)) s.material.SetVector(ShaderPropertyIds.StartPosition, b);
        if (!valid || !Same(s.end, end)) s.material.SetVector(ShaderPropertyIds.EndPosition, end);
        if (!valid || !SameBits(s.widthA, left)) s.material.SetFloat(ShaderPropertyIds.StartWidth, left);
        if (!valid || !SameBits(s.widthC, right)) s.material.SetFloat(ShaderPropertyIds.EndWidth, right);
        if (boundsDirty)
        {
            var bounds = new Bounds((a + c) / 2f, Vector3.one);
            bounds.Encapsulate(a);
            bounds.Encapsulate(b);
            bounds.Encapsulate(c);
            bounds.size += Vector3.one * 5f;
            hold.meshBounds = bounds;
            hold.m_mesh.bounds = bounds;
        }
        s.a = a; s.b = b; s.c = c;
        s.startSize = startSize; s.endSize = endSize; s.end = end;
        s.widthA = left; s.widthC = right;
        s.tileSize = size; s.startScale = start.radiusScale; s.endScale = tail.radiusScale;
        s.angle = start.exitangle;
        s.geometry = true;
        frameState = s;
        return false;
    }

    // Mark only the two calls following UpdateMesh. Planet contacts must read fresh widths.
    private static IEnumerable<CodeInstruction> Frame(IEnumerable<CodeInstruction> instructions)
    {
        int marked = 0;
        foreach (var op in instructions)
        {
            if (op.operand is MethodInfo m && m.DeclaringType == typeof(scrHoldRenderer) && m.Name == "UpdateColor")
            {
                yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(op);
                yield return new CodeInstruction(OpCodes.Stsfld, AccessTools.Field(typeof(HoldRendererDirtyCacheModule), nameof(frameColor)));
                ++marked;
            }
            yield return op;
        }
        Require(marked == 2, "hold UpdateColor");
    }

    private static IEnumerable<CodeInstruction> ColorBody(IEnumerable<CodeInstruction> instructions)
    {
        var c = new List<CodeInstruction>(instructions);
        int timing = c.FindIndex(i => i.LoadsField(AccessTools.Field(typeof(scrFloor), "showHoldTiming"))) - 2;
        Require(timing > 0 && c[timing].IsLdarg(0) && c[timing + 1].LoadsField(AccessTools.Field(typeof(scrHoldRenderer), "startFloor"))
            && c[timing + 3].opcode == OpCodes.Brfalse, "hold timing");
        Replace(c, 0, timing, new(OpCodes.Ldarg_0), new(OpCodes.Ldarg_1), new(OpCodes.Ldarg_2),
            Call<HoldRendererDirtyCacheModule>(nameof(UploadColor)), new(OpCodes.Brfalse, c[timing + 3].operand));
        return c;
    }

    private static bool UploadColor(scrHoldRenderer hold, Color tint, float completion)
    {
        bool fromUpdate = ReferenceEquals(hold, frameColor);
        frameColor = null;
        // UpdateMesh bound this hold a moment ago.
        var s = fromUpdate && meshSafe ? frameState : null;
        frameState = null;
        bool bound = s != null && ReferenceEquals(s.mesh, hold.m_mesh);
        if (!bound) s = cache.GetOrCreateValue(hold);
        if (!fromUpdate) s.Invalidate();
        var tail = Tail(hold);
        if (!bound && (!hold.m_mesh || !hold.m_meshRenderer || !tail)) return false;
        var head = Head(hold);
        var start = hold.startFloor;
        if (!bound) s.Bind(hold, head, tail);
        float left = s.geometry ? s.widthA : s.HeadWidth(head);
        float right = s.geometry ? s.widthC : s.TailWidth(tail);
        bool visible = !((head.opacity <= 0f || left <= 0f) && (tail.opacity <= 0f || right <= 0f));
        if (!s.enabledKnown || s.enabled != visible)
        {
            s.renderer.enabled = visible;
            s.enabled = visible;
            s.enabledKnown = true;
        }
        if (!visible) return false;
        if (tint != Color.clear)
        {
            if (!s.fill || !Same(s.tint, tint)) s.material.SetColor(ShaderPropertyIds.FillColor, tint);
            s.fill = true;
            s.tint = hold.touchColor = tint;
        }
        float ext = Extension(hold);
        float a = head.opacity * start.holdOpacity * ext;
        float b = (tail.freeroam ? tail.freeroamFloors[0] : tail).opacity * start.holdOpacity * ext;
        if (!s.color || !SameBits(s.completion, completion)) s.material.SetFloat(ShaderPropertyIds.Completion, completion);
        if (!s.color || !SameBits(s.startAlpha, a)) s.material.SetFloat(ShaderPropertyIds.StartAlpha, a);
        if (!s.color || !SameBits(s.endAlpha, b)) s.material.SetFloat(ShaderPropertyIds.EndAlpha, b);
        s.completion = completion; s.startAlpha = a; s.endAlpha = b;
        s.color = true;
        return true;
    }

    private static readonly float[] sines = new float[33], cosines = new float[33];

    private static bool Circle(scrHoldRenderer __instance, Color __0, float __1,
        LineRenderer ___endCircle, scrFloor ___tailFloor, ref float ___ang)
    {
        if (RDC.hideTaroGimmicks) return false;
        if (___endCircle.positionCount != 33) return true;
        ___endCircle.enabled = true;
        ___endCircle.startColor = __0;
        ___endCircle.endColor = __0;
        var points = cache.GetOrCreateValue(__instance).circle ??= new Vector3[33];
        var center = ___tailFloor.transform.position;
        if (cosines[0] == 0)
            for (int i = 0; i < points.Length; ++i)
            {
                float angle = (float)i / 32f * Mathf.PI * 2f;
                sines[i] = Mathf.Sin(angle);
                cosines[i] = Mathf.Cos(angle);
            }
        ___ang = Mathf.PI * 2f;
        Vector3 up = __1 * Vector3.up, right = __1 * Vector3.right;
        for (int i = 0; i < points.Length; ++i) points[i] = center + up * sines[i] + right * cosines[i];
        ___endCircle.SetPositions(points);
        return false;
    }
}
