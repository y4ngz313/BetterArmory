using System;
using System.Collections.Generic;
using System.Globalization;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// What the presentation half of <see cref="ChainsawDriver"/> sees each frame (#531), built by
    /// the core after the state is updated.
    /// </summary>
    internal struct ChainsawPresentationFrame
    {
        public ChainsawState State;
        /// <summary>holder != null &amp;&amp; isHeld &amp;&amp; !isPocketed &amp;&amp; !holder.isPlayerDead.</summary>
        public bool Equipped;
        public PlayerControllerB Holder;
        public bool IsLocalHolder;
        /// <summary>The holder's client has a prediction the server has not acknowledged yet.</summary>
        public bool OwnerPending;
        /// <summary>The state is server-backed: always on the server, from the first State on a
        /// client (until then a client holds only its unstarted spawn default). An observer's pull
        /// presentation takes its baseline on the first such frame
        /// (<see cref="ChainsawRules.StepPullPresentation"/>).</summary>
        public bool StateKnown;
        /// <summary>The server's <c>Cut Interval Seconds</c> on every peer (#675 W8-C3): its own key
        /// on the server, which decides the ticks; on a client the one its last State carried
        /// (v3), never the client's own key, and <see cref="ChainsawRules.UnknownHostCutIntervalSeconds"/>
        /// until one does (<see cref="ChainsawRules.ResolveHostCutInterval"/>). Sizes the cutting
        /// bog's release (<see cref="ChainsawAudioRules.LoadReleaseSeconds"/>), the cut sound's hold
        /// (<see cref="ChainsawContactSaw.HoldSeconds"/>) and the spray's.</summary>
        public float HostCutIntervalSeconds;
        /// <summary>The bar shows blood (#675 S2): the replicated <c>Bloody</c>, except on a client
        /// whose own cancel has not yet seen the server's clear
        /// (<see cref="ChainsawContactRules.IsBarBloodVisible"/>).</summary>
        public bool BarBloody;
        /// <summary>The holder's first-person wall lift as this peer knows it (#765 W9-B), as its
        /// wire byte (<see cref="ChainsawRules.QuantizeLift"/>): the local holder's own sample, the
        /// server's relay of a remote holder's everywhere else; 0 after every reset.</summary>
        public byte Lift;
    }

    /// <summary>
    /// The chainsaw's runtime (#531), on the chainsaw's prefab next to its <see cref="Y4NGZWeaponBase"/>
    /// (<see cref="NativeWeaponRegistry"/> adds it for <see cref="WeaponFireMode.Melee"/>). This
    /// half is the core: input, authority, the network and the damage tick. The presentation half
    /// (<c>ChainsawDriver.Presentation.cs</c>) implements the partial methods below and owns
    /// every audio source, animator bool, blood stream, bloody-bar decal and tint block; its
    /// members carry the <c>_fx</c> prefix and this half's never do.
    ///
    /// <b>Authority.</b> Every decision is <see cref="ChainsawRules"/>'. The server owns the meter
    /// and every transition: it advances the state authoritatively, judges each holder request,
    /// ticks the damage and broadcasts <see cref="ChainsawNet"/> State on every change and as a
    /// heartbeat. The holder's client predicts only its own rev and pull inputs and sends each as a
    /// sequenced request; every other client extrapolates the meter and the pull between snapshots
    /// and never flips Revving or Pulling itself. A host holding the saw is the server: its input
    /// is applied directly and nothing is predicted.
    /// </summary>
    internal sealed partial class ChainsawDriver : MonoBehaviour, IChainsawHudSource
    {
        // The bar's ends on BA_Chainsaw_World (C1 asset contract; +Z from base to tip).
        private const string BarBaseName = "BarBase";
        private const string BarTipName = "BarTip";

        /// <summary>Every initialised, not yet despawned driver, for <see cref="CancelAll"/>.</summary>
        private static readonly List<ChainsawDriver> Live = new List<ChainsawDriver>();
        /// <summary>Overlap scratch for the damage capsule, shared by every saw (the tick runs on
        /// the main thread, one saw at a time); slots are cleared after every tick and every
        /// presence probe (#765 W11-A).</summary>
        private static readonly Collider[] SweepColliders = new Collider[64];
        /// <summary>World overlap scratch for the bar capsule (#531), apart from the cut buffer so
        /// the world pass never shares slots with the cut pass; cleared after every search
        /// (<see cref="FindWorldContact"/>: the tick's and the presence probe's, #765 W11-A).</summary>
        private static readonly Collider[] WorldColliders = new Collider[32];
        /// <summary>The unit circle at 45 degree steps: the rays the world pass casts around the bar
        /// onto a collider <c>ClosestPoint</c> cannot read (a concave mesh, terrain).</summary>
        private static readonly Vector2[] RadialProbes =
        {
            new Vector2(1f, 0f), new Vector2(0.70710677f, 0.70710677f),
            new Vector2(0f, 1f), new Vector2(-0.70710677f, 0.70710677f),
            new Vector2(-1f, 0f), new Vector2(-0.70710677f, -0.70710677f),
            new Vector2(0f, -1f), new Vector2(0.70710677f, -0.70710677f),
        };
        /// <summary>A bar point closer than this to a collider's closest point is on or in it.</summary>
        private const float WorldSurfaceEpsilon = 1e-4f;
        /// <summary>Slack on the world pass's surface rays, past the capsule radius or the gap.</summary>
        private const float WorldProbeMarginMetres = 0.02f;
        /// <summary>Further rounds of the cut's contact search on a collider without an exact
        /// convex closest point, after its first (<see cref="CutContact"/>, #675 W8-C1): segment
        /// point, then collider point, each round.</summary>
        private const int BarContactRefinements = 2;
        /// <summary>Per-tick dedupe: a creature or player with several colliders in the capsule is
        /// cut once per tick. Reused, cleared around every tick.</summary>
        private static readonly HashSet<EnemyAI> TickEnemies = new HashSet<EnemyAI>();
        private static readonly HashSet<PlayerControllerB> TickPlayers = new HashSet<PlayerControllerB>();
        /// <summary>Per-tick dedupe of the other hittables touched (#765): their instance ids, at
        /// most one per overlap slot; <see cref="_tickHittableCount"/> is reset around every tick.</summary>
        private static readonly int[] TickHittables = new int[SweepColliders.Length];
        private static int _tickHittableCount;
        private static readonly List<EnemyAI> ContactPruneScratch = new List<EnemyAI>();
        private static readonly List<ulong> PlayerPruneScratch = new List<ulong>();
        private static readonly List<int> HittablePruneScratch = new List<int>();
        /// <summary>The host's contact event bytes (#765): written, decoded back and presented, then
        /// sent unchanged, so every peer presents the same values. One tick at a time, main thread.</summary>
        private static readonly byte[] ContactEventBuffer = new byte[ChainsawContactWire.MaxBytes];
        /// <summary>A creature contact's bone as root-first sibling indices (#765); only the first
        /// <see cref="ChainsawContactWire.MaxBoneDepth"/> levels are ever encoded.</summary>
        private static readonly int[] BonePathScratch = new int[ChainsawContactWire.MaxBoneDepth];
        /// <summary>Each cut creature's skinned bones under its NetworkObject (#765), collected once
        /// per creature instance; cleared at a round boundary, a saw despawn and past
        /// <see cref="MaxBoneCacheEntries"/> creatures.</summary>
        private static readonly Dictionary<int, Transform[]> BoneCache = new Dictionary<int, Transform[]>();
        private static readonly List<Transform> BoneScratch = new List<Transform>();
        private const int MaxBoneCacheEntries = 64;
        /// <summary>An owner bar pose rejection logs at most this often per holder and verdict (#765).</summary>
        private const float BarPoseRejectionLogSeconds = 5f;
        /// <summary>Stands in for a melee config that somehow lost its tuning.</summary>
        private static readonly ChainsawTuning FallbackTuning = new ChainsawTuning();
        private static int _enemiesLayerMask;
        private static int _mapHazardsLayerMask;
        /// <summary>Server: the presence probe's verdict per contact record (#765 W11-A), indexed as
        /// <see cref="_contactRecords"/>; one probe at a time on the main thread, cleared before each.</summary>
        private static readonly bool[] ContactProbePresent = new bool[ChainsawRules.ContactRecordCount];
        /// <summary>The Room and Colliders layer ids for <see cref="WorldContactLayerMask"/>, looked
        /// up once (-1 when the game has no such layer).</summary>
        private static int _roomLayer = -1;
        private static int _collidersLayer = -1;
        private static bool _contactLayersResolved;

        private Y4NGZWeaponBase _weapon;
        private ChainsawState _state;
        /// <summary>The state has been set, by <see cref="Initialize"/> or by a State that arrived
        /// first, so Initialize must not overwrite it with an unstarted one.</summary>
        private bool _hasState;
        /// <summary>Client: a State from the server has been applied, so the state is no longer
        /// only the spawn default (<see cref="ChainsawPresentationFrame.StateKnown"/>).</summary>
        private bool _hasServerState;
        /// <summary>Client: the server's <c>Cut Interval Seconds</c> from this saw's last State,
        /// already sanitised (<see cref="ChainsawRules.SanitizeHostCutInterval"/>, #675 W8-C3);
        /// <see cref="ChainsawRules.UnknownHostCutIntervalSeconds"/> before the first State v3, from
        /// an old host's v2 and after a despawn. Refreshed by every State, heartbeats included.</summary>
        private float _hostCutIntervalSeconds = ChainsawRules.UnknownHostCutIntervalSeconds;
        /// <summary>The local holder's last request sequence (on the host, the last input it
        /// applied directly). Compared with <see cref="ChainsawState.AckSeq"/> across the wrap.</summary>
        private ushort _localSeq;
        /// <summary>When the local holder last sent a request, for
        /// <see cref="ChainsawRules.OwnerPendingTimeoutSeconds"/>.</summary>
        private float _predictedAt = float.NegativeInfinity;
        /// <summary>Server: a request was acknowledged since the last broadcast.</summary>
        private bool _stateDirty;
        private float _nextHeartbeatAt;
        /// <summary>Server: the contact-armed damage gate (#765 W10-4,
        /// <see cref="ChainsawRules.TryBeginDamageTick"/>). Never reset: equip, rev start and drop
        /// keep its floor, so a rev tap or slot swap inside one interval of a strike cannot cut again.</summary>
        private ChainsawDamageGate _damageGate;
        /// <summary>Server: the world contact's own free-running cadence (#765 W10-4,
        /// <see cref="ChainsawRules.TryConsumeWorldTick"/>), apart from the damage gate.</summary>
        private float _nextWorldTickTime;
        /// <summary>Client: keeps a stale bloody State off the bar after this peer's own cancel
        /// until the server's clear arrives (#675 S2). Never suppresses on the host.</summary>
        private ChainsawBarBloodGate _barBloodGate;
        private Transform _barBase;
        private Transform _barTip;
        /// <summary>Server: when each creature was last cut, for the first-contact hit SFX and the
        /// contact event's <see cref="ChainsawContactWire.FlagNewContact"/> (#765).</summary>
        private readonly Dictionary<EnemyAI, float> _contactTimes = new Dictionary<EnemyAI, float>();
        /// <summary>Server: when each player (by <c>playerClientId</c>) and each other hittable (by
        /// instance id) was last touched, for the same flag by the same gap rule (#765).</summary>
        private readonly Dictionary<ulong, float> _playerContactTimes = new Dictionary<ulong, float>();
        private readonly Dictionary<int, float> _hittableContactTimes = new Dictionary<int, float>();
        /// <summary>Server: this saw's damage-tick serial (#765), raised once per evaluation (a damage
        /// probe, a world pass or both in one frame); every contact event that evaluation raises
        /// carries it. Wraps.</summary>
        private ushort _contactTick;
        /// <summary>Server: the contacts this saw's events opened, which every peer presents until
        /// their release (#765 W11-A, <see cref="ChainsawRules.NoteContactRecord"/>). A release goes
        /// out when the presence probe misses one twice, the rev stops or the holder changes
        /// (<see cref="ServerForceContactReleases"/>, <see cref="ServerProbeContacts"/>); a round
        /// cancel and a despawn forget them without one, as every peer ends its contacts there.</summary>
        private readonly ChainsawContactRecord[] _contactRecords = new ChainsawContactRecord[ChainsawRules.ContactRecordCount];
        /// <summary>Server: when the presence probe may run next (#765 W11-A,
        /// <see cref="ChainsawRules.TryConsumeContactProbe"/>).</summary>
        private float _nextContactProbeAt;
        /// <summary>Server: the remote holder's last bar pose (#765), from that holder's own client
        /// (<see cref="ServerOnBarPose"/>), and when it arrived; with it the camera position and
        /// forward that client sent, and whether the host's copy of the holder's camera sees that
        /// position (W10-4). Judged at every evaluation (<see cref="JudgeOwnerBarPose"/>,
        /// <see cref="JudgeOwnerEye"/>); forgotten on a holder change, a pocket or drop, a despawn
        /// and a round cancel (<see cref="ForgetBarPose"/>).</summary>
        private bool _hasBarPose;
        private Vector3 _barPoseBase;
        private Vector3 _barPoseTip;
        private Vector3 _barPoseEye;
        private Vector3 _barPoseForward;
        private bool _barPoseEyeVisible;
        private ulong _barPoseSender;
        private float _barPoseReceivedAt = float.NegativeInfinity;
        /// <summary>Server: the holder whose pose rejections were last logged, and when each verdict
        /// may log again for them (indexed by <see cref="ChainsawBarPoseVerdict"/>).</summary>
        private ulong _barPoseLogHolder = ulong.MaxValue;
        private readonly float[] _barPoseLogAt = new float[(int)ChainsawBarPoseVerdict.FarFromEye + 1];
        /// <summary>Server: the holder whose owner-eye rejections were last logged, and when each eye
        /// verdict may log again for them (indexed by <see cref="ChainsawBarPoseEyeVerdict"/>, W10-4).</summary>
        private ulong _barPoseEyeLogHolder = ulong.MaxValue;
        private readonly float[] _barPoseEyeLogAt = new float[(int)ChainsawBarPoseEyeVerdict.Hidden + 1];
        /// <summary>Client holder: when its next periodic bar pose goes out (#765).</summary>
        private float _nextBarPoseSendAt;
        /// <summary>The current holder's first-person wall lift on this peer (#765 W9-B), as its wire
        /// byte: the local holder samples its own (<see cref="SampleOwnerLift"/>), the server keeps a
        /// remote holder's last valid message (<see cref="ServerOnLift"/>) and every other client the
        /// server's relay (<see cref="OnLiftReceived"/>). 0 after an equip, a lost holder, a round
        /// cancel and a despawn (<see cref="ResetLift"/>), and on the server while the holder is invalid.</summary>
        private byte _liftByte;
        /// <summary>Client holder: the lift it last sent, when it may send again
        /// (<see cref="ChainsawRules.ShouldSendLift"/>), and when a non-zero lift goes out again
        /// unchanged (<see cref="ChainsawRules.LiftHeartbeatSeconds"/>), so a server that reset its
        /// copy on its own (its round cancel after this client's) takes the lift back.</summary>
        private byte _liftSent;
        private float _nextLiftSendAt;
        private float _liftSendHeartbeatAt;
        /// <summary>Server: the lift it last relayed to everyone, when it may relay again, and when
        /// a non-zero relay is re-sent for a late joiner (<see cref="ChainsawRules.LiftHeartbeatSeconds"/>).</summary>
        private byte _liftBroadcast;
        private float _nextLiftBroadcastAt;
        private float _liftHeartbeatAt;
        /// <summary>Server: the world contact's AI noise cadence (#531).</summary>
        private ChainsawWorldNoise _worldNoise;
        /// <summary>Server: the last applied world contact's collider and time, so the contact log
        /// names each contact once (<see cref="ChainsawRules.IsNewWorldContact"/>, #531 P5).</summary>
        private int _lastWorldContactColliderId;
        private float _lastWorldContactTime = float.NegativeInfinity;
        /// <summary>Server: where the last world contact that left a mark touched, for the mark
        /// spacing (<see cref="ChainsawRules.ShouldLeaveWorldMark"/>, #722);
        /// <see cref="NoWorldMark"/> until the first one and after a round cancel or despawn.</summary>
        private Vector3 _lastWorldMarkPoint = NoWorldMark;
        private static readonly Vector3 NoWorldMark =
            new Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        /// <summary>Server: whether the saw was revving at the last <see cref="TrackRevDiagnostics"/>,
        /// and that rev's world-pass ticks, applied contacts, nearest candidate distance and
        /// accepted cuts, for its rev-end summary line (#531 P5, D34); then the last evaluation's cut
        /// axis (<see cref="ChainsawCutAxisRules.LogName"/>, or <c>owner-eye</c> for an owner pose cut
        /// from the holder's sent camera, #765 W10-4) and the depths along the view of its capsule's
        /// start and end (#675 W8-C1).</summary>
        private bool _diagRevving;
        private int _revTicks;
        private int _revContacts;
        private float _revNearest = float.PositiveInfinity;
        private int _revCuts;
        private string _revAxisName = "none";
        private float _revCutStartDepth;
        private float _revCutEndDepth;
        /// <summary>Server: the holder the eye-capsule fallback was last logged for
        /// (<see cref="NoteEyeFallback"/>, #675 W8-C1), so it logs once per holder; cleared when a
        /// bar resolves again, which re-arms it. The last holder it logged for and when it may log
        /// for them again hold a re-armed warning to one per <see cref="BarPoseRejectionLogSeconds"/>
        /// (#765 W10-4).</summary>
        private PlayerControllerB _eyeFallbackLoggedFor;
        private PlayerControllerB _eyeFallbackLogHolder;
        private float _eyeFallbackNextLogAt;
        /// <summary>Server: while the world model's bar is missing, when <see cref="ResolveCutAxis"/>
        /// may walk the hierarchy for it again: at most once per cut interval (#765 W10-4).</summary>
        private float _nextWorldBarSearchAt;

        // -----------------------------------------------------------------------------------------
        // Presentation seam (implemented in ChainsawDriver.Presentation.cs)
        // -----------------------------------------------------------------------------------------

        /// <summary>Once, after the weapon is known: audio sources, clips, world prop.</summary>
        partial void PresentationInit(Y4NGZWeaponBase weapon);

        /// <summary>Every frame on every peer, after the state is updated.</summary>
        partial void PresentationApply(ChainsawPresentationFrame frame);

        /// <summary>Despawn: stop all audio, clear bools, end the creature spray and bite, and drop
        /// the bloody bar at once: its decals destroyed, its tint blocks removed (#675 S2).</summary>
        partial void PresentationStop();

        /// <summary>One contact tick on this peer (#675), for the cutting bog: each presented
        /// creature or world contact event (<see cref="PresentContactEvent"/>, #765).</summary>
        partial void PresentationContact();

        /// <summary>One creature contact tick on this peer (#675 S2), straight after
        /// <c>PresentationContact</c> (<see cref="PresentContactEvent"/>): the blood at the bar or
        /// the impact and the spray. <paramref name="bone"/>
        /// is the transform the host's bone path resolved to here, the anchor of the local holder's
        /// wound (#765); <paramref name="localPoint"/> is the event's point in that bone's space,
        /// and <paramref name="point"/> and <paramref name="normal"/> are that point and the
        /// event's normal rebuilt in world space from this peer's bone.
        /// <paramref name="material"/> and <paramref name="tint"/> are the host's.</summary>
        partial void PresentationCreatureContact(
            EnemyAI enemy, Collider collider, Transform bone, Vector3 localPoint, Vector3 point, Vector3 normal,
            ImpactMaterial material, Color tint, float cutIntervalSeconds);

        /// <summary>One creature, player or damageable contact event on this peer (#765 W9-E), after
        /// the holder gate and before the kind's own presentation (<see cref="PresentContactEvent"/>):
        /// the local holder's first-person contact pose and every peer's third-person one.</summary>
        partial void PresentationContactPose(in ChainsawContactEvent contact, bool fromHost);

        /// <summary>One presented world contact event on this peer (#675 W8-C3, #765), with the
        /// decoded family, surface index, point, normal, bar direction (<paramref name="strike"/>)
        /// and the kind the host's flags draw (<see cref="ChainsawRules.WorldContactDrawKind"/>):
        /// the flagged mark, the looping contact effect (#765 W9-C) and a tick of the cut sound's
        /// material; the cutting bog's tick is <c>PresentationContact</c>.</summary>
        partial void PresentationWorldContact(
            WeaponWorldImpactFamily family, int surfaceIndex, Vector3 point, Vector3 normal, Vector3 strike,
            WeaponWorldContactKind kind);

        /// <summary>The saw's creature contact ends without a despawn (#675 S2): a lost holder, a
        /// round boundary, a destroyed driver. The spray ends and the local holder's bite releases
        /// at once, every peer's third-person contact pose for the holder lets go (#765 W9-E), and
        /// the cut sound stops at once (#675 W8-C3); the bloody bar fades with the Bloody the cancel cleared.</summary>
        partial void PresentationEndContact(string reason);

        /// <summary>One player contact event on this peer (#765 W9-D2), after its new-contact log
        /// (<see cref="PresentContactEvent"/>): <paramref name="victimClientId"/> is the cut player's
        /// <c>playerClientId</c>, and <paramref name="point"/> and <paramref name="normal"/> are the
        /// event's, in world space. Cosmetic only: the damage was the host's RPC.</summary>
        partial void PresentationPlayerContact(ulong victimClientId, Vector3 point, Vector3 normal);

        /// <summary>The driver is destroyed without a despawn (#675 S2): the bloody bar's decals
        /// are destroyed (the first-person prop's would outlive the saw) and its tint blocks
        /// removed, at once.</summary>
        partial void PresentationReleaseBarBlood();

        // -----------------------------------------------------------------------------------------
        // Weapon hooks (called by Y4NGZWeaponBase)
        // -----------------------------------------------------------------------------------------

        private ChainsawTuning Tuning
        {
            get
            {
                WeaponConfig config = _weapon != null ? _weapon.Config : null;
                return config != null && config.Chainsaw != null ? config.Chainsaw : FallbackTuning;
            }
        }

        /// <summary>Once, from <see cref="Y4NGZWeaponBase.Start"/> after its prop animation is
        /// attached. A spawned or loaded chainsaw starts unstarted (<c>Pulls To Start</c> pulls
        /// owed); neither the meter nor the start pulls are ever saved.</summary>
        internal void Initialize(Y4NGZWeaponBase weapon)
        {
            if (weapon == null || _weapon != null)
                return;

            _weapon = weapon;
            if (!_hasState)
            {
                ChainsawTuning tuning = Tuning;
                _state = ChainsawRules.CreateUnstarted(
                    tuning.RevBudgetSeconds, tuning.PullDurationSeconds, tuning.PullFailChance > 0f, tuning.PullsToStart);
                _hasState = true;
            }

            if (!Live.Contains(this))
                Live.Add(this);

            PresentationInit(weapon);
        }

        /// <summary>
        /// Every peer runs <c>EquipItem</c>. Nothing transitions here; the presentation resolves
        /// from the next frame. A new hold forgets any bar pose the server kept (#765) and starts
        /// its wall lift at 0 (<see cref="ResetLift"/>, #765 W9-B). The local
        /// holder catches its sequence up to the last ack and clears its prediction time, so a
        /// sequence left over from an earlier hold can never read as a pending prediction, and
        /// sends its first bar pose with the first revving frame.
        /// </summary>
        internal void OnEquipped()
        {
            ForgetBarPose();
            ResetLift(broadcast: IsServerAuthority());
            if (_weapon == null || !IsLocalHolder())
                return;

            // Forward only: a request may still be in flight after a quick pocket and re-equip.
            if (unchecked((short)(_state.AckSeq - _localSeq)) > 0)
                _localSeq = _state.AckSeq;
            _predictedAt = float.NegativeInfinity;
            _nextBarPoseSendAt = 0f;
        }

        /// <summary>
        /// Pocket or drop, on every peer (death drops through <c>DiscardItem</c> everywhere:
        /// <c>PlayerControllerB.cs:7281</c>, <c>GrabbableObject.cs:869-870</c>). Each peer stops
        /// at once: the rev stops and any pull is interrupted. A dropped running saw keeps its start
        /// and its meter (it does not drain on the floor, and its engine loop is off while nobody
        /// holds it), while a pull count still short of the start goes back to 0
        /// (<see cref="ChainsawRules.ClearsStart"/>, #765 W10-5); the server's broadcast makes that
        /// the truth. The creature spray ends and the bite releases
        /// (<c>PresentationEndContact</c>, #675 S2), and the wall lift returns to 0
        /// (<see cref="ResetLift"/>, #765 W9-B). The server keeps its contact records: its next
        /// update sees the stopped rev and publishes their releases
        /// (<see cref="ServerForceContactReleases"/>, #765 W11-A).
        /// </summary>
        internal void OnHolderLost(ChainsawCancelReason reason)
        {
            if (_weapon == null)
                return;

            bool server = IsServerAuthority();
            CancelState(reason, server);
            ForgetBarPose();
            ResetLift(broadcast: server);
            PresentationEndContact("holder-lost");
            if (server)
                ServerBroadcast(Time.time);
        }

        /// <summary>The weapon is leaving the network: silence it, leave it unstarted and leave the
        /// live set. Every peer runs this, so nothing is broadcast, the lift's reset included (no
        /// peer could resolve this saw from it any more; each zeroes its own, #765 W9-B). Its
        /// contacts, bar pose and the shared creature bone cache are forgotten (#765).</summary>
        internal void OnDespawned()
        {
            PresentationStop();
            ChainsawRules.Cancel(ref _state, ChainsawCancelReason.Despawn);
            // IsServerAuthority is false once despawned, so ask the manager itself (#675 S2).
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsServer)
                ChainsawContactRules.NoteLocalCancel(ref _barBloodGate, Time.time);
            Live.Remove(this);
            ForgetContacts();
            ForgetBarPose();
            ResetLift(broadcast: false);
            BoneCache.Clear();
            _worldNoise = default;
            _lastWorldMarkPoint = NoWorldMark;
            _hostCutIntervalSeconds = ChainsawRules.UnknownHostCutIntervalSeconds;
        }

        /// <summary>
        /// Round boundaries (<see cref="Patches.ChainsawPatches"/>), on every peer: every saw stops,
        /// is left unstarted (round reset and ship leave both reset the start), forgets its
        /// contacts, bar pose and wall lift and ends its creature spray and bite; the server
        /// broadcasts so every peer agrees. The creature bone cache starts over (#765).
        /// </summary>
        internal static void CancelAll(ChainsawCancelReason reason)
        {
            BoneCache.Clear();
            for (int i = Live.Count - 1; i >= 0; i--)
            {
                ChainsawDriver driver = Live[i];
                if (driver == null)
                {
                    Live.RemoveAt(i);
                    continue;
                }

                driver.CancelForRound(reason);
            }
        }

        private void CancelForRound(ChainsawCancelReason reason)
        {
            if (_weapon == null)
                return;

            bool server = IsServerAuthority();
            CancelState(reason, server);
            ForgetContacts();
            ForgetBarPose();
            ResetLift(broadcast: server);
            _worldNoise = default;
            _lastWorldMarkPoint = NoWorldMark;
            PresentationEndContact("round");
            if (server)
                ServerBroadcast(Time.time);
        }

        /// <summary>Every creature, player and hittable contact this saw remembers (#765), and its
        /// contact records without a release (#765 W11-A, <see cref="ChainsawRules.ResetContactRecords"/>):
        /// a round cancel and a despawn, where every peer ends its own contacts.</summary>
        private void ForgetContacts()
        {
            _contactTimes.Clear();
            _playerContactTimes.Clear();
            _hittableContactTimes.Clear();
            ChainsawRules.ResetContactRecords(_contactRecords, ref _nextContactProbeAt);
        }

        /// <summary>Server: drops the remote holder's bar pose and the camera sent with it (#765), so
        /// the next evaluation judges it Missing until that holder's client sends a new one.</summary>
        private void ForgetBarPose()
        {
            _hasBarPose = false;
            _barPoseEye = Vector3.zero;
            _barPoseForward = Vector3.zero;
            _barPoseEyeVisible = false;
            _barPoseSender = 0UL;
            _barPoseReceivedAt = float.NegativeInfinity;
        }

        /// <summary>
        /// Every peer (#765 W9-B): the holder's wall lift goes to 0, and the client holder's send
        /// gate starts over. A server that last relayed a non-zero lift relays the 0 at once
        /// (<see cref="PublishLift"/>) when <paramref name="broadcast"/>, so a peer that missed the
        /// hook still drops it; a despawn passes false.
        /// </summary>
        private void ResetLift(bool broadcast)
        {
            _liftByte = 0;
            _liftSent = 0;
            _nextLiftSendAt = 0f;
            _liftSendHeartbeatAt = 0f;
            if (broadcast && _liftBroadcast != 0 && _weapon != null)
                PublishLift(_weapon.playerHeldBy, Time.time);
            _liftBroadcast = 0;
        }

        /// <summary>
        /// <see cref="ChainsawRules.Cancel"/> for <paramref name="reason"/>. A cancel that clears
        /// the start (<see cref="ChainsawRules.ClearsStart"/>) on the server also takes the live
        /// <c>Pulls To Start</c>, as creation does; one that keeps it (a dropped running saw) keeps
        /// the saw's own, so its count still reads N/N. A client keeps the server's value until the
        /// broadcast brings it, and keeps any bloody State still in flight off the bar until then
        /// (<see cref="ChainsawContactRules.NoteLocalCancel"/>, #675 S2).
        /// </summary>
        private ChainsawEvents CancelState(ChainsawCancelReason reason, bool server)
        {
            bool clears = ChainsawRules.ClearsStart(_state, reason);
            ChainsawEvents events = ChainsawRules.Cancel(ref _state, reason);
            if (server && clears)
                _state.PullsToStart = ChainsawRules.ClampPullsToStart(Tuning.PullsToStart);
            if (!server)
                ChainsawContactRules.NoteLocalCancel(ref _barBloodGate, Time.time);
            return events;
        }

        /// <summary>
        /// The cancel reason for a holder the server judged invalid without a hook reaching this
        /// saw: no holder left is a drop, a dead holder is a death, an uncontrolled one has
        /// disconnected; anything else (pocketed, switched away, mid-handover) keeps the start.
        /// </summary>
        private static ChainsawCancelReason HolderLostReason(PlayerControllerB holder)
        {
            if (holder == null)
                return ChainsawCancelReason.Drop;
            if (holder.isPlayerDead)
                return ChainsawCancelReason.Death;
            if (!holder.isPlayerControlled)
                return ChainsawCancelReason.Disconnect;
            return ChainsawCancelReason.HolderInvalid;
        }

        private void OnDestroy()
        {
            Live.Remove(this);
            PresentationEndContact("destroyed");
            PresentationReleaseBarBlood();
        }

        // -----------------------------------------------------------------------------------------
        // Input
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// The reload key on the holder's own client (<see cref="Y4NGZWeaponBase.ItemInteractLeftRight"/>
        /// passes only <see cref="WeaponReloadInput.IsReloadKeyDispatch"/>). A host applies the pull
        /// on the server path with the server's roll; a client predicts it and asks. A started saw
        /// below a full meter takes a top-up pull (#765 W10-5) and a full one refuses it, so R does
        /// nothing on a full saw; a client whose own meter has run out asks at once, before the
        /// server's stall State lands (<see cref="ChainsawRules.OwnerPredictPull"/>).
        /// </summary>
        internal void LocalRequestPull()
        {
            Y4NGZWeaponBase weapon = _weapon;
            if (weapon == null || !weapon.IsSpawned || !IsLocalHolder())
                return;

            PlayerControllerB holder = weapon.playerHeldBy;
            // The server would answer HolderInvalid; asking anyway only costs a round trip.
            if (!HolderValid(holder))
                return;

            NetworkManager manager = NetworkManager.Singleton;
            if (manager != null && manager.IsServer)
            {
                // The holder's own gate decides whether there is anything to ask for (a pull
                // already running or a started saw with a full meter is not), exactly as it does on a client.
                ChainsawState probe = _state;
                ushort probeSeq = _localSeq;
                if (ChainsawRules.OwnerPredictPull(ref probe, ref probeSeq) == ChainsawEvents.None)
                    return;

                _localSeq = probeSeq;
                ChainsawTuning tuning = Tuning;
                ChainsawRules.ServerApplyPull(
                    ref _state, senderIsHolder: true, holderValid: true, _localSeq,
                    tuning.PullDurationSeconds, tuning.PullFailChance, UnityEngine.Random.value, tuning.PullsToStart);
                _stateDirty = true;
                return;
            }

            if (ChainsawRules.OwnerPredictPull(ref _state, ref _localSeq) == ChainsawEvents.None)
                return;

            ChainsawNet.SendRequest(weapon.NetworkObjectId, ChainsawRules.RequestPull, on: true, _localSeq);
            _predictedAt = Time.time;
        }

        /// <summary>
        /// Server: one holder request from <see cref="ChainsawNet"/>. The sender must be the
        /// current holder (<c>actualClientId</c>, the Netcode id a named message carries; the 0-3
        /// <c>playerClientId</c> diverges after a rejoin, <c>FlamethrowerStreamDriver.cs:939-949</c>).
        /// Every verdict but NotHolder carries the ack, so it is broadcast.
        /// </summary>
        internal void ServerOnRequest(ulong senderClientId, byte kind, bool on, ushort seq)
        {
            Y4NGZWeaponBase weapon = _weapon;
            if (weapon == null || !weapon.IsSpawned)
                return;

            PlayerControllerB holder = weapon.playerHeldBy;
            bool senderIsHolder = holder != null && holder.actualClientId == senderClientId;
            bool holderValid = HolderValid(holder);

            ChainsawVerdict verdict;
            if (kind == ChainsawRules.RequestPull)
            {
                ChainsawTuning tuning = Tuning;
                verdict = ChainsawRules.ServerApplyPull(
                    ref _state, senderIsHolder, holderValid, seq,
                    tuning.PullDurationSeconds, tuning.PullFailChance, UnityEngine.Random.value, tuning.PullsToStart);
            }
            else
            {
                verdict = ChainsawRules.ServerApplyRev(ref _state, senderIsHolder, holderValid, on, seq);
            }

            if (verdict != ChainsawVerdict.NotHolder)
                _stateDirty = true;
        }

        /// <summary>
        /// Server: one bar pose from <see cref="ChainsawNet"/> (#765), already finite. Kept only
        /// from the current, valid holder's own client (<c>actualClientId</c>, as
        /// <see cref="ServerOnRequest"/>), with when it arrived; anything else, the camera it carries
        /// included, changes nothing and casts no ray. The kept pose's camera position is checked for
        /// a clear line from the host's copy of the holder's camera here, one ray per pose, never per
        /// probe, and only when it is within <see cref="ChainsawCutAxisRules.BarPoseEyeToleranceMetres"/>
        /// of that copy (<see cref="IsSentEyeVisible"/>, W10-4). Each evaluation judges it
        /// (<see cref="JudgeOwnerBarPose"/>, <see cref="JudgeOwnerEye"/>).
        /// </summary>
        internal void ServerOnBarPose(ulong senderClientId, Vector3 barBase, Vector3 barTip, Vector3 eye, Vector3 forward)
        {
            Y4NGZWeaponBase weapon = _weapon;
            if (weapon == null || !weapon.IsSpawned)
                return;

            PlayerControllerB holder = weapon.playerHeldBy;
            if (holder == null || holder.actualClientId != senderClientId || !HolderValid(holder))
                return;

            _hasBarPose = true;
            _barPoseBase = barBase;
            _barPoseTip = barTip;
            _barPoseEye = eye;
            _barPoseForward = forward;
            _barPoseEyeVisible = IsSentEyeVisible(holder, eye);
            _barPoseSender = senderClientId;
            _barPoseReceivedAt = Time.time;
        }

        /// <summary>Server (#765 W10-4): whether the world leaves a clear line from the host's copy of
        /// <paramref name="holder"/>'s gameplay camera to the camera position their client sent;
        /// false with no camera, and false without a ray when the sent position is over
        /// <see cref="ChainsawCutAxisRules.BarPoseEyeToleranceMetres"/> from the host's copy, which
        /// <see cref="ChainsawCutAxisRules.JudgeBarPoseEye"/> refuses as FarFromHostEye while the
        /// host's copy stays put; if that copy has since moved within 1.5 m, the stored false gives
        /// Hidden (the sent camera is refused more often, never accepted wrongly). No sent position
        /// costs a ray longer than 1.5 m. A sent position within
        /// 0.05 m of the host's copy is visible: <see cref="FlamethrowerStreamDriver.IsWorldOccluded"/>
        /// casts no ray that short.</summary>
        private static bool IsSentEyeVisible(PlayerControllerB holder, Vector3 sentEye)
        {
            Camera camera = holder.gameplayCamera;
            if (camera == null)
                return false;
            Vector3 hostEye = camera.transform.position;
            // Squared, in doubles, as JudgeBarPoseEye measures it: a huge finite sent position
            // overflows nothing here and is refused without a ray.
            double limit = (double)ChainsawCutAxisRules.BarPoseEyeToleranceMetres * ChainsawCutAxisRules.BarPoseEyeToleranceMetres;
            double dx = (double)sentEye.x - hostEye.x, dy = (double)sentEye.y - hostEye.y, dz = (double)sentEye.z - hostEye.z;
            if (!(dx * dx + dy * dy + dz * dz <= limit))
                return false;
            return !FlamethrowerStreamDriver.IsWorldOccluded(hostEye, sentEye, null);
        }

        /// <summary>
        /// Server: one lift from <see cref="ChainsawNet"/> (#765 W9-B). Kept only from the current,
        /// valid holder's own client (<c>actualClientId</c>, as <see cref="ServerOnBarPose"/>) and
        /// only for that holder's slot (<see cref="ChainsawContactWire.HolderByte"/>); anything else
        /// changes nothing. The frame's relay sends it on (<see cref="ServerTrackLift"/>).
        /// </summary>
        internal void ServerOnLift(ulong senderClientId, byte holderSlot, byte lift)
        {
            Y4NGZWeaponBase weapon = _weapon;
            if (weapon == null || !weapon.IsSpawned)
                return;

            PlayerControllerB holder = weapon.playerHeldBy;
            if (holder == null || holder.actualClientId != senderClientId || !HolderValid(holder)
                || holderSlot != ChainsawContactWire.HolderByte(holder.playerClientId))
                return;

            _liftByte = lift;
        }

        /// <summary>
        /// Client: the server's relay of the holder's lift (#765 W9-B), taken only for this saw's
        /// current holder (<see cref="ChainsawContactWire.IsCurrentHolder"/>, so a relay for a
        /// former holder never lands on the next) and never by the local holder, whose lift is its
        /// own sample. A relay that arrives before the saw is initialised is dropped; the server's
        /// heartbeat repeats a non-zero one.
        /// </summary>
        internal void OnLiftReceived(byte holderSlot, byte lift)
        {
            Y4NGZWeaponBase weapon = _weapon;
            if (weapon == null)
                return;

            PlayerControllerB holder = weapon.playerHeldBy;
            if (!ChainsawContactWire.IsCurrentHolder(
                    holderSlot, holder != null && weapon.isHeld, holder != null ? holder.playerClientId : 0UL)
                || holder == LocalPlayerLookup.Resolve())
                return;

            _liftByte = lift;
        }

        // -----------------------------------------------------------------------------------------
        // Frame
        // -----------------------------------------------------------------------------------------

        private void Update()
        {
            Y4NGZWeaponBase weapon = _weapon;
            if (weapon == null || !weapon.IsSpawned)
                return;

            float now = Time.time;
            float dt = Time.deltaTime;
            PlayerControllerB holder = weapon.playerHeldBy;
            bool equipped = holder != null && weapon.isHeld && !weapon.isPocketed && !holder.isPlayerDead;
            PlayerControllerB local = LocalPlayerLookup.Resolve();
            bool isLocalHolder = holder != null && local != null && holder == local;
            bool holderValid = HolderValid(holder);

            NetworkManager manager = NetworkManager.Singleton;
            bool isServer = manager != null && manager.IsServer;
            if (isServer)
                ServerUpdate(holder, holderValid, isLocalHolder, now, dt);
            else
                ClientUpdate(holder, holderValid, isLocalHolder, now, dt);

            PresentationApply(new ChainsawPresentationFrame
            {
                State = _state,
                Equipped = equipped,
                Holder = holder,
                IsLocalHolder = isLocalHolder,
                OwnerPending = !isServer && isLocalHolder
                    && !ChainsawRules.OwnerAcceptsServer(_localSeq, _state.AckSeq, now - _predictedAt),
                StateKnown = isServer || _hasServerState,
                HostCutIntervalSeconds = ChainsawRules.ResolveHostCutInterval(
                    isServer, Tuning.DamageTickInterval, _hostCutIntervalSeconds),
                BarBloody = ChainsawContactRules.IsBarBloodVisible(in _barBloodGate, _state.Bloody, now),
                Lift = _liftByte,
            });
        }

        private void ServerUpdate(PlayerControllerB holder, bool holderValid, bool isLocalHolder, float now, float dt)
        {
            ChainsawEvents events = ChainsawEvents.None;

            // A holder who died, disconnected, pocketed or switched away without a hook reaching
            // this saw (a client that drops off never sends its own drop) stops it here. A dead or
            // vanished holder stops the rev and keeps a running saw's start and meter (a pull count
            // short of the start resets, as a drop does, #765 W10-5); a disconnected one also
            // unstarts it. Only a change is acted on, so a saw left on the ground does not
            // broadcast every frame.
            if (!holderValid)
            {
                ChainsawCancelReason reason = HolderLostReason(holder);
                if (ChainsawRules.CancelChanges(_state, reason))
                {
                    events |= CancelState(reason, server: true);
                    ForgetBarPose();
                    _stateDirty = true;
                }
            }

            if (isLocalHolder && holderValid)
                HostRevInput(holder);

            events |= ChainsawRules.Advance(ref _state, dt, authoritative: true);
            TrackRevDiagnostics();

            // A stopped rev or another holder releases every open contact before this frame's
            // evaluation can raise the next holder's events (#765 W11-A).
            ServerForceContactReleases(holder, holderValid);

            // The contact-armed damage probe and the free-running world pass share one evaluation
            // when both are due (#765 W10-4).
            bool damageDue = ChainsawRules.TryBeginDamageTick(ref _damageGate, now, _state.Revving);
            bool worldDue = ChainsawRules.TryConsumeWorldTick(
                ref _nextWorldTickTime, now, Tuning.DamageTickInterval, _state.Revving);
            if (damageDue || worldDue)
                ServerDamageTick(holder, isLocalHolder, now, damageDue, worldDue);

            if (ChainsawRules.TryConsumeContactProbe(ref _nextContactProbeAt, _contactRecords, now, _state.Revving))
                ServerProbeContacts(holder, isLocalHolder, now);

            ServerTrackLift(holder, holderValid, isLocalHolder, now);

            if (events != ChainsawEvents.None || _stateDirty || now >= _nextHeartbeatAt)
                ServerBroadcast(now);
        }

        /// <summary>
        /// The host's held rev key, applied straight to the server state. Only on an edge the
        /// holder's own gate would send (<see cref="ChainsawRules.OwnerPredictRev"/> on a copy), so a
        /// held rev key on a stalled, unstarted or pulling saw does not acknowledge and broadcast
        /// every frame.
        /// </summary>
        private void HostRevInput(PlayerControllerB holder)
        {
            bool want = ChainsawInput.IsRevHeld() && ChainsawInput.CanRevNow(holder);
            ChainsawState probe = _state;
            ushort probeSeq = _localSeq;
            if (ChainsawRules.OwnerPredictRev(ref probe, want, ref probeSeq) == ChainsawEvents.None)
                return;

            _localSeq = probeSeq;
            ChainsawRules.ServerApplyRev(ref _state, senderIsHolder: true, holderValid: true, want, _localSeq);
            _stateDirty = true;
        }

        private void ClientUpdate(PlayerControllerB holder, bool holderValid, bool isLocalHolder, float now, float dt)
        {
            if (isLocalHolder)
            {
                // A holder the server would judge invalid never asks to rev: the rejection would
                // undo the prediction and the next frame would ask again, once per round trip.
                // It may still release (a stop is always worth sending).
                bool want = holderValid && ChainsawInput.IsRevHeld() && ChainsawInput.CanRevNow(holder);
                ChainsawEvents predicted = ChainsawRules.OwnerPredictRev(ref _state, want, ref _localSeq);
                if ((predicted & (ChainsawEvents.RevStarted | ChainsawEvents.RevStopped)) != 0)
                {
                    // The bar first, on the request's own sequenced pipeline, so the rev's first
                    // tick on the server can already cut along it (#765).
                    if ((predicted & ChainsawEvents.RevStarted) != 0)
                        SendOwnerBarPose(holder, now);
                    ChainsawNet.SendRequest(_weapon.NetworkObjectId, ChainsawRules.RequestRev, want, _localSeq);
                    _predictedAt = now;
                }
            }

            ChainsawRules.Advance(ref _state, dt, authoritative: false);

            // While its predicted or server state revs, the holder keeps the server's copy of the
            // bar it sees fresh (#765, ChainsawCutAxisRules.BarPoseFreshSeconds). This is the
            // client branch: the server never runs it.
            if (ChainsawCutAxisRules.ShouldSendBarPose(
                    isServer: false, isLocalHolder && holderValid, _state.Revving, now, _nextBarPoseSendAt))
                SendOwnerBarPose(holder, now);

            // The holder alone samples its first-person lift (#765 W9-B); nobody else probes.
            if (isLocalHolder)
                OwnerSendLift(holder, holderValid, now);
        }

        /// <summary>Client holder: sends the bar it sees in first person (#765,
        /// <see cref="WeaponFirstPersonAnimation.TryGetFirstPersonChainsawBar"/>) with its gameplay
        /// camera's position and forward (W10-4) when that bar and the camera resolve, and schedules
        /// the next periodic send either way.</summary>
        private void SendOwnerBarPose(PlayerControllerB holder, float now)
        {
            _nextBarPoseSendAt = ChainsawCutAxisRules.NextBarPoseSendAt(now);
            Camera camera = holder != null ? holder.gameplayCamera : null;
            if (camera == null)
                return;
            if (WeaponFirstPersonAnimation.TryGetFirstPersonChainsawBar(_weapon, out Vector3 barBase, out Vector3 barTip))
            {
                Transform view = camera.transform;
                ChainsawNet.SendBarPose(_weapon.NetworkObjectId, barBase, barTip, view.position, view.forward);
            }
        }

        /// <summary>
        /// Client holder, every frame (#765 W9-B): its first-person wall lift
        /// (<see cref="SampleOwnerLift"/>; 0 while the server would judge it an invalid holder), sent
        /// to the server when <see cref="ChainsawRules.ShouldSendLift"/> passes: at most every
        /// <see cref="ChainsawRules.LiftSendIntervalSeconds"/>, and only on a change of
        /// <see cref="ChainsawRules.LiftSendStepUnits"/> or more or on reaching either end. While
        /// the last send was non-zero, the current sample goes out again every
        /// <see cref="ChainsawRules.LiftHeartbeatSeconds"/> (still never inside the send interval),
        /// so the server's copy recovers from a reset this client did not make.
        /// </summary>
        private void OwnerSendLift(PlayerControllerB holder, bool holderValid, float now)
        {
            _liftByte = holderValid ? SampleOwnerLift() : (byte)0;
            bool heartbeat = _liftSent != 0 && now >= _liftSendHeartbeatAt && now >= _nextLiftSendAt;
            if (!heartbeat && !ChainsawRules.ShouldSendLift(_liftByte, _liftSent, now, _nextLiftSendAt))
                return;

            ChainsawNet.SendLift(_weapon.NetworkObjectId, ChainsawContactWire.HolderByte(holder.playerClientId), _liftByte);
            _liftSent = _liftByte;
            _nextLiftSendAt = now + ChainsawRules.LiftSendIntervalSeconds;
            _liftSendHeartbeatAt = now + ChainsawRules.LiftHeartbeatSeconds;
        }

        /// <summary>The local holder's first-person wall lift as its wire byte (#765 W9-B): the
        /// fraction <see cref="WeaponFirstPersonAnimation.TryGetChainsawLiftFraction"/> reads off the
        /// probe the first-person pose already ran, 0 without a live first-person session. No
        /// physics query of its own.</summary>
        private byte SampleOwnerLift() =>
            ChainsawRules.QuantizeLift(
                WeaponFirstPersonAnimation.TryGetChainsawLiftFraction(_weapon, out float fraction) ? fraction : 0f);

        /// <summary>
        /// Server, every frame (#765 W9-B): the holder's lift is 0 while the holder is invalid, the
        /// host's own first-person sample while the host holds the saw, and a remote holder's last
        /// valid message otherwise (<see cref="ServerOnLift"/>). Relayed to everyone under the
        /// holder's own gate (<see cref="ChainsawRules.ShouldSendLift"/>), and a non-zero relay is
        /// re-sent every <see cref="ChainsawRules.LiftHeartbeatSeconds"/>, so a late joiner learns
        /// it within a second.
        /// </summary>
        private void ServerTrackLift(PlayerControllerB holder, bool holderValid, bool isLocalHolder, float now)
        {
            if (!holderValid)
                _liftByte = 0;
            else if (isLocalHolder)
                _liftByte = SampleOwnerLift();

            bool heartbeat = _liftBroadcast != 0 && now >= _liftHeartbeatAt;
            if (heartbeat || ChainsawRules.ShouldSendLift(_liftByte, _liftBroadcast, now, _nextLiftBroadcastAt))
                PublishLift(holder, now);
        }

        /// <summary>Server: relays <see cref="_liftByte"/> to everyone for <paramref name="holder"/>'s
        /// slot (<see cref="ChainsawContactWire.NoHolder"/> with none, which no client takes) and
        /// restarts the relay's gate and heartbeat (#765 W9-B).</summary>
        private void PublishLift(PlayerControllerB holder, float now)
        {
            byte holderSlot = holder != null
                ? ChainsawContactWire.HolderByte(holder.playerClientId)
                : ChainsawContactWire.NoHolder;
            ChainsawNet.PublishLift(_weapon.NetworkObjectId, holderSlot, _liftByte);
            _liftBroadcast = _liftByte;
            _nextLiftBroadcastAt = now + ChainsawRules.LiftSendIntervalSeconds;
            _liftHeartbeatAt = now + ChainsawRules.LiftHeartbeatSeconds;
        }

        /// <summary>Client: a State from the server, with the server's cut interval it carried
        /// (already sanitised; unknown from an old host's v2). The local holder keeps an
        /// unacknowledged prediction; everyone else takes the snapshot whole. Every snapshot also
        /// reaches the bar's blood gate (<see cref="ChainsawContactRules.NoteSnapshot"/>, #675 S2).</summary>
        internal void OnStateReceived(in ChainsawState snapshot, float hostCutIntervalSeconds)
        {
            _hasServerState = true;
            _hostCutIntervalSeconds = hostCutIntervalSeconds;
            ChainsawContactRules.NoteSnapshot(ref _barBloodGate, snapshot.Bloody);
            if (_weapon == null)
            {
                // Arrived before Start: keep it, so Initialize does not reset it to unstarted.
                _state = snapshot;
                _hasState = true;
                return;
            }

            bool ownerPredicting = IsLocalHolder();
            bool accepts = ChainsawRules.OwnerAcceptsServer(_localSeq, snapshot.AckSeq, Time.time - _predictedAt);
            ChainsawRules.ApplySnapshot(ref _state, snapshot, ownerPredicting, accepts);
            _hasState = true;
        }

        private void ServerBroadcast(float now)
        {
            _stateDirty = false;
            _nextHeartbeatAt = now + (_state.Revving || _state.Pulling
                ? ChainsawRules.HeartbeatActiveSeconds
                : ChainsawRules.HeartbeatIdleSeconds);
            ChainsawNet.PublishState(_weapon.NetworkObjectId, _state, Tuning.DamageTickInterval);
        }

        /// <summary>
        /// Server: the rev's world-contact and cut summary (#531 P5, D34). A rev start clears the
        /// counters; a rev end that ran at least one tick logs one line, unconditionally, so a rev
        /// that drew nothing still says how near the bar came, which axis the last tick cut and
        /// probed along (<c>fp|owner|world|eye|body</c>), how deep along the view its capsule started and
        /// ended (#675 W8-C1) and how many cuts landed. Runs before the
        /// frame's tick, so a tick on the frame a rev starts counts toward that rev; an end
        /// applied between frames (a request, a drop, a round cancel) is seen on the next frame.
        /// </summary>
        private void TrackRevDiagnostics()
        {
            bool revving = _state.Revving;
            if (revving == _diagRevving)
                return;

            _diagRevving = revving;
            if (revving)
            {
                _revTicks = 0;
                _revContacts = 0;
                _revNearest = float.PositiveInfinity;
                _revCuts = 0;
                _revAxisName = "none";
                _revCutStartDepth = 0f;
                _revCutEndDepth = 0f;
                return;
            }

            if (_revTicks <= 0)
                return;

            string nearest = _revNearest < float.PositiveInfinity
                ? _revNearest.ToString("F2", CultureInfo.InvariantCulture)
                : "none";
            Plugin.Log?.LogInfo(
                $"[Y4NGZChainsaw] rev end ticks={_revTicks} contacts={_revContacts} nearest={nearest} " +
                $"axis={_revAxisName} | cut start={_revCutStartDepth.ToString("F2", CultureInfo.InvariantCulture)} " +
                $"end={_revCutEndDepth.ToString("F2", CultureInfo.InvariantCulture)} " +
                $"contacts={_revCuts.ToString(CultureInfo.InvariantCulture)}");
        }

        // -----------------------------------------------------------------------------------------
        // Damage (server)
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// One evaluation's cut axis (#675 W8-C1, #765, <see cref="ResolveCutAxis"/>), shared by
        /// the damage capsule and the world contact probe: where it came from, the holder's eye and
        /// view (the gameplay camera, else the body: <see cref="BodyView"/>; for a remote holder the
        /// camera their client sent while it passes: <see cref="OwnerEye"/>), and the capsule's
        /// segment, the visible bar from its base to its padded tip for every source
        /// (<see cref="ChainsawCutAxisSource.Eye"/> seats the visible FP bar's length along the view).
        /// </summary>
        private struct CutAxis
        {
            public ChainsawCutAxisSource Source;
            public bool BodyView;
            /// <summary>Eye and Forward are the remote holder's own camera, sent with the accepted
            /// owner pose and accepted by <see cref="ChainsawCutAxisRules.JudgeBarPoseEye"/> (#765
            /// W10-4), not the host's copy.</summary>
            public bool OwnerEye;
            public Vector3 Eye;
            public Vector3 Forward;
            public Vector3 Start;
            public Vector3 End;
        }

        /// <summary>
        /// One evaluation along the frame's cut axis (<see cref="ResolveCutAxis"/>, #675 W8-C1,
        /// #765): the damage probe when <paramref name="probeDamage"/> (the contact-armed gate,
        /// <see cref="ChainsawRules.TryBeginDamageTick"/>, #765 W10-4) and the world pass when
        /// <paramref name="worldTick"/> (its own cadence, <see cref="ChainsawRules.TryConsumeWorldTick"/>),
        /// on one axis when both are due. The probe is a capsule of the catalog's
        /// <c>BarCutRadiusMetres</c> around the visible bar, from its base to <c>TipPadMetres</c> past its tip
        /// (<see cref="ChainsawRules.TryResolveBarCutCapsule"/>), or around the visible FP bar's
        /// length seated along the view when no bar resolves
        /// (<see cref="ChainsawRules.ResolveEyeFallbackBar"/>); the capsule itself bounds the reach.
        /// The evaluation raises this saw's contact serial once (<see cref="_contactTick"/>), shared
        /// by every contact event it raises, the world contact's included. Every creature and other
        /// player in the capsule is cut once, at its point nearest the cut's segment
        /// (<see cref="CutContact"/>), as long as that point is not behind the eye
        /// (<see cref="ChainsawRules.IsAheadOfEye"/>) and the world does not stand between the eye
        /// and it; any other hittable in it (a turret, a mine) is touched once under the same two
        /// gates and takes no damage (<see cref="TouchDamageable"/>). The flame thrower's collider
        /// pass is the template (<c>FlamethrowerStreamDriver.cs:820-853</c>) and its host damage
        /// pair the enemy hit (<c>:721-725</c>); players take vanilla's other-client damage RPC as
        /// Lethal Hands does (<c>NativeFistsPatch.cs:719-721</c>). The probe closes the gate
        /// (<see cref="ChainsawRules.EndDamageTick"/>) with whether it struck: a cut, or a damageable
        /// touched. A throw closes it as a strike, so a creature whose <c>HitEnemy</c> throws is
        /// retried at the cut cadence, not every probe. The world contact runs after the cuts on the
        /// same axis (<see cref="ServerWorldContact"/>), on its own: it never arms or moves the
        /// damage gate, nothing in it stops or delays a cut, and a cut that throws does not cost it.
        /// </summary>
        /// <summary>Creature/player cut forgiveness (BetterArmory#11): pulls the bar capsule back
        /// toward the eye so point-blank enemies right in front of the player are never in a dead zone,
        /// extends the reach slightly to match melee combat spacing, and widens the creature overlap
        /// radius while keeping world-surface contacts on the exact visible bar.</summary>
        private const float CreatureCutMinRadiusMetres = 0.35f;
        private const float CreatureCutTipExtendMetres = 0.30f;
        private const float CreatureCutMinBaseDepthMetres = 0.20f;
        private const float CreatureCutViewFallbackEndDepthMetres = 1.65f;
        private const float PointBlankOcclusionSkipMetres = 0.45f;

        private static void ResolveCreatureCutCapsule(
            in CutAxis axis, float baseRadius, out Vector3 start, out Vector3 end, out float effectiveRadius)
        {
            effectiveRadius = Mathf.Max(baseRadius, CreatureCutMinRadiusMetres);
            start = axis.Start;
            end = axis.End;
            Vector3 bar = end - start;
            float len = bar.magnitude;
            if (len > 1e-4f)
            {
                Vector3 dir = bar / len;
                end += dir * CreatureCutTipExtendMetres;
                float startDepth = DepthAlongView(in axis, start);
                if (startDepth > CreatureCutMinBaseDepthMetres)
                {
                    float pullBack = Mathf.Min(startDepth - CreatureCutMinBaseDepthMetres, 0.65f);
                    Vector3 pulled = start - dir * pullBack;
                    if (DepthAlongView(in axis, pulled) >= 0.05f)
                        start = pulled;
                }
            }
        }

        private void ServerDamageTick(PlayerControllerB holder, bool isLocalHolder, float now, bool probeDamage, bool worldTick)
        {
            if (holder == null)
                return;

            ChainsawTuning tuning = Tuning;
            float radius = Mathf.Max(0.01f, tuning.BarCutRadiusMetres);
            _contactTick++;
            int count = 0;
            bool axisResolved = false;
            bool struck = false;
            CutAxis axis = default;
            try
            {
                ResolveCutAxis(holder, isLocalHolder, tuning.TipPadMetres, tuning.DamageTickInterval, now, out axis);
                axisResolved = true;
                _revAxisName = axis.OwnerEye ? "owner-eye" : ChainsawCutAxisRules.LogName(axis.Source, axis.BodyView);
                _revCutStartDepth = DepthAlongView(in axis, axis.Start);
                _revCutEndDepth = DepthAlongView(in axis, axis.End);

                int enemyMask = EnemiesLayerMask();
                int playerMask = StartOfRound.Instance != null ? StartOfRound.Instance.playersMask : 0;
                int sweepMask = enemyMask | playerMask | MapHazardsLayerMask();
                // A world pass alone queries nothing here: the cut loop below then has no candidate.
                if (probeDamage)
                {
                    ResolveCreatureCutCapsule(in axis, radius, out Vector3 cutStart, out Vector3 cutEnd, out float cutRadius);
                    count = Physics.OverlapCapsuleNonAlloc(
                        cutStart, cutEnd, cutRadius, SweepColliders, sweepMask,
                        QueryTriggerInteraction.Collide);
                }

                TickEnemies.Clear();
                TickPlayers.Clear();
                _tickHittableCount = 0;
                for (int i = 0; i < count; i++)
                {
                    Collider collider = SweepColliders[i];
                    SweepColliders[i] = null;
                    if (collider == null)
                        continue;

                    // A creature or a player is cut or refused by its own rules; anything else, or a
                    // collider on their layers that names neither, may be another hittable.
                    int layerBit = 1 << collider.gameObject.layer;
                    if ((enemyMask & layerBit) != 0)
                    {
                        EnemyAI enemy = FlamethrowerStreamDriver.ResolveEnemyFromCollider(collider);
                        if (enemy != null)
                        {
                            if (tuning.EnemyDamagePerTick > 0
                                && CutEnemy(collider, enemy, holder, in axis, tuning.EnemyDamagePerTick,
                                    tuning.DamageTickInterval, now))
                            {
                                _revCuts++;
                                struck = true;
                            }
                            continue;
                        }
                    }
                    else if ((playerMask & layerBit) != 0)
                    {
                        PlayerControllerB player = ResolvePlayer(collider);
                        if (player != null)
                        {
                            if (tuning.PlayerDamagePerTick > 0
                                && CutPlayer(collider, player, holder, in axis, tuning.PlayerDamagePerTick,
                                    tuning.DamageTickInterval, now))
                            {
                                _revCuts++;
                                struck = true;
                            }
                            continue;
                        }
                    }

                    if (TouchDamageable(collider, holder, in axis, tuning.DamageTickInterval, now))
                        struck = true;
                }

                // If the hip-offset bar capsule missed creatures (e.g., short enemies like Hoarding Bugs
                // or Snare Fleas right under the crosshair, or enemies slightly above the bar), sweep a
                // view-centered forward capsule so aiming directly at an enemy reliably cuts it (BetterArmory#11).
                if (probeDamage && TickEnemies.Count == 0 && tuning.EnemyDamagePerTick > 0 && axis.Forward.sqrMagnitude > 1e-6f)
                {
                    Vector3 fwd = axis.Forward.normalized;
                    Vector3 viewStart = axis.Eye + fwd * CreatureCutMinBaseDepthMetres;
                    Vector3 viewEnd = axis.Eye + fwd * CreatureCutViewFallbackEndDepthMetres;
                    int viewCount = Physics.OverlapCapsuleNonAlloc(
                        viewStart, viewEnd, CreatureCutMinRadiusMetres, SweepColliders, enemyMask,
                        QueryTriggerInteraction.Collide);
                    count = Mathf.Max(count, viewCount);
                    for (int i = 0; i < viewCount; i++)
                    {
                        Collider collider = SweepColliders[i];
                        SweepColliders[i] = null;
                        if (collider == null)
                            continue;

                        EnemyAI enemy = FlamethrowerStreamDriver.ResolveEnemyFromCollider(collider);
                        if (enemy != null
                            && CutEnemy(collider, enemy, holder, in axis, tuning.EnemyDamagePerTick,
                                tuning.DamageTickInterval, now))
                        {
                            _revCuts++;
                            struck = true;
                        }
                    }
                }

                if (probeDamage)
                    PruneContacts(now, tuning.DamageTickInterval);
            }
            catch (Exception e)
            {
                // A modded creature's HitEnemy may throw; the saw must keep broadcasting and drawing.
                // The throw closes the probe as a strike, so it is not retried every probe.
                struck = true;
                if (LogGate.Every("BetterArmory.Chainsaw.tick", 30))
                    Plugin.Log?.LogWarning($"[Y4NGZChainsaw] Damage tick failed: {e}");
            }
            finally
            {
                if (count > 0)
                    Array.Clear(SweepColliders, 0, Mathf.Min(count, SweepColliders.Length));
                TickEnemies.Clear();
                TickPlayers.Clear();
                _tickHittableCount = 0;
                // In the finally, so a strike before a throw still sets the floor.
                if (probeDamage)
                    ChainsawRules.EndDamageTick(ref _damageGate, now, tuning.DamageTickInterval, struck);
            }

            if (worldTick && axisResolved)
                ServerWorldContact(holder, in axis, tuning.DamageTickInterval, now);
        }

        /// <summary>Cuts <paramref name="enemy"/>, behind <paramref name="collider"/>, when it passes
        /// every gate; true when it was cut. Its contact is where the cut's segment first touches it,
        /// else its point nearest the segment (<see cref="CutContact"/>, #675 W8-C1). A creature
        /// whose contact is behind the eye, or that the world hides from the eye, is skipped; the
        /// capsule alone bounds how far the cut reaches (#765). An accepted cut on a creature that
        /// bleeds marks the saw Bloody (<see cref="ChainsawContactRules.MarkBloody"/>), dirtying the
        /// state once so this frame's broadcast carries it. After the hit, a spawned creature raises
        /// one creature contact event: its NetworkObjectId, the host's material and blood tint, the
        /// bone nearest the contact (<see cref="EncodeCreatureBone"/>), the contact and its normal
        /// in that bone's space (<see cref="SetBoneLocalContact"/>), and the hit SFX's
        /// first-contact rule as its new-contact flag; once published it opens or refreshes the
        /// creature's contact record (<see cref="NoteContactOpen"/>, #765 W11-A).</summary>
        private bool CutEnemy(
            Collider collider, EnemyAI enemy, PlayerControllerB holder, in CutAxis axis, int damage,
            float interval, float now)
        {
            bool dead = enemy.isEnemyDead;
            // Vanilla refuses a hit on a grounded-only hitbox (EnemyAICollisionDetect.cs:40-49).
            EnemyAICollisionDetect detect = collider.GetComponent<EnemyAICollisionDetect>();
            bool groundedOnlyHitbox = detect != null && detect.onlyCollideWhenGrounded && !detect.alwaysAllowHitting;
            bool alreadyHit = TickEnemies.Contains(enemy);
            // The verdicts that need no contact come first, so a collider that cannot be cut (dead,
            // grounded-only, already cut this tick) never pays for the contact search. The caller
            // resolved the creature.
            if (ChainsawRules.ClassifyEnemy(true, dead, groundedOnlyHitbox, alreadyHit, occluded: false)
                != ChainsawTargetVerdict.Accept)
                return false;

            // Nothing behind the eye is cut: the capsule's radius reaches behind the bar's base.
            Vector3 eye = axis.Eye;
            Vector3 contact = CutContact(collider, playerBody: false, in axis, out Vector3 axisPoint);
            if (!IsAheadOfEye(in axis, contact))
                return false;
            // The raycast is the dearest check, so it runs last (ClassifyEnemy's Occluded).
            // Skip world occlusion when point-blank (matching vanilla Shovel.cs:186).
            if (Vector3.Distance(eye, contact) > PointBlankOcclusionSkipMetres
                && FlamethrowerStreamDriver.IsWorldOccluded(eye, contact, enemy))
                return false;

            TickEnemies.Add(enemy);
            // One material resolve per cut: the Bloody flag and the event's material and tint.
            // From the creature, not the collider: the saw accepts a creature collider without
            // EnemyAICollisionDetect, which the collider lookup reads as Neutral (#675 W8-C2).
            ImpactMaterial material = ImpactMaterialCatalog.Resolve(enemy);
            bool bleeds = ImpactMaterialCatalog.Bleeds(material);
            if (ChainsawContactRules.MarkBloody(ref _state, bleeds))
                _stateDirty = true;
            bool known = _contactTimes.TryGetValue(enemy, out float lastContact);
            bool firstContact = ChainsawRules.IsFirstContact(known, lastContact, now, interval);
            _contactTimes[enemy] = now;

            // The flame thrower's host pair exactly (FlamethrowerStreamDriver.cs:721-725): apply
            // here, then tell every other client, skipping the host's own loopback. Never
            // HitEnemyOnLocalClient: for a remote holder it would apply twice on the host
            // (EnemyAI.cs:2363-2428).
            enemy.HitEnemy(damage, holder, firstContact, ChainsawRules.HitId);
            PlayerControllerB local = LocalPlayerLookup.Resolve();
            int skipLocalPlayerId = local != null ? (int)local.playerClientId : -1;
            enemy.HitEnemyClientRpc(damage, skipLocalPlayerId, firstContact, ChainsawRules.HitId);
            HitConfirmNet.ServerConfirm(holder, HitConfirmKind.Chainsaw, damage);

            NetworkObject enemyObject = enemy.NetworkObject;
            if (enemyObject != null && enemyObject.IsSpawned)
            {
                ChainsawContactEvent creature = NewContactEvent(
                    ChainsawContactKind.Creature, holder, enemyObject.NetworkObjectId, contact,
                    ContactNormal(contact, axisPoint, eye), firstContact);
                creature.Material = (byte)material;
                Color tint = ImpactMaterialCatalog.BloodTint(material);
                creature.TintRgba = ChainsawContactWire.PackTint(tint.r, tint.g, tint.b, tint.a);
                Transform bone = EncodeCreatureBone(enemyObject.transform, enemy, collider, contact, ref creature);
                SetBoneLocalContact(bone, ref creature);
                if (RaiseContactEvent(in creature))
                    NoteContactOpen(ChainsawContactKind.Creature, creature.TargetId, enemy.GetInstanceID(), creature.HolderId, now);
            }
            return true;
        }

        /// <summary>Cuts <paramref name="player"/>, behind <paramref name="collider"/>, when they
        /// pass every gate; true when they were cut. Their contact is where the cut's segment first
        /// touches them, else their point nearest the segment (<see cref="CutContact"/>, #675
        /// W8-C1). A player whose contact is behind the eye, or that the world hides from the eye,
        /// is skipped. After the damage RPC, one player contact event (#765): the victim's
        /// <c>playerClientId</c>, the contact and its normal, new by the creature's gap rule, per
        /// player; once published it opens or refreshes the player's contact record
        /// (<see cref="NoteContactOpen"/>, #765 W11-A).</summary>
        private bool CutPlayer(
            Collider collider, PlayerControllerB player, PlayerControllerB holder, in CutAxis axis, int damage,
            float interval, float now)
        {
            bool isHolder = player == holder;
            bool controlled = player.isPlayerControlled;
            bool dead = player.isPlayerDead;
            bool inEnemyAnimation = player.inAnimationWithEnemy != null;
            bool alreadyHit = TickPlayers.Contains(player);
            // The verdicts that need no contact come first, so the holder's own colliders, a dead,
            // uncontrolled or grabbed player and one already cut this tick never pay for the
            // contact search. The caller resolved the player.
            if (ChainsawRules.ClassifyPlayer(true, isHolder, controlled, dead, inEnemyAnimation, alreadyHit, occluded: false)
                != ChainsawTargetVerdict.Accept)
                return false;

            // Nothing behind the eye is cut: a teammate just behind the holder is not.
            Vector3 eye = axis.Eye;
            Vector3 contact = CutContact(collider, playerBody: true, in axis, out Vector3 axisPoint);
            if (!IsAheadOfEye(in axis, contact))
                return false;
            // The raycast is the dearest check, so it runs last (ClassifyPlayer's Occluded).
            if (Vector3.Distance(eye, contact) > PointBlankOcclusionSkipMetres
                && FlamethrowerStreamDriver.IsWorldOccluded(eye, contact, null))
                return false;

            TickPlayers.Add(player);
            Vector3 direction = player.transform.position - eye;
            direction = direction.sqrMagnitude < 1e-8f ? holder.transform.forward : direction.normalized;

            // DamagePlayer is owner-only (PlayerControllerB.cs:1090); this RPC runs it on the
            // victim's own client (PlayerControllerB.cs:8175-8219), cause fixed to Bludgeoning.
            player.DamagePlayerFromOtherClientClientRpc(
                damage, direction, (int)holder.playerClientId, Mathf.Max(0, player.health - damage));

            ulong victim = player.playerClientId;
            bool known = _playerContactTimes.TryGetValue(victim, out float lastContact);
            bool newContact = ChainsawRules.IsFirstContact(known, lastContact, now, interval);
            _playerContactTimes[victim] = now;
            ChainsawContactEvent hit = NewContactEvent(
                ChainsawContactKind.Player, holder, victim, contact, ContactNormal(contact, axisPoint, eye), newContact);
            if (RaiseContactEvent(in hit))
                NoteContactOpen(ChainsawContactKind.Player, victim, player.GetInstanceID(), hit.HolderId, now);
            return true;
        }

        /// <summary>
        /// Any other hittable in the cut (#765): a collider whose <c>IHittable</c> is neither a
        /// creature's hitbox nor a player, with no creature or player above it, and not the saw's
        /// or the holder's own (<see cref="ChainsawContactWire.IsDamageableCandidate"/>). Under the
        /// cut's two gates (ahead of the eye; not hidden from the eye by the world, its own body
        /// excepted, <see cref="IsOccludedExcept"/>) it raises one
        /// damageable contact event per hittable per tick: its spawned NetworkObjectId (else 0),
        /// the contact and its normal, the world classifier's family and surface
        /// (<see cref="ClassifyWorldSurface"/>), new by the creature's gap rule, per hittable. It
        /// takes no damage and no <c>Hit</c> call: the damage rules are unchanged. True exactly when
        /// it raised that event (a strike for the damage gate, #765 W10-4). A published event opens
        /// or refreshes the hittable's contact record by its instance id (<see cref="NoteContactOpen"/>,
        /// #765 W11-A).
        /// </summary>
        private bool TouchDamageable(Collider collider, PlayerControllerB holder, in CutAxis axis, float interval, float now)
        {
            IHittable hittable = collider.GetComponentInParent<IHittable>();
            Component target = hittable as Component;
            bool hasHittable = target != null;
            bool enemyHitbox = hittable is EnemyAICollisionDetect;
            bool playerHittable = hittable is PlayerControllerB;
            // The parent and own-collider lookups run only for a hittable not already refused.
            bool lookUp = hasHittable && !enemyHitbox && !playerHittable;
            if (!ChainsawContactWire.IsDamageableCandidate(
                    hasHittable, enemyHitbox, playerHittable,
                    lookUp && collider.GetComponentInParent<EnemyAI>() != null,
                    lookUp && collider.GetComponentInParent<PlayerControllerB>() != null,
                    lookUp && IsOwnCollider(collider, holder)))
                return false;

            int id = target.GetInstanceID();
            for (int i = 0; i < _tickHittableCount; i++)
            {
                if (TickHittables[i] == id)
                    return false;
            }
            if (_tickHittableCount >= TickHittables.Length)
                return false;

            Vector3 eye = axis.Eye;
            Vector3 contact = CutContact(collider, playerBody: false, in axis, out Vector3 axisPoint);
            if (!IsAheadOfEye(in axis, contact))
                return false;
            NetworkObject networkObject = target.GetComponentInParent<NetworkObject>();
            if (IsOccludedExcept(eye, contact, networkObject != null ? networkObject.transform : target.transform))
                return false;

            TickHittables[_tickHittableCount++] = id;
            bool known = _hittableContactTimes.TryGetValue(id, out float lastContact);
            bool newContact = ChainsawRules.IsFirstContact(known, lastContact, now, interval);
            _hittableContactTimes[id] = now;

            WeaponWorldImpactFamily family = ClassifyWorldSurface(
                collider, StartOfRound.Instance, out int surfaceIndex, out _, out _);
            ulong targetId = networkObject != null && networkObject.IsSpawned ? networkObject.NetworkObjectId : 0UL;
            ChainsawContactEvent touch = NewContactEvent(
                ChainsawContactKind.Damageable, holder, targetId, contact, ContactNormal(contact, axisPoint, eye), newContact);
            touch.SurfaceIndex = ToWireSurface(surfaceIndex);
            touch.Family = (byte)family;
            if (RaiseContactEvent(in touch))
                NoteContactOpen(ChainsawContactKind.Damageable, targetId, id, touch.HolderId, now);
            return true;
        }

        /// <summary>The player behind a collider on the players' layers: on it, else above it.</summary>
        private static PlayerControllerB ResolvePlayer(Collider collider)
        {
            PlayerControllerB player = collider.GetComponent<PlayerControllerB>();
            return player != null ? player : collider.GetComponentInParent<PlayerControllerB>();
        }

        /// <summary><see cref="FlamethrowerStreamDriver.IsWorldOccluded"/>'s ray from the eye to a
        /// contact, except that a hit on <paramref name="body"/> or under it (a turret's own
        /// housing) does not hide the contact (#765).</summary>
        private static bool IsOccludedExcept(Vector3 eye, Vector3 contact, Transform body)
        {
            Vector3 delta = contact - eye;
            float distance = delta.magnitude;
            if (distance <= 0.05f)
                return false;
            StartOfRound round = StartOfRound.Instance;
            int mask = round != null ? round.collidersAndRoomMaskAndDefault : Physics.DefaultRaycastLayers;
            if (!Physics.Raycast(eye, delta / distance, out RaycastHit hit, distance - 0.05f, mask, QueryTriggerInteraction.Ignore))
                return false;
            return hit.transform != body && !hit.transform.IsChildOf(body);
        }

        /// <summary>A contact's normal, facing back toward the cut's axis so the impact sprays out
        /// of the cut; toward the eye when the contact lies on the axis, straight up when it is the
        /// eye too.</summary>
        private static Vector3 ContactNormal(Vector3 contact, Vector3 axisPoint, Vector3 eye)
        {
            Vector3 normal = axisPoint - contact;
            if (normal.sqrMagnitude < 1e-8f)
                normal = eye - contact;
            return normal.sqrMagnitude < 1e-8f ? Vector3.up : normal.normalized;
        }

        /// <summary>A surface index as the wire carries it: none (<see cref="ChainsawRules.NoWorldSurface"/>)
        /// for an unknown or out-of-range one.</summary>
        private static short ToWireSurface(int surfaceIndex) =>
            surfaceIndex >= 0 && surfaceIndex <= short.MaxValue ? (short)surfaceIndex : ChainsawRules.NoWorldSurface;

        /// <summary>A contact event of this tick (#765): this saw, the tick serial, the holder's slot
        /// (<see cref="ChainsawContactWire.HolderByte"/>: <see cref="ChainsawContactWire.NoHolder"/>
        /// past 254), the kind, the target, the contact and its normal and the new-contact flag; no
        /// surface, the Default family, and no strike, material, tint or bone until the caller adds
        /// them.</summary>
        private ChainsawContactEvent NewContactEvent(
            ChainsawContactKind kind, PlayerControllerB holder, ulong targetId, Vector3 point, Vector3 normal, bool newContact)
        {
            return new ChainsawContactEvent
            {
                WeaponId = _weapon.NetworkObjectId,
                Tick = _contactTick,
                HolderId = ChainsawContactWire.HolderByte(holder.playerClientId),
                Kind = kind,
                TargetId = targetId,
                PointX = point.x,
                PointY = point.y,
                PointZ = point.z,
                NormalX = normal.x,
                NormalY = normal.y,
                NormalZ = normal.z,
                SurfaceIndex = ChainsawRules.NoWorldSurface,
                Family = (byte)WeaponWorldImpactFamily.Default,
                Flags = newContact ? ChainsawContactWire.FlagNewContact : (byte)0,
            };
        }

        /// <summary>
        /// Host: one contact event, presented as every peer presents it (#765): written into the
        /// static buffer (<see cref="ChainsawContactWire.Write"/>), decoded back from those bytes
        /// against this peer's surface table (<see cref="ChainsawContactWire.TryRead"/>), sent
        /// unchanged (<see cref="ChainsawNet.PublishContactEvent"/>, which copies the bytes at
        /// once), then presented from the decoded copy (<see cref="PresentContactEvent"/>), so every
        /// client decodes exactly what the host draws and a presentation exception cannot cancel the
        /// send. False when the bytes do not decode (a non-finite point on anything but a release):
        /// nothing is sent or presented.
        /// </summary>
        private bool RaiseContactEvent(in ChainsawContactEvent contact)
        {
            int length = ChainsawContactWire.Write(ContactEventBuffer, in contact);
            StartOfRound round = StartOfRound.Instance;
            int surfaceCount = round != null && round.footstepSurfaces != null ? round.footstepSurfaces.Length : 0;
            if (length == 0
                || !ChainsawContactWire.TryRead(ContactEventBuffer, length, surfaceCount, out ChainsawContactEvent decoded))
                return false;

            ChainsawNet.PublishContactEvent(ContactEventBuffer, length);
            PresentContactEvent(in decoded, fromHost: true);
            return true;
        }

        /// <summary>
        /// Server (#765 W11-A): after a published non-release event, opens or refreshes its contact
        /// record (<see cref="ChainsawRules.NoteContactRecord"/>; an open creature record is never
        /// evicted, so with every target slot an open creature the contact is not recorded until a
        /// probe closes one). A record it displaced (the non-creature target seen least recently, or
        /// the same key under another holder or target) has its
        /// release published at once, so no peer keeps a contact the server no longer tracks. Every
        /// displacement this driver reaches names another target than the event just published
        /// (<see cref="ServerForceContactReleases"/> runs before the evaluation, so a holder change
        /// never reaches here), so that release cannot end what the event presented.
        /// </summary>
        private void NoteContactOpen(ChainsawContactKind kind, ulong targetId, int localId, byte holderId, float now)
        {
            ChainsawRules.NoteContactRecord(_contactRecords, kind, targetId, localId, holderId, now, out ChainsawContactRecord displaced);
            if (displaced.Open)
                PublishContactRelease(in displaced);
        }

        /// <summary>
        /// Server: one closed record's release (<see cref="ChainsawContactWire.ReleaseEvent"/>:
        /// its kind, target and holder slot, with this saw's current contact serial), raised as every
        /// contact event is (<see cref="RaiseContactEvent"/>): sent reliably and in order to every
        /// client, then presented here. A release never opens or refreshes a record. A failure logs
        /// at most every 30 s.
        /// </summary>
        private void PublishContactRelease(in ChainsawContactRecord record)
        {
            try
            {
                RaiseContactEvent(ChainsawContactWire.ReleaseEvent(
                    _weapon.NetworkObjectId, _contactTick, record.HolderId, record.Kind, record.TargetId));
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.Chainsaw.contactRelease", 30))
                    Plugin.Log?.LogWarning($"[Y4NGZChainsaw] Contact release failed: {e}");
            }
        }

        /// <summary>
        /// Server, every update once the state has advanced (#765 W11-A): each open record whose saw
        /// stopped revving (the trigger let go, a stall, a pocket, drop or death) or whose holder
        /// slot is not the current holder's (<see cref="ChainsawContactWire.NoHolder"/> without a
        /// valid holder; <see cref="ChainsawRules.ShouldForceContactRelease"/>) closes and publishes
        /// its release, before this frame's evaluation can raise the next holder's events.
        /// </summary>
        private void ServerForceContactReleases(PlayerControllerB holder, bool holderValid)
        {
            byte holderByte = holderValid ? ChainsawContactWire.HolderByte(holder.playerClientId) : ChainsawContactWire.NoHolder;
            bool revving = _state.Revving;
            for (int i = 0; i < _contactRecords.Length; i++)
            {
                if (!ChainsawRules.ShouldForceContactRelease(in _contactRecords[i], revving, holderByte))
                    continue;

                ChainsawRules.CloseContactRecord(ref _contactRecords[i]);
                PublishContactRelease(in _contactRecords[i]);
            }
        }

        /// <summary>
        /// Server, the presence probe (#765 W11-A), due at most every
        /// <see cref="ChainsawRules.ContactProbeIntervalSeconds"/> while revving with a record open
        /// (<see cref="ChainsawRules.TryConsumeContactProbe"/>). The cut axis resolves as an
        /// evaluation's does (<see cref="ResolveCutAxis"/>); without one (no holder, or a throw)
        /// every open record misses. The world record is present when the world pass would find a
        /// contact now (<see cref="FindWorldContact"/>, the very search that pass applies, so the two
        /// never disagree); the target records share one overlap of the damage probe's capsule
        /// (<see cref="ProbeContactTargets"/>). Each query runs only while a record of its side is
        /// open, and on its own: a throw in one is a miss for its own records only. Every open record
        /// then takes its verdict (<see cref="ChainsawRules.NoteContactProbe"/>), and one missed twice
        /// in a row publishes its release. The probe moves neither the contact serial, the damage
        /// gate, the world cadence nor the rev summary.
        /// </summary>
        private void ServerProbeContacts(PlayerControllerB holder, bool isLocalHolder, float now)
        {
            Array.Clear(ContactProbePresent, 0, ContactProbePresent.Length);
            bool worldOpen = _contactRecords[ChainsawRules.WorldContactRecord].Open;
            bool targetOpen = false;
            for (int i = ChainsawRules.WorldContactRecord + 1; i < _contactRecords.Length; i++)
                targetOpen |= _contactRecords[i].Open;

            ChainsawTuning tuning = Tuning;
            CutAxis axis = default;
            bool axisResolved = false;
            if (holder != null)
            {
                try
                {
                    ResolveCutAxis(holder, isLocalHolder, tuning.TipPadMetres, tuning.DamageTickInterval, now, out axis);
                    axisResolved = true;
                }
                catch (Exception e)
                {
                    LogContactProbeFailure(e);
                }
            }

            StartOfRound round = StartOfRound.Instance;
            if (axisResolved && worldOpen && round != null)
            {
                try
                {
                    ContactProbePresent[ChainsawRules.WorldContactRecord] =
                        FindWorldContact(holder, round, in axis, out _, out _, out _, out _);
                }
                catch (Exception e)
                {
                    ContactProbePresent[ChainsawRules.WorldContactRecord] = false;
                    LogContactProbeFailure(e);
                }
            }

            if (axisResolved && targetOpen)
            {
                try
                {
                    ProbeContactTargets(in axis, Mathf.Max(0.01f, tuning.BarCutRadiusMetres));
                }
                catch (Exception e)
                {
                    // A part-run overlap proves nothing: every target record misses this probe.
                    for (int i = ChainsawRules.WorldContactRecord + 1; i < ContactProbePresent.Length; i++)
                        ContactProbePresent[i] = false;
                    LogContactProbeFailure(e);
                }
            }

            for (int i = 0; i < _contactRecords.Length; i++)
            {
                if (ChainsawRules.NoteContactProbe(ref _contactRecords[i], ContactProbePresent[i], now))
                    PublishContactRelease(in _contactRecords[i]);
            }
        }

        /// <summary>A presence probe failure, logged at most every 30 s.</summary>
        private static void LogContactProbeFailure(Exception e)
        {
            if (LogGate.Every("BetterArmory.Chainsaw.contactProbe", 30))
                Plugin.Log?.LogWarning($"[Y4NGZChainsaw] Contact probe failed: {e}");
        }

        /// <summary>
        /// The presence probe's target query (#765 W11-A): one overlap of the damage probe's capsule
        /// (the cut axis, <c>Bar Cut Radius Metres</c>, the creature, player and map-hazard layers,
        /// triggers included) into the cut's own buffer, each collider resolved as the damage probe
        /// resolves it: a creature (<see cref="FlamethrowerStreamDriver.ResolveEnemyFromCollider"/>),
        /// a player (<see cref="ResolvePlayer"/>), else a hittable, looked up only while a
        /// damageable record is open. Every open target record whose instance id it finds is present
        /// (<see cref="MarkContactPresent"/>); a dead or unspawned creature and a dead player are not.
        /// </summary>
        private void ProbeContactTargets(in CutAxis axis, float radius)
        {
            bool damageableOpen = false;
            for (int i = ChainsawRules.WorldContactRecord + 1; i < _contactRecords.Length; i++)
                damageableOpen |= _contactRecords[i].Open && _contactRecords[i].Kind == ChainsawContactKind.Damageable;

            int enemyMask = EnemiesLayerMask();
            int playerMask = StartOfRound.Instance != null ? StartOfRound.Instance.playersMask : 0;
            int count = 0;
            try
            {
                ResolveCreatureCutCapsule(in axis, radius, out Vector3 cutStart, out Vector3 cutEnd, out float cutRadius);
                count = Physics.OverlapCapsuleNonAlloc(
                    cutStart, cutEnd, cutRadius, SweepColliders, enemyMask | playerMask | MapHazardsLayerMask(),
                    QueryTriggerInteraction.Collide);
                for (int i = 0; i < count; i++)
                {
                    Collider collider = SweepColliders[i];
                    if (collider == null)
                        continue;

                    int layerBit = 1 << collider.gameObject.layer;
                    if ((enemyMask & layerBit) != 0)
                    {
                        EnemyAI enemy = FlamethrowerStreamDriver.ResolveEnemyFromCollider(collider);
                        if (enemy != null)
                        {
                            NetworkObject enemyObject = enemy.NetworkObject;
                            if (!enemy.isEnemyDead && enemyObject != null && enemyObject.IsSpawned)
                                MarkContactPresent(ChainsawContactKind.Creature, enemy.GetInstanceID());
                            continue;
                        }
                    }
                    else if ((playerMask & layerBit) != 0)
                    {
                        PlayerControllerB player = ResolvePlayer(collider);
                        if (player != null)
                        {
                            if (!player.isPlayerDead)
                                MarkContactPresent(ChainsawContactKind.Player, player.GetInstanceID());
                            continue;
                        }
                    }

                    if (damageableOpen)
                    {
                        Component target = collider.GetComponentInParent<IHittable>() as Component;
                        if (target != null)
                            MarkContactPresent(ChainsawContactKind.Damageable, target.GetInstanceID());
                    }
                }
            }
            finally
            {
                if (count > 0)
                    Array.Clear(SweepColliders, 0, Mathf.Min(count, SweepColliders.Length));
            }
        }

        /// <summary>Marks the open target record of <paramref name="kind"/> and
        /// <paramref name="localId"/> present for this probe (#765 W11-A).</summary>
        private void MarkContactPresent(ChainsawContactKind kind, int localId)
        {
            for (int i = ChainsawRules.WorldContactRecord + 1; i < _contactRecords.Length; i++)
            {
                if (_contactRecords[i].Open && _contactRecords[i].Kind == kind && _contactRecords[i].LocalId == localId)
                    ContactProbePresent[i] = true;
            }
        }

        /// <summary>
        /// The creature contact's bone (#765), as root-first sibling indices from the creature's
        /// NetworkObject (<paramref name="root"/>): the skinned bone under it nearest the contact
        /// (<see cref="NearestBone"/>), else the cut collider's own transform; one not under the
        /// root encodes depth 0 (the root itself). Only the first
        /// <see cref="ChainsawContactWire.MaxBoneDepth"/> levels are kept, so a deeper bone encodes
        /// its deepest encodable ancestor (<see cref="ChainsawContactWire.EncodeBonePath"/>).
        /// Returns the transform the encoded path names: the bone, or that ancestor.
        /// </summary>
        private static Transform EncodeCreatureBone(
            Transform root, EnemyAI enemy, Collider collider, Vector3 point, ref ChainsawContactEvent contact)
        {
            Transform bone = NearestBone(root, enemy, point);
            if (bone == null)
                bone = collider.transform;

            int depth = 0;
            Transform t = bone;
            while (t != null && t != root)
            {
                depth++;
                t = t.parent;
            }
            if (t == null)
            {
                depth = 0;
                bone = root;
            }

            t = bone;
            for (int level = depth - 1; level >= 0; level--)
            {
                if (level < BonePathScratch.Length)
                    BonePathScratch[level] = t.GetSiblingIndex();
                t = t.parent;
            }
            int encoded = ChainsawContactWire.EncodeBonePath(BonePathScratch, Mathf.Min(depth, BonePathScratch.Length), ref contact);
            for (int level = depth; level > encoded; level--)
                bone = bone.parent;
            return bone;
        }

        /// <summary>A creature event's point and normal, given in world space, rewritten in the
        /// space of <paramref name="bone"/>, the transform its path names (#765). Each peer rebuilds
        /// them from its own pose of that bone (<see cref="TryResolveCreatureTarget"/>), so a
        /// client's wound lands on its own copy of a moving creature.</summary>
        private static void SetBoneLocalContact(Transform bone, ref ChainsawContactEvent contact)
        {
            Vector3 point = bone.InverseTransformPoint(new Vector3(contact.PointX, contact.PointY, contact.PointZ));
            Vector3 normal = bone.InverseTransformDirection(
                new Vector3(contact.NormalX, contact.NormalY, contact.NormalZ)).normalized;
            contact.PointX = point.x;
            contact.PointY = point.y;
            contact.PointZ = point.z;
            contact.NormalX = normal.x;
            contact.NormalY = normal.y;
            contact.NormalZ = normal.z;
        }

        /// <summary>The skinned bone under <paramref name="root"/> nearest <paramref name="point"/>,
        /// or null when the creature has none. The bones are collected once per creature instance
        /// (<see cref="BoneCache"/>, emptied past <see cref="MaxBoneCacheEntries"/> creatures); a
        /// destroyed one is skipped.</summary>
        private static Transform NearestBone(Transform root, EnemyAI enemy, Vector3 point)
        {
            int key = enemy.GetInstanceID();
            if (!BoneCache.TryGetValue(key, out Transform[] bones))
            {
                if (BoneCache.Count >= MaxBoneCacheEntries)
                    BoneCache.Clear();
                bones = CollectBones(root);
                BoneCache[key] = bones;
            }

            Transform nearest = null;
            float nearestSq = float.PositiveInfinity;
            for (int i = 0; i < bones.Length; i++)
            {
                Transform bone = bones[i];
                if (bone == null)
                    continue;
                float sq = (bone.position - point).sqrMagnitude;
                if (sq < nearestSq)
                {
                    nearestSq = sq;
                    nearest = bone;
                }
            }
            return nearest;
        }

        /// <summary>Every distinct bone of the <c>SkinnedMeshRenderer</c>s under
        /// <paramref name="root"/> that lies under it too. Allocates, once per creature
        /// (<see cref="NearestBone"/>).</summary>
        private static Transform[] CollectBones(Transform root)
        {
            BoneScratch.Clear();
            SkinnedMeshRenderer[] renderers = root.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            for (int r = 0; r < renderers.Length; r++)
            {
                Transform[] rendererBones = renderers[r].bones;
                if (rendererBones == null)
                    continue;
                for (int b = 0; b < rendererBones.Length; b++)
                {
                    Transform bone = rendererBones[b];
                    if (bone != null && bone.IsChildOf(root) && !BoneScratch.Contains(bone))
                        BoneScratch.Add(bone);
                }
            }

            Transform[] bones = BoneScratch.ToArray();
            BoneScratch.Clear();
            return bones;
        }

        /// <summary>
        /// A cut candidate's contact (#675 W8-C1), and the point of the cut's segment it was read
        /// from (<paramref name="axisPoint"/>, which the impact's normal faces). On a candidate
        /// whose closest-point query is exact and convex (<see cref="TryFirstTouch"/>) it is where
        /// the segment, from its start, first touches the candidate, or the candidate's point
        /// nearest the segment when it never does
        /// (<see cref="ChainsawRules.ConvexBarFirstTouch{TShape}"/>), so the contact is where the
        /// bar enters, not a point of the candidate further along it. Any other collider (terrain,
        /// or a character controller or wheel on a creature) keeps the earlier search: the segment
        /// point nearest its bounds centre and its point nearest that
        /// (<see cref="ClosestPointOnCandidate"/>), then <see cref="BarContactRefinements"/> more
        /// alternations (<see cref="ChainsawRules.ClosestPointOnSegment"/>); the eye fallback is a
        /// bar like any other (#765) and refines the same way.
        /// </summary>
        private static Vector3 CutContact(Collider collider, bool playerBody, in CutAxis axis, out Vector3 axisPoint)
        {
            if (TryFirstTouch(collider, playerBody, axis.Start, axis.End, out axisPoint, out Vector3 touch))
                return touch;

            axisPoint = ClosestPointOnSegment(axis.Start, axis.End, collider.bounds.center);
            Vector3 contact = ClosestPointOnCandidate(collider, playerBody, axisPoint);
            for (int i = 0; i < BarContactRefinements; i++)
            {
                axisPoint = ClosestPointOnSegment(axis.Start, axis.End, contact);
                contact = ClosestPointOnCandidate(collider, playerBody, axisPoint);
            }
            return contact;
        }

        /// <summary><see cref="ChainsawRules.IsAheadOfEye"/> from the axis's eye along its view.</summary>
        private static bool IsAheadOfEye(in CutAxis axis, Vector3 point) =>
            ChainsawRules.IsAheadOfEye(
                axis.Eye.x, axis.Eye.y, axis.Eye.z, axis.Forward.x, axis.Forward.y, axis.Forward.z, point.x, point.y, point.z);

        /// <summary>
        /// <see cref="ChainsawRules.ConvexBarFirstTouch{TShape}"/> along <paramref name="a"/> to
        /// <paramref name="b"/> on a cut candidate whose closest-point query is exact and convex,
        /// read as <see cref="ClosestPointOnCandidate"/> reads it: a player's body and a concave
        /// creature mesh by their bounds (<see cref="BoundsShape"/>), a box, sphere, capsule or
        /// convex mesh by its own <c>ClosestPoint</c> (<see cref="ClosestPointWorks"/>). False for
        /// any other collider, or when no query gave a finite gap.
        /// </summary>
        private static bool TryFirstTouch(
            Collider collider, bool playerBody, Vector3 a, Vector3 b, out Vector3 barPoint, out Vector3 contact)
        {
            ChainsawConvexGap touch;
            if (playerBody || (collider is MeshCollider mesh && !mesh.convex))
            {
                var box = new BoundsShape { Bounds = collider.bounds };
                touch = ChainsawRules.ConvexBarFirstTouch(ref box, a.x, a.y, a.z, b.x, b.y, b.z);
            }
            else if (ClosestPointWorks(collider))
            {
                var shape = new ColliderShape { Collider = collider };
                touch = ChainsawRules.ConvexBarFirstTouch(ref shape, a.x, a.y, a.z, b.x, b.y, b.z);
            }
            else
            {
                barPoint = Vector3.zero;
                contact = Vector3.zero;
                return false;
            }

            barPoint = new Vector3(touch.BarX, touch.BarY, touch.BarZ);
            contact = new Vector3(touch.SurfaceX, touch.SurfaceY, touch.SurfaceZ);
            return touch.Gap < float.PositiveInfinity;
        }

        /// <summary>A cut candidate's point nearest <paramref name="point"/>: a player's body by its
        /// bounds (a CharacterController, which <c>Collider.ClosestPoint</c> does not support), a
        /// creature's by <see cref="FlamethrowerStreamDriver.ClosestPointOnCollider"/> (its bounds
        /// for a concave mesh).</summary>
        private static Vector3 ClosestPointOnCandidate(Collider collider, bool playerBody, Vector3 point) =>
            playerBody ? collider.bounds.ClosestPoint(point) : FlamethrowerStreamDriver.ClosestPointOnCollider(collider, point);

        /// <summary>
        /// One contact event on this peer (#765): the host's own, right after it decoded the bytes
        /// it sends (<see cref="RaiseContactEvent"/>), or a client's from <see cref="ChainsawNet"/>.
        /// Only what the event says is presented. An event whose holder is not this saw's current
        /// holder is dropped (<see cref="ChainsawContactWire.IsCurrentHolder"/>), so a late event
        /// never draws after a handover. A creature, player or damageable event first poses the
        /// holder (<c>PresentationContactPose</c>, #765 W9-E), whether or not its target resolves
        /// here. A new contact logs one Info line
        /// (<see cref="LogContactEvent"/>; a creature's once its bone resolves). A creature event
        /// presents as every creature cut has (<see cref="PresentCreatureEvent"/>); a world event
        /// keeps its looping contact effect, draws its flagged mark and ticks the cut sound and the cutting bog
        /// (<see cref="PresentWorldEvent"/>); a player event draws a slash where BloodVFX has the
        /// wound API (<c>PresentationPlayerContact</c>, #765 W9-D2); another damageable event draws
        /// nothing else yet.
        /// </summary>
        internal void PresentContactEvent(in ChainsawContactEvent contact, bool fromHost)
        {
            Y4NGZWeaponBase weapon = _weapon;
            PlayerControllerB holder = weapon != null ? weapon.playerHeldBy : null;
            // #765 W11-A: a host release only ends what it names (matched by kind and target), and the
            // host publishes it before any later holder's event, so it skips the holder gate.
            if (ChainsawContactWire.IsRelease(contact.Flags))
            {
                PresentContactRelease(in contact);
                return;
            }
            if (!ChainsawContactWire.IsCurrentHolder(
                    contact.HolderId, holder != null && weapon.isHeld, holder != null ? holder.playerClientId : 0UL))
                return;

            if (contact.Kind == ChainsawContactKind.Creature || contact.Kind == ChainsawContactKind.Player
                || contact.Kind == ChainsawContactKind.Damageable)
                PresentationContactPose(in contact, fromHost);

            bool newContact = (contact.Flags & ChainsawContactWire.FlagNewContact) != 0;
            if (contact.Kind == ChainsawContactKind.Creature)
            {
                PresentCreatureEvent(in contact, fromHost, newContact);
                return;
            }

            if (newContact)
                LogContactEvent(in contact, fromHost, resolved: false, Vector3.zero);
            if (contact.Kind == ChainsawContactKind.World)
                PresentWorldEvent(in contact);
            else if (contact.Kind == ChainsawContactKind.Player)
                PresentationPlayerContact(
                    contact.TargetId,
                    new Vector3(contact.PointX, contact.PointY, contact.PointZ),
                    new Vector3(contact.NormalX, contact.NormalY, contact.NormalZ));
        }

        /// <summary>A creature contact event (#765): the creature by its spawned NetworkObject, the
        /// host's bone on it and the event's point and normal rebuilt in world space from that bone
        /// (<see cref="TryResolveCreatureTarget"/>), with the host's material and blood tint. A new
        /// contact logs its Info line, then its Debug diagnostic (<see cref="LogCreatureContact"/>).
        /// Then the cutting bog's tick and the creature presentation (<c>PresentationContact</c>,
        /// <c>PresentationCreatureContact</c>), sized by the server's cut interval (#675 W8-C3).
        /// Nothing is drawn when the creature or its bone does not resolve here.</summary>
        private void PresentCreatureEvent(in ChainsawContactEvent contact, bool fromHost, bool newContact)
        {
            bool resolved = TryResolveCreatureTarget(
                in contact, out EnemyAI enemy, out Transform bone, out Collider collider, out Vector3 point, out Vector3 normal);
            if (newContact)
                LogContactEvent(in contact, fromHost, resolved, point);
            if (!resolved)
                return;

            // A material this build does not know reads as unjudged.
            ImpactMaterial material = ImpactMaterialCatalog.FromWire(contact.Material);
            if (newContact)
                LogCreatureContact(fromHost ? "host" : "client", enemy, material);

            ChainsawContactWire.UnpackTint(contact.TintRgba, out float r, out float g, out float b, out float a);
            PresentationContact();
            PresentationCreatureContact(
                enemy,
                collider,
                bone,
                new Vector3(contact.PointX, contact.PointY, contact.PointZ),
                point,
                normal,
                material,
                new Color(r, g, b, a),
                ChainsawRules.ResolveHostCutInterval(fromHost, Tuning.DamageTickInterval, _hostCutIntervalSeconds));
        }

        /// <summary>A world contact event (#765), on every peer, the host included: the presentation
        /// draws, when the host flagged it, the ragged-chop mark on the static surface the anchor
        /// probe finds at the decoded point and normal (#680/#722), and keeps the surface's looping
        /// contact effect at the point (#765 W9-C), never the firearm impact burst; then a tick of
        /// the cut sound on the decoded family and surface, and of the cutting bog. The gun surface
        /// one-shot stays muted: the chainsaw's contact sound is its loop (#675 W8-C3).</summary>
        private void PresentWorldEvent(in ChainsawContactEvent contact)
        {
            PresentationWorldContact(
                (WeaponWorldImpactFamily)contact.Family,
                contact.SurfaceIndex,
                new Vector3(contact.PointX, contact.PointY, contact.PointZ),
                new Vector3(contact.NormalX, contact.NormalY, contact.NormalZ),
                new Vector3(contact.StrikeX, contact.StrikeY, contact.StrikeZ),
                ChainsawRules.WorldContactDrawKind(contact.Flags));
            PresentationContact();
        }

        /// <summary>
        /// A creature event's target on this peer (#765): the spawned NetworkObject its
        /// <c>TargetId</c> names, with an <see cref="EnemyAI"/> on it or under it (no
        /// <c>EnemyAICollisionDetect</c> required); the bone its path names, each level's child by
        /// sibling index (the root at depth 0); the event's bone-local point and normal rebuilt in
        /// world space from this peer's pose of that bone; and a collider for the APIs that need
        /// one: the bone's own when an <c>EnemyAICollisionDetect</c> is on it or above it (the only
        /// way <see cref="ImpactMaterialCatalog.ResolveFromCollider"/> finds the creature), else the
        /// creature's first <c>EnemyAICollisionDetect</c>'s, else its first. False when the
        /// creature is not spawned here (gone, or not yet) or a level of the path does not exist
        /// here: the presentation is cosmetic, so it is simply not drawn.
        /// </summary>
        internal static bool TryResolveCreatureTarget(
            in ChainsawContactEvent contact, out EnemyAI enemy, out Transform bone, out Collider collider,
            out Vector3 point, out Vector3 normal)
        {
            enemy = null;
            bone = null;
            collider = null;
            point = Vector3.zero;
            normal = Vector3.up;
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || manager.SpawnManager == null
                || !manager.SpawnManager.SpawnedObjects.TryGetValue(contact.TargetId, out NetworkObject enemyObject)
                || enemyObject == null)
                return false;

            enemy = enemyObject.GetComponent<EnemyAI>();
            if (enemy == null)
                enemy = enemyObject.GetComponentInChildren<EnemyAI>();
            if (enemy == null)
                return false;

            bone = enemyObject.transform;
            for (int level = 0; level < contact.BoneDepth; level++)
            {
                int index = contact.GetBone(level);
                if (index >= bone.childCount)
                    return false;
                bone = bone.GetChild(index);
            }
            point = bone.TransformPoint(new Vector3(contact.PointX, contact.PointY, contact.PointZ));
            normal = bone.TransformDirection(new Vector3(contact.NormalX, contact.NormalY, contact.NormalZ)).normalized;

            collider = bone.GetComponent<Collider>();
            if (collider != null && collider.GetComponentInParent<EnemyAICollisionDetect>() == null)
                collider = null;
            if (collider == null)
            {
                EnemyAICollisionDetect detect = enemyObject.GetComponentInChildren<EnemyAICollisionDetect>();
                if (detect != null)
                    collider = detect.GetComponent<Collider>();
            }
            if (collider == null)
                collider = enemyObject.GetComponentInChildren<Collider>();
            return true;
        }

        /// <summary>One Info line per new contact event on every peer (#765), never per tick: the
        /// side that presented it, its kind, tick serial, holder slot, target, decoded wire point
        /// and bone depth, in the invariant culture. A creature's wire point is in its bone's space,
        /// so its line adds the point this peer rebuilt in world space (<paramref name="world"/>),
        /// or <c>none</c> when the bone did not resolve (<paramref name="resolved"/>).</summary>
        private static void LogContactEvent(in ChainsawContactEvent contact, bool fromHost, bool resolved, Vector3 world)
        {
            CultureInfo invariant = CultureInfo.InvariantCulture;
            string rebuilt = contact.Kind != ChainsawContactKind.Creature ? string.Empty
                : !resolved ? " world=none"
                : $" world=({world.x.ToString("F3", invariant)}, {world.y.ToString("F3", invariant)}, " +
                  $"{world.z.ToString("F3", invariant)})";
            Plugin.Log?.LogInfo(
                $"[Y4NGZChainsaw] contact {(fromHost ? "host" : "client")} " +
                $"kind={ChainsawContactWire.KindLogName(contact.Kind)} tick={contact.Tick.ToString(invariant)} " +
                $"holder={contact.HolderId.ToString(invariant)} target={contact.TargetId.ToString(invariant)} " +
                $"pos=({contact.PointX.ToString("F3", invariant)}, {contact.PointY.ToString("F3", invariant)}, " +
                $"{contact.PointZ.ToString("F3", invariant)}) bone={contact.BoneDepth.ToString(invariant)}{rebuilt}");
        }

        /// <summary>
        /// One Debug line per new creature contact (#531), so a log shows whether a cut could
        /// bleed: the creature, the impact material the caller resolved from the creature
        /// (<c>ImpactMaterialCatalog.Resolve</c>, #675 W8-C2), and whether that material bleeds.
        /// Changes nothing about the blood itself.
        /// </summary>
        private static void LogCreatureContact(string side, EnemyAI enemy, ImpactMaterial material)
        {
            string name = enemy.enemyType != null && !string.IsNullOrEmpty(enemy.enemyType.enemyName)
                ? enemy.enemyType.enemyName
                : enemy.name;
            Plugin.Log?.LogDebug(
                $"[Y4NGZChainsaw] Creature contact ({side}): enemy='{name}' material={material} " +
                $"bleeds={(ImpactMaterialCatalog.Bleeds(material) ? "yes" : "no")}");
        }

        /// <summary>
        /// The tick's world contact (#531), host only, while revving (it runs inside the damage
        /// tick), along the tick's cut axis (#675 W8-C1): the one world contact the bar makes now
        /// (<see cref="FindWorldContact"/>, the search the presence probe shares, #765 W11-A), applied
        /// when there is one (<see cref="ServerApplyWorldContact"/>). Each pass counts toward the
        /// rev's summary (<see cref="TrackRevDiagnostics"/>), its nearest pick included.
        /// </summary>
        private void ServerWorldContact(PlayerControllerB holder, in CutAxis axis, float interval, float now)
        {
            StartOfRound round = StartOfRound.Instance;
            if (round == null)
                return;

            try
            {
                _revTicks++;
                bool contact = FindWorldContact(
                    holder, round, in axis, out Collider collider, out Vector3 point, out Vector3 normal, out float nearest);
                if (nearest < _revNearest)
                    _revNearest = nearest;

                if (contact)
                    ServerApplyWorldContact(holder, round, collider, point, normal, in axis, interval, now);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.Chainsaw.world", 30))
                    Plugin.Log?.LogWarning($"[Y4NGZChainsaw] World contact failed: {e}");
            }
        }

        /// <summary>
        /// The world contact search (#531), shared by the world pass (<see cref="ServerWorldContact"/>,
        /// which applies it) and the presence probe (<see cref="ServerProbeContacts"/>, which only
        /// asks whether there is one, #765 W11-A), so the two cannot disagree. Along the cut axis,
        /// its start pulled back toward the eye (<see cref="ResolveWorldProbeSegment"/>), a capsule as
        /// wide as <see cref="ChainsawRules.WorldContactToleranceMetres"/> gathers the world geometry
        /// on the mask <see cref="WorldContactLayerMask"/> builds, minus the holder's and the saw's own
        /// colliders and anything the impact effects refuse as a surface
        /// (<see cref="WeaponImpactEffects.IsImpactSurface"/>); the one surface point nearest the bar
        /// wins (<see cref="ChainsawRules.ConsiderWorldCandidate"/>), so a tick has at most one, and
        /// it is a contact only when it lies within <see cref="ChainsawRules.WorldContactToleranceMetres"/>
        /// of the bar (<see cref="ChainsawRules.IsWorldContactPick"/>): the capsule gathers
        /// candidates, it is not the contact, and nothing wider can win, so a wider capsule would
        /// only fill the 32-slot buffer with a cluttered ship's colliders. A collider whose bounds
        /// cannot beat the current pick or the tolerance is never probed
        /// (<see cref="ChainsawRules.WorldCandidateCanWin"/>), and the scan stops at a pick the bar
        /// touches (<see cref="ChainsawRules.IsFinalWorldPick"/>). True with the contact's collider,
        /// point and normal; <paramref name="nearest"/> is the pick's distance, contact or not
        /// (infinite with none). Its own query buffer, cleared before it returns, so no allocation.
        /// </summary>
        private bool FindWorldContact(
            PlayerControllerB holder, StartOfRound round, in CutAxis axis,
            out Collider collider, out Vector3 point, out Vector3 normal, out float nearest)
        {
            collider = null;
            point = Vector3.zero;
            normal = Vector3.up;
            nearest = float.PositiveInfinity;
            int count = 0;
            try
            {
                ResolveWorldProbeSegment(in axis, out Vector3 start, out Vector3 end);

                // Surface points beyond the tolerance are never applied, so neither the capsule nor
                // the probe rays reach past it.
                float probeReach = ChainsawRules.WorldContactToleranceMetres;
                count = Physics.OverlapCapsuleNonAlloc(
                    start, end, probeReach, WorldColliders, WorldContactLayerMask(round), QueryTriggerInteraction.Ignore);

                ChainsawWorldPick pick = ChainsawRules.NoWorldPick();
                Vector3 bestPoint = Vector3.zero;
                Vector3 bestNormal = Vector3.up;
                for (int i = 0; i < count; i++)
                {
                    Collider candidate = WorldColliders[i];
                    if (candidate == null)
                        continue;

                    Bounds bounds = candidate.bounds;
                    Vector3 min = bounds.min;
                    Vector3 max = bounds.max;
                    float lowerBound = ChainsawRules.SegmentBoxDistanceLowerBound(
                        start.x, start.y, start.z, end.x, end.y, end.z, min.x, min.y, min.z, max.x, max.y, max.z);
                    if (!ChainsawRules.WorldCandidateCanWin(pick, lowerBound))
                        continue;

                    bool own = IsOwnCollider(candidate, holder);
                    bool surface = !own && WeaponImpactEffects.IsImpactSurface(candidate);
                    Vector3 candidatePoint = Vector3.zero;
                    Vector3 candidateNormal = Vector3.up;
                    float distance = float.PositiveInfinity;
                    bool found = surface && TryWorldSurfacePoint(
                        candidate, start, end, probeReach, out candidatePoint, out candidateNormal, out distance);
                    if (ChainsawRules.ConsiderWorldCandidate(
                            ref pick, i, ChainsawRules.PassesWorldFilter(own, surface, found), distance))
                    {
                        bestPoint = candidatePoint;
                        bestNormal = candidateNormal;
                        if (ChainsawRules.IsFinalWorldPick(pick))
                            break;
                    }
                }

                if (pick.Index < 0)
                    return false;
                nearest = pick.Distance;
                if (!ChainsawRules.IsWorldContactPick(pick))
                    return false;

                collider = WorldColliders[pick.Index];
                point = bestPoint;
                normal = bestNormal;
                return true;
            }
            finally
            {
                if (count > 0)
                    Array.Clear(WorldColliders, 0, Mathf.Min(count, WorldColliders.Length));
            }
        }

        /// <summary>
        /// The one place a world collider becomes the chainsaw's surface (#675 W8-C3): its surface
        /// index by the classifier the gun path uses (<see cref="WeaponSurfaceClassifier.ResolveSurfaceIndex"/>;
        /// -1 when unknown), its tag, and its family by <see cref="ChainsawRules.ResolveWorldFamily"/>:
        /// the tag's family (<see cref="WeaponWorldImpactFamilies.ForSurfaceTag"/>), then an untagged
        /// ship collider (under <c>StartOfRound.elevatorTransform</c>) as Metal, then a turret or
        /// mine as Metal. The host's world tick and the owner's bar probe both go through it, so the
        /// holder hears the material the host decides.
        /// </summary>
        internal static WeaponWorldImpactFamily ClassifyWorldSurface(
            Collider collider, StartOfRound round, out int surfaceIndex, out string surfaceTag, out bool surfaceKnown)
        {
            surfaceIndex = WeaponSurfaceClassifier.ResolveSurfaceIndex(collider);
            surfaceKnown = surfaceIndex >= 0;
            surfaceTag = WeaponSurfaceClassifier.SurfaceTag(surfaceIndex);
            Transform ship = round != null ? round.elevatorTransform : null;
            return ChainsawRules.ResolveWorldFamily(
                WeaponWorldImpactFamilies.ForSurfaceTag(surfaceTag),
                surfaceKnown,
                ship != null && collider.transform.IsChildOf(ship),
                ImpactMaterialCatalog.IsMetalHazard(collider));
        }

        /// <summary>The cut sound's material for a world surface (#675 W8-C3), on this peer's own
        /// surface table: the family the host sent or classified, refined for Default by the surface's
        /// gun-audio family (<see cref="ChainsawContactAudioRules.WorldMaterial"/>). An index below 0
        /// (none, or out of range on this peer) is unresolved.</summary>
        internal static ChainsawContactMaterial WorldContactMaterial(WeaponWorldImpactFamily family, int surfaceIndex)
        {
            WeaponImpactSoundFamily? audioFamily = surfaceIndex >= 0
                ? WeaponImpactAudioModel.FamilyForSurfaceTag(WeaponSurfaceClassifier.SurfaceTag(surfaceIndex))
                : (WeaponImpactSoundFamily?)null;
            return ChainsawContactAudioRules.WorldMaterial(family, audioFamily);
        }

        /// <summary>
        /// The host resolves the collider's surface index once, with the classifier the gun path
        /// uses (<see cref="WeaponSurfaceClassifier.ResolveSurfaceIndex"/>), and its family by
        /// <see cref="ChainsawRules.ResolveWorldFamily"/>: the tag's family
        /// (<see cref="WeaponWorldImpactFamilies.ForSurfaceTag"/>), then an untagged ship collider
        /// (under <c>StartOfRound.elevatorTransform</c>, the ship every in-ship object is parented
        /// to) as Metal, then a turret or mine as Metal. The strike is the holder's view rotation
        /// times <see cref="ChainsawContactRules.WorldContactKind"/>'s view-space strike
        /// (<see cref="MeleeMarkRules.StrikeLocal"/>: down the view, so minus the camera's up). The
        /// host alone decides whether this contact leaves a mark
        /// (<see cref="ChainsawRules.ShouldLeaveWorldMark"/>: a new contact by
        /// <see cref="ChainsawRules.IsNewWorldMarkContact"/>, whose gap scales with the cut interval,
        /// or <see cref="ChainsawRules.WorldMarkSpacingMetres"/> from the last mark), so a held bar
        /// does not re-place its mark every tick. The contact is one world contact event (#765,
        /// <see cref="RaiseContactEvent"/>): its point travels as exact floats, so the spacing read
        /// here is every peer's anchor, and every peer, the host included, draws the decoded event
        /// (<see cref="PresentWorldEvent"/>: sparks or dust, the ragged-chop mark when flagged, no
        /// collider, the gun surface one-shot muted, W8-C3 #675) and ticks the cut sound and the
        /// cutting bog. A new contact (<see cref="ChainsawRules.IsNewWorldContact"/>) is the event's
        /// new-contact flag and logs once here; the AI noise sounds there once per second of
        /// contact (<see cref="ChainsawRules.ShouldMakeWorldNoise"/>, the Lethal Hands punch's
        /// arguments). A published event opens or refreshes the world contact record
        /// (<see cref="NoteContactOpen"/>, #765 W11-A).
        /// </summary>
        private void ServerApplyWorldContact(
            PlayerControllerB holder, StartOfRound round, Collider collider, Vector3 point, Vector3 normal,
            in CutAxis axis, float interval, float now)
        {
            WeaponWorldImpactFamily family = ClassifyWorldSurface(
                collider, round, out int surfaceIndex, out string surfaceTag, out bool surfaceKnown);
            MeleeMarkRules.StrikeLocal(ChainsawContactRules.WorldContactKind, out float lx, out float ly, out float lz);
            Vector3 strike = HolderViewRotation(holder) * new Vector3(lx, ly, lz);
            int colliderId = collider.GetInstanceID();
            bool newContact = ChainsawRules.IsNewWorldContact(
                colliderId, _lastWorldContactColliderId, now, _lastWorldContactTime);
            bool newMarkContact = ChainsawRules.IsNewWorldMarkContact(
                colliderId, _lastWorldContactColliderId, now, _lastWorldContactTime, interval);
            bool mark = ChainsawRules.ShouldLeaveWorldMark(newMarkContact, (point - _lastWorldMarkPoint).sqrMagnitude);

            ChainsawContactEvent world = NewContactEvent(ChainsawContactKind.World, holder, 0UL, point, normal, newContact);
            world.StrikeX = strike.x;
            world.StrikeY = strike.y;
            world.StrikeZ = strike.z;
            world.SurfaceIndex = ToWireSurface(surfaceIndex);
            world.Family = (byte)family;
            if (mark)
                world.Flags |= ChainsawContactWire.FlagMark;
            // Only a contact every peer presents moves the mark spacing or holds the world record.
            if (RaiseContactEvent(in world))
            {
                if (mark)
                    _lastWorldMarkPoint = point;
                NoteContactOpen(ChainsawContactKind.World, 0UL, colliderId, world.HolderId, now);
            }

            if (newContact)
                LogWorldContact(collider, surfaceTag, family, surfaceKnown, point, in axis);
            _lastWorldContactColliderId = colliderId;
            _lastWorldContactTime = now;
            _revContacts++;

            if (ChainsawRules.ShouldMakeWorldNoise(ref _worldNoise, now, interval))
            {
                RoundManager.Instance?.PlayAudibleNoise(
                    point,
                    ChainsawRules.WorldNoiseRangeMetres,
                    ChainsawRules.WorldNoiseLoudness,
                    0,
                    holder.isInElevator && round.hangarDoorsClosed,
                    ChainsawRules.WorldNoiseId);
            }
        }

        /// <summary>
        /// One Info line per new world contact (#531 P5), unconditional so a playtest log shows
        /// whether the bar touched anything and what it drew: the surface tag (the collider's own
        /// tag when the table has none, <c>untagged</c> when it has none either), the family's log
        /// name (<see cref="ChainsawRules.WorldFamilyLogName"/>), the point and its depth along the
        /// holder's view, the collider, its layer and the tick's cut axis
        /// (<see cref="ChainsawCutAxisRules.LogName"/>, #675 W8-C1). Composed only when a line is
        /// written.
        /// </summary>
        private static void LogWorldContact(
            Collider collider, string surfaceTag, WeaponWorldImpactFamily family, bool surfaceKnown, Vector3 point,
            in CutAxis axis)
        {
            string surface = !string.IsNullOrEmpty(surfaceTag) ? surfaceTag : collider.tag;
            if (string.IsNullOrEmpty(surface))
                surface = "untagged";
            CultureInfo invariant = CultureInfo.InvariantCulture;
            Plugin.Log?.LogInfo(
                $"[Y4NGZChainsaw] world contact surface={surface} " +
                $"family={ChainsawRules.WorldFamilyLogName(family, surfaceKnown)} " +
                $"pos=({point.x.ToString("F2", invariant)}, {point.y.ToString("F2", invariant)}, {point.z.ToString("F2", invariant)}) " +
                $"depth={DepthAlongView(in axis, point).ToString("F2", invariant)} " +
                $"collider={collider.name} layer={LayerMask.LayerToName(collider.gameObject.layer)} " +
                $"axis={ChainsawCutAxisRules.LogName(axis.Source, axis.BodyView)}");
        }

        /// <summary>The holder's own body and the saw itself never count as world.</summary>
        private bool IsOwnCollider(Collider collider, PlayerControllerB holder)
        {
            Transform t = collider.transform;
            return t.IsChildOf(holder.transform) || (_weapon != null && t.IsChildOf(_weapon.transform));
        }

        /// <summary>
        /// The surface point of <paramref name="collider"/> nearest the bar
        /// (<paramref name="a"/> to <paramref name="b"/>), the surface normal there facing the bar,
        /// and how far the point is from the bar (0 when the bar touches or enters it). Exact on
        /// what <c>Collider.ClosestPoint</c> supports (primitives, convex meshes); probed with rays
        /// out to <paramref name="probeReach"/> on everything else (a concave mesh, terrain).
        /// </summary>
        private static bool TryWorldSurfacePoint(
            Collider collider, Vector3 a, Vector3 b, float probeReach, out Vector3 point, out Vector3 normal, out float distance)
        {
            return ClosestPointWorks(collider)
                ? TryConvexSurfacePoint(collider, a, b, out point, out normal, out distance)
                : TryProbeSurfacePoint(collider, a, b, probeReach, out point, out normal, out distance);
        }

        /// <summary>Whether <c>Collider.ClosestPoint</c> answers exactly for
        /// <paramref name="collider"/>: primitives and convex meshes.</summary>
        private static bool ClosestPointWorks(Collider collider) =>
            collider is BoxCollider || collider is SphereCollider || collider is CapsuleCollider
            || (collider is MeshCollider mesh && mesh.convex);

        /// <summary>
        /// A convex collider. A ray along the bar that hits it means the bar crosses its surface
        /// (a pole between the bar's ends): that point, distance 0. Otherwise the bar point nearest
        /// the collider, found over its <c>ClosestPoint</c> (<see cref="ChainsawRules.ConvexBarGap{TShape}"/>:
        /// exact to a millimetre at any angle to the face); a bar point the collider hands back
        /// unchanged lies inside it, and then the point is where the bar enters
        /// (<see cref="TryEntryPoint"/>).
        /// </summary>
        private static bool TryConvexSurfacePoint(
            Collider collider, Vector3 a, Vector3 b, out Vector3 point, out Vector3 normal, out float distance)
        {
            if (TryRayOnto(collider, a, b, out point, out normal))
            {
                distance = 0f;
                return true;
            }

            var shape = new ColliderShape { Collider = collider };
            ChainsawConvexGap nearest = ChainsawRules.ConvexBarGap(ref shape, a.x, a.y, a.z, b.x, b.y, b.z);
            float gap = nearest.Gap;
            if (!(gap < float.PositiveInfinity))
            {
                point = Vector3.zero;
                normal = Vector3.up;
                distance = float.PositiveInfinity;
                return false;
            }

            Vector3 barPoint = new Vector3(nearest.BarX, nearest.BarY, nearest.BarZ);
            Vector3 surfacePoint = new Vector3(nearest.SurfaceX, nearest.SurfaceY, nearest.SurfaceZ);
            if (gap <= WorldSurfaceEpsilon)
                return TryEntryPoint(collider, a, b, barPoint, out point, out normal, out distance);

            // A ray from the bar onto that point reads the face's own normal; the direction to the
            // bar stands in when it misses.
            Vector3 facing = (barPoint - surfacePoint) / gap;
            distance = gap;
            if (collider.Raycast(new Ray(barPoint, -facing), out RaycastHit hit, gap + WorldProbeMarginMetres))
            {
                point = hit.point;
                normal = FacingBar(hit.normal, facing);
                return true;
            }

            point = surfacePoint;
            normal = facing;
            return true;
        }

        /// <summary>A collider's <c>ClosestPoint</c> as an <see cref="IChainsawConvexShape"/>; a
        /// struct, so <see cref="ChainsawRules.ConvexBarGap{TShape}"/> and
        /// <see cref="ChainsawRules.ConvexBarFirstTouch{TShape}"/> neither box nor allocate.</summary>
        private struct ColliderShape : IChainsawConvexShape
        {
            public Collider Collider;

            public void ClosestPoint(float x, float y, float z, out float cx, out float cy, out float cz)
            {
                Vector3 p = Collider.ClosestPoint(new Vector3(x, y, z));
                cx = p.x;
                cy = p.y;
                cz = p.z;
            }
        }

        /// <summary>An axis-aligned bounds' <c>ClosestPoint</c> as an
        /// <see cref="IChainsawConvexShape"/> (#675 W8-C1, <see cref="TryFirstTouch"/>): a player's
        /// body or a concave creature mesh, as <see cref="ClosestPointOnCandidate"/> reads them.</summary>
        private struct BoundsShape : IChainsawConvexShape
        {
            public Bounds Bounds;

            public void ClosestPoint(float x, float y, float z, out float cx, out float cy, out float cz)
            {
                Vector3 p = Bounds.ClosestPoint(new Vector3(x, y, z));
                cx = p.x;
                cy = p.y;
                cz = p.z;
            }
        }

        /// <summary>The bar runs into <paramref name="collider"/> at <paramref name="inside"/>: the
        /// surface point where it enters, read by a ray from whichever end of the bar is outside
        /// (a ray that starts inside a convex collider does not hit it). With both ends inside, a
        /// ray from beyond the collider's bounds back toward the bar reads the nearest face, its
        /// normal facing out.</summary>
        private static bool TryEntryPoint(
            Collider collider, Vector3 a, Vector3 b, Vector3 inside, out Vector3 point, out Vector3 normal, out float distance)
        {
            distance = 0f;
            if (TryRayOnto(collider, a, inside, out point, out normal) || TryRayOnto(collider, b, inside, out point, out normal))
                return true;

            Bounds bounds = collider.bounds;
            Vector3 outward = inside - bounds.center;
            outward = outward.sqrMagnitude > 1e-8f ? outward.normalized : Vector3.up;
            float reach = bounds.extents.magnitude * 2f + 1f;
            if (collider.Raycast(new Ray(inside + outward * reach, -outward), out RaycastHit hit, reach))
            {
                point = hit.point;
                normal = FacingBar(hit.normal, outward);
                return true;
            }

            point = inside;
            normal = outward;
            return false;
        }

        /// <summary>A ray from <paramref name="from"/> toward <paramref name="to"/>, as far as
        /// <paramref name="to"/>, against <paramref name="collider"/> alone.</summary>
        private static bool TryRayOnto(Collider collider, Vector3 from, Vector3 to, out Vector3 point, out Vector3 normal)
        {
            Vector3 delta = to - from;
            float length = delta.magnitude;
            if (length > WorldSurfaceEpsilon
                && collider.Raycast(new Ray(from, delta / length), out RaycastHit hit, length))
            {
                point = hit.point;
                normal = FacingBar(hit.normal, -delta / length);
                return true;
            }

            point = to;
            normal = Vector3.up;
            return false;
        }

        /// <summary>
        /// A collider <c>ClosestPoint</c> cannot read (a concave mesh, terrain): one ray along the
        /// bar (it may run into a face) and eight around it at the base, the middle and the end,
        /// out to <paramref name="probeReach"/>. A ray hits a front face only, so each normal faces
        /// the bar; the hit nearest the bar wins.
        /// </summary>
        private static bool TryProbeSurfacePoint(
            Collider collider, Vector3 a, Vector3 b, float probeReach, out Vector3 point, out Vector3 normal, out float distance)
        {
            point = Vector3.zero;
            normal = Vector3.up;
            distance = float.PositiveInfinity;
            bool found = false;

            Vector3 axis = b - a;
            float length = axis.magnitude;
            Vector3 along = length > WorldSurfaceEpsilon ? axis / length : Vector3.forward;
            if (length > WorldSurfaceEpsilon && collider.Raycast(new Ray(a, along), out RaycastHit hit, length + probeReach))
                KeepNearest(hit, a, b, ref found, ref point, ref normal, ref distance);

            Vector3 side = Vector3.Cross(along, Mathf.Abs(along.y) < 0.99f ? Vector3.up : Vector3.right).normalized;
            Vector3 up = Vector3.Cross(along, side);
            float reach = probeReach + WorldProbeMarginMetres;
            for (int sample = 0; sample <= 2; sample++)
            {
                Vector3 origin = a + axis * (sample * 0.5f);
                for (int k = 0; k < RadialProbes.Length; k++)
                {
                    Vector3 direction = side * RadialProbes[k].x + up * RadialProbes[k].y;
                    if (collider.Raycast(new Ray(origin, direction), out hit, reach))
                        KeepNearest(hit, a, b, ref found, ref point, ref normal, ref distance);
                }
            }

            return found;
        }

        private static void KeepNearest(
            RaycastHit hit, Vector3 a, Vector3 b, ref bool found, ref Vector3 point, ref Vector3 normal, ref float distance)
        {
            float d = (ClosestPointOnSegment(a, b, hit.point) - hit.point).magnitude;
            if (found && !(d < distance))
                return;

            found = true;
            point = hit.point;
            normal = hit.normal;
            distance = d;
        }

        /// <summary><paramref name="normal"/> when it faces <paramref name="towardBar"/>, else that
        /// direction itself.</summary>
        private static Vector3 FacingBar(Vector3 normal, Vector3 towardBar) =>
            Vector3.Dot(normal, towardBar) > 0f ? normal : towardBar;

        /// <summary>
        /// The evaluation's cut axis (#675 W8-C1, #765), resolved once and shared by the damage
        /// capsule and the world contact probe. The holder's eye and view are their gameplay
        /// camera's, else their body's. For a remote holder whose owner pose is accepted they are the
        /// camera their client sent with it while <see cref="JudgeOwnerEye"/> accepts it
        /// (<see cref="CutAxis.OwnerEye"/>, W10-4); otherwise the host's copy: vanilla's synced
        /// look, whole degrees, about 0.1 s behind. The source is
        /// <see cref="ChainsawCutAxisRules.SelectCutAxisSource"/>'s:
        /// <list type="bullet">
        /// <item><see cref="ChainsawCutAxisSource.FirstPerson"/>: the host's own holder
        /// (<paramref name="holderIsLocal"/>, the frame's local-holder lookup) with a verified
        /// first-person prop cuts along the bar they see
        /// (<see cref="WeaponFirstPersonAnimation.TryGetFirstPersonChainsawBar"/>, which answers
        /// only for the local player's own hold); the world model then sits at vanilla's
        /// first-person item holder, down and to the left of the viewmodel. Only a local holder
        /// asks, so a remote holder never cuts along the host's own prop.</item>
        /// <item><see cref="ChainsawCutAxisSource.OwnerPose"/>: a remote holder's own first-person
        /// bar, as their client last sent it (<see cref="ServerOnBarPose"/>), while
        /// <see cref="JudgeOwnerBarPose"/> accepts it. A local holder never uses one.</item>
        /// <item><see cref="ChainsawCutAxisSource.World"/>: the world model's <c>BarBase</c> to
        /// <c>BarTip</c> as the host sees it (<see cref="TryResolveWorldBar"/>): a remote holder's
        /// saw in their third-person hands.</item>
        /// <item><see cref="ChainsawCutAxisSource.Eye"/>: no bar resolved (or it was degenerate):
        /// the visible FP bar's world length seated along the view where the first-person rev
        /// pose holds it (<see cref="ChainsawRules.ResolveEyeFallbackBar"/>), logged once per
        /// holder (<see cref="NoteEyeFallback"/>).</item>
        /// </list>
        /// Every segment runs from the bar's base to <paramref name="tipPad"/> past its tip
        /// (<see cref="ChainsawRules.TryResolveBarCutCapsule"/>), whatever the view. While the world
        /// bar is missing its hierarchy walk runs at most once per <paramref name="interval"/>.
        /// </summary>
        private void ResolveCutAxis(
            PlayerControllerB holder, bool holderIsLocal, float tipPad, float interval, float now, out CutAxis axis)
        {
            Camera camera = holder.gameplayCamera;
            bool bodyView = camera == null;
            Transform view = bodyView ? holder.transform : camera.transform;
            Vector3 eye = view.position;
            Vector3 forward = view.forward;

            Vector3 start = eye;
            Vector3 end = eye;
            bool fpBar = holderIsLocal
                && WeaponFirstPersonAnimation.TryGetFirstPersonChainsawBar(_weapon, out Vector3 fpBase, out Vector3 fpTip)
                && TryBarCutCapsule(fpBase, fpTip, tipPad, out start, out end);
            bool ownerPose = !holderIsLocal
                && JudgeOwnerBarPose(holder, !bodyView, eye, now) == ChainsawBarPoseVerdict.Accepted
                && TryBarCutCapsule(_barPoseBase, _barPoseTip, tipPad, out start, out end);
            bool worldBarFound = false;
            bool worldBar = false;
            if (!fpBar && !ownerPose)
            {
                // While the bar is missing, the hierarchy walk runs at most once per cut interval,
                // not on every probe (#765 W10-4).
                bool search = now >= _nextWorldBarSearchAt;
                worldBarFound = TryResolveWorldBar(search, out Vector3 worldBase, out Vector3 worldTip);
                if (search && !worldBarFound)
                    _nextWorldBarSearchAt = now + Mathf.Max(interval, ChainsawRules.MinTickIntervalSeconds);
                worldBar = worldBarFound
                    && TryBarCutCapsule(worldBase, worldTip, tipPad, out start, out end)
                    && ChainsawCutAxisRules.IsWorldBarUsableForCut(
                        eye.x, eye.y, eye.z, forward.x, forward.y, forward.z,
                        start.x, start.y, start.z, end.x, end.y, end.z);
            }

            ChainsawCutAxisSource source = ChainsawCutAxisRules.SelectCutAxisSource(holderIsLocal, fpBar, ownerPose, worldBar);
            // The sent camera decides the ahead-of-eye and occlusion tests only with the accepted
            // owner bar; refused, the host's copy stays, still with that bar (#765 W10-4). Only an
            // owner-pose cut judges the sent eye; every other source keeps the host's camera.
            ChainsawBarPoseEyeVerdict eyeVerdict = source == ChainsawCutAxisSource.OwnerPose
                ? JudgeOwnerEye(holder, !bodyView, eye, forward, now)
                : ChainsawBarPoseEyeVerdict.BarRefused;
            bool ownerEye = ChainsawCutAxisRules.UsesOwnerEye(source, eyeVerdict);
            if (source == ChainsawCutAxisSource.Eye)
            {
                // A non-finite eye or a zero view leaves both ends at the eye.
                ChainsawRules.ResolveEyeFallbackBar(
                    eye.x, eye.y, eye.z, forward.x, forward.y, forward.z, tipPad,
                    out float sx, out float sy, out float sz, out float ex, out float ey, out float ez);
                start = new Vector3(sx, sy, sz);
                end = new Vector3(ex, ey, ez);
                NoteEyeFallback(holder, holderIsLocal, worldBarFound, now);
            }
            else
            {
                _eyeFallbackLoggedFor = null;
            }

            axis = new CutAxis
            {
                Source = source,
                BodyView = bodyView,
                OwnerEye = ownerEye,
                Eye = ownerEye ? _barPoseEye : eye,
                Forward = ownerEye ? _barPoseForward.normalized : forward,
                Start = start,
                End = end,
            };
        }

        /// <summary><see cref="ChainsawRules.TryResolveBarCutCapsule"/> on Unity vectors.</summary>
        private static bool TryBarCutCapsule(Vector3 barBase, Vector3 barTip, float tipPad, out Vector3 start, out Vector3 end)
        {
            bool ok = ChainsawRules.TryResolveBarCutCapsule(
                barBase.x, barBase.y, barBase.z, barTip.x, barTip.y, barTip.z, tipPad,
                out float sx, out float sy, out float sz, out float ex, out float ey, out float ez);
            start = new Vector3(sx, sy, sz);
            end = new Vector3(ex, ey, ez);
            return ok;
        }

        /// <summary>
        /// Server: the remote holder's stored bar pose, judged for this evaluation (#765,
        /// <see cref="ChainsawCutAxisRules.JudgeBarPose"/>): it must be theirs (the sender's
        /// <c>actualClientId</c>), fresh, finite, the visible FP bar's world length, and its base
        /// near <paramref name="eye"/>, the host's copy of their gameplay camera. With no camera
        /// (<paramref name="hasEye"/> false) a pose that passes the other gates is refused as
        /// FarFromEye. A refusal other than Missing or Stale logs (<see cref="NoteBarPoseRejection"/>).
        /// </summary>
        private ChainsawBarPoseVerdict JudgeOwnerBarPose(PlayerControllerB holder, bool hasEye, Vector3 eye, float now)
        {
            Vector3 measured = hasEye ? eye : _barPoseBase;
            ChainsawBarPoseVerdict verdict = ChainsawCutAxisRules.JudgeBarPose(
                _hasBarPose, _barPoseSender == holder.actualClientId, now - _barPoseReceivedAt,
                _barPoseBase.x, _barPoseBase.y, _barPoseBase.z, _barPoseTip.x, _barPoseTip.y, _barPoseTip.z,
                measured.x, measured.y, measured.z);
            if (!hasEye && verdict == ChainsawBarPoseVerdict.Accepted)
                verdict = ChainsawBarPoseVerdict.FarFromEye;
            if (verdict != ChainsawBarPoseVerdict.Accepted && verdict != ChainsawBarPoseVerdict.Missing
                && verdict != ChainsawBarPoseVerdict.Stale)
                NoteBarPoseRejection(holder, verdict, now, hasEye, eye);
            return verdict;
        }

        /// <summary>One Warning per holder per verdict per <see cref="BarPoseRejectionLogSeconds"/>
        /// (#765): the holder's slot, the verdict, the pose's bar length and its base's distance
        /// from the holder's camera (NaN with no camera). The line is composed only when written.</summary>
        private void NoteBarPoseRejection(
            PlayerControllerB holder, ChainsawBarPoseVerdict verdict, float now, bool hasEye, Vector3 eye)
        {
            ulong holderId = holder.playerClientId;
            if (holderId != _barPoseLogHolder)
            {
                _barPoseLogHolder = holderId;
                Array.Clear(_barPoseLogAt, 0, _barPoseLogAt.Length);
            }

            int slot = (int)verdict;
            if ((uint)slot >= (uint)_barPoseLogAt.Length || now < _barPoseLogAt[slot])
                return;
            _barPoseLogAt[slot] = now + BarPoseRejectionLogSeconds;

            CultureInfo invariant = CultureInfo.InvariantCulture;
            float length = Vector3.Distance(_barPoseBase, _barPoseTip);
            float eyeDistance = hasEye ? Vector3.Distance(_barPoseBase, eye) : float.NaN;
            Plugin.Log?.LogWarning(
                $"[Y4NGZChainsaw] owner bar pose rejected holder={holderId.ToString(invariant)} " +
                $"reason={ChainsawCutAxisRules.BarPoseVerdictLogName(verdict)} " +
                $"length={length.ToString("F3", invariant)} eye={eyeDistance.ToString("F3", invariant)}");
        }

        /// <summary>
        /// Server: the camera the remote holder's client sent with its accepted bar pose (#765 W10-4,
        /// <see cref="ChainsawCutAxisRules.JudgeBarPoseEye"/>), judged against
        /// <paramref name="hostEye"/> and <paramref name="hostForward"/>, the host's copy of their
        /// gameplay camera (<paramref name="hasHostEye"/> false with none), with the line of sight
        /// <see cref="ServerOnBarPose"/> cast. Called only for an accepted owner pose. A refusal other
        /// than BarRefused or NoHostEye logs (<see cref="NoteBarPoseEyeRejection"/>).
        /// </summary>
        private ChainsawBarPoseEyeVerdict JudgeOwnerEye(
            PlayerControllerB holder, bool hasHostEye, Vector3 hostEye, Vector3 hostForward, float now)
        {
            ChainsawBarPoseEyeVerdict verdict = ChainsawCutAxisRules.JudgeBarPoseEye(
                ChainsawBarPoseVerdict.Accepted, hasHostEye, _barPoseEyeVisible,
                _barPoseEye.x, _barPoseEye.y, _barPoseEye.z, _barPoseForward.x, _barPoseForward.y, _barPoseForward.z,
                hostEye.x, hostEye.y, hostEye.z, hostForward.x, hostForward.y, hostForward.z,
                _barPoseBase.x, _barPoseBase.y, _barPoseBase.z);
            if (verdict != ChainsawBarPoseEyeVerdict.Accepted && verdict != ChainsawBarPoseEyeVerdict.BarRefused
                && verdict != ChainsawBarPoseEyeVerdict.NoHostEye)
                NoteBarPoseEyeRejection(holder, verdict, now, hostEye, hostForward);
            return verdict;
        }

        /// <summary>One Warning per holder per eye verdict per <see cref="BarPoseRejectionLogSeconds"/>
        /// (#765 W10-4): the holder's slot, the verdict, the sent eye's distance from the host's copy
        /// of the camera, the bar base's distance from the sent eye and the cosine between the two
        /// forwards. The line is composed only when written.</summary>
        private void NoteBarPoseEyeRejection(
            PlayerControllerB holder, ChainsawBarPoseEyeVerdict verdict, float now, Vector3 hostEye, Vector3 hostForward)
        {
            ulong holderId = holder.playerClientId;
            if (holderId != _barPoseEyeLogHolder)
            {
                _barPoseEyeLogHolder = holderId;
                Array.Clear(_barPoseEyeLogAt, 0, _barPoseEyeLogAt.Length);
            }

            int slot = (int)verdict;
            if ((uint)slot >= (uint)_barPoseEyeLogAt.Length || now < _barPoseEyeLogAt[slot])
                return;
            _barPoseEyeLogAt[slot] = now + BarPoseRejectionLogSeconds;

            CultureInfo invariant = CultureInfo.InvariantCulture;
            float eyeDistance = Vector3.Distance(_barPoseEye, hostEye);
            float barDistance = Vector3.Distance(_barPoseBase, _barPoseEye);
            float dot = Vector3.Dot(_barPoseForward.normalized, hostForward.normalized);
            Plugin.Log?.LogWarning(
                $"[Y4NGZChainsaw] owner eye rejected holder={holderId.ToString(invariant)} " +
                $"reason={ChainsawCutAxisRules.BarPoseEyeVerdictLogName(verdict)} " +
                $"eye={eyeDistance.ToString("F3", invariant)} bar={barDistance.ToString("F3", invariant)} " +
                $"dot={dot.ToString("F3", invariant)}");
        }

        /// <summary>
        /// One Warning per holder when the cut falls back to the eye capsule (#675 W8-C1): the
        /// holder's player slot and what was missing (a local holder's first-person prop, the world
        /// model's bar, or a world bar with no length). Written again for another holder, or for
        /// the same one once a bar has resolved in between (<see cref="ResolveCutAxis"/> clears
        /// <see cref="_eyeFallbackLoggedFor"/>), but for one holder at most once per
        /// <see cref="BarPoseRejectionLogSeconds"/>, so a bar that flickers at the probe rate cannot
        /// flood the log (#765 W10-4); a fallback that persists past that is written then.
        /// </summary>
        private void NoteEyeFallback(PlayerControllerB holder, bool holderIsLocal, bool worldBarFound, float now)
        {
            if (_eyeFallbackLoggedFor == holder)
                return;
            if (_eyeFallbackLogHolder == holder && now < _eyeFallbackNextLogAt)
                return;

            _eyeFallbackLoggedFor = holder;
            _eyeFallbackLogHolder = holder;
            _eyeFallbackNextLogAt = now + BarPoseRejectionLogSeconds;
            string reason = holderIsLocal
                ? (worldBarFound ? "fp-missing,world-bar-degenerate" : "fp-missing,world-bar-missing")
                : (worldBarFound ? "world-bar-degenerate" : "world-bar-missing");
            Plugin.Log?.LogWarning(
                $"[Y4NGZChainsaw] cut axis fallback=eye holder={holder.playerClientId.ToString(CultureInfo.InvariantCulture)} " +
                $"reason={reason}");
        }

        /// <summary>Depth of <paramref name="point"/> along the axis's view from its eye
        /// (<see cref="ChainsawContactRules.DepthAlongView"/>), for the logs.</summary>
        private static float DepthAlongView(in CutAxis axis, Vector3 point) =>
            ChainsawContactRules.DepthAlongView(
                axis.Eye.x, axis.Eye.y, axis.Eye.z, axis.Forward.x, axis.Forward.y, axis.Forward.z, point.x, point.y, point.z);

        /// <summary>The holder's view rotation for the world contact's strike (#722): this peer's
        /// copy of the gameplay camera's, else the body's; never the camera a client sent (#765 W10-4).</summary>
        private static Quaternion HolderViewRotation(PlayerControllerB holder)
        {
            Camera camera = holder.gameplayCamera;
            return camera != null ? camera.transform.rotation : holder.transform.rotation;
        }

        /// <summary>
        /// The world model's <c>BarBase</c> and <c>BarTip</c> in world space, as this peer sees
        /// them. Both are found once and, when <paramref name="search"/>, looked for again while
        /// missing, since the world model mounts after spawn (a re-mounted model's destroyed ones
        /// read as missing). False while either is missing (no bundle).
        /// </summary>
        private bool TryResolveWorldBar(bool search, out Vector3 barBase, out Vector3 barTip)
        {
            if (search && _weapon != null)
            {
                if (_barBase == null)
                    _barBase = WeaponPropAnimation.FindDescendantByExactName(_weapon.transform, BarBaseName);
                if (_barTip == null)
                    _barTip = WeaponPropAnimation.FindDescendantByExactName(_weapon.transform, BarTipName);
            }

            if (_barBase == null || _barTip == null)
            {
                barBase = Vector3.zero;
                barTip = Vector3.zero;
                return false;
            }

            barBase = _barBase.position;
            barTip = _barTip.position;
            return true;
        }

        /// <summary>
        /// The world contact probe's segment (#531 P5) on the tick's cut axis (#675 W8-C1): its
        /// start pulled back along the axis toward the holder's eye plane
        /// (<see cref="ChainsawRules.PullBackToEyePlane"/>, at most
        /// <see cref="ChainsawRules.WorldProbeBackMaxMetres"/>), so the probe rays start in front of
        /// a wall face even when the bar's base is already through it; its end the cut's end, the
        /// padded tip (#765). The eye fallback's seated bar is pulled back like any other; a body
        /// view (no camera) is not pulled back.
        /// </summary>
        private static void ResolveWorldProbeSegment(in CutAxis axis, out Vector3 start, out Vector3 end)
        {
            start = axis.Start;
            end = axis.End;
            Vector3 bar = end - start;
            float length = bar.magnitude;
            if (axis.BodyView || !(length > WorldSurfaceEpsilon))
                return;

            Vector3 direction = bar / length;
            Vector3 eye = axis.Eye;
            float back = ChainsawRules.PullBackToEyePlane(
                start.x, start.y, start.z,
                direction.x, direction.y, direction.z,
                eye.x, eye.y, eye.z,
                ChainsawRules.WorldProbeBackMaxMetres);
            start -= direction * back;
        }

        /// <summary>
        /// The bar this peer sees, for the blood point and the spray (#675 S2): the first-person
        /// prop's bar for the local holder with a verified prop
        /// (<see cref="WeaponFirstPersonAnimation.TryGetFirstPersonChainsawBar"/>), otherwise the
        /// world model's <c>BarBase</c> to <c>BarTip</c> (<see cref="TryResolveWorldBar"/>). False with
        /// no holder or without both world bar children; the caller then uses the contact itself.
        /// <paramref name="search"/> lets a missing world bar be looked for again (a contact tick
        /// may); the spray's per-frame pose passes false, so a model without bar children costs no
        /// hierarchy walk per frame.
        /// </summary>
        private bool TryResolveVisibleBar(bool search, out Vector3 barBase, out Vector3 barTip)
        {
            barBase = Vector3.zero;
            barTip = Vector3.zero;
            Y4NGZWeaponBase weapon = _weapon;
            PlayerControllerB holder = weapon != null ? weapon.playerHeldBy : null;
            if (holder == null)
                return false;

            if (holder == LocalPlayerLookup.Resolve()
                && WeaponFirstPersonAnimation.TryGetFirstPersonChainsawBar(weapon, out barBase, out barTip))
                return true;

            return TryResolveWorldBar(search, out barBase, out barTip);
        }

        /// <summary>The world model's root, the transform that holds <c>BarBase</c> (#675 S2: the
        /// bloody-bar decal's frame), or null while the model is not mounted. A missing
        /// <c>BarBase</c> is looked for again only when <paramref name="search"/>, since the walk
        /// is a hierarchy search; a re-mounted model's destroyed one reads as missing.</summary>
        private Transform ResolveWorldModelRoot(bool search)
        {
            if (_barBase == null && search && _weapon != null)
                _barBase = WeaponPropAnimation.FindDescendantByExactName(_weapon.transform, BarBaseName);
            return _barBase != null ? _barBase.parent : null;
        }

        /// <summary>Forgets creatures, players and other hittables whose contact has ended (a
        /// contact that would read as new again), and destroyed creatures (#765).</summary>
        private void PruneContacts(float now, float interval)
        {
            if (_contactTimes.Count > 0)
            {
                ContactPruneScratch.Clear();
                foreach (KeyValuePair<EnemyAI, float> entry in _contactTimes)
                {
                    if (entry.Key == null || ChainsawRules.IsFirstContact(true, entry.Value, now, interval))
                        ContactPruneScratch.Add(entry.Key);
                }

                for (int i = 0; i < ContactPruneScratch.Count; i++)
                    _contactTimes.Remove(ContactPruneScratch[i]);
                ContactPruneScratch.Clear();
            }

            if (_playerContactTimes.Count > 0)
            {
                PlayerPruneScratch.Clear();
                foreach (KeyValuePair<ulong, float> entry in _playerContactTimes)
                {
                    if (ChainsawRules.IsFirstContact(true, entry.Value, now, interval))
                        PlayerPruneScratch.Add(entry.Key);
                }

                for (int i = 0; i < PlayerPruneScratch.Count; i++)
                    _playerContactTimes.Remove(PlayerPruneScratch[i]);
                PlayerPruneScratch.Clear();
            }

            if (_hittableContactTimes.Count > 0)
            {
                HittablePruneScratch.Clear();
                foreach (KeyValuePair<int, float> entry in _hittableContactTimes)
                {
                    if (ChainsawRules.IsFirstContact(true, entry.Value, now, interval))
                        HittablePruneScratch.Add(entry.Key);
                }

                for (int i = 0; i < HittablePruneScratch.Count; i++)
                    _hittableContactTimes.Remove(HittablePruneScratch[i]);
                HittablePruneScratch.Clear();
            }
        }

        /// <summary><see cref="ChainsawRules.ClosestPointOnSegment"/> on Unity vectors.</summary>
        private static Vector3 ClosestPointOnSegment(Vector3 a, Vector3 b, Vector3 point)
        {
            ChainsawRules.ClosestPointOnSegment(
                a.x, a.y, a.z, b.x, b.y, b.z, point.x, point.y, point.z, out float x, out float y, out float z, out _);
            return new Vector3(x, y, z);
        }

        private static int EnemiesLayerMask()
        {
            if (_enemiesLayerMask == 0)
            {
                _enemiesLayerMask = LayerMask.GetMask("Enemies", "EnemiesNotRendered");
                if (_enemiesLayerMask == 0)
                    _enemiesLayerMask = (1 << 19) | (1 << 23);
            }
            return _enemiesLayerMask;
        }

        /// <summary>The MapHazards layer (turrets, mines, spike traps) for the cut's other
        /// hittables (#765), looked up once; layer 21 when the game has no such name.</summary>
        private static int MapHazardsLayerMask()
        {
            if (_mapHazardsLayerMask == 0)
            {
                _mapHazardsLayerMask = LayerMask.GetMask("MapHazards");
                if (_mapHazardsLayerMask == 0)
                    _mapHazardsLayerMask = 1 << 21;
            }
            return _mapHazardsLayerMask;
        }

        /// <summary>
        /// The world contact's layer mask (#531 P5), shared with the first-person wall lift
        /// (<see cref="WeaponFirstPersonAnimation"/>): vanilla's
        /// <c>collidersAndRoomMaskAndDefault</c> plus the Room and Colliders layers
        /// (<see cref="ChainsawRules.WorldContactLayerMask"/>), the layer ids looked up once.
        /// </summary>
        internal static int WorldContactLayerMask(StartOfRound round)
        {
            if (!_contactLayersResolved)
            {
                _roomLayer = LayerMask.NameToLayer("Room");
                _collidersLayer = LayerMask.NameToLayer("Colliders");
                _contactLayersResolved = true;
            }

            int vanillaMask = round != null ? round.collidersAndRoomMaskAndDefault : 0;
            return ChainsawRules.WorldContactLayerMask(vanillaMask, _roomLayer, _collidersLayer);
        }

        // -----------------------------------------------------------------------------------------
        // HUD
        // -----------------------------------------------------------------------------------------

        /// <summary>The meter, the pull's progress or the start pulls (n of N) while the local
        /// player holds this saw equipped; false otherwise, so the HUD shows nothing for a saw
        /// someone else holds. A client holder whose pull request is still unacked while a failure
        /// is possible does not know the pull's outcome yet, so its HUD does not show the
        /// predicted count (<see cref="ChainsawRules.ResolveHud"/>).</summary>
        public bool TryGetHudReadout(out ChainsawHudReadout readout)
        {
            Y4NGZWeaponBase weapon = _weapon;
            PlayerControllerB holder = weapon != null ? weapon.playerHeldBy : null;
            if (holder == null || holder != LocalPlayerLookup.Resolve() || !weapon.isHeld || weapon.isPocketed
                || holder.isPlayerDead)
            {
                readout = default;
                return false;
            }

            NetworkManager manager = NetworkManager.Singleton;
            bool isServer = manager != null && manager.IsServer;
            bool outcomeUnknown = !isServer && _state.FailPossible
                && !ChainsawRules.OwnerAcceptsServer(_localSeq, _state.AckSeq, Time.time - _predictedAt);
            readout = ChainsawRules.ResolveHud(_state, pullOutcomeKnown: !outcomeUnknown);
            return true;
        }

        // -----------------------------------------------------------------------------------------
        // Plumbing
        // -----------------------------------------------------------------------------------------

        private bool HolderValid(PlayerControllerB holder) => Y4NGZWeaponBase.IsValidHolder(_weapon, holder);

        private bool IsLocalHolder()
        {
            PlayerControllerB holder = _weapon != null ? _weapon.playerHeldBy : null;
            PlayerControllerB local = LocalPlayerLookup.Resolve();
            return holder != null && local != null && holder == local;
        }

        private bool IsServerAuthority() => Y4NGZWeaponBase.IsServerAuthority(_weapon);
    }
}
