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

        /// <summary>
        /// Every prefab the fire path can ask for on a first shot (#385): the three muzzle flashes
        /// weapon configs choose between, the world-impact burst families in
        /// <see cref="WeaponImpactEffects"/> (the creature route reuses the metal burst), and the
        /// bullet-hole families in <see cref="WeaponBulletHoleDecals"/>. <see cref="Prewarm"/> walks
        /// this list at round start so the bundle open and each prefab's deserialization land in the
        /// load phase instead of on the first rendered gameplay frame that fires a gun.
        /// </summary>
        internal static readonly string[] PrewarmAssetNames =
        {
            MuzzleFlash01,
            MuzzleFlash02,
            MuzzleFlash03,
            HitImpactConcrete01,
            HitImpactConcrete02,
            HitImpactMetal01,
            HitImpactWood01,
            HitImpactWood02,
            BulletHoleDefault01,
            BulletHoleDefault02,
            BulletHoleDefault03,
            BulletHoleDefault04,
            BulletHoleDefault05,
            BulletHoleMetal01,
            BulletHoleMetal02,
            BulletHoleMetal03,
            BulletHoleMetal04,
            BulletHoleWood01,
            BulletHoleWood02,
            BulletHoleWood03,
            BulletHoleWood04,
            BulletHoleWood05,
        };

        /// <summary>A load slower than this is reported (#385). The first shot's hitch was about
        /// half a second, so anything under a frame of budget is noise not worth a log line.</summary>
        private const double SlowLoadThresholdMs = 5d;

        private static readonly Dictionary<string, GameObject> PrefabCache =
            new Dictionary<string, GameObject>();

        /// <summary>Which bundle each prefab actually came from, recorded at resolve time.
        ///
        /// This is not bookkeeping for its own sake. Before #292 the bundle was a
        /// <c>.lethalbundle</c> and LethalLevelLoader auto-loaded it in the plugins folder before our
        /// code ran, so <see cref="LoadFromAnyBundle"/> normally found the prefab in a bundle we never
        /// opened — which worked by accident rather than by design, and eventually did not work at
        /// all. Now that the file is a <c>.armorybundle</c> only our own <c>LoadFromFile</c> opens it,
        /// so that is probed first and the already-loaded search is the fallback (#385: probing every
        /// foreign bundle before our own put a try/catch <c>LoadAsset</c> per loaded bundle on the
        /// first shot). Naming the source keeps which route actually ran observable rather than
        /// assumed.</summary>
        private static readonly Dictionary<string, string> SourceByAsset =
            new Dictionary<string, string>();

        private static AssetBundle _bundle;
        private static bool _loadAttempted;
        private static bool _loadSucceeded;
        private static float _nextMissingLogAt;

        /// <summary>Name of the bundle a prefab resolved from, or null if it never resolved.</summary>
        internal static string SourceFor(string assetName)
        {
            return assetName != null && SourceByAsset.TryGetValue(assetName, out string source)
                ? source
                : null;
        }

        /// <summary>
        /// Open the bundle and resolve every prefab in <see cref="PrewarmAssetNames"/> off the fire
        /// path (#385). Idempotent: a second call is cache hits only. Never throws for a missing or
        /// unreadable bundle — the per-asset warning in <see cref="LoadPrefab"/> already covers
        /// that, rate-limited — and returns how many prefabs resolved so the caller can decide
        /// whether instance warm-up is worth attempting.
        /// </summary>
        internal static int Prewarm()
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            int loaded = 0;
            for (int i = 0; i < PrewarmAssetNames.Length; i++)
            {
                if (LoadPrefab(PrewarmAssetNames[i]) != null)
                    loaded++;
            }

            double elapsedMs = ElapsedMs(started);
            if (loaded == PrewarmAssetNames.Length)
            {
                Plugin.Log?.LogInfo(
                    $"[Y4NGZWeaponVfx] Prewarmed {loaded}/{PrewarmAssetNames.Length} VFX prefabs " +
                    $"from {(_bundle != null ? _bundle.name : "already-loaded bundles")} in {elapsedMs:F1} ms.");
            }
            else
            {
                Plugin.Log?.LogWarning(
                    $"[Y4NGZWeaponVfx] Prewarmed only {loaded}/{PrewarmAssetNames.Length} VFX prefabs " +
                    $"in {elapsedMs:F1} ms; the first shot will retry the missing ones.");
            }

            return loaded;
        }

        internal static GameObject LoadPrefab(string assetName)
        {
            if (string.IsNullOrWhiteSpace(assetName))
                return null;

            if (PrefabCache.TryGetValue(assetName, out GameObject cached) && cached != null)
                return cached;

            // Timed only on a cache miss, with the allocation-free timestamp API: the hit path above
            // is per shot and stays a dictionary lookup.
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            GameObject prefab = LoadFromAnyBundle(assetName);
            double elapsedMs = ElapsedMs(started);
            if (elapsedMs > SlowLoadThresholdMs)
            {
                Plugin.Log?.LogInfo(
                    $"[Y4NGZWeaponVfx] LoadPrefab '{assetName}' took {elapsedMs:F1} ms " +
                    $"(source={SourceFor(assetName) ?? "<unresolved>"}).");
            }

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
            // Our own bundle first. It is where every prefab actually lives since #292, so the
            // foreign-bundle walk below only runs when it genuinely missed (#385).
            EnsureBundleLoaded();
            GameObject own = _bundle != null ? _bundle.LoadAsset<GameObject>(assetName) : null;
            if (own != null)
            {
                SourceByAsset[assetName] = "LoadFromFile:" + _bundle.name;
                return own;
            }

            foreach (AssetBundle loaded in AssetBundle.GetAllLoadedAssetBundles())
            {
                // LoadAsset on a streamed scene bundle throws InvalidOperationException, and after
                // a lobby cycle LethalLevelLoader keeps moon scene bundles in this list — which
                // aborted the whole resolve and, unhandled, cancelled the shot's ballistics
                // (BetterArmory-public #1: animation and sound but no pellets after rejoining).
                if (loaded == null || loaded.isStreamedSceneAssetBundle || loaded == _bundle)
                    continue;

                GameObject prefab;
                try
                {
                    prefab = loaded.LoadAsset<GameObject>(assetName);
                }
                catch (System.Exception)
                {
                    // Foreign bundle — another mod's, in an unknown state. A probe miss, not an error.
                    continue;
                }

                if (prefab != null)
                {
                    SourceByAsset[assetName] = "already-loaded:" + loaded.name;
                    return prefab;
                }
            }

            return null;
        }

        private static double ElapsedMs(long startedTimestamp)
        {
            long ticks = System.Diagnostics.Stopwatch.GetTimestamp() - startedTimestamp;
            return ticks * 1000d / System.Diagnostics.Stopwatch.Frequency;
        }

        private static void EnsureBundleLoaded()
        {
            if (_bundle != null)
                return;

            // A bundle that loaded once and is now a destroyed reference was unloaded externally
            // (lobby teardown); retry from file rather than staying latched dead for the rest of
            // the process. A load that never succeeded stays attempted-once so a genuinely
            // missing file does not re-log per shot.
            if (_loadAttempted && !_loadSucceeded)
                return;

            _loadAttempted = true;
            _loadSucceeded = false;
            string dllDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            string bundlePath = Path.Combine(dllDir ?? string.Empty, BundleName);
            if (!File.Exists(bundlePath))
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeaponVfx] Bundle not found at {bundlePath}.");
                return;
            }

            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            _bundle = AssetBundle.LoadFromFile(bundlePath);
            double elapsedMs = ElapsedMs(started);
            if (_bundle == null)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeaponVfx] Failed to load bundle at {bundlePath}.");
                return;
            }

            _loadSucceeded = true;
            Plugin.Log?.LogInfo($"[Y4NGZWeaponVfx] Loaded {BundleName} ({_bundle.name}).");
            if (elapsedMs > SlowLoadThresholdMs)
            {
                Plugin.Log?.LogInfo(
                    $"[Y4NGZWeaponVfx] Bundle open took {elapsedMs:F1} ms (source=LoadFromFile:{_bundle.name}).");
            }
        }
    }
}
