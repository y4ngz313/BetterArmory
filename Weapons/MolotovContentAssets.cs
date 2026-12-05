using System;
using System.IO;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The molotov's bundled content: the hand prop, the off-hand lighter, the world bottle,
    /// its first-person clips and the throw manifest's lighter mount, all loaded by name from the
    /// molotov throw bundle shipped next to the DLL. Sounds come from <see cref="FireAudioAssets"/>.
    /// A missing bundle, manifest or
    /// asset degrades to null with ONE Warning per miss for the session (a clip's miss is the
    /// throw's own error line), never an exception and never a line per call.
    ///
    /// The Interactions library opens the same bundle from the manifest, and Unity refuses a second
    /// load of one bundle, so <see cref="GetOrLoadBundle"/> first reuses a loaded bundle named like
    /// the manifest's <c>bundleInternalName</c> (or the file) or carrying the world prefab — the
    /// pattern of <see cref="GrenadeContentAssets"/>.
    /// </summary>
    internal static class MolotovContentAssets
    {
        internal const string BundleFileName = "ba-molotov-throw.animationbundle";
        internal const string ManifestFileName = "ba-molotov-livebody.manifest.json";
        internal const string InteractionId = "y4ngz.molotov.throw";
        internal const string PropPrefabName = "Y4NGZ_Molotov_Prop";
        internal const string LighterPrefabName = "Y4NGZ_Lighter_Prop";
        internal const string WorldPrefabName = "BA_Molotov_World";
        internal const string DefaultLighterAttachBone = "hand.L";

        private const string LogPrefix = "[Molotov] ";
        // A bundle nobody has loaded yet is looked for again at most this often, silently.
        private const float BundleRetrySeconds = 5f;

        private static AssetBundle _bundle;
        private static float _nextBundleSearchAt;
        private static bool _bundleMissingLogged;

        private static bool _manifestRead;
        private static ManifestFile _manifest;

        private static AssetSlot<GameObject> _propPrefab;
        private static AssetSlot<GameObject> _lighterPrefab;
        private static AssetSlot<GameObject> _worldPrefab;

        internal static GameObject LoadPropPrefab() => Load(ref _propPrefab, PropPrefabName);

        /// <summary>The off-hand lighter: the manifest's <c>lighterProp.prefabName</c>, else
        /// <see cref="LighterPrefabName"/>.</summary>
        internal static GameObject LoadLighterPrefab() => Load(ref _lighterPrefab, ResolveLighterPrefabName());

        internal static GameObject LoadWorldPrefab() => Load(ref _worldPrefab, WorldPrefabName);

        internal static AudioClip LoadLighterSound() => FireAudioAssets.Get("molotov_lighter");

        internal static AudioClip LoadIgniteSound() => FireAudioAssets.Get("molotov_rag_ignite");

        internal static AudioClip LoadThrowSound() => FireAudioAssets.Get("molotov_throw");

        internal static AudioClip LoadShatterSound() => FireAudioAssets.Get("molotov_shatter");

        /// <summary>
        /// A first-person clip by name (the manifest's <c>firstPersonClips</c>), read once per
        /// manifest load for its length. Null on a miss, without a warning: the throw logs the one
        /// error for the missing clip and falls back to the vanilla throw. A lookup that throws logs one
        /// Warning per clip with the cause, which that error does not carry.
        /// </summary>
        internal static AnimationClip LoadAnimationClip(string clipName)
        {
            AssetBundle bundle = string.IsNullOrEmpty(clipName) ? null : GetOrLoadBundle();
            if (bundle == null)
                return null;
            try
            {
                return bundle.LoadAsset<AnimationClip>(clipName);
            }
            catch (Exception e)
            {
                if (LogGate.Once("BetterArmory.Molotov.clip:" + clipName, LogScope.Session))
                {
                    Plugin.Log?.LogWarning(
                        "[BetterArmory.Molotov] loading animation clip '" + clipName + "' from bundle '" + bundle.name +
                        "' threw: " + e.Message + "; the throw falls back to the vanilla throw; check the bundle " +
                        BundleFileName + ".");
                }

                return null;
            }
        }

        /// <summary>
        /// A colliderless, silent copy of the world bottle under <paramref name="parent"/>, on the
        /// parent's layer; null when the prefab is unavailable (the caller picks a fallback). The
        /// copy's colliders and rigidbodies go at once, not at the end of the frame, so none of them
        /// joins the thrown body's compound collider for its first physics step.
        /// </summary>
        internal static GameObject CreateWorldVisual(Transform parent)
        {
            GameObject prefab = LoadWorldPrefab();
            if (prefab == null || parent == null)
                return null;

            GameObject visual = UnityEngine.Object.Instantiate(prefab, parent, false);
            visual.name = "Y4NGZ_MolotovVisual";
            visual.SetActive(true);
            foreach (Collider collider in visual.GetComponentsInChildren<Collider>(true))
                UnityEngine.Object.DestroyImmediate(collider);
            foreach (Rigidbody rigidbody in visual.GetComponentsInChildren<Rigidbody>(true))
                UnityEngine.Object.DestroyImmediate(rigidbody);
            foreach (AudioSource source in visual.GetComponentsInChildren<AudioSource>(true))
                UnityEngine.Object.Destroy(source);
            SetLayerRecursive(visual.transform, parent.gameObject.layer);
            return visual;
        }

        /// <summary>
        /// The manifest's <c>lighterProp</c> mount, as the Interactions library reads a body prop:
        /// the bone (default <see cref="DefaultLighterAttachBone"/>), local pose and uniform scale.
        /// False when the manifest is missing or its <c>lighterProp</c> is absent or disabled.
        /// </summary>
        internal static bool TryGetLighterSpec(out LighterSpec spec)
        {
            ManifestFile manifest = ReadManifest();
            ManifestLighterProp lighter = manifest != null ? manifest.lighterProp : null;
            if (lighter == null || !lighter.enabled)
            {
                spec = default;
                return false;
            }

            spec = new LighterSpec(
                ResolveLighterPrefabName(),
                string.IsNullOrEmpty(lighter.attachBone) ? DefaultLighterAttachBone : lighter.attachBone,
                lighter.localPosition,
                lighter.localEulerAngles,
                lighter.localScale);
            return true;
        }

        /// <summary>One cached lookup by name, with one warning per missing asset.</summary>
        private static T Load<T>(ref AssetSlot<T> slot, string assetName)
            where T : UnityEngine.Object
        {
            if (slot.Asset != null)
                return slot.Asset;

            AssetBundle bundle = GetOrLoadBundle();
            if (bundle == null)
                return null;
            // One lookup per bundle instance: a name the bundle lacks is not asked for again.
            if (ReferenceEquals(slot.SearchedIn, bundle))
                return null;

            slot.SearchedIn = bundle;
            try
            {
                slot.Asset = bundle.LoadAsset<T>(assetName);
            }
            catch (Exception e)
            {
                slot.Asset = null;
                Plugin.Log?.LogWarning(LogPrefix + "loading '" + assetName + "' threw: " + e.Message);
                slot.Warned = true;
            }

            if (slot.Asset == null && !slot.Warned)
            {
                slot.Warned = true;
                Plugin.Log?.LogWarning(
                    LogPrefix + "bundle '" + bundle.name + "' has no " + typeof(T).Name + " '" + assetName +
                    "'; the molotov uses its fallback for it.");
            }

            return slot.Asset;
        }

        private static AssetBundle GetOrLoadBundle()
        {
            if (_bundle != null)
                return _bundle;
            if (Time.unscaledTime < _nextBundleSearchAt)
                return null;
            _nextBundleSearchAt = Time.unscaledTime + BundleRetrySeconds;

            ManifestFile manifest = ReadManifest();
            string internalName = manifest != null ? manifest.bundleInternalName : null;
            string fileName = manifest != null && manifest.body != null &&
                              !string.IsNullOrEmpty(manifest.body.bundleFileName)
                ? manifest.body.bundleFileName
                : BundleFileName;

            try
            {
                foreach (AssetBundle loaded in AssetBundle.GetAllLoadedAssetBundles())
                {
                    if (loaded == null)
                        continue;
                    if ((!string.IsNullOrEmpty(internalName) &&
                         string.Equals(loaded.name, internalName, StringComparison.OrdinalIgnoreCase)) ||
                        string.Equals(loaded.name, fileName, StringComparison.OrdinalIgnoreCase) ||
                        loaded.Contains(WorldPrefabName))
                    {
                        _bundle = loaded;
                        return _bundle;
                    }
                }

                string path = Path.Combine(PluginDirectory(), fileName);
                if (!File.Exists(path))
                {
                    WarnBundleMissingOnce("not found: " + path);
                    return null;
                }

                _bundle = AssetBundle.LoadFromFile(path);
                if (_bundle == null)
                    WarnBundleMissingOnce("failed to load: " + path);
            }
            catch (Exception e)
            {
                _bundle = null;
                WarnBundleMissingOnce("load threw: " + e.Message);
            }

            return _bundle;
        }

        private static ManifestFile ReadManifest()
        {
            if (_manifestRead)
                return _manifest;
            _manifestRead = true;

            string path = Path.Combine(PluginDirectory(), ManifestFileName);
            try
            {
                if (!File.Exists(path))
                {
                    Plugin.Log?.LogWarning(
                        LogPrefix + "throw manifest not found: " + path + "; default bundle name in use, no lighter.");
                    return null;
                }

                _manifest = JsonUtility.FromJson<ManifestFile>(File.ReadAllText(path));
                if (_manifest == null)
                    Plugin.Log?.LogWarning(LogPrefix + "throw manifest is empty: " + path);
            }
            catch (Exception e)
            {
                _manifest = null;
                Plugin.Log?.LogWarning(LogPrefix + "throw manifest unreadable: " + path + " (" + e.Message + ")");
            }

            return _manifest;
        }

        private static void WarnBundleMissingOnce(string detail)
        {
            if (_bundleMissingLogged)
                return;
            _bundleMissingLogged = true;
            Plugin.Log?.LogWarning(
                LogPrefix + "content bundle " + detail + "; the molotov uses the fallback bottle.");
        }

        private static string PluginDirectory()
        {
            return Path.GetDirectoryName(typeof(Plugin).Assembly.Location) ?? string.Empty;
        }

        private static string ResolveLighterPrefabName()
        {
            ManifestFile manifest = ReadManifest();
            return manifest != null && manifest.lighterProp != null &&
                   !string.IsNullOrEmpty(manifest.lighterProp.prefabName)
                ? manifest.lighterProp.prefabName
                : LighterPrefabName;
        }

        private static void SetLayerRecursive(Transform root, int layer)
        {
            if (root == null)
                return;
            root.gameObject.layer = layer;
            for (int i = 0; i < root.childCount; i++)
                SetLayerRecursive(root.GetChild(i), layer);
        }

        /// <summary>One cached asset and the bundle it was last looked up in.</summary>
        private struct AssetSlot<T> where T : UnityEngine.Object
        {
            internal T Asset;
            internal AssetBundle SearchedIn;
            internal bool Warned;
        }

        /// <summary>The off-hand lighter's mount, read from the manifest's <c>lighterProp</c>.</summary>
        internal readonly struct LighterSpec
        {
            internal readonly string PrefabName;
            internal readonly string AttachBone;
            internal readonly Vector3 LocalPosition;
            internal readonly Vector3 LocalEulerAngles;
            internal readonly float LocalScale;

            internal LighterSpec(
                string prefabName,
                string attachBone,
                Vector3 localPosition,
                Vector3 localEulerAngles,
                float localScale)
            {
                PrefabName = prefabName;
                AttachBone = attachBone;
                LocalPosition = localPosition;
                LocalEulerAngles = localEulerAngles;
                LocalScale = localScale;
            }
        }

        // Populated by JsonUtility from the throw manifest; absent fields keep these defaults.
        [Serializable]
        private sealed class ManifestFile
        {
            public string bundleInternalName = string.Empty;
            public ManifestLighterProp lighterProp = new ManifestLighterProp();
            public ManifestBody body = new ManifestBody();
        }

        [Serializable]
        private sealed class ManifestLighterProp
        {
            public bool enabled = false;
            public string prefabName = string.Empty;
            public string attachBone = string.Empty;
            public Vector3 localPosition = Vector3.zero;
            public Vector3 localEulerAngles = Vector3.zero;
            public float localScale = 1f;
        }

        [Serializable]
        private sealed class ManifestBody
        {
            public string bundleFileName = string.Empty;
        }
    }
}
