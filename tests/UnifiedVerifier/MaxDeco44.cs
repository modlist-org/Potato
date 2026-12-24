using System;
using System.IO;
using System.Linq;
using ADOFAI;
using Potato;

internal sealed partial class VirtualFixture
{
    static void MaxDeco44(VirtualFloorStore game, LevelData level, string path)
    {
        var store = new DecoStore(level.decorations.Count);
        int next = 0;
        foreach (var e in level.decorations)
        {
            store.At(next).Source = e;
            store.Index(next++, e.GetString("tag"));
        }
        bool[] rows = store.Classify(game, level.version < 15);
        bool Missing(string file) => !File.Exists(Path.Combine(Path.GetDirectoryName(path), file));
        for (int i = 0; i < rows.Length; i++)
            if (rows[i] && Missing(store.At(i).Source.GetString("decorationImage")))
                store.RejectRow(i, DecoStore.Reject.Missing);
        int moves = 0, peak = 0;
        foreach (var command in game.Commands)
        {
            if (command.Type != LevelEventType.MoveDecorations) continue;
            moves++;
            var e = game.Materialize(command.SourceId);
            var ids = store.Resolve(e.GetString("tag"));
            peak = Math.Max(peak, ids.Length);
            if (!e.disabled.TryGetValue("decorationImage", out bool disabled) || disabled) continue;
            string image = e.GetString("decorationImage");
            if (!string.IsNullOrEmpty(image) && Missing(image))
                foreach (int id in ids) if (rows[id]) store.RejectRow(id, DecoStore.Reject.Swap);
        }
        rows = store.CloseSlots();
        int count = rows.Count(x => x);
        if (game.Count == 4139)
        {
            // Low 12 bits of the material IDs in one stock session. Its first ID differs from the rule's, so compare steps.
            foreach (var (id, key) in new[] { (276, 784), (277, 704), (278, 628), (279, 548), (281, 392), (284, 156), (286, 0),
                (287, 4020), (339, 8), (340, 4028), (392, 20), (393, 4040), (400, 3496) })
                Check(((store.Ties[277] - store.Ties[id]) & 4095) == ((704 - key) & 4095), $"Arche tie {id}: {store.Ties[id]}");
            Check(store.TopKey(277) < store.TopKey(284), "Arche crescent order");
            Check(count == 28828 && rows.Length == 28835 && moves == 97694 && peak == 14269,
                $"Arche virtual={count} moves={moves} peak={peak}");
        }
        else
        {
            var keys = Enumerable.Range(0, rows.Length).Where(i => rows[i])
                .GroupBy(i => store.At(i).Source.Get<DecorationBlendMode>("blendMode"))
                .ToDictionary(g => g.Key, g => g.Count());
            Check(count == 1449 && keys[DecorationBlendMode.LinearDodge] == 670 &&
                keys[DecorationBlendMode.Difference] == 44 && keys[DecorationBlendMode.Screen] == 6 &&
                keys[DecorationBlendMode.Overlay] == 1 && keys[DecorationBlendMode.Multiply] == 1,
                $"DDONGSSADA {count} {string.Join(",", keys)}");
        }
        Console.WriteLine($"4.4 preflight {count} virtual / {rows.Length-count} native PASS");
    }
}
