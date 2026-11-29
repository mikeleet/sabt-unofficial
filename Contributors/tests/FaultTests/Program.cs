using log4net.Appender;
using log4net.Core;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using User.ActiveBeltTensioner;

namespace SABT.FaultTests
{
    /// <summary>Fault-injection and soak tests for the SABT plugin, run against the real plugin assembly with a simulated controller/motor bus (no hardware, no SimHub process)</summary>
    internal static class Program
    {
        private static readonly LogCapture Log = new LogCapture();
        private static int _unhandled;
        private static readonly List<string> Results = new List<string>();
        private static int _failed;

        [System.Runtime.InteropServices.DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint milliseconds);

        private static int Main(string[] args)
        {
            // SimHub raises the Windows timer resolution at start-up (its log: "Windows Timer resolution ... 5000"); do the same so the 3 ms control loop runs at its real rate
            timeBeginPeriod(1);

            log4net.Config.BasicConfigurator.Configure(Log);

            AppDomain.CurrentDomain.UnhandledException += (s, e) => { Interlocked.Increment(ref _unhandled); Console.WriteLine("UNHANDLED: " + e.ExceptionObject); };
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (s, e) => { Console.WriteLine("UNOBSERVED TASK: " + e.Exception.GetBaseException().Message); e.SetObserved(); };

            ForegroundPrompt.TestResponder = message =>
            {
                Log.Prompts.Enqueue(message);

                return true;
            };

            _filter = args.Length > 1 ? args[1] : null;
            double soakSeconds = args.Length > 0 && double.TryParse(args[0], out double s) ? s : 60;

            Run("Checksum matches frames captured from the real rig", TestRealFrames);
            Run("Re-Init after End (game switch) clears the ending flag", TestReinitAfterEnd);
            Run("Old-format (v1) settings are converted, not clamped", TestLegacyMigration);
            Run("Backoff delays double up to 30 s", TestBackoff);
            Run("Adaptive peak: decay, floor, initial value", TestAdaptivePeak);
            Run("Runaway detector thresholds", TestRunawayDetector);
            Run("Profile export/import round trip and validation", TestProfileTransfer);
            Run("#116 mappings: no save before load, backup restore", TestMappingPersistence);
            Run("WMI flakiness keeps the selected controller", TestWmiFlakiness);
            Run("Normal operation commands both mapped motors", TestNormalOperation);
            Run("USB unplug, re-enumeration COM6->COM7, auto-recovery", TestUsbUnplugReplug);
            Run("One motor silent: per-motor drop-out and recovery", TestSingleMotorRecovery);
            Run("Missed status replies keep temperature and thermal throttling", TestMissedStatusReply);
            Run("Motor resets to velocity mode: torque mode re-asserted", TestModeReset);
            Run("Noisy bus (drops, corrupt replies, write timeouts)", TestNoisyBus);
            Run("All motors lose power: reconnect and re-enable", TestAllMotorsPowerLoss);
            Run("Free-spin (#105) disables and is not auto re-enabled", TestRunaway);
            Run("Watchdog: stalled/frozen telemetry releases to idle", TestTelemetryWatchdog);
            Run($"Soak {soakSeconds:0} s with random faults", () => TestSoak(soakSeconds));

            Console.WriteLine();
            Console.WriteLine("==== SUMMARY ====");
            Results.ForEach(Console.WriteLine);
            Console.WriteLine($"Unhandled exceptions: {_unhandled}");
            Console.WriteLine(_failed == 0 && _unhandled == 0 ? "ALL PASSED" : $"FAILED: {_failed}");

            return _failed == 0 && _unhandled == 0 ? 0 : 1;
        }

        private static string _filter;

        private static void Run(string name, Action test)
        {
            if (_filter != null && name.IndexOf(_filter, StringComparison.OrdinalIgnoreCase) < 0) { return; }

            Stopwatch sw = Stopwatch.StartNew();
            Log.Clear();
            while (SimulatedTransport.CloseTraces.TryDequeue(out _)) { }

            try
            {
                test();
                Results.Add($"PASS  {name} ({sw.Elapsed.TotalSeconds:0.0} s)");
            }
            catch (Exception exception)
            {
                _failed++;
                Results.Add($"FAIL  {name}: {exception.Message}");
                Console.WriteLine("---- port close traces ----");
                foreach (string trace in SimulatedTransport.CloseTraces.Take(3)) { Console.WriteLine(string.Join("\n", trace.Split(new[] { "\n" }, StringSplitOptions.None).Where(l => l.Contains("ActiveBelt")).Take(8))); Console.WriteLine("--"); }
                Console.WriteLine("---- log tail for failed test ----");
                foreach (string line in Log.Lines.Skip(Math.Max(0, Log.Lines.Count - 40))) { Console.WriteLine(line); }
            }

            Console.WriteLine(Results.Last());
        }

        // ---------------------------------------------------------------- helpers

        internal static Func<string> StateProvider;

        private static void Assert(bool condition, string message)
        {
            if (!condition)
            {
                throw new Exception(message + (StateProvider != null ? " [" + StateProvider() + "]" : string.Empty));
            }
        }

        private static bool WaitFor(Func<bool> condition, double seconds)
        {
            Stopwatch sw = Stopwatch.StartNew();

            while (sw.Elapsed.TotalSeconds < seconds)
            {
                if (condition()) { return true; }
                Thread.Sleep(20);
            }

            return condition();
        }

        private sealed class Rig : IDisposable
        {
            public readonly SimulatedBus Bus = new SimulatedBus(1, 2);
            public readonly SimulatedHardware Hardware;
            public readonly DevicePlugin Plugin = new DevicePlugin();
            public readonly MotorController Controller;
            public Thread ControlThread;
            private Thread _telemetryThread;
            public volatile bool PumpTelemetry = true;
            public volatile bool FreezeTelemetry = false;
            public volatile bool Braking = false;
            private volatile bool _stop;

            public Rig(bool enable = true)
            {
                Hardware = new SimulatedHardware(Bus);
                Program.StateProvider = State;

                Plugin.Settings = new DeviceSettings();
                Plugin.Settings.Initialise(Plugin);
                Plugin.Settings.SuppressActivationWarning = true;
                Plugin.Settings.IsAutoReconnectEnabled = true;
                Plugin.Settings.AutoReconnectDelay = 0.5;
                Plugin.Settings.MotorConfigurations.Clear();
                Plugin.Settings.MotorConfigurations.Add(new MotorConfiguration { Identifier = 1, Mapping = Motor.MotorMapping.LeftShoulder.Key });
                Plugin.Settings.MotorConfigurations.Add(new MotorConfiguration { Identifier = 2, Mapping = Motor.MotorMapping.RightShoulder.Key });

                Controller = new MotorController(Plugin) { Hardware = Hardware };
                Plugin.MotorController = Controller;

                Controller.LoadMotorConfigurations();
                Controller.DetectDevices();
                Controller.DetectMotors();

                ControlThread = Plugin.StartControlLoopForTesting();

                _telemetryThread = new Thread(() =>
                {
                    Stopwatch sw = Stopwatch.StartNew();
                    TelemetrySnapshot frozen = new TelemetrySnapshot { Surge = 3, Sway = 1, Heave = 0.5, Speed = 120, IsActive = true, Game = "Test" };

                    while (!_stop)
                    {
                        if (PumpTelemetry)
                        {
                            double t = sw.Elapsed.TotalSeconds;
                            TelemetrySnapshot snapshot = FreezeTelemetry ? frozen : new TelemetrySnapshot
                            {
                                Surge = Braking ? 30.0 : 8.0 * Math.Sin(t * 2.0),
                                Sway = 6.0 * Math.Sin(t * 1.3),
                                Heave = 2.0 * Math.Sin(t * 5.0),
                                Speed = 120,
                                IsActive = true,
                                Game = "Test"
                            };

                            Plugin.InjectTelemetry(snapshot);
                        }

                        Thread.Sleep(16);
                    }
                }) { IsBackground = true };
                _telemetryThread.Start();

                if (enable)
                {
                    Plugin.IsEnabled = true;
                    Assert(WaitFor(() => BothConnected && Bus.Motors[1].DriveFrames > 20 && Bus.Motors[2].DriveFrames > 20, 5), "rig did not start commanding both motors");
                }
            }

            public string State() => $"enabled={Plugin.IsEnabled} busy={string.Join(",", Controller.ActiveActions)} m1={Controller.Motors[0].IsConnected}/{Controller.Motors[0].Status.Label} m2={Controller.Motors[1].IsConnected} reconnecting={Controller.IsReconnecting} frames1={Bus.Motors[1].DriveFrames} frames2={Bus.Motors[2].DriveFrames} port={Controller.Device?.Port} loop={ControlThread.IsAlive} loopc={string.Join("/", Plugin.LoopCounters)} torquec={string.Join("/", Controller.TorqueCounters)} lastTorque={Controller.Motors[0].Torque}";

            public bool BothConnected => Controller.Motors[0].IsConnected && Controller.Motors[1].IsConnected;

            public bool MappingsIntact =>
                Controller.Motors[0].Mapping.Key == Motor.MotorMapping.LeftShoulder.Key &&
                Controller.Motors[1].Mapping.Key == Motor.MotorMapping.RightShoulder.Key &&
                Plugin.Settings.MotorConfigurations.First(c => c.Identifier == 1).Mapping == Motor.MotorMapping.LeftShoulder.Key &&
                Plugin.Settings.MotorConfigurations.First(c => c.Identifier == 2).Mapping == Motor.MotorMapping.RightShoulder.Key;

            public void AssertHealthy(string when)
            {
                Assert(ControlThread.IsAlive, "control loop thread died " + when);
                Assert(MappingsIntact, "motor mappings changed " + when);
                Assert(!Log.Contains("Control loop error"), "control loop error logged " + when + ": " + Log.First("Control loop error"));
                Assert(!Log.Contains("Asynchronous process failed"), "async task failed " + when + ": " + Log.First("Asynchronous process failed"));
            }

            public void Dispose()
            {
                _stop = true;
                Controller.Shutdown();
                Plugin.IsEnabled = false;
                Plugin.StopControlLoopForTesting();
                ControlThread.Join(1000);
                Controller.Disconnect(false);
            }
        }

        /// <summary>Returns the drive commands a motor received after the given time</summary>
        private static List<(long ticks, short torque)> TorquesSince(SimulatedBus bus, byte id, long fromTicks)
        {
            lock (bus.Sync)
            {
                return bus.Motors[id].TorqueLog.Where(x => x.ticks >= fromTicks).ToList();
            }
        }
        // ---------------------------------------------------------------- unit tests

        /// <summary>SimHub calls End() then Init() on the same instance at every game switch (rig log 2026-11-28): the
        /// start-up auto-enable loop must run again, so Init must clear the flag End set</summary>
        private static void TestReinitAfterEnd()
        {
            var plugin = new DevicePlugin();
            var field = typeof(DevicePlugin).GetField("_isEnding", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert(field != null, "_isEnding field exists");
            field.SetValue(plugin, true);   // what End() leaves behind
            Assert(plugin.IsEnding, "flag set as after End()");
            plugin.ResetLifecycleForInit(); // first thing Init() does
            Assert(!plugin.IsEnding, "Init must clear the ending flag so auto-enable can retry after a game switch");
        }

        private static void TestRealFrames()
        {
            string[] frames =
            {
                "01-74-00-00-00-00-00-00-00-04", "02-74-00-00-00-00-00-00-00-F1",
                "01-01-00-00-00-00-1B-5E-00-C7", "01-01-FF-FF-00-00-1B-5E-00-97",
                "02-01-FF-FF-00-00-1C-42-00-B9", "02-01-00-01-00-00-1C-42-00-DE",
                "02-01-FF-FE-00-00-1C-42-00-8E", "02-01-00-00-00-00-1C-42-00-E9"
            };

            foreach (string text in frames)
            {
                byte[] frame = text.Split('-').Select(b => Convert.ToByte(b, 16)).ToArray();
                Assert(Motor.CalculateChecksum(frame, 9) == frame[9], "checksum mismatch for " + text);
            }
        }

        private static void TestLegacyMigration()
        {
            // A v1-fork settings file as found on a real rig (2026-11-28)
            string v1 = "{\"SerialPort\":\"N/A\",\"IsEnabled\":false,\"StartAutomatically\":true,\"IsFlipped\":false,\"IdleTension\":0,\"MinimumTension\":0,\"MaximumTension\":600,\"MinimumSurge\":-20,\"MaximumSurge\":20,\"MinimumSway\":-20,\"MaximumSway\":20,\"MinimumHeave\":-20,\"MaximumHeave\":20,\"SideBias\":0,\"SmoothingFactor\":299,\"CorneringStrength\":1000,\"AccelerationStrength\":1000,\"BrakingStrength\":1000,\"JumpingStrength\":0,\"LandingStrength\":0,\"ShiftingStrength\":0,\"IsAdaptiveNormalizationEnabled\":true,\"AdaptiveDecayRate\":500,\"IsAutoReconnectEnabled\":false,\"SuppressActivationWarning\":true,\"MassageDuration\":5,\"MassageStrength\":500,\"AutoReconnectDelay\":3}";
            var raw = Newtonsoft.Json.Linq.JObject.Parse(v1);
            Assert(LegacySettingsMigration.IsLegacy(raw), "v1 file not recognised");

            var settings = new DeviceSettings();
            LegacySettingsMigration.Apply(raw, settings);
            Assert(Math.Abs(settings.MaximumTension - 60) < 1e-9, "max tension " + settings.MaximumTension);
            Assert(Math.Abs(settings.SmoothingFactor - 29.9) < 1e-9, "smoothing " + settings.SmoothingFactor);
            Assert(settings.IdleTension == 0 && settings.RestingTension == 0, "idle/resting");
            Assert(settings.SurgeStrength == 100 && settings.SwayStrength == 100 && settings.HeaveStrength == 0, "strengths");
            Assert(settings.MinimumSurge == -20 && settings.MaximumSurge == 20 && settings.MaximumHeave == 20, "limits");
            Assert(settings.IsAdaptiveNormalizationEnabled && settings.IsAutoReconnectEnabled && settings.SuppressActivationWarning && settings.StartAutomatically, "flags");
            var m1 = settings.MotorConfigurations.First(c => c.Identifier == 1);
            var m2 = settings.MotorConfigurations.First(c => c.Identifier == 2);
            Assert(m1.Mapping == Motor.MotorMapping.LeftShoulder.Key && m1.Direction == Motor.MotorDirection.Clockwise.Key, "motor 1 mapping");
            Assert(m2.Mapping == Motor.MotorMapping.RightShoulder.Key && m2.Direction == Motor.MotorDirection.AntiClockwise.Key, "motor 2 mapping");

            // Without migration the same file would have been dangerous
            var naive = Newtonsoft.Json.JsonConvert.DeserializeObject<DeviceSettings>(v1);
            Assert(naive.MaximumTension == 100 && naive.SmoothingFactor <= 75, "setter clamps (max " + naive.MaximumTension + ", smoothing " + naive.SmoothingFactor + ")");

            Assert(!LegacySettingsMigration.IsLegacy(Newtonsoft.Json.Linq.JObject.Parse("{\"PluginVersion\":\"2.0.0.0\",\"MaximumTension\":40}")), "v2 file treated as legacy");
        }

        private static void TestBackoff()
        {
            int[] expected = { 1000, 2000, 4000, 8000, 16000, 30000, 30000 };

            for (int i = 0; i < expected.Length; i++)
            {
                int delay = MotorController.GetReconnectDelay(1.0, i + 1);
                Assert(delay == expected[i], $"attempt {i + 1}: {delay} != {expected[i]}");
            }

            Assert(MotorController.GetReconnectDelay(0.1, 1) == 500, "minimum delay is 0.5 s");
            Assert(MotorController.GetReconnectDelay(3, 1000) == 30000, "large attempt numbers stay capped");
        }

        private static void TestAdaptivePeak()
        {
            var peak = new AdaptivePeak();

            Assert(Math.Abs(peak.Update(0, 0, 2.0, 2.0, 25.0) - 25.0) < 1e-9, "starts at the static limit");

            // Half-life: 2 s of zero input halves the peak
            double value = 0;
            for (int i = 0; i < 2000; i++) { value = peak.Update(0, 1, 2.0, 2.0, 25.0); }
            Assert(Math.Abs(value - 12.5) < 0.05, $"half-life decay: {value}");

            // Floor
            for (int i = 0; i < 60000; i++) { value = peak.Update(0, 1, 2.0, 2.0, 25.0); }
            Assert(Math.Abs(value - 2.0) < 1e-9, $"floor: {value}");

            // Tracks a new max immediately
            Assert(Math.Abs(peak.Update(9.0, 1, 2.0, 2.0, 25.0) - 9.0) < 1e-9, "tracks a new peak");

            // Rate independence: 1 s at 3 ms steps == 1 s at 16 ms steps
            var a = new AdaptivePeak(); var b = new AdaptivePeak();
            double va = 0, vb = 0;
            for (int i = 0; i < 333; i++) { va = a.Update(0, 3, 2.0, 0.5, 20.0); }
            for (int i = 0; i < 62; i++) { vb = b.Update(0, 16, 2.0, 0.5, 20.0); }
            Assert(Math.Abs(va - vb) < 0.1, $"loop-rate independent ({va:0.00} vs {vb:0.00})");

            // NaN is ignored
            Assert(!double.IsNaN(peak.Update(double.NaN, 1, 2.0, 2.0, 25.0)), "NaN input");

            peak.Reset();
            Assert(Math.Abs(peak.Update(0, 0, 2.0, 2.0, 7.0) - 7.0) < 1e-9, "reset restarts from the initial value");
        }

        private static void TestRunawayDetector()
        {
            var detector = new RunawayDetector { SpeedThresholdRpm = 150, DurationMilliseconds = 1500, RevolutionLimit = 10 };

            // Normal tensioning: short bursts below the threshold, direction changes
            for (int i = 0; i < 5000; i++)
            {
                double rpm = (i % 200 < 20) ? 80 * ((i / 200) % 2 == 0 ? 1 : -1) : 0;
                Assert(!detector.Update(rpm, 3), "tripped during normal tensioning at sample " + i);
            }

            detector.Reset();
            bool tripped = false;
            for (int i = 0; i < 600 && !tripped; i++) { tripped = detector.Update(200, 3); }
            Assert(tripped && detector.TripReason.Contains("rpm"), "sustained 200 rpm trips by time");

            detector.Reset();
            tripped = false;
            for (int i = 0; i < 2000 && !tripped; i++) { tripped = detector.Update(120, 3); }
            Assert(tripped && detector.TripReason.Contains("revolutions"), "slow continuous spin trips by revolutions");

            detector.Reset();
            for (int i = 0; i < 400; i++) { detector.Update(200, 3); }
            Assert(!detector.Update(200, 1000), "a long sample gap resets instead of tripping");
        }

        private static void TestProfileTransfer()
        {
            var settings = new DeviceSettings();
            var source = new GameTuningProfile("AssettoCorsaCompetizione", "GT3", false)
            {
                GameLabel = "ACC", VehicleLabel = "GT3",
                MinimumSurge = -8, MaximumSurge = 25, MinimumSway = -25, MaximumSway = 25, MinimumHeave = -25, MaximumHeave = 75,
                SurgeStrength = 120, SwayStrength = 90, HeaveStrength = 50, SmoothingFactor = 12, EngineStrength = 0, UpshiftingStrength = 0,
                UpshiftingModifiers = settings.DefaultUpshiftingModifiers
            };

            string json = ProfileTransfer.Export(new[] { source }, "2.0.0.0");
            var records = ProfileTransfer.Parse(json, DevicePlugin.ValidateUpshiftingModifiers, out var errors);
            Assert(errors.Count == 0 && records.Count == 1, "round trip: " + string.Join("; ", errors));
            var back = ProfileTransfer.ToProfile(records[0]);
            Assert(back.GetKey() == source.GetKey() && back.SurgeStrength == 120 && back.SmoothingFactor == 12, "round trip values");

            ProfileTransfer.Parse("{ not json", null, out errors);
            Assert(errors.Count == 1, "invalid JSON rejected");
            ProfileTransfer.Parse("{\"Format\":\"other\",\"Version\":1,\"Profiles\":[]}", null, out errors);
            Assert(errors.Count == 1, "wrong format rejected");
            string bad = json.Replace("\"SurgeStrength\": 120.0", "\"SurgeStrength\": 999.0");
            Assert(bad != json, "test setup: replace worked");
            ProfileTransfer.Parse(bad, null, out errors);
            Assert(errors.Any(e => e.Contains("SurgeStrength")), "out-of-range value rejected");
            string missing = json.Replace("\"HeaveStrength\": 50.0,", "");
            ProfileTransfer.Parse(missing, null, out errors);
            Assert(errors.Any(e => e.Contains("missing HeaveStrength")), "missing property rejected");
        }

        private static void TestMappingPersistence()
        {
            string backup = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PluginsData", "Common", "SimpleActiveBeltTensioner.Motors.json");
            if (File.Exists(backup)) { File.Delete(backup); }

            var plugin = new DevicePlugin();
            plugin.Settings = new DeviceSettings();
            plugin.Settings.Initialise(plugin);
            plugin.Settings.MotorConfigurations.Add(new MotorConfiguration { Identifier = 1, Mapping = Motor.MotorMapping.LeftShoulder.Key });
            plugin.Settings.MotorConfigurations.Add(new MotorConfiguration { Identifier = 2, Mapping = Motor.MotorMapping.RightShoulder.Key });
            plugin.Settings.MotorConfigurations.Add(new MotorConfiguration { Identifier = 2, Mapping = Motor.MotorMapping.Unused.Key }); // duplicate

            var controller = new MotorController(plugin) { Hardware = new SimulatedHardware(new SimulatedBus(1, 2)) };
            plugin.MotorController = controller;

            controller.SaveMotorConfigurations(); // before load: must not overwrite with defaults
            Assert(plugin.Settings.MotorConfigurations.First(c => c.Identifier == 1).Mapping == Motor.MotorMapping.LeftShoulder.Key, "save before load overwrote the mapping");

            controller.LoadMotorConfigurations();
            Assert(controller.Motors[0].Mapping.Key == Motor.MotorMapping.LeftShoulder.Key && controller.Motors[1].Mapping.Key == Motor.MotorMapping.RightShoulder.Key, "load applied mappings (duplicate removed)");
            controller.SaveMotorConfigurations();
            Assert(File.Exists(backup), "backup written");

            // Settings come back empty (e.g. a failed read): mappings restored from the backup
            var plugin2 = new DevicePlugin();
            plugin2.Settings = new DeviceSettings();
            plugin2.Settings.Initialise(plugin2);
            var controller2 = new MotorController(plugin2) { Hardware = new SimulatedHardware(new SimulatedBus(1, 2)) };
            plugin2.MotorController = controller2;
            controller2.LoadMotorConfigurations();
            Assert(controller2.Motors[0].Mapping.Key == Motor.MotorMapping.LeftShoulder.Key && controller2.Motors[1].Mapping.Key == Motor.MotorMapping.RightShoulder.Key, "mappings restored from backup");
        }

        private static void TestWmiFlakiness()
        {
            using (var rig = new Rig(enable: false))
            {
                Assert(rig.Controller.Device != null && rig.Controller.Device.Port == "COM6", "device detected");

                rig.Hardware.WmiEmptyResults = 2;
                rig.Controller.DetectDevices(true);
                rig.Controller.DetectDevices(true);
                Assert(rig.Controller.Device != null, "two transient empty results dropped the controller");

                rig.Hardware.WmiThrows = true;
                rig.Controller.DetectDevices(true);
                Assert(rig.Controller.Device != null, "a WMI exception dropped the controller");
                rig.Hardware.WmiThrows = false;

                rig.Hardware.WmiEmptyResults = 3;
                rig.Controller.DetectDevices(true); rig.Controller.DetectDevices(true); rig.Controller.DetectDevices(true);
                Assert(rig.Controller.Device == null, "three consecutive misses drop the controller");
                Assert(rig.Plugin.Settings.DeviceIdentifier == rig.Bus.PnpIdentifier, "stored identifier kept while absent");

                rig.Controller.DetectDevices(true);
                Assert(rig.Controller.Device != null, "controller comes back");
                rig.AssertHealthy("after WMI flakiness");
            }
        }

        // ---------------------------------------------------------------- fault tests

        private static void TestNormalOperation()
        {
            using (var rig = new Rig())
            {
                Thread.Sleep(1500);
                Assert(rig.Plugin.IsEnabled, "effects stayed enabled");
                Assert(rig.Bus.Motors[1].LastTorque != 0 && rig.Bus.Motors[2].LastTorque != 0, "torque commanded");
                rig.AssertHealthy("in normal operation");
            }
        }

        private static void TestUsbUnplugReplug()
        {
            using (var rig = new Rig())
            {
                Thread.Sleep(500);
                rig.Bus.Unplug();

                Assert(WaitFor(() => !rig.Plugin.IsEnabled, 5), "effects not disabled after unplug");
                Assert(Log.Contains("Serial port fault"), "port fault not detected");
                Assert(WaitFor(() => rig.Controller.IsReconnecting, 2), "auto-reconnect did not start");
                Thread.Sleep(2500);
                Assert(Log.Count("Serial port fault repeated") < 50, "fault log flood");

                rig.Bus.Replug("COM7");
                long replugTicks = Stopwatch.GetTimestamp();

                Assert(WaitFor(() => rig.Plugin.IsEnabled && rig.BothConnected, 25), "did not recover after replug on COM7");
                Assert(rig.Controller.Device.Port == "COM7", "did not follow the controller to COM7");
                Assert(WaitFor(() => rig.Bus.Motors[1].DriveFrames > 0, 2), "no drive frames after recovery");

                // Ramp: torque in the first 150 ms of commands after recovery is well below the steady value
                rig.Braking = true;
                Thread.Sleep(2000);
                var after = TorquesSince(rig.Bus, 1, replugTicks).Where(x => x.torque != 0).ToList();
                Assert(after.Count > 10, "too few commands after recovery");
                long first = after[0].ticks;
                int early = after.Where(x => x.ticks <= first + Stopwatch.Frequency * 150 / 1000).Max(x => Math.Abs((int)x.torque));
                int steady = after.Where(x => x.ticks >= first + Stopwatch.Frequency * 1200 / 1000).Select(x => Math.Abs((int)x.torque)).DefaultIfEmpty(0).Max();
                Console.WriteLine($"      ramp check: {after.Count} commands, first 150 ms max |torque| {early}, after 1.2 s max {steady}");
                Assert(steady > 0 && early < steady * 0.6, $"no ramp-in after reconnect (early {early}, steady {steady})");

                rig.AssertHealthy("after unplug/replug");
            }
        }

        private static void TestSingleMotorRecovery()
        {
            using (var rig = new Rig())
            {
                rig.Bus.Motors[2].IsSilent = true;

                Assert(WaitFor(() => !rig.Controller.Motors[1].IsConnected, 5), "silent motor not taken out");
                int frames = rig.Bus.Motors[1].DriveFrames;
                Thread.Sleep(1000);
                Assert(rig.Plugin.IsEnabled, "effects were disabled although one motor still works");
                Assert(rig.Bus.Motors[1].DriveFrames > frames + 50, "working motor stopped receiving commands");

                rig.Bus.Motors[2].IsSilent = false;
                Assert(WaitFor(() => rig.Controller.Motors[1].IsConnected, 5), "motor 2 not recovered");
                Assert(Log.Contains("motor recovered"), "recovery not logged");
                rig.AssertHealthy("after single motor recovery");
            }
        }

        /// <summary>Rig 2026-11-29: motor 1 misses single status replies under load. That blanked MotorTemperature1 for 3-15 s
        /// (until the next shared 3 s query landed on it and succeeded) and the thermal throttle treated the blank as cool</summary>
        private static void TestMissedStatusReply()
        {
            using (var rig = new Rig())
            {
                Motor m1 = rig.Controller.Motors[0];
                SimulatedMotor sim = rig.Bus.Motors[1];

                lock (rig.Bus.Sync) { sim.Temperature = 50; } // between ReducedOutputTemperature 45 and StoppedOutputTemperature 55
                Assert(WaitFor(() => m1.Temperature == 50 && m1.ThermalOutput < 0.99, 8), "motor 1 reports 50 C and is throttled: " + m1.Temperature + " " + m1.ThermalOutput);
                double throttled = m1.ThermalOutput;
                long missedBefore = m1.MissedReplies;
                int queriesBefore = sim.QueryFrames;

                sim.DropQueries = 2;
                bool wasBlank = false, wasUnthrottled = false;
                Stopwatch sw = Stopwatch.StartNew();

                while (sw.Elapsed.TotalSeconds < 10 && !(sim.DropQueries == 0 && sim.QueryFrames >= queriesBefore + 3))
                {
                    if (m1.Temperature == null) { wasBlank = true; }
                    if (m1.ThermalOutput > throttled + 0.01) { wasUnthrottled = true; }
                    Thread.Sleep(1);
                }

                double recovered = sw.Elapsed.TotalSeconds;
                Assert(sim.DropQueries == 0 && sim.QueryFrames >= queriesBefore + 3, "two dropped and one answered status query were sent");
                Assert(!wasBlank, "temperature went blank after a missed status reply");
                Assert(!wasUnthrottled, "thermal throttling was lifted after a missed status reply");
                Assert(m1.MissedReplies >= missedBefore + 2, "missed replies not counted (" + (m1.MissedReplies - missedBefore) + ")");
                Assert(recovered < 4.5, $"a failed status query is retried after 250 ms, not after the next 3 s slot (took {recovered:F1} s)");
                Assert(rig.Controller.Motors[1].MissedReplies == 0, "motor 2 counted misses of motor 1");

                // Status Replies Gone For Longer Than The Hold Time: The Reading Is Dropped, Throttling Is Kept
                sim.DropQueries = 100000;
                Assert(WaitFor(() => m1.Temperature == null, Motor.TemperatureHoldMilliseconds / 1000.0 + 4), "stale temperature not dropped after the hold time");
                Thread.Sleep(200);
                Assert(m1.ThermalOutput <= throttled + 0.01, "an unknown temperature was treated as cool (output " + m1.ThermalOutput + ")");

                sim.DropQueries = 0;
                Assert(WaitFor(() => m1.Temperature == 50, 2), "temperature not read again after replies resumed");
                Assert(rig.Plugin.IsEnabled, "effects disabled by missed status replies");
                rig.AssertHealthy("after missed status replies");
            }
        }

        private static void TestModeReset()
        {
            using (var rig = new Rig())
            {
                int modeFrames = rig.Bus.Motors[1].ModeFrames;
                lock (rig.Bus.Sync) { rig.Bus.Motors[1].Mode = 0x02; }

                Assert(WaitFor(() => rig.Bus.Motors[1].Mode == 0x01 && rig.Bus.Motors[1].ModeFrames > modeFrames, 3), "torque mode not re-asserted");
                Assert(rig.Plugin.IsEnabled, "effects disabled by a mode reset");
                rig.AssertHealthy("after mode reset");
            }
        }

        private static void TestNoisyBus()
        {
            using (var rig = new Rig())
            {
                rig.Bus.DropRate = 0.03;
                rig.Bus.CorruptRate = 0.01;
                rig.Bus.WriteTimeoutRate = 0.005;
                Thread.Sleep(6000);
                rig.Bus.DropRate = rig.Bus.CorruptRate = rig.Bus.WriteTimeoutRate = 0;

                Assert(WaitFor(() => rig.Plugin.IsEnabled && rig.BothConnected, 5), "noise caused a lasting disconnect");
                Assert(!Log.Contains("exceeded the communication failure limit") && !Log.Contains("disabling effects"), "noise caused a connection loss: " + Log.First("disabling effects"));
                rig.AssertHealthy("after noisy bus");
            }
        }

        private static void TestAllMotorsPowerLoss()
        {
            using (var rig = new Rig())
            {
                rig.Bus.Motors[1].IsSilent = true;
                rig.Bus.Motors[2].IsSilent = true;

                Assert(WaitFor(() => !rig.Plugin.IsEnabled, 8), "effects not disabled when every motor went silent");
                Assert(WaitFor(() => rig.Controller.IsReconnecting, 2), "reconnect did not start");
                Thread.Sleep(2000);

                rig.Bus.Motors[1].IsSilent = false;
                rig.Bus.Motors[2].IsSilent = false;

                Assert(WaitFor(() => rig.Plugin.IsEnabled && rig.BothConnected, 25), "did not recover after power returned");
                rig.AssertHealthy("after power loss");
            }
        }

        private static void TestRunaway()
        {
            using (var rig = new Rig())
            {
                lock (rig.Bus.Sync) { rig.Bus.Motors[1].Velocity = 250; }

                Assert(WaitFor(() => !rig.Plugin.IsEnabled, 4), "free-spin did not disable effects");
                Assert(Log.Contains("spinning freely"), "free-spin not logged");
                Assert(WaitFor(() => Log.Prompts.Any(p => p.Contains("Spinning") || p.Contains("SABT_Message_RunawayDetected") || p.Length > 0), 2), "user not told");

                Thread.Sleep(4000);
                Assert(!rig.Plugin.IsEnabled, "effects were re-enabled automatically after a free-spin trip");
                rig.AssertHealthy("after free-spin");
            }
        }

        private static void TestTelemetryWatchdog()
        {
            using (var rig = new Rig())
            {
                rig.Braking = true;
                Thread.Sleep(800);
                int braking = Math.Abs((int)rig.Bus.Motors[1].LastTorque);
                Assert(braking > 9000, $"braking torque too low for the test ({braking})");

                rig.PumpTelemetry = false;
                Assert(WaitFor(() => Math.Abs((int)rig.Bus.Motors[1].LastTorque) < 2500, 1.5), $"stalled telemetry kept tension ({rig.Bus.Motors[1].LastTorque})");
                Assert(Log.Contains("Telemetry stopped or froze"), "watchdog not logged");

                rig.PumpTelemetry = true;
                Assert(WaitFor(() => Math.Abs((int)rig.Bus.Motors[1].LastTorque) > 9000, 2), "tension did not return when telemetry resumed");

                rig.Braking = false;
                rig.FreezeTelemetry = true;
                Assert(WaitFor(() => Log.Count("Telemetry stopped or froze") >= 2, 5), "frozen telemetry not detected");
                rig.FreezeTelemetry = false;
                rig.AssertHealthy("after watchdog");
            }
        }

        private static void TestSoak(double seconds)
        {
            using (var rig = new Rig())
            {
                var random = new Random(42);
                Stopwatch sw = Stopwatch.StartNew();
                var events = new Dictionary<string, int>();
                int port = 6;

                while (sw.Elapsed.TotalSeconds < seconds)
                {
                    Thread.Sleep(random.Next(1500, 4000));

                    string fault;
                    switch (random.Next(0, 7))
                    {
                        case 0:
                            fault = "usb-unplug";
                            rig.Bus.Unplug();
                            Thread.Sleep(random.Next(300, 3000));
                            rig.Bus.Replug(random.Next(0, 2) == 0 ? "COM" + port : "COM" + (++port));
                            break;
                        case 1:
                            fault = "motor-silent";
                            var m = rig.Bus.Motors[(byte)random.Next(1, 3)];
                            m.IsSilent = true;
                            Thread.Sleep(random.Next(200, 4000));
                            m.IsSilent = false;
                            break;
                        case 2:
                            fault = "mode-reset";
                            lock (rig.Bus.Sync) { rig.Bus.Motors[(byte)random.Next(1, 3)].Mode = 0x02; }
                            break;
                        case 3:
                            fault = "noise-burst";
                            rig.Bus.DropRate = 0.2; rig.Bus.CorruptRate = 0.05;
                            Thread.Sleep(random.Next(200, 1500));
                            rig.Bus.DropRate = 0; rig.Bus.CorruptRate = 0;
                            break;
                        case 4:
                            fault = "telemetry-gap";
                            rig.PumpTelemetry = false;
                            Thread.Sleep(random.Next(100, 2000));
                            rig.PumpTelemetry = true;
                            break;
                        case 5:
                            fault = "wmi-empty";
                            rig.Hardware.WmiEmptyResults = random.Next(1, 3);
                            break;
                        default:
                            fault = "all-silent";
                            rig.Bus.Motors[1].IsSilent = rig.Bus.Motors[2].IsSilent = true;
                            Thread.Sleep(random.Next(500, 3000));
                            rig.Bus.Motors[1].IsSilent = rig.Bus.Motors[2].IsSilent = false;
                            break;
                    }

                    events[fault] = events.TryGetValue(fault, out int n) ? n + 1 : 1;
                }

                Console.WriteLine("      soak faults: " + string.Join(", ", events.Select(e => e.Key + "=" + e.Value)));

                // Let The Last Injected Fault Be Detected Before Judging Recovery
                Thread.Sleep(3000);
                Assert(WaitFor(() => rig.Plugin.IsEnabled && rig.BothConnected && !rig.Controller.IsReconnecting, 40), "not fully recovered after the soak (enabled=" + rig.Plugin.IsEnabled + ")");
                int frames = rig.Bus.Motors[1].DriveFrames;
                Thread.Sleep(1000);
                Assert(rig.Bus.Motors[1].DriveFrames > frames + 50, "not commanding motors after the soak");
                Console.WriteLine($"      soak log: {Log.Lines.Count} lines, recoveries {Log.Count("Auto-reconnect succeeded")}, per-motor recoveries {Log.Count("motor recovered")}");
                rig.AssertHealthy("after soak");
            }
        }
    }

    /// <summary>Collects plugin log lines (log4net) for assertions</summary>
    internal sealed class LogCapture : AppenderSkeleton
    {
        private readonly List<string> _lines = new List<string>();
        public readonly ConcurrentQueue<string> Prompts = new ConcurrentQueue<string>();

        public List<string> Lines { get { lock (_lines) { return _lines.ToList(); } } }

        protected override void Append(LoggingEvent loggingEvent)
        {
            lock (_lines) { _lines.Add(loggingEvent.Level + " " + loggingEvent.RenderedMessage); }
        }

        public void Clear()
        {
            lock (_lines) { _lines.Clear(); }
            while (Prompts.TryDequeue(out _)) { }
        }

        public bool Contains(string text) => Lines.Any(l => l.Contains(text));
        public int Count(string text) => Lines.Count(l => l.Contains(text));
        public string First(string text) => Lines.FirstOrDefault(l => l.Contains(text));
    }
}
