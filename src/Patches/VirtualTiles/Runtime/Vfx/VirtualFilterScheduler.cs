using System;
using System.Collections.Generic;
using System.Reflection;
using ADOFAI;
using DG.Tweening;
using HarmonyLib;
using UnityEngine;

namespace Potato;

internal sealed class VirtualFilterScheduler
{
    private struct Command
    {
        internal Filter Filter;
        internal float Intensity;
        internal Ease Ease;
        internal bool Enable, DisableOthers, Blocked;
        internal Advanced Target;
        internal Vector4?[] Values;
    }

    // One lane per legacy filter, or per supported public field of an advanced component.
    private sealed class Lane
    {
        internal Action<Vector4> Write;
        internal Func<Vector4> Read;
        internal Vector4 Original, Default;
        internal VirtualTween Tween;
        internal string Name;
        internal Type Type;
        internal float Unit;
        internal int Slot = -1;
        internal bool Enable, Immediate;

        // Each one is a new compiled method, and every start needs the same ones.
        private static readonly Dictionary<FieldInfo, Delegate> accessors = new();
        private static AccessTools.FieldRef<object, T> Access<T>(FieldInfo field)
        {
            if (!accessors.TryGetValue(field, out var access)) accessors.Add(field, access = AccessTools.FieldRefAccess<object, T>(field));
            return (AccessTools.FieldRef<object, T>)access;
        }

        internal void Bind(MonoBehaviour component, FieldInfo field)
        {
            Name = field.Name;
            Type = field.FieldType;
            Unit = RDEditorUtils.UnitMultiplier(RDEditorUtils.FilterFieldToUnit(RDEditorUtils.TypeToPropertyType(Type), Name));
            if (Type == typeof(float))
            {
                var access = Access<float>(field);
                Read = () => new Vector4(access(component), 0);
                Write = v => access(component) = v.x;
            }
            else if (Type == typeof(int))
            {
                var access = Access<int>(field);
                Read = () => new Vector4(access(component), 0);
                Write = v => access(component) = Mathf.RoundToInt(v.x);
            }
            else if (Type == typeof(Color))
            {
                var access = Access<Color>(field);
                Default = Color.white;
                Read = () => access(component);
                Write = v => access(component) = v;
            }
            else
            {
                var access = Access<Vector2>(field);
                Read = () => access(component);
                Write = v => access(component) = v;
            }
            Original = Read();
        }

        internal Vector4 Decode(object value)
        {
            if (Type == typeof(Color)) return ((string)value).HexToColor();
            if (Type == typeof(Vector2)) return (Vector2)value;
            float scalar = Convert.ToSingle(value) / Unit;
            return new Vector4(Type == typeof(int) ? (int)scalar : scalar, 0);
        }
    }

    private sealed class Advanced
    {
        internal MonoBehaviour Component;
        internal ffxSetFilterAdvancedPlus Owner;
        internal readonly List<Lane> Fields = new();
        internal bool Initialized, Existing;
        internal int UsedSlot = -1;
        internal List<Advanced> Plane;
    }

    private readonly Command[] commands;
    private readonly List<Advanced> initialized;
    private readonly List<Advanced> foreground = new(), background = new();
    private readonly Dictionary<(FilterPlane, string), Advanced> groups = new();
    private readonly Dictionary<Filter, Lane> legacy;
    private readonly scrVfxPlus vfx = scrVfxPlus.instance;
    private readonly Lane[] active;
    private int count;

    internal VirtualFilterScheduler(VirtualFloorStore store, int[] index, GameObject root, int capacity, HashSet<Filter> enabled)
    {
        var driver = root.AddComponent<ffxSetFilterPlus>();
        var apply = AccessTools.MethodDelegate<Action<ffxSetFilterPlus, Filter, bool, float>>(
            AccessTools.DeclaredMethod(typeof(ffxSetFilterPlus), "SetFilter"));
        var reachable = new HashSet<Filter>();
        commands = new Command[capacity];
        int next = 0, previous = -1;
        foreach (var item in store.Commands)
        {
            if (item.Type is not (LevelEventType.SetFilter or LevelEventType.SetFilterAdvanced)) continue;
            if (previous == item.SourceId) { index[item.Key] = next - 1; continue; }
            previous = item.SourceId;
            var e = store.Materialize(previous);
            index[item.Key] = next;
            ref var cmd = ref commands[next++];
            cmd.Enable = e.GetBool("enabled");
            cmd.DisableOthers = e.GetBool("disableOthers");
            cmd.Ease = (Ease)e["ease"];
            if (item.Type == LevelEventType.SetFilter)
            {
                cmd.Filter = (Filter)e["filter"];
                reachable.Add(cmd.Filter);
                cmd.Intensity = e.GetFloat("intensity") / 100f;
                if (cmd.Enable) enabled.Add(cmd.Filter);
                continue;
            }
            string name = e.GetString("filter");
            foreach (string keyword in ffxSetFilterAdvancedPlus.blacklistedFilterKeywords)
                if (name.Contains(keyword)) cmd.Blocked = true;
            if (cmd.Blocked) continue;
            // Stock Decode fixes targetType to Camera. Setup owns component creation and teardown.
            var plane = (FilterPlane)e["plane"];
            if (!groups.TryGetValue((plane, name), out var group))
            {
                var camera = plane == FilterPlane.Foreground ? scrCamera.instance.camobj : scrCamera.instance.BGcam;
                var type = Type.GetType(name + ", Assembly-CSharp-firstpass", true);
                if (!typeof(MonoBehaviour).IsAssignableFrom(type)) throw new FormatException("Invalid filter: " + name);
                group = new Advanced
                {
                    Existing = camera.TryGetComponent(type, out var component),
                    Plane = plane == FilterPlane.Foreground ? foreground : background
                };
                group.Owner = root.AddComponent<ffxSetFilterAdvancedPlus>();
                group.Owner.Decode(e);
                group.Component = (MonoBehaviour)(component ?? camera.GetComponent(type));
                FilterRenderOptModule.Prepare(group.Component);
                groups.Add((plane, name), group);
                foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
                {
                    var t = field.FieldType;
                    if (t != typeof(float) && t != typeof(int) && t != typeof(Color) && t != typeof(Vector2)) continue;
                    var lane = new Lane();
                    lane.Bind(group.Component, field);
                    group.Fields.Add(lane);
                }
            }
            cmd.Target = group;
            cmd.Values = new Vector4?[group.Fields.Count];
            for (int i = 0; i < group.Fields.Count; i++)
            {
                var field = group.Fields[i];
                string key = "filter_" + field.Name;
                if (e.GetData().TryGetValue(key, out object value) && !e.disabled[key] &&
                    value is float or int or string or Vector2) cmd.Values[i] = field.Decode(value);
            }
        }
        // Keep stock iteration order, including pre-enabled effects and keys sharing a component.
        var components = new HashSet<MonoBehaviour>();
        foreach (var key in reachable) components.Add(vfx.filterToComp[key]);
        foreach (var group in groups.Values) components.Add(group.Component);
        legacy = new Dictionary<Filter, Lane>(vfx.filterToComp.Count);
        vfx.filterCurrIntensity.EnsureCapacity(vfx.filterCurrIntensity.Count + vfx.filterToComp.Count);
        foreach (var pair in vfx.filterToComp)
        {
            var key = pair.Key;
            if (!components.Contains(pair.Value) && (!pair.Value || !pair.Value.enabled)) continue;
            FilterRenderOptModule.Prepare(pair.Value);
            var lane = new Lane();
            lane.Write = value =>
            {
                vfx.filterCurrIntensity[key] = value.x;
                apply(driver, key, lane.Enable, value.x);
            };
            legacy.Add(key, lane);
        }
        _ = legacy.Keys;
        int size = legacy.Count;
        foreach (var group in groups.Values) size += group.Fields.Count;
        active = new Lane[size];
        initialized = new List<Advanced>(groups.Count);
        foreground.Capacity = background.Capacity = groups.Count;
    }

    // The components that some event switches on.
    internal void Collect(HashSet<Filter> enabled, HashSet<MonoBehaviour> found)
    {
        foreach (var key in enabled)
            if (vfx.filterToComp.TryGetValue(key, out var component)) found.Add(component);
        foreach (var cmd in commands)
            if (cmd.Enable && cmd.Target != null) found.Add(cmd.Target.Component);
    }

    private void Remove(Lane lane)
    {
        if (lane.Slot < 0) return;
        var last = active[--count];
        active[lane.Slot] = last;
        last.Slot = lane.Slot;
        active[count] = null;
        lane.Slot = -1;
        lane.Immediate = false;
    }

    private void Finish(Lane lane)
    {
        if (lane.Slot < 0) return;
        lane.Write(lane.Tween.To);
        Remove(lane);
    }

    private void Set(Lane lane, Vector4 from, Vector4 to, double start, float duration, Ease ease)
    {
        if (duration <= 0) { lane.Write(to); return; }
        // Between equal values every curve gives the same. The lane still writes: something else may change the field meanwhile.
        lane.Tween = new VirtualTween { From = from, To = to, Start = start, Duration = duration, Ease = from.Equals(to) ? Ease.Linear : ease };
        lane.Slot = count;
        active[count++] = lane;
    }

    internal void Start(int index, double start, float duration)
    {
        ref readonly var cmd = ref commands[index];
        if (cmd.Blocked) return;
        var target = cmd.Target;
        if (target == null)
        {
            var key = cmd.Filter;
            var lane = legacy[key];
            Finish(lane);
            lane.Enable = cmd.Enable;
            if (!vfx.filterCurrIntensity.TryGetValue(key, out float initial) ||
                duration > 0 && !vfx.filterToComp[key].enabled && !ADOBase.controller.legacyTween)
                vfx.filterCurrIntensity[key] = initial = vfx.filterDefaultValues.GetValueOrDefault(key, 0);
            Set(lane, new Vector4(initial, 0), new Vector4(cmd.Intensity, 0), start, duration, cmd.Ease);
            if (cmd.DisableOthers)
                foreach (var pair in legacy)
                    if (pair.Key != key && vfx.filterToComp[pair.Key] is var other && other)
                    {
                        Finish(pair.Value);
                        other.enabled = false;
                    }
            return;
        }
        var used = target.Plane;
        if (cmd.DisableOthers)
        {
            // Stock clears the plane's used set, but retains initialized values until reset.
            foreach (var group in used)
            {
                group.Component.enabled = false;
                if (group.Existing)
                    foreach (var field in group.Fields) field.Write(field.Original);
                foreach (var field in group.Fields) Finish(field);
                group.UsedSlot = -1;
            }
            used.Clear();
        }
        bool resume = target.Initialized && target.Component.enabled;
        for (int i = 0; i < target.Fields.Count; i++)
        {
            var lane = target.Fields[i];
            if (!cmd.Enable) { Finish(lane); continue; }
            var current = !target.Initialized ? lane.Default :
                lane.Slot < 0 || lane.Immediate ? lane.Read() : lane.Tween.Sample(start, out _);
            var from = resume ? current : lane.Default;
            if (duration > 0) { lane.Write(from); Finish(lane); }
            // A zero-duration setter leaves the old tween live until its next setter.
            else lane.Immediate = lane.Slot >= 0;
            Set(lane, from, cmd.Values[i] ?? current, start, duration, cmd.Ease);
        }
        target.Component.enabled = cmd.Enable;
        if (!target.Initialized)
        {
            initialized.Add(target);
            target.Initialized = true;
        }
        if (target.UsedSlot < 0)
        {
            target.UsedSlot = used.Count;
            used.Add(target);
        }
    }

    internal void Tick(double clock)
    {
        for (int i = count - 1; i >= 0; i--)
        {
            var lane = active[i];
            lane.Immediate = false;
            lane.Write(lane.Tween.Sample(clock, out bool complete));
            if (complete) Remove(lane);
        }
    }

    internal void Reset(bool dispose = false)
    {
        while (count > 0) Remove(active[count - 1]);
        FilterRenderOptModule.Invalidate();
        foreach (var group in initialized)
        {
            if (group.Component)
            {
                group.Component.enabled = false;
                foreach (var field in group.Fields) field.Write(field.Original);
            }
            group.UsedSlot = -1;
            group.Initialized = false;
        }
        initialized.Clear();
        foreground.Clear();
        background.Clear();
        if (dispose)
            foreach (var group in groups.Values)
                if (group.Owner) UnityEngine.Object.DestroyImmediate(group.Owner);
        foreach (var key in legacy.Keys)
        {
            if (vfx.filterToComp[key]) vfx.filterToComp[key].enabled = false;
            vfx.filterCurrIntensity[key] = vfx.filterDefaultValues.GetValueOrDefault(key, 0);
        }
    }
}
