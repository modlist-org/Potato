using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using ADOFAI;
using HarmonyLib;
using Potato;
using UnityEngine;
using static Potato.FastJsonAndDecodeModule;

static partial class Program
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    static void ResetTypes()
    {
        const string suffix = ", Assembly-CSharp-firstpass";
        string[] names = { "CameraFilterPack_Color_Invert", "CameraFilterPack_Color_GrayScale" };
        foreach (var name in names.Concat(new[] { null, "Missing" }))
            Check(CompiledFilterFieldCache.Resolve(name) == Type.GetType(name + suffix), "filter lookup");
        Bench<Type[]>("B1 reset types ×10k", fast =>
        {
            var results = new Type[10000];
            return () =>
            {
                for (int i = 0; i < results.Length; i++)
                    results[i] = fast ? CompiledFilterFieldCache.Resolve(names[i & 1]) : Type.GetType(names[i & 1] + suffix);
                return results;
            };
        }, (a,b) => a[0] != null && a[1] != null && a.SequenceEqual(b), true);
    }

    static void PropertyEnums()
    {
        var type = typeof(TrackStyle);
        string[] names = { "Basic", "Neon", "Minimal", "NeonLight" };
        EnterDecode(out var prior);
        try
        {
            foreach (string name in Enum.GetNames(type))
            {
                object expected = Enum.Parse(type, name);
                Check(expected.Equals(ParseProperty(type, name)) && expected.Equals(BoxProperty(type, (int)expected)), name);
            }
            foreach (string name in new[] { null, "", "neon", "unknown", "999999999999999" })
            {
                static Type Failure(Func<object> run)
                {
                    try { run(); return null; } catch (Exception e) { return e.GetType(); }
                }
                Check(Failure(() => ParseProperty(type, name)) == Failure(() => Enum.Parse(type, name)), "enum exception");
            }
            foreach (Type excluded in new[] { typeof(LevelEventType), typeof(DayOfWeek) })
                Check(!ReferenceEquals(BoxProperty(excluded, 0), BoxProperty(excluded, 0)), "excluded enum");
            object outer = ParseProperty(type, names[0]);
            EnterDecode(out var parent);
            try
            {
                Check(!ReferenceEquals(outer, ParseProperty(type, names[0])), "nested decode");
                for (int i = 0; i < 5000; i++) Check((int)BoxProperty(type, i) == i, "enum saturation");
                Check(!ReferenceEquals(BoxProperty(type, 4999), BoxProperty(type, 4999)), "enum cap");
            }
            finally { LeaveDecode(parent); }
            Check(ReferenceEquals(outer, ParseProperty(type, names[0])), "restore scope");
            foreach (bool parse in new[] { true, false })
                Bench<object[]>(parse ? "B2 parse ×100k" : "B2 ToObject ×100k", fast =>
                {
                    var result = new object[100000];
                    return () =>
                    {
                        for (int i = 0; i < result.Length; i++)
                        {
                            int j = i & 3;
                            result[i] = parse ? (fast ? ParseProperty(type, names[j]) : Enum.Parse(type, names[j]))
                                : (fast ? BoxProperty(type, j) : Enum.ToObject(type, j));
                        }
                        return result;
                    };
                }, (a,b) => a.SequenceEqual(b), true);
        }
        finally { LeaveDecode(prior); }
        Check(!ReferenceEquals(BoxProperty(type, 1), BoxProperty(type, 1)), "decode leak");
    }

    static void MoveTags()
    {
        var manager = Shell<scrDecorationManager>();
        var tags = Enumerable.Range(0,10).Select(i => "tag" + i).ToList();
        var items = Enumerable.Range(0, 1250).Select(_ => (scrDecoration)Shell<scrVisualDecoration>()).ToArray();
        var ptr = AccessTools.Field(typeof(UnityEngine.Object), "m_CachedPtr");
        var ids = GCHandle.Alloc(Enumerable.Range(1, items.Length).ToArray(), GCHandleType.Pinned);
        try
        {
            for (int i = 0; i < items.Length; i++) ptr.SetValue(items[i], ids.AddrOfPinnedObject() + i * sizeof(int));
            manager.taggedDecorations = tags.ToDictionary(t => t,
                t => Enumerable.Range(0, 500).Select(i => items[(tags.IndexOf(t)*157 + i) % items.Length]).ToList());
            IEnumerable<scrDecoration> Lookup(bool fast) => fast
                ? DecorationRuntimeFastPathModule.OrderedTags(manager, tags) : manager.GetTaggedDecorations(tags);
            tags.Add("missing");
            tags.Add(tags[0]);
            Check(Lookup(true).SequenceEqual(Lookup(false)), "ordered tag union");
            using (var outer = Lookup(true).GetEnumerator())
            {
                Check(outer.MoveNext() && Lookup(true).SequenceEqual(Lookup(false)), "nested tag iterator");
                manager.taggedDecorations[tags[0]].Add(items[0]);
                try { outer.MoveNext(); throw new Exception("list mutation not detected"); }
                catch (InvalidOperationException) { }
                manager.taggedDecorations[tags[0]].RemoveAt(500);
            }
            tags.RemoveRange(10, 2);
            Bench<int>("B6 moves 1k × 10 × 500", fast => () =>
            {
                int total = 0;
                for (int i = 0; i < 1000; i++)
                    foreach (var item in Lookup(fast)) total++;
                return total;
            }, (a,b) => a == items.Length * 1000 && a == b);
        }
        finally
        {
            foreach (var item in items) ptr.SetValue(item, IntPtr.Zero);
            ids.Free();
        }
    }

    [DllImport("__Internal")]
    static extern void mono_add_internal_call(string name, CreateText callback);
    delegate IntPtr CreateText();
    static readonly CreateText NewText = () => IntPtr.Zero;
    [DllImport("__Internal")]
    static extern void mono_add_internal_call(string name, DestroyText callback);
    delegate void DestroyText(IntPtr pointer);
    static readonly DestroyText FreeText = _ => { };
    static void Parity21()
    {
        var texture = Shell<Texture2D>();
        foreach (LoadResult value in Enum.GetValues(typeof(LoadResult)))
        {
            var status = value;
            Check(GuardSprite(null, ref status) is null && status ==
                (value == LoadResult.Successful ? LoadResult.Error : value), "broken sprite");
            status = value;
            Check(ReferenceEquals(GuardSprite(texture, ref status), texture) && status == value, "repaired sprite");
        }
        mono_add_internal_call("UnityEngine.TextGenerator::Internal_Create", NewText);
        mono_add_internal_call("UnityEngine.TextGenerator::Internal_Destroy", FreeText);
        var runtime = typeof(DecorationRuntimeFastPathModule);
        AccessTools.Field(typeof(LevelLifecycle), "mainThread").SetValue(null, Environment.CurrentManagedThreadId);
        AccessTools.Method(runtime, "CheckOwners").Invoke(null, null);
        void Begin() => AccessTools.Method(runtime, "BeginMeasure").Invoke(null, new object[] { false });
        void End() => AccessTools.Method(runtime, "EndMeasure").Invoke(null, new object[] { true });
        TextGenerator Acquire()
        {
            var generator = (TextGenerator)AccessTools.Method(runtime, "Acquire").Invoke(null, null);
            GC.SuppressFinalize(generator);
            return generator;
        }
        Begin();
        var outer = Acquire();
        var valid = AccessTools.Field(typeof(TextGenerator), "m_HasGenerated");
        valid.SetValue(outer, true);
        Begin();
        try { Check(!ReferenceEquals(Acquire(), outer), "nested text lease"); }
        finally { End(); }
        Check((bool)valid.GetValue(outer), "nested text invalidation");
        End();
        Begin();
        Check(ReferenceEquals(Acquire(), outer) && !(bool)valid.GetValue(outer), "text invalidation");
        End();
        new DecorationRuntimeFastPathModule().OnResetCaches();
        Begin();
        Check(!ReferenceEquals(Acquire(), outer), "text reset");
        End();
        Console.WriteLine("A1 text nested lease, invalidation, reset (native constructor stub); B5 sprite statuses and repair PASS");

        PotatoStats.ResetSampling();
        long now = 0, ms = Stopwatch.Frequency / 1000;
        PotatoStats.SampleTile(now, 0, 42);
        PotatoStats.SampleTile(now += 32 * ms, 0, 42);
        Check(PotatoStats.Tiles.Count == 0, "hitch threshold");
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100000; i++)
            PotatoStats.SampleTile(now += (33 + i % 1024) * ms, i, 42);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Check(bytes == 0 && PotatoStats.Tiles.Count == 1025 && PotatoStats.Tiles[-1].Count == 100000-1024 &&
            PotatoStats.Tiles[0].Sum == 33 * ms, "hitch capacity/alloc " + bytes);
        var worst = (IEnumerable<KeyValuePair<int,PotatoStats.Hitch>>)AccessTools.Method(typeof(PotatoStats), "WorstFive").Invoke(null, null);
        Check(worst.Select(p => p.Key).SequenceEqual(new[] {1023,1022,1021,1020,1019}), "hitch ranking");
        PotatoStats.BreakInterval();
        PotatoStats.SampleTile(now += 90 * ms, 1, 42);
        Check(PotatoStats.Tiles[1].Count == 1, "pause boundary");
        PotatoStats.SampleTile(now += 90 * ms, 1, 43);
        Check(PotatoStats.Tiles.Count == 0, "level boundary");
        Console.WriteLine($"B8 100,000 samples: {bytes} B; 1,024 tiles + overflow, threshold, worst five, pause and level reset PASS");
        PreparationChecks();
    }

    sealed class Observer : ADOBase
    {
        public int Count;
        public override void OnBeat() => Count++;
    }

    static void PreparationChecks()
    {
        var ptr = AccessTools.Field(typeof(UnityEngine.Object), "m_CachedPtr");
        var live = new List<UnityEngine.Object>();
        var ids = GCHandle.Alloc(Enumerable.Range(1, 32).ToArray(), GCHandleType.Pinned);
        T Make<T>() where T : UnityEngine.Object
        {
            var obj = Shell<T>();
            ptr.SetValue(obj, ids.AddrOfPinnedObject() + live.Count * sizeof(int));
            live.Add(obj);
            return obj;
        }
        try
        {
            var conductor = Make<scrConductor>();
            conductor.hitSound = HitSound.Kick;
            conductor.midspinHitSound = HitSound.None;
            conductor.playCountdownHihats = conductor.playEndingCymbal = true;
            conductor.countdownTicks = 4;
            var floor = Make<scrFloor>();
            floor.setHitsound = Make<ffxSetHitsound>();
            floor.setHitsound.hitSound = HitSound.Sizzle;
            floor.freeroam = true;
            floor.freeroamSoundOnBeat = HitSound.Shaker;
            floor.freeroamSoundOffBeat = HitSound.Sidestick;
            floor.prevfloor = Make<scrFloor>();
            floor.numPlanets = 3;
            floor.prevfloor.numPlanets = 2;
            var hold = Make<ffxSetHoldsound>();
            hold.holdMidSound = HoldMidSound.SingSing;
            var effect = Make<ffxPlaySound>();
            effect.hitSound = HitSound.SnareHouse;
            AccessTools.Field(typeof(ffxPlaySound), "useHitSound").SetValue(effect, true);
            var external = Make<ffxPlaySound>();
            external.hitSound = HitSound.FireTile;
            floor.plusEffects = new() { hold, effect, external };
            var floors = new List<scrFloor> { floor };
            var clips = AccessTools.MethodDelegate<Func<List<scrFloor>, HitSound, scrConductor, HashSet<string>>>(
                AccessTools.Method(typeof(AudioAndHitsoundOptModule), "ClipNames"));
            Check(clips(floors, (HitSound)9999, conductor).SetEquals(new[] { "sndKick", "sndHat", "sndCymbalCrash",
                "sndSizzle", "sndShaker", "sndSidestick", "sndVehiclePositive", "sndSnareHouse",
                "sndHeldbeatStartFuse", "sndHeldbeatLoopFuse", "sndHeldbeatMidFuse", "sndHeldbeatEndFuse",
                "sndHeldbeatMidSingSing" }), "built-in sounds");
            floor.holdLength = -1;
            Check(!clips(floors, HitSound.None, conductor).Any(s => s.Contains("Heldbeat")), "unneeded holds");
            var beats = typeof(BeatAndFloorFastPathModule);
            AccessTools.Method(beats, "CheckOwners").Invoke(null, null);
            var notify = AccessTools.MethodDelegate<Action<ADOBase>>(AccessTools.Method(beats, "Notify"));
            var listener = Make<Observer>();
            var vfx = Make<scrVfx>();
            AccessTools.Field(typeof(scrFloor), "vfx").SetValue(floor, vfx);
            long skipped = PotatoStats.IdleListeners;
            foreach (var item in new ADOBase[] { listener, floor, floor, listener }) notify(item);
            floor.dontChangeMySprite = true;
            vfx.overrideTileSprites = true;
            notify(floor);
            Check(listener.Count == 2 && PotatoStats.IdleListeners == skipped + 3, "idle listener order/count");
            var editor = typeof(EditorSnapshotAndBatchModule);
            var within = AccessTools.MethodDelegate<Func<Vector3,Vector2,float,bool>>(AccessTools.Method(editor, "WithinRadius"));
            float radius = scrFloor.LongDimensions.magnitude;
            for (int i = -5000; i <= 5000; i++)
            {
                var pos = new Vector3(i / 1000f, -0.01f, 200);
                if (Vector2.Distance(pos, Vector2.zero) <= radius)
                    Check(within(pos, Vector2.zero, radius + 0.25f), "pick false negative");
            }
            floor.freeroam = false;
            floor.lengthMult = floor.widthMult = 1;
            floor.entryangle = Math.PI / 2;
            floor.exitangle = 0;
            var renderer = Make<FloorMeshRenderer>();
            var mesh = Make<FloorMesh>();
            floor.floorRenderer = renderer;
            renderer.floorMesh = mesh;
            AccessTools.Field(typeof(FloorMesh), "curvaturePoints").SetValue(mesh, 40);
            AccessTools.Field(typeof(FloorMesh), "width").SetValue(mesh, scrFloor.LongDimensions.y);
            AccessTools.Field(typeof(FloorMesh), "length").SetValue(mesh, scrFloor.LongDimensions.x);
            var fx = Make<ffxRecolorFloorPlus>();
            fx.usedStyle = true;
            fx.style = TrackStyle.Neon;
            floor.plusEffects = new() { fx };
            System.Collections.IDictionary Plan() => (System.Collections.IDictionary)AccessTools.Method(editor, "Plan")
                .Invoke(null, new object[] { floors, scrFloor.LongDimensions });
            float width = scrFloor.LongDimensions.y + 0.0375f;
            float length = scrFloor.LongDimensions.x + 0.03f;
            string key = $"0,{Mathf.PI / 2 * Mathf.Rad2Deg},{width},{length},40";
            Check(Plan()?.Contains(key) == true && mesh._length == scrFloor.LongDimensions.x, "mesh key/ownership");
            fx.style = TrackStyle.Gems;
            Check(Plan() == null, "sprite rejection");
            fx.style = TrackStyle.Basic;
            fx.gapLength = -1;
            Check(Plan() == null, "invalid gap");
            Console.WriteLine("A2 built-in names; B4 idle/duplicate dispatch; A4 radius; A5 mesh key and rejection checks PASS");
        }
        finally
        {
            foreach (var item in live) ptr.SetValue(item, IntPtr.Zero);
            ids.Free();
        }
    }
}
