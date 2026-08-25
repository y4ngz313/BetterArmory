using System;
using System.Collections;
using System.Collections.Generic;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons.Patches
{
    /// <summary>Moon distribution and owner-local consume-on-grab behavior for ammo pickups.</summary>
    [HarmonyPatch]
    internal static class AmmoPickupPatches
    {
        /// <summary>
        /// The verified owner grab path plays item.grabSFX before calling GrabItemOnClient. Consuming
        /// here therefore preserves vanilla audio on the picker and all remote clients, while still
        /// using the vanilla slot-destroy RPC after one frame.
        /// </summary>
        [HarmonyPatch(typeof(GrabbableObject), nameof(GrabbableObject.GrabItemOnClient))]
        [HarmonyPostfix]
        private static void GrabItemOnClient_Postfix(GrabbableObject __instance)
        {
            try
            {
                if (__instance == null || !__instance.IsOwner)
                    return;

                AmmoPickupItem pickup = __instance.GetComponent<AmmoPickupItem>();
                if (pickup == null || pickup.ConsumptionStarted)
                    return;

                PlayerControllerB player = __instance.playerHeldBy ?? StartOfRound.Instance?.localPlayerController;
                if (player == null || !player.IsOwner)
                    return;

                pickup.ConsumptionStarted = true;
                player.StartCoroutine(ConsumeAfterGrab(player, __instance, pickup));
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Consume-on-grab hook failed; pickup remains ordinary scrap: {e}");
            }
        }

        private static IEnumerator ConsumeAfterGrab(
            PlayerControllerB player,
            GrabbableObject grabbable,
            AmmoPickupItem pickup)
        {
            yield return null;

            bool reserveAdded = false;
            try
            {
                if (player == null || grabbable == null || pickup == null || !player.IsOwner)
                {
                    if (pickup != null)
                        pickup.ConsumptionStarted = false;
                    yield break;
                }

                int slot = FindHeldSlot(player, grabbable);
                if (slot < 0)
                {
                    pickup.ConsumptionStarted = false;
                    Plugin.Log?.LogWarning("[Y4NGZAmmo] Grab completed without a normal hotbar slot; pickup remains ordinary scrap.");
                    yield break;
                }

                AmmoPickupConfig config = pickup.Config;
                int rounds = config?.RoundsGranted ?? 0;
                if (config == null || rounds <= 0)
                {
                    pickup.ConsumptionStarted = false;
                    Plugin.Log?.LogWarning("[Y4NGZAmmo] Pickup has no positive rounds grant; it remains ordinary scrap.");
                    yield break;
                }

                rounds = Mathf.Max(rounds, Mathf.RoundToInt(rounds * BetterArmory.UpgradesBridge.GetAmmoMultiplier()));
                if (!AmmoReserve.TryAdd(config.AmmoType, rounds, out int added))
                {
                    pickup.ConsumptionStarted = false;
                    if (config.AmmoType == WeaponAmmoType.Grenades)
                    {
                        int cap = AmmoReserve.MaximumFor(WeaponAmmoType.Grenades);
                        HUDManager.Instance?.DisplayTip(
                            "GRENADE INVENTORY",
                            $"Full ({cap}/{cap}).",
                            isWarning: true);

                        // This pickup is ammunition, not an equippable hotbar item. Return it to the
                        // world through the normal discard path when the grenade reserve is full.
                        player.DiscardHeldObject();
                    }
                    yield break;
                }
                reserveAdded = true;

                player.DestroyItemInSlotAndSync(slot);
                Plugin.Log?.LogInfo($"[Y4NGZAmmo] Collected {config.DisplayName}: +{added} {config.AmmoType}.");
            }
            catch (Exception e)
            {
                if (!reserveAdded && pickup != null)
                    pickup.ConsumptionStarted = false;
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Pickup consumption failed safely; item remains scrap where possible: {e}");
            }
        }

        private static int FindHeldSlot(PlayerControllerB player, GrabbableObject grabbable)
        {
            try
            {
                if (player?.ItemSlots == null || grabbable == null)
                    return -1;

                for (int i = 0; i < player.ItemSlots.Length; i++)
                {
                    if (player.ItemSlots[i] == grabbable)
                        return i;
                }

                // Ammo items disallow the utility slot. If another mod forces one into it, leave it
                // as scrap rather than exercising vanilla's unsafe HUD index path for slot 50.
                if (player.ItemOnlySlot == grabbable)
                    Plugin.Log?.LogWarning("[Y4NGZAmmo] Ammo pickup entered utility slot 50 unexpectedly; not consuming it.");
                return -1;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Held-slot lookup failed: {e.Message}");
                return -1;
            }
        }

        // InjectScrapPools was removed here on 2026-08-21 (#269). It walked StartOfRound.levels and
        // added one SpawnableItemWithRarity per ammo pickup per moon at the configured rarity.
        //
        // It could not survive the DawnLib scrap route the shop work brought in: once an item
        // declares scrap info through DefineScrap, DawnLib guarantees an entry on every moon and
        // REWRITES its rarity from the weight table on every SpawnScrapInLevel and SetPlanetsWeather.
        // Keeping both would not have double-spawned anything - DawnLib matches on the item, so it
        // would have found this pass's entry - it would have silently discarded the number this pass
        // wrote, which is the worse failure: a config knob that visibly does nothing.
        //
        // The distribution itself is unchanged. Same field, same per-family default rarities
        // (18/18/18/18/12), and rarity 0 still means "not in the pool" - DawnLib pulls a zero-weight
        // entry out of spawnableScrap for the duration of the spawn pass.
    }
}
