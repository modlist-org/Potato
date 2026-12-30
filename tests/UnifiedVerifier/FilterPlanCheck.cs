using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DG.Tweening;
using HarmonyLib;
using Potato;
using UnityEngine;
using Kind = Potato.FilterPlan.Kind;
using Act = Potato.FilterPlan.Act;
using Place = Potato.FilterPlan.Place;

internal sealed partial class VirtualFixture
{
    // Every chain of up to seven filters against a model of Unity's image effects. A picture is the list of filters that
    // changed it, three bits each. Missing stands for an image whose contents nobody guarantees.
    static void FilterPlanCheck()
    {
        long chains = 0, stock = 0, drawn = 0;
        var kinds = new (Kind kind, int steps)[] { (Kind.Neutral, 0), (Kind.Plain, 0), (Kind.Local, 1), (Kind.Local, 2), (Kind.Head, 0), (Kind.Foreign, 0) };
        int klen = kinds.Length;
        var ranges = new List<(int count, int prefix, int prefixLen)>();
        for (int count = 1; count <= 6; count++) ranges.Add((count, 0, 0));
        for (int p = 0; p < klen * klen; p++) ranges.Add((7, p, 2));
        Parallel.For(0, ranges.Count, idx =>
        {
            var (count, prefix, prefixLen) = ranges[idx];
            var pick = new int[count];
            var chain = new FilterPlan.Pass[count];
            var passes = new FilterPlan.Pass[count];
            var images = new ulong[4 + count];
            if (prefixLen == 2) { pick[count - 2] = prefix % klen; pick[count - 1] = prefix / klen; }
            int free = count - prefixLen;
            long localChains = 0, localStock = 0, localDrawn = 0;
            while (true)
            {
                for (int i = 0; i < count; i++) chain[i] = new FilterPlan.Pass { Slot = i, Kind = kinds[pick[i]].kind, Steps = kinds[pick[i]].steps };
                for (int mode = 0; mode < 6; mode++)
                {
                    bool own = mode % 2 == 0, final = mode < 4, loop = mode < 2;
                    int draws = RunFast(chain, passes, images, own, final, loop, out string wrong);
                    // The messages are built for failures only, millions of strings would hold the threads up.
                    if (wrong != null) Check(false, $"{wrong}: {Name(chain)} own {own} final {final} loop {loop}");
                    if (draws > count) Check(false, $"{draws} draws: {Name(chain)} own {own} final {final} loop {loop}");
                    if (mode != 0) continue;
                    localChains++;
                    localStock += count;
                    localDrawn += draws;
                    int least = Least(chain);
                    if (least >= 0 && draws != least) Check(false, $"{draws} draws instead of {least}: {Name(chain)}");
                }
                int at = 0;
                while (at < free && ++pick[at] == klen) pick[at++] = 0;
                if (at == free) break;
            }
            Interlocked.Add(ref chains, localChains);
            Interlocked.Add(ref stock, localStock);
            Interlocked.Add(ref drawn, localDrawn);
        });
        // The numbers in the list of filters are places in the list of shaders.
        var shaders = (string[])AccessTools.Field(typeof(FilterFusion), "shaderNames").GetValue(null);
        foreach (var (type, i) in (Dictionary<Type, int>)AccessTools.Field(typeof(FilterFusion), "supported").GetValue(null))
            Check(shaders[i] == null || type.Name == (shaders[i][0] == '/' ? "CameraFilterPack_" + shaders[i][1..] : "CameraFilterPackLegacy_" + shaders[i]),
                $"{type.Name} has the shader {shaders[i]}");
        // A run never takes more steps than the shader has.
        var many = new FilterPlan.Pass[20];
        for (int i = 0; i < many.Length; i++) many[i] = new FilterPlan.Pass { Kind = Kind.Local, Steps = 1 };
        Check(Run(many, true, true, true, out string broken) == 3 && broken == null, "long run " + broken);
        // Where every run has its own program, only those runs join.
        var runs = new Dictionary<int, int> { [0x12] = 0, [0x23] = 1, [0x123] = 2, [0x31] = 3, [0xC3] = 4 };
        var codes = new (Kind kind, int code)[] { (Kind.Neutral, 5), (Kind.Local, 1), (Kind.Local, 2), (Kind.Local, 3), (Kind.Head, 12), (Kind.Plain, 0) };
        for (int number = 0; number < 6 * 6 * 6 * 6 * 6; number++)
        {
            var chain = new FilterPlan.Pass[5];
            for (int i = 0, rest = number; i < 5; i++, rest /= 6)
                chain[i] = new FilterPlan.Pass { Slot = i, Kind = codes[rest % 6].kind, Code = codes[rest % 6].code, Steps = 1 };
            foreach (bool own in new[] { true, false })
                if (Run(chain, own, true, true, out broken, runs) > 5 || broken != null) Check(false, $"{broken}: {Name(chain)} {number}");
        }
        var joined = new[] { 12, 3, 1, 2, 3 };
        Check(Run(Array.ConvertAll(joined, c => new FilterPlan.Pass { Kind = c == 12 ? Kind.Head : Kind.Local, Code = c, Steps = 1 }), true, true, true,
            out broken, runs) == 2 && broken == null, "runs with a program " + broken);
        Console.WriteLine($"{chains:N0} filter chains: {stock:N0} filters in {drawn:N0} draws PASS");
    }

    // Exact base-8 sequence encoding for chains of length <= 7 (IDs 1..7), zero allocations.
    static int RunFast(FilterPlan.Pass[] chain, FilterPlan.Pass[] passes, ulong[] images, bool own, bool final, bool loop, out string wrong)
    {
        const ulong Missing = ulong.MaxValue;
        wrong = null;
        int count = chain.Length;
        Array.Copy(chain, passes, count);
        var plan = new FilterPlan { Own = own, Final = final, Loop = loop, Held = Place.First };
        const int first = 0, others = 2;
        int target = loop ? first : 1, draws = 0;
        Array.Fill(images, Missing);
        images[first] = 0;
        ulong expected = 0;
        int source = first;
        for (int i = 0; i < count; i++)
        {
            int output = i == count - 1 && count > 1 ? target : 4 + i;
            ulong id = chain[i].Kind == Kind.Neutral ? 0UL : (ulong)(i + 1);
            if (id != 0) expected = (expected << 3) | id;
            if (chain[i].Kind == Kind.Foreign)
            {
                plan.Held = Place.Unity;
                if (images[source] == Missing) { wrong = "effect " + i + " reads nothing"; return draws; }
                images[output] = id != 0 ? (images[source] << 3) | id : images[source];
                draws++;
            }
            else
            {
                var move = plan.Next(passes, i);
                int from = move.From == Place.Unity ? source : move.From == Place.First ? first : move.From == Place.Final ? target : others + (int)move.From;
                int to = move.To == Place.Unity ? output : move.To == Place.First ? first : move.To == Place.Final ? target : others + (int)move.To;
                if (move.Act == Act.Rest)
                {
                    if (i == count - 1 && from != output) { wrong = "the target stays empty"; return draws; }
                    if (chain[i].Kind != Kind.Neutral && !passes[i].Drawn) { wrong = "filter " + i + " is lost"; return draws; }
                }
                else
                {
                    if (from == to) { wrong = "filter " + i + " reads what it draws to"; return draws; }
                    if (images[from] == Missing) { wrong = "filter " + i + " reads nothing"; return draws; }
                    if (move.To >= Place.Own && move.To <= Place.Other && !own || move.To == Place.Final && !final) { wrong = "no such image"; return draws; }
                    ulong next = images[from];
                    if (id != 0) next = (next << 3) | id;
                    if (move.Act == Act.Draw)
                        for (int k = i + 1; k < move.End; k++)
                            if (passes[k].Kind != Kind.Neutral)
                            {
                                if (passes[k].Kind != Kind.Local || passes[k].Drawn) { wrong = "filter " + k + " cannot join"; return draws; }
                                passes[k].Drawn = true;
                                next = (next << 3) | (uint)(k + 1);
                            }
                    images[to] = next;
                    draws++;
                }
            }
            if (source != first) images[source] = Missing;
            source = output;
        }
        int end = count == 1 ? source : target;
        if (images[end] != expected) wrong = $"shows {images[end]} instead of {expected}";
        return draws;
    }

    static string Name(FilterPlan.Pass[] chain) => string.Join(" ", Array.ConvertAll(chain, p => p.Kind + (p.Steps > 1 ? "2" : "")));

    // The draws that a chain without foreign effects needs when it ends on the image that it starts on. -1 for others.
    static int Least(FilterPlan.Pass[] chain)
    {
        int count = chain.Length, units = 0, steps = 0, real = 0;
        bool open = false;
        foreach (var p in chain)
        {
            if (p.Kind == Kind.Foreign) return -1;
            if (p.Kind == Kind.Neutral) continue;
            real++;
            if (open && p.Kind == Kind.Local && steps + p.Steps <= FilterPlan.Limit) { steps += p.Steps; continue; }
            units++;
            open = p.Kind >= Kind.Head;
            steps = p.Steps;
        }
        // One filter alone always draws. A single draw cannot read the image that it writes, so a second one follows.
        return count == 1 ? 1 : units == 1 ? 2 : units;
    }

    static int Run(FilterPlan.Pass[] chain, bool own, bool final, bool loop, out string wrong, Dictionary<int, int> runs = null)
    {
        wrong = null;
        var passes = (FilterPlan.Pass[])chain.Clone();
        var plan = new FilterPlan { Own = own, Final = final, Loop = loop, Held = Place.First, Runs = runs };
        // First, the target, our two images, then one image for every call.
        const int first = 0, others = 2;
        int target = loop ? first : 1, count = chain.Length, draws = 0;
        var images = new string[4 + count];
        images[first] = "";
        string expected = "";
        int source = first;
        for (int i = 0; i < count; i++)
        {
            int output = i == count - 1 && count > 1 ? target : 4 + i;
            string id = chain[i].Kind == Kind.Neutral ? "" : i + ",";
            expected += id;
            if (chain[i].Kind == Kind.Foreign)
            {
                plan.Held = Place.Unity;
                if (images[source] == null) { wrong = "effect " + i + " reads nothing"; return draws; }
                images[output] = images[source] + id;
                draws++;
            }
            else
            {
                var move = plan.Next(passes, i);
                int At(Place place, int unity) => place switch { Place.Unity => unity, Place.First => first, Place.Final => target, _ => others + (int)place };
                int from = At(move.From, source), to = At(move.To, output);
                if (move.Act == Act.Rest)
                {
                    if (i == count - 1 && from != output) { wrong = "the target stays empty"; return draws; }
                    if (chain[i].Kind != Kind.Neutral && !passes[i].Drawn) { wrong = "filter " + i + " is lost"; return draws; }
                }
                else
                {
                    if (from == to) { wrong = "filter " + i + " reads what it draws to"; return draws; }
                    if (images[from] == null) { wrong = "filter " + i + " reads nothing"; return draws; }
                    if (move.To >= Place.Own && move.To <= Place.Other && !own || move.To == Place.Final && !final) { wrong = "no such image"; return draws; }
                    string more = id;
                    int run = chain[i].Code;
                    if (move.Act == Act.Draw)
                        for (int k = i + 1; k < move.End; k++)
                            if (passes[k].Kind != Kind.Neutral)
                            {
                                if (passes[k].Kind != Kind.Local || passes[k].Drawn) { wrong = "filter " + k + " cannot join"; return draws; }
                                passes[k].Drawn = true;
                                run = run << 4 | chain[k].Code;
                                more += k + ",";
                            }
                    if (move.Act == Act.Draw && runs != null && !runs.ContainsKey(run)) { wrong = $"no program for {run:x}"; return draws; }
                    images[to] = images[from] + more;
                    draws++;
                }
            }
            // Unity takes the source back. Only the camera's image is safe.
            if (source != first) images[source] = null;
            source = output;
        }
        int end = count == 1 ? source : target;
        if (images[end] != expected) wrong = $"shows {images[end] ?? "nothing"} instead of {expected}";
        return draws;
    }

    // A tween between equal values still writes every frame, as the game's does: an event without a duration, the game or
    // another mod may write the field meanwhile, and the tween takes it back.
    static void ConstantLanes()
    {
        var type = typeof(VirtualFilterScheduler);
        var laneType = type.GetNestedType("Lane", BindingFlags.NonPublic);
        var scheduler = (VirtualFilterScheduler)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(type);
        AccessTools.Field(type, "active").SetValue(scheduler, Array.CreateInstance(laneType, 1));
        var set = AccessTools.DeclaredMethod(type, "Set");
        var count = AccessTools.Field(type, "count");
        var value = new Vector4(.3f, -2, 0, 1);
        foreach (Ease ease in new[] { Ease.Linear, Ease.InOutSine, Ease.OutBack, Ease.InElastic, Ease.OutBounce, Ease.InExpo, Ease.Flash })
        {
            Vector4 field = default;
            var lane = Activator.CreateInstance(laneType, true);
            AccessTools.Field(laneType, "Write").SetValue(lane, (Action<Vector4>)(v => field = v));
            set.Invoke(scheduler, new[] { lane, value, value, 1.0, 4f, ease });
            foreach (double clock in new[] { .5, 1.0, 1.7, 3.0, 4.9, 5.0 })
            {
                field = new Vector4(7, 7, 7, 7);
                scheduler.Tick(clock);
                var tween = new VirtualTween { From = value, To = value, Start = 1, Duration = 4, Ease = ease };
                Check(field.Equals(tween.Sample(clock, out bool complete)) && (int)count.GetValue(scheduler) == (complete ? 0 : 1),
                    $"constant filter lane {ease} at {clock}: {field.x}");
            }
        }
    }
}
