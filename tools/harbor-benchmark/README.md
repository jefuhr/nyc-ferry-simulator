# Harbor acceptance harness

These are simulation tests, not navigation advice. The harness is opt-in: ordinary player starts do not run it. Source ownership is limited to `Harbor/Player/Journeys`, the new `Tests/HarborE2E` assemblies, this folder and `artifacts/harbor-e2e`.

`matrix.json` defines the same 1920×1080 workload for Mac and Windows: three outbound journeys and an Astoria return, paired traffic and display runs, three repetitions of terrain/no-tile controls and night/fog/busy cases, all catalog choices at local tide extrema, cold named starts, warm switches, a 5x camera sweep and separate capture journeys. Each process is cold; the OS file cache is uncontrolled. Quality and LOD are the shipping defaults, with the same explicit vSync and frame pacing on both systems. Traffic uses the shipped minute-sampled AIS and its static/interpolation/gap rules; historical replay is uncertain, and prerecorded controls do not promise collision-free encounters.

## Presentation comparisons

Presentation comparisons may pass `--console-screens on|off` and `--hud-preset classic|console|minimal|everything` to `run_mac.py`. The Windows collectors accept `-ConsoleScreens on|off` and `-HudPreset <preset>`, including through `run-windows-matrix.ps1`. These become `-ferrysim-console-screens 1|0` and `-ferrysim-hud-preset <preset>` in the player argument array. Each new `process.json` records the selected presentation, including a later literal player-argument override; old result files are never rewritten. Omitted switches retain the benchmark's flat displays and classic HUD. Presentation overrides use temporary settings and HUD stores at launch, keeping the player's saved files intact. Ordinary interactive launches keep console screens enabled and the classic first-launch HUD. For a console comparison use the same matrix scenario and route with the two presentation switches changed explicitly.

## Failure modes

The automated guards reject partial radar sweeps, zero or implausible Windows memory counters, missing evidence, unjoined event frames, buffer overflow, unexpected contact, grounding, missing/out-of-order bridge crossings, depth misses, time holds, saturated geometry queries, dropped simulation time, hard first contact, excessive force, fender bottoming, an unstable final hold, and same-runtime recording/event divergence. Controls are evaluated on the 100 Hz clock and use no wall clock or unseeded random source. Frame/event/memory samples use preallocated buffers; the Unity allocation tests calibrate `GC.Alloc` with exactly one deliberate string allocation.

## Routes and preparation

From the repository root, with the existing locked Python environment:

```sh
PYTHONPATH=data-pipeline uv run --project data-pipeline python tools/harbor-benchmark/prepare.py
```

This loads the adopted depth set and verifies it against the separate operational-AIS candidate A (override the sibling root with `--depth-candidate`), then writes candidate routes, corridor samples and edge/corner seam checks. Pass `--reviewed tools/harbor-benchmark/routes.json` to produce `routes.refreshed.json` with source pins refreshed only after exact geometry/corridor parity. Astoria retains the reviewed approach point preserved during the v0.5 survey adoption rather than moving it to a freshly derived 160 m offset. `harbor_transit.plan` only proposes deep-water legs. Bridge waypoints retain literal ENC span identities, geometry and clearance provenance; other bends are labelled authoring estimates. The East River journeys use the west Roosevelt Island channel and the western Queensboro span. ENC MHW clearances are retained with their unavailable NAVD88 conversion; ordered horizontal crossings do not validate overhead collision geometry. St. George ends at an off-face hold, with arrival acceptance blocked by the crew question. The return also ends at an approach hold, rather than claiming a second berth landing.

The Rockaway candidate is a fourth outbound **simulation test journey**, not a published service pattern. The requested Sunset Park/BAT (118) departure is crew/audit-refused (0 of 700 accepted poses per hull, unchanged from v0.5). The approved Bay Ridge (23) substitute and the Rockaway North berth (88) are offered (700 of 700 per hull). The candidate keeps the ENC Narrows and Marine Parkway (Gil Hodges Memorial Lift Bridge) span identities and uses the same −4 m NAVD88 planning threshold as the earlier routes. Its 35 m off-face arrival estimate replaces the longer trial approaches, whose independently sampled corridors encountered shallow bed. The drive’s first attempt exposed a fixture defect: the first leg crossed Bay Ridge pier geometry and the last leg passed close to the Rockaway barge. Explicit water-side bends rectify those shortcuts, and the entire centreline must now be at least 15 m from every contact segment; the depth raster alone does not represent floating and fixed structures. The 30 m-wide, 2.5 m-spaced corridor is evaluated against the shipped water-level blend at each daily knot for all 28 scenario days. Of the qualifying days (all 28 in the corrected fixture, with at least 0.30 m simulated under-keel margin), the estimated lowest arrival-current window was selected under the 8 m/s mean-progress authoring assumption. The drive is independent evidence for the turn, actual under-keel depth and landing contact; a corridor pass is not a drive pass. The matrix adds one traffic-on and one traffic-off Rockaway workload.

The explicit EditMode test `FerrySim.HarborE2E.Tests.RealJourneyTests.AuthorAndDriveTheThreeJourneys` re-drives the checked `tools/harbor-benchmark/routes.json` definitions (four outbound journeys, the Astoria return and busy-minute case; the legacy explicit method name is preserved) against the actual core, real contacts and day packs. It recomputes the existing E2E's estimated 2 kn reference-force limit and emits `routes.accepted.json`, reviewable input traces, state digests, hold logs and verdicts under `artifacts/landing-hold-fixes/real-journeys`. Candidate preparation is separate; this regression test does not silently promote new candidate routes. The checked `routes.json` retains the reviewed source/depth provenance and force limits. Astoria and Soundview start times are test conditions chosen to arrive near low-current windows of the shipped station blend; the separate busy-minute cases retain the busier conditions. This is not a claim about actual channel current accuracy.

The ordinary Unity gate runs the fast synthetic/measurement tests. Real data and scene tests are explicit and must be selected by exact name; missing data does not count as acceptance. PlayMode scene loads are additive and unloaded in teardown.

## Mac

Use the shipping `.app` installed/extracted outside the repository. `run_mac.py` launches every process from an empty temporary working folder with a cleared environment and takes the heavy lock before the Unity lock for each bounded scenario. It records external 100 ms RSS samples and the kernel's complete-lifetime `wait4` peak, including launch/preparation, with no engine-baseline subtraction.

```sh
python3 tools/harbor-benchmark/run_mac.py \
  --player '/absolute/Applications/NYC Ferry Simulator.app/Contents/MacOS/NYC Ferry Simulator' \
  --routes "$PWD/tools/harbor-benchmark/routes.json" \
  --out "$PWD/artifacts/harbor-e2e/mac-shipping"
```

Select one matrix entry with `--scenario astoria-traffic0-displays1`. `--quick` runs only 60 simulated seconds, labels the journey incomplete and is instrumentation verification. It cannot accept a long route. Existing result folders are refused. The evidence includes every raw frame, including minute stalls and captures. Controls explain tails; they never erase an event-frame violation.

Keep the default flat overlay run as a control. Repeat the same scenario with `--console-screens on --hud-preset console` in a different output directory to verify the mounted pictures. The route's `scenario.json` distinguishes the presentation mode and records `mounted_console` evidence from the four actual surface bindings, swept radar spokes, chart content and both displayed RPM changes. Traffic targets are required when the scenario enables traffic. Missing evidence is a functional failure, not a zero-cost display. Mounted `chart_tick_ms` is nonzero only on the completed frame that refreshed the scheduled plotter; no stale timing is repeated on intervening slots.

Repeat `--player-arg` to append literal player arguments, for example `--player-arg=-ferrysim-audio-volume --player-arg=0`. Use the equals form for a token beginning with a hyphen. Tokens retain their order through the lock-owning child process and are recorded in `command.json` and `process.json`'s `extra_player_args`.

## Windows, from an empty working folder

Extract the supplied `windows-handoff.zip` under `C:/ferrysim`; it contains the shipping player under `windows`, the separately identified timing player under `diagnostic`, and the scripts under `benchmark`. Use Windows PowerShell; no Python or third-party package is required to collect evidence. All input paths resolve beside the script. The matrix may take several hours.

```powershell
& 'C:/ferrysim/benchmark/run-windows-matrix.ps1' `
  -Root 'C:/ferrysim' -Output 'C:/ferrysim-results'
```

The wrapper collects the shipping matrix and three paired short diagnostic display checks into one archive. Call `run-windows.ps1` directly with `-Player`, `-Output`, and `-Quick -Scenario astoria-traffic0-displays1` for a short instrumentation check. A separate diagnostic timing build uses the same script with `-Timing`; do not label it a shipping budget verdict. The script captures external native `GetProcessMemoryInfo` counters and checks that the player's own native PSAPI source reads a nonzero, plausible working set and peak. Until that runtime check succeeds on the PC, Windows memory remains unverified. The script produces exactly one return archive, `C:/ferrysim-results.zip`, with commands, host identity and every result folder. It refuses stale output/archive paths.

Analyze the returned archive on the Mac without any Windows connection:

```sh
python3 tools/harbor-benchmark/analyze.py /absolute/ferrysim-results.zip
```

The archive is extracted into a new sibling folder; unsafe paths and existing extraction targets are refused. The analysis consumes identical artifacts on either platform. Missing required files or zero counters are unverified, never passing.

## Build identity and timing limits

Shipping budget verdicts use `scripts/release.sh` players. The separately approved editor entry point `FerrySim.Harbor.Player.Journeys.EditorTools.HarborBenchmarkBuild.BuildFromCommandLine` enables `PlayerSettings.enableFrameTimingStats` only inside a `try/finally` scope and restores it even on a failed build. Its tests exercise success and a deliberate exception. Compare the settings file's SHA-256 before/after every diagnostic build.

Only the diagnostic build should receive `-ferrysim-timing 1` / `--timing` / `-Timing`. Its CPU/main/render/GPU figures come from `FrameTimingManager`; the raw native frame-start timestamp is retained. Native timing may arrive after the CPU frame, so the harness does not invent a Unity-frame correlation. The native `CPU Main/Render Thread Frame Time` counters are also kept separate from the continuous `Main Thread` profiler scope in attribution output. The wall interval for Unity frame F is measured from its Update to Update F+1, and tile lifecycle, progress and origin events carry Unity frame F. The full event frame and ±2-frame window are retained.

For stall attribution, the same diagnostic build entry point accepts `-ferrysimProfile`, which adds `BuildOptions.Development` without deep profiling or changing the shipping build entry point. Build under heavy → Unity locks, retain the exact command/build log, and compare every `ProjectSettings` file byte-for-byte before and after. Run this player with `run_mac.py --profile` (which also enables `--timing`). This is diagnostic evidence, never a shipping budget verdict.

`profile.json` records marker availability, binding frame, units, thread scope, sampling method and buffer completeness. Recorders collect continuous per-frame sums; resetting inside an open `PlayerLoop`/Update scope would discard its sample. `profile-frames.csv` retains every frame above 20 ms outside replay/finalization plus two neighboring frames on each side; `profile-markers.csv` carries the per-marker values and call counts for those frames. Storage is preallocated and bounded at 20,000 retained frames; overflow explicitly invalidates complete attribution. Data is written only after the journey. A one-time `profile_setup` event identifies marker discovery after the displays connect. On macOS, the profile also reads main-thread CPU time with `clock_gettime(CLOCK_THREAD_CPUTIME_ID)`; its interval distinguishes CPU execution from waiting/descheduling without identifying the reason for a wait. The first CPU interval is unavailable because its opening sampling boundary was not observed. Missing markers remain unavailable and overlapping marker durations must never be added. `profile-available-markers.json` preserves the actual runtime inventory for follow-up instrumentation. Drop callbacks join to the preceding completed frame, whose elapsed time the runner consumes in its next Update.

```sh
python3 tools/harbor-benchmark/profile_analysis.py /absolute/scenario-folder \
  --output artifacts/frame-stalls/attribution.json
```

The v0.3.1 `frame_tail` verdict gates every frame from first full view, including frames with no streaming event. It reports both event and non-event tails separately, preserves the Start/readiness boundaries, and never subtracts control stalls. The narrower `streaming` verdict remains available alongside it for comparison with v0.3.0.

Analyze one measurement session at a time to report the machine-stall split. The session root must contain its own no-tile controls and route captures; do not combine captures from different sessions to train the classifier. `frame_tail_classification` partitions the existing violating frame IDs into `machine_stall_frames` and `other_frames`, while `frame_tail` is unchanged. The `no-tile-control-second-recurrence/2` rule uses only macOS, traffic-off, `render_mode=none` controls with matching OS/CPU/GPU identity. A second qualifies only when an over-20 ms frame from first full view occurs at that exact UTC second in at least two distinct UTC minutes, accounting for at least 10% of the control's distinct slow UTC seconds. This concentration guard rejects diffuse noise that happens to repeat everywhere. The second is `floor(utc_zero_unix_s + wall_s) % 60`, using the recorded interval start. Multiple frames in one burst count as one minute, no neighboring-second padding is used, and no unobserved half-minute harmonic is inferred. Evidence frame IDs and minute counts are retained in `_machine_stall_model`.

The machine-stall bucket is **control-correlated, not causal proof** that an individual frame was stalled outside the process. No-tile controls still execute the simulation and displays. Missing controls, unsupported platforms/host identity, insufficient recurrence or missing timestamps leave frames in `other`; Windows keeps its full gate. Longer controls improve coverage but cannot prove a cause from timestamps alone. The classifier is reporting only and never turns a failed gate into a pass.

To reanalyze an immutable baseline without rewriting its verdicts or switch-memory tables, use an output outside its directory:

```sh
python3 tools/harbor-benchmark/analyze.py /absolute/session \
  --read-only --output "$PWD/artifacts/frame-tail/baseline-analysis.json"
```

`--read-only` requires an extracted directory and refuses an output inside that source tree.

Recorder submission and storage have separate markers: `FerrySim.RunRecorder.BeforeStep`, `Flush` and `WriteRow` cover the physics-thread submission; `BackgroundWrite` and `BackgroundFlush` collect storage-thread scopes across all threads. A background operation can span several rendered frames, so its reported completion sample is not time spent on the main thread and must not be added to that frame's duration. The Mac observer also retains cumulative process pageins, disk-read/write bytes and raw native CPU/runnable counters from the existing `proc_pid_rusage` sample. Differences between 100 ms samples include neighboring frames and other player threads; they provide context without uniquely identifying a stall's cause.

Cesium 1.26.0 has public tile-created and failure callbacks plus load progress, but no public queue counter. The harness also observes tile GameObject disable/destruction and georeference changes. A passing measured maximum alone cannot prove complete queue/unload instrumentation, so `streaming_instrumentation_complete` remains false and a measured passing streaming budget stays unverified. Observed over-20 ms event frames still fail. Renderer residency never supplies simulation depth, contacts or semantic queries.

## Artifacts and strict verdicts

Each scenario produces `frames.csv`, `events.csv`, `memory.csv`, `scenario.json`, `identity.json`, the packaged `build-info.json`, an exact argument array, `Player.log`, `process.json`, external memory samples and `verdict.json` on the Mac. Windows produces the same collection inputs plus `windows-memory-proof.json`; the portable analysis creates verdicts after the archive returns. Journey recordings include actual 100 Hz controls, states, environment/geometry/traffic identities and events, then `ReplayPlayer.Verify` requires matching states/digests/events on that same runtime. Capture runs write named-stop PNGs and mark screenshot frames explicitly. Starts write per-choice `starts.json`, including real catalog refusals.

Memory gates the complete run including preparation and first view against 4,000,000,000 bytes, with steady state shown separately. First view starts before catalog preview, hashing and atomic preparation; readiness also verifies own-hull geodetic/water placement and the resident barge layer. System Used Memory starts before the first scene, while the external OS peak covers process launch as well. No process baseline is subtracted.

The 20 ms `frame_tail` gate checks every recorded frame from the first full view onwards, including the berth, turns and returns, until a new accepted Start begins its own first-view gate; the `streaming` gate reports its event-frame subset. Preparation/readiness maxima are reported prominently and never described as a pass. Replay/capture phases remain in the raw files and are reported separately. A missing event/timing source prevents a pass. The three-second readiness budget is independent of the product's 60-second failure timeout. `functional_verdict` means that the selected workload ran without its recorded functional failures; it does not mean all performance gates passed or that a deliberately short route reached its destination.


## Switch memory diagnosis

`switch-memory-12` and `switch-memory-24` run the Pier 11, crew-refused St. George, Astoria and Soundview sequence three or six times in one process. Each accepted first view has a boundary snapshot and a second snapshot after 10 seconds. `switch-memory-24-collect` additionally calls `Resources.UnloadUnusedAssets()` and full `GC.Collect()` between choices. This opt-in diagnostic does not change the shipping product flow or turn a failed budget into a pass.

`starts.json` preserves System Used Memory, Mono heap/used, total allocated/reserved, process working/peak/pagefile and available graphics/texture counters. Unsupported counters carry explicit validity flags. Analysis writes `switch-memory.csv` and joins independent kernel RSS/physical-footprint samples by UTC, retaining the sampling offset and leaving stale/missing samples empty. macOS uses `proc_pid_rusage(RUSAGE_INFO_V4)` for independent current and lifetime-peak physical footprint, alongside complete-child `wait4` peak RSS. A collection plateau does not by itself prove absence of a leak or identify native references.

The busy case uses the global peak shipped AIS presence minute: 2025-07-19 at 16:55 local, 243 vessels before own-vessel suppression. Reproduce its provenance with `python3 tools/harbor-benchmark/traffic_peak.py data/processed/harbor/traffic artifacts/harbor-e2e/prepared/busiest-minute.json`.


Timing fields overlap: main, render and GPU durations are not additive. Shipping wall intervals are the event-frame gate; diagnostic native GPU timing has its own timestamp. `chart_tick_ms` retains the display’s last refresh duration, so it is not summed as a per-frame cost; the matched on/off distributions measure the combined display share. Mac `pagefile_usage_bytes=0` means that Windows-only counter is not collected, not that the process has zero committed memory.


Analysis counts distinct Unity frame IDs for the 20 ms violation count. `event_count` retains the event-record count; `event_frame_count` is the unique running-frame count, and `over_20_event_records` preserves multiplicity. Multiple tile/progress/origin events on one slow frame count as one violating frame, with every per-event ±2 window retained. Use the repository analyzer when consuming the returned Windows archive; the collection bundle’s raw frame/event schema is unchanged.

The camera stress path must disable the free-fly, chase and wheelhouse controllers as well as the keyboard-switching rig. `camera.csv` records expected and actual ECEF camera positions after every rendered sweep frame, using double precision throughout. Analysis requires the complete requested distance, ordered frame/time samples and at most 0.1 m position error; a camera held at the boat cannot pass because a coroutine merely requested a route. This proof is separate from the 1x streaming budget and does not turn stress into a shipping performance pass.

## Landing hold evidence and arrival starts

The hold check requires a `SegmentContact` on one of the route's `FaceIds` with a strictly positive normal force. Bed friction and contacts with another structure do not qualify. The controller uses the same predicate before latching its holding controls. A grounded step cannot qualify, even if a fender is also touched. Acceptance thresholds, fender surfaces, vessel files and the existing route/scenario definitions are unchanged.

`hold.csv` retains one row for each physics step in the final rolling 1000-step window, in chronological order (or every available step for a shorter run). Engine and shaft speeds are rad/s, heading error is radians and side force is N. The side-force column is the signed body-y sum of hull, propeller, rudder, wind, contact and grounding forces from `LastForces`, rather than the scalar contact-force magnitude. It is a force diagnostic, not a claim that the boat is in force equilibrium. CSV writing and summary formatting happen after stepping; `AfterStep` only fills preallocated storage. Blocked scenarios have a header-only CSV, zero observed hold steps and unavailable numerical summaries.

An arrival can opt into a supplied pose and an explicit convex approach corridor:

```json
"start": {
  "mode": "approach-only",
  "position_ne_m": [0, 0],
  "heading_rad": 0,
  "corridor_ne_m": [[-20, -20], [80, -20], [80, 20], [-20, 20], [-20, -20]]
}
```

These numbers illustrate the format in a synthetic frame; they are not a harbor route. The journey parser verifies a finite, closed, convex corridor containing the start and every approach waypoint. The driver verifies that the actual initial pose matches, starts on waypoint zero and rejects a position outside the declared corridor while following the approach legs. The final face approach follows the existing face controller after the last waypoint. Scenario preflight also checks sampled planned contact-hull poses against the corridor and all contact segments, and samples water depth over the corridor using the existing quarter-metre/depth-grid-node method. Unknown depth or a shallow corridor blocks the run. This is sampled geometric and start-time depth coverage, not a navigation clearance or a prediction of the vessel's motion or later tide.

For caption scenarios the optional `start` object overrides the standard initial pose; the existing 60 m face waypoint remains the approach endpoint. The supplied corridor must include the complete hull through that waypoint. No existing scenario opts in automatically, and no caption supplies a recovered approach track. Existing starts retain their 55 m departure phase, so their traces remain comparable; the intended-face latch correction can deliberately change a scenario that previously latched on a different structure. Real-journey digests must remain unchanged.
