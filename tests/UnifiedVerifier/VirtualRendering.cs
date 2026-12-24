using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Serialization;
using HarmonyLib;
using Potato;
using UnityEngine;

internal static class VerifyRendering
{
    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static readonly Bounds Tile = new(new Vector3(.12f, .05f, 0), new Vector3(.017f, .017f, 0));

    private static void Leaf(int first, int end, out Bounds swept, out double earliest, out double latest)
    {
        Check(first % 256 == 0 && end > first && end - first <= 256, "Leaf range");
        swept = first >= 4000000 ? new Bounds(new Vector3(2, 2, 0), Vector3.one) : Tile;
        earliest = first >= 2060000 ? 8 : 0;
        latest = 10;
    }

    private static void Query(BoundsHierarchy tree, OverdrawBudgetGrid grid)
    {
        grid.Reset();
        tree.Begin(Matrix4x4.identity, 4, 1000000, 2);
        while (tree.Next(out int id, out bool priority))
        {
            Check(priority ? id == 1000000 || id == 6770912 : id != 1000000 && id / 256 * 256 < 2060000, "Priority or time");
            Check(tree.Frustum.Project(Tile, out var rect), "Projection");
            grid.Admit(rect, priority);
        }
        Check(tree.LodEngaged && tree.NodesVisited <= 4096 && tree.Samples == 8192, "Traversal budget");
        Check(grid.BodiesSubmitted == 10 && grid.BodiesCulledByOverdraw == 8182, "Bin budget");
    }

    internal static void Run()
    {
        Offsets();
        EditorPaths();
        using (var dense = VirtualFixture.Tiny(new float[5317]))
        {
            int index = 0;
            foreach (var type in new[] { ADOFAI.LevelEventType.MoveTrack, ADOFAI.LevelEventType.RecolorTrack })
                dense.Add(VirtualFixture.Event(0, type, new() {
                    ["startTile"] = Tuple.Create(0, TileRelativeTo.Start), ["endTile"] = Tuple.Create(0, TileRelativeTo.End),
                    ["positionOffset"] = new Vector2(2, 4), ["trackColor"] = "00ff00",
                    ["secondaryTrackColor"] = "00ff00", ["trackGlowIntensity"] = 100f,
                    ["trackColorType"] = TrackColorType.Single, ["duration"] = 1f, ["ease"] = DG.Tweening.Ease.Linear
                }), index++);
            VirtualFixture.Build(dense);
            dense.Seek(0, 0, new VirtualFixture());
            dense.Advance(1, new VirtualFixture());
            var all = new BoundsHierarchy(dense.Count, Leaf) { FullDetail = dense.AnimatedTrack };
            all.Begin(Matrix4x4.identity, 4, 0);
            var seen = new HashSet<int>();
            while (all.Next(out int id, out _))
            {
                dense.Eval(id, 1, out var pose);
                dense.Read(id, out var floor);
                Check(seen.Add(id) && Math.Abs(pose.Position.y - floor.StartPos.y - 4) < .001f &&
                    pose.Color.g == 1 && pose.Color.r == 0, $"dense track pose {id}: {pose.Position.y} {pose.Color.r} {pose.Color.g}");
            }
            Check(!all.LodEngaged && seen.Count == 5318, "dense body traversal");
        }
        var paint = new VirtualDrawBuffers.State { Color = Color.white, Order = 5 };
        var variant = paint;
        variant.Offset = Vector4.one;
        Check(!paint.SamePaint(variant), "different UV offsets merged");
        variant = paint;
        variant.Order += 5;
        Check(paint.SamePaint(variant) && !paint.Matches(variant), "order grouping");
        variant.Comment = new Color(131f / 255, 0, 1, .46f);
        Check(!paint.SamePaint(variant), "comment batched with plain tile");
        variant = paint;
        variant.Glow = true;
        Check(!paint.SamePaint(variant), "light merged into body");
        paint = variant;
        variant.Color = Color.magenta;
        Check(!paint.SamePaint(variant), "light tint ignored");
        paint.Hold.Segments = 150;
        Check(!paint.SamePaint(paint), "hold strip merged");
        Console.WriteLine("4.0 paint grouping: order, comments, glow tint and holds PASS");
        var timer = new Stopwatch();
        var grid = new OverdrawBudgetGrid();
        var screen = new Rect(0, 0, 1, 1);
        Check(grid.Admit(screen, false, 3) && grid.Admit(screen) && !grid.Admit(screen), "Coverage");
        Check(grid.Admit(screen, true) && grid.Coverage == 4, "Priority exemption");
        long before = GC.GetAllocatedBytesForCurrentThread();
        timer.Start();
        var tree = new BoundsHierarchy(6770913, Leaf);
        timer.Stop();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(tree.NodeCount == 52897, "Node count");
        Console.WriteLine($"Synthetic build: {timer.Elapsed.TotalMilliseconds:F3} ms, {bytes} bytes");
        tree.PriorityIds[0] = 1000000;
        tree.PriorityIds[1] = 6770912;
        Query(tree, grid);
        before = GC.GetAllocatedBytesForCurrentThread();
        timer.Restart();
        for (int i = 0; i < 100; i++) Query(tree, grid);
        timer.Stop();
        Check(GC.GetAllocatedBytesForCurrentThread() == before, "Warm frame allocated");
        Console.WriteLine($"Query + grid: {timer.Elapsed.TotalMilliseconds / 100:F3} ms/frame, 0 bytes");

        var overlap = new BoundsHierarchy(10000, Leaf).Point(Tile.center);
        Check(overlap.Next(out int paused, 0) && paused == -1, "Point traversal deadline");
        for (int i = 0; i < 10000; i++)
            Check(overlap.Next(out int candidate) && candidate == i, "Point traversal lost a dense candidate");
        Check(!overlap.Next(out _), "Duplicate point candidate");
        Console.WriteLine("3.1 resumable point query, all 10,000 coincident bounds PASS");

        tree.Begin(Matrix4x4.identity, 11, 0);
        Check(!tree.Next(out _, out _), "Expired tree");
        var cache = new FloorTemplateCache();
        var curve = cache.Get(0, 90, .4125f, .75f, 40, false, false, false);
        Check(curve.Valid && curve.Vertices.Length == 147 && curve.UV1[0].Equals((Vector2)curve.Vertices[0]), "Curve");
        Check(ReferenceEquals(curve, cache.Get(0, 90, .4125f, .75f, 40, false, false, false)), "Cache hit");
        Check(cache.Get(0, 90, .4125f, .75f, 40, true, false, false).Vertices.Length == 4, "Sprite");
        Check(cache.Get(0, 90, .4125f, .75f, 40, false, true, false).Vertices.Length == 24, "Hex");
        CompareStock();
    }

    // Guard the Unity-only lifecycle wiring on Mono. PlayerCheck401 verifies actual visibility.
    static void EditorPaths()
    {
        static List<CodeInstruction> Body(Type type, string method) =>
            PatchProcessor.GetOriginalInstructions(AccessTools.DeclaredMethod(type, method));
        var view = typeof(EditorView);
        var selection = Body(view, "SetSelection");
        var hide = AccessTools.Method(view, "HideIndicators");
        int assigned = selection.FindIndex(c => c.StoresField(AccessTools.Field(view, "selection")));
        Check(assigned >= 0 && selection.FindIndex(c => c.Calls(hide)) > assigned &&
            Body(view, "ChangeSelection").Any(c => c.Calls(hide)) &&
            Body(view, "Suspend").Any(c => c.Calls(hide)), "editor cleanup order");
        var cleanup = Body(view, "HideIndicators");
        foreach (string name in new[] { "floorButtonCanvas", "EventCircle" })
            Check(cleanup.Any(c => c.LoadsField(AccessTools.Field(typeof(scnEditor), name))), name);
        Check(cleanup.Count(c => c.Calls(AccessTools.Method(typeof(GameObject), "SetActive"))) >= 3 &&
            Body(typeof(EditorSession), "InstallDocument").Any(c => c.operand is MethodInfo { Name: "ResetPlanetsPosition" }) &&
            Body(typeof(VirtualFloorProxyPool), "Recycle").Any(c => c.Calls(AccessTools.Method(typeof(GameObject), "SetActive"))),
            "control, planet or recycled proxy cleanup");
        Check(!Body(view, "Mouse").Any(c => c.operand is MethodInfo { Name: "Point" or "EnsurePoint" }) &&
            Body(view, "FlushAuxiliary").Count(c => c.Calls(AccessTools.Method(view, "Edge"))) == 4,
            "idle pick or additional outline beyond box selection");
        Console.WriteLine("4.0.1 selection cleanup, suspension, player reset, proxy retirement and pointer IL PASS");
        var hideControls = AccessTools.Method(view, "HideFloorControls");
        Check(Body(view, "DecorationsChanged").Any(c => c.Calls(hideControls)) &&
            Body(view, "RestoreDecorations").Any(c => c.Calls(hideControls)) &&
            Body(typeof(EditorHooks), "Indicators").Any(c => c.Calls(hideControls)) &&
            Body(view, "HideFloorControls").Any(c => c.Calls(hide)), "mixed selection cleanup");
        Console.WriteLine("#20 mixed selection, history restore and late indicator cleanup IL PASS");
    }

    static void Offsets()
    {
        // Standalone Mono has no Random.state icall. Supply the four initial words only.
        var type = typeof(FloorTextureOffsets);
        var seed = AccessTools.Field(type, "seed");
        var first = AccessTools.Field(type, "first");
        object state = Activator.CreateInstance(seed.FieldType);
        uint x = 123456789, y = 362436069, z = 521288629, w = 88675123;
        AccessTools.Field(state.GetType(), "X").SetValue(state, x);
        AccessTools.Field(state.GetType(), "Y").SetValue(state, y);
        AccessTools.Field(state.GetType(), "Z").SetValue(state, z);
        AccessTools.Field(state.GetType(), "W").SetValue(state, w);
        float Next()
        {
            uint t = x ^ (x << 11);
            (x, y, z, w) = (y, z, w, w ^ (w >> 19) ^ t ^ (t >> 8));
            return (w & 8388607) * (1f / 8388607);
        }
        var native = scrFloor.randomOffsets;
        try
        {
            scrFloor.randomOffsets = new();
            seed.SetValue(null, state);
            AccessTools.Field(type, "cursor").SetValue(null, state);
            AccessTools.Field(type, "current").SetValue(null, 0);
            first.SetValue(null, 0);
            var samples = new Stack<(int id, Vector4 value)>();
            for (int i = 0; i <= 6770912; i++)
            {
                var expected = new Vector4(Next(), Next(), Next(), Next());
                if (!FloorTextureOffsets.Get(i).Equals(expected)) throw new Exception("UV mismatch " + i);
                if (i % 65536 == 0 || i == 6770912) samples.Push((i, expected));
            }
            foreach (var sample in samples)
                Check(FloorTextureOffsets.Get(sample.id).Equals(sample.value), "UV seek");
            Check(scrFloor.randomOffsets.Count == 0, "native offsets grew");
            scrFloor.randomOffsets.Add(Vector4.one);
            Check(FloorTextureOffsets.Get(0).Equals(Vector4.one), "native prefix");
            Console.WriteLine("4.0.1 UV stream 0..6770912, backwards seeks, native prefix and count PASS");
        }
        finally { scrFloor.randomOffsets = native; first.SetValue(null, -1); }
    }

    internal static void FirstPick(IEditorDocument doc)
    {
        var renderer = new VirtualFloorRenderer(doc.Store, 0);
        var type = renderer.GetType();
        AccessTools.Field(type, "tree").SetValue(renderer, new BoundsHierarchy(doc));
        AccessTools.Field(type, "templates").SetValue(renderer, new FloorTemplateCache());
        AccessTools.Field(type, "dimensions").SetValue(renderer, new Vector2(.75f, .4125f));
        var pick = AccessTools.Method(typeof(EditorView), "PickFloor");
        var random = new System.Random(123);
        for (int i = 0; i < 66; i++)
        {
            int id = i == 0 ? 0 : i == 1 ? doc.Count - 1 : random.Next(doc.Count);
            doc.ReadEditor(id, ADOFAI.LevelEventType.None, out var visual);
            object view = FormatterServices.GetUninitializedObject(typeof(EditorView));
            pick.Invoke(view, new object[] { (Vector2)visual.Pose.Position, doc, renderer, ADOFAI.LevelEventType.None, -1 });
            var hit = (EditorHit?)AccessTools.Field(typeof(EditorView), "top").GetValue(view);
            Check(hit?.Floor == id, $"first polygon hit {id} → {hit?.Floor}");
        }
        Console.WriteLine("4.0.1 Seedbean 66/66 first BVH polygon hits PASS");
    }

    static Vector3[] vertices;
    static Vector2[] uv, uv2;
    static Color[] colors;
    static int[] indices;
    static void set_vertices(Mesh _, Vector3[] data) => vertices = data;
    static Vector3[] get_vertices(Mesh _) => vertices;
    static void set_colors(Mesh _, Color[] data) => colors = data;
    static void set_uv(Mesh _, Vector2[] data) => uv = data;
    static void set_uv2(Mesh _, Vector2[] data) => uv2 = data;
    static void SetIndices(Mesh _, int[] data, MeshTopology topology, int submesh) => indices = data;

    // Run the installed game's polygon and triangle code, redirecting only native Mesh I/O and logging.
    static IEnumerable<CodeInstruction> Record(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var c in instructions)
        {
            if (c.operand is MethodBase m && m.DeclaringType == typeof(Mesh))
            {
                c.opcode = m.IsConstructor ? OpCodes.Ldnull : OpCodes.Call;
                c.operand = m.IsConstructor ? null : AccessTools.DeclaredMethod(typeof(VerifyRendering), m.Name);
            }
            else if (c.operand is MethodInfo p && p.DeclaringType == typeof(MonoBehaviour) && p.Name == "print")
            {
                c.opcode = OpCodes.Pop;
                c.operand = null;
            }
            yield return c;
        }
    }

    static void CompareStock()
    {
        var recorder = new Harmony("tests.mesh-recorder");
        var cache = new FloorTemplateCache();
        var floor = (FloorMesh)FormatterServices.GetUninitializedObject(typeof(FloorMesh));
        floor.cacheKey = "tests.mesh-recorder";
        void Set(string name, object value) => AccessTools.Field(typeof(FloorMesh), name).SetValue(floor, value);
        Set("width", .4125f);
        Set("length", .75f);
        var positions = AccessTools.Method(typeof(FloorMesh), "GetPositions");
        int count = 0;
        void Compare(int angle, bool inset, bool sprite = false, bool hex = false)
        {
            Set("isSprite", sprite);
            Set("isHexagon", hex);
            Set("useFInset2", inset);
            if (!sprite && !hex)
                positions.Invoke(floor, new object[] { 0f, angle * Mathf.Deg2Rad, .4125f, .75f, 40 });
            vertices = null; colors = null; uv = uv2 = null; indices = null;
            floor.GenerateMesh();
            var t = cache.Get(0, angle, .4125f, .75f, 40, sprite, hex, inset);
            Check(t.Valid && t.Vertices.SequenceEqual(vertices) && t.Colors.SequenceEqual(colors) &&
                t.Indices.SequenceEqual(indices) && t.UV0.SequenceEqual(uv) && t.UV1.SequenceEqual(uv2) &&
                t.Polygon.SequenceEqual(FloorMesh.cache[floor.cacheKey].polygon), $"Template mismatch: {angle} / {inset}");
            var packed = new Vector4[uv.Length];
            var local = new Vector4[uv.Length];
            FloorTextureOffsets.Bake(t.UV0, t.UV1, packed, local, 0, new Vector4(.1f, .2f, .3f, .4f), count % 256);
            for (int i = 0; i < uv.Length; i++)
                Check(packed[i].Equals(new Vector4(uv[i].x, uv[i].y, .3f, count % 256)) &&
                    local[i].Equals(new Vector4(uv2[i].x, uv2[i].y, .1f, .2f)), "lost packed UV component");
            count++;
        }
        try
        {
            recorder.Patch(AccessTools.Method(typeof(FloorMesh), "GenerateMesh"),
                transpiler: new HarmonyMethod(typeof(VerifyRendering), nameof(Record)));
            for (int angle = 0; angle <= 360; angle++)
            {
                Compare(angle, false);
                Compare(angle, true);
            }
            Compare(0, false, sprite: true);
            Compare(0, false, hex: true);
            Check(count == 724, "mesh coverage");
            Console.WriteLine($"FloorTemplateCache and packed UV vs installed GenerateMesh: {count} cases PASS");
        }
        finally
        {
            FloorMesh.cache.Remove(floor.cacheKey);
            recorder.UnpatchAll(recorder.Id);
        }
    }
}
