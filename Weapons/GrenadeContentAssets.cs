using System;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Shared hand-grenade prop/audio loaded from the retarget interaction bundle.</summary>
    internal static class GrenadeContentAssets
    {
        internal const string BundleFileName =
            "y4ngz-upgrades-grenade-playeranimations.animationbundle";
        internal const string BundleInternalName =
            "y4ngzupgrades-grenade-playeranimations";
        internal const string PropPrefabName = "Y4NGZ_Grenade_Prop";

        /// <summary>The grenade at its real size (75 x 95 x 65 mm, fuze +Y, pivot at the body's
        /// centre, no collider): the third-person hand prop (#675 W8-T).</summary>
        internal const string WorldPrefabName = "BA_Grenade_World";

        private static AssetBundle _bundle;
        private static GameObject _propPrefab;
        private static GameObject _worldPrefab;
        private static AudioClip _pinSound;
        private static AudioClip _throwSound;

        internal static GameObject LoadPropPrefab()
        {
            if (_propPrefab != null)
                return _propPrefab;
            AssetBundle bundle = GetOrLoadBundle();
            if (bundle == null)
                return null;
            _propPrefab = bundle.LoadAsset<GameObject>(PropPrefabName);
            return _propPrefab;
        }

        internal static GameObject LoadWorldPrefab()
        {
            if (_worldPrefab == null)
                _worldPrefab = GetOrLoadBundle()?.LoadAsset<GameObject>(WorldPrefabName);
            return _worldPrefab;
        }

        internal static AudioClip LoadPinSound()
        {
            if (_pinSound == null)
                _pinSound = GetOrLoadBundle()?.LoadAsset<AudioClip>("S_Grenade_Pull_Pin");
            return _pinSound;
        }

        internal static AudioClip LoadThrowSound()
        {
            if (_throwSound == null)
                _throwSound = GetOrLoadBundle()?.LoadAsset<AudioClip>("S_Grenade_Throw");
            return _throwSound;
        }

        internal static GameObject CreateVisual(Transform parent) =>
            InstantiateVisual(LoadPropPrefab(), parent, "Y4NGZ_GrenadeVisual");

        /// <summary>A world-size copy of <see cref="WorldPrefabName"/> under <paramref name="parent"/>,
        /// stripped like <see cref="CreateVisual"/>.</summary>
        internal static GameObject CreateWorldVisual(Transform parent) =>
            InstantiateVisual(LoadWorldPrefab(), parent, "Y4NGZ_GrenadeWorldVisual");

        private static GameObject InstantiateVisual(GameObject prefab, Transform parent, string name)
        {
            if (prefab == null || parent == null)
                return null;

            GameObject visual = UnityEngine.Object.Instantiate(prefab, parent, false);
            visual.name = name;
            visual.SetActive(true);
            foreach (Collider collider in visual.GetComponentsInChildren<Collider>(true))
                UnityEngine.Object.Destroy(collider);
            foreach (Rigidbody rigidbody in visual.GetComponentsInChildren<Rigidbody>(true))
                UnityEngine.Object.Destroy(rigidbody);
            foreach (AudioSource source in visual.GetComponentsInChildren<AudioSource>(true))
                UnityEngine.Object.Destroy(source);
            SetLayerRecursive(visual.transform, parent.gameObject.layer);
            return visual;
        }

        private static AssetBundle GetOrLoadBundle()
        {
            if (_bundle != null)
                return _bundle;

            foreach (AssetBundle loaded in AssetBundle.GetAllLoadedAssetBundles())
            {
                if (loaded != null &&
                    string.Equals(
                        loaded.name,
                        BundleInternalName,
                        StringComparison.OrdinalIgnoreCase))
                {
                    _bundle = loaded;
                    return _bundle;
                }
            }

            string directory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            string path = string.IsNullOrEmpty(directory)
                ? null
                : Path.Combine(directory, BundleFileName);
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return null;

            _bundle = AssetBundle.LoadFromFile(path);
            if (_bundle == null)
                Plugin.Log?.LogError("[Grenade] failed to load content bundle: " + path);
            return _bundle;
        }

        private static void SetLayerRecursive(Transform root, int layer)
        {
            if (root == null)
                return;
            root.gameObject.layer = layer;
            for (int i = 0; i < root.childCount; i++)
                SetLayerRecursive(root.GetChild(i), layer);
        }
    }
}
