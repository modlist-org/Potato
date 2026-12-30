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
        private const int Smallest = 512 << 10, Largest = 4 << 20, Overlap = 16384;
        private int window;
        private long begin, finish;
        private bool closed;
        private int count;
        private int[] ids;
        private ulong[] simpleRows;
        private float[] degrees;
        private static readonly float[] powers = { 1, 1e1f, 1e2f, 1e3f, 1e4f, 1e5f, 1e6f, 1e7f, 1e8f, 1e9f };

        private bool LargeArray() => Environment.ProcessorCount > 1 && file.Length - file.Position + end - pos >= Smallest * 2;

        // A guessed boundary inside a string or nested object cannot match the preceding
        // reader's validated top-level comma. Resume at the last proven offset, serially if nothing was read from it.
        private IEnumerable<Reader> Chunks(bool actions, bool decorations = false)
        {
            long next = file.Position - end + pos, length = file.Length;
            int workers = Math.Min(12, Environment.ProcessorCount);
            var buffers = new byte[workers][];
            // Give every worker a share of a small chart.
            window = (int)Math.Clamp((length - next) / workers + 4096, Smallest, Largest) & ~4095;
            string path = file.Name;
            bool editor = draft.Extensions != null;
            while (next < length)
            {
                long origin = next;
                int n = (int)Math.Min(workers, (length - origin - 1) / window + 1);
                var parts = new Reader[n];
                Parallel.For(0, n, new ParallelOptions { CancellationToken = cancel }, i =>
                {
                    try
                    {
                        long offset = origin + (long)i * window;
                        var local = new ChartDraft();
                        if (editor) local.Extensions = new();
                        var part = new Reader(null, cancel, local, buffers[i] ??= new byte[window + Overlap]) { window = window };
                        using (var stream = Open(path))
                        {
                            stream.Position = offset;
                            part.end = stream.Read(part.buffer, 0, part.buffer.Length);
                        }
                        if (part.Chunk(offset, i == 0, actions, decorations)) parts[i] = part;
                    }
                    catch (Exception ex) when (ex is FormatException or OverflowException or InvalidCastException
                        or ArgumentException or IOException or UnauthorizedAccessException) { }
                });
                for (int i = 0; i < n; i++)
                {
                    var part = parts[i];
                    cancel.ThrowIfCancellationRequested();
                    if (part == null || next != part.begin)
                    {
                        // The parts before this one moved the proven offset. Split again from there.
                        if (i != 0) break;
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

        private bool ParallelRows(bool decoration, ref int ordinal)
        {
            foreach (var part in Chunks(true, decoration))
            {
                int row = 0;
                long shift = draft.Adopt(part.draft);
                if (decoration)
                {
                    int need = draft.Decorations.Count + part.draft.Decorations.Count;
                    if (draft.Decorations.Capacity < need)
                        draft.Decorations.Capacity = Math.Max(need, draft.Decorations.Capacity * 2);
                    foreach (var record in part.draft.Decorations)
                    {
                        var item = record;
                        item.Ordinal = ordinal;
                        item.Offset += shift;
                        draft.Decorations.Add(item);
                        ordinal = checked(ordinal + 1);
                    }
                    if (part.closed) return true;
                    continue;
                }
                var general = part.draft.Actions;
                int needActions = draft.Actions.Count + general.Count;
                if (draft.Actions.Capacity < needActions)
                    draft.Actions.Capacity = Math.Max(needActions, draft.Actions.Capacity * 2);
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
                        item.Offset += shift;
                        draft.Actions.Add(item);
                    }
                    TrackRow(id, simple, ordinal);
                    ordinal = checked(ordinal + 1);
                }
                if (part.closed) return true;
            }
            return !More(']', true);
        }

        private unsafe bool Chunk(long offset, bool first, bool actions, bool decorations)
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
                ids = new int[window / 64];
                simpleRows = new ulong[ids.Length / 64];
            }
            else degrees = new float[window / 12];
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
                        int id = -1;
                        bool simple = !decorations && Twirl(ref p, limit, out id);
                        if (!simple)
                        {
                            pos = (int)(p - data);
                            simple = ReadGeneral(decorations, true, count, out id);
                            if (decorations && id < -1) return false;
                            p = data + pos;
                        }
                        if (simple) simpleRows[count >> 6] |= 1UL << count;
                        ids[count++] = id;
                    }
                    else
                    {
                        if (count == degrees.Length) Array.Resize(ref degrees, count * 2);
                        byte* q = p;
                        bool negative = *p == '-';
                        if (negative) q++;
                        byte* whole = q;
                        int value = 0, scale = 0;
                        while (q < limit && (uint)(*q - '0') <= 9 && q - whole < 9)
                            value = value * 10 + *q++ - '0';
                        bool plain = q != whole && (*whole != '0' || q - whole == 1);
                        if (plain && q < limit && *q == '.')
                        {
                            byte* point = q++;
                            while (q < limit && (uint)(*q - '0') <= 9 && q - whole < 9)
                                value = value * 10 + *q++ - '0';
                            scale = (int)(q - point) - 1;
                            // One division of two exact floats rounds like the parser.
                            plain = scale != 0 && value < 1 << 24;
                        }
                        if (!plain || negative && value == 0 || q == limit || *q is not ((byte)',' or (byte)']' or (byte)' '))
                        {
                            pos = (int)(p - data);
                            degrees[count++] = Number();
                            p = data + pos;
                        }
                        else
                        {
                            float degree = scale == 0 ? value : value / powers[scale];
                            degrees[count++] = negative ? -degree : degree;
                            p = q;
                        }
                    }
                    bool boundary = actions && p - data > window;
                    p = White(p, limit);
                    if (p == limit) return false;
                    if (*p == ']') { closed = true; finish = offset + (p - data) + 1; return true; }
                    // Only split at proven commas. Replay legacy separators in the serial reader.
                    if (*p != ',') return false;
                    if (boundary || !actions && p - data >= window)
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
