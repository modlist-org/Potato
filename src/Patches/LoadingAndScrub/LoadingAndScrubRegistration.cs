using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace Potato;

public sealed partial class PatchRegistry
{
    partial void RegisterLoadingAndScrub()
    {
        LoadingIL.CheckAlgorithms();
        Register(new VfxScrubCompactionModule());
        Register(new MultiPlanetSeekIndexModule());
        Register(new DecorationBuildQuadFixModule());
        Register(new PrepVfxAndEventsFastModule());
        Register(new FastJsonAndDecodeModule());
        Register(new EditorSnapshotAndBatchModule());
        Register(new ClsAndScalingOptModule());
    }
}

internal static class LoadingIL
{
    [System.Diagnostics.Conditional("DEBUG")]
    internal static void CheckAlgorithms()
    {
        var items = new List<int> { 1, 2, 1, 3 };
        System.Diagnostics.Debug.Assert(VfxScrubCompactor.CompactSurvivors(items, new List<int> { 1 }) == 1 &&
            items.Count == 3 && items[0] == 2 && items[1] == 1);
        var changes = new[] { new SpeedEventAggregator.Change(0, true, 120), new SpeedEventAggregator.Change(0, false, 2) };
        System.Diagnostics.Debug.Assert(SpeedEventAggregator.TryAggregate(changes, 120, 1, 180,
            out float effective, out float outgoing) && effective == 2 && outgoing == 2);
        var root = (Dictionary<string, object>)FastJsonParser.ParsePartially("\ufeff{\"k\":1,\"k\":1e3,\"actions\":", "actions");
        System.Diagnostics.Debug.Assert(root.Count == 1 && root["k"] is float n && n == 1000f);
        System.Diagnostics.Debug.Assert(ClsAndScalingOptModule.RemoveRichTags("a<<b>c>d<") == "a<c>d<" &&
            ClsAndScalingOptModule.IsCjkPunctuation('。') && !ClsAndScalingOptModule.IsCjkPunctuation('.'));
        var impact = new EditImpact { Revision = 3, OldCount = 7, NewCount = 7,
            Mask = Dirty.Assets | Dirty.Decorations | Dirty.Path | Dirty.Timing | Dirty.Style };
        EditorDocument.Returned(ref impact, 2);
        System.Diagnostics.Debug.Assert((impact.Mask & (Dirty.Assets | Dirty.Decorations)) == (Dirty.Assets | Dirty.Decorations));
        EditorDocument.Returned(ref impact, 3);
        System.Diagnostics.Debug.Assert(impact.Mask == (Dirty.Path | Dirty.Timing | Dirty.Style));
#if DEBUG
        var loads = new[] { 3, 7 };
        var generations = new EditorSession.AssetGenerations(loads);
        System.Diagnostics.Debug.Assert(generations.Matches(loads));
        loads[0]++;
        System.Diagnostics.Debug.Assert(!generations.Matches(loads));
        loads[0]--;
        loads[1]++;
        System.Diagnostics.Debug.Assert(!generations.Matches(loads));
        generations.ExpectReload("");
        System.Diagnostics.Debug.Assert(generations.Matches(loads));
        generations.ExpectReload("song.ogg");
        System.Diagnostics.Debug.Assert(generations.Matches(new[] { 4, 9 }));
#endif
    }

    private static readonly Dictionary<short, OpCode> opcodes = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static).Select(f => (OpCode)f.GetValue(null)).ToDictionary(o => o.Value);

    // Metadata tokens move whenever a game update adds a member anywhere. Hash what they name instead.
    internal static uint BodyHash(MethodBase method)
    {
        var il = method.GetMethodBody().GetILAsByteArray();
        var typeArgs = method.DeclaringType.IsGenericType ? method.DeclaringType.GetGenericArguments() : null;
        var methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
        uint hash = 2166136261;
        void Mix(int value) => hash = unchecked((hash ^ (uint)value) * 16777619);
        void MixText(string text)
        {
            Mix(text.Length);
            foreach (char c in text) Mix(c);
        }
        for (int i = 0; i < il.Length;)
        {
            int start = i;
            short value = il[i++];
            if (value == 0xFE) value = unchecked((short)(0xFE00 | il[i++]));
            var kind = opcodes[value].OperandType;
            int operand = i;
            i += kind switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, i),
                _ => 4
            };
            bool token = kind is OperandType.InlineField or OperandType.InlineMethod or OperandType.InlineTok
                or OperandType.InlineType or OperandType.InlineString;
            for (int b = start; b < (token ? operand : i); b++) Mix(il[b]);
            if (!token) continue;
            int id = BitConverter.ToInt32(il, operand);
            if (kind == OperandType.InlineString) MixText(method.Module.ResolveString(id));
            else
            {
                var member = method.Module.ResolveMember(id, typeArgs, methodArgs);
                MixText(member.DeclaringType + "::" + member);
            }
        }
        return hash;
    }

    internal static int ChangedBodies;

    // Local slots and exception regions below belong to the audited body.
    // Pin those edits to the original body and reject changes from earlier transpilers.
    internal static bool Verified(MethodBase method, List<CodeInstruction> code, uint expected)
    {
        uint hash = BodyHash(method);
        if (hash != expected)
        {
            ChangedBodies++;
            Main.Warn($"{method.DeclaringType}.{method.Name} changed (0x{hash:X8}); its body patch is off.");
            return false;
        }
        var original = PatchProcessor.GetOriginalInstructions(method);
        if (original.Count != code.Count) return false;
        for (int i = 0; i < code.Count; i++)
        {
            var a = original[i];
            var b = code[i];
            if (a.opcode != b.opcode || a.blocks.Count != b.blocks.Count || a.labels.Count != b.labels.Count)
                return false;
            if (a.operand is LocalBuilder local)
            {
                if (b.operand is not LocalBuilder other || local.LocalIndex != other.LocalIndex) return false;
            }
            else if (a.operand is not Label and not Label[] && !Equals(a.operand, b.operand)) return false;
        }
        return true;
    }

    internal static void Insert(List<CodeInstruction> code, int index, params CodeInstruction[] instructions)
    {
        instructions[0].labels.AddRange(code[index].labels);
        code[index].labels.Clear();
        code.InsertRange(index, instructions);
    }
}
