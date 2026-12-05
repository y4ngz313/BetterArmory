using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using BetterArmory;
using BetterArmory.Effects;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Which look a ground-fire patch builds.</summary>
    internal enum GroundFireVisual
    {
        /// <summary>The flamethrower's patch: the vanilla LingeringFire clone fitted to the radius.</summary>
        FlamethrowerVanilla,
        /// <summary>The molotov's only pool: vanilla fire sustained across the damage lifetime.</summary>
        MolotovSustainedVanilla,
    }

    /// <summary>
    /// One patch of lingering ground fire: a clone of the vanilla explosion's LingeringFire child
    /// fitted to the patch radius, with its light on the shared fire-light budget.
    /// The visual runs on every client; only the server applies burning to
    /// whatever walks through it.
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
        private const float FlamethrowerFadeSeconds = 1f;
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
        private bool _molotov;
        private ParticleSystem[] _particles;
        private float[] _emissionRates;
        private float FadeSeconds => _molotov ? MolotovRules.PoolFadeSeconds : FlamethrowerFadeSeconds;

        private AudioSource _poolAudio;
        private bool _poolLoopStarted;
        private bool _poolAudioSuppressed;
        private float _poolAudioEndTime;

        internal Vector3 Position => transform.position;
        internal float Radius => _radius;

        internal void Initialize(
            GameObject template, GroundFireVisual visual, float radius, float duration, PlayerControllerB sourcePlayer)
        {
            _radius = Mathf.Max(0.2f, radius);
            _endTime = Time.time + Mathf.Max(0.5f, duration);
            _nextBurnTime = Time.time + 0.25f;
            _sourcePlayerId = sourcePlayer != null ? (int)sourcePlayer.playerClientId : -1;

            _molotov = visual == GroundFireVisual.MolotovSustainedVanilla;
            _visual = VanillaCloneStaging.CloneInactive(template, transform, "Y4NGZ_LingeringFire");
            if (_visual == null)
                return;

            // Molotov changes the emitter itself, not the vanilla sprite size or speed by hierarchy scale.
            float scale = _molotov ? 1f : Mathf.Clamp(_radius / AuthoredRadius, MinScale, MaxScale);
            _visual.transform.localScale = Vector3.one * scale;
            _particles = _visual.GetComponentsInChildren<ParticleSystem>(true);
            if (_molotov)
                _emissionRates = new float[_particles.Length];
            for (int i = 0; i < _particles.Length; i++)
            {
                if (_particles[i] == null) continue;
                ParticleSystem.MainModule main = _particles[i].main;
                main.scalingMode = ParticleSystemScalingMode.Hierarchy;
                if (_molotov)
                    _emissionRates[i] = ApplySustainedProfile(_particles[i], _radius);
            }

            if (_molotov)
                CreatePoolAudio();

            CacheLights(scale);
            _visual.SetActive(true);
            if (_molotov)
                TryStartPoolLoop();
        }

        /// <summary>
        /// Molotov only: turns the vanilla one-shot burst into a steady fire for the pool's whole
        /// life (values and the vanilla measurement: <see cref="MolotovRules.SustainedFire"/>). Runs
        /// on the still-inactive clone, because <c>main.duration</c> can only be set while stopped.
        /// </summary>
        private static float ApplySustainedProfile(ParticleSystem system, float radius)
        {
            system.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            ParticleSystem.MainModule main = system.main;
            main.loop = true;
            main.duration = MolotovRules.SustainedFire.LoopSeconds;
            main.prewarm = true;
            main.startDelay = 0f;
            main.stopAction = ParticleSystemStopAction.None;
            main.startLifetime = MolotovRules.SustainedFire.StartLifetimeSeconds;
            main.startSpeed = MolotovRules.SustainedFire.StartSpeed;
            main.gravityModifier = MolotovRules.SustainedFire.GravityModifier;

            ParticleSystem.EmissionModule emission = system.emission;
            int capacity = 0;
            for (int i = 0; i < emission.burstCount; i++)
            {
                // Both measured sources use a constant count, not a 5-to-15 random range.
                capacity += MolotovRules.SustainedFire.ScaleBurstCount(
                    (int)emission.GetBurst(i).count.constant, radius);
            }
            // Stagger the area-scaled burst budget: synchronized bursts all shrink to zero together.
            // Prewarm fills the first generation before the clone becomes visible.
            emission.SetBursts(System.Array.Empty<ParticleSystem.Burst>());
            main.maxParticles = Mathf.Max(main.maxParticles, capacity * 2);
            float rate = capacity / MolotovRules.SustainedFire.StartLifetimeSeconds;
            emission.rateOverTime = rate;

            ParticleSystem.ShapeModule shape = system.shape;
            shape.radius = radius;
            shape.randomPositionAmount = 0f; // Vanilla's 1.28 m scatter would spill outside the emitter.
            shape.rotation = new Vector3(MolotovRules.SustainedFire.ShapeRotationX, 0f, 0f);
            return rate;
        }

        /// <summary>Forced fade, including cap eviction: never starts an ending cue.</summary>
        internal void Extinguish()
        {
            _poolAudioSuppressed = true;
            StopPoolAudio();
            BeginFade();
        }

        /// <summary>Round cleanup also silences a natural ending that is already playing.</summary>
        internal void DestroySilently()
        {
            _poolAudioSuppressed = true;
            StopPoolAudio();
            UnityEngine.Object.Destroy(gameObject);
        }

        private void BeginFade()
        {
            if (_extinguishing)
                return;
            _extinguishing = true;
            _fadeEndTime = Time.time + FadeSeconds;

            if (!_molotov && _particles != null)
            {
                for (int i = 0; i < _particles.Length; i++)
                {
                    if (_particles[i] != null)
                        _particles[i].Stop(true, ParticleSystemStopBehavior.StopEmitting);
                }
            }

            ReleaseLights();
            FlamethrowerGroundFire.Forget(this);
            AdvanceFade();
            if (_molotov)
            {
                // The audio remains owned by this patch after its unchanged visual fade. Keeping
                // the root under mapPropsContainer also keeps forced scene teardown authoritative.
                if (_visual != null)
                    UnityEngine.Object.Destroy(_visual, FadeSeconds);
            }
            else
            {
                UnityEngine.Object.Destroy(gameObject, FadeSeconds);
            }
        }

        private void CreatePoolAudio()
        {
            // A replacement vanilla subtree may include sound; never layer it over the owned loop.
            AudioSource[] inherited = _visual.GetComponentsInChildren<AudioSource>(true);
            for (int i = 0; i < inherited.Length; i++)
            {
                inherited[i].Stop();
                inherited[i].playOnAwake = false;
                inherited[i].enabled = false;
            }

            // Same attenuation and mixer as the existing flamethrower fire source, with no gain
            // override. LingeringFire itself has no AudioSource in the vanilla explosion prefab.
            _poolAudio = gameObject.AddComponent<AudioSource>();
            _poolAudio.playOnAwake = false;
            _poolAudio.loop = true;
            _poolAudio.spatialBlend = 1f;
            _poolAudio.minDistance = 1f;
            _poolAudio.maxDistance = 25f;
            _poolAudio.rolloffMode = AudioRolloffMode.Linear;
            WeaponSoundRegistry.ApplyFoleyBusGroup(_poolAudio);
        }

        private void TryStartPoolLoop()
        {
            if (_poolAudio == null || _poolLoopStarted || _poolAudioSuppressed)
                return;
            AudioClip clip = FireAudioAssets.Get("fire_pool_loop");
            if (clip == null)
                return;
            _poolAudio.clip = clip;
            _poolAudio.loop = true;
            _poolAudio.Play();
            _poolLoopStarted = true;
        }

        private void PlayPoolDieout()
        {
            StopPoolAudio();
            if (_poolAudio == null || _poolAudioSuppressed)
                return;
            AudioClip clip = FireAudioAssets.Get("fire_pool_dieout");
            if (clip == null)
                return;
            _poolAudio.clip = clip;
            _poolAudio.loop = false;
            _poolAudio.Play();
            // Audio runs in real time; a faster game clock must not truncate the selected 3 s cue.
            _poolAudioEndTime = Time.unscaledTime + clip.length + 0.25f;
        }

        private void StopPoolAudio()
        {
            _poolAudioEndTime = 0f;
            _poolLoopStarted = false;
            if (_poolAudio == null)
                return;
            _poolAudio.Stop();
            _poolAudio.clip = null;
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
                if (_molotov && Time.time >= _fadeEndTime && Time.unscaledTime >= _poolAudioEndTime)
                    UnityEngine.Object.Destroy(gameObject);
                return;
            }

            if (Time.time >= _endTime)
            {
                if (_molotov)
                    PlayPoolDieout();
                BeginFade();
                return;
            }

            if (_molotov)
                TryStartPoolLoop();

            if (IsServer() && Time.time >= _nextBurnTime)
            {
                _nextBurnTime = Time.time + SweepInterval;
                BurnEnemiesInside();
            }
        }

        /// <summary>
        /// Server-only. Every creature standing in the patch is handed to the flamethrower's one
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
            if (_molotov && _particles != null)
            {
                float age = Time.time - (_fadeEndTime - FadeSeconds);
                remaining = MolotovRules.SustainedFire.Fade(age);
                for (int i = 0; i < _particles.Length; i++)
                {
                    ParticleSystem system = _particles[i];
                    if (system == null) continue;
                    ParticleSystem.MainModule main = system.main;
                    main.startLifetime = MolotovRules.SustainedFire.TailLifetime(age);
                    ParticleSystem.EmissionModule emission = system.emission;
                    emission.rateOverTime = _emissionRates[i] * remaining;
                }
            }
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

        private void OnDisable()
        {
            _poolAudioSuppressed = true;
            StopPoolAudio();
        }

        private void OnDestroy()
        {
            // Covers the round-end path, where mapPropsContainer takes the patch down without ever
            // running Extinguish.
            StopPoolAudio();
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
