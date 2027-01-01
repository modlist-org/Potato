# Mid-chart countdown sync

Linux Unity player, isolated Dazzling copy, editor starts at tiles 825 and 826
with CalibrationFixer, Potato and Quartz Countdown. Quartz stretches six beats
from 496 to 248 BPM, adding `6 * 60 / 496` seconds to chart time.
Compare `song.timeSamples / frequency` with the DSP song position minus the
separate countdown and that stretch. Four samples per start showed 692–721 ms
early before the fix (OpenGL Core). After the fix the largest absolute error
was 18 ms on `-force-glcore` and 13 ms on `-force-vulkan` (rounded up).
This measures playback position, not speaker latency.

The player verifier's `CheckDeferredScrub` simulates the seek and clock
correction without requiring Quartz Countdown. It passed on Linux OpenGL Core.
Windows (Direct3D 11, Vulkan) and macOS (Metal) remain untested.
