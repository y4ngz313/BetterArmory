using System;
using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// <b>The public seam for handing a weapon or an ammo pickup out as a prize</b> (#267).
    ///
    /// Y4NGZUpgrades owns LUCKY-8 and Better Armory owns every weapon, so the prize machine can no
    /// longer name the things it hands out. It reaches this class by reflection instead; with
    /// Better Armory absent nothing resolves, the weapon and ammo pools stay empty, and LUCKY-8
    /// runs on suits and cosmetics exactly as it does with those categories configured away.
    ///
    /// House style follows <see cref="WeaponHostingApi"/>: a versioned protocol constant, Unity and
    /// BCL types only across the boundary — ids are strings, never <c>WeaponConfig</c> — and a safe
    /// default from every member rather than an exception thrown into a caller that cannot name our
    /// types to catch with.
    ///
    /// The one member that is NOT a read is <see cref="InitializeWeaponPrize"/>. A freshly spawned
    /// prize has to be loaded to its magazine size, and both the vanilla-clone
    /// (<c>ShotgunItem.shellsLoaded</c>) and native (<see cref="Y4NGZWeaponBase.Magazine"/>) paths
    /// for that live here, so the caller hands the instance back rather than reaching into it.
    /// </summary>
    public static class ArmoryPrizeApi
    {
        /// <summary>See <see cref="WeaponHostingApi.ProtocolVersion"/> for the contract.</summary>
        public const int ProtocolVersion = 1;

        private static readonly string[] NoIds = new string[0];

        // ---------------------------------------------------------------------------------------
        // Weapons
        // ---------------------------------------------------------------------------------------

        /// <summary>
        /// Ids of every registered weapon that can actually be spawned right now — one whose Item
        /// and prefab both resolved. Registration is attempted first, because LUCKY-8 builds its
        /// pool before anything else has asked for a weapon.
        /// </summary>
        public static string[] GetWeaponPrizeIds()
        {
            try
            {
                WeaponRuntimeRegistry.TryRegisterAll();
                var ids = new List<string>();
                foreach (WeaponConfig weapon in WeaponCatalog.AllRegistered())
                {
                    if (weapon == null)
                        continue;
                    if (WeaponRuntimeRegistry.ItemFor(weapon.Id) == null
                        || WeaponRuntimeRegistry.PrefabFor(weapon.Id) == null)
                    {
                        continue;
                    }

                    ids.Add(weapon.Id);
                }

                return ids.ToArray();
            }
            catch (Exception ex)
            {
                Warn("weapon prize enumeration", ex);
                return NoIds;
            }
        }

        /// <summary>Menu-facing name for a weapon id, or the id itself when it is unknown.</summary>
        public static string GetWeaponDisplayName(string weaponId)
        {
            try
            {
                WeaponConfig config = WeaponCatalog.ById(weaponId);
                return config != null && !string.IsNullOrWhiteSpace(config.DisplayName)
                    ? config.DisplayName
                    : weaponId;
            }
            catch (Exception ex)
            {
                Warn("weapon display name", ex);
                return weaponId;
            }
        }

        /// <summary>Network prefab to spawn for a weapon prize, or null.</summary>
        public static GameObject GetWeaponPrizePrefab(string weaponId)
        {
            try
            {
                WeaponRuntimeRegistry.TryRegisterAll();
                return WeaponRuntimeRegistry.PrefabFor(weaponId);
            }
            catch (Exception ex)
            {
                Warn("weapon prize prefab", ex);
                return null;
            }
        }

        /// <summary>Registered <see cref="Item"/> for a weapon id, for its inventory icon.</summary>
        public static Item GetWeaponItem(string weaponId)
        {
            try
            {
                WeaponRuntimeRegistry.TryRegisterAll();
                return WeaponRuntimeRegistry.ItemFor(weaponId);
            }
            catch (Exception ex)
            {
                Warn("weapon item", ex);
                return null;
            }
        }

        /// <summary>
        /// Loads a just-spawned weapon prize to its authored magazine size. A prize arrives full;
        /// both weapon generations are handled here because neither magazine field is nameable from
        /// the caller's assembly.
        /// </summary>
        public static void InitializeWeaponPrize(GameObject instance, string weaponId)
        {
            if (instance == null)
                return;

            try
            {
                WeaponConfig config = WeaponCatalog.ById(weaponId);
                if (config == null)
                    return;

                ShotgunItem shotgun = instance.GetComponent<ShotgunItem>();
                if (shotgun != null)
                    shotgun.shellsLoaded = config.MagazineSize;

                Y4NGZWeaponBase nativeWeapon = instance.GetComponent<Y4NGZWeaponBase>();
                if (nativeWeapon != null)
                    nativeWeapon.Magazine = config.MagazineSize;
            }
            catch (Exception ex)
            {
                Warn("weapon prize initialisation", ex);
            }
        }

        /// <summary>
        /// Opaque tokens describing the weapon side of LUCKY-8's pool fingerprint — the machine
        /// rebuilds its wheel when this changes. Three per weapon (id, item state, prefab state),
        /// deliberately NOT registration-forcing: the fingerprint is sampled while deciding whether
        /// anything changed, and forcing registration there would change what it measures.
        /// </summary>
        public static string[] GetWeaponFingerprintTokens()
        {
            try
            {
                var tokens = new List<string>();
                foreach (WeaponConfig weapon in WeaponCatalog.AllRegistered())
                {
                    if (weapon == null)
                        continue;
                    tokens.Add(weapon.Id);
                    tokens.Add(WeaponRuntimeRegistry.ItemFor(weapon.Id) != null ? "item" : "no-item");
                    tokens.Add(WeaponRuntimeRegistry.PrefabFor(weapon.Id) != null ? "prefab" : "no-prefab");
                }

                return tokens.ToArray();
            }
            catch (Exception ex)
            {
                Warn("weapon fingerprint", ex);
                return NoIds;
            }
        }

        // ---------------------------------------------------------------------------------------
        // Ammo pickups
        // ---------------------------------------------------------------------------------------

        /// <summary>Ids of every ammo pickup that can be spawned right now.</summary>
        public static string[] GetAmmoPrizeIds()
        {
            try
            {
                AmmoPickupRegistry.TryRegisterAll();
                var ids = new List<string>();
                foreach (AmmoPickupConfig pickup in AmmoPickupCatalog.All())
                {
                    if (pickup == null)
                        continue;
                    if (AmmoPickupRegistry.ItemFor(pickup.Id) == null
                        || AmmoPickupRegistry.PrefabFor(pickup.Id) == null)
                    {
                        continue;
                    }

                    ids.Add(pickup.Id);
                }

                return ids.ToArray();
            }
            catch (Exception ex)
            {
                Warn("ammo prize enumeration", ex);
                return NoIds;
            }
        }

        public static string GetAmmoDisplayName(string pickupId)
        {
            try
            {
                AmmoPickupConfig pickup = AmmoPickupCatalog.ById(pickupId);
                return pickup != null && !string.IsNullOrWhiteSpace(pickup.DisplayName)
                    ? pickup.DisplayName
                    : pickupId;
            }
            catch (Exception ex)
            {
                Warn("ammo display name", ex);
                return pickupId;
            }
        }

        public static GameObject GetAmmoPrizePrefab(string pickupId)
        {
            try
            {
                AmmoPickupRegistry.TryRegisterAll();
                return AmmoPickupRegistry.PrefabFor(pickupId);
            }
            catch (Exception ex)
            {
                Warn("ammo prize prefab", ex);
                return null;
            }
        }

        public static Item GetAmmoItem(string pickupId)
        {
            try
            {
                AmmoPickupRegistry.TryRegisterAll();
                return AmmoPickupRegistry.ItemFor(pickupId);
            }
            catch (Exception ex)
            {
                Warn("ammo item", ex);
                return null;
            }
        }

        private static void Warn(string what, Exception ex)
        {
            Plugin.Log?.LogWarning(
                $"[ArmoryPrizeApi] {what} failed safely: {ex.Message}");
        }
    }
}
