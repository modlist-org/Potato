using System;
using System.Collections;
using System.Collections.Generic;

namespace Potato;

// Keep the lease in a using scope. Never retain Value beyond that scope.
public readonly ref struct ScratchLease<T> where T : class
{
    [ThreadStatic] private static T cached;
    [ThreadStatic] private static long generation;
    [ThreadStatic] private static bool inUse;

    private readonly long ticket;
    private readonly Action<T> clear;
    public T Value { get; }

    internal ScratchLease(Func<T> create, Action<T> clear)
    {
        this.clear = clear;
        if (inUse)
        {
            Value = create();
            ticket = 0;
            return;
        }

        Value = cached ??= create();
        ticket = ++generation;
        inUse = true;
    }

    public void Dispose()
    {
        // A stale copy of a lease must not release a subsequent borrow.
        if (ticket == 0 || ticket != generation || !inUse) return;
        clear(Value);
        inUse = false;
    }
}

public static class ScratchList<T>
{
    public static ScratchLease<List<T>> Rent() => new(static () => new List<T>(), static list => list.Clear());
}

public static class ScratchHashSet<T>
{
    public static ScratchLease<HashSet<T>> Rent() => new(static () => new HashSet<T>(), static set => set.Clear());
}

public static class BitArrayPool
{
    public static ScratchLease<BitArray> Rent(int length)
    {
        if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
        var lease = new ScratchLease<BitArray>(static () => new BitArray(0), static bits => bits.SetAll(false));
        lease.Value.Length = length;
        return lease;
    }
}
