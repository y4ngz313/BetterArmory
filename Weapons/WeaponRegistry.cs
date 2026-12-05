using System;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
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
                    // Fixed now, so a change to the mode, a toggle or the rarity applies at the next launch.
                    int interiorWeight = ArmoryContentConfig.WeaponInteriorWeight(config);
                    BuildAndRegister(config, vanillaShotgun, interiorWeight,
                        prefab => Prefabs[config.Id] = prefab, item => Items[config.Id] = item);

                    GameObject registered = PrefabFor(config.Id);
                    uint hash = registered != null && registered.GetComponent<NetworkObject>() != null
                        ? registered.GetComponent<NetworkObject>().GlobalObjectIdHash
                        : 0u;
                    Plugin.Log?.LogInfo($"[Y4NGZWeapons] Registered {config.DisplayName} clone (hash={hash}, " +
                        $"NetworkManager.IsListening={nm?.IsListening}): interior weight {interiorWeight} " +
                        $"(Acquisition Mode {ArmoryContentConfig.Acquisition}). If IsListening=True the host " +
                        "already started — a runtime-registered network prefab may not replicate to clients.");
                }

                _registered = true;
                ArmoryContentConfig.WeaponApplied += OnWeaponApplied;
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

        private static void BuildAndRegister(WeaponConfig config, Item vanillaShotgun, int interiorWeight,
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
            NativeWeaponRegistry.CopyCatalogValues(config, item, null, CarriesOwnWeight(config));
            // #660: Instantiate above copies the vanilla Shotgun's isScrap = true; clones are shop
            // items like native weapons, so isScrap comes from config. Conductivity is forced false
            // whatever the vanilla Shotgun asset carries. canBeGrabbedBeforeGameStart keeps the vanilla
            // Shotgun's false, and CanBeGrabbedBeforeGameStart is unread for clones.
            item.isScrap = config.IsScrap;
            item.isConductiveMetal = false;
            item.spawnPrefab = clone;
            item.hideFlags = HideFlags.HideAndDontSave;
            UnityEngine.Object.DontDestroyOnLoad(item);

            if (shotgun != null)
            {
                shotgun.itemProperties = item;
                shotgun.customGrabTooltip = "Pick up " + config.DisplayName;
            }

            ConfigureScanMetadata(clone, config);

            if (config.FireMode == WeaponFireMode.ContinuousStream)
            {
                item.holdButtonUse = true;
                item.syncUseFunction = true;
                item.syncInteractLRFunction = true;
                item.saveItemVariable = true;
                item.toolTips = new[] { "Fire : [{ActivateItem}]", "Reload fuel : [{ReloadWeapon}]" };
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

            WeaponVisuals.Apply(config.Id, clone, shotgun);

            DawnLibCompat.FixMixerGroups(clone);
            DawnLibCompat.RegisterNetworkPrefab(clone);
            string weaponId = config.Id;
            DawnLibCompat.RegisterItem(
                weaponId,
                item,
                shopEnabled: () => ArmoryContentConfig.IsWeaponInShop(config),
                shopPrice: () => ArmoryContentConfig.WeaponShopPrice(weaponId, config.ShopPrice),
                shopDescription: config.ShopDescription,
                interiorWeight: interiorWeight);

            storePrefab(clone);
            storeItem(item);
        }

        /// <summary>The flamethrower takes its carry weight and hands from its Weight and Two Handed
        /// keys; any other clone keeps the vanilla shotgun's.</summary>
        private static bool CarriesOwnWeight(WeaponConfig config) =>
            config.FireMode == WeaponFireMode.ContinuousStream;

        private static void OnWeaponApplied(WeaponConfig config)
        {
            Item item = ItemFor(config.Id);
            if (item == null)
                return;

            try
            {
                NativeWeaponRegistry.FollowCatalog(config, item, null, CarriesOwnWeight(config));
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning(
                    $"[Y4NGZWeapons] {config.DisplayName}'s Item could not follow the settings in use: {e.Message}");
            }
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
    }
}
