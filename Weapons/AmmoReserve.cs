using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Serializable per-ammo-type reserve counts (JsonUtility-friendly — fixed fields, no dictionary).</summary>
    [Serializable]
    internal class AmmoReserveData
    {
        public int shotgunShells;

        /// <summary>
        /// RETIRED as a family by #148 (2026-08-04) — the revolver moved to
        /// <see cref="WeaponAmmoType.SmallCaliberRounds"/>. The FIELD survives the family because
        /// it is the only way to read a balance out of a save written before the consolidation:
        /// <see cref="AmmoReserve.MigrateRetiredFamilies"/> folds it into
        /// <see cref="smallCaliberRounds"/> once, then zeroes it. Deleting this field would not
        /// fail a parse — JsonUtility ignores unknown JSON keys — it would silently eat the
        /// player's rounds, which is the one outcome the migration exists to prevent.
        /// </summary>
        public int pistolRounds;

        /// <summary>
        /// RETIRED with the crossbow by #150 (2026-08-04). Same read-for-migration role as
        /// <see cref="pistolRounds"/>, but the balance is DROPPED rather than folded: Lawson's
        /// ruling, and nothing left in the game fires a bolt. The migration logs the drop rather
        /// than performing it silently.
        /// </summary>
        public int bolts;

        public int fuel;
        public int grenades;

        /// <summary>
        /// Whether this save has already received its configured starting reserve (#269). Added
        /// 2026-08-21; a save written before this field existed deserializes it as false, which is
        /// the correct "not yet granted" answer for an existing save that never had a starting
        /// reserve to receive. Follows the same fixed-field rule as every other member here — the
        /// name is the JSON key and is never renamed, only retired in place.
        /// </summary>
        public bool grantedStartingReserve;

        /// <summary>Added 2026-07-27 with the M1911. A save written before this field existed
        /// deserializes it as 0, which is the correct empty-reserve value — JsonUtility leaves
        /// fields absent from the JSON at their default rather than failing the parse.
        /// Orphaned by the M1911's 2026-07-29 scrap, adopted by the X18 on 2026-08-01, and made
        /// the revolver's family too by #148 — it now absorbs the retired <see cref="pistolRounds"/>.</summary>
        public int smallCaliberRounds;

        /// <summary>Added 2026-07-29 with the MX16A4, then renamed from "Heavy Rounds" to
        /// "Heavy Caliber Rounds" on 2026-07-30. The serialized field deliberately retains its
        /// original JSON key so existing player reserve balances survive the display/type rename.
        /// Pre-existing saves without the field still deserialize it as 0 = empty reserve.</summary>
        public int heavyRounds;

        /// <summary>Added with the RPG-7 (#531). A save written before this field existed
        /// deserializes it as 0, the correct empty reserve, by the same JsonUtility rule as
        /// <see cref="smallCaliberRounds"/>. The name is the JSON key and is never renamed.</summary>
        public int rockets;

        /// <summary>The active throwable (#543), as <see cref="ThrowableSelectorModel.Encode"/>
        /// writes it. A save written before this field existed deserializes it as 0 = Grenade, by
        /// the same JsonUtility rule as <see cref="smallCaliberRounds"/>. Persisted with the
        /// reserve, so death, round reset and disconnect keep it. The name is the JSON key and is
        /// never renamed.</summary>
        public int activeThrowable;

        /// <summary>Added with the molotov (#543). A save written before this field existed
        /// deserializes it as 0, the correct empty reserve, by the same JsonUtility rule as
        /// <see cref="smallCaliberRounds"/>. The name is the JSON key and is never renamed.</summary>
        public int molotovs;

        /// <summary>Road Flare throwable reserve.</summary>
        public int flares;

        /// <summary>Cryo Grenade throwable reserve.</summary>
        public int cryoGrenades;

        /// <summary>40mm Grenade Rounds reserve for the MGL-6 Grenade Launcher.</summary>
        public int grenadeRounds;

        /// <summary>Snare Cartridges reserve for the Net Gun.</summary>
        public int netCartridges;

        public int Get(WeaponAmmoType t)
        {
            switch (t)
            {
                case WeaponAmmoType.ShotgunShells: return shotgunShells;
                case WeaponAmmoType.Fuel: return fuel;
                case WeaponAmmoType.Grenades: return grenades;
                case WeaponAmmoType.SmallCaliberRounds: return smallCaliberRounds;
                case WeaponAmmoType.HeavyCaliberRounds: return heavyRounds;
                case WeaponAmmoType.Rockets: return rockets;
                case WeaponAmmoType.Molotovs: return molotovs;
                case WeaponAmmoType.Flares: return flares;
                case WeaponAmmoType.CryoGrenades: return cryoGrenades;
                case WeaponAmmoType.GrenadeRounds: return grenadeRounds;
                case WeaponAmmoType.NetCartridges: return netCartridges;
                default: return 0;
            }
        }

        /// <summary>Write one family's count as given, floored at 0. No cap: <see cref="AmmoReserve"/>
        /// caps only what is added (<see cref="AmmoReserve.MaximumFor"/>).</summary>
        public void Set(WeaponAmmoType t, int v)
        {
            v = Mathf.Max(0, v);
            switch (t)
            {
                case WeaponAmmoType.ShotgunShells: shotgunShells = v; break;
                case WeaponAmmoType.Fuel: fuel = v; break;
                case WeaponAmmoType.Grenades: grenades = v; break;
                case WeaponAmmoType.SmallCaliberRounds: smallCaliberRounds = v; break;
                case WeaponAmmoType.HeavyCaliberRounds: heavyRounds = v; break;
                case WeaponAmmoType.Rockets: rockets = v; break;
                case WeaponAmmoType.Molotovs: molotovs = v; break;
                case WeaponAmmoType.Flares: flares = v; break;
                case WeaponAmmoType.CryoGrenades: cryoGrenades = v; break;
                case WeaponAmmoType.GrenadeRounds: grenadeRounds = v; break;
                case WeaponAmmoType.NetCartridges: netCartridges = v; break;
            }
        }
    }

    /// <summary>
    /// The local player's persistent ammo reserve (System 2 core). Lives in a per-save JSON file
    /// (mirrors <see cref="Gui.PlayerLevelStore"/>), NOT in the hotbar — so it survives death by
    /// construction. Reloads draw shells from here; pickups add here. Each player owns and consumes
    /// their own reserve locally, and the vanilla shotgun RPCs already sync magazine/animation, so
    /// the reload loop needs no extra net traffic. (Cross-player HUD display + anti-cheat validation
    /// is a later net-sync layer, P4.)
    /// </summary>
    internal static class AmmoReserve
    {
        /// <summary>
        /// The grenade cap's shipped value, kept as the config DEFAULT rather than as the rule.
        /// Before #269 this constant WAS the rule; it is retained so the default cannot drift away
        /// from the number the game shipped with, and so a config read that fails still lands on it.
        /// </summary>
        internal const int MaxGrenades = 2;

        /// <summary>The loaded reserve. While <see cref="_key"/> is null this is the unkeyed buffer:
        /// it starts at zero, so it holds the net change collected while no save key resolved, or
        /// while the key's file could not be read (<see cref="_readBlockedKey"/>).</summary>
        private static AmmoReserveData _data;
        private static string _key;

        /// <summary>Whether anything wrote to the unkeyed buffer (set by <see cref="Save"/> while
        /// <see cref="_key"/> is null). Only a touched buffer is folded into the first key (#820).</summary>
        private static bool _bufferTouched;

        /// <summary>Whether <see cref="SetActiveThrowable"/> changed the unkeyed buffer's kind, which
        /// the fold then carries over instead of keeping the file's.</summary>
        private static bool _bufferThrowableSet;

        /// <summary>Every family, for <see cref="FoldBuffer"/>.</summary>
        private static readonly WeaponAmmoType[] _families =
            (WeaponAmmoType[])Enum.GetValues(typeof(WeaponAmmoType));

        /// <summary>Ammo families the dev grant has already topped up this session — see
        /// <see cref="TryDevGrantOnce"/>.</summary>
        private static readonly HashSet<WeaponAmmoType> _devGranted = new HashSet<WeaponAmmoType>();

        /// <summary>How long a reserve file that could not be opened is left alone before the next
        /// read (#820 D37), in unscaled seconds. A re-point retries at the next access.</summary>
        private const float ReadRetrySeconds = 5f;

        /// <summary><see cref="Save"/> writes <c>&lt;key&gt;.json</c> through this file.</summary>
        private const string TemporarySuffix = ".tmp";

        /// <summary>A reserve file whose content cannot be parsed is kept under this name.</summary>
        private const string UnreadableSuffix = ".unreadable";

        /// <summary>
        /// The key whose reserve file exists but could not be opened (locked by antivirus or cloud
        /// sync, access denied), or null (#820 D37). While it is set <see cref="_key"/> stays null, so
        /// the reserve runs on the unkeyed buffer, which <see cref="Save"/> never writes: the file is
        /// left exactly as it is, and what is collected meanwhile folds in once a read succeeds. The
        /// buffer is that key's: a re-point keeps it, and another key resolving drops it.
        /// </summary>
        private static string _readBlockedKey;

        /// <summary>When <see cref="_readBlockedKey"/>'s file is read again
        /// (<c>Time.unscaledTime</c>); until then <see cref="Load"/> does not touch the disk.</summary>
        private static float _readRetryAt;

        /// <summary>Keys whose failed read was logged this session: one warning per key.</summary>
        private static readonly HashSet<string> _readWarnedKeys = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>Keys whose failed write was logged this session: one warning per key.</summary>
        private static readonly HashSet<string> _saveWarnedKeys = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>Whether the copy-over fallback of <see cref="ReplaceWithTemporary"/> was logged.</summary>
        private static bool _replaceFallbackLogged;

        private static string SaveDir => Path.Combine(Paths.ConfigPath, "Y4NGZAmmoReserve");

        internal static AmmoReserveData Local => Load();

        /// <summary>The reserve as last resolved, without resolving the save key. <see cref="ResetSession"/>
        /// (round start, disconnect) clears it; <see cref="Repoint"/> (a save change) clears it except a
        /// touched unkeyed buffer, kept for the next access to fold into the new save; <see cref="Load"/>
        /// replaces it on a key change.</summary>
        internal static AmmoReserveData Resolved => _data;

        internal static int Get(WeaponAmmoType t) => Load().Get(t);

        /// <summary>
        /// Per-player cap for a family: its "Max Reserve Per Player" setting, or <c>int.MaxValue</c>
        /// when that is 0 (unlimited). It limits only what is added: <see cref="TryAdd"/> and
        /// <see cref="RoomFor"/> for pickups and purchase deliveries, the buffer fold and the
        /// starting reserve. A reserve already above it is kept and spent normally, and
        /// <see cref="ReturnUnspent"/> banks a returned magazine whole.
        /// </summary>
        internal static int MaximumFor(WeaponAmmoType t) => ArmoryContentConfig.MaxReserve(t);

        /// <summary>Raised after <see cref="TryAdd"/>, <see cref="TryConsume"/> or
        /// <see cref="ReturnUnspent"/> changes a count, so a label that shows the reserve's room
        /// refreshes without polling.</summary>
        internal static event Action Changed;

        internal static void Add(WeaponAmmoType t, int amount)
        {
            TryAdd(t, amount, out _);
        }

        /// <summary>Add at most the room left under the family's cap (<see cref="RoomFor"/>); a
        /// reserve at or above its cap takes nothing.</summary>
        internal static bool TryAdd(WeaponAmmoType t, int amount, out int added)
        {
            added = 0;
            if (amount <= 0)
                return false;

            AmmoReserveData d = Load();
            int current = d.Get(t);
            int maximum = MaximumFor(t);
            added = maximum == int.MaxValue
                ? amount
                : Mathf.Min(amount, Mathf.Max(0, maximum - current));
            if (added <= 0)
                return false;

            d.Set(t, current + added);
            Save();
            Changed?.Invoke();
            return true;
        }

        /// <summary>Rounds this family can still take: <c>int.MaxValue</c> when uncapped, 0 when
        /// full. The ammo pickup asks before it sends a collect request, so the host never despawns
        /// a box this reserve could not bank.</summary>
        internal static int RoomFor(WeaponAmmoType t)
        {
            int maximum = MaximumFor(t);
            return maximum == int.MaxValue ? int.MaxValue : Mathf.Max(0, maximum - Get(t));
        }

        /// <summary>Remove <paramref name="amount"/> if available; returns false (unchanged) if short.</summary>
        internal static bool TryConsume(WeaponAmmoType t, int amount)
        {
            if (amount <= 0)
                return true;
            AmmoReserveData d = Load();
            if (d.Get(t) < amount)
                return false;
            d.Set(t, d.Get(t) - amount);
            Save();
            Changed?.Invoke();
            return true;
        }

        /// <summary>
        /// Bank rounds that come back unspent WITHOUT the cap <see cref="TryAdd"/> applies, so none
        /// is lost. Two callers: a dump-all reload (the Revolver's eject, and the rebase that banks
        /// loaded rounds the eject missed), and a cancelled throw, which gives the throwable back.
        /// Writes immediately, like TryAdd. Either can leave the reserve above the cap; it is kept
        /// and spent normally.
        /// </summary>
        internal static void ReturnUnspent(WeaponAmmoType t, int amount)
        {
            if (amount <= 0)
                return;

            ReturnUnspentTo(Load(), t, amount);
        }

        // Disconnect runs after the game may have lost its save identity. Return the
        // debit only to its original reserve, without resolving a new key or buffer.
        internal static void ReturnUnspentTo(AmmoReserveData d, WeaponAmmoType t, int amount)
        {
            if (amount <= 0 || d == null || !ReferenceEquals(d, _data))
                return;
            d.Set(t, (int)Math.Min(int.MaxValue, (long)d.Get(t) + amount));
            Save();
            Changed?.Invoke();
        }

        /// <summary>Persist the active throwable (#543; see <see cref="ThrowableSelector"/>, which
        /// reads it back off <see cref="Local"/>). Writes the file only when the value changes.</summary>
        internal static void SetActiveThrowable(ThrowableKind kind)
        {
            AmmoReserveData d = Load();
            int encoded = ThrowableSelectorModel.Encode(kind);
            if (d.activeThrowable == encoded)
                return;

            d.activeThrowable = encoded;
            if (_key == null)
                _bufferThrowableSet = true;
            Save();
        }

        /// <summary>
        /// Re-key to the active save on the next access: the save identity changed (Y4NGZUpgrades'
        /// <c>StoresRepointed</c>, a joined host's identity arriving or changing, the current save's
        /// file deleted). Drops the keyed reserve but keeps a touched unkeyed buffer, which the next
        /// <see cref="Load"/> folds into the new key (#820). A buffer kept because its key's file could
        /// not be opened stays that key's: the file is read again at the next access, and if another
        /// key resolves instead, <see cref="Load"/> drops the buffer.
        /// </summary>
        internal static void Repoint()
        {
            if (_key != null || !_bufferTouched)
            {
                _data = null;
                _key = null;
                _bufferTouched = false;
                _bufferThrowableSet = false;
                _readBlockedKey = null;
            }

            _readRetryAt = 0f;
            _devGranted.Clear();
        }

        /// <summary>
        /// A session boundary (<c>StartOfRound.Awake</c>, <c>GameNetworkManager.Disconnect</c>):
        /// drops everything, the unkeyed buffer included, so no count crosses from one session or
        /// host into another save.
        /// </summary>
        internal static void ResetSession()
        {
            _data = null;
            _key = null;
            _bufferTouched = false;
            _bufferThrowableSet = false;
            _readBlockedKey = null;
            _readWarnedKeys.Clear();
            _saveWarnedKeys.Clear();
            _devGranted.Clear();
        }

        /// <summary>
        /// Dev-only top-up, at most once per ammo family per session.
        ///
        /// <b>Why the guard exists.</b> This grant used to fire from every <c>EquipItem</c> with an
        /// empty reserve, which made drop-and-pick-up an ammunition faucet: a genuinely depleted
        /// weapon refilled its reserve the moment it was picked back up, and the next reload put
        /// rounds back in the magazine. That is the "infinite ammo by dropping and picking it back
        /// up" report. The dev intent — "make reload-from-reserve testable on a weapon you just
        /// acquired" — is fully served by granting once, so the guard costs nothing and closes the
        /// faucet. Cleared by <see cref="Repoint"/> and <see cref="ResetSession"/>, i.e. once per
        /// loaded save.
        /// </summary>
        internal static bool TryDevGrantOnce(WeaponAmmoType t, int amount)
        {
            if (amount <= 0 || _devGranted.Contains(t) || Get(t) > 0)
                return false;

            _devGranted.Add(t);
            return TryAdd(t, amount, out _);
        }

        /// <summary>
        /// Delete a save's reserve file and the temporary file of a save that did not finish. A
        /// <c>.unreadable</c> copy is the player's data and stays. Returns whether the reserve file
        /// itself was deleted.
        /// </summary>
        internal static bool DeleteForKey(string key)
        {
            bool deleted = false;
            string path = null;
            try
            {
                path = GetPath(key);
                if (File.Exists(path))
                {
                    File.Delete(path);
                    deleted = true;
                }
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] ammo reserve reset failed: {e.Message}");
            }

            if (path != null)
                TryDeleteFile(path + TemporarySuffix);

            if (string.Equals(_key, key, StringComparison.OrdinalIgnoreCase))
            {
                Repoint();
            }
            else if (_key == null && string.Equals(_readBlockedKey, key, StringComparison.OrdinalIgnoreCase))
            {
                // The buffer was waiting for this save's file, so what it holds belongs to the deleted
                // save and goes with it, as a keyed reserve would.
                _bufferTouched = false;
                Repoint();
            }
            return deleted;
        }

        private static AmmoReserveData Load()
        {
            if (ArmoryContentConfig.WaitingForHostSettings
                || !BetterArmory.ArmorySaveBridge.TryGetCurrentKey(out string key))
            {
                // No addressable save yet: the main menu, a client still waiting for its host's save
                // identity or for its host's settings (the starting reserve and the cap are the
                // host's), or no save identity at all. A transient, non-persisted buffer; the first
                // key that resolves once both are in folds it in.
                if (_data == null || _key != null)
                {
                    _data = new AmmoReserveData();
                    _key = null;
                    _bufferTouched = false;
                    _bufferThrowableSet = false;
                }
                return _data;
            }

            if (_data != null && _key == key)
                return _data;

            // This key's reserve file could not be opened (#820 D37): stay on the unkeyed buffer and
            // leave the disk alone until the retry time.
            if (_data != null && _key == null && _readBlockedKey == key && Time.unscaledTime < _readRetryAt)
                return _data;

            // A buffer kept because another key's file could not be opened belongs to that save: it is
            // left behind, as a keyed reserve would be, instead of landing in this one.
            if (_key == null && _readBlockedKey != null && _readBlockedKey != key)
            {
                if (_bufferTouched)
                {
                    Plugin.Log?.LogInfo(
                        $"[Y4NGZWeapons] Ammo collected while '{_readBlockedKey}' could not be read was dropped: " +
                        $"it belongs to that save, and the reserve now uses '{key}'.");
                }
                _bufferTouched = false;
                Repoint();
            }

            ReserveFileRead read = ReadReserveFile(key, GetPath(key), out AmmoReserveData loaded);
            if (read == ReserveFileRead.Blocked)
            {
                StayUnkeyed(key);
                return _data;
            }

            // Detach a touched buffer and clear its flags BEFORE keying, so no path can apply it a
            // second time: from here on the local below is its only reference.
            AmmoReserveData buffer = _key == null && _bufferTouched ? _data : null;
            bool takeThrowable = buffer != null && _bufferThrowableSet;
            _bufferTouched = false;
            _bufferThrowableSet = false;
            _readBlockedKey = null;

            _key = key;
            _data = loaded ?? new AmmoReserveData();
            bool dirty = MigrateRetiredFamilies(_data);
            dirty |= GrantStartingReserveOnce(_data);
            if (buffer != null)
            {
                FoldBuffer(_data, buffer, takeThrowable);
                dirty = true;
            }
            if (dirty)
                Save();
            return _data;
        }

        /// <summary>What <see cref="ReadReserveFile"/> found.</summary>
        private enum ReserveFileRead
        {
            /// <summary>No usable reserve: no file (or an unparseable one, set aside) and no complete
            /// temporary file. A new reserve.</summary>
            Missing,

            /// <summary>The reserve file parsed, or a complete temporary file took its place.</summary>
            Loaded,

            /// <summary>A file exists but could not be opened, or could not be set aside; it is left
            /// exactly as it is.</summary>
            Blocked,
        }

        /// <summary>
        /// Read a save's reserve file without ever leading to a write over it (#820 D37).
        ///
        /// <b>The file could not be opened</b> (an exception from the read itself: locked by
        /// antivirus or cloud sync, access denied): that says nothing about its content, so it stays
        /// untouched, a leftover temporary file too, and the read is <see cref="ReserveFileRead.Blocked"/>.
        ///
        /// <b>The file parsed</b>: it wins, and a leftover <c>&lt;key&gt;.json.tmp</c> is deleted (a
        /// crash between a save's temp write and its replace leaves the previous reserve whole).
        ///
        /// <b>The file opened but its content is unusable</b> (empty, cut off, not JSON, or parsed to
        /// null): its bytes are kept by renaming it to <c>&lt;key&gt;.json.unreadable</c> (with a
        /// numeric suffix when that name is taken); a rename that fails leaves the file in place and
        /// counts as Blocked. Then, as for a missing file, <see cref="ReadTemporary"/> looks for a
        /// complete temporary file; without one the save starts a new reserve, so it keeps saving.
        /// </summary>
        private static ReserveFileRead ReadReserveFile(string key, string path, out AmmoReserveData data)
        {
            data = null;
            string temporary = path + TemporarySuffix;
            if (!File.Exists(path))
                return ReadTemporary(key, path, temporary, out data);

            string text;
            try
            {
                text = File.ReadAllText(path);
            }
            catch (Exception e)
            {
                WarnReadBlockedOnce(key, path, e.Message);
                return ReserveFileRead.Blocked;
            }

            string problem = ParseReserve(text, out data);
            if (problem == null)
            {
                RemoveLeftoverTemporary(path, temporary, reserveFileWins: true);
                return ReserveFileRead.Loaded;
            }

            string kept = SetAsideUnreadable(key, path, problem);
            if (kept == null)
                return ReserveFileRead.Blocked;

            ReserveFileRead read = ReadTemporary(key, path, temporary, out data);
            string outcome = read == ReserveFileRead.Loaded
                ? "; the reserve continues from the last complete save."
                : read == ReserveFileRead.Missing ? ", and this save starts a new ammo reserve." : ".";
            Plugin.Log?.LogWarning(
                $"[Y4NGZWeapons] The ammo reserve file '{path}' could not be read ({problem}). It was kept " +
                $"as '{kept}'" + outcome);
            return read;
        }

        /// <summary>
        /// The reserve file is missing, or was just set aside as unreadable: a temporary file a save
        /// left behind may hold the last complete reserve (a copy-over cut short, or a crash before the
        /// first save's move). A temporary file that parses is moved into place and loaded, with one
        /// Info line; one that does not is deleted. One that cannot be opened is left alone and the read
        /// is <see cref="ReserveFileRead.Blocked"/>.
        /// </summary>
        private static ReserveFileRead ReadTemporary(
            string key, string path, string temporary, out AmmoReserveData data)
        {
            data = null;
            if (!File.Exists(temporary))
                return ReserveFileRead.Missing;

            string text;
            try
            {
                text = File.ReadAllText(temporary);
            }
            catch (Exception e)
            {
                WarnReadBlockedOnce(key, temporary, e.Message);
                return ReserveFileRead.Blocked;
            }

            if (ParseReserve(text, out data) != null)
            {
                data = null;
                RemoveLeftoverTemporary(path, temporary, reserveFileWins: false);
                return ReserveFileRead.Missing;
            }

            try
            {
                CommitTemporary(temporary, path);
                Plugin.Log?.LogInfo(
                    $"[Y4NGZWeapons] '{temporary}' held the last complete ammo reserve save; it is now '{path}'.");
            }
            catch (Exception e)
            {
                // The reserve is in memory and the temporary file stays: the next save writes both.
                Plugin.Log?.LogWarning(
                    $"[Y4NGZWeapons] '{temporary}' held the last complete ammo reserve save but could not be " +
                    $"moved to '{path}' ({e.Message}); it is used as it is, and the next change saves it.");
            }
            return ReserveFileRead.Loaded;
        }

        /// <summary>Parse reserve JSON. Returns null when it parsed, else what is wrong with it.</summary>
        private static string ParseReserve(string text, out AmmoReserveData data)
        {
            data = null;
            if (string.IsNullOrWhiteSpace(text))
                return "the file is empty";

            try
            {
                data = JsonUtility.FromJson<AmmoReserveData>(text);
                return data == null ? "the file holds no reserve" : null;
            }
            catch (Exception e)
            {
                data = null;
                return e.Message;
            }
        }

        /// <summary>Keep an unparseable reserve file's bytes under a free <c>.unreadable</c> name;
        /// never deletes or overwrites an earlier copy. Returns that name, or null when the rename
        /// failed (warned once, the file left in place).</summary>
        private static string SetAsideUnreadable(string key, string path, string problem)
        {
            string kept = path + UnreadableSuffix;
            try
            {
                for (int n = 1; File.Exists(kept) || Directory.Exists(kept); n++)
                    kept = path + UnreadableSuffix + "." + n;
                File.Move(path, kept);
            }
            catch (Exception e)
            {
                WarnReadBlockedOnce(key, path, problem + ", and it could not be set aside: " + e.Message);
                return null;
            }

            return kept;
        }

        /// <summary>
        /// Run the reserve on the unkeyed buffer for a key whose file could not be read: an unkeyed
        /// buffer already in use is kept with its flags (so it still folds in, once), anything else
        /// starts a fresh one. <see cref="Load"/> reads the file again after
        /// <see cref="ReadRetrySeconds"/> or at the first access after a <see cref="Repoint"/>.
        /// </summary>
        private static void StayUnkeyed(string key)
        {
            if (_key != null || _data == null)
            {
                _data = new AmmoReserveData();
                _key = null;
                _bufferTouched = false;
                _bufferThrowableSet = false;
            }

            _readBlockedKey = key;
            _readRetryAt = Time.unscaledTime + ReadRetrySeconds;
        }

        private static void WarnReadBlockedOnce(string key, string path, string reason)
        {
            if (!_readWarnedKeys.Add(key))
                return;

            Plugin.Log?.LogWarning(
                $"[Y4NGZWeapons] The ammo reserve file '{path}' could not be read ({reason}). It is left as it " +
                "is. Until it can be read this session uses a temporary reserve that starts empty, and ammo " +
                "collected meanwhile is added to the file once it opens (tried again every 5 s); if the session " +
                "ends first, the file keeps its previous counts.");
        }

        private static void RemoveLeftoverTemporary(string path, string temporary, bool reserveFileWins)
        {
            if (TryDeleteFile(temporary))
            {
                Plugin.Log?.LogInfo(
                    $"[Y4NGZWeapons] Removed '{temporary}', left by an ammo reserve save that did not finish" +
                    (reserveFileWins ? $"; '{Path.GetFileName(path)}' stays the reserve." : "; it was incomplete."));
            }
        }

        /// <summary>
        /// Add what was collected while no save key resolved (#820) to the reserve just loaded for
        /// the first key. The buffer started at zero, so each family's count is the net change of
        /// that window. Each goes through the pickup cap: what does not fit is dropped and logged,
        /// like a refused pickup. The buffered active throwable replaces the file's only when the
        /// buffer changed it.
        ///
        /// Runs inside <see cref="Load"/> after <c>_data</c> and <c>_key</c> are set, for the same
        /// reason as <see cref="MigrateRetiredFamilies"/>: <see cref="Save"/> needs both.
        /// </summary>
        private static void FoldBuffer(AmmoReserveData target, AmmoReserveData buffer, bool takeThrowable)
        {
            for (int i = 0; i < _families.Length; i++)
            {
                WeaponAmmoType t = _families[i];
                int amount = buffer.Get(t);
                if (amount <= 0)
                    continue;

                int current = target.Get(t);
                int maximum = MaximumFor(t);
                int added = maximum == int.MaxValue
                    ? amount
                    : Mathf.Min(amount, Mathf.Max(0, maximum - current));
                if (added > 0)
                    target.Set(t, (int)Math.Min(int.MaxValue, (long)current + added));

                int dropped = amount - added;
                if (dropped > 0)
                {
                    Plugin.Log?.LogInfo(
                        $"[Y4NGZWeapons] {dropped} {ArmoryContentConfig.FamilyName(t)} collected before " +
                        "this save was known did not fit under the reserve cap and were dropped.");
                }
            }

            if (takeThrowable)
                target.activeThrowable = buffer.activeThrowable;

            Plugin.Log?.LogInfo(
                $"[Y4NGZWeapons] Ammo collected before the save was known was added to reserve '{_key}'.");
        }

        /// <summary>
        /// Fold the families retired on 2026-08-04 into the five that survive (#148, #150).
        /// Returns whether anything changed, so the caller only rewrites the file when it did.
        ///
        /// <b>Runs inside <see cref="Load"/>, after <c>_data</c> and <c>_key</c> are both set.</b>
        /// That ordering is load-bearing: <see cref="Save"/> writes those two fields and returns
        /// silently if either is unset, so migrating any earlier would convert the reserve in
        /// memory and never persist it — the fold would then re-run every session and, because the
        /// retired field is zeroed in the same pass, quietly succeed at doing nothing.
        ///
        /// <b>Pistol rounds are kept; bolts are dropped.</b> Lawson's ruling. The revolver moved to
        /// small caliber, so its reserve has somewhere to go and the player keeps ammo they paid
        /// for. Nothing fires a bolt any more, so that balance has no honest destination — it is
        /// discarded, and LOGGED, because a silently vanishing reserve is indistinguishable from a
        /// save-corruption bug to the person it happens to.
        ///
        /// Idempotent: both sources are zeroed as they are consumed, so a second pass finds
        /// nothing and reports no change.
        /// </summary>
        private static bool MigrateRetiredFamilies(AmmoReserveData d)
        {
            bool changed = false;

            if (d.pistolRounds > 0)
            {
                Plugin.Log?.LogInfo(
                    $"[Y4NGZWeapons] Ammo migration (#148): folding {d.pistolRounds} pistol round(s) " +
                    "into the small-caliber reserve; the revolver now shares that family.");
                d.smallCaliberRounds += d.pistolRounds;
                changed = true;
            }

            if (d.pistolRounds != 0)
            {
                d.pistolRounds = 0;
                changed = true;
            }

            if (d.bolts != 0)
            {
                Plugin.Log?.LogInfo(
                    $"[Y4NGZWeapons] Ammo migration (#150): dropping {d.bolts} crossbow bolt(s); " +
                    "the crossbow was removed and no weapon fires them.");
                d.bolts = 0;
                changed = true;
            }

            return changed;
        }

        /// <summary>
        /// Grant each family's configured "Starting Reserve" exactly once per save file (#269).
        ///
        /// <b>Once per SAVE, not once per session or once per config change.</b> The flag lives in
        /// the save's own reserve JSON, so a player who raises the setting later does not get a
        /// second grant on the same save, and a player who lowers it does not have rounds taken
        /// away. A save that already exists is marked as granted on its next load even when every
        /// family's starting reserve is zero — otherwise turning the setting on later would top up
        /// a save that is already mid-run, which is the one thing "starting" rules out.
        ///
        /// A family kept as inventory items at that first load (<see cref="AmmoStorage.UsesInventory"/>)
        /// gets nothing: its reserve stays exactly as the file holds it, and the save is still marked.
        ///
        /// Runs inside <see cref="Load"/> beside <see cref="MigrateRetiredFamilies"/> and for the
        /// same reason: <see cref="Save"/> needs <c>_data</c> and <c>_key</c> both set, so a grant
        /// made any earlier would apply in memory and never persist.
        /// </summary>
        private static bool GrantStartingReserveOnce(AmmoReserveData d)
        {
            if (d == null || d.grantedStartingReserve)
                return false;

            d.grantedStartingReserve = true;

            var granted = new List<string>();
            foreach (AmmoPickupConfig pickup in AmmoPickupCatalog.All())
            {
                if (pickup == null)
                    continue;

                int amount = ArmoryContentConfig.StartingReserve(pickup.AmmoType);
                if (amount <= 0 || AmmoStorage.UsesInventory(pickup.AmmoType))
                    continue;

                // Set, not add: this is the save's opening balance. It is raised to the starting
                // reserve, at most the family's cap, and never lowered, so a reserve already at or
                // above the cap is left as it is.
                WeaponAmmoType type = pickup.AmmoType;
                d.Set(type, Math.Max(d.Get(type), Math.Min(amount, MaximumFor(type))));
                granted.Add($"{d.Get(type)} {ArmoryContentConfig.FamilyName(type)}");
            }

            if (granted.Count > 0)
            {
                Plugin.Log?.LogInfo(
                    "[Y4NGZWeapons] Starting ammo reserve granted for this save: "
                    + string.Join(", ", granted.ToArray()) + ".");
            }

            return true;
        }

        /// <summary>
        /// Write the keyed reserve through a temporary file (#820 D37): the full JSON goes to
        /// <c>&lt;key&gt;.json.tmp</c>, which then replaces <c>&lt;key&gt;.json</c> in one step, or
        /// becomes it when there is no file yet. A crash mid-write leaves the previous file whole; the
        /// next <see cref="Load"/> deletes the temporary file, or uses it when the reserve file is
        /// missing or broken and the temporary file is complete. A failed write is logged once per key;
        /// the reserve stays in memory and its next change writes it again.
        /// </summary>
        private static void Save()
        {
            if (_data == null)
                return;

            // Every write funnels through here, so this is where the unkeyed buffer is marked as
            // holding a change worth folding into the first key (#820).
            if (_key == null)
            {
                _bufferTouched = true;
                return;
            }

            if (string.IsNullOrWhiteSpace(_key))
                return;

            string path = null;
            string temporary = null;
            bool written = false;
            try
            {
                path = GetPath(_key);
                temporary = path + TemporarySuffix;
                if (!Directory.Exists(SaveDir))
                    Directory.CreateDirectory(SaveDir);
                File.WriteAllText(temporary, JsonUtility.ToJson(_data, true));
                written = true;
                CommitTemporary(temporary, path);
            }
            catch (Exception e)
            {
                // A temporary file that failed to write is incomplete. One that was written but not
                // committed is the whole reserve, so it stays: a copy-over that failed part-way leaves a
                // broken reserve file, and the next load recovers from the temporary file.
                if (temporary != null && !written)
                    TryDeleteFile(temporary);
                if (_saveWarnedKeys.Add(_key))
                {
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZWeapons] ammo reserve save to '{path}' failed ({e.Message}). The reserve is kept " +
                        "for this session and written again at its next change.");
                }
            }
        }

        /// <summary>Move a finished temporary file into place: replace the reserve file when there is
        /// one, else become it.</summary>
        private static void CommitTemporary(string temporary, string path)
        {
            if (File.Exists(path))
                ReplaceWithTemporary(temporary, path);
            else
                File.Move(temporary, path);
        }

        /// <summary>
        /// Swap the finished temporary file in over the reserve file. Unity's Mono on Windows maps
        /// <c>File.Replace</c> to Win32 <c>ReplaceFile</c>; should it throw anyway (a file system or
        /// platform without it), the temporary file is copied over the reserve file and then deleted.
        /// That copy is not one step, but the save still lands; it is logged once.
        /// </summary>
        private static void ReplaceWithTemporary(string temporary, string path)
        {
            try
            {
                File.Replace(temporary, path, null, ignoreMetadataErrors: true);
            }
            catch (Exception replaceFailure)
            {
                File.Copy(temporary, path, overwrite: true);
                TryDeleteFile(temporary);
                if (!_replaceFallbackLogged)
                {
                    _replaceFallbackLogged = true;
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZWeapons] Could not swap in the new ammo reserve file ({replaceFailure.Message}); " +
                        "it was copied over the old one instead.");
                }
            }
        }

        /// <summary>Delete a file if it exists; a failure is ignored (the caller has nothing better to do).
        /// Returns whether it was deleted.</summary>
        private static bool TryDeleteFile(string path)
        {
            try
            {
                if (!File.Exists(path))
                    return false;
                File.Delete(path);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string GetPath(string key) => Path.Combine(SaveDir, Sanitize(key) + ".json");

        private static string Sanitize(string raw)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            char[] chars = raw.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
                if (Array.IndexOf(invalid, chars[i]) >= 0)
                    chars[i] = '_';
            return new string(chars);
        }
    }
}
