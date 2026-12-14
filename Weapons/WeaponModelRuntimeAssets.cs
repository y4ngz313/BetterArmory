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
    /// audio on a hitscan firearm, silence on any other weapon / placeholder box), which is audible
    /// or visible but not fatal.
    /// </summary>
    internal sealed class WeaponModelAssetSet
    {
        /// <summary>Matches <see cref="WeaponConfig.Id"/>.</summary>
        public string WeaponId;

        /// <summary>The <c>.armorybundle</c> file the assets ship in. This is the ONLY
        /// route: nothing else opens the file for us, so the <c>LoadFromFile</c> path below is the
        /// main road rather than a fallback. See the type doc for why the extension is not
        /// <c>.lethalbundle</c>.</summary>
        public string BundleName;

        /// <summary>World-model prefab addressable, or null for a weapon with no model yet.</summary>
        public string ModelAssetName;

        /// <summary>Authored fire variations, cycled by <see cref="Y4NGZWeaponBase"/> (picked at random
        /// when <see cref="WeaponConfig.RandomizeFireClips"/> is set). Null/empty = the weapon has
        /// none bundled and the vanilla fallback fills the slot.</summary>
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

        /// <summary>Projectile prefab addressable in the same bundle, or null when this bundle
        /// carries none (the Net Gun's nets ship in their own bundle, see
        /// <see cref="NetGunNetAssets"/>). Forward is +Z and the pivot sits at the nose; loaded by
        /// <see cref="WeaponModelRuntimeAssets.LoadProjectilePrefab"/>.</summary>
        public string ProjectileAssetName;

        /// <summary>Names of the world model's descendants whose renderers show the round seated in
        /// the weapon, or null for a weapon that shows none. <see cref="Y4NGZWeaponBase"/> hides
        /// them the moment the round is fired and shows them again while one is loaded, on the
        /// world model and on the local holder's first-person prop, which carries the same
        /// names.</summary>
        public string[] SeatNodeNames;

        /// <summary>The world model's controller is driven by the <c>FireOut</c>/<c>Fire</c>/<c>Reload</c>
        /// triggers instead of the Rest/Fire/Reload state names. Opt-in per weapon:
        /// <see cref="WeaponPropAnimation"/> uses trigger mode only when this is set AND the
        /// controller has the parameter, so every other weapon keeps the state-name path. A shot
        /// sets <c>FireOut</c> when present (the launcher keeps priority), else <c>Fire</c>, else
        /// plays the <c>Fire</c> state.</summary>
        public bool WorldPropUsesTriggers;
    }

    /// <summary>
    /// Loads native-weapon world models and authored audio from their <c>.armorybundle</c>s.
    ///
    /// Bundled materials are never the pack's originals: those are URP Lit and would render
    /// magenta under Lethal Company's HDRP, so each builder ports them to flat HDRP/Lit
    /// (the pack ships no textures — every map slot is empty).
    ///
    /// <b>Why <c>.armorybundle</c> and not <c>.lethalbundle</c>.</b>
    /// LethalLevelLoader claims the <c>.lethalbundle</c> extension: at chainloader time it async-loads
    /// EVERY file matching that glob anywhere under <c>plugins/</c>, whether or not the bundle holds
    /// LLL content — and none of Better Armory's five bundles do. That produced a same-file double
    /// load against our synchronous <c>Awake</c> load (the <c>GetAllLoadedAssetBundles</c> guard
    /// cannot see an LLL load still in flight), which Unity rejects as a duplicate-bundle error, and
    /// with DiFFoZ's Faster Load AssetBundles patcher in the mix the resulting failures tripped an
    /// LLL 1.7.11 counting bug that softlocked the main menu on the second boot. Renaming the files
    /// off the claimed extension means only we open
    /// them. The <c>.animationbundle</c> files are unaffected and keep their extension.
    /// </summary>
    internal static class WeaponModelRuntimeAssets
    {
        private static readonly WeaponModelAssetSet[] Catalog =
        {
            new WeaponModelAssetSet
            {
                WeaponId = WeaponLandmarkCatalog.MX16A4Id,
                BundleName = "y4ngz-upgrades-mx16a4.armorybundle",
                ModelAssetName = "Y4NGZ_MX16A4",

                // Real pack audio: the FPSAnimationPack ships the MX16A4's own six WAVs
                // (S_MX16A4_Fire_A..D + both reloads), so nothing here is a placeholder.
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

                // Seconds from the shot, the same t=0 as the prop Y4NGZ_Kar98K_Fire clip. The
                // clips have lead-in: Bolt_Open handle click 0.36 s, back stop onset 0.58 s;
                // Bolt_Close forward hit 0.46-0.50 s, lock 0.71-0.73 s (measured offline). Prop bolt keys:
                // handle lift 0.433-0.500 s, fully back 0.633 s,
                // fully forward 0.833 s, locked 0.967 s. Open at 0.053333 puts the back stop on
                // 0.633 s (handle click 0.413 s). Close at 0.3 puts the forward hit at 0.80 s and
                // the lock at 1.01 s (at most 33 ms early, 63 ms late). Both stay below the
                // 0.966667 s bolt-cycle fire gate.
                FireMechanicalClipNames = new[]
                {
                    "Y4NGZ_Kar98K_Reload_Open",
                    "Y4NGZ_Kar98K_Reload_Close",
                },
                FireMechanicalClipDelaySeconds = new[] { 0.053333f, 0.3f },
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
            new WeaponModelAssetSet
            {
                // One bundle carries the launcher, its rocket and its audio, so a single
                // missing file is the whole availability question (WeaponConfig.RequiresWorldBundle).
                WeaponId = WeaponLandmarkCatalog.Rpg7Id,
                BundleName = "ba-rpg7-world.armorybundle",
                ModelAssetName = "BA_RPG7_World",
                ProjectileAssetName = "BA_RPG7_Rocket",
                SeatNodeNames = new[] { WeaponPropAnimation.RocketSeatName },
                // Four launch takes, picked at random per shot (WeaponConfig.RandomizeFireClips).
                FireClipNames = new[]
                {
                    "RPG7_Fire_01",
                    "RPG7_Fire_02",
                    "RPG7_Fire_03",
                    "RPG7_Fire_04",
                },
                // One authored reload recording serves both cases: the tube is empty after every
                // shot, so the tactical reload never happens in practice.
                ReloadTacClipName = "RPG7_Reload",
                ReloadEmptyClipName = "RPG7_Reload",
                WorldPropUsesTriggers = true,
            },
            new WeaponModelAssetSet
            {
                // One bundle carries the saw and its five engine/pull clips (Chainsaw_IdleLoop,
                // Chainsaw_RunningLoop, Chainsaw_Rev, Chainsaw_PullCatch, Chainsaw_PullFail).
                // The four cut loops ship separately in ba-chainsaw-cut-audio.armorybundle.
                // The engine/pull clips are loaded by name through LoadClip by the chainsaw driver, not through the
                // fire and reload slots below, because the saw never fires and its pull is not a reload.
                WeaponId = WeaponLandmarkCatalog.ChainsawId,
                BundleName = "ba-chainsaw-world.armorybundle",
                ModelAssetName = "BA_Chainsaw_World",
                // The world prop's controller carries one `Revving` bool and no FireOut/Reload
                // triggers.
                WorldPropUsesTriggers = false,
            },
            new WeaponModelAssetSet
            {
                // The axe's bundle carries the model only; its swing and hit sounds come from
                // MeleeImpactAudioRules, not from this bundle. A swing is not a shot and
                // the axe never reloads, so the fire and reload slots below stay empty. Absent, the
                // axe stays hidden from the shop and the interiors.
                WeaponId = WeaponLandmarkCatalog.FireAxeId,
                BundleName = "ba-fireaxe-world.armorybundle",
                ModelAssetName = "BA_FireAxe_World",
                // Rigid prop: no Animator-driven parts, so no FireOut/Reload triggers.
                WorldPropUsesTriggers = false,
            },
            new WeaponModelAssetSet
            {
                // One bundle carries the extinguisher; its spray hiss is the shared
                // extinguish_hiss fire cue, played by its own driver, not through the fire and
                // reload slots below: a spray is not a shot and the extinguisher never reloads.
                // The bundle ships in runtime-assets-armory; when it is missing the extinguisher
                // stays hidden from the shop and the interiors.
                WeaponId = WeaponLandmarkCatalog.ExtinguisherId,
                BundleName = "ba-extinguisher-world.armorybundle",
                ModelAssetName = "BA_Extinguisher_World",
                // Rigid prop: no Animator-driven parts, so no FireOut/Reload triggers.
                WorldPropUsesTriggers = false,
            },
            new WeaponModelAssetSet
            {
                // The crowbar's bundle carries the model only; its swing and hit sounds come
                // from MeleeImpactAudioRules, not from this bundle. Absent, the crowbar
                // stays hidden from the shop and the interiors.
                WeaponId = WeaponLandmarkCatalog.CrowbarId,
                BundleName = "ba-crowbar-world.armorybundle",
                ModelAssetName = "BA_Crowbar_World",
                // Rigid prop: no Animator-driven parts, so no FireOut/Reload triggers.
                WorldPropUsesTriggers = false,
            },
            new WeaponModelAssetSet
            {
                // The machete's bundle carries the model only; its swing and hit sounds come
                // from MeleeImpactAudioRules, not from this bundle. Absent, the machete
                // stays hidden from the shop and the interiors.
                WeaponId = WeaponLandmarkCatalog.MacheteId,
                BundleName = "ba-machete-world.armorybundle",
                ModelAssetName = "BA_Machete_World",
                // Rigid prop: no Animator-driven parts, so no FireOut/Reload triggers.
                WorldPropUsesTriggers = false,
            },
            new WeaponModelAssetSet
            {
                WeaponId = WeaponLandmarkCatalog.GrenadeLauncherId,
                BundleName = "ba-grenadelauncher-world.armorybundle",
                ModelAssetName = "BA_GrenadeLauncher_World",
                ProjectileAssetName = "BA_GrenadeLauncher_Shell",
                // The world prop's controller (GrenadeLauncher_Prop) has Triggers `Fire` and
                // `Reload` and no `Rest` state: `Fire` turns the drum one chamber, `Reload` plays
                // the reload take (loading gate open, three 120-degree drum beats, gate shut).
                // Without `Rest`, PlayRest leaves a running reload take alone.
                WorldPropUsesTriggers = true,
            },
            new WeaponModelAssetSet
            {
                WeaponId = WeaponLandmarkCatalog.NetGunId,
                BundleName = "ba-netgun-world.armorybundle",
                ModelAssetName = "BA_NetGun_World",
                // The four corner weights seated on the loaded cartridge leave with the net.
                SeatNodeNames = new[]
                {
                    "NG_SeatedCornerWeight_1",
                    "NG_SeatedCornerWeight_2",
                    "NG_SeatedCornerWeight_3",
                    "NG_SeatedCornerWeight_4",
                },
                WorldPropUsesTriggers = false,
            },
            new WeaponModelAssetSet
            {
                WeaponId = WeaponLandmarkCatalog.RiotShieldId,
                BundleName = "ba-riotshield-world.armorybundle",
                ModelAssetName = "BA_RiotShield_World",
                WorldPropUsesTriggers = false,
            },
        };

        /// <summary>Asset sets registered by external weapons, checked after
        /// <see cref="Catalog"/>.</summary>
        private static readonly List<WeaponModelAssetSet> ExternalSets = new List<WeaponModelAssetSet>();

        /// <summary>The folder each external bundle ships in, by bundle name. A bundle not
        /// listed here resolves beside Better Armory's own DLL.</summary>
        private static readonly Dictionary<string, string> ExternalBundleDirectories =
            new Dictionary<string, string>(System.StringComparer.Ordinal);

        internal static WeaponModelAssetSet ById(string weaponId)
        {
            if (string.IsNullOrEmpty(weaponId))
                return null;

            foreach (WeaponModelAssetSet set in Catalog)
            {
                if (set != null && string.Equals(set.WeaponId, weaponId, System.StringComparison.Ordinal))
                    return set;
            }

            for (int i = 0; i < ExternalSets.Count; i++)
            {
                WeaponModelAssetSet set = ExternalSets[i];
                if (string.Equals(set.WeaponId, weaponId, System.StringComparison.Ordinal))
                    return set;
            }

            return null;
        }

        /// <summary>
        /// Adds an external weapon's asset set. Its bundle resolves in
        /// <paramref name="directory"/>, the registering assembly's folder, instead of beside Better
        /// Armory's DLL. A null set or one without a <see cref="WeaponModelAssetSet.WeaponId"/> is
        /// ignored.
        /// </summary>
        internal static void AddExternal(WeaponModelAssetSet set, string directory)
        {
            if (set == null || string.IsNullOrEmpty(set.WeaponId))
                return;

            ExternalSets.Add(set);
            if (!string.IsNullOrWhiteSpace(set.BundleName) && !string.IsNullOrEmpty(directory))
                ExternalBundleDirectories[set.BundleName] = directory;
        }

        /// <summary>The folder <paramref name="bundleName"/> ships in: the one its external weapon
        /// registered, else Better Armory's own.</summary>
        private static string BundleDirectory(string bundleName)
        {
            if (bundleName != null && ExternalBundleDirectories.TryGetValue(bundleName, out string directory))
                return directory;

            return Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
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

        /// <summary>Projectile addressables that failed to resolve, so the miss warns once and a
        /// per-shot caller does not re-probe every loaded bundle after the first failure.</summary>
        private static readonly HashSet<string> ProjectileMisses = new HashSet<string>();

        /// <summary>Named prefabs that failed to resolve, per (weapon, asset), so a miss is probed
        /// and warned about once; see <see cref="LoadNamedPrefab"/>.</summary>
        private static readonly HashSet<(string WeaponId, string AssetName)> NamedPrefabMisses =
            new HashSet<(string WeaponId, string AssetName)>();

        /// <summary>Name of the bundle an asset resolved from, or null if it never resolved.</summary>
        internal static string SourceFor(string assetName)
        {
            return assetName != null && SourceByAsset.TryGetValue(assetName, out string source)
                ? source
                : null;
        }

        /// <summary>
        /// Whether this weapon's world model could be produced, WITHOUT producing it — the question
        /// <see cref="WeaponHostingApi.IsWeaponAvailable"/> asks so an external host can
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

            string dllDir = BundleDirectory(set.BundleName);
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
        /// The weapon's projectile prefab, cached; null when the weapon fires no projectile
        /// or its bundle does not provide it. Never throws. A miss warns once per asset and is
        /// remembered: our own bundle is opened at most once per session, so a failed lookup cannot
        /// start succeeding later, and the shot path asks on every launch.
        /// </summary>
        internal static GameObject LoadProjectilePrefab(string weaponId)
        {
            WeaponModelAssetSet set = ById(weaponId);
            if (set == null || string.IsNullOrWhiteSpace(set.ProjectileAssetName))
                return null;

            string assetName = set.ProjectileAssetName;
            if (PrefabCache.TryGetValue(assetName, out GameObject cached) && cached != null)
                return cached;
            if (ProjectileMisses.Contains(assetName))
                return null;

            GameObject prefab = LoadFromAnyBundle<GameObject>(assetName, set.BundleName);
            if (prefab != null)
            {
                PrefabCache[assetName] = prefab;
                return prefab;
            }

            ProjectileMisses.Add(assetName);
            Plugin.Log?.LogWarning(
                $"[Y4NGZWeaponModel] Projectile '{assetName}' could not be loaded. Missing {set.BundleName}? " +
                $"'{weaponId}' cannot launch until it is present.");
            return null;
        }

        /// <summary>
        /// Any other prefab from this weapon's own bundle (e.g. a surface the weapon spawns
        /// itself), cached; null when the weapon or the asset is unknown. Never throws. A missing
        /// bundle FILE stays silent here, because <see cref="EnsureBundleLoaded"/> already warned
        /// once for it; a bundle that is there but lacks the asset warns once per (weapon, asset).
        /// Either miss is remembered, for the same reason as <see cref="LoadProjectilePrefab"/>'s.
        /// </summary>
        internal static GameObject LoadNamedPrefab(string weaponId, string assetName)
        {
            WeaponModelAssetSet set = ById(weaponId);
            if (set == null || string.IsNullOrWhiteSpace(assetName))
                return null;

            if (PrefabCache.TryGetValue(assetName, out GameObject cached) && cached != null)
                return cached;
            if (NamedPrefabMisses.Contains((weaponId, assetName)))
                return null;

            GameObject prefab = LoadFromAnyBundle<GameObject>(assetName, set.BundleName);
            if (prefab != null)
            {
                PrefabCache[assetName] = prefab;
                return prefab;
            }

            NamedPrefabMisses.Add((weaponId, assetName));
            if (OwnBundleLoaded(set.BundleName))
            {
                Plugin.Log?.LogWarning(
                    $"[Y4NGZWeaponModel] '{assetName}' is not in {set.BundleName}; '{weaponId}' uses its " +
                    "placeholder for it.");
            }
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
        /// Multi-mesh HDRP material transfer for first-person props (MGL-6 Grenade Launcher with
        /// reflex lens, Net Gun with three painted materials, Riot Shield with transparent polycarbonate
        /// viewing window). Copies each child renderer's exact HDRP material array and shadow settings
        /// from the shipped world prefab by GameObject name. Returns true when at least two distinct
        /// named child renderers matched (single-mesh weapons fall through to <see cref="LoadWeaponMaterials"/>).
        /// </summary>
        internal static bool TryApplyWorldMaterialsByRendererName(string weaponId, Transform propRoot)
        {
            if (string.IsNullOrEmpty(weaponId) || propRoot == null)
                return false;

            WeaponModelAssetSet set = ById(weaponId);
            GameObject prefab = LoadPrefab(set);
            if (prefab == null)
                return false;

            Renderer[] srcRenderers = prefab.GetComponentsInChildren<Renderer>(true);
            if (srcRenderers == null || srcRenderers.Length < 2)
                return false;

            var byName = new Dictionary<string, Renderer>(System.StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < srcRenderers.Length; i++)
            {
                Renderer r = srcRenderers[i];
                if (r == null || r.sharedMaterials == null || r.sharedMaterials.Length == 0)
                    continue;
                if (!byName.ContainsKey(r.gameObject.name))
                    byName[r.gameObject.name] = r;
            }
            if (byName.Count < 2)
                return false;

            Renderer[] dstRenderers = propRoot.GetComponentsInChildren<Renderer>(true);
            int matched = 0;
            for (int i = 0; i < dstRenderers.Length; i++)
            {
                Renderer dst = dstRenderers[i];
                if (dst == null) continue;
                if (byName.TryGetValue(dst.gameObject.name, out Renderer src))
                {
                    dst.sharedMaterials = src.sharedMaterials;
                    dst.shadowCastingMode = src.shadowCastingMode;
                    dst.receiveShadows = src.receiveShadows;
                    matched++;
                }
            }
            return matched >= 2;
        }

        /// <summary>
        /// Load an authored clip, or null when this weapon has none. Null is a supported outcome:
        /// on a hitscan firearm the registry fills the six vanilla-backed slots from the vanilla
        /// shotgun rather than leaving the weapon silent, and only the slots that actually resolved
        /// stop sounding like a shotgun; every other weapon's missing clip is silent.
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

            // A missing bundle FILE was already warned about once by EnsureBundleLoaded; repeating
            // it here for every slot of a weapon that ships no bundle yet is noise.
            if (OwnBundleLoaded(set.BundleName))
            {
                string fallback = NativeWeaponRegistry.BorrowsVanillaShotgunAudio(WeaponCatalog.ById(set.WeaponId))
                    ? "That sound is silent unless its slot is one the vanilla shotgun fills."
                    : "That sound is silent.";
                Plugin.Log?.LogWarning(
                    $"[Y4NGZWeaponModel] Audio '{assetName}' could not be loaded from {set.BundleName}. {fallback}");
            }
            return null;
        }

        /// <summary>True once this weapon's own bundle file has been opened. False after a lookup
        /// means the file was absent or failed to load, which <see cref="EnsureBundleLoaded"/>
        /// has already warned about once.</summary>
        private static bool OwnBundleLoaded(string bundleName)
        {
            return !string.IsNullOrWhiteSpace(bundleName)
                && OwnBundles.TryGetValue(bundleName, out AssetBundle own)
                && own != null;
        }

        private static T LoadFromAnyBundle<T>(string assetName, string bundleName) where T : Object
        {
            foreach (AssetBundle loaded in AssetBundle.GetAllLoadedAssetBundles())
            {
                // LoadAsset on a streamed scene bundle throws, and after a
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

            string dllDir = BundleDirectory(bundleName);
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
