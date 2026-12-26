using System;
using System.Linq;
using Potato;
using UnityEngine;

static class ParticleOpacity52
{
    static GradientAlphaKey[] Alpha(params float[] v) =>
        Enumerable.Range(0, v.Length / 2).Select(i => new GradientAlphaKey(v[2 * i + 1], v[2 * i])).ToArray();

    // Same as Unity between keys whose tangents both follow the straight line.
    static float At(Keyframe[] keys, float time)
    {
        for (int i = 1; i < keys.Length; i++)
            if (time <= keys[i].time)
                return Mathf.LerpUnclamped(keys[i - 1].value, keys[i].value, (time - keys[i - 1].time) / (keys[i].time - keys[i - 1].time));
        return keys[keys.Length - 1].value;
    }

    static float Opacity(GradientAlphaKey[] keys, float time)
    {
        if (time <= keys[0].time) return keys[0].alpha;
        for (int i = 1; i < keys.Length; i++)
            if (time <= keys[i].time)
                return Mathf.Lerp(keys[i - 1].alpha, keys[i].alpha, (time - keys[i - 1].time) / (keys[i].time - keys[i - 1].time));
        return keys[keys.Length - 1].alpha;
    }

    internal static void Check()
    {
        void Require(bool ok, string what) { if (!ok) throw new Exception("Particle opacity: " + what); }
        var cases = new[] {
            Alpha(.9f, 0, .95f, 1, 1, 0), Alpha(0, 0, .05f, 1, .5f, 0), Alpha(0, 1, .5f, 0, 1, 0),
            Alpha(0, 0, .19f, 0, .5f, 1, 1, 0), Alpha(0, 1, .2f, 0, .4f, 0, .5f, 1, .6f, 0, .8f, 0, 1, 1), Alpha(0, 0, 1, 0)
        };
        foreach (var alpha in cases)
        {
            var spans = ParticleOpacity.Clear(alpha);
            Require(spans.Count != 0, "missed span");
            var keys = ParticleOpacity.Keys(spans, 5f, 10f);
            for (int i = 1; i < keys.Length; i++)
                Require(keys[i].time > keys[i - 1].time && Math.Abs(keys[i].inTangent - keys[i - 1].outTangent) < 1e-6f, "key order");
            int zero = 0;
            for (int i = 0; i <= 10000; i++)
            {
                float t = i / 10000f, size = At(keys, t);
                if (Opacity(alpha, t) > 0f) Require(Math.Abs(size - (5f + 5f * t)) < 2e-5f, $"visible size changed at {t}");
                else if (size == 0f) zero++;
            }
            Require(zero > 10000 * (spans.Sum(s => s.y - s.x) - 2 * spans.Count * 2 * ParticleOpacity.Margin), "span not hidden");
        }
        Require(ParticleOpacity.Clear(Alpha()).Count == 0 && ParticleOpacity.Clear(Alpha(0, 0, 1, 1)).Count == 0 &&
            ParticleOpacity.Clear(Alpha(0, 1, .5f, 0, 1, 1)).Count == 0, "false span");
        var both = ParticleOpacity.Overlap(ParticleOpacity.Clear(cases[0]), ParticleOpacity.Clear(cases[3]));
        Require(both.Count == 1 && both[0].x == 0f && both[0].y == .19f, "overlap");
        Require(ParticleMips.Levels(2048, 2048, 1) == 8 && ParticleMips.Levels(1000, 868, 1) == 6 && ParticleMips.Levels(512, 512, 2) == 5 &&
            ParticleMips.Levels(255, 2048, 1) == 1 && ParticleMips.Levels(256, 256, 64) == 1, "mipmap levels");
        // 5x5 is padded to 8x8 with its last row and column, so it has to encode like the padded image.
        var small = new byte[5 * 5 * 4];
        var padded = new byte[8 * 8 * 4];
        for (int i = 0; i < small.Length; i++) small[i] = (byte)(i * 37);
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < 8; x++)
                Array.Copy(small, (Math.Min(y, 4) * 5 + Math.Min(x, 4)) * 4, padded, (y * 8 + x) * 4, 4);
        Require(ParticleMips.Encode(small, 5, 5).SequenceEqual(ParticleMips.Encode(padded, 8, 8)), "mipmap padding");
        Console.WriteLine("Particle opacity spans and mipmap levels: PASS");
    }
}
