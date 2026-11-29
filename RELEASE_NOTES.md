# SABT Unofficial v2.0.2

Bug-fix release on top of v2.0.1 (found in 1.5 h of logged driving on a real two-motor rig).

- **A missed status reply no longer blanks the motor temperature or lifts thermal throttling.** The motor
  temperature is only read by a status query every 3 s. One missed reply set the temperature to empty until the next
  query of that motor succeeded. That took 3 to 15 s on the rig, because the 3 s slot was shared by all motors. While
  it was empty, thermal throttling treated the motor as cold: an overheating motor got full torque again, and its
  *Overheating* status was reset. Now:
  - the last good reading is kept for up to 10 s;
  - a failed query is retried after 250 ms;
  - each motor has its own 3 s query timer;
  - an unknown temperature keeps the current throttling.
  New fault test: *Missed status replies keep temperature and thermal throttling*.
- **New properties `SABT.MotorMissedReplies1..4`**: how many drive and status replies each mapped motor missed since
  SimHub started. Compare the motors to find a bad cable or connector. On the test rig, one motor missed short bursts
  of replies under load and the other none.

Tests: 19/19 fault/soak tests (60 s soak with random faults, 0 unhandled exceptions), 78/78 Python tests.
File version 0.9.0.4, informational version `0.9.0+unofficial-v2.0.2`. Settings, profiles and motor mappings from
v2.0.x are used as they are.

---
# SABT Unofficial v2.0.1

Bug-fix release on top of v2.0.0 (found while testing on a real two-motor rig).

- **Start-up auto-enable now retries after a game switch.** SimHub unloads and re-initialises the plugin on the same
  instance whenever the running game changes. A flag set while unloading was never cleared, so the "Enable Effects
  When SimHub Starts" loop gave up at once after every game change (log: `Could not enable effects automatically at
  start-up`). If the effects were already on, nothing changed; if they were not on yet (controller still enumerating,
  a USB hiccup at start), they stayed off until enabled by hand. New fault test:
  *Re-Init after End (game switch) clears the ending flag*.

Tests: 18/18 fault/soak tests (60 s soak with random faults, 0 unhandled exceptions), 78/78 Python tests.
File version 0.9.0.3, informational version `0.9.0+unofficial-v2.0.1`. Settings and motor mappings from v2.0.0
are used as they are.

---

# SABT Unofficial v2.0.0

An unofficial build of the [Simple Active Belt Tensioner](https://github.com/GeorgeWilkins/Simple-Active-Belt-Tensioner)
SimHub plugin by George Wilkins. It is based on upstream `main` at
[`5c6fc84`](https://github.com/GeorgeWilkins/Simple-Active-Belt-Tensioner/commit/5c6fc84) (v0.9, November 2026:
four motors, game/vehicle profiles, Auto-Tuning, thermal throttling) and adds the changes from the unofficial v1 fork
plus fixes for open upstream issues. The top goal of this build is that nothing goes wrong during a race, and that
anything that does go wrong recovers by itself.

## In-game robustness

- **Auto-reconnect** (on by default): when the controller or the motors stop responding (USB drop, COM port
  re-enumeration, motor power loss), effects are disabled, then the plugin retries with exponential backoff
  (1 s, 2 s, 4 s ... up to 30 s, unlimited by default), re-discovers the controller by its USB VID/PID even on a new
  COM port, checks every motor and re-enables effects without the activation warning. No dialog appears while it
  retries, so the game never loses focus.
- **Per-motor recovery**: a single motor that stops answering is taken out on its own and re-probed every 2 s
  (20 ms timeouts) while the other motors keep running. A motor that comes back in a non-torque mode is switched
  back to torque mode.
- **Tension ramps in** over 1 s whenever a motor (re)connects: no snap after a reconnect.
- **Watchdog**: telemetry older than 500 ms, or bit-identical for 3 s while the car is moving, releases the belts
  to idle tension.
- **No exception escapes**: serial I/O errors (USB removed) close the port and start recovery instead of throwing;
  SimHub's data update and the control loop catch, log (rate-limited) and continue; NaN/infinite targets become
  idle tension; game/vehicle profile switches run on the UI thread (they could throw from the data thread).
- **Motor mappings are never lost** (#116): mappings load before anything can save, are saved immediately when
  changed, settings writes are serialised, duplicates are removed, and a sidecar copy restores them if the settings
  file comes back without mappings.
- **Old settings are converted, not misread**: a settings file from the v0.x plugin or the v1 fork (0-1000 scale) is
  detected and converted on first start (the original is kept as `*.v1-backup.json`). Loaded as-is, it would have
  meant 100% maximum tension and an unstable smoothing value.
- Faster (re)connection: absent motor IDs are probed with 30 ms instead of 300 ms timeouts; the periodic status
  query uses 30 ms so a hiccup no longer stalls every belt.

## From the v1 fork

- Enable effects when SimHub starts (waits up to 2 minutes for the controller and a mapped motor)
- Skip the activation warning (optional)
- Adaptive normalization (scale each axis by its recent peak; time-based half-life and a minimum peak)
- Manual shake/tension tests run exclusively (no concurrent bus access)
- Complete Korean (ko-KR) translation of every string
- `build.bat` (build without touching SimHub; `build.bat deploy` copies into SimHub when it is closed)

## Upstream issues addressed

- **#116** plugin forgets the motor-to-belt assignment (see above)
- **#109** "invalid device selection": external controls (button box, Stream Deck) now work before the plugin page is
  opened; the controller is detected on demand and the stored device is preferred
- **#111** connection diagnostics: *Run Connection Diagnostics* checks ports, the CH343 controller, port access and
  raw replies from motor IDs 1-4, distinguishes "no reply at all" (receive path) from corrupted replies, gives hints
  and copies the report to the clipboard; clearer connection errors in the UI
- **#105** free-spin protection: stops all motors and disables effects when a motor spins without load (belt, clamp
  or cord failure): above 150 rpm for 1.5 s, or more than 10 revolutions in one direction (configurable). Never
  re-enabled automatically.
- **#90** Retraction Tension slider and actions `SABT.RetractBelts` (while held), `SABT.ToggleRetraction`,
  `SABT.Increase/DecreaseRetractionTension`
- **#121** profile import/export (JSON, validated before anything is imported)
- **#112** thermal throttling shown in the telemetry chart ("Thermal Limit" series); overheated motors return to
  normal status after cooling down

Not included: **#119** (waist belt modes for four-channel setups); this build targets a two-motor rig and that change
needs four motors to test.

## Install

1. Close SimHub.
2. Copy `User.ActiveBeltTensioner.dll` (and `.pdb`) into the SimHub folder, and the `Languages\*.resx` files into
   `SimHub\Languages`.
3. Start SimHub. Settings from the official v0.9 plugin are used as they are; settings from v0.x or the v1 fork are
   converted automatically.
4. Optional: import `SABT-Profiles-RacingStandard.json` on the Profiles tab (default, ACC, AC EVO, AC Rally).

On first start, use **Tension** on each motor to check the direction: a belt must tighten, not unspool.

## Tests

- Fault/soak tests run the real plugin and control loop against a simulated controller and motors: USB unplug and
  COM re-enumeration, one or all motors silent, motor mode reset, noisy bus, free-spin, telemetry stall/freeze, WMI
  flakiness, mapping persistence, old-format settings, and a 120 s randomised soak (32 faults, 0 unhandled
  exceptions). `Contributors/tests/FaultTests/run-fault-tests.ps1`
- Python reference tests (78), including checksums on frames captured from a real rig.

## Needs a live test

USB removal/re-enumeration timing on real hardware, the DDSM115 speed field used by free-spin protection,
torque ramp feel, free-spin thresholds on real belts, thermal throttling at real temperatures, and the new UI.

Licensing as upstream: MIT (software), CERN-OHL-P (hardware). "SABT" and "GW" names and logos belong to George Wilkins.
