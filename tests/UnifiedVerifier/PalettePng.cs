using System;
using System.IO;
using System.Runtime.InteropServices;
using Potato;

internal sealed partial class VirtualFixture
{
    // 9 x 7 pixels with 40 colors: opaque, with alpha for the first 20, and one index beyond the palette.
    private static readonly string[] palettes =
    {
        "iVBORw0KGgoAAAANSUhEUgAAAAkAAAAHCAMAAADtRZdSAAAAeFBMVEUA/wAG+iUM9UoS8G8Y65Qe5rkk4d4q3AMw1yg20k08zXJCyJdIw7xOvuFUuQZatCtgr1BmqnVspZpyoL94m+R+lgmEkS6KjFOQh3iWgp2cfcKieOeocwyubjG0aVa6ZHvAX6DGWsXMVerSUA/YSzTeRlnkQX7qPKOReLEAAAAAI0lEQVR42mNiYOXiF5GUU2ZgYoYBGOs2M4bYbRjrNpI6ZmYAexoDxVMr8tcAAAAASUVORK5CYII=",
        "iVBORw0KGgoAAAANSUhEUgAAAAkAAAAHCAMAAADtRZdSAAAAeFBMVEUA/wAG+iUM9UoS8G8Y65Qe5rkk4d4q3AMw1yg20k08zXJCyJdIw7xOvuFUuQZatCtgr1BmqnVspZpyoL94m+R+lgmEkS6KjFOQh3iWgp2cfcKieOeocwyubjG0aVa6ZHvAX6DGWsXMVerSUA/YSzTeRlnkQX7qPKOReLEAAAAAFHRSTlMACBAYICgwOEBIUFhgaHB4gIiQmDpdxqgAAAAjSURBVHjaY2Jg5eIXkZRTZmBihgEY6zYzhthtGOs2kjpmZgB7GgPFUyvy1wAAAABJRU5ErkJggg==",
        "iVBORw0KGgoAAAANSUhEUgAAAAkAAAAHCAMAAADtRZdSAAAAeFBMVEUA/wAG+iUM9UoS8G8Y65Qe5rkk4d4q3AMw1yg20k08zXJCyJdIw7xOvuFUuQZatCtgr1BmqnVspZpyoL94m+R+lgmEkS6KjFOQh3iWgp2cfcKieOeocwyubjG0aVa6ZHvAX6DGWsXMVerSUA/YSzTeRlnkQX7qPKOReLEAAAAAFHRSTlMACBAYICgwOEBIUFhgaHB4gIiQmDpdxqgAAAAnSURBVHjaY2Jg5eIXkZRTZmBihgEY6zaExQcX+wEUgsreRlLHzAwAlIgExWqa/oUAAAAASUVORK5CYII="
    };

    static void PalettePng(string dir)
    {
        bool libraries = TexturePrefetch.Libraries;
        try
        {
            foreach (bool native in new[] { false, libraries })
            for (int kind = 0; kind < palettes.Length; kind++)
            {
                TexturePrefetch.Libraries = native;
                string path = Path.Combine(dir, $"palette{kind}{native}.png");
                File.WriteAllBytes(path, Convert.FromBase64String(palettes[kind]));
                var batch = new TexturePrefetch();
                try
                {
                    batch.Enqueue(path);
                    batch.Run();
                    using var image = batch.Take(path);
                    if (kind == 2)
                    {
                        Check(image == null || native, "index beyond the palette accepted");
                        continue;
                    }
                    var bytes = new byte[9 * 7 * 4];
                    Check(image != null && image.Size == bytes.Length && image.Alpha == (kind == 1), "palette PNG");
                    Marshal.Copy(image.Pixels, bytes, 0, bytes.Length);
                    for (int i = 0; i < bytes.Length; i++)
                    {
                        int x = i / 4 % 9, y = 6 - i / 36, color = (x * 5 + y * 3) % 40;
                        int expected = (i % 4) switch { 0 => color * 6, 1 => 255 - color * 5, 2 => color * 37 & 255, _ => kind == 1 && color < 20 ? color * 8 : 255 };
                        Check(bytes[i] == expected, $"palette PNG {kind} at {x},{y}, native {native}");
                    }
                }
                finally { batch.Cancel(); }
            }
        }
        finally { TexturePrefetch.Libraries = libraries; }
        Console.WriteLine("Palette PNG, with and without alpha PASS");
    }
}
