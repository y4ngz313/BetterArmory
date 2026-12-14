using System;
using System.Collections.Generic;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// <b>The public seam for reading the local ammo reserve</b> (#267).
    ///
    /// Y4NGZUpgrades' purchase-menu Employee File draws an AMMUNITION panel, one row per family.
    /// The reserve and its families moved here, so that renderer asks by name: the family ids first,
    /// then a label and a balance for each. With Better Armory absent it gets an empty list and
    /// omits the panel entirely, which is the honest answer — there is no ammunition to report.
    ///
    /// Ids are the <see cref="WeaponAmmoType"/> member names rather than the enum values themselves,
    /// because a reflecting consumer cannot name the enum and an ordinal would silently re-point if
    /// the members were ever reordered.
    /// </summary>
    public static class ArmoryAmmoReserveApi
    {
        /// <summary>See <see cref="WeaponHostingApi.ProtocolVersion"/> for the contract.</summary>
        public const int ProtocolVersion = 1;

        /// <summary>
        /// Display order for the AMMUNITION panel. This list is authored rather than read off
        /// <see cref="AmmoPickupCatalog"/>, so it has to follow the shipped set by hand: a family
        /// that leaves it leaves here too, or the panel keeps drawing a row for a reserve nothing
        /// can fill. GRENADES left with the hand-throw ability on 2026-08-22 (#283) and came back
        /// with it in #543, which also added MOLOTOVS beside it so the two throwables sit together.
        /// The labels are user-visible and live here with the families they name.
        /// </summary>
        private static readonly (WeaponAmmoType Type, string Label)[] Families =
        {
            (WeaponAmmoType.ShotgunShells, "SHOTGUN SHELLS"),
            (WeaponAmmoType.Fuel, "FUEL"),
            (WeaponAmmoType.Grenades, "GRENADES"), // #543, the hand grenade's throwable reserve
            (WeaponAmmoType.Molotovs, "MOLOTOVS"), // #543, the molotov's throwable reserve
            (WeaponAmmoType.Flares, "ROAD FLARES"),
            (WeaponAmmoType.CryoGrenades, "CRYO GRENADES"),
            (WeaponAmmoType.SmallCaliberRounds, "SMALL CALIBER ROUNDS"),
            (WeaponAmmoType.HeavyCaliberRounds, "RIFLE ROUNDS"),
            (WeaponAmmoType.Rockets, "ROCKETS"), // #531, the RPG-7's family
            (WeaponAmmoType.GrenadeRounds, "40MM GRENADES"),
            (WeaponAmmoType.NetCartridges, "SNARE CARTRIDGES"),
        };

        private static readonly string[] NoIds = new string[0];

        /// <summary>Family ids in display order, leaving out every family <c>[Storage] Mode</c> keeps
        /// as inventory items (<see cref="AmmoStorage.UsesInventory"/>): those have no reserve, and
        /// their rounds already show in the player's slots.</summary>
        public static string[] GetAmmoFamilyIds()
        {
            try
            {
                var ids = new List<string>(Families.Length);
                for (int i = 0; i < Families.Length; i++)
                {
                    if (!AmmoStorage.UsesInventory(Families[i].Type))
                        ids.Add(Families[i].Type.ToString());
                }
                return ids.ToArray();
            }
            catch (Exception ex)
            {
                Warn("family enumeration", ex);
                return NoIds;
            }
        }

        /// <summary>Menu label for a family id, or the id itself when it is unknown.</summary>
        public static string GetAmmoFamilyLabel(string familyId)
        {
            if (!TryResolve(familyId, out int index))
                return familyId;
            return Families[index].Label;
        }

        /// <summary>The local player's banked rounds for a family, or 0, also for a family kept as
        /// inventory items: its item rounds are never reported as reserve.</summary>
        public static int GetAmmoFamilyReserve(string familyId)
        {
            if (!TryResolve(familyId, out int index))
                return 0;

            try
            {
                WeaponAmmoType type = Families[index].Type;
                return AmmoStorage.UsesInventory(type) ? 0 : AmmoStorage.Get(type);
            }
            catch (Exception ex)
            {
                Warn("reserve read", ex);
                return 0;
            }
        }

        /// <summary>
        /// The per-family cap on what pickups, purchase deliveries and the starting reserve add
        /// (<c>int.MaxValue</c> when unlimited). It is configurable per family, so it is read rather
        /// than assumed. A reserve can sit above it: the cap limits only what is added.
        /// </summary>
        public static int GetAmmoFamilyCapacity(string familyId)
        {
            if (!TryResolve(familyId, out int index))
                return 0;

            try
            {
                return AmmoReserve.MaximumFor(Families[index].Type);
            }
            catch (Exception ex)
            {
                Warn("capacity read", ex);
                return 0;
            }
        }

        private static bool TryResolve(string familyId, out int index)
        {
            index = -1;
            if (string.IsNullOrWhiteSpace(familyId))
                return false;

            for (int i = 0; i < Families.Length; i++)
            {
                if (string.Equals(Families[i].Type.ToString(), familyId, StringComparison.Ordinal))
                {
                    index = i;
                    return true;
                }
            }

            return false;
        }

        private static void Warn(string what, Exception ex)
        {
            Plugin.Log?.LogWarning($"[ArmoryAmmoReserveApi] {what} failed safely: {ex.Message}");
        }
    }
}
