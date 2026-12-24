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
    private readonly Dictionary<string, List<long>> hitboxes = new(StringComparer.Ordinal);
    private readonly HashSet<string> hitboxTags = new(StringComparer.Ordinal);
    private int next;
    private bool cameraLow, paused, hasManager = true;
    private double frameSong;
    internal IReadOnlyList<VirtualEvent> Commands => commands;
    internal IReadOnlyList<long> InputTargets(long key) =>
        inputs.TryGetValue(checked((int)key), out var list) ? list : Array.Empty<long>();
    internal IReadOnlyList<long> HitboxTargets(string tag) =>
        hitboxes.TryGetValue(tag, out var list) ? list : Array.Empty<long>();

    internal void SetHitboxTags(IEnumerable<string> tags)
    {
        hasManager = tags != null;
        hitboxTags.Clear();
        if (tags != null) hitboxTags.UnionWith(tags);
    }

    private void ClearEvents()
    {
        commands.Clear(); prep.Clear(); timed.Clear(); buckets.Clear(); inputs.Clear(); hitboxes.Clear(); hitboxCommands.Clear();
        next = 0;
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

    private void CompileEvents()
    {
        commands.Add(new VirtualEvent { Type = E.MoveCamera, SourceId = -1, DisableIfMin = !cameraLow });
        for (int pass = 0; pass < 2; pass++)
        {
            bool image = pass == 1;
            var repeat = new Dictionary<(int, string), LevelEvent>();
            var condition = new Dictionary<int, LevelEvent>();
            foreach (var e in sources)
            {
                if (!image && !e.active) continue;
                if (e.eventType == E.SetConditionalEvents)
                {
                    if (image) condition[e.floor] = e;
                    else condition.Add(e.floor, e);
                }
                if (e.eventType == E.RepeatEvents)
                    foreach (string token in (e.GetString("tag") ?? "").Split(' ')) repeat[(e.floor, token)] = e;
            }
            for (int id = 0; id < sources.Count; id++)
            {
                LevelEvent e = sources[id];
                var type = e.eventType;
                bool sound = type is E.SetHitsound or E.SetHoldSound;
                if (image)
                {
                    if (string.IsNullOrEmpty(BackgroundImage.Get<string>(e))) continue;
                    type = E.CustomBackground;
                }
                else if (!e.active || (!sound && EventRouteTable.Route(type) is not
                    (VirtualEventRoute.Host or VirtualEventRoute.Pinned or VirtualEventRoute.Range))) continue;
                int floor = e.floor;
                string tag = EventTag.Get<string>(e);
                LevelEvent rule = null;
                if ((tag != null || image) && repeat.Count != 0)
                    foreach (var token in (tag ?? "").Split(' '))
                        if (repeat.TryGetValue((floor, token), out rule)) break;
                condition.TryGetValue(floor, out var declaration);
                bool solo = !image && (sound || type is E.Checkpoint or E.KillPlayer);
                ushort mask = solo ? (ushort)0 : Mask(declaration, tag, image);
                bool beat = image || rule == null || rule.Get<RepeatType>("repeatType") == RepeatType.Beat;
                int count = rule?.GetInt(beat ? "repetitions" : "floorCount") ?? 0;
                float interval = beat ? rule?.GetFloat("interval") ?? 0 : -1;
                int gap = rule?.GetInt("gapLength") ?? 1;
                bool relocate = !image && rule != null && rule.GetBool("executeOnCurrentFloor");
                if (gap < 0 || count < 0) throw new FormatException("Invalid repetition");
                if (solo || mask != 0 || image && declaration != null) count = 0;
                for (int k = 0; k <= count; k++)
                {
                    bool same = image || interval > 0;
                    long target = floor + (same ? 0L : (long)k * gap);
                    if (target >= Count) break;
                    if (commands.Count >= 1000000) throw new FormatException("Expanded event budget exceeded");
                    int host = relocate ? (int)target : floor;
                    float offset = same ? interval * k * 180f : relocate ? 0 :
                        (float)((entryBeat[target] - entryBeat[floor]) * 180.0);
                    float degrees = AngleOffset.Get<float>(e) + offset;
                    float beatSeconds = 60f / (bpm * effectPitch * speed[host]);
                    bool max = type == E.MoveTrack && e.GetBool("maxVfxOnly");
                    bool min = MinimumOnly.Get<bool>(e);
                    var item = new VirtualEvent
                    {
                        Key = commands.Count, SourceId = id, FloorId = host, Repeat = k, Type = type,
                        BackgroundImage = image, DegreeOffset = degrees, ConditionalMask = mask,
                        StartTime = entryTime[host] + degrees * ((float)P / 180f) / (float)P * (60f / (bpm * speed[host])),
                        StartEffectOffset = type == E.PlaySound ? 1 : 0,
                        Duration = image ? 0 : DurationField.Get<float>(e) * beatSeconds,
                        RunOnHit = type == E.Checkpoint || sound,
                        Hifi = max || type is E.SetFilter or E.SetFilterAdvanced or E.SetObject or E.CustomBackground or E.MoveDecorations,
                        DisableIfMax = min,
                        DisableIfMin = max || (!min && type is E.MoveCamera or E.SetFilter && !e.GetBool("dontDisable"))
                    };
                    if (!double.IsFinite(item.StartTime) || !float.IsFinite(item.Duration)) throw new FormatException("Invalid effect time");
                    if (mask != 0) flags[host] |= Conditional;
                    if (!image && !string.IsNullOrEmpty(tag))
                    {
                        foreach (string token in tag.Split(' '))
                        {
                            if (hasManager && !hitboxTags.Contains(token)) continue;
                            item.Manual = true;
                            hitboxCommands.Add((int)item.Key);
                            if (!hitboxes.TryGetValue(token, out var list)) hitboxes[token] = list = new List<long>();
                            list.Add(item.Key);
                        }
                    }
                    if (type is E.MoveTrack or E.RecolorTrack) AddRange(in item, e);
                    commands.Add(item);
                }
            }
        }
        for (int i = 0; i < commands.Count; i++) prep.Add(i);
        // The rows already come in floor order unless a repetition or background image follows them.
        for (int i = 1; i < prep.Count; i++)
            if (commands[prep[i - 1]].FloorId > commands[prep[i]].FloorId) { prep.Sort(PrepOrder); break; }
        var tagged = new Dictionary<(int, string), List<long>>();
        var inputCommands = new HashSet<int>();
        foreach (int i in prep)
        {
            var item = commands[i];
            if (item.SourceId < 0 || item.BackgroundImage) continue;
            string tag = EventTag.Get<string>(sources[item.SourceId]);
            if (string.IsNullOrEmpty(tag)) continue;
            foreach (string token in tag.Split(' '))
            {
                var key = (item.FloorId, token);
                if (!tagged.TryGetValue(key, out var list)) tagged[key] = list = new List<long>();
                if (list.Count == 0 || list[list.Count - 1] != i) list.Add(i);
            }
        }
        foreach (int i in prep)
        {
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
        foreach (int i in prep)
        {
            var item = commands[i];
            Bucket(item.FloorId, VirtualPhase.Prepare, i);
            if (item.RunOnHit)
                Bucket(item.FloorId, item.Type == E.Checkpoint ? VirtualPhase.Hit : VirtualPhase.Audio, i);
            if (hitboxCommands.Contains(i)) Bucket(item.FloorId, VirtualPhase.Hitbox, i);
            if (inputCommands.Contains(i)) Bucket(item.FloorId, VirtualPhase.Input, i);
            for (int b = 0; b < 9; b++)
                if ((item.ConditionalMask & (1 << b)) != 0) Bucket(item.FloorId, (VirtualPhase)((int)VirtualPhase.Perfect + b), i);
            if (!item.Manual && !item.RunOnHit && item.ConditionalMask == 0) timed.Add(i);
        }
        SortTimed();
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

    // The order of TimeOrder, from keys that sort without a call for every comparison.
    private void SortTimed()
    {
        var order = timed.ToArray();
        var keys = new double[order.Length];
        bool sorted = true;
        for (int i = 0; i < order.Length; i++)
        {
            var item = commands[order[i]];
            keys[i] = item.StartTime - item.StartEffectOffset;
            sorted &= i == 0 || keys[i - 1] < keys[i] || keys[i - 1] == keys[i] && PrepOrder(order[i - 1], order[i]) < 0;
        }
        if (sorted) return;
        Array.Sort(keys, order);
        var ties = Comparer<int>.Create(PrepOrder);
        for (int i = 0, end; i < order.Length; i = end)
        {
            for (end = i + 1; end < order.Length && keys[end] == keys[i];) end++;
            if (end - i > 1) Array.Sort(order, i, end - i, ties);
        }
        timed.Clear();
        timed.AddRange(order);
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

    internal void Seek(int id, double time, IVirtualSink sink, float inputCalibration, float? unity = null)
    {
        if ((uint)id >= Count) throw new ArgumentOutOfRangeException(nameof(id));
        calibration = inputCalibration;
        unityTime = unity ?? unityTime;
        frameSong = time;
        next = 0;
        floorOrder = id == 0;
        ResetAttempt((float)time);
        timed.Clear();
        int checkpoint = -1;
        if (id != 0)
            foreach (int index in prep)
            {
                var item = commands[index];
                if (item.FloorId > id) break;
                if ((item.ConditionalMask & 256) != 0) checkpoint = item.FloorId;
            }
        foreach (int index in prep)
        {
            var item = commands[index];
            if (item.RunOnHit || (item.Manual || item.ConditionalMask != 0) &&
                !(item.FloorId == checkpoint && (item.ConditionalMask & 256) != 0)) continue;
            if (item.Type == E.PlaySound) { item.StartEffectOffset = 1; commands[index] = item; }
            timed.Add(index);
        }
        if (id != 0) SortTimed();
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

    internal void Advance(double songTime, IVirtualSink sink)
    {
        if (paused) return;
        FrameVersion++;
        frameSong = Math.Max(songTime, scrubTime);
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
