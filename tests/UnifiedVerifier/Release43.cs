using System;
using System.Linq;
using System.Runtime.Serialization;
using ADOFAI;
using HarmonyLib;
using Potato;
using UnityEngine;

static partial class Program
{
    static void Verify43()
    {
        var store = new DecoStore(4);
        store.Index(0, "a b"); store.Index(1, "a"); store.Index(2, "b"); store.Index(3, "");
        Require(store.Resolve("b a b").SequenceEqual(new[] { 0, 2, 1 }) &&
            store.Resolve(null).Single() == 3 && store.Resolve("  ").Single() == 3, "NO TAG or union");
        ref var s = ref store.At(0);
        s.Visible = s.Legacy = true;
        s.Opacity = 1;
        s.Scale = new Vector2(-1, 1);
        bool Visible() => (bool)AccessTools.Method(typeof(DecoBatch), "Visible").Invoke(null, new object[] { store.At(0) });
        Require(!Visible(), "transparent legacy sprite");
        s.Color = Color.white;
        Require(Visible(), "mirrored reveal");
        store.Restore(0);
        Require(!Visible(), "restore");
        s.Native = (scrDecoration)FormatterServices.GetUninitializedObject(typeof(scrVisualDecoration));
        Require(ReferenceEquals(store.Materialize(0), s.Native), "materialized twice");
        var rows = AccessTools.Field(typeof(DecoBatch), "rows");
        rows.SetValue(null, Array.CreateInstance(rows.FieldType.GetElementType(), 4));
        AccessTools.Field(typeof(DecoBatch), "owner").SetValue(null, store);
        store.At(3).Order = short.MinValue;
        var order = new[] { 2, 1, 3, 0 };
        AccessTools.Method(typeof(DecoBatch), "Sort").Invoke(null, new object[] { order, order.Length });
        Require(order.SequenceEqual(new[] { 3, 2, 1, 0 }), "signed depth and equal tie order");
        DecoBatch.Clear();
        Require(rows.GetValue(null) == null, "batch clear");

        var type = AccessTools.Inner(typeof(FilterRenderOptModule), "Uniforms");
        var state = Activator.CreateInstance(type, true);
        bool Same(float x) => (bool)AccessTools.Method(type, "Same").Invoke(state, new object[] { 0, new Vector4(x, 0) });
        Require(!Same(0), "first upload");
        AccessTools.Method(type, "Record").Invoke(state, new object[] { 0, Vector4.zero });
        Require(Same(0) && !Same(-0f) && !Same(float.Epsilon), "uniform bits");
        int generation = Field<int>(typeof(FilterRenderOptModule), "generation");
        FilterRenderOptModule.Invalidate();
        Require(Field<int>(typeof(FilterRenderOptModule), "generation") != generation, "invalidation");
        var light = new VirtualFloorRenderer.LightState();
        light.Sample(Color.red, 1, true, false, .5f, .5f);
        Require(light.Top.Equals(Color.red), "first exposure");
        light.Sample(Color.red, 2, true, false, .5f, .5f);
        Require(light.Top.Equals(new Color(1, 1, 1, .2f)), "top glow");
        light.Sample(Color.red, 3, true, false, 8.5f, 1);
        Require(light.Top.Equals(Color.white), "top glow above full opacity");
        light.Sample(Color.red, 4, true, false, -.5f, 1);
        Require(light.Top.a == 0, "top glow below zero opacity");
        Require(VirtualFloorRenderer.LightColor(8.5f, 1).Equals(Color.white) &&
            VirtualFloorRenderer.LightColor(.7f, .9f).a == .7f * .9f * .8f, "light colour range");
        var emit = PatchProcessor.GetOriginalInstructions(AccessTools.Method(typeof(VirtualFloorRenderer), "Emit"));
        int bottom = emit.FindLastIndex(c => c.operand is System.Reflection.MethodInfo m && m.Name == "AddGlow");
        Require(bottom > 0 && emit.Take(bottom).Last(c => c.operand is System.Reflection.FieldInfo f &&
            f.FieldType == typeof(Color)).operand is System.Reflection.FieldInfo { Name: "Initial" }, "bottom prefab tint");
        Console.WriteLine("4.3 tags, reveal, materialization, depth, uniforms, glow PASS");
    }
}

internal sealed partial class VirtualFixture
{
    // Equal depths follow Unity's 12-bit instance order, for drawing and for picking.
    static void Ties46()
    {
        var store = new DecoStore(1400);
        for (int i = 0; i < store.Count; i++)
        {
            var e = store.At(i).Source = new LevelEvent(0, i == 1300 ? LevelEventType.AddText : LevelEventType.AddDecoration);
            if (i != 1300) e["decorationImage"] = i < 1200 ? "a.png" : "b.png";
        }
        Check(store.Ties[0] == 4094 && store.Ties[1] == 4018 && store.Ties[53] == 66 && store.Ties[54] == 4086, "tie wrap");
        int Step(int id) => (store.Ties[id - 1] - store.Ties[id]) & 4095;
        Check(Step(1199) == 76 && Step(1200) == 80 && Step(1201) == 76 && Step(1300) == 76 && Step(1301) == 40, "tie steps");
        Check(store.Ties[5] == store.Ties[1029], "tie period");
        DecoBatch.owner = store;
        DecoBatch.rows = new DecoBatch.Row[store.Count];
        for (int i = 0; i < store.Count; i++) DecoBatch.rows[i].Owned = true;
        try
        {
            AccessTools.Method(typeof(DecoBatch), "CompileSlots").Invoke(null, new object[] { store });
            var page = ((int[][])AccessTools.Field(typeof(DecoBatch), "pages").GetValue(null)).Single();
            Check(page.SequenceEqual(Enumerable.Range(0, store.Count).OrderBy(i => store.Ties[i]).ThenByDescending(i => i)), "tie draw order");
            int At(int id) => Array.IndexOf(page, id);
            Check(At(284) < At(277) && At(53) < At(54) && At(1029) < At(5), "row 277 draws over row 284");
            var sorted = Enumerable.Range(0, store.Count).ToArray();
            AccessTools.Method(typeof(DecoBatch), "Sort").Invoke(null, new object[] { sorted, sorted.Length });
            Check(sorted.SequenceEqual(page), "tie heap order");
            Check(page.SequenceEqual(sorted.OrderByDescending(store.TopKey)), "the top row wins a click");
        }
        finally { DecoBatch.Clear(); }
        Console.WriteLine("4.6 same-depth 12-bit order PASS");
    }

    static void Original43(string path, bool sync)
    {
        var previous = scnGame.instance;
        try
        {
            scnGame.instance = (scnGame)FormatterServices.GetUninitializedObject(typeof(scnGame));
            OriginalProjection(path, scnGame.instance.levelData = new LevelData(), sync);
        }
        finally { scnGame.instance = previous; }
    }

    static void OriginalProjection(string path, LevelData level, bool sync)
    {
        using var draft = StreamingChartLoader.Scan(path, default);
        using var game = FloorCompiler.Bind(draft, level, out var status);
        Check(status == LoadResult.Successful, path + ": " + draft.Reason);
        using var d = Open(path);
        var clock = Clock(d);
        bool arche = game.Count == 4139;
        bool deco = arche || level.decorations.Count == 6314;
        game.BuildPath(clock.TileSize);
        game.SetGameWorld(true);
        if (arche) Residents44(game, true);
        game.Apply(clock.Bpm, clock.SongPitch, clock.EffectPitch, clock.AdjustedTicks, clock.Crotchet);
        if (sync)
        {
            Check(arche, "Arche fixture");
            Residents44(game, false);
            Sync44(game, clock);
            return;
        }
        if (deco)
        {
            DecoStore.CapturePreflight(game);
            MaxDeco44(game, level, path);
        }
        VirtualEventHost.Validate(game, level, 1);
        Project(d);
        VirtualEventHost.Validate(d.Store, d.Facade, 1);
        Project(d, true);
        VirtualEventHost.Validate(d.Store, d.Facade, 1);
        if (arche) Cached44(d);
        Check(d.Count == game.Count, "projection length");
        if (game.Count == 4139)
        {
            var sink = new VirtualFixture();
            foreach (int id in new[] { 58, 1118, 2126, 3873 })
            {
                game.Read(id, out var floor);
                game.Seek(id, floor.EntryTime, sink, .013f);
                Check((float)AccessTools.Field(typeof(VirtualFloorStore), "calibration").GetValue(game) == .013f, "first seek");
                game.Eval(id, floor.EntryTime, out _);
                game.Advance(floor.EntryTime + .025, sink);
                game.Eval(id, floor.EntryTime + .025, out var warm);
                foreach (string field in new[] { "samples", "channelPages" })
                {
                    var pages = (Array)AccessTools.Field(typeof(VirtualFloorStore), field).GetValue(game);
                    if (pages.GetValue((id >> 5) & 255) is Array page) Array.Clear(page, 0, page.Length);
                }
                game.Eval(id, floor.EntryTime + .025, out var cold);
                Check(warm.Equals(cold), "incremental track " + id);
            }
        }
        Console.WriteLine($"4.3 gameplay + editor + play projection {game.Count} / {game.Commands.Count} PASS");
    }
}
