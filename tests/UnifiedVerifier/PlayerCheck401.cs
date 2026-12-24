#if PLAYER
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using ADOFAI;
using ADOFAI.Editor.Actions;
using HarmonyLib;
using Potato;
using UnityEngine;
using UnityEngine.EventSystems;
using Clock = System.Diagnostics.Stopwatch;
using Object = UnityEngine.Object;
using Runtime = Potato.VirtualTileRuntime;
using Random = UnityEngine.Random;

public static partial class PlayerCheck
{
    static IEnumerator HitFixture(scnEditor editor, bool virtualized)
    {
        int length = virtualized ? 102000 : 1500;
        var path = root + "/chart/hits" + length + ".adofai";
        File.WriteAllText(path, small.Replace("[0,90,0,90]", "[" + string.Join(",", Enumerable.Repeat("0", length)) + "]")
            .Replace("{\"floor\":1,\"eventType\":\"Twirl\"}", "")
            .Replace("\"bpm\":120", virtualized ? "\"bpm\":10000000" : "\"bpm\":120"));
        yield return Open(editor, path);
        var session = EditorSession.Current;
        Check((session != null) == virtualized && editor.floors.Count == length + 1, "hit fixture mode");
        if (virtualized) session.View.Select(1, false, false);
        editor.Play();
        while (session?.Stage == EditorStage.StartingPlay) yield return null;
        yield return null;
        yield return null;
        var ctrl = ADOBase.controller;
        var player = ctrl.playerOne;
        var old = (ctrl.currentState, RDC.auto);
        try
        {
            Check(Runtime.Ready == virtualized && ctrl.gameworld, "gameplay mode");
            player.marginTracker.hitMargins.Capacity = 105000;
            if (virtualized)
            {
                var r = (VirtualFloorRenderer)AccessTools.Field(typeof(Runtime), "renderer").GetValue(null);
                MovingCamera(r);
                // The editor camera can still be transitioning from the previous chart.
                var replay = new GameObject("hit replay").AddComponent<Camera>();
                try
                {
                    replay.enabled = false;
                    replay.orthographic = true;
                    Runtime.Store.Read(1, out var first);
                    replay.transform.position = first.StartPos + Vector3.back * 10;
                    Log($"hit probe: floor={first.StartPos} editor={editor.camera.transform.position} viewport={editor.camera.WorldToViewportPoint(first.StartPos)}");
                    Replay(replay, r, i => Runtime.Land(i + 1, i + 2, HitMargin.XPerfect), "gameplay hit");
                }
                finally { Object.Destroy(replay.gameObject); }
                BurstCheck(1, 1);
            }
            ctrl.currentState = States.PlayerControl;
            RDC.auto = true;
            player.alive = player.responsive = true;
            if (virtualized) Judgments();
            int start = ctrl.currentSeqID, prior = player.marginTracker.hitMargins.Count;
            var sw = new Clock();
            for (int i = 0; i < 1050; i++)
            {
                var chosen = ctrl.chosenPlanet;
                chosen.angle = chosen.targetExitAngle;
                if (i == 50) sw.Start();
                player.Hit(null, true);
                if (ctrl.currentSeqID != start + i + 1) throw new Exception($"single {virtualized} {start}+{i+1} → {ctrl.currentSeqID}");
            }
            sw.Stop();
            Check(player.marginTracker.hitMargins.Count == prior + 1050, "single hit margins");
            Log($"{(virtualized ? "virtual" : "normal")} 1000 single hits {sw.Elapsed.TotalMilliseconds:F3} us/hit PASS");
            if (virtualized) BurstCheck(ctrl.currentSeqID, 31, true);
        }
        finally { (ctrl.currentState, RDC.auto) = old; }
        editor.SwitchToEditMode();
        while (session?.Stage == EditorStage.Returning) yield return null;
        yield return null;
    }

    static void TextureParity(IEditorView view)
    {
        var r = Field<VirtualFloorRenderer>(view, "renderer");
        var buffers = Field<VirtualDrawBuffers>(r, "buffers");
        var first = AccessTools.Field(typeof(FloorTextureOffsets), "first");
        var offsets = scrFloor.randomOffsets;
        var saved = Random.state;
        var camera = new GameObject("UV capture").AddComponent<Camera>();
        camera.enabled = false;
        camera.orthographic = true;
        camera.orthographicSize = 1;
        camera.transform.position = new Vector3(0, 0, -10);
        camera.clearFlags = CameraClearFlags.SolidColor;
        camera.backgroundColor = Color.black;
        camera.cullingMask = 1 << 29;
        var target = RenderTexture.GetTemporary(256, 256, 24);
        camera.targetTexture = target;
        var pixels = new Texture2D(256, 256, TextureFormat.RGB24, false);
        var stock = new GameObject("stock floor", typeof(MeshFilter), typeof(MeshRenderer)) { layer = 29 };
        var native = stock.GetComponent<MeshRenderer>();
        var mesh = stock.AddComponent<FloorMesh>();
        byte[] Capture()
        {
            var previous = RenderTexture.active;
            camera.Render();
            RenderTexture.active = target;
            pixels.ReadPixels(new Rect(0, 0, 256, 256), 0, 0);
            RenderTexture.active = previous;
            return pixels.GetRawTextureData();
        }
        try
        {
            scrFloor.randomOffsets = new();
            first.SetValue(null, -1);
            Random.InitState(401);
            var seed = Random.state;
            var ids = new[] { 0, 10, 100, 500, 1000, 10000, 100000, 500000, 3000000, 6770912 };
            var samples = new Vector4[ids.Length];
            var zero = FloorTextureOffsets.Get(0);
            Check(Random.state.Equals(seed), "initial offset consumed RNG");
            int k = 0;
            for (int id = 0; id <= ids[ids.Length - 1]; id++)
            {
                var value = new Vector4(Random.value, Random.value, Random.value, Random.value);
                if (id == ids[k]) samples[k++] = value;
                if (!(id == 0 ? zero : FloorTextureOffsets.Get(id)).Equals(value)) throw new Exception("Unity RNG " + id);
            }
            var after = Random.state;
            var floor = new FloorSample { EntryAngle = MathF.PI / 2, ExitAngle = -MathF.PI / 2,
                LengthMult = 1, WidthMult = 1, TapsNeeded = 1 };
            var pose = new TilePose { Style = TrackStyle.Standard, Color = Color.white, Shadow = Color.black,
                Scale = Vector3.one, Opacity = 1, Body = true, TextureId = -1, IconId = -1, OutlineId = -1, SpriteId = -1 };
            mesh._angle0 = 0;
            mesh._angle1 = 180;
            mesh._length = .75f;
            mesh._width = .4125f;
            mesh._curvaturePoints = 40;
            mesh._useFInset2 = Field<bool>(r, "inset");
            mesh.UpdateMesh();
            var reference = stock.GetComponent<MeshFilter>().sharedMesh;
            var template = (FloorTemplateCache.Template)AccessTools.Method(r.GetType(), "BodyTemplate")
                .Invoke(r, new object[] { floor, pose.Style, mesh._width, mesh._length, true });
            var body = AccessTools.Method(r.GetType(), "BodyState");
            var block = new MaterialPropertyBlock();
            byte[] last = null;
            r.ResetAttempt();
            for (int i = ids.Length - 1; i >= 0; i--)
            {
                floor.Id = ids[i];
                var state = (VirtualDrawBuffers.State)body.Invoke(r, new object[] { floor, pose, 29, 0f });
                Check(state.Offset.Equals(samples[i]), "random seek " + floor.Id);
                buffers.Begin();
                Check(buffers.Append(template, Matrix4x4.identity, state), "UV append");
                buffers.Flush();
                var chunk = Field<Array>(buffers, "chunks").GetValue(0);
                var actual = Field<Mesh>(chunk, "Mesh");
                var renderer = Field<MeshRenderer>(chunk, "Renderer");
                Check(reference.uv.SequenceEqual(actual.uv) && reference.uv2.SequenceEqual(actual.uv2), "UV channels");
                native.enabled = false;
                var image = Capture();
                renderer.forceRenderingOff = true;
                native.sharedMaterial = renderer.sharedMaterial;
                renderer.GetPropertyBlock(block);
                block.SetVector("_UV2Offset", samples[i]);
                native.SetPropertyBlock(block);
                native.enabled = true;
                Check(image.Any(b => b != 0) && image.SequenceEqual(Capture()) &&
                    (last == null || !last.SequenceEqual(image)), "stock RGB / repeated tile " + floor.Id);
                last = image;
            }
            Check(buffers.CanPack(), "packed UV shader");
            var material = Field<Material>(buffers, "body");
            buffers.FindPage(0, 256, out var page);
            int pairs = 0;
            foreach (var style in new[] { TrackStyle.Standard, TrackStyle.Basic, TrackStyle.Minimal,
                TrackStyle.Neon, TrackStyle.NeonLight, TrackStyle.Gems })
            {
                pose.Style = style;
                VirtualFloorRenderer.Dimensions(new Vector2(.75f, .4125f), floor, style, out var width, out var length);
                mesh._width = width;
                mesh._length = length;
                mesh._isSprite = style == TrackStyle.Gems;
                mesh.UpdateMesh();
                template = (FloorTemplateCache.Template)AccessTools.Method(r.GetType(), "BodyTemplate")
                    .Invoke(r, new object[] { floor, style, width, length, true });
                foreach (bool tint in new[] { false, true })
                for (int i = 0; i < ids.Length; i++)
                {
                    floor.Id = ids[i];
                    pose.Color = tint ? new Color(.5f, .25f, .75f, .8f) : Color.white;
                    pose.Shadow = tint ? new Color(.2f, .3f, .4f, .5f) : Color.black;
                    pose.Opacity = tint ? .6f : 1;
                    var state = (VirtualDrawBuffers.State)body.Invoke(r, new object[] { floor, pose, 29, 0f });
                    if (style == TrackStyle.Standard) Check(state.Offset.Equals(samples[i]), "packed UV offset");
                    buffers.Begin();
                    state.Bind(block);
                    native.sharedMaterial = material;
                    native.SetPropertyBlock(block);
                    native.enabled = true;
                    var expected = Capture();
                    native.enabled = false;
                    Check(buffers.Pack(template, Matrix4x4.identity, pose.Color, state.Offset, i), "pack");
                    page.Paint = state;
                    page.Paint.Offset = default;
                    page.Paint.DynamicId = 0;
                    page.Paint.Color = Color.white;
                    buffers.FinishPage(page, true, null);
                    Check(buffers.SubmitPage(page), "submit page");
                    buffers.Flush();
                    Check(expected.Any(b => b != 0) && expected.SequenceEqual(Capture()), $"packed RGB {style}/{tint}/{floor.Id}");
                    pairs++;
                }
            }
            Log($"packed vs stock FloorMesh {pairs} nonblank RGB pairs exact PASS");
            Check(scrFloor.randomOffsets.Count == 0 && Random.state.Equals(after), "UV seek mutated native state");
            Log("UV 6770913 sequential Unity offsets, 10 stock FloorMesh UV0/UV2 + RGB exact, distinct images PASS");
        }
        finally
        {
            Random.state = saved;
            scrFloor.randomOffsets = offsets;
            first.SetValue(null, -1);
            r.ResetAttempt();
            camera.targetTexture = null;
            RenderTexture.ReleaseTemporary(target);
            Object.Destroy(pixels);
            Object.Destroy(camera.gameObject);
            stock.SetActive(false);
            FloorMesh.floorMeshesThatNeedUpdate.Remove(mesh);
            Object.Destroy(stock);
        }
    }

    static int PlayerSprites() => Object.FindObjectsByType<SpriteRenderer>(FindObjectsSortMode.None).Count(s =>
        s.enabled && s.sprite && s.sprite.name == "white-planet-pixel" && s.color.a > 0);

    static IEnumerator Controls(scnEditor editor)
    {
        string path = root + "/chart/controls.adofai";
        string fixture = small.Replace("\"Twirl\"", "\"Flash\",\"angleOffset\":30")
            .Replace("\"decorations\":[]", "\"decorations\":[{\"floor\":3,\"eventType\":\"AddText\"," +
                "\"relativeTo\":\"Tile\",\"depth\":0,\"decText\":\"test\"}]");
        File.WriteAllText(path, fixture);
        Potato.Main.Settings.VirtualTileMode = VirtualTileMode.On;
        yield return Open(editor, path);
        yield return null;
        var session = EditorSession.Current;
        var view = session.View;
        var button = editor.buttonToggleAngleInput;
        var sprite = button.image.sprite;
        Check(sprite && (sprite == editor.showArbitraryAngleSprite || sprite == editor.show8DirectionSprite), "stock sprite");
        int expectedIndicators = 1;
        void Expect(string stage, bool single = false, int players = 0)
        {
            int indicators = Field<EventIndicator[]>(view, "indicators").Count(x => x && x.gameObject.activeInHierarchy);
            int visible = PlayerSprites();
            Check(editor.floorButtonCanvas.gameObject.activeInHierarchy == single &&
                button.gameObject.activeInHierarchy == single && editor.EventCircle.gameObject.activeInHierarchy == single &&
                indicators == (single ? expectedIndicators : 0) && button.image.sprite == sprite && visible == players,
                $"{stage} wheel={editor.floorButtonCanvas.gameObject.activeInHierarchy} angle={button.gameObject.activeInHierarchy} " +
                $"circle={editor.EventCircle.gameObject.activeInHierarchy} indicators={indicators} players={visible}");
        }
        void Select()
        {
            view.Select(1, false, false);
            Expect("selected", true);
        }
        Select();
        editor.ToggleAngleInputMode();
        Check(button.image.sprite == (sprite == editor.show8DirectionSprite ? editor.showArbitraryAngleSprite : editor.show8DirectionSprite),
            "other stock angle sprite");
        editor.ToggleAngleInputMode();
        editor.DeselectFloors();
        Expect("deselect");
        editor.floorButtonCanvas.gameObject.SetActive(true);
        editor.DeselectFloors();
        Expect("repeat deselect");
        Select();
        AccessTools.Method(typeof(scnEditor), "DeselectAllFloors").Invoke(editor, null);
        Expect("deselect all");
        Select();
        view.Select(2, true, false);
        Expect("multi");
        Select();
        editor.SelectDecoration(session.Document.Facade.decorations.Single(), false);
        Expect("decoration");
        Select();
        editor.Play();
        while (session.Stage == EditorStage.StartingPlay) yield return null;
        Check(session.Stage == EditorStage.Playing, "control fixture play");
        yield return null;
        yield return null;
        Expect("play", false, 2);
        editor.SwitchToEditMode();
        while (session.Stage == EditorStage.Returning) yield return null;
        yield return null;
        Expect("return", true);
        Log("stock sprites, wheel/circle/indicators hidden on deselect/all/multi/decoration/play; players 0/2/0, restore PASS");

        // A nonzero inspector index distinguishes restoration from reopening the first Flash.
        path = root + "/chart/mixed.adofai";
        File.WriteAllText(path, fixture.Replace("\"angleOffset\":30", "\"angleOffset\":30}," +
            "{\"floor\":1,\"eventType\":\"Flash\",\"angleOffset\":90"));
        yield return Open(editor, path);
        yield return null;
        session = EditorSession.Current;
        view = session.View;
        expectedIndicators = 2;
        Select();
        editor.levelEventsPanel.ShowPanel(LevelEventType.Flash, 1);
        long flash = session.Document.RowAt(1, LevelEventType.Flash, false, 1).Key;
        long text = session.Document.RowAt(3, LevelEventType.AddText, true, 0).Key;
        void Selection(string stage, bool mixed)
        {
            var s = view.Capture();
            Check(s.Count == 1 && s.Anchor == 1 && s.Focus == 1 && s.EventKey == flash && s.TabIndex == 1 &&
                editor.selectedFloors.Single().seqID == 1 && editor.multiSelectPoint.seqID == 1 &&
                editor.levelEventsPanel.selectedEvent?.eventType == (mixed ? LevelEventType.AddText : LevelEventType.Flash) &&
                (mixed ? s.DecorationKeys?.Single() == text && editor.selectedDecorations.Single().floor == 3 :
                    s.DecorationKeys == null && editor.selectedDecorations.Count == 0),
                $"{stage} floor={s.Anchor}/{s.Focus} key={s.EventKey}/{flash} index={s.TabIndex} " +
                $"panel={editor.levelEventsPanel.selectedEvent?.eventType} decorations={editor.selectedDecorations.Count}");
            Expect(stage, !mixed);
            if (mixed) Check(!editor.draggedEvIndicator && Field<EventIndicator[]>(view, "indicators")
                .All(x => !x || !x.floor && x.evnt == null), stage + " stale indicator binding");
        }
        foreach (string modifier in new[] { "Ctrl", "Shift" })
        {
            // LateUpdate publishes the previous inspector change as its own undo step.
            yield return null;
            Selection(modifier + " before", false);
            editor.draggedEvIndicator = Field<EventIndicator[]>(view, "indicators")[1];
            control = modifier == "Ctrl";
            shift = !control;
            try { editor.SelectDecoration(session.Document.Facade.decorations.Single(), false); }
            finally { control = shift = false; }
            Selection(modifier + " immediate", true);
            editor.ShowEventIndicators(editor.selectedFloors.Single());
            ((EditorView)view).FinishNavigation();
            yield return null;
            Selection(modifier + " published", true);
            editor.Undo();
            yield return null;
            Selection(modifier + " undo", false);
            editor.Redo();
            yield return null;
            Selection(modifier + " redo", true);
            editor.Play();
            while (session.Stage == EditorStage.StartingPlay) yield return null;
            Check(session.Stage == EditorStage.Playing, modifier + " play");
            yield return null;
            Expect(modifier + " play", false, 2);
            editor.SwitchToEditMode();
            while (session.Stage == EditorStage.Returning) yield return null;
            yield return null;
            Selection(modifier + " return", true);
            editor.DeselectAllDecorations();
            Selection(modifier + " clear decoration", false);
            Log($"#20 {modifier} mixed selection, late indicators, undo/redo, play/return, second Flash restored PASS");
        }
    }

    static Vector3 pixel;
    static int phase, queries;
    static Vector3 Position() => pixel;
    static bool Down(int button) => button == 0 && phase == 1;
    static bool Held(int button) => button == 0 && phase is 1 or 2;
    static bool Up(int button) => button == 0 && phase == 3;
    static void Query() => queries++;

    // The input module caches the OS cursor. Raycast at the injected pixel instead.
    static bool OverUI(EventSystem system)
    {
        var hits = new List<RaycastResult>();
        system.RaycastAll(new PointerEventData(system) { position = pixel }, hits);
        return hits.Count != 0;
    }

    static IEnumerable<CodeInstruction> MouseInput(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var c in instructions)
        {
            if (c.operand is MethodInfo ui && ui.DeclaringType == typeof(EventSystem) &&
                ui.Name == nameof(EventSystem.IsPointerOverGameObject) && ui.GetParameters().Length == 0)
            {
                c.opcode = System.Reflection.Emit.OpCodes.Call;
                c.operand = AccessTools.Method(typeof(PlayerCheck), nameof(OverUI));
            }
            if (c.operand is MethodInfo m && m.DeclaringType == typeof(Input))
            {
                string replacement = m.Name switch
                {
                    "get_mousePosition" => nameof(Position), "GetMouseButtonDown" => nameof(Down),
                    "GetMouseButton" => nameof(Held), "GetMouseButtonUp" => nameof(Up), _ => null
                };
                if (replacement != null) c.operand = AccessTools.Method(typeof(PlayerCheck), replacement);
            }
            yield return c;
        }
    }

    static void Clicks(scnEditor editor, EditorSession session, int remote)
    {
        var h = new Harmony("tests.pointer");
        var view = (EditorView)session.View;
        var mouse = AccessTools.Method(typeof(scnEditor), "HandleMouseActions");
        var r = Field<VirtualFloorRenderer>(view, "renderer");
        var end = (Action<Camera>)AccessTools.Method(r.GetType(), "EndCamera").CreateDelegate(typeof(Action<Camera>), r);
        var camera = editor.camera;
        var original = camera.transform.position;
        var pool = Runtime.Pool;
        try
        {
            foreach (var method in new[] { mouse, AccessTools.Method(typeof(EditorView), "Mouse"),
                AccessTools.Method(typeof(EditorView), "Objects"), AccessTools.Method(typeof(EditorView), "Cycle") })
                h.Patch(method, transpiler: new HarmonyMethod(typeof(PlayerCheck), nameof(MouseInput)));
            h.Patch(AccessTools.Method(typeof(EditorView), "PickFloor"), prefix: new HarmonyMethod(typeof(PlayerCheck), nameof(Query)));
            queries = phase = 0;
            for (int i = 0; i < 64; i++)
            {
                pixel = camera.pixelRect.center + new Vector2(i - 32, 0);
                mouse.Invoke(editor, null);
                r.Draw(camera, 0, Time.frameCount, i);
                Check(Field<int>(view, "outline") == 0, "hover outline");
                end(camera);
            }
            Check(queries == 0, "idle BVH query");
            int residents = 0, nonresidents = 0;
            var random = new System.Random(123);
            for (int i = 0; i < 67; i++)
            {
                int id = i == 0 ? 0 : i == 1 ? session.Document.Count - 1 : i == 66 ? remote : random.Next(session.Document.Count);
                var pin = i % 2 == 0 && i != 66 ? session.Pin(id) : null;
                try
                {
                    if (pool.Slots[id]) residents++;
                    else nonresidents++;
                    if (id == remote) Check(!pool.Slots[id], "remote click already resident");
                    session.Document.ReadEditor(id, ADOFAI.LevelEventType.None, out var v);
                    var p = v.Pose.Position;
                    camera.transform.position = new Vector3(p.x, p.y, original.z);
                    pixel = camera.WorldToScreenPoint(p);
                    Check(!OverUI(EventSystem.current), "UI covers click " + pixel);
                    for (phase = 1; phase <= 3; phase++) mouse.Invoke(editor, null);
                    Check(view.Capture().Focus == id && editor.selectedFloors.Single().seqID == id && queries == i + 1,
                        $"click #1 target={id}, focus={view.Capture().Focus}, queries={queries}");
                }
                finally { if (pin) session.Release(pin); }
            }
            Check(residents > 0 && nonresidents > 0, "residency coverage");
            Log($"click #1 {residents} resident + {nonresidents} nonresident; 64 moves 0 queries / outlines PASS");
        }
        finally
        {
            phase = 0;
            h.UnpatchAll(h.Id);
            camera.transform.position = original;
        }
    }

    [DllImport("libmonobdwgc-2.0.so")] static extern ulong GC_get_total_bytes();

    static void Arrows(scnEditor editor, EditorView view, int start)
    {
        var right = new SelectNextFloorEditorAction();
        var left = new SelectPreviousFloorEditorAction();
        var sw = new Clock();
        ulong control = GC_get_total_bytes();
        var allocation = new byte[65536];
        Check(GC_get_total_bytes() - control >= 65536, "Unity GC control");
        GC.KeepAlive(allocation);
        var child = new GameObject("recycle probe").AddComponent<SpriteRenderer>();
        child.sprite = editor.show8DirectionSprite;
        child.transform.SetParent(editor.selectedFloors[0].transform, false);
        Check(child.gameObject.activeInHierarchy, "inactive child control");
        for (int batch = 0; batch < 3; batch++)
        foreach (int direction in new[] { 1, -1 })
        {
            int id = view.Capture().Focus;
            sw.Restart();
            ulong before = GC_get_total_bytes();
            for (int i = 0; i < 1000; i++)
            {
                if (direction > 0) right.Execute(editor); else left.Execute(editor);
                view.FinishNavigation();
                id += direction;
                var s = view.Capture();
                Check(s.Count == 1 && s.Anchor == id && s.Focus == id && editor.selectedFloors.Count == 1 &&
                    editor.selectedFloors[0].seqID == id && editor.multiSelectPoint.seqID == id &&
                    editor.selectedFloorCached == id, "arrow selection");
            }
            ulong bytes = GC_get_total_bytes() - before;
            sw.Stop();
            Check(id == start + (direction > 0 ? 1000 : 0), "arrow endpoint");
            if (batch == 2)
            {
                Log($"1000 {(direction > 0 ? "right" : "left")} actions + UI {sw.Elapsed.TotalMilliseconds:F4} us/step, {bytes} B");
                Check(bytes == 0, "warmed arrows allocated");
            }
        }
        Check(!child || !child.gameObject.activeInHierarchy, "recycled proxy child visible");
        Log("proxy child retired PASS");
    }
}
#endif
