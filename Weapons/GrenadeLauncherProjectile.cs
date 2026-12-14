using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// One launched 40mm grenade round on one peer. Server-authoritative simulation:
    /// impacts at or past <see cref="GrenadeLauncherTuning.ArmingDistanceMeters"/> detonate
    /// immediately; point-blank impacts inside the arming safety distance bounce onto a short
    /// fallback fuse so the user does not insta-kill themselves on a doorway frame.
    /// Supports <see cref="ExternalWeapons.LiveShotRedirect"/> (Portal Gun portals).
    /// </summary>
    internal sealed class GrenadeLauncherProjectile : MonoBehaviour
    {
        private enum CopyRole
        {
            Authoritative,
            Predicted,
            Visual,
        }

        private const string LogPrefix = "[Y4NGZGL]";
        private const int EnemyLayer = 19;
        private const int EnemyMask = 1 << EnemyLayer;
        private const int BlastNoiseId = 1842;
        private const float MinSegmentMeters = 1e-4f;
        private const int MaxRedirects = 8;

        private static readonly Dictionary<uint, GrenadeLauncherProjectile> Active =
            new Dictionary<uint, GrenadeLauncherProjectile>();
        private static readonly Dictionary<(ulong, uint), GrenadeLauncherProjectile> Pending =
            new Dictionary<(ulong, uint), GrenadeLauncherProjectile>();
        private static readonly HashSet<uint> Detonated = new HashSet<uint>();
        private static readonly RaycastHit[] HitBuffer = new RaycastHit[32];

        private static uint _lastGrenadeId;
        private static Material _fallbackShellMat;
        private static Material _fallbackNoseMat;
        private static Material _trailMat;

        internal static bool LocalSelfDamageSuppressed { get; private set; }

        private CopyRole _role;
        private uint _grenadeId;
        private (ulong, uint) _pendingKey;
        private ulong _weaponNetworkObjectId;
        private string _weaponId;
        private Transform _weaponRoot;
        private Transform _shooterRoot;
        private ulong _shooterClientId;

        private Vector3 _position;
        private Vector3 _velocity;
        private float _gravity;
        private float _armingDistance;
        private float _fallbackFuseDuration;
        private float _fallbackFuseRemaining = -1f;
        private float _maxFlight;
        private float _age;
        private float _distanceTraveled;
        private float _createdAt;
        private int _bounceCount;
        private bool _resting;
        private bool _launchReceived;
        private bool _parked;
        private bool _finished;
        private int _redirects;

        // Authoritative blast tuning fixed at launch.
        private float _killRange;
        private float _damageRange;
        private int _playerDamage;
        private int _directHitDamage;
        private bool _selfDamage;

        private GameObject _visual;
        private TrailRenderer _trail;

        internal static uint SpawnAuthoritative(
            Y4NGZWeaponBase weapon, Vector3 spawn, Vector3 direction, GrenadeLauncherTuning tuning,
            PlayerControllerB shooter)
        {
            if (weapon == null || tuning == null || shooter == null)
                return 0u;

            uint grenadeId = NextGrenadeId();
            GrenadeLauncherProjectile proj = Create(
                CopyRole.Authoritative, grenadeId, default, weapon.NetworkObjectId, weapon.ConfigId,
                spawn, direction,
                tuning.SpeedMetersPerSecond, tuning.GravityMetersPerSecondSquared,
                tuning.ArmingDistanceMeters, tuning.FallbackFuseSeconds, tuning.MaxFlightSeconds,
                weapon.transform, shooter.transform, shooter.actualClientId);
            proj._launchReceived = true;
            proj._killRange = tuning.KillRangeMeters;
            proj._damageRange = tuning.DamageRangeMeters;
            proj._playerDamage = tuning.PlayerDamage;
            proj._directHitDamage = tuning.DirectHitEnemyDamage;
            proj._selfDamage = tuning.SelfDamage;
            return grenadeId;
        }

        internal static void SpawnPredicted(
            Y4NGZWeaponBase weapon, uint shotId, Vector3 spawn, Vector3 direction, GrenadeLauncherTuning tuning,
            PlayerControllerB shooter)
        {
            if (weapon == null || tuning == null)
                return;

            Create(
                CopyRole.Predicted, 0u, (weapon.NetworkObjectId, shotId), weapon.NetworkObjectId, weapon.ConfigId,
                spawn, direction,
                tuning.SpeedMetersPerSecond, tuning.GravityMetersPerSecondSquared,
                tuning.ArmingDistanceMeters, tuning.FallbackFuseSeconds, tuning.MaxFlightSeconds,
                weapon.transform, shooter != null ? shooter.transform : null,
                shooter != null ? shooter.actualClientId : 0UL);
        }

        internal static void OnLaunchReceived(
            ulong weaponNetworkObjectId, uint shotId, uint grenadeId, Vector3 spawn, Vector3 direction,
            float speed, float gravity, float armingDistance, float fallbackFuse, float maxFlight,
            ulong shooterClientId)
        {
            if (grenadeId == 0u)
                return;

            NetworkManager manager = NetworkManager.Singleton;
            bool isServer = manager == null || manager.IsServer;
            if (!isServer && (Active.ContainsKey(grenadeId) || Detonated.Contains(grenadeId)))
                return;

            Pending.TryGetValue((weaponNetworkObjectId, shotId), out GrenadeLauncherProjectile predicted);
            bool hasPredictedCopy = predicted != null
                && !predicted._launchReceived
                && manager != null
                && manager.LocalClientId == shooterClientId;

            switch (RocketRules.ResolveLaunch(isServer, hasPredictedCopy))
            {
                case RocketLaunchAction.Rebase:
                    predicted.Rebase(grenadeId, spawn, direction, speed, gravity, armingDistance, fallbackFuse, maxFlight, shooterClientId);
                    return;

                case RocketLaunchAction.SpawnVisual:
                {
                    Y4NGZWeaponBase weapon = ResolveWeapon(weaponNetworkObjectId);
                    PlayerControllerB shooter = ResolvePlayer(shooterClientId);
                    GrenadeLauncherProjectile visual = Create(
                        CopyRole.Visual, grenadeId, default, weaponNetworkObjectId,
                        weapon != null ? weapon.ConfigId : WeaponCatalog.GrenadeLauncherId,
                        spawn, direction, speed, gravity, armingDistance, fallbackFuse, maxFlight,
                        weapon != null ? weapon.transform : null,
                        shooter != null ? shooter.transform : null,
                        shooterClientId);
                    visual._launchReceived = true;
                    return;
                }
            }
        }

        internal static void OnBounceReceived(
            uint grenadeId, Vector3 position, Vector3 newVelocity, float fallbackFuseRemaining, int bounceCount)
        {
            if (!Active.TryGetValue(grenadeId, out GrenadeLauncherProjectile proj) || proj == null || proj._finished)
                return;

            proj._position = position;
            proj._velocity = newVelocity;
            proj._resting = newVelocity.sqrMagnitude < 1e-4f;
            proj._fallbackFuseRemaining = fallbackFuseRemaining;
            proj._bounceCount = bounceCount;
            proj._parked = false;
            proj.transform.position = position;
            if (proj._visual != null && !proj._visual.activeSelf)
                proj._visual.SetActive(true);
            proj.PlayBounceAudio();
        }

        private static GrenadeLauncherProjectile Create(
            CopyRole role, uint grenadeId, (ulong, uint) pendingKey, ulong weaponNetworkObjectId, string weaponId,
            Vector3 spawn, Vector3 direction, float speed, float gravity, float armingDistance, float fallbackFuse,
            float maxFlight, Transform weaponRoot, Transform shooterRoot, ulong shooterClientId)
        {
            if (role == CopyRole.Predicted && Pending.TryGetValue(pendingKey, out GrenadeLauncherProjectile older))
                older.Finish();

            var go = new GameObject($"Y4NGZ_GL40mm_{grenadeId}");
            go.transform.position = spawn;
            Vector3 dir = direction.sqrMagnitude > 1e-6f ? direction.normalized : Vector3.forward;
            go.transform.rotation = Quaternion.LookRotation(dir, Vector3.up);

            GrenadeLauncherProjectile proj = go.AddComponent<GrenadeLauncherProjectile>();
            proj._role = role;
            proj._grenadeId = grenadeId;
            proj._pendingKey = pendingKey;
            proj._weaponNetworkObjectId = weaponNetworkObjectId;
            proj._weaponId = weaponId;
            proj._weaponRoot = weaponRoot;
            proj._shooterRoot = shooterRoot;
            proj._shooterClientId = shooterClientId;
            proj._position = spawn;
            proj._velocity = dir * GrenadeLauncherRules.ClampSpeed(speed);
            proj._gravity = GrenadeLauncherRules.ClampGravity(gravity);
            proj._armingDistance = GrenadeLauncherRules.ClampArmingDistance(armingDistance);
            proj._fallbackFuseDuration = GrenadeLauncherRules.ClampFallbackFuse(fallbackFuse);
            proj._maxFlight = Mathf.Max(0.5f, maxFlight);
            proj._createdAt = Time.time;

            proj.AttachVisual();

            if (grenadeId != 0u)
                Active[grenadeId] = proj;
            else if (role == CopyRole.Predicted)
                Pending[pendingKey] = proj;

            return proj;
        }

        private void Rebase(
            uint grenadeId, Vector3 spawn, Vector3 direction, float speed, float gravity,
            float armingDistance, float fallbackFuse, float maxFlight, ulong shooterClientId)
        {
            Pending.Remove(_pendingKey);
            _grenadeId = grenadeId;
            _launchReceived = true;
            _parked = false;
            _resting = false;
            _position = spawn;
            Vector3 dir = direction.sqrMagnitude > 1e-6f ? direction.normalized : Vector3.forward;
            _velocity = dir * GrenadeLauncherRules.ClampSpeed(speed);
            _gravity = GrenadeLauncherRules.ClampGravity(gravity);
            _armingDistance = GrenadeLauncherRules.ClampArmingDistance(armingDistance);
            _fallbackFuseDuration = GrenadeLauncherRules.ClampFallbackFuse(fallbackFuse);
            _maxFlight = Mathf.Max(0.5f, maxFlight);
            _shooterClientId = shooterClientId;
            _age = 0f;
            _distanceTraveled = 0f;
            _fallbackFuseRemaining = -1f;
            _bounceCount = 0;
            _redirects = 0;
            Active[grenadeId] = this;

            transform.position = spawn;
            transform.rotation = Quaternion.LookRotation(dir, Vector3.up);
            if (_trail != null)
                _trail.Clear();
            if (_visual != null && !_visual.activeSelf)
                _visual.SetActive(true);
        }

        private void Update()
        {
            if (_finished)
                return;

            float dt = Mathf.Min(Time.deltaTime, 0.05f);
            if (dt <= 0f)
                return;

            if (_role == CopyRole.Predicted && !_launchReceived
                && Time.time - _createdAt > GrenadeLauncherRules.PredictedLaunchTimeoutSeconds)
            {
                Finish();
                return;
            }

            if (_role != CopyRole.Authoritative
                && Time.time - _createdAt > _maxFlight + GrenadeLauncherRules.ClientCleanupGraceSeconds)
            {
                Finish();
                return;
            }

            _age += dt;

            // Tick active sub-arming fallback fuse
            if (_fallbackFuseRemaining >= 0f)
            {
                _fallbackFuseRemaining -= dt;
                if (_role == CopyRole.Authoritative && _fallbackFuseRemaining <= 0f)
                {
                    DetonateServer(_position, _velocity.sqrMagnitude > 1e-4f ? _velocity.normalized : Vector3.up,
                        null, GrenadeDetonateReason.FallbackFuse);
                    return;
                }
            }

            if (_role == CopyRole.Authoritative && _age >= _maxFlight)
            {
                DetonateServer(_position, _velocity.sqrMagnitude > 1e-4f ? _velocity.normalized : Vector3.forward,
                    null, GrenadeDetonateReason.Timeout);
                return;
            }

            if (_parked || _resting)
                return;

            // Step ballistic motion
            GrenadeLauncherRules.StepBallistic(
                _position.x, _position.y, _position.z,
                _velocity.x, _velocity.y, _velocity.z,
                _gravity, dt,
                out float nx, out float ny, out float nz,
                out float nvx, out float nvy, out float nvz);

            Vector3 nextPos = new Vector3(nx, ny, nz);
            Vector3 nextVel = new Vector3(nvx, nvy, nvz);
            Vector3 seg = nextPos - _position;
            float segLen = seg.magnitude;

            if (segLen >= MinSegmentMeters)
            {
                Vector3 segDir = seg / segLen;

                // Portal Gun redirect support
                if (_redirects < MaxRedirects
                    && TryRedirectSegment(_position, segDir, segLen, out Vector3 exitPos, out Vector3 exitDir, out float remaining))
                {
                    _redirects++;
                    float speed = nextVel.magnitude;
                    _position = exitPos;
                    _velocity = exitDir * speed;
                    _distanceTraveled += (segLen - remaining);
                    transform.position = _position;
                    transform.rotation = Quaternion.LookRotation(exitDir, Vector3.up);
                    if (_trail != null)
                        _trail.Clear();
                    return;
                }

                // A braced Riot Shield stops frontal 40mm rounds on every copy; the authoritative copy
                // decides the block.
                if (RiotShieldDriver.TryIntersectBracedBarrier(
                    _position, segDir, segLen, _shooterRoot,
                    out Vector3 shieldPt, out Vector3 shieldNormal, out _, out RiotShieldDriver hitShield)
                    && hitShield != null)
                {
                    if (_role == CopyRole.Authoritative)
                        hitShield.ServerBlockProjectile(RiotShieldImpactKind.Heavy, shieldPt);
                    _distanceTraveled += Vector3.Distance(_position, shieldPt);
                    HandleImpact(shieldPt, shieldNormal, segDir, null, GrenadeDetonateReason.World);
                    return;
                }

                if (TrySweepImpact(_position, segDir, segLen, out Vector3 hitPoint, out Vector3 hitNormal,
                    out EnemyAI hitEnemy, out GrenadeDetonateReason reason))
                {
                    _distanceTraveled += Vector3.Distance(_position, hitPoint);
                    HandleImpact(hitPoint, hitNormal, segDir, hitEnemy, reason);
                    return;
                }

                _distanceTraveled += segLen;
            }

            _position = nextPos;
            _velocity = nextVel;
            transform.position = _position;
            if (_velocity.sqrMagnitude > 0.04f)
                transform.rotation = Quaternion.LookRotation(_velocity.normalized, Vector3.up);
        }

        private void HandleImpact(
            Vector3 hitPoint, Vector3 hitNormal, Vector3 segDir, EnemyAI hitEnemy, GrenadeDetonateReason reason)
        {
            Vector3 safePos = hitPoint + hitNormal * GrenadeLauncherRules.SurfaceStandoffMeters;
            GrenadeImpactOutcome outcome = GrenadeLauncherRules.EvaluateImpact(
                _distanceTraveled, _armingDistance, _fallbackFuseRemaining >= 0f);

            if (outcome == GrenadeImpactOutcome.ArmedDetonate)
            {
                if (_role == CopyRole.Authoritative)
                {
                    DetonateServer(safePos, segDir, hitEnemy, reason);
                }
                else
                {
                    // Park and hide client visual until authoritative Detonate arrives.
                    _position = safePos;
                    transform.position = safePos;
                    _parked = true;
                    if (_visual != null)
                        _visual.SetActive(false);
                }
                return;
            }

            // Sub-arming safety bounce onto short fallback fuse!
            _bounceCount++;
            if (_fallbackFuseRemaining < 0f)
                _fallbackFuseRemaining = _fallbackFuseDuration;

            float rx = 0f, ry = 0f, rz = 0f;
            bool stillMoving = _bounceCount <= GrenadeLauncherRules.DefaultMaxBounces
                && GrenadeLauncherRules.ReflectVelocity(
                    _velocity.x, _velocity.y, _velocity.z,
                    hitNormal.x, hitNormal.y, hitNormal.z,
                    GrenadeLauncherRules.BounceRestitution, GrenadeLauncherRules.BounceFriction,
                    out rx, out ry, out rz);

            _position = safePos;
            transform.position = safePos;

            if (stillMoving)
            {
                _velocity = new Vector3(rx, ry, rz);
            }
            else
            {
                _velocity = Vector3.zero;
                _resting = true;
            }

            PlayBounceAudio();

            if (_role == CopyRole.Authoritative)
            {
                GrenadeLauncherNet.PublishBounce(_grenadeId, _position, _velocity, _fallbackFuseRemaining, _bounceCount);
            }
        }

        private bool TrySweepImpact(
            Vector3 from, Vector3 dir, float distance,
            out Vector3 hitPoint, out Vector3 hitNormal, out EnemyAI hitEnemy, out GrenadeDetonateReason reason)
        {
            hitPoint = from + dir * distance;
            hitNormal = -dir;
            hitEnemy = null;
            reason = GrenadeDetonateReason.World;

            int worldMask = StartOfRound.Instance != null
                ? StartOfRound.Instance.collidersAndRoomMaskAndDefault
                : Physics.DefaultRaycastLayers;

            bool hasBest = false;
            float bestDist = distance + 0.001f;

            // 1. Solid world + players
            int count = Physics.RaycastNonAlloc(from, dir, HitBuffer, distance, worldMask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < count; i++)
            {
                RaycastHit h = HitBuffer[i];
                if (h.collider == null || ShouldIgnoreCollider(h.collider))
                    continue;
                if (h.distance < bestDist)
                {
                    bestDist = h.distance;
                    hitPoint = h.point;
                    hitNormal = h.normal.sqrMagnitude > 1e-4f ? h.normal.normalized : -dir;
                    hitEnemy = null;
                    PlayerControllerB hitPlayer = h.collider.GetComponentInParent<PlayerControllerB>();
                    reason = hitPlayer != null ? GrenadeDetonateReason.Player : GrenadeDetonateReason.World;
                    hasBest = true;
                }
            }

            // 2. Enemy hitboxes (triggers on Layer 19)
            int enemyHits = Physics.SphereCastNonAlloc(
                from, GrenadeLauncherRules.EnemyContactRadiusMeters, dir, HitBuffer, distance,
                EnemyMask, QueryTriggerInteraction.Collide);
            for (int i = 0; i < enemyHits; i++)
            {
                RaycastHit h = HitBuffer[i];
                if (h.collider == null || ShouldIgnoreCollider(h.collider))
                    continue;
                EnemyAICollisionDetect detect = h.collider.GetComponent<EnemyAICollisionDetect>()
                    ?? h.collider.GetComponentInParent<EnemyAICollisionDetect>();
                EnemyAI enemy = detect != null ? detect.mainScript : h.collider.GetComponentInParent<EnemyAI>();
                if (enemy == null || enemy.isEnemyDead)
                    continue;

                if (h.distance < bestDist)
                {
                    bestDist = h.distance;
                    hitPoint = h.distance > 0f ? h.point : from;
                    hitNormal = h.normal.sqrMagnitude > 1e-4f ? h.normal.normalized : -dir;
                    hitEnemy = enemy;
                    reason = GrenadeDetonateReason.Enemy;
                    hasBest = true;
                }
            }

            return hasBest;
        }

        private bool ShouldIgnoreCollider(Collider col)
        {
            if (col == null)
                return true;
            Transform t = col.transform;
            if (_weaponRoot != null && (t == _weaponRoot || t.IsChildOf(_weaponRoot)))
                return true;
            if (_age < GrenadeLauncherRules.ShooterGraceSeconds
                && _shooterRoot != null
                && (t == _shooterRoot || t.IsChildOf(_shooterRoot)))
            {
                return true;
            }
            return false;
        }

        private static bool TryRedirectSegment(
            Vector3 from, Vector3 dir, float distance,
            out Vector3 exitPos, out Vector3 exitDir, out float remaining)
        {
            exitPos = Vector3.zero;
            exitDir = Vector3.forward;
            remaining = 0f;

            IShotRedirectProvider provider = ExternalWeapons.LiveShotRedirect;
            if (provider == null)
                return false;

            try
            {
                if (provider.TryRedirect(from, dir, distance, false, default, 0f, out ShotRedirect hit)
                    && hit.ExitDirection.sqrMagnitude > 1e-6f)
                {
                    exitPos = hit.ExitOrigin;
                    exitDir = hit.ExitDirection.normalized;
                    remaining = Mathf.Max(0f, distance - hit.Consumed);
                    return true;
                }
            }
            catch (Exception e)
            {
                if (LogGate.Once("BetterArmory.GL.redirectError"))
                    Plugin.Log?.LogWarning($"{LogPrefix} Shot redirect threw: {e.Message}");
            }

            return false;
        }

        private void DetonateServer(Vector3 pos, Vector3 dir, EnemyAI directEnemy, GrenadeDetonateReason reason)
        {
            bool hasEnemy = directEnemy != null && directEnemy.NetworkObject != null;
            ulong enemyNetId = hasEnemy ? directEnemy.NetworkObjectId : 0UL;
            Plugin.Log?.LogInfo(
                $"{LogPrefix} detonate id={_grenadeId} reason={reason} dist={_distanceTraveled:F2}m bounces={_bounceCount} pos={pos}");
            GrenadeLauncherNet.PublishDetonation(
                _weaponNetworkObjectId, _grenadeId, pos, dir, hasEnemy, enemyNetId, _shooterClientId,
                _killRange, _damageRange, _playerDamage, _directHitDamage, _selfDamage);
        }

        internal static void ApplyDetonation(
            ulong weaponNetworkObjectId, uint grenadeId, Vector3 position, Vector3 direction,
            bool hasDirectHitEnemy, ulong enemyNetworkObjectId, ulong shooterClientId,
            float killRange, float damageRange, int playerDamage, int directHitDamage, bool selfDamage)
        {
            bool already = grenadeId != 0u && !Detonated.Add(grenadeId);
            if (Active.TryGetValue(grenadeId, out GrenadeLauncherProjectile active) && active != null)
                active.Finish();

            NetworkManager manager = NetworkManager.Singleton;
            bool isServer = manager == null || manager.IsServer;
            PlayerControllerB local = GameNetworkManager.Instance?.localPlayerController;
            bool localIsShooter = local != null && local.actualClientId == shooterClientId;
            PlayerControllerB shooter = ResolvePlayer(shooterClientId);
            bool shooterConnected = shooter != null && shooter.isPlayerControlled;
            bool shooterDead = shooter == null || shooter.isPlayerDead;

            RocketDetonationPlan plan = GrenadeLauncherRules.ResolveDetonation(
                isServer, already, localIsShooter, shooterConnected, shooterDead, hasDirectHitEnemy, selfDamage);

            if (!plan.SpawnExplosion)
                return;

            try
            {
                LocalSelfDamageSuppressed = plan.SuppressLocalSelfDamage;
                Landmine.SpawnExplosion(
                    position,
                    spawnExplosionEffect: true,
                    killRange: Mathf.Max(0f, killRange),
                    damageRange: Mathf.Max(0f, damageRange),
                    nonLethalDamage: Mathf.Max(0, playerDamage),
                    physicsForce: 32f);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} SpawnExplosion failed for id={grenadeId}: {e.Message}");
            }
            finally
            {
                LocalSelfDamageSuppressed = false;
            }

            if (plan.ApplyDirectHit && directHitDamage > 0 && hasDirectHitEnemy)
            {
                EnemyAI enemy = ResolveEnemy(enemyNetworkObjectId);
                if (enemy != null && !enemy.isEnemyDead)
                {
                    PlayerControllerB attacker = plan.DirectHitAttackerIsLocalPlayer ? local : null;
                    enemy.HitEnemyOnLocalClient(
                        directHitDamage,
                        hitDirection: direction.sqrMagnitude > 1e-4f ? direction.normalized : Vector3.forward,
                        playerWhoHit: attacker,
                        playHitSFX: true,
                        hitID: 1);
                }
            }

            RoundManager.Instance?.PlayAudibleNoise(position, 48f, 1.0f, 0, false, BlastNoiseId);
        }

        private void AttachVisual()
        {
            try
            {
                GameObject prefab = WeaponModelRuntimeAssets.AssetsAvailable(_weaponId)
                    ? WeaponModelRuntimeAssets.LoadProjectilePrefab(_weaponId)
                    : null;
                if (prefab != null)
                {
                    _visual = Instantiate(prefab, transform, false);
                    _visual.name = "GL40mmVisual";
                    _visual.transform.localPosition = Vector3.zero;
                    _visual.transform.localRotation = Quaternion.identity;
                    StripPhysicsAndNetwork(_visual);
                }
                else
                {
                    _visual = BuildFallbackShellVisual();
                    _visual.transform.SetParent(transform, false);
                }
            }
            catch
            {
                _visual = BuildFallbackShellVisual();
                _visual.transform.SetParent(transform, false);
            }

            // HDRP/Unlit defaults to an opaque pass and ignores the fading
            // vertex alpha. Use the bundled transparent particle shader.
            if (_trailMat == null)
                _trailMat = WeaponVfxRuntimeAssets.CreateUnlitParticleMaterial(
                    "Y4NGZ_GL_SmokeTrail", Texture2D.whiteTexture,
                    new Color(0.75f, 0.75f, 0.72f, 0.45f), additive: false);
            if (_trailMat == null)
                return;

            _trail = gameObject.AddComponent<TrailRenderer>();
            _trail.sharedMaterial = _trailMat;
            _trail.time = 0.28f;
            _trail.startWidth = 0.045f;
            _trail.endWidth = 0.14f;
            _trail.minVertexDistance = 0.08f;
            _trail.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            _trail.receiveShadows = false;
            var grad = new Gradient();
            grad.SetKeys(
                new[] { new GradientColorKey(new Color(0.9f, 0.88f, 0.82f), 0f), new GradientColorKey(new Color(0.55f, 0.55f, 0.55f), 1f) },
                new[] { new GradientAlphaKey(0.55f, 0f), new GradientAlphaKey(0f, 1f) });
            _trail.colorGradient = grad;
        }

        private static GameObject BuildFallbackShellVisual()
        {
            var root = new GameObject("GL40mmFallback");
            Shader s = Shader.Find("HDRP/Lit") ?? Shader.Find("Standard");
            if (_fallbackShellMat == null && s != null)
            {
                _fallbackShellMat = new Material(s) { name = "Y4NGZ_GL_ShellCase" };
                _fallbackShellMat.SetColor("_BaseColor", new Color(0.24f, 0.28f, 0.19f, 1f));
                _fallbackShellMat.SetColor("_Color", new Color(0.24f, 0.28f, 0.19f, 1f));
            }
            if (_fallbackNoseMat == null && s != null)
            {
                _fallbackNoseMat = new Material(s) { name = "Y4NGZ_GL_ShellNose" };
                _fallbackNoseMat.SetColor("_BaseColor", new Color(0.78f, 0.62f, 0.14f, 1f));
                _fallbackNoseMat.SetColor("_Color", new Color(0.78f, 0.62f, 0.14f, 1f));
            }

            GameObject body = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            body.transform.SetParent(root.transform, false);
            body.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            body.transform.localScale = new Vector3(0.042f, 0.045f, 0.042f);
            Destroy(body.GetComponent<Collider>());
            if (_fallbackShellMat != null)
                body.GetComponent<Renderer>().sharedMaterial = _fallbackShellMat;

            GameObject nose = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            nose.transform.SetParent(root.transform, false);
            nose.transform.localPosition = new Vector3(0f, 0f, 0.045f);
            nose.transform.localScale = new Vector3(0.041f, 0.041f, 0.052f);
            Destroy(nose.GetComponent<Collider>());
            if (_fallbackNoseMat != null)
                nose.GetComponent<Renderer>().sharedMaterial = _fallbackNoseMat;

            return root;
        }

        private void PlayBounceAudio()
        {
            AudioClip clip = WeaponSoundRegistry.GetEffectClip("gl_bounce");
            if (clip != null)
                AudioSource.PlayClipAtPoint(clip, _position, 0.85f);
            RoundManager.Instance?.PlayAudibleNoise(_position, 14f, 0.45f, 0, false, BlastNoiseId);
        }

        private static void StripPhysicsAndNetwork(GameObject root)
        {
            if (root == null)
                return;
            foreach (Collider c in root.GetComponentsInChildren<Collider>(true))
                Destroy(c);
            foreach (Rigidbody r in root.GetComponentsInChildren<Rigidbody>(true))
                Destroy(r);
            foreach (NetworkObject n in root.GetComponentsInChildren<NetworkObject>(true))
                Destroy(n);
        }

        private void Finish()
        {
            if (_finished)
                return;
            _finished = true;
            if (_grenadeId != 0u && Active.TryGetValue(_grenadeId, out GrenadeLauncherProjectile cur) && cur == this)
                Active.Remove(_grenadeId);
            if (_role == CopyRole.Predicted && Pending.TryGetValue(_pendingKey, out GrenadeLauncherProjectile p) && p == this)
                Pending.Remove(_pendingKey);
            Destroy(gameObject);
        }

        internal static void DestroyAllActive()
        {
            foreach (GrenadeLauncherProjectile p in new List<GrenadeLauncherProjectile>(Active.Values))
                if (p != null) p.Finish();
            foreach (GrenadeLauncherProjectile p in new List<GrenadeLauncherProjectile>(Pending.Values))
                if (p != null) p.Finish();
            Active.Clear();
            Pending.Clear();
            Detonated.Clear();
            LocalSelfDamageSuppressed = false;
        }

        internal static void ResetSession()
        {
            DestroyAllActive();
            _lastGrenadeId = 0u;
        }

        private static uint NextGrenadeId()
        {
            _lastGrenadeId++;
            if (_lastGrenadeId == 0u)
                _lastGrenadeId = 1u;
            return _lastGrenadeId;
        }

        private static Y4NGZWeaponBase ResolveWeapon(ulong netId)
        {
            NetworkManager m = NetworkManager.Singleton;
            if (m?.SpawnManager?.SpawnedObjects != null
                && m.SpawnManager.SpawnedObjects.TryGetValue(netId, out NetworkObject no)
                && no != null)
            {
                return no.GetComponent<Y4NGZWeaponBase>();
            }
            return null;
        }

        private static PlayerControllerB ResolvePlayer(ulong clientId)
        {
            StartOfRound sor = StartOfRound.Instance;
            if (sor?.allPlayerScripts == null)
                return null;
            for (int i = 0; i < sor.allPlayerScripts.Length; i++)
            {
                PlayerControllerB p = sor.allPlayerScripts[i];
                if (p != null && p.actualClientId == clientId)
                    return p;
            }
            return null;
        }

        private static EnemyAI ResolveEnemy(ulong netId)
        {
            NetworkManager m = NetworkManager.Singleton;
            if (m?.SpawnManager?.SpawnedObjects != null
                && m.SpawnManager.SpawnedObjects.TryGetValue(netId, out NetworkObject no)
                && no != null)
            {
                return no.GetComponent<EnemyAI>();
            }
            return null;
        }
    }
}
