#include "potato.h"

// Reads zlib streams (RFC 1950, RFC 1951) in pieces. It refuses what zlib refuses.

uint32_t crc32_of(const byte *data, size_t length)
{
    static uint32_t tables[8][256];
    static int ready;
    // Threads that get here together write the same values.
    if (!__atomic_load_n(&ready, __ATOMIC_ACQUIRE))
    {
        for (uint32_t i = 0; i < 256; i++)
        {
            uint32_t c = i;
            for (int k = 0; k < 8; k++) c = c >> 1 ^ (c & 1 ? 0xedb88320 : 0);
            __atomic_store_n(&tables[0][i], c, __ATOMIC_RELAXED);
        }
        for (int t = 1; t < 8; t++)
            for (int i = 0; i < 256; i++) __atomic_store_n(&tables[t][i], tables[t - 1][i] >> 8 ^ tables[0][tables[t - 1][i] & 255], __ATOMIC_RELAXED);
        __atomic_store_n(&ready, 1, __ATOMIC_RELEASE);
    }
    uint32_t c = ~0u;
    for (; length >= 8; length -= 8, data += 8)
    {
        uint64_t v = read64(data) ^ c;
        c = tables[7][v & 255] ^ tables[6][v >> 8 & 255] ^ tables[5][v >> 16 & 255] ^ tables[4][v >> 24 & 255] ^
            tables[3][v >> 32 & 255] ^ tables[2][v >> 40 & 255] ^ tables[1][v >> 48 & 255] ^ tables[0][v >> 56];
    }
    while (length--) c = c >> 8 ^ tables[0][(c ^ *data++) & 255];
    return ~c;
}

static uint32_t adler32_of(uint32_t adler, const byte *data, size_t length)
{
    uint32_t a = adler & 0xffff, b = adler >> 16;
    while (length)
    {
        // The most bytes before 32 bits overflow.
        size_t n = length < 5552 ? length : 5552, i = 0;
        length -= n;
#if defined(__x86_64__)
        const __m128i none = _mm_setzero_si128(), ones = _mm_set1_epi16(1), near = _mm_setr_epi8(16, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1), far = _mm_add_epi8(near, _mm_set1_epi8(16));
        // Sums, those before each step, and the weighed bytes.
        __m128i sums = _mm_cvtsi32_si128((int)a), before = none, weighed = none;
        for (; i + 32 <= n; i += 32, data += 32)
        {
            __m128i x = _mm_loadu_si128((const __m128i *)data), y = _mm_loadu_si128((const __m128i *)(data + 16));
            before = _mm_add_epi32(before, sums);
            sums = _mm_add_epi32(sums, _mm_add_epi32(_mm_sad_epu8(x, none), _mm_sad_epu8(y, none)));
            weighed = _mm_add_epi32(weighed, _mm_madd_epi16(_mm_add_epi16(_mm_maddubs_epi16(x, far), _mm_maddubs_epi16(y, near)), ones));
        }
        b += (uint32_t)total((i32x4)before) * 32 + (uint32_t)total((i32x4)weighed);
        a = (uint32_t)total((i32x4)sums);
#else
        for (; i + 32 <= n; i += 32, data += 32)
        {
            uint32_t sum = 0, weighed = 0;
            for (int k = 0; k < 32; k++)
            {
                sum += data[k];
                weighed += (uint32_t)(32 - k) * data[k];
            }
            b += a * 32 + weighed;
            a += sum;
        }
#endif
        for (; i < n; i++) b += a += *data++;
        a %= 65521;
        b %= 65521;
    }
    return b << 16 | a;
}

// An entry of a table: how many bits the code has, the number of further bits << 8, and in the upper half the literal, the
// first length or distance, or the place of a second table.
enum { LITERAL = 1u << 31, SPECIAL = 1 << 15, SECOND = 1 << 14, END = 1 << 13 };
enum { LENGTHS = 11, DISTANCES = 8, LENGTH_ROOM = 2400, DISTANCE_ROOM = 416 };

struct inflater
{
    const byte *in, *end;
    // The next bits, lowest first. Those above count are either zero or right. missing: zero bytes added behind the input.
    uint64_t bits;
    int count, missing;
    enum { HEADER, BLOCK, STORED, CODES, FINISHED } state;
    bool last;
    // What is left of a stored block or a match.
    int left, distance;
    uint64_t made;
    uint32_t adler;
    uint32_t lengths[LENGTH_ROOM], distances[DISTANCE_ROOM];
};

inflater *inflater_new(const byte *in, size_t length)
{
    inflater *s = malloc(sizeof *s);
    if (!s) return NULL;
    memset(s, 0, offsetof(inflater, lengths));
    s->in = in;
    s->end = in + length;
    s->adler = 1;
    return s;
}

// lengths: the bits of every code. entries: the upper parts for every symbol. An incomplete set is only good with a single code of one bit.
static bool build(uint32_t *table, int bits, int room, const byte *lengths, int symbols, const uint32_t *entries, bool incomplete)
{
    int counts[16] = { 0 }, starts[16], left = 1, longest = 0;
    for (int i = 0; i < symbols; i++) counts[lengths[i]]++;
    for (int n = 1; n < 16; n++)
    {
        left = left * 2 - counts[n];
        if (left < 0) return false;
        if (counts[n]) longest = n;
    }
    if (left > 0 && (!incomplete || longest > 1)) return false;
    for (int i = 0; i < 1 << bits; i++) table[i] = SPECIAL | 1;
    starts[1] = 0;
    for (int n = 1; n < 15; n++) starts[n + 1] = starts[n] + counts[n];
    uint16_t sorted[288];
    for (int i = 0; i < symbols; i++) if (lengths[i]) sorted[starts[lengths[i]]++] = (uint16_t)i;
    int used = 1 << bits, second = 0, prefix = -1, more = 0;
    // The code with its first bit lowest.
    uint32_t code = 0;
    for (int n = 1, k = 0; n <= longest; n++)
        for (; counts[n]; counts[n]--, k++)
        {
            uint32_t entry = entries[sorted[k]];
            if (n <= bits) for (uint32_t at = code; at < 1u << bits; at += 1u << n) table[at] = entry | n;
            else
            {
                int root = code & ((1 << bits) - 1);
                if (root != prefix)
                {
                    // As many bits as the codes that begin alike need.
                    more = n - bits;
                    for (int space = 1 << more; bits + more < longest; more++, space <<= 1)
                        if ((space -= counts[bits + more]) <= 0) break;
                    prefix = root;
                    second = used;
                    used += 1 << more;
                    if (used > room) return false;
                    for (int i = second; i < used; i++) table[i] = SPECIAL | 1;
                    table[root] = (uint32_t)second << 16 | SPECIAL | SECOND | more << 8 | bits;
                }
                for (uint32_t at = code >> bits; at < 1u << more; at += 1u << (n - bits)) table[second + at] = entry | (n - bits);
            }
            uint32_t bit = 1u << (n - 1);
            while (code & bit) bit >>= 1;
            code = bit ? (code & (bit - 1)) + bit : 0;
        }
    return true;
}

// [distance][i]: i % distance. In the first row, the largest multiple of a distance up to 16.
static byte repeats[16][16];
static uint32_t length_entries[288], distance_entries[32], plain_entries[19];

__attribute__((constructor)) static void prepare(void)
{
    static const byte extra[] = { 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0 };
    for (int d = 1; d < 16; d++)
    {
        repeats[0][d] = (byte)(16 / d * d);
        for (int i = 0; i < 16; i++) repeats[d][i] = (byte)(i % d);
    }
    for (uint32_t i = 0; i < 19; i++) plain_entries[i] = i << 16;
    for (uint32_t i = 0; i < 256; i++) length_entries[i] = LITERAL | i << 16;
    length_entries[256] = SPECIAL | END;
    for (uint32_t i = 0, first = 3; i < 28; first += 1 << extra[i++]) length_entries[257 + i] = first << 16 | extra[i] << 8;
    length_entries[285] = 258 << 16;
    length_entries[286] = length_entries[287] = distance_entries[30] = distance_entries[31] = SPECIAL;
    for (uint32_t i = 0, first = 1; i < 30; i++)
    {
        int n = i < 4 ? 0 : (int)i / 2 - 1;
        distance_entries[i] = first << 16 | n << 8;
        first += 1 << n;
    }
}

// Any input, a byte at a time.
static void fill(inflater *s)
{
    for (; s->count < 56; s->count += 8)
        if (s->in < s->end) s->bits |= (uint64_t)*s->in++ << s->count;
        else s->missing++;
}

INLINE uint32_t take(inflater *s, int n)
{
    uint32_t v = (uint32_t)s->bits & ((1u << n) - 1);
    s->bits >>= n;
    s->count -= n;
    return v;
}

// Whether bits behind the end of the input were used.
static bool short_of(const inflater *s) { return s->missing * 8 > s->count; }

// Goes to a whole byte and gives back those that were read too early.
static bool align(inflater *s)
{
    if (short_of(s)) return false;
    s->in -= s->count / 8 - s->missing;
    s->bits = 0;
    s->count = s->missing = 0;
    return true;
}

static bool block(inflater *s)
{
    fill(s);
    s->last = take(s, 1);
    int kind = take(s, 2);
    if (kind == 0)
    {
        if (!align(s) || s->end - s->in < 4) return false;
        s->left = s->in[0] | s->in[1] << 8;
        if ((s->left ^ 0xffff) != (s->in[2] | s->in[3] << 8)) return false;
        s->in += 4;
        s->state = STORED;
        return true;
    }
    byte lengths[320];
    int first = 288, second = 32;
    if (kind == 3) return false;
    if (kind == 1)
    {
        for (int i = 0; i < 320; i++) lengths[i] = i < 144 ? 8 : i < 256 ? 9 : i < 280 ? 7 : i < 288 ? 8 : 5;
    }
    else
    {
        static const byte order[] = { 16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15 };
        byte few[19] = { 0 };
        uint32_t table[128];
        first = take(s, 5) + 257;
        second = take(s, 5) + 1;
        int n = take(s, 4) + 4;
        if (first > 286 || second > 30) return false;
        for (int i = 0; i < n; i++)
        {
            fill(s);
            few[order[i]] = (byte)take(s, 3);
        }
        if (!build(table, 7, 128, few, 19, plain_entries, false)) return false;
        for (int i = 0; i < first + second;)
        {
            fill(s);
            uint32_t entry = table[s->bits & 127];
            take(s, entry & 255);
            int symbol = entry >> 16;
            if (symbol < 16)
            {
                lengths[i++] = (byte)symbol;
                continue;
            }
            if (symbol == 16 && i == 0) return false;
            byte again = symbol == 16 ? lengths[i - 1] : 0;
            int times = symbol == 16 ? 3 + take(s, 2) : symbol == 17 ? 3 + take(s, 3) : 11 + take(s, 7);
            if (i + times > first + second) return false;
            while (times--) lengths[i++] = again;
        }
        if (short_of(s) || lengths[256] == 0) return false;
    }
    s->state = CODES;
    return build(s->lengths, LENGTHS, LENGTH_ROOM, lengths, first, length_entries, true) &&
        build(s->distances, DISTANCES, DISTANCE_ROOM, lengths + first, second, distance_entries, true);
}

INLINE uint32_t further(const uint32_t *table, uint32_t entry, uint64_t bits) { return table[(entry >> 16) + (bits & ((1u << (entry >> 8 & 31)) - 1))]; }

// Decodes as long as neither end is near. Returns where the output ends, or null for a damaged stream.
static byte *fast(inflater *s, byte *to, const byte *start, const byte *stop)
{
    const byte *in = s->in, *end = s->end;
    uint64_t bits = s->bits, made = s->made;
    int count = s->count;
    const uint32_t *lengths = s->lengths, *distances = s->distances;
#define REFILL (bits |= read64(in) << count, in += (63 - count) >> 3, count |= 56)
#define DROP(entry) (bits >>= (byte)(entry), count -= (byte)(entry))
    while (end - in >= 16 && stop - to >= 300)
    {
        REFILL;
        uint32_t entry = lengths[bits & ((1 << LENGTHS) - 1)];
        if (entry & LITERAL)
        {
            DROP(entry);
            *to++ = (byte)(entry >> 16);
            entry = lengths[bits & ((1 << LENGTHS) - 1)];
            if (entry & LITERAL)
            {
                DROP(entry);
                *to++ = (byte)(entry >> 16);
                entry = lengths[bits & ((1 << LENGTHS) - 1)];
                if (entry & LITERAL)
                {
                    DROP(entry);
                    *to++ = (byte)(entry >> 16);
                    continue;
                }
            }
        }
        if (entry & SPECIAL)
        {
            if (entry & SECOND)
            {
                DROP(entry);
                entry = further(lengths, entry, bits);
                if (entry & LITERAL)
                {
                    DROP(entry);
                    *to++ = (byte)(entry >> 16);
                    continue;
                }
            }
            if (entry & SPECIAL)
            {
                if (!(entry & END)) return NULL;
                DROP(entry);
                s->state = BLOCK;
                break;
            }
        }
        DROP(entry);
        int length = (entry >> 16) + ((uint32_t)bits & ((1u << (entry >> 8 & 31)) - 1));
        bits >>= entry >> 8 & 31;
        count -= entry >> 8 & 31;
        REFILL;
        entry = distances[bits & ((1 << DISTANCES) - 1)];
        if (entry & SPECIAL)
        {
            if (!(entry & SECOND)) return NULL;
            DROP(entry);
            entry = further(distances, entry, bits);
            if (entry & SPECIAL) return NULL;
        }
        DROP(entry);
        size_t distance = (entry >> 16) + ((uint32_t)bits & ((1u << (entry >> 8 & 31)) - 1));
        bits >>= entry >> 8 & 31;
        count -= entry >> 8 & 31;
        if (distance > made + (size_t)(to - start)) return NULL;
        byte *done = to + length;
        if (distance < 16)
        {
            // A few bytes repeat. Each step writes them as often as they fit. Reading what was just written would wait for it.
            u8x16 again = lookup(load(to - distance), load(repeats[distance]));
            int whole = repeats[0][distance];
            do store(to, again);
            while ((to += whole) < done);
        }
        else
            do
            {
                store(to, load(to - distance));
                store(to + 16, load(to + 16 - distance));
            }
            while ((to += 32) < done);
        to = done;
    }
    s->in = in;
    s->bits = bits;
    s->count = count;
    return to;
}

// One symbol, close to an end.
static byte *careful(inflater *s, byte *to, const byte *start)
{
    fill(s);
    uint32_t entry = s->lengths[s->bits & ((1 << LENGTHS) - 1)];
    take(s, entry & 255);
    if (entry & SECOND && !(entry & LITERAL))
    {
        entry = further(s->lengths, entry, s->bits);
        take(s, entry & 255);
    }
    if (entry & LITERAL) *to++ = (byte)(entry >> 16);
    else if (entry & SPECIAL)
    {
        if (!(entry & END)) return NULL;
        s->state = BLOCK;
    }
    else
    {
        s->left = (entry >> 16) + take(s, entry >> 8 & 31);
        fill(s);
        entry = s->distances[s->bits & ((1 << DISTANCES) - 1)];
        take(s, entry & 255);
        if (entry & SECOND)
        {
            entry = further(s->distances, entry, s->bits);
            take(s, entry & 255);
        }
        if (entry & SPECIAL) return NULL;
        s->distance = (entry >> 16) + take(s, entry >> 8 & 31);
        if ((uint64_t)s->distance > s->made + (uint64_t)(to - start)) return NULL;
    }
    return short_of(s) ? NULL : to;
}

int inflater_read(inflater *s, byte *to, int room)
{
    byte *start = to, *stop = to + room;
    while (s->state != FINISHED)
    {
        if (s->state == HEADER)
        {
            if (s->end - s->in < 2 || (s->in[0] & 15) != 8 || s->in[0] >> 4 > 7 || (s->in[0] << 8 | s->in[1]) % 31 != 0 || s->in[1] & 32) return -1;
            s->in += 2;
            s->state = BLOCK;
        }
        else if (s->state == BLOCK)
        {
            if (!s->last)
            {
                if (!block(s)) return -1;
                continue;
            }
            // The checksum also covers what was just written.
            if (!align(s) || s->end - s->in < 4) return -1;
            s->adler = adler32_of(s->adler, start, to - start);
            s->made += to - start;
            if (s->adler != (uint32_t)big(s->in)) return -1;
            s->in += 4;
            s->state = FINISHED;
            return (int)(to - start);
        }
        else if (s->left)
        {
            int n = min(s->left, (int)(stop - to));
            if (s->state == STORED)
            {
                if (n > s->end - s->in) return -1;
                memcpy(to, s->in, n);
                s->in += n;
                to += n;
            }
            else for (int i = 0; i < n; i++, to++) *to = to[-(ptrdiff_t)s->distance];
            s->left -= n;
            if (s->left) break;
        }
        else if (s->state == STORED) s->state = BLOCK;
        else
        {
            if (stop - to >= 300 && s->end - s->in >= 16 && !(to = fast(s, to, start, stop))) return -1;
            // A full room still leaves the end of the block or the stream to be read.
            if (s->state != CODES) continue;
            if (to == stop && !(s->lengths[(fill(s), s->bits & ((1 << LENGTHS) - 1))] & END)) break;
            if (!(to = careful(s, to, start))) return -1;
        }
    }
    s->adler = adler32_of(s->adler, start, to - start);
    s->made += to - start;
    return (int)(to - start);
}

bool inflater_finished(const inflater *s) { return s->state == FINISHED && s->in == s->end; }
