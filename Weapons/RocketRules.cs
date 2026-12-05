using System;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>What one trigger press on a native weapon does (#531).</summary>
    internal enum WeaponTriggerAction
    {
        Fire,
        StartReload,
        DryClick,
    }

    /// <summary>What this peer does with a rocket shot it has just applied (#531).</summary>
    internal enum RocketFireRole
    {
        /// <summary>Not the server and not the owner: wait for the server's Launch.</summary>
        None,
        /// <summary>The server: validate, simulate the real rocket, broadcast Launch.</summary>
        SpawnAuthoritativeAndBroadcast,
        /// <summary>A client owner: show its own rocket at once, rebased when Launch lands.</summary>
        SpawnPredicted,
    }

    /// <summary>What a peer does with a received Launch message (#531).</summary>
    internal enum RocketLaunchAction
    {
        /// <summary>The server's own loopback; it already spawned the authoritative rocket.</summary>
        Ignore,
        /// <summary>Move this peer's existing copy onto the server's trajectory.</summary>
        Rebase,
        /// <summary>Spawn a visual-only copy on the server's trajectory.</summary>
        SpawnVisual,
    }

    /// <summary>The server's verdict on a rocket launch request (#531).</summary>
    internal enum RocketLaunchVerdict
    {
        Accept,
        HolderInvalid,
        AimInvalid,
        OriginTooFar,
        TooSoon,
    }

    /// <summary>Where a rocket leaves from (#531).</summary>
    internal enum RocketSpawnSource
    {
        /// <summary>The world model's <c>RocketSeat</c>: the seated rocket's nose, which is the
        /// projectile's pivot, so the flying rocket overlays the seated one exactly.</summary>
        Seat,
        /// <summary>The world model's <c>Muzzle</c> child, the tube's front face.</summary>
        Muzzle,
        /// <summary><see cref="RocketRules.FallbackSpawnForwardMeters"/> ahead of the aim origin.</summary>
        AimFallback,
        /// <summary>The aim origin itself: something solid lies between it and the candidate.</summary>
        AimOrigin,
    }

    /// <summary>What one peer does when a rocket detonates (#531).</summary>
    internal struct RocketDetonationPlan
    {
        /// <summary>Run the vanilla explosion here. False only when this rocket already exploded.</summary>
        public bool SpawnExplosion;
        /// <summary>The local player fired this rocket and self-damage is off.</summary>
        public bool SuppressLocalSelfDamage;
        /// <summary>This peer is the single one that applies the direct-hit damage.</summary>
        public bool ApplyDirectHit;
        /// <summary>The direct hit names the local player as attacker; otherwise a null attacker.</summary>
        public bool DirectHitAttackerIsLocalPlayer;
    }

    /// <summary>Why the server's rocket detonated, for its <c>[Y4NGZRocket] detonate</c> receipt (#531).</summary>
    internal enum RocketDetonateReason
    {
        /// <summary>The proximity fuse met a live enemy's hitbox.</summary>
        Enemy,
        /// <summary>The flight struck a player.</summary>
        Player,
        /// <summary>The flight struck solid world geometry.</summary>
        World,
        /// <summary>The flight ran out of time with nothing struck: an air burst.</summary>
        Timeout,
    }

    /// <summary>
    /// How a launcher's world prop is put back on a seated-rocket pose (#531). Only the
    /// <c>FireOut</c> take parks the rocket out of the tube; when the seat should show while the
    /// prop is still there (its <c>Reload</c> trigger was lost), the seated rocket would render
    /// at that parked pose, inside the holder's body in third person.
    /// </summary>
    internal enum RocketSeatPoseCorrection
    {
        /// <summary>The prop already shows the rocket on its seat, or the seat is hidden anyway.</summary>
        None,
        /// <summary>Jump the prop into its <c>Reload</c> take at the reload's clip time.</summary>
        Reload,
        /// <summary>Jump the prop to its <c>Hold</c> pose.</summary>
        Hold,
    }

    /// <summary>
    /// The RPG-7's decisions (#531), kept free of Unity so they can be exercised on their own:
    /// floats, ints, bools and the enums above only. The runtime calls these rather than repeating
    /// the logic inline (<c>Y4NGZWeaponBase</c>, <c>RocketProjectile</c>, <c>RocketNet</c>).
    /// </summary>
    internal static class RocketRules
    {
        /// <summary>The shooter's own colliders are ignored for this long after the launch.</summary>
        internal const float ShooterGraceSeconds = 0.1f;
        internal const float MinLaunchDirectionSqrMagnitude = 0.64f;
        internal const float MaxLaunchDirectionSqrMagnitude = 1.44f;
        /// <summary>How far the claimed aim origin may sit from the holder's camera on the server.</summary>
        internal const float MaxAimOriginDistanceMeters = 3f;
        /// <summary>Server floor between two launches from one weapon.</summary>
        internal const float MinSecondsBetweenLaunches = 0.5f;
        /// <summary>A predicted owner copy that hears no Launch in this long is removed.</summary>
        internal const float PredictedLaunchTimeoutSeconds = 1f;
        /// <summary>A client copy outlives the flight time by this much waiting for Detonate.</summary>
        internal const float ClientCleanupGraceSeconds = 2f;
        /// <summary>A spawn anchor (RocketSeat or Muzzle) is trusted only this close to the aim origin.</summary>
        internal const float MaxSpawnAnchorDistanceFromAimMeters = 2.5f;
        /// <summary>Spawn distance along the aim when neither anchor is found or plausible.</summary>
        internal const float FallbackSpawnForwardMeters = 0.75f;
        /// <summary>Largest correction from the raw aim towards the crosshair point.</summary>
        internal const float MaxAimCorrectionDegrees = 10f;
        /// <summary>Range of the crosshair probe the launch direction converges on.</summary>
        internal const float AimProbeRangeMeters = 200f;
        /// <summary>
        /// Radius of the enemy query, a sphere sweep along each flight segment: a proximity fuse.
        /// Vanilla enemy hitboxes are coarse triggers, the Forest Giant's upper body sits only inside
        /// a 1 m root column, and a ray never reports a hitbox that contains its origin, so a bare
        /// ray flew through a giant fired at from close range or aimed at its upper body.
        /// </summary>
        internal const float EnemyFuseRadiusMeters = 0.75f;
        /// <summary>
        /// Flight distance from the spawn point the rocket must also cover before its fuse acts as a
        /// proximity fuse (<see cref="AcceptsEnemyContactAtLaunch"/>): one fuse radius plus a metre,
        /// so the fuse sphere has cleared an enemy clinging to the shooter even at the slowest
        /// configured speed, where <see cref="ShooterGraceSeconds"/> alone covers only half a metre.
        /// </summary>
        internal const float LaunchArmMeters = EnemyFuseRadiusMeters + 1f;
        /// <summary>Upper bound of <see cref="ReloadPoseNormalizedTime"/>: the reload take's last
        /// frame, short of its exit, so a correction never lands past the take.</summary>
        internal const float MaxReloadPoseNormalizedTime = 0.999f;

        /// <summary>Smallest flying-rocket visual multiplier (#680); never shrinks the authored mesh.</summary>
        internal const float MinVisualScale = 1f;
        /// <summary>Largest flying-rocket visual multiplier.</summary>
        internal const float MaxVisualScale = 3f;
        /// <summary>Smallest vanilla explosion visual multiplier; damage radii are unchanged.</summary>
        internal const float MinEffectScale = 0.5f;
        /// <summary>Largest vanilla explosion visual multiplier; damage radii are unchanged.</summary>
        internal const float MaxEffectScale = 3f;
        /// <summary>Shortest distance over which the blast clip can be heard, in metres.</summary>
        internal const float MinBlastAudibleRangeMeters = 30f;
        /// <summary>Furthest distance over which the blast clip can be heard, in metres.</summary>
        internal const float MaxBlastAudibleRangeMeters = 300f;
        /// <summary>Largest radius in metres for the blast noise enemies hear.</summary>
        internal const float MaxBlastNoiseRangeMeters = 200f;
        /// <summary>Delay after launch before the exhaust lights, keeping its bloom out of the
        /// shooter's camera.</summary>
        internal const float ExhaustDelaySeconds = 0.06f;

        /// <summary>Blast rolloff key distances, normalized to the audible range (#680).</summary>
        internal static readonly float[] BlastRolloffTimes = { 0f, 0.04f, 0.15f, 0.4f, 0.7f, 1f };
        /// <summary>Blast gains at <see cref="BlastRolloffTimes"/>, joined by straight segments.</summary>
        internal static readonly float[] BlastRolloffGains = { 1f, 1f, 0.7f, 0.42f, 0.22f, 0f };

        /// <summary>
        /// One trigger press. The empty check comes before the safety check, as it always has: an
        /// empty weapon answers with a reload (or, when <paramref name="emptyTriggerStartsReload"/>
        /// is false, the dry click) whatever its safety says.
        /// </summary>
        internal static WeaponTriggerAction ResolveTrigger(int magazine, bool safetyOn, bool emptyTriggerStartsReload)
        {
            if (magazine <= 0)
                return emptyTriggerStartsReload ? WeaponTriggerAction.StartReload : WeaponTriggerAction.DryClick;
            return safetyOn ? WeaponTriggerAction.DryClick : WeaponTriggerAction.Fire;
        }

        /// <summary>
        /// Rounds a reload draws. -1: the magazine is full, so nothing happens and nothing sounds.
        /// 0: no space is fillable from the reserve, so the dry click. n: draw n rounds; the reload
        /// counts as from empty when <paramref name="magazine"/> is 0 or less.
        /// </summary>
        internal static int ResolveReloadDraw(int magazineSize, int magazine, bool fillsMagazine, int reserve)
        {
            int space = magazineSize - magazine;
            if (space <= 0)
                return -1;

            int want = fillsMagazine ? space : 1;
            return Math.Max(0, Math.Min(want, reserve));
        }

        /// <summary>
        /// The reload one press starts (#680 D11): the draw, with <see cref="ResolveReloadDraw"/>'s
        /// -1 (full, silent) and 0 (dry click) conventions, and through <paramref name="ejected"/> the
        /// loaded rounds that go back to the reserve before anything loads.
        ///
        /// A weapon that ejects its unspent rounds (the Revolver's dump-all) empties the magazine and
        /// loads a full one: -1 when it is already full; 0 when the reserve is empty, so the dry click,
        /// and the loaded rounds stay where they are; otherwise every loaded round is ejected and the
        /// draw is min(<paramref name="magazineSize"/>, reserve + ejected). The draw is never below
        /// the ejected count, so a completed reload leaves the reserve at or below its value before
        /// the press. Every other weapon ejects nothing and draws what ResolveReloadDraw says.
        /// </summary>
        internal static int ResolveReloadPlan(
            int magazineSize, int magazine, bool fillsMagazine, bool ejectsUnspent, int reserve, out int ejected)
        {
            ejected = 0;
            if (!ejectsUnspent)
                return ResolveReloadDraw(magazineSize, magazine, fillsMagazine, reserve);

            if (magazine >= magazineSize)
                return -1;
            if (reserve <= 0)
                return 0;

            ejected = Math.Max(0, magazine);
            // Long, because an uncapped reserve may sit near int.MaxValue.
            return (int)Math.Min((long)magazineSize, (long)reserve + ejected);
        }

        /// <summary>Position <paramref name="t"/> seconds after launch: straight line along the unit
        /// direction at <paramref name="speed"/>, with <paramref name="gravity"/> pulling down
        /// (negative Y). Negative times clamp to the spawn point.</summary>
        internal static void PositionAt(
            float spawnX, float spawnY, float spawnZ,
            float dirX, float dirY, float dirZ,
            float speed, float gravity, float t,
            out float x, out float y, out float z)
        {
            if (t < 0f)
                t = 0f;
            float travel = speed * t;
            x = spawnX + dirX * travel;
            y = spawnY + dirY * travel - 0.5f * gravity * t * t;
            z = spawnZ + dirZ * travel;
        }

        /// <summary>Velocity <paramref name="t"/> seconds after launch; see <see cref="PositionAt"/>.</summary>
        internal static void VelocityAt(
            float dirX, float dirY, float dirZ,
            float speed, float gravity, float t,
            out float x, out float y, out float z)
        {
            if (t < 0f)
                t = 0f;
            x = dirX * speed;
            y = dirY * speed - gravity * t;
            z = dirZ * speed;
        }

        /// <summary>
        /// The rocket side of a shot this peer has just applied. The server always owns the real
        /// rocket, whether the shot is its own (host owner) or a client owner's relayed shot; a
        /// non-server owner shows a predicted copy; everyone else waits for Launch.
        /// </summary>
        internal static RocketFireRole ResolveFireRole(bool isServer, bool isOwner)
        {
            if (isServer)
                return RocketFireRole.SpawnAuthoritativeAndBroadcast;
            return isOwner ? RocketFireRole.SpawnPredicted : RocketFireRole.None;
        }

        /// <summary>A received Launch: the server ignores its own loopback, the shooter's own
        /// predicted copy still waiting for this launch is rebased onto it, anyone else spawns a
        /// visual.</summary>
        internal static RocketLaunchAction ResolveLaunch(bool isServer, bool hasPredictedCopy)
        {
            if (isServer)
                return RocketLaunchAction.Ignore;
            return hasPredictedCopy ? RocketLaunchAction.Rebase : RocketLaunchAction.SpawnVisual;
        }

        /// <summary>
        /// One peer's share of a detonation. The explosion runs once per rocket id on every peer. The
        /// direct hit is applied on exactly one peer: the shooter's own client when the shooter is
        /// connected (the local player as attacker while alive, a null attacker once dead), or the
        /// server with a null attacker when the shooter has disconnected.
        /// <paramref name="shooterConnected"/> only has to be right on the server and on the
        /// shooter's own client (where it is true by definition); elsewhere it does not change the
        /// result.
        /// </summary>
        internal static RocketDetonationPlan ResolveDetonation(
            bool isServer, bool alreadyDetonated, bool localIsShooter, bool shooterConnected,
            bool shooterDead, bool hasDirectHitEnemy, bool selfDamage)
        {
            var plan = new RocketDetonationPlan();
            if (alreadyDetonated)
                return plan;

            plan.SpawnExplosion = true;
            plan.SuppressLocalSelfDamage = localIsShooter && !selfDamage;

            if (!hasDirectHitEnemy)
                return plan;

            if (shooterConnected)
            {
                plan.ApplyDirectHit = localIsShooter;
                plan.DirectHitAttackerIsLocalPlayer = localIsShooter && !shooterDead;
            }
            else
            {
                plan.ApplyDirectHit = isServer;
            }

            return plan;
        }

        /// <summary>
        /// Whether a cast hit counts as the rocket striking something. The weapon's own colliders
        /// never count; the shooter's only once <see cref="ShooterGraceSeconds"/> has passed. An
        /// enemy hitbox counts while its enemy lives; any other trigger never counts, and the
        /// enemy query accepts nothing but enemy hitboxes.
        /// </summary>
        internal static bool AcceptsCollider(
            bool fromEnemyQuery, bool isTrigger, bool isEnemyHitbox, bool enemyDead,
            bool belongsToWeapon, bool belongsToShooter, float ageSeconds)
        {
            if (belongsToWeapon)
                return false;
            if (belongsToShooter && ageSeconds < ShooterGraceSeconds)
                return false;
            if (isEnemyHitbox)
                return !enemyDead;
            return !isTrigger && !fromEnemyQuery;
        }

        /// <summary>
        /// How far along a flight segment of <paramref name="segmentLength"/> an enemy-query hit
        /// detonates. A sphere sweep reports a hitbox it already overlaps at the segment start with
        /// distance 0 and a zero hit point, so the detonation goes on the rocket's own path at this
        /// distance, never at the sweep's point. NaN, negative or zero: the segment start; past the
        /// segment: its end.
        /// </summary>
        internal static float FuseContactDistance(float sweepDistance, float segmentLength)
        {
            if (!(sweepDistance > 0f))
                return 0f;
            return sweepDistance > segmentLength ? segmentLength : sweepDistance;
        }

        /// <summary>
        /// Whether an enemy contact counts given the launch window. The window stays open until the
        /// segment starts both <see cref="ShooterGraceSeconds"/> into the flight and
        /// <see cref="LaunchArmMeters"/> from the spawn point (<paramref name="distanceFromSpawn"/>; NaN
        /// keeps it open). Inside it the fuse acts as a bare ray: a contact counts only when its
        /// hitbox contains the segment start (<paramref name="originInsideCollider"/>) or the flight
        /// line itself enters the hitbox within the segment before any world hit
        /// (<paramref name="crossesFlightLine"/>). A rocket fired from inside an enemy (the Forest
        /// Giant's r 2.18 m capsule at point blank) or straight into one still detonates; an enemy
        /// clinging to, beside or just ahead of the shooter off the flight line does not fuse it in
        /// the shooter's face. The time holds the window open for about 4 m at the default 40 m/s;
        /// the distance holds it on a slow rocket, which covers only 0.5 m in that time at 5 m/s.
        /// Outside the window every contact passes this rule. <paramref name="segmentAge"/> is the
        /// flight age where the segment starts.
        /// </summary>
        internal static bool AcceptsEnemyContactAtLaunch(
            float segmentAge, float distanceFromSpawn, bool originInsideCollider, bool crossesFlightLine)
        {
            if (originInsideCollider || crossesFlightLine)
                return true;
            return segmentAge >= ShooterGraceSeconds && distanceFromSpawn >= LaunchArmMeters;
        }

        /// <summary>
        /// Whether an enemy contact lies behind the world hit on the same segment: the hitbox
        /// surface, <paramref name="enemySurfaceAlong"/> metres along the
        /// flight, is at or past the nearest accepted world-ray hit (<paramref name="worldDistance"/>,
        /// when <paramref name="worldHit"/>). The fuse sphere reaches
        /// <see cref="EnemyFuseRadiusMeters"/> around the path, so without this it would fire through
        /// a door or thin wall on an enemy just behind it.
        /// </summary>
        internal static bool EnemyContactBehindWorldHit(float worldDistance, bool worldHit, float enemySurfaceAlong) =>
            worldHit && worldDistance <= enemySurfaceAlong;

        /// <summary>Why a detonation happened: nothing <paramref name="struck"/> is the air-burst
        /// timeout whatever else is set; otherwise an enemy outranks a player, and anything else
        /// struck is the world.</summary>
        internal static RocketDetonateReason ResolveDetonateReason(bool struck, bool hasEnemy, bool hitPlayer)
        {
            if (!struck)
                return RocketDetonateReason.Timeout;
            if (hasEnemy)
                return RocketDetonateReason.Enemy;
            return hitPlayer ? RocketDetonateReason.Player : RocketDetonateReason.World;
        }

        /// <summary>The lower-case word the detonate receipt prints for <paramref name="reason"/>.</summary>
        internal static string DetonateReasonLabel(RocketDetonateReason reason)
        {
            switch (reason)
            {
                case RocketDetonateReason.Enemy:
                    return "enemy";
                case RocketDetonateReason.Player:
                    return "player";
                case RocketDetonateReason.World:
                    return "world";
                default:
                    return "timeout";
            }
        }

        /// <summary>
        /// The server's check on a launch: the holder holds this weapon in hand, alive, and owns it;
        /// the aim is finite, roughly unit length and starts near the holder's camera; and the
        /// weapon has not launched in the last <see cref="MinSecondsBetweenLaunches"/>.
        /// </summary>
        internal static RocketLaunchVerdict ValidateLaunch(
            bool holderPresent, bool isHeld, bool isPocketed, bool holderDead,
            bool holderHoldsWeapon, bool holderIsWeaponOwner,
            float originX, float originY, float originZ,
            float dirX, float dirY, float dirZ,
            float originDistanceFromCamera, float secondsSincePreviousLaunch)
        {
            if (!holderPresent || !isHeld || isPocketed || holderDead || !holderHoldsWeapon || !holderIsWeaponOwner)
                return RocketLaunchVerdict.HolderInvalid;

            if (!IsFinite(originX) || !IsFinite(originY) || !IsFinite(originZ)
                || !IsFinite(dirX) || !IsFinite(dirY) || !IsFinite(dirZ))
                return RocketLaunchVerdict.AimInvalid;

            float sqr = dirX * dirX + dirY * dirY + dirZ * dirZ;
            if (sqr < MinLaunchDirectionSqrMagnitude || sqr > MaxLaunchDirectionSqrMagnitude)
                return RocketLaunchVerdict.AimInvalid;

            if (!(originDistanceFromCamera <= MaxAimOriginDistanceMeters))
                return RocketLaunchVerdict.OriginTooFar;

            if (!(secondsSincePreviousLaunch >= MinSecondsBetweenLaunches))
                return RocketLaunchVerdict.TooSoon;

            return RocketLaunchVerdict.Accept;
        }

        /// <summary>The flight is over: the server detonates in the air, a client copy parks.</summary>
        internal static bool ShouldExpire(float ageSeconds, float maxFlightSeconds) =>
            ageSeconds >= maxFlightSeconds;

        /// <summary>A client copy that never heard Detonate removes itself.</summary>
        internal static bool ClientCopyExpired(float ageSeconds, float maxFlightSeconds) =>
            ageSeconds >= maxFlightSeconds + ClientCleanupGraceSeconds;

        /// <summary>A predicted owner copy the server never confirmed removes itself.</summary>
        internal static bool PredictedCopyExpired(bool launchReceived, float secondsSinceSpawn) =>
            !launchReceived && secondsSinceSpawn >= PredictedLaunchTimeoutSeconds;

        /// <summary>Whether a spawn anchor child (RocketSeat or Muzzle) can be used: found, and
        /// within <see cref="MaxSpawnAnchorDistanceFromAimMeters"/> of the aim origin.</summary>
        internal static bool UsesSpawnAnchor(bool anchorFound, float anchorDistanceFromAimOrigin) =>
            anchorFound && anchorDistanceFromAimOrigin <= MaxSpawnAnchorDistanceFromAimMeters;

        /// <summary>The spawn point to try: the RocketSeat when usable, else the Muzzle when usable,
        /// else the aim fallback.</summary>
        internal static RocketSpawnSource ResolveSpawnCandidate(bool seatUsable, bool muzzleUsable)
        {
            if (seatUsable)
                return RocketSpawnSource.Seat;
            return muzzleUsable ? RocketSpawnSource.Muzzle : RocketSpawnSource.AimFallback;
        }

        /// <summary>
        /// The final spawn point. When anything solid lies between the aim origin and the
        /// <paramref name="candidate"/> (<paramref name="pathToCandidateBlocked"/>), the rocket
        /// leaves from the aim origin instead. A thin wall between the two would otherwise put the
        /// rocket on its far side, and the flight would never cross it. From the aim origin the
        /// first flight segment strikes that wall; the shooter-grace filter keeps the shooter's own
        /// colliders out of it.
        /// </summary>
        internal static RocketSpawnSource ResolveSpawnSource(RocketSpawnSource candidate, bool pathToCandidateBlocked) =>
            pathToCandidateBlocked ? RocketSpawnSource.AimOrigin : candidate;

        /// <summary>Whether the spawn-to-crosshair direction replaces the raw aim.</summary>
        internal static bool AcceptsAimCorrection(float correctionDegrees) =>
            correctionDegrees <= MaxAimCorrectionDegrees;

        /// <summary>Floor for the reload playback speed in <see cref="IsWorldRocketSeated"/>: a zero,
        /// negative or NaN speed still runs the seat clock forward, slowly, never frozen or reversed.</summary>
        internal const float MinSeatPlaybackSpeed = 0.01f;

        /// <summary>
        /// Whether the world model's seated rocket shows. Always while one is loaded. During a
        /// reload only once its clip has reached the seat beat: <paramref name="seatSeconds"/> of
        /// clip time, so (now - start) times the reload's playback speed. A negative
        /// <paramref name="reloadStartedAt"/> means this peer never saw the reload start (a late
        /// joiner), and the rocket then waits for the magazine. Not reloading and empty: hidden.
        /// </summary>
        internal static bool IsWorldRocketSeated(
            int magazine, bool reloading, float reloadStartedAt, float reloadSpeed, float now, float seatSeconds)
        {
            if (magazine > 0)
                return true;
            if (!reloading || !(reloadStartedAt >= 0f))
                return false;

            float speed = reloadSpeed > MinSeatPlaybackSpeed ? reloadSpeed : MinSeatPlaybackSpeed;
            return (now - reloadStartedAt) * speed >= seatSeconds;
        }

        /// <summary>
        /// Whether a launcher's world prop must be put back on a seated-rocket pose. Only when the
        /// seat shows (<paramref name="seatVisible"/>) while the prop rests in its rocket-out
        /// <c>FireOut</c> state and is not already transitioning out of it: into the reload take
        /// while <paramref name="reloading"/>, else to <c>Hold</c>. Anything else is left alone.
        /// </summary>
        internal static RocketSeatPoseCorrection ResolveSeatPoseCorrection(
            bool seatVisible, bool propShowsRocketOut, bool propInTransition, bool reloading)
        {
            if (!seatVisible || !propShowsRocketOut || propInTransition)
                return RocketSeatPoseCorrection.None;
            return reloading ? RocketSeatPoseCorrection.Reload : RocketSeatPoseCorrection.Hold;
        }

        /// <summary>
        /// Normalized time in a reload take of <paramref name="clipLength"/> seconds for
        /// <paramref name="clipSeconds"/> of clip time, clamped to
        /// [0, <see cref="MaxReloadPoseNormalizedTime"/>]. NaN or negative clip time, or a NaN or
        /// non-positive length: 0, the take's start.
        /// </summary>
        internal static float ReloadPoseNormalizedTime(float clipSeconds, float clipLength)
        {
            if (!(clipSeconds >= 0f) || !(clipLength > 0f))
                return 0f;

            float normalized = clipSeconds / clipLength;
            if (!(normalized > 0f))
                return 0f;
            return normalized < MaxReloadPoseNormalizedTime ? normalized : MaxReloadPoseNormalizedTime;
        }

        /// <summary>Flying-rocket visual multiplier clamped to
        /// [<see cref="MinVisualScale"/>, <see cref="MaxVisualScale"/>]; NaN or infinity uses 1.</summary>
        internal static float ClampVisualScale(float value) =>
            IsFinite(value) ? Math.Max(MinVisualScale, Math.Min(MaxVisualScale, value)) : 1f;

        /// <summary>Vanilla explosion visual multiplier clamped to
        /// [<see cref="MinEffectScale"/>, <see cref="MaxEffectScale"/>]; NaN or infinity uses 1.</summary>
        internal static float ClampEffectScale(float value) =>
            IsFinite(value) ? Math.Max(MinEffectScale, Math.Min(MaxEffectScale, value)) : 1f;

        /// <summary>Blast audible distance clamped to
        /// [<see cref="MinBlastAudibleRangeMeters"/>, <see cref="MaxBlastAudibleRangeMeters"/>];
        /// NaN or infinity uses 150 metres.</summary>
        internal static float ClampBlastAudibleRange(float meters) =>
            IsFinite(meters) ? Math.Max(MinBlastAudibleRangeMeters, Math.Min(MaxBlastAudibleRangeMeters, meters)) : 150f;

        /// <summary>Whether the flying rocket has cleared the exhaust's launch delay.</summary>
        internal static bool ExhaustLit(float flightAgeSeconds) =>
            flightAgeSeconds >= ExhaustDelaySeconds;

        /// <summary>
        /// Blast gain at a distance, linearly interpolated between <see cref="BlastRolloffTimes"/>
        /// and <see cref="BlastRolloffGains"/> after <see cref="ClampBlastAudibleRange"/>.
        /// At or below zero distance: full gain. At or beyond the audible range: silent.
        /// </summary>
        internal static float BlastGain(float distanceMeters, float audibleRangeMeters)
        {
            if (distanceMeters <= 0f)
                return 1f;

            float normalized = distanceMeters / ClampBlastAudibleRange(audibleRangeMeters);
            if (normalized >= 1f)
                return 0f;

            for (int i = 1; i < BlastRolloffTimes.Length; i++)
            {
                if (normalized <= BlastRolloffTimes[i])
                {
                    float fraction = (normalized - BlastRolloffTimes[i - 1])
                        / (BlastRolloffTimes[i] - BlastRolloffTimes[i - 1]);
                    return BlastRolloffGains[i - 1]
                        + fraction * (BlastRolloffGains[i] - BlastRolloffGains[i - 1]);
                }
            }

            return 0f;
        }

        /// <summary>Neither NaN nor infinite.</summary>
        internal static bool IsFinite(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
