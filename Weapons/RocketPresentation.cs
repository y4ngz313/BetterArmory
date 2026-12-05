using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using BetterArmory.Effects;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;
using Random = UnityEngine.Random;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// What makes an RPG-7 rocket visible and audible (#680): an exhaust flame and smoke trail cloned
    /// from the vanilla explosion, a flight loop, the vanilla explosion scaled up, and a blast clip
    /// heard far past vanilla's 27 m mine detonation. Presentation only: it rides the Launch and
    /// Detonate every peer already receives, decides nothing, sends nothing, and each peer uses its
    /// own tuning. Every part is optional: a missing clip or vanilla child drops that part alone,
    /// never the rocket or its blast.
    /// </summary>
    internal static class RocketPresentation
    {
        private const string LogPrefix = "[Y4NGZRocket]";
        private const string FlightLoopFileName = "rpg7_rocket_flight_loop.ogg";
        private const string BlastFileName = "rpg7_rocket_blast.ogg";
        private const string FxObjectName = "Y4NGZ_RocketFx";
        private const string BlastAudioObjectPrefix = "Y4NGZ_RocketBlastAudio_";
        private const string ExhaustFlameName = "Y4NGZ_RocketExhaustFlame";
        private const string ExhaustSmokeName = "Y4NGZ_RocketExhaustSmoke";
        private const string EffectName = "Y4NGZ_RocketExplosionEffect";
        /// <summary>Orbit only: the scene-root holder of one explosion effect, destroyed with it.</summary>
        private const string DetachedEffectHolderName = "Y4NGZ_RocketExplosion";
        /// <summary>The two systems under <c>StartOfRound.explosionPrefab</c> the exhaust clones.</summary>
        private const string FlamePath = "Particles/LingeringFire";
        private const string SmokePath = "Particles/Smoke";

        /// <summary>The bundled rocket mesh runs from its nose pivot back to this depth on local -Z at
        /// visual scale 1; the exhaust sits there.</summary>
        private const float RocketTailMeters = 0.862f;
        /// <summary>Exhaust cone radius at visual scale 1: the rocket body's own radius.</summary>
        private const float ExhaustRadiusMeters = 0.035f;
        /// <summary>Half-angle of the exhaust cone, so the plume stays a narrow jet.</summary>
        private const float ExhaustConeDegrees = 8f;

        private const float FlameLifetimeMinSeconds = 0.08f;
        private const float FlameLifetimeMaxSeconds = 0.14f;
        private const float FlameSizeMinMeters = 0.3f;
        private const float FlameSizeMaxMeters = 0.5f;
        private const float FlameSpeedMaxMetersPerSecond = 1f;
        private const float FlameRatePerSecond = 60f;
        private const int FlameMaxParticles = 64;

        private const float SmokeLifetimeMinSeconds = 1f;
        private const float SmokeLifetimeMaxSeconds = 1.6f;
        private const float SmokeSizeMinMeters = 0.5f;
        private const float SmokeSizeMaxMeters = 0.8f;
        private const float SmokeSpeedMaxMetersPerSecond = 0.4f;
        private const float SmokePerMeter = 3f;
        private const int SmokeMaxParticles = 300;
        /// <summary>A detached trail outlives its youngest puff by this much before it is destroyed.</summary>
        private const float SmokeLingerMarginSeconds = 0.2f;

        private const float LoopVolume = 0.7f;
        private const float LoopMinDistance = 2f;
        private const float LoopMaxDistance = 50f;

        private const int BlastPoolSize = 4;
        /// <summary>Ahead of Unity's default 128 (lower wins), so a busy mix never steals the blast's voice.</summary>
        private const int BlastPriority = 32;
        private const float BlastPitchMin = 0.94f;
        private const float BlastPitchMax = 1.06f;
        /// <summary>Lifetime of an explosion effect with no map props container to parent it to (orbit),
        /// and so nothing to clear it at round end.</summary>
        private const float DetachedEffectLifetimeSeconds = 10f;

        private static readonly HashSet<string> Warned = new HashSet<string>();
        /// <summary>Smoke trails left behind by discarded rockets, still fading.</summary>
        private static readonly List<GameObject> Lingering = new List<GameObject>();
        /// <summary>The blast voices, on root objects in the active scene: a scene change destroys them and
        /// the next blast builds them again.</summary>
        private static readonly AudioSource[] BlastSources = new AudioSource[BlastPoolSize];
        private static readonly float[] BlastStartedAt = new float[BlastPoolSize];

        private static bool _loadStarted;
        private static AnimationCurve _blastRolloff;

        /// <summary>The flight loop; null until decoded, or when its file is missing.</summary>
        internal static AudioClip FlightLoopClip { get; private set; }

        /// <summary>The far blast; null until decoded, or when its file is missing, in which case the
        /// vanilla effect keeps its own mine detonation sound.</summary>
        internal static AudioClip BlastClip { get; private set; }

        // -----------------------------------------------------------------------------------------
        // Clips
        // -----------------------------------------------------------------------------------------

        /// <summary>Starts decoding both clips once per session; every later call does nothing.</summary>
        internal static void BeginLoad()
        {
            if (_loadStarted)
                return;
            _loadStarted = true;

            try
            {
                string directory = WeaponAssetLoader.AssetDirectory();
                if (string.IsNullOrEmpty(directory))
                {
                    WarnOnce("directory", $"{LogPrefix} WeaponAssets folder unresolved; the rocket flies silent and its blast keeps vanilla's sound.");
                    return;
                }

                // The persistent runner, not the plugin object, which may already be gone (#277).
                if (Y4NGZPersistentRunner.Run(LoadClips(directory)) == null)
                    WarnOnce("runner", $"{LogPrefix} Could not start the rocket audio load; the rocket flies silent and its blast keeps vanilla's sound.");
            }
            catch (Exception e)
            {
                WarnOnce("load", $"{LogPrefix} Rocket audio load could not start; the rocket flies silent and its blast keeps vanilla's sound: {e.Message}");
            }
        }

        private static IEnumerator LoadClips(string directory)
        {
            yield return LoadClip(directory, FlightLoopFileName, "the rocket flies without its loop", clip => FlightLoopClip = clip);
            yield return LoadClip(directory, BlastFileName, "the blast keeps vanilla's sound", clip => BlastClip = clip);
            Plugin.Log?.LogInfo(
                $"{LogPrefix} audio: flightLoop={(FlightLoopClip != null ? 1 : 0)}, blast={(BlastClip != null ? 1 : 0)}.");
        }

        /// <summary>One OGG from the WeaponAssets folder, decoded the way <c>WeaponSoundRegistry</c>
        /// decodes weapon sounds. <paramref name="consequence"/> ends the warning for a missing or
        /// failed file.</summary>
        private static IEnumerator LoadClip(string directory, string fileName, string consequence, Action<AudioClip> assign)
        {
            string path;
            try
            {
                path = Path.GetFullPath(Path.Combine(directory, fileName));
            }
            catch (Exception e)
            {
                WarnOnce(fileName, $"{LogPrefix} '{fileName}' path is invalid; {consequence}: {e.Message}");
                yield break;
            }

            if (!File.Exists(path))
            {
                WarnOnce(fileName, $"{LogPrefix} '{fileName}' is missing ({path}); {consequence}.");
                yield break;
            }

            UnityWebRequest request = null;
            UnityWebRequestAsyncOperation operation = null;
            try
            {
                request = UnityWebRequestMultimedia.GetAudioClip(new Uri(path).AbsoluteUri, AudioType.OGGVORBIS);
                operation = request.SendWebRequest();
            }
            catch (Exception e)
            {
                request?.Dispose();
                WarnOnce(fileName, $"{LogPrefix} '{fileName}' request failed to start; {consequence}: {e.Message}");
                yield break;
            }

            yield return operation;

            try
            {
                if (request.result != UnityWebRequest.Result.Success)
                {
                    WarnOnce(fileName, $"{LogPrefix} '{fileName}' failed to load; {consequence}: {request.error}");
                    yield break;
                }

                AudioClip clip = DownloadHandlerAudioClip.GetContent(request);
                if (clip == null)
                {
                    WarnOnce(fileName, $"{LogPrefix} '{fileName}' decoded as null; {consequence}.");
                    yield break;
                }

                clip.name = "Y4NGZ_" + Path.GetFileNameWithoutExtension(fileName);
                clip.hideFlags = HideFlags.HideAndDontSave;
                assign(clip);
            }
            catch (Exception e)
            {
                WarnOnce(fileName, $"{LogPrefix} '{fileName}' processing failed; {consequence}: {e.Message}");
            }
            finally
            {
                request?.Dispose();
            }
        }

        // -----------------------------------------------------------------------------------------
        // Flight
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// The exhaust and flight loop for one rocket, on a new <c>Y4NGZ_RocketFx</c> child of
        /// <paramref name="rocketRoot"/>, with the exhaust at the tail of a visual scaled by
        /// <paramref name="visualScale"/>. Built unlit and silent: the caller starts the loop once the
        /// rocket is active and ignites the exhaust after its launch delay. A missing vanilla emitter
        /// is skipped; the loop and the rocket still work.
        /// </summary>
        internal static FlightFx AttachFlightFx(Transform rocketRoot, float visualScale)
        {
            if (rocketRoot == null)
                return null;

            float scale = RocketRules.ClampVisualScale(visualScale);
            var host = new GameObject(FxObjectName);
            // Inactive while it is built, so nothing cloned onto it wakes before it is stripped.
            host.SetActive(false);
            host.transform.SetParent(rocketRoot, false);

            ParticleSystem flame = null;
            ParticleSystem smoke = null;
            GameObject prefab = StartOfRound.Instance != null ? StartOfRound.Instance.explosionPrefab : null;
            if (prefab == null)
            {
                WarnOnce("exhaustprefab", $"{LogPrefix} StartOfRound has no explosion prefab; the rocket flies without its exhaust.");
            }
            else
            {
                var tail = new Vector3(0f, 0f, -RocketTailMeters * scale);
                flame = BuildExhaust(prefab, FlamePath, ExhaustFlameName, host.transform, tail, scale, smoke: false);
                smoke = BuildExhaust(prefab, SmokePath, ExhaustSmokeName, host.transform, tail, scale, smoke: true);
            }

            AudioSource loop = host.AddComponent<AudioSource>();
            loop.clip = FlightLoopClip;
            loop.loop = true;
            loop.playOnAwake = false;
            loop.spatialBlend = 1f;
            loop.rolloffMode = AudioRolloffMode.Linear;
            loop.minDistance = LoopMinDistance;
            loop.maxDistance = LoopMaxDistance;
            loop.dopplerLevel = 0f;
            loop.volume = LoopVolume;
            WeaponSoundRegistry.ApplyFoleyBusGroup(loop);

            host.SetActive(true);
            return new FlightFx(flame, smoke, loop);
        }

        /// <summary>
        /// A clone of only the vanilla explosion's <paramref name="path"/> node
        /// (<see cref="VanillaCloneStaging"/>), its children dropped, stripped like the rocket's visual
        /// and with any light or sound switched off, reshaped into a narrow jet leaving
        /// <paramref name="tail"/> backwards. Null, with a warning, when the node is missing or the
        /// clone fails.
        /// </summary>
        private static ParticleSystem BuildExhaust(
            GameObject prefab, string path, string name, Transform host, Vector3 tail, float scale, bool smoke)
        {
            Transform template = prefab.transform.Find(path);
            if (template == null || template.GetComponent<ParticleSystem>() == null)
            {
                WarnOnce("exhaust:" + path, $"{LogPrefix} The vanilla explosion has no {path} particle system; the rocket flies without it.");
                return null;
            }

            GameObject clone = null;
            try
            {
                clone = VanillaCloneStaging.CloneInactive(template.gameObject, host, name);
                if (clone == null)
                    return null;
                Transform node = clone.transform;
                // Only the node: a child would play as authored, metres wide, at the tail.
                for (int i = node.childCount - 1; i >= 0; i--)
                    Object.DestroyImmediate(node.GetChild(i).gameObject);
                RocketProjectile.StripPhysicsAndNetwork(clone);
                foreach (AudioSource source in clone.GetComponents<AudioSource>())
                {
                    source.playOnAwake = false;
                    source.enabled = false;
                }
                foreach (Light light in clone.GetComponents<Light>())
                    light.enabled = false;

                node.localPosition = tail;
                // The cone emits along its own +Z; turned, it faces back along the rocket.
                node.localRotation = Quaternion.Euler(0f, 180f, 0f);
                node.localScale = Vector3.one;

                ParticleSystem system = clone.GetComponent<ParticleSystem>();
                if (smoke)
                    ConfigureSmoke(system, scale);
                else
                    ConfigureFlame(system, scale);
                clone.SetActive(true);
                return system;
            }
            catch (Exception e)
            {
                WarnOnce("exhaustfail:" + path, $"{LogPrefix} The rocket's {path} exhaust could not be built; it flies without it: {e.Message}");
                if (clone != null)
                    Object.DestroyImmediate(clone);
                return null;
            }
        }

        /// <summary>The flame rides with the rocket (local space) and lives only a tenth of a second,
        /// so it reads as a jet fixed to the tail.</summary>
        private static void ConfigureFlame(ParticleSystem system, float scale)
        {
            ConfigureExhaust(
                system, ParticleSystemSimulationSpace.Local, scale,
                FlameLifetimeMinSeconds, FlameLifetimeMaxSeconds, FlameSizeMinMeters, FlameSizeMaxMeters,
                FlameSpeedMaxMetersPerSecond, FlameMaxParticles);

            ParticleSystem.EmissionModule emission = system.emission;
            emission.rateOverTime = FlameRatePerSecond;
            emission.rateOverDistance = 0f;
        }

        /// <summary>The smoke stays where it was emitted (world space), by distance flown, so the trail
        /// marks the path; it keeps simulating off-screen so a trail behind the viewer stays whole.</summary>
        private static void ConfigureSmoke(ParticleSystem system, float scale)
        {
            ConfigureExhaust(
                system, ParticleSystemSimulationSpace.World, scale,
                SmokeLifetimeMinSeconds, SmokeLifetimeMaxSeconds, SmokeSizeMinMeters, SmokeSizeMaxMeters,
                SmokeSpeedMaxMetersPerSecond, SmokeMaxParticles);

            ParticleSystem.MainModule main = system.main;
            main.cullingMode = ParticleSystemCullingMode.AlwaysSimulate;

            ParticleSystem.EmissionModule emission = system.emission;
            emission.rateOverTime = 0f;
            emission.rateOverDistance = SmokePerMeter;
        }

        /// <summary>
        /// What both exhaust systems share: a looping narrow cone that waits for
        /// <see cref="FlightFx.Ignite"/>, no gravity, no bursts, never destroying itself on stop, and
        /// none of the modules that would push particles, collide, light, trail or spawn more. Colour,
        /// size and rotation over lifetime, texture-sheet animation and noise stay as vanilla authored
        /// them.
        /// </summary>
        private static void ConfigureExhaust(
            ParticleSystem system, ParticleSystemSimulationSpace space, float scale,
            float lifetimeMin, float lifetimeMax, float sizeMin, float sizeMax, float speedMax, int maxParticles)
        {
            ParticleSystem.MainModule main = system.main;
            main.simulationSpace = space;
            main.loop = true;
            main.playOnAwake = false;
            main.prewarm = false;
            main.startDelay = 0f;
            main.stopAction = ParticleSystemStopAction.None;
            main.gravityModifier = 0f;
            main.startLifetime = new ParticleSystem.MinMaxCurve(lifetimeMin, lifetimeMax);
            main.startSize3D = false;
            main.startSize = new ParticleSystem.MinMaxCurve(sizeMin * scale, sizeMax * scale);
            main.startSpeed = new ParticleSystem.MinMaxCurve(0f, speedMax);
            main.maxParticles = maxParticles;

            ParticleSystem.EmissionModule emission = system.emission;
            emission.enabled = true;
            emission.SetBursts(Array.Empty<ParticleSystem.Burst>());

            // Vanilla's fire emits from a 1.6 m sphere with a 1.28 m scatter, far too wide for a tail.
            ParticleSystem.ShapeModule shape = system.shape;
            shape.enabled = true;
            shape.shapeType = ParticleSystemShapeType.Cone;
            shape.angle = ExhaustConeDegrees;
            shape.radius = ExhaustRadiusMeters * scale;
            shape.radiusThickness = 1f;
            shape.arc = 360f;
            shape.position = Vector3.zero;
            shape.rotation = Vector3.zero;
            shape.scale = Vector3.one;
            shape.randomPositionAmount = 0f;
            shape.randomDirectionAmount = 0f;
            shape.sphericalDirectionAmount = 0f;

            ParticleSystem.LightsModule lights = system.lights;
            lights.enabled = false;
            ParticleSystem.CollisionModule collision = system.collision;
            collision.enabled = false;
            ParticleSystem.SubEmittersModule subEmitters = system.subEmitters;
            subEmitters.enabled = false;
            ParticleSystem.TrailModule trails = system.trails;
            trails.enabled = false;
            ParticleSystem.ExternalForcesModule externalForces = system.externalForces;
            externalForces.enabled = false;
            ParticleSystem.VelocityOverLifetimeModule velocity = system.velocityOverLifetime;
            velocity.enabled = false;
            ParticleSystem.ForceOverLifetimeModule force = system.forceOverLifetime;
            force.enabled = false;
            ParticleSystem.LimitVelocityOverLifetimeModule limitVelocity = system.limitVelocityOverLifetime;
            limitVelocity.enabled = false;
            ParticleSystem.InheritVelocityModule inheritVelocity = system.inheritVelocity;
            inheritVelocity.enabled = false;
        }

        /// <summary>Every smoke trail a discarded rocket left behind, destroyed at once.</summary>
        internal static void DestroyLingering()
        {
            for (int i = 0; i < Lingering.Count; i++)
            {
                if (Lingering[i] != null)
                    Object.Destroy(Lingering[i]);
            }
            Lingering.Clear();
        }

        private static void TrackLingering(GameObject trail)
        {
            for (int i = Lingering.Count - 1; i >= 0; i--)
            {
                if (Lingering[i] == null)
                    Lingering.RemoveAt(i);
            }
            Lingering.Add(trail);
        }

        // -----------------------------------------------------------------------------------------
        // Blast
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// The far blast clip at <paramref name="position"/>, heard out to this peer's
        /// <see cref="RocketTuning.BlastAudibleRangeMeters"/> along <see cref="RocketRules"/>' rolloff.
        /// It takes a free voice from a pool of <see cref="BlastPoolSize"/>, else the one that started
        /// earliest. Nothing plays until the clip has decoded.
        /// </summary>
        internal static void PlayBlast(Vector3 position, RocketTuning tuning)
        {
            AudioClip clip = BlastClip;
            if (clip == null || tuning == null)
                return;

            int slot = PickBlastSlot();
            AudioSource source = BlastSources[slot];
            if (source == null)
            {
                var host = new GameObject(BlastAudioObjectPrefix + slot);
                source = host.AddComponent<AudioSource>();
                BlastSources[slot] = source;
            }

            source.Stop();
            source.clip = clip;
            source.playOnAwake = false;
            source.loop = false;
            source.spatialBlend = 1f;
            source.dopplerLevel = 0f;
            source.spread = 0f;
            source.priority = BlastPriority;
            source.volume = 1f;
            source.rolloffMode = AudioRolloffMode.Custom;
            source.SetCustomCurve(AudioSourceCurveType.CustomRolloff, BlastRolloff());
            source.minDistance = 1f;
            source.maxDistance = RocketRules.ClampBlastAudibleRange(tuning.BlastAudibleRangeMeters);
            // Every play: the vanilla bus may not have been found when the voice was built.
            WeaponSoundRegistry.ApplyFoleyBusGroup(source);
            source.pitch = Random.Range(BlastPitchMin, BlastPitchMax);
            source.transform.position = position;
            source.Play();
            BlastStartedAt[slot] = Time.time;
        }

        /// <summary>Silences every blast still playing.</summary>
        internal static void StopAllBlasts()
        {
            for (int i = 0; i < BlastSources.Length; i++)
            {
                if (BlastSources[i] != null)
                    BlastSources[i].Stop();
            }
        }

        private static int PickBlastSlot()
        {
            int earliest = 0;
            for (int i = 0; i < BlastSources.Length; i++)
            {
                AudioSource source = BlastSources[i];
                if (source == null || !source.isPlaying)
                    return i;
                if (BlastStartedAt[i] < BlastStartedAt[earliest])
                    earliest = i;
            }
            return earliest;
        }

        /// <summary><see cref="RocketRules.BlastRolloffTimes"/> and <see cref="RocketRules.BlastRolloffGains"/>
        /// as a custom rolloff over distance normalised to the max distance, each segment straight
        /// (both its tangents are its own slope), so the source follows <see cref="RocketRules.BlastGain"/>.</summary>
        private static AnimationCurve BlastRolloff()
        {
            if (_blastRolloff != null)
                return _blastRolloff;

            float[] times = RocketRules.BlastRolloffTimes;
            float[] gains = RocketRules.BlastRolloffGains;
            int count = Math.Min(times.Length, gains.Length);
            var keys = new Keyframe[count];
            for (int i = 0; i < count; i++)
            {
                float inSlope = i > 0 ? (gains[i] - gains[i - 1]) / (times[i] - times[i - 1]) : 0f;
                float outSlope = i < count - 1 ? (gains[i + 1] - gains[i]) / (times[i + 1] - times[i]) : 0f;
                keys[i] = new Keyframe(times[i], gains[i], inSlope, outSlope);
            }

            _blastRolloff = new AnimationCurve(keys);
            return _blastRolloff;
        }

        // -----------------------------------------------------------------------------------------
        // Explosion effect
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// The vanilla explosion effect at <paramref name="position"/>, scaled by
        /// <paramref name="effectScale"/> (<see cref="RocketRules.ClampEffectScale"/>), on a moon and in
        /// orbit alike. It is cloned inactive (<see cref="VanillaCloneStaging"/>) and only activated once
        /// scaled. Vanilla's systems scale in Local mode, which ignores the parent, so each one's own
        /// transform takes the factor too, and a world-space system's start speed with it.
        /// <paramref name="silenceVanilla"/> switches off vanilla's 27 m mine detonation, for a caller
        /// that is about to play the far blast clip instead. On a moon it joins the map props
        /// container, as vanilla's does, and goes with the level, scorch mark included; in orbit it sits
        /// under its own scene-root holder, destroyed after <see cref="DetachedEffectLifetimeSeconds"/>.
        /// </summary>
        internal static void SpawnExplosionEffect(Vector3 position, float effectScale, bool silenceVanilla)
        {
            GameObject prefab = StartOfRound.Instance != null ? StartOfRound.Instance.explosionPrefab : null;
            if (prefab == null)
            {
                WarnOnce("effectprefab", $"{LogPrefix} StartOfRound has no explosion prefab; the blast shows no effect.");
                return;
            }

            GameObject holder = null;
            GameObject effect = null;
            try
            {
                GameObject props = RoundManager.Instance != null ? RoundManager.Instance.mapPropsContainer : null;
                Transform parent;
                if (props != null)
                {
                    parent = props.transform;
                }
                else
                {
                    holder = new GameObject(DetachedEffectHolderName);
                    parent = holder.transform;
                }

                effect = VanillaCloneStaging.CloneInactive(prefab, parent, EffectName);
                if (effect == null)
                {
                    if (holder != null)
                        Object.Destroy(holder);
                    return;
                }

                Transform root = effect.transform;
                root.SetPositionAndRotation(position, Quaternion.Euler(-90f, 0f, 0f));
                float scale = RocketRules.ClampEffectScale(effectScale);
                root.localScale *= scale;

                ParticleSystem[] systems = effect.GetComponentsInChildren<ParticleSystem>(true);
                for (int i = 0; i < systems.Length; i++)
                {
                    ParticleSystem system = systems[i];
                    ParticleSystem.MainModule main = system.main;
                    // A system on the root already took the factor with it.
                    if (main.scalingMode != ParticleSystemScalingMode.Hierarchy && system.transform != root)
                        system.transform.localScale *= scale;
                    if (main.simulationSpace == ParticleSystemSimulationSpace.World)
                        main.startSpeedMultiplier *= scale;
                }

                if (silenceVanilla)
                {
                    AudioSource[] sources = effect.GetComponentsInChildren<AudioSource>(true);
                    for (int i = 0; i < sources.Length; i++)
                    {
                        sources[i].playOnAwake = false;
                        sources[i].enabled = false;
                    }
                }

                if (holder != null)
                    Object.Destroy(holder, DetachedEffectLifetimeSeconds);
                effect.SetActive(true);
            }
            catch (Exception e)
            {
                WarnOnce("effect", $"{LogPrefix} Explosion effect could not be placed: {e.Message}");
                if (effect != null)
                    Object.Destroy(effect);
                if (holder != null)
                    Object.Destroy(holder);
            }
        }

        private static void WarnOnce(string key, string message)
        {
            if (Warned.Add(key))
                Plugin.Log?.LogWarning(message);
        }

        /// <summary>
        /// One rocket's exhaust and flight loop, on its <c>Y4NGZ_RocketFx</c> child: beside the visual,
        /// not under it, because a parked client copy hides its visual but keeps its smoke. Every
        /// method tolerates a part that was never built or is already gone.
        /// </summary>
        internal sealed class FlightFx
        {
            private readonly ParticleSystem _flame;
            /// <summary>Null once <see cref="DetachForLinger"/> has let the trail go.</summary>
            private ParticleSystem _smoke;
            private readonly AudioSource _loop;
            private bool _suspended;

            internal FlightFx(ParticleSystem flame, ParticleSystem smoke, AudioSource loop)
            {
                _flame = flame;
                _smoke = smoke;
                _loop = loop;
            }

            /// <summary>The exhaust has lit (<see cref="Ignite"/>); it stays lit through a park.</summary>
            internal bool Ignited { get; private set; }

            /// <summary>The flight loop, from spawn. A clip that finished decoding after the rocket was
            /// built is picked up here.</summary>
            internal void StartLoop()
            {
                if (_loop == null || _suspended)
                    return;
                if (_loop.clip == null)
                    _loop.clip = FlightLoopClip;
                if (_loop.clip != null && !_loop.isPlaying && _loop.isActiveAndEnabled)
                    _loop.Play();
            }

            /// <summary>Lights the flame and smoke, once, after <see cref="RocketRules.ExhaustDelaySeconds"/>
            /// of flight, so the fire stays out of the shooter's camera on the first frames. While
            /// parked it only marks the exhaust lit, for <see cref="Resume"/>.</summary>
            internal void Ignite()
            {
                if (Ignited)
                    return;
                Ignited = true;
                if (_suspended)
                    return;
                if (_flame != null)
                    _flame.Play(true);
                if (_smoke != null)
                    _smoke.Play(true);
            }

            /// <summary>A client copy parks: the flame and the loop stop at once, and the smoke stops
            /// emitting but lets its trail fade.</summary>
            internal void Suspend()
            {
                _suspended = true;
                if (_flame != null)
                    _flame.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                if (_smoke != null)
                    _smoke.Stop(true, ParticleSystemStopBehavior.StopEmitting);
                if (_loop != null)
                    _loop.Stop();
            }

            /// <summary>Un-parks on the Launch rebase: the exhaust emits again if it was lit, and the
            /// loop plays again without restarting one already playing.</summary>
            internal void Resume()
            {
                _suspended = false;
                if (Ignited)
                {
                    if (_flame != null)
                        _flame.Play(true);
                    if (_smoke != null)
                        _smoke.Play(true);
                }
                StartLoop();
            }

            /// <summary>The trajectory jumped (a redirect pass or the Launch rebase): a lit exhaust is
            /// cleared and restarted, so no flame or smoke streaks across the jump.</summary>
            internal void RestartParticles()
            {
                if (!Ignited)
                    return;
                Restart(_flame);
                Restart(_smoke);
            }

            private void Restart(ParticleSystem system)
            {
                if (system == null)
                    return;
                system.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                if (!_suspended)
                    system.Play(true);
            }

            /// <summary>
            /// The rocket is discarded: its smoke trail stays behind in the rocket's scene, stops
            /// emitting and is destroyed once its last puff has faded, or sooner by
            /// <see cref="DestroyLingering"/>. The flame and the loop go with the rocket. An exhaust
            /// that never lit leaves nothing behind. Never throws: the server discards a rocket just
            /// before its blast.
            /// </summary>
            internal void DetachForLinger()
            {
                ParticleSystem smoke = _smoke;
                _smoke = null;
                if (smoke == null || !Ignited)
                    return;

                try
                {
                    GameObject trail = smoke.gameObject;
                    Scene scene = trail.scene;
                    trail.transform.SetParent(null, true);
                    if (scene.IsValid() && trail.scene != scene)
                        SceneManager.MoveGameObjectToScene(trail, scene);
                    smoke.Stop(true, ParticleSystemStopBehavior.StopEmitting);
                    TrackLingering(trail);
                    Object.Destroy(trail, SmokeLifetimeMaxSeconds + SmokeLingerMarginSeconds);
                }
                catch (Exception e)
                {
                    WarnOnce("linger", $"{LogPrefix} A rocket's smoke trail could not be left behind: {e.Message}");
                    if (smoke != null)
                        Object.Destroy(smoke.gameObject);
                }
            }
        }
    }
}
