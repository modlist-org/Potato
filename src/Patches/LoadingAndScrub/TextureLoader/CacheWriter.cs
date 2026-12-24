using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;

namespace Potato;

// Fills the disk cache after a load, on one low-priority thread that waits while a level plays.
internal static class CacheWriter
{
    // Smaller files decode about as fast as a cache file opens.
    private const int Smallest = 256 << 10;
    private const long Budget = 512L << 20;
    private static readonly Queue<TexturePrefetch.Image> queue = new();
    private static long copied;
    private static bool running;

    // The pixels are gone once the texture is uploaded, so the writer decodes this file again.
    internal static void Add(TexturePrefetch.Image image)
    {
        if (!TextureCache.Enabled || image.Size < Smallest) return;
        lock (queue)
            queue.Enqueue(new TexturePrefetch.Image { Path = image.Path, Length = image.Length, Time = image.Time,
                Width = image.Width, Height = image.Height, Profile = image.Profile, Format = image.Format });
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
            queue.Enqueue(new TexturePrefetch.Image { Path = path, Length = length, Time = file.LastWriteTimeUtc.Ticks,
                Width = texture.width, Height = texture.height, Format = texture.format, Pixels = pixels });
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
                image = queue.Dequeue();
            }
            bool copy = image.Pixels != IntPtr.Zero;
            int size = image.Size;
            try
            {
                var file = new FileInfo(image.Path);
                if (!file.Exists || file.Length != image.Length || file.LastWriteTimeUtc.Ticks != image.Time) continue;
                if (copy) Reorder(image);
                else
                {
                    image.Pixels = Marshal.AllocHGlobal(size);
                    if (!image.Decode(ref buffer)) continue;
                }
                TextureCache.Write(image.Path, image.Length, image.Time, image.Width, image.Height, image.Format, image.Pixels, size);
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
