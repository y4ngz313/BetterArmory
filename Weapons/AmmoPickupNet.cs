using System;
using GameNetcodeStuff;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Collects an ammo pickup straight into the picker's reserve (#472). The box never enters a
    /// hotbar slot, so holding a weapon (two-handed or not), a full hotbar and empty hands all take
    /// the same path, and the held item and current slot are never touched.
    ///
    /// <b>Flow.</b> The picker's client sends <see cref="CollectMessage"/> with the pickup's
    /// NetworkObjectId. The host maps the sender to a player by <c>actualClientId</c>, checks the
    /// box is free and in reach, claims it (<c>heldByPlayerOnServer</c>), despawns it for everyone,
    /// answers the picker with <see cref="CollectedMessage"/> and sends <see cref="SoundMessage"/> to
    /// every other client so the grab is heard. The picker banks the rounds only on an Accepted
    /// answer. A host picker takes the same path without the network hop.
    ///
    /// <b>Named messages</b> for the reason in <see cref="Y4NGZWeaponNet"/>: an RPC on a plugin
    /// type is never weaved. The reserve itself stays client-local; the host decides only who gets
    /// the box.
    /// </summary>
    internal static class AmmoPickupNet
    {
        // Versioned names: a payload change bumps the suffix so an older build resolves no handler
        // instead of misreading bytes.
        private const string CollectMessage = "Y4NGZ_Ammo_Collect_v1";
        private const string CollectedMessage = "Y4NGZ_Ammo_Collected_v1";
        private const string SoundMessage = "Y4NGZ_Ammo_Sound_v1";

        private static readonly AmmoCollectRequestGate Gate = new AmmoCollectRequestGate();

        // Bound per CustomMessagingManager, as the flamethrower does: a new session builds a new
        // manager and the handlers must follow it.
        private static CustomMessagingManager _registeredMessaging;

        internal static void RegisterHandlers()
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || messaging == _registeredMessaging)
                return;

            try
            {
                messaging.RegisterNamedMessageHandler(CollectMessage, OnCollectMessage);
                messaging.RegisterNamedMessageHandler(CollectedMessage, OnCollectedMessage);
                messaging.RegisterNamedMessageHandler(SoundMessage, OnSoundMessage);
                _registeredMessaging = messaging;
                Plugin.Log?.LogInfo("[Y4NGZAmmo] Ammo collect named-message handlers registered.");
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Ammo collect handler registration failed: {e.Message}");
            }
        }

        /// <summary>Called on disconnect: forget the bound manager and any in-flight request.</summary>
        internal static void Reset()
        {
            _registeredMessaging = null;
            Gate.Clear();
        }

        // -----------------------------------------------------------------------------------------
        // Picker
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// Ask the host for <paramref name="grabbable"/>. The caller has already run the vanilla
        /// grab gate and checked the reserve has room. Returns without sending while a request is
        /// in flight or inside the debounce window.
        /// </summary>
        internal static void RequestCollect(GrabbableObject grabbable)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || grabbable == null)
                return;

            RegisterHandlers();
            ulong pickupId = grabbable.NetworkObjectId;
            AmmoCollectBegin begin = Gate.TryBegin(pickupId, Time.unscaledTime, out ulong? expired);
            if (begin != AmmoCollectBegin.Started)
                return;

            if (expired.HasValue)
            {
                Plugin.Log?.LogWarning(
                    $"[Y4NGZAmmo] The host never answered the collect request for pickup {expired.Value}; " +
                    "a host without this Better Armory version cannot hand out ammo pickups.");
            }

            if (manager.IsServer)
            {
                HandleCollectOnServer(manager, manager.LocalClientId, pickupId);
                return;
            }

            var writer = new FastBufferWriter(sizeof(ulong), Allocator.Temp);
            try
            {
                writer.WriteValueSafe(pickupId);
                messaging.SendNamedMessage(CollectMessage, NetworkManager.ServerClientId, writer);
            }
            catch (Exception e)
            {
                Gate.Complete(pickupId);
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Collect request failed to send: {e.Message}");
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnCollectedMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                // Only the host answers, and it answers itself without a message. Anything else
                // would let a client bank rounds into another machine's reserve.
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer || senderClientId != NetworkManager.ServerClientId)
                    return;

                reader.ReadValueSafe(out ulong pickupId);
                reader.ReadValueSafe(out byte verdict);
                reader.ReadValueSafe(out string configId);
                ApplyAnswer(pickupId, (AmmoCollectVerdict)verdict, configId);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Malformed collect answer from {senderClientId}: {e.Message}");
            }
        }

        /// <summary>
        /// The host's answer, on the picker. The config travels with the answer, so an Accepted that
        /// lands after the local request timed out still banks: the host only ever says Accepted
        /// once per box, to the one sender it despawned the box for.
        /// </summary>
        private static void ApplyAnswer(ulong pickupId, AmmoCollectVerdict verdict, string configId)
        {
            Gate.Complete(pickupId);
            if (verdict != AmmoCollectVerdict.Accepted)
            {
                Plugin.Log?.LogInfo($"[Y4NGZAmmo] Host refused collect of pickup {pickupId}: {verdict}.");
                return;
            }

            AmmoPickupConfig config = AmmoPickupCatalog.ById(configId);
            int rounds = AmmoPickupCollectModel.RoundsToBank(
                config.RoundsGranted, BetterArmory.UpgradesBridge.GetAmmoMultiplier());
            if (AmmoReserve.TryAdd(config.AmmoType, rounds, out int added))
            {
                Plugin.Log?.LogInfo($"[Y4NGZAmmo] Collected {config.DisplayName}: +{added} {config.AmmoType}.");
            }
            else
            {
                // Only reachable when the reserve filled between the request and the answer: the dev
                // equip grant, or a late Accepted landing after a timed-out request's successor
                // already banked. The pre-check refuses a full reserve before sending.
                Plugin.Log?.LogWarning(
                    $"[Y4NGZAmmo] Collected {config.DisplayName} but the {config.AmmoType} reserve filled " +
                    "while the request was in flight; nothing banked.");
            }

            PlayGrabSound(LocalPlayer(), configId);
        }

        // -----------------------------------------------------------------------------------------
        // Host
        // -----------------------------------------------------------------------------------------

        private static void OnCollectMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || !manager.IsServer)
                    return;

                reader.ReadValueSafe(out ulong pickupId);
                HandleCollectOnServer(manager, senderClientId, pickupId);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Malformed collect request from {senderClientId}: {e.Message}");
            }
        }

        private static void HandleCollectOnServer(NetworkManager manager, ulong senderClientId, ulong pickupId)
        {
            AmmoCollectVerdict verdict = AmmoCollectVerdict.PickupMissing;
            string configId = string.Empty;
            PlayerControllerB picker = null;
            try
            {
                verdict = TryClaimAndDespawn(manager, senderClientId, pickupId, out picker, out configId);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Collect of pickup {pickupId} for client {senderClientId} failed safely: {e}");
            }

            if (verdict == AmmoCollectVerdict.Accepted)
                BroadcastGrabSound(manager, picker, configId, senderClientId);

            if (senderClientId == manager.LocalClientId)
                ApplyAnswer(pickupId, verdict, configId);
            else
                SendAnswer(manager, senderClientId, pickupId, verdict, configId);
        }

        private static AmmoCollectVerdict TryClaimAndDespawn(
            NetworkManager manager, ulong senderClientId, ulong pickupId,
            out PlayerControllerB picker, out string configId)
        {
            picker = FindPlayerByClientId(senderClientId);
            configId = string.Empty;

            NetworkObject networkObject = null;
            GrabbableObject grabbable = null;
            AmmoPickupItem pickup = null;
            if (manager.SpawnManager != null
                && manager.SpawnManager.SpawnedObjects.TryGetValue(pickupId, out networkObject)
                && networkObject != null)
            {
                grabbable = networkObject.GetComponent<GrabbableObject>();
                pickup = networkObject.GetComponent<AmmoPickupItem>();
            }

            var facts = new AmmoCollectFacts
            {
                PickupFound = grabbable != null && pickup != null && networkObject.IsSpawned,
                SenderFound = picker != null,
                SenderAlive = picker != null && !picker.isPlayerDead,
                SenderControlled = picker != null && picker.isPlayerControlled,
            };
            if (facts.PickupFound)
            {
                facts.Held = grabbable.isHeld || grabbable.isPocketed;
                facts.ClaimedOnServer = grabbable.heldByPlayerOnServer || pickup.ConsumptionStarted;
            }
            if (facts.PickupFound && picker != null)
            {
                Transform eye = picker.gameplayCamera != null ? picker.gameplayCamera.transform : picker.transform;
                facts.Distance = Vector3.Distance(eye.position, grabbable.transform.position);
                facts.GrabDistance = picker.grabDistance;
            }

            AmmoCollectVerdict verdict = AmmoPickupCollectModel.Judge(facts);
            if (verdict != AmmoCollectVerdict.Accepted)
            {
                Plugin.Log?.LogInfo(
                    $"[Y4NGZAmmo] Refused collect of pickup {pickupId} for client {senderClientId}: {verdict}" +
                    (verdict == AmmoCollectVerdict.OutOfReach ? $" ({facts.Distance:0.0} m)." : "."));
                return verdict;
            }

            // Claim before despawning, with the same flag vanilla's GrabObjectServerRpc tests, so a
            // vanilla grab racing this collect is invalidated rather than handed a dying object.
            grabbable.heldByPlayerOnServer = true;
            pickup.ConsumptionStarted = true;
            configId = pickup.ConfigId ?? string.Empty;
            string displayName = pickup.Config.DisplayName;
            networkObject.Despawn(true);
            Plugin.Log?.LogInfo(
                $"[Y4NGZAmmo] Host despawned {displayName} (pickup {pickupId}) for client {senderClientId}.");
            return AmmoCollectVerdict.Accepted;
        }

        /// <summary>
        /// Netcode's sender id is the player's <c>actualClientId</c>; <c>playerClientId</c> is the
        /// slot index and drifts from it after any rejoin (#390).
        /// </summary>
        private static PlayerControllerB FindPlayerByClientId(ulong clientId)
        {
            PlayerControllerB[] players = StartOfRound.Instance != null ? StartOfRound.Instance.allPlayerScripts : null;
            if (players == null)
                return null;

            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB player = players[i];
                if (player != null && player.isPlayerControlled && player.actualClientId == clientId)
                    return player;
            }
            return null;
        }

        private static void SendAnswer(
            NetworkManager manager, ulong clientId, ulong pickupId, AmmoCollectVerdict verdict, string configId)
        {
            CustomMessagingManager messaging = manager.CustomMessagingManager;
            if (messaging == null)
                return;

            configId = configId ?? string.Empty;
            var writer = new FastBufferWriter(
                sizeof(ulong) + sizeof(byte) + FastBufferWriter.GetWriteSize(configId), Allocator.Temp);
            try
            {
                writer.WriteValueSafe(pickupId);
                writer.WriteValueSafe((byte)verdict);
                writer.WriteValueSafe(configId);
                messaging.SendNamedMessage(CollectedMessage, clientId, writer);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Collect answer to client {clientId} failed: {e.Message}");
            }
            finally
            {
                writer.Dispose();
            }
        }

        // -----------------------------------------------------------------------------------------
        // Grab sound
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// Every machine except the picker hears the grab from the picker's own item source, where
        /// vanilla plays a grab. The picker plays it on its Accepted answer instead, so a refused
        /// request is silent.
        /// </summary>
        private static void BroadcastGrabSound(
            NetworkManager manager, PlayerControllerB picker, string configId, ulong pickerClientId)
        {
            if (picker == null)
                return;

            if (pickerClientId != manager.LocalClientId)
                PlayGrabSound(picker, configId);

            CustomMessagingManager messaging = manager.CustomMessagingManager;
            if (messaging == null)
                return;

            configId = configId ?? string.Empty;
            int size = sizeof(ulong) + FastBufferWriter.GetWriteSize(configId);
            foreach (ulong clientId in manager.ConnectedClientsIds)
            {
                if (clientId == pickerClientId || clientId == manager.LocalClientId)
                    continue;

                var writer = new FastBufferWriter(size, Allocator.Temp);
                try
                {
                    writer.WriteValueSafe(picker.NetworkObjectId);
                    writer.WriteValueSafe(configId);
                    messaging.SendNamedMessage(SoundMessage, clientId, writer);
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning($"[Y4NGZAmmo] Grab sound to client {clientId} failed: {e.Message}");
                }
                finally
                {
                    writer.Dispose();
                }
            }
        }

        private static void OnSoundMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                // Only the host sends this; it plays its own copy directly.
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer || senderClientId != NetworkManager.ServerClientId
                    || manager.SpawnManager == null)
                {
                    return;
                }

                reader.ReadValueSafe(out ulong pickerNetworkObjectId);
                reader.ReadValueSafe(out string configId);

                if (!manager.SpawnManager.SpawnedObjects.TryGetValue(pickerNetworkObjectId, out NetworkObject networkObject)
                    || networkObject == null)
                {
                    return;
                }

                PlayerControllerB picker = networkObject.GetComponent<PlayerControllerB>();
                if (picker != null && picker != LocalPlayer())
                    PlayGrabSound(picker, configId);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Malformed grab sound message from {senderClientId}: {e.Message}");
            }
        }

        private static void PlayGrabSound(PlayerControllerB player, string configId)
        {
            Item item = AmmoPickupRegistry.ItemFor(configId);
            AudioClip clip = item != null ? item.grabSFX : null;
            if (player == null || player.itemAudio == null || clip == null)
                return;
            player.itemAudio.PlayOneShot(clip, 1f);
        }

        private static PlayerControllerB LocalPlayer()
        {
            GameNetworkManager network = GameNetworkManager.Instance;
            return network != null ? network.localPlayerController : null;
        }
    }
}
