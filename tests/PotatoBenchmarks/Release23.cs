using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using ADOFAI;
using HarmonyLib;
using Potato;
using UnityEngine;
using Cls = Potato.ClsAndScalingOptModule;
using Deco = Potato.DecorationRuntimeFastPathModule;
using Editor = Potato.EditorSnapshotAndBatchModule;
using Teardown = Potato.FilterReflectionAndBlitFixModule;
using Hold = Potato.HoldRendererDirtyCacheModule;
using Prep = Potato.PrepVfxAndEventsFastModule;

static partial class Program
{
    static void Gameplay23()
    {
        var tags = Enumerable.Range(0, 4096).Select(i => $"t{i % 1024} t{(i + 33) % 1024}").ToList();
        tags[0] = null;
        tags[1] = "";
        tags[2] = " t2  t2 ";
        var queries = Enumerable.Range(0, 126).Select(i => $"t{i}").Concat(new[] { "", "missing" }).ToArray();
        Bench<List<(int,int)>>("Input tags 128 × 4096", fast => () =>
        {
            var result = new List<(int,int)>();
            var index = fast ? Prep.IndexTags(tags, s => s) : null;
            for (int q = 0; q < queries.Length; q++)
            {
                if (fast)
                {
                    if (index.TryGetValue(queries[q], out var rows))
                        foreach (int i in rows) result.Add((q,i));
                }
                else for (int i = 0; i < tags.Count; i++)
                    if (!string.IsNullOrEmpty(tags[i]) && tags[i].Split(" ").Contains(queries[q])) result.Add((q,i));
            }
            return result;
        }, (a,b) => a.Count > 0 && a.SequenceEqual(b));

        var dummies = Enumerable.Range(0, 8192).Select(i => (id:i, parent:i % 512)).ToList();
        Bench<List<(int,int)>>("Landing parents 513 × 8192", fast => () =>
        {
            var index = fast ? BeatAndFloorFastPathModule.IndexParents(dummies, d => d.parent) : null;
            var result = new List<(int,int)>(dummies.Count);
            for (int floor = 0; floor <= 512; floor++)
            {
                if (!fast) result.AddRange(dummies.FindAll(d => d.parent == floor));
                else if (index.TryGetValue(floor, out var group)) result.AddRange(group);
            }
            return result;
        }, (a,b) => a.Count == dummies.Count && a.SequenceEqual(b));

        var added = Enumerable.Range(0, 4096).Select(i => i * 2).ToList();
        Bench<bool[]>("Filter teardown 8192 × 4096", fast =>
        {
            var hits = new bool[8192];
            return () =>
            {
                var index = default(Teardown.Membership<int>);
                try
                {
                    for (int i = 0; i < hits.Length; i++)
                        hits[i] = fast ? Teardown.ContainsAdded(added, i, ref index) : added.Contains(i);
                }
                finally { index.Dispose(); }
                return hits;
            };
        }, (a,b) => a.Count(x => x) == added.Count && a.SequenceEqual(b));
        var membership = default(Teardown.Membership<int>);
        try
        {
            Check(Teardown.ContainsAdded(added, 0, ref membership), "Initial membership");
            added[0] = 1;
            Check(!Teardown.ContainsAdded(added, 0, ref membership) && Teardown.ContainsAdded(added, 1, ref membership),
                "In-place filter list change");
        }
        finally { membership.Dispose(); }

        var effects = Enumerable.Range(0, 16384).Select(i =>
        {
            var fx = Shell<ffxFlashPlus>();
            fx.floor = Shell<scrFloor>();
            fx.floor.seqID = i % 8 / 2;
            fx.startEffectOffset = i % 2;
            fx.startTime = i / 8 + fx.startEffectOffset;
            return (ffxPlusBase)fx;
        }).ToList();
        List<ffxPlusBase> Sorted() => effects.OrderBy(x => x.startTime - x.startEffectOffset).ThenBy(x => x.floor.seqID).ToList();
        bool SameOrder(List<ffxPlusBase> a, List<ffxPlusBase> b) =>
            b != effects && a.Count == b.Count && a.Zip(b, ReferenceEquals).All(same => same);
        Bench<List<ffxPlusBase>>("Already sorted VFX ×16384", fast => () => fast ? Prep.SortEffects(effects) : Sorted(), SameOrder);
        effects.Reverse();
        effects[10].startTime = double.NaN;
        Check(SameOrder(Sorted(), Prep.SortEffects(effects)), "Unsorted effects, NaN and stable ties");
    }

    static void Rendering23()
    {
        var vertices = AccessTools.FieldRefAccess<Hold.Topology,Vector3[]>("vertices");
        var uv = AccessTools.FieldRefAccess<Hold.Topology,Vector2[]>("uv");
        var uv2 = AccessTools.FieldRefAccess<Hold.Topology,Vector2[]>("uv2");
        var triangles = AccessTools.FieldRefAccess<Hold.Topology,int[]>("triangles");
        Bench<(Vector3[],Vector2[],Vector2[],int[])[]>("Hold topology 1000 / 10 sizes", fast =>
        {
            new Hold().OnResetCaches();
            var meshes = new (Vector3[],Vector2[],Vector2[],int[])[1000];
            return () =>
            {
                for (int h = 0; h < meshes.Length; h++)
                {
                    int n = h % 10 * 25;
                    if (fast)
                    {
                        var m = Hold.GetTopology(n);
                        meshes[h] = (vertices(m), uv(m), uv2(m), triangles(m));
                        continue;
                    }
                    int count = 2 + 2 * n;
                    var tex = new Vector2[count];
                    var ids = new Vector2[count];
                    var indices = new int[6 * n];
                    for (int i = 0; i <= n; i++)
                    {
                        tex[i * 2] = new Vector2(0, i / 100f);
                        tex[i * 2 + 1] = new Vector2(1, i / 100f);
                    }
                    for (int i = 0; i < count; i++) ids[i].x = i;
                    for (int i = 0; i < n; i++)
                    {
                        indices[6*i] = 2*i;
                        indices[6*i+1] = 2*i+1;
                        indices[6*i+2] = 2*i+2;
                        indices[6*i+3] = 2*i+2;
                        indices[6*i+4] = 2*i+1;
                        indices[6*i+5] = 2*i+3;
                    }
                    meshes[h] = (new Vector3[count], tex, ids, indices);
                }
                return meshes;
            };
        }, (a,b) => b.Select(x => x.Item1).Distinct().Count() == 10 &&
            a.Zip(b, (x,y) => x.Item1.SequenceEqual(y.Item1) && x.Item2.SequenceEqual(y.Item2) &&
                x.Item3.SequenceEqual(y.Item3) && x.Item4.SequenceEqual(y.Item4)).All(ok => ok));

        // Model the managed state after each write. No native collider, renderer or sampler calls.
        var points = Enumerable.Range(0, 40).Select(i => new Vector2(i, -i)).ToArray();
        Bench<(List<Vector2>,int)>("Polygon path model ×1200", fast =>
        {
            var path = new List<Vector2>(points.Length);
            return () =>
            {
                int writes = 0;
                for (int i = 0; i < 1200; i++)
                {
                    if (i == 600) path[0] = Vector2.one;
                    if (fast && Deco.SamePolygon(points, path)) continue;
                    path.Clear();
                    path.AddRange(points);
                    writes++;
                }
                return (path, writes);
            };
        }, (a,b) => a.Item2 == 1200 && b.Item2 == 2 && a.Item1.SequenceEqual(b.Item1));

        var p = Shell<PlanetRenderer>();
        p.sprite = Shell<PlanetSprite>();
        p.sprite.meshRenderer = Shell<SpriteRenderer>();
        p.ring = Shell<LineRenderer>();
        p.coreParticles = Shell<ParticleSystem>();
        p.tailParticles = Shell<ParticleSystem>();
        p.sparks = Shell<ParticleSystem>();
        var glow = new[] { Shell<SpriteRenderer>(), Shell<SpriteRenderer>() };
        var particles = Enumerable.Range(0, 3).Select(_ => Shell<ParticleSystemRenderer>()).ToArray();
        Bench<Renderer[][]>("Appearance array model ×10000", fast =>
        {
            var output = new Renderer[10000][];
            return () =>
            {
                Renderer[] cached = null;
                for (int i = 0; i < output.Length; i++)
                {
                    p.glow = glow[i / 5000];
                    if (!fast || !Deco.SameAppearance(p, p.sprite, p.coreParticles, p.tailParticles, p.sparks, cached))
                        cached = new Renderer[] { p.sprite.meshRenderer, particles[0], particles[1], particles[2], p.ring, p.glow };
                    output[i] = cached;
                }
                return output;
            };
        }, (a,b) => b.Distinct().Count() == 2 && a.Zip(b, (x,y) => x.Zip(y, ReferenceEquals).All(ok => ok)).All(ok => ok));

        var textures = new[] { new object(), new object() };
        Bench<((object,TextureWrapMode,TextureWrapMode)[],int)>("Texture wrap model ×10000", fast =>
        {
            var states = new (object,TextureWrapMode,TextureWrapMode)[10000];
            return () =>
            {
                (object,TextureWrapMode,TextureWrapMode) last = default, applied = default;
                int writes = 0;
                for (int i = 0; i < states.Length; i++)
                {
                    var texture = textures[i / 5000];
                    var u = (TextureWrapMode)(i / 2000 % 2);
                    var v = (TextureWrapMode)(i / 3000 % 2);
                    if (!fast || Deco.WrapChanged(ref last, texture, u, v))
                    {
                        applied = (texture, u, v);
                        writes++;
                    }
                    states[i] = applied;
                }
                return (states, writes);
            };
        }, (a,b) => a.Item2 == 10000 && b.Item2 == 8 && a.Item1.SequenceEqual(b.Item1));
    }

    static void Weld23()
    {
        var stock = AccessTools.MethodDelegate<Action<List<Vector2>,List<int>,List<Vector2>,int,int>>(
            AccessTools.DeclaredMethod(typeof(FloorMesh), "WeldConnectionsForVertices"), Shell<FloorMesh>());
        foreach (int n in new[] { 40, 256 })
        {
            var polygon = Enumerable.Range(0, n).Select(i => new Vector2(i, -i)).ToList();
            Bench<(List<int>,List<Vector2>)[]>($"FloorMesh weld {n}pt ×128", fast =>
            {
                var cases = Enumerable.Range(0, 128).Select(_ => (Enumerable.Range(0, n).ToList(), new List<Vector2>(polygon))).ToArray();
                return () =>
                {
                    foreach (var (connections,inset) in cases)
                        if (fast) Check(Editor.TryWeld(polygon, connections, inset, 3, n - 6), "Weld rejected");
                        else stock(polygon, connections, inset, 3, n - 6);
                    return cases;
                };
            }, (a,b) => a.Zip(b, (x,y) => x.Item1.SequenceEqual(y.Item1) && x.Item2.SequenceEqual(y.Item2)).All(ok => ok));
            var prior = Enumerable.Range(0, n).ToList();
            var copy = new List<Vector2>(polygon);
            prior[1] = 0;
            Check(!Editor.TryWeld(polygon, prior, copy, 2, 3) && copy.SequenceEqual(polygon), "Previously welded fallback");
        }
    }

    static LevelEvent Event23(int floor, LevelEventType type)
    {
        var e = Shell<LevelEvent>();
        e.floor = floor;
        e.eventType = type;
        return e;
    }

    static void Editor23()
    {
        var events = Enumerable.Range(0, 8192).Select(i => Event23(i * 71 % 2048, LevelEventType.Flash)).ToList();
        const LevelEventType color = LevelEventType.ColorTrack;
        events.Add(Event23(5, color));
        events.Add(Event23(5, color));
        events.Add(Event23(1025, color));
        Bench<(LevelEvent,bool)>("Sparse paste 1024 × 8195", fast => () =>
        {
            if (fast) return (Editor.FindPredecessor(events, 1024, color, out var next), next);
            for (int i = 1024; i > 0; i--)
            {
                var matches = events.FindAll(e => e.floor == i && e.eventType == color);
                if (matches.Any()) return (matches[0], events.FindAll(e => e.floor == 1025 && e.eventType == color).Any());
            }
            return (null, false);
        }, (a,b) => a.Item2 && ReferenceEquals(a.Item1, events[8192]) && a == b);

        var floors = Enumerable.Range(0, 512).Select(i => i * 3).Reverse().Concat(new[] { 3, 2049 }).ToArray();
        Bench<List<LevelEvent>>("Copy floor buckets ×514", fast => () =>
        {
            var buckets = fast ? Editor.BucketEvents(events, new HashSet<int>(floors)) : null;
            var output = new List<LevelEvent>();
            foreach (int floor in floors)
                if (!fast) output.AddRange(events.FindAll(e => e.floor == floor));
                else if (buckets.TryGetValue(floor, out var group)) output.AddRange(group);
            return output;
        }, (a,b) => a.Count > 0 && a.SequenceEqual(b));

        var source = new List<LevelEvent>(events) { events[3] };
        var selected = source.Skip(4096).Reverse().Concat(new[] { Event23(-1, color), events[3] }).ToArray();
        Bench<List<LevelEvent>>("Copy decoration order ×4102", fast => () =>
        {
            var first = fast ? Editor.FirstIndices(source) : null;
            return selected.OrderBy(e => !fast ? source.IndexOf(e) : first.TryGetValue(e, out int i) ? i : -1).ToList();
        }, (a,b) => a[0].floor == -1 && a.SequenceEqual(b));

        // Preserve distinct identities across the two independently mutated fixtures.
        Bench<(List<LevelEvent>,List<LevelEvent>,List<LevelEvent>)>("Bulk delete 512 floors", fast =>
        {
            var actions = Enumerable.Range(0, 8192).Select(i => Event23(i * 71 % 2048, (LevelEventType)i)).ToList();
            var decorations = Enumerable.Range(0, 2048).Select(i => Event23(i, (LevelEventType)i)).ToList();
            var removed = new List<LevelEvent>();
            return () =>
            {
                const int first = 384, last = 895;
                if (fast) Editor.CompactRange(actions, decorations, first, last, removed.Add);
                else for (int i = first; i <= last; i++)
                {
                    removed.AddRange(actions.FindAll(e => e.floor == first));
                    actions.RemoveAll(e => e.floor == first);
                    foreach (var e in actions) if (e.floor > first) e.floor--;
                    foreach (var e in decorations) if (e.floor > first) e.floor--;
                }
                return (actions, decorations, removed);
            };
        }, (a,b) => a.Item3.Count == 2048 && SameEvents(a.Item1,b.Item1) &&
            SameEvents(a.Item2,b.Item2) && SameEvents(a.Item3,b.Item3));
        static bool SameEvents(List<LevelEvent> a, List<LevelEvent> b) =>
            a.Count == b.Count && a.Zip(b, (x,y) => x.floor == y.floor && x.eventType == y.eventType).All(ok => ok);

        var clipboard = Enumerable.Range(0, 512).Select(i => (object)new scnEditor.FloorData("RULD"[i % 4], i % 4 * 90, null, null)).ToList();
        foreach (bool legacy in new[] { false, true })
            Bench<LevelData>(legacy ? "Insert 512 characters" : "Insert 512 angles", fast =>
            {
                var data = Shell<LevelData>();
                data.isOldLevel = legacy;
                data.pathData = new string('R', 16384);
                data.angleData = new List<float>(new float[16384]);
                return () =>
                {
                    if (fast) Editor.InsertPath(data, 128, clipboard);
                    else for (int i = 0; i < clipboard.Count; i++)
                    {
                        var floor = (scnEditor.FloorData)clipboard[i];
                        if (legacy) data.pathData = data.pathData.Insert(128 + i, floor.stringDirection.ToString());
                        else data.angleData.Insert(128 + i, floor.floatDirection);
                    }
                    return data;
                };
            }, (a,b) => a.pathData == b.pathData && a.angleData.SequenceEqual(b.angleData));

        for (int i = 0; i < 1024; i++) events.Add(Event23(i % 512, LevelEventType.Pause));
        var roams = Enumerable.Range(0, 1024).Select(i => Event23(i, LevelEventType.FreeRoam)).ToArray();
        Bench<LevelEvent[]>("v9–16 FreeRoam Pause ×1024", fast => () =>
        {
            var result = new LevelEvent[roams.Length];
            var first = fast ? new Dictionary<int,LevelEvent>() : null;
            if (fast) foreach (var e in events) FastJsonAndDecodeModule.IndexPause(first, e);
            for (int i = 0; i < roams.Length; i++)
            {
                var roam = roams[i];
                if (fast) first.TryGetValue(roam.floor, out result[i]);
                else result[i] = events.FirstOrDefault(e => e.floor == roam.floor && e.eventType == LevelEventType.Pause);
            }
            return result;
        }, (a,b) => a.Count(e => e != null) == 512 && a.SequenceEqual(b));
    }

    static void Library23()
    {
        var keys = Enumerable.Range(0, 4096).Select(i => $"level-{i:D5}").ToList();
        var lines = keys.Where((_,i) => i % 2 == 0).Concat(new[] { keys[0], "LEVEL-00001", "" }).ToArray();
        Bench<bool[]>("CLS saved keys ×4096", fast => () =>
        {
            var saved = fast ? Cls.SavedKeys(lines) : null;
            var result = new bool[keys.Count];
            for (int i = 0; i < result.Length; i++)
                result[i] = fast ? saved.Contains(keys[i]) : lines.Contains(keys[i]);
            return result;
        }, (a,b) => a.Count(x => x) == 2048 && a.SequenceEqual(b));

        var fields = Enumerable.Range(0, 4096).Select(i => i % 2 == 0 ?
            $"<color=red>Track {i}</color><b> ☆</b>" : $"Artist {i}").ToArray();
        new[] { "", "a<<b>c>d<", "<>", "x\n<size=2>音</size>", "<a<b<c>><" }.CopyTo(fields, 0);
        Bench<string[]>("CLS strip tags ×4096", fast => () =>
            Array.ConvertAll(fields, s => fast ? Cls.RemoveRichTags(s) : RDUtils.RemoveRichTags(s)),
            (a,b) => a.SequenceEqual(b));
        var cache = new Cls.SearchCache();
        foreach (var field in fields) cache.Normalize(field);
        Bench<string[]>("CLS warm search fields ×4096", fast => () =>
            Array.ConvertAll(fields, s => fast ? cache.Normalize(s) : RDUtils.RemoveRichTags(s).ToLower()),
            (a,b) => a.SequenceEqual(b));

        keys.Add(keys[17]);
        var probes = keys.AsEnumerable().Reverse().Concat(new[] { "missing" }).ToArray();
        Bench<int[]>("CLS selection ×4098", fast => () =>
        {
            var index = fast ? Cls.IndexKeys(keys) : null;
            return Array.ConvertAll(probes, key => !fast ? keys.IndexOf(key) : index.TryGetValue(key, out int i) ? i : -1);
        }, (a,b) => a[0] == 17 && a[a.Length - 1] == -1 && a.SequenceEqual(b));

        var stock = AccessTools.MethodDelegate<Func<char,bool>>(AccessTools.DeclaredMethod(typeof(RDString), "CharIsCJKPunctuation"));
        Bench<bool[]>("CJK punctuation ×65536", fast =>
        {
            var result = new bool[65536];
            return () =>
            {
                for (int i = 0; i < result.Length; i++)
                    result[i] = fast ? Cls.IsCjkPunctuation((char)i) : stock((char)i);
                return result;
            };
        }, (a,b) => a.Count(x => x) == 12 && a.SequenceEqual(b), zeroAlloc:true);
    }

    static void Scaling23()
    {
        const int width = 257, height = 193, size = 128;
        var input = Enumerable.Range(0, width * height).Select(i =>
            new Color(i % 255 / 255f, i % 47 / 47f, i % 7 / 7f, i % 131 / 131f)).ToArray();
        foreach (bool linear in new[] { true, false })
            Bench<Color[]>(linear ? "Bilinear 257×193 → 128²" : "Point 257×193 → 128²", fast =>
            {
                var dst = new Color[size * size];
                var scale = new TextureScale();
                void Set(string name, object value) => AccessTools.Field(typeof(TextureScale), name).SetValue(scale, value);
                Set("texColors", input);
                Set("newColors", dst);
                Set("w", width);
                Set("w2", size);
                Set("ratioX", linear ? 1f / ((float)size / (width - 1)) : (float)width / size);
                Set("ratioY", linear ? 1f / ((float)size / (height - 1)) : (float)height / size);
                return () =>
                {
                    if (fast) Cls.ScalePixels(input, width, height, dst, size, size, linear);
                    else
                    {
                        // Use the game's pixel routines with four stripes. Join removes the stock 1 ms polling delay.
                        ParameterizedThreadStart run = linear ? scale.BilinearScale : scale.PointScale;
                        var threads = new Thread[3];
                        for (int i = 0; i < threads.Length; i++)
                        {
                            threads[i] = new Thread(run);
                            threads[i].Start(new TextureScale.ThreadData(i * size / 4, (i + 1) * size / 4));
                        }
                        run(new TextureScale.ThreadData(3 * size / 4, size));
                        foreach (var thread in threads) thread.Join();
                    }
                    return dst;
                };
            }, (a,b) => a.SequenceEqual(b));
    }
}
