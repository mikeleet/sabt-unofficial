using Newtonsoft.Json.Linq;
using SimHub;
using System;
using System.IO;

namespace User.ActiveBeltTensioner
{
    /// <summary>Converts a settings file written by the v0.x two-motor plugin (and the unofficial v1 fork) to the current schema</summary>
    /// <remarks>
    /// The old file has the same name but a different schema: tensions, strengths and smoothing are on a 0-1000 scale
    /// (1000 = full), and there is no PluginVersion. Loaded as-is, MaximumTension 600 would be clamped to 100% and a
    /// smoothing of 299 would become an unstable 2.99 EMA weight, so the file is converted before it is deserialised.
    /// </remarks>
    public static class LegacySettingsMigration
    {
        public static string SettingsPath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PluginsData", "Common", "DevicePlugin.SimpleActiveBeltTensioner.json"); }
        }

        /// <summary>Whether the given settings document uses the old (v0.x / v1 fork) schema</summary>
        public static bool IsLegacy(JObject raw)
        {
            if (raw == null || raw["PluginVersion"] != null)
            {
                return false;
            }

            return raw["BrakingStrength"] != null || raw["CorneringStrength"] != null || raw["MinimumTension"] != null || raw["SerialPort"] != null;
        }

        /// <summary>Applies the values of an old settings document to the given (new, default) settings</summary>
        public static void Apply(JObject raw, DeviceSettings settings)
        {
            double Scale(string key, double fallback) => raw[key] != null && raw[key].Type != JTokenType.Null ? Clamp((double)raw[key] / 10.0, 0.0, 100.0) : fallback;
            double Copy(string key, double fallback) => raw[key] != null && raw[key].Type != JTokenType.Null ? (double)raw[key] : fallback;
            bool Flag(string key, bool fallback) => raw[key] != null && raw[key].Type == JTokenType.Boolean ? (bool)raw[key] : fallback;

            // Tension (0-1000 -> 0-100%)
            double maximum = Math.Max(Scale("MaximumTension", settings.MaximumTension), 1.0);
            settings.MaximumTension = 100.0;
            settings.RestingTension = Math.Min(Scale("MinimumTension", 0.0), maximum - settings.ControlStep);
            settings.MaximumTension = maximum;
            settings.IdleTension = Scale("IdleTension", settings.IdleTension);

            // Smoothing (0-750 fraction of 1000 -> percent, capped at the new 75% maximum)
            settings.SmoothingFactor = Clamp(Copy("SmoothingFactor", 100.0) / 10.0, 0.0, 75.0);

            // Effect strengths (0-1000 -> percent; braking drives surge, cornering sway, landing heave)
            settings.SurgeStrength = Scale("BrakingStrength", 100.0);
            settings.SwayStrength = Scale("CorneringStrength", 100.0);
            settings.HeaveStrength = Scale("LandingStrength", 0.0);
            settings.UpshiftingStrength = Scale("ShiftingStrength", 0.0);

            // Limits (same m/s² units)
            settings.MinimumSurge = -100; settings.MaximumSurge = 100;
            settings.MinimumSurge = Copy("MinimumSurge", -8.0); settings.MaximumSurge = Copy("MaximumSurge", 25.0);
            settings.MinimumSway = -100; settings.MaximumSway = 100;
            settings.MinimumSway = Copy("MinimumSway", -25.0); settings.MaximumSway = Copy("MaximumSway", 25.0);
            settings.MinimumHeave = -100; settings.MaximumHeave = 100;
            settings.MinimumHeave = Copy("MinimumHeave", -25.0); settings.MaximumHeave = Copy("MaximumHeave", 75.0);

            // Fork options
            settings.IsAdaptiveNormalizationEnabled = Flag("IsAdaptiveNormalizationEnabled", false);
            settings.IsAutoReconnectEnabled = true; // v2: always on after migration (the in-game recovery path)
            settings.AutoReconnectDelay = Math.Max(0.5, Copy("AutoReconnectDelay", 1.0));
            settings.SuppressActivationWarning = Flag("SuppressActivationWarning", false);
            settings.StartAutomatically = Flag("StartAutomatically", false);

            // Motors: the old plugin always used identifier 1 as the left and 2 as the right shoulder motor (swapped when flipped),
            // and drove motor 2 in the opposite direction; that maps exactly onto Clockwise / Anti-Clockwise here
            bool isFlipped = Flag("IsFlipped", false);

            settings.MotorConfigurations.Clear();
            settings.MotorConfigurations.Add(new MotorConfiguration { Identifier = 1, Mapping = isFlipped ? Motor.MotorMapping.RightShoulder.Key : Motor.MotorMapping.LeftShoulder.Key, Direction = Motor.MotorDirection.Clockwise.Key });
            settings.MotorConfigurations.Add(new MotorConfiguration { Identifier = 2, Mapping = isFlipped ? Motor.MotorMapping.LeftShoulder.Key : Motor.MotorMapping.RightShoulder.Key, Direction = Motor.MotorDirection.AntiClockwise.Key });
            settings.MotorConfigurations.Add(new MotorConfiguration { Identifier = 3 });
            settings.MotorConfigurations.Add(new MotorConfiguration { Identifier = 4 });
        }

        /// <summary>If the settings file on disk uses the old schema, converts it (keeping a copy of the original) and returns the converted settings; otherwise null</summary>
        public static DeviceSettings TryMigrateFile()
        {
            try
            {
                string path = SettingsPath;

                if (!File.Exists(path))
                {
                    return null;
                }

                JObject raw = JObject.Parse(File.ReadAllText(path));

                if (!IsLegacy(raw))
                {
                    return null;
                }

                string backup = Path.Combine(Path.GetDirectoryName(path), "DevicePlugin.SimpleActiveBeltTensioner.v1-backup.json");

                if (!File.Exists(backup))
                {
                    File.Copy(path, backup);
                }

                DeviceSettings settings = new DeviceSettings();
                Apply(raw, settings);

                Logging.Current.Warn($"SABT: Converted old-format settings (v0.x/v1 fork) to the current format; original kept as '{backup}'. Max {settings.MaximumTension}%, idle {settings.IdleTension}%, smoothing {settings.SmoothingFactor}%. Motors 1/2 mapped to the shoulders as before.");

                return settings;
            }
            catch (Exception exception)
            {
                Logging.Current.Warn("SABT: Could not check for old-format settings (" + exception.Message + ")");

                return null;
            }
        }

        private static double Clamp(double value, double minimum, double maximum)
        {
            return Math.Max(minimum, Math.Min(maximum, value));
        }
    }
}
