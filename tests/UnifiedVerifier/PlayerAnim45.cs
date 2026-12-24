#if PLAYER
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using Potato;
using UnityEngine;
using UnityModManagerNet;

public static partial class PlayerCheck
{
    static bool pressed45;
    static void Press45(ref bool __result) => __result = pressed45 && ADOBase.controller.currentState != States.PlayerControl;

    // The first press comes only after a real wait at "press to start". Run with PotatoVT=On and Off to compare with stock.
    static void Anim45(UnityModManager.ModEntry mod)
    {
        mod.OnUpdate = null;
        new Harmony("tests.anim45").Patch(AccessTools.Method(typeof(scrPlayerManager), "AnyValidInputWasTriggered"),
            postfix: new HarmonyMethod(typeof(PlayerCheck), nameof(Press45)));
        string path = root + "/chart/anim45.adofai";
        string Track(int floor, string appear, string disappear) => $"{{\"floor\":{floor},\"eventType\":\"AnimateTrack\"," +
            $"\"trackAnimation\":\"{appear}\",\"beatsAhead\":3,\"trackDisappearAnimation\":\"{disappear}\",\"beatsBehind\":1}}";
        // Stock loading needs the song metadata.
        File.WriteAllText(path, small.Replace("\"bpm\":120", "\"artist\":\"Fixture\",\"song\":\"Test\",\"author\":\"Test\",\"bpm\":120," +
            "\"offset\":0,\"pitch\":100,\"volume\":100,\"countdownTicks\":4").Replace("[0,90,0,90]", "[" + string.Join(",", Enumerable.Repeat("0", 40)) + "]")
            .Replace("{\"floor\":1,\"eventType\":\"Twirl\"}", Track(0, "Fade", "Fade") + "," + Track(14, "Grow", "Shrink")));
        ADOBase.controller.LoadCustomLevel(path);
        mod.OnUpdate = (_, _) =>
        {
            if (!ADOBase.isScnGame || !ADOBase.customLevel || ADOBase.customLevel.isLoading || !ADOBase.lm || ADOBase.lm.listFloors == null) return;
            mod.OnUpdate = null;
            ADOBase.customLevel.StartCoroutine(Wait45());
        };
    }

    // Opacity and X scale of what is drawn: the record that the shader reads, or the stock floor.
    static bool Shown45(int id, out float opacity, out float scale)
    {
        opacity = scale = 0;
        if (Potato.Main.Settings.VirtualTileMode == VirtualTileMode.Off)
        {
            var floor = ADOBase.lm.listFloors[id];
            opacity = floor.opacity;
            scale = floor.transform.localScale.x;
            return true;
        }
        var renderer = (VirtualFloorRenderer)AccessTools.Field(typeof(VirtualTileRuntime), "renderer").GetValue(null);
        var data = Field<FloorInstances>(renderer, "instances");
        var page = data?.Pages.FirstOrDefault(p => p.First >= 0 && p.Ready && id >= p.First && id < p.End);
        if (page == null) return false;
        ref var record = ref data.At(page, id - page.First);
        if (((int)record.Paint.z & FloorInstance.Visible) == 0) return true;
        opacity = record.Offset.w;
        scale = record.Row0.x;
        return true;
    }

    static IEnumerator Wait45()
    {
        bool on = Potato.Main.Settings.VirtualTileMode == VirtualTileMode.On;
        var end = new WaitForEndOfFrame();
        var c = ADOBase.controller;
        RDC.auto = true;
        for (int i = 0; i < 5; i++) yield return end;
        Check(VirtualTileRuntime.Ready == on, "virtual tile mode");
        var wait = System.Diagnostics.Stopwatch.StartNew();
        double raw = 0;
        int held = 0;
        while (wait.Elapsed.TotalSeconds < 4)
        {
            yield return end;
            Check(c.currentState != States.PlayerControl && !ADOBase.conductor.hasSongStarted, "started without a press");
            raw = Math.Max(raw, ADOBase.conductor.songposition_minusi);
            if (!Shown45(10, out float hidden, out _)) continue;
            Check(hidden < .001f, "future tile visible while waiting " + hidden);
            held++;
        }
        Check(held > 100, "no frames while waiting");
        Log($"anim45 {(on ? "virtual" : "stock")} waited {wait.Elapsed.TotalSeconds:F2} s, {held} frames, raw song time up to {raw:F1} s");
        pressed45 = true;
        // Each tile has one appear and one disappear animation: opacity for Fade, scale for Grow and Shrink.
        int[] ids = { 6, 8, 10, 12, 16, 18, 20, 22 };
        var curves = ids.Select(_ => new List<(double Song, float Value)>()).ToArray();
        while (ADOBase.conductor.songposition_minusi < 14.5 || !ADOBase.conductor.hasSongStarted)
        {
            yield return end;
            if (!ADOBase.conductor.hasSongStarted) continue;
            for (int i = 0; i < ids.Length; i++)
                if (Shown45(ids[i], out float opacity, out float scale))
                    curves[i].Add((ADOBase.conductor.songposition_minusi, ids[i] < 14 ? opacity : scale));
        }
        float top = curves[4].Max(p => p.Value);
        for (int i = 0; i < ids.Length; i++)
        {
            var curve = ids[i] < 14 ? curves[i] : curves[i].Select(p => (p.Song, Value: p.Value / top)).ToList();
            int peak = curve.FindIndex(p => p.Value > .999f), last = curve.FindLastIndex(p => p.Value > .999f);
            Check(peak > 0 && last > peak && last < curve.Count - 1, $"tile {ids[i]} never shown");
            var report = "";
            foreach (var (part, name) in new[] { (curve.Take(peak + 1).ToList(), "appear"), (curve.Skip(last).ToList(), "disappear") })
            {
                var moving = part.Where(p => p.Value is > .001f and < .999f).ToList();
                float step = part.Zip(part.Skip(1), (a, b) => Math.Abs(b.Value - a.Value)).DefaultIfEmpty(1).Max();
                Check(moving.Count > 20 && step < .2f, $"tile {ids[i]} {name} popped: {moving.Count} frames, step {step}");
                double Cross(float v) => part.Zip(part.Skip(1), (a, b) => (a, b)).First(p => (p.a.Value - v) * (p.b.Value - v) <= 0).b.Song;
                report += $" {name} {moving.Count} frames, {moving[0].Song:F3}-{moving[moving.Count - 1].Song:F3} s, half at {Cross(.5f):F3}, largest step {step:F3};";
            }
            Log($"anim45 tile {ids[i]}{report}");
        }
        Log("PASS");
        Application.Quit();
    }
}
#endif
