# ADOFAI Renderer audio

Renderer collects stock hits, countdowns and the ending cymbal from the conductor.
Virtual floors skip stock hit and hold lists, so Potato appends `AudioEventSpec`
entries to the song-time batch as the mixer seals it. The batch hook depends on
Renderer's internal `SealStaticEvents` signature. Audio integration requires a Renderer build with
`AudioEventSpec`.

Set `RendererFixture` to the installed `ADOFAIRenderer.dll` for `tests/run.sh`.
The managed test checks 10,001 virtual hits, a loop with an end time, preservation
of caller events and the return to live playback.

Linux isolated Unity probes on Dazzling used the installed Renderer mixer and
its bundled FFmpeg libraries. With capture state simulated, `-force-glcore` and
`-force-vulkan` each produced 2,094 hits at 48 kHz, first onset at sample 94,583,
and peak 0.2180146 in the first 307,200 frames. Full UI export, Windows
(Direct3D 11/Vulkan) and macOS (Metal) remain untested.
