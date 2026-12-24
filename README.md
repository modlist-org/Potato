# Potato v0.1.0

Potato is a Unity Mod Manager performance mod for **A Dance of Fire and Ice**. It targets dense levels with many tiles, decorations and visual effects.

## What it optimizes

- Virtual tiles and GPU instancing reduce work when drawing floors and decorations. Opaque occlusion and transparent cell culling skip hidden or empty regions.
- Filter chain optimization and shader fusion reduce rendering passes.
- Parallel PNG/JPEG decoding and a disk texture cache speed up texture loading.
- Rewired auto-skip reduces idle input work. Burst batching groups work during event spikes.

Shaders target OpenGL Core, Vulkan, Direct3D 11 and Metal. Portable shaders run a startup self-test and fall back to stock shaders on failure. Linux OpenGL Core was tested for the benchmark below. Windows Direct3D 11/Vulkan and macOS Metal were compiled only.

## Arche FULL benchmark

One run per configuration on the same converted chart, Linux OpenGL Core, RTX 3060, 1920×1080 fullscreen, editor autoplay, VSync off, uncapped. Mod caches started empty. Frame statistics cover 0–308 seconds.

| Metric | Vanilla | Potato | TINU 1.5.0 |
|---|---:|---:|---:|
| Average FPS | 140 | 805 | 852 |
| Heaviest section, 255–270 s (FPS) | 40.9 | 408 | 210 |
| Cold load, all textures ready | 23.63 s | 3.87 s | 3.32 s |
| p99 frame time | 24.92 ms | 3.47 ms | 5.10 ms |

Potato averaged 5.8× vanilla FPS. In the heaviest section it reached 10× vanilla and 1.94× TINU's FPS.

## Build and install

Install the .NET SDK and Unity Mod Manager for ADOFAI. From the repository root:

```sh
dotnet build Potato.csproj -c Release
```

The project defaults to the Linux Steam installation. For another location, append `-p:GameDir="/path/to/game"` to the command. The build reads game and mod manager assemblies from that installation.

Close the game. Copy `bin/Release/net472/Potato.dll` and `Info.json` into `Mods/Potato/` under the game directory. Launch the game and enable Potato in Unity Mod Manager.

## License

Potato is available under [AGPL-3.0-only](LICENSE). Yunizun reserves exclusive rights to use, distribute and offer separate proprietary licenses for the project and contributions; see [NOTICE](NOTICE) and the [contribution agreement](CONTRIBUTING.md) before submitting changes.
