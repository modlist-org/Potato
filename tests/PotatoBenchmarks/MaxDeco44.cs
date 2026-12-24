using System;
using System.Runtime.Serialization;
using DG.Tweening;
using HarmonyLib;
using Potato;
using UnityEngine;

internal sealed partial class VirtualFixture
{
    static void Burst44(DecoStore store)
    {
        // Populate the scheduler's compiled opacity lanes without a Unity decoder or scene.
        const int count = 14269;
        var type = typeof(VirtualDecorationScheduler);
        var scheduler = (VirtualDecorationScheduler)FormatterServices.GetUninitializedObject(type);
        void Set(string key, object value) => AccessTools.Field(type, key).SetValue(scheduler, value);
        int width = (int)AccessTools.Field(type, "Width").GetRawConstantValue();
        int mask = (int)AccessTools.Field(type, "OpacityBit").GetRawConstantValue();
        var lanes = new VirtualTween[count * width];
        var pending = new int[count];
        var live = new int[count];
        for (int i = 0; i < count; i++)
        {
            live[i] = i;
            pending[i] = mask;
            lanes[i * width + (int)Math.Log(mask, 2)] = new VirtualTween {
                Duration = 1, Ease = Ease.Linear, To = Vector4.one };
        }
        Set("logical", store);
        Set("count", count);
        Set("live", live);
        Set("pending", pending);
        Set("lanes", lanes);
        double t = .25;
        Warm("4.4 14,269-target opacity tick", () =>
        {
            scheduler.Tick(t);
            Check(store.At(0).Opacity == t && store.At(count - 1).Opacity == t, "opacity");
            t = 1 - t;
        }, 100);
        // The worker pool must give the bits that one thread gives.
        for (int i = 0; i < count; i++)
        {
            ref var lane = ref lanes[i * width + (int)Math.Log(mask, 2)];
            lane.Start = i % 7 * .01;
            lane.Ease = i % 3 == 0 ? Ease.OutExpo : Ease.InOutSine;
            lane.To = new Vector4(i * .37f, 0);
        }
        var serial = new float[count];
        for (int step = 1; step < 200; step++)
        {
            double song = step * .004;
            scheduler.Tick(song);
            for (int i = 0; i < count; i++) serial[i] = store.At(i).Opacity;
            scheduler.Tick(-1);
            DecoWorkers.Start();
            try { scheduler.Tick(song); }
            finally { DecoWorkers.Stop(); }
            for (int i = 0; i < count; i++) Check(store.At(i).Opacity.Equals(serial[i]), "parallel opacity");
        }
    }
}
