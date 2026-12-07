# Releasing

The release candidates are a universal macOS app in a DMG and a Windows x64 player in a ZIP. `scripts/release.sh` builds both, validates the exact offline harbor inventory, and smoke-tests a copy installed from the DMG. It never tags, publishes, changes the version, fetches data, or reaches a Windows machine.

## Before a candidate

- Use Unity `6000.3.27f1` with the existing Mac and Windows Mono build-support modules. No package or module installation is part of the release script.
- Provide the processed harbor outputs from the intended source revision. On a fresh worktree, copy the existing verified outputs with `cp -c -R`; do not write into another checkout. Missing cached inputs must be resolved before release; no downloads are authorized implicitly.
- Run the whole repository gate, `lockf -k "$HOME/FerrySim-cache/heavy.lock" scripts/check.sh`.
- Preserve `bundleVersion` unless a version change is explicitly requested. `--allow-dirty` produces a `<version>-dirty` candidate and records the actual source commit and dirty state.
- Enable only `Assets/FerrySim/Harbor/Scenes/Harbor.unity`. The slice scene, generated assets and its tests remain regression fixtures in the repository.

```sh
scripts/release.sh --allow-dirty
```

The script acquires `heavy.lock` before `unity.lock` for every Unity invocation, including preflight and the installed-player smoke, and releases both between steps. Other heavy packaging steps take `heavy.lock` alone. **Do not wrap `release.sh` in `heavy.lock`: BSD `lockf` is not reentrant and a second acquisition deadlocks.** Internally locking harbor, harbor-environment and traffic builders are not called by this script and must never be enclosed in an outer heavy lock.

## Larger harbor rebuilt from raw (issue #11, December 7, 2026)

The harbor half of the v0.5 exception below is retired. The original raw inputs were restored from the archive and the harbor was rebuilt from them on the larger grid (53 active tiles, 25 landings). The October 22 transit feed pin is unchanged and already holds stop 88. The three raw-to-contact tests listed below pass on the rebuilt data.

The slice (`lower-east-river/`) is not rebuilt in this revision. It is still built and tested as the snapshot below.

Payload roots under `data/processed/harbor/`, as built. The manifest digest is computed as described in the next section.

| Root | Files | Logical bytes | Pack digest | Directory manifest SHA-256 |
|---|---:|---:|---|---|
| `3dtiles/` | 1,804 | 314,714,964 | | `7347ebf44f6e73921364af16dbb143aee333d8764684b20ececa534cfa13be81` |
| `3dtiles-buildings/` | 629 | 118,852,045 | `db147bcb3a9d543de14900dbd9975c7b1587825e7f1f27e33615c85a52c4352d` | `123747d90657a72dd2375b960758c4ed0fcf21c1ff868140f6e601f0d8ce5d08` |
| `env/` | 195 | 160,878,587 | | `5987c0939d9a33f5d73c71434cfd5bf79634cb11a57094eee0bf395c07460f70` |
| `runtime/` | 10 | 8,094,268 | `08d0ec020560978ae476c50534fa5f780ab71feb343ac06f2682b8ebf3a1e7fc` | `96fa0a5d18a545008c7e7412576a437b57a2c269350894e95db58e330b46ad64` |
| `chart/` | 10 | 43,125,564 | `32b0732a16535ab7694f30a54276c62bf81cd4d7ff5fb71da50cd54f8027b207` | `f67791633114761156eb0d3a334f96175be2200a1cfeb342f1e0f372af76c66c` |
| `sea/` | 5 | 709,456 | `00457fd92652366a7ef7cdf06e16619a735f8bd04e7f70d8912903929cd80dcd` | `6833c71590f4560be55448a20ec715fe762849d7f6d7a2ab8bcc7388e2196e6e` |
| `traffic/` | 168 | 260,399,738 | | `2fe84edf79dc5dc3042a13ecf20040be1cb2386218ea50c7e7f1d1ddc7cdc474` |

Build order: AIS, harbor tiles, the operational depth floor (`ferrydata.harbor_landings candidate`, then adoption), terrain, the runtime pack, the sea pack (`ferrydata.sea --depth-source <adopted depth> build`), the skyline, the chart. The depth floor comes before the runtime pack; without it, earlier berths lose availability. The adopted depth digest is `4d6f24eb5f61585b4793a86dc8776cd82eb0113d08c91049956d31f722dedce1`.

Compared with v0.5: all 29 earlier depth grids are byte-identical; 26 of 29 earlier skyline tiles are byte-identical, and five building files in the other three differ in height by at most 0.546 mm where a new neighbouring tile now supplies the geoid sample on the shared edge. One building (`nyc:1306329`) was edited by the city between the October and December downloads; `data-pipeline/ferrydata/buildings/source-conflicts.json` pins the October footprint for it on both sides of the tile edge.

**Size limits are not settled.** The skyline limit (120,000,000 bytes) and the chart limit (45,000,000 bytes) are provisional. A measurement build of this revision produced a 583,906,246-byte Mac disk image and a 526,643,926-byte Windows zip, both above the 500,000,000-byte download limit, so `scripts/release.sh` refuses this revision until the owner sets new limits or the payload is reduced.

## v0.5 processed-data exception (approved December 3, 2026)

For this revision only, Juliet approved using the existing November 11, 2026 processed-data snapshot instead of requiring a fresh rebuild from raw sources. Build and check the revision against those exact bytes. The snapshot contains 2,657 regular files (1,141,557,441 logical bytes) under `data/processed/`; its AIS and slice directories were prepared November 10, and the harbor directory November 11.

| Relative snapshot directory | Files | Logical bytes | Directory manifest SHA-256 |
|---|---:|---:|---|
| `ais/` | 2 | 16,833,285 | `838d57e869d7ec5806a25f9433dd2e46dd78c1bb19ebbbbd027891d2fa227fac` |
| `lower-east-river/` | 192 | 77,033,516 | `8940c0591cc6f3ffa799a0bf6bbb5272661b58d636288b529eed3b64a999943f` |
| `harbor/` | 2,463 | 1,047,690,640 | `bf96dc5cc0098bcf5c18b30f72847086596cea061aa3c554a499d5235a63acc5` |

These digests are SHA-256 of deterministic JSONL manifests, one per directory: all descendants sorted by relative POSIX path; each directory row is `["directory","relative/path"]` and each regular file row is `["file","relative/path",byte_length,"file_sha256"]`. Serialize each row as compact ASCII-escaped JSON (no spaces) followed by LF. The source and copied snapshot manifests matched before and after validation; retain the full manifests with the check evidence. Do not substitute a different snapshot merely because it has the same file count.

The October 22 pinned transit feed (`data/manifests/nycferry-gtfs.json`) is no longer served at the pinned URL with its pinned size of 35,889 bytes and SHA-256 `f899fc9f6c17349cd802436228849e81b15d64f295442f49c0352f90d8eeaa9a`. The December 3 download was 80,251 bytes, SHA-256 `b0cd76e59bfe1ddccd97adac0087b43e0d5e8aaaddce3f48370eda7dd8031e03`. Both ferry stop inventories contain 24 stops, but only 23 IDs match. Stop `111` (Gov. Island/Yankee Pier) in the snapshot is not stop `65` (Governors Island) in the new feed: their coordinates are about 636 m apart. Do not repin, substitute one stop for the other, or reassign landing evidence under this exception.

A clean raw rebuild and the following raw-to-contact tests remain **unverified**, not passing: `test_survey_fit_contacts.py::test_exact_changed_contact_stop_set_and_unchanged_governors_island`, `test_survey_holds.py::test_held_contacts_identity_name_and_both_start_poses_match_shipped`, and `test_survey_slip_support.py::test_committed_survey_restores_only_three_faces_without_changing_chart_flags`. They fail at the missing/unverified original feed guard before reaching their intended assertions. The processed snapshot can support the other checks and offline payload validation; it cannot prove those raw reconstruction assertions.

**Proposed check-script treatment (not implemented):** keep the normal full gate strict. If a future approved, explicitly selected snapshot-exception mode is needed, require all three exact manifest digests and record the approval and snapshot identity. Run every check, preserve the three raw-to-contact test failures and report them separately as “unverified: approved snapshot exception” only if the expected failing prerequisite is confirmed; any other failure remains a failure. Never skip or weaken those tests, report the ordinary complete gate as green, or automatically accept a changed feed. Restore the archived original inputs and rerun the raw rebuild/tests, or perform a separately reviewed feed/landing migration, to retire the exception.

## Inventory and preflight

`unity/Assets/FerrySim/Build/Editor/harbor-payload.json` is the single root configuration. Its `roots` array lists the terrain, skyline, environment, runtime, each of the 28 explicit traffic date folders, source contact/index files, both vessels, surface parameters and landing audit. The canonical geoid files travel inside `runtime/`. The surface parameters and audit are also the scene's referenced TextAssets; their source bytes are included in the inventory for review.

The chart pack root, `data/processed/harbor/chart`, is in that array: the preflight loads it through the core reader (every file's SHA-256, the manifest-first DIGEST and the link to the packaged runtime's digest) and compares every packaged input its manifest records (the skyline `3dtiles-buildings/index.json`, each consumed `attributes.json.gz` sidecar and `runtime/manifest.json`) against the current repository files, failing before any build and naming the file; external ENC cache provenance stays as recorded and is not packaged.

`HarborPayload` validates before building either platform:

- Every configured root exists, is nonempty, has no symlink, and has no excluded content. Overlapping roots fail on duplicate files.
- Terrain and skyline indices match every content file's SHA-256 and size, include every actual file, and all decoded tile URIs remain local and indexed.
- The source harbor index and the render/runtime source inventories match the source files they fingerprint.
- The existing core readers validate the runtime, one shared depth set, all 28 environment days and all 28 traffic packs. Depth/field dependencies must also be present in the intended inventory. The runtime and audit must reference the adopted depth and unchanged contacts/vessel/day bytes.
- Scene roots resolve into that inventory, and the configured player scene is harbor-only.

Excluded: raw cache, raw AIS, traffic `_sources/`, dot files, working rasters, GIS intermediates, reports, build logs, slice environment and slice render assets. Traffic uses date roots, never the whole traffic folder. An excluded file inside a selected root fails preflight; a sibling `_sources/` cache is simply outside the inventory.

The preflight writes `payload-inventory.json`. Each player packages the same paths into StreamingAssets and records every file in `build-info.json`, including harbor schema/source metadata and built scenes. Release verification compares the preflight inventory, source bytes, actual copies and build record, and rejects any extra StreamingAssets file. The build report lists scenes and packed asset dependencies so slice exclusion is independently inspectable.

## Candidate outputs

Under `artifacts/release/<label>/`:

| File | Evidence |
|---|---|
| `*-mac.dmg`, `*-windows-x64.zip` | Actual platform downloads; a download over 500,000,000 bytes stops the script before optimization |
| `SHA256SUMS.txt` | SHA-256 of both downloads |
| `release-manifest.json` | Version/commit/dirty state, exact download sizes and hashes, full harbor inventory, schemas/source digests, exclusions and smoke summary |
| `payload-inventory.json` | All intended source files, sizes/hashes and per-root totals/hash receipts |
| `mac/`, `windows/` | Players and `build-report.json` with scene and packed-asset inventories |
| `smoke/result/`, `smoke/result-no-displays/`, `smoke/result-mounted/` | Flat-overlay control, no-displays control, and mounted-console smoke JSON, PNGs and closed recordings |
| `logs/` | Preflight/build/package/player logs and Windows ZIP CRC/listing checks |
| `windows-smoke/` | A later actual Windows run, once recorded |

An existing candidate folder is moved aside with a timestamp. Do not run two releases with the same label concurrently. Mac binaries and Cesium must be universal; the app is ad hoc signed and verified after payload copying, and the DMG is verified. Windows requires the x64 executable, UnityPlayer and Cesium plugin; Burst debug information is excluded and the ZIP receives a CRC test.

## Installed-player smoke

The small materials in `Harbor/Player/Resources` retain `FerrySim/SolidColour` and `FerrySim/HarborLabel`, which navigation finds by name at runtime. Their asset dependencies are covered by EditMode tests and the actual player build report.

Both platforms keep `-ferrysim-smoke <absolute-folder>`. A harbor-first player starts only `FerrySim.Harbor.Player.HarborPlayerSmokeRun`; a slice-first fixture player retains the existing slice harness. The release script mounts the DMG, copies the app to a fresh temporary Applications folder, unmounts, then launches from an empty temporary working directory with a cleared environment and no repository paths. A smoke run keeps updating without focus and paces itself at 60 frames a second without vertical sync, so it also completes behind a locked screen, where a player waiting on the display would stop. The installed copy is retained at the path recorded in the evidence.

The harbor route selects Astoria (stop `89`), T-class, `2025-07-16` at 12:18 local, with actual traffic. It uses the real catalog and atomic launcher, waits for the scene's ten-frame actual terrain/skyline readiness gate, drives both engines astern for ten simulated seconds, captures wheelhouse and chase, closes its recording and quits. It fails on missing/unpackaged data, tile failure/timeout, no traffic, invalid state, insufficient movement, depth/time coverage holds, missing/blank screenshots, recording failure or logged errors.

`smoke.json` retains `passed`, `failures`, build/platform/environment and screenshot fields used by the release script. It adds `scene: "Harbor"`, `working_directory`, and `harbor` containing the selected landing/date, tile readiness/content counts, runtime/depth/traffic digests, traffic counts and coverage counters. A passing verdict requires actual screenshot files as well as JSON. The screenshot colour check detects blank frames; review the images before publishing.

The Mac gate runs all three presentation modes: flat overlays (`-ferrysim-console-screens 0`), no displays (also `-ferrysim-smoke-no-displays`), and the mounted console (`-ferrysim-console-screens 1 -ferrysim-hud-preset console`). The mounted run retains the same ten-second astern drive and then returns the controls to neutral to verify changing displayed engine RPM on both monitors. It requires actual bound render targets on all four physical surfaces, a complete radar sweep with real echoes, chart geometry and traffic targets, and nonblank individual mounted-screen PNGs. It does not use flat visibility flags as a proxy for mounted content.

The short 1280×720 smoke is functional acceptance. It does not accept the design's 1920×1080 multi-route memory, event-frame or first-view budgets. Report measured diagnostics separately; Windows runtime and full budget acceptance remain pending until executed on the target PC.

## Windows extracted-player smoke

A cross-build on the Mac is **not Windows runtime evidence**. The coordinator runs the extracted ZIP on Romeo afterwards. In PowerShell, substitute the absolute extracted executable path and candidate label, then run:

```powershell
$player = 'C:\path\to\extracted\NYC Ferry Simulator\NYC Ferry Simulator.exe'
$result = 'C:\ferry-smoke\0.2.0-dirty'
$empty = Join-Path $env:TEMP ('ferrysim-empty-' + [guid]::NewGuid())
New-Item -ItemType Directory -Force $result, $empty | Out-Null
$p = Start-Process -FilePath $player -WorkingDirectory $empty -ArgumentList "-ferrysim-smoke $result -screen-fullscreen 0 -screen-width 1280 -screen-height 720 -logFile $result\Player.log" -Wait -PassThru
$p.ExitCode
Get-Content "$result\smoke.json"
```

Expected: exit 0; `passed: true`, empty `failures`, `platform: "WindowsPlayer"`, `scene: "Harbor"`, Astoria stop `89`, actual terrain/skyline content ready, packaged environment/vessel, active traffic, zero errors/depth misses/time holds, a nonempty recording, `smoke-wheelhouse.png`, `smoke-chase.png`, and `Player.log`. Keep the complete result folder and inspect both screenshots.

Copy that folder to the Mac and record it:

```sh
scripts/record-windows-smoke.sh <label> <copied-result-folder>
```

The recorder refuses a different build/platform, overlapping source/destination folders, or a claimed passing result without harbor readiness, exact runtime/depth/day digests, active traffic and both PNGs. It preserves earlier evidence, records failed runs too, updates `windows_run`, and exits 1 for a failed run.

## S5 scene-size comparison

For release-note evidence only, `PlayerBuild.BuildFromCommandLine` accepts `-ferrysimBothScenesEvidence`. With the shipping build settings unchanged, it explicitly builds harbor first plus the retained slice, and scans precisely those requested scenes. Build an ordinary harbor-only player and this variant on the same source revision, then compare actual built file counts/bytes, payload inventories and compressed downloads. Never ship or relabel the evidence variant as the harbor-only candidate.

## Publishing

Candidate creation grants no publishing permission. Tagging, pushing, release creation and any version change are separate explicitly authorized actions. Signing/notarization purchases and public branding/licensing decisions also remain separate.

## Installing

### macOS 12 or later, Intel or Apple silicon

1. Download the `.dmg`, from the release page or with `gh release download v<version> -R jefuhr/nyc-ferry-simulator -p '*mac.dmg'`.
2. Open it and drag **NYC Ferry Simulator** to **Applications**.
3. The app is ad hoc signed, not notarized, so macOS refuses the first launch of a copy downloaded with a browser. Open it once, then choose **System Settings → Privacy & Security → Open Anyway**. Or clear the download flag:

   ```
   xattr -dr com.apple.quarantine "/Applications/NYC Ferry Simulator.app"
   ```

   A copy downloaded with `gh` has no flag to clear.

### Windows 10 or 11, x64

1. Download the `.zip` and extract it (right-click → **Extract All**); the player cannot run from inside the zip.
2. Run `NYC Ferry Simulator.exe` in the extracted folder.
3. The player is unsigned, so SmartScreen warns on the first launch: **More info → Run anyway**.

### Where the app keeps its data

Input profiles (`input-profiles-v1.json`) and recorded runs (`runs/`) are kept in the player's data folder:

- macOS: `~/Library/Application Support/NYC Ferry Simulator/NYC Ferry Simulator/`
- Windows: `%USERPROFILE%\AppData\LocalLow\NYC Ferry Simulator\NYC Ferry Simulator\`

Delete that folder to start again.

## Not yet

- **Signing.** A Developer ID with notarization (Apple Developer Program) would remove the macOS warning, and a code-signing certificate would remove the Windows one. Both cost money; ask first.
- **Windows installer.** There is none: the zip is portable.
- **Build paths.** The players' debug metadata carries the build machine's paths:
  - the managed DLLs' PDB paths
  - Burst's temporary paths in the Mac Burst library

  They hold no secrets, but they name the user and the folders. Build from a neutral path, or in CI, before anything is released more widely.
