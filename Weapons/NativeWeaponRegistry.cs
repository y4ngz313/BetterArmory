using System;
using System.Collections.Generic;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Builds and registers the native weapon generation (#91).
    ///
    /// Unlike <see cref="WeaponRegistry"/>, nothing here clones a vanilla prefab: the prefab, the
    /// <see cref="Item"/> and the <see cref="NetworkObject"/> are all built from scratch, so weight,
    /// two-handedness, grab animation, magazine and sync flags are authored rather than inherited.
    ///
    /// The recipe — runtime-added <c>NetworkObject</c>, MD5-stable <c>GlobalObjectIdHash</c>,
    /// from-scratch <c>Item</c>, DawnLib registration — is the one the replication spike PROVED IN
    /// GAME on 2026-07-26 (round 2, two clients: spawn replicated, ownership transferred both
    /// directions, client rejoin was clean, save data round-tripped). It is copied deliberately
    /// rather than reinvented.
    ///
    /// <b>Registration timing.</b> Because nothing here depends on a vanilla prefab being loaded,
    /// this can and does run from the earliest pre-host hook, which is where DawnLib wants network
    /// prefabs registered. <see cref="WeaponRegistry"/> cannot do that — it needs the vanilla
    /// shotgun — and that difference is one of the reasons the native path exists.
    /// </summary>
    internal static class NativeWeaponRegistry
    {
        private const string LogPrefix = "[Y4NGZNative]";

        private const int PropsLayer = 6;
        private const int ScanNodeFallbackLayer = 22;

        /// <summary>Keeps the item root clear of the floor. <c>PlayerControllerB</c>'s grab-visibility
        /// linecast targets the root, not the visual, so a root sitting flush on the ground reads as
        /// occluded and the item becomes ungrabbable.</summary>
        private const float RootGroundOffset = 0.06f;

        private static readonly Dictionary<string, GameObject> Prefabs = new Dictionary<string, GameObject>();
        private static readonly Dictionary<string, Item> Items = new Dictionary<string, Item>();
        private static readonly List<GameObject> PrefabHolders = new List<GameObject>();

        private static bool _registered;
        private static Material _placeholderMaterial;

        internal static GameObject PrefabFor(string configId) =>
            Prefabs.TryGetValue(configId ?? string.Empty, out GameObject prefab) ? prefab : null;

        internal static Item ItemFor(string configId) =>
            Items.TryGetValue(configId ?? string.Empty, out Item item) ? item : null;

        /// <summary>How many native weapons are actually registered. Exists so the caller can log a
        /// POSITIVE receipt: "no weapons registered" and "registration never ran" produced identical
        /// silence before #277, which is what made the unpatch bug invisible for a whole session.</summary>
        internal static int RegisteredCount => Prefabs.Count;

        /// <summary>Idempotent, and independent of any vanilla asset, so it is safe from the earliest
        /// pre-host hook. Returns true once every native weapon is registered.</summary>
        internal static bool TryRegisterAll()
        {
            if (_registered)
                return true;

            try
            {
                foreach (WeaponConfig config in WeaponCatalog.AllNative())
                    BuildAndRegister(config);

                _registered = true;
                ArmoryContentConfig.WeaponApplied += OnWeaponApplied;

                // One receipt, on the pass that flipped _registered — never on the idempotent
                // re-entries that follow it from the later hooks (#277).
                if (Prefabs.Count > 0)
                    Plugin.Log?.LogInfo($"{LogPrefix} Registered {Prefabs.Count} native weapons.");
                else
                    Plugin.Log?.LogWarning(
                        $"{LogPrefix} Registered 0 native weapons: the native weapon catalog yielded no " +
                        "entries. No Y4NGZ weapon will appear in game.");

                // The Items above carry no foley yet. Land whatever the pool has already decoded
                // before any spawn, and start the pool load if nothing has (#647); the one-shot
                // decode's own completion pass covers the rest.
                if (Prefabs.Count > 0)
                    WeaponSoundRegistry.TryApplyAll();

                return true;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"{LogPrefix} Native weapon registration failed (other gameplay continues): {e}");
                return false;
            }
        }

        /// <summary>
        /// Builds one externally registered weapon (#595). Before the native pass has run this
        /// does nothing, because <see cref="TryRegisterAll"/> walks
        /// <see cref="WeaponCatalog.AllNative"/>, which already holds the weapon, and builds it in
        /// catalog order. After that pass it builds the weapon now; an id that already has a
        /// prefab is skipped, so a repeat call is harmless.
        /// </summary>
        internal static void RegisterLate(WeaponConfig config)
        {
            if (!_registered || config == null)
                return;

            try
            {
                int before = Prefabs.Count;
                BuildAndRegister(config);
                // A weapon registered after the pool settled would keep null foley until the next
                // StartOfRound otherwise (#647).
                if (Prefabs.Count > before)
                    WeaponSoundRegistry.TryApplyAll();
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError(
                    $"{LogPrefix} Late registration of {config.DisplayName} failed (other gameplay continues): {e}");
            }
        }

        private static void BuildAndRegister(WeaponConfig config)
        {
            if (config == null || PrefabFor(config.Id) != null)
                return;

            GameObject prefab = BuildPrefab(config, out GameObject holder);
            Item item = BuildItemProperties(config, prefab);

            Y4NGZWeaponBase weapon = prefab.GetComponent<Y4NGZWeaponBase>();
            if (weapon == null)
                throw new InvalidOperationException($"Generated native weapon prefab '{config.Id}' has no Y4NGZWeaponBase.");

            weapon.itemProperties = item;
            item.spawnPrefab = prefab;

            DawnLibCompat.FixMixerGroups(prefab);
            DawnLibCompat.RegisterNetworkPrefab(prefab);
            string weaponId = config.Id;
            // Fixed now, so a change to the mode, a toggle or the rarity applies at the next launch. A
            // RequiresWorldBundle weapon whose bundle is absent still registers here — the network
            // prefab list must match across peers — but never lists or spawns.
            AcquisitionMode mode = ArmoryContentConfig.Acquisition;
            WeaponAcquisitionInput acquisition = ArmoryContentConfig.AcquisitionInput(config);
            int interiorWeight = WeaponAcquisition.InteriorWeight(mode, acquisition);
            // An external weapon may weigh each moon itself, from a list it fixes now around the
            // rarity, whenever finds are allowed: a moon it names keeps its own weight at rarity 0.
            Func<ScrapMoon, int> interiorMoonWeight = null;
            if (WeaponAcquisition.FindsAllowed(mode, acquisition)
                && ExternalWeapons.TryGet(weaponId, out ExternalWeapon external) && external.InteriorMoonWeight != null)
            {
                try
                {
                    interiorMoonWeight = external.InteriorMoonWeight(Math.Max(0, acquisition.InteriorSpawnRarity));
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogError(
                        $"{LogPrefix} {config.DisplayName}'s per-moon interior weights threw; it registers its " +
                        $"fixed interior weight {interiorWeight} on every moon instead: {e}");
                }
            }

            DawnLibCompat.RegisterItem(
                weaponId,
                item,
                shopEnabled: () => ArmoryContentConfig.IsWeaponInShop(config),
                shopPrice: () => ArmoryContentConfig.WeaponShopPrice(weaponId, config.ShopPrice),
                shopDescription: config.ShopDescription,
                interiorWeight: interiorWeight,
                interiorMoonWeight: interiorMoonWeight);

            Prefabs[config.Id] = prefab;
            Items[config.Id] = item;
            if (holder != null)
                PrefabHolders.Add(holder);

            NetworkObject networkObject = prefab.GetComponent<NetworkObject>();
            bool hidden = IsHiddenForMissingBundle(config);
            Plugin.Log?.LogInfo(
                $"{LogPrefix} Registered native {config.DisplayName} " +
                $"(hash={networkObject?.GlobalObjectIdHash ?? 0u}, magazine={config.MagazineSize}, " +
                $"rpm={config.RoundsPerMinute}, ammo={config.AmmoType}" +
                (hidden ? ", hidden: world bundle missing" : string.Empty) +
                $"): interior weight {interiorWeight}" +
                (interiorMoonWeight != null ? ", per moon from its own list" : string.Empty) +
                $" (Acquisition Mode {mode}).");
        }

        /// <summary>Per-weapon answer of <see cref="IsHiddenForMissingBundle"/>, decided once: our
        /// own bundle files do not appear or vanish mid-session, and the shop asks on every redraw.</summary>
        private static readonly Dictionary<string, bool> HiddenForMissingBundle =
            new Dictionary<string, bool>(StringComparer.Ordinal);

        /// <summary>
        /// True when a <see cref="WeaponConfig.RequiresWorldBundle"/> weapon's world bundle is not
        /// present (#531): the shop and the interior pools skip it, while its Item and network prefab
        /// stay registered so every peer's prefab list still matches.
        /// Uses <see cref="WeaponModelRuntimeAssets.AssetsAvailable"/>, which probes without loading
        /// the bundle. Warns once per weapon per session and never throws.
        /// </summary>
        internal static bool IsHiddenForMissingBundle(WeaponConfig config)
        {
            if (config == null || !config.RequiresWorldBundle)
                return false;

            if (HiddenForMissingBundle.TryGetValue(config.Id, out bool hidden))
                return hidden;

            try
            {
                hidden = !WeaponModelRuntimeAssets.AssetsAvailable(config.Id);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] {config.DisplayName} bundle probe failed: {e.Message}");
                hidden = true;
            }

            HiddenForMissingBundle[config.Id] = hidden;
            if (hidden)
            {
                string bundleName = WeaponModelRuntimeAssets.ById(config.Id)?.BundleName ?? "(no bundle entry)";
                Plugin.Log?.LogWarning(
                    $"[Y4NGZWeapons] {config.DisplayName} world bundle {bundleName} not found; " +
                    $"{config.DisplayName} is hidden from the shop and interiors.");
            }

            return hidden;
        }

        private static GameObject BuildPrefab(WeaponConfig config, out GameObject holder)
        {
            // Inactive holder: the template never becomes active-in-hierarchy, so no Awake/Start runs
            // on it, while activeSelf stays true so generic spawners produce working instances.
            holder = new GameObject("Y4NGZ_" + config.Id + "_InactiveHolder");
            holder.hideFlags = HideFlags.HideAndDontSave;
            holder.SetActive(false);
            UnityEngine.Object.DontDestroyOnLoad(holder);

            var root = new GameObject("Y4NGZ_" + config.Id + "_Prefab");
            root.transform.SetParent(holder.transform, false);
            root.hideFlags = HideFlags.None;
            root.layer = PropsLayer;
            SetTagSafe(root, "PhysicsProp");

            NetworkObject networkObject = root.AddComponent<NetworkObject>();
            networkObject.SynchronizeTransform = true;
            networkObject.SceneMigrationSynchronization = true;
            networkObject.SpawnWithObservers = true;
            networkObject.DontDestroyWithOwner = true;
            // Must be false to match vanilla GrabbableObject prefabs (ShotgunItem, ShovelItem,
            // FlashlightItem). AddComponent<NetworkObject>() defaults this to true, which causes
            // Unity Netcode to throw NotServerException when vanilla SyncShipUnlockablesClientRpc
            // or GrabObjectClientRpc reparents the item locally on clients (leaving ship weapons
            // displaced outside the ship on join; BetterArmory#13).
            networkObject.AutoObjectParentSync = false;
            AssignStableNetworkHash(networkObject, config);

            Rigidbody body = root.AddComponent<Rigidbody>();
            body.isKinematic = true;
            body.useGravity = false;
            body.mass = 1f;
            body.drag = 0.15f;
            body.angularDrag = 4f;

            AudioSource audio = root.AddComponent<AudioSource>();
            audio.playOnAwake = false;
            audio.spatialBlend = 1f;
            audio.dopplerLevel = 0f;
            audio.maxDistance = 60f;
            audio.rolloffMode = AudioRolloffMode.Linear;

            Y4NGZWeaponBase weapon = root.AddComponent<Y4NGZWeaponBase>();
            weapon.ConfigId = config.Id;
            weapon.SafetyOn = config.StartsWithSafetyOn;
            ApplyWeaponVfxConfig(weapon, config);
            // Chainsaw (#531): its rev, pull, contact and presentation driver rides the prefab, so
            // every instance on every peer has it before the weapon first looks it up.
            if (config.FireMode == WeaponFireMode.Melee)
                root.AddComponent<ChainsawDriver>();
            // Melee swing (#675): its cadence, swing presentation and host hit sweep ride the prefab
            // on the same terms.
            if (config.FireMode == WeaponFireMode.MeleeSwing)
                root.AddComponent<MeleeSwingDriver>();
            // Extinguisher (#675): its held spray, charge, host cone sweep and spray presentation ride
            // the prefab on the same terms.
            if (config.FireMode == WeaponFireMode.ExtinguisherStream)
                root.AddComponent<ExtinguisherStreamDriver>();
            if (config.FireMode == WeaponFireMode.RiotShield)
                root.AddComponent<RiotShieldDriver>();
            weapon.grabbable = true;
            weapon.grabbableToEnemies = true;
            weapon.deactivated = false;
            weapon.isHeld = false;
            weapon.isPocketed = false;
            // isInFactory keeps GrabbableObject's default true, as on vanilla scrap; pickup and
            // entrances rewrite it. The Item is never conductive metal, so lightning never targets it.
            weapon.scrapValue = 0;
            weapon.rotateObject = false;
            weapon.propBody = body;
            weapon.originalScale = Vector3.one;
            weapon.useCooldown = 0f; // cadence is enforced by the weapon itself, not by RequireCooldown
            weapon.customGrabTooltip = "Pick up " + config.DisplayName;

            WeaponLandmarks landmarks = WeaponLandmarkCatalog.ById(config.Id);
            MeshRenderer renderer = BuildVisual(root, config, landmarks);

            // Derived from the visual root's ACTUAL transform, not from the raw authored bounds.
            // The mount is config-tunable now, and a rotated visual with an unrotated collider would
            // leave a 13 cm pistol with a grab volume pointing the wrong way — the kind of silent
            // mismatch that reads in game as "sometimes I cannot pick it up".
            Bounds mounted = ResolveMountedBounds(root, landmarks);
            Bounds pickup = landmarks != null
                ? config.ResolvePickupColliderBounds(mounted)
                : new Bounds(new Vector3(0f, 0.02f, 0f), new Vector3(0.06f, 0.15f, 0.24f));
            BoxCollider collider = root.AddComponent<BoxCollider>();
            collider.isTrigger = false;
            collider.size = pickup.size;
            collider.center = pickup.center;
            collider.gameObject.layer = PropsLayer;
            SetTagSafe(collider.gameObject, "PhysicsProp");

            weapon.propColliders = new Collider[] { collider };
            weapon.mainObjectRenderer = renderer;

            BuildScanNode(root, collider, config);
            return root;
        }

        /// <summary>
        /// Re-apply the config mount to a LIVE instance, so position, rotation and scale can be
        /// dialled in by respawning rather than by restarting the game.
        ///
        /// <b>Why this is not optional.</b> Everything in <see cref="BuildPrefab"/> runs once, at
        /// pre-host registration, behind the <c>_registered</c> latch. Without this, every candidate
        /// mount value costs a full game restart.
        ///
        /// The grab collider is recomputed alongside, because it is derived from the visual root's
        /// live transform. Scaling the model without it would grow the gun and leave the volume you
        /// actually pick up at its old size.
        /// </summary>
        internal static void RetuneInstance(GameObject instance, WeaponConfig config)
        {
            if (instance == null || config == null)
                return;

            ApplyWeaponVfxConfig(instance.GetComponent<Y4NGZWeaponBase>(), config);

            WeaponLandmarks landmarks = WeaponLandmarkCatalog.ById(config.Id);
            if (landmarks == null || string.IsNullOrEmpty(landmarks.VisualRootName))
                return;

            Transform visualRoot = instance.transform.Find(landmarks.VisualRootName);
            if (visualRoot == null)
                return;

            try
            {
                visualRoot.localPosition = ResolveVisualPosition(config, landmarks.VisualLocalPosition);
                visualRoot.localEulerAngles = ResolveVisualEuler(config, landmarks.VisualLocalEuler);
                visualRoot.localScale = Vector3.one * ResolveVisualScale(config, landmarks.VisualLocalScale);

                Bounds mounted = ResolveMountedBounds(instance, landmarks);
                var collider = instance.GetComponent<BoxCollider>();
                if (collider != null)
                {
                    Bounds pickup = config.ResolvePickupColliderBounds(mounted);
                    collider.size = pickup.size;
                    collider.center = pickup.center;
                }
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Mount retune failed for '{config.Id}' " +
                    $"(the spawn-time mount stands): {e.Message}");
            }
        }

        /// <summary>Apply the per-weapon effect choice to both prefab templates and live instances.
        /// Keeping this on <see cref="WeaponConfig"/> avoids another weapon-id switch and lets a
        /// respawn pick up presentation tuning through the existing retune path.</summary>
        private static void ApplyWeaponVfxConfig(Y4NGZWeaponBase weapon, WeaponConfig config)
        {
            if (weapon == null || config == null)
                return;

            weapon.MuzzleFlashPrefabName = string.IsNullOrWhiteSpace(config.MuzzleFlashPrefabName)
                ? WeaponVfxRuntimeAssets.MuzzleFlash01
                : config.MuzzleFlashPrefabName;
            weapon.MuzzleFlashScale = Mathf.Max(0.01f, config.MuzzleFlashScale);
        }

        /// <summary>
        /// Mounts the weapon's world model under a child named by
        /// <see cref="WeaponLandmarks.VisualRootName"/>, so <c>ResolvedHostIsAuthoritative</c> returns
        /// true and every landmark, <c>TryGetBore</c>'s muzzle included, resolves in the frame it was
        /// measured in. When no model mounts, a placeholder box sized from the same authored
        /// <see cref="WeaponLandmarks.ModelBounds"/> stands in, so every landmark still resolves and
        /// the weapon still fires.
        /// </summary>
        private static MeshRenderer BuildVisual(GameObject root, WeaponConfig config, WeaponLandmarks landmarks)
        {
            try
            {
                string visualRootName = landmarks != null && !string.IsNullOrEmpty(landmarks.VisualRootName)
                    ? landmarks.VisualRootName
                    : "Y4NGZ_" + config.Id + "Visual";

                var visualRoot = new GameObject(visualRootName);
                visualRoot.transform.SetParent(root.transform, false);
                visualRoot.layer = root.layer;
                if (landmarks != null)
                {
                    // Config wins over the authored value so the held pose can be dialled in without
                    // a rebuild, the same way the cloned generation's Heavy Shotgun and Revolver
                    // mounts are tuned. PROVEN IN GAME 2026-07-27 (M1911): with an all-zero mount
                    // that weapon's bore resolved ~90 deg to the player's right, which put the muzzle
                    // flash in the bottom-right corner of the screen and made it look like the VFX
                    // had failed. The dial is per-weapon; see Plugin.TryGetNativeWeaponVisualConfig.
                    visualRoot.transform.localPosition = ResolveVisualPosition(config, landmarks.VisualLocalPosition);
                    visualRoot.transform.localEulerAngles = ResolveVisualEuler(config, landmarks.VisualLocalEuler);
                    visualRoot.transform.localScale = Vector3.one * ResolveVisualScale(config, landmarks.VisualLocalScale);
                }

                if (TryMountModel(visualRoot, config))
                {
                    // The bundled M1911 is one SkinnedMeshRenderer, and GrabbableObject's
                    // mainObjectRenderer field is typed MeshRenderer, so it stays null here. Checked
                    // against the game rather than assumed: WalkieTalkie is vanilla's only
                    // dereference of that field, and both GrabbableObject.Start's rendering-layer
                    // fixup and EnableItemMeshes iterate SkinnedMeshRenderer on their own pass, so
                    // pocketing and layer setup still apply to a skinned prop.
                    return null;
                }

                GameObject visual = GameObject.CreatePrimitive(PrimitiveType.Cube);
                visual.SetActive(false);
                visual.name = landmarks != null && !string.IsNullOrEmpty(landmarks.PropMeshNode)
                    ? landmarks.PropMeshNode
                    : "Y4NGZ_" + config.Id + "_PlaceholderMesh";
                visual.transform.SetParent(visualRoot.transform, false);

                Collider primitiveCollider = visual.GetComponent<Collider>();
                if (primitiveCollider != null)
                    UnityEngine.Object.DestroyImmediate(primitiveCollider);

                visual.layer = root.layer;
                // A Unity cube primitive is 1x1x1 centred on its origin, so scaling by the authored
                // size and offsetting by the authored centre reproduces the measured box exactly.
                visual.transform.localScale = landmarks != null
                    ? landmarks.ModelBounds.size
                    : new Vector3(0.036f, 0.138f, 0.227f);
                visual.transform.localPosition = landmarks != null
                    ? landmarks.ModelBounds.center
                    : Vector3.zero;
                visual.SetActive(true);

                MeshRenderer renderer = visual.GetComponent<MeshRenderer>();
                Material material = _placeholderMaterial ??= BuildPlaceholderMaterial();
                if (renderer != null && material != null)
                    renderer.sharedMaterial = material;

                return renderer;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Visual build failed for '{config.Id}' " +
                    $"(the weapon still spawns and fires): {e.Message}");
                return null;
            }
        }

        /// <summary>
        /// Instantiate the weapon's real model under the visual root, at identity. The bundled prefab
        /// already carries the frame correction that puts it in the landmark table's +Z-forward /
        /// +Y-up space, which is why this mounts at identity rather than applying a rotation of its
        /// own: the visual root's transform is the tuning dial, and stacking a second correction here
        /// would make that dial mean two different things.
        ///
        /// Returns false when there is no model for this weapon or the bundle did not load, which
        /// leaves the caller to build its placeholder box. A missing bundle must not cost the player
        /// a working weapon.
        /// </summary>
        private static bool TryMountModel(GameObject visualRoot, WeaponConfig config)
        {
            WeaponModelAssetSet assets = config != null ? WeaponModelRuntimeAssets.ById(config.Id) : null;
            if (assets == null || string.IsNullOrEmpty(assets.ModelAssetName))
            {
                // Migrated first-generation weapons keep their proven loose mesh/PNG pipeline;
                // they do not need a new Unity bundle merely to acquire native behavior.
                return config != null
                    && WeaponVisuals.TryMountNativeModel(config.Id, visualRoot) != null;
            }

            try
            {
                GameObject prefab = WeaponModelRuntimeAssets.LoadPrefab(assets);
                if (prefab == null)
                    return false;

                GameObject model = UnityEngine.Object.Instantiate(prefab, visualRoot.transform, false);
                model.name = prefab.name; // Instantiate appends "(Clone)"; the contract matches by name.
                model.transform.localPosition = Vector3.zero;
                model.transform.localRotation = Quaternion.identity;
                model.transform.localScale = Vector3.one;
                SetLayerRecursively(model, visualRoot.layer);

                Plugin.Log?.LogInfo($"{LogPrefix} Mounted the '{config.Id}' model from " +
                    $"{WeaponModelRuntimeAssets.SourceFor(assets.ModelAssetName) ?? "unknown"}.");
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Model mount failed for '{config.Id}' " +
                    $"(falling back to the placeholder box): {e.Message}");
                return false;
            }
        }

        private static void SetLayerRecursively(GameObject root, int layer)
        {
            if (root == null)
                return;
            root.layer = layer;
            for (int i = 0; i < root.transform.childCount; i++)
                SetLayerRecursively(root.transform.GetChild(i).gameObject, layer);
        }

        /// <summary>
        /// The authored model bounds pushed through the visual root's live local transform, as an
        /// axis-aligned box in the item root's frame. Falls back to the raw bounds when no visual
        /// root was built, so a failed visual still yields a sane collider.
        /// </summary>
        private static Bounds ResolveMountedBounds(GameObject root, WeaponLandmarks landmarks)
        {
            if (landmarks == null)
                return new Bounds(Vector3.zero, Vector3.one);

            Transform visualRoot = !string.IsNullOrEmpty(landmarks.VisualRootName)
                ? root.transform.Find(landmarks.VisualRootName)
                : null;
            if (visualRoot == null)
                return landmarks.ModelBounds;

            Vector3 centre = landmarks.ModelBounds.center;
            Vector3 extents = landmarks.ModelBounds.extents;

            bool any = false;
            var mounted = new Bounds();
            for (int i = 0; i < 8; i++)
            {
                var corner = new Vector3(
                    (i & 1) == 0 ? centre.x - extents.x : centre.x + extents.x,
                    (i & 2) == 0 ? centre.y - extents.y : centre.y + extents.y,
                    (i & 4) == 0 ? centre.z - extents.z : centre.z + extents.z);

                // Local-to-local: the landmark values live in the visual root's frame and the
                // collider lives in the item root's, which is exactly the difference the mount adds.
                Vector3 inRoot = root.transform.InverseTransformPoint(visualRoot.TransformPoint(corner));
                if (!any)
                {
                    mounted = new Bounds(inRoot, Vector3.zero);
                    any = true;
                }
                else
                {
                    mounted.Encapsulate(inRoot);
                }
            }

            return mounted;
        }

        /// <summary>
        /// Per-weapon mount override. Each native weapon binds its OWN config entries (named after
        /// its display name), so adding a second native weapon can never silently inherit another
        /// weapon's tuning values — the exact fault the old M1911-guarded version existed to block,
        /// now blocked by construction.
        /// </summary>
        private static Vector3 ResolveVisualPosition(WeaponConfig config, Vector3 authored)
        {
            if (config == null
                || !Plugin.TryGetNativeWeaponVisualConfig(config.Id, out var pos, out _, out _)
                || pos == null)
                return authored;

            Vector3 configured = Plugin.ParseVectorOrDefault(
                pos.Value,
                config.NativeVisualConfigIsDelta ? Vector3.zero : authored);
            return config.NativeVisualConfigIsDelta ? authored + configured : configured;
        }

        private static Vector3 ResolveVisualEuler(WeaponConfig config, Vector3 authored)
        {
            if (config == null
                || !Plugin.TryGetNativeWeaponVisualConfig(config.Id, out _, out var rot, out _)
                || rot == null)
                return authored;

            Vector3 configured = Plugin.ParseVectorOrDefault(
                rot.Value,
                config.NativeVisualConfigIsDelta ? Vector3.zero : authored);
            return config.NativeVisualConfigIsDelta
                ? (Quaternion.Euler(authored) * Quaternion.Euler(configured)).eulerAngles
                : configured;
        }

        private static float ResolveVisualScale(WeaponConfig config, float authored)
        {
            if (config == null
                || !Plugin.TryGetNativeWeaponVisualConfig(config.Id, out _, out _, out var scale)
                || scale == null
                || scale.Value <= 0f)
                return authored;

            return config.NativeVisualConfigIsDelta
                ? authored * scale.Value
                : scale.Value;
        }

        /// <summary>The "&lt;Name&gt; Visual Scale" dial of a weapon whose config is a delta
        /// (<see cref="WeaponConfig.NativeVisualConfigIsDelta"/>) as a multiplier on its authored
        /// size: 1 for any other weapon, an unbound id or a non-positive value.</summary>
        internal static float DeltaVisualScaleMultiplier(string configId)
        {
            WeaponConfig config = WeaponCatalog.ById(configId);
            return config != null
                && config.Id == configId
                && config.NativeVisualConfigIsDelta
                && Plugin.TryGetNativeWeaponVisualConfig(configId, out _, out _, out var scale)
                && scale != null
                && scale.Value > 0f
                ? scale.Value
                : 1f;
        }

        /// <summary>Runtime HDRP shader substitution. A placeholder does not warrant an
        /// authored material; the real weapon materials are gate 3's job.</summary>
        private static Material BuildPlaceholderMaterial()
        {
            try
            {
                Shader shader = Shader.Find("HDRP/Lit") ?? Shader.Find("HDRP/Unlit");
                if (shader == null)
                    return null;

                var material = new Material(shader)
                {
                    name = "Y4NGZ_NativeWeapon_Placeholder",
                    hideFlags = HideFlags.HideAndDontSave,
                };

                var color = new Color(0.16f, 0.16f, 0.18f);
                if (material.HasProperty("_BaseColor"))
                    material.SetColor("_BaseColor", color);
                if (material.HasProperty("_UnlitColor"))
                    material.SetColor("_UnlitColor", color);
                if (material.HasProperty("_Color"))
                    material.SetColor("_Color", color);
                if (material.HasProperty("_Metallic"))
                    material.SetFloat("_Metallic", 0.8f);
                if (material.HasProperty("_Smoothness"))
                    material.SetFloat("_Smoothness", 0.45f);
                return material;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Placeholder material build failed: {e.Message}");
                return null;
            }
        }

        private static void BuildScanNode(GameObject root, BoxCollider propCollider, WeaponConfig config)
        {
            try
            {
                var scanObject = new GameObject("ScanNode");
                scanObject.transform.SetParent(root.transform, false);
                scanObject.layer = ResolveLayer("ScanNode", ScanNodeFallbackLayer);
                scanObject.transform.localPosition = propCollider.center;

                BoxCollider scanCollider = scanObject.AddComponent<BoxCollider>();
                scanCollider.isTrigger = true;
                scanCollider.size = propCollider.size + Vector3.one * 0.1f;

                // RaycastHit.transform resolves to the collider's attached Rigidbody. The weapon
                // root owns a kinematic body, so without its own body this trigger joins the
                // root's compound and vanilla HUDManager reads ScanNodeProperties from the root
                // (none there): no scan label (#608). Vanilla scan nodes under a Rigidbody
                // (player ragdolls, SoccerBall) own a kinematic body for the same reason.
                Rigidbody scanBody = scanObject.AddComponent<Rigidbody>();
                scanBody.isKinematic = true;
                scanBody.useGravity = false;

                ScanNodeProperties scanNode = scanObject.AddComponent<ScanNodeProperties>();
                scanNode.headerText = config.DisplayName;
                scanNode.subText = DescribeWeapon(config);
                scanNode.maxRange = 24;
                scanNode.minRange = 1;
                scanNode.requiresLineOfSight = false;
                scanNode.nodeType = 0;
                scanNode.creatureScanID = -1;
                scanNode.scrapValue = 0;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Scan node setup failed for '{config.DisplayName}': {e.Message}");
            }
        }

        private static string DescribeWeapon(WeaponConfig config)
        {
            // An authored line wins (#543, #595): a weapon that shoots without limit, for one, has
            // no magazine to describe.
            if (config.ScanDescription != null)
                return config.ScanDescription;
            // A melee weapon (#531, #675) has no magazine to describe; its MagazineSize is plumbing only.
            if (config.FireMode == WeaponFireMode.Melee || config.FireMode == WeaponFireMode.MeleeSwing)
                return $"{(config.TwoHanded ? "two-handed" : "one-handed")} melee";
            // An extinguisher (#675) has no rounds either: its MagazineSize is the charge in units.
            if (config.FireMode == WeaponFireMode.ExtinguisherStream)
                return $"{(config.TwoHanded ? "two-handed" : "one-handed")} extinguisher";
            // The pellet-fire firearm (the Heavy Shotgun) reads as a shotgun, not a sidearm, whatever its grip.
            if (config.FireMode == WeaponFireMode.HitscanPellets)
                return $"{config.MagazineSize}-shell shotgun";
            if (config.FireMode == WeaponFireMode.GrenadeLauncherProjectile)
                return $"{config.MagazineSize}-round grenade launcher";
            if (config.FireMode == WeaponFireMode.NetProjectile)
                return "single-shot net launcher";
            if (config.FireMode == WeaponFireMode.RiotShield)
                return "ballistic riot shield";
            return $"{config.MagazineSize}-round {(config.TwoHanded ? "two-handed" : "sidearm")}";
        }

        /// <summary>
        /// The <see cref="Item"/> asset, authored rather than inherited. Every field the issue calls
        /// out as "inherited from the cloned Item" — weight, two-handed flag, grab animation, sync
        /// flags — is set here from <see cref="WeaponConfig"/>.
        /// </summary>
        private static Item BuildItemProperties(WeaponConfig config, GameObject prefab)
        {
            Item item = ScriptableObject.CreateInstance<Item>();
            item.name = "Y4NGZ_" + config.Id + "_Item";
            item.itemName = config.DisplayName;
            item.spawnPositionTypes = new List<ItemGroup>();
            // SyncScrapValuesClientRpc reads both lengths even for items with a single visual.
            item.meshVariants = Array.Empty<Mesh>();
            item.materialVariants = Array.Empty<Material>();

            item.canBeGrabbedBeforeGameStart = config.CanBeGrabbedBeforeGameStart;
            item.disallowUtilitySlot = config.DisallowUtilitySlot;
            item.itemSpawnsOnGround = true;
            item.isScrap = config.IsScrap;
            CopyCatalogValues(config, item, prefab, carry: true);
            item.spawnPrefab = prefab;
            item.requiresBattery = false;
            // Authored hotbar icon (#279). Null until the art ships, which is the pre-#279 state:
            // LC draws a white quad for a null sprite. The ReuseVanillaShotgunItemAssets migration
            // in TryApplyWeaponAudio still fills that null in with the vanilla shotgun icon.
            item.itemIcon = WeaponAssetLoader.LoadIconSprite(config.Id);
            item.grabAnim = config.GrabAnimation;
            item.grabAnimationTime = config.GrabAnimationTime;

            // isDefensiveWeapon raises the player's threat level to enemies
            // (PlayerControllerB.IVisibleThreat.GetThreatLevel adds 2 when it is set). It has nothing
            // to do with the crosshair — see CombatItemClassifier.
            item.isDefensiveWeapon = config.DefensiveWeapon;

            // Netcode flags, chosen deliberately rather than inherited:
            //  - syncUseFunction FALSE: firing carries a muzzle position and direction, which the
            //    inherited ActivateItemRpc cannot express. Shots go through Y4NGZWeaponNet instead,
            //    so letting vanilla also broadcast the activation would fire every shot twice.
            //  - syncInteractLRFunction TRUE: safety and reload-start have no payload beyond the
            //    button, so the already-weaved InteractLeftRight RPC pair carries them for free.
            //    Chainsaw (#531) FALSE: R pulls through its own request/state messages
            //    (ChainsawNet), Q and E do nothing, so the RPC would only add a vanilla round trip
            //    per press for a branch that returns at once on every peer.
            //    A trigger-only weapon (#543, #595) FALSE: it has no safety and no reload, so
            //    nothing rides the RPC. A melee swing (#675) FALSE on the same terms: Q, E and R
            //    do nothing on it, and its swing travels through MeleeSwingNet. An extinguisher
            //    (#675) FALSE too: no safety and no reload, and its spray travels through
            //    ExtinguisherNet.
            bool melee = config.FireMode == WeaponFireMode.Melee;
            bool swing = config.FireMode == WeaponFireMode.MeleeSwing;
            bool spray = config.FireMode == WeaponFireMode.ExtinguisherStream;
            bool shield = config.FireMode == WeaponFireMode.RiotShield;
            item.syncGrabFunction = true;
            item.syncUseFunction = false;
            item.syncDiscardFunction = true;
            item.syncInteractLRFunction = !melee && !swing && !spray && !shield && !config.TriggerOnly;

            item.saveItemVariable = true; // the magazine persists; see GetItemDataToSave
            // Full-auto weapons need the release event: with holdButtonUse set, LC calls
            // ItemActivate(used, buttonDown: false) when the use button comes up, which is what
            // ends the burst in Y4NGZWeaponBase.Update. Semi-auto stays one shot per click, and a
            // melee weapon (#531) keeps it off: it revs on its own polled action (ChainsawInput),
            // default LMB, so vanilla's release edge would have nothing to end. A melee swing (#675)
            // keeps it off too: one press is one swing, and a release ends nothing. An extinguisher
            // (#675) needs the release: it sprays while the use button is held
            // (GrabbableObject.UseItemOnClient, PlayerControllerB.ActivateItem_canceled).
            item.holdButtonUse = config.FireMode == WeaponFireMode.FullAutoHitscan
                || config.FireMode == WeaponFireMode.ExtinguisherStream
                || config.FireMode == WeaponFireMode.RiotShield;
            item.itemIsTrigger = false;   // itemIsTrigger drains insertedBattery, which we do not have

            // The tips are templates naming their actions, resolved with the live keys on each equip
            // (Y4NGZWeaponBase.SetControlTipsForItem). The last tip of a gun is its safety line,
            // rewritten as the safety flips, so the array length is load-bearing. A melee weapon
            // (#531) has no safety: its two lines are the rev and the pull. A weapon with authored
            // lines (#543, #595) takes a copy of them as they are, so the Item never shares the
            // config's array.
            if (melee)
            {
                item.toolTips = new[]
                {
                    "Rev : [{ChainsawRev}]",
                    "Start/rev up : [{ReloadWeapon}]",
                };
            }
            else if (config.ToolTips != null)
            {
                item.toolTips = (string[])config.ToolTips.Clone();
            }
            else
            {
                item.toolTips = new[]
                {
                    "Fire : [{ActivateItem}]",
                    "Reload : [{ReloadWeapon}]",
                    Y4NGZWeaponBase.SafetyOffTip,
                };
            }

            item.verticalOffset = config.VerticalOffset;
            item.floorYOffset = config.FloorYOffset;
            item.allowDroppingAheadOfPlayer = true;
            item.restingRotation = config.RestingRotation;
            item.rotationOffset = config.HeldRotationOffset;
            item.positionOffset = config.HeldPositionOffset;
            item.meshOffset = config.MeshOffset;
            item.canBeInspected = false;
            item.hideFlags = HideFlags.HideAndDontSave;
            UnityEngine.Object.DontDestroyOnLoad(item);
            return item;
        }

        /// <summary>
        /// The values an Item and its prefab carry from <paramref name="config"/>: carry weight and
        /// hands when <paramref name="carry"/> (a clone without its own keeps the vanilla shotgun's),
        /// the scrap value, and the magazine a fresh native instance starts with. The build runs it,
        /// and so does every later <see cref="ArmoryContentConfig.ApplyToCatalogs"/> pass
        /// (<see cref="FollowCatalog"/>).
        /// </summary>
        internal static void CopyCatalogValues(WeaponConfig config, Item item, GameObject prefab, bool carry)
        {
            if (carry)
            {
                item.weight = config.Weight;
                item.twoHanded = config.TwoHanded;
                item.twoHandedAnimation = config.TwoHandedAnimation;
            }
            item.creditsWorth = config.CreditsWorth;
            item.minValue = config.CreditsWorth;
            item.maxValue = config.CreditsWorth;

            Y4NGZWeaponBase weapon = prefab != null ? prefab.GetComponent<Y4NGZWeaponBase>() : null;
            if (weapon != null)
                weapon.Magazine = config.MagazineSize;
        }

        /// <summary>A registered Item and prefab follow the values an ApplyToCatalogs pass wrote;
        /// the local player's carry weight follows a weight change.</summary>
        internal static void FollowCatalog(WeaponConfig config, Item item, GameObject prefab, bool carry)
        {
            float weightBefore = item.weight;
            CopyCatalogValues(config, item, prefab, carry);
            float delta = item.weight - weightBefore;
            if (delta != 0f)
                FollowLocalCarryWeight(item, delta);
        }

        private static void OnWeaponApplied(WeaponConfig config)
        {
            Item item = ItemFor(config.Id);
            if (item == null)
                return;

            try
            {
                FollowCatalog(config, item, PrefabFor(config.Id), carry: true);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} {config.DisplayName}'s Item could not follow the settings in use: {e.Message}");
            }
        }

        /// <summary>
        /// Vanilla adds an item's weight above 1 to its holder's carry weight on the grab and takes
        /// the weight it has then off on the drop. When an Item's weight changes while the local
        /// player carries copies of it, the carry weight moves by the change per copy, so a later
        /// drop takes off what was added.
        /// </summary>
        private static void FollowLocalCarryWeight(Item item, float delta)
        {
            PlayerControllerB player = GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.localPlayerController
                : null;
            if (player == null || player.ItemSlots == null)
                return;

            bool carried = false;
            for (int i = 0; i < player.ItemSlots.Length; i++)
            {
                GrabbableObject slot = player.ItemSlots[i];
                if (slot != null && slot.itemProperties == item)
                {
                    player.carryWeight = Mathf.Clamp(player.carryWeight + delta, 1f, 10f);
                    carried = true;
                }
            }

            StartOfRound round = StartOfRound.Instance;
            if (carried && round != null)
                round.SendChangedWeightEvent();
        }

        /// <summary>Vanilla grabs only a collider tagged <c>PhysicsProp</c>, so an untagged weapon
        /// cannot be picked up.</summary>
        private static void SetTagSafe(GameObject target, string tag)
        {
            try
            {
                target.tag = tag;
            }
            catch (Exception e)
            {
                if (LogGate.Once("BetterArmory.Native.tag:" + tag, LogScope.Session))
                    Plugin.Log?.LogError(
                        $"[BetterArmory.Native] Could not tag {target.name} '{tag}': {e.Message}; native weapons " +
                        $"cannot be picked up this session; check that the game still defines the '{tag}' tag.");
            }
        }

        private static int ResolveLayer(string layerName, int fallback)
        {
            int layer = LayerMask.NameToLayer(layerName);
            return layer >= 0 ? layer : fallback;
        }

        /// <summary>
        /// A deterministic hash, so the same weapon resolves to the same id on every machine and
        /// across sessions. New native weapons use their own ".NativeWeapon." namespace. An
        /// in-place migration may explicitly retain the old ".Weapon." seed so saved identity
        /// survives; its retired clone is never registered in the same build.
        /// </summary>
        private static void AssignStableNetworkHash(NetworkObject networkObject, WeaponConfig config)
        {
            if (networkObject == null || config == null)
                return;

            try
            {
                uint hash;
                using (MD5 md5 = MD5.Create())
                {
                    string generation = config.PreserveLegacyNetworkHash
                        ? ".Weapon."
                        : ".NativeWeapon.";
                    byte[] bytes = md5.ComputeHash(Encoding.UTF8.GetBytes(Plugin.Guid + generation + config.Id));
                    hash = BitConverter.ToUInt32(bytes, 0);
                }

                FieldInfo field =
                    typeof(NetworkObject).GetField("GlobalObjectIdHash",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    ?? typeof(NetworkObject).GetField("<GlobalObjectIdHash>k__BackingField",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                field?.SetValue(networkObject, hash);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Failed to assign network hash for '{config.Id}': {e.Message}");
            }
        }

        // -------------------------------------------------------------------------------------
        // Audio
        // -------------------------------------------------------------------------------------

        /// <summary>
        /// Give every registered native weapon its audio: authored clips where they exist and, on a
        /// hitscan firearm only (<see cref="BorrowsVanillaShotgunAudio"/>, #543), the vanilla
        /// shotgun's SFX in the slots that have none.
        ///
        /// <b>Per slot, not all-or-nothing.</b> This used to borrow vanilla's six clips wholesale,
        /// which meant the M1911 sounded like a pump shotgun even once real clips were available —
        /// REPORTED IN GAME 2026-07-27: "It still uses vanilla shotgun sound effects". Filling slots
        /// individually means each clip that lands stops sounding borrowed, and the ones that have no
        /// source anywhere (dry fire, safety) still make a noise instead of going silent. On an
        /// external-shot weapon, the Chainsaw and the RPG-7 a borrowed shotgun shot, click or rack
        /// only ever sounded wrong, so their empty slots stay silent instead.
        ///
        /// Applied to the prefab template rather than to instances, so <c>Object.Instantiate</c>
        /// carries the clips onto every spawn. Runs from <c>StartOfRound.Awake</c> because the
        /// vanilla shotgun prefab is not loaded at the pre-host registration point.
        /// Idempotent: re-running it simply re-assigns the same clips.
        ///
        /// <b>Grab, pocket and drop are not borrowed any more (#473).</b> They come from
        /// <see cref="WeaponSoundRegistry"/>'s two-clip pool, which does not depend on this prefab
        /// being found, so a null vanilla source can no longer leave <c>grabSFX</c> or
        /// <c>pocketSFX</c> null — the two fields <c>PlayerControllerB</c>'s slot-switch paths play
        /// without a null check.
        /// </summary>
        internal static void TryApplyWeaponAudio()
        {
            try
            {
                ShotgunItem source = FindVanillaShotgunPrefab();
                WeaponSoundRegistry.CaptureVanillaGunBus(source);

                AudioClip vanillaFire = source?.gunShootSFX != null && source.gunShootSFX.Length > 0
                    ? source.gunShootSFX[0]
                    : null;

                foreach (KeyValuePair<string, GameObject> entry in Prefabs)
                {
                    GameObject prefab = entry.Value;
                    Y4NGZWeaponBase weapon = prefab != null ? prefab.GetComponent<Y4NGZWeaponBase>() : null;
                    if (weapon == null)
                        continue;

                    // Keep the first/root source for vanilla grab/pocket/drop. Native held Foley
                    // follows its own emitter; shots keep their separate pitched source.
                    WeaponSoundRegistry.ApplyFoleyBus(prefab.GetComponent<AudioSource>());

                    WeaponModelAssetSet assets = WeaponModelRuntimeAssets.ById(entry.Key);
                    WeaponConfig config = WeaponCatalog.ById(entry.Key);
                    bool borrowsShotgun = BorrowsVanillaShotgunAudio(config);
                    if (config != null && config.ReuseVanillaShotgunItemAssets
                        && source?.itemProperties != null
                        && Items.TryGetValue(entry.Key, out Item migratedItem)
                        && migratedItem != null)
                    {
                        // These object references could not be authored during pre-host native
                        // registration. The old clone inherited them from this exact Item asset.
                        // The icon is the one exception: this runs LATER than BuildItemProperties,
                        // so an unconditional copy would stomp an authored icon (#279). Borrow the
                        // vanilla one only when nothing was authored.
                        if (migratedItem.itemIcon == null)
                            migratedItem.itemIcon = source.itemProperties.itemIcon;
                        // The throw and clink sounds are a gun's, so only a hitscan firearm takes
                        // them (#543).
                        if (borrowsShotgun)
                        {
                            migratedItem.throwSFX = source.itemProperties.throwSFX;
                            migratedItem.clinkAudios = source.itemProperties.clinkAudios;
                        }
                    }

                    AudioClip[] authoredFire = LoadAuthoredFireClips(assets);
                    AudioClip[] fireMechanical = LoadAuthoredClipSlots(
                        assets, assets?.FireMechanicalClipNames);
                    AudioClip reloadTac = WeaponModelRuntimeAssets.LoadClip(assets, assets?.ReloadTacClipName);
                    AudioClip reloadEmpty = WeaponModelRuntimeAssets.LoadClip(assets, assets?.ReloadEmptyClipName);
                    AudioClip reloadStageStart = WeaponModelRuntimeAssets.LoadClip(
                        assets, assets?.ReloadStageStartClipName);
                    AudioClip reloadStageLoop = WeaponModelRuntimeAssets.LoadClip(
                        assets, assets?.ReloadStageLoopClipName);
                    AudioClip reloadStageEnd = WeaponModelRuntimeAssets.LoadClip(
                        assets, assets?.ReloadStageEndClipName);

                    weapon.FireClips = authoredFire;
                    weapon.FireMechanicalClips = fireMechanical;
                    weapon.FireMechanicalClipDelaySeconds = fireMechanical != null
                        ? assets?.FireMechanicalClipDelaySeconds
                        : null;
                    weapon.ReloadTacClip = reloadTac;
                    weapon.ReloadEmptyClip = reloadEmpty;
                    weapon.ReloadStageStartClip = reloadStageStart;
                    weapon.ReloadStageLoopClip = reloadStageLoop;
                    weapon.ReloadStageEndClip = reloadStageEnd;
                    weapon.ReloadSpinClip = null; // loose-only; no bundled or vanilla substitute
                    weapon.ReloadEjectClip = null; // loose-only, like the spin

                    // Vanilla fills only what is still empty, and only on a hitscan firearm (#543):
                    // a shotgun's shot, click, reload and safety on an external-shot weapon, the
                    // Chainsaw or the RPG-7 sounded borrowed, so their unauthored slots stay null
                    // and silent.
                    ShotgunItem fill = borrowsShotgun ? source : null;
                    weapon.FireClip = borrowsShotgun ? vanillaFire : null;
                    weapon.DryFireClip = fill?.noAmmoSFX;
                    weapon.ReloadStartClip = fill?.gunReloadSFX;
                    weapon.ReloadFinishClip = fill?.gunReloadFinishSFX;
                    weapon.SafetyOnClip = fill?.switchSafetyOnSFX;
                    weapon.SafetyOffClip = fill?.switchSafetyOffSFX;

                    int mechanicalCount = CountResolvedClips(fireMechanical);
                    int authoredCount = (authoredFire?.Length ?? 0)
                        + mechanicalCount
                        + (reloadTac != null ? 1 : 0)
                        + (reloadEmpty != null ? 1 : 0)
                        + (reloadStageStart != null ? 1 : 0)
                        + (reloadStageLoop != null ? 1 : 0)
                        + (reloadStageEnd != null ? 1 : 0);

                    // Both authored routes, not just the bundled one. The count above can only see
                    // the bundle, so a weapon whose entire authored mix ships as loose .ogg beside
                    // the DLL — the Heavy Shotgun, the Revolver — used to log 'authored=0 ... vanilla
                    // shotgun fills the rest' while owning fire, dry-fire, per-shell and rack clips
                    // that WeaponSoundRegistry applies four lines below (#356). Declared slots, not
                    // decoded ones: the decode is asynchronous and TryApplyAll re-applies as clips
                    // land, so ownership is the fact this line can state truthfully at this point.
                    string loose = WeaponSoundRegistry.DescribeAuthoredSlots(entry.Key);

                    // Safety is the one slot no authored route claims for any weapon. The other two
                    // are listed only when neither route owns them, so the line stops crediting
                    // vanilla with clips the weapon actually ships. A weapon that is not a hitscan
                    // firearm borrows nothing (#543).
                    var vanillaOwned = new List<string>();
                    if (borrowsShotgun)
                    {
                        vanillaOwned.Add("safety");
                        if (!WeaponSoundRegistry.DeclaresDryFireClip(entry.Key))
                            vanillaOwned.Add("dry fire");
                        if (authoredFire == null && !WeaponSoundRegistry.DeclaresFireClips(entry.Key))
                            vanillaOwned.Add("fire");
                    }

                    Plugin.Log?.LogInfo(
                        $"{LogPrefix} '{entry.Key}' audio: bundled={authoredCount} " +
                        $"(fire x{authoredFire?.Length ?? 0}, fireMechanical={mechanicalCount}, " +
                        $"reloadTac={reloadTac != null}, " +
                        $"reloadEmpty={reloadEmpty != null}, stagedReload=" +
                        $"{reloadStageStart != null}/{reloadStageLoop != null}/{reloadStageEnd != null}); " +
                        $"{loose ?? "loose=0"}; " +
                        (borrowsShotgun
                            ? $"vanilla shotgun fills ({string.Join(", ", vanillaOwned.ToArray())})."
                            : "no vanilla shotgun fill (not a hitscan firearm; unauthored slots are silent)."));
                }

                // Loose .ogg sets decode asynchronously and are shared with migrated weapons.
                // Reapply after the vanilla/bundle fallback pass so resolved legacy clips win, and
                // so the grab/pocket/drop pool lands on every Item.
                WeaponSoundRegistry.TryApplyAll();
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Audio assignment failed (weapons still fire silently): {e.Message}");
            }
        }

        /// <summary>
        /// Whether <paramref name="config"/> takes the vanilla shotgun's SFX for the slots its own
        /// audio leaves empty: the hitscan firearms only (#543). An external-shot weapon, the
        /// Chainsaw and the RPG-7 borrow nothing, so their unauthored slots stay silent.
        /// </summary>
        internal static bool BorrowsVanillaShotgunAudio(WeaponConfig config)
        {
            if (config == null)
                return false;

            switch (config.FireMode)
            {
                case WeaponFireMode.HitscanPellets:
                case WeaponFireMode.HitscanSingle:
                case WeaponFireMode.FullAutoHitscan:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Authored fire variations for a weapon, or null when it has none bundled —
        /// resolved from the weapon's own <see cref="WeaponModelAssetSet"/> so a new native weapon
        /// gets its audio by adding a catalog entry, never by editing this switch.</summary>
        private static AudioClip[] LoadAuthoredFireClips(WeaponModelAssetSet assets)
        {
            if (assets?.FireClipNames == null || assets.FireClipNames.Length == 0)
                return null;

            var clips = new List<AudioClip>();
            foreach (string name in assets.FireClipNames)
            {
                AudioClip clip = WeaponModelRuntimeAssets.LoadClip(assets, name);
                if (clip != null)
                    clips.Add(clip);
            }

            return clips.Count > 0 ? clips.ToArray() : null;
        }

        /// <summary>Resolve clips without compacting the array: mechanical event delays are indexed,
        /// so a missing middle clip must remain a null slot rather than shifting the next sound onto
        /// the wrong animation beat.</summary>
        private static AudioClip[] LoadAuthoredClipSlots(
            WeaponModelAssetSet assets, string[] clipNames)
        {
            if (assets == null || clipNames == null || clipNames.Length == 0)
                return null;

            var clips = new AudioClip[clipNames.Length];
            bool any = false;
            for (int i = 0; i < clipNames.Length; i++)
            {
                clips[i] = WeaponModelRuntimeAssets.LoadClip(assets, clipNames[i]);
                any |= clips[i] != null;
            }

            return any ? clips : null;
        }

        private static int CountResolvedClips(AudioClip[] clips)
        {
            if (clips == null)
                return 0;

            int count = 0;
            foreach (AudioClip clip in clips)
                if (clip != null)
                    count++;
            return count;
        }

        internal static ShotgunItem FindVanillaShotgunPrefab()
        {
            StartOfRound round = StartOfRound.Instance;
            if (round?.allItemsList?.itemsList != null)
            {
                foreach (Item candidate in round.allItemsList.itemsList)
                {
                    ShotgunItem shotgun = candidate != null && candidate.spawnPrefab != null
                        ? candidate.spawnPrefab.GetComponent<ShotgunItem>()
                        : null;
                    if (shotgun != null)
                        return shotgun;
                }
            }

            foreach (ShotgunItem shotgun in Resources.FindObjectsOfTypeAll<ShotgunItem>())
            {
                if (shotgun != null && !shotgun.gameObject.scene.IsValid())
                    return shotgun;
            }

            return null;
        }
    }
}
