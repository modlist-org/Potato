## Checkpoint and fallback verification

Linux, ADOFAI r152, Virtual Tiles on, isolated player:

- OpenGL Core: a checkpoint on tile 24 with offset −1 saved tile 23. Missing a tile and retrying resumed on 23. The floor GPU probe passed.
- Vulkan: LORELEI saved tile 92 and resumed there after a miss. The separate floor GPU probe loaded the Vulkan bundle but reported 13 differing pixels on frame 6 before interruption.
- Go off the Vapor and the Virtual Tiles off run were interrupted. No result for either. The isolated player did not load the user's other mods.
- Windows (D3D11, Vulkan) and macOS (Metal) were not run. Only the shared managed assembly was built. No shader source changed.

Use `POTATO_PROBE=checkpoint` with `tests/player.sh` and its usual `SeedbeanChart` fixture. For a local chart, set `CheckpointChart` to its directory containing `main.adofai` and `ExpectedCheckpoint` to the first respawn tile. The probe misses after seven more tiles.

### Renderer compatibility follow-up

On Linux, `RendererFixture` pointed to the installed `ADOFAIRenderer.dll` for `tests/run.sh`. Both Renderer hooks together kept physical and virtual autoplay batching enabled. Adding an unknown observer restored the native path. This was a managed Harmony test, without Quartz or a running render. No GPU code changed. No game or GPU probes ran for this follow-up on Linux (OpenGL Core/Vulkan), Windows (D3D11/Vulkan) or macOS (Metal).
