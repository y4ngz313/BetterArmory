using System;
using System.Collections.Generic;
using System.Globalization;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Chainsaw presentation (#531): engine and pull audio, the world prop's <c>Revving</c> bool
    /// and <c>Pull</c> trigger, and the first- and third-person rev and pull gestures. The engine
    /// is an enveloped mix of the saw's existing clips (#675, <see cref="ChainsawAudioRules"/>): the
    /// idle and running loops crossfaded by a smoothed throttle, the rev one-shot on top, and fades
    /// instead of cuts; the rev-down, the stall and the cutting bog are the running loop's gain and
    /// pitch, not clips. Each creature contact tick (#675 S2) also draws the blood at the bar this
    /// peer sees (or the impact where no blood draws), keeps sustained BloodFX blood on the
    /// creature while the contact holds (the BloodVFX 1.1.5 wound, #765 W9-D2: a gush parented to
    /// the bone the host cut, a slash per cut and one body mark; the 1.1.4 spray where the wound
    /// API is missing; nothing without BloodFX), and gives the local holder's first-person prop its
    /// bite; a cut player gets the wound API's slash alone. The replicated <c>Bloody</c> shows on
    /// the bar as a tint of the chain's teeth (<c>Blades</c>) through property blocks, with the
    /// vanilla blood decal on top where that can draw.
    /// While the running bar touches something every peer hears this saw's cut sound, a
    /// material-selected loop (wood, metal, concrete, flesh) that follows the host's contact ticks
    /// and, for the local holder, the first-person bar probe (#675 W8-C3,
    /// <see cref="ChainsawContactAudioRules"/>).
    /// While the host's world-contact ticks keep coming, every peer also draws the surface's looping
    /// contact effect at the cut (sparks, dust and grit, sawdust and chips), never the firearm
    /// impact burst (#765 W9-C, <see cref="ChainsawContactVfx"/>).
    ///
    /// <b>Pure output.</b> It reads the frame the core half (<c>ChainsawDriver.cs</c>) builds from
    /// the replicated state after every update, and the contact ticks the core passes to
    /// <c>PresentationContact</c>, and never writes that state back, so the server, the holder and
    /// every remote run the same code and differ only in what the frame says. Every decision is an
    /// edge against the previous frame (the audio's cues are the engine state's changes), which is
    /// what keeps it allocation-free and keeps a one-shot from replaying on a frame that merely
    /// repeats the state.
    ///
    /// Every member here carries the <c>_fx</c> prefix; the core half never uses it, so the two
    /// files of the partial class cannot collide.
    /// </summary>
    internal sealed partial class ChainsawDriver
    {
        /// <summary>Animator bool on <c>BA_Chainsaw_World</c> (C1 asset contract).</summary>
        private const string _fxRevvingBool = "Revving";
        /// <summary>Animator trigger on the world prop, fired on each pull start when the controller
        /// declares it (the prop may not have one; <see cref="WeaponPropAnimation.SetTrigger"/>).</summary>
        private const string _fxPullTrigger = "Pull";
        /// <summary>The FP prop can be re-created by the Interactions session (a self-heal, a camera
        /// switch), and a fresh prop starts with <c>Revving</c> false, so the local holder's state is
        /// written again at this cadence instead of only on change.</summary>
        private const float _fxFpReassertSeconds = 0.5f;
        private const float _fxMaxDistance = 30f;
        private const float _fxMinPullDuration = 0.05f;
        /// <summary>A pull that ended within this of its full length completed (its sound keeps its
        /// tail); earlier it was interrupted. Remotes only extrapolate the pull's elapsed time
        /// between snapshots, so the slack covers one active heartbeat plus a frame.</summary>
        private const float _fxPullCompleteSlackSeconds = ChainsawRules.HeartbeatActiveSeconds + 0.05f;

        // The five clips are shared by every chainsaw and resolved once per session:
        // WeaponModelRuntimeAssets.LoadClip warns on every miss, so a missing bundle is reported
        // once, not once per spawned saw. Bundles are never unloaded, so the references stay valid.
        // A null clip silences only its own voice; the mix runs the same.
        private static bool _fxClipsResolved;
        private static AudioClip _fxIdleLoopClip;
        private static AudioClip _fxRunningLoopClip;
        private static AudioClip _fxRevClip;
        private static AudioClip _fxPullCatchClip;
        private static AudioClip _fxPullFailClip;

        private Y4NGZWeaponBase _fxWeapon;
        private AudioSource _fxIdleSource;
        private AudioSource _fxRunningSource;
        /// <summary>The rev one-shot, played with <c>PlayOneShot</c> so a re-trigger layers over a
        /// tail instead of cutting it; its fades act on the volume.</summary>
        private AudioSource _fxAccelSource;
        /// <summary>The pull sounds alone, played with <c>PlayOneShot</c>: the engine never cuts a
        /// pull, and a new pull never cuts the last one's tail.</summary>
        private AudioSource _fxPullSource;
        /// <summary>This saw's mix on this peer (<see cref="ChainsawAudioRules.Step"/>).</summary>
        private ChainsawAudioMix _fxMix;
        /// <summary>When this peer last saw a contact tick (<c>PresentationContact</c>).</summary>
        private float _fxLastContactAt = float.NegativeInfinity;
        /// <summary>An interrupted pull's sound is fading out (<see cref="_fxStepPullFade"/>).</summary>
        private bool _fxPullFading;
        /// <summary>Stops deferred by one frame (#675): a voice whose gain reached 0 this frame is
        /// written silent now and stopped at the start of the next
        /// (<see cref="_fxRunPendingStops"/>), so no source is stopped at a volume it was still
        /// rendering. Starting the voice again cancels its pending stop.</summary>
        private bool _fxLoopsStopPending;
        private bool _fxAccelStopPending;
        private bool _fxPullStopPending;

        // ---- Cut sound (#675 W8-C3), on every peer that has the saw ----
        private const string _fxContactChildName = "Y4NGZ_ChainsawContact";
        // The cut loops' clips (Chainsaw_CutWood, Chainsaw_CutMetal, Chainsaw_CutConcrete,
        // Chainsaw_CutFlesh) are shared by every saw and come from their own audio-only bundle through
        // ChainsawCutAudioAssets, looked up at each voice start (_fxContactClip). A missing one
        // silences its material only.
        /// <summary>A material whose clip is missing is logged once per session
        /// (indexed by <see cref="ChainsawContactMaterial"/>).</summary>
        private static readonly bool[] _fxContactMissingLogged = new bool[5];

        /// <summary>This saw's cut loop on this peer: the ticks it has seen and its voices.</summary>
        private ChainsawContactSaw _fxContact;
        /// <summary>The two looping sources on the child object, created on first use. The voice
        /// plays on <c>_fxContactSources[_fxContactVoice]</c>, a cross-fade's tail on the other; a
        /// switch flips the index.</summary>
        private AudioSource[] _fxContactSources;
        private bool[] _fxContactStopPending;
        private int _fxContactVoice;
        /// <summary>The holder the loop belongs to; a different one resets it.</summary>
        private PlayerControllerB _fxContactHolder;
        /// <summary>The owner's probe colliders last classified and their materials (two slots,
        /// replaced alternately).</summary>
        private Collider _fxProbeCollider0, _fxProbeCollider1;
        private ChainsawContactMaterial _fxProbeMaterial0, _fxProbeMaterial1;
        private int _fxProbeNextSlot;
        /// <summary>The child object holding the two sources, and how often this episode's material
        /// switched (logged once, then counted on the stop line).</summary>
        private GameObject _fxContactChild;
        private int _fxContactSwitches;

        // ---- World contact effect (#765 W9-C), on every peer that has the saw ----
        /// <summary>This saw's looping contact emitters on this peer, created on the first world
        /// contact.</summary>
        private ChainsawContactVfx _fxContactVfx;
        /// <summary>A world contact presentation that threw is logged once per session.</summary>
        private static bool _fxWorldContactFailureLogged;

        /// <summary>False until the first frame after init or stop: that frame adopts the pulling
        /// flag as it stands instead of treating it as an edge. The pull serial's baseline is
        /// <see cref="_fxPull"/>'s.</summary>
        private bool _fxStarted;
        private WeaponPropAnimation _fxProp;
        private bool _fxPropRevving;
        private PlayerControllerB _fxTpHolder;
        private bool _fxTpRevving;
        private bool _fxTpSent;
        private PlayerControllerB _fxFpHolder;
        private bool _fxFpRevving;
        private float _fxNextFpAssertAt;
        private bool _fxPulling;
        private float _fxPullElapsed;
        private float _fxPullDuration;
        /// <summary>The pulls this peer has presented (<see cref="ChainsawRules.StepPullPresentation"/>):
        /// a baseline adopted on a server-backed frame, or at once by the local holder, so a late
        /// joiner mid-pull neither plays the pull nor hears it from its middle while the holder
        /// still presents a pull it predicts before its first State.</summary>
        private ChainsawPullPresentation _fxPull;
        /// <summary>This peer told the holder's third-person body a pull started and has not yet
        /// told it the pull ended.</summary>
        private bool _fxTpPullActive;
        /// <summary>The holder this peer last told the third-person body a wall lift for, that
        /// lift's wire byte (#765 W9-B, <see cref="_fxApplyTpLift"/>; 0 is none or told 0), and when
        /// a non-zero lift is told again unchanged.</summary>
        private PlayerControllerB _fxLiftHolder;
        private byte _fxLiftSent;
        private float _fxLiftRefreshAt;

        // ---- Creature contact (#675 S2) ----
        /// <summary>The bloody bar re-reads <see cref="WeaponCreatureBlood.IsAvailable"/> at most this
        /// often: the bridge reads a reflected property (a boxed bool) on every call.</summary>
        private const float _fxBloodAvailableRecheckSeconds = 1f;
        /// <summary>How often a bloody bar looks again for a world model not yet mounted.</summary>
        private const float _fxBarRootRetrySeconds = 0.5f;
        /// <summary>The spray's pose, bound once (<see cref="_fxPollSprayPose"/>), so opening a stream
        /// allocates no delegate.</summary>
        private ChainsawSprayPose _fxSprayPose;
        /// <summary>The open spray's stream key (<see cref="ChainsawContactRules.SprayStreamKey"/>);
        /// 0 is none.</summary>
        private int _fxSprayKey;
        /// <summary>The frame this stream opened or its pose last returned true. BloodFX polls
        /// every live stream each frame; no polls means it was evicted (-1 is none).</summary>
        private int _fxSprayPolledFrame = -1;
        /// <summary>The creature and holder the spray belongs to; either changing ends it.</summary>
        private EnemyAI _fxSprayEnemy;
        private PlayerControllerB _fxSprayHolder;
        /// <summary>The spray's last contact tick: its point, its spray direction, when
        /// (<c>Time.time</c>; -1 is none) and the cut interval that sizes its hold.</summary>
        private Vector3 _fxSprayContact;
        private Vector3 _fxSprayDirection;
        /// <summary>The local holder's stream leaves the host's contact on the creature (#765, first
        /// person is the intent): the event's point in the space of the bone the event named
        /// (<see cref="_fxSprayOwnerBone"/>), so it rides that bone between ticks and re-poses from
        /// it every frame. Off for everyone else, whose stream keeps the bar point
        /// (<see cref="_fxBloodPoint"/>).</summary>
        private bool _fxSprayOwnerPose;
        private Transform _fxSprayOwnerBone;
        private Vector3 _fxSprayOwnerLocalOrigin;
        private float _fxSprayContactAt = -1f;
        private float _fxSprayInterval;
        /// <summary>This peer has seen the saw revving since the spray opened, so a rev that stops
        /// now is the holder letting go (<see cref="ChainsawContactRules.ResolveSprayEnd"/>).</summary>
        private bool _fxSprayRevSeen;

        // ---- Creature wound (#765 W9-D2): BloodVFX 1.1.5, preferred over the spray ----
        /// <summary>The open wound's key (<see cref="ChainsawWoundRules.WoundKey"/>); 0 is none.
        /// One wound per saw on this peer.</summary>
        private int _fxWoundKey;
        /// <summary>The creature and holder the wound belongs to (<see cref="ChainsawWoundRules.ResolveWoundEnd"/>).</summary>
        private EnemyAI _fxWoundEnemy;
        private PlayerControllerB _fxWoundHolder;
        /// <summary>The transform the wound rides (the bone the host's contact named, else the
        /// creature's root) and the wound's point in its space, so the move rule measures from where
        /// the wound is now (<see cref="ChainsawWoundRules.MoveDistanceMetres"/>).</summary>
        private Transform _fxWoundAnchor;
        private Vector3 _fxWoundLocalPoint;
        /// <summary>The wound's last contact event (<c>Time.time</c>; -1 is none) and the cut
        /// interval of that event: the linger (<see cref="ChainsawWoundRules.IsWoundExpired"/>) and
        /// whether the wound still holds the cut (<see cref="ChainsawContactRules.IsContactHeld"/>).</summary>
        private float _fxWoundAt = -1f;
        private float _fxWoundInterval;
        /// <summary>This peer has seen the saw revving since the wound opened, so a rev that stops
        /// now is the holder letting go (#765 W11-A, <see cref="ChainsawWoundRules.ResolveWoundEnd"/>).</summary>
        private bool _fxWoundRevSeen;
        /// <summary>The bar's blood, 0 clean to 1 (<see cref="ChainsawContactRules.StepBloodTint"/>):
        /// the teeth tint's blend and, where it draws, the decal's fade.</summary>
        private float _fxBloodTint;
        /// <summary><see cref="WeaponCreatureBlood.IsAvailable"/> as the bar last read it, and when
        /// it reads it again.</summary>
        private bool _fxBloodAvailable;
        private float _fxBloodAvailableAt = float.NegativeInfinity;
        /// <summary>How often the bar's blood has risen from clean on this saw, and the decal roll
        /// that rise drew (<see cref="ChainsawContactRules.BarDecalRollDegrees"/>).</summary>
        private int _fxBarBloodSerial;
        private float _fxBarBloodRoll;
        /// <summary>When a world model not yet mounted is looked for again while the bar is bloody.</summary>
        private float _fxBarRootSearchAt = float.NegativeInfinity;
        /// <summary>The bloody bar on each visual: the world model's, and the local holder's
        /// first-person prop's. Created on the first bloody frame.</summary>
        private _fxBarBloodVisual _fxBarWorld;
        private _fxBarBloodVisual _fxBarFp;

        partial void PresentationInit(Y4NGZWeaponBase weapon)
        {
            _fxWeapon = weapon;
            if (weapon == null)
                return;

            _fxResolveClips();
            GameObject root = weapon.gameObject;
            if (_fxIdleSource == null)
                _fxIdleSource = _fxCreateSource(root, loop: true);
            if (_fxRunningSource == null)
                _fxRunningSource = _fxCreateSource(root, loop: true);
            if (_fxAccelSource == null)
                _fxAccelSource = _fxCreateSource(root, loop: false);
            if (_fxPullSource == null)
                _fxPullSource = _fxCreateSource(root, loop: false);
            _fxStarted = false;
        }

        partial void PresentationApply(ChainsawPresentationFrame frame)
        {
            if (_fxWeapon == null)
                return;

            ChainsawState state = frame.State;
            PlayerControllerB holder = frame.Holder;
            bool revving = frame.Equipped && state.Revving;

            if (!_fxStarted)
            {
                _fxStarted = true;
                _fxPulling = state.Pulling;
                _fxPull = default;
            }

            _fxApplyAudio(in state, frame.Equipped, frame.HostCutIntervalSeconds);
            _fxApplyContact(in frame, ChainsawRules.ResolveEngineSound(state, frame.Equipped) == ChainsawEngineSound.Running);
            _fxContactVfx?.Tick(Time.time, frame.Equipped, revving, frame.HostCutIntervalSeconds);
            _fxApplyWorldProp(revving);
            _fxApplyThirdPerson(holder, revving);
            _fxApplyTpLift(holder, frame.Equipped ? frame.Lift : (byte)0);
            _fxApplyFirstPerson(frame.IsLocalHolder ? holder : null, frame.Equipped, revving);
            _fxApplyPull(in state, holder, frame.IsLocalHolder, frame.OwnerPending, frame.StateKnown);
            _fxStepSpray(holder, frame.Equipped, revving, frame.HostCutIntervalSeconds);
            _fxStepWound(holder, frame.Equipped, revving);
            _fxApplyBarBlood(frame.BarBloody, frame.IsLocalHolder);
        }

        /// <summary>Despawn: the object is going away, so this is the one hard stop of every
        /// voice; the mix and the contact stamp start over. The creature spray or wound ends, the
        /// local holder's bite releases, the holder's third-person wall lift returns to 0 (#765 W9-B),
        /// and the bloody bar drops to clean at once: its decals destroyed, its tint blocks
        /// removed (#675 S2, #765 W9-D2).</summary>
        partial void PresentationStop()
        {
            _fxStopVoice(_fxIdleSource);
            _fxStopVoice(_fxRunningSource);
            _fxStopVoice(_fxAccelSource);
            _fxStopVoice(_fxPullSource);
            _fxMix = default;
            _fxLastContactAt = float.NegativeInfinity;
            _fxPullFading = false;
            _fxLoopsStopPending = false;
            _fxAccelStopPending = false;
            _fxPullStopPending = false;
            _fxResetContact("despawn");
            _fxContactVfx?.Teardown(ChainsawContactVfxLifecycle.Despawned);
            _fxEndSpray("despawn");
            _fxEndWound("despawn");
            _fxResetBarBlood();

            if (_fxWeapon != null)
            {
                WeaponFirstPersonAnimation.ReleaseChainsawCreatureContact(_fxWeapon);
                WeaponPropAnimation prop = _fxWeapon.PropAnimation;
                if (prop != null)
                    prop.SetBool(_fxRevvingBool, false);
                if (_fxTpHolder != null && _fxTpSent)
                    WeaponThirdPersonAnimation.OnNativeContinuousState(_fxWeapon, _fxTpHolder, false);
                if (_fxLiftHolder != null && _fxLiftSent != 0)
                    WeaponThirdPersonAnimation.OnNativeChainsawLift(_fxWeapon, _fxLiftHolder, 0f);
                if (_fxFpHolder != null)
                {
                    WeaponFirstPersonAnimation.SetContinuousFiring(_fxWeapon, _fxFpHolder, false);
                    WeaponFirstPersonAnimation.SetChainsawRevving(_fxWeapon, _fxFpHolder, false);
                }
                if (_fxPulling)
                    WeaponFirstPersonAnimation.OnWeaponReloadEnded(_fxWeapon);
                _fxEndTpPull();
            }

            _fxProp = null;
            _fxPropRevving = false;
            _fxTpHolder = null;
            _fxTpRevving = false;
            _fxTpSent = false;
            _fxTpPullActive = false;
            _fxLiftHolder = null;
            _fxLiftSent = 0;
            _fxLiftRefreshAt = 0f;
            _fxFpHolder = null;
            _fxFpRevving = false;
            _fxPulling = false;
            _fxPull = default;
            _fxStarted = false;
        }

        /// <summary>A contact tick on this peer (#675): the cutting bog holds while ticks keep
        /// coming. It needs Running (<see cref="ChainsawAudioRules.Step"/>). The local holder's
        /// first-person contact kick and camera shake take the tick too (#675 W8-C1,
        /// <see cref="WeaponFirstPersonAnimation.NoteChainsawContactTick"/>); a creature event's
        /// contact pose notes the same tick as a creature's (<c>PresentationContactPose</c>,
        /// #765 W9-E), and the creature's wins.</summary>
        partial void PresentationContact()
        {
            _fxLastContactAt = Time.time;
            if (_fxWeapon == null)
                return;

            PlayerControllerB holder = _fxWeapon.playerHeldBy;
            if (holder != null && holder == LocalPlayerLookup.Resolve())
                WeaponFirstPersonAnimation.NoteChainsawContactTick(_fxWeapon, holder);
        }

        /// <summary>One accepted world contact on this peer (#675 W8-C3, #765 W9-C), host and client
        /// alike: the ragged-chop mark when the host flagged it
        /// (<see cref="WeaponImpactEffects.PlayChainsawWorldContact"/>, never the firearm burst), the
        /// surface's looping contact effect at the point (<see cref="ChainsawContactVfx"/>, its spray
        /// along the bar <paramref name="strike"/> reflected off the surface), and a tick of the cut
        /// sound on the material the family and this peer's surface table name
        /// (<see cref="ChainsawDriver.WorldContactMaterial"/>).</summary>
        partial void PresentationWorldContact(
            WeaponWorldImpactFamily family, int surfaceIndex, Vector3 point, Vector3 normal, Vector3 strike,
            WeaponWorldContactKind kind)
        {
            try
            {
                WeaponImpactEffects.PlayChainsawWorldContact(point, normal, family, kind, strike);
                if (_fxWeapon != null)
                    (_fxContactVfx ??= new ChainsawContactVfx()).OnWorldContact(Time.time, family, point, normal, strike);
            }
            catch (Exception e)
            {
                if (!_fxWorldContactFailureLogged)
                {
                    _fxWorldContactFailureLogged = true;
                    Plugin.Log?.LogWarning($"[Chainsaw] World contact effect failed (logged once): {e}");
                }
            }

            if (_fxWeapon == null)
                return;

            _fxContact.NoteWorldTick(Time.time, WorldContactMaterial(family, surfaceIndex));
        }

        /// <summary>
        /// One creature contact tick on this peer (#675 S2), host and client alike, after the
        /// cutting bog's tick, from a decoded creature contact event (#765). <paramref name="material"/>
        /// is the host's, resolved from the creature (<see cref="ImpactMaterialCatalog.Resolve(EnemyAI)"/>,
        /// #675 W8-C2), and <paramref name="tint"/> is the host's blood colour for it, so every peer
        /// draws the same colour; <paramref name="bone"/> is the creature bone the host's contact
        /// named, as resolved here, <paramref name="localPoint"/> the event's point in its space, and
        /// <paramref name="point"/> and <paramref name="normal"/> the contact rebuilt in world space
        /// from this peer's bone. <b>Blood:</b> on a
        /// creature that bleeds, while creature blood is available, one burst at the point on the
        /// bar this peer sees nearest the contact (<see cref="_fxBloodPoint"/>), along the contact
        /// normal tipped up (<see cref="ChainsawContactRules.BloodSprayDirection"/>); whatever draws
        /// no burst (no BloodFX, a creature that does not bleed, a refused burst) draws the creature
        /// impact at the contact instead (sparks off a metal creature, nothing off a neutral one),
        /// always through <see cref="WeaponHostingApi.PlayCreatureImpact"/> and never as a world
        /// hit, so a creature collider without <c>EnemyAICollisionDetect</c> cannot leave a bullet
        /// hole (#680). <b>Sustained blood</b>, on a creature that bleeds
        /// (<see cref="ChainsawWoundRules.ResolveBloodRoute"/>, #765 W9-D2): the BloodVFX 1.1.5 wound
        /// (<see cref="_fxWoundTick"/>) whenever its API is bound, else the 1.1.4 spray
        /// (<see cref="_fxSprayTick"/>) while BloodFX has streams, else one log line, at most once per
        /// session, says why (<see cref="WeaponCreatureBlood.NoteStreamsUnavailable"/>). The local holder's contact
        /// pose is not here: every creature event poses before its creature resolves
        /// (<c>PresentationContactPose</c>, #765 W9-E).
        /// </summary>
        partial void PresentationCreatureContact(
            EnemyAI enemy, Collider collider, Transform bone, Vector3 localPoint, Vector3 point, Vector3 normal,
            ImpactMaterial material, Color tint, float cutIntervalSeconds)
        {
            bool bleeds = ImpactMaterialCatalog.Bleeds(material);
            ChainsawContactRules.BloodSprayDirection(normal.x, normal.y, normal.z, out float dx, out float dy, out float dz);
            Vector3 direction = new Vector3(dx, dy, dz);
            bool drawn = bleeds && WeaponCreatureBlood.IsAvailable
                && WeaponCreatureBlood.PlayAt(
                    enemy, material, tint, _fxBloodPoint(point, search: true), direction);
            if (!drawn)
                WeaponHostingApi.PlayCreatureImpact(point, normal, collider, WeaponCatalog.ChainsawId);

            if (_fxWeapon == null)
                return;

            // The creature's material is a tick of the cut sound; an ethereal one sounds nothing (#675 W8-C3).
            _fxContact.NoteCreatureTick(
                Time.time, ChainsawContactAudioRules.CreatureMaterial(_fxCreatureSurface(material)));

            PlayerControllerB holder = _fxWeapon.playerHeldBy;
            if (bleeds && enemy != null)
            {
                switch (ChainsawWoundRules.ResolveBloodRoute(
                    bleeds, WeaponCreatureBlood.WoundsAvailable, WeaponCreatureBlood.StreamsAvailable))
                {
                    case ChainsawBloodRoute.Wound:
                        _fxWoundTick(enemy, bone, holder, localPoint, point, normal, tint, cutIntervalSeconds);
                        break;
                    case ChainsawBloodRoute.Stream:
                        _fxSprayTick(enemy, bone, holder, localPoint, point, normal, direction, tint, cutIntervalSeconds);
                        break;
                    default:
                        WeaponCreatureBlood.NoteStreamsUnavailable("chainsaw");
                        break;
                }
            }
        }

        /// <summary>
        /// One creature, player or damageable contact event on this peer (#765 W9-E), host and
        /// client alike, after the holder gate and before the kind's own presentation, so a creature
        /// that does not resolve here still poses. Sized by the server's cut interval (#675 W8-C3).
        /// The local holder's first-person contact pose takes the contact in world space
        /// (<see cref="WeaponFirstPersonAnimation.NoteChainsawContactPose"/>, <see cref="_fxContactPosePoint"/>);
        /// every peer's third-person body for the holder takes the kind's scale
        /// (<see cref="WeaponThirdPersonAnimation.OnNativeChainsawContact"/>), which records it for
        /// a session that is not running yet.
        /// </summary>
        partial void PresentationContactPose(in ChainsawContactEvent contact, bool fromHost)
        {
            if (_fxWeapon == null)
                return;

            PlayerControllerB holder = _fxWeapon.playerHeldBy;
            if (holder == null)
                return;

            float cutInterval = ChainsawRules.ResolveHostCutInterval(
                fromHost, Tuning.DamageTickInterval, _hostCutIntervalSeconds);
            if (holder == LocalPlayerLookup.Resolve() && _fxContactPosePoint(in contact, out Vector3 point))
                WeaponFirstPersonAnimation.NoteChainsawContactPose(_fxWeapon, holder, contact.Kind, point, cutInterval);
            WeaponThirdPersonAnimation.OnNativeChainsawContact(
                _fxWeapon, holder, ChainsawContactRules.ContactPoseKindScale(contact.Kind), cutInterval);
        }

        /// <summary>The local holder's contact pose point in world space (#765 W9-E): a player's or
        /// damageable's decoded point as it is; a creature's (bone-local on the wire) rebuilt from
        /// this peer's bone (<see cref="TryResolveCreatureTarget"/>), else the visible bar's tip, so
        /// an unresolved creature still pitches and shakes the bar without pushing it. False with no
        /// bar either: there is no first-person prop to pose.</summary>
        private bool _fxContactPosePoint(in ChainsawContactEvent contact, out Vector3 point)
        {
            if (contact.Kind != ChainsawContactKind.Creature)
            {
                point = new Vector3(contact.PointX, contact.PointY, contact.PointZ);
                return true;
            }

            if (TryResolveCreatureTarget(in contact, out _, out _, out _, out point, out _))
                return true;
            return TryResolveVisibleBar(search: false, out _, out point);
        }

        /// <summary>The creature contact ends without a despawn (#675 S2): the spray or the wound
        /// ends (#765 W9-D2) and the local holder's bite releases. Every peer's third-person contact
        /// pose for the holder (and for the last presented holder, when that differs) lets go as well
        /// (<see cref="WeaponThirdPersonAnimation.ReleaseChainsawContact"/>, #765 W9-E), so a round
        /// cancel or a lost holder does not keep the bar pitched for the rest of the hold. The
        /// bloody bar is left to fade with the Bloody the cancel cleared.</summary>
        partial void PresentationEndContact(string reason)
        {
            _fxEndSpray(reason);
            _fxEndWound(reason);
            _fxResetContact(reason);
            _fxContactVfx?.Teardown(reason == "round" ? ChainsawContactVfxLifecycle.RoundReset
                : reason == "destroyed" ? ChainsawContactVfxLifecycle.Destroyed
                : ChainsawContactVfxLifecycle.HolderLost);
            if (_fxWeapon == null)
                return;

            WeaponFirstPersonAnimation.ReleaseChainsawCreatureContact(_fxWeapon);
            PlayerControllerB holder = _fxWeapon.playerHeldBy;
            WeaponThirdPersonAnimation.ReleaseChainsawContact(_fxWeapon, holder);
            if (_fxTpHolder != null && _fxTpHolder != holder)
                WeaponThirdPersonAnimation.ReleaseChainsawContact(_fxWeapon, _fxTpHolder);
        }

        /// <summary>
        /// The host's release of one contact on this peer (#765 W11-A), host and client alike, ahead
        /// of the holder gate (a release only ends what it names): a World release stops the
        /// looping contact effect, its leftover particles rushed (<see cref="ChainsawContactVfx.Release"/>);
        /// a Creature release ends the open wound (<c>released</c>) and the open stream
        /// (<c>host-released</c>) whose creature it names (<see cref="ChainsawContactRules.ReleaseEnds"/>).
        /// A Player or Damageable release has nothing to end here. The cut sound, the cutting bog
        /// and the bite keep their own holds.
        /// </summary>
        private void PresentContactRelease(in ChainsawContactEvent contact)
        {
            if (contact.Kind == ChainsawContactKind.World)
            {
                _fxContactVfx?.Release(Time.time);
                return;
            }
            if (contact.Kind != ChainsawContactKind.Creature)
                return;

            if (_fxWoundKey != 0 && ChainsawContactRules.ReleaseEnds(
                    contact.Kind, contact.TargetId, ChainsawContactKind.Creature, _fxEnemyNetworkId(_fxWoundEnemy)))
                _fxEndWound(ChainsawWoundRules.EndReason(ChainsawWoundEnd.Released));
            // The host-release end of the stream: its own reason, apart from the hold's "released".
            if (_fxSprayKey != 0 && ChainsawContactRules.ReleaseEnds(
                    contact.Kind, contact.TargetId, ChainsawContactKind.Creature, _fxEnemyNetworkId(_fxSprayEnemy)))
                _fxEndSpray("host-released");
        }

        /// <summary>The creature's NetworkObjectId, the id the host's creature events name; 0 for a
        /// creature that is gone or has none (#765 W11-A).</summary>
        private static ulong _fxEnemyNetworkId(EnemyAI enemy)
        {
            if (enemy == null)
                return 0UL;
            NetworkObject enemyObject = enemy.NetworkObject;
            return enemyObject != null ? enemyObject.NetworkObjectId : 0UL;
        }

        /// <summary>One player contact event on this peer (#765 W9-D2): with the BloodVFX 1.1.5
        /// wound API, one slash at the event's world <paramref name="point"/> along the cut off
        /// <paramref name="normal"/> (<see cref="_fxWoundDirection"/>), in the authored red, rate-limited
        /// per saw and victim (<see cref="ChainsawWoundRules.PlayerSlashKey"/>). No wound and no mark:
        /// a player bleeds from the damage itself. Without the API, nothing, as before.</summary>
        partial void PresentationPlayerContact(ulong victimClientId, Vector3 point, Vector3 normal)
        {
            if (_fxWeapon == null || !WeaponCreatureBlood.WoundsAvailable)
                return;

            WeaponCreatureBlood.PlaySlash(
                ChainsawWoundRules.PlayerSlashKey(_fxWeapon.NetworkObjectId, victimClientId), point,
                _fxWoundDirection(normal, search: true), Color.clear, ChainsawWoundRules.SlashScale);
        }

        /// <summary>Where blood leaves the bar for a contact at <paramref name="contact"/>
        /// (<see cref="ChainsawContactRules.ResolveBloodPoint"/>): the point nearest it on the bar
        /// this peer sees (<see cref="TryResolveVisibleBar"/>), or the contact itself when there is
        /// no bar or the bar is too far from it. <paramref name="search"/> as there.</summary>
        private Vector3 _fxBloodPoint(Vector3 contact, bool search)
        {
            bool hasBar = TryResolveVisibleBar(search, out Vector3 barBase, out Vector3 barTip);
            ChainsawContactRules.ResolveBloodPoint(
                hasBar, barBase.x, barBase.y, barBase.z, barTip.x, barTip.y, barTip.z,
                contact.x, contact.y, contact.z, out float x, out float y, out float z);
            return new Vector3(x, y, z);
        }

        /// <summary>
        /// One bleeding creature's tick for the sustained spray (#675 S2,
        /// <see cref="ChainsawContactRules.ResolveSprayTick"/>). The first tick of a contact run
        /// opens a stream on the creature (<see cref="WeaponCreatureBlood.BeginSpray"/>, keyed by
        /// saw and creature) whose pose this saw answers every frame
        /// (<see cref="_fxPollSprayPose"/>); every tick pulses it. A second creature cut while the
        /// first is still held does not take the stream over, so two creatures in one cut never
        /// close and reopen it each tick; once the first is no longer held, the next creature's tick
        /// ends it and opens its own. A new holder ends it too. A stream whose pose refused is
        /// already closed on this side; one BloodFX evicted stops polling its pose and is ended
        /// here after the frame tolerance, so this same tick can open a new stream.
        /// </summary>
        private void _fxSprayTick(
            EnemyAI enemy, Transform bone, PlayerControllerB holder, Vector3 localPoint, Vector3 point, Vector3 normal,
            Vector3 direction, Color tint, float cutIntervalSeconds)
        {
            float now = Time.time;
            if (_fxSprayKey != 0
                && ChainsawContactRules.IsSprayStreamStale(Time.frameCount, _fxSprayPolledFrame))
                _fxEndSpray("evicted");

            bool openEnemyHeld = _fxSprayEnemy != null
                && ChainsawContactRules.IsContactHeld(now, _fxSprayContactAt, _fxSprayInterval);
            ChainsawSprayTick tick = ChainsawContactRules.ResolveSprayTick(
                _fxSprayKey, enemy == _fxSprayEnemy, holder == _fxSprayHolder, openEnemyHeld);
            if (tick == ChainsawSprayTick.Keep)
                return;
            if (tick == ChainsawSprayTick.ReplaceEnemy)
                _fxEndSpray("enemy-changed");
            else if (tick == ChainsawSprayTick.ReplaceHolder)
                _fxEndSpray("holder-changed");

            if (holder == null)
                return;

            _fxSprayContact = point;
            _fxSprayDirection = direction;
            _fxSprayOwnerPose = holder == LocalPlayerLookup.Resolve();
            if (_fxSprayOwnerPose)
                _fxAnchorOwnerWound(bone, localPoint, point, normal);
            _fxSprayContactAt = now;
            _fxSprayInterval = cutIntervalSeconds;
            if (_fxSprayKey == 0)
            {
                if (_fxSprayPose == null)
                    _fxSprayPose = _fxPollSprayPose;
                NetworkObject enemyObject = enemy.NetworkObject;
                int key = ChainsawContactRules.SprayStreamKey(
                    _fxWeapon.NetworkObjectId, enemyObject != null ? enemyObject.NetworkObjectId : 0UL);
                // Open on this side before the stream exists: BloodFX may poll the pose straight away.
                _fxSprayKey = key;
                _fxSprayEnemy = enemy;
                _fxSprayHolder = holder;
                _fxSprayPolledFrame = Time.frameCount;
                if (!WeaponCreatureBlood.BeginSpray(
                        key, enemy.transform, _fxSprayPose, ChainsawContactRules.SprayScale, "chainsaw", tint))
                {
                    _fxForgetSpray();
                    return;
                }

                // A pose that refused inside BeginSpray has already closed it.
                if (_fxSprayKey != key)
                    return;
            }

            WeaponCreatureBlood.PulseSpray(_fxSprayKey, ChainsawContactRules.SprayPulseIntensity);
        }

        /// <summary>
        /// The local holder's wound for this tick (#765): the event's own point in the space of the
        /// bone it named (<paramref name="localPoint"/> on <paramref name="bone"/>), so the frame
        /// poll re-poses it from that bone and the wound sits where the host cut that bone, however
        /// far this peer's copy of the creature lags the host's. The stream leaves it along the
        /// event's normal rebuilt here, never below the horizontal
        /// (<see cref="ChainsawContactRules.ResolveOwnerSprayPose"/> with the rebuilt contact
        /// <paramref name="point"/> as the surface), so it leaves the cut toward the first-person
        /// view instead of starting inside the body. No raycast, no aim ray.
        /// </summary>
        private void _fxAnchorOwnerWound(Transform bone, Vector3 localPoint, Vector3 point, Vector3 normal)
        {
            Vector3 fallback = _fxBloodPoint(point, search: false);
            bool onSurface = ChainsawContactRules.ResolveOwnerSprayPose(
                true, point.x, point.y, point.z, normal.x, normal.y, normal.z,
                fallback.x, fallback.y, fallback.z, normal.x, normal.y, normal.z,
                out float ox, out float oy, out float oz, out float dx, out float dy, out float dz);
            _fxSprayOwnerBone = bone;
            _fxSprayOwnerLocalOrigin = onSurface ? localPoint : bone.InverseTransformPoint(new Vector3(ox, oy, oz));
            _fxSprayDirection = new Vector3(dx, dy, dz);
        }

        /// <summary>
        /// The spray's pose, polled by BloodFX every frame (#675 S2): for the local holder the
        /// host's contact of the last tick, carried with the bone it named (<see cref="_fxSprayOwnerPose"/>,
        /// #765; the bar point once that bone is gone);
        /// for everyone else the point nearest the last contact on the bar this peer sees, without
        /// a hierarchy search (<see cref="_fxBloodPoint"/>); and the spray direction. False once the contact is no
        /// longer held, or once the saw is destroyed, out of hand, or held by another player than
        /// the stream's. BloodFX ends the stream at once on false, so this side forgets it in the
        /// same breath (<see cref="_fxForgetSpray"/>, never <see cref="WeaponCreatureBlood.EndSpray"/>
        /// from inside the callback): the next creature tick opens a new stream rather than pulsing
        /// the ended one.
        /// </summary>
        private bool _fxPollSprayPose(out Vector3 origin, out Vector3 direction)
        {
            origin = Vector3.zero;
            direction = Vector3.up;
            if (this == null)
                return false;

            Y4NGZWeaponBase weapon = _fxWeapon;
            PlayerControllerB holder = weapon != null ? weapon.playerHeldBy : null;
            if (_fxSprayKey == 0 || _fxSprayEnemy == null || holder == null || holder != _fxSprayHolder
                || !weapon.isHeld || weapon.isPocketed || holder.isPlayerDead
                || !ChainsawContactRules.IsContactHeld(Time.time, _fxSprayContactAt, _fxSprayInterval))
            {
                _fxForgetSpray();
                return false;
            }

            origin = _fxSprayOwnerPose && _fxSprayOwnerBone != null
                ? _fxSprayOwnerBone.TransformPoint(_fxSprayOwnerLocalOrigin)
                : _fxBloodPoint(_fxSprayContact, search: false);
            direction = _fxSprayDirection;
            _fxSprayPolledFrame = Time.frameCount;
            return true;
        }

        /// <summary>Every frame: an open spray ends (<see cref="ChainsawContactRules.ResolveSprayEnd"/>)
        /// once its creature is gone, the saw has a new holder, it is out of hand, the rev this peer
        /// saw rise stops (the trigger let go), or its contact is no longer held
        /// (<see cref="ChainsawContactRules.IsContactHeld"/>; a creature that died or left the cut
        /// draws no more ticks).</summary>
        private void _fxStepSpray(PlayerControllerB holder, bool equipped, bool revving, float cutIntervalSeconds)
        {
            if (_fxSprayKey == 0)
                return;

            bool revStopped = _fxSprayRevSeen && !revving;
            _fxSprayRevSeen |= revving;
            ChainsawSprayEnd end = ChainsawContactRules.ResolveSprayEnd(
                _fxSprayEnemy != null, holder == _fxSprayHolder, equipped, revStopped,
                ChainsawContactRules.IsContactHeld(Time.time, _fxSprayContactAt, cutIntervalSeconds));
            switch (end)
            {
                case ChainsawSprayEnd.EnemyGone: _fxEndSpray("enemy-gone"); break;
                case ChainsawSprayEnd.HolderChanged: _fxEndSpray("holder-changed"); break;
                case ChainsawSprayEnd.Unequipped: _fxEndSpray("unequipped"); break;
                case ChainsawSprayEnd.Stopped: _fxEndSpray("stopped"); break;
                case ChainsawSprayEnd.Released: _fxEndSpray("released"); break;
            }
        }

        /// <summary>Ends the open spray, if any, and forgets its creature, holder and contact.</summary>
        private void _fxEndSpray(string reason)
        {
            int key = _fxSprayKey;
            _fxForgetSpray();
            if (key != 0)
                WeaponCreatureBlood.EndSpray(key, reason);
        }

        /// <summary>Forgets the spray on this side only: its key, creature, holder, contact,
        /// pose-poll frame, the rev it saw and the local holder's wound bone.</summary>
        private void _fxForgetSpray()
        {
            _fxSprayKey = 0;
            _fxSprayEnemy = null;
            _fxSprayHolder = null;
            _fxSprayContactAt = -1f;
            _fxSprayPolledFrame = -1;
            _fxSprayRevSeen = false;
            _fxSprayOwnerPose = false;
            _fxSprayOwnerBone = null;
        }

        /// <summary>
        /// One bleeding creature's contact event for the wound (#765 W9-D2): the rules decide the
        /// tick (<see cref="ChainsawWoundRules.ResolveWoundTick"/>) and its plan
        /// (<see cref="ChainsawWoundRules.PlanWoundEvent"/>), and this executes the plan in its fixed
        /// order: end the open wound, then pulse it, slash only, or open one. The gush and slash
        /// leave along the visible bar's cut reflected off the skin (<see cref="_fxWoundDirection"/>;
        /// no hierarchy search, the burst's <see cref="_fxBloodPoint"/> searched this tick). A wound
        /// opens on the bone the host named (<paramref name="bone"/> at <paramref name="localPoint"/>,
        /// else the creature's root at the rebuilt <paramref name="point"/>) with one body mark there;
        /// a refused open slashes instead and leaves the wound closed, so the next event tries again.
        /// </summary>
        private void _fxWoundTick(
            EnemyAI enemy, Transform bone, PlayerControllerB holder, Vector3 localPoint, Vector3 point, Vector3 normal,
            Color tint, float cutIntervalSeconds)
        {
            if (holder == null)
                return;

            float now = Time.time;
            Transform anchor = bone != null ? bone : enemy.transform;
            bool openEnemyHeld = _fxWoundEnemy != null
                && ChainsawContactRules.IsContactHeld(now, _fxWoundAt, _fxWoundInterval);
            float moveDistance = _fxWoundAnchor != null
                ? Vector3.Distance(_fxWoundAnchor.TransformPoint(_fxWoundLocalPoint), point)
                : float.PositiveInfinity;
            ChainsawWoundStep step = ChainsawWoundRules.PlanWoundEvent(ChainsawWoundRules.ResolveWoundTick(
                _fxWoundKey != 0, enemy.isEnemyDead, enemy == _fxWoundEnemy, holder == _fxWoundHolder, openEnemyHeld,
                anchor == _fxWoundAnchor, moveDistance));

            if (step.EndReason != null)
                _fxEndWound(step.EndReason);
            if (!step.Pulse && !step.SlashOnly && !step.Open)
                return;

            Vector3 direction = _fxWoundDirection(normal, search: false);
            if (step.Pulse)
            {
                WeaponCreatureBlood.PulseWound(_fxWoundKey, ChainsawWoundRules.PulseIntensity, direction);
                _fxWoundAt = now;
                _fxWoundInterval = cutIntervalSeconds;
            }

            if (!step.SlashOnly && !step.Open)
                return;

            int key = _fxWoundKeyOf(enemy);
            if (step.SlashOnly)
                WeaponCreatureBlood.PlaySlash(key, point, direction, tint, ChainsawWoundRules.SlashScale);
            if (!step.Open)
                return;

            Vector3 anchorPoint = bone != null ? localPoint : anchor.InverseTransformPoint(point);
            if (!WeaponCreatureBlood.BeginWound(
                    key, anchor, anchorPoint, anchor.InverseTransformDirection(direction), tint,
                    ChainsawWoundRules.WoundScale, ChainsawWoundRules.Label))
            {
                WeaponCreatureBlood.PlaySlash(key, point, direction, tint, ChainsawWoundRules.SlashScale);
                return;
            }

            _fxWoundKey = key;
            _fxWoundEnemy = enemy;
            _fxWoundHolder = holder;
            _fxWoundAnchor = anchor;
            _fxWoundLocalPoint = anchorPoint;
            _fxWoundAt = now;
            _fxWoundInterval = cutIntervalSeconds;
            _fxWoundRevSeen = false;
            // The blow travelled into the body against the surface normal; one mark per opened wound,
            // on the creature's own mark channel so BloodVFX caps its marks per creature.
            WeaponCreatureBlood.PlaceBodyMark(
                enemy.GetInstanceID(), anchor, point, -normal, tint, ChainsawWoundRules.MarkScale, ChainsawWoundRules.Label);
        }

        /// <summary>This saw's wound key on <paramref name="enemy"/>, from both network ids, so every
        /// peer derives the same one (<see cref="ChainsawWoundRules.WoundKey"/>, #765 W9-D2).</summary>
        private int _fxWoundKeyOf(EnemyAI enemy)
        {
            NetworkObject enemyObject = enemy.NetworkObject;
            return ChainsawWoundRules.WoundKey(
                _fxWeapon.NetworkObjectId, enemyObject != null ? enemyObject.NetworkObjectId : 0UL);
        }

        /// <summary>The world direction this cut's blood leaves the body along (#765 W9-D2,
        /// <see cref="ChainsawWoundRules.WoundDirection"/>): the bar this peer sees, base to tip
        /// (<see cref="TryResolveVisibleBar"/>, <paramref name="search"/> as there), reflected off
        /// the skin at <paramref name="normal"/>; with no bar, the normal itself.</summary>
        private Vector3 _fxWoundDirection(Vector3 normal, bool search)
        {
            Vector3 cut = TryResolveVisibleBar(search, out Vector3 barBase, out Vector3 barTip)
                ? barTip - barBase
                : Vector3.zero;
            ChainsawWoundRules.WoundDirection(
                cut.x, cut.y, cut.z, normal.x, normal.y, normal.z, out float x, out float y, out float z);
            return new Vector3(x, y, z);
        }

        /// <summary>Every frame (#765 W9-D2): the open wound ends
        /// (<see cref="ChainsawWoundRules.ResolveWoundEnd"/>) once its creature is destroyed or no
        /// longer spawned, or the bone it rides is gone; once its creature is dead; once the saw has
        /// a new holder or is out of hand; once the rev this peer saw rise since it opened stops (the
        /// trigger let go, #765 W11-A); or, as the backstop behind the host's release,
        /// <see cref="ChainsawWoundRules.LingerSeconds"/> of its cut interval after its last contact
        /// event.</summary>
        private void _fxStepWound(PlayerControllerB holder, bool equipped, bool revving)
        {
            if (_fxWoundKey == 0)
                return;

            bool revStopped = _fxWoundRevSeen && !revving;
            _fxWoundRevSeen |= revving;
            EnemyAI enemy = _fxWoundEnemy;
            NetworkObject enemyObject = enemy != null ? enemy.NetworkObject : null;
            bool present = enemyObject != null && enemyObject.IsSpawned;
            ChainsawWoundEnd end = ChainsawWoundRules.ResolveWoundEnd(
                present, _fxWoundAnchor != null, present && enemy.isEnemyDead, holder == _fxWoundHolder, equipped,
                revStopped, Time.time, _fxWoundAt, _fxWoundInterval);
            if (end != ChainsawWoundEnd.None)
                _fxEndWound(ChainsawWoundRules.EndReason(end));
        }

        /// <summary>Ends the open wound, if any (#765 W9-D2): forgets it on this side first, so
        /// nothing re-enters a wound that is ending, then tells BloodVFX, which lets its drops
        /// finish falling.</summary>
        private void _fxEndWound(string reason)
        {
            int key = _fxWoundKey;
            _fxWoundKey = 0;
            _fxWoundEnemy = null;
            _fxWoundHolder = null;
            _fxWoundAnchor = null;
            _fxWoundAt = -1f;
            _fxWoundRevSeen = false;
            if (key != 0)
                WeaponCreatureBlood.EndWound(key, reason);
        }

        /// <summary>
        /// The bloody bar (#675 S2), on every peer: its blood eases toward
        /// <paramref name="barBloody"/> (the replicated <c>Bloody</c> through the core's gate) while
        /// creature blood is available (<see cref="ChainsawContactRules.StepBloodTint"/>;
        /// availability re-read at most every <see cref="_fxBloodAvailableRecheckSeconds"/>), and
        /// shows on the world model and, for the local holder, on the first-person prop
        /// (<see cref="WeaponFirstPersonAnimation.TryGetFirstPersonChainsawProp"/>), each as the
        /// teeth tint with the decal on top where it decided one when it bound
        /// (<see cref="_fxBarBloodVisual"/>). Each rise from clean draws a new decal roll. The world
        /// model's decal stays off while pocketed or behind the local holder's first-person prop,
        /// where it would stain whatever else its box reaches; its tint follows the blood
        /// regardless. The prop is bound every frame, so an ended session drops its decal at once.
        /// </summary>
        private void _fxApplyBarBlood(bool barBloody, bool isLocalHolder)
        {
            float now = Time.time;
            if (barBloody && now >= _fxBloodAvailableAt)
            {
                _fxBloodAvailable = WeaponCreatureBlood.IsAvailable;
                _fxBloodAvailableAt = now + _fxBloodAvailableRecheckSeconds;
            }

            float previous = _fxBloodTint;
            float k = ChainsawContactRules.StepBloodTint(previous, Time.deltaTime, barBloody && _fxBloodAvailable);
            _fxBloodTint = k;
            bool bloody = k > 0f;
            if (bloody && !(previous > 0f))
            {
                _fxBarBloodSerial++;
                _fxBarBloodRoll = ChainsawContactRules.BarDecalRollDegrees(_fxWeapon.NetworkObjectId, _fxBarBloodSerial);
            }

            if (_fxBarWorld == null)
            {
                if (!bloody)
                    return;
                _fxBarWorld = new _fxBarBloodVisual(firstPerson: false);
                _fxBarFp = new _fxBarBloodVisual(firstPerson: true);
            }

            Transform fpRoot = null;
            bool fpFrame = false;
            if (isLocalHolder)
                WeaponFirstPersonAnimation.TryGetFirstPersonChainsawProp(_fxWeapon, out fpRoot, out fpFrame);

            bool search = bloody && now >= _fxBarRootSearchAt;
            Transform worldRoot = ResolveWorldModelRoot(search);
            if (search && worldRoot == null)
                _fxBarRootSearchAt = now + _fxBarRootRetrySeconds;

            _fxBarWorld.Bind(worldRoot, landmarkFrame: true, choose: bloody, now);
            _fxBarFp.Bind(fpRoot, fpFrame, bloody, now);
            bool worldDecalShown = fpRoot == null && !_fxWeapon.isPocketed;
            _fxBarWorld.Apply(k, worldDecalShown, _fxBarBloodSerial, _fxBarBloodRoll);
            _fxBarFp.Apply(k, decalShown: true, _fxBarBloodSerial, _fxBarBloodRoll);
        }

        /// <summary>Drops the bloody bar to clean at once: both visuals' decals destroyed and tint
        /// blocks removed, the blend at 0, blood availability and the world model read afresh.</summary>
        private void _fxResetBarBlood()
        {
            _fxBloodTint = 0f;
            _fxBloodAvailableAt = float.NegativeInfinity;
            _fxBarRootSearchAt = float.NegativeInfinity;
            if (_fxBarWorld != null)
            {
                _fxBarWorld.Reset();
                _fxBarFp.Reset();
            }
        }

        partial void PresentationReleaseBarBlood()
        {
            _fxResetBarBlood();
        }

        /// <summary>
        /// The engine and rev voices (#675), in this order each frame: the stops left pending last
        /// frame (<see cref="_fxRunPendingStops"/>; those sources have rendered a frame at volume
        /// 0); one <see cref="ChainsawAudioRules.Step"/> of this saw's mix from the replicated
        /// state, this peer's contact stamp and the server's cut interval (the frame's, #675 W8-C3);
        /// that step's starts, then its stops, which only become pending
        /// (<see cref="_fxRunAudioCommands"/>); then the volume and
        /// pitch of every voice that plays, and volume 0 for every voice with a pending stop. A
        /// source is never stopped on the frame its gain lands on 0, only at the start of the next;
        /// despawn is the only immediate stop.
        /// </summary>
        private void _fxApplyAudio(in ChainsawState state, bool equipped, float cutIntervalSeconds)
        {
            _fxRunPendingStops();

            var input = new ChainsawAudioInput
            {
                Engine = ChainsawRules.ResolveEngineSound(state, equipped),
                Equipped = equipped,
                MeterSeconds = state.MeterSeconds,
                Now = Time.time,
                DeltaSeconds = Time.deltaTime,
                LastContactAt = _fxLastContactAt,
                ReleaseSeconds = ChainsawAudioRules.LoadReleaseSeconds(cutIntervalSeconds),
            };
            ChainsawAudioCommands commands = ChainsawAudioRules.Step(ref _fxMix, in input);
            if (commands != ChainsawAudioCommands.None)
                _fxRunAudioCommands(commands);

            if (_fxLoopsStopPending)
            {
                _fxSetVolume(_fxIdleSource, 0f);
                _fxSetVolume(_fxRunningSource, 0f);
            }
            else if (_fxMix.LoopsPlaying)
            {
                _fxSetVoice(_fxIdleSource, ChainsawAudioRules.IdleGain(in _fxMix), ChainsawAudioRules.IdlePitch(in _fxMix));
                _fxSetVoice(_fxRunningSource, ChainsawAudioRules.RunningGain(in _fxMix), ChainsawAudioRules.RunningPitch(in _fxMix));
            }

            if (_fxAccelStopPending)
                _fxSetVolume(_fxAccelSource, 0f);
            else if (_fxMix.AccelPlaying)
                _fxSetVolume(_fxAccelSource, ChainsawAudioRules.AccelGain(in _fxMix));
        }

        /// <summary>One step's commands: the starts first, each cancelling its voice's pending stop
        /// (loops start silent and the volume write that follows brings them in; the rev goes
        /// through <c>PlayOneShot</c>, so a re-trigger never cuts an instance still sounding; a null
        /// clip skips its voice), then the stops, which only become pending: the source is written
        /// silent this frame and stopped at the start of the next.</summary>
        private void _fxRunAudioCommands(ChainsawAudioCommands commands)
        {
            if ((commands & ChainsawAudioCommands.StartLoops) != 0)
            {
                _fxLoopsStopPending = false;
                _fxStartLoop(_fxIdleSource, _fxIdleLoopClip);
                _fxStartLoop(_fxRunningSource, _fxRunningLoopClip);
            }
            if ((commands & ChainsawAudioCommands.PlayAccel) != 0)
            {
                _fxAccelStopPending = false;
                if (_fxAccelSource != null && _fxRevClip != null)
                    _fxAccelSource.PlayOneShot(_fxRevClip);
            }

            if ((commands & ChainsawAudioCommands.StopLoops) != 0)
                _fxLoopsStopPending = true;
            if ((commands & ChainsawAudioCommands.StopAccel) != 0)
                _fxAccelStopPending = true;
        }

        /// <summary>Stops the sources left pending last frame, which have rendered a frame at
        /// volume 0 since. Runs first each frame, before anything can start them again.</summary>
        private void _fxRunPendingStops()
        {
            if (_fxLoopsStopPending)
            {
                _fxLoopsStopPending = false;
                _fxStopVoice(_fxIdleSource);
                _fxStopVoice(_fxRunningSource);
            }
            if (_fxAccelStopPending)
            {
                _fxAccelStopPending = false;
                _fxStopVoice(_fxAccelSource);
            }
            if (_fxPullStopPending)
            {
                _fxPullStopPending = false;
                _fxStopVoice(_fxPullSource);
            }
            _fxRunContactStops();
        }

        /// <summary>
        /// The cut sound (#675 W8-C3), after the engine voices each frame, on every peer that has
        /// this saw: the material-selected loop (<see cref="ChainsawContactAudioRules"/>) follows what
        /// the bar is working through. The host's contact ticks decide the material on every peer
        /// (<see cref="PresentationWorldContact"/>, <see cref="PresentationCreatureContact"/>); the
        /// local holder's own bar probe starts it at once and the tick confirms the material
        /// (<see cref="WeaponFirstPersonAnimation.TryGetChainsawProbe"/>, classified by the host's own
        /// resolver, <see cref="ClassifyWorldSurface"/>). It holds after the last tick for the
        /// cutting bog's window on the server's cut interval (<see cref="ChainsawContactSaw.HoldSeconds"/>,
        /// the frame's <see cref="ChainsawPresentationFrame.HostCutIntervalSeconds"/>), then releases.
        /// Two looping sources cross-fade a material change. Nothing plays when
        /// <see cref="ChainsawContactFeel.ContactVolume"/> is 0, and a different holder resets the loop at once.
        /// </summary>
        private void _fxApplyContact(in ChainsawPresentationFrame frame, bool running)
        {
            float volume = ChainsawContactFeel.ContactVolume;
            if (volume <= 0f)
            {
                _fxResetContact("volume");
                return;
            }

            if (frame.Holder != _fxContactHolder)
            {
                _fxResetContact("holder");
                _fxContactHolder = frame.Holder;
            }

            bool ownerLive = false;
            bool probeContact = false;
            Collider probeCollider = null;
            if (frame.IsLocalHolder && frame.Equipped)
                ownerLive = WeaponFirstPersonAnimation.TryGetChainsawProbe(_fxWeapon, out probeContact, out probeCollider);
            // The probe's material matters only while no tick of the host's holds the sound.
            float now = Time.time;
            ChainsawContactMaterial probeMaterial = ownerLive && probeContact
                && _fxContact.NeedsProbeMaterial(now, frame.HostCutIntervalSeconds)
                ? _fxProbeMaterialOf(probeCollider)
                : ChainsawContactMaterial.None;

            ChainsawContactMaterial before = _fxContact.Loop.Voice;
            ChainsawContactLoopEvents events = _fxContact.Update(
                running, ownerLive, probeContact, probeMaterial, now, frame.HostCutIntervalSeconds, Time.deltaTime);
            if ((events & (ChainsawContactLoopEvents.Started | ChainsawContactLoopEvents.Switched)) != 0)
                _fxStartContactVoice(events, before, volume);
            if ((events & ChainsawContactLoopEvents.Stopped) != 0)
            {
                Plugin.Log?.LogInfo($"[Chainsaw] contact loop stop reason=release switches={_fxContactSwitches}");
                _fxContactSwitches = 0;
            }

            ChainsawContactLoopState loop = _fxContact.Loop;
            _fxWriteContactSource(_fxContactVoice, loop.Voice, loop.VoiceGain, volume);
            _fxWriteContactSource(1 - _fxContactVoice, loop.Tail, loop.TailGain, volume);
        }

        /// <summary>A voice began (<see cref="ChainsawContactLoopEvents.Started"/>) or a material
        /// switched: on a switch the two sources swap roles, the old voice keeps playing as the tail,
        /// and the new voice's clip starts, at a random point of the clip, on the source the older tail
        /// left. A material whose clip is not loaded stays silent (logged once per material, never the
        /// engine clip). One Info line per start and one for the first switch of an episode.</summary>
        private void _fxStartContactVoice(ChainsawContactLoopEvents events, ChainsawContactMaterial before, float volume)
        {
            if (!_fxEnsureContactSources())
                return;

            if ((events & ChainsawContactLoopEvents.Switched) != 0)
                _fxContactVoice = 1 - _fxContactVoice;

            ChainsawContactMaterial material = _fxContact.Loop.Voice;
            AudioSource source = _fxContactSources[_fxContactVoice];
            _fxContactStopPending[_fxContactVoice] = false;
            AudioClip clip = _fxContactClip(material);
            if (clip == null)
            {
                _fxStopVoice(source);
                if (!_fxContactMissingLogged[(int)material])
                {
                    _fxContactMissingLogged[(int)material] = true;
                    Plugin.Log?.LogInfo($"[Chainsaw] contact loop has no clip for material={material}; it stays silent");
                }
            }
            else
            {
                source.clip = clip;
                source.volume = 0f;
                source.time = Mathf.Min(UnityEngine.Random.value * clip.length, Mathf.Max(0f, clip.length - 0.01f));
                source.Play();
            }

            if ((events & ChainsawContactLoopEvents.Switched) != 0)
            {
                // Only the episode's first switch is logged; the stop line carries the count.
                if (++_fxContactSwitches == 1)
                    Plugin.Log?.LogInfo($"[Chainsaw] contact loop switch {before}->{material}");
            }
            else
            {
                _fxContactSwitches = 0;
                Plugin.Log?.LogInfo(
                    $"[Chainsaw] contact loop start material={material} volume={volume.ToString("F2", CultureInfo.InvariantCulture)}");
            }
        }

        /// <summary>One source's volume for this frame: its gain times the volume key while it holds
        /// a material; an emptied slot is written silent and stopped at the start of the next frame,
        /// as the engine voices' stops are.</summary>
        private void _fxWriteContactSource(int index, ChainsawContactMaterial material, float gain, float volume)
        {
            if (_fxContactSources == null)
                return;

            AudioSource source = _fxContactSources[index];
            if (source == null)
                return;

            if (material != ChainsawContactMaterial.None)
            {
                source.volume = ChainsawContactAudioRules.OutputVolume(gain, volume);
                return;
            }

            if (source.isPlaying || _fxContactStopPending[index])
            {
                source.volume = 0f;
                _fxContactStopPending[index] = true;
            }
        }

        /// <summary>The cut loop's two child-object sources, created on first use
        /// (<see cref="_fxCreateSource"/>'s settings, on a child of the weapon like the engine's
        /// siblings die with it) and rebuilt when either was destroyed (a Unity-null source).</summary>
        private bool _fxEnsureContactSources()
        {
            if (_fxContactSources != null && _fxContactSources[0] != null && _fxContactSources[1] != null)
                return true;
            if (_fxWeapon == null)
                return false;

            if (_fxContactChild != null)
                Destroy(_fxContactChild);
            _fxContactChild = new GameObject(_fxContactChildName);
            _fxContactChild.transform.SetParent(_fxWeapon.gameObject.transform, false);
            _fxContactSources = new[]
            {
                _fxCreateSource(_fxContactChild, loop: true), _fxCreateSource(_fxContactChild, loop: true),
            };
            _fxContactStopPending = new bool[2];
            return true;
        }

        /// <summary>Stops the contact sources left pending last frame.</summary>
        private void _fxRunContactStops()
        {
            if (_fxContactSources == null)
                return;

            for (int i = 0; i < _fxContactSources.Length; i++)
            {
                if (!_fxContactStopPending[i])
                    continue;
                _fxContactStopPending[i] = false;
                _fxStopVoice(_fxContactSources[i]);
            }
        }

        /// <summary>The loop stops at once and its memory of every tick starts over: despawn, a lost
        /// or changed holder, a round boundary, a destroyed saw, or a volume of 0. Logged when it
        /// was sounding, with the episode's switch count.</summary>
        private void _fxResetContact(string reason)
        {
            bool sounding = _fxContact.Loop.IsSounding;
            _fxContact.Reset();
            _fxProbeCollider0 = null;
            _fxProbeCollider1 = null;
            _fxProbeMaterial0 = ChainsawContactMaterial.None;
            _fxProbeMaterial1 = ChainsawContactMaterial.None;
            _fxProbeNextSlot = 0;
            if (_fxContactSources != null)
            {
                for (int i = 0; i < _fxContactSources.Length; i++)
                {
                    _fxContactStopPending[i] = false;
                    _fxStopVoice(_fxContactSources[i]);
                }
            }

            if (sounding)
                Plugin.Log?.LogInfo($"[Chainsaw] contact loop stop reason=reset:{reason} switches={_fxContactSwitches}");
            _fxContactSwitches = 0;
        }

        /// <summary>The material under the owner's bar probe, classified by the host's own resolver
        /// (<see cref="ClassifyWorldSurface"/>), through a two-slot collider cache (a probe that
        /// swings between two surfaces classifies each once; a third replaces the older slot) so
        /// the steady state allocates nothing. A collider that is gone is Concrete.</summary>
        private ChainsawContactMaterial _fxProbeMaterialOf(Collider collider)
        {
            if (collider == null)
                return ChainsawContactMaterial.Concrete;
            if (collider == _fxProbeCollider0)
                return _fxProbeMaterial0;
            if (collider == _fxProbeCollider1)
                return _fxProbeMaterial1;

            WeaponWorldImpactFamily family = ClassifyWorldSurface(
                collider, StartOfRound.Instance, out int surfaceIndex, out _, out _);
            ChainsawContactMaterial material = WorldContactMaterial(family, surfaceIndex);
            if (_fxProbeNextSlot == 0)
            {
                _fxProbeCollider0 = collider;
                _fxProbeMaterial0 = material;
            }
            else
            {
                _fxProbeCollider1 = collider;
                _fxProbeMaterial1 = material;
            }

            _fxProbeNextSlot = 1 - _fxProbeNextSlot;
            return material;
        }

        /// <summary>The cut loop's clip for a material, from <see cref="ChainsawCutAudioAssets"/>
        /// (it caches a loaded clip and rate-limits a failed search); null until the clip loads,
        /// and a material with no clip is silent, never another clip. Called only when a voice starts.</summary>
        private static AudioClip _fxContactClip(ChainsawContactMaterial material)
        {
            switch (material)
            {
                case ChainsawContactMaterial.Wood: return ChainsawCutAudioAssets.Get("Chainsaw_CutWood");
                case ChainsawContactMaterial.Metal: return ChainsawCutAudioAssets.Get("Chainsaw_CutMetal");
                case ChainsawContactMaterial.Concrete: return ChainsawCutAudioAssets.Get("Chainsaw_CutConcrete");
                case ChainsawContactMaterial.Flesh: return ChainsawCutAudioAssets.Get("Chainsaw_CutFlesh");
                default: return null;
            }
        }

        /// <summary>A creature's <see cref="ImpactMaterial"/> as the contact rules take it.</summary>
        private static ChainsawCreatureSurface _fxCreatureSurface(ImpactMaterial material)
        {
            switch (material)
            {
                case ImpactMaterial.Flesh: return ChainsawCreatureSurface.Flesh;
                case ImpactMaterial.Insect: return ChainsawCreatureSurface.Insect;
                case ImpactMaterial.Metal: return ChainsawCreatureSurface.Metal;
                case ImpactMaterial.Ethereal: return ChainsawCreatureSurface.Ethereal;
                case ImpactMaterial.Inert: return ChainsawCreatureSurface.Inert;
                default: return ChainsawCreatureSurface.Neutral;
            }
        }

        private static void _fxStartLoop(AudioSource source, AudioClip clip)
        {
            if (source == null || clip == null)
                return;

            source.clip = clip;
            source.volume = 0f;
            source.Play();
        }

        /// <summary>Stops a voice. Reached only from a pending stop (the voice has rendered a frame
        /// at volume 0) and from despawn.</summary>
        private static void _fxStopVoice(AudioSource source)
        {
            if (source != null)
                source.Stop();
        }

        private static void _fxSetVoice(AudioSource source, float volume, float pitch)
        {
            if (source == null)
                return;

            source.volume = volume;
            source.pitch = pitch;
        }

        private static void _fxSetVolume(AudioSource source, float volume)
        {
            if (source != null)
                source.volume = volume;
        }

        /// <summary>World prop <c>Revving</c>, on every peer. Re-written when the weapon's prop
        /// component changes (it is attached in the weapon's own start, which can run after the
        /// first presentation frame). A write the prop could not take yet (its Animator not
        /// initialised) is not recorded, so the next frame tries again.</summary>
        private void _fxApplyWorldProp(bool revving)
        {
            WeaponPropAnimation prop = _fxWeapon.PropAnimation;
            if (prop == null || (prop == _fxProp && revving == _fxPropRevving))
                return;

            if (!prop.SetBool(_fxRevvingBool, revving))
                return;
            _fxProp = prop;
            _fxPropRevving = revving;
        }

        /// <summary>
        /// Third-person Revving, on every peer, on change. A holder that changes or is lost is told
        /// <c>false</c> first: the third-person animation records the state per player and replays
        /// it into later sessions, so a stale true would raise the next weapon that player holds.
        /// </summary>
        private void _fxApplyThirdPerson(PlayerControllerB holder, bool revving)
        {
            if (holder != _fxTpHolder)
            {
                if (_fxTpHolder != null && _fxTpSent && _fxTpRevving)
                    WeaponThirdPersonAnimation.OnNativeContinuousState(_fxWeapon, _fxTpHolder, false);
                _fxTpHolder = holder;
                _fxTpSent = false;
                _fxTpRevving = false;
            }

            if (holder == null || (_fxTpSent && revving == _fxTpRevving))
                return;

            WeaponThirdPersonAnimation.OnNativeContinuousState(_fxWeapon, holder, revving);
            _fxTpSent = true;
            _fxTpRevving = revving;
        }

        /// <summary>
        /// The holder's wall lift to the third-person body (#765 W9-B), on every peer, on change,
        /// and a non-zero lift again every <see cref="ChainsawRules.LiftHeartbeatSeconds"/>, so a
        /// record the third-person side dropped while the saw stays equipped (a frame its held
        /// item lagged) fills again: <paramref name="lift"/> is the frame's wire byte (0 while not
        /// equipped), told as its fraction (<see cref="ChainsawRules.DequantizeLift"/>). A holder
        /// that changes is told 0 first if it was told a lift, so no player keeps a lift for a saw
        /// they no longer hold.
        /// </summary>
        private void _fxApplyTpLift(PlayerControllerB holder, byte lift)
        {
            if (holder != _fxLiftHolder)
            {
                if (_fxLiftHolder != null && _fxLiftSent != 0)
                    WeaponThirdPersonAnimation.OnNativeChainsawLift(_fxWeapon, _fxLiftHolder, 0f);
                _fxLiftHolder = holder;
                _fxLiftSent = 0;
            }

            if (holder == null)
                return;

            float now = Time.time;
            if (lift == _fxLiftSent && (lift == 0 || now < _fxLiftRefreshAt))
                return;

            WeaponThirdPersonAnimation.OnNativeChainsawLift(_fxWeapon, holder, ChainsawRules.DequantizeLift(lift));
            _fxLiftSent = lift;
            _fxLiftRefreshAt = now + ChainsawRules.LiftHeartbeatSeconds;
        }

        /// <summary>
        /// First-person Revving for the local holder only (<paramref name="localHolder"/> is null on
        /// every other peer): on change, and re-asserted every <see cref="_fxFpReassertSeconds"/>
        /// while equipped. A local holder that lost the saw is cleared once.
        /// </summary>
        private void _fxApplyFirstPerson(PlayerControllerB localHolder, bool equipped, bool revving)
        {
            if (localHolder != _fxFpHolder)
            {
                if (_fxFpHolder != null && _fxFpRevving)
                {
                    WeaponFirstPersonAnimation.SetContinuousFiring(_fxWeapon, _fxFpHolder, false);
                    WeaponFirstPersonAnimation.SetChainsawRevving(_fxWeapon, _fxFpHolder, false);
                }
                _fxFpHolder = localHolder;
                _fxFpRevving = !revving; // forces the write below
            }

            if (localHolder == null)
                return;

            float now = Time.time;
            if (revving == _fxFpRevving && !(equipped && now >= _fxNextFpAssertAt))
                return;

            WeaponFirstPersonAnimation.SetContinuousFiring(_fxWeapon, localHolder, revving);
            WeaponFirstPersonAnimation.SetChainsawRevving(_fxWeapon, localHolder, revving);
            _fxFpRevving = revving;
            _fxNextFpAssertAt = now + _fxFpReassertSeconds;
        }

        /// <summary>
        /// Pull edges. A new <c>PullSerial</c> while pulling is one pull start
        /// (<see cref="ChainsawRules.StepPullPresentation"/>: measured from a baseline adopted on the
        /// first server-backed frame, or at once by the local holder, so a late joiner fires
        /// nothing stale and the holder shows its own prediction): the gestures and the prop
        /// trigger (<see cref="_fxOnPullStarted"/>), and every peer plays the pull sound once —
        /// the holder waits for the server's roll when a failure is possible
        /// (<see cref="ChainsawRules.ShouldPlayPullSound"/>). It goes through <c>PlayOneShot</c> at
        /// <see cref="ChainsawAudioRules.PullLevel"/>, so it layers over the last pull's tail; a
        /// fade still running or a stop still pending from an interrupted pull is cancelled and the
        /// volume is restored first. The pull ending (completed, failed or interrupted) restores
        /// the arms' pace and takes the third-person body out of its reload, and a pull that ended
        /// early (interrupted) fades its sound out (<see cref="_fxStepPullFade"/>).
        /// </summary>
        private void _fxApplyPull(
            in ChainsawState state, PlayerControllerB holder, bool isLocalHolder, bool ownerPending, bool stateKnown)
        {
            if (ChainsawRules.StepPullPresentation(
                    ref _fxPull, stateKnown, isLocalHolder, ownerPending, _fxPulling, state.Pulling, state.PullSerial))
                _fxOnPullStarted(in state, holder, isLocalHolder);

            if (_fxPull.Baseline && ChainsawRules.ShouldPlayPullSound(
                    state.Pulling, state.PullSerial, _fxPull.SoundSerial, ownerPending, state.FailPossible))
            {
                _fxPull.SoundSerial = state.PullSerial;
                AudioClip clip = state.PullWillFail ? _fxPullFailClip : _fxPullCatchClip;
                if (clip != null && _fxPullSource != null)
                {
                    _fxPullFading = false;
                    _fxPullStopPending = false;
                    _fxPullSource.volume = ChainsawAudioRules.PullLevel;
                    _fxPullSource.PlayOneShot(clip);
                }
            }

            if (_fxPulling && !state.Pulling)
            {
                WeaponFirstPersonAnimation.OnWeaponReloadEnded(_fxWeapon);
                _fxEndTpPull();
                bool completed = _fxPullElapsed + _fxPullCompleteSlackSeconds >= _fxPullDuration;
                if (!completed)
                    _fxPullFading = true;
            }

            _fxPulling = state.Pulling;
            if (state.Pulling)
            {
                _fxPullElapsed = state.PullElapsed;
                _fxPullDuration = state.PullDuration;
            }

            _fxStepPullFade();
        }

        /// <summary>An interrupted pull's sound goes to silence over
        /// <see cref="ChainsawAudioRules.PullCutSeconds"/> instead of cutting mid-sound
        /// (<see cref="ChainsawAudioRules.StepFade"/>); on the frame it gets there the volume is 0
        /// and the source's stop becomes pending, so it stops at the start of the next frame
        /// (<see cref="_fxRunPendingStops"/>) unless a new pull plays first.</summary>
        private void _fxStepPullFade()
        {
            if (!_fxPullFading)
                return;

            if (_fxPullSource == null)
            {
                _fxPullFading = false;
                return;
            }

            float volume = _fxPullSource.volume;
            bool silent = ChainsawAudioRules.StepFade(
                ref volume, 0f, 1f / ChainsawAudioRules.PullCutSeconds, Time.deltaTime);
            _fxPullSource.volume = volume;
            if (!silent)
                return;

            _fxPullStopPending = true;
            _fxPullFading = false;
        }

        /// <summary>
        /// One pull start on this peer, at the pace that spans the configured pull: the local
        /// holder's first-person arms; the holder's third-person body on every peer, its Revving
        /// dropped first (<see cref="_fxDropTpRevving"/>); and the world prop's <c>Pull</c> trigger
        /// when the prop's controller has one (silent otherwise). A missing third-person pull
        /// trigger stays silent too (one Debug line per session, in the third-person animation).
        /// </summary>
        private void _fxOnPullStarted(in ChainsawState state, PlayerControllerB holder, bool isLocalHolder)
        {
            float speed = ChainsawRules.PullClipSeconds / Mathf.Max(state.PullDuration, _fxMinPullDuration);
            if (holder != null)
            {
                if (isLocalHolder)
                    WeaponFirstPersonAnimation.OnWeaponReloadStarted(_fxWeapon, holder, playbackSpeed: speed);

                _fxDropTpRevving(holder);
                WeaponThirdPersonAnimation.OnNativeReloadStarted(
                    _fxWeapon, holder, wasEmpty: false, roundsDrawn: 0, playbackSpeed: speed);
                _fxTpPullActive = true;
            }

            WeaponPropAnimation prop = _fxWeapon.PropAnimation;
            if (prop != null)
                prop.SetTrigger(_fxPullTrigger);
        }

        /// <summary>The holder's third-person Revving is false before its pull trigger. A pull
        /// never revs and <see cref="_fxApplyThirdPerson"/> runs first each frame, so this writes
        /// only when that has not already told this holder false.</summary>
        private void _fxDropTpRevving(PlayerControllerB holder)
        {
            if (holder == _fxTpHolder && _fxTpSent && !_fxTpRevving)
                return;

            WeaponThirdPersonAnimation.OnNativeContinuousState(_fxWeapon, holder, false);
            if (holder == _fxTpHolder)
            {
                _fxTpSent = true;
                _fxTpRevving = false;
            }
        }

        /// <summary>The pull this peer started on the third-person body ended (completed, failed,
        /// interrupted, or the saw stopped presenting): out of its reload and back to its pace, so
        /// the session does not stay reloading. Found by weapon, so a lost holder is covered.</summary>
        private void _fxEndTpPull()
        {
            if (!_fxTpPullActive)
                return;

            _fxTpPullActive = false;
            WeaponThirdPersonAnimation.OnNativeReloadEnded(_fxWeapon);
        }

        /// <summary>Configured like the flame thrower's stream source
        /// (<c>FlamethrowerStreamDriver.cs:1238-1254</c>): 3D, linear rolloff, on the vanilla
        /// shotgun's mixer group like every other gun source (#473); audible to 30 m.</summary>
        private static AudioSource _fxCreateSource(GameObject host, bool loop)
        {
            AudioSource source = host.AddComponent<AudioSource>();
            source.loop = loop;
            source.playOnAwake = false;
            source.spatialBlend = 1f;
            source.minDistance = 1f;
            source.maxDistance = _fxMaxDistance;
            source.rolloffMode = AudioRolloffMode.Linear;
            WeaponSoundRegistry.ApplyFoleyBusGroup(source);
            return source;
        }

        private static void _fxResolveClips()
        {
            if (_fxClipsResolved)
                return;
            _fxClipsResolved = true;

            WeaponModelAssetSet set = WeaponModelRuntimeAssets.ById(WeaponCatalog.ChainsawId);
            if (set == null)
                return;

            _fxIdleLoopClip = WeaponModelRuntimeAssets.LoadClip(set, "Chainsaw_IdleLoop");
            _fxRunningLoopClip = WeaponModelRuntimeAssets.LoadClip(set, "Chainsaw_RunningLoop");
            _fxRevClip = WeaponModelRuntimeAssets.LoadClip(set, "Chainsaw_Rev");
            _fxPullCatchClip = WeaponModelRuntimeAssets.LoadClip(set, "Chainsaw_PullCatch");
            _fxPullFailClip = WeaponModelRuntimeAssets.LoadClip(set, "Chainsaw_PullFail");
            // The four cut clips ship in their own bundle and are looked up per voice start
            // (_fxContactClip): ChainsawCutAudioAssets caches a loaded clip and retries a failed load.
        }

        /// <summary>
        /// The bloody bar on one visual (#675 S2): the world model's root or the local holder's
        /// first-person prop root, both in the bar's model frame. While the bar is bloody every
        /// visual shows the teeth tint (<see cref="_fxTintTargets"/>; the saw's shipped material does
        /// not take the decal, so the tint is what reads on the bar). Each time it binds a new root
        /// it also decides whether the vanilla blood decal draws on top, logged once per session per
        /// visual kind (<c>path=decal+tint</c> or <c>path=teeth-tint</c>): the decal (the material
        /// and decal layers of <c>StartOfRound.playerBloodPrefab</c>'s <see cref="DecalProjector"/>,
        /// read off the prefab asset, never instantiated) when that material resolved, the active
        /// HDRP asset supports decals, the root is the landmark frame, and at least one of its
        /// renderers receives decals on the projector's decal layers (layers checked only while the
        /// asset has decal layers on). The first-person prop's renderers carry only light layer 1,
        /// so before deciding, a first-person root takes the projector's decal layers into each
        /// renderer's mask (<see cref="WidenFirstPersonDecalLayers"/>). The decal is one projector
        /// child (<see cref="ChainsawContactRules.BarDecalLocalX"/> and its siblings), inactive at 0
        /// and faded by the same blood as the tint. It is destroyed when the root changes or the
        /// visual resets, so neither an equip nor a re-mounted model leaves one behind.
        /// </summary>
        private sealed class _fxBarBloodVisual
        {
            private const string DecalObjectName = "Y4NGZ_ChainsawBarBlood";
            /// <summary>HDRP/Lit's keyword on a material with Receive Decals off.</summary>
            private const string DisableDecalsKeyword = "_DISABLE_DECALS";
            private const string ReasonOk = "ok";
            /// <summary>Projects along the model's -X with its up on the model's +Y, so the decal's
            /// width runs along the bar; the roll turns it about that forward.</summary>
            private static readonly Quaternion DecalRotation = Quaternion.LookRotation(Vector3.left, Vector3.up);
            private static readonly List<Renderer> Scratch = new List<Renderer>(16);
            // The first-person mask log's distinct masks; filled only for that one log line.
            private static readonly List<uint> MasksBefore = new List<uint>(4);
            private static readonly List<uint> MasksAfter = new List<uint>(4);

            // Per session (one StartOfRound): the vanilla blood decal, why it did or did not
            // resolve, and which visual kinds have logged their choice.
            private static bool _sessionKnown;
            private static StartOfRound _session;
            private static DecalProjector _source;
            private static string _sourceReason;
            private static bool _loggedWorld;
            private static bool _loggedFp;
            private static bool _loggedFpMask;

            private readonly bool _firstPerson;
            private readonly _fxTintTargets _tint = new _fxTintTargets();
            private Transform _root;
            /// <summary>The decal is decided for <see cref="_root"/>; <see cref="_useDecal"/> says
            /// whether it draws on top of the tint.</summary>
            private bool _chosen;
            private bool _useDecal;
            private GameObject _decalObject;
            private DecalProjector _decal;
            private bool _decalActive;
            private float _decalFade;
            /// <summary>The blood rise whose roll the decal carries.</summary>
            private int _decalSerial = int.MinValue;

            internal _fxBarBloodVisual(bool firstPerson)
            {
                _firstPerson = firstPerson;
            }

            /// <summary>Points the visual at <paramref name="root"/> (null: none; a new root drops
            /// the old one's decal and blocks) and, once <paramref name="choose"/> (the bar is
            /// bloody), decides the decal and binds the tint. <paramref name="landmarkFrame"/>: the
            /// root is verified as the bar's model frame, which the decal's placement needs.</summary>
            internal void Bind(Transform root, bool landmarkFrame, bool choose, float now)
            {
                if (root != _root)
                {
                    Reset();
                    _root = root;
                }

                if (_root == null)
                    return;
                if (!_chosen)
                {
                    if (!choose)
                        return;
                    Choose(landmarkFrame);
                }

                _tint.Bind(_root, now);
            }

            /// <summary>Shows blood <paramref name="k"/> as the teeth tint and, when decided and
            /// <paramref name="decalShown"/>, the decal on top: at 0 the blocks are removed and the
            /// decal inactive (also whenever it is not shown). The decal takes roll
            /// <paramref name="rollDegrees"/> about its forward when <paramref name="serial"/> (the
            /// blood rise) is new, and writes its fade only when it changed.</summary>
            internal void Apply(float k, bool decalShown, int serial, float rollDegrees)
            {
                if (!_chosen || _root == null)
                    return;

                if (k > 0f)
                    _tint.Apply(k);
                else
                    _tint.Clear();
                if (!_useDecal)
                    return;

                if (!(k > 0f) || !decalShown)
                {
                    if (_decalActive && _decalObject != null)
                        _decalObject.SetActive(false);
                    _decalActive = false;
                    return;
                }

                if (_decalObject == null && !CreateDecal())
                    return;
                if (serial != _decalSerial)
                {
                    _decalSerial = serial;
                    _decalObject.transform.localRotation = DecalRotation * Quaternion.AngleAxis(rollDegrees, Vector3.forward);
                }
                if (!_decalActive)
                {
                    _decalObject.SetActive(true);
                    _decalActive = true;
                }
                if (k != _decalFade)
                {
                    _decal.fadeFactor = k;
                    _decalFade = k;
                }
            }

            /// <summary>Destroys the decal, removes the tint blocks and forgets the root and its path.</summary>
            internal void Reset()
            {
                if (_decalObject != null)
                    UnityEngine.Object.Destroy(_decalObject);
                _decalObject = null;
                _decal = null;
                _decalActive = false;
                _decalFade = 0f;
                _decalSerial = int.MinValue;
                _tint.Reset();
                _root = null;
                _chosen = false;
                _useDecal = false;
            }

            private void Choose(bool landmarkFrame)
            {
                if (_firstPerson)
                    WidenFirstPersonDecalLayers(_root);
                string reason = ResolvePath(_root, landmarkFrame);
                _chosen = true;
                _useDecal = string.Equals(reason, ReasonOk, StringComparison.Ordinal);
                if (_firstPerson ? _loggedFp : _loggedWorld)
                    return;

                if (_firstPerson)
                    _loggedFp = true;
                else
                    _loggedWorld = true;
                Plugin.Log?.LogInfo(
                    "[Y4NGZChainsaw] bloody bar: visual=" + (_firstPerson ? "fp" : "world") +
                    " path=" + (_useDecal ? "decal+tint" : "teeth-tint") + " reason=" + reason);
            }

            /// <summary>One projector child of the root, inactive, at fade 0. False (and the tint
            /// alone from then on) when the session's decal material is gone.</summary>
            private bool CreateDecal()
            {
                DecalProjector source = _source;
                Material material = source != null ? source.material : null;
                if (material == null)
                {
                    _useDecal = false;
                    return false;
                }

                GameObject decalObject = new GameObject(DecalObjectName);
                decalObject.SetActive(false);
                decalObject.layer = _root.gameObject.layer;
                Transform decalTransform = decalObject.transform;
                decalTransform.SetParent(_root, false);
                decalTransform.localPosition = new Vector3(
                    ChainsawContactRules.BarDecalLocalX, ChainsawContactRules.BarDecalLocalY, ChainsawContactRules.BarDecalLocalZ);
                decalTransform.localRotation = DecalRotation;
                decalTransform.localScale = Vector3.one;

                DecalProjector decal = decalObject.AddComponent<DecalProjector>();
                decal.material = material;
                decal.decalLayerMask = source.decalLayerMask;
                decal.size = new Vector3(
                    ChainsawContactRules.BarDecalWidthMetres, ChainsawContactRules.BarDecalHeightMetres,
                    ChainsawContactRules.BarDecalDepthMetres);
                // This HDRP's default pivot is the box's centre; half the depth forward puts the
                // box's near face on the projector.
                decal.pivot = new Vector3(0f, 0f, ChainsawContactRules.BarDecalDepthMetres * 0.5f);
                // The first-person prop's seat scales it; the box scales with it.
                decal.scaleMode = DecalScaleMode.InheritFromHierarchy;
                decal.fadeFactor = 0f;

                _decalObject = decalObject;
                _decal = decal;
                _decalActive = false;
                _decalFade = 0f;
                _decalSerial = int.MinValue;
                return true;
            }

            /// <summary>Why <paramref name="root"/> takes the decal on top of the tint
            /// (<see cref="ReasonOk"/>) or the tint alone: no-prefab, no-material, decals-off,
            /// no-landmark-frame, no-receive or decal-layers-mismatch. Reads every renderer's
            /// materials once; binding only.</summary>
            private static string ResolvePath(Transform root, bool landmarkFrame)
            {
                string reason = ResolveSource();
                if (!string.Equals(reason, ReasonOk, StringComparison.Ordinal))
                    return reason;

                HDRenderPipelineAsset asset = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline as HDRenderPipelineAsset;
                if (asset == null)
                    return "decals-off";
                RenderPipelineSettings settings = asset.currentPlatformRenderPipelineSettings;
                if (!settings.supportDecals)
                    return "decals-off";
                if (!landmarkFrame)
                    return "no-landmark-frame";

                bool layersOn = settings.supportDecalLayers;
                uint decalLayers = (uint)_source.decalLayerMask;
                bool receives = false;
                bool reaches = false;
                root.GetComponentsInChildren(true, Scratch);
                for (int i = 0; i < Scratch.Count && !reaches; i++)
                {
                    Renderer renderer = Scratch[i];
                    if (renderer == null || !ReceivesDecals(renderer))
                        continue;

                    receives = true;
                    reaches = ChainsawContactRules.DecalLayersReach(layersOn, decalLayers, renderer.renderingLayerMask);
                }
                Scratch.Clear();

                if (!receives)
                    return "no-receive";
                return reaches ? ReasonOk : "decal-layers-mismatch";
            }

            /// <summary>Any of the renderer's materials has HDRP's Receive Decals on.</summary>
            private static bool ReceivesDecals(Renderer renderer)
            {
                Material[] materials = renderer.sharedMaterials;
                for (int i = 0; i < materials.Length; i++)
                {
                    Material material = materials[i];
                    if (material != null && !material.IsKeywordEnabled(DisableDecalsKeyword))
                        return true;
                }
                return false;
            }

            /// <summary>The vanilla blood decal, read once per session (one <c>StartOfRound</c>);
            /// a new session also lets each visual kind log its choice again.</summary>
            private static string ResolveSource()
            {
                StartOfRound round = StartOfRound.Instance;
                if (_sessionKnown && ReferenceEquals(round, _session))
                    return _sourceReason;

                _sessionKnown = true;
                _session = round;
                _source = null;
                _loggedWorld = false;
                _loggedFp = false;
                _loggedFpMask = false;
                GameObject prefab = round != null ? round.playerBloodPrefab : null;
                if (prefab == null)
                    return _sourceReason = "no-prefab";

                DecalProjector projector = prefab.GetComponentInChildren<DecalProjector>(true);
                if (projector == null || projector.material == null)
                    return _sourceReason = "no-material";

                _source = projector;
                return _sourceReason = ReasonOk;
            }

            /// <summary>
            /// ORs the vanilla blood decal's layers into the decal byte of every renderer under the
            /// first-person prop <paramref name="root"/> (#675 S2, coordinator decision B: they carry
            /// only light layer 1, which no decal reaches), once per root, from <see cref="Choose"/>;
            /// logs the masks once per session. Every mask stays as it was while the decal is not
            /// resolved. Nothing restores them: the interaction API instantiates the prop per session
            /// and destroys it at the session's end, so a changed mask never outlives its prop. Never
            /// the world model, never another weapon's prop.
            /// </summary>
            private static void WidenFirstPersonDecalLayers(Transform root)
            {
                if (root == null || !string.Equals(ResolveSource(), ReasonOk, StringComparison.Ordinal))
                    return;

                uint decalLayers = (uint)_source.decalLayerMask;
                bool log = !_loggedFpMask;
                int count = 0;
                root.GetComponentsInChildren(true, Scratch);
                for (int i = 0; i < Scratch.Count; i++)
                {
                    Renderer renderer = Scratch[i];
                    if (renderer == null)
                        continue;

                    count++;
                    uint before = renderer.renderingLayerMask;
                    uint after = ChainsawContactRules.WithDecalLayers(before, decalLayers);
                    if (after != before)
                        renderer.renderingLayerMask = after;
                    if (log)
                    {
                        AddDistinct(MasksBefore, before);
                        AddDistinct(MasksAfter, after);
                    }
                }
                Scratch.Clear();
                if (!log)
                    return;

                _loggedFpMask = true;
                Plugin.Log?.LogInfo(
                    "[Y4NGZChainsaw] fp prop decal mask: renderers=" + count.ToString(CultureInfo.InvariantCulture) +
                    " before=" + FormatMasks(MasksBefore) + " after=" + FormatMasks(MasksAfter));
                MasksBefore.Clear();
                MasksAfter.Clear();
            }

            private static void AddDistinct(List<uint> masks, uint mask)
            {
                if (!masks.Contains(mask))
                    masks.Add(mask);
            }

            /// <summary>The distinct masks as hex, comma-separated (one value when all agree).</summary>
            private static string FormatMasks(List<uint> masks)
            {
                if (masks.Count == 0)
                    return "none";

                string text = "0x" + masks[0].ToString("X", CultureInfo.InvariantCulture);
                for (int i = 1; i < masks.Count; i++)
                    text += ",0x" + masks[i].ToString("X", CultureInfo.InvariantCulture);
                return text;
            }
        }

        /// <summary>
        /// The <c>Blades</c> renderers under one visual root (#675 S2), the bloody bar's tint on
        /// every visual, under the decal where that draws (<see cref="_fxBarBloodVisual"/>): the
        /// world model's root, or the local holder's first-person prop. Each renderer has its own
        /// <see cref="MaterialPropertyBlock"/> and its shared material's <c>_BaseColor</c>, read once
        /// (white when the material has none); only blocks are written, never a material, and a
        /// cleared set leaves no block on any renderer, which restores SRP batching. A new root, or a
        /// cached renderer that was destroyed (the visual was re-mounted), clears the old blocks and
        /// resolves again; a root without a <c>Blades</c> renderer is searched again every
        /// <see cref="RetrySeconds"/>, never every frame.
        /// </summary>
        private sealed class _fxTintTargets
        {
            /// <summary>The chain loop's renderer on the world model and the first-person prop.</summary>
            private const string BladesName = "Blades";
            private const float RetrySeconds = 0.5f;
            private static readonly List<Renderer> Scratch = new List<Renderer>(16);
            private static int _baseColorId = -1;

            private readonly List<Renderer> _renderers = new List<Renderer>(2);
            private readonly List<MaterialPropertyBlock> _blocks = new List<MaterialPropertyBlock>(2);
            private readonly List<Color> _baseColors = new List<Color>(2);
            private Transform _root;
            private bool _resolved;
            private float _retryAt;
            /// <summary>A block is set on the renderers, at tint <see cref="_appliedK"/>.</summary>
            private bool _applied;
            private float _appliedK;

            /// <summary>Points the set at <paramref name="root"/> (null: none) and resolves its
            /// renderers when they are unknown, gone, or still missing after the retry wait.</summary>
            internal void Bind(Transform root, float now)
            {
                if (root != _root)
                {
                    Reset();
                    _root = root;
                }

                if (_root == null || (_resolved && AllAlive() && (_renderers.Count > 0 || now < _retryAt)))
                    return;

                Forget();
                Resolve(now);
            }

            /// <summary>Writes tint <paramref name="k"/> (above 0), only when it changed.</summary>
            internal void Apply(float k)
            {
                if (_renderers.Count == 0 || (_applied && k == _appliedK))
                    return;

                ChainsawContactRules.ResolveBloodTint(k, out float r, out float g, out float b);
                for (int i = 0; i < _renderers.Count; i++)
                {
                    Renderer renderer = _renderers[i];
                    if (renderer == null)
                        continue;

                    Color baseColor = _baseColors[i];
                    MaterialPropertyBlock block = _blocks[i];
                    block.SetColor(_baseColorId, new Color(baseColor.r * r, baseColor.g * g, baseColor.b * b, baseColor.a));
                    renderer.SetPropertyBlock(block);
                }

                _applied = true;
                _appliedK = k;
            }

            /// <summary>Removes every block this set wrote, once.</summary>
            internal void Clear()
            {
                if (!_applied)
                    return;

                _applied = false;
                for (int i = 0; i < _renderers.Count; i++)
                {
                    Renderer renderer = _renderers[i];
                    if (renderer != null)
                        renderer.SetPropertyBlock(null);
                }
            }

            /// <summary>Clears the blocks and forgets the renderers and the root.</summary>
            internal void Reset()
            {
                Forget();
                _root = null;
            }

            private void Forget()
            {
                Clear();
                _renderers.Clear();
                _blocks.Clear();
                _baseColors.Clear();
                _resolved = false;
            }

            private bool AllAlive()
            {
                for (int i = 0; i < _renderers.Count; i++)
                {
                    if (_renderers[i] == null)
                        return false;
                }
                return true;
            }

            private void Resolve(float now)
            {
                _resolved = true;
                _retryAt = now + RetrySeconds;
                if (_baseColorId < 0)
                    _baseColorId = Shader.PropertyToID("_BaseColor");

                _root.GetComponentsInChildren(true, Scratch);
                for (int i = 0; i < Scratch.Count; i++)
                {
                    Renderer renderer = Scratch[i];
                    if (renderer == null || !string.Equals(renderer.name, BladesName, StringComparison.Ordinal))
                        continue;

                    Material material = renderer.sharedMaterial;
                    _renderers.Add(renderer);
                    _blocks.Add(new MaterialPropertyBlock());
                    _baseColors.Add(material != null && material.HasProperty(_baseColorId)
                        ? material.GetColor(_baseColorId)
                        : Color.white);
                }
                Scratch.Clear();
            }
        }
    }
}
