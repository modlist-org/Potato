using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Potato;
using Image = Potato.TexturePrefetch.Image;
using Step = Potato.TexturePrefetch.Step;

// The read-ahead queue and its memory bounds, without workers, files or textures.
// Every image counts as cached, so no sample is decoded.
internal static class TextureBounds
{
    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly List<int> started = new();

    private static T Get<T>(TexturePrefetch batch, string name) => (T)typeof(TexturePrefetch).GetField(name, Fields).GetValue(batch);
    private static void Set(TexturePrefetch batch, string name, object value) => typeof(TexturePrefetch).GetField(name, Fields).SetValue(batch, value);

    private static void Start(TexturePrefetch batch, Image image)
    {
        started.Add(image.Order);
        image.Step = Step.Decode;
        Set(batch, "reserved", Get<long>(batch, "reserved") + image.Size);
        // Nothing else would finish the image the caller waits for.
        if (ReferenceEquals(Get<Image>(batch, "wanted"), image)) Finish(batch, image);
    }

    // Decoded, uploaded and taken by the render thread.
    private static void Finish(TexturePrefetch batch, Image image)
    {
        image.Step = Step.Ready;
        image.Held = image.Size;
        Set(batch, "reserved", Get<long>(batch, "reserved") - image.Size);
        Set(batch, "held", Get<long>(batch, "held") + image.Size);
    }

    internal static void Check()
    {
        Bounded();
        Roomy();
        Console.WriteLine("Texture read-ahead bounds");
    }

    // The budget holds two images and the limit three. The last image is above the limit on its own.
    private static void Bounded()
    {
        var (batch, images) = Create(80, 120, 40, 40, 40, 40, 40, 40, 40, 400);
        Pump(batch, images, 0, 1);
        Finish(batch, images[0]);
        Finish(batch, images[1]);
        Pump(batch, images, 2);
        Finish(batch, images[2]);
        Pump(batch, images);
        // Requests go past a full limit, and only they do.
        Take(batch, images, 7, 7);
        Take(batch, images, 5, 5);
        // Every image taken makes room for the next one in chart order.
        Take(batch, images, 0, 3);
        Finish(batch, images[3]);
        Take(batch, images, 1, 4);
        Finish(batch, images[4]);
        Take(batch, images, 2, 6);
        Finish(batch, images[6]);
        foreach (int left in new[] { 3, 4, 6 }) Take(batch, images, left);
        Require(Get<long>(batch, "held") == 0 && Get<long>(batch, "reserved") == 0, "memory not returned");
    }

    // Everything fits the limit: the largest go first, and smaller ones fill the rest of the budget.
    private static void Roomy()
    {
        var (batch, images) = Create(80, 1000, 20, 40, 60, 28);
        Pump(batch, images, 2, 0);
        Finish(batch, images[2]);
        Pump(batch, images, 1);
        Finish(batch, images[1]);
        Pump(batch, images, 3);
    }

    private static (TexturePrefetch, Image[]) Create(long budget, long limit, params int[] sizes)
    {
        var batch = new TexturePrefetch();
        batch.Allocator = image => Start(batch, image);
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

    private static void Pump(TexturePrefetch batch, Image[] images, params int[] expected)
    {
        started.Clear();
        typeof(TexturePrefetch).GetMethod("Pump", Fields).Invoke(batch, new object[] { false });
        Verify(batch, images, expected);
        Require(Get<long>(batch, "reserved") <= Get<long>(batch, "budget") &&
            Get<long>(batch, "reserved") + Get<long>(batch, "held") <= Get<long>(batch, "limit"), "bounds exceeded");
    }

    private static void Take(TexturePrefetch batch, Image[] images, int index, params int[] expected)
    {
        started.Clear();
        Image taken = null;
        // A lost image would leave the caller waiting forever.
        var thread = new Thread(() => taken = batch.Take(images[index].Path)) { IsBackground = true };
        thread.Start();
        Require(thread.Join(5000), $"request {index} never finished");
        Require(ReferenceEquals(taken, images[index]), $"request {index} was refused");
        Verify(batch, images, expected);
    }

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
