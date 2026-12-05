using System;
using BetterArmory;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons.Patches
{
    [HarmonyPatch]
    internal static class WeaponPresentationPatches
    {
        // Vanilla clears the outgoing grabAnim BEFORE PocketItem, then equips the next item.
        // A pocket postfix is already too late: restoring the session there can resurrect
        // HoldShotgun. A graceful exit restores over the incoming item 0.3 seconds later (#4).
        [HarmonyPatch(typeof(PlayerControllerB), "SwitchToItemSlot", new Type[] { typeof(int), typeof(GrabbableObject) })]
        [HarmonyPrefix, HarmonyPriority(Priority.First)]
        internal static void SwitchToItemSlot_Prefix(PlayerControllerB __instance, int slot)
        {
            if (__instance == null || (slot != 50 &&
                (__instance.ItemSlots == null || slot < 0 || slot >= __instance.ItemSlots.Length)))
                return;

            PrepareHandoff(__instance);
        }

        // Drops/despawns clear the same vanilla flags without calling SwitchToItemSlot.
        // Stop before that write too; a DiscardItem postfix can restore HoldShotgun afterward.
        [HarmonyPatch(typeof(PlayerControllerB), "SetSpecialGrabAnimationBool")]
        [HarmonyPrefix, HarmonyPriority(Priority.First)]
        internal static void SetSpecialGrabAnimationBool_Prefix(
            PlayerControllerB __instance, bool setTrue, GrabbableObject currentItem)
        {
            if (!setTrue && __instance != null &&
                (currentItem == __instance.currentlyHeldObjectServer || currentItem == null))
            {
                PrepareHandoff(__instance);
            }
        }

        private static void PrepareHandoff(PlayerControllerB player)
        {
            Trace(player, "before_restore");
            try
            {
                // These methods release only this consumer's sessions. They also handle an
                // outstanding exit when a second inventory switch occurs during its blend.
                try
                {
                    WeaponFirstPersonAnimation.StopForHeldItemStow(player);
                }
                finally
                {
                    WeaponThirdPersonAnimation.StopForHeldItemStow(player);
                }
                Trace(player, "after_restore");
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogError("[ArmorySwitch] presentation handoff failed: " + exception);
            }
        }

        [HarmonyPatch(typeof(PlayerControllerB), "SwitchToItemSlot", new Type[] { typeof(int), typeof(GrabbableObject) })]
        [HarmonyPostfix, HarmonyPriority(Priority.Last)]
        private static void SwitchToItemSlot_Postfix(PlayerControllerB __instance)
        {
            Trace(__instance, "after_equip");
        }

        private static void Trace(PlayerControllerB player, string phase)
        {
            if (Plugin.WeaponSwitchDebugLogging?.Value != true || player == null)
                return;
            try
            {
                TraceAnimator(player, phase);
            }
            catch (Exception exception)
            {
                // Optional diagnostics must never prevent an inventory handoff.
                Plugin.Log?.LogWarning("[ArmorySwitch] trace failed: " + exception.Message);
            }
        }

        private static void TraceAnimator(PlayerControllerB player, string phase)
        {
            Animator animator = player.playerBodyAnimator;
            string flags = string.Empty;
            if (animator != null)
            {
                string grab = player.currentlyHeldObjectServer?.itemProperties?.grabAnim;
                foreach (AnimatorControllerParameter parameter in animator.parameters)
                {
                    if (parameter.type == AnimatorControllerParameterType.Bool &&
                        (parameter.name == "Grab" || parameter.name == "GrabValidated" ||
                         parameter.name == "cancelHolding" || parameter.name == "HoldShotgun" ||
                         parameter.name == grab))
                        flags += $" {parameter.name}={animator.GetBool(parameter.nameHash)}";
                }
            }
            Plugin.Log?.LogMessage($"[ArmorySwitch] frame={Time.frameCount} phase={phase} " +
                $"player={player.actualClientId} slot={player.currentItemSlot} " +
                $"item='{player.currentlyHeldObjectServer?.itemProperties?.itemName}' " +
                $"controller='{animator?.runtimeAnimatorController?.name}'{flags}");
        }
    }
}
