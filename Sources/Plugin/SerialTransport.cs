using System;
using System.Collections.Generic;
using System.IO.Ports;
using System.Management;
using System.Text.RegularExpressions;

namespace User.ActiveBeltTensioner
{
    /// <summary>The byte-level serial operations the <see cref="MotorController" /> needs; abstracted so faults can be simulated in tests</summary>
    public interface ISerialTransport : IDisposable
    {
        string PortName { get; }
        bool IsOpen { get; }
        int BytesToRead { get; }
        void Open();
        void Close();
        void Write(byte[] buffer, int offset, int count);
        /// <summary>Reads one byte; throws <see cref="TimeoutException" /> when nothing arrives within the read timeout</summary>
        int ReadByte();
        void DiscardInBuffer();
    }

    /// <summary>Access to the serial ports and USB devices of the host</summary>
    public interface IHardwareEnvironment
    {
        string[] GetPortNames();
        /// <summary>Returns the serial devices whose PnP identifier contains the given VID/PID</summary>
        List<MotorController.DeviceInstance> EnumerateDevices(string vidPid);
        ISerialTransport CreateTransport(string portName);
    }

    /// <summary>The real <see cref="SerialPort" /> implementation</summary>
    public sealed class SystemSerialTransport : ISerialTransport
    {
        private readonly SerialPort _port;

        public SystemSerialTransport(string portName)
        {
            _port = new SerialPort(portName, 115200)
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

        public string PortName => _port.PortName;
        public bool IsOpen => _port.IsOpen;
        public int BytesToRead => _port.BytesToRead;
        public void Open() => _port.Open();
        public void Close() => _port.Close();
        public void Write(byte[] buffer, int offset, int count) => _port.Write(buffer, offset, count);
        public int ReadByte() => _port.ReadByte();
        public void DiscardInBuffer() => _port.DiscardInBuffer();
        public void Dispose() => _port.Dispose();
    }

    /// <summary>The real host: <see cref="SerialPort.GetPortNames" /> and WMI (Win32_PnPEntity) device enumeration</summary>
    public sealed class SystemHardwareEnvironment : IHardwareEnvironment
    {
        private static readonly Regex _portPattern = new Regex(@"\((COM\d+)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public string[] GetPortNames() => SerialPort.GetPortNames();

        public ISerialTransport CreateTransport(string portName) => new SystemSerialTransport(portName);

        public List<MotorController.DeviceInstance> EnumerateDevices(string vidPid)
        {
            var devices = new List<MotorController.DeviceInstance>();

            using (ManagementObjectSearcher searcher = new ManagementObjectSearcher("SELECT Name, Caption, PNPDeviceID FROM Win32_PnPEntity"))
            {
                foreach (ManagementObject mo in searcher.Get())
                {
                    string name = mo["Name"] as string ?? string.Empty;
                    string caption = mo["Caption"] as string ?? string.Empty;
                    string identifier = mo["PNPDeviceID"] as string ?? string.Empty;

                    if (string.IsNullOrWhiteSpace(identifier) || identifier.IndexOf(vidPid, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    string display = !string.IsNullOrWhiteSpace(name) ? name : caption;
                    Match match = _portPattern.Match(display);

                    if (!match.Success)
                    {
                        continue;
                    }

                    devices.Add(new MotorController.DeviceInstance
                    {
                        Port = match.Groups[1].Value.ToUpperInvariant(),
                        Name = display,
                        Identifier = identifier
                    });
                }
            }

            return devices;
        }
    }
}
