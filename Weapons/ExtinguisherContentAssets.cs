using System;
using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Extinguisher spray cloud and the victim-local veil. Both clone the vanilla steam-valve particle
    /// (<c>SteamValveHazard.valveSteamParticle</c>) for its soft steam sprite and fall back to a procedural
    /// puff drawn with a soft material when no steam valve is loaded. The source is never mutated; only the
    /// clone is reshaped, and every look number (size, colour, alpha, rate, count) is set explicitly from
    /// <see cref="ExtinguisherRules"/> rather than inherited from the valve.
    /// </summary>
    internal static class ExtinguisherContentAssets
    {
        private const string CloudRootName = "Y4NGZ_ExtinguisherCloud";
        private const string VeilRootName = "Y4NGZ_ExtinguisherVeil";
        private const string LingeringRootName = "Y4NGZ_ExtinguisherLingeringCloud";
        private const string MonsterMistRootName = "Y4NGZ_ExtinguisherMonsterMist";
        private const string VanillaCloneName = "Y4NGZ_ExtinguisherSteam";
        private const string FallbackName = "Y4NGZ_ExtinguisherSteamFallback";
        private const string OwnObjectPrefix = "Y4NGZ_";
        private const float SourceResolveIntervalSeconds = 2f;
        // The Resources sweeps are one-off stalls; after a miss each may be retried this rarely (a level that
        // carries valves or steam can load after the first spray).
        private const float FallbackScanRetrySeconds = 30f;

        // Matches ExtinguisherRules.MuzzleRadius.
        private const float MuzzleRadiusMetres = 0.25f;
        private const float MinLifetimeSeconds = 0.78f;
        private const float MaxLifetimeSeconds = 1.15f;

        // The generated soft sprite.
        private const int SoftTextureSize = 64;

        private static readonly string[] SoftNameHints = { "steam", "smoke", "dust", "fog", "mist", "cloud" };
        private static readonly string[] TextureProperties = { "_MainTex", "_BaseColorMap", "_UnlitColorMap", "_BaseMap" };

        private static ParticleSystem _source;
        private static float _nextResolveAt;
        private static float _nextFallbackScanAt;
        private static bool _missingLogged;
        private static bool _vanillaUsedLogged;
        private static bool _fallbackUsedLogged;
        private static bool _borrowedMaterialLogged;
        private static bool _generatedMaterialLogged;
        private static bool _noMaterialLogged;
        private static float _nextMaterialScanAt;
        private static Material _borrowedMaterial;
        private static Material _generatedMaterial;
        private static Texture2D _softTexture;
        private static bool _hdrpMaterialLogged;
        private static bool _instanceLogged;
        private static readonly Material[] _hdrpMaterials = new Material[3];
        private static readonly Dictionary<Material, Material> CloudInstances = new Dictionary<Material, Material>();
        private static readonly Dictionary<Material, Material> MistInstances = new Dictionary<Material, Material>();
        private static readonly Dictionary<Material, Material> VeilInstances = new Dictionary<Material, Material>();

        private enum LookKind { Cloud = 0, Veil = 1, MonsterMist = 2 }

        /// <summary>
        /// An inactive cloud root, local pose identity, travelling along local +Z for about
        /// <paramref name="rangeMetres"/> and widening to about 1.5 x <paramref name="endRadiusMetres"/> (the
        /// drawn cone is wider than the hit cone). <paramref name="density"/> is the catalog's
        /// <c>SprayDensity</c>: it multiplies the particle rate and count.
        /// </summary>
        internal static GameObject CreateCloudObject(Transform parent, float rangeMetres, float endRadiusMetres, float density)
        {
            float range = FlamethrowerStreamEnvelope.Bounded(rangeMetres, 8f, 0.5f, 60f);
            float endRadius = FlamethrowerStreamEnvelope.Bounded(endRadiusMetres, 0.9f, MuzzleRadiusMetres, 20f);
            float visualEndRadius = ExtinguisherRules.CloudVisualEndRadius(endRadius);

            // Inactive before anything is parented under it, so a clone never runs Awake/PlayOnAwake.
            GameObject root = CreateInactiveRoot(CloudRootName, parent);

            if (!TryBuildVanillaClone(root.transform, "spray cloud", c => ReshapeClone(c, range, visualEndRadius, density)))
                BuildFallback(root.transform, range, visualEndRadius, density);
            return root;
        }

        /// <summary>
        /// The victim-local blind cloud: an inactive root parented to <paramref name="parent"/> (the camera) at
        /// local identity, whose particle system(s) sit <see cref="ExtinguisherRules.VeilDistanceMetres"/> ahead
        /// of it, emitting from a sphere in local simulation space, looping, not playing, with no audio.
        /// The caller activates it, plays it and stops or destroys it. <paramref name="density"/> scales the
        /// veil's rate and count like the cloud's. Null when building fails.
        /// </summary>
        internal static GameObject CreateVeilObject(Transform parent, float density)
        {
            GameObject root = null;
            try
            {
                root = CreateInactiveRoot(VeilRootName, parent);
                if (!TryBuildVanillaClone(root.transform, "veil", c => ReshapeVeilClone(c, density)))
                    BuildVeilFallback(root.transform, density);
                return root;
            }
            catch (Exception e)
            {
                if (root != null)
                    UnityEngine.Object.Destroy(root);
                Plugin.Log?.LogWarning("[Extinguisher] building the blind veil failed: " + e.Message);
                return null;
            }
        }

        /// <summary>
        /// A world-space lingering vanilla-steam puff bank left behind by extinguisher spray for 2.2–3.0 s.
        /// Inactive on return so the pool caller activates and plays it cleanly.
        /// </summary>
        internal static GameObject CreateLingeringCloudObject(Vector3 worldPosition, float density)
        {
            GameObject root = null;
            try
            {
                root = CreateInactiveRoot(LingeringRootName, null);
                root.transform.position = worldPosition;
                if (!TryBuildVanillaClone(root.transform, "lingering cloud", c => ReshapeLingeringClone(c, density)))
                    BuildLingeringFallback(root.transform, density);
                return root;
            }
            catch (Exception e)
            {
                if (root != null)
                    UnityEngine.Object.Destroy(root);
                Plugin.Log?.LogWarning("[Extinguisher] building lingering cloud failed: " + e.Message);
                return null;
            }
        }

        /// <summary>
        /// Compact swirling vanilla-steam puff attached to a blinded monster's eye/head so players see
        /// clearly that the creature is blinded. Inactive on return.
        /// </summary>
        internal static GameObject CreateMonsterBlindMistObject(Transform parent, Vector3 localOffset)
        {
            GameObject root = null;
            try
            {
                root = CreateInactiveRoot(MonsterMistRootName, parent);
                root.transform.localPosition = localOffset;
                if (!TryBuildVanillaClone(root.transform, "monster blind mist", ReshapeMonsterMistClone))
                    BuildMonsterMistFallback(root.transform);
                return root;
            }
            catch (Exception e)
            {
                if (root != null)
                    UnityEngine.Object.Destroy(root);
                Plugin.Log?.LogWarning("[Extinguisher] building monster blind mist failed: " + e.Message);
                return null;
            }
        }

        private static GameObject CreateInactiveRoot(string name, Transform parent)
        {
            var root = new GameObject(name);
            root.SetActive(false);
            root.transform.SetParent(parent, false);
            root.transform.localPosition = Vector3.zero;
            root.transform.localRotation = Quaternion.identity;
            root.transform.localScale = Vector3.one;
            return root;
        }

        private static float ConeHalfAngleDegrees(float range, float endRadius)
        {
            return Mathf.Atan2(Mathf.Max(0f, endRadius - MuzzleRadiusMetres), range) * Mathf.Rad2Deg;
        }

        private static float AverageSpeed(float range)
        {
            return range / (0.5f * (MinLifetimeSeconds + MaxLifetimeSeconds));
        }

        private static ParticleSystem ResolveSource()
        {
            if (_source != null)
                return _source;
            // A source destroyed with its level reads as Unity null and is resolved again.
            _source = null;
            if (Time.unscaledTime < _nextResolveAt)
                return null;
            _nextResolveAt = Time.unscaledTime + SourceResolveIntervalSeconds;

            RoundManager round = RoundManager.Instance;
            SteamValveHazard[] liveValves = round != null ? round.steamValves : null;
            if (liveValves != null)
            {
                for (int i = 0; i < liveValves.Length; i++)
                {
                    if (liveValves[i] != null && liveValves[i].valveSteamParticle != null)
                    {
                        _source = liveValves[i].valveSteamParticle;
                        return _source;
                    }
                }
            }

            if (Time.unscaledTime < _nextFallbackScanAt)
                return null;
            _nextFallbackScanAt = Time.unscaledTime + FallbackScanRetrySeconds;

            ParticleSystem sceneCopy = null;
            SteamValveHazard[] valves = Resources.FindObjectsOfTypeAll<SteamValveHazard>();
            for (int i = 0; i < valves.Length; i++)
            {
                SteamValveHazard valve = valves[i];
                if (valve == null || valve.valveSteamParticle == null)
                    continue;
                // A prefab outlives every level; a scene copy does not.
                if (!valve.gameObject.scene.IsValid())
                {
                    _source = valve.valveSteamParticle;
                    break;
                }
                if (sceneCopy == null)
                    sceneCopy = valve.valveSteamParticle;
            }
            if (_source == null)
                _source = sceneCopy;
            return _source;
        }

        private static bool TryBuildVanillaClone(Transform root, string what, Action<GameObject> reshape)
        {
            ParticleSystem source = ResolveSource();
            if (source == null)
            {
                if (!_missingLogged)
                {
                    _missingLogged = true;
                    Plugin.Log?.LogWarning(
                        "[Extinguisher] vanilla SteamValveHazard.valveSteamParticle is not loaded; using the procedural cloud and retrying on the next spray.");
                }
                return false;
            }

            GameObject clone = null;
            try
            {
                clone = UnityEngine.Object.Instantiate(source.gameObject, root, false);
                clone.name = VanillaCloneName;
                reshape(clone);
            }
            catch (Exception e)
            {
                if (clone != null)
                    UnityEngine.Object.Destroy(clone);
                Plugin.Log?.LogWarning("[Extinguisher] cloning the vanilla steam particle failed (" + e.Message
                    + "); using the procedural cloud.");
                return false;
            }

            if (!_vanillaUsedLogged)
            {
                _vanillaUsedLogged = true;
                Plugin.Log?.LogInfo("[Extinguisher] " + what + " uses the cloned vanilla steam-valve particle (systems="
                    + clone.GetComponentsInChildren<ParticleSystem>(true).Length + ").");
            }
            return true;
        }

        /// <summary>
        /// Reshapes only the clone: loop, world space, a +Z cone that reaches the range, no steam-valve audio and
        /// the explicit spray look. The renderer (the valve's soft steam sprite) is kept.
        /// </summary>
        private static void ReshapeClone(GameObject clone, float range, float visualEndRadius, float density)
        {
            clone.transform.localPosition = Vector3.zero;
            clone.transform.localRotation = Quaternion.identity;
            clone.transform.localScale = Vector3.one;
            DisableAudio(clone);

            float angle = ConeHalfAngleDegrees(range, visualEndRadius);
            float speed = AverageSpeed(range);
            ParticleSystem[] systems = clone.GetComponentsInChildren<ParticleSystem>(true);
            foreach (ParticleSystem particle in systems)
            {
                // Every system emits along the cloud's +Z; the authored valve offsets would aim them elsewhere.
                ResetTransform(particle.transform, Vector3.zero);

                ParticleSystem.MainModule main = particle.main;
                main.loop = true;
                main.playOnAwake = false;
                main.prewarm = false;
                main.startDelay = 0f;
                main.simulationSpace = ParticleSystemSimulationSpace.World;
                main.scalingMode = ParticleSystemScalingMode.Local;
                main.gravityModifier = 0f;
                main.startLifetime = new ParticleSystem.MinMaxCurve(MinLifetimeSeconds, MaxLifetimeSeconds);
                main.startSpeed = new ParticleSystem.MinMaxCurve(speed * 0.9f, speed * 1.15f);
                main.startRotation = new ParticleSystem.MinMaxCurve(0f, Mathf.PI * 2f);

                ApplyConeShape(particle, angle);
                ApplyCloudLook(particle, visualEndRadius, density, systems.Length);
                DisableMotionModules(particle);
                ApplyCloudBillowDrag(particle);
            }
            ApplyCloneMaterials(clone, LookKind.Cloud);
        }

        private static void ApplyCloudBillowDrag(ParticleSystem particle)
        {
            ParticleSystem.LimitVelocityOverLifetimeModule limit = particle.limitVelocityOverLifetime;
            limit.enabled = true;
            limit.limit = 4.2f;
            limit.dampen = 0.14f;
        }

        private static void ReshapeLingeringClone(GameObject clone, float density)
        {
            clone.transform.localPosition = Vector3.zero;
            clone.transform.localRotation = Quaternion.identity;
            clone.transform.localScale = Vector3.one;
            DisableAudio(clone);

            ParticleSystem[] systems = clone.GetComponentsInChildren<ParticleSystem>(true);
            foreach (ParticleSystem particle in systems)
            {
                ResetTransform(particle.transform, Vector3.zero);
                ApplyLingeringShape(particle, density, systems.Length);
                DisableMotionModules(particle);
            }
            ApplyCloneMaterials(clone, LookKind.Cloud);
        }

        private static void ReshapeMonsterMistClone(GameObject clone)
        {
            clone.transform.localPosition = Vector3.zero;
            clone.transform.localRotation = Quaternion.identity;
            clone.transform.localScale = Vector3.one;
            DisableAudio(clone);

            ParticleSystem[] systems = clone.GetComponentsInChildren<ParticleSystem>(true);
            foreach (ParticleSystem particle in systems)
            {
                ResetTransform(particle.transform, Vector3.zero);
                ApplyMonsterMistShape(particle, systems.Length);
                DisableMotionModules(particle);
            }
            ApplyCloneMaterials(clone, LookKind.MonsterMist);
        }

        /// <summary>The veil clone: local space, a sphere ahead of the camera, drifting slowly.</summary>
        private static void ReshapeVeilClone(GameObject clone, float density)
        {
            clone.transform.localPosition = Vector3.zero;
            clone.transform.localRotation = Quaternion.identity;
            clone.transform.localScale = Vector3.one;
            DisableAudio(clone);

            ParticleSystem[] systems = clone.GetComponentsInChildren<ParticleSystem>(true);
            foreach (ParticleSystem particle in systems)
            {
                ResetTransform(particle.transform, new Vector3(0f, 0f, ExtinguisherRules.VeilDistanceMetres));
                ApplyVeilShape(particle, density, systems.Length);
                DisableMotionModules(particle);
            }
            ApplyCloneMaterials(clone, LookKind.Veil);
        }

        private static void DisableAudio(GameObject clone)
        {
            foreach (AudioSource audio in clone.GetComponentsInChildren<AudioSource>(true))
            {
                audio.playOnAwake = false;
                audio.enabled = false;
            }
        }

        private static void ResetTransform(Transform t, Vector3 localPosition)
        {
            t.localPosition = localPosition;
            t.localRotation = Quaternion.identity;
            t.localScale = Vector3.one;
        }

        /// <summary>The valve's own motion modules would bend or stall the path that has to reach the range.</summary>
        private static void DisableMotionModules(ParticleSystem particle)
        {
            ParticleSystem.VelocityOverLifetimeModule velocity = particle.velocityOverLifetime;
            velocity.enabled = false;
            ParticleSystem.ForceOverLifetimeModule force = particle.forceOverLifetime;
            force.enabled = false;
            ParticleSystem.LimitVelocityOverLifetimeModule limit = particle.limitVelocityOverLifetime;
            limit.enabled = false;
            ParticleSystem.InheritVelocityModule inherit = particle.inheritVelocity;
            inherit.enabled = false;
        }

        private static void ApplyConeShape(ParticleSystem particle, float angleDegrees)
        {
            ParticleSystem.ShapeModule shape = particle.shape;
            shape.enabled = true;
            shape.shapeType = ParticleSystemShapeType.Cone;
            shape.angle = angleDegrees;
            shape.radius = MuzzleRadiusMetres;
            shape.radiusThickness = 1f;
            shape.arc = 360f;
            shape.position = Vector3.zero;
            shape.rotation = Vector3.zero;
            shape.scale = Vector3.one;
            shape.alignToDirection = false;
            shape.randomDirectionAmount = 0f;
            shape.sphericalDirectionAmount = 0f;
        }

        /// <summary>The veil's main module, sphere shape and look on one system.</summary>
        private static void ApplyVeilShape(ParticleSystem particle, float density, int systemCount)
        {
            ParticleSystem.MainModule main = particle.main;
            main.loop = true;
            main.playOnAwake = false;
            main.prewarm = false;
            main.startDelay = 0f;
            main.simulationSpace = ParticleSystemSimulationSpace.Local;
            main.scalingMode = ParticleSystemScalingMode.Local;
            main.gravityModifier = 0f;
            main.startLifetime = new ParticleSystem.MinMaxCurve(
                ExtinguisherRules.VeilLifetimeMin, ExtinguisherRules.VeilLifetimeMax);
            main.startSpeed = new ParticleSystem.MinMaxCurve(
                ExtinguisherRules.VeilSpeedMin, ExtinguisherRules.VeilSpeedMax);

            ParticleSystem.ShapeModule shape = particle.shape;
            shape.enabled = true;
            shape.shapeType = ParticleSystemShapeType.Sphere;
            shape.radius = ExtinguisherRules.VeilSphereRadius;
            shape.radiusThickness = 1f;
            shape.arc = 360f;
            shape.position = Vector3.zero;
            shape.rotation = Vector3.zero;
            shape.scale = Vector3.one;
            shape.alignToDirection = false;
            shape.randomDirectionAmount = 0f;
            shape.sphericalDirectionAmount = 0f;

            ApplyLook(particle,
                ExtinguisherRules.VeilStartSizeMin, ExtinguisherRules.VeilStartSizeMax,
                ExtinguisherRules.VeilStartColorA, ExtinguisherRules.VeilStartColorB,
                ExtinguisherRules.VeilAlphaOverLifetime,
                ExtinguisherRules.VeilSizeOverLifetime,
                ExtinguisherRules.VeilEmissionRate(density) / systemCount,
                (int)Math.Ceiling(ExtinguisherRules.VeilMaxParticles(density) / (double)systemCount));
        }

        /// <summary>
        /// The spray cloud's explicit look on one system. Rate and cap are the cloud's totals shared across
        /// <paramref name="systemCount"/> systems, so a multi-system valve clone is not denser than the spec.
        /// </summary>
        private static void ApplyCloudLook(ParticleSystem particle, float visualEndRadius, float density, int systemCount)
        {
            ApplyLook(particle,
                ExtinguisherRules.CloudStartSizeMin, ExtinguisherRules.CloudStartSizeMax,
                ExtinguisherRules.CloudStartColorA, ExtinguisherRules.CloudStartColorB,
                ExtinguisherRules.CloudAlphaOverLifetime,
                ExtinguisherRules.CloudSizeOverLifetime(visualEndRadius),
                ExtinguisherRules.CloudEmissionRate(density) / systemCount,
                (int)Math.Ceiling(ExtinguisherRules.CloudMaxParticles(density) / (double)systemCount));
        }

        /// <summary>Start size, start colour, colour and size over lifetime, emission rate and particle cap. Colour
        /// matters only to shaders that read particle colour; the HDRP/Unlit steam reads its material tint.</summary>
        private static void ApplyLook(ParticleSystem particle, float sizeMin, float sizeMax,
            ExtinguisherRgba colorA, ExtinguisherRgba colorB, ExtinguisherCurveKey[] alphaKeys,
            ExtinguisherCurveKey[] sizeKeys, float ratePerSecond, int maxParticles)
        {
            ParticleSystem.MainModule main = particle.main;
            main.startSize3D = false;
            main.startSize = new ParticleSystem.MinMaxCurve(sizeMin, sizeMax);
            main.startColor = new ParticleSystem.MinMaxGradient(ToColor(colorA), ToColor(colorB));
            main.maxParticles = Math.Max(1, maxParticles);

            ParticleSystem.EmissionModule emission = particle.emission;
            emission.rateOverDistance = new ParticleSystem.MinMaxCurve(0f);
            emission.rateOverTime = new ParticleSystem.MinMaxCurve(ratePerSecond);

            var fade = new Gradient();
            var alphas = new GradientAlphaKey[alphaKeys.Length];
            for (int i = 0; i < alphaKeys.Length; i++)
                alphas[i] = new GradientAlphaKey(alphaKeys[i].Value, alphaKeys[i].Time);
            fade.SetKeys(
                new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
                alphas);
            ParticleSystem.ColorOverLifetimeModule color = particle.colorOverLifetime;
            color.enabled = true;
            color.color = new ParticleSystem.MinMaxGradient(fade);

            ParticleSystem.SizeOverLifetimeModule size = particle.sizeOverLifetime;
            size.enabled = true;
            size.separateAxes = false;
            var sizeCurve = new AnimationCurve();
            for (int i = 0; i < sizeKeys.Length; i++)
                sizeCurve.AddKey(sizeKeys[i].Time, sizeKeys[i].Value);
            for (int i = 0; i < sizeCurve.length; i++)
                sizeCurve.SmoothTangents(i, 0f);
            // Flatten interior extrema so the Hermite segment cannot overshoot past the authored peak.
            for (int i = 1; i < sizeCurve.length - 1; i++)
            {
                Keyframe key = sizeCurve[i];
                float prev = sizeCurve[i - 1].value, next = sizeCurve[i + 1].value;
                if ((key.value >= prev && key.value >= next) || (key.value <= prev && key.value <= next))
                {
                    key.inTangent = 0f;
                    key.outTangent = 0f;
                    sizeCurve.MoveKey(i, key);
                }
            }
            size.size = new ParticleSystem.MinMaxCurve(1f, sizeCurve);
        }

        private static Color ToColor(ExtinguisherRgba c)
        {
            return new Color(c.R, c.G, c.B, c.A);
        }

        private static void BuildFallback(Transform root, float range, float visualEndRadius, float density)
        {
            ParticleSystem ps = CreateFallbackSystem(root);

            float speed = AverageSpeed(range);
            ParticleSystem.MainModule main = ps.main;
            main.loop = true;
            main.playOnAwake = false;
            main.prewarm = false;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.scalingMode = ParticleSystemScalingMode.Local;
            main.gravityModifier = 0f;
            main.startLifetime = new ParticleSystem.MinMaxCurve(MinLifetimeSeconds, MaxLifetimeSeconds);
            main.startSpeed = new ParticleSystem.MinMaxCurve(speed * 0.9f, speed * 1.1f);

            ApplyConeShape(ps, ConeHalfAngleDegrees(range, visualEndRadius));
            ApplyCloudLook(ps, visualEndRadius, density, 1);
            ApplyCloudBillowDrag(ps);
            ApplySoftRenderer(ps, LookKind.Cloud);
            LogFallbackUsed();
        }

        private static void BuildLingeringFallback(Transform root, float density)
        {
            ParticleSystem ps = CreateFallbackSystem(root);
            ApplyLingeringShape(ps, density, 1);
            ApplySoftRenderer(ps, LookKind.Cloud);
            LogFallbackUsed();
        }

        private static void BuildMonsterMistFallback(Transform root)
        {
            ParticleSystem ps = CreateFallbackSystem(root);
            ApplyMonsterMistShape(ps, 1);
            ApplySoftRenderer(ps, LookKind.MonsterMist);
            LogFallbackUsed();
        }

        private static void ApplyLingeringShape(ParticleSystem particle, float density, int systemCount)
        {
            float clamped = ExtinguisherRules.ClampSprayDensity(density);
            ParticleSystem.MainModule main = particle.main;
            main.loop = true;
            main.playOnAwake = false;
            main.prewarm = false;
            main.startDelay = 0f;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.scalingMode = ParticleSystemScalingMode.Local;
            main.gravityModifier = -0.03f;
            main.startLifetime = new ParticleSystem.MinMaxCurve(
                ExtinguisherRules.LingeringCloudLifetimeMin, ExtinguisherRules.LingeringCloudLifetimeMax);
            main.startSpeed = new ParticleSystem.MinMaxCurve(0.15f, 0.55f);
            main.startRotation = new ParticleSystem.MinMaxCurve(0f, Mathf.PI * 2f);

            ParticleSystem.ShapeModule shape = particle.shape;
            shape.enabled = true;
            shape.shapeType = ParticleSystemShapeType.Sphere;
            shape.radius = ExtinguisherRules.LingeringCloudRadius;
            shape.radiusThickness = 1f;
            shape.position = Vector3.zero;
            shape.rotation = Vector3.zero;
            shape.scale = Vector3.one;

            ExtinguisherCurveKey[] sizeKeys =
            {
                new ExtinguisherCurveKey(0f, 0.45f),
                new ExtinguisherCurveKey(0.35f, 1.45f),
                new ExtinguisherCurveKey(0.78f, 1.65f),
                new ExtinguisherCurveKey(1f, 0f)
            };
            ApplyLook(particle,
                1.05f, 1.75f,
                ExtinguisherRules.CloudStartColorA, ExtinguisherRules.CloudStartColorB,
                ExtinguisherRules.CloudAlphaOverLifetime,
                sizeKeys,
                (ExtinguisherRules.LingeringCloudBaseRate * clamped) / Math.Max(1, systemCount),
                Math.Max(1, (int)Math.Ceiling((ExtinguisherRules.LingeringCloudMaxParticles * clamped) / Math.Max(1, systemCount))));
        }

        private static void ApplyMonsterMistShape(ParticleSystem particle, int systemCount)
        {
            ParticleSystem.MainModule main = particle.main;
            main.loop = true;
            main.playOnAwake = false;
            main.prewarm = false;
            main.startDelay = 0f;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.scalingMode = ParticleSystemScalingMode.Local;
            main.gravityModifier = -0.04f;
            main.startLifetime = new ParticleSystem.MinMaxCurve(0.65f, 1.05f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(0.12f, 0.35f);
            main.startRotation = new ParticleSystem.MinMaxCurve(0f, Mathf.PI * 2f);

            ParticleSystem.ShapeModule shape = particle.shape;
            shape.enabled = true;
            shape.shapeType = ParticleSystemShapeType.Sphere;
            shape.radius = 0.35f;
            shape.radiusThickness = 1f;
            shape.position = Vector3.zero;
            shape.rotation = Vector3.zero;
            shape.scale = Vector3.one;

            ExtinguisherCurveKey[] sizeKeys =
            {
                new ExtinguisherCurveKey(0f, 0.4f),
                new ExtinguisherCurveKey(0.45f, 1.1f),
                new ExtinguisherCurveKey(1f, 0f)
            };
            ApplyLook(particle,
                0.45f, 0.8f,
                ExtinguisherRules.MistStartColorA, ExtinguisherRules.MistStartColorB,
                ExtinguisherRules.CloudAlphaOverLifetime,
                sizeKeys,
                22f / Math.Max(1, systemCount),
                Math.Max(1, (int)Math.Ceiling(28.0 / Math.Max(1, systemCount))));
        }

        private static void BuildVeilFallback(Transform root, float density)
        {
            ParticleSystem ps = CreateFallbackSystem(root);
            ps.transform.localPosition = new Vector3(0f, 0f, ExtinguisherRules.VeilDistanceMetres);
            ApplyVeilShape(ps, density, 1);
            ApplySoftRenderer(ps, LookKind.Veil);
            LogFallbackUsed();
        }

        private static ParticleSystem CreateFallbackSystem(Transform root)
        {
            var puffObject = new GameObject(FallbackName);
            puffObject.transform.SetParent(root, false);
            return puffObject.AddComponent<ParticleSystem>();
        }

        private static void ApplySoftRenderer(ParticleSystem ps, LookKind kind)
        {
            ParticleSystemRenderer renderer = ps.GetComponent<ParticleSystemRenderer>();
            if (renderer == null)
                return;
            renderer.renderMode = ParticleSystemRenderMode.Billboard;
            Material material = GetSoftMaterial(kind);
            if (material != null)
                renderer.sharedMaterial = material;
            if (kind == LookKind.Veil)
                renderer.maxParticleSize = ExtinguisherRules.VeilMaxParticleSize;
        }

        private static void LogFallbackUsed()
        {
            if (_fallbackUsedLogged)
                return;
            _fallbackUsedLogged = true;
            Plugin.Log?.LogInfo("[Extinguisher] the procedural soft puff is in use (no vanilla steam particle).");
        }

        /// <summary>
        /// A material that draws a soft sprite, never a flat quad. (a) A loaded vanilla particle material whose
        /// name or texture names steam, smoke, dust, fog, mist or cloud (rescanned at most once per
        /// <see cref="FallbackScanRetrySeconds"/>), as a tinted instance; else (b) HDRP/Unlit set up like the
        /// vanilla Steam material; else (c) the built-in particle shader chain. (b) and (c) carry a generated
        /// soft radial-falloff texture. Null only when no shader resolves.
        /// </summary>
        private static Material GetSoftMaterial(LookKind kind)
        {
            if (_borrowedMaterial == null && Time.unscaledTime >= _nextMaterialScanAt)
            {
                _nextMaterialScanAt = Time.unscaledTime + FallbackScanRetrySeconds;
                _borrowedMaterial = FindVanillaSoftMaterial();
            }
            if (_borrowedMaterial != null && (kind != LookKind.Cloud || IsTransparentSteam(_borrowedMaterial)))
            {
                if (!_borrowedMaterialLogged)
                {
                    _borrowedMaterialLogged = true;
                    Plugin.Log?.LogInfo("[Extinguisher] soft puff material: borrowed vanilla particle material '"
                        + _borrowedMaterial.name + "'.");
                }
                return TintedInstance(_borrowedMaterial, kind);
            }

            Material hdrp = GetHdrpMaterial(kind);
            return hdrp != null ? hdrp : GetBuiltinMaterial();
        }

        /// <summary>A loaded particle renderer's material with a soft-looking name or texture, ours excluded.</summary>
        private static Material FindVanillaSoftMaterial()
        {
            ParticleSystemRenderer[] renderers = Resources.FindObjectsOfTypeAll<ParticleSystemRenderer>();
            for (int i = 0; i < renderers.Length; i++)
            {
                ParticleSystemRenderer renderer = renderers[i];
                if (renderer == null || renderer.renderMode != ParticleSystemRenderMode.Billboard || IsOwnObject(renderer.transform))
                    continue;
                Material material = renderer.sharedMaterial;
                ParticleSystem source = renderer.GetComponent<ParticleSystem>();
                if (source != null && source.textureSheetAnimation.enabled)
                    continue;
                if (material == null || material.name.StartsWith(OwnObjectPrefix, StringComparison.Ordinal))
                    continue;
                Texture texture = FindMainTexture(material);
                if (texture == null)
                    continue;
                if (NameHasSoftHint(material.name) || NameHasSoftHint(texture.name))
                    return material;
            }
            return null;
        }

        private static bool IsOwnObject(Transform t)
        {
            for (; t != null; t = t.parent)
                if (t.name.StartsWith(OwnObjectPrefix, StringComparison.Ordinal))
                    return true;
            return false;
        }

        private static Texture FindMainTexture(Material material)
        {
            foreach (string property in TextureProperties)
            {
                if (!material.HasProperty(property))
                    continue;
                Texture texture = material.GetTexture(property);
                if (texture != null)
                    return texture;
            }
            return null;
        }

        private static bool NameHasSoftHint(string name)
        {
            if (string.IsNullOrEmpty(name))
                return false;
            foreach (string hint in SoftNameHints)
                if (name.IndexOf(hint, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            return false;
        }

        /// <summary>
        /// Path (b): HDRP/Unlit set up like the vanilla Steam material (transparent, no depth write,
        /// fog on transparent, double sided) with the generated soft sprite as its colour map and the spec
        /// tint in <c>_UnlitColor</c>. One cached instance per look. Null when the shader does not resolve.
        /// </summary>
        private static Material GetHdrpMaterial(LookKind kind)
        {
            int index = (int)kind;
            if (_hdrpMaterials[index] != null)
                return _hdrpMaterials[index];
            Shader shader = Shader.Find("HDRP/Unlit");
            if (shader == null)
                return null;

            var material = new Material(shader)
            {
                name = "Y4NGZ_Extinguisher" + kind + "Material_HdrpUnlit",
                hideFlags = HideFlags.HideAndDontSave
            };
            SetFloatIfPresent(material, "_SurfaceType", 1f);
            SetFloatIfPresent(material, "_BlendMode", 1f);
            SetFloatIfPresent(material, "_SrcBlend", 1f);
            SetFloatIfPresent(material, "_DstBlend", 1f);
            SetFloatIfPresent(material, "_AlphaSrcBlend", 1f);
            SetFloatIfPresent(material, "_AlphaDstBlend", 1f);
            SetFloatIfPresent(material, "_ZWrite", 0f);
            SetFloatIfPresent(material, "_TransparentZWrite", 0f);
            SetFloatIfPresent(material, "_CullMode", 0f);
            SetFloatIfPresent(material, "_EnableFogOnTransparent", 1f);
            material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            if (kind != LookKind.Cloud)
                material.EnableKeyword("_BLENDMODE_ADD");
            material.EnableKeyword("_ENABLE_FOG_ON_TRANSPARENT");
            material.renderQueue = 3000;

            Texture2D soft = GetSoftTexture();
            if (material.HasProperty("_UnlitColorMap"))
                material.SetTexture("_UnlitColorMap", soft);
            if (material.HasProperty("_MainTex"))
                material.SetTexture("_MainTex", soft);
            ApplySteamLook(material, kind);

            _hdrpMaterials[index] = material;
            if (!_hdrpMaterialLogged)
            {
                _hdrpMaterialLogged = true;
                Plugin.Log?.LogInfo("[Extinguisher] soft puff material: HDRP/Unlit with the generated "
                    + SoftTextureSize + "x" + SoftTextureSize + " soft radial sprite.");
            }
            return material;
        }

        private static void SetFloatIfPresent(Material material, string property, float value)
        {
            if (material.HasProperty(property))
                material.SetFloat(property, value);
        }

        private static bool IsTransparentSteam(Material material) =>
            material.shader != null && material.shader.name == "HDRP/Unlit" &&
            material.HasProperty("_SurfaceType") && material.GetFloat("_SurfaceType") == 1f;

        // Only private material copies reach here. HDRP/Unlit premultiplies transparent
        // colour, so keep One on the source and attenuate the background on each puff.
        // Adding hundreds of overlapping sprites washes out the complete camera view.
        private static void ApplySteamLook(Material material, LookKind kind)
        {
            bool cloud = kind == LookKind.Cloud;
            if (cloud && IsTransparentSteam(material))
            {
                const float dst = (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha;
                SetFloatIfPresent(material, "_BlendMode", 0f);
                SetFloatIfPresent(material, "_SrcBlend", (float)UnityEngine.Rendering.BlendMode.One);
                SetFloatIfPresent(material, "_DstBlend", dst);
                SetFloatIfPresent(material, "_AlphaSrcBlend", (float)UnityEngine.Rendering.BlendMode.One);
                SetFloatIfPresent(material, "_AlphaDstBlend", dst);
            }
            if (!material.HasProperty("_UnlitColor"))
                return;
            ExtinguisherRgba c = cloud ? ExtinguisherRules.CloudStartColorA : ExtinguisherRules.MistStartColorA;
            float alpha = cloud ? ExtinguisherRules.CloudMaterialAlpha :
                kind == LookKind.Veil ? ExtinguisherRules.VeilMaterialAlpha : ExtinguisherRules.MistMaterialAlpha;
            material.SetColor("_UnlitColor", new Color(c.R, c.G, c.B, alpha));
        }

        /// <summary>
        /// A private copy of a vanilla material, cached per (source material, look: the cloud and veil caches carry
        /// different alphas) so repeated builds reuse it. Its <c>_UnlitColor</c>, when the shader has one, is the
        /// spec tint; the vanilla shared material is never written. Entries whose source was destroyed with its
        /// level are dropped; their copy is left alive because a live renderer may still use it.
        /// </summary>
        private static Material TintedInstance(Material vanilla, LookKind kind)
        {
            if (vanilla == null)
                return null;
            Dictionary<Material, Material> cache = kind == LookKind.Cloud ? CloudInstances :
                kind == LookKind.Veil ? VeilInstances : MistInstances;
            if (cache.TryGetValue(vanilla, out Material cached) && cached != null)
                return cached;

            PruneInstances(cache);
            var instance = new Material(vanilla)
            {
                name = "Y4NGZ_Extinguisher" + kind + "Material_" + vanilla.name,
                hideFlags = HideFlags.HideAndDontSave
            };
            ApplySteamLook(instance, kind);
            cache[vanilla] = instance;
            if (!_instanceLogged)
            {
                _instanceLogged = true;
                Plugin.Log?.LogInfo("[Extinguisher] vanilla material '" + vanilla.name
                    + "' is copied per look with its own _UnlitColor; the vanilla material is not modified.");
            }
            return instance;
        }

        private static void PruneInstances(Dictionary<Material, Material> cache)
        {
            List<Material> stale = null;
            foreach (KeyValuePair<Material, Material> entry in cache)
            {
                if (entry.Key != null && entry.Value != null)
                    continue;
                if (stale == null)
                    stale = new List<Material>();
                stale.Add(entry.Key);
            }
            if (stale == null)
                return;
            foreach (Material key in stale)
                cache.Remove(key);
        }

        /// <summary>Gives every renderer of a vanilla clone its tinted material instance; the veil's also lifts the particle size cap.</summary>
        private static void ApplyCloneMaterials(GameObject clone, LookKind kind)
        {
            foreach (ParticleSystemRenderer renderer in clone.GetComponentsInChildren<ParticleSystemRenderer>(true))
            {
                Material tinted = TintedInstance(renderer.sharedMaterial, kind);
                if (tinted != null && tinted != renderer.sharedMaterial)
                    renderer.sharedMaterial = tinted;
                if (kind == LookKind.Veil)
                    renderer.maxParticleSize = ExtinguisherRules.VeilMaxParticleSize;
            }
        }

        private static Material GetBuiltinMaterial()
        {
            if (_generatedMaterial != null)
                return _generatedMaterial;
            Shader shader = Shader.Find("Particles/Standard Unlit")
                ?? Shader.Find("Legacy Shaders/Particles/Alpha Blended")
                ?? Shader.Find("Sprites/Default");
            if (shader == null)
            {
                if (!_noMaterialLogged)
                {
                    _noMaterialLogged = true;
                    Plugin.Log?.LogWarning(
                        "[Extinguisher] no particle shader resolves and no vanilla soft material is loaded; the puff keeps the default particle material.");
                }
                return null;
            }

            Texture2D soft = GetSoftTexture();
            _generatedMaterial = new Material(shader)
            {
                name = "Y4NGZ_ExtinguisherCloudMaterial_Fallback",
                hideFlags = HideFlags.HideAndDontSave
            };
            // The particle's own start colour carries the tint; the material only has to be neutral.
            if (_generatedMaterial.HasProperty("_Color"))
                _generatedMaterial.SetColor("_Color", Color.white);
            if (_generatedMaterial.HasProperty("_TintColor"))
                _generatedMaterial.SetColor("_TintColor", new Color(0.5f, 0.5f, 0.5f, 0.5f));
            foreach (string property in TextureProperties)
                if (_generatedMaterial.HasProperty(property))
                    _generatedMaterial.SetTexture(property, soft);
            // Particles/Standard Unlit renders opaque until switched to its Fade mode.
            if (_generatedMaterial.HasProperty("_Mode"))
            {
                _generatedMaterial.SetFloat("_Mode", 2f);
                _generatedMaterial.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                _generatedMaterial.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                _generatedMaterial.SetInt("_ZWrite", 0);
                _generatedMaterial.EnableKeyword("_ALPHABLEND_ON");
                _generatedMaterial.renderQueue = 3000;
            }

            if (!_generatedMaterialLogged)
            {
                _generatedMaterialLogged = true;
                Plugin.Log?.LogInfo("[Extinguisher] soft puff material (built-in chain): shader '" + shader.name
                    + "' with the generated " + SoftTextureSize + "x" + SoftTextureSize + " soft radial sprite.");
            }
            return _generatedMaterial;
        }

        /// <summary>White with an alpha that falls smoothly from 1 at the centre to 0 at the edge, so a billboard has no square edge.</summary>
        private static Texture2D GetSoftTexture()
        {
            if (_softTexture != null)
                return _softTexture;

            var texture = new Texture2D(SoftTextureSize, SoftTextureSize, TextureFormat.RGBA32, false)
            {
                name = "Y4NGZ_ExtinguisherSoftPuff",
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };
            var pixels = new Color32[SoftTextureSize * SoftTextureSize];
            float centre = (SoftTextureSize - 1) * 0.5f;
            for (int y = 0; y < SoftTextureSize; y++)
            {
                for (int x = 0; x < SoftTextureSize; x++)
                {
                    float distance = Mathf.Sqrt((x - centre) * (x - centre) + (y - centre) * (y - centre)) / centre;
                    float t = Mathf.Clamp01(1f - distance);
                    float alpha = t * t * (3f - 2f * t);
                    pixels[y * SoftTextureSize + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(alpha * 255f));
                }
            }
            texture.SetPixels32(pixels);
            texture.Apply(false, true);
            _softTexture = texture;
            return _softTexture;
        }
    }
}
