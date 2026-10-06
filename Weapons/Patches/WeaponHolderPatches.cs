using System;
using GameNetcodeStuff;
using HarmonyLib;

namespace Y4NGZUpgrades.Weapons.Patches
{
    [HarmonyPatch]
    internal static class WeaponHolderPatches
    {
        // This is reached on EVERY peer by the accepted vanilla grab ClientRpc, as well as normal
        // slot switches. Resolve the selected slot, not fillSlotWithItem (null on normal switches).
        [HarmonyPatch(typeof(PlayerControllerB), "SwitchToItemSlot", new Type[] { typeof(int), typeof(GrabbableObject) })]
        [HarmonyPostfix, HarmonyPriority(Priority.Last)]
        private static void SwitchToItemSlot_Postfix(PlayerControllerB __instance)
        {
            Repair(__instance, true);
        }

        // Recover a field overwritten after equip before input/FP code reads it. Inventory and
        // network-owner guards keep a stale previous player's update from undoing a handoff.
        [HarmonyPatch(typeof(PlayerControllerB), "Update")]
        [HarmonyPrefix, HarmonyPriority(Priority.First)]
        private static void Update_Prefix(PlayerControllerB __instance)
        {
            Repair(__instance, false);
        }

        private static void Repair(PlayerControllerB player, bool equipping)
        {
            try
            {
                WeaponHolderReconciliation.Reconcile(player, equipping);
            }
            catch (Exception exception)
            {
                // Do not let a destroyed object during teardown interrupt vanilla player updates.
                WeaponHolderReconciliation.LogRepairFailure(exception);
            }
        }

        [HarmonyPatch(typeof(PlayerControllerB), "DropHeldItem")]
        [HarmonyPostfix]
        private static void DropHeldItem_Postfix(GrabbableObject dropItem)
        {
            // Death/disconnect drops do not necessarily invoke DiscardItem on the departed peer.
            WeaponHolderReconciliation.ClearDroppedHolder(dropItem);
        }

        [HarmonyPatch(typeof(GameNetworkManager), nameof(GameNetworkManager.Disconnect))]
        [HarmonyPostfix]
        private static void Disconnect_Postfix() => WeaponHolderReconciliation.Reset();
    }
}
