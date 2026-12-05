using System;
using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Serializable identity companion copied onto every instantiated ammo pickup. The actual
    /// grabbable remains vanilla <see cref="PhysicsProp"/>: the grab key takes the box into a hotbar
    /// slot through vanilla's grab, and left click, on the box on the ground or in hand, loads it
    /// into the reserve through the static named messages in <see cref="AmmoPickupNet"/>. This
    /// component adds no networking.
    /// </summary>
    internal sealed class AmmoPickupItem : MonoBehaviour
    {
        /// <summary>Every registered box's hover label (its display name). The hover-tip patch
        /// raycasts only while vanilla shows one of these, "Inventory full!" or a vanilla shell label.</summary>
        private static readonly HashSet<string> PrefabLabels = new HashSet<string>(StringComparer.Ordinal);

        internal static void RegisterPrefabLabel(string label)
        {
            if (!string.IsNullOrEmpty(label))
                PrefabLabels.Add(label);
        }

        internal static bool IsPrefabLabel(string text) => text != null && PrefabLabels.Contains(text);

        public string ConfigId = AmmoPickupCatalog.ShotgunShellsBoxId;

        /// <summary>Host only: set when a collect or a load claims this box, so a later request for it
        /// is refused.</summary>
        [NonSerialized]
        internal bool ConsumptionStarted;

        [NonSerialized]
        private AmmoPickupConfig _config;

        /// <summary>Resolved once per instance: the hover prompt reads it every frame.</summary>
        internal AmmoPickupConfig Config
        {
            get
            {
                if (_config != null)
                    return _config;

                try
                {
                    _config = AmmoPickupCatalog.ById(ConfigId);
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning($"[Y4NGZAmmo] Could not resolve pickup config '{ConfigId}': {e.Message}");
                    _config = AmmoPickupCatalog.ShotgunShellsBox;
                }
                return _config;
            }
        }
    }
}
