using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Potato;

// Only immutable input is cached. Game metadata, dependency checks, event binding and
// the clock always come from the current session.
internal sealed class ChartBinaryCache
{
    private const int Format = 4, MaxBytes = 128 << 20, Chunk = 1 << 20;
    private readonly string directory, path;
    private readonly byte[] header;
    private readonly bool editor;
    private readonly string name;
    private readonly long length;
    private readonly int blocks;
    private readonly CancellationToken token;
    private byte[] key;
    private static readonly object Gate = new();

    private ChartBinaryCache(FileStream file, DateTime modified, bool editor, CancellationToken token)
    {
        this.editor = editor;
        this.token = token;
        length = file.Length;
        blocks = checked((int)((length - 1) / Chunk + 1));
        string root = Path.GetTempPath();
        // A predictable directory in shared /tmp can be pre-created by another user.
        if (root == "/tmp/" || root == "/tmp" || root == "/var/tmp/" || root == "/var/tmp")
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
        if (!Path.IsPathRooted(root)) throw new IOException("No cache directory");
        directory = Path.Combine(root, "PotatoChartCache");
        name = Path.GetFullPath(file.Name);
        byte[] identity = Encoding.UTF8.GetBytes(name);
        path = Path.Combine(directory, Hash(identity, identity.Length).ToString("x16") + (editor ? ".edit.bin" : ".play.bin"));
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        writer.Write(Format);
        // Rows hold event numbers of the installed game.
        writer.Write(typeof(ADOFAI.LevelEventType).Module.ModuleVersionId.ToByteArray());
        writer.Write(editor);
        writer.Write(name);
        writer.Write(length);
        writer.Write(modified.Ticks);
        var edge = new byte[4096];
        try
        {
            if (file.Read(edge, 0, edge.Length) != edge.Length) throw new EndOfStreamException();
            writer.Write(Hash(edge, edge.Length));
            file.Position = length - edge.Length;
            if (file.Read(edge, 0, edge.Length) != edge.Length) throw new EndOfStreamException();
            writer.Write(Hash(edge, edge.Length));
        }
        finally { file.Position = 0; }
        header = bytes.ToArray();
    }

    // The header and a checksum of every block: timestamp and edge samples alone miss same-size edits in the middle of
    // a file restored by a synchronizer. Reads the whole chart, so only a matching header or a save asks for it. The
    // loader holds the chart open meanwhile, and nobody can write it. Null when it cannot be read.
    private byte[] Key()
    {
        if (key != null) return key;
        try
        {
            var checks = new ulong[blocks];
            int workers = Math.Min(blocks, Math.Min(8, Environment.ProcessorCount));
            Parallel.For(0, workers, new ParallelOptions { CancellationToken = token }, worker =>
            {
                using var input = new FileStream(name, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
                var block = new byte[Math.Min(Chunk, length)];
                int first = worker * blocks / workers, end = (worker + 1) * blocks / workers;
                input.Position = (long)first * Chunk;
                for (int i = first; i < end; i++)
                {
                    token.ThrowIfCancellationRequested();
                    int n = (int)Math.Min(Chunk, length - (long)i * Chunk);
                    if (input.Read(block, 0, n) != n) throw new EndOfStreamException();
                    checks[i] = Hash(block, n);
                }
            });
            var bytes = new byte[header.Length + blocks * 8];
            Buffer.BlockCopy(header, 0, bytes, 0, header.Length);
            Buffer.BlockCopy(checks, 0, bytes, header.Length, blocks * 8);
            return key = bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AggregateException)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static bool Starts(byte[] bytes, byte[] start)
    {
        for (int i = 0; i < start.Length; i++) if (bytes[i] != start[i]) return false;
        return true;
    }

    internal static ChartBinaryCache Open(FileStream file, DateTime modified, bool editor, CancellationToken token)
    {
        // A save checks its temporary file, and nobody opens that one again.
        if (file.Length < 10000 || file.Length > 8L << 30 || Path.GetFileName(file.Name).StartsWith(".potato-", StringComparison.Ordinal)) return null;
        try { return new ChartBinaryCache(file, modified, editor, token); }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }

    // Non-cryptographic checksum for accidental corruption. Four independent lanes
    // avoid a multiply dependency on each word of the source.
    private static unsafe ulong Hash(byte[] bytes, int count)
    {
        const ulong prime = 11400714785074694791UL;
        ulong a = (ulong)count, b = 1, c = 2, d = 3;
        fixed (byte* data = bytes)
        {
            int i = 0;
            for (; i <= count - 32; i += 32)
            {
                ulong* p = (ulong*)(data + i);
                a = ((a << 27 | a >> 37) ^ p[0]) * prime;
                b = ((b << 27 | b >> 37) ^ p[1]) * prime;
                c = ((c << 27 | c >> 37) ^ p[2]) * prime;
                d = ((d << 27 | d >> 37) ^ p[3]) * prime;
            }
            a = ((a * prime + b) * prime + c) * prime + d;
            for (; i < count; i++) a = (a ^ data[i]) * prime;
        }
        return a;
    }

    // On Windows a file cannot be replaced unless its readers share it, and its name is missing for a moment meanwhile.
    private FileStream OpenShared()
    {
        for (int attempt = 0; ; attempt++)
            try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            catch (Exception ex) when (attempt < 50 && ex is IOException or UnauthorizedAccessException && (ex is not
                (FileNotFoundException or DirectoryNotFoundException) || Replacing())) { Thread.Sleep(1); }
    }

    // The new file waits beside the old one until it takes the name.
    private bool Replacing() => Directory.Exists(directory) &&
        (Directory.GetFiles(directory, Path.GetFileName(path) + ".*").Length != 0 || File.Exists(path));

    internal bool TryRead(out ChartDraft result)
    {
        result = null;
        try
        {
            byte[] bytes;
            using (var input = OpenShared())
            {
                if (input.Length > MaxBytes || input.Length < header.Length + blocks * 8 + 8) return false;
                var start = new byte[header.Length];
                if (input.Read(start, 0, start.Length) != start.Length || !Starts(start, header)) return false;
                input.Position = 0;
                bytes = new byte[input.Length];
                if (input.Read(bytes, 0, bytes.Length) != bytes.Length) return false;
            }
            int end = bytes.Length - 8;
            // The workers of Key do not need this thread, so check both files at the same time.
            var sum = Task.Run(() => Hash(bytes, end));
            if (Key() == null || !Starts(bytes, key) || BitConverter.ToUInt64(bytes, end) != sum.Result) return false;
            using var stream = new MemoryStream(bytes, 0, end, false);
            using var reader = new BinaryReader(stream);
            stream.Position = key.Length;
            int Size(int max)
            {
                int n = reader.ReadInt32();
                if ((uint)n > max || n > end - stream.Position) throw new InvalidDataException();
                return n;
            }
            void Copy(Array array)
            {
                int n = Buffer.ByteLength(array);
                if (n > end - stream.Position) throw new InvalidDataException();
                Buffer.BlockCopy(bytes, (int)stream.Position, array, 0, n);
                stream.Position += n;
            }
            int count = Size(MaxBytes / 4);
            if (count < 1 || (count - 1) * 4 > end - stream.Position) return false;
            var draft = new ChartDraft { LogicalFloorCount = count, Angles = new float[count - 1],
                TwirlCount = reader.ReadInt32(), Version = reader.ReadInt32(),
                TwirlBits = new ulong[(count + 63) >> 6], Presence = new ulong[(count + 63) >> 6], Packed = bytes };
            Copy(draft.Angles);
            Copy(draft.TwirlBits);
            Copy(draft.Presence);
            draft.SettingsSource = reader.ReadBytes(Size(32 << 20));
            draft.Settings = (Dictionary<string, object>)ChartDraft.Parse(Encoding.UTF8.GetString(draft.SettingsSource));
            if (draft.Settings == null) return false;
            if (editor)
            {
                int extCount = Size(65536);
                draft.Extensions = new(extCount);
                for (int i = extCount; i > 0; i--)
                    draft.Extensions.Add(reader.ReadString(), reader.ReadBytes(Size(32 << 20)));
            }
            int mixCount = Size(1000000);
            draft.Mixed.EnsureCapacity(mixCount);
            for (int i = mixCount; i > 0; i--) draft.Mixed.Add(reader.ReadInt32(), reader.ReadInt32());
            foreach (var list in new[] { draft.Actions, draft.Decorations })
            {
                int rows = Size(1000000);
                list.Capacity = rows;
                int at = (int)stream.Position;
                for (int i = rows; i > 0; i--)
                {
                    if (end - at < 16) return false;
                    var row = new ActionRef { Floor = BitConverter.ToInt32(bytes, at), Ordinal = BitConverter.ToInt32(bytes, at + 4),
                        TypeId = BitConverter.ToInt32(bytes, at + 8), Length = BitConverter.ToInt32(bytes, at + 12), Offset = at += 16 };
                    if ((uint)row.Length > 32 << 20 || row.Length > end - at) return false;
                    list.Add(row);
                    at += row.Length;
                }
                stream.Position = at;
            }
            if (stream.Position != end) return false;
            // The time only orders the cleanup. Windows refuses it while another load replaces the file.
            try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            result = draft;
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException
            or InvalidCastException or FormatException or OverflowException) { return false; }
    }

    internal void Save(ChartDraft draft)
    {
        if (draft.LegacyPath != null || length < 8 << 20 && draft.LogicalFloorCount < 10000) return;
        long size = header.Length + blocks * 8L + 64L + draft.Angles.LongLength * 4 + draft.TwirlBits.LongLength * 16
            + draft.SettingsSource.Length + draft.Mixed.Count * 8L;
        if (editor)
            foreach (var item in draft.Extensions) size += 9L + Encoding.UTF8.GetByteCount(item.Key) + item.Value.Length;
        foreach (var list in new[] { draft.Actions, draft.Decorations })
            foreach (var row in list) size += 16L + row.Length;
        if (size > MaxBytes || Key() == null) return;
        // Copy before publishing the draft: the editor can mutate angles and bits immediately.
        using var stream = new MemoryStream((int)size);
        using var writer = new BinaryWriter(stream);
        void Copy(Array array)
        {
            int n = Buffer.ByteLength(array);
            stream.SetLength(stream.Position + n);
            Buffer.BlockCopy(array, 0, stream.GetBuffer(), (int)stream.Position, n);
            stream.Position += n;
        }
        writer.Write(key);
        writer.Write(draft.LogicalFloorCount);
        writer.Write(draft.TwirlCount);
        writer.Write(draft.Version);
        Copy(draft.Angles);
        Copy(draft.TwirlBits);
        Copy(draft.Presence);
        writer.Write(draft.SettingsSource.Length);
        writer.Write(draft.SettingsSource);
        if (editor)
        {
            writer.Write(draft.Extensions.Count);
            foreach (var item in draft.Extensions)
            {
                writer.Write(item.Key);
                writer.Write(item.Value.Length);
                writer.Write(item.Value);
            }
        }
        writer.Write(draft.Mixed.Count);
        foreach (var item in draft.Mixed) { writer.Write(item.Key); writer.Write(item.Value); }
        foreach (var list in new[] { draft.Actions, draft.Decorations })
        {
            writer.Write(list.Count);
            foreach (var row in list)
            {
                writer.Write(row.Floor);
                writer.Write(row.Ordinal);
                writer.Write(row.TypeId);
                writer.Write(row.Length);
                if (row.Length != 0) writer.Write(draft.Record(row, out int offset), offset, row.Length);
            }
        }
        var bytes = stream.GetBuffer();
        int count = (int)stream.Length;
        Task.Run(() => Publish(bytes, count));
    }

    private void Publish(byte[] bytes, int count)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(directory);
                try
                {
                    using (var writer = new BinaryWriter(new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)))
                    {
                        writer.Write(bytes, 0, count);
                        writer.Write(Hash(bytes, count));
                    }
                    if (File.Exists(path)) File.Replace(temp, path, null, ignoreMetadataErrors: true);
                    else File.Move(temp, path);
                }
                finally { File.Delete(temp); }
                var files = new DirectoryInfo(directory).GetFiles("????????????????.????.bin");
                Array.Sort(files, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
                long total = 0;
                foreach (var file in files)
                    if ((file.Name.EndsWith(".edit.bin", StringComparison.Ordinal) || file.Name.EndsWith(".play.bin", StringComparison.Ordinal)) &&
                        (total += file.Length) > 2L << 30) file.Delete();
                // Left by a game that was closed while it wrote.
                foreach (var file in new DirectoryInfo(directory).GetFiles("????????????????.????.bin.*"))
                    if (file.Name.Length > 25 && file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1)) file.Delete();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }
}
