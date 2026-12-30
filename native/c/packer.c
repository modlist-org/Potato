#include "potato.h"
#include <math.h>

struct packer
{
    int width, height, wide, high, mode, stride, top;
    byte *blocks, *memory, *band, *tail;
    void (*pack)(const byte *rows, ptrdiff_t stride, int width, byte *to);
    // Only for resizing. The next row of the result, and for every column the pixels to mix and the weight of the second.
    packer *result;
    int *columns, next;
};

static bool fits(int width, int height, int wide, int high, int mode)
{
    return (wide | high) % 4 == 0 && wide > 0 && high > 0 && (mode == RESIZE ? abs(wide - width) <= 2 && abs(high - height) <= 2 :
        wide >= width && high >= height && wide - width <= 8 && high - height <= 8);
}

// As in BlockCodec.Resize: the two pixels of the image nearest to one of the result, and the weight of the second of 256.
static void mix(int i, int from, int to, int *found)
{
    double place = (i + .5) * ((double)from / to) - .5;
    int first = (int)floor(place);
    found[0] = first < 0 ? 0 : min(first, from - 1);
    found[1] = first < 0 ? 0 : min(first + 1, from - 1);
    found[2] = first < 0 || first >= from - 1 ? 0 : (int)nearbyint((place - first) * 256.);
}

packer *packer_new(int width, int height, int wide, int high, int mode, byte *blocks)
{
    int format = mode & BC7;
    mode &= ~BC7;
    packer *p = fits(width, height, wide, high, mode) ? calloc(1, sizeof *p) : NULL;
    if (!p) return NULL;
    *p = (packer){ .width = width, .height = height, .wide = wide, .high = high, .mode = mode, .blocks = blocks, .pack = format ? bc7_row : blocks_row };
    if (mode != RESIZE)
    {
        p->stride = wide * 4;
        // The blocks with added rows come last, because these may be copies of the last row to arrive.
        p->top = high == height ? height : height & ~3;
        p->band = p->memory = malloc((size_t)(4 + high - p->top) * p->stride + 64);
        p->tail = p->memory + 4 * (ptrdiff_t)p->stride;
    }
    else
    {
        p->stride = width * 4 + 64;
        p->memory = malloc(2 * (size_t)p->stride + (size_t)wide * 12);
        p->columns = (int *)(p->memory + 2 * (ptrdiff_t)p->stride);
        p->result = packer_new(wide, high, wide, high, EDGE | format, blocks);
        p->next = high - 1;
    }
    if (!p->memory || mode == RESIZE && !p->result)
    {
        packer_free(p);
        return NULL;
    }
    for (int x = 0; mode == RESIZE && x < wide; x++) mix(x, width, wide, p->columns + x * 3);
    return p;
}

void packer_free(packer *p)
{
    if (!p) return;
    packer_free(p->result);
    free(p->memory);
    free(p);
}

byte *packer_place(packer *p, int y)
{
    return p->mode == RESIZE ? p->memory + (ptrdiff_t)(y & 1) * p->stride : y >= p->top ? p->tail + (ptrdiff_t)(y - p->top) * p->stride : p->band + (ptrdiff_t)(y & 3) * p->stride;
}

// As in PaddedImages.Spread.
static int source(const packer *p, int i, int side, int full) { return p->mode == EDGE || i >= (side + full + 1) / 2 ? side - 1 : 0; }

// Colors weigh as much as they are opaque, unless nothing is.
static uint32_t clear(const uint32_t *c, const int *w)
{
    int64_t a[4], sum = 0;
    for (int i = 0; i < 4; i++) sum += a[i] = (c[i] >> 24) * (int64_t)w[i];
    uint32_t alpha = (uint32_t)((sum + 32768) >> 16), color = alpha << 24;
    for (int shift = 0; shift < 24; shift += 8)
    {
        int64_t plain = 32768, weighed = sum >> 1;
        for (int i = 0; i < 4; i++)
        {
            plain += (int64_t)(c[i] >> shift & 255) * w[i];
            weighed += (int64_t)(c[i] >> shift & 255) * a[i];
        }
        color |= (uint32_t)(byte)(alpha == 0 ? plain >> 16 : weighed / sum) << shift;
    }
    return color;
}

INLINE i16x8 words(const void *two) { u8x8 v; memcpy(&v, two, 8); return convert(v, i16x8); }

static void mixed(const packer *p, const uint32_t *a, const uint32_t *b, int down, uint32_t *to)
{
    int up = 256 - down;
    for (int x = 0; x < p->wide; x++)
    {
        // Where the second column is not the next one it has no weight, and there is room behind the row.
        const int *at = p->columns + x * 3;
        int across = at[2], back = 256 - across;
        uint64_t c[2] = { read64(a + at[0]), read64(b + at[0]) };
        if (c[0] == c[1] && (uint32_t)c[0] == c[0] >> 32) to[x] = (uint32_t)c[0];
        else if ((~(c[0] & c[1]) & 0xff000000ff000000) != 0) to[x] = clear((uint32_t *)c, (int[]){ back * up, across * up, back * down, across * down });
        else
        {
            // Unsigned 16 bits hold the sum of a column. The next step needs signed ones.
            i16x8 sums = words(c) * (int16_t)up + words(c + 1) * (int16_t)down + INT16_MIN;
            i16x8 by = (i16x8)((u32x4){ 0 } + (uint32_t)(back | across << 16));
            i32x4 sum = (pairs(shuffle(sums, sums, 0, 4, 1, 5, 2, 6, 3, 7), by) + (257 << 15)) >> 16;
            to[x] = ((u32x4)shuffle((u8x16)sum, (u8x16)sum, 0, 4, 8, 12, 0, 4, 8, 12, 0, 4, 8, 12, 0, 4, 8, 12))[0];
        }
    }
}

void packer_done(packer *p, int y)
{
    if (p->mode == RESIZE)
    {
        for (; p->next >= 0; p->next--)
        {
            int at[3];
            mix(p->next, p->height, p->high, at);
            if (at[0] != y) return;
            mixed(p, (uint32_t *)packer_place(p, at[0]), (uint32_t *)packer_place(p, at[1]), at[2], (uint32_t *)packer_place(p->result, p->next));
            packer_done(p->result, p->next);
        }
        return;
    }
    uint32_t *row = (uint32_t *)packer_place(p, y);
    for (int x = p->width; x < p->wide; x++) row[x] = row[source(p, x, p->width, p->wide)];
    if (y < p->top && (y & 3) == 0) p->pack(p->band, p->stride, p->wide, p->blocks + (ptrdiff_t)(y >> 2) * p->stride);
    if (y != 0) return;
    for (int more = p->height; more < p->high; more++) memcpy(packer_place(p, more), packer_place(p, source(p, more, p->height, p->high)), p->stride);
    for (int more = p->top; more < p->high; more += 4) p->pack(packer_place(p, more), p->stride, p->wide, p->blocks + (ptrdiff_t)(more >> 2) * p->stride);
}
