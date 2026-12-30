using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Potato;

// Plays the premixed plan into a recording. The encoder runs behind the game, so every plan carries its first sample.
internal sealed class OfflineHitsounds
{
    private readonly Queue<(long at, HitsoundTimeline plan)> plans = new();
    private readonly HitsoundDsp dsp;
    // The length of a frame can alternate between two values.
    private float[] buffer = Array.Empty<float>(), other = Array.Empty<float>();

    internal OfflineHitsounds(int rate) => dsp = new HitsoundDsp(rate: rate);

    internal void Publish(long at, HitsoundTimeline plan)
    {
        lock (plans) plans.Enqueue((at, plan));
    }

    internal void Mix(long start, Span<double> output, int channels, double gain)
    {
        while (output.Length != 0)
        {
            int frames = output.Length / channels;
            lock (plans)
            {
                while (plans.Count != 0 && plans.Peek().at <= start) dsp.Publish(plans.Dequeue().plan);
                if (plans.Count != 0) frames = (int)Math.Min(frames, plans.Peek().at - start);
            }
            int length = frames * channels;
            if (buffer.Length != length) (buffer, other) = (other, buffer);
            if (buffer.Length != length) buffer = new float[length];
            dsp.Render(buffer, channels, start);
            for (int i = 0; i < length; i++) output[i] += buffer[i] * gain;
            output = output.Slice(length);
            start += frames;
        }
    }
}

// ADOFAI Renderer replaces dspTime and mixes its own voices on the encoder thread.
internal static class RendererAudio
{
    private static Func<object> instance;
    private static MethodInfo mixer;
    private static FieldInfo voices, categories, clock;
    private static PropertyInfo rate, channels;
    private static int hitIndex, tickIndex;
    private static double gain;
    private static volatile Target target;

    private sealed class Target
    {
        internal object Hits, Ticks; // Separate audio tracks have one mixer for each category.
        internal OfflineHitsounds HitSounds, TickSounds;
        internal int Rate, Channels;
        internal double Zero;
        internal bool Muted;
    }

    internal static bool Capturing => Time.captureDeltaTime != 0;
    internal static int Rate => target?.Rate ?? AudioSettings.outputSampleRate;
    internal static double Zero => target?.Zero ?? 0;
    internal static bool SplitTicks => target?.Ticks != null;
    internal static bool MuteTicks => target?.Muted == true;
    internal static bool Usable => gain != 0 && instance() is UnityEngine.Object manager && manager;

    // The renderer tells countdown ticks from other hitsounds by the same rule.
    internal static bool IsTick(string name, int priority) => priority == 10 && name == "sndHat";

    internal static bool Attach(Harmony harmony, Assembly renderer)
    {
        var manager = renderer.GetType("ADOFAIRenderer.Core.RenderManager", true);
        var offline = renderer.GetType("ADOFAIRenderer.Util.Audio.OfflineAudioMixer", true);
        var voice = renderer.GetType("ADOFAIRenderer.Util.Audio.Mixer.VoiceMixer", true);
        var mix = AccessTools.DeclaredMethod(voice, "Mix", new[] { typeof(long), typeof(Span<double>) });
        if (mix != null && Harmony.GetPatchInfo(mix)?.Owners.Contains(harmony.Id) == true) return false;
        gain = 0;
        var instanceGetter = AccessTools.PropertyGetter(manager, "Instance");
        instance = instanceGetter == null ? null : Delegate.CreateDelegate(typeof(Func<object>), instanceGetter, false) as Func<object> ?? (() => instanceGetter.Invoke(null, null));
        mixer = AccessTools.PropertyGetter(manager, "AudioMixer");
        clock = AccessTools.Field(manager, "dspTimeBase");
        voices = AccessTools.Field(offline, "_mixer");
        categories = AccessTools.Field(offline, "_categoryMixers");
        rate = AccessTools.Property(voice, "OutputRate");
        channels = AccessTools.Property(voice, "OutputChannels");
        object Constant(string name) => (AccessTools.Field(offline, name) ??
            throw new MissingFieldException(offline.Name, name)).GetRawConstantValue();
        hitIndex = (int)Constant("HitsoundCategoryIndex");
        tickIndex = (int)Constant("CountdownCategoryIndex");
        double level = (double)Constant("ClipVolume") * (double)Constant("EffectVolume");
        if (mix == null || instance == null || mixer == null || clock == null || voices == null ||
            categories == null || rate == null || channels == null)
            throw new MissingMemberException("Unexpected ADOFAI Renderer audio mixer");
        harmony.Patch(mix, postfix: new HarmonyMethod(typeof(RendererAudio), nameof(Mix)));
        gain = level;
        return true;
    }

    // No mixer means the video has no audio. The plan is then dropped.
    internal static void Open()
    {
        var manager = instance();
        var audio = mixer.Invoke(manager, null);
        if (audio == null) { target = null; return; }
        object hits = voices.GetValue(audio), ticks = null;
        if (hits == null)
        {
            var split = (Array)categories.GetValue(audio);
            hits = split.GetValue(hitIndex);
            ticks = split.GetValue(tickIndex);
        }
        if (ReferenceEquals(target?.Hits, hits)) return;
        int hz = (int)rate.GetValue(hits);
        target = new Target
        {
            Hits = hits, Ticks = ticks, HitSounds = new OfflineHitsounds(hz),
            TickSounds = ticks == null ? null : new OfflineHitsounds(hz),
            Rate = hz, Channels = (int)channels.GetValue(hits), Zero = (double)clock.GetValue(manager),
            Muted = Traverse.Create(manager).Field("Configuration").Property("AdvancedConfig")
                .Property("MuteCountdownSound").GetValue<bool>()
        };
    }

    internal static void Publish(HitsoundTimeline hits, HitsoundTimeline ticks)
    {
        var t = target;
        if (t == null || !Capturing) return;
        long at = HitsoundTimeline.ScheduledFrame(AudioSettings.dspTime - t.Zero, t.Rate);
        t.HitSounds.Publish(at, hits);
        t.TickSounds?.Publish(at, ticks);
    }

    private static void Mix(object __instance, long __0, Span<double> __1)
    {
        var t = target;
        if (t == null) return;
        if (ReferenceEquals(t.Hits, __instance)) t.HitSounds.Mix(__0, __1, t.Channels, gain);
        else if (t.Ticks != null && ReferenceEquals(t.Ticks, __instance)) t.TickSounds.Mix(__0, __1, t.Channels, gain);
    }
}
