using UnityEngine;

namespace Potato;

// scrFloor.Start appends four Random.value samples per missing ID. Seek in a private
// copy of that stream without advancing gameplay RNG or allocating a level-sized list.
internal static class FloorTextureOffsets
{
    private struct Stream
    {
        internal uint X, Y, Z, W;

        internal Stream Next()
        {
            var s = this;
            for (int i = 0; i < 4; i++)
            {
                uint t = s.X ^ (s.X << 11);
                s.X = s.Y; s.Y = s.Z; s.Z = s.W;
                s.W ^= (s.W >> 19) ^ t ^ (t >> 8);
            }
            return s;
        }

        public static Stream operator ^(Stream a, Stream b) =>
            new() { X = a.X ^ b.X, Y = a.Y ^ b.Y, Z = a.Z ^ b.Z, W = a.W ^ b.W };
    }

    // Each successive table advances twice as far. Xorshift is linear over bits, so 16 results cover any four.
    private const int Nibbles = 32, Power = Nibbles * 16;
    private static readonly Stream[] jumps = BuildJumps();
    private static unsafe Stream[] BuildJumps()
    {
        var table = new Stream[31 * Power];
        for (int power = 0; power < 31; power++)
            for (int i = 0; i < Power; i++)
            {
                int bits = i % 16, low = bits & -bits, at = power * Power + i;
                if (bits != low) { table[at] = table[at - low] ^ table[at - bits + low]; continue; }
                Stream basis = default;
                ((uint*)&basis)[i / 128] = (uint)bits << (i / 16 % 8 * 4);
                table[at] = power == 0 ? basis.Next() : Jump(table, power - 1, Jump(table, power - 1, basis));
            }
        return table;
    }

    private static unsafe Stream Jump(Stream[] table, int power, Stream state)
    {
        ulong a = 0, b = 0;
        fixed (Stream* from = &table[power * Power])
        {
            var row = from;
            for (int i = 0; i < 4; i++)
                for (uint bits = ((uint*)&state)[i], j = 0; j < 8; j++, bits >>= 4, row += 16)
                {
                    ulong* x = (ulong*)(row + (bits & 15));
                    a ^= x[0];
                    b ^= x[1];
                }
        }
        Stream result;
        ((ulong*)&result)[0] = a;
        ((ulong*)&result)[1] = b;
        return result;
    }

    private static int first = -1, current;
    private static Stream seed, cursor;

    // Keep local XY for Perlin and icons. The shader rotates only the tile sampler
    // by z * 3.14152908 radians, then divides by scale before adding translation.
    internal static void Bake(Vector2[] edge, Vector2[] local, Vector4[] uv, Vector4[] uv2,
        int first, Vector4 offset, int slot)
    {
        for (int i = 0; i < local.Length; i++)
        {
            uv[first + i] = new Vector4(edge[i].x, edge[i].y, offset.z, slot);
            uv2[first + i] = new Vector4(local[i].x, local[i].y, offset.x, offset.y);
        }
    }

    internal static unsafe Vector4 Get(int id)
    {
        var native = scrFloor.randomOffsets;
        if ((uint)id < native.Count) return native[id];
        if (first != native.Count)
        {
            var state = Random.state;
            if (sizeof(Random.State) != sizeof(Stream)) throw new System.NotSupportedException("Unexpected Unity random state");
            seed = cursor = *(Stream*)&state;
            first = current = native.Count;
        }
        // A step is cheaper than a jump.
        if (id > current && id - current <= 16)
            while (current < id) { cursor = cursor.Next(); current++; }
        if (id != current)
        {
            cursor = seed;
            int distance = id - first;
            for (int bit = 0; distance > 0; bit++, distance >>= 1)
                if ((distance & 1) != 0) cursor = Jump(jumps, bit, cursor);
        }
        current = id + 1;
        cursor = cursor.Next();
        return new Vector4(Value(cursor.X), Value(cursor.Y), Value(cursor.Z), Value(cursor.W));
    }

    private static float Value(uint sample) => (sample & 0x7fffff) * (1f / 0x7fffff);
}
