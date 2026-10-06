using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Everything one native weapon ships in its world-model bundle, keyed by
    /// <see cref="WeaponConfig.Id"/>: the model prefab addressable and the authored audio slots.
    /// Mirrored from the weapon's <c>BuildY4NGZ&lt;Weapon&gt;Bundle</c> builder in the HDRP
    /// authoring project — a rename on either side drops that slot back to its fallback (vanilla
    /// audio / placeholder box), which is audible or visible but not fatal.
    /// </summary>
    internal sealed class WeaponModelAssetSet
    {
        /// <summary>Matches <see cref="WeaponConfig.Id"/>.</summary>
        public string WeaponId;

        /// <summary>The <c>.armorybundle</c> file the assets ship in. Since #292 this is the ONLY
        /// route: nothing else opens the file for us, so the <c>LoadFromFile</c> path below is the
        /// main road rather than a fallback. See the type doc for why the extension is not
        /// <c>.lethalbundle</c>.</summary>
        public string BundleName;

        /// <summary>World-model prefab addressable, or null for a weapon with no model yet.</summary>
        public string ModelAssetName;

        /// <summary>Authored fire variations, cycled by <see cref="Y4NGZWeaponBase"/>. Null/empty =
        /// the weapon has none bundled and the vanilla fallback fills the slot.</summary>
        public string[] FireClipNames;

        /// <summary>
        /// Mechanical Foley fired alongside the weapon animation, in source-event order. Delays are
        /// seconds from the shot and must stay index-aligned with <see cref="FireMechanicalClipNames"/>.
        /// This is separate from <see cref="FireClipNames"/> because the FPSAnimationPack layers the
        /// gunshot and the moving-action sounds rather than baking them into one take.
        /// </summary>
        public string[] FireMechanicalClipNames;
        public float[] FireMechanicalClipDelaySeconds;

        public string ReloadTacClipName;
        public string ReloadEmptyClipName;
        public string ReloadStageStartClipName;
        public string ReloadStageLoopClipName;
        public string ReloadStageEndClipName;
    }

    /// <summary>
    /// Loads native-weapon world models and authored audio from their <c>.armorybundle</c>s.
    ///
    /// Bundled materials are never the pack's originals: those are URP Lit and would render
    /// magenta under Lethal Company's HDRP, so each builder ports them to flat HDRP/Lit
    /// (the pack ships no textures — every map slot is empty).
    ///
    /// <b>Why <c>.armorybundle</c> and not <c>.lethalbundle</c> (#292 — do not rename back).</b>
    /// LethalLevelLoader claims the <c>.lethalbundle</c> extension: at chainloader time it async-loads
    /// EVERY file matching that glob anywhere under <c>plugins/</c>, whether or not the bundle holds
    /// LLL content — and none of Better Armory's five bundles do. That produced a same-file double
    /// load against our synchronous <c>Awake</c> load (the <c>GetAllLoadedAssetBundles</c> guard
    /// cannot see an LLL load still in flight), which Unity rejects as a duplicate-bundle error, and
    /// with DiFFoZ's Faster Load AssetBundles patcher in the mix the resulting failures tripped an
    /// LLL 1.7.11 counting bug that softlocked the main menu on the second boot
    /// (Y4NGZCompany-public #2). Renaming the files off the claimed extension means only we open
    /// them. The <c>.animationbundle</c> files are unaffected and keep their extension.
    /// </summary>
    internal static class WeaponModelRuntimeAssets
    {
        // M1911 entry removed 2026-07-29 with the weapon's scrap (its bundle
        // y4ngz-upgrades-m1911.lethalbundle left the deploy set the same day).

        private static readonly WeaponModelAssetSet[] Catalog =
        {
            new WeaponModelAssetSet
            {
                WeaponId = WeaponLandmarkCatalog.MX16A4Id,
                BundleName = "y4ngz-upgrades-mx16a4.armorybundle",
                ModelAssetName = "Y4NGZ_MX16A4",

                // REAL pack audio — the FPSAnimationPack ships the MX16A4's own six WAVs
                // (S_MX16A4_Fire_A..D + both reloads), so unlike the M1911 (X18 stand-ins,
                // issue #97's gap) nothing here is a placeholder. Mandated by Lawson 2026-07-29:
                // "make sure we are using the correct sound effects that it has".
                FireClipNames = new[]
                {
                    "Y4NGZ_MX16A4_Fire_0",
                    "Y4NGZ_MX16A4_Fire_1",
                    "Y4NGZ_MX16A4_Fire_2",
                    "Y4NGZ_MX16A4_Fire_3",
                },
                ReloadTacClipName = "Y4NGZ_MX16A4_Reload_Tac",
                ReloadEmptyClipName = "Y4NGZ_MX16A4_Reload_Empty",
            },
            new WeaponModelAssetSet
            {
                WeaponId = WeaponLandmarkCatalog.Kar98KId,
                BundleName = "y4ngz-upgrades-kar98k.armorybundle",
                ModelAssetName = "Y4NGZ_Kar98K",
                FireClipNames = new[]
                {
                    "Y4NGZ_Kar98K_Fire_0",
                    "Y4NGZ_Kar98K_Fire_1",
                    "Y4NGZ_Kar98K_Fire_2",
                    "Y4NGZ_Kar98K_Fire_3",
                },

                // A_W_Kar98K_Firing.FBX owns two PlayWeaponSound events: index 0 (bolt open)
                // at 0.000000 s and index 2 (bolt close) at 0.329133 s. The generated prop clip
                // deliberately copies animation curves only, so publish those events here rather
                // than silently losing the mechanical half of the authored firing take.
                FireMechanicalClipNames = new[]
                {
                    "Y4NGZ_Kar98K_Reload_Open",
                    "Y4NGZ_Kar98K_Reload_Close",
                },
                FireMechanicalClipDelaySeconds = new[] { 0f, 0.329133f },
                ReloadStageStartClipName = "Y4NGZ_Kar98K_Reload_Open",
                ReloadStageLoopClipName = "Y4NGZ_Kar98K_Reload_Insert",
                ReloadStageEndClipName = "Y4NGZ_Kar98K_Reload_Close",
            },
            new WeaponModelAssetSet
            {
                WeaponId = WeaponLandmarkCatalog.X18Id,
                BundleName = "y4ngz-upgrades-x18.armorybundle",
                ModelAssetName = "Y4NGZ_X18",
                FireClipNames = new[]
                {
                    "Y4NGZ_X18_Fire_0",
                    "Y4NGZ_X18_Fire_1",
                    "Y4NGZ_X18_Fire_2",
                    "Y4NGZ_X18_Fire_3",
                },
                // Default runtime policy: exactly one complete recording per reload. The three
                // isolated cues remain loaded/addressable for a future staged or remote-cue mode,
                // but X18 deliberately has no staged timing config so they cannot double the full take.
                ReloadTacClipName = "Y4NGZ_X18_Reload_Tac_Full",
                ReloadEmptyClipName = "Y4NGZ_X18_Reload_Empty_Full",
                ReloadStageStartClipName = "Y4NGZ_X18_Reload_MagOut",
                ReloadStageLoopClipName = "Y4NGZ_X18_Reload_MagIn",
                ReloadStageEndClipName = "Y4NGZ_X18_Reload_Slide",
            },
        };

        internal static WeaponModelAssetSet ById(string weaponId)
        {
            if (string.IsNullOrEmpty(weaponId))
                return null;

            foreach (WeaponModelAssetSet set in Catalog)
            {
                if (set != null && string.Equals(set.WeaponId, weaponId, System.StringComparison.Ordinal))
                    return set;
            }

            return null;
        }

        private static readonly Dictionary<string, GameObject> PrefabCache =
            new Dictionary<string, GameObject>();

        private static readonly Dictionary<string, AudioClip> ClipCache =
            new Dictionary<string, AudioClip>();

        /// <summary>Per-weapon world-model materials, cached; see <see cref="LoadWeaponMaterials"/>.</summary>
        private static readonly Dictionary<string, Material[]> MaterialCacheByWeapon =
            new Dictionary<string, Material[]>();

        /// <summary>Which bundle each asset actually came from, recorded at resolve time, so which
        /// of the two routes ran is observable rather than assumed.</summary>
        private static readonly Dictionary<string, string> SourceByAsset =
            new Dictionary<string, string>();

        private static readonly Dictionary<string, AssetBundle> OwnBundles =
            new Dictionary<string, AssetBundle>();

        private static readonly HashSet<string> LoadAttempted = new HashSet<string>();

        /// <summary>Name of the bundle an asset resolved from, or null if it never resolved.</summary>
        internal static string SourceFor(string assetName)
        {
            return assetName != null && SourceByAsset.TryGetValue(assetName, out string source)
                ? source
                : null;
        }

        /// <summary>
        /// Whether this weapon's world model could be produced, WITHOUT producing it — the question
        /// <see cref="WeaponHostingApi.IsWeaponAvailable"/> asks (#168) so an external host can
        /// decide whether to build an actor around the rifle before it needs the mesh.
        ///
        /// Three cheap answers in the order they become true: it is already resolved and cached; a
        /// bundle someone else loaded declares the addressable (<c>Contains</c> reads the manifest
        /// and does not deserialise the asset); or the <c>.armorybundle</c> is sitting next to the
        /// DLL. Deliberately does not call <c>LoadFromFile</c> — an availability probe that loads a
        /// 30 MB bundle is not a probe.
        /// </summary>
        internal static bool AssetsAvailable(string weaponId)
        {
            WeaponModelAssetSet set = ById(weaponId);
            if (set == null || string.IsNullOrWhiteSpace(set.ModelAssetName))
                return false;

            if (PrefabCache.TryGetValue(set.ModelAssetName, out GameObject cached) && cached != null)
                return true;

            if (OwnBundles.TryGetValue(set.BundleName ?? string.Empty, out AssetBundle own) && own != null)
                return true;

            foreach (AssetBundle loaded in AssetBundle.GetAllLoadedAssetBundles())
            {
                if (loaded != null && loaded.Contains(set.ModelAssetName))
                    return true;
            }

            if (string.IsNullOrWhiteSpace(set.BundleName))
                return false;

            string dllDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            return File.Exists(Path.Combine(dllDir ?? string.Empty, set.BundleName));
        }

        internal static GameObject LoadPrefab(WeaponModelAssetSet set)
        {
            if (set == null || string.IsNullOrWhiteSpace(set.ModelAssetName))
                return null;

            if (PrefabCache.TryGetValue(set.ModelAssetName, out GameObject cached) && cached != null)
                return cached;

            GameObject prefab = LoadFromAnyBundle<GameObject>(set.ModelAssetName, set.BundleName);
            if (prefab != null)
            {
                PrefabCache[set.ModelAssetName] = prefab;
                return prefab;
            }

            // Not rate-limited the way the VFX loader is: this runs once per weapon spawn, not once
            // per shot, and a missing model is a loud failure worth seeing every time.
            Plugin.Log?.LogWarning(
                $"[Y4NGZWeaponModel] '{set.ModelAssetName}' could not be loaded. Missing {set.BundleName}? " +
                "The weapon will fall back to its placeholder box.");
            return null;
        }

        /// <summary>
        /// The world model's own materials, for re-applying to the first-person prop so the gun in
        /// hand and the gun on screen are the same object visually.
        ///
        /// Read off the shipped prefab rather than rebuilt, because the mod cannot author an
        /// HDRP/Lit material at runtime and these already are: the authoring lab that builds
        /// the first-person prop is built-in-pipeline and ships Standard placeholders in their place.
        /// Both models come from the same FBX through the same name-matched remap, so slot order
        /// matches and a positional copy lands finish on finish.
        ///
        /// Null is a supported outcome — a missing bundle means the world model fell back to the
        /// placeholder box, and the prop then keeps its authoring materials rather than going
        /// untextured.
        /// </summary>
        internal static Material[] LoadWeaponMaterials(string weaponId)
        {
            if (string.IsNullOrEmpty(weaponId))
                return null;

            if (MaterialCacheByWeapon.TryGetValue(weaponId, out Material[] cachedSet) && cachedSet != null)
                return cachedSet;

            WeaponModelAssetSet set = ById(weaponId);
            GameObject prefab = LoadPrefab(set);
            if (prefab == null)
                return null;

            foreach (Renderer renderer in prefab.GetComponentsInChildren<Renderer>(true))
            {
                Material[] shared = renderer.sharedMaterials;
                if (shared == null || shared.Length == 0)
                    continue;

                MaterialCacheByWeapon[weaponId] = shared;
                Plugin.Log?.LogInfo(
                    $"[Y4NGZWeaponModel] '{weaponId}' first-person materials resolved from '{set.ModelAssetName}': " +
                    string.Join(", ", System.Array.ConvertAll(shared, m => m != null ? m.name : "(null)")));
                return shared;
            }

            Plugin.Log?.LogWarning(
                $"[Y4NGZWeaponModel] '{set.ModelAssetName}' has no renderer with materials; the first-person " +
                "prop keeps its authoring materials.");
            return null;
        }

        /// <summary>
        /// Load an authored clip, or null when this weapon has none. Null is a supported outcome:
        /// the registry fills that one slot from the vanilla shotgun rather than leaving the weapon
        /// silent, and only the slots that actually resolved stop sounding like a shotgun.
        /// </summary>
        internal static AudioClip LoadClip(WeaponModelAssetSet set, string assetName)
        {
            if (set == null || string.IsNullOrWhiteSpace(assetName))
                return null;

            if (ClipCache.TryGetValue(assetName, out AudioClip cached) && cached != null)
                return cached;

            AudioClip clip = LoadFromAnyBundle<AudioClip>(assetName, set.BundleName);
            if (clip != null)
            {
                ClipCache[assetName] = clip;
                return clip;
            }

            Plugin.Log?.LogWarning(
                $"[Y4NGZWeaponModel] Audio '{assetName}' could not be loaded from {set.BundleName}. " +
                "That slot falls back to the vanilla shotgun clip.");
            return null;
        }

        private static T LoadFromAnyBundle<T>(string assetName, string bundleName) where T : Object
        {
            foreach (AssetBundle loaded in AssetBundle.GetAllLoadedAssetBundles())
            {
                // LoadAsset on a streamed scene bundle throws (BetterArmory-public #1), and after a
                // lobby cycle LethalLevelLoader keeps moon scene bundles in this list.
                if (loaded == null || loaded.isStreamedSceneAssetBundle)
                    continue;

                T asset;
                try
                {
                    asset = loaded.LoadAsset<T>(assetName);
                }
                catch (System.Exception)
                {
                    // Foreign bundle in an unknown state — a probe miss, not an error.
                    continue;
                }

                if (asset != null)
                {
                    SourceByAsset[assetName] = "already-loaded:" + loaded.name;
                    return asset;
                }
            }

            AssetBundle own = EnsureBundleLoaded(bundleName);
            T ownAsset = own != null ? own.LoadAsset<T>(assetName) : null;
            if (ownAsset != null)
                SourceByAsset[assetName] = "LoadFromFile:" + own.name;
            return ownAsset;
        }

        private static AssetBundle EnsureBundleLoaded(string bundleName)
        {
            if (string.IsNullOrWhiteSpace(bundleName))
                return null;

            if (OwnBundles.TryGetValue(bundleName, out AssetBundle existing) && existing != null)
                return existing;

            if (!LoadAttempted.Add(bundleName))
                return null;

            string dllDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            string bundlePath = Path.Combine(dllDir ?? string.Empty, bundleName);
            if (!File.Exists(bundlePath))
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeaponModel] Bundle not found at {bundlePath}.");
                return null;
            }

            AssetBundle bundle = AssetBundle.LoadFromFile(bundlePath);
            if (bundle == null)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeaponModel] Failed to load bundle at {bundlePath}.");
                return null;
            }

            OwnBundles[bundleName] = bundle;
            Plugin.Log?.LogInfo($"[Y4NGZWeaponModel] Loaded {bundleName} ({bundle.name}).");
            return bundle;
        }
    }
}
