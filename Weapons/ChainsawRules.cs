using System;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>The server's answer to one chainsaw request from a client (#531).</summary>
    internal enum ChainsawVerdict : byte
    {
        /// <summary>The request changed the state.</summary>
        Accepted,
        /// <summary>The sender does not hold this chainsaw. Dropped without an ack, so nobody
        /// but the holder can move the holder's acknowledged sequence.</summary>
        NotHolder,
        /// <summary>The sender holds it but cannot use it now (dead, pocketed, not the item in
        /// hand). Acked, so the holder drops its prediction on the next snapshot.</summary>
        HolderInvalid,
        /// <summary>A pull is running: revving and a second pull wait for it to end.</summary>
        Pulling,
        /// <summary>A rev request on a saw that is not started (stalled, fresh, or still short of
        /// <see cref="ChainsawState.PullsToStart"/> pulls), or with an empty meter.</summary>
        Stalled,
        /// <summary>The request asked for the state the saw already has.</summary>
        NoChange,
        /// <summary>A pull request on a started saw whose meter is full: nothing to start and
        /// nothing to top up. Acked; the state does not change.</summary>
        Running,
    }

    /// <summary>The transitions one call made (#531). Presentation edge-detects from frame to
    /// frame; these drive server broadcasts and logs.</summary>
    [Flags]
    internal enum ChainsawEvents : byte
    {
        None = 0,
        RevStarted = 1,
        RevStopped = 2,
        /// <summary>The meter ran out while revving (always together with <see cref="RevStopped"/>).</summary>
        Stalled = 4,
        PullStarted = 8,
        /// <summary>A pull ran its full duration and caught: one more start pull counted, or on a
        /// started saw the meter topped up (<see cref="ChainsawRules.PullTopUpSeconds"/>).</summary>
        PullSucceeded = 16,
        /// <summary>A pull ran its full duration but the server's roll failed it: nothing counted.</summary>
        PullFailed = 32,
        /// <summary>A pull was cut short: nothing counted.</summary>
        PullInterrupted = 64,
        /// <summary>The pull that brought the start pulls to <see cref="ChainsawState.PullsToStart"/>
        /// landed: the meter is full and the saw can rev (always with <see cref="PullSucceeded"/>).</summary>
        EngineStarted = 128,
    }

    /// <summary>Why the server stops a chainsaw outside a request (#531). Every reason stops a rev
    /// and interrupts a pull (<see cref="ChainsawRules.Cancel"/>); the reasons
    /// <see cref="ChainsawRules.ResetsStart"/> names also leave the saw unstarted, and those
    /// <see cref="ChainsawRules.ResetsPullCount"/> names drop a pull count short of the start but
    /// keep a started saw's start and meter (#765 W10-5).</summary>
    internal enum ChainsawCancelReason : byte
    {
        Drop,
        Pocket,
        Unequip,
        Death,
        RoundReset,
        ShipLeave,
        Despawn,
        HolderInvalid,
        Disconnect,
    }

    /// <summary>How one peer treats one chainsaw's state (#531).</summary>
    internal enum ChainsawRole : byte
    {
        /// <summary>The server, including a host that holds the saw: owns every transition.</summary>
        Server,
        /// <summary>The holder's own client: predicts its own inputs, reconciles on snapshots.</summary>
        OwnerPredict,
        /// <summary>Anyone else: applies snapshots and extrapolates continuous values only.</summary>
        Remote,
    }

    /// <summary>Which engine loop the state calls for (#531). The presentation's audio mix
    /// (<see cref="ChainsawAudioRules"/>, #675) crossfades toward it and plays each change between
    /// these as a cue (<see cref="ChainsawAudioRules.ResolveEngineCue"/>).</summary>
    internal enum ChainsawEngineSound : byte
    {
        Off,
        Idle,
        Running,
    }

    /// <summary>What the ammo HUD shows for a chainsaw (#531).</summary>
    internal enum ChainsawHudState : byte
    {
        /// <summary>Started with meter left: the fill is the meter (as a top-up pull lands, the
        /// meter it brings).</summary>
        Running,
        /// <summary>Unstarted with no start pull landed yet (stalled or fresh): it needs every pull.</summary>
        Empty,
        /// <summary>A pull is running: the fill is the pull's progress.</summary>
        Pulling,
        /// <summary>Unstarted, not pulling, some start pulls landed: the fill is the pulls so far
        /// over <see cref="ChainsawState.PullsToStart"/>.</summary>
        Starting,
    }

    /// <summary>The server's judgement on one collider in the damage capsule (#531).</summary>
    internal enum ChainsawTargetVerdict : byte
    {
        Accept,
        /// <summary>The collider resolves to no enemy or player.</summary>
        NoTarget,
        /// <summary>The player holding the saw: never hit by their own chainsaw.</summary>
        Holder,
        Dead,
        /// <summary>An enemy hitbox that only takes damage from the ground (not a body hit).</summary>
        GroundedOnlyHitbox,
        /// <summary>The same target was already hit by this tick (several colliders per target).</summary>
        AlreadyHit,
        /// <summary>Something solid lies between the bar and the target.</summary>
        Occluded,
        /// <summary>A player object no one is controlling.</summary>
        NotControlled,
        /// <summary>A player held in an enemy's kill or grab animation.</summary>
        InEnemyAnimation,
    }

    /// <summary>The state bools packed into the State message's flags byte (#531, #675).</summary>
    [Flags]
    internal enum ChainsawStateFlags : byte
    {
        None = 0,
        Revving = 1,
        Pulling = 2,
        PullWillFail = 4,
        FailPossible = 8,
        Bloody = 16,
    }

    /// <summary>
    /// One chainsaw's synchronised state (#531). The server's copy is authoritative and is sent
    /// whole in every State message; a peer's copy is that snapshot plus local extrapolation (and,
    /// on the holder's client, its own predicted inputs).
    /// <para>
    /// A saw is either started (<see cref="ChainsawRules.IsStarted"/>: the engine runs and the meter
    /// drains while revving) or unstarted (meter 0, nothing revs) until
    /// <see cref="PullsToStart"/> pulls have caught. On the server, unstarted means a meter of 0.
    /// A started saw keeps its start and its meter when dropped or pocketed, and a pull on it tops
    /// the meter up (#765 W10-5).
    /// </para>
    /// </summary>
    internal struct ChainsawState
    {
        /// <summary>Rev time left. Drains only while revving; filled when the last start pull lands,
        /// topped up by <see cref="ChainsawRules.PullTopUpSeconds"/> (capped at the budget) by each
        /// pull that catches on a started saw, kept through a drop or a pocket; 0 while unstarted.</summary>
        public float MeterSeconds;
        /// <summary>The full meter (the server's <c>Rev Budget Seconds</c>).</summary>
        public float BudgetSeconds;
        /// <summary>Seconds into the running pull.</summary>
        public float PullElapsed;
        /// <summary>The running (or last) pull's length (the server's <c>Pull Duration Seconds</c>).</summary>
        public float PullDuration;
        public bool Revving;
        public bool Pulling;
        /// <summary>The server rolled a failure for the running pull. Kept after the pull ends,
        /// so a peer that sees Pulling drop can tell a failed pull from a successful one.</summary>
        public bool PullWillFail;
        /// <summary>The server's <c>Pull Fail Chance</c> is above zero. The holder waits for the
        /// server's roll before choosing the pull sound only when this is set.</summary>
        public bool FailPossible;
        /// <summary>The server has cut a bleeding creature since equip. Cleared by every cancel;
        /// never predicted by the holder.</summary>
        public bool Bloody;
        /// <summary>+1 per accepted pull start (wraps). Presentation keys the pull sound and
        /// animation on it, so one pull plays once on every peer.</summary>
        public ushort PullSerial;
        /// <summary>The last request sequence the server processed from the current holder,
        /// accepted or rejected.</summary>
        public ushort AckSeq;
        /// <summary>Pulls that caught since the saw was last unstarted, at most
        /// <see cref="PullsToStart"/>. Server-owned: the holder never predicts it.</summary>
        public byte StartPulls;
        /// <summary>The server's <c>Pulls To Start</c>, stamped at creation, whenever a cancel
        /// clears the start and at every accepted start pull (never by a top-up pull), so every
        /// peer agrees on n/N.</summary>
        public byte PullsToStart;
    }

    /// <summary>The ammo HUD's chainsaw readout (#531).</summary>
    internal struct ChainsawHudReadout
    {
        public ChainsawHudState State;
        /// <summary>0..1: the meter while running, the pull's progress while pulling, the start
        /// pulls over <see cref="PullsToStart"/> while starting.</summary>
        public float Fill01;
        /// <summary>0..100. While running never 0 (a sliver of meter still revs).</summary>
        public int Percent;
        /// <summary>A top-up pull on a started saw: the meter's percent as Running shows it (1..100),
        /// which the hotbar keeps through the pull; 0 in every other state.</summary>
        public int MeterPercent;
        /// <summary>The start pulls the readout counts (the predicted one included).</summary>
        public int StartPulls;
        /// <summary>The pulls a start needs, at least 1.</summary>
        public int PullsToStart;
    }

    /// <summary>A held weapon that shows a chainsaw readout instead of magazine/reserve (#531).</summary>
    internal interface IChainsawHudSource
    {
        bool TryGetHudReadout(out ChainsawHudReadout readout);
    }

    /// <summary>The nearest world surface the bar touches so far in one damage tick (#531), built
    /// by <see cref="ChainsawRules.ConsiderWorldCandidate"/>. One pick is the tick's whole world
    /// contact, so a tick never has more than one.</summary>
    internal struct ChainsawWorldPick
    {
        /// <summary>The chosen candidate's index in the caller's query buffer, or -1 for none.</summary>
        public int Index;
        /// <summary>Metres from the chosen surface point to the bar (0 when the bar touches or
        /// enters it).</summary>
        public float Distance;
    }

    /// <summary>A convex shape for <see cref="ChainsawRules.ConvexBarGap{TShape}"/> (#531). Its
    /// closest-point query answers as <c>Collider.ClosestPoint</c> does: the point of the shape
    /// nearest the given point, or that point itself when it is on or inside the shape. Implemented
    /// by a struct, so the generic call neither boxes nor allocates.</summary>
    internal interface IChainsawConvexShape
    {
        void ClosestPoint(float x, float y, float z, out float cx, out float cy, out float cz);
    }

    /// <summary>The bar's nearest approach to a convex shape (#531,
    /// <see cref="ChainsawRules.ConvexBarGap{TShape}"/>): a bar point, the shape's point nearest
    /// it, and the gap between them (0 when the bar point is on or inside the shape; infinite when
    /// no query gave a finite gap).</summary>
    internal struct ChainsawConvexGap
    {
        public float BarX, BarY, BarZ;
        public float SurfaceX, SurfaceY, SurfaceZ;
        public float Gap;
        /// <summary>The bar point's place along the bar, 0 at its first end and 1 at its second.</summary>
        public float T;
    }


    /// <summary>The cadence of one saw's world-contact AI noise (#531), server only
    /// (<see cref="ChainsawRules.ShouldMakeWorldNoise"/>).</summary>
    internal struct ChainsawWorldNoise
    {
        /// <summary>A world contact has been made since the saw was created or reset.</summary>
        public bool Touching;
        public float LastContactAt;
        public float NextNoiseAt;
    }

    /// <summary>One saw's server damage gate (#765 W10-4, <see cref="ChainsawRules.TryBeginDamageTick"/>).
    /// Armed while the clock has reached <see cref="NextTickTime"/>; there is no flag.</summary>
    internal struct ChainsawDamageGate
    {
        /// <summary>The cadence floor: no damaging tick before it. A strike moves it one interval on;
        /// an evaluation that strikes nothing leaves it.</summary>
        public float NextTickTime;
        /// <summary>The arm-probe throttle: no evaluation before it
        /// (<see cref="ChainsawRules.DamageProbeIntervalSeconds"/> apart, phase kept).</summary>
        public float NextProbeTime;
    }

    /// <summary>One contact the server's events opened (#765 W11-A,
    /// <see cref="ChainsawRules.NoteContactRecord"/>): what every peer presents until the server
    /// publishes its release (<see cref="ChainsawContactWire.ReleaseEvent"/>). Slot
    /// <see cref="ChainsawRules.WorldContactRecord"/> is the world surface; the others are creatures,
    /// players and other damageables, keyed by kind and <see cref="LocalId"/>.</summary>
    internal struct ChainsawContactRecord
    {
        /// <summary>The contact is live: its release has not been published.</summary>
        internal bool Open;
        internal ChainsawContactKind Kind;
        /// <summary>The target the events carried (0 for the world), which the release names.</summary>
        internal ulong TargetId;
        /// <summary>The server's own identity of the target: the creature's, player's or hittable's
        /// instance id; the world collider's, for information only.</summary>
        internal int LocalId;
        /// <summary>The holder slot the events carried (<see cref="ChainsawContactWire.HolderByte"/>).</summary>
        internal byte HolderId;
        /// <summary>The last event or presence probe that saw the contact.</summary>
        internal float LastSeenAt;
        /// <summary>Consecutive presence probes that missed it.</summary>
        internal byte Misses;
    }

    /// <summary>What one peer's presentation has presented of the pulls (#531), measured from a
    /// baseline serial (<see cref="ChainsawRules.StepPullPresentation"/>).</summary>
    internal struct ChainsawPullPresentation
    {
        /// <summary>A baseline serial has been adopted, so a different serial is a pull start.</summary>
        public bool Baseline;
        /// <summary>The local holder adopted the baseline before any server State, from its spawn
        /// default, whose serial may not be the server's; the first settled server frame reconciles it.</summary>
        public bool Provisional;
        /// <summary>The last serial whose start (gestures, prop trigger) was presented.</summary>
        public ushort StartSerial;
        /// <summary>The last serial whose pull sound played.</summary>
        public ushort SoundSerial;
    }

    /// <summary>
    /// The chainsaw's decisions (#531), kept free of Unity so they can be exercised on their own:
    /// floats, ints, bools, the types above and the Unity-free <see cref="WeaponWorldImpactFamily"/>
    /// enum only; time is always passed in.
    /// <para>
    /// Authority: the server owns the meter, the start pulls and every transition (rev start/stop,
    /// stall, pull start, completion, failure, start, cancel). The holder's client predicts only
    /// its own inputs so the rev key and R answer at once; every request carries a sequence number,
    /// and the server echoes the last one it processed in <see cref="ChainsawState.AckSeq"/>. A
    /// snapshot that has not seen the holder's newest request cannot undo the prediction; one that
    /// has (accepted or rejected) replaces it. Remote peers extrapolate the meter and the pull's
    /// progress between snapshots but never flip Revving or Pulling or count a pull themselves, so
    /// every peer agrees on every transition the moment the server's State arrives.
    /// </para>
    /// </summary>
    internal static class ChainsawRules
    {
        // Config defaults (the [Weapon: Chainsaw] section).
        internal const float DefaultRevBudgetSeconds = 8f;
        internal const float DefaultPullDurationSeconds = 1.4f;
        internal const float DefaultDamageTickInterval = 0.75f; // #675 D3: five cuts over ~3.75 s of contact.
        internal const int DefaultEnemyDamagePerTick = 1;
        internal const int DefaultPlayerDamagePerTick = 10;
        /// <summary>The visible bar's tip pad and configurable range, metres (#765).</summary>
        internal const float DefaultTipPadMetres = 0.05f, MinTipPadMetres = 0f, MaxTipPadMetres = 0.5f;
        /// <summary>The visible bar's cut radius and configurable range, metres (#765).</summary>
        internal const float DefaultBarCutRadiusMetres = 0.15f, MinBarCutRadiusMetres = 0.05f, MaxBarCutRadiusMetres = 1.5f;
        internal const float DefaultPullFailChance = 0f;
        internal const int DefaultPullsToStart = 4;
        /// <summary>The range of <c>Pulls To Start</c>, enforced by the config and by every reader.</summary>
        internal const int MinPullsToStart = 1, MaxPullsToStart = 10;

        /// <summary>Length of the authored <c>Chainsaw_Pull</c> clip; the pull animation plays at
        /// <c>PullClipSeconds / PullDuration</c> so it always spans the configured pull.</summary>
        internal const float PullClipSeconds = 1.4f; // Measured by C1: the FP clip is 1.4000 s.
        /// <summary>Floor under the damage tick interval, whatever the config says.</summary>
        internal const float MinTickIntervalSeconds = 0.05f;
        /// <summary>Ceiling of <c>Cut Interval Seconds</c> (the config range). A client takes it as
        /// the server's interval until a State v3 brings the real one
        /// (<see cref="UnknownHostCutIntervalSeconds"/>, #675 W8-C3). Its creature-contact diagnostic
        /// always assumes this one: a contact counts as new only after
        /// <see cref="FirstContactGapTicks"/> of these, so delivery jitter can never make it log once
        /// per tick.</summary>
        internal const float MaxTickIntervalSeconds = 2f;
        /// <summary>The server's <c>Cut Interval Seconds</c> as a client holds it before a State v3
        /// says it (#675 W8-C3): before its first State, or from an old host's v2 State, which carries
        /// none. The ceiling, so every hold sized from it errs long (2.1 s, never a drop between
        /// ticks).</summary>
        internal const float UnknownHostCutIntervalSeconds = MaxTickIntervalSeconds;
        /// <summary>Server snapshot cadence while revving or pulling.</summary>
        internal const float HeartbeatActiveSeconds = 0.2f;
        /// <summary>Server snapshot cadence otherwise: how late joiners get the state (named
        /// messages are not replayed) and what heals any desync.</summary>
        internal const float HeartbeatIdleSeconds = 1.0f;
        /// <summary>A contact unseen for this many tick intervals is new again (hit SFX).</summary>
        internal const float FirstContactGapTicks = 2.5f;
        /// <summary>The holder stops waiting for an ack after this long and takes the server's
        /// state, so a request the server never processed cannot pin a prediction forever.</summary>
        internal const float OwnerPendingTimeoutSeconds = 1.0f;
        /// <summary>A pull within this of its duration has run its length. Frame deltas summed in
        /// float fall a few ulps short of the configured duration (1.4 s at 60 Hz reaches
        /// 1.3999994 after 84 frames), which without the slack costs every pull a frame.</summary>
        internal const float PullCompleteToleranceSeconds = 1e-4f;
        /// <summary>hitID passed to <c>EnemyAI.HitEnemy</c>.</summary>
        internal const int HitId = -9531;
        /// <summary>Request: ulong weaponId, byte kind, byte on, ushort seq.</summary>
        internal const int RequestPayloadBytes = 12;
        /// <summary>State v3 (#675 W8-C3): ulong weaponId, 4 floats, byte flags, ushort pullSerial,
        /// ushort ackSeq, byte startPulls, byte pullsToStart, float the server's cut interval.</summary>
        internal const int StatePayloadBytes = 35;
        /// <summary>State v2, decoded only (an old host): v3 without the server's cut interval, which
        /// stays unknown (<see cref="UnknownHostCutIntervalSeconds"/>).</summary>
        internal const int StatePayloadBytesV2 = 31;
        /// <summary>A contact on the same surface leaves a new mark only once the bar has moved this
        /// far from the last one (#722), so a held bar does not re-place its mark every tick and a
        /// dragged one leaves a row, not a smear that evicts every bullet hole from the shared cap.</summary>
        internal const float WorldMarkSpacingMetres = 0.5f;
        /// <summary>The surface index for "no surface" on the wire (the classifier's unknown).</summary>
        internal const short NoWorldSurface = -1;
        /// <summary>A world contact makes one AI noise per this many seconds of continuous contact.</summary>
        internal const float WorldNoiseIntervalSeconds = 1f;
        /// <summary>The world-contact noise uses the Lethal Hands punch's range and loudness
        /// (<c>NativeFistsPatch.EmitAuthorityNoise</c>) under its own noise id.</summary>
        internal const float WorldNoiseRangeMetres = 17f, WorldNoiseLoudness = 0.8f;
        internal const int WorldNoiseId = 9531;
        /// <summary>A world pick is a contact only when its surface point lies within this of the
        /// bar's axis (the chain runs a few centimetres off it). The cut capsule's radius only
        /// gathers candidates, so a wall 40 cm beside the bar is not touched.</summary>
        internal const float WorldContactToleranceMetres = 0.1f;
        /// <summary>Pieces the bar is cut into for <see cref="SegmentBoxDistanceLowerBound"/>.</summary>
        internal const int WorldBoundsPieces = 4;
        /// <summary><see cref="ConvexBarGap{TShape}"/> narrows its search along the bar until the
        /// bracket spans no more than this (so the gap it reads is within this of the true one),
        /// in at most <see cref="ConvexSearchMaxSteps"/> steps.</summary>
        internal const float ConvexSearchStopMetres = 0.001f;
        internal const int ConvexSearchMaxSteps = 24;
        /// <summary>A bar whose nearest approach to a shape is within this touches it (#675 W8-C1,
        /// <see cref="ConvexBarFirstTouch{TShape}"/>): the cut's contact is then the first bar
        /// point as close as that nearest approach, give or take
        /// <see cref="ConvexTouchSlackMetres"/>.</summary>
        internal const float ConvexTouchEpsilonMetres = 0.002f;
        /// <summary>The first touch's level over the nearest approach's gap (#675 W8-C1,
        /// <see cref="ConvexBarFirstTouch{TShape}"/>): it absorbs a closest-point query's rounding,
        /// so a bar that enters a shape reads its first touch within this of the surface, and one
        /// grazing a rounded body starts its touch only centimetres before the tangent point.</summary>
        internal const float ConvexTouchSlackMetres = 1e-4f;
        /// <summary>The golden-section ratio, (sqrt 5 - 1) / 2.</summary>
        private const float GoldenRatio = 0.618034f;
        /// <summary>Request kinds.</summary>
        internal const byte RequestRev = 1, RequestPull = 2;
        /// <summary>The bar's base and tip in the chainsaw landmark frame (the prefab root: +Z along
        /// the bar from base to tip, +Y up, metres), C1's <c>BarBase</c> and <c>BarTip</c> seats
        /// (<c>WeaponLandmarks.Chainsaw</c>). The first-person prop's root is that frame once its
        /// landmark check passes, so these place the bar the local holder sees.</summary>
        internal const float BarBaseLocalX = 0.0698f, BarBaseLocalY = 0.0416f, BarBaseLocalZ = 0.3843f;
        internal const float BarTipLocalX = 0.0698f, BarTipLocalY = 0.0624f, BarTipLocalZ = 0.7554f;
        /// <summary>The authored landmark bar's length, independent of the holder's view (#765).</summary>
        internal static readonly float AuthoredBarLengthMetres = (float)Math.Sqrt(
            ((double)BarTipLocalX - BarBaseLocalX) * ((double)BarTipLocalX - BarBaseLocalX)
            + ((double)BarTipLocalY - BarBaseLocalY) * ((double)BarTipLocalY - BarBaseLocalY)
            + ((double)BarTipLocalZ - BarBaseLocalZ) * ((double)BarTipLocalZ - BarBaseLocalZ));
        /// <summary>The FP prop's held world scale: the 1.2373 hand seat on LC's 1.1216 first-person rig (#765).</summary>
        internal const float FpPropWorldScale = 1.3878f;
        /// <summary>The visible FP bar's world length, about 0.516 m: the authored bar at
        /// <see cref="FpPropWorldScale"/> (#765).</summary>
        internal static readonly float FpBarWorldLengthMetres = AuthoredBarLengthMetres * FpPropWorldScale;
        /// <summary>The eye fallback seats the visible FP bar's world length, so its base sits
        /// about 0.79 m along the view, behind the rev pose's tip depth (#765).</summary>
        internal static readonly float EyeFallbackBaseDepthMetres =
            ChainsawContactRules.FpBarTipDepthRevMetres - FpBarWorldLengthMetres;
        /// <summary>The longest the world contact probe's start is pulled back along the bar toward
        /// the holder's eye plane (#531 P5), so its rays start in front of a wall the bar is in.</summary>
        internal const float WorldProbeBackMaxMetres = 1.0f;
        /// <summary>A world contact after this long without one is new to the contact log (#531 P5).</summary>
        internal const float WorldContactLogGapSeconds = 0.5f;

        // ---- W9-B first-person wall lift (#765) ----
        // The lift turns the prop about hand.R (SolveLiftDegrees) just far enough, up to
        // WallLiftCapDegrees, that the bar's tip clears what the rest pose would put it into, eased by
        // StepWallLift, and the holder replicates it to every peer's third-person pose as one byte
        // (LiftMessage). Past the cap the contact block pulls the arms back along the lifted bar.
        /// <summary>The most the Idle bar lifts above its rest hold, degrees (#765 W9-B): 45 since
        /// #765 W10-2 (Lawson 2026-11-05: at 75 the bar went near-vertical at a wall). The contact block
        /// (<c>ChainsawFirstPersonContact.Step</c>, after the lift in the same LateUpdate, on the lifted
        /// bar) pulls the arms back along the bar for the rest, up to
        /// <see cref="ChainsawContactRules.BlockMaxMetres"/>; a head-on wall nearer than the residual
        /// (docs/weapons/28-chainsaw-poses.md, the <c>liftblock.residual.*</c> checks) still clips.</summary>
        internal const float WallLiftMaxDegrees = 45f;
        /// <summary>The most the revving bar lifts (#765 W9-B, 35 since #765 W10-2), so the bar stays
        /// reachable for cutting at the lifted angle; as at Idle the contact block takes the rest, and
        /// a head-on wall nearer than the revving residual still clips.</summary>
        internal const float WallLiftRevMaxDegrees = 35f;
        /// <summary>The lifted tip clears the hit plane by this, metres (#765 W9-B).</summary>
        internal const float WallLiftClearanceMetres = 0.05f;
        /// <summary>Extra clearance and probe reach while already lifted (<see cref="IsWallLifted"/>),
        /// so a wall at the threshold does not flicker the lift on and off (#765 W9-B).</summary>
        internal const float WallLiftHysteresisMetres = 0.03f;
        /// <summary>Exponential ease rates toward a higher and a lower target, per second (#765 W9-B).</summary>
        internal const float WallLiftRiseRatePerSecond = 10f;
        internal const float WallLiftFallRatePerSecond = 6f;
        /// <summary>A current lift above this counts as lifted for the hysteresis (#765 W9-B).</summary>
        internal const float WallLiftLiftedDegrees = 0.5f;
        /// <summary>The down ray at the tip starts this far above it (#765 W9-B), so it finds a
        /// counter or ledge top the tip is buried in or hovering just above.</summary>
        internal const float WallLiftDownRayMetres = 0.35f;
        /// <summary>The FP bar's half-height in world metres (#765 W9-B): the authored ~0.043 m
        /// bar at <see cref="FpPropWorldScale"/>, halved.</summary>
        internal const float FpBarHalfWidthMetres = 0.03f;
        /// <summary>Padding added to the bar's half-height for the lift's sphere probe (#765 W9-B).</summary>
        internal const float WallLiftProbePadMetres = 0.02f;
        /// <summary>The lift's sphere probe radius, 0.05 m (#765 W9-B).</summary>
        internal static float WallLiftProbeRadiusMetres => FpBarHalfWidthMetres + WallLiftProbePadMetres;
        /// <summary>The holder's lift, replicated for the third-person pose (#765 W9-B): holder to
        /// host, host to all.</summary>
        internal const string LiftMessage = "Y4NGZ_Chainsaw_Lift_v1";
        /// <summary>ulong weaponId, byte holder (<see cref="ChainsawContactWire.HolderByte"/>), byte
        /// lift (<see cref="QuantizeLift"/>).</summary>
        internal const int LiftPayloadBytes = 10;
        /// <summary>At most ten lift messages a second (#765 W9-B).</summary>
        internal const float LiftSendIntervalSeconds = 0.1f;
        /// <summary>A lift change smaller than this many byte units (1/32 of the range) is not sent,
        /// unless it reaches either end (<see cref="ShouldSendLift"/>).</summary>
        internal const int LiftSendStepUnits = 8;
        /// <summary>A non-zero lift is re-sent this often (#765 W9-B): by the host, so a late joiner
        /// gets it; by a client holder, so a host that reset its copy without it takes it back; and
        /// by every peer's presentation to the third-person record, so a dropped record refills.</summary>
        internal const float LiftHeartbeatSeconds = 1.0f;
        /// <summary>Optional animator parameters for the lift and the contact pose (#765 W9-B/E),
        /// set only when the controller has them (no-op on today's controllers).</summary>
        internal const string FpLiftFloat = "Y4NGZ_Chainsaw_Lift";
        internal const string FpContactBool = "Y4NGZ_Chainsaw_Contact";
        internal const string TpLiftFloat = "Y4NGZ_ChainsawTP_Lift";
        internal const string TpContactBool = "Y4NGZ_ChainsawTP_Contact";

        /// <summary>A spawned, loaded or round-reset chainsaw: unstarted (meter 0, no start pull
        /// yet), idle. Neither the meter nor the start pulls are ever saved.</summary>
        internal static ChainsawState CreateUnstarted(float budgetSeconds, float pullDurationSeconds, bool failPossible, int pullsToStart) =>
            new ChainsawState
            {
                BudgetSeconds = budgetSeconds,
                PullDuration = pullDurationSeconds,
                FailPossible = failPossible,
                PullsToStart = ClampPullsToStart(pullsToStart),
            };

        /// <summary>The engine runs: at least <see cref="ChainsawState.PullsToStart"/> pulls (and
        /// never fewer than one) have caught since the saw was last unstarted.</summary>
        internal static bool IsStarted(in ChainsawState s) =>
            s.StartPulls >= PullTarget(s);

        /// <summary>Revving needs a started saw, meter and no pull running.</summary>
        internal static bool CanRev(in ChainsawState s) =>
            !s.Pulling && IsStarted(s) && s.MeterSeconds > 0f;

        /// <summary>What one pull that catches on a started saw adds to its meter (#765 W10-5): the
        /// share of the full meter one start pull is worth, <c>Budget / Pulls To Start</c> (8 / 4 =
        /// 2 s at the defaults). The saw's own stamped <see cref="ChainsawState.PullsToStart"/>, so
        /// every peer projects the same top-up.</summary>
        internal static float PullTopUpSeconds(in ChainsawState s) =>
            s.BudgetSeconds / PullTarget(s);

        /// <summary><c>Pulls To Start</c> from the config or the wire, clamped to
        /// [<see cref="MinPullsToStart"/>, <see cref="MaxPullsToStart"/>].</summary>
        internal static byte ClampPullsToStart(int pullsToStart)
        {
            if (pullsToStart < MinPullsToStart)
                return MinPullsToStart;
            return (byte)(pullsToStart > MaxPullsToStart ? MaxPullsToStart : pullsToStart);
        }

        /// <summary>The server wins: a host holding the saw runs the server path directly, with
        /// nothing to predict and nobody to wait for.</summary>
        internal static ChainsawRole ResolveRole(bool isServer, bool isLocalHolder)
        {
            if (isServer)
                return ChainsawRole.Server;
            return isLocalHolder ? ChainsawRole.OwnerPredict : ChainsawRole.Remote;
        }

        /// <summary>
        /// The server applies a holder's rev request. A non-holder gets <see cref="ChainsawVerdict.NotHolder"/>
        /// and no ack. The holder's sequence is acked whatever the verdict: a rejection then
        /// reaches the holder as an acknowledged snapshot, which overrides its prediction at once
        /// instead of after <see cref="OwnerPendingTimeoutSeconds"/>.
        /// </summary>
        internal static ChainsawVerdict ServerApplyRev(ref ChainsawState s, bool senderIsHolder, bool holderValid, bool wantRev, ushort seq)
        {
            if (!senderIsHolder)
                return ChainsawVerdict.NotHolder;

            s.AckSeq = seq;
            if (!holderValid)
                return ChainsawVerdict.HolderInvalid;
            if (s.Pulling)
                return ChainsawVerdict.Pulling;
            if (wantRev && (!IsStarted(s) || s.MeterSeconds <= 0f))
                return ChainsawVerdict.Stalled;
            if (s.Revving == wantRev)
                return ChainsawVerdict.NoChange;

            s.Revving = wantRev;
            return ChainsawVerdict.Accepted;
        }

        /// <summary>
        /// The server applies a holder's pull request; sender and ack as <see cref="ServerApplyRev"/>.
        /// A started saw whose meter is full has nothing to start and nothing to top up:
        /// <see cref="ChainsawVerdict.Running"/>, acked, nothing else changes. A started saw below a
        /// full meter takes a top-up pull (#765 W10-5), started exactly as a start pull but with the
        /// start pulls and the stamped <see cref="ChainsawState.PullsToStart"/> left as they are (a
        /// live config raised above the count must not unstart a running saw); its completion adds
        /// <see cref="PullTopUpSeconds"/> to the meter (<see cref="Advance"/>). On an unstarted saw
        /// the pull starts and the server's live <paramref name="pullsToStart"/> is stamped; a
        /// config lowered below the pulls already counted leaves the saw one pull short, so it stays
        /// unstarted (meter 0) until this pull lands. The server rolls the failure here, at the
        /// start, so every peer knows the outcome for the whole pull (the pull sound is chosen from it).
        /// <see cref="ChainsawState.FailPossible"/> follows the chance actually used, so it stays
        /// true to the server's current config.
        /// </summary>
        internal static ChainsawVerdict ServerApplyPull(
            ref ChainsawState s, bool senderIsHolder, bool holderValid, ushort seq,
            float pullDuration, float failChance, float roll01, int pullsToStart)
        {
            if (!senderIsHolder)
                return ChainsawVerdict.NotHolder;

            s.AckSeq = seq;
            if (!holderValid)
                return ChainsawVerdict.HolderInvalid;
            if (s.Pulling)
                return ChainsawVerdict.Pulling;
            if (IsStarted(s))
            {
                if (s.MeterSeconds >= s.BudgetSeconds)
                    return ChainsawVerdict.Running;
            }
            else
            {
                s.PullsToStart = ClampPullsToStart(pullsToStart);
                if (s.StartPulls >= s.PullsToStart)
                    s.StartPulls = (byte)(s.PullsToStart - 1);
            }

            s.Revving = false;
            s.Pulling = true;
            s.PullElapsed = 0f;
            s.PullDuration = pullDuration;
            s.FailPossible = failChance > 0f;
            s.PullWillFail = failChance > 0f && roll01 < failChance;
            s.PullSerial = unchecked((ushort)(s.PullSerial + 1));
            return ChainsawVerdict.Accepted;
        }

        /// <summary>
        /// Moves the continuous values on by <paramref name="dt"/>: the meter drains while revving
        /// (clamped at 0) and the pull's progress grows (clamped at its duration). Only an
        /// <paramref name="authoritative"/> call (the server) turns those into transitions: the
        /// stall at an empty meter, which unstarts the saw, and the pull's completion or failure.
        /// A pull that catches on an unstarted saw counts one start pull; the one that reaches
        /// <see cref="ChainsawState.PullsToStart"/> fills the meter and reports
        /// <see cref="ChainsawEvents.EngineStarted"/>. One that catches on a started saw is a top-up
        /// (#765 W10-5): it adds <see cref="PullTopUpSeconds"/> to the meter, capped at the budget,
        /// and reports <see cref="ChainsawEvents.PullSucceeded"/> only. A failed pull counts and
        /// adds nothing. Every other peer keeps Revving, Pulling and the count as the last snapshot
        /// (or its own prediction) left them and waits for the server, so no two peers can disagree
        /// about a transition.
        /// </summary>
        internal static ChainsawEvents Advance(ref ChainsawState s, float dt, bool authoritative)
        {
            if (!(dt > 0f) || float.IsInfinity(dt))
                return ChainsawEvents.None;

            ChainsawEvents events = ChainsawEvents.None;
            if (s.Revving)
            {
                s.MeterSeconds = Math.Max(0f, s.MeterSeconds - dt);
                if (authoritative && s.MeterSeconds <= 0f)
                {
                    s.Revving = false;
                    s.StartPulls = 0;
                    events |= ChainsawEvents.Stalled | ChainsawEvents.RevStopped;
                }
            }

            if (s.Pulling)
            {
                s.PullElapsed = Math.Min(s.PullElapsed + dt, s.PullDuration);
                if (authoritative && PullRanItsLength(s))
                {
                    s.Pulling = false;
                    if (s.PullWillFail)
                    {
                        events |= ChainsawEvents.PullFailed;
                    }
                    else
                    {
                        int target = PullTarget(s);
                        events |= ChainsawEvents.PullSucceeded;
                        if (s.StartPulls >= target)
                        {
                            s.MeterSeconds = Math.Min(s.BudgetSeconds, s.MeterSeconds + PullTopUpSeconds(s));
                        }
                        else
                        {
                            int pulls = s.StartPulls + 1;
                            s.StartPulls = (byte)pulls;
                            if (pulls >= target)
                            {
                                s.MeterSeconds = s.BudgetSeconds;
                                events |= ChainsawEvents.EngineStarted;
                            }
                        }
                    }
                }
            }

            return events;
        }

        /// <summary>
        /// The server stops the saw for <paramref name="reason"/>: a rev stops, and a running pull
        /// is interrupted, counting and adding nothing whatever its progress or roll. When
        /// <see cref="ClearsStart"/> holds for the state before the cancel, the saw is also left
        /// unstarted (no start pulls, meter 0): every <see cref="ResetsStart"/> reason, even on a
        /// started saw, and a <see cref="ResetsPullCount"/> reason (drop, death) on a count still
        /// short of the start. Otherwise the start pulls and the meter are kept, so a dropped,
        /// pocketed or switched running saw keeps its start and its meter, and a pocketed or
        /// switched one its count (#765 W10-5). Every reason clears the bloody bar.
        /// Events report only the rev and the pull; <see cref="CancelChanges"/> says whether anything changed.
        /// </summary>
        internal static ChainsawEvents Cancel(ref ChainsawState s, ChainsawCancelReason reason)
        {
            bool clears = ClearsStart(s, reason);
            ChainsawEvents events = ChainsawEvents.None;
            if (s.Revving)
            {
                s.Revving = false;
                events |= ChainsawEvents.RevStopped;
            }

            if (s.Pulling)
            {
                s.Pulling = false;
                events |= ChainsawEvents.PullInterrupted;
            }

            s.Bloody = false;
            if (clears)
            {
                s.StartPulls = 0;
                s.MeterSeconds = 0f;
            }

            return events;
        }

        /// <summary>
        /// Whether <paramref name="reason"/> unstarts even a running saw: start pulls and meter to 0
        /// (#531, narrowed by Lawson's decision (a), #765 W10-5). Losing the round (round reset,
        /// ship leave), the saw leaving the network (despawn) or its holder disconnecting does. A
        /// drop or a death does not (<see cref="ResetsPullCount"/>); pocketing it, switching away,
        /// or a holder the server finds invalid without one of those keeps everything.
        /// </summary>
        internal static bool ResetsStart(ChainsawCancelReason reason)
        {
            switch (reason)
            {
                case ChainsawCancelReason.RoundReset:
                case ChainsawCancelReason.ShipLeave:
                case ChainsawCancelReason.Despawn:
                case ChainsawCancelReason.Disconnect:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Whether <paramref name="reason"/> sends a pull count still short of
        /// <see cref="ChainsawState.PullsToStart"/> back to 0 while a running saw keeps its start
        /// and its meter (Lawson's decision (a), #765 W10-5): a drop, and a death, which drops
        /// through <c>DiscardItem</c> as a drop on every peer while the host's per-frame holder check
        /// calls a dead holder a death, so the two must agree. Disjoint from <see cref="ResetsStart"/>.
        /// </summary>
        internal static bool ResetsPullCount(ChainsawCancelReason reason) =>
            reason == ChainsawCancelReason.Drop || reason == ChainsawCancelReason.Death;

        /// <summary>Whether <see cref="Cancel"/> for <paramref name="reason"/> zeroes the start
        /// pulls and the meter of <paramref name="s"/> (the state before the cancel): every
        /// <see cref="ResetsStart"/> reason, and a <see cref="ResetsPullCount"/> reason on a saw
        /// that is not started.</summary>
        internal static bool ClearsStart(in ChainsawState s, ChainsawCancelReason reason) =>
            ResetsStart(reason) || (ResetsPullCount(reason) && !IsStarted(s));

        /// <summary>
        /// The cancel reason for a <c>DiscardItem</c> drop, from its holder read before vanilla
        /// clears <c>playerHeldBy</c>. A holder who is known, not controlled and not dead is leaving:
        /// vanilla's <c>StartOfRound.OnPlayerDC</c> clears <c>isPlayerControlled</c> and
        /// <c>isPlayerDead</c>, then drops every slot, pocketed ones included, through
        /// <c>DiscardItem</c>. That drop is <see cref="ChainsawCancelReason.Disconnect"/> and unstarts
        /// the saw; called a drop, it would leave the saw started with its meter on the floor, since
        /// the host's holderless check afterwards sees only a drop. Anything else is
        /// <see cref="ChainsawCancelReason.Drop"/>: a living holder's drop, and a death drop, which
        /// keeps a running saw's start and meter as <see cref="ChainsawCancelReason.Death"/> does.
        /// </summary>
        internal static ChainsawCancelReason DiscardReason(bool holderKnown, bool holderControlled, bool holderDead) =>
            holderKnown && !holderControlled && !holderDead
                ? ChainsawCancelReason.Disconnect
                : ChainsawCancelReason.Drop;

        /// <summary>Whether <see cref="Cancel"/> for <paramref name="reason"/> would change
        /// <paramref name="s"/>, so a per-frame caller broadcasts once, not every frame (a dropped
        /// running saw on the ground keeps its meter, so it is cancelled once).</summary>
        internal static bool CancelChanges(in ChainsawState s, ChainsawCancelReason reason) =>
            s.Revving || s.Pulling || s.Bloody || (ClearsStart(s, reason) && (s.StartPulls != 0 || s.MeterSeconds != 0f));

        /// <summary>One default physics step (#765 W10-4): colliders move only per physics step, so
        /// an arm probe faster than this sees nothing new.</summary>
        internal const float DamageProbeIntervalSeconds = 0.02f;

        /// <summary>
        /// The server's contact-armed damage gate (#765 W10-4): true when this frame evaluates the
        /// cut, and the caller then reports whether it struck (<see cref="EndDamageTick"/>). The
        /// gate is armed while <c>now &gt;= NextTickTime</c>; there is no flag. While armed and
        /// revving, the cut is evaluated at most once per <see cref="DamageProbeIntervalSeconds"/>
        /// with the phase kept, so 60 fps still evaluates about 50 times a second, and never twice
        /// in one call.
        /// <list type="bullet">
        /// <item>Fresh contact: the first evaluation that strikes fires the tick and sets the floor
        /// to now + the interval.</item>
        /// <item>Persisting contact: the next evaluation is at that floor, so the cadence is the
        /// interval from the strike.</item>
        /// <item>Air: an evaluation that strikes nothing leaves the floor, so the next real contact
        /// strikes on the next probe.</item>
        /// <item>Equip, rev start, drop: they stop and restart revving and keep the floor, so the
        /// first contact after them strikes at once when the last strike is at least one interval
        /// old, and a rev tap or slot swap inside one interval of a strike cannot cut again.</item>
        /// </list>
        /// Not revving, or a NaN clock, evaluates nothing and leaves the gate.
        /// </summary>
        internal static bool TryBeginDamageTick(ref ChainsawDamageGate gate, float now, bool revving)
        {
            if (!revving)
                return false;
            if (!(now >= gate.NextTickTime) || !(now >= gate.NextProbeTime))
                return false;

            // Phase kept: a frame that lands inside one step of the due time keeps the probe grid.
            if (now - gate.NextProbeTime < DamageProbeIntervalSeconds)
                gate.NextProbeTime += DamageProbeIntervalSeconds;
            else
                gate.NextProbeTime = now + DamageProbeIntervalSeconds;
            return true;
        }

        /// <summary>Closes an evaluation <see cref="TryBeginDamageTick"/> began (#765 W10-4): a strike
        /// (a creature or player cut, or a damageable touched) sets the floor a full interval (at
        /// least <see cref="MinTickIntervalSeconds"/>) from now; an evaluation that struck nothing
        /// leaves it.</summary>
        internal static void EndDamageTick(ref ChainsawDamageGate gate, float now, float interval, bool struck)
        {
            if (struck)
                gate.NextTickTime = now + EffectiveTickInterval(interval);
        }

        /// <summary>
        /// The world contact's own cadence (#531, #765 W10-4): true when a world pass is due, and then
        /// the next one is a full interval (at least <see cref="MinTickIntervalSeconds"/>) from now,
        /// free-running while revving whether or not anything was touched. It never arms or moves the
        /// damage gate (<see cref="TryBeginDamageTick"/>), and a strike never moves it.
        /// </summary>
        internal static bool TryConsumeWorldTick(ref float nextWorldTickTime, float now, float interval, bool revving)
        {
            if (!revving)
                return false;
            if (!(now >= nextWorldTickTime))
                return false;

            nextWorldTickTime = now + EffectiveTickInterval(interval);
            return true;
        }

        /// <summary>The server's presence probe runs at most this often (#765 W11-A,
        /// <see cref="TryConsumeContactProbe"/>): ten times a second.</summary>
        internal const float ContactProbeIntervalSeconds = 0.1f;
        /// <summary>A contact's release goes out on this many consecutive probe misses (#765 W11-A,
        /// <see cref="NoteContactProbe"/>), so one frame with the bar between colliders does not end it.</summary>
        internal const int ContactReleaseMisses = 2;
        /// <summary>One saw's contact records (#765 W11-A): the world surface in
        /// <see cref="WorldContactRecord"/>, then three creatures, players or damageables.</summary>
        internal const int ContactRecordCount = 4;
        /// <summary>The world surface's record slot (#765 W11-A).</summary>
        internal const int WorldContactRecord = 0;

        /// <summary>
        /// Opens or refreshes the record of a contact event the server has just published (#765
        /// W11-A), never a release; returns its slot, or -1 when it is not recorded (storage shorter
        /// than <see cref="ContactRecordCount"/>, or no slot it may take). A world contact is slot
        /// <see cref="WorldContactRecord"/> whatever its collider (target 0; the collider's id is
        /// informational). Any other kind takes the open slot of the same kind and
        /// <paramref name="localId"/>, else a closed one, else evicts the non-creature target seen
        /// least recently (the earliest slot on a tie). An open creature record is never evicted: it
        /// stands for a creature present until two probe misses close it
        /// (<see cref="NoteContactProbe"/>), so its wound never ends while it is still in the bar.
        /// With every target slot an open creature, a contact of any kind is not recorded; the next
        /// cut after a probe frees a slot records it. A recorded contact is then open, seen
        /// <paramref name="now"/>, with no misses. An open record it replaces under another key (an
        /// eviction), another holder or another target comes back in <paramref name="displaced"/>
        /// (<c>Open</c> true), and the caller publishes its release, so no peer keeps a contact the
        /// server no longer tracks; otherwise <paramref name="displaced"/> is closed.
        /// </summary>
        internal static int NoteContactRecord(
            ChainsawContactRecord[] records, ChainsawContactKind kind, ulong targetId, int localId, byte holderId, float now,
            out ChainsawContactRecord displaced)
        {
            displaced = default;
            if (records == null || records.Length < ContactRecordCount)
                return -1;

            bool world = kind == ChainsawContactKind.World;
            if (world)
                targetId = 0UL;
            int slot = world ? WorldContactRecord : -1;
            if (!world)
            {
                int free = -1;
                int oldestOther = -1;
                for (int i = WorldContactRecord + 1; i < ContactRecordCount; i++)
                {
                    if (!records[i].Open)
                    {
                        if (free < 0)
                            free = i;
                        continue;
                    }
                    if (records[i].Kind == kind && records[i].LocalId == localId)
                    {
                        slot = i;
                        break;
                    }
                    if (records[i].Kind != ChainsawContactKind.Creature
                        && (oldestOther < 0 || records[i].LastSeenAt < records[oldestOther].LastSeenAt))
                        oldestOther = i;
                }
                if (slot < 0)
                {
                    slot = free >= 0 ? free : oldestOther;
                    if (slot < 0)
                        return -1;
                }
            }

            ref ChainsawContactRecord record = ref records[slot];
            bool sameKey = world || (record.Kind == kind && record.LocalId == localId);
            if (record.Open && (!sameKey || record.HolderId != holderId || record.TargetId != targetId))
                displaced = record;
            record = new ChainsawContactRecord
            {
                Open = true,
                Kind = kind,
                TargetId = targetId,
                LocalId = localId,
                HolderId = holderId,
                LastSeenAt = now,
                Misses = 0,
            };
            return slot;
        }

        /// <summary>
        /// Whether the server's presence probe runs this frame (#765 W11-A): only while
        /// <paramref name="revving"/> with at least one record open, and then at most once per
        /// <see cref="ContactProbeIntervalSeconds"/> with the phase kept, as
        /// <see cref="TryBeginDamageTick"/> keeps its probe grid. Otherwise, or on a NaN clock, it
        /// runs nothing and leaves <paramref name="nextProbeAt"/>.
        /// </summary>
        internal static bool TryConsumeContactProbe(ref float nextProbeAt, ChainsawContactRecord[] records, float now, bool revving)
        {
            if (!revving || !AnyContactRecordOpen(records))
                return false;
            if (!(now >= nextProbeAt))
                return false;

            if (now - nextProbeAt < ContactProbeIntervalSeconds)
                nextProbeAt += ContactProbeIntervalSeconds;
            else
                nextProbeAt = now + ContactProbeIntervalSeconds;
            return true;
        }

        /// <summary>
        /// One presence probe's verdict on an open record (#765 W11-A): present clears its misses
        /// and marks it seen at <paramref name="now"/>; a miss counts. True exactly once, on the
        /// <see cref="ContactReleaseMisses"/>-th consecutive miss, which closes the record and keeps
        /// every other field, so the caller builds the release from it. A closed record is left as
        /// it is and returns false.
        /// </summary>
        internal static bool NoteContactProbe(ref ChainsawContactRecord record, bool present, float now)
        {
            if (!record.Open)
                return false;
            if (present)
            {
                record.Misses = 0;
                record.LastSeenAt = now;
                return false;
            }

            if (record.Misses < byte.MaxValue)
                record.Misses++;
            if (record.Misses < ContactReleaseMisses)
                return false;
            CloseContactRecord(ref record);
            return true;
        }

        /// <summary>An open record whose release cannot wait for the probe (#765 W11-A): the saw
        /// stopped revving (the trigger let go, a stall, a cancel), or the holder slot changed from
        /// the one its events carried.</summary>
        internal static bool ShouldForceContactRelease(in ChainsawContactRecord record, bool revving, byte holderId) =>
            record.Open && (!revving || record.HolderId != holderId);

        /// <summary>Closes a record (#765 W11-A) and keeps its other fields for the release.</summary>
        internal static void CloseContactRecord(ref ChainsawContactRecord record) =>
            record.Open = false;

        /// <summary>Forgets every record without a release and restarts the probe's cadence (#765
        /// W11-A): a round cancel or despawn, where every peer ends its contacts on its own.</summary>
        internal static void ResetContactRecords(ChainsawContactRecord[] records, ref float nextProbeAt)
        {
            if (records != null)
                Array.Clear(records, 0, records.Length);
            nextProbeAt = 0f;
        }

        /// <summary>Whether any record is open (#765 W11-A); false for no storage.</summary>
        internal static bool AnyContactRecordOpen(ChainsawContactRecord[] records)
        {
            if (records == null)
                return false;
            for (int i = 0; i < records.Length; i++)
            {
                if (records[i].Open)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Whether a target hit on this tick is a new contact (hit SFX), rather than the same cut
        /// continuing. A contact missed for one tick still continues; one unseen for
        /// <see cref="FirstContactGapTicks"/> intervals is new again.
        /// </summary>
        internal static bool IsFirstContact(bool known, float lastContactTime, float now, float interval)
        {
            if (!known)
                return true;
            return now - lastContactTime >= EffectiveTickInterval(interval) * FirstContactGapTicks;
        }

        /// <summary>One enemy collider in the capsule; the first failing check names the verdict.</summary>
        internal static ChainsawTargetVerdict ClassifyEnemy(bool resolved, bool dead, bool groundedOnlyHitbox, bool alreadyHit, bool occluded)
        {
            if (!resolved)
                return ChainsawTargetVerdict.NoTarget;
            if (dead)
                return ChainsawTargetVerdict.Dead;
            if (groundedOnlyHitbox)
                return ChainsawTargetVerdict.GroundedOnlyHitbox;
            if (alreadyHit)
                return ChainsawTargetVerdict.AlreadyHit;
            if (occluded)
                return ChainsawTargetVerdict.Occluded;
            return ChainsawTargetVerdict.Accept;
        }

        /// <summary>One player collider in the capsule. The holder check comes straight after
        /// resolution, so the holder is never accepted whatever else is true.</summary>
        internal static ChainsawTargetVerdict ClassifyPlayer(
            bool resolved, bool isHolder, bool controlled, bool dead, bool inEnemyAnimation, bool alreadyHit, bool occluded)
        {
            if (!resolved)
                return ChainsawTargetVerdict.NoTarget;
            if (isHolder)
                return ChainsawTargetVerdict.Holder;
            if (!controlled)
                return ChainsawTargetVerdict.NotControlled;
            if (dead)
                return ChainsawTargetVerdict.Dead;
            if (inEnemyAnimation)
                return ChainsawTargetVerdict.InEnemyAnimation;
            if (alreadyHit)
                return ChainsawTargetVerdict.AlreadyHit;
            if (occluded)
                return ChainsawTargetVerdict.Occluded;
            return ChainsawTargetVerdict.Accept;
        }

        /// <summary>The visible-bar capsule runs from the base to the tip plus its pad, regardless
        /// of view alignment (#765). Negative or NaN pad means zero; invalid coordinates, an
        /// infinite pad, a bar shorter than 0.1 mm or overflowing endpoints reject the capsule.</summary>
        internal static bool TryResolveBarCutCapsule(
            float bx, float by, float bz, float tx, float ty, float tz, float tipPad,
            out float sx, out float sy, out float sz, out float ex, out float ey, out float ez)
        {
            sx = bx; sy = by; sz = bz;
            ex = tx; ey = ty; ez = tz;
            if (!IsFinite(bx) || !IsFinite(by) || !IsFinite(bz)
                || !IsFinite(tx) || !IsFinite(ty) || !IsFinite(tz) || float.IsInfinity(tipPad))
                return false;

            double dx = (double)tx - bx, dy = (double)ty - by, dz = (double)tz - bz;
            double length = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (length < 1e-4f)
                return false;
            if (!(tipPad > 0f))
                return true;

            float x = (float)(tx + dx / length * tipPad);
            float y = (float)(ty + dy / length * tipPad);
            float z = (float)(tz + dz / length * tipPad);
            if (!IsFinite(x) || !IsFinite(y) || !IsFinite(z))
                return false;
            ex = x; ey = y; ez = z;
            return true;
        }

        /// <summary>
        /// The point <paramref name="qx"/>,<paramref name="qy"/>,<paramref name="qz"/> of the segment
        /// <paramref name="ax"/>..<paramref name="bx"/> nearest <paramref name="px"/>,<paramref name="py"/>,<paramref name="pz"/>,
        /// and its parameter <paramref name="t"/> in [0, 1] from a to b (#675 W8-C1: the cut's
        /// contact on a collider without an exact convex closest point alternates this with the
        /// collider's own). A segment shorter than 0.1 mm or without a finite length, or a NaN
        /// parameter, gives a (t 0).
        /// </summary>
        internal static void ClosestPointOnSegment(
            float ax, float ay, float az,
            float bx, float by, float bz,
            float px, float py, float pz,
            out float qx, out float qy, out float qz, out float t)
        {
            float dx = bx - ax;
            float dy = by - ay;
            float dz = bz - az;
            float lengthSq = dx * dx + dy * dy + dz * dz;
            t = lengthSq >= 1e-8f
                ? ((px - ax) * dx + (py - ay) * dy + (pz - az) * dz) / lengthSq
                : 0f;
            if (!(t > 0f) || float.IsInfinity(lengthSq))
                t = 0f;
            else if (t > 1f)
                t = 1f;
            qx = ax + dx * t;
            qy = ay + dy * t;
            qz = az + dz * t;
        }

        /// <summary>Without a resolved bar, seat the visible FP bar's world length along the
        /// normalised view at the FP rev tip depth, not at the eye (#765). Non-finite input, a view
        /// shorter than 1e-6 or overflowing endpoints reject the fallback; negative pad means zero.</summary>
        internal static bool ResolveEyeFallbackBar(
            float eyeX, float eyeY, float eyeZ, float viewX, float viewY, float viewZ, float tipPad,
            out float sx, out float sy, out float sz, out float ex, out float ey, out float ez)
        {
            sx = ex = eyeX; sy = ey = eyeY; sz = ez = eyeZ;
            if (!IsFinite(eyeX) || !IsFinite(eyeY) || !IsFinite(eyeZ)
                || !IsFinite(viewX) || !IsFinite(viewY) || !IsFinite(viewZ) || !IsFinite(tipPad))
                return false;
            double length = Math.Sqrt((double)viewX * viewX + (double)viewY * viewY + (double)viewZ * viewZ);
            if (length < 1e-6f)
                return false;

            double dx = viewX / length, dy = viewY / length, dz = viewZ / length;
            double endDepth = ChainsawContactRules.FpBarTipDepthRevMetres + (double)Math.Max(0f, tipPad);
            sx = (float)(eyeX + dx * EyeFallbackBaseDepthMetres);
            sy = (float)(eyeY + dy * EyeFallbackBaseDepthMetres);
            sz = (float)(eyeZ + dz * EyeFallbackBaseDepthMetres);
            ex = (float)(eyeX + dx * endDepth);
            ey = (float)(eyeY + dy * endDepth);
            ez = (float)(eyeZ + dz * endDepth);
            return IsFinite(sx) && IsFinite(sy) && IsFinite(sz) && IsFinite(ex) && IsFinite(ey) && IsFinite(ez);
        }

        /// <summary>
        /// True when point <paramref name="px"/>,<paramref name="py"/>,<paramref name="pz"/> is on
        /// or ahead of the plane through the eye facing <paramref name="fx"/>,<paramref name="fy"/>,<paramref name="fz"/>
        /// ((p - o) . normalize(f) >= 0) (#531 D34). The cut capsule's radius reaches behind its
        /// start (the eye, or a bar base close to it), so this keeps a player just behind the
        /// holder out of the cut. False for a zero or non-finite forward or a non-finite point.
        /// </summary>
        internal static bool IsAheadOfEye(
            float ox, float oy, float oz,
            float fx, float fy, float fz,
            float px, float py, float pz)
        {
            float length = (float)Math.Sqrt(fx * fx + fy * fy + fz * fz);
            if (!(length > 1e-6f) || float.IsInfinity(length))
                return false;
            if (!IsFinite(px) || !IsFinite(py) || !IsFinite(pz))
                return false;

            float dot = ((px - ox) * fx + (py - oy) * fy + (pz - oz) * fz) / length;
            return dot >= 0f;
        }

        /// <summary>
        /// One collider from the bar capsule's world query: a contact candidate only when it is
        /// neither the holder's nor the saw's own, is a surface the impact effects accept (no
        /// player, creature or item: <c>WeaponImpactEffects.IsImpactSurface</c>), and a surface
        /// point near the bar was found on it.
        /// </summary>
        internal static bool PassesWorldFilter(bool ownCollider, bool impactSurface, bool pointFound) =>
            !ownCollider && impactSurface && pointFound;

        /// <summary>A tick's world pick before any candidate: none.</summary>
        internal static ChainsawWorldPick NoWorldPick() =>
            new ChainsawWorldPick { Index = -1, Distance = float.PositiveInfinity };

        /// <summary>
        /// Offers one candidate to the tick's world pick and keeps the nearest one that passed
        /// <see cref="PassesWorldFilter"/>. A failing candidate, or a distance that is negative,
        /// NaN or infinite, never wins; on a tie the earlier candidate stays. True when this
        /// candidate is now the pick. The pick is the tick's only world contact.
        /// </summary>
        internal static bool ConsiderWorldCandidate(ref ChainsawWorldPick pick, int index, bool passes, float distance)
        {
            if (!passes || !(distance >= 0f) || float.IsInfinity(distance))
                return false;
            if (pick.Index >= 0 && !(distance < pick.Distance))
                return false;

            pick.Index = index;
            pick.Distance = distance;
            return true;
        }

        /// <summary>The pick touches or enters its surface (distance 0). No later candidate can be
        /// nearer and a tie keeps the earlier one, so the scan can stop.</summary>
        internal static bool IsFinalWorldPick(in ChainsawWorldPick pick) =>
            pick.Index >= 0 && pick.Distance <= 0f;

        /// <summary>Whether the tick's pick is a contact: its surface point lies within
        /// <see cref="WorldContactToleranceMetres"/> of the bar's axis (that distance included).
        /// A nearer surface in the capsule that the bar does not reach draws, sounds and alerts nothing.</summary>
        internal static bool IsWorldContactPick(in ChainsawWorldPick pick) =>
            pick.Index >= 0 && pick.Distance >= 0f && pick.Distance <= WorldContactToleranceMetres;

        /// <summary>
        /// Whether a candidate whose surface can be no nearer to the bar than
        /// <paramref name="lowerBound"/> (<see cref="SegmentBoxDistanceLowerBound"/> of its bounds)
        /// could still become an applied pick. False when the bound is beyond
        /// <see cref="WorldContactToleranceMetres"/> (never a contact) or not nearer than the current
        /// pick (a tie keeps the earlier one), so the caller skips the surface-point work. A NaN
        /// bound proves nothing, so that candidate is examined.
        /// </summary>
        internal static bool WorldCandidateCanWin(in ChainsawWorldPick pick, float lowerBound) =>
            !(lowerBound > WorldContactToleranceMetres) && (pick.Index < 0 || !(lowerBound >= pick.Distance));

        /// <summary>
        /// A lower bound on the distance from the bar (segment a to b) to an axis-aligned box. The
        /// bar is cut into <see cref="WorldBoundsPieces"/> pieces; each piece's own box is compared
        /// with the box axis by axis (two boxes are never farther apart than any point of one is
        /// from any point of the other), and the nearest piece wins. It is 0 when a piece's box
        /// meets the box, exact when the bar runs along a world axis, and never above the true
        /// distance; a NaN coordinate counts as overlapping on its axis, so it only lowers the
        /// bound (an all-NaN bar gives 0). A collider's bounds contain its surface, so a surface is
        /// never nearer than this.
        /// </summary>
        internal static float SegmentBoxDistanceLowerBound(
            float ax, float ay, float az, float bx, float by, float bz,
            float minX, float minY, float minZ, float maxX, float maxY, float maxZ)
        {
            float best = float.PositiveInfinity;
            for (int k = 0; k < WorldBoundsPieces; k++)
            {
                float t0 = (float)k / WorldBoundsPieces;
                float t1 = (float)(k + 1) / WorldBoundsPieces;
                float gx = AxisGap(ax + (bx - ax) * t0, ax + (bx - ax) * t1, minX, maxX);
                float gy = AxisGap(ay + (by - ay) * t0, ay + (by - ay) * t1, minY, maxY);
                float gz = AxisGap(az + (bz - az) * t0, az + (bz - az) * t1, minZ, maxZ);
                float squared = gx * gx + gy * gy + gz * gz;
                if (squared < best)
                    best = squared;
            }

            return (float)Math.Sqrt(best);
        }

        /// <summary>The gap between the interval <paramref name="p0"/>..<paramref name="p1"/> (either
        /// order) and [<paramref name="min"/>, <paramref name="max"/>]; 0 when they overlap or both
        /// ends are NaN (a NaN bar coordinate makes both NaN).</summary>
        private static float AxisGap(float p0, float p1, float min, float max)
        {
            float lo = p0 < p1 ? p0 : p1;
            float hi = p0 < p1 ? p1 : p0;
            if (hi < min)
                return min - hi;
            if (lo > max)
                return lo - max;
            return 0f;
        }

        /// <summary>
        /// The bar's (segment a to b) nearest approach to a convex shape. The distance from a bar
        /// point to a convex shape is convex along the bar, so a golden-section search over the
        /// bar finds its minimum whatever the angle between the bar and the face: both ends first
        /// (a bar end on or inside the shape reads 0 at once, and a bar running at a face ends
        /// nearest it), then the search narrows until its bracket spans no more than
        /// <see cref="ConvexSearchStopMetres"/> of bar. The gap is never below the true distance
        /// (it is a real bar point's distance) and never above it by more than that bracket; a 0
        /// ends the search. Alternating closest points instead shrinks the gap only by the squared
        /// cosine of that angle per round, so against an oblique face it stops short of a touch.
        /// </summary>
        internal static ChainsawConvexGap ConvexBarGap<TShape>(
            ref TShape shape, float ax, float ay, float az, float bx, float by, float bz)
            where TShape : struct, IChainsawConvexShape
        {
            var best = new ChainsawConvexGap { Gap = float.PositiveInfinity };
            float dx = bx - ax, dy = by - ay, dz = bz - az;
            ConvexGapAt(ref shape, ax, ay, az, dx, dy, dz, 0f, ref best);
            if (!(best.Gap > 0f))
                return best;
            ConvexGapAt(ref shape, ax, ay, az, dx, dy, dz, 1f, ref best);
            float length = (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (!(best.Gap > 0f) || !(length > 1e-6f) || float.IsInfinity(length))
                return best;

            float lo = 0f, hi = 1f;
            float t1 = hi - GoldenRatio * (hi - lo), t2 = lo + GoldenRatio * (hi - lo);
            float f1 = ConvexGapAt(ref shape, ax, ay, az, dx, dy, dz, t1, ref best);
            float f2 = ConvexGapAt(ref shape, ax, ay, az, dx, dy, dz, t2, ref best);
            for (int k = 0; k < ConvexSearchMaxSteps && best.Gap > 0f && (hi - lo) * length > ConvexSearchStopMetres; k++)
            {
                if (f1 <= f2)
                {
                    hi = t2;
                    t2 = t1;
                    f2 = f1;
                    t1 = hi - GoldenRatio * (hi - lo);
                    f1 = ConvexGapAt(ref shape, ax, ay, az, dx, dy, dz, t1, ref best);
                }
                else
                {
                    lo = t1;
                    t1 = t2;
                    f1 = f2;
                    t2 = lo + GoldenRatio * (hi - lo);
                    f2 = ConvexGapAt(ref shape, ax, ay, az, dx, dy, dz, t2, ref best);
                }
            }

            return best;
        }

        /// <summary>The gap from the bar point at <paramref name="t"/> (0 at a, 1 at b) to the
        /// shape, kept in <paramref name="best"/> when it is the smallest yet.</summary>
        private static float ConvexGapAt<TShape>(
            ref TShape shape, float ax, float ay, float az, float dx, float dy, float dz, float t, ref ChainsawConvexGap best)
            where TShape : struct, IChainsawConvexShape
        {
            float px = ax + dx * t, py = ay + dy * t, pz = az + dz * t;
            shape.ClosestPoint(px, py, pz, out float sx, out float sy, out float sz);
            float gx = px - sx, gy = py - sy, gz = pz - sz;
            float gap = (float)Math.Sqrt(gx * gx + gy * gy + gz * gz);
            if (gap < best.Gap)
            {
                best.BarX = px;
                best.BarY = py;
                best.BarZ = pz;
                best.SurfaceX = sx;
                best.SurfaceY = sy;
                best.SurfaceZ = sz;
                best.Gap = gap;
                best.T = t;
            }

            return gap;
        }

        /// <summary>
        /// Where the bar (segment a to b) first touches a convex shape, else its nearest approach
        /// (#675 W8-C1: the host cut's creature and player contact). The nearest approach is
        /// <see cref="ConvexBarGap{TShape}"/>'s. When its gap is within
        /// <see cref="ConvexTouchEpsilonMetres"/> the bar touches or enters the shape, and the answer
        /// is the first bar point from a as close as that, within
        /// <see cref="ConvexTouchSlackMetres"/>: the gap is convex along the bar, so between a and
        /// the nearest approach it never rises, and a bisection over that stretch finds where it
        /// first drops to that level, to within <see cref="ConvexSearchStopMetres"/> of bar, in at
        /// most <see cref="ConvexSearchMaxSteps"/> steps (a itself when it is already that close).
        /// A bar entering the shape thus reads where it enters, one lying along a face its
        /// shallowest point there, one passing a rounded body its tangent point. Otherwise the
        /// nearest approach stands. The surface fields are the shape's point nearest the chosen bar
        /// point (that point itself when it is inside); the gap is infinite when no query gave a
        /// finite one. Alternating closest points from the bar to the shape and back instead
        /// settles on a point of the shape that need not be where the bar enters, deeper or
        /// shallower along the view, which can flip the contact-depth gate.
        /// </summary>
        internal static ChainsawConvexGap ConvexBarFirstTouch<TShape>(
            ref TShape shape, float ax, float ay, float az, float bx, float by, float bz)
            where TShape : struct, IChainsawConvexShape
        {
            ChainsawConvexGap nearest = ConvexBarGap(ref shape, ax, ay, az, bx, by, bz);
            if (!(nearest.Gap <= ConvexTouchEpsilonMetres) || !(nearest.T > 0f))
                return nearest;

            float dx = bx - ax, dy = by - ay, dz = bz - az;
            float level = nearest.Gap + ConvexTouchSlackMetres;
            var touch = new ChainsawConvexGap { Gap = float.PositiveInfinity };
            if (ConvexGapAt(ref shape, ax, ay, az, dx, dy, dz, 0f, ref touch) <= level)
                return touch;

            float length = (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
            touch = nearest;
            float lo = 0f, hi = nearest.T;
            for (int k = 0; k < ConvexSearchMaxSteps && (hi - lo) * length > ConvexSearchStopMetres; k++)
            {
                float mid = (lo + hi) * 0.5f;
                var probe = new ChainsawConvexGap { Gap = float.PositiveInfinity };
                if (ConvexGapAt(ref shape, ax, ay, az, dx, dy, dz, mid, ref probe) <= level)
                {
                    hi = mid;
                    touch = probe;
                }
                else
                {
                    lo = mid;
                }
            }

            return touch;
        }

        /// <summary>
        /// Whether this tick's world contact makes an AI noise, for a tick that has one: the first
        /// contact does, then one per <see cref="WorldNoiseIntervalSeconds"/> while the contact
        /// continues. A contact unseen for <see cref="FirstContactGapTicks"/> tick intervals has
        /// ended (<see cref="IsFirstContact"/>), so the next one is first again and the cadence
        /// restarts from it.
        /// </summary>
        internal static bool ShouldMakeWorldNoise(ref ChainsawWorldNoise noise, float now, float interval)
        {
            bool first = IsFirstContact(noise.Touching, noise.LastContactAt, now, interval);
            noise.Touching = true;
            noise.LastContactAt = now;
            if (!first && now < noise.NextNoiseAt)
                return false;

            noise.NextNoiseAt = now + WorldNoiseIntervalSeconds;
            return true;
        }


        /// <summary>
        /// The State v3 reader's sanitiser for the server's <c>Cut Interval Seconds</c> (#675 W8-C3):
        /// held to the config range [<see cref="MinTickIntervalSeconds"/>,
        /// <see cref="MaxTickIntervalSeconds"/>], so a negative value is the floor and an oversized
        /// one the ceiling; NaN or infinite is unknown (<see cref="UnknownHostCutIntervalSeconds"/>).
        /// The rest of the State is judged on its own, so a bad interval never drops the meter.
        /// </summary>
        internal static float SanitizeHostCutInterval(float seconds) =>
            SanitizeSeconds(seconds, MinTickIntervalSeconds, MaxTickIntervalSeconds, UnknownHostCutIntervalSeconds);

        /// <summary>
        /// The cut interval a peer sizes one saw's contact holds by (#675 W8-C3): the cutting bog's
        /// release, the cut sound, the spray and the bite. The server's own
        /// <paramref name="ownSeconds"/> on the server, which decides the ticks; on a client the
        /// server's from its last State (<paramref name="receivedSeconds"/>, already sanitised and
        /// <see cref="UnknownHostCutIntervalSeconds"/> until a State v3 says it), never the client's
        /// own key.
        /// </summary>
        internal static float ResolveHostCutInterval(bool isServer, float ownSeconds, float receivedSeconds) =>
            isServer ? ownSeconds : receivedSeconds;

        /// <summary>
        /// The host's decision whether one applied world contact leaves a mark (#722): a new contact
        /// (<see cref="IsNewWorldMarkContact"/>) always does; a continuing one only once its point is
        /// at least <see cref="WorldMarkSpacingMetres"/> from the last mark's. Clients follow the
        /// flag the host sends and never decide this themselves. A NaN distance proves nothing and an
        /// infinite one means no mark yet (the driver's reset value), so both leave a mark.
        /// </summary>
        internal static bool ShouldLeaveWorldMark(bool newContact, float distanceSqFromLastMark) =>
            newContact || !(distanceSqFromLastMark < WorldMarkSpacingMetres * WorldMarkSpacingMetres);

        /// <summary>What a world contact draws (#722): the chainsaw's mark kind
        /// (<see cref="ChainsawContactRules.WorldContactKind"/>) when the host flagged it to leave a
        /// mark, else a plain melee contact (the burst and the surface clip only).</summary>
        internal static WeaponWorldContactKind WorldContactDrawKind(byte flags) =>
            (flags & ChainsawContactWire.FlagMark) != 0 ? ChainsawContactRules.WorldContactKind : WeaponWorldContactKind.Melee;

        /// <summary>A byte that names a <see cref="WeaponWorldImpactFamily"/> member. A switch
        /// rather than <c>Enum.IsDefined</c>, which boxes on every message.</summary>
        internal static bool IsWorldFamily(byte family)
        {
            switch ((WeaponWorldImpactFamily)family)
            {
                case WeaponWorldImpactFamily.Default:
                case WeaponWorldImpactFamily.Metal:
                case WeaponWorldImpactFamily.Wood:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// How far to pull a point back along the unit direction (<paramref name="dirX"/>,
        /// <paramref name="dirY"/>, <paramref name="dirZ"/>) until it reaches the plane through the
        /// eye perpendicular to that direction: clamp(dot(point - eye, dir), 0,
        /// <paramref name="maxBack"/>). A point already behind the eye plane is not moved; a
        /// non-positive cap or any non-finite input gives 0. The world contact probe and the wall
        /// tilt start their rays there (#531 P4/P5): a ray cannot hit a face it starts behind, and
        /// pressed against a wall the bar's base already is.
        /// </summary>
        internal static float PullBackToEyePlane(
            float px, float py, float pz,
            float dirX, float dirY, float dirZ,
            float eyeX, float eyeY, float eyeZ,
            float maxBack)
        {
            float along = (px - eyeX) * dirX + (py - eyeY) * dirY + (pz - eyeZ) * dirZ;
            if (!IsFinite(along) || !IsFinite(maxBack) || !(along > 0f) || !(maxBack > 0f))
                return 0f;
            return along < maxBack ? along : maxBack;
        }

        /// <summary>
        /// The world contact's layer mask (#531 P5): <paramref name="vanillaMask"/> (vanilla's
        /// <c>collidersAndRoomMaskAndDefault</c>) plus the Room and Colliders layers, so the ship's
        /// hull and an interior's walls are in it whatever the vanilla value holds. A layer index
        /// outside 0..31 (-1 is <c>LayerMask.NameToLayer</c>'s "not found") adds nothing.
        /// </summary>
        internal static int WorldContactLayerMask(int vanillaMask, int roomLayer, int collidersLayer) =>
            vanillaMask | LayerBit(roomLayer) | LayerBit(collidersLayer);

        /// <summary>Whether <paramref name="layer"/> is in <paramref name="mask"/>; false for an
        /// index outside 0..31.</summary>
        internal static bool LayerInMask(int layer, int mask) =>
            (mask & LayerBit(layer)) != 0;

        /// <summary>
        /// Whether an applied world contact is new to the contact log (#531 P5), so it is logged
        /// once rather than every tick: the collider differs from the last contact's, the last
        /// contact (on any collider) was more than <see cref="WorldContactLogGapSeconds"/> ago, or
        /// there was none (<paramref name="lastContactTime"/> non-finite or negative).
        /// </summary>
        internal static bool IsNewWorldContact(int colliderId, int lastColliderId, float now, float lastContactTime)
        {
            if (!IsFinite(lastContactTime) || lastContactTime < 0f)
                return true;
            return colliderId != lastColliderId || now - lastContactTime > WorldContactLogGapSeconds;
        }

        /// <summary>
        /// How long a world contact may go unseen and still continue for the mark decision (#722):
        /// max(<see cref="WorldContactLogGapSeconds"/>, <see cref="FirstContactGapTicks"/> tick
        /// intervals), the tick interval floored at <see cref="MinTickIntervalSeconds"/> (NaN takes
        /// the floor): the AI noise's 2.5-tick gap (<see cref="IsFirstContact"/>), floored at the
        /// contact log's 0.5 s (strict &gt;, like the log). At the default 0.75 s interval that is
        /// 1.875 s, so a held bar's 0.75 s ticks continue one contact; at a configured 1 s or 2 s it
        /// is 2.5 s or 5 s, where the log's fixed 0.5 s would make every tick new.
        /// </summary>
        internal static float WorldMarkContactGapSeconds(float interval)
        {
            float ticks = EffectiveTickInterval(interval) * FirstContactGapTicks;
            return ticks > WorldContactLogGapSeconds ? ticks : WorldContactLogGapSeconds;
        }

        /// <summary>
        /// Whether an applied world contact is new for the mark decision
        /// (<see cref="ShouldLeaveWorldMark"/>, #722): the collider differs from the last contact's,
        /// the last contact was more than <see cref="WorldMarkContactGapSeconds"/> ago, or there was
        /// none (<paramref name="lastContactTime"/> non-finite or negative). The contact log keeps
        /// its own <see cref="IsNewWorldContact"/>.
        /// </summary>
        internal static bool IsNewWorldMarkContact(int colliderId, int lastColliderId, float now, float lastContactTime, float interval)
        {
            if (!IsFinite(lastContactTime) || lastContactTime < 0f)
                return true;
            return colliderId != lastColliderId || now - lastContactTime > WorldMarkContactGapSeconds(interval);
        }

        /// <summary>
        /// A world contact's family (#531 P5), in precedence order: a surface tag that names a
        /// family (Metal or Wood) wins; an unknown tag on a ship collider is Metal (the ship's hull
        /// is metal, and an untagged hull face would otherwise draw concrete); a metal hazard (a
        /// turret or a mine) is Metal; everything else is Default. A known tag that names no family
        /// (Concrete, Carpet) stays Default on the ship.
        /// </summary>
        internal static WeaponWorldImpactFamily ResolveWorldFamily(
            WeaponWorldImpactFamily tagFamily, bool surfaceKnown, bool shipCollider, bool metalHazard)
        {
            if (tagFamily == WeaponWorldImpactFamily.Metal || tagFamily == WeaponWorldImpactFamily.Wood)
                return tagFamily;
            if (!surfaceKnown && shipCollider)
                return WeaponWorldImpactFamily.Metal;
            return metalHazard ? WeaponWorldImpactFamily.Metal : WeaponWorldImpactFamily.Default;
        }

        /// <summary>Only the Metal family throws sparks.</summary>
        internal static bool ThrowsSparks(WeaponWorldImpactFamily family) =>
            family == WeaponWorldImpactFamily.Metal;

        /// <summary>The contact log's family name: Metal "metal", Wood "wood", Default "concrete"
        /// when the surface is known and "other" when it is not. Literals only, so naming a
        /// family allocates nothing.</summary>
        internal static string WorldFamilyLogName(WeaponWorldImpactFamily family, bool surfaceKnown)
        {
            switch (family)
            {
                case WeaponWorldImpactFamily.Metal:
                    return "metal";
                case WeaponWorldImpactFamily.Wood:
                    return "wood";
                default:
                    return surfaceKnown ? "concrete" : "other";
            }
        }

        // ---- W9-B first-person wall lift (#765) ----

        /// <summary>The lift's ceiling: <see cref="WallLiftRevMaxDegrees"/> while
        /// <paramref name="revving"/>, else <see cref="WallLiftMaxDegrees"/> (#765 W9-B).</summary>
        internal static float WallLiftCapDegrees(bool revving) =>
            revving ? WallLiftRevMaxDegrees : WallLiftMaxDegrees;

        /// <summary>Whether a current lift counts as lifted for the hysteresis: finite and above
        /// <see cref="WallLiftLiftedDegrees"/> (#765 W9-B).</summary>
        internal static bool IsWallLifted(float currentDegrees) =>
            IsFinite(currentDegrees) && currentDegrees > WallLiftLiftedDegrees;

        /// <summary>The clearance the lifted tip keeps from the hit plane:
        /// <see cref="WallLiftClearanceMetres"/>, plus <see cref="WallLiftHysteresisMetres"/> while
        /// <paramref name="lifted"/> (#765 W9-B).</summary>
        internal static float WallLiftClearanceFor(bool lifted) =>
            lifted ? WallLiftClearanceMetres + WallLiftHysteresisMetres : WallLiftClearanceMetres;

        /// <summary>How far the lift's probes reach past the bar's base: the bar's length plus
        /// <see cref="WallLiftClearanceFor"/> (#765 W9-B). A non-finite or negative
        /// <paramref name="barLengthMetres"/> takes <see cref="FpBarWorldLengthMetres"/>.</summary>
        internal static float WallLiftProbeReachMetres(float barLengthMetres, bool lifted)
        {
            float bar = IsFinite(barLengthMetres) && barLengthMetres >= 0f ? barLengthMetres : FpBarWorldLengthMetres;
            return bar + WallLiftClearanceFor(lifted);
        }

        /// <summary>The height gain over the rest pose a cap-limited lift must beat (#765 W9-B): a
        /// tie or a rounding-level gain (a side wall whose normal lies along the axis) stays level.</summary>
        private const double WallLiftTieMetres = 1e-6;

        /// <summary>
        /// The smallest lift, degrees, that keeps the bar's tip <paramref name="clearanceMetres"/>
        /// in front of the hit plane (#765 W9-B). The tip at REST turns about the unit axis through
        /// the pivot (hand.R) by the right-hand rule, a positive angle lifting it (first person
        /// passes -camera.right). With v = tip - pivot, a the axis and n the plane's normal, the
        /// tip's height over the plane after a turn of θ is
        /// f(θ) = n·(pivot - hit) + (n·a)(a·v) + cosθ·[n·v - (n·a)(a·v)] + sinθ·[n·(a×v)]
        /// (Rodrigues). Returns 0 when the rest tip already clears; the smallest θ in
        /// [0, <paramref name="capDegrees"/>] with f(θ) ≥ clearance when one exists; otherwise the
        /// θ in [0, cap] that keeps the tip farthest out (the best the cap allows; a gain within
        /// <see cref="WallLiftTieMetres"/> of the rest pose stays at 0). Any non-finite
        /// input, a zero-length axis or normal, or a cap that is not positive gives 0. The result is
        /// always finite and within [0, cap]; nothing is allocated.
        /// </summary>
        internal static float SolveLiftDegrees(
            float pivotX, float pivotY, float pivotZ,
            float tipX, float tipY, float tipZ,
            float axisX, float axisY, float axisZ,
            float hitX, float hitY, float hitZ,
            float normalX, float normalY, float normalZ,
            float clearanceMetres, float capDegrees)
        {
            if (!IsFinite(pivotX) || !IsFinite(pivotY) || !IsFinite(pivotZ)
                || !IsFinite(tipX) || !IsFinite(tipY) || !IsFinite(tipZ)
                || !IsFinite(axisX) || !IsFinite(axisY) || !IsFinite(axisZ)
                || !IsFinite(hitX) || !IsFinite(hitY) || !IsFinite(hitZ)
                || !IsFinite(normalX) || !IsFinite(normalY) || !IsFinite(normalZ)
                || !IsFinite(clearanceMetres) || !IsFinite(capDegrees) || !(capDegrees > 0f))
                return 0f;

            double ax = axisX, ay = axisY, az = axisZ;
            double axisLength = Math.Sqrt(ax * ax + ay * ay + az * az);
            double nx = normalX, ny = normalY, nz = normalZ;
            double normalLength = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (!(axisLength > 1e-6) || !(normalLength > 1e-6) || double.IsInfinity(axisLength) || double.IsInfinity(normalLength))
                return 0f;
            ax /= axisLength; ay /= axisLength; az /= axisLength;
            nx /= normalLength; ny /= normalLength; nz /= normalLength;

            double vx = (double)tipX - pivotX, vy = (double)tipY - pivotY, vz = (double)tipZ - pivotZ;
            double na = nx * ax + ny * ay + nz * az;
            double av = ax * vx + ay * vy + az * vz;
            double crossX = ay * vz - az * vy, crossY = az * vx - ax * vz, crossZ = ax * vy - ay * vx;
            double c = nx * ((double)pivotX - hitX) + ny * ((double)pivotY - hitY) + nz * ((double)pivotZ - hitZ) + na * av;
            double a = nx * vx + ny * vy + nz * vz - na * av;
            double b = nx * crossX + ny * crossY + nz * crossZ;
            double clearance = clearanceMetres;
            double capRadians = capDegrees * (Math.PI / 180.0);
            const double TwoPi = 2.0 * Math.PI;

            if (c + a >= clearance)
                return 0f;

            // f(θ) = c + r·cos(θ - φ): it reaches the clearance on the arc |θ - φ| ≤ acos((clearance - c) / r).
            // θ = 0 is off that arc, so the first angle on it going up from 0 is the arc's start.
            double r = Math.Sqrt(a * a + b * b);
            double phi = Math.Atan2(b, a);
            if (phi < 0.0)
                phi += TwoPi;
            if (r > 1e-12)
            {
                double k = (clearance - c) / r;
                if (k <= 1.0)
                {
                    double first = phi - Math.Acos(k < -1.0 ? -1.0 : k);
                    if (first < 0.0)
                        first += TwoPi;
                    if (first >= TwoPi - 1e-9)
                        first = 0.0;
                    if (first <= capRadians)
                        return LiftRadiansToDegrees(first, capDegrees);
                }
            }

            // Out of reach within the cap: the angle in [0, cap] that keeps the tip farthest out.
            // φ is f's maximum, so it wins when the cap allows it; otherwise the better end. A gain
            // over the rest pose within WallLiftTieMetres is a tie and stays level.
            double best = 0.0, bestHeight = c + a + WallLiftTieMetres;
            if (phi <= capRadians)
            {
                if (c + r > bestHeight)
                    best = phi;
            }
            else if (c + a * Math.Cos(capRadians) + b * Math.Sin(capRadians) > bestHeight)
            {
                best = capRadians;
            }
            return LiftRadiansToDegrees(best, capDegrees);
        }

        /// <summary>
        /// One frame of the wall lift (#765 W9-B): an exponential approach to the target held to
        /// [0, cap], rising at <see cref="WallLiftRiseRatePerSecond"/> and falling at
        /// <see cref="WallLiftFallRatePerSecond"/>: current + (target - current) * (1 - exp(-rate * dt)),
        /// frame-rate independent. The result is held to [0, <see cref="WallLiftCapDegrees"/>] (a hard
        /// clamp, so an Idle lift drops to the Rev cap the frame Rev starts). A NaN target is 0; a
        /// non-finite <paramref name="current"/> restarts from the clamped target; a
        /// <paramref name="deltaTime"/> that is not positive or not finite leaves the clamped current.
        /// </summary>
        internal static float StepWallLift(float current, float target, float deltaTime, bool revving)
        {
            float cap = WallLiftCapDegrees(revving);
            float t = ClampWallLift(target, cap);
            if (!IsFinite(current))
                return t;
            float c = ClampWallLift(current, cap);
            if (!(deltaTime > 0f) || float.IsInfinity(deltaTime))
                return c;

            float rate = t > c ? WallLiftRiseRatePerSecond : WallLiftFallRatePerSecond;
            float blend = 1f - (float)Math.Exp(-rate * deltaTime);
            return ClampWallLift(c + (t - c) * blend, cap);
        }

        /// <summary>The lift as a fraction of the Idle cap, clamp01(degrees /
        /// <see cref="WallLiftMaxDegrees"/>); NaN is 0 (#765 W9-B). A full revving lift
        /// (<see cref="WallLiftRevMaxDegrees"/>) is 35/45, about 0.778, so the third person, which
        /// scales the byte back by <see cref="WallLiftMaxDegrees"/>, shows the revving cap the first
        /// person does.</summary>
        internal static float WallLiftFraction(float degrees) =>
            Clamp01(degrees / WallLiftMaxDegrees);

        /// <summary>The lift fraction as its wire byte: round(clamp01(fraction) * 255), NaN 0 (#765 W9-B).</summary>
        internal static byte QuantizeLift(float fraction) =>
            (byte)(Clamp01(fraction) * 255f + 0.5f);

        /// <summary>The wire byte back to a lift fraction, value / 255 (#765 W9-B).</summary>
        internal static float DequantizeLift(byte value) => value / 255f;

        /// <summary>
        /// Whether the lift goes on the wire now (#765 W9-B): the send gate is open
        /// (<paramref name="now"/> ≥ <paramref name="nextSendAt"/>, both finite), the byte changed,
        /// and it moved at least <see cref="LiftSendStepUnits"/> or reached either end (0 or 255), so
        /// a settled lift always ends exactly level or exactly at the cap.
        /// </summary>
        internal static bool ShouldSendLift(byte current, byte lastSent, float now, float nextSendAt)
        {
            if (!IsFinite(now) || !IsFinite(nextSendAt) || now < nextSendAt || current == lastSent)
                return false;
            int step = current > lastSent ? current - lastSent : lastSent - current;
            return step >= LiftSendStepUnits || current == 0 || current == byte.MaxValue;
        }

        /// <summary>Radians to degrees, held to [0, <paramref name="capDegrees"/>].</summary>
        private static float LiftRadiansToDegrees(double radians, float capDegrees)
        {
            float degrees = (float)(radians * (180.0 / Math.PI));
            if (!(degrees > 0f))
                return 0f;
            return degrees > capDegrees ? capDegrees : degrees;
        }

        /// <summary>[0, <paramref name="cap"/>], with NaN taking 0.</summary>
        private static float ClampWallLift(float degrees, float cap)
        {
            if (!(degrees > 0f))
                return 0f;
            return degrees > cap ? cap : degrees;
        }

        /// <summary>
        /// Whether the holder takes a server snapshot whole. True once the server has processed
        /// the holder's newest request (the ack is at or past it, compared across the 16-bit
        /// wrap), or once the holder has waited <see cref="OwnerPendingTimeoutSeconds"/>.
        /// Otherwise the snapshot predates the request and would undo a prediction the server has
        /// simply not seen yet.
        /// </summary>
        internal static bool OwnerAcceptsServer(ushort localSeq, ushort ackSeq, float pendingSeconds) =>
            unchecked((short)(ackSeq - localSeq)) >= 0 || pendingSeconds >= OwnerPendingTimeoutSeconds;

        /// <summary>
        /// Applies a server snapshot. Everyone but a holder with a pending prediction takes it
        /// whole. That holder keeps its predicted Revving, Pulling, PullElapsed, PullWillFail and
        /// PullSerial and takes only the values the server alone owns (meter, budget, pull
        /// duration, FailPossible, Bloody, ack, start pulls and pulls to start).
        /// </summary>
        internal static void ApplySnapshot(ref ChainsawState local, in ChainsawState snapshot, bool ownerPredicting, bool ownerAccepts)
        {
            if (!ownerPredicting || ownerAccepts)
            {
                local = snapshot;
                return;
            }

            local.MeterSeconds = snapshot.MeterSeconds;
            local.BudgetSeconds = snapshot.BudgetSeconds;
            local.PullDuration = snapshot.PullDuration;
            local.FailPossible = snapshot.FailPossible;
            local.Bloody = snapshot.Bloody;
            local.AckSeq = snapshot.AckSeq;
            local.StartPulls = snapshot.StartPulls;
            local.PullsToStart = snapshot.PullsToStart;
        }

        /// <summary>
        /// The holder's rev key, polled every frame: <paramref name="want"/> is whether it is held.
        /// When it changes the local Revving (and the saw can rev, for a start), the rev shows at
        /// once, <paramref name="localSeq"/> moves on and the caller sends a Rev request with it.
        /// None means nothing to send: no change, a pull running, an unstarted saw or an empty
        /// meter (so a held rev key on a stalled saw sends nothing).
        /// </summary>
        internal static ChainsawEvents OwnerPredictRev(ref ChainsawState s, bool want, ref ushort localSeq)
        {
            if (s.Revving == want)
                return ChainsawEvents.None;
            if (want && !CanRev(s))
                return ChainsawEvents.None;

            s.Revving = want;
            localSeq = unchecked((ushort)(localSeq + 1));
            return want ? ChainsawEvents.RevStarted : ChainsawEvents.RevStopped;
        }

        /// <summary>
        /// The holder's R: starts the pull locally (stopping any rev) and moves
        /// <paramref name="localSeq"/> on; the caller sends a Pull request with it. The outcome is
        /// unknown here, so PullWillFail is false until the acked snapshot brings the server's
        /// roll. Returns PullStarted, or None while a pull is already running or on a started saw
        /// with a full meter (nothing to top up: the server would answer
        /// <see cref="ChainsawVerdict.Running"/>). A started saw below a full meter takes a top-up
        /// pull (#765 W10-5), an unstarted one a start pull. A started saw whose meter reads empty
        /// here may have stalled on the server (its stall State, which unstarts it, may still be on
        /// its way), so R is never swallowed: the server takes the pull as a start pull if it has
        /// stalled and as a top-up if not. The start pulls and the meter are never predicted.
        /// </summary>
        internal static ChainsawEvents OwnerPredictPull(ref ChainsawState s, ref ushort localSeq)
        {
            if (s.Pulling || (IsStarted(s) && s.MeterSeconds >= s.BudgetSeconds))
                return ChainsawEvents.None;

            s.Revving = false;
            s.Pulling = true;
            s.PullElapsed = 0f;
            s.PullWillFail = false;
            s.PullSerial = unchecked((ushort)(s.PullSerial + 1));
            localSeq = unchecked((ushort)(localSeq + 1));
            return ChainsawEvents.PullStarted;
        }

        /// <summary>
        /// The engine loop: nothing unless equipped (held, not pocketed, holder alive; a dropped
        /// running saw is silent on the floor and keeps its meter); nothing until the saw is
        /// started (no idle loop while pulls are still owed; a start pull's sound covers it) or at
        /// an empty meter (Running into an empty meter is the presentation's stall cue); the
        /// running loop while revving; else idle, through a top-up pull too (#765 W10-5: its pull
        /// sound plays over the idle loop, with no stop or start cue).
        /// </summary>
        internal static ChainsawEngineSound ResolveEngineSound(in ChainsawState s, bool equipped)
        {
            if (!equipped || !IsStarted(s) || s.MeterSeconds <= 0f)
                return ChainsawEngineSound.Off;
            return s.Revving ? ChainsawEngineSound.Running : ChainsawEngineSound.Idle;
        }

        /// <summary>
        /// Whether this frame starts a pull on this peer's presentation: the state is pulling
        /// under a <see cref="ChainsawState.PullSerial"/> other than <paramref name="lastSerial"/>,
        /// the last one this peer presented, on a frame this peer can trust
        /// (<paramref name="frameKnown"/>: server-backed, or the local holder's own prediction),
        /// measured from a baseline (<see cref="StepPullPresentation"/>). One edge per pull on the
        /// holder (at its prediction) and on every observer (when the State lands); it drives the
        /// first- and third-person pull gestures and the world prop's <c>Pull</c> trigger.
        /// </summary>
        internal static bool IsPullStartEdge(bool baselineKnown, ushort lastSerial, bool frameKnown, bool pulling, ushort serial) =>
            baselineKnown && frameKnown && pulling && serial != lastSerial;

        /// <summary>
        /// One frame of the presentation's pull bookkeeping; true when this frame presents a pull
        /// start (<see cref="IsPullStartEdge"/>). The pull sound is decided after it, against
        /// <see cref="ChainsawPullPresentation.SoundSerial"/> (<see cref="ShouldPlayPullSound"/>,
        /// only once <see cref="ChainsawPullPresentation.Baseline"/> is set).
        /// <list type="bullet">
        /// <item>Baseline: an observer adopts the state's serial on its first server-backed frame
        /// (<paramref name="stateKnown"/>), so a late joiner whose first State is mid-pull, or a
        /// client whose spawn default is replaced by its first State, never presents a pull it did
        /// not see start. The local holder adopts it at once (<paramref name="localHolder"/>), so a
        /// pull it predicts before its first State still shows and sounds.</item>
        /// <item>That holder baseline is provisional: its spawn default's serial may not be the
        /// server's. On the first server-backed frame with no prediction pending
        /// (<paramref name="ownerPending"/>) a pull it is still presenting
        /// (<paramref name="wasPulling"/> and <paramref name="pulling"/>) carries on under the
        /// server's serial instead of starting again, and its sound is not replayed if it has
        /// played (with a fail chance it waited for the roll, so it plays now).</item>
        /// <item>A serial below a presented one (a rejected prediction rolled back) rewinds it, so
        /// the server's next real pull is not taken for one already presented.</item>
        /// </list>
        /// </summary>
        internal static bool StepPullPresentation(
            ref ChainsawPullPresentation p, bool stateKnown, bool localHolder, bool ownerPending,
            bool wasPulling, bool pulling, ushort serial)
        {
            bool frameKnown = stateKnown || localHolder;
            if (!p.Baseline)
            {
                if (!frameKnown)
                    return false;

                p.Baseline = true;
                p.Provisional = !stateKnown;
                p.StartSerial = serial;
                p.SoundSerial = serial;
                return false;
            }

            if (unchecked((short)(serial - p.StartSerial)) < 0)
                p.StartSerial = serial;
            if (unchecked((short)(serial - p.SoundSerial)) < 0)
                p.SoundSerial = serial;

            if (p.Provisional && stateKnown && !ownerPending)
            {
                p.Provisional = false;
                if (wasPulling && pulling)
                {
                    if (p.SoundSerial == p.StartSerial)
                        p.SoundSerial = serial;
                    p.StartSerial = serial;
                    return false;
                }
            }

            if (!IsPullStartEdge(p.Baseline, p.StartSerial, frameKnown, pulling, serial))
                return false;

            p.StartSerial = serial;
            return true;
        }

        /// <summary>
        /// Whether to play the pull sound now: once per pull (serial). A holder whose pull is not
        /// yet acked waits only when a failure is possible, because the sound (catch or fail)
        /// depends on the server's roll; with no fail chance it plays at once.
        /// </summary>
        internal static bool ShouldPlayPullSound(bool pulling, ushort pullSerial, ushort lastPlayedSerial, bool ownerPending, bool failPossible) =>
            pulling && pullSerial != lastPlayedSerial && (!ownerPending || !failPossible);

        /// <summary>
        /// The HUD readout. Pulling shows the pull's progress (Percent floored, so 100 only at the
        /// end; a top-up pull also carries the meter in MeterPercent); once that pull has run its
        /// length, will not fail and
        /// <paramref name="pullOutcomeKnown"/> (false only for a holder whose pull request is still
        /// unacked while a failure is possible), it shows what the server's completion will bring:
        /// the next count, Running full for the last start pull, or, for a top-up pull on a started
        /// saw (#765 W10-5), Running at the meter plus <see cref="PullTopUpSeconds"/> (capped at the
        /// budget). That is display only; the next acked snapshot replaces it. A started saw with
        /// meter shows the meter, Percent rounded up and never below 1, so a saw that can still rev
        /// never reads 0%. An unstarted saw shows Starting n/N, or Empty at no pull; a started saw
        /// whose meter reached 0 here has stalled (the server's State, which resets the count, is
        /// on its way) and shows Empty too.
        /// </summary>
        internal static ChainsawHudReadout ResolveHud(in ChainsawState s, bool pullOutcomeKnown)
        {
            int target = PullTarget(s);
            int pulls = Math.Min((int)s.StartPulls, target);
            var readout = new ChainsawHudReadout { PullsToStart = target, StartPulls = pulls };
            if (s.Pulling)
            {
                bool lands = PullRanItsLength(s) && !s.PullWillFail && pullOutcomeKnown;
                if (!lands)
                {
                    float progress = s.PullDuration > 0f ? Clamp01(s.PullElapsed / s.PullDuration) : 1f;
                    readout.State = ChainsawHudState.Pulling;
                    readout.Fill01 = progress;
                    readout.Percent = Math.Max(0, Math.Min(100, (int)Math.Floor(progress * 100f)));
                    if (pulls >= target)
                        readout.MeterPercent = RunningMeter(readout, s.MeterSeconds, s.BudgetSeconds).Percent;
                    return readout;
                }

                if (pulls >= target)
                    return RunningMeter(readout, Math.Min(s.MeterSeconds + PullTopUpSeconds(s), s.BudgetSeconds), s.BudgetSeconds);

                pulls = Math.Min(pulls + 1, target);
                readout.StartPulls = pulls;
                if (pulls >= target)
                {
                    readout.State = ChainsawHudState.Running;
                    readout.Fill01 = 1f;
                    readout.Percent = 100;
                    return readout;
                }

                return Starting(readout, pulls, target);
            }

            if (IsStarted(s))
            {
                if (s.MeterSeconds > 0f)
                    return RunningMeter(readout, s.MeterSeconds, s.BudgetSeconds);

                pulls = 0;
                readout.StartPulls = 0;
            }

            if (pulls > 0)
                return Starting(readout, pulls, target);

            readout.State = ChainsawHudState.Empty;
            readout.Fill01 = 0f;
            readout.Percent = 0;
            return readout;
        }

        /// <summary>The hotbar's pull answer for the held saw's readout: before the saw starts (Empty,
        /// Starting, or a start pull running) the start pulls landed out of the pulls needed; a running
        /// saw and a top-up pull on a started one answer nothing.</summary>
        internal static bool TryHotbarPull(in ChainsawHudReadout r, out int landed, out int needed)
        {
            bool unstarted = r.State != ChainsawHudState.Running && r.StartPulls < r.PullsToStart;
            landed = unstarted ? r.StartPulls : 0;
            needed = unstarted ? r.PullsToStart : 0;
            return unstarted;
        }

        /// <summary>The hotbar's meter answer for the held saw's readout: its percent (1 to 100) out of
        /// 100 while it runs, and the meter it keeps through a top-up pull
        /// (<see cref="ChainsawHudReadout.MeterPercent"/>); otherwise nothing.</summary>
        internal static bool TryHotbarMeter(in ChainsawHudReadout r, out int rounds, out int capacity)
        {
            bool running = r.State == ChainsawHudState.Running;
            bool meter = running || (r.State == ChainsawHudState.Pulling && r.StartPulls >= r.PullsToStart);
            rounds = !meter ? 0 : running ? r.Percent : r.MeterPercent;
            capacity = meter ? 100 : 0;
            return meter;
        }

        /// <summary>A Running readout of <paramref name="meterSeconds"/> over the budget: Percent
        /// rounded up and never below 1, so a saw that can still rev never reads 0%.</summary>
        private static ChainsawHudReadout RunningMeter(ChainsawHudReadout readout, float meterSeconds, float budgetSeconds)
        {
            float fill = budgetSeconds > 0f ? Clamp01(meterSeconds / budgetSeconds) : 1f;
            readout.State = ChainsawHudState.Running;
            readout.Fill01 = fill;
            readout.Percent = Math.Max(1, Math.Min(100, (int)Math.Ceiling(fill * 100f)));
            return readout;
        }

        /// <summary>The State message's flags byte.</summary>
        internal static ChainsawStateFlags PackFlags(in ChainsawState s)
        {
            ChainsawStateFlags flags = ChainsawStateFlags.None;
            if (s.Revving)
                flags |= ChainsawStateFlags.Revving;
            if (s.Pulling)
                flags |= ChainsawStateFlags.Pulling;
            if (s.PullWillFail)
                flags |= ChainsawStateFlags.PullWillFail;
            if (s.FailPossible)
                flags |= ChainsawStateFlags.FailPossible;
            if (s.Bloody)
                flags |= ChainsawStateFlags.Bloody;
            return flags;
        }

        /// <summary>Sets all state bools from the State message's flags byte.</summary>
        internal static void UnpackFlags(ChainsawStateFlags flags, ref ChainsawState s)
        {
            s.Revving = (flags & ChainsawStateFlags.Revving) != 0;
            s.Pulling = (flags & ChainsawStateFlags.Pulling) != 0;
            s.PullWillFail = (flags & ChainsawStateFlags.PullWillFail) != 0;
            s.FailPossible = (flags & ChainsawStateFlags.FailPossible) != 0;
            s.Bloody = (flags & ChainsawStateFlags.Bloody) != 0;
        }

        /// <summary>Sets the start count from the State message's last two bytes, sanitised:
        /// pulls to start clamped to [<see cref="MinPullsToStart"/>, <see cref="MaxPullsToStart"/>],
        /// start pulls to at most that.</summary>
        internal static void UnpackStart(byte startPulls, byte pullsToStart, ref ChainsawState s)
        {
            s.PullsToStart = ClampPullsToStart(pullsToStart);
            s.StartPulls = startPulls > s.PullsToStart ? s.PullsToStart : startPulls;
        }

        /// <summary>A received or configured duration: non-finite becomes
        /// <paramref name="fallback"/>, then the result is clamped to [min, max].</summary>
        internal static float SanitizeSeconds(float value, float min, float max, float fallback)
        {
            float v = IsFinite(value) ? value : fallback;
            if (v < min)
                return min;
            return v > max ? max : v;
        }

        /// <summary>Neither NaN nor infinite.</summary>
        internal static bool IsFinite(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value);

        /// <summary>max(interval, <see cref="MinTickIntervalSeconds"/>), with NaN taking the floor.</summary>
        private static float EffectiveTickInterval(float interval) =>
            interval > MinTickIntervalSeconds ? interval : MinTickIntervalSeconds;

        private static float Clamp01(float value)
        {
            if (!(value > 0f))
                return 0f;
            return value > 1f ? 1f : value;
        }

        /// <summary>The mask bit of a layer index; 0 outside 0..31.</summary>
        private static int LayerBit(int layer) =>
            layer >= 0 && layer <= 31 ? 1 << layer : 0;

        /// <summary>The pulls a start needs: <see cref="ChainsawState.PullsToStart"/>, never below
        /// one (a default-constructed state counts as one).</summary>
        private static int PullTarget(in ChainsawState s) =>
            Math.Max(1, (int)s.PullsToStart);

        /// <summary>The pull has run its duration, within <see cref="PullCompleteToleranceSeconds"/>.</summary>
        private static bool PullRanItsLength(in ChainsawState s) =>
            s.PullElapsed >= s.PullDuration - PullCompleteToleranceSeconds;

        private static ChainsawHudReadout Starting(ChainsawHudReadout readout, int pulls, int target)
        {
            readout.State = ChainsawHudState.Starting;
            readout.StartPulls = pulls;
            readout.Fill01 = (float)pulls / target;
            readout.Percent = pulls * 100 / target;
            return readout;
        }
    }
}
