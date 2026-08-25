using System;
using System.Collections.Generic;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Data-driven description of a consumed-on-grab reserve-ammo pickup.</summary>
    internal sealed class AmmoPickupConfig
    {
        public string Id;
        public string DisplayName;
        public WeaponAmmoType AmmoType;
        public string FilePrefix;
        public float TargetWorldSize;
        public int ScrapMinValue;
        public int ScrapMaxValue;

        internal int DefaultRoundsGranted;
        internal int DefaultScrapRarity = 18;
        internal Func<int> ReadRoundsGranted;
        internal Func<int> ReadScrapRarity;

        /// <summary>Body text of this pickup's terminal store INFO node (#269). Flavour first, then
        /// the one number a buyer actually needs.</summary>
        internal string ShopDescription;

        internal int RoundsGranted
        {
            get
            {
                try
                {
                    return Math.Max(0, ReadRoundsGranted != null ? ReadRoundsGranted() : DefaultRoundsGranted);
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning($"[Y4NGZAmmo] Could not read rounds config for {DisplayName}: {e.Message}");
                    return Math.Max(0, DefaultRoundsGranted);
                }
            }
        }

        internal int ScrapRarity
        {
            get
            {
                try
                {
                    return Math.Max(0, ReadScrapRarity != null ? ReadScrapRarity() : DefaultScrapRarity);
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning($"[Y4NGZAmmo] Could not read scrap rarity for {DisplayName}: {e.Message}");
                    return Math.Max(0, DefaultScrapRarity);
                }
            }
        }
    }

    internal static class AmmoPickupCatalog
    {
        internal const string ShotgunShellsBoxId = "shotgun_shells_box";
        internal const string PistolRoundsBoxId = "pistol_rounds_box";
        internal const string HeavyRoundsBoxId = "heavy_rounds_box";
        internal const string FuelTankId = "fuel_tank";
        internal const string GrenadeId = "grenade";

        internal static readonly AmmoPickupConfig ShotgunShellsBox = new AmmoPickupConfig
        {
            Id = ShotgunShellsBoxId,
            DisplayName = "Shotgun Shells",
            AmmoType = WeaponAmmoType.ShotgunShells,
            FilePrefix = "shotgun_shells",
            TargetWorldSize = 0.28f,
            ScrapMinValue = 8,
            ScrapMaxValue = 16,
            DefaultRoundsGranted = 4,
            DefaultScrapRarity = 18,
            ReadRoundsGranted = () => ArmoryContentConfig.RoundsPerBox(WeaponAmmoType.ShotgunShells, 4),
            ReadScrapRarity = () => ArmoryContentConfig.AmmoInteriorWeight(WeaponAmmoType.ShotgunShells, 18),
            ShopDescription =
                "Buckshot in a company-issue carton. Feeds the shell reserve every shotgun draws from.",
        };

        internal static readonly AmmoPickupConfig PistolRoundsBox = new AmmoPickupConfig
        {
            // Id and FilePrefix keep their "pistol_rounds" spelling on purpose: FilePrefix names
            // asset files on disk and Id is what a spawned scrap item persists as. Only the
            // player-facing DisplayName follows #148's retarget to the small-caliber family.
            Id = PistolRoundsBoxId,
            DisplayName = "Small Caliber Rounds",
            AmmoType = WeaponAmmoType.SmallCaliberRounds,
            FilePrefix = "pistol_rounds",
            TargetWorldSize = 0.22f,
            ScrapMinValue = 8,
            ScrapMaxValue = 16,
            DefaultRoundsGranted = 6,
            DefaultScrapRarity = 18,
            ReadRoundsGranted = () => ArmoryContentConfig.RoundsPerBox(WeaponAmmoType.SmallCaliberRounds, 6),
            ReadScrapRarity = () => ArmoryContentConfig.AmmoInteriorWeight(WeaponAmmoType.SmallCaliberRounds, 18),
            ShopDescription =
                "Mixed small-calibre cartridges. Serves the revolver and the pistol from one reserve.",
        };

        /// <summary>
        /// Added 2026-08-06. <see cref="WeaponAmmoType.HeavyCaliberRounds"/> (MX16A4 + Kar98K) had
        /// an enum value, a reserve field, a P-menu label and config keys but NO pickup item, so the
        /// dev grant-on-equip was its only source. The visual reuses the SAME provided AmmoBoxes pack
        /// the other two boxes came from: identical box geometry (the shipped `shotgun_shells.mesh`
        /// and `pistol_rounds.mesh` are the same topology, triangles and UVs — only the texture
        /// differs), with the pack's unused `Browning` diffuse for a third, readable colour language
        /// (red = shells, black/brass = small caliber, yellow/gold = heavy caliber).
        /// </summary>
        internal static readonly AmmoPickupConfig HeavyRoundsBox = new AmmoPickupConfig
        {
            Id = HeavyRoundsBoxId,
            DisplayName = "Heavy Caliber Rounds",
            AmmoType = WeaponAmmoType.HeavyCaliberRounds,
            FilePrefix = "heavy_rounds",
            TargetWorldSize = 0.26f,
            ScrapMinValue = 8,
            ScrapMaxValue = 16,
            DefaultRoundsGranted = 10,
            DefaultScrapRarity = 18,
            ReadRoundsGranted = () => ArmoryContentConfig.RoundsPerBox(WeaponAmmoType.HeavyCaliberRounds, 10),
            ReadScrapRarity = () => ArmoryContentConfig.AmmoInteriorWeight(WeaponAmmoType.HeavyCaliberRounds, 18),
            ShopDescription =
                "Belted rifle brass. The only thing the assault rifle and the bolt-action will eat.",
        };

        internal static readonly AmmoPickupConfig FuelTank = new AmmoPickupConfig
        {
            Id = FuelTankId,
            DisplayName = "Fuel Tank",
            AmmoType = WeaponAmmoType.Fuel,
            FilePrefix = "fuel_tank",
            TargetWorldSize = 0.55f,
            ScrapMinValue = 8,
            ScrapMaxValue = 16,
            DefaultRoundsGranted = 100,
            DefaultScrapRarity = 18,
            ReadRoundsGranted = () => ArmoryContentConfig.RoundsPerBox(WeaponAmmoType.Fuel, 100),
            ReadScrapRarity = () => ArmoryContentConfig.AmmoInteriorWeight(WeaponAmmoType.Fuel, 18),
            ShopDescription =
                "Pressurised accelerant. Tops the flame thrower's tank back up out in the field.",
        };

        // The Crossbow Bolt pickup was removed with its weapon on 2026-08-04 (#150).

        // The Grenade pickup was UNREGISTERED on 2026-08-22 (#283) alongside the grenade launcher
        // and the hand-throw ability, pending a rebalance. Nothing is deleted: the config, the
        // prop bundle and the projectile all stay, and the pickup is absent from the shipped set
        // only because <see cref="All"/> no longer yields it — which also removes its shop listing,
        // its interior spawn weight and its "Ammo: Grenades" config section, since each of those
        // iterates this catalog. Re-enabling it is one `yield return` in All().
        internal static readonly AmmoPickupConfig Grenade = new AmmoPickupConfig
        {
            Id = GrenadeId,
            DisplayName = "Grenade",
            AmmoType = WeaponAmmoType.Grenades,
            FilePrefix = "grenade",
            TargetWorldSize = 0.20f,
            ScrapMinValue = 18,
            ScrapMaxValue = 32,
            DefaultRoundsGranted = 1,
            // 12, not the field's 18: the grenade's rarity has always been bound lower, and before
            // #269 that number lived only in the config default, never in DefaultScrapRarity - which
            // made the fallback silently disagree with the shipped value.
            DefaultScrapRarity = 12,
            ReadRoundsGranted = () => ArmoryContentConfig.RoundsPerBox(WeaponAmmoType.Grenades, 1),
            ReadScrapRarity = () => ArmoryContentConfig.AmmoInteriorWeight(WeaponAmmoType.Grenades, 12),
            ShopDescription =
                "One fragmentation grenade. Throw it by hand, or load it into the launcher.",
        };

        internal static IEnumerable<AmmoPickupConfig> All()
        {
            yield return ShotgunShellsBox;
            yield return PistolRoundsBox;
            yield return HeavyRoundsBox;
            yield return FuelTank;
            // The CrossbowBolt pickup was removed here on 2026-08-04 (#150).
            // The Grenade pickup left the registered set on 2026-08-22 (#283) — see its config
            // above. Restoring one line here is the whole re-enable.
        }

        internal static AmmoPickupConfig ById(string id)
        {
            foreach (AmmoPickupConfig config in All())
            {
                if (string.Equals(config.Id, id, StringComparison.Ordinal))
                    return config;
            }

            return ShotgunShellsBox;
        }
    }
}
