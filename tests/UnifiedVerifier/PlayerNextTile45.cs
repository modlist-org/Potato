#if PLAYER
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using Potato;
using TMPro;
using UnityEngine;
using Clock = System.Diagnostics.Stopwatch;

public static partial class PlayerCheck
{
    static partial void NextProbe45(scnEditor editor, ref IEnumerator probe) => probe = NextTile45(editor);

    static int nativeHits45;
    static List<string> floorLog45;
    static void CountHit45() => nativeHits45++;

    // Plays the same clocks with and without the planner. One yield-free call keeps Unity's own updates out.
    static IEnumerator NextTile45(scnEditor editor)
    {
        EditorSession.Current?.Dispose();
        Potato.Main.Settings.VirtualTileMode = VirtualTileMode.Off;
        const int count = 14000;
        var rng = new System.Random(45);
        var angles = new string[count];
        float heading = 0;
        for (int i = 0; i < count; i++)
        {
            bool spin = i > 60 && i % 41 == 40 && i < 2400;
            if (!spin) heading = (heading + rng.Next(-5, 6) * 15 + 360) % 360;
            angles[i] = spin ? "999" : heading.ToString();
        }
        var events = new List<string>();
        void Add(int floor, string type, string body = "") => events.Add($"{{\"floor\":{floor},\"eventType\":\"{type}\"{body}}}");
        for (int i = 30; i < 2400; i += 23) Add(i, "Twirl");
        for (int i = 50; i < 2400; i += 111) Add(i, "SetSpeed", ",\"speedType\":\"Multiplier\",\"bpmMultiplier\":" + (i % 2 == 0 ? "1.5" : "0.6666667"));
        Add(600, "MultiPlanet", ",\"planets\":\"ThreePlanets\"");
        Add(1100, "MultiPlanet", ",\"planets\":\"TwoPlanets\"");
        Add(1300, "Pause", ",\"duration\":2,\"countdownTicks\":0,\"angleCorrectionDir\":-1");
        Add(1500, "Hold", ",\"duration\":1,\"distanceMultiplier\":100,\"landingAnimation\":false");
        Add(1700, "SetHitsound", ",\"gameSound\":\"Hitsound\",\"hitsound\":\"Kick\",\"hitsoundVolume\":100");
        Add(1800, "AutoPlayTiles", ",\"enabled\":true,\"showStatusText\":false");
        Add(1850, "AutoPlayTiles", ",\"enabled\":false,\"showStatusText\":false");
        Add(1900, "Hide", ",\"hideJudgment\":true,\"hideTileIcon\":false");
        Add(1960, "Hide", ",\"hideJudgment\":false,\"hideTileIcon\":false");
        string path = root + "/chart/next45.adofai";
        File.WriteAllText(path, small.Replace("[0,90,0,90]", "[" + string.Join(",", angles) + "]")
            .Replace("{\"floor\":1,\"eventType\":\"Twirl\"}", string.Join(",", events)).Replace("\"bpm\":120", "\"bpm\":6000"));
        yield return Open(editor, path);
        Check(EditorSession.Current == null && editor.floors.Count == count + 1, "physical chart " + editor.floors.Count);

        var module = typeof(PhysicalBurst);
        var plan = AccessTools.Field(module, "plan");
        var observed = AccessTools.Field(module, "observed");
        var h = new Harmony("tests.nexttile45");
        var digests = new List<string>[2];
        var floorLogs = new List<string>[2];
        var sizes = Enumerable.Range(1, 32).Concat(new[] { 64, 100, 500, 900, 1000, 10000 }).ToArray();
        for (int run = 0; run < 2; run++)
        {
            editor.Play();
            yield return null;
            yield return null;
            var ctrl = ADOBase.controller;
            var p = ctrl.playerOne;
            var sys = p.planetarySystem;
            var c = ADOBase.conductor;
            var floors = ADOBase.lm.listFloors;
            var counters = AccessTools.FieldRefAccess<scnEditor, int>("ottoBlinkCounter");
            Check(plan.GetValue(null) != null, "no physical plan");
            Check(!(bool)AccessTools.Field(module, "replaced").GetValue(null) && !(bool)observed.GetValue(null), "unexpected hit hook");
            if (run == 0) plan.SetValue(null, null);
            h.Patch(AccessTools.Method(typeof(scrPlayer), "Hit"), postfix: new HarmonyMethod(typeof(PlayerCheck), nameof(CountHit45)));
            var old = (ctrl.currentState, RDC.auto);
            var digest = digests[run] = new List<string>();
            var times = new List<string>();
            floorLog45 = floorLogs[run] = new List<string>();
            try
            {
                if (run == 0) LabelColors45();
                ctrl.currentState = States.PlayerControl;
                RDC.auto = true;
                p.alive = p.responsive = true;
                ctrl.errorMeter?.Reset();
                counters(editor) = 0;
                var chosen = sys.chosenPlanet = sys.planetList[0];
                // Planets keep their last position from the previous attempt.
                foreach (var planet in sys.planetList) planet.storedPosition = planet.transform.position = Vector3.zero;
                // LateUpdate dims the glow of tiles that have been on screen, which differs between attempts.
                foreach (var f in floors) f.topGlow.color = Color.white;
                chosen.currfloor = floors[1];
                ctrl.currentSeqID = 1;
                sys.speed = floors[1].speed;
                sys.isCW = !floors[1].isCCW;
                p.midspinInfiniteMargin = false;
                chosen.transform.position = floors[1].transform.position;
                chosen.SetSnappedLastAngle(floors[1].entryangle);
                chosen.SetTargetExitAngle(floors[1].entryangle + floors[1].angleLength * (sys.isCW ? 1 : -1));
                p.lastHit = floors[1].entryTime;
                ctrl.camy.torot = 0;
                p.marginTracker.hitMargins.Capacity = count * 2;
                foreach (int size in sizes)
                {
                    int from = ctrl.currentSeqID, target = Math.Min(from + size, count - 2);
                    // A clock past the pause and hold still lands on the next free tile.
                    c.songposition_minusi = Math.Max(c.songposition_minusi, (floors[target].entryTime + floors[target + 1].entryTime) / 2);
                    if (from == 1) c.songposition_minusi = (floors[target].entryTime + floors[target + 1].entryTime) / 2;
                    sys.chosenPlanet.Update_RefreshAngles();
                    nativeHits45 = 0;
                    var sw = Clock.StartNew();
                    p.Simulated_PlayerControl_Update();
                    sw.Stop();
                    int landed = ctrl.currentSeqID - from;
                    times.Add($"{landed}:{sw.Elapsed.TotalMilliseconds * 1000:F0}us/{nativeHits45}");
                    digest.Add(Digest45(p, ctrl, sys, editor, floors, from, counters(editor)));
                    // The pause locks input and starts a cosmetic tween. Neither advances inside this frame.
                    p.responsive = true;
                }
                Check(ctrl.currentSeqID > 12000, "coverage " + ctrl.currentSeqID);
            }
            finally
            {
                (ctrl.currentState, RDC.auto) = old;
                h.UnpatchAll(h.Id);
            }
            Log($"nexttile45 {(run == 0 ? "native" : "planner")} tiles:time/hits " + string.Join(" ", times));
            yield return null;
            editor.SwitchToEditMode();
            yield return new WaitForSecondsRealtime(.5f);
        }
        var changed = Enumerable.Range(0, Math.Min(floorLogs[0].Count, floorLogs[1].Count)).Where(i => floorLogs[0][i] != floorLogs[1][i]).ToArray();
        if (changed.Length > 0) Log($"nexttile45 {changed.Length} floors differ: " +
            string.Join(" | ", changed.Take(12).Select(i => floorLogs[0][i] + " / " + floorLogs[1][i])));
        for (int i = 0; i < sizes.Length; i++)
            Check(digests[0][i] == digests[1][i], $"burst {sizes[i]}\n{digests[0][i]}\n{digests[1][i]}");
        Log($"nexttile45 {sizes.Length} physical bursts match native state PASS");
    }

    static void LabelColors45()
    {
        var set = (Action<TMP_Text, Color>)AccessTools.Method(typeof(DOTweenBatchAndHudHandlesModule), "LabelColor")
            .CreateDelegate(typeof(Action<TMP_Text, Color>));
        var label = UnityEngine.Object.Instantiate(Field<Dictionary<HitMargin, scrHitTextMesh[]>>(
            ADOBase.playerManager.hitTextManager, "cachedHitTexts")[HitMargin.XPerfect][0].gameObject).GetComponent<scrHitTextMesh>();
        try
        {
            label.enabled = false;
            label.gameObject.SetActive(true);
            label.xPerfectBorder.gameObject.SetActive(true);
            foreach (TMP_Text text in new TMP_Text[] { label.GetComponent<TextMeshPro>(), label.xPerfectBorder })
            {
                text.text = "Perfect!";
                text.ForceMeshUpdate();
                int uploads = 0;
                for (int i = 0; i <= 5000; i++)
                {
                    var color = new Color(.9f, .5f, .2f, 1 - i / 5000f);
                    var old = text.textInfo.meshInfo[0].colors32[0];
                    set(text, color);
                    Color32 packed = color;
                    if (!old.Equals(packed)) uploads++;
                    Check(text.color == color && text.textInfo.meshInfo[0].colors32[0].Equals(packed) && !text.havePropertiesChanged,
                        $"label color {i}");
                    if (i % 500 == 0) Check(text.mesh.colors32[0].Equals(packed), "label mesh color " + i);
                }
                Check(uploads <= 257, "label uploads " + uploads);
                Log($"nexttile45 {text.name}: 5001 colors, {uploads} packed changes PASS");
            }
        }
        finally { UnityEngine.Object.Destroy(label.gameObject); }
    }

    static string Digest45(scrPlayer p, scrController ctrl, PlanetarySystem sys, scnEditor editor, List<scrFloor> floors, int from, int blinks)
    {
        string V(Vector3 v) => $"{v.x:R},{v.y:R},{v.z:R}";
        var m = p.marginTracker;
        ulong hash = 14695981039346656037;
        void Mix(int value) { hash = (hash ^ (uint)value) * 1099511628211; }
        for (int i = from; i <= ctrl.currentSeqID; i++)
        {
            var f = floors[i];
            Mix(f.hasLit ? 1 : 0);
            Mix(f.tapsSoFar);
            Mix((int)f.grade);
            Mix(f.topGlow.gameObject.activeSelf ? 1 : 0);
            Mix(f.topGlow.color.GetHashCode());
            floorLog45.Add($"{i} lit={f.hasLit} taps={f.tapsSoFar} grade={f.grade} glow={f.topGlow.gameObject.activeSelf}/{f.topGlow.color}");
        }
        foreach (var margin in m.hitMargins) Mix((int)margin);
        var labels = Field<Dictionary<HitMargin, scrHitTextMesh[]>>(ADOBase.playerManager.hitTextManager, "cachedHitTexts")
            .SelectMany(pair => pair.Value.Where(l => !l.dead).Select(l => $"{pair.Key}@{V(l.transform.localPosition)}"));
        var chosen = sys.chosenPlanet;
        return $"{ctrl.currentSeqID} {chosen.currfloor.seqID} last={p.lastHit:R}/{p.actualLastHit:R} snap={chosen.snappedLastAngle:R} " +
            $"target={chosen.targetExitAngle:R} angle={chosen.angle:R} cw={sys.isCW} speed={sys.speed:R} mid={p.midspinInfiniteMargin} " +
            $"ease={ctrl.rotationEase} pulse={ctrl.lastCamPulseFloor} count={m.hitMargins.Count}/{m.playerHitMarginCount}/{m.xScore} " +
            $"acc={m.percentAcc:R}/{m.percentXAcc:R} last={m.lastAddedHitMargin} keys={p.keyTimes.Count} blinks={blinks} sprite={editor.autoImage.sprite?.name} " +
            $"camera={V(ctrl.camy.topos)}/{ctrl.camy.torot:R} floors={hash:x16} planets=" +
            string.Join(";", sys.planetList.Select(x => $"{sys.planetList.IndexOf(x)}:{x.currfloor?.seqID}:{V(x.transform.position)}:{V(x.storedPosition)}")) +
            " labels=" + string.Join(";", labels) + " ticks=" + (ctrl.errorMeter ? Field<int>(ctrl.errorMeter, "tickIndex") : -1);
    }
}
#endif
