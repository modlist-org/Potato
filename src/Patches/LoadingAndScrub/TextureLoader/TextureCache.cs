using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace Potato;

// Decoded chart images, kept between sessions. An entry is used only for the same path, file size and write time, and
// every block has a checksum. Any problem here only costs a normal decode.
internal static unsafe class TextureCache
{
    private const long Cap = 1L << 30;
    // Whole pixels for both 3 and 4 byte formats, and small enough to share one large image between workers.
    internal const int Block = 3 << 20;
    private const ulong Magic = 0x3130584554544f50;
    private static readonly object gate = new();
    // The newest load that found or wrote each entry.
    private static readonly Dictionary<string, int> used = new(StringComparer.Ordinal);
    private static string directory, version;
    private static bool opened;
    internal static bool Enabled => directory != null;
    internal static int Load { get; private set; }

    internal sealed class Entry
    {
        internal string File;
        internal int Width, Height;
        internal TextureFormat Format;
        internal long[] Offsets;
        internal int[] Sizes;
        internal ulong[] Sums;
    }

    // Main thread, at the start of a load.
    internal static void Open()
    {
        lock (gate) Load++;
        if (opened) return;
        opened = true;
        try
        {
            version = Application.unityVersion;
            string path = Path.Combine(Application.persistentDataPath, "PotatoTexCache");
            Directory.CreateDirectory(path);
            foreach (string left in Directory.GetFiles(path, "*.tmp"))
                if (File.GetLastWriteTimeUtc(left) < DateTime.UtcNow.AddHours(-1)) File.Delete(left);
            string probe = Path.Combine(path, Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllBytes(probe, new byte[1]);
            File.Delete(probe);
            directory = path;
        }
        catch (Exception ex) { Main.Warn($"Decoded images will not be kept on disk: {ex.Message}"); }
    }

    // No file has this name, so both forms of an image keep their own entry.
    private static string Key(string path, bool packed) => packed ? path + "\nBC3" : path;

    private static string Name(string path, long length, long time)
    {
        ulong hash = 14695981039346656037;
        foreach (char c in $"{path}\n{length}\n{time}\n{version}") hash = (hash ^ c) * 1099511628211;
        return Path.Combine(directory, hash.ToString("x16") + ".tex");
    }

    private static void Use(string name, int load)
    {
        lock (gate)
            if (!used.TryGetValue(name, out int last) || last < load) used[name] = load;
    }

    // This load uses the entry.
    internal static void Keep(Entry entry)
    {
        if (entry.File == null) return;
        Use(entry.File, Load);
        // The write time orders entries for removal.
        try { File.SetLastWriteTimeUtc(entry.File, DateTime.UtcNow); }
        catch (Exception) { }
    }

    // A later load already has this image on disk.
    internal static bool Superseded(TexturePrefetch.Image image)
    {
        if (directory == null) return true;
        lock (gate) return used.TryGetValue(Name(Key(image.Path, image.Packed), image.Length, image.Time), out int last) && last > image.Load;
    }

    internal static Entry Find(string path, long length, long time, bool packed = false, bool keep = true)
    {
        if (directory == null) return null;
        try
        {
            string name = Name(Key(path, packed), length, time);
            if (!File.Exists(name)) return null;
            Entry entry;
            using (var file = new FileStream(name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 8192))
            using (var input = new BinaryReader(file, Encoding.UTF8))
            {
                if (input.ReadUInt64() != Magic || input.ReadString() != path || input.ReadInt64() != length ||
                    input.ReadInt64() != time || input.ReadString() != version) return null;
                entry = new Entry { File = name, Width = input.ReadInt32(), Height = input.ReadInt32(),
                    Format = (TextureFormat)input.ReadInt32() };
                if (entry.Width is <= 0 or > 16384 || entry.Height is <= 0 or > 16384 ||
                    (packed ? entry.Format != TextureFormat.DXT5 || (entry.Width | entry.Height) % 4 != 0
                        : entry.Format is not (TextureFormat.RGBA32 or TextureFormat.RGB24))) return null;
                int count = input.ReadInt32();
                long size = (long)entry.Width * entry.Height * TexturePrefetch.Image.PixelSize(entry.Format);
                if (count != (size + Block - 1) / Block) return null;
                entry.Offsets = new long[count];
                entry.Sizes = new int[count];
                entry.Sums = new ulong[count];
                ulong header = 0;
                for (int i = 0; i < count; i++)
                {
                    entry.Sizes[i] = input.ReadInt32();
                    entry.Sums[i] = input.ReadUInt64();
                    if (entry.Sizes[i] <= 0 || entry.Sizes[i] > PixelCodec.Bound(Block)) return null;
                    header = (header ^ entry.Sums[i] ^ (ulong)entry.Sizes[i]) * 1099511628211;
                }
                if (input.ReadUInt64() != header) return null;
                long at = file.Position;
                for (int i = 0; i < count; at += entry.Sizes[i++]) entry.Offsets[i] = at;
                if (at != file.Length) return null;
            }
            if (keep) Keep(entry);
            return entry;
        }
        catch (Exception) { return null; }
    }

    internal static bool Read(Entry entry, int block, ref byte[] buffer, IntPtr pixels, int size)
    {
        int packed = entry.Sizes[block];
        if (buffer == null || buffer.Length < packed) buffer = new byte[Math.Max(packed, PixelCodec.Bound(Block))];
        using (var file = new FileStream(entry.File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1))
        {
            file.Position = entry.Offsets[block];
            for (int at = 0; at < packed;)
            {
                int n = file.Read(buffer, at, packed - at);
                if (n == 0) return false;
                at += n;
            }
        }
        long start = (long)block * Block;
        fixed (byte* source = buffer)
            return PixelCodec.Checksum(source, packed) == entry.Sums[block] &&
                PixelCodec.Unpack(source, packed, (byte*)pixels + start, (int)Math.Min(Block, size - start));
    }

    // False when the cache has no room left for this load, or no longer works.
    internal static bool Write(int load, string path, long length, long time, int width, int height, TextureFormat format, IntPtr pixels, int size)
    {
        if (directory == null) return false;
        string name = Name(Key(path, format == TextureFormat.DXT5), length, time), temporary = name + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (File.Exists(name)) File.Delete(name);
            int count = (int)(((long)size + Block - 1) / Block);
            var sizes = new int[count];
            var sums = new ulong[count];
            var buffer = new byte[PixelCodec.Bound(Block)];
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            using (var output = new BinaryWriter(file, Encoding.UTF8))
            {
                output.Write(Magic);
                output.Write(path);
                output.Write(length);
                output.Write(time);
                output.Write(version);
                output.Write(width);
                output.Write(height);
                output.Write((int)format);
                output.Write(count);
                output.Flush();
                long table = file.Position;
                file.Position = table + count * 12L + 8;
                for (int i = 0; i < count; i++)
                {
                    int start = i * Block;
                    fixed (byte* target = buffer)
                    {
                        sizes[i] = PixelCodec.Pack((byte*)pixels + start, Math.Min(Block, size - start), format == TextureFormat.RGB24 ? 3 : 4, target);
                        sums[i] = PixelCodec.Checksum(target, sizes[i]);
                    }
                    file.Write(buffer, 0, sizes[i]);
                }
                file.Position = table;
                ulong header = 0;
                for (int i = 0; i < count; i++)
                {
                    output.Write(sizes[i]);
                    output.Write(sums[i]);
                    header = (header ^ sums[i] ^ (ulong)sizes[i]) * 1099511628211;
                }
                output.Write(header);
            }
            if (!Trim(new FileInfo(temporary).Length, load))
            {
                File.Delete(temporary);
                return false;
            }
            File.Move(temporary, name);
            Use(name, load);
            return true;
        }
        catch (Exception ex)
        {
            directory = null;
            Main.Warn($"Decoded images are no longer kept on disk: {ex.Message}");
            try { File.Delete(temporary); }
            catch (Exception) { }
            return false;
        }
    }

    // Removes the entries unused for longest. Images of this load and later ones stay, or a chart above the cap would
    // replace its own entries on every load. Nothing makes room for an entry that cannot fit beside them.
    private static bool Trim(long added, int load)
    {
        var files = new DirectoryInfo(directory).GetFiles("*.tex");
        long total = 0, kept = 0;
        var old = new List<FileInfo>();
        foreach (var file in files)
        {
            // Reads the file system, so not under the lock a new load takes.
            long size = file.Length;
            total += size;
            bool keep;
            lock (gate) keep = used.TryGetValue(file.FullName, out int last) && last >= load;
            if (keep) kept += size;
            else old.Add(file);
        }
        bool fits = kept + added <= Cap;
        if (fits) total += added;
        if (total <= Cap) return fits;
        old.Sort((a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
        foreach (var file in old)
        {
            // A load that just started may have found it.
            lock (gate)
            {
                if (used.TryGetValue(file.FullName, out int last) && last >= load) continue;
                used.Remove(file.FullName);
            }
            file.Delete();
            if ((total -= file.Length) <= Cap) return fits;
        }
        return false;
    }
}
