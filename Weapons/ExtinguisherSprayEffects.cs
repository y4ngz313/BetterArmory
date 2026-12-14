using System;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Cosmetic extinguisher spray for one weapon on one peer: the steam cloud at the nozzle plus a looping hiss.
    /// Driven from replicated state only; it never authorizes charge use, slow or douse.
    /// </summary>
    internal sealed class ExtinguisherSprayEffects
    {
        private const string HissCue = "extinguish_hiss";
        private const string StartBurstCue = "extinguisher_start_burst";
        private const string SprayLoopCue = "extinguisher_spray_loop";
        private const string ReleaseTailCue = "extinguisher_release_tail";
        private const string EmptySputterCue = "extinguisher_empty_sputter";
        private const float BaseAudioVolume = 1f;
        private const float MinSizeScale = 0.6f;
        private const float TailCapSeconds = 2f;
        private const float LingeringWallBackoffMetres = 0.45f;

        private struct CloudParticle
        {
            internal ParticleSystem System;
            internal float BaseRate;
            internal float BaseSizeMin;
            internal float BaseSizeMax;
        }

        private readonly MonoBehaviour _host;
        private readonly float _rangeMetres;
        private readonly float _endRadiusMetres;
        private readonly float _sprayDensity;
        private FlamethrowerStreamEnvelope _envelope;
        private GameObject _cloud;
        private CloudParticle[] _particles = Array.Empty<CloudParticle>();
        private float _tailSeconds;
        private bool _emitting;
        private bool _disposed;
        // What Tick last wrote into the particle modules / audio; NaN forces the next write.
        private float _appliedEmissionScale = float.NaN;
        private float _appliedSizeScale = float.NaN;
        private float _appliedVolume = float.NaN;
        private AudioSource _audio;
        private AudioSource _cueAudio;
        private float _nextLingeringCloudAt;
        private Vector3 _lastNozzleWorld;
        private Vector3 _lastDirection = Vector3.forward;
        private bool _hasPose;

        internal ExtinguisherSprayEffects(MonoBehaviour host, float rangeMetres, float endRadiusMetres, float sprayDensity)
        {
            _host = host;
            _rangeMetres = rangeMetres;
            _endRadiusMetres = endRadiusMetres;
            _sprayDensity = ExtinguisherRules.ClampSprayDensity(sprayDensity);
        }

        /// <summary>True while the cloud or its released tail is still visible or audible.</summary>
        internal bool IsActive => _envelope.Active;

        /// <summary>Idempotent: true starts (or keeps) the spray, false releases it and detaches the tail.</summary>
        internal void SetSpraying(bool spraying)
        {
            if (_disposed)
                return;
            if (spraying)
                StartSpray();
            else
                ReleaseSpray();
        }

        /// <summary>
        /// Aims the cloud down the presentation direction (the damage aim blended toward the nozzle by the
        /// catalog's <c>SprayFollowsNozzle</c>) at the nozzle. Only while spraying: a released
        /// tail stays where it was detached.
        /// </summary>
        internal void UpdatePose(Transform nozzleAnchor, Vector3 nozzleWorld, Vector3 direction)
        {
            if (_disposed || !_envelope.Firing || _cloud == null)
                return;
            _lastNozzleWorld = nozzleWorld;
            if (direction.sqrMagnitude >= 0.0001f)
                _lastDirection = direction.normalized;
            _hasPose = true;

            Transform cloudTransform = _cloud.transform;
            if (nozzleAnchor != null && cloudTransform.parent != nozzleAnchor)
                cloudTransform.SetParent(nozzleAnchor, true);
            if (direction.sqrMagnitude < 0.0001f)
            {
                cloudTransform.position = nozzleWorld;
                return;
            }
            Vector3 up = nozzleAnchor != null ? nozzleAnchor.up : Vector3.up;
            cloudTransform.SetPositionAndRotation(nozzleWorld, Quaternion.LookRotation(_lastDirection, up));
        }

        /// <summary>Plays the depleted empty-sputter feedback when the holder squeezes an empty extinguisher.</summary>
        internal void PlayEmptySputter()
        {
            if (_disposed)
                return;
            PlayCue(EmptySputterCue);
        }

        /// <summary>Call from LateUpdate: advances the envelope and applies it to the particles and the hiss.</summary>
        internal void Tick(float deltaTime)
        {
            if (_disposed)
                return;
            if (_envelope.Firing)
            {
                EnsureAudio();
                TrySpawnLingeringCloud();
            }
            if (!_envelope.Active && !_emitting && (_cloud == null || !_cloud.activeSelf))
                return;

            ForgetDestroyedCloud();
            _envelope.Tick(deltaTime, FlamethrowerStreamEnvelope.DefaultAttackSeconds);
            ApplyIntensity();

            if (_emitting && !_envelope.ShouldEmit)
            {
                for (int i = 0; i < _particles.Length; i++)
                    if (_particles[i].System != null)
                        _particles[i].System.Stop(false, ParticleSystemStopBehavior.StopEmitting);
                _emitting = false;
            }
            if (!_envelope.Active && _cloud != null && _cloud.activeSelf)
                _cloud.SetActive(false);
        }

        /// <summary>Hard stop for drop/pocket/death/despawn/round reset: clears live particles and silences the hiss.</summary>
        internal void StopImmediate()
        {
            if (_disposed)
                return;
            _envelope.Stop();
            _emitting = false;
            if (_cloud != null)
            {
                foreach (ParticleSystem particle in _cloud.GetComponentsInChildren<ParticleSystem>(true))
                    particle.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                _cloud.SetActive(false);
            }
            StopAudio();
        }

        /// <summary>Destroys the cloud (including a detached tail) and the audio source.</summary>
        internal void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _envelope.Stop();
            _emitting = false;
            if (_cloud != null)
                UnityEngine.Object.Destroy(_cloud);
            _cloud = null;
            _particles = Array.Empty<CloudParticle>();
            if (_audio != null)
            {
                _audio.Stop();
                UnityEngine.Object.Destroy(_audio);
            }
            _audio = null;
            if (_cueAudio != null)
            {
                _cueAudio.Stop();
                UnityEngine.Object.Destroy(_cueAudio);
            }
            _cueAudio = null;
        }

        private void StartSpray()
        {
            bool wasFiring = _envelope.Firing;
            if (!wasFiring)
            {
                _envelope.Start();
                PlayCue(StartBurstCue);
            }

            ForgetDestroyedCloud();
            if (_cloud == null)
                BuildCloud();

            if (_cloud != null && !_emitting)
            {
                // A cloud released a moment ago is still detached; the next UpdatePose re-parents it.
                // The vanilla steam particle only restarts cleanly through an activation reset.
                if (!_cloud.activeSelf)
                {
                    _cloud.SetActive(false);
                    _cloud.SetActive(true);
                }
                ApplyIntensity();
                for (int i = 0; i < _particles.Length; i++)
                    if (_particles[i].System != null)
                        _particles[i].System.Play(false);
                _emitting = true;
            }
            EnsureAudio();
        }

        private void ReleaseSpray()
        {
            if (!_envelope.Release(FlamethrowerStreamEnvelope.DefaultReleaseSeconds, _tailSeconds))
                return;
            PlayCue(ReleaseTailCue);
            // The tail stays where it was released while the holder lowers the weapon.
            if (_cloud != null)
                _cloud.transform.SetParent(null, true);
        }

        private void TrySpawnLingeringCloud()
        {
            if (!_hasPose || Time.time < _nextLingeringCloudAt)
                return;
            _nextLingeringCloudAt = Time.time + ExtinguisherRules.LingeringCloudSpawnIntervalSeconds;

            int mask = StartOfRound.Instance != null
                ? StartOfRound.Instance.collidersAndRoomMaskAndDefault
                : Physics.DefaultRaycastLayers;

            Vector3 spawnPos;
            if (Physics.Raycast(_lastNozzleWorld, _lastDirection, out RaycastHit hit,
                    _rangeMetres, mask, QueryTriggerInteraction.Ignore))
            {
                float dist = Mathf.Max(0.5f, hit.distance - LingeringWallBackoffMetres);
                spawnPos = _lastNozzleWorld + _lastDirection * dist;
            }
            else
            {
                spawnPos = _lastNozzleWorld + _lastDirection * (_rangeMetres * 0.6f);
            }

            ExtinguisherLingeringClouds.Spawn(spawnPos, _sprayDensity);
        }

        private void BuildCloud()
        {
            Transform parent = _host != null ? _host.transform : null;
            _cloud = ExtinguisherContentAssets.CreateCloudObject(parent, _rangeMetres, _endRadiusMetres, _sprayDensity);
            _appliedEmissionScale = float.NaN;
            _appliedSizeScale = float.NaN;
            _tailSeconds = 0f;
            if (_cloud == null)
            {
                _particles = Array.Empty<CloudParticle>();
                return;
            }

            ParticleSystem[] systems = _cloud.GetComponentsInChildren<ParticleSystem>(true);
            _particles = new CloudParticle[systems.Length];
            for (int i = 0; i < systems.Length; i++)
            {
                // CreateCloudObject set the rate and the start size range explicitly from ExtinguisherRules.
                ParticleSystem.MainModule main = systems[i].main;
                ParticleSystem.MinMaxCurve startSize = main.startSize;
                _particles[i] = new CloudParticle
                {
                    System = systems[i],
                    BaseRate = systems[i].emission.rateOverTimeMultiplier,
                    BaseSizeMin = startSize.constantMin,
                    BaseSizeMax = startSize.constantMax
                };
                _tailSeconds = Mathf.Max(_tailSeconds, main.startLifetime.constantMax);
            }
            _tailSeconds = Mathf.Min(_tailSeconds, TailCapSeconds);
        }

        /// <summary>A tail left in the scene is destroyed with it; the next spray builds a new cloud.</summary>
        private void ForgetDestroyedCloud()
        {
            if (_cloud != null || _particles.Length == 0)
                return;
            _cloud = null;
            _particles = Array.Empty<CloudParticle>();
            _emitting = false;
        }

        private void ApplyIntensity()
        {
            float intensity = _envelope.Intensity;
            float emissionScale = _envelope.Emission;
            float sizeScale = Mathf.Lerp(MinSizeScale, 1f, intensity);

            // Module writes only when the envelope moved: sustained spray holds both at their ceiling.
            if (_cloud != null && _cloud.activeSelf
                && (emissionScale != _appliedEmissionScale || sizeScale != _appliedSizeScale))
            {
                _appliedEmissionScale = emissionScale;
                _appliedSizeScale = sizeScale;
                for (int i = 0; i < _particles.Length; i++)
                {
                    ParticleSystem particle = _particles[i].System;
                    if (particle == null)
                        continue;
                    ParticleSystem.EmissionModule emission = particle.emission;
                    emission.rateOverTimeMultiplier = _particles[i].BaseRate * emissionScale;
                    // TwoConstants: a *Multiplier property would move only the max, so write both ends.
                    ParticleSystem.MainModule main = particle.main;
                    main.startSize = new ParticleSystem.MinMaxCurve(
                        _particles[i].BaseSizeMin * sizeScale, _particles[i].BaseSizeMax * sizeScale);
                }
            }

            if (_audio != null)
            {
                float volume = BaseAudioVolume * intensity;
                if (volume != _appliedVolume)
                {
                    _appliedVolume = volume;
                    _audio.volume = volume;
                }
                if (intensity <= 0f && _audio.isPlaying)
                    _audio.Stop();
            }
        }

        private void EnsureAudio()
        {
            AudioClip preferredLoop = WeaponSoundRegistry.GetEffectClip(SprayLoopCue);
            AudioClip clip = preferredLoop ?? (_audio != null ? _audio.clip : null);
            if (clip == null)
            {
                // Fallback to the older extinguish_hiss bundle cue while loose .ogg is absent.
                clip = FireAudioAssets.Get(HissCue);
                if (clip == null || _host == null)
                    return;
            }

            if (_audio == null)
            {
                _audio = CreateSpatialAudio(loop: true);
                _audio.volume = BaseAudioVolume * _envelope.Intensity;
                _appliedVolume = _audio.volume;
            }
            if (_audio.clip != clip)
                _audio.clip = clip;
            if (!_audio.isPlaying && _envelope.Firing)
                _audio.Play();
        }

        private void PlayCue(string cue)
        {
            if (_host == null)
                return;
            AudioClip clip = WeaponSoundRegistry.GetEffectClip(cue);
            if (clip == null)
                return;
            if (_cueAudio == null)
                _cueAudio = CreateSpatialAudio(loop: false);
            _cueAudio.PlayOneShot(clip, BaseAudioVolume);
        }

        private AudioSource CreateSpatialAudio(bool loop)
        {
            AudioSource source = _host.gameObject.AddComponent<AudioSource>();
            source.loop = loop;
            source.playOnAwake = false;
            source.spatialBlend = 1f;
            source.minDistance = 1f;
            source.maxDistance = 25f;
            source.rolloffMode = AudioRolloffMode.Linear;
            // The vanilla shotgun's mixer group, like every other gun source.
            WeaponSoundRegistry.ApplyFoleyBusGroup(source);
            return source;
        }

        private void StopAudio()
        {
            if (_audio != null)
            {
                _audio.volume = 0f;
                _appliedVolume = 0f;
                if (_audio.isPlaying)
                    _audio.Stop();
            }
            if (_cueAudio != null && _cueAudio.isPlaying)
                _cueAudio.Stop();
        }
    }
}
