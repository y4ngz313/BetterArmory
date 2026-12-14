using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Networking;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Builds the ammo pickups from scratch and registers them through DawnLib. The prefab's
    /// only networked behavior is vanilla <see cref="PhysicsProp"/>; identity lives on a plain
    /// <see cref="AmmoPickupItem"/> companion.
    /// </summary>
    internal static class AmmoPickupRegistry
    {
        private const string PickupSoundFileName = "ammo_pickup.mp3";
        private const int PropsLayer = 6;
        private const int ScanNodeFallbackLayer = 22;
        private const float PickupRootGroundOffset = 0.12f;
        private const float VisualFloorClearance = 0.015f;
        // The Rocket pickup is the rocket at the length it sits in the launcher (#531): the shipped
        // BA_RPG7_Rocket mesh is 0.8622 m nose to tail, so the scale it gets is ~1. A target length
        // rather than no scale at all keeps a re-export in other units off the floor at 100x.
        private const float RocketPickupLength = 0.8622f;

        private static readonly Dictionary<string, GameObject> Prefabs = new Dictionary<string, GameObject>();
        private static readonly Dictionary<string, Item> Items = new Dictionary<string, Item>();
        private static readonly List<GameObject> PrefabHolders = new List<GameObject>();

        private static bool _registered;
        private static bool _pickupSoundLoadAttempted;
        private static bool _missingPickupSoundWarned;
        private static AudioClip _pickupSound;
        private static Sprite _simpleIcon;

        internal static GameObject PrefabFor(string configId) =>
            Prefabs.TryGetValue(configId ?? string.Empty, out GameObject prefab) ? prefab : null;

        internal static Item ItemFor(string configId) =>
            Items.TryGetValue(configId ?? string.Empty, out Item item) ? item : null;

        /// <summary>How many ammo pickups are actually registered, for the positive receipts that
        /// distinguish "registered nothing" from "never ran" (#277).</summary>
        internal static int RegisteredCount => Prefabs.Count;

        /// <summary>Idempotent and independent of vanilla prefabs, so it is safe at network startup.</summary>
        internal static bool TryRegisterAll()
        {
            try
            {
                if (_registered)
                {
                    ApplySoundsToRegisteredItems();
                    TryBeginPickupSoundLoad();
                    return true;
                }

                bool complete = true;
                foreach (AmmoPickupConfig config in AmmoPickupCatalog.All())
                {
                    if (PrefabFor(config.Id) != null && ItemFor(config.Id) != null)
                        continue;

                    try
                    {
                        BuildAndRegister(config);
                    }
                    catch (Exception e)
                    {
                        complete = false;
                        Plugin.Log?.LogError($"[Y4NGZAmmo] Registration failed for {config.DisplayName}; other gameplay will continue: {e}");
                    }
                }

                foreach (AmmoPickupConfig config in AmmoPickupCatalog.All())
                    complete &= PrefabFor(config.Id) != null && ItemFor(config.Id) != null;

                bool flipped = complete && !_registered;
                _registered = complete;

                // One receipt, on the pass that flipped _registered — the later hooks re-enter this
                // method idempotently and must stay quiet (#277).
                if (flipped)
                {
                    if (Prefabs.Count > 0)
                        Plugin.Log?.LogInfo($"[Y4NGZAmmo] Registered {Prefabs.Count} ammo pickups.");
                    else
                        Plugin.Log?.LogWarning(
                            "[Y4NGZAmmo] Registered 0 ammo pickups: the ammo pickup catalog yielded no " +
                            "entries. No ammunition will spawn or appear in the shop.");
                }

                ApplySoundsToRegisteredItems();
                TryBeginPickupSoundLoad();
                return complete;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"[Y4NGZAmmo] Ammo pickup registration failed safely: {e}");
                return false;
            }
        }

        private static void BuildAndRegister(AmmoPickupConfig config)
        {
            GameObject holder = null;
            GameObject prefab = null;
            Item item = null;
            try
            {
                prefab = BuildItemPrefab(config, out holder);
                item = BuildItemProperties(config, prefab);

                PhysicsProp prop = prefab.GetComponent<PhysicsProp>();
                if (prop == null)
                    throw new InvalidOperationException("The generated prefab has no PhysicsProp component.");
                prop.itemProperties = item;
                item.spawnPrefab = prefab;

                DawnLibCompat.FixMixerGroups(prefab);
                DawnLibCompat.RegisterNetworkPrefab(prefab);
                // Interior distribution goes through DawnLib's weight table, which inserts a
                // SpawnableItemWithRarity for every item that has scrap info and sets its rarity from
                // the table each round, so no pass of ours injects one.
                WeaponAmmoType family = config.AmmoType;
                // Ammunition follows its weapons (ArmoryContentConfig.IsAmmoFamilyAvailable); the
                // pickup itself always registers so prefab lists match across peers. The weight is
                // fixed now, normally at Better Armory's Awake and so before any external weapon
                // registers: an external weapon would not count towards it, and none fires
                // ammunition (the Portal Gun's family is None).
                AcquisitionMode mode = ArmoryContentConfig.Acquisition;
                int interiorWeight = ArmoryContentConfig.AmmoInteriorWeight(family, config.DefaultScrapRarity);
                DawnLibCompat.RegisterItem(
                    config.Id,
                    item,
                    shopEnabled: () => ArmoryContentConfig.IsAmmoInShop(family),
                    shopPrice: () => ArmoryContentConfig.AmmoShopPrice(family),
                    shopDescription: config.ShopDescription,
                    interiorWeight: interiorWeight);

                Prefabs[config.Id] = prefab;
                Items[config.Id] = item;
                if (holder != null)
                    PrefabHolders.Add(holder);

                NetworkObject networkObject = prefab.GetComponent<NetworkObject>();
                Plugin.Log?.LogInfo(
                    $"[Y4NGZAmmo] Registered {config.DisplayName} (hash={networkObject?.GlobalObjectIdHash ?? 0u}, " +
                    $"rounds={config.RoundsGranted}): interior weight {interiorWeight} (Acquisition Mode {mode}).");
            }
            catch
            {
                if (holder != null)
                    UnityEngine.Object.DestroyImmediate(holder);
                else if (prefab != null)
                    UnityEngine.Object.DestroyImmediate(prefab);
                if (item != null)
                    UnityEngine.Object.DestroyImmediate(item);
                throw;
            }
        }

        private static GameObject BuildItemPrefab(AmmoPickupConfig config, out GameObject holder)
        {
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
            // FlashlightItem). With true, vanilla SyncShipUnlockablesClientRpc and
            // GrabObjectClientRpc throw NotServerException on clients when reparenting locally,
            // displacing ship pickups outside the ship on join (BetterArmory#13).
            networkObject.AutoObjectParentSync = false;
            AssignStableNetworkHash(networkObject, config.Id);

            Rigidbody body = root.AddComponent<Rigidbody>();
            // GrabbableObject owns world-item falling/placement through FallToGround and
            // transform lerps. A dynamic body fights those writes and can push the pickup
            // root back into the room collider that vanilla's grab-visibility linecast uses.
            body.isKinematic = true;
            body.useGravity = false;
            body.mass = 0.8f;
            body.drag = 0.15f;
            body.angularDrag = 4f;

            AudioSource itemAudio = root.AddComponent<AudioSource>();
            itemAudio.playOnAwake = false;
            itemAudio.spatialBlend = 1f;
            itemAudio.dopplerLevel = 0f;
            itemAudio.rolloffMode = AudioRolloffMode.Logarithmic;
            itemAudio.minDistance = 1f;
            itemAudio.maxDistance = 16f;

            PhysicsProp prop = root.AddComponent<PhysicsProp>();
            // isInFactory keeps GrabbableObject's default true, as on vanilla scrap; pickup and
            // entrances rewrite it. The Item is never conductive metal, so lightning never targets it.
            prop.grabbable = true;
            prop.grabbableToEnemies = false;
            prop.deactivated = false;
            prop.isHeld = false;
            prop.isPocketed = false;
            // A bought box keeps this value and sells for nothing. An interior box gets its value
            // from RoundManager's scrap roll between the item's min and max.
            prop.scrapValue = 0;
            prop.rotateObject = false;
            prop.propBody = body;
            prop.originalScale = Vector3.one;
            prop.customGrabTooltip = config.DisplayName;
            AmmoPickupItem.RegisterPrefabLabel(config.DisplayName);

            VisualBuildResult visual = BuildVisual(root, config);
            BoxCollider pickupCollider = root.AddComponent<BoxCollider>();
            pickupCollider.isTrigger = false;
            // Exactly the visible box, so the grab ray picks the box the crosshair is on in a pile.
            pickupCollider.center = visual.LocalBounds.center;
            pickupCollider.size = visual.LocalBounds.size;
            pickupCollider.enabled = true;
            pickupCollider.gameObject.layer = PropsLayer;
            SetTagSafe(pickupCollider.gameObject, "PhysicsProp");

            prop.propColliders = new Collider[] { pickupCollider };
            prop.mainObjectRenderer = visual.Renderer;

            BuildScanNode(root, pickupCollider, config);
            AmmoPickupItem companion = root.AddComponent<AmmoPickupItem>();
            companion.ConfigId = config.Id;
            if (config.HoldTwoHandedAnimation && visual.Renderer != null)
                root.AddComponent<AmmoPickupTwoHandCarry>();
            else if (config.Id == AmmoPickupCatalog.FlareId || config.Id == AmmoPickupCatalog.CryoGrenadeId)
                root.AddComponent<AmmoPickupGrip>();
            return root;
        }

        private static VisualBuildResult BuildVisual(GameObject root, AmmoPickupConfig config)
        {
            try
            {
                if (config.Id == AmmoPickupCatalog.GrenadeId &&
                    TryBuildBundledGrenadeVisual(root, config, out VisualBuildResult bundled))
                {
                    return bundled;
                }

                if (config.Id == AmmoPickupCatalog.RocketCrateId &&
                    TryBuildBundledRocketVisual(root, config, out VisualBuildResult rocket))
                {
                    return rocket;
                }

                if (config.Id == AmmoPickupCatalog.MolotovId &&
                    TryBuildBundledMolotovVisual(root, config, out VisualBuildResult molotov))
                {
                    return molotov;
                }

                if (config.Id == AmmoPickupCatalog.FlareId &&
                    TryBuildCustomThrowableVisual(root, config, FlareContentAssets.CreateWorldVisual, out VisualBuildResult flare))
                {
                    return flare;
                }

                if (config.Id == AmmoPickupCatalog.CryoGrenadeId &&
                    TryBuildCustomThrowableVisual(root, config, CryoContentAssets.CreateWorldVisual, out VisualBuildResult cryo))
                {
                    return cryo;
                }

                string directory = WeaponAssetLoader.AssetDirectory();
                string meshPath = string.IsNullOrWhiteSpace(directory)
                    ? null
                    : Path.Combine(directory, config.FilePrefix + ".mesh");
                Mesh mesh = WeaponAssetLoader.LoadMesh(meshPath, config.DisplayName);
                Material material = WeaponAssetLoader.BuildMaterial(directory, config.FilePrefix, config.DisplayName);

                GameObject visual;
                MeshRenderer renderer;
                if (mesh == null || WeaponAssetLoader.LongestAxis(mesh.bounds.size) <= 0.00001f)
                {
                    visual = GameObject.CreatePrimitive(PrimitiveType.Cube);
                    visual.SetActive(false);
                    visual.name = "Y4NGZ_" + config.Id + "_PlaceholderVisual";
                    visual.transform.SetParent(root.transform, false);
                    Collider primitiveCollider = visual.GetComponent<Collider>();
                    if (primitiveCollider != null)
                        UnityEngine.Object.DestroyImmediate(primitiveCollider);
                    mesh = visual.GetComponent<MeshFilter>()?.sharedMesh;
                    renderer = visual.GetComponent<MeshRenderer>();
                    Plugin.Log?.LogWarning($"[Y4NGZAmmo] {config.DisplayName} is using a primitive-cube placeholder visual.");
                    visual.SetActive(true);
                }
                else
                {
                    visual = new GameObject("Y4NGZ_" + config.Id + "_Visual");
                    visual.transform.SetParent(root.transform, false);
                    MeshFilter filter = visual.AddComponent<MeshFilter>();
                    filter.sharedMesh = mesh;
                    renderer = visual.AddComponent<MeshRenderer>();
                }

                visual.layer = root.layer;
                if (renderer != null && material != null)
                    renderer.sharedMaterial = material;

                Bounds meshBounds = mesh != null ? mesh.bounds : new Bounds(Vector3.zero, Vector3.one);
                float longest = Mathf.Max(0.00001f, WeaponAssetLoader.LongestAxis(meshBounds.size));
                float scale = Mathf.Max(0.01f, config.TargetWorldSize) / longest;
                visual.transform.localRotation = Quaternion.identity;
                // These three carton meshes have mirrored print on the whole UV atlas. Reflect
                // only their visual along the long axis so the lettering reads from the outside.
                bool carton = config.FilePrefix == "shotgun_shells" || config.FilePrefix == "pistol_rounds"
                    || config.FilePrefix == "heavy_rounds";
                float xScale = carton ? -scale : scale;
                visual.transform.localScale = new Vector3(xScale, scale, scale);
                visual.transform.localPosition = new Vector3(
                    -meshBounds.center.x * xScale,
                    -meshBounds.min.y * scale + VisualFloorClearance - PickupRootGroundOffset,
                    -meshBounds.center.z * scale);

                Vector3 size = new Vector3(
                    Mathf.Abs(meshBounds.size.x * scale),
                    Mathf.Abs(meshBounds.size.y * scale),
                    Mathf.Abs(meshBounds.size.z * scale));
                var localBounds = new Bounds(
                    new Vector3(0f, size.y * 0.5f + VisualFloorClearance - PickupRootGroundOffset, 0f),
                    size);
                return new VisualBuildResult(renderer, localBounds);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Visual build failed for {config.DisplayName}; using a minimal pickup box: {e.Message}");
                try
                {
                    GameObject placeholder = GameObject.CreatePrimitive(PrimitiveType.Cube);
                    placeholder.SetActive(false);
                    placeholder.name = "Y4NGZ_" + config.Id + "_EmergencyPlaceholderVisual";
                    placeholder.transform.SetParent(root.transform, false);
                    Collider primitiveCollider = placeholder.GetComponent<Collider>();
                    if (primitiveCollider != null)
                        UnityEngine.Object.DestroyImmediate(primitiveCollider);
                    placeholder.layer = root.layer;
                    placeholder.transform.localPosition = Vector3.up *
                        (config.TargetWorldSize * 0.5f + VisualFloorClearance - PickupRootGroundOffset);
                    placeholder.transform.localRotation = Quaternion.identity;
                    placeholder.transform.localScale = Vector3.one * config.TargetWorldSize;
                    placeholder.SetActive(true);
                    var fallback = new Bounds(
                        new Vector3(
                            0f,
                            config.TargetWorldSize * 0.5f + VisualFloorClearance - PickupRootGroundOffset,
                            0f),
                        Vector3.one * config.TargetWorldSize);
                    return new VisualBuildResult(placeholder.GetComponent<MeshRenderer>(), fallback);
                }
                catch (Exception placeholderError)
                {
                    Plugin.Log?.LogWarning($"[Y4NGZAmmo] Emergency placeholder also failed: {placeholderError.Message}");
                    var fallback = new Bounds(
                        new Vector3(
                            0f,
                            config.TargetWorldSize * 0.5f + VisualFloorClearance - PickupRootGroundOffset,
                            0f),
                        Vector3.one * config.TargetWorldSize);
                    return new VisualBuildResult(null, fallback);
                }
            }
        }

        private static bool TryBuildBundledGrenadeVisual(
            GameObject root,
            AmmoPickupConfig config,
            out VisualBuildResult result)
        {
            result = default;
            GameObject visual = GrenadeContentAssets.CreateVisual(root.transform);
            if (visual == null)
                return false;

            visual.name = "Y4NGZ_" + config.Id + "_Visual";
            MeshFilter[] filters = visual.GetComponentsInChildren<MeshFilter>(true);
            MeshRenderer renderer = null;
            foreach (MeshFilter filter in filters)
            {
                MeshRenderer candidate = filter != null && filter.sharedMesh != null
                    ? filter.GetComponent<MeshRenderer>()
                    : null;
                if (candidate == null)
                    continue;
                renderer = candidate;
                break;
            }

            if (renderer == null || !TryGetRootMeshBounds(root.transform, filters, out Bounds bounds))
            {
                UnityEngine.Object.DestroyImmediate(visual);
                return false;
            }

            float scale = Mathf.Max(0.01f, config.TargetWorldSize) /
                Mathf.Max(0.00001f, WeaponAssetLoader.LongestAxis(bounds.size));
            visual.transform.localScale *= scale;
            TryGetRootMeshBounds(root.transform, filters, out bounds);

            // Centred on X/Z, bottom on the floor. The visual is a direct child of root, so the shift
            // moves the bounds 1:1.
            Vector3 shift = new Vector3(
                -bounds.center.x,
                VisualFloorClearance - PickupRootGroundOffset - bounds.min.y,
                -bounds.center.z);
            visual.transform.localPosition += shift;
            bounds.center += shift;
            result = new VisualBuildResult(renderer, bounds);
            return true;
        }

        /// <summary>
        /// The Rocket pickup is the rocket itself (#531): an instance of the RPG-7 world bundle's
        /// <c>BA_RPG7_Rocket</c>, the mesh seated in the launcher, lying along its length at
        /// <see cref="RocketPickupLength"/>. False, after exactly one warning, sends
        /// <see cref="BuildVisual"/> on to the loose rifle-rounds box.
        /// </summary>
        private static bool TryBuildBundledRocketVisual(
            GameObject root,
            AmmoPickupConfig config,
            out VisualBuildResult result)
        {
            result = default;
            WeaponModelAssetSet set = WeaponModelRuntimeAssets.ById(WeaponCatalog.Rpg7Id);
            string bundleName = set?.BundleName ?? WeaponCatalog.Rpg7Id + " world bundle";
            string assetName = set?.ProjectileAssetName ?? "rocket prefab";
            GameObject visual = null;
            try
            {
                // Probe before loading: the probe neither opens the bundle nor warns, so a missing
                // bundle (the common fallback) is reported by the one line below and nothing else.
                GameObject prefab = WeaponModelRuntimeAssets.AssetsAvailable(WeaponCatalog.Rpg7Id)
                    ? WeaponModelRuntimeAssets.LoadProjectilePrefab(WeaponCatalog.Rpg7Id)
                    : null;
                if (prefab == null)
                {
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZAmmo] {config.DisplayName} pickup: '{assetName}' in {bundleName} is missing; " +
                        "using the stand-in ammo box.");
                    return false;
                }

                // The asset prefab is shared with every launched rocket; only this instance changes.
                visual = UnityEngine.Object.Instantiate(prefab, root.transform, false);
                visual.name = "Y4NGZ_" + config.Id + "_Visual";
                visual.SetActive(true);
                StripToMeshComponents(visual);
                foreach (Transform child in visual.GetComponentsInChildren<Transform>(true))
                    child.gameObject.layer = root.layer;

                MeshFilter[] filters = visual.GetComponentsInChildren<MeshFilter>(true);
                MeshRenderer renderer = null;
                Mesh mesh = null;
                foreach (MeshFilter filter in filters)
                {
                    MeshRenderer candidate = filter != null && filter.sharedMesh != null
                        ? filter.GetComponent<MeshRenderer>()
                        : null;
                    if (candidate == null)
                        continue;
                    renderer = candidate;
                    mesh = filter.sharedMesh;
                    break;
                }

                if (renderer == null || !TryGetRootMeshBounds(root.transform, filters, out Bounds bounds))
                {
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZAmmo] {config.DisplayName} pickup: '{assetName}' in {bundleName} has no mesh " +
                        "renderer; using the stand-in ammo box.");
                    UnityEngine.Object.DestroyImmediate(visual);
                    return false;
                }

                // Lie flat along the length. The bundle authors +Z forward, so this is not expected to
                // fire; it guards a re-export that stands the rocket on its nose.
                bool rotated = bounds.size.y > bounds.size.x && bounds.size.y > bounds.size.z;
                if (rotated)
                {
                    visual.transform.localRotation = Quaternion.Euler(90f, 0f, 0f) * visual.transform.localRotation;
                    TryGetRootMeshBounds(root.transform, filters, out bounds);
                }

                float scale = RocketPickupLength / Mathf.Max(0.00001f, WeaponAssetLoader.LongestAxis(bounds.size));
                visual.transform.localScale *= scale;
                TryGetRootMeshBounds(root.transform, filters, out bounds);

                // Same placement as the grenade branch: centred on X/Z (the pivot is at the nose), bottom
                // on the floor. The visual is a direct child of root, so the shift moves the bounds 1:1.
                Vector3 shift = new Vector3(
                    -bounds.center.x,
                    VisualFloorClearance - PickupRootGroundOffset - bounds.min.y,
                    -bounds.center.z);
                visual.transform.localPosition += shift;
                bounds.center += shift;

                Material material = renderer.sharedMaterial;
                // Message, not Debug: no playtest profile writes Debug to disk, and Info is not proof
                // either (docs/weapons/14-build-deploy-verification.md). Once per session, this line
                // is the playtest evidence that the pickup is the bundled rocket.
                Plugin.Log?.LogMessage(
                    $"[Y4NGZAmmo] {config.DisplayName} visual: mesh={mesh.name} " +
                    $"material={(material != null ? material.name : "none")} " +
                    $"localBounds=({bounds.size.x:F3}, {bounds.size.y:F3}, {bounds.size.z:F3}) m " +
                    $"scale={scale:F3} rotated={rotated}.");
                result = new VisualBuildResult(renderer, bounds);
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning(
                    $"[Y4NGZAmmo] {config.DisplayName} pickup: '{assetName}' in {bundleName} could not be " +
                    $"instanced; using the stand-in ammo box: {e.Message}");
                if (visual != null)
                    UnityEngine.Object.DestroyImmediate(visual);
                return false;
            }
        }

        /// <summary>
        /// The Molotov pickup is the bottle itself (#543): an instance of the molotov bundle's
        /// <c>BA_Molotov_World</c>, the same bottle the thrown molotov flies as, scaled to the
        /// pickup's <c>TargetWorldSize</c> and stood on the floor. False, after exactly one warning
        /// from this branch, sends <see cref="BuildVisual"/> on to the stand-in ammo box. The bundle
        /// goes through <see cref="MolotovContentAssets"/>, which reuses the copy the Interactions
        /// library may already have opened.
        /// </summary>
        private static bool TryBuildBundledMolotovVisual(
            GameObject root,
            AmmoPickupConfig config,
            out VisualBuildResult result)
        {
            result = default;
            string assetName = MolotovContentAssets.WorldPrefabName;
            string bundleName = MolotovContentAssets.BundleFileName;
            GameObject visual = null;
            try
            {
                // Probe before loading, as the rocket does: an absent bundle file is reported by the
                // one line below, without the content loader's own bundle warning on top of it.
                GameObject prefab = File.Exists(Path.Combine(
                        Path.GetDirectoryName(typeof(Plugin).Assembly.Location) ?? string.Empty,
                        bundleName))
                    ? MolotovContentAssets.LoadWorldPrefab()
                    : null;
                if (prefab == null)
                {
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZAmmo] {config.DisplayName} pickup: '{assetName}' in {bundleName} is missing; " +
                        "using the stand-in ammo box.");
                    return false;
                }

                // The asset prefab is shared with every thrown bottle; only this instance changes.
                visual = UnityEngine.Object.Instantiate(prefab, root.transform, false);
                visual.name = "Y4NGZ_" + config.Id + "_Visual";
                visual.SetActive(true);
                StripToMeshComponents(visual);
                foreach (Transform child in visual.GetComponentsInChildren<Transform>(true))
                    child.gameObject.layer = root.layer;

                MeshFilter[] filters = visual.GetComponentsInChildren<MeshFilter>(true);
                MeshRenderer renderer = null;
                Mesh mesh = null;
                foreach (MeshFilter filter in filters)
                {
                    MeshRenderer candidate = filter != null && filter.sharedMesh != null
                        ? filter.GetComponent<MeshRenderer>()
                        : null;
                    if (candidate == null)
                        continue;
                    renderer = candidate;
                    mesh = filter.sharedMesh;
                    break;
                }

                if (renderer == null || !TryGetRootMeshBounds(root.transform, filters, out Bounds bounds))
                {
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZAmmo] {config.DisplayName} pickup: '{assetName}' in {bundleName} has no mesh " +
                        "renderer; using the stand-in ammo box.");
                    UnityEngine.Object.DestroyImmediate(visual);
                    return false;
                }

                // Upright, as authored: the bottle stands on its base, so only the size changes.
                float scale = Mathf.Max(0.01f, config.TargetWorldSize) /
                    Mathf.Max(0.00001f, WeaponAssetLoader.LongestAxis(bounds.size));
                visual.transform.localScale *= scale;
                TryGetRootMeshBounds(root.transform, filters, out bounds);

                // Same placement as the rocket branch: centred on X/Z, bottom on the floor. The visual
                // is a direct child of root, so the shift moves the bounds 1:1.
                Vector3 shift = new Vector3(
                    -bounds.center.x,
                    VisualFloorClearance - PickupRootGroundOffset - bounds.min.y,
                    -bounds.center.z);
                visual.transform.localPosition += shift;
                bounds.center += shift;

                Material material = renderer.sharedMaterial;
                // Message, like the rocket's: once per session, the playtest evidence that the pickup
                // is the bundled bottle.
                Plugin.Log?.LogMessage(
                    $"[Y4NGZAmmo] {config.DisplayName} visual: mesh={mesh.name} " +
                    $"material={(material != null ? material.name : "none")} " +
                    $"localBounds=({bounds.size.x:F3}, {bounds.size.y:F3}, {bounds.size.z:F3}) m " +
                    $"scale={scale:F3}.");
                result = new VisualBuildResult(renderer, bounds);
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning(
                    $"[Y4NGZAmmo] {config.DisplayName} pickup: '{assetName}' in {bundleName} could not be " +
                    $"instanced; using the stand-in ammo box: {e.Message}");
                if (visual != null)
                    UnityEngine.Object.DestroyImmediate(visual);
                return false;
            }
        }

        private static bool TryBuildCustomThrowableVisual(
            GameObject root,
            AmmoPickupConfig config,
            Func<Transform, GameObject> builder,
            out VisualBuildResult result)
        {
            result = default;
            GameObject visual = null;
            try
            {
                visual = builder(root.transform);
                if (visual == null)
                    return false;

                visual.name = "Y4NGZ_" + config.Id + "_Visual";
                visual.SetActive(true);
                StripToMeshComponents(visual);
                foreach (Transform child in visual.GetComponentsInChildren<Transform>(true))
                    child.gameObject.layer = root.layer;

                MeshFilter[] filters = visual.GetComponentsInChildren<MeshFilter>(true);
                MeshRenderer renderer = null;
                foreach (MeshFilter filter in filters)
                {
                    MeshRenderer candidate = filter != null && filter.sharedMesh != null
                        ? filter.GetComponent<MeshRenderer>()
                        : null;
                    if (candidate == null)
                        continue;
                    renderer = candidate;
                    break;
                }

                if (renderer == null || !TryGetRootMeshBounds(root.transform, filters, out Bounds bounds))
                {
                    UnityEngine.Object.DestroyImmediate(visual);
                    return false;
                }

                float scale = Mathf.Max(0.01f, config.TargetWorldSize) /
                    Mathf.Max(0.00001f, WeaponAssetLoader.LongestAxis(bounds.size));
                visual.transform.localScale *= scale;
                TryGetRootMeshBounds(root.transform, filters, out bounds);

                Vector3 shift = new Vector3(
                    -bounds.center.x,
                    VisualFloorClearance - PickupRootGroundOffset - bounds.min.y,
                    -bounds.center.z);
                visual.transform.localPosition += shift;
                bounds.center += shift;

                result = new VisualBuildResult(renderer, bounds);
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] {config.DisplayName} visual build failed: {e.Message}");
                if (visual != null)
                    UnityEngine.Object.DestroyImmediate(visual);
                return false;
            }
        }

        /// <summary>
        /// Removes everything but Transform, MeshFilter and MeshRenderer. Immediately, not deferred:
        /// this runs inside prefab registration, and a deferred Destroy would leave a collider or a
        /// NetworkObject on the template when <c>RegisterNetworkPrefab</c> sees it. Network
        /// components and joints go first because they can require the components removed after them.
        /// </summary>
        private static void StripToMeshComponents(GameObject visual)
        {
            foreach (NetworkBehaviour behaviour in visual.GetComponentsInChildren<NetworkBehaviour>(true))
                UnityEngine.Object.DestroyImmediate(behaviour);
            foreach (NetworkObject networkObject in visual.GetComponentsInChildren<NetworkObject>(true))
                UnityEngine.Object.DestroyImmediate(networkObject);
            foreach (Joint joint in visual.GetComponentsInChildren<Joint>(true))
                UnityEngine.Object.DestroyImmediate(joint);
            foreach (Component component in visual.GetComponentsInChildren<Component>(true))
            {
                if (component == null || component is Transform || component is MeshFilter || component is MeshRenderer)
                    continue;
                UnityEngine.Object.DestroyImmediate(component);
            }
        }

        /// <summary>
        /// Root-space bounds of every rendered mesh, from the mesh bounds through the transform chain
        /// rather than <c>Renderer.bounds</c>: the prefab is built under an inactive holder, where a
        /// renderer's world bounds are not kept current.
        /// </summary>
        private static bool TryGetRootMeshBounds(Transform root, MeshFilter[] filters, out Bounds bounds)
        {
            bounds = default;
            bool any = false;
            Matrix4x4 toRoot = root.worldToLocalMatrix;
            foreach (MeshFilter filter in filters)
            {
                if (filter == null || filter.sharedMesh == null || filter.GetComponent<MeshRenderer>() == null)
                    continue;

                Bounds meshBounds = filter.sharedMesh.bounds;
                Matrix4x4 meshToRoot = toRoot * filter.transform.localToWorldMatrix;
                for (int corner = 0; corner < 8; corner++)
                {
                    Vector3 point = meshToRoot.MultiplyPoint3x4(meshBounds.center + Vector3.Scale(
                        meshBounds.extents,
                        new Vector3(
                            (corner & 1) == 0 ? -1f : 1f,
                            (corner & 2) == 0 ? -1f : 1f,
                            (corner & 4) == 0 ? -1f : 1f)));
                    if (any)
                    {
                        bounds.Encapsulate(point);
                    }
                    else
                    {
                        bounds = new Bounds(point, Vector3.zero);
                        any = true;
                    }
                }
            }

            return any;
        }

        private static void BuildScanNode(GameObject root, BoxCollider pickupCollider, AmmoPickupConfig config)
        {
            try
            {
                var scanObject = new GameObject("ScanNode");
                scanObject.transform.SetParent(root.transform, false);
                scanObject.layer = ResolveLayer("ScanNode", ScanNodeFallbackLayer);
                scanObject.transform.localPosition = pickupCollider.center + Vector3.up * 0.08f;

                BoxCollider scanCollider = scanObject.AddComponent<BoxCollider>();
                scanCollider.isTrigger = true;
                scanCollider.size = pickupCollider.size + Vector3.one * 0.08f;

                // RaycastHit.transform resolves to the collider's attached Rigidbody. The pickup
                // root owns a kinematic body, so without its own body this trigger joins the
                // root's compound and vanilla HUDManager reads ScanNodeProperties from the root
                // (none there): no scan label (#608). Vanilla scan nodes under a Rigidbody
                // (player ragdolls, SoccerBall) own a kinematic body for the same reason.
                Rigidbody scanBody = scanObject.AddComponent<Rigidbody>();
                scanBody.isKinematic = true;
                scanBody.useGravity = false;

                ScanNodeProperties scanNode = scanObject.AddComponent<ScanNodeProperties>();
                scanNode.headerText = config.DisplayName;
                scanNode.subText = config.IsThrowable ? "Throwable" : "Ammunition";
                scanNode.maxRange = 24;
                scanNode.minRange = 1;
                scanNode.requiresLineOfSight = false;
                scanNode.nodeType = 0;
                scanNode.creatureScanID = -1;
                scanNode.scrapValue = 0;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Scan node setup failed for {config.DisplayName}: {e.Message}");
            }
        }

        private static Item BuildItemProperties(AmmoPickupConfig config, GameObject prefab)
        {
            try
            {
                Item item = ScriptableObject.CreateInstance<Item>();
                item.name = "Y4NGZ_" + config.Id + "_Item";
                item.itemName = config.DisplayName;
                item.spawnPositionTypes = new List<ItemGroup>();
                // SyncScrapValuesClientRpc reads both lengths even for items with a single visual.
                item.meshVariants = Array.Empty<Mesh>();
                item.materialVariants = Array.Empty<Material>();
                item.twoHanded = false;
                item.twoHandedAnimation = config.HoldTwoHandedAnimation;
                item.canBeGrabbedBeforeGameStart = true;
                item.disallowUtilitySlot = true;
                item.weight = 1f;
                item.itemSpawnsOnGround = true;
                item.isScrap = true;
                item.creditsWorth = (config.ScrapMinValue + config.ScrapMaxValue) / 2;
                item.minValue = config.ScrapMinValue;
                item.maxValue = config.ScrapMaxValue;
                item.spawnPrefab = prefab;
                item.requiresBattery = false;
                // Authored hotbar icon (#279) first; the 2x2 amber square stays as the fallback
                // so a missing PNG keeps today's visuals rather than a white box.
                item.itemIcon = WeaponAssetLoader.LoadIconSprite(config.Id) ?? GetSimpleIcon();
                item.grabAnim = config.HoldAnimation;
                item.grabAnimationTime = 0.25f;
                // grabSFX / dropSFX / pocketSFX are written by ApplySoundsToRegisteredItems, which
                // runs right after registration and again whenever a clip lands.
                item.syncGrabFunction = true;
                item.syncUseFunction = false;
                item.syncDiscardFunction = true;
                item.syncInteractLRFunction = false;
                item.saveItemVariable = false;
                // One line, the held tip: AmmoPickupPatches writes it with the player's use key
                // before vanilla shows it.
                item.toolTips = new[] { string.Empty };
                // PlayerControllerB.SetHoverTipAndCurrentInteractTrigger linecasts to the
                // GrabbableObject root on the room-collider mask. Keep that root above the
                // floor while the visual/collider offsets above keep the model grounded.
                item.verticalOffset = PickupRootGroundOffset;
                item.floorYOffset = 0;
                item.allowDroppingAheadOfPlayer = true;
                item.restingRotation = Vector3.zero;
                BoxCollider box = prefab.GetComponent<BoxCollider>();
                AmmoPickupPose.OnHolder(config, box.center, box.size, out Vector3 offset, out Quaternion rotation);
                item.positionOffset = offset;
                item.rotationOffset = rotation.eulerAngles;
                item.meshOffset = false;
                item.canBeInspected = true;
                item.hideFlags = HideFlags.HideAndDontSave;
                UnityEngine.Object.DontDestroyOnLoad(item);
                return item;
            }
            catch (Exception e)
            {
                throw new InvalidOperationException($"Could not build Item data for {config.DisplayName}.", e);
            }
        }

        /// <summary>
        /// The single writer of the boxes' Foley (#473). Grab keeps the shared
        /// <see cref="PickupSoundFileName"/>; drop takes the pistol drop clip and pocket the pistol
        /// holster clip of <see cref="WeaponSoundRegistry"/>'s pool (decision 5 of #469, pocket
        /// split out by #647 so stowing a box does not play the drop clatter), replacing the first
        /// non-null <c>dropSFX</c> a <c>Resources.FindObjectsOfTypeAll</c> sweep happened to meet,
        /// which depended on load order, and a pocket that was never set at all. The item source
        /// joins the vanilla shotgun's mixer group. Called by <see cref="WeaponSoundRegistry"/> when
        /// the pool lands, so it runs whichever finishes last.
        /// </summary>
        internal static void ApplySoundsToRegisteredItems()
        {
            try
            {
                AudioClip drop = WeaponSoundRegistry.FoleyClip(FoleyFamily.Pistol);
                AudioClip holster = WeaponSoundRegistry.ResolvePocketClip(FoleyFamily.Pistol);
                foreach (KeyValuePair<string, Item> entry in Items)
                {
                    Item item = entry.Value;
                    if (item == null)
                        continue;
                    if (_pickupSound != null)
                        item.grabSFX = _pickupSound;
                    if (drop != null)
                        item.dropSFX = drop;
                    if (holster != null)
                        item.pocketSFX = holster;

                    GameObject prefab = PrefabFor(entry.Key);
                    AudioSource source = prefab != null ? prefab.GetComponent<AudioSource>() : null;
                    WeaponSoundRegistry.ApplyFoleyBusGroup(source);
                    WeaponSoundRegistry.LogFoley("[Y4NGZAmmo]", item.itemName, item, source);
                }
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Could not apply pickup sounds: {e.Message}");
            }
        }

        private static void TryBeginPickupSoundLoad()
        {
            // The boxes' drop and pocket come from the weapon pool, so its decode starts here, at
            // pre-host registration, rather than at the first StartOfRound.Awake.
            WeaponSoundRegistry.TryBeginFoleyLoad();

            try
            {
                if (_pickupSoundLoadAttempted || _pickupSound != null)
                    return;

                string directory = WeaponAssetLoader.AssetDirectory();
                string path = string.IsNullOrWhiteSpace(directory) ? null : Path.Combine(directory, PickupSoundFileName);
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    _pickupSoundLoadAttempted = true;
                    if (!_missingPickupSoundWarned)
                    {
                        _missingPickupSoundWarned = true;
                        Plugin.Log?.LogWarning($"[Y4NGZAmmo] {PickupSoundFileName} is missing; ammo pickups will have no grab sound.");
                    }
                    return;
                }

                _pickupSoundLoadAttempted = true;
                // The persistent runner, not the plugin: the plugin's GameObject is BepInEx's manager
                // object and may already be destroyed by the time this runs, which would abandon the
                // load with no sound and no error (#277).
                if (Y4NGZPersistentRunner.Run(LoadPickupSound(path)) == null)
                    Plugin.Log?.LogWarning("[Y4NGZAmmo] Could not start the pickup sound load; ammo pickups have no grab sound.");
            }
            catch (Exception e)
            {
                _pickupSoundLoadAttempted = true;
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Pickup sound load could not start; ammo pickups have no grab sound: {e.Message}");
            }
        }

        private static IEnumerator LoadPickupSound(string path)
        {
            UnityWebRequest request = null;
            UnityWebRequestAsyncOperation operation = null;
            try
            {
                request = UnityWebRequestMultimedia.GetAudioClip(new Uri(path).AbsoluteUri, AudioType.MPEG);
                operation = request.SendWebRequest();
            }
            catch (Exception e)
            {
                request?.Dispose();
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Pickup sound request failed to start; ammo pickups have no grab sound: {e.Message}");
                yield break;
            }

            yield return operation;

            try
            {
                if (request.result != UnityWebRequest.Result.Success)
                {
                    Plugin.Log?.LogWarning($"[Y4NGZAmmo] Pickup sound failed to load; ammo pickups have no grab sound: {request.error}");
                    yield break;
                }

                AudioClip clip = DownloadHandlerAudioClip.GetContent(request);
                if (clip == null)
                {
                    Plugin.Log?.LogWarning("[Y4NGZAmmo] Pickup sound decoded as null; ammo pickups have no grab sound.");
                    yield break;
                }

                clip.name = "Y4NGZ_AmmoPickup";
                _pickupSound = clip;
                ApplySoundsToRegisteredItems();
                Plugin.Log?.LogInfo("[Y4NGZAmmo] Loaded shared ammo pickup grab sound.");
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Pickup sound processing failed; ammo pickups have no grab sound: {e.Message}");
            }
            finally
            {
                request?.Dispose();
            }
        }

        private static Sprite GetSimpleIcon()
        {
            try
            {
                if (_simpleIcon != null)
                    return _simpleIcon;

                var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false)
                {
                    name = "Y4NGZ_AmmoPickupIconTexture",
                    hideFlags = HideFlags.HideAndDontSave,
                };
                var amber = new Color(0.86f, 0.53f, 0.16f, 1f);
                texture.SetPixels(new[] { amber, amber, amber, amber });
                texture.Apply(updateMipmaps: false, makeNoLongerReadable: true);
                _simpleIcon = Sprite.Create(texture, new Rect(0f, 0f, 2f, 2f), new Vector2(0.5f, 0.5f), 100f);
                _simpleIcon.name = "Y4NGZ_AmmoPickupIcon";
                _simpleIcon.hideFlags = HideFlags.HideAndDontSave;
                return _simpleIcon;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Could not create the simple ammo icon: {e.Message}");
                return null;
            }
        }

        private static void AssignStableNetworkHash(NetworkObject networkObject, string id)
        {
            if (networkObject == null)
                return;

            try
            {
                uint hash;
                using (MD5 md5 = MD5.Create())
                {
                    byte[] bytes = md5.ComputeHash(Encoding.UTF8.GetBytes(Plugin.Guid + ".AmmoPickup." + id));
                    hash = BitConverter.ToUInt32(bytes, 0);
                }

                FieldInfo field =
                    typeof(NetworkObject).GetField("GlobalObjectIdHash", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    ?? typeof(NetworkObject).GetField("<GlobalObjectIdHash>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
                if (field == null)
                    throw new MissingFieldException(typeof(NetworkObject).FullName, "GlobalObjectIdHash");
                field.SetValue(networkObject, hash);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Failed to assign the stable network hash for {id}: {e.Message}");
            }
        }

        private static int ResolveLayer(string name, int fallback)
        {
            int layer = LayerMask.NameToLayer(name);
            return layer >= 0 ? layer : fallback;
        }

        private static void SetTagSafe(GameObject target, string tag)
        {
            try
            {
                if (target != null)
                    target.tag = tag;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Tag '{tag}' was not available for {target?.name}: {e.Message}");
            }
        }

        private readonly struct VisualBuildResult
        {
            internal readonly MeshRenderer Renderer;
            internal readonly Bounds LocalBounds;

            internal VisualBuildResult(MeshRenderer renderer, Bounds localBounds)
            {
                Renderer = renderer;
                LocalBounds = localBounds;
            }
        }
    }
}
