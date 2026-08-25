using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Networking;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Builds the four ammo pickups from scratch and registers them through DawnLib. The prefab's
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
        private const float MinimumPickupWidth = 0.52f;
        private const float MinimumPickupHeight = 0.24f;
        private const float MinimumPickupDepth = 0.38f;

        private static readonly Dictionary<string, GameObject> Prefabs = new Dictionary<string, GameObject>();
        private static readonly Dictionary<string, Item> Items = new Dictionary<string, Item>();
        private static readonly List<GameObject> PrefabHolders = new List<GameObject>();

        private static bool _registered;
        private static bool _pickupSoundLoadAttempted;
        private static bool _missingPickupSoundWarned;
        private static AudioClip _pickupSound;
        private static AudioClip _fallbackGrabSound;
        private static AudioClip _fallbackDropSound;
        private static Sprite _simpleIcon;

        internal static GameObject PrefabFor(string configId)
        {
            try
            {
                return Prefabs.TryGetValue(configId ?? string.Empty, out GameObject prefab) ? prefab : null;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Prefab lookup failed for '{configId}': {e.Message}");
                return null;
            }
        }

        internal static Item ItemFor(string configId)
        {
            try
            {
                return Items.TryGetValue(configId ?? string.Empty, out Item item) ? item : null;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Item lookup failed for '{configId}': {e.Message}");
                return null;
            }
        }

        /// <summary>How many ammo pickups are actually registered, for the positive receipts that
        /// distinguish "registered nothing" from "never ran" (#277).</summary>
        internal static int RegisteredCount => Prefabs.Count;

        /// <summary>Idempotent and independent of vanilla prefabs, so it is safe at network startup.</summary>
        internal static bool TryRegisterAll()
        {
            try
            {
                RefreshFallbackSounds();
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
                // Interior distribution moved onto DawnLib's weight table here (#269), replacing
                // AmmoPickupPatches.InjectScrapPools. The two could not coexist: DawnLib inserts a
                // SpawnableItemWithRarity for every item that has scrap info and OVERWRITES its
                // rarity from the weight table on each round, so a hand-injected entry would keep
                // its object identity and lose its number. Same field, same default rarities.
                WeaponAmmoType family = config.AmmoType;
                DawnLibCompat.RegisterItem(
                    config.Id,
                    item,
                    shopEnabled: () => ArmoryContentConfig.IsAmmoPurchasable(family),
                    shopPrice: () => ArmoryContentConfig.AmmoShopPrice(family),
                    shopDescription: config.ShopDescription,
                    interiorWeight: () => config.ScrapRarity);

                Prefabs[config.Id] = prefab;
                Items[config.Id] = item;
                if (holder != null)
                    PrefabHolders.Add(holder);

                NetworkObject networkObject = prefab.GetComponent<NetworkObject>();
                Plugin.Log?.LogInfo(
                    $"[Y4NGZAmmo] Registered {config.DisplayName} (hash={networkObject?.GlobalObjectIdHash ?? 0u}, " +
                    $"rounds={config.RoundsGranted}, scrapRarity={config.ScrapRarity}).");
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
            networkObject.AutoObjectParentSync = true;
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
            prop.grabbable = true;
            prop.grabbableToEnemies = false;
            prop.deactivated = false;
            prop.isHeld = false;
            prop.isPocketed = false;
            prop.isInFactory = false;
            prop.scrapValue = (config.ScrapMinValue + config.ScrapMaxValue) / 2;
            prop.rotateObject = false;
            prop.propBody = body;
            prop.originalScale = Vector3.one;
            prop.customGrabTooltip = "Collect ammunition";

            VisualBuildResult visual = BuildVisual(root, config);
            BoxCollider pickupCollider = root.AddComponent<BoxCollider>();
            pickupCollider.isTrigger = false;
            pickupCollider.center = visual.LocalBounds.center;
            pickupCollider.size = new Vector3(
                Mathf.Max(MinimumPickupWidth, visual.LocalBounds.size.x + 0.05f),
                Mathf.Max(MinimumPickupHeight, visual.LocalBounds.size.y + 0.04f),
                Mathf.Max(MinimumPickupDepth, visual.LocalBounds.size.z + 0.05f));
            Vector3 colliderCenter = pickupCollider.center;
            colliderCenter.y = Mathf.Max(
                colliderCenter.y,
                pickupCollider.size.y * 0.5f + VisualFloorClearance - PickupRootGroundOffset);
            pickupCollider.center = colliderCenter;
            pickupCollider.enabled = true;
            pickupCollider.gameObject.layer = PropsLayer;
            SetTagSafe(pickupCollider.gameObject, "PhysicsProp");

            prop.propColliders = new Collider[] { pickupCollider };
            prop.mainObjectRenderer = visual.Renderer;

            BuildScanNode(root, pickupCollider, config);
            AmmoPickupItem companion = root.AddComponent<AmmoPickupItem>();
            companion.ConfigId = config.Id;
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
                visual.transform.localScale = Vector3.one * scale;
                visual.transform.localPosition = new Vector3(
                    -meshBounds.center.x * scale,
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
            Renderer[] renderers = visual.GetComponentsInChildren<Renderer>(true);
            if (renderers.Length == 0)
            {
                UnityEngine.Object.DestroyImmediate(visual);
                return false;
            }

            Bounds bounds = renderers[0].bounds;
            for (int i = 1; i < renderers.Length; i++)
                bounds.Encapsulate(renderers[i].bounds);

            float longest = Mathf.Max(
                0.00001f,
                WeaponAssetLoader.LongestAxis(bounds.size));
            visual.transform.localScale *= Mathf.Max(0.01f, config.TargetWorldSize) / longest;

            bounds = renderers[0].bounds;
            for (int i = 1; i < renderers.Length; i++)
                bounds.Encapsulate(renderers[i].bounds);
            Vector3 centerLocal = root.transform.InverseTransformPoint(bounds.center);
            Vector3 bottomLocal = root.transform.InverseTransformPoint(
                new Vector3(bounds.center.x, bounds.min.y, bounds.center.z));
            visual.transform.localPosition += new Vector3(
                -centerLocal.x,
                VisualFloorClearance - PickupRootGroundOffset - bottomLocal.y,
                -centerLocal.z);

            bounds = renderers[0].bounds;
            for (int i = 1; i < renderers.Length; i++)
                bounds.Encapsulate(renderers[i].bounds);
            Vector3 localCenter = root.transform.InverseTransformPoint(bounds.center);
            Vector3 rootScale = root.transform.lossyScale;
            Vector3 localSize = new Vector3(
                bounds.size.x / Mathf.Max(0.00001f, Mathf.Abs(rootScale.x)),
                bounds.size.y / Mathf.Max(0.00001f, Mathf.Abs(rootScale.y)),
                bounds.size.z / Mathf.Max(0.00001f, Mathf.Abs(rootScale.z)));
            result = new VisualBuildResult(renderers[0] as MeshRenderer, new Bounds(localCenter, localSize));
            return true;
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

                ScanNodeProperties scanNode = scanObject.AddComponent<ScanNodeProperties>();
                scanNode.headerText = config.DisplayName;
                scanNode.subText = "Ammunition";
                scanNode.maxRange = 24;
                scanNode.minRange = 1;
                scanNode.requiresLineOfSight = false;
                scanNode.nodeType = 0;
                scanNode.creatureScanID = -1;
                scanNode.scrapValue = (config.ScrapMinValue + config.ScrapMaxValue) / 2;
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
                item.twoHanded = false;
                item.twoHandedAnimation = false;
                item.canBeGrabbedBeforeGameStart = true;
                item.disallowUtilitySlot = true;
                item.weight = 1f;
                item.itemSpawnsOnGround = true;
                item.isConductiveMetal = true;
                item.isScrap = true;
                item.creditsWorth = (config.ScrapMinValue + config.ScrapMaxValue) / 2;
                item.minValue = config.ScrapMinValue;
                item.maxValue = config.ScrapMaxValue;
                item.spawnPrefab = prefab;
                item.requiresBattery = false;
                // Authored hotbar icon (#279) first; the 2x2 amber square stays as the fallback
                // so a missing PNG keeps today's visuals rather than a white box.
                item.itemIcon = WeaponAssetLoader.LoadIconSprite(config.Id) ?? GetSimpleIcon();
                item.grabAnimationTime = 0.25f;
                item.grabSFX = _pickupSound != null ? _pickupSound : _fallbackGrabSound;
                item.dropSFX = _fallbackDropSound;
                item.syncGrabFunction = true;
                item.syncUseFunction = false;
                item.syncDiscardFunction = true;
                item.syncInteractLRFunction = false;
                item.saveItemVariable = false;
                item.toolTips = Array.Empty<string>();
                // PlayerControllerB.SetHoverTipAndCurrentInteractTrigger linecasts to the
                // GrabbableObject root on the room-collider mask. Keep that root above the
                // floor while the visual/collider offsets above keep the model grounded.
                item.verticalOffset = PickupRootGroundOffset;
                item.floorYOffset = 0;
                item.allowDroppingAheadOfPlayer = true;
                item.restingRotation = Vector3.zero;
                item.rotationOffset = Vector3.zero;
                item.positionOffset = Vector3.zero;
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

        private static void RefreshFallbackSounds()
        {
            try
            {
                if (_fallbackGrabSound != null && _fallbackDropSound != null)
                    return;

                foreach (Item candidate in Resources.FindObjectsOfTypeAll<Item>())
                {
                    if (candidate == null || candidate.spawnPrefab == null
                        || candidate.spawnPrefab.GetComponent<AmmoPickupItem>() != null)
                        continue;

                    if (_fallbackGrabSound == null && candidate.grabSFX != null)
                        _fallbackGrabSound = candidate.grabSFX;
                    if (_fallbackDropSound == null && candidate.dropSFX != null)
                        _fallbackDropSound = candidate.dropSFX;
                    if (_fallbackGrabSound != null && _fallbackDropSound != null)
                        break;
                }

                AudioClip[] genericGrabSounds = StartOfRound.Instance?.playerGrabSFX;
                if (_fallbackGrabSound == null && genericGrabSounds != null && genericGrabSounds.Length > 0)
                    _fallbackGrabSound = genericGrabSounds[0];
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Could not resolve vanilla pickup sounds: {e.Message}");
            }
        }

        private static void ApplySoundsToRegisteredItems()
        {
            try
            {
                foreach (Item item in Items.Values)
                {
                    if (item == null)
                        continue;
                    if (_pickupSound != null)
                        item.grabSFX = _pickupSound;
                    else if (item.grabSFX == null)
                        item.grabSFX = _fallbackGrabSound;
                    if (item.dropSFX == null)
                        item.dropSFX = _fallbackDropSound;
                }
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Could not apply pickup sounds: {e.Message}");
            }
        }

        private static void TryBeginPickupSoundLoad()
        {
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
                        Plugin.Log?.LogWarning($"[Y4NGZAmmo] {PickupSoundFileName} is missing; ammo pickups will keep a vanilla/default grab sound.");
                    }
                    return;
                }

                _pickupSoundLoadAttempted = true;
                // The persistent runner, not the plugin: the plugin's GameObject is BepInEx's manager
                // object and may already be destroyed by the time this runs, which would abandon the
                // load with no sound and no error (#277).
                if (Y4NGZPersistentRunner.Run(LoadPickupSound(path)) == null)
                    Plugin.Log?.LogWarning("[Y4NGZAmmo] Could not start the pickup sound load; keeping defaults.");
            }
            catch (Exception e)
            {
                _pickupSoundLoadAttempted = true;
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Pickup sound load could not start; keeping defaults: {e.Message}");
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
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Pickup sound request failed to start; keeping defaults: {e.Message}");
                yield break;
            }

            yield return operation;

            try
            {
                if (request.result != UnityWebRequest.Result.Success)
                {
                    Plugin.Log?.LogWarning($"[Y4NGZAmmo] Pickup sound failed to load; keeping defaults: {request.error}");
                    yield break;
                }

                AudioClip clip = DownloadHandlerAudioClip.GetContent(request);
                if (clip == null)
                {
                    Plugin.Log?.LogWarning("[Y4NGZAmmo] Pickup sound decoded as null; keeping defaults.");
                    yield break;
                }

                clip.name = "Y4NGZ_AmmoPickup";
                _pickupSound = clip;
                ApplySoundsToRegisteredItems();
                Plugin.Log?.LogInfo("[Y4NGZAmmo] Loaded shared ammo pickup grab sound.");
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Pickup sound processing failed; keeping defaults: {e.Message}");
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
            try
            {
                int layer = LayerMask.NameToLayer(name);
                return layer >= 0 ? layer : fallback;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Layer '{name}' lookup failed: {e.Message}");
                return fallback;
            }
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

        internal static void DebugSpawnAllAtLocalPlayer()
        {
            try
            {
                if (!TryRegisterAll())
                {
                    Plugin.Log?.LogWarning("[Y4NGZAmmo] Dev spawn skipped because ammo pickup registration is incomplete.");
                    return;
                }

                NetworkManager network = NetworkManager.Singleton;
                if (network == null || !network.IsServer)
                {
                    Plugin.Log?.LogWarning("[Y4NGZAmmo] Dev spawn requires being the host.");
                    return;
                }

                PlayerControllerB player = StartOfRound.Instance?.localPlayerController;
                if (player == null)
                {
                    Plugin.Log?.LogWarning("[Y4NGZAmmo] Dev spawn skipped because the local player is unavailable.");
                    return;
                }

                int index = 0;
                foreach (AmmoPickupConfig config in AmmoPickupCatalog.All())
                {
                    try
                    {
                        GameObject prefab = PrefabFor(config.Id);
                        if (prefab == null)
                            continue;

                        float lateral = (index - 1.5f) * 0.42f;
                        Vector3 position = player.transform.position
                            + player.transform.forward * 1.35f
                            + player.transform.right * lateral
                            + Vector3.up * 0.55f;
                        GameObject instance = UnityEngine.Object.Instantiate(prefab, position, Quaternion.identity);
                        instance.SetActive(true);
                        NetworkObject networkObject = instance.GetComponent<NetworkObject>();
                        if (networkObject == null)
                        {
                            UnityEngine.Object.Destroy(instance);
                            throw new InvalidOperationException("Spawned prefab has no NetworkObject.");
                        }

                        networkObject.Spawn();
                        Plugin.Log?.LogInfo($"[Y4NGZAmmo] Dev-spawned {config.DisplayName} at {position}.");
                    }
                    catch (Exception e)
                    {
                        Plugin.Log?.LogWarning($"[Y4NGZAmmo] Dev spawn failed for {config.DisplayName}: {e.Message}");
                    }
                    finally
                    {
                        index++;
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Dev spawn failed safely: {e}");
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
