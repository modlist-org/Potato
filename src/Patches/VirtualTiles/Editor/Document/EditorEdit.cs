using System;
using System.Collections.Generic;
using ADOFAI;
using UnityEngine;
using E = ADOFAI.LevelEventType;

namespace Potato;

internal sealed partial class EditorDocument
{
    private const Dirty Geometry = Dirty.Path | Dirty.Position | Dirty.Timing | Dirty.Style | Dirty.Bounds | Dirty.Icons;
    private const Dirty All = Geometry | Dirty.Program | Dirty.Assets | Dirty.Decorations;
    private Clipboard clipboard;
    internal void Inherit(EditorDocument old) => clipboard = old.clipboard;

    private sealed class Clipboard
    {
        internal List<Page> Pages = new();
        internal List<Item> Decorations = new();
        internal bool EventsOnly;
        internal int Count;
    }

    private sealed class Edit : IEditorEdit
    {
        internal EditorDocument Owner;
        internal State Work;
        internal readonly long Revision;
        internal readonly EditorSelection Before;
        internal readonly bool ClearRedo;
        internal EditorSelection After;
        internal int First = int.MaxValue, End;
        internal Dirty Mask;
        internal Clipboard Clip;
        internal Record History;
        internal bool Redo, Submitted;
        internal long NextKey;
        private readonly HashSet<Page> owned = new();

        internal Edit(EditorDocument doc, EditorSelection before, bool clearRedo)
        {
            Owner = doc; Work = doc.current; Revision = doc.Revision;
            NextKey = doc.nextKey;
            Before = After = before; ClearRedo = clearRedo;
        }

        internal long Reserve(int n)
        {
            long key = NextKey;
            NextKey = checked(key + n);
            return key;
        }

        private void Check()
        {
            if (Submitted || Owner == null || History != null) throw new InvalidOperationException("Closed edit");
            Owner.CheckRevision(Revision);
        }

        private void Change(int first, int end, Dirty mask)
        {
            Check();
            if (Work == Owner.current) Work = Work.Fork();
            First = Math.Min(First, Math.Max(0, first));
            End = Math.Max(End, end);
            Mask |= mask;
        }

        private Page Mutable(int i)
        {
            var p = Work.Pages[i];
            if (owned.Contains(p)) return p;
            p = Work.Pages[i] = p.Slice(0, p.Length);
            owned.Add(p);
            return p;
        }

        internal void Seal()
        {
            if (Work == Owner.current || History != null) return;
            foreach (var p in owned) p.Index();
            Work.Index();
            if (Work.Decorations == Owner.current.Decorations) return;
            try { Work.IndexDecorations(); }
            catch (InvalidOperationException)
            {
                // The inspector can mutate live objects before it submits the draft.
                int index = 0;
                foreach (var row in Owner.current.Decorations)
                    if (row.Value.info.isActive)
                    {
                        var live = Owner.Facade.decorations[index++];
                        if (live.floor != row.Floor || !Same(live, row.Value)) Restore(live, row.Copy(row.Floor));
                    }
                if (Work.Settings != Owner.current.Settings) Owner.PublishFacade(Owner.current, false, false, true);
                throw;
            }
        }

        public void SetAngle(int floor, float degrees)
        {
            Check();
            if (floor < 1 || !float.IsFinite(degrees)) throw new ArgumentOutOfRangeException(nameof(floor));
            int i = Work.Locate(floor), local = floor - Work.First[i];
            if (Work.Pages[i].Angles[local] == degrees) return;
            Change(floor - 1, floor + 1, Geometry);
            if (Work.LegacyPath != null) { Work.LegacyPath = null; First = 0; }
            Mutable(i).Angles[local] = degrees;
        }

        private int Split(int floor)
        {
            if (floor == Work.Count) return Work.Pages.Count;
            int i = Work.Locate(floor);
            int left = floor - Work.First[i];
            if (left == 0) return i;
            var p = Work.Pages[i];
            var a = p.Slice(0, left);
            var b = p.Slice(left, p.Length - left);
            Work.Pages[i] = a; Work.Pages.Insert(i + 1, b);
            owned.Add(a); owned.Add(b);
            Work.Index();
            return i + 1;
        }

        public void Splice(int firstFloor, int removeCount, IReadOnlyList<float> angles)
        {
            Check();
            int n = angles?.Count ?? 0;
            ValidateRange(firstFloor, removeCount, n);
            if (n == 0 && removeCount == 0) return;
            var pages = new List<Page>();
            for (int i = 0; i < n;)
            {
                int length = Math.Min(Block, n - i);
                var p = new Page(length, Reserve(length));
                for (int j = 0; j < length; j++)
                {
                    float angle = angles[i++];
                    if (!float.IsFinite(angle)) throw new ArgumentException("Invalid angle");
                    p.Angles[j] = angle;
                }
                pages.Add(p);
            }
            Replace(firstFloor, removeCount, pages, n);
        }

        private void ValidateRange(int floor, int remove, int add)
        {
            if (floor < 1 || floor > Work.Count || remove < 0 || remove > Work.Count - floor)
                throw new ArgumentOutOfRangeException(nameof(floor));
            if (checked(Work.Count - remove + add) < 1 || (long)add * 4 > Budget)
                throw new InvalidOperationException("Splice exceeds history budget");
        }

        private void Replace(int floor, int remove, List<Page> pages, int add)
        {
            ValidateRange(floor, remove, add);
            Change(floor - 1, Work.Count, All);
            if (Work.LegacyPath != null) { Work.LegacyPath = null; First = 0; }
            int a = Split(floor), b = Split(floor + remove);
            Work.Pages.RemoveRange(a, b - a);
            Work.Pages.InsertRange(a, pages);
            foreach (var p in pages) owned.Add(p);
            Work.Index();
            // The same list tells the commit that no decoration moved.
            List<Item> rows = Work.Decorations, moved = null;
            for (int i = 0; i < rows.Count; i++)
            {
                int id = rows[i].Floor;
                if (id < floor) continue;
                id = id < floor + remove ? floor : checked(id - remove + add);
                if (id != rows[i].Floor) (moved ??= new List<Item>(rows))[i] = rows[i].At(id);
            }
            if (moved != null) Work.Decorations = moved;
            if (After.Focus >= Work.Count || After.Anchor >= Work.Count) SelectSingle(Math.Min(floor, Work.Count - 1));
        }

        private void SelectSingle(int id) => After = new EditorSelection { Anchor = id, Focus = id, Count = 1,
            Runs = new[] { new EditSpan { First = id, End = id + 1 } } };

        private List<Item> At(int floor)
        {
            int i = Work.Locate(floor), local = floor - Work.First[i];
            var p = Work.Pages[i];
            var items = new List<Item>();
            if (p.Has(local)) items.Add(new Item(local, p.Key(local)));
            for (int j = p.Lower(local); j < p.Rows.Count && p.Rows[j].Floor == local; j++) items.Add(p.Rows[j]);
            return items;
        }

        private void Set(int floor, List<Item> items, E type)
        {
            Dirty mask = type is E.EditorComment or E.Bookmark ? Dirty.Program | Dirty.Icons :
                (Geometry & ~Dirty.Path) | Dirty.Program;
            if (EventRouteTable.Route(type) != VirtualEventRoute.Data || type is E.SetHitsound or E.SetHoldSound or E.ColorTrack or E.ChangeTrack)
                mask |= Dirty.Assets;
            int i = Work.Locate(floor), local = floor - Work.First[i];
            var rows = Work.Pages[i];
            int index = rows.Lower(local), end = rows.Lower(local + 1);
            // Bulk paste can remove a planet change even when the new list has none.
            bool planets = type == E.MultiPlanet;
            if (type == E.None)
            {
                planets = items.Exists(row => row.Type == E.MultiPlanet);
                for (int j = index; !planets && j < end; j++) planets = rows.Rows[j].Type == E.MultiPlanet;
            }
            Change(planets ? floor - 1 : floor, floor + 1, mask);
            var p = Mutable(i);
            p.Rows.RemoveRange(index, end - index);
            bool simple = items.Count == 1 && items[0].Value == null;
            p.Bit(local, simple ? items[0].Key : 0);
            if (!simple)
                for (int j = 0; j < items.Count; j++) p.Rows.Insert(index + j, items[j].At(local));
        }

        private void Decorations()
        {
            Change(0, Work.Count, Dirty.Decorations | Dirty.Assets | Dirty.Program);
            if (Work.Decorations == Owner.current.Decorations) Work.Decorations = new List<Item>(Work.Decorations);
        }

        public void Remove(long key)
        {
            Check();
            var item = Work.Find(key, out int id, out bool decoration, out int order);
            if (decoration) { Decorations(); Work.Decorations.RemoveAt(order); return; }
            var list = At(id);
            list.RemoveAt(order);
            Set(id, list, item.Type);
        }

        private bool Allowed(int floor, E type, List<Item> items, LevelEventInfo info)
        {
            if (floor == 0 && !(info ?? GCS.levelEventsInfo[type.ToString()]).allowFirstFloorCheck) return false;
            if (type == E.FreeRoam && floor == Work.Count - 1) return false;
            E conflict = type switch
            {
                E.Pause => E.Hold, E.Hold => E.Pause, E.Twirl => E.FreeRoam, E.FreeRoam => E.Twirl, _ => E.None
            };
            foreach (var row in items)
                if (row.Type == conflict || row.Type == type && EditorConstants.soloTypes.Contains(type)) return false;
            return true;
        }

        public long Put(long key, int order, LevelEvent value, bool decoration, Item source = default)
        {
            Check();
            if (value == null || value.info == null || value.info.type != value.eventType ||
                value.IsDecoration != decoration || !value.info.taroDLCCheck ||
                EventRouteTable.Route(value.eventType) == VirtualEventRoute.Settings || order < -1)
                throw new ArgumentException("Invalid editor event");
            int floor = value.floor;
            E type = value.eventType;
            int prev = -1, priorOrder = -1;
            Item old = source;
            if (source.Value != null && (!decoration || key != 0 || source.Type != type))
                throw new ArgumentException("Incompatible decoration clipboard");
            if (key != 0)
            {
                old = Work.Find(key, out prev, out bool wasDecoration, out priorOrder);
                if (wasDecoration != decoration || old.Type != type) throw new ArgumentException("Incompatible row");
            }
            if (!decoration) Work.Locate(floor);
            else if (floor < -1) throw new ArgumentOutOfRangeException(nameof(floor));
            var list = decoration ? null : At(floor);
            bool insert = key == 0 || prev != floor;
            if (!decoration && insert)
            {
                if (key == 0 && EditorConstants.toggleableTypes.Contains(type))
                    foreach (var item in list)
                        if (item.Type == type) { Remove(item.Key); return 0; }
                if (!Allowed(floor, type, list, value.info)) throw new InvalidOperationException($"Cannot place {type} at {floor}");
            }
            value = Clone(value);
            if (!decoration && key == 0) Defaults(value);
            bool simple = type == E.Twirl && value.active && value.visible && !value.locked && old.Raw == null &&
                value.Encode().Count == 2;
            var bytes = simple ? null : EncodeAction(value, old);
            if (key != 0 && prev == floor && (order == priorOrder || order == -1 &&
                priorOrder == (decoration ? Work.Decorations.Count : list.Count) - 1) &&
                (simple && old.Raw == null || Same(value, old.Value))) return key;
            if (key != 0)
            {
                if (decoration || prev != floor) Remove(key);
                else list.RemoveAt(priorOrder);
            }
            else key = Reserve(1);
            var row = new Item(floor, key, simple ? null : value, bytes);
            if (decoration)
            {
                Decorations();
                list = Work.Decorations;
            }
            list.Insert(order < 0 ? list.Count : prev >= 0 && prev != floor ? Math.Min(list.Count, order) : order, row);
            if (!decoration) Set(floor, list, type);
            return key;
        }

        private void Defaults(LevelEvent value)
        {
            int id = value.floor;
            if (value.eventType == E.FreeRoam && !At(id + 1).Exists(r => r.Type == E.PositionTrack))
            {
                Owner.Store.Read(id, out var f);
                var position = new LevelEvent(id + 1, E.PositionTrack);
                position["positionOffset"] = new Vector2(4 * Mathf.Sin((float)f.ExitAngle), 4 * Mathf.Cos((float)f.ExitAngle));
                position.disabled["positionOffset"] = position.disabled["opacity"] = false;
                Put(0, -1, position, false);
                var camera = new LevelEvent(id + 1, E.MoveCamera);
                camera.disabled["relativeTo"] = false;
                camera["relativeTo"] = CamMovementType.Player;
                Put(0, -1, camera, false);
            }
            if (value.eventType == E.SetFilterAdvanced) value["isNewlyAdded"] = true;
            if (value.eventType == E.SetHitsound && value.GetInt("hitsoundVolume") == 100)
            {
                for (int i = Work.Locate(id); i >= 0; i--)
                {
                    var p = Work.Pages[i];
                    if (!owned.Contains(p) && !p.Types.ContainsKey(E.SetHitsound)) continue;
                    for (int j = p.Rows.Count - 1; j >= 0; j--)
                    {
                        var r = p.Rows[j];
                        if (Work.First[i] + r.Floor >= id || r.Type != E.SetHitsound || !r.Active ||
                            !Equals(r.Value["gameSound"], value["gameSound"])) continue;
                        value["hitsoundVolume"] = r.Value["hitsoundVolume"];
                        return;
                    }
                }
            }
        }

        private static bool Same(LevelEvent value, LevelEvent old)
        {
            if (old == null || old.active != value.active || old.locked != value.locked || old.visible != value.visible ||
                value.GetData().Count != old.GetData().Count || old.disabled.Count != value.disabled.Count) return false;
            foreach (var pair in value.disabled)
                if (!old.disabled.TryGetValue(pair.Key, out bool off) || off != pair.Value) return false;
            foreach (var pair in value.GetData())
                if (!old.GetData().TryGetValue(pair.Key, out var v) || !Equals(pair.Value, v) &&
                    (pair.Value is not System.Collections.IEnumerable || Json(pair.Value) != Json(v))) return false;
            return true;
        }

        public void Settings(LevelEvent value)
        {
            Check();
            int i = Array.FindIndex(Work.Settings, v => v.eventType == value.eventType);
            if (i < 0 || value.info == null || value.info.type != value.eventType) throw new ArgumentException("Invalid settings");
            var old = Work.Settings[i];
            if (Same(value, old)) return;
            if (value.eventType == E.LevelSettings && RDEditorUtils.CheckModsDependency(value["requiredMods"] as object[]))
                throw new InvalidOperationException("Required mods missing");
            Change(0, Work.Count, All);
            Work.Settings = (LevelEvent[])Work.Settings.Clone();
            Work.Settings[i] = Clone(value);
            if (i < 6) Work.SettingsRaw = Owner.EncodeSettings(Work.Settings, Work.SettingsRaw, value, old);
        }

        private static IEnumerable<EditSpan> Runs(EditorSelection selection, int count)
        {
            if (selection.Count <= 0) yield break;
            if (selection.Runs != null)
            {
                foreach (var run in selection.Runs) yield return run;
            }
            else if (selection.Bits != null)
            {
                int i = 0;
                while (i < count)
                {
                    if (!VirtualRegionRecord.Contains(selection.Bits, i)) { i++; continue; }
                    int start = i++;
                    while (i < count && VirtualRegionRecord.Contains(selection.Bits, i)) i++;
                    yield return new EditSpan { First = start, End = i };
                }
            }
            else yield return new EditSpan { First = Math.Min(selection.Anchor, selection.Focus),
                End = Math.Max(selection.Anchor, selection.Focus) + 1 };
        }

        public void Copy(in EditorSelection source, bool eventsOnly, bool sameType, bool decorations)
        {
            Check();
            var clip = new Clipboard { EventsOnly = eventsOnly };
            long bytes = 0;
            foreach (var run in Runs(source, Work.Count))
            {
                if (run.First < 0 || run.First >= run.End || run.End > Work.Count) throw new ArgumentException("Invalid selection");
                if (decorations)
                    foreach (var row in Work.Decorations)
                        if (row.Floor >= run.First && row.Floor < run.End && row.Value.Get<DecPlacementType>("relativeTo") == DecPlacementType.Tile)
                        {
                            clip.Decorations.Add(row.At(clip.Count + row.Floor - run.First));
                            bytes += PayloadSize(row);
                        }
                for (int id = run.First; id < run.End;)
                {
                    int i = Work.Locate(id), local = id - Work.First[i];
                    var p = Work.Pages[i];
                    int n = Math.Min(p.Length - local, run.End - id);
                    bool filter = eventsOnly && source.Tab != E.None;
                    if (filter || local != 0 || n != p.Length || owned.Contains(p)) p = p.Slice(local, n);
                    if (filter)
                    {
                        var type = source.Tab;
                        long key = source.EventKey;
                        p.Rows.RemoveAll(r => r.Type != type || !sameType && key != 0 && key != r.Key);
                        for (int j = 0; j < n; j++)
                            if (p.Has(j) && (type != E.Twirl || !sameType && key != 0 && key != p.Key(j))) p.Bit(j, 0);
                    }
                    bytes += p.Bytes;
                    foreach (var row in p.Rows) bytes += PayloadSize(row);
                    if (bytes > Budget) throw new InvalidOperationException("Clipboard exceeds 256 MiB");
                    clip.Pages.Add(p);
                    clip.Count = checked(clip.Count + n);
                    id += n;
                }
            }
            if (clip.Count == 0) throw new ArgumentException("Empty selection");
            Clip = clip;
        }

        public void Paste(in EditorSelection target, bool eventsOnly, bool overwrite, bool decorations)
        {
            Check();
            var clip = Clip ?? Owner.clipboard ?? throw new InvalidOperationException("Empty clipboard");
            long repeats = eventsOnly && clip.Count == 1 ? target.Count : 1;
            if (decorations && checked(repeats * clip.Decorations.Count) + Work.Decorations.Count > 1000000)
                throw new InvalidOperationException("Paste limit exceeded");
            if (!eventsOnly)
            {
                if (clip.EventsOnly || target.Count != 1) throw new InvalidOperationException("Select one destination floor");
                int first = target.Focus + 1;
                Owner.Store.Read(target.Focus, out var f);
                if (Mathf.Approximately(Math.Abs(450f - (float)(f.EntryAngle * 57.295780181884766)) % 360f,
                    clip.Pages[0].Angles[0] % 360f)) throw new InvalidOperationException("Backwards paste");
                var pages = clip.Pages.ConvertAll(p => p.Slice(0, p.Length, this));
                Replace(first, 0, pages, clip.Count);
                if (decorations)
                    foreach (var row in clip.Decorations) Work.Decorations.Add(row.At(first + row.Floor, Reserve(1)));
                SelectSingle(first + clip.Count - 1);
                return;
            }
            if (checked(repeats * clip.Pages[0].Rows.Count) > 1000000) throw new InvalidOperationException("Paste limit exceeded");
            int source = 0, index = 0, pasted = 0;
            foreach (var run in Runs(target, Work.Count))
            {
                int end = target.Count == 1 ? (int)Math.Min(Work.Count, (long)run.First + clip.Count) : run.End;
                for (int id = run.First; id < end; id++)
                {
                    if (index == clip.Pages.Count) return;
                    var p = clip.Pages[index];
                    int at = p.Lower(source);
                    bool simple = p.Has(source);
                    bool attached = clip.Decorations.Exists(r => r.Floor == pasted);
                    if (simple || attached || at < p.Rows.Count && p.Rows[at].Floor == source)
                    {
                        var items = overwrite ? new List<Item>() : At(id);
                        if (simple && Allowed(id, E.Twirl, items, null)) items.Add(new Item(0, Reserve(1)));
                        while (at < p.Rows.Count && p.Rows[at].Floor == source)
                        {
                            var row = p.Rows[at++];
                            if (Allowed(id, row.Type, items, row.Value?.info)) items.Add(row.At(0, Reserve(1)));
                        }
                        Set(id, items, E.None);
                        Mask |= Dirty.Assets;
                        if (decorations && attached)
                        {
                            Decorations();
                            foreach (var row in clip.Decorations)
                                if (row.Floor == pasted) Work.Decorations.Add(row.At(id, Reserve(1)));
                        }
                    }
                    if (clip.Count == 1) continue;
                    pasted++;
                    if (++source == p.Length) { source = 0; index++; }
                }
            }
        }

        public void Select(in EditorSelection after)
        {
            Check();
            if (after.Count < 0 || after.Count > Work.Count || after.Count > 0 &&
                ((uint)after.Anchor >= Work.Count || (uint)after.Focus >= Work.Count || after.Runs != null && after.Bits != null))
                throw new ArgumentException("Invalid selection");
            After = after;
        }
        public void Dispose() { Owner = null; Work = null; Clip = null; owned.Clear(); }
    }
}
