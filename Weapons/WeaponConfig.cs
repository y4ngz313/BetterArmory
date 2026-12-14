using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Ammunition families, shared across weapons: a magazine on the weapon (loaded count) and a
    /// per-player reserve both key off this.
    ///
    /// <c>PistolRounds</c>, folded into <see cref="SmallCaliberRounds"/>, and <c>Bolts</c> are gone
    /// from the enum but NOT from <see cref="AmmoReserveData"/>, which still reads their JSON so
    /// existing saves migrate rather than silently losing a balance.
    ///
    /// <b>Nothing persists or transmits these by ordinal</b>, so members may be reordered or
    /// removed. <see cref="AmmoReserveData"/> stores one named field per family and the config keys
    /// are authored strings; a reserve survives a renumbering by construction.
    /// </summary>
    internal enum WeaponAmmoType
    {
        ShotgunShells,
        Fuel,
        Grenades,

        /// <summary>
        /// The revolver, the X18 and one more weapon not yet added. Absorbed the revolver's old
        /// <c>PistolRounds</c> family in #148.
        /// </summary>
        SmallCaliberRounds,

        /// <summary>
        /// The MX16A4 and Kar98K family. The enum keeps its Heavy Caliber Rounds identity; the
        /// config section and player-facing labels use Rifle Rounds (#493, #820).
        /// </summary>
        HeavyCaliberRounds,

        /// <summary>
        /// The RPG-7's rockets: the launcher has its own ammunition rather than borrowing the hand
        /// grenade's <see cref="Grenades"/>. Appended, not inserted — nothing persists the ordinal,
        /// but appending keeps every existing member's value anyway.
        /// </summary>
        Rockets,

        /// <summary>
        /// No ammunition at all (#531): the chainsaw runs on a rev meter that its own driver owns,
        /// with no pickup, no shop entry and no reserve. Never add it to <c>AmmoPickupCatalog</c> or
        /// <c>ArmoryAmmoReserveApi.Families</c>; <see cref="AmmoReserveData"/> stores no field for
        /// it, so a read is 0 and a write is dropped. Appended for the same reason as
        /// <see cref="Rockets"/>.
        /// </summary>
        None,

        /// <summary>
        /// The molotov's throwable reserve (#543): no weapon fires it; the reserve-throw key throws
        /// one bottle per press. Appended after <see cref="None"/> for the same reason as
        /// <see cref="Rockets"/>; <see cref="AmmoReserveData"/> stores it in its own named field.
        /// </summary>
        Molotovs,

        /// <summary>Road Flare throwable reserve: rolled red light flares that burn for the whole round.</summary>
        Flares,

        /// <summary>Cryo Grenade throwable reserve: freezing grenades that create slippery ice patches.</summary>
        CryoGrenades,

        /// <summary>40mm Grenade Rounds for the MGL-6 Grenade Launcher (separate from hand-thrown Grenades).</summary>
        GrenadeRounds,

        /// <summary>Refillable Snare Cartridges for the pneumatic Net Gun.</summary>
        NetCartridges,
    }

    /// <summary>
    /// How a weapon delivers a shot. Kept here so a weapon is fully described by config.
    /// </summary>
    internal enum WeaponFireMode
    {
        HitscanPellets,
        HitscanSingle,
        FullAutoHitscan,
        ContinuousStream,

        /// <summary>
        /// A native-weapon, server-authoritative rocket. <c>Y4NGZWeaponBase.ApplyShot</c>
        /// keeps the shared shot presentation (arms, body, prop, audio, noise, muzzle flash) and
        /// then skips <c>Y4NGZWeaponBallistics</c> and the impact effects entirely: the server
        /// validates the launch and simulates the real <c>RocketProjectile</c>, broadcasting Launch
        /// and Detonate through <c>RocketNet</c>, while a client owner shows a predicted copy that
        /// Launch rebases. Damage is the vanilla landmine blast plus a direct hit, tuned by
        /// <see cref="RocketTuning"/>. The value is pinned to 5 so this and every later member keep
        /// the numbers other assemblies compiled against.
        /// </summary>
        RocketProjectile = 5,

        /// <summary>
        /// Never fires a shot (#531): a held contact weapon, the chainsaw. LMB does nothing, so the
        /// base's shot path, ballistics and reload-from-reserve are never reached; the server
        /// resolves contact damage on its own tick from <see cref="ChainsawTuning"/>, the flame
        /// thrower's precedent. Appended, so every existing member keeps its value.
        /// </summary>
        Melee,

        /// <summary>
        /// Resolved by the weapon's registered owner-shot handler (#543, #595): an external
        /// weapon's <c>ExternalWeapon.OwnerShot</c>. Each accepted shot plays the shared shot
        /// (sound, first- and third-person fire, owner recoil) and nothing else: no ballistics,
        /// muzzle flash, camera shake, impacts or damage. Appended, so every existing member keeps
        /// its value.
        /// </summary>
        ExternalShot,

        /// <summary>
        /// A one-shot melee swing (#675), the Fire Axe, the Crowbar and the Machete. Each press
        /// asks the server for a swing; <c>MeleeSwingDriver</c> owns the cadence, the swing
        /// presentation and one host-side hit
        /// sweep at the clip's contact frame, tuned by <see cref="MeleeSwingProfile"/>. Never reaches
        /// the shot path, ballistics, the magazine or a reload. Distinct from <see cref="Melee"/>,
        /// the chainsaw's held contact. Appended, so every existing member keeps its value.
        /// </summary>
        MeleeSwing,

        /// <summary>
        /// A held spray (#675), the Extinguisher. Holding the use button asks the server to spray;
        /// <c>ExtinguisherStreamDriver</c> drains the finite charge (the magazine, in charge units),
        /// sweeps the flamethrower's cone on the host, and slows and douses what it covers, tuned by
        /// <see cref="ExtinguisherTuning"/>. Never reaches the shot path, ballistics or a reload.
        /// Appended, so every existing member keeps its value.
        /// </summary>
        ExtinguisherStream,

        /// <summary>
        /// A native-weapon, server-authoritative 40mm grenade round. Impacts past the arming
        /// distance detonate immediately; point-blank impacts inside the arming safety distance
        /// bounce onto a short fallback fuse. Tuned by <see cref="GrenadeLauncherTuning"/>.
        /// </summary>
        GrenadeLauncherProjectile,

        /// <summary>
        /// A native-weapon, server-authoritative weighted capture net. Short-range expanding
        /// projectile that snares normal monsters and players through the shared control engine
        /// and snaps cleanly off massive/ethereal immune species. Tuned by <see cref="NetGunTuning"/>.
        /// </summary>
        NetProjectile,

        /// <summary>
        /// Heavy ballistic Riot Shield. Hold LMB to brace/extend forward (seals doorways, blocks
        /// frontal melee, grabs and all ranged projectiles with knockback pushback &amp; stamina
        /// drain; flanking, Ghost Girl, Earth Leviathan and Forest Giant eat bypass). Press Q for
        /// a short-range shove bash. Tuned by <see cref="RiotShieldTuning"/>.
        /// </summary>
        RiotShield,
    }

    /// <summary>
    /// Which reticle shape and which size clamps a weapon draws with (#113). Deliberately separate
    /// from <see cref="WeaponFireMode"/>: fire mode is how the shot is delivered, family is how the
    /// weapon reads on screen, and the two do not line up — the Kar98K and the MX16A4 are both
    /// hitscan but a marksman rifle and a full-auto rifle should never wear the same reticle.
    /// The family now selects both the pooled geometry and the verified accuracy-size clamps.
    /// </summary>
    internal enum WeaponCrosshairFamily
    {
        Rifle,
        Marksman,
        Pistol,
        ShotgunBracket,
        Stream,
        Projectile,
    }

    /// <summary>
    /// Data-driven description of one weapon. The framework reads this off the
    /// <see cref="Y4NGZWeaponItem"/> companion attached to the weapon prefab. In P1 only the
    /// identity + recoil + magazine fields are actively consumed (fire itself is inherited from the
    /// cloned vanilla <c>ShotgunItem</c>); damage/spread/cadence are carried now so a later
    /// reimplemented fire path (custom ballistics, larger magazines) is purely config-driven.
    /// </summary>
    internal sealed class WeaponConfig
    {
        /// <summary>Stable id used for the DawnLib item key and the network-hash seed. kebab/snake, lowercase.</summary>
        public string Id;

        /// <summary>Player-facing item name. Registered shop items need unique first words for
        /// vanilla terminal matching. Both native and first-generation cloned Y4NGZ weapons
        /// resolve their reticle from this config before the classifier considers name heuristics.</summary>
        public string DisplayName;

        public WeaponAmmoType AmmoType = WeaponAmmoType.ShotgunShells;
        public WeaponFireMode FireMode = WeaponFireMode.HitscanPellets;

        /// <summary>Rounds the weapon holds when full. The vanilla ShotgunItem clamps to 2 in
        /// ItemInteractLeftRight / ShootGun / the reload paths — WeaponMagazinePatches lifts every
        /// clamp for our weapons (marker-gated), so any size works.</summary>
        public int MagazineSize = 2;

        /// <summary>When true one reload action fills the whole magazine from the reserve (revolver:
        /// the authored reload animation ejects and loads every chamber). When false each reload
        /// action inserts one round (shotgun-style repeat-to-fill).</summary>
        public bool ReloadFillsMagazine;

        /// <summary>When true a reload returns the unspent magazine to the reserve and then loads a
        /// full magazine from it (#680 D11, the Revolver's dump-all); implies a full draw, so
        /// <see cref="ReloadFillsMagazine"/> is not consulted. A full magazine still refuses the
        /// reload, and an empty reserve still answers with the dry click and keeps the loaded
        /// rounds. See <see cref="RocketRules.ResolveReloadPlan"/>.</summary>
        public bool ReloadEjectsUnspent;

        /// <summary>
        /// What a trigger pull on an EMPTY magazine does (#531). True (the default, every weapon
        /// before the RPG-7) starts a reload from the trigger, with only the dry click when the
        /// reserve is empty too. False means the pull plays only the dry click; a reload comes only
        /// from the reload key (R). A launcher that is empty after every shot would otherwise turn
        /// each follow-up pull into a three-second reload the player never asked for.
        /// </summary>
        public bool EmptyTriggerStartsReload = true;

        /// <summary>
        /// False means no route may refill the magazine (#675): the reload key, the interact reload,
        /// an empty trigger, the base's reload and commit, the host's reload and state messages and a
        /// remote replay all refuse it, each through its <c>WeaponReloadGate</c> decision, which every
        /// reload route honours. The Extinguisher's magazine is a finite charge. True (the default)
        /// keeps every other weapon's reload.
        /// </summary>
        public bool CanReload = true;

        /// <summary>
        /// Pick each shot's fire clip at random from the weapon's authored set rather than cycling
        /// it (#531). False (the default) keeps the cycle every weapon before the RPG-7 uses, which
        /// never repeats a sample back to back in a burst; a one-round launcher has no burst, so a
        /// random pick keeps successive rockets from sounding in a fixed order.
        /// </summary>
        public bool RandomizeFireClips;

        /// <summary>
        /// True when the weapon cannot exist without its world bundle — the model AND the
        /// projectile prefab — so a missing bundle hides it from the shop and the interiors instead
        /// of falling back to the placeholder box (#531). The item and its network prefab still
        /// register either way, because prefab lists must match across peers. False (the default)
        /// keeps every hitscan weapon's placeholder fallback, which still fires correctly.
        /// </summary>
        public bool RequiresWorldBundle;

        /// <summary>
        /// Rocket flight and blast tuning (#531). Null for every weapon except one whose
        /// <see cref="FireMode"/> is <see cref="WeaponFireMode.RocketProjectile"/>; its presence is
        /// also what binds the rocket keys in that weapon's config section.
        /// </summary>
        public RocketTuning Rocket;

        /// <summary>
        /// Chainsaw rev, pull and contact tuning (#531). Null for every weapon except one whose
        /// <see cref="FireMode"/> is <see cref="WeaponFireMode.Melee"/>; its presence is also what
        /// binds the chainsaw keys in that weapon's config section.
        /// </summary>
        public ChainsawTuning Chainsaw;

        /// <summary>
        /// Melee swing timing and hit tuning (#675). Null for every weapon except one whose
        /// <see cref="FireMode"/> is <see cref="WeaponFireMode.MeleeSwing"/>; its presence is also
        /// what binds the swing keys in that weapon's config section.
        /// </summary>
        public MeleeSwingProfile MeleeSwing;

        /// <summary>
        /// Extinguisher charge, cone and slow tuning (#675). Null for every weapon except one whose
        /// <see cref="FireMode"/> is <see cref="WeaponFireMode.ExtinguisherStream"/>; its presence is
        /// also what binds the extinguisher keys in that weapon's config section.
        /// </summary>
        public ExtinguisherTuning Extinguisher;

        /// <summary>
        /// 40mm Grenade Launcher flight, arming-safety and blast tuning. Null for every weapon except
        /// one whose <see cref="FireMode"/> is <see cref="WeaponFireMode.GrenadeLauncherProjectile"/>.
        /// </summary>
        public GrenadeLauncherTuning GrenadeLauncher;

        /// <summary>
        /// Pneumatic Net Gun range, snare duration and slow tuning. Null for every weapon except
        /// one whose <see cref="FireMode"/> is <see cref="WeaponFireMode.NetProjectile"/>.
        /// </summary>
        public NetGunTuning NetGun;

        /// <summary>
        /// Ballistic Riot Shield frontal block arc, braced walk multiplier, knockback, stamina drain
        /// and bash cooldown tuning. Null for every weapon except <see cref="WeaponFireMode.RiotShield"/>.
        /// </summary>
        public RiotShieldTuning RiotShield;

        /// <summary>
        /// No magazine, safety or reload (#595): the trigger fires whenever the cadence allows.
        /// <see cref="MagazineSize"/> stays 1 as plumbing (save/load, the HUD and the state
        /// message assume a positive size) and the magazine never decrements; Q, E and R do
        /// nothing; the authored control tips are never rewritten; the Item does not sync
        /// left/right interactions; and no <c>Magazine Size</c> or <c>Fire Cadence Multiplier</c>
        /// key is bound. Every Better Armory weapon leaves it false.
        /// </summary>
        public bool TriggerOnly;

        /// <summary>The ammo counter stays hidden while this weapon is held (#595). False (the
        /// default) shows it.</summary>
        public bool HidesMagazineHud;

        /// <summary>Authored control-tip lines (#595), copied onto the Item and resolved with the
        /// live keys on each equip: a line names an action as <c>{ActivateItem}</c> (see
        /// <c>KeyLabels</c>). Null (the default) takes Better Armory's lines for the fire mode.</summary>
        public string[] ToolTips;

        /// <summary>The scan-node line under the weapon's name (#595). Null (the default) computes
        /// it from the magazine and the hold.</summary>
        public string ScanDescription;

        // --- Recoil (owner-local camera kick applied on fire; see WeaponRecoil). ---
        /// <summary>Upward pitch kick per shot, degrees. Reaches the camera over
        /// <see cref="WeaponRecoilSpring.RampSeconds"/> (#680) and blooms the cone at its authored
        /// size, whatever the feel multipliers say.</summary>
        public float RecoilPitchDegrees = 3.2f;
        /// <summary>Random horizontal yaw kick per shot, degrees (±).</summary>
        public float RecoilYawDegrees = 0.9f;
        /// <summary>How fast the MUZZLE settles after a shot, higher = snappier. Decays both the
        /// recoil bloom (<see cref="RecoilBloomScale"/>) and the shot bloom
        /// (<see cref="ShotBloomPerShotDegrees"/>), so the reticle settles when the gun does. Not the
        /// camera's spring-back since #680: that is <see cref="RecoilCameraRecoverySpeed"/>.</summary>
        public float RecoilRecoverySpeed = 8f;
        /// <summary>How fast the CAMERA springs back after each kick, higher = snappier (#680).
        /// Camera feel only, nothing in the accuracy model reads it: split from
        /// <see cref="RecoilRecoverySpeed"/> so the view can settle visibly slower than the muzzle
        /// without the cone staying open any longer.</summary>
        public float RecoilCameraRecoverySpeed = 4f;
        /// <summary>Fraction of each PITCH kick that is permanent muzzle climb — recovery gives
        /// back the rest. 0 = the view springs fully back to where it was (pre-2026-07-30 feel);
        /// 1 = nothing recovers and the player pulls down every degree. Yaw is always pure
        /// spring: random horizontal drift that survives recovery is annoyance, not feel.</summary>
        public float RecoilPermanentClimbFraction = 0.2f;

        // --- Ballistics. Live for native weapons (Y4NGZWeaponBase reads every one of these);
        // still unused by the cloned first generation, which fires through vanilla's hitscan. ---

        /// <summary>Rays traced per shot. 1 for a rifled weapon, >1 for a shot pattern.</summary>
        public int PelletCount = 8;
        /// <summary>Half-angle of the shot cone, degrees. 0 = perfectly on the bore axis.</summary>
        public float SpreadDegrees = 10f;
        /// <summary>Minimum seconds between shots. Native weapons derive this from
        /// <see cref="RoundsPerMinute"/> when that is set, and fall back to this value otherwise.</summary>
        public float FireCooldownSeconds = 0f;
        // -----------------------------------------------------------------------------------------
        // Damage. TWO INDEPENDENT CURVES, split on 2026-08-22 (#286), because enemies and players
        // are not measured in the same unit and never were.
        //
        // <b>What this replaced.</b> One pair of numbers (DamageClose/DamageFar) served both, with
        // the player taking the raw value as HP and the enemy taking
        // <c>Clamp(RoundToInt(damage / 20f), 1, 5)</c>. That divide-and-clamp was a guess dressed as
        // a conversion: it made the MX16A4's 28 and the X18's 22 both land on force 1, the Heavy
        // Shotgun's 100 and the Kar98K's 85 both land on 5, and it made every number between 20 and
        // 100 a lie about what an enemy actually took. Worse, the clamp meant no config edit could
        // ever move an enemy number outside [1, 5], so the whole "Damage Near/Far" surface was
        // half-inert. The two are now authored separately and neither is derived from the other.
        //
        // <b>Enemy damage is vanilla FORCE, directly.</b> Lethal Company measures creature health in
        // small integers and applies damage through <c>IHittable.Hit(force, ...)</c>: a shovel is 1,
        // vanilla's own shotgun is 2-5 by distance band. Creature HP runs roughly 1-10 — a Bracken
        // is 5, a Hoarding Bug 3, a Thumper 6, a Snare Flea 2, a Coilhead is immortal. So 1-3 is the
        // normal authored range here and the numbers below mean exactly what they say.
        //
        // <b>Player damage is HP against a 100-HP player.</b> Friendly fire only; resolved on the
        // victim's own client through <c>DamagePlayer</c>. These carry over the exact effective
        // values the single-curve system produced, so nobody's friendly-fire experience changed
        // when the enemy side did.
        // -----------------------------------------------------------------------------------------

        /// <summary>Vanilla enemy "force" at point blank, falling off linearly to
        /// <see cref="EnemyDamageFar"/> at <see cref="MaxRangeMeters"/>. Applied verbatim — no
        /// divide, no clamp beyond a floor of zero. Zero means "this pellet does not damage
        /// creatures", which is a legitimate authored choice, not a bug.
        ///
        /// On a multi-pellet weapon this is PER PELLET (#286): every connecting pellet applies its
        /// own force at its own distance, unless <see cref="EnemyShotForceCapNear"/> caps the shot.
        /// Ignored when <see cref="EnemyForce"/> is set.</summary>
        public int EnemyDamageClose = 1;
        public int EnemyDamageFar = 1;

        /// <summary>Flat enemy force per hit, in shovel blows (a shovel hit is 1). When set it replaces
        /// the <see cref="EnemyDamageClose"/>/<see cref="EnemyDamageFar"/> curve and runs through the
        /// host's per-creature carry, so 0.5 is one damage every second hit on the same creature, and
        /// a hit that deals none still alerts it. Only the X18 sets it (#675).</summary>
        public float? EnemyForce;

        /// <summary>Per-shot enemy force cap by vanilla ShotgunItem distance band (#675): the nearest
        /// pellet hit under 3.7 m, from 3.7 m to 6 m, and 6 m and beyond. 0 means uncapped; when above 0
        /// the pellet forces one shot lands on one creature are summed and capped by the band of the
        /// nearest pellet. Only the Heavy Shotgun sets them.</summary>
        public int EnemyShotForceCapNear, EnemyShotForceCapMid, EnemyShotForceCapFar;

        /// <summary>Friendly-fire damage in player HP at point blank, falling off linearly to
        /// <see cref="PlayerDamageFar"/> at <see cref="MaxRangeMeters"/>. Players have 100 HP, so
        /// this scale has nothing to do with <see cref="EnemyDamageClose"/> and must not be tuned
        /// against it. Applied once per shot, not per pellet — the friendly-fire test is a single
        /// cone-and-line-of-sight check, exactly as vanilla's shotgun does it.</summary>
        public int PlayerDamageClose = 20;
        public int PlayerDamageFar = 10;

        /// <summary>
        /// Radius of the enemy-resolution sweep around each pellet's own direction, metres (#116).
        ///
        /// This is a forgiveness margin on an otherwise exact ray, not a damage cone: enemy hitboxes
        /// are triggers of varying generosity and a bare raycast down the pellet axis reads as
        /// "shots pass through the model". It is per-weapon so a shotgun pellet can be granted more
        /// slack than a rifle round without a rebuild.
        ///
        /// <b>What this replaced.</b> Enemy damage used to sweep a <b>5 metre</b> sphere from 10 m
        /// BEHIND the shooter along the un-spread aim vector — a capsule about 10 m across and 35 m
        /// long that damaged everything inside it regardless of where the bullet went. The crosshair
        /// and the accuracy model were decorative for damage. See <c>Legacy Enemy Spherecast</c>.
        /// </summary>
        public float EnemyCastRadiusMeters = 0.30f;

        // -----------------------------------------------------------------------------------------
        // Accuracy model (#113). Until this landed, SpreadDegrees was a per-weapon CONSTANT read
        // straight from config once per shot and nothing modulated it anywhere under Weapons/ —
        // standing still and sprinting through a corridor produced byte-identical cones. These
        // fields are the terms of
        //
        //     effectiveSpread = (SpreadDegrees + shotBloom + moveBloom + recoilBloom) * stance
        //
        // resolved every frame by WeaponAccuracy, which is also what sizes the crosshair. One model,
        // two consumers, so the reticle cannot disagree with the bullet.
        // -----------------------------------------------------------------------------------------

        /// <summary>Reticle shape and size-clamp family. See <see cref="WeaponCrosshairFamily"/>.</summary>
        public WeaponCrosshairFamily CrosshairFamily = WeaponCrosshairFamily.Rifle;

        /// <summary>Degrees added to the cone at full walking speed, ramping from zero when still.
        /// Sprinting adds <see cref="SprintBloomDegrees"/> on top of this, it does not replace it.</summary>
        public float MoveBloomMaxDegrees;

        /// <summary>Extra degrees while sprinting.</summary>
        public float SprintBloomDegrees;

        /// <summary>Extra degrees while airborne. Deliberately the largest movement term: a jumping
        /// player has no stance at all.</summary>
        public float AirborneBloomDegrees;

        /// <summary>Multiplier applied to the whole resolved cone while crouched and grounded.
        /// 1 = crouching buys nothing. This is the only term that can make a weapon better than its
        /// authored <see cref="SpreadDegrees"/>.</summary>
        public float CrouchSpreadMultiplier = 1f;

        /// <summary>Degrees added to the cone by each shot fired, accumulating up to
        /// <see cref="ShotBloomMaxDegrees"/> and decaying at <see cref="RecoilRecoverySpeed"/>. This
        /// is what stops a full-auto weapon from being a laser at 750 RPM.</summary>
        public float ShotBloomPerShotDegrees;

        /// <summary>Ceiling on accumulated shot bloom. Zero disables shot bloom entirely.</summary>
        public float ShotBloomMaxDegrees;

        /// <summary>How much of the live recoil bloom (the driver's pending kick: the authored spring
        /// kick, decaying at <see cref="RecoilRecoverySpeed"/>) counts as cone. Recoil NEVER offsets
        /// the reticle — the driver writes real look state, so bullets already go to screen centre
        /// and an offset reticle would be a lie. It only blooms. Scales the AUTHORED kick, so a
        /// weapon whose <see cref="RecoilPitchDegrees"/> is raised for feel lowers this to keep its
        /// bloom (#680).</summary>
        public float RecoilBloomScale = 0.35f;

        /// <summary>
        /// True when this weapon's <see cref="SpreadDegrees"/> never reaches a bullet. The cloned
        /// first generation fires through vanilla <c>ShotgunItem.ShootGun</c>, which applies
        /// <b>no spread at all</b> — its authored cone is decoration. Sizing a reticle from a number
        /// nothing consumes is exactly the dishonesty #113 exists to remove, so
        /// <c>Crosshair / Honest Sizing Only</c> falls these weapons back to a fixed family size
        /// instead. Clears itself per weapon as each migrates to the native base (#117).
        /// </summary>
        public bool SpreadIsCosmetic;

        /// <summary>Item value in credits: the default of the weapon's <c>Scrap Value</c> key and, after
        /// config applies, what the item rolls when it spawns as loot (distribution, P6). Not the
        /// terminal price; that is <see cref="ShopPrice"/>.</summary>
        public int CreditsWorth = 90;

        /// <summary>Default of the weapon's <c>Shop Price</c> key: its terminal price in credits, before
        /// the shop multiplier.</summary>
        public int ShopPrice = 90;

        /// <summary>
        /// Body text of this weapon's terminal store INFO node (#269), used only when the weapon is
        /// made purchasable. Written as flavour first and then the two or three numbers a buyer
        /// actually decides on, in the register the vanilla store uses. Deliberately does NOT quote
        /// damage or magazine figures that the config can change underneath it — a store blurb that
        /// contradicts a retuned weapon is worse than one that stays general.
        /// A key is named as <c>{ChainsawRev}</c>, shown with the player's binding when the page is
        /// displayed (<c>KeyLabels</c>).
        /// </summary>
        public string ShopDescription = string.Empty;

        // -----------------------------------------------------------------------------------------
        // Native-weapon fields. Read only by Y4NGZWeaponBase — the cloned generation inherits all of
        // these from the vanilla Item asset it was instantiated from, which is precisely the coupling
        // the native path exists to remove (#91).
        // -----------------------------------------------------------------------------------------

        /// <summary>True when this weapon is built as a native <see cref="Y4NGZWeaponBase"/> item
        /// rather than a clone of the vanilla <c>ShotgunItem</c>. Gates which registry builds it, so
        /// the two generations never register the same weapon twice.</summary>
        public bool Native;

        /// <summary>Rounds per minute. When > 0 this drives the fire cadence and
        /// <see cref="FireCooldownSeconds"/> is ignored.</summary>
        public float RoundsPerMinute = 0f;

        /// <summary>
        /// Seconds the weapon's visible/audible post-shot cycle occupies — the pump rack, the bolt
        /// throw, the cylinder settle. Owner-local INPUT gating only (#355): the trigger is refused
        /// until the longest of this and <see cref="ResolveFireInterval"/> has elapsed, so no weapon
        /// can be spammed faster than the cycle the player can see and hear. Nothing replicated
        /// depends on it — remote clients replay published shots and never consult it.
        ///
        /// Zero means "the cadence already IS the cycle", which is the honest answer for a weapon
        /// whose authored fire rate is faster than any one cycle animation can be (full auto), and
        /// the safe answer for a weapon whose Fire take has never been measured.
        /// </summary>
        public float FireCycleSeconds = 0f;

        /// <summary>Hitscan range in metres. Beyond this a shot resolves as a miss.</summary>
        public float MaxRangeMeters = 60f;

        /// <summary>Carried weight, in LC's units where 1.0 is weightless. Authored rather than
        /// inherited from whatever item the prefab was cloned from.</summary>
        public float Weight = 1.08f;

        public bool TwoHanded;
        public bool TwoHandedAnimation;

        /// <summary>The utility slot is for tools; weapons never go there.</summary>
        public bool DisallowUtilitySlot = true;

        /// <summary>Default for the interior-loot toggle when its config key is missing.</summary>
        public bool SpawnsInInteriorsDefault = false;

        /// <summary>Feeds <c>Item.isDefensiveWeapon</c>, which is what raises the player's threat
        /// level to nearby enemies (<c>PlayerControllerB.IVisibleThreat.GetThreatLevel</c> adds 2).
        /// Nothing about the crosshair depends on it.</summary>
        public bool DefensiveWeapon = true;

        /// <summary>Whether the weapon starts with the safety engaged when it spawns.</summary>
        public bool StartsWithSafetyOn = true;

        /// <summary>
        /// Preserve an existing item's presentation contract while moving its behavior onto the
        /// native base. Defaults describe the from-scratch native generation; migrated weapons
        /// retain their former <c>Item</c> asset's values except for model-derived placement.
        /// </summary>
        public bool CanBeGrabbedBeforeGameStart = true;
        public bool IsScrap;
        public string GrabAnimation = string.Empty;
        public float GrabAnimationTime = 0.3f;
        // Vanilla furniture puts the root at surface + verticalOffset; floor drops add 0.04 m.
        // verticalOffset covers the mounted model's measured depth below the root in its resting pose (#660).
        public float VerticalOffset = 0.06f;
        public int FloorYOffset;
        public Vector3 RestingRotation = Vector3.zero;
        public Vector3 HeldRotationOffset = Vector3.zero;
        public Vector3 HeldPositionOffset = Vector3.zero;
        public bool MeshOffset;

        /// <summary>Extra pickup volume in item-root metres, after the visual mount. Each signed
        /// component extends only that side of the collider; zero preserves the usual 1 cm
        /// padding on every side. This never changes measured visual bounds or the rest pose.</summary>
        public Vector3 PickupColliderExtension = Vector3.zero;

        /// <summary>Hydrate non-serializable presentation references (a missing icon, the throw
        /// and clink Foley) from the vanilla shotgun once that asset is available. Grab, pocket and
        /// drop are not among them: every weapon takes those from
        /// <see cref="WeaponSoundRegistry"/>'s pool (#473).</summary>
        public bool ReuseVanillaShotgunItemAssets;

        /// <summary>Keep the clone-generation network hash during an in-place migration. The old
        /// and new prefabs are never registered together, so this preserves identity without a
        /// collision.</summary>
        public bool PreserveLegacyNetworkHash;

        /// <summary>Interpret the existing visual config entries as nudges on top of the authored
        /// native mount instead of absolute replacements. Required when the authored mount is not
        /// Pos=0, Rot=0, Scale=1: those are the entries' defaults, and a saved file keeps them.</summary>
        public bool NativeVisualConfigIsDelta;

        /// <summary>Seconds the reload takes end to end. The magazine lands at the end.</summary>
        public float ReloadSeconds = 1.9f;

        /// <summary>
        /// Optional staged-reload timing. A weapon with all three positive values plays
        /// start + one loop per inserted round + end for partial reloads. Empty reloads may use
        /// their own authored full-sequence duration. Zero values preserve the original single
        /// <see cref="ReloadSeconds"/> behavior.
        /// </summary>
        public float ReloadStartSeconds;
        public float ReloadPerRoundSeconds;
        public float ReloadEndSeconds;
        public float ReloadEmptySeconds;

        /// <summary>
        /// Seconds after the last per-round beat before <c>ReloadStageEndClip</c> plays, inside
        /// <see cref="ReloadEndSeconds"/>. Zero plays the closing cue on the last round's beat.
        /// A pump shotgun's closing action is not on that beat: the
        /// authored end segment first returns the support hand from the tube to the fore-end and
        /// only then racks, so the rack cue owes the animation that travel. Clamped to the end
        /// phase at runtime; it never lengthens the reload.
        /// </summary>
        public float ReloadEndCueDelaySeconds;

        /// <summary>
        /// Seconds after the reload starts before <c>ReloadStageStartClip</c> plays, inside
        /// <see cref="ReloadStartSeconds"/> (#473). Zero (the default) plays the opening cue on the
        /// reload's first frame, which is where a bolt opens. A revolver's opening sound is the crane
        /// reaching its stop, which the authored take gets to only after swinging it out. Clamped to
        /// the start phase at runtime; it never lengthens the reload.
        /// </summary>
        public float ReloadStartCueDelaySeconds;

        /// <summary>Signed audio-only offset from each staged round's beat. Scales with the reload;
        /// negative values start the sample early without moving the round commit or reload end.</summary>
        public float ReloadLoopCueOffsetSeconds;

        /// <summary>Absolute authored cue time for the Revolver's full six-round reload spin.
        /// Zero disables it; partial reloads never play it. Scales with the other reload cues.</summary>
        public float ReloadSpinCueSeconds;

        /// <summary>Absolute authored cue time for the Revolver's ejector-rod push (#680), between
        /// the opening cue and the first round. Zero disables it. Plays only when the cylinder was
        /// empty at the start (every dump-all reload) and only when it still precedes the first
        /// round's cue. Scales with the other reload cues.</summary>
        public float ReloadEjectCueSeconds;

        /// <summary>
        /// Per-shot tracking of the mechanical cues layered over each shot (#680 D15), index-aligned
        /// with <c>Y4NGZWeaponBase.FireMechanicalClips</c>: for each slot, the seconds after its own
        /// shot before a refire may start fading that slot's still-playing voice. A refire also
        /// cancels every earlier cue not yet due. Null (the default) keeps the untracked one-shots
        /// every weapon but the Kar98K plays, which simply overlap the next shot's. Cosmetic, on
        /// every peer; never part of the fire gate.
        /// </summary>
        public float[] FireMechanicalRefireHoldSeconds;

        /// <summary>
        /// The per-round loop of a staged reload is a sequence of INDEPENDENT insertions — a tube
        /// magazine thumbed one shell at a time — so a trigger press part way through is a decision
        /// to stop loading and shoot, not an input to swallow (#79). Owner-local input handling
        /// only: the press aborts the remaining rounds, keeps every round already committed, and
        /// closes the trigger for <see cref="ReloadEndSeconds"/> so the closing rack still runs.
        ///
        /// False is the correct default and the correct value for every magazine-fed weapon here.
        /// A detached magazine is one indivisible action: there is no state in which half of it has
        /// happened, so aborting one would have to invent where the rounds and the magazine went.
        /// </summary>
        public bool ReloadIsInterruptible;

        /// <summary>Weapon-specific RVFX selection. The global BepInEx scale remains an overall
        /// accessibility/tuning multiplier; this pair chooses the authored shape and its relative
        /// size per weapon instead of making every native gun inherit one arbitrary flash.</summary>
        public string MuzzleFlashPrefabName = WeaponVfxRuntimeAssets.MuzzleFlash01;
        public float MuzzleFlashScale = 1f;

        /// <summary>Size of the vanilla shotgun's flame flare and muzzle light played on top of the
        /// RVFX flash on every shot (#680). 1.0 = the vanilla shotgun's own flare size; 0 (the
        /// default) plays no overlay for this weapon.</summary>
        public float VanillaFlareScale;

        /// <summary>Noise range and loudness broadcast to enemies on each shot. Vanilla's shotgun
        /// uses noise id 1840 through <c>RoundManager.PlayRandomClip</c>; a native weapon calls
        /// <c>PlayAudibleNoise</c> itself so cadence and range are config-driven.</summary>
        public float ShotNoiseRange = 26f;
        public float ShotNoiseLoudness = 0.85f;

        /// <summary>The native grab volume, shared by prefab creation and live remounts.</summary>
        internal Bounds ResolvePickupColliderBounds(Bounds mounted)
        {
            Vector3 center = mounted.center;
            Vector3 size = mounted.size;
            Vector3 extension = PickupColliderExtension;
            return new Bounds(
                new Vector3(
                    center.x + extension.x * 0.5f,
                    center.y + extension.y * 0.5f,
                    center.z + extension.z * 0.5f),
                new Vector3(
                    size.x + 0.02f + Mathf.Abs(extension.x),
                    size.y + 0.02f + Mathf.Abs(extension.y),
                    size.z + 0.02f + Mathf.Abs(extension.z)));
        }

        /// <summary>Effective seconds between shots, preferring <see cref="RoundsPerMinute"/>.</summary>
        internal float ResolveFireInterval()
        {
            if (RoundsPerMinute > 0f)
                return 60f / RoundsPerMinute;
            return Mathf.Max(0f, FireCooldownSeconds);
        }

        internal bool HasStagedReload =>
            ReloadStartSeconds > 0f && ReloadPerRoundSeconds > 0f && ReloadEndSeconds > 0f;

        /// <summary>
        /// True when an empty magazine has its OWN authored full-sequence duration, which on a
        /// staged weapon replaces the per-round loop with a single commit — the Kar98K, whose
        /// empty reload strips a five-round clip in one motion rather than thumbing rounds in.
        ///
        /// A staged weapon that leaves <see cref="ReloadEmptySeconds"/> at zero keeps the
        /// per-round loop for the empty case too, which is what a revolver needs: an empty
        /// cylinder is its COMMON reload and every chamber still gets filled one at a time.
        /// Same test <see cref="ResolveReloadDuration"/> has always used, named so the routine and
        /// the audio coroutine cannot answer it differently.
        /// </summary>
        internal bool HasStagedEmptyReload => ReloadEmptySeconds > 0f;

        internal float ResolveReloadDuration(bool wasEmpty, int roundsDrawn)
        {
            if (wasEmpty && HasStagedEmptyReload)
                return ReloadEmptySeconds;
            if (HasStagedReload)
            {
                return ReloadStartSeconds
                    + Mathf.Max(1, roundsDrawn) * ReloadPerRoundSeconds
                    + ReloadEndSeconds;
            }
            return ReloadSeconds;
        }
    }

    /// <summary>
    /// Flight and blast numbers for a <see cref="WeaponFireMode.RocketProjectile"/> weapon (#531).
    /// The host simulates the rocket and resolves the blast, so the host's values decide impact and
    /// damage; a client's copy only shapes its own replay. The visual scale, effect scale and audible
    /// range are each peer's own values; in a lobby the blast noise range and loudness hold the host's.
    /// Every field binds a key in the owning weapon's config section (see <c>ArmoryContentConfig</c>);
    /// the defaults below are those keys' defaults.
    /// Y4NGZ, NOT YET DETERMINED — first live pass on the RPG-7.
    /// </summary>
    internal sealed class RocketTuning
    {
        /// <summary>Launch speed along the muzzle's forward axis, metres per second.</summary>
        public float SpeedMetersPerSecond = 40f;

        /// <summary>Downward acceleration on the rocket, metres per second squared. Far below
        /// Earth's 9.81 on purpose: a sustainer motor holds the line, and a slight drop is what
        /// keeps a long shot readable.</summary>
        public float GravityMetersPerSecondSquared = 2f;

        /// <summary>Seconds before a rocket that has hit nothing detonates in the air.</summary>
        public float MaxFlightSeconds = 6f;

        /// <summary>Players inside this radius of the blast are killed outright, metres. Passed to
        /// vanilla <c>Landmine.SpawnExplosion</c> as its kill range.</summary>
        public float KillRangeMeters = 4f;

        /// <summary>Players inside this radius but outside <see cref="KillRangeMeters"/> take
        /// <see cref="PlayerDamage"/>, metres. Vanilla <c>Landmine.SpawnExplosion</c> resolves
        /// enemies on its own fixed 4.5 m radius and force 6 regardless of this value.</summary>
        public float DamageRangeMeters = 6f;

        /// <summary>Player HP taken inside <see cref="DamageRangeMeters"/> and outside the kill
        /// range, against a 100-HP player.</summary>
        public int PlayerDamage = 50;

        /// <summary>Extra vanilla enemy force (<c>IHittable.Hit</c> units, see
        /// <see cref="WeaponConfig.EnemyDamageClose"/>) applied to the creature the rocket strikes
        /// directly, on top of the blast.</summary>
        public int DirectHitEnemyDamage = 8;

        /// <summary>Whether the blast can hurt the player who fired it.</summary>
        public bool SelfDamage = true;

        /// <summary>Flying rocket visual size multiplier; each peer uses its own value.</summary>
        public float VisualScale = 1.5f;

        /// <summary>Vanilla explosion VFX instance scale; changes only the look, never the damage
        /// radius. Each peer uses its own value.</summary>
        public float ExplosionEffectScale = 1.8f;

        /// <summary>Distance in metres over which the blast clip can be heard; each peer uses its
        /// own value.</summary>
        public float BlastAudibleRangeMeters = 150f;

        /// <summary>Blast radius in metres for <c>RoundManager.PlayAudibleNoise</c>; launch noise
        /// uses <see cref="WeaponConfig.ShotNoiseRange"/>. In a lobby every peer emits the host's
        /// value; enemies usually respond on the host.</summary>
        public float BlastNoiseRangeMeters = 70f;

        /// <summary>Blast loudness for <c>RoundManager.PlayAudibleNoise</c>, from 0 to 1. In a lobby
        /// every peer emits the host's value; enemies usually respond on the host.</summary>
        public float BlastNoiseLoudness = 1f;
    }

    /// <summary>
    /// Flight, arming-safety and blast numbers for a <see cref="WeaponFireMode.GrenadeLauncherProjectile"/>
    /// weapon. Host-authoritative simulation with point-blank arming safety bounce.
    /// </summary>
    internal sealed class GrenadeLauncherTuning
    {
        public float SpeedMetersPerSecond = 24f;
        public float GravityMetersPerSecondSquared = 14f;
        public float ArmingDistanceMeters = 2.5f;
        public float FallbackFuseSeconds = 1.25f;
        public float MaxFlightSeconds = 6f;
        public float KillRangeMeters = 3.2f;
        public float DamageRangeMeters = 5.5f;
        public int PlayerDamage = 45;
        public int DirectHitEnemyDamage = 5;
        public bool SelfDamage = true;
    }

    /// <summary>
    /// Flight and snare numbers for a <see cref="WeaponFireMode.NetProjectile"/> weapon.
    /// Host-authoritative hit sweep and snare application via the shared control engine.
    /// </summary>
    internal sealed class NetGunTuning
    {
        public float SpeedMetersPerSecond = 30f;
        public float GravityMetersPerSecondSquared = 3f;
        public float MaxRangeMeters = 24f;
        public float EnemyDurationSeconds = 7f;
        public float PlayerActiveBreakSeconds = 7f;
        public float PlayerSlowMultiplier = 0.22f;
    }

    /// <summary>
    /// Protection cone, braced mobility, knockback, stamina drain and bash tuning for a
    /// <see cref="WeaponFireMode.RiotShield"/> item.
    /// </summary>
    internal sealed class RiotShieldTuning
    {
        public float BlockHalfAngleDegrees = 67.5f;
        public float BracedMoveMultiplier = 0.55f;
        public float BracedTurnMultiplier = 0.40f;
        public float KnockbackScale = 1.0f;
        public float StaminaDrainScale = 1.0f;
        public float BashCooldownSeconds = 1.6f;
    }

    /// <summary>
    /// Rev meter, starter-cord pull and contact numbers for a <see cref="WeaponFireMode.Melee"/>
    /// weapon (#531). The server owns the meter and resolves every contact, so the host's values
    /// decide stalls, pull outcomes and damage; a client's copy only shapes its own prediction
    /// between snapshots. Every field binds a key in the owning weapon's config section (see
    /// <c>ArmoryContentConfig</c>); the defaults below are those keys' defaults. Primitives only:
    /// <c>verification/ArmoryShopNameChecks</c> compiles this file without Unity. Y4NGZ, NOT YET
    /// DETERMINED — first live pass on the chainsaw.
    /// </summary>
    internal sealed class ChainsawTuning
    {
        /// <summary>Seconds of revving a full meter holds. The meter drains only while revving and
        /// fills to this when the saw starts.</summary>
        public float RevBudgetSeconds = 8f;

        /// <summary>Seconds one starter-cord pull takes from R to its end. The pull animation is
        /// played at the speed that fits it into this.</summary>
        public float PullDurationSeconds = 1.4f;

        /// <summary>Pulls that must catch, one after another, to start a stalled or fresh saw; it
        /// revs only once the last has landed. A running saw keeps its start and meter through a
        /// pocket, a drop or the holder's death; a half-done count is kept while pocketed and lost
        /// on a drop or death. A round boundary, ship leave, despawn or disconnect loses both.</summary>
        public int PullsToStart = 4;

        /// <summary>Seconds between contact-damage ticks while revving.</summary>
        public float DamageTickInterval = 0.75f; // #675 D3: five cuts over ~3.75 s of contact.

        /// <summary>Vanilla enemy force (<c>IHittable.Hit</c> units, see
        /// <see cref="WeaponConfig.EnemyDamageClose"/>) dealt to each creature in contact, per
        /// tick.</summary>
        public int EnemyDamagePerTick = 1;

        /// <summary>Player HP taken from each other player in contact, per tick, against a 100-HP
        /// player. The holder is never hit.</summary>
        public int PlayerDamagePerTick = 10;

        /// <summary>Metres past the visible bar tip, not view depth (#765).</summary>
        // Matches ChainsawRules.DefaultTipPadMetres; literal for standalone catalog checks.
        public float TipPadMetres = 0.05f;

        /// <summary>Radius around the visible-bar cut capsule, metres (#765).</summary>
        // Matches ChainsawRules.DefaultBarCutRadiusMetres; literal for standalone catalog checks.
        public float BarCutRadiusMetres = 0.15f;

        /// <summary>Chance from 0 to 1 that a pull fails and does not count toward
        /// <see cref="PullsToStart"/>, rolled by the server when the pull starts. 0 means every
        /// pull catches.</summary>
        public float PullFailChance = 0f;
    }

    /// <summary>
    /// Charge, cone and slow numbers for a <see cref="WeaponFireMode.ExtinguisherStream"/> weapon
    /// (#675). The host drains the charge, sweeps the cone and owns every slow and blind, so the
    /// host's values decide the first four and the two blind keys; a client's copy only shapes its own
    /// presentation, and the two spray keys are presentation only. Each field is a key in the
    /// owning weapon's config section (see <c>ArmoryContentConfig</c>); the defaults below are
    /// Lawson's and those keys' defaults, and <c>ExtinguisherRules</c> clamps each where it is used.
    /// Primitives only, and no reference to the rules: the verification projects compile this file
    /// without Unity or <c>ExtinguisherRules.cs</c>.
    /// </summary>
    internal sealed class ExtinguisherTuning
    {
        /// <summary>Seconds a full charge sprays before it is empty. Nothing refills it.</summary>
        public float ChargeSeconds = 12f;

        /// <summary>Cone length, metres. The cone keeps the flamethrower's angle, so its end radius
        /// grows with this.</summary>
        public float RangeMetres = 8f;

        /// <summary>Fraction of a sprayed enemy's own current speed it keeps while slowed; 0.5
        /// halves it. Players are never slowed.</summary>
        public float SlowMultiplier = 0.5f;

        /// <summary>Seconds the slow lasts after the latest spray hit; each hit extends it.</summary>
        public float SlowSeconds = 3f;

        /// <summary>Thickness of the spray cloud on this player's screen (0.25 to 3): multiplies its
        /// particle rate and count. Presentation only; never sent to anyone.</summary>
        public float SprayDensity = 1f;

        /// <summary>0 = the cloud follows the camera aim, 1 = the nozzle model. Presentation only;
        /// the hit cone always follows the aim.</summary>
        public float SprayFollowsNozzle = 0.25f;

        /// <summary>A teammate caught in the spray is blinded like vanilla steam: helmet
        /// condensation, the VISIBILITY LOW warning and a cloud in front of their camera. Decided by
        /// the host.</summary>
        public bool BlindEnabled = true;

        /// <summary>Seconds the blind holds after the latest spray hit, before it fades. Decided by
        /// the host.</summary>
        public float BlindSeconds = 1f;
    }

    /// <summary>
    /// Registry of weapon configs. P1 ships only the Heavy Shotgun; the remaining five (spec §2)
    /// are added here as they come online in P3.
    /// </summary>
    internal static class WeaponCatalog
    {
        internal const string HeavyShotgunId = WeaponLandmarkCatalog.HeavyShotgunId;

        internal static readonly WeaponConfig HeavyShotgun = new WeaponConfig
        {
            Id = HeavyShotgunId,
            DisplayName = "Heavy Shotgun",
            Native = true,
            AmmoType = WeaponAmmoType.ShotgunShells,
            FireMode = WeaponFireMode.HitscanPellets,
            MagazineSize = 4,
            // TUBE MAGAZINE (#79). One reload input now loads every shell the tube has room for and
            // the reserve can supply, one at a time, through the base's staged per-round loop. It
            // drew exactly one shell per input before, so refilling from empty cost four separate
            // presses of four separate 3.167 s takes.
            ReloadFillsMagazine = true,
            ReloadIsInterruptible = true, // a shell tube can be abandoned part-loaded; see below
            FireCooldownSeconds = 0.7f, // extracted vanilla ShotgunItem prefab useCooldown
            // The rack lives inside the authored Fire take, which is 1.133333 s — measured, from
            // the bake profile in Y4NGZHeavyShotgunAnimationBundleBuilder (Fire 0.000-1.133) and
            // confirmed against the shipped bundle in
            // docs/animation-previews/heavy-shotgun-thirdperson-validation.md. The vanilla 0.7 s
            // useCooldown is 0.433333 s shorter than that, so before #355 the trigger reopened
            // mid-rack and the shotgun could out-fire its own pump.
            FireCycleSeconds = 1.133333f,
            ReloadSeconds = 3.167f,     // non-staged fallback only; HasStagedReload wins
            // STAGED, ONE SHELL PER BEAT (#79). The TOTAL for a single shell is measured and is
            // preserved exactly: 0.650 + 1 x 0.866667 + 1.650 = 3.166667, the approved
            // HeavyShotgun_FirstPersonArms_Reload take (bake profile Reload 1.133-4.300, read back
            // out of the shipped bundle). A one-shell reload therefore times identically to the
            // behavior this replaces; only the second and later shells are new, at 0.866667 s each.
            //
            // Shipped ReloadN: shell cycle f14-40 = 26/30 s. Keep the gameplay split below.
            // #680: 10 ms RMS bins put the dominant slug-in transient at .19 s, not the weaker
            // .15 s bump. Cue .61 s = commit .65 - .04, landing on f24 (.8 s); f24 is near-home
            // contact (<.05 mm from the exact f25 rest), with each later shell shifted 26 frames.
            // Rack's first dominant clack is .21 s (second .56 s): cue 2.356667 s = last beat
            // (.65 + .866667) + .84, landing on f77 (2.566667 s, <.53 mm from exact f78 rest).
            // Extra shells shift the rack by the same 26 frames. Neither offset moves commits.
            ReloadStartSeconds = 0.65f,
            ReloadPerRoundSeconds = 0.866667f,
            ReloadEndSeconds = 1.65f,
            ReloadLoopCueOffsetSeconds = -0.04f,
            ReloadEndCueDelaySeconds = 0.84f,
            // Left at zero deliberately, same reason as the Revolver: an empty tube is the COMMON
            // reload here, and a non-zero value would route it down the base's single-motion empty
            // branch and commit all four shells at once with one shell sound.
            ReloadEmptySeconds = 0f,
            // #680 retune (Lawson, 2026-10-26: "feels like there is none"): stronger kick, slower
            // camera spring-back. RecoilRecoverySpeed still settles the muzzle, so bloom decays as before.
            RecoilPitchDegrees = 6.0f,   // heavier kick than a stock shotgun; 4.4 before #680
            RecoilYawDegrees = 1.1f,
            RecoilRecoverySpeed = 7f,
            RecoilCameraRecoverySpeed = 4f,
            RecoilPermanentClimbFraction = 0.2f,
            RecoilBloomScale = 0.257f,   // 0.35 x 4.4/6.0: bloom reads the authored pitch, so this holds single-shot bloom across the #680 raise
            PelletCount = 10,
            SpreadDegrees = 11f,
            MaxRangeMeters = 30f,       // vanilla ShotgunItem ray distance
            // Per SHOT, not per pellet (D2, #675; was PER PELLET since #286). The pellet forces one
            // shot lands on one creature are summed (still 1 each) and held to vanilla's
            // ShotgunItem distance bands by the nearest pellet hit: 5 under 3.7 m, 3 under 6 m, 2
            // beyond. Point blank no longer lands 10 force on a creature, only vanilla's 5.
            EnemyDamageClose = 1,
            EnemyDamageFar = 1,
            EnemyShotForceCapNear = 5,
            EnemyShotForceCapMid = 3,
            EnemyShotForceCapFar = 2,
            PlayerDamageClose = 100,    // unchanged effective friendly fire (was DamageClose)
            PlayerDamageFar = 25,

            // "The Shotgun takes no movement penalty" (Lawson, 2026-07-31) — a spread weapon is
            // already a spread weapon, and blooming an 11 deg cone communicates nothing. Only the
            // airborne term survives, and only so jumping reads as a stance loss on every weapon.
            CrosshairFamily = WeaponCrosshairFamily.ShotgunBracket,
            MoveBloomMaxDegrees = 0f,
            SprintBloomDegrees = 0f,
            AirborneBloomDegrees = 0.6f,
            CrouchSpreadMultiplier = 0.85f,
            // Shot bloom, authored 2026-08-22 (#284) — the last weapon in the set with none, so a
            // pumped magazine was byte-identical to a first shot. Deliberately the SLOWEST-filling
            // pair in the catalogue relative to its own base cone: 0.6 per shot to a 1.8 ceiling is
            // three of the four tube rounds to reach the top, and even then it is only ~16% on top
            // of an 11 deg pattern, where the rifle's 3.0 ceiling is 150% of its 2.0. A pump gun
            // firing at 0.7 s intervals cannot spray, so bloom here is a penalty for emptying the
            // tube into a corridor rather than a cadence brake. Recovery at 7 gives it all back in
            // about a second. Y4NGZ, NOT YET DETERMINED.
            ShotBloomPerShotDegrees = 0.6f,
            ShotBloomMaxDegrees = 1.8f,
            SpreadIsCosmetic = false,

            // Preserve the accepted clone's Item contract except model-derived placement (#660).
            // Other values come from the vanilla Shotgun asset/prefab the old registry cloned.
            // #660 also dropped the clone's IsScrap = true: shop item like the Kar98K (bags,
            // team-wipe survival, counter pays nothing). CanBeGrabbedBeforeGameStart = false: no
            // pickup before the first landing.
            Weight = 1.15f,
            TwoHanded = false,
            TwoHandedAnimation = true,
            DefensiveWeapon = true,
            StartsWithSafetyOn = false,
            CanBeGrabbedBeforeGameStart = false,
            GrabAnimation = "HoldShotgun",
            GrabAnimationTime = 0f,
            VerticalOffset = 0.090f,
            FloorYOffset = 82,
            RestingRotation = new Vector3(-10.5f, 0f, -146.8f),
            HeldRotationOffset = new Vector3(-90.89f, -1.5f, 0f),
            HeldPositionOffset = new Vector3(0f, 0.39f, 0f),
            MeshOffset = true,
            ReuseVanillaShotgunItemAssets = true,
            PreserveLegacyNetworkHash = true,
            NativeVisualConfigIsDelta = true,

            MuzzleFlashPrefabName = WeaponVfxRuntimeAssets.MuzzleFlash03,
            MuzzleFlashScale = 1f,
            VanillaFlareScale = 1f,
            ShotNoiseRange = 30f,
            ShotNoiseLoudness = 1f,

            CreditsWorth = 110,
            ShopPrice = 220,
            ShopDescription =
                "A short, brutal pump gun built for corridors. Wide pattern, heavy kick, and it " +
                "feeds from the same shells the company's own shotgun uses.",
        };

        internal const string RevolverId = "revolver";

        /// <summary>
        /// Revolver — MIGRATED to the native base 2026-08-17 (#117), the second half of that issue
        /// after the Heavy Shotgun's 2026-08-05 move and following the same recipe.
        ///
        /// What the migration buys: real per-pellet spread, the camera-authoritative aim fix, the
        /// movement-accuracy model, muzzle flash, impact bursts, bullet holes, per-surface impact
        /// audio and creature blood — none of which the cloned generation produced, because
        /// <c>WeaponMuzzleFlash.Play</c> and <c>WeaponImpactEffects.PlayShotImpacts</c> are only
        /// ever called from <c>Y4NGZWeaponBase.ApplyShot</c> and the clone fired through vanilla
        /// <c>ShotgunItem.ShootGun</c>.
        /// </summary>
        internal static readonly WeaponConfig Revolver = new WeaponConfig
        {
            Id = RevolverId,
            DisplayName = "Revolver", // "revolver" is in the reticle classifier's aimed list
            Native = true,
            // Moved off its own PistolRounds family by #148: Lawson put the revolver, the X18 and
            // one unnamed future weapon on one small-caliber tier.
            AmmoType = WeaponAmmoType.SmallCaliberRounds,
            FireMode = WeaponFireMode.HitscanSingle,
            MagazineSize = 6,
            ReloadFillsMagazine = true, // the authored reload ejects + loads every chamber
            // Dump-all (#680 D11): every reload ejects the unspent rounds to the reserve and loads
            // six, so the one authored take (six inserts, then the spin) matches every reload the
            // reserve can fill. Fewer than six only when the reserve plus the ejected rounds are short.
            ReloadEjectsUnspent = true,
            FireCooldownSeconds = 0.7f, // extracted vanilla ShotgunItem prefab useCooldown
            // Y4NGZ_IKT_Revolver_Fire is 0.5000 s (bake profile Fire 0.000-0.500, read back out of
            // the shipped bundle). Shorter than the 0.7 s cooldown, so the cooldown still governs
            // and #355's gate changes nothing here — recorded so the relation stays visible if
            // either number is ever retuned.
            FireCycleSeconds = 0.5f,

            // STAGED, SIX CHAMBERS. Staged with five chambers on 2026-08-16 (Lawson); it holds six
            // since #660 (Lawson, 2026-10-25), the count the authored take always seated. The clone
            // reloaded on vanilla's coroutine — 0.3 + 0.95 + 0.95 + 0.45 = 2.65 s with every chamber
            // committed at 2.20 s — while the authored arms take ran on for another 5.85 s. The
            // staged path finally makes the three agree, and gives revolver_reload_round_in.ogg the
            // per-round hook WeaponSoundRegistry recorded it never had.
            //
            // The TOTAL and the SPLIT are measured (#473, 2026-09-28), from the accepted bake
            // Y4NGZ_IKT_Revolver_Reload_Prop.anim (30 fps, 8.5000 s; the curves the shipped
            // iktargets bundle was built from):
            //   crane     `release` swings 0 -> 90 deg over frames 10-15 and stops at 0.500 s; it
            //             closes over frames 186-190 and stops at 6.333 s
            //   rounds    `bullet1..6` seat at frames 49, 72, 95, 118, 141, 164: every 23 frames
            //             (0.766667 s) from 1.633333 s
            //   clips     transient peaks, 10 ms envelope: barrel_out 0.16 s, round_in 0.08 s,
            //             barrel_in 0.14 s into the file
            //   start     1.633333 - 0.08                              -> ReloadStartSeconds
            //   per round 23 frames                                    -> ReloadPerRoundSeconds
            //   end       8.5 - 1.553333 - 6 x 0.766667                -> ReloadEndSeconds
            //   close cue 6.333333 - 0.14 - (1.553333 + 6 x 0.766667)  -> ReloadEndCueDelaySeconds
            //   open cue  0.5 - 0.16                                   -> ReloadStartCueDelaySeconds
            // It replaces #354's 1.10 + 5 x 1.00 + 2.40, which was reasoned from the reported
            // lateness and put the first chamber 0.45 s ahead of its round and the close 0.90 s
            // ahead of the crane. The six-chamber semantics: these marks describe the full take,
            // which is the only one the Revolver has (no Reload{N} composites), and a full six-round
            // reload now seats every round the take shows. Since the dump-all reload (#680 D11) a
            // reload of N < 6 rounds happens only when the reserve plus the ejected rounds are short;
            // it cues and commits on the first N rounds of the take, and its close cue and its end
            // come (6 - N) x 0.766667 s before the take's.
            //
            // ReloadEmptySeconds is deliberately left at zero. An empty cylinder is the COMMON
            // case on a six-shot revolver, and a non-zero value would route it down the base's
            // single-commit empty branch — one loop clip, all six rounds at once. Zero keeps the
            // per-round loop running for the empty reload too.
            ReloadSeconds = 8.5f, // non-staged fallback only; HasStagedReload wins
            ReloadStartSeconds = 1.553333f,
            ReloadPerRoundSeconds = 0.766667f,
            ReloadEndSeconds = 2.346667f, // 1.553333 + 6 x 0.766667 + 2.346667 = 8.50, the take
            ReloadStartCueDelaySeconds = 0.34f,
            ReloadEndCueDelaySeconds = 0.04f,
            ReloadSpinCueSeconds = 7.76f, // full six only: 7.77 s motion minus approved Take 2's .01 s onset
            // Ejector rod (#680): the push starts at f16 (0.533 s), bottoms at f21 (0.700 s) and
            // returns over f27-f30 (0.9-1.0 s). Take 1 (0.317 s, stop click 0.056 s into the file)
            // starts at 0.700 - 0.056, so its stop click lands on the rod bottom; it ends at 0.961 s,
            // before the first round's 1.5533. Decode and take sheet:
            //   C:\Lethal Company Modding\artifacts\Y4NGZUpgrades\680-H-audio-followups\revolver-eject\decode.md
            //   C:\Lethal Company Modding\artifacts\Y4NGZUpgrades\680-H-audio-followups\revolver-rod\listening-sheet.md
            ReloadEjectCueSeconds = 0.644f,

            // #680 retune: stronger kick (3.0 before), slower camera spring-back; muzzle settle unchanged.
            RecoilPitchDegrees = 4.5f,
            RecoilYawDegrees = 0.7f,
            RecoilRecoverySpeed = 9f,
            RecoilCameraRecoverySpeed = 4.5f,
            RecoilBloomScale = 0.233f, // 0.35 x 3.0/4.5: bloom reads the authored pitch, so this holds single-shot bloom across the #680 raise
            // Authored explicitly 2026-08-22 (#284) at the field default it was silently inheriting,
            // so the revolver's climb is a stated value like every other weapon's rather than an
            // omission. 0.2 is also the right number on its own terms: it sits below the rifle's
            // 0.25 and the bolt-action's 0.35 and level with the X18's 0.20, which is where a
            // six-shot handgun belongs. Y4NGZ, NOT YET DETERMINED.
            RecoilPermanentClimbFraction = 0.2f,
            PelletCount = 1,
            SpreadDegrees = 2f,        // #113 open decision: Lawson to confirm 2.0 -> 1.2
            MaxRangeMeters = 60f,      // was dead data on the clone; live from this build on
            // Two force per round, flat: three rounds kill a 5 HP Bracken, two a 3 HP Hoarding Bug.
            // The heaviest per-round figure in the small-calibre tier, which is what a six-shot
            // cylinder trades its capacity and its eight-second reload for. Y4NGZ, NOT YET DETERMINED.
            EnemyDamageClose = 2,
            EnemyDamageFar = 2,
            PlayerDamageClose = 60,    // unchanged effective friendly fire (was DamageClose)
            PlayerDamageFar = 30,

            // "The Revolver less so" (Lawson, 2026-07-31) — a deliberate one-handed shot should
            // suffer from movement, but nothing like a rifle does.
            CrosshairFamily = WeaponCrosshairFamily.Pistol,
            MoveBloomMaxDegrees = 0.5f,
            SprintBloomDegrees = 0.35f,
            AirborneBloomDegrees = 0.9f,
            CrouchSpreadMultiplier = 0.65f,
            ShotBloomPerShotDegrees = 0.4f, // Y4NGZ, NOT YET DETERMINED
            ShotBloomMaxDegrees = 1.2f,     // Y4NGZ, NOT YET DETERMINED
            // CLEARED BY THE MIGRATION, exactly as this flag's own doc comment always said it
            // would be. The 2 deg cone now reaches a bullet, and vanilla's 100/40/20 distance
            // bands and 5 m spherecast are gone. Accepted consequence (Lawson, 2026-08-16):
            // close-range damage drops 100 -> 60.
            SpreadIsCosmetic = false,

            // Preserve the accepted clone's Item contract except model-derived placement (#660)
            // and the body hold. The clone's Item was Object.Instantiate(vanillaShotgun) — a full
            // copy — so the held offsets and other Item fields keep the values the Heavy Shotgun's
            // block extracted from that same asset. The hold is one-handed: no two-handed body
            // animation and no named grab bool; the Revolver's own clips pose the arms and only its
            // reload brings the left hand in. Any other pistol difference (weight) is a tuning
            // change to raise on its own issue, NOT a migration default.
            // #660 also dropped the clone's IsScrap = true: shop item like the Kar98K (bags,
            // team-wipe survival, counter pays nothing). CanBeGrabbedBeforeGameStart = false: no
            // pickup before the first landing.
            Weight = 1.15f,
            TwoHanded = false,
            TwoHandedAnimation = false,
            DefensiveWeapon = true,
            StartsWithSafetyOn = false,
            CanBeGrabbedBeforeGameStart = false,
            GrabAnimation = string.Empty,
            GrabAnimationTime = 0f,
            VerticalOffset = 0.085f,
            FloorYOffset = 89,
            RestingRotation = new Vector3(-10.1f, 0f, -146.5f),
            HeldRotationOffset = new Vector3(-90.89f, -1.5f, 0f),
            HeldPositionOffset = new Vector3(0f, 0.39f, 0f),
            MeshOffset = true,
            // Without this the from-scratch Item drops the icon (the HUD draws a white box for a
            // null sprite) and the throw/clink Foley the clone inherited. Grab, pocket and drop come
            // from WeaponSoundRegistry's pool (#473).
            ReuseVanillaShotgunItemAssets = true,
            // ".Weapon.revolver", not ".NativeWeapon.revolver": existing saves already carry the
            // clone's identity and the retired clone is never registered in the same build.
            PreserveLegacyNetworkHash = true,
            // The shipped "Revolver Visual Pos/Rot/Scale" keys are 0,0,0 / 0,0,0 / 1 and that IS
            // the accepted tuning. Without this flag those zeros read as absolute replacements and
            // overwrite the authored mount above.
            NativeVisualConfigIsDelta = true,

            // #680: flash01 has no face-on element in first person; flash02's CoreGlow_2 peaks 0.77 m face-on at scale 1.
            MuzzleFlashPrefabName = WeaponVfxRuntimeAssets.MuzzleFlash02,
            MuzzleFlashScale = 1f,
            VanillaFlareScale = 0.7f,
            // The native base calls PlayAudibleNoise itself instead of riding vanilla's
            // RoundManager.PlayRandomClip. Authored at the config defaults, between the X18's
            // 24/0.8 and the Heavy Shotgun's 30/1.0. Y4NGZ, NOT YET DETERMINED.
            ShotNoiseRange = 26f,
            ShotNoiseLoudness = 0.85f,

            CreditsWorth = 80,
            ShopPrice = 80,
            ShopDescription =
                "A cylinder, no magazine, nothing to jam. Deliberate work at short range; the " +
                "reload is slow enough that you will want cover for it.",
        };

        internal const string FlameThrowerId = "flame_thrower";

        internal static readonly WeaponConfig FlameThrower = new WeaponConfig
        {
            Id = FlameThrowerId,
            DisplayName = "Flamethrower",
            AmmoType = WeaponAmmoType.Fuel,
            FireMode = WeaponFireMode.ContinuousStream,
            MagazineSize = 100,
            ReloadFillsMagazine = true,
            // Tank-swap cue delay after the reload click (#680, doc 26 "Flame Thrower reload"). Read by
            // FlamethrowerStreamDriver, clamped by ExtinguisherRules.ClampTankSwapCueDelay so the take's
            // last sound stays before the 4.2 s falling edge. Pilot capture (2026-10-27, 3 reloads): the prop
            // reload clip starts on the click frame and the realized audio start equals the configured delay
            // within DSP-buffer resolution (0.032-0.051 s at 0.05); the decode median fit is 0.033 s (RMS
            // 0.058 -> 0.050 s). A constant delay cannot fix the take's own residuals (+-0.07 s, unmatched
            // 2.12 s onset, no sound at the 2.700 s valve snap). Evidence: C:\Lethal Company Modding\artifacts\
            // Y4NGZUpgrades\680-H-audio-followups\pilot\flame-capture-table.md.
            ReloadStartCueDelaySeconds = 0.03f,
            RecoilPitchDegrees = 0f,
            RecoilYawDegrees = 0f,
            RecoilRecoverySpeed = 0f,
            PelletCount = 0,
            SpreadDegrees = 0f,
            FireCooldownSeconds = 0f,
            // INERT on this weapon, and authored anyway so the field is stated rather than inherited.
            // The flamethrower never enters Y4NGZWeaponBallistics: FlamethrowerStreamDriver resolves
            // its own truncated cone and applies its own rate-limited damage (see that class's
            // DamagePerSecond, which is what the config's "Enemy Damage Per Second" actually binds).
            EnemyDamageClose = 1,
            EnemyDamageFar = 1,
            PlayerDamageClose = 1,
            PlayerDamageFar = 1,

            // Authored explicitly by #285 so the per-weapon config has something to default from.
            // All three describe EXACTLY what the clone path did before: the weight was inherited
            // from the vanilla shotgun Item this weapon is Instantiate()d from (1.18), and the
            // two-handed pair was hardcoded true in WeaponRegistry.BuildAndRegister. Nothing here
            // changes how the shipped flamethrower carries; it only makes those values reachable.
            Weight = 1.18f,
            TwoHanded = true,
            TwoHandedAnimation = true,

            // The one weapon whose reticle is honest for free. FlamethrowerStreamDriver resolves
            // damage as a real truncated cone, so its half-angle is atan(EndRadius / MaxRange)
            // READ FROM those live constants (see WeaponAccuracy.BaseHalfAngleDegrees) rather than
            // authored by feel — which is why SpreadIsCosmetic stays false on a weapon whose
            // SpreadDegrees is 0. A stream does not bloom and does not tighten when you crouch.
            CrosshairFamily = WeaponCrosshairFamily.Stream,
            // A stream's cone is a geometric fact about the damage volume, not a claim about how
            // steady the gun is. Without this it would inherit residual bloom from the rifle the
            // player was holding a moment ago, which would be describing the wrong weapon.
            RecoilBloomScale = 0f,

            CreditsWorth = 120,
            ShopPrice = 120,
            ShopDescription =
                "Sprays burning fuel in a short cone and leaves the floor alight behind it. Runs " +
                "off fuel tanks, not rounds. Mind the tank on your back.",
        };

        // The Crossbow was removed on 2026-08-04 by Lawson's verdict (#150): it fires none of the
        // five ammo families, so it was cut rather than retargeted. Its bolt family went with it.
        // Precedent for the removal shape: the M1911, scrapped 2026-07-29 (commit 1c9e6af).

        // Heavy Pistol ("talon") removed 2026-07-10: the stacked two-hand grip proved visually
        // infeasible for LC's oversized gloves and the weapon was scrapped (workflow doc §5).

        // -----------------------------------------------------------------------------------------
        // Native generation (#91). These are NOT clones of the vanilla ShotgunItem — they are
        // Y4NGZWeaponBase items built from scratch by NativeWeaponRegistry.
        // -----------------------------------------------------------------------------------------

        // M1911 removed 2026-07-29 (Lawson: "simply not re-targetable for Lethal Company and must
        // be scrapped") — ten live FP rejections plus the grip-feasibility experiments proved the
        // root cause is LC glove geometry, not any tunable. Deregistered per the Heavy Pistol
        // precedent: evidence, the resolved live-composition grip ledger,
        // GripPoseLab and the frozen preview artifacts all stay; the config, registration, bundles
        // and FP profile are gone from the shipped set. Its ".45 ACP ROUNDS" ammo family
        // (SmallCaliberRounds) is now orphaned — see the enum comment.

        internal const string MX16A4Id = WeaponLandmarkCatalog.MX16A4Id;

        /// <summary>
        /// MX16A4 — the native rifle (Lawson, 2026-07-29: "We will move onto getting the MX16A4
        /// in-game"). Cadence and magazine are the pack's own authored values from
        /// <c>Settings/Weapons/MX16A4_Settings.asset</c> (ammo 30, fireRate 750, fullAuto 1) — the
        /// M1911 rule: authored settings are the source, READ per weapon, never copied from
        /// another gun. Damage, spread, weight and worth are Y4NGZ values with NO in-game verdict
        /// (NOT YET DETERMINED); authored sensibly for a 5.56 rifle against the M1911's 45/25 and
        /// the Heavy Shotgun's 100/25.
        /// </summary>
        internal static readonly WeaponConfig MX16A4 = new WeaponConfig
        {
            Id = MX16A4Id,
            // Player-facing rename 2026-08-06 (Lawson, release prep): the in-game item reads
            // "Assault Rifle". The Id, profile keys, bundle names and asset paths keep the
            // MX16A4 spelling on purpose — they are internal identity pinned by suites and
            // provenance (pack='y4ngz.upgrades.mx16a4.thirdperson' etc.).
            DisplayName = "Assault Rifle",
            Native = true,
            AmmoType = WeaponAmmoType.HeavyCaliberRounds, // shared with Kar98K; never SmallCaliberRounds
            FireMode = WeaponFireMode.FullAutoHitscan, // authored: MX16A4_Settings.asset fullAuto: 1

            MagazineSize = 30,          // authored: MX16A4_Settings.asset ammo: 30
            ReloadFillsMagazine = true, // magazine-fed rifle
            // Authored reload takes: tac 2.667 s clip / 2.688 s audio, empty 3.167 s / 3.192 s.
            // One config value cannot match both takes (same limitation the M1911 had); it matches
            // the common (tac) take, so an empty reload's audio outlives the refill by ~0.5 s.
            ReloadSeconds = 2.7f,

            RoundsPerMinute = 750f,     // authored: MX16A4_Settings.asset fireRate: 750
            // Left at zero deliberately (#355). 750 RPM is an 0.08 s interval and the authored
            // A_W_MX16A4_Fire prop take is 0.1 s: on a full-auto weapon the cycle is not a discrete
            // beat the next shot waits on, it is the loop the authored fire rate already describes.
            // A non-zero value here would silently cap the rifle at 600 RPM.
            FireCycleSeconds = 0f,
            PelletCount = 1,
            // #113 open decision, NOT APPLIED: raise to 3.2 so full-auto hip fire is looser than a
            // deliberate revolver shot. Unlike the Revolver's, this value IS consumed by ballistics,
            // so changing it is a real accuracy change and needs Lawson's explicit yes.
            SpreadDegrees = 2.0f,       // Y4NGZ, NOT YET DETERMINED (full-auto hip fire)
            MaxRangeMeters = 80f,       // Y4NGZ, NOT YET DETERMINED (rifle > pistol's 60)
            // One force per round, flat. The rifle's damage is its CADENCE: 750 RPM means a 5 HP
            // Bracken dies in five rounds, which is under half a second on a held trigger, and the
            // 30-round magazine is what pays for it. Raising this to 2 would make the MX16A4 twice
            // the revolver's DPS at four times its rate of fire. Y4NGZ, NOT YET DETERMINED.
            EnemyDamageClose = 1,
            EnemyDamageFar = 1,
            PlayerDamageClose = 28,     // unchanged effective friendly fire (was DamageClose)
            PlayerDamageFar = 18,

            // Accuracy model (#113). The rifle is the weapon this system exists for: 750 RPM of
            // hip fire that never opened up was the flattest thing in the game.
            CrosshairFamily = WeaponCrosshairFamily.Rifle,
            MoveBloomMaxDegrees = 1.0f,
            SprintBloomDegrees = 0.8f,
            AirborneBloomDegrees = 1.8f,
            CrouchSpreadMultiplier = 0.60f,
            // At 750 RPM a held trigger reaches the ceiling in ~0.7 s, then recovery at 6.5 pulls it
            // back in ~0.5 s once released — so tapping stays accurate and dumping a magazine does
            // not. Y4NGZ, NOT YET DETERMINED.
            ShotBloomPerShotDegrees = 0.35f,
            ShotBloomMaxDegrees = 3.0f,

            // Recoil raised 2026-07-30 ("there should be more recoil"), then REWORKED same day
            // after the transform-offset kick read as vibration in game: kicks now move the real
            // look state (cameraUp + body yaw, see WeaponRecoil). Raised again for #680 (Lawson,
            // 2026-10-26: "right now it feels like there is none"), when the kick also stopped
            // snapping and started ramping in over WeaponRecoilSpring.RampSeconds: each shot climbs
            // the view 3.2 deg (2.4 before); the camera springs back 75% of it at
            // RecoilCameraRecoverySpeed and 25% stays as true muzzle climb the player pulls down
            // against (~0.8 deg/shot, ~4 deg over a 5-round burst, ~24 deg over a full 30-round
            // dump). RecoilRecoverySpeed is the muzzle settle that decays bloom, unchanged.
            // Magnitudes NOT YET DETERMINED.
            RecoilPitchDegrees = 3.2f,
            RecoilYawDegrees = 0.7f,
            RecoilRecoverySpeed = 6.5f,
            RecoilCameraRecoverySpeed = 5f,
            RecoilPermanentClimbFraction = 0.25f,
            RecoilBloomScale = 0.263f, // 0.35 x 2.4/3.2: bloom reads the authored pitch, so this holds single-shot bloom across the #680 raise

            Weight = 1.16f,             // Y4NGZ, NOT YET DETERMINED (a rifle carries heavier)
            // It IS a two-handed rifle. Runtime behavior checked before shipping: the vanilla
            // shotgun (and the cloned Heavy Shotgun with it) ships twoHanded=true +
            // twoHandedAnimation=true through this same Item field pair and the FP path drives it
            // in game, so this is the proven configuration for a long gun, not a novel switch.
            TwoHanded = true,
            TwoHandedAnimation = true,
            DefensiveWeapon = true,
            StartsWithSafetyOn = true,
            VerticalOffset = 0.205f,
            FloorYOffset = 270,
            RestingRotation = new Vector3(0f, 0f, 0f),
            // #284. Not for the icon — mx16a4.png is authored and the copy is null-guarded — but for
            // the throw and clink Foley a from-scratch Item has none of. Grab, pocket and drop, which
            // PlayerControllerB's slot-switch paths play without a null check, come from
            // WeaponSoundRegistry's pool instead (#473), independent of the vanilla shotgun.
            ReuseVanillaShotgunItemAssets = true,
            // #680: flash01 has no face-on element in first person; flash02's CoreGlow_2 peaks 0.77 m face-on at scale 1.
            MuzzleFlashPrefabName = WeaponVfxRuntimeAssets.MuzzleFlash02,
            MuzzleFlashScale = 0.8f,
            // #680 K: at 0.5 the first-person flare read ~55 px wide at 1280x720, a third of the revolver's ~145 px.
            VanillaFlareScale = 0.7f,
            ShotNoiseRange = 30f,       // Y4NGZ, NOT YET DETERMINED
            ShotNoiseLoudness = 0.9f,

            CreditsWorth = 140,
            ShopPrice = 280,
            ShopDescription =
                "Select-fire rifle chambered for heavy calibre. Holds a long burst, and the cone " +
                "opens up fast if you hold the trigger down. Two hands, always.",
        };

        internal const string Kar98KId = WeaponLandmarkCatalog.Kar98KId;

        /// <summary>
        /// Kar98K bolt-action rifle. Magazine, cadence, fire mode and reload timing come from the
        /// FPSAnimationPack's Kar98k_Settings and authored clips. Combat tuning is deliberately
        /// labelled Y4NGZ pending a live verdict.
        /// </summary>
        internal static readonly WeaponConfig Kar98K = new WeaponConfig
        {
            Id = Kar98KId,
            // Player-facing rename 2026-08-06 (Lawson, release prep): the in-game item reads
            // "Bolt-Action Rifle". The Id, profile keys, bundle names and asset paths keep the
            // Kar98K spelling on purpose — internal identity, pinned by suites and provenance.
            DisplayName = "Bolt-Action Rifle",
            Native = true,
            AmmoType = WeaponAmmoType.HeavyCaliberRounds,
            FireMode = WeaponFireMode.HitscanSingle,

            MagazineSize = 5,           // authored: Kar98k_Settings.asset ammo: 5
            ReloadFillsMagazine = true, // one action inserts every missing round
            // Lockout follows the Fire take's bolt cycle: frame 29 is closed and locked (#680).
            // RPM is derived from that cycle; ChargeFireGate's max means Fire Cadence Multiplier
            // cannot shorten it. Foley delays remain separate in WeaponModelRuntimeAssets.
            RoundsPerMinute = 60f / WeaponFireCadence.Kar98KBoltCycleSeconds,
            FireCycleSeconds = WeaponFireCadence.Kar98KBoltCycleSeconds,
            // Per-shot bolt cues (#680 D15): a refire fades the Open now and holds the Close until
            // 1.06 s after its shot, past the bolt LOCK heard at 1.01-1.03 s, so a shot at the gate
            // never cuts the lock. Audio only; the gate above is unchanged.
            FireMechanicalRefireHoldSeconds = new[] { 0f, 1.06f },

            // Authored character/weapon clips: empty 4.6667; staged partial
            // start 1.2667 + N * 0.7667 insert + end 2.0.
            ReloadSeconds = 4.6667f,
            ReloadEmptySeconds = 4.6667f,
            ReloadStartSeconds = 1.2667f,
            ReloadPerRoundSeconds = 0.7667f,
            ReloadEndSeconds = 2.0f,

            PelletCount = 1,
            SpreadDegrees = 0.65f,      // Y4NGZ, NOT YET DETERMINED
            MaxRangeMeters = 110f,      // Y4NGZ, NOT YET DETERMINED
            // Two force per round, flat — level with the revolver, at about a twelfth of the MX16A4's
            // rate of fire and with the tightest cone in the set. A 5 HP Bracken is three shots, two
            // 0.967 s bolt cycles apart: about 1.9 s of standing still. Y4NGZ, NOT YET DETERMINED.
            EnemyDamageClose = 2,
            EnemyDamageFar = 2,
            PlayerDamageClose = 85,     // unchanged effective friendly fire (was DamageClose)
            PlayerDamageFar = 55,

            // Accuracy model (#113). The widest movement swing in the set, on purpose: a marksman
            // rifle's whole identity is that standing still is worth something. Its 0.65 deg base is
            // the tightest cone any weapon has, and moving multiplies it by ~4.
            CrosshairFamily = WeaponCrosshairFamily.Marksman,
            MoveBloomMaxDegrees = 1.4f,
            SprintBloomDegrees = 1.2f,
            AirborneBloomDegrees = 2.4f,
            CrouchSpreadMultiplier = 0.50f,
            // Bolt-action with a 0.967 s bolt lockout (~62 RPM): the follow-up shot is meaningfully worse, and there is no
            // third shot fast enough to matter. Y4NGZ, NOT YET DETERMINED.
            ShotBloomPerShotDegrees = 0.5f,
            ShotBloomMaxDegrees = 1.0f,

            // #680 retune: stronger kick (6.0 before), slower camera spring-back; muzzle settle unchanged.
            RecoilPitchDegrees = 7.5f,  // Y4NGZ, NOT YET DETERMINED
            RecoilYawDegrees = 1.0f,
            RecoilRecoverySpeed = 5.5f,
            RecoilCameraRecoverySpeed = 3.5f,
            RecoilPermanentClimbFraction = 0.35f,
            RecoilBloomScale = 0.28f,   // 0.35 x 6.0/7.5: bloom reads the authored pitch, so this holds single-shot bloom across the #680 raise
            Weight = 1.20f,             // Y4NGZ, NOT YET DETERMINED
            TwoHanded = true,
            TwoHandedAnimation = true,
            DefensiveWeapon = true,
            StartsWithSafetyOn = true,
            VerticalOffset = 0.025f,
            FloorYOffset = 270,
            RestingRotation = new Vector3(0f, 0f, 90f),
            // #284, same reason as the MX16A4's: vanilla throw/clink Foley for an Item that has
            // none, with the authored kar98k.png icon preserved by the null guard.
            ReuseVanillaShotgunItemAssets = true,

            // RVFX 03 is the largest smoke-bearing rifle burst in the shipped three-effect set.
            // The Kar source pack has no muzzle VFX of its own, so this is an explicit high-power
            // bolt-action choice rather than the old arbitrary native-weapon default (01).
            MuzzleFlashPrefabName = WeaponVfxRuntimeAssets.MuzzleFlash03,
            MuzzleFlashScale = 1f,
            VanillaFlareScale = 0.9f,
            ShotNoiseRange = 38f,       // Y4NGZ, NOT YET DETERMINED
            ShotNoiseLoudness = 1.0f,
            CreditsWorth = 165,         // Y4NGZ, NOT YET DETERMINED
            ShopPrice = 165,
            ShopDescription =
                "Bolt-action marksman rifle on heavy calibre. The tightest shot in the catalogue " +
                "if you stand still for it, and nearly useless on the move.",
        };

        internal const string X18Id = WeaponLandmarkCatalog.X18Id;

        /// <summary>
        /// X18 semi-automatic pistol. Capacity and cadence come from the pack's X18 settings, while
        /// the original full-auto behavior is deliberately overridden by Lawson's 2026-08-02
        /// direction: one shot per click. The two reload durations come from its authored
        /// first-person takes. Combat and economy values are provisional Y4NGZ tuning pending
        /// Lawson's first in-game verdict.
        /// </summary>
        internal static readonly WeaponConfig X18 = new WeaponConfig
        {
            Id = X18Id,
            // Player-facing rename 2026-08-06 (Lawson, release prep): the in-game item reads
            // "Pistol". The Id, profile keys, bundle names and asset paths keep the X18
            // spelling on purpose — internal identity, pinned by suites and provenance.
            DisplayName = "Pistol",
            Native = true,
            AmmoType = WeaponAmmoType.SmallCaliberRounds,
            FireMode = WeaponFireMode.HitscanSingle,

            MagazineSize = 17,          // authored: X18 settings ammo: 17
            ReloadFillsMagazine = true,
            ReloadSeconds = 2.316667f,  // authored A_FP_X18_Reload_Tac
            ReloadEmptySeconds = 2.583333f, // authored A_FP_X18_Reload_Empty

            // Preserve the authored 900 RPM as the minimum interval between accepted clicks; the
            // single-shot fire mode means holding LMB never repeats a shot.
            RoundsPerMinute = 900f,
            // Left at zero (#355): the X18 publishes no measured Fire take anywhere in the repo —
            // its slide cycle lives inside y4ngz-upgrades-x18.armorybundle and has never been read
            // back — and the pistol ships no FireMechanicalClips, so there is nothing to gate on.
            // Guessing a number here would be a balance change dressed as a fix; the authored
            // 900 RPM governs until a Fire length is measured.
            FireCycleSeconds = 0f,
            PelletCount = 1,
            SpreadDegrees = 2.2f,       // Y4NGZ, NOT YET DETERMINED
            MaxRangeMeters = 55f,       // Y4NGZ, NOT YET DETERMINED
            // Half a shovel blow per round (D1, #675), per creature: EnemyForce replaces the
            // EnemyDamageClose/Far curve and runs through the host's per-creature carry, so the
            // pistol deals 0, 1, 0, 1 on one creature and every round still alerts it. It is the
            // weapon you fall back to, not the one you pick. Y4NGZ, NOT YET DETERMINED.
            EnemyForce = 0.5f,
            PlayerDamageClose = 22,     // unchanged effective friendly fire (was DamageClose)
            PlayerDamageFar = 12,

            CrosshairFamily = WeaponCrosshairFamily.Pistol,
            MoveBloomMaxDegrees = 0.65f,
            SprintBloomDegrees = 0.5f,
            AirborneBloomDegrees = 1.1f,
            CrouchSpreadMultiplier = 0.65f,
            ShotBloomPerShotDegrees = 0.28f,
            ShotBloomMaxDegrees = 2.4f,

            // #680 retune: stronger kick (1.35 before), slower camera spring-back; muzzle settle unchanged.
            RecoilPitchDegrees = 2.2f,
            RecoilYawDegrees = 0.45f,
            RecoilRecoverySpeed = 8.5f,
            RecoilCameraRecoverySpeed = 5f,
            RecoilPermanentClimbFraction = 0.20f,
            RecoilBloomScale = 0.215f, // 0.35 x 1.35/2.2: bloom reads the authored pitch, so this holds single-shot bloom across the #680 raise

            Weight = 1.06f,
            TwoHanded = false,
            TwoHandedAnimation = false,
            DefensiveWeapon = true,
            StartsWithSafetyOn = true,
            VerticalOffset = 0.135f,
            FloorYOffset = 270,
            RestingRotation = new Vector3(0f, 0f, 0f),
            // #284, same reason as the MX16A4's: vanilla throw/clink Foley for an Item that has
            // none, with the authored x18.png icon preserved by the null guard.
            ReuseVanillaShotgunItemAssets = true,
            // #680: flash01 has no face-on element in first person; flash02's CoreGlow_2 peaks 0.77 m face-on at scale 1.
            MuzzleFlashPrefabName = WeaponVfxRuntimeAssets.MuzzleFlash02,
            MuzzleFlashScale = 0.75f,
            VanillaFlareScale = 0.5f,
            ShotNoiseRange = 24f,
            ShotNoiseLoudness = 0.8f,

            CreditsWorth = 95,
            ShopPrice = 50,
            ShopDescription =
                "Semi-automatic sidearm on small calibre. One shot per click, a deep magazine, " +
                "and light enough to keep a hand free for the ladder.",
        };

        internal const string Rpg7Id = WeaponLandmarkCatalog.Rpg7Id;
        // Seat beat: TP clip RPG7_TP_ReloadEmpty puts the left hand at the muzzle at 1.80 s of clip time; V1 may adjust it.
        internal const float RocketSeatSeconds = 1.80f;

        /// <summary>
        /// RPG-7 rocket launcher (#531), the first native weapon that fires a projectile. One rocket
        /// in the tube, a server-authoritative rocket per shot (<see cref="RocketTuning"/>), and its
        /// own Rockets ammo family (decision D4). Needs its world bundle for the rocket prefab, so a
        /// missing bundle hides it rather than shipping a launcher that cannot launch. Combat and
        /// economy values are provisional Y4NGZ tuning pending Lawson's first in-game verdict.
        /// </summary>
        internal static readonly WeaponConfig Rpg7 = new WeaponConfig
        {
            Id = Rpg7Id,
            DisplayName = "RPG-7",
            Native = true,
            AmmoType = WeaponAmmoType.Rockets,
            FireMode = WeaponFireMode.RocketProjectile,

            MagazineSize = 1,           // one rocket in the tube
            ReloadFillsMagazine = true,
            // The tube is empty after every shot, so a trigger-started reload would answer every
            // follow-up pull with four seconds of reload; the trigger only clicks and R reloads.
            EmptyTriggerStartsReload = false,
            // Four authored launch takes and no burst to cycle through them.
            RandomizeFireClips = true,
            RequiresWorldBundle = true,
            // Both reload cases play the one authored take, so both durations are its length:
            // RPG7_ReloadEmpty, 125 frames at 30 fps, measured by R1 (#531). The rocket is seated at
            // 1.80 s; the reserve is still drawn when the reload completes.
            ReloadSeconds = 4.1667f,
            ReloadEmptySeconds = 4.1667f,

            // One second between accepted shots. A cadence floor only: with a one-round tube the
            // reload is what actually paces the weapon. Y4NGZ, NOT YET DETERMINED.
            RoundsPerMinute = 60f,
            FireCycleSeconds = 0f,      // no measured Fire take; the RPG7_Hold clip stands in (FP)
            PelletCount = 1,
            SpreadDegrees = 0f,
            // Informational: speed x flight time at the RocketTuning defaults (40 m/s x 6 s). The
            // rocket's own flight timeout, not this value, ends a shot.
            MaxRangeMeters = 240f,
            // INERT on this weapon, the flamethrower's precedent: a rocket never enters
            // Y4NGZWeaponBallistics, and the Rocket keys (Explosion Player Damage, Direct Hit Enemy
            // Damage, the two blast ranges) replace both curves. Zero so a stray hitscan resolve
            // could never hurt anything.
            EnemyDamageClose = 0,
            EnemyDamageFar = 0,
            PlayerDamageClose = 0,
            PlayerDamageFar = 0,

            // A rocket has no cone to represent, so the reticle is the fixed aim mark the Grenade
            // Launcher wears, and the previous weapon's kick must not bloom a cone onto it.
            CrosshairFamily = WeaponCrosshairFamily.Projectile,
            RecoilBloomScale = 0f,
            SpreadIsCosmetic = false,

            // Coded kick: the FP manifest's Fire slot holds RPG7_Hold (no authored fire take, the
            // MX16A4 pattern), so this camera recoil and the big camera shake are the whole felt
            // shot. Lawson, #531: the view climbs "ever so slightly", what was then the Revolver's
            // 3.0 deg pitch with less sway and half the Kar98K's 6.0. Left at 3 by the #680 retune,
            // which only moved its camera spring-back onto its own muzzle-settle speed.
            RecoilPitchDegrees = 3f,
            RecoilYawDegrees = 0.5f,
            RecoilRecoverySpeed = 5f,
            RecoilCameraRecoverySpeed = 5f,
            RecoilPermanentClimbFraction = 0.1f,

            // Heaviest weapon in the set, above the Kar98K's 1.20 and the Heavy Shotgun's 1.15.
            // Y4NGZ, NOT YET DETERMINED.
            Weight = 1.25f,
            // Fully two-handed, as the MX16A4 and Kar98K are: a shoulder launcher is never carried
            // one-handed.
            TwoHanded = true,
            TwoHandedAnimation = true,
            DefensiveWeapon = true,
            StartsWithSafetyOn = true,
            VerticalOffset = 0.085f,
            FloorYOffset = 270,
            RestingRotation = new Vector3(0f, 0f, 90f),
            // #284, same reason as the MX16A4's: vanilla throw/clink Foley for an Item that has
            // none, with any authored icon preserved by the null guard.
            ReuseVanillaShotgunItemAssets = true,

            // The largest burst in the shipped set, scaled up for a launcher's backblast-sized
            // flash. Y4NGZ, NOT YET DETERMINED.
            MuzzleFlashPrefabName = WeaponVfxRuntimeAssets.MuzzleFlash03,
            MuzzleFlashScale = 1.6f,
            VanillaFlareScale = 1.3f,
            // Louder and further than the Kar98K's 38/1.0, the loudest gun before it.
            ShotNoiseRange = 45f,       // Y4NGZ, NOT YET DETERMINED
            ShotNoiseLoudness = 1.0f,

            CreditsWorth = 500,
            ShopPrice = 500,
            ShopDescription =
                "A shoulder-fired launcher that puts one rocket wherever you point it, so check " +
                "what is behind you and how close you are standing before you pull the trigger.",
            Rocket = new RocketTuning(),
        };

        internal const string ChainsawId = WeaponLandmarkCatalog.ChainsawId;

        /// <summary>
        /// Chainsaw (#531), the first native weapon that never fires. The held rev key (left mouse
        /// by default) revs the engine and cuts whatever the bar touches on a server tick
        /// (<see cref="ChainsawTuning"/>); R pulls the starter cord, and the saw starts only after
        /// <see cref="ChainsawTuning.PullsToStart"/> pulls have caught. No ammunition family exists
        /// for it (<see cref="WeaponAmmoType.None"/>), Q does nothing, and it needs its world bundle
        /// for the saw itself and its engine audio. Combat and economy values are provisional Y4NGZ
        /// tuning pending Lawson's first in-game verdict.
        /// </summary>
        internal static readonly WeaponConfig Chainsaw = new WeaponConfig
        {
            Id = ChainsawId,
            DisplayName = "Chainsaw",
            Native = true,
            AmmoType = WeaponAmmoType.None,
            FireMode = WeaponFireMode.Melee,

            // Load-bearing for the shared magazine plumbing (save/load, HUD, the base's state
            // message all assume a positive size) and never consumed: nothing fires, so nothing
            // ever empties it.
            MagazineSize = 1,
            ReloadFillsMagazine = true,
            // The use button revs this weapon through its own action (ChainsawInput), never the
            // trigger; a trigger-started reload would answer it with the base's reload, which has no
            // meaning here. R is the pull, owned by the chainsaw driver.
            EmptyTriggerStartsReload = false,
            RequiresWorldBundle = true,

            // INERT on this weapon, the flamethrower's and the RPG-7's precedent: nothing ever
            // enters Y4NGZWeaponBallistics, and the chainsaw keys (Enemy/Player Damage Per Cut,
            // Cone Reach/Radius) replace both curves. Zero so a stray hitscan resolve could never
            // hurt anything.
            PelletCount = 1,
            SpreadDegrees = 0f,
            EnemyDamageClose = 0,
            EnemyDamageFar = 0,
            PlayerDamageClose = 0,
            PlayerDamageFar = 0,
            RecoilPitchDegrees = 0f,
            RecoilYawDegrees = 0f,
            RecoilPermanentClimbFraction = 0f,

            // No cone to represent, so the fixed aim mark the RPG-7 wears, with nothing blooming it.
            CrosshairFamily = WeaponCrosshairFamily.Projectile,
            RecoilBloomScale = 0f,
            SpreadIsCosmetic = false,

            // Carried like the RPG-7: heavy, both hands, a defensive weapon for enemy threat.
            // Y4NGZ, NOT YET DETERMINED.
            Weight = 1.25f,
            TwoHanded = true,
            TwoHandedAnimation = true,
            DefensiveWeapon = true,
            // Q does nothing on the chainsaw (#531): there is no safety to start engaged.
            StartsWithSafetyOn = false,
            VerticalOffset = 0.07f,
            FloorYOffset = 270,
            RestingRotation = new Vector3(0f, 0f, 0f),
            // #284, same reason as the RPG-7's: vanilla throw/clink Foley for an Item that has
            // none, with any authored icon preserved by the null guard.
            ReuseVanillaShotgunItemAssets = true,

            CreditsWorth = 400,
            ShopPrice = 250,
            ShopDescription =
                "A two-stroke chainsaw. Hold {ChainsawRev} to rev it and cut whatever the bar touches; " +
                "press {ReloadWeapon} to pull the starter cord, a few times, to start it, and again after a stall. On a running saw, {ReloadWeapon} tops the rev meter back up.",
            Chainsaw = new ChainsawTuning(),
        };

        internal const string FireAxeId = WeaponLandmarkCatalog.FireAxeId;

        /// <summary>
        /// Fire Axe (#675), the first <see cref="WeaponFireMode.MeleeSwing"/> weapon. Left mouse
        /// swings it and the host lands at most one hit per swing at the clip's contact frame
        /// (<see cref="MeleeSwingProfile"/>). No ammunition family
        /// (<see cref="WeaponAmmoType.None"/>), no safety, no reload. Its world bundle ships with
        /// the measured M1 clips and landmarks; a missing bundle still hides it from the shop and
        /// interiors. Combat and economy values await Lawson's first in-game verdict.
        /// </summary>
        internal static readonly WeaponConfig FireAxe = new WeaponConfig
        {
            Id = FireAxeId,
            DisplayName = "Fire Axe",
            Native = true,
            AmmoType = WeaponAmmoType.None,
            FireMode = WeaponFireMode.MeleeSwing,

            // Load-bearing for the shared magazine plumbing (save/load, HUD, the base's state
            // message all assume a positive size) and never consumed: a swing is not a shot, so
            // nothing ever empties it.
            MagazineSize = 1,
            ReloadFillsMagazine = true,
            // LMB swings through MeleeSwingDriver, never the trigger, and R does nothing on an axe.
            EmptyTriggerStartsReload = false,
            RequiresWorldBundle = true,
            // No magazine to count, so the ammo counter stays hidden while the axe is held.
            HidesMagazineHud = true,

            // INERT on this weapon, the chainsaw's precedent: nothing ever enters
            // Y4NGZWeaponBallistics, and the swing keys (Enemy Force, Player Damage, Reach and
            // Sweep Radius) replace both curves. Zero so a stray hitscan resolve could never hurt
            // anything.
            PelletCount = 1,
            SpreadDegrees = 0f,
            EnemyDamageClose = 0,
            EnemyDamageFar = 0,
            PlayerDamageClose = 0,
            PlayerDamageFar = 0,
            RecoilPitchDegrees = 0f,
            RecoilYawDegrees = 0f,
            RecoilPermanentClimbFraction = 0f,

            // No cone to represent, so the chainsaw's fixed aim mark, with nothing blooming it.
            CrosshairFamily = WeaponCrosshairFamily.Projectile,
            RecoilBloomScale = 0f,
            SpreadIsCosmetic = false,

            // Not two-handed for the carry rules (a second item, sprint and ladders stay open), but
            // held with the two-handed pose; a defensive weapon for enemy threat. Y4NGZ, NOT YET
            // DETERMINED.
            Weight = 1.1f,
            TwoHanded = false,
            TwoHandedAnimation = true,
            DefensiveWeapon = true,
            // No safety on an axe.
            StartsWithSafetyOn = false,
            // M1 A1: flat on the measured 0.024 m thickness, with +Z still along the haft.
            VerticalOffset = 0.012f,
            FloorYOffset = 270,
            RestingRotation = new Vector3(0f, 0f, 90f),
            // +X becomes up at rest. Extend only the upper grab face by 3 cm: its top is
            // 0.064 m above the shelf, clearing the Cupboard's ~0.05 m placement trigger.
            PickupColliderExtension = new Vector3(0.03f, 0f, 0f),
            // #284, same reason as the chainsaw's: vanilla throw/clink Foley for an Item that has
            // none, with any authored icon preserved by the null guard.
            ReuseVanillaShotgunItemAssets = true,

            CreditsWorth = 150,
            ShopPrice = 150,
            ShopDescription =
                "A red fire axe. {ActivateItem} swings it; slow, but each hit lands like two shovel blows.",
            ToolTips = new[] { "Swing : [{ActivateItem}]" },
            MeleeSwing = new MeleeSwingProfile
            {
                SwingClipSeconds = 1.0f, // W6-A (#675): 30 frames at 30 fps
                ContactSeconds = 0.5f, // W6-A (#675, doc 21 Timing): frame 15
                // W6-A (#675, doc 21 Timing): 4.5 % under 1.1 for "5 % too slow". A saved 1.1 moves
                // once in ArmoryConfigMigration.RetuneFireAxeCadenceDefault.
                CadenceSeconds = 1.05f,
                // Retained reach: 0.89123 m weapon + about 0.61 m estimated arm allowance.
                ReachMetres = 1.5f,
                RadiusMetres = 0.5f, // retained gameplay tuning, not measured blade width
                EnemyForce = 2f,
                PlayerDamage = 20,
                AlternateClips = 0,
                HitId = 1,
                FpSwingTrigger = "Y4NGZ_FireAxeFP_Swing",
                TpSwingTrigger = "Y4NGZ_FireAxeTP_Swing",
                WorldContactKind = WeaponWorldContactKind.MeleeChop,
            },
        };

        internal const string ExtinguisherId = "extinguisher";

        /// <summary>
        /// Extinguisher (#675), the first <see cref="WeaponFireMode.ExtinguisherStream"/> weapon. Held
        /// left mouse sprays the flamethrower's cone; the host slows the enemies in it and puts out
        /// burning enemies and players (<see cref="ExtinguisherTuning"/>). No ammunition family
        /// (<see cref="WeaponAmmoType.None"/>), no safety and no reload: the magazine is a finite
        /// charge that nothing refills (<see cref="WeaponConfig.CanReload"/>), kept with the item
        /// across drops, pockets and saves. A missing world bundle hides it from the shop and
        /// interiors. Price and tuning are Lawson's (#675 D4-D6).
        /// </summary>
        internal static readonly WeaponConfig Extinguisher = new WeaponConfig
        {
            Id = ExtinguisherId,
            DisplayName = "Extinguisher",
            Native = true,
            AmmoType = WeaponAmmoType.None,
            FireMode = WeaponFireMode.ExtinguisherStream,

            // The charge, in charge units: equals ExtinguisherRules.ChargeUnits (a literal so the
            // projects that compile this file without the rules still build). The shared magazine
            // plumbing persists it with the item.
            MagazineSize = 1000,
            CanReload = false,
            ReloadFillsMagazine = false,
            // LMB sprays through the extinguisher's own driver, never the trigger, and nothing reloads.
            EmptyTriggerStartsReload = false,
            RequiresWorldBundle = true,

            // INERT on this weapon, the flamethrower's and the axe's precedent: nothing ever enters
            // Y4NGZWeaponBallistics, and the spray deals no damage. Zero so a stray shot could never
            // hurt or kick anything.
            PelletCount = 0,
            SpreadDegrees = 0f,
            EnemyDamageClose = 0,
            EnemyDamageFar = 0,
            PlayerDamageClose = 0,
            PlayerDamageFar = 0,
            RecoilPitchDegrees = 0f,
            RecoilYawDegrees = 0f,
            RecoilPermanentClimbFraction = 0f,

            // The flamethrower's cone, so the flamethrower's stream reticle, with nothing blooming it.
            CrosshairFamily = WeaponCrosshairFamily.Stream,
            RecoilBloomScale = 0f,

            Weight = 1.08f,
            TwoHanded = false,
            // The two-handed carry pose, as the Fire Axe row (TwoHanded false, TwoHandedAnimation
            // true, no GrabAnimation): the third-person profile and the landmark row's two-hand
            // carrier seat both hands. The Flamethrower and Chainsaw rows set no GrabAnimation
            // either, but they are TwoHanded.
            TwoHandedAnimation = true,
            // No safety on an extinguisher.
            StartsWithSafetyOn = false,
            // The model origin is the base, so it rests on the floor with no lift, upright. The
            // bore check (verification/ArmoryShopNameChecks) wants FloorYOffset + 90 + the nozzle's
            // yaw (atan2(-0.838412, 0.38528) = -65.32 deg, the W7-X1 horn) within 2 deg of 0 mod 360:
            // 335 gives -0.32.
            VerticalOffset = 0f,
            FloorYOffset = 335,
            RestingRotation = new Vector3(0f, 0f, 0f),
            // #284, the axe's reason: vanilla throw/clink Foley for an Item that has none, with any
            // authored icon preserved by the null guard.
            ReuseVanillaShotgunItemAssets = true,

            CreditsWorth = 80,
            ShopPrice = 80,
            ShopDescription = "Sprays a slowing cloud that puts out fires. Cannot be refilled.",
            ToolTips = new[] { "Spray : [{ActivateItem}]" },
            Extinguisher = new ExtinguisherTuning(),
        };

        internal const string CrowbarId = WeaponLandmarkCatalog.CrowbarId;

        /// <summary>
        /// Crowbar (#675), the second <see cref="WeaponFireMode.MeleeSwing"/> weapon and the first
        /// one-handed one, on the Fire Axe's terms: left mouse swings it and the host lands at most
        /// one hit per swing at the clip's contact frame (<see cref="MeleeSwingProfile"/>). No
        /// ammunition family (<see cref="WeaponAmmoType.None"/>), no safety, no reload. The swing
        /// timings and placement are measured in M2 report A1 (2026-10-26); a missing world bundle
        /// still hides it from the shop and interiors. Combat and economy values await Lawson's
        /// first in-game verdict.
        /// </summary>
        internal static readonly WeaponConfig Crowbar = new WeaponConfig
        {
            Id = CrowbarId,
            DisplayName = "Crowbar",
            Native = true,
            AmmoType = WeaponAmmoType.None,
            FireMode = WeaponFireMode.MeleeSwing,

            // The Fire Axe's plumbing: a positive magazine size nothing ever consumes.
            MagazineSize = 1,
            ReloadFillsMagazine = true,
            // LMB swings through MeleeSwingDriver, never the trigger, and R does nothing.
            EmptyTriggerStartsReload = false,
            RequiresWorldBundle = true,
            // No magazine to count, so the ammo counter stays hidden while the crowbar is held.
            HidesMagazineHud = true,

            // INERT, as on the Fire Axe: nothing enters Y4NGZWeaponBallistics, and the swing keys
            // replace both curves.
            PelletCount = 1,
            SpreadDegrees = 0f,
            EnemyDamageClose = 0,
            EnemyDamageFar = 0,
            PlayerDamageClose = 0,
            PlayerDamageFar = 0,
            RecoilPitchDegrees = 0f,
            RecoilYawDegrees = 0f,
            RecoilPermanentClimbFraction = 0f,

            // No cone to represent, so the Fire Axe's fixed aim mark, with nothing blooming it.
            CrosshairFamily = WeaponCrosshairFamily.Projectile,
            RecoilBloomScale = 0f,
            SpreadIsCosmetic = false,

            // One-handed for the carry rules and for the pose: the right hand holds it and the left
            // hangs empty (M2's third-person Hold), so the vanilla one-hand hold under the
            // third-person pack matches it. A defensive weapon for enemy threat. Y4NGZ, NOT YET
            // DETERMINED.
            Weight = 1.05f,
            TwoHanded = false,
            TwoHandedAnimation = false,
            DefensiveWeapon = true,
            // No safety on a crowbar.
            StartsWithSafetyOn = false,
            // M2 A1: flat on its side, +X up, with +Z still along the shaft.
            VerticalOffset = 0.0229f,
            FloorYOffset = 270,
            RestingRotation = new Vector3(0f, 0f, 90f),
            // +X becomes up at rest. Extend only the upper grab face by 1 cm: its top is 0.066 m
            // above the shelf, clearing the Cupboard's ~0.05 m placement trigger.
            PickupColliderExtension = new Vector3(0.01f, 0f, 0f),
            // #284, same reason as the Fire Axe's: vanilla throw/clink Foley for an Item that has
            // none, with any authored icon preserved by the null guard.
            ReuseVanillaShotgunItemAssets = true,

            CreditsWorth = 60,
            ShopPrice = 40,
            ShopDescription =
                "A steel crowbar. {ActivateItem} swings it; quick, and each hit lands like one shovel blow.",
            ToolTips = new[] { "Swing : [{ActivateItem}]" },
            MeleeSwing = new MeleeSwingProfile
            {
                SwingClipSeconds = 0.6f, // M2 A1: 18 frames at 30 fps
                ContactSeconds = 0.233333f, // W6-C (#675, doc 21 Timing): frame 7
                // As long as the clip: both packs restart the swing on the trigger, so a shorter
                // cadence would cut swings short (M2 risk 8).
                CadenceSeconds = 0.6f,
                // Raised from 1.22 m / 0.5 m to match Fire Axe & vanilla Shovel spacing (BetterArmory#11).
                ReachMetres = 1.5f,
                RadiusMetres = 0.6f,
                EnemyForce = 1f,
                PlayerDamage = 10,
                AlternateClips = 0,
                HitId = 1,
                FpSwingTrigger = "Y4NGZ_CrowbarFP_Swing",
                TpSwingTrigger = "Y4NGZ_CrowbarTP_Swing",
                WorldContactKind = WeaponWorldContactKind.MeleeBlunt,
            },
        };

        internal const string MacheteId = WeaponLandmarkCatalog.MacheteId;

        /// <summary>
        /// Machete (#675), the third <see cref="WeaponFireMode.MeleeSwing"/> weapon, the second
        /// one-handed one and the first alternating one (<see cref="MeleeSwingProfile.AlternateClips"/>
        /// 2: forehand then backhand), on the Fire Axe's terms: left mouse swings it and the host
        /// lands at most one hit per swing at the clip's contact frame
        /// (<see cref="MeleeSwingProfile"/>). No ammunition family
        /// (<see cref="WeaponAmmoType.None"/>), no safety, no reload. The swing timings and
        /// placement are hand-authored in M3 (doc 19, <c>docs/weapon-retarget/19-machete-hand-authored-source.md</c>);
        /// a missing world bundle still hides it from the shop and interiors. Combat and economy
        /// values await Lawson's first in-game verdict.
        /// </summary>
        internal static readonly WeaponConfig Machete = new WeaponConfig
        {
            Id = MacheteId,
            DisplayName = "Machete",
            Native = true,
            AmmoType = WeaponAmmoType.None,
            FireMode = WeaponFireMode.MeleeSwing,

            // The Fire Axe's plumbing: a positive magazine size nothing ever consumes.
            MagazineSize = 1,
            ReloadFillsMagazine = true,
            // LMB swings through MeleeSwingDriver, never the trigger, and R does nothing.
            EmptyTriggerStartsReload = false,
            RequiresWorldBundle = true,
            // No magazine to count, so the ammo counter stays hidden while the machete is held.
            HidesMagazineHud = true,

            // INERT, as on the Fire Axe: nothing enters Y4NGZWeaponBallistics, and the swing keys
            // replace both curves.
            PelletCount = 1,
            SpreadDegrees = 0f,
            EnemyDamageClose = 0,
            EnemyDamageFar = 0,
            PlayerDamageClose = 0,
            PlayerDamageFar = 0,
            RecoilPitchDegrees = 0f,
            RecoilYawDegrees = 0f,
            RecoilPermanentClimbFraction = 0f,

            // No cone to represent, so the Fire Axe's fixed aim mark, with nothing blooming it.
            CrosshairFamily = WeaponCrosshairFamily.Projectile,
            RecoilBloomScale = 0f,
            SpreadIsCosmetic = false,

            // One-handed for the carry rules and for the pose: the right hand holds it and the left
            // hangs empty (the third-person Hold), so the vanilla one-hand hold under the
            // third-person pack matches it. A defensive weapon for enemy threat. Y4NGZ, NOT YET
            // DETERMINED.
            Weight = 1.05f,
            TwoHanded = false,
            TwoHandedAnimation = false,
            DefensiveWeapon = true,
            // No safety on a machete.
            StartsWithSafetyOn = false,
            // Doc 19 line 83: flat on its side, +X up, with +Z still along the handle. Half the
            // 0.0165 m thickness is 0.00825, so 0.0082 would fail the shop clearance check by
            // 0.05 mm; rounded up to 0.0083 as the crowbar's 0.02285 became 0.0229.
            VerticalOffset = 0.0083f,
            // Bore check: MuzzleForward (0, 0, 1) under rest Z 90 gives boreYaw 0, (270 + 90) % 360 = 0.
            FloorYOffset = 270,
            RestingRotation = new Vector3(0f, 0f, 90f),
            // +X becomes up at rest. Extend only the upper grab face by 3.4 cm: the pickup top
            // (0.01825 + 0.034 + 0.0083 m) clears the 0.06 m M4a shelf guard, so the 0.0165 m thin
            // blade can still be grabbed off the Cupboard's ~0.05 m placement trigger.
            PickupColliderExtension = new Vector3(0.034f, 0f, 0f),
            // #284, same reason as the Fire Axe's: vanilla throw/clink Foley for an Item that has
            // none, with any authored icon preserved by the null guard.
            ReuseVanillaShotgunItemAssets = true,

            // D2 (#675): the machete's price, 90 credits.
            CreditsWorth = 90,
            ShopPrice = 90,
            ShopDescription =
                "A long machete. {ActivateItem} swings it, forehand then backhand; quick, and each hit lands like one shovel blow.",
            ToolTips = new[] { "Swing : [{ActivateItem}]" },
            MeleeSwing = new MeleeSwingProfile
            {
                SwingClipSeconds = 0.433333f, // doc 19 line 76: 13 frames at 30 fps
                ContactSeconds = 0.2f, // doc 19 line 77: frame 6
                // Doc 19 line 78 (D2): 0.0167 s spare after each swing, so the next press never
                // restarts a clip on its trigger.
                CadenceSeconds = 0.45f,
                // Raised from 1.19 m / 0.5 m to keep one-handed melee spacing reliable alongside vanilla Shovel (BetterArmory#11).
                ReachMetres = 1.45f,
                RadiusMetres = 0.6f,
                EnemyForce = 1f,
                PlayerDamage = 10,
                // Doc 19 lines 371-373: ResolveTrigger appends A/B to the swing triggers below, so the
                // swings alternate forehand (A) then backhand (B).
                AlternateClips = 2,
                HitId = 1,
                FpSwingTrigger = "Y4NGZ_MacheteFP_Swing",
                TpSwingTrigger = "Y4NGZ_MacheteTP_Swing",
                WorldContactKind = WeaponWorldContactKind.MeleeSlash,
            },
        };

        internal const string GrenadeLauncherId = WeaponLandmarkCatalog.GrenadeLauncherId;

        /// <summary>
        /// MGL-6 rotary 40mm Grenade Launcher. Fires server-authoritative 40mm grenade rounds from
        /// a 6-shot revolving drum using its own <see cref="WeaponAmmoType.GrenadeRounds"/> reserve.
        /// Impact-detonates past the short arming safety distance (2.5 m); point-blank hits bounce
        /// onto a short fallback fuse instead of insta-killing the user.
        /// </summary>
        internal static readonly WeaponConfig GrenadeLauncher = new WeaponConfig
        {
            Id = GrenadeLauncherId,
            DisplayName = "MGL-6 Grenade Launcher",
            Native = true,
            AmmoType = WeaponAmmoType.GrenadeRounds,
            FireMode = WeaponFireMode.GrenadeLauncherProjectile,

            MagazineSize = 6,
            ReloadFillsMagazine = true,
            EmptyTriggerStartsReload = false,
            RequiresWorldBundle = true,
            ReloadSeconds = 2.6f,
            ReloadEmptySeconds = 2.6f,

            RoundsPerMinute = 75f,
            FireCycleSeconds = 0.40f,
            PelletCount = 1,
            SpreadDegrees = 0f,
            MaxRangeMeters = 120f,
            EnemyDamageClose = 0,
            EnemyDamageFar = 0,
            PlayerDamageClose = 0,
            PlayerDamageFar = 0,

            CrosshairFamily = WeaponCrosshairFamily.Projectile,
            RecoilBloomScale = 0f,
            SpreadIsCosmetic = false,

            RecoilPitchDegrees = 4.2f,
            RecoilYawDegrees = 0.8f,
            RecoilRecoverySpeed = 6f,
            RecoilCameraRecoverySpeed = 5f,
            RecoilPermanentClimbFraction = 0.15f,

            Weight = 1.24f,
            TwoHanded = true,
            TwoHandedAnimation = true,
            DefensiveWeapon = true,
            StartsWithSafetyOn = true,
            VerticalOffset = 0.090f,
            FloorYOffset = 270,
            RestingRotation = new Vector3(0f, 0f, 90f),
            ReuseVanillaShotgunItemAssets = true,

            MuzzleFlashPrefabName = WeaponVfxRuntimeAssets.MuzzleFlash02,
            MuzzleFlashScale = 1.25f,
            VanillaFlareScale = 0.85f,
            ShotNoiseRange = 36f,
            ShotNoiseLoudness = 0.95f,

            CreditsWorth = 220,
            ShopPrice = 380,
            ShopDescription =
                "Six-shot rotary 40mm grenade launcher. Rounds detonate on impact past 2.5 m or bounce safely onto a short fuse at point-blank range.",
            GrenadeLauncher = new GrenadeLauncherTuning(),
        };

        internal const string NetGunId = WeaponLandmarkCatalog.NetGunId;

        /// <summary>
        /// Pneumatic Net Gun. Single-shot, 4 Snare Cartridges in reserve, 24 m expanding capture
        /// net that pins normal monsters in place for ~7 s (slowed struggling animation) and slows
        /// players (holding movement breaks it; hands stay free) while snapping cleanly off
        /// massive/ethereal immune species.
        /// </summary>
        internal static readonly WeaponConfig NetGun = new WeaponConfig
        {
            Id = NetGunId,
            DisplayName = "Net Gun",
            Native = true,
            AmmoType = WeaponAmmoType.NetCartridges,
            FireMode = WeaponFireMode.NetProjectile,

            MagazineSize = 1,
            ReloadFillsMagazine = true,
            EmptyTriggerStartsReload = false,
            RequiresWorldBundle = true,
            ReloadSeconds = 1.6f,
            ReloadEmptySeconds = 1.6f,

            RoundsPerMinute = 45f,
            FireCycleSeconds = 0.45f,
            PelletCount = 1,
            SpreadDegrees = 0f,
            MaxRangeMeters = 24f,
            EnemyDamageClose = 0,
            EnemyDamageFar = 0,
            PlayerDamageClose = 0,
            PlayerDamageFar = 0,

            CrosshairFamily = WeaponCrosshairFamily.Projectile,
            RecoilBloomScale = 0f,
            SpreadIsCosmetic = false,

            RecoilPitchDegrees = 2.6f,
            RecoilYawDegrees = 0.5f,
            RecoilRecoverySpeed = 8f,
            RecoilCameraRecoverySpeed = 6f,
            RecoilPermanentClimbFraction = 0.10f,

            Weight = 1.16f,
            TwoHanded = true,
            TwoHandedAnimation = true,
            DefensiveWeapon = true,
            StartsWithSafetyOn = true,
            VerticalOffset = 0.135f,
            FloorYOffset = 270,
            RestingRotation = new Vector3(0f, 0f, 90f),
            ReuseVanillaShotgunItemAssets = true,

            MuzzleFlashPrefabName = string.Empty,
            MuzzleFlashScale = 0f,
            VanillaFlareScale = 0f,
            ShotNoiseRange = 20f,
            ShotNoiseLoudness = 0.65f,

            CreditsWorth = 110,
            ShopPrice = 220,
            ShopDescription =
                "Pneumatic capture launcher. Its heavy braided net pins most creatures in place and slows employees; massive and ethereal entities snap free.",
            NetGun = new NetGunTuning(),
        };

        internal const string RiotShieldId = WeaponLandmarkCatalog.RiotShieldId;

        /// <summary>
        /// Heavy ballistic Riot Shield. One-handed heavy defensive gear with crouch-tall coverage
        /// and transparent viewing window. Hold LMB to brace/extend forward (blocks narrow doorways
        /// and negates frontal melee &amp; all ranged projectiles with pushback); press Q to shove bash.
        /// </summary>
        internal static readonly WeaponConfig RiotShield = new WeaponConfig
        {
            Id = RiotShieldId,
            DisplayName = "Riot Shield",
            Native = true,
            AmmoType = WeaponAmmoType.None,
            FireMode = WeaponFireMode.RiotShield,

            MagazineSize = 1,
            CanReload = false,
            HidesMagazineHud = true,
            RequiresWorldBundle = true,

            PelletCount = 0,
            SpreadDegrees = 0f,
            MaxRangeMeters = 2.4f,
            EnemyDamageClose = 0,
            EnemyDamageFar = 0,
            PlayerDamageClose = 0,
            PlayerDamageFar = 0,

            CrosshairFamily = WeaponCrosshairFamily.Stream,
            RecoilBloomScale = 0f,
            SpreadIsCosmetic = false,

            Weight = 1.22f,
            TwoHanded = false,
            TwoHandedAnimation = false,
            DefensiveWeapon = true,
            StartsWithSafetyOn = false,
            VerticalOffset = 0.19f,
            FloorYOffset = 270,
            RestingRotation = new Vector3(90f, 0f, 0f),
            ReuseVanillaShotgunItemAssets = true,
            NativeVisualConfigIsDelta = true,

            MuzzleFlashPrefabName = string.Empty,
            MuzzleFlashScale = 0f,
            VanillaFlareScale = 0f,
            ShotNoiseRange = 14f,
            ShotNoiseLoudness = 0.5f,

            CreditsWorth = 140,
            ShopPrice = 260,
            ShopDescription =
                "Heavy ballistic shield with a clear polycarbonate viewport. Hold activate to brace and seal doorways against frontal attacks and ranged projectiles; press Q to shove.",
            ToolTips = new[]
            {
                "Brace shield : [{ActivateItem}] (Hold)",
                "Shove bash : [Q]",
            },
            RiotShield = new RiotShieldTuning(),
        };

        /// <summary>The cloned first generation. Registered by <see cref="WeaponRegistry"/>.</summary>
        internal static IEnumerable<WeaponConfig> All()
        {
            yield return FlameThrower;
        }

        /// <summary>Weapons registered from outside Better Armory (#595) through
        /// <c>ExternalWeapons.RegisterWeapon</c>, in registration order. Native only.</summary>
        private static readonly List<WeaponConfig> Externals = new List<WeaponConfig>();

        private static readonly WeaponConfig[] OwnNativeWeapons =
        {
            HeavyShotgun,
            Revolver, // migrated 2026-08-17 (#117)
            MX16A4, // M1911 scrapped 2026-07-29; the MX16A4 replaces it.
            Kar98K,
            X18,
            Rpg7, // #531
            Chainsaw, // #531
            FireAxe, // #675
            Extinguisher, // #675
            Crowbar, // #675
            Machete, // #675
            GrenadeLauncher,
            NetGun,
            RiotShield,
        };

        /// <summary>Better Armory's own native generation. Bound to Better Armory's cfg and built
        /// by <see cref="NativeWeaponRegistry"/>.</summary>
        internal static IEnumerable<WeaponConfig> OwnNative()
        {
            for (int i = 0; i < OwnNativeWeapons.Length; i++)
                yield return OwnNativeWeapons[i];
        }

        /// <summary>Reference membership in Better Armory's own native generation.</summary>
        internal static bool IsOwnNative(WeaponConfig config)
        {
            if (config == null)
                return false;

            for (int i = 0; i < OwnNativeWeapons.Length; i++)
            {
                if (ReferenceEquals(config, OwnNativeWeapons[i]))
                    return true;
            }

            return false;
        }

        /// <summary>The whole native generation, registered by <see cref="NativeWeaponRegistry"/>:
        /// <see cref="OwnNative"/>, then the external weapons in registration order (#595).</summary>
        internal static IEnumerable<WeaponConfig> AllNative()
        {
            for (int i = 0; i < OwnNativeWeapons.Length; i++)
                yield return OwnNativeWeapons[i];
            for (int i = 0; i < Externals.Count; i++)
                yield return Externals[i];
        }

        /// <summary>The weapons Better Armory binds to its own cfg: <see cref="All"/> and
        /// <see cref="OwnNative"/>. An external weapon binds when it registers (#595).</summary>
        internal static IEnumerable<WeaponConfig> AllOwned()
        {
            foreach (WeaponConfig config in All())
                yield return config;
            foreach (WeaponConfig config in OwnNative())
                yield return config;
        }

        /// <summary>Every registered weapon, independent of which implementation owns it, the
        /// external ones included.</summary>
        internal static IEnumerable<WeaponConfig> AllRegistered()
        {
            foreach (WeaponConfig config in All())
                yield return config;
            foreach (WeaponConfig config in AllNative())
                yield return config;
        }

        /// <summary>Resolve a config by its <see cref="WeaponConfig.Id"/> across both generations,
        /// the external weapons included. Returns the Heavy Shotgun as a safe fallback so a mis-set
        /// marker never produces a null config at runtime.</summary>
        internal static WeaponConfig ById(string id)
        {
            foreach (WeaponConfig config in All())
            {
                if (config.Id == id)
                    return config;
            }

            for (int i = 0; i < OwnNativeWeapons.Length; i++)
            {
                WeaponConfig config = OwnNativeWeapons[i];
                if (config.Id == id)
                    return config;
            }

            for (int i = 0; i < Externals.Count; i++)
            {
                WeaponConfig config = Externals[i];
                if (config.Id == id)
                    return config;
            }

            return HeavyShotgun;
        }

        /// <summary>Appends an external weapon's definition (#595), after Better Armory's own
        /// natives. False, and nothing added, for a null config, an empty id or an id already
        /// in the catalog.</summary>
        internal static bool AddExternal(WeaponConfig config)
        {
            if (config == null || string.IsNullOrEmpty(config.Id) || ById(config.Id).Id == config.Id)
                return false;

            Externals.Add(config);
            return true;
        }

        /// <summary>True when <paramref name="id"/> belongs to an externally registered weapon.</summary>
        internal static bool IsExternal(string id)
        {
            if (string.IsNullOrEmpty(id))
                return false;

            for (int i = 0; i < Externals.Count; i++)
            {
                if (Externals[i].Id == id)
                    return true;
            }

            return false;
        }
    }
}
