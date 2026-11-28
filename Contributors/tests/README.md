# SABT Plugin Tests

## Fault and soak tests (C#, real plugin code)

`FaultTests/` runs the **actual plugin assembly and control loop** against a simulated
Waveshare controller and DDSM115 motors (`SimulatedBus.cs`, through the plugin's
`ISerialTransport` / `IHardwareEnvironment` seams). No hardware is needed, SimHub is not
started and nothing is written into the SimHub folder (its DLLs are only read as references).

```powershell
# build the plugin first (Sources/Plugin/build.bat), then:
powershell -ExecutionPolicy Bypass -File Contributors\tests\FaultTests\run-fault-tests.ps1 -SoakSeconds 120
# one test only:
powershell -ExecutionPolicy Bypass -File Contributors\tests\FaultTests\run-fault-tests.ps1 -Filter "USB"
```

Covered: checksum on frames captured from a real rig, reconnect backoff, adaptive peaks,
free-spin detector, profile files, #116 mapping persistence, WMI flakiness, normal operation,
USB unplug + COM re-enumeration, one motor silent, all motors silent, motor mode reset,
noisy bus (drops / corrupt replies / write timeouts), free-spin trip, telemetry stall/freeze
watchdog, and a randomised soak mixing all of these. The runner raises the Windows timer
resolution like SimHub does, so the 3 ms control loop runs at its real rate.

## Python reference tests

```bash
python -m unittest discover -s Contributors/tests -p "test_*.py" -v
```

| File | What it covers |
|------|----------------|
| `test_v2_reference.py` | v2 logic mirrored from C#: CRC-8 on real captured frames, reconnect backoff, adaptive peak (time-based), free-spin detector |
| `test_math_utils.py`, `test_settings.py` | **Legacy (v1 fork)** math and settings models, kept as the reference for the old behaviour |

## Needs a live test (cannot be simulated)

- Real USB removal/re-enumeration timing of the CH343 driver and the WMI device list
- DDSM115 reply format for 0x64 commands (speed bytes used by free-spin protection) and behaviour after a power brown-out
- Torque ramp feel, free-spin thresholds on a real belt, thermal throttling with real temperatures
- WPF UI (new toggles, sliders, import/export dialogs) and SimHub action bindings
