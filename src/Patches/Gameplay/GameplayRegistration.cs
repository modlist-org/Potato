using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace Potato;

public sealed partial class PatchRegistry
{
    partial void RegisterGameplayAndVfx()
    {
        Register(new VolumeTrackZeroAllocModule());
        Register(new HoldRendererDirtyCacheModule());
        Register(new DOTweenBatchAndHudHandlesModule());
        Register(new BeatAndFloorFastPathModule());
        Register(new InputAndPlayerZeroAllocModule());
    }
}

internal static class GameplayIL
{
    internal static MethodInfo Method<T>(string name, params Type[] args) =>
        AccessTools.DeclaredMethod(typeof(T), name, args) ?? throw new MissingMethodException(typeof(T).Name, name);

    internal static CodeInstruction Call<T>(string name) => CodeInstruction.Call(typeof(T), name);

    internal static void Require(bool match, string site)
    {
        if (!match) throw new InvalidOperationException("Unexpected IL: " + site);
    }

    // Permit internal loop labels, but never discard a jump into the replaced block.
    internal static void Replace(List<CodeInstruction> code, int start, int end, params CodeInstruction[] replacement)
    {
        Require(start >= 0 && end > start && end <= code.Count, "range");
        var labels = new HashSet<Label>();
        for (int i = start; i < end; ++i)
        {
            Require(code[i].blocks.Count == 0, "exception boundary");
            if (i != start) labels.UnionWith(code[i].labels);
        }
        for (int i = 0; i < code.Count && labels.Count != 0; ++i)
        {
            if (i >= start && i < end) continue;
            Require(!(code[i].operand is Label l && labels.Contains(l)) &&
                    !(code[i].operand is Label[] table && labels.Overlaps(table)), "incoming branch");
        }
        replacement[0].MoveLabelsFrom(code[start]);
        code.RemoveRange(start, end - start);
        code.InsertRange(start, replacement);
    }

    internal static void PropertyIds(List<CodeInstruction> code, int expected)
    {
        int count = 0;
        foreach (var op in code)
        {
            if (op.opcode == OpCodes.Ldstr && op.operand is string s && s.StartsWith("_", StringComparison.Ordinal))
            {
                op.opcode = OpCodes.Ldsfld;
                op.operand = typeof(ShaderPropertyIds).GetField(s.Substring(1)) ?? throw new MissingFieldException(s);
                ++count;
            }
            else if (op.operand is MethodInfo m && m.DeclaringType == typeof(Material) && m.Name.StartsWith("Set", StringComparison.Ordinal))
            {
                var args = m.GetParameters();
                Require(args.Length == 2 && args[0].ParameterType == typeof(string), m.Name);
                op.operand = Method<Material>(m.Name, typeof(int), args[1].ParameterType);
                --count;
                --expected;
            }
        }
        Require(count == 0 && expected == 0, "material properties");
    }
}
