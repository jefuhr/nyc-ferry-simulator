# NYC Ferry Simulator

A realistic ship-handling simulator for people learning to operate NYC Ferry boats. It starts with the T-class (85 ft, Subchapter T) and K-class (97 ft, Subchapter K) catamarans in the waters they actually run in: real geography, depths, aids to navigation and tidal currents.

## Layout

```
docs/                     conventions, decision records, research, crew reference kit
core/FerrySim.Core/       engine-agnostic C# sim core (also a Unity local package)
core/dotnet/              .NET projects that compile the core for tests and the headless CLI
vessels/                  vessel parameter files with sources and confidence for every value
data-pipeline/            Python (uv) pipeline for GTFS, NOAA charts, depths, currents and AIS
data/manifests/           committed manifests; raw and processed data stay out of git
unity/                    Unity 6.3 LTS project (URP)
scripts/check.sh          runs every automated check and writes results to artifacts/
scripts/release.sh        builds, packages and smoke-tests the macOS and Windows players
scripts/record-windows-smoke.sh  records a release's Windows smoke run on a PC
```

Start with [docs/conventions.md](docs/conventions.md). It defines the units, frames and sign conventions every part of the simulator shares.

## Requirements

- .NET SDK 10 (`brew install dotnet`)
- Unity Hub with Unity `6000.3.27f1` (Unity 6.3 LTS)
- git-lfs (`brew install git-lfs`, then `git lfs install --local`)
- uv, for the data pipeline

## Running it

**From a release.** Download the macOS DMG or the Windows ZIP from this repository's Releases page and start the app. [docs/releasing.md](docs/releasing.md) covers installing one. The newest release can lag `main`.

**From a player you built.** `scripts/release.sh` builds both players from the current checkout ([docs/releasing.md](docs/releasing.md) lists its outputs). On Windows, run `NYC Ferry Simulator.exe` inside the player's `windows/NYC Ferry Simulator/` folder.

**From the Unity editor:**

1. Open `unity/` in Unity Hub with Unity `6000.3.27f1`.
2. Open `Assets/FerrySim/Harbor/Scenes/Harbor.unity` and press Play.
3. Choose a landing, vessel and day in the scenario picker, and start.

The harbor scene reads `data/processed/harbor/`, which is not in git. Build it with the data pipeline ([data-pipeline/README.md](data-pipeline/README.md), Harbor tiles v1), or copy it from a checkout that already has it.

**Controls (keyboard):**

| Key | Does |
|---|---|
| W / S | both levers ahead / astern, one step |
| Q / A, E / D | port, starboard lever ahead / astern |
| ← / → | helm; M centres it |
| F6 / F7 | jog lever to port / starboard while held (also numpad 4 / 6); overrides the tiller |
| H | horn (hold) |
| F1 / F2 / F3 | free-fly, chase, wheelhouse camera; C cycles |
| B | bow view in the wheelhouse; F4 automatic bow view |
| F5 | lean in to the next console screen |
| 1 / 2 | chartplotter / radar pop-out (wheelhouse view) |
| `/`, `\`, F9 | alarm acknowledge, alarm silence, lamp test (hold) |
| N | scenario picker |
| P | pause; hold R for 1 s to reset the run |
| V | mute audio |
| F10 | options: controls, HUD, display and units, audio |
| F8 | HUD edit mode |
| ` | hold to show each control's key above it in the wheelhouse |

These are the defaults: every key and button can be changed in the options menu. Gamepad and joystick bindings, and the chartplotter and radar keys, are in [unity/Assets/FerrySim/Input/README.md](unity/Assets/FerrySim/Input/README.md).

## Checks

```
dotnet test core/dotnet --logger "trx;LogFilePrefix=core" --results-directory artifacts/core
```

## Releases

Releases are a universal macOS app and a Windows x64 player, published as prereleases on this repository's Releases page. [docs/releasing.md](docs/releasing.md) covers building one and installing it.

## Status

The current release covers the whole New York Harbor from the Lower Bay and Jamaica Bay up the East River to Astoria and Soundview, with all 25 route landings, Rockaway included. It has:
- the T-class and K-class on the twin-screw dynamics, with the crew-reported 20° rudder and turning circle;
- T-class and K-class models measured from builder drawings and crew photos, with a wheelhouse console whose levers, jog levers, rudder indicators and lamps follow the simulation;
- live console screens: radar, a chartplotter with a 2-minute heading line, an engine monitor per engine and an alarm panel;
- an options menu, rebindable keys and buttons, and a HUD that can be rearranged and saved;
- engine, clutch, propeller and water sound from crew recordings;
- landing barges placed from crew-reported slip positions, with fenders, canopies, gangways and piles at every landing, rising and falling with the tide;
- real tide, currents (the station blend), wind and depth for 28 days, with the matching real AIS traffic;
- waves from the day's wind and the fetch at each place, with a small estimated ocean swell off Rockaway, and wakes from the own ship and the traffic; they move the boat in heave, roll and pitch, and do not change steering, speed or track;
- streamed terrain and an LoD1 skyline, night lights and fog;
- landing contact physics, record and replay, and end-to-end journey tests.

Not done yet:
- crew calibration of most handling parameters (most are still estimated);
- three landing faces that wait for crew confirmation (St. George, East 90th St, Sunset Park/BAT), and the Dumbo barge, which keeps its earlier position until crew confirm the landed heading;
- new boat exteriors and per-landing gangways, piles and canopies, which wait for walk-around footage;
- the real screens' layouts and readings (the engine and alarm displays are look-alikes built from published engine data);
- waves and wakes pushing the boat off its track, and measured wave data (the sea state is an estimate from wind and fetch);
- tide timing at Rockaway, which has no local gauge behind it (about a quarter of an hour off at the median);
- VHF, and the horn, wind, mid-rpm engine and harbor sounds (still generated placeholders);
- crew measurements of the K-class deck heights and the helm eye heights, which are estimated;
- the trainer: lessons, scoring and instructor mode.

## Disclaimer

This is an unofficial training project. It is not affiliated with or endorsed by NYC Ferry, NYCEDC or Hornblower, and it uses none of their logos or livery. It is not for navigation: depths, currents, traffic and handling are approximations and must never be used to plan or conduct a real voyage.
