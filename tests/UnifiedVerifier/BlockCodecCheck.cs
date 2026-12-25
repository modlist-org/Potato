using System;
using System.Runtime.InteropServices;
using Potato;
using UnityEngine;

internal sealed partial class VirtualFixture
{
    // BC3 blocks read back with an independent decoder.
    static void BlockCodecCheck()
    {
        byte[] source = new byte[64], got = new byte[64];
        var memory = Marshal.AllocHGlobal(80);
        void Convert(int step)
        {
            Marshal.Copy(source, 0, memory, 64);
            BlockCodec.Encode(memory, 4, step, memory + 64, 0, 1);
            Unpack((ulong)Marshal.ReadInt64(memory, 64), (ulong)Marshal.ReadInt64(memory, 72), got);
        }
        for (int step = 3; step <= 4; step++)
            for (int v = 0; v < 256; v++)
            {
                for (int i = 0; i < 16 * step; i++) source[i] = (byte)((i % step) switch { 0 => v, 1 => 255 - v, 2 => v * 7, _ => v * 3 });
                Convert(step);
                for (int i = 0; i < 16; i++)
                    for (int c = 0; c < 4; c++)
                    {
                        int want = c < step ? source[i * step + c] : 255;
                        Check(Math.Abs(got[i * 4 + c] - want) <= (c == 3 ? 0 : 2), $"solid BC3 {v}: {got[i * 4 + c]} for {want}");
                    }
            }
        // A soft white edge over transparent black, a ramp, a ramp of alpha, and noise, which only has to be a valid block.
        var random = new System.Random(50);
        foreach (var (kind, bound) in new[] { (0, 20), (1, 8), (2, 20), (3, 255) })
            for (int round = 0; round < 500; round++)
            {
                int level = random.Next(1, 255);
                for (int i = 0; i < 16; i++)
                {
                    int x = i & 3, a = Math.Max(0, Math.Min(255, level + (x - 1) * 200));
                    uint color = kind switch
                    {
                        0 => a == 0 ? 0u : (uint)a << 24 | 0xffffff,
                        1 => 0xff000000 | (uint)(level * 3 / 4 + x * 16) * 0x010101,
                        2 => (uint)(i * 17) << 24 | 0x4080c0,
                        _ => (uint)random.Next() << 1
                    };
                    BitConverter.GetBytes(color).CopyTo(source, i * 4);
                }
                Convert(4);
                for (int i = 0; i < 16; i++)
                    for (int c = 0; c < 4; c++)
                    {
                        // What shows: color times alpha, and alpha.
                        double want = c == 3 ? source[i * 4 + 3] : source[i * 4 + c] * source[i * 4 + 3] / 255.0;
                        double have = c == 3 ? got[i * 4 + 3] : got[i * 4 + c] * got[i * 4 + 3] / 255.0;
                        Check(Math.Abs(want - have) <= bound, $"BC3 kind {kind}: {have} for {want}");
                        // Opaque and clear stay so: hidden images are found by their alpha.
                        if (c == 3 && want % 255 == 0) Check(have == want, $"BC3 alpha {have} for {want}");
                    }
            }
        Marshal.FreeHGlobal(memory);
        var image = new TexturePrefetch.Image { Width = 8, Height = 4, Packed = true, Format = TextureFormat.DXT5 };
        Check(image.Size == 32 && image.Room == 32 * 5, "memory of a packed image");
        Console.WriteLine("BC3 blocks PASS");
    }

    private static void Unpack(ulong alpha, ulong color, byte[] to)
    {
        int a = (int)(alpha & 255), b = (int)(alpha >> 8 & 255);
        var ends = new int[6];
        for (int e = 0; e < 2; e++)
        {
            int packed = (int)(color >> e * 16 & 0xffff), red = packed >> 11, green = packed >> 5 & 63, blue = packed & 31;
            ends[e * 3] = red << 3 | red >> 2;
            ends[e * 3 + 1] = green << 2 | green >> 4;
            ends[e * 3 + 2] = blue << 3 | blue >> 2;
        }
        for (int i = 0; i < 16; i++)
        {
            int step = (int)(alpha >> 16 + i * 3 & 7);
            to[i * 4 + 3] = (byte)(step == 0 ? a : step == 1 ? b : a > b ? ((8 - step) * a + (step - 1) * b) / 7
                : step == 6 ? 0 : step == 7 ? 255 : ((6 - step) * a + (step - 1) * b) / 5);
            step = (int)(color >> 32 + i * 2 & 3);
            for (int c = 0; c < 3; c++)
                to[i * 4 + c] = (byte)(step == 0 ? ends[c] : step == 1 ? ends[c + 3]
                    : step == 2 ? (2 * ends[c] + ends[c + 3]) / 3 : (ends[c] + 2 * ends[c + 3]) / 3);
        }
    }
}
