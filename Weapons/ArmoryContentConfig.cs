using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Per-weapon settings, one section per <see cref="WeaponCatalog"/> entry (#269).
    ///
    /// Native weapons get the full set. The two surviving cloned weapons (flame thrower, grenade
    /// launcher) get only the knobs that reach a real seam on the clone path — see
    /// <see cref="ArmoryContentConfig"/> for the list of what is deliberately absent and why.
    /// A null entry means "this weapon does not expose that knob", never "read zero".
    /// </summary>
    internal sealed class WeaponContentSettings
    {
        internal ConfigEntry<bool> Enabled;
        internal ConfigEntry<bool> PurchasableInShop;
        internal ConfigEntry<int> ShopPrice;
        internal ConfigEntry<bool> SpawnsInInteriors;
        internal ConfigEntry<int> InteriorSpawnRarity;
        internal ConfigEntry<int> ScrapValue;

        /// <summary>Vanilla enemy "force", authored directly (#286). Native weapons only.</summary>
        internal ConfigEntry<int> EnemyDamageNear;
        internal ConfigEntry<int> EnemyDamageFar;

        /// <summary>Friendly-fire damage in player HP (#286). Native weapons only.</summary>
        internal ConfigEntry<int> PlayerDamageNear;
        internal ConfigEntry<int> PlayerDamageFar;

        internal ConfigEntry<int> MagazineSize;
        internal ConfigEntry<float> FireCadenceMultiplier;
        internal ConfigEntry<float> SpreadMultiplier;
        internal ConfigEntry<float> Weight;
        internal ConfigEntry<bool> TwoHanded;
        internal ConfigEntry<bool> TwoHandedAnimation;

        /// <summary>Flame thrower only (#286): the stream driver resolves its own damage on its own
        /// tick and never enters the shared ballistics path, so it gets its own two keys instead of
        /// the near/far curves. Null on every other weapon.</summary>
        internal ConfigEntry<int> FlameEnemyDamagePerTick;
        internal ConfigEntry<float> FlameDamageTickSeconds;
    }

    /// <summary>Per-ammo-family settings, one section per <see cref="WeaponAmmoType"/>.</summary>
    internal sealed class AmmoFamilySettings
    {
        internal ConfigEntry<bool> PurchasableInShop;
        internal ConfigEntry<int> ShopPrice;
        internal ConfigEntry<int> RoundsPerBox;
        internal ConfigEntry<bool> SpawnsInInteriors;
        internal ConfigEntry<int> InteriorSpawnRarity;
        internal ConfigEntry<int> MaxReservePerPlayer;
        internal ConfigEntry<int> StartingReserve;

        /// <summary>Shotgun shells only; null on every other family.</summary>
        internal ConfigEntry<bool> VanillaShotgunSharesReserve;
    }

    /// <summary>
    /// The weapon and ammunition content surface (#269, phase 4 of the split in #264).
    ///
    /// <b>Defaults are the shipped Better Armory experience.</b> Every gameplay number here is still
    /// the value the code carried as a constant before this file existed: damage, magazine and weight
    /// come off the <see cref="WeaponConfig"/> the section is generated from, ammo rarities stay
    /// 18/18/18/18/12, and the grenade reserve cap stays 2.
    ///
    /// The two deliberate exceptions are the shop toggles. Both "Purchasable In Shop" defaults --
    /// weapons and ammunition families alike -- ship ON (#270): a standalone weapons pack whose
    /// weapons cannot be bought is not the mod anyone installs. Weapon interior spawning still
    /// defaults OFF, and ammunition interior spawning still defaults ON, exactly as before. Existing
    /// config files are untouched: BepInEx only writes a default for a key the file does not define,
    /// so a player who already turned the shop off keeps it off.
    ///
    /// <b>Where the values land.</b> <see cref="ApplyToCatalogs"/> writes the gameplay numbers back
    /// onto the shared <see cref="WeaponConfig"/> instances once, during plugin Awake and BEFORE any
    /// registry builds a prefab or an <c>Item</c>. That is deliberate: roughly forty call sites read
    /// <c>config.MagazineSize</c>, <c>config.EnemyDamageClose</c> and friends across ballistics, reload,
    /// save/load and the HUD, and routing each of them through a config lookup would put a
    /// dictionary probe on per-shot paths and invite exactly the static-initialiser ordering fault
    /// this method avoids by construction.
    ///
    /// <b>Host authority.</b> Damage is resolved SERVER-SIDE in
    /// <see cref="Y4NGZWeaponBallistics"/>, so damage numbers follow the host. Everything else here
    /// — magazine size, cadence, spread, weight, prices, rarities, reserve caps — is evaluated
    /// locally on each machine, so those values MUST MATCH across players or the two will disagree
    /// about how much a magazine holds. The config descriptions say which is which.
    /// </summary>
    internal static class ArmoryContentConfig
    {
        internal const string ShopSection = "Shop";

        /// <summary>Interior spawn rarity a weapon uses when its (default-off) toggle is turned on.</summary>
        internal const int DefaultWeaponInteriorRarity = 8;

        private static readonly Dictionary<string, WeaponContentSettings> Weapons =
            new Dictionary<string, WeaponContentSettings>(StringComparer.Ordinal);

        private static readonly Dictionary<WeaponAmmoType, AmmoFamilySettings> AmmoFamilies =
            new Dictionary<WeaponAmmoType, AmmoFamilySettings>();

        private static bool _applied;

        internal static ConfigEntry<float> ShopPriceMultiplier { get; private set; }

        // -----------------------------------------------------------------------------------------
        // Family identity. The section name and the shop defaults are authored here rather than on
        // AmmoPickupConfig so a family keeps one name in the config file even if its pickup item is
        // renamed (the ".357" saga: the pickup is "Small Caliber Rounds", the old key never was).
        // -----------------------------------------------------------------------------------------

        internal static string FamilyName(WeaponAmmoType type)
        {
            switch (type)
            {
                case WeaponAmmoType.ShotgunShells: return "Shotgun Shells";
                case WeaponAmmoType.SmallCaliberRounds: return "Small Caliber Rounds";
                case WeaponAmmoType.HeavyCaliberRounds: return "Heavy Caliber Rounds";
                case WeaponAmmoType.Fuel: return "Fuel";
                case WeaponAmmoType.Grenades: return "Grenades";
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
                default: return 20;
            }
        }

        /// <summary>Pre-phase reserve cap, in the units <c>0 = unlimited</c> now uses. Grenades kept
        /// their hard cap of two; every other family was <c>int.MaxValue</c>.</summary>
        private static int DefaultMaxReserve(WeaponAmmoType type) =>
            type == WeaponAmmoType.Grenades ? 2 : 0;

        internal static string WeaponSection(WeaponConfig config) => "Weapon: " + config.DisplayName;

        internal static string AmmoSection(WeaponAmmoType type) => "Ammo: " + FamilyName(type);

        // -----------------------------------------------------------------------------------------
        // Binding
        // -----------------------------------------------------------------------------------------

        internal static void Bind(ConfigFile config)
        {
            if (config == null)
                return;

            ShopPriceMultiplier = config.Bind(ShopSection, "Shop Price Multiplier", 1f,
                "Multiplier applied to every Y4NGZ weapon and ammunition shop price before it is " +
                "shown in the terminal. 1.0 leaves each 'Shop Price' exactly as configured. Prices " +
                "are re-read on each terminal redraw, so this takes effect without a restart. " +
                "Terminal purchases are host-authoritative, but the printed price comes from the " +
                "reading player's config - keep this identical across a lobby.");

            Weapons.Clear();
            foreach (WeaponConfig weapon in WeaponCatalog.AllRegistered())
                BindWeapon(config, weapon);

            AmmoFamilies.Clear();
            foreach (AmmoPickupConfig pickup in AmmoPickupCatalog.All())
                BindAmmoFamily(config, pickup);
        }

        private static void BindWeapon(ConfigFile config, WeaponConfig weapon)
        {
            if (weapon == null || Weapons.ContainsKey(weapon.Id))
                return;

            string section = WeaponSection(weapon);
            var settings = new WeaponContentSettings
            {
                Enabled = config.Bind(section, "Enabled", true,
                    "Register this weapon at all. When false it is never built, never registered as " +
                    "an item, never appears in the shop or in interiors, and is dropped from the " +
                    "LUCKY-8 prize pool. Existing saves holding one will find the item missing, so " +
                    "prefer the shop and interior toggles below for balance changes. " +
                    "Registration is per machine: every player in a lobby must agree."),
                PurchasableInShop = config.Bind(section, "Purchasable In Shop", true,
                    "List this weapon in the terminal store. ON by default: a buyable armoury is " +
                    "what this mod is for. Turn it off to keep this weapon out of the store " +
                    "without disabling it. Purchases are host-authoritative, but the printed " +
                    "listing comes from the reading player's config."),
                ShopPrice = config.Bind(section, "Shop Price", weapon.CreditsWorth,
                    "Terminal store price in credits, before 'Shop / Shop Price Multiplier'. " +
                    "Re-read on each terminal redraw."),
                SpawnsInInteriors = config.Bind(section, "Spawns In Interiors", false,
                    "Let this weapon spawn as interior loot. Off by default: weapons have never " +
                    "spawned in interiors and turning one on is a real balance change."),
                InteriorSpawnRarity = config.Bind(section, "Interior Spawn Rarity",
                    DefaultWeaponInteriorRarity,
                    "Spawn weight in every moon's scrap pool, used only while 'Spawns In Interiors' " +
                    "is on. Higher is more common; compare against the ammunition families' 18 and " +
                    "vanilla scrap, which runs from about 5 to 100. Zero also removes the weapon " +
                    "from the pool. Weights are recomputed every round, so this needs no restart."),
                ScrapValue = config.Bind(section, "Scrap Value", weapon.CreditsWorth,
                    "Credits this weapon is worth when sold as scrap. Applied when the item is " +
                    "built, so it takes a restart, and it is read on the host when a spawned " +
                    "instance rolls its value."),

                // Carry weight and the two-handed pair are common to BOTH generations (#285): they
                // are plain Item fields, so the clone path can set them just as the native path
                // does. The key name and description below are unchanged from when this was
                // native-only, so an existing config file carries over without migration.
                Weight = config.Bind(section, "Weight", weapon.Weight,
                    "Carried weight in Lethal Company's units, where 1.0 is weightless and each " +
                    "0.01 above it is one pound in the HUD. Applied when the item is built, so it " +
                    "takes a restart."),
                TwoHanded = config.Bind(section, "Two Handed", weapon.TwoHanded,
                    "Whether carrying this weapon occupies both hands, which blocks the sprint, " +
                    "ladder and second-item interactions a one-handed item allows. Applied when " +
                    "the item is built, so it takes a restart. Evaluated per machine: every " +
                    "player in a lobby must use the same value."),
                TwoHandedAnimation = config.Bind(section, "Two Handed Animation", weapon.TwoHandedAnimation,
                    "Whether the player's third-person carry pose uses the two-handed hold. " +
                    "Applied when the item is built, so it takes a restart, and every player in a " +
                    "lobby must use the same value. CAUTION: this is a pose, not a rule - setting " +
                    "it against what the weapon's authored hold was built for makes the model sit " +
                    "wrong in other players' hands even though it looks correct in your own."),
            };

            // The cloned generation stops here. Damage and spread never reach the clone - it fires
            // through vanilla ShootGun / its own projectile driver - and only the grenade
            // launcher's magazine is parameterised.
            if (weapon.Native)
            {
                // TWO SCALES, TWO KEY PAIRS (#286). The retired "Damage Near"/"Damage Far" pair meant
                // player HP and was divided by 20 and clamped to [1, 5] before it reached a creature,
                // so a value tuned there could not mean the same thing in both places and could not
                // move an enemy number at all outside that clamp. The old keys are NOT migrated into
                // these — see ArmoryConfigMigration.RetiredKeys — because a carried-over 55 would
                // read as 55 force, which one-shots every creature in the game.
                settings.EnemyDamageNear = config.Bind(section, "Enemy Damage Near", weapon.EnemyDamageClose,
                    "Damage dealt to CREATURES at point-blank range, falling off linearly to 'Enemy " +
                    "Damage Far' at the weapon's maximum range. This is Lethal Company's own enemy " +
                    "damage scale, NOT player health: most creatures have between 1 and 10 hit " +
                    "points (a Bracken has 5, a Hoarding Bug 3, a Thumper 6) and a shovel hits for " +
                    "1, so 1 to 3 is the normal range for a weapon here and small changes are large " +
                    "balance changes. On a weapon that fires a pattern this is PER PELLET - the " +
                    "Heavy Shotgun's ten pellets each apply this value at their own distance. Zero " +
                    "means the weapon does not damage creatures at all. HOST-AUTHORITATIVE: enemy " +
                    "damage is resolved on the server, so the host's value is the one that lands.");
                settings.EnemyDamageFar = config.Bind(section, "Enemy Damage Far", weapon.EnemyDamageFar,
                    "Damage dealt to CREATURES at maximum range, on the same 1-to-10 enemy scale as " +
                    "'Enemy Damage Near' and per pellet in the same way. HOST-AUTHORITATIVE.");
                settings.PlayerDamageNear = config.Bind(section, "Player Damage Near", weapon.PlayerDamageClose,
                    "Friendly-fire damage dealt to PLAYERS at point-blank range, falling off " +
                    "linearly to 'Player Damage Far' at the weapon's maximum range. This is player " +
                    "health, where a player has 100 - so it is a completely different scale from the " +
                    "'Enemy Damage' pair above and must not be tuned against it. Applied once per " +
                    "shot rather than per pellet. Resolved on the victim's own machine.");
                settings.PlayerDamageFar = config.Bind(section, "Player Damage Far", weapon.PlayerDamageFar,
                    "Friendly-fire damage dealt to PLAYERS at maximum range, out of 100 player " +
                    "health. Same scale as 'Player Damage Near'.");
                settings.MagazineSize = config.Bind(section, "Magazine Size", weapon.MagazineSize,
                    "Rounds the weapon holds when full. Read locally by every player's reload, HUD " +
                    "and save/load path, so this MUST MATCH across a lobby - a mismatch makes two " +
                    "players disagree about when the gun is empty.");
                settings.FireCadenceMultiplier = config.Bind(section, "Fire Cadence Multiplier", 1f,
                    "Multiplier on the weapon's rate of fire. 2.0 fires twice as fast, 0.5 half as " +
                    "fast. Applied to the authored rounds-per-minute (or, on a weapon that has " +
                    "none, to its shot cooldown). Evaluated locally: keep it identical across a lobby.");
                settings.SpreadMultiplier = config.Bind(section, "Spread Multiplier", 1f,
                    "Multiplier on the weapon's base spread cone, before the movement, stance, shot " +
                    "and recoil bloom terms. Below 1 tightens the pattern. The crosshair is sized " +
                    "from the same number, so it follows automatically. Pellets are resolved on the " +
                    "shooter's machine.");
            }
            else if (weapon.Id == WeaponCatalog.GrenadeLauncherId)
            {
                settings.MagazineSize = config.Bind(section, "Magazine Size", weapon.MagazineSize,
                    "Grenades the launcher holds when full. Read locally by the reload path, so " +
                    "this MUST MATCH across a lobby.");
            }

            // The flame thrower is not native, so the block above does not reach it - and its damage
            // would not fit those keys anyway (#286). It resolves a truncated cone on a repeating
            // server-side tick in FlamethrowerStreamDriver rather than tracing pellets, so what it
            // exposes is "how much per tick" and "how often", not a near/far falloff.
            if (weapon.Id == WeaponCatalog.FlameThrowerId)
            {
                settings.FlameEnemyDamagePerTick = config.Bind(section, "Enemy Damage Per Tick",
                    FlamethrowerStreamDriver.DefaultDirectDamage,
                    "Direct damage dealt to CREATURES caught in the stream on each damage tick. On " +
                    "Lethal Company's enemy scale, where most creatures have between 1 and 10 hit " +
                    "points and a shovel hits for 1. This is on TOP of the burning effect the stream " +
                    "applies, which ticks for 1 on its own - so the shipped 1 per second here is " +
                    "about 2 health per second in total. HOST-AUTHORITATIVE: the stream is resolved " +
                    "on the server.");
                settings.FlameDamageTickSeconds = config.Bind(section, "Damage Tick Interval Seconds",
                    FlamethrowerStreamDriver.DefaultDamageInterval,
                    "Seconds between damage ticks while a creature is held in the stream. Lower is " +
                    "faster and therefore more damage per second; 1.0 is the shipped value. Clamped " +
                    "to between 0.1 and 10. HOST-AUTHORITATIVE, same as 'Enemy Damage Per Tick'.");
            }

            Weapons[weapon.Id] = settings;
        }

        private static void BindAmmoFamily(ConfigFile config, AmmoPickupConfig pickup)
        {
            if (pickup == null || AmmoFamilies.ContainsKey(pickup.AmmoType))
                return;

            string section = AmmoSection(pickup.AmmoType);
            var settings = new AmmoFamilySettings
            {
                PurchasableInShop = config.Bind(section, "Purchasable In Shop", true,
                    "List " + pickup.DisplayName + " in the terminal store. ON by default: buyable " +
                    "weapons are only usable alongside buyable ammunition. Interior spawning stays " +
                    "on as well, so ammunition is both found and bought."),
                ShopPrice = config.Bind(section, "Shop Price", DefaultShopPrice(pickup.AmmoType),
                    "Terminal store price in credits for one " + pickup.DisplayName + " pickup, " +
                    "before 'Shop / Shop Price Multiplier'. One purchase delivers one pickup, which " +
                    "grants 'Rounds Per Box' rounds when collected."),
                RoundsPerBox = config.Bind(section, "Rounds Per Box", pickup.DefaultRoundsGranted,
                    "Reserve rounds granted when one " + pickup.DisplayName + " pickup is collected. " +
                    "Each player consumes their own pickup locally."),
                SpawnsInInteriors = config.Bind(section, "Spawns In Interiors", true,
                    "Let " + pickup.DisplayName + " spawn as interior loot. On by default - this is " +
                    "how ammunition has always been distributed."),
                InteriorSpawnRarity = config.Bind(section, "Interior Spawn Rarity",
                    pickup.DefaultScrapRarity,
                    "Spawn weight in every moon's scrap pool, used only while 'Spawns In Interiors' " +
                    "is on. Higher is more common. Zero also removes the pickup from the pool. " +
                    "Weights are recomputed every round, so this needs no restart."),
                MaxReservePerPlayer = config.Bind(section, "Max Reserve Per Player",
                    DefaultMaxReserve(pickup.AmmoType),
                    "Hard cap on how much of this family one player may carry in reserve. 0 means " +
                    "unlimited. Enforced on pickup, on purchase delivery and on the reserve file " +
                    "itself, so lowering it clamps an over-full reserve on the next save. The " +
                    "reserve is per player and per save, so this is a local rule, not a host one."),
                StartingReserve = config.Bind(section, "Starting Reserve", 0,
                    "Reserve rounds of this family granted ONCE per save file, the first time that " +
                    "save's reserve is loaded. Raising it later does not re-grant; a save that has " +
                    "already been granted is marked as such in its reserve file. Clamped by 'Max " +
                    "Reserve Per Player'."),
            };

            if (pickup.AmmoType == WeaponAmmoType.ShotgunShells)
            {
                settings.VanillaShotgunSharesReserve = config.Bind(section,
                    "Vanilla Shotgun Shares Shell Reserve", true,
                    "Let Lethal Company's own shotgun reload from this reserve once it has run out " +
                    "of hotbar ammo. Hotbar shells always take priority; this is only the fallback. " +
                    "Turn it off to keep the shell reserve exclusively for Y4NGZ weapons.");
            }

            AmmoFamilies[pickup.AmmoType] = settings;
        }

        // -----------------------------------------------------------------------------------------
        // Application
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// Write the configured gameplay numbers onto the shared <see cref="WeaponConfig"/>
        /// instances. Called once from plugin Awake, after <see cref="Bind"/> and after the legacy
        /// key migration, and before any registry runs.
        ///
        /// <b>Once, on purpose.</b> The multipliers fold into the authored value, so running this
        /// twice would square them. The latch also means a mid-session <c>Config.Reload()</c> (the
        /// dev visual-tuning path) cannot silently re-multiply a live catalog.
        /// </summary>
        internal static void ApplyToCatalogs()
        {
            if (_applied)
                return;
            _applied = true;

            foreach (WeaponConfig weapon in WeaponCatalog.AllRegistered())
            {
                if (weapon == null || !Weapons.TryGetValue(weapon.Id, out WeaponContentSettings s))
                    continue;

                try
                {
                    if (s.ScrapValue != null)
                        weapon.CreditsWorth = Mathf.Max(0, s.ScrapValue.Value);
                    if (s.EnemyDamageNear != null)
                        weapon.EnemyDamageClose = Mathf.Max(0, s.EnemyDamageNear.Value);
                    if (s.EnemyDamageFar != null)
                        weapon.EnemyDamageFar = Mathf.Max(0, s.EnemyDamageFar.Value);
                    if (s.PlayerDamageNear != null)
                        weapon.PlayerDamageClose = Mathf.Max(0, s.PlayerDamageNear.Value);
                    if (s.PlayerDamageFar != null)
                        weapon.PlayerDamageFar = Mathf.Max(0, s.PlayerDamageFar.Value);
                    if (s.FlameEnemyDamagePerTick != null)
                        FlamethrowerStreamDriver.DirectDamage = Mathf.Max(0, s.FlameEnemyDamagePerTick.Value);
                    if (s.FlameDamageTickSeconds != null)
                        FlamethrowerStreamDriver.DamageInterval = Mathf.Clamp(s.FlameDamageTickSeconds.Value, 0.1f, 10f);
                    if (s.MagazineSize != null)
                        weapon.MagazineSize = Mathf.Max(1, s.MagazineSize.Value);
                    if (s.Weight != null)
                        weapon.Weight = Mathf.Max(1f, s.Weight.Value);
                    if (s.TwoHanded != null)
                        weapon.TwoHanded = s.TwoHanded.Value;
                    if (s.TwoHandedAnimation != null)
                        weapon.TwoHandedAnimation = s.TwoHandedAnimation.Value;
                    if (s.SpreadMultiplier != null)
                        weapon.SpreadDegrees = Mathf.Max(0f, weapon.SpreadDegrees * Mathf.Max(0f, s.SpreadMultiplier.Value));

                    if (s.FireCadenceMultiplier != null)
                    {
                        float cadence = Mathf.Max(0.01f, s.FireCadenceMultiplier.Value);
                        if (weapon.RoundsPerMinute > 0f)
                            weapon.RoundsPerMinute *= cadence;
                        else if (weapon.FireCooldownSeconds > 0f)
                            weapon.FireCooldownSeconds /= cadence;
                    }
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZArmoryConfig] Could not apply config to {weapon.DisplayName}; " +
                        $"its authored values stand: {e.Message}");
                }
            }
        }

        // -----------------------------------------------------------------------------------------
        // Read accessors. Every one tolerates an unbound entry, because the ammo catalog's lambdas
        // are reachable from a dev spawn before Awake finishes on a failed load.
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

        internal static bool IsWeaponPurchasable(string weaponId)
        {
            WeaponContentSettings s = ForWeapon(weaponId);
            return s?.PurchasableInShop != null && s.PurchasableInShop.Value;
        }

        internal static int WeaponShopPrice(string weaponId, int fallback)
        {
            WeaponContentSettings s = ForWeapon(weaponId);
            int raw = s?.ShopPrice != null ? s.ShopPrice.Value : fallback;
            return ScalePrice(raw);
        }

        /// <summary>Interior spawn weight, already gated: zero whenever the toggle is off, which is
        /// what removes the item from every moon's pool.</summary>
        internal static int WeaponInteriorWeight(string weaponId)
        {
            WeaponContentSettings s = ForWeapon(weaponId);
            if (s?.SpawnsInInteriors == null || !s.SpawnsInInteriors.Value)
                return 0;
            return s.InteriorSpawnRarity != null ? Math.Max(0, s.InteriorSpawnRarity.Value) : 0;
        }

        internal static bool IsAmmoPurchasable(WeaponAmmoType type)
        {
            AmmoFamilySettings s = ForFamily(type);
            return s?.PurchasableInShop != null && s.PurchasableInShop.Value;
        }

        internal static int AmmoShopPrice(WeaponAmmoType type)
        {
            AmmoFamilySettings s = ForFamily(type);
            int raw = s?.ShopPrice != null ? s.ShopPrice.Value : DefaultShopPrice(type);
            return ScalePrice(raw);
        }

        internal static int AmmoInteriorWeight(WeaponAmmoType type, int fallbackRarity)
        {
            AmmoFamilySettings s = ForFamily(type);
            if (s == null)
                return Math.Max(0, fallbackRarity);
            if (s.SpawnsInInteriors != null && !s.SpawnsInInteriors.Value)
                return 0;
            return s.InteriorSpawnRarity != null
                ? Math.Max(0, s.InteriorSpawnRarity.Value)
                : Math.Max(0, fallbackRarity);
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

        internal static bool VanillaShotgunSharesShellReserve
        {
            get
            {
                AmmoFamilySettings s = ForFamily(WeaponAmmoType.ShotgunShells);
                return s?.VanillaShotgunSharesReserve == null || s.VanillaShotgunSharesReserve.Value;
            }
        }

        private static int ScalePrice(int raw)
        {
            float multiplier = ShopPriceMultiplier != null ? ShopPriceMultiplier.Value : 1f;
            return Math.Max(0, Mathf.RoundToInt(Math.Max(0, raw) * Mathf.Max(0f, multiplier)));
        }
    }
}
