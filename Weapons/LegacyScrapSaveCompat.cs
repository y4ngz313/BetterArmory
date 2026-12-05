using System;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>What the ship-load patch does with a save, decided by
    /// <see cref="LegacyScrapSaveCompat.Decide"/>.</summary>
    internal enum LegacyScrapSaveDecision
    {
        /// <summary>The saved scrap values line up with the current scrap flags.</summary>
        None,

        /// <summary>The save holds exactly one extra value per legacy scrap weapon entry: a
        /// save written while those weapons were scrap.</summary>
        Shim,

        /// <summary>Any other count: vanilla loads the save unchanged and one warning names the
        /// counts.</summary>
        Mismatch,
    }

    /// <summary>How vanilla <c>StartOfRound.LoadShipGrabbableItems</c> treats one saved ship
    /// entry, judged from the item it names.</summary>
    internal enum LegacyScrapSaveEntry
    {
        /// <summary>Not scrap now; vanilla reads no scrap value for it.</summary>
        Plain,

        /// <summary>Scrap now; vanilla reads the next scrap value for it.</summary>
        Scrap,

        /// <summary>A legacy scrap weapon, not scrap now but saved as scrap before #660.</summary>
        LegacyWeapon,

        /// <summary>Vanilla throws before the scrap-value read (null item, null spawn prefab, or
        /// no <c>GrabbableObject</c> on it), which ends the whole load.</summary>
        Aborts,
    }

    /// <summary>
    /// Old-save compatibility for #660, which made legacy scrap weapons shop items
    /// (<c>Item.isScrap</c> false). Vanilla writes <c>shipScrapValues</c> as one packed list
    /// holding a value only for items that were scrap when saved, and reads it back with one
    /// running index over the items that are scrap at load time. A save written while those
    /// weapons were scrap therefore holds one value too many per weapon entry, and every scrap
    /// item after the first weapon would take its neighbour's value. When the counts prove that
    /// layout, the load patch treats those weapons as scrap for that one call.
    ///
    /// No Unity types, so <c>verification/ArmoryShopNameChecks</c> links this file and checks it.
    /// </summary>
    internal static class LegacyScrapSaveCompat
    {
        /// <summary>The grenade launcher's id; the weapon is removed, but older builds saved it as
        /// scrap.</summary>
        private const string GrenadeLauncherId = "grenade_launcher";

        /// <summary>Weapons that older builds saved as scrap (the vanilla-Shotgun clones) and that
        /// are not scrap now.</summary>
        internal static readonly string[] LegacyScrapWeaponIds =
        {
            WeaponCatalog.RevolverId,
            WeaponCatalog.HeavyShotgunId,
            WeaponCatalog.FlameThrowerId,
            GrenadeLauncherId,
        };

        internal static bool IsLegacyScrapWeapon(string configId)
        {
            if (string.IsNullOrEmpty(configId))
                return false;

            foreach (string id in LegacyScrapWeaponIds)
            {
                if (string.Equals(configId, id, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// <paramref name="savedScrapValues"/> is the length of the saved <c>shipScrapValues</c>;
        /// <paramref name="currentScrapEntries"/> is how many saved entries vanilla reads a value
        /// for under the current flags; <paramref name="legacyWeaponEntries"/> is how many saved
        /// entries are legacy scrap weapons.
        /// </summary>
        internal static LegacyScrapSaveDecision Decide(
            int savedScrapValues, int currentScrapEntries, int legacyWeaponEntries)
        {
            int extra = savedScrapValues - currentScrapEntries;
            if (extra == 0)
                return LegacyScrapSaveDecision.None;

            return legacyWeaponEntries > 0 && extra == legacyWeaponEntries
                ? LegacyScrapSaveDecision.Shim
                : LegacyScrapSaveDecision.Mismatch;
        }

        /// <summary>
        /// Counts the saved entries that reach vanilla's scrap-value read, under the same
        /// conditions as the vanilla loop. <paramref name="classify"/> is called only for an id
        /// that indexes the item list.
        /// </summary>
        internal static void CountEntries(
            int[] savedItemIds,
            int savedPositions,
            int itemCount,
            Func<int, LegacyScrapSaveEntry> classify,
            out int currentScrapEntries,
            out int legacyWeaponEntries)
        {
            currentScrapEntries = 0;
            legacyWeaponEntries = 0;

            for (int i = 0; i < savedItemIds.Length; i++)
            {
                int id = savedItemIds[i];

                // Vanilla's guard is `itemsList.Count >= id`: an id above the count is skipped.
                if (id > itemCount)
                    continue;

                // An id equal to the count, a negative id, or a missing position throws inside
                // that guard before the scrap read, which ends the load: no later entry reads a
                // value.
                if (id < 0 || id == itemCount || i >= savedPositions)
                    return;

                switch (classify(id))
                {
                    case LegacyScrapSaveEntry.Scrap:
                        currentScrapEntries++;
                        break;
                    case LegacyScrapSaveEntry.LegacyWeapon:
                        legacyWeaponEntries++;
                        break;
                    case LegacyScrapSaveEntry.Aborts:
                        return;
                }
            }
        }
    }
}
