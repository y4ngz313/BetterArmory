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
        internal const float MaxRange = 8f;
        internal const float MuzzleRadius = 0.2f;
        internal const float EndRadius = 0.9f;
        internal const float FuelPerSecond = 10f;
        internal const int FuelAmmoCompatibilityId = -1;

        /// <summary>
        /// Enemy damage is a RATE, not a tick pair (#401). One config key, "Enemy Damage Per
        /// Second" (default 0.5), becomes a per-creature interval through
        /// <see cref="SetDamagePerSecond"/>: at 0.5 a creature takes 1 vanilla force every 2 s. The
        /// stream and ground fire share ONE limiter (<see cref="TouchEnemy"/>), so a creature
        /// standing in both takes the configured rate and not their sum, and the burn the flame
        /// thrower sets is COSMETIC (0 per tick) so it cannot open a second channel either.
        ///
        /// History: 2 direct + 1 burn = 3 per second (interval 0.5), then 1 + 1 = ~2 per second
        /// (#286, interval 1.0) — which, once the collider-aware volume (#398) actually hit what the
        /// flame touched, Lawson's 2026-09-05 verdict called a one-shot on everything. Config-driven
        /// since 2026-08-22: <c>ArmoryContentConfig</c> applies the rate during Awake, before any
        /// driver exists, which is why these are mutable statics rather than consts.
        /// </summary>
        internal const float DefaultDamagePerSecond = 0.5f;
        internal const float MinDamageInterval = 0.1f;
        internal const float MaxDamageInterval = 10f;

        /// <summary>
        /// How often the cone is swept for creatures. NOT the damage cadence: a creature entering the
        /// flame is hit within a quarter second, and <see cref="TouchEnemy"/> then holds it to
        /// <see cref="DamageInterval"/>.
        /// </summary>
        internal const float DamageScanInterval = 0.25f;

        /// <summary>The cosmetic burn lasts 3 s; refreshing once a second keeps a creature alight.</summary>
        private const float BurnDurationSeconds = 3f;
        private const float BurnRefreshInterval = 1f;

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

        internal const float AimSendInterval = 0.1f;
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
        // The handlers are bound to a CustomMessagingManager, not to the NetworkManager (#390).
        // Netcode's NetworkManager survives a leave-and-rejoin as the same object, but
        // Initialize() builds a NEW CustomMessagingManager on every StartHost/StartClient, so a
        // guard on the manager alone leaves every Use/Aim/Reload/State/GroundFire handler hanging
        // off the dead messaging object: the fire animation still plays locally and nothing else
        // happens. Reported in the wild as the unofficial Thunderstore patch
        // Lanzallamas/FlamethrowerReconnectFix, whose diagnosis matched this source.
        private static CustomMessagingManager _registeredMessaging;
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
        private static readonly int EmissiveColorId = Shader.PropertyToID("_EmissiveColor");
        private static readonly int EmissionColorId = Shader.PropertyToID("_EmissionColor");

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
            // A normal release detaches the cosmetic tail from the lowering weapon.
            if (_streamObject != null)
                Destroy(_streamObject);
        }

        private void OnDisable()
        {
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
            CrosshairSignals.SetContinuousStream(firing);
            _shotgun.isBeingUsed = firing;
            ResolveAim(probeFirstPerson: true, out Vector3 origin, out Vector3 direction);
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

        private void ResetLocalInput()
        {
            if (_localTriggerHeld)
                CrosshairSignals.SetContinuousStream(false);
            _localTriggerHeld = false;
            _localReloading = false;
        }

        internal void ForceLocalStop()
        {
            SetLocalUse(false);
            ResetLocalInput();
            if (_shotgun != null)
                _shotgun.isReloading = false;
            ApplyReplicatedState(false, false, _shotgun != null ? _shotgun.shellsLoaded : 0, 0);
            StopEffects();
        }

        internal static void RegisterNetworkHandlers()
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || messaging == _registeredMessaging)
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
                bool rebound = _registeredMessaging != null;
                _registeredMessaging = messaging;
                Plugin.Log?.LogInfo(rebound
                    ? "[Flamethrower] re-registered stream network handlers on a new session's messaging manager."
                    : "[Flamethrower] registered stream network handlers.");
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogWarning("[Flamethrower] network handler registration failed: " + exception.Message);
            }
        }

        /// <summary>
        /// Forget the messaging manager the handlers were bound to. Called from the
        /// GameNetworkManager.Disconnect postfix, the same seam Y4NGZWeaponNet.Reset uses, so the
        /// next session's Awake/Update re-registers against whatever Netcode builds next. The
        /// identity guard above would catch a replaced messaging manager on its own; the reset
        /// makes the rebind explicit and keeps a reused instance from being mistaken for a bound one.
        /// </summary>
        internal static void ResetNetworkHandlers()
        {
            _registeredMessaging = null;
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

        /// <summary>Reused across sweeps so the 4 Hz cone pass allocates nothing.</summary>
        private static readonly HashSet<EnemyAI> SeenEnemies = new HashSet<EnemyAI>();

        private struct EnemyTouch
        {
            public float LastDamage;
            public float LastBurn;
        }

        /// <summary>Per-creature limiter state shared by the stream and ground fire (#401).</summary>
        private static readonly Dictionary<EnemyAI, EnemyTouch> Touched = new Dictionary<EnemyAI, EnemyTouch>();
        private static readonly List<EnemyAI> PruneScratch = new List<EnemyAI>();
        private const int PruneThreshold = 32;

        /// <summary>
        /// THE ONE DAMAGE CHANNEL for everything the flame thrower does to a creature (#401). The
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

            if (!known || now - touch.LastBurn >= BurnRefreshInterval)
            {
                touch.LastBurn = now;
                EnemyStatusEffects.ApplyBurning(enemy, sourcePlayer, BurnDurationSeconds, 0, 1f);
            }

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

        /// <summary>Overlap scratch for the collider pass; sized for a crowded corridor, never grown.</summary>
        private static readonly Collider[] ConeColliders = new Collider[64];
        private static int _enemiesLayerMask;

        /// <summary>
        /// Two passes (#398). The first asks physics for every hit collider on the Enemies layer
        /// inside the cone's bounding capsule and tests the point of each collider nearest the cone
        /// axis, so a creature whose body is visibly in the flame takes damage whatever its height or
        /// where the muzzle sits relative to the camera axis. The second is the original one-point
        /// test over the live enemy list, kept only for a creature with no layer collider; it never
        /// takes away a hit the first pass made.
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
                _enemiesLayerMask = LayerMask.GetMask("Enemies");
                if (_enemiesLayerMask == 0)
                    _enemiesLayerMask = 1 << 19;
            }

            Vector3 axisEnd = _serverOrigin + _serverDirection * MaxRange;
            int count = Physics.OverlapCapsuleNonAlloc(
                _serverOrigin, axisEnd, EndRadius, ConeColliders, _enemiesLayerMask, QueryTriggerInteraction.Collide);
            for (int i = 0; i < count; i++)
            {
                Collider collider = ConeColliders[i];
                ConeColliders[i] = null;
                if (collider == null)
                    continue;

                EnemyAI enemy = ResolveEnemyFromCollider(collider);
                if (enemy == null || enemy.isEnemyDead || SeenEnemies.Contains(enemy))
                    continue;

                // Nearest point of this collider to the cone axis, at the axis depth of its centre.
                float centreAlong = Mathf.Clamp(
                    Vector3.Dot(collider.bounds.center - _serverOrigin, _serverDirection), 0f, MaxRange);
                Vector3 point = ClosestPointOnCollider(collider, _serverOrigin + _serverDirection * centreAlong);
                if (!IsPointInsideCone(point) || IsWorldOccluded(_serverOrigin, point, enemy))
                    continue;

                SeenEnemies.Add(enemy);
                ApplyStreamHit(enemy, sourcePlayer);
            }
        }

        private void DamageEnemyIfExposed(EnemyAI enemy, PlayerControllerB sourcePlayer)
        {
            if (enemy == null || enemy.isEnemyDead || !SeenEnemies.Add(enemy))
                return;

            Vector3 point = ResolveEnemyPoint(enemy);
            if (!IsPointInsideCone(point) || IsWorldOccluded(_serverOrigin, point, enemy))
                return;

            ApplyStreamHit(enemy, sourcePlayer);
        }

        private void ApplyStreamHit(EnemyAI enemy, PlayerControllerB sourcePlayer)
        {
            TouchEnemy(enemy, sourcePlayer, "stream");
        }

        private bool IsPointInsideCone(Vector3 point)
        {
            Vector3 delta = point - _serverOrigin;
            float along = Vector3.Dot(delta, _serverDirection);
            if (along < 0f || along > MaxRange)
                return false;
            float radius = Mathf.Lerp(MuzzleRadius, EndRadius, along / MaxRange);
            Vector3 lateral = delta - _serverDirection * along;
            return lateral.sqrMagnitude <= radius * radius;
        }

        private static EnemyAI ResolveEnemyFromCollider(Collider collider)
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
        private static Vector3 ClosestPointOnCollider(Collider collider, Vector3 point)
        {
            if (collider is MeshCollider mesh && !mesh.convex)
                return collider.bounds.ClosestPoint(point);
            return collider.ClosestPoint(point);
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

            if (_streamAudio == null)
            {
                _streamAudio = gameObject.AddComponent<AudioSource>();
                _streamAudio.loop = true;
                _streamAudio.playOnAwake = false;
                _streamAudio.spatialBlend = 1f;
                _streamAudio.minDistance = 1f;
                _streamAudio.maxDistance = 25f;
                _streamAudio.rolloffMode = AudioRolloffMode.Linear;
                // The vanilla shotgun's mixer group, like every other gun source (#473).
                WeaponSoundRegistry.ApplyFoleyBusGroup(_streamAudio);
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
                    HasEmissiveColor = material != null && material.HasProperty(EmissiveColorId),
                    HasEmissionColor = material != null && material.HasProperty(EmissionColorId),
                    EmissiveColor = material != null && material.HasProperty(EmissiveColorId)
                        ? material.GetColor(EmissiveColorId) : Color.black,
                    EmissionColor = material != null && material.HasProperty(EmissionColorId)
                        ? material.GetColor(EmissionColorId) : Color.black
                };
                _streamTailSeconds = Mathf.Max(_streamTailSeconds, main.startLifetime.constantMax);
            }
            _streamTailSeconds = Mathf.Min(_streamTailSeconds, StreamTailCapSeconds);
        }

        private void CreateStreamLight()
        {
            if (_streamObject == null)
                return;
            if (Plugin.FlameStreamLightEnabled != null && !Plugin.FlameStreamLightEnabled.Value)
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

            _streamEnvelope.Tick(Time.deltaTime, Plugin.FlameStreamAttackSeconds?.Value ??
                FlamethrowerStreamEnvelope.DefaultAttackSeconds);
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
            float brightness = FlamethrowerStreamEnvelope.Bounded(
                Plugin.FlameStreamBrightness?.Value ?? FlamethrowerStreamEnvelope.DefaultFlameBrightness,
                FlamethrowerStreamEnvelope.DefaultFlameBrightness, 0f, 4f) * intensity;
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
                            stream.Properties.SetColor(EmissiveColorId, stream.EmissiveColor * brightness);
                        if (stream.HasEmissionColor)
                            stream.Properties.SetColor(EmissionColorId, stream.EmissionColor * brightness);
                        stream.Renderer.SetPropertyBlock(stream.Properties);
                    }
                }
            }

            if (_streamLight != null)
            {
                _streamLight.enabled = intensity > 0f && Plugin.FlameStreamLightEnabled?.Value != false;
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
            if (!_streamEnvelope.Release(Plugin.FlameStreamReleaseSeconds?.Value ??
                    FlamethrowerStreamEnvelope.DefaultReleaseSeconds, _streamTailSeconds))
                return;
            if (_streamObject != null)
                _streamObject.transform.SetParent(null, true);
        }

        private static float ResolveVisibleLightLumens()
        {
            float configured = Plugin.FlameStreamLightLumens != null
                ? Plugin.FlameStreamLightLumens.Value
                : FlamethrowerStreamEnvelope.DefaultLightLumens;
            return FlamethrowerStreamEnvelope.Bounded(configured,
                FlamethrowerStreamEnvelope.DefaultLightLumens, 0f, 20000f);
        }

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
            if (!IsServer())
                return;
            foreach (FlamethrowerStreamDriver driver in Instances.ToArray())
            {
                if (driver != null && driver._shotgun?.playerHeldBy != null &&
                    driver._shotgun.playerHeldBy.actualClientId == clientId)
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
