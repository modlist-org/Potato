#if PLAYER
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ADOFAI;
using HarmonyLib;
using Potato;
using UnityEngine;
using Clock45 = System.Diagnostics.Stopwatch;

public static partial class PlayerCheck
{
    static partial void DecoProbe45(scnEditor editor, ref IEnumerator probe) => probe = DecoGpu45(editor);

    const float Far45 = 3000;
    static readonly List<string> errors45 = new();
    static Texture2D[] textures45;
    static Sprite[] sprites45;
    static Camera[] cameras45;
    static RenderTexture[] targets45;
    static object program45;

    static void Error45(string message, string stack, LogType type)
    {
        if (type is LogType.Error or LogType.Assert) errors45.Add(message);
    }

    static void Assets45()
    {
        textures45 = new Texture2D[6];
        sprites45 = new Sprite[6];
        for (int i = 0; i < 6; i++)
        {
            int w = 13 + i * 7, h = 9 + i * 5;
            var t = textures45[i] = new Texture2D(w, h, TextureFormat.RGBA32, false);
            // 0-2 are tiled legacy images. 3-5 are v15+ images, which the batch clamps.
            t.wrapMode = i < 3 ? TextureWrapMode.Repeat : TextureWrapMode.Clamp;
            var random = new System.Random(i);
            t.SetPixels32(Enumerable.Range(0, w * h).Select(_ => new Color32((byte)random.Next(256), (byte)random.Next(256),
                (byte)random.Next(256), (byte)random.Next(256))).ToArray());
            t.Apply();
            sprites45[i] = Sprite.Create(t, new Rect(0, 0, w, h), new Vector2(.5f, .5f), 100, 0, SpriteMeshType.FullRect);
        }
        cameras45 = new Camera[2];
        targets45 = new RenderTexture[2];
        for (int i = 0; i < 2; i++)
        {
            var camera = cameras45[i] = new GameObject("deco probe").AddComponent<Camera>();
            camera.enabled = false;
            camera.orthographic = true;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(.2f, .35f, .1f, .4f);
            camera.cullingMask = 1 << 7 | 1 << 9;
            camera.targetTexture = targets45[i] = new RenderTexture(512 + i * 100, 384, 24, RenderTextureFormat.ARGB32);
        }
    }

    static float Next45(System.Random r, float low, float high) => low + (float)r.NextDouble() * (high - low);

    static void Randomize45(ref DecoState s, System.Random r)
    {
        s.Position = new Vector2(Far45 + Next45(r, -7, 7), Far45 + Next45(r, -5, 5));
        s.Rotation = Next45(r, -360, 360);
        s.Scale = new Vector2(Next45(r, -9, 9), Next45(r, -9, 9));
        s.Color = new Color(Next45(r, 0, 1), Next45(r, 0, 1), Next45(r, 0, 1), Next45(r, .01f, 1));
        s.Opacity = r.Next(4) switch { 0 => 0, 1 => 1, _ => Next45(r, 0, 1) };
    }

    // The level selects one shader family for all rows (disableV15Features).
    static DecoStore Store45(int count, int seed, bool legacy)
    {
        var random = new System.Random(seed);
        var store = new DecoStore(count);
        for (int i = 0; i < count; i++)
        {
            ref var s = ref store.At(i);
            int image = (legacy ? 0 : 3) + i / 9 % 3;
            var source = new LevelEvent(0, LevelEventType.AddDecoration);
            source["decorationImage"] = image + ".png";
            s = new DecoState
            {
                Source = source, Sprite = sprites45[image], Legacy = legacy, Visible = true, Smooth = i / 40 % 2 == 0,
                Multiplier = Vector2.one * 1.25f, TextureScale = new Vector2(1.5f, .75f), CanSwap = i % 11 == 0,
                Pivot = new Vector2(.3f, -.2f), Crop = new Vector2(.05f, .1f),
                Tile = i / 60 % 2 == 0 ? Vector2.one : new Vector2(2.5f, -1.5f)
            };
            Randomize45(ref s, random);
            store.SetDepth(i, new[] { -4, 6, 9 }[i / 7 % 3]);
        }
        return store;
    }

    // Replays one seeded edit script and returns every rendered frame.
    static List<Color32[]> Frames45(int count, bool legacy, bool records, List<int> submeshes, bool stock = false)
    {
        AccessTools.Field(typeof(DecoBatch), "programChecked").SetValue(null, true);
        AccessTools.Field(typeof(DecoBatch), "modernProgram").SetValue(null, records ? program45 : null);
        var store = Store45(count, count, legacy);
        var random = new System.Random(count + 1);
        var frames = new List<Color32[]>();
        var readback = targets45.Select(t => new Texture2D(t.width, t.height, TextureFormat.RGBA32, false)).ToArray();
        for (int c = 0; c < 2; c++)
        {
            cameras45[c].transform.SetPositionAndRotation(new Vector3(Far45 + c, Far45, -100), Quaternion.Euler(0, 0, c * 17));
            cameras45[c].orthographicSize = 4 + c;
        }
        DecoBatch.Bind(store);
        try
        {
            for (int step = 0; step < 24; step++)
            {
                for (int n = step == 0 ? 0 : step % 6 == 0 ? count : 1 + step; n > 0; n--)
                {
                    int id = random.Next(count);
                    ref var s = ref store.At(id);
                    var next = s;
                    Randomize45(ref next, random);
                    switch (random.Next(7))
                    {
                        case 0: s.Position = next.Position; s.Rotation = next.Rotation; store.Mark(id, DecoDirty.Pose); break;
                        case 1: s.Scale.x = -s.Scale.x; store.Mark(id, DecoDirty.Pose); break;
                        case 2: s.Scale.y = -s.Scale.y; store.Mark(id, DecoDirty.Pose); break;
                        case 3: s.Opacity = next.Opacity; store.Mark(id, DecoDirty.Color); break;
                        case 4: s.Color = next.Color; store.Mark(id, DecoDirty.Color); break;
                        case 5: s.Visible = !s.Visible; store.Mark(id, DecoDirty.Visibility); break;
                        case 6:
                            if (!s.CanSwap && random.Next(4) != 0) break;
                            s.Sprite = sprites45[(s.Legacy ? 0 : 3) + random.Next(3)];
                            store.Mark(id, DecoDirty.Image | DecoDirty.Pose | DecoDirty.Visibility);
                            break;
                    }
                }
                if (step % 5 == 4)
                    foreach (var camera in cameras45)
                    {
                        camera.transform.position += new Vector3(Next45(random, -2, 2), Next45(random, -2, 2));
                        camera.orthographicSize = Next45(random, 2, 7);
                    }
                for (int c = 0; c < 2; c++)
                {
                    DecoBatch.Draw(cameras45[c], step, 0);
                    if (stock) Stock45(store, cameras45[c]);
                    else cameras45[c].Render();
                    RenderTexture.active = targets45[c];
                    readback[c].ReadPixels(new Rect(0, 0, targets45[c].width, targets45[c].height), 0, 0, false);
                    RenderTexture.active = null;
                    frames.Add(readback[c].GetPixels32());
                    var view = AccessTools.Field(typeof(DecoBatch), "current").GetValue(null);
                    var chunks = Field<IList>(view, "chunks");
                    foreach (var chunk in chunks)
                        Check(chunk.GetType().Name == (records ? "Slots" : "Chunk"), "decoration transport");
                    if (records) Mirror45(view, chunks);
                    submeshes.Add(chunks.Cast<object>().Where(x => Field<MeshRenderer>(x, "Renderer").enabled)
                        .Sum(x => Field<MeshRenderer>(x, "Renderer").sharedMaterials.Length));
                }
            }
        }
        finally
        {
            DecoBatch.Clear();
            foreach (var t in readback) UnityEngine.Object.Destroy(t);
        }
        return frames;
    }

    // One stock renderer per visible row, in the batch's painter order.
    static void Stock45(DecoStore store, Camera camera)
    {
        AccessTools.Method(AccessTools.Inner(typeof(DecoBatch), "View"), "Enable")
            .Invoke(AccessTools.Field(typeof(DecoBatch), "current").GetValue(null), new object[] { false });
        var made = new List<UnityEngine.Object>();
        var pose = DecoBatch.Pose.Read();
        var order = Enumerable.Range(0, store.Count).Where(i => (DecoBatch.effective[i >> 5] & 1u << (i & 31)) != 0)
            .OrderBy(i => store.At(i).Depth < 0 ? 1 : 0).ThenBy(i => store.At(i).Order)
            .ThenByDescending(store.TopKey).ToArray();
        for (int rank = 0; rank < order.Length; rank++)
        {
            ref var s = ref store.At(order[rank]);
            var image = DecoBatch.rows[order[rank]].Image;
            var q = DecoBatch.Corners(s, image, pose);
            var go = new GameObject("stock");
            var mesh = new Mesh();
            var material = new Material(s.Legacy ? scrDecorationManager.tileShader : scrDecorationManager.visualDecoShader);
            made.Add(go);
            made.Add(mesh);
            made.Add(material);
            bool mirrored = !s.Legacy && Vector3.Cross(q.B - q.A, q.C - q.A).z > 0;
            var tint = s.Color;
            tint.a *= s.Opacity;
            mesh.vertices = new[] { q.A, q.B, q.C, q.D };
            mesh.colors = Enumerable.Repeat(tint, 4).ToArray();
            mesh.uv = s.Legacy ? new[] { image.A, image.B, image.C, image.D } : new[] { Vector2.zero, Vector2.up, Vector2.one, Vector2.right };
            mesh.triangles = image.Alternate && s.Legacy ? new[] { 0, 1, 3, 1, 2, 3 } : mirrored ? new[] { 0, 2, 1, 0, 3, 2 } : new[] { 0, 1, 2, 0, 2, 3 };
            material.SetTexture("_MainTex", image.Texture);
            if (s.Legacy)
            {
                material.SetPointSamplingVariant(!s.Smooth);
                material.SetFloat("RepeatX", s.Tile.x);
                material.SetFloat("RepeatY", s.Tile.y);
            }
            else
            {
                material.SetColor("_Color", s.Color);
                material.SetFloat("_Opacity", s.Opacity);
                material.SetVector("_Tile", s.Tile);
            }
            go.layer = s.Layer;
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var renderer = go.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = material;
            renderer.sortingLayerID = s.SortingLayer;
            renderer.sortingOrder = rank;
        }
        camera.Render();
        foreach (var item in made) UnityEngine.Object.DestroyImmediate(item);
        AccessTools.Method(AccessTools.Inner(typeof(DecoBatch), "View"), "Enable")
            .Invoke(AccessTools.Field(typeof(DecoBatch), "current").GetValue(null), new object[] { true });
    }

    static int Different45(List<Color32[]> a, List<Color32[]> b)
    {
        int bad = 0;
        for (int i = 0; i < a.Count; i++)
        {
            int n = 0, worst = 0;
            for (int p = 0; p < a[i].Length; p++)
            {
                Color32 x = a[i][p], y = b[i][p];
                if (x.Equals(y)) continue;
                n++;
                worst = Math.Max(worst, Math.Max(Math.Max(Math.Abs(x.r - y.r), Math.Abs(x.g - y.g)), Math.Max(Math.Abs(x.b - y.b), Math.Abs(x.a - y.a))));
            }
            if (n != 0) Log($"  frame {i}: {n} differ, max {worst}");
            bad += n;
        }
        return bad;
    }

    // The GPU copy must equal the managed mirror after every ranged update.
    static void Mirror45(object view, IList chunks)
    {
        var buffer = Field<GraphicsBuffer>(view, "buffer");
        int slots = Field<int>(view, "slots");
        foreach (var chunk in chunks)
        {
            var page = Field<DecoBatch.DecoPage>(chunk, "page");
            int first = Field<int>(chunk, "first"), n = page.Records.Length;
            var records = new DecoInstance[n];
            buffer.GetData(records, 0, first, n);
            for (int i = 0; i < n; i++)
                Check(records[i].A.Equals(page.Records[i].A) && records[i].B.Equals(page.Records[i].B) &&
                    records[i].C.Equals(page.Records[i].C) && records[i].D.Equals(page.Records[i].D), "record mirror " + i);
            if (page.Opacity == null) continue;
            var opacity = new float[n];
            buffer.GetData(opacity, 0, slots * 16 + first, n);
            Check(opacity.SequenceEqual(page.Opacity), "opacity mirror");
        }
    }

    static int Bits45(float value) => BitConverter.SingleToInt32Bits(value);
    static bool Same45(Vector3 a, Vector3 b) => Bits45(a.x) == Bits45(b.x) && Bits45(a.y) == Bits45(b.y) && Bits45(a.z) == Bits45(b.z);

    static void Geometry45()
    {
        var rig = ADOBase.controller.camy;
        var position = rig.transform.position;
        var rotation = rig.transform.rotation;
        float size = rig.camobj.orthographicSize;
        var store = new DecoStore(4096);
        var random = new System.Random(45);
        for (int i = 0; i < store.Count; i++)
        {
            ref var s = ref store.At(i);
            bool old = i % 2 == 0;
            s = new DecoState
            {
                Sprite = sprites45[(old ? 0 : 3) + i % 3], Legacy = old, Visible = true, Tile = Vector2.one,
                Multiplier = Vector2.one * Next45(random, .2f, 3), TextureScale = new Vector2(Next45(random, .3f, 2), Next45(random, .3f, 2)),
                Pivot = new Vector2(Next45(random, -3, 3), Next45(random, -3, 3)), Crop = new Vector2(Next45(random, -1, 1), 0),
                Parallax = new Vector2(Next45(random, -1, 1), Next45(random, -1, 1)), Offset = new Vector2(Next45(random, -5, 5), 1),
                StartRotation = Next45(random, -180, 180), LockRotation = random.Next(3) == 0, LockScale = random.Next(3) == 0,
                Placement = random.Next(4) switch { 0 => DecPlacementType.Camera, 1 => DecPlacementType.CameraAspect, _ => DecPlacementType.Global }
            };
            Randomize45(ref s, random);
            s.Position = new Vector2(Next45(random, -60, 60), Next45(random, -60, 60));
            if (s.Placement != DecPlacementType.Global) s.Position /= 3;
            s.Opacity = 1;
            store.SetDepth(i, -1);
        }
        DecoBatch.Bind(store);
        try
        {
            var planes = new Plane[6];
            int culled = 0, visible = 0;
            for (int step = 0; step < 40; step++)
            {
                rig.transform.position = new Vector3(Next45(random, -50, 50), Next45(random, -50, 50), position.z);
                if (step % 4 == 0) rig.transform.rotation = Quaternion.Euler(0, 0, Next45(random, -180, 180));
                if (step % 5 == 0) rig.camobj.orthographicSize = Next45(random, .5f, 20);
                var pose = DecoBatch.Pose.Read();
                pose.ReadViewport();
                GeometryUtility.CalculateFrustumPlanes(rig.camobj, planes);
                for (int i = 0; i < store.Count; i++)
                {
                    ref var s = ref store.At(i);
                    ref var line = ref DecoBatch.linear[i];
                    var image = DecoBatch.rows[i].Image;
                    if (!line.Current(pose)) line.Compile(s, image, pose);
                    var a = DecoBatch.Corners(s, image, pose);
                    var b = line.Corners(s, image, pose);
                    Check(Same45(a.A, b.A) && Same45(a.B, b.B) && Same45(a.C, b.C) && Same45(a.D, b.D), "cached corners " + i);
                    int cohort = DecoBatch.Cohort(s);
                    if (cohort is not (DecoBatch.LockedRows or DecoBatch.ScreenRows)) continue;
                    DecoBatch.Node node = default;
                    DecoBatch.Envelope(ref node, s, image, cohort, pose);
                    bool outside = DecoBatch.Outside(node, cohort, pose, planes), draws = DecoBatch.Intersects(a, planes);
                    Check(!outside || !draws, "false cull " + i);
                    if (outside) culled++;
                    if (draws) visible++;
                }
            }
            Check(culled > 1000 && visible > 1000, $"culling coverage {culled}/{visible}");
            var last = DecoBatch.Pose.Read();
            double full = 0, cached = 0;
            float direct = 0, reused = 0;
            var ids = Enumerable.Range(0, store.Count).Where(i => DecoBatch.Cohort(store.At(i)) == DecoBatch.ParallaxRows).ToArray();
            for (int round = 0; round < 20; round++)
            {
                last.Eye.x += .1f;
                long t = Clock45.GetTimestamp();
                foreach (int i in ids) direct += DecoBatch.Corners(store.At(i), DecoBatch.rows[i].Image, last).A.x;
                long u = Clock45.GetTimestamp();
                foreach (int i in ids) reused += DecoBatch.linear[i].Corners(store.At(i), DecoBatch.rows[i].Image, last).A.x;
                long v = Clock45.GetTimestamp();
                if (round < 5) continue;
                full += u - t;
                cached += v - u;
            }
            Check(direct == reused, "corner checksum");
            Log($"cached corners bitwise over 40 cameras, {culled} locked rows culled / {visible} drawn / 0 false; " +
                $"{full / Clock45.Frequency * 1e9 / 15 / ids.Length:F0} -> {cached / Clock45.Frequency * 1e9 / 15 / ids.Length:F0} ns " +
                $"({full / cached:F2}x) PASS");
        }
        finally
        {
            DecoBatch.Clear();
            rig.transform.SetPositionAndRotation(position, rotation);
            rig.camobj.orthographicSize = size;
        }
    }

    // One depth of small, on-screen quads. Rows hide with their opacity.
    static void Cost45(int count, bool records, bool sparse)
    {
        AccessTools.Field(typeof(DecoBatch), "modernProgram").SetValue(null, records ? program45 : null);
        var store = new DecoStore(count);
        for (int i = 0; i < count; i++)
        {
            store.At(i) = new DecoState { Sprite = sprites45[0], Legacy = true, Visible = true, Smooth = true,
                Position = new Vector2(Far45 + i % 173 * .04f - 3, Far45 + i / 173 * .02f - 2), Scale = Vector2.one * .1f,
                Multiplier = Vector2.one, TextureScale = Vector2.one, Tile = Vector2.one, Color = Color.white,
                Opacity = sparse && i % 64 != 0 ? 0 : 1 };
            store.SetDepth(i, -1);
        }
        var camera = cameras45[0];
        camera.transform.SetPositionAndRotation(new Vector3(Far45, Far45, -100), Quaternion.identity);
        camera.orthographicSize = 5;
        DecoBatch.Bind(store);
        try
        {
            DecoBatch.Draw(camera, 0, 0);
            void Toggle(int id, float opacity) { store.At(id).Opacity = opacity; store.Mark(id, DecoDirty.Color); }
            double hide = 0, peak = 0;
            for (int i = 0; i < 24; i++) { Toggle(0, i & 1); DecoBatch.Draw(camera, 0, 0); }
            DecoGpuStats.Bytes = 0;
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++)
            {
                long t = Clock45.GetTimestamp();
                Toggle(0, i & 1);
                DecoBatch.Draw(camera, 0, 0);
                double us = (Clock45.GetTimestamp() - t) * 1e6 / Clock45.Frequency;
                hide += us / 100;
                peak = Math.Max(peak, us);
            }
            bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
            long uploaded = DecoGpuStats.Bytes / 100;
            void Finish()
            {
                RenderTexture.active = targets45[0];
                textures45[0].ReadPixels(new Rect(0, 0, 1, 1), 0, 0, false);
                RenderTexture.active = null;
            }
            for (int i = 0; i < 50; i++) camera.Render();
            Finish();
            long start = Clock45.GetTimestamp();
            for (int i = 0; i < 300; i++) camera.Render();
            Finish();
            double render = (Clock45.GetTimestamp() - start) * 1e6 / Clock45.Frequency / 300;
            Log($"{(records ? "records" : "streams")} rows={count} sparse={sparse}: toggle first {hide:F1} us (max {peak:F1}), " +
                $"{uploaded} B uploaded, {bytes} B managed; render+finish {render:F1} us");
            // Overlapping edits are merged, so each frame sends the 64-byte record to one buffer once.
            Check(bytes == 0 && (!records || uploaded == 64), "warmed toggle");
        }
        finally { DecoBatch.Clear(); }
    }

    static byte[] Pixels45(RenderTexture target)
    {
        var active = RenderTexture.active;
        var copy = new Texture2D(target.width, target.height, TextureFormat.RGBA32, false);
        RenderTexture.active = target;
        copy.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0, false);
        RenderTexture.active = active;
        var result = copy.GetRawTextureData();
        UnityEngine.Object.DestroyImmediate(copy);
        return result;
    }

    static RenderTexture Noise45(int width, int height, int seed)
    {
        var random = new System.Random(seed);
        var data = new byte[width * height * 4];
        random.NextBytes(data);
        var texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
        texture.LoadRawTextureData(data);
        texture.Apply();
        var target = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32);
        Graphics.Blit(texture, target);
        UnityEngine.Object.DestroyImmediate(texture);
        return target;
    }

    // Gated and direct uniform writes must give the same image, including after a
    // material swap and after a scrub that follows a foreign write.
    static IEnumerator Filters45()
    {
        var installed = AccessTools.PropertySetter(typeof(FilterRenderOptModule), "Installed");
        Check(FilterRenderOptModule.Installed, "uniform gate");
        var host = new GameObject("filter probe");
        var effects = new MonoBehaviour[] { host.AddComponent<CameraFilterPack_Glow_Glow>(), host.AddComponent<CameraFilterPack_Glow_Glow_Color>(),
            host.AddComponent<CameraFilterPack_Blur_Tilt_Shift>(), host.AddComponent<CameraFilterPack_Blur_Tilt_Shift_Hole>(),
            host.AddComponent<CameraFilterPack_Blur_Tilt_Shift_V>() };
        yield return null;
        int images = 0;
        try
        {
            foreach (var effect in effects)
                foreach (var (width, height) in new[] { (64, 64), (63, 37), (130, 96) })
                {
                    var shader = (Shader)AccessTools.Field(effect.GetType(), "SCShader").GetValue(effect);
                    Check(shader, "filter shader");
                    var source = Noise45(width, height, width);
                    var outputs = new[] { new RenderTexture(width, height, 0), new RenderTexture(width, height, 0) };
                    var materials = new[] { new Material(shader), new Material(shader) };
                    var random = new System.Random(width);
                    var v = new float[4];
                    float[] time = { 0, 0 };
                    for (int step = 0; step < 16; step++)
                    {
                        if (step % 4 == 0) for (int i = 0; i < 4; i++) v[i] = Next45(random, 0, i == 0 ? 6 : 1);
                        if (step == 6)
                        {
                            UnityEngine.Object.DestroyImmediate(materials[1]);
                            materials[1] = new Material(shader);
                        }
                        if (step == 10)
                        {
                            materials[1].SetFloat(ShaderPropertyIds.Value1, 9);
                            FilterRenderOptModule.Invalidate();
                        }
                        for (int i = 0; i < 2; i++)
                        {
                            installed.Invoke(null, new object[] { i == 1 });
                            FilterReflectionAndBlitFixModule.Blit(effect, source, outputs[i], materials[i], ref time[i], step % 8 < 4 ? 1 : 4,
                                v[0], v[1], v[2], v[3], effect is CameraFilterPack_Glow_Glow or CameraFilterPack_Glow_Glow_Color);
                        }
                        Check(Pixels45(outputs[0]).SequenceEqual(Pixels45(outputs[1])), $"filter {effect.GetType().Name} {width} step {step}");
                        images++;
                    }
                    foreach (var material in materials) UnityEngine.Object.DestroyImmediate(material);
                    foreach (var output in outputs) UnityEngine.Object.DestroyImmediate(output);
                    UnityEngine.Object.DestroyImmediate(source);
                }
        }
        finally
        {
            installed.Invoke(null, new object[] { true });
            UnityEngine.Object.Destroy(host);
        }
        Log($"gated filter uniforms: {images} images, 0 differ PASS");
    }

    // A joined pair must match the separate filters, both when the last output is a third image and when Unity passes
    // the first source again. Every draw shares one frame, so this also covers a new plan after each of the two.
    // The self-test may reject programs on this GPU. Without the shared one there is nothing to check. Without Sharpen's,
    // its pair must stay separate and still match.
    static IEnumerator FusedPairs45()
    {
        if (!FilterFusion.Ready)
        {
            Log("fused filter pairs SKIPPED: no usable program on " + SystemInfo.graphicsDeviceType);
            yield break;
        }
        // Program 2 joins Sharpen with the next filters.
        bool sharpens = ((Material[])AccessTools.Field(typeof(FilterFusion), "programs").GetValue(null))[2];
        int joined = 0, separate = 0;
        var ready = AccessTools.PropertySetter(typeof(FilterFusion), "Ready");
        var deferred = AccessTools.Field(typeof(FilterFusion), "deferred");
        var camera = scrCamera.instance.camobj;
        var host = camera.gameObject;
        var target = camera.targetTexture;
        var rect = camera.rect;
        var others = host.GetComponents<MonoBehaviour>().Where(e => e && e.enabled &&
            AccessTools.Method(e.GetType(), "OnRenderImage") != null).ToArray();
        var effects = new MonoBehaviour[] { host.AddComponent<CameraFilterPackLegacy_Film_Grain>(),
            host.AddComponent<CameraFilterPackLegacy_Sharpen_Sharpen>(), host.AddComponent<CameraFilterPackLegacy_Color_Contrast>(),
            host.AddComponent<CameraFilterPackLegacy_Film_Grain>() };
        RenderTexture noise = null, a = null, b = null, c = null;
        try
        {
            // Start finds the shaders.
            yield return null;
            ((CameraFilterPackLegacy_Film_Grain)effects[0]).Value = 11.9f;
            ((CameraFilterPackLegacy_Film_Grain)effects[3]).Value = -31.3f;
            var sharpen = (CameraFilterPackLegacy_Sharpen_Sharpen)effects[1];
            (sharpen.Value, sharpen.Value2) = (4, 1);
            ((CameraFilterPackLegacy_Color_Contrast)effects[2]).Contrast = 1.43f;
            foreach (var effect in others) effect.enabled = false;
            noise = Noise45(320, 180, 7);
            a = new RenderTexture(320, 180, 0, RenderTextureFormat.ARGB32);
            b = new RenderTexture(320, 180, 0, RenderTextureFormat.ARGB32);
            c = new RenderTexture(320, 180, 0, RenderTextureFormat.ARGB32);
            camera.rect = new Rect(0, 0, 1, 1);
            camera.targetTexture = a;

            (byte[] First, byte[] Last, float[] Times) Draw(MonoBehaviour[] pair, bool fused, bool joins, bool alias)
            {
                ready.Invoke(null, new object[] { fused });
                Graphics.Blit(noise, a);
                Graphics.Blit(Texture2D.whiteTexture, b);
                Graphics.Blit(Texture2D.whiteTexture, c);
                var last = alias ? a : c;
                foreach (var effect in pair) AccessTools.Field(effect.GetType(), "TimeX").SetValue(effect, 37.77f);
                void Pass(MonoBehaviour effect, RenderTexture source, RenderTexture output)
                {
                    // Unity binds the output before each effect.
                    RenderTexture.active = output;
                    FilterGpuPassModule.Render(effect.GetType()).Invoke(effect, new object[] { source, output });
                }
                Pass(pair[0], a, b);
                Check(!fused || ReferenceEquals(deferred.GetValue(null), joins ? a : null), $"{pair[0].GetType().Name} deferral, joins={joins}");
                Pass(pair[1], b, last);
                return (Pixels45(b), Pixels45(last), pair.Select(e => Field<float>(e, "TimeX")).ToArray());
            }

            foreach (var (first, second) in new[] { (0, 2), (1, 2), (2, 3) })
            {
                var pair = new[] { effects[first], effects[second] };
                foreach (var effect in effects) effect.enabled = pair.Contains(effect);
                bool joins = first != 1 || sharpens;
                if (joins) joined++;
                else separate++;
                var want = Draw(pair, false, false, false);
                foreach (bool alias in new[] { true, false, true })
                {
                    var got = Draw(pair, true, joins, alias);
                    string name = $"{pair[0].GetType().Name} + {pair[1].GetType().Name} alias={alias}";
                    Check(got.Last.SequenceEqual(want.Last), name + " pixels");
                    Check(got.Times.SequenceEqual(want.Times), name + " time");
                    // The first filter has its own pass unless the pair is drawn as one.
                    Check(alias || !joins ? got.First.SequenceEqual(want.First) : got.First.All(v => v == 255), name + " first pass");
                }
            }
        }
        finally
        {
            RenderTexture.active = null;
            ready.Invoke(null, new object[] { true });
            camera.targetTexture = target;
            camera.rect = rect;
            foreach (var effect in effects) UnityEngine.Object.DestroyImmediate(effect);
            foreach (var effect in others) if (effect) effect.enabled = true;
            foreach (var image in new[] { noise, a, b, c }) if (image) UnityEngine.Object.DestroyImmediate(image);
            FilterFusion.Forget();
        }
        Log($"fused filter pairs, separate and shared output: {joined} joined, {separate} without a program PASS");
    }

    static void Masks45()
    {
        var composite = AccessTools.Method(typeof(AlphaMaskObbZeroAllocModule), "Composite");
        var host = new GameObject("mask probe");
        host.SetActive(false);
        var target = host.AddComponent<scrVisualDecoration>();
        target.transform.position = new Vector3(1, 2);
        var random = new System.Random(9);
        var masks = Enumerable.Range(0, 9).Select(i =>
        {
            var mask = new GameObject("mask " + i).AddComponent<SpriteAlphaMask>();
            mask.sprite = sprites45[i % 6];
            mask.pivotTrans = mask.transform;
            mask.transform.position = new Vector3(1 + Next45(random, -.4f, .4f), 2 + Next45(random, -.4f, .4f));
            mask.transform.rotation = Quaternion.Euler(0, 0, Next45(random, 0, 360));
            mask.transform.localScale = new Vector3(Next45(random, 1, 3), Next45(random, 1, 3), 1);
            return mask;
        }).ToArray();
        var editor = scnEditor.instance;
        var pre = Noise45(97, 64, 3);
        var outputs = new[] { new RenderTexture(97, 64, 0), new RenderTexture(97, 64, 0) };
        try
        {
            foreach (bool outside in new[] { false, true })
                foreach (int count in new[] { 0, 1, 4, 5, 9 })
                {
                    target.alphaMaskCache = masks.Take(count).ToList();
                    // Inside the editor the prefix always runs the stock method.
                    target.ApplyAlphaMaskToRT(new Vector3(2, 1.5f), pre, outputs[0], outside);
                    scnEditor.instance = null;
                    try
                    {
                        Check(ADOBase.isScnGame, "mask scene");
                        Check(!(bool)composite.Invoke(null, new object[] { target, new Vector3(2, 1.5f), pre, outputs[1], outside }), "mask path");
                    }
                    finally { scnEditor.instance = editor; }
                    Check(Pixels45(outputs[0]).SequenceEqual(Pixels45(outputs[1])), $"masks {count} outside={outside}");
                }
            Check(Pixels45(outputs[0]).Distinct().Count() > 16, "mask image");
        }
        finally
        {
            foreach (var mask in masks) UnityEngine.Object.Destroy(mask.gameObject);
            foreach (var output in outputs) UnityEngine.Object.Destroy(output);
            UnityEngine.Object.Destroy(pre);
            UnityEngine.Object.Destroy(host);
        }
        Log("0/1/4/5/9 masks equal the stock composite PASS");
    }

    // The telemetry bar: absent when off, a few text writes per second, and no other allocation.
    static IEnumerator Overlay46()
    {
        const string name = "Potato telemetry";
        var settings = Potato.Main.Settings;
        var entry = (UnityModManagerNet.UnityModManager.ModEntry)AccessTools.Field(typeof(Potato.Main), "mod").GetValue(null);
        Check(entry.OnFixedGUI == null, "overlay still uses IMGUI");
        Check(settings.EnableTelemetry && !settings.EnableTelemetryOverlay && !GameObject.Find(name), "overlay created while off");
        settings.EnableTelemetryOverlay = true;
        yield return new WaitForSecondsRealtime(1);
        var root = GameObject.Find(name);
        Check(root && root.GetComponent<Canvas>().renderMode == RenderMode.ScreenSpaceOverlay &&
            !root.GetComponent<UnityEngine.UI.GraphicRaycaster>(), "overlay canvas");
        Check(root.GetComponentsInChildren<UnityEngine.UI.Graphic>().All(g => !g.raycastTarget), "overlay blocks clicks");
        var label = root.GetComponentInChildren<UnityEngine.UI.Text>();
        Check(label.font && label.text.Contains(" FPS   |   Frame (ms): avg ") && label.text.Contains("GC 0/1/2: ") &&
            label.preferredWidth < label.rectTransform.rect.width, $"overlay text {label.preferredWidth} {label.text}");
        int writes = 0, updates = 0;
        string last = label.text;
        for (float end = Time.realtimeSinceStartup + 3; Time.realtimeSinceStartup < end; updates++)
        {
            yield return null;
            if (ReferenceEquals(last, label.text)) continue;
            last = label.text;
            writes++;
        }
        Check(writes is > 2 and <= 13, "overlay writes " + writes);
        var update = (Action<UnityModManagerNet.UnityModManager.ModEntry, float>)AccessTools.Method(typeof(Potato.Main), "OnUpdate")
            .CreateDelegate(typeof(Action<UnityModManagerNet.UnityModManager.ModEntry, float>));
        int allocated = 0;
        long start = Clock45.GetTimestamp();
        for (int i = 0; i < 2000; i++)
        {
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            update(entry, 0);
            if (GC.GetAllocatedBytesForCurrentThread() != bytes) allocated++;
        }
        double us = (Clock45.GetTimestamp() - start) * 1e6 / Clock45.Frequency / 2000;
        Check(allocated <= 1 + us * 2000 / 250000, "overlay idle allocations " + allocated);
        yield return new WaitForEndOfFrame();
        var shot = ScreenCapture.CaptureScreenshotAsTexture();
        System.IO.File.WriteAllBytes(PlayerCheck.root + "/overlay.png", shot.EncodeToPNG());
        int bright = shot.GetPixels(12, shot.height - 40, 680, 28).Count(p => p.r > .8f && p.g > .8f && p.b > .8f);
        UnityEngine.Object.Destroy(shot);
        Check(bright > 300, "overlay pixels " + bright);
        settings.EnableTelemetryOverlay = false;
        yield return null;
        yield return null;
        Check(!GameObject.Find(name), "overlay left after toggle off");
        Log($"telemetry overlay: {writes} text writes in {updates} frames / 3 s, {allocated} of 2000 updates allocated, {us:F2} us each: " +
            $"{last} PASS");
    }

    // Large rows with opaque parts must hide the rows below them without changing one pixel.
    static void Occlusion70(bool legacy)
    {
        AccessTools.Field(typeof(DecoBatch), "modernProgram").SetValue(null, program45);
        Check((bool)AccessTools.Field(typeof(DecoBatch), "occlusion").GetValue(null), "occlusion self-test");
        var random = new System.Random(70);
        var textures = new Texture2D[4];
        var sprites = new Sprite[4];
        for (int i = 0; i < 4; i++)
        {
            int w = 190 + i * 57, h = 130 + i * 31;
            var t = textures[i] = new Texture2D(w, h, TextureFormat.RGBA32, false) { filterMode = i == 2 ? FilterMode.Point : FilterMode.Bilinear };
            // 0: noise. 1: an opaque centre. 2: two opaque bars. 3: opaque except one corner.
            t.SetPixels32(Enumerable.Range(0, w * h).Select(p =>
            {
                int x = p % w, y = p / w;
                bool solid = i == 1 ? x > w / 5 && x < w * 4 / 5 && y > h / 4 && y < h * 3 / 4 :
                    i == 2 ? y < h / 3 || y > h * 2 / 3 : i == 3 && (x > w / 4 || y > h / 4);
                return new Color32((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256), solid ? (byte)255 : (byte)random.Next(255));
            }).ToArray());
            t.Apply();
            sprites[i] = Sprite.Create(t, new Rect(0, 0, w, h), new Vector2(.5f, .5f), 100, 0, SpriteMeshType.FullRect);
        }
        const int count = 160;
        var store = new DecoStore(count);
        for (int i = 0; i < count; i++)
        {
            var source = new LevelEvent(0, LevelEventType.AddDecoration);
            source["decorationImage"] = i % 4 + ".png";
            store.At(i) = new DecoState
            {
                Source = source, Sprite = sprites[i % 4], Legacy = legacy, Visible = true, Smooth = i / 4 % 3 != 0, Color = Color.white, Opacity = 1,
                Multiplier = Vector2.one, TextureScale = Vector2.one, Tile = i % 13 == 0 ? new Vector2(2, 1) : Vector2.one, CanSwap = i % 5 == 0
            };
            store.SetDepth(i, i / 3 % 20 - 8);
            Edit(i);
        }
        void Edit(int id)
        {
            ref var s = ref store.At(id);
            s.Position = new Vector2(Far45 + Next45(random, -6, 6), Far45 + Next45(random, -4, 4));
            s.Rotation = random.Next(3) == 0 ? 0 : Next45(random, -180, 180);
            s.Scale = new Vector2(Next45(random, 1, 9) * (random.Next(4) == 0 ? -1 : 1), Next45(random, 1, 9));
            s.Color = random.Next(5) switch { 0 => new Color(.3f, .8f, 1, .999f), 1 => new Color(1, 1, 1, .4f), _ => new Color(Next45(random, 0, 1), 1, .5f, 1) };
            s.Opacity = random.Next(6) == 0 ? .7f : 1;
        }
        var camera = cameras45[1];
        var target = targets45[1];
        var occlusion = AccessTools.Field(typeof(DecoBatch), "ranks");
        var image = new Texture2D(target.width, target.height, TextureFormat.RGBA32, false);
        Color32[] Read()
        {
            RenderTexture.active = target;
            image.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0, false);
            RenderTexture.active = null;
            return image.GetPixels32();
        }
        int hiding = 0, differ = 0, plain = 0;
        DecoBatch.Bind(store);
        try
        {
            Check(occlusion.GetValue(null) != null, "page order");
            for (int step = 0; step < 400; step++)
            {
                for (int n = 1 + step % 4; step != 0 && n > 0; n--)
                {
                    int id = random.Next(count);
                    if (step % 7 == 0) store.At(id).Sprite = sprites[random.Next(4)];
                    Edit(id);
                    store.Mark(id, DecoDirty.All & ~DecoDirty.Order);
                }
                camera.transform.SetPositionAndRotation(new Vector3(Far45 + Next45(random, -1, 1), Far45, -100), Quaternion.Euler(0, 0, step * 3));
                camera.orthographicSize = step % 10 == 3 ? 40 : Next45(random, 1, 7);
                DecoBatch.Draw(camera, step, 0);
                UnityEngine.Rendering.AsyncGPUReadback.WaitAllRequests();
                bool on = Field<bool>(AccessTools.Field(typeof(DecoBatch), "current").GetValue(null), "occluding");
                if (!on) { plain++; if (step % 8 != 0) continue; }
                else hiding++;
                camera.Render();
                var ours = Read();
                Stock45(store, camera);
                var stock = Read();
                for (int p = 0; p < ours.Length; p++) if (!ours[p].Equals(stock[p])) differ++;
            }
        }
        finally
        {
            DecoBatch.Clear();
            UnityEngine.Object.Destroy(image);
            foreach (var x in sprites) UnityEngine.Object.Destroy(x);
            foreach (var x in textures) UnityEngine.Object.Destroy(x);
        }
        Log($"occlusion legacy={legacy}: {hiding} frames with occluders, {plain} without; differ from stock renderers {differ}");
        Check(hiding > 100 && differ == 0, "occluded pixels");
    }

    static IEnumerator DecoGpu45(scnEditor editor)
    {
        Application.logMessageReceived += Error45;
        Log($"{SystemInfo.graphicsDeviceVersion}; vertex storage buffers {SystemInfo.maxComputeBufferInputsVertex}");
        Check(SystemInfo.maxComputeBufferInputsVertex > 0, "vertex storage buffers");
        Check((bool)AccessTools.Method(typeof(DecoBatch), "ProgramReady").Invoke(null, null), "decoration programs");
        program45 = AccessTools.Field(typeof(DecoBatch), "modernProgram").GetValue(null);
        Assets45();
        yield return null;
        try
        {
            var overlay = Overlay46();
            while (overlay.MoveNext()) yield return overlay.Current;
            Masks45();
            var filters = Filters45();
            while (filters.MoveNext()) yield return filters.Current;
            var pairs = FusedPairs45();
            while (pairs.MoveNext()) yield return pairs.Current;
            // Different sizes recreate and resize every page, buffer and material.
            foreach (bool legacy in new[] { true, false })
                foreach (int count in new[] { 3, 420, 37, 1500 })
                {
                    var fixedRuns = new List<int>();
                    var denseRuns = new List<int>();
                    var streams = Frames45(count, legacy, false, denseRuns);
                    yield return null;
                    var records = Frames45(count, legacy, true, fixedRuns);
                    yield return null;
                    var stock = Frames45(count, legacy, true, new List<int>(), true);
                    yield return null;
                    int painted = stock.Sum(f => f.Count(p => !p.Equals(f[0])));
                    int a = Different45(streams, records), b = Different45(stock, records);
                    Log($"pixels legacy={legacy} rows={count}: {stock.Count} frames, {painted} painted; " +
                        $"differ from v4.4 {a}, from stock renderers {b}; submeshes {denseRuns.Sum()} -> {fixedRuns.Sum()}");
                    Check(painted > 10000, "painted pixels");
                    Check(a == 0 && b == 0, "decoration pixels");
                    Check(errors45.Count == 0, "render errors: " + string.Join(" | ", errors45));
                }
            foreach (bool legacy in new[] { true, false })
            {
                Occlusion70(legacy);
                yield return null;
            }
            Check(!Resources.FindObjectsOfTypeAll<MeshRenderer>().Any(r => r.name is "Decoration batch" or "Decoration occluders"), "live pages after unload");
            AccessTools.Field(typeof(DecoBatch), "modernProgram").SetValue(null, program45);
            Geometry45();
            yield return null;
            foreach (int count in new[] { 10000, 28800 })
                foreach (bool sparse in new[] { false, true })
                    foreach (bool records in new[] { false, true })
                    {
                        Cost45(count, records, sparse);
                        yield return null;
                    }
            Check(errors45.Count == 0, "render errors: " + string.Join(" | ", errors45));
            Log("4.5 decoration records, ranged updates, mirror, opacity, two cameras, resize and geometry PASS");
        }
        finally
        {
            Application.logMessageReceived -= Error45;
            AccessTools.Field(typeof(DecoBatch), "modernProgram").SetValue(null, program45);
            foreach (var camera in cameras45) UnityEngine.Object.Destroy(camera.gameObject);
            foreach (var target in targets45) UnityEngine.Object.Destroy(target);
            foreach (var sprite in sprites45) UnityEngine.Object.Destroy(sprite);
            foreach (var texture in textures45) UnityEngine.Object.Destroy(texture);
        }
    }
}
#endif
