using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using Potato;
using UnityEngine;
using CompressionLevel = System.IO.Compression.CompressionLevel;
using Image = Potato.TexturePrefetch.Image;
using Use = Potato.TexturePrefetch.Use;

// BC3 takes whole blocks only. An image with other sides lies in a slightly larger texture.
internal sealed partial class VirtualFixture
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic;

    internal static void PaddedCheck()
    {
        for (int side = 1; side < 60; side++)
        {
            int once = PaddedImages.Side(side, false), repeated = PaddedImages.Side(side, true);
            Check(once % 4 == 0 && once >= side && once < side + 4, $"side {side} becomes {once}");
            // One extra texel cannot be both the right neighbour of the last texel and the left one of the first.
            Check(repeated % 4 == 0 && (repeated == side || repeated >= side + 2 && repeated < side + 6), $"repeated side {side} becomes {repeated}");
        }
        Spreads();
        Uses();
        OldUses();
        NativeCodec.Folder = AppDomain.CurrentDomain.BaseDirectory;
        Choice();
        string dir = Path.Combine(Path.GetTempPath(), "potato-padded-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        bool libraries = TexturePrefetch.Libraries;
        TexturePrefetch.Libraries = false;
        try { PaddedFiles(dir); NativeCodecCheck(dir); MissingLibraries(dir); }
        finally { TexturePrefetch.Libraries = libraries; Directory.Delete(dir, true); }
        Console.WriteLine("Padded images PASS");
    }

    // Every texel that a bilinear sample next to the edge can read, for a clamped and for a repeating texture.
    private static void Spreads()
    {
        var random = new System.Random(5);
        foreach (int step in new[] { 3, 4 })
        foreach (bool repeats in new[] { false, true })
        foreach (var (w, h) in new[] { (17, 16), (18, 21), (19, 23), (16, 17), (20, 19), (257, 3) })
        {
            int wide = PaddedImages.Side(w, repeats), high = PaddedImages.Side(h, repeats);
            var source = new byte[w * h * step];
            random.NextBytes(source);
            var got = new byte[wide * high * step + 1];
            source.CopyTo(got, 0);
            got[got.Length - 1] = 77;
            var pin = GCHandle.Alloc(got, GCHandleType.Pinned);
            PaddedImages.Spread(pin.AddrOfPinnedObject(), w, h, wide, high, step, repeats);
            pin.Free();
            Check(got[got.Length - 1] == 77, "write past the texture");
            for (int y = 0; y < high; y++)
                for (int x = 0; x < wide; x++)
                {
                    int fromX = From(x, w, wide), fromY = From(y, h, high);
                    if (fromX < 0 || fromY < 0) continue;
                    for (int c = 0; c < step; c++)
                        Check(got[(y * wide + x) * step + c] == source[(fromY * w + fromX) * step + c], $"{w}x{h} {step} {repeats}: texel {x},{y}");
                }
            // -1: no sample reads it.
            int From(int i, int side, int full) => i < side ? i : !repeats || i == full - 1 ? side - 1 : i == side ? 0 : -1;
        }
    }

    // Only images that plain decorations alone show may be padded.
    private static void Uses()
    {
        string path = Path.GetTempFileName();
        try
        {
            string Decoration(string name, string tag, string more = "", string type = "AddDecoration") =>
                $"{{\"eventType\":\"{type}\",\"decorationImage\":\"{name}.png\",\"tag\":\"{tag}\"{more}}}";
            string Move(string name, string tag) => $"{{\"floor\":1,\"eventType\":\"MoveDecorations\",\"tag\":\"{tag}\",\"decorationImage\":\"{name}.png\"}}";
            File.WriteAllText(path, "{\"settings\":{\"version\":19,\"bpm\":120,\"bgImage\":\"level.png\"},\"angleData\":[0,0,0],\"actions\":[" + string.Join(",",
                Move("swap", "a"), Move("plain", "b"), Move("onto tiled", "a u"), Move("onto particle", "p"), Move("onto nothing", ""), Move("onto untagged", "c"),
                "{\"floor\":2,\"eventType\":\"CustomBackground\",\"bgImage\":\"back.png\"}") + "],\"decorations\":[" + string.Join(",",
                Decoration("plain", "a", ",\"tile\":[1, 1]"), Decoration("default", "b"), Decoration("tiled", "t u", ",\"tile\": [2, 1]"),
                Decoration("half", "t", ",\"tile\":[1, 0.5]"), Decoration("both", "a"), Decoration("both", "v", ",\"tile\":[1,3]"),
                Decoration("float", "a", ",\"tile\": [1.0, 1.00]"), Decoration("ten", "t", ",\"tile\":[1.0, 10]"), Decoration("part", "t", ",\"tile\":[1.5, 1]"),
                Decoration("dust", "p", "", "AddParticle"), Decoration("back", "a"), Decoration("untagged", "", ",\"tile\":[1,2]")) + "]}");
            using var draft = StreamingChartLoader.Scan(path, CancellationToken.None);
            var uses = new ConcurrentDictionary<string, Use>();
            typeof(TexturePrefetch).GetMethod("Names", Hidden).Invoke(null, new object[] { draft, uses });
            foreach (var (name, padded, repeats) in new[] { ("plain", true, false), ("default", true, false), ("float", true, false), ("swap", true, true),
                ("onto untagged", true, true), ("ten", false, false), ("part", false, false),
                ("tiled", false, false), ("half", false, false), ("both", false, false), ("dust", false, false), ("back", false, false), ("level", false, false),
                ("onto tiled", false, false), ("onto particle", false, false), ("onto nothing", false, false), ("untagged", false, false) })
            {
                Check(uses.TryGetValue(name + ".png", out var use), $"no use of {name}");
                var image = new Image { Use = use };
                Check(image.Paddable == padded && (!padded || image.Repeats == repeats), $"use of {name}: {use}");
            }
        }
        finally { File.Delete(path); }
        Check(!new Image().Paddable, "an image without a known use is padded");
    }

    // Charts of version 8 and older keep their decorations among the actions.
    private static void OldUses()
    {
        string path = Path.GetTempFileName();
        try
        {
            string Event(string type, string name, string tag, string more = "") =>
                $"{{\"floor\":1,\"eventType\":\"{type}\",\"decorationImage\":\"{name}.png\",\"tag\":\"{tag}\"{more}}}";
            File.WriteAllText(path, "{\"pathData\":\"RRRR\",\"settings\":{\"version\":4,\"bpm\":120},\"actions\":[" + string.Join(",",
                Event("AddDecoration", "own", "a"), Event("AddDecoration", "tiled", "b", ",\"tile\":[3, 3]"), Event("MoveDecorations", "swap", "a"),
                Event("MoveDecorations", "onto tiled", "b")) + "]}");
            using var draft = StreamingChartLoader.Scan(path, CancellationToken.None);
            var uses = new ConcurrentDictionary<string, Use>();
            typeof(TexturePrefetch).GetMethod("Names", Hidden).Invoke(null, new object[] { draft, uses });
            foreach (var (name, want) in new[] { ("own", Use.Own), ("tiled", Use.Other), ("swap", Use.Swap), ("onto tiled", Use.Other) })
                Check(uses.TryGetValue(name + ".png", out var use) && use == want, $"use of {name} in an old chart: {use}");
            Check(TexturePrefetch.Enough(draft, 1) && TexturePrefetch.Enough(draft, 2) && !TexturePrefetch.Enough(draft, 3), "decorations of an old chart");
        }
        finally { File.Delete(path); }
    }

    // Which images of a load are packed, and how large their textures are.
    private static void Choice()
    {
        var batch = new TexturePrefetch();
        void Put(object o, string name, object value) => o.GetType().GetField(name, Hidden).SetValue(o, value);
        T Get<T>(string name) => (T)typeof(TexturePrefetch).GetField(name, Hidden).GetValue(batch);
        Get<Dictionary<int, TextureFormat>>("verified").Add(0, TextureFormat.RGBA32);
        Put(batch, "packing", true);
        Put(batch, "maxSide", 16384);
        Image Add(int w, int h, Use use, bool known = true)
        {
            var image = new Image { Path = $"{w} {h} {use} {known}", Owner = batch, Width = w, Height = h, Use = use, Known = known, Order = Get<List<Image>>("sized").Count };
            Get<List<Image>>("sized").Add(image);
            return image;
        }
        Image whole = Add(512, 512, Use.Other), own = Add(511, 510, Use.Own), swap = Add(511, 510, Use.Swap), both = Add(511, 512, Use.Own | Use.Swap),
            tiled = Add(511, 510, Use.Own | Use.Other), few = Add(255, 2001, Use.Other), huge = Add(16385, 300, Use.Other), small = Add(31, 510, Use.Own), thin = Add(9, 9001, Use.Own), unknown = Add(511, 510, Use.Own, false);
        typeof(TexturePrefetch).GetMethod("Arrange", Hidden).Invoke(batch, null);
        void Expect(Image image, bool packed, int wide, int high) =>
            Check(image.Packed == packed && image.Wide == wide && image.High == high, $"{image.Path}: packed {image.Packed}, {image.Wide}x{image.High}");
        Expect(whole, true, 512, 512);
        Expect(own, true, 512, 512);
        Expect(swap, true, 516, 512);
        Expect(both, true, 512, 512);
        // Extra texels would show, so the image is resized.
        Expect(tiled, true, 512, 512);
        Check(tiled.Resized && !tiled.Padded && tiled.DecodeWidth == 511 && tiled.DecodeHeight == 510 && !own.Resized, "a repeated image keeps its texels");
        Expect(few, false, 255, 2001);
        Expect(huge, false, 16385, 300);
        Expect(small, false, 31, 510);
        Expect(thin, false, 9, 9001);
        Expect(unknown, false, 511, 510);
        swap.Format = TextureFormat.DXT5;
        tiled.Format = TextureFormat.DXT5;
        Check(!NativeCodec.Available || swap.Room == swap.Size && tiled.Room == tiled.Size, "memory of images that are packed while they are read");
        NativeCodec.Enabled = false;
        Check(swap.Size == 516 * 512 && swap.Room == 516 * 512 * 5, "memory of a padded image");
        Check(tiled.Room == 512 * 512 * 5 + 511 * 510 * 4, "memory of a resized image");
        NativeCodec.Enabled = true;
        typeof(TexturePrefetch).GetMethod("Fail", Hidden).Invoke(batch, new object[] { own });
        Check(own.Wide == 511 && !own.Padded, "an image left to the game stays padded");
    }

    // Decoded, padded and packed from a file, then through the disk cache.
    private static void PaddedFiles(string dir)
    {
        byte[] buffer = null;
        foreach (int color in new[] { 6, 2 })
        foreach (var use in new[] { Use.Own, Use.Swap })
        {
            const int w = 701, h = 599;
            int step = color == 2 ? 3 : 4;
            var rows = new byte[(w * step + 1) * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = y * (w * step + 1) + 1 + x * step;
                    rows[i] = (byte)(x / 3);
                    rows[i + 1] = (byte)(y / 3);
                    rows[i + 2] = (byte)((x + y) / 6);
                    if (step == 4) rows[i + 3] = (byte)(255 - x / 4);
                }
            string path = Path.Combine(dir, $"{color} {use}.png");
            File.WriteAllBytes(path, Png(w, h, 8, color, Pack(rows, CompressionLevel.Fastest), 65536));
            var image = new Image { Path = path, Use = use };
            Check(image.Probe() && image.Width == w && image.Height == h, "odd PNG header");
            var plainFormat = image.Source = image.Format = color == 2 ? TextureFormat.RGB24 : TextureFormat.RGBA32;
            var plain = Bytes(image);
            image.Packed = image.Padded = true;
            image.Format = TextureFormat.DXT5;
            var packed = Bytes(image);
            Near(plain, packed, image, step);
            // Images that the player decoded go through the same code on all cores.
            foreach (bool pads in new[] { true, false })
            {
                int wide = pads ? image.Wide : BlockCodec.Align4(w), high = pads ? image.High : BlockCodec.Align4(h);
                byte[] one = Packing(false), all = Packing(true);
                Check(one.SequenceEqual(all), "packed on all cores");
                Check(!pads || one.SequenceEqual(packed), "two ways to pack a padded image");

                byte[] Packing(bool parallel)
                {
                    var from = new byte[Math.Max(w, wide) * Math.Max(h, high) * step];
                    plain.CopyTo(from, 0);
                    var to = new byte[wide * high];
                    GCHandle a = GCHandle.Alloc(from, GCHandleType.Pinned), b = GCHandle.Alloc(to, GCHandleType.Pinned);
                    try { TexturePrefetch.Pack(a.AddrOfPinnedObject(), w, h, step, b.AddrOfPinnedObject(), wide, high, pads, image.Repeats, parallel); }
                    finally { a.Free(); b.Free(); }
                    return to;
                }
            }
            Check(!packed.SequenceEqual(new byte[packed.Length]), "nothing packed");

            // The writer keeps it under its own name, with the sides of the texture.
            Cache(Path.Combine(dir, "cache" + color + use), () =>
            {
                TextureCache.Open();
                CacheWriter.Add(image);
                CacheWriter.Start();
                var running = AccessTools.Field(typeof(CacheWriter), "running");
                for (int i = 0; (int)running.GetValue(null) != 0; i++) { Check(i < 3000, "cache writer finishes"); Thread.Sleep(10); }
                Check(TextureCache.Find(path, image.Length, image.Time) == null && TextureCache.Find(path, image.Length, image.Time, TextureCache.Form(TextureFormat.DXT5, false, false)) == null,
                    "a padded image under the name of another form");
                var owner = new TexturePrefetch();
                typeof(TexturePrefetch).GetField("packing", Hidden).SetValue(owner, true);
                typeof(TexturePrefetch).GetField("maxSide", Hidden).SetValue(owner, 16384);
                var again = new Image { Path = path, Use = use, Owner = owner };
                Check(again.Probe() && again.PackedEntry is { } entry && entry.Width == image.Wide && entry.Height == image.High, "padded image not found again");
                var read = new byte[image.Size];
                var memory = GCHandle.Alloc(read, GCHandleType.Pinned);
                try { for (int i = 0; i < again.PackedEntry.Sizes.Length; i++) Check(TextureCache.Read(again.PackedEntry, i, ref buffer, memory.AddrOfPinnedObject(), read.Length), "padded entry"); }
                finally { memory.Free(); }
                Check(read.SequenceEqual(packed), "padded image from the cache");
                // Another use may need other neighbours at the edge.
                again = new Image { Path = path, Use = use == Use.Own ? Use.Swap : Use.Own, Owner = owner };
                Check(again.Probe() && again.PackedEntry == null, "entry of another use");
                again = new Image { Path = path, Use = Use.Other, Owner = owner };
                Check(again.Probe() && again.PackedEntry == null, "entry for a repeated image");
                // That one is resized and has an entry of its own.
                (again.SourceWidth, again.SourceHeight, again.Width, again.Height) = (w, h, 700, 600);
                again.Source = plainFormat;
                again.Packed = true;
                again.Format = TextureFormat.DXT5;
                var resized = Bytes(again);
                Check(resized.Length == 700 * 600 && !resized.SequenceEqual(new byte[resized.Length]), "nothing resized");
                CacheWriter.Add(again);
                CacheWriter.Start();
                for (int i = 0; (int)running.GetValue(null) != 0; i++) { Check(i < 3000, "cache writer finishes"); Thread.Sleep(10); }
                again = new Image { Path = path, Use = Use.Other, Owner = owner };
                Check(again.Probe() && again.PackedEntry is { Width: 700, Height: 600 } && again.Width == w, "resized image not found again");
                again = new Image { Path = path, Use = use, Owner = owner };
                Check(again.Probe() && again.PackedEntry.Width == image.Wide, "a padded image takes the resized entry");
            });
        }

        byte[] Bytes(Image image)
        {
            image.Pixels = Marshal.AllocHGlobal(image.Size);
            try
            {
                Check(image.Fill(ref buffer), "odd PNG refused");
                var bytes = new byte[image.Size];
                Marshal.Copy(image.Pixels, bytes, 0, bytes.Length);
                return bytes;
            }
            finally { Marshal.FreeHGlobal(image.Pixels); image.Pixels = IntPtr.Zero; }
        }
        void Near(byte[] plain, byte[] packed, Image image, int step)
        {
            Check(packed.Length == image.Wide * image.High && image.Wide % 4 == 0 && image.High % 4 == 0 && image.Wide > image.Width, "size of the padded texture");
            var block = new byte[64];
            for (int y = 0; y < image.High; y += 4)
                for (int x = 0; x < image.Wide; x += 4)
                {
                    int at = y * image.Wide + x * 4;
                    Unpack(BitConverter.ToUInt64(packed, at), BitConverter.ToUInt64(packed, at + 8), block);
                    for (int i = 0; i < 16; i++)
                    {
                        int px = x + i % 4, py = y + i / 4;
                        if (px >= image.Width || py >= image.Height) continue;
                        // The last block of a repeating image also holds the first texels.
                        int bound = x + 4 > image.Width || y + 4 > image.Height ? 90 : 9;
                        for (int c = 0; c < step; c++)
                            Check(Math.Abs(block[i * 4 + c] - plain[(py * image.Width + px) * step + c]) <= bound, $"padded texel {px},{py}: {block[i * 4 + c]}");
                    }
                }
        }
    }

    // The disk cache in a temporary folder.
    private static void Cache(string folder, Action work)
    {
        var fields = new[] { "directory", "opened", "version" }.Select(name => AccessTools.Field(typeof(TextureCache), name)).ToArray();
        var before = fields.Select(f => f.GetValue(null)).ToArray();
        Directory.CreateDirectory(folder);
        try
        {
            fields[0].SetValue(null, folder);
            fields[1].SetValue(null, true);
            fields[2].SetValue(null, "test");
            work();
        }
        finally { for (int i = 0; i < fields.Length; i++) fields[i].SetValue(null, before[i]); }
    }
}
