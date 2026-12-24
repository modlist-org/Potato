using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using Potato;
using UnityEngine;
using Key = Potato.DecorationGpuPassModule.MaskKey;
using Buffer = Potato.MeshChunkBuilder.Buffers;

static partial class Program
{
    static void Chunks()
    {
        const int count = 10240, group = 256;
        Vector3[] vertices = { new(-.5f,-.5f,0), new(-.5f,.5f,0), new(.5f,.5f,0), new(.5f,-.5f,0) };
        Vector2[] uv = { Vector2.zero, Vector2.up, Vector2.one, Vector2.right };
        int[] indices = { 0, 1, 2, 2, 3, 0 };
        var world = new Matrix4x4[count];
        for (int i = 0; i < count; i++)
        {
            world[i] = Matrix4x4.identity;
            world[i].m00 = 1 + i % 2;
            world[i].m03 = (i % 128) * 3;
            world[i].m13 = (i / 128) * 2;
        }
        Bench<(Buffer[] data, int draws, int grabs)>("Quad expansion / chunk build", fast =>
        {
            var data = Enumerable.Range(0, count / group).Select(_ => new Buffer()).ToArray();
            foreach (var b in data)
            {
                b.Vertices.Capacity = b.UV.Capacity = b.Colors.Capacity = group * 4;
                b.Indices.Capacity = group * 6;
            }
            return () =>
            {
                int draws = 0, grabs = 0;
                for (int i = 0; i < count; i++)
                {
                    var b = data[i / group];
                    var tint = new Color(i % 8 / 8f, .5f, 1, 1);
                    float opacity = (i % 7 + 1) / 8f;
                    var tile = new Vector2(1 << (i % 4), .5f);
                    if (fast)
                    {
                        if (!MeshChunkBuilder.TryAppendQuad(b, Matrix4x4.identity, world[i], vertices, uv, indices, tint, opacity, tile))
                            throw new Exception("Rejected eligible quad");
                        if (i % group == 0) draws++;
                        continue;
                    }
                    // Expand each individual draw into comparable chunk-local triangle streams.
                    draws++;
                    grabs++;
                    for (int v = 0; v < 4; v++)
                    {
                        b.Vertices.Add(world[i].MultiplyPoint3x4(vertices[v]));
                        b.UV.Add(new Vector2(uv[v].x * tile.x, uv[v].y * tile.y));
                        b.Colors.Add(new Color(tint.r, tint.g, tint.b, tint.a * opacity));
                    }
                    foreach (int index in indices) b.Indices.Add(i % group * 4 + index);
                }
                return (data, draws, grabs);
            };
        }, (a,b) => a.draws == count && a.grabs == count && b.draws == 40 && b.grabs == 0 &&
            a.data.Zip(b.data, (x,y) => x.Vertices.SequenceEqual(y.Vertices) && x.UV.SequenceEqual(y.UV) &&
                x.Colors.SequenceEqual(y.Colors) && x.Indices.SequenceEqual(y.Indices) && y.UV2.Count == 0).All(x => x));
    }

    static void Frustum()
    {
        var grid = new SpatialCullGrid.Grid(4);
        var boxes = new Bounds[10000];
        for (int i = 0; i < boxes.Length; i++)
        {
            boxes[i] = new Bounds(new Vector3(i % 100, i / 100, 0), Vector3.one * .5f);
            grid.Upsert(i, boxes[i]);
        }
        var views = Enumerable.Range(0, 40).Select(i =>
            new Bounds(new Vector3(10.5f + i % 20 * 3, 32, 0), new Vector3(20, 25, 2))).ToArray();
        var planes = views.Select(b => new Plane[] {
            new(Vector3.right,-b.min.x), new(Vector3.left,b.max.x), new(Vector3.up,-b.min.y),
            new(Vector3.down,b.max.y), new(Vector3.forward,-b.min.z), new(Vector3.back,b.max.z)
        }).ToArray();
        Bench<bool[][]>("Frustum ×40", fast =>
        {
            var hits = new List<int>(boxes.Length);
            var seen = views.Select(_ => new bool[boxes.Length]).ToArray();
            return () =>
            {
                for (int f = 0; f < views.Length; f++)
                {
                    if (fast)
                    {
                        grid.Query(views[f], hits);
                        foreach (int i in hits) seen[f][i] = SpatialCullGrid.IntersectsFrustum(boxes[i], planes[f]);
                    }
                    else for (int i = 0; i < boxes.Length; i++)
                        seen[f][i] = SpatialCullGrid.IntersectsFrustum(boxes[i], planes[f]);
                }
                return seen;
            };
        }, (a,b) =>
        {
            var outside = new List<int>();
            var returned = new List<int>();
            grid.UpdateFrustum(null, 0, outside, returned);
            for (int f = 0; f < views.Length; f++)
            {
                if (a[f].Count(v => v) != 500 || !a[f].SequenceEqual(b[f])) return false;
                grid.UpdateFrustum(planes[f], 0, outside, returned);
                var ids = Enumerable.Range(0, boxes.Length);
                if (!outside.OrderBy(i => i).SequenceEqual(ids.Where(i => !a[f][i])) ||
                    !returned.OrderBy(i => i).SequenceEqual(ids.Where(i => f > 0 && a[f][i] && !a[f-1][i]))) return false;
            }
            return true;
        }, zeroAlloc: true);
    }

    static void Masks()
    {
        const int targets = 100, masks = 8, stride = masks + 1, pixels = 256;
        var keys = new Key[targets * stride];
        var saved = new Key[keys.Length];
        var samples = new byte[keys.Length * pixels];
        new System.Random(1).NextBytes(samples);
        for (int i = 0; i < keys.Length; i++)
            keys[i] = new Key(new Vector3(i, 0, 0), Vector3.one, i, Vector3.zero, Vector3.zero, default, 1);
        bool Hit(int start)
        {
            for (int i = start; i < start + stride; i++)
                if (!Key.Matches(saved[i], keys[i])) return false;
            return true;
        }
        Array.Copy(keys, saved, keys.Length);
        for (int i = 0; i < stride; i++)
        {
            var old = keys[i];
            keys[i] = keys[(i + 1) % stride];
            if (Hit(0)) throw new Exception($"Stale mask slot {i}");
            keys[i] = old;
        }
        Vector3 one = Vector3.one, zero = Vector3.zero, delta = Vector3.right * 1e-7f;
        foreach (var changed in new Key[] {
            new(delta,one,0,zero,zero,default,1), new(zero,one+delta,0,zero,zero,default,1),
            new(zero,one,1e-7f,zero,zero,default,1), new(zero,one,0,delta,zero,default,1),
            new(zero,one,0,zero,delta,default,1), new(zero,one,0,zero,zero,new Bounds(delta,one),1),
            new(zero,one,0,zero,zero,default,2), new(zero,one,float.NaN,zero,zero,default,1) })
            if (Key.Matches(keys[0], changed)) throw new Exception("Unnoticed mask key change");

        Bench<(byte[] frames, int blits)>("Mask composite / cache", fast =>
        {
            Array.Clear(saved, 0, saved.Length);
            var frames = new byte[targets * 100 * pixels];
            var output = new byte[targets * pixels];
            return () =>
            {
                int blits = 0;
                for (int frame = 0; frame < 100; frame++)
                for (int t = 0; t < targets; t++)
                {
                    int start = t * stride;
                    bool hit = fast && Hit(start);
                    if (hit != (fast && frame != 0)) throw new Exception("Mask cache hit mismatch");
                    blits += 2 + (masks + 3) / 4;
                    if (hit) blits -= DecorationGpuPassModule.BlitsSaved(masks, false);
                    else
                    {
                        // Deterministic coverage samples exercise reuse without a native render target.
                        for (int p = 0; p < pixels; p++)
                        {
                            int alpha = 0;
                            for (int m = 1; m <= masks; m++) alpha |= samples[(start + m) * pixels + p];
                            output[t * pixels + p] = (byte)(alpha & samples[start * pixels + p]);
                        }
                        if (fast) Array.Copy(keys, start, saved, start, stride);
                    }
                    Array.Copy(output, t * pixels, frames, (frame * targets + t) * pixels, pixels);
                }
                return (frames, blits);
            };
        }, (a,b) => a.blits == 40000 && b.blits == 400 && a.frames.SequenceEqual(b.frames));

        Array.Copy(keys, saved, keys.Length);
        var times = new double[5];
        for (int run = -1; run < times.Length; run++)
        {
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            for (int f = 1; f < 100; f++)
                for (int t = 0; t < targets; t++)
                    if (!Hit(t * stride)) throw new Exception("Steady mask cache miss");
            long elapsed = Stopwatch.GetTimestamp() - start;
            if (run < 0) continue;
            if (GC.GetAllocatedBytesForCurrentThread() != allocated) throw new Exception("Mask hit allocated");
            times[run] = elapsed * 1000d / Stopwatch.Frequency;
        }
        Array.Sort(times);
        Console.Error.WriteLine($"Mask key checks only: 9,900 hits / 89,100 keys, {times[2]:F3} ms / 0 B");
    }

    static void PingPong()
    {
        const int targets = 100, pixels = 1024;
        var input = new byte[targets * pixels];
        new System.Random(2).NextBytes(input);
        Bench<(byte[] output, int blits)>("Filter copy / swap", fast =>
        {
            var output = new byte[input.Length];
            var a = new byte[pixels];
            var b = new byte[pixels];
            return () =>
            {
                int blits = 0;
                for (int t = 0; t < targets; t++)
                {
                    Array.Copy(input, t * pixels, a, 0, pixels);
                    blits++;
                    for (int pass = 0; pass < 4; pass++)
                    {
                        // Distinct full overwrites make a stale buffer or reordered pass observable.
                        for (int p = 0; p < pixels; p++) b[p] = (byte)(a[p] * (pass + 2) + pass);
                        blits++;
                        if (fast) (a, b) = (b, a);
                        else { Array.Copy(b, a, pixels); blits++; }
                    }
                    Array.Copy(a, 0, output, t * pixels, pixels);
                    blits++;
                }
                return (output, blits);
            };
        }, (a,b) => a.blits == 1000 && b.blits == 600 && a.output.SequenceEqual(b.output));
    }

    [DllImport("__Internal")]
    static extern void mono_add_internal_call(string name, ShaderId callback);
    delegate int ShaderId(IntPtr name);
    static int next;
    static readonly ShaderId NextId = _ => ++next;

    static void Properties()
    {
        mono_add_internal_call("UnityEngine.Shader::PropertyToID_Injected", NextId);
        string[] names = { "_TimeX", "_Fade", "_ScreenResolution", "_Intensity", "_Distortion", "_BlurDirection" };
        int[] ids = { ShaderPropertyIds.TimeX, ShaderPropertyIds.Fade, ShaderPropertyIds.ScreenResolution,
            ShaderPropertyIds.Intensity, ShaderPropertyIds.Distortion, ShaderPropertyIds.BlurDirection };
        var strings = new Dictionary<string,int>(StringComparer.Ordinal);
        var integers = new Dictionary<int,int>();
        for (int i = 0; i < names.Length; i++) strings.Add(names[i], i);
        for (int i = 0; i < ids.Length; i++) integers.Add(ids[i], i);
        Bench<int[]>("Filter property lookup ×600k", fast =>
        {
            int[] results = new int[600000];
            return () =>
            {
                for (int i = 0; i < results.Length; i++)
                    results[i] = fast ? integers[ids[i % ids.Length]] : strings[names[i % names.Length]];
                return results;
            };
        }, (a,b) => a.SequenceEqual(b));
    }
}
