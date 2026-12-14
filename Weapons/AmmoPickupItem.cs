using System;
using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Serializable identity companion copied onto every instantiated ammo pickup. The actual
    /// grabbable remains vanilla <see cref="PhysicsProp"/>: the grab key takes the box into a hotbar
    /// slot through vanilla's grab, and left click, on the box on the ground or in hand, loads it
    /// into the reserve through the static named messages in <see cref="AmmoPickupNet"/>. While its
    /// family is kept as inventory items (<see cref="AmmoStorage.UsesInventory"/>) the box instead
    /// holds <see cref="RoundsLeft"/>, which reloads and throws spend through the same messages.
    /// This component adds no networking.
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

        /// <summary>Every live box whose <see cref="RoundsLeft"/> was set: the boxes the host's
        /// late-join snapshot carries.</summary>
        private static readonly HashSet<AmmoPickupItem> PartlyUsed = new HashSet<AmmoPickupItem>();

        internal static HashSet<AmmoPickupItem> PartlyUsedBoxes => PartlyUsed;

        public string ConfigId = AmmoPickupCatalog.ShotgunShellsBoxId;

        /// <summary>Host only: set when a collect or a load claims this box, so a later request for it
        /// is refused.</summary>
        [NonSerialized]
        internal bool ConsumptionStarted;

        /// <summary>Set once a spend or the host's count reaches this box; -1 while it is untouched.</summary>
        [NonSerialized]
        private int _roundsLeft = -1;

        /// <summary>
        /// Rounds this box still holds as an inventory item: its family's 'Rounds Per Box' until a
        /// spend or the host's count sets it. The host's count is the truth; a spending owner sets its
        /// own copy ahead of the host's answer. Not saved with the ship: a box loaded from a save
        /// starts full.
        /// </summary>
        internal int RoundsLeft
        {
            get => _roundsLeft >= 0 ? _roundsLeft : Config.RoundsGranted;
            set
            {
                _roundsLeft = Math.Max(0, value);
                PartlyUsed.Add(this);
            }
        }

        private void OnDestroy() => PartlyUsed.Remove(this);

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
