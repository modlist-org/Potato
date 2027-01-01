# MoveDecorations originalSize

Linux OpenGL Core and Vulkan passed `decogpu45` with a nonuniform scale,
a zero dimension and a missing sprite. The Mono verifier passed without
the Seedbean and Quartz fixtures.

On OpenGL Core, a copy of Workshop level 3748957885 loaded with 78 of 92
decorations virtual. Direct swaps on the four virtual rows gave 1× for
`cam` and `4_ms2`, and 2× for `5_lights` and `2_ms`. This check did not
play through the entire chart or measure FPS.

The change is in the shared managed assembly. No shader changes.
Windows D3D11/Vulkan and macOS Metal were not run.
