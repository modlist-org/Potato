# ADOFAI Renderer audio

Renderer collects stock hits, countdowns and the ending cymbal from the conductor.
Virtual floors skip stock hit and hold lists, so Potato appends `AudioEventSpec`
entries to the song-time batch as the mixer seals it. The batch hook depends on
Renderer's internal `SealStaticEvents` signature. In 0.4.7-INDEV, Renderer
applies the category volume to both stock and API events. Potato passes the
original hit and hold volumes through unchanged.

Set `RendererFixture` to the installed `ADOFAIRenderer.Core.dll` for `tests/run.sh`.
The managed test checks 10,001 virtual hits, a loop with an end time, preservation
of caller events and the return to live playback.

Linux isolated Unity probes loaded Renderer 0.4.7-INDEV and its mixer on
Dazzling. With capture state simulated, `-force-glcore` and `-force-vulkan`
each produced 2,094 hits at 48 kHz. In the first 307,200 frames, peaks were
0.2180146 at default gain, 0 when muted, and 0.3270218 at unity gain.
Full UI export, Windows
(Direct3D 11/Vulkan) and macOS (Metal) remain untested.
