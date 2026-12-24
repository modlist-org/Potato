using System;
using System.IO;
using System.Linq;
using System.Xml.Serialization;
using ADOFAI;
using Potato;
using E = ADOFAI.LevelEventType;

static partial class Program
{
    static void Verify41()
    {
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
        Require(tail.Samples.SequenceEqual(new[] { .5f, .75f, 1f, .5f }), "last sample interpolation");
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
            using var game = FloorCompiler.Bind(draft, level, out var status);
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
}
