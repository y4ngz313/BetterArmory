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

        private int _fireClipCursor;

        /// <summary>Which muzzle flash from the weapon VFX bundle this weapon uses. A plain string
        /// for the same reason as <see cref="ConfigId"/> — it survives Object.Instantiate onto every
        /// spawned network instance.</summary>
        public string MuzzleFlashPrefabName = WeaponVfxRuntimeAssets.MuzzleFlash01;

        /// <summary>Per-weapon multiplier applied after the global muzzle-flash tuning value.</summary>
        public float MuzzleFlashScale = 1f;

        public bool IsReloading { get; private set; }

        internal EnemyAI HeldByEnemy { get; private set; }

        private WeaponConfig _config;
        private float _nextFireTime;
        /// <summary>Owner-local: the use button is held on a <see cref="WeaponFireMode.FullAutoHitscan"/>
        /// weapon. Never set for other fire modes, so semi-auto behavior is untouched.</summary>
        private bool _triggerHeld;
        private uint _nextShotId = 1u;
        private uint _lastAppliedShotId;
        private Coroutine _reloadRoutine;
        private Coroutine _reloadAudioRoutine;
        private PlayerControllerB _previousPlayerHeldBy;
        private AudioSource _audio;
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

            if (!buttonDown || !IsOwner || IsReloading)
            {
                if (WeaponVfxDiagnostics.Once("activate.gated"))
                    WeaponVfxDiagnostics.Emit(
                        $"ItemActivate returned early: buttonDown={buttonDown} isOwner={IsOwner} " +
                        $"isReloading={IsReloading}.");
                return;
            }

            WeaponConfig config = Config;
            if (config == null)
            {
                if (WeaponVfxDiagnostics.Once("activate.noconfig"))
                    WeaponVfxDiagnostics.Emit($"ItemActivate returned early: no config for '{ConfigId}'.");
                return;
            }

            if (Magazine <= 0)
            {
                if (WeaponVfxDiagnostics.Once("activate.empty"))
                    WeaponVfxDiagnostics.Emit(
                        $"ItemActivate branch=RELOAD (magazine empty, reserve=" +
                        $"{AmmoReserve.Get(config.AmmoType)} {config.AmmoType}).");
                BeginReload();
                return;
            }

            if (SafetyOn)
            {
                if (WeaponVfxDiagnostics.Once("activate.safety"))
                    WeaponVfxDiagnostics.Emit("ItemActivate branch=SAFETY ON (dry fire; press Q to disengage).");
                PlayLocalClip(DryFireClip, 1f);
                return;
            }

            if (Time.time < _nextFireTime)
                return;

            _nextFireTime = Time.time + config.ResolveFireInterval();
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
            if (config == null || IsReloading || SafetyOn || Magazine <= 0)
                return; // burst pauses; the click path owns dry-fire and reload feedback

            if (Time.time < _nextFireTime)
                return;

            _nextFireTime = Time.time + config.ResolveFireInterval();
            FireOnce(config);
        }

        private void FireOnce(WeaponConfig config)
        {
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
            ApplyShot(shotId, origin, forward, spreadDegrees, playerHeldBy);

            Y4NGZWeaponNet.PublishShot(NetworkObjectId, shotId, origin, forward, spreadDegrees);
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
        /// shot so every machine traces the same pattern (#113).</summary>
        private void ApplyShot(
            uint shotId, Vector3 origin, Vector3 forward, float spreadDegrees, PlayerControllerB firedBy)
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
            WeaponMuzzleFlash.Play(
                gameObject,
                Landmarks,
                MuzzleFlashPrefabName,
                forward,
                (Plugin.WeaponsMuzzleFlashScale != null ? Plugin.WeaponsMuzzleFlashScale.Value : 1f)
                    * Mathf.Max(0.01f, MuzzleFlashScale),
                this,
                playerHeldBy);

            uint seed = Y4NGZWeaponNet.DeriveSeed(NetworkObjectId, shotId);
            List<WeaponHit> hits = Y4NGZWeaponBallistics.ResolveShot(
                this, config, origin, forward, seed, spreadDegrees, firedBy);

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
            if (_audio == null)
                _audio = GetComponent<AudioSource>();

            AudioClip shot = PickFireClip(out bool shotAuthored);
            if (_audio != null && shot != null)
            {
                _audio.pitch = Random.Range(0.94f, 1.06f);
                _audio.PlayOneShot(shot, ClipVolume(shotAuthored));
                WalkieTalkie.TransmitOneShotAudio(_audio, shot, 0.85f);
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
                    PlayLocalClip(clip, ClipVolume(authored: true));
                else
                    StartCoroutine(PlayFireMechanicalClipAfterDelay(clip, delay));
            }
        }

        private IEnumerator PlayFireMechanicalClipAfterDelay(AudioClip clip, float delaySeconds)
        {
            yield return new WaitForSeconds(delaySeconds);
            PlayLocalClip(clip, ClipVolume(authored: true));
        }

        /// <summary>A shot published by another client. Resolves cosmetics everywhere and — on the
        /// server — the authoritative enemy damage.</summary>
        internal void OnRemoteShot(uint shotId, Vector3 origin, Vector3 forward, float spreadDegrees)
        {
            // The owner already applied this locally before publishing. Applying it again would
            // double the damage and double the audio.
            if (IsOwner && shotId == _lastAppliedShotId)
                return;

            Magazine = Mathf.Max(0, Magazine - 1);
            ApplyShot(shotId, origin, forward, spreadDegrees, playerHeldBy);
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
            if (!IsReloading && Magazine < capacity)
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

        private void BeginReload()
        {
            if (!IsOwner || IsReloading)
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
                return;
            }

            int magazineAfter = Magazine + drawn;

            // Cancel any in-flight reload BEFORE claiming the flag, not after. StopReload clears
            // IsReloading, so ordering it second left the re-entry guard in BeginReload open for the
            // whole ReloadSeconds window. PROVEN IN GAME 2026-07-27: a second trigger inside that
            // window recomputed magazineAfter from the still-unchanged Magazine, cancelled the first
            // routine, and committed 1 round — spending the entire reserve to chamber one
            // ("reload drew 7 ... 7/7" immediately followed by "reload drew 1 ... 1/7").
            StopReload();

            IsReloading = true;
            Y4NGZWeaponNet.PublishReload(NetworkObjectId, starting: true, magazineAfter: magazineAfter);

            _reloadRoutine = StartCoroutine(
                ReloadRoutine(config, wasEmpty: Magazine <= 0, roundsDrawn: drawn));

            Plugin.Log?.LogInfo(
                $"[Y4NGZNative] {config.DisplayName} reload staged {drawn} {config.AmmoType} " +
                $"(reserve currently {available}); magazine target " +
                $"{magazineAfter}/{config.MagazineSize}.");
        }

        private IEnumerator ReloadRoutine(
            WeaponConfig config, bool wasEmpty, int roundsDrawn)
        {
            WeaponThirdPersonAnimation.OnNativeReloadStarted(
                this, playerHeldBy, wasEmpty, roundsDrawn);
            SetBodyBool("ReloadShotgun", value: true);
            WeaponFirstPersonAnimation.OnWeaponReloadStarted(
                this, playerHeldBy, wasEmpty, roundsDrawn);
            _propAnimation?.PlayReload(wasEmpty, roundsDrawn);
            if (config.HasStagedReload && HasStagedReloadAudio)
                _reloadAudioRoutine = StartCoroutine(
                    PlayStagedReloadAudio(config, wasEmpty, roundsDrawn));
            else
            {
                AudioClip take = PickReloadClip(wasEmpty, out bool takeAuthored);
                PlayLocalClip(take, ClipVolume(takeAuthored));
            }

            if (config.HasStagedReload)
            {
                yield return new WaitForSeconds(Mathf.Max(0f, config.ReloadStartSeconds));
                // A staged weapon with no authored empty duration keeps the per-round loop when
                // the magazine ran dry — see WeaponConfig.HasStagedEmptyReload. Without the gate
                // the Revolver's commonest reload (five empty chambers) would take the Kar98K's
                // one-motion branch, land all five rounds at once, and play one chamber sound.
                if (wasEmpty && config.HasStagedEmptyReload)
                {
                    float middle = Mathf.Max(0f, config.ReloadEmptySeconds
                        - config.ReloadStartSeconds - config.ReloadEndSeconds);
                    yield return new WaitForSeconds(middle);
                    CommitReloadRounds(config, roundsDrawn);
                }
                else
                {
                    float perRound = Mathf.Max(0f, config.ReloadPerRoundSeconds);
                    for (int i = 0; i < roundsDrawn; i++)
                    {
                        yield return new WaitForSeconds(perRound);
                        if (CommitReloadRounds(config, 1) <= 0)
                            break;
                    }
                }
                yield return new WaitForSeconds(Mathf.Max(0f, config.ReloadEndSeconds));
            }
            else
            {
                yield return new WaitForSeconds(
                    Mathf.Max(0.1f, config.ResolveReloadDuration(wasEmpty, roundsDrawn)));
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

            Y4NGZWeaponNet.PublishReload(NetworkObjectId, starting: false, magazineAfter: Magazine);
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
            PublishState();
            AmmoCounterHud.RequestImmediateRefresh();
            return count;
        }

        /// <summary>Cancel an in-flight reload and leave no animator state behind. Called from every
        /// path that can interrupt one: pocket, discard, despawn, round end.</summary>
        private void StopReload()
        {
            if (_reloadRoutine != null)
            {
                StopCoroutine(_reloadRoutine);
                _reloadRoutine = null;
            }
            if (_reloadAudioRoutine != null)
            {
                StopCoroutine(_reloadAudioRoutine);
                _reloadAudioRoutine = null;
            }

            bool wasReloading = IsReloading;
            if (wasReloading)
            {
                IsReloading = false;
                PlayerControllerB holder = playerHeldBy ?? _previousPlayerHeldBy;
                SetBodyBool("ReloadShotgun", value: false, holder);
                _propAnimation?.PlayRest();
            }

            if (wasReloading && IsOwner)
            {
                Y4NGZWeaponNet.PublishReload(NetworkObjectId, starting: false, magazineAfter: Magazine);
                PublishState();
                AmmoCounterHud.RequestImmediateRefresh();
            }
        }

        internal void OnRemoteReload(bool starting, int magazineAfter)
        {
            if (IsOwner)
                return; // the owner drives its own reload

            IsReloading = starting;
            if (starting)
            {
                // Magazine still carries the pre-reload count here, so the same empty/tac choice the
                // owner made reproduces on this client without putting it on the wire.
                SetBodyBool("ReloadShotgun", value: true);
                WeaponConfig config = Config;
                int roundsDrawn = Mathf.Max(1, magazineAfter - Magazine);
                bool wasEmpty = Magazine <= 0;
                WeaponThirdPersonAnimation.OnNativeReloadStarted(
                    this, playerHeldBy, wasEmpty, roundsDrawn);
                _propAnimation?.PlayReload(wasEmpty, roundsDrawn);
                if (config != null && config.HasStagedReload && HasStagedReloadAudio)
                    _reloadAudioRoutine = StartCoroutine(
                        PlayStagedReloadAudio(config, wasEmpty, roundsDrawn));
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
                if (!HasAuthoredReloadAudio)
                    PlayLocalClip(ReloadFinishClip, 1f);
                _propAnimation?.PlayRest();
            }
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

            Magazine = magazine;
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

        /// <summary>True once this weapon has any authored reload take, which changes a reload from a
        /// start/finish bracket into one continuous sequence.</summary>
        private bool HasStagedReloadAudio =>
            ReloadStageStartClip != null || ReloadStageLoopClip != null || ReloadStageEndClip != null;

        private bool HasAuthoredReloadAudio =>
            ReloadTacClip != null || ReloadEmptyClip != null || HasStagedReloadAudio;

        private IEnumerator PlayStagedReloadAudio(
            WeaponConfig config, bool wasEmpty, int roundsDrawn)
        {
            PlayLocalClip(ReloadStageStartClip, ClipVolume(ReloadStageStartClip != null));
            yield return new WaitForSeconds(Mathf.Max(0f, config.ReloadStartSeconds));

            // Gated on the same HasStagedEmptyReload as ReloadRoutine's commit loop, or the sound
            // and the rounds would disagree about how many beats the reload has.
            bool singleMotionEmpty = wasEmpty && config.HasStagedEmptyReload;
            int inserts = singleMotionEmpty ? 1 : Mathf.Max(1, roundsDrawn);
            float middleDuration = singleMotionEmpty
                ? Mathf.Max(0f, config.ReloadEmptySeconds
                    - config.ReloadStartSeconds - config.ReloadEndSeconds)
                : Mathf.Max(0f, config.ReloadPerRoundSeconds);
            for (int i = 0; i < inserts; i++)
            {
                PlayLocalClip(ReloadStageLoopClip, ClipVolume(ReloadStageLoopClip != null));
                yield return new WaitForSeconds(middleDuration);
            }

            PlayLocalClip(ReloadStageEndClip, ClipVolume(ReloadStageEndClip != null));
            yield return new WaitForSeconds(Mathf.Max(0f, config.ReloadEndSeconds));
            _reloadAudioRoutine = null;
        }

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
