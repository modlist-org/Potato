using System;
using System.Collections.Generic;

namespace Potato;

internal readonly struct PoseStamp
{
    internal readonly int Revision, Attempt, CurrentId;
    internal readonly double Song, Clock;
    internal readonly float Unity;

    internal PoseStamp(int revision, int attempt, int currentId, double song, double clock, float unity)
    {
        Revision = revision;
        Attempt = attempt;
        CurrentId = currentId;
        Song = song;
        Clock = clock;
        Unity = unity;
    }
}

internal sealed partial class VirtualFloorStore
{
    internal PoseStamp StampPose(double song) =>
        new(Revision, AttemptVersion, currentId, song, Clock(song), unityTime);

    // Activated ranges that can still move, or that a recent stamp has not seen.
    private struct Running
    {
        internal int Lo, Hi, Stride, Serial;
        internal double Song, End;
    }

    private readonly RefList<Running> running = new();

    // One block of 32 tiles after a full scan at Song: no animation starts before Next, and every started one ends by Busy.
    private struct Quiet
    {
        internal int Block, Epoch, Recolored;
        internal uint Tint;
        internal double Song, Next, Busy;
        internal bool Painted;
    }

    private readonly Quiet[] quiet = new Quiet[1024];
    private double pruned = double.NegativeInfinity, nextPrune = double.NegativeInfinity;
    private float longest, scrubSpan;
    private int activated = -1, stable, recolored;
    private bool linked, pulsing;

    private static bool Pulses(TrackColorType mode) => mode is not (TrackColorType.Single or TrackColorType.Stripes);

    private void IndexPoseChanges()
    {
        linked = pulsing = false;
        foreach (var a in animations) linked |= a.In == TrackAnimationType.Extend || a.Out == TrackAnimationType2.Retract;
        foreach (var p in paints) pulsing |= Pulses(p.Mode);
        foreach (var r in ranges.Values)
            pulsing |= r.Descriptor.Type == ADOFAI.LevelEventType.RecolorTrack && Pulses(r.Paint.Mode);
        // shortcut: more than 65,536 ranges live within one second grow this list; raise the cap if a chart does that.
        int capacity = Math.Min(journal.Capacity, 65536);
        if (running.Capacity < capacity) running.Capacity = capacity;
    }

    private void ClearRunning()
    {
        running.Clear();
        pruned = nextPrune = double.NegativeInfinity;
        scrubSpan = 0;
        recolored = 0;
    }

    private void TrackActivation(Range range, double song, double clock, bool scrub, bool complete)
    {
        // Any other revision change since the last activation invalidates older stamps.
        if (Revision != activated) stable = Revision;
        activated = ++Revision;
        var d = range.Descriptor;
        bool recolor = d.Type == ADOFAI.LevelEventType.RecolorTrack;
        if (recolor) recolored = serial;
        double end = clock + range.Duration;
        if (scrub)
        {
            // A scrub also restarts the tile's older tweens. Stamps never span the seek, so finished work needs no entry.
            scrubSpan = Math.Max(scrubSpan, range.Duration);
            if (complete) return;
            end = clock + Math.Max(scrubSpan, longest);
        }
        running.Add(new Running { Lo = d.Lo, Hi = d.Hi, Stride = recolor && scrub ? 1 : d.Stride, Serial = serial,
            Song = song, End = Math.Max(end, Clock(frameSong)) });
    }

    private void PruneRunning()
    {
        if (running.Count == 0 || tweenTime < nextPrune) return;
        nextPrune = tweenTime + .25;
        pruned = tweenTime - .5;
        int write = 0;
        for (int i = 0; i < running.Count; i++)
            if (running[i].End > pruned) running[write++] = running[i];
        running.Trim(write);
    }

    // Animation starts are final only for recorded frames. A paused or extrapolated time can still move them.
    private bool Recorded(double song, double clock)
    {
        if (song <= scrubTime) return true;
        int lo = 0, hi = frames.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (frames[mid].Song < song) lo = mid + 1; else hi = mid;
        }
        return lo < frames.Count && frames[lo].Song == song && frames[lo].Clock == clock;
    }

    // False means every ID in the range must be evaluated.
    internal bool TryPoseChanges(in PoseStamp since, double song, int first, int end, Span<uint> dirty) =>
        TryPoseChanges(since, song, first, end, dirty, dirty);

    // A tile that is only in tint keeps its whole pose apart from Color, TopGlow and BottomGlow.
    internal bool TryPoseChanges(in PoseStamp since, double song, int first, int end, Span<uint> dirty, Span<uint> tint)
    {
        if (first < 0 || end <= first || end > Count || end - first > 256) throw new ArgumentOutOfRangeException(nameof(first));
        dirty = dirty.Slice(0, (end - first + 31) / 32);
        tint = tint.Slice(0, dirty.Length);
        double clock = Clock(song);
        if (!applied || capped || frames.Count == 0 || since.Attempt != AttemptVersion ||
            since.Revision < (Revision == activated ? stable : Revision) || since.Clock <= pruned ||
            song != frameSong || song < since.Song || clock < since.Clock || unityTime < since.Unity ||
            !Recorded(song, clock) || !Recorded(since.Song, since.Clock)) return false;
        int seen = serial - (Revision - since.Revision);
        // A late event can change where an already started Extend or Retract tile came from.
        if (linked && seen != serial)
            foreach (ref var r in running)
                if (r.Serial > seen && r.Song <= since.Song) return false;
        dirty.Clear();
        tint.Clear();
        foreach (ref var r in running)
        {
            if (r.Hi < first || r.Lo >= end || r.Serial <= seen && r.End <= since.Clock && r.Song <= since.Song) continue;
            int id = r.Lo >= first ? r.Lo : (int)(r.Lo + ((long)first - r.Lo + r.Stride - 1) / r.Stride * r.Stride);
            for (long i = id, last = Math.Min(r.Hi, end - 1); i <= last; i += r.Stride) Mark(dirty, (int)i - first);
        }
        for (int i = Math.Max(first, Math.Min(since.CurrentId, currentId) + 1), last = Math.Min(end - 1, Math.Max(since.CurrentId, currentId));
            i <= last; i++) Mark(dirty, i - first);
        if (streams.Count == 0 && !pulsing) return true;

        // Ordinary arrivals and departures last at most half a second. Skip the ones that ended long ago.
        int lo = 0, hi = streams.Count == 0 ? 0 : frames.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (frames[mid].Clock <= since.Clock - .6) lo = mid + 1; else hi = mid;
        }
        double settled = lo == 0 ? double.NegativeInfinity : frames[lo - 1].Song;
        int epoch = Revision - serial;
        for (int from = first; from < end;)
        {
            int block = from >> 5, stop = Math.Min(end, (block + 1) << 5);
            ref var q = ref quiet[block & (quiet.Length - 1)];
            bool known = q.Block == block + 1 && q.Epoch == epoch;
            bool still = known && q.Song <= since.Song && song < q.Next && q.Busy <= since.Clock;
            if (still && (!pulsing || q.Painted && q.Recolored == recolored))
            {
                uint bits = q.Tint >> (from & 31);
                if (stop - from < 32) bits &= (1u << (stop - from)) - 1;
                int word = (from - first) >> 5, shift = (from - first) & 31;
                tint[word] |= bits << shift;
                if (shift != 0 && bits >> (32 - shift) != 0) tint[word + 1] |= bits >> (32 - shift);
            }
            else Scan(ref q, still, from, stop, first, song, settled, seen, in since, dirty, tint);
            from = stop;
        }
        return true;
    }

    private void Scan(ref Quiet q, bool still, int from, int stop, int first, double song, double settled, int seen,
        in PoseStamp since, Span<uint> dirty, Span<uint> tint)
    {
        double next = double.PositiveInfinity, busy = since.Clock;
        uint pulses = 0;
        bool painted = true;
        int run = RunAt(from);
        for (int i = from; i < stop; i++)
        {
            while (run + 1 < runs.Count && runs[run + 1].First <= i) run++;
            ref var a = ref runs[run];
            bool moves = false;
            if (!still)
            {
                var anim = animations[a.Animation];
                if (anim.In != TrackAnimationType.None || anim.Out != TrackAnimationType2.None)
                {
                    var t = Times(i, in anim);
                    if (anim.In != TrackAnimationType.None)
                        moves = Moves(t.Appear, t.InDuration, song, settled, in since, ref next, ref busy);
                    if (anim.Out != TrackAnimationType2.None)
                        moves |= Moves(t.Disappear, t.OutDuration, song, settled, in since, ref next, ref busy);
                    if (moves) Mark(dirty, i - first);
                }
            }
            if (!pulsing || !Pulsing(i, a.Paint, seen, ref painted)) continue;
            pulses |= 1u << i;
            if (!moves) Mark(tint, i - first);
        }
        if ((from & 31) != 0 || stop != Math.Min(Count, (from | 31) + 1)) return;
        if (!still)
        {
            q.Block = (from >> 5) + 1;
            q.Epoch = Revision - serial;
            q.Song = song;
            q.Next = next;
            q.Busy = busy;
        }
        q.Tint = pulses;
        q.Painted = painted;
        q.Recolored = recolored;
    }

    private bool Moves(float threshold, float duration, double song, double settled, in PoseStamp since, ref double next, ref double busy)
    {
        if (threshold > song) { next = Math.Min(next, threshold); return false; }
        if (threshold <= settled && duration <= .5f) return false;
        double over = AnimationStart(threshold, ref duration) + duration;
        busy = Math.Max(busy, over);
        return threshold > since.Song || over > since.Clock;
    }

    // Clears sure when the answer can change without a new recolour.
    private bool Pulsing(int id, int paint, int seen, ref bool sure)
    {
        if (recolored == 0) return Pulses(paints[paint].Mode);
        var page = channelPages[(id >> 5) & 255];
        if (page == null) { sure = false; return true; }
        ref var last = ref page[id & 31];
        // Without a current checkpoint, assume the tile was recoloured to an animated type.
        bool current = last.Key == id + 1 && last.Epoch == Revision - serial;
        sure &= current && last.Serial >= recolored;
        return !current || last.Serial < Math.Min(seen, recolored) || Pulses(last.Channels.Paint.Mode);
    }

    private static void Mark(Span<uint> dirty, int bit) => dirty[bit >> 5] |= 1u << bit;
}
