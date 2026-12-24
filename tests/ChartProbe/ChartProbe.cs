using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityModManagerNet;
using Clock = System.Diagnostics.Stopwatch;

// Opens one copied chart in the editor, plays it with autoplay, records a song range or screenshots and quits.
// Does nothing unless the game was started with -chartProbe and -chartProbeLabel.
public static class ChartProbe
{
    internal static Request Current;

    public static bool Load(UnityModManager.ModEntry mod)
    {
        var args = Environment.GetCommandLineArgs();
        string path = Value(args, "-chartProbe"), label = Value(args, "-chartProbeLabel");
        if (path == null && label == null) return true;
        try
        {
            Current = new Request(path, label);
            var host = new GameObject("ChartProbe");
            UnityEngine.Object.DontDestroyOnLoad(host);
            host.AddComponent<ProbeRunner>();
            return true;
        }
        catch (Exception e)
        {
            Debug.LogError("ChartProbe RESULT FAIL request: " + e.Message);
            return false;
        }
    }

    static string Value(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        if (i < 0) return null;
        return i + 1 < args.Length ? args[i + 1] : "";
    }
}

// The file written by probe.sh prepare. Every capture in one directory reads the same request.
// probe.sh checks the same limits before copying; keep both in step.
internal sealed class Request
{
    public readonly string Chart, Frames, Log, Label, Sha;
    public readonly double From, To, Settle;
    public readonly bool Uncapped;
    // Song times for a visual request, or null for a timing request.
    public readonly double[] Shots;

    public Request(string path, string label)
    {
        if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path)) throw new ArgumentException("-chartProbe needs an absolute request path");
        if (string.IsNullOrEmpty(label) || !label.All(c => c < 128 && (char.IsLetterOrDigit(c) || c == '-' || c == '_')))
            throw new ArgumentException("-chartProbeLabel needs letters, digits, - or _");
        var values = File.ReadAllLines(path).Select(line => line.Split(new[] { '=' }, 2)).Where(p => p.Length == 2)
            .ToDictionary(p => p[0], p => p[1]);
        string root = Path.GetDirectoryName(Path.GetFullPath(path)), copy = Path.Combine(root, "chart") + Path.DirectorySeparatorChar;
        Chart = Path.GetFullPath(copy + values["chart"]);
        // Only the disposable copy is accepted. The editor can write next to the chart it has open.
        if (!Chart.StartsWith(copy, StringComparison.Ordinal) || !File.Exists(Chart))
            throw new ArgumentException("chart is not a file in " + copy);
        double Number(string key) => double.Parse(values[key], NumberStyles.Float, CultureInfo.InvariantCulture);
        if (values.TryGetValue("shots", out string shots))
        {
            Shots = shots.Split(' ').Select(t => double.Parse(t, NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray();
            if (Shots.Length > 20 || Shots[0] < 0 || !(Shots[Shots.Length - 1] < 36000) || Shots.Skip(1).Zip(Shots, (b, a) => b - a).Any(gap => !(gap >= .5 - 1e-9)))
                throw new ArgumentException("use up to 20 increasing shot times below 36000, at least 0.5 seconds apart");
        }
        From = Shots?[0] ?? Number("from");
        To = Shots?[Shots.Length - 1] ?? Number("to");
        Settle = Number("settle");
        if (!(From >= 0 && (Shots != null || To > From) && To < 36000 && Settle >= 1 && Settle <= 600))
            throw new ArgumentException("use 0 <= from < to < 36000 and settle from 1 to 600");
        if (values["uncapped"] != "0" && values["uncapped"] != "1") throw new ArgumentException("uncapped must be 0 or 1");
        Uncapped = values["uncapped"] == "1";
        Sha = values["sha256"];
        Label = label;
        Frames = Path.Combine(root, label + ".tsv");
        Log = Path.Combine(root, label + ".log");
        if (File.Exists(Frames) || File.Exists(Log)) throw new ArgumentException("label already used: " + label);
    }
}

internal sealed class ProbeRunner : MonoBehaviour
{
    struct Frame
    {
        public long Ticks;
        public double Song;
        public int Unity, Tile;
        public bool Focused;
    }

    static readonly WaitForEndOfFrame End = new WaitForEndOfFrame();
    readonly Request request = ChartProbe.Current;
    readonly long started = Clock.GetTimestamp();
    StreamWriter log;
    Frame[] frames;
    int count, errors, collections;
    bool finished;
    readonly List<Texture2D> images = new List<Texture2D>();
    IEnumerator run;
    Coroutine guard;
    Action restore;
    // Playback watch. The deadline is zero while the chart is not playing.
    double furthest;
    long advanced, deadline;
    int still;

    static double Ms(long ticks) => ticks * 1000.0 / Clock.Frequency;
    static string F(FormattableString text) => FormattableString.Invariant(text);

    void Log(string text)
    {
        string line = F($"{Ms(Clock.GetTimestamp() - started):F3} {text}");
        log.WriteLine(line);
        Debug.Log("ChartProbe " + line);
    }

    static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    void Start()
    {
        try { log = new StreamWriter(new FileStream(request.Log, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true }; }
        catch (Exception e)
        {
            Debug.LogError("ChartProbe RESULT FAIL log: " + e.Message);
            return;
        }
        Application.logMessageReceived += Message;
        run = Run();
        guard = StartCoroutine(Guard());
    }

    // The end-of-frame loop can stop with the song or with rendering, so the limits are checked here.
    void Update()
    {
        if (deadline == 0) return;
        long now = Clock.GetTimestamp();
        var conductor = ADOBase.conductor;
        double song = conductor ? conductor.songposition_minusi : furthest;
        if (song > furthest)
        {
            furthest = song;
            advanced = now;
            still = 0;
        }
        // Several frames must agree, because one long frame can end before the conductor updates.
        else still++;
        string failure = still >= 10 && Ms(now - advanced) > 10000 ? F($"song stalled at {furthest:F3}") :
            now > deadline ? F($"playback took too long, song={song:F3}") : null;
        if (failure == null) return;
        StopCoroutine(guard);
        StartCoroutine(Finish(failure));
    }

    void Watch(scrConductor conductor)
    {
        furthest = conductor.songposition_minusi;
        advanced = Clock.GetTimestamp();
        double seconds = 60 + 2 * Math.Max(0, request.To - furthest) / Math.Max(.01, conductor.song.pitch);
        deadline = advanced + (long)(seconds * Clock.Frequency);
    }

    void Message(string text, string stack, LogType type)
    {
        if (type != LogType.Exception && type != LogType.Error || errors++ >= 20) return;
        log.WriteLine(F($"{Ms(Clock.GetTimestamp() - started):F3} game-{type} {text.Replace('\n', ' ')}"));
    }

    // Steps the run by hand so that any exception still ends in a result line and a normal quit.
    IEnumerator Guard()
    {
        string failure = null;
        while (true)
        {
            object step = null;
            try
            {
                if (!run.MoveNext()) break;
                step = run.Current;
            }
            catch (Exception e)
            {
                failure = e.Message.Replace('\n', ' ');
                break;
            }
            yield return step;
        }
        yield return Finish(failure);
    }

    IEnumerator Finish(string failure)
    {
        deadline = 0;
        try { WriteFrames(); }
        catch (Exception e) { failure ??= "frame file: " + e.Message; }
        Log(F($"frames count={count} game-errors={errors}"));

        var editor = scnEditor.instance;
        if (editor && editor.playMode)
        {
            try { editor.SwitchToEditMode(); }
            catch (Exception e) { failure ??= "return to editor: " + e.Message; }
            yield return new WaitForSecondsRealtime(1);
        }
        restore?.Invoke();
        Log(failure == null ? "RESULT PASS" : "RESULT FAIL " + failure);
        Application.logMessageReceived -= Message;
        log.Dispose();
        finished = true;
        // The chart is a disposable copy, so the unsaved changes prompt must not hold the game open.
        if (editor) typeof(scnEditor).GetField("forceQuit", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(editor, true);
        Application.Quit(failure == null ? 0 : 1);
    }

    void OnApplicationQuit()
    {
        if (finished || log == null) return;
        restore?.Invoke();
        Application.logMessageReceived -= Message;
        Log("RESULT FAIL game closed before the capture finished");
        log.Dispose();
        finished = true;
    }

    IEnumerator Run()
    {
        Log(F($"request mode={(request.Shots == null ? "timing" : "visual")} label={request.Label} from={request.From} to={request.To} settle={request.Settle} uncapped={request.Uncapped} sha256={request.Sha}"));
        Log("waiting for the main menu");
        var wait = Clock.StartNew();
        while (SceneManager.GetActiveScene().name != "scnLevelSelect" || !ADOBase.controller || GCS.levelEventsInfo == null)
        {
            Check(wait.Elapsed.TotalSeconds < 180, "main menu timeout in scene " + SceneManager.GetActiveScene().name);
            yield return null;
        }
        yield return new WaitForSecondsRealtime(2);
        Log("menu ready");

        // Opening a chart changes the editor's recent file. Put back the player's own values and settings on every exit.
        string[] keys = { "lastUsedFolder", "lastOpenedLevel" };
        var saved = keys.Select(k => PlayerPrefs.HasKey(k) ? PlayerPrefs.GetString(k) : null).ToArray();
        var (auto, vsync, target) = (RDC.auto, QualitySettings.vSyncCount, Application.targetFrameRate);
        restore = () =>
        {
            for (int i = 0; i < keys.Length; i++)
                if (saved[i] == null) PlayerPrefs.DeleteKey(keys[i]);
                else PlayerPrefs.SetString(keys[i], saved[i]);
            PlayerPrefs.Save();
            (RDC.auto, QualitySettings.vSyncCount, Application.targetFrameRate) = (auto, vsync, target);
        };
        ADOBase.controller.GoToLevelEditor();
        wait.Restart();
        while (!scnEditor.instance || !scnEditor.instance.initialized)
        {
            Check(wait.Elapsed.TotalSeconds < 120, "editor timeout");
            yield return null;
        }
        yield return new WaitForSecondsRealtime(1);
        Log("editor ready");
        foreach (object step in Open()) yield return step;
        foreach (object step in Play()) yield return step;
        foreach (object step in request.Shots == null ? Capture() : Visual()) yield return step;
        deadline = 0;
        Setup("after");
        if (request.Shots == null) Report();
    }

    IEnumerable Open()
    {
        var editor = scnEditor.instance;
        Log("loading");
        long open = Clock.GetTimestamp();
        editor.OpenLevel(request.Chart);
        while (editor.isLoading || editor.customLevel.levelPath != request.Chart || editor.floors.Count < 2)
        {
            Check(editor.isLoading || !editor.notificationPopupContainer.activeSelf, "chart did not open: " + editor.notificationPopupContent.text);
            Check(Ms(Clock.GetTimestamp() - open) < 600000, "chart loading timeout");
            yield return null;
        }
        Log(F($"chart loaded ms={Ms(Clock.GetTimestamp() - open):F3} tiles={editor.floors.Count}"));

        string song = editor.levelData.songFilename;
        if (string.IsNullOrEmpty(song)) Log("song none");
        else
        {
            Check(File.Exists(Path.Combine(Path.GetDirectoryName(request.Chart), song)), "song file missing: " + song);
            string name = Path.GetFileName(song) + "*external";
            AudioClip clip;
            while (!(clip = ADOBase.conductor.song.clip) || clip.name != name || clip.loadState == AudioDataLoadState.Loading)
            {
                Check(Ms(Clock.GetTimestamp() - open) < 600000, "song loading timeout");
                yield return null;
            }
            Log(F($"song loaded ms={Ms(Clock.GetTimestamp() - open):F3} length={clip.length:F3} state={clip.loadState}"));
        }
        yield return new WaitForSecondsRealtime((float)request.Settle);
        if (editor.notificationPopupContainer.activeSelf)
            Log("warning: an editor message is open and may cover the chart: " + editor.notificationPopupContent.text.Replace('\n', ' '));
        Log("ready");
    }

    IEnumerable Play()
    {
        var editor = scnEditor.instance;
        var c = ADOBase.controller;
        var conductor = ADOBase.conductor;
        // Reserve the buffer before playback. Nothing is written to disk until playback ends.
        frames = new Frame[request.Shots?.Length ?? (int)Math.Min(4000000, (request.To - request.From + 2) * 2000)];
        for (int i = 0; i < frames.Length; i += 64) frames[i].Unity = -1;
        if (request.Uncapped)
        {
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
        }
        RDC.auto = true;
        long call = Clock.GetTimestamp();
        editor.Play();
        Log(F($"play call ms={Ms(Clock.GetTimestamp() - call):F3}"));
        Check(!GCS.editorQuickPitchedPlaying, "Ctrl or Command was held, so playback speed changed");
        string shown = null;
        double next = 0;
        while (true)
        {
            // Look the objects up again in case Play replaced them.
            c = ADOBase.controller;
            conductor = ADOBase.conductor;
            bool ready = c && conductor && editor.playMode && conductor.hasSongStarted && State(c) == States.PlayerControl;
            string status = Status(editor, c, conductor);
            double waited = Ms(Clock.GetTimestamp() - call);
            if (status != shown || waited >= next)
            {
                Log(F($"starting {status} song={(conductor ? conductor.songposition_minusi : double.NaN):F3} audio-time={(conductor && conductor.song ? conductor.song.time : float.NaN):F3}"));
                shown = status;
                next = waited + 10000;
            }
            if (ready) break;
            Check(waited < 120000, "playback timeout: " + status);
            yield return null;
        }
        Log(F($"playing ms={Ms(Clock.GetTimestamp() - call):F3} song={conductor.songposition_minusi:F6}"));
        Watch(conductor);
        Setup("before");
        yield return End;
    }

    IEnumerable Capture()
    {
        var c = ADOBase.controller;
        var conductor = ADOBase.conductor;
        while (conductor.songposition_minusi < request.From)
        {
            Playing(c);
            yield return End;
        }
        collections = GC.CollectionCount(0);
        while (true)
        {
            Playing(c);
            Check(count < frames.Length, "frame buffer full; use a shorter range");
            if (Record(c, conductor) >= request.To) break;
            yield return End;
        }
        collections = GC.CollectionCount(0) - collections;
    }

    // Takes the first finished frame at or after each time. Images are encoded after playback to avoid long frames.
    IEnumerable Visual()
    {
        var c = ADOBase.controller;
        var conductor = ADOBase.conductor;
        foreach (double target in request.Shots)
        {
            while (true)
            {
                Playing(c);
                if (conductor.songposition_minusi >= target) break;
                yield return End;
            }
            var image = ScreenCapture.CaptureScreenshotAsTexture();
            Check(image, "screenshot failed");
            images.Add(image);
            double late = Record(c, conductor) - target;
            Log(F($"shot {count} target={target:F3} late={late:F6} size={image.width}x{image.height}"));
            if (late > .1) Log("warning: this shot is more than 0.1 s late");
            yield return End;
        }
    }

    double Record(scrController c, scrConductor conductor)
    {
        double song = conductor.songposition_minusi;
        frames[count++] = new Frame { Ticks = Clock.GetTimestamp(), Song = song, Unity = Time.frameCount,
            Tile = c.currentSeqID, Focused = Application.isFocused };
        return song;
    }

    // The editor leaves scrController disabled, so its currentState field stays stale. The state machine is live.
    // Before the first state is set, reading it throws.
    static States State(scrController c) => c.stateMachine.GetState() is States state ? state : States.None;

    static string Status(scnEditor editor, scrController c, scrConductor conductor) =>
        (c ? $"state={State(c)} cached-state={c.currentState} controller-enabled={c.isActiveAndEnabled} paused={c.paused}" : "controller=missing") +
        (conductor ? $" song-started={conductor.hasSongStarted} conductor-enabled={conductor.isActiveAndEnabled} audio-playing={conductor.song && conductor.song.isPlaying}" : " conductor=missing") +
        $" play-mode={c && editor.playMode} editing={editor.inStrictlyEditingMode} focused={Application.isFocused}";

    static void Playing(scrController c)
    {
        Check(!c.paused, "playback was paused");
        // Runs every timed frame, so build the message only on failure.
        var state = State(c);
        if (state != States.PlayerControl) throw new Exception("playback left the chart early in state " + state);
        Check(RDC.auto, "autoplay was turned off");
    }

    // These values must match between the captures being compared, apart from the mod under test.
    void Setup(string when)
    {
        var conductor = ADOBase.conductor;
        Log(F($"setup {when} screen={Screen.width}x{Screen.height} mode={Screen.fullScreenMode} hz={Screen.currentResolution.refreshRateRatio.value:F2} vsync={QualitySettings.vSyncCount} target={Application.targetFrameRate} pitch={conductor.song.pitch} input-offset={scrConductor.calibration_i} old-auto={RDC.useOldAuto} audio-playing={conductor.song.isPlaying} audio-time={conductor.song.time:F3}"));
        if (when != "before") return;
        Log($"system release={Releases.releaseNumber} unity={Application.unityVersion} os={SystemInfo.operatingSystem} cpu={SystemInfo.processorType} " +
            $"gpu={SystemInfo.graphicsDeviceName} api={SystemInfo.graphicsDeviceType}");
        Log("mods " + string.Join(", ", UnityModManager.modEntries.Where(m => m.Active).Select(m => m.Info.Id + " " + m.Info.Version)
            .OrderBy(s => s, StringComparer.Ordinal)));
    }

    void Report()
    {
        Check(count > 1, "range holds fewer than two frames");
        var times = new double[count - 1];
        int unfocused = 0, back = 0;
        for (int i = 0; i < count; i++)
        {
            if (!frames[i].Focused) unfocused++;
            if (i == 0) continue;
            times[i - 1] = Ms(frames[i].Ticks - frames[i - 1].Ticks);
            if (frames[i].Song < frames[i - 1].Song) back++;
        }
        double total = Ms(frames[count - 1].Ticks - frames[0].Ticks);
        Array.Sort(times);
        Log(F($"sample song={frames[0].Song:F6}-{frames[count - 1].Song:F6} intervals={times.Length} ms={total:F3} fps={times.Length * 1000 / total:F2} median={times[times.Length / 2]:F3} p99={times[times.Length * 99 / 100]:F3} max={times[times.Length - 1]:F3} gc={collections} song-backwards={back} unfocused={unfocused}"));
        if (unfocused > 0) Log("warning: the game lost focus during the sample");
    }

    void WriteFrames()
    {
        if (count == 0) return;
        using var file = new StreamWriter(new FileStream(request.Frames, FileMode.CreateNew, FileAccess.Write));
        file.WriteLine("frame\tmono_ms\tsong_s\ttile\tfocused" + (request.Shots == null ? "" : "\ttarget_s\timage"));
        for (int i = 0; i < count; i++)
        {
            ref var f = ref frames[i];
            file.Write(F($"{f.Unity}\t{Ms(f.Ticks - started):F4}\t{f.Song:F6}\t{f.Tile}\t{(f.Focused ? 1 : 0)}"));
            if (request.Shots != null)
            {
                string name = F($"{request.Label}-{i + 1:00}.png");
                using (var png = new FileStream(Path.Combine(Path.GetDirectoryName(request.Frames), name), FileMode.CreateNew))
                {
                    var bytes = images[i].EncodeToPNG();
                    png.Write(bytes, 0, bytes.Length);
                }
                file.Write(F($"\t{request.Shots[i]}\t{name}"));
            }
            file.WriteLine();
        }
    }
}
