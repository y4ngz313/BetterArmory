using System;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Generation-neutral lookup for callers that want a registered weapon, not an implementation
    /// detail. Keeping this seam explicit lets an individual weapon migrate from the cloned
    /// registry to the native one without its callers changing.
    /// </summary>
    internal static class WeaponRuntimeRegistry
    {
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
