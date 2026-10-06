using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using BetterArmory;
using BetterArmory.Effects;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// One patch of lingering ground fire: a clone of the vanilla explosion's LingeringFire child,
    /// scaled to the patch radius, with its light on the shared fire-light budget. The visual runs on
    /// every client; only the server applies burning to whatever walks through it.
    /// </summary>
    internal sealed class FlamethrowerGroundFirePatch : MonoBehaviour
    {
        /// <summary>Radius the vanilla LingeringFire is authored to fill, used to fit the clone.</summary>
        private const float AuthoredRadius = 2.5f;
        /// <summary>
        /// How often the patch is swept for creatures. Damage itself is rate-limited per creature by
        /// <see cref="FlamethrowerStreamDriver.TouchEnemy"/>, shared with the stream (#401).
        /// </summary>
        private const float SweepInterval = 0.25f;
        private const float FadeSeconds = 1f;
        private const float VerticalReach = 2.5f;
        private const float MinScale = 0.15f;
        private const float MaxScale = 2f;

        private GameObject _visual;
        private RigLight[] _lights;
        private float _radius;
        private float _endTime;
        private float _nextBurnTime;
        private int _sourcePlayerId = -1;
        private bool _extinguishing;
        private float _fadeEndTime;

        internal Vector3 Position => transform.position;
        internal float Radius => _radius;

        internal void Initialize(GameObject template, float radius, float duration, PlayerControllerB sourcePlayer)
        {
            _radius = Mathf.Max(0.2f, radius);
            _endTime = Time.time + Mathf.Max(0.5f, duration);
            _nextBurnTime = Time.time + 0.25f;
            _sourcePlayerId = sourcePlayer != null ? (int)sourcePlayer.playerClientId : -1;

            _visual = VanillaCloneStaging.CloneInactive(template, transform, "Y4NGZ_LingeringFire");
            if (_visual == null)
                return;

            float scale = Mathf.Clamp(_radius / AuthoredRadius, MinScale, MaxScale);
            _visual.transform.localScale = Vector3.one * scale;

            // Hierarchy scaling makes the one localScale above drive particle size, speed and shape
            // together; the default Local mode would leave explosion-sized flames on a small patch.
            ParticleSystem[] particles = _visual.GetComponentsInChildren<ParticleSystem>(true);
            for (int i = 0; i < particles.Length; i++)
            {
                if (particles[i] == null) continue;
                ParticleSystem.MainModule main = particles[i].main;
                main.scalingMode = ParticleSystemScalingMode.Hierarchy;
            }

            CacheLights(scale);
            _visual.SetActive(true);
        }

        /// <summary>Starts the fade-out. The patch destroys itself once the tail has run.</summary>
        internal void Extinguish()
        {
            if (_extinguishing)
                return;
            _extinguishing = true;
            _fadeEndTime = Time.time + FadeSeconds;

            if (_visual != null)
            {
                ParticleSystem[] particles = _visual.GetComponentsInChildren<ParticleSystem>(true);
                for (int i = 0; i < particles.Length; i++)
                {
                    if (particles[i] != null)
                        particles[i].Stop(true, ParticleSystemStopBehavior.StopEmitting);
                }
            }

            ReleaseLights();
            FlamethrowerGroundFire.Forget(this);
            Destroy(gameObject, FadeSeconds);
        }

        private void CacheLights(float scale)
        {
            List<Light> found = new List<Light>(_visual.GetComponentsInChildren<Light>(true));
            if (found.Count == 0)
            {
                // The acceptance wants the patch to cast light even if the vanilla subtree ships
                // without one, so build a stand-in matching the burning-enemy light.
                GameObject lightObject = new GameObject("Y4NGZ_GroundFire_Light");
                lightObject.transform.SetParent(_visual.transform, worldPositionStays: false);
                lightObject.transform.localPosition = Vector3.up * 0.4f;
                Light created = lightObject.AddComponent<Light>();
                created.type = LightType.Point;
                created.color = new Color(1f, 0.42f, 0.12f);
                created.range = Mathf.Max(3f, _radius * 4f);
                created.intensity = 4.5f;
                created.bounceIntensity = 0.28f;
                found.Add(created);
            }

            _lights = new RigLight[found.Count];
            for (int i = 0; i < found.Count; i++)
            {
                Light light = found[i];
                if (light == null) continue;

                light.shadows = LightShadows.None;
                light.range = Mathf.Max(3f, light.range * scale);
                _lights[i].Light = light;
                _lights[i].BaseRange = light.range;
                _lights[i].BaseIntensity = light.intensity;
                UpgradesBridge.RegisterFireLight(light);
            }
        }

        private void Update()
        {
            UpgradesBridge.TickFireLightBudget();

            if (_extinguishing)
            {
                AdvanceFade();
                return;
            }

            if (Time.time >= _endTime)
            {
                Extinguish();
                return;
            }

            if (IsServer() && Time.time >= _nextBurnTime)
            {
                _nextBurnTime = Time.time + SweepInterval;
                BurnEnemiesInside();
            }
        }

        /// <summary>
        /// Server-only. Every creature standing in the patch is handed to the flame thrower's one
        /// damage channel each sweep; the limiter there decides whether this sweep lands a hit and
        /// keeps the cosmetic burn topped up, so ground fire never stacks on the stream (#401).
        /// </summary>
        private void BurnEnemiesInside()
        {
            List<EnemyAI> spawned = RoundManager.Instance != null ? RoundManager.Instance.SpawnedEnemies : null;
            if (spawned == null)
                return;

            PlayerControllerB source = ResolveSourcePlayer();
            Vector3 center = transform.position;
            float radiusSqr = _radius * _radius;

            for (int i = 0; i < spawned.Count; i++)
            {
                EnemyAI enemy = spawned[i];
                if (enemy == null || enemy.isEnemyDead)
                    continue;

                Vector3 point = enemy.transform.position;
                // Flat distance plus a height gate: a patch on the floor should catch anything
                // standing in it whatever its height, but not something on the deck above.
                float dx = point.x - center.x;
                float dz = point.z - center.z;
                if (dx * dx + dz * dz > radiusSqr)
                    continue;
                if (Mathf.Abs(point.y - center.y) > VerticalReach)
                    continue;

                FlamethrowerStreamDriver.TouchEnemy(enemy, source, "ground fire");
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

        private void AdvanceFade()
        {
            float remaining = Mathf.Clamp01((_fadeEndTime - Time.time) / FadeSeconds);
            if (_lights == null)
                return;

            for (int i = 0; i < _lights.Length; i++)
            {
                Light light = _lights[i].Light;
                if (light == null) continue;
                light.range = _lights[i].BaseRange * remaining;
                light.intensity = _lights[i].BaseIntensity * remaining;
                if (remaining <= 0f)
                    light.enabled = false;
            }
        }

        private void ReleaseLights()
        {
            if (_lights == null)
                return;
            for (int i = 0; i < _lights.Length; i++)
                UpgradesBridge.UnregisterFireLight(_lights[i].Light);
        }

        private void OnDestroy()
        {
            // Covers the round-end path, where mapPropsContainer takes the patch down without ever
            // running Extinguish.
            ReleaseLights();
            FlamethrowerGroundFire.Forget(this);
        }

        private static bool IsServer()
        {
            return NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer;
        }

        private struct RigLight
        {
            internal Light Light;
            internal float BaseRange;
            internal float BaseIntensity;
        }
    }
}
