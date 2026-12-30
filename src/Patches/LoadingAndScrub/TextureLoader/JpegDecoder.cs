using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Potato;

// Baseline and progressive JPEG, 8 bits, gray or YCbCr with whole or halved chroma, with the exact arithmetic of
// libjpeg-turbo's defaults: slow integer transform, fancy upsampling, rounded color tables. Needs no native library.
// Anything damaged or unusual returns false and stays with the game's decoder.
internal sealed unsafe class JpegDecoder : IDisposable
{
    private const int Batch = 16;
    private static readonly byte[] order = {
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63 };
    private static readonly int[] red = new int[256], blue = new int[256], greenRed = new int[256], greenBlue = new int[256];
    private static readonly ParallelOptions four = new() { MaxDegreeOfParallelism = 4 };

    static JpegDecoder()
    {
        for (int i = 0; i < 256; i++)
        {
            int x = i - 128;
            red[i] = 91881 * x + 32768 >> 16;
            blue[i] = 116130 * x + 32768 >> 16;
            greenRed[i] = -46802 * x;
            greenBlue[i] = -22554 * x + 32768;
        }
    }

    private sealed class Table
    {
        internal const int Peek = 10;
        // Code length << 8 | symbol for codes of up to Peek bits.
        internal readonly ushort[] Fast = new ushort[1 << Peek];
        internal readonly int[] Limit = new int[18], Offset = new int[17];
        internal readonly byte[] Symbols = new byte[256];
    }

    private readonly byte* data;
    private readonly int size, width, height;
    // The whole image, or a window over it that moves down with every batch, whose rows go to the taker from the top.
    private byte* pixels, window;
    private readonly Taker taker;
    internal delegate void Taker(byte* row, int y);
    // Units and their number, 8 to 16 pixels a side: luma has hs x vs blocks in each, chroma one.
    private int hs, vs, components, across, down;
    private readonly int[][] quant = new int[4][];
    private readonly Table[] dc = new Table[4], ac = new Table[4];
    private readonly int[] ids = new int[3], quantOf = new int[3], dcOf = new int[3], acOf = new int[3], last = new int[3];
    private readonly int[][] precision = { new int[64], new int[64], new int[64] };
    private readonly short*[] coefficients = new short*[3];
    private readonly byte*[] planes = new byte*[3];
    private bool progressive, framed;
    private int at, interval, skipBlocks;
    // Bits wait at the top of the word. Padding counts the zeros added after the data ended.
    private ulong bits;
    private int count, padding;

    private JpegDecoder(byte* data, int size, byte* pixels, int width, int height, Taker taker)
    {
        this.taker = taker;
        this.data = data;
        this.size = size;
        this.pixels = pixels;
        this.width = width;
        this.height = height;
    }

    // Writes RGB24, bottom row first, or hands every row to the taker.
    internal static bool Decode(byte* data, int size, IntPtr pixels, int width, int height, Taker taker = null)
    {
        // Narrower images use another upsampler.
        if (width < 5 || height < 1) return false;
        using var decoder = new JpegDecoder(data, size, (byte*)pixels, width, height, taker);
        return decoder.Run();
    }

    public void Dispose()
    {
        for (int i = 0; i < 3; i++)
        {
            Marshal.FreeHGlobal((IntPtr)coefficients[i]);
            Marshal.FreeHGlobal((IntPtr)planes[i]);
        }
        Marshal.FreeHGlobal((IntPtr)window);
    }

    private int Word(int p) => data[p] << 8 | data[p + 1];

    private bool Run()
    {
        if (size < 4 || Word(0) != 0xffd8) return false;
        at = 2;
        bool scanned = false;
        while (at + 4 <= size || scanned && at + 2 <= size)
        {
            if (data[at] != 255) return false;
            int marker = data[at + 1];
            if (marker == 0xd9) return scanned && Finish();
            if (marker is 0xff or 0 or 1 or >= 0xd0 and <= 0xd8) return false;
            if (at + 4 > size) return false;
            int from = at + 4, end = at + 2 + Word(at + 2);
            if (end < from || end > size) return false;
            at = end;
            switch (marker)
            {
                case 0xdb:
                    if (scanned || !Quantizers(from, end)) return false;
                    break;
                case 0xc4:
                    if (!Codes(from, end)) return false;
                    break;
                case 0xdd:
                    if (end - from != 2) return false;
                    interval = Word(from);
                    break;
                case 0xc0: case 0xc2:
                    if (!Frame(from, end, marker == 0xc2)) return false;
                    break;
                case 0xda:
                    if (!framed || !progressive && scanned || !Scan(from, end)) return false;
                    scanned = true;
                    break;
                case 0xfe: case >= 0xe0 and < 0xee: break;
                // Adobe's marker names the color space. 1 is YCbCr.
                case 0xee:
                    if (end - from < 12 || data[from + 11] != 1) return false;
                    break;
                default: return false;
            }
        }
        return false;
    }

    private bool Quantizers(int p, int end)
    {
        while (p < end)
        {
            int kind = data[p++], wide = kind >> 4, slot = kind & 15;
            if (wide > 1 || slot > 3 || end - p < 64 << wide) return false;
            var table = quant[slot] = new int[64];
            for (int i = 0; i < 64; i++, p += 1 + wide) table[order[i]] = wide == 0 ? data[p] : Word(p);
        }
        return true;
    }

    private bool Codes(int p, int end)
    {
        while (p < end)
        {
            if (end - p < 17) return false;
            int kind = data[p++], slot = kind & 15;
            if (kind >> 4 > 1 || slot > 3) return false;
            var table = new Table();
            int total = 0, code = 0;
            for (int i = 0; i < 16; i++) total += data[p + i];
            if (total > 256 || end - p < 16 + total) return false;
            for (int i = 0; i < total; i++) table.Symbols[i] = data[p + 16 + i];
            for (int length = 1, k = 0; length <= 16; length++)
            {
                int n = data[p + length - 1];
                table.Offset[length] = k - code;
                for (int i = 0; i < n; i++, k++, code++)
                    if (length <= Table.Peek)
                    {
                        int first = code << Table.Peek - length;
                        for (int j = 0; j < 1 << Table.Peek - length; j++)
                            if (first + j < 1 << Table.Peek) table.Fast[first + j] = (ushort)(length << 8 | table.Symbols[k]);
                    }
                if (code > 1 << length) return false;
                table.Limit[length] = code << 16 - length;
                code <<= 1;
            }
            table.Limit[17] = int.MaxValue;
            (kind >> 4 == 0 ? dc : ac)[slot] = table;
            p += 16 + total;
        }
        return true;
    }

    private bool Frame(int p, int end, bool several)
    {
        if (framed || end - p is not (9 or 15) || data[p] != 8 || Word(p + 1) != height || Word(p + 3) != width) return false;
        components = data[p + 5];
        if (end - p != 6 + components * 3) return false;
        // The sampling of a single component means nothing.
        (hs, vs) = components == 1 ? (1, 1) : (data[p + 7] >> 4, data[p + 7] & 15);
        if (hs is not (1 or 2) || vs is not (1 or 2)) return false;
        across = (width + hs * 8 - 1) / (hs * 8);
        down = (height + vs * 8 - 1) / (vs * 8);
        for (int i = 0; i < components; i++)
        {
            ids[i] = data[p + 6 + i * 3];
            if (i > 0 && data[p + 7 + i * 3] != 0x11) return false;
            quantOf[i] = data[p + 8 + i * 3];
            if (quantOf[i] > 3) return false;
            for (int k = 0; k < 64; k++) precision[i][k] = -1;
        }
        // Named R, G and B, they may be just that.
        if (components == 3 && (ids[0] == ids[1] || ids[0] == ids[2] || ids[1] == ids[2] || ids[0] == 'R' && ids[1] == 'G' && ids[2] == 'B')) return false;
        progressive = several;
        framed = true;
        if (taker != null) window = (byte*)Marshal.AllocHGlobal((IntPtr)((long)Math.Min(height, Batch * vs * 8 + 1) * width * 3 + 16));
        int rows = progressive ? down : Math.Min(down, Batch);
        for (int i = 0; i < components; i++)
        {
            long length = CoefficientBytes(i, rows);
            if (length <= 0 || length > int.MaxValue) return false;
            coefficients[i] = (short*)Marshal.AllocHGlobal((IntPtr)length);
            new Span<byte>(coefficients[i], (int)length).Clear();
            // One row above the batch is kept for the upsampler.
            planes[i] = (byte*)Marshal.AllocHGlobal((IntPtr)((long)Stride(i) * (1 + Math.Min(down, Batch) * Tall(i))));
        }
        return true;
    }

    private int Blocks(int component) => component == 0 ? hs * vs : 1;
    private long CoefficientBytes(int component, int rows) => (long)across * rows * Blocks(component) * 128;
    private int Stride(int component) => across * 8 * (component == 0 ? hs : 1);
    private int Tall(int component) => 8 * (component == 0 ? vs : 1);
    // Block i of a component in a unit.
    private short* At(int component, int x, int y, int i) => coefficients[component] +
        (component == 0 ? (long)(y * vs + i / hs) * across * hs + x * hs + i % hs : (long)y * across + x) * 64;

    private bool Scan(int p, int end)
    {
        int n = data[p++];
        if (n is < 1 or > 3 || end - p != n * 2 + 3) return false;
        var parts = new int[n];
        for (int i = 0; i < n; i++, p += 2)
        {
            int c = parts[i] = Array.IndexOf(ids, data[p], 0, components);
            if (c < 0 || i > 0 && c <= parts[i - 1]) return false;
            dcOf[c] = data[p + 1] >> 4;
            acOf[c] = data[p + 1] & 15;
            if (dcOf[c] > 3 || acOf[c] > 3 || quant[quantOf[c]] == null) return false;
        }
        int first = data[p], stop = data[p + 1], high = data[p + 2] >> 4, low = data[p + 2] & 15;
        bits = 0;
        count = padding = skipBlocks = 0;
        Array.Clear(last, 0, 3);
        if (!progressive)
        {
            if (n != components || first != 0 || stop != 63 || high != 0 || low != 0) return false;
            for (int c = 0; c < components; c++) if (dc[dcOf[c]] == null || ac[acOf[c]] == null) return false;
            return Baseline();
        }
        if (first > stop || stop > 63 || first == 0 && stop != 0 || first != 0 && n != 1 || low > 13 || high != 0 && high != low + 1) return false;
        foreach (int c in parts)
        {
            if (first == 0 ? high == 0 && dc[dcOf[c]] == null : ac[acOf[c]] == null || precision[c][0] < 0) return false;
            for (int k = first; k <= stop; k++)
            {
                if (precision[c][k] != (high == 0 ? -1 : high)) return false;
                precision[c][k] = low;
            }
        }
        return Progressive(parts, first, stop, high, low);
    }

    private void Fill()
    {
        // Four bytes at once, if none of them is 255, which begins a marker.
        if (count <= 32 && padding == 0 && at + 4 <= size)
        {
            uint word = *(uint*)(data + at);
            if ((~word - 0x01010101 & word & 0x80808080) == 0)
            {
                word = word >> 24 | word >> 8 & 0xff00 | word << 8 & 0xff0000 | word << 24;
                bits |= (ulong)word << 32 - count;
                count += 32;
                at += 4;
                return;
            }
        }
        while (count <= 56)
        {
            int next = 0;
            if (padding == 0 && at < size && (data[at] != 255 || at + 1 < size && data[at + 1] == 0))
            {
                next = data[at];
                at += next == 255 ? 2 : 1;
            }
            else padding += 8;
            bits |= (ulong)next << 56 - count;
            count += 8;
        }
    }

    // All real bits were used, except for less than a byte.
    private bool Clean() => count >= padding && count - padding < 8;

    private bool Restart(ref int left, ref int number)
    {
        if (interval == 0 || left-- > 0) return true;
        left = interval - 1;
        if (!Clean() || at + 2 > size || data[at] != 255 || data[at + 1] != 0xd0 + number) return false;
        number = number + 1 & 7;
        at += 2;
        bits = 0;
        count = padding = skipBlocks = 0;
        Array.Clear(last, 0, 3);
        return true;
    }

    // Leaves at least 16 bits for the value that follows, which has 14 at most. Negative for an invalid code.
    private int Symbol(Table table)
    {
        if (count < 32) Fill();
        int entry = table.Fast[(int)(bits >> 64 - Table.Peek)];
        if (entry != 0)
        {
            bits <<= entry >> 8;
            count -= entry >> 8;
            return entry & 255;
        }
        int code = (int)(bits >> 48), length = 1;
        while (code >= table.Limit[length]) length++;
        if (length > 16) return -1;
        bits <<= length;
        count -= length;
        return table.Symbols[(code >> 16 - length) + table.Offset[length] & 255];
    }

    private int Take(int n)
    {
        int value = (int)(bits >> 64 - n);
        bits <<= n;
        count -= n;
        return value;
    }

    private int Signed(int n)
    {
        int value = Take(n);
        return value < 1 << n - 1 ? value - (1 << n) + 1 : value;
    }

    private bool Bit()
    {
        if (count == 0) Fill();
        bool set = (long)bits < 0;
        bits <<= 1;
        count--;
        return set;
    }

    private bool Baseline()
    {
        int left = interval, number = 0;
        for (int start = 0; start < down; start += Batch)
        {
            int rows = Math.Min(Batch, down - start);
            if (start > 0)
                for (int c = 0; c < components; c++) new Span<byte>(coefficients[c], (int)CoefficientBytes(c, rows)).Clear();
            for (int y = 0; y < rows; y++)
            for (int x = 0; x < across; x++)
            {
                if (!Restart(ref left, ref number)) return false;
                for (int c = 0; c < components; c++)
                    for (int i = 0, n = Blocks(c); i < n; i++)
                        if (!Block(c, At(c, x, y, i))) return false;
            }
            if (count < padding) return false;
            Render(start, rows, start);
        }
        return Clean();
    }

    private bool Block(int component, short* block)
    {
        int n = Symbol(dc[dcOf[component]]);
        if (n is < 0 or > 11) return false;
        if (n > 0) last[component] += Signed(n);
        block[0] = (short)last[component];
        var table = ac[acOf[component]];
        for (int k = 1; k < 64; k++)
        {
            int symbol = Symbol(table);
            if (symbol < 0) return false;
            n = symbol & 15;
            if (n == 0)
            {
                if (symbol != 0xf0) return symbol == 0;
                k += 15;
                if (k > 63) return false;
                continue;
            }
            k += symbol >> 4;
            if (k > 63 || n > 10) return false;
            block[order[k]] = (short)Signed(n);
        }
        return true;
    }

    private bool Progressive(int[] parts, int first, int stop, int high, int low)
    {
        int left = interval, number = 0;
        if (parts.Length > 1)
        {
            for (int y = 0; y < down; y++)
            for (int x = 0; x < across; x++)
            {
                if (!Restart(ref left, ref number)) return false;
                foreach (int c in parts)
                    for (int i = 0, n = Blocks(c); i < n; i++)
                        if (!Constant(c, At(c, x, y, i), high, low)) return false;
            }
            return Clean();
        }
        // A single component leaves out the blocks that only pad the last units.
        int part = parts[0], wide = part == 0 ? (width + 7) / 8 : ((width + hs - 1) / hs + 7) / 8,
            tall = part == 0 ? (height + 7) / 8 : ((height + vs - 1) / vs + 7) / 8;
        for (int y = 0; y < tall; y++)
        for (int x = 0; x < wide; x++)
        {
            if (!Restart(ref left, ref number)) return false;
            short* block = coefficients[part] + ((long)y * across * (part == 0 ? hs : 1) + x) * 64;
            if (!(first == 0 ? Constant(part, block, high, low) : high == 0 ? Early(part, block, first, stop, low) : Refine(part, block, first, stop, low))) return false;
        }
        return Clean() && skipBlocks == 0;
    }

    private bool Constant(int component, short* block, int high, int low)
    {
        if (high != 0)
        {
            if (Bit()) block[0] |= (short)(1 << low);
            return true;
        }
        int n = Symbol(dc[dcOf[component]]);
        if (n is < 0 or > 11) return false;
        if (n > 0) last[component] += Signed(n);
        block[0] = (short)(last[component] << low);
        return true;
    }

    private bool Early(int component, short* block, int k, int stop, int low)
    {
        if (skipBlocks > 0) { skipBlocks--; return true; }
        var table = ac[acOf[component]];
        for (; k <= stop; k++)
        {
            int symbol = Symbol(table);
            if (symbol < 0) return false;
            int run = symbol >> 4, n = symbol & 15;
            if (n == 0)
            {
                if (run < 15)
                {
                    skipBlocks = (1 << run) - 1;
                    if (run > 0) skipBlocks += Take(run);
                    return true;
                }
                k += 15;
                if (k > stop) return false;
                continue;
            }
            k += run;
            if (k > stop || n > 10) return false;
            block[order[k]] = (short)(Signed(n) << low);
        }
        return true;
    }

    private bool Refine(int component, short* block, int k, int stop, int low)
    {
        int plus = 1 << low, minus = -1 << low;
        if (skipBlocks == 0)
        {
            var table = ac[acOf[component]];
            for (; k <= stop; k++)
            {
                int symbol = Symbol(table);
                if (symbol < 0) return false;
                int run = symbol >> 4, n = symbol & 15, value = 0;
                if (n == 0)
                {
                    if (run < 15)
                    {
                        skipBlocks = 1 << run;
                        if (run > 0) skipBlocks += Take(run);
                        break;
                    }
                }
                else
                {
                    if (n != 1) return false;
                    value = Bit() ? plus : minus;
                }
                for (; k <= stop; k++)
                {
                    short* one = block + order[k];
                    if (*one != 0) Correct(one, plus, minus);
                    else if (--run < 0) break;
                }
                if (value == 0) { if (k > stop) return false; }
                else if (k > stop) return false;
                else block[order[k]] = (short)value;
            }
        }
        if (skipBlocks > 0)
        {
            for (; k <= stop; k++)
            {
                short* one = block + order[k];
                if (*one != 0) Correct(one, plus, minus);
            }
            skipBlocks--;
        }
        return true;
    }

    private void Correct(short* one, int plus, int minus)
    {
        if (Bit() && (*one & plus) == 0) *one += (short)(*one >= 0 ? plus : minus);
    }

    private bool Finish()
    {
        if (!progressive) return true;
        // libjpeg smooths images whose last bits never came.
        for (int c = 0; c < components; c++) foreach (int left in precision[c]) if (left != 0) return false;
        for (int start = 0; start < down; start += Batch) Render(start, Math.Min(Batch, down - start), 0);
        return true;
    }

    // Coefficients start at unit row "origin" in memory.
    private void Render(int start, int rows, int origin)
    {
        Each(rows, row =>
        {
            int* work = stackalloc int[64];
            for (int c = 0; c < components; c++)
            {
                int stride = Stride(c), lines = Tall(c) / 8;
                var table = quant[quantOf[c]];
                fixed (int* q = table)
                    for (int line = 0; line < lines; line++)
                    {
                        short* block = coefficients[c] + ((long)(start - origin + row) * lines + line) * (stride / 8) * 64;
                        byte* target = planes[c] + (1 + (row * lines + line) * 8L) * stride;
                        for (int x = 0; x < stride; x += 8, block += 64) Transform(block, q, work, target + x, stride);
                    }
            }
        });
        // The last line of a batch needs the chroma below it, so it waits for the next batch.
        int first = Math.Max(0, start * vs * 8 - 1), end = start + rows == down ? height : (start + rows) * vs * 8 - 1;
        if (taker != null) pixels = window - (height - end) * (long)width * 3;
        Each((end - first + 15) / 16, part =>
        {
            short* sums = stackalloc short[Stride(1) * 2 + 2];
            for (int y = first + part * 16, stop = Math.Min(end, y + 16); y < stop; y++) Line(y, start, sums);
        });
        for (int y = first; taker != null && y < end; y++) taker(pixels + (height - 1 - y) * (long)width * 3, height - 1 - y);
        for (int c = 0; c < components; c++)
        {
            int stride = Stride(c);
            Buffer.MemoryCopy(planes[c] + (long)rows * Tall(c) * stride, planes[c], stride, stride);
        }
    }

    private void Each(int parts, Action<int> body)
    {
        if ((long)width * height < 2 << 20) for (int i = 0; i < parts; i++) body(i);
        else Parallel.For(0, parts, four, body);
    }

    private static void Transform(short* input, int* q, int* work, byte* output, int stride)
    {
        var words = (ulong*)input;
        if ((words[0] & ~0xffffUL | words[1] | words[2] | words[3] | words[4] | words[5] | words[6] | words[7] | words[8] | words[9] |
            words[10] | words[11] | words[12] | words[13] | words[14] | words[15]) == 0)
        {
            ulong flat = Clamp((input[0] * q[0] * 4 + 16 >> 5) + 128) * 0x0101010101010101UL;
            for (int i = 0; i < 8; i++, output += stride) *(ulong*)output = flat;
            return;
        }
        for (int i = 0; i < 8; i++)
        {
            short* s = input + i;
            int* d = work + i;
            var u = (ushort*)s;
            if ((u[8] | u[16] | u[24] | u[32] | u[40] | u[48] | u[56]) == 0)
            {
                d[0] = d[8] = d[16] = d[24] = d[32] = d[40] = d[48] = d[56] = s[0] * q[i] * 4;
                continue;
            }
            int b = s[16] * q[16 + i], c = s[48] * q[48 + i], z = (b + c) * 4433;
            int two = z - c * 15137, three = z + b * 6270;
            b = s[0] * q[i];
            c = s[32] * q[32 + i];
            int zero = b + c << 13, one = b - c << 13;
            int e0 = zero + three + 1024, e3 = zero - three + 1024, e1 = one + two + 1024, e2 = one - two + 1024;
            int t0 = s[56] * q[56 + i], t1 = s[40] * q[40 + i], t2 = s[24] * q[24 + i], t3 = s[8] * q[8 + i];
            int z1 = (t0 + t3) * -7373, z2 = (t1 + t2) * -20995, z3 = t0 + t2, z4 = t1 + t3, z5 = (z3 + z4) * 9633;
            z3 = z3 * -16069 + z5;
            z4 = z4 * -3196 + z5;
            t0 = t0 * 2446 + z1 + z3;
            t1 = t1 * 16819 + z2 + z4;
            t2 = t2 * 25172 + z2 + z3;
            t3 = t3 * 12299 + z1 + z4;
            d[0] = e0 + t3 >> 11; d[56] = e0 - t3 >> 11;
            d[8] = e1 + t2 >> 11; d[48] = e1 - t2 >> 11;
            d[16] = e2 + t1 >> 11; d[40] = e2 - t1 >> 11;
            d[24] = e3 + t0 >> 11; d[32] = e3 - t0 >> 11;
        }
        const int half = (1 << 17) + (128 << 18);
        for (int i = 0; i < 8; i++, work += 8, output += stride)
        {
            if ((work[1] | work[2] | work[3] | work[4] | work[5] | work[6] | work[7]) == 0)
            {
                *(ulong*)output = Clamp((work[0] << 13) + half >> 18) * 0x0101010101010101UL;
                continue;
            }
            int z = (work[2] + work[6]) * 4433, two = z - work[6] * 15137, three = z + work[2] * 6270;
            int zero = work[0] + work[4] << 13, one = work[0] - work[4] << 13;
            int e0 = zero + three + half, e3 = zero - three + half, e1 = one + two + half, e2 = one - two + half;
            int t0 = work[7], t1 = work[5], t2 = work[3], t3 = work[1];
            int z1 = (t0 + t3) * -7373, z2 = (t1 + t2) * -20995, z3 = t0 + t2, z4 = t1 + t3, z5 = (z3 + z4) * 9633;
            z3 = z3 * -16069 + z5;
            z4 = z4 * -3196 + z5;
            t0 = t0 * 2446 + z1 + z3;
            t1 = t1 * 16819 + z2 + z4;
            t2 = t2 * 25172 + z2 + z3;
            t3 = t3 * 12299 + z1 + z4;
            output[0] = Clamp(e0 + t3 >> 18); output[7] = Clamp(e0 - t3 >> 18);
            output[1] = Clamp(e1 + t2 >> 18); output[6] = Clamp(e1 - t2 >> 18);
            output[2] = Clamp(e2 + t1 >> 18); output[5] = Clamp(e2 - t1 >> 18);
            output[3] = Clamp(e3 + t0 >> 18); output[4] = Clamp(e3 - t0 >> 18);
        }
    }

    private static byte Clamp(int value) => (uint)value <= 255 ? (byte)value : value < 0 ? (byte)0 : (byte)255;

    private void Line(int y, int start, short* sums)
    {
        byte* luma = planes[0] + (y - start * vs * 8L + 1) * Stride(0), to = pixels + (long)(height - 1 - y) * width * 3;
        if (components == 1)
        {
            for (int x = 0; x < width; x++, to += 3) to[0] = to[1] = to[2] = luma[x];
            return;
        }
        // Halved chroma is one quarter the farther row or column and three quarters the nearer one. With both halved, the
        // rounding waits for the second step.
        int count = (width + hs - 1) / hs, bottom = (height + vs - 1) / vs - 1, near = y / vs;
        int far = vs == 1 ? near : Math.Min(bottom, Math.Max(0, (y & 1) == 0 ? near - 1 : near + 1)), round = 1 + (y & 1);
        long shift = 1 - start * 8L;
        int stride = Stride(1);
        short* second = sums + stride + 1;
        for (int c = 1; c < 3; c++)
        {
            byte* a = planes[c] + (near + shift) * stride, b = planes[c] + (far + shift) * stride;
            short* sum = c == 1 ? sums : second;
            if (vs == 1) for (int x = 0; x < count; x++) sum[x] = a[x];
            else if (hs == 1) for (int x = 0; x < count; x++) sum[x] = (short)(a[x] * 3 + b[x] + round >> 2);
            else for (int x = 0; x < count; x++) sum[x] = (short)(a[x] * 3 + b[x]);
        }
        fixed (int* r = red, b = blue, gr = greenRed, gb = greenBlue)
        {
            if (hs == 1)
            {
                for (int x = 0; x < width; x++, to += 3)
                {
                    int cb = sums[x], cr = second[x], l = luma[x];
                    to[0] = Clamp(l + r[cr]);
                    to[1] = Clamp(l + (gb[cb] + gr[cr] >> 16));
                    to[2] = Clamp(l + b[cb]);
                }
                return;
            }
            int even = vs == 2 ? 8 : 1, odd = vs == 2 ? 7 : 2, bits = vs * 2;
            for (int x = 0; x < count; x++)
            {
                int u = sums[x], v = second[x], pu = x == 0 ? u : sums[x - 1], pv = x == 0 ? v : second[x - 1];
                int cb = u * 3 + pu + even >> bits, cr = v * 3 + pv + even >> bits, l = luma[x * 2];
                to[0] = Clamp(l + r[cr]);
                to[1] = Clamp(l + (gb[cb] + gr[cr] >> 16));
                to[2] = Clamp(l + b[cb]);
                if (x * 2 + 1 == width) break;
                pu = x == count - 1 ? u : sums[x + 1];
                pv = x == count - 1 ? v : second[x + 1];
                cb = u * 3 + pu + odd >> bits;
                cr = v * 3 + pv + odd >> bits;
                l = luma[x * 2 + 1];
                to[3] = Clamp(l + r[cr]);
                to[4] = Clamp(l + (gb[cb] + gr[cr] >> 16));
                to[5] = Clamp(l + b[cb]);
                to += 6;
            }
        }
    }
}
