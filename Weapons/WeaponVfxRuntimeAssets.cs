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
    /// magenta under Lethal Company's HDRP, so the build script regenerates every one onto a shader
    /// HDRP renders. The additive glow and spark materials are on
    /// <c>Y4NGZ/WeaponVFX/ParticleUnlit</c>, a hand-authored shader whose HDRP compatibility was
    /// measured — compiled, rendered through a real HDRP camera, and confirmed to track its material
    /// tint rather than being silently replaced by the error shader. The alpha-blended bullet-hole
    /// decals, impact dust and muzzle smoke are on the lit transparent HDRP Shader Graph
    /// <c>Y4NGZ/WeaponVFX/ParticleLit</c> so they receive scene light; debris chips are on
    /// <c>HDRP/Lit</c>.
    ///
    /// RVFX's own MonoBehaviours are stripped at build time. Their assembly is not shipped, so a
    /// bundled prefab referencing them would deserialize with missing scripts; anything they did that
    /// matters is reimplemented here instead.
    ///
    /// Follows the repo's loose-bundle runtime-asset loading pattern.
    /// </summary>
    internal static class WeaponVfxRuntimeAssets
    {
        /// <summary>
        /// The extension is <c>.armorybundle</c>, not <c>.lethalbundle</c>, and must stay that way.
        /// LethalLevelLoader async-loads every <c>*.lethalbundle</c> under <c>plugins/</c> at
        /// chainloader time regardless of whether the bundle carries LLL content — this one does not —
        /// which collided with our own synchronous load of the same file (duplicate-AssetBundle errors,
        /// and with DiFFoZ Faster Load a main-menu softlock on second boot).
        /// </summary>
        internal const string BundleName = "y4ngz-upgrades-weaponvfx.armorybundle";

        internal const string MuzzleFlash01 = "Y4NGZ_MuzzleFlash_01";
        internal const string MuzzleFlash02 = "Y4NGZ_MuzzleFlash_02";
        internal const string MuzzleFlash03 = "Y4NGZ_MuzzleFlash_03";

        /// <summary>Pool key of the vanilla shotgun flare overlay. Not a bundle asset: the
        /// overlay rents clones of <see cref="LoadVanillaFlareTemplate"/>.</summary>
        internal const string VanillaShotgunFlare = "Vanilla_ShotgunFlare";

        /// <summary>Child of vanilla <c>ShotgunItem.gunShootParticle</c> (<c>BulletParticle</c>,
        /// render mode None, pellet trails) that carries the flame flipbook and, as its Lights
        /// module template, the inactive <c>FlareLight</c>.</summary>
        private const string VanillaFlareChildName = "BulletParticleFlare";

        /// <summary>The "Default" surface family: concrete, and what every surface the
        /// classifier cannot name still draws.</summary>
        internal const string HitImpactConcrete01 = "Y4NGZ_HitImpact_Concrete_01";
        internal const string HitImpactConcrete02 = "Y4NGZ_HitImpact_Concrete_02";

        /// <summary>Metal and wood. Vanilla's own <c>footstepSurfaces</c> table names the material
        /// of the collider that was hit, which is what vanilla melee has always classified against.
        /// Routing lives in <see cref="WeaponImpactEffects.PlayShotImpacts"/>.</summary>
        internal const string HitImpactMetal01 = "Y4NGZ_HitImpact_Metal_01";
        internal const string HitImpactWood01 = "Y4NGZ_HitImpact_Wood_01";
        internal const string HitImpactWood02 = "Y4NGZ_HitImpact_Wood_02";

        // RVFX Simple mesh-quad bullet holes. Their URP materials are rebuilt onto
        // the lit transparent HDRP Shader Graph Y4NGZ/WeaponVFX/ParticleLit; the texture
        // carries the mark while a MaterialPropertyBlock on _BaseColor fades each instance at runtime.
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
        /// Every prefab the fire path can ask for on a first shot: the three muzzle flashes
        /// weapon configs choose between, the world-impact burst families in
        /// <see cref="WeaponImpactEffects"/> (the creature route reuses the metal burst), and the
        /// bullet-hole families in <see cref="WeaponBulletHoleDecals"/>; and the chainsaw's three
        /// looping contact effects (<see cref="ChainsawContactVfxRules"/>), which its first
        /// world contact instantiates. <see cref="Prewarm"/> walks
        /// this list at round start so the bundle open and each prefab's deserialization land in the
        /// load phase instead of on the first rendered gameplay frame that fires a gun or cuts a wall.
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
            ChainsawContactVfxRules.MetalPrefab,
            ChainsawContactVfxRules.ConcretePrefab,
            ChainsawContactVfxRules.WoodPrefab,
        };

        /// <summary>A load slower than this is reported. The first shot's hitch was about
        /// half a second, so anything under a frame of budget is noise not worth a log line.</summary>
        private const double SlowLoadThresholdMs = 5d;

        private static readonly Dictionary<string, GameObject> PrefabCache =
            new Dictionary<string, GameObject>();

        /// <summary>Which bundle each prefab actually came from, recorded at resolve time.
        ///
        /// Only our own <c>LoadFromFile</c> opens the <c>.armorybundle</c>, so that is probed first and
        /// the already-loaded search is the fallback (probing every foreign bundle before our own put a
        /// try/catch <c>LoadAsset</c> per loaded bundle on the first shot). Naming the source keeps
        /// which route actually ran observable rather than assumed.</summary>
        private static readonly Dictionary<string, string> SourceByAsset =
            new Dictionary<string, string>();

        private static AssetBundle _bundle;
        private static bool _loadAttempted;
        private static bool _loadSucceeded;
        private static float _nextMissingLogAt;

        private static GameObject _vanillaFlareTemplate;
        private static bool _vanillaFlareLookupAttempted;
        private static bool _vanillaFlareWarningLogged;

        /// <summary>Renderer cap on one flare particle, as a fraction of the viewport. Vanilla's
        /// 0.5 is far too large for a camera tens of centimetres behind the muzzle; see
        /// <see cref="BuildVanillaFlareTemplate"/>.</summary>
        private const float VanillaFlareMaxParticleSize = 0.12f;

        /// <summary>The flare's largest authored start size, captured when the template is built
        /// (1 until then, which also covers a template that never resolved).</summary>
        internal static float VanillaFlareStartSizeMax { get; private set; } = 1f;

        /// <summary>The flare's Lights module intensity multiplier as vanilla authored it, captured
        /// once so every shot's flare light starts from vanilla's own brightness, never a previous
        /// shot's value.</summary>
        internal static float VanillaFlareBaseLightIntensity { get; private set; } = 1f;

        /// <summary>Name of the bundle a prefab resolved from, or null if it never resolved.</summary>
        internal static string SourceFor(string assetName)
        {
            return assetName != null && SourceByAsset.TryGetValue(assetName, out string source)
                ? source
                : null;
        }

        /// <summary>
        /// Open the bundle and resolve every prefab in <see cref="PrewarmAssetNames"/> off the fire
        /// path. Idempotent: a second call is cache hits only. Never throws for a missing or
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

            // Same moment, and the one retry point for a vanilla flare lookup that failed.
            _vanillaFlareLookupAttempted = false;
            LoadVanillaFlareTemplate();

            return loaded;
        }

        /// <summary>
        /// The private, inactive template the vanilla flare overlay rents clones of, or null
        /// when vanilla's flare could not be found. Built once from the vanilla shotgun prefab's
        /// <c>gunShootParticle</c> child <see cref="VanillaFlareChildName"/> (the flare and its
        /// <c>FlareLight</c>, never the pellet root). The vanilla prefab is only read, never changed.
        /// A failed lookup is tried once and then latched until the next <see cref="Prewarm"/>, so
        /// the fire path never repeats a <c>Resources.FindObjectsOfTypeAll</c> scan per shot. The
        /// template lives for the process, like the bundle prefabs in <see cref="PrefabCache"/>,
        /// which nothing clears either.
        /// </summary>
        internal static GameObject LoadVanillaFlareTemplate()
        {
            if (_vanillaFlareTemplate != null)
                return _vanillaFlareTemplate;

            if (_vanillaFlareLookupAttempted)
                return null;

            _vanillaFlareLookupAttempted = true;
            try
            {
                _vanillaFlareTemplate = BuildVanillaFlareTemplate();
            }
            catch (System.Exception e)
            {
                _vanillaFlareTemplate = null;
                WarnVanillaFlareOnce("building its template threw: " + e.Message);
            }

            return _vanillaFlareTemplate;
        }

        private static GameObject BuildVanillaFlareTemplate()
        {
            ShotgunItem shotgun = NativeWeaponRegistry.FindVanillaShotgunPrefab();
            ParticleSystem pelletRoot = shotgun != null ? shotgun.gunShootParticle : null;
            if (pelletRoot == null)
            {
                WarnVanillaFlareOnce(shotgun == null
                    ? "no vanilla shotgun prefab resolved"
                    : "the vanilla shotgun has no gunShootParticle");
                return null;
            }

            ParticleSystem flare = FindVanillaFlare(pelletRoot);
            if (flare == null)
            {
                WarnVanillaFlareOnce($"'{pelletRoot.name}' has no child particle system that renders");
                return null;
            }

            // A private clone: per-shot instances copy this, so nothing ever touches the prefab.
            GameObject template = Object.Instantiate(flare.gameObject);
            // An unparented Instantiate of a prefab child can bake the parent chain's world scale;
            // the flare's Local scaling mode reads only its own localScale, so restore that.
            template.transform.localPosition = Vector3.zero;
            template.transform.localRotation = Quaternion.identity;
            template.transform.localScale = flare.transform.localScale;

            // Capture the two numbers placement and the light dial need, ONCE, from the vanilla
            // flare itself: the per-shot path never reads a MinMaxCurve or a module struct for them.
            VanillaFlareStartSizeMax = ReadStartSizeMax(flare);
            VanillaFlareBaseLightIntensity = flare.lights.intensityMultiplier;

            // Vanilla lets one particle grow to half the viewport (renderer maxParticleSize 0.5) —
            // right for a shotgun seen from across a room, but from the FP camera, tens of
            // centimetres behind the muzzle, a single billboard then fills the screen and hides the
            // gun and hand (an orange unlit blob over the whole pistol for
            // ~130 ms). Clamp the template's renderer; the size over life curve still shapes the
            // flame, it just cannot exceed this fraction of the viewport. The prefab is untouched.
            ParticleSystemRenderer flareRenderer = template.GetComponent<ParticleSystemRenderer>();
            if (flareRenderer != null)
                flareRenderer.maxParticleSize = VanillaFlareMaxParticleSize;

            template.SetActive(false);
            template.name = "Y4NGZ_VanillaShotgunFlare_Template";
            Object.DontDestroyOnLoad(template);
            template.hideFlags = HideFlags.HideAndDontSave;

            Plugin.Log?.LogInfo(
                $"[Y4NGZWeaponVfx] Vanilla shotgun flare template built from '{flare.name}' " +
                $"(child of '{pelletRoot.name}').");
            return template;
        }

        /// <summary>The flare's largest authored start size (metres at unit transform scale), the
        /// number placement multiplies by the transform scale to find how far a billboard reaches.
        /// Constant and two-constant curves read their max; a curve mode reads its multiplier.</summary>
        private static float ReadStartSizeMax(ParticleSystem flare)
        {
            ParticleSystem.MinMaxCurve startSize = flare.main.startSize;
            float max;
            switch (startSize.mode)
            {
                case ParticleSystemCurveMode.Constant:
                    max = startSize.constant;
                    break;
                case ParticleSystemCurveMode.TwoConstants:
                    max = startSize.constantMax;
                    break;
                default:
                    max = startSize.curveMultiplier;
                    break;
            }

            return max > 0f ? max : 1f;
        }

        /// <summary>The flare by name; failing that, the first child system that actually draws
        /// (the pellet root's render mode is None).</summary>
        private static ParticleSystem FindVanillaFlare(ParticleSystem pelletRoot)
        {
            ParticleSystem[] systems = pelletRoot.GetComponentsInChildren<ParticleSystem>(true);
            ParticleSystem fallback = null;
            for (int i = 0; i < systems.Length; i++)
            {
                ParticleSystem candidate = systems[i];
                if (candidate == null || candidate == pelletRoot)
                    continue;

                if (candidate.name == VanillaFlareChildName)
                    return candidate;

                if (fallback == null)
                {
                    ParticleSystemRenderer renderer = candidate.GetComponent<ParticleSystemRenderer>();
                    if (renderer != null && renderer.renderMode != ParticleSystemRenderMode.None)
                        fallback = candidate;
                }
            }

            return fallback;
        }

        private static void WarnVanillaFlareOnce(string reason)
        {
            if (_vanillaFlareWarningLogged)
                return;

            _vanillaFlareWarningLogged = true;
            Plugin.Log?.LogWarning(
                $"[Y4NGZWeaponVfx] Vanilla muzzle flare unavailable: {reason}. Better Armory firearms " +
                "show only their own muzzle flash; the lookup retries at the next round start. Logged once.");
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

        /// <summary>
        /// <see cref="LoadPrefab"/> without the missing-asset warning, for a prefab that is allowed
        /// not to exist yet: the melee-mark art ships in a later bundle, and the decal runtime
        /// probes for it once per shape and family before falling back to bullet-hole art. Only
        /// Better Armory's own bundle is probed: the mark art can only ship there, and a miss must
        /// not cost a walk of every loaded bundle in a large modpack. A hit is cached and sourced
        /// as <see cref="LoadPrefab"/> would.
        /// </summary>
        internal static GameObject TryLoadPrefabQuiet(string assetName)
        {
            if (string.IsNullOrWhiteSpace(assetName))
                return null;

            if (PrefabCache.TryGetValue(assetName, out GameObject cached) && cached != null)
                return cached;

            GameObject prefab = LoadFromOwnBundle(assetName);
            if (prefab != null)
                PrefabCache[assetName] = prefab;

            return prefab;
        }

        private static GameObject LoadFromAnyBundle(string assetName)
        {
            // Our own bundle first. It is where every prefab actually lives, so the
            // foreign-bundle walk below only runs when it genuinely missed.
            GameObject own = LoadFromOwnBundle(assetName);
            if (own != null)
                return own;

            foreach (AssetBundle loaded in AssetBundle.GetAllLoadedAssetBundles())
            {
                // LoadAsset on a streamed scene bundle throws InvalidOperationException, and after
                // a lobby cycle LethalLevelLoader keeps moon scene bundles in this list — which
                // aborted the whole resolve and, unhandled, cancelled the shot's ballistics
                // (animation and sound but no pellets after rejoining).
                if (loaded == null || loaded.isStreamedSceneAssetBundle || loaded == _bundle)
                    continue;

                GameObject prefab;
                try
                {
                    prefab = loaded.LoadAsset<GameObject>(assetName);
                }
                catch (System.Exception)
                {
                    // Foreign bundle — another mod's, in an unknown state. A probe miss, not an error:
                    // an own-bundle failure surfaces as LoadPrefab's missing-asset warning.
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

        /// <summary>Better Armory's own VFX bundle only; records the source on a hit.</summary>
        private static GameObject LoadFromOwnBundle(string assetName)
        {
            EnsureBundleLoaded();
            GameObject own = _bundle != null ? _bundle.LoadAsset<GameObject>(assetName) : null;
            if (own != null)
                SourceByAsset[assetName] = "LoadFromFile:" + _bundle.name;

            return own;
        }

        private static double ElapsedMs(long startedTimestamp)
        {
            long ticks = System.Diagnostics.Stopwatch.GetTimestamp() - startedTimestamp;
            return ticks * 1000d / System.Diagnostics.Stopwatch.Frequency;
        }

        private static Material _templateUnlitParticle;
        private static Material _templateLitTransparent;

        /// <summary>
        /// Clones Better Armory's bundled, HDRP-verified <c>Y4NGZ/WeaponVFX/ParticleUnlit</c>
        /// material from <see cref="MuzzleFlash01"/> so runtime particles (flares, cryo mist,
        /// charred smoke/embers, shield sparks) never hit uncompiled <c>HDRP/Unlit</c> transparent
        /// variants.
        /// </summary>
        internal static Material CreateUnlitParticleMaterial(string name, Texture2D texture, Color color, bool additive)
        {
            if (_templateUnlitParticle == null)
            {
                GameObject prefab = LoadPrefab(MuzzleFlash01);
                if (prefab != null)
                {
                    foreach (Renderer r in prefab.GetComponentsInChildren<Renderer>(true))
                    {
                        Material sm = r != null ? r.sharedMaterial : null;
                        if (sm != null && sm.shader != null
                            && string.Equals(sm.shader.name, "Y4NGZ/WeaponVFX/ParticleUnlit", System.StringComparison.Ordinal))
                        {
                            _templateUnlitParticle = sm;
                            break;
                        }
                    }
                }
            }

            Material mat;
            if (_templateUnlitParticle != null)
            {
                mat = new Material(_templateUnlitParticle) { name = name, hideFlags = HideFlags.HideAndDontSave };
            }
            else
            {
                Shader fallback = Shader.Find("Particles/Standard Unlit") ?? Shader.Find("Sprites/Default");
                if (fallback == null) return null;
                mat = new Material(fallback) { name = name, hideFlags = HideFlags.HideAndDontSave };
            }

            if (texture != null)
            {
                if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", texture);
                if (mat.HasProperty("_BaseColorMap")) mat.SetTexture("_BaseColorMap", texture);
            }
            if (mat.HasProperty("_Color")) mat.SetColor("_Color", color);
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", color);
            if (mat.HasProperty("_ScaleScrollSpeed")) mat.SetColor("_ScaleScrollSpeed", new Color(1f, 1f, 0f, 0f));
            if (mat.HasProperty("_Cull")) mat.SetFloat("_Cull", 0f);
            if (mat.HasProperty("_ZWrite")) mat.SetFloat("_ZWrite", 0f);
            if (mat.HasProperty("_SrcBlend")) mat.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
            if (mat.HasProperty("_DstBlend")) mat.SetFloat("_DstBlend", additive ? (float)UnityEngine.Rendering.BlendMode.One : (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            mat.renderQueue = 3000;
            return mat;
        }

        /// <summary>
        /// Clones Better Armory's bundled, HDRP-verified lit transparent Shader Graph material
        /// (<c>Y4NGZ/WeaponVFX/ParticleLit</c>) from <see cref="BulletHoleDefault01"/> for the Cryo
        /// Grenade's translucent ice shards and floor patches, with the decal's alpha shaping reset so
        /// the texture's own alpha shows.
        /// </summary>
        internal static Material CreateLitTransparentMaterial(string name, Texture2D texture, Color color, float smoothness)
        {
            if (_templateLitTransparent == null)
            {
                GameObject prefab = LoadPrefab(BulletHoleDefault01);
                if (prefab != null)
                {
                    foreach (Renderer r in prefab.GetComponentsInChildren<Renderer>(true))
                    {
                        Material sm = r != null ? r.sharedMaterial : null;
                        if (sm != null && sm.shader != null
                            && string.Equals(sm.shader.name, "Y4NGZ/WeaponVFX/ParticleLit", System.StringComparison.Ordinal))
                        {
                            _templateLitTransparent = sm;
                            break;
                        }
                    }
                }
            }

            if (_templateLitTransparent == null)
                return CreateUnlitParticleMaterial(name, texture, color, additive: false);

            var mat = new Material(_templateLitTransparent) { name = name, hideFlags = HideFlags.HideAndDontSave };
            if (texture != null && mat.HasProperty("_BaseColorMap"))
                mat.SetTexture("_BaseColorMap", texture);
            if (mat.HasProperty("_BaseColor"))
                mat.SetColor("_BaseColor", color);
            if (mat.HasProperty("_AlphaPower"))
                mat.SetFloat("_AlphaPower", 1f);
            if (mat.HasProperty("_AlphaIntensity"))
                mat.SetFloat("_AlphaIntensity", 1f);
            if (mat.HasProperty("_Saturation"))
                mat.SetFloat("_Saturation", 1f);
            if (mat.HasProperty("_Smoothness"))
                mat.SetFloat("_Smoothness", smoothness);
            return mat;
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
