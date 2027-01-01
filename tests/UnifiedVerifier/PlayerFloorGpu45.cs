#if PLAYER
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using HarmonyLib;
using Potato;
using UnityEngine;
using UnityEngine.Rendering;
using Clock = System.Diagnostics.Stopwatch;
using Object = UnityEngine.Object;

public static partial class PlayerCheck
{
    static partial void FloorProbe45(scnEditor editor, ref IEnumerator probe) => probe = FloorGpu45(editor);

    static IEnumerator FloorGpu45(scnEditor editor)
    {
        yield return null;
        Check(scrVfxPlus.instance.camAngle == 0 && Quaternion.Angle(editor.camera.transform.rotation, Quaternion.identity) < .01f,
            "CLS rotation leaked into the editor");
        Transport45();
        Ties45();
        Submeshes45();
        yield return Animated45(editor);
        yield return null;
        GlErrors45();
    }

    static void GlErrors45()
    {
        using var log = new FileStream(root + "/Player.log", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var bad = new StreamReader(log).ReadToEnd().Split('\n').Where(l => !l.Contains("VT31") &&
            (l.IndexOf("opengl error", StringComparison.OrdinalIgnoreCase) >= 0 || l.Contains("GL_INVALID") ||
             l.IndexOf("shader error", StringComparison.OrdinalIgnoreCase) >= 0 || l.Contains("GLSL"))).Take(5).ToArray();
        Check(bad.Length == 0, "GL errors: " + string.Join(" | ", bad));
        Log("zero GL and shader errors PASS");
    }

    // The same frames through the 4.4 dynamic path and through instanced pages, pixel by pixel.
    static IEnumerator Animated45(scnEditor editor)
    {
        const int count = 1500;
        var rng = new System.Random(45);
        var angles = new string[count];
        float heading = 0;
        for (int i = 0; i < count; i++)
        {
            bool spin = i > 60 && i % 97 == 40;
            if (!spin) heading = (heading + rng.Next(-4, 5) * 15 + 360) % 360;
            angles[i] = spin ? "999" : heading.ToString();
        }
        var events = new List<string>();
        void Add(int floor, string type, string body = "") => events.Add($"{{\"floor\":{floor},\"eventType\":\"{type}\"{body}}}");
        string[] arrive = { "Fade", "Extend", "Grow", "Grow_Spin", "Assemble", "Assemble_Far", "None" };
        string[] leave = { "Fade", "Retract", "Shrink", "Shrink_Spin", "Scatter", "Scatter_Far", "None" };
        string[] styles = { "Standard", "Neon", "NeonLight", "Basic", "Gems", "Minimal" };
        string[] modes = { "Single", "Stripes", "Glow", "Blink", "Switch", "Rainbow", "Volume" };
        for (int i = 0; i < 28; i++)
            Add(i * 50, "AnimateTrack", $",\"trackAnimation\":\"{arrive[i % 7]}\",\"beatsAhead\":{4 + i % 3 * 4},\"trackDisappearAnimation\":\"{leave[(i + i / 7) % 7]}\",\"beatsBehind\":{i % 4}");
        for (int i = 20; i < count; i += 29) Add(i, "Twirl");
        for (int i = 33; i < count; i += 61) Add(i, "SetSpeed", ",\"speedType\":\"Multiplier\",\"bpmMultiplier\":" + (i % 2 == 0 ? "1.25" : "0.8"));
        Add(140, "Checkpoint");
        Add(170, "Hold", ",\"duration\":1,\"distanceMultiplier\":100,\"landingAnimation\":false");
        Add(230, "MultiPlanet", ",\"planets\":\"ThreePlanets\"");
        Add(290, "MultiPlanet", ",\"planets\":\"TwoPlanets\"");
        for (int i = 0; i < 160; i++)
        {
            int at = i * 9 + 2, first = Math.Max(0, at + rng.Next(-10, 30)), last = Math.Min(count, first + rng.Next(1, 40));
            string range = $",\"startTile\":[{first},\"Start\"],\"endTile\":[{last},\"Start\"],\"gapLength\":{i % 5 / 3},\"angleOffset\":0,\"eventTag\":\"\",\"duration\":{i % 4}";
            Add(at, "MoveTrack", range + $",\"positionOffset\":[{rng.Next(-2, 3)},{rng.Next(-2, 3)}],\"rotationOffset\":{rng.Next(-6, 7) * 15}," +
                $"\"scale\":[{rng.Next(60, 140)},{rng.Next(60, 140)}],\"opacity\":{(i % 11 == 0 ? 0 : rng.Next(30, 101))},\"ease\":\"{(i % 2 == 0 ? "OutBack" : "InOutSine")}\"");
            if (i % 2 == 0)
                Add(at, "RecolorTrack", range + $",\"trackColorType\":\"{modes[i / 2 % 7]}\",\"trackColor\":\"{rng.Next(1 << 24):x6}\",\"secondaryTrackColor\":\"{rng.Next(1 << 24):x6}\"," +
                    $"\"trackColorAnimDuration\":2,\"trackColorPulse\":\"{(i % 4 == 0 ? "None" : "Forward")}\",\"trackPulseLength\":10,\"trackStyle\":\"{styles[i / 2 % 6]}\",\"trackGlowIntensity\":{rng.Next(0, 150)},\"ease\":\"Linear\"");
        }
        string path = root + "/chart/floor45.adofai";
        File.WriteAllText(path, small.Replace("[0,90,0,90]", "[" + string.Join(",", angles) + "]")
            .Replace("{\"floor\":1,\"eventType\":\"Twirl\"}", string.Join(",", events)).Replace("\"bpm\":120", "\"bpm\":400"));
        yield return Open(editor, path);
        var session = EditorSession.Current;
        Check(session != null && session.Document.Count == count + 1, "animated chart");
        session.View.Select(1, false, false);
        RDC.auto = true;
        editor.Play();
        while (session.Stage != EditorStage.Playing || ADOBase.controller.currentState != States.PlayerControl) yield return null;
        var store = VirtualTileRuntime.Store;
        var frameSong = AccessTools.FieldRefAccess<VirtualFloorStore, double>("frameSong");
        var instancing = AccessTools.Field(typeof(VirtualFloorRenderer), "instancing");
        VirtualFloorRenderer fast = new(store, 90001), slow = new(store, 90002);
        var camera = new GameObject("floor probe").AddComponent<Camera>();
        var target = new RenderTexture(640, 360, 24, RenderTextureFormat.ARGB32);
        var pixels = new Texture2D(640, 360, TextureFormat.RGBA32, false);
        var style = scrVfx.instance.tileFlashStyle;
        try
        {
            void Rebuild()
            {
                fast.Rebuild(90001);
                slow.Rebuild(90002);
                instancing.SetValue(slow, false);
                var buffers = Field<VirtualDrawBuffers>(slow, "buffers");
                AccessTools.Field(typeof(VirtualDrawBuffers), "checkedProgram").SetValue(buffers, true);
                AccessTools.Field(typeof(VirtualDrawBuffers), "packed").SetValue(buffers, null);
            }
            // Scattered floors all sort at 97. Unity orders those by renderer, so pool history decides overlaps on both paths.
            bool Scattered(double song)
            {
                for (int i = 0; i < 600; i++)
                {
                    VirtualTileRuntime.Sample(i, song, out _, out var pose);
                    if (pose.Order == 97 && pose.Opacity > 0 && pose.Scale.x != 0 && pose.Scale.y != 0) return true;
                }
                return false;
            }
            Rebuild();
            camera.enabled = false;
            camera.CopyFrom(scrCamera.instance.camobj);
            camera.targetTexture = target;
            camera.rect = new Rect(0, 0, 1, 1);
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color32(26, 26, 51, 255);
            camera.orthographic = true;
            // Hit texts change between two renders of one frame.
            camera.cullingMask = 1 << Field<int>(fast, "floorLayer") | 1 << ADOBase.gc.prefab_topGlow.gameObject.layer;
            Color32[] Capture(VirtualFloorRenderer r, double song, int pass, ref long ticks)
            {
                long start = Clock.GetTimestamp();
                r.Draw(camera, song, Time.frameCount, pass);
                ticks += Clock.GetTimestamp() - start;
                camera.Render();
                var before = RenderTexture.active;
                RenderTexture.active = target;
                pixels.ReadPixels(new Rect(0, 0, 640, 360), 0, 0);
                RenderTexture.active = before;
                return pixels.GetPixels32();
            }
            long fastTicks = 0, slowTicks = 0, shown = 0, wrong = 0, tied = 0, sampled = 0, visited = 0, bytes = 0, draws = 0, oldDraws = 0;
            int frames = 0, passes = 0, pages = 0;
            while (ADOBase.controller.currentSeqID < 400 && frames < 9000)
            {
                yield return null;
                if (frames % 1500 == 1499) Rebuild();
                if (frames % 700 == 699) { fast.ResetAttempt(); slow.ResetAttempt(); }
                if (frames % 400 == 0) scrVfx.instance.tileFlashStyle = frames % 800 == 0 ? style : TileFlashStyle.AlwaysOn;
                double song = frameSong(store);
                int id = ADOBase.controller.currentSeqID + frames % 7;
                for (int pass = 0; pass < (frames % 5 == 0 ? 2 : 1); pass++, passes++)
                {
                    store.Read(id, out var floor);
                    camera.orthographicSize = new[] { 5, 9, 20, 9 }[frames / 90 % 4];
                    camera.transform.position = floor.StartPos + new Vector3(pass * 7, pass * 3, -10);
                    camera.transform.rotation = Quaternion.Euler(0, 0, frames / 300 % 3 * 20);
                    var want = Capture(slow, song, pass, ref slowTicks);
                    var got = Capture(fast, song, pass, ref fastTicks);
                    Check((bool)instancing.GetValue(fast), "instancing fell back");
                    oldDraws += slow.LastDraws;
                    draws += fast.LastDraws;
                    sampled += FloorGpuStats.Sampled;
                    visited += FloorGpuStats.Visited;
                    bytes += FloorGpuStats.InstanceBytes;
                    pages += FloorGpuStats.Pages;
                    int different = 0, first = -1;
                    for (int i = 0; i < want.Length; i++)
                    {
                        Color32 a = want[i], b = got[i];
                        if (a.r != 26 || a.g != 26 || a.b != 51) shown++;
                        if (a.r == b.r && a.g == b.g && a.b == b.b) continue;
                        different++;
                        if (first < 0) first = i;
                    }
                    if (different != 0 && Scattered(song)) { tied += different; continue; }
                    if (different != 0 && wrong == 0)
                        Log($"first difference: frame {frames} pass {pass} song {song:F4} floor {id}, {different} pixels, " +
                            $"({first % 640},{first / 640}) {want[first]} became {got[first]}");
                    wrong += different;
                }
                frames++;
            }
            double ms = 1000d / Clock.Frequency / passes;
            Log($"animated track: {passes} passes, {shown:N0} floor pixels, {wrong:N0} differ, {tied:N0} more among scattered floors; draw {slowTicks * ms:F3} -> {fastTicks * ms:F3} ms, " +
                $"draws {oldDraws:N0} -> {draws:N0}, {pages:N0} pages, samples {sampled:N0} of {visited:N0}, {bytes:N0} record bytes");
            Check(passes > 500 && shown > 1000000 && wrong == 0 && draws * 2 < oldDraws, "animated pixels");
            // Another camera in the same frame reads the records that are already there.
            camera.transform.position += Vector3.right;
            Capture(fast, frameSong(store), 9, ref fastTicks);
            Check(fast.LastDraws > 0 && FloorGpuStats.Pages > 0 && FloorGpuStats.InstanceBytes == 0 && FloorGpuStats.Rebuilds == 0,
                $"second camera wrote {FloorGpuStats.InstanceBytes} bytes, {FloorGpuStats.Rebuilds} meshes");
        }
        finally
        {
            scrVfx.instance.tileFlashStyle = style;
            fast.Dispose();
            slow.Dispose();
            Object.Destroy(camera.gameObject);
            Object.Destroy(target);
            Object.Destroy(pixels);
        }
        editor.SwitchToEditMode();
        while (session.Stage != EditorStage.Editing) yield return null;
        Log("animated track: rebuild, reset, flash styles, zoom, rotation and second camera PASS");
    }

    // Unity's order for a light and a body that share a sorting order. Pages must reproduce it inside one mesh.
    static void Ties45()
    {
        var prefab = ADOBase.lm.meshFloor.GetComponentInChildren<FloorMesh>(true).GetComponent<MeshRenderer>().sharedMaterial;
        var glow = ADOBase.gc.prefab_topGlow.GetComponent<SpriteRenderer>().sharedMaterial;
        var copy = new Material(prefab);
        var eye = new GameObject("tie eye").AddComponent<Camera>();
        var read = new Texture2D(16, 16, TextureFormat.RGBA32, false);
        var sprite = Sprite.Create(Texture2D.whiteTexture, new Rect(0, 0, 4, 4), Vector2.one / 2, 1);
        var quad = new Mesh
        {
            vertices = new[] { new Vector3(-1, -1), new Vector3(-1, 1), new Vector3(1, 1), new Vector3(1, -1) },
            colors = Enumerable.Repeat(Color.white, 4).ToArray(), uv = new Vector2[4], triangles = new[] { 0, 1, 2, 0, 2, 3 }
        };
        eye.enabled = false;
        eye.orthographic = true;
        eye.orthographicSize = 1;
        eye.cullingMask = 1 << 29;
        eye.transform.position = Vector3.back * 10;
        eye.targetTexture = new RenderTexture(16, 16, 24, RenderTextureFormat.ARGB32);
        var block = new MaterialPropertyBlock();
        block.SetColor("_Color", Color.red);
        foreach (string name in new[] { "_MainTex", "_TileTex" }) block.SetTexture(name, Texture2D.whiteTexture);
        foreach (var material in new[] { prefab, copy })
        foreach (bool lightFirst in new[] { false, true })
        {
            var owners = new GameObject[2];
            for (int i = 0; i < 2; i++)
            {
                var go = owners[i] = new GameObject("tie") { layer = 29 };
                if (i == 0 == lightFirst)
                {
                    var light = go.AddComponent<SpriteRenderer>();
                    light.sprite = sprite;
                    light.sharedMaterial = glow;
                    light.color = Color.green;
                    light.sortingOrder = 5;
                    continue;
                }
                go.AddComponent<MeshFilter>().sharedMesh = quad;
                var body = go.AddComponent<MeshRenderer>();
                body.sharedMaterial = material;
                body.SetPropertyBlock(block);
                body.sortingOrder = 5;
            }
            eye.Render();
            var before = RenderTexture.active;
            RenderTexture.active = eye.targetTexture;
            read.ReadPixels(new Rect(0, 0, 16, 16), 0, 0);
            RenderTexture.active = before;
            var top = read.GetPixel(8, 8);
            foreach (var go in owners) Object.DestroyImmediate(go);
            Check(top.r > .9f && top.g < .1f, $"a tied light covers its body: {top}");
        }
        var rt = eye.targetTexture;
        Object.DestroyImmediate(eye.gameObject);
        foreach (Object o in new Object[] { rt, copy, read, sprite, quad }) Object.DestroyImmediate(o);
        Log("stock materials: a floor body covers the light that shares its order PASS");
    }

    // Unity's own mesh keeps every index when runs merge before the first draw.
    static void Submeshes45()
    {
        var mesh = new Mesh { vertices = new Vector3[3] };
        mesh.SetIndexBufferParams(9, IndexFormat.UInt32);
        mesh.SetIndexBufferData(new uint[] { 0, 1, 2, 0, 1, 2, 0, 1, 2 }, 0, 0, 9);
        var page = new FloorPage(0) { Vertices = 3, Indices = 9 };
        foreach (int count in new[] { 3, 1, 3 })
        {
            page.RunCount = count;
            for (int i = 0; i < count; i++)
            {
                page.Runs[i].Start = 9 / count * i;
                page.Runs[i].End = 9 / count * (i + 1);
            }
            VirtualDrawBuffers.SetRuns(mesh, page);
            using var data = Mesh.AcquireReadOnlyMeshData(mesh);
            int length = data[0].GetIndexData<uint>().Length;
            Check(length == page.Indices, $"{count} runs left {length} indices");
            for (int i = 0; i < mesh.subMeshCount; i++)
                Check(mesh.GetSubMesh(i).indexCount == (i < count ? 9 / count : 0), $"submesh {i} of {count} runs");
        }
        Object.DestroyImmediate(mesh);
        Log("page submeshes: fewer runs before the first draw keep every index PASS");
    }

    // Two pages, each with overlapping A/B/A submeshes, read distinct records from one buffer.
    static void Transport45()
    {
        Log($"vertex storage slots {SystemInfo.maxComputeBufferInputsVertex}, API {SystemInfo.graphicsDeviceVersion}");
        Check(SystemInfo.maxComputeBufferInputsVertex > 0, "no vertex storage buffers");
        Check(Marshal.SizeOf<FloorInstance>() == 144, "record size");
        var shader = GpuPrograms.Load(FloorInstanceProgram.Bundle, GpuPrograms.FloorDraws, "floorinstance")?[0];
        Check(shader && shader.isSupported, "instance shader");
        var material = new Material(shader);
        Texture2D Solid(Color32 c)
        {
            var t = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            t.SetPixel(0, 0, c);
            t.Apply();
            return t;
        }
        var white = Solid(Color.white);
        var green = Solid(new Color32(0, 255, 0, 255));
        var black = Solid(new Color32(0, 0, 0, 255));
        const int layer = 29;
        var records = new FloorInstance[1024];
        var colors = new[] { new Color32(255, 0, 0, 255), new Color32(255, 255, 255, 255), new Color32(0, 0, 255, 255) };
        FloorInstance Record(float x, float y, Color32 color, float flags = 1)
        {
            var c = (Color)color;
            return new FloorInstance
            {
                Row0 = new Vector4(1, 0, 0, x), Row1 = new Vector4(0, 1, 0, y), Row2 = new Vector4(0, 0, 1, 0),
                Color = c, Shadow = Vector4.zero, IconColor = Vector4.one, Offset = new Vector4(0, 0, 0, 1),
                Icon = new Vector4(0, 1, 0, 0), Paint = new Vector4(1, 1, flags, 0)
            };
        }
        var made = new System.Collections.Generic.List<Object> { material, white, green, black };
        GraphicsBuffer data = null;
        Camera one = null, two = null;
        try
        {
            void Page(int first, int order)
            {
                // Submesh i is a unit quad. Records shift it right by half a unit each.
                var mesh = new Mesh();
                var quad = new[] { new Vector3(-.5f, -.5f), new Vector3(-.5f, .5f), new Vector3(.5f, .5f), new Vector3(.5f, -.5f) };
                mesh.vertices = quad.Concat(quad).Concat(quad).ToArray();
                mesh.colors = Enumerable.Repeat(Color.white, 12).ToArray();
                mesh.SetUVs(0, Enumerable.Range(0, 12).Select(i => new Vector4(.5f, .5f, 0, first + i / 4)).ToArray());
                mesh.SetUVs(1, Enumerable.Repeat(Vector2.zero, 12).ToArray());
                mesh.subMeshCount = 3;
                for (int i = 0; i < 3; i++) mesh.SetTriangles(new[] { 0, 1, 2, 0, 2, 3 }, i, false, i * 4);
                mesh.bounds = new Bounds(Vector3.zero, Vector3.one * 100);
                var go = new GameObject("transport") { layer = layer };
                go.AddComponent<MeshFilter>().sharedMesh = mesh;
                var r = go.AddComponent<MeshRenderer>();
                r.sharedMaterials = new[] { material, material, material };
                r.sortingOrder = order;
                var block = new MaterialPropertyBlock();
                for (int i = 0; i < 3; i++)
                {
                    block.Clear();
                    foreach (string name in new[] { "_MainTex", "_IconTex", "_IconOutlineTex", "_LightTex" }) block.SetTexture(name, white);
                    block.SetTexture("_TileTex", i == 1 ? green : white);
                    block.SetTexture("_PerlinTex", black);
                    block.SetFloat("_TextureRatio", 1);
                    r.SetPropertyBlock(block, i);
                }
                made.Add(go);
                made.Add(mesh);
            }
            void Fill(int first, float y, Color32[] tint)
            {
                for (int i = 0; i < 3; i++) records[first + i] = Record(i * .5f, y, tint[i]);
            }
            void Allocate(int count)
            {
                data?.Dispose();
                data = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, Marshal.SizeOf<FloorInstance>());
                data.SetData(records, 0, 0, count);
                material.SetBuffer("_PotatoData", data);
            }
            Camera Eye(float x)
            {
                var c = new GameObject("eye").AddComponent<Camera>();
                c.enabled = false;
                c.orthographic = true;
                c.orthographicSize = 2;
                c.transform.position = new Vector3(x, 0, -10);
                c.cullingMask = 1 << layer;
                c.clearFlags = CameraClearFlags.SolidColor;
                c.backgroundColor = Color.black;
                c.targetTexture = new RenderTexture(64, 64, 24, RenderTextureFormat.ARGB32);
                made.Add(c.targetTexture);
                made.Add(c.gameObject);
                return c;
            }
            var pixels = new Texture2D(64, 64, TextureFormat.RGBA32, false);
            made.Add(pixels);
            Func<float, float, Color32> Shot(Camera c)
            {
                c.Render();
                var before = RenderTexture.active;
                RenderTexture.active = c.targetTexture;
                pixels.ReadPixels(new Rect(0, 0, 64, 64), 0, 0);
                RenderTexture.active = before;
                var raw = pixels.GetPixels32();
                float x0 = c.transform.position.x;
                return (x, y) => raw[(int)((y + 2) * 16) * 64 + (int)((x - x0 + 2) * 16)];
            }
            void Expect(Func<float, float, Color32> shot, float y, Color32 a, Color32 b, Color32 c, string label, Color32? d = null)
            {
                // Later submeshes cover earlier ones, so each half unit belongs to one record.
                foreach (var (x, want) in new[] { (-.25f, a), (.25f, b), (.75f, c), (1.25f, d ?? c) })
                {
                    var got = shot(x, y);
                    Check(got.r == want.r && got.g == want.g && got.b == want.b, $"{label} x={x} y={y}: {got} instead of {want}");
                }
            }
            Color32 red = colors[0], lime = new(0, 255, 0, 255), blue = colors[2], pink = new(255, 0, 255, 255);
            var swapped = new[] { blue, (Color32)Color.white, red };
            Fill(0, 1, colors);
            Fill(514, -1, swapped);
            Page(0, 5);
            Page(514, 10);
            Allocate(600);
            one = Eye(0);
            two = Eye(1);
            void Both(string label, Color32 first)
            {
                foreach (var eye in new[] { one, two })
                {
                    var shot = Shot(eye);
                    Expect(shot, 1, first, lime, blue, label);
                    Expect(shot, -1, blue, lime, red, label);
                }
            }
            Both("initial", red);
            // One record only. The managed copy of a neighbour also changes, and must not be uploaded.
            records[0] = Record(0, 1, pink);
            records[1] = Record(5, 1, pink);
            data.SetData(records, 0, 0, 1);
            Both("ranged update", pink);
            records[1] = Record(.5f, 1, Color.white);
            // The hidden record collapses to one point and exposes the submesh beneath it.
            records[2].Paint.z = 0;
            data.SetData(records, 2, 2, 1);
            var hidden = Shot(one);
            Expect(hidden, 1, pink, lime, lime, "hidden record", new Color32(0, 0, 0, 255));
            records[2].Paint.z = 1;
            foreach (int size in new[] { 600, 1024, 517 }) { Allocate(size); Both("recreate " + size, pink); }
            Log("storage buffer: two-page A/B/A, one-record update, two cameras, hidden record, recreate and resize PASS");
        }
        finally
        {
            data?.Dispose();
            foreach (var o in made) Object.DestroyImmediate(o);
        }
    }
}
#endif
