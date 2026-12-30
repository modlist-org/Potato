#include "potato.h"

// BlockCodec.Encode with vectors. Every float operation is the one there, in the same order, so the blocks are the same bit
// for bit. See BlockCodec for what the steps mean.

// For every 8-bit value, the two 5 or 6-bit ends whose third step is nearest to it: first << 8 | second.
static uint16_t five[256], six[256];

INLINE int spread(int value, int bits) { return value << (8 - bits) | value >> (2 * bits - 8); }

static void ends(uint16_t *to, int bits)
{
    for (int value = 0; value < 256; value++)
    {
        int smallest = INT32_MAX;
        for (int a = 0; a < 1 << bits; a++)
            for (int b = 0; b < 1 << bits; b++)
            {
                int x = spread(a, bits), y = spread(b, bits);
                int error = abs(2 * x + y - 3 * value) * 16 + abs(x - y);
                if (error >= smallest) continue;
                smallest = error;
                to[value] = (uint16_t)(a << 8 | b);
            }
    }
}

// When the library is loaded.
__attribute__((constructor)) static void prepare(void)
{
    ends(five, 5);
    ends(six, 6);
}

static uint64_t solid(uint32_t color)
{
    int r = five[color & 255], g = six[color >> 8 & 255], b = five[color >> 16 & 255];
    uint32_t first = r >> 8 << 11 | g >> 8 << 5 | b >> 8, second = (r & 255) << 11 | (g & 255) << 5 | (b & 255);
    return (first | second << 16) | 0xaaaaaaaa00000000;
}

INLINE int part(float value, int top) { return value <= 0 ? 0 : value >= 255 ? top : (int)(value * top / 255 + .5f); }
INLINE uint32_t narrow(float r, float g, float b) { return part(r, 31) << 11 | part(g, 63) << 5 | part(b, 31); }

INLINE f32x4 all(float v) { return (f32x4){ v, v, v, v }; }
INLINE i16x8 low(u8x16 v) { return convert(shuffle(v, v, 0, 1, 2, 3, 4, 5, 6, 7), i16x8); }
INLINE i16x8 high(u8x16 v) { return convert(shuffle(v, v, 8, 9, 10, 11, 12, 13, 14, 15), i16x8); }
INLINE f32x4 floats(i16x8 v) { return convert(convert(shuffle(v, v, 0, 1, 2, 3), i32x4), f32x4); }
INLINE f32x4 upper(i16x8 v) { return convert(convert(shuffle(v, v, 4, 5, 6, 7), i32x4), f32x4); }

INLINE int sum(u8x16 v)
{
#if defined(__x86_64__)
    __m128i halves = _mm_sad_epu8((__m128i)v, _mm_setzero_si128());
    return _mm_cvtsi128_si32(halves) + _mm_extract_epi16(halves, 4);
#else
    return __builtin_reduce_add(convert(v, i16x16));
#endif
}

INLINE u8x16 bytes(i32x4 a, i32x4 b, i32x4 c, i32x4 d)
{
#if defined(__x86_64__)
    return (u8x16)_mm_packs_epi16(_mm_packs_epi32((__m128i)a, (__m128i)b), _mm_packs_epi32((__m128i)c, (__m128i)d));
#else
    return convert(shuffle(convert(shuffle(a, b, 0, 1, 2, 3, 4, 5, 6, 7), i16x8), convert(shuffle(c, d, 0, 1, 2, 3, 4, 5, 6, 7), i16x8),
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15), u8x16);
#endif
}

INLINE uint64_t alpha(const u32x4 *p, int lowest, int highest)
{
    uint64_t bits = (uint32_t)(highest | lowest << 8);
    if (lowest == highest) return bits;
    i32x4 k[4];
    for (int i = 0; i < 4; i++) k[i] = convert(convert(highest - (i32x4)(p[i] >> 24), f32x4) * all(7.f / (highest - lowest)) + all(.5f), i32x4);
    // The ends are steps 0 and 1, those between them 2 to 7.
    u8x16 steps = (bytes(k[0], k[1], k[2], k[3]) + 1) & 7;
    steps ^= (u8x16)(steps < 2) & 1;
    for (int i = 0; i < 2; i++)
    {
        uint64_t x = read64((byte *)&steps + i * 8);
        x = (x | x >> 5) & 0x003f003f003f003f;
        x = (x | x >> 10) & 0x00000fff00000fff;
        bits |= ((x | x >> 20) & 0xffffff) << (16 + i * 24);
    }
    return bits;
}

INLINE uint32_t finish(uint32_t first, uint32_t second, int *start, int *er, int *eg, int *eb)
{
    int fr = spread(first >> 11, 5), fg = spread(first >> 5 & 63, 6), fb = spread(first & 31, 5);
    *er = spread(second >> 11, 5) - fr;
    *eg = spread(second >> 5 & 63, 6) - fg;
    *eb = spread(second & 31, 5) - fb;
    *start = fr * *er + fg * *eg + fb * *eb;
    return *er * *er + *eg * *eg + *eb * *eb;
}

// The least and the most of every channel.
INLINE uint32_t bottom(u32x4 a, u32x4 b, u32x4 c, u32x4 d)
{
    u32x4 v = (u32x4)least(least((u8x16)a, (u8x16)b), least((u8x16)c, (u8x16)d));
    v = (u32x4)least((u8x16)v, (u8x16)shuffle(v, v, 2, 3, 0, 1));
    return ((u32x4)least((u8x16)v, (u8x16)shuffle(v, v, 1, 0, 3, 2)))[0];
}

INLINE uint32_t top(u32x4 a, u32x4 b, u32x4 c, u32x4 d)
{
    u32x4 v = (u32x4)most(most((u8x16)a, (u8x16)b), most((u8x16)c, (u8x16)d));
    v = (u32x4)most((u8x16)v, (u8x16)shuffle(v, v, 2, 3, 0, 1));
    return ((u32x4)most((u8x16)v, (u8x16)shuffle(v, v, 1, 0, 3, 2)))[0];
}

INLINE f32x4 choose(i32x4 mask, f32x4 a, float b) { return (f32x4)((mask & (i32x4)a) | (~mask & (i32x4)all(b))); }

// At least one channel has two values. Only the pixels that show, count of them, decide the two ends. lowest and highest
// are those of these pixels.
INLINE uint64_t line(const u32x4 *p, uint32_t lowest, uint32_t highest, int count)
{
    // Sixteen reds, greens and blues.
    u32x4 q[4];
    for (int i = 0; i < 4; i++) q[i] = (u32x4)shuffle((u8x16)p[i], (u8x16)p[i], 0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15);
    u32x4 ab = shuffle(q[0], q[1], 0, 4, 1, 5), cd = shuffle(q[2], q[3], 0, 4, 1, 5);
    u8x16 reds = (u8x16)shuffle(ab, cd, 0, 1, 4, 5), greens = (u8x16)shuffle(ab, cd, 2, 3, 6, 7),
        blues = (u8x16)shuffle(shuffle(q[0], q[1], 2, 6, 3, 7), shuffle(q[2], q[3], 2, 6, 3, 7), 0, 1, 4, 5);
    u8x16 seen = (u8x16)((u8x16)shuffle(shuffle(q[0], q[1], 2, 6, 3, 7), shuffle(q[2], q[3], 2, 6, 3, 7), 2, 3, 6, 7) != 0);
    if (count == 16) seen = ~(u8x16){ 0 };
    u8x16 rs = reds & seen, gs = greens & seen, bs = blues & seen;
    int r = sum(rs), g = sum(gs), b = sum(bs);
    int dr = (int)(highest & 255) - (int)(lowest & 255), dg = (int)(highest >> 8 & 255) - (int)(lowest >> 8 & 255), db = (int)(highest >> 16 & 255) - (int)(lowest >> 16 & 255);
    int widest = dr >= dg ? dr >= db ? 0 : 2 : dg >= db ? 1 : 2;
    u8x16 wide = widest == 0 ? reds : widest == 1 ? greens : blues;
    int16_t middle = (int16_t)(widest == 0 ? r : widest == 1 ? g : b);
    i16x8 rl = low(reds), rh = high(reds), gl = low(greens), gh = high(greens), bl = low(blues), bh = high(blues), dl = low(wide) * (int16_t)count - middle, dh = high(wide) * (int16_t)count - middle;
    int cr = total(pairs(low(rs), dl) + pairs(high(rs), dh)), cg = total(pairs(low(gs), dl) + pairs(high(gs), dh)), cb = total(pairs(low(bs), dl) + pairs(high(bs), dh));
    float scale = 1.f / (widest == 0 ? cr : widest == 1 ? cg : cb), x = cr * scale, y = cg * scale, z = cb * scale;
    float share = 1.f / count, mr = r * share, mg = g * share, mb = b * share, zero = mr * x + mg * y + mb * z;
    f32x4 xs = all(x), ys = all(y), zs = all(z);
    f32x4 e = floats(rl) * xs + floats(gl) * ys + floats(bl) * zs, f = upper(rl) * xs + upper(gl) * ys + upper(bl) * zs,
        h = floats(rh) * xs + floats(gh) * ys + floats(bh) * zs, k = upper(rh) * xs + upper(gh) * ys + upper(bh) * zs;
    f32x4 under, over;
    if (count == 16)
    {
        under = least(least(e, f), least(h, k));
        over = most(most(e, f), most(h, k));
    }
    else
    {
        i32x4 m[4];
        for (int i = 0; i < 4; i++) m[i] = (i32x4)(p[i] >> 24 != 0);
        const float far = 3.40282347e38f;
        under = least(least(choose(m[0], e, far), choose(m[1], f, far)), least(choose(m[2], h, far), choose(m[3], k, far)));
        over = most(most(choose(m[0], e, -far), choose(m[1], f, -far)), most(choose(m[2], h, -far), choose(m[3], k, -far)));
    }
    under = least(under, shuffle(under, under, 2, 3, 0, 1));
    over = most(over, shuffle(over, over, 2, 3, 0, 1));
    float from = under[0] < under[1] ? under[0] : under[1], to = over[0] > over[1] ? over[0] : over[1], length = 1 / (x * x + y * y + z * z);
    from = (from - zero) * length;
    to = (to - zero) * length;
    uint32_t first = narrow(mr + x * to, mg + y * to, mb + z * to), second = narrow(mr + x * from, mg + y * from, mb + z * from);
    if (first == second) return first | second << 16;
    int start, er, eg, eb;
    f32x4 by = all(3.f / (int)finish(first, second, &start, &er, &eg, &eb));
    i16x8 rg = { er, eg, er, eg, er, eg, er, eg }, bo = { eb, 0, eb, 0, eb, 0, eb, 0 }, none = { 0 };
    i32x4 steps[4] = {
        pairs(shuffle(rl, gl, 0, 8, 1, 9, 2, 10, 3, 11), rg) + pairs(shuffle(bl, none, 0, 8, 1, 9, 2, 10, 3, 11), bo),
        pairs(shuffle(rl, gl, 4, 12, 5, 13, 6, 14, 7, 15), rg) + pairs(shuffle(bl, none, 4, 12, 5, 13, 6, 14, 7, 15), bo),
        pairs(shuffle(rh, gh, 0, 8, 1, 9, 2, 10, 3, 11), rg) + pairs(shuffle(bh, none, 0, 8, 1, 9, 2, 10, 3, 11), bo),
        pairs(shuffle(rh, gh, 4, 12, 5, 13, 6, 14, 7, 15), rg) + pairs(shuffle(bh, none, 4, 12, 5, 13, 6, 14, 7, 15), bo) };
    for (int i = 0; i < 4; i++)
    {
        // Along the line the steps are 0, 2, 3, 1.
        f32x4 at = convert(steps[i] - start, f32x4) * by;
        steps[i] = (((at >= all(.5f)) ^ (at >= all(2.5f))) & 2) | ((at >= all(1.5f)) & 1);
    }
    u8x16 picks = bytes(steps[0], steps[1], steps[2], steps[3]);
    uint64_t bits = 0;
    for (int i = 0; i < 2; i++)
    {
        uint64_t v = read64((byte *)&picks + i * 8);
        v = (v | v >> 6) & 0x000f000f000f000f;
        v = (v | v >> 12) & 0x000000ff000000ff;
        bits |= ((v | v >> 24) & 0xffff) << (32 + i * 16);
    }
    return (first | second << 16) | bits;
}

// Some pixels are transparent. Their colors only show where filtering mixes them with a neighbour.
static uint64_t hidden(const u32x4 *p, uint32_t highest)
{
    if (highest >> 24 == 0)
    {
        uint32_t back = 0;
        for (int c = 0; c < 3; c++)
        {
            int all = 0;
            for (int i = 0; i < 4; i++) all += sum((u8x16)(p[i] >> (c * 8) & 255));
            back |= (uint32_t)(all / 16) << (c * 8);
        }
        return solid(back);
    }
    u32x4 seen[4], show = { 0 };
    for (int i = 0; i < 4; i++)
    {
        seen[i] = (u32x4)(p[i] >> 24 != 0);
        show -= seen[i];
    }
    int count = total((i32x4)show);
    uint32_t lowest = bottom(p[0] | ~seen[0], p[1] | ~seen[1], p[2] | ~seen[2], p[3] | ~seen[3]);
    highest = top(p[0] & seen[0], p[1] & seen[1], p[2] & seen[2], p[3] & seen[3]);
    if (((lowest ^ highest) & 0xffffff) != 0) return line(p, lowest, highest, count);
    // One visible color: the other end is free for the transparent pixels.
    const byte *from = (const byte *)p;
    int hr = 0, hg = 0, hb = 0, left = 16 - count, r = lowest & 255, g = lowest >> 8 & 255, b = lowest >> 16 & 255;
    uint64_t picks = 0;
    for (int i = 0; i < 16; i++)
    {
        const byte *q = from + i * 4;
        if (q[3] != 0) continue;
        hr += q[0]; hg += q[1]; hb += q[2];
        picks |= 1ULL << (32 + i * 2);
    }
    int back = hr / left | hg / left << 8 | hb / left << 16;
    if (back == (int)(lowest & 0xffffff)) return solid(back);
    return (narrow(r, g, b) | narrow(back & 255, back >> 8 & 255, back >> 16) << 16) | picks;
}

void blocks_row(const byte *rows, ptrdiff_t stride, int width, byte *to)
{
    for (int x = 0; x < width; x += 4, to += 16)
    {
        const byte *from = rows + x * 4;
        u32x4 p[4];
        for (int i = 0; i < 4; i++) p[i] = (u32x4)load(from + i * stride);
        u32x4 one = shuffle(p[0], p[0], 0, 0, 0, 0), other = (p[0] ^ one) | (p[1] ^ one) | (p[2] ^ one) | (p[3] ^ one);
        uint64_t two[2];
        uint32_t color = one[0];
        if ((((uint64_t *)&other)[0] | ((uint64_t *)&other)[1]) == 0)
        {
            two[0] = (color >> 24) * 0x101ULL;
            two[1] = solid(color);
            memcpy(to, two, 16);
            continue;
        }
        uint32_t lowest = bottom(p[0], p[1], p[2], p[3]), highest = top(p[0], p[1], p[2], p[3]);
        two[0] = alpha(p, lowest >> 24, highest >> 24);
        two[1] = ((lowest ^ highest) & 0xffffff) == 0 ? solid(lowest) : lowest >> 24 != 0 ? line(p, lowest, highest, 16) : hidden(p, highest);
        memcpy(to, two, 16);
    }
}

void widen(const byte *from, byte *to, int width)
{
    int x = 0;
    // Each step reads 16 bytes and uses 12.
    for (; x <= width - 6; x += 4)
    {
        u8x16 v = load(from + x * 3), full = (u8x16)(u32x4){ 0xff000000, 0xff000000, 0xff000000, 0xff000000 };
        store(to + x * 4, shuffle(v, full, 0, 1, 2, 19, 3, 4, 5, 19, 6, 7, 8, 19, 9, 10, 11, 19));
    }
    for (; x < width; x++)
    {
        memcpy(to + x * 4, from + x * 3, 3);
        to[x * 4 + 3] = 255;
    }
}

// Rows [first, last) of blocks of a whole image with 3 or 4 bytes per pixel.
API int potato_blocks(const byte *pixels, int width, int step, byte *blocks, int first, int last, int bc7)
{
    byte *band = step == 4 ? NULL : malloc((size_t)width * 16 + 16);
    if (step != 4 && !band) return 0;
    for (int y = first; y < last; y++)
    {
        const byte *rows = pixels + (ptrdiff_t)y * 4 * width * step;
        for (int i = 0; band && i < 4; i++) widen(rows + (ptrdiff_t)i * width * 3, band + (ptrdiff_t)i * width * 4, width);
        (bc7 ? bc7_row : blocks_row)(band ? band : rows, width * 4, width, blocks + (ptrdiff_t)y * width * 4);
    }
    free(band);
    return 1;
}
