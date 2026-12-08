# Vessel dynamics

`VesselDynamicsFactory.Create` returns `VesselDynamicsSimulation`: a deterministic three-degree-of-freedom (surge, sway, yaw) manoeuvring model of a twin-screw, twin-rudder catamaran in MMG-style modular form, with engines, gears, a ZF-style control model, wind, current (including current that changes along the hull) and shallow-water effects, fender contact with fixed structures, grounding on the bed, and a light heave/roll/pitch layer for feel and visuals. It covers the NYC Ferry T-class (Incat Crowther IC16019, 26 m) and K-class (IC16112, 29.6 m) from `vessels/*.json`.

Every model coefficient is a parameter with provenance in the vessel file. Nearly all are engineering estimates today. Calibration against AIS tracks and crew figures should change only parameters, never code.

Conventions (units, frames, signs) follow [docs/conventions.md](../../../docs/conventions.md).

## Contents

- [Structure](#structure)
- [States, current and integration](#states-current-and-integration)
- [Current along the hull](#current-along-the-hull)
- [Equations of motion](#equations-of-motion)
- [Hull](#hull)
- [Propellers](#propellers)
- [Engines and transmission](#engines-and-transmission)
- [Control model](#control-model)
- [Rudders](#rudders)
- [Wind](#wind)
- [Shallow water and grounding](#shallow-water-and-grounding)
- [Contact](#contact)
- [Heave, roll and pitch](#heave-roll-and-pitch)
- [Telemetry](#telemetry)
- [Parameters and calibration](#parameters-and-calibration)
- [Results and plausibility bands](#results-and-plausibility-bands)
- [Known limitations](#known-limitations)
- [References](#references)

## Structure

| File | Role |
|---|---|
| `VesselParameters.Dynamics.cs` | The dynamics sections of `VesselParameters` (a partial class) and their section types |
| `VesselDynamicsSimulation.cs` | `ISimulation`: state, integration, environment sampling, telemetry |
| `HullModel.cs` | Resistance, linear manoeuvring derivatives and cross-flow drag |
| `PropellerCurves.cs` | Wageningen B-series polynomials and the four-quadrant curves |
| `PropellerModel.cs` | Thrust and torque, slipstream speed, prop walk, thrust deduction |
| `EngineModel.cs`, `Driveline.cs` | Torque curve, governor, turbo lag; clutch and shaft dynamics |
| `ControlModel.cs` | Lever bands and shift sequencing (`EngineControl`), steering gear (`SteeringGear`) |
| `RudderModel.cs` | Rudder inflow and forces |
| `WindageModel.cs` | Wind loads |
| `ShallowWaterModel.cs` | Finite-depth correction factors |
| `ContactModel.cs` | Hull outline, fender law and contact forces against `IWorldGeometry` segments |
| `CurrentAlongHull.cs` | The current sampled along the hull and its straight-line fit |
| `GroundingModel.cs` | Bed friction on a grounded hull (`GroundingState` for telemetry) |
| `PlanarRungeKutta.cs` | The classical Runge-Kutta step of the planar rigid body |
| `MotionResponse.cs` | Heave, roll and pitch layer |
| `PhysicalConstants.cs` | Water, air and bed properties; required-parameter checks |

Each module is a public class constructed from `VesselParameters`, so it can be tested on its own. Tests live in `core/dotnet/FerrySim.Core.Tests/Dynamics/`.

## States, current and integration

The hydrodynamic state is the velocity of the reference point relative to the water, in body axes: ν_r = (u, v, r). The reference point is the contract's: centreline, midships of the waterline length, design waterline.

The current V_c comes from `IEnvironment.SampleCurrent` at the vessel position (and along the hull, next section). For a uniform current, the relative-velocity equations of motion are exactly the calm-water ones (Fossen 2011, §10.3; the Froude-Krylov force of an accelerating current cancels the rigid-body term). So:

- every hydrodynamic force uses ν_r;
- the velocity over the ground is ν = ν_r + Rᵀ(ψ)V_c, which is what `VesselState` reports;
- position integrates that ground velocity, η̇ = R(ψ)ν.

The current is never added to position as a separate drift. A vessel moving with the water feels no hydrodynamic force; a vessel at rest over the ground in a current is carried downstream. The conformance tests check both.

Each 10 ms step (`SimulationClock.FixedTimeStep`) runs in this order:

1. Shallow-water factors from the depth sampled at the end of the previous step.
2. Steering gear and both engine controls advance one step.
3. Both drivelines (engine, clutch, shaft) advance in four 2.5 ms substeps, with the propeller inflow held at the start-of-step hull velocity.
4. The rigid body (N, E, ψ, u, v, r) advances with classical fourth-order Runge-Kutta (`PlanarRungeKutta`), with shaft speeds, rudder angle and environment held for the step. Thrust and rudder forces are re-evaluated at every stage, and each stage's heading advances with that stage's yaw rate. When the hull is in contact with a structure or may touch one this step, or the step starts with the bed above the keel, the rigid body instead advances in ten 1 ms substeps with contact forces and bed friction (see [Contact](#contact) and [Shallow water and grounding](#shallow-water-and-grounding)).
5. The heave/roll/pitch layer advances (semi-implicit Euler).
6. Time becomes `SimulationClock.TimeAtStep(stepCount)`. The environment is sampled once at the new position: current, wind and depth at the reference point, and the current at the 20 strip centres along the hull unless the environment is a `UniformEnvironment`. That sample is reused by the next step.

Determinism:

- doubles throughout;
- no allocation, randomness, collections or threads on the step path (a test asserts zero allocated bytes over 10 000 steps);
- every iteration count is fixed, including the propeller-curve fit done once at construction.

`Reset` starts with both engines running at idle, both clutches in neutral, shafts stopped and rudders amidships.

## Current along the hull

A current that changes over the length of the hull turns the boat: a bow poking out of a slip into the stream is set downstream while the stern is still in slack water. `CurrentAlongHull` samples the current once per step at the centre of each of the hull's 20 cross-flow strips, along the centreline, and keeps each sample as its difference from the current at the reference point (world north and east). In a uniform current every difference is exactly zero, so the step is exactly the reference-point model. `UseCurrentAlongHull = false` keeps the reference-point model in any field, and the tests check the two agree in every bit in a uniform current.

At each Runge-Kutta stage the differences are resolved in body axes at that stage's heading and fitted with a least-squares straight line along the hull, Δc(x) ≈ Δc₀ + x ∂Δc/∂x:

| Module | Sees |
|---|---|
| Hull resistance and linear derivatives | u − Δu₀, v − Δv₀, and r − ∂Δv/∂x: a transverse current growing toward the bow is, to the hull, the hull turning the other way through still water |
| Cross-flow drag, strip i at x_i | its own flow, v + x_i r − Δv(x_i) |
| Propellers | the surge through the water at the propellers, u − (Δu₀ + x_P ∂Δu/∂x), with the body's own yaw rate across the beam |
| Rudders | the fitted line's sway and yaw rate, so their cross flow is the line's at the rudder |
| Wind's still-air term | the hull's u − Δu₀ and v − Δv₀ |

The state stays the motion relative to the water at the reference point, and position still integrates the velocity over the ground there.

A current stronger toward starboard at the bow turns the bow to starboard, a cross current over part of the hull pushes the boat sideways and turns it downstream, and a current that changes only along the hull's axis neither yaws nor pushes it (`CurrentAlongHullTests`). In a shear whose starboard current grows 0.02 m/s per metre forward, a boat drifting in neutral turns 4.4° (T-class) and 4.7° (K-class) to starboard in 20 s.

## Equations of motion

MMG form at midships (Yasukawa and Yoshimura 2015, eq. 4), with the centre of gravity at x_G:

```
(m + m_x) u̇ − (m + m_y) v r − x_G m r²             = X
(m + m_y) v̇ + x_G m ṙ + (m + m_x) u r              = Y
(I_zG + x_G² m + J_z) ṙ + x_G m v̇ + x_G m u r      = N
```

where X = X_H + X_P + X_R + X_W, and likewise Y and N, sum the hull, propeller, rudder and wind modules.

Inputs:

- m comes from `particulars.displacement`;
- I_zG = m k_zz² with k_zz from `massProperties.yawRadiusOfGyration`;
- m_x, m_y and J_z are the hull's added masses, with m_y and J_z scaled by the shallow-water factor.

The 2×2 sway-yaw block is solved directly. As in MMG, the Munk moment is part of the hull derivative N'_v and is not a separate added-mass Coriolis term.

## Hull

Calm-water resistance at speed through the water V = |u|:

```
R(V) = ½ρSV² [ f_v ((1 + k) C_F + C_A) + f_w s_R C_R(Fn) ]
C_F  = 0.075 / (log₁₀Re − 2)²          (ITTC 1957, Re = VL/ν, floored at 10⁵)
Fn   = V / √(gL)
```

- S, the form factor (1 + βk) and C_A are parameters.
- C_R(Fn) is a tabulated hump shape typical of round-bilge semi-displacement catamarans: peak near Fn 0.45 to 0.5, falling at high speed (after Insel and Molland 1992 and the Southampton series of Molland, Wellicome and Couser 1994).
- The calibration scale s_R sets its level.
- f_v and f_w are the shallow-water factors.
- Going astern, the resistance is multiplied by `asternResistanceFactor`.

The vessel's own still-air drag is part of the calibrated resistance, as in trials analysis (see [Wind](#wind)).

Manoeuvring forces, for both demihulls together:

```
X_H += ½ρLT (X'_vv v² + X'_vr v rL + X'_rr r²L²)
Y_H  = ½ρLT f_lin (Y'_v |u| v + Y'_r u rL)       − ½ρ C_D f_cf 2T ∫ (v + xr)|v + xr| dx
N_H  = ½ρL²T f_lin (N'_v u v + N'_r |u| rL)      − ½ρ C_D f_cf 2T ∫ x (v + xr)|v + xr| dx
```

L is the waterline length and T the hull draft of one demihull. The integral runs over [−L/2, L/2] in 20 strips.

The linear terms are the MMG derivatives, written with |u| and u instead of U:

- they behave like slender-body lift (∝ u·v);
- they vanish at zero headway;
- they change sign correctly going astern (fore-aft symmetry).

The cross-flow term carries the forces at low speed, in drift, when crabbing and when pivoting.

The derivatives are Clarke, Gedling and Hine (1983) regressions for one demihull, converted to the MMG basis, doubled for two hulls and multiplied by 1.2 for catamaran interaction. For comparison, Duman and Bal (2022) report CFD values of Y'_v −0.39 to −0.58 and N'_v −0.26 for the Delft 372 catamaran.

Added masses:

- m_y and J_z come from strip theory, using a double-body rectangular section coefficient (DNV-RP-C205), both demihulls;
- m_x is about 5% of the displacement.

## Propellers

Both propellers have the same geometry. Diameter, blade count and gear ratio come from `machinery`. Shaft speed ω is positive in the sense that drives the boat ahead, for either hand. For propeller i, at lateral position y_i = ∓s/2:

```
V_A = (1 − w)(u − r y_i)
β   = atan2(V_A, 0.35 ω D)                       (0.7πnD = 0.35ωD)
T   = ½ρ(V_A² + (0.35ωD)²)(π/4)D² C_T*(β)
Q   = ½ρ(V_A² + (0.35ωD)²)(π/4)D³ C_Q*(β)
X_P = Σ(1 − t)T,   N_P = −Σ y_i(1 − t)T + x_P Y_walk,   Y_P = Σ Y_walk
```

The thrust deduction t has separate ahead and astern values. Prop walk is a side force proportional to thrust. Its sign follows the propeller's hand:

- a right-handed propeller walks the stern to starboard going ahead and to port going astern;
- outward-turning means the starboard propeller is right-handed;
- so the walk always adds to the twist from differential thrust.

The four-quadrant curves C_T*(β) and C_Q*(β) are built at construction:

1. **Ahead quadrant** (0 ≤ β ≤ β at zero thrust): the Wageningen B-series open-water polynomials (Oosterveld and van Oossanen 1975; coefficients from Bernitsas, Ray and Kinley 1981) at the vessel's P/D, A_E/A₀ and Z. A test checks the implementation against the B4-70 chart values.
2. **Other quadrants**: the blade-element "L-model" of Häusler et al. (2013), with α = φ − β and φ = atan(P/D / 0.7π):
   - c_L = (a₁ sin 2α + a₂ cos 2α) · k(α), with k(α) = k_rev + (1 − k_rev)(1 + cos α)/2 so that trailing-edge-first (astern) flow has less lift;
   - c_D = d₀ + d₁ cos 2α + d₂ sin 2α;
   - C_T* = c_L cos β − c_D sin β, and C_Q* = 0.35 (c_L sin β + c_D cos β).

   The five coefficients come from a weighted linear least-squares fit to the same B-series curve, with a prior that c_D(90°) equals the flat-plate value `bladeNormalDragCoefficient`.
3. **Blending**: the two are blended over 30° beyond each edge of the ahead quadrant. The fitted model's error at the ahead bollard point is applied as a ratio at the astern bollard point too, blended out over 60° either side of β = π. Astern-to-ahead ratios therefore follow the blade-element model, while their level follows the B-series.
4. **Tabulation**: the curves are tabulated every 2.5° and evaluated with periodic Catmull-Rom interpolation, so they are continuous all the way round.

Tests check:

- signs in all four quadrants;
- drag from a locked or windmilling propeller;
- an astern/ahead bollard ratio between 0.55 and 0.8 (0.69 with the shipped values);
- continuity;
- passivity: thrust power never exceeds shaft power.

The slipstream speed for the rudders comes from momentum theory: V_jet = sgn·√|V_A|V_A| + 8T/(ρπD²)|. It is negative when the flow through the disc runs forward (astern thrust).

The pitch ratio is the design match. At rated rpm and rated power, the B-series propeller absorbs the full torque at the speed taken as maximum: 26 kn for the T-class, 30 kn for the K-class. That gives P/D 1.243 and 1.264, ordinary values for fast ferries.

## Engines and transmission

Each engine has:

- a full-load brake-torque curve T_max(ω) (piecewise linear);
- friction that rises linearly from idle to rated speed;
- a PI governor;
- a turbocharger lag.

```
ω_set   = ω_idle + throttle·(ω_rated − ω_idle)
T_cmd   = K_p(ω_set − ω_e) + I,   K_p = J/τ_gov,  K_i = K_p/T_i,  J = I_e + I_s/g²
T_avail = (T_max(ω_e) + T_f(ω_e)) · (b₀ + (1 − b₀)B),   Ḃ = (clamp(T_cmd/(T_max + T_f), 0, 1) − B)/τ_turbo
T_comb  = clamp(T_cmd, 0, T_avail)                       (conditional integration for anti-windup)
```

The governor is stiff (τ_gov 0.05 s), as electronic governors are. The rpm response lag therefore comes from what the engine can deliver: boost build-up, inertia and propeller load. A test checks the lag, the absence of overspeed and the absence of hunting.

The shaft (propeller, entrained water, shaft and gear output, inertia I_s) and the engine (I_e) are joined by the hydraulic clutch of the selected direction d = ±1. The clutch has three modes:

- **Open**: both bodies spin freely. I_s ω̇_s = −Q − T_sf. The water windmills the propeller ahead when the boat is moving.
- **Locked**: ω_s = d ω_e / g and (I_s + I_e g²) ω̇_s = d g η^{±1}(T_comb − T_f) − Q − T_sf. The lock holds while the torque it needs stays within capacity.
- **Slipping**: the clutch transmits its capacity C · sgn(slip). It locks, conserving angular momentum, when the speeds meet.

Capacity is C_max × clutch pressure × an anti-stall factor. The factor falls from 1 at 0.85 × idle to 0 at 0.5 × idle, so a clutch dragging the engine down slips instead of stalling it. This is an assumption to confirm. In a crash stop the astern clutches reverse the windmilling propellers within a fraction of a second, then the engines bog down, with the clutches slipping, until the boat has slowed enough for the propellers to absorb the power.

## Control model

Each lever drives one `EngineControl`; the helm drives the `SteeringGear`.

Lever bands, as fractions of travel either way:

| Lever position | Result |
|---|---|
| \|lever\| < `clutchInLever` (0.12) | Neutral |
| `clutchInLever` to `throttleStartLever` (0.20) | In gear at idle (the ahead and astern idle detents) |
| Above `throttleStartLever` | Throttle demand rises linearly to 1 at full lever |

A hysteresis of `detentHysteresis` (0.02) keeps a noisy input device from chattering the clutch at the detent.

Shift sequence: shift phases (`ShiftPhase`) run in this order:

1. **Releasing**: throttle to idle, then the engaged clutch releases (`clutchReleaseTime`).
2. **NeutralDwell**: only when engaging opposite to the last direction that carried torque. Waits until `neutralDwell` has passed since that release, whatever path the lever took.
3. **AwaitingInterlock**: until engine speed ≤ `shiftInterlockSpeed`.
4. **Filling**: `clutchFillTime` with no torque.
5. **Engaging**: pressure ramps over `clutchEngagementTime`; the clutch slips until the speeds meet.
6. **Engaged**: at full pressure. After `throttlePause` the throttle follows the lever. The clutch can still slip under overload (a windmilling propeller being brought round), which shows in the shaft speed rather than the gear state.

With the shipped values:

- from neutral, a clutch carries torque about 0.4 s after the lever reaches the detent, and throttle follows from about 1.5 s;
- ahead to astern takes at least 2.6 s before the astern clutch takes up torque and 3.2 s to full pressure, longer at speed while the clutch slips.

Gear telemetry shows `Shifting` in every phase except `Neutral` and `Engaged`.

Steering gear:

- **Follow-up** (shipped): the helm orders δ = helm × `hardOverAngle`.
- **Non-follow-up**: the helm moves the rudder at the steering rate in its direction, and the rudder stays put when the helm is centred.

Either way the rudder slews at `steeringRate` (7°/s) to ±`hardOverAngle` (20°, crew-reported: project crew reviewer, 2026-10-26). Both rudders move together. Whether the real helm is follow-up or a jog lever is still open (docs/conventions.md); `controls.steeringMode` selects it.

## Rudders

For each rudder, behind its propeller at (x_R, ±s/2), MMG (Yasukawa and Yoshimura 2015) generalised to all inflow directions:

```
u_wash = V_A + κ(V_jet − V_A)            κ = slipstreamFactor if V_jet ≥ 0, else upstreamInflowFactor
u_R    = ε · sgn(s)√|s|,   s = η u_wash|u_wash| + (1 − η) V_A|V_A|
v_R    = γ_R (v + l'_R L r)  in normal flow (u_R ≥ 0),   v + x_R r  going astern
F_N    = sgn(f_n) · ½ρ A_R (u_R² + v_R²) C_N(α)
X_R = (1 − t_R) F_N sin δ,   Y_R = (1 + a_H) F_N cos δ,   N_R = (x_R + a_H x'_H L) F_N cos δ − y_R X_R
```

- f_n is the inflow component normal to the rudder plane, and α the incidence between flow and chord.
- C_N = f_α sin α up to the stall angle, with f_α = 6.13Λ/(Λ + 2.25) (Fujii), then eases linearly to a flat plate's 1.2 at 90°.
- In reversed flow (going astern, trailing edge first) the lift slope is × `reversedFlowLiftFactor`, the stall angle × 0.6, and the hull interaction terms are dropped.

At zero speed the slipstream still flows over the rudder, so a kick ahead with helm turns the boat. Going astern, starboard rudder swings the stern to starboard (bow to port), weakly, as on real boats.

## Wind

Three-coefficient model (Fossen 2011, §10.1). For an air velocity w relative to the vessel in body axes, with γ the angle the wind comes from relative to the bow and q = ½ρ_a|w|²:

```
X = −q A_F c_x cos γ,   Y = −q A_L c_y sin γ,   N = −q A_L L_OA c_n sin 2γ + x_LA Y
```

The true wind comes from `IEnvironment.SampleWind`. The applied load is:

```
F = F(Rᵀ(W − V_g)) − F(−Rᵀ V_g) + F(−ν_r)
```

This is the wind-resistance increment of ISO 15016 and ITTC 7.5-04-01-01.1: the apparent-wind load minus the load of the vessel's own motion over the ground in still air. Because the calibrated calm-water hull model already contains the vessel's own still-air drag, the formula then adds back that drag for the motion through the water.

- With no current this equals the plain apparent-wind load.
- With no true wind and no motion through the water it is exactly zero.

The second property is what the contract test `Neutral_MovingWithUniformCurrent_StaysWithTheWater` requires. A pure apparent-wind model would fail that test, because still air would drag a boat drifting at 1.5 m/s behind the water by several centimetres per second. The cost is that a boat drifting with a current loses the small aerodynamic force of its own drift (about 100 N at 1.5 m/s).

The heeling moment uses the lateral area's height above the waterline.

## Shallow water and grounding

`IEnvironment.SampleDepth` drives four groups of factors. Depth is clamped to `minimumDepthRatio` × hull draft (1.05) before any of them are evaluated, so they stay finite at, below and far below the draft, and on dry land.

| Effect | Factor |
|---|---|
| Return flow (Lackenby 1963) on both resistance parts | (1 + 0.1242·max(0, A_X/h² − 0.05))² |
| Depth-critical hump on residuary resistance | 1 + a·w(L/h)·exp(−((Fn_h − 0.95)/0.2)²), with Fn_h = V/√(gh) and w(L/h) rising from 0 at L/h = 0.5 to 1 at L/h = 3 |
| Linear derivatives, cross-flow drag, sway added mass and yaw inertia | 1 + c(T/h)²/(1 − T/h), with c = 0.4, 0.5 and 0.3 |

The manoeuvring factors give about 1.5× at h/T 1.5 and 2.6× at h/T 1.2 for the derivatives, of the order of the shallow-water corrections of Kijima et al. (1990). Turning slows and stopping lengthens in shallow water.

Resistance is not monotonic in depth at high speed: water around Fn_h ≈ 1 costs more than shallower supercritical water. That is the real depth-critical effect fast ferries meet in the harbour.

Grounding:

- depth under keel is `depth − maxDraft`, or the hull draft when `maxDraft` is missing (flagged by `KeelDraftIsHullDraft`);
- below zero, `IsAground` is true, and the bed holds the hull (`GroundingModel`).

When the bed is above the keel by a penetration p, at the reference point, it lifts the boat and carries the buoyancy it loses. For wall-sided demihulls of hull draft T that is W = m g min(p/T, 1): all of the boat once p reaches T. The load rests evenly on both keel lines (at ±s/2, sampled at the 20 strip centres), and each point resists its own sliding over the bed with Coulomb friction, regularised through zero slip like the fender friction:

```
f_i = −μ (W/40) v_i / √(|v_i|² + s₀²)
```

v_i is the keel point's velocity over the ground. μ is `PhysicalConstants.BedFrictionCoefficient`, 0.4, an estimate: sand and silt against a steel or aluminium hull are quoted at about 0.3 to 0.6 in ship grounding studies, and the depth data does not carry the bed type yet. The friction grows stiffly with penetration and only ever resists motion: it stops a boat and holds it, never throws it back, and the tests check its power is never positive. Near zero slip it acts like a damper μW/s₀, so s₀ is raised from the fender friction's 1 mm/s floor until that damper stays within half the explicit stability limit of a 1 ms substep (s₀ ≥ μ W h / (0.5 m_eff), with m_eff a conservative effective mass at the farthest keel point). A step that starts aground therefore takes the ten 1 ms substeps a step in fender contact takes, about ten times the cost of an open-water step. Bed friction acts at the keel, below the centre of gravity, so it stays in the pitch layer's surge acceleration and a boat running aground trims bow down a little.

Typical results (`GroundingTests`, `artifacts/core/environment-report.md`), on a bed rising 1 in 29:

| Run at 5 kn | T-class | K-class |
|---|---|---|
| Ahead idle: stopped in, peak bed force, peak penetration | 8.7 m, 66 kN, 0.30 m | 9.0 m, 98 kN, 0.31 m |
| Neutral: stopped in, peak bed force, peak penetration | 6.6 m, 50 kN, 0.23 m | 6.6 m, 72 kN, 0.23 m |
| Full power on dry land for 120 s: moved | 0.18 m | 0.19 m |

A rising tide lifts the bed load off and the boat floats free.

## Contact

`ContactModel` turns the structures from `IWorldGeometry` (docs/conventions.md, contact geometry) into forces on the hull. `VesselDynamicsFactory.Create(parameters, environment, geometry, state)` passes the geometry in. The three-argument form means open water (`EmptyWorldGeometry`), and its results are bit-identical to the model without contact. Any other geometry needs the parameter file's `contact` section.

**Hull outline.** The `contact` section gives the plan view at the fender line (the sheer), in body axes from the reference point, as four polylines that join end to end:

| Polyline | Runs | T-class | K-class |
|---|---|---|---|
| `starboardDemihull`, `portDemihull` | Outboard sheer, aft to forward | Transom corner at x −12.25 m, side at ±4.0 m to x 5.0 m, then a quarter-ellipse bow shoulder | Transom corner at x −14.35 m, side at ±4.25 m to x 5.5 m, then the shoulder |
| `bowFenderLine` | Port to starboard | Flat, 4.0 m wide at x 13.76 m | Flat, 4.2 m wide at x 15.25 m |
| `sternFenderLine` | Port to starboard | x −12.25 m, ±3.7 m | x −14.35 m, ±3.95 m |

Bow to stern spans the published length overall, with the transom 0.3 m aft of the waterline's end; side to side spans the published beam. Every point is an estimate with its basis in the file. The bow's plan shape and width are crew questions.

**Each step:**

1. Query the segments within the hull's bounding radius plus a reach plus 5 m. The reach is twice the distance the fastest outline point travels in the step, plus 2 cm. The buffer and the contact model are sized when the simulation is built, for up to 4096 segments (`MaximumSegments`), so no step allocates. A query that finds more uses the first 4096 in the geometry's order, leaves the rest out and sets `SegmentQuerySaturated` (`SaturatedSegmentQueries` counts such queries since the reset).
2. If some part of the outline is in contact, or lies within the reach of a face (on either side, within the segment's length give or take the reach), the rigid body advances in ten 1 ms Runge-Kutta substeps with contact forces at every stage, and the contact state is updated after each substep. Otherwise the step is exactly the open-water step. At 6 kn the hull moves 3 cm per step, against 0.25 to 0.5 m of fender travel, so it cannot pass a face unseen.
3. The contact forces and per-segment details are recorded at the end of the step for telemetry.

**Where the hull touches.** Contact depends on how the hull got there, not only on where it is. The outline is cut into cells of at most 0.1 m, and each cell is in contact with one face at a time, or none:

- A cell comes into contact with a face only by crossing it from the water side within the segment's length. Being behind a face is not enough. So a hull clear of a structure's near face is never pushed by the far face of the same structure, however thin it is, and a hull placed overlapping a structure (at reset) is not pushed by it. `Reset` forgets all contact.
- A cell in contact stays with its face, however deep it goes, until it is back on the water side. A point deep in a thin structure is pushed back out the way it came in, never through the far face.
- A cell that slides off the end of its segment passes to the segment that starts there (end points within 1 mm) if it lies behind that one within its length, as along a face made of several segments. In an inside corner, behind both segments, it keeps its face. Past an outside corner, such as the end of a barge, it is let go: it is in open water. A structure's end face then meets the hull side as any face does.

Along each outline edge, each run of cells in contact with one face is clipped exactly to its part behind the face (and the next segment's part, or the inside corner, past the face's ends). Each part is integrated with the midpoint rule at about 0.2 m spacing, with at least one point however short, so separate patches each keep their load. Contact length is measured along the hull outline.

**Normal force** per metre of contact length, from the segment's `ContactSurface` in series with the hull's own fendering (`hullFenderStiffness`, `hullFenderDamping`, `hullFenderMaxCompression`):

```
f_n = max(0, f_el(δ) (1 + h δ̇/√(δ̇² + s₀²)) + c(δ) δ̇)
```

- δ is the total compression of both fenders and δ̇ its rate.
- f_el is the two springs in series, piecewise linear. Both are soft at first. The side that reaches its compression limit first bottoms out: the structure behind it takes the load and its stiffness rises × `bottomedStiffnessFactor` (20). Then both are bottomed.
- c combines the dampers so that they dissipate the same power when the compression splits in proportion to the compliances: c = Σ cᵢ φᵢ², with φᵢ each side's share. That is exact when both sides have the same c/k, and one damped side still dissipates when the other has no damping. A bottomed side's damping rises by √20, which keeps its damping ratio. Past each bottoming point c blends linearly into the next range's value over 1 cm (`FenderLaw.DampingBlend`). The elastic force is continuous there, so the total normal force has no jump while the hull moves either. c is a weighted mean of the three ranges' values, so never negative.
- h is `fenderHysteresis` (0.2): the rubber's rate-independent loss, with both sides lumped together. The elastic force is 1.2× while the fenders compress and 0.8× while they recover, smoothed through zero rate. It is what brings a boat held on its fender to rest. Viscous damping sized for impacts does almost nothing at the 0.05 to 0.3 rad/s at which a held boat rocks, and the hull has almost no damping at mm/s speeds. Without hysteresis a held boat still rocks at 4 to 6 mm/s after a minute. With h = 0 the results are bit-identical to the model without hysteresis: `ContactModel.UseHysteresis = false` leaves it out whatever h says, and `FenderHysteresisTests` checks every bit of state and contact against it.
- A fender never pulls (f_n ≥ 0).

**Friction** acts along the segment: f_t = −μ f_n s/√(s² + s₀²), for slip speed s and μ from the surface. It is smooth through zero slip. s₀ is 1 mm/s, raised in a substep when the friction and hysteresis the contact carries, Σ(μ f_n + h f_el), would be too stiff for an explicit 1 ms substep: s₀ ≥ Σ × 1 ms / (0.5 m_eff), with m_eff a conservative effective mass at the farthest outline point. A held hull therefore creeps at well under 1 mm/s.

The forces act at the contact points, so they turn the boat. A corner contact swings the boat toward lying along the face.

**Telemetry and details:**

- `VesselTelemetry.ContactForce` is the magnitude of the resultant contact force at the end of the step.
- `ContactLoad` gives the same load in body axes (X, Y, and N about the reference point) and world axes.
- `ContactCount` and `GetContact(i)` give each touching segment's id, normal and friction force, deepest compression, contact length, and whether a fender bottomed out. The deepest compression is that of the deepest point anywhere along the contact, found exactly (at a corner, the corner), so a fender counts as bottomed out as soon as any point passes its limit.
- `SegmentQuerySaturated` is set when the last query found more than `MaximumSegments` segments and some were left out.
- `LastForces` carries the contact forces at the start of the step with the other modules.

Contact forces do not drive the heave/roll/pitch layer: they act near the fender line, not the thrust line the pitch model assumes.

**Typical results** come from `ContactReportTests`, which writes `artifacts/core/contact-report.md`. The landing face is an estimated elastomeric barge fender: 1.0e6 N/m per m, 5e4 N·s/m per m, friction 0.3, 0.25 m. That is an estimate, not a landing survey. Landings coast in neutral, bow-on into the barge's long face.

| Case | T-class | K-class |
|---|---|---|
| 1 kn bow-on: peak force, compression, rebound | 204 kN, 51 mm, 0.51 kn | 257 kN, 62 mm, 0.54 kn |
| 3 kn bow-on: peak force, compression, rebound | 629 kN, 151 mm, 1.51 kn | 794 kN, 182 mm, 1.61 kn |
| Restitution at 1 and 3 kn, h 0.2 (h 0) | 0.51 and 0.51 (0.63 and 0.62) | 0.55 and 0.54 (0.67 and 0.66) |
| 6 kn head-on, and 30° off the normal: deepest compression | 0.29 m, 0.45 m | 0.35 m, 0.49 m |
| Bow held 60 s, one engine at the ahead idle detent, helm half over: force, speed | 8.9 kN, 0.2 mm/s | 13.7 kN, 0.3 mm/s |
| Bow held 60 s, both engines ahead idle: force | 18.1 kN | 27.9 kN |

With one engine at idle, hard-over helm over-corrects the twist with the estimated rudders: the T-class rocks on its starboard bow corner and the K-class slowly pivots off the barge. With net ahead thrust and no line, a boat side-to slides along the face and swings bow-in (the friction cone). Both are reported, not asserted.

## Heave, roll and pitch

Damped oscillators at the natural periods, driven toward quasi-static targets. They do not feed back into the horizontal dynamics.

- **Roll**: φ_eq = K / (m g GM_T). K is the heeling moment about the centre of gravity: hull lateral force at `lateralForceDepth`, rudder and propeller forces at the rudders' `forceDepth`, and wind at `lateralAreaHeight`. The boat heels outward in a turn (about 1.5 to 2° hard over at speed) and to leeward in a beam wind.
- **Pitch**: θ_eq = running trim(Fn) + u̇(h_G + shaft depth)/(g GM_L), so the bow lifts when accelerating.
- **Heave**: running sinkage(Fn).

### Sea excitation (ADR 0006)

An environment may also supply an `ISeaSurface`. Its rectangular waterplane mean elevation
is subtracted from the running sinkage target (down is positive); the mean forward slope is
added to pitch and the mean starboard slope is subtracted from roll. The existing oscillators
respond at the vessel natural periods. Neither these states nor the sea itself affect planar
forces, current, depth, grounding or contact. Calm surfaces take the original response path
without adding even zero excitations. `SeaEnvironment` is unwrapped for ordinary environment
sampling, preserving the uniform-current fast path.

`WindSea` (`wind-swell/2`, or `wind-swell-wake/3` with traffic wakes) estimates 12 deep-water
cosine components per 600 s epoch, using a 30-minute vector wind mean at fixed knots. SMB/CERC
fetch-limited height and peak period use the local upwind fetch and a depth cap reserves
variance for swell. The period estimate is `Tp = 7.54 U/g tanh(0.077 (g F/U²)^0.25)`, with
`Lp = g Tp²/(2π)`. A shared logarithmic wavelength grid derived from the epoch wind and a
10 km reference fetch spans 0.16–2 times the reference peak, floored at 3 m. At each lattice
node a PM-shaped spectral envelope with an estimated triangular JONSWAP-like peak boost
weights component variance around the local peak. The amplitudes are normalized to local Hs
and capped at individual breaking steepness H/L = 1/7; the smooth epoch crossfade is normalized
in component variance. This permits the renderer to interpolate amplitudes without varying
wave vectors or phases across space, at the cost of approximate discretization of local peaks
and no waves below the mesh resolution. Harbor wind is spatially uniform; a custom spatial
wind provider is sampled at the fixed world origin to preserve the shared wave vectors.
A separate 8 s swell term arrives from the south-east,
scaled by ocean exposure. All coefficients are estimates, not measured sea states. Amplitude
is interpolated between lattice nodes and held locally constant for the analytic waterplane
average; variations of exposure or wind across the hull itself are not integrated. The
ship uses the mean slopes, not the point slope, so short chop is strongly filtered.
The sea is zero outside the exposure lattice; it is not included in still-water depth.


## Telemetry

| Field | Source |
|---|---|
| Engine speed, shaft speed (negative astern) | Drivelines |
| Gear | Control phase: `Neutral`, `Ahead`/`Astern` when engaged, `Shifting` otherwise |
| Throttle | Governor demand after the control logic (0 idle, 1 rated) |
| Rudder angles | Steering gear (both equal) |
| Speed through water | u_r, negative going astern |
| SOG, COG | Ground velocity; COG is the heading when stopped |
| Depth under keel | depth − keel draft (`maxDraft` when present) |
| Contact force | Magnitude of the resultant of every contact load at the end of the step, fenders and bed together: the vector sum, not the sum of magnitudes (see [Contact](#contact) and [Shallow water and grounding](#shallow-water-and-grounding)) |

`VesselDynamicsSimulation` also exposes:

- `IsAground`, `KeelDraft`, `KeelDraftIsHullDraft`;
- `Grounding`, the bed under the hull at the end of the step: grounded flag, penetration, bed load, and the friction load with its magnitude (`Force`); a grounding is its own event, apart from a landing touch;
- `CurrentAlongHull`, the last samples along the hull, and `UseCurrentAlongHull`;
- `PortShiftPhase` and `StarboardShiftPhase`;
- `RudderOrder`;
- `LastForces`, the per-module force breakdown, for debug overlays, with the bed friction as `GroundingX`, `GroundingY` and `GroundingN`;
- `ContactLoad`, `ContactCount` and `GetContact(i)`, the fender contact at the end of the step (the bed is not in them);
- `SegmentQuerySaturated` and `SaturatedSegmentQueries`, when nearby structures exceeded `MaximumSegments`.

## Parameters and calibration

The sections of `vessels/*.json`:

| Section | Holds |
|---|---|
| `massProperties` | Yaw radius of gyration, centre of gravity |
| `hull` | Resistance, added masses, derivatives |
| `propellers` | P/D, area ratio, wake, thrust deduction, prop walk, shaft inertia, slipstream factors |
| `engines` | Idle speed, torque curve, inertia, friction, governor, turbo |
| `transmission` | Gear efficiency, clutch capacity and timings |
| `controls` | Lever bands, dwell and pause, interlock, steering mode, hard over, rate |
| `rudders` | Area, aspect ratio, position, stall, MMG interaction coefficients |
| `windage` | Areas, coefficients, centre |
| `shallowWater` | Correction coefficients |
| `motionResponse` | Metacentric heights, periods, damping, running attitude |
| `contact` | Hull outline at the fender line, hull fender stiffness, damping and compression limit, bottomed stiffness factor, fender hysteresis |

Estimated values were also added to existing contract fields where the contract already has a home for them:

- `particulars.displacement`, for both classes;
- `machinery.gearRatio` and `machinery.propellerDiameter`, for the K-class;
- `performance.maxSpeed`, for the T-class, as the assumed 26 kn anchor.

Every number has `value`, an SI `unit`, a `source` (free-text basis for estimates) and `confidence`. Values that crew could confirm have a note starting "Ask crew".

Calibration knobs, roughly in order of influence:

| Observation | Parameters |
|---|---|
| Speed against rpm, AIS speed-power | `hull.residuaryResistanceScale`, `propellers.pitchRatio`, `engines.torqueCurve` |
| Acceleration and stopping (AIS) | `particulars.displacement`, `engines.turbochargerTimeConstant`, `hull.asternResistanceFactor` |
| Turning circles from AIS tracks | `hull.derivativeNr`, `hull.derivativeYv`, `hull.crossFlowDragCoefficient`, `rudders.area` |
| Lever and shift timing (crew) | `controls.*`, `transmission.clutchFillTime` |
| Twisting rate and walk with split engines | `propellers.reversedFlowLiftFactor`, `propellers.asternThrustDeduction`, `hull.crossFlowDragCoefficient` |
| Speed in shallow stretches (AIS against charted depth) | `shallowWater.criticalSpeedAmplitude` |
| Bounce and holding at landings (crew) | `contact.fenderHysteresis`, `contact.hullFender*`, and the landing's `ContactSurface` |

If `pitchRatio`, `expandedAreaRatio` or the blade count changes, the four-quadrant curves refit automatically at construction.

## Results and plausibility bands

`StandardManeuverTests` runs the standard manoeuvres in calm deep water and writes `artifacts/core/dynamics-report.md`. Standard approach: steady straight running at service speed, reached from rest. On 2026-10-26 the crew approved a 4.5 LWL tactical-diameter target within the reported approximately 3–5 boat lengths, at 20° rudder and equal ahead levers. T-class is effective calibration to that crew evidence (project crew reviewer); K-class remains estimated by analogy, not K-class trial data.

The selected blend triples effective rudder area (T 0.4 → 1.2 m²; K 0.5 → 1.5 m²), divides slipstream span fraction by three (0.9 → 0.3), and fits yaw derivative Nr to the 4.5 L target with the existing `ManeuverRunner`, rounding Nr to eight decimal places. T Nr changes from the original Clarke/d769106 -0.09 to -0.04886162 (0.542907×); K changes from -0.081 to -0.04929324 (0.608558×). Nv stays -0.187 / -0.157 and all other hull/rudder coefficients remain unchanged. Area and span are effective coefficients, not measured geometry. Their product preserves the old zero-advance wash-force law at the same physical rudder angle; free-stream forces and linear damping still change, so low-speed trajectories are not claimed identical.

The table compares d769106's 35° stop with the final 20° parameters. One-engine holds and the steady-fender fixture preserve the original physical ±17.5° order by moving normalized helm from ±0.5 to ±0.875. Their assertions remain unchanged. The crew approved two limit changes. In the seed-11 random-fender test, crew decision 2026-10-26 permits a hard oblique re-hit to bottom a fender, bounded at 10 cm beyond full compression (≤0.455 m); finite states and >6000 contact steps remain required. In `FromRestNextToAStation_TheBoatIsCarriedTowardThatStationsCurrent`, the 600 s upper bound changes from 1.01 to 1.03 times the station current, retaining the 300 s >150 s and final >0.75 assertions. The calibrated yaw damping enlarges a transient overshoot: T peaks at 1.027318 m/s and K at 1.016448 m/s in the 1 m/s station fixture. This is a crew-approved tolerance, not proof of real-vessel drift fidelity. All other maneuver limits below are unchanged. The 20/20 overshoots have no existing numerical acceptance band and are reported as measurements.

| Metric | T d769106 (35°) | T final (20°) | K d769106 (35°) | K final (20°) |
|---|---|---|---|---|
| Advance / transfer / tactical diameter L | 4.896230 / 2.758125 / 5.749334 | 3.482262 / 2.133986 / 4.500000 | 4.348862 / 2.407961 / 5.144396 | 3.339852 / 2.085434 / 4.500000 |
| Time to 180° s | 24.610000 | 17.520000 | 25.600000 | 20.460000 |
| 10/10 overshoots ° | 5.265762 / 5.482239 | 9.223813 / 9.466643 | 5.122237 / 5.389091 | 7.636959 / 7.809967 |
| 20/20 overshoots ° (reported) | 15.202679 / 15.237883 | 26.660932 / 25.438014 | 14.468000 / 14.626539 | 22.100822 / 21.436746 |
| Crash stop m / s | 88.936765 / 16.020000 | 88.936765 / 16.020000 | 95.624280 / 17.130000 | 95.624280 / 17.130000 |
| Port engine hold SOG m/s | 0.000150373885544 | 0.000264941543497 | 0.000271330619514 | 1.3854087094e-05 |
| Port engine hold force N / 10-s drift m | 8894.865007 / 0.00217837399432 | 8894.285577 / 0.000602116435989 | 13675.740053 / 0.00923160998419 | 13674.500330 / 0.00740640264518 |
| Starboard engine hold SOG m/s | 0.000150373885458 | 0.000264941543417 | 0.000271330619506 | 1.38540870722e-05 |
| Starboard engine hold force N / 10-s drift m | 8894.865007 / 0.00217837399495 | 8894.285577 / 0.000602116436523 | 13675.740053 / 0.00923160998374 | 13674.500330 / 0.00740640264555 |
| Both engines crew hold SOG m/s | 2.69167879938e-15 | 2.69167363574e-15 | 3.30787626687e-15 | 3.30787505204e-15 |
| Both engines crew hold force N / 10-s drift m | 18126.389605 / 2.95240823352e-18 | 18126.389605 / 3.57376983361e-18 | 27888.081120 / 2.24449609587e-19 | 27888.081120 / 3.14022970737e-19 |
| Steady fender maximum force jump N / limit N | 0.020372 / 0.888968 | 0.014091 / 0.889117 | 0.023211 / 1.367437 | 0.015934 / 1.367351 |
| Idle pivot yaw °/s / walk m/s | 2.378070 / 1.215137 | 2.144999 / 1.319812 | 2.252891 / 1.340445 | 1.893906 / 1.453233 |
| Split engines +0.15/-0.15, -0.15/+0.15, +0.3/-0.3 yaw rad/s | 0.042968 / -0.042968 / 0.053596 | 0.038881 / -0.038881 / 0.048363 | 0.040685 / -0.040685 / 0.050790 | 0.034454 / -0.034454 / 0.042774 |
| 15 m/s westerly, 120 s drift north / east m | -10.776983 / 100.629042 | -8.782468 / 100.246634 | -12.380916 / 109.810106 | -10.503351 / 109.510768 |
| Random fender max compression m / contact steps | 0.279024430 / 14589 | 0.357316553 / 13757 | 0.306563675 / 14450 | 0.401364093 / 13934 |
| Stability determinant s⁻² | 0.946184 | 1.230969 | 0.617361 | 0.940834 |
| Normalized determinant / trace² | 0.178735 | 0.239187 | 0.168202 | 0.218156 |
| Stability trace / largest real eigenvalue s⁻¹ | -2.300821 / -0.536195 | -2.268586 / -0.898388 | -1.915817 / -0.409978 | -2.076695 / -0.667764 |
| Current advection SOG at 150 / 300 / 450 / 600 s, m/s | 0.977209 / 1.001968 / 1.004302 / 1.001550 | 1.010170 / 1.027251 / 1.024392 / 1.017959 | 0.952628 / 0.988022 / 0.995013 / 0.994885 | 0.985973 / 1.014202 / 1.016104 / 1.012319 |
| Current advection peak SOG m/s @ s | 1.004418706 @ 418.06 | 1.027318254 @ 315.80 | 0.995485088 @ 515.85 | 1.016447727 @ 400.57 |

The stability probe perturbs the private sway/yaw integration state by 1e-5 at settled service speed. Both determinants remain positive with margin, both traces negative, and the largest real eigenvalues negative; the invalid initial public-snapshot probe was discarded. Exact measurements and commands are in `artifacts/crew-fixes/calibration/final/`. The full-speed table, including 26.0 / 30.0 kn maximum speeds, is in the standard dynamics report.

History: area-only, large-area/span, and hull-only candidates were rejected after their low-speed regressions; none of those coefficients is shipped.

**T-class maximum speed.** Only a 25 kn running speed is published. The model takes 25 kn at about 90% of rated power, with power rising as speed to the 2.7 power above the hump. That gives 26.0 kn at full power, and the resistance scale is set to reach it. The deep-draft Rockaway variant makes 27 kn on 1380 hp, so a River-class boat on 803 bhp stays below that.

Bands. No public full-scale trials of comparable 25 to 35 m twin-screw catamarans were found. The bands are therefore built from:

- the IMO manoeuvring standards for conventional ships (MSC.137(76): advance ≤ 4.5 L, tactical diameter ≤ 5 L, 10/10 first overshoot ≤ 10° and second ≤ 25° for L/V < 10 s, stopping track reach ≤ 15 L);
- the Delft 372 catamaran results of Duman and Bal (2022), at 20° rudder and Fn 0.37: advance 3.2 L, tactical diameter 2.7 to 3.0 L, speed loss 27 to 36%, 20/20 overshoots up to 72°;
- first-principles bounds.

The IMO limits are widened where small fast craft differ: at 25 kn the 5 s hard-over execution covers about 2.5 L, against about 1 L for the ships the criteria were written for. All bands are provisional until calibration.

| Manoeuvre | Band | Basis |
|---|---|---|
| Advance | 2.0 to 6.0 L | IMO 4.5 L plus about 1.5 L for steering execution; Delft 372 3.2 L at 20° |
| Tactical diameter | 2.0 to 7.0 L | IMO 5 L widened for directionally stable twin hulls at high Fn; below 2 L at 70% speed the lateral acceleration would exceed about 0.4 g |
| Transfer | 0.8 to 3.5 L | About half the tactical diameter |
| Time to 180° | 10 to 45 s | Execution plus half a circle of 2 to 7 L at the reduced turning speed |
| Speed loss in the steady turn | 15% to 45% | Delft 372 27% to 36% |
| Heel in the turn | 0.2° to 6°, outward | Displacement catamaran with GM_T about 10 m |
| 10/10 first / second overshoot | 1° to 15° / 1° to 25° | IMO 10° / 25°; zero would mean no yaw inertia; catamarans can overshoot more (Delft 372) |
| Crash stop head reach | 1.5 to 10 L | IMO 15 L for ships; fast catamarans stop much shorter (R/W ≈ 0.1 at speed, about 1 m/s² from the hull alone); 0.3 g average gives about 1.2 L |
| Crash stop time | 10 to 60 s | Same reasoning |
| Idle-split pivot | 1 to 8 °/s, walk below 2 m/s | Thrust moment at the propeller separation against cross-flow yaw damping (C_D 0.3 to 1.2); fixed-pitch astern thrust 0.6 to 0.75 of ahead leaves a forward walk |
| Rest to service speed | 10 to 90 s | Power-to-weight 22 to 25 kW/t; kinetic energy over usable power gives about 8 s as an absolute floor |

## Known limitations

- **Contact.**
  - Plan view only: contact does not heave, heel or trim the boat, and fender height is not modelled.
  - Structures are fixed: a floating barge does not move on its piles, and there are no lines or springs.
  - Contact starts only where the outline crosses a face from its water side. A hull placed overlapping a structure is not pushed by it. Where a segment ends with no segment starting there (an open end), a hull sliding in from beyond it is not pushed either. Faces of one structure must share end points (within 1 mm) for a hull to slide from one onto the next.
  - Each 0.1 m cell of the outline touches one face at a time. In a corner, a cell that crosses two faces at once takes the one more of it crossed, so up to one cell's worth of contact is approximate there.
  - At most 4096 segments within the query radius are used; past that some are left out, flagged by `SegmentQuerySaturated`.
  - Hysteresis lumps the hull and landing rubber together; landing faces carry no surface values from the data pipeline yet.
  - No hull-to-hull contact.
- **Grounding.**
  - The bed is sampled at the reference point only: a shoal under the bow or the stern alone does not ground the boat, and the keel is taken as flat at `maxDraft` over its whole length.
  - The bed's slope does not push the boat back down it, the bed does not heave, heel or trim it (beyond the pitch from deceleration), and the soil does not give: the bed is rigid with one friction coefficient.
  - Held hard aground under power, the boat creeps at up to about 1 cm/s, the price of the regularised friction at a 1 ms substep.
- **Out of scope.** Waves and wakes do not exert planar forces; other vessels, bank or channel effects are not modelled here.
- **Slow hulls' wakes.** A vessel under about 5 knots (2.7 m/s) makes no wake, and none from 2.7 to 3.5 m/s has full weight: `KelvinWake` carries no wave shorter than three texels of the drawn wake target (`KelvinWake.DrawnTexel`, 1.5625 m, so 4.69 m), at full weight from five (7.81 m), so the wake the boat feels is the one drawn within 5 cm (ADR 0006). A transverse wave is 2πU²/g long. Its soft edge outside the cusp is at least four texels wide, and the systems' weights are rounded over ±10% of the cusp angle, for the same reason.
- **Cavitation.** No cavitation or ventilation: the open-water curves hold at any blade loading, so thrust breakdown at high loading (full power at low speed, crash stops) is not represented.
- **Current.**
  - It is sampled along the centreline only: a current that differs across the beam (between the demihulls) has no effect of its own.
  - No added-mass force from spatial gradients: when the reference point moves through the water across a current gradient, its velocity over the ground follows the new current at once instead of through the hull's inertia. The fields the packs give change over hundreds of metres, so this is small; a sharp eddy line would show it.
  - The current and its differences along the hull are held for the step, as the rest of the environment is.
- **Coefficients are estimates.**
  - Hull: from monohull regressions with an interaction factor; no captive or CFD data for these hulls.
  - Propellers: the B-series stands in for the actual Michigan Wheel designs.
  - Engine: the torque curve is typical, not digitised from the Baudouin datasheet.
- **Load case.** One loading condition (the estimated operating displacement); passenger load does not change mass or draft.
- **Wind.** Uniform at 10 m height: no gusts, height profile or shielding by structures.
- **Water and air.** Density (1020 kg/m³, brackish harbour water), viscosity and air density are constants until `IEnvironment` provides them.
- **Depth under keel.** Ignores dynamic sinkage and trim, as the contract defines it.
- **Heave, roll and pitch.** Decoupled from the horizontal model.
- **Low-speed handling.** Idle-in-gear speed, astern speed and the walk in an idle split are sensitive to estimated low-speed resistance and astern thrust. They are the first things to check against crew figures.
- **Control model.** The anti-stall clutch modulation and the shift timings are assumptions about the control system.

## References

- Bernitsas, M.M., Ray, D. and Kinley, P. (1981). KT, KQ and efficiency curves for the Wageningen B-series propellers. University of Michigan, Report 237. Coefficients as distributed in Fossen's Marine Systems Simulator (`wageningen.m`).
- Clarke, D., Gedling, P. and Hine, G. (1983). The application of manoeuvring criteria in hull design using linear theory. Trans. RINA 125.
- DNV (2010). DNV-RP-C205, Environmental conditions and environmental loads (added-mass coefficients).
- Duman, S. and Bal, S. (2022). Turn and zigzag manoeuvres of Delft catamaran 372 using CFD-based system simulation method. Ocean Engineering 264, 112265.
- Fossen, T.I. (2011). Handbook of Marine Craft Hydrodynamics and Motion Control. Wiley.
- Häusler, A.J., Saccon, A., Hauser, J., Pascoal, A.M. and Aguiar, A.P. (2013). Four-quadrant propeller modeling: a low-order harmonic approximation. IFAC CAMS.
- Hoerner, S.F. (1965). Fluid-Dynamic Drag.
- IMO (2002). Resolution MSC.137(76), Standards for ship manoeuvrability.
- Insel, M. and Molland, A.F. (1992). An investigation into the resistance components of high speed displacement catamarans. Trans. RINA 134.
- ISO 15016:2015 and ITTC 7.5-04-01-01.1, speed/power trials: wind resistance correction.
- ITTC 7.5-04-02-01, Full scale manoeuvring trials.
- Kijima, K., Nakiri, Y., Tsutsui, Y. and Matsunaga, M. (1990). Prediction method of ship manoeuvrability in deep and shallow waters. MARSIM & ICSM 90.
- Lackenby, H. (1963). The effect of shallow water on ship speed. The Shipbuilder and Marine Engine-Builder 70.
- Molland, A.F., Wellicome, J.F. and Couser, P.R. (1994). Resistance experiments on a systematic series of high speed displacement catamaran forms. Ship Science Report 71, University of Southampton.
- Oosterveld, M.W.C. and van Oossanen, P. (1975). Further computer-analyzed data of the Wageningen B-screw series. International Shipbuilding Progress 22.
- SOLAS Regulation II-1/29, steering gear.
- Yasukawa, H. and Yoshimura, Y. (2015). Introduction of MMG standard method for ship maneuvering predictions. J. Marine Science and Technology 20, 37–52.
