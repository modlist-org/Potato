# Chart probe

An optional Unity Mod Manager test mod that plays one chart in the editor with autoplay, records a song range and quits. Use it to compare the same chart with and without Potato. It does not reference Potato and does nothing unless the game is started with its two arguments.

## Setup

```sh
tests/ChartProbe/probe.sh build
```

The build finds the default Steam folder on macOS and Linux. Set `GameDir` for another location. With the game closed, copy `bin/ChartProbe` to `Mods/ChartProbe` yourself. The script never writes to the game folder.

## Capture

1. Choose the range in song seconds, from 0 to below 36000. The script copies the whole folder that holds the chart, so keep the chart in its own folder.

   ```sh
   tests/ChartProbe/probe.sh prepare "/path/to/chart/level.adofai" 60 90 /tmp/probe-level
   ```

2. Start the game normally, disable Potato in Unity Mod Manager and quit.
3. Add the printed arguments to the game's Steam launch options, or to the command you normally start it with. Replace `LABEL`, for example with `stock-1`:

   ```
   -chartProbe "/tmp/probe-level/request.txt" -chartProbeLabel stock-1
   ```

   Start the game. Keep it focused and do not press anything. It opens the chart, plays from the first tile, records the range and quits.
4. Remove the arguments, enable Potato the same way, then capture again with label `potato-1`. Repeat with new labels, alternating the two, to see run-to-run variation.
5. Check the results:

   ```sh
   tests/ChartProbe/probe.sh verify /tmp/probe-level
   ```

   `verify` succeeds when the original and copied `.adofai` files still match the hash taken by `prepare`, there is at least one capture, and every capture has `RESULT PASS` and a non-empty `.tsv`. A failed capture makes it fail even if a later one passed. It prints the main log lines for you to read. It does not check songs, images or other chart files, look inside the `.tsv` or screenshots, or compare captures with each other.

6. Remove the launch options and `Mods/ChartProbe`.

## Screenshots

A separate request takes screenshots instead of timing frames. Prepare it in its own directory with up to 20 song times, at least 0.5 seconds apart. Then follow steps 2 to 6 above with this request.

```sh
tests/ChartProbe/probe.sh visual "/path/to/chart/level.adofai" /tmp/probe-visual 12 30.5 61
```

Playback runs in real time. Each shot is the first finished frame at or after its time, so two captures can differ by about a frame. `LABEL.tsv` has one row for each shot with its actual frame and song time, plus `target_s` and `image`. The images are `LABEL-01.png`, `LABEL-02.png` and so on. Use the same window size for both captures, hide mod overlays, and compare the song times before judging small differences in moving objects. Random effects can also differ. Do not use these runs for timing: reading the screen slows the frames around each shot.

## Output

Each capture writes two files beside `request.txt`. An existing label is refused.

- `LABEL.log`: milliseconds since the probe started, then the event: menu, editor, chart and song loading, `ready`, `starting` (what playback is waiting for), `playing`, the display and system settings, active mods, frame summary and `RESULT PASS` or `RESULT FAIL reason`. The same lines appear in the player log with the prefix `ChartProbe`.
- `LABEL.tsv`: one row for each frame, taken at the end of the frame.

| Column | Meaning |
|---|---|
| `frame` | Unity frame number |
| `mono_ms` | Monotonic clock in ms, on the same origin as the log |
| `song_s` | `songposition_minusi` in chart seconds |
| `tile` | Current tile |
| `focused` | 1 while the game had focus |

Rows start at the first frame at or after FROM and end with the first frame at or after TO. They stay in memory until the range ends. A capture cut short keeps its rows but reports `RESULT FAIL`.

The probe gives up after 180 seconds without the main menu, 120 without the editor, 10 minutes of chart and song loading, or 120 seconds without playback. During playback it stops if the song position does not advance for 10 seconds, or if playback takes 60 seconds longer than twice the expected time. The game can keep advancing the song position when audio output stops, so compare `audio-playing` and `audio-time` in the `setup` lines too. A frozen game cannot time out.

## Comparing

- Compare `setup`, `system` and `mods` between captures first. Only the mod under test should differ.
- By default VSync and the FPS limit are off for that session. Set `Uncapped=0` when running `prepare` to keep the player's settings.
- `chart loaded` means the editor finished opening the chart. `song loaded` means its audio clip is available. The probe cannot see textures that a mod still loads in the background. Raise `Settle` (1 to 600 seconds, default 5) if images appear late.
- The operating system and Potato's texture cache make later loads faster. Do not treat the first and later loads as equal.
- The probe opens only the copy and never saves it. The last opened file, last used folder, autoplay, VSync and FPS limit are restored before the game quits. A crash or force quit skips this.
