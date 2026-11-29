using GameReaderCommon;
using Newtonsoft.Json.Linq;
using OxyPlot;
using OxyPlot.Annotations;
using OxyPlot.Axes;
using OxyPlot.Series;
using SimHub;
using SimHub.Plugins;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WoteverCommon.RawInput.Win32;
using WoteverLocalization;


namespace User.ActiveBeltTensioner
{
    [PluginDescription("A control panel for the 'Simple Active Belt Tensioner' (unofficial v2 build)")]
    [PluginAuthor("George Wilkins")]
    [PluginName("Simple Active Belt Tensioner")]
    public class DevicePlugin : IPlugin, IDataPlugin, IWPFSettingsV2, IReusable, INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        protected void OnPropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        public DeviceSettings Settings;

        public PluginManager PluginManager { get; set; }

        public ImageSource PictureIcon => new BitmapImage(new Uri("pack://application:,,,/User.ActiveBeltTensioner;component/Graphics/MenuIcon.png", UriKind.Absolute));

        public string LeftMenuTitle => SLoc.GetValue("SABT_Plugin");

        public MotorController MotorController;

        public int SelectedTabIndex { get; set; } = 0;

        private static string _settingsName = "SimpleActiveBeltTensioner";

        private readonly object _motorControllerLock = new object();
        private readonly object _telemetryLock = new object();
        private readonly object _persistLock = new object();
        private int _consecutiveLoopErrors = 0;

        /// <summary>Control loop counters for diagnostics/tests: [0] enabled-check passes, [1] disabled, [2] torque sends</summary>
        internal readonly long[] LoopCounters = new long[4];
        private const int _maximumConsecutiveLoopErrors = 200;
        private volatile bool _isEnding = false;
        private TelemetrySnapshot _latestTelemetry;

        private PhysicsForceCalculator _physicsCalculator;
        private Stopwatch _controlLoopStopwatch;

        private readonly AutoResetEvent _hasTelemetryArrived = new AutoResetEvent(false);
        private const int _controlLoopInterval = 3; // Milliseconds;
        private const int _automaticTuningUpdateInterval = 16; // Milliseconds (~60FPS)
        private Thread _controlThread;
        private volatile bool _runControlLoop = false;

        private volatile bool _isEnabled = false;
        private volatile bool _hasBeenInactive = true;
        private volatile bool _hasBypassedActivationWarning = false;

        public bool IsEnabled
        {
            get { return _isEnabled; }
            set
            {
                if (_isEnabled != value)
                {
                    _isEnabled = value;
                    OnPropertyChanged(nameof(IsEnabled));

                    if (_isEnabled)
                    {
                        DoWithoutWaiting(devicePlugin =>
                        {
                            devicePlugin.MotorController?.Connect();
                        });
                    }
                    else
                    {
                        DoWithoutWaiting(devicePlugin =>
                        {
                            devicePlugin.MotorController?.Stop();
                        });

                        _hasBeenInactive = true;

                        IsRetracting = false;
                    }
                }
            }
        }

        private volatile bool _isRetracting = false;
        /// <summary>Whether the static <see cref="DeviceSettings.RetractionTension"/> currently overrides the telemetry-driven tension (upstream issue #90)</summary>
        public bool IsRetracting
        {
            get { return _isRetracting; }
            set
            {
                if (value && !_isEnabled)
                {
                    Logging.Current.Info("SABT: Ignoring retraction request while effects are disabled");

                    return;
                }

                if (_isRetracting != value)
                {
                    _isRetracting = value;
                    OnPropertyChanged(nameof(IsRetracting));
                }
            }
        }

        /// <summary>Milliseconds over which retraction fades in and out, so the belts are not yanked</summary>
        private const double _retractionFadeMilliseconds = 400.0;
        private double _retractionBlend = 0.0;

        /// <summary>Blends the given belt targets towards the retraction tension according to the current retraction state</summary>
        private void ApplyRetraction(double elapsedMilliseconds, ref double leftShoulder, ref double rightShoulder, ref double leftWaist, ref double rightWaist)
        {
            double step = Math.Max(0.0, elapsedMilliseconds) / _retractionFadeMilliseconds;

            _retractionBlend = ClampTo(_retractionBlend + (_isRetracting ? step : -step), 0.0, 1.0);

            if (_retractionBlend <= 0.0)
            {
                return;
            }

            double retraction = Settings.RetractionTension / 100.0;

            leftShoulder += (retraction * (Settings.LeftShoulderStrength / 100.0) - leftShoulder) * _retractionBlend;
            rightShoulder += (retraction * (Settings.RightShoulderStrength / 100.0) - rightShoulder) * _retractionBlend;
            leftWaist += (retraction * (Settings.LeftWaistStrength / 100.0) - leftWaist) * _retractionBlend;
            rightWaist += (retraction * (Settings.RightWaistStrength / 100.0) - rightWaist) * _retractionBlend;
        }

        private string _currentGame = string.Empty;
        public string CurrentGame
        {
            get { return _currentGame; }
            set
            {
                string newValue = value ?? string.Empty;
                if (_currentGame != newValue)
                {
                    _currentGame = newValue;
                    OnPropertyChanged(nameof(CurrentGame));

                    RequestProfileChange();
                }
            }
        }

        /// <summary>Switches to the profile matching the current game/vehicle on the UI thread</summary>
        /// <remarks>Called from SimHub's data thread on game/vehicle changes; the profile collection is bound to the UI, so changing it from another thread would throw. Errors are logged, never propagated</remarks>
        private void RequestProfileChange()
        {
            if (Settings == null || !Settings.IsAutomaticallySwitching)
            {
                return;
            }

            DoOnMainThread(devicePlugin =>
            {
                try
                {
                    devicePlugin.Settings?.ChangeActiveProfile();

                    devicePlugin._physicsCalculator?.ResetAdaptiveNormalization();
                }
                catch (Exception exception)
                {
                    Logging.Current.Error("SABT: Profile switch failed (" + exception.Message + ")\nStack: " + exception.StackTrace);
                }
            });
        }

        private string _currentVehicle = string.Empty;
        public string CurrentVehicle
        {
            get { return _currentVehicle; }
            set
            {
                string newValue = value ?? string.Empty;
                if (_currentVehicle != newValue)
                {
                    _currentVehicle = newValue;
                    OnPropertyChanged(nameof(CurrentVehicle));
                    OnPropertyChanged(nameof(HasCurrentVehicle));

                    RequestProfileChange();
                }
            }
        }

        public bool HasCurrentVehicle
        {
            get { return _currentVehicle != string.Empty; }
        }

        private bool _isAutomaticallyTuning = false;
        public bool IsAutomaticallyTuning
        {
            get { return _isAutomaticallyTuning; }
            set
            {
                if (_isAutomaticallyTuning != value)
                {
                    _isAutomaticallyTuning = value;
                    OnPropertyChanged(nameof(IsAutomaticallyTuning));
                    OnPropertyChanged(nameof(IsNotAutomaticallyTuning));

                    if (_isAutomaticallyTuning)
                    {
                        Settings.IsAutomaticallySwitching = false;

                        if (!_latestTelemetry.IsActive)
                        {
                            ForegroundPrompt.ShowDialog(
                                SLoc.GetValue("SABT_Message_AutomaticTuningRequiresTelemetry"),
                                "Prompt.Telemetry.png",
                                false
                            );

                            IsAutomaticallyTuning = false;

                            return;
                        }

                        bool shouldProceed = false;

                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            shouldProceed = ForegroundPrompt.ShowDialog(
                                SLoc.GetValue("SABT_Message_AutomaticTuningReset"),
                                "Prompt.Telemetry.png",
                                true
                            );
                        });

                        if (shouldProceed)
                        {
                            Settings.MinimumSurge = -1;
                            Settings.MaximumSurge = 1;
                            Settings.MinimumSway = -1;
                            Settings.MaximumSway = 1;
                            Settings.MinimumHeave = -20;
                            Settings.MaximumHeave = 40;

                            Settings.SurgeStrength = 100;
                            Settings.SwayStrength = 100;
                            Settings.HeaveStrength = 100;

                            IsEnabled = false;
                        }
                        else
                        {
                            IsAutomaticallyTuning = false;
                        }
                    }
                }
            }
        }
        public bool IsNotAutomaticallyTuning
        {
            get { return !_isAutomaticallyTuning; }
        }

        public System.Windows.Controls.Control GetWPFSettingsControl(PluginManager pluginManager)
        {
            return new DeviceControl(this);
        }

        /// <summary>Clears the 'ending' flag left by a previous <see cref="End"/></summary>
        /// <remarks>SimHub calls End() then Init() on the SAME instance at every game switch. Without this reset the start-up
        /// auto-enable loop saw _isEnding == true and gave up at once ("Could not enable effects automatically ..."), so a
        /// plugin that was not enabled yet never retried after a game change (found on the rig, 2026-11-28).</remarks>
        internal void ResetLifecycleForInit()
        {
            _isEnding = false;
        }

        /// <summary>True between End() and the next Init() (internal for tests)</summary>
        internal bool IsEnding => _isEnding;

        /// <summary>Called by SimHub to initialise the plugin</summary>
        public void Init(PluginManager pluginManager)
        {
            Logging.Current.Info("SABT: Initialising...");

            ResetLifecycleForInit();

            // Obtain Game & Vehicle
            CurrentGame = (
                pluginManager.GetPropertyValue("DataCorePlugin.CurrentGame")?.ToString() ??
                string.Empty
            );
            CurrentVehicle = (
                pluginManager.GetPropertyValue("DataCorePlugin.NewData.CarClass")?.ToString() ??
                pluginManager.GetPropertyValue("DataCorePlugin.NewData.CarModel")?.ToString() ??
                string.Empty
            );

            // Load Serialised Settings
            Settings = LoadSettings();

            // Register Actions (For External Control)
            pluginManager.AddAction(
                actionName: "SABT.ToggleEffects",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        Logging.Current.Info("SABT: Toggling effects from external input");

                        devicePlugin._hasBypassedActivationWarning = false;
                        devicePlugin.IsEnabled = !devicePlugin.IsEnabled;
                    });
                }
            );
            pluginManager.AddAction(
                actionName: "SABT.ToggleEffectsWithoutWarning",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        Logging.Current.Info("SABT: Toggling effects from external input (without warning)");

                        devicePlugin._hasBypassedActivationWarning = devicePlugin.IsEnabled ? false : true;
                        devicePlugin.IsEnabled = !devicePlugin.IsEnabled;
                    });
                }
            );
            pluginManager.AddAction(
                actionName: "SABT.TurnEffectsOn",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        Logging.Current.Info("SABT: Turning on effects from external input");

                        devicePlugin._hasBypassedActivationWarning = false;
                        devicePlugin.IsEnabled = true;
                    });
                }
            );
            pluginManager.AddAction(
                actionName: "SABT.TurnEffectsOnWithoutWarning",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        Logging.Current.Info("SABT: Turning on effects from external input (without warning)");

                        devicePlugin._hasBypassedActivationWarning = devicePlugin.IsEnabled ? false : true;
                        devicePlugin.IsEnabled = true;
                    });
                }
            );
            pluginManager.AddAction(
                actionName: "SABT.TurnEffectsOff",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        Logging.Current.Info("SABT: Turning off effects from external input");

                        devicePlugin._hasBypassedActivationWarning = false;
                        devicePlugin.IsEnabled = false;
                    });
                }
            );
            pluginManager.AddAction(
                actionName: "SABT.IncreaseIdleTension",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        Logging.Current.Info("SABT: Increasing idle tension from external input");

                        devicePlugin.Settings.IdleTension += devicePlugin.Settings.ControlStep;
                    });
                }
            );
            pluginManager.AddAction(
                actionName: "SABT.DecreaseIdleTension",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        Logging.Current.Info("SABT: Decreasing idle tension from external input");

                        devicePlugin.Settings.IdleTension -= devicePlugin.Settings.ControlStep;
                    });
                }
            );
            pluginManager.AddAction(
                actionName: "SABT.IncreaseRestingTension",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        Logging.Current.Info("SABT: Increasing resting tension from external input");

                        devicePlugin.Settings.RestingTension += devicePlugin.Settings.ControlStep;
                    });
                }
            );
            pluginManager.AddAction(
                actionName: "SABT.DecreaseRestingTension",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        Logging.Current.Info("SABT: Decreasing resting tension from external input");

                        devicePlugin.Settings.RestingTension -= devicePlugin.Settings.ControlStep;
                    });
                }
            );
            pluginManager.AddAction(
                actionName: "SABT.IncreaseMaximumTension",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        Logging.Current.Info("SABT: Increasing maximum tension from external input");
                        devicePlugin.Settings.MaximumTension += devicePlugin.Settings.ControlStep;
                    });
                }
            );
            pluginManager.AddAction(
                actionName: "SABT.DecreaseMaximumTension",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        Logging.Current.Info("SABT: Decreasing maximum tension from external input");

                        devicePlugin.Settings.MaximumTension -= devicePlugin.Settings.ControlStep;
                    });
                }
            );

            pluginManager.AddAction(
                actionName: "SABT.RetractBelts",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        Logging.Current.Info("SABT: Retracting belts from external input (held)");

                        devicePlugin.IsRetracting = true;
                    });
                },
                actionEnd: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        Logging.Current.Info("SABT: Releasing belt retraction from external input");

                        devicePlugin.IsRetracting = false;
                    });
                }
            );
            pluginManager.AddAction(
                actionName: "SABT.ToggleRetraction",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        Logging.Current.Info("SABT: Toggling belt retraction from external input");

                        devicePlugin.IsRetracting = !devicePlugin.IsRetracting;
                    });
                }
            );
            pluginManager.AddAction(
                actionName: "SABT.IncreaseRetractionTension",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        devicePlugin.Settings.RetractionTension += devicePlugin.Settings.ControlStep;
                    });
                }
            );
            pluginManager.AddAction(
                actionName: "SABT.DecreaseRetractionTension",
                actionStart: (PluginManager manager, string input) => {
                    DoOnMainThread(devicePlugin =>
                    {
                        devicePlugin.Settings.RetractionTension -= devicePlugin.Settings.ControlStep;
                    });
                }
            );

            // Expose Properties
            pluginManager.AttachDelegate("SABT.IsEnabled", typeof(DevicePlugin), () => IsEnabled);
            pluginManager.AttachDelegate("SABT.IsRetracting", typeof(DevicePlugin), () => IsRetracting);
            pluginManager.AttachDelegate("SABT.RetractionTension", typeof(DevicePlugin), () => Settings.RetractionTension);
            pluginManager.AttachDelegate("SABT.IdleTension", typeof(DevicePlugin), () => Settings.IdleTension);
            pluginManager.AttachDelegate("SABT.RestingTension", typeof(DevicePlugin), () => Settings.RestingTension);
            pluginManager.AttachDelegate("SABT.MaximumTension", typeof(DevicePlugin), () => Settings.MaximumTension);
            pluginManager.AttachDelegate("SABT.MotorTemperature1", typeof(DevicePlugin), () => MotorController.Motors[0].Temperature);
            pluginManager.AttachDelegate("SABT.MotorTemperature2", typeof(DevicePlugin), () => MotorController.Motors[1].Temperature);
            pluginManager.AttachDelegate("SABT.MotorTemperature3", typeof(DevicePlugin), () => MotorController.Motors[2].Temperature);
            pluginManager.AttachDelegate("SABT.MotorTemperature4", typeof(DevicePlugin), () => MotorController.Motors[3].Temperature);
            pluginManager.AttachDelegate("SABT.MotorTorque1", typeof(DevicePlugin), () => MotorController.Motors[0].Torque);
            pluginManager.AttachDelegate("SABT.MotorTorque2", typeof(DevicePlugin), () => MotorController.Motors[1].Torque);
            pluginManager.AttachDelegate("SABT.MotorTorque3", typeof(DevicePlugin), () => MotorController.Motors[2].Torque);
            pluginManager.AttachDelegate("SABT.MotorTorque4", typeof(DevicePlugin), () => MotorController.Motors[3].Torque);
            pluginManager.AttachDelegate("SABT.MotorMissedReplies1", typeof(DevicePlugin), () => MotorController.Motors[0].MissedReplies);
            pluginManager.AttachDelegate("SABT.MotorMissedReplies2", typeof(DevicePlugin), () => MotorController.Motors[1].MissedReplies);
            pluginManager.AttachDelegate("SABT.MotorMissedReplies3", typeof(DevicePlugin), () => MotorController.Motors[2].MissedReplies);
            pluginManager.AttachDelegate("SABT.MotorMissedReplies4", typeof(DevicePlugin), () => MotorController.Motors[3].MissedReplies);

            // Initialise Motor Controller
            MotorController = new MotorController(this);

            // Load Motor Mappings Synchronously (So No Save Can Run Before Them; See Upstream Issue #116)
            MotorController.LoadMotorConfigurations();

            DoWithoutWaiting(devicePlugin =>
            {
                devicePlugin.MotorController.DetectDevices();
                devicePlugin.MotorController.DetectMotors();

                if (devicePlugin.Settings.StartAutomatically)
                {
                    devicePlugin.EnableWhenControllerIsReady();
                }
            });

            // Initialise Physics Calculator
            _physicsCalculator = new PhysicsForceCalculator(Settings);

            // Initialise Telemetry Graph
            InitialiseTelemetryGraph();
            UpdateTelemetryGraphThresholds(Settings);
            UpdateTelemetryGraph(new TelemetrySnapshot(), 0, 0, 0, 0);

            // Start Control Loop
            _runControlLoop = true;
            _controlThread = new Thread(ControlLoop)
            {
                IsBackground = true,
                Name = "SABT.ControlLoop"
            };
            _controlThread.Start();
        }

        private DeviceSettings ConfigureSettings(DeviceSettings settings)
        {
            DeviceSettings configuredSettings = settings ?? new DeviceSettings();

            configuredSettings.Initialise(this);

            configuredSettings.Persist = () =>
            {
                Logging.Current.Info("SABT: Persisting settings...");

                // Serialise Writes (Concurrent Saves From The UI, Control & Telemetry Threads Could Corrupt The File)
                lock (_persistLock)
                {
                    this.SaveCommonSettings(_settingsName, configuredSettings);
                }
            };
            configuredSettings.PropertyChanged += OnSettingsChanged;

            return configuredSettings;
        }

        private DeviceSettings LoadSettings()
        {
            Logging.Current.Info("SABT: Loading settings...");

            // Old-Format (v0.x / v1 Fork) Files Must Be Converted Before Deserialising (Their 0-1000 Values Would Be Clamped Or Unstable)
            DeviceSettings migrated = LegacySettingsMigration.TryMigrateFile();

            DeviceSettings settings = migrated ?? this.ReadCommonSettings<DeviceSettings>(_settingsName, () => new DeviceSettings()) ?? new DeviceSettings();

            DeviceSettings configured = ConfigureSettings(settings);

            if (migrated != null)
            {
                configured.Persist?.Invoke();
            }

            return configured;
        }

        public void ResetSettings()
        {
            if (
                ForegroundPrompt.ShowDialog(
                    SLoc.GetValue("SABT_Message_ResetWarning"),
                    "Prompt.Settings.png",
                    true
                )
            )
            {
                Logging.Current.Info("SABT: Resetting plugin settings to defaults...");

                IsEnabled = false;
                IsAutomaticallyTuning = false;

                if (Settings != null)
                {
                    Settings.PropertyChanged -= OnSettingsChanged;
                }

                Settings = ConfigureSettings(new DeviceSettings());
                Settings.Persist?.Invoke();

                _physicsCalculator = new PhysicsForceCalculator(Settings);

                UpdateTelemetryGraphThresholds(Settings);
                UpdateTelemetryGraphFilters();

                DoWithoutWaiting(devicePlugin =>
                {
                    devicePlugin.Settings.MotorConfigurations.Clear();

                    devicePlugin.MotorController.ClearMotorConfigurations();
                    devicePlugin.MotorController.SaveMotorConfigurations();
                    devicePlugin.MotorController.DetectDevices();
                    devicePlugin.MotorController.DetectMotors();
                });

                Logging.Current.Info("SABT: Settings reset complete");
            }
        }

        /// <summary>Selectively initiates side effects for settings property changes</summary>
        private void OnSettingsChanged(object sender, PropertyChangedEventArgs e)
        {
            if (
                e.PropertyName == nameof(Settings.DeviceIdentifier)
            )
            {
                IsEnabled = false;

                return;
            }

            if (
                e.PropertyName == nameof(Settings.UpshiftingModifiers) ||
                e.PropertyName == nameof(Settings.LeftWaistStrength) ||
                e.PropertyName == nameof(Settings.RightWaistStrength) ||
                e.PropertyName == nameof(Settings.LeftShoulderStrength) ||
                e.PropertyName == nameof(Settings.RightShoulderStrength) ||
                e.PropertyName == nameof(Settings.EngineStrength) ||
                e.PropertyName == nameof(Settings.UpshiftingStrength)
            )
            {
                _physicsCalculator?.ApplySettings(Settings);

                return;
            }

            if (
                e.PropertyName == nameof(Settings.MinimumSurge) ||
                e.PropertyName == nameof(Settings.MaximumSurge) ||
                e.PropertyName == nameof(Settings.MinimumSway) ||
                e.PropertyName == nameof(Settings.MaximumSway) ||
                e.PropertyName == nameof(Settings.MinimumHeave) ||
                e.PropertyName == nameof(Settings.MaximumHeave)
            )
            {
                UpdateTelemetryGraphThresholds(Settings);

                return;
            }

            if (
                e.PropertyName == nameof(Settings.ShowSurgePlot) ||
                e.PropertyName == nameof(Settings.ShowSwayPlot) ||
                e.PropertyName == nameof(Settings.ShowHeavePlot) ||
                e.PropertyName == nameof(Settings.ShowTorquePlot) ||
                e.PropertyName == nameof(Settings.ShowThermalPlot)
            )
            {
                UpdateTelemetryGraphFilters();

                return;
            }

            if (
                e.PropertyName == nameof(Settings.SeatDegreesFromVertical) ||
                e.PropertyName == nameof(Settings.WaistBeltDegreesFromVertical)
            )
            {
                _physicsCalculator = new PhysicsForceCalculator(Settings);

                return;
            }

            if (
                e.PropertyName == nameof(Settings.ActiveProfileKey)
            )
            {
                IsAutomaticallyTuning = false;
            }
        }

        /// <summary>Called by SimHub when new telemetry data is available</summary>
        public void DataUpdate(PluginManager pluginManager, ref GameData data)
        {
            // Nothing May Escape Into SimHub's Data Loop
            try
            {
                TelemetrySnapshot telemetrySnapshot = TelemetrySnapshot.Create(data);

                lock (_telemetryLock)
                {
                    _latestTelemetry = telemetrySnapshot;
                    _latestTelemetryTicks = Stopwatch.GetTimestamp();
                }

                CurrentGame = data?.GameName ?? String.Empty;
                CurrentVehicle = data?.NewData?.CarClass ?? data?.NewData?.CarModel ?? String.Empty;
            }
            catch (Exception exception)
            {
                MotorController?.LogRateLimited("SABT: Telemetry update failed (" + exception.Message + ")");
            }
            finally
            {
                _hasTelemetryArrived.Set();
            }
        }

        private long _latestTelemetryTicks = 0;

        /// <summary>Test hook: replaces the latest telemetry as if SimHub had delivered it now</summary>
        internal void InjectTelemetry(TelemetrySnapshot snapshot, long? ticks = null)
        {
            lock (_telemetryLock)
            {
                _latestTelemetry = snapshot;
                _latestTelemetryTicks = ticks ?? Stopwatch.GetTimestamp();
            }

            _hasTelemetryArrived.Set();
        }

        /// <summary>Test hook: runs the control loop on a background thread without SimHub (no telemetry graph updates)</summary>
        internal Thread StartControlLoopForTesting()
        {
            _physicsCalculator = new PhysicsForceCalculator(Settings);
            _runControlLoop = true;

            Thread thread = new Thread(ControlLoop) { IsBackground = true, Name = "SABT.ControlLoop.Test" };
            thread.Start();

            return thread;
        }

        /// <summary>Test hook: stops the control loop started by <see cref="StartControlLoopForTesting"/></summary>
        internal void StopControlLoopForTesting()
        {
            _runControlLoop = false;
            _hasTelemetryArrived.Set();
        }

        /// <summary>Telemetry older than this is treated as 'not driving' (idle tension), e.g. when SimHub stops sending data</summary>
        public const double TelemetryTimeoutMilliseconds = 500.0;

        /// <summary>Telemetry that stays bit-identical this long while the car is moving is treated as frozen (game hung)</summary>
        public const double TelemetryFrozenMilliseconds = 3000.0;

        private TelemetrySnapshot _previousWatchdogSnapshot;
        private long _unchangedSinceTicks = 0;
        private bool _isTelemetryStale = false;

        /// <summary>Releases the belts to idle tension when telemetry stops arriving or freezes while 'driving' (watchdog)</summary>
        internal TelemetrySnapshot ApplyTelemetryWatchdog(TelemetrySnapshot snapshot, long snapshotTicks, long nowTicks)
        {
            bool isStale = false;

            if (snapshot.IsActive)
            {
                double ageMilliseconds = snapshotTicks == 0 ? double.MaxValue : (nowTicks - snapshotTicks) * 1000.0 / Stopwatch.Frequency;

                bool isUnchanged =
                    snapshot.Surge == _previousWatchdogSnapshot.Surge &&
                    snapshot.Sway == _previousWatchdogSnapshot.Sway &&
                    snapshot.Heave == _previousWatchdogSnapshot.Heave &&
                    snapshot.Speed == _previousWatchdogSnapshot.Speed &&
                    snapshot.Speed > 5.0;

                if (!isUnchanged || _unchangedSinceTicks == 0)
                {
                    _unchangedSinceTicks = nowTicks;
                }

                double unchangedMilliseconds = (nowTicks - _unchangedSinceTicks) * 1000.0 / Stopwatch.Frequency;

                isStale = ageMilliseconds > TelemetryTimeoutMilliseconds || unchangedMilliseconds > TelemetryFrozenMilliseconds;
            }
            else
            {
                _unchangedSinceTicks = 0;
            }

            _previousWatchdogSnapshot = snapshot;

            if (isStale != _isTelemetryStale)
            {
                _isTelemetryStale = isStale;

                if (isStale)
                {
                    Logging.Current.Warn("SABT: Telemetry stopped or froze while driving; releasing belts to idle tension");
                }
                else
                {
                    Logging.Current.Info("SABT: Telemetry resumed");
                }
            }

            if (isStale)
            {
                snapshot.IsActive = false;
            }

            return snapshot;
        }

        /// <summary>Called by SimHub when the plugin is unloaded, allowing the graceful release of connections and resources</summary>
        public void End(PluginManager pluginManager)
        {
            Logging.Current.Info($"SABT: Ending...");

            if (pluginManager.IsApplicationExiting)
            {
                IsEnabled = false;
            }

            _isEnding = true;

            MotorController.Shutdown();

            MotorController.SaveMotorConfigurations();

            lock (_persistLock)
            {
                this.SaveCommonSettings(_settingsName, Settings);
            }

            _runControlLoop = false;
            _hasTelemetryArrived.Set();

            if (_controlThread != null)
            {
                _controlThread.Join(500);
                _controlThread = null;
            }

            MotorController.Disconnect(pluginManager.IsApplicationExiting);
        }

        public void FinalizePlugin()
        {
            Logging.Current.Info("SABT: Finalizing plugin...");
        }

        /// <summary>Evaluates the <see cref="TelemetrySnapshot"/> properties, then performs auto-tuning and calculates the appropriate effects to apply (sending commands to the motors if enabled)</summary>
        /// <remarks>Runs as a separate thread to keep effects processing and motor commands out of the <see cref="DataUpdate"/> calls</remarks>
        private void ControlLoop()
        {
            // Initialise Telemetry Buffers (For Auto-Tuning)
            const int telemetryBufferSize = 20;
            double[] telemetrySurgeBuffer = new double[telemetryBufferSize];
            double[] telemetrySwayBuffer = new double[telemetryBufferSize];
            double[] telemetryHeaveBuffer = new double[telemetryBufferSize];
            int telemetryBufferIndex = 0;

            // Monitor Control Loop Interval
            _controlLoopStopwatch = Stopwatch.StartNew();
            long latestPhysicsCalculationTime = 0;
            long latestAutomaticTuningUpdate = 0;

            while (_runControlLoop)
            {
                if (!_runControlLoop)
                {
                    break;
                }

                _hasTelemetryArrived.WaitOne(_controlLoopInterval); // Time-out Aggressively (For >60Hz Effects)

                TelemetrySnapshot telemetrySnapshot;
                long telemetryTicks;
                lock (_telemetryLock)
                {
                    telemetrySnapshot = _latestTelemetry;
                    telemetryTicks = _latestTelemetryTicks;
                }

                try
                {
                    // Watchdog: Stalled Or Frozen Telemetry Releases The Belts To Idle Tension
                    telemetrySnapshot = ApplyTelemetryWatchdog(telemetrySnapshot, telemetryTicks, Stopwatch.GetTimestamp());

                    // Send Telemetry To Physics Calculator
                    long millisecondsSinceLastCalculation = _controlLoopStopwatch.ElapsedMilliseconds - latestPhysicsCalculationTime;

                    _physicsCalculator.CalculateForcesAndTorques(
                        telemetrySnapshot,
                        millisecondsSinceLastCalculation,
                        out double leftShoulderTarget,
                        out double rightShoulderTarget,
                        out double leftWaistTarget,
                        out double rightWaistTarget
                    );

                    latestPhysicsCalculationTime = _controlLoopStopwatch.ElapsedMilliseconds;

                    // Apply Static Retraction Tension (Upstream Issue #90)
                    ApplyRetraction(
                        millisecondsSinceLastCalculation,
                        ref leftShoulderTarget,
                        ref rightShoulderTarget,
                        ref leftWaistTarget,
                        ref rightWaistTarget
                    );

                    // Check Game State & Tab Focus
                    if (telemetrySnapshot.IsActive && SelectedTabIndex == 2)
                    {
                        UpdateTelemetryGraph(
                            telemetrySnapshot,
                            leftWaistTarget,
                            rightWaistTarget,
                            leftShoulderTarget,
                            rightShoulderTarget
                        );
                    }
                    else
                    {
                        IsAutomaticallyTuning = false;
                    }

                    // Apply Automatic Tuning
                    if (IsAutomaticallyTuning)
                    {
                        int averagedSurge = GetAveragedTelemetryValue(telemetrySurgeBuffer, telemetrySnapshot.Surge, telemetryBufferIndex);
                        int averagedSway = GetAveragedTelemetryValue(telemetrySwayBuffer, Math.Abs(telemetrySnapshot.Sway), telemetryBufferIndex);
                        int averagedHeave = GetAveragedTelemetryValue(telemetryHeaveBuffer, telemetrySnapshot.Heave, telemetryBufferIndex);
                        
                        telemetryBufferIndex = (telemetryBufferIndex + 1) % telemetryBufferSize;

                        if ((_controlLoopStopwatch.ElapsedMilliseconds - latestAutomaticTuningUpdate) >= _automaticTuningUpdateInterval)
                        {
                            Settings.MaximumSurge = Math.Max(Settings.MaximumSurge, averagedSurge);
                            Settings.MinimumSurge = Math.Min(Settings.MinimumSurge, averagedSurge);
                            Settings.MaximumSway = Math.Max(Settings.MaximumSway, averagedSway);
                            Settings.MinimumSway = Settings.MaximumSway * -1;
                            Settings.MaximumHeave = Math.Max(Settings.MaximumHeave, averagedHeave);
                            Settings.MinimumHeave = Math.Min(Settings.MinimumHeave, averagedHeave);

                            latestAutomaticTuningUpdate = _controlLoopStopwatch.ElapsedMilliseconds;
                        }
                        
                        continue;
                    }

                    // Check State
                    LoopCounters[0]++;

                    if (!IsEnabled)
                    {
                        LoopCounters[1]++;

                        _hasBeenInactive = true;

                        continue;
                    }

                    MotorController motorController;
                    lock (_motorControllerLock)
                    {
                        motorController = MotorController;
                    }

                    if (_hasBeenInactive)
                    {
                        if (!motorController.HasDevice)
                        {
                            // Detect Before Giving Up (Activation Can Precede The Asynchronous Start-Up Detection; See Upstream Issue #109)
                            motorController.Connect();
                        }

                        if (!motorController.HasDevice)
                        {
                            ForegroundPrompt.ShowDialog(
                                SLoc.GetValue("SABT_Message_NoDeviceDetected"),
                                "Prompt.Controller.Configuration.png",
                                false
                            );

                            IsEnabled = false;

                            continue;
                        }

                        if (!_hasBypassedActivationWarning && !Settings.SuppressActivationWarning)
                        {
                            bool shouldProceed = false;

                            Application.Current.Dispatcher.Invoke(() =>
                            {
                                shouldProceed = ForegroundPrompt.ShowDialog(
                                    SLoc.GetValue("SABT_Message_ActivationWarning"),
                                    "Prompt.Pulley.png",
                                    true
                                );
                            });

                            if (!shouldProceed)
                            {
                                IsEnabled = false;

                                continue;
                            }

                            if (!motorController.Connect())
                            {
                                ForegroundPrompt.ShowDialog(
                                    SLoc.GetValue("SABT_Message_ConnectionFailed") + "\n[[" + (motorController.LastConnectionError ?? SLoc.GetValue("SABT_Error_Unknown")) + "]]",
                                    "Prompt.Controller.Board.png",
                                    false
                                );

                                IsEnabled = false;

                                continue;
                            }

                            if (!motorController.HasAnyMappings)
                            {
                                ForegroundPrompt.ShowDialog(
                                    SLoc.GetValue("SABT_Message_NoMappedMotors"),
                                    "Prompt.Pulley.png",
                                    false
                                );
                            }
                        }

                        _hasBeenInactive = false;
                    }

                    _hasBypassedActivationWarning = false;

                    // Send To Motors
                    if (!motorController.IsBusy && motorController.HasDevice)
                    {
                        LoopCounters[2]++;

                        motorController.SetTorques(
                            leftShoulderTarget,
                            rightShoulderTarget,
                            leftWaistTarget,
                            rightWaistTarget
                        );
                    }
                    else if (!motorController.HasDevice && !motorController.IsBusy)
                    {
                        // Controller Vanished While Enabled: Let The Motor Controller Start Its Connection-Loss Handling
                        motorController.SetTorques(0, 0, 0, 0);
                    }

                    _consecutiveLoopErrors = 0;
                }
                catch (Exception exception)
                {
                    // Never Let One Bad Iteration Kill The Loop: Log (Rate-Limited), Back Off Briefly, Continue
                    _consecutiveLoopErrors++;

                    if (_consecutiveLoopErrors == 1)
                    {
                        Logging.Current.Error("SABT: Control loop error (" + exception.Message + ")\nStack: " + exception.StackTrace);
                    }
                    else
                    {
                        MotorController?.LogRateLimited("SABT: Control loop error repeated (" + exception.GetType().Name + ": " + exception.Message + ")");
                    }

                    if (_consecutiveLoopErrors == _maximumConsecutiveLoopErrors && IsEnabled)
                    {
                        Logging.Current.Error($"SABT: {_maximumConsecutiveLoopErrors} consecutive control loop errors; stopping motors and disabling effects");

                        try { MotorController?.Stop(true); } catch { }
                    }

                    Thread.Sleep(Math.Min(_consecutiveLoopErrors, 50));
                }
            }
        }

        /// <summary>An action wrapper for executing logic asynchronously</summary>
        public async Task DoWithoutWaiting(Action<DevicePlugin> actionToPerform)
        {
            string actionName = actionToPerform?.Method?.Name ?? "UnknownAction";

            try
            {
                await Task.Run(() => actionToPerform(this));
            }
            catch (Exception exception)
            {
                Logging.Current.Error($"SABT: Asynchronous process failed: {actionName} ({exception.Message})\nStack: {exception.StackTrace}");

                throw;
            }
        }

        /// <summary>Enables effects (without the activation warning) once the controller and at least one mapped motor respond; retries for up to two minutes</summary>
        /// <remarks>Used for 'Enable Effects When SimHub Starts' (old fork behaviour): at boot USB may still be enumerating, so a single attempt is not enough</remarks>
        private void EnableWhenControllerIsReady()
        {
            const int attempts = 60;

            for (int attempt = 1; attempt <= attempts && !_isEnding; attempt++)
            {
                if (IsEnabled)
                {
                    return;
                }

                try
                {
                    if (!MotorController.HasDevice)
                    {
                        MotorController.DetectDevices(true);
                    }

                    if (MotorController.HasDevice && MotorController.Connect())
                    {
                        MotorController.Check();

                        if (MotorController.Motors.Any(m => m.IsConnected && m.Mapping.Key != Motor.MotorMapping.Unused.Key))
                        {
                            Logging.Current.Info($"SABT: Enabling effects automatically at start-up (attempt {attempt})");

                            EnableWithoutWarning();

                            return;
                        }
                    }
                }
                catch (Exception exception)
                {
                    Logging.Current.Warn("SABT: Automatic start-up enable attempt failed (" + exception.Message + ")");
                }

                Thread.Sleep(2000);
            }

            Logging.Current.Warn("SABT: Could not enable effects automatically at start-up (no responding mapped motor)");
        }

        /// <summary>Enables effects while skipping the activation warning (used after a successful automatic reconnection)</summary>
        internal void EnableWithoutWarning()
        {
            DoOnMainThread(devicePlugin =>
            {
                devicePlugin._hasBypassedActivationWarning = true;
                devicePlugin.IsEnabled = true;
            });
        }

        /// <summary>An action wrapper for executing logic on the main thread (where triggering logic may not be)</summary>
        private void DoOnMainThread(Action<DevicePlugin> actionToPerform)
        {
            Dispatcher dispatcher = Application.Current?.Dispatcher;

            if (dispatcher == null || dispatcher.CheckAccess())
            {
                actionToPerform(this);

                return;
            }

            dispatcher.BeginInvoke(
                new Action(() => actionToPerform(this)),
                DispatcherPriority.Send
            );
        }

        /// <summary>A utility method for clamping the given value to a given range</summary>
        private static double ClampTo(double value, double min, double max)
        {
            if (value < min) { return min; }
            if (value > max) { return max; }
            return value;
        }

        /// <summary>Validates a "milliseconds:torque,milliseconds:torque,..." formatted upshifting time/torque modifier string</summary>
        public static bool ValidateUpshiftingModifiers(string upshiftingModifiers)
        {
            return ParseUpshiftingModifiers(upshiftingModifiers) != null;
        }

        /// <summary>Parses a "milliseconds:torque,milliseconds:torque,..." formatted upshifting time/torque modifier string, returning the parsed values or null if it is invalid</summary>
        internal static (int timeOffset, int tensionModifier)[] ParseUpshiftingModifiers(string upshiftingModifiers)
        {
            if (string.IsNullOrWhiteSpace(upshiftingModifiers))
            {
                Logging.Current.Warn("SABT: The 'Upshifting Timing' field cannot be empty");

                return null;
            }

            Regex modifierPattern = new Regex(
                @"(?<timeOffset>\d+)ms:(?<tensionModifier>\d+)%",
                RegexOptions.Compiled
            );

            string[] modifierPairs = upshiftingModifiers.Split(' ');

            if (modifierPairs.Length < 2)
            {
                Logging.Current.Warn("SABT: The 'Upshifting Timing' field must contain at least two '{milliseconds}ms:{torque}%' pairs, separated by spaces");

                return null;
            }

            const int earliestAllowedTime = 0;
            const int latestAllowedTime = 5000;
            const int lowestAllowedModifier = 0;
            const int highestAllowedModifier = 100;

            var parsedModifiers = new (int timeOffset, int tensionModifier)[modifierPairs.Length];
            int priorTimeOffset = -1;
            bool hasMaximumModifier = false;

            for (int i = 0; i < modifierPairs.Length; i++)
            {
                Match modifierMatch = modifierPattern.Match(modifierPairs[i]);

                if (!modifierMatch.Success)
                {
                    Logging.Current.Warn($"SABT: Modifier {i + 1} within the 'Upshifting Timing' field must be in the format '{{milliseconds}}ms:{{torque}}%' ('{modifierPairs[i]}' given)");

                    return null;
                }

                if (
                    !int.TryParse(modifierMatch.Groups["timeOffset"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int timeOffset) ||
                    !int.TryParse(modifierMatch.Groups["tensionModifier"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int tensionModifier)
                )
                {
                    Logging.Current.Warn($"SABT: Modifier {i + 1} within the 'Upshifting Timing' field could not be parsed ('{modifierPairs[i]}' given)");

                    return null;
                }

                if (timeOffset < earliestAllowedTime || timeOffset > latestAllowedTime)
                {
                    Logging.Current.Warn($"SABT: Modifier {i + 1} within the 'Upshifting Timing' field has a milliseconds value outside the allowed range of {earliestAllowedTime} to {latestAllowedTime} ({timeOffset}ms given)");

                    return null;
                }

                if (timeOffset <= priorTimeOffset)
                {
                    Logging.Current.Warn($"SABT: Modifier {i + 1} within the 'Upshifting Timing' field has a milliseconds value smaller than the prior modifier ({timeOffset} given, >{priorTimeOffset}ms required)");

                    return null;
                }

                if (tensionModifier < lowestAllowedModifier || tensionModifier > highestAllowedModifier)
                {
                    Logging.Current.Warn($"SABT: Modifier {i + 1} within the 'Upshifting Timing' field has a torque value outside the allowed range of {lowestAllowedModifier}% to {highestAllowedModifier}% ({tensionModifier}% given)");

                    return null;
                }

                hasMaximumModifier = hasMaximumModifier || tensionModifier == highestAllowedModifier;
                priorTimeOffset = timeOffset;
                parsedModifiers[i] = (timeOffset, tensionModifier);
            }

            if (parsedModifiers[parsedModifiers.Length - 1].tensionModifier != 0)
            {
                Logging.Current.Warn($"SABT: The final modifier within the 'Upshifting Timing' field must have a torque value of 0% ({parsedModifiers[parsedModifiers.Length - 1].tensionModifier}% given)");

                return null;
            }

            if (!hasMaximumModifier)
            {
                Logging.Current.Warn($"SABT: The 'Upshifting Timing' field must contain at least one modifier with a torque value of 100% (use the 'Upshifting Strength' to adjust overall effect strength)");

                return null;
            }

            return parsedModifiers;
        }

        /// <summary>Updates the telemetry value buffer and returns the averaged value</summary>
        private int GetAveragedTelemetryValue(double[] buffer, double newValue, int bufferIndex)
        {
            buffer[bufferIndex] = newValue;
            
            double sum = 0.0;

            foreach (double value in buffer)
            {
                sum += value;
            }
            
            return (int) (sum / buffer.Length);
        }




        public PlotModel TelemetryGraphModel { get; private set; }

        private LineSeries _surgeSeries;
        private LineSeries _swaySeries;
        private LineSeries _heaveSeries;
        private LineSeries _leftWaistSeries;
        private LineSeries _leftShoulderSeries;
        private LineSeries _rightWaistSeries;
        private LineSeries _rightShoulderSeries;
        private LineSeries _thermalSeries;

        private LineAnnotation _surgeMinimumAnnotation;
        private LineAnnotation _surgeMaximumAnnotation;
        private LineAnnotation _swayMinimumAnnotation;
        private LineAnnotation _swayMaximumAnnotation;
        private LineAnnotation _heaveMinimumAnnotation;
        private LineAnnotation _heaveMaximumAnnotation;

        private LineAnnotation _targetDividerAnnotation;
        private RectangleAnnotation _leftWaistBarAnnotation;
        private RectangleAnnotation _rightWaistBarAnnotation;
        private RectangleAnnotation _leftShoulderBarAnnotation;
        private RectangleAnnotation _rightShoulderBarAnnotation;

        private LinearAxis _accelerationAxis;
        private LinearAxis _timeAxis;
        private LinearAxis _torqueAxis;
        private LinearAxis _targetAxis;

        private int _plotPointIndex = 0;
        private const int _maximumPlotPoints = 150;
        private const string _accelerationAxisKey = "accelerationAxis";
        private const string _torqueAxisKey = "torqueAxis";
        private const string _targetAxisKey = "targetAxis";

        private DateTime _lastPlotRefresh = DateTime.MinValue;
        private static readonly TimeSpan PlotRefreshInterval = TimeSpan.FromMilliseconds(33);













        /// <summary>Initialises the telemetry graph instance and configures its styling and legends</summary>
        private void InitialiseTelemetryGraph()
        {
            OxyColor lighterBlue = OxyColor.Parse("#119eda");
            OxyColor darkerBlue = OxyColor.Parse("#0b668d");
            OxyColor grey = OxyColor.Parse("#454545");
            OxyColor red = OxyColor.Parse("#f44336");
            OxyColor green = OxyColor.Parse("#357c38");
            OxyColor yellow = OxyColor.Parse("#ffd03a");
            OxyColor orange = OxyColor.Parse("#ff9800");

            TelemetryGraphModel = new PlotModel {
                Title = " ",
                TextColor = OxyColors.White,
                LegendTextColor = OxyColors.White,
                LegendPlacement = LegendPlacement.Inside,
                LegendPosition = LegendPosition.TopLeft,
                PlotAreaBorderColor = OxyColors.Transparent,
                PlotType = PlotType.XY
            };

            _accelerationAxis = new LinearAxis {
                Key = _accelerationAxisKey,
                Title = "m/s²",
                Position = AxisPosition.Left,
                MajorGridlineStyle = LineStyle.Solid,
                MajorGridlineColor = grey,
                MinorGridlineStyle = LineStyle.Dot,
                MinorGridlineColor = grey,
                TicklineColor = OxyColors.Transparent,
                Minimum = -50,
                Maximum = 70,
                IsPanEnabled = false,
                IsZoomEnabled = false
            };

            _torqueAxis = new LinearAxis
            {
                Key = _torqueAxisKey,
                Title = "%",
                Position = AxisPosition.Right,
                MajorGridlineStyle = LineStyle.None,
                MinorGridlineStyle = LineStyle.None,
                TicklineColor = OxyColors.Transparent,
                Minimum = 0,
                Maximum = 100,
                IsPanEnabled = false,
                IsZoomEnabled = false
            };

            _targetAxis = new LinearAxis
            {
                Key = _targetAxisKey,
                Position = AxisPosition.Bottom,
                Minimum = 0,
                Maximum = 1,
                IsAxisVisible = false,
                IsPanEnabled = false,
                IsZoomEnabled = false,
                StartPosition = 0.90,
                EndPosition = 1.0
            };

            _timeAxis = new LinearAxis
            {
                Position = AxisPosition.Bottom,
                IsAxisVisible = false,
                IsPanEnabled = false,
                IsZoomEnabled = false,
                StartPosition = 0.0,
                EndPosition = 0.9
            };

            TelemetryGraphModel.Axes.Add(_accelerationAxis);
            TelemetryGraphModel.Axes.Add(_torqueAxis);
            TelemetryGraphModel.Axes.Add(_timeAxis);
            TelemetryGraphModel.Axes.Add(_targetAxis);

            _surgeSeries = AddTelemetryLine(_accelerationAxisKey, SLoc.GetValue("SABT_Legend_Surge"), red);
            _surgeMinimumAnnotation = AddThresholdLine(red);
            _surgeMaximumAnnotation = AddThresholdLine(red);

            _swaySeries = AddTelemetryLine(_accelerationAxisKey, SLoc.GetValue("SABT_Legend_Sway"), green);
            _swayMinimumAnnotation = AddThresholdLine(green);
            _swayMaximumAnnotation = AddThresholdLine(green);

            _heaveSeries = AddTelemetryLine(_accelerationAxisKey, SLoc.GetValue("SABT_Legend_Heave"), yellow);
            _heaveMinimumAnnotation = AddThresholdLine(yellow);
            _heaveMaximumAnnotation = AddThresholdLine(yellow);

            _leftWaistSeries = AddTelemetryLine(_torqueAxisKey, SLoc.GetValue("SABT_Legend_LeftWaistTorque"), darkerBlue);
            _rightWaistSeries = AddTelemetryLine(_torqueAxisKey, SLoc.GetValue("SABT_Legend_RightWaistTorque"), darkerBlue);
            _leftShoulderSeries = AddTelemetryLine(_torqueAxisKey, SLoc.GetValue("SABT_Legend_LeftShoulderTorque"), lighterBlue);
            _rightShoulderSeries = AddTelemetryLine(_torqueAxisKey, SLoc.GetValue("SABT_Legend_RightShoulderTorque"), lighterBlue);
            _thermalSeries = AddTelemetryLine(_torqueAxisKey, SLoc.GetValue("SABT_Legend_ThermalLimit"), orange, LineStyle.Dash);

            _targetDividerAnnotation = new LineAnnotation
            {
                XAxisKey = _targetAxisKey,
                Type = LineAnnotationType.Vertical,
                Color = grey,
                StrokeThickness = 2,
                LineStyle = LineStyle.Dot,
                X = 0
            };

            _leftWaistBarAnnotation = new RectangleAnnotation
            {
                XAxisKey = _targetAxisKey,
                Fill = lighterBlue,
                Layer = AnnotationLayer.AboveSeries,
                MinimumX = (double) 1 / 13,
                MaximumX = (double) 3 / 13,
                MinimumY = _accelerationAxis.Minimum,
                MaximumY = _accelerationAxis.Minimum
            };

            _leftShoulderBarAnnotation = new RectangleAnnotation
            {
                XAxisKey = _targetAxisKey,
                Fill = lighterBlue,
                Layer = AnnotationLayer.AboveSeries,
                MinimumX = (double) 4 / 13,
                MaximumX = (double) 6 / 13,
                MinimumY = _accelerationAxis.Minimum,
                MaximumY = _accelerationAxis.Minimum
            };

            _rightShoulderBarAnnotation = new RectangleAnnotation
            {
                XAxisKey = _targetAxisKey,
                Fill = darkerBlue,
                Layer = AnnotationLayer.AboveSeries,
                MinimumX = (double) 7 / 13,
                MaximumX = (double) 9 / 13,
                MinimumY = _accelerationAxis.Minimum,
                MaximumY = _accelerationAxis.Minimum
            };

            _rightWaistBarAnnotation = new RectangleAnnotation
            {
                XAxisKey = _targetAxisKey,
                Fill = darkerBlue,
                Layer = AnnotationLayer.AboveSeries,
                MinimumX = (double) 10 / 13,
                MaximumX = (double) 12 / 13,
                MinimumY = _accelerationAxis.Minimum,
                MaximumY = _accelerationAxis.Minimum
            };

            TelemetryGraphModel.Annotations.Add(_targetDividerAnnotation);
            TelemetryGraphModel.Annotations.Add(_leftWaistBarAnnotation);
            TelemetryGraphModel.Annotations.Add(_rightWaistBarAnnotation);
            TelemetryGraphModel.Annotations.Add(_leftShoulderBarAnnotation);
            TelemetryGraphModel.Annotations.Add(_rightShoulderBarAnnotation);

            UpdateTelemetryGraphFilters();
        }

        /// <summary>Redraws the telemetry graph, providing enough time has passed since the last redraw to achieve the desired refresh rate</summary>
        private void RedrawGraph()
        {
            DateTime now = DateTime.UtcNow;
            if (now - _lastPlotRefresh >= PlotRefreshInterval)
            {
                TelemetryGraphModel.InvalidatePlot(true);
                _lastPlotRefresh = now;
            }
        }

        // <summary>Updates the visibility of the various plots</summary>
        private void UpdateTelemetryGraphFilters()
        {
            if (_surgeSeries != null)
            {
                _surgeSeries.IsVisible = Settings.ShowSurgePlot;
                ToggleThresholdlLine(_surgeMinimumAnnotation, Settings.ShowSurgePlot);
                ToggleThresholdlLine(_surgeMaximumAnnotation, Settings.ShowSurgePlot);
            }
            if (_swaySeries != null)
            {
                _swaySeries.IsVisible = Settings.ShowSwayPlot;
                ToggleThresholdlLine(_swayMinimumAnnotation, Settings.ShowSwayPlot);
                ToggleThresholdlLine(_swayMaximumAnnotation, Settings.ShowSwayPlot);
            }
            if (_heaveSeries != null)
            {
                _heaveSeries.IsVisible = Settings.ShowHeavePlot;
                ToggleThresholdlLine(_heaveMinimumAnnotation, Settings.ShowHeavePlot);
                ToggleThresholdlLine(_heaveMaximumAnnotation, Settings.ShowHeavePlot);
            }
            if (_leftWaistSeries != null)
            {
                _leftWaistSeries.IsVisible = Settings.ShowTorquePlot;
            }
            if (_rightWaistSeries != null)
            {
                _rightWaistSeries.IsVisible = Settings.ShowTorquePlot;
            }
            if (_leftShoulderSeries != null)
            {
                _leftShoulderSeries.IsVisible = Settings.ShowTorquePlot;
            }
            if (_rightShoulderSeries != null)
            {
                _rightShoulderSeries.IsVisible = Settings.ShowTorquePlot;
            }
            if (_thermalSeries != null)
            {
                _thermalSeries.IsVisible = Settings.ShowThermalPlot;
            }

            TelemetryGraphModel.InvalidatePlot(true);

            RedrawGraph();
        }

        /// <summary>Applies the given telemetry data to the telemetry graph and requests (but does not guarantee) a redraw</summary>
        private void UpdateTelemetryGraph(TelemetrySnapshot telemetrySnapshot, double leftwaistTorque, double rightwaistTorque, double leftShoulderTorque, double rightShoulderTorque)
        {
            double x = _plotPointIndex++;

            _surgeSeries.Points.Add(new DataPoint(x, telemetrySnapshot.Surge));
            _swaySeries.Points.Add(new DataPoint(x, telemetrySnapshot.Sway));
            _heaveSeries.Points.Add(new DataPoint(x, telemetrySnapshot.Heave));
            _leftWaistSeries.Points.Add(new DataPoint(x, leftwaistTorque * 100));
            _rightWaistSeries.Points.Add(new DataPoint(x, rightwaistTorque * 100));
            _leftShoulderSeries.Points.Add(new DataPoint(x, leftShoulderTorque * 100));
            _rightShoulderSeries.Points.Add(new DataPoint(x, rightShoulderTorque * 100));
            _thermalSeries.Points.Add(new DataPoint(x, MotorController?.ThermalOutputPercent ?? 100.0));

            if (_surgeSeries.Points.Count > _maximumPlotPoints)
            {
                _surgeSeries.Points.RemoveAt(0);
                _swaySeries.Points.RemoveAt(0);
                _heaveSeries.Points.RemoveAt(0);
                _leftWaistSeries.Points.RemoveAt(0);
                _rightWaistSeries.Points.RemoveAt(0);
                _leftShoulderSeries.Points.RemoveAt(0);
                _rightShoulderSeries.Points.RemoveAt(0);
                _thermalSeries.Points.RemoveAt(0);
            }

            double leftWaistTorqueClamped = ClampTo(leftwaistTorque, 0.0, 1.0);
            double rightWaistTorqueClamped = ClampTo(rightwaistTorque, 0.0, 1.0);
            double leftShoulderTorqueClamped = ClampTo(leftShoulderTorque, 0.0, 1.0);
            double rightShoulderTorqueClamped = ClampTo(rightShoulderTorque, 0.0, 1.0);

            double graphHeight = _accelerationAxis.Maximum - _accelerationAxis.Minimum;

            _leftWaistBarAnnotation.MinimumY = _accelerationAxis.Minimum;
            _leftWaistBarAnnotation.MaximumY = _accelerationAxis.Minimum + (leftWaistTorqueClamped * graphHeight);

            _rightWaistBarAnnotation.MinimumY = _accelerationAxis.Minimum;
            _rightWaistBarAnnotation.MaximumY = _accelerationAxis.Minimum + (rightWaistTorqueClamped * graphHeight);

            _leftShoulderBarAnnotation.MinimumY = _accelerationAxis.Minimum;
            _leftShoulderBarAnnotation.MaximumY = _accelerationAxis.Minimum + (leftShoulderTorqueClamped * graphHeight);

            _rightShoulderBarAnnotation.MinimumY = _accelerationAxis.Minimum;
            _rightShoulderBarAnnotation.MaximumY = _accelerationAxis.Minimum + (rightShoulderTorqueClamped * graphHeight);

            RedrawGraph();
        }

        /// <summary>Applies the given telemetry thresholds to the telemetry graph and requests (but does not guarantee) a redraw</summary>
        private void UpdateTelemetryGraphThresholds(DeviceSettings settings)
        {
            if (TelemetryGraphModel == null)
            {
                return;
            }

            _surgeMinimumAnnotation.Y = settings.MinimumSurge;
            _surgeMaximumAnnotation.Y = settings.MaximumSurge;
            _swayMinimumAnnotation.Y = settings.MinimumSway;
            _swayMaximumAnnotation.Y = settings.MaximumSway;
            _heaveMinimumAnnotation.Y = settings.MinimumHeave;
            _heaveMaximumAnnotation.Y = settings.MaximumHeave;

            TelemetryGraphModel.InvalidatePlot(true);

            RedrawGraph();
        }

        /// <summary>Adds and returns a new threshold line of the given color to the telemetry graph</summary>
        private LineAnnotation AddThresholdLine(OxyColor color)
        {
            LineAnnotation annotation = new LineAnnotation
            {
                Type = LineAnnotationType.Horizontal,
                Color = color,
                StrokeThickness = 2,
                LineStyle = LineStyle.Dot,
                Y = 0
            };

            TelemetryGraphModel.Annotations.Add(annotation);

            return annotation;
        }

        /// <summary>Toggles the removal/addition of an existing threshold line</summary>
        private void ToggleThresholdlLine(Annotation annotation, bool shouldShow)
        {
            if (annotation == null || TelemetryGraphModel == null)
            {
                return;
            }

            if (TelemetryGraphModel.Annotations.Contains(annotation))
            {
                if (!shouldShow)
                {
                    TelemetryGraphModel.Annotations.Remove(annotation);
                }
            }
            else
            {
                if (shouldShow)
                {
                    TelemetryGraphModel.Annotations.Add(annotation);
                }
            }
        }

        /// <summary>Adds and returns a new telemetry line of the given title, color and style to the telemetry graph</summary>
        private LineSeries AddTelemetryLine(string axisKey, string title, OxyColor color, LineStyle style = LineStyle.Solid)
        {
            LineSeries series = new LineSeries
            {
                YAxisKey = axisKey,
                Title = title,
                Color = color,
                StrokeThickness = 2,
                LineStyle = style
            };

            series.Points.Capacity = _maximumPlotPoints;

            TelemetryGraphModel.Series.Add(series);

            return series;
        }
    }
}
