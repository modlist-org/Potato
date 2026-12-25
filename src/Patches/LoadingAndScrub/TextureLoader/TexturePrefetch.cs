using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection.Emit;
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

    private readonly int generation = LevelLifecycle.LoadNumber;
    private readonly Dictionary<string, Image> images = new(StringComparer.Ordinal);
    private readonly Queue<Image> probes = new(), work = new();
    private readonly List<Image> sized = new(), finished = new(), stock = new();
    // The player's own result for the smallest file of each kind, and whether ours matched it.
    private readonly Dictionary<int, Sample> verified = new();
    // Reserved memory is being filled or uploaded. Held memory belongs to finished textures the game has not asked for.
    // The budget bounds the first, the limit both together.
    private long budget, reserved, limit = long.MaxValue, held;
    // Keep images whose sides allow it as BC3. Close to the original, not equal to it.
    private bool packing;
    // The image the game waits for. It is needed now, so neither bound applies.
    private Image wanted;
    // Work in chart order, because not everything fits the limit at once.
    private bool ordered;
    // New files have been probed since the last sort.
    private bool added;
    // The least memory that lets another image start.
    private long smallest;
    // Uploads the render thread may not have taken yet. Their memory is still in use.
    private readonly Queue<(int Frame, int Size)> uploading = new();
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

    private sealed class Sample
    {
        internal Image Image;
        internal Texture2D Stock;
        internal bool Known, Valid;
    }

    internal static void Start(string chart, ChartDraft draft)
    {
        Stop();
        // Few images load about as fast without read-ahead, but only it compresses them.
        if (draft.Decorations.Count < (Main.Settings.CompressTextures ? 1 : 32) || !RenderGuard.Active<FastJsonAndDecodeModule>() ||
            IntPtr.Size != 8 || GCS.internalLevelName != null || ADOBase.isBundleLevel || !Replaceable()) return;
        var names = Names(draft);
        if (names.Length == 0) return;
        TextureCache.Open();
        long memory = (long)SystemInfo.systemMemorySize << 20, graphics = (long)SystemInfo.graphicsMemorySize << 20;
        // 16 GB systems report a little less.
        bool large = memory > 12L << 30;
        var batch = current = new TexturePrefetch
        {
            direct = true, maxSide = SystemInfo.maxTextureSize,
            budget = Math.Clamp(memory / 8, 384L << 20, 768L << 20),
            bound = Math.Clamp(Math.Min(memory / (large ? 4 : 8), graphics / 2), 512L << 20, 8L << 30),
            most = large ? 8192 : Ordinary,
            packing = Main.Settings.CompressTextures && SystemInfo.SupportsTextureFormat(TextureFormat.DXT5)
        };
        string directory = Path.GetDirectoryName(chart);
        foreach (string name in names) batch.Enqueue(Path.Combine(directory, name));
        batch.Run();
        // A gameplay load now keeps the main thread busy. Give the workers something to fill first.
        lock (batch.work)
            for (int i = 0; i < 20 && batch.probing > 0; i++) Monitor.Wait(batch.work, 10);
        batch.Pump();
    }

    // In the order a load asks for them: background events, the level's own background, decorations, then swap images.
    private static string[] Names(ChartDraft draft)
    {
        // Speculation is restricted to plain local names. A miss only costs a stock decode.
        // The first row that names a file gives its place.
        var names = new System.Collections.Concurrent.ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        void Add(string name, long place) => names.AddOrUpdate(name, place, (_, old) => Math.Min(old, place));
        void Scan(long first, List<ActionRef> rows, byte[] field, LevelEventType only = LevelEventType.None) => System.Threading.Tasks.Parallel.For(0, (rows.Count + 1023) / 1024, part =>
        {
            for (int i = part * 1024, last = Math.Min(rows.Count, i + 1024); i < last; i++)
            {
                var row = rows[i];
                if (row.Length > 8192 || row.Length == 0 || only != LevelEventType.None && row.TypeId != (int)only) continue;
                var bytes = draft.Source(row);
                int p = bytes.AsSpan().IndexOf(field);
                if (p < 0) continue;
                p = Array.IndexOf(bytes, (byte)'"', p + field.Length);
                if (p < 0) continue;
                int end = Array.IndexOf(bytes, (byte)'"', ++p);
                if (end <= p || end - p > 255) continue;
                string name = System.Text.Encoding.UTF8.GetString(bytes, p, end - p);
                if (Local(name)) Add(name, first + i);
            }
        });
        if (draft.SettingsSource is { } settings && settings.AsSpan().IndexOf(BackgroundKey) is >= 0 and var key &&
            Array.IndexOf(settings, (byte)'"', key + BackgroundKey.Length) is > 0 and var open &&
            Array.IndexOf(settings, (byte)'"', open + 1) is var close && close > open && close - open <= 256)
        {
            string background = System.Text.Encoding.UTF8.GetString(settings, open + 1, close - open - 1);
            if (Local(background)) Add(background, -1);
        }
        Scan(-1L << 32, draft.Actions, BackgroundKey, LevelEventType.CustomBackground);
        Scan(0, draft.Decorations, ImageKey);
        Scan(1L << 32, draft.Actions, ImageKey, LevelEventType.MoveDecorations);
        var ordered = names.ToArray();
        Array.Sort(ordered, (a, b) => a.Value.CompareTo(b.Value));
        return Array.ConvertAll(ordered, pair => pair.Key);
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
    private static readonly char[] Separators = { '\\', '/', ':', '\0' };

    internal void Enqueue(string path)
    {
        if (images.ContainsKey(path)) return;
        if (queued >= Ordinary) limit = bound;
        if (queued >= most) return;
        var image = new Image { Path = path, Owner = this, Order = queued++ };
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
    internal static void PumpFrame()
    {
        var batch = current;
        if (batch == null) return;
        if (!batch.Pump()) batch.LoadStock();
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
        foreach (var sample in verified.Values)
            if (sample.Stock) UnityEngine.Object.Destroy(sample.Stock);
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
                else if (image.Cached != null) done = TextureCache.Read(image.Cached, block, ref buffer, image.Pixels, image.Size);
                else done = image.Fill(ref buffer);
            }
            // Optional native library or file unavailable.
            catch (Exception ex)
            {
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
        stock.Add(image);
    }

    private bool Pump(bool waiting = false)
    {
        // The player queues at most one frame ahead. No frame passes while the main thread waits for an image, but asking
        // for the native texture waits until the render thread has taken everything before it.
        bool taken = waiting && reserved > budget / 2 && uploaded && uploaded.GetNativeTexturePtr() != IntPtr.Zero;
        while (uploading.Count != 0 && (taken || waiting && !uploaded || Time.frameCount - uploading.Peek().Frame >= 2)) reserved -= uploading.Dequeue().Size;
        var done = Array.Empty<Image>();
        lock (work)
            if (finished.Count != 0)
            {
                done = finished.ToArray();
                finished.Clear();
            }
        bool progress = false;
        foreach (var image in done) progress |= Publish(image);
        // Until every file is known, the smallest of each kind is not.
        lock (work)
        {
            if (probing > 0 || sized.Count == 0) return progress;
        }
        // The workers leave the list alone from here: nothing is left to probe.
        bool first = added;
        if (first) Arrange();
        else if (!Fits(smallest) && wanted?.Step != Step.Sized) return progress;
        int kept = 0;
        smallest = long.MaxValue;
        for (int i = 0; i < sized.Count; i++)
        {
            var image = sized[i];
            bool known = verified.TryGetValue(image.Profile, out var sample);
            if (Math.Max(image.Width, image.Height) > maxSide ||
                image.Cached == null && (sample.Known && !sample.Valid || image.Alpha && sample.Image.Format == TextureFormat.RGB24))
            {
                lock (work) Fail(image);
                continue;
            }
            if (image.Cached == null)
            {
                image.Source = sample.Image.Format;
                image.Format = image.Packed ? TextureFormat.DXT5 : image.Source;
            }
            // In chart order, a later image must not take the room an earlier one waits for.
            if (image != wanted && !(known && sample.Image == image) && (ordered && kept != 0 || !Fits(image.Room)))
            {
                if (!ordered || kept == 0) smallest = Math.Min(smallest, image.Room);
                if (ordered && !first && wanted?.Step != Step.Sized)
                {
                    // Nothing behind this one can start. Only the first pass has samples to look for.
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

    private bool Fits(long size) => (reserved == 0 || reserved + size <= budget) &&
        (reserved + held == 0 || reserved + held + size <= limit);

    // Once for each set of probed files: picks the sample of every new kind, then the order of the work.
    private void Arrange()
    {
        added = false;
        sized.Sort((a, b) => b.Size.CompareTo(a.Size));
        long total = reserved + held;
        foreach (var image in sized) total += image.Size;
        foreach (var image in sized)
        {
            // Whole blocks only: Direct3D 11 takes no other sides.
            bool fits = packing && image.Known && image.Size >= CacheWriter.Smallest && (image.Width | image.Height) % 4 == 0;
            if (fits) image.Cached = image.PackedEntry;
            image.Packed = fits && image.Cached == null;
            if (image.Cached == null) continue;
            image.Format = image.Cached.Format;
            TextureCache.Keep(image.Cached);
        }
        for (int i = sized.Count - 1; i >= 0; i--)
        {
            var image = sized[i];
            if (image.Cached != null || verified.ContainsKey(image.Profile)) continue;
            if (image.Deep)
            {
                verified.Add(image.Profile, new Sample { Image = image, Known = true, Valid = Image.Narrowing(image.Profile) != 0 });
                continue;
            }
            // The check decodes the file twice, which only pays off for a kind with several files.
            if (sized.FindIndex(other => other != image && other.Cached == null && other.Profile == image.Profile) >= 0) TakeSample(image);
            else verified.Add(image.Profile, new Sample { Image = image, Known = true });
        }
        // Largest first keeps the workers evenly busy. With too little room for everything, the next request matters more.
        foreach (var pair in verified) pair.Value.Image.Packed = false;
        ordered = total > limit;
        if (ordered) sized.Sort((a, b) => a.Order.CompareTo(b.Order));
    }

    // Decode the smallest file of a kind with the player as well: its orientation, channels and gamma decide.
    private void TakeSample(Image image)
    {
        var sample = new Sample { Image = image };
        verified.Add(image.Profile, sample);
        var texture = sample.Stock = new Texture2D(2, 2, TextureFormat.RGBA32, false);
        image.Format = TextureFormat.RGBA32;
        try
        {
            if (texture.LoadImage(File.ReadAllBytes(image.Path)) && texture.width == image.Width && texture.height == image.Height &&
                texture.isReadable && texture.mipmapCount == 1 &&
                texture.format is TextureFormat.RGBA32 or TextureFormat.ARGB32 or TextureFormat.RGB24)
            {
                if (texture.format == TextureFormat.RGB24) image.Format = TextureFormat.RGB24;
                return;
            }
        }
        catch (IOException) { }
        sample.Known = true;
    }

    // Zero if the texture has another size than the image.
    private static unsafe IntPtr Create(Image image)
    {
        // Uninitialized and not uploaded: the workers touch the memory first.
        image.Texture = new Texture2D(image.Width, image.Height, image.Format, 1, false, true);
        var raw = image.Texture.GetRawTextureData<byte>();
        return raw.Length == image.Size ? (IntPtr)NativeArrayUnsafeUtility.GetUnsafePtr(raw) : IntPtr.Zero;
    }

    private void Allocate(Image image)
    {
        image.Pixels = Create(image);
        if (image.Pixels == IntPtr.Zero)
        {
            image.Release();
            if (image.Cached == null) verified[image.Profile].Known = true;
            lock (work) Fail(image);
            return;
        }
        reserved += image.Room;
        lock (work)
        {
            image.Step = Step.Decode;
            work.Enqueue(image);
            Monitor.PulseAll(work);
        }
    }

    private bool Publish(Image image)
    {
        if (image.Cached == null)
        {
            var sample = verified[image.Profile];
            if (sample.Image == image && !sample.Known)
            {
                sample.Known = true;
                sample.Valid = !image.Failed && Same(sample.Stock, image);
                UnityEngine.Object.Destroy(sample.Stock);
            }
            if (!sample.Known)
            {
                lock (work) finished.Add(image);
                return false;
            }
            image.Failed |= !sample.Valid;
        }
        if (image.Failed)
        {
            reserved -= image.Room;
            image.Release();
            lock (work) Fail(image);
            return true;
        }
        reserved -= image.Room - image.Size;
        uploading.Enqueue((Time.frameCount, image.Size));
        Upload(image);
        uploaded = image.Texture;
        if (image.Cached == null) CacheWriter.Add(image);
        image.Step = Step.Ready;
        held += image.Held = image.Size;
        return true;
    }

    // What the end of LoadTexture does.
    private static void Upload(Image image)
    {
        image.Pixels = IntPtr.Zero;
        image.Texture.name = Path.GetFileName(image.Path);
        image.Texture.Apply(false, true);
        image.Texture.wrapMode = TextureWrapMode.Repeat;
    }

    // RGBA holds the same bytes as the player's ARGB in another order. Drivers take it without converting.
    internal static unsafe bool Same(Texture2D stock, Image image)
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
        preloading = true;
        try { image.Texture = TextureManager.LoadTexture(image.Path, out _); }
        finally { preloading = false; }
        if (image.Texture)
        {
            image.Step = Step.Ready;
            held += image.Held = 4L * image.Texture.width * image.Texture.height;
        }
        return true;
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
                if (!direct && image.Step == Step.Decoded) break;
                if (!direct || finished.Count == 0 || active > 0) Monitor.Wait(work, 20);
            }
        }
        wanted = null;
        images.Remove(path);
        image.Dropped = true;
        held -= image.Held;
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
        var file = new FileInfo(filePath);
        if (!image.Texture || !file.Exists || file.Length != image.Length || file.LastWriteTimeUtc.Ticks != image.Time)
        {
            image.Dispose();
            return true;
        }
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
        if (loaded && current != null && maxSide == -1 && !string.IsNullOrEmpty(path)) CacheWriter.Add(texture, path, bytes.Length);
        return loaded;
    }

    internal sealed class Image : IDisposable
    {
        internal string Path;
        internal TexturePrefetch Owner;
        // The load that queued it for the disk cache.
        internal int Load;
        internal Texture2D Texture;
        internal TextureCache.Entry Cached, PackedEntry;
        // The header was read, so the file can be decoded here. Packed: decode, then encode as BC3.
        internal bool Known, Packed;
        // The format to decode to before encoding.
        internal TextureFormat Source = TextureFormat.RGBA32;
        internal Step Step;
        internal bool Failed, Dropped;
        internal long Length, Time, Held;
        internal int Width, Height, Profile, Next, Finished, Order;
        internal TextureFormat Format = TextureFormat.RGBA32;
        internal IntPtr Pixels;
        private byte[] Bytes;
        private int Count;
        // JPEG 4, progressive 1, other metadata 2. PNG sRGB 1, sRGB gamma 2, no alpha 8, color profile 16, other gamma 32,
        // 16-bit channels 64, interlaced 128, palette 256, significant bits 512.
        private bool Photo => (Profile & 4) != 0;
        private int Channels => (Profile & 8) != 0 ? 3 : 4;
        private bool Indexed => (Profile & 256) != 0;
        internal bool Alpha => (Profile & 12) == 0;
        internal bool Deep => (Profile & 64) != 0;
        internal int Blocks => Cached?.Sizes.Length ?? 1;
        internal int Size => Width * Height * PixelSize(Format);
        // Packing holds the decoded pixels as well.
        internal int Room => Packed ? Width * Height * (1 + PixelSize(Source)) : Size;
        internal static int PixelSize(TextureFormat format) => format switch { TextureFormat.DXT5 => 1, TextureFormat.RGB24 => 3, _ => 4 };

        internal bool Probe()
        {
            var file = new FileInfo(Path);
            if (!file.Exists) return false;
            Length = file.Length;
            Time = file.LastWriteTimeUtc.Ticks;
            Cached = TextureCache.Find(Path, Length, Time, false, false);
            if (Owner is { packing: true }) PackedEntry = TextureCache.Find(Path, Length, Time, true, false);
            Known = Read();
            if (Cached == null) return Known;
            (Width, Height, Format) = (Cached.Width, Cached.Height, Cached.Format);
            return true;
        }

        private bool Read()
        {
            if (Length is < 45 or > 256 << 20) return false;
            using var input = File.OpenRead(Path);
            var header = new byte[33];
            return input.Read(header, 0, header.Length) == header.Length && Header(header, input);
        }

        private static int Big(byte[] b, int i) => b[i] << 24 | b[i+1] << 16 | b[i+2] << 8 | b[i+3];

        private bool Header(byte[] b, Stream input)
        {
            if (Big(b, 0) == unchecked((int)0xffd8ffe0) && Big(b, 6) == 0x4a464946)
            {
                Profile = 4;
                Format = TextureFormat.RGB24;
                return JpegHeader(input);
            }
            Width = Big(b, 16);
            Height = Big(b, 20);
            if (Big(b, 0) != unchecked((int)0x89504e47) || Big(b, 4) != 0x0d0a1a0a ||
                Big(b, 8) != 13 || Big(b, 12) != 0x49484452 || Width is <= 0 or > 16384 ||
                Height is <= 0 or > 16384 || b[25] is not (2 or 3 or 6) || b[26] != 0 || b[27] != 0 || b[28] > 1) return false;
            if (b[24] == 16 && b[25] == 6) Profile = 64 | b[28] << 7;
            else if (b[24] != 8 || b[28] != 0) return false;
            if (b[25] == 2) Profile = 8; // Truecolor without alpha has a separate stock format gate.
            if (b[25] == 3) Profile = 256 | 8; // Until a chunk with the alpha of the palette follows.
            // The chunks that select a profile come before the pixels.
            var chunk = new byte[12];
            for (long at = 33; ; at += 12L + Big(chunk, 0))
            {
                input.Position = at;
                if (input.Read(chunk, 0, 12) != 12 || Big(chunk, 0) < 0) return false;
                // The check of 16-bit channels covers plain files only.
                if (Big(chunk, 4) == 0x49444154) return !Deep || (Profile & 63) == 0;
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

        // Limit acceleration to JFIF / 8-bit 4:2:0. Other sampling and differing
        // Unity RGB24 rounding stay on the stock decoder.
        private bool JpegHeader(Stream input)
        {
            input.Position = 2;
            while (input.Position < 1 << 20 && input.ReadByte() == 255)
            {
                int marker = input.ReadByte(), length = input.ReadByte() * 256 + input.ReadByte();
                if (length < 2) return false;
                if (marker is 0xc0 or 0xc2 && length == 17 && input.ReadByte() == 8)
                {
                    if (marker == 0xc2) Profile |= 1;
                    Height = input.ReadByte() * 256 + input.ReadByte();
                    Width = input.ReadByte() * 256 + input.ReadByte();
                    return Width is > 0 and <= 16384 && Height is > 0 and <= 16384 && input.ReadByte() == 3;
                }
                if (marker is 0xdd or 0xfe or > 0xe0 and < 0xee) Profile |= 2;
                else if (marker is not (0xe0 or 0xdb or 0xc4)) return false;
                input.Position += length - 2;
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

        private unsafe bool Jpeg(byte* data)
        {
            if (Libraries && turbo)
                try { return Turbo(data); }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { turbo = false; }
            return JpegDecoder.Decode(data, Count, Pixels, Width, Height);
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
                Bytes[24] != (Deep ? 16 : 8) || Bytes[25] != (Indexed ? 3 : Channels == 3 ? 2 : 6) || Bytes[26] != 0 || Bytes[27] != 0 ||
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
            var plain = new Image { Path = Path, Length = Length, Width = Width, Height = Height, Profile = Profile, Format = Source };
            plain.Pixels = Marshal.AllocHGlobal(plain.Size);
            try
            {
                if (!plain.Decode(ref buffer)) return false;
                BlockCodec.Encode(plain.Pixels, Width, PixelSize(Source), Pixels, 0, Height / 4);
                return true;
            }
            finally { Marshal.FreeHGlobal(plain.Pixels); }
        }

        internal unsafe bool Decode(ref byte[] buffer)
        {
            using (var file = File.OpenRead(Path))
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
            try
            {
                if (Photo)
                    fixed (byte* data = Bytes) return Jpeg(data);
                if (!Standard()) return false;
                // libpng converts colors for these. The player does not.
                if (Libraries && (Profile & (48 | 64)) == 0)
                    try { return Png16(); }
                    catch (DllNotFoundException) { Libraries = false; }
                return Inflate();
            }
            finally { Bytes = null; }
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

        // 9 x 9 pixels with 16-bit channels, plain and interlaced. The player's decoder decides how they become 8-bit:
        // 0 not like either way here, 1 drops the low byte, 2 rounds.
        internal static readonly string[] DeepSamples =
        {
            "iVBORw0KGgoAAAANSUhEUgAAAAkAAAAJEAYAAACwAdpTAAACnElEQVR42gGRAm79AAAAQpGFIsezFG9XAJmR3CIo3mtvrgDwkT1Nf97CbwUAUbyUTdbeGW9mK6i8600t3nqavSv/vEJNjwnRmhQrVryjeOYJKJprKwAm9WmGrBfuqDxlfvbBhwQYUdWUZtb3GYhnRanW7Gcu+Hy1v0YB10RokiXUthdHWdinleomLLdvSL0F/5ZCJ4S40nUVBleXmigATeqQe9MMFZ1kW6bs6X0sDnrMvV3/7kJ/kT3TzhZfWPCnruo/LNBvYb4fALBDQYXS1JAXIVmynEPrAS2ScCOytAFyRAOGlMklAHTft3D6ATySjFHO4hFzVASjw+ZUKOVrdrs1/cZAV4Lo0qcVOFfJmlrqGSyqbzuxzAGLRByGrck+GP1bjp4f4LAwb3MAtZH4IgCb1N5lIPZjh7RH9tg5aXv6zLoPS1HclG3lLSe+ak+s4P2gQDGCwsVTFhNYpJs13cYuhnEXs6j2OUb5iYrMGw6sX2yh/eSOJx8AwskFWkfrinzcPR7OYV+j8PWxOEJ6071kDyVRtpRH1tgomWsqrbvwTEINhJ7HLwnAW4GeEuCjIzR09beG+hc8qI5p0PoTi1YcAOm+LE9u4LFxBDNGxIlVy+YeqGE5o8rmWzkde66+PwDQU5KWI9i0G0VuB7CY8yk1uoh8yw0NnlAvovHlgigTaqS9Zv/3QoiFGQAQs1NEldXYZiwpbrqxS/PcR5+KMMzBD1JjFaWm6DcqyH6LwRwDrUY+mgHckh8jYbS1d/gIOpl9KtDtE35WD5ig7GMu9HGFtBYAN6h6ObzK/1tUH5aw2UEb0nCWsyf1uDhJjQ3PnhIvVMCphOwVLqZxN8X7CIxLHY2u4nIlA2eUqiX+6UF6hAvGnBtgXfGgguMTQaY7mseXk6QAAAAASUVORK5CYII=",
            "iVBORw0KGgoAAAANSUhEUgAAAAkAAAAJEAYAAAHHBurFAAACpklEQVR42gGbAmT9AAAAQpGFIsezo3jmCSiaaysAN6h6ObzK/1sbYF3xoILjEwBRvJRN1t4ZbwCphOwVLqZxNwCb1N5lIPZjh/2gQDGCwsVTX2yh/eSOJx8AKN5rb64A8JF6mr0r/7xCTQDMug9LUdyUbS6GcRezqPY5AHCWsyf1uDhJ4nIlA2eUqiUATeqQe9MMFZ16zL1d/+5Cf6eu6j8s0G9h1JAXIVmynEMBckQDhpTJJQDpvixPbuCxcR6oYTmjyuZbU5KWI9i0G0WIfMsNDZ5QL71m//dCiIUZABRvVwCZkdwiPU1/3sJvBQBmK6i8600t3o8J0ZoUK1a8AGRbpuzpfSwOkT3TzhZfWPC+HwCwQ0GF0usBLZJwI7K0ALRH9tg5aXv65S0nvmpPrOAWE1ikmzXdxkb5iYrMGw6sAAQzRsSJVcvmOR17rr4/ANBuB7CY8yk1uqLx5YIoE2qkAFQflrDZQRvSjQ3PnhIvVMDF+wiMSx2Nrv7pQXqEC8acACb1aYasF+6oPGV+9sGHBBhR1ZRm1vcZiGdFqdbsZy74fLW/RgHXRGiSJdS2F0dZ2KeV6iYst29IvQX/lkInhLjSdRUGV5eaKAB037dw+gE8koxRzuIRc1QEo8PmVCjla3a7Nf3GQFeC6NKnFThXyZpa6hksqm87scwBi0Qchq3JPhj9W46eH+CwMG9zALWR+CIAwskFWkfrinzcPR7OYV+j8PWxOEJ6071kDyVRtpRH1tgomWsqrbvwTEINhJ7HLwnAW4GeEuCjIzR09beG+hc8qI5p0PoTi1YcABCzU0SV1dhmLCluurFL89xHn4owzMEPUmMVpaboNyrIfovBHAOtRj6aAdySHyNhtLV3+Ag6mX0q0O0TflYPmKDsYy70cYW0FjZGO5qhGMERAAAAAElFTkSuQmCC"
        };
        private static readonly int[] narrowing = { -1, -1 };

        // Main thread.
        internal static unsafe int Narrowing(int profile)
        {
            ref int known = ref narrowing[profile >> 7 & 1];
            if (known >= 0) return known;
            var bytes = Convert.FromBase64String(DeepSamples[profile >> 7 & 1]);
            var stock = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            var pixels = stackalloc byte[9 * 9 * 4];
            try
            {
                if (stock.LoadImage(bytes))
                    for (known = 2; known > 0; known--)
                    {
                        var image = new Image { Bytes = bytes, Count = bytes.Length, Width = 9, Height = 9, Profile = profile, Pixels = (IntPtr)pixels };
                        if (image.Inflate() && Same(stock, image)) return known;
                    }
                return known = 0;
            }
            finally { UnityEngine.Object.Destroy(stock); }
        }

        private static readonly uint[] crcs = Crcs();

        private static uint[] Crcs()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xedb88320 ^ (c >> 1) : c >> 1;
                table[i] = c;
            }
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
            for (int i = chunk + 4, end = chunk + 8 + length; i < end; i++) c = crcs[(byte)(c ^ Bytes[i])] ^ (c >> 8);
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
            foreach (var (left, top, across, down) in (Profile & 128) != 0 ? interlaced : whole)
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
                            for (int end = Math.Min(i + 5552, stride + 1); i < end; i++) b += a += line[i];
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

        private static readonly (int Left, int Top, int Across, int Down)[] whole = { (0, 0, 1, 1) },
            interlaced = { (0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2) };

        private unsafe void Narrow(byte* from, byte* to, int count, int step)
        {
            bool round = narrowing[Profile >> 7 & 1] == 2;
            for (int i = 0; i < count; i += 4, to += step)
                for (int c = 0; c < 4; c++, from += 2)
                    to[c] = round ? (byte)(((from[0] << 8 | from[1]) * 255 + 32895) >> 16) : from[0];
        }

        private static unsafe bool Unfilter(int filter, byte* x, byte* up, int stride, int bpp)
        {
            switch (filter)
            {
                case 0: return true;
                case 1:
                    for (int i = bpp; i < stride; i++) x[i] += x[i - bpp];
                    return true;
                case 2:
                    for (int i = 0; i < stride; i++) x[i] += up[i];
                    return true;
                case 3:
                    for (int i = 0; i < bpp; i++) x[i] += (byte)(up[i] >> 1);
                    for (int i = bpp; i < stride; i++) x[i] += (byte)((x[i - bpp] + up[i]) >> 1);
                    return true;
                case 4:
                    for (int i = 0; i < bpp; i++) x[i] += up[i];
                    for (int i = bpp; i < stride; i++)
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
