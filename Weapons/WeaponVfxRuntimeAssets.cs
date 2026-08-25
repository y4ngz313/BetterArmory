using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Loads <c>y4ngz-upgrades-weaponvfx.armorybundle</c> — the weapon VFX bundle built from the RVFX
    /// MuzzleFlashesImpacts pack in the HDRP authoring project.
    ///
    /// The bundle's materials are NOT the pack's originals. Those sit on URP Shader Graphs and render
    /// magenta under Lethal Company's HDRP. The build script regenerates every one onto
    /// <c>Y4NGZ/WeaponVFX/ParticleUnlit</c>, a hand-authored shader whose HDRP compatibility was
    /// measured — compiled, rendered through a real HDRP camera, and confirmed to track its material
    /// tint rather than being silently replaced by the error shader.
    ///
    /// RVFX's own MonoBehaviours are stripped at build time. Their assembly is not shipped, so a
    /// bundled prefab referencing them would deserialize with missing scripts; anything they did that
    /// matters is reimplemented here instead.
    ///
    /// Follows the repo's loose-bundle runtime-asset loading pattern (previously established by the
    /// retired Force Field runtime assets).
    /// </summary>
    internal static class WeaponVfxRuntimeAssets
    {
        /// <summary>
        /// The extension is <c>.armorybundle</c>, not <c>.lethalbundle</c>, and must stay that way
        /// (#292). LethalLevelLoader async-loads every <c>*.lethalbundle</c> under <c>plugins/</c> at
        /// chainloader time regardless of whether the bundle carries LLL content — this one does not —
        /// which collided with our own synchronous load of the same file (duplicate-AssetBundle errors,
        /// and with DiFFoZ Faster Load a main-menu softlock on second boot, Y4NGZCompany-public #2).
        /// </summary>
        internal const string BundleName = "y4ngz-upgrades-weaponvfx.armorybundle";

        internal const string MuzzleFlash01 = "Y4NGZ_MuzzleFlash_01";
        internal const string MuzzleFlash02 = "Y4NGZ_MuzzleFlash_02";
        internal const string MuzzleFlash03 = "Y4NGZ_MuzzleFlash_03";

        /// <summary>The "Default" surface family (issue #86) — concrete, and what every surface the
        /// classifier cannot name still draws.</summary>
        internal const string HitImpactConcrete01 = "Y4NGZ_HitImpact_Concrete_01";
        internal const string HitImpactConcrete02 = "Y4NGZ_HitImpact_Concrete_02";

        /// <summary>Metal and wood (issue #140). Bundled once #118 gave the mod a real surface rule:
        /// vanilla's own <c>footstepSurfaces</c> table names the material of the collider that was
        /// hit, which is what vanilla melee has always classified against. Routing lives in
        /// <see cref="WeaponImpactEffects.PlayShotImpacts"/>.</summary>
        internal const string HitImpactMetal01 = "Y4NGZ_HitImpact_Metal_01";
        internal const string HitImpactWood01 = "Y4NGZ_HitImpact_Wood_01";
        internal const string HitImpactWood02 = "Y4NGZ_HitImpact_Wood_02";

        // RVFX Simple mesh-quad bullet holes (issue #85). Their URP materials are rebuilt onto
        // the same HDRP-proven alpha-blended unlit shader as the particle effects; the texture
        // carries the mark while MaterialPropertyBlock controls per-instance fade at runtime.
        internal const string BulletHoleDefault01 = "Y4NGZ_BulletHole_Default_01";
        internal const string BulletHoleDefault02 = "Y4NGZ_BulletHole_Default_02";
        internal const string BulletHoleDefault03 = "Y4NGZ_BulletHole_Default_03";
        internal const string BulletHoleDefault04 = "Y4NGZ_BulletHole_Default_04";
        internal const string BulletHoleDefault05 = "Y4NGZ_BulletHole_Default_05";

        internal const string BulletHoleMetal01 = "Y4NGZ_BulletHole_Metal_01";
        internal const string BulletHoleMetal02 = "Y4NGZ_BulletHole_Metal_02";
        internal const string BulletHoleMetal03 = "Y4NGZ_BulletHole_Metal_03";
        internal const string BulletHoleMetal04 = "Y4NGZ_BulletHole_Metal_04";

        internal const string BulletHoleWood01 = "Y4NGZ_BulletHole_Wood_01";
        internal const string BulletHoleWood02 = "Y4NGZ_BulletHole_Wood_02";
        internal const string BulletHoleWood03 = "Y4NGZ_BulletHole_Wood_03";
        internal const string BulletHoleWood04 = "Y4NGZ_BulletHole_Wood_04";
        internal const string BulletHoleWood05 = "Y4NGZ_BulletHole_Wood_05";

        private static readonly Dictionary<string, GameObject> PrefabCache =
            new Dictionary<string, GameObject>();

        /// <summary>Which bundle each prefab actually came from, recorded at resolve time.
        ///
        /// This is not bookkeeping for its own sake. Before #292 the bundle was a
        /// <c>.lethalbundle</c> and LethalLevelLoader auto-loaded it in the plugins folder before our
        /// code ran, so <see cref="LoadFromAnyBundle"/> normally found the prefab in a bundle we never
        /// opened — which worked by accident rather than by design, and eventually did not work at
        /// all. Now that the file is a <c>.armorybundle</c> only our own <c>LoadFromFile</c> opens it;
        /// the already-loaded search is kept as the cheap first probe, and naming the source keeps
        /// which route actually ran observable rather than assumed.</summary>
        private static readonly Dictionary<string, string> SourceByAsset =
            new Dictionary<string, string>();

        private static AssetBundle _bundle;
        private static bool _loadAttempted;
        private static float _nextMissingLogAt;

        /// <summary>Name of the bundle a prefab resolved from, or null if it never resolved.</summary>
        internal static string SourceFor(string assetName)
        {
            return assetName != null && SourceByAsset.TryGetValue(assetName, out string source)
                ? source
                : null;
        }

        internal static GameObject LoadPrefab(string assetName)
        {
            if (string.IsNullOrWhiteSpace(assetName))
                return null;

            if (PrefabCache.TryGetValue(assetName, out GameObject cached) && cached != null)
                return cached;

            GameObject prefab = LoadFromAnyBundle(assetName);
            if (prefab != null)
            {
                PrefabCache[assetName] = prefab;
                return prefab;
            }

            // Rate-limited: this runs off the fire path, and a missing bundle would otherwise log
            // once per shot.
            if (Time.unscaledTime >= _nextMissingLogAt)
            {
                _nextMissingLogAt = Time.unscaledTime + 15f;
                Plugin.Log?.LogWarning(
                    $"[Y4NGZWeaponVfx] '{assetName}' could not be loaded. Missing {BundleName}?");
            }

            return null;
        }

        private static GameObject LoadFromAnyBundle(string assetName)
        {
            foreach (AssetBundle loaded in AssetBundle.GetAllLoadedAssetBundles())
            {
                if (loaded == null)
                    continue;

                GameObject prefab = loaded.LoadAsset<GameObject>(assetName);
                if (prefab != null)
                {
                    SourceByAsset[assetName] = "already-loaded:" + loaded.name;
                    return prefab;
                }
            }

            EnsureBundleLoaded();
            GameObject own = _bundle != null ? _bundle.LoadAsset<GameObject>(assetName) : null;
            if (own != null)
                SourceByAsset[assetName] = "LoadFromFile:" + _bundle.name;
            return own;
        }

        private static void EnsureBundleLoaded()
        {
            if (_loadAttempted)
                return;

            _loadAttempted = true;
            string dllDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            string bundlePath = Path.Combine(dllDir ?? string.Empty, BundleName);
            if (!File.Exists(bundlePath))
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeaponVfx] Bundle not found at {bundlePath}.");
                return;
            }

            _bundle = AssetBundle.LoadFromFile(bundlePath);
            if (_bundle == null)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeaponVfx] Failed to load bundle at {bundlePath}.");
                return;
            }

            Plugin.Log?.LogInfo($"[Y4NGZWeaponVfx] Loaded {BundleName} ({_bundle.name}).");
        }
    }
}
