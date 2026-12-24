#if PLAYER
using System;
using System.Collections;
using System.Linq;
using ADOFAI;
using DG.Tweening;
using HarmonyLib;
using Potato;
using UnityEngine;
using Clock = System.Diagnostics.Stopwatch;

public static partial class PlayerCheck
{
    static void AssetGenerations44(EditorSession session, int slot)
    {
        var assets = Field<object>(session, "playAssets");
        Check(assets != null, "asset snapshot lost on clean play");
        var matches = AccessTools.Method(assets.GetType(), "Matches");
        bool Same() => (bool)matches.Invoke(assets, new object[] {session});
        var loads = Field<int[]>(session, "assetLoads");
        Check(Same(), "clean asset snapshot");
        // Change only one counter, synchronously, so no asset coroutine sees the test value.
        loads[slot]++;
        try { Check(!Same(), "generation-only reload " + slot); }
        finally { loads[slot]--; }
        Check(Same(), "asset snapshot restoration");
        Log($"generation-only change {slot} rejected PASS");
    }

    static long textureTicks;
    static int textures;
    static int publications;
    static int decoded;
    static long comparedBytes;
    static int compared;
    // Every image that bypasses the game's decoder, from a file or the disk cache, just before its upload.
    static void Texture44(TexturePrefetch.Image __0)
    {
        decoded++;
        if (Probe43 != "textures") return;
        var stock = new Texture2D(2, 2, TextureFormat.RGBA32, false);
        try
        {
            var ours = __0.Texture;
            Check(stock.LoadImage(System.IO.File.ReadAllBytes(__0.Path)) && stock.width == ours.width && stock.height == ours.height &&
                stock.mipmapCount == ours.mipmapCount, "texture metadata");
            var a = stock.GetRawTextureData<byte>().AsReadOnlySpan();
            var b = ours.GetRawTextureData<byte>().AsReadOnlySpan();
            Check(a.Length == b.Length, "texture size");
            if (stock.format == ours.format) Check(a.SequenceEqual(b), "texture bytes " + __0.Path);
            else
            {
                Check(stock.format == TextureFormat.ARGB32 && ours.format == TextureFormat.RGBA32, "texture format");
                int bad = 0;
                for (int i = 0; i < a.Length; i += 4)
                    if (a[i] != b[i + 3] || a[i + 1] != b[i] || a[i + 2] != b[i + 1] || a[i + 3] != b[i + 2]) bad++;
                Check(bad == 0, $"texture pixels {bad} {__0.Path}");
            }
            comparedBytes += a.Length;
            compared++;
        }
        finally { UnityEngine.Object.DestroyImmediate(stock); }
    }
    static void Published44() => publications++;
    static void Begin44(out long __state) => __state = Clock.GetTimestamp();
    static void End44(long __state) { textureTicks += Clock.GetTimestamp() - __state; textures++; }
    static readonly (int id, double hit, double snap, double entry)[] hits44 = new (int,double,double,double)[5000];
    static int count44;
    static void Landing44(scrFloor __0, scrPlanet ___movingToNext)
    {
        var c = ADOBase.controller;
        hits44[count44++] = (__0.seqID, c.playerOne.lastHit, ___movingToNext.snappedLastAngle, __0.entryTime);
    }
    static void Setup44()
    {
        var h = new Harmony("tests.44");
        if (Probe43 is "frames" or "continuous" or "textures")
        {
            h.Patch(AccessTools.Method(typeof(TexturePrefetch), "Upload"),
                prefix: new HarmonyMethod(typeof(PlayerCheck), nameof(Texture44)));
        }
        h.Patch(AccessTools.Method(typeof(TextureManager), "LoadTexture"),
            new HarmonyMethod(typeof(PlayerCheck), nameof(Begin44)) { priority = 900 },
            new HarmonyMethod(typeof(PlayerCheck), nameof(End44)));
        if (Probe43 == "continuous")
        {
            h.Patch(AccessTools.Method(typeof(DecoStore), "PublishGroups"),
                prefix: new HarmonyMethod(typeof(PlayerCheck), nameof(Published44)));
            h.Patch(AccessTools.Method(typeof(scrPlanet), "MoveToNextFloor"),
                postfix: new HarmonyMethod(typeof(PlayerCheck), nameof(Landing44)));
        }
    }
    static void SeedCamera44(VirtualFloorRenderer r)
    {
        var camera = new GameObject("Seedbean moving camera").AddComponent<Camera>();
        camera.enabled = false;
        camera.orthographic = true;
        camera.orthographicSize = 20;
        var end = (Action<Camera>)AccessTools.Method(typeof(VirtualFloorRenderer), "EndCamera")
            .CreateDelegate(typeof(Action<Camera>), r);
        int peak = 0, draws = 0;
        try
        {
            for (int i = 0; i < 300; i++)
            {
                int id = 4700000 + i;
                VirtualTileRuntime.Store.Read(id, out var floor);
                VirtualTileRuntime.Store.Eval(id, floor.EntryTime, out var pose);
                camera.transform.position = pose.Position + Vector3.back * 10;
                r.Draw(camera, floor.EntryTime, Time.frameCount, i);
                end(camera);
                Check(r.LastBodiesDrawn > 0 && r.LastDraws > 0 && !r.LodEngaged,
                    $"Seedbean {id} bodies={r.LastBodiesDrawn} draws={r.LastDraws} lod={r.LodEngaged}");
                peak = Math.Max(peak, r.LastNodesVisited);
                draws += r.LastDraws;
            }
            Log($"Seedbean 300 passes draws={draws} peakNodes={peak} PASS");
        }
        finally { UnityEngine.Object.Destroy(camera.gameObject); }
    }
    static void Ready44()
    {
        Log($"GPU {SystemInfo.graphicsDeviceName} {Application.unityVersion} {Screen.width}x{Screen.height} sync={QualitySettings.vSyncCount} target={Application.targetFrameRate} textures={textures} ms={textureTicks*1000.0/Clock.Frequency:F3}");
        Log($"prefetch decoded={decoded}");
        foreach (int id in new[] {0,1,2,3,4,5,6,7,8,9,4137,4138})
        {
            var f = ADOBase.lm.listFloors[id];
            Log($"resident {id} {f.entryTime:R} {f.angleLength:R} {f.speed:R} {!f.isCCW} {f.extraBeats:R} {f.marginScale:R}");
        }
    }
    static IEnumerator Pause44(scnEditor editor)
    {
        var c = ADOBase.controller;
        foreach (bool pause in new[] {true,false})
        {
            if (editor) editor.pausedInPlayMode = pause;
            var sw = Clock.StartNew();
            c.TogglePauseGame();
            sw.Stop();
            Check(c.paused == pause, "pause state");
            var p = c.chosenPlanet;
            Log($"pause {pause} {sw.Elapsed.TotalMilliseconds:F4} {c.currentSeqID} {c.playerOne.lastHit:R} {p.snappedLastAngle:R} {ADOBase.conductor.songposition_minusi:R}");
            yield return new WaitForSecondsRealtime(.1f);
        }
        if (Probe43 == "editor" && editor && !edited46 && EditorSession.Current != null)
        {
            edited46 = true;
            yield return Editor46(editor);
        }
    }

    static bool edited46;
    static int exceptions46;
    static int Virtual46(out int native)
    {
        var store = DecoStore.Current;
        Check(store != null, "editor decoration store");
        int count = 0;
        for (int i = 0; i < store.Count; i++) if (store.At(i).Native is null) count++;
        native = ADOBase.customLevel.decManager.allDecorations.Count;
        Check(count + native == store.Count, "native list");
        return count;
    }
    static void Counts46(string label, bool play)
    {
        int rows = Virtual46(out int native);
        Log($"46 {label}: virtual={rows} native={native} leases={DecoStore.Current.EditCount} exceptions={exceptions46}");
        Check(play ? native == 7 : native <= 7, label + " native count");
        Check(!play || DecoStore.Current.EditCount == 0, label + " leases");
        Check(exceptions46 == 0, label + " exceptions");
    }
    static DecoState[] Rows46()
    {
        var store = DecoStore.Current;
        var rows = new DecoState[store.Count];
        for (int i = 0; i < rows.Length; i++) rows[i] = store.At(i);
        return rows;
    }
    static bool Same46(in DecoState a, in DecoState b) => ReferenceEquals(a.Sprite, b.Sprite) && a.Start.Equals(b.Start) &&
        a.Position.Equals(b.Position) && a.Pivot.Equals(b.Pivot) && a.Scale.Equals(b.Scale) && a.Rotation == b.Rotation &&
        a.StartRotation == b.StartRotation && a.Opacity == b.Opacity && a.Color.Equals(b.Color) && a.Depth == b.Depth &&
        a.Visible == b.Visible && a.Placement == b.Placement && a.Parallax.Equals(b.Parallax) && a.Tile.Equals(b.Tile);
    static IEnumerator Settle46(EditorSession session)
    {
        while (session.Stage != EditorStage.Editing) yield return null;
        yield return null;
        yield return null;
    }
    static IEnumerator Play46(scnEditor editor, EditorSession session, string label)
    {
        RDC.auto = true;
        var sw = Clock.StartNew();
        editor.Play();
        double call = sw.Elapsed.TotalMilliseconds;
        while (session.Stage == EditorStage.StartingPlay) yield return null;
        Check(session.Stage == EditorStage.Playing, label + " started");
        Log($"46 {label} call={call:F1} playing={sw.Elapsed.TotalMilliseconds:F1} ms");
        Counts46(label, true);
        while (ADOBase.controller.currentState != States.PlayerControl) yield return null;
    }
    static IEnumerator Return46(scnEditor editor, EditorSession session, string label)
    {
        var sw = Clock.StartNew();
        editor.SwitchToEditMode();
        double call = sw.Elapsed.TotalMilliseconds;
        while (session.Stage != EditorStage.Editing) yield return null;
        Log($"46 {label} call={call:F1} editing={sw.Elapsed.TotalMilliseconds:F1} ms");
        Counts46(label, false);
    }
    static IEnumerator Window46(double from, double to, double late = double.PositiveInfinity)
    {
        var end = new WaitForEndOfFrame();
        while (ADOBase.conductor.songposition_minusi < from) yield return null;
        yield return end;
        var times = new System.Collections.Generic.List<double>(1 << 17);
        int gc = GC.CollectionCount(0), start = DecoStore.Current.Publications;
        double song = ADOBase.conductor.songposition_minusi;
        long last = Clock.GetTimestamp();
        int skip = -1;
        while (ADOBase.conductor.songposition_minusi < to)
        {
            if (skip < 0 && ADOBase.conductor.songposition_minusi >= late) skip = times.Count;
            yield return end;
            long now = Clock.GetTimestamp();
            times.Add((now - last) * 1000.0 / Clock.Frequency);
            last = now;
        }
        double sum = 0;
        foreach (double t in times) sum += t;
        if (skip >= 0)
        {
            double tail = times.Skip(skip).Sum();
            int n = times.Count - skip;
            Log($"46 window from {late} s frames={n} mean={tail / n:F3} ms fps={n * 1000 / tail:F1}");
        }
        times.Sort();
        Virtual46(out int native);
        Log($"46 window {song:F2}-{ADOBase.conductor.songposition_minusi:F2} s frames={times.Count} mean={sum / times.Count:F3} ms " +
            $"fps={times.Count * 1000 / sum:F1} median={times[times.Count / 2]:F3} p99={times[times.Count * 99 / 100]:F3} max={times[times.Count - 1]:F1} " +
            $"native={native} publications={DecoStore.Current.Publications - start} gc={GC.CollectionCount(0) - gc} " +
            $"sync={QualitySettings.vSyncCount} target={Application.targetFrameRate} VT={VirtualTileRuntime.Ready}");
    }

    // The required order: Return, Select, Rotate, Undo, Play. Editor43 then returns and repeats Play.
    static IEnumerator Editor46(scnEditor editor)
    {
        var session = EditorSession.Current;
        Application.logMessageReceived += (text, _, type) =>
        {
            if (type != LogType.Exception) return;
            exceptions46++;
            Log("46 exception " + text);
        };
        Counts46("play1", true);
        yield return Return46(editor, session, "return1");
        yield return Decorations46(editor, session);

        session.View.Select(1, false, false);
        yield return null;
        float before = session.Document.AngleOf(1);
        editor.RotateSelection();
        yield return Settle46(session);
        Check(session.Document.AngleOf(1) != before, "46 rotation");
        editor.Undo();
        yield return Settle46(session);
        Check(session.Document.AngleOf(1) == before, "46 undo");
        Counts46("rotate and undo", false);
        Log("46 select, rotate and undo PASS");

        var rows = Rows46();
        long revision = session.Document.Revision;
        int sync = QualitySettings.vSyncCount, target = Application.targetFrameRate;
        Log($"46 frame settings sync={sync} target={target}");
        QualitySettings.vSyncCount = 0;
        Application.targetFrameRate = -1;
        yield return Play46(editor, session, "play2");
        yield return Window46(0, 15);
        yield return Window46(225, 240);
        yield return Window46(255, 270, 258);
        Counts46("play2 end", true);
        QualitySettings.vSyncCount = sync;
        Application.targetFrameRate = target;
        yield return Return46(editor, session, "return2");
        yield return null;
        var after = Rows46();
        Check(rows.Length == after.Length && revision == session.Document.Revision, "46 return shape");
        for (int i = 0; i < rows.Length; i++) Check(Same46(rows[i], after[i]), "46 row restored " + i);
        Log($"46 {rows.Length} rows restored PASS");
        yield return Play46(editor, session, "play3");
        while (ADOBase.controller.currentSeqID < 10) yield return null;
    }

    static IEnumerator Decorations46(scnEditor editor, EditorSession session)
    {
        yield return null;
        yield return null;
        var store = DecoStore.Current;
        var camera = editor.camera;
        // Put each candidate in view and ask the pointer what it hits.
        var hits = new System.Collections.Generic.List<int>();
        int id = -1;
        for (int i = 0; i < store.Count && id < 0; i++)
        {
            ref var s = ref store.At(i);
            if (s.Native is not null || !s.Visible || s.Scale.x * s.Scale.y == 0 || s.Source.locked || s.Parallax != Vector2.zero ||
                s.LockRotation || s.LockScale || s.Placement is not (DecPlacementType.Tile or DecPlacementType.Global)) continue;
            id = i;
        }
        Check(id >= 0, "46 candidate row");
        // Every Arche row starts transparent. Show one with a real edit, and undo it at the end.
        var source = store.At(id).Source;
        var hidden = store.At(id);
        editor.SelectDecoration(source);
        using (new SaveStateScope(editor))
        {
            source["color"] = "ffffffff";
            source["opacity"] = 100f;
            editor.UpdateDecorationObject(source);
        }
        yield return Settle46(session);
        editor.DeselectAllDecorations();
        for (int i = 0; i < 3; i++) yield return null;
        store = DecoStore.Current;
        Check(store.EditCount == 0 && store.At(id).Opacity == 1 && store.At(id).Color.a == 1, "46 shown row");
        source = store.At(id).Source;
        editor.SelectDecoration(source);
        Check(editor.selectedDecorations.Count == 1 && store.EditCount == 1, "46 selection lease");
        var lease = (scrVisualDecoration)scrDecorationManager.GetDecoration(source);
        Check(lease && ReferenceEquals(lease.sourceLevelEvent, source) && lease.spriteRenderer.forceRenderingOff &&
            lease.bordersRenderer.gameObject.activeSelf && store.At(id).Native is null &&
            !ADOBase.customLevel.decManager.allDecorations.Contains(lease), "46 borrowed object");
        yield return new WaitForSecondsRealtime(.6f);
        Counts46("selected decoration", false);
        // Compare the batch quad with the stock sprite transform and find the pick rank stock would use.
        var quad = DecoBatch.Evaluate(id);
        var size = lease.spriteRenderer.sprite.bounds.size;
        Vector3 corner = store.At(id).Legacy ? lease.spriteRenderer.transform.TransformPoint(-size / 2)
            : lease.meshRenderer.transform.TransformPoint(new Vector3(-.5f, -.5f));
        Check(((Vector2)(quad.A - corner)).magnitude < .01f + corner.magnitude * .0001f, $"46 quad {quad.A} {corner}");
        var handle = store.Handle(id);
        Log($"46 handle {handle.name} parent={handle.transform.parent?.name} layer={LayerMask.LayerToName(handle.layer)} " +
            $"renderer={handle.GetComponentInParent<Renderer>()} canvas={handle.GetComponentInParent<Canvas>()} id={handle.GetInstanceID()}");
        Vector2 middle = (quad.A + quad.C) / 2;
        DecoStore.Pick(middle, hits);
        Check(hits.Contains(id), "46 quad pick");
        EditorHit? hit = null;
        yield return session.View.Pick(camera.WorldToScreenPoint(middle), false, default, h => hit = h);
        Check(hit.HasValue && (hit.Value.Decoration > 0 || hit.Value.Foreground), $"46 pointer pick {hit?.Floor} {hit?.Decoration}");
        Log($"46 picked {hit.Value.Decoration - 1} of {hits.Count} overlapping rows; selected {id}");

        // Drag: the batch follows the borrowed object, and undo restores the row.
        var original = store.At(id);
        var position = source.Get<Vector2>("position");
        AccessTools.Method(typeof(scnEditor), "DragDecorationsStart").Invoke(editor, null);
        using (new SaveStateScope(editor))
            editor.DragDecorations(new Vector3(3, 2, 0), true);
        yield return Settle46(session);
        store = DecoStore.Current;
        Check(!store.At(id).Source.Get<Vector2>("position").Equals(position) &&
            !store.At(id).Position.Equals(original.Position), "46 drag");
        Counts46("dragged decoration", false);
        // The backup timer can save between the drag and the key press.
        session.Save(SaveKind.Backup, null, null);
        Log("46 undo during " + session.Stage);
        editor.Undo();
        yield return Settle46(session);
        store = DecoStore.Current;
        Check(store.At(id).Source.Get<Vector2>("position").Equals(position) && Same46(store.At(id), original), "46 drag undo");

        // Inspector preview, commit, undo and redo.
        var clock = Clock.StartNew();
        editor.SelectDecoration(store.At(id).Source, false);
        source = store.At(id).Source;
        using (new SaveStateScope(editor))
        {
            source["opacity"] = 37f;
            editor.UpdateDecorationObject(source);
            Check(Mathf.Abs(store.At(id).Opacity - .37f) < .0001f, "46 opacity preview");
        }
        yield return Settle46(session);
        double commit = clock.Elapsed.TotalMilliseconds;
        clock.Restart();
        editor.UpdateDecorationObjects();
        Log($"46 decoration commit {commit:F1} ms, rebuild {clock.Elapsed.TotalMilliseconds:F1} ms");
        store = DecoStore.Current;
        Check(store.At(id).Source.GetFloat("opacity") == 37 && Mathf.Abs(store.At(id).Opacity - .37f) < .0001f, "46 opacity commit");
        editor.Undo();
        yield return Settle46(session);
        Check(Same46(DecoStore.Current.At(id), original), "46 opacity undo");
        editor.Redo();
        yield return Settle46(session);
        Check(DecoStore.Current.At(id).Source.GetFloat("opacity") == 37, "46 opacity redo");
        editor.Undo();
        yield return Settle46(session);

        // A value the batch cannot draw makes only that row native, and undo makes it virtual again.
        store = DecoStore.Current;
        source = store.At(id).Source;
        editor.SelectDecoration(source, false);
        using (new SaveStateScope(editor))
        {
            source["hitbox"] = HitboxType.Kill;
            editor.UpdateDecorationObject(source);
            Check(!store.At(id).Visible && !((scrVisualDecoration)scrDecorationManager.GetDecoration(source)).spriteRenderer.forceRenderingOff,
                "46 native preview");
        }
        yield return Settle46(session);
        Check(DecoStore.Current.At(id).Native is not null, "46 hitbox row native");
        editor.Undo();
        yield return Settle46(session);
        Check(DecoStore.Current.At(id).Native is null && Same46(DecoStore.Current.At(id), original), "46 hitbox undo");

        // Eye, list-wide hide, and the shared list row.
        store = DecoStore.Current;
        editor.ShowEvent(store.At(id).Source, false);
        yield return Settle46(session);
        Check(!DecoStore.Current.At(id).Visible, "46 hidden row");
        editor.Undo();
        yield return Settle46(session);
        store = DecoStore.Current;
        var list = editor.propertyControlDecorationsList;
        var hide = AccessTools.Method(list.GetType(), "ToggleHideAll");
        hide.Invoke(list, null);
        Check(Rows46().All(s => !s.Visible), "46 hide all");
        hide.Invoke(list, null);
        Check(store.At(id).Visible, "46 show all");
        editor.DeselectAllDecorations();
        int leases = store.EditCount;
        for (int i = 0; i < store.Count; i += 997) Check(ReferenceEquals(DecoStore.ListRow(i).sourceLevelEvent, store.At(i).Source), "46 list row");
        Check(store.EditCount == leases, "46 list leases");
        yield return null;
        yield return null;
        yield return null;
        Check(store.EditCount == 0, "46 leases released " + store.EditCount);
        // A selection change is its own undo step.
        for (int i = 0; i < 4 && DecoStore.Current.At(id).Opacity != 0; i++)
        {
            editor.Undo();
            yield return Settle46(session);
        }
        ref var end = ref DecoStore.Current.At(id);
        Check(Same46(end, hidden), $"46 shown row undo {end.Color} {end.Opacity} {end.Position} {end.Visible} {end.Rotation} / " +
            $"{hidden.Color} {hidden.Opacity} {hidden.Position} {hidden.Visible} {hidden.Rotation} source {end.Source["color"]} {end.Source["opacity"]}");
        Counts46("decoration edits", false);
        Log("46 select, pick, drag, inspector, undo, redo, native fallback, eye and hide all PASS");
    }
    static IEnumerator Continuous44()
    {
        var samples = new (double time, double song, int native)[500000];
        var c = ADOBase.controller;
        hits44[count44++] = (c.currentSeqID, c.playerOne.lastHit, c.chosenPlanet.snappedLastAngle, c.currFloor.entryTime);
        int n = 0;
        var end = new WaitForEndOfFrame();
        publications = 0;
        do {
            yield return end;
            peak43 = Math.Max(peak43, DOTween.TotalActiveTweens());
            samples[n++] = (watch43.Elapsed.TotalMilliseconds, ADOBase.conductor.songposition_minusi,
                ADOBase.customLevel.decManager.allDecorations.Count);
        } while (ADOBase.controller.currentSeqID < 4138 && ADOBase.conductor.songposition_minusi < 309);
        Stats43("portal");
        Log($"native publications {publications}");
        Check(publications == 0, "mid-song publications " + publications);
        if (VirtualTileRuntime.Ready)
            for (int i = 0; i < n; i++) Check(samples[i].native == 7, "native count");
        for (int i=0; i<count44; i++) {
            var h = hits44[i];
            Log($"hit {h.id} {h.hit:R} {h.snap:R} {h.entry:R}");
        }
        for (int i=0; i<n; i++) {
            var s = samples[i];
            Log($"continuous {s.time:F5} {s.song:F6} {s.native}");
        }
    }
}
#endif
