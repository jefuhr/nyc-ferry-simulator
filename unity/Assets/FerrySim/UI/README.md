# UI

Owner: **wheelhouse-ui** (wave 2a: **scenario-panel-ui**). Assembly `FerrySim.Unity.UI` (namespace `FerrySim.UI`): the wheelhouse instrument panel, the HUD for external camera views, the scenario picker, and the debrief screen. Built with UI Toolkit only (no uGUI, no TextMeshPro); everything is drawn with `Painter2D` and plain labels.

The PlayMode tests write screenshots to `artifacts/unity/ui-*.png` (not committed): the panel at three moments of a crash stop and in a turn, by day and night, the alarm and contact states, a one-row contact latched between frames, no data (no source, and a run that has ended, with the HUD), 720p and 1440p, the HUD (also over a white backdrop), the dev toolbar and the debrief. For the water and the air and the picker: `ui-env-{day,night}-{720p,1440p}.png` (panel and HUD with a pack day's readouts), `ui-env-warnings-*` (outside the day's data, off the depth grid, a day without wind), `ui-env-nodata-day.png`, `ui-picker-{panel,hud}-{day,night}-{720p,1440p}.png` and `ui-picker-refusal-{day,night}.png`.

## Run it

- **Dev scene:** open `Scenes/UIDev.unity` and press Play. A `FakeTelemetrySource` plays the committed crash-stop sample in a loop; the toolbar (top right) switches day/night, ft/m, the alarm threshold, the panel and HUD, playback, the next CSV (the sample, then every CSV in `artifacts/maneuvers/`) and the debrief. **New run** opens the scenario picker on a `FakeScenarioHost` (the slice's landings, the 28 scenario days, the T- and K-class); starting a run restarts the sample at the chosen time and gives a `FakeEnvironmentSource` the chosen day. Its water and air are SYNTHETIC (a semidiurnal tide, a reversing East River stream, a steady south-westerly), not data, and the toolbar says so. The fake marks 2025-01-15 as a day without wind (in the packs built so far every day has wind) and refuses the K-class (the recording is a T-class), so both show. **Off grid** makes the fake count depth misses, to show the warning.
- **Rebuild the dev scene** (deterministic: the same bytes every time):
  `lockf -k "$HOME/FerrySim-cache/unity.lock" "$UNITY" -batchmode -nographics -quit -projectPath unity -executeMethod FerrySim.UI.Editor.UIDevSceneBuilder.Build -logFile "$PWD/artifacts/unity/scene-build.log"`, or the menu *FerrySim > UI > Rebuild UIDev Scene*.
- **Tests:** `UI/Tests/EditMode` and `UI/Tests/PlayMode` run with the project's tests (`unity/README.md`, `scripts/check.sh --only unity`). PlayMode needs graphics and writes the screenshots.

## Using it from other systems

Add `WheelhouseUI` to a GameObject. It creates its own `UIDocument` and panel settings and refreshes every frame from an `IVesselTelemetrySource`: the serialized one, else `WheelhouseUI.Source` set from code, else the first one in the scene (the bridge in preference to a fake).

| Member | For |
|---|---|
| `View.Palette`, `View.TogglePalette()` | Day and night palettes |
| `View.DistanceUnit`, `View.ToggleDistanceUnit()` | Feet or metres for depth, alarm threshold and track |
| `View.DepthAlarmThresholdMetres`, `View.StepDepthAlarmThreshold(±1)` | Shallow alarm threshold (steps of 1 ft or 0.5 m) |
| `View.AcknowledgeAlarms()` | Stops the alarm flashing (clicking the depth block does the same) |
| `View.PanelVisible`, `View.HudVisible` | Wheelhouse view vs external camera views |
| `View.Debrief.Show(recording, parameters)`, `View.Debrief.TryLoad(path)`, `View.DebriefVisible` | Debrief of an in-memory recording or a CSV (with `Show(recording, parameters, traffic)` or a CSV naming its traffic event log, also its traffic events) |
| `ConnectScenario(environment, catalog, launcher)` | The water and the air, and what the picker offers and starts (below) |
| `ShowScenarioPicker(true/false)`, `View.PickerVisible`, `View.TogglePicker()` | The scenario picker over the 3D view |
| `View.PickerVisibilityChanged` | Raised with true when the picker opens and false when it closes |

Key and controller bindings for these belong to the input profiles; the dev toolbar is only for the dev scene.

## Wiring the water, the air and the scenario picker

The panel's top strip and the HUD's second row read an `IEnvironmentReadoutSource`; the picker reads an `IScenarioCatalog` and starts runs through an `IScenarioLauncher` (all three in `Sim/`, owned by the coordinator; unity-environment implements them and exposes them on `SliceBootstrap`). A scene connects them in one of two ways:

1. **From code (preferred for the slice).** Once the simulation side has built them, for example in `SliceBootstrap.Awake`:

   ```csharp
   wheelhouseUI.ConnectScenario(environmentReadouts, scenarioCatalog, scenarioLauncher);
   ```

   Any argument may be null: missing readouts read `---`, and a picker without a catalog or launcher shows why it cannot start, with Start disabled. What `ConnectScenario` sets is never replaced by a scene search, and it can be called before or after `WheelhouseUI` is enabled. To open the picker, call `wheelhouseUI.ShowScenarioPicker()` from a key binding or a menu (it reads the catalog again each time it opens).
2. **Serialized references.** `WheelhouseUI` has `environmentSource`, `scenarioCatalog` and `scenarioLauncher` fields; each takes a component implementing the interface (the launcher may be left empty when the catalog component is also the launcher). Fields left empty are filled at enable time with the first such component in the scene, preferring anything to the UI's fakes, as the telemetry source is found today.

The picker's keys (Tab, Up, Down, Page Up, Page Down, Home, End, Enter, Escape) are ones the Helm map does not use (`Input/README.md`), and its fields swallow the UI's directional navigation, which the Input System's default UI actions also raise for W, A, S and D. So the picker never steers the boat and the lever keys never change the picker. The Input System still reads the helm keys while the picker is open, though, so a host that wants the boat to wait can pause the run or hold the helm on `View.PickerVisibilityChanged`. The slice scene does both: `SliceBootstrap` connects the runner and itself, opens the picker on the helm's new-run key (N), and pauses the run and holds the helm while the picker is open (Slice/README.md).

The UI relies on these parts of `IEnvironmentReadoutSource` and the catalog contract:

- **`HasEnvironment`**: while it is false, or there is no source, every water and air readout shows `---`, no coverage warning shows, and the clock is New York time from the telemetry, as it was before (no date). A scene source that has been destroyed counts as no source.
- **`Kind` and `LocalUtcOffset`**: a pack run's clock is local time from the offset, labelled EDT (-4 h) or EST (-5 h), with the date beside it. Calm and uniform runs carry no offset, so their clock is UTC, labelled UTC, with the UTC date, and the strip says CALM or UNIFORM.
- **`WaterLevelNavd88`, `WaterLevelRate`**: NaN means the run has no tide (calm and uniform), shown as `---` with no trend.
- **`WindMissing`**: the wind reads NO WIND DATA, never the still air the simulation uses on such a day.
- **`TimeHolds`, `DepthMisses`**: per-run counts. Any count above zero shows its warning (OUTSIDE DAY'S DATA beside the clock on the panel and on the HUD, OFF DEPTH GRID in the depth block and on the HUD): filled while the count is rising, and for 1 s of simulated time after it last rose, then outlined (it happened earlier in this run). The warnings start over when the telemetry source, its `RunId` or the environment source changes, and are hidden but not forgotten while `HasEnvironment` is false.
- **`IScenarioCatalog`**: the lists are shown in the order given, never re-sorted. `ScenarioDay.Date` is yyyy-MM-dd; a date that is not still appears, in an OTHER column. Start calls `TryCreate`, then `IScenarioLauncher.TryStart` with the settings `TryCreate` made; a refusal shows inline as its reason (or "no reason was given" when the reason is empty), and an exception from either is logged and shown as one sentence. After a successful start the picker closes.

The UI relies on these parts of `IVesselTelemetrySource` (contract version 2):

- **`HasTelemetry`**: while it is false every readout on the panel and the HUD shows `---`, no alarm is shown and the status bar says NO DATA, whatever `State` and `Telemetry` still hold. A scene source that has been destroyed counts as no source. An unset `ScenarioStartUtc` (`default`) is never formatted: the clock shows `---`.
- **`RunId`**: when it or the source itself changes, the panel forgets the previous run: the depth alarm and its acknowledgement, and the contact episode. A dropout within one run (`HasTelemetry` false for a while) keeps them.
- **`Contact`**: the contact indicator is driven by the latch, which counts every physics step with contact, never by `Telemetry.ContactForce` sampled at frame time. A run's latest step is `round(100 × State.Time) − 1` (time is `SimulationClock.TimeAtStep(stepCount)`), which is how the indicator tells a touch still going on from one that ended between frames. `Telemetry.ContactForce` is only checked for being finite: a non-finite reading shows `---`, not NONE.

## What a captain sees first, and why

The panel is ordered by what goes wrong first in close-quarters handling of a twin-screw boat, and by where things are on the boat.

1. **Is each engine actually in gear?** The gear badges (NEUTRAL, AHEAD, ASTERN, SHIFTING) are the boldest text in each engine column, directly under that engine. Believing you have drive while the clutch is still shifting is the classic landing mistake, so the three states differ by fill, outline and word, not just color: AHEAD and ASTERN are filled, SHIFTING is filled amber (no reliable drive yet), NEUTRAL is only outlined. None of them flash; shifting is normal.
2. **Command against response, per engine.** Each engine has one column: lever command (what I asked for), gear (what the clutch is doing), engine rpm (needle and digits) and shaft direction and rpm (what the propeller is doing). The delay between them is what a learner has to feel (3.2 s from AHEAD to ASTERN in the recorded crash stop), and keeping it in one column shows it without hunting. Port is on the left and starboard on the right; the levers sit toward the middle like the twin control head.
3. **Where am I going, and how fast?** Heading and speed over ground are the largest numerals on the panel. Over-ground speed is primary because it decides a landing; speed through water sits beside it, so the difference shows the current. The compass card turns under a fixed lubber line, and a dashed course-over-ground vector shows set and drift against the heading.
4. **The rudders.** One horizontal scale: port side on the left, starboard on the right (red and green by day), the port rudder's pointer above and the starboard rudder's below, each with its own readout. Hard-over marks come from the vessel file.
5. **Depth and contact stay quiet until they matter.** Depth under keel is a calm readout until it drops below the alarm threshold; then it is the only flashing thing on the screen (1 Hz, well under the 3 flashes per second photosensitivity limit) until acknowledged, then steady until the depth recovers past a hysteresis band. Every new run starts with a fresh alarm, so an acknowledgement never carries over. Contact is not an alarm, because touching the fenders at a landing is normal: it lights steady orange with the force while the latest physics step touches, then shows the episode's peak, outlined, for 3 s of simulated time after the last touching step. It comes from the source's per-step latch, so a touch that lasts one 10 ms step between two rendered frames is still shown.
6. **The water and the air** sit in the top strip, between the vessel and the clock: the tide (height above NAVD88 in the depth unit, with an arrow and RISING, FALLING or STEADY), the current's set (where it flows toward, °T) and drift (kn), and the wind (where it comes from, °T, and kn). They change over minutes, not seconds, and set up an approach rather than steer it, so they are read the way an overhead wind and tide display is: a glance before and during a landing, not a needle to watch. Each group has a fixed width and its values sit in fixed right-aligned boxes, so nothing shifts as they change. When the run's clock has gone outside the day's data, OUTSIDE DAY'S DATA stands beside the clock, in place of the date, because that is what it qualifies (the strip has no room for both); when the depth comes from the pack's stand-in for water outside its depth grids, OFF DEPTH GRID appears in the depth block itself, next to the number it qualifies. Both are caution-filled while it is happening and outlined once it has stopped, like a finished contact, and neither flashes.
7. **Clock, date, vessel and elapsed time** are the smallest, in the top strip: for logs and the debrief, not for driving. A pack run's clock is local time on the scenario day with its date (MON 14 JUL 2025: the weekday matters on a ferry route); calm and uniform runs read UTC, labelled. Without an environment source the clock is New York local time from the scenario's UTC start, as before; when CSV playback has no recorded start it says ASSUMED START beside the clock.

8. **Traffic, on runs with it.** The CPA alarm (`TrafficReadout`), one line docked to the panel's top edge, right-aligned above the starboard column, so no instrument below moves: the state, then the nearest threatening vessel's CPA (in the depth unit), TCPA (m:ss, PAST once the closest point is behind) and true bearing, and its name. ALARM (a vessel closing to the alarm's CPA within its TCPA) and COLLISION (the hull overlapping a vessel's rectangle) fill it in the alarm colour, steady: the depth alarm stays the only flashing thing on the panel, and a CPA alarm is a call to look outside, not a gauge. CLEAR names the nearest vessel within a nautical mile; NO TRAFFIC NEAR says there is none. The panel's 1280 by 720 design has no free space for it inside (the depth and contact blocks fill the centre's right-hand column), which is why it sits on the edge. It reads the source's `ITrafficReadoutSource` (the runner); a source without traffic, and every run without it, shows the panel exactly as before, with the strip hidden.

The HUD carries the same water and air under its main readouts, in two fixed rows (the tide and the current, then the wind) with the clock beside them, and both coverage warnings on a line of their own when they show, so an external view loses none of it.

## The scenario picker

A card over the 3D view, clear of the panel: LANDING (the catalog's landings, in its order, with a search box above the list: typing narrows the list to the names containing the text, case-insensitive, and Up, Down and Enter work from the box; the selected landing is kept in view, and when the search hides it the first landing shown is selected, so typing then Enter starts there; clearing the search shows every landing again and keeps the choice; a search with no match keeps the choice and says so), DAY (a calendar with one column per Monday-to-Sunday week, so weekday and weekend read at a glance; a day without wind data carries `*`, explained underneath), START TIME (local, 24 h, 5-minute steps, 00:00 to 23:55, with the day's EDT or EST beside it; it does not wrap past midnight) and VESSEL. A line under the fields says the whole choice in words; Start sits beside it, filled like an engaged gear because it is the one action. A refusal appears under Start in caution color, as the catalog's or launcher's own sentence, and the picker stays open; changing any field clears it. 09:00 is the first time offered, as the existing scenarios start; after that the picker starts from the session's last choice (`ScenarioPicker.SessionChoice`, memory only, nothing written to disk).

## Honest instruments

- Needles and numbers show the latest sample, with no smoothing or animation. The fake source holds the most recent CSV row, like the fixed-step bridge, instead of interpolating.
- Every number is rounded to the resolution it claims (0.1 kn, 1°, 1 rpm, 1% of lever travel, 0.1 below 100 ft or m and whole units above). Anything missing or meaningless reads `---`: no data, a non-finite value (including an unknown contact reading), or a course over ground below 0.2 kn.
- Settings that are still guesses say so where they are shown: the 5 ft alarm default reads `ALARM BELOW 5.0 ft · PLACEHOLDER` on the panel, and the dev toolbar and the debrief call it a placeholder default and unit, pending crew input.
- Labels say exactly what is measured: heading and course are true (°T), SOG is over ground, STW is through water (negative going astern), depth is under the keel.
- Dial markings come only from the vessel file: a redline from rated rpm and hard-over marks appear only when those values exist (otherwise generic scales without them), and the lever notches show the control model's clutch-in position. The shipped hard-over angles are crew-reported; the other markings retain their individual parameter provenance in `vessels/*.json`.
- Throttle is not shown: the CSV does not carry it, so the fake source reports NaN rather than inventing a number.
- The water and the air are rounded the same way: tide to 0.1 ft or m, set and wind direction to 1°, drift to 0.1 kn, wind to whole knots (the station data does not support tenths). A set is `---` when the drift reads 0.0 kn and a wind direction when the wind reads 0 kn: slack water and calm air have no direction worth showing. A day without wind data reads NO WIND DATA, not the still air the simulation uses then. A run without tide (calm, uniform) reads `---` for the tide, never 0.0.
- The tide reads STEADY while it changes by less than 3 cm (0.1 ft) an hour, about ten minutes either side of high and low water, so a near-zero rate never flickers between RISING and FALLING.

## Day and night

- Colors live in C# (`Display/InstrumentPalette.cs`); the style sheet only lays things out, and elements carry role classes (`fs-c-text`, `fs-bg-face` and so on) that the palette fills in. `PaletteTests` measures the rules below.
- **Day** is a dark console with bright numerals, like real consoles that keep glare off the windows: primary numerals at least 7:1 contrast (WCAG AAA), captions and units at least 4.5:1 (AA), graphics at least 3:1. Every day text color is tested against every background it is drawn on, and a PlayMode test checks every visible label as rendered. The HUD and the dev toolbar float over the 3D view, so their backing is opaque: a translucent one measured 3.16:1 over the test backdrop and worse over bright sky.
- **Night** is dim red to amber only: no blue, green or white light (red ≥ green ≥ blue, green at most 0.65 of red), luminance capped, numerals still at least 3:1. Port and starboard lose red and green at night and are told apart by position and their P/S labels. Buttons and fields take palette colors too, so nothing shows neutral grey light.
- Nothing relies on color alone: gear by fill and word, plot series by solid and dashed lines, debrief events by shape (diamond gear shift, circle contact, triangle depth alarm, square traffic CPA alarm, cross collision with traffic, two bars alongside a vessel at the start), the tide's trend by arrow and word, coverage warnings by fill and outline as well as their words, the picker's selection by fill, and days without wind by a mark.
- The picker, the readouts of the water and the air and the coverage warnings use the existing roles only (`PaletteTests.Day_PickerAndEnvironmentPairsMeetWcagAA` names each pairing), its buttons and scroll bars included, so nothing shows the theme's grey light at night. A focused field has a ring in the text color.

## Layout and scaling

The UI is designed at 1280×720 reference pixels and `PanelSettings` scale it with the screen (matching width and height equally), so 2560×1440 is exactly 2×. A PlayMode test renders both and checks that every instrument sits at the same panel-space position and inside the panel. The panel is the bottom 300 reference pixels (42% of a 16:9 screen); the HUD sits at the bottom centre, lifted above the panel if both are shown. The console has no spare height at 300 px (the compass fills its row), so the water and the air went into the top strip rather than taking height from the 3D view. The picker sits over the 3D view, below the dev toolbar and clear of the panel, or of the HUD in an external view; tests check both at both resolutions. When the panel and the HUD are shown together, the HUD is lifted into the 3D view and the open picker covers it.

## Allocation

The panel and the HUD allocate nothing per frame under way, the water and the air included, except the clock string once per displayed second and the date string once per displayed day (at local midnight). The HUD shows the panel's clock string rather than building its own. `RefreshAllocationTests` (EditMode) and `MovingRefreshAllocationTests` (PlayMode, which writes `artifacts/health/moving-refresh*.txt`) measure it.

## Debrief

Loads a ferrysim telemetry CSV (CLI or Unity run) or takes a `TelemetryRecording` from memory. It plots the track (north up, equal scale on both axes, the boat drawn to length at the cursor), speed (SOG, STW), heading (HDG, COG), controls (levers and helm as % of travel, drawn as steps because they hold until the next sample) and rudder angles against time. Gear shifts are one event from leaving a steady gear to reaching the next, with the shift time; contacts are episodes (touches within 3 s are one landing); depth alarms run the panel's own alarm logic over the recording. When the recording carries the threshold in force at each sample (the optional `depth_alarm_threshold_m` column), reconstruction uses that history; otherwise it uses the current threshold. A note under EVENTS says the depth alarms are reconstructed from the recording and may differ from alarms that sounded live, and identifies which threshold is used. Scrub by dragging on any plot or the timeline, clicking the track, the arrow keys (Shift for 10 samples), or the event list.

**Traffic.** A Unity run with traffic records its events in `<run>.traffic.csv` beside the telemetry (Sim/README.md, Traffic); `TryLoad` reads it when the CSV's header names it (`traffic_events`) and refuses a missing or malformed one with an error naming it. Its CPA alarms are events from raised to cleared, with the vessel (name, class, MMSI) and the least CPA while it was up (for an alarm still up when the recording ended, the least so far from the log's open-episode snapshot; an older log without the snapshot has only the CPA it rose at, shown as "starting CPA", never as a minimum); its collisions run from the first overlapping step to the last, with the speed the two closed at; a vessel the run started alongside (within the alongside margin at the first step, so neither an alarm nor a collision) runs from the start until they parted ("never parted" when the run ended first), with the least range between them, drawn as two bars side by side and shaded in the dim text colour. They are the run's own, made at its physics steps, never a recalculation; the note under EVENTS says so and gives the limits, estimates pending crew review.

## Telemetry files

- `Telemetry/TelemetryCsv.cs` reads format version 1 by column name (extra columns are ignored) and converts kn, deg and rpm back to SI. Malformed files are errors naming the line and column, never silent zeros.
- The `# scenario_start_utc:` header the Unity run recorder writes (ISO 8601, for example `2026-06-01T13:00:00Z`) sets the playback clock; a malformed one is an error. CLI files have none, so `FakeTelemetrySource` falls back to its inspector setting and the panel marks the clock ASSUMED START.
- The optional `depth_alarm_threshold_m` column (metres under the keel, one per row) is the alarm threshold in force at each sample. Nothing writes it yet; the bridge recorder could. The CLI and `tools/plot_maneuver.py` skip it like any extra column.
- `Telemetry/TelemetryCsvWriter.cs` writes the same format digit for digit as the CLI's `CsvRecorder`, plus the threshold column when a recording has it; the committed sample round-trips byte for byte. A Unity run can collect `TelemetryRecordingBuilder.Add(state, telemetry, controls)` at 10 Hz and save it with the writer.
- `FakeTelemetrySource` plays a recording through the contract: no telemetry before the first row or after the end, a new `RunId` for every load, loop and seek backwards, and a contact latch that counts every row with contact up to the one shown.
- `Samples/t-crash-stop.csv` is unmodified CLI output (`ferrysim maneuver crash-stop --vessel vessels/t-class.json`), used by the dev scene and the tests.
- Development tools resolve paths and `vessels/<id>.json` against the repository root (`UIRepoPaths`), so they work in the editor, not in a player build.

## Folders

| Folder | Contents |
|---|---|
| `Display/` | Units and readout formatting (also for the water and the air), gear-state logic, depth alarm, contact and coverage monitors, New York time, dial scales, palettes, `EnvironmentDisplay` |
| `Telemetry/` | CSV reader and writer, recordings, `FakeTelemetrySource`, vessel file loading |
| `Instruments/` | Vector-drawn instruments: tachometer, lever, rudder, compass, gear badge, tide trend arrow |
| `Panel/` | The panel, HUD, the water and air row, root view, panel settings and the `WheelhouseUI` host |
| `Scenario/` | The scenario picker and its fields (the landing list with its search box and notes); `FakeScenarioCatalog` (slice and harbor shapes), `FakeScenarioHost` and `FakeEnvironmentSource` for the dev scene and tests |
| `Debrief/` | Plot scaling, event detection, plots, track, timeline and the debrief screen |
| `Resources/FerrySimUI/` | Style sheet (layout only) and the runtime theme |
| `Editor/` | `UIDevSceneBuilder` (editor-only assembly) |
| `Scenes/`, `Samples/` | Dev scene and the sample CSV |
| `Tests/EditMode`, `Tests/PlayMode` | Logic tests; rendered panel, HUD, debrief and dev-scene tests with screenshots |

## Placeholders to confirm

- Depth reads in **feet** by default and the shallow alarm defaults to **5 ft under the keel**, both until crew say what they use. The panel, the dev toolbar and the debrief mark the default as a placeholder.
- There is no hard-contact alarm: what counts as a hard landing is a question for crew.
- The fonts are UI Toolkit's default runtime font; its digits are not strictly fixed-width, so readouts are right-aligned in fixed boxes.
- The tide reads above **NAVD88**, the datum the packs and the depths use; tide tables and charts use MLLW (below).
- The STEADY band (3 cm an hour), whole-knot wind, and the coverage warnings' 1 s hold are display choices pending crew input.
- Calm and uniform runs read their clock in UTC because they carry no local offset (the contract's choice); a captain may prefer New York time there too.
- 09:00 local is the picker's first start time.
- The traffic CPA alarm (CPA 100 m within 120 s, closing at 0.5 kn or more) is an estimate, as are the 5 m alongside margin that silences it for a vessel the run starts beside and the 0.5 m/s slow limit under which a vessel without an AIS heading holds one (core Traffic/README.md, Alarm thresholds); its CPA reads in the depth unit, where a captain may expect yards, cables or nautical miles.

## Questions for crew about the real gauges

Asked within the limits of `docs/reference-capture-kit.md` (permission first, nothing security-sensitive).

1. Where are the tachometers: one above each control head, together on the console, overhead, or on an engine monitoring screen (which make)? Analog, digital or both?
2. What does the tach scale read (0 to 2500, 0 to 3000, ×100?) and is there a red band? From what rpm?
3. How do you see the gear state: lights on the control head (which colors, do they blink while shifting?), a screen, or only by feel and sound? Is there any sign that a shift is still in progress?
4. Is shaft speed or shaft direction shown anywhere, or only engine rpm?
5. The rudder angle indicator: one pointer or one per rudder? Overhead or on the console, a dial or a bar? What range does the scale show?
6. Heading: gyro or magnetic, card or digital, true or magnetic? Where do you read heading most: compass, chartplotter or radar?
7. Speed: GPS speed over ground, a log (speed through water), or both? Which do you use on approach?
8. The depth sounder: feet, metres or fathoms; below the transducer, below the keel or below the surface? What shallow alarm do you set, and how does it alert and get silenced?
9. Is there a rate-of-turn indicator, and do you use it?
10. At night: red lighting, dimmed screens (which palette), anything you switch off?
11. Coming alongside a landing, what do you look at first and second, and how much of the time are your eyes outside?
12. Is fender load or contact shown anywhere, or felt? What separates a normal landing from a hard one?
13. Which clock do you use in the wheelhouse?
14. How do the K-class gauges and their layout differ from the T-class?
15. Tide height: above MLLW (chart datum, as in the tide tables) or NAVD88? MLLW sits 0.85 m below NAVD88 at the Battery but 1.28 m below at Kings Point, so showing it would need each gauge's MLLW offset in the pack. Feet, as for depth?
16. Is rising or falling enough, or would the time to the next high or low water (or slack) help more on approach?
17. Current: is set and drift in degrees and knots how you think of it, or "ebb, 2 knots" against the channel? Would an arrow on the compass card, relative to the bow, read faster?
18. Wind: true direction it comes from, or apparent wind relative to the bow, as a wind instrument shows it? Gusts?
19. Which date and time would you want to see for a run: local time only, or also the tide station's time?
20. In the scenario picker: which landings, days and times would you want first, and would you pick by tide (for example "strong ebb") rather than by date?

## Berths, traffic, visibility and start depth

The picker shows BERTH only when the landing has multiple choices. It follows catalog order, with the default first. TRAFFIC is enabled only for a day with `HasTraffic`; otherwise it says “Traffic isn't available for this day in this build.” With traffic on, “Leave out the ferry that ran this trip” defaults on (Automatic); off selects Off. MMSI entry is not offered.

VISIBILITY offers Clear (0), 2 nm (3704 m), ½ nm (926 m), ¼ nm (463 m), and 100 m. Below 1 nm is restricted visibility, using the existing fog and Rule 35 signal. A source implementing `IScenarioStartDepthSource` supplies a non-blocking warning below 0.3 m under the keel, with depth, maximum draft and under-keel clearance. A negative-clearance start is refused by the catalog; the picker shows its minimum depth and vessel draft inline.

All options use the existing Tab, Up/Down, Enter and Escape handling and day/night palette. Session memory is in-process only; missing options fall back to available defaults. Depth preview runs when choices change, never every frame during a run. Picker-driven integration evidence is produced by `PickerBerthTripTests` under `artifacts/pier11-and-picker/`.

## Notes, the harbor and the search (wave 3b)

The harbor catalog (`Harbor/Scenarios/README.md`) lists all 24 landings and every berth, including the ones that cannot start, and says why in `ScenarioLanding.Note` and `ScenarioBerth.Note` (decision 0005). The picker shows a note under its name in the list (a two-line row, clipped; rows without a note stay one line, so the slice picker is unchanged) and the selected landing's note, or the selected berth's at a landing with several, under the landing list (two lines at most, clipped). The summary names the day's `CurrentMethod` ("… · STATION BLEND CURRENTS") when the catalog gives one. A refused landing is still a choice: Start shows the catalog's sentence ("East 90th St: waiting for a crew answer on the landing side."), choosing another landing or berth clears it, and Start then runs there. The choice is remembered by stable ids (stop, berth, date, vessel) whatever the search shows, and reopening the picker clears the search.

The search box is a `TextField` in palette colors; its keys never reach the helm, because a host holds the helm while the picker is open (`PickerVisibilityChanged`, as the slice's bootstrap does); a rebind while the picker is open (`ConnectScenario` after a vessel or mapper change) raises no visibility change, so the host's holds stay until the picker closes. `FakeScenarioCatalog.Harbor()` is the harbor's catalog shape for the tests and a dev scene: the 24 landings with notes, Pier 11's three berths, the 28 days with traffic and station-blend currents, and the three crew faces refused (`RefusedLandings`, `RefusedBerths`).

The landing list is 140 px tall (five one-line rows or three noted rows; the search and the scroll cover the rest), the calendar's rows are 22 px and the footer margins a little slimmer, so the picker, with the note under the list, clears the panel at 1280x720 even with the depth line and a refusal shown together (`ui-picker-harbor-aground-day-720p.png`). `HarborPickerTests` (EditMode) and `HarborPickerPlayModeTests` (PlayMode) cover the search, the notes, refusal and retry, long names, the holds through a vessel change and a rebind, and write `ui-picker-harbor-{panel,hud}-{day,night}-{720p,1440p}.png`, `ui-picker-harbor-refusal-{day,night}.png` and `ui-picker-harbor-long-names-day-720p.png`.

## Crew steering and start refusal (2026-10-26)

The panel and HUD rudder range now equals the vessel `controls.hardOverAngle`, with 5° ticks and labels. Both shipped vessels use ±20° (crew-reported: project crew reviewer, 2026-10-26); missing parameters retain the unmarked generic scale. Labels rebuild only on vessel changes; moving readouts retain their existing caches. A start with negative sampled under-keel clearance is refused inline with minimum depth and vessel draft; clearance from zero to below 0.3 m remains a warning and can start.

## Settings, the HUD and the options menu (v0.5)

**Lifetime.** Settings and saved layouts belong to the session; a view only borrows them. Call `WheelhouseView.Dispose()` before discarding a directly hosted view (including harbor composition). It permanently and idempotently unsubscribes the display settings, unbinds the options menu from settings, bindings and HUD events, disconnects the HUD layer and disposes its controller, ends edit mode and releases the view's event listeners without raising view events. `WheelhouseUI` removes its settings mirror before disposing and clearing its view on disable or destroy; enabling it again builds a fresh view over the same stores. `ConnectBindings(null)` only disconnects the binding service and is not view teardown. Store lifetime and batch-mode isolation are unchanged.

**Saved settings.** `Settings/SettingsStore` is `settings-v1.json` and `Hud/HudLayoutStore` is `hud-layouts-v1.json`, both in the persistent data folder (contracts C5). Like `DeviceProfileStore`, both are versioned, written atomically through a temporary file and loaded all or nothing: a file that fails to load is ignored, the defaults are used and the file is left as it is. A field missing from an otherwise good settings file takes its default. Every settings setter clamps its value, saves and raises its section's event (`DisplayChanged`, `HudChanged`, `ConsoleChanged`, `AudioChanged`, `ControlsChanged`). `Settings/UserSettingsFiles` hands `WheelhouseUI` the player's files in the editor and in players, and fresh in-memory stores in batch mode, so test and benchmark runs never read or write the player's files. `WheelhouseUI.Configure` also keeps the stores in memory and turns off the interface keys. Use `ConfigureStores` and `ConfigureInput` to opt back in.

**The HUD.** `Hud/HudWidgetRegistry` lists every widget (id, size at scale 1, default anchor and offset in 1280×720 reference pixels, default scale and limits). Widgets are new instances of the panel's instruments: compass, heading, speed, depth (sharing the panel's alarm and acknowledgement), rudder, one engine column per side, the water and air, the clock and the traffic alarm. The `classic-panel` widget is the v0.4 `WheelhousePanel` itself, left where it was, and can only be shown or hidden. The `screen:radar`, `screen:plotter`, `screen:engine-port`, `screen:engine-starboard` and `screen:alarms` pop-outs show what an `IHudScreenSource` (`WheelhouseView.ScreenSource`) supplies, or NO SIGNAL. A widget can also be shown or hidden for the session without editing the layout (`HudController.SetSessionShown`, `ToggleSessionShown`; `IsShown` is what is on screen): nothing is marked modified or saved, and the toggle is dropped when a layout is chosen, when edit mode begins and on a save. The harbor uses it for the display keys' pop-outs. The presets are `console` (nothing over the view), `classic` (the v0.4 panel), `minimal` (heading, speed, depth, rudder) and `everything`. First launch uses `HudPresets.FirstLaunch` (`classic`), which is the one constant to flip if the 3D screens prove readable. A saved layout stores its preset and only its differences; a widget id this build does not know is dropped with a warning. `HudController` resolves the chosen name, and `HudLayer` places the widgets by anchor percentages and a margin, and refreshes only the shown ones. A steady state allocates nothing for every preset (`RefreshAllocationTests`).

**Edit mode** (`Interface/HudEdit`, F8, or the menu's "Arrange the HUD") does not pause the run. Drag a widget: the drag previews with `translate` on a dynamic-transform element, and the placement (left, top, margins) is written only on the drop. A drop snaps to the screen margins, the centre lines and other widgets' edges within 8 px, and anchors the widget to the ninth of the screen it ended in. The bar at the top selects a widget, shows or hides it, scales it within its limits, resets it or the whole layout, and saves under a name, which also chooses that layout. `WheelhouseView.TextEntryChanged` says when the name field has the focus, so a host can hold the helm keys while the player types.

**The options menu** (`Interface/Options`, F10; Escape or the gamepad's east button closes it) has four pages. Controls lists every `IBindingService.Rows` entry for keyboard, gamepad or joystick, grouped by map under `BindingLabels.GroupName`'s heading, each row showing its own slot's key (`DisplayString(actionId, slot, scheme)`), with rebind, reset one (a refusal offers "reset that one too", "reset all" or "leave them") and reset all, plus the keybind popup mode. HUD chooses a layout, arranges the HUD and deletes a saved layout after asking. Display and units covers the palette (auto, day, night), units, the alarm threshold, the plotter vector length and predictor, and the console screens. Audio covers master volume, mute and alarm volume. The menu runs on the UI's navigation events, so the keyboard or the gamepad alone reach every control. Up and Down move, Left and Right change a value (on the page tab, the page), and Submit acts. It pauses nothing: the host follows `WheelhouseView.OptionsVisibilityChanged`. The audio, console, plotter, keybind and look settings are read from `WheelhouseView.Settings` by the composition code.

Tests: `Tests/SettingsHud/EditMode` (stores, registry, edit mode, the menu against a fake `IBindingService`) and `Tests/SettingsHud/PlayMode` (the keys through the real binding service, keyboard-only and gamepad-only walks of every page, a real rebind, a pointer drag, pop-outs, a restart from the same files, contrast and captures). Captures go to `artifacts/settings-options-hud/captures/` (`hud-{preset}-…`, `hud-edit-…`, `options-{page}-…`, day and night, 720p and 1440p).
