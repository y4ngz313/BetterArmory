using System;
using System.Collections.Generic;
using GameNetcodeStuff;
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
        /// <summary>Host only: boxes a load claimed that are still spawned.</summary>
        private static readonly List<GrabbableObject> ClaimedBoxes = new List<GrabbableObject>();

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

        /// <summary>False only when the box is in one of the local player's slots and vanilla's
        /// removal left it there.</summary>
        private static bool RemoveLoadedBox(ulong boxId, AmmoPickupConfig config)
        {
            PlayerControllerB local = LocalPlayer();
            NetworkManager manager = NetworkManager.Singleton;
            GrabbableObject box = null;
            if (manager != null && manager.SpawnManager != null
                && manager.SpawnManager.SpawnedObjects.TryGetValue(boxId, out NetworkObject networkObject)
                && networkObject != null)
            {
                box = networkObject.GetComponent<GrabbableObject>();
            }

            int slot = box != null && local != null && local.ItemSlots != null ? Array.IndexOf(local.ItemSlots, box) : -1;
            if (slot < 0)
            {
                Plugin.Log?.LogInfo(
                    $"[Y4NGZAmmo] {config.DisplayName} (box {boxId}) left the hotbar before the host's answer; " +
                    "banking it, the host removes the box.");
                return true;
            }

            if (slot == local.currentItemSlot && local.currentlyHeldObjectServer == box)
            {
                // Vanilla's consume of a used key: the owner clears its slot, the host despawns the
                // box and every other peer clears its copy of the slot. It never discards the box, so
                // a box loaded inside the ship does not count as scrap brought aboard. It leaves the
                // box's control tips up, which nothing else would clear while the hands stay empty.
                local.DespawnHeldObject();
                HUDManager hud = HUDManager.Instance;
                if (hud != null)
                    hud.ClearControlTips();
            }
            else
            {
                // Pocketed: the destroy vanilla's shotgun reload uses for a shell in another slot.
                local.DestroyItemInSlotAndSync(slot);
                VanillaShellConversion.ClearSlotIcon(slot);
            }

            if (local.ItemSlots[slot] != null)
            {
                Plugin.Log?.LogWarning(
                    $"[Y4NGZAmmo] The loaded {config.DisplayName} in slot {slot} was not removed; nothing banked.");
                return false;
            }
            return true;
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
            try
            {
                verdict = TryClaimLoad(manager, senderClientId, boxId, out holder, out configId);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Load of box {boxId} for client {senderClientId} failed safely: {e}");
            }

            if (verdict == AmmoCollectVerdict.Accepted)
                BroadcastGrabSound(manager, holder, configId, senderClientId);

            if (senderClientId == manager.LocalClientId)
                ApplyLoadAnswer(boxId, verdict, configId);
            else
                SendAnswer(manager, LoadedMessage, senderClientId, boxId, verdict, configId);
        }

        private static AmmoCollectVerdict TryClaimLoad(
            NetworkManager manager, ulong senderClientId, ulong boxId,
            out PlayerControllerB holder, out string configId)
        {
            holder = FindPlayerByClientId(senderClientId);
            configId = string.Empty;

            GrabbableObject box = null;
            AmmoPickupItem pickup = null;
            if (manager.SpawnManager != null
                && manager.SpawnManager.SpawnedObjects.TryGetValue(boxId, out NetworkObject networkObject)
                && networkObject != null
                && networkObject.IsSpawned)
            {
                box = networkObject.GetComponent<GrabbableObject>();
                pickup = networkObject.GetComponent<AmmoPickupItem>();
            }

            bool found = box != null && pickup != null;
            var facts = new AmmoLoadFacts
            {
                PickupFound = found,
                SenderFound = holder != null,
                SenderAlive = holder != null && !holder.isPlayerDead,
                SenderControlled = holder != null && holder.isPlayerControlled,
                Consumed = found && pickup.ConsumptionStarted,
                InSenderSlots = found && holder != null && holder.ItemSlots != null
                    && Array.IndexOf(holder.ItemSlots, box) >= 0,
            };

            AmmoCollectVerdict verdict = AmmoPickupCollectModel.JudgeLoad(facts);
            if (verdict != AmmoCollectVerdict.Accepted)
            {
                Plugin.Log?.LogInfo($"[Y4NGZAmmo] Refused load of box {boxId} for client {senderClientId}: {verdict}.");
                return verdict;
            }

            pickup.ConsumptionStarted = true;
            // Keeps the box out of the ship scrap total (StartOfRound.GetValueOfAllScrap). The ship save
            // skips it only when DawnLib's [Dawn Save System] Item Saving is disabled; Dawn's own save, the
            // default, ignores this flag and still saves a claimed box.
            box.itemUsedUp = true;
            ClaimedBoxes.Add(box);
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
