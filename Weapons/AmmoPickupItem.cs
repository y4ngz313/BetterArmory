using System;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Serializable identity companion copied onto every instantiated ammo pickup. The actual
    /// grabbable remains vanilla <see cref="PhysicsProp"/>; collection goes through the static
    /// named messages in <see cref="AmmoPickupNet"/>, so this component adds no networking.
    /// </summary>
    internal sealed class AmmoPickupItem : MonoBehaviour
    {
        /// <summary>The pickup's hover label, which the hover-tip patch also keys on.</summary>
        internal const string CollectTooltip = "Collect ammunition";

        public string ConfigId = AmmoPickupCatalog.ShotgunShellsBoxId;

        /// <summary>Host only: set when a collect request claims this box, so a second request that
        /// arrives before the despawn lands is refused.</summary>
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
