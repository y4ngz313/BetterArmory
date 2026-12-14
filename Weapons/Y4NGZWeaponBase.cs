using System.Collections;
using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using Y4NGZUpgrades.HUD;
using Y4NGZUpgrades.Interactive.Feedback;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The native Y4NGZ weapon item (#91). A first-class <see cref="GrabbableObject"/> that owns its
    /// own magazine, cadence, ballistics, reload and safety, instead of a clone of the vanilla
    /// <c>ShotgunItem</c> with its behaviour patched out from the outside.
    ///
    /// <b>Hard constraint inherited from the replication gate.</b> This type declares
    /// <b>no <c>NetworkVariable</c> and no <c>[ServerRpc]</c>/<c>[ClientRpc]</c></b>. Those are the
    /// two constructs Unity's IL post-processor has to weave, and it never runs on a BepInEx plugin
    /// assembly. Everything inherited from <c>GrabbableObject</c> was already weaved inside the game
    /// assembly and works normally — which is why <c>GrabServerRpc</c>, <c>ActivateItemRpc</c> and
    /// friends still function through the <c>Item</c> sync flags. Anything this class adds on top
    /// goes through <see cref="Y4NGZWeaponNet"/> named messages.
    ///
    /// Round 2 of the spike PROVED IN GAME that plain fields do not replicate: the host ticked a
    /// counter and the client held the stale value for 23 seconds. So <see cref="Magazine"/>,
    /// <see cref="SafetyOn"/> and reload state are all published explicitly on every transition.
    ///
    /// <b>First-person animation.</b> This type implements <see cref="IY4NGZFpWeapon"/>, which is all
    /// <see cref="WeaponFirstPersonAnimation"/> needs to drive it through the same
    /// <c>LCInteractionAnimationAPI</c> session the cloned generation uses. It owns no clips and no
    /// bundle of its own — those are gate 5, still unauthored for the M1911.
    /// </summary>
    internal class Y4NGZWeaponBase : GrabbableObject, IY4NGZFpWeapon
    {
        /// <summary>
        /// A plain serializable string, on purpose: <c>Object.Instantiate</c> copies it onto every
        /// spawned network instance, whereas a <see cref="WeaponConfig"/> reference would not
        /// survive. The config is resolved from <see cref="WeaponCatalog"/> at runtime. Same trick
        /// the cloned generation uses in <see cref="Y4NGZWeaponItem"/>. Always assigned by
        /// <see cref="NativeWeaponRegistry.BuildPrefab"/>; the empty default only exists so a
        /// mis-built component resolves to the catalog's safe fallback instead of a stale weapon.
        /// </summary>
        public string ConfigId = string.Empty;

        /// <summary>Rounds currently in the magazine. Authoritative on the owner; corrected on
        /// everyone else by <see cref="Y4NGZWeaponNet"/> state messages.</summary>
        public int Magazine;

        /// <summary>True while the weapon will not fire. Toggled with the left interact key.</summary>
        public bool SafetyOn = true;

        // Audio, assigned by NativeWeaponRegistry. All optional: the M1911's fire and safety clips
        // do not exist yet (the FPSAnimationPack ships reload SFX only), and a weapon with no clip
        // must still fire, still make noise, and still be heard by enemies. Every playback path
        // below null-checks rather than assuming a bundle landed.
        public AudioClip FireClip;
        public AudioClip DryFireClip;
        public AudioClip ReloadStartClip;
        public AudioClip ReloadFinishClip;
        public AudioClip SafetyOnClip;
        public AudioClip SafetyOffClip;

        /// <summary>
        /// Authored fire variations, when the weapon has them. Takes precedence over
        /// <see cref="FireClip"/>, which stays as the single-clip path every weapon still using the
        /// vanilla shotgun fallback runs on. Cycled rather than randomised so a burst never repeats
        /// the same sample twice in a row, which is what makes a short loop audible as a loop; a
        /// weapon with no burst may opt into a random pick (<see cref="WeaponConfig.RandomizeFireClips"/>).
        /// </summary>
        public AudioClip[] FireClips;
        /// <summary>False for migrated loose clips whose accepted mix was already at unity gain;
        /// bundled native packs keep the authored-gain correction.</summary>
        public bool ApplyAuthoredGainToFireClips = true;


        /// <summary>
        /// Authored moving-action sounds layered over each shot (for example a bolt opening and
        /// closing). The delay array is measured from the source animation events and stays
        /// index-aligned with this one. Null entries are supported so one missing addressable does
        /// not shift every later event onto the wrong beat.
        /// </summary>
        public AudioClip[] FireMechanicalClips;
        public float[] FireMechanicalClipDelaySeconds;
        /// <summary>The mechanical counterpart of <see cref="ApplyAuthoredGainToFireClips"/>: false
        /// when the clips are the loose unity-gain mix (the Heavy Shotgun's pump, #473), true for
        /// the quieter bundled FPSAnimationPack samples (the Kar98K's bolt).</summary>
        public bool ApplyAuthoredGainToFireMechanicalClips = true;
        /// <summary>One additive cue after each shot (#680 D14): the Kar98K's bolt settle, from the
        /// loose route only. Never a mechanical slot and never part of the fire gate; played at
        /// unity gain on a tracked voice, so a refire cancels it before it is due and fades it once
        /// it plays. Null on every other weapon.</summary>
        public AudioClip FireFollowThroughClip;
        public float FireFollowThroughDelaySeconds;

        /// <summary>
        /// Full reload sequences, chosen by whether the slide was locked back. These are complete
        /// 2.5-2.8 s takes rather than start/finish beats, so exactly one plays per reload and
        /// <see cref="ReloadFinishClip"/> stays unused when they are present.
        /// </summary>
        public AudioClip ReloadTacClip;
        public AudioClip ReloadEmptyClip;
        public AudioClip ReloadStageStartClip;
        public AudioClip ReloadStageLoopClip;
        public AudioClip ReloadStageEndClip;
        public AudioClip ReloadSpinClip;
        /// <summary>The Revolver's ejector-rod push (#680): one staged cue between the crane opening
        /// and the first round, at <see cref="WeaponConfig.ReloadEjectCueSeconds"/>. Loose-only like
        /// <see cref="ReloadSpinClip"/>; null on every other weapon.</summary>
        public AudioClip ReloadEjectClip;
        /// <summary>The staged-reload counterpart of <see cref="ApplyAuthoredGainToFireClips"/>, and
        /// false for exactly the same weapons. The stage slots are filled from either route — the
        /// Kar98K's from its bundle, the Heavy Shotgun's and Revolver's from the loose .ogg set — so
        /// the gain correction cannot be decided from the slot alone. Without this the loose reload
        /// cues took the 1.6x correction their own fire clips are exempt from, which put the Heavy
        /// Shotgun's slug-in and rack ABOVE the gunshot they bracket (#356).</summary>
        public bool ApplyAuthoredGainToReloadClips = true;

        private int _fireClipCursor;

        /// <summary>Which muzzle flash from the weapon VFX bundle this weapon uses. A plain string
        /// for the same reason as <see cref="ConfigId"/> — it survives Object.Instantiate onto every
        /// spawned network instance.</summary>
        public string MuzzleFlashPrefabName = WeaponVfxRuntimeAssets.MuzzleFlash01;

        /// <summary>Per-weapon size multiplier on the authored muzzle flash; there is no global tuning value (#820).</summary>
        public float MuzzleFlashScale = 1f;

        public bool IsReloading { get; private set; }

        /// <summary>
        /// Owner-local: this client's own <see cref="ReloadRoutine"/> is still running. The
        /// authority for owner-side input gating (#355), because <see cref="IsReloading"/> alone
        /// cannot carry it — <see cref="ApplyShot"/> clears that flag unconditionally, which is
        /// exactly right for a remote client (it never ran the routine, and its copy is set by
        /// <see cref="OnRemoteReload"/>) but leaves the owner's flag false while the coroutine is
        /// still committing rounds. Reading the coroutine handle instead is immune to that clear
        /// and never set on a non-owner, so the replicated application path is untouched.
        /// </summary>
        private bool ReloadInFlight => _reloadRoutine != null;

        internal EnemyAI HeldByEnemy { get; private set; }

        private WeaponConfig _config;
        private ExternalWeapon _externalWeapon;
        private bool _externalWeaponResolved;
        /// <summary>Owner-local: the earliest <c>Time.time</c> at which a trigger press is accepted.
        /// Since #355 it carries both terms — the authored cadence and the post-shot mechanical
        /// cycle — because they answer the same question and keeping them in one field is what stops
        /// a caller from testing one and charging the other. #79 added a third writer of the same
        /// window — the rack owed by an interrupted reload. Written only through
        /// <see cref="HoldFireGate"/>.</summary>
        private float _nextFireTime;
        /// <summary>Owner-local: the use button is held on a <see cref="WeaponFireMode.FullAutoHitscan"/>
        /// weapon. Never set for other fire modes, so semi-auto behavior is untouched.</summary>
        private bool _triggerHeld;
        private uint _nextShotId = 1u;
        private uint _lastAppliedShotId;
        private Coroutine _reloadRoutine;
        private Coroutine _reloadAudioRoutine;
        /// <summary>Owner-local: the staged commit loop has drawn every shell it is going to, so the
        /// only thing <see cref="ReloadRoutine"/> still owes is its trailing
        /// <see cref="WeaponConfig.ReloadEndSeconds"/>. <see cref="TryInterruptReload"/> reads this
        /// to refuse an interrupt that could no longer save a shell. Set once per reload by the
        /// staged branch, cleared by <see cref="ReloadRoutine"/>'s first frame and by
        /// <see cref="StopReload"/>.</summary>
        private bool _reloadCommitsDone;
        /// <summary>Owner-local: rounds the current reload has committed into <see cref="Magazine"/>.
        /// Reset when <see cref="BeginReload"/> starts one. Lets a server correction that lands
        /// mid-reload rebase the count instead of erasing those rounds (#475 M13).</summary>
        private int _reloadCommittedRounds;
        /// <summary>Owner-local: rounds the current dump-all reload (#680 D11,
        /// <see cref="DumpsUnspent"/>) took out of <see cref="Magazine"/> and
        /// returned to the reserve before loading. Set by <see cref="BeginReload"/>, cleared when the
        /// reload ends or <see cref="StopReload"/> cancels it; a cancel leaves those rounds in the
        /// reserve, so nothing is undone. Lets <see cref="OnRemoteState"/> rebase a mid-reload server
        /// correction against what this owner actually ejected.</summary>
        private int _reloadEjectedRounds;
        /// <summary>Owner-local: whether the current reload dumps (<see cref="DumpsUnspent"/>), fixed
        /// at <see cref="BeginReload"/> so a storage mode change mid-reload cannot rebase it the other
        /// way. Cleared with <see cref="_reloadEjectedRounds"/>.</summary>
        private bool _reloadDumps;
        /// <summary>Client owner only (#680 D11 N1): until this <c>Time.realtimeSinceStartup</c> a
        /// dump-all weapon (<see cref="DumpsUnspent"/>) refuses
        /// <see cref="BeginReload"/>, because the server's grab-time correction is still on its way.
        /// Set by <see cref="OnOwnerGrabbed"/>, cleared by that correction in
        /// <see cref="OnRemoteState"/>, and expired by the clock when the correction never comes.
        /// Zero while nothing is pending.</summary>
        private float _grabCorrectionDeadline;
        /// <summary>The longest a client owner waits for the grab-time correction before reloading
        /// anyway, so a lost correction cannot lock the gun. It normally lands one round trip after
        /// the pickup.</summary>
        private const float GrabCorrectionWaitSeconds = 1.5f;
        /// <summary>The running cue schedule has already played <see cref="ReloadStageEndClip"/>.
        /// Read on remote clients by <see cref="OnRemoteReload"/>, which owes the rack only when it
        /// cancels a schedule that had not reached it. Written by
        /// <see cref="PlayStagedReloadAudio"/>.</summary>
        private bool _reloadCueRackPlayed;
        /// <summary>Sleight of Hand's duration scale for the reload in progress (#443): resolved by
        /// the owner in <see cref="BeginReload"/>, taken off the reload message on a remote client,
        /// and back to 1 once the reload ends or is cancelled. 1 means the authored timing.</summary>
        private float _reloadDurationScale = 1f;
        private PlayerControllerB _previousPlayerHeldBy;
        private bool _placedYawPending;
        private float _placedPlayerYaw;
        /// <summary>The first/root source, preserved for vanilla grab/pocket/drop and unheld Foley.
        /// Its pitch is never touched.</summary>
        private AudioSource _audio;
        private HeldFoleyEmitter _heldFoley;
        /// <summary>Per-shot fire cue tracking (#680 D15), every peer and cosmetic only. Serial of the
        /// latest shot that scheduled tracked cues, the cues still waiting for their delay, and the
        /// dedicated voices they play on; see <see cref="PlayFireMechanicalAudio"/>. Empty/null on
        /// every weapon that neither opts in nor has a follow-through.</summary>
        private int _fireCueShot;
        private readonly List<PendingFireCue> _pendingFireCues = new List<PendingFireCue>();
        private List<FireCueVoice> _fireCueVoices;
        /// <summary>Gunshots only, created at the first shot; see
        /// <see cref="WeaponSoundRegistry.AddShotSource"/>.</summary>
        private AudioSource _shotAudio;
        /// <summary>External weapons (#543): when this instance last played its equip cue, so a
        /// repeated EquipItem call for one equip plays it once.</summary>
        private float _externalEquipCueAt = float.NegativeInfinity;
        private bool _loadedFromSave;
        /// <summary>An external host (<see cref="WeaponHostingApi.InitializeDroppedWeapon"/>, #168)
        /// authored this instance's magazine and safety before <see cref="Start"/> could. Same
        /// mechanism and same reason as <see cref="_loadedFromSave"/>: Start's spawn-loaded default
        /// and the authored value must not fight, and Start may run either side of the call.</summary>
        private bool _externallyInitialized;
        private WeaponPropAnimation _propAnimation;

        // Seated round (WeaponModelAssetSet.SeatNodeNames); untouched by a weapon without seat nodes.
        /// <summary>While the world seat's renderers are unresolved, <see cref="SetWorldSeatVisible"/>
        /// searches for them no sooner than this (unscaled time) after the last miss.</summary>
        private const float SeatRetrySeconds = 0.5f;
        /// <summary>The asset set's seat node names once looked up, null included; see
        /// <see cref="SeatNodeNames"/>.</summary>
        private string[] _seatNodeNames;
        private bool _seatNodeNamesResolved;
        /// <summary>Renderers under the world model's seat nodes once found.</summary>
        private Renderer[] _seatRenderers;
        /// <summary>The <c>Time.unscaledTime</c> before which a missing world seat is not searched for again.</summary>
        private float _seatRetryAt;
        /// <summary>The seat state <see cref="SetWorldSeatVisible"/> last wrote in full, valid once
        /// <see cref="_seatRenderers"/> is resolved.</summary>
        private bool _seatWantedVisible;

        // RPG-7 (#531). Untouched by every other weapon.
        private const string RocketMuzzleName = "Muzzle";
        /// <summary>Stands in for a rocket weapon whose config somehow lost its tuning.</summary>
        private static readonly RocketTuning FallbackRocketTuning = new RocketTuning();
        private static readonly GrenadeLauncherTuning FallbackGrenadeLauncherTuning = new GrenadeLauncherTuning();
        private static readonly NetGunTuning FallbackNetGunTuning = new NetGunTuning();
        private static float _nextRocketRejectionLog;
        /// <summary>Server only: the last accepted launch, for <see cref="RocketRules.MinSecondsBetweenLaunches"/>.</summary>
        private float _lastRocketLaunchAt = float.NegativeInfinity;
        private float _lastGrenadeLaunchAt = float.NegativeInfinity;
        private float _lastNetLaunchAt = float.NegativeInfinity;
        /// <summary>The world model's <c>Muzzle</c> child once found; see <see cref="FindRocketMuzzle"/>.</summary>
        private Transform _rocketMuzzle;
        /// <summary>The world model's <c>RocketSeat</c> once found; see <see cref="FindRocketSeat"/>.</summary>
        private Transform _rocketSeat;
        /// <summary>Every peer: <c>Time.time</c> when this peer started presenting the reload in
        /// progress, stamped beside the world prop's <c>PlayReload</c>; -1 when none. A late joiner
        /// never saw that start, so it stays -1 and the world rocket waits for the magazine (see
        /// <see cref="UpdateRocketSeat"/>). Written on every weapon, read only by the RPG-7.</summary>
        private float _rocketReloadStartedAt = -1f;
        /// <summary>The playback speed that reload's world prop runs at, stamped with
        /// <see cref="_rocketReloadStartedAt"/>.</summary>
        private float _rocketReloadSpeed = 1f;
        /// <summary>RPG-7 only: the world seat state the last <c>[Y4NGZRocket] seat</c> receipt
        /// reported, valid once <see cref="_rocketSeatLoggedKnown"/>; unknown until the first, so
        /// <see cref="UpdateRocketSeat"/> logs the first state and then only flips.</summary>
        private bool _rocketSeatLoggedVisible;
        private bool _rocketSeatLoggedKnown;

        // Chainsaw (#531). Null on every other weapon. Every chainsaw branch below keys on Chainsaw,
        // which resolves this on first use rather than in Start: an equip in the spawn frame can run
        // before Start and must still take the chainsaw branches. The flag caches a null too.
        private ChainsawDriver _chainsaw;
        private bool _chainsawResolved;
        // Melee swing (#675). Null on every other weapon; resolved on first use like the chainsaw's,
        // for the same reason (an equip in the spawn frame can run before Start).
        private MeleeSwingDriver _meleeSwing;
        private bool _meleeSwingResolved;
        // Extinguisher (#675). Null on every other weapon; resolved on first use like the melee
        // swing's, for the same reason.
        private ExtinguisherStreamDriver _extinguisher;
        private bool _extinguisherResolved;
        private RiotShieldDriver _riotShield;
        private bool _riotShieldResolved;

        internal WeaponConfig Config => _config ??= WeaponCatalog.ById(ConfigId);

        /// <summary>The registered hooks for this instance, resolved once, including a missing entry.</summary>
        private ExternalWeapon External
        {
            get
            {
                if (!_externalWeaponResolved)
                {
                    ExternalWeapons.TryGet(ConfigId, out _externalWeapon);
                    _externalWeaponResolved = true;
                }
                return _externalWeapon;
            }
        }

        internal WeaponLandmarks Landmarks => WeaponLandmarkCatalog.ById(ConfigId);

        /// <summary>The chainsaw's driver (#531), or null for every other weapon.</summary>
        internal ChainsawDriver Chainsaw
        {
            get
            {
                if (!_chainsawResolved)
                {
                    _chainsaw = GetComponent<ChainsawDriver>();
                    _chainsawResolved = true;
                }
                return _chainsaw;
            }
        }

        /// <summary>The melee swing driver (#675), or null for every other weapon.</summary>
        internal MeleeSwingDriver MeleeSwing
        {
            get
            {
                if (!_meleeSwingResolved)
                {
                    _meleeSwing = GetComponent<MeleeSwingDriver>();
                    _meleeSwingResolved = true;
                }
                return _meleeSwing;
            }
        }

        /// <summary>A melee swing weapon (#675), by its config rather than its driver, so the shot,
        /// trigger and reload paths refuse it even if the driver were missing.</summary>
        private bool IsMeleeSwingWeapon => Config != null && Config.FireMode == WeaponFireMode.MeleeSwing;

        /// <summary>The extinguisher's driver (#675), or null for every other weapon.</summary>
        internal ExtinguisherStreamDriver Extinguisher
        {
            get
            {
                if (!_extinguisherResolved)
                {
                    _extinguisher = GetComponent<ExtinguisherStreamDriver>();
                    _extinguisherResolved = true;
                }
                return _extinguisher;
            }
        }

        /// <summary>An extinguisher (#675), by its config rather than its driver, so the shot, trigger,
        /// safety and reload paths refuse it even if the driver were missing.</summary>
        private bool IsExtinguisherWeapon => Config != null && Config.FireMode == WeaponFireMode.ExtinguisherStream;

        internal RiotShieldDriver RiotShield
        {
            get
            {
                if (!_riotShieldResolved)
                {
                    _riotShield = GetComponent<RiotShieldDriver>();
                    _riotShieldResolved = true;
                }
                return _riotShield;
            }
        }

        private bool IsRiotShieldWeapon => Config != null && Config.FireMode == WeaponFireMode.RiotShield;

        /// <summary>
        /// The holder check the chainsaw, melee swing and extinguisher drivers share:
        /// <paramref name="holder"/> is alive, still controlled (a disconnected player is not) and
        /// holds <paramref name="weapon"/> in hand. False for a null weapon.
        /// </summary>
        internal static bool IsValidHolder(Y4NGZWeaponBase weapon, PlayerControllerB holder) =>
            holder != null && weapon != null && !holder.isPlayerDead && holder.isPlayerControlled
            && weapon.isHeld && !weapon.isPocketed && holder.currentlyHeldObjectServer == weapon;

        /// <summary>This peer is the server and <paramref name="weapon"/> is spawned; false for a null
        /// weapon.</summary>
        internal static bool IsServerAuthority(Y4NGZWeaponBase weapon)
        {
            NetworkManager manager = NetworkManager.Singleton;
            return manager != null && manager.IsServer && weapon != null && weapon.IsSpawned;
        }

        /// <summary>The world prop's animator wrapper, for the chainsaw's presentation (#531).</summary>
        internal WeaponPropAnimation PropAnimation => _propAnimation;

        string IY4NGZFpWeapon.FpConfigId => ConfigId;

        GrabbableObject IY4NGZFpWeapon.FpGrabbable => this;

        /// <summary>Null by design — a native weapon is not built on a vanilla ShotgunItem, so it has
        /// no <c>gunShootParticle</c> for the FP prop to borrow. Its flash comes from
        /// <see cref="WeaponMuzzleFlash"/>.</summary>
        ShotgunItem IY4NGZFpWeapon.FpLegacyShotgun => null;

        // -----------------------------------------------------------------------------------------
        // Lifecycle
        // -----------------------------------------------------------------------------------------

        public override void Start()
        {
            base.Start();
            _config = WeaponCatalog.ById(ConfigId);
            _audio = GetComponent<AudioSource>();
            if (!_externallyInitialized)
                SafetyOn = _config != null && _config.StartsWithSafetyOn;

            // Spawn loaded. A save-restored instance overwrites this in LoadItemSaveData, which runs
            // after Start; _loadedFromSave keeps the two from fighting. An externally hosted drop
            // (#168) sets both fields itself and may do so on either side of Start, so it suppresses
            // this the same way.
            if (!_loadedFromSave && !_externallyInitialized && _config != null)
                Magazine = _config.MagazineSize;

            // Before anything reads the mount: the prefab baked the config values in at pre-host
            // registration, so without this a config edit needs a game restart rather than a respawn.
            NativeWeaponRegistry.RetuneInstance(gameObject, _config);

            _propAnimation = WeaponPropAnimation.Attach(this);

            // Chainsaw (#531): after the prop, which its presentation drives.
            ChainsawDriver chainsaw = Chainsaw;
            if (chainsaw != null)
                chainsaw.Initialize(this);

            // Melee swing (#675): after the prop, as the chainsaw's.
            MeleeSwingDriver meleeSwing = MeleeSwing;
            if (meleeSwing != null)
                meleeSwing.Initialize(this);

            // Extinguisher (#675): after the base set a fresh item's full charge, so a State that
            // reached the driver first replaces it.
            ExtinguisherStreamDriver extinguisher = Extinguisher;
            if (extinguisher != null)
                extinguisher.Initialize(this);

            RiotShieldDriver shield = RiotShield;
            if (shield != null)
                shield.Initialize(this);
        }

        public override void OnNetworkSpawn()
        {
            base.OnNetworkSpawn();
            Y4NGZWeaponNet.RegisterHandlers();

            // A late joiner has no idea what state this weapon is in — plain fields did not travel
            // with the spawn. The server, which does know, pushes it. Authoritative, so a receiver
            // that already owns the object (an item spawned directly into a client's hands) takes
            // the correction rather than discarding it.
            if (IsServer)
                PublishState(authoritative: true);
        }

        public override void OnNetworkDespawn()
        {
            StopReload();
            CancelPendingFireFollowThrough();
            if (Chainsaw != null)
                Chainsaw.OnDespawned();
            if (MeleeSwing != null)
                MeleeSwing.OnDespawned();
            if (Extinguisher != null)
                Extinguisher.OnDespawned();
            base.OnNetworkDespawn();
        }

        // -----------------------------------------------------------------------------------------
        // Holding
        // -----------------------------------------------------------------------------------------

        public override void EquipItem()
        {
            _placedYawPending = false;
            base.EquipItem();
            _previousPlayerHeldBy = playerHeldBy;
            if (playerHeldBy != null)
                playerHeldBy.equippedUsableItemQE = true;

            TryDevGrantReserve();
            WeaponSoundRegistry.ApplyToInstance(this);
            if (Chainsaw != null)
                Chainsaw.OnEquipped();
            if (MeleeSwing != null)
                MeleeSwing.OnEquipped();
            if (Extinguisher != null)
                Extinguisher.OnEquipped();
            if (RiotShield != null)
                RiotShield.OnEquipped();
            // External weapons (#543): the equip cue, on every peer, once per equip.
            ExternalWeapon external = External;
            external?.Equipped?.Invoke(this, ref _externalEquipCueAt);

            // Deliberately NOT publishing state here any more. An incoming owner's copy of the
            // magazine can be stale (see Y4NGZWeaponNet.PublishState), and broadcasting it on equip
            // is what turned that stale value into the truth everyone else adopted — the
            // drop-and-pick-up ammo reset. The server publishes the authoritative state on grab
            // instead, which is both correct and earlier.
        }

        /// <summary>
        /// Dev convenience: equipping a native weapon with an empty reserve tops it up.
        ///
        /// <c>SmallCaliberRounds</c> has no pickup and no shop entry, so until ammo distribution
        /// exists the only source is the dev grant, which runs on every owner equip. A weapon
        /// obtained any way at all (DawnLib distribution, a debug menu, another player handing it
        /// over) would otherwise arrive with a full magazine and an empty reserve, and every click
        /// after those 7 rounds would trigger a reload that drew nothing. That reads as "the gun
        /// stopped working" rather than "you are out of ammo".
        ///
        /// Mirrors <c>WeaponPatches.EquipItem_Postfix</c>, which already does exactly this for the
        /// cloned generation. Owner-only, because the reserve is per-player and local.
        ///
        /// <b>Once per ammo family per save</b> (<see cref="AmmoStorage.TryDevGrantOnce"/>), and
        /// never for a family kept as inventory items. Firing
        /// on every equip made this an ammunition faucet: drop a depleted gun, pick it back up, and
        /// the empty reserve was refilled — which is half of the "infinite ammo by dropping and
        /// picking it back up" report.
        /// </summary>
        private void TryDevGrantReserve()
        {
            if (!IsOwner)
                return;

            WeaponConfig config = Config;
            // A weapon with no ammunition family (the chainsaw, #531) has no reserve to top up;
            // granting would only log a grant that AmmoReserveData silently drops.
            if (config == null || config.AmmoType == WeaponAmmoType.None)
                return;

            int grant = Plugin.WeaponsDevGrantShells != null ? Plugin.WeaponsDevGrantShells.Value : 0;
            if (!AmmoStorage.TryDevGrantOnce(config.AmmoType, grant))
                return;

            Plugin.Log?.LogInfo(
                $"[Y4NGZNative] Dev-granted {grant} rounds ({config.AmmoType}) on equip " +
                "(reserve was empty; once per ammo family per save).");
        }

        public override void PocketItem()
        {
            base.PocketItem();
            _triggerHeld = false;
            StopReload();
            CancelPendingFireFollowThrough();
            if (Chainsaw != null)
                Chainsaw.OnHolderLost(ChainsawCancelReason.Pocket);
            if (MeleeSwing != null)
                MeleeSwing.OnHolderLost(MeleeCancelReason.Pocket);
            if (Extinguisher != null)
                Extinguisher.OnHolderLost(ExtinguisherStopReason.Pocket);
            if (RiotShield != null)
                RiotShield.OnHolderLost();
        }

        public override void DiscardItem()
        {
            _triggerHeld = false;
            StopReload();
            CancelPendingFireFollowThrough();
            if (_previousPlayerHeldBy != null)
                _previousPlayerHeldBy.equippedUsableItemQE = false;
            // Every peer runs this, death included (PlayerControllerB.cs:7281, GrabbableObject.cs:869-870).
            // A drop (death included) stops the rev and keeps a running saw's start and meter; a
            // half-done pull count resets (ChainsawRules.ResetsPullCount). A disconnect drop (vanilla's
            // OnPlayerDC drops everything with the holder no longer controlled) unstarts the saw
            // (ChainsawRules.DiscardReason); the holder is read before base.DiscardItem clears it.
            if (Chainsaw != null)
            {
                PlayerControllerB holder = playerHeldBy;
                Chainsaw.OnHolderLost(ChainsawRules.DiscardReason(holder != null,
                    holder != null && holder.isPlayerControlled, holder != null && holder.isPlayerDead));
            }
            // Melee swing (#675): the server drops a pending hit; a holder who died is a death.
            if (MeleeSwing != null)
            {
                PlayerControllerB lostHolder = playerHeldBy != null ? playerHeldBy : _previousPlayerHeldBy;
                MeleeSwing.OnHolderLost(lostHolder != null && lostHolder.isPlayerDead
                    ? MeleeCancelReason.Death
                    : MeleeCancelReason.Drop);
            }
            // Extinguisher (#675): every peer stops the cloud and the server the spray; a holder who
            // died is a death.
            if (Extinguisher != null)
            {
                PlayerControllerB lostHolder = playerHeldBy != null ? playerHeldBy : _previousPlayerHeldBy;
                Extinguisher.OnHolderLost(lostHolder != null && lostHolder.isPlayerDead
                    ? ExtinguisherStopReason.Death
                    : ExtinguisherStopReason.Drop);
            }
            if (RiotShield != null)
                RiotShield.OnHolderLost();
            base.DiscardItem();
        }

        public override void GrabItemFromEnemy(EnemyAI enemy)
        {
            _placedYawPending = false;
            base.GrabItemFromEnemy(enemy);
            HeldByEnemy = enemy;
        }

        public override void DiscardItemFromEnemy()
        {
            base.DiscardItemFromEnemy();
            HeldByEnemy = null;
        }

        /// <summary>
        /// Gives only Better Armory's own native weapons a deliberate E-place yaw (#660).
        /// Vanilla leaves <c>floorYRot</c> from the last drop. Each peer samples the placer yaw
        /// on receiving the place; after DiscardItem, remote peers use <see cref="_previousPlayerHeldBy"/>.
        /// Non-server peers repair the yaw and re-settle once when the server parent sync arrives,
        /// using that captured yaw. Enemy placement and an unknown placer keep vanilla behaviour.
        /// A G-drop into a PlayerPhysicsRegion (the Cruiser bed) also reaches this place path.
        /// </summary>
        public override void OnPlaceObject()
        {
            base.OnPlaceObject();
            if (!WeaponCatalog.IsOwnNative(Config) || HeldByEnemy != null)
                return;

            PlayerControllerB placer = playerHeldBy != null ? playerHeldBy : _previousPlayerHeldBy;
            if (placer == null)
                return;

            _placedPlayerYaw = placer.transform.eulerAngles.y;
            _placedYawPending = !IsServer;
            floorYRot = PlacedFloorYRot(_placedPlayerYaw, PlacedParentYaw());
        }

        private float PlacedParentYaw()
        {
            Transform parent = transform.parent;
            return parent != null ? parent.eulerAngles.y : 0f;
        }

        /// <summary>One-shot non-server repair after the authoritative parent arrives.</summary>
        private void OnTransformParentChanged()
        {
            if (!_placedYawPending || isHeld || HeldByEnemy != null)
                return;

            // Netcode writes the server's held-pose snapshot right after this reparent
            // (ParentSyncMessage.Handle), so clearing reachedFloorTarget makes vanilla re-settle
            // the resting rotation on the next Update (GrabbableObject.cs:617-628).
            floorYRot = PlacedFloorYRot(_placedPlayerYaw, PlacedParentYaw());
            reachedFloorTarget = false;
            _placedYawPending = false;
        }

        /// <summary>
        /// Aligns the barrel to the furniture's local X (width) axis, toward the placer's right.
        /// Peers agree on position and axis, but locally sampled yaws on opposite sides of the
        /// furniture's depth axis (looking along a shelf or turning fast) can choose opposite ends.
        /// The placement code sends no additional yaw state; the weapon root and its pickup
        /// collider rotate together, so peers keep the shelf-width alignment but may differ in
        /// barrel direction. Furniture with width along local Z instead
        /// gets the weapon across its short side. Returns [0, 359], never vanilla's -1 sentinel.
        /// </summary>
        internal static int PlacedFloorYRot(float playerYaw, float surfaceYaw)
        {
            float barrelYaw = playerYaw + 90f;
            float widthYaw = surfaceYaw + 90f;
            float snapped = Mathf.Abs(Mathf.DeltaAngle(widthYaw, barrelYaw)) <= 90f ? widthYaw : widthYaw + 180f;
            return Mathf.RoundToInt(Mathf.Repeat(snapped, 360f)) % 360;
        }

        // -----------------------------------------------------------------------------------------
        // Control tips
        // -----------------------------------------------------------------------------------------

        /// <summary>The safety line as a tip template, in its two states; see <see cref="KeyLabels"/>.</summary>
        internal const string SafetyOffTip = "Turn safety off : [{ItemSecondaryUse}]";
        internal const string SafetyOnTip = "Turn safety on : [{ItemSecondaryUse}]";

        /// <summary>
        /// The item's authored tips are templates naming their actions; they are resolved here, at
        /// each equip, so a rebind shows without a restart. A gun carries its safety line last,
        /// flipping with state. Every other kind authors every line: the chainsaw's rev and pull, a
        /// melee swing, the extinguisher's spray, a trigger-only weapon's fire.
        /// </summary>
        public override void SetControlTipsForItem()
        {
            string[] templates = itemProperties != null ? itemProperties.toolTips : null;
            if (templates == null || templates.Length == 0)
            {
                base.SetControlTipsForItem();
                return;
            }

            string[] tips = KeyLabels.ResolveTips(templates);
            if (Chainsaw == null && !IsMeleeSwingWeapon && !IsExtinguisherWeapon && !IsRiotShieldWeapon && Config?.TriggerOnly != true)
                tips[tips.Length - 1] = KeyLabels.ResolveTip(SafetyOn ? SafetyOffTip : SafetyOnTip);
            HUDManager.Instance?.ChangeControlTipMultiple(tips, holdingItem: true, itemProperties);
        }

        // -----------------------------------------------------------------------------------------
        // Fire
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// Owner-local. The generated <c>Item</c> sets <c>syncUseFunction = false</c>, so this fires
        /// on the using client only and the shot reaches everyone else through
        /// <see cref="Y4NGZWeaponNet"/> — which is what carries the actual muzzle position and
        /// direction, so every client resolves the same ray rather than guessing from the holder's
        /// camera.
        /// </summary>
        public override void ItemActivate(bool used, bool buttonDown = true)
        {
            base.ItemActivate(used, buttonDown);

            // Chainsaw (#531): vanilla's use press (LMB, also the rev's default) does nothing here
            // — no shot, no dry click, no reload. The rev reads its own polled action
            // (ChainsawInput), so this returns before the trigger logic below. Vanilla has already
            // toggled isBeingUsed locally (automaticallySetUsingPower); with no battery nothing reads it.
            if (Chainsaw != null)
                return;

            // Melee swing (#675): a press asks for one swing, and nothing below runs for it — no
            // shot, no trigger-held burst, no dry click, no reload.
            if (IsMeleeSwingWeapon)
            {
                MeleeSwingDriver meleeSwing = MeleeSwing;
                if (meleeSwing != null && buttonDown && IsOwner)
                    meleeSwing.LocalPress();
                return;
            }

            // Extinguisher (#675): the press starts a hold and the release (holdButtonUse) ends it;
            // nothing below runs for it — no shot, no dry click, no safety, no reload.
            if (IsExtinguisherWeapon)
            {
                ExtinguisherStreamDriver extinguisher = Extinguisher;
                if (extinguisher != null && IsOwner)
                    extinguisher.LocalUse(buttonDown);
                return;
            }

            if (IsRiotShieldWeapon)
            {
                RiotShieldDriver shield = RiotShield;
                if (shield != null && IsOwner)
                    shield.LocalUse(buttonDown);
                return;
            }

            // Full-auto (authored: the MX16A4 ships fullAuto 1): the generated Item sets
            // holdButtonUse for this fire mode, so LC delivers buttonDown=false on release.
            // The first shot still fires through the path below; Update carries the rest of the
            // burst. Owner-only by construction — remote clients replay shots via Y4NGZWeaponNet.
            if (IsOwner && Config != null && Config.FireMode == WeaponFireMode.FullAutoHitscan)
                _triggerHeld = buttonDown;

            if (!buttonDown || !IsOwner)
                return;

            WeaponConfig config = Config;
            if (config == null)
                return;

            // External input (#622) consumes the press before any firing side effects.
            ExternalWeapon external = External;
            if (external?.ConsumesPrimaryWhile != null && external.ConsumesPrimaryWhile(this))
            {
                external.ConsumedPrimary?.Invoke(this);
                return;
            }

            // Ahead of the reload and safety branches below, not after them (#355). Those two
            // branches are the only ones that answer a press with feedback — a dry-fire click, or a
            // whole reload — and a press that arrives mid-rack is not a refusal the player needs
            // told about: they are watching the cycle that refused it. Leaving this check where it
            // used to sit, under both of them, meant a spammed trigger on an emptied weapon still
            // started a reload part way through the pump, and a spammed trigger with the safety on
            // still machine-gunned DryFireClip. A press inside the window is now silently dropped.
            //
            // It is also ahead of the interrupt below, and has to be: an interrupt is the player
            // saying "stop loading and shoot", so only a press that was otherwise eligible to fire
            // may spend a reload. A press inside the post-shot window would have been dropped
            // whatever the weapon was doing, and dropping it must stay cheaper than cancelling a
            // reload with it — otherwise a held or spammed trigger destroys the reload it started.
            if (!WeaponFireCadence.CanFire(Time.time, _nextFireTime))
                return;

            // Trigger-only weapons (#543): no safety, no reload and no magazine, so the trigger skips
            // all three. Safety in particular: LoadItemSaveData sets SafetyOn on every loaded weapon
            // and nothing on these weapons can clear it. ApplyShot invokes the registered owner-shot handler.
            if (config.TriggerOnly)
            {
                ChargeFireGate(config);
                FireOnce(config);
                return;
            }

            // Ahead of the reload gate below, because on an interruptible weapon a press during the
            // per-shell loop is not a press to refuse (#79). It never fires this frame: the abort
            // still owes the closing rack, and TryInterruptReload holds the trigger shut for it.
            if (TryInterruptReload(config))
                return;

            if (IsReloading || ReloadInFlight)
                return;

            // Empty before safety; an RPG-7 pull on an empty tube only clicks
            // (WeaponConfig.EmptyTriggerStartsReload), and so does any weapon that cannot reload
            // (WeaponConfig.CanReload).
            switch (RocketRules.ResolveTrigger(Magazine, SafetyOn,
                WeaponReloadGate.EmptyTriggerStartsReload(config.CanReload, config.EmptyTriggerStartsReload)))
            {
                case WeaponTriggerAction.StartReload:
                    BeginReload(fromTrigger: true);
                    return;

                case WeaponTriggerAction.DryClick:
                    PlayLocalClip(DryFireClip, 1f);
                    // The click is feedback, so it obeys the trigger's own cadence or it stacks one copy
                    // of DryFireClip per frame the button is held. The authored interval only, never
                    // ChargeFireGate's mechanical window: nothing cycled, so nothing owes a cycle.
                    HoldFireGate(config.ResolveFireInterval());
                    return;
            }

            ChargeFireGate(config);
            FireOnce(config);
        }

        /// <summary>
        /// Polls an external weapon's secondary action (#622) and carries a full-auto burst between
        /// clicks. Without that optional action, semi-auto weapons remain a no-op after the base
        /// call and the seated-round check.
        /// </summary>
        public override void Update()
        {
            base.Update();
            UpdateSeat();
            if (IsOwner)
                PollSecondaryAction();

            if (!_triggerHeld)
                return;

            // The button-up event is only delivered while the item is genuinely held and in hand;
            // every exit path (drop, pocket, death) must clear the flag itself or the weapon
            // would resume firing on the next equip.
            if (!IsOwner || playerHeldBy == null || isPocketed)
            {
                _triggerHeld = false;
                return;
            }

            WeaponConfig config = Config;
            if (config == null || IsReloading || ReloadInFlight || SafetyOn || Magazine <= 0)
                return; // burst pauses; the click path owns dry-fire and reload feedback

            if (!WeaponFireCadence.CanFire(Time.time, _nextFireTime))
                return;

            ChargeFireGate(config);
            FireOnce(config);
        }

        /// <summary>Owner-local secondary input for the equipped weapon (#622). Mirrors the reload
        /// key's guards, also refusing dead players and the quick menu, before reading InputUtils.</summary>
        private void PollSecondaryAction()
        {
            if (!isHeld || isPocketed || playerHeldBy == null)
                return;

            ExternalWeapon external = External;
            if (external?.SecondaryAction == null)
                return;

            PlayerControllerB player = playerHeldBy;
            if (player != LocalPlayerLookup.Resolve() || player.currentlyHeldObjectServer != this)
                return;
            if (!player.IsOwner || !player.isPlayerControlled || player.isPlayerDead ||
                (player.IsServer && !player.isHostPlayerObject) || !player.equippedUsableItemQE)
            {
                return;
            }
            if (player.isGrabbingObjectAnimation || player.isTypingChat || player.inTerminalMenu ||
                player.inSpecialInteractAnimation || player.throwingObject ||
                (player.quickMenuManager != null && player.quickMenuManager.isMenuOpen) ||
                player.timeSinceSwitchingSlots < 0.2f)
            {
                return;
            }

            UnityEngine.InputSystem.InputAction action = Plugin.Keybinds?.PortalGrab;
            if (action != null && action.WasPressedThisFrame())
                external.SecondaryAction(this);
        }

        /// <summary>
        /// Owner-local. Closes the trigger until the LONGER of the authored cadence and the
        /// weapon's post-shot mechanical cycle has run (#355), so no weapon fires faster than the
        /// cycle the player can see and hear — the Heavy Shotgun's pump used to be out-run by its
        /// own 0.7 s cooldown, and the Kar98K's bolt-close Foley used to be interrupted by the next
        /// shot 29 ms before it played.
        ///
        /// The mechanical delays are folded in from the live clip table rather than trusted to the
        /// config alone: <see cref="FireMechanicalClipDelaySeconds"/> is the actual schedule
        /// <see cref="PlayFireMechanicalAudio"/> will run, so a bundle retune moves the gate with
        /// it. <see cref="WeaponConfig.FireCycleSeconds"/> carries the weapons that have no
        /// mechanical clips at all, and is the floor when the bundle fails to load.
        /// </summary>
        private void ChargeFireGate(WeaponConfig config)
        {
            HoldFireGate(WeaponFireCadence.ResolveWindowSeconds(
                config.ResolveFireInterval(), config.FireCycleSeconds, FireMechanicalClipDelaySeconds));
        }

        /// <summary>Owner-local. The single writer of <see cref="_nextFireTime"/>. Never shortens an
        /// open window: two cycles can be owed at once — an interrupted reload owes its rack while a
        /// shot still owes its own cycle — and the trigger has to wait out the longer of them.</summary>
        private void HoldFireGate(float seconds)
        {
            _nextFireTime = WeaponFireCadence.NextFireTime(_nextFireTime, Time.time, seconds);
        }

        /// <summary>
        /// Owner-local. A trigger press during the per-shell loop of an interruptible reload stops
        /// loading (#79) instead of being swallowed by the reload gate. Everything already committed
        /// stays committed — <see cref="CommitReloadRounds"/> consumed the reserve and raised
        /// <see cref="Magazine"/> one shell at a time, and <see cref="StopReload"/> republishes that
        /// count — and no further shell is drawn.
        ///
        /// The press does NOT also fire. The closing rack is still owed, so the trigger is held for
        /// <see cref="WeaponConfig.ReloadEndSeconds"/> exactly as a shot holds it for its own cycle,
        /// and the rack cue plays here because the aborted coroutine never reached it. A second
        /// press after the rack fires normally.
        ///
        /// <see cref="ReloadInFlight"/>, not <see cref="IsReloading"/>: <see cref="ApplyShot"/>
        /// clears that flag on every client. Owner-only by its caller; remote clients are told the
        /// reload ended by the publish inside <see cref="StopReload"/>.
        ///
        /// The window closes before the routine does. Once the staged loop has committed its last
        /// shell there is nothing left for an interrupt to save, and the cue schedule has already
        /// sounded the rack — so aborting inside the trailing
        /// <see cref="WeaponConfig.ReloadEndSeconds"/> would play a second rack over the first and
        /// re-charge a gate the routine was about to release anyway. That press falls through to
        /// the reload gate and is dropped; the weapon fires on the next one, no later than it would
        /// have.
        /// </summary>
        private bool TryInterruptReload(WeaponConfig config)
        {
            if (config == null || !config.ReloadIsInterruptible || !ReloadInFlight)
                return false;

            // Nothing uncommitted left to abort — see the trailing-window paragraph above.
            if (_reloadCommitsDone)
                return false;

            // Nothing to shoot with is not a reason to stop loading: an interrupt here would leave
            // the player holding an empty weapon with no way to finish the reload but to start it
            // over. The staged loop commits the first shell before any of the others, so this stops
            // being true one beat in.
            if (Magazine <= 0)
                return false;

            // Nor is a press that could never have become a shot. With the safety on the trigger
            // answers with a click and nothing else, so letting it abort a reload would destroy the
            // reload without giving the player the shot they traded it for. The press falls through
            // to the reload gate below, which is where every other press during a reload already
            // ends up; the safety click is what a press gets once the reload is done.
            if (SafetyOn)
                return false;

            // Captured before StopReload: the owed rack runs at the same Sleight of Hand pace as
            // the reload it closes.
            float durationScale = _reloadDurationScale;
            StopReload();

            AudioClip rack = ReloadStageEndClip != null ? ReloadStageEndClip : ReloadFinishClip;
            PlayLocalClip(rack, ReloadStageEndClip != null ? StageClipVolume(rack) : 1f);
            HoldFireGate(LguFirearmMath.ScaleReloadBeat(config.ReloadEndSeconds, durationScale));
            return true;
        }

        private void FireOnce(WeaponConfig config)
        {
            // Owner-side input gate, and deliberately NOT a test of IsReloading alone: ApplyShot
            // clears that flag on every client the moment a shot resolves, so on the owner it can
            // read false while ReloadRoutine is still running. See ReloadInFlight. Remote clients
            // never reach here — they replay published shots through OnRemoteShot — so nothing
            // replicated is gated by this.
            if (IsReloading || ReloadInFlight)
                return;

            if (!TryGetShotRay(out Vector3 origin, out Vector3 forward))
                return;

            // The cone this shot actually fires with (#113), resolved here on the shooter and carried
            // to every other client rather than recomputed there — a remote client sampling its own
            // movement would build a different pattern than the one that resolved. Sampled BEFORE
            // ApplyShot because ApplyShot is where the recoil kick lands: a round must not be
            // punished by its own recoil, or the first shot from a settled gun would already be off.
            float spreadDegrees = WeaponAccuracy.Sample(playerHeldBy, config);

            // A trigger-only weapon (#543) never spends a round: MagazineSize 1 is plumbing only.
            if (!config.TriggerOnly)
                Magazine--;
            if (playerHeldBy != null
                && playerHeldBy == GameNetworkManager.Instance?.localPlayerController)
                CrosshairSignals.RecordCommittedLocalShot();

            uint shotId = _nextShotId++;
            if (_nextShotId == 0u)
                _nextShotId = 1u;

            _lastAppliedShotId = shotId;
            // Late Game Upgrades (#443): only this client knows its rank, so the modifiers are
            // resolved here and carried on the shot exactly like the cone above.
            LguShotModifiers lgu = BetterArmory.LguFirearmBridge.ResolveShotModifiers(
                playerHeldBy, heldByEnemy: HeldByEnemy != null);
            ApplyShot(shotId, origin, forward, spreadDegrees, playerHeldBy, lgu);

            Y4NGZWeaponNet.PublishShot(NetworkObjectId, shotId, origin, forward, spreadDegrees, lgu);
            PublishState();

            // Charge the fire term for the NEXT shot. Owner-local, like every other input to the
            // model — remote clients read the cone off the wire and never accumulate their own.
            WeaponAccuracy.OnShotFired(config);
        }

        /// <summary>
        /// Where the shot comes from: <b>the camera — position AND direction, one ray</b>.
        ///
        /// <b>What this replaced, and why it can never come back.</b> This method used to take the
        /// origin from the world model's muzzle landmark while taking the direction from the camera.
        /// Two parallel lines never meet, so every impact landed off the crosshair by the constant
        /// world-space perpendicular component of <c>(muzzle - cameraPosition)</c> — at every range,
        /// forever, with no aim that could correct it.
        ///
        /// MEASURED IN GAME 2026-08-01 on the Kar98K (issue #111), not predicted: a <b>0.774 m</b>
        /// perpendicular offset, identical to three decimal places at 19 m and at 51 m, putting
        /// impacts 2.34 deg off axis at 19 m and 0.91 deg at 51 m — the 1/distance curve of a
        /// parallel ray, which extrapolates to ~21 deg at 2 m. On that mount the displacement was
        /// almost entirely lateral, which is why it read as "the smoke is to the right of my
        /// crosshair" rather than as the vertical error the geometry originally predicted.
        ///
        /// The direction was never at fault: the probe measured the traced ray against the camera
        /// axis at <c>0.000 deg</c> on every sample. It was only ever the origin.
        ///
        /// A shot resolved from the camera lands on the crosshair BY CONSTRUCTION, which is what
        /// makes it testable to ~2 px instead of tuned by eye. The muzzle landmark stays what it
        /// should always have been — cosmetic; see <see cref="WeaponVisualBore"/>.
        /// </summary>
        private bool TryGetShotRay(out Vector3 origin, out Vector3 forward)
        {
            origin = Vector3.zero;
            forward = Vector3.forward;

            PlayerControllerB holder = playerHeldBy;
            Camera camera = holder != null ? holder.gameplayCamera : null;
            if (camera != null)
            {
                Transform view = camera.transform;
                origin = view.position;
                forward = view.forward;
                return true;
            }

            // An enemy has no camera, so its bore genuinely IS its aim: there is no crosshair for
            // the shot to converge on and therefore nothing for it to be displaced from. This is the
            // one case where the weapon's own transform is the right authority.
            if (HeldByEnemy != null)
            {
                origin = transform.position;
                forward = transform.forward;
                return true;
            }

            return false;
        }

        /// <summary>Resolve a shot on this client: ballistics, audio, noise, recoil.
        /// <paramref name="spreadDegrees"/> is the shooter's resolved cone, which travelled with the
        /// shot so every machine traces the same pattern (#113). <paramref name="lgu"/> is the
        /// shooter's Late Game Upgrades modifiers, carried the same way (#443).</summary>
        private void ApplyShot(
            uint shotId, Vector3 origin, Vector3 forward, float spreadDegrees, PlayerControllerB firedBy,
            LguShotModifiers lgu)
        {
            WeaponConfig config = Config;
            if (config == null)
                return;

            IsReloading = false;
            _rocketReloadStartedAt = -1f;

            // Fire the body animation on whichever client is rendering the holder, not just on the
            // holder's own machine. Vanilla's shotgun gates this to the local player, which works
            // there only because LC separately syncs the vanilla shotgun's animator state — a native
            // weapon gets no such help, so the trigger has to be reproduced explicitly on every
            // client. ApplyShot already runs everywhere, so this is the natural place for it.
            WeaponThirdPersonAnimation.OnNativeWeaponFired(this, playerHeldBy);
            if (isHeld && playerHeldBy != null)
                SetBodyTrigger("ShootShotgun");

            // The first-person arms, through the same LCInteractionAnimationAPI session the cloned
            // generation uses. Owner-local by construction — the API only ever poses the local
            // player's viewmodel — so it sits outside the every-client cosmetics above.
            WeaponFirstPersonAnimation.OnWeaponFired(
                this,
                playerHeldBy,
                magazineNowEmpty: Magazine <= 0);

            // The weapon's own moving parts. Local and cosmetic, like the flash below, and driven
            // from here for the same reason: ApplyShot already runs on every client, so a shot seen
            // from across the room cycles the slide too. Magazine has already been decremented by
            // both callers, so `<= 0` here means "that was the last round" — which is when a 1911's
            // slide locks open.
            _propAnimation?.PlayFire(lockSlideBack: Magazine <= 0);

            // The seated round leaves with the shot, so the seat hides now rather than on the next
            // frame: the RPG-7's FireOut take snaps the seated rocket to a floating "out" pose from
            // its first frame and the projectile spawns on the seat; the Net Gun's corner weights
            // fly with the net.
            UpdateSeat();
            bool rocket = config.FireMode == WeaponFireMode.RocketProjectile;

            PlayShotAudio(config);
            PlayFireMechanicalAudio();

            ExternalWeapon external = External;
            if (external?.SharedShot != null)
                external.SharedShot(this, IsOwner && firedBy != null && firedBy == LocalPlayerLookup.Resolve());

            // External shots keep shared animation/audio and the optional per-peer cosmetic hook.
            // Only the owner's client invokes the placement handler; no built-in ballistics or flash.
            if (config.FireMode == WeaponFireMode.ExternalShot)
            {
                if (IsOwner && firedBy != null && firedBy == LocalPlayerLookup.Resolve())
                {
                    WeaponRecoil.ApplyKick(firedBy, config);
                    external?.OwnerShot?.Invoke(this, origin, forward);
                }
                return;
            }

            // Muzzle flash resolves per client — this method runs on every client, which is what
            // makes cosmetics local and keeps them off the network. `forward` is the shot direction
            // that travelled with the shot message, so remote clients orient the flash the same way
            // the shooter did rather than off their own camera.
            //
            // The last two arguments let the flash spawn on the first-person prop when the holder is
            // the local player and FP animation is running, instead of on `gameObject` — the world
            // model, which in first person sits down and to the left of the viewmodel. Deliberately
            // the same `(this, playerHeldBy)` pair as OnWeaponFired above: the flash origin and the
            // arms animation answer the same question — is this client looking at the viewmodel —
            // and keying them off one pair is what stops them from ever disagreeing. On a remote
            // client both the local-player and the active-interaction tests fail, so the flash falls
            // back to the world model, which is exactly what that client has on screen.
            // Isolated so a cosmetic failure can never cancel the ballistics below or the caller's
            // PublishShot.
            try
            {
                // The vanilla shotgun flare overlay (#680) rides the same call, sized by the
                // weapon's own VanillaFlareScale, where 0 means no overlay.
                WeaponMuzzleFlash.Play(
                    gameObject,
                    Landmarks,
                    MuzzleFlashPrefabName,
                    forward,
                    Mathf.Max(0.01f, MuzzleFlashScale),
                    this,
                    playerHeldBy,
                    config.VanillaFlareScale);
            }
            catch (System.Exception e)
            {
                if (LogGate.Once("BetterArmory.WeaponVfx.muzzleFlash:" + ConfigId))
                {
                    Plugin.Log?.LogWarning(
                        $"[BetterArmory.WeaponVfx] Muzzle flash '{MuzzleFlashPrefabName}' on '{ConfigId}' threw: " +
                        $"{e.Message}; shots fire without it this round; check the prefab and its bundle.");
                    Plugin.Log?.LogDebug(e.ToString());
                }
            }

            // A rocket (#531) never enters the hitscan resolver or its impact effects: the shared
            // presentation above is the whole local shot, and the projectile carries the rest. The
            // owner feels it through the coded kick plus a big camera shake.
            if (rocket)
            {
                if (IsOwner && firedBy != null)
                {
                    WeaponRecoil.ApplyKick(firedBy, config);
                    HUDManager hud = HUDManager.Instance;
                    if (hud != null)
                        hud.ShakeCamera(ScreenShakeType.Big);
                }

                LaunchRocket(config, shotId, origin, forward);
                return;
            }

            if (config.FireMode == WeaponFireMode.GrenadeLauncherProjectile)
            {
                if (IsOwner && firedBy != null)
                {
                    WeaponRecoil.ApplyKick(firedBy, config);
                    HUDManager hud = HUDManager.Instance;
                    if (hud != null)
                        hud.ShakeCamera(ScreenShakeType.Small);
                }

                LaunchGrenadeRound(config, shotId, origin, forward);
                return;
            }

            if (config.FireMode == WeaponFireMode.NetProjectile)
            {
                if (IsOwner && firedBy != null)
                {
                    WeaponRecoil.ApplyKick(firedBy, config);
                    HUDManager hud = HUDManager.Instance;
                    if (hud != null)
                        hud.ShakeCamera(ScreenShakeType.Small);
                }

                LaunchNet(config, shotId, origin, forward);
                return;
            }

            uint seed = Y4NGZWeaponNet.DeriveSeed(NetworkObjectId, shotId);
            List<WeaponHit> hits = Y4NGZWeaponBallistics.ResolveShot(
                this, config, origin, forward, seed, spreadDegrees, firedBy, lgu);

            // Gate 4 reads `hits` for decals, impact bursts and debris — resolved once above so
            // those systems never re-trace the same shot.
            WeaponImpactEffects.PlayShotImpacts(
                hits,
                1f,
                config.AmmoType);

            if (IsOwner && firedBy != null)
                WeaponRecoil.ApplyKick(firedBy, config);
        }

        // -----------------------------------------------------------------------------------------
        // Rocket (#531)
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// The rocket side of a shot this peer has just applied, routed by
        /// <see cref="RocketRules.ResolveFireRole"/>: the server validates and spawns the real
        /// rocket (its own host-owner shot from <see cref="FireOnce"/>, or a client owner's shot
        /// from <see cref="OnRemoteShot"/>) and broadcasts Launch; a non-server owner shows a
        /// predicted rocket at once, from the spawn point the server resolves by the same rule
        /// (<see cref="ResolveRocketLaunch"/>: seat, then muzzle, then the aim fallback); anyone
        /// else waits for Launch. Isolated so a failure here can never stop the owner's
        /// <see cref="Y4NGZWeaponNet.PublishShot"/>, which is what carries a client's shot to the
        /// server in the first place.
        /// </summary>
        private void LaunchRocket(WeaponConfig config, uint shotId, Vector3 origin, Vector3 forward)
        {
            try
            {
                switch (RocketRules.ResolveFireRole(IsServer, IsOwner))
                {
                    case RocketFireRole.SpawnAuthoritativeAndBroadcast:
                        ServerLaunchRocket(config, shotId, origin, forward);
                        break;

                    case RocketFireRole.SpawnPredicted:
                        ResolveRocketLaunch(origin, forward, out Vector3 spawn, out Vector3 direction);
                        RocketProjectile.SpawnPredicted(
                            this, shotId, spawn, direction, config.Rocket ?? FallbackRocketTuning, playerHeldBy);
                        break;
                }
            }
            catch (System.Exception e)
            {
                if (LogGate.Every("BetterArmory.Rocket.launch", 30))
                    Plugin.Log?.LogWarning($"[Y4NGZRocket] '{ConfigId}' launch failed: {e}");
            }
        }

        /// <summary>
        /// Server only. Validates the holder and the claimed aim (<see cref="RocketRules.ValidateLaunch"/>),
        /// then spawns the authoritative rocket with the SERVER's tuning under a fresh server rocket
        /// id and broadcasts it. The shot id travels only so the owner can pair its predicted copy.
        /// A rejected launch spawns nothing; a client owner's predicted copy times out on its own.
        /// An enemy-held weapon has no player holder, so it never launches.
        /// </summary>
        private void ServerLaunchRocket(WeaponConfig config, uint shotId, Vector3 origin, Vector3 forward)
        {
            PlayerControllerB holder = playerHeldBy;
            Camera camera = holder != null ? holder.gameplayCamera : null;
            float now = Time.time;
            RocketLaunchVerdict verdict = RocketRules.ValidateLaunch(
                holderPresent: holder != null,
                isHeld: isHeld,
                isPocketed: isPocketed,
                holderDead: holder != null && holder.isPlayerDead,
                holderHoldsWeapon: holder != null && holder.currentlyHeldObjectServer == this,
                holderIsWeaponOwner: holder != null && holder.actualClientId == OwnerClientId,
                origin.x, origin.y, origin.z,
                forward.x, forward.y, forward.z,
                camera != null ? Vector3.Distance(origin, camera.transform.position) : float.PositiveInfinity,
                now - _lastRocketLaunchAt);
            if (verdict != RocketLaunchVerdict.Accept)
            {
                if (Time.unscaledTime >= _nextRocketRejectionLog)
                {
                    _nextRocketRejectionLog = Time.unscaledTime + 2f;
                    Plugin.Log?.LogMessage(
                        $"[Y4NGZRocket] rejected launch weapon={NetworkObjectId} shot={shotId} reason={verdict} " +
                        $"holder={(holder != null ? holder.actualClientId.ToString() : "none")} owner={OwnerClientId}");
                }
                return;
            }

            _lastRocketLaunchAt = now;
            ResolveRocketLaunch(origin, forward, out Vector3 spawn, out Vector3 direction);
            RocketTuning tuning = config.Rocket ?? FallbackRocketTuning;
            uint rocketId = RocketProjectile.SpawnAuthoritative(this, spawn, direction, tuning, holder);
            if (rocketId == 0u)
                return;
            RocketNet.PublishLaunch(
                NetworkObjectId, shotId, rocketId, spawn, direction,
                tuning.SpeedMetersPerSecond, tuning.GravityMetersPerSecondSquared, tuning.MaxFlightSeconds,
                holder.actualClientId);
        }

        private void LaunchGrenadeRound(WeaponConfig config, uint shotId, Vector3 origin, Vector3 forward)
        {
            try
            {
                switch (RocketRules.ResolveFireRole(IsServer, IsOwner))
                {
                    case RocketFireRole.SpawnAuthoritativeAndBroadcast:
                        ServerLaunchGrenadeRound(config, shotId, origin, forward);
                        break;

                    case RocketFireRole.SpawnPredicted:
                        ResolveGrenadeLaunch(origin, forward, out Vector3 spawn, out Vector3 direction);
                        GrenadeLauncherProjectile.SpawnPredicted(
                            this, shotId, spawn, direction, config.GrenadeLauncher ?? FallbackGrenadeLauncherTuning, playerHeldBy);
                        break;
                }
            }
            catch (System.Exception e)
            {
                if (LogGate.Every("BetterArmory.GL.launch", 30))
                    Plugin.Log?.LogWarning($"[Y4NGZGL] '{ConfigId}' launch failed: {e}");
            }
        }

        private void ServerLaunchGrenadeRound(WeaponConfig config, uint shotId, Vector3 origin, Vector3 forward)
        {
            PlayerControllerB holder = playerHeldBy;
            Camera camera = holder != null ? holder.gameplayCamera : null;
            float now = Time.time;
            RocketLaunchVerdict verdict = GrenadeLauncherRules.ValidateLaunch(
                holderPresent: holder != null,
                isHeld: isHeld,
                isPocketed: isPocketed,
                holderDead: holder != null && holder.isPlayerDead,
                holderHoldsWeapon: holder != null && holder.currentlyHeldObjectServer == this,
                holderIsWeaponOwner: holder != null && holder.actualClientId == OwnerClientId,
                origin.x, origin.y, origin.z,
                forward.x, forward.y, forward.z,
                camera != null ? Vector3.Distance(origin, camera.transform.position) : float.PositiveInfinity,
                now - _lastGrenadeLaunchAt);
            if (verdict != RocketLaunchVerdict.Accept)
            {
                if (Time.unscaledTime >= _nextRocketRejectionLog)
                {
                    _nextRocketRejectionLog = Time.unscaledTime + 2f;
                    Plugin.Log?.LogMessage(
                        $"[Y4NGZGL] rejected launch weapon={NetworkObjectId} shot={shotId} reason={verdict} " +
                        $"holder={(holder != null ? holder.actualClientId.ToString() : "none")} owner={OwnerClientId}");
                }
                return;
            }

            _lastGrenadeLaunchAt = now;
            ResolveGrenadeLaunch(origin, forward, out Vector3 spawn, out Vector3 direction);
            GrenadeLauncherTuning tuning = config.GrenadeLauncher ?? FallbackGrenadeLauncherTuning;
            uint grenadeId = GrenadeLauncherProjectile.SpawnAuthoritative(this, spawn, direction, tuning, holder);
            if (grenadeId == 0u)
                return;
            GrenadeLauncherNet.PublishLaunch(
                NetworkObjectId, shotId, grenadeId, spawn, direction,
                tuning.SpeedMetersPerSecond, tuning.GravityMetersPerSecondSquared,
                tuning.ArmingDistanceMeters, tuning.FallbackFuseSeconds, tuning.MaxFlightSeconds,
                holder.actualClientId);
        }

        private void ResolveGrenadeLaunch(Vector3 origin, Vector3 forward, out Vector3 spawn, out Vector3 direction)
        {
            Vector3 aim = forward.sqrMagnitude > 1e-6f ? forward.normalized : transform.forward;
            int mask = StartOfRound.Instance != null
                ? StartOfRound.Instance.collidersAndRoomMaskAndDefault
                : Physics.DefaultRaycastLayers;

            Transform muzzle = FindRocketMuzzle();
            bool muzzleUsable = GrenadeLauncherRules.UsesSpawnAnchor(
                muzzle != null, muzzle != null ? Vector3.Distance(muzzle.position, origin) : float.PositiveInfinity);
            Vector3 candidate = muzzleUsable
                ? muzzle.position
                : origin + aim * GrenadeLauncherRules.FallbackSpawnForwardMeters;
            bool blocked = Physics.Linecast(origin, candidate, mask, QueryTriggerInteraction.Ignore);
            spawn = blocked ? origin : candidate;

            Vector3 target = Physics.Raycast(
                    origin, aim, out RaycastHit hit, GrenadeLauncherRules.AimProbeRangeMeters, mask, QueryTriggerInteraction.Ignore)
                ? hit.point
                : origin + aim * GrenadeLauncherRules.AimProbeRangeMeters;

            Vector3 corrected = target - spawn;
            direction = corrected.sqrMagnitude > 1e-6f
                && GrenadeLauncherRules.AcceptsAimCorrection(Vector3.Angle(aim, corrected))
                    ? corrected.normalized
                    : aim;
        }

        private void LaunchNet(WeaponConfig config, uint shotId, Vector3 origin, Vector3 forward)
        {
            try
            {
                switch (RocketRules.ResolveFireRole(IsServer, IsOwner))
                {
                    case RocketFireRole.SpawnAuthoritativeAndBroadcast:
                        ServerLaunchNet(config, shotId, origin, forward);
                        break;

                    case RocketFireRole.SpawnPredicted:
                        ResolveNetLaunch(origin, forward, out Vector3 spawn, out Vector3 direction);
                        NetProjectile.SpawnPredicted(
                            this, shotId, spawn, direction, config.NetGun ?? FallbackNetGunTuning, playerHeldBy);
                        break;
                }
            }
            catch (System.Exception e)
            {
                if (LogGate.Every("BetterArmory.NetGun.launch", 30))
                    Plugin.Log?.LogWarning($"[Y4NGZNetGun] '{ConfigId}' launch failed: {e}");
            }
        }

        private void ServerLaunchNet(WeaponConfig config, uint shotId, Vector3 origin, Vector3 forward)
        {
            PlayerControllerB holder = playerHeldBy;
            Camera camera = holder != null ? holder.gameplayCamera : null;
            float now = Time.time;
            RocketLaunchVerdict verdict = NetGunRules.ValidateLaunch(
                holderPresent: holder != null,
                isHeld: isHeld,
                isPocketed: isPocketed,
                holderDead: holder != null && holder.isPlayerDead,
                holderHoldsWeapon: holder != null && holder.currentlyHeldObjectServer == this,
                holderIsWeaponOwner: holder != null && holder.actualClientId == OwnerClientId,
                origin.x, origin.y, origin.z,
                forward.x, forward.y, forward.z,
                camera != null ? Vector3.Distance(origin, camera.transform.position) : float.PositiveInfinity,
                now - _lastNetLaunchAt);
            if (verdict != RocketLaunchVerdict.Accept)
            {
                if (Time.unscaledTime >= _nextRocketRejectionLog)
                {
                    _nextRocketRejectionLog = Time.unscaledTime + 2f;
                    Plugin.Log?.LogMessage(
                        $"[Y4NGZNetGun] rejected launch weapon={NetworkObjectId} shot={shotId} reason={verdict} " +
                        $"holder={(holder != null ? holder.actualClientId.ToString() : "none")} owner={OwnerClientId}");
                }
                return;
            }

            _lastNetLaunchAt = now;
            ResolveNetLaunch(origin, forward, out Vector3 spawn, out Vector3 direction);
            NetGunTuning tuning = config.NetGun ?? FallbackNetGunTuning;
            uint netId = NetProjectile.SpawnAuthoritative(this, spawn, direction, tuning, holder);
            if (netId == 0u)
                return;
            NetGunNet.PublishLaunch(
                NetworkObjectId, shotId, netId, spawn, direction,
                tuning.SpeedMetersPerSecond, tuning.GravityMetersPerSecondSquared,
                tuning.MaxRangeMeters, holder.actualClientId);
        }

        /// <summary>
        /// The net's gameplay spawn and direction: <see cref="NetGunRules.SpawnForwardMeters"/> ahead of
        /// the aim origin (the origin itself when a wall is closer), aimed at what the crosshair hits.
        /// No model part moves it; each peer draws the net from its own muzzle (<see cref="NetProjectile"/>).
        /// </summary>
        private void ResolveNetLaunch(Vector3 origin, Vector3 forward, out Vector3 spawn, out Vector3 direction)
        {
            Vector3 aim = forward.sqrMagnitude > 1e-6f ? forward.normalized : transform.forward;
            int mask = StartOfRound.Instance != null
                ? StartOfRound.Instance.collidersAndRoomMaskAndDefault
                : Physics.DefaultRaycastLayers;

            Vector3 candidate = origin + aim * NetGunRules.SpawnForwardMeters;
            bool blocked = Physics.Linecast(origin, candidate, mask, QueryTriggerInteraction.Ignore);
            spawn = blocked ? origin : candidate;

            Vector3 target = Physics.Raycast(
                    origin, aim, out RaycastHit hit, NetGunRules.DefaultRangeMeters, mask, QueryTriggerInteraction.Ignore)
                ? hit.point
                : origin + aim * NetGunRules.DefaultRangeMeters;

            Vector3 corrected = target - spawn;
            direction = corrected.sqrMagnitude > 1e-6f
                && GrenadeLauncherRules.AcceptsAimCorrection(Vector3.Angle(aim, corrected))
                    ? corrected.normalized
                    : aim;
        }

        /// <summary>
        /// Where the rocket leaves from and where it goes. It leaves from the world model's
        /// <c>RocketSeat</c> (the seated rocket's nose, the projectile's pivot), else its
        /// <c>Muzzle</c>, whichever is first found and plausibly close to the aim origin, otherwise
        /// from just ahead of the aim origin; and from the aim origin itself when anything solid
        /// lies between the aim origin and that point (<see cref="RocketRules.ResolveSpawnSource"/>).
        /// It flies from there at the point under the crosshair (the first world hit within
        /// <see cref="RocketRules.AimProbeRangeMeters"/>, or the end of that range), unless that
        /// bends the raw aim more than <see cref="RocketRules.MaxAimCorrectionDegrees"/>, as it does
        /// at point-blank range. The server and a client owner's predicted copy both resolve here,
        /// in the same frame as the prop's FireOut trigger, before the Animator moves the seat.
        /// </summary>
        private void ResolveRocketLaunch(Vector3 origin, Vector3 forward, out Vector3 spawn, out Vector3 direction)
        {
            Vector3 aim = forward.sqrMagnitude > 1e-6f ? forward.normalized : transform.forward;
            int mask = StartOfRound.Instance != null
                ? StartOfRound.Instance.collidersAndRoomMaskAndDefault
                : Physics.DefaultRaycastLayers;

            Transform seat = FindRocketSeat();
            bool seatUsable = RocketRules.UsesSpawnAnchor(
                seat != null, seat != null ? Vector3.Distance(seat.position, origin) : float.PositiveInfinity);
            Transform muzzle = seatUsable ? null : FindRocketMuzzle();
            bool muzzleUsable = RocketRules.UsesSpawnAnchor(
                muzzle != null, muzzle != null ? Vector3.Distance(muzzle.position, origin) : float.PositiveInfinity);

            RocketSpawnSource source = RocketRules.ResolveSpawnCandidate(seatUsable, muzzleUsable);
            Vector3 candidate = source == RocketSpawnSource.Seat ? seat.position
                : source == RocketSpawnSource.Muzzle ? muzzle.position
                : origin + aim * RocketRules.FallbackSpawnForwardMeters;
            bool pathBlocked = Physics.Linecast(origin, candidate, mask, QueryTriggerInteraction.Ignore);
            spawn = RocketRules.ResolveSpawnSource(source, pathBlocked) == RocketSpawnSource.AimOrigin
                ? origin
                : candidate;

            Vector3 target = Physics.Raycast(
                    origin, aim, out RaycastHit hit, RocketRules.AimProbeRangeMeters, mask, QueryTriggerInteraction.Ignore)
                ? hit.point
                : origin + aim * RocketRules.AimProbeRangeMeters;

            Vector3 corrected = target - spawn;
            direction = corrected.sqrMagnitude > 1e-6f
                && RocketRules.AcceptsAimCorrection(Vector3.Angle(aim, corrected))
                    ? corrected.normalized
                    : aim;
        }

        /// <summary>The world model's <c>Muzzle</c> child, found by exact name and cached. Searched
        /// again on the next launch while missing, since the model is mounted after spawn.</summary>
        private Transform FindRocketMuzzle()
        {
            if (_rocketMuzzle == null)
                _rocketMuzzle = WeaponPropAnimation.FindDescendantByExactName(transform, RocketMuzzleName);
            return _rocketMuzzle;
        }

        /// <summary>The world model's <c>RocketSeat</c> (Root/Rocket/RocketSeat), found by exact
        /// name and cached like <see cref="FindRocketMuzzle"/>. The first-person prop lives under
        /// the player's arms, not under this item, so this is always the world model's seat.</summary>
        private Transform FindRocketSeat()
        {
            if (_rocketSeat == null)
                _rocketSeat = WeaponPropAnimation.FindDescendantByExactName(transform, WeaponPropAnimation.RocketSeatName);
            return _rocketSeat;
        }

        /// <summary>The asset set's <see cref="WeaponModelAssetSet.SeatNodeNames"/>, looked up on
        /// first use and cached, a weapon without seat nodes included.</summary>
        private string[] SeatNodeNames
        {
            get
            {
                if (!_seatNodeNamesResolved)
                {
                    _seatNodeNames = WeaponModelRuntimeAssets.ById(ConfigId)?.SeatNodeNames;
                    _seatNodeNamesResolved = true;
                }
                return _seatNodeNames;
            }
        }

        /// <summary>
        /// Every frame on every peer, and at the shot itself: the round seated in the weapon, the
        /// renderers under its <see cref="SeatNodeNames"/>, on the world model and, for the local
        /// holder, on the first-person prop. Both hide the moment the round is fired. The RPG-7
        /// has its own rule (<see cref="UpdateRocketSeat"/>); any other weapon with seat nodes (the
        /// Net Gun's corner weights) shows them while a round is loaded or a reload runs. A weapon
        /// without seat nodes returns after the lookup.
        /// </summary>
        private void UpdateSeat()
        {
            WeaponConfig config = _config;
            if (config == null)
                return;

            if (config.FireMode == WeaponFireMode.RocketProjectile)
            {
                UpdateRocketSeat();
                return;
            }

            string[] seatNodes = SeatNodeNames;
            if (seatNodes == null)
                return;

            bool seated = Magazine > 0 || IsReloading;
            SetWorldSeatVisible(seatNodes, seated);
            if (playerHeldBy != null && playerHeldBy == GameNetworkManager.Instance?.localPlayerController)
                WeaponFirstPersonAnimation.SetPropSeatVisible(this, seatNodes, seated);
        }

        /// <summary>
        /// RPG-7 only, from <see cref="UpdateSeat"/>. The world model's seated
        /// rocket shows while one is loaded and, during a reload, only from the beat where the
        /// third-person left hand brings it to the muzzle (<see cref="WeaponCatalog.RocketSeatSeconds"/>
        /// of clip time, <see cref="RocketRules.IsWorldRocketSeated"/>), so it never floats back on its
        /// own. While it shows, the world prop is also kept off its rocket-out <c>FireOut</c> pose
        /// (<see cref="WeaponPropAnimation.EnsureLauncherRocketSeated"/>), which would otherwise draw
        /// the seated rocket inside the holder after a lost reload trigger. The local first-person
        /// prop shows it for the whole reload. Both hide the moment it is fired. Each flip, and each
        /// pose correction, prints one Info receipt; an unchanged frame costs a few comparisons.
        /// </summary>
        private void UpdateRocketSeat()
        {
            string[] seatNodes = SeatNodeNames;
            bool seated = Magazine > 0 || IsReloading || ReloadInFlight;
            float now = Time.time;
            bool seatVisible = RocketRules.IsWorldRocketSeated(
                Magazine, IsReloading, _rocketReloadStartedAt, _rocketReloadSpeed, now,
                WeaponCatalog.RocketSeatSeconds);
            if (seatNodes != null)
                SetWorldSeatVisible(seatNodes, seatVisible);

            bool corrected = false;
            WeaponPropAnimation prop = _propAnimation;
            if (prop != null)
            {
                float clipSeconds = _rocketReloadStartedAt >= 0f
                    ? (now - _rocketReloadStartedAt) * Mathf.Max(_rocketReloadSpeed, RocketRules.MinSeatPlaybackSpeed)
                    : 0f;
                corrected = prop.EnsureLauncherRocketSeated(seatVisible, IsReloading, clipSeconds);
            }

            if (corrected || !_rocketSeatLoggedKnown || _rocketSeatLoggedVisible != seatVisible)
            {
                _rocketSeatLoggedKnown = true;
                _rocketSeatLoggedVisible = seatVisible;
                LogRocketSeat(seatVisible, corrected, now, prop);
            }

            if (seatNodes != null && playerHeldBy != null
                && playerHeldBy == GameNetworkManager.Instance?.localPlayerController)
                WeaponFirstPersonAnimation.SetPropSeatVisible(this, seatNodes, seated);
        }

        /// <summary>
        /// Show or hide the world model's seated round: every renderer under its
        /// <paramref name="seatNodes"/> (<see cref="WeaponPropAnimation.FindSeatRenderers"/>). Uses
        /// <see cref="Renderer.forceRenderingOff"/>, not <c>enabled</c>, so it composes with
        /// vanilla's pocketing and the first-person hide of the held model, which both write
        /// <c>enabled</c> and restore it later. The full state is written only when
        /// <paramref name="visible"/> flips or the renderers were just resolved. On any other frame
        /// only the hide direction is repaired: while hidden, a renderer some other writer turned
        /// back on is forced off again. Showing is never re-applied, because Y4NGZUpgrades' Camo
        /// Shell cloak hides a cloaked holder's item renderers through the same flag on observers
        /// and must win. While the seat is not found (the model mounts after spawn) it is searched
        /// for again at most every <see cref="SeatRetrySeconds"/>; a model without the seat nodes
        /// therefore costs one hierarchy walk per interval and is otherwise ignored.
        /// </summary>
        private void SetWorldSeatVisible(string[] seatNodes, bool visible)
        {
            bool resolved = false;
            if (_seatRenderers == null)
            {
                float now = Time.unscaledTime;
                if (now < _seatRetryAt)
                    return;
                _seatRenderers = WeaponPropAnimation.FindSeatRenderers(transform, seatNodes);
                if (_seatRenderers == null)
                {
                    _seatRetryAt = now + SeatRetrySeconds;
                    return;
                }
                resolved = true;
            }

            if (resolved || visible != _seatWantedVisible)
            {
                _seatWantedVisible = visible;
                WeaponPropAnimation.ApplySeatVisible(_seatRenderers, visible);
            }
            else if (!visible)
            {
                WeaponPropAnimation.ApplySeatVisible(_seatRenderers, false);
            }
        }

        /// <summary>RPG-7 only: the world seat receipt <see cref="UpdateRocketSeat"/> prints on a
        /// flip or a pose correction, at Info so a default BepInEx profile shows it.</summary>
        private void LogRocketSeat(bool seatVisible, bool corrected, float now, WeaponPropAnimation prop)
        {
            PlayerControllerB local = GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.localPlayerController
                : null;
            string peer = playerHeldBy == null ? "unheld" : playerHeldBy == local ? "owner" : "observer";
            System.Globalization.CultureInfo invariant = System.Globalization.CultureInfo.InvariantCulture;
            string sinceReload = _rocketReloadStartedAt >= 0f
                ? (now - _rocketReloadStartedAt).ToString("0.00", invariant)
                : "-";
            Plugin.Log?.LogInfo(
                $"[Y4NGZRocket] seat visible={seatVisible} weapon={NetworkObjectId} peer={peer} " +
                $"magazine={Magazine} reloading={IsReloading} sinceReload={sinceReload} " +
                $"speed={_rocketReloadSpeed.ToString("0.00", invariant)} corrected={corrected} " +
                (prop != null ? prop.DescribeRocketSeat(_seatRenderers) : "prop=none"));
        }

        private void PlayShotAudio(WeaponConfig config)
        {
            // Its own source, because the per-shot pitch below applies to every one-shot a source
            // plays: on the shared item source it carried into the pump, the reload cues and the
            // drop that followed (#473).
            if (_shotAudio == null)
                _shotAudio = WeaponSoundRegistry.AddShotSource(gameObject);

            AudioClip shot = PickFireClip(out bool shotAuthored);
            if (_shotAudio != null && shot != null)
            {
                _shotAudio.pitch = Random.Range(0.94f, 1.06f);
                _shotAudio.PlayOneShot(shot, ClipVolume(shotAuthored));
                WalkieTalkie.TransmitOneShotAudio(_shotAudio, shot, 0.85f);
            }

            // Deliberately outside the clip check. Enemies react to the shot, not to whether this
            // build happened to have a sample for it — gating the noise on the audio would make a
            // silent weapon also invisible to the AI, which is a gameplay bug, not a missing asset.
            RoundManager.Instance?.PlayAudibleNoise(
                transform.position,
                config.ShotNoiseRange,
                config.ShotNoiseLoudness,
                0,
                isInElevator && StartOfRound.Instance != null && StartOfRound.Instance.hangarDoorsClosed,
                1840);
        }

        /// <summary>
        /// Replays the source weapon clip's mechanical audio events. The generated first-person prop
        /// clips intentionally contain curves only, and the source FPSWeaponSound component is not
        /// shipped, so leaving this implicit drops the Kar98K's bolt cycle even while the bolt and
        /// hands visibly move. ApplyShot runs on every client, which gives these spatial one-shots the
        /// same local/remote behavior as the gunshot without another network message.
        ///
        /// Per-shot tracking (#680 D15). A weapon whose config declares
        /// <see cref="WeaponConfig.FireMechanicalRefireHoldSeconds"/> plays its mechanical cues, and
        /// any weapon its <see cref="FireFollowThroughClip"/> (#680 D14), on dedicated voices rather
        /// than untracked one-shots, so the next shot can end them: it cancels every earlier cue not
        /// yet due and fades every earlier voice still playing over
        /// <see cref="WeaponFireCadence.RefireFadeSeconds"/>, starting no sooner than that slot's hold
        /// after its own shot (the follow-through holds 0). A Kar98K shot at the 0.967 s gate so fades
        /// the previous Open at once, lets the previous Close keep its bolt lock (1.01-1.03 s) and
        /// cancels the previous settle. Every peer applies the rule to the shots it replays. Every
        /// other weapon keeps the untracked one-shots, which overlap the next shot's.
        /// </summary>
        private void PlayFireMechanicalAudio()
        {
            WeaponConfig config = Config;
            float[] holds = config != null ? config.FireMechanicalRefireHoldSeconds : null;
            bool hasMechanical = FireMechanicalClips != null && FireMechanicalClips.Length > 0;
            AudioClip followThrough = FireFollowThroughClip;
            if (!hasMechanical && followThrough == null)
                return;

            int shot = 0;
            float shotTime = Time.time;
            if ((hasMechanical && holds != null) || followThrough != null)
            {
                shot = ++_fireCueShot;
                ReleaseEarlierFireCues(shotTime);
            }

            if (hasMechanical)
            {
                for (int i = 0; i < FireMechanicalClips.Length; i++)
                {
                    AudioClip clip = FireMechanicalClips[i];
                    if (clip == null)
                        continue;

                    float delay = FireMechanicalClipDelaySeconds != null
                        && i < FireMechanicalClipDelaySeconds.Length
                            ? Mathf.Max(0f, FireMechanicalClipDelaySeconds[i])
                            : 0f;
                    if (holds != null)
                        ScheduleFireCue(shot, shotTime, clip, delay, WeaponFireCadence.RefireHoldSeconds(holds, i), i,
                            ClipVolume(ApplyAuthoredGainToFireMechanicalClips));
                    else if (delay <= 0f)
                        PlayLocalClip(clip, ClipVolume(ApplyAuthoredGainToFireMechanicalClips));
                    else
                        StartCoroutine(PlayFireMechanicalClipAfterDelay(clip, delay));
                }
            }

            if (followThrough != null)
                ScheduleFireCue(shot, shotTime, followThrough, Mathf.Max(0f, FireFollowThroughDelaySeconds), 0f,
                    FollowThroughSlot, ClipVolume(false));
        }

        private IEnumerator PlayFireMechanicalClipAfterDelay(AudioClip clip, float delaySeconds)
        {
            yield return new WaitForSeconds(delaySeconds);
            PlayLocalClip(clip, ClipVolume(ApplyAuthoredGainToFireMechanicalClips));
        }

        /// <summary>Every peer, at a tracked shot: cancels each earlier cue that is not due
        /// yet and schedules the fade of each earlier voice still playing. A cue already due whose
        /// coroutine resumes later this frame fades itself in <see cref="PlayFireCue"/>, since its shot
        /// is no longer the latest; one whose coroutine Unity stopped is simply forgotten.</summary>
        private void ReleaseEarlierFireCues(float now)
        {
            for (int i = 0; i < _pendingFireCues.Count; i++)
            {
                PendingFireCue pending = _pendingFireCues[i];
                float sinceShot = now - pending.ShotTime;
                if (!WeaponFireCadence.RefireCancelsPendingCue(sinceShot, pending.Delay))
                    continue;

                if (pending.Routine != null)
                    StopCoroutine(pending.Routine);
            }
            _pendingFireCues.Clear();

            if (_fireCueVoices == null)
                return;
            for (int i = 0; i < _fireCueVoices.Count; i++)
            {
                FireCueVoice voice = _fireCueVoices[i];
                if (!voice.FadeScheduled && voice.Source != null && voice.Source.isPlaying)
                    ScheduleFireCueFade(voice, now);
            }
        }

        /// <summary>Drops a follow-through still waiting for its delay when the gun leaves the
        /// hands — pocket, drop, despawn — so a settle never plays after it. The mechanical cues and
        /// any fade already scheduled run on.</summary>
        private void CancelPendingFireFollowThrough()
        {
            for (int i = _pendingFireCues.Count - 1; i >= 0; i--)
            {
                PendingFireCue pending = _pendingFireCues[i];
                if (pending.Slot != FollowThroughSlot)
                    continue;

                if (pending.Routine != null)
                    StopCoroutine(pending.Routine);
                _pendingFireCues.RemoveAt(i);
            }
        }

        private void ScheduleFireCue(
            int shot, float shotTime, AudioClip clip, float delay, float hold, int slot, float volume)
        {
            if (delay <= 0f)
            {
                PlayFireCue(shot, shotTime, clip, hold, volume);
                return;
            }

            var pending = new PendingFireCue
            {
                Shot = shot,
                ShotTime = shotTime,
                Clip = clip,
                Delay = delay,
                Hold = hold,
                Slot = slot,
                Volume = volume,
            };
            _pendingFireCues.Add(pending);
            pending.Routine = StartCoroutine(PlayFireCueAfterDelay(pending));
        }

        private IEnumerator PlayFireCueAfterDelay(PendingFireCue pending)
        {
            yield return new WaitForSeconds(pending.Delay);
            _pendingFireCues.Remove(pending);
            PlayFireCue(pending.Shot, pending.ShotTime, pending.Clip, pending.Hold, pending.Volume);
        }

        /// <summary>Plays one tracked cue on a dedicated voice parented to the host
        /// <see cref="PlayLocalClip"/> would use now (the held Foley emitter, else the item root) with
        /// that host source's bus and attenuation. A one-shot on its own source, so the authored gain
        /// above 1 survives and a fade (the source's volume) touches this cue alone, never the shared
        /// Foley source the reload, safety and dry-fire cues play on.</summary>
        private void PlayFireCue(int shot, float shotTime, AudioClip clip, float hold, float volume)
        {
            bool held = isHeld && !isPocketed && playerHeldBy != null;
            Transform host;
            AudioSource reference;
            if (held)
            {
                HeldFoleyEmitter emitter = EnsureHeldFoley();
                reference = emitter.PrepareVoiceHost(clip.length);
                host = emitter.transform;
            }
            else
            {
                if (_audio == null)
                    _audio = GetComponent<AudioSource>();
                reference = _audio;
                host = transform;
            }

            if (reference == null)
                return;

            FireCueVoice voice = AcquireFireCueVoice();
            AudioSource source = voice.Source;
            Transform voiceTransform = source.transform;
            if (voiceTransform.parent != host)
                voiceTransform.SetParent(host, worldPositionStays: false);
            voiceTransform.localPosition = Vector3.zero;
            CopyFireCueVoiceSettings(reference, source);

            voice.Generation++;
            voice.ShotTime = shotTime;
            voice.Hold = hold;
            voice.StartedAt = Time.time;
            voice.FadeScheduled = false;
            source.volume = 1f;
            source.PlayOneShot(clip, volume);

            // Came due on the frame of a refire (its coroutine resumes after the shot): the same rule
            // as a voice that was already playing.
            if (shot != _fireCueShot)
                ScheduleFireCueFade(voice, Time.time);
        }

        /// <summary>A free voice, a new one while fewer than <see cref="FireCueVoiceCount"/> exist,
        /// else the oldest stolen. A voice being faded is still playing, so it is not reused until its
        /// fade stops it.</summary>
        private FireCueVoice AcquireFireCueVoice()
        {
            _fireCueVoices ??= new List<FireCueVoice>(FireCueVoiceCount);
            FireCueVoice oldest = null;
            for (int i = 0; i < _fireCueVoices.Count; i++)
            {
                FireCueVoice voice = _fireCueVoices[i];
                if (voice.Source == null)
                {
                    voice.Source = CreateFireCueVoiceSource();
                    return voice;
                }
                if (!voice.Source.isPlaying)
                    return voice;
                if (oldest == null || voice.StartedAt < oldest.StartedAt)
                    oldest = voice;
            }

            if (_fireCueVoices.Count < FireCueVoiceCount)
            {
                var created = new FireCueVoice { Source = CreateFireCueVoiceSource() };
                _fireCueVoices.Add(created);
                return created;
            }

            oldest.Source.Stop();
            return oldest;
        }

        private AudioSource CreateFireCueVoiceSource()
        {
            var voice = new GameObject("Y4NGZ_FireCueVoice");
            voice.transform.SetParent(transform, worldPositionStays: false);
            AudioSource source = voice.AddComponent<AudioSource>();
            source.playOnAwake = false;
            return source;
        }

        /// <summary>The host source's routing and attenuation, so a voice sounds where and how
        /// <see cref="PlayLocalClip"/> would have played the cue. Volume stays per voice.</summary>
        private static void CopyFireCueVoiceSettings(AudioSource from, AudioSource to)
        {
            to.outputAudioMixerGroup = from.outputAudioMixerGroup;
            to.spatialBlend = from.spatialBlend;
            to.rolloffMode = from.rolloffMode;
            if (from.rolloffMode == AudioRolloffMode.Custom)
                to.SetCustomCurve(AudioSourceCurveType.CustomRolloff,
                    from.GetCustomCurve(AudioSourceCurveType.CustomRolloff));
            to.minDistance = from.minDistance;
            to.maxDistance = from.maxDistance;
            to.dopplerLevel = from.dopplerLevel;
            to.spread = from.spread;
            to.pitch = from.pitch;
        }

        /// <summary>Schedules the refire fade of an earlier shot's voice: it starts
        /// <see cref="WeaponFireCadence.RefireFadeDelaySeconds"/> from <paramref name="now"/>.</summary>
        private void ScheduleFireCueFade(FireCueVoice voice, float now)
        {
            float sinceShot = now - voice.ShotTime;
            float delay = WeaponFireCadence.RefireFadeDelaySeconds(voice.Hold, sinceShot);
            voice.FadeScheduled = true;
            StartCoroutine(FadeFireCueVoice(voice, voice.Generation, delay));
        }

        /// <summary>Per-frame volume ramp to 0 over <see cref="WeaponFireCadence.RefireFadeSeconds"/>,
        /// then Stop. Abandoned untouched once the voice has been replayed (its generation moved on);
        /// a voice that finished before its fade was due needs nothing.</summary>
        private IEnumerator FadeFireCueVoice(FireCueVoice voice, int generation, float delay)
        {
            if (delay > 0f)
                yield return new WaitForSeconds(delay);

            AudioSource source = voice.Source;
            float fadeStart = Time.time;
            float from = source != null ? source.volume : 0f;
            while (voice.Generation == generation && source != null && source.isPlaying)
            {
                float gain = WeaponFireCadence.RefireFadeGain(Time.time - fadeStart);
                if (gain <= 0f)
                {
                    source.Stop();
                    break;
                }
                source.volume = from * gain;
                yield return null;
            }
        }

        private const int FireCueVoiceCount = 4;
        /// <summary>The <see cref="PendingFireCue.Slot"/> of the follow-through; mechanical slots are
        /// their index in <see cref="FireMechanicalClips"/>.</summary>
        private const int FollowThroughSlot = -1;

        /// <summary>A tracked cue waiting for its delay (#680 D15).</summary>
        private sealed class PendingFireCue
        {
            internal int Shot;
            internal float ShotTime;
            internal AudioClip Clip;
            internal float Delay;
            internal float Hold;
            internal int Slot;
            internal float Volume;
            internal Coroutine Routine;
        }

        /// <summary>One dedicated fire-cue voice: its own AudioSource on a child object, re-parented
        /// at each play, and the shot it last played.</summary>
        private sealed class FireCueVoice
        {
            internal AudioSource Source;
            /// <summary>Bumped at every play, so a fade scheduled for an earlier cue never touches a
            /// later one.</summary>
            internal int Generation;
            internal float ShotTime;
            internal float Hold;
            internal float StartedAt;
            internal bool FadeScheduled;
        }

        /// <summary>A shot published by another client. Resolves cosmetics everywhere and — on the
        /// server — the authoritative enemy damage.</summary>
        internal void OnRemoteShot(
            uint shotId, Vector3 origin, Vector3 forward, float spreadDegrees, LguShotModifiers lgu)
        {
            // The owner already applied this locally before publishing. Applying it again would
            // double the damage and double the audio.
            if (IsOwner && shotId == _lastAppliedShotId)
                return;

            // A melee swing (#675) never shoots: a shot message naming one is stale or forged, and
            // must not reach ApplyShot.
            if (IsMeleeSwingWeapon)
                return;

            // An extinguisher (#675) never shoots either: a shot naming one must not spend its charge.
            if (IsExtinguisherWeapon)
                return;

            if (IsRiotShieldWeapon)
                return;

            // A trigger-only weapon (#543) never spends a round, as in FireOnce.
            if (Config?.TriggerOnly != true)
                Magazine = Mathf.Max(0, Magazine - 1);
            ApplyShot(shotId, origin, forward, spreadDegrees, playerHeldBy, lgu);
        }

        // -----------------------------------------------------------------------------------------
        // Reload and safety
        // -----------------------------------------------------------------------------------------

        /// <summary>Left = safety, right = reload. Mirrors vanilla's shotgun so the controls a
        /// player already learned still apply, but with the config's magazine size rather than
        /// vanilla's hardcoded 2.</summary>
        public override void ItemInteractLeftRight(bool right)
        {
            base.ItemInteractLeftRight(right);
            if (playerHeldBy == null)
                return;

            // Chainsaw (#531): only the reload key pulls the starter cord. Q never toggles a safety
            // (the saw has none), and neither E nor the no-keybind fallback that lets E reload a gun
            // may pull. The Item's syncInteractLRFunction is off for the saw, so this runs on the
            // pressing client only and the pull travels through ChainsawNet.
            if (Chainsaw != null)
            {
                if (right && IsOwner && WeaponReloadInput.IsReloadKeyDispatch)
                    Chainsaw.LocalRequestPull();
                return;
            }

            // Melee swing (#675): no safety and no reload, so Q, E and R do nothing. The Item's
            // syncInteractLRFunction is off for it, so this returns on the pressing client only.
            if (IsMeleeSwingWeapon)
                return;

            // Extinguisher (#675): no safety and no reload, so Q, E and R do nothing. The Item's
            // syncInteractLRFunction is off for it, so this returns on the pressing client only.
            if (IsExtinguisherWeapon)
                return;

            if (IsRiotShieldWeapon)
            {
                if (!right && IsOwner && RiotShield != null)
                    RiotShield.LocalBash();
                return;
            }

            // Trigger-only weapons (#543): no safety and no reload, so Q, E and R do nothing. The Item's
            // syncInteractLRFunction is off for them, so this returns on the pressing client only.
            if (Config?.TriggerOnly == true)
                return;

            if (!right)
            {
                ToggleSafety();
                return;
            }

            // Reload lives on its own key now (default [R]) — see WeaponReloadInput. The owner only
            // reloads from a dispatch of that key; remote clients still run this branch off the
            // interact-LR RPC, where BeginReload is an owner-gated no-op anyway.
            if (IsOwner && !WeaponReloadInput.AcceptRightInteractReload)
                return;

            WeaponConfig config = Config;
            // A weapon that cannot reload (#675, the Extinguisher) refuses this route too.
            if (config != null && !WeaponReloadGate.AllowsInteractReload(config.CanReload))
                return;
            int capacity = config != null ? config.MagazineSize : 1;
            // Both terms, matching the fire path and BeginReload: ApplyShot clears IsReloading on
            // every client, so a shot resolved mid-reload leaves it false while the routine runs.
            if (!IsReloading && !ReloadInFlight && Magazine < capacity)
                BeginReload();
        }

        private void ToggleSafety()
        {
            SafetyOn = !SafetyOn;
            SetBodyTrigger("SwitchGunSafety");
            PlayLocalClip(SafetyOn ? SafetyOnClip : SafetyOffClip, 1f);

            if (!IsOwner)
                return;

            // ChangeControlTipMultiple puts "Drop X : [G]" on line 0 and tooltip i on line i+1, so
            // the last tooltip lands on line toolTips.Length. Guarded because ChangeControlTip
            // indexes controlTipLines without a bounds check of its own.
            HUDManager hud = HUDManager.Instance;
            int line = itemProperties != null && itemProperties.toolTips != null
                ? itemProperties.toolTips.Length
                : 3;
            if (hud != null && hud.controlTipLines != null && line < hud.controlTipLines.Length)
                hud.ChangeControlTip(line, KeyLabels.ResolveTip(SafetyOn ? SafetyOffTip : SafetyOnTip));

            PublishState();
        }

        /// <param name="fromTrigger">The press came from the use button, whose cadence this method
        /// is then allowed to charge. False for the dedicated reload key, which has no cadence of
        /// its own and must never push <see cref="_nextFireTime"/>.</param>
        private void BeginReload(bool fromTrigger = false)
        {
            // A melee swing (#675) has no reload, whichever route asked.
            if (IsMeleeSwingWeapon)
                return;

            // ReloadInFlight, not IsReloading alone: ApplyShot clears that flag on every client, so
            // on the owner it reads false while ReloadRoutine is still running. Same authority the
            // fire path uses.
            if (!IsOwner || IsReloading || ReloadInFlight)
                return;

            WeaponConfig config = Config;
            if (config == null)
                return;
            // A weapon that cannot reload (#675, the Extinguisher): silent, ahead of the reserve
            // read and its dry click, so nothing suggests a reload exists.
            if (!WeaponReloadGate.AllowsBeginReload(config.CanReload))
                return;

            // A dump-all weapon on a client owner waits for the server's grab-time
            // correction (OnOwnerGrabbed). An eject before it lands, then a cancel, would leave the
            // ejected rounds in the reserve while the correction put the server's count back into a
            // cylinder with no reload in flight to rebase against: rounds minted. Silent, no dry
            // click: nothing is wrong with the gun, and the wait is one round trip, capped at
            // GrabCorrectionWaitSeconds.
            bool dumps = DumpsUnspent(config);
            if (dumps && Time.realtimeSinceStartup < _grabCorrectionDeadline)
                return;

            // Draw from the player's ammunition store (AmmoStorage: the per-player reserve, or the
            // family's boxes in the slots), never the vanilla hotbar GunAmmo item.
            // -1: already full, so silent. 0: nothing fillable from the store, so the dry click.
            // A dump-all weapon (#680 D11) also names the loaded rounds it ejects first.
            int available = AmmoStorage.Get(config.AmmoType);
            int drawn = RocketRules.ResolveReloadPlan(
                config.MagazineSize, Magazine, config.ReloadFillsMagazine, dumps,
                available, out int ejected);
            if (drawn < 0)
                return;

            if (drawn == 0)
            {
                PlayLocalClip(DryFireClip, 1f);
                // Same cadence hold as the safety click, and only for the trigger: an empty reserve
                // is the state a player holds the trigger down in, and that branch is reached once
                // per press with nothing else to rate-limit it. The authored interval only — no
                // round cycled. The reload key is NOT rate-limited by the fire gate; charging it
                // from there let a tapped [R] on an exhausted reserve push _nextFireTime forward
                // faster than it elapsed and hold the trigger shut indefinitely. That path keeps the
                // dry click and nothing else.
                if (fromTrigger)
                    HoldFireGate(config.ResolveFireInterval());
                return;
            }

            // Cancel any in-flight reload BEFORE claiming the flag, not after. StopReload clears
            // IsReloading, so ordering it second left the re-entry guard in BeginReload open for the
            // whole ReloadSeconds window. PROVEN IN GAME 2026-07-27: a second trigger inside that
            // window recomputed magazineAfter from the still-unchanged Magazine, cancelled the first
            // routine, and committed 1 round — spending the entire reserve to chamber one
            // ("reload drew 7 ... 7/7" immediately followed by "reload drew 1 ... 1/7"). The
            // ReloadInFlight term added to the guard above refuses that second press before it
            // reaches here; this call stays and stays ordered first because the cue schedule
            // outlives its routine — PlayStagedReloadAudio nulls its own handle only after the
            // trailing ReloadEndSeconds — so a reload started in that gap would otherwise run with
            // the previous reload's cues still playing over it.
            StopReload();

            // Dump-all (#680 D11): the unspent rounds go back to the reserve before anything loads,
            // and the cylinder is empty from here. For this owner Magazine + reserve stays equal to
            // the total before the press at every step: the eject moves rounds one way, each commit
            // moves one back. A cancel (StopReload: pocket, drop, despawn, round end) changes no
            // reserve: ejected and uncommitted rounds stay in it, committed rounds stay loaded.
            if (ejected > 0)
            {
                AmmoStorage.ReturnUnspent(config.AmmoType, ejected);
                Magazine = 0;
            }
            int magazineAfter = Magazine + drawn;
            bool wasEmpty = Magazine <= 0;

            IsReloading = true;
            _reloadCommittedRounds = 0;
            _reloadEjectedRounds = ejected;
            _reloadDumps = dumps;
            // Sleight of Hand (#443): fixed for the whole reload, so a rank change mid-reload
            // cannot desync the owner's beats from the remote audio.
            _reloadDurationScale = BetterArmory.LguFirearmBridge.ResolveReloadDurationScale(
                playerHeldBy, heldByEnemy: HeldByEnemy != null);
            // The empty cylinder reaches the server and every peer before the start message, which
            // follows on the same ordered channel.
            if (ejected > 0)
            {
                PublishState();
                AmmoCounterHud.RequestImmediateRefresh();
            }
            Y4NGZWeaponNet.PublishReload(
                NetworkObjectId, starting: true, magazineAfter: magazineAfter, _reloadDurationScale,
                roundsDrawn: drawn, wasEmpty: wasEmpty);

            _reloadRoutine = StartCoroutine(
                ReloadRoutine(config, wasEmpty, roundsDrawn: drawn, _reloadDurationScale));

            Plugin.Log?.LogInfo(
                $"[Y4NGZNative] {config.DisplayName} reload staged {drawn} {config.AmmoType} " +
                $"(available {available}, ejected {ejected} back to the reserve); magazine target " +
                $"{magazineAfter}/{config.MagazineSize}.");
        }

        private IEnumerator ReloadRoutine(
            WeaponConfig config, bool wasEmpty, int roundsDrawn, float durationScale)
        {
            _reloadCommitsDone = false;
            float playbackSpeed = LguFirearmMath.ReloadPlaybackSpeed(durationScale);
            // The world prop follows the third-person body, not the gameplay: the body's hands work
            // its moving parts, and the body only speeds up when an Interactions build accepts it.
            float bodySpeed = WeaponThirdPersonAnimation.OnNativeReloadStarted(
                this, playerHeldBy, wasEmpty, roundsDrawn, playbackSpeed);
            SetBodyBool("ReloadShotgun", value: true);
            WeaponFirstPersonAnimation.OnWeaponReloadStarted(
                this, playerHeldBy, wasEmpty, roundsDrawn, playbackSpeed);
            _propAnimation?.PlayReload(wasEmpty, roundsDrawn, bodySpeed);
            _rocketReloadStartedAt = Time.time;
            _rocketReloadSpeed = bodySpeed;
            if (config.HasStagedReload && HasStagedReloadAudio)
                _reloadAudioRoutine = StartCoroutine(
                    PlayStagedReloadAudio(config, wasEmpty, roundsDrawn, durationScale));
            else
            {
                AudioClip take = PickReloadClip(wasEmpty, out bool takeAuthored);
                PlayLocalClip(take, ClipVolume(takeAuthored));
            }

            if (config.HasStagedReload)
            {
                // Gameplay and audio use one clock and the same start frame, not chained waits.
                // Audio-only cue offsets account for sample transients without moving commits.
                // See ReloadElapsed for the shared clock.
                float origin = Time.time;
                float beat = LguFirearmMath.ScaleReloadBeat(Mathf.Max(0f, config.ReloadStartSeconds), durationScale);
                while (ReloadElapsed(origin, durationScale) < beat)
                    yield return null;

                // A staged weapon with no authored empty duration keeps the per-round loop when
                // the magazine ran dry — see WeaponConfig.HasStagedEmptyReload. Without the gate
                // the Revolver's commonest reload (six empty chambers) would take the Kar98K's
                // one-motion branch, land all six rounds at once, and play one chamber sound.
                if (wasEmpty && config.HasStagedEmptyReload)
                {
                    beat += LguFirearmMath.ScaleReloadBeat(Mathf.Max(0f, config.ReloadEmptySeconds
                        - config.ReloadStartSeconds - config.ReloadEndSeconds), durationScale);
                    while (ReloadElapsed(origin, durationScale) < beat)
                        yield return null;
                    CommitReloadRounds(config, roundsDrawn);
                }
                else
                {
                    // Commit at the HEAD of each beat, not the tail (#356). The cue schedule
                    // independently leads this beat when a sample's transient needs travel (#680).
                    float perRound = LguFirearmMath.ScaleReloadBeat(Mathf.Max(0f, config.ReloadPerRoundSeconds), durationScale);
                    for (int i = 0; i < roundsDrawn; i++)
                    {
                        if (CommitReloadRounds(config, 1) <= 0)
                        {
                            // The cue coroutine is on its own fixed roundsDrawn schedule and cannot
                            // see this. Left running it announces shells that never entered the tube
                            // and racks long after gameplay stopped, so the schedule is cancelled
                            // and the rack is played here instead — the audible sequence ends on the
                            // same frame the loading does. Owner-side only; remotes are brought to
                            // the same place by the finish PublishReload below.
                            if (_reloadAudioRoutine != null)
                            {
                                StopCoroutine(_reloadAudioRoutine);
                                _reloadAudioRoutine = null;
                                PlayLocalClip(ReloadStageEndClip, StageClipVolume(ReloadStageEndClip));
                            }
                            break;
                        }
                        beat += perRound;
                        while (ReloadElapsed(origin, durationScale) < beat)
                            yield return null;
                    }
                }

                // Every shell this reload was ever going to draw is in the tube, whether the loop
                // ran out of rounds or out of reserve. Only the closing rack's duration is left, so
                // TryInterruptReload has nothing to save from here on.
                _reloadCommitsDone = true;

                beat += LguFirearmMath.ScaleReloadBeat(Mathf.Max(0f, config.ReloadEndSeconds), durationScale);
                while (ReloadElapsed(origin, durationScale) < beat)
                    yield return null;
            }
            else
            {
                yield return new WaitForSeconds(Mathf.Max(0.1f, LguFirearmMath.ScaleReloadBeat(
                    config.ResolveReloadDuration(wasEmpty, roundsDrawn), durationScale)));
                CommitReloadRounds(config, roundsDrawn);
            }

            IsReloading = false;
            _rocketReloadStartedAt = -1f;
            _reloadRoutine = null;
            _reloadEjectedRounds = 0;
            _reloadDumps = false;
            SetBodyBool("ReloadShotgun", value: false);
            // Only the vanilla fallback brackets a reload with two clips. An authored take is the
            // whole sequence, so a finish clip on top of it would double the last beat.
            if (!HasAuthoredReloadAudio)
                PlayLocalClip(ReloadFinishClip, 1f);
            // Releases a slide left locked open by the last round.
            _propAnimation?.PlayRest();
            RestoreReloadPlaybackSpeed();

            // roundsDrawn and wasEmpty describe a start; a finish names neither.
            Y4NGZWeaponNet.PublishReload(
                NetworkObjectId, starting: false, magazineAfter: Magazine, _reloadDurationScale,
                roundsDrawn: 0, wasEmpty: false);
            _reloadDurationScale = 1f;
            PublishState();
            AmmoCounterHud.RequestImmediateRefresh();
        }

        private int CommitReloadRounds(WeaponConfig config, int requested)
        {
            if (config == null || requested <= 0)
                return 0;

            int count = Mathf.Min(requested, Mathf.Max(0, config.MagazineSize - Magazine));
            // A weapon that cannot reload (#675) commits nothing, whoever asked.
            count = WeaponReloadGate.CommitCount(config.CanReload, count);
            if (count <= 0)
                return 0;

            // All or nothing per beat; a short store loads what is left. A cancelled reload keeps
            // the rounds already committed and draws nothing more.
            if (!AmmoStorage.TryConsume(config.AmmoType, count))
            {
                count = Mathf.Min(count, AmmoStorage.Get(config.AmmoType));
                if (count <= 0 || !AmmoStorage.TryConsume(config.AmmoType, count))
                    return 0;
            }

            Magazine += count;
            _reloadCommittedRounds += count;
            PublishState();
            AmmoCounterHud.RequestImmediateRefresh();
            return count;
        }

        /// <summary>Cancel an in-flight reload and leave no animator state behind. Called from every
        /// path that can interrupt one: pocket, discard, despawn, round end.</summary>
        private void StopReload()
        {
            _reloadCommitsDone = false;
            // Nothing to undo for a dump-all reload (#680 D11): its ejected and uncommitted rounds
            // are already in the reserve and its committed rounds stay loaded. Only the tracking
            // ends here.
            _reloadEjectedRounds = 0;
            _reloadDumps = false;
            bool cancelledRoutine = _reloadRoutine != null;
            if (cancelledRoutine)
            {
                StopCoroutine(_reloadRoutine);
                _reloadRoutine = null;
            }
            if (_reloadAudioRoutine != null)
            {
                StopCoroutine(_reloadAudioRoutine);
                _reloadAudioRoutine = null;
            }

            // EITHER term, because the two disagree on the owner: ApplyShot clears IsReloading on
            // every client, so a shot resolved mid-reload leaves the flag false while the coroutine
            // still runs. Gating on the flag alone let this method kill the routine and then tell
            // nobody, leaving remote clients in a reload pose that never ends and their Magazine at
            // the pre-reload count. A cancelled coroutine always publishes its end state.
            bool wasReloading = cancelledRoutine || IsReloading;
            if (wasReloading)
            {
                IsReloading = false;
                PlayerControllerB holder = playerHeldBy ?? _previousPlayerHeldBy;
                SetBodyBool("ReloadShotgun", value: false, holder);
                _propAnimation?.PlayRest();
                RestoreReloadPlaybackSpeed();
            }

            if (wasReloading && IsOwner)
            {
                Y4NGZWeaponNet.PublishReload(
                    NetworkObjectId, starting: false, magazineAfter: Magazine, _reloadDurationScale,
                    roundsDrawn: 0, wasEmpty: false);
                PublishState();
                AmmoCounterHud.RequestImmediateRefresh();
            }

            _reloadDurationScale = 1f;
            _rocketReloadStartedAt = -1f;
        }

        /// <summary>A relayed reload start or finish from the owner. <paramref name="roundsDrawn"/>
        /// and <paramref name="wasEmpty"/> (v3, #680 D11) describe a start only: the rounds the
        /// owner's reload draws (0 when the sender did not name it), and whether its magazine was
        /// empty when the reload started, which a dump-all reload always is, having emptied it
        /// first.</summary>
        internal void OnRemoteReload(
            bool starting, int magazineAfter, float durationScale, int roundsDrawn, bool wasEmpty)
        {
            if (IsOwner)
                return; // the owner drives its own reload
            // A melee swing (#675) has no reload; a reload message naming one is stale or forged.
            if (IsMeleeSwingWeapon)
                return;
            // An extinguisher (#675) has no reload either.
            if (IsExtinguisherWeapon)
                return;

            if (IsRiotShieldWeapon)
                return;

            IsReloading = starting;

            // Every path in here supersedes whatever cue schedule is already running, and neither
            // branch used to stop it. A start overwrote the handle and left the old coroutine
            // playing unreferenced; a finish — which is what an owner-side interrupt sends — left
            // the schedule to play slug-in cues for shells that were never loaded and a rack after
            // the one the owner already played. Cleared the same way StopReload does.
            bool cancelledCueSchedule = _reloadAudioRoutine != null;
            if (cancelledCueSchedule)
            {
                StopCoroutine(_reloadAudioRoutine);
                _reloadAudioRoutine = null;
            }

            if (starting)
            {
                // The owner names the draw and the empty/tac choice (v3, #680 D11): this client's
                // own Magazine can be stale (a late joiner, a missed State), and a dump-all reload
                // empties a cylinder this client may still show as partly loaded. A start that names
                // no draw (0) is not one this build sends, but it must still present at least one
                // insert, so it falls back to the v2 derivation from the local count.
                SetBodyBool("ReloadShotgun", value: true);
                WeaponConfig config = Config;
                if (roundsDrawn <= 0)
                    roundsDrawn = Mathf.Max(1, magazineAfter - Magazine);
                // A dump-all start leaves the cylinder empty until the commits refill it. The
                // owner's State already carries the 0; this covers a client that missed it.
                if (wasEmpty && config != null && DumpsUnspent(config))
                    Magazine = 0;
                // The owner's Sleight of Hand scale (#443), so this client's cues and animation
                // end when the owner's reload does.
                _reloadDurationScale = durationScale;
                float playbackSpeed = LguFirearmMath.ReloadPlaybackSpeed(durationScale);
                float bodySpeed = WeaponThirdPersonAnimation.OnNativeReloadStarted(
                    this, playerHeldBy, wasEmpty, roundsDrawn, playbackSpeed);
                _propAnimation?.PlayReload(wasEmpty, roundsDrawn, bodySpeed);
                _rocketReloadStartedAt = Time.time;
                _rocketReloadSpeed = bodySpeed;
                if (config != null && config.HasStagedReload && HasStagedReloadAudio)
                    _reloadAudioRoutine = StartCoroutine(
                        PlayStagedReloadAudio(config, wasEmpty, roundsDrawn, durationScale));
                else
                {
                    AudioClip remoteTake = PickReloadClip(wasEmpty, out bool remoteAuthored);
                    PlayLocalClip(remoteTake, ClipVolume(remoteAuthored));
                }
            }
            else
            {
                // A weapon that cannot reload (#675) takes the claim only as a decrease.
                WeaponConfig replayConfig = Config;
                Magazine = replayConfig != null
                    ? WeaponReloadGate.AcceptIncomingMagazine(replayConfig.CanReload, Magazine, magazineAfter)
                    : magazineAfter;
                SetBodyBool("ReloadShotgun", value: false);

                // An owner-side interrupt arrives here as a finish, and the stop above kills a cue
                // schedule that was still working through slug-ins. Left at that, this client hears
                // the reload cut dead while the owner hears the rack TryInterruptReload plays for
                // itself, so the rack is reproduced here.
                //
                // Both terms are load-bearing. _reloadCueRackPlayed keeps a normal completion from
                // racking twice: the cue coroutine outlives the owner's finish publish by the
                // trailing ReloadEndSeconds it is still waiting out, so it is routinely live — and
                // cancelled — on a reload that ended cleanly, and the only thing separating the two
                // cases is whether it already reached its own rack.
                if (cancelledCueSchedule && !_reloadCueRackPlayed && ReloadStageEndClip != null)
                    PlayLocalClip(ReloadStageEndClip, StageClipVolume(ReloadStageEndClip));
                else if (!HasAuthoredReloadAudio)
                    PlayLocalClip(ReloadFinishClip, 1f);
                _propAnimation?.PlayRest();
                RestoreReloadPlaybackSpeed();
                _reloadDurationScale = 1f;
                _rocketReloadStartedAt = -1f;
            }
        }

        /// <summary>
        /// Return the arms and third-person reload animation to normal speed (#443). Called
        /// unconditionally beside every <c>PlayRest</c> that ends a reload, and keyed on this
        /// weapon rather than on its holder, so a drop or disconnect that already cleared the
        /// holder cannot leave a session scaled. The world prop needs nothing here:
        /// <c>PlayRest</c> resets its animator speed.
        /// </summary>
        private void RestoreReloadPlaybackSpeed()
        {
            WeaponFirstPersonAnimation.OnWeaponReloadEnded(this);
            WeaponThirdPersonAnimation.OnNativeReloadEnded(this);
        }

        // -----------------------------------------------------------------------------------------
        // Player body animation
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// Every vanilla body-animator write goes through here and its <see cref="SetBodyBool"/>
        /// sibling, so there is exactly one place that decides whether a native weapon is allowed to
        /// touch the player rig.
        ///
        /// <b>Ownership boundary.</b> When no API session owns a body, legacy native weapons may
        /// still use their vanilla fallback parameters. The Kar98K third-person bridge starts its
        /// remote observer session before forwarding an action edge, so these fallback writes are
        /// suppressed there just as they are during a local first-person session. Firing vanilla
        /// parameters into any API-owned controller is forbidden because it makes the fallback and
        /// authored graphs fight for the same body.
        /// </summary>
        private void SetBodyTrigger(string parameter, PlayerControllerB holder = null)
        {
            PlayerControllerB target = holder ?? playerHeldBy;
            if (target == null || IsBodyOwnedByAnimationApi(target))
                return;

            target.playerBodyAnimator?.SetTrigger(parameter);
        }

        private void SetBodyBool(string parameter, bool value, PlayerControllerB holder = null)
        {
            PlayerControllerB target = holder ?? playerHeldBy;
            if (target == null)
                return;

            // A bool is state, not an event. If the API took the body mid-reload, clearing the flag
            // is still correct and still safe — what must not happen is SETTING one it will inherit.
            if (value && IsBodyOwnedByAnimationApi(target))
                return;

            target.playerBodyAnimator?.SetBool(parameter, value);
        }

        private static bool IsBodyOwnedByAnimationApi(PlayerControllerB player)
        {
            if (Plugin.WeaponsNativeSuppressVanillaBodyTriggers != null
                && !Plugin.WeaponsNativeSuppressVanillaBodyTriggers.Value)
            {
                return false;
            }

            return WeaponFirstPersonAnimation.ApiOwnsPlayerBody(player);
        }

        // -----------------------------------------------------------------------------------------
        // State sync
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// Author this instance's magazine and safety from outside the mod
        /// (<see cref="WeaponHostingApi.InitializeDroppedWeapon"/>, #168) — a rifle dropped by an
        /// AI actor that carried it, which must arrive with the rounds that actor had left rather
        /// than with a free full magazine.
        ///
        /// <b>Both call orders are supported, which is the whole difficulty.</b> A host may
        /// initialise then <c>Spawn</c>, or <c>Spawn</c> then initialise, and Unity runs
        /// <see cref="Start"/> after <see cref="OnNetworkSpawn"/> in the first case and before the
        /// second call in the second. So: the flag stops Start refilling the magazine whenever it
        /// runs, and the publish below is conditional on being spawned — pre-spawn there is nobody
        /// to tell, and <see cref="OnNetworkSpawn"/>'s own server publish then carries these values
        /// out; post-spawn that publish has already gone with the stale ones, so this one corrects
        /// it. Late joiners are covered either way by the spawn-time publish.
        /// </summary>
        internal void InitializeExternally(int magazine, bool safetyOn)
        {
            _externallyInitialized = true;

            WeaponConfig config = Config;
            Magazine = config != null
                ? Mathf.Clamp(magazine, 0, Mathf.Max(0, config.MagazineSize))
                : Mathf.Max(0, magazine);
            SafetyOn = safetyOn;

            if (IsSpawned && IsServer)
                PublishState(authoritative: true);
        }

        private void PublishState(bool authoritative = false)
        {
            if (!IsSpawned)
                return;
            Y4NGZWeaponNet.PublishState(NetworkObjectId, Magazine, SafetyOn, IsReloading, authoritative);
        }

        /// <summary>
        /// Called on the server from <c>WeaponPatches.GrabItem_Postfix</c> when this weapon changes
        /// hands. See <see cref="Y4NGZWeaponNet.PublishState"/> for why the server — not the incoming
        /// owner — is the machine that gets to state the magazine at that moment.
        /// </summary>
        internal void PublishAuthoritativeStateFromServer()
        {
            if (IsServer)
                PublishState(authoritative: true);
        }

        /// <summary>
        /// Called on the grabbing client from <c>WeaponPatches.GrabItemOnClient_Postfix</c>
        /// (#680 D11 N1). Vanilla runs <c>GrabItemOnClient</c> on the new owner for a pickup only
        /// (<c>PlayerControllerB.GrabObject</c>, once the server validated the grab), never for a
        /// hotbar switch, and the server's correction follows one round trip later: GrabServerRpc,
        /// GrabClientRpc, then <c>GrabItem_Postfix</c> on the server. A dump-all weapon holds its
        /// reload until then (see <see cref="BeginReload"/>). The host owns the server's count
        /// already and never waits.
        /// </summary>
        internal void OnOwnerGrabbed()
        {
            if (!IsOwner || IsServer)
                return;
            WeaponConfig config = Config;
            if (config == null || !DumpsUnspent(config))
                return;
            _grabCorrectionDeadline = Time.realtimeSinceStartup + GrabCorrectionWaitSeconds;
        }

        internal void OnRemoteState(int magazine, bool safetyOn, bool reloading, bool authoritative)
        {
            // The owner is the authority on its own weapon — except for the server's grab-time
            // correction, which exists precisely because a new owner's local copy may be stale.
            if (IsOwner && !authoritative)
                return;

            // The grab-time correction has landed, so a held dump-all reload may go (#680 D11 N1).
            if (authoritative)
                _grabCorrectionDeadline = 0f;

            // A correction that lands while the owner's own reload is committing rounds (#475 M13)
            // is rebased, not taken as-is: the server's count predates this reload (the owner's
            // grab reached it before any reload message), so the rounds this reload has already
            // drawn from the reserve go on top of it. Taking it raw erased those rounds; skipping it
            // let the stale pre-grab count this correction exists to replace win again. The later
            // commits still add on top and stay capped by the free space. A dump-all reload
            // (#680 D11) has already handed the corrected rounds to the reserve, so it rebases the
            // other way; see RebaseDumpReload.
            if (IsOwner && ReloadInFlight)
            {
                WeaponConfig config = Config;
                if (config != null && _reloadDumps)
                {
                    RebaseDumpReload(config, magazine);
                }
                else
                {
                    int rebased = magazine + _reloadCommittedRounds;
                    Magazine = config != null
                        ? Mathf.Clamp(rebased, 0, Mathf.Max(0, config.MagazineSize))
                        : Mathf.Max(0, rebased);
                }
            }
            else
            {
                Magazine = magazine;
            }

            SafetyOn = safetyOn;

            // Never strand the owner's reload flag on from a correction: the coroutine that would
            // clear it belongs to whoever held the weapon before this grab.
            if (!IsOwner || !authoritative)
            {
                IsReloading = reloading;
                if (!reloading)
                    _rocketReloadStartedAt = -1f;
            }

            if (authoritative)
                AmmoCounterHud.RequestImmediateRefresh();
        }

        /// <summary>
        /// The #475 M13 rebase for a dump-all reload (#680 D11). The correction still predates the
        /// reload: the server builds it in <c>WeaponPatches.GrabItem_Postfix</c> when this owner's
        /// grab reaches it, ahead of every State and reload message this owner sends once it owns
        /// the weapon, so <paramref name="preReloadMagazine"/> is the cylinder as it was BEFORE the
        /// eject. On a dump those rounds are no longer in the cylinder; the eject handed them to the
        /// reserve. So:
        /// <list type="bullet">
        /// <item>the magazine is exactly the rounds this reload has committed. The correction is
        /// never added on top: that would count the ejected rounds twice, once in the reserve and
        /// once in the cylinder;</item>
        /// <item>the reserve is corrected by (correction - ejected). Positive: rounds the server says
        /// were loaded that this owner's stale count never ejected, banked now so they are not lost.
        /// Negative: rounds a stale count ejected that were never loaded, taken back from the
        /// reserve and, once draws have already moved them into the cylinder, from the magazine;</item>
        /// <item>the correction becomes the ejected count, so a repeat of it changes nothing.</item>
        /// </list>
        /// </summary>
        private void RebaseDumpReload(WeaponConfig config, int preReloadMagazine)
        {
            int size = Mathf.Max(0, config.MagazineSize);
            int corrected = Mathf.Clamp(preReloadMagazine, 0, size);
            int loaded = _reloadCommittedRounds;
            int delta = corrected - _reloadEjectedRounds;
            if (delta > 0)
            {
                AmmoStorage.ReturnUnspent(config.AmmoType, delta);
            }
            else if (delta < 0)
            {
                int excess = -delta;
                int fromReserve = Mathf.Min(excess, AmmoStorage.Get(config.AmmoType));
                if (fromReserve > 0 && AmmoStorage.TryConsume(config.AmmoType, fromReserve))
                    excess -= fromReserve;
                loaded = Mathf.Max(0, loaded - excess);
            }

            bool lowered = loaded < _reloadCommittedRounds;
            _reloadEjectedRounds = corrected;
            _reloadCommittedRounds = Mathf.Min(loaded, size);
            Magazine = _reloadCommittedRounds;
            // Only a stale over-count taken back out of the cylinder moves the magazine off the
            // count this owner already published; say so now rather than at the finish.
            if (lowered)
                PublishState();
        }

        /// <summary>Whether this weapon's reload ejects the loaded rounds back to the reserve first
        /// (<see cref="WeaponConfig.ReloadEjectsUnspent"/>). Never while its family lives in the
        /// inventory: ejected rounds cannot become an item, so the weapon tops up instead.</summary>
        private static bool DumpsUnspent(WeaponConfig config) =>
            StorageModeRules.ReloadDumpsUnspent(config.ReloadEjectsUnspent, AmmoStorage.UsesInventory(config.AmmoType));

        // -----------------------------------------------------------------------------------------
        // Save / load
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// Idempotent by construction. The spike PROVED IN GAME that Lethal Company calls the save
        /// hooks <b>twice</b> — the host logged <c>GetItemDataToSave</c> twice within 2 ms and the
        /// client logged <c>LoadItemSaveData</c> twice. A <c>Magazine += saveData</c> here would
        /// double-apply; a plain assignment cannot.
        /// </summary>
        public override int GetItemDataToSave()
        {
            return Magazine;
        }

        public override void LoadItemSaveData(int saveData)
        {
            base.LoadItemSaveData(saveData);
            _loadedFromSave = true;

            WeaponConfig config = Config;
            int capacity = config != null ? config.MagazineSize : saveData;
            Magazine = Mathf.Clamp(saveData, 0, Mathf.Max(0, capacity));
            SafetyOn = true; // a weapon that comes back from a save is always made safe first
        }

        // -----------------------------------------------------------------------------------------
        // Helpers
        // -----------------------------------------------------------------------------------------

        /// <summary>The dry-fire click a safety-on or empty trigger plays, on this machine only:
        /// the answer to a left click a full reserve swallowed over an ammo box on the ground
        /// (<see cref="Patches.AmmoPickupPatches"/>). Silent when no clip is set.</summary>
        internal void PlayDryFireClick() => PlayLocalClip(DryFireClip, 1f);

        private void PlayLocalClip(AudioClip clip, float volume)
        {
            if (clip == null)
                return;

            if (isHeld && !isPocketed && playerHeldBy != null)
            {
                EnsureHeldFoley().Play(clip, volume);
                return;
            }

            if (_audio == null)
                _audio = GetComponent<AudioSource>();
            _audio?.PlayOneShot(clip, volume);
        }

        /// <summary>The item's one held Foley emitter, created on first use.</summary>
        private HeldFoleyEmitter EnsureHeldFoley()
        {
            if (_heldFoley == null)
            {
                var emitter = new GameObject("Y4NGZ_HeldFoley");
                emitter.transform.SetParent(transform, worldPositionStays: false);
                _heldFoley = emitter.AddComponent<HeldFoleyEmitter>();
                _heldFoley.Bind(this);
            }
            return _heldFoley;
        }

        /// <summary>One reusable emitter per item, kept under its physical root so FP session
        /// teardown cannot destroy it. Only its position follows the presented prop; neither the
        /// item root/colliders nor vanilla's first AudioSource move. Run after the TP carrier.</summary>
        [DefaultExecutionOrder(10001)]
        private sealed class HeldFoleyEmitter : MonoBehaviour
        {
            private Y4NGZWeaponBase _weapon;
            private WeaponLandmarks _landmarks;
            private Transform _worldHost;
            private Transform _emitter;
            private AudioSource _source;
            /// <summary>Until when LateUpdate keeps following the prop for a fire-cue voice parented
            /// here (#680 D15), whose playing this emitter's own source cannot see.</summary>
            private float _followUntil;

            internal void Bind(Y4NGZWeaponBase weapon)
            {
                _weapon = weapon;
                _landmarks = weapon.Landmarks;
                _worldHost = WeaponLandmarkResolver.HostFor(weapon.gameObject, _landmarks);
                _emitter = transform;
                _source = gameObject.AddComponent<AudioSource>();
                _source.playOnAwake = false;
                _source.dopplerLevel = 0f;
                _source.spatialBlend = 1f;
                _source.rolloffMode = AudioRolloffMode.Linear;
                _source.minDistance = 5.9f;
                _source.maxDistance = 20.52f;
                WeaponSoundRegistry.ApplyFoleyBus(_source);
            }

            internal void Play(AudioClip clip, float volume)
            {
                // Also covers a source created before vanilla's mixer bus was captured.
                WeaponSoundRegistry.ApplyFoleyBus(_source);
                FollowHost();
                _source.PlayOneShot(clip, volume);
            }

            /// <summary>Readies this emitter to host a fire-cue voice for
            /// <paramref name="seconds"/>: the same bus refresh and host follow as <see cref="Play"/>,
            /// and LateUpdate keeps following until then. Returns the source whose routing and
            /// attenuation the voice copies.</summary>
            internal AudioSource PrepareVoiceHost(float seconds)
            {
                WeaponSoundRegistry.ApplyFoleyBus(_source);
                FollowHost();
                _followUntil = Mathf.Max(_followUntil, Time.time + seconds);
                return _source;
            }

            private void LateUpdate()
            {
                if ((_source != null && _source.isPlaying) || Time.time < _followUntil)
                    FollowHost();
            }

            private void FollowHost()
            {
                if (_weapon == null)
                    return;

                Transform host = _weapon.transform;
                if (_weapon.isHeld && !_weapon.isPocketed && _weapon.playerHeldBy != null)
                {
                    // The verified FP session owns the local prop. Remote/no-FP presentation
                    // uses the cached moving TP visual; missing/destroyed visuals use the root.
                    if (WeaponFirstPersonAnimation.TryGetFirstPersonBore(
                            _weapon, _weapon.playerHeldBy, _landmarks, out _, out _, out Transform fpHost))
                        host = fpHost;
                    else if (_worldHost != null)
                        host = _worldHost;
                }
                _emitter.position = host.position;
            }
        }

        /// <summary>Next authored fire variation, or the single fallback clip when this weapon has
        /// no authored set. Null entries are skipped so a partly-resolved set still cycles. A weapon
        /// with <see cref="WeaponConfig.RandomizeFireClips"/> starts each pick at a random index
        /// instead of the cursor (#531). External weapons can supply their own picker (#543).</summary>
        private AudioClip PickFireClip(out bool authored)
        {
            authored = false;
            // External weapons (#543) choose the variation this peer predicts for the shot, at an
            // authored clip's volume. Never FireClip: a missing clip is silent.
            ExternalWeapon external = External;
            if (external?.PickShotClip != null)
            {
                authored = ApplyAuthoredGainToFireClips;
                return external.PickShotClip(this);
            }

            if (FireClips == null || FireClips.Length == 0)
                return FireClip;

            WeaponConfig config = Config;
            if (config != null && config.RandomizeFireClips)
                _fireClipCursor = Random.Range(0, FireClips.Length);

            for (int i = 0; i < FireClips.Length; i++)
            {
                AudioClip candidate = FireClips[_fireClipCursor % FireClips.Length];
                _fireClipCursor = (_fireClipCursor + 1) % FireClips.Length;
                if (candidate != null)
                {
                    authored = ApplyAuthoredGainToFireClips;
                    return candidate;
                }
            }

            return FireClip;
        }

        /// <summary>
        /// Volume multiplier on AUTHORED clips only: the pack's samples sit quieter than Lethal
        /// Company's. Above about 2 the louder transients start to clip.
        /// </summary>
        private const float AuthoredClipGain = 1.6f;

        /// <summary>
        /// Playback volume for a clip. Only authored clips are lifted: the vanilla shotgun samples
        /// still filling the unauthored slots are already mixed against the game, so applying the
        /// same gain to them would push them out of balance instead of correcting anything.
        /// </summary>
        private static float ClipVolume(bool authored) => authored ? AuthoredClipGain : 1f;

        /// <summary>Playback volume for one staged-reload cue. A null slot still returns a volume
        /// because <see cref="PlayLocalClip"/> is the thing that drops it; only a resolved clip that
        /// is genuinely a bundled sample takes the authored-gain correction.</summary>
        private float StageClipVolume(AudioClip clip) =>
            ClipVolume(clip != null && ApplyAuthoredGainToReloadClips);

        /// <summary>True once this weapon has any authored reload take, which changes a reload from a
        /// start/finish bracket into one continuous sequence.</summary>
        private bool HasStagedReloadAudio =>
            ReloadStageStartClip != null || ReloadStageLoopClip != null || ReloadStageEndClip != null
            || ReloadSpinClip != null || ReloadEjectClip != null;

        private bool HasAuthoredReloadAudio =>
            ReloadTacClip != null || ReloadEmptyClip != null || HasStagedReloadAudio;

        private IEnumerator PlayStagedReloadAudio(
            WeaponConfig config, bool wasEmpty, int roundsDrawn, float durationScale)
        {
            // Every beat is timed from ONE origin taken at reload start, never by chaining
            // WaitForSeconds. A WaitForSeconds resumes on the first frame at or after its deadline,
            // so a chain of them accumulates one frame of lateness per beat while the Animator that
            // drives the visual beats keeps undrifted time. #354: that is a monotonically growing
            // offset, worst on the weapon with the most beats — the Revolver spends seven waits on
            // a full cylinder — which is why the cues read as late and progressively later rather
            // than uniformly out. #473 put the beats on the prop Animator's own clock where there
            // is one; see ReloadElapsed.
            float origin = Time.time;
            float beat = LguFirearmMath.ScaleReloadBeat(Mathf.Max(0f, config.ReloadStartSeconds), durationScale);
            _reloadCueRackPlayed = false;

            // The opening cue may owe the animation some travel too (the Revolver's crane swings
            // out for 0.5 s before it stops; see WeaponConfig.ReloadStartCueDelaySeconds). Spent
            // inside the start phase, so it can never land after the first round's cue.
            float startCueDelay = Mathf.Clamp(
                LguFirearmMath.ScaleReloadBeat(config.ReloadStartCueDelaySeconds, durationScale), 0f, beat);
            while (ReloadElapsed(origin, durationScale) < startCueDelay)
                yield return null;
            PlayLocalClip(ReloadStageStartClip, StageClipVolume(ReloadStageStartClip));

            // The Revolver's ejector rod: pushed once the crane is open, before the first
            // round. Only when the cylinder was empty at the start, which every dump-all reload is,
            // and only while it still precedes the first round's cue, so it never sounds over the
            // loading. Same clock and cancellation as every other cue here.
            if (config.ReloadEjectCueSeconds > 0f)
            {
                float ejectCue = LguFirearmMath.ScaleReloadBeat(config.ReloadEjectCueSeconds, durationScale);
                float firstRoundCue = Mathf.Max(0f, beat + config.ReloadLoopCueOffsetSeconds * durationScale);
                if (wasEmpty && ReloadEjectClip != null && ejectCue < firstRoundCue)
                {
                    while (ReloadElapsed(origin, durationScale) < ejectCue)
                        yield return null;
                    PlayLocalClip(ReloadEjectClip, StageClipVolume(ReloadEjectClip));
                }
            }

            // Gated on the same HasStagedEmptyReload as ReloadRoutine's commit loop, or the sound
            // and the rounds would disagree about how many beats the reload has.
            bool singleMotionEmpty = wasEmpty && config.HasStagedEmptyReload;
            int inserts = singleMotionEmpty ? 1 : Mathf.Max(1, roundsDrawn);
            float middleDuration = LguFirearmMath.ScaleReloadBeat(singleMotionEmpty
                ? Mathf.Max(0f, config.ReloadEmptySeconds
                    - config.ReloadStartSeconds - config.ReloadEndSeconds)
                : Mathf.Max(0f, config.ReloadPerRoundSeconds), durationScale);
            for (int i = 0; i < inserts; i++)
            {
                float cueBeat = Mathf.Max(0f, beat + config.ReloadLoopCueOffsetSeconds * durationScale);
                while (ReloadElapsed(origin, durationScale) < cueBeat)
                    yield return null;
                PlayLocalClip(ReloadStageLoopClip, StageClipVolume(ReloadStageLoopClip));
                beat += middleDuration;
            }

            // The closing cue may owe the animation some travel before the action closes (the
            // Heavy Shotgun's support hand returns from the tube to the fore-end before it racks;
            // see WeaponConfig.ReloadEndCueDelaySeconds). The delay is spent INSIDE the end phase,
            // so the schedule still ends on the same frame the commit loop does.
            float endPhase = LguFirearmMath.ScaleReloadBeat(Mathf.Max(0f, config.ReloadEndSeconds), durationScale);
            float endCueDelay = Mathf.Clamp(
                LguFirearmMath.ScaleReloadBeat(config.ReloadEndCueDelaySeconds, durationScale), 0f, endPhase);
            while (ReloadElapsed(origin, durationScale) < beat + endCueDelay)
                yield return null;
            PlayLocalClip(ReloadStageEndClip, StageClipVolume(ReloadStageEndClip));
            _reloadCueRackPlayed = true;

            beat += endPhase;
            // The authored spin exists only in the full six-round take, never a reload of fewer
            // rounds or an enlarged configured cylinder. Every Revolver reload starts empty on the
            // owner (BeginReload zeroes the cylinder first) and on observers (the v3 flag), so it
            // spins whenever six rounds are available.
            // StopReload/OnRemoteReload cancel this same schedule.
            if (ConfigId == WeaponCatalog.RevolverId)
            {
                float spinCue = LguFirearmMath.ScaleReloadBeat(config.ReloadSpinCueSeconds, durationScale);
                if (wasEmpty && roundsDrawn == 6 && config.MagazineSize == 6 && ReloadSpinClip != null
                    && config.ReloadSpinCueSeconds > 0f && spinCue < beat)
                {
                    while (ReloadElapsed(origin, durationScale) < spinCue)
                        yield return null;
                    PlayLocalClip(ReloadSpinClip, StageClipVolume(ReloadSpinClip));
                }
            }
            while (ReloadElapsed(origin, durationScale) < beat)
                yield return null;
            _reloadAudioRoutine = null;
        }

        /// <summary>
        /// Seconds into the running reload, on the scaled timeline its beats are written in (#473).
        ///
        /// The world prop's Animator is the clock whenever it can be: its reload state is started on
        /// the same frame as the arms and the third-person body, so reading its own playhead keeps
        /// the cues and commits on what the prop shows rather than on a parallel timer that merely
        /// started together. Its playhead is in the take's authored seconds and the beats are
        /// authored seconds times the Sleight of Hand scale, so the two agree only when the prop
        /// runs at the pace that scale asks for, and
        /// <see cref="WeaponPropAnimation.TryGetReloadClipSeconds"/> refuses otherwise. That refusal
        /// is deliberate: until Y4NGZInteractions#46 the prop runs at authored pace while gameplay
        /// runs the shorter reload, and following the prop there would quietly cancel the upgrade
        /// (docs/weapons/17-lgu-firearm-upgrades.md).
        ///
        /// <c>Time.time</c> from <paramref name="origin"/> is the fallback: a weapon with no animated
        /// prop (the Heavy Shotgun and the Revolver mount static meshes), a prop with no state for
        /// this exact reload, the first frame before the Animator has applied the new state, or a
        /// pace mismatch. Both clocks advance on the same frame delta, so a hand-over between them
        /// costs at most a frame.
        ///
        /// The owner's round commits and the release of <see cref="ReloadInFlight"/> wait on this,
        /// and a cosmetic Animator must not be able to hold gameplay hostage: a prop that stops
        /// advancing (another mod zeroing its speed or culling it, a model hidden and shown again
        /// mid-take) may lag wall time by at most <see cref="MaxPropClockLagSeconds"/>, after which
        /// the reload keeps wall pace.
        /// </summary>
        private float ReloadElapsed(float origin, float durationScale)
        {
            float wall = Time.time - origin;
            if (_propAnimation != null
                && _propAnimation.TryGetReloadClipSeconds(
                    LguFirearmMath.ReloadPlaybackSpeed(durationScale), out float clipSeconds))
                return Mathf.Max(
                    LguFirearmMath.ScaleReloadBeat(clipSeconds, durationScale),
                    wall - MaxPropClockLagSeconds);

            return wall;
        }

        /// <summary>How far the prop's reload playhead may fall behind wall time before
        /// <see cref="ReloadElapsed"/> stops waiting for it. Well above any frame-level difference
        /// between the two clocks, well below anything a player would read as a stuck reload.</summary>
        private const float MaxPropClockLagSeconds = 0.25f;

        /// <summary>
        /// The reload take for the state the weapon was actually in. An empty magazine means the
        /// slide is locked back and the reload has to release it, which is a different and longer
        /// sound than topping up a partial magazine.
        /// </summary>
        private AudioClip PickReloadClip(bool wasEmpty, out bool authored)
        {
            AudioClip take = wasEmpty ? ReloadEmptyClip : ReloadTacClip;
            authored = take != null;
            return authored ? take : ReloadStartClip;
        }
    }
}
