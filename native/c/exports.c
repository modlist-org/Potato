#include "potato.h"

// What NativeCodec in the mod calls. Zero leaves the file to the mod's own decoder.

// Changes with every change of a signature or a result, so that an old library beside a new mod stays unused.
API int potato_version(void) { return 6; }

// kind: the color type of the file, its bits per channel << 8, interlaced << 16. step: bytes per pixel of the result, 3
// or 4, or how packer.c makes it BC3 with the sides wide and high, plus 8 for BC7.
API int potato_png(const byte *file, int length, int width, int height, int kind, int step, byte *pixels, int wide, int high)
{
    return png_decode(file, length, width, height, kind, step, pixels, wide, high);
}

API int potato_jpeg(const byte *file, int length, int width, int height, int step, byte *pixels, int wide, int high)
{
    return jpeg_decode(file, length, width, height, step, pixels, wide, high);
}

static int taken;

// The player's render thread calls this behind an upload, with its number.
API void potato_uploaded(int number) { __atomic_store_n(&taken, number, __ATOMIC_RELEASE); }

API int potato_taken(void) { return __atomic_load_n(&taken, __ATOMIC_ACQUIRE); }
