# Premixer pause verification

Linux Mono: UnifiedVerifier `v41`, `v40` and `editor` passed. Mono warned about a
runtime mismatch with UnityEngine.CoreModule. At 48 kHz stereo, the scheduled
bus replayed a frozen 64-frame block before the fix. Both scheduled and live
buses now skip 750 duplicate callbacks and resume with the same samples as
uninterrupted playback. The scheduled bus also accepts a backward seek.

The shared managed Release build was compiled on Linux. No graphics code changed.
No player or GPU probes ran (Linux GL Core/Vulkan, Windows D3D11/Vulkan, macOS
Metal). In-game confirmation remains open: pause during a hit in regular play
and editor autoplay with Quartz enabled, check menu sounds and resume timing,
and repeat the Linux PipeWire recording.
