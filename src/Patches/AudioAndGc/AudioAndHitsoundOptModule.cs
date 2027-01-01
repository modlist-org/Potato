using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using ADOFAI;
using HarmonyLib;
using MP3Sharp;
using UnityEngine;
using UnityEngine.Audio;
using UnityEngine.UI;

namespace Potato;

public static class ReverseHoldScheduleHelper
{
    public static void ReverseAppended<T>(List<T> schedule, int startIdx) =>
        schedule.Reverse(startIdx, schedule.Count - startIdx);

    public static bool CanRepeat(double start, double end, float delay) =>
        delay > 0 && delay < float.PositiveInfinity && start < end && start + delay > start && end - delay < end &&
        (end - start) / delay <= 1_000_000;
}

public sealed class AudioAndHitsoundOptModule : IPotatoModule
{
    public string Id => nameof(PotatoSettings.AudioAndHitsoundOpt);
    public bool IsEnabled(PotatoSettings settings) => settings.AudioAndHitsoundOpt;
    private static bool Gameplay => ADOBase.isScnGame && !ADOBase.isLevelEditor;
    private static readonly Dictionary<scrFloor, ffxSetHoldsound> holds = new(RefComparer<scrFloor>.Instance);
    private static List<scrFloor> indexed;
    private static readonly Dictionary<string, string> localized = new();
    private static SystemLanguage language;
    private static bool gamepad;
    private static string oldAuto;
    private static readonly string[] numbers = new string[256];
    private static readonly string[] sounds = new string[(int)HitSound.VehicleNegative + 1];
    private static readonly AccessTools.FieldRef<AudioManager, GameObject> container =
        AccessTools.FieldRefAccess<AudioManager, GameObject>("audioSourceContainer");
    private static readonly HashSet<AudioSource> warmed = new(RefComparer<AudioSource>.Instance);
    private static AudioManager warmOwner;
    private static int prepared = -1;
    private static readonly AccessTools.FieldRef<ffxPlaySound, bool> builtIn =
        AccessTools.FieldRefAccess<ffxPlaySound, bool>("useHitSound");
    private static readonly AccessTools.FieldRef<RDMP3Stream, string> mp3Name =
        AccessTools.FieldRefAccess<RDMP3Stream, string>("name");
    private static readonly AccessTools.FieldRef<RDMP3Stream, MP3Stream> mp3Stream =
        AccessTools.FieldRefAccess<RDMP3Stream, MP3Stream>("stream");
    private static readonly AccessTools.FieldRef<RDMP3Stream, List<float>> mp3Samples =
        AccessTools.FieldRefAccess<RDMP3Stream, List<float>>("samples");
    private static readonly AccessTools.FieldRef<RDMP3Stream, AudioClip> mp3Clip =
        AccessTools.FieldRefAccess<RDMP3Stream, AudioClip>("clip");
    private static readonly AccessTools.FieldRef<RDMP3Stream, int> mp3Position =
        AccessTools.FieldRefAccess<RDMP3Stream, int>("position");
    private static readonly AccessTools.FieldRef<RDMP3Stream, bool> mp3Eof =
        AccessTools.FieldRefAccess<RDMP3Stream, bool>("eof");
    private static readonly AccessTools.FieldRef<RDMP3Stream, int> mp3Times =
        AccessTools.FieldRefAccess<RDMP3Stream, int>("timesBytesReturned");
    private static readonly MethodInfo mp3OnRead = AccessTools.DeclaredMethod(typeof(RDMP3Stream), "OnAudioRead");
    private static readonly MethodInfo mp3OnSeek = AccessTools.DeclaredMethod(typeof(RDMP3Stream), "OnAudioSetPosition");
    private static readonly AccessTools.FieldRef<AudioClipData, string> clipDataPath =
        AccessTools.FieldRefAccess<AudioClipData, string>("path");
    private static readonly AccessTools.FieldRef<AudioClipData, bool> clipDataStop =
        AccessTools.FieldRefAccess<AudioClipData, bool>("stop");
    private static readonly Action<AudioClipData, bool> clipDataSetLoaded =
        (Action<AudioClipData, bool>)AccessTools.PropertySetter(typeof(AudioClipData), "loaded")
            .CreateDelegate(typeof(Action<AudioClipData, bool>));
    private const int PcmChunkShift = 15;
    private const int PcmChunkSize = 1 << PcmChunkShift;
    private const int PcmChunkMask = PcmChunkSize - 1;
    private static readonly AccessTools.FieldRef<scrConductor, Coroutine> startMusic =
        AccessTools.FieldRefAccess<scrConductor, Coroutine>("startMusicCoroutine");
    private static readonly AccessTools.FieldRef<scrConductor, double> lastReported =
        AccessTools.FieldRefAccess<scrConductor, double>("lastReportedPlayheadPosition");
    private static readonly AccessTools.FieldRef<scrConductor, double> prevFrameTime =
        AccessTools.FieldRefAccess<scrConductor, double>("previousFrameTime");
    private static Action<scrConductor> readSchedule;
    private sealed class StreamState
    {
        public readonly object Sync = new();
        public byte[] Bytes;
        public List<short[]> Chunks;
        public int SampleCount;
        public int Channels;
        public bool Chunked;
        public bool Disposed;
    }
    private static readonly ConditionalWeakTable<RDMP3Stream, StreamState> streams = new();
    private static readonly ConditionalWeakTable<AudioClipData, StreamState> decoded = new();
    private static bool inScrub;
    private static scrConductor scrubConductor;
    private static double scrubTargetTime = double.NaN;
    private static double scrubDspTime;

    public void OnResetCaches()
    {
        PotatoHitsoundPremixer.Reset(Main.Context?.Registry.Applied.Count == 0);
        holds.Clear();
        indexed = null;
        localized.Clear();
        oldAuto = null;
        inScrub = false;
        scrubConductor = null;
        scrubTargetTime = double.NaN;
        // The native audio clip may still be reading. Its weak key owns its buffer.
        warmed.RemoveWhere(static source => !source);
        if (Main.Context?.Registry.Applied.Count == 0)
        {
            // Unpatching removes the FlushData hook. Retire only idle owned sources.
            if (warmOwner && warmOwner.reusableSources != null)
            {
                var queue = warmOwner.reusableSources;
                for (int i = queue.Count; i > 0; i--)
                {
                    var source = queue.Dequeue();
                    if (warmed.Remove(source) && source) UnityEngine.Object.Destroy(source.gameObject);
                    else queue.Enqueue(source);
                }
            }
            warmed.Clear();
            warmOwner = null;
            if (UnityEngine.Object.FindAnyObjectByType<AudioManager>() is { } manager && manager && manager.rdMP3Streams != null)
                foreach (var stream in manager.rdMP3Streams)
                    if (stream != null) RestoreSamples(stream);
            if (keptStream != null) RestoreSamples(keptStream);
        }
    }

    // Stock reads the List<float>. Give it back when the hooks are gone, so the song goes on.
    private static void RestoreSamples(RDMP3Stream instance)
    {
        if (!streams.TryGetValue(instance, out var state)) return;
        lock (state.Sync)
        {
            if (!state.Chunked || state.Disposed || state.Chunks == null || mp3Stream(instance) == null) return;
            var list = new List<float>(state.SampleCount + 65536);
            for (int i = 0; i < state.SampleCount; i++)
                list.Add(state.Chunks[i >> PcmChunkShift][i & PcmChunkMask] / 32767f);
            mp3Samples(instance) = list;
            state.Chunked = false;
            state.Chunks = null;
            state.SampleCount = 0;
        }
    }

    public void Apply(Harmony harmony, PotatoContext ctx)
    {
        for (int i = 0; i < sounds.Length; i++) sounds[i] = "snd" + (HitSound)i;
        HarmonyMethod Patch(string name) => new(typeof(AudioAndHitsoundOptModule), name);
        void Prefix(Type type, string method, string name) =>
            harmony.Patch(AccessTools.DeclaredMethod(type, method), prefix: Patch(name));
        void Rewrite(Type type, string method, string name) =>
            harmony.Patch(AccessTools.DeclaredMethod(type, method), transpiler: Patch(name));
        Prefix(typeof(RDMP3Stream), "CreateMP3Stream", nameof(CreateMp3));
        Prefix(typeof(RDMP3Stream), "OnAudioRead", nameof(ReadMp3));
        Prefix(typeof(RDMP3Stream), "OnAudioSetPosition", nameof(SeekMp3));
        Prefix(typeof(RDMP3Stream), "Unload", nameof(UnloadMp3));
        Prefix(typeof(AudioManager), "FindOrLoadAudioClipExternal", nameof(DropPreviews));
        Prefix(typeof(AudioClipData), "LoadFromPath", nameof(LoadMp3Data));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(AudioClipData), "CreateAudioClip"), prefix: Patch(nameof(CreateDecoded)));
        var conductor = typeof(scrConductor);
        readSchedule = (Action<scrConductor>)AccessTools.Method(typeof(AudioAndHitsoundOptModule), nameof(BindSchedule))
            .MakeGenericMethod(AccessTools.Field(conductor, "hitSoundsData").FieldType.GetGenericArguments()[0],
                AccessTools.Field(conductor, "holdSoundsData").FieldType.GetGenericArguments()[0]).Invoke(null, null);
        harmony.Patch(AccessTools.DeclaredMethod(conductor, "PlayHitTimes"),
            prefix: new HarmonyMethod(typeof(AudioAndHitsoundOptModule), nameof(FinishScrub)) { priority = Priority.First },
            transpiler: Patch(nameof(Schedule)), postfix: Patch(nameof(Publish)));
        harmony.Patch(AccessTools.DeclaredMethod(conductor, "Update"),
            transpiler: Patch(nameof(HitNames)), postfix: Patch(nameof(Drain)));
        // Let countdown mods adjust the audio seek before we replace the stock call.
        harmony.Patch(AccessTools.DeclaredMethod(conductor, "ScrubMusicToTime"),
            prefix: new HarmonyMethod(typeof(AudioAndHitsoundOptModule), nameof(ScrubMusic)) { priority = Priority.Last });
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scrController), "Scrub", new[] { typeof(int), typeof(bool) }),
            prefix: Patch(nameof(BeginScrub)), finalizer: Patch(nameof(EndScrubAudio)));
        Prefix(typeof(AudioManager), "StopAllSounds", nameof(StopSounds));
        Prefix(conductor, "Rewind", nameof(Stop));
        Prefix(typeof(ffxPlaySound), "StartEffect", nameof(PlaySound));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(ffxPlaySound), "Decode"), postfix: Patch(nameof(WarmSound)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scnGame), "ApplyEventsToFloors",
            new[] { typeof(List<scrFloor>), typeof(LevelData), typeof(scrLevelMaker), typeof(List<LevelEvent>) }),
            postfix: Patch(nameof(PrepareFloors)));
        Prefix(typeof(AudioManager), "FindOrLoadAudioClip", nameof(Clip));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(AudioManager), "FlushData"),
            prefix: Patch(nameof(Flush)), postfix: Patch(nameof(Flushed)));
        Prefix(typeof(scrConductor), "StartMusicCo", nameof(Warm));
        Rewrite(typeof(scrCountdown), "Update", nameof(Countdown));
        Prefix(typeof(scrShowIfDebug), "Update", nameof(DebugText));
        PotatoHitsoundPremixer.Install();
    }

    // The level select destroys all but the last five previews. Their files stayed open and their samples in this list.
    private static void DropPreviews(AudioManager __instance)
    {
        var made = __instance.rdMP3Streams;
        for (int i = made.Count - 1; i >= 0; i--)
        {
            if (mp3Clip(made[i])) continue;
            UnloadMp3(made[i]);
            made.RemoveAt(i);
        }
    }

    // Store decoded MP3 PCM as 64 KB short[] SOH chunks instead of an upfront LOH List<float>(freq*(len+72)) that doubles mid-song.
    private static bool CreateMp3(RDMP3Stream __instance, float length, ref AudioClip __result)
    {
        var stream = mp3Stream(__instance);
        if (stream == null) return true;
        int frequency = stream.Frequency;
        short channelCount = stream.ChannelCount;
        int frameCount = Mathf.RoundToInt((float)frequency * (length + 2f + 70f));
        var state = streams.GetOrCreateValue(__instance);
        lock (state.Sync)
        {
            state.Bytes ??= new byte[65536];
            state.Channels = channelCount;
            state.Chunks = new List<short[]>();
            state.SampleCount = 0;
            state.Chunked = true;
            state.Disposed = false;
        }
        // Empty and not null: once the mod is off, the finalizer of the game clears it.
        mp3Samples(__instance) = new List<float>();
        var read = (AudioClip.PCMReaderCallback)Delegate.CreateDelegate(typeof(AudioClip.PCMReaderCallback), __instance, mp3OnRead);
        var seek = (AudioClip.PCMSetPositionCallback)Delegate.CreateDelegate(typeof(AudioClip.PCMSetPositionCallback), __instance, mp3OnSeek);
        var clip = AudioClip.Create(mp3Name(__instance), frameCount, channelCount, frequency, stream: true, read, seek);
        mp3Clip(__instance) = clip;
        __result = clip;
        return false;
    }

    private static void AppendPcm(StreamState state, byte[] buf, int byteCount)
    {
        var chunks = state.Chunks;
        int total = state.SampleCount;
        int i = 0, limit = byteCount & ~1;
        while (i < limit)
        {
            int chunkIndex = total >> PcmChunkShift;
            int offset = total & PcmChunkMask;
            short[] chunk;
            if (chunkIndex < chunks.Count) chunk = chunks[chunkIndex];
            else { chunk = new short[PcmChunkSize]; chunks.Add(chunk); }
            int take = Math.Min((limit - i) >> 1, PcmChunkSize - offset);
            for (int k = 0; k < take; k++, i += 2)
                chunk[offset + k] = (short)((buf[i + 1] << 8) | buf[i]);
            total += take;
        }
        state.SampleCount = total;
    }

    private static void CloseMp3Stream(RDMP3Stream instance)
    {
        ref var stream = ref mp3Stream(instance);
        if (stream == null) return;
        var s = stream;
        stream = null;
        try { s.Flush(); } catch (Exception) { }
        try { s.Close(); } catch (Exception) { }
        try { s.Dispose(); } catch (Exception) { }
    }

    // Stock RDMP3Stream races OnAudioRead with OnAudioSetPosition (no lock) and destroys samples on EOF, silencing subsequent restarts.
    private static bool ReadMp3(RDMP3Stream __instance, float[] data)
    {
        if (data == null || data.Length == 0) return false;
        var state = streams.GetOrCreateValue(__instance);
        lock (state.Sync)
        {
            if (state.Disposed)
            {
                Array.Clear(data, 0, data.Length);
                return false;
            }
            ref int position = ref mp3Position(__instance);
            if (position < 0) position = 0;
            int need = position + data.Length;
            ref bool eof = ref mp3Eof(__instance);
            if (state.Chunked)
            {
                if (state.Chunks == null)
                {
                    Array.Clear(data, 0, data.Length);
                    return false;
                }
                if (!eof && state.SampleCount < need)
                {
                    var stream = mp3Stream(__instance);
                    if (stream == null) eof = true;
                    else
                    {
                        int bytes = data.Length * 2;
                        var buf = state.Bytes;
                        if (buf == null || buf.Length < bytes) state.Bytes = buf = new byte[bytes];
                        while (state.SampleCount < need)
                        {
                            int read = stream.Read(buf, 0, bytes);
                            mp3Times(__instance)++;
                            if (read > 1) AppendPcm(state, buf, read);
                            if (read != bytes)
                            {
                                eof = true;
                                CloseMp3Stream(__instance);
                                break;
                            }
                        }
                    }
                }
                int available = state.SampleCount - position;
                int copied = available > 0 ? Math.Min(data.Length, available) : 0;
                int dst = 0, src = position;
                while (dst < copied)
                {
                    var chunk = state.Chunks[src >> PcmChunkShift];
                    int offset = src & PcmChunkMask;
                    int take = Math.Min(copied - dst, PcmChunkSize - offset);
                    for (int k = 0; k < take; k++) data[dst + k] = chunk[offset + k] / 32767f;
                    dst += take;
                    src += take;
                }
                if (copied < data.Length) Array.Clear(data, copied, data.Length - copied);
                position += copied;
                return false;
            }
            var samples = mp3Samples(__instance);
            if (samples == null)
            {
                Array.Clear(data, 0, data.Length);
                return false;
            }
            if (!eof && samples.Count < need)
            {
                var stream = mp3Stream(__instance);
                if (stream == null) eof = true;
                else
                {
                    int bytes = data.Length * 2;
                    var buf = state.Bytes;
                    if (buf == null || buf.Length < bytes) state.Bytes = buf = new byte[bytes];
                    while (samples.Count < need)
                    {
                        int read = stream.Read(buf, 0, bytes);
                        mp3Times(__instance)++;
                        int pairs = read & ~1;
                        for (int i = 0; i < pairs; i += 2)
                            samples.Add((short)((buf[i + 1] << 8) | buf[i]) / 32767f);
                        if (read != bytes)
                        {
                            eof = true;
                            CloseMp3Stream(__instance);
                            break;
                        }
                    }
                }
            }
            int avail = samples.Count - position;
            int count = avail > 0 ? Math.Min(data.Length, avail) : 0;
            for (int j = 0; j < count; j++) data[j] = samples[position + j];
            if (count < data.Length) Array.Clear(data, count, data.Length - count);
            position += count;
        }
        return false;
    }

    private static bool SeekMp3(RDMP3Stream __instance, int newPosition)
    {
        var state = streams.GetOrCreateValue(__instance);
        lock (state.Sync)
        {
            int channels = state.Channels;
            if (channels <= 0)
            {
                var stream = mp3Stream(__instance);
                if (stream != null) channels = state.Channels = stream.ChannelCount;
            }
            if (channels <= 0) channels = 2;
            mp3Position(__instance) = Math.Max(0, newPosition) * channels;
        }
        return false;
    }

    private static bool UnloadMp3(RDMP3Stream __instance)
    {
        var state = streams.GetOrCreateValue(__instance);
        lock (state.Sync)
        {
            state.Disposed = true;
            state.Chunks = null;
            state.SampleCount = 0;
            CloseMp3Stream(__instance);
            ref var samples = ref mp3Samples(__instance);
            if (samples != null)
            {
                samples.Clear();
                samples = null;
            }
        }
        return false;
    }

    // Avoid ~256 MB LOH List<float> doubling churn when decoding full MP3s in editor/CLS.
    private static bool LoadMp3Data(AudioClipData __instance, string path)
    {
        clipDataPath(__instance) = path;
        using var stream = new MP3Stream(path);
        var state = new StreamState { Chunks = new List<short[]>(64) };
        var buf = new byte[4096];
        int read = 4096;
        while (read == 4096 && stream.Length - stream.Position >= 1000 && !clipDataStop(__instance))
        {
            read = stream.Read(buf, 0, 4096);
            AppendPcm(state, buf, read);
        }
        if (clipDataStop(__instance)) return false;
        __instance.frequency = stream.Frequency;
        __instance.channelCount = stream.ChannelCount;
        __instance.frameCount = __instance.channelCount > 0 ? state.SampleCount / __instance.channelCount : 0;
        decoded.Remove(__instance);
        decoded.Add(__instance, state);
        stream.Flush();
        stream.Close();
        clipDataSetLoaded(__instance, true);
        return false;
    }

    // Copy the song into the clip piece by piece. One float[] for a five minute song is 100 MB that the heap never gives back.
    private static bool CreateDecoded(AudioClipData __instance, ref AudioClip __result)
    {
        if (!decoded.TryGetValue(__instance, out var state)) return true;
        int channels = __instance.channelCount, total = __instance.frameCount * channels;
        __result = AudioClip.Create("audio", __instance.frameCount, channels, __instance.frequency, stream: false);
        var part = new float[PcmChunkSize];
        for (int at = 0; at < total; at += PcmChunkSize)
        {
            var chunk = state.Chunks[at >> PcmChunkShift];
            int count = Math.Min(PcmChunkSize, total - at);
            for (int i = 0; i < count; i++) part[i] = chunk[i] / 32767f;
            __result.SetData(new ReadOnlySpan<float>(part, 0, count), at / channels);
        }
        return false;
    }

    internal static bool CanPreload() =>
        RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(AudioManager), "FindOrLoadAudioClip",
            new[] { typeof(string), typeof(string), typeof(bool) })) &&
        RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(scrConductor), "PlayHitTimes", Type.EmptyTypes)) &&
        RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(scrConductor), "Update", Type.EmptyTypes)) &&
        RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(scrConductor), "StartMusicCo")) &&
        RenderGuard.Exclusive(AccessTools.EnumeratorMoveNext(AccessTools.DeclaredMethod(typeof(scrConductor), "StartMusicCo"))) &&
        RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(scrConductor), "StartMusic"));

    private static void PrepareFloors(List<scrFloor> floors, LevelData levelData, bool __runOriginal)
    {
        if (!__runOriginal || !LevelLifecycle.MainThread || VirtualTileRuntime.Owns(floors)) return;
        Index(floors);
        if (!Main.Settings.PreloadBuiltInSounds || prepared == LevelLifecycle.LoadNumber ||
            !LevelLifecycle.CustomLoad(floors, levelData) || !GCS.d_hitsounds || !ADOBase.conductor.isGameWorld) return;
        prepared = LevelLifecycle.LoadNumber;
        if (!CanPreload()) return;
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        int misses = 0;
        try
        {
            var manager = AudioManager.Instance;
            if (!manager || manager.audioLib == null) return;
            foreach (var name in ClipNames(floors, levelData.hitsound, ADOBase.conductor))
            {
                if (!manager.audioLib.TryGetValue(name, out var clip))
                {
                    misses++;
                    clip = manager.FindOrLoadAudioClip(name, null, false);
                }
                PotatoHitsoundPremixer.Warm(clip);
            }
        }
        catch (Exception e) { Main.Warn($"Built-in clip preparation stopped: {e.Message}"); }
        finally
        {
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000d / System.Diagnostics.Stopwatch.Frequency;
            Main.Log($"Built-in clips: {misses} cold misses; preparation {ms:F2} ms");
        }
    }

    internal static HashSet<string> ClipNames(List<scrFloor> floors, HitSound initial, scrConductor conductor)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        void Hit(HitSound sound)
        {
            if (sound != HitSound.None && (uint)sound < sounds.Length) names.Add(HitName(sound));
        }
        void Held(string part, Enum value)
        {
            string name = Enum.GetName(value.GetType(), value);
            if (name != null && name != "None") names.Add("sndHeldbeat" + part + name);
        }
        Hit(initial);
        Hit(conductor.hitSound);
        Hit(conductor.midspinHitSound);
        if (conductor.playCountdownHihats)
        {
            if (!conductor.fastTakeoff && conductor.countdownTicks > 0) Hit(HitSound.Hat);
            if (conductor.playEndingCymbal) names.Add("sndCymbalCrash");
        }
        bool hasHolds = floors.Exists(f => f.holdLength >= 0);
        if (hasHolds)
        {
            Held("Start", conductor.holdStartSound);
            Held("Loop", conductor.holdLoopSound);
            Held("Mid", conductor.holdMidSound);
            Held("End", conductor.holdEndSound);
        }
        foreach (var floor in floors)
        {
            if (floor.setHitsound) Hit(floor.setHitsound.hitSound);
            if (floor.countdownTicks > 0) Hit(HitSound.Hat);
            if (floor.freeroam) { Hit(floor.freeroamSoundOnBeat); Hit(floor.freeroamSoundOffBeat); }
            if (floor.prevfloor && floor.numPlanets != floor.prevfloor.numPlanets)
                Hit(floor.numPlanets > floor.prevfloor.numPlanets ? HitSound.VehiclePositive : HitSound.VehicleNegative);
            foreach (var fx in floor.plusEffects)
            {
                if (fx is ffxPlaySound play && builtIn(play)) Hit(play.hitSound);
                if (!hasHolds || fx is not ffxSetHoldsound hold) continue;
                Held("Start", hold.holdStartSound);
                Held("Loop", hold.holdLoopSound);
                Held("Mid", hold.holdMidSound);
                Held("End", hold.holdEndSound);
            }
        }
        return names;
    }

    private static void Index(List<scrFloor> floors)
    {
        indexed = null;
        holds.Clear();
        if (!Gameplay || VirtualTileRuntime.Owns(floors)) return;
        foreach (var floor in floors)
        foreach (var effect in floor.plusEffects)
        {
            if (effect is not ffxSetHoldsound setting) continue;
            holds[floor] = setting;
            break;
        }
        indexed = floors;
    }

    private static ffxSetHoldsound Hold(scrFloor floor)
    {
        if (!Gameplay || ADOBase.isInternalLevel) return floor.GetComponent<ffxSetHoldsound>();
        if (indexed != ADOBase.lm.listFloors) Index(ADOBase.lm.listFloors);
        return holds.TryGetValue(floor, out var setting) ? setting : null;
    }

    private static List<T> Reuse<T>(List<T> list)
    {
        if (!Gameplay || list == null || list.Capacity > 1_000_000) return new List<T>();
        list.Clear();
        return list;
    }

    private static float RepeatDelay(float delay, double start, double end)
    {
        if (ReverseHoldScheduleHelper.CanRepeat(start, end, delay)) return delay;
        if (start < end && delay >= 0) Main.Warn("Skipping non-advancing or oversized mid-hold schedule.");
        return -1f;
    }

    // Bind the private value types once. Keep stock scheduling, including its checkpoint and hold rules.
    private static Action<scrConductor> BindSchedule<H, L>() where H : struct where L : struct
    {
        var hits = AccessTools.FieldRefAccess<scrConductor, List<H>>("hitSoundsData");
        var holds = AccessTools.FieldRefAccess<scrConductor, List<L>>("holdSoundsData");
        var sound = AccessTools.StructFieldRefAccess<H, HitSound>("hitSound");
        var at = AccessTools.StructFieldRefAccess<H, double>("time");
        var volume = AccessTools.StructFieldRefAccess<H, float>("volume");
        var name = AccessTools.StructFieldRefAccess<L, string>("name");
        var start = AccessTools.StructFieldRefAccess<L, double>("time");
        var end = AccessTools.StructFieldRefAccess<L, double>("endTime");
        var gain = AccessTools.StructFieldRefAccess<L, float>("volume");
        var nextHit = AccessTools.FieldRefAccess<scrConductor, int>("nextHitSoundToSchedule");
        var nextHold = AccessTools.FieldRefAccess<scrConductor, int>("nextHoldSoundToSchedule");
        var nextExtra = AccessTools.FieldRefAccess<scrConductor, int>("nextExtraTickToSchedule");
        return c =>
        {
            foreach (var item in hits(c))
            {
                var h = item;
                PotatoHitsoundPremixer.Queue(HitName(sound(ref h)), at(ref h), volume(ref h));
            }
            foreach (var item in holds(c))
            {
                var h = item;
                PotatoHitsoundPremixer.Queue(name(ref h), start(ref h), gain(ref h), end(ref h));
            }
            foreach (var tick in c.extraTicksCountdown)
                PotatoHitsoundPremixer.Queue("sndHat", tick.time, c.hitSoundVolume, priority: 10);
            nextHit(c) = nextHold(c) = nextExtra(c) = int.MaxValue;
        };
    }

    private static void Capture(scrConductor c)
    {
        if (PotatoHitsoundPremixer.Begin(c)) readSchedule(c);
        else if (c.isGameWorld) PotatoHitsoundPremixer.TrackStock(c);
    }

    private static void Publish(scrConductor __instance, bool __runOriginal)
    {
        if (!__runOriginal) return;
        if (!GCS.d_hitsounds && __instance.isGameWorld) PotatoHitsoundPremixer.TrackStock(__instance);
        PotatoHitsoundPremixer.Commit();
    }

    private static void StopSounds() => PotatoHitsoundPremixer.StopSounds();
    private static void Stop(scrConductor __instance)
    {
        PotatoHitsoundPremixer.Stop();
        if (!__instance) return;
        DropKept(__instance.song ? __instance.song.clip : null);
        ref var routine = ref startMusic(__instance);
        if (routine != null)
        {
            __instance.StopCoroutine(routine);
            routine = null;
        }
        if (__instance.song && __instance.song.volume <= 0f &&
            ADOBase.customLevel && ADOBase.customLevel.levelData != null && ADOBase.customLevel.levelData.volume > 0)
            __instance.song.volume = ADOBase.customLevel.levelData.volume * 0.01f;
    }

    private static void BeginScrub(out bool __state)
    {
        __state = AudioListener.pause;
        inScrub = true;
        scrubConductor = null;
        scrubTargetTime = double.NaN;
    }

    private static bool ScrubMusic(scrConductor __instance, double newTime)
    {
        if (!__instance) return false;
        AudioManager.Instance?.StopAllSounds();
        if (inScrub)
        {
            if (__instance.song) __instance.song.Stop();
            scrubConductor = __instance;
            scrubTargetTime = newTime;
            scrubDspTime = __instance.dspTime;
            float pitch = __instance.song && __instance.song.pitch > 0f ? __instance.song.pitch : 1f;
            __instance.dspTimeSong = __instance.dspTime - newTime / pitch - __instance.addoffset / pitch + 0.10000000149011612;
        }
        else ScheduleScrubbedSong(__instance, newTime);
        if (ADOBase.playerManager != null)
            foreach (scrPlayer item in ADOBase.playerManager)
                if (item) item.lastHit = newTime;
        return false;
    }

    private static void FinishScrub(scrConductor __instance)
    {
        if (!ReferenceEquals(scrubConductor, __instance) || double.IsNaN(scrubTargetTime)) return;
        double target = scrubTargetTime;
        scrubConductor = null;
        scrubTargetTime = double.NaN;
        ScheduleScrubbedSong(__instance, target, scrubDspTime);
    }

    private static Exception EndScrubAudio(bool __state, Exception __exception)
    {
        if (!inScrub) return __exception;
        inScrub = false;
        AudioListener.pause = __state;
        var c = scrubConductor;
        double target = scrubTargetTime;
        scrubConductor = null;
        scrubTargetTime = double.NaN;
        if (__exception == null && c && !double.IsNaN(target)) ScheduleScrubbedSong(c, target, scrubDspTime);
        return __exception;
    }

    // Stop -> seek -> PlayScheduled after ScrubToTime and AudioListener unpause avoids FMOD SetScheduledStartTime drops and out-of-range seeks.
    private static void ScheduleScrubbedSong(scrConductor c, double newTime, double? deferredFrom = null)
    {
        const double lead = 0.10000000149011612;
        double now = AudioSettings.dspTime;
        c.dspTime = now;
        lastReported(c) = now;
        prevFrameTime(c) = Time.unscaledTimeAsDouble;
        var song = c.song;
        float pitch = song && song.pitch > 0f ? song.pitch : 1f;
        if (song && song.clip)
        {
            double countdown = c.separateCountdownTime ? c.crotchetAtStart * (double)c.countdownTicks : 0.0;
            double target = newTime + c.addoffset - countdown;
            song.Stop();
            if (target < 0.0)
            {
                song.time = 0f;
                song.PlayScheduled(now + lead - target / pitch);
            }
            else
            {
                float seek = (float)target;
                if (seek < song.clip.length)
                {
                    song.time = seek;
                    song.PlayScheduled(now + lead);
                }
            }
        }
        // Quartz restores the chart clock in its postfix. Move only the DSP origin after unpausing.
        c.dspTimeSong = deferredFrom.HasValue ? c.dspTimeSong + (now - deferredFrom.Value)
            : now - newTime / pitch - c.addoffset / pitch + lead;
    }
    private static void Drain(scrConductor __instance)
    {
        if (__instance.hasSongStarted && __instance.isGameWorld && ADOBase.controller &&
            ADOBase.controller.state is States.Fail or States.Fail2)
        {
            PotatoHitsoundPremixer.StopHits(__instance);
            return;
        }
        PotatoHitsoundPremixer.Drain(__instance);
    }
    private static bool PlaySound(ffxPlaySound __instance, bool ___useHitSound, AudioMixerGroup ___group) =>
        PotatoHitsoundPremixer.PlaySound(__instance, ___useHitSound, ___group);

    private static void WarmSound(ffxPlaySound __instance, bool ___useHitSound, AudioMixerGroup ___group)
    {
        if (!LevelLifecycle.MainThread || !PotatoHitsoundPremixer.Enabled) return;
        if (___useHitSound && __instance.hitSound == HitSound.None) return;
        AudioClip clip;
        if (___useHitSound) clip = AudioManager.Instance.FindOrLoadAudioClip(HitName(__instance.hitSound));
        else AudioManager.Instance.audioLib.TryGetValue(__instance.soundKey, out clip);
        PotatoHitsoundPremixer.WarmEffect(___group, clip);
    }

    private static IEnumerable<CodeInstruction> Schedule(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var type = typeof(AudioAndHitsoundOptModule);
        var field = AccessTools.Field(typeof(scrConductor), "holdSoundsData");
        var list = field.FieldType;
        var item = list.GetGenericArguments()[0];
        int insert = code.FindIndex(c => c.Calls(AccessTools.Method(list, "Insert")));
        int count = code.FindIndex(c => c.Calls(AccessTools.PropertyGetter(list, "Count")));
        if (insert < 4 || count < 9 || insert + 8 >= code.Count || !code[insert - 3].LoadsField(field) ||
            !code[insert - 2].IsLdloc() || !code[count + 1].IsStloc() ||
            !Equals(code[count + 1].operand, code[insert - 2].operand) ||
            (code[insert + 8].opcode != OpCodes.Bgt_S && code[insert + 8].opcode != OpCodes.Bgt))
            throw new InvalidOperationException("Unexpected mid-hold loop IL");

        // The only fall-through from this back edge is the end of the reverse loop.
        // Other branches target the next original instruction and bypass the reversal.
        code.InsertRange(insert + 9, new[]
        {
            new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, field),
            code[insert - 2].Clone(),
            new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(ReverseHoldScheduleHelper),
                nameof(ReverseHoldScheduleHelper.ReverseAppended)).MakeGenericMethod(item))
        });
        code[insert - 2].opcode = OpCodes.Nop;
        code[insert - 2].operand = null;
        code[insert].operand = AccessTools.Method(list, "Add");

        // Guard both repeats at their shared delay comparison, leaving Once untouched.
        int check = code.FindLastIndex(count - 1, c => c.opcode == OpCodes.Blt_Un_S || c.opcode == OpCodes.Blt_Un);
        int first = code.FindLastIndex(check - 1, c => c.opcode == OpCodes.Blt_Un_S || c.opcode == OpCodes.Blt_Un);
        if (first < 2 || !code[first - 2].IsLdloc() || !code[first - 1].LoadsConstant(0f) ||
            !code[check - 1].LoadsConstant(0f) || !Equals(code[first - 2].operand, code[check - 2].operand) ||
            !code[count + 2].IsLdloc() || !code[insert + 7].IsLdloc())
            throw new InvalidOperationException("Unexpected repeat delay IL");
        code.InsertRange(first - 1, new[]
        {
            code[insert + 7].Clone(), code[count + 2].Clone(), CodeInstruction.Call(type, nameof(RepeatDelay)),
            new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Stloc, code[first - 2].operand)
        });

        int changes = 0;
        for (int i = code.Count - 2; i > 0; i--)
        {
            if (code[i].operand is MethodInfo { Name: "GetComponent", IsGenericMethod: true } method &&
                method.GetGenericArguments()[0] == typeof(ffxSetHoldsound))
            {
                code[i].opcode = OpCodes.Call;
                code[i].operand = AccessTools.Method(type, nameof(Hold));
                changes++;
            }
            if (code[i].opcode != OpCodes.Newobj || code[i].operand is not ConstructorInfo ctor) continue;
            if (ctor.DeclaringType == typeof(List<double>) && code[i + 1].opcode == OpCodes.Pop)
            {
                code[i].opcode = code[i + 1].opcode = OpCodes.Nop;
                code[i].operand = null;
                changes++;
            }
            else if (code[i + 1].opcode == OpCodes.Stfld && code[i + 1].operand is FieldInfo target &&
                target.DeclaringType == typeof(scrConductor) && target.FieldType == ctor.DeclaringType &&
                target.Name is "holdSoundsData" or "hitSoundsData" or "extraTicksCountdown")
            {
                code[i].opcode = OpCodes.Dup;
                code[i].operand = null;
                code.Insert(i + 1, new CodeInstruction(OpCodes.Ldfld, target));
                code.Insert(i + 2, new CodeInstruction(OpCodes.Call, AccessTools.Method(type, nameof(Reuse))
                    .MakeGenericMethod(target.FieldType.GetGenericArguments()[0])));
                changes++;
            }
        }
        if (changes != 5) throw new InvalidOperationException("Unexpected hitsound schedule IL");
        int ready = code.FindLastIndex(c => c.StoresField(AccessTools.Field(typeof(scrConductor), "hasSetMidspinHitsound")));
        if (ready < 1 || !code[ready - 1].LoadsConstant(0)) throw new InvalidOperationException("Missing schedule boundary");
        code.InsertRange(ready + 1, new[] { new CodeInstruction(OpCodes.Ldarg_0), CodeInstruction.Call(type, nameof(Capture)) });
        var play = AccessTools.DeclaredMethod(typeof(AudioManager), "Play");
        int calls = 0;
        foreach (var op in code)
        {
            if (!op.Calls(play)) continue;
            op.operand = AccessTools.Method(typeof(PotatoHitsoundPremixer), nameof(PotatoHitsoundPremixer.Countdown));
            calls++;
        }
        if (calls != 2) throw new InvalidOperationException("Unexpected countdown calls");
        return code;
    }

    public static string HitName(HitSound sound) =>
        (uint)sound < sounds.Length ? sounds[(int)sound] ??= "snd" + sound : "snd" + sound;

    private static IEnumerable<CodeInstruction> HitNames(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        int i = code.FindIndex(c => c.opcode == OpCodes.Ldstr && c.operand as string == "snd");
        if (i < 0 || i + 5 >= code.Count || code[i + 2].opcode != OpCodes.Ldflda ||
            code[i + 3].opcode != OpCodes.Constrained || code[i + 3].operand as Type != typeof(HitSound) ||
            code[i + 4].operand is not MethodInfo { Name: "ToString" } || code[i + 5].operand is not MethodInfo { Name: "Concat" })
            throw new InvalidOperationException("Unexpected hit name IL");
        code[i + 2].opcode = OpCodes.Ldfld;
        foreach (int offset in new[] { 0, 3, 4 })
        {
            code[i + offset].opcode = OpCodes.Nop;
            code[i + offset].operand = null;
        }
        code[i + 5].operand = AccessTools.Method(typeof(AudioAndHitsoundOptModule), nameof(HitName));
        return code;
    }

    private static bool Clip(AudioManager __instance, string clipName, string internalLevelName, bool fromBundle, ref AudioClip __result) =>
        fromBundle || internalLevelName != null || clipName == null || !__instance.audioLib.TryGetValue(clipName, out __result);

    private static void Warm(scrConductor __instance)
    {
        if (__instance && __instance.song) __instance.song.Stop();
        if (PotatoHitsoundPremixer.Enabled) return;
        if (!Gameplay || !__instance.isGameWorld || !GCS.d_hitsounds) return;
        var manager = AudioManager.Instance;
        var parent = container(manager);
        if (!parent || !manager.audioSourcePrefab) return;
        warmOwner = manager;
        warmed.RemoveWhere(static source => !source);
        int needed = 48 - manager.reusableSources.Count - manager.liveSources.Count;
        for (int i = 0; i < needed; i++)
        {
            var source = UnityEngine.Object.Instantiate(manager.audioSourcePrefab, parent.transform);
            source.gameObject.SetActive(false);
            manager.reusableSources.Enqueue(source);
            warmed.Add(source);
        }
    }

    private static AudioClip keptClip;
    private static RDMP3Stream keptStream;

    // Free the song of the previous level once the conductor holds another one.
    private static void DropKept(AudioClip current)
    {
        if (keptClip && keptClip == current) return;
        if (keptStream != null) UnloadMp3(keptStream);
        if (keptClip) UnityEngine.Object.Destroy(keptClip);
        keptStream = null;
        keptClip = null;
    }

    private static void Flush(AudioManager __instance)
    {
        PotatoHitsoundPremixer.DisposeAll();
        var current = ADOBase.conductor && ADOBase.conductor.song ? ADOBase.conductor.song.clip : null;
        DropKept(current);
        // FlushData replaces reusableSources without destroying queued GameObjects, and drops external clips/MP3 streams.
        if (__instance.reusableSources != null)
            foreach (var source in __instance.reusableSources)
                if (source) UnityEngine.Object.Destroy(source.gameObject);
        warmed.Clear();
        if (__instance.audioLib != null)
        {
            foreach (var pair in __instance.audioLib)
            {
                if (!pair.Key.EndsWith("*external", StringComparison.Ordinal) ||
                    __instance.audioLibHandles != null && __instance.audioLibHandles.ContainsKey(pair.Key)) continue;
                var clip = pair.Value;
                if (!clip) continue;
                // A level that fails to open leaves the old level and its song in place.
                if (clip == current) { keptClip = clip; continue; }
                clip.UnloadAudioData();
                UnityEngine.Object.Destroy(clip);
            }
        }
        if (__instance.rdMP3Streams != null)
            for (int i = 0; i < __instance.rdMP3Streams.Count; i++)
                if (__instance.rdMP3Streams[i] is { } stream)
                {
                    if (keptClip && mp3Clip(stream) == keptClip) keptStream = stream;
                    else UnloadMp3(stream);
                }
        if (__instance.musicTracks != null)
            for (int i = __instance.musicTracks.Count - 1; i >= 0; i--)
                if (!__instance.musicTracks[i].audioSource) __instance.musicTracks.RemoveAt(i);
    }

    private static void Flushed(AudioManager __instance) => __instance.musicTracks?.Clear();

    private static string Number(ref int count) =>
        (uint)count < numbers.Length ? numbers[count] ??= count.ToString() : count.ToString();

    private static string Localized(string key, Dictionary<string, object> parameters = null)
    {
        if (!Gameplay || parameters != null) return RDString.Get(key, parameters);
        if (language != RDString.language || gamepad != ADOBase.isGamepad)
        {
            language = RDString.language;
            gamepad = ADOBase.isGamepad;
            localized.Clear();
            oldAuto = null;
        }
        if (!localized.TryGetValue(key, out string value)) localized.Add(key, value = RDString.Get(key));
        return value;
    }

    private static void SetText(Text text, string value)
    {
        if (!Gameplay || text.text != value) text.text = value;
    }

    private static IEnumerable<CodeInstruction> Countdown(IEnumerable<CodeInstruction> instructions)
    {
        var number = AccessTools.DeclaredMethod(typeof(int), "ToString", Type.EmptyTypes);
        var localize = AccessTools.DeclaredMethod(typeof(RDString), "Get");
        var setter = AccessTools.PropertySetter(typeof(Text), "text");
        foreach (var code in instructions)
        {
            string name = code.Calls(number) ? nameof(Number) : code.Calls(localize) ? nameof(Localized) :
                code.Calls(setter) ? nameof(SetText) : null;
            if (name != null)
            {
                code.opcode = OpCodes.Call;
                code.operand = AccessTools.Method(typeof(AudioAndHitsoundOptModule), name);
            }
            yield return code;
        }
    }

    private static bool DebugText(scrShowIfDebug __instance, Text ___txt, Color ___defaultColor, Color ___orangeColor)
    {
        if (!Gameplay) return true;
        if ((__instance.hideWithNoAuto && RDC.noAutoHud) || RDC.noHud || GCS.d_recording)
        {
            if (___txt.enabled) ___txt.enabled = false;
            return false;
        }
        var color = ___defaultColor;
        string value = null;
        if (RDC.auto)
        {
            value = RDC.debug ? string.Empty : Localized("status.autoplay");
            if (!RDC.debug && RDC.useOldAuto) value = oldAuto ??= value + " (old)";
        }
        else
        {
            var floor = scrController.instance.currFloor;
            if (floor && floor.nextfloor && floor.nextfloor.showStatusText && !ADOBase.sceneName.IsTaro())
            {
                value = Localized("status.autoTile");
                color = ___orangeColor;
            }
            else if (RDC.debug) value = "Debug Mode";
        }
        if (!___txt.color.Equals(color)) ___txt.color = color;
        if (value != null || ___txt.enabled || __instance.hideWithNoAuto) SetText(___txt, value ?? string.Empty);
        if (___txt.enabled != (value != null)) ___txt.enabled = value != null;
        return false;
    }
}
