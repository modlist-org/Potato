# Chart probe

An optional Unity Mod Manager test mod that plays one chart in the editor with autoplay, records a song range and quits. Use it to compare the same chart with and without Potato. It does not reference Potato and does nothing unless the game is started with its two arguments.

## Setup

```sh
tests/ChartProbe/probe.sh build
```

The build finds the default Steam folder on macOS and Linux. Set `GameDir` for another location. With the game closed, copy `bin/ChartProbe` to `Mods/ChartProbe` yourself. The script never writes to the game folder.

## Capture

1. Copy the chart and choose the range in song seconds. The whole folder that holds the chart is copied, so keep the chart in its own folder.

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

6. Remove the launch options and `Mods/ChartProbe`.

## Output

Each capture writes two files beside `request.txt`. An existing label is refused.

- `LABEL.log`: milliseconds since the probe started, then the event: menu, editor, chart and song loading, `ready`, `playing`, the display and system settings, active mods, frame summary and `RESULT PASS` or `RESULT FAIL reason`. The same lines appear in the player log with the prefix `ChartProbe`.
- `LABEL.tsv`: one row for each frame, taken at the end of the frame.

| Column | Meaning |
|---|---|
| `frame` | Unity frame number |
| `mono_ms` | Monotonic clock in ms, on the same origin as the log |
| `song_s` | `songposition_minusi` in chart seconds |
| `tile` | Current tile |
| `focused` | 1 while the game had focus |

Rows start at the first frame at or after FROM and end with the first frame at or after TO. They stay in memory until the range ends. A capture cut short keeps its rows but reports `RESULT FAIL`.

## Comparing

- Compare `setup`, `system` and `mods` between captures first. Only the mod under test should differ.
- By default VSync and the FPS limit are off for that session. Set `Uncapped=0` when running `prepare` to keep the player's settings.
- `chart loaded` means the editor finished opening the chart. `song loaded` means its audio clip is available. The probe cannot see textures that a mod still loads in the background. Raise `Settle` (default 5 seconds) if images appear late.
- The operating system and Potato's texture cache make later loads faster. Do not treat the first and later loads as equal.
- The probe opens only the copy and never saves it. `verify` confirms that the original and copied `.adofai` files are unchanged. The game's last opened file setting is restored after loading.
