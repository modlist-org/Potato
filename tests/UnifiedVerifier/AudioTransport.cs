using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using HarmonyLib;
using Potato;
using UnityEngine;
using Mixer = Potato.PotatoHitsoundPremixer;
using Runtime = Potato.VirtualTileRuntime;

static partial class Program
{
    static class AudioTransport
    {
        const int rate = 48000;
        delegate float Pitch(IntPtr source);
        [DllImport("__Internal")]
        static extern void mono_add_internal_call(string name, Pitch callback);
        static float pitch = 1;
        static readonly Pitch Speed = _ => pitch;
        static States state;
        static bool CurrentState(ref States __result) { __result = state; return false; }
        static readonly Flag Rate = () => rate;
        static HitsoundDsp dsp, effects;
        static int played;

        static bool Live(ref bool __result) { __result = true; return false; }
        static bool StopSounds() { Mixer.StopSounds(); return false; }
        static bool Play(string __0, double __1)
        {
            Require(__0 == "sndHat" && __1 > 0 && __1 < 5, "unexpected stock hit");
            played++;
            return false;
        }

        // No native GameObject in Mono. Keep Begin, Queue, Commit and DSP rendering intact.
        static bool Carrier(bool __2, ref Mixer __result)
        {
            __result = (Mixer)FormatterServices.GetUninitializedObject(typeof(Mixer));
            var bus = new HitsoundDsp(live: __2);
            AccessTools.Field(typeof(Mixer), "dsp").SetValue(__result, bus);
            if (__2) { effects = bus; return false; }
            dsp = bus;
            AccessTools.Field(typeof(Mixer), "lastName").SetValue(null, "sndHat");
            AccessTools.Field(typeof(Mixer), "lastPcm").SetValue(null, new HitsoundPcm(new[] { .5f }, 1, rate, rate));
            return false;
        }

        internal static void Check()
        {
            mono_add_internal_call("UnityEngine.AudioSource::GetPitch_Injected", Speed);
            Program.mono_add_internal_call("UnityEngine.AudioSettings::GetSampleRate", Rate);
            Program.mono_add_internal_call("UnityEngine.Behaviour::get_isActiveAndEnabled_Injected", Readable);
            using var objects = new UnityObjects();
            var c = objects.Live<scrConductor>();
            c.song = objects.Live<AudioSource>();
            c.extraTicksCountdown = new();
            c.isGameWorld = c.hasSongStarted = true;
            c.hitSound = HitSound.Hat;
            c.hitSoundVolume = 1;
            c.dspTimeSong = 1;
            var gc = objects.Live<RDConstants>();
            gc.hitSoundOffsets = new();
            var session = (EditorSession)FormatterServices.GetUninitializedObject(typeof(EditorSession));
            var stage = AccessTools.Property(typeof(EditorSession), "Stage");
            void Set(string key, object value) => AccessTools.Property(typeof(Runtime), key).SetValue(null, value);
            bool Pending() => Field<bool>(typeof(VirtualAudioBridge), "pending");
            void Drain() => Invoke(typeof(VirtualAudioBridge), "Drain", c);
            var old = (GCS.d_hitsounds, GCS.checkpointNum);
            var h = new Harmony("tests.audio.transport");
            var controller = AccessTools.Field(typeof(scrController), "_instance");
            var previous = controller.GetValue(null);
            using var s = VirtualFixture.Tiny(new float[10001]);
            try
            {
                h.Patch(AccessTools.PropertyGetter(typeof(Runtime), "Live"), prefix: new HarmonyMethod(typeof(AudioTransport), nameof(Live)));
                h.Patch(AccessTools.Method(typeof(Mixer), "Create"), prefix: new HarmonyMethod(typeof(AudioTransport), nameof(Carrier)));
                h.Patch(AccessTools.Method(typeof(AudioManager), "StopAllSounds"), prefix: new HarmonyMethod(typeof(AudioTransport), nameof(StopSounds)));
                h.Patch(AccessTools.Method(typeof(AudioManager), "Play"), prefix: new HarmonyMethod(typeof(AudioTransport), nameof(Play)));
                h.Patch(AccessTools.Method(typeof(scrConductor), "PlayHitTimes"), prefix: new HarmonyMethod(typeof(VirtualAudioBridge), "Schedule"));
                h.Patch(AccessTools.PropertyGetter(typeof(scrController).BaseType, "state"), prefix: new HarmonyMethod(typeof(AudioTransport), nameof(CurrentState)));
                controller.SetValue(null, objects.Live<scrController>());
                AccessTools.Field(typeof(scrConductor), "_instance").SetValue(null, c);
                AccessTools.Field(typeof(AudioManager), "_instance").SetValue(null, objects.Live<AudioManager>());
                AccessTools.Field(typeof(RDConstants), "internalData").SetValue(null, gc);
                (GCS.d_hitsounds, GCS.checkpointNum) = (true, 0);
                Set("Store", s);
                Set("Ready", true);
                Set("Borrower", session);
                Set("PortalId", 10001);
                stage.SetValue(session, EditorStage.Playing);
                Mixer.Install();
                VirtualFixture.Build(s, 10000000);
                VirtualAttachmentsBridge.Index(s, 1, new(), HitSound.Hat);
                c.PlayHitTimes();
                Require(Field<bool>(typeof(VirtualAudioBridge), "premixed"), "initial schedule");
                Invoke(typeof(Mixer), "PrepareEffects", c, null);
                var queue = Field<HitsoundTriggers>(typeof(Mixer), "triggers");
                var impulse = new HitsoundPcm(new[] { .125f }, 1, rate, rate);
                Require(queue.Push(new HitsoundVoice(impulse, 0, 1)) &&
                    queue.Push(new HitsoundVoice(impulse, rate / 2, 1)), "PlaySound admission");
                var block = new float[2048];
                void CheckEffects(int start)
                {
                    effects.Render(block, 2, start);
                    Require(queue.Drained == (start > rate / 2), "PlaySound drain boundary");
                    for (int i = 0; i < block.Length; i++)
                    {
                        int frame = start + i / 2;
                        float expected = frame == 0 || frame == rate / 2 ? .125f : 0;
                        if (block[i] != expected)
                            throw new Exception($"PlaySound frame {frame}, channel {i % 2}: expected {expected}, got {block[i]}");
                    }
                }
                CheckEffects(0); // The second onset is now in the audio thread's pending heap.
                played = 0;
                Mixer.PremixerEnabled = false;
                Drain();
                Require(played == 8192 && Field<object>(typeof(VirtualAudioBridge), "hits") == null, "live OFF dispatch " + played);
                Console.WriteLine("#37 live OFF 10001 Hat → 8192 stock calls in 5 s PASS");
                for (int start = block.Length / 2; start < rate; start += block.Length / 2)
                    CheckEffects(start);
                Console.WriteLine("4.1 live OFF PlaySound frames 0 and 24000 exactly once PASS");

                Set("PortalId", 16);
                s.Apply(60000, 1, 1, 1, .001);
                // Switch back while one effect is pending in the heap and another is still in the ring.
                Mixer.PremixerEnabled = true;
                Drain();
                Require(!Pending() && Field<bool>(typeof(VirtualAudioBridge), "premixed"), "live ON");
                Require(queue.Push(new HitsoundVoice(impulse, 2048, 1)), "heap admission");
                effects.Render(block, 2, 0);
                Require(queue.Push(new HitsoundVoice(impulse, 1024, 1)), "ring admission");
                Mixer.PremixerEnabled = false;
                Drain();
                Mixer.PremixerEnabled = true;
                Drain();
                foreach (int frame in new[] { 1024, 2048 })
                {
                    effects.Render(block, 2, frame);
                    Require(block[0] == .125f && block[1] == .125f && block.Skip(2).All(x => x == 0),
                        "live OFF/ON PlaySound " + frame);
                }
                Require(queue.Push(new HitsoundVoice(impulse, 4096, 1)), "stop admission");
                effects.Render(block, 2, 3072);
                AudioManager.Instance.StopAllSounds();
                effects.Render(block, 2, 4096);
                Require(block.All(x => x == 0), "PlaySound survived explicit stop");
                Console.WriteLine("4.1 live OFF/ON heap and ring, explicit stop cancellation PASS");
                c.PlayHitTimes();
                foreach (bool schedule in new[] { true, false })
                {
                    stage.SetValue(session, EditorStage.PausedPlay);
                    if (schedule) c.PlayHitTimes();
                    else Mixer.Stop();
                    Drain();
                    Require(Pending(), "paused schedule lost");
                    dsp.Render(block, 2, (long)c.dspTimeSong * rate);
                    Require(block.All(x => x == 0), "paused ghost samples");
                    c.dspTimeSong++;
                    stage.SetValue(session, EditorStage.Playing);
                    Drain();
                    Require(!Pending() && Field<bool>(typeof(VirtualAudioBridge), "premixed"), "resume schedule missing");
                    dsp.Render(block, 2, (long)c.dspTimeSong * rate);
                    for (int i = 0; i < block.Length; i++)
                        Require(block[i] == (i / 2 >= 48 && i / 2 <= 16 * 48 && i / 2 % 48 == 0 ? .5f : 0), "resume sample " + i);
                }
                GCS.checkpointNum = 3;
                pitch = 2;
                c.crotchetAtStart = .001;
                c.countdownSpeedMultiplier = 1;
                c.countdownTicks = 2;
                Drain();
                double at = 0;
                Require(!VirtualAudioBridge.Countdown(c, 0, ref at) && Math.Abs(at - c.dspTimeSong - .001) < 1e-8,
                    "pitch-adjusted checkpoint countdown " + at);
                dsp.Render(block, 2, (long)c.dspTimeSong * rate);
                Require(Array.FindIndex(block, x => x != 0) == 2 * 96, "checkpoint retimed first hit");
                foreach (var fail in new[] { States.Fail, States.Fail2 })
                {
                    state = fail;
                    c.PlayHitTimes();
                    Invoke(typeof(AudioAndHitsoundOptModule), "Drain", c);
                    dsp.Render(block, 2, (long)c.dspTimeSong * rate);
                    Require(block.All(x => x == 0) && Field<object>(typeof(Mixer), "owner") == null, "fail ghost");
                }
                state = States.PlayerControl;
                c.PlayHitTimes();
                GCS.d_hitsounds = false;
                Drain();
                Require(Pending(), "hotkey off");
                GCS.d_hitsounds = true;
                Drain();
                Require(!Pending() && Field<bool>(typeof(VirtualAudioBridge), "premixed"), "hotkey re-enable");
                Console.WriteLine("4.1 checkpoint 3 ×2 pitch, Fail/Fail2 retirement and hotkey reschedule PASS");
                stage.SetValue(session, EditorStage.PausedPlay);
                c.PlayHitTimes();
                VirtualAudioBridge.Reset();
                Require(!Pending(), "reset retained pending schedule");
                Console.WriteLine("#37 editor resume after schedule / retirement: 16 stereo impulses, 0 sample error, 0 ghosts PASS");
            }
            finally
            {
                VirtualAudioBridge.Reset();
                Mixer.PremixerEnabled = true;
                pitch = 1;
                controller.SetValue(null, previous);
                Mixer.Reset(true);
                VirtualAttachmentsBridge.ReleaseIndex();
                (GCS.d_hitsounds, GCS.checkpointNum) = old;
                Set("Store", null);
                Set("Ready", false);
                Set("Borrower", null);
                Set("PortalId", 0);
                AccessTools.Field(typeof(scrConductor), "_instance").SetValue(null, null);
                AccessTools.Field(typeof(AudioManager), "_instance").SetValue(null, null);
                AccessTools.Field(typeof(RDConstants), "internalData").SetValue(null, null);
                h.UnpatchAll(h.Id);
            }
        }
    }
}
