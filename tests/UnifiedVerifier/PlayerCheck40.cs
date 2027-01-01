#if PLAYER
using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Threading;
using HarmonyLib;
using Potato;
using UnityEngine;
using Clock = System.Diagnostics.Stopwatch;
using Runtime = Potato.VirtualTileRuntime;
using Object = UnityEngine.Object;

public static partial class PlayerCheck
{
    static object[] Chunks(VirtualFloorRenderer renderer) =>
        Field<Array>(Field<VirtualDrawBuffers>(renderer, "buffers"), "chunks").Cast<object>().Take(renderer.LastDraws).ToArray();

    static IEnumerator RenderFixture(scnEditor editor)
    {
        var path = root + "/chart/render.adofai";
        File.WriteAllText(path, small.Replace("\"Twirl\"}", "\"Twirl\"},{\"eventType\":\"Hold\",\"floor\":2,\"duration\":1," +
            "\"distanceMultiplier\":50},{\"eventType\":\"EditorComment\",\"floor\":3,\"comment\":\"test\"}"));
        Potato.Main.Settings.VirtualTileMode = VirtualTileMode.On;
        Persistence.markFloorWithComment = true;
        yield return Open(editor, path);
        yield return null;
        yield return null;
        var renderer = Field<VirtualFloorRenderer>(EditorSession.Current.View, "renderer");
        bool hold = false, comment = false, icon = false;
        foreach (var chunk in Chunks(renderer))
        {
            var state = Field<VirtualDrawBuffers.State>(chunk, "State");
            if (state.Hold.Segments > 0)
            {
                var mesh = Field<Mesh>(chunk, "Mesh");
                hold = mesh.vertexCount == state.Hold.Segments * 2 + 2 && mesh.triangles.Length == state.Hold.Segments * 6 &&
                    state.Hold.StartAlpha > 0 && state.Hold.EndAlpha > 0;
            }
            comment |= state.Comment.Equals(new Color(131f / 255, 0, 1, .46f));
            icon |= state.Icon && state.Icon != ADOBase.gc.tex_clear && state.IconScale > 0;
        }
        Check(hold && icon && comment, $"editor hold={hold} icon={icon} comment={comment}");
        Log("editor hold strip, icon and comment PASS");
    }

    static void StaticReplay(scnEditor editor, IEditorView view)
    {
        var r = Field<VirtualFloorRenderer>(view, "renderer");
        Replay(editor.camera, r, i => view.Select(i % 2 + 1, false, false), "editor selection");
        view.Select(0, false, false);
    }

    static void Replay(Camera camera, VirtualFloorRenderer r, Action<int> step, string label)
    {
        var end = (Action<Camera>)AccessTools.Method(typeof(VirtualFloorRenderer), "EndCamera").CreateDelegate(typeof(Action<Camera>), r);
        var buffers = Field<VirtualDrawBuffers>(r, "buffers");
        void Frame(int pass)
        {
            r.Draw(camera, 0, Time.frameCount, pass);
            end(camera);
        }
        for (int i = 0; i < 10; i++) Frame(i);
        int uploads = buffers.Uploads, bodies = r.LastBodiesDrawn;
        var sw = new Clock();
        for (int i = 0; i < 100; i++)
        {
            step(i);
            sw.Start();
            Frame(i);
            sw.Stop();
            Check(bodies > 0 && bodies == r.LastBodiesDrawn && uploads == buffers.Uploads && r.LastNodesVisited == 0,
                $"{label} step={i}, bodies={bodies}/{r.LastBodiesDrawn}, uploads={uploads}/{buffers.Uploads}, nodes={r.LastNodesVisited}, mask={camera.cullingMask}");
        }
        Log($"{label} replay {sw.Elapsed.TotalMilliseconds/100:F5} ms, {bodies} bodies, 0 uploads / tree visits PASS");
    }

    static void GlowAndPortal()
    {
        var floor = Runtime.Pool.Slots[Runtime.PortalId];
        var portal = floor.GetComponentsInChildren<scrPortalParticles>(true).Single();
        var r = (VirtualFloorRenderer)AccessTools.Field(typeof(Runtime), "renderer").GetValue(null);
        var buffers = Field<VirtualDrawBuffers>(r, "buffers");
        var camera = new GameObject("Capture").AddComponent<Camera>();
        camera.enabled = false;
        camera.transform.position = new Vector3(0, 0, -10);
        camera.orthographic = true;
        camera.orthographicSize = 2;
        camera.backgroundColor = Color.black;
        camera.clearFlags = CameraClearFlags.SolidColor;
        var target = RenderTexture.GetTemporary(256, 256, 24);
        var pixels = new Texture2D(256, 256, TextureFormat.RGB24, false);
        camera.targetTexture = target;
        var native = new GameObject("Stock glow").AddComponent<SpriteRenderer>();
        var source = floor.topGlow;
        native.sprite = source.sprite;
        native.sharedMaterial = source.sharedMaterial;
        native.transform.localScale = source.transform.localScale;
        native.color = new Color(1, 1, 1, .4f);
        native.gameObject.layer = 29;
        camera.cullingMask = 1 << 29;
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
            var stock = Capture();
            native.enabled = false;
            Check(stock.Any(b => b > 0) && Capture().All(b => b == 0), "capture control");
            Runtime.Sample(floor.seqID, floor.entryTime, out var f, out var p);
            p.Position = p.Euler = Vector3.zero;
            p.Scale = Vector3.one;
            p.Color = Color.magenta;
            p.Body = p.Top = true;
            p.DisableGlow = p.Bottom = false;
            p.Opacity = .5f;
            p.Glow = 1;
            r.ResetAttempt();
            buffers.Begin();
            r.EditorTree.Frustum.Set(camera.projectionMatrix * camera.worldToCameraMatrix);
            AccessTools.Field(r.GetType(), "mask").SetValue(r, -1);
            AccessTools.Field(r.GetType(), "dimensions").SetValue(r, ADOBase.controller.baseFloorDimensions);
            AccessTools.Method(r.GetType(), "Emit").Invoke(r, new object[] { f, p, true, 0f });
            buffers.Flush();
            var chunks = Field<Array>(buffers, "chunks").Cast<object>().Take(buffers.Draws).ToArray();
            var glow = chunks.Single(c => Field<VirtualDrawBuffers.State>(c, "State").Glow);
            var state = Field<VirtualDrawBuffers.State>(glow, "State");
            Check(state.Color.Equals(native.color) && state.Order == p.Order + 10 && state.Layer == 14, "glow tint / order");
            var body = chunks.Single(c => Field<VirtualDrawBuffers.State>(c, "State").Portal == floor);
            int order = Field<MeshRenderer>(body, "Renderer").sortingOrder;
            Check(portal.glowSprite.sortingOrder == order + 1 && portal.ps.GetComponent<ParticleSystemRenderer>().sortingOrder == order + 2 &&
                portal.cap.sortingOrder == order + 3 && portal.icon.sortingOrder == order + 4, "portal children");
            var go = Field<GameObject>(glow, "Owner");
            go.layer = 29;
            var actual = Capture();
            go.layer = state.Layer;
            int diff = stock.Where((b, i) => b != actual[i]).Count();
            Check(diff == 0, $"glow RGB differences {diff}, native scale {native.transform.localScale}");
            Log($"Seedbean portal {order}+1..4, glow {native.transform.localScale} white alpha .4, 256x256 RGB exact PASS");
        }
        finally
        {
            r.ResetAttempt();
            camera.targetTexture = null;
            RenderTexture.ReleaseTemporary(target);
            Object.Destroy(pixels);
            Object.Destroy(native.gameObject);
            Object.Destroy(camera.gameObject);
        }
    }

    static int audible;
    static void ObserveAudio(float[] __0)
    {
        foreach (var sample in __0)
            if (Math.Abs(sample) > .00001f) { Interlocked.Increment(ref audible); break; }
    }

    // Model Quartz stretching the countdown while leaving the song on its original timeline.
    static double scrubPosition;
    static void ShiftSeek(ref double newTime)
    {
        scrubPosition = newTime;
        newTime -= .726;
    }
    static void RestoreClock(scrConductor __instance) => __instance.dspTimeSong -= .726 / __instance.song.pitch;

    static void CheckDeferredScrub(int start)
    {
        var observer = new Harmony("tests.scrub");
        scrubPosition = double.NaN;
        observer.Patch(AccessTools.Method(typeof(scrConductor), "ScrubMusicToTime"),
            prefix: new HarmonyMethod(typeof(PlayerCheck), nameof(ShiftSeek)),
            postfix: new HarmonyMethod(typeof(PlayerCheck), nameof(RestoreClock)));
        try
        {
            ADOBase.controller.Scrub(start, true);
            var c = ADOBase.conductor;
            double position = (c.dspTime + .1 - c.dspTimeSong) * c.song.pitch - c.addoffset;
            Check(Math.Abs(position - scrubPosition) < .00001, "deferred seek lost countdown correction");
        }
        finally { observer.UnpatchAll(observer.Id); }
    }

    static IEnumerator AudioCheck(int start, scnEditor editor, EditorSession session)
    {
        var c = ADOBase.conductor;
        var prior = (c.hitSound, c.dspTimeSong, GCS.d_hitsounds);
        var observer = new Harmony("tests.pcm");
        observer.Patch(AccessTools.Method(typeof(PotatoHitsoundPremixer), "OnAudioFilterRead"),
            postfix: new HarmonyMethod(typeof(PlayerCheck), nameof(ObserveAudio)));
        try
        {
            // Seedbean requests None. Schedule a built-in transient without changing the chart.
            GCS.d_hitsounds = true;
            c.hitSound = HitSound.Hat;
            Runtime.Store.Read(start + 1, out var f);
            c.dspTimeSong = c.dspTime + .35 - (f.EntryTime + c.addoffset) / c.song.pitch;
            c.PlayHitTimes();
            var bus = (PotatoHitsoundPremixer)AccessTools.Field(typeof(PotatoHitsoundPremixer), "hits").GetValue(null);
            Check(bus && PotatoHitsoundPremixer.Enabled && Field<AudioSource>(bus, "source").outputAudioMixerGroup == c.hitSoundGroup,
                "hitsound bus");
            var timeline = Field<HitsoundTimeline>(Field<HitsoundDsp>(bus, "dsp"), "timeline");
            Check(timeline.Events.Count > 1000, $"premixed events {timeline.Events.Count}");
            var until = Time.realtimeSinceStartup + 2;
            while (Volatile.Read(ref audible) == 0 && Time.realtimeSinceStartup < until) yield return null;
            Check(audible > 0, "no nonzero Unity audio callback");
            Log($"Seedbean in-memory Hat {timeline.Events.Count} events, {audible} nonzero DSP blocks PASS");
            var source = Field<AudioSource>(bus, "source");
            Check(source.ignoreListenerVolume, "listener gain applied twice");
            var volume = AudioListener.volume;
            AudioListener.volume = 0;
            yield return null;
            Check((float)AccessTools.Field(typeof(PotatoHitsoundPremixer), "listenerGain").GetValue(null) == 0, "mute snapshot");
            AudioListener.volume = volume;
            for (int i = 0; i < 50; i++)
            {
                bus.gameObject.SetActive(false);
                bus.gameObject.SetActive(true);
                Check(source.isPlaying, "inactive carrier after reactivation");
            }
            Log("listener mute and 50 carrier reactivations PASS");

            editor.pausedInPlayMode = true;
            ADOBase.controller.TogglePauseGame();
            yield return null;
            Check(session.Stage == EditorStage.PausedPlay && ADOBase.controller.paused, "pause");
            var pending = AccessTools.Field(typeof(VirtualAudioBridge), "pending");
            c.PlayHitTimes();
            Check((bool)pending.GetValue(null), "paused playback lost its schedule request");
            editor.pausedInPlayMode = false;
            ADOBase.controller.TogglePauseGame();
            Check(session.Stage == EditorStage.Playing && !ADOBase.controller.paused, "resume");
            yield return null;
            bus = (PotatoHitsoundPremixer)AccessTools.Field(typeof(PotatoHitsoundPremixer), "hits").GetValue(null);
            var resumed = Field<HitsoundTimeline>(Field<HitsoundDsp>(bus, "dsp"), "timeline");
            Check(!(bool)pending.GetValue(null) && resumed != null && resumed != timeline && resumed.Events.Count > 0,
                "resume did not rebuild premixer timeline");
            Log($"#37 editor resume rebuilt Hat schedule: {resumed.Events.Count} events PASS");
        }
        finally
        {
            observer.UnpatchAll(observer.Id);
            (c.hitSound, c.dspTimeSong, GCS.d_hitsounds) = prior;
            c.PlayHitTimes();
        }
    }

    static int landings;
    static void Hit() => landings++;
    static void BurstCheck(int start, int count = 3, bool sweep = false)
    {
        var ctrl = ADOBase.controller;
        var p = ctrl.playerOne;
        var sys = p.planetarySystem;
        var c = ADOBase.conductor;
        var old = (ctrl.currentState, RDC.auto, c.songposition_minusi);
        var observer = new Harmony("tests.burst");
        observer.Patch(AccessTools.Method(typeof(scrPlayer), "Hit"), postfix: new HarmonyMethod(typeof(PlayerCheck), nameof(Hit)));
        try
        {
            ctrl.currentState = States.PlayerControl;
            RDC.auto = true;
            p.alive = p.responsive = true;
            ctrl.currentSeqID = start;
            Runtime.Window(start);
            sys.chosenPlanet.currfloor = Runtime.Pool.Slots[start];
            for (int i = 0; i < count; i++)
            {
                int size = sweep ? i + 2 : 100000;
                var chosen = sys.chosenPlanet;
                Runtime.Store.Read(start, out var current);
                Runtime.Store.Read(start + 1, out var first);
                Runtime.Store.Read(start + size, out var last);
                Runtime.Store.Read(start + size + 1, out var next);
                sys.speed = current.Speed;
                sys.isCW = !current.CCW;
                p.midspinInfiniteMargin = current.MidSpin;
                chosen.SetSnappedLastAngle(current.EntryAngle);
                chosen.SetTargetExitAngle(current.EntryAngle + current.AngleLength * (sys.isCW ? 1 : -1));
                chosen.angle = chosen.targetExitAngle;
                p.lastHit = current.EntryTime;
                double origin = p.lastHit + ((float)chosen.targetExitAngle - chosen.snappedLastAngle) *
                    (sys.isCW ? 1 : -1) / MathF.PI * c.crotchetAtStart / sys.speed;
                c.songposition_minusi = origin + ((last.EntryTime + next.EntryTime) * .5 - first.EntryTime) * c.bpm * c.crotchetAtStart / 60;
                int prior = p.marginTracker.hitMargins.Count;
                // 2 when a skipped native hit leaves no trace, otherwise 9 (mod hooks, a moved error meter, random colours).
                int shortest = (int)AccessTools.Method(typeof(VirtualGameplayStep), "Shortest").Invoke(null, new object[] { sys });
                landings = 0;
                var sw = Clock.StartNew();
                p.Simulated_PlayerControl_Update();
                sw.Stop();
                int margins = p.marginTracker.hitMargins.Count - prior;
                Log($"burst {start} → {ctrl.currentSeqID}, {margins} margins, {landings} Hit, shortest {shortest}, {sw.Elapsed.TotalMilliseconds:F3} ms");
                Check(ctrl.currentSeqID == start + size && margins == size && landings == (size < shortest ? size : 1), "burst result " + size);
                start += size;
                if (start == 100001)
                {
                    VirtualGameplayStep.Tail(Runtime.Store, start, out _, out var snapped, out var target);
                    Check(sys.chosenPlanet.snappedLastAngle == snapped && sys.chosenPlanet.targetExitAngle == target, "burst angle");
                    Log("100001, 0 rad drift PASS");
                }
            }
        }
        finally
        {
            observer.UnpatchAll(observer.Id);
            (ctrl.currentState, RDC.auto, c.songposition_minusi) = old;
        }
    }
}
#endif
