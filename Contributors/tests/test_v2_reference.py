"""Reference checks for the v2 (unofficial) plugin logic.

These mirror the C# implementation so the behaviour can be reasoned about and changed
quickly; the authoritative tests run the real plugin in FaultTests/ (run-fault-tests.ps1).
Real frames below were captured from a working 2-motor rig (SimHub log, 2026-11-28).
"""
import math
import unittest

# --- DDSM115 CRC-8/MAXIM (Motor.CalculateChecksum) --------------------------------------

def crc8(data):
    crc = 0
    for byte in data:
        crc ^= byte
        for _ in range(8):
            crc = ((crc >> 1) ^ 0x8C) if crc & 1 else crc >> 1
    return crc


REAL_FRAMES = [
    "01-74-00-00-00-00-00-00-00-04",  # TX status query, motor 1
    "02-74-00-00-00-00-00-00-00-F1",  # TX status query, motor 2
    "01-01-00-00-00-00-1B-5E-00-C7",  # RX motor 1: torque mode, 27 C
    "01-01-FF-FF-00-00-1B-5E-00-97",
    "02-01-FF-FF-00-00-1C-42-00-B9",  # RX motor 2: torque mode, 28 C
    "02-01-00-01-00-00-1C-42-00-DE",
    "02-01-FF-FE-00-00-1C-42-00-8E",
    "02-01-00-00-00-00-1C-42-00-E9",
    "02-01-00-02-00-00-1C-42-00-87",
]


# --- MotorController.GetReconnectDelay ----------------------------------------------------

def reconnect_delay(base_seconds, attempt, cap_ms=30000):
    delay = max(0.5, base_seconds) * 1000.0 * 2 ** min(max(attempt - 1, 0), 16)
    return int(min(delay, cap_ms))


# --- AdaptivePeak.Update ------------------------------------------------------------------

class AdaptivePeak:
    def __init__(self):
        self.peak = None

    def update(self, value, elapsed_ms, half_life_s, floor, initial):
        value = max(0.0, value if math.isfinite(value) else 0.0)
        floor = max(0.001, floor)
        if self.peak is None:
            self.peak = max(floor, abs(initial))
        elapsed = max(0.0, min(elapsed_ms, 1000.0))
        decay = 0.5 ** (elapsed / (max(0.1, half_life_s) * 1000.0))
        self.peak = max(floor, max(value, self.peak * decay))
        return self.peak


# --- RunawayDetector.Update ---------------------------------------------------------------

class RunawayDetector:
    STATIONARY = 15.0
    MAX_GAP = 250.0

    def __init__(self, speed=150.0, duration_ms=1500.0, revolutions=10.0):
        self.speed, self.duration, self.limit = speed, duration_ms, revolutions
        self.reset()

    def reset(self):
        self.fast_ms, self.revs, self.direction = 0.0, 0.0, 0

    def update(self, rpm, elapsed_ms):
        if elapsed_ms < 0 or elapsed_ms > self.MAX_GAP:
            self.reset()
            return False
        speed = abs(rpm)
        direction = 0 if speed < self.STATIONARY else (1 if rpm > 0 else -1)
        if direction == 0 or (self.direction != 0 and direction != self.direction):
            self.revs = 0.0
        self.direction = direction
        if direction:
            self.revs += speed * elapsed_ms / 60000.0
        self.fast_ms = self.fast_ms + elapsed_ms if speed >= self.speed else 0.0
        return self.fast_ms >= self.duration or self.revs >= self.limit


class TestChecksumOnRealFrames(unittest.TestCase):
    def test_captured_frames(self):
        for text in REAL_FRAMES:
            frame = [int(b, 16) for b in text.split("-")]
            self.assertEqual(crc8(frame[:9]), frame[9], text)

    def test_corruption_detected(self):
        frame = [int(b, 16) for b in REAL_FRAMES[2].split("-")]
        for i in range(9):
            bad = list(frame)
            bad[i] ^= 0x5A
            self.assertNotEqual(crc8(bad[:9]), frame[9])


class TestReconnectBackoff(unittest.TestCase):
    def test_doubles_and_caps(self):
        self.assertEqual([reconnect_delay(1.0, n) for n in range(1, 8)],
                         [1000, 2000, 4000, 8000, 16000, 30000, 30000])

    def test_minimum(self):
        self.assertEqual(reconnect_delay(0.1, 1), 500)

    def test_worst_case_first_minute(self):
        # With the defaults (1 s, unlimited) a USB drop is retried at 1, 3, 7, 15, 31, 61 s
        t, times = 0, []
        for n in range(1, 7):
            t += reconnect_delay(1.0, n)
            times.append(t // 1000)
        self.assertEqual(times, [1, 3, 7, 15, 31, 61])


class TestAdaptivePeak(unittest.TestCase):
    def test_half_life(self):
        p = AdaptivePeak()
        p.update(0, 0, 2.0, 1.0, 20.0)
        for _ in range(2000):
            v = p.update(0, 1, 2.0, 1.0, 20.0)
        self.assertAlmostEqual(v, 10.0, delta=0.05)

    def test_floor_and_rate_independence(self):
        a, b = AdaptivePeak(), AdaptivePeak()
        for _ in range(333):
            va = a.update(0, 3, 2.0, 0.5, 20.0)
        for _ in range(62):
            vb = b.update(0, 16, 2.0, 0.5, 20.0)
        self.assertAlmostEqual(va, vb, delta=0.1)
        for _ in range(100000):
            va = a.update(0, 3, 2.0, 2.0, 20.0)
        self.assertEqual(va, 2.0)

    def test_old_fork_equivalence(self):
        # Old fork: peak *= 0.995 per ~60 Hz frame -> half-life ~2.3 s; the v2 default (2.5 s) is close
        half_life = math.log(0.5) / math.log(0.995) / 60.0
        self.assertAlmostEqual(half_life, 2.3, delta=0.05)


class TestRunawayDetector(unittest.TestCase):
    def test_normal_tensioning_never_trips(self):
        d = RunawayDetector()
        for i in range(5000):
            rpm = (80 if (i // 200) % 2 == 0 else -80) if i % 200 < 20 else 0
            self.assertFalse(d.update(rpm, 3))

    def test_trips_by_time_and_revolutions(self):
        d = RunawayDetector()
        self.assertTrue(any(d.update(200, 3) for _ in range(600)))
        d = RunawayDetector()
        self.assertTrue(any(d.update(120, 3) for _ in range(2000)))

    def test_trip_latency(self):
        # 200 rpm free spin at a 3 ms command interval trips after 1.5 s (5 revolutions)
        d, n = RunawayDetector(), 0
        while not d.update(200, 3):
            n += 1
        self.assertAlmostEqual(n * 3, 1500, delta=6)


if __name__ == "__main__":
    unittest.main()
