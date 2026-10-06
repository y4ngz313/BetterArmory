using System;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Repair the holder from replicated inventory, never from a firing request. Vanilla's accepted
    /// grab calls SwitchToItemSlot on every peer; playerHeldBy is a plain field, so repairing it on
    /// the host alone does not repair the client's IsLocalHolder check (#390).
    /// </summary>
    internal static class WeaponHolderReconciliation
    {
        private static float _nextRepairLog;
        private static float _nextRejectionLog;
        private static float _nextFailureLog;

        internal static GrabbableObject SelectedItem(PlayerControllerB player)
        {
            if (player == null)
                return null;
            int slot = player.currentItemSlot;
            if (slot == 50)
                return player.ItemOnlySlot;
            return player.ItemSlots != null && slot >= 0 && slot < player.ItemSlots.Length
                ? player.ItemSlots[slot] : null;
        }

        internal static bool IsArmoryWeapon(GrabbableObject item)
        {
            return item != null && (item is Y4NGZWeaponBase || item.GetComponent<Y4NGZWeaponItem>() != null);
        }

        /// <param name="equipping">Only true at the end of vanilla SwitchToItemSlot. The accepted
        /// pickup sets isHeld immediately AFTER that method returns, so the periodic repair must
        /// use stricter held flags than the transition hook.</param>
        internal static void Reconcile(PlayerControllerB player, bool equipping = false)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening || player == null || !player.IsSpawned ||
                player.isPlayerDead || !player.isPlayerControlled || !player.isHoldingObject)
                return;

            GrabbableObject item = SelectedItem(player);
            if (item == null || player.currentlyHeldObjectServer != item || !item.IsSpawned ||
                (!equipping && (!item.isHeld || item.isPocketed)))
                return;

            NetworkObject networkObject = item.NetworkObject;
            if (networkObject == null)
                return;
            ulong clientId = player.actualClientId;
            bool holderMismatch = item.playerHeldBy != player;
            bool ownerMismatch = networkObject.OwnerClientId != clientId;
            if (!holderMismatch && !ownerMismatch)
                return;
            if (!IsArmoryWeapon(item))
                return;

            // A delayed slot update from the old holder must not steal an item back. On clients,
            // wait for the server's ownership message. On the server, only recover a stale owner
            // when that owner no longer carries the item (including pocketed inventory).
            if (ownerMismatch)
            {
                if (!manager.IsServer || !manager.ConnectedClients.ContainsKey(clientId) ||
                    OwnerStillCarries(item, networkObject.OwnerClientId))
                    return;
            }

            PlayerControllerB previousHolder = item.playerHeldBy;
            ulong previousOwner = networkObject.OwnerClientId;
            if (ownerMismatch)
                networkObject.ChangeOwnership(clientId);
            item.playerHeldBy = player;

            if (Time.unscaledTime >= _nextRepairLog)
            {
                _nextRepairLog = Time.unscaledTime + 2f;
                Plugin.Log?.LogMessage($"[ArmoryOwnership] repaired {(manager.IsServer ? "server" : "client")} " +
                    $"weapon={item.NetworkObjectId} holder={ClientId(previousHolder)}->{clientId} " +
                    $"owner={previousOwner}->{networkObject.OwnerClientId} slot={player.currentItemSlot} " +
                    $"source={(equipping ? "equip" : "update")}");
            }
        }

        private static bool OwnerStillCarries(GrabbableObject item, ulong ownerId)
        {
            PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
            // Without the roster we cannot establish that the old owner has released the item.
            if (players == null)
                return true;
            foreach (PlayerControllerB player in players)
            {
                if (player == null || player.actualClientId != ownerId || player.isPlayerDead ||
                    !player.isPlayerControlled)
                    continue;
                if (player.ItemOnlySlot == item)
                    return true;
                if (player.ItemSlots != null)
                {
                    foreach (GrabbableObject carried in player.ItemSlots)
                        if (carried == item)
                            return true;
                }
            }
            return false;
        }

        internal static void ClearDroppedHolder(GrabbableObject item)
        {
            if (IsArmoryWeapon(item) && !item.isHeld && !item.isPocketed)
                item.playerHeldBy = null;
        }

        internal static void LogRejectedUse(GrabbableObject item, ulong senderId, string reason)
        {
            if (Time.unscaledTime < _nextRejectionLog)
                return;
            _nextRejectionLog = Time.unscaledTime + 2f;
            PlayerControllerB holder = item != null ? item.playerHeldBy : null;
            Plugin.Log?.LogMessage($"[ArmoryOwnership] rejected fire reason={reason} sender={senderId} " +
                $"weapon={(item != null && item.IsSpawned ? item.NetworkObjectId.ToString() : "none")} " +
                $"owner={(item != null && item.NetworkObject != null ? item.NetworkObject.OwnerClientId.ToString() : "none")} " +
                $"holder={ClientId(holder)} slot={(holder != null ? holder.playerClientId.ToString() : "none")} " +
                $"held={item?.isHeld} pocketed={item?.isPocketed} dead={holder?.isPlayerDead} " +
                $"selected={(holder != null && SelectedItem(holder) == item)} " +
                $"current={(holder != null && holder.currentlyHeldObjectServer == item)}");
        }

        private static string ClientId(PlayerControllerB player) =>
            player != null ? player.actualClientId.ToString() : "none";

        internal static void LogRepairFailure(Exception exception)
        {
            if (Time.unscaledTime < _nextFailureLog)
                return;
            _nextFailureLog = Time.unscaledTime + 5f;
            Plugin.Log?.LogWarning("[ArmoryOwnership] holder repair failed: " + exception.Message);
        }

        internal static void Reset()
        {
            _nextRepairLog = 0f;
            _nextRejectionLog = 0f;
            _nextFailureLog = 0f;
        }
    }
}
