using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Potato;

// ADOFAI Renderer replaces dspTime and mixes its own voices on the encoder thread.
internal static class RendererAudio
{
    internal static bool Capturing => Time.captureDeltaTime != 0;
    private static Func<bool> timelineActive;
    internal static bool TimelineActive => timelineActive != null && Capturing && timelineActive();

    internal static bool Attach(Harmony harmony, Assembly renderer)
    {
        var manager = renderer.GetType("ADOFAIRenderer.Core.RenderManager", true);
        var offline = renderer.GetType("ADOFAIRenderer.Util.Audio.OfflineAudioMixer", true);
        var spec = renderer.GetType("ADOFAIRenderer.API.Audio.AudioEventSpec", true);
        var seal = offline.GetMethod("SealStaticEvents");
        if (seal == null || seal.GetParameters().Length != 6 ||
            seal.GetParameters()[5].ParameterType != typeof(IEnumerable<>).MakeGenericType(spec))
            throw new MissingMemberException("Unexpected Renderer audio timeline");
        if (Harmony.GetPatchInfo(seal)?.Owners.Contains(harmony.Id) == true) return false;
        var active = (Func<bool>)AccessTools.PropertyGetter(manager, "IsCapturingActive").CreateDelegate(typeof(Func<bool>));
        append = (Func<object, object>)AccessTools.DeclaredMethod(typeof(RendererAudio), nameof(AppendVirtualSounds))
            .MakeGenericMethod(spec).CreateDelegate(typeof(Func<object, object>));
        createEvent = BuildEventFactory(spec);
        harmony.Patch(seal, prefix: new HarmonyMethod(typeof(RendererAudio), nameof(Seal)));
        timelineActive = active;
        return true;
    }

    // UI jobs have no RenderSession callback. Stream API events into the same song-time batch
    // as user events before Renderer seals it, without retaining a second chart-sized list.
    private static Func<string, double, double?, float, object> createEvent;
    private static Func<object, object> append;
    private static void Seal(object[] __args)
    {
        if (VirtualAudioBridge.Rendering) __args[5] = append(__args[5]);
    }
    private static object AppendVirtualSounds<T>(object events) =>
        ((IEnumerable<T>)events ?? Array.Empty<T>()).Concat(VirtualAudioBridge.RenderSounds().Cast<T>());

    internal static object SongEvent(string key, double at, double? end, float volume) =>
        createEvent(key, at, end, volume * (2f / 3f)); // API applies clip gain; game effects also scale by 2/3.

    private static Func<string, double, double?, float, object> BuildEventFactory(Type spec)
    {
        var key = Expression.Parameter(typeof(string));
        var at = Expression.Parameter(typeof(double));
        var end = Expression.Parameter(typeof(double?));
        var volume = Expression.Parameter(typeof(float));
        var category = spec.GetProperty("Category");
        var basis = spec.GetProperty("TimeBase");
        var init = Expression.MemberInit(Expression.New(spec),
            Expression.Bind(category, Expression.Field(null, category.PropertyType, "Hitsound")),
            Expression.Bind(basis, Expression.Constant(Enum.Parse(basis.PropertyType, "SongTime"))),
            Expression.Bind(spec.GetProperty("ClipKey"), key),
            Expression.Bind(spec.GetProperty("StartTime"), at),
            Expression.Bind(spec.GetProperty("EndTime"), end),
            Expression.Bind(spec.GetProperty("Loop"), Expression.Property(end, "HasValue")),
            Expression.Bind(spec.GetProperty("Volume"), volume));
        return Expression.Lambda<Func<string, double, double?, float, object>>(init, key, at, end, volume).Compile();
    }
}
