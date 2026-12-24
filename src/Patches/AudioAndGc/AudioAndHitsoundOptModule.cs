using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using ADOFAI;
using HarmonyLib;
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
    public string DisplayName => "Audio and hitsounds";
    public string Category => "Audio & GC";
    public bool IsEnabled(PotatoSettings settings) => settings.AudioAndHitsoundOpt;
    private static bool Gameplay => ADOBase.isScnGame && !ADOBase.isLevelEditor;
    private static readonly Dictionary<scrFloor, ffxSetHoldsound> holds = new();
    private static List<scrFloor> indexed;
    private static readonly Dictionary<string, string> localized = new();
    private static SystemLanguage language;
    private static bool gamepad;
    private static string oldAuto;
    private static readonly string[] numbers = new string[256];
    private static readonly string[] sounds = new string[(int)HitSound.VehicleNegative + 1];
    private static readonly AccessTools.FieldRef<AudioManager, GameObject> container =
        AccessTools.FieldRefAccess<AudioManager, GameObject>("audioSourceContainer");
    private static readonly HashSet<AudioSource> warmed = new();
    private static AudioManager warmOwner;
    private static int prepared = -1;
    private static readonly AccessTools.FieldRef<ffxPlaySound, bool> builtIn =
        AccessTools.FieldRefAccess<ffxPlaySound, bool>("useHitSound");
    private static Action<scrConductor> readSchedule;
    private sealed class Buffer { public byte[] Bytes; }
    private static readonly ConditionalWeakTable<RDMP3Stream, Buffer> buffers = new();

    public void OnResetCaches()
    {
        PotatoHitsoundPremixer.Reset(Main.Context?.Registry.Applied.Count == 0);
        holds.Clear();
        indexed = null;
        localized.Clear();
        oldAuto = null;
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
        Prefix(typeof(RDMP3Stream), "CreateMP3Stream", nameof(Prepare));
        Rewrite(typeof(RDMP3Stream), "OnAudioRead", nameof(Read));
        var conductor = typeof(scrConductor);
        readSchedule = (Action<scrConductor>)AccessTools.Method(typeof(AudioAndHitsoundOptModule), nameof(BindSchedule))
            .MakeGenericMethod(AccessTools.Field(conductor, "hitSoundsData").FieldType.GetGenericArguments()[0],
                AccessTools.Field(conductor, "holdSoundsData").FieldType.GetGenericArguments()[0]).Invoke(null, null);
        harmony.Patch(AccessTools.DeclaredMethod(conductor, "PlayHitTimes"),
            transpiler: Patch(nameof(Schedule)), postfix: Patch(nameof(Publish)));
        harmony.Patch(AccessTools.DeclaredMethod(conductor, "Update"),
            transpiler: Patch(nameof(HitNames)), postfix: Patch(nameof(Drain)));
        Prefix(typeof(AudioManager), "StopAllSounds", nameof(StopSounds));
        Prefix(conductor, "Rewind", nameof(Stop));
        Prefix(typeof(ffxPlaySound), "StartEffect", nameof(PlaySound));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(ffxPlaySound), "Decode"), postfix: Patch(nameof(WarmSound)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scnGame), "ApplyEventsToFloors",
            new[] { typeof(List<scrFloor>), typeof(LevelData), typeof(scrLevelMaker), typeof(List<LevelEvent>) }),
            postfix: Patch(nameof(PrepareFloors)));
        Prefix(typeof(AudioManager), "FindOrLoadAudioClip", nameof(Clip));
        Prefix(typeof(AudioManager), "FlushData", nameof(Flush));
        Prefix(typeof(scrConductor), "StartMusicCo", nameof(Warm));
        Rewrite(typeof(scrCountdown), "Update", nameof(Countdown));
        Prefix(typeof(scrShowIfDebug), "Update", nameof(DebugText));
        PotatoHitsoundPremixer.Install();
    }

    private static void Prepare(RDMP3Stream __instance)
    {
        var buffer = buffers.GetOrCreateValue(__instance);
        buffer.Bytes ??= new byte[65536];
    }

    private static byte[] GetBuffer(int length, RDMP3Stream stream)
    {
        if (!buffers.TryGetValue(stream, out var buffer)) buffer = buffers.GetOrCreateValue(stream);
        if (buffer.Bytes == null || buffer.Bytes.Length < length) buffer.Bytes = new byte[length];
        else Interlocked.Increment(ref PotatoStats.AudioCallbackAllocsAvoided);
        return buffer.Bytes;
    }

    private static IEnumerable<CodeInstruction> Read(IEnumerable<CodeInstruction> instructions)
    {
        int replaced = 0;
        foreach (var code in instructions)
        {
            if (code.opcode == OpCodes.Newarr && code.operand as Type == typeof(byte))
            {
                code.opcode = OpCodes.Ldarg_0;
                code.operand = null;
                yield return code;
                yield return CodeInstruction.Call(typeof(AudioAndHitsoundOptModule), nameof(GetBuffer));
                replaced++;
            }
            else yield return code;
        }
        if (replaced != 1) throw new InvalidOperationException("Unexpected MP3 buffer allocation IL");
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
        PotatoStats.GuardAttempts++;
        if (!CanPreload()) { PotatoStats.GuardFallbacks++; return; }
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
            PotatoStats.ColdSounds += misses;
            PotatoStats.SoundPrepMs = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000d / System.Diagnostics.Stopwatch.Frequency;
            Main.Log($"Built-in clips: {misses} cold misses; preparation {PotatoStats.SoundPrepMs:F2} ms");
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
    private static void Stop() => PotatoHitsoundPremixer.Stop();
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
        if (!PotatoHitsoundPremixer.Enabled || !LevelLifecycle.MainThread) return;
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

    private static void Flush(AudioManager __instance)
    {
        PotatoHitsoundPremixer.DisposeAll();
        // FlushData discards its queue. Only dispose inactive sources we created.
        foreach (var source in __instance.reusableSources)
            if (warmed.Remove(source) && source) UnityEngine.Object.Destroy(source.gameObject);
        warmed.RemoveWhere(static source => !source);
    }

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
