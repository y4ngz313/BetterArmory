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

        public int Get(WeaponAmmoType t)
        {
            switch (t)
            {
                case WeaponAmmoType.ShotgunShells: return shotgunShells;
                case WeaponAmmoType.Fuel: return fuel;
                case WeaponAmmoType.Grenades: return grenades;
                case WeaponAmmoType.SmallCaliberRounds: return smallCaliberRounds;
                case WeaponAmmoType.HeavyCaliberRounds: return heavyRounds;
                default: return 0;
            }
        }

        public void Set(WeaponAmmoType t, int v)
        {
            v = Mathf.Max(0, v);
            // Every family can carry a cap now (#269), not just grenades. Clamping HERE rather than
            // only at the grant sites is what makes lowering a cap mid-save take effect: the next
            // write of an over-full reserve trims it instead of preserving it forever.
            int maximum = AmmoReserve.MaximumFor(t);
            if (maximum != int.MaxValue)
                v = Mathf.Min(maximum, v);
            switch (t)
            {
                case WeaponAmmoType.ShotgunShells: shotgunShells = v; break;
                case WeaponAmmoType.Fuel: fuel = v; break;
                case WeaponAmmoType.Grenades: grenades = v; break;
                case WeaponAmmoType.SmallCaliberRounds: smallCaliberRounds = v; break;
                case WeaponAmmoType.HeavyCaliberRounds: heavyRounds = v; break;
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

        private static AmmoReserveData _data;
        private static string _key;

        /// <summary>Ammo families the dev grant has already topped up this session — see
        /// <see cref="TryDevGrantOnce"/>.</summary>
        private static readonly HashSet<WeaponAmmoType> _devGranted = new HashSet<WeaponAmmoType>();

        private static string SaveDir => Path.Combine(Paths.ConfigPath, "Y4NGZAmmoReserve");

        internal static AmmoReserveData Local => Load();

        internal static int Get(WeaponAmmoType t) => Load().Get(t);

        /// <summary>
        /// Per-player cap for a family: <c>int.MaxValue</c> when the configured "Max Reserve Per
        /// Player" is 0 (unlimited), which is the default for every family except grenades. The one
        /// seam every enforcement point reads — <see cref="TryAdd"/> for pickups and purchases,
        /// <see cref="AmmoReserveData.Set"/> for the file itself, and the AMMUNITION panel through
        /// <c>ArmoryAmmoReserveApi.GetAmmoFamilyCapacity</c>.
        /// </summary>
        internal static int MaximumFor(WeaponAmmoType t) => ArmoryContentConfig.MaxReserve(t);

        internal static void Add(WeaponAmmoType t, int amount)
        {
            TryAdd(t, amount, out _);
        }

        /// <summary>Add as much as this reserve type can hold.</summary>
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
            return true;
        }

        internal static void Set(WeaponAmmoType t, int value)
        {
            Load().Set(t, value);
            Save();
        }

        /// <summary>Re-key to the active save on the next access (call when the loaded save changes).</summary>
        internal static void Reload()
        {
            _data = null;
            _key = null;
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
        /// faucet. Cleared by <see cref="Reload"/>, i.e. once per loaded save.
        /// </summary>
        internal static bool TryDevGrantOnce(WeaponAmmoType t, int amount)
        {
            if (amount <= 0 || _devGranted.Contains(t) || Get(t) > 0)
                return false;

            _devGranted.Add(t);
            Set(t, amount);
            return true;
        }

        internal static void ResetCurrentSave()
        {
            if (!BetterArmory.ArmorySaveBridge.TryGetCurrentExistingOrSlotKey(out string key))
            {
                Reload();
                return;
            }

            DeleteForKey(key);
        }

        internal static bool DeleteForKey(string key)
        {
            bool deleted = false;
            try
            {
                string path = GetPath(key);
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

            if (string.Equals(_key, key, StringComparison.OrdinalIgnoreCase))
                Reload();
            return deleted;
        }

        private static AmmoReserveData Load()
        {
            if (!BetterArmory.ArmorySaveBridge.TryGetCurrentKey(out string key))
            {
                // No active save (main menu): transient, non-persisted buffer.
                if (_data == null || _key != null)
                {
                    _data = new AmmoReserveData();
                    _key = null;
                }
                return _data;
            }

            if (_data != null && _key == key)
                return _data;

            _key = key;
            string path = GetPath(key);
            if (File.Exists(path))
            {
                try { _data = JsonUtility.FromJson<AmmoReserveData>(File.ReadAllText(path)) ?? new AmmoReserveData(); }
                catch { _data = new AmmoReserveData(); }
            }
            else
            {
                _data = new AmmoReserveData();
            }
            _data.Set(WeaponAmmoType.Grenades, _data.Get(WeaponAmmoType.Grenades));
            bool dirty = MigrateRetiredFamilies(_data);
            dirty |= GrantStartingReserveOnce(_data);
            if (dirty)
                Save();
            return _data;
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
                if (amount <= 0)
                    continue;

                // Set, not add: this is the save's opening balance, and Set already clamps to the
                // family's configured maximum.
                d.Set(pickup.AmmoType, Math.Max(d.Get(pickup.AmmoType), amount));
                granted.Add($"{d.Get(pickup.AmmoType)} {ArmoryContentConfig.FamilyName(pickup.AmmoType)}");
            }

            if (granted.Count > 0)
            {
                Plugin.Log?.LogInfo(
                    "[Y4NGZWeapons] Starting ammo reserve granted for this save: "
                    + string.Join(", ", granted.ToArray()) + ".");
            }

            return true;
        }

        private static void Save()
        {
            if (_data == null || string.IsNullOrWhiteSpace(_key))
                return;
            try
            {
                if (!Directory.Exists(SaveDir))
                    Directory.CreateDirectory(SaveDir);
                File.WriteAllText(GetPath(_key), JsonUtility.ToJson(_data, true));
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] ammo reserve save failed: {e.Message}");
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
