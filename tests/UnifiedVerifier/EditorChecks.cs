using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using ADOFAI;
using HarmonyLib;
using Potato;
using E = ADOFAI.LevelEventType;

internal sealed partial class VirtualFixture
{
    internal static void EditorChecks(bool sync = false)
    {
        var h = new Harmony("tests.editor-metadata");
        string dir = Path.Combine(Path.GetTempPath(), "vt-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            Metadata(h);
            Ties46();
            if (Environment.GetEnvironmentVariable("OriginalCharts") is string charts)
            {
                PotatoHitsoundPremixer.Install();
                try
                {
                    PotatoHitsoundPremixer.PremixerEnabled = true;
                    foreach (string chart in charts.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
                        if (!sync || chart.EndsWith(" FULL.adofai")) Original43(chart, sync);
                }
                finally { PotatoHitsoundPremixer.Reset(true); }
                if (sync) return;
            }
            LoadPause44(dir);
            CacheWrites(dir);
            EditDecorations46(Path.Combine(dir, "decorations.adofai"));
            LayeredImages(Path.Combine(dir, "layers.adofai"));
            SlotRanks(Path.Combine(dir, "ranks.adofai"));
            FileTimes(dir);
            EditorFixes(dir);
            SharedPlay(Path.Combine(dir, "shared.adofai"));
            string path = Path.Combine(dir, "small.adofai");
            var ids = Enumerable.Range(1, 600);
            File.WriteAllText(path, "{\"settings\":{\"version\":13,\"bpm\":120,\"defaultBGShapeType\":\"none\"},\"angleData\":[" +
                string.Join(",", ids.Select(i => 0)) + "],\"actions\":[" +
                string.Join(",", ids.Select(i => $"{{\"floor\":{i},\"eventType\":\"MoveCamera\",\"relativeTo\":\"Tile\"}}")) +
                "] \"decorations\":[]}");
            using (var logical = Open(path))
            {
                Project(logical, true);
                Check(logical.Facade.bgShapeType == BGShapeType.Default && logical.Store.Commands.Count >= 600, "legacy shape and cameras");
                VirtualEventHost.Validate(logical.Store, logical.Facade, 1);
                Check(VirtualFloorProxyPool.AnchorLimit == 512 && VirtualFloorProxyPool.RootLimit == 256, "proxy limits");
                var holds = new int[VirtualFloorProxyPool.HoldLimit];
                int near = 0, shown = 0;
                for (int i = 0; i < 100; i++) near = VirtualTileRuntime.Collect(holds, near, i, false);
                Check(near == 16, "holds off screen " + near);
                for (int i = 0; i < 100; i++) shown = VirtualTileRuntime.Collect(holds, near + i, 200 + i, true);
                Check(shown == 116 && holds[115] == 299 && VirtualTileRuntime.Collect(holds, shown, 299, true) == shown, "holds on screen " + shown);
                Check(((int[])AccessTools.Field(typeof(VirtualTileRuntime), "priority").GetValue(null)).Length >=
                    VirtualFloorProxyPool.RootLimit + 3 * VirtualFloorProxyPool.HoldLimit, "window of a screen full of holds");
                using var native = Tiny(new float[600]);
                for (int i = 1; i <= 513; i++)
                    native.Add(Event(i, E.SetInputEvent, new() { ["targetEventTag"] = "pin" }), i);
                Build(native);
                try
                {
                    VirtualEventHost.Validate(native, logical.Facade, 1);
                    throw new Exception("513 native anchors accepted");
                }
                catch (FormatException e) when (e.Message == "Effect anchor budget exceeded") { }
            }
            const string fixture = """
                {"settings":{"version":19,"bpm":120,"tileShape":"Long"},"angleData":[0,999,360,1.0E-05,90,180,0,90,0,0,90,0],
                 "actions":[{"floor":2,"eventType":"Twirl"},{"floor":1,"eventType":"Bookmark"},
                 {"floor":2,"eventType":"MultiPlanet","planets":"ThreePlanets"},
                 {"floor":2,"eventType":"Twirl"},{"floor":2,"eventType":"Twirl","active":false,"extension":{"x":1}},
                 {"floor":3,"eventType":"Hold","duration":1,"distanceMultiplier":50},
                 {"floor":4,"eventType":"Pause","duration":2},{"floor":6,"eventType":"FreeRoam","duration":4,"size":[2,2]},
                 {"floor":8,"eventType":"PositionTrack","positionOffset":[3,2],"editorOnly":true},
                 {"floor":9,"eventType":"Flash","eventTag":"foo"},
                 {"floor":9,"eventType":"RepeatEvents","tag":"foo","repeatType":"Beat","repetitions":2,"interval":1}],
                 "decorations":[{"floor":3,"eventType":"AddText","relativeTo":"Tile","depth":0,"decText":"🧊"}],"x":{"n":1e5}}
                """;
            File.WriteAllText(path, fixture);
            static LevelData Decode(string json)
            {
                var stock = new LevelData();
                stock.Decode((System.Collections.Generic.Dictionary<string, object>)GDMiniJSON.Json.Deserialize(json), out var result);
                Check(result == LoadResult.Successful, "stock decode");
                return stock;
            }
            var loader = new EditorLoader();
            Check(loader.Probe(path, VirtualTileMode.Off, out _) == OpenRoute.Stock &&
                loader.Probe(path, VirtualTileMode.On, out _) == OpenRoute.Virtual, "small routing");
            var original = Decode(fixture);
            using var d = Open(path);
            Project(d);
            Check(d.Count == 13 && d.CountRows(2, E.Twirl, false) == 3 && d.AngleOf(4) == 1e-5f &&
                d.AngleOf(3) == 360 && d.CountRows(3, E.AddText, true) == 1, "small chart");
            d.ReadEditor(8, E.None, out var visual);
            d.Store.Read(1, out var mid);
            d.Store.Read(2, out var planet);
            d.Store.Read(6, out var free);
            Check(mid.MidSpin && !planet.CCW && planet.Swirl && planet.NumPlanets == 3 &&
                d.Store.Holds.Count == 1 && free.FreeRoam, "small projection");
            Project(d, true);
            d.Store.Read(8, out var play);
            Check(Math.Abs(visual.Pose.Position.x - play.StartPos.x - 3 * Clock(d).TileSize) < .00001f &&
                d.Store.Commands.Count(c => c.Type == E.Flash) == 3, "editorOnly / RepeatEvents");
            Project(d);
            string save = Path.Combine(dir, "saved.adofai");
            d.WriteTemp(save, d.Revision, default);
            string json = File.ReadAllText(save);
            Check(json.Contains("1.0E-05"), "decimal output");
            var stock = Decode(json);
            static string Payload(LevelEvent e) => GDMiniJSON.Json.Serialize(e.Encode());
            Check(stock.angleData.SequenceEqual(original.angleData) && stock.tileShape == original.tileShape &&
                stock.levelEvents.Select(Payload).SequenceEqual(original.levelEvents.OrderBy(e => e.floor).Select(Payload)) &&
                stock.decorations.Select(Payload).SequenceEqual(original.decorations.Select(Payload)) &&
                stock.decorations.Single().floor == 3 && stock.decorations.Single().GetString("decText") == "🧊" &&
                json.Contains("\"extension\":{\"x\":1}") && json.Contains("\"x\":{\"n\":1e5}"), "stock decode parity");
            Console.WriteLine("3.1 small stock/editor parity, mixed Twirls, RepeatEvents, editorOnly and decorations PASS");
            Versions(path, Path.Combine(dir, "legacy.adofai"), Decode);
            SpriteTiles(path);
            TileIcons(path);
            Boundary(path);
            AuditEdits(path, save);
            if (!Without("SeedbeanChart", "Seedbean document, save, first pick, edits and undo")) SeedbeanDocument(dir);
            Extension(h, path, Path.Combine(dir, "extension.adofai"));
        }
        finally { h.UnpatchAll(h.Id); Directory.Delete(dir, true); }
    }

    // Edit has no event program. Its native rows must stay a subset of the Play rows.
    static string Row(string tag, int depth, string extra = "") =>
        $"{{\"floor\":1,\"eventType\":\"AddDecoration\",\"decorationImage\":\"a.png\",\"relativeTo\":\"Global\",\"tag\":\"{tag}\",\"depth\":{depth}{extra}}}";

    static (bool[] Rows, DecoStore Store) Classify(IEditorDocument d, bool edit, bool interleave = true)
    {
        var store = new DecoStore(d.Facade.decorations.Count);
        for (int i = 0; i < store.Count; i++)
        {
            store.At(i).Source = d.Facade.decorations[i];
            store.Index(i, store.At(i).Source.GetString("tag"));
        }
        return (store.Classify(d.Store, edit, interleave), store);
    }

    static void FileTimes(string dir)
    {
        var times = new List<(string, DateTime)>();
        for (int i = 0; i < 150; i++)
        {
            string file = Path.Combine(dir, "time" + i);
            File.WriteAllText(file, "");
            times.Add((file, File.GetLastWriteTimeUtc(file)));
        }
        Check(EditorSession.Unchanged(new()) && EditorSession.Unchanged(times), "Unchanged files");
        File.SetLastWriteTimeUtc(times[149].Item1, DateTime.UtcNow.AddMinutes(-5));
        Check(!EditorSession.Unchanged(times), "Changed last file");
        times[149] = (Path.Combine(dir, "gone"), times[149].Item2);
        Check(!EditorSession.Unchanged(times), "Missing file");
    }

    // Charts reuse a few rows at one depth after another. Records that change together must lie together.
    static void SlotRanks(string path)
    {
        string Move(int floor, string tag, int depth) => $"{{\"floor\":{floor},\"eventType\":\"MoveDecorations\",\"duration\":1,\"tag\":\"{tag}\",\"depth\":{depth}}}";
        File.WriteAllText(path, "{\"settings\":{\"version\":13,\"bpm\":120},\"angleData\":[0,0,0,0,0],\"actions\":[" +
            string.Join(",", Move(1, "a", 5), Move(2, "b", 5), Move(3, "a", 6), Move(4, "b", 6), Move(5, "a", 5)) +
            "],\"decorations\":[" + Row("a", 1) + "," + Row("b", 1) + "," + Row("c", 1) + "]}");
        using var d = Open(path);
        Project(d, true);
        var store = Classify(d, false).Store;
        int Rank(int id, int depth) => store.Rank(id, DecoStore.Slot(depth));
        Check(0 < Rank(0, 5) && Rank(0, 5) < Rank(1, 5) && Rank(1, 5) < Rank(0, 6) && Rank(0, 6) < Rank(1, 6), "Slot ranks follow the depths");
        Check(Rank(0, 1) == store.Ranks[0] && Rank(1, 1) == store.Ranks[1] && Rank(2, 1) == 0, "Slot ranks of the first depth");
        // A kept plan holds the order of equal depths too.
        var plan = typeof(DecoStore).GetNestedType("Plan", System.Reflection.BindingFlags.NonPublic);
        var made = plan.GetMethod("Create", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
            .Invoke(null, new object[] { store, new bool[store.Count], null, false, null });
        var kept = (int[])plan.GetField("ties", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(made);
        Check(kept != null && kept.SequenceEqual(Classify(d, false).Store.Ties), "Order of equal depths in a plan");
    }

    // Stock orders the images of one depth by their material IDs. Batch runs and native images keep that order through render queues.
    static void LayeredImages(string path)
    {
        const string native = ",\"hitbox\":\"Kill\"", source = ",\"maskingType\":\"Mask\"", blend = ",\"blendMode\":\"Overlay\"";
        void Write(IEnumerable<string> actions, IEnumerable<string> rows) => File.WriteAllText(path,
            "{\"settings\":{\"version\":15,\"bpm\":120},\"angleData\":[0,0,0],\"actions\":[" + string.Join(",", actions) +
            "],\"decorations\":[" + string.Join(",", rows) + "]}");
        string Move(int floor, string tag, string change) =>
            $"{{\"floor\":{floor},\"eventType\":\"MoveDecorations\",\"duration\":0,\"tag\":\"{tag}\",{change}}}";
        string Object(string type, int depth) =>
            $"{{\"floor\":1,\"eventType\":\"AddObject\",\"objectType\":\"{type}\",\"relativeTo\":\"Global\",\"tag\":\"y\",\"depth\":{depth}}}";
        bool Blended(DecoStore store, int id) => store.At(id).Source.eventType == E.AddDecoration && store.At(id).Source.Get<DecorationBlendMode>("blendMode") != DecorationBlendMode.None;
        // Pairs of one group that hold a native image and a virtual row, in the order of their queues.
        int Ordered(DecoStore store, bool[] rows)
        {
            var groups = (Array)AccessTools.Field(typeof(DecoStore), "groups").GetValue(store);
            int pairs = 0;
            foreach (var slot in store.Slots)
            {
                var ids = slot.Value.OrderByDescending(store.TopKey).ToArray();
                var members = ids.Where(id => rows[id]).ToArray();
                var layers = store.Layers(slot.Key, members);
                int Queue(int id) => !rows[id] ? store.Queue(id) : layers == null ? 3000 : DecoStore.FirstLayer + layers[Array.IndexOf(members, id)];
                for (int i = 0; i < ids.Length; i++)
                    for (int j = i + 1; j < ids.Length; j++)
                    {
                        // Blended rows are drawn after the others.
                        if (Blended(store, ids[i]) || Blended(store, ids[j])) continue;
                        if (groups.GetValue(ids[i]) == null || !ReferenceEquals(groups.GetValue(ids[i]), groups.GetValue(ids[j]))) continue;
                        bool mixed = rows[ids[i]] != rows[ids[j]];
                        if (mixed) pairs++;
                        Check(Queue(ids[i]) < Queue(ids[j]) || !mixed && Queue(ids[i]) == Queue(ids[j]),
                            $"queue of {ids[i]} {Queue(ids[i])} and {ids[j]} {Queue(ids[j])} at {slot.Key}");
                    }
            }
            return pairs;
        }
        Write(new[] { Move(1, "turn", "\"maskingType\":\"Mask\"") }, new[] {
            Row("x", 5), Row("x", 5, native), Row("x", 5), "{\"floor\":1,\"eventType\":\"AddText\",\"decText\":\"a\",\"relativeTo\":\"Global\",\"tag\":\"x\",\"depth\":5}", Row("x", 5, blend), // 0
            Row("x", 6), Row("x", 6, ",\"components\":\"x\""), Row("x", 6, native), // 5
            Row("x", 7), Row("x", 7, native + ",\"components\":\"\\\"scrDisableIfMinimumVFX\\\": {}\""), Object("Floor", 7), // 8
            Row("turn", 8), Row("x", 8), Row("x", 8, source), // 11
            Row("x", 9), Row("x", 9, native), Row("x", 9, blend + native), // 14
            Row("x", 10), Row("x", 10, native), Object("Planet", 10), // 17
            Row("x", 11, native), Row("x", 12), Row("x", 13), Row("x", 13, native + ",\"syncFloorDepth\":true"), // 20
            Row("up", 14), Row("x", 14, native), Row("x", 15, blend + native) }); // 24
        using (var d = Open(path))
        {
            Project(d, true);
            var (rows, store) = Classify(d, false);
            int[] Virtual(bool[] all) => Enumerable.Range(0, all.Length).Where(id => all[id]).ToArray();
            Check(Virtual(rows).SequenceEqual(new[] { 0, 2, 4, 8, 12, 13, 21, 24 }), "Layered rows " + string.Join(",", Virtual(rows)) + " of " + string.Join(",", store.Reasons));
            Check(Ordered(store, rows) == 5, "Layered pairs " + Ordered(store, rows));
            Check(Enumerable.Range(0, store.Count).Where(id => store.Queue(id) != 3000).SequenceEqual(new[] { 1, 9, 11, 25 }), "Native queues");
            Check(Virtual(Classify(d, false, false).Rows).SequenceEqual(new[] { 4, 13, 21 }), "Tied rows");
            // A chart with old tweens leaves its planets in the sorting layers of the players.
            var previous = scnGame.instance;
            scnGame.instance = (scnGame)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(scnGame));
            scnGame.instance.levelData = d.Facade;
            bool tween = d.Facade.legacyTween;
            d.Facade.legacyTween = true;
            try { Check(Virtual(Classify(d, false).Rows).SequenceEqual(new[] { 0, 2, 4, 8, 12, 13, 17, 21, 24 }), "Planet of an old chart"); }
            finally { scnGame.instance = previous; d.Facade.legacyTween = tween; }
            // A blended row that has to become native copies the screen at queue 3000, so its depth returns there.
            var groups = (Array)AccessTools.Field(typeof(DecoStore), "groups").GetValue(store);
            var required = AccessTools.Field(groups.GetType().GetElementType(), "Required");
            required.SetValue(groups.GetValue(4), true);
            AccessTools.Method(typeof(DecoStore), "Flatten").Invoke(store, null);
            Check(new[] { 0, 1, 2 }.All(id => (bool)required.GetValue(groups.GetValue(id))) && store.Queue(1) == 3000, "Depth of a native blended row");
            Check(!(bool)required.GetValue(groups.GetValue(8)) && store.Queue(9) < 3000, "Other depth of a native blended row");
        }
        Write(new[] { Move(1, "up", "\"depth\":15") }, new[] { Row("up", 14), Row("x", 14, native), Row("x", 15, blend + native), Row("x", 14) });
        using (var d = Open(path))
        {
            Project(d, true);
            Check(Classify(d, false).Rows.All(row => !row), "Move beside a native blended row");
        }
        // A planet that shows from floor 1 to floor 2 ties only with the images that show with it.
        string hidden = ",\"visible\":false", planet = Object("Planet", 10).Replace("\"tag\"", "\"visible\":false,\"tag\"");
        foreach (bool shown in new[] { false, true })
        {
            Write(new[] { Move(1, "y", "\"visible\":true"), Move(2, "y", "\"visible\":false"), Move(3, "late", "\"visible\":true") }, new[] {
                Row("x", 10), shown ? planet.Replace("\"visible\":false,", "") : planet, Row("late", 10, hidden), Row("late", 10, hidden), Row("x", 11) });
            using var d = Open(path);
            Project(d, true);
            var (rows, store) = Classify(d, false);
            Check(rows.SequenceEqual(new[] { false, false, !shown, !shown, true }), "Rows beside a brief planet " + string.Join(",", store.Reasons));
            Check(shown || store.Queue(0) is > DecoStore.FirstLayer and < 3000 && Ordered(store, rows) == 2, "Queue beside a brief planet");
            Project(d);
            var edit = Classify(d, true).Rows;
            Check(!edit.Where((row, i) => !row && rows[i]).Any(), "Edit natives beside a brief planet");
        }
        // An image that shows with the planet at another depth as well would cover the batch there.
        Write(new[] { Move(1, "y", "\"visible\":true"), Move(2, "x", "\"depth\":11"), Move(3, "y", "\"visible\":false") },
            new[] { Row("x", 10), planet, Row("z", 10), Row("z", 11) });
        using (var d = Open(path))
        {
            Project(d, true);
            Check(Classify(d, false).Rows.All(row => !row), "Image that leaves a brief planet");
        }
        var random = new System.Random(5);
        int total = 0;
        for (int trial = 0; trial < 40; trial++)
        {
            Write(Enumerable.Range(0, 20).Select(_ => Move(random.Next(1, 3), "t" + random.Next(9), "\"depth\":" + random.Next(1, 6))),
                Enumerable.Range(0, 90).Select(_ => Row("t" + random.Next(9), random.Next(1, 6), random.Next(30) is var kind && kind < 15 ? "" : kind < 23 ? native : kind < 26 ? blend : kind < 29 || trial % 4 != 0 ? source : blend + native)));
            using var d = Open(path);
            Project(d, true);
            var (rows, store) = Classify(d, false);
            Check(trial % 4 == 0 || store.Reasons.All(r => r is DecoStore.Reject.None or DecoStore.Reject.Source), "Layered reasons");
            total += Ordered(store, rows);
            foreach (var slot in store.Slots)
                if (slot.Value.Any(id => !rows[id] && Blended(store, id)))
                    Check(slot.Value.All(id => rows[id] ? Blended(store, id) || store.At(id).Source.Get<MaskingType>("maskingType") == MaskingType.Mask : store.Queue(id) == 3000), "Native copy at " + slot.Key);
            Project(d);
            var edit = Classify(d, true).Rows;
            Check(!edit.Where((row, i) => !row && rows[i]).Any(), "Layered Edit natives are Play natives");
        }
        Check(total > 1000, "Layered pairs " + total);
        Write(Array.Empty<string>(), Enumerable.Range(0, 3000).Select(_ => Row("x", 5, random.Next(2) == 0 ? "" : native)));
        using (var d = Open(path))
        {
            Project(d, true);
            var (rows, store) = Classify(d, false);
            Check(!rows.Any(row => row) && Enumerable.Range(0, store.Count).All(id => store.Queue(id) == 3000), "Too many layers");
        }
        var page = new DecoBatch.DecoPage(4, 4);
        foreach (bool layered in new[] { false, true })
        {
            for (int i = 0; i < 4; i++) page.Compile(i, new DecoBatch.Run { Layer = layered ? i / 2 : 0 }, false);
            for (int i = 0; i < 4; i++) page.Set(i, true);
            page.Layout();
            Check(page.RunCount == (layered ? 2 : 1), "Runs of one layer");
        }
    }

    static void EditDecorations46(string path)
    {
        void Write(string actions) => File.WriteAllText(path,
            "{\"settings\":{\"version\":15,\"bpm\":120},\"angleData\":[0,0,0],\"actions\":[" + actions + "],\"decorations\":[" +
            string.Join(",", Row("plain", 1), Row("tied", 2), Row("clear", 2, ",\"opacity\":0"), Row("mask", 2, ",\"maskingType\":\"Mask\""),
                Row("moved", 3), Row("hit", 4, ",\"hitbox\":\"Kill\"")) + "]}");
        Write("{\"floor\":1,\"eventType\":\"MoveDecorations\",\"duration\":1,\"tag\":\"moved\",\"maskingType\":\"Mask\"}," +
            "{\"floor\":2,\"eventType\":\"SetInputEvent\",\"targetEventTag\":\"x\"}");
        using (var d = Open(path))
        {
            Project(d);
            Check(d.Store.Commands.Count == 0, "Edit has no program");
            var edit = Classify(d, true);
            Check(edit.Rows.SequenceEqual(new[] { true, true, true, true, true, false }), "Edit rows " + string.Join(",", edit.Rows));
            Check(edit.Store.EditCount == 0, "Edit leases");
            Project(d, true);
            var play = Classify(d, false);
            Check(!play.Rows[4] && play.Store.Reasons[4] == DecoStore.Reject.Move, "Play native move");
            Check(!edit.Rows.Where((row, i) => !row && play.Rows[i]).Any(), "Edit natives are Play natives");
            Project(d);
            Check(Classify(d, true).Rows.SequenceEqual(edit.Rows), "Return classification");
        }
        Write("{\"floor\":1,\"eventType\":\"MoveDecorations\",\"tag\":\"moved\",\"decorationImage\":\"new.png\",\"originalSize\":[1920,1920]}");
        using (var d = Open(path))
        {
            Project(d, true);
            var play = Classify(d, false);
            Check(play.Rows[4] && play.Store.At(4).CanSwap, "Play virtual image swap with original size");
        }
        Write("{\"floor\":1,\"eventType\":\"CallMethod\",\"method\":\"x\"}");
        using (var d = Open(path))
        {
            Project(d);
            if (d.Facade.levelEvents.Any(e => e.eventType == E.CallMethod))
                Check(!Classify(d, true).Rows.Any(row => row), "Script rows");
        }
        // Cloud placeholders carry a reparse point as well, but only a link leads to another file.
        Check(EditorSession.NameSurrogate(0xA000000C) && EditorSession.NameSurrogate(0xA0000003) && !EditorSession.NameSurrogate(0x9000001A) &&
            !EditorSession.NameSurrogate(0x9000601A) && !EditorSession.NameSurrogate(0x80000017), "link tags");
        Check(EditorSession.SameFile("/a/Level.adofai", "/a/level.adofai", false) && !EditorSession.SameFile("/a/Level.adofai", "/a/level.adofai", true) &&
            EditorSession.SameFile("/a/level.adofai", "/a/level.adofai", true), "case of file names");
        string backups = Path.Combine(Path.GetDirectoryName(path), "backups"), saved = Path.Combine(backups, "level.adofai");
        Directory.CreateDirectory(backups);
        var kept = new List<string>();
        void Copy(string name, int age, bool keep)
        {
            File.WriteAllText(Path.Combine(backups, name), "");
            File.SetLastWriteTimeUtc(Path.Combine(backups, name), DateTime.UtcNow.AddHours(-age));
            if (keep) kept.Add(name);
        }
        for (int i = 1; i <= 5; i++) Copy("level.adofai." + new string("abcde"[i - 1], 32) + ".bak", i, i <= 3);
        foreach (string name in new[] { "level.adofai", "level.adofai.bak", "level.adofai.old.bak", "level.adofai." + new string('g', 32) + ".bak",
            "my level.adofai." + new string('a', 32) + ".bak" }) Copy(name, 99, true);
        EditorSession.PruneBackups(saved, 3);
        Check(Directory.GetFiles(backups).Select(Path.GetFileName).OrderBy(x => x).SequenceEqual(kept.OrderBy(x => x)), "backup limit: " +
            string.Join(" ", Directory.GetFiles(backups).Select(Path.GetFileName)));
        // A refused chart fails through a callback and keeps its size, which decides whether the stock loader may open it.
        Write("{\"floor\":1,\"eventType\":\"SetSpeed\",\"speedType\":\"Multiplier\",\"beatsPerMinute\":100,\"bpmMultiplier\":0}");
        using (var d = Open(path))
        {
            Exception refused = null;
            Run(d.Project(false, Clock(d), default, _ => { }, ex => refused = ex));
            Check(refused?.Message == "Invalid speed at 1" && d.Count == 4, "zero speed: " + refused?.Message);
        }
        Write("{\"floor\":1,\"eventType\":\"SetSpeed\",\"speedType\":\"Nothing\"}");
        (LoadResult Status, string Reason, int Floors) unread = default;
        Run(new EditorLoader().Open(path, default, _ => throw new Exception("unknown speed type accepted"),
            (status, reason, floors) => unread = (status, reason, floors)));
        Check(unread.Status == LoadResult.Error && unread.Floors == 4, "refused chart " + unread);
        // Depth 5 holds a particle, which ties with nothing, and depth 7 an image with a hitbox, which gets a queue of its own. A blended image ties with neither, but it ties with the planet at depth 8. SetParticle names the tag of all rows.
        File.WriteAllText(path, "{\"settings\":{\"version\":15,\"bpm\":120},\"angleData\":[0,0,0],\"actions\":[" +
            "{\"floor\":1,\"eventType\":\"SetParticle\",\"duration\":1,\"tag\":\"x\"}],\"decorations\":[" + string.Join(",",
            "{\"floor\":1,\"eventType\":\"AddParticle\",\"decorationImage\":\"a.png\",\"relativeTo\":\"Global\",\"tag\":\"x\",\"depth\":5}",
            Row("x", 5, ",\"blendMode\":\"Overlay\""), Row("x", 6), Row("x", 7, ",\"hitbox\":\"Kill\""), Row("x", 7), Row("x", 7, ",\"blendMode\":\"Overlay\""), Row("x", 8, ",\"blendMode\":\"Overlay\""),
            "{\"floor\":1,\"eventType\":\"AddObject\",\"objectType\":\"Planet\",\"relativeTo\":\"Global\",\"tag\":\"y\",\"depth\":8}", Row("x", 5)) + "]}");
        using (var d = Open(path))
        {
            Project(d, true);
            Check(Classify(d, false).Rows.SequenceEqual(new[] { false, true, true, false, true, true, false, false, true }), "Blended rows");
        }
        // A mask source is virtual at a depth with a native row, unless a move edits its mask settings.
        string mask = ",\"maskingType\":\"Mask\"";
        File.WriteAllText(path, "{\"settings\":{\"version\":14,\"bpm\":120},\"angleData\":[0,0,0],\"actions\":[" +
            "{\"floor\":1,\"eventType\":\"MoveDecorations\",\"duration\":1,\"tag\":\"front\",\"maskingFrontDepth\":3}," +
            "{\"floor\":1,\"eventType\":\"MoveDecorations\",\"duration\":1,\"tag\":\"still\",\"visible\":false,\"scale\":[50,50]}],\"decorations\":[" + string.Join(",",
            Row("still", 5, mask), Row("front", 5, mask), Row("x", 5, ",\"hitbox\":\"Kill\""), Row("x", 5), Row("x", 6, mask + ",\"hitbox\":\"Kill\""), Row("x", 7),
            Row("x", 8).Replace("Global", "RedPlanet"), Row("x", 9, mask + ",\"components\":\"x\"")) + "]}");
        using (var d = Open(path))
        {
            Project(d, true);
            var (rows, store) = Classify(d, false);
            Check(rows.SequenceEqual(new[] { true, false, false, true, false, true, true, false }), "Mask rows " + string.Join(",", store.Reasons));
            Check(store.Reasons[1] == DecoStore.Reject.Move, "Edited mask row");
        }
        foreach (string chart in (Environment.GetEnvironmentVariable("OriginalCharts") ?? "").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!chart.EndsWith(" FULL.adofai")) continue;
            // Decoding migrates camera-lock components against the installed level.
            var previous = scnGame.instance;
            scnGame.instance = (scnGame)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(scnGame));
            try
            {
                using var d = Open(chart);
                Project(d);
                scnGame.instance.levelData = d.Facade;
                var edit = Classify(d, true);
                int native = edit.Rows.Count(row => !row);
                Check(native <= 7, $"Arche Edit natives {native}: " + string.Join(", ", edit.Store.Reasons.GroupBy(r => r).Select(g => $"{g.Key} {g.Count()}")));
                Console.WriteLine($"4.6 Arche Edit natives {native} PASS");
            }
            finally { scnGame.instance = previous; }
        }
        var quad = new DecoBatch.Quad { A = new(0, 0), B = new(-1, 1), C = new(0, 2), D = new(1, 1) };
        Check(DecoStore.Inside(quad, new(0, 1)) && DecoStore.Inside(quad, new(-.9f, 1)) && !DecoStore.Inside(quad, new(.9f, .2f)), "rotated pick");
        (quad.B, quad.D) = (quad.D, quad.B);
        Check(DecoStore.Inside(quad, new(0, 1)) && !DecoStore.Inside(default, new(0, 0)), "mirrored and empty pick");
        Console.WriteLine("4.6 Edit/Play decoration rows, script fallback and quad picking PASS");
    }

    const E Pulse = (E)81001;
    static bool ParsePulse(string __0, ref E __result)
    {
        if (__0 != "TestPulse") return true;
        __result = Pulse;
        return false;
    }

    static void Extension(Harmony h, string path, string save)
    {
        h.Patch(AccessTools.DeclaredMethod(typeof(RDUtils), "ParseEnum").MakeGenericMethod(typeof(E)),
            prefix: new HarmonyMethod(typeof(VirtualFixture), nameof(ParsePulse)));
        GCS.levelEventTypeString[Pulse] = "TestPulse";
        GCS.levelEventsInfo["TestPulse"] = new LevelEventInfo { type = Pulse, name = "TestPulse", propertiesInfo = new() };
        File.WriteAllText(path, """
            {"settings":{"version":19,"bpm":120},"angleData":[0,0,0],
             "actions":[{"floor":1,"eventType":"TestPulse","extra":42}]}
            """);
        using var d = Open(path);
        Project(d);
        var key = d.RowAt(1, Pulse, false, 0).Key;
        var pulse = d.EditCopy(key);
        pulse.floor = 2;
        var edit = d.Begin(d.Revision, default, true);
        edit.Put(key, -1, pulse, false);
        Commit(d, edit);
        d.WriteTemp(save, d.Revision, default);
        using var reopened = Open(save);
        Project(reopened, true);
        Check(reopened.Store.Commands.Single(c => c.Type == Pulse).FloorId == 2 &&
            File.ReadAllText(save).Contains("\"extra\":42"), "extension edit/round trip");
        Console.WriteLine("3.1.1 TestPulse: registered event move, save, reopen and play projection PASS");
    }

    static void AuditEdits(string path, string output)
    {
        var angles = Enumerable.Repeat("0", 8200).ToArray();
        angles[4095] = "999";
        File.WriteAllText(path, "{\"settings\":{\"version\":19,\"bpm\":120,\"tileShape\":\"Short\"},\"angleData\":[" +
            string.Join(",", angles) + "],\"actions\":[{\"floor\":1,\"eventType\":\"Bookmark\"}]," +
            "\"decorations\":[{\"floor\":3,\"eventType\":\"AddText\",\"relativeTo\":\"Tile\",\"depth\":0," +
            "\"decText\":\"before\",\"extension\":{\"x\":17}}]}");
        using var d = Open(path);
        Project(d);
        var selection = LogicalSelection.Range(1, 1);
        var floorOnly = selection;
        floorOnly.Tab = E.Bookmark;
        floorOnly.EventKey = d.RowAt(1, E.Bookmark, false, 0).Key;
        var mixed = floorOnly;
        long decoration = d.RowAt(3, E.AddText, true, 0).Key;
        mixed.DecorationKeys = new[] { decoration };
        var select = d.Begin(d.Revision, floorOnly, false);
        select.Select(mixed);
        Commit(d, select);
        foreach (bool redo in new[] { false, true })
        {
            using var history = d.History(redo);
            EditorSelection restored = default;
            Run(d.Commit(history, Clock(d), default, (_, after) => restored = after, e => throw e));
            Check(restored.Count == 1 && restored.Anchor == 1 && restored.Focus == 1 &&
                restored.Tab == E.Bookmark && restored.EventKey == floorOnly.EventKey &&
                (redo ? restored.DecorationKeys?.Single() == decoration : restored.DecorationKeys == null),
                "mixed floor/decoration history");
        }
        Console.WriteLine("#20 mixed floor/decoration undo and redo preserve floor and inspector keys PASS");
        IEditorEdit Begin() => d.Begin(d.Revision, selection, true);
        void Midspin(int expected)
        {
            d.Store.Read(4095, out var before);
            Project(d);
            d.Store.Read(4095, out var full);
            Check(before.MidSpin && before.NumPlanets == expected && before.Equals(full), "midspin planet parity " + expected);
        }
        var add = Begin();
        var planet = new LevelEvent(4096, E.MultiPlanet);
        planet["planets"] = PlanetCount.ThreePlanets;
        add.Put(0, -1, planet, false);
        Commit(d, add);
        Midspin(3);
        var replace = Begin();
        replace.Copy(selection, true, false, false);
        replace.Paste(LogicalSelection.Range(4096, 4096), true, true, false);
        Check(Commit(d, replace).First == 0 && d.CountRows(4096, E.Bookmark, false) == 1, "4096 overwrite");
        Midspin(2);
        Commit(d, d.History(false));
        Midspin(3);
        Commit(d, d.History(true));
        Midspin(2);
        var change = Begin();
        var track = d.Facade.trackSettings.Copy();
        track["tileShape"] = TileShape.Long;
        change.Settings(track);
        Commit(d, change);
        void Shape(TileShape expected, float x)
        {
            d.Store.Read(1, out var floor);
            Check(d.Facade.tileShape == expected && floor.StartPos.x == x, "shape " + expected);
        }
        Shape(TileShape.Long, 1.5f);
        Commit(d, d.History(false));
        Shape(TileShape.Short, 1f);
        Commit(d, d.History(true));
        Shape(TileShape.Long, 1.5f);
        var retained = d.Facade.songSettings;
        foreach (float bpm in new[] { 130f, 140f })
        {
            retained["bpm"] = bpm;
            var settings = Begin();
            settings.Settings(retained);
            Commit(d, settings);
            Check(retained == d.Facade.songSettings && d.Facade.bpm == bpm, "detached settings");
        }
        long state = d.StateId, revision = d.Revision;
        using (var paste = Begin())
        {
            paste.Copy(LogicalSelection.Range(3, 3), true, false, true);
            paste.Paste(LogicalSelection.Range(4, 515), true, false, true);
            Commit(d, paste);
            Check(d.Revision > revision && d.Facade.decorations.Select(e => e.floor).Distinct().Count() == 513,
                "logical anchor paste");
        }
        Commit(d, d.History(false));
        Check(d.StateId == state && d.Facade.decorations.Count == 1, "anchor paste undo");
        var limit = Begin();
        limit.Copy(LogicalSelection.Range(3, 3), true, false, true);
        limit.Paste(LogicalSelection.Range(4, 514), true, false, true);
        var duplicate = d.Facade.decorations.Single().Copy();
        long duplicateKey = limit.Put(0, -1, duplicate, true);
        Commit(d, limit);
        Check(d.Facade.decorations.Count == 513, "512 distinct anchors with duplicate");
        var live = d.Facade.decorations.Last();
        live.floor = 515;
        using (var move = Begin())
        {
            move.Put(duplicateKey, -1, live, true);
            Commit(d, move);
            Check(d.Facade.decorations.Last().floor == 515, "live inspector logical anchor");
        }
        Commit(d, d.History(false));
        Check(d.Facade.decorations.Last().floor == 3, "anchor move undo");
        Commit(d, d.History(false));
        Check(d.StateId == state && d.Facade.decorations.Count == 1, "anchor undo");
        using (var over = Begin())
        {
            for (int i = 0; i < 4096; i++) over.Put(0, -1, duplicate.Copy(), true);
            Commit(d, over);
            Check(d.Facade.decorations.Count == 4097, "4097 decorations sharing one anchor");
            Commit(d, d.History(false));
            Check(d.StateId == state && d.Facade.decorations.Count == 1, "4097 decorations undo");
        }
        var settingsEdits = new (LevelEvent Row, string Name, object First, object Last)[] {
            (d.Facade.levelSettings, "author", "first", "last"),
            (d.Facade.trackSettings, "trackPulseLength", 13, 14),
            (d.Facade.backgroundSettings, "scalingRatio", 110, 120),
            (d.Facade.cameraSettings, "zoom", 115f, 125f),
            (d.Facade.miscSettings, "planetEaseParts", 2, 3) };
        foreach (var (row, name, first, last) in settingsEdits)
            foreach (var value in new[] { first, last })
            {
                row[name] = value;
                var settings = Begin();
                settings.Settings(row);
                Commit(d, settings);
                Check(d.Facade.settings.Contains(row), "detached " + name);
            }
        var key = d.RowAt(3, E.AddText, true, 0).Key;
        var source = d.DecorationSource(key);
        var copy = d.EditCopy(key);
        var cut = Begin();
        cut.Remove(key);
        Commit(d, cut);
        copy.floor = 4;
        copy["decText"] = "after";
        var insert = Begin();
        insert.Put(0, -1, copy, true, source);
        Commit(d, insert);
        string file = output + ".audit.adofai";
        d.WriteTemp(file, d.Revision, default);
        using var reopened = Open(file);
        foreach (var (row, name, _, last) in settingsEdits)
            Check(Equals(reopened.Facade.settings.Single(s => s.eventType == row.eventType)[name], last), "reopen " + name);
        Check(reopened.Facade.bpm == 140 && reopened.Facade.decorations.Single().floor == 4 &&
            reopened.Facade.decorations.Single().GetString("decText") == "after" &&
            File.ReadAllText(file).Contains("\"extension\":{\"x\":17}"), "edited decoration and BPM round trip");
        Console.WriteLine("3.1 audit: 4096 midspin overwrite, shape history, retained settings, logical anchor undo and decoration extension PASS");
    }

    static void SeedbeanDocument(string dir)
    {
        const int id = 3000000, n = 6770913;
        var first = Path.Combine(dir, "cold.adofai");
        var second = Path.Combine(dir, "cached.adofai");
        using (var cold = Open(SeedbeanPath))
        {
            Project(cold);
            cold.WriteTemp(first, cold.Revision, default);
        }
        WaitForCache(SeedbeanPath);
        using var doc = Open(SeedbeanPath);
        Project(doc);
        VerifyRendering.FirstPick(doc);
        doc.WriteTemp(second, doc.Revision, default);
        using (var a = File.OpenRead(first))
        using (var b = File.OpenRead(second))
        {
            var left = new byte[1 << 20];
            var right = new byte[left.Length];
            Check(a.Length == b.Length && a.Length > 0, "save lengths");
            int size;
            while ((size = a.Read(left, 0, left.Length)) > 0)
                Check(b.Read(right, 0, size) == size && left.AsSpan(0, size).SequenceEqual(right.AsSpan(0, size)), "save bytes");
            Console.WriteLine($"4.0 Seedbean cold / cached WriteTemp {a.Length} bytes identical PASS");
        }
        File.Delete(first);
        File.Delete(second);
        Check(doc.Count == n && doc.Search("", 0, null) == 6182039 && doc.Search("type:Twirl", 0, null) == 6155053 &&
            doc.Search("type:PositionTrack", 0, null) == 26480 && doc.Search("type:SetSpeed", 0, null) == 315 &&
            doc.Search("type:Bookmark", 0, null) == 133 && doc.Search("type:ScaleRadius", 0, null) == 40 &&
            doc.Search("type:MultiPlanet", 0, null) == 15 && doc.Search("type:EditorComment", 0, null) == 3 &&
            doc.Facade.bpm == 1000 && doc.CountRows(27473, E.SetSpeed, false) == 2, "Seedbean event index");
        Check(doc.AngleOf(id) == 90 && doc.AngleOf(id - 1) == 300 && doc.AngleOf(id + 1) == 300, "Seedbean angles");
        var edit = doc.Begin(doc.Revision, LogicalSelection.Range(id, id), true);
        edit.SetAngle(id, 105);
        edit.Remove(doc.RowAt(id, E.Twirl, false, 0).Key);
        var comment = new LevelEvent(id, E.EditorComment);
        comment["comment"] = "VT31";
        edit.Put(0, -1, comment, false);
        var position = new LevelEvent(id, E.PositionTrack);
        position["positionOffset"] = new UnityEngine.Vector2(1, 2);
        position.disabled["positionOffset"] = false;
        edit.Put(0, -1, position, false);
        var speed = new LevelEvent(id, E.SetSpeed);
        speed["speedType"] = SpeedType.Multiplier;
        speed["bpmMultiplier"] = 1.125f;
        edit.Put(0, -1, speed, false);
        Commit(doc, edit);
        long state = doc.StateId;
        Check(state != doc.SavedStateId && doc.CountRows(id, E.Twirl, false) == 0, "Seedbean edit");
        doc.ReadEditor(id, E.None, out var changed);
        doc.Store.Read(n - 1, out var last);
        Project(doc);
        doc.ReadEditor(id, E.None, out var full);
        doc.Store.Read(n - 1, out var tail);
        Check(changed.Floor.Equals(full.Floor) && changed.Pose.Equals(full.Pose) && last.Equals(tail), "incremental Seedbean projection");
        Commit(doc, doc.History(false));
        Check(doc.StateId == doc.SavedStateId && doc.AngleOf(id) == 90 && doc.CountRows(id, E.Twirl, false) == 1, "Seedbean undo");
        Commit(doc, doc.History(true));
        Check(doc.StateId == state, "Seedbean redo");
        doc.ReadEditor(id, E.None, out var redone);
        Check(redone.Equals(full), "Seedbean redo pose, timing or icon");
        string output = Path.Combine(dir, "edited.adofai");
        doc.WriteTemp(output, doc.Revision, default);
        using var saved = StreamingChartLoader.Scan(output, default, true);
        Check(saved.Status == LoadResult.Successful && saved.Version == 19 && saved.Angles.SequenceEqual(doc.Store.Angles) &&
            saved.TwirlCount == 6155052 && saved.Actions.Where(a => a.Floor == id).Select(a => (E)a.TypeId)
                .SequenceEqual(new[] { E.EditorComment, E.PositionTrack, E.SetSpeed }), "Seedbean save");
        var speeds = saved.Actions.Where(a => a.Floor == 27473 && a.TypeId == (int)E.SetSpeed).Select(saved.Decode).ToList();
        Check(speeds.Count == 2 && Convert.ToSingle(speeds[0]["beatsPerMinute"]) == 8000 &&
            Convert.ToSingle(speeds[1]["bpmMultiplier"]) == 2, "Seedbean speed order");
        Console.WriteLine("3.1 Seedbean 6,770,913: actual binding, incremental/full, undo/redo, all angles and speed order PASS");
    }

    // Play reuses the floors of the editor. It must match a full rebuild and must not lend out an editable event.
    static void SharedPlay(string path)
    {
        string Chart(string more) => "{\"settings\":{\"version\":15,\"bpm\":120},\"angleData\":[" +
            string.Join(",", Enumerable.Range(0, 12000).Select(i => i % 7 * 15)) + "],\"actions\":[" +
            "{\"floor\":5,\"eventType\":\"Twirl\"},{\"floor\":9,\"eventType\":\"SetSpeed\",\"speedType\":\"Multiplier\",\"bpmMultiplier\":2}," +
            "{\"floor\":20,\"eventType\":\"ColorTrack\",\"trackColor\":\"112233\",\"trackStyle\":\"Neon\"}," +
            "{\"floor\":30,\"eventType\":\"AnimateTrack\",\"trackAnimation\":\"Fade\",\"beatsAhead\":8,\"beatsBehind\":4}," +
            "{\"floor\":40,\"eventType\":\"MoveTrack\",\"startTile\":[0,\"ThisTile\"],\"endTile\":[15,\"ThisTile\"],\"duration\":4,\"positionOffset\":[3,1],\"opacity\":50,\"ease\":\"Linear\"}," +
            "{\"floor\":60,\"eventType\":\"PositionTrack\",\"positionOffset\":[1,2]" + more + "}],\"decorations\":[]}";
        File.WriteAllText(path, Chart(""));
        using var d = (EditorDocument)Open(path);
        Project(d);
        var clock = Clock(d);
        clock.GameWorld = true;
        Check(d.TryPlayProjection(clock), "shared Play refused");
        string State()
        {
            var text = new System.Text.StringBuilder();
            foreach (var c in d.Store.Commands) text.Append($"{c.Key} {c.FloorId} {c.SourceId} {c.Type} {c.StartTime:R} {c.Duration:R};");
            foreach (int i in Enumerable.Range(0, 80).Append(d.Count - 1))
            {
                d.Store.Read(i, out var f);
                d.Store.Eval(i, 3, out var p);
                text.Append($"{f.EntryTime:R} {f.StartPos.x:R} {f.StartPos.y:R} {f.Speed:R} {f.CCW} {f.IsPortal} {p.Position.x:R} {p.Opacity:R} {p.Color.r:R} {p.Style};");
            }
            return text.ToString();
        }
        string shared = State();
        var move = d.Store.Commands.Single(c => c.Type == E.MoveTrack);
        var lent = d.Store.Materialize(move.SourceId);
        Check(!ReferenceEquals(lent, d.Facade.levelEvents.Single(e => e.eventType == E.MoveTrack)), "facade event lent to Play");
        lent["duration"] = 99f;
        Project(d);
        Project(d, true);
        Check(State() == shared, "shared Play differs from a rebuild");
        // Play borrows the track events of the document. After an edit they must still match those of a fresh start.
        string State2(EditorDocument doc)
        {
            var text = new System.Text.StringBuilder();
            foreach (var c in doc.Store.Commands)
                text.Append($"{c.FloorId} {c.Type} {c.StartTime:R} {c.Duration:R} {(c.SourceId < 0 ? -1 : doc.Store.Materialize(c.SourceId).floor)};");
            foreach (var r in doc.Store.Ranges) text.Append($"{r.Lo} {r.Hi} {r.Offset.x:R} {r.Opacity:R};");
            return text.ToString();
        }
        string played = State2(d);
        Project(d);
        var insert = d.Begin(d.Revision, LogicalSelection.Range(10, 10), true);
        insert.Splice(10, 0, new[] { 30f });
        Commit(d, insert);
        Project(d, true);
        string moved = State2(d);
        d.WriteTemp(path + ".edited", d.Revision, default);
        using (var fresh = (EditorDocument)Open(path + ".edited"))
        {
            Project(fresh);
            Project(fresh, true);
            Check(moved != played && moved == State2(fresh), "Play after an edit differs from a fresh start");
        }
        Project(d);
        Commit(d, d.History(false));
        Project(d, true);
        Check(State2(d) == played, "Play after an undo differs");
        File.WriteAllText(path, Chart(",\"editorOnly\":true"));
        using var only = (EditorDocument)Open(path);
        Project(only);
        Check(!only.TryPlayProjection(clock), "editor-only position shared with Play");
        Console.WriteLine("Shared Play projection with track events PASS");
    }

    static void Boundary(string path)
    {
        File.WriteAllText(path, "{\"settings\":{\"version\":19,\"bpm\":120},\"angleData\":[" +
            string.Join(",", Enumerable.Repeat("0", 16384)) + "],\"actions\":[" +
            "{\"floor\":4096,\"eventType\":\"Twirl\"},{\"floor\":3,\"eventType\":\"PositionTrack\"," +
            "\"positionOffset\":[1,0],\"relativeTo\":[0,\"End\"]}],\"decorations\":[]}");
        using var d = Open(path);
        Project(d);
        var selection = LogicalSelection.Range(4095, 4097);
        var copy = d.Begin(d.Revision, selection, true);
        copy.Copy(selection, false, false, false);
        copy.Paste(LogicalSelection.Range(4094, 4094), false, false, false);
        Commit(d, copy);
        Check(d.Count == 16388 && d.CountRows(4096, E.Twirl, false) == 1 && d.CountRows(4099, E.Twirl, false) == 1, "paste");
        var cut = d.Begin(d.Revision, selection, true);
        cut.Splice(4095, 3, Array.Empty<float>());
        Commit(d, cut);
        Check(d.Count == 16385 && d.CountRows(4096, E.Twirl, false) == 1, "delete");
        Commit(d, d.History(false));
        Commit(d, d.History(false));
        Check(d.StateId == d.SavedStateId && d.Count == 16385, "clean undo");
        Commit(d, d.History(true));
        Commit(d, d.History(true));
        var edit = d.Begin(d.Revision, selection, true);
        edit.SetAngle(d.Count - 8, 45);
        var impact = Commit(d, edit);
        Check(impact.First == 0, "future reference");
        d.ReadEditor(3, E.None, out var changed);
        Project(d);
        d.ReadEditor(3, E.None, out var full);
        Check(changed.Pose.Position.Equals(full.Pose.Position), "End dependency");
        long state = d.StateId;
        using var canceled = d.Begin(d.Revision, selection, true);
        canceled.SetAngle(4096, 120);
        Exception failure = null;
        Run(d.Commit(canceled, Clock(d), new CancellationToken(true), (_, _) => throw new Exception("cancel published"), e => failure = e));
        Check(failure is OperationCanceledException && d.StateId == state && d.AngleOf(4096) == 0, "canceled edit");
        Console.WriteLine("3.1 page boundary paste/delete/undo/redo, End dependency, cancellation PASS");
    }
}
