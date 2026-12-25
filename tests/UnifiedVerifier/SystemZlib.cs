using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using HarmonyLib;
using Potato;

internal sealed partial class VirtualFixture
{
    internal static void PngChecks()
    {
        string dir = Path.Combine(Path.GetTempPath(), "potato-png-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            TexturePrefetch.Libraries = false;
            DeepPng70(dir);
            PalettePng(dir);
            SystemZlib(dir);
        }
        finally { Directory.Delete(dir, true); }
    }

    // The libz of macOS against the managed path: the same pixels, and the same damaged files refused.
    static void SystemZlib(string dir)
    {
        if (!Zlib.Available) { Console.WriteLine("System libz PNG SKIPPED: not macOS"); return; }
        bool libraries = TexturePrefetch.Libraries;
        TexturePrefetch.Libraries = false;
        string path = Path.Combine(dir, "zlib.png");
        var random = new Random(71);
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            table[i] = i;
            for (int k = 0; k < 8; k++) table[i] = (table[i] & 1) != 0 ? 0xedb88320 ^ table[i] >> 1 : table[i] >> 1;
        }
        void Word(List<byte> to, uint x) { for (int k = 24; k >= 0; k -= 8) to.Add((byte)(x >> k)); }
        void Chunk(List<byte> to, string type, IEnumerable<byte> data)
        {
            var body = type.Select(c => (byte)c).Concat(data).ToArray();
            Word(to, (uint)body.Length - 4);
            to.AddRange(body);
            Word(to, ~body.Aggregate(uint.MaxValue, (c, x) => table[(byte)(c ^ x)] ^ c >> 8));
        }
        byte[] Png(int w, int h, int depth, int color, byte[] zlib, int split)
        {
            var png = new List<byte> { 0x89, 0x50, 0x4e, 0x47, 13, 10, 26, 10 };
            var header = new List<byte>();
            Word(header, (uint)w);
            Word(header, (uint)h);
            header.AddRange(new byte[] { (byte)depth, (byte)color, 0, 0, 0 });
            Chunk(png, "IHDR", header);
            for (int at = 0; at < zlib.Length; at += split)
            {
                Chunk(png, "IDAT", zlib.Skip(at).Take(split));
                if (at == 0) Chunk(png, "IDAT", new byte[0]);
            }
            Chunk(png, "IEND", new byte[0]);
            return png.ToArray();
        }
        byte[] Pack(byte[] rows, CompressionLevel level)
        {
            var output = new MemoryStream();
            output.WriteByte(0x78);
            output.WriteByte(0x01);
            using (var deflate = new DeflateStream(output, level, true)) deflate.Write(rows, 0, rows.Length);
            uint a = 1, b = 0;
            foreach (byte x in rows) { a = (a + x) % 65521; b = (b + a) % 65521; }
            var sum = new List<byte>();
            Word(sum, b << 16 | a);
            return output.ToArray().Concat(sum).ToArray();
        }
        // Whether libz alone took the file, without the managed path behind it.
        bool Native(byte[] file)
        {
            var pin = GCHandle.Alloc(file, GCHandleType.Pinned);
            try
            {
                var type = typeof(Zlib);
                var pointer = typeof(byte).MakePointerType();
                using var stream = (Zlib)AccessTools.DeclaredConstructor(type, new[] { pointer, typeof(int) })
                    .Invoke(new object[] { pin.AddrOfPinnedObject(), file.Length });
                var row = new byte[1000];
                while (stream.Read(row, 0, row.Length) > 0) { }
                return stream.Finished();
            }
            finally { pin.Free(); }
        }
        byte[] Load(byte[] file, bool native)
        {
            File.WriteAllBytes(path, file);
            Zlib.Available = native;
            var batch = new TexturePrefetch();
            try
            {
                batch.Enqueue(path);
                batch.Run();
                using var image = batch.Take(path);
                Check(Zlib.Available == native, "libz missing");
                if (image == null) return null;
                var bytes = new byte[image.Size];
                Marshal.Copy(image.Pixels, bytes, 0, bytes.Length);
                return bytes;
            }
            finally { batch.Cancel(); Zlib.Available = true; }
        }
        // Changes the file after its header was read, keeping its length, and decodes what is there now.
        bool Changed(byte[] file, bool native, Action<byte[]> change)
        {
            File.WriteAllBytes(path, file);
            var image = new TexturePrefetch.Image { Path = path };
            Check(image.Probe() && image.Cached == null, "PNG header");
            var now = (byte[])file.Clone();
            change(now);
            File.WriteAllBytes(path, now);
            image.Pixels = Marshal.AllocHGlobal(image.Size);
            Zlib.Available = native;
            byte[] buffer = null;
            try { return image.Decode(ref buffer); }
            finally { Marshal.FreeHGlobal(image.Pixels); Zlib.Available = true; }
        }
        int same = 0, refused = 0, changed = 0;
        try
        {
            foreach (var (w, h) in new[] { (1, 1), (7, 5), (255, 130), (640, 481) })
            foreach (var (depth, color) in new[] { (8, 6), (8, 2), (16, 6) })
            for (int kind = 0; kind < 3; kind++)
            {
                // Every filter, over noise, gradients and flat color. The rows are the filtered bytes.
                int stride = w * (color == 2 ? 3 : 4) * depth / 8 + 1;
                var rows = new byte[stride * h];
                for (int i = 0; i < rows.Length; i++)
                    rows[i] = i % stride == 0 ? (byte)(i / stride % 5) : kind == 0 ? (byte)random.Next() : kind == 1 ? (byte)(i % stride / 9) : (byte)0;
                var zlib = Pack(rows, kind == 0 ? CompressionLevel.NoCompression : CompressionLevel.Optimal);
                foreach (int split in new[] { w < 255 ? 1 : 997, 8192, int.MaxValue / 2 })
                {
                    string name = $"PNG {w}x{h} {depth}/{color} {kind} {split}";
                    var file = Png(w, h, depth, color, zlib, split);
                    var expected = Load(file, false);
                    Check(expected != null && Native(file), name + " refused");
                    Check(Load(file, true)?.SequenceEqual(expected) == true, name + " pixels");
                    same++;
                }
                void Refuse(byte[] file, string what)
                {
                    Check(Load(file, false) == null && Load(file, true) == null, what + " accepted");
                    refused++;
                }
                var bad = (byte[])zlib.Clone();
                bad[bad.Length - 1] ^= 1;
                Check(!Native(Png(w, h, depth, color, bad, 8192)), "Adler-32 unchecked by libz");
                Refuse(Png(w, h, depth, color, bad, 8192), "wrong Adler-32");
                Refuse(Png(w, h, depth, color, zlib.Take(zlib.Length / 2).ToArray(), 8192), "truncated stream");
                Refuse(Png(w, h, depth, color, zlib.Concat(new byte[] { 1, 2, 3, 4, 5 }).ToArray(), 8192), "trailing data");
                Refuse(Png(w, h, depth, color, Pack(rows.Take(rows.Length - 1).ToArray(), CompressionLevel.Optimal), 8192), "missing byte");
                Refuse(Png(w, h, depth, color, Pack(rows.Concat(new byte[1]).ToArray(), CompressionLevel.Optimal), 8192), "extra byte");
                var crc = Png(w, h, depth, color, zlib, 8192);
                crc[crc.Length - 13] ^= 1; // The last checksum before IEND.
                Refuse(crc, "wrong CRC");
                // Damaged streams under correct chunk checksums.
                if (w == 255)
                    for (int i = 0; i < 8; i++)
                    {
                        bad = (byte[])zlib.Clone();
                        bad[random.Next(bad.Length)] ^= (byte)random.Next(1, 256);
                        var file = Png(w, h, depth, color, bad, 8192);
                        byte[] managed = Load(file, false), native = Load(file, true);
                        Check(managed == null ? native == null : native?.SequenceEqual(managed) == true, "damaged stream verdict");
                    }
            }
            foreach (var (depth, color) in new[] { (8, 6), (8, 2), (16, 6) })
            {
                var file = Png(6, 4, depth, color, Pack(new byte[(6 * (color == 2 ? 3 : 4) * depth / 8 + 1) * 4], CompressionLevel.Optimal), 8192);
                void Put(byte[] to, int at, int value) { for (int k = 0; k < 4; k++) to[at + k] = (byte)(value >> 24 - 8 * k); }
                // A header that is valid by itself, checksum included.
                Action<byte[]> Header(int at, byte value) => b =>
                {
                    b[at] = value;
                    Put(b, 29, (int)~b.Skip(12).Take(17).Aggregate(uint.MaxValue, (c, x) => table[(byte)(c ^ x)] ^ c >> 8));
                };
                var changes = new List<Action<byte[]>>
                {
                    Header(19, 5), Header(23, 3), Header(24, (byte)(24 - depth)), Header(25, (byte)(8 - color)),
                    Header(26, 1), Header(27, 1), Header(28, 1), b => b[1] = 0, b => b[12] = 0
                };
                foreach (int length in new[] { 0, 12, 14, file.Length - 20, file.Length, int.MaxValue, int.MinValue, -1, -12 })
                {
                    changes.Add(b => Put(b, 8, length)); // IHDR
                    changes.Add(b => Put(b, 33, length == b[36] ? length + 1 : length)); // First IDAT, never its real length
                    changes.Add(b => Put(b, b.Length - 12, length == 0 ? 1 : length)); // IEND
                }
                changes.Add(b => b[b.Length - 8] = (byte)'i'); // No end
                changes.Add(b => Array.Clear(b, 0, b.Length));
                foreach (bool native in new[] { false, true })
                {
                    Check(Changed(file, native, b => { }), "unchanged PNG refused");
                    for (int i = 0; i < changes.Count; i++, changed++)
                        Check(!Changed(file, native, changes[i]), $"changed PNG {depth}/{color} accepted: {i} {native}");
                }
            }
        }
        finally { TexturePrefetch.Libraries = libraries; Zlib.Available = true; }
        Console.WriteLine($"System libz PNG: {same} images identical to the managed path, {refused} damaged and {changed} changed files refused PASS");
    }
}
