using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using Y4NGZUpgrades.Weapons.Control;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Flying expanding capture net launched by the Net Gun. Server-authoritative hit sweep:
    /// widens smoothly from 0.25 m to 0.85 m over its first 6 m and flies its full range; wraps
    /// normal enemies or players through <see cref="EnemyControlEffects"/> /
    /// <see cref="PlayerControlEffects"/>, and cleanly snaps off immune massive/ethereal species.
    /// Every copy draws the modelled rope net (or a code-built one without the nets bundle) opening
    /// and growing with the distance flown, starting at this peer's drawn muzzle.
    /// </summary>
    internal sealed class NetProjectile : MonoBehaviour
    {
        private enum CopyRole { Authoritative, Predicted, Visual }

        private const string LogPrefix = "[Y4NGZNetGun]";
        private const int EnemyMask = 1 << 19;
        private const int PlayerMask = 1 << 3;
        private const float MinSegmentMeters = 1e-4f;
        private const string MuzzleNodeName = "NG_Muzzle";
        /// <summary>Width of the code-built net's web quad at scale 1.</summary>
        private const float CodeBuiltNetWidthMeters = 1f;

        private static readonly Dictionary<uint, NetProjectile> Active = new Dictionary<uint, NetProjectile>();
        private static readonly Dictionary<(ulong, uint), NetProjectile> Pending = new Dictionary<(ulong, uint), NetProjectile>();
        private static readonly HashSet<uint> Impacted = new HashSet<uint>();
        private static readonly RaycastHit[] HitBuffer = new RaycastHit[32];

        private static uint _lastNetId;
        private static Material _ropeMat;
        private static Material _weightMat;
        private static Texture2D _webTex;

        private CopyRole _role;
        private uint _netId;
        private (ulong, uint) _pendingKey;
        private ulong _weaponNetworkObjectId;
        private Transform _weaponRoot;
        private Transform _shooterRoot;
        private ulong _shooterClientId;

        private Vector3 _position;
        private Vector3 _velocity;
        private float _gravity;
        private float _maxRange;
        private float _distanceTraveled;
        private float _age;
        private float _createdAt;
        private bool _launchReceived;
        private bool _finished;

        // Authoritative snare tuning fixed at launch
        private float _enemyDuration;
        private float _playerActiveBreak;
        private float _playerMoveMult;

        private Transform _visualRoot;
        private Animator _spreadAnimator;
        /// <summary>Drawn net scale per <see cref="NetGunRules.FlightNetScale"/> unit: 1 for the modelled net.</summary>
        private float _visualWidthFactor;
        /// <summary>Distance flown that drives the drawn net's spread and size; never decreases in one copy.</summary>
        private float _spreadDistance;
        /// <summary>Drawn net start minus the true spawn, eased out over the first metres.</summary>
        private Vector3 _visualStartOffset;

        internal static uint SpawnAuthoritative(
            Y4NGZWeaponBase weapon, Vector3 spawn, Vector3 direction, NetGunTuning tuning, PlayerControllerB shooter)
        {
            if (weapon == null || tuning == null || shooter == null)
                return 0u;

            uint netId = NextNetId();
            NetProjectile proj = Create(
                CopyRole.Authoritative, netId, default, weapon.NetworkObjectId, spawn, direction,
                tuning.SpeedMetersPerSecond, tuning.GravityMetersPerSecondSquared, tuning.MaxRangeMeters,
                weapon, shooter, shooter.actualClientId);
            proj._launchReceived = true;
            proj._enemyDuration = tuning.EnemyDurationSeconds;
            proj._playerActiveBreak = tuning.PlayerActiveBreakSeconds;
            proj._playerMoveMult = tuning.PlayerSlowMultiplier;
            return netId;
        }

        internal static void SpawnPredicted(
            Y4NGZWeaponBase weapon, uint shotId, Vector3 spawn, Vector3 direction, NetGunTuning tuning, PlayerControllerB shooter)
        {
            if (weapon == null || tuning == null)
                return;

            Create(
                CopyRole.Predicted, 0u, (weapon.NetworkObjectId, shotId), weapon.NetworkObjectId, spawn, direction,
                tuning.SpeedMetersPerSecond, tuning.GravityMetersPerSecondSquared, tuning.MaxRangeMeters,
                weapon, shooter, shooter != null ? shooter.actualClientId : 0UL);
        }

        internal static void OnLaunchReceived(
            ulong weaponNetworkObjectId, uint shotId, uint netId, Vector3 spawn, Vector3 direction,
            float speed, float gravity, float maxRange, ulong shooterClientId)
        {
            if (netId == 0u)
                return;

            NetworkManager manager = NetworkManager.Singleton;
            bool isServer = manager == null || manager.IsServer;
            if (!isServer && (Active.ContainsKey(netId) || Impacted.Contains(netId)))
                return;

            Pending.TryGetValue((weaponNetworkObjectId, shotId), out NetProjectile predicted);
            bool hasPredicted = predicted != null && !predicted._launchReceived
                && manager != null && manager.LocalClientId == shooterClientId;

            switch (RocketRules.ResolveLaunch(isServer, hasPredicted))
            {
                case RocketLaunchAction.Rebase:
                    predicted.Rebase(netId, spawn, direction, speed, gravity, maxRange, shooterClientId);
                    return;

                case RocketLaunchAction.SpawnVisual:
                {
                    Y4NGZWeaponBase weapon = ResolveWeapon(weaponNetworkObjectId);
                    PlayerControllerB shooter = ResolvePlayer(shooterClientId);
                    NetProjectile vis = Create(
                        CopyRole.Visual, netId, default, weaponNetworkObjectId, spawn, direction,
                        speed, gravity, maxRange, weapon, shooter, shooterClientId);
                    vis._launchReceived = true;
                    return;
                }
            }
        }

        private static NetProjectile Create(
            CopyRole role, uint netId, (ulong, uint) pendingKey, ulong weaponNetworkObjectId,
            Vector3 spawn, Vector3 direction, float speed, float gravity, float maxRange,
            Y4NGZWeaponBase weapon, PlayerControllerB shooter, ulong shooterClientId)
        {
            if (role == CopyRole.Predicted && Pending.TryGetValue(pendingKey, out NetProjectile older))
                older.Finish();

            var go = new GameObject($"Y4NGZ_CaptureNet_{netId}");
            go.transform.position = spawn;
            Vector3 dir = direction.sqrMagnitude > 1e-6f ? direction.normalized : Vector3.forward;
            go.transform.rotation = Quaternion.LookRotation(dir, Vector3.up);

            NetProjectile proj = go.AddComponent<NetProjectile>();
            proj._role = role;
            proj._netId = netId;
            proj._pendingKey = pendingKey;
            proj._weaponNetworkObjectId = weaponNetworkObjectId;
            proj._weaponRoot = weapon != null ? weapon.transform : null;
            proj._shooterRoot = shooter != null ? shooter.transform : null;
            proj._shooterClientId = shooterClientId;
            proj._position = spawn;
            proj._velocity = dir * Mathf.Clamp(speed, 8f, 60f);
            proj._gravity = Mathf.Clamp(gravity, 0f, 30f);
            proj._maxRange = NetGunRules.ClampRange(maxRange);
            proj._createdAt = Time.time;

            proj.BuildFlyingNetVisual();
            proj._visualStartOffset = TryResolveMuzzle(weapon, out Vector3 muzzle)
                ? muzzle + dir * (NetGunRules.FlightRootAheadOfMuzzleMeters * NetGunRules.FlightNetScale(0f)) - spawn
                : Vector3.zero;
            proj.PoseFlightVisual();

            if (netId != 0u)
                Active[netId] = proj;
            else if (role == CopyRole.Predicted)
                Pending[pendingKey] = proj;

            return proj;
        }

        private void Rebase(uint netId, Vector3 spawn, Vector3 direction, float speed, float gravity, float maxRange, ulong shooterClientId)
        {
            Pending.Remove(_pendingKey);
            _netId = netId;
            _launchReceived = true;
            _position = spawn;
            Vector3 dir = direction.sqrMagnitude > 1e-6f ? direction.normalized : Vector3.forward;
            _velocity = dir * Mathf.Clamp(speed, 8f, 60f);
            _gravity = Mathf.Clamp(gravity, 0f, 30f);
            _maxRange = NetGunRules.ClampRange(maxRange);
            _shooterClientId = shooterClientId;
            _age = 0f;
            _distanceTraveled = 0f;
            Active[netId] = this;
            transform.position = spawn;
            transform.rotation = Quaternion.LookRotation(dir, Vector3.up);
        }

        private void Update()
        {
            if (_finished)
                return;

            float dt = Mathf.Min(Time.deltaTime, 0.05f);
            if (dt <= 0f)
                return;

            if (_role == CopyRole.Predicted && !_launchReceived
                && Time.time - _createdAt > NetGunRules.PredictedLaunchTimeoutSeconds)
            {
                Finish();
                return;
            }

            if (_role != CopyRole.Authoritative
                && Time.time - _createdAt > NetGunRules.DefaultMaxFlightSeconds + NetGunRules.ClientCleanupGraceSeconds)
            {
                Finish();
                return;
            }

            _age += dt;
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
                float radius = NetGunRules.CaptureRadiusAtDistance(_distanceTraveled + segLen * 0.5f);

                if (_role == CopyRole.Authoritative)
                {
                    // Braced Riot Shield blocks incoming capture nets cleanly without snaring the bearer.
                    if (RiotShieldDriver.TryIntersectBracedBarrier(
                        _position, segDir, segLen, _shooterRoot,
                        out Vector3 shieldPt, out _, out _, out RiotShieldDriver hitShield)
                        && hitShield != null)
                    {
                        hitShield.ServerBlockProjectile(RiotShieldImpactKind.Projectile, shieldPt);
                        NetGunNet.PublishImpact(_netId, NetHitOutcome.ImmuneEnemySnapOff, shieldPt);
                        Finish();
                        return;
                    }

                    if (TrySweepServer(segDir, segLen, radius, out Vector3 hitPos, out NetHitOutcome outcome,
                        out EnemyAI hitEnemy, out PlayerControllerB hitPlayer))
                    {
                        ApplyServerHit(outcome, hitPos, hitEnemy, hitPlayer);
                        return;
                    }
                }
                else
                {
                    int worldMask = StartOfRound.Instance != null
                        ? StartOfRound.Instance.collidersAndRoomMaskAndDefault
                        : Physics.DefaultRaycastLayers;
                    if (Physics.Raycast(_position, segDir, segLen, worldMask, QueryTriggerInteraction.Ignore))
                    {
                        if (_visualRoot != null)
                            _visualRoot.gameObject.SetActive(false);
                        return;
                    }
                }

                _distanceTraveled += segLen;
            }

            _position = nextPos;
            _velocity = nextVel;
            transform.position = _position;
            if (_velocity.sqrMagnitude > 0.04f)
                transform.rotation = Quaternion.LookRotation(_velocity.normalized, Vector3.up);
            PoseFlightVisual();

            if (_distanceTraveled >= _maxRange)
            {
                if (_role == CopyRole.Authoritative)
                    NetGunNet.PublishImpact(_netId, NetHitOutcome.MissOrWorld, _position);
                else
                    Finish();
            }
        }

        private bool TrySweepServer(
            Vector3 dir, float dist, float radius,
            out Vector3 hitPos, out NetHitOutcome outcome, out EnemyAI hitEnemy, out PlayerControllerB hitPlayer)
        {
            hitPos = _position + dir * dist;
            outcome = NetHitOutcome.MissOrWorld;
            hitEnemy = null;
            hitPlayer = null;

            int worldMask = StartOfRound.Instance != null
                ? StartOfRound.Instance.collidersAndRoomMaskAndDefault
                : Physics.DefaultRaycastLayers;

            float bestDist = dist + 0.001f;
            bool hasHit = false;

            // 1. World wall cutoff first (don't snare enemies through solid walls)
            float wallDist = dist + 0.001f;
            int wCount = Physics.RaycastNonAlloc(_position, dir, HitBuffer, dist, worldMask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < wCount; i++)
            {
                RaycastHit h = HitBuffer[i];
                if (h.collider == null || ShouldIgnore(h.collider))
                    continue;
                PlayerControllerB p = h.collider.GetComponentInParent<PlayerControllerB>();
                if (p != null)
                    continue; // handled below with spherecast
                if (h.distance < wallDist)
                {
                    wallDist = h.distance;
                    hitPos = h.point;
                    outcome = NetHitOutcome.MissOrWorld;
                    hasHit = true;
                }
            }

            float targetSweepDist = Mathf.Min(dist, wallDist);

            // 2. Enemies (Layer 19 triggers)
            int eCount = Physics.SphereCastNonAlloc(_position, radius, dir, HitBuffer, targetSweepDist, EnemyMask, QueryTriggerInteraction.Collide);
            for (int i = 0; i < eCount; i++)
            {
                RaycastHit h = HitBuffer[i];
                if (h.collider == null || ShouldIgnore(h.collider))
                    continue;
                EnemyAICollisionDetect det = h.collider.GetComponent<EnemyAICollisionDetect>()
                    ?? h.collider.GetComponentInParent<EnemyAICollisionDetect>();
                EnemyAI enemy = det != null ? det.mainScript : h.collider.GetComponentInParent<EnemyAI>();
                if (enemy == null || enemy.isEnemyDead)
                    continue;
                if (h.distance < bestDist)
                {
                    bestDist = h.distance;
                    hitPos = h.distance > 0f ? h.point : _position;
                    hitEnemy = enemy;
                    hitPlayer = null;
                    outcome = NetGunRules.ClassifyEnemyHit(enemy.GetType().Name, enemy.isEnemyDead);
                    hasHit = true;
                }
            }

            // 3. Players (Layer 3)
            int pCount = Physics.SphereCastNonAlloc(_position, radius * 0.75f, dir, HitBuffer, targetSweepDist, PlayerMask, QueryTriggerInteraction.Collide);
            for (int i = 0; i < pCount; i++)
            {
                RaycastHit h = HitBuffer[i];
                if (h.collider == null || ShouldIgnore(h.collider))
                    continue;
                PlayerControllerB player = h.collider.GetComponentInParent<PlayerControllerB>();
                if (player == null || player.isPlayerDead || !player.isPlayerControlled)
                    continue;
                if (player.actualClientId == _shooterClientId && _age < 0.25f)
                    continue;
                if (h.distance < bestDist)
                {
                    bestDist = h.distance;
                    hitPos = h.distance > 0f ? h.point : _position;
                    hitPlayer = player;
                    hitEnemy = null;
                    outcome = NetHitOutcome.SnarePlayer;
                    hasHit = true;
                }
            }

            return hasHit;
        }

        private void ApplyServerHit(NetHitOutcome outcome, Vector3 hitPos, EnemyAI enemy, PlayerControllerB player)
        {
            if (outcome == NetHitOutcome.SnareEnemy && enemy != null)
            {
                EnemyControlEffects.HostApply(
                    enemy, ControlEffectKind.NetSnare,
                    0f, NetGunRules.DefaultEnemyAnimMultiplier, _enemyDuration);
                Plugin.Log?.LogInfo($"{LogPrefix} snared enemy={enemy.GetType().Name} for {_enemyDuration:F1}s");
            }
            else if (outcome == NetHitOutcome.ImmuneEnemySnapOff && enemy != null)
            {
                Plugin.Log?.LogInfo($"{LogPrefix} immune species {enemy.GetType().Name} snapped net off cleanly");
            }
            else if (outcome == NetHitOutcome.SnarePlayer && player != null)
            {
                // Holding movement breaks free in the active break time, standing still in the idle one;
                // hands remain completely free.
                float idleDur = ControlRules.NetIdleBreakSeconds(_playerActiveBreak);
                PlayerControlEffects.HostApply(
                    player, ControlEffectKind.NetSnare,
                    _playerMoveMult, ControlRules.EncodeNetBreakParam(_playerActiveBreak), idleDur);
                Plugin.Log?.LogInfo($"{LogPrefix} snared player={player.actualClientId} (activeBreak={_playerActiveBreak:F1}s, idle={idleDur:F1}s)");
            }

            NetGunNet.PublishImpact(_netId, outcome, hitPos);
        }

        internal static void ApplyImpactVisual(uint netId, NetHitOutcome outcome, Vector3 position)
        {
            if (netId != 0u)
                Impacted.Add(netId);
            if (Active.TryGetValue(netId, out NetProjectile active) && active != null)
                active.Finish();

            if (outcome == NetHitOutcome.SnareEnemy || outcome == NetHitOutcome.SnarePlayer)
            {
                AudioClip wrap = WeaponSoundRegistry.GetEffectClip("netgun_capture_wrap");
                if (wrap != null) AudioSource.PlayClipAtPoint(wrap, position, 0.9f);
            }
            else if (outcome == NetHitOutcome.ImmuneEnemySnapOff)
            {
                AudioClip snap = WeaponSoundRegistry.GetEffectClip("netgun_snap_free");
                if (snap != null) AudioSource.PlayClipAtPoint(snap, position, 0.95f);
                NetWrapVisual.SpawnSnapBurst(position, 1.3f);
            }
            else
            {
                AudioClip thud = WeaponSoundRegistry.GetEffectClip("netgun_capture_wrap");
                if (thud != null) AudioSource.PlayClipAtPoint(thud, position, 0.45f);
                NetWrapVisual.SpawnSnapBurst(position, 0.65f);
            }
        }

        /// <summary>
        /// The modelled flight net under this copy at local identity (+Z along travel, corner weights
        /// leading), else the code-built web quad and four weights.
        /// </summary>
        private void BuildFlyingNetVisual()
        {
            GameObject prefab = NetGunNetAssets.FlightPrefab;
            if (prefab != null)
            {
                GameObject net = NetGunNetAssets.InstantiateFlight(transform);
                _visualRoot = net.transform;
                _spreadAnimator = net.GetComponent<Animator>();
                _visualWidthFactor = 1f;
                return;
            }

            var root = new GameObject("FlyingNet");
            root.transform.SetParent(transform, false);
            _visualRoot = root.transform;
            _visualWidthFactor = NetGunRules.FlightOpenWidthMeters / CodeBuiltNetWidthMeters;

            EnsureMaterials();

            // Web disc quad for the expanding capture net + 4 corner steel weights
            GameObject disc = GameObject.CreatePrimitive(PrimitiveType.Quad);
            disc.name = "NetWeb";
            disc.transform.SetParent(root.transform, false);
            Destroy(disc.GetComponent<Collider>());
            MeshRenderer dmr = disc.GetComponent<MeshRenderer>();
            if (dmr != null && _ropeMat != null)
                dmr.sharedMaterial = _ropeMat;

            // Backface so visible from both front and behind
            GameObject discBack = GameObject.CreatePrimitive(PrimitiveType.Quad);
            discBack.name = "NetWebBack";
            discBack.transform.SetParent(root.transform, false);
            discBack.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
            Destroy(discBack.GetComponent<Collider>());
            MeshRenderer bmr = discBack.GetComponent<MeshRenderer>();
            if (bmr != null && _ropeMat != null)
                bmr.sharedMaterial = _ropeMat;

            Vector3[] corners =
            {
                new Vector3(-0.48f, -0.48f, 0.12f),
                new Vector3( 0.48f, -0.48f, 0.12f),
                new Vector3( 0.48f,  0.48f, 0.12f),
                new Vector3(-0.48f,  0.48f, 0.12f),
            };
            for (int i = 0; i < corners.Length; i++)
            {
                GameObject w = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                w.name = $"Weight_{i}";
                w.transform.SetParent(root.transform, false);
                w.transform.localPosition = corners[i];
                w.transform.localScale = Vector3.one * 0.10f;
                Destroy(w.GetComponent<Collider>());
                MeshRenderer wmr = w.GetComponent<MeshRenderer>();
                if (wmr != null && _weightMat != null)
                    wmr.sharedMaterial = _weightMat;
            }
        }

        /// <summary>
        /// Opens and grows the drawn net with the distance flown (a rebase never closes it again) so
        /// the open net is as wide as the catch diameter, and eases it from this peer's muzzle onto
        /// the true path over <see cref="NetGunRules.VisualConvergeMeters"/>.
        /// </summary>
        private void PoseFlightVisual()
        {
            if (_visualRoot == null)
                return;

            _spreadDistance = Mathf.Max(_spreadDistance, _distanceTraveled);
            _visualRoot.localScale = Vector3.one * (NetGunRules.FlightNetScale(_spreadDistance) * _visualWidthFactor);
            if (_spreadAnimator != null && _spreadAnimator.isActiveAndEnabled)
                _spreadAnimator.SetFloat(NetGunNetAssets.SpreadParameter, NetGunRules.SpreadNormalizedTime(_spreadDistance));
            _visualRoot.position = transform.position
                + _visualStartOffset * NetGunRules.VisualOffsetWeight(_distanceTraveled);
        }

        /// <summary>
        /// Where this peer draws the Net Gun's muzzle: the local shooter's first-person prop when it
        /// is on screen, else the held world model; its <c>NG_Muzzle</c> when it has one, else the
        /// landmark muzzle. False when the weapon or its holder is unknown here.
        /// </summary>
        private static bool TryResolveMuzzle(Y4NGZWeaponBase weapon, out Vector3 muzzle)
        {
            muzzle = Vector3.zero;
            PlayerControllerB holder = weapon != null ? weapon.playerHeldBy : null;
            if (holder == null)
                return false;

            WeaponLandmarks landmarks = WeaponLandmarkCatalog.NetGun;
            Transform node;
            if (WeaponFirstPersonAnimation.TryGetFirstPersonBore(
                weapon, holder, landmarks, out Vector3 bore, out _, out Transform prop))
            {
                node = WeaponPropAnimation.FindDescendantByExactName(prop, MuzzleNodeName);
                muzzle = node != null ? node.position : bore;
                return true;
            }

            node = WeaponPropAnimation.FindDescendantByExactName(weapon.transform, MuzzleNodeName);
            muzzle = node != null
                ? node.position
                : WeaponLandmarkResolver.HostFor(weapon.gameObject, landmarks).TransformPoint(landmarks.MuzzlePosition);
            return true;
        }

        internal static Texture2D GetOrBuildWebTexture()
        {
            if (_webTex != null)
                return _webTex;

            const int sz = 128;
            var tex = new Texture2D(sz, sz, TextureFormat.RGBA32, mipChain: true)
            {
                name = "Y4NGZ_CaptureNet_WebTex",
                wrapMode = TextureWrapMode.Repeat,
            };
            var px = new Color32[sz * sz];
            var ropeCol = new Color32(198, 178, 134, 240);
            var knotCol = new Color32(150, 128, 88, 255);
            var clear = new Color32(0, 0, 0, 0);

            for (int y = 0; y < sz; y++)
            {
                for (int x = 0; x < sz; x++)
                {
                    int d1 = Math.Abs(((x + y) % 24) - 12);
                    int d2 = Math.Abs(((x - y + sz * 4) % 24) - 12);
                    bool rope1 = d1 >= 10;
                    bool rope2 = d2 >= 10;
                    if (rope1 && rope2)
                        px[y * sz + x] = knotCol;
                    else if (rope1 || rope2)
                        px[y * sz + x] = ropeCol;
                    else
                        px[y * sz + x] = clear;
                }
            }
            tex.SetPixels32(px);
            tex.Apply(updateMipmaps: true, makeNoLongerReadable: false);
            _webTex = tex;
            return _webTex;
        }

        private static void EnsureMaterials()
        {
            if (_ropeMat == null)
            {
                Shader s = Shader.Find("HDRP/Lit") ?? Shader.Find("Standard");
                if (s != null)
                {
                    _ropeMat = new Material(s) { name = "Y4NGZ_CaptureNet_RopeMat" };
                    Texture2D web = GetOrBuildWebTexture();
                    _ropeMat.SetTexture("_BaseColorMap", web);
                    _ropeMat.SetTexture("_MainTex", web);
                    _ropeMat.SetColor("_BaseColor", Color.white);
                    _ropeMat.SetColor("_Color", Color.white);
                    _ropeMat.SetFloat("_AlphaCutoffEnable", 1f);
                    _ropeMat.SetFloat("_AlphaCutoff", 0.35f);
                    _ropeMat.SetFloat("_DoubleSidedEnable", 1f);
                    _ropeMat.EnableKeyword("_ALPHATEST_ON");
                }
            }
            if (_weightMat == null)
            {
                Shader s = Shader.Find("HDRP/Lit") ?? Shader.Find("Standard");
                if (s != null)
                {
                    _weightMat = new Material(s) { name = "Y4NGZ_CaptureNet_WeightMat" };
                    _weightMat.SetColor("_BaseColor", new Color(0.22f, 0.25f, 0.28f, 1f));
                    _weightMat.SetColor("_Color", new Color(0.22f, 0.25f, 0.28f, 1f));
                    _weightMat.SetFloat("_Metallic", 0.85f);
                    _weightMat.SetFloat("_Smoothness", 0.55f);
                }
            }
        }

        private bool ShouldIgnore(Collider col)
        {
            if (col == null) return true;
            Transform t = col.transform;
            if (_weaponRoot != null && (t == _weaponRoot || t.IsChildOf(_weaponRoot))) return true;
            if (_age < NetGunRules.ShooterGraceSeconds && _shooterRoot != null
                && (t == _shooterRoot || t.IsChildOf(_shooterRoot))) return true;
            return false;
        }

        private void Finish()
        {
            if (_finished) return;
            _finished = true;
            if (_netId != 0u && Active.TryGetValue(_netId, out NetProjectile cur) && cur == this)
                Active.Remove(_netId);
            if (_role == CopyRole.Predicted && Pending.TryGetValue(_pendingKey, out NetProjectile p) && p == this)
                Pending.Remove(_pendingKey);
            Destroy(gameObject);
        }

        internal static void DestroyAllActive()
        {
            foreach (var p in new List<NetProjectile>(Active.Values)) if (p != null) p.Finish();
            foreach (var p in new List<NetProjectile>(Pending.Values)) if (p != null) p.Finish();
            Active.Clear();
            Pending.Clear();
            Impacted.Clear();
        }

        internal static void ResetSession()
        {
            DestroyAllActive();
            _lastNetId = 0u;
        }

        private static uint NextNetId()
        {
            _lastNetId++;
            if (_lastNetId == 0u) _lastNetId = 1u;
            return _lastNetId;
        }

        private static Y4NGZWeaponBase ResolveWeapon(ulong netId)
        {
            NetworkManager m = NetworkManager.Singleton;
            if (m?.SpawnManager?.SpawnedObjects != null
                && m.SpawnManager.SpawnedObjects.TryGetValue(netId, out NetworkObject no) && no != null)
                return no.GetComponent<Y4NGZWeaponBase>();
            return null;
        }

        private static PlayerControllerB ResolvePlayer(ulong clientId)
        {
            StartOfRound sor = StartOfRound.Instance;
            if (sor?.allPlayerScripts == null) return null;
            for (int i = 0; i < sor.allPlayerScripts.Length; i++)
                if (sor.allPlayerScripts[i] != null && sor.allPlayerScripts[i].actualClientId == clientId)
                    return sor.allPlayerScripts[i];
            return null;
        }
    }
}
