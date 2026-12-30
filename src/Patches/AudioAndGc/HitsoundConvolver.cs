using System;
using System.Collections.Generic;

namespace Potato;

internal struct HitsoundOnset
{
    internal long At;
    internal float Gain;
    internal float MaxVol;
}

// Every onset of one clip, at most one entry for each output frame.
internal sealed class HitsoundTrain
{
    internal readonly HitsoundPcm Clip;
    internal readonly List<HitsoundOnset> Onsets = new();
    private bool unordered;

    // Audio thread only.
    internal HitsoundSpectrum Spectrum;
    internal float[][] Input; // Null for a block without onsets.
    internal float[][] Free;
    internal int FreeCount;
    internal int Slot;
    internal int Cursor;

    internal HitsoundTrain(HitsoundPcm clip) => Clip = clip;

    internal void Add(long at, float gain, float singleVolume)
    {
        int last = Onsets.Count - 1;
        if (last >= 0 && Onsets[last].At == at)
        {
            var prev = Onsets[last];
            prev.Gain += gain;
            if (singleVolume > prev.MaxVol) prev.MaxVol = singleVolume;
            Onsets[last] = prev;
            return;
        }
        if (last >= 0 && at < Onsets[last].At) unordered = true;
        Onsets.Add(new HitsoundOnset { At = at, Gain = gain, MaxVol = singleVolume });
    }

    internal void Finish()
    {
        if (!unordered) return;
        Onsets.Sort(static (a, b) => a.At.CompareTo(b.At));
        int write = 0;
        for (int i = 0; i < Onsets.Count; i++)
        {
            var cur = Onsets[i];
            if (write > 0 && Onsets[write - 1].At == cur.At)
            {
                var prev = Onsets[write - 1];
                prev.Gain += cur.Gain;
                if (cur.MaxVol > prev.MaxVol) prev.MaxVol = cur.MaxVol;
                Onsets[write - 1] = prev;
            }
            else Onsets[write++] = cur;
        }
        if (write < Onsets.Count) Onsets.RemoveRange(write, Onsets.Count - write);
        unordered = false;
    }

    // First onset at or after a frame.
    internal int Find(long frame)
    {
        int lo = 0, hi = Onsets.Count;
        while (lo < hi)
        {
            int m = lo + ((hi - lo) >> 1);
            if (Onsets[m].At < frame) lo = m + 1;
            else hi = m;
        }
        return lo;
    }
}

// A clip cut into blocks and transformed. Left is the real part and right the imaginary part. The onsets are real, so
// one complex product carries both channels.
internal sealed class HitsoundSpectrum
{
    internal readonly int Block;
    internal readonly float[][] Parts;

    internal HitsoundSpectrum(HitsoundPcm pcm, int block, HitsoundFft fft)
    {
        Block = block;
        Parts = new float[(pcm.Frames + block - 1) / block][];
        for (int p = 0; p < Parts.Length; p++)
        {
            var part = Parts[p] = new float[fft.Size * 2];
            int count = Math.Min(block, pcm.Frames - p * block);
            for (int i = 0; i < count; i++)
            {
                int s = (p * block + i) * pcm.Channels;
                part[i * 2] = pcm.Samples[s];
                part[i * 2 + 1] = pcm.Samples[s + pcm.Channels - 1];
            }
            fft.Run(part, false);
        }
    }
}

internal sealed unsafe class HitsoundFft
{
    internal readonly int Size;
    private readonly int[] reversed;
    private readonly float[] cos, sin;

    internal HitsoundFft(int atLeast)
    {
        int bits = 1;
        while (1 << bits < atLeast) bits++;
        Size = 1 << bits;
        reversed = new int[Size];
        for (int i = 1; i < Size; i++) reversed[i] = reversed[i >> 1] >> 1 | (i & 1) << (bits - 1);
        cos = new float[Size / 2];
        sin = new float[Size / 2];
        for (int i = 0; i < Size / 2; i++)
        {
            cos[i] = (float)Math.Cos(2 * Math.PI * i / Size);
            sin[i] = (float)-Math.Sin(2 * Math.PI * i / Size);
        }
    }

    private static HitsoundFft last;

    // Main thread. The tables never change, so every plan can share them.
    internal static HitsoundFft For(int atLeast) =>
        last != null && last.Size >= atLeast && last.Size / 2 < atLeast ? last : last = new HitsoundFft(atLeast);

    // What Run gives for one real sample in an empty block. Each stage fills the other half of what the last one made,
    // with the same products, so the block needs no clearing.
    internal void Impulse(float[] x, int at, float gain)
    {
        int j = reversed[at];
        fixed (float* px = x, pcos = cos, psin = sin)
        {
            px[j * 2] = gain;
            px[j * 2 + 1] = 0;
            for (int half = 1; half < Size; half <<= 1)
            {
                float* low = px + (j & -half & ~half) * 2, high = low + half * 2;
                if ((j & half) == 0)
                {
                    Buffer.MemoryCopy(low, high, half * 8, half * 8);
                    continue;
                }
                int step = Size / (half << 1);
                for (int k = 0; k < half; k++, low += 2, high += 2)
                {
                    float wr = pcos[k * step], wi = psin[k * step], br = high[0], bi = high[1];
                    // Run turns by exactly 90 degrees here.
                    if (half == 2 && k == 1) { wr = 0; wi = -1; }
                    float r = br * wr - bi * wi;
                    float im = br * wi + bi * wr;
                    low[0] = r;
                    low[1] = im;
                    high[0] = -r;
                    high[1] = -im;
                }
            }
        }
    }

    // In place, interleaved real and imaginary parts. The inverse is not scaled.
    internal void Run(float[] x, bool inverse)
    {
        int n = Size;
        int len = n * 2;
        fixed (float* px = x, pcos = cos, psin = sin)
        fixed (int* prev = reversed)
        {
            for (int i = 0; i < n; i++)
            {
                int j = prev[i];
                if (j <= i) continue;
                int ii = i * 2, jj = j * 2;
                float tr = px[ii], ti = px[ii + 1];
                px[ii] = px[jj];
                px[ii + 1] = px[jj + 1];
                px[jj] = tr;
                px[jj + 1] = ti;
            }
            if (n >= 2)
            {
                for (int a = 0; a < len; a += 4)
                {
                    float ar = px[a], ai = px[a + 1], br = px[a + 2], bi = px[a + 3];
                    px[a] = ar + br;
                    px[a + 1] = ai + bi;
                    px[a + 2] = ar - br;
                    px[a + 3] = ai - bi;
                }
            }
            if (n >= 4)
            {
                if (inverse)
                {
                    for (int a = 0; a < len; a += 8)
                    {
                        float a0r = px[a], a0i = px[a + 1], b0r = px[a + 4], b0i = px[a + 5];
                        px[a] = a0r + b0r;
                        px[a + 1] = a0i + b0i;
                        px[a + 4] = a0r - b0r;
                        px[a + 5] = a0i - b0i;
                        float a1r = px[a + 2], a1i = px[a + 3], b1r = px[a + 6], b1i = px[a + 7];
                        px[a + 2] = a1r - b1i;
                        px[a + 3] = a1i + b1r;
                        px[a + 6] = a1r + b1i;
                        px[a + 7] = a1i - b1r;
                    }
                }
                else
                {
                    for (int a = 0; a < len; a += 8)
                    {
                        float a0r = px[a], a0i = px[a + 1], b0r = px[a + 4], b0i = px[a + 5];
                        px[a] = a0r + b0r;
                        px[a + 1] = a0i + b0i;
                        px[a + 4] = a0r - b0r;
                        px[a + 5] = a0i - b0i;
                        float a1r = px[a + 2], a1i = px[a + 3], b1r = px[a + 6], b1i = px[a + 7];
                        px[a + 2] = a1r + b1i;
                        px[a + 3] = a1i - b1r;
                        px[a + 6] = a1r - b1i;
                        px[a + 7] = a1i + b1r;
                    }
                }
            }
            for (int half = 4; half < n; half <<= 1)
            {
                int step = n / (half << 1);
                int span = half << 1;
                int stride = span << 1;
                for (int k = 0; k < half; k++)
                {
                    int tw = k * step;
                    float wr = pcos[tw], wi = inverse ? -psin[tw] : psin[tw];
                    for (int a = k << 1; a < len; a += stride)
                    {
                        int b = a + span;
                        float br = px[b], bi = px[b + 1];
                        float r = br * wr - bi * wi;
                        float im = br * wi + bi * wr;
                        float ar = px[a], ai = px[a + 1];
                        px[b] = ar - r;
                        px[b + 1] = ai - im;
                        px[a] = ar + r;
                        px[a + 1] = ai + im;
                    }
                }
            }
        }
    }
}

// Adds up every hit of a level, however many overlap: the onsets of a clip convolved with the clip, block by block.
// The cost depends on the length of the clips and not on the number of hits.
internal sealed unsafe class HitsoundConvolver
{
    internal const int VolStepShift = 6; // Matches HitsoundLeveler.Step == 64.
    internal const int VolStep = 1 << VolStepShift;

    private readonly HitsoundTrain[] trains;
    private readonly HitsoundFft fft;
    private readonly int block, history, blockChunks;
    private readonly float[] sum, tail, stage, blockChunkVol;
    private float[] outChunkVol;
    private long next = long.MinValue;
    private long stageStart = long.MinValue;
    private bool tailActive;

    // Max single-hit volume for each 64-sample chunk of the most recent Render call (0 when no hit landed).
    internal float[] ChunkVolumes => outChunkVol;
    internal readonly float SoloLow, SoloHigh;

    // Main thread. Allocates everything that Render needs.
    internal HitsoundConvolver(ICollection<HitsoundTrain> source, int block, int rate)
    {
        this.block = block > 0 ? block : 1024;
        blockChunks = (this.block + VolStep - 1) >> VolStepShift;
        fft = HitsoundFft.For(this.block * 2);
        trains = new HitsoundTrain[source.Count];
        source.CopyTo(trains, 0);
        history = 1;
        foreach (var train in trains)
        {
            if (train.Clip.Spectrum?.Block != this.block)
                train.Clip.Spectrum = new HitsoundSpectrum(train.Clip, this.block, fft);
            train.Spectrum = train.Clip.Spectrum;
            if (train.Clip.SoloLow == 0) HitsoundLeveler.Measure(train.Clip, rate);
            SoloLow = Math.Max(SoloLow, train.Clip.SoloLow);
            SoloHigh = Math.Max(SoloHigh, train.Clip.SoloHigh);
            int parts = train.Spectrum.Parts.Length;
            history = Math.Max(history, parts);
            train.Input = new float[parts][];
            // No more blocks than onsets can be filled at once. A long clip that plays once needs a single buffer.
            train.Free = new float[Math.Min(parts, train.Onsets.Count)][];
            train.FreeCount = train.Free.Length;
            for (int i = 0; i < train.Free.Length; i++) train.Free[i] = new float[fft.Size * 2];
        }
        sum = new float[fft.Size * 2];
        tail = new float[this.block * 2];
        stage = new float[this.block * 2];
        blockChunkVol = new float[blockChunks];
        outChunkVol = new float[Math.Max(blockChunks, 64)];
    }

    // Adds stereo frames for any callback block size without allocating.
    internal bool Render(float[] output, int channels, long start)
    {
        if (channels <= 0 || output.Length < channels) return false;
        int frames = output.Length / channels;
        int outChunks = (frames + VolStep - 1) >> VolStepShift;
        if (outChunkVol.Length < outChunks) outChunkVol = new float[outChunks];
        if (frames == block)
        {
            RenderBlock(output, 0, channels, start);
            Array.Copy(blockChunkVol, 0, outChunkVol, 0, blockChunks);
            return true;
        }
        Array.Clear(outChunkVol, 0, outChunks);
        if (frames > block && frames % block == 0)
        {
            for (int offset = 0; offset < frames; offset += block)
            {
                RenderBlock(output, offset * channels, channels, start + offset);
                for (int c = 0; c < blockChunks; c++)
                {
                    int dstChunk = (offset + (c << VolStepShift)) >> VolStepShift;
                    if (dstChunk < outChunks && blockChunkVol[c] > outChunkVol[dstChunk])
                        outChunkVol[dstChunk] = blockChunkVol[c];
                }
            }
            return true;
        }
        // Fallback for drivers whose callback frame count differs from GetDSPBufferSize.
        int written = 0;
        while (written < frames)
        {
            long pos = start + written;
            long aligned = FloorDiv(pos, block) * block;
            if (aligned != stageStart)
            {
                Array.Clear(stage, 0, stage.Length);
                RenderBlock(stage, 0, 2, aligned);
                stageStart = aligned;
            }
            int inBlock = (int)(pos - aligned);
            int take = Math.Min(block - inBlock, frames - written);
            int dst = written * channels;
            int src = inBlock * 2;
            if (channels == 1)
            {
                for (int i = 0; i < take; i++, dst++, src += 2)
                    output[dst] += (stage[src] + stage[src + 1]) * .5f;
            }
            else
            {
                for (int i = 0; i < take; i++, dst += channels, src += 2)
                {
                    output[dst] += stage[src];
                    output[dst + 1] += stage[src + 1];
                }
            }
            int firstSrcChunk = inBlock >> VolStepShift;
            int lastSrcChunk = (inBlock + take - 1) >> VolStepShift;
            for (int sc = firstSrcChunk; sc <= lastSrcChunk; sc++)
            {
                float v = blockChunkVol[sc];
                if (v <= 0) continue;
                int relFrame = Math.Max(inBlock, sc << VolStepShift) - inBlock;
                int dc = (written + relFrame) >> VolStepShift;
                if (dc < outChunks && v > outChunkVol[dc]) outChunkVol[dc] = v;
            }
            written += take;
        }
        return true;
    }

    private static long FloorDiv(long a, long b)
    {
        long q = a / b;
        return (a ^ b) < 0 && q * b != a ? q - 1 : q;
    }

    private void RenderBlock(float[] output, int offset, int channels, long start)
    {
        if (start != next)
        {
            // Started or moved: rebuild only the history blocks each clip actually spans.
            if (tailActive) { Array.Clear(tail, 0, tail.Length); tailActive = false; }
            foreach (var train in trains)
            {
                for (int i = 0; i < train.Input.Length; i++) Release(train, i);
                train.Slot = 0;
                train.Cursor = train.Find(start - (long)train.Spectrum.Parts.Length * block);
            }
            for (int back = history; back > 0; back--)
                Load(start - (long)back * block, back);
            Combine(null, 0, 0);
        }
        Load(start, 0);
        Combine(output, offset, channels);
        next = start + block;
    }

    private static void Release(HitsoundTrain train, int slot)
    {
        ref var x = ref train.Input[slot];
        if (x == null) return;
        train.Free[train.FreeCount++] = x;
        x = null;
    }

    private void Load(long start, int back)
    {
        long endFrame = start + block;
        if (back == 0) Array.Clear(blockChunkVol, 0, blockChunks);
        foreach (var train in trains)
        {
            int len = train.Spectrum.Parts.Length;
            if (back > len) continue;
            int slot = train.Slot + 1;
            if (slot == len) slot = 0;
            train.Slot = slot;

            var onsets = train.Onsets;
            int count = onsets.Count;
            int i = train.Cursor;
            while (i < count && onsets[i].At < start) i++;
            int end = i;
            while (end < count && onsets[end].At < endFrame) end++;
            train.Cursor = end;

            Release(train, slot);
            if (i == end) continue;
            var x = train.Input[slot] = train.Free[--train.FreeCount];
            bool single = end - i == 1;
            if (single) fft.Impulse(x, (int)(onsets[i].At - start), onsets[i].Gain);
            else Array.Clear(x, 0, x.Length);
            if (back == 0)
            {
                for (; i < end; i++)
                {
                    var onset = onsets[i];
                    int rel = (int)(onset.At - start);
                    if (!single) x[rel * 2] = onset.Gain;
                    int chunk = rel >> VolStepShift;
                    if (onset.MaxVol > blockChunkVol[chunk]) blockChunkVol[chunk] = onset.MaxVol;
                }
            }
            else if (!single)
            {
                for (; i < end; i++)
                {
                    var onset = onsets[i];
                    x[(int)(onset.At - start) * 2] = onset.Gain;
                }
            }
            if (!single) fft.Run(x, false);
        }
    }

    private void Combine(float[] output, int offset, int channels)
    {
        bool any = false;
        int sumLen = sum.Length;
        fixed (float* py = sum)
        {
            foreach (var train in trains)
            {
                var parts = train.Spectrum.Parts;
                int len = parts.Length;
                int baseSlot = train.Slot;
                for (int p = 0; p < len; p++)
                {
                    int s = baseSlot - p;
                    if (s < 0) s += len;
                    var input = train.Input[s];
                    if (input == null) continue;
                    fixed (float* px = input, ph = parts[p])
                    {
                        if (!any)
                        {
                            any = true;
                            for (int i = 0; i < sumLen; i += 2)
                            {
                                float a = px[i], b = px[i + 1], c = ph[i], d = ph[i + 1];
                                py[i] = a * c - b * d;
                                py[i + 1] = a * d + b * c;
                            }
                        }
                        else
                        {
                            for (int i = 0; i < sumLen; i += 2)
                            {
                                float a = px[i], b = px[i + 1], c = ph[i], d = ph[i + 1];
                                py[i] += a * c - b * d;
                                py[i + 1] += a * d + b * c;
                            }
                        }
                    }
                }
            }
        }
        if (!any)
        {
            if (tailActive)
            {
                if (output != null)
                {
                    if (channels == 1)
                    {
                        for (int i = 0; i < block; i++)
                            output[offset + i] += (tail[i * 2] + tail[i * 2 + 1]) * .5f;
                    }
                    else
                    {
                        for (int i = 0, dst = offset; i < block; i++, dst += channels)
                        {
                            output[dst] += tail[i * 2];
                            output[dst + 1] += tail[i * 2 + 1];
                        }
                    }
                }
                Array.Clear(tail, 0, tail.Length);
                tailActive = false;
            }
            return;
        }
        float scale = 1f / fft.Size;
        fft.Run(sum, true);
        if (output != null)
        {
            if (tailActive)
            {
                if (channels == 1)
                {
                    for (int i = 0; i < block; i++)
                    {
                        float l = tail[i * 2] + sum[i * 2] * scale;
                        float r = tail[i * 2 + 1] + sum[i * 2 + 1] * scale;
                        output[offset + i] += (l + r) * .5f;
                    }
                }
                else
                {
                    for (int i = 0, dst = offset; i < block; i++, dst += channels)
                    {
                        output[dst] += tail[i * 2] + sum[i * 2] * scale;
                        output[dst + 1] += tail[i * 2 + 1] + sum[i * 2 + 1] * scale;
                    }
                }
            }
            else if (channels == 1)
            {
                float halfScale = scale * .5f;
                for (int i = 0; i < block; i++)
                    output[offset + i] += (sum[i * 2] + sum[i * 2 + 1]) * halfScale;
            }
            else
            {
                for (int i = 0, dst = offset; i < block; i++, dst += channels)
                {
                    output[dst] += sum[i * 2] * scale;
                    output[dst + 1] += sum[i * 2 + 1] * scale;
                }
            }
        }
        int tailBase = block * 2;
        for (int i = 0; i < tail.Length; i++) tail[i] = sum[tailBase + i] * scale;
        tailActive = true;
    }
}

// Controls dense low-end tail buildup and extreme mega-wall energy in two bands (<350 Hz / >=350 Hz)
// so single hits and fast patterns stay crisp and punchy like vanilla, while mega-walls never pin the limiter.
internal sealed class HitsoundLeveler
{
    private const int Step = HitsoundConvolver.VolStep;
    private const float LowRmsCap = .48f;
    private const float HighRmsCap = .68f;
    private const float MinGain = 1e-6f;
    private const float MinVol = .01f;
    private readonly float dcPole, lpfA, lpfB, atkA, atkB, relA, relB, volDecay;
    private readonly int volHoldSteps;
    private float lastInL, lastInR, lastOutL, lastOutR;
    private float lpfL, lpfR;
    private float envLow, envHigh, gainLow = 1f, gainHigh = 1f;
    private float volEnv, holdMaxVol, lastChunkRms;
    private int holdLeft;

    internal HitsoundLeveler(int rate)
    {
        // 5 Hz DC blocker removes accumulated DC in mega-walls while leaving sub-bass kicks transparent.
        dcPole = (float)Math.Exp(-2 * Math.PI * 5 / rate);
        // 350 Hz complementary 1-pole crossover separates low-end tail buildup from attack transients.
        lpfA = (float)Math.Exp(-2 * Math.PI * 350 / rate);
        lpfB = 1f - lpfA;
        // 2 ms attack / 15 ms release tracks bursts quickly and recovers immediately after a wall ends.
        atkA = (float)Math.Exp(-Step / (rate * .002));
        atkB = 1f - atkA;
        relA = (float)Math.Exp(-Step / (rate * .015));
        relB = 1f - relA;
        // Track SetHitsound volume changes smoothly (~25 ms decay after a ~35 ms peak hold for mixed accents).
        volDecay = (float)Math.Exp(-Step / (rate * .025));
        volHoldSteps = Math.Max(1, (int)Math.Round(rate * .035 / Step));
    }

    internal void Reset()
    {
        lastInL = lastInR = lastOutL = lastOutR = 0;
        lpfL = lpfR = 0;
        envLow = envHigh = 0;
        gainLow = gainHigh = 1f;
        volEnv = holdMaxVol = lastChunkRms = 0;
        holdLeft = 0;
    }

    // The loudest level that one hit at full volume reaches in each band. The margin covers other chunk alignments.
    internal static void Measure(HitsoundPcm clip, int rate)
    {
        var leveler = new HitsoundLeveler(rate);
        var chunk = new float[Step * clip.Channels];
        float low = 1e-9f, high = 1e-9f;
        for (int at = 0; at < clip.Samples.Length; at += chunk.Length)
        {
            int count = Math.Min(chunk.Length, clip.Samples.Length - at);
            Array.Clear(chunk, 0, chunk.Length);
            Array.Copy(clip.Samples, at, chunk, 0, count);
            leveler.Run(chunk, clip.Channels);
            low = Math.Max(low, leveler.envLow);
            high = Math.Max(high, leveler.envHigh);
        }
        clip.SoloLow = low * 1.05f;
        clip.SoloHigh = high * 1.05f;
    }

    // A lone hit passes unchanged. The ceiling falls back to the cap as more hits pile up.
    private static float Ceiling(float cap, float solo, float env) =>
        solo <= cap ? cap : env <= solo ? solo : Math.Max(cap, solo * solo / env);

    internal void Run(float[] output, int channels, float[] chunkVol = null, float soloLow = 0, float soloHigh = 0)
    {
        int frames = output.Length / channels;
        Span<float> lowL = stackalloc float[Step];
        Span<float> highL = stackalloc float[Step];
        Span<float> lowR = channels > 1 ? stackalloc float[Step] : default;
        Span<float> highR = channels > 1 ? stackalloc float[Step] : default;

        for (int at = 0, chunk = 0; at < frames; at += Step, chunk++)
        {
            int count = Math.Min(Step, frames - at);
            float v = chunkVol != null && chunk < chunkVol.Length ? chunkVol[chunk] : 0f;
            if (gainLow == 1f && gainHigh == 1f && lastInL == 0f && lastInR == 0f &&
                lastOutL == 0f && lastOutR == 0f && lpfL == 0f && lpfR == 0f)
            {
                bool silent = true;
                if (channels == 1)
                {
                    for (int i = 0; i < count; i++) if (output[at + i] != 0f) { silent = false; break; }
                }
                else
                {
                    for (int i = 0, idx = at * channels; i < count; i++, idx += channels)
                        if (output[idx] != 0f || output[idx + 1] != 0f) { silent = false; break; }
                }
                if (silent)
                {
                    envLow *= relA;
                    envHigh *= relA;
                    if (envLow < 1e-20f) envLow = 0f;
                    if (envHigh < 1e-20f) envHigh = 0f;
                    AdvanceVol(v, lastChunkRms);
                    lastChunkRms = 0f;
                    continue;
                }
            }
            bool unityStart = gainLow == 1f && gainHigh == 1f;
            float sumLowSq = 0f, sumHighSq = 0f;
            if (channels == 1)
            {
                for (int i = 0; i < count; i++)
                {
                    float x = output[at + i];
                    if (!float.IsFinite(x)) x = 0f;
                    lastOutL = x - lastInL + dcPole * lastOutL;
                    lastInL = x;
                    lpfL = lpfA * lpfL + lpfB * lastOutL;
                    float hi = lastOutL - lpfL;
                    lowL[i] = lpfL;
                    highL[i] = hi;
                    if (unityStart) output[at + i] = lastOutL;
                    sumLowSq += lpfL * lpfL;
                    sumHighSq += hi * hi;
                }
            }
            else
            {
                for (int i = 0, idx = at * channels; i < count; i++, idx += channels)
                {
                    float l = output[idx];
                    float r = output[idx + 1];
                    if (!float.IsFinite(l)) l = 0f;
                    if (!float.IsFinite(r)) r = 0f;
                    lastOutL = l - lastInL + dcPole * lastOutL;
                    lastOutR = r - lastInR + dcPole * lastOutR;
                    lastInL = l;
                    lastInR = r;
                    lpfL = lpfA * lpfL + lpfB * lastOutL;
                    lpfR = lpfA * lpfR + lpfB * lastOutR;
                    float hiL = lastOutL - lpfL;
                    float hiR = lastOutR - lpfR;
                    lowL[i] = lpfL;
                    highL[i] = hiL;
                    lowR[i] = lpfR;
                    highR[i] = hiR;
                    if (unityStart)
                    {
                        output[idx] = lastOutL;
                        output[idx + 1] = lastOutR;
                    }
                    sumLowSq += lpfL * lpfL + lpfR * lpfR;
                    sumHighSq += hiL * hiL + hiR * hiR;
                }
            }
            if (Math.Abs(lastOutL) < 1e-20f) lastOutL = 0f;
            if (Math.Abs(lastOutR) < 1e-20f) lastOutR = 0f;
            if (Math.Abs(lpfL) < 1e-20f) lpfL = 0f;
            if (Math.Abs(lpfR) < 1e-20f) lpfR = 0f;

            float norm = 1f / (count * (channels == 1 ? 1f : 2f));
            float rmsLow = (float)Math.Sqrt(sumLowSq * norm);
            float rmsHigh = (float)Math.Sqrt(sumHighSq * norm);
            envLow = rmsLow > envLow ? atkA * envLow + atkB * rmsLow : relA * envLow + relB * rmsLow;
            envHigh = rmsHigh > envHigh ? atkA * envHigh + atkB * rmsHigh : relA * envHigh + relB * rmsHigh;

            float effectiveVol = AdvanceVol(v, lastChunkRms);
            lastChunkRms = Math.Max(rmsLow, rmsHigh);

            float lowCap = Ceiling(LowRmsCap * effectiveVol, soloLow * effectiveVol, envLow);
            float highCap = Ceiling(HighRmsCap * effectiveVol, soloHigh * effectiveVol, envHigh);
            float targetLow = envLow > lowCap ? Math.Max(MinGain, lowCap / envLow) : 1f;
            float targetHigh = envHigh > highCap ? Math.Max(MinGain, highCap / envHigh) : 1f;

            if (!unityStart || targetLow != 1f || targetHigh != 1f)
            {
                float gl = gainLow, sl = (targetLow - gainLow) / count;
                float gh = gainHigh, sh = (targetHigh - gainHigh) / count;
                if (channels == 1)
                {
                    for (int i = 0; i < count; i++)
                    {
                        gl += sl;
                        gh += sh;
                        output[at + i] = lowL[i] * gl + highL[i] * gh;
                    }
                }
                else
                {
                    for (int i = 0, idx = at * channels; i < count; i++, idx += channels)
                    {
                        gl += sl;
                        gh += sh;
                        output[idx] = lowL[i] * gl + highL[i] * gh;
                        output[idx + 1] = lowR[i] * gl + highR[i] * gh;
                    }
                }
            }
            gainLow = targetLow;
            gainHigh = targetHigh;
        }
    }

    private float AdvanceVol(float v, float prevRms)
    {
        if (v > 0f)
        {
            float clamped = Math.Min(1f, v);
            if (clamped >= volEnv || (holdLeft == 0 && prevRms <= LowRmsCap * clamped))
            {
                volEnv = clamped;
                holdMaxVol = 0f;
                holdLeft = volHoldSteps;
            }
            else
            {
                if (clamped > holdMaxVol) holdMaxVol = clamped;
                if (holdLeft > 0) holdLeft--;
                if (holdLeft == 0)
                {
                    volEnv = Math.Max(holdMaxVol, volEnv * volDecay);
                    if (volEnv <= holdMaxVol + 1e-4f)
                    {
                        volEnv = holdMaxVol;
                        holdMaxVol = 0f;
                        holdLeft = volHoldSteps;
                    }
                }
            }
        }
        else if (holdLeft > 0)
        {
            holdLeft--;
            if (holdLeft == 0 && holdMaxVol > 0f)
                volEnv = Math.Max(holdMaxVol, volEnv * volDecay);
        }
        else if (holdMaxVol > 0f)
        {
            volEnv = Math.Max(holdMaxVol, volEnv * volDecay);
            if (volEnv <= holdMaxVol + 1e-4f)
            {
                volEnv = holdMaxVol;
                holdMaxVol = 0f;
            }
        }
        return volEnv > 0f ? Math.Clamp(volEnv, MinVol, 1f) : 1f;
    }
}
