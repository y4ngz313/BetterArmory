using System;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Consumer-owned flamethrower prop bundle plus vanilla RadMech stream assets.</summary>
    internal static class FlamethrowerContentAssets
    {
        internal const string BundleFileName = "y4ngz-interactions-flamethrower-iktargets.animationbundle";
        // Unity reports the AssetBundleBuild.assetBundleName used for this clip/prop pack.
        // This must match clipPack.bundleInternalName so the consumer and Interactions reuse
        // one loaded bundle instead of a second LoadFromFile call failing at runtime.
        internal const string BundleInternalName = "y4ngz-interactions-flamethrower-iktargets.animationbundle";
        internal const string PropPrefabName = "Y4NGZ_FPSFlamethrowerProp";
        internal const string MuzzleName = "Y4NGZ_FlamethrowerMuzzle";

        private static AssetBundle _bundle;
        private static GameObject _propPrefab;
        private static Material _runtimeWeaponMaterial;
        private static GameObject _vanillaStreamPrefab;
        private static AudioClip _vanillaLoopClip;
        private static float _nextVanillaAssetSearchTime;
        private static bool _missingParticleLogged;
        private static bool _missingAudioLogged;

        internal static GameObject LoadPropPrefab()
        {
            if (_propPrefab != null)
                return _propPrefab;

            AssetBundle bundle = GetOrLoadBundle();
            if (bundle == null)
                return null;

            _propPrefab = bundle.LoadAsset<GameObject>(PropPrefabName);
            if (_propPrefab == null)
                Plugin.Log?.LogError("[Flamethrower] consumer prop missing from " + BundleFileName + ".");
            return _propPrefab;
        }

        internal static Material LoadRuntimeWeaponMaterial()
        {
            if (_runtimeWeaponMaterial != null)
                return _runtimeWeaponMaterial;

            GameObject prefab = LoadPropPrefab();
            Renderer sourceRenderer = prefab != null ? prefab.GetComponentInChildren<Renderer>(true) : null;
            Material source = sourceRenderer != null ? sourceRenderer.sharedMaterial : null;
            Shader shader = Shader.Find("HDRP/Lit")
                ?? Shader.Find("Universal Render Pipeline/Lit")
                ?? Shader.Find("Standard");
            if (shader == null)
            {
                Plugin.Log?.LogError("[Flamethrower] no supported runtime shader was found for the weapon model.");
                return null;
            }

            _runtimeWeaponMaterial = new Material(shader)
            {
                name = "Y4NGZ_Flamethrower_RuntimeMaterial",
                hideFlags = HideFlags.HideAndDontSave
            };

            Texture baseColor = GetTexture(source, "_BaseColorMap", "_MainTex");
            Texture normal = GetTexture(source, "_NormalMap", "_BumpMap");
            Texture mask = GetTexture(source, "_MaskMap", "_MetallicGlossMap");
            SetTexture(_runtimeWeaponMaterial, baseColor, "_BaseColorMap", "_MainTex");
            SetTexture(_runtimeWeaponMaterial, normal, "_NormalMap", "_BumpMap");
            SetTexture(_runtimeWeaponMaterial, mask, "_MaskMap", "_MetallicGlossMap");
            if (normal != null)
                _runtimeWeaponMaterial.EnableKeyword("_NORMALMAP");
            if (_runtimeWeaponMaterial.HasProperty("_BaseColor"))
                _runtimeWeaponMaterial.SetColor("_BaseColor", Color.white);
            if (_runtimeWeaponMaterial.HasProperty("_Color"))
                _runtimeWeaponMaterial.SetColor("_Color", Color.white);
            if (_runtimeWeaponMaterial.HasProperty("_Metallic"))
                _runtimeWeaponMaterial.SetFloat("_Metallic", 0.2f);
            if (_runtimeWeaponMaterial.HasProperty("_Smoothness"))
                _runtimeWeaponMaterial.SetFloat("_Smoothness", 0.35f);

            Plugin.Log?.LogInfo(
                "[Flamethrower] built runtime weapon material with shader '" + shader.name +
                "' (baseColor=" + (baseColor != null) + ", normal=" + (normal != null) +
                ", mask=" + (mask != null) + ").");
            return _runtimeWeaponMaterial;
        }

        internal static void ApplyRuntimeWeaponMaterial(GameObject prop)
        {
            Material material = LoadRuntimeWeaponMaterial();
            if (prop == null || material == null)
                return;
            foreach (Renderer renderer in prop.GetComponentsInChildren<Renderer>(true))
                renderer.sharedMaterial = material;
        }

        private static Texture GetTexture(Material material, params string[] names)
        {
            if (material == null)
                return null;
            foreach (string name in names)
            {
                if (material.HasProperty(name))
                {
                    Texture texture = material.GetTexture(name);
                    if (texture != null)
                        return texture;
                }
            }
            return null;
        }

        private static void SetTexture(Material material, Texture texture, params string[] names)
        {
            if (material == null || texture == null)
                return;
            foreach (string name in names)
                if (material.HasProperty(name))
                    material.SetTexture(name, texture);
        }

        internal static GameObject CreateStreamObject(Transform muzzle)
        {
            if (muzzle == null)
                return null;

            ResolveVanillaAssets();
            GameObject stream;
            if (_vanillaStreamPrefab != null)
            {
                stream = UnityEngine.Object.Instantiate(_vanillaStreamPrefab, muzzle, false);
                stream.name = "Y4NGZ_RadMechBlueFlamethrowerParticle";
            }
            else
            {
                stream = CreateBlueFallback(muzzle);
            }

            stream.transform.localPosition = Vector3.zero;
            stream.transform.localRotation = Quaternion.identity;
            stream.SetActive(false);
            return stream;
        }

        internal static AudioClip LoadLoopClip()
        {
            ResolveVanillaAssets();
            return _vanillaLoopClip;
        }

        private static AssetBundle GetOrLoadBundle()
        {
            if (_bundle != null)
                return _bundle;

            foreach (AssetBundle loaded in AssetBundle.GetAllLoadedAssetBundles())
            {
                if (loaded != null && string.Equals(
                        loaded.name, BundleInternalName, StringComparison.OrdinalIgnoreCase))
                {
                    _bundle = loaded;
                    return _bundle;
                }
            }

            string dllDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            string path = string.IsNullOrEmpty(dllDir) ? null : Path.Combine(dllDir, BundleFileName);
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                Plugin.Log?.LogError("[Flamethrower] consumer bundle missing: " + path);
                return null;
            }

            _bundle = AssetBundle.LoadFromFile(path);
            if (_bundle == null)
                Plugin.Log?.LogError("[Flamethrower] failed to load consumer bundle: " + path);
            return _bundle;
        }

        private static void ResolveVanillaAssets()
        {
            if (_vanillaStreamPrefab != null && _vanillaLoopClip != null)
                return;
            if (Time.unscaledTime < _nextVanillaAssetSearchTime)
                return;
            _nextVanillaAssetSearchTime = Time.unscaledTime + 2f;

            if (_vanillaStreamPrefab == null)
            {
                ParticleSystem best = null;
                foreach (ParticleSystem particle in Resources.FindObjectsOfTypeAll<ParticleSystem>())
                {
                    if (particle == null || !string.Equals(
                            particle.name, "FlamethrowerParticle", StringComparison.OrdinalIgnoreCase))
                        continue;
                    best = particle;
                    if (particle.GetComponentsInChildren<ParticleSystem>(true).Length > 1)
                        break;
                }

                if (best != null)
                {
                    _vanillaStreamPrefab = best.gameObject;
                    Plugin.Log?.LogInfo(
                        "[Flamethrower] resolved vanilla RadMech FlamethrowerParticle hierarchy (children=" +
                        best.GetComponentsInChildren<ParticleSystem>(true).Length + ").");
                }
                else if (!_missingParticleLogged)
                {
                    _missingParticleLogged = true;
                    Plugin.Log?.LogWarning(
                        "[Flamethrower] vanilla RadMech FlamethrowerParticle is not loaded yet; using a blue fallback and retrying.");
                }
            }

            if (_vanillaLoopClip == null)
            {
                _vanillaLoopClip = Resources.FindObjectsOfTypeAll<AudioClip>()
                    .FirstOrDefault(clip => clip != null &&
                        (string.Equals(clip.name, "Flamethrower", StringComparison.OrdinalIgnoreCase) ||
                         clip.name.IndexOf("Flamethrower", StringComparison.OrdinalIgnoreCase) >= 0));
                if (_vanillaLoopClip == null && !_missingAudioLogged)
                {
                    _missingAudioLogged = true;
                    Plugin.Log?.LogWarning("[Flamethrower] vanilla Flamethrower.ogg is not loaded yet; retrying.");
                }
            }
        }

        private static GameObject CreateBlueFallback(Transform muzzle)
        {
            var root = new GameObject("Y4NGZ_BlueFlameFallback");
            root.transform.SetParent(muzzle, false);
            ParticleSystem ps = root.AddComponent<ParticleSystem>();
            ParticleSystem.MainModule main = ps.main;
            main.loop = true;
            main.startLifetime = new ParticleSystem.MinMaxCurve(0.18f, 0.35f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(8f, 14f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.12f, 0.28f);
            main.startColor = new ParticleSystem.MinMaxGradient(
                new Color(0.18f, 0.55f, 1f, 0.9f), new Color(0.62f, 0.9f, 1f, 0.55f));
            ParticleSystem.EmissionModule emission = ps.emission;
            emission.rateOverTime = 110f;
            ParticleSystem.ShapeModule shape = ps.shape;
            shape.shapeType = ParticleSystemShapeType.Cone;
            shape.angle = 5f;
            shape.radius = 0.05f;
            ParticleSystemRenderer renderer = ps.GetComponent<ParticleSystemRenderer>();
            Shader shader = Shader.Find("Particles/Standard Unlit") ?? Shader.Find("Legacy Shaders/Particles/Additive");
            if (shader != null)
            {
                var material = new Material(shader)
                {
                    name = "Y4NGZ_BlueFlameMaterial_Fallback",
                    hideFlags = HideFlags.HideAndDontSave
                };
                if (material.HasProperty("_Color"))
                    material.SetColor("_Color", new Color(0.2f, 0.6f, 1f, 0.75f));
                renderer.sharedMaterial = material;
            }
            return root;
        }
    }
}
