using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using Y4NGZUpgrades;
using Y4NGZUpgrades.Weapons;

namespace BetterArmory.Effects
{
    /// <summary>
    /// Standalone burning network sync + Forest Giant ignition for Better Armory (BetterArmory#11).
    ///
    /// Uses its own versioned named messages (<c>Y4NGZ_Armory_Burn_v1</c>,
    /// <c>Y4NGZ_Armory_BurnStop_v1</c>, <c>Y4NGZ_Armory_IgniteGiant_v1</c>) so it NEVER collides
    /// with Y4NGZUpgrades' <c>Y4NGZ_Status_BurnStart</c>. When Y4NGZUpgrades IS installed,
    /// <see cref="EnemyStatusEffects"/> delegates regular burning there and only calls
    /// <see cref="HostIgniteForestGiant"/> here so there are never two fire rigs or double DOT.
    /// When Better Armory runs standalone without Y4NGZUpgrades, this drives both visible flames on
    /// every peer and host-authoritative burn-over-time damage.
    /// </summary>
    internal static class StandaloneBurnNet
    {
        private const string BurnStartMessage = "Y4NGZ_Armory_Burn_v1";
        private const string BurnStopMessage = "Y4NGZ_Armory_BurnStop_v1";
        private const string IgniteGiantMessage = "Y4NGZ_Armory_IgniteGiant_v1";

        private static readonly NamedMessageLatch Latch = new NamedMessageLatch();
        private static readonly Dictionary<EnemyAI, StandaloneBurnEffect> ActiveByEnemy =
            new Dictionary<EnemyAI, StandaloneBurnEffect>();

        internal static void RegisterHandlers()
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !Latch.TryArm(messaging, manager.ShutdownInProgress))
                return;

            try
            {
                messaging.RegisterNamedMessageHandler(BurnStartMessage, OnBurnStartMessage);
                messaging.RegisterNamedMessageHandler(BurnStopMessage, OnBurnStopMessage);
                messaging.RegisterNamedMessageHandler(IgniteGiantMessage, OnIgniteGiantMessage);
            }
            catch (Exception e)
            {
                Latch.Disarm();
                Plugin.Log?.LogWarning($"[BetterArmory.Burn] Handler registration failed: {e.Message}");
            }
        }

        internal static void ClearAll()
        {
            StandaloneBurnEffect.ClearAllEffects();
            ActiveByEnemy.Clear();
        }

        internal static void Reset()
        {
            Latch.Disarm();
            ClearAll();
        }

        /// <summary>Host only (standalone BetterArmory): starts or refreshes visible flames and
        /// server-authoritative burn-over-time damage on <paramref name="enemy"/>.</summary>
        internal static void HostApplyBurning(
            EnemyAI enemy,
            PlayerControllerB sourcePlayer,
            float duration,
            int damagePerTick,
            float tickInterval)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (enemy == null || enemy.isEnemyDead || manager == null || !manager.IsServer)
                return;

            RegisterHandlers();
            float clampedDuration = Mathf.Clamp(duration, 0.5f, 30f);
            float clampedInterval = Mathf.Max(0.25f, tickInterval);
            int clampedDamage = Mathf.Max(0, damagePerTick);
            int sourcePlayerId = sourcePlayer != null ? (int)sourcePlayer.playerClientId : -1;

            ApplyLocal(enemy, sourcePlayerId, clampedDuration, clampedDamage, clampedInterval, isServer: true);

            NetworkObject netObj = enemy.NetworkObject;
            if (netObj != null && netObj.IsSpawned)
                BroadcastBurnStart(manager, netObj.NetworkObjectId, clampedDuration);
        }

        /// <summary>Host only: extinguishes a standalone burn on <paramref name="enemy"/> (e.g.
        /// Fire Extinguisher douse) and tells every client to stop its flames.</summary>
        internal static void HostStopBurning(EnemyAI enemy)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (enemy == null || manager == null || !manager.IsServer)
                return;

            if (ActiveByEnemy.TryGetValue(enemy, out StandaloneBurnEffect effect) && effect != null)
                effect.BeginFadeOut();

            NetworkObject netObj = enemy.NetworkObject;
            if (netObj != null && netObj.IsSpawned)
                BroadcastEnemyId(manager, BurnStopMessage, netObj.NetworkObjectId);
        }

        /// <summary>Host only: triggers a Forest Giant's vanilla burning state
        /// (<c>ForestGiantAI.HitFromExplosion</c> -> <c>SwitchToBehaviourState(2)</c> on its owner,
        /// burning it to death over 10 seconds with vanilla's giant fire rig). Broadcast to every
        /// peer so it succeeds even when a client owns the giant's NetworkObject.</summary>
        internal static void HostIgniteForestGiant(ForestGiantAI giant)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (giant == null || giant.isEnemyDead || giant.currentBehaviourStateIndex == 2
                || manager == null || !manager.IsServer)
            {
                return;
            }

            RegisterHandlers();
            ApplyForestGiantIgnition(giant);

            NetworkObject netObj = giant.NetworkObject;
            if (netObj != null && netObj.IsSpawned)
                BroadcastEnemyId(manager, IgniteGiantMessage, netObj.NetworkObjectId);

            Plugin.Log?.LogInfo(
                $"[BetterArmory.Burn] Forest Giant ignited after sustained flame exposure (netId={(netObj != null ? netObj.NetworkObjectId : 0UL)}).");
        }

        internal static void Unregister(EnemyAI enemy, StandaloneBurnEffect effect)
        {
            if (enemy != null && ActiveByEnemy.TryGetValue(enemy, out StandaloneBurnEffect current) && current == effect)
                ActiveByEnemy.Remove(enemy);
        }

        private static void ApplyLocal(
            EnemyAI enemy, int sourcePlayerId, float duration, int damagePerTick, float tickInterval, bool isServer)
        {
            if (enemy == null || enemy.isEnemyDead)
                return;

            if (ActiveByEnemy.TryGetValue(enemy, out StandaloneBurnEffect existing)
                && existing != null && !existing.IsStopping)
            {
                existing.Refresh(enemy, sourcePlayerId, duration, damagePerTick, tickInterval, isServer);
                return;
            }

            GameObject host = new GameObject("Y4NGZ_Armory_BurnEffect");
            StandaloneBurnEffect created = host.AddComponent<StandaloneBurnEffect>();
            ActiveByEnemy[enemy] = created;
            created.Refresh(enemy, sourcePlayerId, duration, damagePerTick, tickInterval, isServer);
        }

        private static void ApplyForestGiantIgnition(ForestGiantAI giant)
        {
            if (giant == null || giant.isEnemyDead || giant.currentBehaviourStateIndex == 2)
                return;

            // Vanilla ForestGiantAI.HitFromExplosion sets timeAtStartOfBurning = realtimeSinceStartup
            // on every peer and calls SwitchToBehaviourState(2) on whichever peer owns the giant,
            // activating burningParticlesContainer + giantBurningAudio and killing it after 10 s.
            giant.HitFromExplosion(0f);
        }

        private static void BroadcastBurnStart(NetworkManager manager, ulong enemyNetworkObjectId, float duration)
        {
            CustomMessagingManager messaging = manager.CustomMessagingManager;
            if (messaging == null)
                return;

            foreach (ulong clientId in manager.ConnectedClientsIds)
            {
                if (clientId == manager.LocalClientId)
                    continue;

                var writer = new FastBufferWriter(sizeof(ulong) + sizeof(float), Allocator.Temp);
                try
                {
                    writer.WriteValueSafe(enemyNetworkObjectId);
                    writer.WriteValueSafe(duration);
                    messaging.SendNamedMessage(
                        BurnStartMessage, clientId, writer, NetworkDelivery.ReliableFragmentedSequenced);
                }
                catch (Exception e)
                {
                    if (LogGate.Every("BetterArmory.Burn.sendStart", 30))
                        Plugin.Log?.LogWarning($"[BetterArmory.Burn] Burn start send failed: {e.Message}");
                }
                finally
                {
                    writer.Dispose();
                }
            }
        }

        private static void BroadcastEnemyId(NetworkManager manager, string messageName, ulong enemyNetworkObjectId)
        {
            CustomMessagingManager messaging = manager.CustomMessagingManager;
            if (messaging == null)
                return;

            foreach (ulong clientId in manager.ConnectedClientsIds)
            {
                if (clientId == manager.LocalClientId)
                    continue;

                var writer = new FastBufferWriter(sizeof(ulong), Allocator.Temp);
                try
                {
                    writer.WriteValueSafe(enemyNetworkObjectId);
                    messaging.SendNamedMessage(
                        messageName, clientId, writer, NetworkDelivery.ReliableFragmentedSequenced);
                }
                catch (Exception e)
                {
                    if (LogGate.Every("BetterArmory.Burn.sendId", 30))
                        Plugin.Log?.LogWarning($"[BetterArmory.Burn] {messageName} send failed: {e.Message}");
                }
                finally
                {
                    writer.Dispose();
                }
            }
        }

        private static void OnBurnStartMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer || senderClientId != NetworkManager.ServerClientId)
                    return;

                reader.ReadValueSafe(out ulong enemyId);
                reader.ReadValueSafe(out float duration);
                if (float.IsNaN(duration) || float.IsInfinity(duration))
                    return;

                EnemyAI enemy = ResolveEnemy(manager, enemyId);
                if (enemy != null)
                    ApplyLocal(enemy, -1, Mathf.Clamp(duration, 0.5f, 30f), 0, 1f, isServer: false);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.Burn.recvStart", 30))
                    Plugin.Log?.LogWarning($"[BetterArmory.Burn] Malformed burn start: {e.Message}");
            }
        }

        private static void OnBurnStopMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer || senderClientId != NetworkManager.ServerClientId)
                    return;

                reader.ReadValueSafe(out ulong enemyId);
                EnemyAI enemy = ResolveEnemy(manager, enemyId);
                if (enemy != null && ActiveByEnemy.TryGetValue(enemy, out StandaloneBurnEffect effect) && effect != null)
                    effect.BeginFadeOut();
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.Burn.recvStop", 30))
                    Plugin.Log?.LogWarning($"[BetterArmory.Burn] Malformed burn stop: {e.Message}");
            }
        }

        private static void OnIgniteGiantMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer || senderClientId != NetworkManager.ServerClientId)
                    return;

                reader.ReadValueSafe(out ulong enemyId);
                ForestGiantAI giant = ResolveEnemy(manager, enemyId) as ForestGiantAI;
                if (giant != null)
                    ApplyForestGiantIgnition(giant);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.Burn.recvGiant", 30))
                    Plugin.Log?.LogWarning($"[BetterArmory.Burn] Malformed giant ignition: {e.Message}");
            }
        }

        private static EnemyAI ResolveEnemy(NetworkManager manager, ulong enemyId)
        {
            if (manager == null || manager.SpawnManager == null)
                return null;
            if (!manager.SpawnManager.SpawnedObjects.TryGetValue(enemyId, out NetworkObject netObj) || netObj == null)
                return null;
            return netObj.GetComponent<EnemyAI>();
        }
    }

    /// <summary>
    /// Standalone burning visual + host-authoritative burn-over-time damage attached to a creature
    /// when Better Armory runs without Y4NGZUpgrades (BetterArmory#11). Clones the vanilla
    /// <c>LingeringFire</c> particle subtree from <c>StartOfRound.Instance.explosionPrefab</c>
    /// (with a procedural fire fallback) and tracks the creature's renderer bounds.
    /// </summary>
    internal sealed class StandaloneBurnEffect : MonoBehaviour
    {
        internal const int BurnHitId = -9411;
        private const float FadeSeconds = 0.8f;

        private static readonly HashSet<StandaloneBurnEffect> LiveEffects = new HashSet<StandaloneBurnEffect>();

        private EnemyAI _enemy;
        private ForestGiantAI _giant;
        private bool _isServer;
        private int _sourcePlayerId = -1;
        private int _damagePerTick;
        private float _tickInterval = 1.5f;
        private float _endTime;
        private float _nextDamageTick;
        private bool _stopping;
        private float _fadeEndTime;
        private bool _visualsBuilt;
        private bool _nativeGiantSuppressed;

        private GameObject _visualRoot;
        private ParticleSystem[] _particles;
        private Light _light;
        private float _lightBaseIntensity;
        private float _lightBaseRange;
        private float _flickerSeed;
        private Renderer[] _bodyRenderers;
        private Vector3 _localBodyCenter = Vector3.up * 0.9f;
        private float _bodyRadius = 0.55f;

        internal bool IsStopping => _stopping;

        private void Awake()
        {
            LiveEffects.Add(this);
        }

        internal static void ClearAllEffects()
        {
            foreach (StandaloneBurnEffect effect in LiveEffects)
            {
                if (effect == null)
                    continue;
                effect.ReleaseLight();
                effect.gameObject.SetActive(false);
                Destroy(effect.gameObject);
            }
            LiveEffects.Clear();
        }

        internal void Refresh(
            EnemyAI enemy, int sourcePlayerId, float duration, int damagePerTick, float tickInterval, bool isServer)
        {
            if (_stopping || enemy == null)
                return;

            _enemy = enemy;
            _giant = enemy as ForestGiantAI;
            _isServer |= isServer;
            if (isServer)
            {
                if (damagePerTick >= _damagePerTick)
                {
                    _damagePerTick = damagePerTick;
                    if (sourcePlayerId >= 0)
                        _sourcePlayerId = sourcePlayerId;
                }
                _tickInterval = Mathf.Max(0.25f, tickInterval);
                if (_nextDamageTick <= 0f)
                    _nextDamageTick = Time.time + _tickInterval;
            }

            _endTime = Mathf.Max(_endTime, Time.time + Mathf.Max(0.5f, duration));
            EnsureVisuals();
        }

        internal void BeginFadeOut()
        {
            if (_stopping)
                return;

            _stopping = true;
            _fadeEndTime = Time.time + FadeSeconds;
            if (_particles != null)
            {
                for (int i = 0; i < _particles.Length; i++)
                {
                    if (_particles[i] != null)
                        _particles[i].Stop(true, ParticleSystemStopBehavior.StopEmitting);
                }
            }
            ReleaseLight();
            Destroy(gameObject, FadeSeconds + 0.05f);
        }

        private void EnsureVisuals()
        {
            if (_visualsBuilt || _enemy == null)
                return;
            _visualsBuilt = true;
            _flickerSeed = UnityEngine.Random.value * 100f;

            MeasureEnemyBody();
            transform.SetParent(_enemy.transform, worldPositionStays: false);
            transform.localPosition = _localBodyCenter;
            transform.localRotation = Quaternion.identity;

            if (IsNativeGiantBurning())
            {
                _nativeGiantSuppressed = true;
                return;
            }

            if (!TryBuildVanillaFireVisual())
                BuildProceduralFireVisual();
        }

        private bool IsNativeGiantBurning()
        {
            return _giant != null
                && _giant.burningParticlesContainer != null
                && _giant.burningParticlesContainer.activeInHierarchy;
        }

        private void MeasureEnemyBody()
        {
            _bodyRenderers = _enemy.GetComponentsInChildren<Renderer>(includeInactive: false);
            bool hasBounds = false;
            Bounds bounds = default;
            if (_bodyRenderers != null)
            {
                for (int i = 0; i < _bodyRenderers.Length; i++)
                {
                    Renderer r = _bodyRenderers[i];
                    if (r == null || r is ParticleSystemRenderer)
                        continue;
                    if (!hasBounds)
                    {
                        bounds = r.bounds;
                        hasBounds = true;
                    }
                    else
                    {
                        bounds.Encapsulate(r.bounds);
                    }
                }
            }

            if (hasBounds)
            {
                _localBodyCenter = _enemy.transform.InverseTransformPoint(bounds.center);
                float maxDim = Mathf.Max(bounds.size.x, Mathf.Max(bounds.size.y * 0.6f, bounds.size.z));
                _bodyRadius = Mathf.Clamp(maxDim * 0.45f, 0.25f, 1.8f);
            }
            else
            {
                _localBodyCenter = Vector3.up * 0.9f;
                _bodyRadius = 0.55f;
            }
        }

        private bool TryBuildVanillaFireVisual()
        {
            GameObject template = FlamethrowerGroundFire.ResolveLingeringFireTemplate();
            if (template == null)
                return false;

            GameObject clone = VanillaCloneStaging.CloneInactive(template, transform, "Y4NGZ_Armory_BurnFlames");
            if (clone == null)
                return false;

            _visualRoot = clone;
            float scale = Mathf.Clamp(_bodyRadius / 1.15f, 0.35f, 1.35f);
            clone.transform.localPosition = Vector3.zero;
            clone.transform.localRotation = Quaternion.identity;
            clone.transform.localScale = Vector3.one * scale;

            // Strip any AudioSource inherited from the template so burning does not stack loud audio.
            AudioSource[] sources = clone.GetComponentsInChildren<AudioSource>(true);
            for (int i = 0; i < sources.Length; i++)
            {
                if (sources[i] == null) continue;
                sources[i].Stop();
                sources[i].enabled = false;
            }

            _particles = clone.GetComponentsInChildren<ParticleSystem>(true);
            for (int i = 0; i < _particles.Length; i++)
            {
                ParticleSystem ps = _particles[i];
                if (ps == null) continue;
                ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                ParticleSystem.MainModule main = ps.main;
                main.scalingMode = ParticleSystemScalingMode.Hierarchy;
                main.loop = true;
                main.prewarm = true;
                main.startDelay = 0f;
                main.stopAction = ParticleSystemStopAction.None;
                main.startLifetime = Mathf.Clamp(main.startLifetime.constantMax, 0.5f, 1.25f);

                ParticleSystem.EmissionModule emission = ps.emission;
                emission.SetBursts(Array.Empty<ParticleSystem.Burst>());
                emission.rateOverTime = Mathf.Max(emission.rateOverTime.constant, 14f);

                ParticleSystem.ShapeModule shape = ps.shape;
                shape.radius = Mathf.Clamp(_bodyRadius * 0.75f, 0.2f, 1.1f);
                shape.randomPositionAmount = 0f;
            }

            ConfigureLight(clone);
            clone.SetActive(true);
            return true;
        }

        private void BuildProceduralFireVisual()
        {
            GameObject root = new GameObject("Y4NGZ_Armory_BurnProcedural");
            root.transform.SetParent(transform, worldPositionStays: false);
            root.transform.localPosition = Vector3.zero;
            root.transform.localRotation = Quaternion.Euler(-90f, 0f, 0f);
            _visualRoot = root;

            ParticleSystem ps = root.AddComponent<ParticleSystem>();
            ParticleSystem.MainModule main = ps.main;
            main.loop = true;
            main.startLifetime = new ParticleSystem.MinMaxCurve(0.45f, 0.9f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(0.4f, 1.4f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.25f, 0.55f);
            main.startColor = new ParticleSystem.MinMaxGradient(
                new Color(1f, 0.55f, 0.1f, 0.95f),
                new Color(1f, 0.22f, 0.04f, 0.9f));
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.maxParticles = 64;

            ParticleSystem.EmissionModule emission = ps.emission;
            emission.rateOverTime = 24f;

            ParticleSystem.ShapeModule shape = ps.shape;
            shape.shapeType = ParticleSystemShapeType.Sphere;
            shape.radius = _bodyRadius * 0.65f;

            ParticleSystemRenderer renderer = root.GetComponent<ParticleSystemRenderer>();
            if (renderer != null)
            {
                Shader shader = Shader.Find("HDRP/Unlit") ?? Shader.Find("Sprites/Default");
                if (shader != null)
                {
                    Material mat = new Material(shader);
                    if (mat.HasProperty("_UnlitColor"))
                        mat.SetColor("_UnlitColor", new Color(1f, 0.45f, 0.08f, 1f));
                    else if (mat.HasProperty("_Color"))
                        mat.SetColor("_Color", new Color(1f, 0.45f, 0.08f, 1f));
                    renderer.sharedMaterial = mat;
                }
            }

            _particles = new[] { ps };
            ConfigureLight(root);
        }

        private void ConfigureLight(GameObject container)
        {
            Light[] existing = container.GetComponentsInChildren<Light>(true);
            for (int i = 0; i < existing.Length; i++)
            {
                if (existing[i] == null) continue;
                if (_light == null)
                {
                    _light = existing[i];
                }
                else
                {
                    existing[i].enabled = false;
                }
            }

            if (_light == null)
            {
                GameObject lightGo = new GameObject("Y4NGZ_Armory_BurnLight");
                lightGo.transform.SetParent(container.transform, worldPositionStays: false);
                lightGo.transform.localPosition = Vector3.up * 0.2f;
                _light = lightGo.AddComponent<Light>();
                _light.type = LightType.Point;
                _light.color = new Color(1f, 0.42f, 0.12f);
                _light.range = 6f;
                _light.intensity = 4.5f;
                _light.bounceIntensity = 0.25f;
            }

            _light.shadows = LightShadows.None;
            _lightBaseRange = Mathf.Clamp(_light.range, 4f, 8f);
            _lightBaseIntensity = Mathf.Max(_light.intensity, 4.0f);
            _light.range = _lightBaseRange;
            _light.intensity = _lightBaseIntensity;
            UpgradesBridge.RegisterFireLight(_light);
        }

        private void Update()
        {
            UpgradesBridge.TickFireLightBudget();

            if (_stopping)
            {
                UpdateFade();
                return;
            }

            if (_enemy == null || _enemy.isEnemyDead || Time.time >= _endTime)
            {
                BeginFadeOut();
                return;
            }

            if (!_nativeGiantSuppressed && IsNativeGiantBurning())
            {
                // Giant entered vanilla state-2 burning; silence our smaller rig so vanilla fire owns it.
                _nativeGiantSuppressed = true;
                if (_visualRoot != null)
                    _visualRoot.SetActive(false);
                ReleaseLight();
            }

            if (_isServer)
            {
                if (ExtinguisherDouse.IsEnemyDoused(_enemy))
                {
                    StandaloneBurnNet.HostStopBurning(_enemy);
                    return;
                }

                if (_damagePerTick > 0 && Time.time >= _nextDamageTick)
                {
                    _nextDamageTick = Time.time + _tickInterval;
                    ApplyBurnDamageTick();
                }
            }

            if (_light != null && !_nativeGiantSuppressed && _light.enabled)
            {
                float flicker = 0.85f + 0.3f * Mathf.PerlinNoise(_flickerSeed, Time.time * 9f);
                _light.intensity = _lightBaseIntensity * flicker;
            }
        }

        private void ApplyBurnDamageTick()
        {
            if (_enemy == null || _enemy.isEnemyDead)
                return;

            try
            {
                PlayerControllerB source = ResolveSourcePlayer();
                _enemy.HitEnemy(_damagePerTick, source, false, BurnHitId);
                int skipLocalPlayerId = GameNetworkManager.Instance?.localPlayerController != null
                    ? (int)GameNetworkManager.Instance.localPlayerController.playerClientId
                    : -1;
                _enemy.HitEnemyClientRpc(_damagePerTick, skipLocalPlayerId, false, BurnHitId);
                HitConfirmNet.ServerConfirm(source, HitConfirmKind.Fire, _damagePerTick);

                if (Plugin.FlameDamageDebugLogging != null && Plugin.FlameDamageDebugLogging.Value)
                {
                    Plugin.Log?.LogMessage(
                        "[Flamethrower] burn DOT hit " +
                        (_enemy.enemyType != null ? _enemy.enemyType.enemyName : _enemy.name) +
                        " for " + _damagePerTick + " (hp now " + _enemy.enemyHP + ") at t=" +
                        Time.time.ToString("F2") + "s");
                }
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.Burn.tickDamage", 30))
                    Plugin.Log?.LogWarning($"[BetterArmory.Burn] Burn DOT tick failed safely: {e.Message}");
            }
        }

        private PlayerControllerB ResolveSourcePlayer()
        {
            if (_sourcePlayerId < 0 || StartOfRound.Instance == null || StartOfRound.Instance.allPlayerScripts == null)
                return null;
            if (_sourcePlayerId >= StartOfRound.Instance.allPlayerScripts.Length)
                return null;
            return StartOfRound.Instance.allPlayerScripts[_sourcePlayerId];
        }

        private void UpdateFade()
        {
            if (_light == null)
                return;
            float remaining = Mathf.Clamp01((_fadeEndTime - Time.time) / FadeSeconds);
            _light.intensity = _lightBaseIntensity * remaining;
            _light.range = _lightBaseRange * remaining;
            if (remaining <= 0f)
                _light.enabled = false;
        }

        private void ReleaseLight()
        {
            if (_light != null)
            {
                UpgradesBridge.UnregisterFireLight(_light);
                _light.enabled = false;
            }
        }

        private void OnDestroy()
        {
            ReleaseLight();
            LiveEffects.Remove(this);
            StandaloneBurnNet.Unregister(_enemy, this);
        }
    }
}
