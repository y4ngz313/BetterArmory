using System.Collections.Generic;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Runtime identity for vanilla shotgun shells without marking stock items (#680).</summary>
    internal static class VanillaShotgunShells
    {
        private static int? _compatibleAmmoId;

        /// <summary>
        /// The stock shotgun prefab's serialized ammo id. Same identity as
        /// <c>WeaponRegistry.FindVanillaShotgunItem</c> (the first item list entry whose prefab has a
        /// <see cref="ShotgunItem"/>), skipping Armory clones. Cached once the item list has loaded,
        /// a miss included, so no frame rescans it; before that the fallback is returned uncached (#680).
        /// </summary>
        internal static int CompatibleAmmoId
        {
            get
            {
                if (_compatibleAmmoId.HasValue)
                    return _compatibleAmmoId.Value;

                StartOfRound round = StartOfRound.Instance;
                List<Item> items = round != null && round.allItemsList != null ? round.allItemsList.itemsList : null;
                if (items == null || items.Count == 0)
                    return VanillaShellRules.VanillaShotgunAmmoId;

                int id = VanillaShellRules.VanillaShotgunAmmoId;
                bool found = false;
                foreach (Item item in items)
                {
                    if (item == null || item.spawnPrefab == null)
                        continue;

                    ShotgunItem gun = item.spawnPrefab.GetComponent<ShotgunItem>();
                    if (!IsStockShotgun(gun))
                        continue;

                    id = gun.gunCompatibleAmmoID;
                    found = true;
                    break;
                }

                if (!found)
                    Plugin.Log?.LogWarning($"[Y4NGZAmmo] No stock shotgun in the item list; vanilla shells match ammo id {id}.");
                _compatibleAmmoId = id;
                return id;
            }
        }

        /// <summary>Use the same ammo-type match as vanilla's hotbar search (ShotgunItem.cs:557-558) (#680).</summary>
        internal static bool IsMatchingShell(GrabbableObject g) =>
            g is GunAmmo a && a.ammoType == CompatibleAmmoId;

        /// <summary>Keep Armory's marked clones outside the stock-shotgun path (#680).</summary>
        private static bool IsStockShotgun(ShotgunItem gun) =>
            gun != null && gun.GetComponent<Y4NGZWeaponItem>() == null;

        /// <summary>Match the stock prefab rather than assuming its fallback ammo id (ShotgunItem.cs:558) (#680).</summary>
        internal static bool AmmoMatches(ShotgunItem gun) => gun.gunCompatibleAmmoID == CompatibleAmmoId;

        /// <summary>The shared pool follows this player's two local config switches (#680).</summary>
        internal static bool SharedPool => ArmoryContentConfig.VanillaShotgunSharedPool;
    }
}
