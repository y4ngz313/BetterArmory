using System;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Builds each weapon as a clone of LC's vanilla <c>ShotgunItem</c> prefab (spec P1 decision:
    /// reuse the already-Netcode-weaved fire/reload + real gun mesh + TP/FP hold anims), tags it with
    /// a <see cref="Y4NGZWeaponItem"/> companion, stamps a fresh stable network hash, and registers it
    /// through DawnLib. No new RPCs are introduced — the clone's networking is byte-for-byte the vanilla
    /// shotgun's.
    ///
    /// TIMING (in-game validation item): cloning needs the vanilla shotgun prefab loaded, so
    /// <see cref="TryRegisterAll"/> is idempotent and called from several hooks (plugin Awake best-effort
    /// + StartOfRound). If DawnLib requires plugin-load registration and the vanilla prefab isn't ready
    /// that early, move the single call site — the build logic here is hook-agnostic.
    /// </summary>
    internal static class WeaponRegistry
    {
        private static readonly System.Collections.Generic.Dictionary<string, GameObject> Prefabs =
            new System.Collections.Generic.Dictionary<string, GameObject>();
        private static readonly System.Collections.Generic.Dictionary<string, Item> Items =
            new System.Collections.Generic.Dictionary<string, Item>();
        private static readonly System.Collections.Generic.List<GameObject> PrefabHolders =
            new System.Collections.Generic.List<GameObject>();

        internal static GameObject HeavyShotgunPrefab => WeaponRuntimeRegistry.PrefabFor(WeaponCatalog.HeavyShotgunId);
        internal static Item HeavyShotgunItem => WeaponRuntimeRegistry.ItemFor(WeaponCatalog.HeavyShotgunId);

        internal static GameObject PrefabFor(string configId)
        {
            return Prefabs.TryGetValue(configId ?? string.Empty, out GameObject prefab) ? prefab : null;
        }

        internal static Item ItemFor(string configId)
        {
            return Items.TryGetValue(configId ?? string.Empty, out Item item) ? item : null;
        }

        private static bool _registered;

        /// <summary>How many cloned weapons are actually registered, for the positive registration
        /// receipts (#277).</summary>
        internal static int RegisteredCount => Prefabs.Count;

        /// <summary>Idempotent. Returns true once every weapon is registered; false while the vanilla
        /// source prefab is not yet available (caller may retry from a later hook).</summary>
        internal static bool TryRegisterAll()
        {
            if (_registered)
            {
                // Authored weapon audio decodes asynchronously; re-apply on every call so a clip
                // that landed after registration still reaches the template and live instances.
                WeaponSoundRegistry.TryApplyAll();
                return true;
            }

            Item vanillaShotgun = FindVanillaShotgunItem();
            if (vanillaShotgun == null || vanillaShotgun.spawnPrefab == null)
                return false;

            try
            {
                NetworkManager nm = NetworkManager.Singleton;
                foreach (WeaponConfig config in WeaponCatalog.All())
                {
                    // Same contract as the native generation: a disabled weapon is never built, so
                    // nothing downstream (shop, scrap pool, LUCKY-8 pool) can reference it.
                    if (!ArmoryContentConfig.IsWeaponEnabled(config.Id))
                    {
                        Plugin.Log?.LogInfo(
                            $"[Y4NGZWeapons] {config.DisplayName} is disabled in config; not registering it.");
                        continue;
                    }

                    BuildAndRegister(config, vanillaShotgun,
                        prefab => Prefabs[config.Id] = prefab, item => Items[config.Id] = item);

                    GameObject registered = PrefabFor(config.Id);
                    uint hash = registered != null && registered.GetComponent<NetworkObject>() != null
                        ? registered.GetComponent<NetworkObject>().GlobalObjectIdHash
                        : 0u;
                    Plugin.Log?.LogInfo($"[Y4NGZWeapons] Registered {config.DisplayName} clone (hash={hash}, " +
                        $"NetworkManager.IsListening={nm?.IsListening}). If IsListening=True the host already " +
                        "started — a runtime-registered network prefab may not replicate to clients.");
                }

                _registered = true;
                WeaponSoundRegistry.TryApplyAll();
                // Names which weapons' authored spread never reaches a bullet (#113). Emitted here
                // because this is where the cloned generation — the whole of that list — comes
                // online, and it covers the native catalog in the same pass.
                WeaponAccuracy.LogCosmeticSpreadWeapons();
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"[Y4NGZWeapons] Weapon registration failed: {e}");
                return false;
            }
        }

        private static void BuildAndRegister(WeaponConfig config, Item vanillaShotgun,
            Action<GameObject> storePrefab, Action<Item> storeItem)
        {
            GameObject clone = CloneInactive(vanillaShotgun.spawnPrefab, "Y4NGZ_" + config.Id + "_Prefab");

            NetworkObject networkObject = clone.GetComponent<NetworkObject>();
            AssignStableNetworkHash(networkObject, config.Id);

            Y4NGZWeaponItem companion = clone.AddComponent<Y4NGZWeaponItem>();
            companion.ConfigId = config.Id;

            ShotgunItem shotgun = clone.GetComponent<ShotgunItem>();

            Item item = UnityEngine.Object.Instantiate(vanillaShotgun);
            // Authored hotbar icon (#279), null-guarded: with no PNG the clone keeps the vanilla
            // shotgun icon it inherited from the Instantiate above.
            Sprite icon = WeaponAssetLoader.LoadIconSprite(config.Id);
            if (icon != null)
                item.itemIcon = icon;
            item.name = "Y4NGZ_" + config.Id + "_Item";
            item.itemName = config.DisplayName;
            item.creditsWorth = config.CreditsWorth;
            item.minValue = config.CreditsWorth;
            item.maxValue = config.CreditsWorth;
            item.spawnPrefab = clone;
            item.hideFlags = HideFlags.HideAndDontSave;
            UnityEngine.Object.DontDestroyOnLoad(item);

            if (shotgun != null)
                shotgun.itemProperties = item;

            ConfigureScanMetadata(clone, config);

            if (config.FireMode == WeaponFireMode.ContinuousStream)
            {
                item.holdButtonUse = true;
                item.syncUseFunction = true;
                item.syncInteractLRFunction = true;
                item.saveItemVariable = true;
                // Config-driven since #285. These three were a hardcoded true/true plus whatever
                // weight the vanilla shotgun Item above happened to carry; the authored WeaponConfig
                // values reproduce that exactly, and ApplyToCatalogs has already folded the player's
                // config over them by the time registration runs.
                item.weight = config.Weight;
                item.twoHanded = config.TwoHanded;
                item.twoHandedAnimation = config.TwoHandedAnimation;
                item.toolTips = new[] { "Fire : [LMB]", WeaponReloadInput.Tooltip("Reload fuel") };
                // This shell uses the Fuel reserve, never vanilla shotgun ammunition. Mods such
                // as ScienceBirdTweaks identify shotguns by ammo id 211 and otherwise write a
                // third (safety) tooltip into our two-entry fuel UI (BetterArmory #3).
                shotgun.gunCompatibleAmmoID = FlamethrowerStreamDriver.FuelAmmoCompatibilityId;
                clone.AddComponent<FlamethrowerStreamDriver>();
                shotgun.safetyOn = true;
                shotgun.hasHitGroundWithSafetyOff = false;
                shotgun.useCooldown = 0f;
                shotgun.currentUseCooldown = 0f;
            }
            else if (config.Id == WeaponCatalog.GrenadeLauncherId)
            {
                item.holdButtonUse = false;
                item.syncUseFunction = true;
                item.syncInteractLRFunction = true;
                item.saveItemVariable = true;
                // Config-driven, exactly as the ContinuousStream branch above (#285/#288). These
                // were a hardcoded true/true with no weight assignment at all, so the player's
                // Weight / Two Handed / Two Handed Animation keys were inert for this weapon. The
                // branch is unreachable while the launcher is unregistered pending rebalance, and
                // that is precisely why it had to be fixed now rather than at re-enable.
                item.weight = config.Weight;
                item.twoHanded = config.TwoHanded;
                item.twoHandedAnimation = config.TwoHandedAnimation;
                item.toolTips = new[]
                {
                    "Fire grenade : [LMB]",
                    WeaponReloadInput.Tooltip("Reload grenades"),
                    "Turn safety off : [Q]",
                };
                shotgun.safetyOn = true;
                shotgun.hasHitGroundWithSafetyOff = false;
                shotgun.useCooldown = config.FireCooldownSeconds;
                shotgun.currentUseCooldown = 0f;
            }

            WeaponVisuals.Apply(config.Id, clone, shotgun);

            DawnLibCompat.FixMixerGroups(clone);
            DawnLibCompat.RegisterNetworkPrefab(clone);
            string weaponId = config.Id;
            DawnLibCompat.RegisterItem(
                weaponId,
                item,
                shopEnabled: () => ArmoryContentConfig.IsWeaponPurchasable(weaponId),
                shopPrice: () => ArmoryContentConfig.WeaponShopPrice(weaponId, config.CreditsWorth),
                shopDescription: config.ShopDescription,
                interiorWeight: () => ArmoryContentConfig.WeaponInteriorWeight(weaponId));

            storePrefab(clone);
            storeItem(item);
        }

        private static void ConfigureScanMetadata(GameObject clone, WeaponConfig config)
        {
            if (clone == null || config == null)
                return;

            foreach (ScanNodeProperties node in clone.GetComponentsInChildren<ScanNodeProperties>(true))
            {
                node.headerText = config.DisplayName;
                if (config.FireMode == WeaponFireMode.ContinuousStream)
                    node.subText = "Fuel tank weapon";
                else if (config.Id == WeaponCatalog.GrenadeLauncherId)
                    node.subText = "Six-shot explosive launcher";
            }
        }

        /// <summary>
        /// Instantiate under an inactive holder so the clone never becomes active-in-hierarchy — the
        /// vanilla ShotgunItem's Awake/Start never runs on our template. The template keeps
        /// activeSelf=true so generic item spawners create visible, functional instances without
        /// needing a special SetActive(true) call.
        /// </summary>
        private static GameObject CloneInactive(GameObject source, string name)
        {
            var holder = new GameObject(name + "_InactiveHolder");
            holder.hideFlags = HideFlags.HideAndDontSave;
            holder.SetActive(false);
            UnityEngine.Object.DontDestroyOnLoad(holder);

            GameObject clone = UnityEngine.Object.Instantiate(source, holder.transform);
            clone.name = name;
            clone.hideFlags = HideFlags.None;
            clone.SetActive(true);
            PrefabHolders.Add(holder);
            return clone;
        }

        private static Item FindVanillaShotgunItem()
        {
            StartOfRound round = StartOfRound.Instance;
            if (round != null && round.allItemsList != null && round.allItemsList.itemsList != null)
            {
                foreach (Item candidate in round.allItemsList.itemsList)
                {
                    if (candidate != null && candidate.spawnPrefab != null
                        && candidate.spawnPrefab.GetComponent<ShotgunItem>() != null)
                        return candidate;
                }
            }

            // Fallback: scan loaded objects for the shotgun prefab (asset, not a live scene instance).
            foreach (ShotgunItem shotgun in Resources.FindObjectsOfTypeAll<ShotgunItem>())
            {
                if (shotgun == null)
                    continue;
                if (shotgun.itemProperties != null && shotgun.itemProperties.spawnPrefab != null
                    && !shotgun.gameObject.scene.IsValid())
                    return shotgun.itemProperties;
            }

            return null;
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
                    byte[] bytes = md5.ComputeHash(Encoding.UTF8.GetBytes(Plugin.Guid + ".Weapon." + id));
                    hash = BitConverter.ToUInt32(bytes, 0);
                }

                FieldInfo field =
                    typeof(NetworkObject).GetField("GlobalObjectIdHash", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    ?? typeof(NetworkObject).GetField("<GlobalObjectIdHash>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
                field?.SetValue(networkObject, hash);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] Failed to assign network hash for {id}: {e.Message}");
            }
        }

        // ---------------------------------------------------------------------
        // Foreign name collisions: another installed mod also ships an item named e.g.
        // "Heavy Shotgun". Two identically-named entries are indistinguishable in item lists
        // and the wrong gun gets spawned/looted. "Disable" = rename with a clear tag (safe:
        // itemName is display-only) + remove it from every moon's scrap pool. We deliberately
        // do NOT touch allItemsList or Terminal.buyableItemsList — both are index-coupled
        // (save data / terminal keywords) and removal corrupts other items.
        // ---------------------------------------------------------------------

        private const string DisabledNameTag = " [disabled by Y4NGZ]";

        internal static void DisableConflictingItems()
        {
            if (Plugin.WeaponsDisableConflictingItems != null && !Plugin.WeaponsDisableConflictingItems.Value)
                return;

            StartOfRound round = StartOfRound.Instance;
            if (round == null || round.allItemsList == null || round.allItemsList.itemsList == null)
                return;

            foreach (WeaponConfig config in WeaponCatalog.AllRegistered())
            {
                foreach (Item item in round.allItemsList.itemsList)
                {
                    if (item == null || string.IsNullOrEmpty(item.itemName))
                        continue;
                    if (item.itemName.EndsWith(DisabledNameTag, StringComparison.Ordinal))
                        continue; // already handled on an earlier pass
                    if (!string.Equals(item.itemName.Trim(), config.DisplayName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (item == WeaponRuntimeRegistry.ItemFor(config.Id))
                        continue;
                    if (item.spawnPrefab != null
                        && (item.spawnPrefab.GetComponent<Y4NGZWeaponItem>() != null
                            || item.spawnPrefab.GetComponent<Y4NGZWeaponBase>() != null))
                        continue; // one of ours, from either generation

                    DisableForeignItem(round, item, config);
                }
            }
        }

        private static void DisableForeignItem(StartOfRound round, Item item, WeaponConfig config)
        {
            int scrapPoolRemovals = 0;
            if (round.levels != null)
            {
                foreach (SelectableLevel level in round.levels)
                {
                    if (level == null || level.spawnableScrap == null)
                        continue;
                    scrapPoolRemovals += level.spawnableScrap.RemoveAll(entry =>
                        entry != null && entry.spawnableItem == item);
                }
            }

            bool inShop = false;
            Terminal terminal = UnityEngine.Object.FindObjectOfType<Terminal>();
            if (terminal != null && terminal.buyableItemsList != null)
            {
                foreach (Item buyable in terminal.buyableItemsList)
                {
                    if (buyable == item)
                    {
                        inShop = true;
                        break;
                    }
                }
            }

            string originalName = item.itemName;
            item.itemName = originalName + DisabledNameTag;

            Plugin.Log?.LogWarning(
                $"[Y4NGZWeapons] Foreign item '{originalName}' (asset '{item.name}', prefab " +
                $"'{(item.spawnPrefab != null ? item.spawnPrefab.name : "null")}') collides with our " +
                $"{config.DisplayName} — renamed to '{item.itemName}', removed {scrapPoolRemovals} scrap-pool " +
                $"entr{(scrapPoolRemovals == 1 ? "y" : "ies")}{(inShop ? "; NOTE: it is also a terminal shop item (left buyable — index-coupled)" : string.Empty)}.");
        }

        // ---------------------------------------------------------------------
        // Dev-only spawn so the P1 slice is testable before loot distribution (P6) exists.
        // Host-authoritative: only the server may spawn a network object.
        // ---------------------------------------------------------------------
        internal static void DebugSpawnHeavyShotgunAtLocalPlayer()
        {
            WeaponRuntimeRegistry.DebugSpawnAtLocalPlayer(WeaponCatalog.HeavyShotgun);
        }

        internal static void DebugSpawnWeaponAtLocalPlayer(WeaponConfig config)
        {
            if (config == null)
                return;

            // Compatibility for older internal callers that still enter through this generation's
            // method after a specific weapon migrated.
            if (config.Native)
            {
                NativeWeaponRegistry.DebugSpawnAtLocalPlayer(config);
                return;
            }

            GameObject weaponPrefab = TryRegisterAll() ? PrefabFor(config.Id) : null;
            if (weaponPrefab == null)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] Debug spawn skipped: {config.DisplayName} not registered yet.");
                return;
            }

            NetworkManager network = NetworkManager.Singleton;
            if (network == null || !network.IsServer)
            {
                Plugin.Log?.LogWarning("[Y4NGZWeapons] Debug spawn requires being the host.");
                return;
            }

            PlayerControllerB player = StartOfRound.Instance != null ? StartOfRound.Instance.localPlayerController : null;
            Vector3 position = player != null
                ? player.transform.position + player.transform.forward * 1.4f + Vector3.up * 0.6f
                : Vector3.up;

            GameObject instance = UnityEngine.Object.Instantiate(weaponPrefab, position, Quaternion.identity);
            instance.SetActive(true);

            NetworkObject networkObject = instance.GetComponent<NetworkObject>();
            if (networkObject == null)
            {
                Plugin.Log?.LogError("[Y4NGZWeapons] Debug spawn failed: clone has no NetworkObject.");
                UnityEngine.Object.Destroy(instance);
                return;
            }

            Plugin.Log?.LogInfo($"[Y4NGZWeapons] Debug spawn: IsServer={network.IsServer} " +
                $"IsListening={network.IsListening} hash={networkObject.GlobalObjectIdHash} at {position}");

            try
            {
                networkObject.Spawn();
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError("[Y4NGZWeapons] NetworkObject.Spawn() threw — the clone is likely " +
                    $"not on the NetworkManager's registered prefab list (registration timing). {e}");
                UnityEngine.Object.Destroy(instance);
                return;
            }

            ShotgunItem shotgun = instance.GetComponent<ShotgunItem>();
            if (shotgun != null)
                shotgun.shellsLoaded = config.MagazineSize;

            // Dev: top up an empty reserve so reload-from-reserve is testable (leaves a non-empty
            // reserve alone so persistence-across-death stays demonstrable).
            int grant = Plugin.WeaponsDevGrantShells != null ? Plugin.WeaponsDevGrantShells.Value : 0;
            if (config.AmmoType == WeaponAmmoType.Fuel && grant > 0)
                grant = Math.Max(grant, 200);
            if (grant > 0 && AmmoReserve.Get(config.AmmoType) <= 0)
            {
                AmmoReserve.Set(config.AmmoType, grant);
                Plugin.Log?.LogInfo($"[Y4NGZWeapons] Dev-granted {grant} rounds ({config.AmmoType}) to the reserve.");
            }

            // Live alignment tuning: re-read config from disk and re-apply to this instance's gun mesh.
            Plugin.ReloadWeaponVisualConfig();
            WeaponVisuals.RetuneInstance(instance);

            Plugin.Log?.LogInfo($"[Y4NGZWeapons] Debug-spawned a {config.DisplayName} near the local player.");
        }
    }
}
