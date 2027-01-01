using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;

namespace Potato;

// Finds what a method calls. Reflection lists no generic instances, and the engine's own methods are too many to compile
// all of them.
internal sealed class CalledCode
{
    private const int Depth = 3, Unknown = -1, Switch = -2, Call = -3;
    private const BindingFlags Public = BindingFlags.Public | BindingFlags.Instance;
    // Bytes of the operand, or one of the values above.
    private static readonly int[] small = new int[256], large = new int[256];
    private readonly HashSet<IntPtr> seen = new();
    private readonly HashSet<Type> keys = new();
    private readonly Dictionary<Assembly, string> names = new();
    private readonly Queue<(MethodBase Method, int Depth)> open = new();

    static CalledCode()
    {
        Array.Fill(small, Unknown);
        Array.Fill(large, Unknown);
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            var code = (OpCode)field.GetValue(null);
            (code.Size == 1 ? small : large)[code.Value & 255] = code.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => Switch,
                OperandType.InlineMethod => Call,
                _ => 4
            };
        }
    }

    // True for a method that was not seen before.
    internal bool Add(MethodBase method, int depth = 0)
    {
        if (!seen.Add(method.MethodHandle.Value)) return false;
        if (depth < Depth && JitPrewarm.HasBody(method)) open.Enqueue((method, depth));
        return true;
    }

    // The new methods that the next one calls. False when none is left.
    internal bool Next(List<MethodBase> result)
    {
        result.Clear();
        if (open.Count == 0) return false;
        var (method, depth) = open.Dequeue();
        try
        {
            if (method.GetMethodBody()?.GetILAsByteArray() is { } il) Read(method, il, depth + 1, result);
        }
        catch { }
        return true;
    }

    private void Read(MethodBase method, byte[] il, int depth, List<MethodBase> result)
    {
        Type[] types = method.DeclaringType is { IsGenericType: true } t ? t.GetGenericArguments() : null,
            own = method.IsGenericMethod ? method.GetGenericArguments() : null;
        for (int i = 0; i < il.Length;)
        {
            byte code = il[i++];
            int size = code != 0xFE ? small[code] : i < il.Length ? large[il[i++]] : Unknown;
            if (size == Unknown) return;
            if (size is Switch or Call && i + 4 > il.Length) return;
            if (size == Switch)
            {
                uint count = BitConverter.ToUInt32(il, i);
                if (count > (uint)(il.Length - i - 4) / 4) return;
                size = 4 + 4 * (int)count;
            }
            else if (size == Call)
            {
                size = 4;
                // A branch for a library that is not here must not end the search.
                try
                {
                    var called = method.Module.ResolveMethod(BitConverter.ToInt32(il, i), types, own);
                    if (Useful(called) && Add(called, depth))
                    {
                        result.Add(called);
                        Keys(called.DeclaringType, depth, result);
                    }
                }
                catch { }
            }
            i += size;
        }
    }

    private bool Useful(MethodBase m)
    {
        var type = m.DeclaringType;
        if (type == null || m.IsAbstract || m.ContainsGenericParameters || type.ContainsGenericParameters) return false;
        var assembly = type.Assembly;
        if (!names.TryGetValue(assembly, out string name)) names[assembly] = name = assembly.GetName().Name;
        // For a method of the engine this compiles the wrapper that calls it. Those of the runtime are special.
        if (!JitPrewarm.HasBody(m))
            return name.StartsWith("UnityEngine", StringComparison.Ordinal) && !m.IsConstructor && (m.GetMethodImplementationFlags() &
                (MethodImplAttributes.InternalCall | MethodImplAttributes.Runtime)) == MethodImplAttributes.InternalCall;
        // Compiling a method also runs the static constructor of its type, which can be slow or expect a scene.
        return type.TypeInitializer == null || assembly == typeof(JitPrewarm).Assembly || name == "UnityEngine.CoreModule" ||
            assembly == typeof(object).Assembly && (type.IsGenericType || type == typeof(Math) || type == typeof(Convert));
    }

    // A dictionary compares its keys through a comparer that no instruction names.
    private void Keys(Type type, int depth, List<MethodBase> result)
    {
        if (type is not { IsGenericType: true } || type.GetGenericTypeDefinition() != typeof(Dictionary<,>)) return;
        var key = type.GetGenericArguments()[0];
        if (!key.IsValueType || key.IsPrimitive || key.IsEnum || !keys.Add(key) || !typeof(IEquatable<>).MakeGenericType(key).IsAssignableFrom(key)) return;
        Take(key.GetMethod("GetHashCode", Public, null, Type.EmptyTypes, null));
        Take(key.GetMethod("Equals", Public, null, new[] { key }, null));
        if (typeof(object).Assembly.GetType("System.Collections.Generic.GenericEqualityComparer`1")?.MakeGenericType(key) is not { } comparer) return;
        Take(comparer.GetMethod("GetHashCode", Public, null, new[] { key }, null));
        Take(comparer.GetMethod("Equals", Public, null, new[] { key, key }, null));

        void Take(MethodBase method)
        {
            if (method != null && Useful(method) && Add(method, depth)) result.Add(method);
        }
    }
}
