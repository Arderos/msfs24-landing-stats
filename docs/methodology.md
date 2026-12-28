# Measurement methodology

This document defines what MSFS Landing Stats measures, how each displayed value
is calculated, and why the application deliberately does not report a single
unqualified "landing FPM" number.

## 1. The measurement problem

A landing has several vertical rates that answer different questions:

1. **Aircraft vertical rate** — how fast the aircraft reference point is moving
   vertically in the simulator's world coordinate system.
2. **Surface closure rate** — how fast the clearance between the aircraft and the
   contacted surface is closing along the surface normal.
3. **Indicated vertical speed (VSI)** — the simulator's filtered cockpit-style
   vertical-speed indication.

They are not interchangeable. A runway surface can rise or fall under a moving
aircraft, the local collision normal need not be exactly vertical, the contact
point is displaced from the aircraft reference point, and VSI can lag a rapidly
changing flare. The same touchdown can therefore legitimately produce different
numbers for all three.

The application keeps the raw surface latch as the simulator-reported headline,
shows aircraft vertical rate as the independent pilot-motion metric, and keeps
VSI as a diagnostic trace. The reconstructed closure is explanatory detail; it
does not become a fourth competing headline number.

The names used by the analyzer are easy to confuse, so the short version is:

| Value | Meaning | Source |
| --- | --- | --- |
| `InertialVerticalFpm` | aircraft-reference descent rate at contact; the primary pilot metric | fitted `VELOCITY WORLD Y` |
| `LatchedNormalFpm` | surface-normal touchdown value published by MSFS | `PLANE TOUCHDOWN NORMAL VELOCITY` |
| `UnresolvedSurfaceDeltaFpm` | remainder of the original, terrain-only comparison | latch minus the primary rate and legacy terrain fit |
| `ReconstructedClosureFpm` | independent model of surface-relative closure, identified by model version | inertial, terrain, timing, rotation, and telemetry-derived geometry |
| `ClosureReconstructionResidualFpm` | what remains after the new reconstruction | latch minus reconstructed closure |

The raw MSFS latch and the reconstructed value are deliberately kept separate.
The reconstruction is an explanation and a cross-check; it never replaces or
silently rewrites the value published by the simulator.

## 2. Capture window and timing

The recorder uses SimConnect and captures full telemetry at
`SIMCONNECT_PERIOD_SIM_FRAME` near the ground. A small guard definition remains
active throughout the flight; the full definition is enabled below 3,000 ft AGL
and disabled above 3,500 ft AGL. This hysteresis avoids repeatedly switching at
one threshold and removes the full telemetry cost during cruise.

A landing episode begins at the descending 500 ft AGL gate and ends after 15
seconds of rollout. A bounded pre-roll ensures the episode includes the samples
immediately preceding the gate crossing. Pre-roll age uses the recorder's
monotonic receipt clock, not simulation time, because the
simulation clock can freeze in a pause or jump during loading. A separate 4,096-
sample ceiling bounds memory even if the incoming clock or frame rate is malformed.

A rejected ground-flag transition can start an automatic diagnostic capture only
when the bounded pre-roll contains an active airborne sample from the same flight
segment. Ground chatter during loading or with physics disabled does not start a
capture, including when SDK lifecycle state reports Running. An existing approach
capture still retains interrupted-flight evidence. Confirmed contacts and the
approach gate remain unchanged; enabling physics while already on the ground is
not airborne evidence. Ignored transitions do not clear pre-roll or disarm the
recorder, so the next real approach or contact can start normally.

Simulator telemetry is treated as an **unevenly timed series**. Frame intervals
can change during a landing, and duplicate messages can share the same simulation
time. All fits and windows use simulation timestamps rather than sample indexes.
Before analysis, duplicate timestamps within the same ground/air, physics and
source-control state are collapsed by keeping the last message. This retains same-frame updates
such as a touchdown latch that changes in a later message for the same simulation
instant, while preserving grounded position changes and discrete contact, freeze, release and unavailable-source
boundaries. The recorder uses the same rule when coalescing deliveries. Paused
numeric updates remain bounded while source-control transitions are retained.
The public analyzer applies this rule before segmenting the timeline, so direct
analysis of raw deliveries and analysis of stored frames use the same numeric
observations for both contact eligibility and measurements.

## 3. Contact detection and bounces

A contact candidate is an air-to-ground transition of `SIM ON GROUND` after at
least one airborne sample. After an accepted contact, observed ground frames
keep the landing open for grouping purposes. A further contact within ten seconds
of the last supported ground frame continues that landing, even when the rollout
spans several recording files. After a longer airborne interval or a break in
flight continuity the next accepted contact starts a new landing. The recorder
still delivers each capture after its usual 15-second post-contact window.
When that window ends in flight, the bounded pre-roll keeps the airborne tail
of the same segment. A contact in the first frame of the next capture can use
that history without counting a previous ground transition twice.

After an explicit back-on-track recovery, the recorder requires a continuous
325 ms interval of active motion in one ground state, airborne or grounded.
A gap above 150 ms breaks that interval. A shorter initial settling transition
is retained for diagnostics. Once established, this evidence remains valid
through a sparse touchdown or a short subsequent bounce. Ordinary flight
starts have no such requirement.

The detector keeps physical contacts and their measurement boundaries in the
recording. Statistics exclude a terminal sequence of recontacts only when at
least ten seconds of continuous support precede liftoff, vertical velocity is
positive throughout the intervening unloads and recontacts, and at least ten
seconds of flight follow. Both altitude and height above ground must increase
over liftoff and over the following flight. Missing motion, a gap above 150 ms
or a descent during the contact sequence keeps those contacts eligible.

Fresh source observations of freeze, slew or active SDK replay normally interrupt
contact eligibility. The ToLiss A340-600 flight model moves the aircraft with
all three simulator axes frozen. For that aircraft, a fresh full freeze with a
finite pose and no slew is compatible with live flight. Partial freezes, SDK
replay and the independent kinematic replay check still apply. The original
freeze flags remain in the capture.

After an interruption, two distinct airborne observations
must establish an interval entirely in freshly released physics before a ground
transition can be accepted. Both endpoints must belong to the same source and
flight segment, with increasing frame and analysis time. There is no minimum
airspeed, groundspeed, height or interval duration. Unknown or stale source data
cannot release a known interruption; recordings without such evidence retain the
ordinary contact rule. The guard survives pauses, segment boundaries and recorder
recovery. Rejected transitions can remain available as diagnostic captures.

A grounded pose change during an SDK-confirmed pause starts a new motion history.
The first resumed airborne point cannot by itself establish a landing; a second
distinct active airborne observation establishes an interval after the change.
A teleport followed by a new approach can therefore be recorded without first
returning to the ground. An unchanged pause preserves existing approach and bounce
evidence. There are no minimum speed, altitude or elapsed-time gates for this rule.
A resumed ground interval also establishes a new departure origin, so a previous
pause cannot suppress a later short bounce after ground motion has resumed.
Pre-roll retains both endpoints of each paused source state without letting a long
pause evict the active history. Older archives which omitted pause rows use their
raw/analysis clock offset and, when present, source observations inside the pause.
The same rule applies in live recording, stored analysis and recorder recovery.
Frozen deliveries with no ground-state change leave the pause open. The
recorder logs the clock adjustment once when time advances. A zero-time
ground-state transition still creates a physics boundary.

Grounded position history also validates the departure that arms a contact, even
when no freeze or slew observation is available. Given two distinct grounded
observations, the analyzer compares a new displacement with the preceding
interval's unexplained position change, measured speed and acceleration, and the
existing channel-alignment allowance. A displacement beyond that combined support
cannot establish a physical departure. This local check leaves the general 50 m
flight-replacement uncertainty margin unchanged.
When a later delivery corrects velocity or acceleration at the same simulation
instant, the guard reevaluates the grounded position or first airborne frame
against its original preceding grounded interval. Revisions can both establish
and remove support for departure. Distinct grounded positions and source-control
boundaries remain separate evidence. Recorder checkpoints retain the interval
needed to apply a numeric correction after recovery.

The same guard also checks accumulated motion from a grounded origin through its
first airborne interval. Its history bound includes both cadence-rounded motion
windows, their channel-alignment support and adjacent publication brackets, plus
the current unfinished frame. With the accepted 250 ms maximum frame gap this
requires 3.5 seconds and the preceding frame bracket, bounded by 4096 distinct
timestamps. The same bound applies to restored checkpoints. Before recording starts, the
recorder further restricts this evidence to its retained pre-roll. Repeated
deliveries of one timestamp therefore have the same effect before and after
numeric coalescing, and discarded pre-roll cannot supply missing evidence.
A completed 500 ms interval is evaluated with the existing +/-250 ms channel
alignment support and adjacent observed frame brackets at its endpoints. Its
displacement is compared with the integrated observed speed envelope. Full
orientation changes are compared with the integral of body angular-speed
magnitude, including each observed suffix of the interval: earlier movement
cannot supply an allowance for a later unsupported pose change. The preceding
grounded interval's observed path supplies local uncertainty, including jitter
that cancels between its endpoints. Linear comparisons also retain the same
pose-comparison resolution used by source observations: 0.001 ft in altitude
and 0.00000001 degrees in each horizontal coordinate. The horizontal distance
allowance bounds their combined equatorial diagonal. Floating-point roundoff
is an additional allowance; a quiet baseline cannot reduce measurement
uncertainty to arithmetic precision. These are comparison tolerances, not a
claim about absolute simulator measurement accuracy. Angular integration also includes the
half-step area of observed rate changes, preserving uncertainty around a physical
collision impulse between deliveries.

Unknown position/velocity reference-point offsets can cause real displacement
during rotation. Cumulative linear checks therefore require a stable observed
pose; the angular check is independent of that offset and supports arbitrary
bank and heading wrap. Missing channels disable their corresponding check.
This history is measurement support, not a minimum flight duration or speed.
Only completed timestamps are evaluated, so later same-time velocity updates
produce the same decision during recording and stored analysis. Recorder
checkpoints preserve the accumulated history; older checkpoints remain readable.
Grounded cumulative evidence remains provisional until an airborne departure;
it does not truncate measurements of an already accepted contact on its own.
Evidence discarded from the bounded history cannot reject a later departure.
New stable grounded observations replace provisional evidence. Unresolved
ground noise never establishes that evidence or a rejected airborne run.

If such a replacement starts an airborne run, subsequent airborne flags from
settling cannot re-arm contact detection. Its ground endpoint remains diagnostic;
a later physical departure can establish a new contact. An abrupt replacement still
marked grounded requires another grounded interval before its following departure
is trusted. Missing channels do not establish replacement evidence, and a capture
that starts airborne retains the ordinary contact rule. The same state machine
runs during recording and offline analysis, and its grounded history and rejected
airborne run survive recorder recovery. Raw telemetry remains unchanged.
The unsupported departure and its settling frames also end measurement support
for an earlier accepted contact, so their compression, touchdown latch and G-load
cannot alter that contact's result.

Source-controlled frames also end compression, velocity, geometry, latch, G-load
and impact measurement support. This preserves earlier accepted contacts without
using frozen or subsequently resumed measurements to complete their windows.
These are analysis boundaries; recorded telemetry is preserved.

Every contact is analyzed and stored. A bounce does not overwrite the first
impact with the final gentle touchdown, and later-contact data cannot leak into
the first contact's G-load or latch windows. All post-contact windows end strictly
before the timestamp of the next contact in the same episode.

The history is displayed newest-first, including contacts within one bounced
landing. This is a presentation rule only; the stored contact number preserves
the physical sequence.

## 4. Estimating the contact time

`SIM ON GROUND` is sampled at frame boundaries, while the physical contact occurs
inside a physics interval. Calling the first ground frame the exact impact time
would introduce a frame-sized timing error.

When contact-point compression is available, the analyzer estimates the zero-
compression crossing for every newly compressed point from the first two usable
ground samples. Estimates outside the interval between the last airborne sample
and first ground sample are rejected. The median of the valid estimates is used
as the contact time, and their spread is retained as a quality diagnostic.

If compression cannot produce a reliable estimate, the last airborne timestamp
is used and the contact-time source is recorded explicitly. A short airborne
phase can separately force the primary-rate estimator to use its last-sample
fallback, or leave the experimental reconstruction without enough fit points; it
does not retroactively change a valid compression-derived contact time.

## 5. Aircraft vertical rate

The aircraft-rate metric uses `VELOCITY WORLD Y`, the aircraft's vertical
velocity in the simulator world frame. Internally the analyzer uses a descent-
positive convention:

```text
aircraft_rate_fpm = -60 × VELOCITY_WORLD_Y_fps
```

For the last approximately 0.20 seconds of a continuous airborne phase, the
analyzer estimates velocity at the contact time from the actual timestamps and
airborne velocity observations. It intentionally does **not**
interpolate through the first ground sample: that sample can already include
deceleration from the landing-gear impact, which did not exist before contact.

The extrapolation is used only when the contact time came from compression and
the selected fit window itself contains at least 0.15 seconds of finite, ordered,
active airborne observations from the same segment. Older samples outside that
window do not provide fit support. The forecast horizon cannot exceed the
observed fit duration.

The linear model must also predict at least as well as a constant-velocity model
both at the requested contact time, using residual variance and prediction
leverage, and under leave-one-out validation of its observed samples. This rejects
poorly supported trends and endpoint spikes without clipping FPM or forbidding a
real climb. These are model-admission checks, not calibrated physical confidence
intervals. If any check fails, the raw last-airborne `VELOCITY WORLD Y` value is
used and the UI marks it as a fallback.

After these admission checks pass, the analyzer selects between the last observed
velocity, a linear fit, and a quadratic fit. It compares their mean absolute errors
when predicting already observed points: each prediction uses only the earlier
points within the current 0.20-second window. All three models are evaluated on
the same targets, with at least four preceding observations spanning 0.15 seconds
and a prediction horizon no longer than that observed span. No older history or
post-contact sample participates in this comparison.

The model with the smallest error is applied to the estimated contact time.
Numerical ties prefer the last observation, then the linear fit. If the window
contains no comparable validation targets, the admitted linear fit is retained.
Selecting the last observation marks the result as a raw last-airborne measurement;
selecting either fitted model marks it as extrapolated. The decision journal
records which model supplied the result. The 0.20-second window and all admission
checks above apply unchanged.

The dashboard presents signed motion in the conventional graph form: climb is
positive and descent is negative. Thus an internal descent-positive value of
`165 fpm` is displayed as `-165 fpm`.

## 6. Surface closure rate

MSFS exposes `PLANE TOUCHDOWN NORMAL VELOCITY`, a value latched at touchdown. The
analyzer converts its magnitude to feet per minute:

```text
surface_closure_fpm = abs(60 × PLANE_TOUCHDOWN_NORMAL_VELOCITY_fps)
```

The latch can update on the first ground frame or on a following frame, and its
old value can survive a flight reload or airport change. The analyzer therefore
does not trust the first value it sees. It searches for a change relative to the
last airborne value, beginning with the contact frame and ending at the earlier
of two seconds after contact or the next contact in the episode.

In the captured corpus the event was triggered by the first gear contact that
established the on-ground state, while the changed value was normally visible on
that published simulation time or the following frame. A later wheel or nose-
gear contact did not replace it unless a new airborne phase created a new contact
episode. This describes observed SimVar behavior, not a guarantee about the
simulator's undocumented internal contact solver.

If no attributable update is detected, surface closure and every value derived
from it are stored as unavailable. The independent terrain measurement remains
valid. This prevents a stale latch from being presented as the result of the
current landing.

On the vertical-rate chart, the closure value is shown by both a horizontal
dashed line and a matching vertical dashed contact marker. Together they mean
"this surface-relative value belongs to this contact"; they are not a time series
of constant aircraft velocity.

## 7. From the legacy `unresolved` value to reconstructed closure

There are two different residuals in current records. They must not be read as
the same quantity.

### 7.1 The original terrain-only remainder

The first implementation compared the contact-time aircraft rate with the raw
surface latch and explained only the approach-side terrain trend:

```text
surface_delta = LatchedNormalFpm - InertialVerticalFpm
legacy_terrain = 60 d(GROUND_ALTITUDE)/dt
UnresolvedSurfaceDeltaFpm = surface_delta - legacy_terrain
```

`GROUND ALTITUDE` is fitted against time over the final approximately 0.20
seconds of airborne motion. This is equivalent to local terrain slope multiplied
by groundspeed, but it does not assume that the whole runway is planar. An
isolated ground-altitude sample more than five feet from its local median is
replaced by a time-interpolated value before fitting.

This `UnresolvedSurfaceDeltaFpm` field is retained for compatibility and for
diagnosing the older two-term model. It mixes effective latch timing, flare
acceleration, rotation, geometry, and sampling error. It is **not** the error of
the newer reconstruction, and it is no longer interpreted as an unknown physical
force.

### 7.2 Longitudinal reconstruction (v1)

The longitudinal reconstruction asks a different question: can the telemetry independently
reproduce the number that MSFS latched? It does not start with the legacy
aircraft-rate estimate. Instead, let `t_c` be the compression-derived contact
time, or the last airborne timestamp when compression timing is unavailable.
This remains the supplied-geometry path and the fallback when the preferred
observed-contact model in section 7.3.1 cannot establish a validated estimate.
For each of the following signals the analyzer fits a separate quadratic in
actual simulation time over the last 250 ms of the continuous airborne phase:

- `VELOCITY WORLD Y`, written `VY` below;
- `GROUND ALTITUDE`, written `G`;
- raw body-X angular velocity, written `q`;
- pitch angle `theta` and bank angle `phi`.

When the main wheel flag and compression first appear one physics frame
before the global ground flag, the longitudinal model can use the earlier
load transition. The previous frame must be unloaded, the same wheel must
remain loaded through the global transition and pass the sustained-contact
check, and no nose load may be present. Both intervals must advance by at
most 150 ms within one physical segment. The fit ends at the unloaded frame.
Only the closure model uses this earlier contact bracket. The reported
touchdown, inertial estimate, latch and impact windows keep their original
timing.

At least five distinct pre-contact timestamps are required. Three points make a
quadratic algebraically solvable, but three or four simulator frames provide no
useful protection against quantization or a single irregular frame. The model
therefore becomes unavailable instead of reporting a confident extrapolation at
low sample density. The effective time must also lie between the earliest and
latest fit samples; five densely packed frames that do not reach 75 ms before
contact are not enough. Every polynomial is evaluated at the same frozen
effective time:

```text
t_* = t_c - 0.075 seconds
```

Using a descent-positive convention, the three reconstructed components are:

```text
inertial_* = -60 VY(t_*)
terrain_*  =  60 dG/dt(t_*)
pitch_*    =  60 q(t_*) L cos(theta(t_*)) cos(phi(t_*))

ReconstructedClosureFpm = inertial_* + terrain_* + pitch_*
ClosureReconstructionResidualFpm = LatchedNormalFpm
                                           - ReconstructedClosureFpm
```

All velocities are in feet per second before multiplication by 60, angular rate
is in radians per second, and the signed longitudinal arm `L` is in feet. A main
gear behind the velocity reference has negative `L`. The simulator's raw body-X
rate is negative during the nose-up motion seen in the corpus, so nose-up motion
and an aft main gear produce a positive closure contribution without an extra
sign inversion.

The `-75 ms` value is an **effective sampling time** inferred from the captured
input/output relationship. It says that the published latch behaves most like
the state reconstructed 75 ms before `t_c`; it does not move the physical contact
backward and is not a claim about an undocumented Asobo physics substep. The
offset, window, polynomial order, terms, and signs are fixed for every contact.
The analyzer never scans alternatives against the current landing's latch.

Calibration and reconstruction share one implementation of the rigid-body
projection onto world vertical. Model v1 deliberately evaluates its pitch term
with `omega_y = 0`, preserving the validated equation above. The omitted
`omega_y cos(theta) sin(phi)` yaw-by-bank contribution can be of order 1--2 fpm on a
banked de-crab, but adding it would define a new model version and requires a
new out-of-sample validation rather than a silent refactor.

The terrain fit uses approach-side samples only. A clipped five-sample median
detector covers the ends of short captures as well as their interior; isolated or
adjacent altitude spikes are replaced from the nearest valid time neighbors before
the quadratic is fitted. A centered fit including rollout
samples fixed one large error in the legacy terrain-only comparison, but worsened
the frozen full reconstruction. Likewise, a lateral roll/half-track term and a
global multiplicative correction were tested and rejected. Their apparent gains
were not stable across the corpus.

### 7.3 Establishing the signed gear arm

The application prefers an installed, readable `flight_model.cfg`. It resolves
the active aircraft by its exact SimConnect `TITLE`, follows ordinary
`base_container` references, and merges the MSFS 2024 modular common,
attachment, and preset configuration layers that can contribute flight-model
data. Indexed `point.N` values from auto-merge layers are appended and reindexed
in child-attachment, parent-attachment, then preset order; they are not treated
as overrides merely because two source files reuse the same index. Manual merge
rules or unresolved dynamic contact-point parameters are not guessed: that
configuration path fails closed and the telemetry geometry fallback is used.
Cross-package airplane attachments are resolved by their full VFS-relative path;
an absent or ambiguous layer also fails closed. Non-airplane cabin and passenger
attachments are excluded from flight-model geometry. These rules follow the
[MSFS 2024 modular SimObject merge order](https://docs.flightsimulator.com/msfs2024/html/5_Content_Configuration/Modular_SimObjects/Modular_SimObject_Merging.htm).
Microsoft Store/Xbox and Steam installations are both discovered through
their `UserCfg.opt` `InstalledPackagesPath`; packages may live on any drive.

From `[CONTACT_POINTS]` the parser uses only wheel (`type 1`) points. The
forward one- or two-point cluster is separated from the laterally spaced main
gear. Scrape, helper, and non-wheel points are ignored. The parser retains each
wheel's final auto-merged index and longitudinal coordinate as well as the
median main-gear coordinate. When those indices explain an observed sustained
touchdown, they provide the main/nose roles directly and the arm is selected
from the main wheel or wheels that actually made that contact. This matters on
aircraft such as the A380, whose four main contact points have two distinct
longitudinal coordinates.

Complex add-ons can expose extra visual-bogie compression channels that do not
map one-to-one to the readable `point.N` list. The configured indices are
therefore evidence, not an unconditional assertion: if they do not explain any
sustained touchdown transition, the analyzer retains the configured median arm
but infers contact roles from telemetry. This is the observed ToLiss A340 path.

The altitude datum and `VELOCITY WORLD Y` reference need not be the same point.
On many approximately one-second airborne windows, the analyzer integrates
world-vertical velocity and the vertical velocity produced by one foot of body-
axis offset. For the recorded attitude and body rates:

```text
rigid_vertical_per_ft = +cos(theta) sin(phi) omega_y
                        - cos(theta) cos(phi) omega_x

Delta(PLANE ALTITUDE) - integral(VY dt)
    = D integral(rigid_vertical_per_ft dt) + error
```

This is datum-calibration revision 2, recorded as `DatumCalibrationVersion=2`
in new geometry snapshots. Revision 1 used
`-cos(theta) cos(phi) omega_x - sin(phi) omega_y`; the frozen legacy equation
remains available when restoring an older snapshot with no revision member.
This correction changes the inferred geometry, while the closure v1 estimator
still evaluates its rotational term with `omega_y = 0`. Stored historical
measurements are retained without automatic recomputation.

The slope `D` is the signed longitudinal offset between the altitude datum and
the velocity reference. Overlapping windows are interleaved across four start
phases; at least three phase estimates must agree. They are not statistically
independent samples. With readable configuration geometry, each configured
main-wheel arm and the median fallback are corrected as:

```text
L = A_cfg + D
```

If the flight model is encrypted, missing, ambiguous, or cannot be matched
safely, the application falls back to target-independent telemetry geometry.
Neither path reads `PLANE TOUCHDOWN NORMAL VELOCITY`.

Contact-point numbers are not assigned semantic roles in that fallback. The
analyzer requires sustained settled contacts. With three through five wheel
points and no repeated contacts, it orders the runs by start time: points before
the final delayed point are treated as mains and the final point as the nose,
subject to the independent derotation checks below. This covers
ordinary tricycle layouts, a center main gear, and four-main-plus-nose layouts;
there is no special rejection at five points. Aircraft with six or more settled
wheel points may use a clustered path where a dominant derotation gap separates
an early main cluster from a later nose/helper cluster. That established path
retains priority. If it refuses, the analyzer also tries multiple main points
followed by a single delayed nose point, with the same sustained-contact,
derotation, and foreign-contact checks as the simpler layout. Weak or mixed
evidence makes reconstruction unavailable rather than triggering an index-based
guess.

For repeated contacts in a three-to-five-point layout, each sustained onset is
tested as a possible nose contact. Its loading phase extends backwards only
while that point is absent, physics is active, and successive frames are no
more than 0.15 seconds apart. The first sustained run of each other point in
that phase supplies its main onset; unloading a main later does not erase that
evidence. Derotation must follow the latest of those onsets and the same phase
must contain at least six consecutive main-only observations spanning 0.20
seconds. This prevents a long delay that includes an already loaded nose from
being mistaken for a nose-lowering phase.

The timing path requires all supported phases to identify the same nose point.
Conflicting timing roles require independent spatial evidence as described below;
an attractive main-only fit cannot resolve ambiguous physical roles. On the timing
path, all sustained points must still be settled at the end, and
foreign contacts are not silently discarded. When the supported phase agrees
with the established final sequence, its existing arm path is retained. A role
recovered only from earlier phases must additionally pass the temporal arm
stability checks below. Trusted configured roles retain priority. The decision
journal records accepted point indices or a specific failure such as conflicting
roles, insufficient derotation/main-only evidence, or an unstable arm.

For exactly three sustained contact points, a second check uses the recorded
height, pitch, bank, and each loaded wheel's compression. Within the first 15
seconds after the first contact it fits, separately for each wheel:

```text
H / (cos(theta) cos(phi)) = b0 + X tan(theta)
                              + Y tan(phi) / cos(theta) + C compression
```

This is a rigid-body height constraint with an approximately linear suspension.
The complete fit must have negative compression slopes and describe a unique
forward point at least 1 ft ahead of both others, between them laterally, with
at least 1 ft lateral separation of the mains. Point numbers, aircraft titles
and the touchdown latch are not inputs to that decision. This identifies roles
even when rolling on one main or touching the nose first invalidates contact-order
assumptions. A credible full fit that contradicts timing vetoes that timing
hypothesis; replacement roles require stable forward ordering on all seven
temporal refits (first/last 70% and five omitted time blocks, per wheel).

Every spatial fit needs at least 20 loaded observations spanning 0.5 seconds,
pitch/bank predictor standard deviations of at least 0.05 degrees in radian
equivalent, compression standard deviation of at least 0.1 recorded units,
standardized design condition number at most 30, and height residual RMS at
most 0.10 ft. Coordinates exceeding 500 ft are rejected. The window stops at a
physics boundary or frame gap above 0.15 seconds. Attitudes above 30 degrees
and moving gear extension invalidate the fit. According to the
[SDK contact-point definitions](https://docs.flightsimulator.com/msfs2024/html/6_Programming_APIs/SimVars/Aircraft_SimVars/Aircraft_Brake_Landing_Gear_Variables.htm),
`CONTACT POINT POSITION` is an extension channel, not an XYZ coordinate; it is used only to reject extension
changes greater than 0.01 recorded units.

Stable roles alone do not supply a calibrated arm. Established main-only fits
retain priority; spatially replaced roles require the main-only stability check.
When that arm path fails, a loaded-wheel fallback additionally requires both
main-wheel longitudinal coefficients to remain within 1 ft of their full-fit
values, within 1 ft of each other, and to retain negative compression slopes
on every temporal refit. The mean of their full-fit coefficients supplies the
pitch arm; the independent airborne datum correction `D` is still required.
Its quality score uses conservative refit agreement multiplied by the existing
datum agreement and phase coverage; it is not an error probability. Calibration
reports loaded-wheel observations separately from main-only observations.
Spatial-arm reconstructions use the fallback reporting minimum of
`+/-15 fpm`. Existing reconstructions and configured arms retain their
established minimum bands and priority.

The journal distinguishes `conflicting_spatial_roles`, `unstable_spatial_arm`
(including refit displacement, main-axis separation and compression-sign
diagnostics), `spatial_arm_calibrated`, and `nose_contact_present`. The existing
contact guards still reject nose-loaded or insufficiently sustained main
transitions even when spatial roles or an arm can be recovered.

The last point is accepted as the nose only when it arrives at least 0.20 seconds
after the latest main and pitch moves at least 0.5 degrees in the normal nose-
lowering direction. The analyzer then finds rollout intervals where all inferred
mains are compressed and the nose is not. With `H = PLANE ALTITUDE -
GROUND ALTITUDE`, pitch `theta`, and mean main compression `c_bar`, it solves:

```text
H(t) = b0 + A_theta theta(t) + A_c c_bar(t) + error(t)
L = A_theta + D
```

The additional multi-main/single-nose path and roles recovered only from earlier
loading phases require at least 12 usable main-only observations and a stability
check before accepting even the inferred topology.
It refits the pitch arm on the first and last 70% of elapsed observation time,
then with each of five contiguous time blocks omitted. Every subset must omit
some observations, retain at least six, and pass the existing pitch/compression
identifiability check. Each refitted arm must differ from the full fit by no
more than 5 ft. The datum offset is held fixed, so these are also differences
in final longitudinal arm. These are conservative engineering acceptance limits,
not a statistical confidence interval or proof of physical gear roles. This
multi-main inference retains the multi-bogie `+/-50 fpm` minimum when the
arm is recovered from telemetry. Ordinary layouts retain their `+/-10/15 fpm`
minimum bands. The established arm paths and verified configured geometry do not
acquire this extra refit gate.

The fallback quality value summarizes pitch/compression separation, phase
coverage, and agreement across interleaved estimates. It is an identifiability
score, not a probability. Low-quality calibration is rejected. Because the
touchdown latch appears nowhere in either geometry path, rollout data cannot
tune the reconstruction to its target. Encrypted Marketplace aircraft remain
supported; they simply take the telemetry fallback.

### 7.3.1 Preferred observed-contact reconstruction (v2)

When no finite external arm is supplied, `quad250-tc-contact-point-v2` and its
bounded/kinematic alternatives are evaluated independently of v1 availability.
An accepted point-model estimate takes priority over v1 and reconstructs the
actual point(s) loaded at the accepted ground transition.
It does not require a nose/main classification, a symmetric main axis, an aircraft
name, fixed channel numbers, or the touchdown latch. A finite externally supplied
arm retains priority; disabling telemetry recovery also disables the point model.
If the point model refuses, an available v1 result remains selected and the
journal records `longitudinal_fallback_selected`. Primary rate, raw latch,
contact timing and G are unchanged. Selection does not use the latch residual.

The loaded-point model uses `H = PlaneAltitude - GroundAltitude` and the recorded
attitude, extension, compression, position, heading and ground speed. Ground
altitude is measured along the reference-point trajectory, not under each wheel.
A local quadratic over +/-150 ms supplies ground-height and horizontal-velocity
derivatives. It needs five samples; unavailable edge derivatives and position
derivatives inconsistent with native ground speed by more than max(5 ft/s, 10%)
do not supply slope observations. Speed must exceed 5 ft/s. Let `s` be the
along-track grade, `delta` the course minus heading, `sf=s*cos(delta)` and
`sr=s*sin(delta)`. With `theta=pitch`, `phi=bank`:

```text
K = cos(theta)*cos(phi) - sf*cos(phi)*sin(theta) + sr*sin(phi)
F = sin(theta) + sf*cos(theta)
B = sin(phi)*cos(theta) - sf*sin(phi)*sin(theta) - sr*cos(phi)
H/K = b0 + X*(F/K) + Y*(B/K) + C*compression
```

Here `X` is forward, `Y` is negative body-right, and `b0` is downward from the
altitude reference. The projection follows the SDK yaw/pitch/roll matrix, whose
world-vertical row for body `(forward,right,up)` is
`[-sin(theta), sin(phi)*cos(theta), cos(phi)*cos(theta)]`
([SDK matrix and coordinate frames](https://docs.flightsimulator.com/msfs2024/html/7_Samples_Tutorials/Primers/Flight_Model_Physics_Primer.htm)).
The independent airborne datum fit uses the exact longitudinal displacement
`-delta(sin(theta))` and integrated WORLD Y over the same one-second windows.
Its contact correction is `datum*cos(theta)*dtheta/dt*60`. The v1 angular-rate
projection remains unchanged. High-bank synthetic cases rotate an explicit body
point before measuring its clearance, rather than repeating the fitted equation.

This is a local surface model along the recorded track. It does not recover an
unobserved cross-track terrain normal. Calibration stops at a course/heading
difference above 10 degrees, grade above 10%, attitude outside +/-30 degrees,
or a physics/flight boundary or gap over 150 ms. The maximum window is the first
15 seconds after the first accepted contact. A changing gear extension invalidates
that point. The same rules apply to every aircraft and capture. In particular,
the Vision Jet recording develops substantial sideways sliding later in rollout;
including that part had biased the apparent contact coordinates.

Each point requires at least 20 loaded rows spanning 0.5 seconds, sufficient
variation in pitch/bank predictors (0.05-degree equivalent) and compression (0.1
recorded units), and height RMS <=0.10 ft. Suspension travel is constrained to
`C<=0`; a stiff point may use the boundary `C=0` with the other coefficients
refitted. Both 70% time subsets and five omitted time blocks must also fit and
predict their held-out heights within 0.10 ft. The standardized design condition
limit of 1000 protects double-precision arithmetic. Unlike the coordinate/role
method above, v2 measures identifiability of the requested velocity, so it does
not impose that method's condition-30 or independent one-foot coordinate limits.

For a fitted point, unloaded contact height is `h=b0*K+X*F+Y*B`. A 250 ms
quadratic over at least five distinct airborne frames evaluates `dh/dt` at the
estimated contact time itself. The last-airborne to first-ground interval may
not exceed 75 ms. The derivative of the flat part of `h`, plus the independently
calibrated datum correction, is reported as **rotation**; the derivative of the
surface-offset part is added to **terrain**. The components sum to:

```text
closure = -WORLD_Y*60 + dGround/dt*60 + dh/dt*60 + datum_rotation_correction
```

v2 is the **vertical rate of closing point clearance**, under the stated surface
model. It is not a proof of the simulator's undocumented choice of contact point,
evaluation instant or complete ground normal. The SDK's plane touchdown-normal
velocity remains a separate recorded measurement; the two quantities can differ
([official SimVar definition](https://docs.flightsimulator.com/msfs2024/html/6_Programming_APIs/SimVars/Aircraft_SimVars/Aircraft_Misc_Variables.htm)).
In particular, the earlier v1 accuracy table below cannot be transferred to nose
contacts or interpreted as v2 accuracy against the latch. v2 does not evaluate a
short bounce 75 ms before its contact: that instant can still be in the preceding
upward part of the point's motion.

Every initially loaded point must have a fresh, sustained transition (>=2 frames,
>=40 ms), a valid model, and unchanged extension. Another wheel loading during
that confirmation does not invalidate the first point. Simultaneous points are
averaged only with an uncertainty envelope covering all of their predictions;
unmodelled initially loaded points are never discarded.

The reporting band includes the maximum temporal-refit displacement in predicted
FPM, height-residual sensitivity through the inverse design matrix, omitted-frame
pre-contact fits, the complete observed contact-time interval, disagreement with
the independent altitude derivative, and datum-phase disagreement. Correlated
height error has a 0.01 ft floor and is **not divided by sqrt(frame count)**.
The band is at least 15 FPM. No result is emitted if it exceeds 50 FPM or includes
zero closing speed. These are conservative engineering acceptance/sensitivity
bounds, not calibrated confidence intervals or guarantees of error against the
native latch. Point indices, model ID, full rotation component and band survive
history storage; v1 continues to display its pitch-only component.

### 7.3.2 Bounded-geometry fallback (v3)

If v2 cannot validate temporal geometry refits or its prediction is too uncertain,
`quad250-tc-contact-point-bounds-v3` can bound the prediction using all loaded
observations together. It retains the same surface, continuity, extension,
contact, pre-contact, datum and numerical-observability guards. A full feasible
fit must satisfy **every** loaded height observation within 0.10 ft, not merely
an RMS limit. No observation or initially contacting point is discarded.

The admissible set consists of every linear geometry/suspension model satisfying
those pointwise inequalities, `0<=b0<=500`, `|X|,|Y|<=500`, and `-500<=C<=0`.
These broad finite bounds protect the solve; they are not aircraft-specific
coordinates. The value remains the full-fit prediction at the estimated contact
time. Minimizing and maximizing its linear geometry contribution over this set
give conditional bounds without requiring each coordinate to be independently
precise. No averaging of frame errors or division by sqrt(N) is used.

An active-set linear solver provides nonnegative dual multipliers. Each returned
bound includes the dual-equation residual multiplied by explicit variable bounds,
plus a numerical margin. Failure to find a certificate yields no result. The
solver was independently checked against SciPy/HiGHS and against enumerated
vertices, including rescaled and duplicate constraints.

The optimization is repeated for every omitted pre-contact frame and both ends
of the observed last-airborne/first-ground interval. The final envelope covers
all these geometry/time combinations, the largest altitude/WORLD Y discrepancy,
datum uncertainty, and all simultaneously contacting points. The 15 FPM floor,
50 FPM maximum and positive-closing requirement remain unchanged. Accepted v2
results retain priority within the observed-point calculation.

The certificate bounds a prediction **conditional on the stated height/surface
model and 0.10 ft error allowance**. It is not a proof of actual ground shape,
native wheel-impact speed, or the SDK latch's internal measurement definition.
A narrow mathematical interval is not used as a substitute for those physical
assumptions. Config-file validation must translate contact coordinates by
`reference_datum_position` before comparing them with this model-center frame.

### 7.3.3 Consistent-motion fallback (v4)

If v3 remains too uncertain, `quad250-tc-contact-point-kinematic-v4` can use
recorded body angular velocities as independent observations of attitude rates.
The SDK rotation order gives, with body rates `(q,r,p)` along `(X,Y,Z)`:

```text
pitch_rate   = q*cos(bank) - r*sin(bank)
bank_rate    = p + (q*sin(bank) + r*cos(bank))*tan(pitch)
heading_rate = (q*sin(bank) + r*cos(bank))/cos(pitch)
```

The estimated angles and terrain trajectory retain the pre-contact quadratic
fits. Their angular derivatives in the point-velocity projection are replaced
by these observed rates. Each replacement is checked against both the raw
angular samples and their trapezoidal integral between every pair of recorded
attitudes. For each Euler axis, the maximum rate-fit residual plus the maximum
integral disagreement gives a rate-error allowance. The velocity contribution
of that allowance is itself bounded over **all** admissible geometries. Datum
rotation and its uncertainty are included in the same calculation.

Altitude is checked against the **exact cubic integral** of the fitted quadratic
WORLD Y velocity, minus `datum*sin(recorded_pitch)`. Independently fitting
altitude with a quadratic would introduce a false derivative disagreement when
vertical acceleration changes. The altitude allowance instead covers the
largest residual rate over every original frame interval and the derivative
of a residual trend at the requested contact time. Omitted-frame fits are
validated on all original pre-contact observations, including the omitted one.

The final band encloses the geometry extrema, these channel-consistency errors,
all omitted-frame fits, the full observed contact-time interval, and every
initially loaded point. It retains the 15 FPM floor, 50 FPM ceiling, positive
closing requirement and all existing geometry/contact guards. No post-impact
velocity, raw latch, aircraft title or fixed wheel numbering is used. Missing
body-Z data prevents v4 while leaving earlier models available. Accepted v2/v3
results, known external geometry and the recovery opt-out retain priority.

As for v2/v3, these are conditional engineering sensitivity bounds, not a
statistical confidence level or proof of the simulator's internal impact value.

### 7.3.4 Limits checked on the recorded corpus

The remaining weak C172 contact has eight airborne frames over 0.1171 s.
Its current v4 sensitivity range includes zero closing velocity; it is therefore
unavailable even though the central estimate is finite. This is distinct from
contacts rejected for an insufficient or inconsistent observation window.

Additional research tested shared geometry across captures, spatial ground
profiles, three components of the altitude-reference offset, and constraints
between simultaneously loaded points. These are **not enabled model variants**.
Each profile/refit was checked on omitted time or position blocks and its error
was retained in the final range. Within one recording, the tested alternatives,
including their joint constraints and the minimum reporting band, still
include zero. Cross-capture sharing can yield a positive conditional
range, but matching aircraft titles does not establish a common configuration,
loading state, or fitted suspension model. The recorded metadata lacks a
configuration fingerprint, and independent transfer controls do not justify
silently adopting this assumption.

The actual archive headers were also checked for independent acceleration and
surface observations. The stored corpus has G FORCE and body-X/Z acceleration,
but no world-Y acceleration, body-Y acceleration, angular acceleration, or
surface-normal channel. Parser support for older schema fields is not evidence
that the channels were recorded. Three direct G-to-vertical-acceleration
hypotheses fail integral checks against the observed WORLD Y velocity; they
are not used to narrow the contact band. This does not establish that every
possible measurement model for G FORCE would fail.

Thus an unavailable result can be a necessary outcome of the current evidence
and reporting criteria. This does not prove that every future model is unable
to use the same recordings. A new method needs an independently justified
constraint and validation of its full prediction interval, not only a smaller
fit residual or a favorable central value. The preceding sections document the reproducible experiments, conditional
counterexamples and criteria.

### 7.3.5 Selection verified across the corpus

On 2026-10-14 both methods were evaluated independently on the same 489 contacts
from the frozen 874-archive corpus, before changing selection. V1 accepted 280,
the observed-point cascade accepted 227, and 176 were shared. There were 104
v1-only and 51 point-only results; 158 were unavailable to either method. The
point model now takes priority on the shared contacts, preserving all 331
available results. Its internal v2/v3/v4 order is unchanged. All 132 replays with
frozen external geometry retained their complete results. The external cfg
reader's separate reference-datum issue (LS-006) is not resolved by that check.

Independent NumPy evaluation reproduced all 227 point-model central estimates
within 0.000000065 FPM. On 61 shared contacts with readable configuration controls,
substituting the configured point coordinates into the contact-time surface model
gave mean absolute differences of 0.408 FPM for the point model and 9.960 FPM for
v1. The point model was closer on 57 of 61. All 62 available point-model geometry
controls, including one outside the shared set, were inside the reported band.
These controls retain the recorded trajectory, inferred datum and surface model;
they do not measure the complete error against an independently observed impact.
Local cfg files also do not establish the originating client's configuration.

Four shared contacts had non-overlapping old/new reporting bands. Two Fenix
cases were explained by lateral/vertical rotation omitted by v1 and agreed with
the configuration controls. A Falcon bounce and a 737 contact were dominated by
the 75 ms time difference: independent two-, three- and four-frame linear VY
fits supported the contact-time inertial component. This supports the timing
explanation without claiming an independently known full closure for those two.

Seventy-two physical constructions varied forward/aft point placement, bank,
surface slope, vertical acceleration and jerk. The prescribed vertical clearance
derivative was known before fitting. All point-model estimates were accepted,
with maximum error 0.578 FPM; the longitudinal calculation was given the correct
arm and still had up to 128.734 FPM error against that contact-time quantity.
This is a controlled limitation of its earlier evaluation and omitted rotation,
not an estimate of its population error against the simulator latch.

The point model is more sensitive near the end of the observation window.
Across the 176 shared contacts, deleting one pre-contact frame changed v1 by a
median 0.495 FPM and the point model by 0.857 FPM (maxima 17.820 and 31.147).
The point model explicitly includes that sensitivity in its acceptance band.
The selected priority is supported for the defined contact-time quantity; it
does not assert that the newer model is always more precise or that every v1-only
estimate has independent physical validation. No threshold was relaxed.

Reproduction and verification are in `artifacts/ls001-selection-20261014/`:
`comparison.jsonl`, `summary.json`, `controls.json`, `disagreements.json`,
`analytic.json`, and `selection-verification.json`. Regression fixtures preserve
the four disagreement cases, configured priority, fallback selection, unchanged
primary measurements, and invariance to indices, clock, delivery and latch.

### 7.4 Worked example (v1)

Consider an illustrative primary contact where the fixed fits give:

```text
VY(t_*)       = -4.00 ft/s                 -> inertial_* = 240.0 fpm
dG/dt(t_*)    = +0.10 ft/s                 -> terrain_*  =   6.0 fpm
q(t_*)        = -0.015 rad/s
L             = -12.0 ft
pitch / bank  = 5 deg / 0 deg             -> pitch_*    =  10.8 fpm
```

The independent reconstruction is therefore `256.8 fpm`. If MSFS publishes a
raw latch of `260.0 fpm`, the reconstruction residual is `+3.2 fpm`. The app
keeps `260.0 fpm` as the simulator-reported headline value; the three components,
`256.8 fpm` model result, and `+3.2 fpm` residual belong in the explanatory
detail. The model is not a correction that changes the raw latch.

### 7.5 Availability and accuracy

The v1 model result is available only when a supported gear sequence, a credible
gear arm, and at least five usable pre-contact samples exist. If the raw latch
cannot be attributed safely, the independent model can still exist, but its
latch-minus-model residual is
unavailable. The result records whether contact time came from compression, how
many fit points were used, whether the arm was recovered, and the geometry
quality score.

The frozen v1 model was evaluated on 20 recorded contacts from 17 captures: 17
primary contacts and three bounce contacts across A320 and A350 aircraft.

| Population | MAE before | MAE after | P90 after | Maximum after |
| --- | ---: | ---: | ---: | ---: |
| all 20 contacts | 11.38 fpm | 3.27 fpm | 5.45 fpm | 11.74 fpm |
| 17 primary contacts | -- | 2.86 fpm | 5.07 fpm | 8.86 fpm |
| three bounce contacts | -- | 5.63 fpm | -- | 11.74 fpm |

"Before" is the absolute legacy terrain-only remainder; "after" is the absolute
raw-latch-minus-reconstruction residual. These are development-corpus figures,
not guaranteed accuracy. Timing and model structure were investigated on much of
the same material. Leave-one-capture-out and nested model-selection checks imply
a more honest expectation of roughly 4--5 fpm for an ordinary primary contact.

The longitudinal model uses a minimum band of `+/-10 fpm` only for
a non-bouncing primary contact with compression-derived timing and the ordinary
two-main topology. Its minimum is `+/-15 fpm` for a bounce, last-airborne timing
fallback, ordinary three-main topology, or a multi-bogie topology whose readable
flight model supplied the arm. A clustered multi-bogie topology whose arm had to
be recovered from telemetry retains a minimum of `+/-50 fpm` because the rollout fit is sensitive to
which truck settles during derotation.

To measure sensitivity to individual frames, v1 refits all five channels
with each interior observation omitted in turn. Both endpoints, contact time,
gear arm and repaired terrain heights stay fixed. Each trial needs at least
five distinct times, a gap of at most 150 ms across the omission and a valid
fit at the same evaluation time. The reported band covers the largest absolute
change in total closure, rounded up to whole fpm, with the empirical minimum
above. The central value and its components always use the full fit.

The decision journal records the number of eligible trials in
`precontact_refit_count` and the unrounded maximum in `precontact_sensitivity_fpm`.
When no trial qualifies, the empirical band stands and the journal omits the
sensitivity. A wide v1 band alone does not reject the estimate. Point models
use their own acceptance checks. Previously saved records retain their bands.

The clustered-wheel classification is retained independently of the size of its
first contact group. The iniBuilds A380 capture has only two early channels,
followed by four later channels and an isolated final channel. That sequence
still uses the clustered fallback; two early channels must not select the
ordinary two-main `+/-10 fpm` band. These inferred groups do not establish the
physical role of every channel when readable configuration geometry is absent.

The configuration-first path was checked on four live ToLiss A340 captures. Its
raw-latch-minus-model residuals were `-6.16`, `+2.41`, `+3.41`, and `+2.97 fpm`;
the corresponding arms occupied `-4.79` to `-2.89 ft`, instead of the telemetry-
only range `-10.30` to `-0.17 ft`. The worst telemetry-only residual in the same
current pipeline was `+36.22 fpm`. This supports the narrower configured-geometry
band, but remains a small same-aircraft development sample. These are engineering
reporting bands, not formal 95% confidence intervals. A350 coverage is likewise
too small for a separate aircraft-type accuracy claim.

## 8. VSI and sampling rate

`VERTICAL SPEED` is recorded for comparison but is not used as the primary
touchdown rate. In captured MSFS traces it behaved like a strongly smoothed
signal; fits to multiple aircraft produced an approximately one-second first-
order lag. During a flare this can substantially overstate the current descent
rate, while during a rapidly worsening descent it can understate it.

Polling rate alone does not explain every disagreement between landing trackers:

- a correctly attributed touchdown latch remains the same when sampled at
  different ordinary rates;
- an instantaneous or lagged VSI result depends on which pre-contact sample a
  client selects;
- a bounce can replace the latch before a slow client observes the earlier
  contact;
- a G peak depends directly on cadence, phase, and window length.

For that reason the chart labels VSI as lagged and never silently substitutes it
for aircraft vertical rate.

## 9. G-load

There is no single touchdown-scoped G value in the captured telemetry. The app
records instantaneous `G FORCE` every simulator frame. **Impact G** is the maximum
original sample within the selected contact's adaptive impact window. It is not
an average, a velocity derivative, a vector magnitude including braking loads,
or a maximum over the whole landing sequence.

### Adaptive impact window (analysis version 2)

The window starts at the first observed on-ground frame of the accepted contact.
It closes when the load response and vertical motion have settled, or immediately
before the first airborne frame. Each bounce has its own window. No wheel count,
gear geometry, or all-gears-on-ground condition is required; the same logic also
applies to water contacts. A later rollout bump after a confirmed quiet interval
is not part of the initial impact.

Settling is evaluated using time-weighted linear fits over at least 0.30 s
(extended to 3.1 frame intervals at a low cadence), with at least four samples.
All conditions must remain satisfied for 0.15 s:

- G slope at most 0.10 G/s, maximum fit residual 0.015 G, and range 0.05 G;
- absolute vertical motion relative to the local terrain trend at most
  `clamp(0.20 * abs(incoming_vertical_speed), 0.35, 0.75)` ft/s, with maximum
  velocity-fit residual 0.12 ft/s;
- when terrain altitude is available, its maximum fit residual at most 0.10 ft;
- when pitch/roll rate channels are available, each maximum linear-fit residual
  at most 0.003 rad/s.

The incoming vertical speed is estimated from the last contiguous airborne
half-second. Without a usable estimate, the conservative 0.35 ft/s band is used.
These short intervals confirm a state, **not** a fixed deadline after touchdown.
The impact can last longer. Smooth derotation can keep the window open; the
algorithm does not claim an exact physical end time of a damped response.

Native analysis uses simulation timestamps and keeps the last duplicate frame
when the simulation timestamp, on-ground state and `MotionSimulation` state
match. Ground/air and paused/running transitions at the same timestamp are preserved.
An interruption over 0.15 s, backward time, slew, missing required G/vertical
velocity, an all-zero G window, or an unfinished recording cannot establish a
complete result. Fully absent optional terrain/rate channels are supported;
an intermittent invalid channel is not silently replaced by zero. A valid
liftoff ends this contact without including airborne samples or the next impact.
An incomplete observation can retain its observed peak, but receives no
SMOOTH/NORMAL/FIRM label.

### Landing feel

The unrounded peak determines the category:

| Recorded adaptive peak | Label |
| --- | --- |
| below 1.20 G | SMOOTH |
| 1.20 G to below 1.50 G | NORMAL |
| 1.50 G and above | FIRM |

These are application categories for the **load response of one contact**, not
pilot scores or aircraft-specific damage/inspection thresholds. The 1.20 G
boundary is an engineering/UI choice. The 1.50 G boundary has published
operational precedents in studies of [B737-800 flights](https://onlinelibrary.wiley.com/doi/10.1111/risa.13680)
and [A320 flights](https://www.jksaa.org/archive/view_article?pid=jksaa-32-2-135),
but those studies do not validate our exact sampling/window method or establish
a universal passenger-comfort standard. FIRM does not mean a structural hard
landing. Sampling can miss a peak, especially close to a category boundary.

The former 150 ms and 2 s peaks remain in saved records as legacy diagnostics,
strictly cut off before the next contact. For newly recorded landings they no
longer control the feel label.
Aircraft vertical rate and surface closure are unchanged and are not substituted
for G when an impact cannot be classified.

Older landings are **not reanalysed or rewritten**. Their existing saved 150 ms
peak is displayed and classified using the same numeric thresholds. This is not
equivalent to an adaptive-window measurement. The new adaptive analysis applies
only to newly recorded contacts.
A new contact with an incomplete adaptive result never falls back to its 150 ms
peak to obtain a label.

## 10. 3D replay, controls, power, attitude, and gear

The saved black-box trace includes only data used by the dashboard: pitch, bank,
angle of attack, body rates, longitudinal and lateral loads, pilot commands,
control-surface positions, spoilers, flaps, brakes, engine power, throttles,
reverse, wind, and active contact-point compression. New recordings also retain
latitude, longitude, altitude, ground altitude and true heading for the 3D view.

Physical controls are sampled through DirectInput in a separate worker. All
enumerated devices are retained, with X, Y, Z, Rx, Ry, Rz and two slider channels
where supported. There is no eight-device capture limit. Device capabilities,
ranges, validity and age distinguish unavailable axes from measured zero input.

Saved MSFS profile assignments take precedence when identifying pitch, roll,
yaw and each engine's throttle. The recording preserves device instance GUIDs,
axis indices, direction and the profile evidence used to resolve them. General,
Category and Aircraft bindings are combined by specificity for the loaded
SimObject configuration path. Playback uses the saved assignment, including
when controllers and MSFS are absent. See [architecture](architecture.md).

For an unassigned role, the fallback correlates recorded physical axes with the
corresponding simulator command, allowing for processing lag and inverted axes.
Pitch and roll use the available approach before the first contact; all contacts
in a bounce sequence share that approach. Ground samples are used when no
approach match can be computed. Yaw uses the saved sequence, including rollout.
Axes already assigned to flight controls are excluded from throttle matching.
One recorded throttle axis may control more than one engine. A constant axis
cannot be identified through correlation alone. Interpolation does not cross a
telemetry gap or an airborne/ground transition.

Flight-control candidates are ranked by absolute Pearson correlation, without a minimum correlation,
minimum winner margin, amplitude cutoff or statistical-confidence veto. Pitch and roll
are ranked jointly as distinct axes. Their pair score is
`abs(r_pitch) + abs(r_roll) + 0.5 * min(abs(r_pitch), abs(r_roll))` when both axes belong
to the same recorded device; otherwise the score is just the first two terms. This
is a strong but bounded device preference, not a hard binding constraint. A sufficiently
better cross-device pair can win. The weight is an explicit heuristic, not a calibrated
probability. Device names, aircraft types and axis letters do not determine roles.
Yaw is ranked independently among channels not already assigned to pitch or roll.

Constant channels have undefined correlation; exactly zero covariance cannot supply
a polarity, and exact assignment ties remain unresolved. Missing/invalid/stale input
and malformed duplicate source IDs are data-validity failures, not score thresholds.
This is relative inference: it does not prove a simulator binding if none of the
recorded physical signals actually controls the corresponding simulator channel.
Legacy Y-only recordings remain pitch-only, including sparse Y-only CSV imports.

Inferred throttles have a separate admission rule because engine commands can
move under autothrottle while the physical levers remain still. Two chronological
windows must each contain direction reversals in both command and physical-axis
movement. A lag and gain
selected in either window must predict the other window without refitting, with
consistent polarity, predicted movement energy exceeding residual energy, and
less error than predicting no movement. A single ramp cannot validate itself by
being split in half, including when quantization produces short plateaus. Exactly
one physical source must satisfy the checks;
indistinguishable or unsupported candidates remain unknown. Explicit saved
assignments retain priority. The energy comparison is an engineering admission
policy, not a statistical confidence claim.

The selected axis is
displayed at its original recorded time and amplitude, before simulator curves;
the matching lag does not shift the animation. This is not a control-surface
animation and does not claim to recover bindings when the add-on's command channel
is unavailable. Previously selected legacy pitch metadata remains supported.

The stick square uses down for pull, up for push and right for right roll. A
single available stick axis moves a dot along the centre guide, with the missing
axis explicitly labelled. The centred display coordinate is only a visual fallback;
the missing measurement remains unknown, not zero. The bar beneath it shows the single centred physical yaw
axis (pedals or stick twist), not independent toe brakes. Tooltips identify the
recorded source. Missing physical input is never replaced with simulator input.
Translucent mini charts share replay time: pitch, bank and yaw in the left column;
ground speed, vertical speed, vertical G and height above ground in the right. Yaw is the signed nose
angle relative to the selected runway direction (positive right), unavailable without
resolved runway geometry. VS is recorded world vertical speed, positive climbing,
not surface closure. All saved contacts in the same episode are marked together
on the surface from each contact's own analysed zero time. The markers are visible
throughout playback; extra OnGround transitions do not create additional contacts.

The engine chart prefers recorded `TURB ENG N1` in percent. When N1 is
unavailable, `GENERAL ENG RPM` uses a separate RPM scale in actual revolutions
per minute. RPM is never normalized to the maximum of the current landing.
The thrust-command channel is not treated as a physical throttle position;
negative commands and recorded reverser-door position remain visible. Physical
throttle traces use the saved axis assignments or the correlation fallback.
Their scale increases when the lever advances. For supported MSFS throttle-axis
profile assignments, native DirectInput travel has the opposite baseline
direction to the simulator's throttle input; the saved inversion flag reverses
that baseline. Playback applies this throttle-specific conversion when resolving
the binding. Inferred bindings retain their observed polarity. The recorded axis
values and profile flags are unchanged, and the scale describes physical travel,
not calibrated cockpit detents or commanded thrust.
These are simulator-published channels; custom aircraft can expose values that
differ from their cockpit instruments.

Height above ground is available in the landing charts and 3D overlays. It is
based on recorded AGL and does not assume a level runway. The 3D wind compass
shows cardinal directions, a crossing arrow pointing downwind and the recorded
wind direction/speed. The heading in the wind label describes where wind comes
from, while the arrow shows where it travels.

This input-capture logic does not affect the landing-rate calculation.

History without usable recorded position and heading retains the Controls tab and
its original input/surface charts. Records with a usable 3D track show reconstruction
in the same tab position. Selection follows the tab when switching between these
record types; other selected charts stay selected. Availability is based on the
actual series, not the file version or recording date; no history files are rewritten.

The 3D aircraft follows recorded geodetic positions, projected to a local
east/up/south frame in metres. Orientation uses true heading and the simulator's
pitch/bank convention; quaternion interpolation avoids a long spin at north.
Gaps longer than 0.5 seconds are not bridged with invented motion. The generic
model is not the installed aircraft mesh. A single visual height registration
keeps the recorded body trajectory intact. Its symbolic landing gear is registered
to the exact selected contact and adapts to the displayed surface during support;
the nose/high-side wheel is not forced down by the global ground flag. Across
airborne intervals the visual strut datum is interpolated between support anchors,
with up to 1 cm of clearance protection for the generic tyres, tapering to zero at
contact. Only gear transforms change: neither the body nor its airborne arc is
clamped to the surface. This does not claim measured wheel locations or suspension
travel, particularly for hull/water contacts. The cross marks the interpolated
aircraft-reference projection at exact contact time, not individual wheel coordinates.
The trail preserves the complete saved recording, independent of chart zoom.

Each recording requests installed MSFS scenery on approach and again after
capture. All contacts in that episode share the responses. The complete final
candidate set takes precedence. If it is unavailable, the same measurement
can use a complete approach set from this episode. The selector checks each
contact against strip geometry with the existing 30 m end and 10 m lateral
allowances. An approach projection can supply missing direction but cannot
override an out-of-bounds position. If the allowances create an overlap, a
single strip must contain the measured contact without allowances and the
approach must independently select that same strip and direction from the
full set. A genuinely ambiguous contact remains unresolved.

The selector uses ground track through touchdown. A gap above 500 ms in the
lead-in discards the disconnected prefix. A gap reaching or spanning contact
invalidates the track. The retained interval still needs at least 200 ms and 5 m of motion at
no more than 200 m/s. Water strips remain ineligible. The ground strip
is a visualization of the recorded terrain-height profile, not scenery terrain.
Facility altitude is a single reference height, not a runway elevation mesh.
Where the recording passes over the runway footprint, pavement and its markings
follow the measured longitudinal ground-height profile; outside that observed
span the nearest measured height is held constant. With no observations inside
the footprint, facility altitude is the fallback. No cross-slope is inferred.
The surrounding ground strip is cut out beneath the pavement so the two surfaces
cannot intersect. This display geometry never changes recorded aircraft heights
or any landing measurements.

The pavement uses the **actual SimConnect length and width in metres**, including
non-round scenery values, with no aspect-ratio exaggeration. Paint fits inside
that footprint. Primary and secondary displaced thresholds are read in separate,
bounded facility requests and associated by native parent IDs, not arrival order.
Optional metadata failure keeps the base runway. Native displaced-threshold
metadata is preserved, but does not position the schematic paint described below.
Four optional PAPI-side queries and bounded ILS glide-slope queries collect
guidance for each end. A missing, invalid or timed-out optional query never
discards the base runway dimensions. The simulator worker publishes the
complete base batch before waiting for optional replies. A partial transfer
cannot replace an accepted snapshot. Facility rejection details travel with
the same lookup and episode as the request outcome.

Scenery snapshots are not reused across landing episodes. A missed threshold
request is retried with the next landing's fresh batch. Replies are associated
with the requesting episode, including when analysis finishes later than the
facility query; they never enrich unrelated historical records. Published
snapshots already saved with older landings are left unchanged.

Runway markings are a **schematic reference**, not extracted airport textures or
a claim about its certified approach category. Each direction chooses ILS first,
then PAPI; without usable guidance the centreline and known runway designation
remain, but no aiming-point, threshold-stripe or TDZ pattern is invented.
If the inferred thresholds overlap, both ends are evaluated again using PAPI.
If the conflict persists, only the basic pavement markings remain.
The aiming rectangles begin at the nominal glide-path intersection. ILS uses the
transmitter's along-runway station, GS altitude and actual GS angle, intersected
with the horizontal plane at facility altitude. This is not an intersection with
the telemetry-derived ground profile or a simulation of the radio field.
SimConnect provides PAPI position and angle but no optical reference elevation.
The approved PAPI-only approximation puts that reference on the runway plane,
so its longitudinal station is the nominal intersection. It is not a measured
PAPI intercept. Only PAPI-2/PAPI-4 lights qualify, not other VASI types.

The display threshold is inferred **290.7965 m before the aiming start**:
15.24 m (50 ft) divided by tan(3 degrees). This is an explicit product convention,
not a claim that every airport has exactly this threshold-crossing height.
For other glide-path angles the actual angle still determines the ILS intercept;
the threshold offset is normalized to the same 3-degree reference. Native
threshold offsets and recorded contact positions never move this paint lattice.
If the inferred threshold lies outside the footprint, its piano keys are omitted,
not moved to the physical end. All individual paint rectangles must fit completely
inside the actual pavement and their direction's non-overlapping region.

ICAO/EASA TDZ slots are 150 m apart from the inferred threshold. Slot count follows
the geometric usable length categories, using the distance between inferred
thresholds when both ends have guidance. Pattern B uses 3/3/2/2/1/1 stripes per
side at the six slots, excludes groups within 50 m of the aiming rectangles, and
ends with a single stripe per side when truncated. Narrow strips use permitted
pattern A instead of shrinking pattern B below its 1.8 m width and 1.5 m spacing.
ICAO threshold stripes begin 6 m after the inferred threshold and are 30 m long.

US facility regions (including K1–K7 local identifiers) and explicit US ICAO
families select FAA conventions; Canada and unknown regions do not automatically
become FAA. FAA TDZ slots start at 520/1520/2020/2520/3020 ft, with 3/2/2/1/1
stripes per side. There is no extra small group in the 1020 ft aiming slot even
when the aiming point is relocated by guidance. Small bars are 75 by 6 ft, with
5 ft gaps. Aim rectangles are 30 ft wide with a 72 ft inner gap, scaled laterally
on runways no wider than 150 ft. Aim length is 150 ft, or 100 ft below 4200 ft
between thresholds. The 160 ft aiming exclusion and reciprocal 900 ft midpoint
clearance apply. For a single guided end the FAA opposite-aim clearance geometry
is retained; extensions below the published table range remain a reconstruction.
FAA threshold stripes start 20 ft after the inferred threshold, are 150 ft long,
and use 5.75 ft stripes/gaps with explicit standard-width counts. Other widths use
the specified edge clearance. Known runway numbers and L/C/R face each approach;
FAA numbers omit a leading zero. Their footprints follow the inferred threshold
when guidance exists, otherwise the saved native displacement (or physical end
if unknown). Designations follow the pavement profile and leave the centreline
and piano keys clear. Their vector outlines are constructed from the dimensioned
EASA CS ADR-DSN Figure L-2 and FAA AC 150/5340-1M Figure A-6, not an installed
computer font. ICAO glyphs use a uniform enlargement of the minimum 9 m drawing
to 18 m nominal height; FAA glyphs use 60 ft. The longer 6/9 tips retain their
row alignment, and FAA uses the separate footed 1 for a single-digit designation.
Spacing is measured against the nominal row, excluding the extra 6/9 tips
(FAA paragraph 2.3.6), while the complete ink contour is retained for rendering.
Undimensioned outline joins remain schematic. EASA's dimensioned 10/11 gaps are
retained; other ICAO pairs use a 1.5 m clear-gap convention at the 9 m scale,
since L-2 does not explicitly dimension their spacing.
Narrow pavement reduces FAA ordinary digit spacing from 15 to 10 ft first, then
uniformly fits the whole designation if necessary; ICAO is uniformly fitted too.
Extremely narrow reconstructed strips can therefore be below the standard's
minimum glyph size, but never acquire distorted character proportions. Letter
and number share the same scale. Layout uses the L-1/A-1 threshold-stripe and
letter/number gaps. Displaced-area arrows are not drawn.

Declared LDA, approach classification, local exceptions and actual scenery paint
are not collected. Geometric available pavement is a **layout proxy only**, never
reported as LDA. Known unpaved/water surfaces get no white runway paint; unknown
surface retains a schematic paved fallback. The runway-axis tooltip states the
convention, actual dimensions and guidance/threshold assumptions. All paint meshes
share pavement profile breakpoints to prevent clipping on longitudinal slopes.
Contact crosses are added independently after the markings. This display does not
grade touchdown distance, recalculate historical landings or change measurements.

References: [EASA CS ADR-DSN.L.525–545](https://www.easa.europa.eu/en/document-library/easy-access-rules/online-publications/easy-access-rules-aerodromes-regulation-eu?erules-id=ERULES-1963177438-2468)
and [FAA AC 150/5340-1M, Change 1](https://www.faa.gov/documentLibrary/media/Advisory_Circular/150-5340-1M-Chg-1-Airport-Markings.pdf).

The runway-axis indicator is the horizontal distance from the recorded aircraft
reference point to the real facility centreline (extended along the approach), in
metres. Left/right follows the selected runway end, not the camera or crabbed nose.
If an old record lacks the end name, unambiguous continuous approach motion may
resolve its direction. Without valid land-runway geometry/direction the distance
is unavailable; the flight trail is never substituted for a runway axis.

## 11. Validation evidence

The method was developed against full-rate traces in which several third-party
trackers ran during the same landings. Representative results were:

| Landing | Surface latch | Last-air VSI | GEES / FSiPanel | Volanta |
| --- | ---: | ---: | ---: | ---: |
| clean 1 | 176.59 | 214.66 | 177 | 215 |
| clean 2 | 212.02 | 239.56 | 212 | 240 |
| deliberately firm | 254.42 | 449.48 | 254 | 452 |

The matches show that applications can report different, internally consistent
families of measurements from the same simulator event. They do not prove the
private implementation or fixed polling cadence of any closed-source product.

The deliberately firm trace also demonstrated the terrain term. The aircraft
reference point descended at roughly 347 fpm while the local surface elevation
fell at roughly 89 fpm along the flight path; the simulator latched approximately
254 fpm of surface closure. The few-fpm difference was the old terrain-only
remainder; under the frozen temporal reconstruction it is interpreted and tested
as a latch-minus-model residual rather than assigned wholesale to runway slope.

The analysis pipeline is additionally covered by synthetic traces with known
vertical motion, terrain profiles, duplicate frames, timing irregularity,
outliers, same-frame latch updates, stale latches, and bounced contacts. Golden
tests verify decomposition, per-contact window boundaries, storage round trips,
and compatibility with older capture schemas.

The temporal reconstruction was also reimplemented independently from the raw
CSV files. It reproduced the 20-contact result exactly. In the telemetry fallback
validation, replacing each capture's own recovered arm with the median arm from
other captures of the same aircraft type changed primary-contact MAE from 2.86
to 3.25 fpm, which checks that post-touchdown geometry calibration is not
supplying the target latch value.

## 12. Known limitations

- SimConnect publishes frame snapshots, not every internal physics substep.
- `GROUND ALTITUDE` and the collision surface under a wheel need not sample the
  same scenery triangle.
- Contact-point numbering has no semantic meaning in the calculation. The
  topology gate accepts two through four inferred main points followed by one nose,
  plus a conservative clustered path for six-or-more settled wheel points when
  a dominant derotation gap separates main and nose/helper clusters. A further
  multi-main/single-nose fallback requires stable temporal refits as described
  in section 7.3. Other ambiguous layouts remain unavailable.
- Nose-first and mixed main/nose contacts deliberately fall back to the legacy
  metrics; an explicitly supplied arm does not bypass the per-contact gate.
- The surface latch is unavailable when no update can be attributed safely.
- Older stored formats can lack terrain, horizontal-load, controller, or latch-
  quality fields; the UI identifies legacy quality where applicable.
- Airport and runway identification is proximity-based and depends on the cached
  simulator facility data.
- The application measures simulator behavior, not certified real-aircraft
  structural loads or maintenance criteria.

## 13. Data and reproducibility

Landing records are local gzip-compressed JSON. Current records use a documented
columnar v7 layout; earlier object-based records remain readable. Full-rate raw
capture is opt-in because it can consume substantial disk space, and it is stored
separately from the compact landing history.

Readable CFG contact coordinates are translated from `reference_datum_position`
to the model frame before adding the independently recovered telemetry datum.
The longitudinal component is the first value in the SDK's `(z, x, y)` tuple.
Merged aircraft/attachment definitions apply one shared translation exactly once;
non-finite, dynamic, malformed or conflicting datum definitions are rejected.
An omitted datum retains the legacy zero-origin interpretation. No aircraft-name
exceptions are used. For example, a main point at -80 ft with datum +70 ft is
-10 ft in the model frame, before the telemetry correction.

New records preserve these exact configured inputs and the resolver outcome in
an optional, segment-bound geometry snapshot. The analyzer can still reject the
configured topology and recover geometry from telemetry; input provenance and
the selected result source remain distinct. Replaying a snapshot with the same
raw input and analyzer does not require installed aircraft files.

Compact history retains genuine short ground/air transitions in addition to its
regular sample schedule. It does not replace primary FPM/G measurements or turn
missing geometry into an observed physical measurement. Symbolic 3D gear limits
still apply independently of whether the original contact witness is preserved.

See [format-v7.md](format-v7.md) for the storage contract. The simulator variables
and delivery semantics are documented by the MSFS 2024 SDK:

- [Aircraft miscellaneous variables](https://docs.flightsimulator.com/msfs2024/flighting/programming-apis/simvars/aircraft-simvars/aircraft-misc-variables/)
- [Aircraft flight-model variables](https://docs.flightsimulator.com/msfs2024/flighting/programming-apis/simvars/aircraft-simvars/aircraft-flightmodel-variables/)
- [SimConnect RequestDataOnSimObject](https://docs.flightsimulator.com/msfs2024/flighting/programming-apis/simconnect/api-reference/events-and-data/simconnect_requestdataonsimobject/)
