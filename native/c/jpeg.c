#include "potato.h"

// Baseline and progressive JPEG, 8 bits, gray or YCbCr with whole or halved chroma, with the exact arithmetic of
// libjpeg-turbo's defaults: slow integer transform, fancy upsampling, rounded color tables. See JpegDecoder in the mod.
// Anything damaged or unusual returns false and stays with the game's decoder.

static const byte order[64] = {
    0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
    35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63 };

enum { PEEK = 11 };

typedef struct
{
    bool there;
    // Code length << 8 | symbol for codes of up to PEEK bits.
    uint16_t fast[1 << PEEK];
    // The same with the value behind the code, if both fit: value << 16 | zeros before it << 8 | bits of both.
    int32_t whole[1 << PEEK];
    int limit[18], offset[17];
    byte symbols[256];
} codes;

// Bits wait at the top of the word. Those below count are either zero or right. padding counts the zeros added after the
// data ended.
typedef struct
{
    uint64_t bits;
    const byte *at, *end;
    int count, padding;
} reader;

typedef struct
{
    const byte *data;
    int size, width, height;
    byte *pixels;
    packer *pack;
    // Units and their number, 8 to 16 pixels a side: luma has hs x vs blocks in each, chroma one.
    int hs, vs, components, across, down;
    int32_t quant[4][64];
    bool quantized[4];
    codes *dc[4], *ac[4];
    int ids[3], quant_of[3], dc_of[3], ac_of[3], last[3], precision[3][64];
    // Of the whole image, only if it is progressive.
    int16_t *coefficients[3];
    // A row of units, and above it the last line of the one before for the upsampler.
    byte *planes[3], *lines;
    bool progressive, framed;
    int at, interval, skip;
} decoder;

INLINE int word(const byte *p) { return p[0] << 8 | p[1]; }

INLINE void fill(reader *r)
{
    // As much as fits at once, if no byte of the next eight is 255, which begins a marker.
    if (r->padding == 0 && r->end - r->at >= 8)
    {
        uint64_t next = __builtin_bswap64(read64(r->at));
        if (((~next - 0x0101010101010101) & next & 0x8080808080808080) == 0)
        {
            int n = (63 - r->count) >> 3;
            r->bits |= next >> r->count;
            r->count += n * 8;
            r->at += n;
            return;
        }
    }
    while (r->count <= 48)
    {
        uint64_t next = 0;
        if (r->padding == 0 && r->at < r->end && (*r->at != 255 || r->at + 1 < r->end && r->at[1] == 0))
        {
            next = *r->at;
            r->at += next == 255 ? 2 : 1;
        }
        else r->padding += 8;
        r->bits |= next << (56 - r->count);
        r->count += 8;
    }
}

INLINE void drop(reader *r, int n)
{
    r->bits <<= n;
    r->count -= n;
}

// Leaves at least 16 bits for the value that follows, which has 14 at most. Negative for an invalid code.
INLINE int symbol(reader *r, const codes *table)
{
    if (r->count < 32) fill(r);
    int entry = table->fast[r->bits >> (64 - PEEK)];
    if (entry != 0)
    {
        drop(r, entry >> 8);
        return entry & 255;
    }
    int code = (int)(r->bits >> 48), length = 1;
    while (code >= table->limit[length]) length++;
    if (length > 16) return -1;
    drop(r, length);
    return table->symbols[((code >> (16 - length)) + table->offset[length]) & 255];
}

INLINE int take(reader *r, int n)
{
    int value = (int)(r->bits >> (64 - n));
    drop(r, n);
    return value;
}

INLINE int extend(int value, int n) { return value < 1 << (n - 1) ? value - (1 << n) + 1 : value; }

INLINE bool bit(reader *r)
{
    if (r->count == 0) fill(r);
    return take(r, 1);
}

// All real bits were used, except for less than a byte.
INLINE bool clean(const reader *r) { return r->count >= r->padding && r->count - r->padding < 8; }

static bool read_quant(decoder *d, const byte *p, const byte *end)
{
    while (p < end)
    {
        int kind = *p++, wide = kind >> 4, slot = kind & 15;
        if (wide > 1 || slot > 3 || end - p < 64 << wide) return false;
        for (int i = 0; i < 64; i++, p += 1 + wide) d->quant[slot][order[i]] = wide ? word(p) : *p;
        d->quantized[slot] = true;
    }
    return true;
}

static bool read_codes(decoder *d, const byte *p, const byte *end)
{
    while (p < end)
    {
        if (end - p < 17) return false;
        int kind = *p++, slot = kind & 15, total = 0, code = 0;
        if (kind >> 4 > 1 || slot > 3) return false;
        for (int i = 0; i < 16; i++) total += p[i];
        if (total > 256 || end - p < 16 + total) return false;
        codes **place = kind >> 4 == 0 ? &d->dc[slot] : &d->ac[slot], *table = *place ? *place : (*place = malloc(sizeof(codes)));
        if (!table) return false;
        memset(table, 0, sizeof *table);
        memcpy(table->symbols, p + 16, total);
        for (int length = 1, k = 0; length <= 16; length++)
        {
            table->offset[length] = k - code;
            for (int i = 0; i < p[length - 1]; i++, k++, code++)
                for (int j = 0, first = length <= PEEK ? code << (PEEK - length) : 1 << PEEK; j < 1 << max(PEEK - length, 0); j++)
                    if (first + j < 1 << PEEK) table->fast[first + j] = (uint16_t)(length << 8 | table->symbols[k]);
            if (code > 1 << length) return false;
            table->limit[length] = code << (16 - length);
            code <<= 1;
        }
        table->limit[17] = INT32_MAX;
        for (int i = 0; i < 1 << PEEK; i++)
        {
            int length = table->fast[i] >> 8, n = table->fast[i] & 15, left = PEEK - length - n;
            if (length != 0 && n != 0 && left >= 0) table->whole[i] = extend(i >> left & ((1 << n) - 1), n) * 65536 | (table->fast[i] >> 4 & 15) << 8 | (length + n);
        }
        p += 16 + total;
    }
    return true;
}

static int blocks_in(const decoder *d, int c) { return c == 0 ? d->hs * d->vs : 1; }
static int stride_of(const decoder *d, int c) { return d->across * 8 * (c == 0 ? d->hs : 1); }
static int tall_of(const decoder *d, int c) { return 8 * (c == 0 ? d->vs : 1); }

static bool read_frame(decoder *d, const byte *p, const byte *end, bool progressive)
{
    if (d->framed || end - p != 9 && end - p != 15 || p[0] != 8 || word(p + 1) != d->height || word(p + 3) != d->width) return false;
    d->components = p[5];
    if (end - p != 6 + d->components * 3) return false;
    // The sampling of a single component means nothing.
    d->hs = d->components == 1 ? 1 : p[7] >> 4;
    d->vs = d->components == 1 ? 1 : p[7] & 15;
    if (d->hs < 1 || d->hs > 2 || d->vs < 1 || d->vs > 2) return false;
    d->across = (d->width + d->hs * 8 - 1) / (d->hs * 8);
    d->down = (d->height + d->vs * 8 - 1) / (d->vs * 8);
    for (int i = 0; i < d->components; i++)
    {
        d->ids[i] = p[6 + i * 3];
        if (i > 0 && p[7 + i * 3] != 0x11) return false;
        d->quant_of[i] = p[8 + i * 3];
        if (d->quant_of[i] > 3) return false;
        for (int k = 0; k < 64; k++) d->precision[i][k] = -1;
    }
    // Named R, G and B, they may be just that.
    if (d->components == 3 && (d->ids[0] == d->ids[1] || d->ids[0] == d->ids[2] || d->ids[1] == d->ids[2] || d->ids[0] == 'R' && d->ids[1] == 'G' && d->ids[2] == 'B')) return false;
    d->progressive = progressive;
    d->framed = true;
    // Two sums, two channels, and a piece of a row. The vector loops may touch 64 bytes behind each.
    d->lines = malloc(2 * ((size_t)stride_of(d, 0) + 64) * 3 + 256);
    if (!d->lines) return false;
    for (int i = 0; i < d->components; i++)
    {
        d->planes[i] = calloc((size_t)stride_of(d, i) * (1 + tall_of(d, i)) + 64, 1);
        if (progressive) d->coefficients[i] = calloc((size_t)d->across * d->down * blocks_in(d, i), 128);
        if (!d->planes[i] || progressive && !d->coefficients[i]) return false;
    }
    return true;
}

// Eight columns at once: one direction of the transform. extra is added before the shift.
INLINE void turn(i32x8 *v, int extra, int shift)
{
    i32x8 z = (v[2] + v[6]) * 4433, two = z - v[6] * 15137, three = z + v[2] * 6270, zero = (v[0] + v[4]) << 13, one = (v[0] - v[4]) << 13;
    i32x8 e0 = zero + three + extra, e3 = zero - three + extra, e1 = one + two + extra, e2 = one - two + extra;
    i32x8 t0 = v[7], t1 = v[5], t2 = v[3], t3 = v[1], z1 = (t0 + t3) * -7373, z2 = (t1 + t2) * -20995, z3 = t0 + t2, z4 = t1 + t3, z5 = (z3 + z4) * 9633;
    z3 = z3 * -16069 + z5;
    z4 = z4 * -3196 + z5;
    t0 = t0 * 2446 + z1 + z3;
    t1 = t1 * 16819 + z2 + z4;
    t2 = t2 * 25172 + z2 + z3;
    t3 = t3 * 12299 + z1 + z4;
    v[0] = (e0 + t3) >> shift; v[7] = (e0 - t3) >> shift;
    v[1] = (e1 + t2) >> shift; v[6] = (e1 - t2) >> shift;
    v[2] = (e2 + t1) >> shift; v[5] = (e2 - t1) >> shift;
    v[3] = (e3 + t0) >> shift; v[4] = (e3 - t0) >> shift;
}

INLINE void transpose(i32x8 *v)
{
    i32x8 a[8], b[8];
    for (int i = 0; i < 4; i++)
    {
        a[i * 2] = shuffle(v[i], v[i + 4], 0, 8, 1, 9, 2, 10, 3, 11);
        a[i * 2 + 1] = shuffle(v[i], v[i + 4], 4, 12, 5, 13, 6, 14, 7, 15);
    }
    // a: rows 0 and 4, 1 and 5, 2 and 6, 3 and 7, each first the left and then the right half.
    for (int i = 0; i < 2; i++)
    {
        b[i * 4] = shuffle(a[i], a[i + 4], 0, 8, 1, 9, 2, 10, 3, 11);
        b[i * 4 + 1] = shuffle(a[i], a[i + 4], 4, 12, 5, 13, 6, 14, 7, 15);
        b[i * 4 + 2] = shuffle(a[i + 2], a[i + 6], 0, 8, 1, 9, 2, 10, 3, 11);
        b[i * 4 + 3] = shuffle(a[i + 2], a[i + 6], 4, 12, 5, 13, 6, 14, 7, 15);
    }
    for (int i = 0; i < 2; i++)
        for (int k = 0; k < 2; k++)
        {
            v[i * 4 + k * 2] = shuffle(b[i * 4 + k], b[i * 4 + k + 2], 0, 8, 1, 9, 2, 10, 3, 11);
            v[i * 4 + k * 2 + 1] = shuffle(b[i * 4 + k], b[i * 4 + k + 2], 4, 12, 5, 13, 6, 14, 7, 15);
        }
}

static void transform(const int16_t *input, const int32_t *quant, byte *output, int stride)
{
    uint64_t rest = read64(input) & ~0xffffULL;
    for (int i = 4; i < 64; i += 4) rest |= read64(input + i);
    if (rest == 0)
    {
        int flat = ((input[0] * quant[0] * 4 + 16) >> 5) + 128;
        for (int i = 0; i < 8; i++, output += stride) memset(output, max(0, min(255, flat)), 8);
        return;
    }
    i32x8 v[8];
    for (int i = 0; i < 8; i++)
    {
        i16x8 row;
        i32x8 q;
        memcpy(&row, input + i * 8, 16);
        memcpy(&q, quant + i * 8, 32);
        v[i] = convert(row, i32x8) * q;
    }
    turn(v, 1024, 11);
    transpose(v);
    turn(v, (1 << 17) + (128 << 18), 18);
    transpose(v);
    for (int i = 0; i < 8; i++, output += stride)
    {
        u8x8 row = convert(most(least(v[i], (i32x8){ 0 } + 255), (i32x8){ 0 }), u8x8);
        memcpy(output, &row, 8);
    }
}

INLINE i16x8 bytes8(const byte *from) { u8x8 v; memcpy(&v, from, 8); return convert(v, i16x8); }
INLINE i16x8 load16(const int16_t *from) { i16x8 v; memcpy(&v, from, 16); return v; }

// The shifts come last with constants, so there is one copy for each.
INLINE void interpolate(const int16_t *sums, byte *to, int count, int even, int odd, int shift)
{
    for (int x = 0; x < count; x += 8)
    {
        i16x8 near = load16(sums + x) * 3, a = (near + load16(sums + x - 1) + (int16_t)even) >> shift, b = (near + load16(sums + x + 1) + (int16_t)odd) >> shift;
        // The first in the lower byte.
        store(to + x * 2, (u8x16)(a | b << 8));
    }
}

// A row of chroma as wide as the luma.
static const byte *upsample(const decoder *d, int c, int y, int row, int16_t *sums, byte *to)
{
    // Halved chroma is one quarter the farther row or column and three quarters the nearer one. With both halved, the
    // rounding waits for the second step.
    int hs = d->hs, vs = d->vs, count = (d->width + hs - 1) / hs, bottom = (d->height + vs - 1) / vs - 1, near = y / vs;
    int far = vs == 1 ? near : min(bottom, max(0, (y & 1) == 0 ? near - 1 : near + 1)), stride = stride_of(d, 1), shift = 1 - row * 8;
    const byte *a = d->planes[c] + (ptrdiff_t)(near + shift) * stride, *b = d->planes[c] + (ptrdiff_t)(far + shift) * stride;
    if (hs == 1 && vs == 1) return a;
    if (hs == 1)
    {
        for (int x = 0, round = 1 + (y & 1); x < count; x++) to[x] = (byte)((a[x] * 3 + b[x] + round) >> 2);
        return to;
    }
    if (vs == 1) for (int x = 0; x < count; x++) sums[x] = a[x];
    else for (int x = 0; x < count; x++) sums[x] = (int16_t)(a[x] * 3 + b[x]);
    sums[-1] = sums[0];
    sums[count] = sums[count - 1];
    if (vs == 1) interpolate(sums, to, count, 1, 2, 2);
    else interpolate(sums, to, count, 8, 7, 4);
    return to;
}

// a * m + b * n in 1/65536, rounded.
INLINE i16x8 scaled(i16x8 a, i16x8 b, int m, int n)
{
    i16x8 by = { m, n, m, n, m, n, m, n };
    i32x4 one = (pairs(shuffle(a, b, 0, 8, 1, 9, 2, 10, 3, 11), by) + 32768) >> 16, two = (pairs(shuffle(a, b, 4, 12, 5, 13, 6, 14, 7, 15), by) + 32768) >> 16;
#if defined(__x86_64__)
    return (i16x8)_mm_packs_epi32((__m128i)one, (__m128i)two);
#else
    return convert(shuffle(one, two, 0, 1, 2, 3, 4, 5, 6, 7), i16x8);
#endif
}

INLINE u8x16 squeezed(i16x8 a, i16x8 b)
{
#if defined(__x86_64__)
    return (u8x16)_mm_packus_epi16((__m128i)a, (__m128i)b);
#else
    return convert(most(least(shuffle(a, b, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15), (i16x16){ 0 } + 255), (i16x16){ 0 }), u8x16);
#endif
}

// Sixteen pixels as RGBA.
INLINE void colors(const byte *luma, const byte *cb, const byte *cr, u8x16 *to)
{
    i16x8 r[2], g[2], b[2];
    for (int i = 0; i < 2; i++)
    {
        // The factors 1.402, -0.71414, -0.34414 and 1.772 less whole numbers so that they fit 16 bits.
        i16x8 l = bytes8(luma + i * 8), u = bytes8(cb + i * 8) - 128, v = bytes8(cr + i * 8) - 128;
        r[i] = l + v + scaled(v, v, 26345, 0);
        g[i] = l - v + scaled(u, v, -22554, 18734);
        b[i] = l + u + u + scaled(u, u, -14942, 0);
    }
    u8x16 reds = squeezed(r[0], r[1]), greens = squeezed(g[0], g[1]), blues = squeezed(b[0], b[1]), full = reds | 255;
    u8x16 rg = shuffle(reds, greens, 0, 16, 1, 17, 2, 18, 3, 19, 4, 20, 5, 21, 6, 22, 7, 23), ba = shuffle(blues, full, 0, 16, 1, 17, 2, 18, 3, 19, 4, 20, 5, 21, 6, 22, 7, 23),
        rh = shuffle(reds, greens, 8, 24, 9, 25, 10, 26, 11, 27, 12, 28, 13, 29, 14, 30, 15, 31), bh = shuffle(blues, full, 8, 24, 9, 25, 10, 26, 11, 27, 12, 28, 13, 29, 14, 30, 15, 31);
    to[0] = shuffle(rg, ba, 0, 1, 16, 17, 2, 3, 18, 19, 4, 5, 20, 21, 6, 7, 22, 23);
    to[1] = shuffle(rg, ba, 8, 9, 24, 25, 10, 11, 26, 27, 12, 13, 28, 29, 14, 15, 30, 31);
    to[2] = shuffle(rh, bh, 0, 1, 16, 17, 2, 3, 18, 19, 4, 5, 20, 21, 6, 7, 22, 23);
    to[3] = shuffle(rh, bh, 8, 9, 24, 25, 10, 11, 26, 27, 12, 13, 28, 29, 14, 15, 30, 31);
}

INLINE void put(const u8x16 *from, byte *to, int step)
{
    // 12 bytes of each count. The last ones stay inside.
    for (int i = 0; i < 4; i++)
        if (step == 4) store(to + i * 16, from[i]);
        else
        {
            u8x16 v = shuffle(from[i], from[i], 0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 3, 7, 11, 15);
            memcpy(to + i * 12, &v, i < 3 ? 16 : 12);
        }
}

static void line(decoder *d, int y, int row)
{
    size_t part = (size_t)stride_of(d, 0) + 64;
    const byte *luma = d->planes[0] + (ptrdiff_t)(y - row * d->vs * 8 + 1) * stride_of(d, 0), *cb = d->lines, *cr = d->lines;
    if (d->components == 1) memset(d->lines, 128, part);
    else
    {
        int16_t *sums = (int16_t *)(d->lines + part * 2) + 8;
        cb = upsample(d, 1, y, row, sums, d->lines);
        cr = upsample(d, 2, y, row, sums, d->lines + part);
    }
    y = d->height - 1 - y;
    int step = d->pack ? 4 : 3, x = 0;
    byte *to = d->pack ? packer_place(d->pack, y) : d->pixels + (ptrdiff_t)y * d->width * 3;
    u8x16 four[4];
    for (; x <= d->width - 16; x += 16)
    {
        colors(luma + x, cb + x, cr + x, four);
        put(four, to + x * step, step);
    }
    if (x < d->width)
    {
        byte rest[64];
        colors(luma + x, cb + x, cr + x, four);
        put(four, rest, step);
        memcpy(to + x * step, rest, (size_t)(d->width - x) * step);
    }
    if (d->pack) packer_done(d->pack, y);
}

// The planes hold a row of units. Its last line needs the chroma below it, so it waits for the next row.
static void render(decoder *d, int row)
{
    int tall = d->vs * 8, end = row == d->down - 1 ? d->height : (row + 1) * tall - 1;
    for (int y = max(0, row * tall - 1); y < end; y++) line(d, y, row);
    for (int c = 0; c < d->components; c++) memcpy(d->planes[c], d->planes[c] + (ptrdiff_t)tall_of(d, c) * stride_of(d, c), stride_of(d, c));
}

INLINE bool restart(decoder *d, reader *r, int *left, int *number)
{
    if (d->interval == 0 || (*left)-- > 0) return true;
    *left = d->interval - 1;
    if (!clean(r) || r->end - r->at < 2 || r->at[0] != 255 || r->at[1] != 0xd0 + *number) return false;
    *number = (*number + 1) & 7;
    *r = (reader){ .at = r->at + 2, .end = r->end };
    d->skip = 0;
    memset(d->last, 0, sizeof d->last);
    return true;
}

INLINE bool block(reader *r, const codes *dc, const codes *ac, int *last, int16_t *to)
{
    int n = symbol(r, dc);
    if (n < 0 || n > 11) return false;
    if (n > 0) *last += extend(take(r, n), n);
    to[0] = (int16_t)*last;
    for (int k = 1; k < 64; k++)
    {
        if (r->count < 32) fill(r);
        int whole = ac->whole[r->bits >> (64 - PEEK)];
        if (whole != 0)
        {
            drop(r, whole & 255);
            k += whole >> 8 & 255;
            if (k > 63) return false;
            to[order[k]] = (int16_t)(whole >> 16);
            continue;
        }
        int s = symbol(r, ac);
        if (s < 0) return false;
        n = s & 15;
        if (n == 0)
        {
            if (s != 0xf0) return s == 0;
            k += 15;
            if (k > 63) return false;
            continue;
        }
        k += s >> 4;
        if (k > 63 || n > 10) return false;
        to[order[k]] = (int16_t)extend(take(r, n), n);
    }
    return true;
}

static bool baseline(decoder *d)
{
    int left = d->interval, number = 0;
    reader r = { .at = d->data + d->at, .end = d->data + d->size };
    for (int y = 0; y < d->down; y++)
    {
        for (int x = 0; x < d->across; x++)
        {
            if (!restart(d, &r, &left, &number)) return false;
            for (int c = 0; c < d->components; c++)
            {
                const codes *dc = d->dc[d->dc_of[c]], *ac = d->ac[d->ac_of[c]];
                int stride = stride_of(d, c), hs = c == 0 ? d->hs : 1, last = d->last[c];
                for (int i = 0, n = blocks_in(d, c); i < n; i++)
                {
                    int16_t values[64] __attribute__((aligned(32))) = { 0 };
                    if (!block(&r, dc, ac, &last, values)) return false;
                    transform(values, d->quant[d->quant_of[c]], d->planes[c] + (1 + i / hs * 8) * (ptrdiff_t)stride + (x * hs + i % hs) * 8, stride);
                }
                d->last[c] = last;
            }
        }
        if (r.count < r.padding) return false;
        render(d, y);
    }
    d->at = (int)(r.at - d->data);
    return clean(&r);
}

static bool constant(decoder *d, reader *r, int c, int16_t *to, int high, int low)
{
    if (high != 0)
    {
        if (bit(r)) to[0] |= (int16_t)(1 << low);
        return true;
    }
    int n = symbol(r, d->dc[d->dc_of[c]]);
    if (n < 0 || n > 11) return false;
    if (n > 0) d->last[c] += extend(take(r, n), n);
    to[0] = (int16_t)(d->last[c] << low);
    return true;
}

INLINE bool early(decoder *d, reader *r, const codes *table, int16_t *to, int k, int stop, int low)
{
    if (d->skip > 0)
    {
        d->skip--;
        return true;
    }
    for (; k <= stop; k++)
    {
        int s = symbol(r, table);
        if (s < 0) return false;
        int run = s >> 4, n = s & 15;
        if (n == 0)
        {
            if (run < 15)
            {
                d->skip = (1 << run) - 1;
                if (run > 0) d->skip += take(r, run);
                return true;
            }
            k += 15;
            if (k > stop) return false;
            continue;
        }
        k += run;
        if (k > stop || n > 10) return false;
        to[order[k]] = (int16_t)(extend(take(r, n), n) << low);
    }
    return true;
}

INLINE void correct(reader *r, int16_t *one, int plus, int minus)
{
    if (bit(r) && (*one & plus) == 0) *one += (int16_t)(*one >= 0 ? plus : minus);
}

INLINE bool refine(decoder *d, reader *r, const codes *table, int16_t *to, int k, int stop, int low)
{
    int plus = 1 << low, minus = -(1 << low);
    if (d->skip == 0)
        for (; k <= stop; k++)
        {
            int s = symbol(r, table);
            if (s < 0) return false;
            int run = s >> 4, n = s & 15, value = 0;
            if (n == 0)
            {
                if (run < 15)
                {
                    d->skip = 1 << run;
                    if (run > 0) d->skip += take(r, run);
                    break;
                }
            }
            else
            {
                if (n != 1) return false;
                value = bit(r) ? plus : minus;
            }
            for (; k <= stop; k++)
            {
                int16_t *one = to + order[k];
                if (*one != 0) correct(r, one, plus, minus);
                else if (--run < 0) break;
            }
            if (k > stop) return false;
            if (value != 0) to[order[k]] = (int16_t)value;
        }
    if (d->skip > 0)
    {
        for (; k <= stop; k++) if (to[order[k]] != 0) correct(r, to + order[k], plus, minus);
        d->skip--;
    }
    return true;
}

// Block i of a component in a unit.
static int16_t *place(const decoder *d, int c, int x, int y, int i)
{
    return d->coefficients[c] + (c == 0 ? (ptrdiff_t)(y * d->vs + i / d->hs) * d->across * d->hs + x * d->hs + i % d->hs : (ptrdiff_t)y * d->across + x) * 64;
}

static bool pass(decoder *d, const int *parts, int several, int first, int stop, int high, int low)
{
    int left = d->interval, number = 0;
    reader r = { .at = d->data + d->at, .end = d->data + d->size };
    if (several > 1)
    {
        for (int y = 0; y < d->down; y++)
            for (int x = 0; x < d->across; x++)
            {
                if (!restart(d, &r, &left, &number)) return false;
                for (int j = 0; j < several; j++)
                    for (int i = 0, n = blocks_in(d, parts[j]); i < n; i++)
                        if (!constant(d, &r, parts[j], place(d, parts[j], x, y, i), high, low)) return false;
            }
        d->at = (int)(r.at - d->data);
        return clean(&r);
    }
    // A single component leaves out the blocks that only pad the last units.
    int c = parts[0], hs = c == 0 ? 1 : d->hs, vs = c == 0 ? 1 : d->vs, wide = ((d->width + hs - 1) / hs + 7) / 8, tall = ((d->height + vs - 1) / vs + 7) / 8;
    const codes *table = d->ac[d->ac_of[c]];
    for (int y = 0; y < tall; y++)
    {
        int16_t *to = d->coefficients[c] + (ptrdiff_t)y * (stride_of(d, c) / 8) * 64;
        for (int x = 0; x < wide; x++, to += 64)
            if (!restart(d, &r, &left, &number) ||
                !(first == 0 ? constant(d, &r, c, to, high, low) : high == 0 ? early(d, &r, table, to, first, stop, low) : refine(d, &r, table, to, first, stop, low))) return false;
    }
    d->at = (int)(r.at - d->data);
    return clean(&r) && d->skip == 0;
}

static bool scan(decoder *d, const byte *p, const byte *end)
{
    int n = p < end ? *p++ : 0, parts[3];
    if (n < 1 || n > 3 || end - p != n * 2 + 3) return false;
    for (int i = 0; i < n; i++, p += 2)
    {
        int c = 0;
        while (c < d->components && d->ids[c] != p[0]) c++;
        if (c == d->components || i > 0 && c <= parts[i - 1]) return false;
        parts[i] = c;
        d->dc_of[c] = p[1] >> 4;
        d->ac_of[c] = p[1] & 15;
        if (d->dc_of[c] > 3 || d->ac_of[c] > 3 || !d->quantized[d->quant_of[c]]) return false;
    }
    int first = p[0], stop = p[1], high = p[2] >> 4, low = p[2] & 15;
    d->skip = 0;
    memset(d->last, 0, sizeof d->last);
    if (!d->progressive)
    {
        if (n != d->components || first != 0 || stop != 63 || high != 0 || low != 0) return false;
        for (int c = 0; c < n; c++) if (!d->dc[d->dc_of[c]] || !d->ac[d->ac_of[c]]) return false;
        return baseline(d);
    }
    if (first > stop || stop > 63 || first == 0 && stop != 0 || first != 0 && n != 1 || low > 13 || high != 0 && high != low + 1) return false;
    for (int i = 0; i < n; i++)
    {
        int c = parts[i];
        if (first == 0 ? high == 0 && !d->dc[d->dc_of[c]] : !d->ac[d->ac_of[c]] || d->precision[c][0] < 0) return false;
        for (int k = first; k <= stop; k++)
        {
            if (d->precision[c][k] != (high == 0 ? -1 : high)) return false;
            d->precision[c][k] = low;
        }
    }
    return pass(d, parts, n, first, stop, high, low);
}

static bool finish(decoder *d)
{
    if (!d->progressive) return true;
    // libjpeg smooths images whose last bits never came.
    for (int c = 0; c < d->components; c++) for (int k = 0; k < 64; k++) if (d->precision[c][k] != 0) return false;
    for (int y = 0; y < d->down; y++)
    {
        for (int c = 0; c < d->components; c++)
        {
            int stride = stride_of(d, c), rows = tall_of(d, c) / 8;
            const int16_t *from = d->coefficients[c] + (ptrdiff_t)y * rows * stride * 8;
            for (int i = 0; i < rows * stride / 8; i++, from += 64)
                transform(from, d->quant[d->quant_of[c]], d->planes[c] + (1 + i / (stride / 8) * 8) * (ptrdiff_t)stride + i % (stride / 8) * 8, stride);
        }
        render(d, y);
    }
    return true;
}

static bool run(decoder *d)
{
    const byte *data = d->data;
    int size = d->size;
    if (size < 4 || word(data) != 0xffd8) return false;
    d->at = 2;
    bool scanned = false;
    while (d->at + 4 <= size || scanned && d->at + 2 <= size)
    {
        if (data[d->at] != 255) return false;
        int marker = data[d->at + 1];
        if (marker == 0xd9) return scanned && finish(d);
        if (marker == 0xff || marker <= 1 || marker >= 0xd0 && marker <= 0xd8 || d->at + 4 > size) return false;
        const byte *from = data + d->at + 4, *end = data + d->at + 2 + word(data + d->at + 2);
        if (end < from || end > data + size) return false;
        d->at = (int)(end - data);
        if (marker == 0xdb) { if (scanned || !read_quant(d, from, end)) return false; }
        else if (marker == 0xc4) { if (!read_codes(d, from, end)) return false; }
        else if (marker == 0xdd)
        {
            if (end - from != 2) return false;
            d->interval = word(from);
        }
        else if (marker == 0xc0 || marker == 0xc2) { if (!read_frame(d, from, end, marker == 0xc2)) return false; }
        else if (marker == 0xda)
        {
            if (!d->framed || !d->progressive && scanned || !scan(d, from, end)) return false;
            scanned = true;
        }
        // Adobe's marker names the color space. 1 is YCbCr.
        else if (marker == 0xee) { if (end - from < 12 || from[11] != 1) return false; }
        else if (marker != 0xfe && (marker < 0xe0 || marker > 0xee)) return false;
    }
    return false;
}

bool jpeg_decode(const byte *file, int length, int width, int height, int step, byte *pixels, int wide, int high)
{
    // Narrower images use another upsampler.
    if (step < 0 || step > 3 && step >> 2 != 2 || width < 5 || width > 16384 || height < 1 || height > 16384) return false;
    decoder *d = calloc(1, sizeof *d);
    if (!d) return false;
    d->data = file;
    d->size = length;
    d->width = width;
    d->height = height;
    d->pixels = pixels;
    d->pack = step != 3 ? packer_new(width, height, wide, high, step, pixels) : NULL;
    bool good = (step == 3 || d->pack) && run(d);
    packer_free(d->pack);
    for (int i = 0; i < 4; i++)
    {
        free(d->dc[i]);
        free(d->ac[i]);
    }
    for (int i = 0; i < 3; i++)
    {
        free(d->coefficients[i]);
        free(d->planes[i]);
    }
    free(d->lines);
    free(d);
    return good;
}
