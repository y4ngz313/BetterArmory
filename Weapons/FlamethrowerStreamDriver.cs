using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;
using BetterArmory.Effects;
using Y4NGZUpgrades.Interactive.Feedback;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Dedicated continuous-fire path. The cloned ShotgunItem is only the item/network shell.</summary>
    internal sealed class FlamethrowerStreamDriver : MonoBehaviour
    {
        internal const float MaxRange = FlamethrowerConeRules.MaxRange;
        internal const float MuzzleRadius = FlamethrowerConeRules.MuzzleRadius;
        internal const float EndRadius = FlamethrowerConeRules.EndRadius;
        internal const float FuelPerSecond = 10f;
        internal const int FuelAmmoCompatibilityId = -1;

        /// <summary>
        /// Enemy damage is a RATE (#401): one config key, "Enemy Damage Per Second" (default 1.0),
        /// becomes a per-creature interval through <see cref="SetDamagePerSecond"/> (at 1.0 a creature
        /// takes 1 vanilla force every 1.0 s), paired with the burn (1 force every 1.5 s, lasting 5 s
        /// after the creature leaves the flame) so sustained fire deals about 1.7 HP/s. The stream and
        /// ground fire share ONE limiter (<see cref="TouchEnemy"/>).
        /// Config-driven since 2026-08-22: <c>ArmoryContentConfig</c> applies the rate during Awake,
        /// before any driver exists, which is why these are mutable statics rather than consts.
        /// </summary>
        internal const float DefaultDamagePerSecond = FlamethrowerConeRules.DefaultDamagePerSecond;
        internal const float MinDamageInterval = 0.1f;
        internal const float MaxDamageInterval = 10f;

        /// <summary>
        /// How often the cone is swept for creatures (8 Hz). NOT the damage cadence: a creature
        /// entering the flame is hit quickly even during rapid sweeps across a horde, and
        /// <see cref="TouchEnemy"/> then holds it to <see cref="DamageInterval"/>.
        /// </summary>
        internal const float DamageScanInterval = FlamethrowerConeRules.DamageScanInterval;

        /// <summary>Burning over time lasts 5 s after leaving the flame, dealing 1 force every 1.5 s
        /// while alight; refreshing once a second keeps a creature burning.</summary>
        private const float BurnDurationSeconds = FlamethrowerConeRules.BurnDurationSeconds;
        private const int BurnDamagePerTick = FlamethrowerConeRules.BurnDamagePerTick;
        private const float BurnTickIntervalSeconds = FlamethrowerConeRules.BurnTickIntervalSeconds;
        private const float BurnRefreshInterval = 1f;
        /// <summary>Sustained flame exposure needed to ignite a Forest Giant into its vanilla
        /// burning-to-death state (BetterArmory#11).</summary>
        private const float ForestGiantIgniteSeconds = 5f;
        private const float ForestGiantDecayGraceSeconds = 3f;
        private const float ForestGiantDecayRate = 0.5f;

        internal static float DamagePerSecond { get; private set; } = DefaultDamagePerSecond;
        internal static float DamageInterval { get; private set; } = 1f / DefaultDamagePerSecond;
        internal static int DirectDamage { get; private set; } = 1;

        /// <summary>
        /// Turns a per-second rate into (force per hit, seconds between hits). Vanilla force is an
        /// integer, so below 10 per second it is always 1 force at 1/rate seconds (0.5 -> 1 every 2 s;
        /// 2 -> 1 every 0.5 s). Above that the interval floors at 0.1 s and the force grows instead.
        /// Rates under 0.1 per second clamp to 0.1; 0 or less disables enemy damage entirely.
        /// </summary>
        internal static void SetDamagePerSecond(float perSecond)
        {
            DamagePerSecond = Mathf.Max(0f, perSecond);
            if (DamagePerSecond <= 0f)
            {
                DirectDamage = 0;
                DamageInterval = MaxDamageInterval;
                return;
            }

            float interval = 1f / DamagePerSecond;
            if (interval >= MinDamageInterval)
            {
                DamageInterval = Mathf.Min(interval, MaxDamageInterval);
                DirectDamage = 1;
            }
            else
            {
                DamageInterval = MinDamageInterval;
                DirectDamage = Mathf.Max(1, Mathf.RoundToInt(DamagePerSecond * MinDamageInterval));
            }
        }

        /// <summary>
        /// The stream's player burn (#675 D7): every player in the cone but the holder takes
        /// <see cref="PlayerDamage"/> at most once per <see cref="PlayerIntervalSeconds"/>, by default
        /// the molotov pool's 8 HP every 0.5 s, through the pool's burn route
        /// (<see cref="MolotovNet.SendBurn"/>, a Burning death). Ground fire never burns players.
        /// Mutable statics for the same reason as the enemy rate: <c>ArmoryContentConfig</c> applies
        /// them before any driver exists. Only the host's values are ever read.
        /// </summary>
        internal static int PlayerDamage { get; private set; } = FlamethrowerPlayerBurnRules.DefaultPlayerDamage;
        internal static float PlayerIntervalSeconds { get; private set; } = FlamethrowerPlayerBurnRules.DefaultIntervalSeconds;

        /// <summary>Damage clamps to [0, <see cref="FlamethrowerPlayerBurnRules.MaxPlayerDamage"/>]
        /// (0 disables the player burn); the interval goes through
        /// <see cref="FlamethrowerPlayerBurnRules.ClampInterval"/>.</summary>
        internal static void SetPlayerBurn(int damage, float intervalSeconds)
        {
            PlayerDamage = Mathf.Clamp(damage, 0, FlamethrowerPlayerBurnRules.MaxPlayerDamage);
            PlayerIntervalSeconds = FlamethrowerPlayerBurnRules.ClampInterval(intervalSeconds);
        }

        internal const float AimSendInterval = FlamethrowerConeRules.AimSendInterval;
        internal const float AimTimeout = 0.25f;
        internal const float ReloadDuration = 4.2f;
        internal const int TankCapacity = 100;
        private const int DirectHitId = -9410;
        private const float StreamMinSizeScale = 0.6f;
        private const float StreamTailCapSeconds = 2f;
        // The stream light is an HDRP light in lumens (#397). A bare Light.intensity is candela
        // under HDRP, and the old 4.5 was invisible next to the additive flame. It rides INSIDE the
        // plume at StreamLightReach metres down the replicated damage direction, pulling back to
        // StreamLightSurfaceBackoff short of whatever surface the stream is hitting.
        private const float StreamLightRange = 7f;
        private const float StreamLightReach = 2.75f;
        private const float StreamLightSurfaceBackoff = 0.35f;
        private const float StreamLightMinimumDistance = 0.25f;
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
        // Registration latch: see NamedMessageLatch (#536).
        private static readonly NamedMessageLatch Latch = new NamedMessageLatch();
        private static NetworkManager _callbackManager;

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
        private AudioSource _streamCueAudio;
        private AudioSource _reloadAudio;
        // Audio owns its edges separately: prediction/teardown must never gate replicated visuals.
        private bool _streamAudioFiring;
        private bool _streamAudioSuppressed;
        private ulong _streamAudioHolderId = ulong.MaxValue;
        private bool _reloadAudioStateKnown;
        private bool _reloadAudioSuppressed;
        private ulong _reloadAudioHolderId = ulong.MaxValue;
        private float _nextEffectResolveTime;
        private Transform _cachedEffectMuzzle;
        private bool _cachedEffectMuzzleIsFirstPerson;
        private StreamParticle[] _streamParticles;
        private Light _streamLight;
        private HDAdditionalLightData _streamLightData;
        private float _streamReach = MaxRange;
        private bool _streamEmitting;
        private FlamethrowerStreamEnvelope _streamEnvelope;
        private Vector3 _streamLocalScale;
        private float _streamTailSeconds;
        // What ApplyStreamIntensity last wrote into the particle modules; NaN forces the next write.
        private float _appliedEmissionScale = float.NaN;
        private float _appliedSizeScale = float.NaN;
        private float _appliedBrightness = float.NaN;
        private float _streamAudioVolume = 1f;

        // A holder of their own, so this type's static constructor makes no engine call:
        // ArmoryContentConfig.ApplyToCatalogs sets the damage statics above in processes without one.
        private static class ShaderIds
        {
            internal static readonly int EmissiveColor = Shader.PropertyToID("_EmissiveColor");
            internal static readonly int EmissionColor = Shader.PropertyToID("_EmissionColor");
        }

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
            StopStreamAudio();
            StopReloadAudio();
            // A normal release detaches the cosmetic tail from the lowering weapon.
            if (_streamObject != null)
                Destroy(_streamObject);
        }

        private void OnDisable()
        {
            StopStreamAudio();
            StopReloadAudio();
            if (_localTriggerHeld)
                SetLocalUse(false);
            ResetLocalInput();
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
                    ResolveAim(probeFirstPerson: false, out Vector3 origin, out Vector3 direction);
                    SendAim(origin, direction);
                }
            }
            else if (_localTriggerHeld || _localReloading)
            {
                // A repaired/transferred holder can make SetLocalUse(false) reject the old local
                // player. Release only local input; the new owner's replicated stream stays intact.
                ResetLocalInput();
            }

            if (IsServer())
                ServerTick();

            UpdateStreamAudio(_replicatedFiring);
            UpdateReloadAudio();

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
            if (!_streamEnvelope.Firing || _streamObject == null || _serverDirection.sqrMagnitude < 0.0001f)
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
                _streamReach = MaxRange;
                _scorchDwellValid = false;
                _scorchDwellSeconds = 0f;
                return;
            }

            // The same trace tells the stream light how far it may sit down the plume before it
            // would pass into the surface the flame is washing over.
            _streamReach = hit.distance;

            float spacing = FlamethrowerScorchDecals.DefaultMinSpacing;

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

            if (_scorchDwellSeconds < ScorchDwellSeconds)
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
            {
                if (firing)
                    WeaponHolderReconciliation.LogRejectedUse(_shotgun,
                        NetworkManager.Singleton != null ? NetworkManager.Singleton.LocalClientId : ulong.MaxValue,
                        "local-holder");
                return;
            }

            firing = firing && !_localReloading && IsEquippedAndAlive() && _shotgun.shellsLoaded > 0;
            if (_localTriggerHeld == firing)
                return;

            _localTriggerHeld = firing;
            if (firing)
                _streamAudioSuppressed = false;
            CrosshairSignals.SetContinuousStream(firing);
            _shotgun.isBeingUsed = firing;
            ResolveAim(probeFirstPerson: true, out Vector3 origin, out Vector3 direction);
            SendUse(firing, origin, direction);
            WeaponFirstPersonAnimation.SetContinuousFiring(_weapon, _shotgun.playerHeldBy, firing);

            if (!firing)
                ApplyReplicatedState(false, _replicatedReloading, _shotgun.shellsLoaded, 0, authoritative: false);
        }

        internal bool TryBeginReload()
        {
            if (!IsLocalHolder() || !IsEquippedAndAlive() || _localReloading)
                return false;

            int missing = TankCapacity - Mathf.Clamp(_shotgun.shellsLoaded, 0, TankCapacity);
            int available = AmmoStorage.Get(WeaponAmmoType.Fuel);
            if (missing <= 0 || available <= 0)
                return false;

            SetLocalUse(false);
            _localReloading = true;
            _shotgun.isReloading = true;
            WeaponFirstPersonAnimation.OnWeaponReloadStarted(_weapon, _shotgun.playerHeldBy);
            TriggerWorldPropReload();
            PlayReloadAudio();
            SendReload(Mathf.Min(missing, available));
            return true;
        }

        private void ResetLocalInput()
        {
            if (_localTriggerHeld)
                CrosshairSignals.SetContinuousStream(false);
            _localTriggerHeld = false;
            _localReloading = false;
        }

        internal void ForceLocalStop()
        {
            // Pocket/discard can run before vanilla clears the holder, so silence first.
            StopStreamAudio();
            StopReloadAudio();
            SetLocalUse(false);
            ResetLocalInput();
            if (_shotgun != null)
                _shotgun.isReloading = false;
            ApplyReplicatedState(false, false, _shotgun != null ? _shotgun.shellsLoaded : 0, 0, authoritative: false);
            StopEffects();
        }

        internal static void RegisterNetworkHandlers()
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            bool rebound = Latch.IsArmed;
            if (messaging == null || !Latch.TryArm(messaging, manager.ShutdownInProgress))
                return;

            try
            {
                messaging.RegisterNamedMessageHandler(MsgUse, OnUseMessage);
                messaging.RegisterNamedMessageHandler(MsgAim, OnAimMessage);
                messaging.RegisterNamedMessageHandler(MsgReload, OnReloadMessage);
                messaging.RegisterNamedMessageHandler(MsgState, OnStateMessage);
                messaging.RegisterNamedMessageHandler(MsgGroundFire, OnGroundFireMessage);
                if (_callbackManager != manager)
                {
                    if (_callbackManager != null)
                        _callbackManager.OnClientDisconnectCallback -= OnClientDisconnect;
                    manager.OnClientDisconnectCallback += OnClientDisconnect;
                    _callbackManager = manager;
                }
                Plugin.Log?.LogInfo(rebound
                    ? "[Flamethrower] re-registered stream network handlers on a new session's messaging manager."
                    : "[Flamethrower] registered stream network handlers.");
            }
            catch (Exception exception)
            {
                Latch.Disarm();
                Plugin.Log?.LogWarning("[Flamethrower] network handler registration failed: " + exception.Message);
            }
        }

        /// <summary>
        /// Disarm the registration latch. Called from the GameNetworkManager.Disconnect postfix,
        /// the same seam Y4NGZWeaponNet.Reset uses, so the next session's Awake/Update
        /// re-registers against whatever Netcode builds next.
        /// </summary>
        internal static void ResetNetworkHandlers()
        {
            Latch.Disarm();
            StopAllAudio();
        }

        /// <summary>Round/session teardown silences audio without changing firing or its envelope.</summary>
        internal static void StopAllAudio()
        {
            for (int i = 0; i < Instances.Count; i++)
                if (Instances[i] != null)
                {
                    Instances[i].StopStreamAudio();
                    Instances[i].StopReloadAudio();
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
                            _nextDamageTime = Time.time + DamageScanInterval;
                            DamageExposedEnemies();
                            BurnExposedPlayers(Time.time);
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

            float interval = _serverFiring ? AimSendInterval : (_serverReloading ? 0.1f : 1f);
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
            {
                if (firing)
                    WeaponHolderReconciliation.LogRejectedUse(_shotgun, senderClientId, "server-holder");
                return;
            }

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
            if (Time.unscaledTime - _serverLastAimMessageTime < FlamethrowerConeRules.ServerAimMinInterval
                || !ValidateAim(origin, direction))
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
            if (Time.time < _nextGroundFireSampleTime)
                return;

            float elapsed = _lastGroundFireSampleTime > 0f
                ? Mathf.Min(Time.time - _lastGroundFireSampleTime, 0.5f)
                : GroundFireSampleInterval;
            _lastGroundFireSampleTime = Time.time;
            _nextGroundFireSampleTime = Time.time + GroundFireSampleInterval;

            // A patch is ground fire, so it needs a surface something can stand on. Spray on a wall
            // still scorches it, it just does not pool. Fire always melts overlapping Cryo ice patches
            // even when ground fire is disabled.
            if (!TryTraceStream(out RaycastHit hit))
            {
                ResetGroundFireDwell();
                return;
            }

            CryoIcePools.HostTryMeltNear(hit.point, 1.6f);

            if (Plugin.GroundFireEnabled != null && !Plugin.GroundFireEnabled.Value)
                return;
            if (hit.normal.y < GroundFireMinNormalY)
            {
                ResetGroundFireDwell();
                return;
            }

            float radius = FlamethrowerGroundFire.DefaultRadius;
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

            if (_groundFireDwellSeconds < FlamethrowerGroundFire.DefaultDwellSeconds)
                return;

            _groundFireDwellSeconds = 0f;
            if (FlamethrowerGroundFire.HasPatchNear(_groundFireDwellPoint, radius))
                return;

            float duration = FlamethrowerGroundFire.DefaultDurationSeconds;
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

        /// <summary>Reused across sweeps so the 4 Hz cone pass allocates nothing.</summary>
        private static readonly HashSet<EnemyAI> SeenEnemies = new HashSet<EnemyAI>();

        private struct EnemyTouch
        {
            public float LastDamage;
            public float LastBurn;
            public float LastFlameTouch;
            public float GiantFlameSeconds;
        }

        /// <summary>Per-creature limiter state shared by the stream and ground fire (#401).</summary>
        private static readonly Dictionary<EnemyAI, EnemyTouch> Touched = new Dictionary<EnemyAI, EnemyTouch>();
        private static readonly List<EnemyAI> PruneScratch = new List<EnemyAI>();
        private const int PruneThreshold = 32;

        /// <summary>
        /// THE ONE DAMAGE CHANNEL for everything the flamethrower does to a creature (#401). The
        /// stream's cone sweep and every ground-fire patch's sweep both land here, so whichever of
        /// them is touching a creature — or both — it takes <see cref="DirectDamage"/> at most once
        /// per <see cref="DamageInterval"/>. Server-only by its callers. The burn it sets is
        /// cosmetic (0 per tick): the flame ON the creature, not a damage source, and refreshed no
        /// more than once a second so a creature held in the stream does not broadcast a burn
        /// message every sweep. Returns true when a hit landed.
        /// </summary>
        internal static bool TouchEnemy(EnemyAI enemy, PlayerControllerB sourcePlayer, string channel)
        {
            if (enemy == null || enemy.isEnemyDead)
                return false;

            // Fire immediately thaws Cryo Freeze before dealing damage so fire kills char instead of shattering.
            CryoIcePools.HostThawEnemy(enemy);
            FireCharredEnemy.HostRecordFireTouch(enemy);

            float now = Time.time;
            EnemyTouch touch;
            bool known = Touched.TryGetValue(enemy, out touch);
            if (!known && Touched.Count >= PruneThreshold)
                PruneTouched(now);

            bool damaged = false;
            if (DirectDamage > 0 && (!known || now - touch.LastDamage >= DamageInterval))
            {
                touch.LastDamage = now;
                damaged = true;
                enemy.HitEnemy(DirectDamage, sourcePlayer, false, DirectHitId);
                int skipLocalPlayerId = GameNetworkManager.Instance?.localPlayerController != null
                    ? (int)GameNetworkManager.Instance.localPlayerController.playerClientId
                    : -1;
                enemy.HitEnemyClientRpc(DirectDamage, skipLocalPlayerId, false, DirectHitId);
                HitConfirmNet.ServerConfirm(sourcePlayer, HitConfirmKind.Fire, DirectDamage);
                if (enemy.isEnemyDead)
                    FireCharredEnemy.HostOnEnemyKilled(enemy);

                if (Plugin.FlameDamageDebugLogging != null && Plugin.FlameDamageDebugLogging.Value)
                {
                    // LogMessage, not LogInfo: the Gale profiles' disk logger drops Info.
                    Plugin.Log?.LogMessage(
                        "[Flamethrower] " + channel + " hit " +
                        (enemy.enemyType != null ? enemy.enemyType.enemyName : enemy.name) +
                        " for " + DirectDamage + " (hp now " + enemy.enemyHP + ") at t=" +
                        now.ToString("F2") + "s; next no sooner than +" + DamageInterval.ToString("F2") +
                        "s (" + DamagePerSecond.ToString("F2") + "/s)");
                }
            }

            if ((!known || now - touch.LastBurn >= BurnRefreshInterval) && !ExtinguisherDouse.IsEnemyDoused(enemy))
            {
                touch.LastBurn = now;
                int burnDamage = DirectDamage > 0 ? BurnDamagePerTick : 0;
                EnemyStatusEffects.ApplyBurning(enemy, sourcePlayer, BurnDurationSeconds, burnDamage, BurnTickIntervalSeconds);
            }

            // Forest Giant sustained-flame ignition (BetterArmory#11): after 5 s of flame exposure,
            // ignite the giant via its vanilla burning state so it bursts into flames and burns to death.
            if (DirectDamage > 0 && enemy is ForestGiantAI giant && !giant.isEnemyDead
                && giant.currentBehaviourStateIndex != 2 && !ExtinguisherDouse.IsEnemyDoused(enemy))
            {
                if (known && touch.LastFlameTouch > 0f)
                {
                    float dt = now - touch.LastFlameTouch;
                    if (dt > 0f && dt <= 1.25f)
                    {
                        touch.GiantFlameSeconds += Mathf.Min(dt, 0.5f);
                    }
                    else if (dt > ForestGiantDecayGraceSeconds)
                    {
                        touch.GiantFlameSeconds = Mathf.Max(
                            0f, touch.GiantFlameSeconds - (dt - ForestGiantDecayGraceSeconds) * ForestGiantDecayRate);
                        touch.GiantFlameSeconds += DamageScanInterval;
                    }
                    else
                    {
                        touch.GiantFlameSeconds += DamageScanInterval;
                    }
                }
                else
                {
                    touch.GiantFlameSeconds += DamageScanInterval;
                }

                if (touch.GiantFlameSeconds >= ForestGiantIgniteSeconds)
                {
                    StandaloneBurnNet.HostIgniteForestGiant(giant);
                    touch.GiantFlameSeconds = 0f;
                }
            }

            touch.LastFlameTouch = now;
            Touched[enemy] = touch;
            return damaged;
        }

        /// <summary>
        /// Forgets every creature (#475 L7). Called at round start, when everything the last round
        /// touched has been destroyed and nothing in the new one has been, and on disconnect. The
        /// map is static and only pruned once it reaches <see cref="PruneThreshold"/>, so it used to
        /// hold destroyed creatures across rounds for the life of the process.
        /// </summary>
        internal static void ResetEnemyTouches()
        {
            Touched.Clear();
            SeenEnemies.Clear();
        }

        /// <summary>
        /// Forgets every player's last stream burn (#675 D7), at the same two moments as
        /// <see cref="ResetEnemyTouches"/>: round start and disconnect.
        /// </summary>
        internal static void ResetPlayerBurns()
        {
            PlayerBurns.Clear();
        }

        /// <summary>
        /// Drops dead, destroyed, and cold entries. An entry is cold only once it is past the damage
        /// interval, so pruning can never let a creature be hit early.
        /// </summary>
        private static void PruneTouched(float now)
        {
            PruneScratch.Clear();
            foreach (KeyValuePair<EnemyAI, EnemyTouch> pair in Touched)
            {
                EnemyAI enemy = pair.Key;
                bool cold = now - Mathf.Max(pair.Value.LastDamage, pair.Value.LastBurn) >
                    Mathf.Max(DamageInterval, BurnRefreshInterval);
                if (enemy == null || enemy.isEnemyDead || cold)
                    PruneScratch.Add(enemy);
            }

            for (int i = 0; i < PruneScratch.Count; i++)
                Touched.Remove(PruneScratch[i]);
            PruneScratch.Clear();
        }

        /// <summary>Overlap scratch for the collider pass; sized for a crowded horde corridor.</summary>
        private static readonly Collider[] ConeColliders = new Collider[FlamethrowerConeRules.ConeColliderBufferSize];
        private static int _enemiesLayerMask;

        /// <summary>
        /// Inside the cone and not behind world geometry. A point within
        /// <see cref="FlamethrowerConeRules.PointBlankUnoccludedDepth"/> of the nozzle skips the
        /// occlusion ray, so a creature pressed against the barrel is never hidden by it.
        /// </summary>
        private bool IsExposed(Vector3 point, EnemyAI enemy) =>
            IsPointInsideCone(point)
            && (Vector3.Dot(point - _serverOrigin, _serverDirection) <= FlamethrowerConeRules.PointBlankUnoccludedDepth
                || !IsWorldOccluded(_serverOrigin, point, enemy));

        /// <summary>
        /// Two passes (#398, hardened for hordes). The first asks physics for up to 256 hit colliders on
        /// the Enemies layer inside the cone's pulled-back bounding capsule and tests the nearest point of
        /// each collider to the cone axis. The second walks the live enemy list for any creature missed by
        /// the collider pass (buffer overflow, non-19 layer, modded hierarchy), testing every enabled
        /// overlap collider plus multi-height body probes so no visually burning enemy is skipped.
        /// </summary>
        private void DamageExposedEnemies()
        {
            PlayerControllerB sourcePlayer = _shotgun.playerHeldBy;
            if (sourcePlayer == null)
                return;

            SeenEnemies.Clear();
            DamageEnemiesByCollider(sourcePlayer);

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

        private void DamageEnemiesByCollider(PlayerControllerB sourcePlayer)
        {
            if (_enemiesLayerMask == 0)
            {
                _enemiesLayerMask = LayerMask.GetMask("Enemies", "EnemiesNotRendered");
                if (_enemiesLayerMask == 0)
                    _enemiesLayerMask = (1 << 19) | (1 << 23);
            }

            Vector3 axisStart = _serverOrigin - _serverDirection * FlamethrowerConeRules.PointBlankTolerance;
            Vector3 axisEnd = _serverOrigin + _serverDirection * MaxRange;
            int count = Physics.OverlapCapsuleNonAlloc(
                axisStart, axisEnd, EndRadius, ConeColliders, _enemiesLayerMask, QueryTriggerInteraction.Collide);
            for (int i = 0; i < count; i++)
            {
                Collider collider = ConeColliders[i];
                ConeColliders[i] = null;
                if (collider == null)
                    continue;

                EnemyAI enemy = ResolveEnemyFromCollider(collider);
                if (enemy == null || enemy.isEnemyDead || SeenEnemies.Contains(enemy))
                    continue;

                // Nearest point of this collider to the cone axis, allowing the point-blank zone.
                float centreAlong = Mathf.Clamp(
                    Vector3.Dot(collider.bounds.center - _serverOrigin, _serverDirection),
                    -FlamethrowerConeRules.PointBlankTolerance, MaxRange);
                Vector3 point = ClosestPointOnCollider(collider, _serverOrigin + _serverDirection * centreAlong);
                if (!IsExposed(point, enemy))
                    continue;

                SeenEnemies.Add(enemy);
                ApplyStreamHit(enemy, sourcePlayer);
            }
        }

        private void DamageEnemyIfExposed(EnemyAI enemy, PlayerControllerB sourcePlayer)
        {
            if (enemy == null || enemy.isEnemyDead || !SeenEnemies.Add(enemy))
                return;

            // Check every enabled overlap collider first (same closest-point test as pass 1), so a
            // horde that saturates the physics overlap array or uses non-layer-19 hitboxes still hits.
            Collider[] colliders = enemy.overlapColliders;
            if (colliders != null)
            {
                for (int i = 0; i < colliders.Length; i++)
                {
                    Collider col = colliders[i];
                    if (col == null || !col.enabled || !col.gameObject.activeInHierarchy)
                        continue;

                    float along = Mathf.Clamp(
                        Vector3.Dot(col.bounds.center - _serverOrigin, _serverDirection),
                        -FlamethrowerConeRules.PointBlankTolerance, MaxRange);
                    Vector3 point = ClosestPointOnCollider(col, _serverOrigin + _serverDirection * along);
                    if (IsExposed(point, enemy))
                    {
                        ApplyStreamHit(enemy, sourcePlayer);
                        return;
                    }
                }
            }

            // Multi-height body probe fallback for creatures without active overlap colliders.
            Vector3 root = enemy.transform.position;
            if (IsExposed(root + Vector3.up * 0.9f, enemy)
                || IsExposed(root + Vector3.up * 0.35f, enemy)
                || IsExposed(root + Vector3.up * 1.45f, enemy))
            {
                ApplyStreamHit(enemy, sourcePlayer);
            }
        }

        private void ApplyStreamHit(EnemyAI enemy, PlayerControllerB sourcePlayer)
        {
            TouchEnemy(enemy, sourcePlayer, "stream");
        }

        private bool IsPointInsideCone(Vector3 point)
        {
            return FlamethrowerConeRules.IsPointInsideCone(
                _serverOrigin.x, _serverOrigin.y, _serverOrigin.z,
                _serverDirection.x, _serverDirection.y, _serverDirection.z,
                point.x, point.y, point.z);
        }

        /// <summary>
        /// Per-player limiter shared by every stream (#675 D7), the players' <see cref="Touched"/>.
        /// HOST-ONLY state, never replicated: only <see cref="BurnExposedPlayers"/> touches it, which
        /// only <see cref="ServerTick"/> calls, which <see cref="Update"/> runs only under
        /// <see cref="IsServer"/>. A client never sweeps players or sends a burn, and a late joiner has
        /// nothing to catch up on: its player burns once the host's sweep first sees it in the cone.
        /// </summary>
        private static readonly FlamethrowerPlayerBurnRules.PlayerBurnClock PlayerBurns =
            new FlamethrowerPlayerBurnRules.PlayerBurnClock();
        private static bool _playerBurnFailureLogged;
        private const float PlayerChestHeight = 1f;

        /// <summary>
        /// The stream's player pass (#675 D7), on the creature pass's host sweep and under the
        /// same firing and aim guards. Every player but the holder (the molotov's no-toggle
        /// friendly-fire rule, minus the thrower grace: the holder never burns) who is controlled,
        /// alive, not doused and exposed to the cone burns for <see cref="PlayerDamage"/>, at most once
        /// per <see cref="PlayerIntervalSeconds"/> across every stream. No allocation.
        /// </summary>
        private void BurnExposedPlayers(float now)
        {
            PlayerControllerB holder = _shotgun.playerHeldBy;
            StartOfRound round = StartOfRound.Instance;
            PlayerControllerB[] players = round != null ? round.allPlayerScripts : null;
            if (holder == null || players == null)
                return;

            int damage = PlayerDamage;
            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB player = players[i];
                if (player == null || player == holder || !player.isPlayerControlled || player.isPlayerDead)
                    continue;
                if (!IsPlayerExposed(player))
                    continue;

                // Fire always thaws a frozen teammate immediately, even if friendly fire damage is 0 or doused.
                CryoIcePools.HostThawPlayer(player);

                if (damage <= 0
                    || !FlamethrowerPlayerBurnRules.IsBurnable(false, player.isPlayerControlled,
                        player.isPlayerDead, ExtinguisherDouse.IsPlayerDoused(player), damage))
                    continue;
                if (!PlayerBurns.TryConsume(player.NetworkObjectId, now, PlayerIntervalSeconds))
                    continue;

                // Another mod's DamagePlayer patch may throw on the host's own player; that must not
                // abort this ServerTick (ground fire, reload and the state broadcast run after it).
                try
                {
                    MolotovNet.SendBurn(player, damage);
                }
                catch (Exception e)
                {
                    if (!_playerBurnFailureLogged)
                    {
                        _playerBurnFailureLogged = true;
                        Plugin.Log?.LogWarning("[Flamethrower] player burn threw (logged once): " + e);
                    }
                }
            }
        }

        /// <summary>
        /// The creature collider test applied to a player: the point of <c>playerCollider</c> nearest
        /// the cone axis, at the axis depth of its centre, must lie in the cone with no world geometry
        /// before it (the mask holds no player layer, so a body never shields itself; vanilla's
        /// shotgun friendly fire casts the same way). Without a live collider the chest and the head
        /// are sampled instead.
        /// </summary>
        private bool IsPlayerExposed(PlayerControllerB player)
        {
            Collider collider = player.playerCollider;
            if (collider != null && collider.enabled && collider.gameObject.activeInHierarchy)
            {
                float centreAlong = Mathf.Clamp(
                    Vector3.Dot(collider.bounds.center - _serverOrigin, _serverDirection), 0f, MaxRange);
                Vector3 point = ClosestPointOnCollider(collider, _serverOrigin + _serverDirection * centreAlong);
                return IsPointInsideCone(point) && !IsWorldOccluded(_serverOrigin, point, null);
            }

            Vector3 chest = player.transform.position + Vector3.up * PlayerChestHeight;
            if (IsPointInsideCone(chest) && !IsWorldOccluded(_serverOrigin, chest, null))
                return true;
            Camera camera = player.gameplayCamera;
            if (camera == null)
                return false;
            Vector3 head = camera.transform.position;
            return IsPointInsideCone(head) && !IsWorldOccluded(_serverOrigin, head, null);
        }

        internal static EnemyAI ResolveEnemyFromCollider(Collider collider)
        {
            EnemyAICollisionDetect detect = collider.GetComponent<EnemyAICollisionDetect>();
            if (detect != null && detect.mainScript != null)
                return detect.mainScript;
            return collider.GetComponentInParent<EnemyAI>();
        }

        /// <summary>
        /// Collider.ClosestPoint is only defined for primitives and convex meshes; a concave mesh
        /// falls back to its axis-aligned bounds, which is still the enemy's own volume rather than a
        /// point floating above its root.
        /// </summary>
        internal static Vector3 ClosestPointOnCollider(Collider collider, Vector3 point)
        {
            if (collider is MeshCollider mesh && !mesh.convex)
                return collider.bounds.ClosestPoint(point);
            return collider.ClosestPoint(point);
        }

        internal static bool IsWorldOccluded(Vector3 origin, Vector3 point, EnemyAI target)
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
            return Vector3.Distance(origin, reference.position) <= 3.5f;
        }

        /// <summary>
        /// The sender of a named message is identified by its Netcode client id, which is the
        /// holder's <c>actualClientId</c>. <c>playerClientId</c> is the 0-3 player slot index; the
        /// two coincide in a fresh lobby and diverge the moment anyone rejoins, because the slot is
        /// kept while Netcode hands out a new client id. Comparing the slot here (#390) made the host
        /// silently drop every use, aim, and reload message from a reconnected client.
        /// </summary>
        private bool SenderOwnsHeldWeapon(ulong senderClientId)
        {
            return ServerHolderValid() && _shotgun.playerHeldBy.actualClientId == senderClientId;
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

        private void ResolveAim(bool probeFirstPerson, out Vector3 origin, out Vector3 direction)
        {
            PlayerControllerB holder = _shotgun != null ? _shotgun.playerHeldBy : null;
            Camera camera = holder != null ? holder.gameplayCamera : null;
            Transform aim = camera != null ? camera.transform :
                (_shotgun != null && _shotgun.shotgunRayPoint != null ? _shotgun.shotgunRayPoint : transform);
            Transform muzzle = ResolveEffectMuzzle(probeFirstPerson);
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
            driver.ApplyReplicatedState(firing, reloading, fuel, reloadAdded, authoritative: true);
        }

        private void ApplyReplicatedState(bool firing, bool reloading, int fuel, int reloadAdded,
            bool authoritative)
        {
            bool reloadStarted = reloading && !_replicatedReloading;
            bool reloadEnded = !reloading && _replicatedReloading;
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
                // Exactly the fuel the tank took; a fuel tank item keeps the rest.
                if (reloadAdded > 0 && !AmmoStorage.TryConsume(WeaponAmmoType.Fuel, reloadAdded))
                    Plugin.Log?.LogWarning("[Flamethrower] completed reload exceeded the owner's Fuel snapshot.");
            }

            Animator worldAnimator = ResolveWorldAnimator();
            if (worldAnimator != null)
            {
                worldAnimator.SetBool("Y4NGZ_FlamethrowerProp_Firing", _replicatedFiring);
                if (reloadStarted)
                    worldAnimator.SetTrigger("Y4NGZ_FlamethrowerProp_Reload");
            }

            if (authoritative)
                ApplyReloadAudioState(reloading, reloadStarted, reloadEnded);

            UpdateStreamAudio(_replicatedFiring);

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
            // The muzzle re-check is throttled in BOTH states, not just while the stream object is
            // missing: once the stream existed the old gate let it run EVERY frame of sustained fire
            // (ExtremeStep 2026-08-06: this Update spiked to 38.7 ms, 12 hitches). This throttled
            // re-check is also the only per-frame caller allowed to probe for a first-person prop
            // behind a cached world muzzle (#475 H2), so 0.25 s still catches an FP/world swap.
            if (_streamObject == null || Time.unscaledTime >= _nextEffectResolveTime)
            {
                _nextEffectResolveTime = Time.unscaledTime + 0.25f;
                Transform muzzle = ResolveEffectMuzzle(probeFirstPerson: true);
                if (muzzle == null)
                    return;

                if (_streamObject == null || _streamMuzzle != muzzle)
                {
                    if (_streamObject != null)
                        Destroy(_streamObject);
                    _streamMuzzle = muzzle;
                    _streamLight = null;
                    _streamLightData = null;
                    _streamEmitting = false;
                    _streamObject = FlamethrowerContentAssets.CreateStreamObject(muzzle);
                    _streamLocalScale = _streamObject.transform.localScale;
                    CacheStreamParticles();
                    CreateStreamLight();
                    // A stream built on the world muzzle sits under the model a first-person
                    // session hides; that session caches its renderer set, so it must look again.
                    WeaponFirstPersonAnimation.InvalidateHeldVisuals();
                }
            }

            if (_streamObject == null)
                return;

            if (_streamObject.transform.parent != _streamMuzzle)
            {
                _streamObject.transform.SetParent(_streamMuzzle, false);
                _streamObject.transform.localPosition = Vector3.zero;
                _streamObject.transform.localRotation = Quaternion.identity;
                _streamObject.transform.localScale = _streamLocalScale;
                WeaponFirstPersonAnimation.InvalidateHeldVisuals();
            }
            _streamEnvelope.Start();
            if (_streamLight == null)
                CreateStreamLight();

            if (_streamObject != null && !_streamEmitting)
            {
                // The vanilla RadMech particle only restarts cleanly through an activation reset.
                if (!_streamObject.activeSelf)
                {
                    _streamObject.SetActive(false);
                    _streamObject.SetActive(true);
                }
                ApplyStreamIntensity();
                for (int i = 0; i < _streamParticles.Length; i++)
                {
                    ParticleSystem particle = _streamParticles[i].System;
                    if (particle != null)
                        particle.Play(false);
                }
                _streamEmitting = true;
            }

            EnsureStreamAudio();
        }

        private void EnsureStreamAudio()
        {
            if (!_streamAudioFiring || _streamAudioSuppressed)
                return;
            if (_streamAudio == null)
            {
                _streamAudio = CreateStreamAudio(loop: true);
                _streamAudioVolume = _streamAudio.volume;
                _streamAudio.volume = 0f;
            }
            // A bundle absent at first use may become available during the same burst.
            if (_streamAudio.clip == null)
                _streamAudio.clip = FireAudioAssets.Get("flamethrower_loop");
            if (_streamAudio.clip != null && !_streamAudio.isPlaying)
                _streamAudio.Play();
        }

        private AudioSource CreateStreamAudio(bool loop)
        {
            AudioSource source = gameObject.AddComponent<AudioSource>();
            source.loop = loop;
            source.playOnAwake = false;
            source.spatialBlend = 1f;
            source.minDistance = 1f;
            source.maxDistance = 25f;
            source.rolloffMode = AudioRolloffMode.Linear;
            // The vanilla shotgun's mixer group, like every other gun source (#473).
            WeaponSoundRegistry.ApplyFoleyBusGroup(source);
            return source;
        }

        private void PlayStreamCue(string cue)
        {
            AudioClip clip = FireAudioAssets.Get(cue);
            if (clip == null)
                return;
            if (_streamCueAudio == null)
                _streamCueAudio = CreateStreamAudio(loop: false);
            _streamCueAudio.PlayOneShot(clip);
        }

        private void UpdateStreamAudio(bool firing)
        {
            PlayerControllerB holder = _shotgun != null ? _shotgun.playerHeldBy : null;
            if (!isActiveAndEnabled || !IsEquippedAndAlive() || !holder.isPlayerControlled)
            {
                // A late join may receive firing before the holder is assigned. Do not latch a
                // teardown until this peer has actually owned audio for that holder.
                if (_streamAudioFiring || (_streamAudio != null && _streamAudio.isPlaying) ||
                    (_streamCueAudio != null && _streamCueAudio.isPlaying))
                    StopStreamAudio();
                return;
            }
            if (_streamAudioSuppressed)
            {
                // Repeated firing snapshots cannot resurrect a burst silenced by teardown.
                if (!firing)
                    _streamAudioSuppressed = false;
                return;
            }

            bool audibleFiring = firing && (!IsLocalHolder() || _localTriggerHeld);
            // A delayed firing snapshot after a local release still drives the original visuals,
            // but must neither reignite the sound nor reopen its fading loop.
            if (firing && !audibleFiring)
                StopStreamLoop();
            if (_streamAudioFiring == audibleFiring)
                return;
            _streamAudioFiring = audibleFiring;
            if (audibleFiring)
                _streamAudioHolderId = holder.actualClientId;
            PlayStreamCue(audibleFiring ? "flamethrower_ignite" : "flamethrower_end");
        }

        private void StopStreamLoop()
        {
            if (_streamAudio == null)
                return;
            _streamAudio.volume = 0f;
            if (_streamAudio.isPlaying)
                _streamAudio.Stop();
        }

        private void StopStreamAudio()
        {
            _streamAudioFiring = false;
            _streamAudioSuppressed = true;
            StopStreamLoop();
            if (_streamCueAudio != null)
                _streamCueAudio.Stop();
        }

        private void ApplyReloadAudioState(bool reloading, bool reloadStarted, bool reloadEnded)
        {
            if (!reloading)
            {
                // The owner predicts the cue at the click, so an idle snapshot the host sent before it
                // handled the reload message can arrive after the click. Only the replicated falling
                // edge (host accepted, then finished or cancelled) ends the owner's cue; holder exit is
                // handled by UpdateReloadAudio/ForceLocalStop. A predicted reload the host rejects plays out.
                if (reloadEnded || !IsLocalHolder())
                    StopReloadAudio();
                _reloadAudioSuppressed = false;
            }
            else if (_reloadAudioStateKnown && reloadStarted && !IsLocalHolder())
            {
                // A holder transfer can arrive between Update and this snapshot.
                UpdateReloadAudio();
                if (!_reloadAudioSuppressed)
                    PlayReloadAudio();
            }

            // A first snapshot already reloading has no start time. Late joiners skip that cue;
            // local presentation clears must not re-arm a reload silenced by interruption.
            _reloadAudioStateKnown = true;
        }

        private void PlayReloadAudio()
        {
            StopReloadAudio();
            if (!isActiveAndEnabled || !IsEquippedAndAlive() || !_shotgun.playerHeldBy.isPlayerControlled)
                return;

            _reloadAudioSuppressed = false;
            _reloadAudioHolderId = _shotgun.playerHeldBy.actualClientId;
            AudioClip clip = WeaponSoundRegistry.GetReloadStartClip(WeaponCatalog.FlameThrowerId);
            // Decode may still be pending. Consume this start edge without a delayed retry.
            if (clip == null)
                return;

            if (_reloadAudio == null)
            {
                // Stay on the held item's transform, not the stream's detached release tail.
                _reloadAudio = gameObject.AddComponent<AudioSource>();
                _reloadAudio.playOnAwake = false;
                _reloadAudio.loop = false;
                _reloadAudio.dopplerLevel = 0f;
                _reloadAudio.spatialBlend = 1f;
                _reloadAudio.rolloffMode = AudioRolloffMode.Linear;
                _reloadAudio.minDistance = 1f;
                _reloadAudio.maxDistance = 25f;
            }
            WeaponSoundRegistry.ApplyFoleyBus(_reloadAudio);
            // Take 3 is 4.16 s, its last sound ends 3.688 s in, and the reload ends at 4.2 s. The delay is
            // the Flame Thrower row's ReloadStartCueDelaySeconds (doc 26), clamped so the falling edge
            // never trims that last sound (ExtinguisherRules.ClampTankSwapCueDelay).
            float delay = ExtinguisherRules.ClampTankSwapCueDelay(
                WeaponCatalog.FlameThrower.ReloadStartCueDelaySeconds, ReloadDuration);
            _reloadAudio.pitch = 1f;
            _reloadAudio.clip = clip;
            _reloadAudio.PlayDelayed(delay);
        }

        private void UpdateReloadAudio()
        {
            if (_reloadAudioHolderId == ulong.MaxValue)
                return;

            PlayerControllerB holder = _shotgun != null ? _shotgun.playerHeldBy : null;
            if (!isActiveAndEnabled || !IsEquippedAndAlive() || !holder.isPlayerControlled ||
                holder.actualClientId != _reloadAudioHolderId)
                StopReloadAudio();
        }

        private void StopReloadAudio()
        {
            // Only a replicated reload in progress can deliver a stale reloading=true snapshot after a
            // local clear, so only that raises the flag. An idle stop leaves it alone (it must not swallow
            // the next rising edge, nor undo an earlier guard); PlayReloadAudio and reloading=false clear it.
            if (_replicatedReloading)
                _reloadAudioSuppressed = true;
            _reloadAudioHolderId = ulong.MaxValue;
            if (_reloadAudio == null)
                return;
            _reloadAudio.Stop();
            _reloadAudio.clip = null;
            _reloadAudio.pitch = 1f;
        }

        /// <summary>Snapshots the authored emission/size so the envelope can scale them without per-frame lookups.</summary>
        private void CacheStreamParticles()
        {
            _streamTailSeconds = 0f;
            _appliedEmissionScale = float.NaN;
            _appliedSizeScale = float.NaN;
            _appliedBrightness = float.NaN;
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
                ParticleSystem.MainModule main = particle.main;
                // Emitted fire stays where it was released while the holder lowers the gun.
                main.simulationSpace = ParticleSystemSimulationSpace.World;
                ParticleSystemRenderer renderer = particle.GetComponent<ParticleSystemRenderer>();
                Material material = renderer != null ? renderer.sharedMaterial : null;
                var properties = new MaterialPropertyBlock();
                if (renderer != null)
                    renderer.GetPropertyBlock(properties);
                _streamParticles[i] = new StreamParticle
                {
                    System = particle,
                    BaseRate = particle.emission.rateOverTimeMultiplier,
                    BaseSize = main.startSizeMultiplier,
                    Renderer = renderer,
                    Properties = properties,
                    HasEmissiveColor = material != null && material.HasProperty(ShaderIds.EmissiveColor),
                    HasEmissionColor = material != null && material.HasProperty(ShaderIds.EmissionColor),
                    EmissiveColor = material != null && material.HasProperty(ShaderIds.EmissiveColor)
                        ? material.GetColor(ShaderIds.EmissiveColor) : Color.black,
                    EmissionColor = material != null && material.HasProperty(ShaderIds.EmissionColor)
                        ? material.GetColor(ShaderIds.EmissionColor) : Color.black
                };
                _streamTailSeconds = Mathf.Max(_streamTailSeconds, main.startLifetime.constantMax);
            }
            _streamTailSeconds = Mathf.Min(_streamTailSeconds, StreamTailCapSeconds);
        }

        private void CreateStreamLight()
        {
            if (_streamObject == null)
                return;

            // The stream object is re-aimed down _serverDirection every LateUpdate, so a child on
            // its local +Z rides the same axis the damage cone and the particles use.
            GameObject lightObject = new GameObject("Y4NGZ_FlamethrowerStream_Light");
            lightObject.transform.SetParent(_streamObject.transform, worldPositionStays: false);
            lightObject.transform.localPosition = Vector3.forward * StreamLightMinimumDistance;
            lightObject.transform.localRotation = Quaternion.identity;
            _streamLightData = lightObject.AddHDLight(HDLightTypeAndShape.Point);
            _streamLight = lightObject.GetComponent<Light>();
            _streamLight.color = new Color(1f, 0.42f, 0.12f);
            _streamLight.range = StreamLightRange;
            _streamLight.shadows = LightShadows.None;
            _streamLight.bounceIntensity = 0.28f;
            _streamLightData.SetIntensity(ResolveVisibleLightLumens(), LightUnit.Lumen);
            _streamLightData.affectsVolumetric = true;
            _streamLightData.volumetricDimmer = 0.25f;
            _streamLight.enabled = false;
        }

        /// <summary>Drives the local intensity envelope from the replicated firing bool, on every client.</summary>
        private void AdvanceStreamEnvelope()
        {
            if (_streamObject == null)
                return;

            _streamEnvelope.Tick(Time.deltaTime, FlamethrowerStreamEnvelope.DefaultAttackSeconds);
            ApplyStreamIntensity();

            if (_streamEmitting && !_streamEnvelope.ShouldEmit)
            {
                for (int i = 0; i < _streamParticles.Length; i++)
                    if (_streamParticles[i].System != null)
                        _streamParticles[i].System.Stop(false, ParticleSystemStopBehavior.StopEmitting);
                _streamEmitting = false;
            }
            if (!_streamEnvelope.Active && _streamObject.activeSelf)
                _streamObject.SetActive(false);
        }

        private void ApplyStreamIntensity()
        {
            float intensity = _streamEnvelope.Intensity;
            float emissionScale = _streamEnvelope.Emission;
            float sizeScale = Mathf.Lerp(StreamMinSizeScale, 1f, intensity);
            float brightness = FlamethrowerStreamEnvelope.DefaultFlameBrightness * intensity;
            // Module and property-block writes only when the envelope moved (#475 M6). Sustained
            // fire holds all three at their ceiling, and this runs every frame the stream exists.
            if (_streamObject != null && _streamObject.activeSelf && _streamParticles != null
                && (emissionScale != _appliedEmissionScale || sizeScale != _appliedSizeScale
                    || brightness != _appliedBrightness))
            {
                _appliedEmissionScale = emissionScale;
                _appliedSizeScale = sizeScale;
                _appliedBrightness = brightness;
                for (int i = 0; i < _streamParticles.Length; i++)
                {
                    ParticleSystem particle = _streamParticles[i].System;
                    if (particle == null)
                        continue;
                    ParticleSystem.EmissionModule emission = particle.emission;
                    emission.rateOverTimeMultiplier = _streamParticles[i].BaseRate * emissionScale;
                    ParticleSystem.MainModule main = particle.main;
                    main.startSizeMultiplier = _streamParticles[i].BaseSize * sizeScale;
                    StreamParticle stream = _streamParticles[i];
                    if (stream.Renderer != null && (stream.HasEmissiveColor || stream.HasEmissionColor))
                    {
                        if (stream.HasEmissiveColor)
                            stream.Properties.SetColor(ShaderIds.EmissiveColor, stream.EmissiveColor * brightness);
                        if (stream.HasEmissionColor)
                            stream.Properties.SetColor(ShaderIds.EmissionColor, stream.EmissionColor * brightness);
                        stream.Renderer.SetPropertyBlock(stream.Properties);
                    }
                }
            }

            if (_streamLight != null)
            {
                _streamLight.enabled = intensity > 0f;
                if (_streamLight.enabled)
                {
                    float flicker = 0.9f + Mathf.PerlinNoise(Time.time * 15f, GetInstanceID() * 0.01f) * 0.2f;
                    float lumens = ResolveVisibleLightLumens() * intensity * flicker;
                    if (_streamLightData != null)
                        _streamLightData.SetIntensity(lumens, LightUnit.Lumen);
                    else
                        _streamLight.intensity = lumens;

                    // Freeze the release light with its detached plume, rather than sweeping a
                    // bright spot across the ground as the carry animation lowers the muzzle.
                    if (_streamEnvelope.Firing)
                    {
                        float reach = Mathf.Min(StreamLightReach, _streamReach - StreamLightSurfaceBackoff);
                        _streamLight.transform.localPosition =
                            Vector3.forward * Mathf.Max(StreamLightMinimumDistance, reach);
                    }
                }
            }

            if (_streamAudio != null)
            {
                _streamAudio.volume = _streamAudioVolume * intensity;
                if (intensity <= 0f && _streamAudio.isPlaying)
                    _streamAudio.Stop();
            }
        }

        /// <summary>Cosmetic release: taper emission, then let the last particles finish with light/audio.</summary>
        private void ReleaseEffects()
        {
            if (!_streamEnvelope.Release(FlamethrowerStreamEnvelope.DefaultReleaseSeconds, _streamTailSeconds))
                return;
            if (_streamObject != null)
                _streamObject.transform.SetParent(null, true);
        }

        private static float ResolveVisibleLightLumens() => FlamethrowerStreamEnvelope.DefaultLightLumens;

        /// <summary>
        /// The muzzle the stream and the aim origin ride on: the first-person prop's for the local
        /// holder, the world model's otherwise. Cached (#475 H2): the search walks the holder's
        /// whole rig and reads every Transform's name, and the aim send alone asked for it ten times
        /// a second while firing. A cached first-person muzzle stays valid while it lives under the
        /// local holder (the prop is destroyed with its session, which drops it). A cached world
        /// muzzle stays valid for anyone else; for the local holder it is re-probed only when
        /// <paramref name="probeFirstPerson"/> asks — the trigger edge and the stream's own 0.25 s
        /// re-check — which is how the stream still moves onto a first-person prop built after
        /// firing began, while the 10 Hz aim send reads the cache.
        /// </summary>
        private Transform ResolveEffectMuzzle(bool probeFirstPerson)
        {
            bool localHolder = IsLocalHolder();
            PlayerControllerB player = localHolder ? _shotgun.playerHeldBy : null;
            if (_cachedEffectMuzzle != null)
            {
                if (_cachedEffectMuzzleIsFirstPerson)
                {
                    if (player != null && _cachedEffectMuzzle.IsChildOf(player.transform))
                        return _cachedEffectMuzzle;
                }
                else if (!localHolder || !probeFirstPerson)
                {
                    return _cachedEffectMuzzle;
                }
            }

            _cachedEffectMuzzle = null;
            if (player != null)
            {
                foreach (Transform child in player.GetComponentsInChildren<Transform>(true))
                {
                    if (child != null && child.name == FlamethrowerContentAssets.MuzzleName &&
                        HasAncestorNamed(child, FlamethrowerContentAssets.PropPrefabName))
                    {
                        _cachedEffectMuzzle = child;
                        _cachedEffectMuzzleIsFirstPerson = true;
                        return child;
                    }
                }
            }

            Transform visual = transform.Find(WeaponVisuals.FlamethrowerVisualChildName);
            if (visual == null)
                return null;
            foreach (Transform child in visual.GetComponentsInChildren<Transform>(true))
            {
                if (child.name == FlamethrowerContentAssets.MuzzleName)
                {
                    _cachedEffectMuzzle = child;
                    _cachedEffectMuzzleIsFirstPerson = false;
                    return child;
                }
            }
            return null;
        }

        /// <summary>Hard stop for holster/disable: clears live particles and drops the envelope the same frame.</summary>
        private void StopEffects()
        {
            _streamEnvelope.Stop();
            _streamEmitting = false;

            if (_streamObject != null)
            {
                foreach (ParticleSystem particle in _streamObject.GetComponentsInChildren<ParticleSystem>(true))
                    particle.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                _streamObject.SetActive(false);
            }
            if (_streamLight != null)
                _streamLight.enabled = false;
            StopStreamAudio();
            StopReloadAudio();
        }

        private void SuppressVanillaGunPresentation()
        {
            if (_shotgun == null)
                return;
            _shotgun.safetyOn = true;
            _shotgun.hasHitGroundWithSafetyOff = false;
            _shotgun.misfireTimer = 0f;
            // Only when something re-activated it (#475 M5): this runs every frame, and a Stop plus
            // SetActive on an already-parked particle was the whole per-frame cost.
            ParticleSystem vanillaParticle = _shotgun.gunShootParticle;
            if (vanillaParticle != null && vanillaParticle.gameObject.activeSelf)
            {
                vanillaParticle.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                vanillaParticle.gameObject.SetActive(false);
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
            bool server = IsServer();
            for (int i = 0; i < Instances.Count; i++)
            {
                FlamethrowerStreamDriver driver = Instances[i];
                if (driver == null)
                    continue;
                PlayerControllerB holder = driver._shotgun != null ? driver._shotgun.playerHeldBy : null;
                bool heldByClient = holder != null && holder.actualClientId == clientId;
                if (heldByClient || driver._streamAudioHolderId == clientId)
                    driver.StopStreamAudio();
                if (heldByClient || driver._reloadAudioHolderId == clientId)
                    driver.StopReloadAudio();
                if (server && heldByClient)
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
            internal ParticleSystemRenderer Renderer;
            internal MaterialPropertyBlock Properties;
            internal bool HasEmissiveColor;
            internal bool HasEmissionColor;
            internal Color EmissiveColor;
            internal Color EmissionColor;
        }
    }
}
