using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;

namespace Potato;

// Fills the disk cache after a load, on one low-priority thread that waits while a level plays. Images an earlier level
// left behind follow those of the latest one, and take only the room that leaves.
internal static class CacheWriter
{
    // Smaller files decode about as fast as a cache file opens.
    internal const int Smallest = 256 << 10;
    private const long Budget = 512L << 20;
    // One queue per load, the latest last. None is empty.
    private static readonly List<Queue<TexturePrefetch.Image>> queue = new();
    private static long copied;
    private static bool running;

    // The pixels are gone once the texture is uploaded, so the writer decodes this file again.
    internal static void Add(TexturePrefetch.Image image)
    {
        if (!TextureCache.Enabled || image.Size < Smallest) return;
        lock (queue)
            Enqueue(new TexturePrefetch.Image { Path = image.Path, Length = image.Length, Time = image.Time,
                Width = image.Width, Height = image.Height, Profile = image.Profile, Format = image.Format, Source = image.Source, Packed = image.Packed });
    }

    // Only the player can decode this one. Copy its result before the upload releases it.
    internal static unsafe void Add(Texture2D texture, string path, long length)
    {
        if (!TextureCache.Enabled || !texture.isReadable || texture.mipmapCount != 1 ||
            texture.format is not (TextureFormat.ARGB32 or TextureFormat.RGBA32 or TextureFormat.RGB24)) return;
        var file = new FileInfo(path);
        var raw = texture.GetRawTextureData<byte>();
        if (raw.Length < Smallest || !file.Exists || file.Length != length || copied + raw.Length > Budget) return;
        var pixels = Marshal.AllocHGlobal(raw.Length);
        Buffer.MemoryCopy(NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(raw), (void*)pixels, raw.Length, raw.Length);
        lock (queue)
        {
            copied += raw.Length;
            Enqueue(new TexturePrefetch.Image { Path = path, Length = length, Time = file.LastWriteTimeUtc.Ticks,
                Width = texture.width, Height = texture.height, Format = texture.format, Pixels = pixels });
        }
    }

    private static void Enqueue(TexturePrefetch.Image image)
    {
        image.Load = TextureCache.Load;
        if (queue.Count == 0 || queue[queue.Count - 1].Peek().Load != image.Load) queue.Add(new());
        queue[queue.Count - 1].Enqueue(image);
    }

    private static TexturePrefetch.Image Dequeue()
    {
        var images = queue[queue.Count - 1];
        var image = images.Dequeue();
        if (images.Count == 0) queue.RemoveAt(queue.Count - 1);
        return image;
    }

    // The cache is full of this load and later ones. A smaller image might still fit, but finding it means decoding and
    // packing the rest as well.
    private static void Drop(int load)
    {
        lock (queue)
            while (queue.Count > 0 && queue[0].Peek().Load <= load)
            {
                foreach (var image in queue[0])
                {
                    if (image.Pixels == IntPtr.Zero) continue;
                    copied -= image.Size;
                    Marshal.FreeHGlobal(image.Pixels);
                }
                queue.RemoveAt(0);
            }
    }

    internal static void Start()
    {
        lock (queue)
        {
            if (running || queue.Count == 0) return;
            running = true;
            new Thread(Run) { IsBackground = true, Name = "Potato image cache", Priority = System.Threading.ThreadPriority.Lowest }.Start();
        }
    }

    private static void Run()
    {
        byte[] buffer = null;
        while (true)
        {
            while (VirtualTileRuntime.Running || TexturePrefetch.Loading) Thread.Sleep(100);
            TexturePrefetch.Image image;
            lock (queue)
            {
                if (queue.Count == 0) { running = false; return; }
                image = Dequeue();
            }
            bool copy = image.Pixels != IntPtr.Zero;
            int size = image.Size;
            try
            {
                if (TextureCache.Superseded(image)) continue;
                var file = new FileInfo(image.Path);
                if (!file.Exists || file.Length != image.Length || file.LastWriteTimeUtc.Ticks != image.Time) continue;
                if (copy) Reorder(image);
                else
                {
                    image.Pixels = Marshal.AllocHGlobal(size);
                    if (!image.Fill(ref buffer)) continue;
                }
                if (!TextureCache.Write(image.Load, image.Path, image.Length, image.Time, image.Width, image.Height, image.Format,
                    image.Pixels, size)) Drop(image.Load);
            }
            // The next load decodes this file again.
            catch (Exception) { }
            finally
            {
                Marshal.FreeHGlobal(image.Pixels);
                if (copy) lock (queue) copied -= size;
            }
        }
    }

    private static unsafe void Reorder(TexturePrefetch.Image image)
    {
        if (image.Format != TextureFormat.ARGB32) return;
        var pixels = (uint*)image.Pixels;
        for (int i = 0, count = image.Width * image.Height; i < count; i++) pixels[i] = TexturePrefetch.Swap(pixels[i]);
        image.Format = TextureFormat.RGBA32;
    }
}
