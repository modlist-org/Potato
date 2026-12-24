using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using Potato;
using UnityEngine;
using Image = Potato.TexturePrefetch.Image;
using Step = Potato.TexturePrefetch.Step;

// The read-ahead queue and its memory bounds, without workers or files. Only creating and uploading a texture is replaced.
// Every image counts as cached, so no sample is decoded.
internal static class TextureBounds
{
    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic;
    private const long Unlimited = long.MaxValue;
    private static readonly List<int> started = new();
    [DllImport("__Internal")]
    private static extern void mono_add_internal_call(string name, Frame callback);
    private delegate int Frame();
    private static int frame;
    private static readonly Frame Now = () => frame;

    private static T Get<T>(TexturePrefetch batch, string name) => (T)typeof(TexturePrefetch).GetField(name, Fields).GetValue(batch);
    private static void Set(TexturePrefetch batch, string name, object value) => typeof(TexturePrefetch).GetField(name, Fields).SetValue(batch, value);
    private static object Call(TexturePrefetch batch, string name, params object[] values) =>
        typeof(TexturePrefetch).GetMethod(name, Fields).Invoke(batch, values);

    private static bool Create(Image __0, ref IntPtr __result)
    {
        started.Add(__0.Order);
        __result = (IntPtr)1;
        return false;
    }

    private static bool Upload() => false;

    private static bool Stock(string __0)
    {
        started.Add(int.Parse(__0));
        return false;
    }

    internal static void Check()
    {
        mono_add_internal_call("UnityEngine.Time::get_frameCount", Now);
        var harmony = new Harmony("tests.texture-bounds");
        void Replace(Type type, string name, string with) => harmony.Patch(AccessTools.DeclaredMethod(type, name),
            prefix: new HarmonyMethod(typeof(TextureBounds), with));
        try
        {
            Replace(typeof(TexturePrefetch), "Create", nameof(Create));
            Replace(typeof(TexturePrefetch), "Upload", nameof(Upload));
            Bounded();
            Roomy();
            Ordinary();
            Replace(typeof(TextureManager), "LoadTexture", nameof(Stock));
            Order();
        }
        finally { harmony.UnpatchAll(harmony.Id); }
        Console.WriteLine("Texture read-ahead bounds PASS");
    }

    // The budget holds two images and the limit three. The last image is above the limit on its own.
    private static void Bounded()
    {
        var (batch, images) = Batch(80, 120, 40, 40, 40, 40, 40, 40, 40, 400);
        Pump(batch, images, 0, 1);
        Memory(batch, 80, 0);
        Decode(batch, images[0], images[1]);
        // An upload the render thread may not have taken counts twice.
        Pump(batch, images);
        Memory(batch, 80, 80);
        frame += 2;
        Pump(batch, images, 2);
        Decode(batch, images[2]);
        Pump(batch, images);
        frame += 2;
        Pump(batch, images);
        Memory(batch, 0, 120);
        // Requests go past a full limit, and only they do.
        Take(batch, images, 7, 7);
        Memory(batch, 400, 120);
        Take(batch, images, 5, 5);
        frame += 2;
        // Every image taken makes room for the next one in chart order.
        Take(batch, images, 0, 3);
        Take(batch, images, 1, 4);
        Take(batch, images, 2);
        Decode(batch, images[3], images[4]);
        Pump(batch, images);
        frame += 2;
        Pump(batch, images, 6);
        Decode(batch, images[6]);
        foreach (int left in new[] { 3, 4, 6 }) Take(batch, images, left);
        frame += 2;
        Pump(batch, images);
        Memory(batch, 0, 0);
    }

    // Everything fits: the largest go first, and smaller ones fill the rest of the budget.
    private static void Roomy()
    {
        var (batch, images) = Batch(80, Unlimited, 20, 40, 60, 28);
        Pump(batch, images, 2, 0);
        Decode(batch, images[2]);
        images[0].Failed = true;
        Decode(batch, images[0]);
        // A failed image returns its memory and goes to the game.
        Pump(batch, images);
        Memory(batch, 60, 60);
        Require(images[0].Step == Step.Stock && batch.Take(images[0].Path) == null, "failed image kept");
        frame += 2;
        Pump(batch, images, 1, 3);
        Memory(batch, 68, 60);
    }

    // The limit starts with the first image that charts were not read ahead for before, also where no more are taken.
    private static void Ordinary()
    {
        foreach (int most in new[] { 2048, 8192 })
        {
            var batch = new TexturePrefetch();
            Set(batch, "bound", 120L);
            Set(batch, "most", most);
            for (int i = 0; i < 2048; i++) batch.Enqueue(i.ToString());
            batch.Enqueue("0");
            Require(Get<long>(batch, "limit") == Unlimited, "ordinary chart limited");
            batch.Enqueue("2048");
            Require(Get<long>(batch, "limit") == 120, "large chart not limited");
            for (int i = 2049; i < 9000; i++) batch.Enqueue(i.ToString());
            Require(Get<int>(batch, "queued") == most, "image count");
        }
    }

    private static void Order()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{\"settings\":{\"version\":19,\"bpm\":120,\"bgImage\":\"level.png\"},\"angleData\":[0,0,0],\"actions\":[" +
                "{\"floor\":1,\"eventType\":\"MoveDecorations\",\"decorationImage\":\"swap.png\"}," +
                "{\"floor\":1,\"eventType\":\"MoveDecorations\",\"decorationImage\":\"b.png\"}," +
                "{\"floor\":2,\"eventType\":\"CustomBackground\",\"bgImage\":\"second.png\"}," +
                "{\"floor\":3,\"eventType\":\"CustomBackground\",\"bgImage\":\"a.png\"}],\"decorations\":[" +
                string.Join(",", new[] { "c", "b", "a", "c" }.Select(name => $"{{\"eventType\":\"AddDecoration\",\"decorationImage\":\"{name}.png\"}}")) + "]}");
            using var draft = StreamingChartLoader.Scan(path, CancellationToken.None);
            var names = (string[])Call(null, "Names", draft);
            Require(names.SequenceEqual(new[] { "second.png", "a.png", "level.png", "c.png", "b.png", "swap.png" }), "order " + string.Join(" ", names));
        }
        finally { File.Delete(path); }
        // Images left to the game's decoder go in the same order.
        var (batch, images) = Batch(80, Unlimited, 40, 40, 40);
        Get<List<Image>>(batch, "stock").AddRange(new[] { images[1], images[2], images[0] });
        started.Clear();
        while ((bool)Call(batch, "LoadStock")) { }
        Require(started.SequenceEqual(new[] { 0, 1, 2 }), "stock order");
    }

    private static (TexturePrefetch, Image[]) Batch(long budget, long limit, params int[] sizes)
    {
        var batch = new TexturePrefetch();
        Set(batch, "direct", true);
        Set(batch, "maxSide", 16384);
        Set(batch, "budget", budget);
        Set(batch, "limit", limit);
        Set(batch, "added", true);
        var images = sizes.Select((size, i) => new Image { Path = i.ToString(), Owner = batch, Order = i, Step = Step.Sized,
            Width = size / 4, Height = 1, Cached = new TextureCache.Entry() }).ToArray();
        foreach (var image in images) Get<Dictionary<string, Image>>(batch, "images").Add(image.Path, image);
        // Probes finish in any order.
        Get<List<Image>>(batch, "sized").AddRange(Enumerable.Reverse(images));
        return (batch, images);
    }

    // What a worker does with an image.
    private static void Decode(TexturePrefetch batch, params Image[] images)
    {
        var work = Get<Queue<Image>>(batch, "work");
        lock (work)
        {
            var left = work.Except(images).ToArray();
            Require(left.Length == work.Count - images.Length, "image not handed to the workers");
            work.Clear();
            foreach (var image in left) work.Enqueue(image);
            foreach (var image in images) image.Step = Step.Decoded;
            Get<List<Image>>(batch, "finished").AddRange(images);
            Monitor.PulseAll(work);
        }
    }

    private static void Pump(TexturePrefetch batch, Image[] images, params int[] expected)
    {
        started.Clear();
        Call(batch, "Pump", false);
        Verify(batch, images, expected);
    }

    private static void Take(TexturePrefetch batch, Image[] images, int index, params int[] expected)
    {
        started.Clear();
        Image taken = null, asked = images[index];
        var work = Get<Queue<Image>>(batch, "work");
        var thread = new Thread(() => taken = batch.Take(asked.Path)) { IsBackground = true };
        thread.Start();
        // A lost image would leave the caller waiting forever.
        var clock = Stopwatch.StartNew();
        while (!thread.Join(1))
        {
            Require(clock.ElapsedMilliseconds < 5000, $"request {index} never finished");
            lock (work)
                if (work.Contains(asked)) Decode(batch, asked);
        }
        Require(ReferenceEquals(taken, asked), $"request {index} was refused");
        Verify(batch, images, expected);
    }

    private static void Memory(TexturePrefetch batch, long reserved, long held) =>
        Require(Get<long>(batch, "reserved") == reserved && Get<long>(batch, "held") == held,
            $"reserved {Get<long>(batch, "reserved")} not {reserved}, or held {Get<long>(batch, "held")} not {held}");

    private static void Verify(TexturePrefetch batch, Image[] images, int[] expected)
    {
        Require(started.OrderBy(i => i).SequenceEqual(expected.OrderBy(i => i)), $"expected {string.Join(" ", expected)}");
        var waiting = Get<List<Image>>(batch, "sized");
        Require(waiting.OrderBy(i => i.Order).SequenceEqual(images.Where(i => i.Step == Step.Sized)), "waiting images lost or repeated");
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new Exception($"Texture bounds: {message}, started {string.Join(" ", started)}");
    }
}
