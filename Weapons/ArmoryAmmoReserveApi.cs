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
        /// <see cref="AmmoPickupCatalog"/>, so a family that leaves the shipped set has to leave
        /// here too or the panel keeps drawing a row for a reserve nothing can fill: the GRENADES
        /// row went on 2026-08-22 with the grenade pickup and the hand-throw ability (#283). The
        /// labels are user-visible and live here with the families they name.
        /// </summary>
        private static readonly (WeaponAmmoType Type, string Label)[] Families =
        {
            (WeaponAmmoType.ShotgunShells, "SHOTGUN SHELLS"),
            (WeaponAmmoType.Fuel, "FLAMETHROWER PROPELLANT"),
            (WeaponAmmoType.SmallCaliberRounds, "SMALL CALIBER ROUNDS"),
            (WeaponAmmoType.HeavyCaliberRounds, "HEAVY CALIBER ROUNDS"),
        };

        private static readonly string[] NoIds = new string[0];

        /// <summary>Family ids in display order.</summary>
        public static string[] GetAmmoFamilyIds()
        {
            try
            {
                var ids = new List<string>(Families.Length);
                for (int i = 0; i < Families.Length; i++)
                    ids.Add(Families[i].Type.ToString());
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

        /// <summary>The local player's banked rounds for a family, or 0.</summary>
        public static int GetAmmoFamilyReserve(string familyId)
        {
            if (!TryResolve(familyId, out int index))
                return 0;

            try
            {
                return AmmoReserve.Get(Families[index].Type);
            }
            catch (Exception ex)
            {
                Warn("reserve read", ex);
                return 0;
            }
        }

        /// <summary>
        /// The per-family cap the reserve clamps to. Every shipped family is now effectively
        /// unbounded by default — the one family that carried a cap the player met in practice
        /// left the set in #283 — but the cap is configurable per family, so this is still read
        /// rather than assumed.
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
