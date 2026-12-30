using System;
using System.Collections.Generic;
using ADOFAI;
using E = ADOFAI.LevelEventType;

namespace Potato;

internal sealed partial class VirtualFloorStore
{
    private static readonly string[] ConditionalKeys = { "perfectTag", "earlyPerfectTag", "latePerfectTag",
        "veryEarlyTag", "veryLateTag", "tooEarlyTag", "tooLateTag", "lossTag", "onCheckpointTag" };
    private readonly List<VirtualEvent> commands = new();
    private readonly List<int> prep = new(), timed = new();
    private readonly Dictionary<(int, VirtualPhase), List<int>> buckets = new();
    private readonly Dictionary<int, List<long>> inputs = new();
    private readonly HashSet<int> hitboxCommands = new();
    private readonly HashSet<string> hitboxTags = new(StringComparer.Ordinal);
    private int next;
    // Whether timed still holds every timed command in the order that the compiler gave it.
    private bool ordered;
    private bool cameraLow, paused, hasManager = true;
    private double frameSong;
    internal List<VirtualEvent> Commands => commands;
    internal IReadOnlyList<long> InputTargets(long key) =>
        inputs.TryGetValue(checked((int)key), out var list) ? list : Array.Empty<long>();

    internal void SetHitboxTags(IEnumerable<string> tags)
    {
        hasManager = tags != null;
        hitboxTags.Clear();
        if (tags != null) hitboxTags.UnionWith(tags);
    }

    private void ClearEvents()
    {
        Program = null;
        commands.Clear(); prep.Clear(); timed.Clear(); buckets.Clear(); inputs.Clear(); hitboxCommands.Clear();
        next = 0;
        ordered = false;
    }

    private static bool NoneTag(string tag) => tag is "NONE" or "无" or "無" or "AUCUN" or "ŽÁDNÝ" or "NICHTS";
    private static ushort Mask(LevelEvent declaration, string tag, bool image)
    {
        if (declaration == null) return 0;
        int mask = 0;
        for (int i = 0; i < 9; i++)
        {
            string key = declaration.GetString(ConditionalKeys[i]);
            if (!image && i >= 1 && i <= 6 && (string.IsNullOrEmpty(key) || NoneTag(key)))
                key = declaration.GetString(i <= 2 ? "hitTag" : i <= 4 ? "barelyTag" : "missTag");
            if (key == tag && !NoneTag(key)) mask |= 1 << i;
        }
        return (ushort)mask;
    }

    private static readonly EventField EventTag = new("eventTag"), BackgroundImage = new("bgImage"), AngleOffset = new("angleOffset"),
        MinimumOnly = new("minVfxOnly"), DurationField = new("duration");

    // What the compiler reads of every event.
    private struct Reading
    {
        internal string Tag;
        internal float Angle, Duration;
        internal bool Minimum, Image;
    }

    // The tables lie all over the heap, so this mostly waits for memory. Several threads wait at the same time.
    private Reading[] ReadSources()
    {
        var result = new Reading[sources.Count];
        void Part(int part)
        {
            for (int i = part * 1024, end = Math.Min(result.Length, i + 1024); i < end; i++)
            {
                var e = sources[i];
                ref var to = ref result[i];
                to.Image = !string.IsNullOrEmpty(BackgroundImage.Get<string>(e));
                if (!to.Image && e.eventType is not (E.SetHitsound or E.SetHoldSound) && EventRouteTable.Route(e.eventType) is not
                    (VirtualEventRoute.Host or VirtualEventRoute.Pinned or VirtualEventRoute.Range)) continue;
                to.Tag = EventTag.Get<string>(e);
                to.Angle = AngleOffset.Get<float>(e);
                to.Duration = DurationField.Get<float>(e);
                to.Minimum = MinimumOnly.Get<bool>(e);
            }
        }
        int parts = (result.Length + 1023) / 1024;
        if (parts < 4) for (int i = 0; i < parts; i++) Part(i);
        else System.Threading.Tasks.Parallel.For(0, parts, Part);
        return result;
    }

    private void CompileEvents()
    {
        int srcCount = sources.Count;
        var read = ReadSources();
        if (commands.Capacity < srcCount + 1) commands.Capacity = srcCount + 1;
        commands.Add(new VirtualEvent { Type = E.MoveCamera, SourceId = -1, DisableIfMin = !cameraLow });
        bool checkHitbox = !hasManager || hitboxTags.Count != 0;
        bool hasInputEvents = false;
        // Most charts have no event with a background image.
        int passes = Array.Exists(read, static r => r.Image) ? 2 : 1;
        for (int pass = 0; pass < passes; pass++)
        {
            bool image = pass == 1;
            var repeat = new Dictionary<(int, string), LevelEvent>();
            var condition = new Dictionary<int, LevelEvent>();
            for (int id = 0; id < srcCount; id++)
            {
                var e = sources[id];
                if (!image && !e.active) continue;
                var type = e.eventType;
                if (type == E.SetConditionalEvents)
                {
                    if (image) condition[e.floor] = e;
                    else condition.Add(e.floor, e);
                }
                else if (type == E.RepeatEvents)
                {
                    string rtag = e.GetString("tag") ?? "";
                    if (rtag.IndexOf(' ') < 0) repeat[(e.floor, rtag)] = e;
                    else foreach (string token in rtag.Split(' ')) repeat[(e.floor, token)] = e;
                }
            }
            bool hasRepeat = repeat.Count != 0, hasCondition = condition.Count != 0;
            for (int id = 0; id < srcCount; id++)
            {
                LevelEvent e = sources[id];
                var type = e.eventType;
                bool sound = type is E.SetHitsound or E.SetHoldSound;
                if (image)
                {
                    if (!read[id].Image) continue;
                    type = E.CustomBackground;
                }
                else if (!e.active || (!sound && EventRouteTable.Route(type) is not
                    (VirtualEventRoute.Host or VirtualEventRoute.Pinned or VirtualEventRoute.Range))) continue;
                if (type == E.SetInputEvent) hasInputEvents = true;
                int floor = e.floor;
                string tag = read[id].Tag;
                LevelEvent rule = null;
                if (hasRepeat && (tag != null || image))
                {
                    string rkey = tag ?? "";
                    if (rkey.IndexOf(' ') < 0) repeat.TryGetValue((floor, rkey), out rule);
                    else
                        foreach (var token in rkey.Split(' '))
                            if (repeat.TryGetValue((floor, token), out rule)) break;
                }
                LevelEvent declaration = null;
                if (hasCondition) condition.TryGetValue(floor, out declaration);
                bool solo = !image && (sound || type is E.Checkpoint or E.KillPlayer);
                ushort mask = solo || declaration == null ? (ushort)0 : Mask(declaration, tag, image);
                int count = 0, gap = 1;
                float interval = 0;
                bool relocate = false;
                if (rule != null)
                {
                    bool beat = image || rule.Get<RepeatType>("repeatType") == RepeatType.Beat;
                    count = rule.GetInt(beat ? "repetitions" : "floorCount");
                    interval = beat ? rule.GetFloat("interval") : -1;
                    gap = rule.GetInt("gapLength");
                    relocate = !image && rule.GetBool("executeOnCurrentFloor");
                }
                if (gap < 0 || count < 0) throw new FormatException("Invalid repetition");
                if (solo || mask != 0 || image && declaration != null) count = 0;
                float baseAngle = read[id].Angle;
                float baseDur = image ? 0 : read[id].Duration;
                bool max = type == E.MoveTrack && e.GetBool("maxVfxOnly");
                bool min = read[id].Minimum;
                bool disableIfMin = max || (!min && type is E.MoveCamera or E.SetFilter && !e.GetBool("dontDisable"));
                bool hifi = max || type is E.SetFilter or E.SetFilterAdvanced or E.SetObject or E.CustomBackground or E.MoveDecorations;
                bool runOnHit = type == E.Checkpoint || sound;
                double startEffectOffset = type == E.PlaySound ? 1 : 0;
                bool tagHitbox = !image && checkHitbox && !string.IsNullOrEmpty(tag);
                bool tagManual = false;
                if (tagHitbox)
                {
                    if (tag.IndexOf(' ') < 0) tagManual = !hasManager || hitboxTags.Contains(tag);
                    else
                        foreach (string token in tag.Split(' '))
                            if (!hasManager || hitboxTags.Contains(token)) { tagManual = true; break; }
                }
                for (int k = 0; k <= count; k++)
                {
                    bool same = image || interval > 0;
                    long target = floor + (same ? 0L : (long)k * gap);
                    if (target >= Count) break;
                    if (commands.Count >= 1000000) throw new FormatException("Expanded event budget exceeded");
                    int host = relocate ? (int)target : floor;
                    float offset = same ? interval * k * 180f : relocate ? 0 :
                        (float)((entryBeat[target] - entryBeat[floor]) * 180.0);
                    float degrees = baseAngle + offset;
                    float beatSeconds = 60f / (bpm * effectPitch * speed[host]);
                    var item = new VirtualEvent
                    {
                        Key = commands.Count, SourceId = id, FloorId = host, Repeat = k, Type = type,
                        BackgroundImage = image, DegreeOffset = degrees, ConditionalMask = mask,
                        StartTime = entryTime[host] + degrees * ((float)P / 180f) / (float)P * (60f / (bpm * speed[host])),
                        StartEffectOffset = startEffectOffset,
                        Duration = image ? 0 : baseDur * beatSeconds,
                        RunOnHit = runOnHit,
                        Hifi = hifi,
                        DisableIfMax = min,
                        DisableIfMin = disableIfMin
                    };
                    if (!double.IsFinite(item.StartTime) || !float.IsFinite(item.Duration)) throw new FormatException("Invalid effect time");
                    if (mask != 0) flags[host] |= Conditional;
                    if (tagManual)
                    {
                        item.Manual = true;
                        hitboxCommands.Add((int)item.Key);
                    }
                    commands.Add(item);
                }
            }
        }
        int cmdCount = commands.Count;
        if (prep.Capacity < cmdCount) prep.Capacity = cmdCount;
        // The rows already come in floor order unless a repetition or background image follows them.
        int sorted = 1;
        while (sorted < cmdCount && commands[sorted - 1].FloorId <= commands[sorted].FloorId) sorted++;
        if (sorted >= cmdCount) for (int i = 0; i < cmdCount; i++) prep.Add(i);
        else
        {
            // Count the commands of every floor. Those of one floor keep their order.
            var places = new int[Count + 1];
            for (int i = 0; i < cmdCount; i++) places[commands[i].FloorId + 1]++;
            for (int i = 1; i < Count; i++) places[i] += places[i - 1];
            var order = new int[cmdCount];
            for (int i = 0; i < cmdCount; i++) order[places[commands[i].FloorId]++] = i;
            prep.AddRange(order);
        }
        HashSet<int> inputCommands = null;
        if (hasInputEvents)
        {
            var tagged = new Dictionary<(int, string), List<long>>();
            inputCommands = new HashSet<int>();
            for (int p = 0; p < cmdCount; p++)
            {
                int i = prep[p];
                var item = commands[i];
                if (item.SourceId < 0 || item.BackgroundImage) continue;
                string tag = read[item.SourceId].Tag;
                if (string.IsNullOrEmpty(tag)) continue;
                if (tag.IndexOf(' ') < 0)
                {
                    var key = (item.FloorId, tag);
                    if (!tagged.TryGetValue(key, out var list)) tagged[key] = list = new List<long>();
                    if (list.Count == 0 || list[list.Count - 1] != i) list.Add(i);
                }
                else
                {
                    foreach (string token in tag.Split(' '))
                    {
                        var key = (item.FloorId, token);
                        if (!tagged.TryGetValue(key, out var list)) tagged[key] = list = new List<long>();
                        if (list.Count == 0 || list[list.Count - 1] != i) list.Add(i);
                    }
                }
            }
            for (int p = 0; p < cmdCount; p++)
            {
                int i = prep[p];
                var item = commands[i];
                if (item.Type != E.SetInputEvent ||
                    !tagged.TryGetValue((item.FloorId, sources[item.SourceId].GetString("targetEventTag")), out var targets)) continue;
                inputs.Add(i, targets);
                foreach (int key in targets)
                {
                    var match = commands[key];
                    match.Manual = true;
                    commands[key] = match;
                    inputCommands.Add(key);
                }
            }
        }
        if (timed.Capacity < cmdCount) timed.Capacity = cmdCount;
        bool hasHitbox = hitboxCommands.Count != 0;
        bool hasInput = inputCommands is { Count: > 0 };
        int lastPrepFloor = int.MinValue;
        List<int> lastPrepList = null;
        for (int p = 0; p < cmdCount; p++)
        {
            int i = prep[p];
            var item = commands[i];
            int fl = item.FloorId;
            if (fl != lastPrepFloor || lastPrepList == null)
            {
                var key = (fl, VirtualPhase.Prepare);
                if (!buckets.TryGetValue(key, out lastPrepList)) buckets[key] = lastPrepList = new List<int>();
                lastPrepFloor = fl;
            }
            lastPrepList.Add(i);
            if (item.RunOnHit)
                Bucket(fl, item.Type == E.Checkpoint ? VirtualPhase.Hit : VirtualPhase.Audio, i);
            if (hasHitbox && hitboxCommands.Contains(i)) Bucket(fl, VirtualPhase.Hitbox, i);
            if (hasInput && inputCommands.Contains(i)) Bucket(fl, VirtualPhase.Input, i);
            ushort cm = item.ConditionalMask;
            if (cm != 0)
                for (int b = 0; b < 9; b++)
                    if ((cm & (1 << b)) != 0) Bucket(fl, (VirtualPhase)((int)VirtualPhase.Perfect + b), i);
            if (!item.Manual && !item.RunOnHit && cm == 0) timed.Add(i);
        }
        SortTimed();
        ordered = true;
        IndexRanges();
    }

    private void Bucket(int floor, VirtualPhase phase, int index)
    {
        var key = (floor, phase);
        if (!buckets.TryGetValue(key, out var list)) buckets[key] = list = new List<int>();
        list.Add(index);
    }

    private int PrepOrder(int a, int b)
    {
        int result = commands[a].FloorId.CompareTo(commands[b].FloorId);
        return result == 0 ? a.CompareTo(b) : result;
    }

    private int TimeOrder(int a, int b)
    {
        var left = commands[a]; var right = commands[b];
        int result = (left.StartTime - left.StartEffectOffset).CompareTo(right.StartTime - right.StartEffectOffset);
        return result == 0 ? PrepOrder(a, b) : result;
    }

    // The order of TimeOrder. The callers fill timed in the order of prep, so a stable sort by time leaves ties in place.
    // Array.Sort isn't stable and costs two calls for every comparison.
    private void SortTimed()
    {
        int n = timed.Count;
        if (n <= 1) return;
        var keys = new double[n];
        int runs = 0;
        for (int i = 0; i < n; i++)
        {
            var item = commands[timed[i]];
            keys[i] = item.StartTime - item.StartEffectOffset;
            if (i == 0 || keys[i - 1] > keys[i]) runs++;
        }
        if (runs == 1) return;
        // Where each ascending run starts. Floor order is mostly time order, so there are few.
        var starts = new int[runs + 1];
        runs = 0;
        for (int i = 0; i < n; i++) if (i == 0 || keys[i - 1] > keys[i]) starts[runs++] = i;
        starts[runs] = n;
        var order = timed.ToArray();
        var merged = new int[n];
        var times = new double[n];
        while (runs > 1)
        {
            int kept = 0;
            for (int run = 0; run < runs; run += 2)
            {
                int to = starts[run], middle = starts[run + 1], end = starts[Math.Min(run + 2, runs)], a = to, b = middle;
                starts[kept++] = to;
                while (a < middle && b < end)
                {
                    int from = keys[b] < keys[a] ? b++ : a++;
                    times[to] = keys[from];
                    merged[to++] = order[from];
                }
                int rest = a < middle ? a : b;
                Array.Copy(keys, rest, times, to, end - to);
                Array.Copy(order, rest, merged, to, end - to);
            }
            starts[runs = kept] = n;
            (keys, times) = (times, keys);
            (order, merged) = (merged, order);
        }
        for (int i = 0; i < n; i++) timed[i] = order[i];
    }

    internal void Dispatch(int id, VirtualPhase phase, IVirtualSink sink)
    {
        if (!buckets.TryGetValue((id, phase), out var list)) return;
        foreach (var i in list) Deliver(commands[i], phase, frameSong, sink);
    }

    internal void Fire(long key, double songTime, IVirtualSink sink) =>
        Deliver(commands[checked((int)key)], VirtualPhase.Input, songTime, sink);

    private void Deliver(in VirtualEvent item, VirtualPhase phase, double time, IVirtualSink sink)
    {
        if (!sink.Allows(in item, phase)) return;
        if (phase != VirtualPhase.Prepare && item.Type is E.MoveTrack or E.RecolorTrack)
        {
            if (phase != VirtualPhase.Scrub || time >= item.StartTime) Activate(in item, time, phase);
            return;
        }
        sink.Emit(in item, phase);
    }

    internal void Seek(int id, double time, IVirtualSink sink) => Seek(id, time, sink, calibration);

    internal void Seek(int id, double time, IVirtualSink sink, float inputCalibration, float? unity = null, bool land = false)
    {
        if ((uint)id >= Count) throw new ArgumentOutOfRangeException(nameof(id));
        landed = land;
        calibration = inputCalibration;
        unityTime = unity ?? unityTime;
        frameSong = time;
        next = 0;
        floorOrder = id == 0;
        ResetAttempt((float)time);
        int checkpoint = -1;
        if (id != 0)
            foreach (int index in prep)
            {
                var item = commands[index];
                if (item.FloorId > id) break;
                if ((item.ConditionalMask & 256) != 0) checkpoint = item.FloorId;
            }
        bool same = ordered && checkpoint < 0;
        ordered = false;
        if (same && id == 0)
        {
            SeekStart((float)time, sink);
            return;
        }
        if (!same) timed.Clear();
        if (!same) foreach (int index in prep)
        {
            var item = commands[index];
            if (item.RunOnHit || (item.Manual || item.ConditionalMask != 0) &&
                !(item.FloorId == checkpoint && (item.ConditionalMask & 256) != 0)) continue;
            if (item.Type == E.PlaySound) { item.StartEffectOffset = 1; commands[index] = item; }
            timed.Add(index);
        }
        if (id != 0 && !same) SortTimed();
        int remaining = 0;
        for (int j = 0; j < timed.Count; j++)
        {
            int index = timed[j];
            var item = commands[index];
            double delta = item.StartTime - (float)time;
            if (item.Type == E.PlaySound)
            {
                item.StartEffectOffset = Math.Max(.1, Math.Min(delta, item.StartEffectOffset));
                commands[index] = item;
            }
            Deliver(in item, VirtualPhase.Scrub, (float)time, sink);
            if (delta > (item.Type == E.PlaySound ? .10000000149011612 : 0)) timed[remaining++] = index;
        }
        timed.RemoveRange(remaining, timed.Count - remaining);
        if (id == 0) SortTimed();
    }

    // The first floor gets its scrubs in floor order. The compiled order stays right unless a sound had to start later.
    private void SeekStart(double time, IVirtualSink sink)
    {
        bool moved = false;
        foreach (int index in prep)
        {
            var item = commands[index];
            if (item.RunOnHit || item.Manual || item.ConditionalMask != 0) continue;
            if (item.Type == E.PlaySound)
            {
                item.StartEffectOffset = Math.Max(.1, Math.Min(item.StartTime - time, 1));
                moved |= item.StartEffectOffset != 1;
                commands[index] = item;
            }
            Deliver(in item, VirtualPhase.Scrub, time, sink);
        }
        int remaining = 0;
        if (moved)
            foreach (int index in prep)
            {
                var item = commands[index];
                if (!item.RunOnHit && !item.Manual && item.ConditionalMask == 0) timed[remaining++] = index;
            }
        int count = timed.Count;
        remaining = 0;
        for (int i = 0; i < count; i++)
        {
            int index = timed[i];
            var item = commands[index];
            if (item.StartTime - time > (item.Type == E.PlaySound ? .10000000149011612 : 0)) timed[remaining++] = index;
        }
        timed.RemoveRange(remaining, count - remaining);
        if (moved) SortTimed();
    }

    internal void Advance(double songTime, IVirtualSink sink)
    {
        if (paused) return;
        FrameVersion++;
        frameSong = VisualTime(songTime, true);
        int budget = 1_000_001; // scrVfxPlus.Update breaks after the visit count exceeds one million.
        while (budget > 0)
        {
            bool due = next < timed.Count;
            VirtualEvent item = due ? commands[timed[next]] : default;
            double t = due ? item.StartTime - item.StartEffectOffset : double.PositiveInfinity;
            due &= t <= songTime;
            AdvanceAnimations(due ? t : songTime, due ? item.FloorId : Count, item.BackgroundImage, ref budget);
            if (!due || budget == 0) break;
            next++;
            budget--;
            Deliver(in item, VirtualPhase.Timed, songTime, sink);
        }
    }
}
