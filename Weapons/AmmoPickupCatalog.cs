using System;
using System.Collections.Generic;
using UnityEngine;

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

        internal bool IsThrowable => IsThrowableFamily(AmmoType);

        internal static bool IsThrowableFamily(WeaponAmmoType type) =>
            type == WeaponAmmoType.Grenades
            || type == WeaponAmmoType.Molotovs
            || type == WeaponAmmoType.Flares
            || type == WeaponAmmoType.CryoGrenades;

        internal int DefaultRoundsGranted;
        internal int DefaultScrapRarity = 18;
        internal Func<int> ReadRoundsGranted;

        /// <summary>Body text of this pickup's terminal store INFO node (#269). Flavour first, then
        /// the one number a buyer actually needs.</summary>
        internal string ShopDescription;

        /// <summary>
        /// The held pose: the player body animator bool set while the pickup is in hand
        /// (<c>Item.grabAnim</c>; empty is vanilla's one-handed hold), whether the body keeps both
        /// arms on it (<c>Item.twoHandedAnimation</c>; <c>Item.twoHanded</c> stays false, so the
        /// player can still switch slots and grab other items), and where the pickup sits on the
        /// hand's item holder in that pose. The registry converts this glove contact to the
        /// floor-pivot offset after fitting the model. A HoldForward offset is already root-relative.
        /// Vanilla applies the same pair to the first-person and the third-person holder.
        /// </summary>
        internal string HoldAnimation = string.Empty;
        internal bool HoldTwoHandedAnimation;
        internal Vector3 HoldPositionOffset;
        internal Vector3 HoldRotationOffset;

        internal int RoundsGranted =>
            IsThrowable ? 1 : Math.Max(0, ReadRoundsGranted != null ? ReadRoundsGranted() : DefaultRoundsGranted);
    }

    internal static class AmmoPickupCatalog
    {
        // Shared near corner of the cartons in the vanilla HoldOneHandedItem clip, measured
        // against both the local and server holder. The other edges grow away from the glove.
        private static readonly Vector3 CartonContact = new Vector3(0.0471f, 0.0294f, 0.0411f);
        private static readonly Vector3 CartonRotation = new Vector3(4.7f, 93.45f, -112.96f);

        internal const string ShotgunShellsBoxId = "shotgun_shells_box";
        internal const string PistolRoundsBoxId = "pistol_rounds_box";
        internal const string HeavyRoundsBoxId = "heavy_rounds_box";
        internal const string FuelTankId = "fuel_tank";
        internal const string GrenadeId = "grenade";
        internal const string MolotovId = "molotov";
        internal const string FlareId = "flare";
        internal const string CryoGrenadeId = "cryo_grenade";
        internal const string RocketCrateId = "rocket_crate";
        internal const string GrenadeRoundsBoxId = "grenade_rounds_box";
        internal const string NetCartridgesBoxId = "net_cartridges_box";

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
            ShopDescription =
                "Buckshot in a company-issue carton. Feeds the shell reserve every shotgun draws from.",
            HoldAnimation = string.Empty,
            HoldTwoHandedAnimation = false,
            HoldPositionOffset = CartonContact,
            HoldRotationOffset = CartonRotation,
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
            ShopDescription =
                "Mixed small-calibre cartridges. Serves the revolver and the pistol from one reserve.",
            HoldAnimation = string.Empty,
            HoldTwoHandedAnimation = false,
            HoldPositionOffset = CartonContact,
            HoldRotationOffset = CartonRotation,
        };

        /// <summary>
        /// Added 2026-08-06. <see cref="WeaponAmmoType.HeavyCaliberRounds"/> (MX16A4 + Kar98K) had
        /// an enum value, a reserve field, a P-menu label and config keys but NO pickup item, so the
        /// dev grant-on-equip was its only source. The visual reuses the SAME provided AmmoBoxes pack
        /// the other two boxes came from: identical box geometry (the shipped `shotgun_shells.mesh`
        /// and `pistol_rounds.mesh` are the same topology, triangles and UVs — only the texture
        /// differs), with the pack's unused `Browning` diffuse for a third, readable colour language
        /// (red = shells, black/brass = small caliber, yellow/gold = rifle rounds).
        /// </summary>
        internal static readonly AmmoPickupConfig HeavyRoundsBox = new AmmoPickupConfig
        {
            Id = HeavyRoundsBoxId,
            DisplayName = "Rifle Rounds",
            AmmoType = WeaponAmmoType.HeavyCaliberRounds,
            FilePrefix = "heavy_rounds",
            TargetWorldSize = 0.26f,
            ScrapMinValue = 8,
            ScrapMaxValue = 16,
            DefaultRoundsGranted = 10,
            DefaultScrapRarity = 18,
            ReadRoundsGranted = () => ArmoryContentConfig.RoundsPerBox(WeaponAmmoType.HeavyCaliberRounds, 10),
            ShopDescription =
                "Belted rifle brass. The only thing the assault rifle and the bolt-action will eat.",
            HoldAnimation = string.Empty,
            HoldTwoHandedAnimation = false,
            HoldPositionOffset = CartonContact,
            HoldRotationOffset = CartonRotation,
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
            ShopDescription =
                "Pressurised accelerant. Tops the flamethrower's tank back up out in the field.",
            HoldAnimation = "HoldForward",
            HoldTwoHandedAnimation = true,
            HoldPositionOffset = new Vector3(0.11f, -0.15f, 0.11f),
            HoldRotationOffset = new Vector3(90f, 0f, 0f),
        };

        // The Crossbow Bolt pickup was removed with its weapon on 2026-08-04 (#150).

        // The hand grenade: one grenade per pickup, banked into the throwable reserve and thrown
        // with the throw key.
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
            ShopDescription =
                "One fragmentation grenade. Throw it by hand.",
            HoldPositionOffset = new Vector3(0.0224f, 0.1218f, -0.0686f),
            HoldRotationOffset = new Vector3(10.5f, 37.2f, -166.4f),
        };

        /// <summary>
        /// The molotov (#543): one bottle per pickup, banked into the throwable reserve and thrown
        /// with the throw key like the grenade, at the grenade's rarity and scrap value. The visual
        /// is the molotov bundle's <c>BA_Molotov_World</c> bottle (<see cref="AmmoPickupRegistry"/>);
        /// <c>FilePrefix</c> and <c>TargetWorldSize</c> also size the rifle-rounds box that stands in
        /// when that bundle is missing.
        /// </summary>
        internal static readonly AmmoPickupConfig Molotov = new AmmoPickupConfig
        {
            Id = MolotovId,
            DisplayName = "Molotov Cocktail",
            AmmoType = WeaponAmmoType.Molotovs,
            FilePrefix = "heavy_rounds", // fallback box only, when the molotov bundle is missing
            TargetWorldSize = 0.28f,
            ScrapMinValue = 18,
            ScrapMaxValue = 32,
            DefaultRoundsGranted = 1,
            DefaultScrapRarity = 12,
            ShopDescription =
                "One bottle of fire. It bursts into a burning pool where it lands.",
            HoldPositionOffset = new Vector3(0.0562f, 0.1247f, -0.0179f),
            HoldRotationOffset = new Vector3(-44.5f, -11.1f, -73.7f),
        };

        /// <summary>
        /// Road Flares: one flare per pickup, banked into the throwable reserve. Casts permanent
        /// pure-red light and smoke for the whole round wherever it settles.
        /// </summary>
        internal static readonly AmmoPickupConfig Flare = new AmmoPickupConfig
        {
            Id = FlareId,
            DisplayName = "Road Flares",
            AmmoType = WeaponAmmoType.Flares,
            FilePrefix = "pistol_rounds", // fallback box only
            TargetWorldSize = 0.24f,
            ScrapMinValue = 12,
            ScrapMaxValue = 22,
            DefaultRoundsGranted = 1,
            DefaultScrapRarity = 16,
            ShopDescription =
                "One magnesium road flare. Throw to mark corridors with permanent red light for the round.",
            HoldPositionOffset = new Vector3(0.04777f, 0.07874f, -0.04313f),
            HoldRotationOffset = new Vector3(-42.61f, 35.88f, -86.92f),
        };

        /// <summary>
        /// Cryo Grenade: one cryogenic canister per pickup, banked into the throwable reserve.
        /// Freezes creatures and players solid (2x damage taken; shatters frozen monsters on death)
        /// and coats the floor in slippery ice.
        /// </summary>
        internal static readonly AmmoPickupConfig CryoGrenade = new AmmoPickupConfig
        {
            Id = CryoGrenadeId,
            DisplayName = "Cryo Grenade",
            AmmoType = WeaponAmmoType.CryoGrenades,
            FilePrefix = "grenade", // fallback only
            TargetWorldSize = 0.22f,
            ScrapMinValue = 22,
            ScrapMaxValue = 38,
            DefaultRoundsGranted = 1,
            DefaultScrapRarity = 10,
            ShopDescription =
                "One cryogenic grenade. Freezes targets solid for 2x damage, shatters frozen kills, and coats the floor in ice.",
            HoldPositionOffset = new Vector3(0.02603f, 0.08412f, -0.04913f),
            HoldRotationOffset = new Vector3(28.45f, 47.85f, -82.39f),
        };

        /// <summary>
        /// The RPG-7's rocket (#531). One pickup is one rocket: the name is the singular "Rocket",
        /// whose first word differs from every other weapon and pickup for vanilla terminal matching
        /// ("RPG-7" owns the launcher; the family keeps its own "Rockets" name). The visual is the
        /// bundled <c>BA_RPG7_Rocket</c>, the same mesh seated in the launcher, at its native length
        /// (<see cref="AmmoPickupRegistry"/>); <c>FilePrefix</c> and <c>TargetWorldSize</c> only size
        /// the rifle-rounds box that stands in when the RPG-7 world bundle is missing.
        /// Rarity and scrap value follow the Grenade's explosive tier rather than the bullet boxes'.
        /// </summary>
        internal static readonly AmmoPickupConfig RocketCrate = new AmmoPickupConfig
        {
            Id = RocketCrateId,
            DisplayName = "Rocket",
            AmmoType = WeaponAmmoType.Rockets,
            FilePrefix = "heavy_rounds", // fallback box only, when the RPG-7 world bundle is missing
            TargetWorldSize = 0.30f,
            ScrapMinValue = 18,
            ScrapMaxValue = 32,
            DefaultRoundsGranted = 1,
            DefaultScrapRarity = 12,
            ReadRoundsGranted = () => ArmoryContentConfig.RoundsPerBox(WeaponAmmoType.Rockets, 1),
            ShopDescription =
                "One high-explosive rocket, and the only thing the RPG-7 will fire.",
            HoldAnimation = "HoldForward",
            HoldTwoHandedAnimation = true,
            HoldPositionOffset = new Vector3(0.11f, -0.08f, 0.38f),
            HoldRotationOffset = new Vector3(-15f, 0f, 0f),
        };

        /// <summary>
        /// 40mm Grenade Rounds pack for the MGL-6 Grenade Launcher (separate from hand-thrown
        /// Grenades). First word "40mm" stays unique in the terminal store.
        /// </summary>
        internal static readonly AmmoPickupConfig GrenadeRoundsBox = new AmmoPickupConfig
        {
            Id = GrenadeRoundsBoxId,
            DisplayName = "40mm Grenade Rounds",
            AmmoType = WeaponAmmoType.GrenadeRounds,
            FilePrefix = "heavy_rounds", // fallback box when world bundle is missing
            TargetWorldSize = 0.28f,
            ScrapMinValue = 18,
            ScrapMaxValue = 34,
            DefaultRoundsGranted = 6,
            DefaultScrapRarity = 12,
            ReadRoundsGranted = () => ArmoryContentConfig.RoundsPerBox(WeaponAmmoType.GrenadeRounds, 6),
            ShopDescription =
                "Six 40mm high-explosive grenade rounds for the MGL-6 Grenade Launcher.",
            HoldAnimation = string.Empty,
            HoldTwoHandedAnimation = false,
            HoldPositionOffset = CartonContact,
            HoldRotationOffset = CartonRotation,
        };

        /// <summary>
        /// Refillable Snare Cartridges pack for the pneumatic Net Gun. First word "Snare" stays
        /// unique in the terminal store alongside "Net Gun".
        /// </summary>
        internal static readonly AmmoPickupConfig NetCartridgesBox = new AmmoPickupConfig
        {
            Id = NetCartridgesBoxId,
            DisplayName = "Snare Cartridges",
            AmmoType = WeaponAmmoType.NetCartridges,
            FilePrefix = "shotgun_shells",
            TargetWorldSize = 0.24f,
            ScrapMinValue = 12,
            ScrapMaxValue = 24,
            DefaultRoundsGranted = 2,
            DefaultScrapRarity = 14,
            ReadRoundsGranted = () => ArmoryContentConfig.RoundsPerBox(WeaponAmmoType.NetCartridges, 2),
            ShopDescription =
                "Two weighted pneumatic snare cartridges for the Net Gun.",
            HoldAnimation = string.Empty,
            HoldTwoHandedAnimation = false,
            HoldPositionOffset = CartonContact,
            HoldRotationOffset = CartonRotation,
        };

        internal static IEnumerable<AmmoPickupConfig> All()
        {
            yield return ShotgunShellsBox;
            yield return PistolRoundsBox;
            yield return HeavyRoundsBox;
            yield return FuelTank;
            // The CrossbowBolt pickup was removed here on 2026-08-04 (#150).
            yield return Grenade; // #543
            yield return Molotov; // #543
            yield return Flare;
            yield return CryoGrenade;
            yield return RocketCrate; // #531
            yield return GrenadeRoundsBox;
            yield return NetCartridgesBox;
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
