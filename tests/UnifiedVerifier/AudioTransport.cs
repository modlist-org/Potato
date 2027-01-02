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
        delegate void BufferSize(out int frames, out int buffers);
        [DllImport("__Internal")]
        static extern void mono_add_internal_call(string name, BufferSize callback);
        static readonly BufferSize DspBuffer = (out int frames, out int buffers) => { frames = 1024; buffers = 4; };
        static States state;
        static bool CurrentState(ref States __result) { __result = state; return false; }
        static readonly Flag Rate = () => rate;
        static HitsoundDsp dsp, effects;
        static int played;

        static bool Live(ref bool __result) { __result = true; return false; }
        static object[] rendered;
        static bool Collect(System.Collections.IEnumerable __5)
        {
            rendered = __5.Cast<object>().ToArray();
            return false;
        }

        static void CheckRendererAudio(string path, scrConductor c)
        {
            var assembly = System.Reflection.Assembly.LoadFrom(path);
            var spec = assembly.GetType("ADOFAIRenderer.API.Audio.AudioEventSpec", true);
            var h = new Harmony("tests.renderer.audio");
            var active = AccessTools.Field(typeof(RendererAudio), "timelineActive");
            var old = active.GetValue(null);
            try
            {
                RendererAudio.Attach(h, assembly);
                active.SetValue(null, (Func<bool>)(() => true));
                captureDelta = 1f / 60;
                var mixer = assembly.GetType("ADOFAIRenderer.Util.Audio.OfflineAudioMixer", true);
                var seal = mixer.GetMethod("SealStaticEvents");
                h.Patch(seal, prefix: new HarmonyMethod(typeof(AudioTransport), nameof(Collect)) { priority = Priority.Last });
                c.PlayHitTimes();
                var user = RendererAudio.SongEvent("sndTest", .25, .75, .75f);
                var events = Array.CreateInstance(spec, 1);
                events.SetValue(user, 0);
                seal.Invoke(FormatterServices.GetUninitializedObject(mixer), new object[] { 0d, 0d, 1d, 1d, null, events });
                object Get(object item, string name) => spec.GetProperty(name).GetValue(item);
                Require(rendered.Length == 10002 && rendered[0] == user && (bool)Get(user, "Loop") &&
                    (double)Get(user, "EndTime") == .75 && (float)Get(user, "Volume") == .75f, "Renderer hold / user events");
                var hit = rendered[1];
                Runtime.Store.Read(1, out var floor);
                Require((string)Get(hit, "ClipKey") == "sndHat" && (float)Get(hit, "Volume") == c.hitSoundVolume &&
                    Get(hit, "TimeBase").ToString() == "SongTime" &&
                    Get(hit, "Category").ToString() == "hitsound" && !(bool)Get(hit, "Loop") &&
                    Math.Abs((double)Get(hit, "StartTime") - floor.EntryTime) < 1e-8, "Renderer virtual hit");
                Console.WriteLine("Renderer Audio API: virtual hits, hold loop and user event PASS");
            }
            finally
            {
                rendered = null;
                captureDelta = 0;
                active.SetValue(null, old);
                h.UnpatchAll(h.Id);
            }
        }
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

        static AudioClip made;
        static int madeFrames;
        static float[] written;
        delegate int SetClip(IntPtr clip, IntPtr span, int offset);
        [DllImport("__Internal")]
        static extern void mono_add_internal_call(string name, SetClip callback);
        static readonly SetClip SetSamples = (_, span, offset) =>
        {
            Marshal.Copy(Marshal.ReadIntPtr(span), written, offset * 2, Marshal.ReadInt32(span, IntPtr.Size));
            return 1;
        };
        static readonly ShaderId Channels = _ => 2, Samples = _ => madeFrames, Frequency = _ => rate, Zero = _ => 0, Loaded = _ => 2;
        static readonly SetClip ReadSamples = (_, _, _) => 1;
        static bool Create(int lengthSamples, ref AudioClip __result) { madeFrames = lengthSamples; __result = made; return false; }

        static void Clips()
        {
            Program.mono_add_internal_call("UnityEngine.AudioClip::get_channels_Injected", Channels);
            Program.mono_add_internal_call("UnityEngine.AudioClip::get_samples_Injected", Samples);
            mono_add_internal_call("UnityEngine.AudioClip::SetData_Injected", SetSamples);
            using var objects = new UnityObjects();
            made = objects.Live<AudioClip>();
            var h = new Harmony("tests.audio.clips");
            h.Patch(AccessTools.DeclaredMethod(typeof(AudioClip), "Create", new[] { typeof(string), typeof(int), typeof(int), typeof(int),
                typeof(bool), typeof(AudioClip.PCMReaderCallback), typeof(AudioClip.PCMSetPositionCallback) }),
                prefix: new HarmonyMethod(typeof(AudioTransport), nameof(Create)));
            try
            {
                // Two and a half pieces, decoded 4096 bytes at a time as from a file.
                const int total = 2 * 32768 + 16384;
                var type = typeof(AudioAndHitsoundOptModule);
                var state = Activator.CreateInstance(type.GetNestedType("StreamState", System.Reflection.BindingFlags.NonPublic));
                AccessTools.Field(state.GetType(), "Chunks").SetValue(state, new System.Collections.Generic.List<short[]>());
                short Pcm(int i) => (short)(i * 7919);
                var bytes = new byte[4096];
                for (int at = 0; at < total; at += 2048)
                {
                    for (int i = 0; i < 2048; i++) BitConverter.GetBytes(Pcm(at + i)).CopyTo(bytes, i * 2);
                    Invoke(type, "AppendPcm", state, bytes, bytes.Length);
                }
                var data = new AudioClipData { frequency = rate, channelCount = 2, frameCount = total / 2 };
                var table = Field<object>(type, "decoded");
                table.GetType().GetMethod("Add").Invoke(table, new[] { data, state });
                written = new float[total];
                var call = new object[] { data, null };
                Require(!(bool)AccessTools.Method(type, "CreateDecoded").Invoke(null, call) && ReferenceEquals(call[1], made) &&
                    madeFrames == total / 2, "decoded clip");
                for (int i = 0; i < total; i++) Require(written[i] == Pcm(i) * 1f / 32767f, "decoded sample " + i);
                Console.WriteLine("MP3 clip filled in pieces, every sample as stock PASS");

                // A preview whose clip is destroyed gives its samples and its file back. Stock code must still be able to end a stream.
                var streams = new[] { "gone", "kept" }.Select(_ => (RDMP3Stream)FormatterServices.GetUninitializedObject(typeof(RDMP3Stream))).ToArray();
                try
                {
                    var manager = objects.Live<AudioManager>();
                    manager.rdMP3Streams = new(streams);
                    foreach (var stream in streams)
                    {
                        AccessTools.Field(typeof(RDMP3Stream), "stream").SetValue(stream,
                            FormatterServices.GetUninitializedObject(typeof(MP3Sharp.MP3Stream)));
                        call = new object[] { stream, 1f, null };
                        Require(!(bool)AccessTools.Method(type, "CreateMp3").Invoke(null, call) &&
                            AccessTools.Field(typeof(RDMP3Stream), "samples").GetValue(stream) != null, "MP3 stream without a sample list");
                    }
                    AccessTools.Field(typeof(RDMP3Stream), "clip").SetValue(streams[0], null);
                    Invoke(type, "DropPreviews", manager);
                    Require(manager.rdMP3Streams.Single() == streams[1] &&
                        AccessTools.Field(typeof(RDMP3Stream), "stream").GetValue(streams[0]) == null &&
                        AccessTools.Field(typeof(RDMP3Stream), "stream").GetValue(streams[1]) != null, "destroyed preview kept");
                    Console.WriteLine("MP3 previews of destroyed clips closed PASS");
                }
                finally { foreach (var stream in streams) GC.SuppressFinalize(stream); }

                foreach (string name in new[] { "loadType", "frequency", "loadState" })
                    Program.mono_add_internal_call($"UnityEngine.AudioClip::get_{name}_Injected",
                        name == "loadType" ? Zero : name == "frequency" ? Frequency : Loaded);
                mono_add_internal_call("UnityEngine.AudioClip::GetData_Injected", ReadSamples);
                foreach (int seconds in new[] { 5, 60 })
                {
                    madeFrames = seconds * rate;
                    var pcm = new HitsoundClipBank(rate).Read(made);
                    Require(pcm != null == (seconds == 5), $"clip of {seconds} s in the premixer bank");
                }
                Console.WriteLine("Long PlaySound clip stays with the game PASS");
            }
            finally { h.UnpatchAll(h.Id); written = null; made = null; }
        }

        internal static void Check()
        {
            Clips();
            mono_add_internal_call("UnityEngine.AudioSource::GetPitch_Injected", Speed);
            mono_add_internal_call("UnityEngine.AudioSettings::GetDSPBufferSize", DspBuffer);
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
                // The transport checks require exact PCM without the convolver's leveler.
                Mixer.PlayEveryEnabled = false;
                Mixer.Install();
                VirtualFixture.Build(s, 10000000);
                VirtualAttachmentsBridge.Index(s, 1, new(), HitSound.Hat);
                if (Environment.GetEnvironmentVariable("RendererFixture") is string path) CheckRendererAudio(path, c);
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
                var bank = Field<HitsoundClipBank>(typeof(Mixer), "bank");
                VirtualAudioBridge.Reset();
                Require(!Pending(), "reset retained pending schedule");
                Require(bank != null && ReferenceEquals(Field<HitsoundClipBank>(typeof(Mixer), "bank"), bank), "a restart reads every clip again");
                Mixer.DisposeAll();
                Require(Field<HitsoundClipBank>(typeof(Mixer), "bank") == null, "clips kept after a flush");
                Console.WriteLine("#37 editor resume after schedule / retirement: 16 stereo impulses, 0 sample error, 0 ghosts PASS");
            }
            finally
            {
                VirtualAudioBridge.Reset();
                Mixer.PremixerEnabled = true;
                pitch = 1;
                controller.SetValue(null, previous);
                Mixer.Reset(true);
                Mixer.PlayEveryEnabled = true;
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
