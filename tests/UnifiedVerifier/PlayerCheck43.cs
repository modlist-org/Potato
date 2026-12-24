#if PLAYER
using System;
using System.Collections;
using System.IO;
using System.Linq;
using DG.Tweening;
using HarmonyLib;
using Potato;
using UnityEngine;
using UnityModManagerNet;

public static partial class PlayerCheck
{
    static readonly string Probe43 = Environment.GetEnvironmentVariable("POTATO_PROBE");
    static string Arche43 => Directory.GetFiles(root + "/arche", "*FULL.adofai").Single();
    static readonly System.Diagnostics.Stopwatch watch43 = new();
    static bool ready43;
    static int peak43;
    static void Start43(ref bool __result)
    {
        if (ready43 && ADOBase.controller.currentState != States.PlayerControl) __result = true;
    }
    static void Stats43(string label)
    {
        var store = DecoStore.Current;
        int virtualized = store == null ? 0 : Enumerable.Range(0, store.Count).Count(i => store.At(i).Native is null);
        var suppressed = (IDictionary)AccessTools.Field(typeof(DecorationRuntimeFastPathModule), "empty").GetValue(null);
        var rss = File.ReadLines("/proc/self/status").Single(s => s.StartsWith("VmHWM:"));
        Log($"{label} {watch43.Elapsed.TotalSeconds:F3} {rss} VT={VirtualTileRuntime.Ready} virtual={virtualized} native={ADOBase.customLevel.decManager.allDecorations.Count} suppressed={suppressed.Count} peak={peak43}");
    }
    static void Game43(UnityModManager.ModEntry mod, float delta)
    {
        peak43 = Math.Max(peak43, DOTween.TotalActiveTweens());
        if (!ADOBase.isScnGame || !ADOBase.customLevel || ADOBase.customLevel.isLoading || !ADOBase.controller ||
            !ADOBase.customLevel.decManager || ADOBase.customLevel.decManager.allDecorations.Count == 0) return;
        RDC.auto = true;
        if (!ready43) { ready43 = true; Stats43("ready"); Ready44(); }
        if (ADOBase.controller.currentState != States.PlayerControl) return;
        Stats43("play");
        mod.OnUpdate = null;
        ADOBase.controller.StartCoroutine(Measure43());
    }
    static IEnumerator Measure43()
    {
        var c = ADOBase.controller;
        var end = new WaitForEndOfFrame();
        if (Probe43 == "textures")
        {
            Check(compared == decoded && compared > 250, "texture coverage");
            Log($"stock parity {compared} requests / {comparedBytes} bytes PASS");
        }
        else if (Probe43 == "continuous") yield return Continuous44();
        else if (Probe43 == "pixels")
        {
            foreach (int id in new[] { 58, 1118, 2126, 3873 })
            {
                yield return null;
                c.Scrub(id, true);
                yield return end;
                yield return end;
                Log($"pixels {id} {ADOBase.conductor.songposition_minusi:F4} {c.currentSeqID}");
                var image = ScreenCapture.CaptureScreenshotAsTexture();
                File.WriteAllBytes(root + "/" + id + ".png", image.EncodeToPNG());
                UnityEngine.Object.Destroy(image);
            }
        }
        else
        {
            int[] targets = { 9, 95, 185, 286 };
            int[] jumps = { 1050, 2100, 3500 };
            foreach (int target in targets)
            {
                do
                {
                    yield return end;
                    peak43 = Math.Max(peak43, DOTween.TotalActiveTweens());
                    double t = ADOBase.conductor.songposition_minusi;
                    Log($"frame {target} {watch43.Elapsed.TotalMilliseconds:F3} {t:F4} {c.currentSeqID}");
                } while (ADOBase.conductor.songposition_minusi < target);
                Stats43("window" + target);
                if (target == 286) break;
                int id = jumps[Array.IndexOf(targets, target)];
                var sw = System.Diagnostics.Stopwatch.StartNew();
                c.Scrub(id, true);
                Log($"scrub {id} {sw.Elapsed.TotalMilliseconds:F3}");
                peak43 = Math.Max(peak43, DOTween.TotalActiveTweens());
            }
            yield return Pause44(null);
            yield return Pause44(null);
        }
        Stats43("final");
        if (Probe43 == "pixels" && DecoStore.Current is DecoStore store)
        {
            int id = Enumerable.Range(0, store.Count).First(i => store.At(i).Native is null);
            var native = store.Materialize(id);
            Check(native && ReferenceEquals(native, store.Materialize(id)), "native publication");
            Log("materialization PASS");
        }
        Log("PASS");
        Application.Quit();
    }
    static IEnumerator Editor43(scnEditor editor)
    {
        yield return new WaitForSecondsRealtime(1);
        if (Probe43 == "seedcamera")
        {
            yield return Open(editor, root + "/chart/level.adofai");
            Check(EditorSession.Current.Document.Count == 6770913, "Seedbean length");
            EditorSession.Current.View.Select(1, false, false);
            editor.Play();
            while (EditorSession.Current.Stage == EditorStage.StartingPlay) yield return null;
            yield return null;
            Check(VirtualTileRuntime.Ready, "Seedbean play");
            SeedCamera44((VirtualFloorRenderer)AccessTools.Field(typeof(VirtualTileRuntime), "renderer").GetValue(null));
            editor.SwitchToEditMode();
            while (EditorSession.Current.Stage != EditorStage.Editing) yield return null;
        }
        else if (Probe43 == "fixtures")
        {
            yield return Vfx42(editor);
            yield return BloomOwners43();
            var pool = AccessTools.Method(typeof(FilterRtPool), "For").Invoke(null, new object[] { editor });
            var desc = new RenderTextureDescriptor(64, 64, RenderTextureFormat.ARGB32, 0);
            RenderTexture Rent() => (RenderTexture)AccessTools.Method(typeof(FilterRtPool), "Get")
                .Invoke(pool, new object[] { 0, desc, FilterMode.Bilinear });
            var rt = Rent();
            Check(rt && rt.IsCreated() && ReferenceEquals(rt, Rent()), "RT reuse");
            desc.width = 128;
            var resized = Rent();
            Check(!rt.IsCreated() && resized.width == 128, "RT resize");
            FilterRenderOptModule.Shutdown();
            FilterRenderOptModule.Shutdown();
            Check(!resized.IsCreated(), "RT shutdown");
            yield return null;
            Check(!rt && !resized, "RT destruction");
            Log("RT reuse, resize and shutdown PASS");
            yield return HitFixture(editor, true);
        }
        else
        {
            watch43.Restart();
            yield return Open(editor, Arche43);
            var session = EditorSession.Current;
            Check((session != null) == (Potato.Main.Settings.VirtualTileMode == VirtualTileMode.On) &&
                editor.floors.Count == 4139 && editor.decorations.Count == 28835, "editor open");
            void Select()
            {
                if (session == null) editor.SelectFloor(editor.multiSelectPoint = editor.floors[1]);
                else session.View.Select(1, false, false);
            }
            float Angle() => session == null ? editor.levelData.angleData[0] : session.Document.AngleOf(1);
            Stats43("open");
            Select();
            yield return null;
            Check(editor.selectedFloors.Single().seqID == 1, "selection");
            Stats43("selected");
            for (int cycle = 0; cycle < 2; cycle++)
            {
                RDC.auto = true;
                watch43.Restart();
                editor.Play();
                Log($"Play call {watch43.Elapsed.TotalMilliseconds:F3}");
                while (ADOBase.controller.currentState != States.PlayerControl || session != null && session.Stage != EditorStage.Playing) yield return null;
                Stats43("play");
                while (ADOBase.controller.currentSeqID < 10) yield return null;
                Log("advanced " + ADOBase.controller.currentSeqID);
                yield return Pause44(editor);
                if (session != null) AssetGenerations44(session, cycle);
                watch43.Restart();
                editor.SwitchToEditMode();
                Log($"Return call {watch43.Elapsed.TotalMilliseconds:F3}");
                while (session != null && session.Stage != EditorStage.Editing) yield return null;
                Check(!editor.playMode, "play mode");
                Stats43("returned");
            }
            Select();
            float before = Angle();
            editor.RotateSelection();
            while (session != null && session.Stage != EditorStage.Editing) yield return null;
            Check(Angle() != before, "rotation");
            Stats43("rotated " + Angle());
            editor.Undo();
            while (session != null && session.Stage != EditorStage.Editing) yield return null;
            Check(Angle() == before, "undo");
            Stats43("undo " + before);
        }
        // All editor probes use disposable chart copies; dismiss the exit prompt.
        Log("PASS");
        AccessTools.Method(typeof(scnEditor), "ApplicationQuit").Invoke(editor, null);
    }

    static IEnumerator BloomOwners43()
    {
        var pools = (IDictionary)AccessTools.Field(typeof(FilterRtPool), "pools").GetValue(null);
        var shader = Resources.FindObjectsOfTypeAll<VideoBloom>().First(v => v.videoBloomShader).videoBloomShader;
        var source = RenderTexture.GetTemporary(64, 64, 0, RenderTextureFormat.ARGBHalf);
        var output = RenderTexture.GetTemporary(64, 64, 0, RenderTextureFormat.ARGBHalf);
        var survivor = new GameObject("persistent bloom");
        var temporary = new GameObject("recreated bloom");
        VideoBloom Add(GameObject go)
        {
            go.SetActive(false);
            var bloom = go.AddComponent<VideoBloom>();
            go.GetComponent<Camera>().enabled = false;
            bloom.videoBloomShader = shader;
            go.SetActive(true);
            return bloom;
        }
        RenderTexture[] Render(VideoBloom bloom)
        {
            var material = Field<Material>(bloom, "videoBloomMaterial");
            Check(material && FilterRtPool.TryBloom(bloom, source, output, null, 3, 0, material), "Bloom render");
            return Field<RenderTexture[]>(pools[bloom], "slots");
        }
        try
        {
            var keep = Add(survivor);
            var original = Render(keep).Take(2).ToArray();
            int baseline = pools.Count;
            for (int i = 0; i < 3; i++)
            {
                var owner = Add(temporary);
                var slots = Render(owner);
                var saved = slots.Take(2).ToArray();
                Check(saved.All(rt => rt && rt.IsCreated()) && Render(owner).Take(2).SequenceEqual(saved), "Bloom reuse");
                if (i == 0)
                {
                    owner.enabled = false;
                    yield return null;
                    yield return null;
                    Check(owner && pools.Count == baseline && slots.All(rt => rt is null) &&
                        saved.All(rt => !rt), "disabled Bloom retained");
                    owner.enabled = true;
                    slots = Render(owner);
                    saved = slots.Take(2).ToArray();
                    Check(saved.All(rt => rt && rt.IsCreated()), "Bloom re-enable");
                }
                UnityEngine.Object.Destroy(Field<Material>(owner, "videoBloomMaterial"));
                UnityEngine.Object.Destroy(owner);
                yield return null;
                Check(pools.Count == baseline && slots.All(rt => rt is null) &&
                    saved.All(rt => !rt || !rt.IsCreated()), "Bloom owner retained");
                yield return null;
                Check(saved.All(rt => !rt) && Render(keep).Take(2).SequenceEqual(original), "Bloom owner isolation");
            }
            UnityEngine.Object.Destroy(Field<Material>(keep, "videoBloomMaterial"));
            Log("Bloom disable/re-enable, destroy/recreate, release and surviving camera reuse PASS");
        }
        finally
        {
            UnityEngine.Object.Destroy(temporary);
            UnityEngine.Object.Destroy(survivor);
            RenderTexture.ReleaseTemporary(source);
            RenderTexture.ReleaseTemporary(output);
        }
    }

    static void Batch43()
    {
        var store = new DecoStore(3);
        Sprite Sprite43(Texture2D t) => Sprite.Create(t, new Rect(0, 0, t.width, t.height),
            new Vector2(.5f, .5f), 100, 0, SpriteMeshType.FullRect);
        var a = Sprite43(Texture2D.whiteTexture);
        var b = Sprite43(Texture2D.blackTexture);
        var camera = new GameObject("batch probe").AddComponent<Camera>();
        camera.enabled = false;
        camera.orthographic = true;
        camera.transform.position = new Vector3(0, 0, -100);
        try
        {
            for (int i = 0; i < 3; i++)
            {
                store.At(i) = new DecoState { Sprite = i == 1 ? b : a, Legacy = true, Visible = true,
                    Scale = new Vector2(-1, 1), Multiplier = Vector2.one, TextureScale = Vector2.one,
                    Tile = Vector2.one, Color = Color.white, Opacity = i == 1 ? 0 : .5f, Layer = 7 };
                store.SetDepth(i, -32767);
            }
            DecoBatch.Bind(store);
            var type = AccessTools.Inner(AccessTools.Inner(typeof(DecoBatch), "View"), "Chunk");
            var large = AccessTools.Constructor(type, new[] {typeof(int[]), typeof(int)})
                .Invoke(new object[] {new int[20000], 1});
            var wide = Field<Mesh>(large, "mesh");
            Check(wide.vertexCount == 80000 && wide.indexFormat == UnityEngine.Rendering.IndexFormat.UInt32,
                "20k quad index width");
            UnityEngine.Object.Destroy(wide);
            UnityEngine.Object.Destroy(Field<MeshRenderer>(large, "Renderer").gameObject);
            DecoBatch.Draw(camera, 1, 0);
            var view = AccessTools.Field(typeof(DecoBatch), "current").GetValue(null);
            var chunk = Field<IList>(view, "chunks")[0];
            var mesh = Field<Mesh>(chunk, "mesh");
            // Fixed slots submit the hidden record as a zero-area quad between both images.
            bool records = chunk.GetType().Name == "Slots";
            Check(mesh.subMeshCount == 1 && mesh.GetIndexCount(0) == (records ? 18 : 12), "hidden B");
            store.At(1).Opacity = .5f;
            store.Mark(1, DecoDirty.Color);
            DecoBatch.Draw(camera, 2, 0);
            var uv = new System.Collections.Generic.List<Vector4>();
            mesh.GetUVs(0, uv);
            Check(mesh.subMeshCount == (records ? 1 : 3) && uv[1].Equals(records ? new Vector4(0, 1, 1, 0) : new Vector4(1, 0)) &&
                Field<MeshRenderer>(chunk, "Renderer").sortingOrder == 32767, "A/B/A, mirrored UV or depth");
            // One draw binds both images. Each quad must still select its own.
            if (records) Check(mesh.GetIndexCount(0) == 18 && Field<DecoBatch.DecoPage>(chunk, "page").Index.Take(3).SequenceEqual(new float[] {0, 1, 0}),
                "merged A/B/A images");
            Log("legacy reveal, A/B/A, mirrored UV and depth PASS");
        }
        finally
        {
            DecoBatch.Clear();
            UnityEngine.Object.Destroy(camera.gameObject);
            UnityEngine.Object.Destroy(a);
            UnityEngine.Object.Destroy(b);
        }
    }
}
#endif
