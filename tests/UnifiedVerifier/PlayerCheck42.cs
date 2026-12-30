#if PLAYER
using System;
using System.Collections;
using System.IO;
using System.Linq;
using ADOFAI;
using HarmonyLib;
using Potato;
using UnityEngine;
using Runtime = Potato.VirtualTileRuntime;

public static partial class PlayerCheck
{
    static IEnumerator Vfx42(scnEditor editor)
    {
        var path = root + "/chart/effects.adofai";
        File.WriteAllBytes(root + "/chart/probe.png", Texture2D.whiteTexture.EncodeToPNG());
        File.WriteAllText(path, small.Replace("[0,90,0,90]", "[" + string.Join(",", Enumerable.Repeat("0", 5317)) + "]")
            .Replace("{\"floor\":1,\"eventType\":\"Twirl\"}", """
                {"floor":2,"eventType":"MoveTrack","startTile":[0,"Start"],"endTile":[0,"End"],"positionOffset":[2,4],"duration":4},
                {"floor":2,"eventType":"RecolorTrack","startTile":[0,"Start"],"endTile":[0,"End"],"trackColor":"00ff00","duration":4},
                {"floor":2,"eventType":"MoveDecorations","tag":"probe","opacity":0,"duration":4,"ease":"InQuad"},
                {"floor":2,"eventType":"SetFilter","filter":"Grayscale","enabled":true,"intensity":100,"duration":4,"ease":"Linear"},
                {"floor":2,"eventType":"SetFilterAdvanced","filter":"CameraFilterPack_Blur_Radial","plane":"Background",
                 "enabled":true,"disableOthers":true,"filterProperties":{"filter_Intensity":80},"duration":4,"ease":"Linear"}
                """).Replace("\"decorations\":[]", """
                "decorations":[{"floor":1,"eventType":"AddDecoration","decorationImage":"probe.png","tag":"probe","depth":32768,"maskingType":"Mask"},
                 {"floor":2,"eventType":"AddDecoration","decorationImage":"probe.png","tag":"probe","depth":-32767,"maskingType":"VisibleInsideMask","blendMode":"LinearDodge"}]
                """));
        yield return Open(editor, path);
        var session = EditorSession.Current;
        Check(session?.Document.Count == 5318, "VFX open");
        session.View.Select(1, false, false);
        editor.Play();
        while (session.Stage == EditorStage.StartingPlay) yield return null;
        Check(Runtime.Ready, "VFX play");
        var host = Runtime.Events;
        var moves = Field<VirtualDecorationScheduler>(host, "decorations");
        var filters = Field<VirtualFilterScheduler>(host, "filters");
        var targets = Field<scrDecoration[]>(moves, "targets").Cast<scrVisualDecoration>().ToArray();
        Check(targets.Length == 2, "tag lookup");
        var mask = targets.Single(d => Field<MaskingType>(d, "maskingType") == MaskingType.Mask);
        var blend = targets.Single(d => Field<MaskingType>(d, "maskingType") == MaskingType.VisibleInsideMask);
        Check(mask.spriteRenderer.sortingOrder == -32768 && mask.spriteRenderer.sortingLayerName == "Bg" &&
            blend.spriteRenderer.sortingOrder == 32767 && blend.spriteRenderer.sortingLayerName == "Default" &&
            Field<DecorationBlendMode>(blend, "blendMode") == DecorationBlendMode.LinearDodge, "mask depth and blend");
        var radial = scrCamera.instance.BGcam.GetComponent<CameraFilterPack_Blur_Radial>();
        float start = (float)Runtime.Store.Commands.Single(c => c.Type == LevelEventType.MoveDecorations).StartTime;
        float mid = start + 1 + scrConductor.calibration_i;
        host.Seek(mid);
        float intensity = radial.Intensity;
        Check(Field<int>(moves, "count") == 2 && Field<int>(filters, "count") > 1, "active pools");
        var renderer = (VirtualFloorRenderer)AccessTools.Field(typeof(Runtime), "renderer").GetValue(null);
        var camera = new GameObject("dense overview").AddComponent<Camera>();
        try
        {
            camera.enabled = false;
            camera.orthographic = true;
            camera.orthographicSize = 6000;
            camera.transform.position = new Vector3(3000, 0, -100);
            renderer.Draw(camera, mid, Time.frameCount, 0);
            Check(renderer.LastBodiesDrawn == 5318 && !renderer.LodEngaged && renderer.LastOverdrawCulled == 0,
                $"dense overview: {renderer.LastBodiesDrawn} bodies");
        }
        finally
        {
            AccessTools.Method(typeof(VirtualFloorRenderer), "EndCamera").Invoke(renderer, new object[] { camera });
            UnityEngine.Object.Destroy(camera.gameObject);
        }
        double clock = Runtime.Store.TweenClock;
        for (int i = 0; i < 10; i++) { moves.Tick(clock); filters.Tick(clock); }
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) { moves.Tick(clock + i * .00001); filters.Tick(clock + i * .00001); }
        Check(GC.GetAllocatedBytesForCurrentThread() == bytes, "warmed VFX tick allocation");
        host.Seek(start + 3);
        Check(Field<int>(moves, "count") == 0 && Field<int>(filters, "count") == 0 &&
            blend.opacity == 0 && radial.Intensity != intensity, "completed pools");
        host.Seek(mid);
        Check(Math.Abs(blend.opacity - .75f) < .001f && Math.Abs(radial.Intensity - intensity) < .001f &&
            Math.Abs(scrVfxPlus.instance.filterCurrIntensity[Filter.Grayscale] - .5f) < .001f, "VFX scrub reconstruction");
        Log("4.2 mask, depth, blend, move, both filters, rewind and 0 B warmed ticks PASS");
        if (Probe43 == "fixtures")
        {
            var used = Field<IList>(filters, "background");
            var initialized = Field<IList>(filters, "initialized");
            Check(used.Count == 1 && initialized.Count == 1, "used filter plane");
            // An unused group must never be dereferenced by disableOthers or a non-disposing reset.
            var groups = Field<IDictionary>(filters, "groups");
            var sentinel = (FilterPlane.Background, "unused");
            groups.Add(sentinel, null);
            try
            {
                filters.Start(1, mid, 1);
                Check(used.Count == 1 && initialized.Count == 1, "disableOthers duplicate");
                filters.Reset();
            }
            finally { groups.Remove(sentinel); }
            Check(!radial.enabled && used.Count == 0 && initialized.Count == 0, "filter reset");
            Batch43();
        }
        editor.SwitchToEditMode();
        while (session.Stage == EditorStage.Returning) yield return null;
    }
}
#endif
