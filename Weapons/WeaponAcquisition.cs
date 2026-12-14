using System;
using System.Collections.Generic;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>How weapons are obtained: the <c>[Acquisition] Mode</c> key. <see cref="Custom"/>
    /// leaves it to each weapon's own 'Purchasable In Shop' and 'Spawns In Interiors'.</summary>
    internal enum AcquisitionMode
    {
        Shop,
        Found,
        Both,
        Custom,
    }

    /// <summary>One weapon's facts for <see cref="WeaponAcquisition"/>: whether it is enabled and its
    /// world bundle present, and its own shop and interior toggles and rarity.</summary>
    internal readonly struct WeaponAcquisitionInput
    {
        internal WeaponAcquisitionInput(bool enabled, bool bundlePresent, bool purchasableInShop,
            bool spawnsInInteriors, int interiorSpawnRarity)
        {
            Enabled = enabled;
            BundlePresent = bundlePresent;
            PurchasableInShop = purchasableInShop;
            SpawnsInInteriors = spawnsInInteriors;
            InteriorSpawnRarity = interiorSpawnRarity;
        }

        internal bool Enabled { get; }
        internal bool BundlePresent { get; }
        internal bool PurchasableInShop { get; }
        internal bool SpawnsInInteriors { get; }
        internal int InteriorSpawnRarity { get; }
    }

    /// <summary>
    /// Where a weapon can be obtained under an <see cref="AcquisitionMode"/>, and whether an
    /// ammunition family can. A disabled weapon or one whose world bundle is missing is never
    /// obtainable; a rarity of 0 or less is a fixed interior weight of 0. Names no Unity, BepInEx or
    /// DawnLib type.
    /// </summary>
    internal static class WeaponAcquisition
    {
        /// <summary>Whether the weapon is listed in the terminal store.</summary>
        internal static bool InShop(AcquisitionMode mode, in WeaponAcquisitionInput w) =>
            w.Enabled && w.BundlePresent
            && (mode == AcquisitionMode.Shop || mode == AcquisitionMode.Both
                || (mode == AcquisitionMode.Custom && w.PurchasableInShop));

        /// <summary>Whether the mode and the weapon's own toggle let it spawn as interior loot, whatever
        /// its rarity: an external weapon's own moon list may still give a moon its weight.</summary>
        internal static bool FindsAllowed(AcquisitionMode mode, in WeaponAcquisitionInput w) =>
            w.Enabled && w.BundlePresent
            && (mode == AcquisitionMode.Found || mode == AcquisitionMode.Both
                || (mode == AcquisitionMode.Custom && w.SpawnsInInteriors));

        /// <summary>Whether the weapon spawns as interior loot at its rarity on every moon.</summary>
        internal static bool FoundInInteriors(AcquisitionMode mode, in WeaponAcquisitionInput w) =>
            FindsAllowed(mode, w) && w.InteriorSpawnRarity > 0;

        internal static bool Obtainable(AcquisitionMode mode, in WeaponAcquisitionInput w) =>
            InShop(mode, w) || FoundInInteriors(mode, w);

        /// <summary>The weapon's interior spawn weight: its rarity while it spawns, else 0.</summary>
        internal static int InteriorWeight(AcquisitionMode mode, in WeaponAcquisitionInput w) =>
            FoundInInteriors(mode, w) ? w.InteriorSpawnRarity : 0;

        /// <summary>
        /// Whether <paramref name="family"/> can be bought or found: always for the hand-thrown
        /// Grenades and Molotovs, always for ShotgunShells while the vanilla shotgun shares the shell
        /// reserve, otherwise only while a weapon in <paramref name="weapons"/> that fires it is
        /// <see cref="Obtainable"/> under <paramref name="mode"/>, from its <paramref name="facts"/>.
        /// An index loop that allocates nothing: the store asks on every terminal redraw.
        /// </summary>
        internal static bool AmmoFamilyAvailable(WeaponAmmoType family, bool sharesVanillaShotgunReserve,
            AcquisitionMode mode, IReadOnlyList<WeaponConfig> weapons, Func<WeaponConfig, WeaponAcquisitionInput> facts)
        {
            if (family == WeaponAmmoType.Grenades
                || family == WeaponAmmoType.Molotovs
                || family == WeaponAmmoType.Flares
                || family == WeaponAmmoType.CryoGrenades)
            {
                return true;
            }
            if (family == WeaponAmmoType.ShotgunShells && sharesVanillaShotgunReserve)
                return true;
            if (weapons == null || facts == null)
                return false;

            for (int i = 0; i < weapons.Count; i++)
            {
                WeaponConfig weapon = weapons[i];
                if (weapon != null && weapon.AmmoType == family && Obtainable(mode, facts(weapon)))
                    return true;
            }

            return false;
        }
    }
}
