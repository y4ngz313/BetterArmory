using System;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Serializable identity companion copied onto every instantiated ammo pickup. The actual
    /// grabbable remains vanilla <see cref="PhysicsProp"/>; this component adds no networking.
    /// </summary>
    internal sealed class AmmoPickupItem : MonoBehaviour
    {
        public string ConfigId = AmmoPickupCatalog.ShotgunShellsBoxId;

        [NonSerialized]
        internal bool ConsumptionStarted;

        internal AmmoPickupConfig Config
        {
            get
            {
                try
                {
                    return AmmoPickupCatalog.ById(ConfigId);
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning($"[Y4NGZAmmo] Could not resolve pickup config '{ConfigId}': {e.Message}");
                    return AmmoPickupCatalog.ShotgunShellsBox;
                }
            }
        }
    }
}
