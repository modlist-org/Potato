<div align="center">

# Potato

A Unity Mod Manager mod for smoother playback and faster loading of dense levels in **A Dance of Fire and Ice**.

[![AGPL-3.0](https://img.shields.io/badge/license-AGPL--3.0-blue)](LICENSE)
![v0.1.1](https://img.shields.io/badge/version-v0.1.1-287a65)
![ADOFAI / UMM](https://img.shields.io/badge/ADOFAI-UMM-526179)
![OpenGL · Vulkan · D3D11 · Metal](https://img.shields.io/badge/OpenGL%20%C2%B7%20Vulkan%20%C2%B7%20D3D11%20%C2%B7%20Metal-454c59)

[Benchmarks](#benchmarks) · [Features](#features) · [Platform Support](#platform-support) · [Build & Install](#build--install) · [License](#license)

</div>

## Benchmarks

On **Arche FULL at 1080p**, Potato led the heaviest section at **408 FPS** and had the lowest p99 frame time. TINU 1.5.0 led on average FPS and cold load time.

```mermaid
xychart-beta
    title "Arche FULL at 1080p"
    x-axis ["Vanilla", "StutterFix", "Potato", "TINU 1.5.0"]
    y-axis "FPS" 0 --> 900
    bar [140, 440, 805, 852]
    line [40.9, 75.3, 408, 210]
```

**Bars:** average FPS over 0–308 s · **Line:** FPS during the heaviest section (255–270 s)

| Metric | Vanilla | StutterFix | Potato | TINU 1.5.0 |
|---|---:|---:|---:|---:|
| Average FPS ↑ | 140 | 440 | 805 | **852** |
| Heaviest section FPS ↑ | 40.9 | 75.3 | **408** | 210 |
| Cold load ↓ | 23.63 s | 16.44 s | 3.87 s | **3.32 s** |
| p99 frame time ↓ | 24.92 ms | 9.63 ms | **3.47 ms** | 5.10 ms |

<details>
<summary><strong>Full benchmark methodology &amp; caveats</strong></summary>

- **Chart:** All four runs used the same copy of Arche FULL converted with `StorageServerLegacy` to preserve legacy visuals. Small differences remained in text and triangle placement.
- **Setup:** Linux, RTX 3060, 1920×1080 fullscreen, editor autoplay, VSync off, no FPS cap. The Unity runs used OpenGL Core. PipeWire captured the compositor output.
- **Cold start:** Each run used fresh game and chart copies in RAM, an empty profile and empty mod caches on NVMe. Loading ended when all textures were ready, even if the editor opened earlier.
- **Measurement:** FPS equals frames divided by elapsed song time. Each column represents one run. These results describe this chart and setup; they do not measure run-to-run variation.

</details>

## Features

- **Rendering:** Draw floors and decorations in batches and skip hidden regions.
- **Effects:** Combine compatible filters into fewer rendering passes.
- **Loading:** Decode images in parallel and reuse cached textures on later loads.
- **Gameplay:** Batch event bursts and reduce idle input processing.

<details>
<summary><strong>Architecture &amp; optimization breakdown</strong></summary>

| Component | How it reduces work |
|---|---|
| Virtual tiles & GPU instancing | Group repeated floor and decoration geometry so the GPU can draw multiple instances together. |
| Opaque occlusion & transparent cell culling | Skip covered regions and cells that contain only transparent pixels. |
| Filter chain & shader fusion | Run compatible effects in a shared shader pass to avoid intermediate draws. |
| Parallel PNG/JPEG loader & disk texture cache | Decode multiple images concurrently and store decoded textures on disk for reuse. |
| Burst batching & Rewired auto-skip | Group work during event spikes and skip unnecessary Rewired updates when input is idle. |

</details>

## Platform Support

> [!NOTE]
> Linux passed GPU probes on OpenGL Core and Vulkan. Windows and macOS shaders were compiled only. Vulkan, Direct3D 11 and Metal shaders run a startup self-test. If loading or validation fails, Potato logs a warning and uses stock shaders.

<details>
<summary><strong>4-API platform parity matrix</strong></summary>

| Platform | Graphics API | Verification |
|---|---|---|
| Linux | OpenGL Core | GPU probe and Arche FULL benchmark |
| Linux | Vulkan | GPU probe |
| Windows | Direct3D 11 | Compiled only |
| Windows | Vulkan | Compiled only |
| macOS | Metal | Compiled only |

</details>

## Build & Install

Install the .NET SDK and Unity Mod Manager for ADOFAI. From the repository root, run:

```sh
dotnet build Potato.csproj -c Release
```

This makes `bin/Release/Potato.zip`. The same zip is for Windows, macOS and Linux, and any of them can build it.

> [!TIP]
> The build reads game and mod manager assemblies from the default Steam installation. For another location, append `-p:GameDir="/path/to/game"` to the command. On macOS, use the folder that contains `ADanceOfFireAndIce.app`, not the app itself.

1. Close the game.
2. Unpack `Potato.zip` into `Mods/` under the game directory.
3. Launch the game and enable **Potato** in Unity Mod Manager.

With Bash and [Zig](https://ziglang.org) 0.17 on `PATH`, the Release build automatically builds and packages PotatoNative for Windows x64, Linux x64, and macOS Intel and Apple Silicon. Without these tools, it warns and packages any existing binaries in `native/bin`. If a library cannot load, image decoding falls back to `Potato.dll` or system libraries.

Linux and macOS also use these libraries for shared-cache scheduling during play. Windows uses CPU Sets directly.
This requires multiple equal L3 groups with at least 12 logical processors each. macOS treats placement as a hint.
Without an eligible CPU or library, the system scheduler stays in control. macOS may refuse a downloaded library.

## License

Potato is licensed under [AGPL-3.0-only](LICENSE). Yunizun alone may relicense the project and contributions under separate proprietary terms. This does not limit your rights under the AGPL. See [NOTICE](NOTICE) and the [contribution agreement](CONTRIBUTING.md).
