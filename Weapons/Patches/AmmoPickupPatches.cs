using System;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons.Patches
{
    /// <summary>
    /// E on an ammo pickup collects it into the reserve through <see cref="AmmoPickupNet"/> (#472).
    /// The box never enters a hotbar slot: vanilla's grab refused it outright while a two-handed
    /// weapon was held, and with a one-handed weapon it pocketed the weapon and left the player on
    /// the box's emptied slot once the old consume-after-grab destroyed it.
    /// </summary>
    [HarmonyPatch]
    internal static class AmmoPickupPatches
    {
        private const string InventoryFullTip = "Inventory full!";
        private const string ReserveFullTip = "Reserve full";

        // Vanilla BeginGrabObject's literals: the room-collider mask for the line-of-sight test,
        // the layer it never grabs from, and the sinking depth past which a grab is refused.
        private const int RoomMask = 1073741824;
        private const int UngrabbableLayer = 8;
        private const float MaxSinkingValue = 0.73f;

        private const float ReserveFullTipCooldownSeconds = 1.5f;

        private static float _lastReserveFullTipAt = float.NegativeInfinity;
        private static bool _hoverFailureLogged;

        /// <summary>
        /// Replaces vanilla's grab when the crosshair is on an ammo pickup, whatever the player holds.
        /// Priority.Low puts this after NativeFistsPatch and FieldOperationsTabletPatch. HarmonyX runs
        /// every prefix even after one has returned false, and <paramref name="__runOriginal"/>
        /// carries the verdict of those that ran first, so a punch in progress or an open tablet
        /// still blocks the collect, and a fist pose is interrupted first as it is for any grab.
        /// <c>twoHanded</c> is read and written by other prefixes here and is never touched by this
        /// one.
        /// </summary>
        [HarmonyPatch(typeof(PlayerControllerB), "BeginGrabObject")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        private static bool BeginGrabObject_Prefix(PlayerControllerB __instance, bool __runOriginal)
        {
            if (!__runOriginal)
                return false;

            AmmoPickupItem pickup;
            GrabbableObject grabbable;
            bool collectable;
            try
            {
                if (!IsLocalPlayer(__instance))
                    return true;
                pickup = FindAmmoTarget(__instance, out grabbable, out collectable);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Ammo target lookup failed; vanilla grab runs: {e.Message}");
                return true;
            }

            if (pickup == null)
                return true;

            try
            {
                AmmoPickupConfig config = pickup.Config;
                // A pickup configured to grant nothing is ordinary scrap and keeps the vanilla grab.
                if (config.RoundsGranted <= 0)
                    return true;

                if (!collectable)
                    return false;

                if (AmmoReserve.RoomFor(config.AmmoType) <= 0)
                {
                    ShowReserveFullTip(config.AmmoType);
                    return false;
                }

                AmmoPickupNet.RequestCollect(grabbable);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Ammo collect failed safely; the pickup stays in the world: {e}");
            }
            return false;
        }

        /// <summary>
        /// Vanilla labels an ammo pickup with its custom tooltip, or "Inventory full!" when the
        /// hotbar is full. Neither slot state matters now, so the label says whether E will collect.
        /// The two-string test keeps the raycast off every frame that is not an item hover.
        /// </summary>
        [HarmonyPatch(typeof(PlayerControllerB), "SetHoverTipAndCurrentInteractTrigger")]
        [HarmonyPostfix]
        private static void SetHoverTipAndCurrentInteractTrigger_Postfix(PlayerControllerB __instance)
        {
            try
            {
                if (__instance == null || __instance.cursorTip == null)
                    return;

                string text = __instance.cursorTip.text;
                if (!string.Equals(text, AmmoPickupItem.CollectTooltip, StringComparison.Ordinal)
                    && !string.Equals(text, InventoryFullTip, StringComparison.Ordinal))
                {
                    return;
                }

                if (!IsLocalPlayer(__instance))
                    return;

                AmmoPickupItem pickup = FindAmmoTarget(__instance, out _, out bool collectable);
                if (pickup == null || !collectable)
                    return;

                AmmoPickupConfig config = pickup.Config;
                if (config.RoundsGranted <= 0)
                    return;

                __instance.cursorTip.text = AmmoReserve.RoomFor(config.AmmoType) > 0
                    ? AmmoPickupItem.CollectTooltip
                    : ReserveFullTip;
            }
            catch (Exception e)
            {
                if (!_hoverFailureLogged)
                {
                    _hoverFailureLogged = true;
                    Plugin.Log?.LogWarning($"[Y4NGZAmmo] Ammo hover tip failed; vanilla tip kept: {e.Message}");
                }
            }
        }

        /// <summary>Handlers bind on every machine as its player connects, host included; the same
        /// hook the weapon and flamethrower messages use.</summary>
        [HarmonyPatch(typeof(PlayerControllerB), "ConnectClientToPlayerObject")]
        [HarmonyPostfix]
        private static void ConnectClientToPlayerObject_Postfix()
        {
            AmmoPickupNet.RegisterHandlers();
        }

        [HarmonyPatch(typeof(GameNetworkManager), nameof(GameNetworkManager.Disconnect))]
        [HarmonyPostfix]
        private static void Disconnect_Postfix()
        {
            AmmoPickupNet.Reset();
            _lastReserveFullTipAt = float.NegativeInfinity;
        }

        /// <summary>
        /// The ammo pickup under the crosshair, or null when the crosshair is on anything else and
        /// vanilla should handle the press. <paramref name="collectable"/> is vanilla
        /// BeginGrabObject's own target gate with two deliberate omissions: its
        /// <c>twoHanded</c> refusal and its free-slot test, since the box never takes a slot.
        /// </summary>
        private static AmmoPickupItem FindAmmoTarget(
            PlayerControllerB player, out GrabbableObject grabbable, out bool collectable)
        {
            grabbable = null;
            collectable = false;

            Camera camera = player.gameplayCamera;
            if (camera == null)
                return null;

            Transform eye = camera.transform;
            if (!Physics.Raycast(new Ray(eye.position, eye.forward), out RaycastHit hit,
                    player.grabDistance, player.interactableObjectsMask))
            {
                return null;
            }

            Collider collider = hit.collider;
            if (collider == null || collider.gameObject.layer == UngrabbableLayer || !collider.CompareTag("PhysicsProp"))
                return null;

            GrabbableObject target = collider.transform.gameObject.GetComponent<GrabbableObject>();
            AmmoPickupItem pickup = target != null ? target.GetComponent<AmmoPickupItem>() : null;
            if (pickup == null)
                return null;

            grabbable = target;
            GameNetworkManager network = GameNetworkManager.Instance;
            StartOfRound round = StartOfRound.Instance;
            collectable = player.sinkingValue <= MaxSinkingValue
                && !Physics.Linecast(eye.position, collider.transform.position + player.transform.up * 0.16f,
                    RoomMask, QueryTriggerInteraction.Ignore)
                && ((network != null && network.gameHasStarted)
                    || (target.itemProperties != null && target.itemProperties.canBeGrabbedBeforeGameStart)
                    || (round != null && round.testRoom != null))
                && !player.inSpecialInteractAnimation
                && target.grabbable
                && !target.isHeld
                && !target.isPocketed
                && target.NetworkObject != null
                && target.NetworkObject.IsSpawned;
            return pickup;
        }

        private static void ShowReserveFullTip(WeaponAmmoType type)
        {
            float now = Time.unscaledTime;
            if (now - _lastReserveFullTipAt < ReserveFullTipCooldownSeconds)
                return;
            _lastReserveFullTipAt = now;

            int cap = AmmoReserve.MaximumFor(type);
            HUDManager hud = HUDManager.Instance;
            if (hud != null)
            {
                hud.DisplayTip(
                    ArmoryContentConfig.FamilyName(type).ToUpperInvariant(),
                    $"Reserve full ({cap}/{cap}).",
                    isWarning: true);
            }
        }

        private static bool IsLocalPlayer(PlayerControllerB player)
        {
            GameNetworkManager network = GameNetworkManager.Instance;
            return player != null && network != null && player == network.localPlayerController;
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
