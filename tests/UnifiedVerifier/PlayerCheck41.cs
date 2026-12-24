#if PLAYER
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Potato;
using UnityEngine;
using Object = UnityEngine.Object;
using Runtime = Potato.VirtualTileRuntime;
using Clock = System.Diagnostics.Stopwatch;

public static partial class PlayerCheck
{
    static int builds;
    static void CountBuild() => builds++;

    static void MovingCamera(VirtualFloorRenderer r)
    {
        var buffers = Field<VirtualDrawBuffers>(r, "buffers");
        Check(buffers.CanPack(), "GLCore gamma packed shader");
        var shader = AccessTools.Field(typeof(VirtualDrawBuffers), "packed");
        var packed = shader.GetValue(buffers);
        var end = (Action<Camera>)AccessTools.Method(typeof(VirtualFloorRenderer), "EndCamera").CreateDelegate(typeof(Action<Camera>), r);
        var h = new Harmony("tests.pages");
        var camera = new GameObject("page probe").AddComponent<Camera>();
        camera.enabled = false;
        camera.orthographic = true;
        camera.orthographicSize = 66;
        camera.clearFlags = CameraClearFlags.SolidColor;
        camera.backgroundColor = Color.black;
        camera.targetTexture = RenderTexture.GetTemporary(960, 540, 24);
        var pixels = new Texture2D(960, 540, TextureFormat.RGB24, false);
        var style = scrVfx.instance.tileFlashStyle;
        var history = (byte[])AccessTools.Field(typeof(Runtime), "history").GetValue(null);
        var saved = history.Skip(400).Take(300).ToArray();
        int pass = 0;
        void Position(int id)
        {
            Runtime.Store.Read(id, out var floor);
            camera.transform.position = floor.StartPos + Vector3.back * 10;
        }
        byte[] Capture()
        {
            Position(512);
            var previous = RenderTexture.active;
            r.Draw(camera, 0, Time.frameCount, pass++);
            camera.Render();
            RenderTexture.active = camera.targetTexture;
            pixels.ReadPixels(new Rect(0, 0, 960, 540), 0, 0);
            RenderTexture.active = previous;
            return pixels.GetRawTextureData();
        }
        try
        {
            h.Patch(AccessTools.Method(typeof(VirtualFloorRenderer), "BuildPage"),
                prefix: new HarmonyMethod(typeof(PlayerCheck), nameof(CountBuild)));
            scrVfx.instance.tileFlashStyle = TileFlashStyle.OnlyTopWhite;
            int baseline = 0;
            byte[] reference = null;
            foreach (bool batched in new[] { false, true })
            {
                shader.SetValue(buffers, batched ? packed : null);
                saved.CopyTo(history, 400);
                r.ResetAttempt();
                for (int i = 699; i >= 400; i--)
                {
                    Position(i);
                    r.Draw(camera, 0, Time.frameCount, pass++);
                    end(camera);
                }
                int uploads = buffers.Uploads, indices = buffers.IndexUploads, draws = 0;
                builds = 0;
                var sw = new Clock();
                for (int i = 400; i <= 699; i++)
                {
                    Position(i);
                    Runtime.Land(i - 1, i, HitMargin.XPerfect);
                    sw.Start();
                    r.Draw(camera, 0, Time.frameCount, pass++);
                    end(camera);
                    sw.Stop();
                    Check(r.LastDraws > 0 && r.LastBodiesDrawn > 0 && !r.LodEngaged, "empty or capped camera");
                    draws += r.LastDraws;
                }
                int writes = buffers.Uploads - uploads;
                Log($"moving 300 passes packed={batched}: {draws} draws, {writes} uploads, {builds} builds, {sw.Elapsed.TotalMilliseconds / 300:F4} ms/pass");
                if (!batched)
                {
                    baseline = draws;
                    reference = Capture();
                    Check(reference.Any(b => b != 0), "blank seam");
                    continue;
                }
                Check(draws * 100 <= baseline && writes == 0 && builds == 0 && indices == buffers.IndexUploads, "warm page regression");
                Check(reference.SequenceEqual(Capture()), "512 light seam");
                for (int i = 10; i < 30; i++)
                {
                    Position(i * 256);
                    r.Draw(camera, 0, Time.frameCount, pass++);
                    end(camera);
                }
                Check(reference.SequenceEqual(Capture()) && builds > 16, "evicted page revisit");
                Log($"moving submissions {baseline / (double)draws:F1}× fewer, seam and eviction RGB exact PASS");
            }
        }
        finally
        {
            saved.CopyTo(history, 400);
            shader.SetValue(buffers, packed);
            scrVfx.instance.tileFlashStyle = style;
            h.UnpatchAll(h.Id);
            r.ResetAttempt();
            var rt = camera.targetTexture;
            camera.targetTexture = null;
            RenderTexture.ReleaseTemporary(rt);
            Object.Destroy(camera.gameObject);
            Object.Destroy(pixels);
        }
    }

    static void Judgments()
    {
        var type = typeof(DOTweenBatchAndHudHandlesModule);
        var format = AccessTools.Method(type, "FormatText");
        int cases = 0;
        foreach (HitMargin margin in Enum.GetValues(typeof(HitMargin)))
        foreach (HitMarginPerfectTextPreset perfect in Enum.GetValues(typeof(HitMarginPerfectTextPreset)))
        foreach (HitMarginTextPreset text in Enum.GetValues(typeof(HitMarginTextPreset)))
        foreach (HitMarginColorPreset color in Enum.GetValues(typeof(HitMarginColorPreset)))
        foreach (int ms in new[] { -45, 0, 45 })
        {
            string expected = margin.FormatWithTextMode(ms, 2, perfect, text, color);
            string actual = (string)format.Invoke(null, new object[] { margin, ms, 2, perfect, text, color, null, null, false });
            Check(expected == actual, $"formatter {margin} {perfect} {text} {color} {ms}");
            cases++;
        }
        var manager = ADOBase.playerManager.hitTextManager;
        var pool = Field<Dictionary<HitMargin, scrHitTextMesh[]>>(manager, "cachedHitTexts")[HitMargin.XPerfect];
        var planet = ADOBase.controller.chosenPlanet;
        manager.ShowHitText(HitMargin.XPerfect, planet, 0, 0);
        var label = (scrHitTextMesh)AccessTools.Field(type, "frameText").GetValue(null);
        Check(label && !label.dead && pool.Contains(label), "visible XPerfect label");
        label.text.ForceMeshUpdate();
        var mesh = label.text.mesh;
        int active = pool.Count(m => !m.dead);
        for (int i = 0; i < 32; i++) manager.ShowHitText(HitMargin.XPerfect, planet, 0, 0);
        Check(pool.Count(m => !m.dead) == active && !label.dead && label.text.mesh == mesh &&
            label.text.text == HitMargin.XPerfect.FormatWithTextMode(0, 2), "same-frame XPerfect pooling");
        Check(cases == 6048, "formatter case count " + cases);
        Log($"{cases} stock formatters and same-frame XPerfect TMP reuse PASS");
    }

    static IEnumerator Devices()
    {
        var original = AudioSettings.GetConfiguration();
        var type = typeof(PotatoHitsoundPremixer);
        var bank = AccessTools.Field(type, "bank");
        // Reset invalidates procedural clips. Recreate them in the new configuration.
        var probe = new GameObject("isolated DSP callback");
        probe.SetActive(false);
        var bus = probe.AddComponent<PotatoHitsoundPremixer>();
        var render = (Action<float[], int>)AccessTools.Method(type, "OnAudioFilterRead").CreateDelegate(typeof(Action<float[], int>), bus);
        var dsp = new HitsoundDsp();
        AccessTools.Field(type, "dsp").SetValue(bus, dsp);
        var gain = AccessTools.Field(type, "listenerGain");
        var prior = gain.GetValue(null);
        try
        {
            HitsoundClipBank previous = null;
            foreach (int rate in new[] { 44100, 96000, 48000, 48000 })
            {
                var config = original;
                config.sampleRate = rate;
                Check(AudioSettings.Reset(config), "audio reset " + rate);
                yield return null;
                Log($"device reset requested={rate} actual={AudioSettings.outputSampleRate}");
                var mono = AudioClip.Create("mono test", 64, 1, rate, false);
                var wide = AudioClip.Create("native fallback", 64, 6, rate, false);
                Check(mono.SetData(Enumerable.Repeat(.04f, 64).ToArray(), 0), "test clip");
                PotatoHitsoundPremixer.Warm(mono);
                var current = (HitsoundClipBank)bank.GetValue(null);
                Check(current != null && current != previous && current.Rate == rate, "stale bank " + rate);
                previous = current;
                var pcm = current.Read(mono);
                Check(pcm != null && Math.Abs(pcm.Samples[0] - .02828427f) < 1e-7f && current.Read(wide) == null,
                    "mono pan / native wide fallback");
                var plan = new HitsoundTimeline(rate);
                plan.Add(pcm, 0, 1, long.MaxValue - 1);
                plan.Finish();
                AccessTools.Field(type, "rate").SetValue(bus, rate);
                gain.SetValue(null, 1f);
                foreach (int channels in new[] { 1, 2, 6, 8 })
                {
                    dsp.Publish(plan);
                    var data = new float[channels * 64];
                    render(data, channels);
                    for (int i = 0; i < data.Length; i++)
                        Check(data[i] == (i % channels < 2 ? pcm.Samples[0] : 0), "DSP channel mapping");
                }
                Object.Destroy(mono);
                Object.Destroy(wide);
            }
            Log("44.1/96/48/48 kHz resets, 1/2/6/8 channels, fresh banks, mono gain and wide fallback PASS");
        }
        finally
        {
            gain.SetValue(null, prior);
            PotatoHitsoundPremixer.DisposeAll();
            Object.Destroy(probe);
            AudioSettings.Reset(original);
        }
    }
}
#endif
