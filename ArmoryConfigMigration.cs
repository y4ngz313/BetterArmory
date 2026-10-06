using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;

namespace BetterArmory
{
    /// <summary>
    /// One-time carry-over of settings whose file, section or key changed underneath the player
    /// (#269).
    ///
    /// <b>Two moves happened.</b> Phase 2 (#266) lifted every weapon and ammunition setting out of
    /// <c>com.y4ngz.upgrades.cfg</c> into this plugin's own file, keeping the key names verbatim so
    /// nothing was lost in the same commit that moved it — but a value tuned in the old file does
    /// NOT follow a plugin into a new config file, so an upgrading player silently reverted to
    /// defaults anyway. Phase 4 then renamed the ammunition keys into per-family sections, because
    /// "Rounds Per .357 Box" describes a calibre no weapon has fired since #148.
    ///
    /// <b>What this does.</b> After every <c>Bind</c> has run, for each entry that the CURRENT file
    /// does not already define, look for its legacy spelling — first in this plugin's own file (a
    /// player who ran phase 2 or 3), then in <c>com.y4ngz.upgrades.cfg</c> (a player coming from the
    /// combined mod) — and write the found value into the bound entry, then save.
    ///
    /// <b>What this must not do.</b> Nothing is deleted from the old Upgrades file: it is still the
    /// live config of a plugin that is still installed, and a migration that eats another plugin's
    /// settings file is unrecoverable. Nothing is written over a value the current file already
    /// holds, so re-running is a no-op and a player who has since re-tuned a key keeps their edit.
    ///
    /// <b>Mechanism.</b> Both files are read as raw text rather than through
    /// <c>ConfigFile.OrphanedEntries</c>, which is not part of BepInEx 5's public surface and in any
    /// case only ever sees THIS plugin's file. The parser is the small subset of TOML that BepInEx
    /// writes: <c>[Section]</c> headers, <c>Key = value</c> lines, <c>#</c> comments. Values are
    /// turned back into typed values by BepInEx's own <see cref="TomlTypeConverter"/>, so a bool, an
    /// int, a float and an enum all round-trip exactly as the config file would have parsed them.
    /// </summary>
    internal static class ArmoryConfigMigration
    {
        private const string LogPrefix = "[Y4NGZArmoryConfig]";

        /// <summary>The plugin whose config file phase 2 moved these settings out of.</summary>
        internal const string UpgradesConfigFileName = "com.y4ngz.upgrades.cfg";

        /// <summary>
        /// Section/key pairs that CHANGED spelling in phase 4, newest first. Every other migrated
        /// entry keeps its section and key and is matched by identity, so this table only has to
        /// carry the renames.
        ///
        /// Keep this table complete: an entry missing from here is a setting that silently reverts
        /// to its default for every existing player, which is the exact failure the phase 2 comment
        /// in <see cref="Plugin"/> refused to cause and deferred to this file.
        /// </summary>
        internal static readonly (string NewSection, string NewKey, string OldSection, string OldKey)[]
            RenamedKeys =
            {
                ("Ammo: Shotgun Shells", "Rounds Per Box", "Ammo", "Rounds Per Shotgun Shells Box"),
                ("Ammo: Small Caliber Rounds", "Rounds Per Box", "Ammo", "Rounds Per .357 Box"),
                ("Ammo: Heavy Caliber Rounds", "Rounds Per Box", "Ammo", "Rounds Per Heavy Caliber Box"),
                ("Ammo: Fuel", "Rounds Per Box", "Ammo", "Rounds Per Fuel Tank"),

                // NOTHING FOR THE #286 DAMAGE SPLIT, ON PURPOSE. "Damage Near"/"Damage Far" were
                // retired rather than renamed: their value meant player health and was divided by 20
                // and clamped to [1, 5] before it reached a creature, while "Enemy Damage Near" is
                // raw enemy force on a scale where a Bracken has 5 hit points. Carrying a tuned 55
                // across would read as 55 force and one-shot every creature in the game, so those
                // keys are listed in <see cref="RetiredKeys"/> and PRUNED instead of migrated. The
                // friendly-fire half is not migrated either: the new "Player Damage" defaults already
                // reproduce the old effective numbers exactly, so a player who never touched the key
                // is unaffected and a player who did re-tunes one key once.
                ("Ammo: Shotgun Shells", "Interior Spawn Rarity", "Ammo", "Scrap Pool Rarity Shotgun Shells"),
                ("Ammo: Small Caliber Rounds", "Interior Spawn Rarity", "Ammo", "Scrap Pool Rarity .357 Rounds"),
                ("Ammo: Heavy Caliber Rounds", "Interior Spawn Rarity", "Ammo", "Scrap Pool Rarity Heavy Caliber Rounds"),
                ("Ammo: Fuel", "Interior Spawn Rarity", "Ammo", "Scrap Pool Rarity Fuel Tank"),
                ("Ammo: Grenades", "Interior Spawn Rarity", "Ammo", "Scrap Pool Rarity Grenade"),
            };

        /// <summary>
        /// Keys that were REMOVED rather than renamed, and whose old lines must not survive in a
        /// player's config file (#286).
        ///
        /// A rename belongs in <see cref="RenamedKeys"/>, where the value follows the setting. This
        /// table is the opposite case: the setting is gone and its value is meaningless — or worse
        /// than meaningless, when the number would be read as a different unit by whoever reads the
        /// file next. BepInEx keeps an unbound key it finds on disk as an orphan and writes it back
        /// out on every save, so without this a retired key sits in the file forever, looks live, and
        /// a player edits it and reports that nothing happened.
        ///
        /// The section here is a <b>prefix</b> match, because these live under one generated section
        /// per weapon ("Weapon: Assault Rifle", "Weapon: Pistol", ...) and the whole point is to
        /// catch every one of them without listing weapons that may not be registered any more.
        /// </summary>
        internal static readonly (string SectionPrefix, string Key)[] RetiredKeys =
        {
            // #286 split enemy damage (vanilla force, direct) from player damage (health), so the one
            // ambiguous pair became "Enemy Damage Near/Far" + "Player Damage Near/Far". See the note
            // in RenamedKeys for why no value is carried across.
            ("Weapon: ", "Damage Near"),
            ("Weapon: ", "Damage Far"),
            // #401 turned the flame thrower's tick pair into one rate, "Enemy Damage Per Second".
            // Retired, not renamed: every profile that ever launched has "1" and "1" written into
            // it, and carrying either across would keep the rejected ~2 per second alive.
            ("Weapon: ", "Enemy Damage Per Tick"),
            ("Weapon: ", "Damage Tick Interval Seconds"),
        };

        /// <summary>
        /// 0 = a profile written before this stamp existed, i.e. every config file shipped up to and
        /// including 1.0.4.
        /// 1 = the dev/debug spawn keys ship disabled (#353).
        /// </summary>
        internal const int CurrentDevDefaultsVersion = 1;

        internal const string DevDefaultsSection = "Advanced";
        internal const string DevDefaultsKey = "Dev Defaults Version";

        /// <summary>
        /// Keys whose DEFAULT changed from "on" to "off" for release, with the exact value they used
        /// to ship at (#353).
        ///
        /// A default only reaches a player who has no config file. Every profile that ever launched
        /// 1.0.4 has "Dev Spawn Enabled = true" written into it verbatim, so flipping the literal in
        /// <see cref="Plugin"/> would leave the entire installed base dev-spawning weapons and free
        /// ammunition — the exact silent-stale-value failure <c>UpgradePriceMigration</c> exists for
        /// on the Upgrades side. This is neither a rename (<see cref="RenamedKeys"/>: the
        /// value follows the setting) nor a retirement (<see cref="RetiredKeys"/>: the setting is
        /// gone). The setting stays, and its value is reset once.
        ///
        /// <b>Only the stale shipped value is touched, and only once.</b> A stored value that is not
        /// the old default is a deliberate edit and is left alone, and the stamp below means a player
        /// who turns dev spawning back on after the reset keeps it on across every later boot.
        /// </summary>
        internal static readonly (string Section, string Key, string ShippedOnValue)[] RetiredDevDefaults =
        {
            ("Weapons", "Dev Spawn Enabled", "true"),
            ("Weapons", "Dev Auto Spawn", "true"),
            // Not a spawner, but the same class of problem: it hands out free rounds on equip.
            ("Weapons", "Dev Grant Shells When Empty", "8"),
            ("Ammo", "Dev Spawn Key Enabled", "true"),
        };

        /// <summary>Raw contents of this plugin's config file as it was BEFORE any bind ran, or an
        /// empty table when the file does not exist yet. Captured at the top of Awake.</summary>
        private static Dictionary<string, string> _ownFileBeforeBind;

        private static Dictionary<string, string> _upgradesFile;

        /// <summary>
        /// Snapshot both source files. MUST be called before the first <c>Config.Bind</c>: binding
        /// writes defaults into the file, after which "the file already defines this key" can no
        /// longer distinguish a user's value from a default that was just created.
        /// </summary>
        internal static void CaptureSources(string ownConfigPath)
        {
            _ownFileBeforeBind = ReadCfg(ownConfigPath);

            string upgradesPath = null;
            try
            {
                upgradesPath = Path.Combine(Paths.ConfigPath, UpgradesConfigFileName);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Could not resolve the BepInEx config path: {e.Message}");
            }

            _upgradesFile = ReadCfg(upgradesPath);
        }

        /// <summary>
        /// Fill every bound entry the current file does not define from its legacy spelling.
        /// Returns the number of values carried over.
        /// </summary>
        internal static int Apply(ConfigFile config)
        {
            if (config == null || _ownFileBeforeBind == null)
                return 0;

            var renames = new Dictionary<string, (string OldSection, string OldKey)>(StringComparer.OrdinalIgnoreCase);
            foreach (var rename in RenamedKeys)
                renames[Compose(rename.NewSection, rename.NewKey)] = (rename.OldSection, rename.OldKey);

            int migrated = 0;
            foreach (KeyValuePair<ConfigDefinition, ConfigEntryBase> pair in config)
            {
                ConfigDefinition definition = pair.Key;
                ConfigEntryBase entry = pair.Value;
                if (definition == null || entry == null)
                    continue;

                string composed = Compose(definition.Section, definition.Key);

                // Already present in this plugin's own file from an earlier run: that value has
                // already been loaded into the entry and must never be overwritten.
                if (_ownFileBeforeBind.ContainsKey(composed))
                    continue;

                if (!renames.TryGetValue(composed, out var legacy))
                    legacy = (definition.Section, definition.Key);

                string legacyComposed = Compose(legacy.OldSection, legacy.OldKey);
                if (!_ownFileBeforeBind.TryGetValue(legacyComposed, out string raw)
                    && !(_upgradesFile != null && _upgradesFile.TryGetValue(legacyComposed, out raw)))
                {
                    continue;
                }

                // An unchanged section/key that is absent from BOTH files has nothing to migrate;
                // an unchanged one found only in the Upgrades file is a combined-mod carry-over.
                if (string.IsNullOrEmpty(raw))
                    continue;

                try
                {
                    entry.BoxedValue = TomlTypeConverter.ConvertToValue(raw, entry.SettingType);
                    migrated++;
                    Plugin.Log?.LogInfo(
                        $"{LogPrefix} Migrated [{legacy.OldSection}] {legacy.OldKey} = {raw} " +
                        $"-> [{definition.Section}] {definition.Key}.");
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning(
                        $"{LogPrefix} Could not migrate [{legacy.OldSection}] {legacy.OldKey} " +
                        $"(value '{raw}') into [{definition.Section}] {definition.Key}; the default " +
                        $"stands: {e.Message}");
                }
            }

            if (migrated > 0)
            {
                try
                {
                    config.Save();
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning($"{LogPrefix} Migration could not save the config file: {e.Message}");
                }

                Plugin.Log?.LogMessage(
                    $"{LogPrefix} Carried over {migrated} setting(s) from the pre-split config. " +
                    "Nothing was removed from com.y4ngz.upgrades.cfg.");
            }

            return migrated;
        }

        /// <summary>
        /// Drop every <see cref="RetiredKeys"/> line from this plugin's config file. Returns how many
        /// were removed. Call AFTER <see cref="Apply"/>, so a retired key is never read and then
        /// deleted in the same pass.
        ///
        /// <b>Why this needs reflection.</b> A key the file defines but no <c>Bind</c> claims becomes
        /// an ORPHAN, and <c>ConfigFile.Save</c> writes the orphan table back out alongside the live
        /// entries — that is deliberate on BepInEx's part, so a setting temporarily unbound by a
        /// disabled feature is not destroyed. It also means a retired key is immortal: rewriting the
        /// file by hand does not help, because the next save from any source restores it from the
        /// in-memory table. <c>ConfigFile.OrphanedEntries</c> is private with no public remover, so
        /// the table itself is the only place the line can be removed, and reflection is the only way
        /// in. Everything is guarded: on any failure the stale lines simply remain, which is exactly
        /// the behaviour before this method existed.
        ///
        /// <b>What this must not do.</b> Same rule as the rest of this file — it touches only THIS
        /// plugin's config, never <c>com.y4ngz.upgrades.cfg</c>, and it removes only keys named in
        /// <see cref="RetiredKeys"/>, never anything merely unrecognised. An unrecognised orphan is
        /// usually a setting from a feature that is currently switched off.
        /// </summary>
        internal static int PruneRetiredKeys(ConfigFile config)
        {
            if (config == null || RetiredKeys.Length == 0)
                return 0;

            try
            {
                PropertyInfo property = typeof(ConfigFile).GetProperty(
                    "OrphanedEntries", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (property?.GetValue(config) is not Dictionary<ConfigDefinition, string> orphans
                    || orphans.Count == 0)
                {
                    return 0;
                }

                var doomed = new List<ConfigDefinition>();
                foreach (ConfigDefinition definition in orphans.Keys)
                {
                    if (definition == null)
                        continue;

                    foreach (var retired in RetiredKeys)
                    {
                        if (!string.Equals(definition.Key, retired.Key, StringComparison.Ordinal))
                            continue;
                        if (definition.Section == null
                            || !definition.Section.StartsWith(retired.SectionPrefix, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        doomed.Add(definition);
                        break;
                    }
                }

                if (doomed.Count == 0)
                    return 0;

                foreach (ConfigDefinition definition in doomed)
                {
                    orphans.Remove(definition);
                    Plugin.Log?.LogInfo(
                        $"{LogPrefix} Removed retired setting [{definition.Section}] {definition.Key}; " +
                        "it no longer means anything and its replacement is bound alongside it.");
                }

                config.Save();
                Plugin.Log?.LogMessage(
                    $"{LogPrefix} Pruned {doomed.Count} retired setting(s) from the config file.");
                return doomed.Count;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning(
                    $"{LogPrefix} Could not prune retired settings; the stale lines stay in the file " +
                    $"and are otherwise inert: {e.Message}");
                return 0;
            }
        }

        /// <summary>
        /// Reset every <see cref="RetiredDevDefaults"/> entry that still holds the value it shipped
        /// at before the default flipped, then stamp the file so this never runs again. Returns how
        /// many values were reset.
        ///
        /// Call AFTER <see cref="Apply"/> and <see cref="PruneRetiredKeys"/>: Apply may itself be the
        /// pass that carries an old dev-spawn value in from the pre-split file, and it must land
        /// before this decides what the entry holds.
        ///
        /// The stamp is bound here rather than in <c>BindConfig</c> on purpose — it is bookkeeping,
        /// not a setting, and binding it after Apply keeps it out of that pass's entry walk.
        /// </summary>
        internal static int ResetRetiredDevDefaults(ConfigFile config)
        {
            if (config == null || RetiredDevDefaults.Length == 0)
                return 0;

            ConfigEntry<int> stamp;
            try
            {
                stamp = config.Bind(
                    DevDefaultsSection, DevDefaultsKey, 0,
                    "Bookkeeping, not a setting. Records which one-time default resets have already " +
                    "been applied to this file so they are never re-applied over a deliberate edit. " +
                    "Lower it only to force those resets to run again.");
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning(
                    $"{LogPrefix} Could not bind the dev-defaults stamp; dev/debug settings in this " +
                    $"file are left exactly as they are: {e.Message}");
                return 0;
            }

            if (stamp.Value >= CurrentDevDefaultsVersion)
                return 0;

            int reset = 0;
            foreach (KeyValuePair<ConfigDefinition, ConfigEntryBase> pair in config)
            {
                ConfigDefinition definition = pair.Key;
                ConfigEntryBase entry = pair.Value;
                if (definition == null || entry == null)
                    continue;

                foreach (var retired in RetiredDevDefaults)
                {
                    if (!string.Equals(definition.Section, retired.Section, StringComparison.Ordinal)
                        || !string.Equals(definition.Key, retired.Key, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    try
                    {
                        object shippedOn = TomlTypeConverter.ConvertToValue(
                            retired.ShippedOnValue, entry.SettingType);

                        // Anything other than the old shipped value is a deliberate edit and stands.
                        if (!Equals(entry.BoxedValue, shippedOn) || Equals(entry.DefaultValue, shippedOn))
                            break;

                        entry.BoxedValue = entry.DefaultValue;
                        reset++;
                        Plugin.Log?.LogInfo(
                            $"{LogPrefix} Reset [{definition.Section}] {definition.Key} from its " +
                            $"retired dev default {retired.ShippedOnValue} to {entry.DefaultValue}.");
                    }
                    catch (Exception e)
                    {
                        Plugin.Log?.LogWarning(
                            $"{LogPrefix} Could not reset [{definition.Section}] {definition.Key}; " +
                            $"its stored value stands: {e.Message}");
                    }

                    break;
                }
            }

            // Stamped whether or not anything changed: a fresh file already holds the new defaults,
            // and re-walking it every boot only risks undoing a later edit.
            stamp.Value = CurrentDevDefaultsVersion;

            try
            {
                config.Save();
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Could not save the dev-defaults reset: {e.Message}");
            }

            if (reset > 0)
            {
                Plugin.Log?.LogMessage(
                    $"{LogPrefix} Turned off {reset} dev/debug setting(s) that shipped enabled in " +
                    "earlier versions. Re-enable them in the config file if you were using them " +
                    "deliberately; they will not be reset again.");
            }

            return reset;
        }

        /// <summary>Carry the 1.0.8 presentation tuning into saved profiles once, preserving custom values.</summary>
        internal static int RetuneFlamethrowerDefaults(ConfigFile config)
        {
            if (config == null)
                return 0;
            int changed = 0;
            try
            {
                ConfigEntry<int> stamp = config.Bind("Advanced", "Flamethrower Presentation Version", 0,
                    "Internal revision for one-time flame presentation default updates.");
                if (stamp.Value >= 1)
                    return 0;

                foreach (KeyValuePair<ConfigDefinition, ConfigEntryBase> pair in config)
                {
                    if (pair.Key.Section != "Flamethrower Stream" || pair.Value.SettingType != typeof(float))
                        continue;
                    float value = (float)pair.Value.BoxedValue;
                    bool oldDefault = (pair.Key.Key == "Light Lumens" && value == 2400f) ||
                        (pair.Key.Key == "Release Seconds" && value == 0.6f);
                    if (oldDefault && !Equals(pair.Value.BoxedValue, pair.Value.DefaultValue))
                    {
                        pair.Value.BoxedValue = pair.Value.DefaultValue;
                        changed++;
                    }
                }
                stamp.Value = 1;
                config.Save();
                if (changed > 0)
                    Plugin.Log?.LogMessage($"{LogPrefix} Updated {changed} saved flame presentation default(s) for 1.0.8; custom values preserved.");
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Flame presentation migration failed: {exception.Message}");
            }
            return changed;
        }

        private static string Compose(string section, string key) => section + "::" + key;

        /// <summary>
        /// The BepInEx-written subset of TOML: <c>[Section]</c> headers, <c>Key = value</c> lines,
        /// <c>#</c> comments and blank lines. Returns an empty table for a missing or unreadable
        /// file, which is the normal first-run state.
        /// </summary>
        private static Dictionary<string, string> ReadCfg(string path)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(path))
                return values;

            try
            {
                if (!File.Exists(path))
                    return values;

                string section = string.Empty;
                foreach (string rawLine in File.ReadAllLines(path))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line[0] == '#')
                        continue;

                    if (line[0] == '[' && line[line.Length - 1] == ']')
                    {
                        section = line.Substring(1, line.Length - 2).Trim();
                        continue;
                    }

                    int split = line.IndexOf('=');
                    if (split <= 0)
                        continue;

                    string key = line.Substring(0, split).Trim();
                    string value = line.Substring(split + 1).Trim();
                    if (key.Length == 0)
                        continue;

                    values[Compose(section, key)] = value;
                }
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Could not read '{path}' for migration: {e.Message}");
            }

            return values;
        }
    }
}
