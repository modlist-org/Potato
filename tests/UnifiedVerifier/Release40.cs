using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Potato;

static partial class Program
{
    static void Verify40()
    {
        const int rate = 48000;
        var dsp = new HitsoundDsp();
        var block = new float[2048];
        var impulse = new HitsoundPcm(new[] { .5f }, 1, rate, rate);
        var every = new HitsoundTimeline(rate, every: true);
        for (int i = 0; i < 1024; i++) every.Add(impulse, i, 1);
        every.Finish(512);
        every.Convolver.Render(block, 2, 0);
        Require(block.All(x => Math.Abs(x - .5f) < 1e-5f), "dense convolved stereo impulses");
        var plan = new HitsoundTimeline(rate);
        for (int i = 0; i < 32 * 1024; i += 97)
            plan.Add(impulse, HitsoundTimeline.Frame(10 + i / (double)rate, rate), 1);
        plan.Finish();
        dsp.Publish(plan);
        for (int start = 0; start < 32 * 1024; start += 1024)
        {
            dsp.Render(block, 2, 10 * rate + start);
            for (int i = 0; i < block.Length; i++)
                Require(block[i] == ((start + i / 2) % 97 == 0 ? .5f : 0), "impulse frame or channel");
        }
        Console.WriteLine("4.0 DSP 0 samples impulse error PASS");
        var held = new HitsoundTimeline(rate);
        held.Add(new HitsoundPcm(Enumerable.Repeat(.5f, 2048).ToArray(), 1, rate, rate), 0, 1);
        held.Finish();
        for (int i = 0; i < 1000; i++)
        {
            dsp.Publish(held);
            dsp.Render(block, 2, 0);
            Require(block.All(x => x == .5f), "restart");
            dsp.Publish(null);
            dsp.Render(block, 2, 1024);
            Require(block.All(x => x == 0), "stale voice");
        }
        Console.WriteLine("4.0 DSP 1000 stop / restart cycles, 0 ghosts PASS");
        AudioTransport.Check();
        BurstParity();

        using (var store = VirtualFixture.Tiny(new float[100002]))
        {
            VirtualFixture.Build(store);
            try
            {
                VirtualAttachmentsBridge.Index(store, 1, new());
                store.Read(1, out var first);
                store.Read(100000, out var last);
                Require(VirtualGameplayStep.Landing(store, 0, last.EntryTime, first.EntryTime, 1) == 100000, "burst endpoint");
                VirtualAttachmentsBridge.Index(store, 1, new() { 42000 });
                Require(VirtualGameplayStep.Landing(store, 0, last.EntryTime, first.EntryTime, 1) == 42000, "pinned barrier");
                Console.WriteLine("4.0 100k burst endpoint and pinned barrier PASS");
            }
            finally { VirtualAttachmentsBridge.ReleaseIndex(); }
        }

        var root = (Dictionary<string, object>)FastJsonParser.Parse("{\"angleData\":[1.0E-05,-2.0e+1]}");
        Require(((List<object>)root["angleData"]).SequenceEqual(new object[] { .00001f, -20f }), "exponent values");
        var partial = (Dictionary<string, object>)FastJsonParser.ParsePartially("{\"k\":1,\"k\":1.0e3,\"actions\":", "actions");
        Require(partial.Count == 1 && Equals(partial["k"], 1000f), "partial exponent");
        foreach (bool pool in new[] { false, true })
        {
            var legacy = (Dictionary<string, object>)FastJsonParser.Parse(
                "\ufeff{\"actions\":[null,true,false,1.0e-5,-2.0e1] \"decorations\":[],," +
                "\"visible\":true,\"visible\":false} \r\n", pool);
            Require(((List<object>)legacy["actions"]).SequenceEqual(new object[] { null, true, false, .00001f, -20f }) &&
                ((List<object>)legacy["decorations"]).Count == 0 && Equals(legacy["visible"], false), "legacy full JSON");
            foreach (string bad in new[] {
                "{\"visible\":true", "[nulX]", "NaN", "Infinity"
            })
            {
                try { FastJsonParser.Parse(bad, pool); throw new Exception($"accepted {bad}, pool={pool}"); }
                catch (FormatException) { }
            }
        }
        Console.WriteLine("FastJsonParser: legacy separators, literals, duplicate keys, exponents and malformed input PASS");

        var path = Path.GetTempFileName();
        try
        {
            var json = "{\"settings\":{\"version\":19},\"angleData\":[" + new string(' ', 8192) +
                "45," + string.Join(",", Enumerable.Repeat("90", 9999)) + "],\"actions\":[],\"decorations\":[]}";
            File.WriteAllText(path, json);
            var time = File.GetLastWriteTimeUtc(path);
            using var cold = StreamingChartLoader.Scan(path, default, true);
            var bin = VirtualFixture.WaitForCache(path);
            using (var file = File.OpenRead(path))
                AtomicCache(ChartBinaryCache.Open(file, time, true, default), bin);
            using var hit = StreamingChartLoader.Scan(path, default, true);
            Require(hit.Angles.SequenceEqual(cold.Angles) && hit.Angles[0] == 45, "cache data");
            File.WriteAllText(path, json.Replace("45", "75"));
            File.SetLastWriteTimeUtc(path, time);
            using (var file = File.OpenRead(path))
                Require(!ChartBinaryCache.Open(file, time, true, default).TryRead(out _), "stale cache after middle edit");
            File.WriteAllText(path, json);
            File.SetLastWriteTimeUtc(path, time);
            File.WriteAllText(bin, "truncated");
            using var restored = StreamingChartLoader.Scan(path, default, true);
            Require(restored.Angles.SequenceEqual(cold.Angles), "cache repair");
            Console.WriteLine("4.0 cache hit, same-size same-time middle edit and truncated cache PASS");
        }
        finally { File.Delete(path); }
    }

    static void BurstParity()
    {
        const int bpm = 10000000, end = 100001;
        var observed = AccessTools.Property(typeof(VirtualModCompat), "Observed");
        bool original = VirtualModCompat.Observed;
        try
        {
            var angles = new float[100010];
            using (var straight = VirtualFixture.Tiny(angles))
            {
                VirtualFixture.Build(straight, bpm);
                VirtualAttachmentsBridge.Index(straight, 1, new());
                straight.Read(2, out var first);
                Require(VirtualGameplayStep.Landing(straight, 1, .60000598430633545, first.EntryTime, 1) == end, "10M BPM boundary");
                Console.WriteLine("#37 10M BPM exact boundary → 100001 PASS");
            }
            for (int i = 0; i < angles.Length; i++) angles[i] = i % 12 * 30;
            foreach (int planets in new[] { 2, 3 })
            {
                using var s = VirtualFixture.Tiny(angles);
                if (planets == 3) s.Add(VirtualFixture.Event(1, ADOFAI.LevelEventType.MultiPlanet, new() { ["planets"] = 3 }), 0);
                s.Add(VirtualFixture.Event(100, ADOFAI.LevelEventType.Twirl, new()), 1);
                VirtualFixture.Build(s, bpm);
                VirtualAttachmentsBridge.Index(s, 1, new());
                s.Read(2, out var first);
                s.Read(1, out var prior);
                // The origin already includes travel to floor 2. Give its first step zero elapsed time.
                double target = (float)prior.ExitAngle, snapped = target, time = first.EntryTime;
                for (int id = 2; id <= end; id++)
                {
                    s.Read(id, out var f);
                    VirtualFixture.StockHit(snapped, (float)target, prior.Speed, !prior.CCW, 60d / bpm,
                        prior, f, ref time, out snapped, out target);
                    prior = f;
                }
                Require(prior.NumPlanets == planets && prior.CCW, "planet and Twirl fixture");
                foreach (bool flag in new[] { false, true })
                {
                    observed.SetValue(null, flag);
                    int landing = VirtualGameplayStep.Landing(s, 1, time, first.EntryTime, 1);
                    Require(landing == end, $"repeating angle landing {landing}");
                    double last = VirtualGameplayStep.Tail(s, landing, out var floor, out var a, out var b);
                    Require(floor.Id == end && snapped == a && target == b && last == time, "sequential burst parity");
                    Console.WriteLine($"#37 Twirl 100, {planets} planets observed={flag}: 0 rad drift, 0 s error PASS");
                }
            }
        }
        finally
        {
            observed.SetValue(null, original);
            VirtualAttachmentsBridge.ReleaseIndex();
        }
    }

    [DllImport("libc")] static extern int inotify_init1(int flags);
    [DllImport("libc")] static extern int inotify_add_watch(int fd, string path, int mask);
    [DllImport("libc")] static extern IntPtr read(int fd, byte[] data, IntPtr size);
    [DllImport("libc")] static extern int close(int fd);

    [StructLayout(LayoutKind.Sequential)]
    struct Kevent { public IntPtr Id; public short Filter; public ushort Flags; public uint Notes; public IntPtr Data, User; }
    [DllImport("libc")] static extern int kqueue();
    [DllImport("libc")] static extern int open(string path, int flags);
    [DllImport("libc")] static extern int kevent(int queue, [In] Kevent[] changes, int count, [In, Out] Kevent[] events, int room, [In] long[] timeout);

    // True only when one rename over path replaced the file that was there.
    // macOS reports that as a delete. An unlink also reports a link change, and a write in place reports neither.
    static bool RenamedOver(string path, Action replace)
    {
        const short vnode = -4;
        const ushort add = 1;
        const uint delete = 1, link = 0x10, rename = 0x20;
        var now = new long[2];
        int queue = kqueue(), fd = open(path, 0x8000); // O_EVTONLY
        try
        {
            var e = new[] { new Kevent { Id = (IntPtr)fd, Filter = vnode, Flags = add, Notes = delete | link | rename } };
            Require(queue >= 0 && fd >= 0 && kevent(queue, e, 1, null, 0, now) == 0, "cache watch");
            replace();
            int count = kevent(queue, null, 0, e, 1, now);
            Require(count >= 0, "cache events");
            return count == 1 && e[0].Notes == delete;
        }
        finally
        {
            if (fd >= 0) close(fd);
            if (queue >= 0) close(queue);
        }
    }

    // The event difference is undocumented, so prove it on this system before relying on it.
    static void RenameControls()
    {
        string path = Path.GetTempFileName(), next = path + ".next";
        try
        {
            void Next() => File.WriteAllText(next, "next");
            Next();
            Require(RenamedOver(path, () => File.Replace(next, path, null, true)), "control: rename not recognized");
            Next();
            Require(!RenamedOver(path, () => { File.Delete(path); File.Move(next, path); }), "control: delete + move not observed");
            Require(!RenamedOver(path, () => File.WriteAllText(path, "written")), "control: write in place not observed");
            Require(!RenamedOver(path, () => { }), "control: missing publication not observed");
        }
        finally { File.Delete(path); File.Delete(next); }
    }

    static void AtomicCache(ChartBinaryCache cache, string bin)
    {
        // Linux reports delete + move separately, even when the reader misses the gap. macOS uses RenamedOver.
        const int movedTo = 0x80, delete = 0x200, repeats = 128;
        string directory = Path.GetDirectoryName(bin), name = Path.GetFileName(bin);
        var publish = (Action<byte[], int>)AccessTools.Method(typeof(ChartBinaryCache), "Publish")
            .CreateDelegate(typeof(Action<byte[], int>), cache);
        var bytes = File.ReadAllBytes(bin);
        bool mac = RuntimeInformation.IsOSPlatform(OSPlatform.OSX), linux = RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
        if (mac) RenameControls();
        int fd = linux ? inotify_init1(0x800) : -1; // O_NONBLOCK
        Require(!linux || fd >= 0, "inotify");
        try
        {
            Require(!linux || inotify_add_watch(fd, directory, movedTo | delete) >= 0, "cache watch");
            int reads = 0, done = 0, moves = 0;
            var reader = Task.Run(() =>
            {
                while (Volatile.Read(ref done) == 0)
                {
                    Require(cache.TryRead(out var draft), "cache reader miss");
                    using (draft) Require(draft.Angles[0] == 45, "torn cache");
                    Interlocked.Increment(ref reads);
                }
            });
            try
            {
                Require(SpinWait.SpinUntil(() => Volatile.Read(ref reads) > 0 || reader.IsCompleted, 5000), "reader startup");
                void Publish() => publish(bytes, bytes.Length - sizeof(ulong));
                for (int i = 0; i < repeats; i++)
                    if (mac) { if (RenamedOver(bin, Publish)) moves++; }
                    else
                    {
                        Publish();
                        // Windows has no watch here. The readers and the leftover count below still check it.
                        if (!linux) moves++;
                    }
            }
            finally
            {
                Volatile.Write(ref done, 1);
                reader.GetAwaiter().GetResult();
            }
            var data = new byte[16384];
            int length;
            while (linux && (length = (int)read(fd, data, (IntPtr)data.Length)) > 0)
            {
                for (int i = 0; i < length; )
                {
                    int mask = BitConverter.ToInt32(data, i + 4), size = BitConverter.ToInt32(data, i + 12);
                    if (System.Text.Encoding.UTF8.GetString(data, i + 16, size).TrimEnd('\0') == name)
                    {
                        Require((mask & delete) == 0, "deleted published cache");
                        if ((mask & movedTo) != 0) moves++;
                    }
                    i += 16 + size;
                }
            }
            Require(moves == repeats && reads > 1 && Directory.GetFiles(directory, name + "*").Length == 1,
                $"cache replacements {moves}, reads {reads}, or leftover files");
            Console.WriteLine($"#37 cache {moves} atomic replacements, {reads} reads, 0 deletes/misses/leftovers PASS");
            // The last use time is only a hint for cleanup. Failing to write it, or a writer that shares the file, is no miss.
            File.SetAttributes(bin, FileAttributes.ReadOnly);
            try { Require(cache.TryRead(out var locked), "read-only cache"); locked.Dispose(); }
            finally { File.SetAttributes(bin, FileAttributes.Normal); }
            using (new FileStream(bin, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            {
                Require(cache.TryRead(out var shared), "cache open elsewhere");
                shared.Dispose();
            }
        }
        finally { if (fd >= 0) close(fd); }
    }
}
