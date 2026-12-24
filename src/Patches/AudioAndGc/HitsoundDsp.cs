using System;
using System.Collections.Generic;
using System.Threading;

namespace Potato;

// Immutable once published. All times and positions are output frames, never interleaved indices.
internal sealed class HitsoundPcm
{
    internal readonly float[] Samples;
    internal readonly int Channels, Frames;
    internal readonly float Peak;

    internal HitsoundPcm(float[] raw, int channels, int frequency, int rate)
    {
        Channels = Math.Min(channels, 2);
        foreach (float sample in raw) Peak = Math.Max(Peak, Math.Abs(sample));
        int frames = raw.Length / channels;
        Frames = Math.Max(1, checked((int)Math.Round((double)frames * rate / frequency)));
        if (frequency == rate && channels == Channels) { Samples = raw; return; }
        Samples = new float[checked(Frames * Channels)];
        for (int i = 0; i < Frames; i++)
        {
            double p = (double)i * frequency / rate;
            int a = (int)p;
            float frac = (float)(p - a);
            for (int ch = 0; ch < Channels; ch++)
            {
                float x = raw[a * channels + ch];
                float next = a + 1 < frames ? raw[(a + 1) * channels + ch] : 0;
                Samples[i * Channels + ch] = x + (next - x) * frac;
            }
        }
    }
}

internal struct HitsoundVoice
{
    internal HitsoundPcm Clip;
    internal long At, End;
    internal float Gain, Pitch;
    internal int Skip;
    internal bool Loop;

    internal HitsoundVoice(HitsoundPcm clip, long at, float gain, long end = long.MaxValue,
        bool loop = false, float pitch = 1, int skip = 0)
    {
        Clip = clip;
        At = at;
        Gain = gain;
        Pitch = pitch;
        Skip = skip;
        Loop = loop;
        End = loop ? end : Math.Min(end, at + (long)Math.Ceiling((clip.Frames - skip) / (double)pitch));
    }
}

internal sealed class HitsoundTimeline
{
    internal const int ExactHits = 10;
    internal readonly List<HitsoundVoice> Events = new();
    internal readonly int Window;
    internal long MaxLength { get; private set; }
    private bool unordered;
    private readonly Dictionary<HitsoundPcm, Run> recent = new();
    private Run last;

    // Delay collapsing a window until it actually exceeds the ordinary polyphony budget.
    private sealed class Run
    {
        internal HitsoundPcm Clip;
        internal readonly long[] Times = new long[ExactHits];
        internal float Gain;
        internal int Count;
    }

    internal HitsoundTimeline(int rate) => Window = (rate + 1999) / 2000;
    internal static long Frame(double time, int rate) => (long)Math.Round(time * rate);
    // PlayScheduled truncates fractional samples. Tolerate roundoff at exact frame boundaries.
    internal static long ScheduledFrame(double time, int rate) => (long)Math.Floor(time * rate + 1e-7);

    // Keep one open window per clip, including interleaved kick/hat bursts.
    internal void Add(HitsoundPcm pcm, long at, float volume, long end = long.MaxValue, int count = 1)
    {
        if (!(volume > 0) || !float.IsFinite(volume) || end <= at || count <= 0) return;
        if (end != long.MaxValue)
        {
            Append(new HitsoundVoice(pcm, at, volume, end, true));
            return;
        }
        if (last?.Clip != pcm && !recent.TryGetValue(pcm, out last))
            recent.Add(pcm, last = new Run { Clip = pcm });
        var run = last;
        if (run.Count != 0 && (run.Gain != volume || at < run.Times[0] || at - run.Times[0] >= Window))
            Flush(run);
        run.Gain = volume;
        if (run.Count == 0) run.Times[0] = at;
        if (count > run.Times.Length - run.Count) run.Count += Math.Min(int.MaxValue - run.Count, count);
        else
        {
            for (int i = 0; i < count; i++) run.Times[run.Count++] = at;
        }
    }

    private void Append(HitsoundVoice v)
    {
        if (Events.Count != 0 && v.At < Events[Events.Count - 1].At) unordered = true;
        MaxLength = Math.Max(MaxLength, v.End - v.At);
        Events.Add(v);
    }

    private void Flush(Run run)
    {
        if (run.Count > run.Times.Length)
        {
            int overlap = Math.Min(HitsoundDsp.MaxCopies, (run.Clip.Frames + Window - 1) / Window);
            float budget = .85f / (overlap * run.Clip.Peak);
            Append(new HitsoundVoice(run.Clip, run.Times[0], Math.Min(run.Gain * run.Count, budget)));
        }
        else
            for (int i = 0; i < run.Count;)
            {
                int first = i++;
                while (i < run.Count && run.Times[i] == run.Times[first]) i++;
                Append(new HitsoundVoice(run.Clip, run.Times[first], run.Gain * (i - first)));
            }
        run.Count = 0;
    }

    internal void Finish()
    {
        foreach (var run in recent.Values) Flush(run);
        if (unordered) Events.Sort(static (a, b) => a.At.CompareTo(b.At));
        last = null;
        recent.Clear();
    }
}

// PlaySound can be conditional, retimed or triggered manually. Only that bus needs a producer queue.
internal sealed class HitsoundTriggers
{
    private readonly HitsoundVoice[] ring = new HitsoundVoice[8192];
    private int read, write, outstanding, finished;

    // Only acknowledge a silent boundary after the last tail has left the previous callback.
    internal void AcknowledgeIdle() => Volatile.Write(ref finished, read);
    internal bool Drained => Volatile.Read(ref finished) == write;

    internal bool Push(HitsoundVoice voice)
    {
        if (Volatile.Read(ref outstanding) == ring.Length) return false;
        Interlocked.Increment(ref outstanding);
        ring[write & (ring.Length - 1)] = voice;
        Volatile.Write(ref write, unchecked(write + 1));
        return true;
    }

    internal void Consumed() => Interlocked.Decrement(ref outstanding);

    internal bool Pop(out HitsoundVoice voice)
    {
        if (read == Volatile.Read(ref write)) { voice = default; return false; }
        int slot = read & (ring.Length - 1);
        voice = ring[slot];
        ring[slot] = default;
        Volatile.Write(ref read, unchecked(read + 1));
        return true;
    }
}

internal sealed class HitsoundDsp
{
    private const int MaxVoices = 64;
    internal const int MaxCopies = 16;
    private readonly HitsoundVoice[] voices = new HitsoundVoice[MaxVoices];
    private readonly PriorityQueue<HitsoundVoice, long> pending;
    private int active, index, seen;
    private long previousEnd;
    private HitsoundTimeline timeline;
    private HitsoundTriggers triggers;
    private int generation;

    internal HitsoundDsp(bool live = false)
    {
        if (live) pending = new PriorityQueue<HitsoundVoice, long>(8192);
    }

    // Single main-thread publisher. Never wait in a callback, even if publication is preempted.
    internal void Publish(HitsoundTimeline plan, HitsoundTriggers queue = null)
    {
        Interlocked.Increment(ref generation);
        timeline = plan;
        triggers = queue;
        Interlocked.Increment(ref generation);
    }

    internal void Render(float[] output, int channels, long start, float listenerGain = 1)
    {
        Array.Clear(output, 0, output.Length);
        int version = Volatile.Read(ref generation);
        var plan = timeline;
        var queue = triggers;
        Thread.MemoryBarrier();
        if ((version & 1) != 0 || version != Volatile.Read(ref generation)) return;
        var events = plan?.Events;
        if (seen == version && Math.Abs(start - previousEnd) <= 1) start = previousEnd;
        if (seen != version || start != previousEnd && events != null)
        {
            Array.Clear(voices, 0, active);
            if (seen != version) pending?.Clear();
            active = index = 0;
            seen = version;
            int hi = events?.Count ?? 0;
            while (index < hi)
            {
                int m = index + ((hi - index) >> 1);
                if (events[m].At <= start - plan.MaxLength) index = m + 1;
                else hi = m;
            }
        }
        long end = previousEnd = start + output.Length / channels;
        if (events != null)
        {
            while (index < events.Count && events[index].At < end)
            {
                var v = events[index++];
                if (v.End > start) Start(v, output, channels, start);
            }
        }
        if (queue != null)
        {
            if (active == 0 && pending.Count == 0) queue.AcknowledgeIdle();
            while (pending.Count < 8192 && queue.Pop(out var item)) pending.Enqueue(item, item.At);
            while (pending.Count != 0 && pending.Peek().At < end)
            {
                var v = pending.Dequeue();
                queue.Consumed();
                if (v.End > start) Start(v, output, channels, start);
            }
        }
        if (active == 0) return;
        for (int i = active - 1; i >= 0; i--)
        {
            ref var v = ref voices[i];
            Mix(in v, output, channels, start, end);
            if (v.End > end) continue;
            v = voices[--active];
            voices[active] = default;
        }
        if (listenerGain != 1)
            for (int i = 0; i < output.Length; i++) output[i] *= listenerGain;
        int peak = 0;
        while (peak < output.Length && output[peak] >= -1f && output[peak] <= 1f) peak++;
        if (peak < output.Length) Limit(output);
        if (version != Volatile.Read(ref generation)) Array.Clear(output, 0, output.Length);
    }

    private static void Limit(float[] output)
    {
        for (int i = 0; i < output.Length; i++)
        {
            float x = output[i];
            if (x >= -.85f && x <= .85f) continue;
            if (!float.IsFinite(x)) output[i] = 0;
            else if (x > 0) output[i] = 1f - .0225f / (x - .7f);
            else output[i] = -1f - .0225f / (x + .7f);
        }
    }

    private void Start(HitsoundVoice v, float[] output, int channels, long start)
    {
        int slot = active, copies = 0, oldest = -1;
        for (int i = 0; i < active; i++)
        {
            ref var other = ref voices[i];
            if (other.End <= v.At) { slot = i; continue; }
            if (other.Loop || other.Clip != v.Clip) continue;
            copies++;
            if (oldest < 0 || other.At < voices[oldest].At) oldest = i;
        }
        // Reserve room for different transients and holds in a sustained wall of identical hits.
        if (copies >= MaxCopies && !v.Loop) slot = oldest;
        if (copies >= HitsoundTimeline.ExactHits && !v.Loop) v.Gain *= 2f / (float)Math.Sqrt(copies + 1);
        if (slot == MaxVoices)
        {
            slot = 0;
            for (int i = 1; i < active; i++)
                if (voices[i].End < voices[slot].End) slot = i;
        }
        if (slot == active) active++;
        else Mix(in voices[slot], output, channels, start, v.At);
        voices[slot] = v;
    }

    private static void Mix(in HitsoundVoice v, float[] dst, int channels, long start, long end)
    {
        long first = Math.Max(start, v.At);
        int count = (int)(Math.Min(v.End, end) - first);
        if (count <= 0) return;
        int d = (int)(first - start) * channels;
        var pcm = v.Clip;
        var src = pcm.Samples;
        float gain = v.Gain;
        int stride = pcm.Channels;
        double pos = v.Skip + (first - v.At) * (double)v.Pitch;
        if (channels == 2 && v.Pitch == 1 && !v.Loop)
        {
            int p = (int)pos * stride;
            if (stride == 1)
            {
                for (int i = 0; i < count; i++)
                {
                    float x = src[p++] * gain;
                    dst[d++] += x;
                    dst[d++] += x;
                }
            }
            else
                for (int i = 0; i < count * 2; i++) dst[d++] += src[p++] * gain;
            return;
        }
        if (v.Loop) pos %= pcm.Frames;
        for (int i = 0; i < count; i++, d += channels)
        {
            int frame = (int)pos;
            if (frame >= pcm.Frames) break;
            float f = (float)(pos - frame);
            int a = frame * stride, b = a + stride;
            if (v.Loop && b == src.Length) b = 0;
            float l = src[a] + f * ((b < src.Length ? src[b] : 0) - src[a]);
            float r = stride == 1 ? l : src[a + 1] + f * ((b < src.Length ? src[b + 1] : 0) - src[a + 1]);
            if (channels == 1) dst[d] += (l + r) * .5f * gain;
            else { dst[d] += l * gain; dst[d + 1] += r * gain; }
            pos += v.Pitch;
            if (v.Loop && pos >= pcm.Frames) pos -= pcm.Frames;
        }
    }
}
