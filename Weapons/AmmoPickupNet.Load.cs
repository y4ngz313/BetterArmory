using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Loading a box in hand into the holder's reserve (left click).
    ///
    /// <b>Flow.</b> The holder sends <see cref="LoadMessage"/> with the box's NetworkObjectId. The
    /// host judges it from its own view (<see cref="AmmoPickupCollectModel.JudgeLoad"/>): the box
    /// must sit in the sender's own <c>ItemSlots</c> and nothing may have claimed it. On Accepted it
    /// sets <c>ConsumptionStarted</c>, so a second load and every collect of that box are refused,
    /// plays the grab sound for everyone else and answers with <see cref="LoadedMessage"/>. The host
    /// does not despawn the box itself: the holder removes it through vanilla, which despawns it on
    /// the host and clears the slot on every peer. A host holder takes the same path without the
    /// network hop.
    ///
    /// <b>Deferral.</b> Every peer places a grabbed item in the first empty slot it sees when
    /// <c>GrabObjectClientRpc</c> arrives (PlayerControllerB.cs:2575), so the holder must not change
    /// its hotbar while one of its grabs is in flight. An answer that arrives during a grab
    /// (<c>isGrabbingObjectAnimation</c>, true from BeginGrabObject until the grab is applied,
    /// PlayerControllerB.cs:2377, 2403-2458) is held and finished by <see cref="TickHolder"/> on the
    /// first frame the grab is over, against the box's slot at that moment.
    ///
    /// <b>Cleanup.</b> A claimed box that lies loose on the host (dropped, or let go by a death or
    /// a disconnect between the request and the answer) is despawned by <see cref="TickHost"/>, so
    /// it can never be loaded, collected or saved again. A box whose load is in flight stays off the
    /// Company counter (<see cref="IsLoadInFlight"/>), so it is never both banked and sold.
    /// </summary>
    internal static partial class AmmoPickupNet
    {
        /// <summary>Host only: claimed boxes (a load, or the spend that emptied one) still spawned.</summary>
        private static readonly List<GrabbableObject> ClaimedBoxes = new List<GrabbableObject>();

        /// <summary>Client only: box NetworkObjectIds already cleared and despawned by a 1.1.6+ host
        /// via <see cref="BoxClearedMessage"/> so <see cref="RemoveLoadedBox"/> never runs vanilla's
        /// throwingObject-locking <c>DespawnHeldObject</c> path (BetterArmory#12).</summary>
        private static readonly HashSet<ulong> ClearedByHostBoxIds = new HashSet<ulong>();
        private const int MaxClearedByHostHistory = 64;

        private static bool _tickFailureLogged;

        // Holder only: an accepted load whose removal waits for a grab in flight to finish. The gate
        // keeps one request in flight, so one entry is enough.
        private static bool _hasDeferredLoad;
        private static ulong _deferredLoadBoxId;
        private static string _deferredLoadConfigId;

        // -----------------------------------------------------------------------------------------
        // Holder
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// Ask the host to load <paramref name="box"/>, carried by the local player. The caller has
        /// already checked the reserve has room. Returns without sending while a request is in
        /// flight or inside the debounce window.
        /// </summary>
        internal static void RequestLoad(GrabbableObject box)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || box == null)
                return;

            RegisterHandlers();
            ulong boxId = box.NetworkObjectId;
            if (!TryBeginRequest(boxId))
                return;

            if (manager.IsServer)
            {
                HandleLoadOnServer(manager, manager.LocalClientId, boxId);
                return;
            }

            SendRequest(messaging, LoadMessage, boxId);
        }

        private static void OnLoadedMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                if (TryReadAnswer(senderClientId, reader, out ulong boxId, out AmmoCollectVerdict verdict, out string configId))
                    ApplyLoadAnswer(boxId, verdict, configId);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Malformed load answer from {senderClientId}: {e.Message}");
            }
        }

        /// <summary>
        /// The host's answer, on the holder. An Accepted answer that arrives while a grab is in flight
        /// waits for <see cref="TickHolder"/>; otherwise the box is removed and banked now.
        /// </summary>
        private static void ApplyLoadAnswer(ulong boxId, AmmoCollectVerdict verdict, string configId)
        {
            Gate.Complete(boxId);
            if (verdict != AmmoCollectVerdict.Accepted)
            {
                Plugin.Log?.LogInfo($"[Y4NGZAmmo] Host refused load of box {boxId}: {verdict}.");
                return;
            }

            PlayerControllerB local = LocalPlayer();
            if (local != null && local.isGrabbingObjectAnimation)
            {
                if (_hasDeferredLoad)
                {
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZAmmo] Accepted load of box {boxId} replaced the load of box {_deferredLoadBoxId} " +
                        "still waiting for a grab; that box is neither removed nor banked.");
                }
                _hasDeferredLoad = true;
                _deferredLoadBoxId = boxId;
                _deferredLoadConfigId = configId;
                return;
            }

            FinishLoad(boxId, configId);
        }

        /// <summary>
        /// Local player, every frame: finishes a load deferred by a grab once the grab is over.
        /// Returns at once while none waits.
        /// </summary>
        internal static void TickHolder(PlayerControllerB local)
        {
            if (!_hasDeferredLoad || local.isGrabbingObjectAnimation)
                return;

            ulong boxId = _deferredLoadBoxId;
            string configId = _deferredLoadConfigId;
            _hasDeferredLoad = false;
            _deferredLoadConfigId = null;
            try
            {
                FinishLoad(boxId, configId);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Deferred load of box {boxId} failed safely: {e}");
            }
        }

        /// <summary>True while the local player's load of <paramref name="box"/> waits for the host's
        /// answer or for a grab to finish.</summary>
        internal static bool IsLoadInFlight(GrabbableObject box)
        {
            if (box == null)
                return false;

            ulong boxId = box.NetworkObjectId;
            return (_hasDeferredLoad && _deferredLoadBoxId == boxId) || Gate.IsPendingFor(boxId, Time.unscaledTime);
        }

        /// <summary>
        /// Remove first, bank second: a box still in its slot after vanilla's removal banks nothing.
        /// A box that already left the hotbar (dropped, or lost to a death) banks anyway; the host
        /// removes it.
        /// </summary>
        private static void FinishLoad(ulong boxId, string configId)
        {
            AmmoPickupConfig config = AmmoPickupCatalog.ById(configId);
            if (!RemoveLoadedBox(boxId, config))
                return;

            BankBox(config, "Loaded");
            PlayGrabSound(LocalPlayer(), configId);
        }

        /// <summary>False only when an older host did not despawn the box and fallback removal left it
        /// sitting in a local slot.</summary>
        private static bool RemoveLoadedBox(ulong boxId, AmmoPickupConfig config)
        {
            PlayerControllerB local = LocalPlayer();
            NetworkManager manager = NetworkManager.Singleton;
            GrabbableObject box = ResolveSpawnedBox(manager, boxId);

            bool clearedByHost = ClearedByHostBoxIds.Remove(boxId);
            if (clearedByHost || box == null || !box.IsSpawned)
            {
                // Host-authoritative path (1.1.6+, BetterArmory#12): the host already cleared the
                // box on its side, broadcast BoxClearedMessage and despawned the NetworkObject. Run
                // an idempotent local clear to guarantee empty hands/slot/weight/HUD and never enter
                // vanilla's throwingObject-locking DespawnHeldObject().
                if (local != null)
                    ClearBoxFromPlayer(local, box, boxId, isLocalOwner: true);
                return true;
            }

            // Legacy fallback only when connected to an older host (< 1.1.6) that did not send
            // BoxClearedMessage or despawn the box itself.
            int slot = local != null && local.ItemSlots != null ? Array.IndexOf(local.ItemSlots, box) : -1;
            if (slot < 0)
            {
                Plugin.Log?.LogInfo(
                    $"[Y4NGZAmmo] {config.DisplayName} (box {boxId}) left the hotbar before the host's answer; " +
                    "banking it, the host removes the box.");
                return true;
            }

            try
            {
                if (slot == local.currentItemSlot && local.currentlyHeldObjectServer == box)
                {
                    // Guard against extra-slot / backpack mods where HUDManager.itemSlotIcons is
                    // shorter than PlayerControllerB.ItemSlots (BetterArmory#12).
                    HUDManager hud = HUDManager.Instance;
                    bool hudSlotSafe = slot == 50
                        || (hud != null && hud.itemSlotIcons != null && slot >= 0 && slot < hud.itemSlotIcons.Length);
                    if (hudSlotSafe)
                    {
                        local.DespawnHeldObject();
                        if (hud != null)
                            hud.ClearControlTips();
                    }
                    else
                    {
                        ClearBoxFromPlayer(local, box, boxId, isLocalOwner: true);
                    }
                }
                else
                {
                    local.DestroyItemInSlotAndSync(slot);
                    VanillaShellConversion.ClearSlotIcon(slot);
                }
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning(
                    $"[Y4NGZAmmo] Fallback removal of {config.DisplayName} (box {boxId}) threw; clearing slot safely: {e.Message}");
                ClearBoxFromPlayer(local, box, boxId, isLocalOwner: true);
            }

            if (local.ItemSlots != null && slot >= 0 && slot < local.ItemSlots.Length && local.ItemSlots[slot] != null)
            {
                Plugin.Log?.LogWarning(
                    $"[Y4NGZAmmo] The loaded {config.DisplayName} in slot {slot} was not removed; nothing banked.");
                return false;
            }
            return true;
        }

        private static GrabbableObject ResolveSpawnedBox(NetworkManager manager, ulong boxId)
        {
            if (manager != null && manager.SpawnManager != null
                && manager.SpawnManager.SpawnedObjects.TryGetValue(boxId, out NetworkObject networkObject)
                && networkObject != null)
            {
                return networkObject.GetComponent<GrabbableObject>();
            }
            return null;
        }

        private static void OnBoxClearedMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer || senderClientId != NetworkManager.ServerClientId)
                    return;

                reader.ReadValueSafe(out ulong holderNetworkObjectId);
                reader.ReadValueSafe(out ulong boxId);

                PlayerControllerB holder = null;
                if (manager.SpawnManager != null
                    && manager.SpawnManager.SpawnedObjects.TryGetValue(holderNetworkObjectId, out NetworkObject holderObj)
                    && holderObj != null)
                {
                    holder = holderObj.GetComponent<PlayerControllerB>();
                }

                GrabbableObject box = ResolveSpawnedBox(manager, boxId);
                PlayerControllerB local = LocalPlayer();
                bool isLocalOwner = holder != null && local != null && holder == local;
                if (isLocalOwner)
                {
                    if (ClearedByHostBoxIds.Count >= MaxClearedByHostHistory)
                        ClearedByHostBoxIds.Clear();
                    ClearedByHostBoxIds.Add(boxId);
                }

                if (holder != null)
                    ClearBoxFromPlayer(holder, box, boxId, isLocalOwner);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Malformed box-cleared message from {senderClientId}: {e.Message}");
            }
        }

        private static void BroadcastBoxCleared(NetworkManager manager, PlayerControllerB holder, ulong boxId)
        {
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || holder == null)
                return;

            ulong holderNetId = holder.NetworkObjectId;
            foreach (ulong clientId in manager.ConnectedClientsIds)
            {
                if (clientId == manager.LocalClientId)
                    continue;

                var writer = new FastBufferWriter(sizeof(ulong) * 2, Allocator.Temp);
                try
                {
                    writer.WriteValueSafe(holderNetId);
                    writer.WriteValueSafe(boxId);
                    messaging.SendNamedMessage(BoxClearedMessage, clientId, writer, MessageDelivery);
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning($"[Y4NGZAmmo] Box-cleared broadcast to client {clientId} failed: {e.Message}");
                }
                finally
                {
                    writer.Dispose();
                }
            }
        }

        /// <summary>
        /// Null-safe, bounds-safe removal of a loaded ammo box from <paramref name="player"/> on any
        /// peer (host, holder client or observer). Never sets <c>throwingObject</c>, never indexes
        /// <c>HUDManager.itemSlotIcons</c> out of bounds (safe with extra-slot / backpack mods), and
        /// clears both live and already-destroyed object references so the box can never stick in a
        /// player's hand or softlock their inventory (BetterArmory#12).
        /// </summary>
        private static void ClearBoxFromPlayer(
            PlayerControllerB player, GrabbableObject box, ulong boxId, bool isLocalOwner)
        {
            if (player == null)
                return;

            HUDManager hud = isLocalOwner ? HUDManager.Instance : null;
            bool wasCurrentSlot = false;
            bool clearedAny = false;
            float weightDelta = box != null && box.itemProperties != null
                ? box.itemProperties.weight - 1f
                : 0f;

            GrabbableObject[] slots = player.ItemSlots;
            if (slots != null)
            {
                for (int i = 0; i < slots.Length; i++)
                {
                    GrabbableObject slotItem = slots[i];
                    if (!MatchesLoadedBox(slotItem, box, boxId))
                        continue;

                    if (weightDelta == 0f && slotItem != null && slotItem.itemProperties != null)
                        weightDelta = slotItem.itemProperties.weight - 1f;

                    slots[i] = null;
                    clearedAny = true;
                    if (i == player.currentItemSlot)
                        wasCurrentSlot = true;

                    if (hud != null && hud.itemSlotIcons != null && i >= 0 && i < hud.itemSlotIcons.Length
                        && hud.itemSlotIcons[i] != null)
                    {
                        hud.itemSlotIcons[i].enabled = false;
                    }
                }
            }

            if (MatchesLoadedBox(player.ItemOnlySlot, box, boxId))
            {
                if (weightDelta == 0f && player.ItemOnlySlot != null && player.ItemOnlySlot.itemProperties != null)
                    weightDelta = player.ItemOnlySlot.itemProperties.weight - 1f;
                player.ItemOnlySlot = null;
                clearedAny = true;
                if (player.currentItemSlot == 50)
                    wasCurrentSlot = true;
                if (hud != null && hud.itemOnlySlotIcon != null)
                    hud.itemOnlySlotIcon.enabled = false;
            }

            bool wasHeld = MatchesLoadedBox(player.currentlyHeldObjectServer, box, boxId)
                || MatchesLoadedBox(player.currentlyHeldObject, box, boxId)
                || wasCurrentSlot;

            if (wasHeld)
            {
                GrabbableObject heldRef = box != null ? box : player.currentlyHeldObjectServer;
                if (weightDelta == 0f && heldRef != null && heldRef.itemProperties != null)
                    weightDelta = heldRef.itemProperties.weight - 1f;

                if (heldRef != null)
                {
                    try
                    {
                        player.SetSpecialGrabAnimationBool(false, heldRef);
                    }
                    catch
                    {
                    }
                }

                if (player.playerBodyAnimator != null)
                {
                    player.playerBodyAnimator.SetBool("cancelHolding", true);
                    player.playerBodyAnimator.SetBool("Grab", false);
                    player.playerBodyAnimator.SetBool("GrabValidated", false);
                    player.playerBodyAnimator.SetBool("GrabInvalidated", false);
                }

                player.currentlyHeldObjectServer = null;
                player.currentlyHeldObject = null;
                player.isHoldingObject = false;
                player.twoHanded = false;
                player.twoHandedAnimation = false;
                player.activatingItem = false;
                player.IsInspectingItem = false;
                player.throwingObject = false;

                if (hud != null)
                {
                    if (hud.holdingTwoHandedItem != null)
                        hud.holdingTwoHandedItem.enabled = false;
                    hud.ClearControlTips();
                }

                clearedAny = true;
            }

            if (clearedAny && weightDelta != 0f)
            {
                player.carryWeight = Mathf.Clamp(player.carryWeight - weightDelta, 1f, 10f);
                if (isLocalOwner && player.isPlayerControlled && StartOfRound.Instance != null)
                    StartOfRound.Instance.SendChangedWeightEvent();
            }

            if (box != null)
            {
                box.isHeld = false;
                box.isPocketed = false;
                box.parentObject = null;
                box.playerHeldBy = null;
            }
        }

        private static bool MatchesLoadedBox(GrabbableObject candidate, GrabbableObject box, ulong boxId)
        {
            if (ReferenceEquals(candidate, null))
                return false;
            if (box != null && ReferenceEquals(candidate, box))
                return true;
            // Unity destroyed-object check: if the host's Despawn(true) arrived before BoxClearedMessage,
            // the slot holds a non-null C# reference whose native Unity object is destroyed (candidate == null).
            if (candidate == null)
                return box == null;
            NetworkObject netObj = candidate.NetworkObject;
            return netObj != null && netObj.NetworkObjectId == boxId;
        }

        // -----------------------------------------------------------------------------------------
        // Host
        // -----------------------------------------------------------------------------------------

        private static void OnLoadMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || !manager.IsServer)
                    return;

                reader.ReadValueSafe(out ulong boxId);
                HandleLoadOnServer(manager, senderClientId, boxId);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Malformed load request from {senderClientId}: {e.Message}");
            }
        }

        private static void HandleLoadOnServer(NetworkManager manager, ulong senderClientId, ulong boxId)
        {
            AmmoCollectVerdict verdict = AmmoCollectVerdict.PickupMissing;
            string configId = string.Empty;
            PlayerControllerB holder = null;
            GrabbableObject box = null;
            NetworkObject boxNetObject = null;
            try
            {
                verdict = TryClaimLoad(manager, senderClientId, boxId, out holder, out configId, out box, out boxNetObject);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Load of box {boxId} for client {senderClientId} failed safely: {e}");
            }

            if (verdict == AmmoCollectVerdict.Accepted)
            {
                BroadcastGrabSound(manager, holder, configId, senderClientId);
                RemoveFromHolder(manager, holder, box, boxId, boxNetObject);
            }

            if (senderClientId == manager.LocalClientId)
                ApplyLoadAnswer(boxId, verdict, configId);
            else
                SendAnswer(manager, LoadedMessage, senderClientId, boxId, verdict, configId);
        }

        /// <summary>
        /// Host-authoritative removal of a box the host claimed (BetterArmory#12): clears it from
        /// <paramref name="holder"/> here, tells every client on the ordered channel to clear it
        /// (<see cref="BoxClearedMessage"/>), then despawns it, so no peer ever runs vanilla's
        /// throwingObject-locking <c>DespawnHeldObject()</c>. A box that does not despawn waits for
        /// <see cref="TickHost"/>.
        /// </summary>
        private static void RemoveFromHolder(
            NetworkManager manager, PlayerControllerB holder, GrabbableObject box, ulong boxId, NetworkObject boxNetObject)
        {
            ClearBoxFromPlayer(holder, box, boxId, holder != null && holder == LocalPlayer());
            BroadcastBoxCleared(manager, holder, boxId);

            bool despawned = false;
            if (boxNetObject != null && boxNetObject.IsSpawned)
            {
                try
                {
                    if (box != null && box.transform.parent != null)
                        box.transform.SetParent(null, worldPositionStays: true);
                    boxNetObject.Despawn(true);
                    despawned = true;
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning($"[Y4NGZAmmo] Host despawn of box {boxId} threw safely: {e.Message}");
                }
            }
            if (!despawned && box != null && !ClaimedBoxes.Contains(box))
                ClaimedBoxes.Add(box);
        }

        private static AmmoCollectVerdict TryClaimLoad(
            NetworkManager manager, ulong senderClientId, ulong boxId,
            out PlayerControllerB holder, out string configId,
            out GrabbableObject box, out NetworkObject networkObject)
        {
            holder = FindPlayerByClientId(senderClientId);
            configId = string.Empty;
            box = null;
            networkObject = null;

            AmmoPickupItem pickup = null;
            if (manager.SpawnManager != null
                && manager.SpawnManager.SpawnedObjects.TryGetValue(boxId, out networkObject)
                && networkObject != null
                && networkObject.IsSpawned)
            {
                box = networkObject.GetComponent<GrabbableObject>();
                pickup = networkObject.GetComponent<AmmoPickupItem>();
            }

            bool found = box != null && pickup != null;
            bool inSenderSlots = false;
            if (found && holder != null)
            {
                inSenderSlots = (holder.ItemSlots != null && Array.IndexOf(holder.ItemSlots, box) >= 0)
                    || holder.ItemOnlySlot == box
                    || holder.currentlyHeldObjectServer == box;
            }
            var facts = new AmmoLoadFacts
            {
                PickupFound = found,
                SenderFound = holder != null,
                SenderAlive = holder != null && !holder.isPlayerDead,
                SenderControlled = holder != null && holder.isPlayerControlled,
                Consumed = found && pickup.ConsumptionStarted,
                KeptAsItem = found && AmmoStorage.UsesInventory(pickup.Config.AmmoType),
                InSenderSlots = inSenderSlots,
            };

            AmmoCollectVerdict verdict = AmmoPickupCollectModel.JudgeLoad(facts);
            if (verdict != AmmoCollectVerdict.Accepted)
            {
                Plugin.Log?.LogInfo($"[Y4NGZAmmo] Refused load of box {boxId} for client {senderClientId}: {verdict}.");
                return verdict;
            }

            pickup.ConsumptionStarted = true;
            // Keeps the box out of the ship scrap total (StartOfRound.GetValueOfAllScrap) and blocks
            // any concurrent vanilla grab while we despawn it.
            box.itemUsedUp = true;
            box.heldByPlayerOnServer = true;
            configId = pickup.ConfigId ?? string.Empty;
            Plugin.Log?.LogInfo(
                $"[Y4NGZAmmo] Host accepted the load of {pickup.Config.DisplayName} (box {boxId}) for client {senderClientId}.");
            return AmmoCollectVerdict.Accepted;
        }

        /// <summary>
        /// Host, every frame: forgets claimed boxes that are gone and despawns one that lies loose.
        /// Returns at once while no load is outstanding.
        /// </summary>
        internal static void TickHost()
        {
            if (ClaimedBoxes.Count == 0)
                return;

            try
            {
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || !manager.IsServer)
                {
                    ClaimedBoxes.Clear();
                    return;
                }

                for (int i = ClaimedBoxes.Count - 1; i >= 0; i--)
                {
                    GrabbableObject box = ClaimedBoxes[i];
                    NetworkObject networkObject = box != null ? box.NetworkObject : null;
                    if (networkObject == null || !networkObject.IsSpawned)
                    {
                        ClaimedBoxes.RemoveAt(i);
                        continue;
                    }

                    if (box.isHeld)
                        continue;

                    ulong boxId = networkObject.NetworkObjectId;
                    ClaimedBoxes.RemoveAt(i);
                    networkObject.Despawn(true);
                    Plugin.Log?.LogInfo(
                        $"[Y4NGZAmmo] Host despawned a loaded box (box {boxId}) that was let go before its holder removed it.");
                }
            }
            catch (Exception e)
            {
                if (!_tickFailureLogged)
                {
                    _tickFailureLogged = true;
                    Plugin.Log?.LogWarning($"[Y4NGZAmmo] Loaded-box cleanup failed safely: {e}");
                }
            }
        }
    }
}
