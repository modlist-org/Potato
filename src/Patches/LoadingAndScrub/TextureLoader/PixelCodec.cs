using System;

namespace Potato;

// The LZ4 block format, searched one pixel at a time. Decoding is mostly long copies, so it stays fast under Mono on
// every platform without a native library.
internal static unsafe class PixelCodec
{
    private const int HashBits = 13;

    internal static int Bound(int size) => size + size / 255 + 16;

    // Never expands past Bound(size). step is the pixel size, 3 or 4.
    internal static int Pack(byte* source, int size, int step, byte* target)
    {
        int* table = stackalloc int[1 << HashBits];
        for (int i = 0; i < 1 << HashBits; i++) table[i] = -1;
        byte* output = target;
        int anchor = 0, at = 0, misses = 0;
        // The format reserves the last 12 bytes for the closing literals.
        int searchEnd = size - 12, matchEnd = size - 5;
        while (at < searchEnd)
        {
            uint value = *(uint*)(source + at);
            int slot = (int)(value * 2654435761u >> 32 - HashBits);
            int from = table[slot];
            table[slot] = at;
            if (from < 0 || at - from > 65535 || *(uint*)(source + from) != value)
            {
                at += step * (1 + (misses++ >> 5));
                continue;
            }
            misses = 0;
            int length = 4;
            while (at + length + 8 <= matchEnd && *(ulong*)(source + from + length) == *(ulong*)(source + at + length)) length += 8;
            while (at + length < matchEnd && source[from + length] == source[at + length]) length++;
            byte* token = output++;
            int literals = at - anchor;
            Length(token, 4, literals, ref output);
            Buffer.MemoryCopy(source + anchor, output, literals, literals);
            output += literals;
            *output++ = (byte)(at - from);
            *output++ = (byte)(at - from >> 8);
            Length(token, 0, length - 4, ref output);
            at += length;
            anchor = at;
            // Stay on a pixel boundary, or later matches are missed.
            if (at % step != 0) at += step - at % step;
        }
        int rest = size - anchor;
        byte* last = output++;
        Length(last, 4, rest, ref output);
        Buffer.MemoryCopy(source + anchor, output, rest, rest);
        return (int)(output + rest - target);
    }

    private static void Length(byte* token, int shift, int value, ref byte* output)
    {
        if (shift == 4) *token = 0;
        *token |= (byte)(Math.Min(value, 15) << shift);
        if (value < 15) return;
        for (value -= 15; value >= 255; value -= 255) *output++ = 255;
        *output++ = (byte)value;
    }

    // Every length and distance is checked: the file may be damaged.
    internal static bool Unpack(byte* source, int packed, byte* target, int size)
    {
        byte* end = source + packed, output = target, limit = target + size;
        // Far enough from both ends for the longest short sequence, which is most of them. Copies may write past its end.
        byte* safe = end - 32, room = limit - 64;
        while (source < end)
        {
            int token = *source++;
            int count = token >> 4, match = token & 15;
            if (count != 15 && source < safe && output < room)
            {
                if (count != 0)
                {
                    ((ulong*)output)[0] = ((ulong*)source)[0];
                    ((ulong*)output)[1] = ((ulong*)source)[1];
                    source += count;
                    output += count;
                }
                int back = *(ushort*)source;
                byte* old = output - back;
                if (match != 15 && back >= 8 && old >= target)
                {
                    source += 2;
                    ((ulong*)output)[0] = ((ulong*)old)[0];
                    ((ulong*)output)[1] = ((ulong*)old)[1];
                    *(uint*)(output + 16) = *(uint*)(old + 16);
                    output += match + 4;
                    continue;
                }
                // The general code below takes the match.
                count = 0;
            }
            if (count == 15 && !Length(ref source, end, ref count)) return false;
            if (count > end - source || count > limit - output) return false;
            if (count <= 16 && end - source >= 16 && limit - output >= 16)
            {
                ((ulong*)output)[0] = ((ulong*)source)[0];
                ((ulong*)output)[1] = ((ulong*)source)[1];
            }
            else Buffer.MemoryCopy(source, output, count, count);
            source += count;
            output += count;
            if (source == end) return output == limit;
            if (end - source < 2) return false;
            int distance = source[0] | source[1] << 8;
            source += 2;
            if (distance == 0 || distance > output - target) return false;
            count = token & 15;
            if (count == 15 && !Length(ref source, end, ref count)) return false;
            count += 4;
            if (count > limit - output) return false;
            byte* from = output - distance;
            if (count <= 64 && distance >= 8 && limit - output >= count + 8)
            {
                for (int i = 0; i < count; i += 8) *(ulong*)(output + i) = *(ulong*)(from + i);
                output += count;
                continue;
            }
            // A short distance repeats. Double what is already written.
            for (byte* stop = output + count; output < stop;)
            {
                int n = (int)Math.Min(output - from, stop - output);
                if (n < 16) for (int i = 0; i < n; i++) output[i] = from[i];
                else Buffer.MemoryCopy(from, output, n, n);
                output += n;
            }
        }
        return false;
    }

    private static bool Length(ref byte* source, byte* end, ref int count)
    {
        int next;
        do
        {
            if (source == end || count > int.MaxValue - 255) return false;
            count += next = *source++;
        } while (next == 255);
        return true;
    }

    internal static ulong Checksum(byte* source, int size)
    {
        ulong a = 0x9e3779b97f4a7c15, b = (ulong)size;
        int i = 0;
        for (; i <= size - 16; i += 16)
        {
            a = (a ^ *(ulong*)(source + i)) * 0x9fb21c651e98df25;
            b = (b ^ *(ulong*)(source + i + 8)) * 0xc2b2ae3d27d4eb4f;
            a ^= a >> 32;
            b ^= b >> 29;
        }
        for (; i < size; i++) a = (a ^ source[i]) * 0x100000001b3;
        a ^= b * 0x9e3779b97f4a7c15;
        return a ^ a >> 31;
    }
}
