using System;
using GameNetcodeStuff;
using HarmonyLib;

namespace Y4NGZUpgrades.Weapons.Patches
{
    /// Routes our weapons' reloads through <see cref="AmmoStorage"/> (the persistent reserve, or the
    /// family's ammunition items while <c>[Storage] Mode</c> keeps it in the inventory) instead of
    /// the vanilla hotbar GunAmmo item. Stock shotguns retain hotbar-ammo priority and fall back to
    /// the shared ShotgunShells reserve; with the player's shared shell pool on they reload from that
    /// reserve only (#680). Neither stock path runs while shotgun shells are inventory items
    /// (<see cref="ArmoryContentConfig.VanillaShotgunSharesShellReserve"/>). No new networking:
    /// each owner draws from their own store; the vanilla shotgun RPCs still sync magazine +
    /// animation.
    /// </summary>
    [HarmonyPatch]
    internal static class AmmoReloadPatches
    {
        /// <summary>
        /// Replace the "is there ammo to reload?" check. For our weapons, success = the store has
        /// rounds (consumed here); we set the ammo slot to a -1 sentinel so the reload coroutine's
        /// <c>DestroyItemInSlotAndSync</c> no-ops (guarded below) — it must never touch the hotbar.
        /// Weapons with <see cref="WeaponConfig.ReloadFillsMagazine"/> draw as many rounds as
        /// store + magazine space allow in one action; others draw one. Of the shipped weapons
        /// only the flamethrower reaches these patches, and it reloads through its stream driver.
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
                {
                    // Stock shotgun (#680). With this player's shared shell pool off, or on a gun that
                    // does not take vanilla shells, the original runs its hotbar search
                    // (ShotgunItem.cs:538-572).
                    switch (VanillaShellRules.DecideReload(
                        VanillaShotgunShells.SharedPool, VanillaShotgunShells.AmmoMatches(__instance),
                        __instance.IsOwner, __instance.shellsLoaded, AmmoStorage.Get(WeaponAmmoType.ShotgunShells)))
                    {
                        case VanillaShellReload.LoadFromReserve:
                            // Spent at the coroutine's destroy step (ShotgunItem.cs:519), see
                            // DestroyItemInSlotAndSync_Prefix, so an interrupted reload spends nothing.
                            Traverse.Create(__instance).Field("ammoSlotToUse").SetValue(VanillaShellRules.ReserveShellSlot);
                            __result = true;
                            return false;
                        case VanillaShellReload.Dry:
                            __result = false; // vanilla plays noAmmoSFX (ShotgunItem.cs:420-423)
                            return false;
                        case VanillaShellReload.RemoteSkip:
                            // A peer replaying the owner's interact: the owner's coroutine and RPCs
                            // carry the reload (ShotgunItem.cs:411-418), and no remote dry click.
                            __result = true;
                            return false;
                        default:
                            return true; // run original (hotbar GunAmmo)
                    }
                }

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
                while (take < want && AmmoStorage.TryConsume(ammo, 1))
                    take++;

                if (take > 0)
                {
                    Traverse.Create(__instance).Field("ammoSlotToUse").SetValue(-1);
                    weapon.PendingShellsAfterReload = __instance.shellsLoaded + take;
                    __result = true;
                    WeaponFirstPersonAnimation.OnWeaponReloadStarted(weapon, __instance.playerHeldBy);
                    Plugin.Log?.LogInfo($"[Y4NGZWeapons] Reload drew {take} {ammo} (now {AmmoStorage.Get(ammo)}); magazine will hold {weapon.PendingShellsAfterReload}/{magazineSize}.");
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
        /// Pool-off only: with the shared shell pool on, the prefix decides the stock gun (#680).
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

                // With this player's shared shell pool on, the prefix already decided this stock gun
                // from the reserve alone (#680); the hotbar-first fallback is the pool-off behaviour.
                if (VanillaShotgunShells.SharedPool && VanillaShotgunShells.AmmoMatches(__instance))
                    return;

                if (AmmoStorage.Get(WeaponAmmoType.ShotgunShells) <= 0)
                    return;

                Traverse.Create(__instance).Field("ammoSlotToUse").SetValue(-1);
                if (!AmmoStorage.TryConsume(WeaponAmmoType.ShotgunShells, 1))
                    return;

                __result = true;
                Plugin.Log?.LogInfo(
                    $"[Y4NGZWeapons] Vanilla shotgun reload drew 1 ShotgunShells reserve round " +
                    $"(remaining {AmmoStorage.Get(WeaponAmmoType.ShotgunShells)}).");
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
        private static void ShootGun_Prefix(ShotgunItem __instance, out int __state)
        {
            __state = __instance.shellsLoaded;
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
        /// never passes a negative slot legitimately, so this only neutralises our sentinels. The
        /// stock shotgun's shared-pool sentinel (<see cref="VanillaShellRules.ReserveShellSlot"/>)
        /// spends its reserve round here, where vanilla would destroy the hotbar shell
        /// (ShotgunItem.cs:519), so a reload stopped by a pocket or drop (ShotgunItem.cs:575-606)
        /// spends nothing (#680).
        /// </summary>
        [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.DestroyItemInSlotAndSync))]
        [HarmonyPrefix]
        private static bool DestroyItemInSlotAndSync_Prefix(PlayerControllerB __instance, int __0)
        {
            if (__0 == VanillaShellRules.ReserveShellSlot)
            {
                try
                {
                    if (__instance.IsOwner && !AmmoStorage.TryConsume(WeaponAmmoType.ShotgunShells, 1))
                    {
                        Plugin.Log?.LogWarning(
                            "[Y4NGZWeapons] Vanilla shotgun reload reached its shell step with an empty " +
                            "ShotgunShells reserve; the shell loads without spending a round.");
                    }
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning($"[Y4NGZWeapons] Vanilla shotgun reserve spend failed safely: {e}");
                }
                return false;
            }
            return __0 >= 0; // false → skip original
        }
    }
}
