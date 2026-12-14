using System.Collections.Generic;
using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The local player's ammunition items as a store (<see cref="AmmoStorage"/>, for families kept
    /// as inventory items): the rounds left in the matching boxes in the hotbar slots. A draw takes
    /// from the box with the fewest rounds first (<see cref="InventoryAmmoRules.TryPlanDraw"/>) and
    /// each box it touches is spent through the host (<see cref="AmmoPickupNet.Spend"/>), which
    /// removes a box the draw empties. Belt slots never hold ammunition (<c>disallowUtilitySlot</c>).
    /// </summary>
    internal static class InventoryAmmo
    {
        // Reused by TryConsume: a slot's rounds and what the draw takes from it. Grown, never shrunk,
        // so a hotbar of any size allocates once.
        private static readonly List<int> SlotRounds = new List<int>(8);
        private static int[] _takes = new int[8];

        /// <summary>The rounds of <paramref name="type"/> left in the local player's slots.</summary>
        internal static int Count(WeaponAmmoType type)
        {
            GrabbableObject[] slots = LocalSlots();
            if (slots == null)
                return 0;

            int total = 0;
            for (int i = 0; i < slots.Length; i++)
            {
                if (TryGetBox(slots[i], type, out AmmoPickupItem box))
                    total += box.RoundsLeft;
            }
            return total;
        }

        /// <summary>Takes <paramref name="amount"/> rounds of <paramref name="type"/> from the local
        /// player's slots, or nothing when they hold fewer.</summary>
        internal static bool TryConsume(WeaponAmmoType type, int amount)
        {
            if (amount <= 0)
                return true;

            GrabbableObject[] slots = LocalSlots();
            if (slots == null)
                return false;

            SlotRounds.Clear();
            for (int i = 0; i < slots.Length; i++)
                SlotRounds.Add(TryGetBox(slots[i], type, out AmmoPickupItem box) ? box.RoundsLeft : 0);
            if (_takes.Length < slots.Length)
                _takes = new int[slots.Length];
            if (!InventoryAmmoRules.TryPlanDraw(SlotRounds, amount, _takes))
                return false;

            for (int i = 0; i < slots.Length; i++)
            {
                if (_takes[i] > 0)
                    AmmoPickupNet.Spend(slots[i], slots[i].GetComponent<AmmoPickupItem>(), _takes[i]);
            }
            AmmoStorage.RaiseChanged();
            return true;
        }

        /// <summary>Whether <paramref name="player"/>'s slots hold a box of <paramref name="type"/>
        /// with a round left, on this peer's counts: the host's check before it accepts a throw.</summary>
        internal static bool Carries(PlayerControllerB player, WeaponAmmoType type)
        {
            GrabbableObject[] slots = player != null ? player.ItemSlots : null;
            if (slots == null)
                return false;

            for (int i = 0; i < slots.Length; i++)
            {
                if (TryGetBox(slots[i], type, out AmmoPickupItem box) && box.RoundsLeft > 0)
                    return true;
            }
            return false;
        }

        private static bool TryGetBox(GrabbableObject item, WeaponAmmoType type, out AmmoPickupItem box)
        {
            box = null;
            return item != null && item.TryGetComponent(out box) && box.Config.AmmoType == type;
        }

        private static GrabbableObject[] LocalSlots()
        {
            GameNetworkManager network = GameNetworkManager.Instance;
            PlayerControllerB local = network != null ? network.localPlayerController : null;
            return local != null ? local.ItemSlots : null;
        }
    }
}
