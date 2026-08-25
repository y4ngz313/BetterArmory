using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using BetterArmory.Effects;
using Y4NGZUpgrades.Interactive.Feedback;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Dedicated continuous-fire path. The cloned ShotgunItem is only the item/network shell.</summary>
    internal sealed class FlamethrowerStreamDriver : MonoBehaviour
    {
        internal const float MaxRange = 8f;
        internal const float MuzzleRadius = 0.2f;
        internal const float EndRadius = 0.9f;
        internal const float FuelPerSecond = 10f;

        /// <summary>
        /// Seconds between damage ticks on a creature held in the stream, and direct damage per tick
        /// (#286). Config-driven since 2026-08-22 — <c>ArmoryContentConfig</c> writes both from the
        /// "Weapon: Flame Thrower" section during Awake, before any driver exists, which is why they
        /// are mutable statics rather than the consts they used to be.
        ///
        /// <b>The interval moved 0.5 -> 1.0.</b> The stream also applies burning
        /// (<c>ApplyBurning(3f, 1, 1f)</c>, one health per second, unchanged), so a creature standing
        /// in it took 2 direct plus 1 burn = 3 health per second against enemies whose totals run
        /// 1-10 — a Bracken died in under two seconds of being pointed at. At a one-second tick it is
        /// 1 direct plus 1 burn = ~2 per second, which is still the highest sustained damage in the
        /// catalogue and no longer instant. Ground fire is unchanged and stacks on top.
        /// </summary>
        internal const float DefaultDamageInterval = 1f;
        internal const int DefaultDirectDamage = 1;

        internal static float DamageInterval = DefaultDamageInterval;
        internal static int DirectDamage = DefaultDirectDamage;

        internal const float AimSendInterval = 0.1f;
        internal const float AimTimeout = 0.25f;
        internal const float ReloadDuration = 4.2f;
        internal const int TankCapacity = 100;
        private const int DirectHitId = -9410;
        private const float StreamAttackSeconds = 0.25f;
        private const float StreamReleaseSeconds = 0.6f;
        private const float StreamMinSizeScale = 0.6f;
        private const float StreamTailCapSeconds = 2f;
        private const float StreamLightRange = 10f;
        private const float StreamLightIntensity = 4.5f;
        private const float MinimumVisibleLightIntensity = 4.5f;
        private const float ScorchSampleInterval = 0.1f;
        private const float ScorchDwellSeconds = 0.6f;
        private const float GroundFireSampleInterval = 0.1f;
        private const float GroundFireMinNormalY = 0.5f;

        private const string MsgUse = "Y4NGZ_Flamethrower_Use";
        private const string MsgAim = "Y4NGZ_Flamethrower_Aim";
        private const string MsgReload = "Y4NGZ_Flamethrower_Reload";
        private const string MsgState = "Y4NGZ_Flamethrower_State";
        private const string MsgGroundFire = "Y4NGZ_Flamethrower_GroundFire";

        private static readonly List<FlamethrowerStreamDriver> Instances =
            new List<FlamethrowerStreamDriver>();
        private static NetworkManager _registeredManager;

        private ShotgunItem _shotgun;
        private Y4NGZWeaponItem _weapon;
        private bool _localTriggerHeld;
        private bool _localReloading;
        private float _nextAimSendTime;

        private bool _serverInitialized;
        private bool _serverFiring;
        private bool _serverReloading;
        private ulong _serverFiringClientId = ulong.MaxValue;
        private ulong _serverReloadClientId = ulong.MaxValue;
        private float _serverFuelExact;
        private float _serverLastAimTime;
        private float _serverLastAimMessageTime;
        private float _serverLastUseMessageTime;
        private float _serverReloadEndTime;
        private int _serverReloadRequested;
        private float _nextDamageTime;
        private float _nextStateTime;
        private Vector3 _serverOrigin;
        private Vector3 _serverDirection = Vector3.forward;

        private bool _replicatedFiring;
        private bool _replicatedReloading;
        private GameObject _streamObject;
        private Transform _streamMuzzle;
        private AudioSource _streamAudio;
        private float _nextEffectResolveTime;
        private StreamParticle[] _streamParticles;
        private Light _streamLight;
        private bool _streamEmitting;
        private float _streamIntensity;
        private float _streamTarget;
        private float _streamTailSeconds;
        private float _streamTailTimer;
        private float _streamAudioVolume = 1f;

        private float _nextScorchSampleTime;
        private float _lastScorchSampleTime;
        private Vector3 _scorchDwellPoint;
        private Vector3 _scorchDwellNormal;
        private Renderer _scorchDwellSurface;
        private float _scorchDwellSeconds;
        private bool _scorchDwellValid;

        private float _nextGroundFireSampleTime;
        private float _lastGroundFireSampleTime;
        private Vector3 _groundFireDwellPoint;
        private float _groundFireDwellSeconds;
        private bool _groundFireDwellValid;

        internal bool IsReloading => _localReloading || _serverReloading || _replicatedReloading;

        private void Awake()
        {
            _shotgun = GetComponent<ShotgunItem>();
            _weapon = GetComponent<Y4NGZWeaponItem>();
            if (!Instances.Contains(this))
                Instances.Add(this);
            RegisterNetworkHandlers();
            SuppressVanillaGunPresentation();
        }

        private void OnDestroy()
        {
            Instances.Remove(this);
        }

        private void OnDisable()
        {
            if (_localTriggerHeld)
                SetLocalUse(false);
            if (IsServer())
            {
                bool wasReloading = _serverReloading;
                _serverReloading = false;
                _serverReloadRequested = 0;
                _serverReloadClientId = ulong.MaxValue;
                ServerStopStream(true);
                if (wasReloading && !_serverFiring)
                    BroadcastState(true, 0);
            }
            StopEffects();
        }

        private void Update()
        {
            RegisterNetworkHandlers();
            SuppressVanillaGunPresentation();

            if (IsLocalHolder())
            {
                if (_localTriggerHeld && !IsEquippedAndAlive())
                    SetLocalUse(false);
                else if (_localTriggerHeld && Time.unscaledTime >= _nextAimSendTime)
                {
                    _nextAimSendTime = Time.unscaledTime + AimSendInterval;
                    ResolveAim(out Vector3 origin, out Vector3 direction);
                    SendAim(origin, direction);
                }
            }

            if (IsServer())
                ServerTick();

            if (_replicatedFiring)
                EnsureEffects();
            AdvanceStreamEnvelope();
            AdvanceScorchDwell();
        }

        private void LateUpdate()
        {
            AlignStreamToDamageDirection();
        }

        /// <summary>
        /// The damage cone, scorch trace and ground-fire trace all use the replicated camera-forward
        /// direction. The authored muzzle is intentionally off that axis for first-person composition,
        /// so letting the particle root inherit the muzzle rotation makes the visible stream leave the
        /// damage cone. Preserve the muzzle position and roll, but aim the particle root down the same
        /// direction gameplay resolves.
        /// </summary>
        private void AlignStreamToDamageDirection()
        {
            if (_streamObject == null || _serverDirection.sqrMagnitude < 0.0001f)
                return;
            Vector3 up = _streamMuzzle != null ? _streamMuzzle.up : Vector3.up;
            _streamObject.transform.rotation = Quaternion.LookRotation(_serverDirection.normalized, up);
        }

        /// <summary>
        /// Client-local scorch marking. Every client runs this against the same replicated aim, so no
        /// extra channel is needed for the marks to land in the same places on every screen.
        /// </summary>
        private void AdvanceScorchDwell()
        {
            if (!_replicatedFiring)
            {
                _scorchDwellValid = false;
                _scorchDwellSeconds = 0f;
                _lastScorchSampleTime = 0f;
                return;
            }

            if (Time.time < _nextScorchSampleTime)
                return;

            float elapsed = _lastScorchSampleTime > 0f
                ? Mathf.Min(Time.time - _lastScorchSampleTime, 0.5f)
                : ScorchSampleInterval;
            _lastScorchSampleTime = Time.time;
            _nextScorchSampleTime = Time.time + ScorchSampleInterval;

            if (!TryTraceStream(out RaycastHit hit))
            {
                _scorchDwellValid = false;
                _scorchDwellSeconds = 0f;
                return;
            }

            float spacing = Plugin.ScorchMarkSpacing != null
                ? Mathf.Max(0.05f, Plugin.ScorchMarkSpacing.Value)
                : FlamethrowerScorchDecals.DefaultMinSpacing;

            // The anchor deliberately does NOT follow the hit point. Holding still keeps charging one
            // spot; sweeping walks off the anchor and restarts, which is what spaces a trail of marks.
            if (_scorchDwellValid && (hit.point - _scorchDwellPoint).sqrMagnitude <= spacing * spacing)
            {
                _scorchDwellSeconds += elapsed;
            }
            else
            {
                _scorchDwellPoint = hit.point;
                _scorchDwellValid = true;
                _scorchDwellSeconds = elapsed;
            }

            _scorchDwellNormal = hit.normal;
            _scorchDwellSurface = ResolveHitRenderer(hit);

            float required = Plugin.ScorchMarkDwellSeconds != null
                ? Mathf.Max(0.05f, Plugin.ScorchMarkDwellSeconds.Value)
                : ScorchDwellSeconds;
            if (_scorchDwellSeconds < required)
                return;

            FlamethrowerScorchDecals.Spawn(_scorchDwellPoint, _scorchDwellNormal, _scorchDwellSurface);
            _scorchDwellSeconds = 0f;
            _scorchDwellPoint = hit.point;
        }

        private bool TryTraceStream(out RaycastHit hit)
        {
            hit = default;
            if (_serverDirection.sqrMagnitude < 0.0001f)
                return false;

            int mask = StartOfRound.Instance != null
                ? StartOfRound.Instance.collidersAndRoomMaskAndDefault
                : Physics.DefaultRaycastLayers;
            return Physics.Raycast(
                _serverOrigin, _serverDirection.normalized, out hit, MaxRange, mask, QueryTriggerInteraction.Ignore);
        }

        private static Renderer ResolveHitRenderer(RaycastHit hit)
        {
            Collider collider = hit.collider;
            if (collider == null)
                return null;
            Renderer renderer = collider.GetComponent<Renderer>();
            return renderer != null ? renderer : collider.GetComponentInParent<Renderer>();
        }

        internal void SetLocalUse(bool firing)
        {
            if (!IsLocalHolder())
                return;

            firing = firing && !_localReloading && IsEquippedAndAlive() && _shotgun.shellsLoaded > 0;
            if (_localTriggerHeld == firing)
                return;

            _localTriggerHeld = firing;
            CrosshairSignals.SetContinuousStream(firing);
            _shotgun.isBeingUsed = firing;
            ResolveAim(out Vector3 origin, out Vector3 direction);
            SendUse(firing, origin, direction);
            WeaponFirstPersonAnimation.SetContinuousFiring(_weapon, _shotgun.playerHeldBy, firing);

            if (!firing)
                ApplyReplicatedState(false, _replicatedReloading, _shotgun.shellsLoaded, 0);
        }

        internal bool TryBeginReload()
        {
            if (!IsLocalHolder() || !IsEquippedAndAlive() || _localReloading)
                return false;

            int missing = TankCapacity - Mathf.Clamp(_shotgun.shellsLoaded, 0, TankCapacity);
            int available = AmmoReserve.Get(WeaponAmmoType.Fuel);
            if (missing <= 0 || available <= 0)
                return false;

            SetLocalUse(false);
            _localReloading = true;
            _shotgun.isReloading = true;
            WeaponFirstPersonAnimation.OnWeaponReloadStarted(_weapon, _shotgun.playerHeldBy);
            TriggerWorldPropReload();
            SendReload(Mathf.Min(missing, available));
            return true;
        }

        internal void ForceLocalStop()
        {
            SetLocalUse(false);
            _localReloading = false;
            if (_shotgun != null)
                _shotgun.isReloading = false;
            ApplyReplicatedState(false, false, _shotgun != null ? _shotgun.shellsLoaded : 0, 0);
        }

        internal static void RegisterNetworkHandlers()
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || manager.CustomMessagingManager == null || manager == _registeredManager)
                return;

            try
            {
                manager.CustomMessagingManager.RegisterNamedMessageHandler(MsgUse, OnUseMessage);
                manager.CustomMessagingManager.RegisterNamedMessageHandler(MsgAim, OnAimMessage);
                manager.CustomMessagingManager.RegisterNamedMessageHandler(MsgReload, OnReloadMessage);
                manager.CustomMessagingManager.RegisterNamedMessageHandler(MsgState, OnStateMessage);
                manager.CustomMessagingManager.RegisterNamedMessageHandler(MsgGroundFire, OnGroundFireMessage);
                manager.OnClientDisconnectCallback += OnClientDisconnect;
                _registeredManager = manager;
                Plugin.Log?.LogInfo("[Flamethrower] registered stream network handlers.");
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogWarning("[Flamethrower] network handler registration failed: " + exception.Message);
            }
        }

        private void ServerTick()
        {
            if (!_serverInitialized)
            {
                _serverFuelExact = Mathf.Clamp(_shotgun.shellsLoaded, 0, TankCapacity);
                _serverInitialized = true;
                _nextStateTime = Time.unscaledTime;
            }

            if (_serverFiring)
            {
                if (!SenderOwnsHeldWeapon(_serverFiringClientId) ||
                    Time.unscaledTime - _serverLastAimTime > AimTimeout)
                {
                    ServerStopStream(true);
                }
                else
                {
                    _serverFuelExact = Mathf.Max(0f, _serverFuelExact - FuelPerSecond * Time.deltaTime);
                    _shotgun.shellsLoaded = Mathf.Clamp(Mathf.CeilToInt(_serverFuelExact), 0, TankCapacity);
                    if (_serverFuelExact <= 0f)
                    {
                        _shotgun.shellsLoaded = 0;
                        ServerStopStream(true);
                    }
                    else
                    {
                        if (Time.time >= _nextDamageTime)
                        {
                            _nextDamageTime = Time.time + DamageInterval;
                            DamageExposedEnemies();
                        }

                        AdvanceGroundFireDwell();
                    }
                }
            }

            if (_serverReloading)
            {
                if (!SenderOwnsHeldWeapon(_serverReloadClientId))
                {
                    _serverReloading = false;
                    _serverReloadRequested = 0;
                    _serverReloadClientId = ulong.MaxValue;
                    BroadcastState(true, 0);
                }
                else if (Time.unscaledTime >= _serverReloadEndTime)
                {
                    int current = Mathf.Clamp(Mathf.CeilToInt(_serverFuelExact), 0, TankCapacity);
                    int added = Mathf.Min(TankCapacity - current, _serverReloadRequested);
                    _serverFuelExact = current + added;
                    _shotgun.shellsLoaded = current + added;
                    _serverReloading = false;
                    _serverReloadRequested = 0;
                    _serverReloadClientId = ulong.MaxValue;
                    BroadcastState(true, added);
                }
            }

            float interval = (_serverFiring || _serverReloading) ? 0.1f : 1f;
            if (Time.unscaledTime >= _nextStateTime)
            {
                _nextStateTime = Time.unscaledTime + interval;
                BroadcastState(false, 0);
            }
        }

        private void ServerSetUse(ulong senderClientId, bool firing, Vector3 origin, Vector3 direction)
        {
            EnsureServerInitialized();
            if (!SenderOwnsHeldWeapon(senderClientId))
                return;

            if (!firing)
            {
                ServerStopStream(true);
                return;
            }

            if (Time.unscaledTime - _serverLastUseMessageTime < 0.05f)
                return;
            _serverLastUseMessageTime = Time.unscaledTime;

            if (_serverReloading || _serverFuelExact <= 0f || !ValidateAim(origin, direction))
                return;

            _serverOrigin = origin;
            _serverDirection = direction.normalized;
            _serverLastAimTime = Time.unscaledTime;
            _serverLastAimMessageTime = Time.unscaledTime;
            if (!_serverFiring)
            {
                _serverFiring = true;
                _serverFiringClientId = senderClientId;
                if (_nextDamageTime <= 0f)
                    _nextDamageTime = Time.time;
                BroadcastState(true, 0);
            }
        }

        private void ServerSetAim(ulong senderClientId, Vector3 origin, Vector3 direction)
        {
            if (!_serverFiring || !SenderOwnsHeldWeapon(senderClientId))
                return;
            if (Time.unscaledTime - _serverLastAimMessageTime < 0.05f || !ValidateAim(origin, direction))
                return;
            _serverLastAimMessageTime = Time.unscaledTime;
            _serverLastAimTime = Time.unscaledTime;
            _serverOrigin = origin;
            _serverDirection = direction.normalized;
        }

        private void ServerBeginReload(ulong senderClientId, int requested)
        {
            EnsureServerInitialized();
            if (!SenderOwnsHeldWeapon(senderClientId) || _serverReloading || requested <= 0)
                return;
            int current = Mathf.Clamp(Mathf.CeilToInt(_serverFuelExact), 0, TankCapacity);
            if (current >= TankCapacity)
                return;

            ServerStopStream(false);
            _serverReloading = true;
            _serverReloadClientId = senderClientId;
            _serverReloadRequested = Mathf.Clamp(requested, 1, TankCapacity - current);
            _serverReloadEndTime = Time.unscaledTime + ReloadDuration;
            BroadcastState(true, 0);
        }

        private void ServerStopStream(bool broadcast)
        {
            if (!_serverFiring)
                return;
            _serverFiring = false;
            _serverFiringClientId = ulong.MaxValue;
            ResetGroundFireDwell();
            if (broadcast)
                BroadcastState(true, 0);
        }

        /// <summary>
        /// Server-side dwell detection for lingering fire. Kept separate from the client-side scorch
        /// dwell on purpose: this one is authoritative, has its own threshold, and the patches it
        /// spawns are what actually burn creatures.
        /// </summary>
        private void AdvanceGroundFireDwell()
        {
            if (Plugin.GroundFireEnabled != null && !Plugin.GroundFireEnabled.Value)
                return;
            if (Time.time < _nextGroundFireSampleTime)
                return;

            float elapsed = _lastGroundFireSampleTime > 0f
                ? Mathf.Min(Time.time - _lastGroundFireSampleTime, 0.5f)
                : GroundFireSampleInterval;
            _lastGroundFireSampleTime = Time.time;
            _nextGroundFireSampleTime = Time.time + GroundFireSampleInterval;

            // A patch is ground fire, so it needs a surface something can stand on. Spray on a wall
            // still scorches it, it just does not pool.
            if (!TryTraceStream(out RaycastHit hit) || hit.normal.y < GroundFireMinNormalY)
            {
                ResetGroundFireDwell();
                return;
            }

            float radius = FlamethrowerGroundFire.ResolveRadius();
            if (_groundFireDwellValid && (hit.point - _groundFireDwellPoint).sqrMagnitude <= radius * radius)
            {
                _groundFireDwellSeconds += elapsed;
            }
            else
            {
                _groundFireDwellPoint = hit.point;
                _groundFireDwellValid = true;
                _groundFireDwellSeconds = elapsed;
            }

            float required = Plugin.GroundFireDwellSeconds != null
                ? Mathf.Max(0.1f, Plugin.GroundFireDwellSeconds.Value)
                : FlamethrowerGroundFire.DefaultDwellSeconds;
            if (_groundFireDwellSeconds < required)
                return;

            _groundFireDwellSeconds = 0f;
            if (FlamethrowerGroundFire.HasPatchNear(_groundFireDwellPoint, radius))
                return;

            float duration = FlamethrowerGroundFire.ResolveDuration();
            FlamethrowerGroundFire.Spawn(_groundFireDwellPoint, radius, duration, _shotgun.playerHeldBy);
            BroadcastGroundFire(_groundFireDwellPoint, radius, duration);
        }

        private void ResetGroundFireDwell()
        {
            _groundFireDwellValid = false;
            _groundFireDwellSeconds = 0f;
            _lastGroundFireSampleTime = 0f;
        }

        private void EnsureServerInitialized()
        {
            if (_serverInitialized)
                return;
            _serverFuelExact = Mathf.Clamp(_shotgun != null ? _shotgun.shellsLoaded : 0, 0, TankCapacity);
            _serverInitialized = true;
            _nextStateTime = Time.unscaledTime;
        }

        /// <summary>Reused across ticks so the 2 Hz damage pass allocates nothing.</summary>
        private static readonly HashSet<EnemyAI> SeenEnemies = new HashSet<EnemyAI>();

        private void DamageExposedEnemies()
        {
            PlayerControllerB sourcePlayer = _shotgun.playerHeldBy;
            if (sourcePlayer == null)
                return;

            SeenEnemies.Clear();

            // RoundManager already maintains the live enemy list; FindObjectsOfType walks every
            // loaded object to rebuild it and was this method's whole cost. The full scan stays only
            // as a fallback for the window where no RoundManager exists to ask.
            List<EnemyAI> spawned = RoundManager.Instance != null
                ? RoundManager.Instance.SpawnedEnemies
                : null;
            if (spawned != null)
            {
                for (int i = 0; i < spawned.Count; i++)
                    DamageEnemyIfExposed(spawned[i], sourcePlayer);
                return;
            }

            foreach (EnemyAI enemy in UnityEngine.Object.FindObjectsOfType<EnemyAI>())
                DamageEnemyIfExposed(enemy, sourcePlayer);
        }

        private void DamageEnemyIfExposed(EnemyAI enemy, PlayerControllerB sourcePlayer)
        {
            if (enemy == null || enemy.isEnemyDead || !SeenEnemies.Add(enemy))
                return;

            Vector3 point = ResolveEnemyPoint(enemy);
            Vector3 delta = point - _serverOrigin;
            float along = Vector3.Dot(delta, _serverDirection);
            if (along < 0f || along > MaxRange)
                return;
            float radius = Mathf.Lerp(MuzzleRadius, EndRadius, along / MaxRange);
            Vector3 lateral = delta - _serverDirection * along;
            if (lateral.sqrMagnitude > radius * radius || IsWorldOccluded(_serverOrigin, point, enemy))
                return;

            enemy.HitEnemy(DirectDamage, sourcePlayer, false, DirectHitId);
            int skipLocalPlayerId = GameNetworkManager.Instance?.localPlayerController != null
                ? (int)GameNetworkManager.Instance.localPlayerController.playerClientId
                : -1;
            enemy.HitEnemyClientRpc(DirectDamage, skipLocalPlayerId, false, DirectHitId);
            EnemyStatusEffects.ApplyBurning(enemy, sourcePlayer, 3f, 1, 1f);
        }

        private static Vector3 ResolveEnemyPoint(EnemyAI enemy)
        {
            if (enemy.overlapColliders != null)
            {
                foreach (Collider collider in enemy.overlapColliders)
                {
                    if (collider != null && collider.enabled)
                        return collider.bounds.center;
                }
            }
            return enemy.transform.position + Vector3.up * 0.8f;
        }

        private static bool IsWorldOccluded(Vector3 origin, Vector3 point, EnemyAI target)
        {
            Vector3 delta = point - origin;
            float distance = delta.magnitude;
            if (distance <= 0.05f)
                return false;
            int mask = StartOfRound.Instance != null
                ? StartOfRound.Instance.collidersAndRoomMaskAndDefault
                : Physics.DefaultRaycastLayers;
            if (!Physics.Raycast(origin, delta / distance, out RaycastHit hit,
                    distance - 0.05f, mask, QueryTriggerInteraction.Ignore))
                return false;
            return target == null || (hit.transform != target.transform && !hit.transform.IsChildOf(target.transform));
        }

        private bool ValidateAim(Vector3 origin, Vector3 direction)
        {
            if (!Finite(origin) || !Finite(direction) || direction.sqrMagnitude < 0.64f || direction.sqrMagnitude > 1.44f)
                return false;
            Transform reference = _shotgun.shotgunRayPoint != null ? _shotgun.shotgunRayPoint : _shotgun.transform;
            return Vector3.Distance(origin, reference.position) <= 2.5f;
        }

        private bool SenderOwnsHeldWeapon(ulong senderClientId)
        {
            return ServerHolderValid() && _shotgun.playerHeldBy.playerClientId == senderClientId;
        }

        private bool ServerHolderValid()
        {
            PlayerControllerB holder = _shotgun != null ? _shotgun.playerHeldBy : null;
            return holder != null && !holder.isPlayerDead && _shotgun.isHeld && !_shotgun.isPocketed &&
                   holder.currentlyHeldObjectServer == _shotgun;
        }

        private bool IsEquippedAndAlive()
        {
            PlayerControllerB holder = _shotgun != null ? _shotgun.playerHeldBy : null;
            return holder != null && !holder.isPlayerDead && _shotgun.isHeld && !_shotgun.isPocketed &&
                   holder.currentlyHeldObjectServer == _shotgun;
        }

        private bool IsLocalHolder()
        {
            PlayerControllerB holder = _shotgun != null ? _shotgun.playerHeldBy : null;
            PlayerControllerB local = GameNetworkManager.Instance?.localPlayerController;
            return holder != null && local != null && holder == local;
        }

        private void ResolveAim(out Vector3 origin, out Vector3 direction)
        {
            PlayerControllerB holder = _shotgun != null ? _shotgun.playerHeldBy : null;
            Camera camera = holder != null ? holder.gameplayCamera : null;
            Transform aim = camera != null ? camera.transform :
                (_shotgun != null && _shotgun.shotgunRayPoint != null ? _shotgun.shotgunRayPoint : transform);
            Transform muzzle = ResolveEffectMuzzle();
            origin = muzzle != null ? muzzle.position : aim.position;
            direction = aim.forward.normalized;
        }

        private void SendUse(bool firing, Vector3 origin, Vector3 direction)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager?.CustomMessagingManager == null || _shotgun == null)
                return;
            using (var writer = new FastBufferWriter(64, Allocator.Temp))
            {
                writer.WriteValueSafe(_shotgun.NetworkObjectId);
                writer.WriteValueSafe(firing);
                writer.WriteValueSafe(origin);
                writer.WriteValueSafe(direction);
                manager.CustomMessagingManager.SendNamedMessage(
                    MsgUse, NetworkManager.ServerClientId, writer, NetworkDelivery.ReliableSequenced);
            }
        }

        private void SendAim(Vector3 origin, Vector3 direction)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager?.CustomMessagingManager == null || _shotgun == null)
                return;
            using (var writer = new FastBufferWriter(64, Allocator.Temp))
            {
                writer.WriteValueSafe(_shotgun.NetworkObjectId);
                writer.WriteValueSafe(origin);
                writer.WriteValueSafe(direction);
                manager.CustomMessagingManager.SendNamedMessage(
                    MsgAim, NetworkManager.ServerClientId, writer, NetworkDelivery.UnreliableSequenced);
            }
        }

        private void SendReload(int requested)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager?.CustomMessagingManager == null || _shotgun == null)
                return;
            using (var writer = new FastBufferWriter(24, Allocator.Temp))
            {
                writer.WriteValueSafe(_shotgun.NetworkObjectId);
                writer.WriteValueSafe(requested);
                manager.CustomMessagingManager.SendNamedMessage(
                    MsgReload, NetworkManager.ServerClientId, writer, NetworkDelivery.ReliableSequenced);
            }
        }

        private void BroadcastState(bool force, int reloadAdded)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (!IsServer() || manager?.CustomMessagingManager == null || _shotgun == null)
                return;
            using (var writer = new FastBufferWriter(80, Allocator.Temp))
            {
                writer.WriteValueSafe(_shotgun.NetworkObjectId);
                writer.WriteValueSafe(Mathf.Clamp(_shotgun.shellsLoaded, 0, TankCapacity));
                writer.WriteValueSafe(_serverFiring);
                writer.WriteValueSafe(_serverReloading);
                writer.WriteValueSafe(reloadAdded);
                writer.WriteValueSafe(_serverOrigin);
                writer.WriteValueSafe(_serverDirection);
                manager.CustomMessagingManager.SendNamedMessageToAll(
                    MsgState, writer, NetworkDelivery.ReliableSequenced);
            }
        }

        private void BroadcastGroundFire(Vector3 position, float radius, float duration)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (!IsServer() || manager?.CustomMessagingManager == null)
                return;
            using (var writer = new FastBufferWriter(40, Allocator.Temp))
            {
                writer.WriteValueSafe(position);
                writer.WriteValueSafe(radius);
                writer.WriteValueSafe(duration);
                manager.CustomMessagingManager.SendNamedMessageToAll(
                    MsgGroundFire, writer, NetworkDelivery.ReliableSequenced);
            }
        }

        private static void OnGroundFireMessage(ulong senderClientId, FastBufferReader reader)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || senderClientId != NetworkManager.ServerClientId)
                return;
            reader.ReadValueSafe(out Vector3 position);
            reader.ReadValueSafe(out float radius);
            reader.ReadValueSafe(out float duration);

            // The server built its own patch the moment it decided to spawn one; taking the loopback
            // copy as well would double every patch on the host's screen.
            if (IsServer())
                return;
            FlamethrowerGroundFire.Spawn(position, radius, duration, null);
        }

        private static void OnUseMessage(ulong senderClientId, FastBufferReader reader)
        {
            if (!IsServer())
                return;
            reader.ReadValueSafe(out ulong networkObjectId);
            reader.ReadValueSafe(out bool firing);
            reader.ReadValueSafe(out Vector3 origin);
            reader.ReadValueSafe(out Vector3 direction);
            Find(networkObjectId)?.ServerSetUse(senderClientId, firing, origin, direction);
        }

        private static void OnAimMessage(ulong senderClientId, FastBufferReader reader)
        {
            if (!IsServer())
                return;
            reader.ReadValueSafe(out ulong networkObjectId);
            reader.ReadValueSafe(out Vector3 origin);
            reader.ReadValueSafe(out Vector3 direction);
            Find(networkObjectId)?.ServerSetAim(senderClientId, origin, direction);
        }

        private static void OnReloadMessage(ulong senderClientId, FastBufferReader reader)
        {
            if (!IsServer())
                return;
            reader.ReadValueSafe(out ulong networkObjectId);
            reader.ReadValueSafe(out int requested);
            Find(networkObjectId)?.ServerBeginReload(senderClientId, requested);
        }

        private static void OnStateMessage(ulong senderClientId, FastBufferReader reader)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || senderClientId != NetworkManager.ServerClientId)
                return;
            reader.ReadValueSafe(out ulong networkObjectId);
            reader.ReadValueSafe(out int fuel);
            reader.ReadValueSafe(out bool firing);
            reader.ReadValueSafe(out bool reloading);
            reader.ReadValueSafe(out int reloadAdded);
            reader.ReadValueSafe(out Vector3 origin);
            reader.ReadValueSafe(out Vector3 direction);
            FlamethrowerStreamDriver driver = Find(networkObjectId);
            if (driver == null)
                return;
            driver._serverOrigin = origin;
            driver._serverDirection = direction;
            driver.ApplyReplicatedState(firing, reloading, fuel, reloadAdded);
        }

        private void ApplyReplicatedState(bool firing, bool reloading, int fuel, int reloadAdded)
        {
            bool reloadStarted = reloading && !_replicatedReloading;
            _replicatedFiring = firing && fuel > 0;
            _replicatedReloading = reloading;
            _shotgun.shellsLoaded = Mathf.Clamp(fuel, 0, TankCapacity);
            _shotgun.isReloading = reloading;

            if (IsLocalHolder())
            {
                WeaponFirstPersonAnimation.SetContinuousFiring(
                    _weapon, _shotgun.playerHeldBy, _replicatedFiring);
                if (!reloading)
                    _localReloading = false;
                if (reloadAdded > 0 && !AmmoReserve.TryConsume(WeaponAmmoType.Fuel, reloadAdded))
                    Plugin.Log?.LogWarning("[Flamethrower] completed reload exceeded the owner's Fuel reserve snapshot.");
            }

            Animator worldAnimator = ResolveWorldAnimator();
            if (worldAnimator != null)
            {
                worldAnimator.SetBool("Y4NGZ_FlamethrowerProp_Firing", _replicatedFiring);
                if (reloadStarted)
                    worldAnimator.SetTrigger("Y4NGZ_FlamethrowerProp_Reload");
            }

            if (_replicatedFiring)
                EnsureEffects();
            else
                ReleaseEffects();
        }

        private void TriggerWorldPropReload()
        {
            Animator animator = ResolveWorldAnimator();
            if (animator != null)
                animator.SetTrigger("Y4NGZ_FlamethrowerProp_Reload");
        }

        private Animator ResolveWorldAnimator()
        {
            Transform visual = transform.Find(WeaponVisuals.FlamethrowerVisualChildName);
            return visual != null ? visual.GetComponent<Animator>() : null;
        }

        private void EnsureEffects()
        {
            // The muzzle re-resolve is throttled in BOTH states, not just while the stream object is
            // missing. ResolveEffectMuzzle walks the holder's full rig with GetComponentsInChildren,
            // and the old gate only short-circuited when _streamObject was null — so once the stream
            // existed the sweep ran EVERY frame of sustained fire (ExtremeStep 2026-08-06: this
            // Update spiked to 38.7 ms, 12 hitches). 0.25 s still catches an FP/world muzzle swap.
            if (_streamObject == null || Time.unscaledTime >= _nextEffectResolveTime)
            {
                _nextEffectResolveTime = Time.unscaledTime + 0.25f;
                Transform muzzle = ResolveEffectMuzzle();
                if (muzzle == null)
                    return;

                if (_streamObject == null || _streamMuzzle != muzzle)
                {
                    if (_streamObject != null)
                        Destroy(_streamObject);
                    _streamMuzzle = muzzle;
                    _streamLight = null;
                    _streamEmitting = false;
                    _streamObject = FlamethrowerContentAssets.CreateStreamObject(muzzle);
                    CacheStreamParticles();
                    CreateStreamLight();
                }
            }

            if (_streamObject == null)
                return;

            _streamTarget = 1f;
            _streamTailTimer = 0f;

            if (_streamObject != null && !_streamEmitting)
            {
                // The vanilla RadMech particle only restarts cleanly through an activation reset.
                if (!_streamObject.activeSelf)
                {
                    _streamObject.SetActive(false);
                    _streamObject.SetActive(true);
                }
                for (int i = 0; i < _streamParticles.Length; i++)
                {
                    ParticleSystem particle = _streamParticles[i].System;
                    if (particle != null)
                        particle.Play(true);
                }
                _streamEmitting = true;
            }

            if (_streamAudio == null)
            {
                _streamAudio = gameObject.AddComponent<AudioSource>();
                _streamAudio.loop = true;
                _streamAudio.playOnAwake = false;
                _streamAudio.spatialBlend = 1f;
                _streamAudio.minDistance = 1f;
                _streamAudio.maxDistance = 25f;
                _streamAudio.rolloffMode = AudioRolloffMode.Linear;
                _streamAudio.clip = FlamethrowerContentAssets.LoadLoopClip();
                _streamAudioVolume = _streamAudio.volume;
                _streamAudio.volume = 0f;
            }
            if (_streamAudio.clip != null && !_streamAudio.isPlaying)
                _streamAudio.Play();
        }

        /// <summary>Snapshots the authored emission/size so the envelope can scale them without per-frame lookups.</summary>
        private void CacheStreamParticles()
        {
            _streamTailSeconds = 0f;
            if (_streamObject == null)
            {
                _streamParticles = Array.Empty<StreamParticle>();
                return;
            }

            ParticleSystem[] particles = _streamObject.GetComponentsInChildren<ParticleSystem>(true);
            _streamParticles = new StreamParticle[particles.Length];
            for (int i = 0; i < particles.Length; i++)
            {
                ParticleSystem particle = particles[i];
                _streamParticles[i] = new StreamParticle
                {
                    System = particle,
                    BaseRate = particle.emission.rateOverTimeMultiplier,
                    BaseSize = particle.main.startSizeMultiplier
                };
                _streamTailSeconds = Mathf.Max(_streamTailSeconds, particle.main.startLifetime.constantMax);
            }
            _streamTailSeconds = Mathf.Min(_streamTailSeconds, StreamTailCapSeconds);
        }

        private void CreateStreamLight()
        {
            if (_streamObject == null)
                return;
            if (Plugin.FlameStreamLightEnabled != null && !Plugin.FlameStreamLightEnabled.Value)
                return;

            GameObject lightObject = new GameObject("Y4NGZ_FlamethrowerStream_Light");
            lightObject.transform.SetParent(_streamObject.transform, worldPositionStays: false);
            lightObject.transform.localPosition = Vector3.zero;
            _streamLight = lightObject.AddComponent<Light>();
            _streamLight.type = LightType.Point;
            _streamLight.color = new Color(1f, 0.42f, 0.12f);
            _streamLight.range = StreamLightRange;
            _streamLight.intensity = ResolveVisibleLightIntensity();
            _streamLight.shadows = LightShadows.None;
            _streamLight.bounceIntensity = 0.28f;
            _streamLight.enabled = false;
        }

        /// <summary>Drives the local intensity envelope from the replicated firing bool, on every client.</summary>
        private void AdvanceStreamEnvelope()
        {
            if (_streamObject == null && _streamIntensity <= 0f && _streamTarget <= 0f)
                return;

            float delta = Time.deltaTime;
            if (_streamTarget > _streamIntensity)
            {
                float attack = Plugin.FlameStreamAttackSeconds != null
                    ? Plugin.FlameStreamAttackSeconds.Value
                    : StreamAttackSeconds;
                _streamIntensity = Mathf.Min(_streamTarget, _streamIntensity + delta / Mathf.Max(0.01f, attack));
            }
            else if (_streamTarget < _streamIntensity)
            {
                float release = Plugin.FlameStreamReleaseSeconds != null
                    ? Plugin.FlameStreamReleaseSeconds.Value
                    : StreamReleaseSeconds;
                _streamIntensity = Mathf.Max(_streamTarget, _streamIntensity - delta / Mathf.Max(0.01f, release));
            }

            if (_streamTailTimer > 0f)
                _streamTailTimer = Mathf.Max(0f, _streamTailTimer - delta);

            ApplyStreamIntensity();

            if (_streamIntensity <= 0f && _streamTailTimer <= 0f && !_streamEmitting &&
                _streamObject != null && _streamObject.activeSelf)
                _streamObject.SetActive(false);
        }

        private void ApplyStreamIntensity()
        {
            float sizeScale = Mathf.Lerp(StreamMinSizeScale, 1f, _streamIntensity);
            if (_streamObject != null && _streamObject.activeSelf && _streamParticles != null)
            {
                for (int i = 0; i < _streamParticles.Length; i++)
                {
                    ParticleSystem particle = _streamParticles[i].System;
                    if (particle == null)
                        continue;
                    ParticleSystem.EmissionModule emission = particle.emission;
                    emission.rateOverTimeMultiplier = _streamParticles[i].BaseRate * _streamIntensity;
                    ParticleSystem.MainModule main = particle.main;
                    main.startSizeMultiplier = _streamParticles[i].BaseSize * sizeScale;
                }
            }

            if (_streamLight != null)
            {
                _streamLight.enabled = _streamIntensity > 0f;
                if (_streamLight.enabled)
                {
                    float flicker = 0.75f + Mathf.PerlinNoise(Time.time * 15f, GetInstanceID() * 0.01f) * 0.5f;
                    _streamLight.intensity = ResolveVisibleLightIntensity() * _streamIntensity * flicker;
                }
            }

            if (_streamAudio != null)
            {
                _streamAudio.volume = _streamAudioVolume * _streamIntensity;
                if (_streamIntensity <= 0f && _streamAudio.isPlaying)
                    _streamAudio.Stop();
            }
        }

        /// <summary>Soft stop: emission ends immediately, live particles finish out under the release envelope.</summary>
        private void ReleaseEffects()
        {
            _streamTarget = 0f;
            if (_streamObject == null || !_streamEmitting)
                return;

            for (int i = 0; i < _streamParticles.Length; i++)
            {
                ParticleSystem particle = _streamParticles[i].System;
                if (particle != null)
                    particle.Stop(true, ParticleSystemStopBehavior.StopEmitting);
            }
            _streamEmitting = false;
            _streamTailTimer = _streamTailSeconds;
        }

        private static float ResolveVisibleLightIntensity()
        {
            float configured = Plugin.FlameStreamLightIntensity != null
                ? Plugin.FlameStreamLightIntensity.Value
                : StreamLightIntensity;
            return Mathf.Max(MinimumVisibleLightIntensity, configured);
        }

        private Transform ResolveEffectMuzzle()
        {
            if (IsLocalHolder())
            {
                PlayerControllerB player = _shotgun.playerHeldBy;
                if (player != null)
                {
                    foreach (Transform child in player.GetComponentsInChildren<Transform>(true))
                    {
                        if (child != null && child.name == FlamethrowerContentAssets.MuzzleName &&
                            HasAncestorNamed(child, FlamethrowerContentAssets.PropPrefabName))
                            return child;
                    }
                }
            }

            Transform visual = transform.Find(WeaponVisuals.FlamethrowerVisualChildName);
            if (visual == null)
                return null;
            foreach (Transform child in visual.GetComponentsInChildren<Transform>(true))
                if (child.name == FlamethrowerContentAssets.MuzzleName)
                    return child;
            return null;
        }

        /// <summary>Hard stop for holster/disable: clears live particles and drops the envelope the same frame.</summary>
        private void StopEffects()
        {
            _streamTarget = 0f;
            _streamIntensity = 0f;
            _streamTailTimer = 0f;
            _streamEmitting = false;

            if (_streamObject != null)
            {
                foreach (ParticleSystem particle in _streamObject.GetComponentsInChildren<ParticleSystem>(true))
                    particle.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                _streamObject.SetActive(false);
            }
            if (_streamLight != null)
                _streamLight.enabled = false;
            if (_streamAudio != null)
            {
                _streamAudio.volume = 0f;
                if (_streamAudio.isPlaying)
                    _streamAudio.Stop();
            }
        }

        private void SuppressVanillaGunPresentation()
        {
            if (_shotgun == null)
                return;
            _shotgun.safetyOn = true;
            _shotgun.hasHitGroundWithSafetyOff = false;
            _shotgun.misfireTimer = 0f;
            if (_shotgun.gunShootParticle != null)
            {
                _shotgun.gunShootParticle.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                _shotgun.gunShootParticle.gameObject.SetActive(false);
            }
        }

        private static FlamethrowerStreamDriver Find(ulong networkObjectId)
        {
            for (int i = Instances.Count - 1; i >= 0; i--)
            {
                FlamethrowerStreamDriver driver = Instances[i];
                if (driver == null)
                {
                    Instances.RemoveAt(i);
                    continue;
                }
                if (driver._shotgun != null && driver._shotgun.NetworkObjectId == networkObjectId)
                    return driver;
            }
            return null;
        }

        private static void OnClientDisconnect(ulong clientId)
        {
            if (!IsServer())
                return;
            foreach (FlamethrowerStreamDriver driver in Instances.ToArray())
            {
                if (driver != null && driver._shotgun?.playerHeldBy != null &&
                    driver._shotgun.playerHeldBy.playerClientId == clientId)
                {
                    driver._serverReloading = false;
                    driver._serverReloadRequested = 0;
                    driver._serverReloadClientId = ulong.MaxValue;
                    driver.ServerStopStream(true);
                    driver.BroadcastState(true, 0);
                }
            }
        }

        private static bool HasAncestorNamed(Transform transform, string name)
        {
            for (Transform current = transform; current != null; current = current.parent)
            {
                if (current.name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        private static bool IsServer()
        {
            return NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer;
        }

        private static bool Finite(Vector3 value)
        {
            return Finite(value.x) && Finite(value.y) && Finite(value.z);
        }

        private static bool Finite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        private struct StreamParticle
        {
            internal ParticleSystem System;
            internal float BaseRate;
            internal float BaseSize;
        }
    }
}
