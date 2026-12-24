using System;
using Potato;

// From Potato/ after a Release build, with MANAGED set to the player's Managed directory:
// dotnet /usr/share/dotnet/sdk/$(dotnet --version)/Roslyn/bincore/csc.dll -nostdlib+ -noconfig -optimize+ -out:obj/CoreChecks.exe -r:bin/Release/netstandard2.1/Potato.dll -r:"$MANAGED/mscorlib.dll" -r:"$MANAGED/System.Core.dll" tests/CoreChecks.cs
// MONO_PATH="$PWD/bin/Release/netstandard2.1" mono obj/CoreChecks.exe
static class CoreChecks
{
    static void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!condition) throw new Exception($"Core check failed at line {line}");
    }

    static void Sample()
    {
        using var list = ScratchList<int>.Rent();
        using var set = ScratchHashSet<int>.Rent();
        using var bits = BitArrayPool.Rent(32);
        Check(list.Value.Count == 0 && set.Value.Count == 0 && !bits.Value[31]);
        list.Value.Add(1);
        set.Value.Add(1);
        bits.Value[31] = true;
        PotatoStats.Sample(0.016f);
    }

    static void Main()
    {
        var first = ScratchList<int>.Rent();
        var stale = first;
        first.Dispose();
        using (var list = ScratchList<int>.Rent())
        using (var set = ScratchHashSet<int>.Rent())
        using (var bits = BitArrayPool.Rent(32))
        {
            Check(ReferenceEquals(stale.Value, list.Value));
            stale.Dispose();
            list.Value.Add(2);
            set.Value.Add(2);
            bits.Value[31] = true;
            Sample();
            Check(list.Value.Count == 1 && list.Value[0] == 2 && set.Value.SetEquals(list.Value) && bits.Value[31]);
        }

        for (int i = 0; i < 100; i++) Sample();
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; i++) Sample();
        Check(GC.GetAllocatedBytesForCurrentThread() == start);

        PotatoStats.ResetSampling();
        for (int i = 0; i < 3; i++) Check(PotatoStats.Collections(i) >= 0);
        PotatoStats.GetFrameTimes(out var avg, out var p95, out var p99, out var max);
        Check(avg == 0 && p95 == 0 && p99 == 0 && max == 0);
        for (int i = 1; i <= 513; i++) PotatoStats.Sample(i / 1000f);
        PotatoStats.GetFrameTimes(out avg, out p95, out p99, out max);
        Check(PotatoStats.Count == 512 && Math.Abs(avg - 257.5f) < 0.001f);
        Check(Math.Abs(p95 - 488) < 0.001f && Math.Abs(p99 - 508) < 0.001f && Math.Abs(max - 513) < 0.001f);
        Console.WriteLine("Core checks passed: nested leases, reuse, 10000 allocation-free samples, GC deltas, ring wrap and percentiles.");
    }
}
