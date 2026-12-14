using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using BetterArmory;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Per-weapon settings, one section per <see cref="WeaponCatalog"/> entry.
    ///
    /// Native weapons get the full set. The one cloned weapon, the flamethrower, gets only the
    /// knobs that reach a real seam on the clone path — see
    /// <see cref="ArmoryContentConfig"/> for the list of what is deliberately absent and why.
    /// A null entry means "this weapon does not expose that knob", never "read zero".
    /// </summary>
    internal sealed class WeaponContentSettings
    {
        internal HostSetting<bool> Enabled;
        internal HostSetting<bool> PurchasableInShop;
        internal HostSetting<int> ShopPrice;
        internal HostSetting<bool> SpawnsInInteriors;
        internal HostSetting<int> InteriorSpawnRarity;
        internal HostSetting<int> ScrapValue;

        /// <summary>Vanilla enemy "force", authored directly (#286). Native weapons only.</summary>
        internal HostSetting<int> EnemyDamageNear;
        internal HostSetting<int> EnemyDamageFar;

        /// <summary>Flat enemy force in shovel blows, bound INSTEAD of the near/far pair on a weapon
        /// whose catalog sets <see cref="WeaponConfig.EnemyForce"/> (the X18, #675).</summary>
        internal HostSetting<float> EnemyForce;

        /// <summary>Per-shot enemy force caps by vanilla distance band, on a weapon whose catalog sets
        /// <see cref="WeaponConfig.EnemyShotForceCapNear"/> (the Heavy Shotgun, #675).</summary>
        internal HostSetting<int> EnemyForceCapNear, EnemyForceCapMid, EnemyForceCapFar;

        /// <summary>Friendly-fire damage in player HP (#286). Native weapons only.</summary>
        internal HostSetting<int> PlayerDamageNear;
        internal HostSetting<int> PlayerDamageFar;

        internal HostSetting<int> MagazineSize;
        internal HostSetting<float> FireCadenceMultiplier;
        internal HostSetting<float> SpreadMultiplier;
        internal HostSetting<float> Weight;
        internal HostSetting<bool> TwoHanded;

        /// <summary>Flamethrower only (#286): the stream driver resolves its own damage on its own
        /// tick and never enters the shared ballistics path, so it gets its own keys instead of the
        /// near/far curves: the creature rate and, since #675 D7, the stream's player burn (damage
        /// and interval). Null on every other weapon.</summary>
        internal HostSetting<float> FlameEnemyDamagePerSecond;
        internal HostSetting<int> FlamePlayerDamage;
        internal HostSetting<float> FlamePlayerDamageIntervalSeconds;

        /// <summary>Rocket weapons only (#531): blast tuning bound inside the weapon's
        /// own section, applied onto <see cref="WeaponConfig.Rocket"/>. Null on every weapon whose
        /// <see cref="WeaponConfig.Rocket"/> is null.</summary>
        internal HostSetting<float> ExplosionKillRange;
        internal HostSetting<float> ExplosionDamageRange;
        internal HostSetting<int> ExplosionPlayerDamage;
        internal HostSetting<int> DirectHitEnemyDamage;
        internal HostSetting<bool> RocketSelfDamage;
        internal HostSetting<float> ExplosionNoiseRange;
        internal HostSetting<float> ExplosionNoiseLoudness;

        /// <summary>Chainsaw weapons only (#531): rev, pull and contact tuning bound inside the
        /// weapon's own section, applied onto <see cref="WeaponConfig.Chainsaw"/>. Null on every
        /// weapon whose <see cref="WeaponConfig.Chainsaw"/> is null.</summary>
        internal HostSetting<float> RevBudgetSeconds;
        internal HostSetting<float> PullDurationSeconds;
        internal HostSetting<float> DamageTickInterval;
        internal HostSetting<int> EnemyDamagePerTick;
        internal HostSetting<int> PlayerDamagePerTick;
        internal HostSetting<float> PullFailChance;
        internal HostSetting<int> PullsToStart;

        /// <summary>Melee swing weapons only (#675): hit and cadence tuning bound inside the
        /// weapon's own section, applied onto <see cref="WeaponConfig.MeleeSwing"/>. Null on every
        /// weapon whose <see cref="WeaponConfig.MeleeSwing"/> is null.</summary>
        internal HostSetting<float> MeleeEnemyForce;
        internal HostSetting<float> MeleeSwingCadenceSeconds;
        internal HostSetting<int> MeleePlayerDamage;

        /// <summary>Extinguisher weapons only (#675): charge, cone and slow tuning bound inside the
        /// weapon's own section, applied onto <see cref="WeaponConfig.Extinguisher"/>. Null on every
        /// weapon whose <see cref="WeaponConfig.Extinguisher"/> is null.</summary>
        internal HostSetting<float> ExtinguisherChargeSeconds;
        internal HostSetting<float> ExtinguisherRangeMetres;
        internal HostSetting<float> ExtinguisherSlowMultiplier;
        internal HostSetting<float> ExtinguisherSlowSeconds;
        internal HostSetting<bool> ExtinguisherBlindEnabled;
        internal HostSetting<float> ExtinguisherBlindSeconds;

        /// <summary>40mm Grenade Launcher tuning bound inside its own section.</summary>
        internal HostSetting<float> GrenadeArmingDistance;
        internal HostSetting<float> GrenadeFallbackFuse;
        internal HostSetting<float> GrenadeKillRange;
        internal HostSetting<float> GrenadeDamageRange;
        internal HostSetting<int> GrenadePlayerDamage;
        internal HostSetting<int> GrenadeDirectHitEnemyDamage;
        internal HostSetting<bool> GrenadeSelfDamage;

        /// <summary>Pneumatic Net Gun tuning bound inside its own section.</summary>
        internal HostSetting<float> NetRangeMeters;
        internal HostSetting<float> NetEnemyDurationSeconds;
        internal HostSetting<float> NetPlayerBreakSeconds;
        internal HostSetting<float> NetPlayerSlowMultiplier;

        /// <summary>Ballistic Riot Shield tuning bound inside its own section.</summary>
        internal HostSetting<float> ShieldBlockHalfAngleDegrees;
        internal HostSetting<float> ShieldBracedMoveMultiplier;
        internal HostSetting<float> ShieldBracedTurnMultiplier;
        internal HostSetting<float> ShieldKnockbackScale;
        internal HostSetting<float> ShieldStaminaDrainScale;
        internal HostSetting<float> ShieldBashCooldownSeconds;
    }

    /// <summary>Per-ammo-family settings, one section per <see cref="WeaponAmmoType"/>.</summary>
    internal sealed class AmmoFamilySettings
    {
        internal HostSetting<bool> PurchasableInShop;
        internal HostSetting<int> ShopPrice;
        internal HostSetting<int> RoundsPerBox;
        internal HostSetting<bool> SpawnsInInteriors;
        internal HostSetting<int> InteriorSpawnRarity;
        internal HostSetting<int> MaxReservePerPlayer;
        internal HostSetting<int> StartingReserve;

        /// <summary>Shotgun shells only; null on every other family.</summary>
        internal HostSetting<bool> VanillaShotgunSharesReserve;

        /// <summary>Shotgun shells only; opt into owner-local shell conversion and reserve-only reloads (#680).</summary>
        internal HostSetting<bool> VanillaShellsBecomeReserve;

        /// <summary>Shotgun shells only; reserve grant per vanilla shell before upgrade scaling (#680).</summary>
        internal HostSetting<int> RoundsPerVanillaShell;
    }

    /// <summary>
    /// The weapon and ammunition content surface (#269, phase 4 of the split in #264).
    ///
    /// <b>Defaults are the shipped Better Armory experience.</b> Damage, magazine and weight come
    /// off the <see cref="WeaponConfig"/> the section is generated from; shop prices come from its
    /// <see cref="WeaponConfig.ShopPrice"/>, scrap values from its <see cref="WeaponConfig.CreditsWorth"/>;
    /// ammo rarities are 18/18/18/18/12 and the reserve caps are <see cref="DefaultMaxReserve"/>.
    ///
    /// <c>[Acquisition] Mode</c> defaults to Both: every weapon is sold and found. Each weapon's own
    /// "Purchasable In Shop" (ON) and "Spawns In Interiors" (OFF except for the Portal Gun) apply
    /// only under Custom. Ammunition families' shop and interior toggles default ON, and a family
    /// follows its weapons. Existing config files are untouched: BepInEx only writes a default for a
    /// key the file does not define, so previously configured shop and interior-spawn values are
    /// preserved.
    ///
    /// <b>Where the values land.</b> <see cref="ApplyToCatalogs"/> writes the gameplay numbers back
    /// onto the shared <see cref="WeaponConfig"/> instances: first during plugin Awake, BEFORE any
    /// registry builds a prefab or an <c>Item</c>, then again whenever the values in use change,
    /// and the registries copy each pass into what they built. That is deliberate: roughly forty
    /// call sites read <c>config.MagazineSize</c>, <c>config.EnemyDamageClose</c> and friends across
    /// ballistics, reload, save/load and the HUD, and routing each of them through a config lookup
    /// would put a dictionary probe on per-shot paths and invite exactly the static-initialiser
    /// ordering fault this method avoids by construction.
    ///
    /// <b>Host authority.</b> Every gameplay key here is a <see cref="HostSetting{T}"/>: in a lobby
    /// each client plays with the host's value (<see cref="ArmoryHostSettings"/>), in memory only,
    /// so every player agrees on magazines, cadence, spread, weight, prices and reserve caps, and a
    /// client's own file is never written. Presentation keys stay each player's own.
    /// </summary>
    internal static class ArmoryContentConfig
    {
        internal const string ShopSection = "Shop";
        internal const string HudSection = "HUD";

        /// <summary>Interior spawn rarity a weapon uses while its interior-loot toggle is on.</summary>
        internal const int DefaultWeaponInteriorRarity = 8;

        private static readonly Dictionary<string, WeaponContentSettings> Weapons =
            new Dictionary<string, WeaponContentSettings>(StringComparer.Ordinal);

        /// <summary>Every weapon bound here, in bind order: Better Armory's own at <see cref="Bind"/>,
        /// each external one at its registration. The ammo families' check walks it by index.</summary>
        private static readonly List<WeaponConfig> BoundWeapons = new List<WeaponConfig>();

        /// <summary><see cref="AcquisitionInput"/> as a delegate made once, so the store's redraw-time
        /// family check allocates nothing.</summary>
        private static readonly Func<WeaponConfig, WeaponAcquisitionInput> AcquisitionFacts = AcquisitionInput;

        private static readonly Dictionary<WeaponAmmoType, AmmoFamilySettings> AmmoFamilies =
            new Dictionary<WeaponAmmoType, AmmoFamilySettings>();

        /// <summary>Each weapon's authored spread, rate of fire and shot cooldown, taken before the
        /// first pass folds a multiplier in, so every pass multiplies the authored value.</summary>
        private static readonly Dictionary<WeaponConfig, AuthoredShot> AuthoredShots =
            new Dictionary<WeaponConfig, AuthoredShot>();

        private struct AuthoredShot
        {
            internal float SpreadDegrees;
            internal float RoundsPerMinute;
            internal float FireCooldownSeconds;
        }

        /// <summary>Raised after each <see cref="ApplyToCatalogs"/> pass writes a weapon's values: the
        /// registries copy them into the Item and prefab they built for it.</summary>
        internal static event Action<WeaponConfig> WeaponApplied;

        /// <summary>True on a lobby client from joining until its host's settings arrive or the wait
        /// for them ends, set by <see cref="ArmoryHostSettingsNet"/>. Meanwhile the store lists nothing
        /// and the save's reserve stays unloaded.</summary>
        internal static bool WaitingForHostSettings { get; set; }

        /// <summary>True once <see cref="Bind"/> has bound Better Armory's own sections. An external
        /// weapon may register only after that (#595).</summary>
        internal static bool IsBound { get; private set; }

        internal static HostSetting<float> ShopPriceMultiplier { get; private set; }

        /// <summary>Whether the bottom-right throwable widget (#543) shows at all.</summary>
        internal static ConfigEntry<bool> ThrowableWidget { get; private set; }

        private static HostSetting<AcquisitionMode> _acquisitionMode;

        /// <summary><c>[Acquisition] Mode</c>, read live: the store asks it on each redraw, while
        /// interior weights take it once, at registration. Both before <see cref="Bind"/>.</summary>
        internal static AcquisitionMode Acquisition =>
            _acquisitionMode != null ? _acquisitionMode.Value : AcquisitionMode.Both;

        private static HostSetting<bool> _wallMounts;

        /// <summary><c>[Acquisition] Wall Mounts</c>: whether the host hangs the weapons its scrap pass spawns on
        /// wall mounts. Read only on the host, once per scrap pass, where the value in use is its own entry; on
        /// before <see cref="Bind"/>.</summary>
        internal static bool WallMounts => _wallMounts == null || _wallMounts.Value;

        private static HostSetting<StorageMode> _storageMode;

        /// <summary><c>[Storage] Mode</c>, the value the last catalog pass pinned
        /// (<see cref="HostSetting{T}.Apply"/>), so every reader plays one mode until the next pass.
        /// A lobby client plays its host's mode, or Reserve while none has arrived
        /// (<see cref="StorageModeRules.InUse"/>). Reserve before <see cref="Bind"/>.</summary>
        internal static StorageMode Storage =>
            _storageMode != null
                ? StorageModeRules.InUse(_storageMode.Value, ArmoryHostSettings.LobbyClient, _storageMode.UsingHost)
                : StorageMode.Reserve;

        // -----------------------------------------------------------------------------------------
        // Family display names and shop defaults. The ammo section follows the family name;
        // ArmoryConfigMigration.RenamedSections moves a renamed family's saved values once.
        // -----------------------------------------------------------------------------------------

        internal static string FamilyName(WeaponAmmoType type)
        {
            switch (type)
            {
                case WeaponAmmoType.ShotgunShells: return "Shotgun Shells";
                case WeaponAmmoType.SmallCaliberRounds: return "Small Caliber Rounds";
                case WeaponAmmoType.HeavyCaliberRounds: return "Rifle Rounds";
                case WeaponAmmoType.Fuel: return "Fuel";
                case WeaponAmmoType.Grenades: return "Grenades";
                case WeaponAmmoType.Rockets: return "Rockets";
                case WeaponAmmoType.Molotovs: return "Molotovs";
                case WeaponAmmoType.Flares: return "Road Flares";
                case WeaponAmmoType.CryoGrenades: return "Cryo Grenades";
                case WeaponAmmoType.GrenadeRounds: return "40mm Grenade Rounds";
                case WeaponAmmoType.NetCartridges: return "Snare Cartridges";
                default: return type.ToString();
            }
        }

        private static int DefaultShopPrice(WeaponAmmoType type)
        {
            switch (type)
            {
                case WeaponAmmoType.ShotgunShells: return 20;
                case WeaponAmmoType.SmallCaliberRounds: return 20;
                case WeaponAmmoType.HeavyCaliberRounds: return 30;
                case WeaponAmmoType.Fuel: return 25;
                case WeaponAmmoType.Grenades: return 40;
                // #531, Lawson-tunable: one rocket per pickup, priced like the one-grenade pickup.
                // ArmoryConfigMigration.RetuneRocketAmmoDefaults moves an untouched 2-at-80 pair once.
                case WeaponAmmoType.Rockets: return 40;
                case WeaponAmmoType.Molotovs: return MolotovRules.DefaultShopPrice;
                case WeaponAmmoType.Flares: return FlareRules.DefaultShopPrice;
                case WeaponAmmoType.CryoGrenades: return CryoGrenadeRules.DefaultShopPrice;
                case WeaponAmmoType.GrenadeRounds: return GrenadeLauncherRules.DefaultAmmoShopPrice;
                case WeaponAmmoType.NetCartridges: return NetGunRules.DefaultAmmoShopPrice;
                default: return 20;
            }
        }

        /// <summary>Default per-player reserve cap, <c>0</c> meaning unlimited: shells 16, small
        /// caliber 48, rifle rounds 90 and fuel 300; grenades 2, rockets 6 and Molotovs
        /// <see cref="MolotovRules.DefaultMaxReserve"/>.</summary>
        private static int DefaultMaxReserve(WeaponAmmoType type)
        {
            switch (type)
            {
                case WeaponAmmoType.ShotgunShells: return 16;
                case WeaponAmmoType.SmallCaliberRounds: return 48;
                case WeaponAmmoType.HeavyCaliberRounds: return 90;
                case WeaponAmmoType.Fuel: return 300;
                case WeaponAmmoType.Grenades: return 2;
                case WeaponAmmoType.Rockets: return 6;
                case WeaponAmmoType.Molotovs: return MolotovRules.DefaultMaxReserve;
                case WeaponAmmoType.Flares: return FlareRules.DefaultMaxReserve;
                case WeaponAmmoType.CryoGrenades: return CryoGrenadeRules.DefaultMaxReserve;
                case WeaponAmmoType.GrenadeRounds: return GrenadeLauncherRules.DefaultMaxReserve;
                case WeaponAmmoType.NetCartridges: return NetGunRules.DefaultMaxReserve;
                default: return 0;
            }
        }

        // Section names live in ArmoryConfigSections so a console check can link them (#680).
        internal static string WeaponSection(WeaponConfig config) => ArmoryConfigSections.Weapon(config);

        internal static string AmmoSection(WeaponAmmoType type) => "Ammo: " + FamilyName(type);

        // -----------------------------------------------------------------------------------------
        // Binding
        // -----------------------------------------------------------------------------------------

        internal static void Bind(ConfigFile config)
        {
            if (config == null)
                return;

            ShopPriceMultiplier = config.BindHostSetting(ShopSection, "Shop Price Multiplier", 1f,
                "Multiplier applied to every Y4NGZ weapon and ammunition shop price before it is " +
                "shown in the terminal. 1.0 leaves each 'Shop Price' exactly as configured. Prices " +
                "are re-read on each terminal redraw, so this takes effect without a restart. " +
                "In a lobby the host's value applies.");

            // #543. A new key, so every existing config file simply gains it at the default.
            ThrowableWidget = config.Bind(HudSection, "Throwable Widget", true,
                "Show the throwable row below ammo in the bottom right: the active icon, xN count " +
                "(including one), and the swap key, with a short sound on swap. While holding a " +
                "throwable, highlight it and dim the last weapon's ammo. The row fades out at zero. " +
                "Off hides it entirely; throw and swap keys still work. Local to this player. " +
                "Hidden while 'Storage / Mode' keeps throwables in the inventory.");

            // A new key, so every existing config file simply gains it at Both.
            _acquisitionMode = config.BindHostSetting("Acquisition", "Mode", AcquisitionMode.Both,
                "How weapons are obtained. Shop: every weapon is sold in the terminal store and none " +
                "spawns in interiors. Found: none is sold; each spawns as interior loot at its 'Interior " +
                "Spawn Rarity'. Both: sold and found. Custom: each weapon's own 'Purchasable In Shop' and " +
                "'Spawns In Interiors' decide. A disabled weapon is neither. Ammunition follows its " +
                "weapons: a family no obtainable weapon fires is neither sold nor found, except grenades " +
                "and Molotovs, and shotgun shells while the vanilla shotgun shares their reserve. The " +
                "store follows a change on its next redraw; interior spawns follow at the next launch. " +
                "In a lobby the host's value applies.");

            // A new key, so every existing config file simply gains it on.
            _wallMounts = config.BindHostSetting("Acquisition", "Wall Mounts", true,
                "Weapons found inside the facility hang on a wall mount behind a case in a dead-end room instead of " +
                "lying on the floor. Hold E to open the case. A weapon with no fitting room lies on the floor. The " +
                "host's value is used; a change applies at the next landing.");

            // A new key, so every existing config file simply gains it at Reserve.
            _storageMode = config.BindHostSetting("Storage", "Mode", StorageMode.Reserve,
                "Where ammunition and throwables are kept. Reserve: each player's own reserve; left click " +
                "loads a box into it, weapons reload from it, and the throw key throws from it. Firearms: " +
                "firearm ammunition boxes stay ordinary items in your slots; a reload takes rounds from the " +
                "matching boxes and an emptied box disappears. Throwables: grenades, Molotovs, flares and " +
                "cryo grenades stay ordinary items; hold one and left click to throw it. Both: Firearms and " +
                "Throwables together. A family kept as items leaves its stored reserve untouched; it comes " +
                "back when the mode returns to Reserve. In a lobby the host's value applies; with a host " +
                "that does not send it, every player plays Reserve. A change applies at once.");

            Weapons.Clear();
            BoundWeapons.Clear();
            foreach (WeaponConfig weapon in WeaponCatalog.AllOwned())
                BindWeapon(config, weapon);

            AmmoFamilies.Clear();
            foreach (AmmoPickupConfig pickup in AmmoPickupCatalog.All())
                BindAmmoFamily(config, pickup);

            IsBound = true;
            NoteCustomOnlyToggles();
        }

        /// <summary>
        /// One Info line at the end of <see cref="Bind"/> while <see cref="Acquisition"/> is not Custom
        /// and one of Better Armory's own weapons has a 'Purchasable In Shop' or 'Spawns In Interiors'
        /// that differs from its default: those toggles then have no effect. External weapons bind
        /// later and are not counted.
        /// </summary>
        private static void NoteCustomOnlyToggles()
        {
            AcquisitionMode mode = Acquisition;
            if (mode == AcquisitionMode.Custom)
                return;

            int changed = 0;
            for (int i = 0; i < BoundWeapons.Count; i++)
            {
                WeaponContentSettings s = ForWeapon(BoundWeapons[i].Id);
                if (s != null && (ChangedFromDefault(s.PurchasableInShop) || ChangedFromDefault(s.SpawnsInInteriors)))
                    changed++;
            }

            if (changed > 0)
            {
                Plugin.Log?.LogInfo(
                    $"[Y4NGZArmoryConfig] Acquisition Mode is {mode}: {changed} weapon(s) have shop or interior " +
                    "toggles changed from their defaults; those toggles apply only when Mode is Custom.");
            }
        }

        private static bool ChangedFromDefault(HostSetting<bool> setting) =>
            setting != null && setting.Entry.Value != (bool)setting.Entry.DefaultValue;

        /// <summary>
        /// Binds and applies one external weapon's section (#595) in <paramref name="config"/>: the
        /// common weapon keys (<see cref="BindWeapon"/>, the same keys and section as Better
        /// Armory's own weapons get), then the weapon's own keys through
        /// <paramref name="bindOwnKeys"/>, then the same per-weapon apply
        /// <see cref="ApplyToCatalogs"/> runs for Better Armory's weapons. Called once per weapon, at
        /// its registration; every later <see cref="ApplyToCatalogs"/> pass applies it again.
        /// </summary>
        internal static void BindExternalWeapon(ConfigFile config, WeaponConfig weapon, Action<ConfigFile, string> bindOwnKeys)
        {
            if (config == null || weapon == null)
                return;

            BindWeapon(config, weapon);

            if (bindOwnKeys != null)
            {
                try
                {
                    bindOwnKeys(config, WeaponSection(weapon));
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZArmoryConfig] Could not bind {weapon.DisplayName}'s own keys; " +
                        $"its authored values stand: {e.Message}");
                }
            }

            if (Weapons.TryGetValue(weapon.Id, out WeaponContentSettings s))
                ApplyWeapon(weapon, s);
        }

        private static void BindWeapon(ConfigFile config, WeaponConfig weapon)
        {
            if (weapon == null || Weapons.ContainsKey(weapon.Id))
                return;

            string section = WeaponSection(weapon);
            var settings = new WeaponContentSettings
            {
                Enabled = config.BindHostSetting(section, "Enabled", true,
                    "Make this weapon obtainable. When false it cannot be bought in the shop or found " +
                    "in interiors; it stays registered, so a copy already owned " +
                    "or saved keeps working. In a lobby the host's value applies."),
                PurchasableInShop = config.BindHostSetting(section, "Purchasable In Shop", true,
                    "List this weapon in the terminal store. Used only while 'Acquisition / Mode' is " +
                    "Custom: Shop and Both list every weapon, Found lists none. Re-read on each " +
                    "terminal redraw. In a lobby the host's value applies."),
                ShopPrice = config.BindHostSetting(section, "Shop Price", weapon.ShopPrice,
                    "Terminal store price in credits, before 'Shop / Shop Price Multiplier'. " +
                    "Re-read on each terminal redraw."),
                SpawnsInInteriors = config.BindHostSetting(section, "Spawns In Interiors", weapon.SpawnsInInteriorsDefault,
                    "Let this weapon spawn as interior loot. Used only while 'Acquisition / Mode' is " +
                    "Custom: Found and Both spawn every weapon, Shop spawns none. The default is " +
                    "authored per weapon; existing config values are preserved. A change applies to " +
                    "spawns at the next launch."),
                InteriorSpawnRarity = config.BindHostSetting(section, "Interior Spawn Rarity",
                    DefaultWeaponInteriorRarity,
                    "Spawn weight in every moon's scrap pool while this weapon spawns as interior loot " +
                    "(see 'Acquisition / Mode'). Higher is more common; compare against the ammunition " +
                    "families' 18 and vanilla scrap, which runs from about 5 to 100. Zero keeps the " +
                    "weapon out of the pool in every mode, except on moons its own moon list names with " +
                    "a weight (the Portal Gun's 'Interior Spawn Moons'). Fixed at launch, so a change applies at " +
                    "the next launch. For a different weight per moon, use LunarConfig."),
                ScrapValue = config.BindHostSetting(section, "Scrap Value", weapon.CreditsWorth,
                    "Value a copy of this weapon rolls when it spawns as interior loot, shown on its " +
                    "scan label. The Company counter pays it only for weapons that are scrap; shop " +
                    "weapons such as the Revolver, Heavy Shotgun and Bolt-Action Rifle sell for " +
                    "nothing. Your own edit applies from the next game you start or join; in a " +
                    "lobby the host's value applies when its settings arrive. Read on the host when a " +
                    "spawned instance rolls its value."),

                // Carry weight and Two Handed are common to BOTH generations (#285): they are
                // plain Item fields, so the clone path can set them just as the native path does.
                // The key names below are unchanged from when this was native-only, so an
                // existing config file carries over without migration.
                Weight = config.BindHostSetting(section, "Weight", weapon.Weight,
                    "Carried weight in Lethal Company's units, where 1.0 is weightless and each " +
                    "0.01 above it is one pound in the HUD. Your own edit applies from the next game you " +
                    "start or join; in a lobby the host's weight applies when its settings arrive."),
                TwoHanded = config.BindHostSetting(section, "Two Handed", weapon.TwoHanded,
                    "Whether carrying this weapon occupies both hands, which blocks the sprint, " +
                    "ladder and second-item interactions a one-handed item allows. Your own edit " +
                    "applies from the next game you start or join; in a lobby the host's value " +
                    "applies when its settings arrive."),
            };

            // The cloned generation stops here: the flamethrower fires through its own stream
            // driver, so the damage, spread and magazine keys below never reach it.
            if (weapon.Native)
            {
                // A rocket weapon never enters Y4NGZWeaponBallistics (#531), and neither does a
                // melee weapon, held (#531) or swung (#675), a spray (#675), or an external-shot
                // weapon (#543, #595), so the near/far damage curves and the spread cone reach
                // nothing on any of them; their own keys replace them. Not binding them keeps an
                // inert dial out of their sections.
                bool hitscan = weapon.FireMode != WeaponFireMode.RocketProjectile &&
                    weapon.FireMode != WeaponFireMode.GrenadeLauncherProjectile &&
                    weapon.FireMode != WeaponFireMode.NetProjectile &&
                    weapon.FireMode != WeaponFireMode.RiotShield &&
                    weapon.FireMode != WeaponFireMode.Melee &&
                    weapon.FireMode != WeaponFireMode.MeleeSwing &&
                    weapon.FireMode != WeaponFireMode.ExtinguisherStream &&
                    weapon.FireMode != WeaponFireMode.ExternalShot;
                // A melee weapon never fires, so it has no magazine to size and no cadence to scale
                // (#531); a swing's cadence is one of its own keys (#675). Its MagazineSize stays the
                // catalog's 1, which the shared magazine plumbing still needs. A spray (#675) never
                // fires either: its magazine is the charge in fixed units, whose duration is its own
                // Charge Seconds key. A trigger-only weapon (#543, #595) never draws from its
                // magazine either, and its cadence is one of its own keys.
                bool fires = weapon.FireMode != WeaponFireMode.Melee &&
                    weapon.FireMode != WeaponFireMode.MeleeSwing &&
                    weapon.FireMode != WeaponFireMode.ExtinguisherStream &&
                    weapon.FireMode != WeaponFireMode.RiotShield &&
                    !weapon.TriggerOnly;
                if (hitscan)
                {
                    // TWO SCALES, TWO KEY PAIRS (#286). The retired "Damage Near"/"Damage Far" pair
                    // meant player HP and was divided by 20 and clamped to [1, 5] before it reached
                    // a creature, so a value tuned there could not mean the same thing in both
                    // places and could not move an enemy number at all outside that clamp. The old
                    // keys are NOT migrated into these — see ArmoryConfigMigration.RetiredKeys —
                    // because a carried-over 55 would read as 55 force, which one-shots every
                    // creature in the game.
                    // The X18's half step cannot live in an int key, so an EnemyForce weapon binds a
                    // float "Enemy Force" INSTEAD of the near/far pair (#675); its old pair simply
                    // stops being bound and a player's stored values for it are ignored.
                    if (weapon.EnemyForce.HasValue)
                    {
                        settings.EnemyForce = config.BindHostSetting(section, "Enemy Force", weapon.EnemyForce.Value,
                            new ConfigDescription(
                                "Enemy damage per hit in shovel blows (a shovel hit is 1). Half values " +
                                "alternate per creature: 0.5 = one damage every second hit on the same " +
                                "creature, and the first hit still alerts it. HOST-AUTHORITATIVE.",
                                new AcceptableValueRange<float>(MeleeSwingRules.MinEnemyForce, MeleeSwingRules.MaxEnemyForce)));
                    }
                    else
                    {
                        settings.EnemyDamageNear = config.BindHostSetting(section, "Enemy Damage Near", weapon.EnemyDamageClose,
                            "Damage dealt to CREATURES at point-blank range, falling off linearly to 'Enemy " +
                            "Damage Far' at the weapon's maximum range. This is Lethal Company's own enemy " +
                            "damage scale, NOT player health: most creatures have between 1 and 10 hit " +
                            "points (a Bracken has 5, a Hoarding Bug 3, a Thumper 6) and a shovel hits for " +
                            "1, so 1 to 3 is the normal range for a weapon here and small changes are large " +
                            "balance changes. On a weapon that fires a pattern this is PER PELLET - the " +
                            "Heavy Shotgun's ten pellets each apply this value at their own distance." +
                            (weapon.EnemyShotForceCapNear > 0
                                ? " The 'Enemy Force Cap' keys below then limit what one shot lands on one creature."
                                : string.Empty) +
                            " Zero " +
                            "means the weapon does not damage creatures at all. HOST-AUTHORITATIVE: enemy " +
                            "damage is resolved on the server, so the host's value is the one that lands.");
                        settings.EnemyDamageFar = config.BindHostSetting(section, "Enemy Damage Far", weapon.EnemyDamageFar,
                            "Damage dealt to CREATURES at maximum range, on the same 1-to-10 enemy scale as " +
                            "'Enemy Damage Near' and per pellet in the same way. HOST-AUTHORITATIVE.");
                    }

                    // Per-shot cap on a pellet gun (#675), the vanilla ShotgunItem bands. Player
                    // damage is not touched: it is its own once-per-shot cone check below.
                    if (weapon.EnemyShotForceCapNear > 0)
                    {
                        settings.EnemyForceCapNear = config.BindHostSetting(section, "Enemy Force Cap Near", weapon.EnemyShotForceCapNear,
                            new ConfigDescription(
                                "Most damage one shot can land on ONE creature when its nearest pellet hit is " +
                                "under 3.7 m away (vanilla shotgun: 5). The cap applies to the sum of all " +
                                "the pellets one shot lands on that creature; player damage is not affected. " +
                                "HOST-AUTHORITATIVE.",
                                new AcceptableValueRange<int>(1, 50)));
                        settings.EnemyForceCapMid = config.BindHostSetting(section, "Enemy Force Cap Mid", weapon.EnemyShotForceCapMid,
                            new ConfigDescription(
                                "Same cap when the nearest pellet hit is between 3.7 m and 6 m away (vanilla " +
                                "shotgun: 3), on the sum of all pellets that hit that creature; player " +
                                "damage is not affected. HOST-AUTHORITATIVE.",
                                new AcceptableValueRange<int>(1, 50)));
                        settings.EnemyForceCapFar = config.BindHostSetting(section, "Enemy Force Cap Far", weapon.EnemyShotForceCapFar,
                            new ConfigDescription(
                                "Same cap when the nearest pellet hit is 6 m or more away (vanilla shotgun: " +
                                "2), on the sum of all pellets that hit that creature; player damage is " +
                                "not affected. HOST-AUTHORITATIVE.",
                                new AcceptableValueRange<int>(1, 50)));
                    }
                    settings.PlayerDamageNear = config.BindHostSetting(section, "Player Damage Near", weapon.PlayerDamageClose,
                        "Friendly-fire damage dealt to PLAYERS at point-blank range, falling off " +
                        "linearly to 'Player Damage Far' at the weapon's maximum range. This is player " +
                        "health, where a player has 100 - so it is a completely different scale from the " +
                        "'Enemy Damage' pair above and must not be tuned against it. Applied once per " +
                        "shot rather than per pellet. Resolved on the victim's own machine.");
                    settings.PlayerDamageFar = config.BindHostSetting(section, "Player Damage Far", weapon.PlayerDamageFar,
                        "Friendly-fire damage dealt to PLAYERS at maximum range, out of 100 player " +
                        "health. Same scale as 'Player Damage Near'.");
                }

                if (fires)
                {
                    settings.MagazineSize = config.BindHostSetting(section, "Magazine Size", weapon.MagazineSize,
                        "Rounds the weapon holds when full. In a lobby the host's value applies, so " +
                        "every player agrees on when the gun is empty.");
                    settings.FireCadenceMultiplier = config.BindHostSetting(section, "Fire Cadence Multiplier", 1f,
                        "Multiplier on the weapon's rate of fire. 2.0 doubles the RPM component, " +
                        "0.5 halves it. Applied to the authored rounds-per-minute (or, on a weapon " +
                        "that has none, to its shot cooldown). Mechanical cycles remain a minimum " +
                        "time between shots. In a lobby the host's value applies.");
                }
                if (hitscan)
                {
                    settings.SpreadMultiplier = config.BindHostSetting(section, "Spread Multiplier", 1f,
                        "Multiplier on the weapon's base spread cone, before the movement, stance, shot " +
                        "and recoil bloom terms. Below 1 tightens the pattern. The crosshair is sized " +
                        "from the same number, so it follows automatically. Pellets are resolved on the " +
                        "shooter's machine.");
                }
            }

            // The flamethrower is not native, so the block above does not reach it - and its damage
            // would not fit those keys anyway (#286). It resolves a truncated cone on a repeating
            // server-side sweep in FlamethrowerStreamDriver rather than tracing pellets, so what it
            // exposes is a RATE (#401), not a near/far falloff. The former "Enemy Damage Per Tick" /
            // "Damage Tick Interval Seconds" pair is retired (ArmoryConfigMigration.RetiredKeys)
            // rather than renamed, because a carried-over 1 / 1 would silently keep the old ~2 per
            // second on every profile that had ever launched.
            if (weapon.Id == WeaponCatalog.FlameThrowerId)
            {
                settings.FlameEnemyDamagePerSecond = config.BindHostSetting(section, "Enemy Damage Per Second",
                    FlamethrowerStreamDriver.DefaultDamagePerSecond,
                    "Direct damage per second the flamethrower deals to a CREATURE it is touching, on " +
                    "Lethal Company's enemy scale (a shovel hits for 1; most creatures have between " +
                    "1 and 10 hit points). The stream and its lingering ground fire share this ONE " +
                    "direct rate, paired with a burn (1 force every 1.5 s, lasting 5 s after the flame). " +
                    "Applied as 1 force every (1 / rate) seconds: the shipped 1.0 deals about 1.7 HP/s total " +
                    "while held in the flame. Rates under 0.1 clamp to 0.1; 0 disables " +
                    "enemy damage. HOST-AUTHORITATIVE: the stream is resolved on the server.");
                // #675 D7: the stream burns players like a molotov pool. Host-resolved like the
                // creature rate; only the host's two values are ever read.
                settings.FlamePlayerDamage = config.BindHostSetting(section, "Player Damage",
                    FlamethrowerPlayerBurnRules.DefaultPlayerDamage,
                    new ConfigDescription(
                        "Player health (out of 100) the flamethrower STREAM takes from any player in " +
                        "its cone except the one holding it, once every 'Player Damage Interval " +
                        "Seconds'. The shipped 8 every 0.5 s is the same burn as standing in a molotov " +
                        "pool, through the same route (a Burning death); a doused player does not burn. " +
                        "The lingering ground-fire patches still never hurt players. 0 disables. " +
                        "HOST-AUTHORITATIVE: the host's value applies to everyone.",
                        new AcceptableValueRange<int>(0, FlamethrowerPlayerBurnRules.MaxPlayerDamage)));
                settings.FlamePlayerDamageIntervalSeconds = config.BindHostSetting(section, "Player Damage Interval Seconds",
                    FlamethrowerPlayerBurnRules.DefaultIntervalSeconds,
                    new ConfigDescription(
                        "Seconds between two stream burns on the same player (see 'Player Damage'). A " +
                        "player entering the flame burns at once, then once per interval while still in " +
                        "it; stepping out and back in does not burn sooner. 0.25 is the floor because the " +
                        "stream is checked four times a second. HOST-AUTHORITATIVE: the host's value " +
                        "applies to everyone.",
                        new AcceptableValueRange<float>(
                            FlamethrowerPlayerBurnRules.MinIntervalSeconds, FlamethrowerPlayerBurnRules.MaxIntervalSeconds)));
            }

            // Rocket weapons (#531) follow the flamethrower's shape: their damage is not a near/far
            // curve, so they get their own keys in their own section, stored here and applied onto
            // WeaponConfig.Rocket. The host decides impact and damage; every peer emits the blast
            // noise, with the host's values in a lobby.
            if (weapon.Rocket != null)
            {
                RocketTuning rocket = weapon.Rocket;
                settings.ExplosionKillRange = config.BindHostSetting(section, "Explosion Kill Range", rocket.KillRangeMeters,
                    new ConfigDescription(
                        "Radius in metres inside which the blast kills a player outright; the host's " +
                        "value decides who dies.",
                        new AcceptableValueRange<float>(0f, 20f)));
                settings.ExplosionDamageRange = config.BindHostSetting(section, "Explosion Damage Range", rocket.DamageRangeMeters,
                    new ConfigDescription(
                        "Radius in metres inside which the blast deals 'Explosion Player Damage' to " +
                        "players; enemies are NOT governed by this, because vanilla " +
                        "Landmine.SpawnExplosion hits creatures only within 4.5 m and with a fixed " +
                        "force of 6 regardless of this range, and the host's values decide impact " +
                        "and damage.",
                        new AcceptableValueRange<float>(0f, 30f)));
                settings.ExplosionPlayerDamage = config.BindHostSetting(section, "Explosion Player Damage", rocket.PlayerDamage,
                    new ConfigDescription(
                        "Player health (out of 100) the blast takes from a player inside 'Explosion " +
                        "Damage Range' but outside 'Explosion Kill Range', decided by the host.",
                        new AcceptableValueRange<int>(0, 100)));
                settings.DirectHitEnemyDamage = config.BindHostSetting(section, "Direct Hit Enemy Damage", rocket.DirectHitEnemyDamage,
                    new ConfigDescription(
                        "Extra damage on Lethal Company's enemy scale (HitEnemy force units; a shovel " +
                        "hits for 1) dealt to a creature the rocket strikes directly, on top of the " +
                        "blast, decided by the host.",
                        new AcceptableValueRange<int>(0, 50)));
                settings.RocketSelfDamage = config.BindHostSetting(section, "Self Damage", rocket.SelfDamage,
                    "Whether the blast can hurt or kill the player who fired the rocket, decided by the host.");
                settings.ExplosionNoiseRange = config.BindHostSetting(section, "Explosion Noise Range", rocket.BlastNoiseRangeMeters,
                    new ConfigDescription(
                        "Radius in metres within which enemies hear the blast. Every peer emits it; " +
                        "enemies usually respond on the host. In a lobby the host's value applies.",
                        new AcceptableValueRange<float>(0f, RocketRules.MaxBlastNoiseRangeMeters)));
                settings.ExplosionNoiseLoudness = config.BindHostSetting(section, "Explosion Noise Loudness", rocket.BlastNoiseLoudness,
                    new ConfigDescription(
                        "Loudness from 0 to 1 for enemies hearing the blast within 'Explosion Noise " +
                        "Range'. Every peer emits it; enemies usually respond on the host. In a lobby " +
                        "the host's value applies.",
                        new AcceptableValueRange<float>(0f, 1f)));
            }

            // Chainsaw weapons (#531) follow the same shape again: contact damage on a server tick,
            // a rev meter and a starter-cord pull, none of which fit the shared keys. The server
            // owns the meter, the pull outcome and every contact, so all of these are decided by the
            // host; a client's copy only shapes its own prediction between snapshots.
            if (weapon.Chainsaw != null)
            {
                ChainsawTuning chainsaw = weapon.Chainsaw;
                settings.RevBudgetSeconds = config.BindHostSetting(section, "Rev Budget Seconds", chainsaw.RevBudgetSeconds,
                    new ConfigDescription(
                        "Seconds of revving a full meter holds before the saw stalls. The meter drains " +
                        "only while revving and fills when the saw starts (Pulls To Start); R on a running " +
                        "saw tops it up. Decided by the host.",
                        new AcceptableValueRange<float>(1f, 120f)));
                settings.PullDurationSeconds = config.BindHostSetting(section, "Pull Duration Seconds", chainsaw.PullDurationSeconds,
                    new ConfigDescription(
                        "Seconds one starter-cord pull (R) takes; the pull animation is sped up or " +
                        "slowed to fit. Decided by the host.",
                        new AcceptableValueRange<float>(0.2f, 10f)));
                settings.PullsToStart = config.BindHostSetting(section, "Pulls To Start", chainsaw.PullsToStart,
                    new ConfigDescription(
                        "Successful cord pulls needed to start a stalled or fresh chainsaw. Each pull " +
                        "takes Pull Duration Seconds; nothing revs until the last one lands. A running saw " +
                        "keeps its start and meter through a pocket, a drop or its holder's death; a half-done " +
                        "pull count is kept while pocketed but lost on a drop or death, and a round end, ship " +
                        "leave, despawn or disconnect loses both. R on a running saw tops the meter up by " +
                        "Rev Budget Seconds / Pulls To Start, up to the full meter. Decided by the host.",
                        new AcceptableValueRange<int>(ChainsawRules.MinPullsToStart, ChainsawRules.MaxPullsToStart)));
                settings.DamageTickInterval = config.BindHostSetting(section, "Cut Interval Seconds", chainsaw.DamageTickInterval,
                    new ConfigDescription(
                        "Seconds between contact-damage ticks while revving, decided by the host.",
                        new AcceptableValueRange<float>(0.05f, 2f)));
                settings.EnemyDamagePerTick = config.BindHostSetting(section, "Enemy Damage Per Cut", chainsaw.EnemyDamagePerTick,
                    new ConfigDescription(
                        "Damage on Lethal Company's enemy scale (a shovel hits for 1; most creatures " +
                        "have between 1 and 10 hit points) dealt to each creature the bar touches, " +
                        "every tick, decided by the host.",
                        new AcceptableValueRange<int>(0, 20)));
                settings.PlayerDamagePerTick = config.BindHostSetting(section, "Player Damage Per Cut", chainsaw.PlayerDamagePerTick,
                    new ConfigDescription(
                        "Player health (out of 100) taken from each other player the bar touches, " +
                        "every tick; the holder is never hit. Decided by the host.",
                        new AcceptableValueRange<int>(0, 100)));
                settings.PullFailChance = config.BindHostSetting(section, "Pull Fail Chance", chainsaw.PullFailChance,
                    new ConfigDescription(
                        "Chance from 0 to 0.95 that a starter-cord pull fails and does not count toward " +
                        "Pulls To Start, rolled by the host when the pull starts. A failed top-up pull on a " +
                        "started saw adds nothing. 0 means every pull catches.",
                        new AcceptableValueRange<float>(0f, 0.95f)));
            }

            // Melee swing weapons (#675) follow the chainsaw's shape: a swing lands at most one
            // hit, resolved by the server at the clip's contact frame, and neither the hit nor the
            // cadence fits the shared keys. The server checks the cadence and resolves every hit,
            // so all of these are decided by the host. The catalog default is clamped once here,
            // so every bound default sits inside its key's range.
            if (weapon.MeleeSwing != null)
            {
                MeleeSwingProfile swing = weapon.MeleeSwing;
                MeleeSwingRules.ClampProfile(swing);
                settings.MeleeEnemyForce = config.BindHostSetting(section, "Enemy Force", swing.EnemyForce,
                    new ConfigDescription(
                        "Enemy damage per hit in shovel blows (a shovel hit is 1). Half values " +
                        "alternate, 0.5 = one damage every second hit.",
                        new AcceptableValueRange<float>(MeleeSwingRules.MinEnemyForce, MeleeSwingRules.MaxEnemyForce)));
                settings.MeleeSwingCadenceSeconds = config.BindHostSetting(section, "Swing Cadence Seconds", swing.CadenceSeconds,
                    new ConfigDescription(
                        "Minimum seconds between swings.",
                        new AcceptableValueRange<float>(MeleeSwingRules.MinCadenceSeconds, MeleeSwingRules.MaxCadenceSeconds)));
                settings.MeleePlayerDamage = config.BindHostSetting(section, "Player Damage", swing.PlayerDamage,
                    new ConfigDescription(
                        "Health taken from another player per hit; 0 never hurts players.",
                        new AcceptableValueRange<int>(MeleeSwingRules.MinPlayerDamage, MeleeSwingRules.MaxPlayerDamage)));
            }

            // Extinguisher weapons (#675) follow the same shape: a held spray drains a finite
            // charge and slows what its cone covers, none of which fits the shared keys. The host
            // drains the charge, sweeps the cone and owns every slow, so all six keys are decided
            // by the host, whose Range Metres also sizes every client's view in a lobby. The catalog
            // default is clamped once here, so every bound default sits inside its key's range.
            if (weapon.Extinguisher != null)
            {
                ExtinguisherTuning extinguisher = weapon.Extinguisher;
                settings.ExtinguisherChargeSeconds = config.BindHostSetting(section, "Charge Seconds",
                    ExtinguisherRules.ClampChargeSeconds(extinguisher.ChargeSeconds),
                    new ConfigDescription(
                        "Seconds of spraying a full extinguisher holds. Nothing refills it; the charge " +
                        "stays with the item when it is dropped, pocketed or saved. Decided by the host.",
                        new AcceptableValueRange<float>(ExtinguisherRules.MinChargeSeconds, ExtinguisherRules.MaxChargeSeconds)));
                settings.ExtinguisherRangeMetres = config.BindHostSetting(section, "Range Metres",
                    ExtinguisherRules.ClampRangeMetres(extinguisher.RangeMetres),
                    new ConfigDescription(
                        "Length in metres of the spray cone, which keeps the flame thrower's angle, so " +
                        "it widens with the range. Decided by the host.",
                        new AcceptableValueRange<float>(ExtinguisherRules.MinRangeMetres, ExtinguisherRules.MaxRangeMetres)));
                settings.ExtinguisherSlowMultiplier = config.BindHostSetting(section, "Slow Multiplier",
                    ExtinguisherRules.ClampSlowMultiplier(extinguisher.SlowMultiplier),
                    new ConfigDescription(
                        "Fraction of its own current speed a sprayed creature keeps while slowed; 0.5 " +
                        "halves it and 1 disables the slow. Players are never slowed. Decided by the host.",
                        new AcceptableValueRange<float>(ExtinguisherRules.MinSlowMultiplier, ExtinguisherRules.MaxSlowMultiplier)));
                settings.ExtinguisherSlowSeconds = config.BindHostSetting(section, "Slow Seconds",
                    ExtinguisherRules.ClampSlowSeconds(extinguisher.SlowSeconds),
                    new ConfigDescription(
                        "Seconds a creature stays slowed after the spray last touched it; staying in the " +
                        "cloud keeps refreshing it. Decided by the host.",
                        new AcceptableValueRange<float>(ExtinguisherRules.MinSlowSeconds, ExtinguisherRules.MaxSlowSeconds)));
                // The blind (#675, W7-X2): the host's sweep decides who is blinded and for how long.
                settings.ExtinguisherBlindEnabled = config.BindHostSetting(section, "Blind Enabled",
                    extinguisher.BlindEnabled,
                    "A teammate caught in the spray is blinded like vanilla steam: helmet condensation, " +
                    "the VISIBILITY LOW warning and a cloud in front of their camera. Decided by the host.");
                settings.ExtinguisherBlindSeconds = config.BindHostSetting(section, "Blind Seconds",
                    ExtinguisherRules.ClampBlindSeconds(extinguisher.BlindSeconds),
                    new ConfigDescription(
                        "How long the blind holds after the last spray hit, before it fades. Decided by " +
                        "the host.",
                        new AcceptableValueRange<float>(ExtinguisherRules.BlindSecondsMin, ExtinguisherRules.BlindSecondsMax)));
            }

            if (weapon.GrenadeLauncher != null)
            {
                GrenadeLauncherTuning gl = weapon.GrenadeLauncher;
                settings.GrenadeArmingDistance = config.BindHostSetting(section, "Arming Distance Metres",
                    GrenadeLauncherRules.ClampArmingDistance(gl.ArmingDistanceMeters),
                    new ConfigDescription(
                        "Minimum flight distance in metres before a 40mm grenade round detonates on impact; " +
                        "closer hits bounce onto 'Fallback Fuse Seconds' instead of insta-killing the shooter. Decided by the host.",
                        new AcceptableValueRange<float>(0f, 15f)));
                settings.GrenadeFallbackFuse = config.BindHostSetting(section, "Fallback Fuse Seconds",
                    GrenadeLauncherRules.ClampFallbackFuse(gl.FallbackFuseSeconds),
                    new ConfigDescription(
                        "Fuse in seconds after a point-blank sub-arming bounce before the round detonates. Decided by the host.",
                        new AcceptableValueRange<float>(0.25f, 5f)));
                settings.GrenadeKillRange = config.BindHostSetting(section, "Explosion Kill Range", gl.KillRangeMeters,
                    new ConfigDescription(
                        "Radius in metres inside which the 40mm blast kills a player outright. Decided by the host.",
                        new AcceptableValueRange<float>(0f, 15f)));
                settings.GrenadeDamageRange = config.BindHostSetting(section, "Explosion Damage Range", gl.DamageRangeMeters,
                    new ConfigDescription(
                        "Radius in metres inside which the 40mm blast deals 'Explosion Player Damage'. Decided by the host.",
                        new AcceptableValueRange<float>(0f, 25f)));
                settings.GrenadePlayerDamage = config.BindHostSetting(section, "Explosion Player Damage", gl.PlayerDamage,
                    new ConfigDescription(
                        "Player health (out of 100) taken inside 'Explosion Damage Range' outside 'Explosion Kill Range'. Decided by the host.",
                        new AcceptableValueRange<int>(0, 100)));
                settings.GrenadeDirectHitEnemyDamage = config.BindHostSetting(section, "Direct Hit Enemy Damage", gl.DirectHitEnemyDamage,
                    new ConfigDescription(
                        "Extra HitEnemy force dealt to a creature struck directly by an armed 40mm round on top of the blast. Decided by the host.",
                        new AcceptableValueRange<int>(0, 50)));
                settings.GrenadeSelfDamage = config.BindHostSetting(section, "Self Damage", gl.SelfDamage,
                    "Whether the blast can hurt or kill the player who fired the 40mm grenade. Decided by the host.");
            }

            if (weapon.NetGun != null)
            {
                NetGunTuning ng = weapon.NetGun;
                settings.NetRangeMeters = config.BindHostSetting(section, "Range Metres",
                    NetGunRules.ClampRange(ng.MaxRangeMeters),
                    new ConfigDescription(
                        "Effective range in metres of the expanding capture net before it drops harmlessly. Decided by the host.",
                        new AcceptableValueRange<float>(4f, NetGunRules.MaxRangeMeters)));
                settings.NetEnemyDurationSeconds = config.BindHostSetting(section, "Enemy Snare Seconds",
                    NetGunRules.ClampEnemyDuration(ng.EnemyDurationSeconds),
                    new ConfigDescription(
                        "Seconds a non-immune creature stays pinned in place by the net before breaking out. Decided by the host.",
                        new AcceptableValueRange<float>(1f, 20f)));
                settings.NetPlayerBreakSeconds = config.BindHostSetting(section, "Player Break Seconds",
                    NetGunRules.ClampPlayerBreakSeconds(ng.PlayerActiveBreakSeconds),
                    new ConfigDescription(
                        "Seconds of holding movement keys for a snared player to snap free (hands stay free); standing still takes 20/7 as long. Decided by the host.",
                        new AcceptableValueRange<float>(1.5f, Control.ControlRules.NetPlayerMaxBreakSeconds)));
                settings.NetPlayerSlowMultiplier = config.BindHostSetting(section, "Player Slow Multiplier",
                    NetGunRules.ClampSlowMultiplier(ng.PlayerSlowMultiplier),
                    new ConfigDescription(
                        "Movement speed multiplier on a snared player while struggling free. Decided by the host.",
                        new AcceptableValueRange<float>(0.05f, 0.95f)));
            }

            if (weapon.RiotShield != null)
            {
                RiotShieldTuning rs = weapon.RiotShield;
                settings.ShieldBlockHalfAngleDegrees = config.BindHostSetting(section, "Block Half Angle Degrees",
                    RiotShieldRules.ClampBlockHalfAngle(rs.BlockHalfAngleDegrees),
                    new ConfigDescription(
                        "Frontal half-angle in degrees covered by the braced shield (67.5 = 135 degree frontal cone; flanking outside bypasses). Decided by the host.",
                        new AcceptableValueRange<float>(30f, 90f)));
                settings.ShieldBracedMoveMultiplier = config.BindHostSetting(section, "Braced Move Multiplier",
                    RiotShieldRules.ClampMoveMultiplier(rs.BracedMoveMultiplier),
                    new ConfigDescription(
                        "Walk speed multiplier while bracing the shield forward (sprint is disabled while braced). Decided by the host.",
                        new AcceptableValueRange<float>(0.20f, 1.0f)));
                settings.ShieldBracedTurnMultiplier = config.BindHostSetting(section, "Braced Turn Multiplier",
                    RiotShieldRules.ClampTurnMultiplier(rs.BracedTurnMultiplier),
                    new ConfigDescription(
                        "Look speed multiplier (turning and looking up or down) while bracing the shield forward; 1 turns at full speed. Decided by the host.",
                        new AcceptableValueRange<float>(0.10f, 1.0f)));
                settings.ShieldKnockbackScale = config.BindHostSetting(section, "Knockback Scale",
                    RiotShieldRules.ClampKnockbackScale(rs.KnockbackScale),
                    new ConfigDescription(
                        "Multiplier on the backward pushback force received when monsters or projectiles strike the braced shield. Decided by the host.",
                        new AcceptableValueRange<float>(0f, 3f)));
                settings.ShieldStaminaDrainScale = config.BindHostSetting(section, "Stamina Drain Scale",
                    RiotShieldRules.ClampStaminaDrainScale(rs.StaminaDrainScale),
                    new ConfigDescription(
                        "Multiplier on stamina drained per blocked attack. Decided by the host.",
                        new AcceptableValueRange<float>(0f, 3f)));
                settings.ShieldBashCooldownSeconds = config.BindHostSetting(section, "Bash Cooldown Seconds",
                    RiotShieldRules.ClampBashCooldown(rs.BashCooldownSeconds),
                    new ConfigDescription(
                        "Cooldown in seconds between Q shove bashes. Decided by the host.",
                        new AcceptableValueRange<float>(0.4f, 6f)));
            }

            Weapons[weapon.Id] = settings;
            BoundWeapons.Add(weapon);
        }

        private static void BindAmmoFamily(ConfigFile config, AmmoPickupConfig pickup)
        {
            if (pickup == null || AmmoFamilies.ContainsKey(pickup.AmmoType))
                return;

            string section = AmmoSection(pickup.AmmoType);
            // Ammunition follows its weapons (WeaponAcquisition.AmmoFamilyAvailable); a throwable
            // is its own weapon.
            string followsWeapons = pickup.IsThrowable
                ? string.Empty
                : " Only while a weapon that fires it can be bought or found under 'Acquisition / Mode'" +
                  (pickup.AmmoType == WeaponAmmoType.ShotgunShells
                      ? ", or while 'Vanilla Shotgun Shares Shell Reserve' is on."
                      : ".");
            const string inventoryNote = " No effect while 'Storage / Mode' keeps this family as inventory items.";
            var settings = new AmmoFamilySettings
            {
                PurchasableInShop = config.BindHostSetting(section, "Purchasable In Shop", true,
                    "List " + pickup.DisplayName + " in the terminal store. ON by default: buyable " +
                    "weapons are only usable alongside buyable ammunition." + followsWeapons +
                    " Re-read on each terminal redraw."),
                ShopPrice = config.BindHostSetting(section, "Shop Price", DefaultShopPrice(pickup.AmmoType),
                    "Terminal store price in credits for one " + pickup.DisplayName + " pickup, " +
                    "before 'Shop / Shop Price Multiplier'. " + (pickup.IsThrowable
                        ? "Each pickup gives one throw."
                        : "One pickup grants 'Rounds Per Box' rounds when collected.")),
                // Keep the host key stable for existing profiles. Old pack sizes cannot change
                // a throwable's value in either inventory mode.
                RoundsPerBox = pickup.IsThrowable
                    ? config.BindHostSetting(section, "Rounds Per Box", 1,
                        new ConfigDescription("One use per throwable in every storage mode.",
                            new AcceptableValueList<int>(1)))
                    : config.BindHostSetting(section, "Rounds Per Box", pickup.DefaultRoundsGranted,
                        "Rounds one " + pickup.DisplayName + " pickup adds to the reserve or holds in a slot."),
                SpawnsInInteriors = config.BindHostSetting(section, "Spawns In Interiors", true,
                    "Let " + pickup.DisplayName + " spawn as interior loot. On by default - this is " +
                    "how ammunition has always been distributed." + followsWeapons +
                    " A change applies at the next launch."),
                InteriorSpawnRarity = config.BindHostSetting(section, "Interior Spawn Rarity",
                    pickup.DefaultScrapRarity,
                    "Spawn weight in every moon's scrap pool while this pickup spawns as interior loot " +
                    "(see 'Spawns In Interiors'). Higher is more common. Zero keeps the pickup out of " +
                    "the pool. Fixed at launch, so a change applies at the next launch. For a different " +
                    "weight per moon, use LunarConfig."),
                MaxReservePerPlayer = config.BindHostSetting(section, "Max Reserve Per Player",
                    DefaultMaxReserve(pickup.AmmoType),
                    "Most of this family one player can carry in reserve. 0 means unlimited. " +
                    "Pickups, purchase deliveries and the starting reserve stop at it. A reserve " +
                    "already above it is kept and spent normally; nothing more is collected until " +
                    "it drops below. In a lobby the host's value applies." + inventoryNote),
                StartingReserve = config.BindHostSetting(section, "Starting Reserve", 0,
                    "Reserve rounds of this family granted ONCE per save file, the first time that " +
                    "save's reserve is loaded. Raising it later does not re-grant; a save that has " +
                    "already been granted is marked as such in its reserve file. Clamped by 'Max " +
                    "Reserve Per Player'." + inventoryNote),
            };

            if (pickup.AmmoType == WeaponAmmoType.ShotgunShells)
            {
                settings.VanillaShotgunSharesReserve = config.BindHostSetting(section,
                    "Vanilla Shotgun Shares Shell Reserve", true,
                    "Let Lethal Company's own shotgun use this reserve. Off keeps the shell reserve " +
                    "exclusively for Y4NGZ weapons and leaves the vanilla shotgun, its hotbar shells " +
                    "and its HUD exactly vanilla." + inventoryNote);
                settings.VanillaShellsBecomeReserve = config.BindHostSetting(section, "Vanilla Shells Become Reserve", true,
                    "While 'Vanilla Shotgun Shares Shell Reserve' is on: picking up a vanilla shotgun " +
                    "shell banks it into this reserve and the item vanishes, shells already in your " +
                    "hotbar convert the same way, the vanilla shotgun reloads only from this reserve, " +
                    "and the ammo panel shows loaded / reserve for it. Off restores the older behaviour: " +
                    "hotbar shells first, this reserve only as the fallback, no ammo panel on the " +
                    "vanilla shotgun. In a lobby the host's value applies." + inventoryNote);
                settings.RoundsPerVanillaShell = config.BindHostSetting(section, "Rounds Per Vanilla Shell",
                    VanillaShellRules.DefaultRoundsPerShell,
                    new ConfigDescription(
                        "Reserve rounds one vanilla shotgun shell item gives when it is collected or " +
                        "converted, before the ammo-multiplier upgrade. Vanilla loads one shell per item." +
                        inventoryNote,
                        new AcceptableValueRange<int>(VanillaShellRules.MinRoundsPerShell,
                            VanillaShellRules.MaxRoundsPerShell)));
            }

            AmmoFamilies[pickup.AmmoType] = settings;
        }

        // -----------------------------------------------------------------------------------------
        // Application
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// Writes the gameplay numbers in use onto the shared <see cref="WeaponConfig"/> instances of
        /// every weapon bound so far, raising <see cref="WeaponApplied"/> after each. Each key it reads
        /// is pinned (<see cref="HostSetting{T}.Apply"/>), so every reader of it, and the host's
        /// snapshot, plays the value the catalogs hold until the next pass. Plugin Awake runs it after
        /// <see cref="Bind"/> and the legacy key migration, before any registry runs;
        /// <see cref="ArmoryHostSettings"/> runs it again whenever the values in use change: the
        /// host's arrive or are dropped, or a session starts after this player edited a pinned key.
        /// Every pass starts from the authored values, so a second pass with the same values changes
        /// nothing.
        /// </summary>
        internal static void ApplyToCatalogs()
        {
            StorageMode storageBefore = Storage;
            _storageMode?.Apply();
            for (int i = 0; i < BoundWeapons.Count; i++)
            {
                WeaponConfig weapon = BoundWeapons[i];
                if (weapon == null || !Weapons.TryGetValue(weapon.Id, out WeaponContentSettings s))
                    continue;

                ApplyWeapon(weapon, s);
                WeaponApplied?.Invoke(weapon);
            }
            // A held box's tip names what the mode does with it.
            if (Storage != storageBefore)
                AmmoStorage.RaiseChanged();
        }

        /// <summary>Writes one weapon's gameplay numbers in use onto its <see cref="WeaponConfig"/>,
        /// reading each key through <see cref="HostSetting{T}.Apply"/>. Shared by
        /// <see cref="ApplyToCatalogs"/> and <see cref="BindExternalWeapon"/> (#595). A failure leaves
        /// that weapon's values from the last pass standing.</summary>
        private static void ApplyWeapon(WeaponConfig weapon, WeaponContentSettings s)
        {
            try
            {
                if (s.ScrapValue != null)
                    weapon.CreditsWorth = Mathf.Max(0, s.ScrapValue.Apply());
                if (s.EnemyDamageNear != null)
                    weapon.EnemyDamageClose = Mathf.Max(0, s.EnemyDamageNear.Apply());
                if (s.EnemyDamageFar != null)
                    weapon.EnemyDamageFar = Mathf.Max(0, s.EnemyDamageFar.Apply());
                if (s.EnemyForce != null)
                {
                    // Rounded to half blows like the melee key, whatever reaches this from a
                    // hand-edited file; a NaN reads as 0 (#675).
                    float force = s.EnemyForce.Apply();
                    weapon.EnemyForce = MeleeSwingRules.RoundToHalf(
                        force >= MeleeSwingRules.MinEnemyForce
                            ? Mathf.Min(force, MeleeSwingRules.MaxEnemyForce)
                            : MeleeSwingRules.MinEnemyForce);
                }
                if (s.EnemyForceCapNear != null)
                    weapon.EnemyShotForceCapNear = Mathf.Max(1, s.EnemyForceCapNear.Apply());
                if (s.EnemyForceCapMid != null)
                    weapon.EnemyShotForceCapMid = Mathf.Max(1, s.EnemyForceCapMid.Apply());
                if (s.EnemyForceCapFar != null)
                    weapon.EnemyShotForceCapFar = Mathf.Max(1, s.EnemyForceCapFar.Apply());
                if (s.PlayerDamageNear != null)
                    weapon.PlayerDamageClose = Mathf.Max(0, s.PlayerDamageNear.Apply());
                if (s.PlayerDamageFar != null)
                    weapon.PlayerDamageFar = Mathf.Max(0, s.PlayerDamageFar.Apply());
                if (s.FlameEnemyDamagePerSecond != null)
                    FlamethrowerStreamDriver.SetDamagePerSecond(s.FlameEnemyDamagePerSecond.Apply());
                if (s.FlamePlayerDamage != null && s.FlamePlayerDamageIntervalSeconds != null)
                    FlamethrowerStreamDriver.SetPlayerBurn(
                        s.FlamePlayerDamage.Apply(), s.FlamePlayerDamageIntervalSeconds.Apply());
                if (weapon.Rocket != null)
                {
                    // Ranges are clamped by each key's AcceptableValueRange (#531).
                    RocketTuning rocket = weapon.Rocket;
                    if (s.ExplosionKillRange != null)
                        rocket.KillRangeMeters = s.ExplosionKillRange.Apply();
                    if (s.ExplosionDamageRange != null)
                        rocket.DamageRangeMeters = s.ExplosionDamageRange.Apply();
                    if (s.ExplosionPlayerDamage != null)
                        rocket.PlayerDamage = s.ExplosionPlayerDamage.Apply();
                    if (s.DirectHitEnemyDamage != null)
                        rocket.DirectHitEnemyDamage = s.DirectHitEnemyDamage.Apply();
                    if (s.RocketSelfDamage != null)
                        rocket.SelfDamage = s.RocketSelfDamage.Apply();
                    if (s.ExplosionNoiseRange != null)
                        rocket.BlastNoiseRangeMeters = Mathf.Clamp(s.ExplosionNoiseRange.Apply(), 0f, RocketRules.MaxBlastNoiseRangeMeters);
                    if (s.ExplosionNoiseLoudness != null)
                        rocket.BlastNoiseLoudness = Mathf.Clamp01(s.ExplosionNoiseLoudness.Apply());
                }
                if (weapon.Chainsaw != null)
                {
                    // Clamped again here, not only by each key's AcceptableValueRange (#531):
                    // the meter and tick arithmetic must never see a zero or negative period,
                    // whatever reaches this from a hand-edited file.
                    ChainsawTuning chainsaw = weapon.Chainsaw;
                    if (s.RevBudgetSeconds != null)
                        chainsaw.RevBudgetSeconds = Mathf.Clamp(s.RevBudgetSeconds.Apply(), 1f, 120f);
                    if (s.PullDurationSeconds != null)
                        chainsaw.PullDurationSeconds = Mathf.Clamp(s.PullDurationSeconds.Apply(), 0.2f, 10f);
                    if (s.DamageTickInterval != null)
                        chainsaw.DamageTickInterval = Mathf.Clamp(s.DamageTickInterval.Apply(), 0.05f, 2f);
                    if (s.EnemyDamagePerTick != null)
                        chainsaw.EnemyDamagePerTick = Mathf.Clamp(s.EnemyDamagePerTick.Apply(), 0, 20);
                    if (s.PlayerDamagePerTick != null)
                        chainsaw.PlayerDamagePerTick = Mathf.Clamp(s.PlayerDamagePerTick.Apply(), 0, 100);
                    if (s.PullFailChance != null)
                        chainsaw.PullFailChance = Mathf.Clamp(s.PullFailChance.Apply(), 0f, 0.95f);
                    if (s.PullsToStart != null)
                        chainsaw.PullsToStart = Mathf.Clamp(
                            s.PullsToStart.Apply(), ChainsawRules.MinPullsToStart, ChainsawRules.MaxPullsToStart);
                }
                if (weapon.MeleeSwing != null)
                {
                    // Clamped again here, not only by each key's AcceptableValueRange (#675):
                    // ClampProfile also rounds the enemy force to half blows, whatever reaches
                    // this from a hand-edited file.
                    MeleeSwingProfile swing = weapon.MeleeSwing;
                    if (s.MeleeEnemyForce != null)
                        swing.EnemyForce = s.MeleeEnemyForce.Apply();
                    if (s.MeleeSwingCadenceSeconds != null)
                        swing.CadenceSeconds = s.MeleeSwingCadenceSeconds.Apply();
                    if (s.MeleePlayerDamage != null)
                        swing.PlayerDamage = s.MeleePlayerDamage.Apply();
                    MeleeSwingRules.ClampProfile(swing);
                }
                if (weapon.Extinguisher != null)
                {
                    // Clamped again here, not only by each key's AcceptableValueRange (#675):
                    // the drain and the cone must never see a zero or NaN period or length,
                    // whatever reaches this from a hand-edited file.
                    ExtinguisherTuning extinguisher = weapon.Extinguisher;
                    if (s.ExtinguisherChargeSeconds != null)
                        extinguisher.ChargeSeconds = ExtinguisherRules.ClampChargeSeconds(s.ExtinguisherChargeSeconds.Apply());
                    if (s.ExtinguisherRangeMetres != null)
                        extinguisher.RangeMetres = ExtinguisherRules.ClampRangeMetres(s.ExtinguisherRangeMetres.Apply());
                    if (s.ExtinguisherSlowMultiplier != null)
                        extinguisher.SlowMultiplier = ExtinguisherRules.ClampSlowMultiplier(s.ExtinguisherSlowMultiplier.Apply());
                    if (s.ExtinguisherSlowSeconds != null)
                        extinguisher.SlowSeconds = ExtinguisherRules.ClampSlowSeconds(s.ExtinguisherSlowSeconds.Apply());
                    if (s.ExtinguisherBlindEnabled != null)
                        extinguisher.BlindEnabled = s.ExtinguisherBlindEnabled.Apply();
                    if (s.ExtinguisherBlindSeconds != null)
                        extinguisher.BlindSeconds = ExtinguisherRules.ClampBlindSeconds(s.ExtinguisherBlindSeconds.Apply());
                }
                if (weapon.GrenadeLauncher != null)
                {
                    GrenadeLauncherTuning gl = weapon.GrenadeLauncher;
                    if (s.GrenadeArmingDistance != null)
                        gl.ArmingDistanceMeters = GrenadeLauncherRules.ClampArmingDistance(s.GrenadeArmingDistance.Apply());
                    if (s.GrenadeFallbackFuse != null)
                        gl.FallbackFuseSeconds = GrenadeLauncherRules.ClampFallbackFuse(s.GrenadeFallbackFuse.Apply());
                    if (s.GrenadeKillRange != null)
                        gl.KillRangeMeters = Mathf.Clamp(s.GrenadeKillRange.Apply(), 0f, 15f);
                    if (s.GrenadeDamageRange != null)
                        gl.DamageRangeMeters = Mathf.Clamp(s.GrenadeDamageRange.Apply(), 0f, 25f);
                    if (s.GrenadePlayerDamage != null)
                        gl.PlayerDamage = Mathf.Clamp(s.GrenadePlayerDamage.Apply(), 0, 100);
                    if (s.GrenadeDirectHitEnemyDamage != null)
                        gl.DirectHitEnemyDamage = Mathf.Clamp(s.GrenadeDirectHitEnemyDamage.Apply(), 0, 50);
                    if (s.GrenadeSelfDamage != null)
                        gl.SelfDamage = s.GrenadeSelfDamage.Apply();
                }
                if (weapon.NetGun != null)
                {
                    NetGunTuning ng = weapon.NetGun;
                    if (s.NetRangeMeters != null)
                        ng.MaxRangeMeters = NetGunRules.ClampRange(s.NetRangeMeters.Apply());
                    if (s.NetEnemyDurationSeconds != null)
                        ng.EnemyDurationSeconds = NetGunRules.ClampEnemyDuration(s.NetEnemyDurationSeconds.Apply());
                    if (s.NetPlayerBreakSeconds != null)
                        ng.PlayerActiveBreakSeconds = NetGunRules.ClampPlayerBreakSeconds(s.NetPlayerBreakSeconds.Apply());
                    if (s.NetPlayerSlowMultiplier != null)
                        ng.PlayerSlowMultiplier = NetGunRules.ClampSlowMultiplier(s.NetPlayerSlowMultiplier.Apply());
                }
                if (weapon.RiotShield != null)
                {
                    RiotShieldTuning rs = weapon.RiotShield;
                    if (s.ShieldBlockHalfAngleDegrees != null)
                        rs.BlockHalfAngleDegrees = RiotShieldRules.ClampBlockHalfAngle(s.ShieldBlockHalfAngleDegrees.Apply());
                    if (s.ShieldBracedMoveMultiplier != null)
                        rs.BracedMoveMultiplier = RiotShieldRules.ClampMoveMultiplier(s.ShieldBracedMoveMultiplier.Apply());
                    if (s.ShieldBracedTurnMultiplier != null)
                        rs.BracedTurnMultiplier = RiotShieldRules.ClampTurnMultiplier(s.ShieldBracedTurnMultiplier.Apply());
                    if (s.ShieldKnockbackScale != null)
                        rs.KnockbackScale = RiotShieldRules.ClampKnockbackScale(s.ShieldKnockbackScale.Apply());
                    if (s.ShieldStaminaDrainScale != null)
                        rs.StaminaDrainScale = RiotShieldRules.ClampStaminaDrainScale(s.ShieldStaminaDrainScale.Apply());
                    if (s.ShieldBashCooldownSeconds != null)
                        rs.BashCooldownSeconds = RiotShieldRules.ClampBashCooldown(s.ShieldBashCooldownSeconds.Apply());
                }
                if (s.MagazineSize != null)
                    weapon.MagazineSize = Mathf.Max(1, s.MagazineSize.Apply());
                if (s.Weight != null)
                    weapon.Weight = Mathf.Max(1f, s.Weight.Apply());
                if (s.TwoHanded != null)
                    weapon.TwoHanded = s.TwoHanded.Apply();
                if (s.SpreadMultiplier != null || s.FireCadenceMultiplier != null)
                {
                    AuthoredShot authored = AuthoredShotOf(weapon);
                    if (s.SpreadMultiplier != null)
                        weapon.SpreadDegrees = Mathf.Max(0f, authored.SpreadDegrees * Mathf.Max(0f, s.SpreadMultiplier.Apply()));

                    if (s.FireCadenceMultiplier != null)
                    {
                        float cadence = Mathf.Max(0.01f, s.FireCadenceMultiplier.Apply());
                        if (authored.RoundsPerMinute > 0f)
                            weapon.RoundsPerMinute = authored.RoundsPerMinute * cadence;
                        else if (authored.FireCooldownSeconds > 0f)
                            weapon.FireCooldownSeconds = authored.FireCooldownSeconds / cadence;
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning(
                    $"[Y4NGZArmoryConfig] Could not apply config to {weapon.DisplayName}; " +
                    $"its values from the last pass stand: {e.Message}");
            }
        }

        /// <summary>The weapon's authored spread and rate, recorded on its first pass.</summary>
        private static AuthoredShot AuthoredShotOf(WeaponConfig weapon)
        {
            if (!AuthoredShots.TryGetValue(weapon, out AuthoredShot authored))
            {
                authored = new AuthoredShot
                {
                    SpreadDegrees = weapon.SpreadDegrees,
                    RoundsPerMinute = weapon.RoundsPerMinute,
                    FireCooldownSeconds = weapon.FireCooldownSeconds,
                };
                AuthoredShots[weapon] = authored;
            }
            return authored;
        }

        // -----------------------------------------------------------------------------------------
        // Read accessors. Every one tolerates an unbound entry, because the ammo catalog's lambdas
        // can run while an entry is unbound: before Awake binds it, or after a failed load.
        // -----------------------------------------------------------------------------------------

        private static WeaponContentSettings ForWeapon(string weaponId) =>
            weaponId != null && Weapons.TryGetValue(weaponId, out WeaponContentSettings s) ? s : null;

        private static AmmoFamilySettings ForFamily(WeaponAmmoType type) =>
            AmmoFamilies.TryGetValue(type, out AmmoFamilySettings s) ? s : null;

        /// <summary>False only when a user has explicitly switched the weapon off.</summary>
        internal static bool IsWeaponEnabled(string weaponId)
        {
            WeaponContentSettings s = ForWeapon(weaponId);
            return s?.Enabled == null || s.Enabled.Value;
        }

        /// <summary>The weapon's facts for <see cref="WeaponAcquisition"/>, read now: its 'Enabled', its
        /// world bundle (<see cref="NativeWeaponRegistry.IsHiddenForMissingBundle"/>), and its shop and
        /// interior toggles and rarity, at their code defaults when unbound.</summary>
        internal static WeaponAcquisitionInput AcquisitionInput(WeaponConfig weapon)
        {
            WeaponContentSettings s = ForWeapon(weapon.Id);
            return new WeaponAcquisitionInput(
                IsWeaponEnabled(weapon.Id),
                !NativeWeaponRegistry.IsHiddenForMissingBundle(weapon),
                s?.PurchasableInShop == null || s.PurchasableInShop.Value,
                s?.SpawnsInInteriors != null ? s.SpawnsInInteriors.Value : weapon.SpawnsInInteriorsDefault,
                s?.InteriorSpawnRarity != null ? s.InteriorSpawnRarity.Value : DefaultWeaponInteriorRarity);
        }

        /// <summary>Whether the store lists <paramref name="weapon"/> under the current
        /// <see cref="Acquisition"/>; the purchase predicate asks on each terminal redraw. Nothing is
        /// listed while a lobby client waits for its host's settings.</summary>
        internal static bool IsWeaponInShop(WeaponConfig weapon) =>
            !WaitingForHostSettings && WeaponAcquisition.InShop(Acquisition, AcquisitionInput(weapon));

        internal static int WeaponShopPrice(string weaponId, int fallback)
        {
            WeaponContentSettings s = ForWeapon(weaponId);
            int raw = s?.ShopPrice != null ? s.ShopPrice.Value : fallback;
            return ScalePrice(raw);
        }

        /// <summary>The weapon's interior spawn weight under the current <see cref="Acquisition"/>,
        /// handed to DawnLib once, at registration.</summary>
        internal static int WeaponInteriorWeight(WeaponConfig weapon) =>
            WeaponAcquisition.InteriorWeight(Acquisition, AcquisitionInput(weapon));

        /// <summary>Whether <paramref name="family"/> can be bought or found under the current
        /// <see cref="Acquisition"/> (<see cref="WeaponAcquisition.AmmoFamilyAvailable"/>), judged
        /// over the weapons bound so far. Allocates nothing: the store asks on each terminal redraw.</summary>
        internal static bool IsAmmoFamilyAvailable(WeaponAmmoType family) =>
            WeaponAcquisition.AmmoFamilyAvailable(family, VanillaShotgunSharesShellReserve, Acquisition,
                BoundWeapons, AcquisitionFacts);

        /// <summary>Whether the store lists <paramref name="type"/>: its own 'Purchasable In Shop' and
        /// <see cref="IsAmmoFamilyAvailable"/>, and not while a lobby client waits for its host's
        /// settings. The purchase predicate asks on each terminal redraw.</summary>
        internal static bool IsAmmoInShop(WeaponAmmoType type)
        {
            AmmoFamilySettings s = ForFamily(type);
            return !WaitingForHostSettings
                && s?.PurchasableInShop != null && s.PurchasableInShop.Value && IsAmmoFamilyAvailable(type);
        }

        internal static int AmmoShopPrice(WeaponAmmoType type)
        {
            AmmoFamilySettings s = ForFamily(type);
            int raw = s?.ShopPrice != null ? s.ShopPrice.Value : DefaultShopPrice(type);
            return ScalePrice(raw);
        }

        /// <summary>The family's interior spawn weight: its rarity while its 'Spawns In Interiors' is on
        /// and <see cref="IsAmmoFamilyAvailable"/>, else 0; <paramref name="defaultRarity"/> stands in
        /// for an unbound family. Handed to DawnLib once, at registration.</summary>
        internal static int AmmoInteriorWeight(WeaponAmmoType type, int defaultRarity)
        {
            if (!IsAmmoFamilyAvailable(type))
                return 0;

            AmmoFamilySettings s = ForFamily(type);
            if (s == null)
                return Math.Max(0, defaultRarity);
            if (s.SpawnsInInteriors != null && !s.SpawnsInInteriors.Value)
                return 0;
            return s.InteriorSpawnRarity != null
                ? Math.Max(0, s.InteriorSpawnRarity.Value)
                : Math.Max(0, defaultRarity);
        }

        internal static int RoundsPerBox(WeaponAmmoType type, int fallback)
        {
            AmmoFamilySettings s = ForFamily(type);
            return s?.RoundsPerBox != null ? Math.Max(0, s.RoundsPerBox.Value) : Math.Max(0, fallback);
        }

        /// <summary>The per-player cap, in <see cref="AmmoReserve.MaximumFor"/>'s units:
        /// <c>int.MaxValue</c> when the configured value is zero (unlimited).</summary>
        internal static int MaxReserve(WeaponAmmoType type)
        {
            AmmoFamilySettings s = ForFamily(type);
            int configured = s?.MaxReservePerPlayer != null
                ? s.MaxReservePerPlayer.Value
                : DefaultMaxReserve(type);
            return configured <= 0 ? int.MaxValue : configured;
        }

        internal static int StartingReserve(WeaponAmmoType type)
        {
            AmmoFamilySettings s = ForFamily(type);
            return s?.StartingReserve != null ? Math.Max(0, s.StartingReserve.Value) : 0;
        }

        /// <summary>'Vanilla Shotgun Shares Shell Reserve', false while shotgun shells are inventory
        /// items: Better Armory shell boxes then never feed the stock shotgun, which reloads from
        /// vanilla shells only.</summary>
        internal static bool VanillaShotgunSharesShellReserve
        {
            get
            {
                if (AmmoStorage.UsesInventory(WeaponAmmoType.ShotgunShells))
                    return false;
                AmmoFamilySettings s = ForFamily(WeaponAmmoType.ShotgunShells);
                return s?.VanillaShotgunSharesReserve == null || s.VanillaShotgunSharesReserve.Value;
            }
        }

        /// <summary>Owner-local conversion stays enabled before the shotgun family binds (#680).</summary>
        internal static bool VanillaShellsBecomeReserve
        {
            get
            {
                AmmoFamilySettings s = ForFamily(WeaponAmmoType.ShotgunShells);
                return s?.VanillaShellsBecomeReserve == null || s.VanillaShellsBecomeReserve.Value;
            }
        }

        /// <summary>Bounded reserve grant for one vanilla shell before upgrade scaling (#680).</summary>
        internal static int RoundsPerVanillaShell
        {
            get
            {
                AmmoFamilySettings s = ForFamily(WeaponAmmoType.ShotgunShells);
                int configured = s?.RoundsPerVanillaShell != null
                    ? s.RoundsPerVanillaShell.Value
                    : VanillaShellRules.DefaultRoundsPerShell;
                return VanillaShellRules.ClampRoundsPerShell(configured);
            }
        }

        /// <summary>Both local switches must opt into the shared shotgun-shell pool (#680).</summary>
        internal static bool VanillaShotgunSharedPool =>
            VanillaShellRules.SharedPoolEnabled(VanillaShotgunSharesShellReserve, VanillaShellsBecomeReserve);

        private static int ScalePrice(int raw)
        {
            float multiplier = ShopPriceMultiplier != null ? ShopPriceMultiplier.Value : 1f;
            return Math.Max(0, Mathf.RoundToInt(Math.Max(0, raw) * Mathf.Max(0f, multiplier)));
        }
    }
}
