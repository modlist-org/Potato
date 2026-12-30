using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ADOFAI;
using HarmonyLib;
using Potato;
using E = ADOFAI.LevelEventType;

internal sealed partial class VirtualFixture
{
    static void EditorFixes(string dir)
    {
        dir = Directory.CreateDirectory(Path.Combine(dir, "fixes")).FullName;
        BackupBesideEdits(dir);
        Archives(dir);
        ImpliedFields(dir);
        ChangedFiles(dir);
        SavedCaches(dir);
        ReadDuringRebuild(dir);
        CarriedClipboard(dir);
        DisabledRows(dir);
        LargeHistory(dir);
        PumpedProjection(dir);
        LoaderAndSaveOptimizations(dir);
        KeptEvents(dir);
        KeptDecorations(dir);
        FoundRows(dir);
    }

    // The game's decorations also stay, unless somebody else changed one in any way.
    static void KeptDecorations(string dir)
    {
        string path = Path.Combine(dir, "kept-decorations.adofai");
        string particle = "{\"floor\":3,\"eventType\":\"AddParticle\",\"decorationImage\":\"a.png\",\"tag\":\"p\",\"color\":{\"mode\":\"Gradient\",\"gradient1\":{" +
            "\"alphaKeys\":[{\"time\":0,\"alpha\":1}],\"colorKeys\":[{\"time\":0,\"color\":\"ff0000ff\"}]}}}";
        File.WriteAllText(path, ChartText("\"version\":19,\"bpm\":120", new[] { "{\"floor\":4,\"eventType\":\"Twirl\"}" },
            new[] { Row("a", 1), Row("b", 2), Row("c", 3, ",\"parallax\":[0,0]").Replace("\"floor\":1", "\"floor\":2"), particle }.Concat(Enumerable.Repeat(Row("d", 4), 4096))));
        using var d = (EditorDocument)Open(path);
        Project(d);
        static string Text(LevelEvent e) => $"{e.floor} {e.active} {e.visible} {e.locked} " +
            string.Join(",", e.disabled.Select(p => p.Key + p.Value)) + string.Join(",", e.GetData().Select(p => p.Key + "=" + Value(p.Value)));
        static string Value(object value) => value is ADOFAI.Editor.Models.SerializedMinMaxGradient g
            ? $"{g.mode} {g.color1} {g.gradient1?.colorKeys?.FirstOrDefault().color}" : value?.ToString();
        LevelEvent[] Edit(Action<IEditorEdit> change, string what)
        {
            var edit = d.Begin(d.Revision, LogicalSelection.Range(1, 1), true);
            change(edit);
            Commit(d, edit);
            var now = d.Facade.decorations.ToArray();
            foreach (int floor in now.Select(e => e.floor).Distinct())
                for (int i = 0, n = d.CountRows(floor, E.None, true); i < n; i++)
                {
                    var row = d.RowAt(floor, E.None, true, i);
                    if (row.Order < 8 || row.Order % 64 == 0)
                        Check(Text(now[row.Order]) == Text(d.EditCopy(row.Key)), $"{what}: decoration {row.Order} differs from the document");
                }
            return now;
        }
        void Deeper(IEditorEdit edit)
        {
            long key = d.RowAt(2, E.AddDecoration, true, 0).Key;
            var row = d.EditCopy(key);
            row["depth"] = row.GetInt("depth") + 1;
            edit.Put(key, -1, row, true);
            edit.Put(key, 2, row, true);
        }
        var old = d.Facade.decorations.ToArray();
        var now = Edit(Deeper, "edit");
        Check(now.Length == 4100 && now[0] == old[0] && now[1] == old[1] && now[2] != old[2] && now[4099] == old[4099], "decorations kept by an edit");
        void Foreign(string what, Action<LevelEvent> write, int at = 0)
        {
            var before = d.Facade.decorations[at];
            Check(Edit(Deeper, "edit")[at] == before || at == 3, "decoration not kept before: " + what);
            before = d.Facade.decorations[at];
            write(before);
            Check(Edit(Deeper, what)[at] != before, what + " kept");
        }
        Foreign("field", e => e["depth"] = 9);
        Foreign("removed field", e => e.GetData().Remove("depth"));
        Foreign("switch", e => e.disabled["depth"] = true);
        Foreign("other switches", e =>
        {
            // As many writes as the table before it.
            var table = EventData.Clone(e.disabled);
            EventData.Entries(table)[0].Value ^= true;
            e.disabled = table;
        });
        Foreign("other fields", e =>
        {
            var table = EventData.Clone(e.GetData());
            EventData.Entries(table)[EventData.Find(table, "depth")].Value = 9;
            EventData.Data(e) = table;
        });
        Foreign("hidden", e => e.visible = false);
        Foreign("locked", e => e.locked = true);
        Foreign("inactive", e => e.active = false);
        Foreign("fake", e => e.isFake = true);
        Foreign("gradient", e => ((ADOFAI.Editor.Models.SerializedMinMaxGradient)e["color"]).gradient1.Value.colorKeys[0].color = "00ff00ff", 3);
        now = d.Facade.decorations.ToArray();
        var state = AccessTools.Field(typeof(EditorDocument), "current");
        var list = AccessTools.Field(state.FieldType, "Decorations");
        object rows = list.GetValue(state.GetValue(d));
        var after = Edit(e => e.Splice(4, 0, new[] { 90f }), "tile behind the decorations");
        Check(ReferenceEquals(rows, list.GetValue(state.GetValue(d))) && after[0] == now[0] && after[2] == now[2], "decorations before a new tile");
        after = Edit(e => e.Splice(2, 0, new[] { 90f, 0f }), "tile before a decoration");
        Check(after[0] == now[0] && after[2] == now[2] && after[2].floor == 4 && after[3].floor == 5, "moved decorations");
        Edit(e => e.Splice(4, 1, Array.Empty<float>()), "deleted tile");
        for (int i = 0; i < 3; i++) Commit(d, d.History(false));
        Check(d.Facade.decorations.Take(4).Select(e => e.floor).SequenceEqual(new[] { 1, 1, 2, 3 }), "decorations after undo");
        for (int i = 0; i < 3; i++) Commit(d, d.History(true));
        Check(d.Facade.decorations.Take(4).Select(e => e.floor).SequenceEqual(new[] { 1, 1, 4, 4 }), "decorations after redo");
        Console.WriteLine("Decorations kept by edits PASS");
    }

    // A search starts at the last hit, so the order of the searches must not matter.
    static void FoundRows(string dir)
    {
        string path = Path.Combine(dir, "found.adofai");
        File.WriteAllText(path, ChartText("\"version\":19,\"bpm\":120", Enumerable.Range(1, 9000).SelectMany(i => i % 3 == 0
            ? new[] { $"{{\"floor\":{i},\"eventType\":\"Twirl\"}}" } : new[] { $"{{\"floor\":{i},\"eventType\":\"Flash\"}}", $"{{\"floor\":{i},\"eventType\":\"MoveCamera\"}}" }),
            Enumerable.Range(0, 300).Select(i => Row("d" + i, i)), 9000));
        using var d = Open(path);
        Project(d);
        var rows = new List<(EditorRow Row, bool Decoration)>();
        for (int i = 1; i <= 9000; i += 97)
            for (int j = 0, n = d.CountRows(i, E.None, false); j < n; j++)
            {
                var row = d.RowAt(i, E.None, false, j);
                Check(row.Order == j && row.Key == d.RowAt(i, row.Type, false, 0).Key && row.Type == d.EditCopy(row.Key).eventType, "row " + i);
                rows.Add((row, false));
            }
        for (int i = 0; i < 300; i += 7) rows.Add((d.RowAt(1, E.None, true, i), true));
        var random = new Random(5);
        for (int i = 0; i < 2000; i++)
        {
            var (row, decoration) = rows[random.Next(rows.Count)];
            var found = d.EditCopy(row.Key);
            Check(found.floor == row.Floor && found.eventType == row.Type && (!decoration || found.GetInt("depth") == row.Order), "found row");
        }
        // Forwards, backwards and mixed with an insert.
        var edit = d.Begin(d.Revision, LogicalSelection.Range(1, 1), true);
        var kept = Enumerable.Range(0, 300).ToList();
        foreach (int i in new[] { 5, 6, 7, 250, 249, 100, 0, 299 })
        {
            edit.Remove(d.RowAt(1, E.None, true, i).Key);
            kept.Remove(i);
            if (i == 7) edit.Remove(d.RowAt(1, E.Flash, false, 0).Key);
        }
        Commit(d, edit);
        Check(d.Facade.decorations.Select(e => e.GetInt("depth")).SequenceEqual(kept) && d.CountRows(1, E.None, false) == 1, "removed rows");
        Console.WriteLine("Found editor rows PASS");
    }

    // An edit keeps the game's events of all other rows, but not one that somebody else changed.
    static void KeptEvents(string dir)
    {
        string path = Path.Combine(dir, "kept.adofai"), saved = path + ".saved";
        string Event(int floor, string type, string extra) => $"{{\"floor\":{floor},\"eventType\":\"{type}\",\"duration\":1,{extra}}}";
        File.WriteAllText(path, ChartText("\"version\":19,\"bpm\":120", new[] {
            Event(1, "MoveDecorations", "\"tag\":\"a\",\"decorationImage\":\"b.png\""), Event(2, "MoveDecorations", "\"tag\":\"a\""),
            Event(3, "Flash", "\"startOpacity\":50"), Event(4, "MoveCamera", "\"zoom\":70") }.Concat(
            // Enough rows for the decoder on other threads.
            Enumerable.Repeat(Event(4, "MoveDecorations", "\"tag\":\"a\",\"decorationImage\":\"c.png\""), 4096)), new[] { Row("a", 1) }));
        using var d = Open(path);
        Project(d);
        static string[] Text(LevelData data) => data.levelEvents.Select(e => $"{e.floor} {e.active} {e}").ToArray();
        void Edit(Action<IEditorEdit> change, string what)
        {
            var edit = d.Begin(d.Revision, LogicalSelection.Range(1, 1), true);
            change(edit);
            Commit(d, edit);
            File.Delete(saved);
            d.WriteTemp(saved, d.Revision, default);
            using var reopened = Open(saved);
            Project(reopened, true);
            string[] a = Text(d.Facade), b = Text(reopened.Facade);
            int at = Enumerable.Range(0, Math.Min(a.Length, b.Length)).FirstOrDefault(i => a[i] != b[i]);
            Check(a.SequenceEqual(b), $"{what}: event {at} of {a.Length}/{b.Length} differs from the saved chart:\n{a[at]}\n{b[at]}");
        }
        void Longer(IEditorEdit edit, int floor, E type)
        {
            long key = d.RowAt(floor, type, false, 0).Key;
            var row = d.EditCopy(key);
            row["duration"] = 5f;
            edit.Put(key, 0, row, false);
        }
        var old = d.Facade.levelEvents.ToArray();
        Edit(e => Longer(e, 3, E.Flash), "edit");
        var now = d.Facade.levelEvents;
        Check(now.Count == 4100 && now[0] == old[0] && now[1] == old[1] && now[2] != old[2] && now[3] == old[3], "events kept by an edit");
        now[3]["zoom"] = 5f;
        Edit(e => Longer(e, 1, E.MoveDecorations), "edit after a foreign write");
        Check(d.Facade.levelEvents[3] != old[3] && d.Facade.levelEvents[1] == old[1], "foreign write");
        var flash = d.Facade.levelEvents[2];
        Edit(e => e.Splice(2, 0, new[] { 90f, 0f }), "new tiles");
        Check(d.Facade.levelEvents[2] == flash && flash.floor == 5 && old[1].floor == 2, "moved events");
        Edit(e => e.Splice(1, 1, Array.Empty<float>()), "deleted tile");
        Commit(d, d.History(false));
        Commit(d, d.History(false));
        Check(d.Facade.levelEvents.Take(5).Select(e => e.floor).SequenceEqual(new[] { 1, 2, 3, 4, 4 }), "events after undo");
        Project(d, true);
        Check(d.Store.Commands.ToArray().Where(c => c.SourceId >= 0).All(c => d.Store.Materialize(c.SourceId).floor == c.FloorId), "floors of played events");
        Console.WriteLine("Events kept by edits PASS");
    }

    // The images of a chart that opens must not wait until its tiles are computed.
    static void PumpedProjection(string dir)
    {
        string path = Path.Combine(dir, "pumped.adofai");
        File.WriteAllText(path, "{\"settings\":{\"version\":19,\"bpm\":120},\"angleData\":[" + string.Join(",", Enumerable.Repeat("0", 200000)) + "],\"actions\":[],\"decorations\":[]}");
        using var d = Open(path);
        var batch = new TexturePrefetch();
        var current = AccessTools.Field(typeof(TexturePrefetch), "current");
        var finished = (List<TexturePrefetch.Image>)AccessTools.Field(typeof(TexturePrefetch), "finished").GetValue(batch);
        int waits = 0, taken = 0;
        current.SetValue(null, batch);
        try
        {
            var job = d.Project(false, Clock(d), default, _ => { }, e => throw e);
            while (true)
            {
                finished.Add(new TexturePrefetch.Image { Owner = batch, Failed = true });
                if (!job.MoveNext()) break;
                waits++;
                if (finished.Count == 0) taken++;
                System.Threading.Thread.Sleep(1);
            }
        }
        finally { current.SetValue(null, null); }
        Check(waits != 0 && taken == waits, $"images left waiting on {waits - taken} of {waits} frames while tiles are computed");
        Console.WriteLine($"Images taken on {taken} of {waits} frames while tiles are computed PASS");
    }

    static void LargeHistory(string dir)
    {
        string path = Path.Combine(dir, "history.adofai");
        File.WriteAllText(path, ChartText("\"version\":19,\"bpm\":120", new string[0], new string[0]));
        using var d = Open(path);
        Project(d);
        var here = LogicalSelection.Range(1, 1);
        long clean = d.StateId;
        // More than the whole history may hold, once added and once deleted.
        var add = d.Begin(d.Revision, here, true);
        var comment = new LevelEvent(2, E.EditorComment);
        comment["comment"] = new string('c', 24000);
        for (int i = 0; i < 4000; i++) add.Put(0, -1, comment, false);
        Commit(d, add);
        var remove = d.Begin(d.Revision, here, true);
        remove.Splice(2, 1, Array.Empty<float>());
        Commit(d, remove);
        Check(d.Count == 4, "large range deleted");
        Commit(d, d.History(false));
        Check(d.CountRows(2, E.EditorComment, false) == 4000 && d.History(false) == null && d.StateId != clean, "large range restored");
        for (int i = 0; i < 100; i++)
        {
            var turn = d.Begin(d.Revision, here, true);
            turn.SetAngle(1, i + 1);
            Commit(d, turn);
        }
        for (int i = 0; i < 100; i++) Commit(d, d.History(false));
        var select = d.Begin(d.Revision, here, false);
        select.Select(LogicalSelection.Range(3, 3));
        Commit(d, select);
        for (int i = 0; i < 100; i++) Commit(d, d.History(true));
        Check(d.AngleOf(1) == 100, "selection keeps 100 redos");
        Console.WriteLine("Large history PASS");
    }

    // Enough rows for the threads.
    static void DisabledRows(string dir)
    {
        string path = Path.Combine(dir, "disabled.adofai");
        File.WriteAllText(path, ChartText("\"version\":7,\"bpm\":120", Enumerable.Range(0, 5000).Select(i =>
            "{\"floor\":" + (i % 4 + 1) + ",\"eventType\":\"MoveCamera\",\"enabled\": " + (i % 2 == 0 ? "true" : "false") + "}"),
            new[] { Row("a", 1, ",\"enabled\": false") }));
        using var d = Open(path);
        for (int floor = 1; floor <= 4; floor++)
            Check(d.CountRows(floor, E.MoveCamera, false) == 1250 && Enumerable.Range(0, 1250).All(i =>
                d.EditCopy(d.RowAt(floor, E.MoveCamera, false, i).Key).active == (floor % 2 == 1)), "switched off at " + floor);
        Check(!d.EditCopy(d.RowAt(1, E.AddDecoration, true, 0).Key).active && !d.Facade.decorations.Single().active, "decoration switched off");
        Console.WriteLine("Disabled rows PASS");
    }

    static void CarriedClipboard(string dir)
    {
        string first = Path.Combine(dir, "copy.adofai"), second = Path.Combine(dir, "paste.adofai"), saved = second + ".saved";
        File.WriteAllText(first, ChartText("\"version\":15,\"bpm\":120", new[] { "{\"floor\":2,\"eventType\":\"Twirl\"}",
            "{\"floor\":3,\"eventType\":\"MoveDecorations\",\"duration\":1,\"tag\":\"a\",\"depth\":5,\"extra\":7}" }, new string[0]));
        File.WriteAllText(second, ChartText("\"version\":15,\"bpm\":120", new string[0], new string[0]));
        using var target = (EditorDocument)Open(second);
        Project(target);
        using (var source = (EditorDocument)Open(first))
        {
            Project(source);
            var copy = source.Begin(source.Revision, LogicalSelection.Range(2, 3), true);
            copy.Copy(LogicalSelection.Range(2, 3), false, false, false);
            Commit(source, copy);
            target.Inherit(source);
        }
        var paste = target.Begin(target.Revision, LogicalSelection.Range(4, 4), true);
        paste.Paste(LogicalSelection.Range(4, 4), false, false, false);
        Commit(target, paste);
        target.WriteTemp(saved, target.Revision, default);
        using var reopened = Open(saved);
        Check(reopened.Count == 7 && reopened.CountRows(5, E.Twirl, false) == 1 && File.ReadAllText(saved).Contains("\"extra\":7") &&
            Equals(reopened.EditCopy(reopened.RowAt(6, E.MoveDecorations, false, 0).Key)["depth"], 5), "paste into another chart");
        Console.WriteLine("Carried clipboard PASS");
    }

    static void SavedCaches(string dir)
    {
        string path = Path.Combine(dir, "cached.adofai"), temp = Path.Combine(dir, ".potato-0.tmp");
        File.WriteAllText(path, ChartText("\"version\":19,\"bpm\":120", new string[0], new string[0], 12000));
        File.Copy(path, temp);
        using (var file = File.OpenRead(temp))
            Check(ChartBinaryCache.Open(file, File.GetLastWriteTimeUtc(temp), false, default) == null, "cache of a temporary save");
        string bin;
        using (var file = File.OpenRead(path))
            bin = (string)AccessTools.Field(typeof(ChartBinaryCache), "path").GetValue(ChartBinaryCache.Open(file, File.GetLastWriteTimeUtc(path), true, default));
        Directory.CreateDirectory(Path.GetDirectoryName(bin));
        string old = bin + "." + Guid.NewGuid().ToString("N"), fresh = bin + "." + Guid.NewGuid().ToString("N");
        File.WriteAllText(old, "");
        File.WriteAllText(fresh, "");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
        try
        {
            using (Open(path)) { }
            Check(System.Threading.SpinWait.SpinUntil(() => File.Exists(bin) && !File.Exists(old), 5000) && File.Exists(fresh), "cut off cache files");
        }
        finally { File.Delete(old); File.Delete(fresh); }
        WaitForCache(path);
        File.Delete(bin);
        Console.WriteLine("Caches of saves PASS");
    }

    // Decorations that stick to a tile read it in every frame, also while a worker rewrites the tiles.
    static void ReadDuringRebuild(string dir)
    {
        string path = Path.Combine(dir, "rebuild.adofai");
        File.WriteAllText(path, ChartText("\"version\":19,\"bpm\":120", new[] { "{\"floor\":3,\"eventType\":\"Twirl\"}" }, new string[0], 100000));
        using var d = Open(path);
        Project(d);
        using var edit = d.Begin(d.Revision, LogicalSelection.Range(1, 1), true);
        edit.SetAngle(1, 90);
        var job = d.Commit(edit, Clock(d), default, (_, _) => { }, e => throw e);
        Check(job.MoveNext(), "rebuild on a worker");
        d.ReadEditor(100000, E.None, out var during);
        Run(job);
        d.ReadEditor(100000, E.None, out var after);
        Check(during.Pose.Position == after.Pose.Position && during.Pose.Color == after.Pose.Color, "tile read during a rebuild");
        Console.WriteLine("Tiles read during a rebuild PASS");
    }

    static void ChangedFiles(string dir)
    {
        string path = Path.Combine(dir, "files.adofai");
        File.WriteAllText(path, ChartText("\"version\":19,\"bpm\":120", new[] {
            "{\"floor\":2,\"eventType\":\"MoveDecorations\",\"duration\":1,\"tag\":\"a\",\"decorationImage\":\"b.png\"}",
            "{\"floor\":3,\"eventType\":\"PlaySound\",\"hitsound\":\"c.ogg\"}" }, new[] { Row("a", 1) }));
        using var d = Open(path);
        Project(d);
        EditImpact Edit(Action<IEditorEdit> change)
        {
            var edit = d.Begin(d.Revision, LogicalSelection.Range(1, 1), true);
            change(edit);
            return Commit(d, edit);
        }
        void Put(IEditorEdit edit, int floor, E type, bool decoration, string name, object value)
        {
            long key = d.RowAt(floor, type, decoration, 0).Key;
            var row = d.EditCopy(key);
            row[name] = value;
            edit.Put(key, 0, row, decoration);
        }
        Check(!Edit(e => e.Splice(1, 0, new[] { 90f })).Files && !Commit(d, d.History(false)).Files && !Commit(d, d.History(true)).Files &&
            d.Facade.decorations.Single().floor == 2, "a new tile needs no file");
        Check(!Edit(e => Put(e, 3, E.MoveDecorations, false, "duration", 2f)).Files, "event without a new file");
        var events = d.Facade.levelEvents;
        Check(!Edit(e => Put(e, 2, E.AddDecoration, true, "depth", 9)).Files, "decoration without a new file");
        Check(ReferenceEquals(events, d.Facade.levelEvents), "a decoration edit copies no events");
        Check(Edit(e => Put(e, 3, E.MoveDecorations, false, "decorationImage", "d.png")).Files && Commit(d, d.History(false)).Files, "new image of an event");
        Check(Edit(e => Put(e, 4, E.PlaySound, false, "hitsound", "e.ogg")).Files, "new sound");
        Check(Edit(e => Put(e, 2, E.AddDecoration, true, "decorationImage", "f.png")).Files, "new image of a decoration");
        Check(Edit(e => e.Splice(4, 1, Array.Empty<float>())).Files, "sound of a deleted tile");
        var song = d.SettingsCopy(E.SongSettings);
        song["songFilename"] = "g.ogg";
        Check(Edit(e => e.Settings(song)).Files, "new song");
        Console.WriteLine("Changed files PASS");
    }

    // Older rows have no parallax. The game derives it from the depth.
    static void ImpliedFields(string dir)
    {
        string path = Path.Combine(dir, "implied.adofai"), saved = path + ".saved";
        string text = Row("t", 20).Replace("AddDecoration", "AddText").Replace("\"decorationImage\":\"a.png\"", "\"decText\":\"x\"");
        File.WriteAllText(path, ChartText("\"version\":13,\"bpm\":120", new string[0], new[] { Row("a", 20), text }));
        using var d = Open(path);
        Project(d);
        var before = d.Facade.decorations.Select(e => e["parallax"]).ToArray();
        foreach (var type in new[] { E.AddDecoration, E.AddText })
        {
            long key = d.RowAt(1, type, true, 0).Key;
            var value = d.EditCopy(key);
            value["depth"] = 70;
            var edit = d.Begin(d.Revision, LogicalSelection.Range(1, 1), true);
            edit.Put(key, -1, value, true);
            Commit(d, edit);
        }
        Check(d.Facade.decorations.Select(e => e["parallax"]).OrderBy(p => p.ToString()).SequenceEqual(before.OrderBy(p => p.ToString())), "depth edit keeps the parallax");
        d.WriteTemp(saved, d.Revision, default);
        using var reopened = Open(saved);
        Check(reopened.Facade.decorations.All(e => e.GetInt("depth") == 70) && !before.Contains(new UnityEngine.Vector2(70, 70)) &&
            reopened.Facade.decorations.Select(e => e["parallax"]).OrderBy(p => p.ToString()).SequenceEqual(before.OrderBy(p => p.ToString())),
            "reopened parallax " + string.Join(" ", reopened.Facade.decorations.Select(e => e["parallax"])) + " was " + string.Join(" ", before));
        Console.WriteLine("Implied fields PASS");
    }

    static void Archives(string dir)
    {
        string zip = Path.Combine(dir, "My song.zip");
        var assembly = System.Reflection.Assembly.Load("System.IO.Compression, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089");
        var archive = assembly.GetType("System.IO.Compression.ZipArchive", true);
        using (var file = File.Create(zip))
        using (var output = (IDisposable)Activator.CreateInstance(archive, file, Enum.ToObject(assembly.GetType("System.IO.Compression.ZipArchiveMode", true), 1)))
            foreach (string name in new[] { "backup.adofai", ".hidden.adofai", "main.adofai", "sub/a.png", "sub/level.adofai" })
            {
                object entry = archive.GetMethod("CreateEntry", new[] { typeof(string) }).Invoke(output, new object[] { name });
                using var stream = (Stream)entry.GetType().GetMethod("Open").Invoke(entry, null);
                stream.WriteByte(65);
            }
        foreach (string expected in new[] { "My song", "My song0" })
        {
            string chart = EditorSession.Extract(zip, false, out string folder, default);
            Check(folder == Path.Combine(dir, expected) && chart == Path.Combine(folder, "main.adofai") &&
                File.Exists(Path.Combine(folder, "sub", "a.png")), "archive unpacked to " + folder);
        }
        EditorSession.Extract(zip, true, out string temp, default);
        Check(!temp.StartsWith(dir), "download unpacked to " + temp);
        Directory.Delete(temp, true);
        Console.WriteLine("Archives PASS");
    }

    static string ChartText(string settings, IEnumerable<string> actions, IEnumerable<string> decorations, int floors = 4) =>
        "{\"settings\":{" + settings + "},\"angleData\":[" + string.Join(",", Enumerable.Repeat("0", floors)) + "],\"actions\":[" +
        string.Join(",", actions) + "],\"decorations\":[" + string.Join(",", decorations) + "]}";

    static void BackupBesideEdits(string dir)
    {
        string path = Path.Combine(dir, "backup-source.adofai"), before = path + ".1", late = path + ".2", after = path + ".3";
        File.WriteAllText(path, ChartText("\"version\":19,\"bpm\":120", new[] { "{\"floor\":2,\"eventType\":\"Twirl\"}" }, new[] { Row("a", 1) }));
        using var d = Open(path);
        Project(d);
        d.WriteTemp(before, d.Revision, default);
        var write = d.Snapshot();
        var edit = d.Begin(d.Revision, LogicalSelection.Range(1, 1), true);
        edit.SetAngle(2, 45);
        edit.Splice(3, 1, new[] { 90f, 180f });
        edit.Remove(d.RowAt(1, E.AddDecoration, true, 0).Key);
        Commit(d, edit);
        write(late, default);
        d.WriteTemp(after, d.Revision, default);
        Check(File.ReadAllBytes(late).SequenceEqual(File.ReadAllBytes(before)), "a backup holds the state it started with");
        Check(!File.ReadAllBytes(after).SequenceEqual(File.ReadAllBytes(before)), "a save holds the edit");
        Console.WriteLine("Backup beside edits PASS");
    }

    static void LoaderAndSaveOptimizations(string dir)
    {
        // StreamingChartLoader UTF-8 eventType table parity (play & editor, extensions, duplicate keys, invalid editor names).
        string playPath = Path.Combine(dir, "utf8-play.adofai");
        File.WriteAllText(playPath, ChartText("\"version\":19,\"bpm\":120", new[] {
            "{\"floor\":1,\"eventType\":\"Twirl\"}",
            "{\"floor\":2,\"eventType\":\"SetSpeed\",\"speedType\":\"Multiplier\",\"bpmMultiplier\":2}",
            "{\"floor\":3,\"eventType\":\"MoveDecorations\",\"tag\":\"a\",\"eventType\":\"MoveDecorations\"}",
            "{\"floor\":3,\"eventType\":\"CustomModExtension\"}"
        }, new[] {
            "{\"eventType\":\"AddDecoration\",\"decorationImage\":\"x.png\",\"tag\":\"a\"}",
            "{\"eventType\":\"UnknownDecoExt\"}"
        }));
        using (var play = StreamingChartLoader.Scan(playPath, default, false))
        {
            Check(play.Status == LoadResult.Successful && play.TwirlCount == 1 && play.Actions.Count == 3 &&
                play.Actions[0].TypeId == (int)E.SetSpeed && play.Actions[1].TypeId == (int)E.MoveDecorations &&
                play.Actions[2].TypeId == -1 && play.Decorations.Count == 2 &&
                play.Decorations[0].TypeId == (int)E.AddDecoration && play.Decorations[1].TypeId == -1,
                "StreamingChartLoader UTF-8 play parity");
        }
        foreach (string bad in new[] { "None", "LevelSettings", "1", " " })
        {
            string badPath = Path.Combine(dir, "utf8-bad.adofai");
            File.WriteAllText(badPath, ChartText("\"version\":19,\"bpm\":120",
                new[] { $"{{\"floor\":1,\"eventType\":\"{bad}\"}}" }, Array.Empty<string>()));
            using var ed = StreamingChartLoader.Scan(badPath, default, true);
            Check(ed.Status == LoadResult.Error, "StreamingChartLoader rejects editor eventType " + bad);
        }

        // EditorSave.TryWriteRebasedFloor fast byte splice edge cases + safe fallbacks.
        var numBuf = new byte[16];
        string Rebase(string json, int floor, out bool fast)
        {
            using var ms = new MemoryStream();
            fast = EditorDocument.TryWriteRebasedFloor(ms, System.Text.Encoding.UTF8.GetBytes(json), floor, numBuf);
            return fast ? System.Text.Encoding.UTF8.GetString(ms.ToArray()) : null;
        }
        Check(Rebase("{\"floor\":10,\"eventType\":\"SetSpeed\"}", 42, out bool f1) == "{\"floor\":42,\"eventType\":\"SetSpeed\"}" && f1, "rebase leading floor");
        Check(Rebase("{\"eventType\":\"SetSpeed\",\"floor\" : -1 }", 7, out bool f2) == "{\"eventType\":\"SetSpeed\",\"floor\" : 7 }" && f2, "rebase trailing spaced floor");
        Check(Rebase("{\"note\":\"\\\"floor\\\":9\",\"sub\":{\"floor\":8},\"floor\":3,\"x\":1}", 99, out bool f3) ==
            "{\"note\":\"\\\"floor\\\":9\",\"sub\":{\"floor\":8},\"floor\":99,\"x\":1}" && f3, "rebase ignores nested/string floor");
        Rebase("{\"floor\":1,\"floor\":2,\"eventType\":\"SetSpeed\"}", 5, out bool dup);
        Check(!dup, "duplicate floor falls back");
        Rebase("{\"eventType\":\"AddDecoration\"}", 5, out bool missing);
        Check(!missing, "missing floor falls back");
        Rebase("{\"floor\":1.5,\"eventType\":\"SetSpeed\"}", 5, out bool nonInt);
        Check(!nonInt, "float floor falls back");

        // EditorCompiler slack angles[] avoids realloc on +1/-1 edits while Store.Angles trims lazily to exact Count - 1.
        string edPath = Path.Combine(dir, "slack-angles.adofai");
        File.WriteAllText(edPath, ChartText("\"version\":19,\"bpm\":120",
            new[] { "{\"floor\":2,\"eventType\":\"SetSpeed\",\"speedType\":\"Multiplier\",\"bpmMultiplier\":1.5}" },
            Array.Empty<string>(), floors: 10));
        using var doc = Open(edPath);
        Project(doc);
        var e1 = doc.Begin(doc.Revision, LogicalSelection.Range(1, 1), true);
        e1.Splice(1, 0, new[] { 90f });
        Commit(doc, e1);
        var buf1 = doc.Store.AngleBuffer;
        var e2 = doc.Begin(doc.Revision, LogicalSelection.Range(1, 1), true);
        e2.Splice(1, 0, new[] { 180f });
        Commit(doc, e2);
        Check(ReferenceEquals(buf1, doc.Store.AngleBuffer), "angles buffer reused across +1 edits without realloc");
        Check(doc.Store.Angles.Length == doc.Count - 1, "Store.Angles lazily trims to exact Count - 1");
        string savedPath = Path.Combine(dir, "slack-saved.adofai");
        doc.WriteTemp(savedPath, doc.Revision, default);
        using var reloaded = StreamingChartLoader.Scan(savedPath, default, true);
        Check(reloaded.Status == LoadResult.Successful && reloaded.Actions.Count == 1 && reloaded.Actions[0].Floor == 4,
            "rebased action floor saved and reloaded cleanly");
        Console.WriteLine("Loader and save optimizations PASS");
    }
}
