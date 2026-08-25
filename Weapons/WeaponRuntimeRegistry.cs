using System;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Generation-neutral lookup for callers that want a registered weapon, not an implementation
    /// detail. Keeping this seam explicit lets an individual weapon migrate from the cloned
    /// registry to the native one without disappearing from rewards, icons, dev spawning, or name
    /// collision handling.
    /// </summary>
    internal static class WeaponRuntimeRegistry
    {
        internal static bool TryRegisterAll()
        {
            bool cloned = WeaponRegistry.TryRegisterAll();
            bool native = NativeWeaponRegistry.TryRegisterAll();
            return cloned && native;
        }

        internal static GameObject PrefabFor(string configId)
        {
            WeaponConfig config = ExactConfig(configId);
            if (config == null)
                return null;
            return config.Native
                ? NativeWeaponRegistry.PrefabFor(config.Id)
                : WeaponRegistry.PrefabFor(config.Id);
        }

        internal static Item ItemFor(string configId)
        {
            WeaponConfig config = ExactConfig(configId);
            if (config == null)
                return null;
            return config.Native
                ? NativeWeaponRegistry.ItemFor(config.Id)
                : WeaponRegistry.ItemFor(config.Id);
        }

        internal static void DebugSpawnAtLocalPlayer(WeaponConfig config)
        {
            if (config == null)
                return;
            if (config.Native)
                NativeWeaponRegistry.DebugSpawnAtLocalPlayer(config);
            else
                WeaponRegistry.DebugSpawnWeaponAtLocalPlayer(config);
        }

        private static WeaponConfig ExactConfig(string configId)
        {
            if (string.IsNullOrEmpty(configId))
                return null;
            WeaponConfig config = WeaponCatalog.ById(configId);
            return config != null && string.Equals(config.Id, configId, StringComparison.Ordinal)
                ? config
                : null;
        }
    }
}
