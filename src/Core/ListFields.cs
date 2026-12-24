using System;
using System.Collections.Generic;
using HarmonyLib;

namespace Potato;

internal static class ListFields<T>
{
    internal static readonly AccessTools.FieldRef<List<T>, int> Version = Bind<int>("_version");

    internal static AccessTools.FieldRef<List<T>, F> Bind<F>(string name)
    {
        var field = AccessTools.DeclaredField(typeof(List<T>), name);
        if (field == null || field.IsStatic || field.IsInitOnly || field.FieldType != typeof(F)) return null;
        try { return AccessTools.FieldRefAccess<List<T>, F>(field); }
        catch (Exception e) when (e is NotSupportedException or MemberAccessException or ArgumentException)
        {
            return null;
        }
    }
}
