using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using Potato;
using UnityEngine;
using CompressionLevel = System.IO.Compression.CompressionLevel;
using Image = Potato.TexturePrefetch.Image;

// PotatoNative.dll beside the tests has to give what the managed decoders give, bit for bit.
internal sealed partial class VirtualFixture
{
    private static void NativeCodecCheck(string dir)
    {
        if (!NativeCodec.Available)
        {
            Console.WriteLine("Native image decoder NOT RUN: no PotatoNative.dll");
            return;
        }
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            int group = NativeCodec.Group(12);
            if (group == 1 && NativeCodec.Group(0) != 1) throw new Exception("CPU group restore failed");
            if (group < 0) throw new Exception("CPU group unavailable in native library or OS");
            Console.WriteLine($"CPU group {(group == 1 ? "apply/restore" : "ineligible topology or affinity")} PASS");
        }
        var random = new System.Random(71);
        int same = 0, refused = 0;
        foreach (int color in new[] { 2, 3, 6 })
        foreach (var (w, h) in new[] { (1, 1), (3, 5), (4, 4), (5, 8), (17, 33), (64, 64), (127, 66), (400, 401), (701, 599), (2050, 70) })
        foreach (int split in new[] { 65536, 7 })
        {
            if (split == 7 && w * h > 5000) continue;
            int step = color == 6 ? 4 : color == 2 ? 3 : 1;
            var rows = new byte[(w * step + 1) * h];
            for (int y = 0; y < h; y++)
            {
                int row = y * (w * step + 1);
                // Every filter over noise, flat color and soft ramps.
                rows[row] = (byte)random.Next(5);
                int kind = random.Next(3);
                for (int i = 1; i <= w * step; i++) rows[row + i] = (byte)(color == 3 ? random.Next(2) : kind == 0 ? random.Next(256) : kind == 1 ? 0 : random.Next(3));
                if (color == 3) rows[row] = 0;
            }
            var file = Png(w, h, 8, color, Pack(rows, CompressionLevel.Fastest), split);
            if (color == 3) file = Insert(file, 33, "PLTE", new byte[] { 1, 2, 3, 250, 128, 7 }, "tRNS", new byte[] { 90 });
            Compare(file, true);
            for (int i = 0; i < 6; i++)
            {
                var broken = (byte[])file.Clone();
                if (i < 3) broken[random.Next(broken.Length)] ^= (byte)(1 << random.Next(8));
                else Array.Resize(ref broken, random.Next(45, broken.Length));
                Compare(broken, false);
            }
            // Bytes behind the end belong to nothing.
            Compare(file.Concat(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14 }).ToArray(), true);
        }
        // Every kind of block: flat, two colors, ramps, noise, and each with transparent pixels.
        const int side = 64;
        for (int round = 0; round < 600; round++)
        {
            foreach (int step in new[] { 3, 4 })
            {
                var pixels = new byte[side * side * step];
                int range = new[] { 1, 2, 4, 40, 256 }[random.Next(5)], clear = random.Next(4), soft = random.Next(2), start = random.Next(257 - range);
                for (int i = 0; i < pixels.Length; i++)
                    pixels[i] = step == 4 && i % 4 == 3 ? (byte)(random.Next(4) < clear ? 0 : soft == 0 ? 255 : random.Next(256)) : (byte)(start + random.Next(range));
                GCHandle from = GCHandle.Alloc(pixels, GCHandleType.Pinned), a = GCHandle.Alloc(new byte[side * side], GCHandleType.Pinned), b = GCHandle.Alloc(new byte[side * side], GCHandleType.Pinned);
                BlockCodec.Encode(from.AddrOfPinnedObject(), side, step, a.AddrOfPinnedObject(), 0, side / 4);
                NativeCodec.Encode(from.AddrOfPinnedObject(), side, step, b.AddrOfPinnedObject(), 0, side / 4);
                Check(((byte[])a.Target).SequenceEqual((byte[])b.Target), $"native BC3, {step} bytes per pixel, range {range}, clear {clear}");
                from.Free();
                a.Free();
                b.Free();
            }
        }
        MoreKinds(dir, random);
        Bc7Blocks(random);
        Check(same > 100 && refused > 100, $"native decoder: {same} same, {refused} refused");
        Console.WriteLine($"Native image decoder PASS, {same} files, {refused} damaged");

        void Compare(byte[] bytes, bool good)
        {
            string path = Path.Combine(dir, "native.png");
            File.WriteAllBytes(path, bytes);
            var formats = new[] { TextureFormat.RGBA32, TextureFormat.RGB24, TextureFormat.DXT5 };
            foreach (var format in formats)
            {
                byte[] slow = Read(path, format, false), fast = Read(path, format, true);
                Check(slow == null == (fast == null) && (slow == null || slow.SequenceEqual(fast)), $"native PNG as {format}: {slow?.Length} and {fast?.Length} bytes");
                Check(!good || slow != null || format == TextureFormat.RGB24, "a good PNG is refused");
                if (slow == null) refused++;
                else same++;
            }
        }
    }

    // The pixels of an image file as the workers make them, or null. sides: how those of BC3 become multiples of 4, with
    // the last column and row, as a repeating texture, or by resizing.
    private static byte[] Read(string path, TextureFormat format, bool native, int sides = 0)
    {
        NativeCodec.Enabled = native;
        byte[] buffer = null;
        try
        {
            var image = new Image { Path = path, Use = sides == 1 ? TexturePrefetch.Use.Swap : TexturePrefetch.Use.Own };
            if (!image.Probe() || format == TextureFormat.RGB24 && image.Alpha) return null;
            image.Format = format;
            if (Image.Compressed(format)) (image.Packed, image.Padded, image.Source) = (true, sides != 2 && !image.Whole, image.Alpha || path.EndsWith(".png") ? TextureFormat.RGBA32 : TextureFormat.RGB24);
            if (sides == 2) (image.SourceWidth, image.SourceHeight, image.Width, image.Height) = (image.Width, image.Height, BlockCodec.Align4(image.Width), BlockCodec.Align4(image.Height));
            var result = new byte[image.Size];
            var pin = GCHandle.Alloc(result, GCHandleType.Pinned);
            image.Pixels = pin.AddrOfPinnedObject();
            try { return image.Fill(ref buffer) ? result : null; }
            finally { pin.Free(); }
        }
        finally { NativeCodec.Enabled = true; }
    }

    private static byte[] Bc7(byte[] pixels, int width, int height, int step, int wide, int high, bool pads, bool repeats)
    {
        var room = new byte[Math.Max(width, wide) * Math.Max(height, high) * step];
        pixels.CopyTo(room, 0);
        var blocks = new byte[wide * high];
        GCHandle from = GCHandle.Alloc(room, GCHandleType.Pinned), to = GCHandle.Alloc(blocks, GCHandleType.Pinned);
        try { TexturePrefetch.Pack(from.AddrOfPinnedObject(), width, height, step, to.AddrOfPinnedObject(), wide, high, pads, repeats, false, true); }
        finally { from.Free(); to.Free(); }
        return blocks;
    }

    // BC7 read back with an independent decoder.
    private static void Bc7Blocks(System.Random random)
    {
        const int side = 64;
        var got = new byte[64];
        long worse = 0, better = 0;
        for (int round = 0; round < 240; round++)
        {
            int kind = round % 6, step = round % 12 == 0 ? 3 : 4;
            var pixels = new byte[side * side * step];
            for (int block = 0; block < side * side / 16; block++)
            {
                int level = random.Next(1, 255);
                uint first = (uint)random.Next() << 1 | 1, second = (uint)random.Next() << 1;
                for (int i = 0; i < 16; i++)
                {
                    int x = i & 3, at = (block / (side / 4) * 4 + i / 4) * side + block % (side / 4) * 4 + x, a = Math.Max(0, Math.Min(255, level + (x - 1) * 200));
                    uint color = kind switch
                    {
                        0 => first,
                        1 => a == 0 ? 0u : (uint)a << 24 | 0xffffff,
                        2 => 0xff000000 | (uint)(level * 3 / 4 + x * 16) * 0x010101,
                        3 => (uint)(i * 17) << 24 | 0x4080c0,
                        4 => random.Next(2) == 0 ? first | 0xff000000 : second & 0xffffff,
                        _ => (uint)random.Next() << 1 | (uint)random.Next(2)
                    };
                    for (int c = 0; c < step; c++) pixels[at * step + c] = (byte)(color >> (c * 8));
                }
            }
            byte[] seven = Bc7(pixels, side, side, step, side, side, false, false), three = new byte[side * side];
            GCHandle from = GCHandle.Alloc(pixels, GCHandleType.Pinned), to = GCHandle.Alloc(three, GCHandleType.Pinned);
            BlockCodec.Encode(from.AddrOfPinnedObject(), side, step, to.AddrOfPinnedObject(), 0, side / 4);
            from.Free();
            to.Free();
            for (int form = 0; form < 2; form++)
                for (int block = 0; block < side * side / 16; block++)
                {
                    var blocks = form == 0 ? seven : three;
                    ulong low = BitConverter.ToUInt64(blocks, block * 16), high = BitConverter.ToUInt64(blocks, block * 16 + 8);
                    if (form == 0) Unpack7(low, high, got);
                    else Unpack(low, high, got);
                    for (int i = 0; i < 16; i++)
                    {
                        int at = (block / (side / 4) * 4 + i / 4) * side + block % (side / 4) * 4 + (i & 3);
                        int alpha = step == 4 ? pixels[at * 4 + 3] : 255;
                        if (form == 0 && alpha % 255 == 0) Check(got[i * 4 + 3] == alpha, $"BC7 alpha {got[i * 4 + 3]} for {alpha}, kind {kind}");
                        for (int c = 0; c < 4; c++)
                        {
                            double want = c == 3 ? alpha : pixels[at * step + c] * alpha / 255.0, have = c == 3 ? got[i * 4 + 3] : got[i * 4 + c] * got[i * 4 + 3] / 255.0;
                            // Noise in four channels fits neither. It only has to be a valid block.
                            long error = kind == 5 ? 0 : (long)((want - have) * (want - have));
                            if (form == 0) better += error;
                            else worse += error;
                            if (form == 0) Check(Math.Abs(want - have) <= new[] { 0.001, 10, 2, 4, 2, 255 }[kind], $"BC7 kind {kind}, channel {c}: {have} for {want}");
                        }
                    }
                }
        }
        Check(better < worse, $"BC7 error {better}, BC3 {worse}");
        Console.WriteLine($"BC7 blocks PASS, squared error {better / (double)worse:P0} of that of BC3");
    }

    // Modes 5 and 6, the only ones that the encoder writes.
    private static void Unpack7(ulong low, ulong high, byte[] to)
    {
        int at = 0;
        int Take(int bits)
        {
            int value = 0;
            for (int i = 0; i < bits; i++, at++) value |= (int)((at < 64 ? low >> at : high >> (at - 64)) & 1) << i;
            return value;
        }
        int mode = 0;
        while (Take(1) == 0) mode++;
        Check(mode is 5 or 6, $"BC7 mode {mode}");
        int[] four = { 0, 21, 43, 64 }, sixteen = { 0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64 };
        int turn = mode == 5 ? Take(2) : 0;
        var ends = new int[4, 2];
        for (int c = 0; c < (mode == 5 ? 3 : 4); c++) for (int e = 0; e < 2; e++) ends[c, e] = Take(7);
        if (mode == 5) for (int e = 0; e < 2; e++) ends[3, e] = Take(8);
        for (int e = 0; e < 2; e++)
        {
            int odd = mode == 6 ? Take(1) : 0;
            for (int c = 0; c < (mode == 5 ? 3 : 4); c++) ends[c, e] = ends[c, e] << 1 | (mode == 6 ? odd : ends[c, e] >> 6);
        }
        for (int part = 0; part < (mode == 5 ? 2 : 1); part++)
            for (int i = 0; i < 16; i++)
            {
                int w = mode == 5 ? four[Take(i == 0 ? 1 : 2)] : sixteen[Take(i == 0 ? 3 : 4)];
                for (int c = 0; c < 4; c++)
                    if (mode == 6 || c == 3 == (part == 1)) to[i * 4 + c] = (byte)((ends[c, 0] * (64 - w) + ends[c, 1] * w + 32) >> 6);
            }
        for (int i = 0; turn != 0 && i < 16; i++) (to[i * 4 + 3], to[i * 4 + turn - 1]) = (to[i * 4 + turn - 1], to[i * 4 + 3]);
    }

    private static readonly byte[] jfif = { 0xff, 0xe0, 0, 16, 0x4a, 0x46, 0x49, 0x46, 0, 1, 1, 0, 0, 1, 0, 1, 0, 0 };

    // The kinds that only the native library reads, against the pixels they were made from.
    private static void MoreKinds(string dir, System.Random random)
    {
        string path = Path.Combine(dir, "kind.png");
        var colors = new byte[768];
        random.NextBytes(colors);
        int good = 0;
        foreach (var (color, depth) in new[] { (0, 1), (0, 2), (0, 4), (0, 8), (2, 8), (3, 1), (3, 2), (3, 4), (3, 8), (4, 8), (6, 8) })
        foreach (bool interlaced in new[] { false, true })
        foreach (var (w, h) in new[] { (1, 1), (3, 5), (4, 4), (9, 2), (17, 33), (35, 21), (64, 64), (131, 70), (2050, 9) })
        {
            // A palette that is full, or short by some colors, with the alpha of its first color or without.
            int count = Math.Max(2, (1 << depth) - random.Next(1 << depth) / 2);
            bool clear = random.Next(2) == 0;
            var head = color != 3 ? new byte[0] : Head(count, clear);
            var file = Miniature.Png(depth, color, interlaced, head, w, h);
            File.WriteAllBytes(path, file);
            string name = $"color {color}, {depth} bits, interlaced {interlaced}, {w}x{h}";
            var whole = new byte[w * h * 4];
            for (int i = 0; i < whole.Length; i++)
            {
                int x = i / 4 % w, y = h - 1 - i / 4 / w, c = i % 4;
                int At(int channel) => Miniature.Value(x, y, channel);
                whole[i] = (byte)(color switch
                {
                    3 => c < 3 ? colors[(At(0) >> 8) % count * 3 + c] : clear && (At(0) >> 8) % count == 0 ? 90 : 255,
                    0 => c == 3 ? 255 : (At(0) >> 16 - depth) * 255 / ((1 << depth) - 1),
                    4 => At(c / 3) >> 8,
                    _ => c == 3 && color == 2 ? 255 : At(c) >> 8
                });
            }
            Check(Read(path, TextureFormat.RGBA32, true).SequenceEqual(whole), "native PNG, " + name);
            bool alpha = color >= 4 || color == 3 && clear;
            var plain = Read(path, TextureFormat.RGB24, true);
            Check(alpha ? plain == null : plain.SequenceEqual(whole.Where((_, i) => i % 4 != 3)), "native PNG as RGB24, " + name);
            int wide = (w + 3) & ~3, high = (h + 3) & ~3;
            var padded = new byte[wide * high * 4];
            for (int i = 0; i < padded.Length; i++) padded[i] = whole[(Math.Min(i / 4 / wide, h - 1) * w + Math.Min(i / 4 % wide, w - 1)) * 4 + i % 4];
            var blocks = new byte[wide * high];
            GCHandle from = GCHandle.Alloc(padded, GCHandleType.Pinned), to = GCHandle.Alloc(blocks, GCHandleType.Pinned);
            BlockCodec.Encode(from.AddrOfPinnedObject(), wide, 4, to.AddrOfPinnedObject(), 0, high / 4);
            from.Free();
            to.Free();
            Check(Read(path, TextureFormat.DXT5, true).SequenceEqual(blocks), "native PNG as BC3, " + name);
            Check(Read(path, TextureFormat.BC7, true).SequenceEqual(Bc7(padded, wide, high, 4, wide, high, false, false)), "native PNG as BC7, " + name);
            good++;
            for (int i = 0; i < 8; i++)
            {
                var broken = (byte[])file.Clone();
                if (i < 5) broken[random.Next(broken.Length)] ^= (byte)(1 << random.Next(8));
                else Array.Resize(ref broken, random.Next(45, broken.Length));
                File.WriteAllBytes(path, broken);
                // One changed bit never passes the checksums.
                Check(Read(path, TextureFormat.RGBA32, true) == null || i >= 5, "a damaged PNG is accepted, " + name);
                Read(path, TextureFormat.DXT5, true);
            }
        }
        // A pixel without a color.
        var longer = Miniature.Png(4, 3, false, Head(16, false));
        File.WriteAllBytes(path, longer.Take(33).Concat(Head(9, false)).Concat(longer.Skip(33 + 60)).ToArray());
        Check(Read(path, TextureFormat.RGBA32, true) == null, "a color outside the palette");
        // Whole and halved chroma, and gray, as libjpeg-turbo decodes them.
        path = Path.Combine(dir, "kind.jpg");
        foreach (var (sampling, sum) in new[] { (0x22, "UUAKVfvV8cYx"), (0x11, "Q+fIWAAx0vKa"), (0x21, "U+rprN260OEF"), (0x12, "Ih51531fHKuT"), (0, "wBsxAEVowA7X") })
        {
            File.WriteAllBytes(path, Miniature.Jpeg(jfif, sampling));
            foreach (bool native in new[] { false, true })
            {
                var pixels = Read(path, TextureFormat.RGB24, native);
                string found = pixels == null ? "nothing" : Convert.ToBase64String(System.Security.Cryptography.SHA256.Create().ComputeHash(pixels), 0, 9);
                Check(found == sum, $"JPEG with sampling {sampling:x}, native {native}: {found}");
            }
            for (int i = 0; i < 60; i++)
            {
                var broken = Miniature.Jpeg(jfif, sampling);
                broken[random.Next(20, broken.Length)] ^= (byte)(1 << random.Next(8));
                if (i % 4 == 0) Array.Resize(ref broken, random.Next(45, broken.Length));
                File.WriteAllBytes(path, broken);
                byte[] slow = Read(path, TextureFormat.RGB24, false), fast = Read(path, TextureFormat.RGB24, true);
                Check(slow == null == (fast == null) && (slow == null || slow.SequenceEqual(fast)), $"damaged JPEG with sampling {sampling:x}: {slow?.Length} and {fast?.Length} bytes");
            }
        }
        // Every way to make the sides multiples of 4, against the whole image packed at once.
        int packed = 0;
        foreach (var (w, h) in new[] { (5, 2), (6, 6), (7, 9), (17, 16), (18, 35), (64, 33), (131, 70), (255, 513), (301, 259), (512, 600) })
        for (int sides = 0; sides < 3; sides++)
        for (int kind = 0; kind < 8; kind++)
        {
            path = Path.Combine(dir, kind < 3 ? "sides.png" : "sides.jpg");
            int sampling = kind < 3 ? 0 : new[] { 0x22, 0x11, 0x21, 0x12, 0 }[kind - 3];
            File.WriteAllBytes(path, kind < 3 ? Miniature.Png(8, new[] { 2, 3, 6 }[kind], false, kind == 1 ? Head(200, true) : new byte[0], w, h) : Miniature.Jpeg(jfif, sampling, w, h));
            byte[] slow = Read(path, TextureFormat.DXT5, false, sides), fast = Read(path, TextureFormat.DXT5, true, sides);
            Check(slow != null && slow.SequenceEqual(fast), $"native BC3 of {Path.GetExtension(path)} {kind}, {w}x{h}, sides {sides}");
            // The rows one after another against the whole image, as BC7.
            bool color = kind != 1 && kind != 2, whole = (w | h) % 4 == 0;
            int Side(int side) => sides == 2 ? BlockCodec.Align4(side) : whole ? side : PaddedImages.Side(side, sides == 1);
            var pixels = Read(path, color ? TextureFormat.RGB24 : TextureFormat.RGBA32, true);
            Check(Read(path, TextureFormat.BC7, true, sides).SequenceEqual(Bc7(pixels, w, h, color ? 3 : 4, Side(w), Side(h), sides != 2 && !whole, sides == 1)),
                $"native BC7 of {Path.GetExtension(path)} {kind}, {w}x{h}, sides {sides}");
            packed++;
        }
        Console.WriteLine($"Native decoder, further kinds PASS, {good} images, {packed} packed");

        byte[] Head(int count, bool clear)
        {
            var chunks = new List<byte>();
            Chunk(chunks, "PLTE", colors.Take(count * 3).ToArray());
            if (clear) Chunk(chunks, "tRNS", new byte[] { 90 });
            return chunks.ToArray();
        }
    }

    // A system without the libraries that the mod looks for: the first image finds that out, and every image is read all the same.
    private static void MissingLibraries(string dir)
    {
        bool linux = RuntimeInformation.IsOSPlatform(OSPlatform.Linux), mac = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
        bool libraries = TexturePrefetch.Libraries, zlib = Zlib.Available;
        string png = Path.Combine(dir, "missing.png"), jpeg = Path.Combine(dir, "missing.jpg");
        File.WriteAllBytes(png, Miniature.Png(8, 6, false, new byte[0], 131, 70));
        File.WriteAllBytes(jpeg, Miniature.Jpeg(jfif, 0x22, 131, 70));
        try
        {
            foreach (var (path, format) in new[] { (jpeg, TextureFormat.RGB24), (png, TextureFormat.RGBA32) })
            {
                TexturePrefetch.Libraries = Zlib.Available = false;
                var want = Read(path, format, false);
                TexturePrefetch.Libraries = Zlib.Available = true;
                for (int i = 0; i < 2; i++) Check(want != null && want.SequenceEqual(Read(path, format, false)), "image without libraries, " + format);
            }
            Check((linux || !TexturePrefetch.Libraries) && (mac || linux || !Zlib.Available), "a missing library is asked for once");
        }
        finally { (TexturePrefetch.Libraries, Zlib.Available) = (libraries, zlib); }
        Console.WriteLine("Images without system libraries PASS");
    }

    // More chunks at a place in a PNG.
    private static byte[] Insert(byte[] file, int at, string first, byte[] one, string second, byte[] two)
    {
        var result = new List<byte>(file.Take(at));
        Chunk(result, first, one);
        Chunk(result, second, two);
        result.AddRange(file.Skip(at));
        return result.ToArray();
    }
}
