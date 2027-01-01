#if PLAYER
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ADOFAI;
using ADOFAI.Editor.Actions;
using ADOFAI.LevelEditor.Controls;
using HarmonyLib;
using Potato;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityModManagerNet;
using E = ADOFAI.LevelEventType;
using Clock = System.Diagnostics.Stopwatch;

public static partial class PlayerCheck
{
    static string root;
    const string small = "{\"settings\":{\"version\":19,\"bpm\":120,\"songFilename\":\"Won't You Make a Song with Me_.ogg\"}," +
        "\"angleData\":[0,90,0,90],\"actions\":[{\"floor\":1,\"eventType\":\"Twirl\"}],\"decorations\":[]}";
    static bool starting, additive;
    static int frames;
    static bool shift, control;
    static int reads, fullLoads, encodes, redirects, loops, events;
    static void Physical() => loops++;
    static void Construct() => events++;
    static void FailRenderer() => throw new IOException("Injected renderer setup failure");
    static bool externalWrite;
    static void AfterWrite()
    {
        if (!externalWrite) throw new IOException("Injected temporary file write failure");
        File.AppendAllText(root + "/chart/small.adofai", " ");
    }
    static void Read(string __0) { if (__0.EndsWith(".adofai")) reads++; }
    static void FullLoad() => fullLoads++;
    static void Encode() => encodes++;
    static void Redirect() => redirects++;
    static bool SaveDialog(ref string __result) { __result = root + "/new.adofai"; return false; }
    static IEnumerator Open(scnEditor editor, string path) =>
        (IEnumerator)AccessTools.Method(typeof(scnEditor), "OpenLevelCo").Invoke(editor, new object[] { path });
    static bool Shift(ref bool __result) { __result = shift; return false; }
    static bool Control(ref bool __result) { __result = control; return false; }
    static T Field<T>(object instance, string name) => (T)AccessTools.Field(instance.GetType(), name).GetValue(instance);
    static bool Dirty(scnEditor editor) => Field<bool>(editor, "_unsavedChanges");
    static int Subscriptions() => new[] { "onPreCull", "onPostRender" }.Sum(name =>
        ((Delegate)AccessTools.Field(typeof(Camera), name).GetValue(null))?.GetInvocationList()
            .Count(d => d.Method.DeclaringType.Assembly == typeof(EditorSession).Assembly) ?? 0);
    static void Log(string message) => Debug.Log("VT31 " + message);
    static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message + ": " + VirtualTileRuntime.Reason);
    }

    public static bool Load(UnityModManager.ModEntry mod)
    {
        root = Environment.GetEnvironmentVariable("POTATO_PLAYER");
        if (string.IsNullOrEmpty(root) || !root.StartsWith("/tmp/") || Path.GetFullPath(".") != root) return false;
        AudioListener.volume = 0;
        mod.OnUpdate = Update;
        Application.logMessageReceived += (message, stack, type) =>
        {
            // The editor's unsaved changes prompt can cancel Application.Quit on a failed assertion.
            if (type == LogType.Exception) { Log("FAIL " + message + "\n" + stack); System.Diagnostics.Process.GetCurrentProcess().Kill(); }
        };
        Check(Potato.NativeCodec.Available, "PotatoNative failed to load");
        Log("loaded with PotatoNative");
        return true;
    }

    static void Update(UnityModManager.ModEntry mod, float delta)
    {
        var name = SceneManager.GetActiveScene().name;
        if (++frames % 120 == 1) Log(name);
        if (frames == 1800) { Log("FAIL editor startup timeout"); Application.Quit(1); return; }
        if (frames < 120 || !ADOBase.controller || GCS.levelEventsInfo == null) return;
        if (name == "scnLevelSelect" && !starting)
        {
            var registry = Potato.Main.Context.Registry;
            Log($"r{AccessTools.Field(typeof(Releases), "releaseNumber").GetRawConstantValue()} {registry.Applied.Count}/{registry.Modules.Count} modules, " +
                $"{registry.Failures.Count} failures, {LoadingIL.ChangedBodies} pinned bodies changed");
            Check(registry.Failures.Count == 0 && LoadingIL.ChangedBodies == 0, "patches skipped in player");
            if (Probe43 != null)
            {
                QualitySettings.vSyncCount = 0;
                Application.targetFrameRate = -1;
            }
            if (Probe43 is "frames" or "pixels" or "continuous" or "textures")
            {
                starting = true;
                mod.OnUpdate = null;
                new Harmony("tests.start43").Patch(AccessTools.Method(typeof(scrPlayerManager), "AnyValidInputWasTriggered"),
                    postfix: new HarmonyMethod(typeof(PlayerCheck), nameof(Start43)));
                Setup44();
                watch43.Restart();
                ADOBase.controller.LoadCustomLevel(Arche43);
                mod.OnUpdate = Game43;
                return;
            }
            if (Probe43 == "blank")
            {
                starting = true;
                SceneManager.LoadScene("scnEditor");
                return;
            }
            if (Probe43 == "anim45") { starting = true; Anim45(mod); return; }
            string path = root + "/chart/small.adofai";
            if (Probe43 == "checkpoint")
            {
                if (File.Exists(root + "/chart/main.adofai")) path = root + "/chart/main.adofai";
                else File.WriteAllText(path, small.Replace("[0,90,0,90]", "[" + string.Join(",", new int[120]) + "]")
                    .Replace("\"floor\":1,\"eventType\":\"Twirl\"", "\"floor\":24,\"eventType\":\"Checkpoint\",\"tileOffset\":-1")
                    .Replace("\"bpm\":120", "\"artist\":\"Fixture\",\"song\":\"Test\",\"author\":\"Test\",\"bpm\":480,\"offset\":0,\"pitch\":100,\"volume\":100,\"countdownTicks\":4"));
                new Harmony("tests.checkpoint").Patch(AccessTools.Method(typeof(scrPlayerManager), "AnyValidInputWasTriggered"),
                    postfix: new HarmonyMethod(typeof(PlayerCheck), nameof(Start43)));
                starting = true;
                ADOBase.controller.LoadCustomLevel(path);
                return;
            }
            File.WriteAllText(path, Probe43 == "editor" ? small.Replace("\"bpm\":120",
                "\"artist\":\"Fixture\",\"song\":\"Test\",\"author\":\"Test\",\"bpm\":120,\"offset\":0,\"pitch\":100,\"volume\":100,\"countdownTicks\":4") : small);
            if (Probe43 != "editor") Check(Potato.Main.Settings.VirtualTileMode == VirtualTileMode.On, "default or migrated VT setting");
            starting = true;
            ADOBase.controller.LoadCustomLevel(path);
            return;
        }
        if (name == "scnGame" && Probe43 == "checkpoint")
        {
            if (!ADOBase.customLevel || ADOBase.customLevel.isLoading) return;
            mod.OnUpdate = null;
            ADOBase.controller.StartCoroutine(Checkpoint());
            return;
        }
        if (name == "scnGame" && !additive && (VirtualTileRuntime.Ready ||
            Probe43 == "editor" && Potato.Main.Settings.VirtualTileMode == VirtualTileMode.Off &&
            ADOBase.customLevel && !ADOBase.customLevel.isLoading && ADOBase.lm && ADOBase.lm.listFloors.Count == 5))
        {
            additive = true;
            ADOBase.controller.paused = true;
            if (Probe43 == "floorgpu45") scrVfxPlus.instance.camAngle = 47f;
            SceneManager.LoadScene("scnEditor", LoadSceneMode.Additive);
            return;
        }
        if (name != "scnEditor") return;
        var editor = scnEditor.instance;
        if (!editor || !editor.initialized) return;
        mod.OnUpdate = null;
        editor.StartCoroutine(Probe43 switch
        {
            null => Test(editor),
            "blank" => BlankEditor(editor),
            "floorgpu45" or "decogpu45" or "nexttile45" => Gpu45(editor),
            _ => Editor43(editor)
        });
    }

    static IEnumerator Checkpoint()
    {
        var c = ADOBase.controller;
        ready43 = RDC.auto = true;
        int expected = int.Parse(Environment.GetEnvironmentVariable("ExpectedCheckpoint") ?? "23");
        float deadline = Time.realtimeSinceStartup + 90;
        while (c.currentSeqID < expected + 7 && Time.realtimeSinceStartup < deadline) yield return null;
        Log($"checkpoint at {c.currentSeqID}: {GCS.checkpointNum}, {c.currentState}, auto {RDC.auto}, virtual {VirtualTileRuntime.Ready}");
        Check(c.currentSeqID >= expected + 7 && GCS.checkpointNum == expected, $"expected checkpoint {expected}");
        RDC.auto = false;
        deadline = Time.realtimeSinceStartup + 15;
        while (c.currentState is not (States.Fail or States.Fail2) && Time.realtimeSinceStartup < deadline) yield return null;
        Check(c.currentState is States.Fail or States.Fail2, "expected missed tile");
        while (c.currentState != States.PlayerControl && Time.realtimeSinceStartup < deadline) yield return null;
        Check(GCS.checkpointNum == expected && c.currFloor.seqID == expected && c.currentState == States.PlayerControl,
            $"retry at {c.currFloor.seqID}, {c.currentState}, saved {GCS.checkpointNum}");
        Log("PASS checkpoint and retry");
        Application.Quit();
    }

    static IEnumerator BlankEditor(scnEditor editor)
    {
        var canvas = new GameObject("Tick probe", typeof(Canvas));
        canvas.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
        var image = new GameObject("Tick", typeof(UnityEngine.UI.Image)).GetComponent<UnityEngine.UI.Image>();
        image.transform.SetParent(canvas.transform, false);
        Canvas.ForceUpdateCanvases();
        TickColors.Set(image, new Color(1, 1, 1, .5f));
        var cr = image.canvasRenderer;
        Check(Math.Abs(cr.GetColor().a - 128 / 255f) < 1e-6f, "tick renderer tint");
        image.SetVerticesDirty();
        Canvas.ForceUpdateCanvases();
        Check(Math.Abs(cr.GetMesh().colors32[0].a * cr.GetColor().a - 128) <= 1, "tick alpha after rebuild");
        UnityEngine.Object.Destroy(canvas);
        while (EditorSession.Current == null && VirtualEditor.Busy) yield return null;
        var session = EditorSession.Current;
        Check(string.IsNullOrEmpty(editor.customLevel.levelPath) && !Dirty(editor), "untitled editor");
        if (Potato.Main.Settings.VirtualTileMode == VirtualTileMode.On)
        {
            Check(session?.Document.Count == 11 && VirtualEditor.Owns(editor), "virtual default chart");
            session.View.Select(0, false, false);
            editor.CreateFloorWithCharOrAngle(0, 'U');
            while (session.Stage == EditorStage.Rebuilding) yield return null;
            Check(session.Document.Count == 12 && Dirty(editor), "edit default chart");
            string path = root + "/chart/first.adofai";
            editor.SaveLevelAs(false, path);
            while (session.Stage == EditorStage.Saving) yield return null;
            Check(!Dirty(editor) && editor.customLevel.levelPath == path && File.Exists(path), "first save");
        }
        else Check(session == null && editor.floors.Count == 11, "stock default chart");
        Log("PASS");
        AccessTools.Method(typeof(scnEditor), "ApplicationQuit").Invoke(editor, null);
    }

    // Partial hooks keep this file building when player.sh does not compile the probe files.
    static partial void FloorProbe45(scnEditor editor, ref IEnumerator probe);
    static partial void DecoProbe45(scnEditor editor, ref IEnumerator probe);
    static partial void NextProbe45(scnEditor editor, ref IEnumerator probe);
    static IEnumerator Gpu45(scnEditor editor)
    {
        yield return new WaitForSecondsRealtime(1);
        IEnumerator probe = null;
        if (Probe43 == "floorgpu45") FloorProbe45(editor, ref probe);
        else if (Probe43 == "decogpu45") DecoProbe45(editor, ref probe);
        else NextProbe45(editor, ref probe);
        Check(probe != null, "probe file not compiled: " + Probe43);
        yield return probe;
        Log("PASS");
        AccessTools.Method(typeof(scnEditor), "ApplicationQuit").Invoke(editor, null);
    }

    static IEnumerator Test(scnEditor editor)
    {
        yield return new WaitForSecondsRealtime(1);
        foreach (var modId in new[] { "CalibrationFixer", "Potato", "Quartz" })
            Check(UnityModManager.FindMod(modId)?.Active == true, "inactive mod: " + modId);
        var openHooks = Harmony.GetPatchInfo(AccessTools.Method(typeof(scnEditor), "OpenLevelCo"));
        Check(openHooks.Prefixes.Any(p => p.owner == "Quartz"), "missing live editor prefix");
        Check(VirtualModCompat.Observed, "hit observers");
        Log("active CalibrationFixer + Potato " + typeof(EditorSession).Assembly.GetName().Version +
            " + Quartz, editor prefix and hit observers present");
        var h = new Harmony("tests.player");
        foreach (var type in new[] { typeof(File), typeof(RDFile) })
            foreach (var method in type.GetMethods().Where(m => m.Name == "ReadAllText"))
                h.Patch(method, prefix: new HarmonyMethod(typeof(PlayerCheck), nameof(Read)));
        foreach (string name in new[] { "Encode", "EncodeToDictionary", "Copy" })
            h.Patch(AccessTools.Method(typeof(LevelData), name), prefix: new HarmonyMethod(typeof(PlayerCheck), nameof(Encode)));
        h.Patch(AccessTools.Method(typeof(scnGame), "LoadLevel"), prefix: new HarmonyMethod(typeof(PlayerCheck), nameof(FullLoad)));
        h.Patch(AccessTools.Method(typeof(scrController), "LoadCustomLevel"), prefix: new HarmonyMethod(typeof(PlayerCheck), nameof(Redirect)));
        h.Patch(AccessTools.Method(AccessTools.TypeByName("UnityFileDialog.FileBrowser"), "SaveFile"),
            prefix: new HarmonyMethod(typeof(PlayerCheck), nameof(SaveDialog)));
        yield return Entries(editor);
        yield return Extension(editor);
        h.Patch(AccessTools.PropertyGetter(typeof(RDInput), "holdingShift"), prefix: new HarmonyMethod(typeof(PlayerCheck), nameof(Shift)));
        h.Patch(AccessTools.PropertyGetter(typeof(RDInput), "holdingControl"), prefix: new HarmonyMethod(typeof(PlayerCheck), nameof(Control)));
        yield return Controls(editor);
        yield return HitFixture(editor, true);
        yield return RenderFixture(editor);
        yield return Vfx42(editor);
        yield return OverlappingSettings(editor);
        yield return AuditRegressions(editor);
        foreach (var method in new[] { "InstantiateFloatFloors", "InstantiateStringFloors" })
            h.Patch(AccessTools.Method(typeof(scrLevelMaker), method), prefix: new HarmonyMethod(typeof(PlayerCheck), nameof(Physical)));
        foreach (var ctor in typeof(LevelEvent).GetConstructors())
            h.Patch(ctor, prefix: new HarmonyMethod(typeof(PlayerCheck), nameof(Construct)));
        reads = fullLoads = encodes = redirects = 0;
        var sw = Clock.StartNew();
        string path = root + "/chart/level.adofai";
        Log("opening");
        yield return Open(editor, path);
        var session = EditorSession.Current;
        Check(session?.Stage == EditorStage.Editing && editor.customLevel.levelPath == path, "open");
        var d = session.Document;
        var view = session.View;
        var pool = VirtualTileRuntime.Pool;
        const int n = 6770913, id = 3000000;
        Log($"open {sw.Elapsed.TotalSeconds:F3}s N={d.Count} residents={pool.Residents.Count}");
        Log("after open " + File.ReadLines("/proc/self/status").Single(line => line.StartsWith("VmRSS:")));
        Check(d.Count == n && pool.Slots.Count == n && view.Capture().Focus == 0, "projection");
        Check(d.Search("type:Twirl", 0, null) == 6155053 && d.Search("type:PositionTrack", 0, null) == 26480 &&
            d.Search("type:SetSpeed", 0, null) == 315 && d.Search("type:Bookmark", 0, null) == 133 &&
            d.Search("", 0, null) == 6182039 && d.Facade.decorations.Count == 0, "action counts");
        yield return null;
        yield return null;
        int draws = Field<VirtualFloorRenderer>(view, "renderer").LastDraws;
        Log($"first render check {sw.Elapsed.TotalSeconds:F3}s draws={draws} constructors={events}");
        Check(draws > 0 && events > 0 && events < 200000, "first render");
        StaticReplay(editor, view);
        TextureParity(view);
        Check(PlayerSprites() == 0, "stale players on open");
        // The injected save failures in Entries leave their notice open. It covers the click targets.
        if (editor.notificationPopupContainer.activeSelf) editor.notificationOkButton.onClick.Invoke();
        while (editor.notificationPopupContainer.activeSelf) yield return null;
        editor.findValue.control.text = id.ToString();
        AccessTools.Method(typeof(scnEditor), "SelectBookmarkOrFloor").Invoke(editor, null);
        Check(view.Capture().Focus == id && editor.selectedFloors.Single().seqID == id, "find floor");
        yield return new WaitForSecondsRealtime(.7f);
        view.Select(0, false, false);
        AccessTools.Method(typeof(scnEditor), "DeselectAllFloors").Invoke(editor, null);
        session.Window(Array.Empty<int>(), 0);
        Check(!pool.Slots[id], "remote proxy retained");
        Clicks(editor, session, id);
        Check(view.Capture().Focus == id && d.AngleOf(id) == 90 && d.AngleOf(id-1) == 300 && d.AngleOf(id+1) == 300 &&
            d.CountRows(id, E.Twirl, false) == 1, "remote hit");
        Arrows(editor, (EditorView)view, id);
        var leases = Field<Dictionary<int, int>>(pool, "leases");
        var ui = Field<Dictionary<int, int>>(pool, "ui");
        var anchors = Field<HashSet<int>>(pool, "anchors");
        void Pins()
        {
            Check(leases.Count == ui.Count && ui.All(p => leases[p.Key] == p.Value) &&
                pool.Residents.Count - anchors.Count <= 256 && anchors.Count <= 512 && ui.Count <= 32, "leases");
        }
        Pins();
        Log($"pins ui={ui.Count}, anchors={anchors.Count}, residents={pool.Residents.Count}");
        for (int i = 0; i < 100; i++)
        {
            view.Select(0, false, false);
            view.Select(n - 1, true, false);
            Check(view.Capture().Count == n && editor.selectedFloors.Count == 2, "select all");
            editor.DeselectFloors();
            Pins();
        }
        view.Select(id, false, false);
        Log("100 select all / deselect cycles");
        string copy = root + "/chart/copy.adofai";
        sw.Restart();
        editor.SaveLevelAs(false, copy);
        yield return Ready();
        Check(editor.customLevel.levelPath == copy && File.Exists(copy) && !Dirty(editor), "unmodified Save As");
        Log($"initial Save As {sw.Elapsed.TotalSeconds:F3}s");
        File.Copy(copy, root + "/chart/unmodified.adofai");
        var edit = d.Begin(d.Revision, view.Capture(), true);
        edit.SetAngle(id, 105);
        edit.Remove(d.RowAt(id, E.Twirl, false, 0).Key);
        var comment = new LevelEvent(id, E.EditorComment);
        comment["comment"] = "VT31";
        long key = edit.Put(0, -1, comment, false);
        var pos = new LevelEvent(id, E.PositionTrack);
        pos["positionOffset"] = new Vector2(1, 2);
        pos.disabled["positionOffset"] = false;
        edit.Put(0, -1, pos, false);
        var speed = new LevelEvent(id, E.SetSpeed);
        speed["speedType"] = SpeedType.Multiplier;
        speed["bpmMultiplier"] = 1.125f;
        edit.Put(0, -1, speed, false);
        session.Submit(edit);
        IEnumerator Ready()
        {
            while (session.Stage is EditorStage.Rebuilding or EditorStage.Returning or EditorStage.Saving || session.BackingUp) yield return null;
            Check(session.Stage == EditorStage.Editing, session.Stage.ToString());
        }
        yield return Ready();
        Check(Dirty(editor) && d.AngleOf(id) == 105 && d.CountRows(id, E.Twirl, false) == 0, "edit");
        editor.Undo();
        yield return Ready();
        Check(!Dirty(editor) && d.StateId == d.SavedStateId && d.AngleOf(id) == 90, "undo");
        editor.Redo();
        yield return Ready();
        var update = d.Begin(d.Revision, view.Capture(), true);
        comment = d.EditCopy(key);
        comment["comment"] = "VT31 edited";
        update.Put(key, 0, comment, false);
        session.Submit(update);
        yield return Ready();
        Check(d.EditCopy(key).GetString("comment") == "VT31 edited", "comment");
        Log("edits and history");
        long state = d.StateId;
        var insert = d.Begin(d.Revision, view.Capture(), true);
        insert.Splice(4095, 0, new float[] { 35, 50, 65 });
        session.Submit(insert);
        yield return Ready();
        var paste = d.Begin(d.Revision, view.Capture(), true);
        paste.Copy(LogicalSelection.Range(4095, 4097), false, false, false);
        paste.Paste(LogicalSelection.Range(4097, 4097), false, false, false);
        session.Submit(paste);
        yield return Ready();
        Check(d.Count == n + 6 && d.AngleOf(4098) == 35 && d.AngleOf(id+6) == 105, "page paste");
        var remove = d.Begin(d.Revision, view.Capture(), true);
        remove.Splice(4095, 6, Array.Empty<float>());
        session.Submit(remove);
        yield return Ready();
        Check(d.Count == n && d.AngleOf(id) == 105 && pool.Slots.Count == n, "page delete");
        for (int i = 0; i < 3; i++) { editor.Undo(); yield return Ready(); }
        Check(state == d.StateId && view.Capture().Focus == id, "structural undo");
        Log("page splice / paste / delete / undo");
        int subscriptions = Subscriptions();
        foreach (int start in new[] { id, 27473, 99465, 5157356, n - 1 })
        {
            view.Select(start, false, false);
            yield return Ready();
            sw.Restart();
            control = start == 99465;
            editor.Play();
            while (session.Stage == EditorStage.StartingPlay) yield return null;
            Log($"play {start} {session.Stage} {sw.Elapsed.TotalSeconds:F3}s");
            Check(session.Stage == EditorStage.Playing && VirtualTileRuntime.Ready && VirtualTileRuntime.StartId == start, "play");
            for (int i = start - 5; i <= Math.Min(start + 1, n - 1); i++)
                Check(pool.Owns(pool.Slots[i]) && pool.Slots[i].seqID == i, "sparse checkpoint window");
            Check(GCS.editorQuickPitchedPlaying == control && editor.playbackSpeed == (control ? Persistence.shortcutPlaySpeed / 100f : 1), "Ctrl play");
            control = false;
            yield return null;
            yield return null;
            if (start == id)
            {
                Check(!editor.floorButtonCanvas.gameObject.activeInHierarchy && PlayerSprites() == 2, "play controls / players");
                yield return AudioCheck(start, editor, session);
                ADOBase.controller.Scrub(start + 2, true);
                Log("retrying after scrub");
                yield return ADOBase.controller.ResetCustomLevel(true);
                Check(session.Stage == EditorStage.Playing && !editor.inStrictlyEditingMode && pool.Slots[GCS.checkpointNum], "retry");
                yield return null;
                yield return null;
                Log("scrub and retry");
                BurstCheck(start);
            }
            if (start == n - 1) GlowAndPortal();
            shift = start == 27473;
            if (shift) ADOBase.controller.Scrub(start + 3, true);
            int expected = shift ? ADOBase.controller.currentSeqID : start;
            editor.SwitchToEditMode();
            shift = false;
            yield return Ready();
            Check(d.StateId == state && Dirty(editor) && view.Capture().Focus == expected &&
                !VirtualTileRuntime.HasAttempt && !VirtualTileRuntime.Ready && Subscriptions() == subscriptions, "restore " + expected);
            Pins();
            yield return null;
            Check(!pool.Owns(ADOBase.controller.chosenPlanet.currfloor), "planet retained a recycled proxy");
            Check(PlayerSprites() == 0, "stale players after return");
            Log($"returned {expected} subscriptions={subscriptions}");
        }
        string backup = root + "/chart/backup.adofai";
        sw.Restart();
        AccessTools.Method(typeof(scnEditor), "SaveBackup").Invoke(editor, null);
        yield return Ready();
        Check(File.Exists(backup) && Dirty(editor) && editor.customLevel.levelPath == copy, "backup");
        Log($"backup {sw.Elapsed.TotalSeconds:F3}s");
        sw.Restart();
        editor.SaveLevel();
        yield return Ready();
        Check(!Dirty(editor) && d.SavedStateId == state, "save");
        Log($"save {sw.Elapsed.TotalSeconds:F3}s");
        string final = root + "/chart/final.adofai";
        sw.Restart();
        editor.SaveLevelAs(false, final);
        yield return Ready();
        Check(editor.customLevel.levelPath == final && !Dirty(editor), "Save As");
        Log($"edited Save As {sw.Elapsed.TotalSeconds:F3}s");
        sw.Restart();
        yield return Open(editor, final);
        var reopened = EditorSession.Current;
        Check(reopened != session && reopened.Stage == EditorStage.Editing && reopened.Document.Count == n &&
            reopened.Document.AngleOf(id) == 105 && !Dirty(editor) && leases.Count == 0 && ui.Count == 0 &&
            Subscriptions() == subscriptions, "reopen");
        Log($"reopen {sw.Elapsed.TotalSeconds:F3}s " + File.ReadLines("/proc/self/status").Single(line => line.StartsWith("VmHWM:")));
        Log($"ReadAllText={reads}, stock={fullLoads}, Encode/Copy={encodes}, redirects={redirects}, physical loops={loops}");
        Check(reads + fullLoads + encodes + redirects + loops == 0, "unexpected stock path");
        var lastPool = VirtualTileRuntime.Pool;
        reopened.Dispose();
        Check(EditorSession.Current == null && !VirtualTileRuntime.Active && Subscriptions() == 0 &&
            lastPool.Residents.Count == 0 && Field<Dictionary<int,int>>(lastPool, "leases").Count == 0, "teardown");
        yield return Devices();
        h.UnpatchAll(h.Id);
        Log("PASS");
        Application.Quit();
    }

    static IEnumerator Extension(scnEditor editor)
    {
        Potato.Main.Settings.VirtualTileMode = VirtualTileMode.On;
        string path = root + "/chart/extension.adofai";
        File.WriteAllText(path, small.Replace("\"Twirl\"", "\"KeyLimiter\"},{\"floor\":1,\"eventType\":\"Flash\""));
        yield return Open(editor, path);
        var session = EditorSession.Current;
        var type = GCS.levelEventsInfo["KeyLimiter"].type;
        Check(editor.customLevel.levelPath == path && session?.Document.CountRows(1, type, false) == 1, "extension bind");
        editor.Play();
        while (session.Stage == EditorStage.StartingPlay) yield return null;
        Check(session.Stage == EditorStage.Playing && VirtualTileRuntime.Pool.Slots[1].plusEffects.Any(
            fx => fx.sourceLevelEvent?.eventType == type) && VirtualTileRuntime.Pool.Slots[1].plusEffects.Any(
            fx => fx is ffxFlashPlus), "extension ApplyEvent");
        editor.SwitchToEditMode();
        while (session.Stage == EditorStage.Returning) yield return null;
        Check(session.Stage == EditorStage.Editing, "extension return");
        Log("registered KeyLimiter + Flash on pinned floor PASS");
    }

    static IEnumerator OverlappingSettings(scnEditor editor)
    {
        string path = root + "/chart/overlap.adofai";
        File.WriteAllText(path, small.Replace("[0,90,0,90]", "[" + string.Join(",", Enumerable.Repeat("0", 2000000)) + "]"));
        yield return Open(editor, path);
        var session = EditorSession.Current;
        var d = session.Document;
        Check(d.Count == 2000001 && d.Facade.bpm == 120, "overlap fixture");
        editor.settingsPanel.ShowPanel(E.SongSettings);
        var song = editor.settingsPanel.selectedEvent;
        var fields = editor.settingsPanel.GetPanelOfType(song).properties;
        void Enter(string key, string text)
        {
            var control = fields[key].control.GetComponentInChildren<PropertyControl_Text>(true);
            control.text = text;
            control.onEndEdit.Invoke(text);
        }
        long revision = d.Revision;
        Enter("bpm", "130");
        Check(session.Stage == EditorStage.Rebuilding && d.Facade.bpm == 130, "first BPM rebuild");
        Enter("bpm", "140");
        Check(session.Stage == EditorStage.Rebuilding && d.Facade.bpm == 140, "live BPM during rebuild");
        while (session.Stage == EditorStage.Rebuilding) yield return null;
        Check(session.Stage == EditorStage.Editing && d.Revision == revision + 2 && song == editor.settingsPanel.selectedEvent &&
            song == d.Facade.songSettings && fields["bpm"].control.text == "140" && d.Facade.bpm == 140 &&
            d.SettingsCopy(E.SongSettings).GetFloat("bpm") == 140 &&
            session.View.FlushInputs(), "automatic follow-up BPM commit");
        editor.SaveLevel();
        while (session.Stage == EditorStage.Saving) yield return null;
        Check(!Dirty(editor) && File.ReadAllText(path).Contains("\"bpm\":140"), "overlapping BPM save");
        yield return Open(editor, path);
        session = EditorSession.Current;
        Check(session.Document != d && session.Document.Facade.bpm == 140, "overlapping BPM reopen");

        editor.settingsPanel.ShowPanel(E.SongSettings);
        fields = editor.settingsPanel.GetPanelOfType(editor.settingsPanel.selectedEvent).properties;
        Enter("bpm", "135");
        Check(session.Stage == EditorStage.Rebuilding, "two-field rebuild");
        Enter("bpm", "140");
        Enter("offset", "37");
        editor.SaveLevel();
        while (session.Stage is EditorStage.Rebuilding or EditorStage.Saving) yield return null;
        Check(session.Stage == EditorStage.Editing && !Dirty(editor) && session.View.FlushInputs(), "queued save");
        yield return Open(editor, path);
        var reopened = EditorSession.Current.Document;
        Check(reopened != session.Document && reopened.Facade.bpm == 140 && reopened.Facade.offset == 37, "two-field reopen");
        session = EditorSession.Current;
        editor.settingsPanel.ShowPanel(E.SongSettings);
        fields = editor.settingsPanel.GetPanelOfType(editor.settingsPanel.selectedEvent).properties;
        Enter("bpm", "130");
        Enter("bpm", "140");
        Check(session.Stage == EditorStage.Rebuilding, "play during rebuild");
        editor.Play();
        while (session.Stage is EditorStage.Rebuilding or EditorStage.StartingPlay) yield return null;
        Check(session.Stage == EditorStage.Playing && reopened.SettingsCopy(E.SongSettings).GetFloat("bpm") == 140, "queued play");
        editor.SwitchToEditMode();
        while (session.Stage == EditorStage.Returning) yield return null;
        editor.SaveLevel();
        while (session.Stage == EditorStage.Saving) yield return null;
        Check(session.Stage == EditorStage.Editing && !Dirty(editor), "save after queued play");
        Log("audit: overlapping BPM, two fields and save/play during rebuild PASS");
    }

    static IEnumerator AuditRegressions(scnEditor editor)
    {
        string path = root + "/chart/audit.adofai";
        string backup = root + "/chart/backup.adofai";
        File.WriteAllText(path, small.Replace("[0,90,0,90]", "[" + string.Join(",", Enumerable.Repeat("0", 8200)) + "]")
            .Replace("\"bpm\":120", "\"bpm\":120,\"tileShape\":\"Short\"")
            .Replace("\"decorations\":[]", "\"decorations\":[{\"floor\":3,\"eventType\":\"AddText\",\"relativeTo\":\"Tile\"," +
                "\"depth\":0,\"decText\":\"before\",\"extension\":{\"x\":17}}]"));
        Potato.Main.Settings.VirtualTileMode = VirtualTileMode.On;
        yield return Open(editor, path);
        var session = EditorSession.Current;
        var d = session.Document;
        var view = session.View;
        IEnumerator Ready()
        {
            while (session.Stage is EditorStage.Rebuilding or EditorStage.Saving || session.BackingUp) yield return null;
            Check(session.Stage == EditorStage.Editing, "audit stage " + session.Stage);
        }
        view.Select(1, false, false);
        editor.settingsPanel.ShowPanel(E.SongSettings);
        var song = editor.settingsPanel.selectedEvent;
        foreach (float bpm in new[] { 130f, 140f })
        {
            song["bpm"] = bpm;
            Check(!view.FlushInputs(), "missed settings input " + bpm);
            yield return Ready();
            Check(song == editor.settingsPanel.selectedEvent && song == d.Facade.songSettings &&
                d.Facade.bpm == bpm && view.FlushInputs(), "settings baseline");
        }
        editor.CutDecoration(d.Facade.decorations.Single());
        yield return Ready();
        Check(d.Facade.decorations.Count == 0, "decoration cut");
        view.Select(3, false, false);
        editor.PasteDecorations();
        yield return Ready();
        Check(d.Facade.decorations.Single().floor == 3 && d.StateId == 4 && d.Revision == 6, "decoration paste");
        var saveBackup = AccessTools.Method(typeof(scnEditor), "SaveBackup");
        saveBackup.Invoke(editor, null);
        yield return Ready();
        Check(File.ReadAllText(backup).Contains("\"extension\":{\"x\":17}"), "cut/paste lost decoration extension");
        File.SetLastWriteTimeUtc(backup, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var stamp = File.GetLastWriteTimeUtc(backup);
        foreach (int id in new[] { 2, 1 })
        {
            view.Select(id, false, false);
            saveBackup.Invoke(editor, null);
            yield return Ready();
            Check(d.Revision == 9 - id && d.StateId == 4 && File.GetLastWriteTimeUtc(backup) == stamp, "selection backup");
        }
        foreach (string text in new[] { "new", "edited" })
        {
            var edit = d.Begin(d.Revision, view.Capture(), true);
            var key = d.RowAt(3, E.AddText, true, 0).Key;
            var value = d.EditCopy(key);
            value["decText"] = text;
            edit.Put(key, 0, value, true);
            session.Submit(edit);
            yield return Ready();
            saveBackup.Invoke(editor, null);
            yield return Ready();
            Check(File.ReadAllText(backup).Contains("\"decText\":\"" + text + "\"") &&
                Directory.GetFiles(root + "/chart", "backup.adofai*.bak").Length == 0, "backup replacement");
        }
        Check(d.StateId == 6, "backed-up state");
        string directory = Directory.CreateDirectory(root + "/backup-target").FullName;
        path = directory + "/audit.adofai";
        string target = directory + "/backup.adofai";
        File.WriteAllText(target, "stale");
        var change = d.Begin(d.Revision, view.Capture(), true);
        change.SetAngle(2, 45);
        session.Submit(change);
        yield return Ready();
        editor.SaveLevelAs(false, path);
        yield return Ready();
        Check(d.SavedStateId == 7 && !Dirty(editor) && editor.customLevel.levelPath == path, "backup Save As");
        editor.Undo();
        yield return Ready();
        Check(d.StateId == 6 && Dirty(editor), "backup undo");
        saveBackup.Invoke(editor, null);
        yield return Ready();
        Check(File.ReadAllText(target) == File.ReadAllText(backup), "backup destination changed");
        File.Delete(target);
        saveBackup.Invoke(editor, null);
        yield return Ready();
        Check(File.ReadAllText(target) == File.ReadAllText(backup) && Directory.GetFiles(directory, "*.bak").Length == 0,
            "deleted backup recreation");
        File.Delete(backup);
        Log("audit: retained inspector BPM, cut/paste extension, backup deduplication, relocation and recreation PASS");
        foreach (var (action, sides, turn) in new (EditorAction, int, float)[] {
            (new CreatePentagonEditorAction(), 5, 72f), (new CreateHeptagonEditorAction(), 7, 51.42857f),
            (new CreateUpsideDownPentagonEditorAction(), 5, -72f), (new CreateUpsideDownHeptagonEditorAction(), 7, -51.42857f) })
        {
            long revision = d.Revision, state = d.StateId;
            action.Execute(editor);
            yield return Ready();
            Check(d.Count == 8201 + sides && d.Revision == revision + 1 && view.Capture().Focus == sides + 1, "polygon splice");
            float angle = 0;
            for (int i = 0; i < sides; i++)
            {
                angle += turn;
                Check(Math.Abs(d.AngleOf(i + 2) - angle) < .0001f, $"polygon {turn} angle[{i}] {d.AngleOf(i + 2)} vs {angle}");
            }
            editor.Undo();
            yield return Ready();
            Check(d.Count == 8201 && d.StateId == state && view.Capture().Focus == 1, "polygon undo");
        }
        Log("audit: F5/F7 and Shift variants on 8,201 floors PASS");
        editor.settingsPanel.ShowPanel(E.TrackSettings);
        editor.settingsPanel.selectedEvent["tileShape"] = TileShape.Long;
        view.FlushInputs();
        yield return Ready();
        void Shape(bool big)
        {
            d.Store.Read(1, out var floor);
            Check(floor.StartPos.x == (big ? 1.5f : 1f) && ADOBase.lm.lm2.BigTiles == big &&
                d.Facade.tileShape == (big ? TileShape.Long : TileShape.Short), "shape history");
        }
        Shape(true);
        editor.Undo();
        yield return Ready();
        Shape(false);
        editor.Redo();
        yield return Ready();
        Shape(true);
        long before = d.Revision, saved = d.StateId;
        var history = Field<IList>(d, "undo");
        int count = history.Count;
        var paste = d.Begin(before, view.Capture(), true);
        paste.Copy(LogicalSelection.Range(3, 3), true, false, true);
        paste.Paste(LogicalSelection.Range(4, 515), true, false, true);
        session.Submit(paste);
        yield return Ready();
        Check(d.Revision > before && history.Count == count + 1 && d.Facade.decorations.Count == 513 &&
            VirtualTileRuntime.Pool.Residents.Count <= 256, "logical anchors");
        editor.Undo();
        yield return Ready();
        Check(d.StateId == saved && d.Facade.decorations.Count == 1, "logical anchor undo");
        editor.SaveLevel();
        yield return Ready();
        Check(!Dirty(editor) && File.ReadAllText(path).Contains("\"extension\":{\"x\":17}"), "extension save");
        yield return Open(editor, path);
        var reopened = EditorSession.Current.Document;
        Check(reopened != d && reopened.Facade.bpm == 140 && reopened.Facade.decorations.Single().GetString("decText") == "edited",
            "settings and decoration reopen");
        Log("audit: shape undo/redo, 513 logical anchors and save/reopen PASS");
    }

    static IEnumerator Entries(scnEditor editor)
    {
        string path = root + "/chart/small.adofai";
        while (EditorSession.Current == null && VirtualEditor.Busy) yield return null;
        var session = EditorSession.Current;
        Check(Field<bool>(editor, "fromScnGame") && session?.Document.Count == 5, "game-to-editor route");
        session.View.Select(2, false, false);
        var prior = session.Document;
        var offsets = Field<List<GameObject>>(editor, "floorConnectorGOs");
        var history = Field<IList>(prior, "undo");
        int count = history.Count;
        void Preserved()
        {
            Check(session == EditorSession.Current && session.Document == prior && session.Stage == EditorStage.Editing &&
                session.View.Capture().Focus == 2 && editor.customLevel.levelPath == path && history.Count == count &&
                ReferenceEquals(offsets, Field<List<GameObject>>(editor, "floorConnectorGOs")) &&
                Persistence.GetLastOpenedLevel() == path, "open rollback");
        }
        var cancel = Open(editor, path);
        Check(cancel.MoveNext(), "cancel yield");
        (cancel as IDisposable)?.Dispose();
        Preserved();
        string broken = root + "/broken.adofai";
        File.WriteAllText(broken, small.Replace("\"Twirl\"", "\"UnsupportedAction\""));
        yield return Open(editor, broken);
        Preserved();
        File.WriteAllText(broken, small.Replace("\"decorations\":[]", "\"decorations\":[{\"floor\":1,\"eventType\":\"Bookmark\"}]"));
        yield return Open(editor, broken);
        Preserved();
        var faults = new Harmony("tests.player.faults");
        faults.Patch(AccessTools.Method(typeof(VirtualFloorRenderer), "Prepare"), prefix: new HarmonyMethod(typeof(PlayerCheck), nameof(FailRenderer)));
        try { yield return Open(editor, path); }
        finally { faults.UnpatchAll(faults.Id); }
        Preserved();
        Check(VirtualTileRuntime.Reason.Contains("Injected renderer"), "renderer fault not reached");
        foreach (string name in new[] { "../escape.adofai", "link.adofai", "too-large.adofai", "sub/level.adofai" })
        {
            string zip = root + "/test.zip";
            using (var output = File.Create(zip))
            using (var archive = new ZipArchive(output, ZipArchiveMode.Create))
            {
                var item = archive.CreateEntry(name);
                if (name.StartsWith("link.")) item.ExternalAttributes = unchecked((int)0xa1ff0000);
                using var writer = new StreamWriter(item.Open());
                writer.Write(small);
            }
            if (name.StartsWith("too-"))
                using (var file = File.OpenWrite(zip)) file.SetLength((2L << 30) + 1);
            yield return Open(editor, zip);
            if (!name.StartsWith("sub/")) Preserved();
            else Check(EditorSession.Current != session && editor.customLevel.levelPath.EndsWith(name), "zip");
        }
        session = EditorSession.Current;
        editor.OpenRecent();
        while (session == EditorSession.Current && session.Stage == EditorStage.Opening) yield return null;
        Check(session != EditorSession.Current && EditorSession.Current.Document.Count == 5, "recent");
        session = EditorSession.Current;
        editor.levelLinkInput.text = new Uri(path).AbsoluteUri;
        AccessTools.Method(typeof(scnEditor), "OpenLevelFromURL", new[] { typeof(CancellationToken) })
            .Invoke(editor, new object[] { CancellationToken.None });
        while (Field<bool>(editor, "downloadingLevel")) yield return null;
        Check(editor.customLevel.levelPath == path && session != EditorSession.Current, "URL");
        // Serve exactly one chart over loopback. The URL resolver and DownloadHandlerFile run unchanged.
        var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        try
        {
            var request = Task.Run(() =>
            {
                using var client = server.AcceptTcpClient();
                client.ReceiveTimeout = 5000;
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream);
                while (!string.IsNullOrEmpty(reader.ReadLine())) { }
                string body = small.Replace("120", "123");
                byte[] response = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n" + body);
                stream.Write(response, 0, response.Length);
            });
            editor.levelLinkInput.text = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/level.adofai";
            AccessTools.Method(typeof(scnEditor), "OpenLevelFromURL", new[] { typeof(CancellationToken) })
                .Invoke(editor, new object[] { CancellationToken.None });
            while (Field<bool>(editor, "downloadingLevel")) yield return null;
            Check(request.IsCompleted && !request.IsFaulted && EditorSession.Current.Document.Facade.bpm == 123, "loopback URL");
        }
        finally { server.Stop(); }
        // The UI locks the switch while a session owns the sparse LevelData.
        EditorSession.Current.Dispose();
        Potato.Main.Settings.VirtualTileMode = VirtualTileMode.Off;
        yield return Open(editor, path);
        Check(EditorSession.Current == null && editor.floors.Count == 5 && editor.floors[1].seqID == 1, "virtual to stock");
        var stock = editor.floors.Select(f => (f.entryTime, f.speed, f.isCCW, f.midSpin)).ToArray();
        yield return HitFixture(editor, false);
        Potato.Main.Settings.VirtualTileMode = VirtualTileMode.On;
        yield return Open(editor, path);
        session = EditorSession.Current;
        Check(session.Document.Count == 5 && session.Document.AngleOf(2) == 90, "stock to On");
        for (int i = 0; i < stock.Length; i++)
        {
            session.Document.Store.Read(i, out var f);
            Check(stock[i] == (f.EntryTime, f.Speed, f.CCW, f.MidSpin), "small stock timing " + i);
        }
        int subscriptions = Subscriptions();
        for (int i = 0; i < 20; i++)
        {
            editor.Play();
            while (session.Stage == EditorStage.StartingPlay) yield return null;
            Check(session.Stage == EditorStage.Playing, "small play");
            editor.SwitchToEditMode();
            while (session.Stage == EditorStage.Returning) yield return null;
            Check(session.Stage == EditorStage.Editing && Subscriptions() == subscriptions, "small return");
        }
        Log("20 play/return cycles, HTTP and virtual/stock replacement");
        for (int i = 0; i < 101; i++)
        {
            var doc = session.Document;
            var cmd = doc.Begin(doc.Revision, session.View.Capture(), true);
            cmd.SetAngle(2, i % 2 == 0 ? 105 : 90);
            session.Submit(cmd);
            while (session.Stage == EditorStage.Rebuilding) yield return null;
            Check(doc.AngleOf(2) == (i % 2 == 0 ? 105 : 90) && Field<IList>(doc, "undo").Count <= 100, "history cap");
        }
        long state = session.Document.StateId;
        faults.Patch(AccessTools.Method(typeof(EditorDocument), "WriteTemp"), postfix: new HarmonyMethod(typeof(PlayerCheck), nameof(AfterWrite)));
        try
        {
            foreach (bool race in new[] { false, true })
            {
                externalWrite = race;
                bool? saved = null;
                session.Save(SaveKind.Save, null, result => saved = result);
                while (!saved.HasValue) yield return null;
                Check(!saved.Value && Dirty(editor) && session.Stage == EditorStage.Editing && session.Document.StateId == state &&
                    editor.customLevel.levelPath == path && File.ReadAllText(path) == small + (race ? " " : "") &&
                    Directory.GetFiles(root + "/chart", ".potato-*.tmp").Length == 0, "failed save rollback");
            }
        }
        finally { faults.UnpatchAll(faults.Id); }
        editor.SaveLevelAs(false, root + "/chart/recovered.adofai");
        while (session.Stage == EditorStage.Saving) yield return null;
        Check(!Dirty(editor) && session.Document.SavedStateId == state && File.Exists(root + "/chart/recovered.adofai"), "save recovery");
        Log("101 edits, write fault, external change and Save As recovery");
        editor.ExportLevel(false);
        using (var zip = new ZipArchive(File.OpenRead(root + "/new.adofai.adozip")))
        using (var main = zip.GetEntry("main.adofai").Open())
        using (var copy = new MemoryStream())
        {
            main.CopyTo(copy);
            Check(File.ReadAllBytes(editor.customLevel.levelPath).SequenceEqual(copy.ToArray()), "local export");
        }
        editor.NewLevel();
        while (EditorSession.Current.Stage == EditorStage.Opening || EditorSession.Current.Stage == EditorStage.Saving) yield return null;
        Check(EditorSession.Current.Document.Count == 11 && editor.customLevel.levelPath == root + "/new.adofai", "NewLevel");
        session = EditorSession.Current;
        session.View.Select(0, false, false);
        editor.CreateFloorWithCharOrAngle(999, '!', true, true);
        while (session.Stage == EditorStage.Rebuilding) yield return null;
        Check(session.Document.Count == 12 && session.Document.AngleOf(1) == 999, "first midspin");
        editor.CreateFloorWithCharOrAngle(0, 'U');
        while (session.Stage == EditorStage.Rebuilding) yield return null;
        Check(session.Document.Count == 13 && session.Document.AngleOf(2) == 90, "Up character input");
        editor.SaveLevelAs(false, root + "/chart/angles.adofai");
        while (session.Stage == EditorStage.Saving) yield return null;
        Log("small stock timing, export bytes, NewLevel 11 → 12 → 13, midspin and Up PASS");
        Log("additive fromScnGame, cancel/fault rollback, ZIP safe/traversal/oversize, recent, file URL, NewLevel");
    }
}
#endif
