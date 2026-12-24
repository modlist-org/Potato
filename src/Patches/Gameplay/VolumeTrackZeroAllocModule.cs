using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using DG.Tweening;
using HarmonyLib;
using static Potato.GameplayIL;

namespace Potato;

public sealed class VolumeTrackZeroAllocModule : IPotatoModule
{
    public string Id => nameof(VolumeTrackZeroAllocModule);
    public string DisplayName => "Volume tracks";
    public string Category => "Gameplay & VFX";
    public bool IsEnabled(PotatoSettings settings) => settings.VolumeTrackZeroAlloc;
    public void OnResetCaches() { }

    public void Apply(Harmony harmony, PotatoContext ctx) =>
        harmony.Patch(Method<scrFloor>("Update"), transpiler: new HarmonyMethod(typeof(VolumeTrackZeroAllocModule), nameof(Volume)));

    private static IEnumerable<CodeInstruction> Volume(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var c = new List<CodeInstruction>(instructions);
        List<CodeInstruction> Skip()
        {
            Main.Log("Volume tracks: no matching stock allocation in scrFloor.Update; leaving IL unchanged.");
            return c;
        }

        // An earlier transpiler may already have replaced Sequence().
        var sequence = Method<DOTween>("Sequence");
        var output = AccessTools.Field(typeof(scrVolumeTrackerFloat), "output");
        var pulse = AccessTools.Field(typeof(scrFloor), "specialColorPulse");
        int sample = c.FindIndex(i => i.LoadsField(output));
        if (sample < 0) return Skip();
        int volume = c.FindLastIndex(sample, i => i.LoadsConstant((int)TrackColorType.Volume));
        int seq = c.FindIndex(sample + 1, i => i.Calls(sequence));
        int test = c.FindIndex(seq + 1, i => i.LoadsField(pulse));
        if (volume < 0 || seq < 0 || test < 0) return Skip();

        CodeInstruction Next(int index)
        {
            int next = c.FindIndex(index + 1, i => i.opcode != OpCodes.Nop);
            return next < 0 ? null : c[next];
        }
        var guard = Next(volume);
        int capture = c.FindIndex(sample + 1, i => i.opcode == OpCodes.Stfld);
        var save = Next(seq);
        var branch = Next(test);
        if (guard?.operand is not Label exit || (guard.opcode != OpCodes.Bne_Un && guard.opcode != OpCodes.Bne_Un_S) ||
            capture < 0 || capture >= seq || c[capture].operand is not FieldInfo field || field.FieldType != typeof(float) ||
            field.DeclaringType?.DeclaringType != typeof(scrFloor) || save?.operand is not LocalBuilder tween || !save.IsStloc() ||
            branch?.operand is not Label delayed || (branch.opcode != OpCodes.Brtrue && branch.opcode != OpCodes.Brtrue_S))
            return Skip();

        // Only relocate a private closure used for this sample and the delayed callback.
        int ctor = c.FindIndex(i => i.opcode == OpCodes.Newobj && i.operand is ConstructorInfo m && m.DeclaringType == field.DeclaringType);
        int owner = c.FindIndex(ctor + 1, i => i.opcode == OpCodes.Stfld && i.operand is FieldInfo f &&
            f.DeclaringType == field.DeclaringType && f.FieldType == typeof(scrFloor));
        int read = c.FindIndex(test + 1, i => i.LoadsField(field));
        int target = c.FindIndex(i => i.labels.Contains(delayed));
        int end = c.FindIndex(i => i.labels.Contains(exit));
        int use = c.FindIndex(seq + 1, i => i.IsLdloc(tween));
        if (ctor < 0 || owner <= ctor || owner >= volume || read <= test || target <= read || end <= target ||
            use < target || use >= end || c[seq].labels.Count != 0 || save.labels.Count != 0) return Skip();

        var init = c.GetRange(ctor, owner - ctor + 1);
        var setup = init.FindAll(i => i.opcode != OpCodes.Nop);
        if (setup.Count != 5 || !setup[1].IsStloc() || !setup[3].IsLdarg(0) ||
            init.Exists(i => i.labels.Count != 0 || i.blocks.Count != 0) ||
            c.GetRange(volume, end - volume).Exists(i => i.blocks.Count != 0)) return Skip();
        bool LoadsClosure(CodeInstruction i) => setup[1].operand is LocalBuilder local ? i.IsLdloc(local) :
            setup[1].opcode == OpCodes.Stloc_0 && i.opcode == OpCodes.Ldloc_0;
        int receiver = c.FindIndex(volume, LoadsClosure);
        int immediate = c.FindIndex(test, LoadsClosure);
        int callback = c.FindIndex(target, LoadsClosure);
        if (!LoadsClosure(setup[2]) || receiver < 0 || receiver >= sample || immediate < 0 || Next(immediate) != c[read] ||
            callback <= use || callback >= end || c.FindAll(LoadsClosure).Count != 4) return Skip();

        // Keep the stock pulse branch and color math. Only the delayed arm needs a closure and sequence.
        var value = generator.DeclareLocal(typeof(float));
        init[0].labels.Add(delayed);
        c[target].labels.Remove(delayed);
        init.Add(c[receiver].Clone());
        init.Add(new(OpCodes.Ldloc, value));
        init.Add(c[capture].Clone());
        init.Add(c[seq]);
        init.Add(save);
        c.InsertRange(target, init);
        c[read] = new CodeInstruction(OpCodes.Ldloc, value).MoveLabelsFrom(c[read]);
        c[immediate] = Call<VolumeTrackZeroAllocModule>(nameof(Count)).MoveLabelsFrom(c[immediate]);
        c[capture] = new CodeInstruction(OpCodes.Stloc, value).MoveLabelsFrom(c[capture]);
        c[receiver] = new CodeInstruction(OpCodes.Nop).MoveLabelsFrom(c[receiver]);
        c.Remove(save);
        c.RemoveAt(seq);
        c.RemoveRange(ctor, owner - ctor + 1);
        return c;
    }

    private static void Count() => ++PotatoStats.VolumeSeqsAvoided;
}
