using System;
using System.Collections.Generic;
using System.Linq;
using GDMiniJSON;
using HarmonyLib;
using Potato;
using UnityEngine;
using Buffer = Potato.MeshChunkBuilder.Buffers;

static partial class Program
{
    static void BulkChunks() => AccessTools.Method(typeof(Program), nameof(Bulk))
        .MakeGenericMethod(AccessTools.Inner(typeof(StaticRenderBatchModule), "Member")).Invoke(null, null);

    static void Bulk<T>() where T : struct
    {
        const int count = 10240, group = 256;
        Vector3[] vertices = { new(-.5f,-.5f,0), new(-.5f,.5f,0), new(.5f,.5f,0), new(.5f,-.5f,0) };
        Vector2[] uv = { Vector2.zero, Vector2.up, Vector2.one, Vector2.right };
        int[] indices = { 0, 1, 2, 2, 3, 0 };
        // Bind the internal production method once. Both timers start with prepared members.
        var build = AccessTools.MethodDelegate<Func<Buffer,Vector3[],Vector2[],int[],List<T>,int,int,bool>>(
            AccessTools.Method(typeof(MeshChunkBuilder), "BuildBatch"));
        var world = AccessTools.Field(typeof(T), "World");
        var color = AccessTools.Field(typeof(T), "Color");
        var tile = AccessTools.Field(typeof(T), "Tile");
        var opacity = AccessTools.Field(typeof(T), "Opacity");
        var members = new List<T>(count);
        var reference = new (Matrix4x4 world, Color tint, Vector2 tile, float opacity)[count];
        for (int i = 0; i < count; i++)
        {
            ref var m = ref reference[i];
            m.world = Matrix4x4.identity;
            m.world.m00 = 1 + i % 2;
            m.world.m03 = (i % 128) * 3;
            m.world.m13 = (i / 128) * 2;
            m.tint = new Color(i % 8 / 8f, .5f, 1, 1);
            m.tile = new Vector2(1 << (i % 4), .5f);
            m.opacity = (i % 7 + 1) / 8f;
            object member = default(T);
            world.SetValue(member, m.world);
            color.SetValue(member, m.tint);
            tile.SetValue(member, m.tile);
            opacity.SetValue(member, m.opacity);
            members.Add((T)member);
        }
        var probe = new Buffer();
        Check(!build(probe, vertices, uv, indices, members, -1, 1) &&
            !build(probe, vertices, uv, indices, members, 0, count + 1) &&
            !build(probe, vertices, uv, indices, members, 1, 1), "bulk range");
        Bench<Buffer[]>("Bulk quad build ×10240", fast =>
        {
            var data = Enumerable.Range(0, count / group).Select(_ => new Buffer()).ToArray();
            foreach (var b in data)
            {
                b.Vertices.Capacity = b.UV.Capacity = b.Colors.Capacity = group * 4;
                b.Indices.Capacity = group * 6;
            }
            return () =>
            {
                for (int first = 0; first < count; first += group)
                {
                    var b = data[first / group];
                    if (fast)
                    {
                        Check(build(b, vertices, uv, indices, members, first, first + group), "bulk rejected");
                        continue;
                    }
                    for (int i = first; i < first + group; i++)
                    {
                        ref var m = ref reference[i];
                        var tint = m.tint;
                        tint.a *= m.opacity;
                        for (int v = 0; v < 4; v++)
                        {
                            b.Vertices.Add(m.world.MultiplyPoint3x4(vertices[v]));
                            b.UV.Add(new Vector2(uv[v].x * m.tile.x, uv[v].y * m.tile.y));
                            b.Colors.Add(tint);
                        }
                        foreach (int index in indices) b.Indices.Add((i - first) * 4 + index);
                    }
                }
                return data;
            };
        }, (a,b) => a.Zip(b, (x,y) => x.Vertices.SequenceEqual(y.Vertices) && x.UV.SequenceEqual(y.UV) &&
            x.Colors.SequenceEqual(y.Colors) && x.Indices.SequenceEqual(y.Indices) && y.UV2.Count == 0 &&
            x.Vertices.All(v => y.Bounds.min.x <= v.x && y.Bounds.max.x >= v.x &&
                y.Bounds.min.y <= v.y && y.Bounds.max.y >= v.y && v.z == y.Bounds.center.z)).All(x => x), true);
    }

    static void DirectIds()
    {
        mono_add_internal_call("UnityEngine.Shader::PropertyToID_Injected", NextId);
        var byName = new Dictionary<string,int>(StringComparer.Ordinal) {
            ["_TimeX"] = ShaderPropertyIds.TimeX, ["_Fade"] = ShaderPropertyIds.Fade,
            ["_ScreenResolution"] = ShaderPropertyIds.ScreenResolution, ["_Intensity"] = ShaderPropertyIds.Intensity,
            ["_Distortion"] = ShaderPropertyIds.Distortion, ["_BlurDirection"] = ShaderPropertyIds.BlurDirection
        };
        Bench<int[]>("Direct static shader IDs ×600k", fast =>
        {
            var ids = new int[600000];
            return () =>
            {
                for (int i = 0; i < ids.Length; i += 6)
                {
                    ids[i] = fast ? ShaderPropertyIds.TimeX : byName["_TimeX"];
                    ids[i+1] = fast ? ShaderPropertyIds.Fade : byName["_Fade"];
                    ids[i+2] = fast ? ShaderPropertyIds.ScreenResolution : byName["_ScreenResolution"];
                    ids[i+3] = fast ? ShaderPropertyIds.Intensity : byName["_Intensity"];
                    ids[i+4] = fast ? ShaderPropertyIds.Distortion : byName["_Distortion"];
                    ids[i+5] = fast ? ShaderPropertyIds.BlurDirection : byName["_BlurDirection"];
                }
                return ids;
            };
        }, (a,b) => a.SequenceEqual(b), true);
    }

    static void Safety22()
    {
        static object Read(Func<object> parse)
        {
            try { return parse(); }
            catch (Exception e) when (e is OverflowException or FormatException or ArgumentException) { return e.GetType(); }
        }
        foreach (string source in new[] { "\ufeff{\"angleData\":[0,-1,0.125,1.0e9],\"settings\":{\"song\":\"\\uD800\\uDC00\\\\\\\"\"},\"actions\":[]}",
            "\"\ud800", "\"\\uD800", "\"\\uXYZ1\"", "true", "false", "null", "NaN", "Infinity", "-Infinity", " " })
        for (int i = 0; i <= source.Length; i++)
        {
            string s = source.Substring(0, i);
            if (s.EndsWith("1.0e", StringComparison.Ordinal) || s is "NaN" or "Infinity" or "-Infinity")
            {
                Check(RejectsNumber(s), "invalid number: " + s);
                continue;
            }
            var stock = Read(() => Json.Deserialize(s));
            var pooled = Read(() => FastJsonParser.Parse(s));
            var plain = Read(() => FastJsonParser.Parse(s, false));
            // Truncated input can now fail explicitly instead of returning MiniJSON's partial value.
            bool incomplete = i < source.Length || s is "\"\ud800" or "\"\\uD800" or "\"\\uXYZ1\"" or " ";
            Check(SameJson(pooled, plain) && (SameJson(stock, pooled) ||
                incomplete && Equals(pooled, typeof(FormatException))), $"JSON prefix {i} of {source}");
            Read(() => FastJsonParser.ParseSettingsOnly(s));
        }
        static bool RejectsNumber(string s) =>
            Equals(Read(() => FastJsonParser.Parse(s)), typeof(FormatException)) &&
            Equals(Read(() => FastJsonParser.Parse(s, false)), typeof(FormatException));
        Check(RejectsNumber("{\"angleData\":[1.0e999]}"), "overflowing exponent");
        string chart = "{\"settings\":{\"x\":0},\"ignored\":[\"" + new string('a', 65536) + "\"],\"settings\":{\"x\":1}}";
        FastJsonParser.ParseSettingsOnly(chart)["x"] = 2;
        Check((int)FastJsonParser.ParseSettingsOnly(chart)["x"] == 1, "stale settings");
        foreach (string s in new[] { null, "", "A", "01234", "012345", "0123456", "01234567", "00\ud800abc", "ab00\0f" })
            Check(RDUtils.TryHexToColor(s, out var a) == HexColorFastParser.FastTryHexToColor(s, out var b) &&
                a.Equals(b), "hex edge");

        var dst = new Buffer();
        var points = new Vector3[4];
        var uv = new Vector2[4];
        int[] indices = { 0, 1, 2, 2, 3, 0 };
        bool Append(int[] ix) => MeshChunkBuilder.TryAppendQuad(dst, Matrix4x4.identity, Matrix4x4.identity,
            points, uv, ix, Color.white, 1, Vector2.one);
        Check(Append(indices) && !Append(new int[5]) && !Append(new[] { 0,1,2,2,3,-1 }), "quad indices");
        foreach (float bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        {
            uv[3].x = bad;
            Check(!Append(indices) && dst.Vertices.Count == 4 && dst.UV.Count == 4 &&
                dst.Colors.Count == 4 && dst.Indices.Count == 6, "quad partial publish");
            var bounds = new Bounds(new Vector3(bad, 0, 0), Vector3.one);
            var grid = new SpatialCullGrid.Grid(1);
            var hits = new List<int>();
            grid.Upsert(1, bounds);
            grid.Query(new Bounds(Vector3.zero, Vector3.one), hits);
            Check(hits.SequenceEqual(new[] { 1 }), "invalid bounds culled");
        }
        var keys = new Dictionary<AnyKeyCode,float> { [new(KeyCode.A)] = .5f, [new(KeyCode.B)] = .501f,
            [new("custom")] = float.NaN, [new(KeyCode.C)] = float.NegativeInfinity };
        var copy = new Dictionary<AnyKeyCode,float>(keys);
        foreach (var p in keys.Reverse()) if (1 - p.Value >= .5f) copy.Remove(p.Key);
        Check(DownKeysExpiryHelper.Expire(keys, 1, new()) == 2, "key count");
        foreach (var k in new[] { KeyCode.D, KeyCode.E, KeyCode.F }) keys[new(k)] = copy[new(k)] = 1;
        Check(keys.SequenceEqual(copy), "key slot reuse");
        Console.WriteLine("2.2 JSON prefixes, settings refresh, hex, quad rollback, nonfinite grid and key slot reuse PASS");
    }
}
