#include "potato.h"

// BC7 after the encoder of Aether: one line through the colors of a block with sixteen steps (mode 6), or one with four
// steps and a channel of its own (mode 5). As large as BC3 and closer to the image. A block of one color is exact, and
// alpha stays exact where a pixel is opaque or empty.

// Red beside green and blue beside alpha, four pixels each.
typedef struct { i16x8 rg[4], ba[4]; } square;
typedef struct { i32x4 at[4]; } steps;

// For every value, the 7-bit ends whose second of four steps is that value.
static byte near[256], far[256];

INLINE int seven(int c) { return c << 1 | c >> 6; }

__attribute__((constructor)) static void prepare(void)
{
    for (int value = 0; value < 256; value++)
    {
        int smallest = INT32_MAX;
        for (int a = 0; a < 128; a++)
            for (int b = 0; b < 128; b++)
            {
                int x = seven(a), y = seven(b), error = abs((43 * x + 21 * y + 32 >> 6) - value) * 1024 + abs(x - y);
                if (error >= smallest) continue;
                smallest = error;
                near[value] = (byte)a;
                far[value] = (byte)b;
            }
    }
}

INLINE f32x4 every(float v) { return (f32x4){ v, v, v, v }; }
INLINE i16x8 both(int a, int b) { return (i16x8)((u32x4){ 0 } + ((uint32_t)a & 0xffff | (uint32_t)b << 16)); }
INLINE int round_to(float v, int top) { return v <= 0 ? 0 : v >= top ? top : (int)(v + .5f); }

INLINE i32x4 clamp(i32x4 v, int top)
{
    i32x4 zero = { 0 }, full = zero + top;
    return least(most(v, zero), full);
}

// The nearest of the steps 0 to top between two colors for every pixel, and the weight of the second color of 64.
INLINE i32x4 nearest(i16x8 rg, i16x8 ba, i16x8 drg, i16x8 dba, int start, f32x4 by, int top)
{
    return clamp(convert(convert(pairs(rg, drg) + pairs(ba, dba) - start, f32x4) * by + every(.5f), i32x4), top);
}

INLINE i16x8 weights(i32x4 at, int top)
{
    i16x8 two = (i16x8)(at | at << 16);
    return (two * (int16_t)(top == 15 ? 273 : 1365) + 32) >> 6;
}

INLINE f32x4 scale(const int *a, const int *b, int top)
{
    int length = 0;
    for (int c = 0; c < 4; c++) length += (b[c] - a[c]) * (b[c] - a[c]);
    return every(length == 0 ? 0 : (float)top / length);
}

INLINE int origin(const int *a, const int *b)
{
    int start = 0;
    for (int c = 0; c < 4; c++) start += a[c] * (b[c] - a[c]);
    return start;
}

// The squared error of the block with these ends. edge: a wrong alpha of an opaque or empty pixel counts more than any color.
INLINE int measure(const square *s, const int *a, const int *b, int top, bool edge, steps *to)
{
    i16x8 drg = both(b[0] - a[0], b[1] - a[1]), dba = both(b[2] - a[2], b[3] - a[3]);
    i16x8 arg = both(a[0] * 64 + 32, a[1] * 64 + 32), aba = both(a[2] * 64 + 32, a[3] * 64 + 32);
    f32x4 by = scale(a, b, top);
    int start = origin(a, b);
    i32x4 error = { 0 };
    for (int i = 0; i < 4; i++)
    {
        i32x4 at = nearest(s->rg[i], s->ba[i], drg, dba, start, by, top);
        i16x8 w = weights(at, top);
        i16x8 x = s->rg[i] - ((arg + w * drg) >> 6), y = s->ba[i] - ((aba + w * dba) >> 6);
        error += pairs(x, x) + pairs(y, y);
        if (edge)
        {
            i32x4 alpha = (i32x4)s->ba[i] >> 16;
            error += ((alpha == 0) | (alpha == 255)) & (((i32x4)y >> 16) != 0) & 65536;
        }
        to->at[i] = at;
    }
    return total(error);
}

// The ends of the line that fits the pixels best.
static void fit(const square *s, int top, float *from, float *to)
{
    i32x4 sums[2] = { { 0 }, { 0 } };
    i16x8 one = both(1, 0), two = both(0, 1);
    int sum[4];
    for (int i = 0; i < 4; i++) { sums[0] += pairs(s->rg[i], one) + (pairs(s->rg[i], two) << 16); sums[1] += pairs(s->ba[i], one) + (pairs(s->ba[i], two) << 16); }
    for (int i = 0; i < 2; i++)
    {
        uint32_t v = (uint32_t)total(sums[i]);
        sum[i * 2] = v & 0xffff;
        sum[i * 2 + 1] = v >> 16;
    }
    // Sixteen times the distance from the mean.
    i16x8 mrg = both(sum[0], sum[1]), mba = both(sum[2], sum[3]), x[4], y[4];
    i32x4 rr = { 0 }, rg = rr, gg = rr, bb = rr, ba = rr, aa = rr, br = rr, bg = rr, ar = rr, ag = rr;
    for (int i = 0; i < 4; i++)
    {
        x[i] = s->rg[i] * 16 - mrg;
        y[i] = s->ba[i] * 16 - mba;
        i16x8 r = x[i] & both(-1, 0), g = (i16x8)((u32x4)x[i] >> 16), b = y[i] & both(-1, 0), a = (i16x8)((u32x4)y[i] >> 16);
        rr += pairs(r, r); rg += pairs(r, g); gg += pairs(g, g); br += pairs(b, r); bg += pairs(b, g);
        bb += pairs(b, b); ar += pairs(a, r); ag += pairs(a, g); ba += pairs(b, a); aa += pairs(a, a);
    }
    float m[4][4];
    m[0][0] = total(rr); m[1][1] = total(gg); m[2][2] = total(bb); m[3][3] = total(aa);
    m[0][1] = m[1][0] = total(rg); m[0][2] = m[2][0] = total(br); m[0][3] = m[3][0] = total(ar);
    m[1][2] = m[2][1] = total(bg); m[1][3] = m[3][1] = total(ag); m[2][3] = m[3][2] = total(ba);
    f32x4 rows[4];
    int widest = 0;
    for (int c = 0; c < 4; c++)
    {
        memcpy(&rows[c], m[c], 16);
        if (m[c][c] > m[widest][widest]) widest = c;
    }
    f32x4 axis = rows[widest];
    for (int i = 0;; i++)
    {
        float most_of = 0;
        for (int c = 0; c < 4; c++) { float v = axis[c] < 0 ? -axis[c] : axis[c]; if (v > most_of) most_of = v; }
        if (most_of == 0) break;
        axis *= every(1.f / most_of);
        if (i == 4) break;
        axis = rows[0] * every(axis[0]) + rows[1] * every(axis[1]) + rows[2] * every(axis[2]) + rows[3] * every(axis[3]);
    }
    int by[4];
    float length = 0;
    for (int c = 0; c < 4; c++)
    {
        by[c] = (int)(axis[c] * 512.f + (axis[c] < 0 ? -.5f : .5f));
        length += (float)by[c] * by[c];
    }
    i32x4 low = { INT32_MAX, INT32_MAX, INT32_MAX, INT32_MAX }, high = ~low;
    for (int i = 0; i < 4; i++)
    {
        i32x4 t = pairs(x[i], both(by[0], by[1])) + pairs(y[i], both(by[2], by[3]));
        low = least(low, t);
        high = most(high, t);
    }
    int first = min(min(low[0], low[1]), min(low[2], low[3])), last = max(max(high[0], high[1]), max(high[2], high[3]));
    float unit = length == 0 ? 0 : 1.f / (16.f * length);
    for (int c = 0; c < 4; c++)
    {
        from[c] = sum[c] / 16.f + by[c] * (first * unit);
        to[c] = sum[c] / 16.f + by[c] * (last * unit);
    }
    // Twice the ends with the least error for the steps that the pixels take.
    for (int round = 0; round < 2; round++)
    {
        int a[4], b[4];
        for (int c = 0; c < 4; c++) { a[c] = round_to(from[c], 255); b[c] = round_to(to[c], 255); }
        i16x8 drg = both(b[0] - a[0], b[1] - a[1]), dba = both(b[2] - a[2], b[3] - a[3]), srg = { 0 }, sba = { 0 };
        f32x4 near_by = scale(a, b, top);
        int start = origin(a, b);
        i32x4 squares = { 0 }, plain = { 0 };
        for (int i = 0; i < 4; i++)
        {
            i16x8 w = weights(nearest(s->rg[i], s->ba[i], drg, dba, start, near_by, top), top), one_of = w & both(-1, 0);
            squares += pairs(one_of, one_of);
            plain += (i32x4)one_of;
            // Four products of at most 255 * 64 fit 16 bits without a sign.
            srg += w * s->rg[i];
            sba += w * s->ba[i];
        }
        float ww = total(squares), w = total(plain), vw = 64 * w - ww, vv = 65536 - 128 * w + ww, det = vv * ww - vw * vw;
        if (det < 4096) break;
        det = 64.f / det;
        i32x4 low_half = { 0xffff, 0xffff, 0xffff, 0xffff };
        int second[4] = { total((i32x4)srg & low_half), total((i32x4)((u32x4)srg >> 16)), total((i32x4)sba & low_half), total((i32x4)((u32x4)sba >> 16)) };
        for (int c = 0; c < 4; c++)
        {
            float q = second[c], p = 64.f * sum[c] - q;
            from[c] = (p * ww - q * vw) * det;
            to[c] = (q * vv - p * vw) * det;
        }
    }
}

INLINE uint64_t gather(const steps *s, int bits)
{
    uint64_t all = 0;
    for (int i = 0; i < 16; i++) all |= (uint64_t)s->at[i >> 2][i & 3] << (i * bits);
    return all;
}

// Mode 6: 7 bits for each end of each channel, one more shared by the channels of an end, 4 bits for a pixel.
static int whole(const square *s, uint32_t lowest, uint32_t highest, uint64_t *block)
{
    float from[4], to[4];
    fit(s, 15, from, to);
    int clear = lowest >> 24, full = highest >> 24, best = INT32_MAX;
    bool opaque = clear == 255, edge = !opaque && (clear == 0 || full == 255);
    if (edge)
    {
        float *bottom = from[3] <= to[3] ? from : to, *top = from[3] <= to[3] ? to : from;
        if (clear == 0) bottom[3] = 0;
        if (full == 255) top[3] = 255;
    }
    int ends[2][4], odd[2];
    steps picks;
    for (int pair = opaque ? 3 : 0; pair < 4 && best != 0; pair++)
    {
        int p = pair & 1, q = pair >> 1, x[4], y[4], a[4], b[4];
        for (int c = 0; c < 4; c++)
        {
            x[c] = round_to((from[c] - p) * .5f, 127);
            y[c] = round_to((to[c] - q) * .5f, 127);
            a[c] = x[c] << 1 | p;
            b[c] = y[c] << 1 | q;
        }
        steps now;
        int error = measure(s, a, b, 15, edge, &now);
        if (error >= best) continue;
        best = error;
        picks = now;
        memcpy(ends[0], x, sizeof x);
        memcpy(ends[1], y, sizeof y);
        odd[0] = p;
        odd[1] = q;
    }
    // The highest bit of the first pixel is not stored.
    int first = picks.at[0][0] >> 3;
    for (int i = 0; first && i < 4; i++) picks.at[i] = 15 - picks.at[i];
    block[0] = 64 | (uint64_t)odd[first] << 63;
    for (int c = 0; c < 4; c++) block[0] |= (uint64_t)ends[first][c] << (7 + c * 14) | (uint64_t)ends[!first][c] << (14 + c * 14);
    uint64_t all = gather(&picks, 4);
    block[1] = odd[!first] | (all & 7) << 1 | (all & ~15ULL);
    return best;
}

// Mode 5: 7 bits for red, green and blue, 8 for alpha, and 2 bits for a pixel for each. turn: the channel that trades places
// with alpha, from 1. Nothing changes unless the error is below limit.
static int apart(const square *s, int turn, int limit, uint64_t *block)
{
    square rest;
    int lone[16], least_of = 255, most_of = 0;
    i32x4 low_half = { 0xffff, 0xffff, 0xffff, 0xffff }, single[4];
    for (int i = 0; i < 4; i++)
    {
        i32x4 r = (i32x4)s->rg[i] & low_half, g = (i32x4)s->rg[i] >> 16, b = (i32x4)s->ba[i] & low_half, a = (i32x4)s->ba[i] >> 16;
        single[i] = turn == 1 ? r : turn == 2 ? g : turn == 3 ? b : a;
        if (turn == 1) r = a;
        if (turn == 2) g = a;
        if (turn == 3) b = a;
        rest.rg[i] = (i16x8)(r | g << 16);
        rest.ba[i] = (i16x8)b;
    }
    memcpy(lone, single, sizeof lone);
    for (int i = 0; i < 16; i++) { least_of = min(least_of, lone[i]); most_of = max(most_of, lone[i]); }
    int error = 0, wide = most_of - least_of;
    uint64_t mine = 0;
    for (int i = 0; i < 16 && wide != 0; i++)
    {
        int at = ((lone[i] - least_of) * 6 + wide) / (2 * wide), w = (at * 1365 + 32) >> 6, off = lone[i] - (((64 - w) * least_of + w * most_of + 32) >> 6);
        error += off * off;
        mine |= (uint64_t)at << (i * 2);
    }
    if (error >= limit) return limit;
    float from[4], to[4];
    fit(&rest, 3, from, to);
    int x[4] = { 0 }, y[4] = { 0 }, a[4] = { 0 }, b[4] = { 0 };
    for (int c = 0; c < 3; c++)
    {
        x[c] = round_to(from[c] * (127.f / 255.f), 127);
        y[c] = round_to(to[c] * (127.f / 255.f), 127);
        a[c] = seven(x[c]);
        b[c] = seven(y[c]);
    }
    steps picks;
    error += measure(&rest, a, b, 3, false, &picks);
    if (error >= limit) return limit;
    uint64_t colors = gather(&picks, 2);
    int turned = colors >> 1 & 1, swapped = mine >> 1 & 1;
    if (turned) colors ^= 0xffffffff;
    if (swapped) mine ^= 0xffffffff;
    int *start = turned ? y : x, *end = turned ? x : y;
    block[0] = 32 | (uint64_t)turn << 6 | (uint64_t)(swapped ? most_of : least_of) << 50 | (uint64_t)(swapped ? least_of : most_of) << 58;
    for (int c = 0; c < 3; c++) block[0] |= (uint64_t)start[c] << (8 + c * 14) | (uint64_t)end[c] << (15 + c * 14);
    block[1] = (uint64_t)(swapped ? least_of : most_of) >> 6 | (colors & 1) << 2 | (colors & ~3ULL) << 1 | (mine & 1) << 33 | (mine & ~3ULL) << 32;
    return error;
}

static void solid(uint32_t color, uint64_t *block)
{
    block[0] = 32 | (uint64_t)(color >> 24) << 50 | (uint64_t)(color >> 24) << 58;
    for (int c = 0; c < 3; c++)
    {
        int value = color >> (c * 8) & 255;
        block[0] |= (uint64_t)near[value] << (8 + c * 14) | (uint64_t)far[value] << (15 + c * 14);
    }
    // The first step beside the first end, for every pixel.
    block[1] = (uint64_t)(color >> 24) >> 6 | 1 << 2 | (uint64_t)0x55555554 << 1;
}

// Some pixels are empty. Their colors only show where filtering mixes them with a neighbour, so they take one that costs
// the others nothing: their own beside a single color, else the mean of the pixels that show.
static void fill(uint32_t *p)
{
    int count = 0, seen[3] = { 0 }, hidden[3] = { 0 };
    uint32_t color = 0;
    bool plain = true;
    for (int i = 0; i < 16; i++)
    {
        bool shows = p[i] >> 24 != 0;
        for (int c = 0; c < 3; c++) (shows ? seen : hidden)[c] += p[i] >> (c * 8) & 255;
        if (!shows) continue;
        if (count++ == 0) color = p[i];
        else plain &= p[i] == color;
    }
    int *from = plain ? hidden : seen, share = plain ? 16 - count : count;
    uint32_t back = 0;
    for (int c = 0; c < 3; c++) back |= (uint32_t)(from[c] / share) << (c * 8);
    for (int i = 0; i < 16; i++) if (p[i] >> 24 == 0) p[i] = back;
}

void bc7_row(const byte *rows, ptrdiff_t stride, int width, byte *to)
{
    for (int x = 0; x < width; x += 4, to += 16)
    {
        u32x4 p[4];
        for (int i = 0; i < 4; i++) p[i] = (u32x4)load(rows + x * 4 + i * stride);
        u8x16 low = least(least((u8x16)p[0], (u8x16)p[1]), least((u8x16)p[2], (u8x16)p[3])), high = most(most((u8x16)p[0], (u8x16)p[1]), most((u8x16)p[2], (u8x16)p[3]));
        low = least(low, (u8x16)shuffle((u32x4)low, (u32x4)low, 2, 3, 0, 1));
        low = least(low, (u8x16)shuffle((u32x4)low, (u32x4)low, 1, 0, 3, 2));
        high = most(high, (u8x16)shuffle((u32x4)high, (u32x4)high, 2, 3, 0, 1));
        high = most(high, (u8x16)shuffle((u32x4)high, (u32x4)high, 1, 0, 3, 2));
        uint32_t lowest = ((u32x4)low)[0], highest = ((u32x4)high)[0];
        uint64_t block[2];
        if (lowest >> 24 == 0 && lowest != highest)
        {
            fill((uint32_t *)p);
            if (highest >> 24 == 0) lowest = highest = p[0][0];
        }
        if (lowest == highest)
        {
            solid(lowest, block);
            memcpy(to, block, 16);
            continue;
        }
        square s;
        for (int i = 0; i < 4; i++)
        {
            s.rg[i] = (i16x8)(p[i] & 255 | (p[i] & 0xff00) << 8);
            s.ba[i] = (i16x8)(p[i] >> 16 & 255 | (p[i] >> 24) << 16);
        }
        int error = whole(&s, lowest, highest, block);
        if (lowest >> 24 != highest >> 24)
        {
            if (error > 96) apart(&s, 0, error, block);
        }
        else if (error > 0 && error <= 16) apart(&s, 0, error, block);
        else if (error > 600)
            for (int turn = 1; turn <= 3 && error > 256; turn++) error = apart(&s, turn, error, block);
        memcpy(to, block, 16);
    }
}
