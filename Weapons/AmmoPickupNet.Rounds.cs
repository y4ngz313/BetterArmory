using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The rounds left in ammunition items kept in the inventory (<see cref="AmmoPickupItem.RoundsLeft"/>).
    ///
    /// <b>Spend.</b> The holder takes rounds from its own copy at once and sends
    /// <see cref="SpendMessage"/> (box id, rounds, the count its copy held). The host judges it from
    /// its own view: the box must sit in the sender's own slots, its family must be kept as items
    /// under the host's mode, and nothing may have claimed it. The host takes at most what the box
    /// holds (<see cref="InventoryAmmoRules.AfterSpend"/>) and sends the new count in
    /// <see cref="RoundsMessage"/> to every other peer, and to the holder too when it took less than
    /// asked or the holder's copy differed from its own, so a holder whose copy ran ahead is
    /// corrected and a client cannot raise a count. A refused spend answers the sender alone. The
    /// spend that empties a box (<see cref="InventoryAmmoRules.Empties"/>) removes it the way an
    /// accepted load does: the host clears it from the holder on every peer and despawns it. A host
    /// holder takes the same path without the network hop. A held throwable's charge is taken
    /// only on the host as it accepts the release (<see cref="TrySpendThrowOnHost"/>).
    ///
    /// <b>Late join.</b> A joining client asks once (<see cref="RoundsSnapshotRequestMessage"/>);
    /// the host answers with every partly used box (<see cref="RoundsSnapshotMessage"/>), at most
    /// once per <see cref="SnapshotWire.RequestIntervalSeconds"/> per client. A box nobody touched
    /// holds its family's 'Rounds Per Box' on every peer and is never sent.
    /// </summary>
    internal static partial class AmmoPickupNet
    {
        private const string SpendMessage = "Y4NGZ_Ammo_Spend_v1";
        private const string RoundsMessage = "Y4NGZ_Ammo_Rounds_v1";
        private const string RoundsSnapshotRequestMessage = "Y4NGZ_Ammo_RoundsSnapshotRequest_v1";
        private const string RoundsSnapshotMessage = "Y4NGZ_Ammo_RoundsSnapshot_v1";

        /// <summary>One count on the wire: box NetworkObjectId, rounds left.</summary>
        private const int RoundsRecordBytes = sizeof(ulong) + sizeof(int);

        /// <summary>The most partly used boxes one snapshot carries.</summary>
        private const int MaxSnapshotBoxes = 256;

        private static readonly byte[] RoundsSnapshotBlock =
            new byte[SnapshotWire.BufferBytes(MaxSnapshotBoxes, RoundsRecordBytes)];
        private static readonly List<(ulong Id, int Rounds)> RoundsSnapshotBuffer = new List<(ulong Id, int Rounds)>();
        private static readonly SnapshotRecordEncoder<(ulong Id, int Rounds)> EncodeRoundsRecord = WriteRoundsRecord;
        private static readonly SnapshotRequestGate RoundsSnapshotRequests = new SnapshotRequestGate();

        // -----------------------------------------------------------------------------------------
        // Holder
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// Spends <paramref name="rounds"/> from <paramref name="box"/>, carried by the local player.
        /// A client takes them from its own copy now and tells the host; the host spends them itself.
        /// The caller has checked the box holds that many.
        /// </summary>
        internal static void Spend(GrabbableObject item, AmmoPickupItem box, int rounds)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || item == null || box == null || rounds <= 0)
                return;

            RegisterHandlers();
            int held = box.RoundsLeft;
            if (manager.IsServer)
            {
                SpendOnServer(manager, manager.LocalClientId, LocalPlayer(), item, box, item.NetworkObject, rounds, held);
                return;
            }

            ulong boxId = item.NetworkObjectId;
            box.RoundsLeft = held - rounds;
            var writer = new FastBufferWriter(sizeof(ulong) + sizeof(int) * 2, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(boxId);
                writer.WriteValueSafe(rounds);
                writer.WriteValueSafe(held);
                messaging.SendNamedMessage(SpendMessage, NetworkManager.ServerClientId, writer, MessageDelivery);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Spend of {rounds} from box {boxId} failed to send: {e.Message}");
            }
            finally
            {
                writer.Dispose();
            }
        }

        /// <summary>Called once the local player's handlers are registered: a joining client asks the
        /// host for the boxes already partly used. A no-op on the host.</summary>
        internal static void RequestRoundsSnapshot()
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || manager.IsServer || !manager.IsListening)
                return;

            var writer = new FastBufferWriter(sizeof(byte), Allocator.Temp);
            try
            {
                writer.WriteValueSafe((byte)0);
                messaging.SendNamedMessage(RoundsSnapshotRequestMessage, NetworkManager.ServerClientId, writer, MessageDelivery);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Ammo box count request failed to send: {e.Message}");
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnRoundsMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer || senderClientId != NetworkManager.ServerClientId)
                    return;

                reader.ReadValueSafe(out ulong boxId);
                reader.ReadValueSafe(out int rounds);
                if (ApplyHostRounds(manager, boxId, rounds))
                    AmmoStorage.RaiseChanged();
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Malformed ammo box count from {senderClientId}: {e.Message}");
            }
        }

        private static void OnRoundsSnapshotMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer || senderClientId != NetworkManager.ServerClientId)
                    return;

                reader.ReadValueSafe(out ushort count);
                if (count > MaxSnapshotBoxes || reader.Length - reader.Position != count * RoundsRecordBytes)
                    return;

                bool changed = false;
                for (int i = 0; i < count; i++)
                {
                    reader.ReadValueSafe(out ulong boxId);
                    reader.ReadValueSafe(out int rounds);
                    changed |= ApplyHostRounds(manager, boxId, rounds);
                }
                if (changed)
                    AmmoStorage.RaiseChanged();
                Plugin.Log?.LogInfo($"[Y4NGZAmmo] Host sent the counts of {count} partly used ammo box(es).");
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Malformed ammo box count snapshot from {senderClientId}: {e.Message}");
            }
        }

        /// <summary>A client takes the host's count. False when this peer has no such box.</summary>
        private static bool ApplyHostRounds(NetworkManager manager, ulong boxId, int rounds)
        {
            GrabbableObject item = ResolveSpawnedBox(manager, boxId);
            AmmoPickupItem box = item != null ? item.GetComponent<AmmoPickupItem>() : null;
            if (box == null)
                return false;

            box.RoundsLeft = rounds;
            return true;
        }

        // -----------------------------------------------------------------------------------------
        // Host
        // -----------------------------------------------------------------------------------------

        private static void OnSpendMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || !manager.IsServer)
                    return;

                reader.ReadValueSafe(out ulong boxId);
                reader.ReadValueSafe(out int rounds);
                reader.ReadValueSafe(out int senderHeld);
                HandleSpendOnServer(manager, senderClientId, boxId, rounds, senderHeld);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Malformed spend request from {senderClientId}: {e.Message}");
            }
        }

        private static void HandleSpendOnServer(NetworkManager manager, ulong senderClientId, ulong boxId, int requested, int senderHeld)
        {
            NetworkObject networkObject = null;
            GrabbableObject item = null;
            AmmoPickupItem box = null;
            if (manager.SpawnManager != null
                && manager.SpawnManager.SpawnedObjects.TryGetValue(boxId, out networkObject)
                && networkObject != null
                && networkObject.IsSpawned)
            {
                item = networkObject.GetComponent<GrabbableObject>();
                box = networkObject.GetComponent<AmmoPickupItem>();
            }
            if (item == null || box == null)
            {
                Plugin.Log?.LogInfo($"[Y4NGZAmmo] Refused spend from box {boxId} for client {senderClientId}: the box is gone.");
                return;
            }

            SpendOnServer(manager, senderClientId, FindPlayerByClientId(senderClientId), item, box, networkObject,
                requested, senderHeld);
        }

        /// <summary>
        /// Host, accepting a throw release while throwables are inventory items: takes one charge
        /// from the throwable in the thrower's selected slot, the item the throw left from. False when
        /// that slot holds no item of <paramref name="ammo"/> with a charge the host can take, and the
        /// release must spawn nothing. A matching item without a charge sends the thrower the host's
        /// count; a slot without one sends nothing.
        /// </summary>
        internal static bool TrySpendThrowOnHost(ulong senderClientId, PlayerControllerB thrower, WeaponAmmoType ammo)
        {
            NetworkManager manager = NetworkManager.Singleton;
            GrabbableObject[] slots = thrower != null ? thrower.ItemSlots : null;
            int slot = thrower != null ? thrower.currentItemSlot : -1;
            GrabbableObject item = manager != null && manager.IsServer && slots != null && slot >= 0 && slot < slots.Length
                ? slots[slot]
                : null;
            AmmoPickupItem box = item != null ? item.GetComponent<AmmoPickupItem>() : null;
            if (box == null || box.Config.AmmoType != ammo || item.NetworkObject == null || !item.NetworkObject.IsSpawned)
            {
                Plugin.Log?.LogInfo(
                    $"[Y4NGZAmmo] Refused the throw of client {senderClientId}: its selected slot holds no {ammo} item.");
                return false;
            }

            // The thrower waits for this count even when its own copy was up to date.
            return SpendOnServer(manager, senderClientId, thrower, item, box, item.NetworkObject, 1, UnknownHeld) == 1;
        }

        /// <summary>A sender's held count the host does not know: the sender always hears back.</summary>
        private const int UnknownHeld = -1;

        /// <summary>
        /// The host's judgement of one spend (see the class summary). <paramref name="senderHeld"/>
        /// is the count the sender's copy held before it took the rounds, or <see cref="UnknownHeld"/>.
        /// Returns the rounds taken.
        /// </summary>
        private static int SpendOnServer(
            NetworkManager manager, ulong senderClientId, PlayerControllerB holder,
            GrabbableObject item, AmmoPickupItem box, NetworkObject networkObject, int requested, int senderHeld)
        {
            ulong boxId = networkObject.NetworkObjectId;
            bool inHolderSlots = holder != null && !holder.isPlayerDead && holder.ItemSlots != null
                && Array.IndexOf(holder.ItemSlots, item) >= 0;
            int before = box.RoundsLeft;
            if (!inHolderSlots || box.ConsumptionStarted || !AmmoStorage.UsesInventory(box.Config.AmmoType))
            {
                Plugin.Log?.LogInfo(
                    $"[Y4NGZAmmo] Refused spend of {requested} from {box.Config.DisplayName} (box {boxId}) for client " +
                    $"{senderClientId}: " + (!inHolderSlots ? "not in the sender's slots." : box.ConsumptionStarted
                        ? "already removed." : "its family is kept in the reserve."));
                if (senderClientId != manager.LocalClientId)
                    SendRounds(manager, senderClientId, boxId, before);
                return 0;
            }

            int after = InventoryAmmoRules.AfterSpend(before, requested, out int taken);
            box.RoundsLeft = after;
            // The holder's copy already took what it asked from what it held; it hears back only when
            // the host took less or held a different count.
            bool holderInStep = taken == requested && senderHeld == before;
            foreach (ulong clientId in manager.ConnectedClientsIds)
            {
                if (clientId != manager.LocalClientId && (clientId != senderClientId || !holderInStep))
                    SendRounds(manager, clientId, boxId, after);
            }
            AmmoStorage.RaiseChanged();
            if (taken != requested || (senderHeld != UnknownHeld && senderHeld != before))
            {
                Plugin.Log?.LogInfo(
                    $"[Y4NGZAmmo] Spend from {box.Config.DisplayName} (box {boxId}) for client {senderClientId} asked " +
                    $"{requested} of {senderHeld}, host held {before}; took {taken}.");
            }

            if (InventoryAmmoRules.Empties(before, after))
            {
                box.ConsumptionStarted = true;
                item.itemUsedUp = true;
                item.heldByPlayerOnServer = true;
                RemoveFromHolder(manager, holder, item, boxId, networkObject);
                Plugin.Log?.LogInfo(
                    $"[Y4NGZAmmo] {box.Config.DisplayName} (box {boxId}) of client {senderClientId} is empty; removed it.");
            }
            return taken;
        }

        /// <summary>The host's count of one box to one client.</summary>
        private static void SendRounds(NetworkManager manager, ulong clientId, ulong boxId, int rounds)
        {
            CustomMessagingManager messaging = manager.CustomMessagingManager;
            if (messaging == null)
                return;

            var writer = new FastBufferWriter(sizeof(ulong) + sizeof(int), Allocator.Temp);
            try
            {
                writer.WriteValueSafe(boxId);
                writer.WriteValueSafe(rounds);
                messaging.SendNamedMessage(RoundsMessage, clientId, writer, MessageDelivery);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Ammo box count to client {clientId} failed: {e.Message}");
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnRoundsSnapshotRequest(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                NetworkManager manager = NetworkManager.Singleton;
                CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
                if (messaging == null || !manager.IsServer || senderClientId == manager.LocalClientId
                    || !manager.ConnectedClients.ContainsKey(senderClientId)
                    || !RoundsSnapshotRequests.TryAccept(senderClientId, Time.unscaledTime))
                {
                    return;
                }

                foreach (AmmoPickupItem box in AmmoPickupItem.PartlyUsedBoxes)
                {
                    NetworkObject networkObject = box != null ? box.GetComponent<NetworkObject>() : null;
                    if (networkObject != null && networkObject.IsSpawned)
                        RoundsSnapshotBuffer.Add((networkObject.NetworkObjectId, box.RoundsLeft));
                }
                int bytes = SnapshotWire.Pack(
                    RoundsSnapshotBuffer, MaxSnapshotBoxes, RoundsRecordBytes, RoundsSnapshotBlock, EncodeRoundsRecord);
                RoundsSnapshotBuffer.Clear();
                if (bytes <= sizeof(ushort))
                    return;

                var writer = new FastBufferWriter(bytes, Allocator.Temp);
                try
                {
                    writer.WriteBytesSafe(RoundsSnapshotBlock, bytes);
                    messaging.SendNamedMessage(RoundsSnapshotMessage, senderClientId, writer, MessageDelivery);
                }
                finally
                {
                    writer.Dispose();
                }
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Ammo box count snapshot for client {senderClientId} failed: {e.Message}");
            }
        }

        /// <summary>Little-endian, as Netcode writes the values the snapshot reader reads back.</summary>
        private static bool WriteRoundsRecord(byte[] destination, int offset, in (ulong Id, int Rounds) record)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(destination.AsSpan(offset), record.Id);
            BinaryPrimitives.WriteInt32LittleEndian(destination.AsSpan(offset + sizeof(ulong)), record.Rounds);
            return true;
        }
    }
}
