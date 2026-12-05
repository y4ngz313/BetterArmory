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
        /// <c>.armorybundle</c>, deliberately not <c>.lethalbundle</c>.
        /// LethalLevelLoader async-loads every <c>*.lethalbundle</c> under <c>plugins/</c> at
        /// chainloader time whether or not it holds LLL content; this bundle holds none, and the
        /// double load against our own synchronous load produced duplicate-AssetBundle errors plus,
        /// with DiFFoZ Faster Load, a second-boot main-menu softlock.
        /// </summary>
        internal const string BundleName = "y4ngz-upgrades-impactaudio.armorybundle";
        internal const int RequiredClipCount = 47;

        private static readonly Dictionary<WeaponImpactSoundFamily, AudioClip[]> FamilyCache =
            new Dictionary<WeaponImpactSoundFamily, AudioClip[]>();
        /// <summary>Each family's clips by 0-based variant, null where the bundle lacks one.
        /// <see cref="FamilyCache"/> drops those misses to keep TrySelectClip's pool dense, so its
        /// index is not the variant; a caller that names one clip (<see cref="ClipFor"/>) reads
        /// this instead.</summary>
        private static readonly Dictionary<WeaponImpactSoundFamily, AudioClip[]> VariantCache =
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

        /// <summary>
        /// The clip whose address is exactly <c>WeaponImpactAudioModel.AddressFor(family,
        /// zeroBasedVariant)</c>, for a melee hit whose variant every peer already
        /// picked from the swing; null when the variant is out of range or the bundle lacks that
        /// clip, which the caller answers with its declared fallback. Keyed by family and variant,
        /// never by a formatted address, so a hit builds no string.
        /// </summary>
        internal static AudioClip ClipFor(WeaponImpactSoundFamily family, int zeroBasedVariant)
        {
            if (zeroBasedVariant < 0 || zeroBasedVariant >= WeaponImpactAudioModel.VariantCount(family))
                return null;

            AudioClip[] variants = VariantsFor(family);
            return variants != null ? variants[zeroBasedVariant] : null;
        }

        internal static void ResetSelections()
        {
            LastVariant.Clear();
        }

        private static AudioClip[] FamilyFor(WeaponImpactSoundFamily family)
        {
            if (FamilyCache.TryGetValue(family, out AudioClip[] cached))
                return cached;

            AudioClip[] variants = VariantsFor(family);
            if (variants == null)
                return System.Array.Empty<AudioClip>();

            var clips = new List<AudioClip>(variants.Length);
            for (int i = 0; i < variants.Length; i++)
            {
                if (variants[i] != null)
                    clips.Add(variants[i]);
            }

            AudioClip[] pool = clips.ToArray();
            FamilyCache[family] = pool;
            return pool;
        }

        /// <summary>The family's clips by 0-based variant, loaded once; null when the bundle is
        /// unavailable. A missing clip is warned about once and leaves its slot null.</summary>
        private static AudioClip[] VariantsFor(WeaponImpactSoundFamily family)
        {
            if (VariantCache.TryGetValue(family, out AudioClip[] cached))
                return cached;

            if (!EnsureBundleLoaded())
                return null;

            int expected = WeaponImpactAudioModel.VariantCount(family);
            var clips = new AudioClip[expected];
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
                clips[i] = loaded;
            }

            VariantCache[family] = clips;
            return clips;
        }

        private static bool EnsureBundleLoaded()
        {
            if (_loadAttempted)
                return _bundle != null;

            _loadAttempted = true;
            string sentinel = WeaponImpactAudioModel.AddressFor(WeaponImpactSoundFamily.Concrete, 0);

            // Nothing else opens the .armorybundle file, so the loose LoadFromFile below is the
            // normal route. The already-loaded probe is kept because it is cheap and because it
            // makes a re-entrant load a no-op rather than a duplicate.
            foreach (AssetBundle loaded in AssetBundle.GetAllLoadedAssetBundles())
            {
                // LoadAsset on a streamed scene bundle throws, and after a lobby cycle
                // LethalLevelLoader keeps moon scene bundles in this list.
                if (loaded == null || loaded.isStreamedSceneAssetBundle)
                    continue;

                AudioClip probe;
                try
                {
                    probe = loaded.LoadAsset<AudioClip>(sentinel);
                }
                catch (System.Exception)
                {
                    // Foreign bundle in an unknown state: its LoadAsset threw, which is no failure of
                    // this bundle's own load (warned about below).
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
