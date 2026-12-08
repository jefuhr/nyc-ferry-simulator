# 0006: Sea surface, wakes and the larger harbor

**Status:** accepted (2026-12-06)

## Context

Issue #11 asks for the Rockaway landing, waves, and wakes from the own ship and traffic. Until now the harbor stopped at about 40.628° N and left out GTFS stop 88, the water was a flat tide surface with scrolling ripple normals, and the dynamics README listed waves and wakes as out of scope.

The owner decided on 2026-12-06:

- Waves and wakes are drawn and move the hull in heave, roll and pitch. They do not change steering, speed or track.
- Sea state comes from the day's existing wind and the fetch at each place, plus a small swell where the water is open to the ocean. The swell is an estimate, and is labelled as one.
- The vessels stay `t-class` and `k-class`. There is no deep-draft Rockaway variant.
- The harbor grows to the whole Lower Bay and Jamaica Bay as far east as JFK.
- Release size limits may rise if the larger harbor needs it; the measured numbers come first.

This record fixes the interfaces the parallel tasks build against. It amends the water section of 0005 and the extent in 0004.

## Decision

### The sea contract

- **`ISeaSurface` (new, `core/FerrySim.Core/Contracts/ISeaSurface.cs`)** gives `IsCalm`, `Elevation(north, east, time)` and `SampleHull(...)`, which returns a `WaveExcitation`: mean elevation and the two mean slopes over the hull's waterplane.
- **`IEnvironment` is unchanged.** An environment that also implements `ISeaSurface` has a sea. The dynamics resolve this once, at construction.
- **Every member is a pure function** of position, time and immutable data. It allocates nothing, uses doubles only and has fixed iteration counts, as the rest of the step path does.
- **Signs follow `docs/conventions.md`:** elevation is positive up; a positive forward slope lifts the bow and adds to the pitch target; a positive starboard slope lifts the starboard side and subtracts from the roll target.

### What the sea may touch

- **Only the heave, roll and pitch layer (`MotionResponse`).** Surge, sway, yaw rate, forces, contact and grounding never read the sea.
- **Planar identity is a tested rule.** With the same controls, a run with a sea and a run without one have bit-identical `North`, `East`, `Heading`, `Surge`, `Sway` and `YawRate` at every step.
- **The calm path is byte for byte today's path.** When the environment has no `ISeaSurface`, or `IsCalm` is true, the existing six-argument `MotionResponse.Step` runs unchanged. No zero excitation is added, because adding `+0.0` can change the sign of a zero and with it the state digest.
- **Calm is the default everywhere else.** `UniformEnvironment`, the slice and the CLI manoeuvres have no sea, so their pinned hashes and recording baselines do not change.
- **Traffic still exerts no force on the own vessel.** A traffic wake reaches it only as heave, roll and pitch.
- **The own ship's wake is drawn, and does not excite the own ship.** The running-attitude curve already carries its sinkage and trim.

### The sea model

- **Wind sea.** A sum of cosine components per 600 s epoch of pack time, with parameters from the day's mean wind and phases from an integer hash. Two epochs are blended so a wind shift never jumps the surface. Height is fetch-limited at each node of the 250 m lattice and capped by depth. The wavelengths sit around the fetch-limited peak, with none shorter than 3 m (model `wind-swell/2`).
- **Swell.** A separate long-period term scaled by ocean exposure. It has no measured source; its constants are estimates.
- **Wakes.** A Kelvin wedge behind each moving traffic vessel, built from the traffic replay's own positions at fixed time knots. Any culling must give the same bits as the unculled sum.
- **The wake model holds only what the wake texture can draw** (model `wind-swell-wake/3`). Its shortest wave is tied to the 1.5625 m texel: no weight below 3 texels, full weight from 5. The phase is continuous along the track when a vessel changes speed. A hull slower than about 5 knots therefore makes no wake.
- **All constants are labelled estimates** until crew feedback or measurements replace them.

### The sea pack (`ferrysim-harbor-sea/1`)

- **A new pack at `data/processed/harbor/sea/`** carries fetch by sector, ocean exposure and the depth cap on the 250 m lattice, with a manifest, a `DIGEST` and a link to the runtime pack's digest, as the chart pack does.
- **`ferrysim-harbor-runtime/1` and `ferrysim-env/1` are unchanged.**
- **A core reader verifies every byte before parsing.** The pack is a release payload root.

### Recordings

- **The recording header gains `sea_model` and `sea_sha256`.** A recording without them replays calm, as a recording without `vessel_sha256` replays with the default vessel.
- **`StateDigest` is unchanged.** With a sea, `Down`, `Roll`, `Pitch` and their rates differ from a calm run, so harbor recordings made with a sea are new fixtures, not rebaselined ones.

### Water (amends 0005)

- **`IWaterSurface.EllipsoidalHeight` stays the still water:** datum plus tide. It never includes waves. The own vessel's wave motion reaches its transform only through the pose's `Down`, roll and pitch.
- **The 1 cm vessel and barge alignment and the 2 cm surface rules apply to the still water.**
- **The drawn wind sea and swell stay within 2 cm of `ISeaSurface.Elevation` around the own ship** (owner's decision, 2026-12-07). A 0.5 m patch follows the drawn hull, live and in replay. Every wave is drawn at full height within 20 m of midships, which holds both hulls' waterlines plus 5 m at any heading. The patch blends into the surrounding water by 25 m.
- **Everywhere else the drawn waves are visual only.** A 1 m to 8 m mesh cannot carry 3 m to 5 m waves, and a mesh that could costs 6 ms to 14 ms a frame. The measured difference from the core is recorded, not asserted: at 12 m/s over 15 km it is up to 20 cm at 50 m, 47 cm at 150 m and 72 cm at 400 m. No test may claim a parity the player does not have.
- **Drawn wakes stay within 5 cm of the core** wherever the sea is drawn at full amplitude, at texel centres and between them.
- **Waves are drawn in a near field around the camera** and fade to zero amplitude at its edge. Beyond it the water is the tide surface with shaded ripples only, roughened by the wind in shading.
- **Drawn water moves with simulation time,** not engine time, so it stops when the simulation is paused.
- **Traffic hulls and landing barges may bob visually.** That never changes a contact, a clearance or a start pose.
- **Per-frame updates still allocate nothing,** and the visual water still never supplies depth.

### The larger harbor (amends 0004)

- **The tile grid is no longer square.** Rows run from −5 to 3 and columns from −2 to 4, 63 candidate tiles, with the origin, the 4 km size and the 250 m margin unchanged.
- **Stop 88, Rockaway, is a simulator stop.** Its crew slip fixes move into the stop list.
- **The build is from the pinned raw inputs.** The October 22 transit feed pin already holds stop 88, so the feed is not re-pinned. New inputs for the new area (chart cells, tide gauges, current stations) are added to the manifests.
- **Water levels use two domains.** North of a transition at the Narrows the level is the v0.5 three-gauge blend, bit for bit, so no existing landing changed. South of it only Sandy Hook and North Channel contribute. The day manifest carries the rule as the optional `water_level_blend` object; a pack without it behaves as before. Tide timing at Rockaway has no local gauge behind it: against published offsets for Canarsie and Mill Basin the median error is 12 to 18 minutes and the worst 42.
- **The operational depth floor is rebuilt by the same method on the larger harbor.** All 29 earlier depth grids are byte-identical to v0.5. It lowers 45 cells in the Rockaway tile.
- **A navigation aid outside the datum bounds is left out only within the 250 m tile margin.** Farther out, or with a non-finite position, it is a data fault. The radar and the navigation world share the rule.
- **Size limits rise with the measured harbor** (owner's decision, 2026-12-07): each download 650,000,000 bytes (measured 583,906,246 for Mac and 526,643,926 for Windows), the skyline 120,000,000 bytes (measured 118,852,045) and the chart pack 45,000,000 bytes (measured 43,125,564).
- **The memory budget rises to 4,000,000,000 bytes** (owner's decision, 2026-12-07: the target is a gaming-level PC). Measured on the larger harbor, the installed Mac player peaks at 2,119,732,632 bytes on the St. George journey and 2,291,601,248 on the Rockaway journey; v0.4.9 peaked at 1,615,613,552 on St. George. The peak is reached while loading. Loading the chart, radar and depth data with less garbage is left for a later change.
- **The other budgets of 0004 stand:** no streaming frame over 20 ms, first full view within 3 s (measured 1.15 s at Astoria and 1.39 s on the Rockaway start). The frame tail already fails on `main` (issue #3).
- **Frame time, as measured on 2026-12-07** (installed Mac players, Apple M1, 1920x1080, St. George journey with traffic, a quiet machine): this work averages 4.47 ms a frame against 5.34 ms for v0.4.9, with a 99th percentile of 6.72 ms against 6.97 ms, and no frame over 20 ms on a streaming event in either. It has 18 frames over 20 ms against 6. Profiling the same code found no water work on those frames and 2 real slow frames in 17.5 minutes on a quiet machine. The owner accepted this on 2026-12-08; the rule that this work adds no frame over 20 ms is not proven, and the rest is tracked in issue #3.
- **Three spikes are known and not fixed here,** none in the water code: a once-per-run frame of 44 ms to 62 ms about five minutes into the journey, where shaders and pipelines are created on first use (the shader is not identified); the chartplotter uploading its whole static mesh in one repaint about once a minute; and a UI Toolkit render-data spike of about 21 ms.
- **The still-water patches follow the tide on a schedule.** A patch re-uploads when its drawn water could lag the exact surface by 0.25 mm, at most three patches a frame, and at once before 0.5 mm. A time jump and the first frame after a start draw exactly. Updating every patch every frame cost 4.7 ms a frame on the larger harbor.

### Ownership

Coordinator only, as in 0005: `core/FerrySim.Core/Contracts/**`, `unity/Assets/FerrySim/Sim/I*.cs`, `WaterSurface.cs`, every existing asmdef and csproj, `scripts/**`, `docs/decisions/**`, project and build settings, and packaging.

| Task | Owns |
|---|---|
| sea-core | new `core/FerrySim.Core/Sea/**` (wind sea, swell, the composite, the pack reader), `Dynamics/MotionResponse.cs`, `Dynamics/VesselDynamicsSimulation.cs`, their core tests |
| rockaway-extent-data | `data-pipeline/ferrydata/tiles.py`, `validate.py`, landings and survey modules, `environment/**`, `data/manifests/**`, pipeline tests, `tools/spikes/world-streaming/**` |
| sea-exposure-pack | new `data-pipeline/ferrydata/sea/**` and its tests |
| sea-water-render | new `unity/Assets/FerrySim/World/Sea/**` (except the wake renderer), `World/Shaders/Water.shader`, `World/HarborWater/**`, their tests |
| traffic-wakes | `core/FerrySim.Core/Sea/TrafficWakeField.cs` and its tests, `unity/Assets/FerrySim/Traffic/**`, `World/Sea/WakeRenderer.cs` |
| sea-runtime-wiring | `unity/Assets/FerrySim/Sim/EnvironmentPacks.cs`, `RunEnvironment.cs`, `RunRecorder.cs`, `ReplayPlayer.cs`, `Harbor/Integration/**`, their tests |
| rockaway-unity-landing | `unity/Assets/FerrySim/Harbor/Data/**`, `Harbor/Scenarios/**`, `UI/Scenario/**`, the tests that pin landing, barge, berth, grid and tile counts, `tools/harbor-benchmark/routes.json` |

## Consequences

- Parallel tasks build against fakes of `ISeaSurface`, and the coordinator integrates.
- The dynamics README's "no waves, vessel wakes" line changes to say what the sea does and does not touch.
- Harbor replay fixtures recorded with a sea are added; slice and calm fixtures are untouched.
- The tile, landing, barge, berth and grid counts pinned in tests change with the grid.
- Still open, for later records:
  - measured wave data for the Lower Bay and the ocean side of Rockaway;
  - a deep-draft Rockaway vessel;
  - waves and wakes acting on the planar model;
