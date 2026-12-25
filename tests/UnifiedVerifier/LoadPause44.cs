using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using ADOFAI;
using HarmonyLib;
using Potato;

internal sealed partial class VirtualFixture
{
    static void LoadPause44(string dir)
    {
        const Dirty keep = Dirty.Path | Dirty.Timing | Dirty.Style | Dirty.Program;
        const Dirty all = keep | Dirty.Assets | Dirty.Decorations;
        var change = new EditImpact { Revision = 1, OldCount = 3, NewCount = 4, Mask = all };
        EditorDocument.Returned(ref change, 1);
        Check(change.Mask == all, "changed count");
        change.NewCount = 3;
        EditorDocument.Returned(ref change, 2);
        Check(change.Mask == all, "changed revision");
        EditorDocument.Returned(ref change, 1);
        Check(change.Mask == keep, "clean return");
        var loads = new[] { 3, 7 };
        var generations = new EditorSession.AssetGenerations(loads);
        generations.ExpectReload("song.ogg");
        loads[0]++;
        loads[1]++;
        Check(generations.Matches(loads), "expected asset reload");
        for (int slot = 0; slot < loads.Length; slot++)
        {
            loads[slot]++;
            Check(!generations.Matches(loads), "unexpected asset reload " + slot);
            loads[slot]--;
        }
        generations.ExpectReload("");
        loads[1]++;
        Check(generations.Matches(loads), "sound-only reload");
        var e = Event(0, LevelEventType.MoveDecorations, new() { ["tag"] = "a" });
        var stamp = new VirtualFloorStore.SourceStamp(e);
        Check(stamp.Matches(e) && !stamp.Matches(Event(0, LevelEventType.MoveDecorations, new())), "source identity");
        e.GetData()["tag"] = "b";
        Check(!stamp.Matches(e), "source overwrite");

        var batch = new TexturePrefetch();
        var paths = new[] {Path.Combine(dir,"a.png"), Path.Combine(dir,"b.png")};
        try
        {
            foreach (string path in paths)
            {
                File.WriteAllBytes(path, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAACCAYAAACZgbYnAAAAEklEQVR4nGNg5+BkYGJmZv4PAAHsASNMWCi6AAAAAElFTkSuQmCC"));
                batch.Enqueue(path);
            }
            batch.Run();
            foreach (string path in Enumerable.Reverse(paths))
            {
                using var image = batch.Take(path);
                Check(image != null && image.Size == 8, "parallel PNG");
                var bytes = new byte[8];
                Marshal.Copy(image.Pixels, bytes, 0, bytes.Length);
                Check(bytes.SequenceEqual(new byte[] {10,11,12,255,7,8,9,0}), "flipped RGBA");
            }
        }
        finally { batch.Cancel(); }
        // The player's ARGB bytes, read as one little-endian word.
        Check(TexturePrefetch.Swap(0x0c0b0affu) == 0xff0c0b0au, "ARGB order");
        PixelCodec60();
        BlockCodecCheck();
        Jpeg70(dir);
        EventTables70();
        EventOutlines70();
        DeepPng70(dir);
        PalettePng(dir);
        SystemZlib(dir);
        Console.WriteLine("4.4 parallel PNG and clean return PASS");
    }

    static void PixelCodec60()
    {
        // The suite compiles without /unsafe, so the pointer methods are called with IntPtr.
        object Call(string name, params object[] values) => AccessTools.Method(typeof(PixelCodec), name).Invoke(null, values);
        var random = new Random(60);
        foreach (int step in new[] {3, 4})
        foreach (int size in new[] {0, 1, 12, 13, 64, 4095, 300000})
        for (int kind = 0; kind < 4; kind++)
        {
            var raw = new byte[size];
            for (int i = 0; i < size; i++)
                raw[i] = kind == 0 ? (byte)0 : kind == 1 ? (byte)random.Next() : kind == 2 ? (byte)(i / 700) : i > 400 && i % 900 > 9 ? raw[i - 400] : (byte)random.Next();
            var packed = new byte[PixelCodec.Bound(size)];
            var back = new byte[size + 1];
            back[size] = 77;
            var pins = new[] {raw, packed, back}.Select(x => System.Runtime.InteropServices.GCHandle.Alloc(x, System.Runtime.InteropServices.GCHandleType.Pinned)).ToArray();
            try
            {
                IntPtr r = pins[0].AddrOfPinnedObject(), p = pins[1].AddrOfPinnedObject(), b = pins[2].AddrOfPinnedObject();
                int n = (int)Call("Pack", r, size, step, p);
                Check(n <= packed.Length && (bool)Call("Unpack", p, n, b, size) && back[size] == 77 &&
                    back.Take(size).SequenceEqual(raw), $"pixel codec {step}/{size}/{kind}");
                ulong sum = (ulong)Call("Checksum", p, n);
                for (int i = 0; i < 200; i++)
                {
                    int at = random.Next(n);
                    byte old = packed[at];
                    packed[at] ^= (byte)random.Next(1, 256);
                    Check((ulong)Call("Checksum", p, n) != sum, "damaged block accepted");
                    Call("Unpack", p, n, b, size);
                    Check(back[size] == 77, "damaged block wrote past the end");
                    packed[at] = old;
                }
                Check(size == 0 || !(bool)Call("Unpack", p, n - 1, b, size), "truncated block accepted");
            }
            finally { foreach (var pin in pins) pin.Free(); }
        }
        Console.WriteLine("6.0 pixel codec round trip and damaged input PASS");
    }

    [DllImport("libturbojpeg.so.0")] static extern IntPtr tjInitCompress();
    [DllImport("libturbojpeg.so.0")] static extern int tjDestroy(IntPtr handle);
    [DllImport("libturbojpeg.so.0")] static extern void tjFree(IntPtr data);
    [DllImport("libturbojpeg.so.0")] static extern int tjCompress2(IntPtr handle, byte[] pixels, int width, int stride, int height,
        int format, ref IntPtr data, ref UIntPtr size, int subsampling, int quality, int flags);
    [DllImport("libc")] static extern int setenv(string name, string value, int overwrite);

    // The decoder of Windows and macOS against libjpeg-turbo, which matches the player's own.
    static void Jpeg70(string dir)
    {
        IntPtr encoder;
        try { encoder = tjInitCompress(); }
        catch (DllNotFoundException) { Console.WriteLine("7.0 managed JPEG SKIPPED: no libturbojpeg to compare with"); return; }
        var random = new Random(70);
        int same = 0, refused = 0;
        byte[] Load(string path, bool libraries, bool must)
        {
            TexturePrefetch.Libraries = libraries;
            var batch = new TexturePrefetch();
            try
            {
                batch.Enqueue(path);
                batch.Run();
                using var image = batch.Take(path);
                if (image == null) { Check(!must, "JPEG refused " + path); return null; }
                var bytes = new byte[image.Size];
                Marshal.Copy(image.Pixels, bytes, 0, bytes.Length);
                return bytes;
            }
            finally { batch.Cancel(); }
        }
        try
        {
            foreach (var (w, h) in new[] { (5, 1), (16, 16), (17, 33), (255, 130), (641, 479), (2050, 1100) })
            for (int kind = 0; kind < 3; kind++)
            foreach (int quality in new[] { 10, 90, 100 })
            foreach (bool progressive in new[] { false, true })
            {
                var raw = new byte[w * h * 3];
                for (int i = 0; i < raw.Length; i++)
                    raw[i] = kind == 0 ? (byte)random.Next() : kind == 1 ? (byte)(i / 3 % w * 255 / w + i % 3 * 40) : (byte)(random.Next(2) * 255);
                setenv("TJ_RESTART", kind == 1 ? "3B" : "0", 1);
                IntPtr data = IntPtr.Zero;
                var size = UIntPtr.Zero;
                Check(tjCompress2(encoder, raw, w, w * 3, h, 0, ref data, ref size, 2, quality, progressive ? 16384 : 0) == 0, "JPEG encoder");
                var file = new byte[(int)size];
                Marshal.Copy(data, file, 0, file.Length);
                tjFree(data);
                string path = Path.Combine(dir, $"{same}.jpg");
                File.WriteAllBytes(path, file);
                Check(Load(path, true, true).SequenceEqual(Load(path, false, true)), $"JPEG pixels {w}x{h} {kind} {quality} {progressive}");
                same++;
                // Damage may only be refused, or decoded without leaving the buffers.
                if (w is < 16 or > 700) continue;
                for (int i = 0; i < 12; i++)
                {
                    var broken = i % 3 == 0 ? file.Take(random.Next(40, file.Length)).ToArray() : (byte[])file.Clone();
                    for (int j = 0; j < 3; j++) broken[random.Next(20, broken.Length)] = (byte)random.Next();
                    File.WriteAllBytes(path, broken);
                    if (Load(path, false, false) == null) refused++;
                }
                File.Delete(path);
            }
        }
        finally { TexturePrefetch.Libraries = true; tjDestroy(encoder); setenv("TJ_RESTART", "0", 1); }
        Console.WriteLine($"7.0 managed JPEG: {same} images identical to libjpeg-turbo, {refused} damaged files refused PASS");
    }

    // 16-bit channels, plain and interlaced. Without the player's own decoder to ask, the low byte is dropped.
    static void DeepPng70(string dir)
    {
        var batch = new TexturePrefetch();
        try
        {
            for (int kind = 0; kind < 2; kind++)
            {
                string path = Path.Combine(dir, $"deep{kind}.png");
                File.WriteAllBytes(path, Convert.FromBase64String(TexturePrefetch.Image.DeepSamples[kind]));
                batch.Enqueue(path);
                batch.Run();
                using var image = batch.Take(path);
                var bytes = new byte[9 * 9 * 4];
                Check(image != null && image.Size == bytes.Length, "16-bit PNG");
                Marshal.Copy(image.Pixels, bytes, 0, bytes.Length);
                for (int i = 0; i < bytes.Length; i++)
                {
                    int x = i / 4 % 9, y = 8 - i / 36, c = i % 4;
                    Check(bytes[i] == (byte)((x * 5231 + y * 9973 + c * 17041 + x * y * 257) >> 8), $"16-bit PNG {kind} at {x},{y},{c}");
                }
            }
        }
        finally { batch.Cancel(); }
        Console.WriteLine("7.0 16-bit PNG, plain and interlaced PASS");
    }

    // A move read while a chart opens knows its tag and switches at once and gets the ordinary table later.
    static void EventOutlines70()
    {
        const int move = (int)LevelEventType.MoveDecorations;
        var reader = new EventRowReader();
        var other = new EventRowReader();
        int outlined = 0, full = 0;
        // An unset axis is NaN, which Vector2 does not find equal to itself.
        static bool Equal(System.Collections.Generic.KeyValuePair<string, object> a, System.Collections.Generic.KeyValuePair<string, object> b) =>
            a.Key == b.Key && (Equals(a.Value, b.Value) || a.Value is UnityEngine.Vector2 x && b.Value is UnityEngine.Vector2 y && x.x.Equals(y.x) && x.y.Equals(y.y));
        void One(byte[] row)
        {
            var expected = other.Read(row, move);
            var outline = reader.Outline(row, move, out var tag);
            if (outline == null)
            {
                Check(expected == null || expected.disabled.TryGetValue("decorationImage", out bool off) && !off, "row without an outline");
                full++;
                return;
            }
            outlined++;
            Check(expected != null && outline.eventType == expected.eventType && outline.info == expected.info && outline.floor == expected.floor &&
                outline.active == expected.active && outline.visible == expected.visible && outline.locked == expected.locked &&
                tag == expected.GetString("tag"), "outline");
            EventData.Fill(outline, reader.Read(row, move));
            Check(outline.GetData().Count == expected.GetData().Count && outline.GetData().Zip(expected.GetData(), Equal).All(x => x) && outline.disabled.SequenceEqual(expected.disabled) &&
                outline.realEvents.Count == 0 && outline.floor == expected.floor, "outline table");
        }
        foreach (string row in new[] {
            "{\"floor\":4,\"eventType\":\"MoveDecorations\",\"active\":false,\"duration\":1.5,\"tag\":\"a b\",\"positionOffset\":[1,null],\"depth\":3}",
            "{\"floor\":5,\"eventType\":\"MoveDecorations\"}",
            "{\"floor\":5,\"eventType\":\"MoveDecorations\",\"tag\":\"x\",\"decorationImage\":\"a.png\"}",
            "{\"floor\":5,\"eventType\":\"MoveDecorations\",\"tag\":\"\\u0041\"}",
            "{\"floor\":5,\"eventType\":\"MoveDecorations\",\"duration\":\"bad\"}",
            "{\"floor\":5,\"eventType\":\"MoveDecorations\",\"duration\":1" })
            One(System.Text.Encoding.UTF8.GetBytes(row));
        Check(outlined == 2 && full == 4, $"outline coverage {outlined}/{full}");
        foreach (string chart in (Environment.GetEnvironmentVariable("OriginalCharts") ?? "").Split(new[] {'\n'}, StringSplitOptions.RemoveEmptyEntries))
        {
            using var draft = StreamingChartLoader.Scan(chart, default, true);
            foreach (var row in draft.Actions) if (row.TypeId == move) One(draft.Source(row));
        }
        Console.WriteLine($"7.0 event outlines: {outlined} outlined, {full} read at once PASS");
    }

    static void EventTables70()
    {
        Check(EventData.Works, "event table layout");
        var field = new EventField("depth");
        var e = Event(3, LevelEventType.MoveDecorations, new() { ["tag"] = "a", ["depth"] = 5, ["ease"] = null });
        e.disabled["depth"] = false;
        e.disabled["tag"] = true;
        e.realEvents = new() { e };
        Check(field.Get<int>(e) == 5 && field.Get<int>(e) == 5 && field.Used(e) && field.Used(e), "field read");
        var copy = EventData.Copier()(e);
        Check(copy.floor == 3 && copy.realEvents.Count == 0 && copy.info == e.info && copy.GetData().SequenceEqual(e.GetData()) &&
            copy.disabled.SequenceEqual(e.disabled), "event copy");
        copy["depth"] = 9;
        copy["new"] = "x";
        copy.disabled["depth"] = true;
        Check(field.Get<int>(e) == 5 && field.Used(e) && !e.ContainsKey("new") && field.Get<int>(copy) == 9 && !field.Used(copy), "copy is private");
        // The position found before no longer holds the field.
        e.GetData().Remove("depth");
        e.disabled.Remove("depth");
        Check(field.Get<int>(e) == 0 && !field.TryGet(e, out int _) && !field.Used(e), "removed field");
        e["other"] = 7;
        Check(field.Get<int>(e) == 0 && !field.TryGet(e, out int _), "reused position");
        copy = EventData.Copier()(e);
        e["depth"] = 6;
        Check(field.Get<int>(e) == 6 && !copy.ContainsKey("depth") && copy.GetData().Count == 3, "copy with a gap");
        e["depth"] = "text";
        Check(!field.TryGet(e, out int _), "other type");
        Console.WriteLine("7.0 event tables PASS");
    }

    static void Cached44(IEditorDocument d)
    {
        var commands = d.Store.Commands.ToArray();
        var field = AccessTools.Field(typeof(VirtualFloorStore), "indexCache");
        object cache = field.GetValue(d.Store);
        long revision = d.Revision;
        Project(d);
        Project(d, true);
        Check(cache != null && ReferenceEquals(cache, field.GetValue(d.Store)), "clean play recompiled");
        Check(revision == d.Revision && commands.Length > 4096 && commands.SequenceEqual(d.Store.Commands), "cached play");
        Console.WriteLine($"4.4 clean play {commands.Length} commands PASS");
    }
}
