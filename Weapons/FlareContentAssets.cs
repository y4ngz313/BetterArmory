using System;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Loads the Road Flare's world prefab from <c>ba-flare-world.armorybundle</c> when shipped,
    /// falling back to a crisp procedural multi-part road flare cylinder, and builds the permanent
    /// pure-red burning flame, sparks, thin crimson smoke, HDRP point light, and crackling loop.
    /// </summary>
    internal static class FlareContentAssets
    {
        internal const string BundleFileName = "ba-flare-world.armorybundle";
        internal const string WorldPrefabName = "BA_Flare_World";
        internal const float TipOffset = 0.12f;

        private static AssetBundle _bundle;
        private static GameObject _worldPrefab;
        private static bool _searched;

        private static Texture2D _softTex;
        private static Material _sparkMat;
        private static Material _smokeMat;
        private static Material _bodyMat;
        private static Material _capMat;
        private static Material _tipGlowMat;

        internal static GameObject CreateWorldVisual(Transform parent) => CreateWorldVisual(parent, out _);

        internal static GameObject CreateWorldVisual(Transform parent, out bool alongZ)
        {
            GameObject prefab = LoadWorldPrefab();
            alongZ = prefab == null;
            if (prefab != null)
            {
                GameObject visual = UnityEngine.Object.Instantiate(prefab, parent, false);
                visual.name = "Y4NGZ_FlareVisual";
                // Leave a plain stick. Remove the folded wire stand before the
                // pickup measures the mesh bounds or chooses its handoff mesh.
                foreach (MeshFilter part in visual.GetComponentsInChildren<MeshFilter>(true))
                    if (part.name.StartsWith("Flare_Wire", StringComparison.Ordinal) ||
                        part.name == "Flare_StandClamp")
                        UnityEngine.Object.DestroyImmediate(part.gameObject);
                foreach (Collider c in visual.GetComponentsInChildren<Collider>(true))
                    UnityEngine.Object.DestroyImmediate(c);
                foreach (Rigidbody rb in visual.GetComponentsInChildren<Rigidbody>(true))
                    UnityEngine.Object.DestroyImmediate(rb);
                if (parent != null)
                    SetLayerRecursive(visual.transform, parent.gameObject.layer);
                return visual;
            }

            return BuildProceduralFlareVisual(parent);
        }

        // The projectile and settled burn rig use +Z. The shipped mesh runs up +Y.
        internal static void MountBurningVisual(Transform root)
        {
            GameObject visual = CreateWorldVisual(root, out bool alongZ);
            if (!alongZ)
                visual.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
        }

        // Presentation only. No world registration, permanent light, smoke
        // plume or looping audio before release. The disposable prop owns it.
        internal static void IgniteInHand(Transform visual)
        {
            const string name = "Y4NGZ_HeldFlare";
            if (visual == null || visual.Find(name) != null)
                return;
            bool alongZ = visual.Find("GlowingTip") != null;
            var tip = new GameObject(name);
            tip.layer = visual.gameObject.layer;
            tip.transform.SetParent(visual, false);
            tip.transform.localPosition = (alongZ ? Vector3.forward : Vector3.up) * TipOffset;
            if (!alongZ)
                tip.transform.localRotation = Quaternion.Euler(-90f, 0f, 0f);
            AddSparks(tip.transform, true);
        }

        /// <summary>
        /// Attaches the live burning flare rig (pure-red HDRP non-shadow point light, sputtering red
        /// sparks, thin crimson-lit smoke plume, and crackling burn audio loop) to <paramref name="root"/>.
        /// Returns the created <see cref="Light"/> so <see cref="FlareWorldManager"/> can budget it.
        /// </summary>
        internal static Light AttachBurningRig(Transform root, out AudioSource burnAudio)
        {
            var rig = new GameObject("Y4NGZ_FlareBurnRig");
            rig.transform.SetParent(root, false);
            rig.transform.localPosition = new Vector3(0f, 0f, TipOffset);

            // Bright pure red point light (no shadows for zero frame-time spike when many flares burn).
            var lightGo = new GameObject("Y4NGZ_FlareRedLight");
            lightGo.transform.SetParent(rig.transform, false);
            lightGo.transform.localPosition = new Vector3(0f, 0.12f, 0f);
            Light light = lightGo.AddComponent<Light>();
            light.type = LightType.Point;
            light.color = new Color(1.0f, 0.06f, 0.04f);
            light.range = 14.5f;
            light.intensity = 12f;
            light.shadows = LightShadows.None;
            HDAdditionalLightData hd = lightGo.GetComponent<HDAdditionalLightData>() ?? lightGo.AddComponent<HDAdditionalLightData>();
            if (hd != null)
            {
                hd.lightUnit = LightUnit.Lumen;
                hd.intensity = 2200f;
                hd.range = 14.5f;
            }
            lightGo.AddComponent<FlareLightFlicker>().Initialize(light, hd);

            AddSparks(rig.transform, false);

            // Rising thin red-lit magnesium smoke plume
            var smokeGo = new GameObject("Y4NGZ_FlareSmoke");
            smokeGo.transform.SetParent(rig.transform, false);
            ParticleSystem smoke = smokeGo.AddComponent<ParticleSystem>();
            ParticleSystem.MainModule km = smoke.main;
            km.loop = true;
            km.playOnAwake = true;
            km.simulationSpace = ParticleSystemSimulationSpace.World;
            km.startLifetime = new ParticleSystem.MinMaxCurve(1.3f, 2.2f);
            km.startSpeed = new ParticleSystem.MinMaxCurve(0.35f, 0.75f);
            km.startSize = new ParticleSystem.MinMaxCurve(0.22f, 0.48f);
            km.startColor = new ParticleSystem.MinMaxGradient(
                new Color(0.95f, 0.18f, 0.14f, 0.42f),
                new Color(0.55f, 0.16f, 0.16f, 0.28f));
            km.gravityModifier = -0.14f;
            km.maxParticles = 32;
            ParticleSystem.EmissionModule ke = smoke.emission;
            ke.rateOverTime = 14f;
            ParticleSystem.ShapeModule ks = smoke.shape;
            ks.shapeType = ParticleSystemShapeType.Sphere;
            ks.radius = 0.04f;
            ParticleSystem.SizeOverLifetimeModule kz = smoke.sizeOverLifetime;
            kz.enabled = true;
            kz.size = new ParticleSystem.MinMaxCurve(1f, new AnimationCurve(
                new Keyframe(0f, 0.35f), new Keyframe(0.55f, 1.55f), new Keyframe(1f, 0f)));
            ParticleSystemRenderer kr = smokeGo.GetComponent<ParticleSystemRenderer>();
            if (kr != null)
            {
                kr.renderMode = ParticleSystemRenderMode.Billboard;
                kr.sharedMaterial = GetSmokeMaterial();
            }

            // Quiet crackling magnesium burn loop: atmosphere, not a beacon
            burnAudio = rig.AddComponent<AudioSource>();
            burnAudio.loop = true;
            burnAudio.playOnAwake = false;
            burnAudio.spatialBlend = 1f;
            burnAudio.dopplerLevel = 0f;
            burnAudio.rolloffMode = AudioRolloffMode.Linear;
            burnAudio.minDistance = FlareRules.BurnLoopMinDistance;
            burnAudio.maxDistance = FlareRules.BurnLoopMaxDistance;
            burnAudio.volume = FlareRules.BurnLoopVolume;
            WeaponSoundRegistry.ApplyFoleyBusGroup(burnAudio);
            AudioClip loopClip = WeaponSoundRegistry.GetEffectClip("flare_burn_loop");
            if (loopClip != null)
            {
                burnAudio.clip = loopClip;
                burnAudio.Play();
            }

            return light;
        }

        private static void AddSparks(Transform parent, bool held)
        {
            // Intense red-white magnesium core + sputtering sparks
            var sparksGo = new GameObject("Y4NGZ_FlareSparks");
            sparksGo.layer = parent.gameObject.layer;
            sparksGo.transform.SetParent(parent, false);
            ParticleSystem sparks = sparksGo.AddComponent<ParticleSystem>();
            ParticleSystem.MainModule sm = sparks.main;
            sm.loop = true;
            sm.playOnAwake = true;
            sm.simulationSpace = held ? ParticleSystemSimulationSpace.Local : ParticleSystemSimulationSpace.World;
            sm.startLifetime = held ? new ParticleSystem.MinMaxCurve(0.06f, 0.19f) : new ParticleSystem.MinMaxCurve(0.18f, 0.42f);
            sm.startSpeed = held ? new ParticleSystem.MinMaxCurve(0.4f, 1.6f) : new ParticleSystem.MinMaxCurve(1.4f, 3.6f);
            sm.startSize = held ? new ParticleSystem.MinMaxCurve(0.004f, 0.014f) : new ParticleSystem.MinMaxCurve(0.025f, 0.065f);
            sm.startColor = new ParticleSystem.MinMaxGradient(
                new Color(1f, 0.16f, 0.10f, 1f),
                new Color(1f, 0.72f, 0.62f, 1f));
            sm.gravityModifier = 0.65f;
            sm.maxParticles = 48;
            ParticleSystem.EmissionModule se = sparks.emission;
            se.rateOverTime = 55f;
            ParticleSystem.ShapeModule ss = sparks.shape;
            ss.shapeType = ParticleSystemShapeType.Cone;
            ss.angle = 38f;
            ss.radius = held ? 0.006f : 0.015f;
            ParticleSystemRenderer sr = sparksGo.GetComponent<ParticleSystemRenderer>();
            if (sr != null)
            {
                sr.renderMode = ParticleSystemRenderMode.Billboard;
                sr.sharedMaterial = GetSparkMaterial();
            }
            if (held)
                sparks.Emit(8);
        }

        private static GameObject BuildProceduralFlareVisual(Transform parent)
        {
            var root = new GameObject("Y4NGZ_FlareVisual");
            if (parent != null)
                root.transform.SetParent(parent, false);

            // Main red waxed tube (oriented along Z so it rolls lengthwise nicely)
            GameObject body = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            body.name = "Body";
            UnityEngine.Object.DestroyImmediate(body.GetComponent<Collider>());
            body.transform.SetParent(root.transform, false);
            body.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            body.transform.localScale = new Vector3(0.038f, 0.115f, 0.038f);
            Renderer br = body.GetComponent<Renderer>();
            if (br != null)
                br.sharedMaterial = GetSolidMaterial(ref _bodyMat, "Y4NGZ_FlareBody", new Color(0.76f, 0.07f, 0.06f), 0.25f, Color.black);

            // Rear dark plastic base cap
            GameObject cap = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            cap.name = "Cap";
            UnityEngine.Object.DestroyImmediate(cap.GetComponent<Collider>());
            cap.transform.SetParent(root.transform, false);
            cap.transform.localPosition = new Vector3(0f, 0f, -0.105f);
            cap.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            cap.transform.localScale = new Vector3(0.042f, 0.022f, 0.042f);
            Renderer cr = cap.GetComponent<Renderer>();
            if (cr != null)
                cr.sharedMaterial = GetSolidMaterial(ref _capMat, "Y4NGZ_FlareCap", new Color(0.12f, 0.12f, 0.13f), 0.45f, Color.black);

            // Ignited emissive magnesium tip
            GameObject tip = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            tip.name = "GlowingTip";
            UnityEngine.Object.DestroyImmediate(tip.GetComponent<Collider>());
            tip.transform.SetParent(root.transform, false);
            tip.transform.localPosition = new Vector3(0f, 0f, 0.118f);
            tip.transform.localScale = new Vector3(0.036f, 0.036f, 0.036f);
            Renderer tr = tip.GetComponent<Renderer>();
            if (tr != null)
                tr.sharedMaterial = GetSolidMaterial(ref _tipGlowMat, "Y4NGZ_FlareTip", new Color(1f, 0.2f, 0.12f), 0.1f, new Color(5f, 0.45f, 0.25f));

            if (parent != null)
                SetLayerRecursive(root.transform, parent.gameObject.layer);
            return root;
        }

        private static GameObject LoadWorldPrefab()
        {
            if (_worldPrefab != null)
                return _worldPrefab;
            if (_searched)
                return null;
            _searched = true;

            try
            {
                string path = Path.Combine(
                    Path.GetDirectoryName(typeof(Plugin).Assembly.Location) ?? string.Empty, BundleFileName);
                if (BundleFiles.FindOrLoad(path, out _bundle) != BundleSource.NoFile && _bundle != null)
                    _worldPrefab = _bundle.LoadAsset<GameObject>(WorldPrefabName);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("[Flare] loading world bundle failed (using procedural flare): " + e.Message);
            }
            return _worldPrefab;
        }

        private static Material GetSolidMaterial(ref Material cache, string name, Color albedo, float smoothness, Color emissive)
        {
            if (cache != null)
                return cache;
            Shader shader = Shader.Find("HDRP/Lit") ?? Shader.Find("Standard");
            if (shader == null)
                return null;
            var mat = new Material(shader) { name = name, hideFlags = HideFlags.HideAndDontSave };
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", albedo);
            if (mat.HasProperty("_Color")) mat.SetColor("_Color", albedo);
            if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", smoothness);
            if (emissive.maxColorComponent > 0.01f)
            {
                if (mat.HasProperty("_EmissiveColor")) mat.SetColor("_EmissiveColor", emissive);
                if (mat.HasProperty("_EmissionColor")) mat.SetColor("_EmissionColor", emissive);
                mat.EnableKeyword("_EMISSION");
            }
            cache = mat;
            return cache;
        }

        private static Material GetSparkMaterial()
        {
            if (_sparkMat != null) return _sparkMat;
            _sparkMat = BuildParticleMaterial("Y4NGZ_FlareSparkMat", new Color(3.2f, 0.45f, 0.25f, 1f), additive: true);
            return _sparkMat;
        }

        private static Material GetSmokeMaterial()
        {
            if (_smokeMat != null) return _smokeMat;
            _smokeMat = BuildParticleMaterial("Y4NGZ_FlareSmokeMat", new Color(0.95f, 0.22f, 0.16f, 0.45f), additive: false);
            return _smokeMat;
        }

        private static Material BuildParticleMaterial(string name, Color color, bool additive)
        {
            return WeaponVfxRuntimeAssets.CreateUnlitParticleMaterial(name, GetSoftTexture(), color, additive);
        }

        private static Texture2D GetSoftTexture()
        {
            if (_softTex != null) return _softTex;
            const int sz = 64;
            var tex = new Texture2D(sz, sz, TextureFormat.RGBA32, false)
            {
                name = "Y4NGZ_FlareSoftSprite",
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
            };
            var px = new Color32[sz * sz];
            float c = (sz - 1) * 0.5f;
            for (int y = 0; y < sz; y++)
            {
                for (int x = 0; x < sz; x++)
                {
                    float d = Mathf.Sqrt((x - c) * (x - c) + (y - c) * (y - c)) / c;
                    float t = Mathf.Clamp01(1f - d);
                    float a = t * t * (3f - 2f * t);
                    px[y * sz + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(a * 255f));
                }
            }
            tex.SetPixels32(px);
            tex.Apply(false, true);
            _softTex = tex;
            return _softTex;
        }

        private static void SetLayerRecursive(Transform t, int layer)
        {
            t.gameObject.layer = layer;
            for (int i = 0; i < t.childCount; i++)
                SetLayerRecursive(t.GetChild(i), layer);
        }

        /// <summary>Subtle magnesium flicker on the flare's red HDRP light.</summary>
        private sealed class FlareLightFlicker : MonoBehaviour
        {
            private Light _light;
            private HDAdditionalLightData _hd;
            private float _seed;

            internal void Initialize(Light light, HDAdditionalLightData hd)
            {
                _light = light;
                _hd = hd;
                _seed = UnityEngine.Random.Range(0f, 100f);
            }

            private void Update()
            {
                if (_light == null || !_light.enabled)
                    return;
                float n = Mathf.PerlinNoise(_seed, Time.time * 14f);
                float mult = 0.86f + n * 0.28f;
                if (_hd != null)
                    _hd.intensity = 2200f * mult;
                else
                    _light.intensity = 12f * mult;
            }
        }
    }
}
