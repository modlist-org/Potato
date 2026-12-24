using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using Potato;
using UnityEngine;

internal sealed partial class VirtualFixture
{
    internal static void CacheChecks()
    {
        string dir = Path.Combine(Path.GetTempPath(), "potato-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try { CacheWrites(dir); }
        finally { Directory.Delete(dir, true); }
    }

    // The writer against a full cache in a temporary folder. Files of zeros without contents stand for its other entries.
    static void CacheWrites(string dir)
    {
        const long cap = 1L << 30;
        const int side = 300, raw = side * side * 4;
        string cache = Path.Combine(dir, "cache");
        var folder = AccessTools.Field(typeof(TextureCache), "directory");
        var opened = AccessTools.Field(typeof(TextureCache), "opened");
        var version = AccessTools.Field(typeof(TextureCache), "version");
        var copied = AccessTools.Field(typeof(CacheWriter), "copied");
        var running = AccessTools.Field(typeof(CacheWriter), "running");
        var use = AccessTools.Method(typeof(TextureCache), "Use");
        var enqueue = AccessTools.Method(typeof(CacheWriter), "Enqueue");
        var before = new[] {folder, opened, version}.Select(f => f.GetValue(null)).ToArray();
        var random = new System.Random(80);

        void Fresh()
        {
            if (Directory.Exists(cache)) Directory.Delete(cache, true);
            Directory.CreateDirectory(cache);
        }
        string Filler(string name, long size, int load, int age)
        {
            string path = Path.Combine(cache, name + ".tex");
            using (var file = File.Create(path)) file.SetLength(size);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-age));
            if (load != 0) use.Invoke(null, new object[] {path, load});
            return path;
        }
        // Noise packs to about its own size, zeros to almost nothing.
        void Add(string name, bool noise = true, int width = side)
        {
            string path = Path.Combine(dir, name);
            if (!File.Exists(path)) File.WriteAllText(path, name);
            var file = new FileInfo(path);
            var pixels = new byte[width * side * 4];
            if (noise) random.NextBytes(pixels);
            var image = new TexturePrefetch.Image { Path = path, Length = file.Length, Time = file.LastWriteTimeUtc.Ticks,
                Width = width, Height = side, Pixels = Marshal.AllocHGlobal(pixels.Length) };
            Marshal.Copy(pixels, 0, image.Pixels, pixels.Length);
            copied.SetValue(null, (long)copied.GetValue(null) + pixels.Length);
            enqueue.Invoke(null, new object[] {image});
        }
        void Finish()
        {
            CacheWriter.Start();
            for (int i = 0; (bool)running.GetValue(null); i++)
            {
                Check(i < 3000, "cache writer finishes");
                Thread.Sleep(10);
            }
            Check((long)copied.GetValue(null) == 0, "copied pixels released");
            Check(Directory.GetFiles(cache, "*.tmp").Length == 0, "no temporary file left");
            Check(new DirectoryInfo(cache).GetFiles().Sum(f => f.Length) <= cap, "cache above its cap");
        }
        // Looks without marking the entry as used by this load.
        int Width(string name)
        {
            var file = new FileInfo(Path.Combine(dir, name));
            string entry = (string)AccessTools.Method(typeof(TextureCache), "Name").Invoke(null, new object[] {file.FullName, file.Length, file.LastWriteTimeUtc.Ticks});
            return File.Exists(entry) ? TextureCache.Find(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks)?.Width ?? -1 : 0;
        }

        try
        {
            folder.SetValue(null, cache);
            opened.SetValue(null, true);
            version.SetValue(null, "test");

            // The first image without room ends the load's writes, and removes nothing.
            Fresh();
            TextureCache.Open();
            string mine = Filler("mine", cap - 500_000, TextureCache.Load, 2), other = Filler("other", 50_000, 0, 3);
            Add("a"); Add("b"); Add("c", false);
            Finish();
            Check(Width("a") == side && Width("b") == 0 && Width("c") == 0, "writes after the cache is full");
            Check(File.Exists(mine) && File.Exists(other), "an image that cannot fit removed an entry");

            // Entries of other charts still make room, the one unused for longest first.
            Fresh();
            TextureCache.Open();
            string oldest = Filler("oldest", 400_000, 0, 9), newer = Filler("newer", cap - 400_000, 0, 1);
            Add("a");
            Finish();
            Check(Width("a") == side && !File.Exists(oldest) && File.Exists(newer), "removal order");

            // A second level opens before the first is done: its images come first and may replace the first level's.
            Fresh();
            TextureCache.Open();
            string first = Filler("first", cap - 500_000, TextureCache.Load, 1);
            Add("a"); Add("b");
            TextureCache.Open();
            Add("d"); Add("e");
            Finish();
            Check(!File.Exists(first) && new[] {"a", "b", "d", "e"}.All(x => Width(x) == side), "second level");

            // What the first left behind neither replaces the second level's entries nor stops its writes.
            Fresh();
            TextureCache.Open();
            Add("a"); Add("b"); Add("c", false);
            TextureCache.Open();
            string second = Filler("second", cap - 2 * raw - 100_000, TextureCache.Load, 5);
            Add("d"); Add("e");
            Finish();
            Check(File.Exists(second) && Width("d") == side && Width("e") == side &&
                Width("a") == 0 && Width("b") == 0 && Width("c") == 0, "images left behind");

            // A level that opens during the write that found no room keeps its own images.
            Fresh();
            TextureCache.Open();
            int rejected = TextureCache.Load;
            Add("a"); Add("b");
            TextureCache.Open();
            Add("d");
            AccessTools.Method(typeof(CacheWriter), "Drop").Invoke(null, new object[] {rejected});
            Check((long)copied.GetValue(null) == raw, "dropped pixels released");
            Finish();
            Check(Width("a") == 0 && Width("b") == 0 && Width("d") == side, "level opened during a write");

            // The same level again: one write for an image both loads missed. A damaged entry is replaced.
            Fresh();
            TextureCache.Open();
            Add("a", width: side + 1);
            TextureCache.Open();
            Add("a");
            Finish();
            Check(Width("a") == side, "image written twice");
            string damaged = Directory.GetFiles(cache, "*.tex").Single();
            File.WriteAllBytes(damaged, new byte[100]);
            TextureCache.Open();
            Check(Width("a") == -1, "damaged entry accepted");
            Add("a");
            Finish();
            Check(Width("a") == side, "damaged entry kept");
        }
        finally
        {
            folder.SetValue(null, before[0]);
            opened.SetValue(null, before[1]);
            version.SetValue(null, before[2]);
        }
        Console.WriteLine("8.0 disk cache writes at the cap and across levels PASS");
    }
}
