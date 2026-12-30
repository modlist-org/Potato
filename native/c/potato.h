// Potato's image decoders for Windows, Linux and macOS. Plain C with the vector types of clang, which become SSE or NEON.
// Every result is that of the decoders in Potato.dll, bit for bit.
#pragma once
#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#if defined(__x86_64__)
#include <immintrin.h>
#else
#include <arm_neon.h>
#endif

#if defined(_WIN32)
#define API __declspec(dllexport)
#else
#define API __attribute__((visibility("default")))
#endif
#define INLINE static inline __attribute__((always_inline))

typedef uint8_t byte;
typedef uint8_t u8x8 __attribute__((vector_size(8)));
typedef uint8_t u8x16 __attribute__((vector_size(16)));
typedef int16_t i16x8 __attribute__((vector_size(16)));
typedef int16_t i16x16 __attribute__((vector_size(32)));
typedef int32_t i32x4 __attribute__((vector_size(16)));
typedef uint32_t u32x4 __attribute__((vector_size(16)));
typedef int32_t i32x8 __attribute__((vector_size(32)));
typedef float f32x4 __attribute__((vector_size(16)));

#define shuffle __builtin_shufflevector
#define convert __builtin_convertvector
#define least __builtin_elementwise_min
#define most __builtin_elementwise_max

INLINE int min(int a, int b) { return a < b ? a : b; }
INLINE int max(int a, int b) { return a > b ? a : b; }
INLINE u8x16 load(const void *from) { u8x16 v; memcpy(&v, from, 16); return v; }
INLINE void store(void *to, u8x16 v) { memcpy(to, &v, 16); }
INLINE uint32_t read32(const void *from) { uint32_t v; memcpy(&v, from, 4); return v; }
INLINE uint64_t read64(const void *from) { uint64_t v; memcpy(&v, from, 8); return v; }
INLINE int big(const byte *p) { return (int)((uint32_t)p[0] << 24 | p[1] << 16 | p[2] << 8 | p[3]); }

INLINE u8x16 lookup(u8x16 table, u8x16 at)
{
#if defined(__x86_64__)
    return (u8x16)_mm_shuffle_epi8((__m128i)table, (__m128i)at);
#else
    return (u8x16)vqtbl1q_u8((uint8x16_t)table, (uint8x16_t)at);
#endif
}

INLINE int total(i32x4 v) { return v[0] + v[1] + v[2] + v[3]; }

// Sums of neighbouring products.
INLINE i32x4 pairs(i16x8 a, i16x8 b)
{
#if defined(__x86_64__)
    return (i32x4)_mm_madd_epi16((__m128i)a, (__m128i)b);
#else
    i32x8 all = convert(a, i32x8) * convert(b, i32x8);
    return shuffle(all, all, 0, 2, 4, 6) + shuffle(all, all, 1, 3, 5, 7);
#endif
}

// blocks.c: BC3 of four rows of RGBA. The width is a multiple of 4.
void blocks_row(const byte *rows, ptrdiff_t stride, int width, byte *to);
// bc7.c: the same as BC7.
void bc7_row(const byte *rows, ptrdiff_t stride, int width, byte *to);
// RGB to opaque RGBA.
void widen(const byte *from, byte *to, int width);

// packer.c: takes the rows of an image as RGBA, the top one (y = height - 1) first, and writes them as BC3 or BC7 whose sides are
// multiples of 4. Holds a few rows only. The blocks are those that TexturePrefetch.Pack makes of the whole image.
typedef struct packer packer;
// How the sides become multiples of 4: the last column and row repeat, or those on the other side of a repeating texture do
// for the first half of the added ones, or the image is resized.
enum { EDGE, WRAP, RESIZE, BC7 = 8 };
packer *packer_new(int width, int height, int wide, int high, int mode, byte *blocks);
void packer_free(packer *p);
// Where row y belongs. The rows that packer_done has not taken yet stay.
byte *packer_place(packer *p, int y);
void packer_done(packer *p, int y);

// inflate.c
enum { WINDOW = 32 << 10 };
uint32_t crc32_of(const byte *data, size_t length);
typedef struct inflater inflater;
// The input has to stay.
inflater *inflater_new(const byte *in, size_t length);
// Fills the room unless the stream ends before that. Returns the bytes written, or -1 for a damaged stream. The last
// WINDOW bytes of the earlier output have to lie before "to".
int inflater_read(inflater *s, byte *to, int room);
// Whether the stream has ended with a correct checksum and nothing follows it.
bool inflater_finished(const inflater *s);

// step: bytes per pixel of the result, 3 or 4, or how the packer makes it BC3 with the sides wide and high. BC7 added: that.
bool png_decode(const byte *file, int length, int width, int height, int kind, int step, byte *pixels, int wide, int high);
bool jpeg_decode(const byte *file, int length, int width, int height, int step, byte *pixels, int wide, int high);
