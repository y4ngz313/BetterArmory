using System;
using HarmonyLib;

namespace Y4NGZUpgrades.Weapons.Patches
{
    /// <summary>Routes the Flamethrower's controls away from every vanilla shotgun behavior.</summary>
    [HarmonyPatch]
    internal static class FlamethrowerPatches
    {
        [HarmonyPatch(typeof(ShotgunItem), nameof(ShotgunItem.ItemActivate))]
        [HarmonyPrefix]
        private static bool ItemActivate_Prefix(ShotgunItem __instance, bool used, bool buttonDown)
        {
            try
            {
                FlamethrowerStreamDriver driver = __instance.GetComponent<FlamethrowerStreamDriver>();
                if (driver == null)
                    return true;
                driver.SetLocalUse(buttonDown);
                return false;
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogError("[Flamethrower] ItemActivate failed: " + exception);
                return false;
            }
        }

        [HarmonyPatch(typeof(ShotgunItem), nameof(ShotgunItem.ItemInteractLeftRight))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static bool ItemInteractLeftRight_Prefix(ShotgunItem __instance, bool right)
        {
            FlamethrowerStreamDriver driver = __instance.GetComponent<FlamethrowerStreamDriver>();
            if (driver == null)
                return true;
            // Refuelling moved to the dedicated reload key (default [R]) with every other weapon —
            // see WeaponReloadInput. Owner-side only, so replicated edges still reach the driver.
            if (right && (!__instance.IsOwner || WeaponReloadInput.AcceptRightInteractReload))
                driver.TryBeginReload();
            return false;
        }

        [HarmonyPatch(typeof(ShotgunItem), nameof(ShotgunItem.ShootGun))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static bool ShootGun_Prefix(ShotgunItem __instance)
        {
            return __instance.GetComponent<FlamethrowerStreamDriver>() == null;
        }

        [HarmonyPatch(typeof(ShotgunItem), nameof(ShotgunItem.SetControlTipsForItem))]
        [HarmonyPrefix]
        private static bool SetControlTipsForItem_Prefix(ShotgunItem __instance)
        {
            if (__instance.GetComponent<FlamethrowerStreamDriver>() == null)
                return true;
            if (HUDManager.Instance != null && __instance.itemProperties != null)
                HUDManager.Instance.ChangeControlTipMultiple(
                    KeyLabels.ResolveTips(__instance.itemProperties.toolTips), true, __instance.itemProperties);
            return false;
        }

        [HarmonyPatch(typeof(ShotgunItem), nameof(ShotgunItem.SetSafetyControlTip))]
        [HarmonyPrefix]
        private static bool SetSafetyControlTip_Prefix(ShotgunItem __instance)
        {
            return __instance.GetComponent<FlamethrowerStreamDriver>() == null;
        }

        [HarmonyPatch(typeof(ShotgunItem), nameof(ShotgunItem.PocketItem))]
        [HarmonyPrefix]
        private static void PocketItem_Prefix(ShotgunItem __instance)
        {
            __instance.GetComponent<FlamethrowerStreamDriver>()?.ForceLocalStop();
        }

        [HarmonyPatch(typeof(ShotgunItem), nameof(ShotgunItem.DiscardItem))]
        [HarmonyPrefix]
        private static void DiscardItem_Prefix(ShotgunItem __instance)
        {
            __instance.GetComponent<FlamethrowerStreamDriver>()?.ForceLocalStop();
        }
    }
}
