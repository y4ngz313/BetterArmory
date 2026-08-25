using System;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons.Patches
{
    /// <summary>
    /// Routes our weapons' reloads through the persistent <see cref="AmmoReserve"/> instead of the
    /// vanilla hotbar GunAmmo item. Stock shotguns retain hotbar-ammo priority and fall back to the
    /// shared ShotgunShells reserve. No new networking: each owner consumes their own reserve; the
    /// vanilla shotgun RPCs still sync magazine + animation.
    /// </summary>
    [HarmonyPatch]
    internal static class AmmoReloadPatches
    {
        /// <summary>
        /// Replace the "is there ammo to reload?" check. For our weapons, success = the reserve has
        /// rounds (consumed here); we set the ammo slot to a -1 sentinel so the reload coroutine's
        /// <c>DestroyItemInSlotAndSync</c> no-ops (guarded below) — it must never touch the hotbar.
        /// Weapons with <see cref="WeaponConfig.ReloadFillsMagazine"/> (the grenade launcher, which
        /// breaks open and refills every tube) draw as many rounds as reserve + magazine space
        /// allow in one action; others draw one. The revolver used to be the example here and is
        /// no longer served by this file at all — it migrated to the native base on 2026-08-17
        /// (#117), where the same flag is read by <c>Y4NGZWeaponBase.BeginReload</c>. Only the
        /// flame thrower and the grenade launcher still reach these patches.
        /// The vanilla reload coroutine hard-clamps the +1 to 2,
        /// so the real post-reload count is parked on the weapon and applied when the reload finishes
        /// (see <see cref="ReloadGunEffectsServerRpc_Postfix"/>).
        /// </summary>
        [HarmonyPatch(typeof(ShotgunItem), "ReloadedGun")]
        [HarmonyPrefix]
        private static bool ReloadedGun_Prefix(ShotgunItem __instance, ref bool __result)
        {
            try
            {
                Y4NGZWeaponItem weapon = __instance.GetComponent<Y4NGZWeaponItem>();
                if (weapon == null)
                    return true; // vanilla shotgun: run original (hotbar GunAmmo)

                if (weapon.Config != null && weapon.Config.FireMode == WeaponFireMode.ContinuousStream)
                {
                    __result = __instance.GetComponent<FlamethrowerStreamDriver>()?.TryBeginReload() == true;
                    return false;
                }

                if (!__instance.IsOwner)
                {
                    __result = false;
                    return false;
                }

                WeaponConfig config = weapon.Config;
                WeaponAmmoType ammo = config != null ? config.AmmoType : WeaponAmmoType.ShotgunShells;
                int magazineSize = config != null ? config.MagazineSize : 2;
                int space = magazineSize - __instance.shellsLoaded;
                if (space <= 0)
                {
                    __result = false;
                    return false;
                }

                int want = config != null && config.ReloadFillsMagazine ? space : 1;
                int take = 0;
                while (take < want && AmmoReserve.TryConsume(ammo, 1))
                    take++;

                if (take > 0)
                {
                    Traverse.Create(__instance).Field("ammoSlotToUse").SetValue(-1);
                    weapon.PendingShellsAfterReload = __instance.shellsLoaded + take;
                    __result = true;
                    WeaponFirstPersonAnimation.OnWeaponReloadStarted(weapon, __instance.playerHeldBy);
                    GrenadeLauncherPatches.OnReloadStarted(__instance);
                    Plugin.Log?.LogInfo($"[Y4NGZWeapons] Reload drew {take} {ammo} from reserve (now {AmmoReserve.Get(ammo)}); magazine will hold {weapon.PendingShellsAfterReload}/{magazineSize}.");
                }
                else
                {
                    __result = false;
                }

                return false; // skip original — never search/consume hotbar GunAmmo
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"[Y4NGZWeapons] ReloadedGun prefix threw: {e}");
                return true;
            }
        }

        /// <summary>
        /// Vanilla GunAmmo keeps priority because this only runs after ReloadedGun reports failure.
        /// A stock shotgun may then draw one shared ShotgunShells reserve round and use the existing
        /// -1 destroy sentinel while its vanilla reload coroutine handles animation and magazine sync.
        /// </summary>
        [HarmonyPatch(typeof(ShotgunItem), "ReloadedGun")]
        [HarmonyPostfix]
        private static void ReloadedGun_Postfix(ShotgunItem __instance, ref bool __result)
        {
            try
            {
                // Config-gated since #269 ("Ammo: Shotgun Shells / Vanilla Shotgun Shares Shell
                // Reserve", default true = the shipped behaviour). Checked first so a lobby that
                // turns it off never touches the reserve on a vanilla gun.
                if (!ArmoryContentConfig.VanillaShotgunSharesShellReserve)
                    return;

                if (__instance == null
                    || __instance.GetComponent<Y4NGZWeaponItem>() != null
                    || __result
                    || !__instance.IsOwner
                    || __instance.shellsLoaded >= 2)
                    return;

                if (AmmoReserve.Get(WeaponAmmoType.ShotgunShells) <= 0)
                    return;

                Traverse.Create(__instance).Field("ammoSlotToUse").SetValue(-1);
                if (!AmmoReserve.TryConsume(WeaponAmmoType.ShotgunShells, 1))
                    return;

                __result = true;
                Plugin.Log?.LogInfo(
                    $"[Y4NGZWeapons] Vanilla shotgun reload drew 1 ShotgunShells reserve round " +
                    $"(remaining {AmmoReserve.Get(WeaponAmmoType.ShotgunShells)}).");
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] Vanilla shotgun reserve fallback failed safely: {e}");
            }
        }

        /// <summary>
        /// The vanilla reload branch gates on <c>shellsLoaded &lt; 2</c>. For our weapons, replicate
        /// it with the config magazine size (right interact = reload; left = safety stays vanilla).
        /// </summary>
        [HarmonyPatch(typeof(ShotgunItem), nameof(ShotgunItem.ItemInteractLeftRight))]
        [HarmonyPrefix]
        private static bool ItemInteractLeftRight_Prefix(ShotgunItem __instance, bool right)
        {
            try
            {
                Y4NGZWeaponItem weapon = __instance.GetComponent<Y4NGZWeaponItem>();
                if (weapon == null || !right || __instance.playerHeldBy == null)
                    return true; // vanilla item, safety toggle, or not held — run original

                // Reload lives on its own key now (default [R]) — see WeaponReloadInput. Swallow the
                // owner's right-interact edge instead of reloading on it; remote clients still run
                // the replicated call so their reload visuals stay in step.
                if (__instance.IsOwner && !WeaponReloadInput.AcceptRightInteractReload)
                    return false;

                if (weapon.Config != null && weapon.Config.FireMode == WeaponFireMode.ContinuousStream)
                {
                    __instance.GetComponent<FlamethrowerStreamDriver>()?.TryBeginReload();
                    return false;
                }

                int magazineSize = weapon.Config != null ? weapon.Config.MagazineSize : 2;
                if (!__instance.isReloading && __instance.shellsLoaded < magazineSize)
                    Traverse.Create(__instance).Method("StartReloadGun").GetValue();

                return false; // reload branch fully handled with our capacity
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"[Y4NGZWeapons] ItemInteractLeftRight prefix threw: {e}");
                return true;
            }
        }

        /// <summary>Vanilla ShootGun does <c>shellsLoaded = Clamp(shellsLoaded - 1, 0, 2)</c>, which
        /// would collapse a 5-round magazine to 2 on the first shot. Re-apply a plain decrement.</summary>
        [HarmonyPatch(typeof(ShotgunItem), nameof(ShotgunItem.ShootGun))]
        [HarmonyPrefix]
        private static bool ShootGun_Prefix(
            ShotgunItem __instance,
            Vector3 shotgunPosition,
            Vector3 shotgunForward,
            out int __state)
        {
            __state = __instance.shellsLoaded;
            try
            {
                Y4NGZWeaponItem weapon = __instance.GetComponent<Y4NGZWeaponItem>();
                if (weapon?.Config?.FireMode != WeaponFireMode.LobbedProjectile)
                    return true;

                GrenadeLauncherPatches.FireLocal(__instance, shotgunPosition, shotgunForward);
                return false;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"[GrenadeLauncher] custom fire prefix threw; suppressing vanilla hitscan: {e}");
                return false;
            }
        }

        [HarmonyPatch(typeof(ShotgunItem), nameof(ShotgunItem.ShootGun))]
        [HarmonyPostfix]
        private static void ShootGun_Postfix(ShotgunItem __instance, int __state)
        {
            try
            {
                Y4NGZWeaponItem weapon = __instance.GetComponent<Y4NGZWeaponItem>();
                if (weapon == null || weapon.Config?.FireMode == WeaponFireMode.ContinuousStream)
                    return;

                __instance.shellsLoaded = Math.Max(0, __state - 1);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"[Y4NGZWeapons] ShootGun magazine postfix threw: {e}");
            }
        }

        /// <summary>
        /// The reload coroutine ends with <c>shellsLoaded = Clamp(shellsLoaded + 1, 0, 2)</c> then
        /// <c>ReloadGunEffectsServerRpc(start: false)</c>. Postfix that call on the owner to land on
        /// the true count computed at reload start (multi-round revolver fills, magazines &gt; 2).
        /// </summary>
        [HarmonyPatch(typeof(ShotgunItem), nameof(ShotgunItem.ReloadGunEffectsServerRpc))]
        [HarmonyPostfix]
        private static void ReloadGunEffectsServerRpc_Postfix(ShotgunItem __instance, bool start)
        {
            try
            {
                if (start)
                    return;

                Y4NGZWeaponItem weapon = __instance.GetComponent<Y4NGZWeaponItem>();
                if (weapon == null || !__instance.IsOwner || weapon.PendingShellsAfterReload < 0)
                    return;

                __instance.shellsLoaded = weapon.PendingShellsAfterReload;
                weapon.PendingShellsAfterReload = -1;
                Plugin.Log?.LogInfo($"[Y4NGZWeapons] Reload finished: magazine at {__instance.shellsLoaded}.");
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"[Y4NGZWeapons] Reload-finish postfix threw: {e}");
            }
        }

        /// <summary>
        /// Our reserve reload sets the slot to -1; skip the destroy for any negative slot. Vanilla
        /// never passes a negative slot legitimately, so this only neutralises our sentinel.
        /// </summary>
        [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.DestroyItemInSlotAndSync))]
        [HarmonyPrefix]
        private static bool DestroyItemInSlotAndSync_Prefix(int __0)
        {
            return __0 >= 0; // false → skip original
        }
    }
}
