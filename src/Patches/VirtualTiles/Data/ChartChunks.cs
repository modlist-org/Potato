using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Potato;

internal static partial class StreamingChartLoader
{
    private sealed partial class Reader
    {
        private const int Window = 4 << 20, Overlap = 16384;
        private long begin, finish;
        private bool closed;
        private int count;
        private int[] ids;
        private ulong[] simpleRows;
        private float[] degrees;

        private bool LargeArray() => Environment.ProcessorCount > 1 && file.Length - file.Position + end - pos >= Window;

        // A guessed boundary inside a string or nested object cannot match the preceding
        // reader's validated top-level comma. Resume serially at the last proven offset.
        private IEnumerable<Reader> Chunks(bool actions)
        {
            long next = file.Position - end + pos, length = file.Length;
            int workers = Math.Min(12, Environment.ProcessorCount);
            var buffers = new byte[workers][];
            string path = file.Name;
            bool editor = draft.Extensions != null;
            while (next < length)
            {
                long origin = next;
                int n = (int)Math.Min(workers, (length - origin - 1) / Window + 1);
                var parts = new Reader[n];
                Parallel.For(0, n, new ParallelOptions { CancellationToken = cancel }, i =>
                {
                    try
                    {
                        long offset = origin + (long)i * Window;
                        var local = new ChartDraft();
                        if (editor) local.Extensions = new();
                        var part = new Reader(null, cancel, local, buffers[i] ??= new byte[Window + Overlap]);
                        using (var stream = Open(path))
                        {
                            stream.Position = offset;
                            part.end = stream.Read(part.buffer, 0, part.buffer.Length);
                        }
                        if (part.Chunk(offset, i == 0, actions)) parts[i] = part;
                    }
                    catch (Exception ex) when (ex is FormatException or OverflowException or InvalidCastException
                        or ArgumentException or IOException or UnauthorizedAccessException) { }
                });
                foreach (var part in parts)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (part == null || next != part.begin)
                    {
                        file.Position = next;
                        pos = end = 0;
                        yield break;
                    }
                    next = part.finish;
                    if (part.closed)
                    {
                        file.Position = next;
                        pos = end = 0;
                    }
                    yield return part;
                    if (part.closed) yield break;
                }
            }
            file.Position = next;
            pos = end = 0;
        }

        private float[] ParallelAngles()
        {
            var pages = new List<Reader>();
            int length = 0;
            foreach (var part in Chunks(false))
            {
                pages.Add(part);
                length = checked(length + part.count);
                if (part.closed) break;
            }
            List<float> tail = null;
            if (pages.Count == 0 || !pages[pages.Count - 1].closed)
            {
                if (More(']', true))
                    do { (tail ??= new()).Add(Number()); } while (More(']'));
            }
            var result = new float[checked(length + (tail?.Count ?? 0))];
            int at = 0;
            foreach (var page in pages)
            {
                Array.Copy(page.degrees, 0, result, at, page.count);
                at += page.count;
            }
            tail?.CopyTo(result, at);
            return result;
        }

        private bool ParallelRows(ref int ordinal)
        {
            foreach (var part in Chunks(true))
            {
                int row = 0;
                var general = part.draft.Actions;
                for (int i = 0; i < part.count; i++)
                {
                    bool simple = (part.simpleRows[i >> 6] & (1UL << i)) != 0;
                    int id = part.ids[i];
                    if (simple && ordinals != null && (uint)id < ordinals.Length && ordinals[id] == 0)
                    {
                        ordinals[id] = ordinal = checked(ordinal + 1);
                        draft.TwirlCount++;
                        draft.TwirlBits[id >> 6] |= 1UL << id;
                        draft.Presence[id >> 6] |= 1UL << id;
                        continue;
                    }
                    if (!simple)
                    {
                        var item = general[row++];
                        item.Ordinal = ordinal;
                        draft.Append(draft.Actions, item, part.draft.Source(item));
                    }
                    TrackRow(id, simple, ordinal);
                    ordinal = checked(ordinal + 1);
                }
                if (part.closed) return true;
            }
            return !More(']', true);
        }

        private unsafe bool Chunk(long offset, bool first, bool actions)
        {
            if (!first)
            {
                int stop = Math.Min(end, Overlap);
                while (pos < stop && buffer[pos] != (actions ? '}' : ',')) pos++;
                if (pos == stop) return false;
                pos++;
                if (actions) { Space(); Expect(','); }
            }
            begin = offset + pos;
            if (actions)
            {
                ids = new int[Window / 64];
                simpleRows = new ulong[ids.Length / 64];
            }
            else degrees = new float[Window / 12];
            fixed (byte* data = buffer)
            {
                byte* p = data + pos, limit = data + end;
                while (true)
                {
                    p = White(p, limit);
                    if (p == limit) return false;
                    if (*p == ']') { closed = true; finish = offset + (p - data) + 1; return true; }
                    if ((count & 16383) == 0) cancel.ThrowIfCancellationRequested();
                    if (actions)
                    {
                        if (count == ids.Length)
                        {
                            Array.Resize(ref ids, count * 2);
                            Array.Resize(ref simpleRows, ids.Length / 64);
                        }
                        bool simple = Twirl(ref p, limit, out int id);
                        if (!simple)
                        {
                            pos = (int)(p - data);
                            simple = ReadGeneral(false, true, count, out id);
                            p = data + pos;
                        }
                        if (simple) simpleRows[count >> 6] |= 1UL << count;
                        ids[count++] = id;
                    }
                    else
                    {
                        if (count == degrees.Length) Array.Resize(ref degrees, count * 2);
                        byte* q = p;
                        int value = 0;
                        while (q < limit && (uint)(*q - '0') <= 9 && q - p < 9)
                            value = value * 10 + *q++ - '0';
                        if (q == p || q == limit || *p == '0' && q - p > 1 ||
                            *q is (byte)'.' or (byte)'e' or (byte)'E')
                        {
                            pos = (int)(p - data);
                            degrees[count++] = Number();
                            p = data + pos;
                        }
                        else { degrees[count++] = value; p = q; }
                    }
                    bool boundary = actions && p - data > Window;
                    p = White(p, limit);
                    if (p == limit) return false;
                    if (*p == ']') { closed = true; finish = offset + (p - data) + 1; return true; }
                    // Only split at proven commas. Replay legacy separators in the serial reader.
                    if (*p != ',') return false;
                    if (boundary || !actions && p - data >= Window)
                    {
                        finish = offset + (p - data) + 1;
                        return true;
                    }
                    p++;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe byte* White(byte* p, byte* limit)
        {
            while (p < limit)
            {
                if (*p == 32 && limit - p >= 8 && IntPtr.Size == 8 && *(ulong*)p == 0x2020202020202020UL)
                    p += 8;
                else if (*p == 32 || *p == 9 || *p == 10 || *p == 13) p++;
                else break;
            }
            return p;
        }

        private static unsafe bool Twirl(ref byte* cursor, byte* limit, out int id)
        {
            id = 0;
            byte* p = cursor;
            if (*p != '{') return false;
            p = White(p + 1, limit);
            if (limit - p < 8 || p[0] != '"' || p[1] != 'f' || p[2] != 'l' || p[3] != 'o' ||
                p[4] != 'o' || p[5] != 'r' || p[6] != '"') return false;
            p = White(p + 7, limit);
            if (p == limit || *p != ':') return false;
            p = White(p + 1, limit);
            if (p == limit || (uint)(*p - '0') > 9) return false;
            bool zero = *p == '0';
            do
            {
                if (id >= 214748364) return false;
                id = id * 10 + *p++ - '0';
            } while (!zero && p < limit && (uint)(*p - '0') <= 9);
            p = White(p, limit);
            if (p == limit || *p != ',') return false;
            p = White(p + 1, limit);
            if (limit - p < 12 || p[0] != '"' || p[1] != 'e' || p[2] != 'v' || p[3] != 'e' ||
                p[4] != 'n' || p[5] != 't' || p[6] != 'T' || p[7] != 'y' || p[8] != 'p' ||
                p[9] != 'e' || p[10] != '"') return false;
            p = White(p + 11, limit);
            if (p == limit || *p != ':') return false;
            p = White(p + 1, limit);
            if (limit - p < 8 || p[0] != '"' || p[1] != 'T' || p[2] != 'w' || p[3] != 'i' ||
                p[4] != 'r' || p[5] != 'l' || p[6] != '"') return false;
            p = White(p + 7, limit);
            if (p == limit || *p != '}') return false;
            cursor = p + 1;
            return true;
        }
    }
}
