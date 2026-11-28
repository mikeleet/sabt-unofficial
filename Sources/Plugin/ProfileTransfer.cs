using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace User.ActiveBeltTensioner
{
    /// <summary>One game/vehicle profile as stored in an exported profile file</summary>
    public sealed class ProfileRecord
    {
        public string Game { get; set; }
        public string GameLabel { get; set; }
        public string Vehicle { get; set; }
        public string VehicleLabel { get; set; }
        public double? MinimumSurge { get; set; }
        public double? MaximumSurge { get; set; }
        public double? MinimumSway { get; set; }
        public double? MaximumSway { get; set; }
        public double? MinimumHeave { get; set; }
        public double? MaximumHeave { get; set; }
        public double? SurgeStrength { get; set; }
        public double? SwayStrength { get; set; }
        public double? HeaveStrength { get; set; }
        public bool? SurgeInverted { get; set; }
        public bool? SwayInverted { get; set; }
        public bool? HeaveInverted { get; set; }
        public double? SmoothingFactor { get; set; }
        public double? EngineStrength { get; set; }
        public double? UpshiftingStrength { get; set; }
        public string UpshiftingModifiers { get; set; }
    }

    /// <summary>The JSON document written by profile export and read by profile import (upstream issue #121)</summary>
    public sealed class ProfileFile
    {
        public const string FormatName = "sabt-profiles";
        public const int CurrentVersion = 1;

        public string Format { get; set; } = FormatName;
        public int Version { get; set; } = CurrentVersion;
        public string Exported { get; set; }
        public string PluginVersion { get; set; }
        public List<ProfileRecord> Profiles { get; set; } = new List<ProfileRecord>();
    }

    /// <summary>Serialises, parses and validates exported profile files</summary>
    public static class ProfileTransfer
    {
        /// <summary>The profile properties carried in a profile file (all must be present on import)</summary>
        public static readonly string[] TuningPropertyNames =
        {
            nameof(ProfileRecord.MinimumSurge), nameof(ProfileRecord.MaximumSurge),
            nameof(ProfileRecord.MinimumSway), nameof(ProfileRecord.MaximumSway),
            nameof(ProfileRecord.MinimumHeave), nameof(ProfileRecord.MaximumHeave),
            nameof(ProfileRecord.SurgeStrength), nameof(ProfileRecord.SwayStrength), nameof(ProfileRecord.HeaveStrength),
            nameof(ProfileRecord.SurgeInverted), nameof(ProfileRecord.SwayInverted), nameof(ProfileRecord.HeaveInverted),
            nameof(ProfileRecord.SmoothingFactor), nameof(ProfileRecord.EngineStrength),
            nameof(ProfileRecord.UpshiftingStrength), nameof(ProfileRecord.UpshiftingModifiers)
        };

        private static readonly (string name, double minimum, double maximum)[] _ranges =
        {
            (nameof(ProfileRecord.MinimumSurge), -50, 50), (nameof(ProfileRecord.MaximumSurge), -50, 50),
            (nameof(ProfileRecord.MinimumSway), -50, 50), (nameof(ProfileRecord.MaximumSway), -50, 50),
            (nameof(ProfileRecord.MinimumHeave), -50, 100), (nameof(ProfileRecord.MaximumHeave), -50, 100),
            (nameof(ProfileRecord.SurgeStrength), 0, 200), (nameof(ProfileRecord.SwayStrength), 0, 200), (nameof(ProfileRecord.HeaveStrength), 0, 200),
            (nameof(ProfileRecord.SmoothingFactor), 0, 75), (nameof(ProfileRecord.EngineStrength), 0, 100), (nameof(ProfileRecord.UpshiftingStrength), 0, 100)
        };

        public static ProfileRecord ToRecord(GameTuningProfile profile)
        {
            return new ProfileRecord
            {
                Game = profile.Game ?? string.Empty,
                GameLabel = profile.GameLabel,
                Vehicle = profile.Vehicle ?? string.Empty,
                VehicleLabel = profile.VehicleLabel,
                MinimumSurge = profile.MinimumSurge,
                MaximumSurge = profile.MaximumSurge,
                MinimumSway = profile.MinimumSway,
                MaximumSway = profile.MaximumSway,
                MinimumHeave = profile.MinimumHeave,
                MaximumHeave = profile.MaximumHeave,
                SurgeStrength = profile.SurgeStrength,
                SwayStrength = profile.SwayStrength,
                HeaveStrength = profile.HeaveStrength,
                SurgeInverted = profile.SurgeInverted,
                SwayInverted = profile.SwayInverted,
                HeaveInverted = profile.HeaveInverted,
                SmoothingFactor = profile.SmoothingFactor,
                EngineStrength = profile.EngineStrength,
                UpshiftingStrength = profile.UpshiftingStrength,
                UpshiftingModifiers = profile.UpshiftingModifiers
            };
        }

        public static GameTuningProfile ToProfile(ProfileRecord record)
        {
            return new GameTuningProfile(record.Game ?? string.Empty, record.Vehicle ?? string.Empty, false)
            {
                GameLabel = string.IsNullOrWhiteSpace(record.GameLabel) ? (string.IsNullOrEmpty(record.Game) ? "✱" : record.Game) : record.GameLabel,
                VehicleLabel = string.IsNullOrWhiteSpace(record.VehicleLabel) ? (string.IsNullOrEmpty(record.Vehicle) ? "✱" : record.Vehicle) : record.VehicleLabel,
                MinimumSurge = record.MinimumSurge.Value,
                MaximumSurge = record.MaximumSurge.Value,
                MinimumSway = record.MinimumSway.Value,
                MaximumSway = record.MaximumSway.Value,
                MinimumHeave = record.MinimumHeave.Value,
                MaximumHeave = record.MaximumHeave.Value,
                SurgeStrength = record.SurgeStrength.Value,
                SwayStrength = record.SwayStrength.Value,
                HeaveStrength = record.HeaveStrength.Value,
                SurgeInverted = record.SurgeInverted.Value,
                SwayInverted = record.SwayInverted.Value,
                HeaveInverted = record.HeaveInverted.Value,
                SmoothingFactor = record.SmoothingFactor.Value,
                EngineStrength = record.EngineStrength.Value,
                UpshiftingStrength = record.UpshiftingStrength.Value,
                UpshiftingModifiers = record.UpshiftingModifiers
            };
        }

        /// <summary>Serialises the given profiles into an indented profile file document</summary>
        public static string Export(IEnumerable<GameTuningProfile> profiles, string pluginVersion)
        {
            var file = new ProfileFile
            {
                Exported = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                PluginVersion = pluginVersion,
                Profiles = profiles.Where(p => p != null).Select(ToRecord).ToList()
            };

            return JsonConvert.SerializeObject(file, Formatting.Indented);
        }

        /// <summary>Parses and validates a profile file document</summary>
        /// <param name="modifiersValidator">Validates an upshifting modifier string (null skips that check)</param>
        /// <returns>The valid records; <paramref name="errors"/> lists every problem found (any error rejects the whole file)</returns>
        public static List<ProfileRecord> Parse(string json, Func<string, bool> modifiersValidator, out List<string> errors)
        {
            errors = new List<string>();

            JObject root;

            try
            {
                root = JObject.Parse(json ?? string.Empty);
            }
            catch (Exception exception)
            {
                errors.Add("Not a valid JSON document (" + exception.Message + ")");

                return new List<ProfileRecord>();
            }

            if (!string.Equals((string)root["Format"], ProfileFile.FormatName, StringComparison.Ordinal))
            {
                errors.Add($"Not an SABT profile file (Format must be \"{ProfileFile.FormatName}\")");

                return new List<ProfileRecord>();
            }

            int version = root["Version"]?.Type == JTokenType.Integer ? (int)root["Version"] : -1;

            if (version < 1 || version > ProfileFile.CurrentVersion)
            {
                errors.Add($"Unsupported profile file version {root["Version"]} (supported: 1 to {ProfileFile.CurrentVersion})");

                return new List<ProfileRecord>();
            }

            if (!(root["Profiles"] is JArray items) || items.Count == 0)
            {
                errors.Add("The file contains no profiles");

                return new List<ProfileRecord>();
            }

            var records = new List<ProfileRecord>();
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < items.Count; i++)
            {
                string where = $"Profile {i + 1}";

                if (!(items[i] is JObject item))
                {
                    errors.Add(where + ": not an object");

                    continue;
                }

                ProfileRecord record;

                try
                {
                    record = item.ToObject<ProfileRecord>();
                }
                catch (Exception exception)
                {
                    errors.Add(where + ": " + exception.Message);

                    continue;
                }

                record.Game = record.Game ?? string.Empty;
                record.Vehicle = record.Vehicle ?? string.Empty;
                where += $" ({(record.Game == string.Empty ? "*" : record.Game)} > {(record.Vehicle == string.Empty ? "*" : record.Vehicle)})";

                if (record.Game == string.Empty && record.Vehicle != string.Empty)
                {
                    errors.Add(where + ": a vehicle profile needs a game");
                }

                foreach (string name in TuningPropertyNames)
                {
                    if (typeof(ProfileRecord).GetProperty(name).GetValue(record) == null)
                    {
                        errors.Add(where + ": missing " + name);
                    }
                }

                foreach (var (name, minimum, maximum) in _ranges)
                {
                    object value = typeof(ProfileRecord).GetProperty(name).GetValue(record);

                    if (value is double number && (double.IsNaN(number) || number < minimum || number > maximum))
                    {
                        errors.Add($"{where}: {name} {number.ToString(CultureInfo.InvariantCulture)} is outside {minimum} to {maximum}");
                    }
                }

                if (record.MinimumSurge > record.MaximumSurge || record.MinimumSway > record.MaximumSway || record.MinimumHeave > record.MaximumHeave)
                {
                    errors.Add(where + ": a minimum limit is larger than its maximum");
                }

                if (record.UpshiftingModifiers != null && modifiersValidator != null && !modifiersValidator(record.UpshiftingModifiers))
                {
                    errors.Add(where + ": invalid UpshiftingModifiers '" + record.UpshiftingModifiers + "'");
                }

                if (!keys.Add(SimplifiedKey(record.Game) + "|" + SimplifiedKey(record.Vehicle)))
                {
                    errors.Add(where + ": duplicate of an earlier profile in the same file");
                }

                records.Add(record);
            }

            return errors.Count == 0 ? records : new List<ProfileRecord>();
        }

        private static string SimplifiedKey(string value)
        {
            return new string((value ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        }
    }
}
