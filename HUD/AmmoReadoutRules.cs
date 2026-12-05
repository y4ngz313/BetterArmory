using System;
using System.Collections.Generic;
using Y4NGZUpgrades.Weapons;

namespace Y4NGZUpgrades.HUD
{
    /// <summary>What a held item's loaded count means to a player, shared by the ammo counter and the hotbar feed.</summary>
    internal enum AmmoReadoutKind
    {
        /// <summary>No ammo readout at all: not a Better Armory item, or a weapon without limited ammunition.</summary>
        None,
        /// <summary>A native gun's magazine.</summary>
        Magazine,
        /// <summary>The Flamethrower clone's tank, held in the vanilla shotgun's shell count.</summary>
        FuelTank,
        /// <summary>The chainsaw's rev meter.</summary>
        RevMeter,
        /// <summary>The extinguisher's charge meter; the hotbar bar reads it as a percentage.</summary>
        ChargeMeter,
        /// <summary>A ShotgunItem that is not Better Armory's.</summary>
        StockShotgun,
    }

    /// <summary>Engine-free rules behind <c>AmmoReadout</c>: which readout a native weapon owns, and what the hotbar feed answers.</summary>
    internal static class AmmoReadoutRules
    {
        /// <summary>The percent scale: the capacity the hotbar feed answers for a charge meter, whose rounds are <see cref="ExtinguisherRules.Percent"/>.</summary>
        internal const int PercentScale = 100;

        /// <summary>The readout a native weapon owns, from its config alone.</summary>
        internal static AmmoReadoutKind OfNative(WeaponConfig config)
        {
            if (config == null)
                return AmmoReadoutKind.None;

            // A melee native has no magazine to show (its MagazineSize is a placeholder), so it
            // is the rev meter or nothing; it never falls through to magazine / reserve.
            if (config.FireMode == WeaponFireMode.Melee)
                return AmmoReadoutKind.RevMeter;

            // An extinguisher shows its finite charge in the same meter, headed TANK; its
            // magazine is that charge in fixed units, which the hotbar feed answers as a percentage.
            if (config.FireMode == WeaponFireMode.ExtinguisherStream)
                return AmmoReadoutKind.ChargeMeter;

            // A melee swing native has no magazine and no meter: no ammo panel, whatever
            // HidesMagazineHud says.
            if (config.FireMode == WeaponFireMode.MeleeSwing)
                return AmmoReadoutKind.None;

            // Weapons without limited ammunition keep the counter hidden.
            if (config.HidesMagazineHud)
                return AmmoReadoutKind.None;

            return AmmoReadoutKind.Magazine;
        }

        /// <summary>
        /// The hotbar ammo bar's answer by kind: true for a magazine or a fuel tank of at least one round
        /// (<paramref name="rounds"/> the loaded count, <paramref name="capacity"/> the size) and for
        /// the extinguisher's charge meter of at least one unit of size (the charge as a percentage of
        /// <see cref="PercentScale"/>, 0 only when empty). The reserve answers through
        /// <see cref="TryHotbarSpareFamily"/>, the chainsaw in hand through <c>ChainsawRules.TryHotbarMeter</c>,
        /// and the stock shotgun's loaded shells are left to Y4NGZUI's own rule.
        /// </summary>
        internal static bool TryHotbarAmmo(AmmoReadoutKind kind, int loaded, int size, out int rounds, out int capacity)
        {
            if (size >= 1)
            {
                if (AnswersLoadedCount(kind))
                {
                    rounds = loaded;
                    capacity = size;
                    return true;
                }

                if (kind == AmmoReadoutKind.ChargeMeter)
                {
                    rounds = ExtinguisherRules.Percent(loaded);
                    capacity = PercentScale;
                    return true;
                }
            }

            rounds = 0;
            capacity = 0;
            return false;
        }

        /// <summary>
        /// The reserve family the hotbar's spare reads: a magazine's and a fuel tank's own
        /// <paramref name="ammoType"/>, and <see cref="WeaponAmmoType.ShotgunShells"/> for a stock
        /// shotgun while the shared shell pool shows it (<paramref name="stockShotgunShown"/>); false
        /// for any other kind.
        /// </summary>
        internal static bool TryHotbarSpareFamily(
            AmmoReadoutKind kind, bool stockShotgunShown, WeaponAmmoType ammoType, out WeaponAmmoType family)
        {
            if (AnswersLoadedCount(kind))
            {
                family = ammoType;
                return true;
            }

            bool shells = kind == AmmoReadoutKind.StockShotgun && stockShotgunShown;
            family = shells ? WeaponAmmoType.ShotgunShells : default;
            return shells;
        }

        /// <summary>The hotbar's spare count for a raw reserve count, floored at 0: a damaged save file
        /// can hold a negative count, and <c>AmmoReserveData.Get</c> returns the raw field.</summary>
        internal static int HotbarSpareCount(int reserve) => Math.Max(0, reserve);

        /// <summary>A magazine and a fuel tank: the kinds that answer a loaded count and their own reserve.</summary>
        private static bool AnswersLoadedCount(AmmoReadoutKind kind) =>
            kind == AmmoReadoutKind.Magazine || kind == AmmoReadoutKind.FuelTank;
    }
}
