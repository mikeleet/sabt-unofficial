using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using User.ActiveBeltTensioner;

namespace SABT.FaultTests
{
    /// <summary>A simulated DDSM115 motor on the RS485 bus</summary>
    public sealed class SimulatedMotor
    {
        public byte Identifier;
        public volatile bool IsSilent;
        public byte Mode = 0x01;
        public byte Temperature = 30;
        public short Velocity;
        public volatile int DriveFrames;
        public volatile int ModeFrames;
        public volatile int QueryFrames;
        /// <summary>The next n status (0x74) requests get no reply (the rig's motor 1 misses single replies under load)</summary>
        public volatile int DropQueries;
        public short LastTorque;
        public readonly List<(long ticks, short torque)> TorqueLog = new List<(long, short)>();
    }

    /// <summary>A simulated Waveshare controller: answers frames like the motors do and injects faults on request</summary>
    public sealed class SimulatedBus
    {
        public readonly Dictionary<byte, SimulatedMotor> Motors = new Dictionary<byte, SimulatedMotor>();
        public readonly object Sync = new object();
        public volatile bool IsUnplugged;
        public volatile string PortName = "COM6";
        public string PnpIdentifier = @"USB\VID_1A86&PID_55D3\5A7A012345";
        public double DropRate;
        public double CorruptRate;
        public double WriteTimeoutRate;
        public int Generation;
        public readonly Random Random = new Random(1234);
        public int TotalFrames;

        public SimulatedBus(params byte[] identifiers)
        {
            foreach (byte id in identifiers)
            {
                Motors[id] = new SimulatedMotor { Identifier = id };
            }
        }

        /// <summary>Simulates pulling the USB cable: existing handles start throwing and the port disappears</summary>
        public void Unplug()
        {
            lock (Sync)
            {
                IsUnplugged = true;
                Generation++;
            }
        }

        /// <summary>Simulates plugging the controller back in, optionally on another COM port</summary>
        public void Replug(string portName = null)
        {
            lock (Sync)
            {
                if (portName != null)
                {
                    PortName = portName;
                }

                IsUnplugged = false;
            }
        }

        /// <summary>Returns the reply bytes for a frame (empty when nothing answers)</summary>
        public byte[] Respond(byte[] tx)
        {
            lock (Sync)
            {
                TotalFrames++;

                if (tx.Length != 10 || !Motors.TryGetValue(tx[0], out SimulatedMotor motor) || motor.IsSilent)
                {
                    return new byte[0];
                }

                if (DropRate > 0 && Random.NextDouble() < DropRate)
                {
                    return new byte[0];
                }

                bool isModeFrame = tx[1] == 0xA0;

                if (!isModeFrame && Motor.CalculateChecksum(tx, 9) != tx[9])
                {
                    return new byte[0];
                }

                switch (tx[1])
                {
                    case 0xA0:
                        motor.Mode = tx[9];
                        motor.ModeFrames++;
                        break;
                    case 0x64:
                        short torque = (short)((tx[2] << 8) | tx[3]);
                        motor.LastTorque = torque;
                        motor.DriveFrames++;
                        motor.TorqueLog.Add((System.Diagnostics.Stopwatch.GetTimestamp(), torque));
                        if (motor.TorqueLog.Count > 20000) { motor.TorqueLog.RemoveRange(0, 10000); }
                        break;
                    case 0x74:
                        motor.QueryFrames++;
                        if (motor.DropQueries > 0)
                        {
                            motor.DropQueries--;
                            return new byte[0];
                        }
                        break;
                    default:
                        return new byte[0];
                }

                byte[] rx = new byte[10];
                rx[0] = motor.Identifier;
                rx[1] = motor.Mode;
                rx[4] = (byte)((motor.Velocity >> 8) & 0xFF);
                rx[5] = (byte)(motor.Velocity & 0xFF);
                rx[6] = motor.Temperature;
                rx[7] = 0x10;
                rx[8] = 0x00;
                rx[9] = Motor.CalculateChecksum(rx, 9);

                if (CorruptRate > 0 && Random.NextDouble() < CorruptRate)
                {
                    rx[Random.Next(0, 10)] ^= 0x5A;
                }

                return rx;
            }
        }
    }

    /// <summary>One open handle on the simulated controller; becomes permanently broken when the device is unplugged (like a real stale COM handle)</summary>
    public sealed class SimulatedTransport : ISerialTransport
    {
        private readonly SimulatedBus _bus;
        private readonly ConcurrentQueue<byte> _rx = new ConcurrentQueue<byte>();
        private int _generation;
        private bool _isOpen;

        public SimulatedTransport(SimulatedBus bus, string portName)
        {
            _bus = bus;
            PortName = portName;
        }

        public string PortName { get; }

        /// <summary>Like the real driver, a stale handle still reports open after the device is gone</summary>
        public bool IsOpen => _isOpen;

        private void ThrowIfBroken()
        {
            if (!_isOpen)
            {
                throw new InvalidOperationException("The port is closed.");
            }

            if (_bus.IsUnplugged || _generation != _bus.Generation || _bus.PortName != PortName)
            {
                throw new IOException("A device attached to the system is not functioning.");
            }
        }

        public int BytesToRead
        {
            get { ThrowIfBroken(); return _rx.Count; }
        }

        public void Open()
        {
            lock (_bus.Sync)
            {
                if (_bus.IsUnplugged || _bus.PortName != PortName)
                {
                    throw new IOException("The port '" + PortName + "' does not exist.");
                }

                _generation = _bus.Generation;
                _isOpen = true;
            }
        }

        public static readonly System.Collections.Concurrent.ConcurrentQueue<string> CloseTraces = new System.Collections.Concurrent.ConcurrentQueue<string>();

        public void Close() { if (_isOpen) { CloseTraces.Enqueue("Close " + PortName + " " + Environment.StackTrace); } _isOpen = false; }

        public void Dispose() { if (_isOpen) { CloseTraces.Enqueue("Dispose " + PortName + " " + Environment.StackTrace); } _isOpen = false; }

        public void Write(byte[] buffer, int offset, int count)
        {
            ThrowIfBroken();

            if (_bus.WriteTimeoutRate > 0)
            {
                lock (_bus.Sync)
                {
                    if (_bus.Random.NextDouble() < _bus.WriteTimeoutRate)
                    {
                        throw new TimeoutException("The write timed out.");
                    }
                }
            }

            byte[] frame = new byte[count];
            Array.Copy(buffer, offset, frame, 0, count);

            foreach (byte b in _bus.Respond(frame))
            {
                _rx.Enqueue(b);
            }
        }

        public int ReadByte()
        {
            ThrowIfBroken();

            if (_rx.TryDequeue(out byte b))
            {
                return b;
            }

            Thread.SpinWait(50);

            throw new TimeoutException("The operation has timed out.");
        }

        public void DiscardInBuffer()
        {
            ThrowIfBroken();

            while (_rx.TryDequeue(out _)) { }
        }
    }

    public sealed class SimulatedHardware : IHardwareEnvironment
    {
        private readonly SimulatedBus _bus;
        public volatile bool WmiThrows;
        public volatile int WmiEmptyResults;

        public SimulatedHardware(SimulatedBus bus) { _bus = bus; }

        public string[] GetPortNames()
        {
            return _bus.IsUnplugged ? new[] { "COM1" } : new[] { "COM1", _bus.PortName };
        }

        public List<MotorController.DeviceInstance> EnumerateDevices(string vidPid)
        {
            if (WmiThrows)
            {
                throw new System.Management.ManagementException("Simulated WMI failure");
            }

            if (WmiEmptyResults > 0)
            {
                WmiEmptyResults--;

                return new List<MotorController.DeviceInstance>();
            }

            if (_bus.IsUnplugged)
            {
                return new List<MotorController.DeviceInstance>();
            }

            return new List<MotorController.DeviceInstance>
            {
                new MotorController.DeviceInstance
                {
                    Port = _bus.PortName,
                    Name = "USB-Enhanced-SERIAL CH343 (" + _bus.PortName + ")",
                    Identifier = _bus.PnpIdentifier
                }
            };
        }

        public ISerialTransport CreateTransport(string portName) => new SimulatedTransport(_bus, portName);
    }
}
