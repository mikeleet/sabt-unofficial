using Newtonsoft.Json;
using SimHub;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using WoteverLocalization;

namespace User.ActiveBeltTensioner
{
    public class DeviceSettings : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        private DevicePlugin _plugin;

        private readonly object _profilesLock = new object();

        private bool _isInitialised = false;

        [JsonIgnore]
        public Action Persist { get; set; }

        [JsonIgnore]
        public string DefaultUpshiftingModifiers = "0ms:100% 150ms:100% 300ms:0%";

        public void Initialise(DevicePlugin plugin)
        {
            _plugin = plugin;
            _isInitialised = true;

            ApplyTransition();

            ChangeActiveProfile();
        }
        
        /// <summary>Applies any required settings value transitions, then sets the the stored plugin version for future transitions</summary>
        /// <remarks>This can be used to apply new defaults, merge or migrate properties, change types and scales, etc</remarks>
        public DeviceSettings ApplyTransition()
        {
            string currentVersion = typeof(DevicePlugin).Assembly.GetName().Version.ToString(4) ?? new Version(1, 0).ToString(4);
            string priorVersion = PluginVersion;

            switch (true)
            {
                case bool _ when IsTransitioning(priorVersion, currentVersion, "0.*.*.*", "1.*.*.*"):

                    // TODO: Add any migration logic here for settings values

                    break;

                case bool _ when IsTransitioning(priorVersion, currentVersion, "0.8.*.*", "0.9.*.*"):

                    // TODO: Add any migration logic here for settings values

                    break;
            }

            PluginVersion = currentVersion;

            return this;
        }

        /// <summary>Indicates if these settings are transitioning between the specified plugin versions</summary>
        /// <remarks>Supports wildcard patterns in the version strings like `0.9.*.*` or `1.*.*.*`</remarks>
        private static bool IsTransitioning(string priorVersion, string currentVersion, string priorPattern, string currentPattern)
        {
            return (
                IsVersionMatch(priorVersion, priorPattern) &&
                IsVersionMatch(currentVersion, currentPattern)
            );
        }

        private static bool IsVersionMatch(string version, string wildcardPattern)
        {
            if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(wildcardPattern))
            {
                return false;
            }

            string regexPattern = "^" + Regex.Escape(wildcardPattern).Replace("\\*", ".*") + "$";

            return Regex.IsMatch(
                version,
                regexPattern,
                RegexOptions.CultureInvariant | RegexOptions.IgnoreCase
            );
        }

        private void InvokePropertyChange([CallerMemberName] string name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

            GameTuningProfile profile = GetActiveProfile();

            if (profile is GameTuningProfile)
            {
                profile.SetTuningProperty(
                    name,
                    this.GetType().GetProperty(name)?.GetValue(this)
                );
            }
        }

        private string _pluginVersion = "0.0.0.0";
        public string PluginVersion
        {
            get { return _pluginVersion; }
            set
            {
                if (_pluginVersion != value)
                {
                    _pluginVersion = value;
                    InvokePropertyChange(nameof(PluginVersion));
                }
            }
        }

        private string _deviceIdentifier = null;
        public string DeviceIdentifier
        {
            get { return _deviceIdentifier; }
            set
            {
                if (_deviceIdentifier != value)
                {
                    _deviceIdentifier = value;
                    InvokePropertyChange(nameof(DeviceIdentifier));
                }
            }
        }

        private bool _isAutomaticallySwitching = true;
        public bool IsAutomaticallySwitching
        {
            get { return _isAutomaticallySwitching; }
            set
            {
                if (_isAutomaticallySwitching != value)
                {
                    _isAutomaticallySwitching = value;
                    InvokePropertyChange(nameof(IsAutomaticallySwitching));

                    if (_isAutomaticallySwitching)
                    {
                        ChangeActiveProfile();
                    }
                }
            }
        }

        private int _reducedOutputTemperature = 45;
        public int ReducedOutputTemperature
        {
            get { return _reducedOutputTemperature; }
            set
            {
                value = Math.Min(
                    Math.Max(value, 40),
                    _stoppedOutputTemperature - 1
                );

                if (_reducedOutputTemperature != value)
                {
                    _reducedOutputTemperature = value;
                    InvokePropertyChange(nameof(ReducedOutputTemperature));
                }
            }
        }

        private int _stoppedOutputTemperature = 55;
        public int StoppedOutputTemperature
        {
            get { return _stoppedOutputTemperature; }
            set
            {
                value = Math.Min(
                    Math.Max(value, _reducedOutputTemperature + 1),
                    80
                );

                if (_stoppedOutputTemperature != value)
                {
                    _stoppedOutputTemperature = value;
                    InvokePropertyChange(nameof(StoppedOutputTemperature));
                }
            }
        }

        private double _idleTension = 15.0;
        public double IdleTension
        {
            get { return _idleTension; }
            set
            {
                value = Math.Max(0.0, Math.Min(100.0, value));

                if (Math.Abs(_idleTension - value) > double.Epsilon)
                {
                    _idleTension = value;
                    InvokePropertyChange(nameof(IdleTension));
                }
            }
        }

        private double _retractionTension = 30.0;
        /// <summary>Static tension applied to every belt while retraction is active (via the SABT.RetractBelts / SABT.ToggleRetraction actions)</summary>
        public double RetractionTension
        {
            get { return _retractionTension; }
            set
            {
                double clampedValue = Math.Max(0.0, Math.Min(100.0, value));

                if (Math.Abs(_retractionTension - clampedValue) > double.Epsilon)
                {
                    _retractionTension = clampedValue;
                    InvokePropertyChange(nameof(RetractionTension));
                }
            }
        }

        private double _restingTension = 15.0;
        public double RestingTension
        {
            get { return _restingTension; }
            set
            {
                value = Math.Min(
                    Math.Max(value, 0.0),
                    _maximumTension - _controlStep
                );

                if (Math.Abs(_restingTension - value) > double.Epsilon)
                {
                    _restingTension = value;
                    InvokePropertyChange(nameof(RestingTension));
                }
            }
        }

        private double _maximumTension = 100.0;
        public double MaximumTension
        {
            get { return _maximumTension; }
            set
            {
                value = Math.Min(
                    Math.Max(value, _restingTension + _controlStep),
                    100.0
                );

                if (Math.Abs(_maximumTension - value) > double.Epsilon)
                {
                    _maximumTension = value;
                    InvokePropertyChange(nameof(MaximumTension));
                }
            }
        }

        private double _controlStep = 1.0;
        public double ControlStep
        {
            get { return _controlStep; }
            set
            {
                value = Math.Min(
                    Math.Max(value, 0.1),
                    10.0
                );

                if (Math.Abs(_controlStep - value) > double.Epsilon)
                {
                    _controlStep = value;
                    InvokePropertyChange(nameof(ControlStep));
                }
            }
        }

        private double _seatDegreesFromVertical = 11.0;
        public double SeatDegreesFromVertical
        {
            get { return _seatDegreesFromVertical; }
            set
            {
                double clampedValue = Math.Max(0.0, Math.Min(40.0, value));

                if (_seatDegreesFromVertical != clampedValue)
                {
                    _seatDegreesFromVertical = clampedValue;
                    InvokePropertyChange(nameof(SeatDegreesFromVertical));
                    InvokePropertyChange(nameof(SeatRadiansFromVertical));
                }
            }
        }

        public double SeatRadiansFromVertical
        {
            get { return _seatDegreesFromVertical * (Math.PI / 180.0); }
        }

        private double _waistBeltDegreesFromVertical = -38.5;
        public double WaistBeltDegreesFromVertical
        {
            get { return _waistBeltDegreesFromVertical; }
            set
            {
                double clampedValue = Math.Max(-90.0, Math.Min(0.0, value));

                if (_waistBeltDegreesFromVertical != clampedValue)
                {
                    _waistBeltDegreesFromVertical = clampedValue;
                    InvokePropertyChange(nameof(WaistBeltDegreesFromVertical));
                    InvokePropertyChange(nameof(WaistBeltRadiansFromVertical));
                }
            }
        }

        public double WaistBeltRadiansFromVertical
        {
            get { return _waistBeltDegreesFromVertical * (Math.PI / 180.0); }
        }

        private double _surgeStrength = 100.0;
        public double SurgeStrength
        {
            get { return _surgeStrength; }
            set
            {
                double clampedValue = Math.Max(0.0, Math.Min(200.0, value));

                if (Math.Abs(_surgeStrength - clampedValue) > double.Epsilon)
                {
                    _surgeStrength = clampedValue;
                    InvokePropertyChange(nameof(SurgeStrength));
                }
            }
        }

        private double _swayStrength = 100.0;
        public double SwayStrength
        {
            get { return _swayStrength; }
            set
            {
                double clampedValue = Math.Max(0.0, Math.Min(200.0, value));

                if (Math.Abs(_swayStrength - clampedValue) > double.Epsilon)
                {
                    _swayStrength = clampedValue;
                    InvokePropertyChange(nameof(SwayStrength));
                }
            }
        }

        private double _heaveStrength = 100.0;
        public double HeaveStrength
        {
            get { return _heaveStrength; }
            set
            {
                double clampedValue = Math.Max(0.0, Math.Min(200.0, value));

                if (Math.Abs(_heaveStrength - clampedValue) > double.Epsilon)
                {
                    _heaveStrength = clampedValue;
                    InvokePropertyChange(nameof(HeaveStrength));
                }
            }
        }

        private bool _surgeInverted = false;
        public bool SurgeInverted
        {
            get { return _surgeInverted;  }
            set
            {
                _surgeInverted = value;
                InvokePropertyChange(nameof(SurgeInverted));
            }
        }

        private bool _swayInverted = false;
        public bool SwayInverted
        {
            get { return _swayInverted; }
            set
            {
                _swayInverted = value;
                InvokePropertyChange(nameof(SwayInverted));
            }
        }

        private bool _heaveInverted = false;
        public bool HeaveInverted
        {
            get { return _heaveInverted; }
            set
            {
                _heaveInverted = value;
                InvokePropertyChange(nameof(HeaveInverted));
            }
        }

        private double _minimumSurge = -8.0;
        public double MinimumSurge
        {
            get { return _minimumSurge; }
            set
            {
                if (Math.Abs(_minimumSurge - value) > double.Epsilon)
                {
                    _minimumSurge = Math.Min(value, _maximumSurge);
                    InvokePropertyChange(nameof(MinimumSurge));
                }
            }
        }

        private double _maximumSurge = 25.0;
        public double MaximumSurge
        {
            get { return _maximumSurge; }
            set
            {
                if (Math.Abs(_maximumSurge - value) > double.Epsilon)
                {
                    _maximumSurge = Math.Max(value, _minimumSurge);
                    InvokePropertyChange(nameof(MaximumSurge));
                }
            }
        }

        private double _minimumSway = -25.0;
        public double MinimumSway
        {
            get { return _minimumSway; }
            set
            {
                if (Math.Abs(_minimumSway - value) > double.Epsilon)
                {
                    _minimumSway = Math.Min(value, _maximumSway);
                    InvokePropertyChange(nameof(MinimumSway));
                }
            }
        }

        private double _maximumSway = 25.0;
        public double MaximumSway
        {
            get { return _maximumSway; }
            set
            {
                if (Math.Abs(_maximumSway - value) > double.Epsilon)
                {
                    _maximumSway = Math.Max(value, _minimumSway);
                    InvokePropertyChange(nameof(MaximumSway));
                }
            }
        }

        private double _minimumHeave = -25.0;
        public double MinimumHeave
        {
            get { return _minimumHeave; }
            set
            {
                value = Math.Min(value, _maximumHeave);

                if (Math.Abs(_minimumHeave - value) > double.Epsilon)
                {
                    _minimumHeave = value;
                    InvokePropertyChange(nameof(MinimumHeave));
                }
            }
        }

        private double _maximumHeave = 75.0;
        public double MaximumHeave
        {
            get { return _maximumHeave; }
            set
            {
                value = Math.Max(value, _minimumHeave);

                if (Math.Abs(_maximumHeave - value) > double.Epsilon)
                {
                    _maximumHeave = value;
                    InvokePropertyChange(nameof(MaximumHeave));
                }
            }
        }

        private double _leftWaistStrength = 100.0;
        public double LeftWaistStrength
        {
            get { return _leftWaistStrength; }
            set
            {
                double clampedValue = Math.Max(0.0, Math.Min(100.0, value));
                if (Math.Abs(_leftWaistStrength - clampedValue) > double.Epsilon)
                {
                    _leftWaistStrength = clampedValue;
                    InvokePropertyChange(nameof(LeftWaistStrength));
                }
            }
        }

        private double _rightWaistStrength = 100.0;
        public double RightWaistStrength
        {
            get { return _rightWaistStrength; }
            set
            {
                double clampedValue = Math.Max(0.0, Math.Min(100.0, value));
                if (Math.Abs(_rightWaistStrength - clampedValue) > double.Epsilon)
                {
                    _rightWaistStrength = clampedValue;
                    InvokePropertyChange(nameof(RightWaistStrength));
                }
            }
        }

        private double _leftShoulderStrength = 100.0;
        public double LeftShoulderStrength
        {
            get { return _leftShoulderStrength; }
            set
            {
                double clampedValue = Math.Max(0.0, Math.Min(100.0, value));
                if (Math.Abs(_leftShoulderStrength - clampedValue) > double.Epsilon)
                {
                    _leftShoulderStrength = clampedValue;
                    InvokePropertyChange(nameof(LeftShoulderStrength));
                }
            }
        }

        private double _rightShoulderStrength = 100.0;
        public double RightShoulderStrength
        {
            get { return _rightShoulderStrength; }
            set
            {
                double clampedValue = Math.Max(0.0, Math.Min(100.0, value));
                if (Math.Abs(_rightShoulderStrength - clampedValue) > double.Epsilon)
                {
                    _rightShoulderStrength = clampedValue;
                    InvokePropertyChange(nameof(RightShoulderStrength));
                }
            }
        }

        private double _smoothingFactor = 10.0;
        public double SmoothingFactor
        {
            get { return _smoothingFactor; }
            set
            {
                // Above ~90% the smoothing filter barely moves; above 100% it becomes unstable (old-format files used 0-1000)
                value = double.IsNaN(value) ? 10.0 : Math.Max(0.0, Math.Min(75.0, value));

                if (Math.Abs(_smoothingFactor - value) > double.Epsilon)
                {
                    _smoothingFactor = value;
                    InvokePropertyChange(nameof(SmoothingFactor));
                }
            }
        }

        private double _engineStrength = 0.0;
        public double EngineStrength
        {
            get { return _engineStrength; }
            set
            {
                value = Math.Max(0.0, Math.Min(100.0, value));

                if (Math.Abs(_engineStrength - value) > double.Epsilon)
                {
                    _engineStrength = value;
                    InvokePropertyChange(nameof(EngineStrength));
                }
            }
        }

        private double _upshiftingStrength = 0.0;
        public double UpshiftingStrength
        {
            get { return _upshiftingStrength; }
            set
            {
                value = Math.Max(0.0, Math.Min(100.0, value));

                if (Math.Abs(_upshiftingStrength - value) > double.Epsilon)
                {
                    _upshiftingStrength = value;
                    InvokePropertyChange(nameof(UpshiftingStrength));
                }
            }
        }

        private string _upshiftingModifiers = null;
        public string UpshiftingModifiers
        {
            get {
                _upshiftingModifiers = _upshiftingModifiers ?? DefaultUpshiftingModifiers;

                return _upshiftingModifiers;
            }
            set
            {
                if (_upshiftingModifiers != value)
                {
                    _upshiftingModifiers = value;
                    _parsedUpshiftingModifiers = null;
                    InvokePropertyChange(nameof(UpshiftingModifiers));
                    InvokePropertyChange(nameof(AreUpshiftingModifiersValid));
                }
            }
        }

        private (int timeOffset, int tensionModifier)[] _parsedUpshiftingModifiers = null;
        [JsonIgnore]
        public (int timeOffset, int tensionModifier)[] ParsedUpshiftingModifiers {
            get {
                if (_parsedUpshiftingModifiers == null)
                {
                    _parsedUpshiftingModifiers = DevicePlugin.ParseUpshiftingModifiers(UpshiftingModifiers);
                }

                return _parsedUpshiftingModifiers;
            }
        }

        [JsonIgnore]
        public bool AreUpshiftingModifiersValid => DevicePlugin.ValidateUpshiftingModifiers(UpshiftingModifiers);

        private bool _showSurgePlot = true;
        public bool ShowSurgePlot
        {
            get { return _showSurgePlot; }
            set
            {
                if (_showSurgePlot != value)
                {
                    _showSurgePlot = value;
                    InvokePropertyChange(nameof(ShowSurgePlot));
                }
            }
        }

        private bool _showSwayPlot = true;
        public bool ShowSwayPlot
        {
            get { return _showSwayPlot; }
            set
            {
                if (_showSwayPlot != value)
                {
                    _showSwayPlot = value;
                    InvokePropertyChange(nameof(ShowSwayPlot));
                }
            }
        }

        private bool _showHeavePlot = true;
        public bool ShowHeavePlot
        {
            get { return _showHeavePlot; }
            set
            {
                if (_showHeavePlot != value)
                {
                    _showHeavePlot = value;
                    InvokePropertyChange(nameof(ShowHeavePlot));
                }
            }
        }

        private bool _showTorquePlot = true;
        public bool ShowTorquePlot
        {
            get { return _showTorquePlot; }
            set
            {
                if (_showTorquePlot != value)
                {
                    _showTorquePlot = value;
                    InvokePropertyChange(nameof(ShowTorquePlot));
                }
            }
        }

        private bool _showThermalPlot = true;
        public bool ShowThermalPlot
        {
            get { return _showThermalPlot; }
            set
            {
                if (_showThermalPlot != value)
                {
                    _showThermalPlot = value;
                    InvokePropertyChange(nameof(ShowThermalPlot));
                }
            }
        }

        private double _telemetryGraphHeight = 500.0;
        public double TelemetryGraphHeight
        {
            get { return _telemetryGraphHeight; }
            set
            {
                double clampedValue = Math.Max(200.0, Math.Min(1200.0, value));

                if (_telemetryGraphHeight != clampedValue)
                {
                    _telemetryGraphHeight = clampedValue;
                    InvokePropertyChange(nameof(TelemetryGraphHeight));
                }
            }
        }

        private bool _isAutoReconnectEnabled = true;
        /// <summary>Whether the plugin should try to re-establish motor communication (and re-enable effects) after a connection loss</summary>
        public bool IsAutoReconnectEnabled
        {
            get { return _isAutoReconnectEnabled; }
            set
            {
                if (_isAutoReconnectEnabled != value)
                {
                    _isAutoReconnectEnabled = value;
                    InvokePropertyChange(nameof(IsAutoReconnectEnabled));
                }
            }
        }

        private double _autoReconnectDelay = 1.0;
        /// <summary>Seconds to wait before the first auto-reconnect attempt (doubled after each failed attempt, up to 30 s)</summary>
        public double AutoReconnectDelay
        {
            get { return _autoReconnectDelay; }
            set
            {
                double clampedValue = Math.Max(0.5, Math.Min(30.0, value));

                if (Math.Abs(_autoReconnectDelay - clampedValue) > double.Epsilon)
                {
                    _autoReconnectDelay = clampedValue;
                    InvokePropertyChange(nameof(AutoReconnectDelay));
                }
            }
        }

        private double _autoReconnectAttempts = 0.0;
        /// <summary>Number of auto-reconnect attempts before giving up (0 = keep trying; the wait doubles per attempt up to 30 s)</summary>
        public double AutoReconnectAttempts
        {
            get { return _autoReconnectAttempts; }
            set
            {
                double clampedValue = Math.Round(Math.Max(0.0, Math.Min(20.0, value)));

                if (Math.Abs(_autoReconnectAttempts - clampedValue) > double.Epsilon)
                {
                    _autoReconnectAttempts = clampedValue;
                    InvokePropertyChange(nameof(AutoReconnectAttempts));
                }
            }
        }

        private bool _startAutomatically = false;
        /// <summary>Enable effects automatically when SimHub starts, once the controller and a mapped motor respond (old fork behaviour)</summary>
        public bool StartAutomatically
        {
            get { return _startAutomatically; }
            set
            {
                if (_startAutomatically != value)
                {
                    _startAutomatically = value;
                    InvokePropertyChange(nameof(StartAutomatically));
                }
            }
        }

        private bool _suppressActivationWarning = false;
        /// <summary>Skip the 'belts will tension' confirmation when effects are enabled (old fork behaviour)</summary>
        public bool SuppressActivationWarning
        {
            get { return _suppressActivationWarning; }
            set
            {
                if (_suppressActivationWarning != value)
                {
                    _suppressActivationWarning = value;
                    InvokePropertyChange(nameof(SuppressActivationWarning));
                }
            }
        }

        private bool _isAdaptiveNormalizationEnabled = false;
        /// <summary>Scale each axis by its recent peak instead of the fixed limits (old fork 'Auto-Calibrate v2'): strong for slow cars, not clipped for fast ones</summary>
        public bool IsAdaptiveNormalizationEnabled
        {
            get { return _isAdaptiveNormalizationEnabled; }
            set
            {
                if (_isAdaptiveNormalizationEnabled != value)
                {
                    _isAdaptiveNormalizationEnabled = value;
                    InvokePropertyChange(nameof(IsAdaptiveNormalizationEnabled));
                }
            }
        }

        private double _adaptiveHalfLife = 2.5;
        /// <summary>Seconds for a remembered peak to decay to half</summary>
        public double AdaptiveHalfLife
        {
            get { return _adaptiveHalfLife; }
            set
            {
                double clampedValue = Math.Max(0.5, Math.Min(30.0, value));

                if (Math.Abs(_adaptiveHalfLife - clampedValue) > double.Epsilon)
                {
                    _adaptiveHalfLife = clampedValue;
                    InvokePropertyChange(nameof(AdaptiveHalfLife));
                }
            }
        }

        private double _adaptiveFloor = 2.0;
        /// <summary>The smallest peak (m/s²) an axis is scaled by, so sensor noise is never amplified to full tension</summary>
        public double AdaptiveFloor
        {
            get { return _adaptiveFloor; }
            set
            {
                double clampedValue = Math.Max(0.5, Math.Min(20.0, value));

                if (Math.Abs(_adaptiveFloor - clampedValue) > double.Epsilon)
                {
                    _adaptiveFloor = clampedValue;
                    InvokePropertyChange(nameof(AdaptiveFloor));
                }
            }
        }

        private bool _isRunawayProtectionEnabled = true;
        /// <summary>Whether effects are disabled when a motor spins freely (belt, clamp or cord failure)</summary>
        public bool IsRunawayProtectionEnabled
        {
            get { return _isRunawayProtectionEnabled; }
            set
            {
                if (_isRunawayProtectionEnabled != value)
                {
                    _isRunawayProtectionEnabled = value;
                    InvokePropertyChange(nameof(IsRunawayProtectionEnabled));
                }
            }
        }

        private double _runawaySpeed = 150.0;
        /// <summary>Motor speed (rpm) treated as free-spinning when sustained</summary>
        public double RunawaySpeed
        {
            get { return _runawaySpeed; }
            set
            {
                double clampedValue = Math.Max(50.0, Math.Min(330.0, value));

                if (Math.Abs(_runawaySpeed - clampedValue) > double.Epsilon)
                {
                    _runawaySpeed = clampedValue;
                    InvokePropertyChange(nameof(RunawaySpeed));
                }
            }
        }

        private double _runawayDuration = 1.5;
        /// <summary>Seconds the speed must stay above <see cref="RunawaySpeed"/> to trip</summary>
        public double RunawayDuration
        {
            get { return _runawayDuration; }
            set
            {
                double clampedValue = Math.Max(0.25, Math.Min(5.0, value));

                if (Math.Abs(_runawayDuration - clampedValue) > double.Epsilon)
                {
                    _runawayDuration = clampedValue;
                    InvokePropertyChange(nameof(RunawayDuration));
                }
            }
        }

        private double _runawayRevolutions = 10.0;
        /// <summary>Revolutions in one direction without stopping that trip the protection</summary>
        public double RunawayRevolutions
        {
            get { return _runawayRevolutions; }
            set
            {
                double clampedValue = Math.Max(2.0, Math.Min(50.0, value));

                if (Math.Abs(_runawayRevolutions - clampedValue) > double.Epsilon)
                {
                    _runawayRevolutions = clampedValue;
                    InvokePropertyChange(nameof(RunawayRevolutions));
                }
            }
        }

        public string ActiveProfileKey
        {
            get
            {
                GameTuningProfile active = GetActiveProfile();
                return active != null ? active.GetKey() : null;
            }
        }

        public ObservableCollection<MotorConfiguration> MotorConfigurations { get; set; } = new ObservableCollection<MotorConfiguration>();

        public ObservableCollection<GameTuningProfile> Profiles { get; set; } = new ObservableCollection<GameTuningProfile>();

        /// <summary>Adds the given <see cref="GameTuningProfile" /> instance to our collection of profiles</summary>
        public void AddProfile(GameTuningProfile profile)
        {
            if (profile == null)
            {
                return;
            }

            if (profile.Game == String.Empty)
            {
                return;
            }

            lock (_profilesLock)
            {
                Profiles.Add(profile);
            }

            ChangeActiveProfile(profile);
        }

        /// <summary>Removes the given <see cref="GameTuningProfile" /> instance from our collection of profiles</summary>
        public void RemoveProfile(GameTuningProfile profile)
        {
            lock (_profilesLock)
            {
                Profiles.Remove(profile);
            }

            ChangeActiveProfile();
        }

        /// <summary>Creates a <see cref="GameTuningProfile" /> instance for the given game and vehicle</summary>
        public GameTuningProfile CreateProfile(string game, string vehicle)
        {
            return GameTuningProfile.Make(this, game, vehicle);
        }

        /// <summary>Clones the given <see cref="GameTuningProfile" /> instance, overwriting its game and vehicle with those given</summary>
        public GameTuningProfile CloneProfile(GameTuningProfile profile, string game, string vehicle)
        {
            return profile == null ? null : profile.Clone(game, vehicle);
        }

        /// <summary>Applies the given <see cref="GameTuningProfile" /> instance properties to the current settings properties and marks it as active</summary>
        public void LoadProfile(GameTuningProfile profile)
        {
            Logging.Current.Info($"SABT: Loading profile '{profile.GetKey()}'...");

            for (int i = 0; i < Profiles.Count; i++)
            {
                Profiles[i].IsActive = false;
            }

            Persist?.Invoke();

            MinimumSurge = profile.MinimumSurge;
            MaximumSurge = profile.MaximumSurge;
            MinimumSway = profile.MinimumSway;
            MaximumSway = profile.MaximumSway;
            MinimumHeave = profile.MinimumHeave;
            MaximumHeave = profile.MaximumHeave;
            SurgeStrength = profile.SurgeStrength;
            SwayStrength = profile.SwayStrength;
            HeaveStrength = profile.HeaveStrength;
            SurgeInverted = profile.SurgeInverted;
            SwayInverted = profile.SwayInverted;
            HeaveInverted = profile.HeaveInverted;
            SmoothingFactor = profile.SmoothingFactor;
            EngineStrength = profile.EngineStrength;
            UpshiftingStrength = profile.UpshiftingStrength;
            UpshiftingModifiers = profile.UpshiftingModifiers ?? DefaultUpshiftingModifiers;

            profile.IsActive = true;

            InvokePropertyChange(nameof(ActiveProfileKey));
        }

        /// <summary>Returns the <see cref="GameTuningProfile" /> instance that is currently marked as active</summary>
        public GameTuningProfile GetActiveProfile()
        {
            lock (_profilesLock)
            {
                for (int i = Profiles.Count - 1; i >= 0; i--)
                {
                    if (Profiles[i].IsActive)
                    {
                        return Profiles[i];
                    }
                }
            }

            return null;
        }

        /// <summary>Returns the <see cref="GameTuningProfile" /> that matches the given game and vehicle; optionally returning the default if none are found</summary>
        public GameTuningProfile FindProfile(string game, string vehicle, bool useDefault = false)
        {
            lock (_profilesLock)
            {
                for (int i = Profiles.Count - 1; i >= 0; i--)
                {
                    if (Profiles[i].Matches(game, vehicle))
                    {
                        return Profiles[i];
                    }
                }

                if (useDefault && Profiles.Count > 0)
                {
                    for (int i = Profiles.Count - 1; i >= 0; i--)
                    {
                        if (Profiles[i].Matches(string.Empty, string.Empty))
                        {
                            return Profiles[i];
                        }
                    }
                }
            }

            return null;
        }

        /// <summary>Refreshes the active profile, loading whichever matches the current (or given) game and vehicle</summary>
        public GameTuningProfile ChangeActiveProfile(GameTuningProfile profile = null)
        {
            if (!_isInitialised || _plugin == null)
            {
                return null;
            }

            lock (_profilesLock)
            {
                CleanProfiles();

                // Use Given Profile
                if (profile != null)
                {
                    for (int i = 0; i < Profiles.Count; i++)
                    {
                        if (Profiles[i] == profile)
                        {
                            LoadProfile(profile);

                            return profile;
                        }
                    }
                }

                // Use Game & Vehicle Profile
                profile = FindProfile(_plugin.CurrentGame, _plugin.CurrentVehicle);

                if (profile is GameTuningProfile)
                {
                    LoadProfile(profile);

                    return profile;
                }

                // Use Game Profile (Or Default)
                profile = FindProfile(_plugin.CurrentGame, string.Empty, true);

                if (profile is GameTuningProfile)
                {
                    LoadProfile(profile);

                    return profile;
                }

                // Create Default Profile
                profile = CreateProfile(string.Empty, string.Empty);

                Profiles.Insert(0, profile);

                return profile;
            }
        }

        /// <summary>Adds imported profiles (upstream issue #121); profiles matching an existing game/vehicle are replaced only when <paramref name="overwrite"/> is set</summary>
        /// <returns>The number of profiles added, replaced and skipped</returns>
        public (int added, int replaced, int skipped) ImportProfiles(IEnumerable<ProfileRecord> records, bool overwrite)
        {
            int added = 0, replaced = 0, skipped = 0;

            lock (_profilesLock)
            {
                foreach (ProfileRecord record in records)
                {
                    GameTuningProfile incoming = ProfileTransfer.ToProfile(record);
                    GameTuningProfile existing = Profiles.FirstOrDefault(p => p.GetKey() == incoming.GetKey());

                    if (existing != null)
                    {
                        if (!overwrite)
                        {
                            skipped++;

                            continue;
                        }

                        foreach (string name in ProfileTransfer.TuningPropertyNames)
                        {
                            existing.SetTuningProperty(name, typeof(GameTuningProfile).GetProperty(name).GetValue(incoming));
                        }

                        if (!existing.IsDefault)
                        {
                            existing.GameLabel = incoming.GameLabel;
                            existing.VehicleLabel = incoming.VehicleLabel;
                        }

                        replaced++;

                        continue;
                    }

                    if (incoming.IsDefault)
                    {
                        skipped++;

                        continue;
                    }

                    Profiles.Add(incoming);
                    added++;
                }
            }

            Logging.Current.Info($"SABT: Imported profiles ({added} added, {replaced} replaced, {skipped} skipped)");

            GameTuningProfile active = GetActiveProfile();

            ChangeActiveProfile(active);

            Persist?.Invoke();

            return (added, replaced, skipped);
        }

        /// <summary>Sorts and deduplicates the profiles collection</summary>
        private void CleanProfiles()
        {
            // Identify & Remove Duplicate Profiles
            HashSet<string> keys = new HashSet<string>(StringComparer.Ordinal);

            for (int i = Profiles.Count - 1; i >= 0; i--)
            {
                if (!keys.Add(Profiles[i].GetKey()))
                {
                    Profiles.RemoveAt(i);
                }
            }

            // Sort By Game Label, Then Vehicle Label
            var sorted = Profiles
                .OrderBy(p => !p.IsDefault)
                .ThenBy(p => p.GameLabel, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.VehicleLabel, StringComparer.OrdinalIgnoreCase)
                .ToList();

            for (int i = 0; i < sorted.Count; i++)
            {
                int p = Profiles.IndexOf(sorted[i]);
                if (p != i)
                {
                    Profiles.Move(p, i);
                }
            }
        }
    }

    /// <summary>A representation of the tuning parameters making up a game (and optionnaly vehicle) profile</summary>
    public class GameTuningProfile : INotifyPropertyChanged
    {
        private const string _wildcardSymbol = "✱";

        public event PropertyChangedEventHandler PropertyChanged;

        private void InvokePropertyChange([CallerMemberName] string name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        public bool IsDefault { get; }

        public bool IsNotDefault {
            get { return !IsDefault; }
        }
        
        public string Game { get; }
        public string GameLabel { get; set; }
        
        public string Vehicle { get; }
        public string VehicleLabel { get; set; }

        private bool _isActive;
        public bool IsActive
        {
            get { return _isActive; }
            set
            {
                if (_isActive != value)
                {
                    _isActive = value;
                    InvokePropertyChange(nameof(IsActive));
                }
            }
        }

        public double MinimumSurge { get; set; }
        public double MaximumSurge { get; set; }
        public double MinimumSway { get; set; }
        public double MaximumSway { get; set; }
        public double MinimumHeave { get; set; }
        public double MaximumHeave { get; set; }
        public double SurgeStrength { get; set; }
        public double SwayStrength { get; set; }
        public double HeaveStrength { get; set; }
        public bool SurgeInverted { get; set; }
        public bool SwayInverted { get; set; }
        public bool HeaveInverted { get; set; }
        public double SmoothingFactor { get; set; }
        public double EngineStrength { get; set; }
        public double UpshiftingStrength { get; set; }
        public string UpshiftingModifiers { get; set; }

        public GameTuningProfile(string game, string vehicle, bool promptForLabels = false)
        {
            Game = game;
            Vehicle = vehicle;
            IsDefault = (game == string.Empty && vehicle == string.Empty);

            if (promptForLabels)
            {
                if (game == string.Empty)
                {
                    GameLabel = _wildcardSymbol;
                }
                else
                {
                    string gameLabel = ForegroundPrompt.ShowDialog(
                        SLoc.GetValue("SABT_Message_AlterGameName"),
                        "Prompt.Car.png",
                        PrettifyLabelPart(game)
                    );

                    GameLabel = string.IsNullOrEmpty(gameLabel) ? PrettifyLabelPart(game) : gameLabel;
                }

                if (vehicle == string.Empty)
                {
                    VehicleLabel = _wildcardSymbol;
                }
                else
                {
                    string vehicleLabel = ForegroundPrompt.ShowDialog(
                        SLoc.GetValue("SABT_Message_AlterVehicleName"),
                        "Prompt.Car.png",
                        PrettifyLabelPart(vehicle)
                    );

                    VehicleLabel = string.IsNullOrEmpty(vehicleLabel) ? PrettifyLabelPart(vehicle) : vehicleLabel;
                }
            }
        }

        /// <summary>Returns a new <see cref="GameTuningProfile" /> instance for the given game and vehicle, applying the current global settings as its base values</summary>
        public static GameTuningProfile Make(DeviceSettings settings, string game, string vehicle)
        {
            return new GameTuningProfile(game, vehicle, true)
            {
                IsActive = false,

                MinimumSurge = settings.MinimumSurge,
                MaximumSurge = settings.MaximumSurge,
                MinimumSway = settings.MinimumSway,
                MaximumSway = settings.MaximumSway,
                MinimumHeave = settings.MinimumHeave,
                MaximumHeave = settings.MaximumHeave,
                SurgeStrength = settings.SurgeStrength,
                SwayStrength = settings.SwayStrength,
                HeaveStrength = settings.HeaveStrength,
                SurgeInverted = settings.SurgeInverted,
                SwayInverted = settings.SwayInverted,
                HeaveInverted = settings.HeaveInverted,
                SmoothingFactor = settings.SmoothingFactor,
                EngineStrength = settings.EngineStrength,
                UpshiftingStrength = settings.UpshiftingStrength,
                UpshiftingModifiers = settings.UpshiftingModifiers
            };
        }

        /// <summary>Returns a new <see cref="GameTuningProfile" /> instance for the given game and vehicle, applying the current instance properties as its base values</summary>
        public GameTuningProfile Clone(string game, string vehicle)
        {
            return new GameTuningProfile(game, vehicle, true)
            {
                IsActive = false,

                MinimumSurge = this.MinimumSurge,
                MaximumSurge = this.MaximumSurge,
                MinimumSway = this.MinimumSway,
                MaximumSway = this.MaximumSway,
                MinimumHeave = this.MinimumHeave,
                MaximumHeave = this.MaximumHeave,
                SurgeStrength = this.SurgeStrength,
                SwayStrength = this.SwayStrength,
                HeaveStrength = this.HeaveStrength,
                SurgeInverted = this.SurgeInverted,
                SwayInverted = this.SwayInverted,
                HeaveInverted = this.HeaveInverted,
                SmoothingFactor = this.SmoothingFactor,
                EngineStrength = this.EngineStrength,
                UpshiftingStrength = this.UpshiftingStrength,
                UpshiftingModifiers = this.UpshiftingModifiers
            };
        }

        /// <summary>Indicates if the given game and vehicle match the current instance</summary>
        public bool Matches(string game, string vehicle)
        {
            return (
                string.Equals(SimplifyKeyPart(Game), SimplifyKeyPart(game), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(SimplifyKeyPart(Vehicle), SimplifyKeyPart(vehicle), StringComparison.OrdinalIgnoreCase)
            );
        }

        /// <summary>Returns a string key representing this instance's game and vehicle associations</summary>
        public string GetKey()
        {
            return $"{SimplifyKeyPart(Game)}|{SimplifyKeyPart(Vehicle)}";
        }

        /// <summary>Sets the property matching the given name to the given value, if it exists and is writable</summary>
        public void SetTuningProperty(string name, object value)
        {
            var property = this.GetType().GetProperty(name);

            if (property != null && property.CanWrite)
            {
                property.SetValue(this, value);
            }
        }

        /// <summary>Returns a cleaned-up version of the given (highly variable) game or vehicle name string reported by SimHub</summary>
        private static string PrettifyLabelPart(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return _wildcardSymbol;
            }

            value = value.Trim();

            StringBuilder words = new StringBuilder(value.Length * 2);

            bool hasPreviousAlphaNumeric = false;
            bool previousWasLower = false;
            bool previousWasUpper = false;
            bool previousWasDigit = false;

            for (int i = 0; i < value.Length; i++)
            {
                char current = value[i];

                if (!char.IsLetterOrDigit(current))
                {
                    if (words.Length > 0 && words[words.Length - 1] != ' ')
                    {
                        words.Append(' ');
                    }

                    hasPreviousAlphaNumeric = false;
                    previousWasLower = false;
                    previousWasUpper = false;
                    previousWasDigit = false;
                    continue;
                }

                bool currentIsLetter = char.IsLetter(current);
                bool currentIsLower = currentIsLetter && char.IsLower(current);
                bool currentIsUpper = currentIsLetter && char.IsUpper(current);
                bool currentIsDigit = char.IsDigit(current);

                if (hasPreviousAlphaNumeric)
                {
                    bool splitBeforeCurrent = (
                        (previousWasLower && currentIsUpper) ||
                        (previousWasDigit && !currentIsDigit) ||
                        (!previousWasDigit && currentIsDigit)
                    );

                    if (splitBeforeCurrent && words.Length > 0 && words[words.Length - 1] != ' ')
                    {
                        words.Append(' ');
                    }
                }

                words.Append(current);

                hasPreviousAlphaNumeric = true;
                previousWasLower = currentIsLower;
                previousWasUpper = currentIsUpper;
                previousWasDigit = currentIsDigit;
            }

            string separated = words.ToString().Trim();

            if (string.IsNullOrWhiteSpace(separated))
            {
                return "*";
            }

            return CultureInfo.CurrentCulture.TextInfo.ToTitleCase(
                separated.ToLowerInvariant()
            );
        }

        /// <summary>Returns a simplified version of the given (highly variable) game or vehicle name string reported by SimHub</summary>
        private static string SimplifyKeyPart(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "*";
            }

            value = value.Trim();

            StringBuilder simplified = new StringBuilder(value.Length);

            for (int i = 0; i < value.Length; i++)
            {
                char current = value[i];

                if (char.IsLetterOrDigit(current))
                {
                    simplified.Append(char.ToLowerInvariant(current));
                }
            }

            return simplified.ToString();
        }
    }

    /// <summary>A wrapper for the <see cref="Motor" /> configuration, allowing it to be stored and restored as part of the plugin settings</summary>
    public class MotorConfiguration : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        private void InvokePropertyChange([CallerMemberName] string name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        public byte Identifier { get; set; }

        private byte _mapping = Motor.MotorMapping.Unused.Key;
        public byte Mapping
        {
            get { return _mapping; }
            set
            {
                if (_mapping != value)
                {
                    _mapping = value;
                    InvokePropertyChange(nameof(Mapping));
                }
            }
        }

        private byte _direction = Motor.MotorDirection.Clockwise.Key;
        public byte Direction
        {
            get { return _direction; }
            set
            {
                if (_direction != value)
                {
                    _direction = value;
                    InvokePropertyChange(nameof(Direction));
                }
            }
        }
    }
}
