using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// One RPG-7 rocket on one peer (#531). Not a NetworkObject: every peer runs its own copy,
    /// and only the server's copy decides anything.
    ///
    /// <b>Copies.</b> The server's <i>authoritative</i> copy casts its flight each frame and is the
    /// only one that detonates; it publishes the blast through <see cref="RocketNet"/>. A client
    /// owner shows a <i>predicted</i> copy from the moment it fires, which the server's Launch
    /// rebases onto the real trajectory; every other client spawns a <i>visual</i> copy on Launch.
    /// Client copies use the same cast only to park and hide where the rocket struck and wait for
    /// the server's Detonate.
    ///
    /// <b>Identity.</b> Every launched rocket is keyed by the server's <i>rocket id</i>, a
    /// session-wide counter only the server advances, so two rockets can never share a key. A
    /// weapon's shot id cannot be that key: it restarts with each new owner, so a weapon that
    /// changed hands repeats ids. The shot id only pairs the owner's predicted copy, which exists
    /// before any rocket id does, with the Launch that confirms it; the predicted copy then takes
    /// the rocket id.
    ///
    /// <b>Motion</b> is analytic (<see cref="RocketRules.PositionAt"/>), so every copy of one launch
    /// traces the same curve without a rigidbody. Decisions go through <see cref="RocketRules"/>.
    /// A shot redirect has no collider, so each copy carries its own curve through one from its
    /// own provider (#543): the arc restarts at the linked exit with the velocity carried through,
    /// while the flight clock keeps counting from the launch.
    ///
    /// <b>Blast.</b> Vanilla <c>Landmine.SpawnExplosion</c> on every peer for the damage, which is
    /// per-client by design: it damages only the local player and hits enemies only on their owner.
    /// Each rocket id explodes at most once per peer.
    ///
    /// <b>Presentation</b> (#680) is <see cref="RocketPresentation"/>'s, on every copy and every peer,
    /// from that peer's own tuning: a scaled visual, exhaust and flight loop in flight, then the scaled
    /// vanilla effect, the far blast clip and the noise enemies hear. It decides nothing and sends
    /// nothing, and no failure in it can skip or break the damage.
    /// </summary>
    internal sealed class RocketProjectile : MonoBehaviour
    {
        private enum CopyRole
        {
            Authoritative,
            Predicted,
            Visual,
        }

        private const string LogPrefix = "[Y4NGZRocket]";
        /// <summary>Vanilla's enemy hitbox layer; the hitboxes are usually triggers.</summary>
        private const int EnemyLayer = 19;
        private const int EnemyMask = 1 << EnemyLayer;
        /// <summary>The blast sits this far back along the flight from a surface hit, so the
        /// explosion's own line-of-sight checks do not start inside the wall it struck.</summary>
        private const float SurfaceStandoffMeters = 0.1f;
        /// <summary>A cast segment shorter than this is not cast at all.</summary>
        private const float MinSegmentMeters = 1e-4f;
        /// <summary><c>PlayAudibleNoise</c> id of the blast, beside the shot's 1840
        /// (<see cref="Y4NGZWeaponBase"/>).</summary>
        private const int BlastNoiseId = 1841;

        /// <summary>Launched rockets (authoritative, visual, and rebased predicted copies) by rocket id.</summary>
        private static readonly Dictionary<uint, RocketProjectile> Active = new Dictionary<uint, RocketProjectile>();
        /// <summary>The local owner's predicted copies still waiting for their Launch, by
        /// (weapon NetworkObjectId, shot id).</summary>
        private static readonly Dictionary<(ulong, uint), RocketProjectile> Pending =
            new Dictionary<(ulong, uint), RocketProjectile>();
        /// <summary>Rocket ids that have already exploded on this peer.</summary>
        private static readonly HashSet<uint> Detonated = new HashSet<uint>();
        private static readonly HashSet<string> Warned = new HashSet<string>();
        private static readonly RaycastHit[] HitBuffer = new RaycastHit[32];

        /// <summary>Server only: the last rocket id handed out. Zero is never a valid id. Reset
        /// only with the session (<see cref="ResetSession"/>), never per round, so an id is never
        /// reused while anyone could still hold the rocket that carried it.</summary>
        private static uint _lastRocketId;

        /// <summary>
        /// True only for the duration of one synchronous <c>Landmine.SpawnExplosion</c> call on the
        /// shooter's own client when the server's tuning turns self-damage off. Read by
        /// <c>RocketPatches</c>' <c>DamagePlayer</c>/<c>KillPlayer</c> prefixes.
        /// </summary>
        internal static bool LocalSelfDamageSuppressed { get; private set; }

        private CopyRole _role;
        /// <summary>The server's rocket id; 0 while a predicted copy still waits for its Launch.</summary>
        private uint _rocketId;
        /// <summary>A predicted copy's (weapon, shot id) pairing key, for its Launch.</summary>
        private (ulong, uint) _pendingKey;
        private ulong _weaponNetworkObjectId;
        /// <summary>Where the current arc starts: the launch point, or the exit of the last redirect
        /// the rocket came through.</summary>
        private Vector3 _spawn;
        private Vector3 _direction;
        private float _speed;
        private float _gravity;
        private float _maxFlight;
        /// <summary>The <c>Time.time</c> the flight's clock counts from.</summary>
        private float _flightOrigin;
        /// <summary>Flight age at which the current arc (<see cref="_spawn"/>, <see cref="_direction"/>,
        /// <see cref="_speed"/>) starts: 0 until a redirect restarts it. The lifetime, the shooter grace
        /// and the launch window keep counting the whole flight.</summary>
        private float _arcStartAge;
        /// <summary>Where the rocket was launched. No redirect moves it: the launch arm is measured
        /// from here.</summary>
        private Vector3 _launchPoint;
        private float _createdAt;
        private bool _launchReceived;
        private bool _parked;
        private bool _finished;
        private Vector3 _lastPosition;
        /// <summary>Flight age at <see cref="_lastPosition"/>: the age a cast segment starts at.</summary>
        private float _lastAge;
        private GameObject _visual;
        private Transform _weaponRoot;
        private Transform _shooterRoot;
        private ulong _shooterClientId;
        /// <summary>Authoritative copy only: the one <c>ignored enemy-layer collider</c> receipt
        /// this rocket may print has been printed.</summary>
        private bool _loggedIgnoredEnemyCollider;
        /// <summary>Redirect passes on the current trajectory. The Launch rebase starts it over, because
        /// the predicted copy redoes its passes on the server's arc.</summary>
        private int _redirects;
        /// <summary>Redirect passes this copy has already announced (sound and log line). It survives
        /// the rebase, so a pass the predicted copy redoes is announced once.</summary>
        private int _announcedRedirects;
        /// <summary>The visual's trails and particles, looked up on the first redirect jump (a rocket
        /// that meets no redirect never searches its visual) and cleared on every jump so they do not
        /// streak from the entry to the exit. Empty when it has none.</summary>
        private TrailRenderer[] _trails;
        private ParticleSystem[] _particles;
        /// <summary>This copy's exhaust and flight loop (#680), built for every role.</summary>
        private RocketPresentation.FlightFx _fx;
        /// <summary>Set by the Launch rebase: the exhaust restarts once the rocket has first moved
        /// onto the server's arc, so the world-space smoke never spans the jump.</summary>
        private bool _restartFxOnMove;

        // Authoritative copy only: the server's blast tuning at launch, carried on Detonate.
        private float _killRange;
        private float _damageRange;
        private int _playerDamage;
        private int _directHitDamage;
        private bool _selfDamage;

        // -----------------------------------------------------------------------------------------
        // Spawning
        // -----------------------------------------------------------------------------------------

        /// <summary>Server only: the real rocket, under a fresh rocket id, which is returned for the
        /// Launch message (0 when nothing spawned). Its blast tuning is fixed here, from the server's
        /// config.</summary>
        internal static uint SpawnAuthoritative(
            Y4NGZWeaponBase weapon, Vector3 spawn, Vector3 direction, RocketTuning tuning,
            PlayerControllerB shooter)
        {
            if (weapon == null || tuning == null || shooter == null)
                return 0u;

            uint rocketId = NextRocketId();
            RocketProjectile rocket = Create(
                CopyRole.Authoritative, rocketId, default, weapon.NetworkObjectId, weapon.ConfigId, spawn, direction,
                tuning.SpeedMetersPerSecond, tuning.GravityMetersPerSecondSquared, tuning.MaxFlightSeconds,
                weapon.transform, shooter.transform, shooter.actualClientId);
            rocket._launchReceived = true;
            rocket._killRange = tuning.KillRangeMeters;
            rocket._damageRange = tuning.DamageRangeMeters;
            rocket._playerDamage = tuning.PlayerDamage;
            rocket._directHitDamage = tuning.DirectHitEnemyDamage;
            rocket._selfDamage = tuning.SelfDamage;
            return rocketId;
        }

        /// <summary>A non-server owner's immediate copy, from its own rocket seat and aim. Local tuning
        /// shapes it only until the server's Launch rebases it. It replaces only an older predicted
        /// copy under the same (weapon, shot id), never a launched rocket.</summary>
        internal static void SpawnPredicted(
            Y4NGZWeaponBase weapon, uint shotId, Vector3 spawn, Vector3 direction, RocketTuning tuning,
            PlayerControllerB shooter)
        {
            if (weapon == null || tuning == null)
                return;

            Create(
                CopyRole.Predicted, 0u, (weapon.NetworkObjectId, shotId), weapon.NetworkObjectId, weapon.ConfigId,
                spawn, direction,
                tuning.SpeedMetersPerSecond, tuning.GravityMetersPerSecondSquared, tuning.MaxFlightSeconds,
                weapon.transform, shooter != null ? shooter.transform : null,
                shooter != null ? shooter.actualClientId : 0UL);
        }

        /// <summary>A Launch from the server. Routed by <see cref="RocketRules.ResolveLaunch"/>.</summary>
        internal static void OnLaunchReceived(
            ulong weaponNetworkObjectId, uint shotId, uint rocketId, Vector3 spawn, Vector3 direction,
            float speed, float gravity, float maxFlight, ulong shooterClientId)
        {
            if (rocketId == 0u)
                return;

            NetworkManager manager = NetworkManager.Singleton;
            bool isServer = manager == null || manager.IsServer;

            // A rocket id is unique for the session, so one this peer already holds or already
            // exploded is a repeat, not a new rocket.
            if (!isServer && (Active.ContainsKey(rocketId) || Detonated.Contains(rocketId)))
                return;

            // Only the local shooter's own predicted copy, still waiting for its Launch, pairs with
            // it by shot id.
            Pending.TryGetValue((weaponNetworkObjectId, shotId), out RocketProjectile predicted);
            bool hasPredictedCopy = predicted != null
                && !predicted._launchReceived
                && manager != null
                && manager.LocalClientId == shooterClientId;

            switch (RocketRules.ResolveLaunch(isServer, hasPredictedCopy))
            {
                case RocketLaunchAction.Rebase:
                    predicted.Rebase(rocketId, spawn, direction, speed, gravity, maxFlight, shooterClientId);
                    return;

                case RocketLaunchAction.SpawnVisual:
                {
                    Y4NGZWeaponBase weapon = ResolveWeapon(weaponNetworkObjectId);
                    PlayerControllerB shooter = ResolvePlayer(shooterClientId);
                    RocketProjectile visual = Create(
                        CopyRole.Visual, rocketId, default, weaponNetworkObjectId,
                        weapon != null ? weapon.ConfigId : WeaponCatalog.Rpg7Id,
                        spawn, direction, speed, gravity, maxFlight,
                        weapon != null ? weapon.transform : null,
                        shooter != null ? shooter.transform : null,
                        shooterClientId);
                    visual._launchReceived = true;
                    return;
                }

                default:
                    return; // the server's own loopback: it already holds the authoritative copy
            }
        }

        private static RocketProjectile Create(
            CopyRole role, uint rocketId, (ulong, uint) pendingKey, ulong weaponNetworkObjectId, string weaponId,
            Vector3 spawn, Vector3 direction, float speed, float gravity, float maxFlight,
            Transform weaponRoot, Transform shooterRoot, ulong shooterClientId)
        {
            // A predicted copy supersedes only an older predicted copy of the same (weapon, shot):
            // the owner fired again before the first was confirmed or timed out.
            if (role == CopyRole.Predicted && Pending.TryGetValue(pendingKey, out RocketProjectile older))
            {
                if (older != null)
                    older.Discard();
                Pending.Remove(pendingKey);
            }

            Vector3 forward = direction.sqrMagnitude > 1e-6f ? direction.normalized : Vector3.forward;

            // Built inactive so the visual's own components never wake before they are stripped.
            var root = new GameObject(role == CopyRole.Predicted
                ? $"Y4NGZ_Rocket_Predicted_{pendingKey.Item1}_{pendingKey.Item2}"
                : $"Y4NGZ_Rocket_{rocketId}");
            root.SetActive(false);
            root.transform.SetPositionAndRotation(spawn, Orientation(forward, Quaternion.identity));

            RocketProjectile rocket = root.AddComponent<RocketProjectile>();
            rocket._role = role;
            rocket._rocketId = rocketId;
            rocket._pendingKey = pendingKey;
            rocket._weaponNetworkObjectId = weaponNetworkObjectId;
            rocket._spawn = spawn;
            rocket._launchPoint = spawn;
            rocket._direction = forward;
            rocket._speed = speed;
            rocket._gravity = gravity;
            rocket._maxFlight = maxFlight;
            rocket._arcStartAge = 0f;
            rocket._flightOrigin = Time.time;
            rocket._createdAt = Time.time;
            rocket._lastPosition = spawn;
            rocket._lastAge = 0f;
            rocket._weaponRoot = weaponRoot;
            rocket._shooterRoot = shooterRoot;
            rocket._shooterClientId = shooterClientId;
            rocket._visual = AttachVisual(root.transform, weaponId);
            // The visual and the exhaust take this peer's own presentation scale.
            RocketTuning presentation = PresentationTuning(weaponId);
            float visualScale = presentation != null ? RocketRules.ClampVisualScale(presentation.VisualScale) : 1f;
            if (rocket._visual != null)
            {
                rocket._visual.transform.localScale *= visualScale;
                rocket._visual.transform.localPosition *= visualScale;
            }
            RocketPresentation.BeginLoad();
            try
            {
                rocket._fx = RocketPresentation.AttachFlightFx(root.transform, visualScale);
            }
            catch (Exception e)
            {
                WarnOnce("fx", $"{LogPrefix} The rocket's exhaust and flight loop could not be built; it flies without them: {e.Message}");
                rocket._fx = null;
            }

            if (role == CopyRole.Predicted)
                Pending[pendingKey] = rocket;
            else
                Active[rocketId] = rocket;
            root.SetActive(true);
            rocket._fx?.StartLoop();

            Plugin.Log?.LogDebug(
                $"{LogPrefix} rocket={rocketId} weapon={weaponNetworkObjectId} shot={pendingKey.Item2} {role} " +
                $"spawned at {spawn} dir={forward} speed={speed:F1} gravity={gravity:F2} " +
                $"maxFlight={maxFlight:F1}s shooter={shooterClientId}.");
            return rocket;
        }

        private void Rebase(
            uint rocketId, Vector3 spawn, Vector3 direction, float speed, float gravity, float maxFlight,
            ulong shooterClientId)
        {
            // Re-keyed from its (weapon, shot) pairing to the server's rocket id: from here on it is
            // a launched rocket like any other, and a later shot under the same pairing key can no
            // longer reach it.
            if (Pending.TryGetValue(_pendingKey, out RocketProjectile pending) && pending == this)
                Pending.Remove(_pendingKey);
            _rocketId = rocketId;
            Active[rocketId] = this;

            // The server's trajectory replaces the predicted one at the copy's current age, so the
            // rocket never jumps backwards in time. The next cast runs from the server's spawn to
            // the current point, so a wall the predicted copy missed (or struck) is re-judged, and a
            // redirect it went through is found again on the server's arc.
            _spawn = spawn;
            _launchPoint = spawn;
            _arcStartAge = 0f;
            _redirects = 0;
            _direction = direction.sqrMagnitude > 1e-6f ? direction.normalized : _direction;
            _speed = speed;
            _gravity = gravity;
            _maxFlight = maxFlight;
            _shooterClientId = shooterClientId;
            _launchReceived = true;
            _lastPosition = spawn;
            _lastAge = 0f;
            _parked = false;
            if (_visual != null)
                _visual.SetActive(true);
            _fx?.Resume();
            _restartFxOnMove = true;
            gameObject.name = $"Y4NGZ_Rocket_{rocketId}";
        }

        private static uint NextRocketId()
        {
            _lastRocketId = _lastRocketId == uint.MaxValue ? 1u : _lastRocketId + 1u;
            return _lastRocketId;
        }

        // -----------------------------------------------------------------------------------------
        // Flight
        // -----------------------------------------------------------------------------------------

        private void Update()
        {
            if (_finished)
                return;

            float now = Time.time;
            if (_role == CopyRole.Predicted && RocketRules.PredictedCopyExpired(_launchReceived, now - _createdAt))
            {
                Plugin.Log?.LogDebug(
                    $"{LogPrefix} weapon={_pendingKey.Item1} shot={_pendingKey.Item2} predicted copy heard no Launch; removed.");
                Discard();
                return;
            }

            float age = now - _flightOrigin;
            if (_parked)
            {
                if (_role != CopyRole.Authoritative && RocketRules.ClientCopyExpired(age, _maxFlight))
                    Discard();
                return;
            }

            if (_fx != null && !_fx.Ignited && RocketRules.ExhaustLit(age))
                _fx.Ignite();

            bool expired = RocketRules.ShouldExpire(age, _maxFlight);
            float t = expired ? Mathf.Max(0f, _maxFlight) : age;

            // Through any redirect first: the cast below then runs on the exit side's arc.
            IShotRedirectProvider redirects = ExternalWeapons.LiveShotRedirect;
            if (redirects != null && PassThroughRedirects(redirects, t))
                return;

            Vector3 position = PositionAt(t);
            Vector3 velocity = VelocityAt(t);
            Vector3 heading = velocity.sqrMagnitude > 1e-6f ? velocity.normalized : _direction;

            Vector3 stepDelta = position - _lastPosition;
            float stepLen = stepDelta.magnitude;
            if (stepLen >= MinSegmentMeters
                && RiotShieldDriver.TryIntersectBracedBarrier(
                    _lastPosition, stepDelta / stepLen, stepLen, _shooterRoot,
                    out Vector3 shieldPt, out _, out _, out RiotShieldDriver hitShield)
                && hitShield != null)
            {
                // Every copy stops at the shield; the authoritative copy decides the block.
                if (_role == CopyRole.Authoritative)
                    hitShield.ServerBlockProjectile(RiotShieldImpactKind.Heavy, shieldPt);
                Impact(shieldPt - heading * SurfaceStandoffMeters, heading, null, null);
                return;
            }

            if (TryCast(_lastPosition, position, _lastAge, out Vector3 hitPoint, out EnemyAI enemy, out Collider hitCollider))
            {
                Impact(hitPoint - heading * SurfaceStandoffMeters, heading, enemy, hitCollider);
                return;
            }

            _lastPosition = position;
            _lastAge = t;
            transform.SetPositionAndRotation(position, Orientation(velocity, transform.rotation));
            if (_restartFxOnMove)
            {
                _restartFxOnMove = false;
                _fx?.RestartParticles();
            }

            // Out of flight time with nothing struck: the server self-destructs in the air.
            if (expired)
                Impact(position, heading, null, null);
        }

        /// <summary>
        /// Carries the rocket through each redirect its flight chord to age <paramref name="t"/> enters,
        /// at most <see cref="IShotRedirectProvider.MaxRedirects"/> per frame. The approach is cast like any
        /// segment but stops <see cref="IShotRedirectProvider.SurfaceToleranceMeters"/> short of the entry
        /// plane, so the wall the redirect sits on is never struck; a hit there is an ordinary impact
        /// and returns true. Otherwise the arc restarts at the linked exit, at the flight age of the
        /// crossing, with the velocity carried through: the lifetime, the shooter grace and the
        /// launch arm still count from the launch.
        /// </summary>
        private bool PassThroughRedirects(IShotRedirectProvider redirects, float t)
        {
            for (int pass = 0; pass < redirects.MaxRedirects; pass++)
            {
                Vector3 chord = PositionAt(t) - _lastPosition;
                float chordLength = chord.magnitude;
                if (chordLength < MinSegmentMeters)
                    return false;
                Vector3 chordDirection = chord / chordLength;
                if (!redirects.TryRedirect(
                        _lastPosition, chordDirection, chordLength, false, default, 0f,
                        out ShotRedirect redirect))
                    return false;

                // Measured along the chord, not between the two points: an approach shorter than the
                // tolerance would otherwise be cast backwards.
                if (redirect.Consumed - redirects.SurfaceToleranceMeters >= MinSegmentMeters)
                {
                    Vector3 approachEnd = redirect.EntryPoint
                        - chordDirection * redirects.SurfaceToleranceMeters;
                    if (TryCast(_lastPosition, approachEnd, _lastAge, out Vector3 hitPoint, out EnemyAI enemy, out Collider hitCollider))
                    {
                        Impact(hitPoint - chordDirection * SurfaceStandoffMeters, chordDirection, enemy, hitCollider);
                        return true;
                    }
                }

                float crossingAge = _lastAge + redirect.Consumed / chordLength * (t - _lastAge);
                Vector3 exitVelocity = redirects.MapVector(redirect, VelocityAt(crossingAge));
                Vector3 exitOrigin = redirect.ExitOrigin;

                _spawn = exitOrigin;
                _direction = exitVelocity.sqrMagnitude > 1e-6f
                    ? exitVelocity.normalized
                    : redirect.ExitDirection;
                _speed = exitVelocity.magnitude;
                _arcStartAge = crossingAge;
                _lastPosition = exitOrigin;
                _lastAge = crossingAge;
                _redirects++;

                transform.SetPositionAndRotation(exitOrigin, Orientation(exitVelocity, transform.rotation));
                ClearTrails();
                AnnounceRedirectPass(redirects, redirect);
            }

            return false;
        }

        /// <summary>The travel sound and log line for a redirect pass this copy has not announced yet;
        /// the predicted copy's redo of a pass after its Launch stays silent.</summary>
        private void AnnounceRedirectPass(IShotRedirectProvider redirects, in ShotRedirect redirect)
        {
            if (_redirects <= _announcedRedirects)
                return;

            _announcedRedirects = _redirects;
            redirects.ReportProjectileThrough(redirect, "rocket", _rocketId, _role.ToString());
        }

        /// <summary>
        /// The rocket's flight ends at <paramref name="point"/>: the server detonates, a client copy
        /// parks. <paramref name="hitCollider"/> is the collider it struck, null for the air-burst
        /// timeout.
        /// </summary>
        private void Impact(Vector3 point, Vector3 heading, EnemyAI enemy, Collider hitCollider)
        {
            if (_role == CopyRole.Authoritative)
            {
                _finished = true;
                transform.position = point;
                bool hasEnemy = enemy != null;
                LogDetonation(point, enemy, hitCollider);
                RocketNet.PublishDetonation(
                    _weaponNetworkObjectId, _rocketId, point, heading, hasEnemy,
                    hasEnemy ? enemy.NetworkObjectId : 0UL, _shooterClientId,
                    _killRange, _damageRange, _playerDamage, _directHitDamage, _selfDamage);
                return;
            }

            // A client's cast can differ from the server's by a frame. Park out of sight until the
            // server's exact blast arrives rather than staging a divergent local one.
            _parked = true;
            transform.position = point;
            if (_visual != null)
                _visual.SetActive(false);
            _fx?.Suspend();
        }

        /// <summary>
        /// The authoritative copy's single receipt for its detonation, at Info so a default
        /// BepInEx profile shows it: why it detonated (<see cref="RocketRules.ResolveDetonateReason"/>),
        /// on what, and where.
        /// </summary>
        private void LogDetonation(Vector3 point, EnemyAI enemy, Collider hitCollider)
        {
            bool struck = hitCollider != null;
            bool hasEnemy = enemy != null;
            PlayerControllerB player = struck && !hasEnemy ? hitCollider.GetComponentInParent<PlayerControllerB>() : null;
            RocketDetonateReason reason = RocketRules.ResolveDetonateReason(struck, hasEnemy, player != null);

            string target;
            switch (reason)
            {
                case RocketDetonateReason.Enemy:
                    target = enemy.enemyType != null ? enemy.enemyType.enemyName : enemy.gameObject.name;
                    break;
                case RocketDetonateReason.Player:
                    target = player.playerUsername;
                    break;
                case RocketDetonateReason.World:
                    target = hitCollider.gameObject.name;
                    break;
                default:
                    target = "none";
                    break;
            }

            Plugin.Log?.LogInfo(
                $"{LogPrefix} detonate reason={RocketRules.DetonateReasonLabel(reason)} target={target} " +
                $"rocket={_rocketId} at={point.ToString("F2")}");
        }

        /// <summary>
        /// Nearest accepted hit on the segment: the environment and players by a ray with triggers
        /// ignored, then the enemy layer by a sphere sweep of <see cref="RocketRules.EnemyFuseRadiusMeters"/>
        /// with triggers included, because enemy hitboxes are triggers and too coarse for a ray. The
        /// ray never sees the enemy layer. It runs first and its hits are all read before the sweep
        /// reuses <see cref="HitBuffer"/>. Each enemy contact resolves its enemy once: one with no
        /// live enemy is passed over, any other is judged against the ray's nearest accepted hit
        /// (<see cref="EnemyContactInReach"/>). An enemy hit is placed on the rocket's own path
        /// (<see cref="RocketRules.FuseContactDistance"/>), never at the sweep's hit point, which is
        /// zero for a hitbox the sweep starts inside. <paramref name="segmentAge"/> is the flight age
        /// where the segment starts, which is what the shooter grace in
        /// <see cref="RocketRules.AcceptsCollider"/> and the launch window in
        /// <see cref="RocketRules.AcceptsEnemyContactAtLaunch"/> are measured against.
        /// <paramref name="hitCollider"/> is the accepted hit's collider.
        /// </summary>
        private bool TryCast(
            Vector3 from, Vector3 to, float segmentAge, out Vector3 point, out EnemyAI enemy, out Collider hitCollider)
        {
            point = to;
            enemy = null;
            hitCollider = null;

            Vector3 delta = to - from;
            float distance = delta.magnitude;
            if (distance < MinSegmentMeters)
                return false;
            Vector3 direction = delta / distance;

            StartOfRound round = StartOfRound.Instance;
            int worldMask = (round != null
                ? round.collidersAndRoomMaskAndDefault | round.playersMask
                : Physics.DefaultRaycastLayers) & ~EnemyMask;

            float best = float.PositiveInfinity;
            bool found = false;

            int count = Physics.RaycastNonAlloc(
                from, direction, HitBuffer, distance, worldMask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < count; i++)
            {
                RaycastHit hit = HitBuffer[i];
                Consider(
                    hit.collider, null, hit.distance, hit.point, fromEnemyQuery: false, segmentAge,
                    ref best, ref point, ref enemy, ref hitCollider, ref found);
            }

            // The nearest accepted world hit, before an enemy contact can replace it.
            bool worldHit = found;
            float worldDistance = best;

            count = Physics.SphereCastNonAlloc(
                from, RocketRules.EnemyFuseRadiusMeters, direction, HitBuffer, distance, EnemyMask,
                QueryTriggerInteraction.Collide);
            for (int i = 0; i < count; i++)
            {
                RaycastHit hit = HitBuffer[i];
                float along = RocketRules.FuseContactDistance(hit.distance, distance);
                if (along >= best)
                    continue;

                Collider collider = hit.collider;
                if (collider == null)
                    continue;
                EnemyAI hitEnemy = ResolveHitboxEnemy(collider);
                if (hitEnemy == null || hitEnemy.isEnemyDead)
                {
                    LogIgnoredEnemyCollider(collider, hitEnemy, "no-live-enemy");
                    continue;
                }

                Vector3 pathPoint = from + direction * along;
                if (!EnemyContactInReach(
                        collider, hitEnemy, hit.distance, hit.point, from, direction, distance, pathPoint,
                        segmentAge, worldMask, worldHit, worldDistance))
                    continue;

                Consider(
                    collider, hitEnemy, along, pathPoint, fromEnemyQuery: true, segmentAge,
                    ref best, ref point, ref enemy, ref hitCollider, ref found);
            }

            return found;
        }

        /// <summary>One cast hit, at <paramref name="distance"/> along the segment and
        /// <paramref name="hitPoint"/>, with <paramref name="hitEnemy"/> its live enemy (null for the
        /// world ray); it replaces the best so far when nearer and accepted by
        /// <see cref="RocketRules.AcceptsCollider"/>.</summary>
        private void Consider(
            Collider collider, EnemyAI hitEnemy, float distance, Vector3 hitPoint, bool fromEnemyQuery,
            float segmentAge, ref float best, ref Vector3 point, ref EnemyAI enemy, ref Collider hitCollider,
            ref bool found)
        {
            if (collider == null || distance >= best)
                return;

            bool enemyDead = hitEnemy != null && hitEnemy.isEnemyDead;
            Transform hitTransform = collider.transform;
            bool belongsToWeapon = _weaponRoot != null && hitTransform.IsChildOf(_weaponRoot);
            bool belongsToShooter = _shooterRoot != null && hitTransform.IsChildOf(_shooterRoot);
            if (!RocketRules.AcceptsCollider(
                    fromEnemyQuery, collider.isTrigger, hitEnemy != null, enemyDead,
                    belongsToWeapon, belongsToShooter, segmentAge))
                return;

            best = distance;
            point = hitPoint;
            enemy = hitEnemy;
            hitCollider = collider;
            found = true;
        }

        /// <summary>
        /// Whether a live enemy's contact can reach the rocket at all; <see cref="Consider"/> then
        /// judges its collider. The contact's hitbox surface is the sweep's <paramref name="hitPoint"/>,
        /// or, for an overlap at the segment start (distance 0, no hit point), the hitbox's point
        /// nearest <paramref name="from"/>.
        /// <list type="bullet">
        /// <item>Inside: the hitbox contains the segment start. Accepted; nothing can stand between.</item>
        /// <item>Line-struck: the flight line itself enters the hitbox within the segment, before any
        /// world hit. Accepted, as the bare ray accepted it: the world ray already proves nothing solid
        /// lies on the line before that.</item>
        /// <item>Launch window (<see cref="RocketRules.AcceptsEnemyContactAtLaunch"/>): until the rocket
        /// is both <see cref="RocketRules.ShooterGraceSeconds"/> old and
        /// <see cref="RocketRules.LaunchArmMeters"/> from its launch point (a redirect moves neither),
        /// only those two count, so an enemy clinging to, beside or just ahead of the shooter off the
        /// line never fuses it in the shooter's face.</item>
        /// <item>Anything else is a proximity contact: refused without a surface point (a non-convex
        /// mesh at the segment start), when its surface lies at or behind the world hit
        /// (<see cref="RocketRules.EnemyContactBehindWorldHit"/>), or when anything on
        /// <paramref name="worldMask"/> stands between <paramref name="pathPoint"/> and it, so the
        /// fuse never reaches through a wall or a door.</item>
        /// </list>
        /// </summary>
        private bool EnemyContactInReach(
            Collider collider, EnemyAI hitEnemy, float sweepDistance, Vector3 hitPoint, Vector3 from,
            Vector3 direction, float segmentLength, Vector3 pathPoint, float segmentAge, int worldMask,
            bool worldHit, float worldDistance)
        {
            Vector3 surface = hitPoint;
            bool located = true;
            bool inside = false;
            if (!(sweepDistance > 0f))
            {
                located = TryClosestPoint(collider, from, out surface);
                inside = located && (surface - from).sqrMagnitude <= 1e-6f;
            }

            // A ray never reports a collider that contains its origin, so this is only asked outside.
            bool crossesPath = !inside
                && collider.Raycast(new Ray(from, direction), out RaycastHit lineHit, segmentLength)
                && !RocketRules.EnemyContactBehindWorldHit(worldDistance, worldHit, lineHit.distance);

            string rejection;
            if (!RocketRules.AcceptsEnemyContactAtLaunch(
                    segmentAge, Vector3.Distance(from, _launchPoint), inside, crossesPath))
                rejection = "launch-overlap";
            else if (inside || crossesPath)
                return true;
            else if (!located)
                rejection = "non-convex";
            else if (RocketRules.EnemyContactBehindWorldHit(worldDistance, worldHit, Vector3.Dot(surface - from, direction)))
                rejection = "behind-world";
            else if (Physics.Linecast(pathPoint, surface, worldMask, QueryTriggerInteraction.Ignore))
                rejection = "blocked";
            else
                return true;

            LogIgnoredEnemyCollider(collider, hitEnemy, rejection);
            return false;
        }

        /// <summary>The point of <paramref name="collider"/> nearest <paramref name="point"/>, which is
        /// <paramref name="point"/> itself when it lies inside. <c>ClosestPoint</c> supports box,
        /// sphere, capsule and convex mesh colliders only; for any other (a non-convex mesh) this is
        /// false and the collider counts as not containing the point, which also keeps Unity's
        /// unsupported-collider warning out of the log.</summary>
        private static bool TryClosestPoint(Collider collider, Vector3 point, out Vector3 closest)
        {
            bool supported = collider is BoxCollider || collider is SphereCollider || collider is CapsuleCollider
                || (collider is MeshCollider mesh && mesh.convex);
            closest = supported ? collider.ClosestPoint(point) : point;
            return supported;
        }

        /// <summary>
        /// The enemy behind an enemy-layer hitbox, only through its <c>EnemyAICollisionDetect</c>:
        /// on the collider itself, above it, or below it (the Forest Giant's root box carries none;
        /// its detect is on the child model container). Null without a detect, so an enemy-layer
        /// trigger that is not a hitbox never fuses the rocket.
        /// </summary>
        private static EnemyAI ResolveHitboxEnemy(Collider collider)
        {
            EnemyAICollisionDetect detect = collider.GetComponent<EnemyAICollisionDetect>();
            if (detect == null)
                detect = collider.GetComponentInParent<EnemyAICollisionDetect>();
            if (detect == null)
                detect = collider.GetComponentInChildren<EnemyAICollisionDetect>();
            return detect != null ? detect.mainScript : null;
        }

        /// <summary>Authoritative copy only, at most once per rocket: an enemy-layer collider the
        /// fuse passed over, its resolved <paramref name="enemy"/>, and why: <c>no-live-enemy</c> (it
        /// resolved none, or a dead one), else <c>launch-overlap</c>, <c>non-convex</c>,
        /// <c>behind-world</c> or <c>blocked</c> for a live enemy (<see cref="EnemyContactInReach"/>).</summary>
        private void LogIgnoredEnemyCollider(Collider collider, EnemyAI enemy, string reason)
        {
            if (_role != CopyRole.Authoritative || _loggedIgnoredEnemyCollider)
                return;

            _loggedIgnoredEnemyCollider = true;
            bool enemyDead = enemy != null && enemy.isEnemyDead;
            string enemyName = enemy == null
                ? "none"
                : enemy.enemyType != null ? enemy.enemyType.enemyName : enemy.gameObject.name;
            Plugin.Log?.LogInfo(
                $"{LogPrefix} rocket={_rocketId} ignored enemy-layer collider '{collider.gameObject.name}' " +
                $"(reason={reason}, enemy={enemyName}, dead={enemyDead}, trigger={collider.isTrigger}).");
        }

        /// <summary>Position at flight age <paramref name="t"/>, on the current arc.</summary>
        private Vector3 PositionAt(float t)
        {
            RocketRules.PositionAt(
                _spawn.x, _spawn.y, _spawn.z, _direction.x, _direction.y, _direction.z,
                _speed, _gravity, t - _arcStartAge, out float x, out float y, out float z);
            return new Vector3(x, y, z);
        }

        /// <summary>Velocity at flight age <paramref name="t"/>, on the current arc.</summary>
        private Vector3 VelocityAt(float t)
        {
            RocketRules.VelocityAt(
                _direction.x, _direction.y, _direction.z, _speed, _gravity, t - _arcStartAge,
                out float x, out float y, out float z);
            return new Vector3(x, y, z);
        }

        /// <summary>Nose along <paramref name="velocity"/> (the prefab points +Z); a degenerate
        /// velocity keeps <paramref name="fallback"/>.</summary>
        private static Quaternion Orientation(Vector3 velocity, Quaternion fallback)
        {
            if (velocity.sqrMagnitude < 1e-6f)
                return fallback;
            Vector3 forward = velocity.normalized;
            Vector3 up = Mathf.Abs(Vector3.Dot(forward, Vector3.up)) > 0.999f ? Vector3.forward : Vector3.up;
            return Quaternion.LookRotation(forward, up);
        }

        // -----------------------------------------------------------------------------------------
        // Detonation
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// The blast on this peer: the server's own detonation, or a Detonate message on a client.
        /// Runs at most once per rocket id. A rocket this peer never saw launch (a late joiner) still
        /// explodes once at the given position, presentation included: this peer's tuning for the
        /// weapon, or the RPG-7's when the weapon does not resolve here.
        /// </summary>
        internal static void ApplyDetonation(
            ulong weaponNetworkObjectId, uint rocketId, Vector3 position, Vector3 direction,
            bool hasDirectHitEnemy, ulong enemyNetworkObjectId, ulong shooterClientId,
            float killRange, float damageRange, int playerDamage, int directHitDamage, bool selfDamage)
        {
            NetworkManager manager = NetworkManager.Singleton;
            bool isServer = manager == null || manager.IsServer;
            bool localIsShooter = manager != null && manager.LocalClientId == shooterClientId;
            // Only the server and the shooter's own client need this right; see ResolveDetonation.
            bool shooterConnected = isServer
                ? manager != null && manager.ConnectedClients != null && manager.ConnectedClients.ContainsKey(shooterClientId)
                : localIsShooter;
            PlayerControllerB local = GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.localPlayerController
                : null;
            bool shooterDead = localIsShooter && (local == null || local.isPlayerDead);

            RocketDetonationPlan plan = RocketRules.ResolveDetonation(
                isServer, Detonated.Contains(rocketId), localIsShooter, shooterConnected, shooterDead,
                hasDirectHitEnemy, selfDamage);
            if (!plan.SpawnExplosion)
                return;

            Detonated.Add(rocketId);
            if (Active.TryGetValue(rocketId, out RocketProjectile rocket))
            {
                if (rocket != null)
                    rocket.Discard();
                else
                    Active.Remove(rocketId);
            }

            Plugin.Log?.LogDebug(
                $"{LogPrefix} rocket={rocketId} weapon={weaponNetworkObjectId} detonated at {position} " +
                $"server={isServer} shooter={shooterClientId} localIsShooter={localIsShooter} " +
                $"directHit={plan.ApplyDirectHit} attackerLocal={plan.DirectHitAttackerIsLocalPlayer} " +
                $"suppressSelf={plan.SuppressLocalSelfDamage}.");

            if (plan.ApplyDirectHit)
                ApplyDirectHit(
                    enemyNetworkObjectId, directHitDamage, direction,
                    plan.DirectHitAttackerIsLocalPlayer ? local : null);

            Y4NGZWeaponBase weapon = ResolveWeapon(weaponNetworkObjectId);
            RocketTuning presentation = PresentationTuning(weapon != null ? weapon.ConfigId : WeaponCatalog.Rpg7Id);
            SpawnExplosion(position, killRange, damageRange, playerDamage, plan.SuppressLocalSelfDamage, presentation);
        }

        /// <summary>
        /// The rocket's own strike, on the one peer <see cref="RocketRules.ResolveDetonation"/>
        /// chose. With an attacker vanilla applies it here and fans it out to everyone else; with a
        /// null attacker it reaches every client through the server, so it must run on one peer only.
        /// </summary>
        private static void ApplyDirectHit(ulong enemyNetworkObjectId, int damage, Vector3 direction, PlayerControllerB attacker)
        {
            if (damage <= 0)
                return;

            EnemyAI enemy = ResolveEnemy(enemyNetworkObjectId);
            if (enemy == null || enemy.isEnemyDead)
                return;

            try
            {
                enemy.HitEnemyOnLocalClient(damage, direction, attacker, playHitSFX: true);
            }
            catch (Exception e)
            {
                WarnOnce("directhit", $"{LogPrefix} Direct hit on {enemy.name} threw: {e.Message}");
            }
        }

        /// <summary>
        /// The blast's damage, then its presentation. The damage is vanilla's
        /// <c>Landmine.SpawnExplosion</c> without its own effect, which vanilla parents under a map
        /// props container orbit does not have. The presentation is this peer's own
        /// (<paramref name="tuning"/>, #680): the scaled vanilla effect, the far blast clip and the
        /// noise enemies hear, each guarded on its own so none can break the damage or another part.
        /// The effect's own mine detonation is silenced only when the far blast clip is loaded and
        /// about to play. A null <paramref name="tuning"/> keeps the effect at vanilla size and sound
        /// and skips the rest.
        /// </summary>
        private static void SpawnExplosion(
            Vector3 position, float killRange, float damageRange, int playerDamage, bool suppressLocalSelfDamage,
            RocketTuning tuning)
        {
            LocalSelfDamageSuppressed = suppressLocalSelfDamage;
            try
            {
                Landmine.SpawnExplosion(
                    position,
                    spawnExplosionEffect: false,
                    killRange: killRange,
                    damageRange: damageRange,
                    nonLethalDamage: playerDamage,
                    physicsForce: 0f);
            }
            catch (Exception e)
            {
                WarnOnce("explosion", $"{LogPrefix} Landmine.SpawnExplosion threw: {e}");
            }
            finally
            {
                LocalSelfDamageSuppressed = false;
            }

            try
            {
                bool silenceVanilla = tuning != null && RocketPresentation.BlastClip != null;
                RocketPresentation.SpawnExplosionEffect(
                    position, tuning != null ? tuning.ExplosionEffectScale : 1f, silenceVanilla);
            }
            catch (Exception e)
            {
                WarnOnce("effect", $"{LogPrefix} Explosion effect threw: {e.Message}");
            }

            if (tuning == null)
                return;

            try
            {
                RocketPresentation.PlayBlast(position, tuning);
            }
            catch (Exception e)
            {
                WarnOnce("blast", $"{LogPrefix} Blast sound threw: {e.Message}");
            }

            try
            {
                PlayBlastNoise(position, tuning);
            }
            catch (Exception e)
            {
                WarnOnce("noise", $"{LogPrefix} Blast noise threw: {e.Message}");
            }
        }

        /// <summary>The noise enemies hear from the blast, on every peer like the shot's; inside the
        /// ship's room with the hangar doors shut it counts as inside the closed ship. A range of zero
        /// emits nothing.</summary>
        private static void PlayBlastNoise(Vector3 position, RocketTuning tuning)
        {
            float range = Mathf.Clamp(tuning.BlastNoiseRangeMeters, 0f, RocketRules.MaxBlastNoiseRangeMeters);
            RoundManager roundManager = RoundManager.Instance;
            if (!(range > 0f) || roundManager == null)
                return;

            StartOfRound round = StartOfRound.Instance;
            bool inClosedShip = round != null
                && round.hangarDoorsClosed
                && round.shipInnerRoomBounds != null
                && round.shipInnerRoomBounds.bounds.Contains(position);
            roundManager.PlayAudibleNoise(
                position, range, Mathf.Clamp01(tuning.BlastNoiseLoudness), 0, inClosedShip, BlastNoiseId);
        }

        // -----------------------------------------------------------------------------------------
        // Lifecycle
        // -----------------------------------------------------------------------------------------

        /// <summary>Every rocket on this peer removed without a blast or a lingering trail, every
        /// trail already left behind and every blast still sounding cleared, and the exploded-id
        /// memory forgotten. Ship leave, end of game, round start and disconnect. The rocket id
        /// counter survives: ids stay unique for the whole session.</summary>
        internal static void DestroyAllActive()
        {
            var snapshot = new List<RocketProjectile>(Active.Count + Pending.Count);
            snapshot.AddRange(Active.Values);
            snapshot.AddRange(Pending.Values);
            Active.Clear();
            Pending.Clear();
            for (int i = 0; i < snapshot.Count; i++)
            {
                RocketProjectile rocket = snapshot[i];
                if (rocket == null)
                    continue;
                rocket._finished = true;
                Destroy(rocket.gameObject);
            }

            RocketPresentation.DestroyLingering();
            RocketPresentation.StopAllBlasts();
            Detonated.Clear();
            LocalSelfDamageSuppressed = false;
        }

        /// <summary>Disconnect: everything <see cref="DestroyAllActive"/> clears, plus the rocket id
        /// counter, which belongs to the session that is ending.</summary>
        internal static void ResetSession()
        {
            DestroyAllActive();
            _lastRocketId = 0u;
        }

        private void Discard()
        {
            _finished = true;
            Unregister();
            _fx?.DetachForLinger();
            Destroy(gameObject);
        }

        private void OnDestroy()
        {
            Unregister();
        }

        private void Unregister()
        {
            if (_rocketId != 0u && Active.TryGetValue(_rocketId, out RocketProjectile active) && active == this)
                Active.Remove(_rocketId);
            if (_role == CopyRole.Predicted && Pending.TryGetValue(_pendingKey, out RocketProjectile pending) && pending == this)
                Pending.Remove(_pendingKey);
        }

        // -----------------------------------------------------------------------------------------
        // Visual
        // -----------------------------------------------------------------------------------------

        /// <summary>The bundled rocket with everything physical or networked stripped, or a small
        /// stand-in when the prefab is missing. <paramref name="parent"/> is inactive.</summary>
        private static GameObject AttachVisual(Transform parent, string weaponId)
        {
            GameObject prefab = WeaponModelRuntimeAssets.LoadProjectilePrefab(
                string.IsNullOrEmpty(weaponId) ? WeaponCatalog.Rpg7Id : weaponId);
            if (prefab != null)
            {
                GameObject visual = null;
                try
                {
                    visual = Instantiate(prefab, parent, false);
                    visual.name = prefab.name;
                    StripPhysicsAndNetwork(visual);
                    return visual;
                }
                catch (Exception e)
                {
                    WarnOnce("visual", $"{LogPrefix} '{prefab.name}' could not be instanced; using the stand-in: {e.Message}");
                    if (visual != null)
                        DestroyImmediate(visual);
                }
            }

            return AttachFallbackVisual(parent, weaponId);
        }

        /// <summary>Everything networked or physical removed from <paramref name="visual"/>: the rocket's
        /// own visual and the exhaust's vanilla clones (<see cref="RocketPresentation"/>).</summary>
        internal static void StripPhysicsAndNetwork(GameObject visual)
        {
            foreach (NetworkBehaviour behaviour in visual.GetComponentsInChildren<NetworkBehaviour>(true))
                DestroyImmediate(behaviour);
            foreach (NetworkObject networkObject in visual.GetComponentsInChildren<NetworkObject>(true))
                DestroyImmediate(networkObject);
            foreach (Joint joint in visual.GetComponentsInChildren<Joint>(true))
                DestroyImmediate(joint);
            foreach (Rigidbody body in visual.GetComponentsInChildren<Rigidbody>(true))
                DestroyImmediate(body);
            // Immediately, not at end of frame: the rocket's own cast runs this frame and must not
            // find its own body.
            foreach (Collider collider in visual.GetComponentsInChildren<Collider>(true))
                DestroyImmediate(collider);
        }

        private static GameObject AttachFallbackVisual(Transform parent, string weaponId)
        {
            GameObject body = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            Collider collider = body.GetComponent<Collider>();
            if (collider != null)
                DestroyImmediate(collider);

            body.name = "Y4NGZ_RocketFallback";
            body.transform.SetParent(parent, false);
            // A 0.7 m body lying along +Z behind the pivot, which is the nose.
            body.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            body.transform.localScale = new Vector3(0.09f, 0.35f, 0.09f);
            body.transform.localPosition = new Vector3(0f, 0f, -0.35f);

            Renderer renderer = body.GetComponent<Renderer>();
            Material[] materials = WeaponModelRuntimeAssets.LoadWeaponMaterials(
                string.IsNullOrEmpty(weaponId) ? WeaponCatalog.Rpg7Id : weaponId);
            if (renderer != null && materials != null && materials.Length > 0 && materials[0] != null)
                renderer.sharedMaterial = materials[0];
            return body;
        }

        /// <summary>Drops the visual's trail and particle history after a redirect jump, finding the
        /// trails and particles on the first one, and restarts the exhaust, which is not under the
        /// visual.</summary>
        private void ClearTrails()
        {
            if (_trails == null && _visual != null)
            {
                _trails = _visual.GetComponentsInChildren<TrailRenderer>(true);
                _particles = _visual.GetComponentsInChildren<ParticleSystem>(true);
            }

            if (_trails != null)
            {
                for (int i = 0; i < _trails.Length; i++)
                {
                    if (_trails[i] != null)
                        _trails[i].Clear();
                }
            }

            if (_particles != null)
            {
                for (int i = 0; i < _particles.Length; i++)
                {
                    if (_particles[i] != null)
                        _particles[i].Clear(false);
                }
            }

            _fx?.RestartParticles();
        }

        // -----------------------------------------------------------------------------------------
        // Lookups
        // -----------------------------------------------------------------------------------------

        private static Y4NGZWeaponBase ResolveWeapon(ulong networkObjectId)
        {
            NetworkObject networkObject = ResolveNetworkObject(networkObjectId);
            return networkObject != null ? networkObject.GetComponent<Y4NGZWeaponBase>() : null;
        }

        /// <summary>This peer's presentation tuning (#680) for a rocket of <paramref name="weaponId"/>:
        /// that weapon's, else the RPG-7's; null only when neither has rocket tuning.</summary>
        private static RocketTuning PresentationTuning(string weaponId)
        {
            RocketTuning tuning = string.IsNullOrEmpty(weaponId) ? null : WeaponCatalog.ById(weaponId)?.Rocket;
            return tuning ?? WeaponCatalog.ById(WeaponCatalog.Rpg7Id)?.Rocket;
        }

        private static EnemyAI ResolveEnemy(ulong networkObjectId)
        {
            NetworkObject networkObject = ResolveNetworkObject(networkObjectId);
            return networkObject != null ? networkObject.GetComponent<EnemyAI>() : null;
        }

        private static NetworkObject ResolveNetworkObject(ulong networkObjectId)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || manager.SpawnManager == null)
                return null;
            manager.SpawnManager.SpawnedObjects.TryGetValue(networkObjectId, out NetworkObject networkObject);
            return networkObject;
        }

        /// <summary>The player whose Netcode client id is <paramref name="actualClientId"/>; null
        /// when nobody controls that slot.</summary>
        private static PlayerControllerB ResolvePlayer(ulong actualClientId)
        {
            PlayerControllerB[] players = StartOfRound.Instance != null ? StartOfRound.Instance.allPlayerScripts : null;
            if (players == null)
                return null;
            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB player = players[i];
                if (player != null
                    && (player.isPlayerControlled || player.isPlayerDead)
                    && player.actualClientId == actualClientId)
                    return player;
            }
            return null;
        }

        private static void WarnOnce(string key, string message)
        {
            if (Warned.Add(key))
                Plugin.Log?.LogWarning(message);
        }
    }
}
