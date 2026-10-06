using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Persistent ammo families (spec §2). Shared across weapons: a magazine on the weapon
    /// (loaded count) plus a per-player reserve (P2) both key off this. For the P1 slice only
    /// <see cref="ShotgunShells"/> is exercised; the rest are declared so configs and the reserve
    /// model are stable when the remaining five weapons land (P3).
    /// </summary>
    /// <summary>
    /// The five ammo families (#148). Lawson, 2026-08-04: <i>"real firearms should all use small
    /// calliber rounds, or large calliber rounds, or shotgun shells, additionally the flamethrower
    /// will have its own fuel type, and the grenade launcher will use grenades as ammo."</i>
    ///
    /// <b>Five, and adding a sixth needs a verdict.</b> This was seven families for five slots until
    /// the consolidation: <c>PistolRounds</c> was the revolver's and <c>SmallCaliberRounds</c> was
    /// the M1911's (#92), kept alive after that weapon was scrapped so persisted reserves stayed
    /// valid, then adopted by the X18 — two families for weapons that belong on one tier.
    /// <c>Bolts</c> went with the crossbow, removed in #150. Both are gone from the enum but NOT
    /// from <see cref="AmmoReserveData"/>, which still reads their JSON so existing saves migrate
    /// rather than silently losing a balance.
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
        /// The MX16A4 and Kar98K family. The enum and legacy config section retain their
        /// Heavy Caliber Rounds identity; player-facing labels use Rifle Rounds (#493).
        /// </summary>
        HeavyCaliberRounds,
    }

    /// <summary>
    /// How a weapon delivers a shot. P1 Heavy Shotgun is <see cref="HitscanPellets"/> and, because
    /// it clones the vanilla <c>ShotgunItem</c>, actually fires through LC's proven hitscan path —
    /// the other modes are placeholders that non-shotgun weapons (P3) will implement on their own
    /// hosts (flamethrower stream, grenade arc). Kept here so a weapon is fully described by config.
    /// </summary>
    internal enum WeaponFireMode
    {
        HitscanPellets,
        HitscanSingle,
        FullAutoHitscan,
        ContinuousStream,
        LobbedProjectile,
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

        // --- Recoil (owner-local camera kick applied on fire; see WeaponRecoil). ---
        /// <summary>Upward pitch kick per shot, degrees.</summary>
        public float RecoilPitchDegrees = 3.2f;
        /// <summary>Random horizontal yaw kick per shot, degrees (±).</summary>
        public float RecoilYawDegrees = 0.9f;
        /// <summary>How fast the kick recenters, higher = snappier recovery.</summary>
        public float RecoilRecoverySpeed = 8f;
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
        /// own force at its own distance, so a point-blank Heavy Shotgun landing all ten pellets
        /// delivers 10 force and comfortably overkills a 5 HP Bracken.</summary>
        public int EnemyDamageClose = 1;
        public int EnemyDamageFar = 1;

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

        /// <summary>How much of the live recoil residual (the spring the driver still owes back)
        /// counts as cone. Recoil NEVER offsets the reticle — the driver writes real look state, so
        /// bullets already go to screen centre and an offset reticle would be a lie. It only blooms.</summary>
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

        /// <summary>Scrap/credit worth of the item when it spawns as loot (distribution, P6).</summary>
        public int CreditsWorth = 90;

        /// <summary>
        /// Body text of this weapon's terminal store INFO node (#269), used only when the weapon is
        /// made purchasable. Written as flavour first and then the two or three numbers a buyer
        /// actually decides on, in the register the vanilla store uses. Deliberately does NOT quote
        /// damage or magazine figures that the config can change underneath it — a store blurb that
        /// contradicts a retuned weapon is worse than one that stays general.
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

        /// <summary>Feeds <c>Item.isDefensiveWeapon</c>, which is what raises the player's threat
        /// level to nearby enemies (<c>PlayerControllerB.IVisibleThreat.GetThreatLevel</c> adds 2).
        /// Nothing about the crosshair depends on it.</summary>
        public bool DefensiveWeapon = true;

        /// <summary>Whether the weapon starts with the safety engaged when it spawns.</summary>
        public bool StartsWithSafetyOn = true;

        /// <summary>
        /// Preserve an existing item's presentation contract while moving its behavior onto the
        /// native base. Defaults describe the from-scratch native generation; migrated weapons
        /// override only the values their former <c>Item</c> asset supplied.
        /// </summary>
        public bool CanBeGrabbedBeforeGameStart = true;
        public bool ConductiveMetal = true;
        public bool IsScrap;
        public string GrabAnimation = string.Empty;
        public float GrabAnimationTime = 0.3f;
        public float VerticalOffset = 0.06f;
        public int FloorYOffset;
        public Vector3 RestingRotation = Vector3.zero;
        public Vector3 HeldRotationOffset = Vector3.zero;
        public Vector3 HeldPositionOffset = Vector3.zero;
        public bool MeshOffset;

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
        /// native mount instead of absolute replacements. Required when a migrated clone already
        /// shipped Pos=0, Rot=0, Scale=1 as its accepted adjustment values.</summary>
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
        /// <see cref="ReloadEndSeconds"/>. Zero (the default, and every weapon but the Heavy
        /// Shotgun) plays the closing cue on the last round's beat, which is where a bolt closes or
        /// a cylinder swings shut. A pump shotgun's closing action is not on that beat: the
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

        /// <summary>Noise range and loudness broadcast to enemies on each shot. Vanilla's shotgun
        /// uses noise id 1840 through <c>RoundManager.PlayRandomClip</c>; a native weapon calls
        /// <c>PlayAudibleNoise</c> itself so cadence and range are config-driven.</summary>
        public float ShotNoiseRange = 26f;
        public float ShotNoiseLoudness = 0.85f;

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
            // The SPLIT IS MEASURED (2026-09-05), from the accepted bake's own curves
            // (Y4NGZ_IKT_HeavyShotgun_Reload_Prop.anim `slug` / `pump`, 30 fps), and the bundle is
            // now sliced and re-composed on the same frames (Y4NGZHeavyShotgunAnimationBundleBuilder,
            // ReloadN = start + N x loop + end):
            //   shell cycle  = frames 14-40 = 26 frames = 0.866667 s   -> ReloadPerRoundSeconds
            //   shell home   = frame 24 = 0.800 s; the slug-in clip's transient sits 0.15 s into
            //                  the file, so the cue (and the commit it announces, #356) fires at
            //                  0.650 s                                   -> ReloadStartSeconds
            //   end          = 3.166667 - 0.650 - 0.866667                -> ReloadEndSeconds
            //   rack         = pump rearward frames 75-77 (hits the stop at 2.567 s), forward
            //                  frames 82-86; the racking clip's first clack peaks 0.20 s in, so
            //                  the cue starts at 2.367 s on a one-shell take = last beat
            //                  (0.650 + 0.866667) + 0.85                   -> ReloadEndCueDelaySeconds
            // Every later shell adds one 0.866667 s cycle to all four marks. Re-measured 2026-09-28
            // (#473) on the shipped Reload1..4 prop composites: the pump stops at
            // start + N x loop + 1.233333 s in all four, the racking clip's rear clack is 0.20 s in,
            // and the six-weapon recording's rack landed on that schedule to within 0.03 s, so
            // 0.85 stands. The support hand's IK target racks on the same frames (75-77).
            ReloadStartSeconds = 0.65f,
            ReloadPerRoundSeconds = 0.866667f,
            ReloadEndSeconds = 1.65f,
            ReloadEndCueDelaySeconds = 0.85f,
            // Left at zero deliberately, same reason as the Revolver: an empty tube is the COMMON
            // reload here, and a non-zero value would route it down the base's single-motion empty
            // branch and commit all four shells at once with one shell sound.
            ReloadEmptySeconds = 0f,
            RecoilPitchDegrees = 4.4f,   // heavier kick than a stock shotgun
            RecoilYawDegrees = 1.1f,
            RecoilRecoverySpeed = 7f,
            RecoilPermanentClimbFraction = 0.2f,
            PelletCount = 10,
            SpreadDegrees = 11f,
            MaxRangeMeters = 30f,       // vanilla ShotgunItem ray distance
            // PER PELLET (#286). Ten pellets that all connect at point blank deliver 10 force, which
            // is what a shotgun in someone's face should do to a 5 HP Bracken; a single stray pellet
            // at the edge of the pattern is worth 1, the same as a shovel. That spread of outcomes
            // across one trigger pull is the whole reason the per-shot dedupe had to go.
            EnemyDamageClose = 1,
            EnemyDamageFar = 1,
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

            // Preserve the accepted clone's Item contract. Values are extracted from the vanilla
            // Shotgun asset/prefab the old registry cloned; only behavior moves to the native base.
            Weight = 1.15f,
            TwoHanded = false,
            TwoHandedAnimation = true,
            DefensiveWeapon = true,
            StartsWithSafetyOn = false,
            CanBeGrabbedBeforeGameStart = false,
            ConductiveMetal = false,
            IsScrap = true,
            GrabAnimation = "HoldShotgun",
            GrabAnimationTime = 0f,
            VerticalOffset = 0.12f,
            FloorYOffset = 90,
            RestingRotation = new Vector3(180f, 0f, -90f),
            HeldRotationOffset = new Vector3(-90.89f, -1.5f, 0f),
            HeldPositionOffset = new Vector3(0f, 0.39f, 0f),
            MeshOffset = true,
            ReuseVanillaShotgunItemAssets = true,
            PreserveLegacyNetworkHash = true,
            NativeVisualConfigIsDelta = true,

            MuzzleFlashPrefabName = WeaponVfxRuntimeAssets.MuzzleFlash03,
            MuzzleFlashScale = 1f,
            ShotNoiseRange = 30f,
            ShotNoiseLoudness = 1f,

            CreditsWorth = 110,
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
            MagazineSize = 5,
            ReloadFillsMagazine = true, // the authored reload ejects + loads every chamber
            FireCooldownSeconds = 0.7f, // extracted vanilla ShotgunItem prefab useCooldown
            // Y4NGZ_IKT_Revolver_Fire is 0.5000 s (bake profile Fire 0.000-0.500, read back out of
            // the shipped bundle). Shorter than the 0.7 s cooldown, so the cooldown still governs
            // and #355's gate changes nothing here — recorded so the relation stays visible if
            // either number is ever retuned.
            FireCycleSeconds = 0.5f,

            // STAGED, FIVE CHAMBERS (Lawson, 2026-08-16). The clone reloaded on vanilla's
            // coroutine — 0.3 + 0.95 + 0.95 + 0.45 = 2.65 s with all five chambers committed at
            // 2.20 s — while the authored arms take ran on for another 5.85 s. The staged path
            // finally makes the three agree, and gives revolver_reload_round_in.ogg the per-round
            // hook WeaponSoundRegistry recorded it never had.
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
            //   end       8.5 - 1.553333 - 5 x 0.766667                -> ReloadEndSeconds
            //   close cue 6.333333 - 0.14 - (1.553333 + 5 x 0.766667)  -> ReloadEndCueDelaySeconds
            //   open cue  0.5 - 0.16                                   -> ReloadStartCueDelaySeconds
            // It replaces #354's 1.10 + 5 x 1.00 + 2.40, which was reasoned from the reported
            // lateness and put the first chamber 0.45 s ahead of its round and the close 0.90 s
            // ahead of the crane. The five-chamber semantics stay: these marks describe the full
            // take, which is the only one the Revolver has (no Reload{N} composites). A reload of N
            // < 5 rounds therefore cues and commits on the first N rounds of the take, and its
            // close cue and its end come (5 - N) x 0.766667 s before the take's; and the take seats
            // a sixth round the five-round cylinder never announces.
            //
            // ReloadEmptySeconds is deliberately left at zero. An empty cylinder is the COMMON
            // case on a five-shot revolver, and a non-zero value would route it down the base's
            // single-commit empty branch — one loop clip, all five rounds at once. Zero keeps the
            // per-round loop running for the empty reload too.
            ReloadSeconds = 8.5f, // non-staged fallback only; HasStagedReload wins
            ReloadStartSeconds = 1.553333f,
            ReloadPerRoundSeconds = 0.766667f,
            ReloadEndSeconds = 3.113333f, // 1.553333 + 5 x 0.766667 + 3.113333 = 8.50, the take
            ReloadStartCueDelaySeconds = 0.34f,
            ReloadEndCueDelaySeconds = 0.806667f,

            RecoilPitchDegrees = 3.0f,
            RecoilYawDegrees = 0.7f,
            RecoilRecoverySpeed = 9f,
            // Authored explicitly 2026-08-22 (#284) at the field default it was silently inheriting,
            // so the revolver's climb is a stated value like every other weapon's rather than an
            // omission. 0.2 is also the right number on its own terms: it sits below the rifle's
            // 0.25 and the bolt-action's 0.35 and level with the X18's 0.20, which is where a
            // five-shot handgun belongs. Y4NGZ, NOT YET DETERMINED.
            RecoilPermanentClimbFraction = 0.2f,
            PelletCount = 1,
            SpreadDegrees = 2f,        // #113 open decision: Lawson to confirm 2.0 -> 1.2
            MaxRangeMeters = 60f,      // was dead data on the clone; live from this build on
            // Two force per round, flat: three rounds kill a 5 HP Bracken, two a 3 HP Hoarding Bug.
            // The heaviest per-round figure in the small-calibre tier, which is what a five-shot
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

            // Preserve the accepted clone's Item contract. The clone's Item was
            // Object.Instantiate(vanillaShotgun) — a full copy — so these are the same values the
            // Heavy Shotgun's block extracted from that same asset, and transferring them is what
            // keeps the migration a behaviour change rather than a presentation change. Anything
            // this weapon should differ on because it is a pistol and not a shotgun (weight, the
            // two-handed body animation, the HoldShotgun grab) is a deliberate tuning change to
            // raise on its own issue, NOT a migration default.
            Weight = 1.15f,
            TwoHanded = false,
            TwoHandedAnimation = true,
            DefensiveWeapon = true,
            StartsWithSafetyOn = false,
            CanBeGrabbedBeforeGameStart = false,
            ConductiveMetal = false,
            IsScrap = true,
            GrabAnimation = "HoldShotgun",
            GrabAnimationTime = 0f,
            VerticalOffset = 0.12f,
            FloorYOffset = 90,
            RestingRotation = new Vector3(180f, 0f, -90f),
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

            // A revolver is a pistol; the X18 ships this exact pair (Lawson, 2026-08-17). The
            // unset default would have inherited rifle-sized MuzzleFlash01 at 1.0.
            MuzzleFlashPrefabName = WeaponVfxRuntimeAssets.MuzzleFlash01,
            MuzzleFlashScale = 0.65f,
            // The native base calls PlayAudibleNoise itself instead of riding vanilla's
            // RoundManager.PlayRandomClip. Authored at the config defaults, between the X18's
            // 24/0.8 and the Heavy Shotgun's 30/1.0. Y4NGZ, NOT YET DETERMINED.
            ShotNoiseRange = 26f,
            ShotNoiseLoudness = 0.85f,

            CreditsWorth = 80,
            ShopDescription =
                "A cylinder, no magazine, nothing to jam. Deliberate work at short range; the " +
                "reload is slow enough that you will want cover for it.",
        };

        internal const string FlameThrowerId = "flame_thrower";

        internal static readonly WeaponConfig FlameThrower = new WeaponConfig
        {
            Id = FlameThrowerId,
            DisplayName = "Flame Thrower",
            AmmoType = WeaponAmmoType.Fuel,
            FireMode = WeaponFireMode.ContinuousStream,
            MagazineSize = 100,
            ReloadFillsMagazine = true,
            RecoilPitchDegrees = 0f,
            RecoilYawDegrees = 0f,
            RecoilRecoverySpeed = 0f,
            PelletCount = 0,
            SpreadDegrees = 0f,
            FireCooldownSeconds = 0f,
            // INERT on this weapon, and authored anyway so the field is stated rather than inherited.
            // The flame thrower never enters Y4NGZWeaponBallistics: FlamethrowerStreamDriver resolves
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
            // changes how the shipped flame thrower carries; it only makes those values reachable.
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
            ShopDescription =
                "Sprays burning fuel in a short cone and leaves the floor alight behind it. Runs " +
                "off fuel tanks, not rounds. Mind the tank on your back.",
        };

        // The Crossbow was removed on 2026-08-04 by Lawson's verdict (#150): it fires none of the
        // five ammo families, so it was cut rather than retargeted. Its bolt family went with it.
        // Precedent for the removal shape: the M1911, scrapped 2026-07-29 (commit 1c9e6af).

        // The Grenade Launcher was UNREGISTERED on 2026-08-22 (#283) pending a rebalance — a
        // deliberately different shape from the Crossbow/M1911 removals above, which deleted their
        // configs outright. Nothing here is scrapped: the config, the projectile, the bundles, the
        // FP profile and the visuals all stay, and the weapon is absent from the shipped set only
        // because <see cref="All"/> no longer yields it. It does not spawn, does not list in the
        // terminal, and binds no config section, because every one of those surfaces iterates the
        // catalog. Re-enabling it is one `yield return` in All().
        internal const string GrenadeLauncherId = "grenade_launcher";

        internal static readonly WeaponConfig GrenadeLauncher = new WeaponConfig
        {
            Id = GrenadeLauncherId,
            DisplayName = "Grenade Launcher",
            AmmoType = WeaponAmmoType.Grenades,
            FireMode = WeaponFireMode.LobbedProjectile,
            MagazineSize = 6,
            ReloadFillsMagazine = true,
            RecoilPitchDegrees = 4.0f,
            RecoilYawDegrees = 0.6f,
            RecoilRecoverySpeed = 7f,
            PelletCount = 1,
            SpreadDegrees = 0f,
            FireCooldownSeconds = 0.45f,
            // INERT on this weapon (and it is unregistered besides): a lobbed grenade resolves
            // through GrenadeLauncherProjectile's explosion, which reaches neither ballistics curve.
            EnemyDamageClose = 1,
            EnemyDamageFar = 1,
            PlayerDamageClose = 60,
            PlayerDamageFar = 45,

            // A lobbed grenade has no cone to represent, so the reticle is a fixed aim mark. Left
            // cosmetic-flagged for consistency with the rest of the cloned generation even though a
            // zero cone cannot lie about its size.
            CrosshairFamily = WeaponCrosshairFamily.Projectile,
            RecoilBloomScale = 0f, // a zero cone must not acquire one from the previous weapon's kick
            SpreadIsCosmetic = true,

            CreditsWorth = 130,
            ShopDescription =
                "A break-open launcher that lobs the same grenades you would otherwise throw. " +
                "Explosives do not check whose side you are on.",
        };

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
            // look state (cameraUp + body yaw, see WeaponRecoil). Each shot snaps the view up
            // 2.4 deg; recovery springs back 75% of it and 25% stays as true muzzle climb the
            // player pulls down against (~0.6 deg/shot, ~3 deg over a 5-round burst, ~18 deg
            // over a full 30-round dump). Magnitudes NOT YET DETERMINED — first live pass on
            // the reworked mechanism.
            RecoilPitchDegrees = 2.4f,
            RecoilYawDegrees = 0.7f,
            RecoilRecoverySpeed = 6.5f,
            RecoilPermanentClimbFraction = 0.25f,

            Weight = 1.16f,             // Y4NGZ, NOT YET DETERMINED (a rifle carries heavier)
            // It IS a two-handed rifle. Runtime behavior checked before shipping: the vanilla
            // shotgun (and the cloned Heavy Shotgun with it) ships twoHanded=true +
            // twoHandedAnimation=true through this same Item field pair and the FP path drives it
            // in game, so this is the proven configuration for a long gun, not a novel switch.
            TwoHanded = true,
            TwoHandedAnimation = true,
            DefensiveWeapon = true,
            StartsWithSafetyOn = true,
            // #284. Not for the icon — mx16a4.png is authored and the copy is null-guarded — but for
            // the throw and clink Foley a from-scratch Item has none of. Grab, pocket and drop, which
            // PlayerControllerB's slot-switch paths play without a null check, come from
            // WeaponSoundRegistry's pool instead (#473), independent of the vanilla shotgun.
            ReuseVanillaShotgunItemAssets = true,
            MuzzleFlashPrefabName = WeaponVfxRuntimeAssets.MuzzleFlash01,
            MuzzleFlashScale = 1f,
            ShotNoiseRange = 30f,       // Y4NGZ, NOT YET DETERMINED
            ShotNoiseLoudness = 0.9f,

            CreditsWorth = 140,         // Y4NGZ, NOT YET DETERMINED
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
            RoundsPerMinute = 200f,     // authored: Kar98k_Settings.asset fireRate: 200
            // The bolt cycle, measured off the source FBX: A_W_Kar98K_Firing.FBX carries two
            // PlayWeaponSound events, open at 0.000000 s and close at 0.329133 s (normalized
            // 0.21942168 of the 1.5 s take). 200 RPM reopens the trigger at 0.300 s — 29 ms BEFORE
            // the bolt-close Foley plays — so at max cadence the mechanical clips used to overlap
            // themselves. Same number as the second FireMechanicalClipDelaySeconds entry in
            // WeaponModelRuntimeAssets, which Y4NGZWeaponBase also folds in at runtime; authored
            // here as well so the gate survives the bundle failing to load.
            FireCycleSeconds = 0.329133f,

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
            // Two force per round, flat — level with the revolver, at a fifth of the MX16A4's rate
            // of fire and with the tightest cone in the set. A 5 HP Bracken is three bolt cycles,
            // about a second of standing still. Y4NGZ, NOT YET DETERMINED.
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
            // Bolt-action at 200 RPM: the follow-up shot is meaningfully worse, and there is no
            // third shot fast enough to matter. Y4NGZ, NOT YET DETERMINED.
            ShotBloomPerShotDegrees = 0.5f,
            ShotBloomMaxDegrees = 1.0f,

            RecoilPitchDegrees = 6.0f,  // Y4NGZ, NOT YET DETERMINED
            RecoilYawDegrees = 1.0f,
            RecoilRecoverySpeed = 5.5f,
            RecoilPermanentClimbFraction = 0.35f,
            Weight = 1.20f,             // Y4NGZ, NOT YET DETERMINED
            TwoHanded = true,
            TwoHandedAnimation = true,
            DefensiveWeapon = true,
            StartsWithSafetyOn = true,
            // #284, same reason as the MX16A4's: vanilla throw/clink Foley for an Item that has
            // none, with the authored kar98k.png icon preserved by the null guard.
            ReuseVanillaShotgunItemAssets = true,

            // RVFX 03 is the largest smoke-bearing rifle burst in the shipped three-effect set.
            // The Kar source pack has no muzzle VFX of its own, so this is an explicit high-power
            // bolt-action choice rather than the old arbitrary native-weapon default (01).
            MuzzleFlashPrefabName = WeaponVfxRuntimeAssets.MuzzleFlash03,
            MuzzleFlashScale = 1f,
            ShotNoiseRange = 38f,       // Y4NGZ, NOT YET DETERMINED
            ShotNoiseLoudness = 1.0f,
            CreditsWorth = 165,         // Y4NGZ, NOT YET DETERMINED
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
            // One force per round, flat: the sidearm floor, level with a shovel per hit but fed by a
            // 17-round magazine at 900 RPM. It is the weapon you fall back to, not the one you pick.
            // Y4NGZ, NOT YET DETERMINED.
            EnemyDamageClose = 1,
            EnemyDamageFar = 1,
            PlayerDamageClose = 22,     // unchanged effective friendly fire (was DamageClose)
            PlayerDamageFar = 12,

            CrosshairFamily = WeaponCrosshairFamily.Pistol,
            MoveBloomMaxDegrees = 0.65f,
            SprintBloomDegrees = 0.5f,
            AirborneBloomDegrees = 1.1f,
            CrouchSpreadMultiplier = 0.65f,
            ShotBloomPerShotDegrees = 0.28f,
            ShotBloomMaxDegrees = 2.4f,

            RecoilPitchDegrees = 1.35f,
            RecoilYawDegrees = 0.45f,
            RecoilRecoverySpeed = 8.5f,
            RecoilPermanentClimbFraction = 0.20f,

            Weight = 1.06f,
            TwoHanded = false,
            TwoHandedAnimation = false,
            DefensiveWeapon = true,
            StartsWithSafetyOn = true,
            // #284, same reason as the MX16A4's: vanilla throw/clink Foley for an Item that has
            // none, with the authored x18.png icon preserved by the null guard.
            ReuseVanillaShotgunItemAssets = true,
            MuzzleFlashPrefabName = WeaponVfxRuntimeAssets.MuzzleFlash01,
            MuzzleFlashScale = 0.65f,
            ShotNoiseRange = 24f,
            ShotNoiseLoudness = 0.8f,

            CreditsWorth = 95,
            ShopDescription =
                "Semi-automatic sidearm on small calibre. One shot per click, a deep magazine, " +
                "and light enough to keep a hand free for the ladder.",
        };

        /// <summary>The cloned first generation. Registered by <see cref="WeaponRegistry"/>.</summary>
        internal static IEnumerable<WeaponConfig> All()
        {
            // The Revolver left here on 2026-08-17 (#117), the Heavy Shotgun on 2026-08-05.
            yield return FlameThrower;
            // The Crossbow was removed here on 2026-08-04 (#150).
            // The Grenade Launcher left the registered set on 2026-08-22 (#283) — see the config
            // above. Restoring one line here is the whole re-enable.
        }

        /// <summary>The native generation. Registered by <see cref="NativeWeaponRegistry"/>.</summary>
        internal static IEnumerable<WeaponConfig> AllNative()
        {
            yield return HeavyShotgun;
            yield return Revolver; // migrated 2026-08-17 (#117)
            yield return MX16A4; // M1911 scrapped 2026-07-29; the MX16A4 replaces it.
            yield return Kar98K;
            yield return X18;
        }

        /// <summary>Every registered weapon, independent of which implementation owns it.</summary>
        internal static IEnumerable<WeaponConfig> AllRegistered()
        {
            foreach (WeaponConfig config in All())
                yield return config;
            foreach (WeaponConfig config in AllNative())
                yield return config;
        }

        /// <summary>Resolve a config by its <see cref="WeaponConfig.Id"/> across both generations.
        /// Returns the Heavy Shotgun as a safe fallback so a mis-set marker never produces a null
        /// config at runtime.</summary>
        internal static WeaponConfig ById(string id)
        {
            foreach (WeaponConfig config in All())
            {
                if (config.Id == id)
                    return config;
            }

            foreach (WeaponConfig config in AllNative())
            {
                if (config.Id == id)
                    return config;
            }

            return HeavyShotgun;
        }
    }
}
