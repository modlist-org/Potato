using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using ADOFAI;
using HarmonyLib;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;

namespace Potato;

// Loads a chart's images before the game asks for them. Workers fill the memory of real textures, from the disk cache or
// by decoding the file, and the main thread uploads each one as it completes. LoadTexture then returns the finished
// texture. Images that no decoder here takes go through the game's own LoadTexture in the main thread's idle time.
// Linux decodes with its own libpng and libturbojpeg. Windows and macOS have neither, and use the managed decoders,
// on macOS with the system's libz for the checksums and compressed data of PNG files.
internal sealed class TexturePrefetch
{
    private static TexturePrefetch current;
    // False also makes the tests use the decoder of Windows and macOS.
    internal static bool Libraries = RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
    private static string missing;
    internal static bool Loading => current != null;

    internal enum Step { Probe, Sized, Decode, Decoded, Stock, Ready }

    // How a chart shows an image: as the image of a decoration, through MoveDecorations, or in a way that needs a texture of
    // exactly its size.
    [Flags] internal enum Use { None, Own, Swap, Other = 4 }

    private readonly int generation = LevelLifecycle.LoadNumber;
    private readonly Dictionary<string, Image> images = new(StringComparer.Ordinal);
    private readonly Queue<Image> probes = new(), work = new();
    private readonly List<Image> sized = new(), finished = new(), stock = new();
    // The format that the player gives each kind of image, or 0 if it makes other pixels of it than the decoders here.
    private readonly Dictionary<int, TextureFormat> verified = new();
    // Reserved memory is being filled or uploaded. Held memory belongs to finished textures the game has not asked for.
    // The budget bounds the first, the limit both together.
    private long budget, reserved, limit = long.MaxValue, held;
    // Keep images whose sides allow it as BC7, or BC3 without the native library or on graphics devices before Direct3D 11.
    // Close to the original, not equal to it.
    private bool packing;
    internal static TextureFormat Compact = TextureFormat.DXT5;

    // Main thread. Whether images are to be compressed, and as what.
    private static bool Compress()
    {
        if (!Main.Settings.CompressTextures) return false;
        Compact = NativeCodec.Available && SystemInfo.SupportsTextureFormat(TextureFormat.BC7) ? TextureFormat.BC7 : TextureFormat.DXT5;
        return SystemInfo.SupportsTextureFormat(Compact);
    }
    // The image the game waits for. It is needed now, so neither bound applies.
    private Image wanted;
    // Work in chart order, because not everything fits the limit at once.
    private bool ordered;
    // New files have been probed since the last sort.
    private bool added;
    // The least memory that lets another image start.
    private long smallest;
    // Uploads the render thread may not have taken yet. Their memory is still in use.
    private readonly Queue<(int Number, int Frame, int Size)> uploading = new();
    private Texture2D uploaded;
    private int maxSide;
    // Files named so far, and the most this system reads ahead.
    private int queued, most = Ordinary;
    // Charts naming no more images than this are read ahead in full. Only above it does the bound become the limit.
    private const int Ordinary = 2048;
    private long bound = long.MaxValue;
    // Tests decode without a player, into plain memory.
    private bool direct, stopped;
    private int workers, probing, active;
    // The most bytes that a worker reads at once, so that its buffer need not be larger.
    private int longest;

    internal static void Start(string chart, ChartDraft draft)
    {
        Stop();
        // Few images load about as fast without read-ahead, but only it compresses them.
        if (!RenderGuard.Active<FastJsonAndDecodeModule>() || IntPtr.Size != 8 || GCS.internalLevelName != null || ADOBase.isBundleLevel ||
            !Enough(draft, Main.Settings.CompressTextures ? 1 : 32) || !Replaceable()) return;
        var uses = new System.Collections.Concurrent.ConcurrentDictionary<string, Use>(StringComparer.Ordinal);
        var names = Names(draft, uses);
        if (names.Length == 0) return;
        TextureCache.Open();
        PaddedImages.Trim();
        long memory = (long)SystemInfo.systemMemorySize << 20, graphics = (long)SystemInfo.graphicsMemorySize << 20;
        // 16 GB systems report a little less.
        bool large = memory > 12L << 30;
        var batch = current = new TexturePrefetch
        {
            direct = true, maxSide = SystemInfo.maxTextureSize,
            budget = Math.Clamp(memory / 8, 384L << 20, 768L << 20),
            bound = Math.Clamp(Math.Min(memory / (large ? 4 : 8), graphics / 2), 512L << 20, 8L << 30),
            most = large ? 8192 : Ordinary,
            packing = Compress()
        };
        string directory = Path.GetDirectoryName(chart);
        foreach (string name in names) batch.Enqueue(Path.Combine(directory, name), uses[name]);
        batch.Run();
        // A gameplay load now keeps the main thread busy. Give the workers something to fill first.
        lock (batch.work)
            for (int i = 0; i < 20 && batch.probing > 0; i++) Monitor.Wait(batch.work, 10);
        batch.Pump();
    }

    // In the order a load asks for them: background events, the level's own background, decorations, then swap images.
    private static string[] Names(ChartDraft draft, System.Collections.Concurrent.ConcurrentDictionary<string, Use> uses)
    {
        // Speculation is restricted to plain local names. A miss only costs a stock decode.
        // The first row that names a file gives its place.
        var names = new Dictionary<string, long>(StringComparer.Ordinal);
        // Tags of repeated decorations and of particles.
        var special = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        var tags = new ByteSet<bool>();
        void Add(string name, long place, Use use)
        {
            names[name] = names.TryGetValue(name, out long old) ? Math.Min(old, place) : place;
            uses.AddOrUpdate(name, use, (_, before) => before | use);
        }
        // Charts name a few thousand files in more than a hundred thousand events. The player's allocator has one lock, so
        // every thread collects its own files and reads the rows in place.
        void Scan(long first, List<ActionRef> rows, byte[] field, RowUse use, LevelEventType only = LevelEventType.None) => System.Threading.Tasks.Parallel.For(0, (rows.Count + 1023) / 1024,
            () => new ByteSet<Named>(), (part, _, found) =>
        {
            for (int i = part * 1024, last = Math.Min(rows.Count, i + 1024); i < last; i++)
            {
                var row = rows[i];
                if (row.Length > 8192 || row.Length == 0 || only != LevelEventType.None && row.TypeId != (int)only) continue;
                var bytes = new ReadOnlySpan<byte>(draft.Record(row, out int offset), offset, row.Length);
                var text = Text(bytes, field);
                if (text.IsEmpty) continue;
                ref var file = ref found.At(text, out bool added);
                if (added)
                {
                    string name = System.Text.Encoding.UTF8.GetString(text);
                    file = new Named { Name = Local(name) ? name : null, Place = long.MaxValue };
                }
                if (file.Name == null) continue;
                file.Place = Math.Min(file.Place, first + i);
                file.Use |= use(row, bytes);
            }
            return found;
        }, found =>
        {
            lock (names)
                foreach (ref var file in found.Values)
                    if (file.Name != null) Add(file.Name, file.Place, file.Use);
        });
        Use Decoration(ActionRef row, ReadOnlySpan<byte> bytes)
        {
            if (row.TypeId == (int)LevelEventType.AddDecoration && Single(bytes)) return Use.Own;
            foreach (string tag in Tags(bytes)) special.TryAdd(tag, true);
            return Use.Other;
        }
        Use Move(ActionRef row, ReadOnlySpan<byte> bytes)
        {
            if (tags.Count == 0) return Use.Swap;
            var text = Text(bytes, TagKey);
            // Broken UTF-8 has several spellings, and an event without a tag has one that is not in the file.
            bool plain = true, blank = true;
            foreach (byte b in text)
            {
                plain &= b < 128;
                blank &= b == (byte)' ';
            }
            if (!plain || blank)
            {
                foreach (string tag in Tags(bytes)) if (special.ContainsKey(tag)) return Use.Other;
                return Use.Swap;
            }
            while (!text.IsEmpty)
            {
                int end = text.IndexOf((byte)' ');
                if (end < 0) end = text.Length;
                if (end != 0 && tags.Contains(text.Slice(0, end))) return Use.Other;
                text = text.Slice(Math.Min(end + 1, text.Length));
            }
            return Use.Swap;
        }
        if (draft.SettingsSource is { } settings && settings.AsSpan().IndexOf(BackgroundKey) is >= 0 and var key &&
            Array.IndexOf(settings, (byte)'"', key + BackgroundKey.Length) is > 0 and var open &&
            Array.IndexOf(settings, (byte)'"', open + 1) is var close && close > open && close - open <= 256)
        {
            string background = System.Text.Encoding.UTF8.GetString(settings, open + 1, close - open - 1);
            if (Local(background)) Add(background, -1, Use.Other);
        }
        Scan(-1L << 32, draft.Actions, BackgroundKey, (_, _) => Use.Other, LevelEventType.CustomBackground);
        Scan(0, draft.Decorations, ImageKey, Decoration);
        // Charts of version 8 and older keep them among the actions.
        Scan(0, draft.Actions, ImageKey, Decoration, LevelEventType.AddDecoration);
        foreach (string tag in special.Keys) tags.At(System.Text.Encoding.UTF8.GetBytes(tag), out _);
        Scan(1L << 32, draft.Actions, ImageKey, Move, LevelEventType.MoveDecorations);
        var ordered = System.Linq.Enumerable.ToArray(names);
        Array.Sort(ordered, (a, b) => a.Value.CompareTo(b.Value));
        return Array.ConvertAll(ordered, pair => pair.Key);
    }

    private delegate Use RowUse(ActionRef row, ReadOnlySpan<byte> bytes);
    private struct Named { internal string Name; internal long Place; internal Use Use; }

    // A table keyed by bytes that looks one up without making an array of it. Safe for many readers once filled.
    private sealed class ByteSet<T>
    {
        private int[] buckets = new int[256], next = new int[128];
        private byte[][] keys = new byte[128][];
        private T[] values = new T[128];
        internal int Count { get; private set; }
        internal Span<T> Values => values.AsSpan(0, Count);

        private static uint Hash(ReadOnlySpan<byte> key)
        {
            uint hash = 2166136261;
            foreach (byte b in key) hash = (hash ^ b) * 16777619;
            return hash ^ hash >> 15;
        }

        private int Find(ReadOnlySpan<byte> key, uint hash)
        {
            int i = buckets[hash & (uint)(buckets.Length - 1)] - 1;
            while (i >= 0 && !key.SequenceEqual(keys[i])) i = next[i] - 1;
            return i;
        }

        internal bool Contains(ReadOnlySpan<byte> key) => Find(key, Hash(key)) >= 0;

        internal ref T At(ReadOnlySpan<byte> key, out bool added)
        {
            uint hash = Hash(key);
            int i = Find(key, hash);
            added = i < 0;
            if (!added) return ref values[i];
            if (Count == keys.Length)
            {
                int size = Count * 2;
                Array.Resize(ref keys, size);
                Array.Resize(ref values, size);
                next = new int[size];
                buckets = new int[size * 2];
                for (int k = 0; k < Count; k++) Link(k, Hash(keys[k]));
            }
            keys[i = Count++] = key.ToArray();
            Link(i, hash);
            return ref values[i];
        }

        private void Link(int i, uint hash)
        {
            ref int bucket = ref buckets[hash & (uint)(buckets.Length - 1)];
            next[i] = bucket;
            bucket = i + 1;
        }
    }

    // The text of a field, or nothing.
    private static ReadOnlySpan<byte> Text(ReadOnlySpan<byte> bytes, byte[] field)
    {
        int p = bytes.IndexOf(field);
        if (p < 0) return default;
        bytes = bytes.Slice(p + field.Length);
        p = bytes.IndexOf((byte)'"');
        if (p < 0) return default;
        bytes = bytes.Slice(p + 1);
        int end = bytes.IndexOf((byte)'"');
        return end is <= 0 or > 255 ? default : bytes.Slice(0, end);
    }

    // An event without a tag moves the decorations without one.
    private static string[] Tags(ReadOnlySpan<byte> bytes) =>
        System.Text.Encoding.UTF8.GetString(Text(bytes, TagKey)).Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } tags ? tags : Untagged;

    // Shows its image once. A field in any other spelling counts as repeated.
    private static bool Single(ReadOnlySpan<byte> bytes)
    {
        int p = bytes.IndexOf(TileKey);
        if (p < 0) return true;
        bytes = bytes.Slice(p + TileKey.Length);
        return Next(ref bytes, ':') && Next(ref bytes, '[') && One(ref bytes) && Next(ref bytes, ',') && One(ref bytes) && Next(ref bytes, ']');

        static bool Next(ref ReadOnlySpan<byte> rest, char c)
        {
            while (!rest.IsEmpty && rest[0] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') rest = rest.Slice(1);
            bool same = !rest.IsEmpty && rest[0] == c;
            if (same) rest = rest.Slice(1);
            return same;
        }

        // 1 or 1.0. After any other number the next mark is missing.
        static bool One(ref ReadOnlySpan<byte> rest)
        {
            if (!Next(ref rest, '1')) return false;
            if (rest.IsEmpty || rest[0] != '.') return true;
            do rest = rest.Slice(1); while (!rest.IsEmpty && rest[0] == '0');
            return true;
        }
    }

    // Whether a chart has at least this many decorations.
    internal static bool Enough(ChartDraft draft, int least)
    {
        int found = draft.Decorations.Count;
        for (int i = 0; found < least && i < draft.Actions.Count; i++)
            if (draft.Actions[i].TypeId == (int)LevelEventType.AddDecoration) found++;
        return found >= least;
    }

    private static readonly System.Reflection.MethodInfo loadTexture = AccessTools.DeclaredMethod(typeof(TextureManager), "LoadTexture",
        new[] { typeof(string), typeof(LoadResult).MakeByRefType(), typeof(int) });

    // Another mod that rewrites the loader or the file reader must see every request.
    private static bool Replaceable()
    {
        var info = Harmony.GetPatchInfo(loadTexture);
        if (info != null)
            foreach (var patch in info.Transpilers)
                if (patch.owner != PatchRegistry.HarmonyId) return false;
        return RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(RDFile), "ReadAllBytes", new[] { typeof(string), typeof(LoadResult).MakeByRefType() }));
    }

    private static bool Local(string name) => !string.IsNullOrEmpty(name) && name.Length <= 255 &&
        name.IndexOfAny(Separators) < 0 && (name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase));

    // Finds swap images whose names the raw scan could not read.
    internal static void Swaps(string chart, VirtualFloorStore floors)
    {
        var batch = current;
        if (batch == null) return;
        string directory = Path.GetDirectoryName(chart);
        for (int i = 0; i < floors.SourceCount && (batch.queued < batch.most || batch.limit != batch.bound); i++)
        {
            var e = floors.Materialize(i);
            if (e.eventType != LevelEventType.MoveDecorations ||
                !e.disabled.TryGetValue("decorationImage", out bool disabled) || disabled) continue;
            var name = e.GetString("decorationImage");
            if (Local(name)) batch.Enqueue(Path.Combine(directory, name));
        }
        batch.Pump();
    }

    private static readonly byte[] ImageKey = System.Text.Encoding.ASCII.GetBytes("\"decorationImage\"");
    private static readonly byte[] BackgroundKey = System.Text.Encoding.ASCII.GetBytes("\"bgImage\"");
    private static readonly byte[] TagKey = System.Text.Encoding.ASCII.GetBytes("\"tag\"");
    private static readonly byte[] TileKey = System.Text.Encoding.ASCII.GetBytes("\"tile\"");
    private static readonly string[] Untagged = { "NO TAG" };
    private static readonly char[] Separators = { '\\', '/', ':', '\0' };

    internal void Enqueue(string path, Use use = Use.Other)
    {
        if (images.ContainsKey(path)) return;
        if (queued >= Ordinary) limit = bound;
        if (queued >= most) return;
        var image = new Image { Path = path, Owner = this, Order = queued++, Use = use };
        images.Add(path, image);
        lock (work)
        {
            probes.Enqueue(image);
            probing++;
            Monitor.PulseAll(work);
        }
    }

    internal void Run()
    {
        // Leave cores to the main thread, the player's render thread and the row decoder.
        for (int limit = Math.Clamp(Environment.ProcessorCount - 3, 1, 16); workers < limit; workers++)
            new Thread(Worker) { IsBackground = true, Name = "Potato images" }.Start();
    }

    // Uploads what is complete and hands out more memory. Never waits.
    internal static void PumpFrame(bool stock = true)
    {
        var batch = current;
        if (batch == null) return;
        if (!batch.Pump() && stock) batch.LoadStock();
    }

    internal static void Stop()
    {
        var batch = current;
        current = null;
        if (batch == null) return;
        batch.Cancel();
        if (Interlocked.Exchange(ref missing, null) is { } problem) Main.Warn($"Some images load without read-ahead decoding: {problem}");
        CacheWriter.Start();
    }

    internal void Cancel()
    {
        lock (work)
        {
            stopped = true;
            Monitor.PulseAll(work);
            // The workers write into the textures released below.
            while (active > 0) Monitor.Wait(work);
        }
        foreach (var image in images.Values) image.Dispose();
        images.Clear();
    }

    private void Worker()
    {
        byte[] buffer = null;
        while (true)
        {
            Image image;
            int block = -1;
            lock (work)
            {
                while (!stopped && probes.Count == 0 && work.Count == 0) Monitor.Wait(work);
                if (stopped) return;
                if (probes.Count > 0) image = probes.Dequeue();
                else
                {
                    image = work.Peek();
                    block = image.Next++;
                    if (image.Next == image.Blocks) work.Dequeue();
                }
                active++;
            }
            bool done = false;
            try
            {
                if (block < 0)
                {
                    done = image.Probe();
                    if (done && !direct) image.Pixels = Marshal.AllocHGlobal(image.Size);
                }
                else
                {
                    int need = image.Cached?.Sizes[block] ?? (int)image.Length;
                    // A few very large files must not make every worker keep as much.
                    if (buffer == null || buffer.Length < need) buffer = new byte[Math.Max(need, Math.Min(longest, 4 << 20))];
                    done = image.Cached != null ? TextureCache.Read(image.Cached, block, ref buffer, image.Pixels, image.Size) : image.Fill(ref buffer);
                }
            }
            // Optional native library or file unavailable, or allocation failed.
            catch (Exception ex)
            {
                done = false;
                if (ex is DllNotFoundException or EntryPointNotFoundException or TypeInitializationException) missing = ex.Message;
            }
            lock (work)
            {
                active--;
                if (block < 0)
                {
                    probing--;
                    if (!done) Fail(image);
                    else if (direct) { image.Step = Step.Sized; sized.Add(image); added = true; }
                    else { image.Step = Step.Decode; work.Enqueue(image); }
                }
                else
                {
                    image.Failed |= !done;
                    if (++image.Finished == image.Blocks) { image.Step = Step.Decoded; finished.Add(image); }
                }
                Monitor.PulseAll(work);
            }
        }
    }

    private void Fail(Image image)
    {
        image.Step = Step.Stock;
        image.Padded = false;
        stock.Add(image);
    }

    private bool Pump(bool waiting = false)
    {
        // The player queues at most one frame ahead. No frame passes while the main thread waits for an image, but asking
        // for the native texture waits until the render thread has taken everything before it.
        bool idle = false;
        if (waiting && reserved > budget / 2 && !NativeCodec.Available) lock (work) idle = active < workers && work.Count == 0 && finished.Count == 0 && sized.Count != 0;
        // Waiting for the render thread only pays when a worker has nothing to decode until its memory is free.
        bool taken = idle && uploaded && uploaded.GetNativeTexturePtr() != IntPtr.Zero;
        int passed = uploading.Count == 0 ? 0 : NativeCodec.Taken;
        while (uploading.Count != 0 && (taken || uploading.Peek().Number <= passed || waiting && !uploaded || Time.frameCount - uploading.Peek().Frame >= 2)) reserved -= uploading.Dequeue().Size;
        var done = Array.Empty<Image>();
        lock (work)
            if (finished.Count != 0)
            {
                done = finished.ToArray();
                finished.Clear();
            }
        bool progress = done.Length != 0;
        foreach (var image in done) Publish(image);
        lock (work)
        {
            if (probing > 0 || sized.Count == 0) return progress;
        }
        // The workers leave the list alone from here: nothing is left to probe.
        if (added) Arrange();
        else if (!Fits(smallest) && wanted?.Step != Step.Sized) return progress;
        int kept = 0;
        smallest = long.MaxValue;
        for (int i = 0; i < sized.Count; i++)
        {
            var image = sized[i];
            verified.TryGetValue(image.Profile, out var format);
            if (Math.Max(image.Wide, image.High) > maxSide ||
                image.Cached == null && (format == 0 || image.Alpha && format == TextureFormat.RGB24))
            {
                lock (work) Fail(image);
                continue;
            }
            if (image.Cached == null)
            {
                image.Source = format;
                image.Format = image.Packed ? Compact : image.Source;
            }
            // In chart order, a later image must not take the room an earlier one waits for.
            if (image != wanted && (ordered && kept != 0 || !Fits(image.Room)))
            {
                if (!ordered || kept == 0) smallest = Math.Min(smallest, image.Room);
                if (ordered && wanted?.Step != Step.Sized)
                {
                    // Nothing behind this one can start.
                    sized.RemoveRange(kept, i - kept);
                    return progress;
                }
                sized[kept++] = image;
                continue;
            }
            Allocate(image);
            progress = true;
        }
        sized.RemoveRange(kept, sized.Count - kept);
        return progress;
    }

    // An image larger than half the budget must not keep all others waiting.
    private long Share(long size) => Math.Min(size, budget / 2);

    private bool Fits(long size) => (reserved == 0 || reserved + Share(size) <= budget) &&
        (reserved + held == 0 || reserved + held + size <= limit);

    // Once for each set of probed files: asks the player about every new kind, then picks the order of the work.
    private void Arrange()
    {
        added = false;
        sized.Sort((a, b) => b.Size.CompareTo(a.Size));
        long total = reserved + held;
        foreach (var image in sized) total += image.Size;
        var kept = new List<TextureCache.Entry>();
        foreach (var image in sized)
        {
            // A later pass must not judge an image by the size of the form it has now.
            if (image.Arranged) continue;
            image.Arranged = true;
            bool fits = packing && image.Known && image.Size >= CacheWriter.Smallest && image.Packable(maxSide);
            image.Padded = fits && image.Pads;
            if (fits) image.Cached = image.PackedEntry;
            image.Packed = fits && image.Cached == null;
            if (image.Cached == null) continue;
            image.Format = image.Cached.Format;
            // The entry of a padded image has the sides of the texture.
            if (!image.Padded) (image.Width, image.Height) = (image.Cached.Width, image.Cached.Height);
            kept.Add(image.Cached);
        }
        TextureCache.Keep(kept);
        foreach (var image in sized)
            if (image.Cached == null) longest = Math.Max(longest, (int)image.Length);
            else foreach (int size in image.Cached.Sizes) longest = Math.Max(longest, size);
        foreach (var image in sized)
            if (image.Cached == null && !verified.ContainsKey(image.Profile)) verified.Add(image.Profile, image.Kind());
        // Largest first keeps the workers evenly busy. With too little room for everything, the next request matters more.
        foreach (var image in sized)
            if (image.Packed && !image.Padded && !image.Whole)
            {
                image.SourceWidth = image.Width;
                image.SourceHeight = image.Height;
                image.Width = BlockCodec.Align4(image.Width);
                image.Height = BlockCodec.Align4(image.Height);
            }
        ordered = total > limit;
        if (ordered) sized.Sort((a, b) => a.Order.CompareTo(b.Order));
    }

    // Zero if the texture has another size than the image.
    private static unsafe IntPtr Create(Image image)
    {
        // Uninitialized and not uploaded: the workers touch the memory first.
        image.Texture = new Texture2D(image.Wide, image.High, image.Format, 1, false, true);
        var raw = image.Texture.GetRawTextureData<byte>();
        return raw.Length == image.Size ? (IntPtr)NativeArrayUnsafeUtility.GetUnsafePtr(raw) : IntPtr.Zero;
    }

    private void Allocate(Image image)
    {
        image.Pixels = Create(image);
        if (image.Pixels == IntPtr.Zero)
        {
            image.Release();
            lock (work) Fail(image);
            return;
        }
        reserved += Share(image.Room);
        lock (work)
        {
            image.Step = Step.Decode;
            work.Enqueue(image);
            Monitor.PulseAll(work);
        }
    }

    private void Publish(Image image)
    {
        if (image.Failed)
        {
            reserved -= Share(image.Room);
            image.Release();
            lock (work) Fail(image);
            return;
        }
        int left = (int)Share(image.Size);
        reserved -= Share(image.Room) - left;
        uploading.Enqueue((Upload(image), Time.frameCount, left));
        uploaded = image.Texture;
        if (image.Cached == null) CacheWriter.Add(image);
        image.Step = Step.Ready;
        held += image.Held = image.Size;
    }

    // What the end of LoadTexture does. Gives the number of the upload.
    private static int Upload(Image image)
    {
        image.Pixels = IntPtr.Zero;
        image.Texture.name = Path.GetFileName(image.Path);
        image.Texture.Apply(false, true);
        image.Texture.wrapMode = TextureWrapMode.Repeat;
        return NativeCodec.Mark();
    }

    // RGBA holds the same bytes as the player's ARGB in another order. Drivers take it without converting.
    private static unsafe bool Same(Texture2D stock, Image image)
    {
        var raw = stock.GetRawTextureData<byte>();
        if (stock.width != image.Width || stock.height != image.Height || raw.Length != image.Size) return false;
        var expected = NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(raw);
        if (stock.format == image.Format)
            return new ReadOnlySpan<byte>(expected, raw.Length).SequenceEqual(new ReadOnlySpan<byte>((void*)image.Pixels, image.Size));
        if (stock.format != TextureFormat.ARGB32 || image.Format != TextureFormat.RGBA32) return false;
        uint* a = (uint*)expected, b = (uint*)image.Pixels;
        for (int i = 0, count = raw.Length / 4; i < count; i++)
            if (Swap(a[i]) != b[i]) return false;
        return true;
    }

    internal static uint Swap(uint argb) => argb >> 8 | argb << 24;

    private static bool preloading;

    private bool LoadStock()
    {
        Image image;
        lock (work)
        {
            if (stock.Count == 0 || reserved + held >= limit) return false;
            // The game asks for the first one soonest.
            int next = 0;
            for (int i = 1; i < stock.Count; i++)
                if (stock[i].Order < stock[next].Order) next = i;
            image = stock[next];
            stock.RemoveAt(next);
        }
        if (image.Dropped) return true;
        if (packing) Own(image);
        else
        {
            preloading = true;
            try { image.Texture = TextureManager.LoadTexture(image.Path, out _); }
            finally { preloading = false; }
        }
        if (image.Texture)
        {
            image.Step = Step.Ready;
            image.Failed = false;
            held += image.Held = (long)Image.PixelSize(image.Texture.format) * image.Texture.width * image.Texture.height;
        }
        return true;
    }

    // LoadTexture for a file that only the player can decode, packed. Another mod that replaces LoadTexture to compress
    // leaves every image as it is whose sides are no multiple of 4. False leaves the file to the game.
    private static bool Own(Image image)
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(image.Path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
        if (!texture.LoadImage(bytes))
        {
            UnityEngine.Object.Destroy(texture);
            return false;
        }
        TryPackStock(texture, image);
        CacheWriter.Add(texture, image.Path, bytes.Length, image);
        image.Texture = texture;
        Upload(image);
        return true;
    }

    private static bool sprite, exact;
    // What a sprite request just read about its file. Its call of LoadTexture follows at once and need not ask the disk again.
    private static (string Path, FileInfo File) asked;

    internal static FileInfo Ask(string path, bool sprite)
    {
        var file = new FileInfo(path);
        if (sprite) asked = (path, file);
        return file;
    }

    // LoadTexture without a change of the sides, for the copy that replaces a padded texture.
    internal static Texture2D LoadExact(string path)
    {
        exact = true;
        try { return TextureManager.LoadTexture(path, out _); }
        finally { exact = false; }
    }

    // LoadTexture for an image that a sprite shows. Only a sprite can leave out the extra texels of a padded texture.
    internal static Texture2D LoadSprite(string path, out LoadResult status, int maxSide)
    {
        sprite = true;
        try { return TextureManager.LoadTexture(path, out status, maxSide); }
        finally { sprite = false; asked = default; }
    }

    // Null leaves the request to the game. The caller owns the result.
    internal Image Take(string path)
    {
        if (!images.TryGetValue(path, out var image)) return null;
        wanted = image;
        while (image.Step is not (Step.Ready or Step.Stock))
        {
            if (direct && (Pump(true) || LoadStock())) continue;
            lock (work)
            {
                if (image.Step == Step.Stock || !direct && image.Step == Step.Decoded) break;
                if (direct && (finished.Count != 0 || stock.Count != 0 && reserved + held < limit)) continue;
                Monitor.Wait(work, 20);
            }
        }
        wanted = null;
        images.Remove(path);
        image.Dropped = true;
        held -= image.Held;
        // Asked for before its turn, or a worker failed on it.
        if (packing && image.Step == Step.Stock && Own(image)) (image.Step, image.Failed) = (Step.Ready, false);
        // A row of finished images must not leave the workers idle.
        if (direct) Pump();
        if (image.Step != Step.Stock && !image.Failed) return image;
        image.Dispose();
        return null;
    }

    // Prefix of TextureManager.LoadTexture.
    internal static bool Load(string filePath, ref LoadResult status, int maxSideSize, ref Texture2D __result)
    {
        var batch = current;
        if (preloading || batch == null || !LevelLifecycle.MainThread || batch.generation != LevelLifecycle.LoadNumber ||
            maxSideSize != -1 || string.IsNullOrEmpty(filePath) || GCS.internalLevelName != null || ADOBase.isBundleLevel) return true;
        var image = batch.Take(filePath);
        if (image == null) return true;
        var (path, file) = asked;
        if (!sprite || path != filePath) file = new FileInfo(filePath);
        if (!image.Texture || !file.Exists || file.Length != image.Length || file.LastWriteTimeUtc.Ticks != image.Time || image.Padded && !sprite)
        {
            image.Dispose();
            return true;
        }
        if (image.Padded) PaddedImages.Add(image.Texture, image.Width, image.Height, filePath);
        status = LoadResult.Successful;
        __result = image.Texture;
        return false;
    }

    internal static IEnumerable<CodeInstruction> LoadImage(IEnumerable<CodeInstruction> instructions)
    {
        var load = AccessTools.DeclaredMethod(typeof(ImageConversion), "LoadImage", new[] { typeof(Texture2D), typeof(byte[]) });
        foreach (var op in instructions)
        {
            if (op.Calls(load) && op.labels.Count == 0 && op.blocks.Count == 0)
            {
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Ldarg_2);
                yield return CodeInstruction.Call(typeof(TexturePrefetch), nameof(Decoded));
            }
            else yield return op;
        }
    }

    // Keep what only the player can decode. The next load finds it in the disk cache.
    private static bool Decoded(Texture2D texture, byte[] bytes, string path, int maxSide)
    {
        bool loaded = texture.LoadImage(bytes);
        if (!loaded)
        {
            UnityEngine.Object.Destroy(texture);
            return false;
        }
        if (maxSide != -1 || string.IsNullOrEmpty(path)) return true;
        if (!(exact && (texture.width | texture.height) % 4 != 0) && Compress())
            TryPackStock(texture);
        if (current != null) CacheWriter.Add(texture, path, bytes.Length);
        return true;
    }

    // Blocks of the decoded pixels in src, which has room for the extra texels. Without them the image is resized.
    internal static void Pack(IntPtr src, int width, int height, int step, IntPtr dst, int wide, int high, bool pads, bool repeats, bool parallel, bool bc7 = false)
    {
        IntPtr aligned = IntPtr.Zero;
        try
        {
            if (pads) PaddedImages.Spread(src, width, height, wide, high, step, repeats);
            else if (wide != width || high != height)
            {
                aligned = Marshal.AllocHGlobal((IntPtr)((long)wide * high * step));
                BlockCodec.Resize(src, width, height, step, aligned, wide, high, parallel);
                src = aligned;
            }
            int rows = high / 4;
            const int strip = 16;
            if (parallel && rows >= 32)
                System.Threading.Tasks.Parallel.For(0, (rows + strip - 1) / strip, c =>
                    NativeCodec.Encode(src, wide, step, dst, c * strip, Math.Min(rows, (c + 1) * strip), bc7));
            else NativeCodec.Encode(src, wide, step, dst, 0, rows, bc7);
        }
        finally { if (aligned != IntPtr.Zero) Marshal.FreeHGlobal(aligned); }
    }

    // image: the request for it, if its sprite can leave out extra texels.
    internal static unsafe bool TryPackStock(Texture2D texture, Image image = null)
    {
        if (!texture || !texture.isReadable || texture.mipmapCount != 1) return false;
        int w = texture.width, h = texture.height, most = SystemInfo.maxTextureSize;
        var format = texture.format;
        bool pads = image is { Known: true, Pads: true } && image.Width == w && image.Height == h && image.Packable(most);
        if (!pads && !BlockCodec.CanPack(w, h, most) ||
            format is not (TextureFormat.ARGB32 or TextureFormat.RGBA32 or TextureFormat.RGB24))
            return false;
        int step = Image.PixelSize(format);
        long rawBytes = (long)w * h * step;
        if (rawBytes < CacheWriter.Smallest) return false;
        var raw = texture.GetRawTextureData<byte>();
        if (raw.Length != rawBytes) return false;
        bool repeats = pads && image.Repeats;
        int dstW = pads ? PaddedImages.Side(w, repeats) : (w | h) % 4 == 0 ? w : BlockCodec.Align4(w);
        int dstH = pads ? PaddedImages.Side(h, repeats) : (w | h) % 4 == 0 ? h : BlockCodec.Align4(h);
        int blockSize = dstW * dstH;
        IntPtr src = IntPtr.Zero, dst = IntPtr.Zero;
        try
        {
            src = Marshal.AllocHGlobal((IntPtr)((long)Math.Max(w, dstW) * Math.Max(h, dstH) * step));
            dst = Marshal.AllocHGlobal(blockSize);
            Buffer.MemoryCopy(NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(raw), (void*)src, rawBytes, rawBytes);
            if (format == TextureFormat.ARGB32)
            {
                uint* p = (uint*)src;
                for (int i = 0, count = w * h; i < count; i++) p[i] = Swap(p[i]);
            }
            Pack(src, w, h, step, dst, dstW, dstH, pads, repeats, true, Compact == TextureFormat.BC7);
            if (!texture.Reinitialize(dstW, dstH, Compact, false)) return false;
            var packed = texture.GetRawTextureData<byte>();
            if (packed.Length != blockSize) return false;
            Buffer.MemoryCopy((void*)dst, NativeArrayUnsafeUtility.GetUnsafePtr(packed), blockSize, blockSize);
            if (image != null) image.Padded = pads;
            return true;
        }
        finally
        {
            if (dst != IntPtr.Zero) Marshal.FreeHGlobal(dst);
            if (src != IntPtr.Zero) Marshal.FreeHGlobal(src);
        }
    }

    internal sealed class Image : IDisposable
    {
        internal string Path;
        internal TexturePrefetch Owner;
        // The load that queued it for the disk cache.
        internal int Load;
        internal Texture2D Texture;
        internal TextureCache.Entry Cached, PackedEntry;
        // The header was read, so the file can be decoded here. Packed: decode, then compress. Padded: the texture is larger
        // than the image, see PaddedImages.
        internal bool Known, Packed, Padded;
        // Its form is chosen.
        internal bool Arranged;
        internal Use Use;
        internal bool Whole => (Width | Height) % 4 == 0;
        internal bool Paddable => Use != Use.None && (Use & Use.Other) == 0;
        // Direct3D 11 takes whole blocks only. Extra texels keep every other one in its place. Images that repeat or fill the
        // background would show them, so these are resized to the nearest multiple of 4. Small ones stay as they are.
        internal bool Pads => !Whole && Paddable && Math.Min(Width, Height) >= 16;
        internal bool Packable(int maxSide) => Pads ? PaddedImages.Side(Width, Repeats) <= maxSide && PaddedImages.Side(Height, Repeats) <= maxSide :
            BlockCodec.CanPack(Width, Height, maxSide);
        // The game clamps the texture of a decoration's own image. One that only MoveDecorations shows stays repeating.
        internal bool Repeats => Use == Use.Swap;
        // The format to decode to before encoding.
        internal TextureFormat Source = TextureFormat.RGBA32;
        internal Step Step;
        internal bool Failed, Dropped;
        internal long Length, Time, Held;
        internal int Width, Height, SourceWidth, SourceHeight, Profile, Next, Finished, Order;
        internal TextureFormat Format = TextureFormat.RGBA32;
        internal IntPtr Pixels;
        private byte[] Bytes;
        private int Count;
        // Where the metadata ends.
        private int Head;
        // JPEG 4, progressive 1, other metadata 2, chroma << 10: halved both ways 0, whole 1, half the width 2, half the
        // height 3, none 4. PNG sRGB 1, sRGB gamma 2, no alpha 8, color profile 16, other gamma 32, 16-bit channels 64,
        // interlaced 128, palette 256, significant bits 512, gray 1024, bits per channel << 11: eight 0, four 1, two 2, one 3.
        private bool Photo => (Profile & 4) != 0;
        private int Channels => (Profile & 8) != 0 ? 3 : 4;
        private bool Indexed => (Profile & 256) != 0;
        internal bool Alpha => (Profile & 12) == 0;
        internal bool Deep => (Profile & 64) != 0;
        private bool Interlace => (Profile & 128) != 0;
        private int Depth => Deep ? 16 : 8 >> (Profile >> 11 & 3);
        private int Color => Indexed ? 3 : (Channels == 3 ? 2 : 6) - ((Profile & 1024) != 0 ? 2 : 0);
        // Only the native library reads these.
        private bool Rare => !Photo && !Deep && (Profile & (128 | 1024 | 3 << 11)) != 0;
        internal int DecodeWidth => SourceWidth != 0 ? SourceWidth : Width;
        internal int DecodeHeight => SourceHeight != 0 ? SourceHeight : Height;
        internal bool Resized => SourceWidth != 0 && (SourceWidth != Width || SourceHeight != Height);
        internal int Blocks => Cached?.Sizes.Length ?? 1;
        // The sides of the texture.
        internal int Wide => Padded ? PaddedImages.Side(Width, Repeats) : Width;
        internal int High => Padded ? PaddedImages.Side(Height, Repeats) : Height;
        internal int Size => Wide * High * PixelSize(Format);
        // From the file to blocks a few rows at a time.
        private bool Straight => NativeCodec.Available && !Deep && !(Alpha && Source == TextureFormat.RGB24);
        // Packing holds the decoded pixels as well (plus the aligned buffer when resizing).
        internal long Room => Packed && !Straight ? (long)Size + (long)Wide * High * PixelSize(Source) +
            (Resized ? (long)SourceWidth * SourceHeight * PixelSize(Source) : 0) : Size;
        // How the native library makes the sides multiples of 4.
        private int Sides => (Resized ? 2 : Padded && Repeats ? 1 : 0) + (Format == TextureFormat.BC7 ? 8 : 0);
        // How the disk cache names this form of the image.
        internal string Form => !Packed ? "" : TextureCache.Form(Compressed(Format) ? Format : Compact, Padded, Repeats);
        internal static bool Compressed(TextureFormat format) => format is TextureFormat.DXT5 or TextureFormat.BC7;
        internal static int PixelSize(TextureFormat format) => format switch { TextureFormat.DXT5 or TextureFormat.BC7 => 1, TextureFormat.RGB24 => 3, _ => 4 };

        internal bool Probe()
        {
            var file = new FileInfo(Path);
            if (!file.Exists) return false;
            Length = file.Length;
            Time = file.LastWriteTimeUtc.Ticks;
            Known = Read();
            if (Owner is { packing: true } && Known && Packable(Owner.maxSide))
            {
                (Packed, Padded) = (true, Pads);
                PackedEntry = TextureCache.Find(Path, Length, Time, Form, false);
                if (PackedEntry != null && (PackedEntry.Width != (Padded ? Wide : BlockCodec.Align4(Width)) ||
                    PackedEntry.Height != (Padded ? High : BlockCodec.Align4(Height)))) PackedEntry = null;
                Packed = Padded = false;
            }
            // The packed form always wins, see Arrange.
            if (PackedEntry == null) Cached = TextureCache.Find(Path, Length, Time, "", false);
            if (Owner is { packing: true } && !Known)
            {
                PackedEntry = TextureCache.Find(Path, Length, Time, TextureCache.Form(Compact, false, false), false);
                if (PackedEntry != null) Cached = PackedEntry;
                else if (Cached != null && BlockCodec.CanPack(Cached.Width, Cached.Height, Owner.maxSide) &&
                    (long)Cached.Width * Cached.Height * PixelSize(Cached.Format) >= CacheWriter.Smallest)
                {
                    Cached = null;
                    return false;
                }
            }
            if (Cached == null) return Known;
            (Width, Height, Format) = (Cached.Width, Cached.Height, Cached.Format);
            return true;
        }

        private bool Read()
        {
            if (Length is < 45 or > 256 << 20) return false;
            using var input = TextureCache.Reader(Path, FileShare.Read, 4096);
            var header = new byte[33];
            return input.Read(header, 0, header.Length) == header.Length && Header(header, input);
        }

        private static int Big(byte[] b, int i) => b[i] << 24 | b[i+1] << 16 | b[i+2] << 8 | b[i+3];

        private bool Header(byte[] b, Stream input)
        {
            if (Big(b, 0) == unchecked((int)0xffd8ffe0) && Big(b, 6) == 0x4a464946 ||
                Big(b, 0) == unchecked((int)0xffd8ffe1) && Big(b, 6) == 0x45786966)
            {
                Profile = 4;
                Format = TextureFormat.RGB24;
                return JpegHeader(input);
            }
            Width = Big(b, 16);
            Height = Big(b, 20);
            if (Big(b, 0) != unchecked((int)0x89504e47) || Big(b, 4) != 0x0d0a1a0a ||
                Big(b, 8) != 13 || Big(b, 12) != 0x49484452 || Width is <= 0 or > 16384 ||
                Height is <= 0 or > 16384 || b[26] != 0 || b[27] != 0 || b[28] > 1) return false;
            int depth = b[24], color = b[25];
            if (!(depth == 8 && color is 0 or 2 or 3 or 4 or 6 || depth == 16 && color == 6 || depth is 1 or 2 or 4 && color is 0 or 3)) return false;
            Profile = b[28] << 7 | (depth switch { 16 => 64, 4 => 1 << 11, 2 => 2 << 11, 1 => 3 << 11, _ => 0 });
            if (color is 0 or 4) Profile |= 1024;
            if (color is 0 or 2) Profile |= 8;
            if (color == 3) Profile |= 256 | 8; // Until a chunk with the alpha of the palette follows.
            if (Rare && !NativeCodec.Available) return false;
            // The chunks that select a profile come before the pixels.
            var chunk = new byte[12];
            for (long at = 33; ; at += 12L + Big(chunk, 0))
            {
                input.Position = at;
                if (input.Read(chunk, 0, 12) != 12 || Big(chunk, 0) < 0) return false;
                // The check of 16-bit channels covers plain files only.
                if (Big(chunk, 4) == 0x49444154)
                {
                    Head = (int)Math.Min(at, int.MaxValue);
                    return !Deep || (Profile & 63) == 0;
                }
                if (!Ancillary(Big(chunk, 4), Big(chunk, 0), Big(chunk, 8))) return false;
            }
        }

        private bool Ancillary(int type, int length, int value)
        {
            switch (type)
            {
                case 0x73524742: Profile |= 1; return true; // sRGB
                case 0x67414d41: // gAMA
                    Profile |= length == 4 && value == 45455 ? 2 : 32;
                    return length == 4;
                case 0x69434350: case 0x6348524d: case 0x624b4744: Profile |= 16; return true; // iCCP, cHRM, bKGD
                // pHYs, tEXt, iTXt, zTXt, tIME, eXIf and Apple's iDOT never change the pixels.
                case 0x70485973: case 0x74455874: case 0x69545874: case 0x7a545874: case 0x74494d45: case 0x65584966: case 0x69444f54:
                case 0x6f464673: case 0x63614258: return true; // oFFs, caBX
                case 0x73424954: Profile |= 512; return true; // sBIT
                case 0x504c5445: return Indexed && length is > 0 and <= 768 && length % 3 == 0; // PLTE
                case 0x74524e53: Profile &= ~8; return Indexed && length is > 0 and <= 256; // tRNS
                default: return false;
            }
        }

        private bool JpegHeader(Stream input)
        {
            input.Position = 2;
            while (input.Position < 1 << 20 && input.ReadByte() == 255)
            {
                int marker = input.ReadByte(), length = input.ReadByte() * 256 + input.ReadByte();
                if (length < 2) return false;
                if (Head == 0 && marker is not (0xfe or >= 0xe0 and < 0xf0)) Head = (int)input.Position - 4;
                if (marker is 0xc0 or 0xc2 && length is 11 or 17 && input.ReadByte() == 8)
                {
                    if (marker == 0xc2) Profile |= 1;
                    Height = input.ReadByte() * 256 + input.ReadByte();
                    Width = input.ReadByte() * 256 + input.ReadByte();
                    if (Width is <= 0 or > 16384 || Height is <= 0 or > 16384 || input.ReadByte() * 3 + 8 != length) return false;
                    input.ReadByte();
                    int chroma = Array.IndexOf(samplings, length == 11 ? 0 : input.ReadByte());
                    Profile |= chroma << 10;
                    return chroma >= 0;
                }
                if (marker is 0xdd or 0xfe or > 0xe0 and < 0xef) Profile |= 2;
                else if (marker is not (0xe0 or 0xdb or 0xc4)) return false;
                long next = input.Position + length - 2;
                // Adobe's marker names the color space. 1 is YCbCr.
                if (marker == 0xee && ((input.Position += 11) >= next || input.ReadByte() != 1)) return false;
                input.Position = next;
            }
            return false;
        }

        [DllImport("libturbojpeg.so.0")] private static extern IntPtr tjInitDecompress();
        [DllImport("libturbojpeg.so.0")] private static extern int tjDestroy(IntPtr handle);
        [DllImport("libturbojpeg.so.0")] private static extern unsafe int tjDecompressHeader3(IntPtr handle,
            byte* data, UIntPtr size, out int width, out int height, out int subsampling, out int color);
        [DllImport("libturbojpeg.so.0")] private static extern unsafe int tjDecompress2(IntPtr handle,
            byte* data, UIntPtr size, IntPtr pixels, int width, int stride, int height, int format, int flags);

        private static bool turbo = true;

        // Of the first component, in the order of the profile.
        private static readonly int[] samplings = { 0x22, 0x11, 0x21, 0x12, 0 };

        private unsafe bool Jpeg(byte* data, Image packed)
        {
            if (packed != null) return NativeCodec.Jpeg(data, Count, Width, Height, packed.Sides, packed.Pixels, packed.Wide, packed.High);
            if (Libraries && turbo && Profile >> 10 == 0)
                try { return Turbo(data); }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { turbo = false; }
            return NativeCodec.Jpeg(data, Count, Width, Height, 3, Pixels, 0, 0) || JpegDecoder.Decode(data, Count, Pixels, Width, Height);
        }

        private unsafe bool Turbo(byte* data)
        {
            var handle = tjInitDecompress();
            if (handle == IntPtr.Zero) return false;
            try
            {
                var size = (UIntPtr)Count;
                if (tjDecompressHeader3(handle, data, size, out int w, out int h, out int sub, out int color) != 0 ||
                    w != Width || h != Height || sub != 2 || color != 1) return false;
                return tjDecompress2(handle, data, size, Pixels, Width, Width * 3, Height, 0, 2) == 0;
            }
            finally { tjDestroy(handle); }
        }

        // The file may have changed since Probe read its header. Only these bytes count, and Inflate walks the same chunks.
        private bool Standard()
        {
            if (Count < 45 || Big(Bytes, 0) != unchecked((int)0x89504e47) || Big(Bytes, 4) != 0x0d0a1a0a ||
                Big(Bytes, 8) != 13 || Big(Bytes, 12) != 0x49484452 || Big(Bytes, 16) != Width || Big(Bytes, 20) != Height ||
                Bytes[24] != Depth || Bytes[25] != Color || Bytes[26] != 0 || Bytes[27] != 0 ||
                Bytes[28] != (Profile >> 7 & 1)) return false;
            int profile = Profile;
            if (Indexed) Profile |= 8;
            for (int p = 33; p <= Count - 12;)
            {
                int n = Big(Bytes, p), type = Big(Bytes, p + 4);
                if (n < 0 || n > Count - p - 12) return false;
                if (type == 0x49454e44)
                {
                    // Some editors leave old bytes behind the end.
                    Count = p + 12;
                    return n == 0 && Profile == profile;
                }
                if (type != 0x49444154 && !Ancillary(type, n, Big(Bytes, p + 8))) return false;
                p += 12 + n;
            }
            return false;
        }

        // libpng 1.6 simplified ABI, LP64. Negative stride writes bottom row first.
        [StructLayout(LayoutKind.Sequential, Size = 104)]
        private struct Png { internal IntPtr State; internal int Version, Width, Height, Format, Flags, Entries, Error; }
        [DllImport("libpng16.so.16")] private static extern unsafe int png_image_begin_read_from_memory(ref Png png, byte* data, UIntPtr length);
        [DllImport("libpng16.so.16")] private static extern int png_image_finish_read(ref Png png, IntPtr bg, IntPtr pixels, int stride, IntPtr palette);
        [DllImport("libpng16.so.16")] private static extern void png_image_free(ref Png png);

        internal bool Fill(ref byte[] buffer)
        {
            if (!Packed) return Decode(ref buffer);
            int sw = DecodeWidth, sh = DecodeHeight, step = PixelSize(Source);
            var plain = new Image { Path = Path, Length = Length, Width = sw, Height = sh, Profile = Profile, Format = Source };
            if (Straight && plain.Decode(ref buffer, this)) return true;
            // Extra texels are added in place.
            plain.Pixels = Marshal.AllocHGlobal((IntPtr)((long)Math.Max(sw, Wide) * Math.Max(sh, High) * step));
            try
            {
                if (!plain.Decode(ref buffer)) return false;
                Pack(plain.Pixels, sw, sh, step, Pixels, Wide, High, Padded, Repeats, false, Format == TextureFormat.BC7);
                return true;
            }
            finally { Marshal.FreeHGlobal(plain.Pixels); }
        }

        // packed: the image that gets blocks of this one instead of pixels here. Only the native decoder does that.
        internal unsafe bool Decode(ref byte[] buffer, Image packed = null)
        {
            // Rows are written with 3 or 4 bytes per pixel. Any other format has too little room for them.
            if (Format is not (TextureFormat.RGB24 or TextureFormat.RGBA32)) return false;
            using (var file = TextureCache.Reader(Path, FileShare.Read, 4096))
            {
                if (file.Length != Length) return false;
                Count = (int)Length;
                if (buffer == null || buffer.Length < Count) buffer = new byte[Math.Max(Count, 4 << 20)];
                for (int at = 0; at < Count;)
                {
                    int n = file.Read(buffer, at, Count - at);
                    if (n == 0) return false;
                    at += n;
                }
            }
            Bytes = buffer;
            try { return Decode(packed); }
            finally { Bytes = null; }
        }

        private unsafe bool Decode(Image packed)
        {
            if (Photo)
                fixed (byte* data = Bytes) return Jpeg(data, packed);
            if (!Standard()) return false;
            if (!Deep)
                fixed (byte* data = Bytes)
                {
                    var (target, step, wide, high) = packed == null ? (Pixels, PixelSize(Format), 0, 0) : (packed.Pixels, packed.Sides, packed.Wide, packed.High);
                    if (NativeCodec.Png(data, Count, Width, Height, Color | Depth << 8 | data[28] << 16, step, target, wide, high)) return true;
                }
            if (packed != null || Rare) return false;
            // libpng converts colors for these. The player does not.
            if (Libraries && (Profile & (48 | 64)) == 0)
                try { return Png16(); }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { Libraries = false; }
            return Inflate();
        }

        private unsafe bool Png16()
        {
            var png = new Png { Version = 1 };
            fixed (byte* data = Bytes)
            {
                try
                {
                    if (png_image_begin_read_from_memory(ref png, data, (UIntPtr)Count) == 0 ||
                        png.Width != Width || png.Height != Height || (png.Format & ~8) != (Channels == 3 ? 2 : 3)) return false;
                    // libpng PNG_FORMAT_RGB = 2; PNG_FORMAT_RGBA = 3.
                    png.Format = Format == TextureFormat.RGB24 ? 2 : 3;
                    return png_image_finish_read(ref png, IntPtr.Zero, Pixels, -(Size / Height), IntPtr.Zero) != 0 && png.Error == 0;
                }
                finally { png_image_free(ref png); }
            }
        }

        // How the player makes 8 bits of 16, plain and interlaced: -1 not asked yet, 0 not like either way here, 1 drops the
        // low byte, 2 rounds.
        private static readonly int[] narrowing = { -1, -1 };

        // The format that the player gives an image like this, or 0 if it makes other pixels of it than the decoders here:
        // both read a small file behind the same metadata, which also decides about channels and gamma. Main thread.
        internal unsafe TextureFormat Kind()
        {
            if (Deep && narrowing[Profile >> 7 & 1] is >= 0 and var known) return known == 0 ? 0 : TextureFormat.RGBA32;
            int from = Photo ? 2 : 33;
            if (Head < from || Head > 4 << 20) return 0;
            var head = new byte[Head - from];
            try
            {
                using var input = File.OpenRead(Path);
                input.Position = from;
                for (int at = 0, n; at < head.Length; at += n)
                    if ((n = input.Read(head, at, head.Length - at)) == 0) return 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
            var bytes = Photo ? Miniature.Jpeg(head, samplings[Profile >> 10]) : Miniature.Png(Depth, Color, Interlace, head);
            var small = new Image { Bytes = bytes, Count = bytes.Length, Width = Miniature.Width, Height = Miniature.Height, Profile = Profile };
            var stock = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            small.Pixels = Marshal.AllocHGlobal(Miniature.Width * Miniature.Height * 4);
            try
            {
                if (!stock.LoadImage(bytes) || !stock.isReadable || stock.mipmapCount != 1) return 0;
                if (stock.format == TextureFormat.RGB24) small.Format = TextureFormat.RGB24;
                if (!Deep) return small.Decode(null) && Same(stock, small) ? small.Format : 0;
                ref int way = ref narrowing[Profile >> 7 & 1];
                for (way = 2; way > 0; way--)
                    if (small.Decode(null) && Same(stock, small)) return small.Format;
                return 0;
            }
            finally
            {
                Marshal.FreeHGlobal(small.Pixels);
                UnityEngine.Object.Destroy(stock);
            }
        }

        private static readonly uint[] crcs = Crcs();

        // Row k holds the sum of a byte that k zero bytes follow.
        private static uint[] Crcs()
        {
            var table = new uint[8 * 256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xedb88320 ^ (c >> 1) : c >> 1;
                table[i] = c;
            }
            for (int i = 256; i < table.Length; i++) table[i] = table[(byte)table[i - 256]] ^ table[i - 256] >> 8;
            return table;
        }

        private unsafe bool Checksum(int chunk, int length)
        {
            if (Zlib.Available)
                try
                {
                    fixed (byte* data = Bytes) return Zlib.Crc(data + chunk + 4, length + 4) == (uint)Big(Bytes, chunk + 8 + length);
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { Zlib.Available = false; }
            uint c = uint.MaxValue;
            fixed (byte* data = Bytes)
            fixed (uint* table = crcs)
            {
                byte* p = data + chunk + 4, end = p + length + 4;
                for (; end - p >= 8; p += 8)
                {
                    uint a = *(uint*)p ^ c, b = *(uint*)(p + 4);
                    c = table[7 * 256 + (byte)a] ^ table[6 * 256 + (byte)(a >> 8)] ^ table[5 * 256 + (byte)(a >> 16)] ^ table[4 * 256 + (a >> 24)] ^
                        table[3 * 256 + (byte)b] ^ table[2 * 256 + (byte)(b >> 8)] ^ table[256 + (byte)(b >> 16)] ^ table[b >> 24];
                }
                for (; p < end; p++) c = table[(byte)(c ^ *p)] ^ c >> 8;
            }
            return ~c == (uint)Big(Bytes, chunk + 8 + length);
        }

        // False leaves a damaged or unusual file to the stock decoder. Standard has checked the chunk lengths.
        private unsafe bool Inflate()
        {
            int size = 0;
            bool ended = false;
            for (int p = 8, n; p < Count; p += 12 + n)
            {
                n = Big(Bytes, p);
                bool data = Big(Bytes, p + 4) == 0x49444154;
                if (!Checksum(p, n) || data && ended) return false;
                if (data) size += n;
                else ended = size != 0;
            }
            if (Zlib.Available && size >= 7)
                try
                {
                    fixed (byte* data = Bytes)
                    {
                        using var stream = new Zlib(data, Count);
                        if (Rows(stream.Read, false, out _) && stream.Finished()) return true;
                    }
                    // The managed path below has the last word on a stream that libz refuses.
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { Zlib.Available = false; }
            var packed = new MemoryStream(size);
            for (int p = 8, n; p < Count; p += 12 + n)
            {
                n = Big(Bytes, p);
                if (Big(Bytes, p + 4) == 0x49444154) packed.Write(Bytes, p + 8, n);
            }
            var zlib = packed.GetBuffer();
            if (size < 7 || (zlib[0] & 15) != 8 || zlib[0] >> 4 > 7 || (zlib[0] << 8 | zlib[1]) % 31 != 0 || (zlib[1] & 32) != 0) return false;
            using var input = new DeflateStream(new MemoryStream(zlib, 2, size - 6), CompressionMode.Decompress);
            return Rows(input.Read, true, out uint sum) && input.Read(new byte[1], 0, 1) == 0 && sum == (uint)Big(zlib, size - 4);
        }

        // Reads and stores every row. The sum is Adler-32 of the rows, or 1 without checking.
        private unsafe bool Rows(Func<byte[], int, int, int> read, bool check, out uint sum)
        {
            int bpp = Indexed ? 1 : Channels * (Deep ? 2 : 1), wide = Size / Height;
            var palette = Indexed ? Palette() : null;
            byte[] row = new byte[Width * bpp + 1], above = new byte[Width * bpp + 1];
            uint a = 1, b = 0;
            sum = 1;
            foreach (var (left, top, across, down) in Interlace ? Interlaced : Once)
            {
                int count = (Width - left + across - 1) / across, stride = count * bpp;
                if (count == 0) continue;
                Array.Clear(above, 0, above.Length);
                for (int y = top; y < Height; y += down)
                {
                    for (int pos = 0; pos <= stride;)
                    {
                        int n = read(row, pos, stride + 1 - pos);
                        if (n <= 0) return false;
                        pos += n;
                    }
                    fixed (byte* line = row, before = above)
                    {
                        for (int i = 0; check && i <= stride;)
                        {
                            // The most bytes whose sums fit 32 bits.
                            int end = Math.Min(i + 5552, stride + 1);
                            for (; i <= end - 8; i += 8)
                            {
                                // The even and the odd bytes, each in 16 bits. A product adds its four lanes up in the top one.
                                ulong v = *(ulong*)(line + i), even = v & 0x00ff00ff00ff00ff, odd = v >> 8 & 0x00ff00ff00ff00ff;
                                b += 8 * a + (uint)(even * 0x0008000600040002 >> 48) + (uint)(odd * 0x0007000500030001 >> 48);
                                a += (uint)((even + odd) * 0x0001000100010001 >> 48);
                            }
                            for (; i < end; i++) b += a += line[i];
                            a %= 65521;
                            b %= 65521;
                        }
                        if (!Unfilter(line[0], line + 1, before + 1, stride, bpp)) return false;
                        byte* to = (byte*)Pixels + (long)(Height - 1 - y) * wide;
                        if (Deep) Narrow(line + 1, to + left * 4, count * 4, across * 4);
                        else if (!Indexed) Store(line + 1, to);
                        else if (!Look(palette, line + 1, to)) return false;
                    }
                    (row, above) = (above, row);
                }
            }
            sum = b << 16 | a;
            return true;
        }

        internal static readonly (int Left, int Top, int Across, int Down)[] Once = { (0, 0, 1, 1) },
            Interlaced = { (0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2) };

        private unsafe void Narrow(byte* from, byte* to, int count, int step)
        {
            bool round = narrowing[Profile >> 7 & 1] == 2;
            for (int i = 0; i < count; i += 4, to += step)
                for (int c = 0; c < 4; c++, from += 2)
                    to[c] = round ? (byte)(((from[0] << 8 | from[1]) * 255 + 32895) >> 16) : from[0];
        }

        private static unsafe bool Unfilter(int filter, byte* x, byte* up, int stride, int bpp)
        {
            // Whole pixels of 3 or 4 bytes first. With 3, the fourth byte is always zero here, so the next pixel keeps its own.
            uint mask = bpp == 3 ? 0xffffff : uint.MaxValue, left4 = 0, corner4 = 0;
            int i = 0, last = bpp is 3 or 4 ? stride - 4 : -1;
            switch (filter)
            {
                case 0: return true;
                case 1:
                    for (; i <= last; i += bpp) left4 = (*(uint*)(x + i) = Add(*(uint*)(x + i), left4)) & mask;
                    for (i = Math.Max(i, bpp); i < stride; i++) x[i] += x[i - bpp];
                    return true;
                case 2:
                    for (; i <= stride - 8; i += 8)
                    {
                        ulong a = *(ulong*)(x + i), b = *(ulong*)(up + i);
                        *(ulong*)(x + i) = (a & 0x7f7f7f7f7f7f7f7f) + (b & 0x7f7f7f7f7f7f7f7f) ^ (a ^ b) & 0x8080808080808080;
                    }
                    for (; i < stride; i++) x[i] += up[i];
                    return true;
                case 3:
                    for (; i <= last; i += bpp)
                    {
                        uint top = *(uint*)(up + i) & mask;
                        left4 = (*(uint*)(x + i) = Add(*(uint*)(x + i), (left4 & top) + ((left4 ^ top) >> 1 & 0x7f7f7f7f))) & mask;
                    }
                    for (; i < bpp; i++) x[i] += (byte)(up[i] >> 1);
                    for (; i < stride; i++) x[i] += (byte)((x[i - bpp] + up[i]) >> 1);
                    return true;
                case 4:
                    for (; i <= last; i += bpp)
                    {
                        // Flat areas need no search: the side that did not change points at the other one.
                        uint top = *(uint*)(up + i) & mask, near = top == corner4 ? left4 : left4 == corner4 ? top : Nearest(left4, top, corner4);
                        left4 = (*(uint*)(x + i) = Add(*(uint*)(x + i), near)) & mask;
                        corner4 = top;
                    }
                    for (; i < bpp; i++) x[i] += up[i];
                    for (; i < stride; i++)
                    {
                        int left = x[i - bpp], top = up[i], corner = up[i - bpp];
                        int p = top - corner, q = left - corner, r = p + q;
                        if (p < 0) p = -p;
                        if (q < 0) q = -q;
                        if (r < 0) r = -r;
                        x[i] += (byte)(p <= q && p <= r ? left : q <= r ? top : corner);
                    }
                    return true;
                default: return false;
            }
        }

        // Adds four bytes without a carry between them.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint Add(uint a, uint b) => (a & 0x7f7f7f7f) + (b & 0x7f7f7f7f) ^ (a ^ b) & 0x80808080;

        // The Paeth predictor of four bytes at once, each in 16 bits.
        private static uint Nearest(uint left, uint top, uint corner)
        {
            const ulong ones = 0x0001000100010001, low = 0x00ff00ff00ff00ff, high = 0x8000800080008000;
            ulong a = Lanes(left), b = Lanes(top), c = Lanes(corner);
            // The distances to left, top and corner, first with an offset that keeps them positive.
            ulong p = b + (high >> 1) - c, q = a + (high >> 1) - c, r = p + q;
            ulong s = ~p >> 14 & ones;
            p = (p & low ^ (s << 8) - s) + s;
            s = ~q >> 14 & ones;
            q = (q & low ^ (s << 8) - s) + s;
            s = ~r >> 15 & ones;
            r = (r & 0x01ff01ff01ff01ff ^ (s << 9) - s) + s;
            ulong first = (q | high) - p & (r | high) - p & high, second = (r | high) - q & high;
            ulong near = c ^ (c ^ b) & (second >> 7) - (second >> 15);
            near ^= (near ^ a) & (first >> 7) - (first >> 15);
            return (uint)near | (uint)(near >> 24);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong Lanes(uint v) => v & 0x00ff00ff | (ulong)(v & 0xff00ff00) << 24;

        // RGBA for every index. A missing one refuses the file, as the player may treat it in its own way.
        private uint[] Palette()
        {
            uint[] colors = null;
            for (int p = 33; p <= Count - 12; p += 12 + Big(Bytes, p))
            {
                int n = Big(Bytes, p), type = Big(Bytes, p + 4);
                if (type == 0x504c5445)
                {
                    if (colors != null) return null;
                    colors = new uint[n / 3];
                    for (int i = 0; i < colors.Length; i++)
                        colors[i] = Bytes[p + 8 + i * 3] | (uint)Bytes[p + 9 + i * 3] << 8 | (uint)Bytes[p + 10 + i * 3] << 16 | 0xff000000;
                }
                if (type != 0x74524e53) continue;
                if (colors == null || n > colors.Length) return null;
                for (int i = 0; i < n; i++) colors[i] = colors[i] & 0xffffff | (uint)Bytes[p + 8 + i] << 24;
            }
            return colors;
        }

        private unsafe bool Look(uint[] palette, byte* from, byte* to)
        {
            if (palette == null) return false;
            int step = Format == TextureFormat.RGB24 ? 3 : 4;
            for (int i = 0; i < Width; i++, to += step)
            {
                if (from[i] >= palette.Length) return false;
                uint color = palette[from[i]];
                if (step == 4) *(uint*)to = color;
                else (to[0], to[1], to[2]) = ((byte)color, (byte)(color >> 8), (byte)(color >> 16));
            }
            return true;
        }

        private unsafe void Store(byte* from, byte* to)
        {
            int bpp = Channels;
            if (Format == TextureFormat.RGB24 || bpp == 4 && Format == TextureFormat.RGBA32)
            {
                Buffer.MemoryCopy(from, to, Width * bpp, Width * bpp);
                return;
            }
            for (int i = 0; i < Width; i++, from += 3, to += 4)
            {
                to[0] = from[0];
                to[1] = from[1];
                to[2] = from[2];
                to[3] = 255;
            }
        }

        internal void Release()
        {
            if (Texture) UnityEngine.Object.Destroy(Texture);
            Texture = null;
            Pixels = IntPtr.Zero;
        }

        public void Dispose()
        {
            if (Owner is { direct: false }) Marshal.FreeHGlobal(Pixels);
            else if (Texture is not null) Release();
            Pixels = IntPtr.Zero;
        }
    }
}
