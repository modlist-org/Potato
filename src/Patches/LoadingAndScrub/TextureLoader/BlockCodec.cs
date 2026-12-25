using System;

namespace Potato;

// BC3 (DXT5), one byte per pixel instead of four. Alpha has its own eight steps and color four, both between the ends of
// each 4x4 block. Plain integer and float code, so all platforms get the same encoder.
internal static unsafe class BlockCodec
{
    // For every 8-bit value, the two 5 or 6-bit ends whose third step is nearest to it: first << 8 | second.
    private static readonly ushort[] five = Pairs(5), six = Pairs(6);

    private static ushort[] Pairs(int bits)
    {
        var pairs = new ushort[256];
        for (int value = 0; value < 256; value++)
        {
            int least = int.MaxValue;
            for (int a = 0; a < 1 << bits; a++)
                for (int b = 0; b < 1 << bits; b++)
                {
                    int x = Wide(a, bits), y = Wide(b, bits);
                    // Hardware may round a step differently, more so between ends that are far apart.
                    int error = Math.Abs(2 * x + y - 3 * value) * 16 + Math.Abs(x - y);
                    if (error >= least) continue;
                    least = error;
                    pairs[value] = (ushort)(a << 8 | b);
                }
        }
        return pairs;
    }

    private static int Wide(int value, int bits) => value << 8 - bits | value >> 2 * bits - 8;

    // The sides are multiples of 4. step is the pixel size, 3 or 4. Rows [first, last) of blocks.
    internal static void Encode(IntPtr pixels, int width, int step, IntPtr blocks, int first, int last)
    {
        uint* block = stackalloc uint[16];
        int stride = width * step;
        for (int y = first; y < last; y++)
        {
            byte* row = (byte*)pixels + (long)y * 4 * stride;
            ulong* to = (ulong*)((byte*)blocks + (long)y * width * 4);
            for (int x = 0; x < width; x += 4, to += 2)
            {
                byte* from = row + x * step;
                if (step == 4)
                {
                    ulong pair = *(uint*)from * 0x100000001UL;
                    if (((*(ulong*)from ^ pair) | (*(ulong*)(from + 8) ^ pair)
                        | (*(ulong*)(from + stride) ^ pair) | (*(ulong*)(from + stride + 8) ^ pair)
                        | (*(ulong*)(from + 2 * stride) ^ pair) | (*(ulong*)(from + 2 * stride + 8) ^ pair)
                        | (*(ulong*)(from + 3 * stride) ^ pair) | (*(ulong*)(from + 3 * stride + 8) ^ pair)) == 0)
                    {
                        to[0] = (byte)(pair >> 24) * 0x101UL;
                        to[1] = Solid((uint)pair);
                        continue;
                    }
                    for (int i = 0; i < 4; i++)
                    {
                        *(ulong*)(block + i * 4) = *(ulong*)(from + i * stride);
                        *(ulong*)(block + i * 4 + 2) = *(ulong*)(from + i * stride + 8);
                    }
                }
                else
                    for (int i = 0; i < 16; i++)
                    {
                        byte* p = from + (i >> 2) * stride + (i & 3) * 3;
                        block[i] = p[0] | (uint)p[1] << 8 | (uint)p[2] << 16 | 0xff000000;
                    }
                to[0] = Alpha((byte*)block);
                to[1] = Color((byte*)block);
            }
        }
    }

    private static ulong Solid(uint color)
    {
        int r = five[(byte)color], g = six[(byte)(color >> 8)], b = five[(byte)(color >> 16)];
        uint first = (uint)(r >> 8 << 11 | g >> 8 << 5 | b >> 8), second = (uint)((r & 255) << 11 | (g & 255) << 5 | b & 255);
        return first | second << 16 | 0xaaaaaaaa00000000;
    }

    private static ulong Alpha(byte* p)
    {
        int min = 255, max = 0;
        for (int i = 3; i < 64; i += 4)
        {
            if (p[i] < min) min = p[i];
            if (p[i] > max) max = p[i];
        }
        ulong bits = (ulong)(uint)(max | min << 8);
        if (min == max) return bits;
        int span = max - min;
        float scale = 7f / span;
        for (int i = 0; i < 16; i++)
        {
            int k = (int)((max - p[i * 4 + 3]) * scale + .5f);
            // The ends are steps 0 and 1, those between them 2 to 7.
            bits |= (ulong)(uint)(k == 0 ? 0 : k == 7 ? 1 : k + 1) << 16 + i * 3;
        }
        return bits;
    }

    private static ulong Color(byte* p)
    {
        int r = 0, g = 0, b = 0, r0 = 255, g0 = 255, b0 = 255, r1 = 0, g1 = 0, b1 = 0, count = 0;
        byte* end = p + 64;
        for (byte* q = p; q < end; q += 4)
        {
            // The color of a transparent pixel only shows where filtering mixes it with a neighbour.
            if (q[3] == 0) continue;
            int x = q[0], y = q[1], z = q[2];
            count++;
            r += x; g += y; b += z;
            if (x < r0) r0 = x;
            if (x > r1) r1 = x;
            if (y < g0) g0 = y;
            if (y > g1) g1 = y;
            if (z < b0) b0 = z;
            if (z > b1) b1 = z;
        }
        bool hidden = count != 16;
        if (hidden && (count == 0 || r1 - r0 + g1 - g0 + b1 - b0 == 0))
        {
            // One visible color: the other end is free for the transparent pixels.
            int seen = 0, hr = 0, hg = 0, hb = 0;
            for (byte* q = p; q < end; q += 4)
            {
                if (q[3] != 0) { seen = q[0] | q[1] << 8 | q[2] << 16; continue; }
                hr += q[0]; hg += q[1]; hb += q[2];
            }
            int left = 16 - count, back = hr / left | hg / left << 8 | hb / left << 16;
            if (count == 0 || back == seen) return Solid((uint)back);
            uint near = Short(seen & 255, seen >> 8 & 255, seen >> 16), far = Short(back & 255, back >> 8 & 255, back >> 16);
            ulong picks = 0;
            for (int i = 0; i < 16; i++) if (p[i * 4 + 3] == 0) picks |= 1UL << 32 + i * 2;
            return near | far << 16 | picks;
        }
        if (r1 - r0 + g1 - g0 + b1 - b0 == 0) return Solid((uint)(r0 | g0 << 8 | b0 << 16));
        int widest = r1 - r0 >= g1 - g0 ? r1 - r0 >= b1 - b0 ? 0 : 2 : g1 - g0 >= b1 - b0 ? 1 : 2;
        int middle = widest == 0 ? r : widest == 1 ? g : b, cr = 0, cg = 0, cb = 0;
        for (byte* q = p; q < end; q += 4)
        {
            if (q[3] == 0) continue;
            int d = q[widest] * count - middle;
            cr += q[0] * d; cg += q[1] * d; cb += q[2] * d;
        }
        float scale = 1f / (widest == 0 ? cr : widest == 1 ? cg : cb), dr = cr * scale, dg = cg * scale, db = cb * scale;
        float share = 1f / count, mr = r * share, mg = g * share, mb = b * share, zero = mr * dr + mg * dg + mb * db;
        float min = float.MaxValue, max = float.MinValue;
        for (byte* q = p; q < end; q += 4)
        {
            if (q[3] == 0) continue;
            float t = q[0] * dr + q[1] * dg + q[2] * db;
            if (t < min) min = t;
            if (t > max) max = t;
        }
        float length = 1 / (dr * dr + dg * dg + db * db);
        min = (min - zero) * length;
        max = (max - zero) * length;
        uint first = Short(mr + dr * max, mg + dg * max, mb + db * max), second = Short(mr + dr * min, mg + dg * min, mb + db * min);
        if (first == second) return first | second << 16;
        int fr = Wide((int)(first >> 11), 5), fg = Wide((int)(first >> 5 & 63), 6), fb = Wide((int)(first & 31), 5);
        int er = Wide((int)(second >> 11), 5) - fr, eg = Wide((int)(second >> 5 & 63), 6) - fg, eb = Wide((int)(second & 31), 5) - fb;
        scale = 3f / (er * er + eg * eg + eb * eb);
        int start = fr * er + fg * eg + fb * eb;
        ulong steps = 0;
        for (int i = 0; i < 16; i++, p += 4)
        {
            float t = (p[0] * er + p[1] * eg + p[2] * eb - start) * scale;
            // Along the line the steps are 0, 2, 3, 1.
            steps |= (t < .5f ? 0UL : t < 1.5f ? 2UL : t < 2.5f ? 3UL : 1UL) << i * 2;
        }
        return first | second << 16 | steps << 32;
    }

    private static uint Short(float r, float g, float b) =>
        (uint)(Part(r, 31) << 11 | Part(g, 63) << 5 | Part(b, 31));

    private static int Part(float value, int top) => value <= 0 ? 0 : value >= 255 ? top : (int)(value * top / 255 + .5f);
}
