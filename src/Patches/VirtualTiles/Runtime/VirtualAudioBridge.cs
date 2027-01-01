using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using static Potato.VirtualTileRuntime;

namespace Potato;

internal sealed partial class VirtualFloorStore
{
    // Scan only the two dense columns on ordinary runs. Stop at any floor needing the full rules below.
    internal int QueuePlainHits(int i, int until, double zero, double now, string name, float gain,
        double lead, string mid, double midLead, float pitch)
    {
        int rate = PotatoHitsoundPremixer.Rate;
        int window = PotatoHitsoundPremixer.Window;
        while (i < until && (flags[i - 1] & HasHold) == 0 &&
            (flags[i] & (HasHold | HasTaps | Free)) == 0 && ((flags[i] ^ flags[i - 1]) & Three) == 0)
        {
            bool spun = (flags[i - 1] & Mid) != 0;
            if ((flags[i] & Mid) != 0 || spun && i >= 2 && (flags[i - 2] & HasHold) != 0) { i++; continue; }
            double advance = spun ? midLead : lead;
            double at = zero + entryTime[i] / pitch - advance;
            int begin = i++;
            if (at <= now) continue;
            if (!spun || mid == name)
            {
                long sample = HitsoundTimeline.ScheduledFrame(at, rate);
                double bound = ((sample + window - 1e-7) / rate - zero + advance) * pitch;
                while (i < until && entryTime[i] < bound && (flags[i] & (Mid | HasHold | HasTaps | Free)) == 0 &&
                    ((flags[i] ^ flags[begin]) & Three) == 0) i++;
                // Only pre-collapse a run which would exceed the DSP's window budget.
                if (i - begin <= HitsoundTimeline.ExactHits)
                {
                    for (int j = begin; j < i; j++)
                        PotatoHitsoundPremixer.Queue(name, zero + entryTime[j] / pitch - advance, gain);
                    continue;
                }
            }
            PotatoHitsoundPremixer.Queue(spun ? mid : name, at, gain, count: i - begin);
        }
        return i;
    }
}

internal static class VirtualAudioBridge
{
    private readonly struct Sound
    {
        internal readonly string Name;
        internal readonly double At, End;
        internal readonly float Volume;
        internal Sound(string name, double at, float volume, double end = -1) =>
            (Name, At, Volume, End) = (name, at, volume, end);
    }

    private static IEnumerator<Sound> hits, holds;
    private static readonly PriorityQueue<double, double> stockWindow = new();
    private static int extra;
    private static scrConductor owner;
    private static int first, last;
    private static double start, offset, now;
    private static float pitch;
    private static bool premixed, pending;
    internal static bool Rendering { get; private set; }

    internal static void Reset()
    {
        ClearSchedule();
        PotatoHitsoundPremixer.DisposeAll(keepClips: true);
    }

    private static void ClearSchedule()
    {
        if (premixed) PotatoHitsoundPremixer.StopSounds();
        Rendering = premixed = pending = false;
        stockWindow.Clear();
        holds?.Dispose();
        hits?.Dispose();
        hits = holds = null;
        if (owner)
        {
            owner.extraTicksCountdown.Clear();
            if (AudioManager.Instance) AudioManager.Instance.StopAllSounds();
        }
        owner = null;
        extra = 0;
    }

    internal static void Retired(scrConductor c)
    {
        if (premixed && ReferenceEquals(owner, c) && !Running) pending = true;
    }

    internal static void PremixerChanged()
    {
        // The premixer may already have lost its owner to a stop before the editor entered pause.
        if (owner is not null) pending = true;
    }

    internal static bool Schedule(scrConductor __instance, ref bool ___playedHitSounds, ref double[] ___countdownTimes,
        ref int ___nextExtraTickToSchedule, ref int ___nextHitSoundToSchedule, ref int ___nextHoldSoundToSchedule)
    {
        if (!Live || __instance != ADOBase.conductor) return true;
        if (___playedHitSounds && !owner) AudioManager.Instance.StopAllSounds();
        ClearSchedule();
        ___playedHitSounds = true;
        var c = owner = __instance;
        c.extraTicksCountdown.Clear();
        // The stock loops stay in place for every other scene. Only this session owns the cursors.
        ___nextExtraTickToSchedule = ___nextHitSoundToSchedule = ___nextHoldSoundToSchedule = int.MaxValue;
        pending = !Running || !c.song || !(c.song.pitch > 0);
        if (pending) return false;
        Rendering = RendererAudio.TimelineActive;
        if (Rendering)
        {
            // Renderer reads these lists even when virtual play skipped the stock method.
            var fields = Traverse.Create(c);
            fields.Field("hitSoundsData").GetValue<System.Collections.IList>()?.Clear();
            fields.Field("holdSoundsData").GetValue<System.Collections.IList>()?.Clear();
        }
        if (!GCS.d_hitsounds) return false;
        first = (uint)GCS.checkpointNum >= Store.Count ? 1 : GCS.checkpointNum + 1;
        last = PortalId;
        pitch = c.song.pitch;
        now = c.dspTime;
        start = c.dspTimeSong;
        offset = c.addoffset / pitch;
        foreach (int i in VirtualAttachmentsBridge.Countdowns)
        {
            if (i < 1 || i < first || i >= last) continue;
            Store.Read(i, out var f);
            Store.Read(i + 1, out var next);
            for (int left = f.CountdownTicks; left > 0; left--)
            {
                double t = start + next.EntryTime / pitch - left * (c.crotchetAtStart / f.Speed) / pitch /
                    c.countdownSpeedMultiplier + offset;
                if (t > now) c.extraTicksCountdown.Add(new scrConductor.ExtraTickData(t, left - 1, f.Speed));
            }
        }
        premixed = !Rendering && PotatoHitsoundPremixer.Begin(c);
        if (Rendering)
        {
            // The Renderer collector owns countdown ticks and the ending cymbal.
            extra = c.extraTicksCountdown.Count;
        }
        else if (premixed)
        {
            using var notes = Hits(c);
            using var held = Holds(c);
            while (notes.MoveNext()) Queue(notes.Current);
            while (held.MoveNext()) Queue(held.Current);
            foreach (var tick in c.extraTicksCountdown)
                PotatoHitsoundPremixer.Queue("sndHat", tick.time, c.hitSoundVolume, priority: 10);
        }
        else
        {
            if (Main.Settings.PreloadBuiltInSounds) LoadClips(c);
            holds = Begin(Stock(Holds(c)));
            hits = Begin(Stock(Hits(c)));
        }
        if (c.playCountdownHihats && !c.fastTakeoff)
        {
            ___countdownTimes = new double[c.countdownTicks];
            for (int i = 0; i < c.countdownTicks; i++)
            {
                double t = c.GetCountdownTime(i);
                if (t <= now) continue;
                ___countdownTimes[i] = t;
                if (!Rendering && (premixed || ReserveStock(t)))
                    PotatoHitsoundPremixer.Countdown("sndHat", t, c.hitSoundGroup, c.hitSoundVolume, 10);
            }
        }
        if (!Rendering && c.playCountdownHihats && c.playEndingCymbal)
        {
            Store.Read(last, out var f);
            double t = start + f.EntryTime / pitch + offset;
            if (premixed || ReserveStock(t))
                PotatoHitsoundPremixer.Countdown("sndCymbalCrash", t, c.hitSoundGroup, c.hitSoundVolume, 10);
        }
        if (premixed) PotatoHitsoundPremixer.Commit();
        return false;
    }

    internal static IEnumerable<object> RenderSounds()
    {
        if (!Rendering || !GCS.d_hitsounds) yield break;
        foreach (var cursor in new[] { Hits(owner), Holds(owner) })
        using (cursor)
            while (cursor.MoveNext())
            {
                var s = cursor.Current;
                if (s.End <= 0 || s.End > s.At)
                    yield return RendererAudio.SongEvent(s.Name, s.At - start, s.End > 0 ? s.End - start : null, s.Volume);
            }
    }

    private static readonly string[] HoldStartNames = BuildHoldNames<HoldStartSound>("sndHeldbeatStart");
    private static readonly string[] HoldLoopNames = BuildHoldNames<HoldLoopSound>("sndHeldbeatLoop");
    private static readonly string[] HoldMidNames = BuildHoldNames<HoldMidSound>("sndHeldbeatMid");
    private static readonly string[] HoldEndNames = BuildHoldNames<HoldEndSound>("sndHeldbeatEnd");

    private static string[] BuildHoldNames<T>(string prefix) where T : struct, Enum
    {
        var values = (T[])Enum.GetValues(typeof(T));
        int max = 0;
        foreach (var v in values)
        {
            int iv = Convert.ToInt32(v);
            if (iv > max) max = iv;
        }
        var names = new string[max + 1];
        foreach (var v in values)
        {
            int iv = Convert.ToInt32(v);
            if (iv >= 0) names[iv] = prefix + v;
        }
        return names;
    }

    private static string HoldStartName(HoldStartSound s) =>
        (uint)s < (uint)HoldStartNames.Length ? HoldStartNames[(int)s] ?? "sndHeldbeatStart" + s : "sndHeldbeatStart" + s;
    private static string HoldLoopName(HoldLoopSound s) =>
        (uint)s < (uint)HoldLoopNames.Length ? HoldLoopNames[(int)s] ?? "sndHeldbeatLoop" + s : "sndHeldbeatLoop" + s;
    private static string HoldMidName(HoldMidSound s) =>
        (uint)s < (uint)HoldMidNames.Length ? HoldMidNames[(int)s] ?? "sndHeldbeatMid" + s : "sndHeldbeatMid" + s;
    private static string HoldEndName(HoldEndSound s) =>
        (uint)s < (uint)HoldEndNames.Length ? HoldEndNames[(int)s] ?? "sndHeldbeatEnd" + s : "sndHeldbeatEnd" + s;

    // The game reads a sound from disk when it first schedules it, in the middle of the song.
    private static void LoadClips(scrConductor c)
    {
        var manager = AudioManager.Instance;
        if (!manager || manager.audioLib == null) return;
        void Load(string name)
        {
            if (!manager.audioLib.ContainsKey(name)) manager.FindOrLoadAudioClip(name);
        }
        void Hit(HitSound sound) { if (sound != HitSound.None) Load(AudioAndHitsoundOptModule.HitName(sound)); }
        void Hold(HoldStartSound start, HoldLoopSound loop, HoldMidSound mid, HoldEndSound end)
        {
            if (start != HoldStartSound.None) Load(HoldStartName(start));
            if (loop != HoldLoopSound.None) Load(HoldLoopName(loop));
            if (mid != HoldMidSound.None) Load(HoldMidName(mid));
            if (end != HoldEndSound.None) Load(HoldEndName(end));
        }
        Hit(c.hitSound);
        foreach (var change in Store.Sounds)
            if (change.Id <= last) Hit(change.HitSound);
        foreach (var region in Store.Regions)
        {
            Store.Read(region.Id, out var f);
            if (!f.FreeRoam) continue;
            Hit(f.FreeOnBeat);
            Hit(f.FreeOffBeat);
        }
        if (Store.Holds.Count == 0) return;
        Hold(c.holdStartSound, c.holdLoopSound, c.holdMidSound, c.holdEndSound);
        foreach (var change in Store.HoldSounds)
            if (change.Id < last) Hold(change.Start, change.Loop, change.Mid, change.End);
    }

    private static void Queue(Sound s) => PotatoHitsoundPremixer.Queue(s.Name, s.At, s.Volume, s.End);

    // A live switch can bypass IndexGameplay's density check. Each slot admits one onset per
    // five seconds; the earliest slot is safe to reuse even when leads or cursors reorder hits.
    internal static bool ReserveStock(double at)
    {
        if (!double.IsFinite(at)) return false;
        if (stockWindow.Count < 8192) stockWindow.Enqueue(at, at);
        else
        {
            if (at - stockWindow.Peek() < 5) return false;
            stockWindow.EnqueueDequeue(at, at);
        }
        return true;
    }

    private static IEnumerator<Sound> Stock(IEnumerator<Sound> cursor)
    {
        using (cursor)
            while (cursor.MoveNext())
                if (ReserveStock(cursor.Current.At)) yield return cursor.Current;
    }

    private static IEnumerator<Sound> Begin(IEnumerator<Sound> cursor)
    {
        if (cursor.MoveNext()) return cursor;
        cursor.Dispose();
        return null;
    }

    private static IEnumerator<Sound> Hits(scrConductor c)
    {
        var sound = c.hitSound;
        float volume = c.hitSoundVolume;
        bool changed = false, useMid = c.useMidspinHitSound;
        var mid = c.midspinHitSound = sound;
        int cursor = 0, region = 0;
        for (int i = first; i < Store.Count; i++)
        {
            while (cursor < Store.Sounds.Count && Store.Sounds[cursor].Id <= i)
            {
                var change = Store.Sounds[cursor++];
                if (change.Id == 0) continue;
                if (change.GameSound == GameSound.Midspin)
                {
                    c.useMidspinHitSound = useMid = true;
                    c.midspinHitSound = mid = change.HitSound;
                }
                else
                {
                    sound = change.HitSound;
                    if (!changed) { c.midspinHitSound = mid = sound; changed = true; }
                }
                volume = change.Volume;
            }
            if (sound == HitSound.None || i > last)
            {
                int next = VirtualAttachmentsBridge.NextTransition(i - 1);
                if (next < 0) next = Store.Count;
                if (cursor < Store.Sounds.Count) next = Math.Min(next, Store.Sounds[cursor].Id);
                while (region < Store.Regions.Count && Store.Regions[region].Id < i) region++;
                if (i <= last && region < Store.Regions.Count) next = Math.Min(next, Store.Regions[region].Id);
                if (next > i) { i = next - 1; continue; }
            }
            else if (premixed)
            {
                int until = cursor < Store.Sounds.Count ? Math.Min(last + 1, Store.Sounds[cursor].Id) : last + 1;
                ADOBase.gc.hitSoundOffsets.TryGetValue(sound, out double advance);
                var spun = useMid ? mid : sound;
                ADOBase.gc.hitSoundOffsets.TryGetValue(spun, out double midAdvance);
                int next = Store.QueuePlainHits(i, until, start + offset, now,
                    AudioAndHitsoundOptModule.HitName(sound), volume, advance,
                    AudioAndHitsoundOptModule.HitName(spun), midAdvance, pitch);
                if (next > i) { i = next - 1; continue; }
            }
            Store.Read(i, out var f);
            Store.Read(i - 1, out var prev);
            if (f.HoldLength >= 0 || prev.HoldLength >= 0) continue;
            if (i >= 2 && prev.MidSpin)
            {
                Store.Read(i - 2, out var prior);
                if (prior.HoldLength >= 0) continue;
            }
            var key = prev.MidSpin && useMid ? mid : sound;
            ADOBase.gc.hitSoundOffsets.TryGetValue(key, out var lead);
            double at = start + offset + f.EntryTime / pitch - lead;
            if (i <= last && !f.MidSpin)
            {
                var selected = f.TapsNeeded > 1 ? mid : key;
                if (sound != HitSound.None && selected != HitSound.None && at > now)
                    yield return new Sound(AudioAndHitsoundOptModule.HitName(selected), at, volume);
                if (f.FreeRoam && (f.FreeOnBeat != HitSound.None || f.FreeOffBeat != HitSound.None))
                {
                    float end = f.ExtraBeats - f.CountdownTicks / c.countdownSpeedMultiplier + 1;
                    for (int j = 0; j * .5f < end; j++)
                    {
                        bool on = (j & 1) == 0;
                        var h = on ? f.FreeOnBeat : f.FreeOffBeat;
                        double t = at + j * .5f * (scrMisc.bpm2crotchet(c.bpm) / f.Speed) / pitch;
                        if (h != HitSound.None && t > now)
                            yield return new Sound(AudioAndHitsoundOptModule.HitName(h), t, volume * (on ? .8f : .7f));
                    }
                }
            }
            double vehicle = start + offset + f.EntryTime / pitch;
            if (f.NumPlanets != prev.NumPlanets && vehicle > now)
                yield return new Sound(f.NumPlanets > prev.NumPlanets ? "sndVehiclePositive" : "sndVehicleNegative",
                    vehicle, volume * .6f);
        }
    }

    private static IEnumerator<Sound> Holds(scrConductor c)
    {
        var s = new VirtualHoldSoundRecord { Start = c.holdStartSound, End = c.holdEndSound, Loop = c.holdLoopSound,
            Mid = c.holdMidSound, MidType = c.holdMidSoundType, Timing = c.holdMidSoundTiming,
            Delay = c.holdMidSoundDelay, Volume = c.holdSoundVolume };
        int cursor = 0;
        var reverse = new List<double>();
        foreach (var h in Store.Holds)
        {
            int i = h.Id;
            if (i == 0 || i < first - 1 || i >= last) continue;
            Store.Read(i, out var f);
            if (f.HoldLength < 0) continue;
            while (cursor < Store.HoldSounds.Count && Store.HoldSounds[cursor].Id <= i)
            {
                var change = Store.HoldSounds[cursor++];
                if (change.Id != 0) s = change;
            }
            Store.Read(i + 1, out var next);
            double a = start + f.EntryTime / pitch, b = start + next.EntryTime / pitch;
            if (!f.MidSpin && a + offset > now)
            {
                if (s.Start != HoldStartSound.None) yield return new Sound(HoldStartName(s.Start), a + offset, s.Volume);
                if (s.Loop != HoldLoopSound.None) yield return new Sound(HoldLoopName(s.Loop), a + offset, s.Volume, b + offset);
            }
            if (s.Mid != HoldMidSound.None)
            {
                string name = HoldMidName(s.Mid);
                double lead = s.Mid switch { HoldMidSound.Fuse => .107, HoldMidSound.SingSing => .212, _ => 0 };
                double lo = a - lead + offset, hi = b - lead + offset;
                float delay = s.Delay / pitch;
                bool forward = s.Timing == HoldMidSoundTimingRelativeTo.Start;
                if (s.MidType == HoldMidSoundType.Once)
                {
                    double t = forward ? lo + delay : hi - delay;
                    if (!f.MidSpin && t > lo && t < hi && t > now) yield return new Sound(name, t, s.Volume);
                }
                else if (ReverseHoldScheduleHelper.CanRepeat(lo, hi, delay))
                {
                    if (forward)
                    {
                        for (double t = lo + delay; t < hi; t += delay)
                            if (t > now) yield return new Sound(name, t, s.Volume);
                    }
                    else
                    {
                        reverse.Clear();
                        for (double t = hi - delay; t > lo && t > now; t -= delay) reverse.Add(t);
                        for (int j = reverse.Count - 1; j >= 0; j--) yield return new Sound(name, reverse[j], s.Volume);
                    }
                }
            }
            double end = b - (s.End == HoldEndSound.Fuse ? .099 : 0) + offset;
            if (!f.MidSpin && s.End != HoldEndSound.None && end > now)
                yield return new Sound(HoldEndName(s.End), end, s.Volume);
        }
    }

    internal static bool Countdown(scrConductor __instance, int __0, ref double __result)
    {
        if (!Live || __instance != ADOBase.conductor || GCS.checkpointNum == 0) return true;
        var c = __instance;
        int cp = Math.Clamp(GCS.checkpointNum, 0, Store.Count - 1);
        Store.Read(cp, out var f);
        Store.Read(Math.Min(cp + 1, Store.Count - 1), out var next);
        __result = c.dspTimeSong + next.EntryTime / c.song.pitch - (c.countdownTicks - __0) *
            (c.crotchetAtStart / (f.Speed * f.NumPlanets * .5)) / c.song.pitch / c.countdownSpeedMultiplier + c.addoffset / c.song.pitch;
        return false;
    }

    private static void Drain(scrConductor c)
    {
        if (!ReferenceEquals(owner, c) || !Running || !Live) return;
        if (Rendering && RendererAudio.TimelineActive) return;
        if (Rendering) pending = true;
        if (!GCS.d_hitsounds)
        {
            if (premixed || hits != null || holds != null || extra < c.extraTicksCountdown.Count)
            {
                ClearSchedule();
                owner = c;
            }
            pending = true;
            return;
        }
        if (pending || premixed != PotatoHitsoundPremixer.Enabled || pitch != c.song.pitch)
        {
            if (!c.song || !(c.song.pitch > 0)) return;
            if (premixed != PotatoHitsoundPremixer.Enabled && pitch == c.song.pitch)
                PotatoHitsoundPremixer.RebuildHits(c);
            else c.PlayHitTimes();
        }
        if (premixed || pending) return;
        double limit = c.dspTime + 5.0;
        while (extra < c.extraTicksCountdown.Count && c.extraTicksCountdown[extra].time < limit)
        {
            double t = c.extraTicksCountdown[extra++].time;
            if (ReserveStock(t)) AudioManager.Play("sndHat", t, c.hitSoundGroup, c.hitSoundVolume, 10);
        }
        Play(ref holds);
        Play(ref hits);
        void Play(ref IEnumerator<Sound> queue)
        {
            while (queue != null && queue.Current.At < limit)
            {
                var s = queue.Current;
                if (s.End > 0) c.PlayWithEndTime(s.Name, s.At, s.End, s.Volume);
                else AudioManager.Play(s.Name, s.At, c.hitSoundGroup, s.Volume);
                queue = Begin(queue);
            }
        }
    }

    internal static IEnumerable<CodeInstruction> Update(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        var field = AccessTools.Field(typeof(scrConductor), "nextExtraTickToSchedule");
        int i = code.FindIndex(c => c.LoadsField(field));
        // Enter at the first loop's initial branch; never inject into the loop body.
        while (i > 0 && code[i].opcode != OpCodes.Br_S && code[i].opcode != OpCodes.Br) i--;
        if (i == 0 || i < 0) throw new InvalidOperationException("Audio schedule branch missing");
        LoadingIL.Insert(code, i, new(OpCodes.Ldarg_0), CodeInstruction.Call(typeof(VirtualAudioBridge), nameof(Drain)));
        return code;
    }
}
