
using System;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Consumer-owned GrenadeLauncher prop bundle and live-game-safe material bridge.</summary>
    internal static class GrenadeLauncherContentAssets
    {
        internal const string BundleFileName =
            "y4ngz-interactions-grenadelauncher-iktargets.animationbundle";
        // Must equal the actual AssetBundle.name and clipPack.bundleInternalName so the
        // Interactions preload and this consumer reuse the same loaded instance.
        internal const string BundleInternalName =
            "y4ngz-interactions-grenadelauncher-iktargets.animationbundle";
        internal const string PropPrefabName = "Y4NGZ_FPSGrenadeLauncherProp";

        private static AssetBundle _bundle;
        private static GameObject _propPrefab;
        private static Material _runtimeMaterial;

        internal static GameObject LoadPropPrefab()
        {
            if (_propPrefab != null)
                return _propPrefab;

            AssetBundle bundle = GetOrLoadBundle();
            if (bundle == null)
                return null;

            _propPrefab = bundle.LoadAsset<GameObject>(PropPrefabName);
            if (_propPrefab == null)
                Plugin.Log?.LogError("[GrenadeLauncher] consumer prop missing from " + BundleFileName + ".");
            return _propPrefab;
        }

        internal static Material LoadRuntimeWeaponMaterial()
        {
            if (_runtimeMaterial != null)
                return _runtimeMaterial;

            GameObject prefab = LoadPropPrefab();
            Renderer sourceRenderer = prefab != null ? prefab.GetComponentInChildren<Renderer>(true) : null;
            Material source = sourceRenderer != null ? sourceRenderer.sharedMaterial : null;
            Shader shader = Shader.Find("HDRP/Lit")
                ?? Shader.Find("Universal Render Pipeline/Lit")
                ?? Shader.Find("Standard");
            if (shader == null)
            {
                Plugin.Log?.LogError("[GrenadeLauncher] no supported runtime shader was found for the weapon model.");
                return null;
            }

            _runtimeMaterial = new Material(shader)
            {
                name = "Y4NGZ_GrenadeLauncher_RuntimeMaterial",
                hideFlags = HideFlags.HideAndDontSave,
            };

            Texture baseColor = GetTexture(source, "_BaseColorMap", "_MainTex");
            Texture normal = GetTexture(source, "_NormalMap", "_BumpMap");
            Texture mask = GetTexture(source, "_MaskMap", "_MetallicGlossMap");
            SetTexture(_runtimeMaterial, baseColor, "_BaseColorMap", "_MainTex");
            SetTexture(_runtimeMaterial, normal, "_NormalMap", "_BumpMap");
            SetTexture(_runtimeMaterial, mask, "_MaskMap", "_MetallicGlossMap");
            if (normal != null)
                _runtimeMaterial.EnableKeyword("_NORMALMAP");
            if (_runtimeMaterial.HasProperty("_BaseColor"))
                _runtimeMaterial.SetColor("_BaseColor", Color.white);
            if (_runtimeMaterial.HasProperty("_Color"))
                _runtimeMaterial.SetColor("_Color", Color.white);
            if (_runtimeMaterial.HasProperty("_Metallic"))
                _runtimeMaterial.SetFloat("_Metallic", 0.35f);
            if (_runtimeMaterial.HasProperty("_Smoothness"))
                _runtimeMaterial.SetFloat("_Smoothness", 0.42f);

            Plugin.Log?.LogInfo(
                "[GrenadeLauncher] built runtime material with shader '" + shader.name +
                "' (baseColor=" + (baseColor != null) + ", normal=" + (normal != null) +
                ", mask=" + (mask != null) + ").");
            return _runtimeMaterial;
        }

        internal static void ApplyRuntimeWeaponMaterial(GameObject prop)
        {
            Material material = LoadRuntimeWeaponMaterial();
            if (prop == null || material == null)
                return;

            foreach (Renderer renderer in prop.GetComponentsInChildren<Renderer>(true))
            {
                Material[] materials = renderer.sharedMaterials;
                for (int i = 0; i < materials.Length; i++)
                    materials[i] = material;
                renderer.sharedMaterials = materials;
            }
        }

        internal static GameObject CreateProjectileVisual(Transform parent)
        {
            GameObject prefab = LoadPropPrefab();
            Transform sourceSlug = prefab != null ? FindChild(prefab.transform, "slug1") : null;
            if (sourceSlug == null || parent == null)
            {
                Plugin.Log?.LogWarning("[GrenadeLauncher] authored slug1 projectile visual is unavailable.");
                return null;
            }

            GameObject visual = UnityEngine.Object.Instantiate(sourceSlug.gameObject, parent, false);
            visual.name = "Y4NGZ_GrenadeProjectileVisual";
            visual.SetActive(true);
            visual.transform.localPosition = Vector3.zero;
            visual.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            visual.transform.localScale = Vector3.one;
            ApplyRuntimeWeaponMaterial(visual);
            SetLayerRecursive(visual.transform, parent.gameObject.layer);

            foreach (Collider collider in visual.GetComponentsInChildren<Collider>(true))
                UnityEngine.Object.Destroy(collider);
            foreach (Rigidbody rigidbody in visual.GetComponentsInChildren<Rigidbody>(true))
                UnityEngine.Object.Destroy(rigidbody);
            Animator animator = visual.GetComponent<Animator>();
            if (animator != null)
                UnityEngine.Object.Destroy(animator);

            Renderer[] renderers = visual.GetComponentsInChildren<Renderer>(true);
            if (renderers.Length > 0)
            {
                Bounds bounds = renderers[0].bounds;
                for (int i = 1; i < renderers.Length; i++)
                    bounds.Encapsulate(renderers[i].bounds);
                float longest = Mathf.Max(bounds.size.x, Mathf.Max(bounds.size.y, bounds.size.z));
                if (longest > 0.0001f)
                    visual.transform.localScale *= 0.16f / longest;

                bounds = renderers[0].bounds;
                for (int i = 1; i < renderers.Length; i++)
                    bounds.Encapsulate(renderers[i].bounds);
                visual.transform.position += parent.position - bounds.center;
            }

            return visual;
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
                Plugin.Log?.LogError("[GrenadeLauncher] consumer bundle missing: " + path);
                return null;
            }

            _bundle = AssetBundle.LoadFromFile(path);
            if (_bundle == null)
                Plugin.Log?.LogError("[GrenadeLauncher] failed to load consumer bundle: " + path);
            return _bundle;
        }

        private static Texture GetTexture(Material material, params string[] names)
        {
            if (material == null)
                return null;
            foreach (string name in names)
            {
                if (!material.HasProperty(name))
                    continue;
                Texture texture = material.GetTexture(name);
                if (texture != null)
                    return texture;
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

        private static Transform FindChild(Transform root, string name)
        {
            if (root == null)
                return null;
            if (string.Equals(root.name, name, StringComparison.OrdinalIgnoreCase))
                return root;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform match = FindChild(root.GetChild(i), name);
                if (match != null)
                    return match;
            }
            return null;
        }

        private static void SetLayerRecursive(Transform root, int layer)
        {
            root.gameObject.layer = layer;
            for (int i = 0; i < root.childCount; i++)
                SetLayerRecursive(root.GetChild(i), layer);
        }
    }
}

