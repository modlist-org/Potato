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
        int same = 0, refused = 0;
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
        }
        finally { TexturePrefetch.Libraries = libraries; Zlib.Available = true; }
        Console.WriteLine($"System libz PNG: {same} images identical to the managed path, {refused} damaged files refused PASS");
    }
}
