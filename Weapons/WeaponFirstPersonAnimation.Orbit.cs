using System;
using GameNetcodeStuff;
using HarmonyLib;
using Y4NGZInteractions.InteractionAnimationApi;

namespace Y4NGZUpgrades.Weapons
{
    public static partial class WeaponFirstPersonAnimation
    {
        // F9 and Pilot can switch views after PlayerControllerB.Update. DebugTools
        // moves gameplayCamera in a LateUpdate postfix. End our own session before
        // that move can be mistaken for a broken first-person animation.
        [HarmonyPatch(typeof(PlayerControllerB), "LateUpdate")]
        [HarmonyPrefix]
        private static void BeforeOrbitCamera(PlayerControllerB __instance)
        {
            if (!_activeHandle.IsValid)
                return;

            try
            {
                if (ArmVisibilityOwner.IsDebugThirdPersonActive() && IsLocalPlayer(__instance))
                    YieldToOrbitCamera(__instance);
            }
            catch (Exception error)
            {
                Plugin.Log?.LogWarning("[Y4NGZWeapons.FP] Orbit handoff failed: " + error.Message);
            }
        }

        private static void YieldToOrbitCamera(PlayerControllerB player)
        {
            if (!_activeHandle.IsValid)
                return;

            // A full-body action can start in the same frame as the toggle.
            // Suppress the world model even if third person hasn't ticked yet.
            if (ForeignBodyOwnership.TryGetOwner(player, out string reason))
            {
                ForeignBodyOwnership.YieldNow(player, reason, "orbit");
                return;
            }

            var item = player.currentlyHeldObjectServer;
            if (IsAlive(_activeWeapon) && _activeWeapon.FpGrabbable == item &&
                ForeignBodyOwnership.IsCurrentItem(player, item))
                WeaponThirdPersonAnimation.OnWorldEquip(player, item);
            StopInteractionImmediate(InteractionAnimationStopReason.Interrupted);
        }
    }
}
