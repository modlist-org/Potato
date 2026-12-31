using System;
using System.IO;
using System.Linq;
using System.Xml.Serialization;
using ADOFAI;
using HarmonyLib;
using Potato;
using E = ADOFAI.LevelEventType;

static partial class Program
{
    // Patches must not change while a chart plays, also when the editor plays it.
    static void Playing()
    {
        using var objects = new UnityObjects();
        var controller = HarmonyLib.AccessTools.Field(typeof(scrController), "_instance");
        var conductor = HarmonyLib.AccessTools.Field(typeof(scrConductor), "_instance");
        var paused = HarmonyLib.AccessTools.Field(typeof(scrController), "_paused");
        var previous = (controller.GetValue(null), conductor.GetValue(null), scnEditor.instance);
        var c = objects.Live<scrController>();
        var song = objects.Live<scrConductor>();
        bool Now() => (bool)HarmonyLib.AccessTools.PropertyGetter(typeof(Potato.Main), "Playing").Invoke(null, null);
        try
        {
            controller.SetValue(null, c);
            conductor.SetValue(null, song);
            scnEditor.instance = objects.Live<scnEditor>();
            Require(Now(), "editor play");
            paused.SetValue(c, true);
            c.currentState = States.PlayerControl;
            song.hasSongStarted = true;
            Require(!Now(), "editing after a play");
            scnEditor.instance = null;
            Require(Now(), "play in the game");
        }
        finally
        {
            controller.SetValue(null, previous.Item1);
            conductor.SetValue(null, previous.Item2);
            scnEditor.instance = previous.Item3;
        }
    }

    static void FrozenDspClock()
    {
        var pcm = new HitsoundPcm(Enumerable.Range(1, 192).Select(i => i / 512f).ToArray(), 1, 48000, 48000);
        var plan = new HitsoundTimeline(48000, every: true);
        plan.Add(pcm, 0, 1);
        plan.Finish(64);
        foreach (bool live in new[] { false, true })
        {
            HitsoundDsp CreateBus()
            {
                var dsp = new HitsoundDsp(live);
                var queue = new HitsoundTriggers();
                if (live) Require(queue.Push(new HitsoundVoice(pcm, 0, 1)), "enqueue tail");
                dsp.Publish(live ? null : plan, live ? queue : null);
                return dsp;
            }
            var reference = CreateBus();
            var expected = new float[128];
            reference.Render(expected, 2, 0);
            reference.Render(expected, 2, 64);
            var bus = CreateBus();
            var block = new float[128];
            bus.RenderRealtime(block, 2, 0);
            Require(Math.Abs(block[0] - pcm.Samples[0]) < 1e-5f, $"first block at zero: {block[0]}");
            for (int i = 0; i < 750; i++)
            {
                bus.RenderRealtime(block, 2, 0);
                Require(block.All(x => x == 0), $"frozen DSP replay (live={live})");
            }
            bus.RenderRealtime(block, 2, 64);
            Require(expected.Any(x => x != 0) && block.SequenceEqual(expected), "resume tail");
            if (live) continue;
            bus.RenderRealtime(block, 2, 0);
            Require(Math.Abs(block[0] - pcm.Samples[0]) < 1e-5f, "backward scrub");
        }
    }

    static void Verify41()
    {
        FrozenDspClock();
        Playing();
        Require(Enum.GetNames(typeof(VirtualTileMode)).SequenceEqual(new[] { "Off", "On" }) &&
            (int)VirtualTileMode.Off == 0 && (int)VirtualTileMode.On == 1, "VT enum");
        var serializer = new XmlSerializer(typeof(PotatoSettings));
        foreach (var old in new[] { null, "Auto", "Always", "On", "Off" })
        {
            string mode = old == null ? "" : $"<VirtualTileMode>{old}</VirtualTileMode>";
            var expected = old == "Off" ? VirtualTileMode.Off : VirtualTileMode.On;
            using var input = new StringReader($"<PotatoSettings>{mode}<UseHitsoundPremixer>false</UseHitsoundPremixer></PotatoSettings>");
            var settings = (PotatoSettings)serializer.Deserialize(input);
            using var output = new StringWriter();
            serializer.Serialize(output, settings);
            Require(settings.VirtualTileMode == expected && !settings.UseHitsoundPremixer &&
                output.ToString().Contains($"<VirtualTileMode>{expected}</VirtualTileMode>"), "XML migration " + old);
        }
        Console.WriteLine("4.1 VT Off/On XML missing, Auto, Always, On, Off round trips PASS");

        var dsp = new HitsoundDsp();
        foreach (int rate in new[] { 44100, 48000, 96000 })
        foreach (int channels in new[] { 1, 2, 6, 8 })
        {
            var block = new float[64 * channels];
            var pcm = new HitsoundPcm(new[] { .04f, .02f }, 2, rate, rate);
            var plan = new HitsoundTimeline(rate);
            for (int i = 0; i < 10; i++) plan.Add(pcm, HitsoundTimeline.ScheduledFrame((i + .9) / rate, rate), 1);
            plan.Add(pcm, 50, 1, count: 10);
            plan.Finish();
            foreach (float listener in new[] { 1f, .5f, 0f })
            {
                dsp.Publish(plan);
                dsp.Render(block, channels, 0, listener);
                for (int i = 0; i < block.Length; i++)
                {
                    int frame = i / channels, ch = i % channels;
                    float gain = channels == 1 ? .03f : ch == 0 ? .04f : ch == 1 ? .02f : 0;
                    int voices = frame < 10 ? 1 : frame == 50 ? 10 : 0;
                    Require(Math.Abs(block[i] - gain * voices * listener) < 1e-6f, "sparse gain / timing / mute");
                }
            }
        }
        var tail = new HitsoundPcm(new[] { .5f, 1f }, 1, 48000, 96000);
        Require(tail.Samples.Length == 4 && Math.Abs(tail.Samples[0] - .5f) < .05f && Math.Abs(tail.Samples[2] - 1f) < .05f &&
            tail.Samples[3] is > .3f and < .8f, "last sample interpolation");
        var live = new HitsoundDsp(true);
        var queue = new HitsoundTriggers();
        var voice = new HitsoundVoice(tail, 100, .5f);
        live.Publish(null, queue);
        for (int i = 0; i < 8192; i++) Require(queue.Push(voice), "queue capacity");
        var outputBlock = new float[16];
        live.Render(outputBlock, 2, 0);
        Require(!queue.Push(voice), "pending triggers must count against capacity");
        live.Render(outputBlock, 2, 100);
        Require(queue.Push(voice) && outputBlock[0] > 0 && outputBlock.All(x => Math.Abs(x) <= 1), "jump / limiter");
        Console.WriteLine("4.1 sparse and coincident gain, mute, fractional starts, tails, 3 rates × 4 layouts, 8192 live triggers PASS");
    }
}

internal sealed partial class VirtualFixture
{
    static void Versions(string path, string save, Func<string, LevelData> decode)
    {
        for (int v = 1; v <= 19; v++)
        {
            string fixture = """
                {"settings":{"version":VERSION,"bpm":130},"pathData":"RR5!URDRRRRRRR","actions":[
                {"floor":1,"eventType":"SetSpeed","speedType":"Bpm","beatsPerMinute":260},
                {"floor":1,"eventType":"SetSpeed","speedType":"Multiplier","bpmMultiplier":2},
                {"floor":2,"eventType":"Twirl"},{"floor":2,"eventType":"Pause","duration":2},
                {"floor":6,"eventType":"FreeRoam","duration":4.5,"size":[2,2]}],"decorations":[]}
                """.Replace("VERSION", v.ToString());
            File.WriteAllText(path, fixture);
            var stock = decode(fixture);
            using var draft = StreamingChartLoader.Scan(path, default);
            var level = new LevelData();
            // Reading the rows must not keep finished images from being taken.
            var batch = new TexturePrefetch();
            var current = AccessTools.Field(typeof(TexturePrefetch), "current");
            var finished = (System.Collections.Generic.List<TexturePrefetch.Image>)AccessTools.Field(typeof(TexturePrefetch), "finished").GetValue(batch);
            finished.Add(new TexturePrefetch.Image { Owner = batch, Failed = true });
            current.SetValue(null, batch);
            LoadResult status;
            VirtualFloorStore bound;
            try { bound = FloorCompiler.Bind(draft, level, out status); }
            finally { current.SetValue(null, null); }
            using var game = bound;
            Check(finished.Count == 0, "images left waiting while a chart is read");
            Check(status == LoadResult.Successful && game.Count == 15 && level.pitch == stock.pitch &&
                level.legacyFlash == stock.legacyFlash && level.legacyCamRelativeTo == stock.legacyCamRelativeTo &&
                level.legacyTween == stock.legacyTween && level.disableV15Features == stock.disableV15Features,
                $"legacy flags v{v}: {draft.Reason}");
            using var d = Open(path);
            Project(d);
            d.Store.AnimateSpeed = true;
            d.ReadEditor(1, E.None, out var icon);
            Check(icon.Pose.Icon == FloorIcon.AnimatedDoubleRabbit, $"speed icon v{v}: {icon.Pose.Icon}");
            Project(d, true);
            var clock = Clock(d);
            game.BuildPath(clock.TileSize);
            game.SetGameWorld(true);
            game.Apply(clock.Bpm, clock.SongPitch, clock.EffectPitch, clock.AdjustedTicks, clock.Crotchet);
            for (int id = 0; id < game.Count; id++)
            {
                game.Read(id, out var a);
                d.Store.Read(id, out var b);
                Check(a.EntryTime == b.EntryTime && a.Speed == b.Speed && a.CCW == b.CCW &&
                    a.FreeRoam == b.FreeRoam && (id != 6 || a.FreeRoam), $"v{v} play projection {id}");
            }
            File.Delete(save);
            d.WriteTemp(save, d.Revision, default);
            var reopened = decode(File.ReadAllText(save));
            foreach (var type in new[] { E.Pause, E.FreeRoam })
            {
                float[] Durations(LevelData levelData) => levelData.levelEvents.Where(e => e.eventType == type)
                    .Select(e => Convert.ToSingle(e["duration"])).ToArray();
                Check(Durations(stock).SequenceEqual(Durations(reopened)), $"v{v} migrated {type} timing");
            }
        }
        File.Delete(save);
        Console.WriteLine("4.1 v1–19 stock flags, timing, FreeRoam, animated speed icons, play projection and save/reopen PASS");
    }

    // The game draws old charts with sprite tiles, and those ignore every track texture.
    static void SpriteTiles(string path)
    {
        foreach (bool sprites in new[] { false, true })
        {
            File.WriteAllText(path, """
                {"settings":{"version":15,"bpm":130,"trackTexture":"all.png","legacySpriteTiles":SPRITES},"pathData":"RRRRRRRR","actions":[
                {"floor":2,"eventType":"ColorTrack","trackColorType":"Single","trackColor":"debb7b","secondaryTrackColor":"ffffff",
                "trackColorAnimDuration":2,"trackColorPulse":"None","trackPulseLength":10,"trackStyle":"Standard","trackTexture":"own.png",
                "trackTextureScale":1,"trackGlowIntensity":100,"floorIconOutlines":true,"justThisTile":false}],"decorations":[]}
                """.Replace("SPRITES", sprites ? "true" : "false"));
            using var d = Open(path);
            string Name(int id) => id < 0 ? "none" : d.Store.Textures[id];
            void Same(string found, string mesh, string what) =>
                Check(found == (sprites ? "none" : mesh), $"{what} texture, sprite tiles {sprites}: {found}");
            Project(d);
            d.ReadEditor(1, E.None, out var first);
            d.ReadEditor(2, E.None, out var own);
            Same(Name(first.Pose.TextureId), "all.png", "chart");
            Same(Name(own.Pose.TextureId), "own.png", "ColorTrack");
            Project(d, true);
            d.Store.Eval(1, 0, out var pose);
            Same(Name(pose.TextureId), "all.png", "play chart");
            d.Store.Eval(3, 0, out pose);
            Same(Name(pose.TextureId), "own.png", "play ColorTrack");
            d.Store.FillStatic(2, 1, ref pose);
            Same(Name(pose.TextureId), "own.png", "static ColorTrack");
        }
        Console.WriteLine("Sprite tile charts ignore the track texture PASS");
    }

    // The angles of the long tiles were read from the game while it played workshop charts.
    static void TileIcons(string path)
    {
        const double half = Math.PI / 2;
        void Turn(FloorIcon icon, float angle, double entry, double exit, bool wide, double expected)
        {
            double off = VirtualFloorRenderer.SpriteTurn(icon, angle, entry, exit, wide) - expected;
            Check(Math.Abs(off - Math.Round(off / (4 * half)) * 4 * half) < .001, $"{icon} from {entry} to {exit}, long {wide}: {off + expected}");
        }
        Turn(FloorIcon.AnimatedSnail, 0, 4.71238906780747, 4.1887902047863905, true, -.5236);
        Turn(FloorIcon.AnimatedSnail, 0, 4.71238906780747, 3.9269908169872414, true, -.7854);
        Turn(FloorIcon.AnimatedRabbit, 0, 4.71238906780747, 3.1415926535897931, true, -1.5708);
        Turn(FloorIcon.AnimatedRabbit, 0, 1.5707962393721164, 3.1415926535897931, true, -3.1416);
        Turn(FloorIcon.Checkpoint, 0, 2.0943950149704165, 1.5707963267948966, true, -3.1416);
        // A short tile is drawn the other way round. Swirls make up for both, hold arrows only for the long one.
        Turn(FloorIcon.AnimatedRabbit, 0, 4.71238906780747, 3.1415926535897931, false, half);
        Turn(FloorIcon.Swirl, .3f, 1, 2, true, .3f);
        Turn(FloorIcon.Swirl, .3f, 1, 2, false, .3f);
        Turn(FloorIcon.HoldArrowLong, .3f, 1, 2, true, .3f);
        Turn(FloorIcon.HoldArrowShort, .3f, 1, 2, false, .3f + 2 * half);

        File.WriteAllText(path, """
            {"settings":{"version":15,"bpm":130},"pathData":"RRRRRRRR","actions":[
            {"floor":3,"eventType":"SetSpeed","speedType":"Bpm","beatsPerMinute":65,"bpmMultiplier":1},
            {"floor":3,"eventType":"Checkpoint","tileOffset":1}],"decorations":[]}
            """);
        using var d = Open(path);
        Project(d, true);
        d.Store.Read(3, out var f);
        var shape = new FloorSample();
        d.Store.ReadShape(3, ref shape);
        Check(f.Checkpoint && shape.Checkpoint && f.CheckpointOffset == 1 && shape.CheckpointOffset == 1, "checkpoint of a tile");
        d.Store.ReadShape(2, ref shape);
        Check(!shape.Checkpoint, "tile without a checkpoint");
        Check(!VirtualFloorRenderer.Reached(3, false, 0, true, false, 0) && !VirtualFloorRenderer.Reached(3, false, 0, false, false, 0), "a checkpoint ahead");
        Check(VirtualFloorRenderer.Reached(3, true, 0, true, false, 0) && VirtualFloorRenderer.Reached(3, true, 0, false, false, 0), "a reached checkpoint");
        Check(!VirtualFloorRenderer.Reached(3, true, 3, true, false, 0) && !VirtualFloorRenderer.Reached(3, true, 5, true, false, 0), "tiles up to the editor's start");
        Check(VirtualFloorRenderer.Reached(3, true, 3, false, false, 0) && VirtualFloorRenderer.Reached(3, true, 5, false, false, 0), "a start from a checkpoint in the game");
        Check(VirtualFloorRenderer.Reached(3, true, 0, false, true, 3) && !VirtualFloorRenderer.Reached(4, true, 0, false, true, 3) &&
            !VirtualFloorRenderer.Reached(0, true, 0, false, true, 0), "practice shows the checkpoints up to its start alone");
        // Stock never repaints icons for a pause, so a frame that asks for it shows icons the game doesn't.
        Check(!HarmonyLib.PatchProcessor.GetOriginalInstructions(HarmonyLib.AccessTools.Method(typeof(VirtualFloorRenderer), "Draw"))
            .Any(c => c.operand is System.Reflection.MethodInfo { Name: "get_paused" }), "a pause during play repaints icons");
        Console.WriteLine("Icons of sprite tiles and reached checkpoints PASS");
    }
}
