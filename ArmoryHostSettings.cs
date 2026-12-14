using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BepInEx.Configuration;
using Y4NGZUpgrades.Weapons;

namespace BetterArmory
{
    /// <summary>
    /// The host's gameplay settings on a lobby client. Every <see cref="HostSetting{T}"/> registers
    /// here when it is bound (<see cref="BindHostSetting{T}(ConfigFile, string, string, T, string)"/>),
    /// in bind order. A host sends <see cref="Encode"/>, the values it plays with; a client applies
    /// it with <see cref="TryApplySnapshot"/> and goes back to its own values with
    /// <see cref="UseOwnSettings"/>, which also takes up this player's own edits of a key the
    /// catalog pass reads (<see cref="HostSetting{T}.Apply"/>). Host values live in memory only: no
    /// entry is written, so the client's config file never changes.
    ///
    /// Wire format: <c>byte</c> format version, <c>int</c> count, then per key
    /// <c>string section</c>, <c>string key</c>, <c>string value</c> (<see cref="BinaryWriter"/>,
    /// UTF-8; the value is <see cref="TomlTypeConverter"/> text). A NaN or infinite number is never
    /// sent and never applied. Unity-free, so a console process that binds the real config and
    /// registers nothing can call it.
    /// </summary>
    internal static class ArmoryHostSettings
    {
        internal const byte FormatVersion = 1;

        /// <summary>The largest snapshot a host sends and a client reads.</summary>
        internal const int MaxSnapshotBytes = 65536;

        private static readonly List<HostSetting> Settings = new List<HostSetting>();
        private static readonly List<ConfigDefinition> Keys = new List<ConfigDefinition>();
        private static readonly Dictionary<(string Section, string Key), int> IndexOf =
            new Dictionary<(string Section, string Key), int>();

        /// <summary>Every registered key, in bind order: what <see cref="Encode"/> sends, less any key
        /// whose value is a NaN or infinite number.</summary>
        internal static IReadOnlyList<ConfigDefinition> SentKeys => Keys;

        /// <summary>True from a snapshot that applied until <see cref="UseOwnSettings"/>.</summary>
        internal static bool UsingHostSettings { get; private set; }

        /// <summary>True on a lobby client from joining until it leaves, set by
        /// <see cref="ArmoryHostSettingsNet"/> before it starts the lobby's settings. A key whose host
        /// sent no value then plays its default instead of this player's own where a split lobby would
        /// break (<see cref="StorageModeRules.InUse"/>).</summary>
        internal static bool LobbyClient { get; set; }

        /// <summary>Changes each time the values the game reads change.</summary>
        internal static int Revision { get; private set; }

        /// <summary>Keys the snapshot in use set, and entries it carried that this build skipped (an
        /// unknown key, or a value that does not parse or is a NaN or infinite number).</summary>
        internal static int SnapshotKeyCount { get; private set; }
        internal static int SnapshotSkippedCount { get; private set; }

        internal static HostSetting<T> BindHostSetting<T>(
            this ConfigFile config, string section, string key, T defaultValue, string description) =>
            Register(config.Bind(section, key, defaultValue, description));

        internal static HostSetting<T> BindHostSetting<T>(
            this ConfigFile config, string section, string key, T defaultValue, ConfigDescription description) =>
            Register(config.Bind(section, key, defaultValue, description));

        /// <summary>A key bound again (the config checks bind once per process) replaces its earlier
        /// holder in place, so it is listed and sent once.</summary>
        private static HostSetting<T> Register<T>(ConfigEntry<T> entry)
        {
            var setting = new HostSetting<T>(entry);
            ConfigDefinition definition = entry.Definition;
            if (IndexOf.TryGetValue((definition.Section, definition.Key), out int index))
            {
                Settings[index] = setting;
                return setting;
            }

            IndexOf[(definition.Section, definition.Key)] = Settings.Count;
            Settings.Add(setting);
            Keys.Add(definition);
            return setting;
        }

        /// <summary>
        /// The value this player plays with of every registered key (<see cref="HostSetting{T}.Value"/>):
        /// a key the catalog pass reads sends the value of its last pass, not a later edit of its
        /// entry. A NaN or infinite number is left out, so the client keeps its own for that key.
        /// </summary>
        internal static byte[] Encode()
        {
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(FormatVersion);
                writer.Write(0); // the count, written once known
                int count = 0;
                for (int i = 0; i < Settings.Count; i++)
                {
                    object value = Settings[i].BoxedValue;
                    if (!IsFinite(value))
                        continue;

                    ConfigEntryBase entry = Settings[i].EntryBase;
                    writer.Write(entry.Definition.Section);
                    writer.Write(entry.Definition.Key);
                    writer.Write(TomlTypeConverter.ConvertToString(value, entry.SettingType));
                    count++;
                }
                writer.Seek(sizeof(byte), SeekOrigin.Begin);
                writer.Write(count);
            }
            return stream.ToArray();
        }

        /// <summary>
        /// Uses the host's values in <paramref name="data"/>. Each value is parsed for its entry's
        /// type and clamped to the entry's acceptable values; a key this build does not know, or a
        /// value that does not parse or is a NaN or infinite number, is skipped and counted. A
        /// registered key the host did not send keeps this player's own value. Then the catalogs
        /// follow (<see cref="ArmoryContentConfig.ApplyToCatalogs"/>). Nothing changes when the data
        /// cannot be read; when the catalog pass throws, this player's own values are applied again
        /// and the snapshot is refused. Applying the same data again changes nothing.
        /// </summary>
        internal static bool TryApplySnapshot(byte[] data, out string problem)
        {
            problem = null;
            if (data == null || data.Length == 0)
            {
                problem = "the snapshot is empty";
                return false;
            }
            if (data.Length > MaxSnapshotBytes)
            {
                problem = $"the snapshot is {data.Length} bytes, over the {MaxSnapshotBytes}-byte limit";
                return false;
            }

            var values = new object[Settings.Count];
            var sent = new bool[Settings.Count];
            int keys = 0;
            int skipped = 0;
            try
            {
                using var reader = new BinaryReader(new MemoryStream(data, writable: false), Encoding.UTF8);
                byte version = reader.ReadByte();
                if (version != FormatVersion)
                {
                    problem = $"format version {version}; this build reads {FormatVersion}";
                    return false;
                }

                int count = reader.ReadInt32();
                if (count < 0 || count > data.Length)
                {
                    problem = $"the snapshot declares {count} keys";
                    return false;
                }

                for (int i = 0; i < count; i++)
                {
                    string section = reader.ReadString();
                    string key = reader.ReadString();
                    string text = reader.ReadString();
                    if (!IndexOf.TryGetValue((section, key), out int index)
                        || !TryParse(Settings[index].EntryBase, text, out object value))
                    {
                        skipped++;
                        continue;
                    }

                    if (!sent[index])
                        keys++;
                    sent[index] = true;
                    values[index] = value;
                }
            }
            catch (Exception e)
            {
                problem = e.Message;
                return false;
            }

            bool changed = !UsingHostSettings;
            for (int i = 0; i < Settings.Count; i++)
                changed |= sent[i] ? Settings[i].UseHost(values[i]) : Settings[i].UseOwn();

            if (changed)
            {
                Revision++;
                try
                {
                    ArmoryContentConfig.ApplyToCatalogs();
                }
                catch (Exception e)
                {
                    problem = $"the catalog pass failed: {e.Message}";
                    DropHostValues();
                    Revision++;
                    try
                    {
                        ArmoryContentConfig.ApplyToCatalogs();
                    }
                    catch (Exception again)
                    {
                        Plugin.Log?.LogWarning(
                            $"[BetterArmory] Returning to this player's Better Armory settings failed: {again.Message}");
                    }
                    return false;
                }
            }

            UsingHostSettings = true;
            SnapshotKeyCount = keys;
            SnapshotSkippedCount = skipped;
            return true;
        }

        /// <summary>Drops every host value, then the catalogs follow this player's own values,
        /// including an edit of a key the catalog pass reads made since its last pass.</summary>
        internal static void UseOwnSettings()
        {
            if (DropHostValues())
            {
                Revision++;
                ArmoryContentConfig.ApplyToCatalogs();
            }
        }

        /// <summary>Drops every host value. True when a host value was in use or a value the game
        /// reads differs from this player's own.</summary>
        private static bool DropHostValues()
        {
            bool changed = UsingHostSettings;
            for (int i = 0; i < Settings.Count; i++)
                changed |= Settings[i].UseOwn();

            UsingHostSettings = false;
            SnapshotKeyCount = 0;
            SnapshotSkippedCount = 0;
            return changed;
        }

        private static bool TryParse(ConfigEntryBase entry, string text, out object value)
        {
            try
            {
                value = TomlTypeConverter.ConvertToValue(text, entry.SettingType);
                if (!IsFinite(value))
                {
                    value = null;
                    return false;
                }

                AcceptableValueBase acceptable = entry.Description?.AcceptableValues;
                if (acceptable != null && value != null)
                    value = acceptable.Clamp(value);
                return value != null;
            }
            catch (Exception)
            {
                value = null;
                return false;
            }
        }

        /// <summary>False for a NaN or infinite <c>float</c> or <c>double</c>; true for any other value.</summary>
        private static bool IsFinite(object value) =>
            value is float f ? float.IsFinite(f) : !(value is double d) || double.IsFinite(d);
    }
}
