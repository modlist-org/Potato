using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Text;
using ADOFAI;
using GDMiniJSON;
using HarmonyLib;
using Potato;
using UnityEngine;
using Change = Potato.SpeedEventAggregator.Change;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Tick = System.ValueTuple<string, double, double, float>;

static partial class Program
{
    [DllImport("__Internal")]
    static extern void mono_add_internal_call(string name, Offset callback);
    delegate int Offset();
    static readonly Offset InstanceOffset = () => 0;

    static T Shell<T>() => (T)FormatterServices.GetUninitializedObject(typeof(T));

    static void Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        mono_add_internal_call("UnityEngine.Object::GetOffsetOfInstanceIDInCPlusPlusObject", InstanceOffset);
        mono_add_internal_call("UnityEngine.Application::get_isPlaying", InstanceOffset);
        mono_add_internal_call("UnityEngine.Application::get_isEditor", InstanceOffset);
        Console.WriteLine("| Operation | Reference ms / B | Potato ms / B | CPU ratio | Parity |");
        Console.WriteLine("|---|---:|---:|---:|:---:|");
        foreach (Action test in new Action[] { JsonTests, Vfx, Decorations, Speed, Bounds, Filters, Holds, Keys, Hex,
            Chunks, Frustum, Masks, PingPong, Properties, ResetTypes, PropertyEnums, MoveTags, Parity21,
            BulkChunks, DirectIds, Safety22, Gameplay23, Rendering23, Weld23, Editor23, Library23, Scaling23,
            VirtualFixture.Seedbean, VirtualFixture.EventRoutes, VirtualFixture.Overlap, VirtualFixture.MoveTrack, DenseHits,
            VirtualFixture.EditorSeedbean, VirtualFixture.BakePages, Premixer, MixedEvents, VirtualFixture.Decorations43,
            VirtualFixture.FloorGpu45, VirtualFixture.DecoGpu45, NextTile45 })
            if (args.Length == 0 || args.Contains(test.Method.Name)) test();
    }

    static void DenseHits()
    {
        Bench<(double, double, double)[]>("3.0 StepHit / 100,000 transitions at 32,768,000 BPM", fast =>
        {
            var trace = new (double, double, double)[100000];
            return () =>
            {
                FloorSample prior = new() { NumPlanets = 2 };
                double last = 0, snapped = 0, target = MathF.PI;
                for (int i = 0; i < trace.Length; i++)
                {
                    FloorSample f = new() { NumPlanets = 2, CCW = (i & 1) != 0, AngleLength = (i % 7 + 1) * MathF.PI / 4 };
                    if (fast) VirtualGameplayStep.StepHit(snapped, (float)target, 32768, !prior.CCW, .06, prior, f,
                        ref last, out snapped, out target);
                    else VirtualFixture.StockHit(snapped, (float)target, 32768, !prior.CCW, .06, prior, f,
                        ref last, out snapped, out target);
                    trace[i] = (last, snapped, target);
                    prior = f;
                }
                return trace;
            };
        }, (a,b) => a.SequenceEqual(b) && b[b.Length - 1].Item1 > 0, true);
    }

    static void Bench<T>(string name, Func<bool, Func<T>> prepare, Func<T, T, bool> equal, bool zeroAlloc = false)
    {
        const int runs = 5;
        var ms = new[] { new double[runs], new double[runs] };
        var bytes = new[] { new long[runs], new long[runs] };
        var result = new T[2];
        for (int round = -1; round < runs; round++)
        {
            for (int side = 0; side < 2; side++)
            {
                int n = side ^ (round & 1);
                var run = prepare(n == 1);
                GC.Collect();
                GC.WaitForPendingFinalizers();
                long startBytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                result[n] = run();
                long ticks = Stopwatch.GetTimestamp() - start;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - startBytes;
                if (round < 0) continue;
                if (zeroAlloc && n == 1 && allocated != 0) throw new Exception($"{name}: allocated {allocated} B");
                ms[n][round] = ticks * 1000d / Stopwatch.Frequency;
                bytes[n][round] = allocated;
            }
            if (!equal(result[0], result[1])) throw new Exception($"Parity FAIL: {name}, round {round}");
            Array.Clear(result, 0, 2);
        }
        foreach (var values in ms) Array.Sort(values);
        foreach (var values in bytes) Array.Sort(values);
        int mid = runs / 2;
        Console.WriteLine($"| {name} | {ms[0][mid]:F3} / {bytes[0][mid]:N0} | {ms[1][mid]:F3} / {bytes[1][mid]:N0} | {ms[0][mid] / ms[1][mid]:F2}× | PASS |");
    }

    static bool SameJson(object x, object y)
    {
        if (x?.GetType() != y?.GetType()) return false;
        if (x is Map map)
        {
            var other = (Map)y;
            return map.Keys.SequenceEqual(other.Keys) && map.All(p => SameJson(p.Value, other[p.Key]));
        }
        if (x is List<object> list)
        {
            var other = (List<object>)y;
            if (list.Count != other.Count) return false;
            for (int i = 0; i < list.Count; i++) if (!SameJson(list[i], other[i])) return false;
            return true;
        }
        return Equals(x, y);
    }

    static void JsonTests()
    {
        var normal = "{\"angleData\":[" + string.Join(",", Enumerable.Range(0, 9000).Select(i => i % 8 * 45)) +
            "],\"settings\":{\"version\":19,\"bpm\":120},\"actions\":[" +
            string.Join(",", Enumerable.Range(1, 8500).Select(i => $"{{\"floor\":{i},\"eventType\":\"Twirl\"}}")) +
            "],\"decorations\":[]}";
        Bench<object>("4.0 ordinary 9k angles / 8500 Twirls", fast => () => fast ? FastJsonParser.Parse(normal) : Json.Deserialize(normal), SameJson);
        var b = new StringBuilder("{\"angleData\":[");
        for (int i = 0; i < 20000; i++) b.Append(i == 0 ? "" : ",").Append(i % 31 == 0 ? 999 : i % 8 * 45);
        b.Append("],\"settings\":{\"version\":15,\"artist\":\"Test \\u2605\",\"song\":\"A \\\"Test\\\"\",\"bpm\":155.5,\"offset\":-8,\"showDefaultBGIfNoImage\":true,\"position\":[0,0]},\"actions\":[");
        for (int i = 0; i < 10000; i++)
        {
            if (i > 0) b.Append(',');
            b.Append("{\"floor\":").Append(i * 2 + 1).Append(i % 2 == 0 ?
                ",\"eventType\":\"MoveTrack\",\"startTile\":[0,\"ThisTile\"],\"endTile\":[1,\"ThisTile\"],\"positionOffset\":[null,0.5],\"duration\":1.25,\"ease\":\"InOutSine\"}" :
                ",\"eventType\":\"SetSpeed\",\"speedType\":\"Bpm\",\"beatsPerMinute\":165.5,\"angleOffset\":90,\"eventTag\":\"beat\"}");
        }
        string level = b.Append("],\"decorations\":[]}").ToString();
        var full = (Map)Json.Deserialize(level);
        if (((List<object>)full["angleData"]).Count != 20000 || ((List<object>)full["actions"]).Count != 10000)
            throw new Exception("Incomplete fixture");
        Bench<object>("JSON full", fast => () => fast ? FastJsonParser.Parse(level) : Json.Deserialize(level), SameJson);
        Bench<object>("JSON before actions", fast => () => fast ? FastJsonParser.ParsePartially(level, "actions")
            : Json.DeserializePartially(level, "actions"), SameJson);
        Bench<object>("JSON settings only", fast => () => fast ? FastJsonParser.ParseSettingsOnly(level)
            : ((Map)Json.DeserializePartially(level, "actions"))["settings"], SameJson);
        Bench<object>("B3 full chart key reuse", fast => () => FastJsonParser.Parse(level, fast), SameJson);
        string mixed = "\ufeff{\"Aa\":1,\"BB\":2,\"Aa\":3,\"\\u0041a\":4,\"a\":\"Aa\",\"aba\":1,\"aca\":2,\"" +
            new string('z', 129) + "\":\"\\u0031\"}";
        Check(SameJson(FastJsonParser.Parse(mixed, false), FastJsonParser.Parse(mixed, true)), "key collision/escape");
        string many = "{" + string.Join(",", Enumerable.Range(0,5000).Select(i => $"\"k{i}\":{i}")) + "}";
        Check(SameJson(FastJsonParser.Parse(many, false), FastJsonParser.Parse(many, true)), "key saturation");
    }

    static void Vfx()
    {
        var effects = Enumerable.Range(0, 50000).Select(_ => (ffxPlusBase)Shell<ffxFlashPlus>()).ToList();
        var victims = effects.GetRange(0, 40000);
        Bench<List<ffxPlusBase>>("VFX scrub", fast =>
        {
            var list = new List<ffxPlusBase>(effects);
            return () =>
            {
                if (fast) VfxScrubCompactor.CompactSurvivors(list, victims);
                else foreach (var fx in victims) list.Remove(fx);
                return list;
            };
        }, (a,b) => a.Count == 10000 && a.SequenceEqual(b));
    }

    static void Decorations()
    {
        var items = new scrVisualDecoration[10000];
        var ptr = AccessTools.Field(typeof(UnityEngine.Object), "m_CachedPtr");
        // Supply non-null identities for Unity's managed liveness test. No engine methods run.
        var ids = GCHandle.Alloc(Enumerable.Range(1, items.Length).ToArray(), GCHandleType.Pinned);
        try
        {
            for (int i = 0; i < items.Length; i++)
            {
                items[i] = Shell<scrVisualDecoration>();
                ptr.SetValue(items[i], ids.AddrOfPinnedObject() + i * sizeof(int));
            }
            var module = new DecorationBuildQuadFixModule();
            var contains = AccessTools.MethodDelegate<Func<List<scrVisualDecoration>, scrVisualDecoration, bool>>(
                AccessTools.Method(module.GetType(), "Contains"));
            Bench<List<scrVisualDecoration>>("Texture membership", fast =>
            {
                module.OnResetCaches();
                var list = new List<scrVisualDecoration>(items.Length);
                return () =>
                {
                    foreach (var item in items)
                        if (!(fast ? contains(list, item) : list.Contains(item))) list.Add(item);
                    return list;
                };
            }, (a,b) => a.SequenceEqual(items) && a.SequenceEqual(b));
            module.OnResetCaches();
            var version = AccessTools.FieldRefAccess<List<scrDecoration>, int>("_version");
            Bench<HashSet<scrVisualDecoration>>("Mask tag suffix", fast =>
            {
                var group = new List<scrDecoration>(items.Length);
                var queued = new HashSet<scrVisualDecoration>();
                var cursors = new Dictionary<string,MaskTagBulkTracker.Cursor<scrDecoration>>();
                return () =>
                {
                    foreach (var item in items)
                    {
                        group.Add(item);
                        int start = fast ? MaskTagBulkTracker.Advance(cursors, "mask", group, version(group)) : 0;
                        for (int i = start; i < group.Count; i++)
                            if (group[i] is scrVisualDecoration visual) queued.Add(visual);
                    }
                    return queued;
                };
            }, (a,b) => a.SequenceEqual(items) && a.SequenceEqual(b));
        }
        finally
        {
            foreach (var item in items) if (item is not null) ptr.SetValue(item, IntPtr.Zero);
            ids.Free();
        }
    }

    static void Speed()
    {
        var events = new List<Change>();
        for (int i = 0; i < 500; i++) events.Add(new Change((i * 17 % 500) / 2f, true, 120 + i % 60));
        for (int i = 0; i < 500; i++) events.Add(new Change(i / 2f, i % 7 == 0, i % 7 == 0 ? 150 : 1.125f));
        Bench<(float,float)>("Speed events", fast => () =>
        {
            const float bpm = 120, arc = 270;
            if (fast)
            {
                if (!SpeedEventAggregator.TryAggregate(events, bpm, 1, arc, out var effective, out var outgoing))
                    throw new Exception("Aggregator rejected input");
                return (effective, outgoing);
            }
            var source = events.ConvertAll(e => e.Offset).Distinct();
            if (source.Count() == 0) return (1,1);
            var sorted = source.ToList();
            sorted.Sort();
            float seconds = sorted[0] / 180f * (60f / bpm), speed = 1;
            bool adjusted = false;
            foreach (float offset in sorted)
            {
                var last = events.FindLast(e => e.Offset == offset);
                float next = sorted.Find(o => o > offset);
                if (next == 0) next = arc;
                float rate = last.Value;
                if (!last.IsBpm)
                {
                    rate = bpm * speed;
                    foreach (var e in events.FindAll(e => e.Offset == offset))
                        rate = e.IsBpm ? e.Value : rate * e.Value;
                }
                seconds += (next - offset) / 180f * (60f / rate);
                adjusted |= offset > 0 && offset <= arc;
                speed = rate / bpm;
            }
            return (adjusted ? 60f / seconds * (arc / 180f) / bpm : speed, speed);
        }, (a,b) => a == b);
    }

    static void Bounds()
    {
        var size = new Vector2(1.5f, 1f);
        foreach (bool dense in new[] { false, true })
        {
            var targets = Enumerable.Range(0, 1000).Select(i => new Vector2(dense ? 0 : i % 20 * 4, i % 8 / 40f)).ToArray();
            var masks = Enumerable.Range(0, 100).Select(i => new Vector2(dense ? 0 : i % 20 * 4, i % 9 / 40f)).ToArray();
            Bench<bool[]>(dense ? "OBB dense" : "OBB sparse", fast =>
            {
                var hits = new bool[100000];
                return () =>
                {
                    int k = 0;
                    for (int i = 0; i < targets.Length; i++)
                    {
                        var target = fast ? FastObbCollision.Prepare(targets[i], size, i % 360) : default;
                        for (int j = 0; j < masks.Length; j++)
                            hits[k++] = fast ? FastObbCollision.CheckTouched(target, FastObbCollision.Prepare(masks[j], size, j * 3))
                                : OBBCollision.CheckTouched(targets[i], size, i % 360, masks[j], size, j * 3);
                    }
                    return hits;
                };
            }, (a,b) => a.Count(x => x) == (dense ? 100000 : 5000) && a.SequenceEqual(b));
        }
    }

    static void Filters()
    {
        var field = typeof(CameraFilterPack_Glow_Glow).GetField("Amount");
        var setter = CompiledFilterFieldCache.GetSetter<float>(field);
        foreach (bool lookup in new[] { false, true })
            Bench<float[]>(lookup ? "Filter incl. lookup" : "Filter typed setter", fast =>
            {
                var target = Shell<CameraFilterPack_Glow_Glow>();
                var writes = new float[100000];
                return () =>
                {
                    for (int i = 0; i < writes.Length; i++)
                    {
                        if (!fast) field.SetValue(target, (float)i);
                        else if (lookup) CompiledFilterFieldCache.Set(field, target, (float)i);
                        else setter(target, i);
                        writes[i] = target.Amount;
                    }
                    return writes;
                };
            }, (a,b) => a.SequenceEqual(b));
    }

    static void Holds()
    {
        Bench<List<Tick>>("Reverse hold schedule", fast =>
        {
            var ticks = new List<Tick>(10001) { ("start", 0, -1, 1) };
            return () =>
            {
                int index = ticks.Count;
                for (int i = 10000; i > 0; i--)
                {
                    Tick tick = ("mid", i * 0.01, -1, 1);
                    if (fast) ticks.Add(tick);
                    else ticks.Insert(index, tick);
                }
                if (fast) ReverseHoldScheduleHelper.ReverseAppended(ticks, index);
                return ticks;
            };
        }, (a,b) => a.SequenceEqual(b));
    }

    static void Keys()
    {
        Bench<Dictionary<int,float>[]>("Down-key expiry", fast =>
        {
            var scratch = new List<int>(64);
            var passes = Enumerable.Range(0, 5000).Select(_ => Enumerable.Range(0, 64).ToDictionary(i => i, i => i / 64f)).ToArray();
            return () =>
            {
                foreach (var times in passes)
                {
                    if (fast) DownKeysExpiryHelper.Expire(times, 1, scratch);
                    else for (int i = times.Count - 1; i >= 0; i--)
                    {
                        var pair = times.ElementAt(i);
                        if (1 - pair.Value >= 0.5f) times.Remove(pair.Key);
                    }
                }
                return passes;
            };
        }, (a,b) => a.Zip(b, (x,y) => x.Count == 31 && x.SequenceEqual(y)).All(x => x));
    }

    static void Hex()
    {
        var input = Enumerable.Range(0, 100000).Select(i => ((uint)i * 12347).ToString(i % 2 == 0 ? "X8" : "x6")).ToArray();
        new[] { null, "", "FFF", "0f10Ae", "BadHex", " abcde", "aabbccZ", "aabbcczz", "aabbccdd00" }.CopyTo(input, 0);
        Bench<(bool, Color)[]>("Hex colors", fast =>
        {
            var parsed = new (bool, Color)[input.Length];
            return () =>
            {
                for (int i = 0; i < input.Length; i++)
                {
                    bool ok = fast ? HexColorFastParser.FastTryHexToColor(input[i], out var color)
                        : RDUtils.TryHexToColor(input[i], out color);
                    parsed[i] = (ok, color);
                }
                return parsed;
            };
        }, (a,b) => a.SequenceEqual(b));
    }
}
