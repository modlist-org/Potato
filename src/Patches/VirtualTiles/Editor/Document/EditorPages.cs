using System;
using System.Collections.Generic;
using System.Threading;
using ADOFAI;
using E = ADOFAI.LevelEventType;

namespace Potato;

internal sealed partial class EditorDocument : IEditorDocument
{
    private const int Block = 4096;
    private const long Budget = 256L << 20;
    private long nextKey = 1;
    private long Reserve(int n)
    {
        long key = nextKey;
        nextKey = checked(key + n);
        return key;
    }

    // A row whose table is built when something first reads it. For a decoration that is the document's private copy, and the
    // game got the first one. A move has no table yet, only an outline that gets it.
    internal sealed class Later
    {
        internal readonly E Type;
        private readonly byte[] source;
        private readonly int typeId;
        private readonly EventRowReader reader;
        private readonly LevelEvent published;
        private LevelEvent value;
        private bool handed;
        internal readonly string Tag;

        internal Later(EventRowReader reader, byte[] source, int typeId, LevelEvent published, string tag = null) =>
            (this.reader, this.source, this.typeId, this.published, Type, Tag) = (reader, source, typeId, published, published.eventType, tag);

        internal LevelEvent Outline => Tag == null ? null : published;

        internal bool InGame => published.info.isActive;

        // Once. The game may change it from then on.
        internal LevelEvent Publish()
        {
            var result = handed ? null : published;
            handed = true;
            return result;
        }

        internal LevelEvent Value
        {
            get
            {
                if (Volatile.Read(ref value) is { } ready) return ready;
                lock (reader)
                {
                    if (value != null) return value;
                    var full = reader.Read(source, typeId) ?? throw new InvalidOperationException("Chart row changed");
                    if (Tag != null)
                    {
                        EventData.Fill(published, full);
                        full = published;
                    }
                    Volatile.Write(ref value, full);
                    return full;
                }
            }
        }
    }

    // Floor is page-relative for actions and absolute for the separate decoration vector.
    internal readonly struct Item
    {
        internal readonly int Floor;
        internal readonly long Key;
        private readonly LevelEvent value;
        internal readonly byte[] Raw;
        internal readonly Later Later;
        internal LevelEvent Value => value ?? Later?.Value;
        internal E Type => Later?.Type ?? value?.eventType ?? E.Twirl;
        // Good for the type, floor and switches of a row, without building its table.
        internal LevelEvent Outline => value ?? Later?.Outline ?? Value;
        // What exists of a row without building its table.
        internal LevelEvent Built => value ?? Later?.Outline;
        internal bool Active => Outline == null || Outline.active && Outline.info.isActive;

        internal Item(int floor, long key, LevelEvent value = null, byte[] raw = null, Later later = null) =>
            (Floor, Key, this.value, Raw, Later) = (floor, key, value, raw, later);
        internal Item At(int floor, long key = 0) => new(floor, key == 0 ? Key : key, value, Raw, Later);
        internal EditorRow Row(int floor, int order, bool decoration = false) =>
            new() { Floor = floor, Order = order, Key = Key, Type = Type, Decoration = decoration };

        internal LevelEvent Copy(int floor)
        {
            var copy = Value == null ? new LevelEvent(floor, E.Twirl) : Clone(Value);
            copy.floor = floor;
            return copy;
        }
    }

    private sealed class Page
    {
        internal readonly long Base;
        internal readonly float[] Angles;
        internal readonly ulong[] Bits;
        internal readonly List<Item> Rows = new();
        internal readonly Dictionary<int, long> Replaced = new();
        internal readonly Dictionary<E, List<int>> Types = new();
        internal readonly Dictionary<string, List<int>> Tags = new(AsciiIgnoreCase.Instance);
        internal int Length => Angles.Length;
        internal int Simple, ActiveTwirls;
        internal long MaxAbsolute, MaxRelative, MaxEnd;
        internal long Bytes => 512L + Length * 4L + Bits.Length * 8L + Rows.Count * 96L + Replaced.Count * 48L;

        internal Page(int length, long key)
        {
            Base = key;
            Angles = new float[length];
            Bits = new ulong[(length + 63) >> 6];
        }

        internal bool Has(int i) => VirtualRegionRecord.Contains(Bits, i);
        internal long Key(int i) => Replaced.TryGetValue(i, out long key) ? key : Base + i;
        internal void Bit(int i, long key)
        {
            if (key == 0) Bits[i >> 6] &= ~(1UL << i);
            else Bits[i >> 6] |= 1UL << i;
            if (key == 0 || key == Base + i) Replaced.Remove(i);
            else Replaced[i] = key;
        }

        internal Page Slice(int start, int n, Edit duplicate = null)
        {
            var p = new Page(n, duplicate?.Reserve(n) ?? Base + start);
            Array.Copy(Angles, start, p.Angles, 0, n);
            for (int j = 0; j < p.Bits.Length; j++)
            {
                int k = (start >> 6) + j;
                ulong bits = Bits[k] >> start;
                if ((start & 63) != 0 && k + 1 < Bits.Length) bits |= Bits[k + 1] << (64 - (start & 63));
                p.Bits[j] = bits;
            }
            if ((n & 63) != 0) p.Bits[p.Bits.Length - 1] &= (1UL << n) - 1;
            if (duplicate == null)
                foreach (var pair in Replaced)
                    if ((uint)(pair.Key - start) < n) p.Replaced.Add(pair.Key - start, pair.Value);
            foreach (var row in Rows)
                if ((uint)(row.Floor - start) < n) p.Rows.Add(row.At(row.Floor - start, duplicate?.Reserve(1) ?? 0));
            return p;
        }

        internal int Lower(int floor)
        {
            int lo = 0, hi = Rows.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (Rows[mid].Floor < floor) lo = mid + 1; else hi = mid;
            }
            return lo;
        }

        internal void Index()
        {
            Simple = 0;
            foreach (ulong word in Bits)
                for (ulong b = word; b != 0; b &= b - 1) Simple++;
            ActiveTwirls = Simple;
            MaxAbsolute = MaxRelative = MaxEnd = long.MinValue;
            Types.Clear(); Tags.Clear();
            E lastType = (E)(-1);
            List<int> lastTypeList = null, lastTagList = null;
            string lastTag = null;
            for (int j = 0; j < Rows.Count; j++)
            {
                var row = Rows[j];
                var type = row.Type;
                if (type != lastType || lastTypeList == null)
                {
                    if (!Types.TryGetValue(type, out lastTypeList)) Types[type] = lastTypeList = new();
                    lastType = type;
                }
                lastTypeList.Add(j);
                if (type == E.Twirl && row.Active) ActiveTwirls++;
                if (type == E.PositionTrack && row.Value.GetTile("relativeTo") is { } tile)
                {
                    if (tile.Item2 == TileRelativeTo.End) MaxEnd = Math.Max(MaxEnd, tile.Item1);
                    else if (tile.Item2 == TileRelativeTo.Start) MaxAbsolute = Math.Max(MaxAbsolute, tile.Item1);
                    else MaxRelative = Math.Max(MaxRelative, row.Floor + (long)tile.Item1);
                }
                string tag = Tag(row);
                if (string.IsNullOrEmpty(tag)) continue;
                if (lastTagList == null || (!ReferenceEquals(tag, lastTag) && !AsciiIgnoreCase.Instance.Equals(tag, lastTag)))
                {
                    if (!Tags.TryGetValue(tag, out lastTagList)) Tags[tag] = lastTagList = new();
                    lastTag = tag;
                }
                lastTagList.Add(j);
            }
        }
    }

    private sealed class State
    {
        internal long Id;
        internal List<Page> Pages = new();
        internal List<Item> Decorations = new();
        internal Dictionary<int, List<int>> Attached = new();
        internal LevelEvent[] Settings;
        internal byte[] SettingsRaw;
        internal string LegacyPath;
        internal int[] First, Ordinal;
        internal int Count => First[Pages.Count];

        internal State Fork()
        {
            var s = (State)MemberwiseClone();
            s.Pages = new List<Page>(Pages);
            return s;
        }

        internal void Index()
        {
            First = new int[Pages.Count + 1];
            Ordinal = new int[First.Length];
            int general = 0;
            for (int i = 0; i < Pages.Count; i++)
            {
                var p = Pages[i];
                if ((general = checked(general + p.Rows.Count)) > 1000000)
                    throw new InvalidOperationException("General action limit exceeded");
                First[i + 1] = checked(First[i] + p.Length);
                Ordinal[i + 1] = checked(Ordinal[i] + p.Simple + p.Rows.Count);
            }
        }

        internal void IndexDecorations()
        {
            Attached = new();
            int lastFloor = int.MinValue;
            List<int> lastList = null;
            for (int i = 0; i < Decorations.Count; i++)
            {
                int floor = Decorations[i].Floor;
                // These are logical attachment keys, including the stock -1 sentinel, not proxy leases.
                if (floor < -1) throw new InvalidOperationException("Invalid decoration floor");
                if (floor != lastFloor || lastList == null)
                {
                    if (!Attached.TryGetValue(floor, out lastList)) Attached[floor] = lastList = new();
                    lastFloor = floor;
                }
                lastList.Add(i);
            }
        }

        internal int Locate(int floor)
        {
            if ((uint)floor >= Count) throw new ArgumentOutOfRangeException(nameof(floor));
            int i = Array.BinarySearch(First, floor);
            return i < 0 ? ~i - 1 : i;
        }

        // Where the last search ended. A command on many rows asks for neighbors.
        private int near, nearPage = -1;

        internal Item Find(long key, out int floor, out bool decoration, out int order)
        {
            if (key == 0) throw new ArgumentOutOfRangeException(nameof(key));
            decoration = false;
            if ((uint)nearPage < (uint)Pages.Count && FindIn(nearPage, key, out var found, out floor, out order)) return found;
            order = DecorationIn(near - 128, near + 128, key);
            if (order < 0) order = DecorationIn(0, Decorations.Count, key);
            if (order >= 0)
            {
                decoration = true;
                near = order; nearPage = -1;
                floor = Decorations[order].Floor;
                return Decorations[order];
            }
            for (int i = 0; i < Pages.Count; i++)
                if (FindIn(i, key, out found, out floor, out order)) { nearPage = i; return found; }
            throw new KeyNotFoundException("Unknown editor row " + key);
        }

        private int DecorationIn(int first, int end, long key)
        {
            end = Math.Min(end, Decorations.Count);
            for (int i = Math.Max(first, 0); i < end; i++) if (Decorations[i].Key == key) return i;
            return -1;
        }

        private bool FindIn(int i, long key, out Item found, out int floor, out int order)
        {
            var p = Pages[i];
            long n = key - p.Base;
            order = 0;
            if ((ulong)n < (ulong)p.Length && p.Has((int)n) && p.Key((int)n) == key)
            {
                floor = First[i] + (int)n;
                found = new Item((int)n, key);
                return true;
            }
            foreach (var pair in p.Replaced)
                if (pair.Value == key)
                {
                    floor = First[i] + pair.Key;
                    found = new Item(pair.Key, key);
                    return true;
                }
            for (int j = 0; j < p.Rows.Count; j++)
            {
                found = p.Rows[j];
                if (found.Key != key) continue;
                floor = First[i] + found.Floor;
                order = j - p.Lower(found.Floor);
                return true;
            }
            found = default;
            floor = 0;
            return false;
        }

        // Future references use raw coordinates. Earlier references consume the committed offset.
        internal int DependencyStart(int first, bool lengthChanged)
        {
            int result = first;
            for (int i = 0; i < Pages.Count && First[i] < result; i++)
            {
                var p = Pages[i];
                if (lengthChanged && p.Types.TryGetValue(E.Checkpoint, out var checkpoints))
                    result = Math.Min(result, First[i] + p.Rows[checkpoints[0]].Floor);
                if (p.MaxAbsolute < first && p.MaxRelative + First[i] < first &&
                    (p.MaxEnd == long.MinValue || !lengthChanged && p.MaxEnd + Count - 1 < first)) continue;
                if (!p.Types.TryGetValue(E.PositionTrack, out var positions)) continue;
                foreach (int j in positions)
                {
                    var row = p.Rows[j];
                    int host = First[i] + row.Floor;
                    if (host >= result) break;
                    var tile = row.Value.GetTile("relativeTo");
                    if (tile == null || !row.Active || row.Value.disabled.TryGetValue("positionOffset", out bool off) && off) continue;
                    long target = tile.Item1 + (tile.Item2 == TileRelativeTo.End ? Count - 1L :
                        tile.Item2 == TileRelativeTo.Start ? 0L : host);
                    if (target >= first || lengthChanged && tile.Item2 == TileRelativeTo.End) result = host;
                }
            }
            return result;
        }
    }

    private State current;
    public int Count => current.Count;
    public long StateId => current.Id;
    public long SavedStateId { get; private set; }
    public long Revision { get; private set; }
    public LevelData Facade { get; private set; }
    public VirtualFloorStore Store { get; private set; }

    public LevelEvent SettingsCopy(E type)
    {
        foreach (var setting in current.Settings)
            if (setting.eventType == type) return Clone(setting);
        throw new ArgumentOutOfRangeException(nameof(type));
    }

    public float AngleOf(int floor)
    {
        if (floor == 0) throw new ArgumentOutOfRangeException(nameof(floor));
        int i = current.Locate(floor);
        return current.Pages[i].Angles[floor - current.First[i]];
    }

    public int CountRows(int floor, E type, bool decoration)
    {
        return Rows(floor, type, decoration, -1, out _);
    }

    public EditorRow RowAt(int floor, E type, bool decoration, int index)
    {
        if (index < 0 || Rows(floor, type, decoration, index, out var result) <= index)
            throw new ArgumentOutOfRangeException(nameof(index));
        return result;
    }

    private int Rows(int floor, E type, bool decoration, int index, out EditorRow result)
    {
        int n = 0;
        result = default;
        if (decoration)
        {
            if (current.Attached.TryGetValue(floor, out var attached))
                foreach (int j in attached)
                {
                    var row = current.Decorations[j];
                    if (type != E.None && row.Type != type) continue;
                    if (n++ == index) { result = row.Row(floor, j, true); break; }
                }
            return n;
        }
        int i = current.Locate(floor);
        var page = current.Pages[i];
        int offset = floor - current.First[i];
        if (page.Has(offset))
        {
            result = new Item(offset, page.Key(offset)).Row(floor, 0);
            return type is E.None or E.Twirl ? 1 : 0;
        }
        int first = page.Lower(offset);
        if (type == E.None)
        {
            n = page.Lower(offset + 1) - first;
            if ((uint)index < (uint)n) result = page.Rows[first + index].Row(floor, index);
            return n;
        }
        for (int j = first; j < page.Rows.Count && page.Rows[j].Floor == offset; j++)
        {
            var row = page.Rows[j];
            if (type != E.None && row.Type != type) continue;
            if (n++ == index) { result = row.Row(floor, j - first); break; }
        }
        return n;
    }

    public LevelEvent EditCopy(long key) => current.Find(key, out int floor, out _, out _).Copy(floor);
    // In list order.
    internal IEnumerable<EditorRow> DecorationRows(HashSet<long> keys)
    {
        var rows = current.Decorations;
        for (int i = 0; i < rows.Count; i++)
            if (keys.Contains(rows[i].Key)) yield return rows[i].Row(rows[i].Floor, i, true);
    }

    public Item DecorationSource(long key)
    {
        var row = current.Find(key, out _, out bool decoration, out _);
        return decoration ? row : throw new ArgumentException("Expected a decoration");
    }

    public int Bookmark(int floor, int signedSteps)
    {
        current.Locate(floor);
        if (signedSteps == 0) return floor;
        bool left = signedSteps < 0;
        int step = left ? -1 : 1;
        for (int i = current.Locate(floor); (uint)i < current.Pages.Count; i += step)
        {
            var p = current.Pages[i];
            if (!p.Types.TryGetValue(E.Bookmark, out var entries)) continue;
            for (int j = left ? entries.Count - 1 : 0; (uint)j < entries.Count; j += step)
            {
                var row = p.Rows[entries[j]];
                int id = current.First[i] + row.Floor;
                if (!row.Active || (left ? id >= floor : id <= floor)) continue;
                if ((signedSteps -= step) == 0) return id;
            }
        }
        return left ? 0 : Count - 1;
    }

    private static readonly EventField TagField = new("tag"), EventTagField = new("eventTag");
    private static string Tag(Item row)
    {
        if (row.Later?.Tag is { } laterTag) return laterTag;
        var e = row.Value;
        return e == null ? "" : TagField.Get<string>(e) ?? EventTagField.Get<string>(e) ?? "";
    }
    private static bool Contains(string text, string query) => text?.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;

    public int Search(string query, int offset, EditorRow[] page)
    {
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        query = query?.Trim() ?? "";
        int n = 0;
        void Add(EditorRow row)
        {
            if ((uint)(n - offset) < (page?.Length ?? 0)) page[n - offset] = row;
            n++;
        }
        if (query.StartsWith("floor:", StringComparison.OrdinalIgnoreCase))
        {
            if (!int.TryParse(query.Substring(6), out int floor) || (uint)floor >= Count) return 0;
            int count = CountRows(floor, E.None, false);
            for (int j = offset; j < count && j - offset < (page?.Length ?? 0); j++)
                page[j - offset] = RowAt(floor, E.None, false, j);
            return count;
        }
        bool type = query.StartsWith("type:", StringComparison.OrdinalIgnoreCase);
        bool tag = query.StartsWith("tag:", StringComparison.OrdinalIgnoreCase);
        bool comment = query.StartsWith("comment:", StringComparison.OrdinalIgnoreCase);
        E filter = E.None;
        if (type && !Enum.TryParse(query.Substring(5).Trim(), true, out filter)) return 0;
        if (comment) { filter = E.EditorComment; query = query.Substring(8); }
        if (tag) query = query.Substring(4);
        bool all = query.Length == 0 && !tag && !comment;
        bool simple = type ? filter == E.Twirl : tag ? query.Length == 0 : !comment && Contains("Twirl", query);
        for (int i = 0; i < current.Pages.Count; i++)
        {
            var p = current.Pages[i];
            int start = current.First[i];
            List<int> entries = null;
            if (type || comment) p.Types.TryGetValue(filter, out entries);
            if (tag && !simple) p.Tags.TryGetValue(query, out entries);
            if (simple && (all || type))
            {
                int count = all ? current.Ordinal[i + 1] - current.Ordinal[i] : p.Simple + (entries?.Count ?? 0);
                if (n + count <= offset || n - offset >= (page?.Length ?? 0)) { n += count; continue; }
            }
            if (!simple && (type || comment || tag))
            {
                if (entries == null) continue;
                int last = -1;
                foreach (int k in entries)
                {
                    var row = p.Rows[k];
                    if (comment && (!row.Active || last == row.Floor || !Contains(row.Value.GetString("comment"), query))) continue;
                    Add(row.Row(start + row.Floor, k - p.Lower(row.Floor)));
                    last = row.Floor;
                }
                continue;
            }
            int at = 0;
            for (int j = 0; j <= p.Rows.Count; j++)
            {
                int limit = j == p.Rows.Count ? p.Length : p.Rows[j].Floor;
                if (simple)
                    while (at < limit)
                    {
                        if (p.Has(at)) Add(new Item(at, p.Key(at)).Row(start + at, 0));
                        at++;
                    }
                if (j == p.Rows.Count) break;
                var row = p.Rows[j];
                if (all || (type ? row.Type == filter : tag ? Tag(row).Length == 0 :
                    Contains(row.Type.ToString(), query) || Contains(Tag(row), query) || Contains(row.Value?.GetString("comment"), query)))
                    Add(row.Row(start + row.Floor, j - p.Lower(row.Floor)));
            }
        }
        return n;
    }
}
