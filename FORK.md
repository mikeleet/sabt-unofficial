# Unofficial Fork (v2)

This is an **unofficial build** of the [Simple Active Belt Tensioner](https://github.com/GeorgeWilkins/Simple-Active-Belt-Tensioner)
by George Wilkins.

**Based on upstream:** [`5c6fc84`](https://github.com/GeorgeWilkins/Simple-Active-Belt-Tensioner/commit/5c6fc84)
(v0.9, 2026-11-27). The v1 fork was based on `acaa1ed` (May 2026); upstream has since been largely rewritten
(four motors, profiles, Auto-Tuning, thermal throttling), so v2 is a fresh branch from upstream `main` with the v1
changes ported by hand.

## Goal

Nothing may go wrong during a race, and whatever does go wrong (USB drop, COM port change, a motor not answering,
serial errors, overheating, game or profile change) must recover without touching SimHub. The v1 fork's runtime
behaviour, which had no problems in games, is the reference.

## What is different from upstream

See [RELEASE_NOTES.md](RELEASE_NOTES.md). In short:

- Auto-reconnect with backoff and VID/PID re-discovery, per-motor drop-out/recovery, torque ramp-in, telemetry
  watchdog, exception-safe serial and control loop, conversion of old-format settings
- From v1: start automatically, skip activation warning, adaptive normalization, exclusive motor tests, full Korean
  translation, `build.bat`
- Upstream issues: #116, #109, #111, #105, #90, #121, #112 (not #119: needs a four-motor rig)

## v1 changes not carried over

- Massage chair, 600-point graph and Y-axis auto-scaling (upstream's chart was rewritten)
- The v1 sway/right-motor message fixes (code no longer exists upstream)

## Tests

`Contributors/tests/README.md`: fault/soak tests against the real plugin with a simulated controller, plus Python
reference tests.

## Licensing

MIT (software) and CERN-OHL-P (hardware) as upstream; all original notices are kept. The "SABT" and "GW" names and
logos remain the property of George Wilkins and appear only as part of the original attribution.
