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
        /// the same sample twice in a row, which is what makes a short loop audible as a loop.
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

        /// <summary>Per-weapon multiplier applied after the global muzzle-flash tuning value.</summary>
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
        /// <summary>The item's own source: reload cues, safety, dry fire, the mechanical Foley and
        /// vanilla's grab/pocket/drop. Its pitch is never touched.</summary>
        private AudioSource _audio;
        /// <summary>Gunshots only, created at the first shot; see
        /// <see cref="WeaponSoundRegistry.AddShotSource"/>.</summary>
        private AudioSource _shotAudio;
        private bool _loadedFromSave;
        /// <summary>An external host (<see cref="WeaponHostingApi.InitializeDroppedWeapon"/>, #168)
        /// authored this instance's magazine and safety before <see cref="Start"/> could. Same
        /// mechanism and same reason as <see cref="_loadedFromSave"/>: Start's spawn-loaded default
        /// and the authored value must not fight, and Start may run either side of the call.</summary>
        private bool _externallyInitialized;
        private WeaponPropAnimation _propAnimation;

        internal WeaponConfig Config => _config ??= WeaponCatalog.ById(ConfigId);

        internal WeaponLandmarks Landmarks => WeaponLandmarkCatalog.ById(ConfigId);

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

            // Once per weapon per session, not per instance. The dev spawn used to be the only
            // caller of this report, which is why two handoffs asked for `geometryMatches` and
            // `visual=` and no log ever carried them.
            if (_config != null && WeaponVfxDiagnostics.Once("landmarks." + ConfigId))
                NativeWeaponRegistry.LogLandmarkState(gameObject, _config);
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
            base.OnNetworkDespawn();
        }

        // -----------------------------------------------------------------------------------------
        // Holding
        // -----------------------------------------------------------------------------------------

        public override void EquipItem()
        {
            base.EquipItem();
            _previousPlayerHeldBy = playerHeldBy;
            if (playerHeldBy != null)
                playerHeldBy.equippedUsableItemQE = true;

            TryDevGrantReserve();
            WeaponSoundRegistry.ApplyToInstance(this);

            // Deliberately NOT publishing state here any more. An incoming owner's copy of the
            // magazine can be stale (see Y4NGZWeaponNet.PublishState), and broadcasting it on equip
            // is what turned that stale value into the truth everyone else adopted — the
            // drop-and-pick-up ammo reset. The server publishes the authoritative state on grab
            // instead, which is both correct and earlier.
        }

        /// <summary>
        /// Dev convenience: equipping a native weapon with an empty reserve tops it up.
        ///
        /// This closes a real gap. <c>SmallCaliberRounds</c> has no pickup and no shop entry, so
        /// until ammo distribution exists the only source is the dev grant — and that used to run on
        /// the dev-spawn path ONLY. A weapon obtained any other way (DawnLib distribution, a debug
        /// menu, another player handing it over) therefore arrived with a full magazine and an empty
        /// reserve, and every click after those 7 rounds triggered a reload that drew nothing. That
        /// reads as "the gun stopped working" rather than "you are out of ammo".
        ///
        /// Mirrors <c>WeaponPatches.EquipItem_Postfix</c>, which already does exactly this for the
        /// cloned generation. Owner-only, because the reserve is per-player and local.
        ///
        /// <b>Once per ammo family per save</b> (<see cref="AmmoReserve.TryDevGrantOnce"/>). Firing
        /// on every equip made this an ammunition faucet: drop a depleted gun, pick it back up, and
        /// the empty reserve was refilled — which is half of the "infinite ammo by dropping and
        /// picking it back up" report.
        /// </summary>
        private void TryDevGrantReserve()
        {
            if (!IsOwner)
                return;

            WeaponConfig config = Config;
            if (config == null)
                return;

            int grant = Plugin.WeaponsDevGrantShells != null ? Plugin.WeaponsDevGrantShells.Value : 0;
            if (!AmmoReserve.TryDevGrantOnce(config.AmmoType, grant))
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
        }

        public override void DiscardItem()
        {
            _triggerHeld = false;
            StopReload();
            if (_previousPlayerHeldBy != null)
                _previousPlayerHeldBy.equippedUsableItemQE = false;
            base.DiscardItem();
        }

        public override void GrabItemFromEnemy(EnemyAI enemy)
        {
            base.GrabItemFromEnemy(enemy);
            HeldByEnemy = enemy;
        }

        public override void DiscardItemFromEnemy()
        {
            base.DiscardItemFromEnemy();
            HeldByEnemy = null;
        }

        // -----------------------------------------------------------------------------------------
        // Control tips
        // -----------------------------------------------------------------------------------------

        public override void SetControlTipsForItem()
        {
            string[] tips = itemProperties != null ? itemProperties.toolTips : null;
            if (tips == null || tips.Length == 0)
            {
                base.SetControlTipsForItem();
                return;
            }

            // The reload line carries a live keybind, so refresh it here rather than trusting the
            // label baked in at registration — a rebind must not need a restart to show up.
            WeaponReloadInput.ApplyReloadTooltips(tips);

            // Last slot is the safety line, which flips with state. Built defensively because the
            // tooltip array is authored in NativeWeaponRegistry and could be shortened later.
            int safetyIndex = tips.Length - 1;
            tips[safetyIndex] = SafetyOn ? "Turn safety off : [Q]" : "Turn safety on : [Q]";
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

            // Full-auto (authored: the MX16A4 ships fullAuto 1): the generated Item sets
            // holdButtonUse for this fire mode, so LC delivers buttonDown=false on release.
            // The first shot still fires through the path below; Update carries the rest of the
            // burst. Owner-only by construction — remote clients replay shots via Y4NGZWeaponNet.
            if (IsOwner && Config != null && Config.FireMode == WeaponFireMode.FullAutoHitscan)
                _triggerHeld = buttonDown;

            if (!buttonDown || !IsOwner)
            {
                if (WeaponVfxDiagnostics.Once("activate.gated"))
                    WeaponVfxDiagnostics.Emit(
                        $"ItemActivate returned early: buttonDown={buttonDown} isOwner={IsOwner}.");
                return;
            }

            WeaponConfig config = Config;
            if (config == null)
            {
                if (WeaponVfxDiagnostics.Once("activate.noconfig"))
                    WeaponVfxDiagnostics.Emit($"ItemActivate returned early: no config for '{ConfigId}'.");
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
            if (Time.time < _nextFireTime)
                return;

            // Ahead of the reload gate below, because on an interruptible weapon a press during the
            // per-shell loop is not a press to refuse (#79). It never fires this frame: the abort
            // still owes the closing rack, and TryInterruptReload holds the trigger shut for it.
            if (TryInterruptReload(config))
                return;

            if (IsReloading || ReloadInFlight)
            {
                if (WeaponVfxDiagnostics.Once("activate.reloading"))
                    WeaponVfxDiagnostics.Emit(
                        $"ItemActivate returned early: isReloading={IsReloading} " +
                        $"reloadInFlight={ReloadInFlight}.");
                return;
            }

            if (Magazine <= 0)
            {
                if (WeaponVfxDiagnostics.Once("activate.empty"))
                    WeaponVfxDiagnostics.Emit(
                        $"ItemActivate branch=RELOAD (magazine empty, reserve=" +
                        $"{AmmoReserve.Get(config.AmmoType)} {config.AmmoType}).");
                BeginReload(fromTrigger: true);
                return;
            }

            if (SafetyOn)
            {
                if (WeaponVfxDiagnostics.Once("activate.safety"))
                    WeaponVfxDiagnostics.Emit("ItemActivate branch=SAFETY ON (dry fire; press Q to disengage).");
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
        /// Carries a full-auto burst between clicks. Semi-auto weapons never set
        /// <see cref="_triggerHeld"/>, so for them this is a no-op after the base call.
        /// </summary>
        public override void Update()
        {
            base.Update();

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

            if (Time.time < _nextFireTime)
                return;

            ChargeFireGate(config);
            FireOnce(config);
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
            float window = config.ResolveFireInterval();
            window = Mathf.Max(window, Mathf.Max(0f, config.FireCycleSeconds));

            if (FireMechanicalClipDelaySeconds != null)
                for (int i = 0; i < FireMechanicalClipDelaySeconds.Length; i++)
                    window = Mathf.Max(window, FireMechanicalClipDelaySeconds[i]);

            HoldFireGate(window);
        }

        /// <summary>Owner-local. The single writer of <see cref="_nextFireTime"/>. Never shortens an
        /// open window: two cycles can be owed at once — an interrupted reload owes its rack while a
        /// shot still owes its own cycle — and the trigger has to wait out the longer of them.</summary>
        private void HoldFireGate(float seconds)
        {
            _nextFireTime = Mathf.Max(_nextFireTime, Time.time + Mathf.Max(0f, seconds));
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
            {
                if (WeaponVfxDiagnostics.Once("fire.noray"))
                    WeaponVfxDiagnostics.Emit(
                        "FireOnce aborted: TryGetShotRay failed (no holder camera and no holding enemy).");
                return;
            }

            // The cone this shot actually fires with (#113), resolved here on the shooter and carried
            // to every other client rather than recomputed there — a remote client sampling its own
            // movement would build a different pattern than the one that resolved. Sampled BEFORE
            // ApplyShot because ApplyShot is where the recoil kick lands: a round must not be
            // punished by its own recoil, or the first shot from a settled gun would already be off.
            float spreadDegrees = WeaponAccuracy.Sample(playerHeldBy, config);

            if (WeaponVfxDiagnostics.Once("fire.once"))
            {
                // Names the authority that produced the ray. The muzzle landmark is deliberately no
                // longer one of them (#111): if this ever reads anything but 'camera' for a
                // player-held shot, the parallel-offset defect is back.
                bool fromCamera = playerHeldBy != null && playerHeldBy.gameplayCamera != null;
                WeaponRecoilDriver driver = WeaponRecoil.ActiveDriver;
                WeaponVfxDiagnostics.Emit(
                    $"FireOnce branch=FIRED origin={origin.ToString("F3")} forward={forward.ToString("F3")} " +
                    $"rayAuthority={(fromCamera ? "camera" : "enemy-bore")} " +
                    $"magazine={Magazine}/{config.MagazineSize} flashPrefab='{MuzzleFlashPrefabName}' " +
                    // The accuracy model's terms, so a live cone can be checked against the config
                    // that produced it instead of inferred from where the shots went.
                    $"spread={spreadDegrees:F3}deg (base={WeaponAccuracy.BaseHalfAngleDegrees(config):F3} " +
                    $"shot={WeaponAccuracy.ShotBloomDegrees:F3} move={WeaponAccuracy.MoveBloomDegrees:F3} " +
                    $"steadiness={WeaponAccuracy.AimSteadiness:F2} " +
                    $"kick={(driver != null ? driver.PendingKickDegrees : 0f):F3} " +
                    $"climb={(driver != null ? driver.AccumulatedClimbDegrees : 0f):F3}).");
            }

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

            PlayShotAudio(config);
            PlayFireMechanicalAudio();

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
            // PublishShot. Before BetterArmory-public #1's guard existed, an exception escaping here
            // was exactly the "animation and sound but no pellets" failure.
            try
            {
                WeaponMuzzleFlash.Play(
                    gameObject,
                    Landmarks,
                    MuzzleFlashPrefabName,
                    forward,
                    (Plugin.WeaponsMuzzleFlashScale != null ? Plugin.WeaponsMuzzleFlashScale.Value : 1f)
                        * Mathf.Max(0.01f, MuzzleFlashScale),
                    this,
                    playerHeldBy);
            }
            catch (System.Exception e)
            {
                if (WeaponVfxDiagnostics.Once("fire.muzzleflashthrew"))
                    WeaponVfxDiagnostics.Emit(
                        "Muzzle flash threw; ballistics continue: " + e.Message);
            }

            uint seed = Y4NGZWeaponNet.DeriveSeed(NetworkObjectId, shotId);
            List<WeaponHit> hits = Y4NGZWeaponBallistics.ResolveShot(
                this, config, origin, forward, seed, spreadDegrees, firedBy, lgu);

            // Gate 4 reads `hits` for decals, impact bursts and debris — resolved once above so
            // those systems never re-trace the same shot. Bursts are the first consumer; decals
            // remain pending the lit decal shader port (#85).
            WeaponImpactEffects.PlayShotImpacts(
                hits,
                Plugin.WeaponsImpactScale != null ? Plugin.WeaponsImpactScale.Value : 1f,
                config.AmmoType);

            if (IsOwner && firedBy != null)
                WeaponRecoil.ApplyKick(firedBy, config);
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
        /// </summary>
        private void PlayFireMechanicalAudio()
        {
            if (FireMechanicalClips == null || FireMechanicalClips.Length == 0)
                return;

            for (int i = 0; i < FireMechanicalClips.Length; i++)
            {
                AudioClip clip = FireMechanicalClips[i];
                if (clip == null)
                    continue;

                float delay = FireMechanicalClipDelaySeconds != null
                    && i < FireMechanicalClipDelaySeconds.Length
                        ? Mathf.Max(0f, FireMechanicalClipDelaySeconds[i])
                        : 0f;
                if (delay <= 0f)
                    PlayLocalClip(clip, ClipVolume(ApplyAuthoredGainToFireMechanicalClips));
                else
                    StartCoroutine(PlayFireMechanicalClipAfterDelay(clip, delay));
            }
        }

        private IEnumerator PlayFireMechanicalClipAfterDelay(AudioClip clip, float delaySeconds)
        {
            yield return new WaitForSeconds(delaySeconds);
            PlayLocalClip(clip, ClipVolume(ApplyAuthoredGainToFireMechanicalClips));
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
                hud.ChangeControlTip(line, SafetyOn ? "Turn safety off : [Q]" : "Turn safety on : [Q]");

            PublishState();
        }

        /// <param name="fromTrigger">The press came from the use button, whose cadence this method
        /// is then allowed to charge. False for the dedicated reload key, which has no cadence of
        /// its own and must never push <see cref="_nextFireTime"/>.</param>
        private void BeginReload(bool fromTrigger = false)
        {
            // ReloadInFlight, not IsReloading alone: ApplyShot clears that flag on every client, so
            // on the owner it reads false while ReloadRoutine is still running. Same authority the
            // fire path uses.
            if (!IsOwner || IsReloading || ReloadInFlight)
                return;

            WeaponConfig config = Config;
            if (config == null)
                return;

            int space = config.MagazineSize - Magazine;
            if (space <= 0)
                return;

            // Draw from the persistent per-player reserve, not the vanilla hotbar GunAmmo item.
            int want = config.ReloadFillsMagazine ? space : 1;
            int available = AmmoReserve.Get(config.AmmoType);
            int drawn = Mathf.Min(want, available);

            if (drawn <= 0)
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

            int magazineAfter = Magazine + drawn;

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

            IsReloading = true;
            _reloadCommittedRounds = 0;
            // Sleight of Hand (#443): fixed for the whole reload, so a rank change mid-reload
            // cannot desync the owner's beats from the remote audio.
            _reloadDurationScale = BetterArmory.LguFirearmBridge.ResolveReloadDurationScale(
                playerHeldBy, heldByEnemy: HeldByEnemy != null);
            Y4NGZWeaponNet.PublishReload(
                NetworkObjectId, starting: true, magazineAfter: magazineAfter, _reloadDurationScale);

            _reloadRoutine = StartCoroutine(
                ReloadRoutine(config, wasEmpty: Magazine <= 0, roundsDrawn: drawn, _reloadDurationScale));

            Plugin.Log?.LogInfo(
                $"[Y4NGZNative] {config.DisplayName} reload staged {drawn} {config.AmmoType} " +
                $"(reserve currently {available}); magazine target " +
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
                // Beats timed from ONE origin on ONE clock, the same scheme, clock and starting
                // frame as PlayStagedReloadAudio (#354/#356/#473). A chain of WaitForSeconds
                // resumes on the first frame at or after each deadline, so a commit loop built from
                // them drifts a frame per beat away from the cue coroutine it is supposed to
                // coincide with — and these two loops have to stay coincident, because the cue IS
                // the announcement of the commit. See ReloadElapsed for which clock that is.
                float origin = Time.time;
                float beat = LguFirearmMath.ScaleReloadBeat(Mathf.Max(0f, config.ReloadStartSeconds), durationScale);
                while (ReloadElapsed(origin, durationScale) < beat)
                    yield return null;

                // A staged weapon with no authored empty duration keeps the per-round loop when
                // the magazine ran dry — see WeaponConfig.HasStagedEmptyReload. Without the gate
                // the Revolver's commonest reload (five empty chambers) would take the Kar98K's
                // one-motion branch, land all five rounds at once, and play one chamber sound.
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
                    // The round is committed at the HEAD of its beat, which is the instant
                    // PlayStagedReloadAudio plays that beat's loop cue (#356). Committing at the
                    // TAIL put every cue one whole ReloadPerRoundSeconds ahead of the round it
                    // announced — the Heavy Shotgun's slug-in sounded 0.9 s before the shell it
                    // described reached the tube — and made an interrupted reload drop the shell
                    // the player had just heard load.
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
            _reloadRoutine = null;
            SetBodyBool("ReloadShotgun", value: false);
            // Only the vanilla fallback brackets a reload with two clips. An authored take is the
            // whole sequence, so a finish clip on top of it would double the last beat.
            if (!HasAuthoredReloadAudio)
                PlayLocalClip(ReloadFinishClip, 1f);
            // Releases a slide left locked open by the last round.
            _propAnimation?.PlayRest();
            RestoreReloadPlaybackSpeed();

            Y4NGZWeaponNet.PublishReload(
                NetworkObjectId, starting: false, magazineAfter: Magazine, _reloadDurationScale);
            _reloadDurationScale = 1f;
            PublishState();
            AmmoCounterHud.RequestImmediateRefresh();
        }

        private int CommitReloadRounds(WeaponConfig config, int requested)
        {
            if (config == null || requested <= 0)
                return 0;

            int count = Mathf.Min(requested, Mathf.Max(0, config.MagazineSize - Magazine));
            if (count <= 0)
                return 0;

            if (!AmmoReserve.TryConsume(config.AmmoType, count))
            {
                count = Mathf.Min(count, AmmoReserve.Get(config.AmmoType));
                if (count <= 0 || !AmmoReserve.TryConsume(config.AmmoType, count))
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
                    NetworkObjectId, starting: false, magazineAfter: Magazine, _reloadDurationScale);
                PublishState();
                AmmoCounterHud.RequestImmediateRefresh();
            }

            _reloadDurationScale = 1f;
        }

        internal void OnRemoteReload(bool starting, int magazineAfter, float durationScale)
        {
            if (IsOwner)
                return; // the owner drives its own reload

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
                // Magazine still carries the pre-reload count here, so the same empty/tac choice the
                // owner made reproduces on this client without putting it on the wire.
                SetBodyBool("ReloadShotgun", value: true);
                WeaponConfig config = Config;
                int roundsDrawn = Mathf.Max(1, magazineAfter - Magazine);
                bool wasEmpty = Magazine <= 0;
                // The owner's Sleight of Hand scale (#443), so this client's cues and animation
                // end when the owner's reload does.
                _reloadDurationScale = durationScale;
                float playbackSpeed = LguFirearmMath.ReloadPlaybackSpeed(durationScale);
                float bodySpeed = WeaponThirdPersonAnimation.OnNativeReloadStarted(
                    this, playerHeldBy, wasEmpty, roundsDrawn, playbackSpeed);
                _propAnimation?.PlayReload(wasEmpty, roundsDrawn, bodySpeed);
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
                Magazine = magazineAfter;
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

        internal void OnRemoteState(int magazine, bool safetyOn, bool reloading, bool authoritative)
        {
            // The owner is the authority on its own weapon — except for the server's grab-time
            // correction, which exists precisely because a new owner's local copy may be stale.
            if (IsOwner && !authoritative)
                return;

            // A correction that lands while the owner's own reload is committing rounds (#475 M13)
            // is rebased, not taken as-is: the server's count predates this reload (the owner's
            // grab reached it before any reload message), so the rounds this reload has already
            // drawn from the reserve go on top of it. Taking it raw erased those rounds; skipping it
            // let the stale pre-grab count this correction exists to replace win again. The later
            // commits still add on top and stay capped by the free space.
            if (IsOwner && ReloadInFlight)
            {
                WeaponConfig config = Config;
                int rebased = magazine + _reloadCommittedRounds;
                Magazine = config != null
                    ? Mathf.Clamp(rebased, 0, Mathf.Max(0, config.MagazineSize))
                    : Mathf.Max(0, rebased);
            }
            else
            {
                Magazine = magazine;
            }

            SafetyOn = safetyOn;

            // Never strand the owner's reload flag on from a correction: the coroutine that would
            // clear it belongs to whoever held the weapon before this grab.
            if (!IsOwner || !authoritative)
                IsReloading = reloading;

            if (authoritative)
                AmmoCounterHud.RequestImmediateRefresh();
        }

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

        private void PlayLocalClip(AudioClip clip, float volume)
        {
            if (clip == null)
                return;
            if (_audio == null)
                _audio = GetComponent<AudioSource>();
            _audio?.PlayOneShot(clip, volume);
        }

        /// <summary>Next authored fire variation, or the single fallback clip when this weapon has
        /// no authored set. Null entries are skipped so a partly-resolved set still cycles.</summary>
        private AudioClip PickFireClip(out bool authored)
        {
            authored = false;
            if (FireClips == null || FireClips.Length == 0)
                return FireClip;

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
        /// Playback volume for a clip. Only authored clips are lifted: the vanilla shotgun samples
        /// still filling the unauthored slots are already mixed against the game, so applying the
        /// same gain to them would push them out of balance instead of correcting anything.
        /// </summary>
        private static float ClipVolume(bool authored)
        {
            if (!authored)
                return 1f;
            BepInEx.Configuration.ConfigEntry<float> gain = Plugin.WeaponsAuthoredAudioGain;
            return gain != null ? Mathf.Max(0f, gain.Value) : 1f;
        }

        /// <summary>Playback volume for one staged-reload cue. A null slot still returns a volume
        /// because <see cref="PlayLocalClip"/> is the thing that drops it; only a resolved clip that
        /// is genuinely a bundled sample takes the authored-gain correction.</summary>
        private float StageClipVolume(AudioClip clip) =>
            ClipVolume(clip != null && ApplyAuthoredGainToReloadClips);

        /// <summary>True once this weapon has any authored reload take, which changes a reload from a
        /// start/finish bracket into one continuous sequence.</summary>
        private bool HasStagedReloadAudio =>
            ReloadStageStartClip != null || ReloadStageLoopClip != null || ReloadStageEndClip != null;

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
                while (ReloadElapsed(origin, durationScale) < beat)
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
