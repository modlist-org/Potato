using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;
using UnityEngine.Audio;
using Object = UnityEngine.Object;

namespace Potato;

internal sealed class HitsoundClipBank
{
    private readonly Dictionary<AudioClip, HitsoundPcm> cache = new();
    private int remaining = 16 * 1024 * 1024; // 64 MiB of retained PCM per level.
    internal readonly int Rate;

    internal HitsoundClipBank(int rate) => Rate = rate;

    internal HitsoundPcm Read(AudioClip clip)
    {
        if (!clip) return null;
        if (cache.TryGetValue(clip, out var pcm)) return pcm;
        try
        {
            if (clip.loadType == AudioClipLoadType.Streaming || clip.channels is < 1 or > 2 ||
                clip.samples <= 0 || clip.frequency <= 0) return null;
            int length = checked(clip.samples * clip.channels);
            if (length > remaining || (double)length * Rate / clip.frequency > remaining) return null;
            if (clip.loadState == AudioDataLoadState.Unloaded) clip.LoadAudioData();
            if (clip.loadState != AudioDataLoadState.Loaded) return null;
            var raw = new float[length];
            if (clip.GetData(raw, 0))
            {
                // Unity pans a 2D mono source at equal power. Our carrier already has two channels.
                if (clip.channels == 1)
                    for (int i = 0; i < raw.Length; i++) raw[i] *= .70710678f;
                pcm = new HitsoundPcm(raw, clip.channels, clip.frequency, Rate);
                remaining -= pcm.Samples.Length;
            }
        }
        catch (Exception e) when (e is UnityException or ArgumentException or OverflowException)
        {
            Main.Warn($"Unreadable hitsound {clip.name}: {e.Message}");
        }
        cache[clip] = pcm;
        return pcm;
    }
}

// One silent carrier per mixer group. The callback owns its DSP, even while Unity defers Destroy.
internal sealed class PotatoHitsoundPremixer : MonoBehaviour
{
    private static bool enabledByUser = true, installed, changingRoute;
    private static int audioGeneration;
    private static int configuration, bankConfiguration;
    private static volatile float listenerGain = 1;
    private static PotatoHitsoundPremixer hits, effects;
    private static HitsoundClipBank bank;
    private static HitsoundTimeline building;
    private static HitsoundTriggers triggers;
    private static AudioMixerGroup effectGroup;
    private static scrConductor owner, stock;
    private static float pitch;
    private static string lastName;
    private static HitsoundPcm lastPcm;
    private static readonly List<(string name, double time, double end, float volume, int priority)> fallback = new();
    private static int next;
    private HitsoundDsp dsp;
    private int rate;
    private AudioSource source;
    private AudioClip silence;

    internal static bool PremixerEnabled
    {
        get => enabledByUser;
        set
        {
            if (enabledByUser == value) return;
            enabledByUser = value;
            VirtualAudioBridge.PremixerChanged();
            if (!value) RebuildHits(owner);
            else if (Enabled && stock) RebuildHits(stock);
        }
    }

    internal static bool Enabled => installed && enabledByUser && Main.Settings.AudioAndHitsoundOpt;
    internal static int Rate => bank.Rate;
    internal static int Window => building.Window;

    internal static void Install()
    {
        if (!installed) AudioSettings.OnAudioConfigurationChanged += ConfigurationChanged;
        installed = true;
        audioGeneration = LevelLifecycle.AudioGeneration;
    }

    private static void ConfigurationChanged(bool deviceChanged) => Interlocked.Increment(ref configuration);

    internal static void Reset(bool unpatch)
    {
        if (unpatch && installed)
        {
            AudioSettings.OnAudioConfigurationChanged -= ConfigurationChanged;
            installed = false;
        }
        if (unpatch || audioGeneration != LevelLifecycle.AudioGeneration)
            DisposeAll(unpatch);
        audioGeneration = LevelLifecycle.AudioGeneration;
    }

    private static PotatoHitsoundPremixer Create(scrConductor c, AudioMixerGroup group, bool live)
    {
        var go = new GameObject(live ? "Potato PlaySound" : "Potato Hitsounds");
        try
        {
            go.transform.SetParent(c.transform, false);
            var s = go.AddComponent<AudioSource>();
            s.playOnAwake = false;
            s.loop = true;
            s.priority = 0;
            s.spatialBlend = 0;
            s.ignoreListenerVolume = true;
            s.outputAudioMixerGroup = group ? group : AudioManager.Instance.fallbackMixerGroup;
            var bus = go.AddComponent<PotatoHitsoundPremixer>();
            bus.source = s;
            bus.rate = Rate;
            bus.dsp = new HitsoundDsp(live);
            bus.silence = s.clip = AudioClip.Create(go.name, 4096, 2, Rate, false);
            s.Play();
            return bus;
        }
        catch
        {
            Object.Destroy(go);
            throw;
        }
    }

    private void OnAudioFilterRead(float[] data, int channels)
    {
        dsp?.Render(data, channels, HitsoundTimeline.Frame(AudioSettings.dspTime, rate), listenerGain);
    }

    // Unity applies listener volume to the silent source before the source filter writes PCM.
    private void Update()
    {
        listenerGain = AudioListener.volume;
        if (ReferenceEquals(this, effects) && !hits && !Enabled &&
            (triggers == null || triggers.Drained || bankConfiguration != Volatile.Read(ref configuration)))
            ReleaseEffects();
    }

    private void OnEnable()
    {
        listenerGain = AudioListener.volume;
        // SwitchToEditMode deactivates the conductor, which stops its child sources.
        if (source && !source.isPlaying) source.Play();
    }

    private void OnDestroy()
    {
        if (silence) Object.Destroy(silence);
        if (ReferenceEquals(this, hits)) hits = null;
        else if (ReferenceEquals(this, effects)) effects = null;
        else return;
        if (!hits && !effects) { Stop(); bank = null; effectGroup = null; }
    }

    private static void Release(ref PotatoHitsoundPremixer bus)
    {
        if (bus)
        {
            bus.source.Stop();
            Object.Destroy(bus.gameObject);
        }
        bus = null;
    }

    internal static void Stop()
    {
        StopHits(owner);
        effects?.dsp.Publish(null);
        triggers = null;
        stock = null;
    }

    internal static void StopSounds()
    {
        if (changingRoute) { StopHits(owner); return; }
        // The in-game hitsound hotkey only calls StopAllSounds on the falling edge.
        var resume = !GCS.d_hitsounds && !VirtualTileRuntime.Active ? owner : null;
        Stop();
        stock = resume;
    }

    internal static void StopHits(scrConductor c)
    {
        if (ReferenceEquals(stock, c)) stock = null;
        if (!ReferenceEquals(owner, c)) return;
        if (owner is not null) VirtualAudioBridge.Retired(owner);
        hits?.dsp.Publish(null);
        building = null;
        lastName = null;
        lastPcm = null;
        owner = null;
        next = 0;
        fallback.Clear();
        if (fallback.Capacity > 8192) fallback.Capacity = 0;
    }

    private static void ReleaseEffects()
    {
        effects?.dsp.Publish(null);
        triggers = null;
        Release(ref effects);
        bank = null;
    }

    internal static void RebuildHits(scrConductor c)
    {
        if (!Enabled)
        {
            StopHits(c);
            Release(ref hits);
            // Conditional effects have already fired. Keep their ring, heap and active tails together.
            if (triggers == null || triggers.Drained) ReleaseEffects();
        }
        if (!c || !c.isActiveAndEnabled || !c.song || !(c.hasSongStarted || c.song.isPlaying)) return;

        // Both stock and virtual PlayHitTimes call StopAllSounds when replacing the beat schedule.
        stock = null;
        var audio = AudioManager.Instance;
        List<(AudioSource, double)> saved = null;
        if (effectGroup && effectGroup != c.hitSoundGroup && effectGroup != audio.fallbackMixerGroup &&
            audio.liveSources.Count != 0)
        {
            // Keep native PlaySound sources scheduled while switching back. Pooled hold loops
            // can inherit the same mixer group and must retire with the old beats.
            var beats = new PriorityQueue<AudioSource, double>(audio.liveSources.Count);
            foreach (var (s, time) in audio.liveSources.UnorderedItems)
            {
                if (s && s.outputAudioMixerGroup == effectGroup && !s.loop)
                    (saved ??= new()).Add((s, time));
                else beats.Enqueue(s, time);
            }
            if (saved != null) audio.liveSources = beats;
        }
        changingRoute = true;
        try { c.PlayHitTimes(); }
        finally
        {
            changingRoute = false;
            if (saved != null) audio.liveSources.EnqueueRange(saved);
        }
    }

    internal static void DisposeAll(bool restore = false)
    {
        var c = owner;
        Stop();
        Release(ref hits);
        Release(ref effects);
        effectGroup = null;
        bank = null;
        if (restore && c && c.isActiveAndEnabled && c.song && (c.hasSongStarted || c.song.isPlaying))
            c.PlayHitTimes();
    }

    private static void PrepareBank()
    {
        int rate = AudioSettings.outputSampleRate;
        int generation = Volatile.Read(ref configuration);
        if (bank?.Rate == rate && bankConfiguration == generation) return;
        if (bank != null) DisposeAll();
        bankConfiguration = generation;
        bank = new HitsoundClipBank(rate);
    }

    internal static void Warm(AudioClip clip)
    {
        if (!Enabled || !clip || owner) return;
        PrepareBank();
        bank.Read(clip);
    }

    internal static void WarmEffect(AudioMixerGroup group, AudioClip clip)
    {
        Warm(clip);
        effectGroup = group;
    }

    private static void PrepareEffects(scrConductor c, AudioMixerGroup group)
    {
        if (!effects) effects = Create(c, group, true);
        if (triggers == null) effects.dsp.Publish(null, triggers = new HitsoundTriggers());
    }

    internal static void TrackStock(scrConductor c) => stock = c;

    internal static bool Begin(scrConductor c)
    {
        if (!Enabled || !c.isGameWorld || !c.song || !(c.song.pitch > 0)) return false;
        if (hits && hits.transform.parent != c.transform || effects && effects.transform.parent != c.transform)
            DisposeAll();
        PrepareBank();
        if (!hits) hits = Create(c, c.hitSoundGroup, false);
        else hits.source.outputAudioMixerGroup = c.hitSoundGroup ? c.hitSoundGroup : AudioManager.Instance.fallbackMixerGroup;
        if (effectGroup) PrepareEffects(c, effectGroup);
        owner = c;
        pitch = c.song.pitch;
        building = new HitsoundTimeline(Rate);
        return true;
    }

    internal static void Queue(string name, double time, float volume, double end = -1, int priority = 128, int count = 1)
    {
        if (!(volume > 0) || !double.IsFinite(time) || name == "sndNone") return;
        // PlayWithEndTime uses MakeSource's original routing, unlike AudioManager.Play.
        if (end <= 0 && name != lastName)
        {
            lastPcm = bank.Read(AudioManager.Instance.FindOrLoadAudioClip(name));
            lastName = name;
        }
        if (end > 0 || lastPcm == null)
        {
            fallback.Add((name, time, end, volume, priority));
            return;
        }
        building.Add(lastPcm, HitsoundTimeline.ScheduledFrame(time, Rate), Math.Min(1f, volume), count: count);
    }

    internal static AudioSource Countdown(string name, double time, AudioMixerGroup group, float volume, int priority)
    {
        if (building == null) return AudioManager.Play(name, time, group, volume, priority);
        Queue(name, time, volume, priority: priority);
        return null; // Both stock callers discard the source.
    }

    internal static void Commit()
    {
        if (building == null) return;
        building.Finish();
        hits.dsp.Publish(building);
        building = null;
        lastName = null;
        lastPcm = null;
        if (fallback.Count > 1) fallback.Sort(static (a, b) => a.time.CompareTo(b.time));
        Drain(owner);
    }

    internal static void Drain(scrConductor c)
    {
        if (ReferenceEquals(stock, c) && Enabled && GCS.d_hitsounds && c.hasSongStarted &&
            c.isGameWorld && c.song && c.song.pitch > 0)
        {
            RebuildHits(c);
            return;
        }
        if (!ReferenceEquals(owner, c)) return;
        if (!GCS.d_hitsounds) { AudioManager.Instance.StopAllSounds(); return; }
        if (!Enabled) { RebuildHits(c); return; }
        if (!c.song || !c.isGameWorld) { Stop(); return; }
        float speed = c.song.pitch;
        if (!(speed > 0))
        {
            if (pitch != 0) { AudioManager.Instance.StopAllSounds(); owner = c; pitch = 0; }
            return;
        }
        if (pitch != speed || Rate != AudioSettings.outputSampleRate ||
            bankConfiguration != Volatile.Read(ref configuration))
        {
            Stop();
            // A live change can precede CalculateFloorEntryTimes. The HUD reads the same cached
            // value as PlayHitTimes, even after scheduling is complete. Virtual floors use EntryTime.
            if (pitch != speed && ADOBase.lm && !VirtualTileRuntime.Owns(ADOBase.lm.listFloors))
                foreach (var floor in ADOBase.lm.listFloors)
                    if (floor) floor.entryTimePitchAdj = floor.entryTime / speed;
            c.PlayHitTimes();
            return;
        }
        while (c.hasSongStarted && next < fallback.Count && fallback[next].time < c.dspTime + 5)
        {
            var f = fallback[next++];
            if (VirtualTileRuntime.Active && !VirtualAudioBridge.ReserveStock(f.time)) continue;
            if (f.end > 0) c.PlayWithEndTime(f.name, f.time, f.end, f.volume, f.priority);
            else AudioManager.Play(f.name, f.time, c.hitSoundGroup, f.volume, f.priority);
        }
    }

    internal static bool PlaySound(ffxPlaySound fx, bool builtIn, AudioMixerGroup group)
    {
        if (!LevelLifecycle.MainThread) return true;
        if (group) effectGroup = group;
        if (!Enabled || !fx.cond || !fx.cond.isGameWorld ||
            fx.cond != ADOBase.conductor || !(fx.pitch > 0) || !fx.cond.song || !(fx.cond.song.pitch > 0)) return true;
        if (!(fx.volume > 0) || builtIn && fx.hitSound == HitSound.None) return false;
        if (owner && (bankConfiguration != Volatile.Read(ref configuration) || Rate != AudioSettings.outputSampleRate))
            return true;
        if (effects && (effects.transform.parent != fx.cond.transform ||
            effects.source.outputAudioMixerGroup != (group ? group : AudioManager.Instance.fallbackMixerGroup))) return true;
        AudioClip clip;
        double lead = 0;
        if (builtIn)
        {
            ADOBase.gc.hitSoundOffsets.TryGetValue(fx.hitSound, out lead);
            clip = AudioManager.Instance.FindOrLoadAudioClip(AudioAndHitsoundOptModule.HitName(fx.hitSound));
        }
        else if (!AudioManager.Instance.audioLib.TryGetValue(fx.soundKey, out clip)) return true;
        double at = fx.cond.dspTimeSongPosZero + fx.startTime / fx.cond.song.pitch - fx.offset;
        // A late trigger needs Unity's immediate start, otherwise a short clip can expire in the queue.
        if (at - lead <= AudioSettings.dspTime) return true;
        PrepareBank();
        var pcm = bank.Read(clip);
        if (pcm == null) return true;
        PrepareEffects(fx.cond, group);
        long end = fx.playDuration > 0 ? HitsoundTimeline.ScheduledFrame(at + fx.playDuration / fx.cond.song.pitch, Rate) : long.MaxValue;
        int skip = builtIn ? (int)Math.Round(Math.Max(lead - fx.startEffectOffset, 0) * Rate) : 0;
        if (skip >= pcm.Frames) return false;
        var voice = new HitsoundVoice(pcm, HitsoundTimeline.ScheduledFrame(at - lead, Rate), Math.Min(1f, fx.volume),
            end, false, Math.Min(3f, fx.pitch), skip);
        return !triggers.Push(voice);
    }
}
