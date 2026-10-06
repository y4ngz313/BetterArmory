using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Loads and caches the 47 compiled AudioClips in the dedicated impact-audio bundle.</summary>
    internal static class WeaponImpactAudioRuntimeAssets
    {
        /// <summary>
        /// <c>.armorybundle</c>, deliberately not <c>.lethalbundle</c> (#292 — do not rename back).
        /// LethalLevelLoader async-loads every <c>*.lethalbundle</c> under <c>plugins/</c> at
        /// chainloader time whether or not it holds LLL content; this bundle holds none, and the
        /// double load against our own synchronous load produced duplicate-AssetBundle errors plus,
        /// with DiFFoZ Faster Load, a second-boot main-menu softlock (Y4NGZCompany-public #2).
        /// </summary>
        internal const string BundleName = "y4ngz-upgrades-impactaudio.armorybundle";
        internal const int RequiredClipCount = 47;

        private static readonly Dictionary<WeaponImpactSoundFamily, AudioClip[]> FamilyCache =
            new Dictionary<WeaponImpactSoundFamily, AudioClip[]>();
        private static readonly Dictionary<WeaponImpactSoundFamily, int> LastVariant =
            new Dictionary<WeaponImpactSoundFamily, int>();

        private static AssetBundle _bundle;
        private static bool _loadAttempted;
        private static string _bundleSource;

        internal static void Prewarm()
        {
            if (!EnsureBundleLoaded())
                return;

            int loaded = 0;
            foreach (WeaponImpactSoundFamily family in WeaponImpactAudioModel.Families)
                loaded += FamilyFor(family).Length;

            if (loaded == RequiredClipCount)
            {
                Plugin.Log?.LogInfo(
                    $"[Y4NGZImpactAudio] Prewarmed {loaded}/{RequiredClipCount} authored clips " +
                    $"from {_bundleSource ?? _bundle.name}.");
            }
            else
            {
                Plugin.Log?.LogWarning(
                    $"[Y4NGZImpactAudio] Prewarmed only {loaded}/{RequiredClipCount} authored clips " +
                    $"from {_bundleSource ?? _bundle.name}; missing families will use vanilla/general fallback.");
            }
        }

        internal static bool TrySelectClip(WeaponImpactSoundFamily family, out AudioClip clip)
        {
            clip = null;
            AudioClip[] pool = FamilyFor(family);
            if (pool.Length == 0)
                return false;

            int previous = LastVariant.TryGetValue(family, out int index) ? index : -1;
            int entropy = Random.Range(0, int.MaxValue);
            int selected = WeaponImpactAudioModel.ChooseNonRepeatingIndex(pool.Length, previous, entropy);
            if (selected < 0)
                return false;

            LastVariant[family] = selected;
            clip = pool[selected];
            return clip != null;
        }

        internal static void ResetSelections()
        {
            LastVariant.Clear();
        }

        private static AudioClip[] FamilyFor(WeaponImpactSoundFamily family)
        {
            if (FamilyCache.TryGetValue(family, out AudioClip[] cached))
                return cached;

            if (!EnsureBundleLoaded())
                return System.Array.Empty<AudioClip>();

            int expected = WeaponImpactAudioModel.VariantCount(family);
            var clips = new List<AudioClip>(expected);
            for (int i = 0; i < expected; i++)
            {
                string address = WeaponImpactAudioModel.AddressFor(family, i);
                AudioClip loaded = _bundle.LoadAsset<AudioClip>(address);
                if (loaded == null)
                {
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZImpactAudio] Authored clip '{address}' is missing from {BundleName}.");
                    continue;
                }

                // Import settings already request preload + DecompressOnLoad. Touch every clip at
                // StartGame as well so the first trigger pull cannot inherit deferred bundle work.
                loaded.LoadAudioData();
                clips.Add(loaded);
            }

            AudioClip[] pool = clips.ToArray();
            FamilyCache[family] = pool;
            return pool;
        }

        private static bool EnsureBundleLoaded()
        {
            if (_loadAttempted)
                return _bundle != null;

            _loadAttempted = true;
            string sentinel = WeaponImpactAudioModel.AddressFor(WeaponImpactSoundFamily.Concrete, 0);

            // Since the #292 rename to .armorybundle nothing else opens this file, so the loose
            // LoadFromFile below is the normal route. The already-loaded probe is kept because it is
            // cheap and because it makes a re-entrant load a no-op rather than a duplicate.
            foreach (AssetBundle loaded in AssetBundle.GetAllLoadedAssetBundles())
            {
                // LoadAsset on a streamed scene bundle throws (BetterArmory-public #1), and after a
                // lobby cycle LethalLevelLoader keeps moon scene bundles in this list.
                if (loaded == null || loaded.isStreamedSceneAssetBundle)
                    continue;

                AudioClip probe;
                try
                {
                    probe = loaded.LoadAsset<AudioClip>(sentinel);
                }
                catch (System.Exception)
                {
                    // Foreign bundle in an unknown state — a probe miss, not an error.
                    continue;
                }

                if (probe == null)
                    continue;

                _bundle = loaded;
                _bundleSource = "already-loaded:" + loaded.name;
                break;
            }

            if (_bundle == null)
            {
                string dllDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                string bundlePath = Path.Combine(dllDir ?? string.Empty, BundleName);
                if (File.Exists(bundlePath))
                {
                    _bundle = AssetBundle.LoadFromFile(bundlePath);
                    if (_bundle != null)
                        _bundleSource = "LoadFromFile:" + _bundle.name;
                    else
                        Plugin.Log?.LogWarning(
                            $"[Y4NGZImpactAudio] Failed to load {bundlePath}; using vanilla impact clips.");
                }
                else
                {
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZImpactAudio] Bundle not found at {bundlePath}; using vanilla impact clips.");
                }
            }

            return _bundle != null;
        }
    }
}
