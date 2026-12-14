using System;
using System.Collections.Generic;
using System.Globalization;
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
    /// combined mod) — and write the found value into the bound entry; the caller saves. A section renamed
    /// in place (<see cref="RenamedSections"/>, #820) moves its values from this plugin's own file
    /// first, and the old section is then pruned, so the move happens once.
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
    ///
    /// <b>One-time default updates.</b> The Retune methods below change values in memory; once the
    /// player's file is saved, <see cref="SaveThenStamp"/> records that they ran in
    /// <see cref="State"/> (<c>BetterArmory.state.txt</c>, #820), not in the player's file, which
    /// holds settings only. When that file exists but cannot be read
    /// (<see cref="ArmoryConfigState.LoadFailed"/>) they do nothing that launch: without its stamps an
    /// update could run a second time.
    /// </summary>
    internal static class ArmoryConfigMigration
    {
        private const string LogPrefix = "[Y4NGZArmoryConfig]";

        /// <summary>The optional developer file beside the player's config file (#820).</summary>
        internal const string DevConfigFileName = "BetterArmory.dev.cfg";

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
                ("Ammo: Rifle Rounds", "Rounds Per Box", "Ammo", "Rounds Per Heavy Caliber Box"),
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
                ("Ammo: Rifle Rounds", "Interior Spawn Rarity", "Ammo", "Scrap Pool Rarity Heavy Caliber Rounds"),
                ("Ammo: Fuel", "Interior Spawn Rarity", "Ammo", "Scrap Pool Rarity Fuel Tank"),
                ("Ammo: Grenades", "Interior Spawn Rarity", "Ammo", "Scrap Pool Rarity Grenade"),
            };

        /// <summary>
        /// Whole sections renamed in place (#820): the section now follows the display name (the
        /// Flamethrower, renamed in #680; Rifle Rounds, renamed in #493). <see cref="Apply"/> moves
        /// every key of the old section in this plugin's own file across once, and
        /// <see cref="RetiredSections"/> then prunes the old section.
        /// </summary>
        internal static readonly (string NewSection, string OldSection)[] RenamedSections =
        {
            ("Weapon: Flamethrower", "Weapon: Flame Thrower"),
            ("Ammo: Rifle Rounds", "Ammo: Heavy Caliber Rounds"),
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
        /// The section here is a <b>prefix</b> match, because the per-weapon entries live under one
        /// generated section per weapon ("Weapon: Assault Rifle", "Weapon: Pistol", ...) and the whole
        /// point is to catch every one of them without listing weapons that may not be registered any
        /// more. A fixed section such as "Weapons" is still matched as a prefix; no other section
        /// starts with it, and it does not match the "Weapon: " sections. A key starting with
        /// <c>*</c> matches by suffix, so one row catches the visual triple of every weapon,
        /// including weapons that no longer exist.
        /// </summary>
        internal static readonly (string SectionPrefix, string Key)[] RetiredKeys =
        {
            // #286 split enemy damage (vanilla force, direct) from player damage (health), so the one
            // ambiguous pair became "Enemy Damage Near/Far" + "Player Damage Near/Far". See the note
            // in RenamedKeys for why no value is carried across.
            ("Weapon: ", "Damage Near"),
            ("Weapon: ", "Damage Far"),
            // #401 turned the flamethrower's tick pair into one rate, "Enemy Damage Per Second".
            // Retired, not renamed: every profile that ever launched has "1" and "1" written into
            // it, and carrying either across would keep the rejected ~2 per second alive.
            ("Weapon: ", "Enemy Damage Per Tick"),
            ("Weapon: ", "Damage Tick Interval Seconds"),
            // #786 removed the same-name item pass that renamed other mods' items; the setting has
            // nothing left to switch.
            ("Weapons", "Disable Conflicting Weapon Items"),

            // #820: settings Better Armory no longer reads. Each now uses the built-in value it had
            // at its default.
            ("Flamethrower Stream", "Attack Seconds"),
            ("Flamethrower Stream", "Release Seconds"),
            ("Flamethrower Stream", "Light Lumens"),
            ("Flamethrower Stream", "Flame Brightness"),
            ("Flamethrower Stream", "Light Enabled"),
            ("Scorch Marks", "Dwell Seconds"),
            ("Scorch Marks", "Minimum Spacing"),
            ("Scorch Marks", "Pool Size"),
            ("Scorch Marks", "Force Surface Decal Reception"),
            ("Ground Fire", "Dwell Seconds"),
            ("Ground Fire", "Patch Radius"),
            ("Ground Fire", "Burn Seconds"),
            ("Ground Fire", "Max Patches"),
            ("Weapons", "Muzzle Flash Scale"),
            ("Weapons", "Vanilla Muzzle Flare"),
            ("Weapons", "Vanilla Flare Scale"),
            ("Weapons", "Vanilla Flare Light"),
            ("Weapons", "Impact Burst Scale"),
            ("Weapons", "Bullet Hole Decal Scale"),
            ("Weapons", "Bullet Hole Decal Lifetime"),
            ("Weapons", "Bullet Hole Decal Fade Seconds"),
            ("Weapons", "Bullet Hole Decal Max Live"),
            ("Weapons", "Authored Audio Gain"),
            ("Weapons", "Third Person Rest Delay Seconds"),
            ("Weapons", "Impact Audio Enabled"),
            ("Weapons", "Impact Audio Volume"),
            ("Weapons", "Creature Blood Burst Scale"),
            ("Weapons", "Flesh Blood Tint"),
            ("Weapons", "Insect Blood Tint"),
            ("Weapon: ", "Recoil Multiplier"),
            ("Weapon: ", "Two Handed Animation"),
            ("Weapon: ", "Chainsaw Contact Kick"),
            ("Weapon: ", "Chainsaw Contact Shake"),
            ("Weapon: ", "Chainsaw Grind Volume"),
            ("Weapon: ", "Cone Reach Metres"),
            ("Weapon: ", "Cone Radius Metres"),
            ("Weapon: ", "Hit Audio Volume"),
            ("Weapon: ", "Reach Metres"),
            ("Weapon: ", "Sweep Radius Metres"),
            ("Weapon: ", "Spray Density"),
            ("Weapon: ", "Spray Follows Nozzle"),
            ("Weapon: ", "Rocket Speed"),
            ("Weapon: ", "Rocket Gravity"),
            ("Weapon: ", "Rocket Max Flight Time"),
            ("Weapon: ", "Rocket Visual Scale"),
            ("Weapon: ", "Explosion Effect Scale"),
            ("Weapon: ", "Explosion Sound Range"),
            // A netted creature is pinned in place, so the Net Gun has no creature slow to set.
            ("Weapon: Net Gun", "Enemy Slow Multiplier"),
            // No setting chooses what the grab key does on an ammo box.
            ("Ammo", "Pickup Mode"),
            // The throw is an InputUtils control with its own binding; a saved Grenade Key is not carried over.
            ("Keybinds", "Grenade Key"),

            // #820: developer settings moved to BetterArmory.dev.cfg (Plugin.DevConfig).
            ("Ammo", "Dev Spawn Key Enabled"),
            ("Weapons", "Dev Spawn Enabled"),
            ("Weapons", "Dev Auto Spawn"),
            ("Weapons", "Dev Spawn Key"),
            ("Weapons", "Dev Grant Shells When Empty"),
            ("Weapons", "Camera Residue Janitor"),
            ("Weapons", "Heavy Shotgun FP Animation"),
            ("Weapons", "FP Left Hand Gun Anchor"),
            ("Weapons", "FP Prop Pos Delta"),
            ("Weapons", "FP Prop Rot Delta"),
            ("Weapons", "FP Prop Scale Mult"),
            ("Weapons", "VFX Diagnostics"),
            ("Weapons", "Finger Curl Diagnostics"),
            ("Weapons", "Switch Debug Logging"),
            ("Weapons", "Native Suppress Vanilla Body Triggers"),
            ("Weapons", "Aim Probe Zero Spread"),
            ("Weapons", "Legacy Enemy Spherecast"),
            ("Weapons", "VFX Isolation Test Key"),
            ("Weapons", "* Visual Pos"),
            ("Weapons", "* Visual Rot"),
            ("Weapons", "* Visual Scale"),

            // Portal View Quality replaces the Portal Gun's view on/off, render interval and reduced
            // passes keys; the view targets follow the gameplay camera's pixel size.
            ("Weapon: Portal Gun", "Portal View Resolution"),
            ("Weapon: Portal Gun", "Portal View"),
            ("Weapon: Portal Gun", "Portal View Render Interval"),
            ("Weapon: Portal Gun", "Portal View Reduced Passes"),
        };

        /// <summary>
        /// Whole sections pruned from a config file, any key (#820), matched exactly: the
        /// one-time-update stamps (now in <see cref="State"/>; <c>[Advanced]</c> only once
        /// <see cref="CaptureSources"/> has carried every stamp across), two sections whose every key
        /// was removed or moved to <c>BetterArmory.dev.cfg</c>, and the old names in
        /// <see cref="RenamedSections"/>, whose values <see cref="Apply"/> has already moved.
        /// </summary>
        internal static readonly string[] RetiredSections =
        {
            "Advanced",
            "Flamethrower Stream",
            "Weapon Debug",
            "Weapon: Flame Thrower",
            "Ammo: Heavy Caliber Rounds",
        };

        internal const string RocketAmmoStampKey = "Rocket Ammo Defaults Version";
        internal const string RevolverMagazineStampKey = "Revolver Magazine Defaults Version";
        internal const string FireAxeCadenceStampKey = "Fire Axe Cadence Defaults Version";
        internal const string ChainsawCutIntervalStampKey = "Chainsaw Cut Interval Defaults Version";
        internal const string WeaponPriceStampKey = "Weapon Price Defaults Version";
        internal const string ReserveCapStampKey = "Reserve Cap Defaults Version";
        internal const string FlamethrowerDpsStampKey = "Flamethrower DPS Defaults Version";

        /// <summary>The stamps of the one-time default updates still in use. Up to 1.1.1 the first four
        /// sat in the player's file as <c>[Advanced] &lt;key&gt;</c>; <see cref="CaptureSources"/> carries
        /// a stamp found there into <see cref="State"/> once, so an update that already ran never runs
        /// again. The weapon price, reserve cap and flamethrower DPS stamps only ever live in <see cref="State"/>.</summary>
        internal static readonly string[] StampKeys =
        {
            RocketAmmoStampKey,
            RevolverMagazineStampKey,
            FireAxeCadenceStampKey,
            ChainsawCutIntervalStampKey,
            WeaponPriceStampKey,
            ReserveCapStampKey,
            FlamethrowerDpsStampKey,
        };

        /// <summary>The four updates a config file written by 1.1.2 or later has already been
        /// through (<see cref="SeedStampsFor112Files"/>). Fixed on purpose: an update added later
        /// must still run once on such a file, so it never joins this list.</summary>
        private static readonly string[] StampKeysOf112 =
        {
            RocketAmmoStampKey,
            RevolverMagazineStampKey,
            FireAxeCadenceStampKey,
            ChainsawCutIntervalStampKey,
        };

        private const string LegacyStampSection = "Advanced";

        /// <summary>Raw contents of this plugin's config file as it was BEFORE any bind ran, or an
        /// empty table when the file does not exist yet. Captured at the top of Awake.</summary>
        private static Dictionary<string, string> _ownFileBeforeBind;

        private static Dictionary<string, string> _upgradesFile;

        /// <summary>True once <see cref="CarryLegacyStamps"/> has every stamp of the old
        /// <c>[Advanced]</c> section safely in <see cref="State"/>. Until then the prune keeps
        /// <c>[Advanced]</c>, so a later launch can still carry it. Reset by each
        /// <see cref="CaptureSources"/>.</summary>
        private static bool _legacyStampsCarried;

        /// <summary>The one-time-update bookkeeping beside the player's config file, loaded by
        /// <see cref="CaptureSources"/>. Null before it runs.</summary>
        internal static ArmoryConfigState State { get; private set; }

        /// <summary>
        /// Snapshot both source files and load <see cref="State"/>, carrying or seeding the update
        /// stamps. MUST be called before the first <c>Config.Bind</c>: a bound entry holds a default
        /// for every key the file lacked, after which "the file already defines this key" can no
        /// longer distinguish a user's value from a default that was just created.
        /// </summary>
        internal static void CaptureSources(string ownConfigPath)
        {
            _ownFileBeforeBind = ReadCfg(ownConfigPath);

            string statePath = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(ownConfigPath))
                {
                    statePath = Path.Combine(
                        Path.GetDirectoryName(ownConfigPath) ?? string.Empty, ArmoryConfigState.FileName);
                }
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Could not resolve the {ArmoryConfigState.FileName} path: {e.Message}");
            }

            _legacyStampsCarried = false;
            State = ArmoryConfigState.Load(statePath);
            if (!State.LoadFailed)
            {
                _legacyStampsCarried = CarryLegacyStamps();
                SeedStampsFor112Files();
            }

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

        /// <summary>Every <see cref="StampKeys"/> stamp the state lacks but the pre-bind file holds
        /// as <c>[Advanced] &lt;key&gt;</c> with an integer value goes into <see cref="State"/>, in one
        /// write. Returns whether every such stamp is now in the state; only then may the prune drop
        /// <c>[Advanced]</c> (<see cref="RetiredSections"/>).</summary>
        private static bool CarryLegacyStamps()
        {
            var carry = new List<KeyValuePair<string, int>>();
            foreach (string key in StampKeys)
            {
                if (_ownFileBeforeBind.TryGetValue(Compose(LegacyStampSection, key), out string raw)
                    && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int stamp)
                    && !State.TryGet(key, out _))
                {
                    carry.Add(new KeyValuePair<string, int>(key, stamp));
                }
            }

            if (carry.Count == 0 || State.SetAll(carry))
                return true;

            Plugin.Log?.LogWarning(
                $"{LogPrefix} Could not write the one-time update records to {ArmoryConfigState.FileName}; " +
                "[Advanced] stays in the config file so a later launch can carry them.");
            return false;
        }

        /// <summary>
        /// A config file with a key in a renamed section (<see cref="RenamedSections"/>, written only
        /// by 1.1.2 or later) and no <c>[Advanced]</c> stamp has been through the four updates of
        /// <see cref="StampKeysOf112"/>, whatever its state file says: the state file may be missing,
        /// empty or cut. Records the ones the state lacks, in one write, so no update runs again on a
        /// value the player chose. A file from before the stamps has no renamed section and is left to
        /// the updates.
        /// </summary>
        private static void SeedStampsFor112Files()
        {
            foreach (string key in StampKeys)
            {
                if (_ownFileBeforeBind.ContainsKey(Compose(LegacyStampSection, key)))
                    return;
            }

            bool writtenBy112 = false;
            foreach (string composed in _ownFileBeforeBind.Keys)
            {
                foreach (var rename in RenamedSections)
                    writtenBy112 |= composed.StartsWith(rename.NewSection + "::", StringComparison.OrdinalIgnoreCase);
            }

            if (!writtenBy112)
                return;

            var seed = new List<KeyValuePair<string, int>>();
            foreach (string key in StampKeysOf112)
            {
                if (!State.TryGet(key, out _))
                    seed.Add(new KeyValuePair<string, int>(key, 1));
            }

            if (seed.Count == 0)
                return;

            if (State.SetAll(seed))
            {
                Plugin.Log?.LogDebug(
                    $"{LogPrefix} Recorded {seed.Count} one-time update(s) as done in {ArmoryConfigState.FileName}: " +
                    "the config file was written by Better Armory 1.1.2 or later.");
            }
            else
            {
                Plugin.Log?.LogWarning(
                    $"{LogPrefix} Could not write the one-time update records to {ArmoryConfigState.FileName}; " +
                    "they hold for this launch only.");
            }
        }

        /// <summary>
        /// Fill every bound entry the current file does not define: from its old section when the
        /// section was renamed in place (<see cref="RenamedSections"/>), otherwise from its legacy
        /// spelling. Returns the number of values carried over. Never saves: the caller writes the
        /// file once (<c>Plugin.BindConfig</c>).
        /// </summary>
        internal static int Apply(ConfigFile config)
        {
            if (config == null || _ownFileBeforeBind == null)
                return 0;

            var renames = new Dictionary<string, (string OldSection, string OldKey)>(StringComparer.OrdinalIgnoreCase);
            foreach (var rename in RenamedKeys)
                renames[Compose(rename.NewSection, rename.NewKey)] = (rename.OldSection, rename.OldKey);

            var renamedSections = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rename in RenamedSections)
                renamedSections[rename.NewSection] = rename.OldSection;

            int migrated = 0;
            int moved = 0;
            bool autoSave = config.SaveOnConfigSet;
            try
            {
                // No write here, not even one per carried value: the caller saves.
                config.SaveOnConfigSet = false;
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

                    renamedSections.TryGetValue(definition.Section, out string oldSection);

                    // A section renamed in place (#820): this plugin's own value under the old
                    // section name is the setting, so it wins and no legacy file is consulted.
                    if (oldSection != null
                        && _ownFileBeforeBind.TryGetValue(Compose(oldSection, definition.Key), out string ownRaw))
                    {
                        if (TrySet(entry, definition, oldSection, definition.Key, ownRaw, moved: true))
                            moved++;
                        continue;
                    }

                    if (!renames.TryGetValue(composed, out var legacy))
                        legacy = (oldSection ?? definition.Section, definition.Key);

                    string legacyComposed = Compose(legacy.OldSection, legacy.OldKey);
                    if (!_ownFileBeforeBind.TryGetValue(legacyComposed, out string raw)
                        && !(_upgradesFile != null && _upgradesFile.TryGetValue(legacyComposed, out raw)))
                    {
                        continue;
                    }

                    if (TrySet(entry, definition, legacy.OldSection, legacy.OldKey, raw, moved: false))
                        migrated++;
                }
            }
            finally
            {
                config.SaveOnConfigSet = autoSave;
            }

            if (moved > 0)
            {
                Plugin.Log?.LogMessage(
                    $"{LogPrefix} Moved {moved} setting(s) into their renamed sections " +
                    "([Weapon: Flamethrower], [Ammo: Rifle Rounds]).");
            }

            if (migrated > 0)
            {
                Plugin.Log?.LogMessage(
                    $"{LogPrefix} Carried over {migrated} setting(s) from the pre-split config. " +
                    "Nothing was removed from com.y4ngz.upgrades.cfg.");
            }

            return migrated + moved;
        }

        /// <summary>Writes one found value into <paramref name="entry"/>. An empty value is nothing
        /// to carry; a value that does not convert leaves the default standing.</summary>
        private static bool TrySet(
            ConfigEntryBase entry, ConfigDefinition definition, string fromSection, string fromKey, string raw, bool moved)
        {
            if (string.IsNullOrEmpty(raw))
                return false;

            try
            {
                entry.BoxedValue = TomlTypeConverter.ConvertToValue(raw, entry.SettingType);
                string line =
                    $"{LogPrefix} {(moved ? "Moved" : "Migrated")} [{fromSection}] {fromKey} = {raw} " +
                    $"-> [{definition.Section}] {definition.Key}.";
                if (moved)
                    Plugin.Log?.LogDebug(line);
                else
                    Plugin.Log?.LogInfo(line);
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning(
                    $"{LogPrefix} Could not migrate [{fromSection}] {fromKey} " +
                    $"(value '{raw}') into [{definition.Section}] {definition.Key}; the default " +
                    $"stands: {e.Message}");
                return false;
            }
        }

        /// <summary>
        /// Drop every retired line (<see cref="RetiredKeys"/>, <see cref="RetiredSections"/>) from
        /// <paramref name="config"/>'s table of unbound lines. Returns how many were removed; the
        /// caller saves when that is above 0. Call AFTER <see cref="Apply"/>, so a retired key is never
        /// read and then deleted in the same pass, and after every bind into <paramref name="config"/>,
        /// so nothing still to be bound is pruned. Logs one line per file that lost a setting, counting
        /// the removed settings and the developer ones (bound in <paramref name="developerConfig"/>);
        /// an old-section line whose value now sits in its renamed section is not counted. A later
        /// launch finds nothing left.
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
        /// <b>What this must not do.</b> Same rule as the rest of this file — it never touches
        /// <c>com.y4ngz.upgrades.cfg</c>, and it removes only retired orphans, never a bound key and
        /// never anything merely unrecognised. An unrecognised orphan is usually a setting from a
        /// feature that is currently switched off.
        /// </summary>
        internal static int PruneRetiredKeys(ConfigFile config, ConfigFile developerConfig)
        {
            if (config == null)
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
                    if (definition != null && IsRetired(definition.Section, definition.Key))
                        doomed.Add(definition);
                }

                if (doomed.Count == 0)
                    return 0;

                string fileName = Path.GetFileName(config.ConfigFilePath);
                int removed = 0;
                int developer = 0;
                foreach (ConfigDefinition definition in doomed)
                {
                    orphans.Remove(definition);
                    string reason;
                    if (IsMovedToRenamedSection(config, definition))
                    {
                        reason = "its value is in the renamed section";
                    }
                    else if (developerConfig != null && developerConfig.ContainsKey(definition))
                    {
                        developer++;
                        reason = "it is read only from " + DevConfigFileName;
                    }
                    else
                    {
                        removed++;
                        reason = "it no longer does anything";
                    }

                    Plugin.Log?.LogDebug(
                        $"{LogPrefix} Removed [{definition.Section}] {definition.Key} from {fileName}; {reason}.");
                }

                if (removed + developer > 0)
                {
                    string removedClause = $"{removed} that Better Armory no longer reads (built-in values apply)";
                    string developerClause = $"{developer} developer settings, which are read only from {DevConfigFileName}";
                    string detail = removed > 0 && developer > 0 ? removedClause + " and " + developerClause
                        : removed > 0 ? removedClause
                        : developerClause;
                    Plugin.Log?.LogMessage($"{LogPrefix} Removed {removed + developer} settings from {fileName}: {detail}.");
                }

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

        /// <summary>Whether <paramref name="definition"/> sits in the old name of a renamed section
        /// (<see cref="RenamedSections"/>) and <paramref name="config"/> binds the same key in the new
        /// one, so the setting lives on there.</summary>
        private static bool IsMovedToRenamedSection(ConfigFile config, ConfigDefinition definition)
        {
            foreach (var rename in RenamedSections)
            {
                if (string.Equals(definition.Section, rename.OldSection, StringComparison.Ordinal)
                    && config.ContainsKey(new ConfigDefinition(rename.NewSection, definition.Key)))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Whether <paramref name="config"/> binds a key its file did not hold before the
        /// binds (<see cref="CaptureSources"/>): a new setting, or a file that did not exist yet. True
        /// when no snapshot was taken.</summary>
        internal static bool BindsKeysNotInFile(ConfigFile config)
        {
            if (config == null)
                return false;
            if (_ownFileBeforeBind == null)
                return true;

            foreach (ConfigDefinition definition in config.Keys)
            {
                if (!_ownFileBeforeBind.ContainsKey(Compose(definition.Section, definition.Key)))
                    return true;
            }

            return false;
        }

        /// <summary>Writes <paramref name="config"/>'s file and returns whether it did. A failure is
        /// logged; the file keeps its old lines until a later save.</summary>
        internal static bool TrySave(ConfigFile config)
        {
            if (config == null)
                return false;

            try
            {
                config.Save();
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning(
                    $"{LogPrefix} Could not save {Path.GetFileName(config.ConfigFilePath)}: {e.Message}");
                return false;
            }
        }

        /// <summary>Whether [<paramref name="section"/>] <paramref name="key"/> is retired: its
        /// section is in <see cref="RetiredSections"/> (<c>[Advanced]</c> only after a complete
        /// stamp carry-over), or a <see cref="RetiredKeys"/> row matches it (section prefix; key
        /// exact, or by suffix when the row's key starts with <c>*</c>).</summary>
        internal static bool IsRetired(string section, string key)
        {
            if (section == null || key == null)
                return false;

            foreach (string retired in RetiredSections)
            {
                if (string.Equals(section, retired, StringComparison.Ordinal)
                    && (_legacyStampsCarried || !string.Equals(retired, LegacyStampSection, StringComparison.Ordinal)))
                {
                    return true;
                }
            }

            foreach (var retired in RetiredKeys)
            {
                if (!section.StartsWith(retired.SectionPrefix, StringComparison.Ordinal))
                    continue;

                bool matches = retired.Key.Length > 0 && retired.Key[0] == '*'
                    ? key.EndsWith(retired.Key.Substring(1), StringComparison.Ordinal)
                    : string.Equals(key, retired.Key, StringComparison.Ordinal);
                if (matches)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// The six one-time default updates (#820), in memory only: each moves a saved old default
        /// to its bound default and adds its stamp to <paramref name="dueStamps"/> once its entries are
        /// bound and it has not run before. Nothing is saved or recorded here; the caller runs them with
        /// autosave off, then <see cref="SaveThenStamp"/>. Returns how many values changed.
        /// </summary>
        internal static int RetuneDefaults(ConfigFile config, ArmoryConfigState state, ICollection<string> dueStamps) =>
            RetuneRocketAmmoDefaults(config, state, dueStamps)
            + RetuneRevolverMagazineDefault(config, state, dueStamps)
            + RetuneFireAxeCadenceDefault(config, state, dueStamps)
            + RetuneChainsawCutIntervalDefault(config, state, dueStamps)
            + RetuneWeaponPriceDefaults(config, state, dueStamps)
            + RetuneReserveCapDefaults(config, state, dueStamps)
            + RetuneFlamethrowerDpsDefault(config, state, dueStamps);

        /// <summary>
        /// The end of the config load (#820): one save of <paramref name="config"/>'s file when
        /// <paramref name="changed"/> or a bound key is new to the file
        /// (<see cref="BindsKeysNotInFile"/>), then every stamp in <paramref name="dueStamps"/> in one
        /// write of <paramref name="state"/>. A save that fails records no stamp, so the updates run
        /// again next launch on values that never reached the disk. A crash after the save is safe
        /// too: the next launch seeds the stamps (<see cref="SeedStampsFor112Files"/>) or reruns an
        /// update that finds nothing left at the old default.
        /// </summary>
        internal static void SaveThenStamp(ConfigFile config, ArmoryConfigState state, bool changed, ICollection<string> dueStamps)
        {
            if ((changed || BindsKeysNotInFile(config)) && !TrySave(config))
            {
                if (dueStamps != null && dueStamps.Count > 0)
                {
                    Plugin.Log?.LogWarning(
                        $"{LogPrefix} The one-time setting updates are not recorded, so they run again on the next launch.");
                }

                return;
            }

            if (state == null || dueStamps == null || dueStamps.Count == 0)
                return;

            var stamps = new List<KeyValuePair<string, int>>(dueStamps.Count);
            foreach (string key in dueStamps)
                stamps.Add(new KeyValuePair<string, int>(key, 1));
            if (!state.SetAll(stamps))
            {
                Plugin.Log?.LogWarning(
                    $"{LogPrefix} Could not write the one-time update records to {ArmoryConfigState.FileName}; " +
                    "those updates may run again on a later launch, and find nothing left to change.");
            }
        }

        private const string RocketAmmoSection = "Ammo: Rockets";
        private const int OldRocketRoundsPerBox = 2;
        private const int OldRocketShopPrice = 80;

        /// <summary>
        /// The Rocket pickup (#531) went from two rockets at 80 credits to one at 40. A default only
        /// reaches a fresh file, so a profile that launched the earlier build still holds 2 and 80;
        /// move that pair to the bound defaults once. The two numbers are one trade (credits per
        /// rocket), so a customised value in either leaves BOTH alone. In memory only
        /// (<see cref="RetuneDefaults"/>); returns how many values changed.
        ///
        /// Needs the <c>[Ammo: Rockets]</c> entries bound, which <c>ArmoryContentConfig.Bind</c> does
        /// earlier in <c>BindConfig</c> for every catalog family. Should they ever be missing, no stamp
        /// is due, so the first launch that does bind them still runs this.
        /// </summary>
        internal static int RetuneRocketAmmoDefaults(ConfigFile config, ArmoryConfigState state, ICollection<string> dueStamps)
        {
            if (config == null || state == null || state.LoadFailed || dueStamps == null)
                return 0;
            int changed = 0;
            try
            {
                ConfigEntryBase rounds = null;
                ConfigEntryBase price = null;
                foreach (KeyValuePair<ConfigDefinition, ConfigEntryBase> pair in config)
                {
                    if (pair.Key.Section != RocketAmmoSection || pair.Value.SettingType != typeof(int))
                        continue;
                    if (pair.Key.Key == "Rounds Per Box")
                        rounds = pair.Value;
                    else if (pair.Key.Key == "Shop Price")
                        price = pair.Value;
                }
                if (rounds == null || price == null || state.Get(RocketAmmoStampKey) >= 1)
                    return 0;

                if (Equals(rounds.BoxedValue, OldRocketRoundsPerBox) && Equals(price.BoxedValue, OldRocketShopPrice))
                {
                    if (!Equals(rounds.BoxedValue, rounds.DefaultValue))
                    {
                        rounds.BoxedValue = rounds.DefaultValue;
                        changed++;
                    }
                    if (!Equals(price.BoxedValue, price.DefaultValue))
                    {
                        price.BoxedValue = price.DefaultValue;
                        changed++;
                    }
                }
                dueStamps.Add(RocketAmmoStampKey);
                if (changed > 0)
                    Plugin.Log?.LogMessage(
                        $"{LogPrefix} Updated [{RocketAmmoSection}] from {OldRocketRoundsPerBox} rockets at " +
                        $"{OldRocketShopPrice} credits to {rounds.BoxedValue} at {price.BoxedValue} (#531); custom values preserved.");
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Rocket ammo default migration failed: {exception.Message}");
            }
            return changed;
        }

        private const string RevolverSection = "Weapon: Revolver";
        private const int OldRevolverMagazineSize = 5;

        /// <summary>
        /// The Revolver holds six rounds (#660), matching the six rounds its reload take always
        /// seated. A saved profile still holds the earlier five-round default; move that value to
        /// the bound default once, preserving custom values. In memory only
        /// (<see cref="RetuneDefaults"/>); returns how many values changed.
        ///
        /// Needs the <c>[Weapon: Revolver]</c> entry bound, which <c>ArmoryContentConfig.Bind</c> does
        /// earlier in <c>BindConfig</c>. If it is missing, no stamp is due, so the first launch that
        /// does bind it still runs this.
        /// </summary>
        internal static int RetuneRevolverMagazineDefault(ConfigFile config, ArmoryConfigState state, ICollection<string> dueStamps)
        {
            if (config == null || state == null || state.LoadFailed || dueStamps == null)
                return 0;
            int changed = 0;
            try
            {
                ConfigEntryBase magazine = null;
                foreach (KeyValuePair<ConfigDefinition, ConfigEntryBase> pair in config)
                {
                    if (pair.Key.Section != RevolverSection || pair.Value.SettingType != typeof(int))
                        continue;
                    if (pair.Key.Key == "Magazine Size")
                        magazine = pair.Value;
                }
                if (magazine == null || state.Get(RevolverMagazineStampKey) >= 1)
                    return 0;

                if (Equals(magazine.BoxedValue, OldRevolverMagazineSize) && !Equals(magazine.DefaultValue, OldRevolverMagazineSize))
                {
                    magazine.BoxedValue = magazine.DefaultValue;
                    changed++;
                }
                dueStamps.Add(RevolverMagazineStampKey);
                if (changed > 0)
                    Plugin.Log?.LogMessage(
                        $"{LogPrefix} Updated [{RevolverSection}] Magazine Size from {OldRevolverMagazineSize} " +
                        $"to {magazine.BoxedValue} (#660); custom values preserved.");
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Revolver magazine default migration failed: {exception.Message}");
            }
            return changed;
        }

        private static readonly (string Section, int OldValue)[] OldWeaponShopPrices =
        {
            ("Weapon: Pistol", 95),
            ("Weapon: Chainsaw", 400),
            ("Weapon: Heavy Shotgun", 110),
            ("Weapon: Assault Rifle", 140),
            ("Weapon: Crowbar", 60),
        };

        private static readonly (string Section, int OldValue)[] UncappedReserveFamilies =
        {
            ("Ammo: Shotgun Shells", 0),
            ("Ammo: Small Caliber Rounds", 0),
            ("Ammo: Rifle Rounds", 0),
            ("Ammo: Fuel", 0),
        };

        /// <summary>
        /// The Pistol, Chainsaw, Heavy Shotgun, Assault Rifle and Crowbar have new shop prices. A saved
        /// profile still holds the earlier default in <c>Shop Price</c>; move each such value to the
        /// bound default once and keep every other value. <c>Scrap Value</c> is never touched. In memory
        /// only (<see cref="RetuneDefaults"/>); returns how many values changed. Needs every weapon's
        /// entry bound, else no stamp is due and a later launch that binds them still runs this.
        /// </summary>
        internal static int RetuneWeaponPriceDefaults(ConfigFile config, ArmoryConfigState state, ICollection<string> dueStamps) =>
            RetuneIntDefaults(config, state, dueStamps, WeaponPriceStampKey, "Shop Price", OldWeaponShopPrices);

        /// <summary>
        /// The shotgun-shell, small-caliber, rifle-round and fuel families have a default reserve cap.
        /// A saved profile still holds the earlier 0 (unlimited) in <c>Max Reserve Per Player</c>;
        /// move each such value to the bound default once and keep every other value. Grenades, Rockets
        /// and Molotovs are never touched. In memory only (<see cref="RetuneDefaults"/>); returns how
        /// many values changed. Needs every family's entry bound, else no stamp is due and a later
        /// launch that binds them still runs this.
        /// </summary>
        internal static int RetuneReserveCapDefaults(ConfigFile config, ArmoryConfigState state, ICollection<string> dueStamps) =>
            RetuneIntDefaults(config, state, dueStamps, ReserveCapStampKey, "Max Reserve Per Player", UncappedReserveFamilies);

        /// <summary>
        /// Moves each <paramref name="key"/> int entry that holds its section's old default to its
        /// bound default, once per <paramref name="stampKey"/>. One log line when any value moved;
        /// every other value is kept.
        /// </summary>
        private static int RetuneIntDefaults(ConfigFile config, ArmoryConfigState state, ICollection<string> dueStamps,
            string stampKey, string key, (string Section, int OldValue)[] olds)
        {
            if (config == null || state == null || state.LoadFailed || dueStamps == null)
                return 0;
            int changed = 0;
            try
            {
                var entries = new ConfigEntryBase[olds.Length];
                foreach (KeyValuePair<ConfigDefinition, ConfigEntryBase> pair in config)
                {
                    if (pair.Key.Key != key || pair.Value.SettingType != typeof(int))
                        continue;
                    for (int i = 0; i < olds.Length; i++)
                    {
                        if (pair.Key.Section == olds[i].Section)
                            entries[i] = pair.Value;
                    }
                }
                if (Array.IndexOf(entries, null) >= 0 || state.Get(stampKey) >= 1)
                    return 0;

                var moved = new List<string>();
                for (int i = 0; i < olds.Length; i++)
                {
                    ConfigEntryBase entry = entries[i];
                    if (!Equals(entry.BoxedValue, olds[i].OldValue) || Equals(entry.DefaultValue, olds[i].OldValue))
                        continue;
                    entry.BoxedValue = entry.DefaultValue;
                    moved.Add($"[{olds[i].Section}] from {olds[i].OldValue} to {entry.BoxedValue}");
                    changed++;
                }
                dueStamps.Add(stampKey);
                if (changed > 0)
                    Plugin.Log?.LogMessage(
                        $"{LogPrefix} Updated {key}: {string.Join("; ", moved)}; custom values preserved.");
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} {key} default migration failed: {exception.Message}");
            }
            return changed;
        }

        private const string ChainsawSection = "Weapon: Chainsaw";

        private const string FireAxeSection = "Weapon: Fire Axe";
        private const float OldFireAxeCadenceSeconds = 1.1f;
        private const float FireAxeCadenceRetuneTolerance = 0.0001f;

        /// <summary>
        /// The fire axe swings every 1.05 s (#675 W6-A, doc 21 Timing), down from 1.1. A saved profile
        /// still holds the old 1.1 default; move it (within 0.0001) to the bound default once and keep
        /// every other value. In memory only (<see cref="RetuneDefaults"/>); returns how many values
        /// changed. A missing bound entry makes no stamp due, so a later launch that binds it can still
        /// migrate.
        /// </summary>
        internal static int RetuneFireAxeCadenceDefault(ConfigFile config, ArmoryConfigState state, ICollection<string> dueStamps)
        {
            if (config == null || state == null || state.LoadFailed || dueStamps == null)
                return 0;
            int changed = 0;
            try
            {
                ConfigEntryBase cadence = null;
                foreach (KeyValuePair<ConfigDefinition, ConfigEntryBase> pair in config)
                {
                    if (pair.Key.Section == FireAxeSection && pair.Key.Key == "Swing Cadence Seconds"
                        && pair.Value.SettingType == typeof(float))
                    {
                        cadence = pair.Value;
                        break;
                    }
                }
                if (cadence == null || state.Get(FireAxeCadenceStampKey) >= 1)
                    return 0;

                float previous = (float)cadence.BoxedValue;
                if (Math.Abs(previous - OldFireAxeCadenceSeconds) <= FireAxeCadenceRetuneTolerance
                    && !Equals(cadence.BoxedValue, cadence.DefaultValue))
                {
                    cadence.BoxedValue = cadence.DefaultValue;
                    changed++;
                }
                dueStamps.Add(FireAxeCadenceStampKey);
                if (changed > 0)
                    Plugin.Log?.LogMessage(FormattableString.Invariant(
                        $"{LogPrefix} Updated [{FireAxeSection}] Swing Cadence Seconds from {previous} to {cadence.BoxedValue} (#675); custom values preserved."));
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Fire axe cadence default migration failed: {exception.Message}");
            }
            return changed;
        }

        private const float OldChainsawCutIntervalSeconds = 0.25f;
        private const float ChainsawCutIntervalRetuneTolerance = 0.0001f;

        /// <summary>
        /// The chainsaw cuts every 0.75 s (#675 D3), up from 0.25. Move a saved old default
        /// (within 0.0001) to the bound default once and keep every other value. In memory only
        /// (<see cref="RetuneDefaults"/>); returns how many values changed. A missing bound entry
        /// makes no stamp due, so a later launch that binds it can still migrate.
        /// </summary>
        internal static int RetuneChainsawCutIntervalDefault(ConfigFile config, ArmoryConfigState state, ICollection<string> dueStamps)
        {
            if (config == null || state == null || state.LoadFailed || dueStamps == null)
                return 0;
            int changed = 0;
            try
            {
                ConfigEntryBase interval = null;
                foreach (KeyValuePair<ConfigDefinition, ConfigEntryBase> pair in config)
                {
                    if (pair.Key.Section == ChainsawSection && pair.Key.Key == "Cut Interval Seconds"
                        && pair.Value.SettingType == typeof(float))
                    {
                        interval = pair.Value;
                        break;
                    }
                }
                if (interval == null || state.Get(ChainsawCutIntervalStampKey) >= 1)
                    return 0;

                float previous = (float)interval.BoxedValue;
                if (Math.Abs(previous - OldChainsawCutIntervalSeconds) <= ChainsawCutIntervalRetuneTolerance
                    && !Equals(interval.BoxedValue, interval.DefaultValue))
                {
                    interval.BoxedValue = interval.DefaultValue;
                    changed++;
                }
                dueStamps.Add(ChainsawCutIntervalStampKey);
                if (changed > 0)
                    Plugin.Log?.LogMessage(FormattableString.Invariant(
                        $"{LogPrefix} Updated [{ChainsawSection}] Cut Interval Seconds from {previous} to {interval.BoxedValue} (#675); custom values preserved."));
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Chainsaw cut interval default migration failed: {exception.Message}");
            }
            return changed;
        }

        private const string FlamethrowerSection = "Weapon: Flamethrower";
        private const float OldFlamethrowerDps = 0.5f;
        private const float FlamethrowerDpsRetuneTolerance = 0.0001f;

        /// <summary>
        /// The Flamethrower direct DPS moved from 0.5 to 1.0 (paired with the burn for about 1.7 HP/s
        /// sustained). Move a saved untouched 0.5 default (within 0.0001) to the bound
        /// default once and keep every other value.
        /// </summary>
        internal static int RetuneFlamethrowerDpsDefault(ConfigFile config, ArmoryConfigState state, ICollection<string> dueStamps)
        {
            if (config == null || state == null || state.LoadFailed || dueStamps == null)
                return 0;
            int changed = 0;
            try
            {
                ConfigEntryBase dps = null;
                foreach (KeyValuePair<ConfigDefinition, ConfigEntryBase> pair in config)
                {
                    if (pair.Key.Section == FlamethrowerSection && pair.Key.Key == "Enemy Damage Per Second"
                        && pair.Value.SettingType == typeof(float))
                    {
                        dps = pair.Value;
                        break;
                    }
                }
                if (dps == null || state.Get(FlamethrowerDpsStampKey) >= 1)
                    return 0;

                float previous = (float)dps.BoxedValue;
                if (Math.Abs(previous - OldFlamethrowerDps) <= FlamethrowerDpsRetuneTolerance
                    && !Equals(dps.BoxedValue, dps.DefaultValue))
                {
                    dps.BoxedValue = dps.DefaultValue;
                    changed++;
                }
                dueStamps.Add(FlamethrowerDpsStampKey);
                if (changed > 0)
                    Plugin.Log?.LogMessage(FormattableString.Invariant(
                        $"{LogPrefix} Updated [{FlamethrowerSection}] Enemy Damage Per Second from {previous} to {dps.BoxedValue}; custom values preserved."));
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Flamethrower DPS default migration failed: {exception.Message}");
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
