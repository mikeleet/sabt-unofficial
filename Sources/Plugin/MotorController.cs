using OxyPlot;
using SimHub;
using SimHub.Plugins.Devices;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Management;
using System.Runtime.CompilerServices;
using System.Runtime.Remoting.Contexts;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using WoteverCommon;
using WoteverCommon.Extensions;
using WoteverLocalization;

namespace User.ActiveBeltTensioner
{
    /// <summary>A representation of the motor control system, which is technically one serial port shared by multiple <see cref="Motor" /> objects</summary>
    public class MotorController : INotifyPropertyChanged, IDisposable
    {
        public event PropertyChangedEventHandler PropertyChanged;

        private void InvokePropertyChange([CallerMemberName] string name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        public Motor[] Motors { get; private set; }
        public bool IsBusy {
            get { lock (_actionLock) { return _actionsIdentifiers.Count > 0; } }
        }

        public bool HasDevice
        {
            get { return (_device != null); }
        }

        private bool _hasSingleLeftShoulder = false;
        public bool HasSingleLeftShoulder
        {
            get { return _hasSingleLeftShoulder; }
            private set
            {
                if (_hasSingleLeftShoulder != value)
                {
                    _hasSingleLeftShoulder = value;
                    InvokePropertyChange(nameof(HasSingleLeftShoulder));
                    InvokePropertyChange(nameof(HasShoulder));
                    InvokePropertyChange(nameof(HasWaistAndShoulder));
                }
            }
        }

        private bool _hasSingleRightShoulder = false;
        public bool HasSingleRightShoulder
        {
            get { return _hasSingleRightShoulder; }
            private set
            {
                if (_hasSingleRightShoulder != value)
                {
                    _hasSingleRightShoulder = value;
                    InvokePropertyChange(nameof(HasSingleRightShoulder));
                    InvokePropertyChange(nameof(HasShoulder));
                    InvokePropertyChange(nameof(HasWaistAndShoulder));
                }
            }
        }

        private bool _hasPairedLeftShoulder = false;
        public bool HasPairedLeftShoulder
        {
            get { return _hasPairedLeftShoulder; }
            private set
            {
                if (_hasPairedLeftShoulder != value)
                {
                    _hasPairedLeftShoulder = value;
                    InvokePropertyChange(nameof(HasPairedLeftShoulder));
                    InvokePropertyChange(nameof(HasShoulder));
                    InvokePropertyChange(nameof(HasWaistAndShoulder));
                }
            }
        }

        private bool _hasPairedRightShoulder = false;
        public bool HasPairedRightShoulder
        {
            get { return _hasPairedRightShoulder; }
            private set
            {
                if (_hasPairedRightShoulder != value)
                {
                    _hasPairedRightShoulder = value;
                    InvokePropertyChange(nameof(HasPairedRightShoulder));
                    InvokePropertyChange(nameof(HasShoulder));
                    InvokePropertyChange(nameof(HasWaistAndShoulder));
                }
            }
        }

        private bool _hasLeftWaist = false;
        public bool HasLeftWaist
        {
            get { return _hasLeftWaist; }
            private set
            {
                if (_hasLeftWaist != value)
                {
                    _hasLeftWaist = value;
                    InvokePropertyChange(nameof(HasLeftWaist));
                    InvokePropertyChange(nameof(HasWaist));
                    InvokePropertyChange(nameof(HasWaistAndShoulder));
                }
            }
        }

        private bool _hasRightWaist = false;
        public bool HasRightWaist
        {
            get { return _hasRightWaist; }
            private set
            {
                if (_hasRightWaist != value)
                {
                    _hasRightWaist = value;
                    InvokePropertyChange(nameof(HasRightWaist));
                    InvokePropertyChange(nameof(HasWaist));
                    InvokePropertyChange(nameof(HasWaistAndShoulder));
                }
            }
        }

        public bool HasWaist
        {
            get {
                return (
                    _hasLeftWaist ||
                    _hasRightWaist
                );
            }
        }

        public bool HasShoulder
        {
            get {
                return (
                    _hasSingleLeftShoulder ||
                    _hasPairedLeftShoulder ||
                    _hasSingleRightShoulder ||
                    _hasPairedRightShoulder
                );
            }
        }

        public bool HasWaistAndShoulder
        {
            get
            {
                return (
                    _hasLeftWaist ||
                    _hasRightWaist
                ) && (
                    _hasSingleLeftShoulder ||
                    _hasPairedLeftShoulder ||
                    _hasSingleRightShoulder ||
                    _hasPairedRightShoulder
                );
            }
        }

        public bool HasAnyMappings
        {
            get
            {
                return Motors.Any(motor => motor.Mapping.Key != Motor.MotorMapping.Unused.Key);
            }
        }

        private DeviceInstance[] _devices = new DeviceInstance[0];
        public DeviceInstance[] Devices
        {
            get { return _devices; }
            private set
            {
                if (!ReferenceEquals(_devices, value))
                {
                    _devices = value ?? new DeviceInstance[0];
                    InvokePropertyChange(nameof(Devices));
                }
            }
        }

        private DeviceInstance _device;
        public DeviceInstance Device
        {
            get { return _device; }
            set
            {
                if (!ReferenceEquals(_device, value))
                {
                    Logging.Current.Info("SABT: Changed selected device to `" + (value != null ? value.Name : "null") + "`");

                    _device = value;

                    // Keep The Stored Identifier While The Controller Is Temporarily Absent (So It Is Re-Selected When It Returns)
                    if (_device != null)
                    {
                        _plugin.Settings.DeviceIdentifier = _device.Identifier;
                    }

                    InvokePropertyChange(nameof(Device));
                    InvokePropertyChange(nameof(HasDevice));
                }
            }
        }

        private SerialPort _serialPort;


        private readonly DevicePlugin _plugin;
        private readonly List<string> _actionsIdentifiers = new List<string>();
        private long _actionsCounter = 0;
        private readonly object _actionLock = new object();
        private readonly object _serialLock = new object();
        private bool _hasNotifiedOfLicense = false;

        private byte _motorCommandIdentifier = 1;

        private readonly long _motorCommandTicks;
        private long _lastCommandTicks = 0;
        private readonly long _motorQueryTicks;
        private long _lastQueryTicks = 0;

        public MotorController(DevicePlugin plugin)
        {
            _plugin = plugin;

            Motors = new Motor[] {
                new Motor(this, 1),
                new Motor(this, 2),
                new Motor(this, 3),
                new Motor(this, 4),
            };

            _motorCommandTicks = (long)(3.0 * System.Diagnostics.Stopwatch.Frequency / 1000.0);
            _motorQueryTicks = (long)(3000.0 * System.Diagnostics.Stopwatch.Frequency / 1000.0);
        }

        /// <summary>Resets the session diagnostic data for every connected motor</summary>
        public void ResetDiagnostics()
        {
            foreach (Motor motor in Motors)
            {
                motor.ResetDiagnostics();
            }
        }

        /// <summary>Initializes and returns a serial port object with the given port name</summary>
        private SerialPort CreateSerialPort(string portName)
        {
            return new SerialPort(portName, 115200)
            {
                Parity = Parity.None,
                StopBits = StopBits.One,
                ReadTimeout = 10,
                WriteTimeout = 100,
                DtrEnable = false,
                RtsEnable = false,
                NewLine = "\n"
            };
        }

        /// <summary>Opens the selected serial port; checking motor communication automatically if enabled</summary>
        /// <returns>Whether the serial port was successfully opened</returns>
        public bool Connect()
        {
            StartAction(out string action);

            bool didConnect = false;

            // Detect Lazily (External Controls Can Fire Before The Asynchronous Start-Up Detection Or Before The UI Was Ever Opened; See Upstream Issue #109)
            if (Device == null)
            {
                Logging.Current.Info("SABT: No controller selected yet; detecting devices before connecting...");

                DetectDevices(true);
            }

            lock (_serialLock)
            {
                if (_serialPort != null && _serialPort.IsOpen && Device != null)
                {
                    Logging.Current.Info("SABT: Serial port already open on device: " + Device.Name);

                    if (_plugin.IsEnabled)
                    {
                        Check();
                    }

                    EndAction(action);

                    return true;
                }

                if (Device == null)
                {
                    Logging.Current.Warn("SABT: Invalid device selection (no motor controller with VID_1A86&PID_55D3 is present)");

                    LastConnectionError = SLoc.GetValue("SABT_Error_NoController");

                    EndAction(action);

                    return false;
                }

                try
                {
                    Logging.Current.Info("SABT: Opening serial port on device: " + Device.Name);

                    int retry = 0;
                    const int retries = 10;

                    while (retry < retries)
                    {
                        try
                        {
                            _serialPort?.Dispose();

                            if (Array.IndexOf(SerialPort.GetPortNames(), Device.Port) < 0)
                            {
                                throw new IOException("device port mismatch");
                            }

                            _serialPort = CreateSerialPort(Device.Port);
                            _serialPort.Open();

                            didConnect = true;

                            LastConnectionError = null;

                            break;
                        }
                        catch (UnauthorizedAccessException ex)
                        {
                            Logging.Current.Warn("SABT: Serial port access failure (" + (retry++) + "/" + retries + "): " + ex.Message);

                            LastConnectionError = string.Format(SLoc.GetValue("SABT_Error_PortInUse"), Device.Port);

                            Thread.Sleep(150);
                        }
                        catch (IOException ex)
                        {
                            Logging.Current.Warn("SABT: Serial I/O open failure (" + (retry++) + "/" + retries + "): " + ex.Message);

                            LastConnectionError = string.Format(SLoc.GetValue("SABT_Error_PortIO"), Device.Port, ex.Message);

                            Thread.Sleep(300);
                        }
                        catch (InvalidOperationException ex)
                        {
                            Logging.Current.Warn("SABT: Serial state failure (" + (retry++) + "/" + retries + "): " + ex.Message);

                            Thread.Sleep(150);
                        }
                    }

                    if (!didConnect)
                    {
                        _serialPort?.Dispose();
                        _serialPort = null;
                    }
                }
                catch (Exception exception)
                {
                    Logging.Current.Warn("SABT: Serial communication error (" + exception.Message + ")");

                    ForegroundPrompt.ShowDialog(
                        SLoc.GetValue("SABT_Message_SerialConnectionError") + "\n[[" + exception.Message + "]]",
                        "Prompt.Controller.Board.png",
                        false
                    );
                }
            }

            EndAction(action);

            if (didConnect && _plugin.IsEnabled)
            {
                Check();
            }

            return didConnect;
        }

        /// <summary>Invokes the <see cref="Motor.Check()" /> method on each motor</summary>
        /// <returns>Whether all motors were successfully connected (or marked as unused)</returns>
        public bool Check()
        {
            if (!_plugin.PluginManager.IsSimHubLicenceValid && !_hasNotifiedOfLicense)
            {
                _hasNotifiedOfLicense = true;

                ForegroundPrompt.ShowDialog(
                    SLoc.GetValue("SABT_Message_SimHubLicenseRequired"),
                    "Prompt.Telemetry.png",
                    false
                );
            }

            StartAction(out string action);

            bool didConnect = true;

            foreach (Motor motor in Motors)
            {
                didConnect = (motor.Check() || motor.Mapping.Key == Motor.MotorMapping.Unused.Key) && didConnect;
            }

            EndAction(action);

            return didConnect;
        }

        /// <summary>Checks the current configuration to see if the given <see cref="Motor"/> and <see cref="Motor.MotorMapping"/> can be applied</summary>
        /// <returns>Whether the proposed mapping is permitted</returns>
        public bool CanMap(Motor targetMotor, Motor.MotorMapping desiredMotorMapping, bool shouldPrompt = false)
        {
            if (_plugin.IsEnabled && shouldPrompt)
            {
                if (ForegroundPrompt.ShowDialog(
                    SLoc.GetValue("SABT_Message_DisableBeforeMappingMotors"),
                    "Prompt.Pulley.png",
                    true
                ))
                {
                    _plugin.IsEnabled = false;
                }
                else
                {
                    return false;
                }
            }

            uint leftShoulderCount = 0;
            uint rightShoulderCount = 0;
            uint leftWaistCount = 0;
            uint rightWaistCount = 0;

            bool exceededShoulderCount = false;
            bool exceededWaistCount = false;

            foreach (Motor motor in Motors)
            {
                byte mappingKey = motor.Mapping.Key;

                if (motor.Identifier == targetMotor.Identifier)
                {
                    mappingKey = desiredMotorMapping.Key;
                }

                if (mappingKey == Motor.MotorMapping.LeftShoulder.Key)
                {
                    exceededShoulderCount |= ++leftShoulderCount > 2;
                }
                else if (mappingKey == Motor.MotorMapping.RightShoulder.Key)
                {
                    exceededShoulderCount |= ++rightShoulderCount > 2;
                }
                else if (mappingKey == Motor.MotorMapping.LeftWaist.Key)
                {
                    exceededWaistCount |= ++leftWaistCount > 1;
                }
                else if (mappingKey == Motor.MotorMapping.RightWaist.Key)
                {
                    exceededWaistCount |= ++rightWaistCount > 1;
                }
            }

            if (exceededShoulderCount)
            {
                ForegroundPrompt.ShowDialog(
                    SLoc.GetValue("SABT_Message_TooManyShoulderMotors"),
                    "Prompt.Pulley.png",
                    false
                );

                return false;
            }

            if (exceededWaistCount)
            {
                ForegroundPrompt.ShowDialog(
                    SLoc.GetValue("SABT_Message_TooManyWaistMotors"),
                    "Prompt.Pulley.png",
                    false
                );

                return false;
            }

            return true;
        }

        /// <summary>Determines the overall motor configuration and updates the relevant public properties</summary>
        public void Refresh()
        {
            uint leftShoulderCount = 0;
            uint rightShoulderCount = 0;
            uint leftWaistCount = 0;
            uint rightWaistCount = 0;

            foreach (Motor motor in Motors)
            {
                if (motor.Mapping.Key == Motor.MotorMapping.LeftShoulder.Key)
                {
                    leftShoulderCount++;
                }
                else if (motor.Mapping.Key == Motor.MotorMapping.RightShoulder.Key)
                {
                    rightShoulderCount++;
                }
                else if (motor.Mapping.Key == Motor.MotorMapping.LeftWaist.Key)
                {
                    leftWaistCount++;
                }
                else if (motor.Mapping.Key == Motor.MotorMapping.RightWaist.Key)
                {
                    rightWaistCount++;
                }
            }

            HasSingleLeftShoulder = leftShoulderCount == 1;
            HasPairedLeftShoulder = leftShoulderCount == 2;
            HasSingleRightShoulder = rightShoulderCount == 1;
            HasPairedRightShoulder = rightShoulderCount == 2;
            HasLeftWaist = leftWaistCount == 1;
            HasRightWaist = rightWaistCount == 1;
        }

        /// <summary>Releases the controller serial port having (optionally) invoked the <see cref="Motor.Stop()" /> method on each motor</summary>
        public void Disconnect(bool shouldStop = true)
        {
            StartAction(out string action);

            lock (_serialLock)
            {
                if (_serialPort != null && _serialPort.IsOpen)
                {
                    if (shouldStop)
                    {
                        foreach (Motor motor in Motors)
                        {
                            motor.Stop();
                        }
                    }

                    try
                    {
                        _serialPort.Close();
                        _serialPort.Dispose();
                    }
                    catch
                    {
                        Logging.Current.Warn("SABT: Serial port release failure");
                    }
                }
            }

            EndAction(action);
        }

        /// <summary>An alias of <see cref="Disconnect()" /> for the purposes of fulfilling the <see cref="IDisposable" /> interface</summary>
        public void Dispose()
        {
            Disconnect();
        }

        /// <summary>Stops all motor activity immediately; optionally also disabling effects</summary>
        public void Stop(bool disableEffects = false)
        {
            if (_serialPort == null || !_serialPort.IsOpen)
            {
                return;
            }

            StartAction(out string action);

            foreach (Motor motor in Motors)
            {
                motor.Stop();
            }

            EndAction(action);

            if (disableEffects)
            {
                _plugin.IsEnabled = false;
            }
        }

        private string _lastConnectionError = null;
        /// <summary>A human-readable reason for the most recent failure to open the serial port (null after a successful connection)</summary>
        public string LastConnectionError
        {
            get { return _lastConnectionError; }
            private set
            {
                if (_lastConnectionError != value)
                {
                    _lastConnectionError = value;
                    InvokePropertyChange(nameof(LastConnectionError));
                }
            }
        }

        /// <summary>Runs a step-by-step connection check (device enumeration, port access, raw replies from motor identifiers 1-4) and returns a plain-text report with hints</summary>
        /// <remarks>Effects must be disabled. See upstream issue #111 for the failure modes this distinguishes</remarks>
        public string RunDiagnostics()
        {
            var report = new System.Text.StringBuilder();
            var hints = new List<string>();

            report.AppendLine("SABT connection diagnostics (" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + ", plugin " + typeof(MotorController).Assembly.GetName().Version + ")");

            if (_plugin.IsEnabled)
            {
                report.AppendLine("Effects are enabled; disable them before running diagnostics.");

                return report.ToString();
            }

            StartAction(out string action);

            bool openedHere = false;

            try
            {
                // 1. Serial Ports & Matching Devices
                string[] portNames = SerialPort.GetPortNames().OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
                report.AppendLine("1. Serial ports present: " + (portNames.Length > 0 ? string.Join(", ", portNames) : "none"));

                DetectDevices(true);

                if (Devices.Length < 1)
                {
                    report.AppendLine("2. Motor controller (USB VID 1A86, PID 55D3): NOT FOUND");
                    hints.Add("Windows does not see the Waveshare controller. Check the USB cable and port (no hub), that the board's USB/ESP32 selector switch is on USB, and that the CH343 driver is installed (Device Manager > Ports).");

                    return Finish(report, hints);
                }

                foreach (DeviceInstance device in Devices)
                {
                    report.AppendLine("2. Motor controller: " + device.Name + (ReferenceEquals(device, Device) ? " (selected)" : string.Empty));
                }

                if (Devices.Length > 1)
                {
                    hints.Add("More than one matching controller is connected; make sure the selected serial port is the one wired to the motors.");
                }

                // 2. Port Access
                lock (_serialLock)
                {
                    if (_serialPort == null || !_serialPort.IsOpen)
                    {
                        try
                        {
                            _serialPort?.Dispose();
                            _serialPort = CreateSerialPort(Device.Port);
                            _serialPort.Open();
                            openedHere = true;

                            report.AppendLine("3. Opened " + Device.Port + " at 115200 baud: OK");
                        }
                        catch (UnauthorizedAccessException exception)
                        {
                            report.AppendLine("3. Opening " + Device.Port + ": ACCESS DENIED (" + exception.Message + ")");
                            hints.Add("Another program holds the serial port. Close serial monitors and the Waveshare tools, and exclude this port from SimHub's Arduino scan (Arduino > settings > disable scanning or add a port exception).");

                            return Finish(report, hints);
                        }
                        catch (Exception exception)
                        {
                            report.AppendLine("3. Opening " + Device.Port + ": FAILED (" + exception.Message + ")");
                            hints.Add("The port could not be opened. Unplug and re-plug the controller, then run the diagnostics again.");

                            return Finish(report, hints);
                        }
                    }
                    else
                    {
                        report.AppendLine("3. " + Device.Port + " is already open by the plugin: OK");
                    }
                }

                // 3. Raw Probe Of Each Motor Identifier
                int respondingMotors = 0;
                int silentIdentifiers = 0;
                int garbledIdentifiers = 0;

                foreach (Motor motor in Motors)
                {
                    byte[] tx = new byte[10];
                    tx[0] = motor.Identifier;
                    tx[1] = 0x74;
                    tx[9] = Motor.CalculateChecksum(tx, 9);

                    int count = ProbeRaw(tx, 300, out byte[] rx);
                    string mapping = motor.Mapping.Key == Motor.MotorMapping.Unused.Key ? "unused" : "mapped to " + motor.Mapping.Label;

                    if (count == 0)
                    {
                        silentIdentifiers++;
                        report.AppendLine($"4. Motor #{motor.Identifier} ({mapping}): no reply (0 bytes)");

                        if (motor.Mapping.Key != Motor.MotorMapping.Unused.Key)
                        {
                            hints.Add($"Motor #{motor.Identifier} is mapped but silent: check its power and data cable, or set its identifier again (Assign).");
                        }

                        continue;
                    }

                    bool isValid = count >= 10 && rx[0] == motor.Identifier && Motor.CalculateChecksum(rx, 9) == rx[9];

                    if (!isValid)
                    {
                        garbledIdentifiers++;
                        report.AppendLine($"4. Motor #{motor.Identifier} ({mapping}): invalid reply, {count} bytes ({BitConverter.ToString(rx, 0, Math.Min(count, 10))})");

                        continue;
                    }

                    respondingMotors++;

                    short velocity = (short)((rx[4] << 8) | rx[5]);
                    string mode = rx[1] == 0x01 ? "torque" : rx[1] == 0x02 ? "velocity" : rx[1] == 0x03 ? "position" : "0x" + rx[1].ToString("X2");
                    string error = rx[8] == 0 ? "none" : "0x" + rx[8].ToString("X2");

                    report.AppendLine($"4. Motor #{motor.Identifier} ({mapping}): OK, mode {mode}, {rx[6]} C, {velocity} rpm, error {error}");

                    if (rx[8] != 0)
                    {
                        hints.Add($"Motor #{motor.Identifier} reports error code 0x{rx[8]:X2} (see the DDSM115 manual); power-cycle the motors.");
                    }

                    if (motor.Mapping.Key == Motor.MotorMapping.Unused.Key)
                    {
                        hints.Add($"Motor #{motor.Identifier} responds but is not mapped to a belt; choose its belt in the configuration table.");
                    }
                }

                if (respondingMotors == 0 && garbledIdentifiers == 0)
                {
                    hints.Add("Commands are sent but nothing comes back. If the motors still move when tested, the controller's receive path is not reaching the PC: check the USB/ESP32 switch, the RX LED, reseat the motor data cable; a separate USB-RS485 adapter on the motor data lines is a known workaround. Motors that never had an identifier set will also stay silent: use Assign with one motor plugged in.");
                }
                else if (garbledIdentifiers > 0)
                {
                    hints.Add("Some replies were corrupted. Check for loose data cables, another device on the same bus, or a power supply that sags under load.");
                }

                if (respondingMotors > 0 && !HasAnyMappings)
                {
                    hints.Add("Motors respond, but none are mapped to a belt yet.");
                }
            }
            catch (Exception exception)
            {
                report.AppendLine("Diagnostics aborted: " + exception.Message);
            }
            finally
            {
                if (openedHere)
                {
                    lock (_serialLock)
                    {
                        try
                        {
                            _serialPort.Close();
                            _serialPort.Dispose();
                        }
                        catch { }

                        _serialPort = null;
                    }
                }

                EndAction(action);
            }

            return Finish(report, hints);
        }

        private static string Finish(System.Text.StringBuilder report, List<string> hints)
        {
            report.AppendLine(hints.Count > 0 ? "Hints:" : "No problems found.");

            foreach (string hint in hints.Distinct())
            {
                report.AppendLine("- " + hint);
            }

            string text = report.ToString();

            Logging.Current.Info("SABT: " + text);

            return text;
        }

        /// <summary>Writes the given frame and collects whatever bytes arrive within the timeout (up to 10), without validation</summary>
        /// <returns>The number of bytes received</returns>
        private int ProbeRaw(byte[] tx, int timeout, out byte[] rx)
        {
            rx = new byte[10];
            int received = 0;

            lock (_serialLock)
            {
                if (_serialPort == null || !_serialPort.IsOpen)
                {
                    return 0;
                }

                try
                {
                    _serialPort.DiscardInBuffer();
                    _serialPort.Write(tx, 0, tx.Length);
                }
                catch
                {
                    return 0;
                }

                long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                long timeoutTicks = (long)(timeout * System.Diagnostics.Stopwatch.Frequency / 1000.0);

                while (received < rx.Length && (System.Diagnostics.Stopwatch.GetTimestamp() - startedAt) < timeoutTicks)
                {
                    try
                    {
                        int b = _serialPort.ReadByte();

                        if (b >= 0)
                        {
                            rx[received++] = (byte)b;
                        }
                    }
                    catch (TimeoutException) { }
                }
            }

            return received;
        }

        internal DeviceSettings Settings
        {
            get { return _plugin.Settings; }
        }

        /// <summary>The lowest thermal output allowance (0-100%) across connected, mapped motors; 100 means no throttling (upstream issue #112)</summary>
        public double ThermalOutputPercent
        {
            get
            {
                double lowest = 1.0;

                foreach (Motor motor in Motors)
                {
                    if (motor.IsConnected && motor.Mapping.Key != Motor.MotorMapping.Unused.Key)
                    {
                        lowest = Math.Min(lowest, motor.ThermalOutput);
                    }
                }

                return lowest * 100.0;
            }
        }

        private int _isHandlingRunaway = 0;

        /// <summary>Stops every motor and disables effects because the given motor appears to spin without load (belt, clamp or cord failure; upstream issue #105)</summary>
        /// <remarks>Auto-reconnect never re-enables effects after this; the user has to check the hardware and enable effects again</remarks>
        internal void HandleRunaway(Motor motor, string reason)
        {
            if (Interlocked.CompareExchange(ref _isHandlingRunaway, 1, 0) != 0)
            {
                return;
            }

            try
            {
                Logging.Current.Error($"SABT: #{motor.Identifier} motor ({motor.Mapping.Label}) appears to be spinning freely ({reason}); stopping all motors and disabling effects");

                Stop(true);

                foreach (Motor m in Motors)
                {
                    m.ResetRunawayDetector();
                }

                System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        ForegroundPrompt.ShowDialog(
                            string.Format(SLoc.GetValue("SABT_Message_RunawayDetected"), motor.Identifier, motor.Mapping.Label, reason),
                            "Prompt.Pulley.png",
                            false
                        );
                    }
                    finally
                    {
                        Volatile.Write(ref _isHandlingRunaway, 0);
                    }
                });
            }
            catch
            {
                Volatile.Write(ref _isHandlingRunaway, 0);

                throw;
            }
        }

        private int _isReconnecting = 0;

        /// <summary>Whether an automatic reconnection sequence is currently running</summary>
        public bool IsReconnecting
        {
            get { return Volatile.Read(ref _isReconnecting) == 1; }
        }

        /// <summary>Handles a motor that exceeded its consecutive communication failure limit</summary>
        /// <remarks>Effects are always disabled; when auto-reconnect is enabled a background sequence then tries to restore communication and re-enable effects without the activation warning</remarks>
        internal void HandleConnectionLoss(Motor motor)
        {
            Logging.Current.Warn($"SABT: #{motor.Identifier} motor exceeded the communication failure limit (disabling effects)");

            Stop(true);

            if (!_plugin.Settings.IsAutoReconnectEnabled)
            {
                ForegroundPrompt.ShowDialog(
                    SLoc.GetValue("SABT_Message_MotorConnectionLoss"),
                    "Prompt.Pulley.png",
                    false
                );

                return;
            }

            if (Interlocked.CompareExchange(ref _isReconnecting, 1, 0) != 0)
            {
                Logging.Current.Info("SABT: Auto-reconnect already in progress");

                return;
            }

            InvokePropertyChange(nameof(IsReconnecting));

            System.Threading.Tasks.Task.Run(() =>
            {
                bool didReconnect = false;
                int attempts = (int)_plugin.Settings.AutoReconnectAttempts;
                int delay = (int)(_plugin.Settings.AutoReconnectDelay * 1000.0);

                try
                {
                    for (int attempt = 1; attempt <= attempts; attempt++)
                    {
                        Thread.Sleep(delay);

                        if (_plugin.IsEnabled)
                        {
                            Logging.Current.Info("SABT: Effects were re-enabled manually; cancelling auto-reconnect");

                            return;
                        }

                        Logging.Current.Info($"SABT: Auto-reconnect attempt {attempt}/{attempts}...");

                        if (TryReconnect())
                        {
                            didReconnect = true;

                            break;
                        }

                        Logging.Current.Warn($"SABT: Auto-reconnect attempt {attempt}/{attempts} failed");
                    }

                    if (didReconnect)
                    {
                        Logging.Current.Info("SABT: Auto-reconnect succeeded (re-enabling effects)");

                        _plugin.EnableWithoutWarning();
                    }
                    else
                    {
                        Logging.Current.Warn($"SABT: Auto-reconnect gave up after {attempts} attempts (effects remain disabled)");

                        ForegroundPrompt.ShowDialog(
                            SLoc.GetValue("SABT_Message_AutoReconnectFailed"),
                            "Prompt.Pulley.png",
                            false
                        );
                    }
                }
                catch (Exception exception)
                {
                    Logging.Current.Error($"SABT: Auto-reconnect error ({exception.Message})\nStack: {exception.StackTrace}");
                }
                finally
                {
                    Volatile.Write(ref _isReconnecting, 0);

                    InvokePropertyChange(nameof(IsReconnecting));
                }
            });
        }

        /// <summary>Closes and re-opens the serial port (re-detecting the controller in case it re-enumerated), then checks every motor</summary>
        /// <returns>Whether every mapped motor responded and at least one mapped motor is connected</returns>
        public bool TryReconnect()
        {
            Disconnect(false);

            DetectDevices(true);

            if (!Connect())
            {
                return false;
            }

            bool didCheck = Check();

            return didCheck && Motors.Any(m => m.IsConnected && m.Mapping.Key != Motor.MotorMapping.Unused.Key);
        }

        /// <summary>Sends the given torque values (as fractions of maximum torque) to the motors, cycling through motors to reduce bus conflicts</summary>
        /// <remarks>Periodically checks motor status and applies thermal throttling if necessary</remarks>
        /// <returns>Whether the motor commands were sent successfully (if applicable)</returns>
        public bool? SetTorques(
            double shoulderLeft,
            double shoulderRight,
            double waistLeft,
            double waistRight
        )
        {
            if (_serialPort == null || !_serialPort.IsOpen)
            {
                return false;
            }

            StartAction(out string action);

            long currentTicks = System.Diagnostics.Stopwatch.GetTimestamp();

            if (currentTicks - _lastCommandTicks >= _motorCommandTicks)
            {
                bool hasCommanded = false;

                while (!hasCommanded)
                {
                    // Handle Motor Status
                    Motor motor = Motors.First(m => m.Identifier == _motorCommandIdentifier);

                    if (motor.IsConnected && motor.Mapping.Key != Motor.MotorMapping.Unused.Key)
                    {
                        // Query Motor Status
                        if (currentTicks - _lastQueryTicks >= _motorQueryTicks)
                        {
                            motor.Query(true);

                            _lastQueryTicks = currentTicks;
                        }

                        // Apply Thermal Throttling
                        int reductionRange = _plugin.Settings.StoppedOutputTemperature - _plugin.Settings.ReducedOutputTemperature;
                        double outputReduction = 1.0;

                        if (motor.Temperature >= _plugin.Settings.ReducedOutputTemperature)
                        {
                            motor.Status = Motor.MotorStatus.Overheating;

                            double motorReduction = Math.Max(0.0, Math.Min(1.0,
                                (_plugin.Settings.StoppedOutputTemperature - (motor.Temperature ?? 0)) / (double)reductionRange
                            ));

                            outputReduction = Math.Min(outputReduction, motorReduction);
                        }

                        if (motor.Temperature >= _plugin.Settings.StoppedOutputTemperature)
                        {
                            motor.Status = Motor.MotorStatus.Overheated;

                            outputReduction = 0.0;
                        }

                        if (
                            (motor.Temperature ?? 0) < _plugin.Settings.ReducedOutputTemperature &&
                            (motor.Status.Key == Motor.MotorStatus.Overheating.Key || motor.Status.Key == Motor.MotorStatus.Overheated.Key)
                        )
                        {
                            // Cooled Down Again
                            motor.Status = Motor.MotorStatus.Connected;
                        }

                        motor.ThermalOutput = outputReduction;

                        // Map Torque Output
                        double motorTorque = 0.0;
                        if (motor.Mapping.Key == Motor.MotorMapping.LeftShoulder.Key)
                        {
                            motorTorque = shoulderLeft * outputReduction;
                        }
                        else if (motor.Mapping.Key == Motor.MotorMapping.RightShoulder.Key)
                        {
                            motorTorque = shoulderRight * outputReduction;
                        }
                        else if (motor.Mapping.Key == Motor.MotorMapping.LeftWaist.Key)
                        {
                            motorTorque = waistLeft * outputReduction;
                        }
                        else if (motor.Mapping.Key == Motor.MotorMapping.RightWaist.Key)
                        {
                            motorTorque = waistRight * outputReduction;
                        }

                        // Send Command
                        motor.SetTorque(motorTorque);
                        
                        hasCommanded = true;

                        _lastCommandTicks = currentTicks;
                    }

                    // Select Next Motor
                    if (++_motorCommandIdentifier > 4)
                    {
                        hasCommanded = true;

                        _motorCommandIdentifier = 1;
                    }
                }
            }

            EndAction(action);

            return true;
        }

        /// <summary>Records the (optionally) given action name as being in-progress. Uses the parent caller name if omitted</summary>
        /// <remarks>Consult <see cref="IsBusy" /> to check if any actions are in-progress and <see cref="EndAction" /> to mark an action as complete</remarks>
        /// <returns>The identifier of the action</returns>
        private void StartAction(out string action, [CallerMemberName] string name = "")
        {
            lock (_actionLock)
            {
                name = $"{name}:{_actionsCounter++}";

                _actionsIdentifiers.Add(name);

                action = name;
            }
        }

        /// <summary>Marks the given action identifier as complete</summary>
        /// <remarks>Consult <see cref="IsBusy" /> to check if any actions are in-progress and <see cref="EndAction" /> to mark an action as complete</remarks>
        /// <returns>The identifier of the action</returns>
        private void EndAction(string name)
        {
            lock (_actionLock)
            {
                _actionsIdentifiers.Remove(name);
            }
        }

        /// <summary>Discards any bytes currently within serial buffer</summary>
        /// <returns>The number of bytes cleared</returns>
        public int FlushSerialBuffer()
        {
            int bytes = 0;

            if (_serialPort == null)
            {
                return bytes;
            }

            lock (_serialLock)
            {
                try
                {
                    while (_serialPort.BytesToRead > 0)
                    {
                        if (_serialPort.ReadByte() != -1)
                        {
                            bytes++;
                        }
                    }
                }
                catch { }
            }

            return bytes;
        }

        /// <summary>Sends the given bytes over the serial port connection, then waits for a response and populates the given response buffer</summary>
        /// <remarks>The timeout may be customised and the verification of the checksum can be disabled if needed</remarks>
        /// <returns>Whether the motor responded as expected</returns>
        public bool WriteFrameReadFrame(byte[] tx, byte[] rx, int timeout = 5, bool shouldValidate = true, bool shouldLog = false)
        {
            if (_serialPort == null || !_serialPort.IsOpen)
            {
                Logging.Current.Warn("SABT: Serial port is not avaiable or not open");

                return false;
            }

            lock (_serialLock)
            {
                try
                {
                    while (_serialPort.BytesToRead > 0)
                    {
                        _serialPort.ReadByte();
                    }

                    _serialPort.Write(tx, 0, tx.Length);
                }
                catch
                {
                    return false;
                }

                if (shouldLog)
                {
                    Logging.Current.Info("SABT: Motor TX (" + BitConverter.ToString(tx) + ")");
                }

                long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                long timeoutTicks = (long)(timeout * System.Diagnostics.Stopwatch.Frequency / 1000.0);
                int receivedBytes = 0;

                while (receivedBytes < 10)
                {
                    try
                    {
                        int b = _serialPort.ReadByte();
                        if (b < 0) { continue; }
                        rx[receivedBytes++] = (byte)b;
                    }
                    catch (TimeoutException)
                    { }

                    long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - startedAt;

                    if (elapsed > timeoutTicks)
                    {
                        Array.Clear(rx, 0, rx.Length);

                        return false;
                    }
                }
            }

            if (shouldLog)
            {
                Logging.Current.Info("SABT: Motor RX (" + BitConverter.ToString(rx) + ")");
            }

            if (shouldValidate)
            {
                byte checksum = Motor.CalculateChecksum(rx, 9);
                byte given = rx[9];
                bool isValid = (given == checksum);

                if (!isValid)
                {
                    if (shouldLog)
                    {
                        Logging.Current.Warn("SABT: Invalid motor response checksum (" + given.ToString("X2") + " != " + checksum.ToString("X2") + ")");
                    }

                    return false;
                }
            }

            return true;
        }
        
        /// <summary>Loads the motor configurations from the persisted plugin settings</summary>
        public void LoadMotorConfigurations()
        {
            Logging.Current.Info("SABT: Loading motor configurations...");

            StartAction(out string action);

            _isLoadingMotorConfigurations = true;

            DeduplicateMotorConfigurations();
            RestoreMotorConfigurationsFromBackupIfLost();

            foreach (Motor motor in Motors)
            {
                MotorConfiguration motorConfiguration = _plugin.Settings.MotorConfigurations.FirstOrDefault(m => m.Identifier == motor.Identifier);

                if (motorConfiguration == null)
                {
                    Logging.Current.Warn($"SABT: Using default configuration for motor #{motor.Identifier} ({motor.Mapping.Key}, {motor.Direction.Key})");

                    motorConfiguration = new MotorConfiguration {
                        Identifier = motor.Identifier,
                        Mapping = motor.Mapping.Key,
                        Direction = motor.Direction.Key
                    };

                    _plugin.Settings.MotorConfigurations.Add(motorConfiguration);
                }
                else
                {
                    Logging.Current.Info($"SABT: Using stored configuration for motor #{motor.Identifier} ({motorConfiguration.Identifier}, {motorConfiguration.Mapping}, {motorConfiguration.Direction})");
                }

                motor.Mapping = Motor.MotorMapping.Mappings.Where(x => x.Key == motorConfiguration.Mapping).DefaultIfEmpty(Motor.MotorMapping.Unused).First();
                motor.Direction = Motor.MotorDirection.Directions.Where(x => x.Key == motorConfiguration.Direction).DefaultIfEmpty(Motor.MotorDirection.Clockwise).First();

                if (motor.Mapping.Key != motorConfiguration.Mapping)
                {
                    Logging.Current.Warn($"SABT: Stored mapping {motorConfiguration.Mapping} for motor #{motor.Identifier} could not be applied (now {motor.Mapping.Key})");
                }
            }

            _isLoadingMotorConfigurations = false;
            _hasLoadedMotorConfigurations = true;

            EndAction(action);
        }

        private volatile bool _hasLoadedMotorConfigurations = false;
        private volatile bool _isLoadingMotorConfigurations = false;

        /// <summary>Path of the sidecar copy of the motor configurations, used to recover mappings if the main settings file is lost or reset by a failed read</summary>
        private static string MotorConfigurationBackupPath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PluginsData", "Common", "SimpleActiveBeltTensioner.Motors.json"); }
        }

        /// <summary>Removes duplicate configuration entries for the same motor identifier (keeping the first)</summary>
        private void DeduplicateMotorConfigurations()
        {
            var seen = new HashSet<byte>();
            var configurations = _plugin.Settings.MotorConfigurations;

            for (int i = 0; i < configurations.Count; i++)
            {
                if (configurations[i] == null || !seen.Add(configurations[i].Identifier))
                {
                    Logging.Current.Warn($"SABT: Removing duplicate motor configuration entry at index {i}");

                    configurations.RemoveAt(i--);
                }
            }
        }

        /// <summary>Restores the motor configurations from the sidecar backup when the settings hold no mapped motors but the backup does</summary>
        /// <remarks>Guards against the mapping loss reported in upstream issue #116</remarks>
        private void RestoreMotorConfigurationsFromBackupIfLost()
        {
            try
            {
                if (_plugin.Settings.MotorConfigurations.Any(c => c.Mapping != Motor.MotorMapping.Unused.Key))
                {
                    return;
                }

                if (!File.Exists(MotorConfigurationBackupPath))
                {
                    return;
                }

                var backup = Newtonsoft.Json.JsonConvert.DeserializeObject<List<MotorConfiguration>>(File.ReadAllText(MotorConfigurationBackupPath));

                if (backup == null || !backup.Any(c => c != null && c.Mapping != Motor.MotorMapping.Unused.Key))
                {
                    return;
                }

                Logging.Current.Warn("SABT: Settings contain no motor mappings but the backup does; restoring mappings from " + MotorConfigurationBackupPath);

                _plugin.Settings.MotorConfigurations.Clear();

                foreach (MotorConfiguration configuration in backup.Where(c => c != null))
                {
                    _plugin.Settings.MotorConfigurations.Add(configuration);
                }
            }
            catch (Exception exception)
            {
                Logging.Current.Warn("SABT: Could not read the motor configuration backup (" + exception.Message + ")");
            }
        }

        /// <summary>Writes the motor configurations to the sidecar backup file</summary>
        private void WriteMotorConfigurationBackup()
        {
            try
            {
                string json = Newtonsoft.Json.JsonConvert.SerializeObject(_plugin.Settings.MotorConfigurations.ToList(), Newtonsoft.Json.Formatting.Indented);
                string temporaryPath = MotorConfigurationBackupPath + ".tmp";

                Directory.CreateDirectory(Path.GetDirectoryName(MotorConfigurationBackupPath));
                File.WriteAllText(temporaryPath, json);

                if (File.Exists(MotorConfigurationBackupPath))
                {
                    File.Replace(temporaryPath, MotorConfigurationBackupPath, null);
                }
                else
                {
                    File.Move(temporaryPath, MotorConfigurationBackupPath);
                }
            }
            catch (Exception exception)
            {
                Logging.Current.Warn("SABT: Could not write the motor configuration backup (" + exception.Message + ")");
            }
        }

        /// <summary>Called by a <see cref="Motor" /> when its mapping or direction changes; saves and persists the configuration immediately</summary>
        internal void OnMotorConfigurationChanged()
        {
            if (_isLoadingMotorConfigurations || !_hasLoadedMotorConfigurations)
            {
                return;
            }

            SaveMotorConfigurations();

            _plugin.Settings.Persist?.Invoke();
        }

        public void ClearMotorConfigurations()
        {
            Logging.Current.Info("SABT: Clearing motor configurations...");

            StartAction(out string action);

            foreach (Motor motor in Motors)
            {
                motor.Mapping = Motor.MotorMapping.Unused;
                motor.Direction = Motor.MotorDirection.Clockwise;
                motor.Status = Motor.MotorStatus.Disabled;
            }

            EndAction(action);
        }

        /// <summary>Saves the motor configurations to the persisted plugin settings</summary>
        public void SaveMotorConfigurations()
        {
            if (!_hasLoadedMotorConfigurations)
            {
                // Saving before loading would overwrite the stored mappings with the in-memory defaults (all unused)
                Logging.Current.Warn("SABT: Skipping motor configuration save (configurations not loaded yet)");

                return;
            }

            Logging.Current.Info("SABT: Saving motor configurations...");

            StartAction(out string action);

            foreach (Motor motor in Motors)
            {
                MotorConfiguration motorConfiguration = _plugin.Settings.MotorConfigurations.FirstOrDefault(m => m.Identifier == motor.Identifier);

                if (motorConfiguration == null)
                {
                    Logging.Current.Warn($"SABT: Missing motor #{motor.Identifier} configuration, creating new entry");

                    motorConfiguration = new MotorConfiguration
                    {
                        Identifier = motor.Identifier
                    };

                    _plugin.Settings.MotorConfigurations.Add(motorConfiguration);
                }

                motorConfiguration.Mapping = motor.Mapping.Key;
                motorConfiguration.Direction = motor.Direction.Key;
            }

            WriteMotorConfigurationBackup();

            EndAction(action);
        }

        /// <summary>Detects motors connected to the bus by invoking <see cref="Motor.Check" /> on each of the four motor identifiers</summary>
        /// <returns>The number of detected motors</returns>
        public int DetectMotors(bool shouldPrompt = false)
        {
            Logging.Current.Info("SABT: Detecting motors...");

            if (shouldPrompt && !HasDevice)
            {
                ForegroundPrompt.ShowDialog(
                    SLoc.GetValue("SABT_Message_NoDeviceDetected"),
                    "Prompt.Controller.Configuration.png",
                    false
                );
                return 0;
            }

            Connect();

            StartAction(out string action);

            // Detect Assigned Motors
            int detectedMotors = 0;

            foreach (Motor motor in Motors)
            {
                if (motor.Check())
                {
                    detectedMotors++;
                }

                motor.IsAssignable = false;
            }

            Logging.Current.Info("SABT: Detected " + detectedMotors + " motors");

            if (detectedMotors >= 0 && detectedMotors <= 1)
            {
                foreach (Motor motor in Motors)
                {
                    motor.IsAssignable = HasDevice;
                }
            }

            EndAction(action);

            return detectedMotors;
        }

        /// <summary>Identifies system devices that match the expected VID/PID for the controller board (or more specifically, the serial bridge we using on it)</summary>
        /// <returns>A list of <see cref="DeviceInstance" /> instances that match the expected parameters</returns>
        public DeviceInstance[] DetectDevices(bool force = false)
        {
            if (!force && Device != null && Devices?.Length > 0)
            {
                return Devices;
            }

            Logging.Current.Info("SABT: Detecting devices...");

            const string vidPid = "VID_1A86&PID_55D3";

            Regex portPattern = new Regex(@"\((COM\d+)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

            List<DeviceInstance> devices = new List<DeviceInstance>();

            using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                "SELECT Name, Caption, PNPDeviceID FROM Win32_PnPEntity"))
            {
                foreach (ManagementObject mo in searcher.Get())
                {
                    string name = mo["Name"] as string ?? string.Empty;
                    string caption = mo["Caption"] as string ?? string.Empty;
                    string identifier = mo["PNPDeviceID"] as string ?? string.Empty;

                    if (string.IsNullOrWhiteSpace(identifier))
                    {
                        continue;
                    }

                    if (!identifier.Contains(vidPid, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string display = !string.IsNullOrWhiteSpace(name) ? name : caption;
                    Match match = portPattern.Match(display);

                    if (!match.Success)
                    {
                        continue;
                    }

                    devices.Add(new DeviceInstance
                    {
                        Port = match.Groups[1].Value.ToUpperInvariant(),
                        Name = display,
                        Identifier = identifier
                    });
                }
            }

            Devices = devices
                .Where(device => !string.IsNullOrWhiteSpace(device.Port))
                .OrderBy(device => device.Port, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            string selectedPort = Device?.Port;

            if (devices.Count < 1)
            {
                Disconnect();

                Device = null;

                if (_plugin.IsEnabled)
                {
                    Logging.Current.Warn("SABT: Motor controller disappeared while effects were enabled (disabling effects)");

                    _plugin.IsEnabled = false;
                }

                return Devices;
            }

            string storedIdentifier = _plugin.Settings.DeviceIdentifier;

            Device = Devices.FirstOrDefault(device => string.Equals(device.Port, selectedPort, StringComparison.OrdinalIgnoreCase))
                ?? Devices.FirstOrDefault(device => !string.IsNullOrEmpty(storedIdentifier) && string.Equals(device.Identifier, storedIdentifier, StringComparison.OrdinalIgnoreCase))
                ?? Devices.First();

            _plugin.Settings.DeviceIdentifier = _device?.Identifier;

            return Devices;
        }

        public sealed class DeviceInstance
        {
            public string Port { get; set; }
            public string Name { get; set; }
            public string Identifier { get; set; }
        }
    }
}

public sealed class RelayCommand : ICommand
{
    private readonly Action<object> _execute;
    private readonly Predicate<object> _canExecute;

    public RelayCommand(Action<object> execute, Predicate<object> canExecute = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
    }

    public bool CanExecute(object parameter)
        => _canExecute == null || _canExecute(parameter);

    public void Execute(object parameter)
        => _execute(parameter);

    public event EventHandler CanExecuteChanged
    {
        add { CommandManager.RequerySuggested += value; }
        remove { CommandManager.RequerySuggested -= value; }
    }
}
