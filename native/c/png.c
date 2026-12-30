#include "potato.h"

// Reads a PNG with up to 8 bits per channel in a few hundred kilobytes: some rows are inflated, unfiltered and stored at
// once, bottom row first, or go to BC3 four at a time. Anything damaged returns false.

// How many bytes of rows are inflated at a time. With the window they fit the second level cache of any processor.
enum { BATCH = 128 << 10 };

// How the bytes of a row become pixels.
typedef struct
{
    int color, depth, bits, colors;
    uint32_t palette[256];
    // The rows before them stay, because the stream may repeat them.
    byte *memory, *rows;
    inflater *stream;
} form;

// The bytes of a row.
static int stride_of(const form *f, int width) { return (width * f->bits + 7) / 8; }

INLINE u8x16 pixel(const byte *from) { return (u8x16)(u32x4){ read32(from) }; }
INLINE i16x8 words(const byte *from) { u8x16 v = pixel(from); return convert(shuffle(v, v, 0, 1, 2, 3, 4, 5, 6, 7), i16x8); }
INLINE i16x8 pick(i16x8 mask, i16x8 a, i16x8 b) { return (mask & a) | (~mask & b); }

// The loops over pixels, once for 3 and once for 4 bytes. They may write one byte behind the row.
INLINE void sides(int filter, const byte *from, const byte *up, byte *to, int stride, int step)
{
    if (filter == 1)
    {
        u8x16 left = { 0 }, none = { 0 };
        int i = 0;
        if (step == 4)
            for (; i <= stride - 16; i += 16)
            {
                u8x16 v = load(from + i);
                v += (u8x16)shuffle((u32x4)none, (u32x4)v, 0, 4, 5, 6);
                v += (u8x16)shuffle((u32x4)none, (u32x4)v, 0, 0, 4, 5);
                v += left;
                store(to + i, v);
                left = (u8x16)shuffle((u32x4)v, (u32x4)v, 3, 3, 3, 3);
            }
        for (; i < stride; i += step)
        {
            left += pixel(from + i);
            memcpy(to + i, &left, 4);
        }
    }
    else if (filter == 3)
    {
        u8x16 left = { 0 };
        for (int i = 0; i < stride; i += step)
        {
            u8x16 top = pixel(up + i);
            left = (left & top) + ((left ^ top) >> 1) + pixel(from + i);
            memcpy(to + i, &left, 4);
        }
    }
    else
    {
        i16x8 left = { 0 }, corner = { 0 };
        for (int i = 0; i < stride; i += step)
        {
            i16x8 top = words(up + i), p = top - corner, q = left - corner, r = p + q;
            p = most(p, -p);
            q = most(q, -q);
            r = most(r, -r);
            i16x8 nearest = least(r, least(p, q));
            left = (pick(nearest == p, left, pick(nearest == q, top, corner)) + words(from + i)) & 255;
            corner = top;
            u8x8 sum = convert(left, u8x8);
            memcpy(to + i, &sum, 4);
        }
    }
}

static bool unfilter(int filter, const byte *from, const byte *up, byte *to, int stride, int step)
{
    if (filter == 0) memcpy(to, from, stride);
    else if (filter == 2) for (int i = 0; i < stride; i++) to[i] = from[i] + up[i];
    else if (filter > 4) return false;
    else if (step == 4) sides(filter, from, up, to, stride, 4);
    else if (step == 3) sides(filter, from, up, to, stride, 3);
    else
        for (int i = 0; i < stride; i++)
        {
            int left = i < step ? 0 : to[i - step], top = up[i], corner = i < step ? 0 : up[i - step];
            int p = abs(top - corner), q = abs(left - corner), r = abs(top + left - 2 * corner);
            to[i] = from[i] + (byte)(filter == 1 ? left : filter == 3 ? (left + top) >> 1 : p <= q && p <= r ? left : q <= r ? top : corner);
        }
    return true;
}

// spare: room for a byte per pixel. step: 3 or 4.
static bool put(const form *f, const byte *from, byte *to, int width, int step, byte *spare)
{
    if (f->color == 6) memcpy(to, from, (size_t)width * 4);
    else if (f->color == 4) for (int x = 0; x < width; x++) ((uint32_t *)to)[x] = from[x * 2] * 0x010101u | (uint32_t)from[x * 2 + 1] << 24;
    else if (f->color == 2 && step == 3) memcpy(to, from, (size_t)width * 3);
    else if (f->color == 2) widen(from, to, width);
    else
    {
        if (f->depth != 8)
        {
            for (int x = 0, mask = (1 << f->depth) - 1; x < width; x++) spare[x] = from[x * f->depth >> 3] >> (8 - f->depth - (x * f->depth & 7)) & mask;
            from = spare;
        }
        byte largest = 0;
        for (int x = 0; x < width; x++) largest = most(largest, from[x]);
        // The player may treat a missing color in its own way.
        if (largest >= f->colors) return false;
        if (step == 4) for (int x = 0; x < width; x++) ((uint32_t *)to)[x] = f->palette[from[x]];
        else for (int x = 0; x < width; x++) memcpy(to + x * 3, &f->palette[from[x]], 3);
    }
    return true;
}

static bool plain(form *f, int width, int height, int step, byte *pixels, packer *pack)
{
    int stride = stride_of(f, width), size = stride + 1, many = max(1, min(BATCH / size, height));
    size_t room = WINDOW + (size_t)size * many + 64, line = (size_t)stride + 64;
    f->memory = malloc(room + line * 2 + width + 64);
    if (!f->memory) return false;
    byte *start = f->memory + WINDOW, *row = f->memory + room, *above = row + line, *spare = above + line;
    memset(above, 0, line);
    for (int y = height - 1; y >= 0;)
    {
        int count = min(many, y + 1), length = count * size;
        if (inflater_read(f->stream, start, length) != length) return false;
        for (const byte *from = start; count > 0; count--, y--, from += size)
        {
            byte *to = pack ? packer_place(pack, y) : pixels + (ptrdiff_t)y * width * step, *swap = row;
            if (!unfilter(from[0], from + 1, above, row, stride, max(1, f->bits / 8)) || !put(f, row, to, width, step == 3 ? 3 : 4, spare)) return false;
            if (pack) packer_done(pack, y);
            row = above;
            above = swap;
        }
        memmove(f->memory, f->memory + length, WINDOW);
    }
    return inflater_read(f->stream, start, 1) == 0;
}

// Seven small images, each with every eighth to every second pixel.
static bool interlaced(form *f, int width, int height, int step, byte *pixels, packer *pack)
{
    static const byte lefts[] = { 0, 4, 0, 2, 0, 1, 0 }, tops[] = { 0, 0, 4, 0, 2, 0, 1 }, acrosses[] = { 8, 8, 4, 4, 2, 2, 1 }, downs[] = { 8, 8, 8, 4, 4, 2, 2 };
    size_t size = (size_t)stride_of(f, width) + 64;
    // The pixels first, because the parts behind them have odd sizes.
    f->memory = malloc((size_t)width * 4 + WINDOW + size * 3 + width + 64);
    f->rows = step == 4 ? NULL : malloc((size_t)width * height * 4);
    uint32_t *whole = (uint32_t *)(step == 4 ? pixels : f->rows);
    if (!f->memory || !whole) return false;
    byte *line = f->memory, *window = line + (size_t)width * 4, *start = window + WINDOW, *row = start + size, *above = row + size, *spare = above + size;
    for (int pass = 0; pass < 7; pass++)
    {
        int left = lefts[pass], across = acrosses[pass], count = (width - left + across - 1) / across, stride = stride_of(f, count);
        if (count <= 0) continue;
        memset(above, 0, size);
        for (int y = tops[pass]; y < height; y += downs[pass])
        {
            if (inflater_read(f->stream, start, stride + 1) != stride + 1 || !unfilter(start[0], start + 1, above, row, stride, max(1, f->bits / 8)) ||
                !put(f, row, line, count, 4, spare)) return false;
            uint32_t *to = whole + (ptrdiff_t)(height - 1 - y) * width + left;
            for (int x = 0; x < count; x++) to[x * across] = ((uint32_t *)line)[x];
            byte *swap = row;
            row = above;
            above = swap;
            memmove(window, window + stride + 1, WINDOW);
        }
    }
    for (int y = height - 1; y >= 0 && step != 4; y--)
    {
        const uint32_t *from = whole + (ptrdiff_t)y * width;
        if (pack)
        {
            memcpy(packer_place(pack, y), from, (size_t)width * 4);
            packer_done(pack, y);
        }
        else for (int x = 0; x < width; x++) memcpy(pixels + ((ptrdiff_t)y * width + x) * 3, from + x, 3);
    }
    return inflater_read(f->stream, start, 1) == 0;
}

// Reads all chunks. The caller has checked which there are. Returns the bytes of pixel data, or 0 if a chunk is damaged. They
// go to "data" if there is one, else "data" gets the address in the file if a single chunk holds them.
static size_t chunks(form *f, const byte *file, int length, byte *copy, const byte **data)
{
    bool ended = false;
    size_t size = 0;
    int parts = 0;
    for (int p = 8; p <= length - 12;)
    {
        int n = big(file + p), type = big(file + p + 4);
        if (n < 0 || n > length - p - 12) return 0;
        const byte *from = file + p + 8;
        if (!copy && crc32_of(file + p + 4, (size_t)n + 4) != (uint32_t)big(from + n)) return 0;
        p += 12 + n;
        if (type == 0x49454e44)
        {
            if (parts != 1) *data = NULL;
            return size;
        }
        if (type == 0x49444154)
        {
            if (ended) return 0;
            if (n == 0) continue;
            if (copy) memcpy(copy + size, from, n);
            else *data = from;
            size += n;
            parts++;
            continue;
        }
        ended = size != 0;
        if (copy) continue;
        // Without a palette it makes one color transparent.
        if (f->color != 3 && type == 0x74524e53) return 0;
        if (f->color != 3) continue;
        if (type == 0x504c5445)
        {
            if (f->colors != 0 || n == 0 || n > 768 || n % 3 != 0) return 0;
            f->colors = n / 3;
            for (int i = 0; i < f->colors; i++) f->palette[i] = from[i * 3] | (uint32_t)from[i * 3 + 1] << 8 | (uint32_t)from[i * 3 + 2] << 16 | 0xff000000;
        }
        if (type != 0x74524e53) continue;
        if (n > f->colors) return 0;
        for (int i = 0; i < n; i++) f->palette[i] = (f->palette[i] & 0xffffff) | (uint32_t)from[i] << 24;
    }
    return 0;
}

// kind: color type, bits per channel << 8, interlaced << 16.
bool png_decode(const byte *file, int length, int width, int height, int kind, int step, byte *pixels, int wide, int high)
{
    int color = kind & 255, depth = kind >> 8 & 255;
    if (width <= 0 || width > 16384 || height <= 0 || height > 16384 || kind >> 17 != 0 || step < 0 || step > 4 && step >> 2 != 2 || color >= 4 && step == 3 ||
        !(depth == 8 && (color == 0 || color == 2 || color == 3 || color == 4 || color == 6) || (depth == 1 || depth == 2 || depth == 4) && (color == 0 || color == 3))) return false;
    form f = { .color = color, .depth = depth, .bits = depth * (color == 2 ? 3 : color == 4 ? 2 : color == 6 ? 4 : 1) };
    const byte *data = NULL;
    size_t size = chunks(&f, file, length, NULL, &data);
    if (size == 0 || color == 3 && f.colors == 0) return false;
    if (color == 0)
    {
        f.colors = 1 << depth;
        for (int i = 0; i < f.colors; i++) f.palette[i] = (uint32_t)(i * 255 / (f.colors - 1)) * 0x010101 | 0xff000000;
    }
    byte *joined = data ? NULL : malloc(size);
    if (joined) chunks(&f, file, length, joined, &data);
    packer *pack = step < 3 || step > 4 ? packer_new(width, height, wide, high, step, pixels) : NULL;
    bool good = false;
    if ((joined || data) && (pack || step == 3 || step == 4) && (f.stream = inflater_new(joined ? joined : data, size)))
        good = (kind >> 16 == 0 ? plain : interlaced)(&f, width, height, step, pixels, pack) && inflater_finished(f.stream);
    free(f.stream);
    free(f.memory);
    free(f.rows);
    free(joined);
    packer_free(pack);
    return good;
}
