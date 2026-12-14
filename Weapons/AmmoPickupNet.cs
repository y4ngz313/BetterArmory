using System;
using GameNetcodeStuff;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Banks ammo pickups into the picker's reserve, host-arbitrated, two ways in.
    ///
    /// <b>Collect</b> (left click on a box on the ground, or the grab key on a vanilla shotgun
    /// shell). The box never enters a hotbar slot, so holding a weapon (two-handed or not), a full
    /// hotbar and empty hands all take the same path, and the held item and current slot are never
    /// touched. The picker's client sends <see cref="CollectMessage"/>
    /// with the pickup's NetworkObjectId. The host maps the sender to a player by
    /// <c>actualClientId</c>, checks the box is free and in reach, claims it
    /// (<c>heldByPlayerOnServer</c>), despawns it for everyone, answers the picker with
    /// <see cref="CollectedMessage"/> and sends <see cref="SoundMessage"/> to every other client so
    /// the grab is heard. The picker banks the rounds only on an Accepted answer. A host picker
    /// takes the same path without the network hop. A matching vanilla shotgun shell takes the same
    /// flow and the same messages; the host answers it with
    /// <see cref="VanillaShellRules.VanillaShellConfigId"/> instead of a catalog id.
    ///
    /// <b>Load</b> (left click with a box in hand). See AmmoPickupNet.Load.cs: the
    /// holder sends <see cref="LoadMessage"/>, the host checks the box sits in the sender's own
    /// slots and claims it, answers with <see cref="LoadedMessage"/>, and the holder removes the box
    /// through vanilla before it banks.
    ///
    /// <b>Box counts</b> (a family kept as inventory items). See AmmoPickupNet.Rounds.cs: the holder
    /// spends rounds from a box in its slots, the host keeps the count and removes an emptied box.
    ///
    /// <b>Named messages</b> for the reason in <see cref="Y4NGZWeaponNet"/>: an RPC on a plugin
    /// type is never weaved. The reserve itself stays client-local; the host decides only who gets
    /// the box.
    /// </summary>
    internal static partial class AmmoPickupNet
    {
        // Versioned names: a payload change bumps the suffix so an older build resolves no handler
        // instead of misreading bytes.
        private const string CollectMessage = "Y4NGZ_Ammo_Collect_v1";
        private const string CollectedMessage = "Y4NGZ_Ammo_Collected_v1";
        private const string SoundMessage = "Y4NGZ_Ammo_Sound_v1";
        private const string LoadMessage = "Y4NGZ_Ammo_Load_v1";
        private const string LoadedMessage = "Y4NGZ_Ammo_Loaded_v1";
        private const string BoxClearedMessage = "Y4NGZ_Ammo_BoxCleared_v1";

        /// <summary>Ordered on the same NGO channel as GrabObjectClientRpc / DestroyObjectMessage
        /// so ammo load/clear messages never reorder across grabs or despawns (BetterArmory#12).</summary>
        private const NetworkDelivery MessageDelivery = NetworkDelivery.ReliableFragmentedSequenced;

        /// <summary>One request in flight across collect and load.</summary>
        private static readonly AmmoCollectRequestGate Gate = new AmmoCollectRequestGate();

        // Registration latch: see NamedMessageLatch (#536).
        private static readonly NamedMessageLatch Latch = new NamedMessageLatch();

        internal static void RegisterHandlers()
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !Latch.TryArm(messaging, manager.ShutdownInProgress))
                return;

            try
            {
                messaging.RegisterNamedMessageHandler(CollectMessage, OnCollectMessage);
                messaging.RegisterNamedMessageHandler(CollectedMessage, OnCollectedMessage);
                messaging.RegisterNamedMessageHandler(SoundMessage, OnSoundMessage);
                messaging.RegisterNamedMessageHandler(LoadMessage, OnLoadMessage);
                messaging.RegisterNamedMessageHandler(LoadedMessage, OnLoadedMessage);
                messaging.RegisterNamedMessageHandler(BoxClearedMessage, OnBoxClearedMessage);
                messaging.RegisterNamedMessageHandler(SpendMessage, OnSpendMessage);
                messaging.RegisterNamedMessageHandler(RoundsMessage, OnRoundsMessage);
                messaging.RegisterNamedMessageHandler(RoundsSnapshotRequestMessage, OnRoundsSnapshotRequest);
                messaging.RegisterNamedMessageHandler(RoundsSnapshotMessage, OnRoundsSnapshotMessage);
                Plugin.Log?.LogInfo("[Y4NGZAmmo] Ammo collect, load and box count named-message handlers registered.");
            }
            catch (Exception e)
            {
                Latch.Disarm();
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Ammo collect handler registration failed: {e.Message}");
            }
        }

        /// <summary>Called on disconnect: disarm the latch, forget any in-flight request, a load
        /// deferred by a grab, the host's claimed boxes and its snapshot answers.</summary>
        internal static void Reset()
        {
            Latch.Disarm();
            Gate.Clear();
            _hasDeferredLoad = false;
            _deferredLoadConfigId = null;
            ClaimedBoxes.Clear();
            ClearedByHostBoxIds.Clear();
            RoundsSnapshotRequests.Clear();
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
            if (!TryBeginRequest(pickupId))
                return;

            if (manager.IsServer)
            {
                HandleCollectOnServer(manager, manager.LocalClientId, pickupId);
                return;
            }

            SendRequest(messaging, CollectMessage, pickupId);
        }

        private static bool TryBeginRequest(ulong pickupId)
        {
            AmmoCollectBegin begin = Gate.TryBegin(pickupId, Time.unscaledTime, out ulong? expired);
            if (begin != AmmoCollectBegin.Started)
                return false;

            if (expired.HasValue)
            {
                Plugin.Log?.LogWarning(
                    $"[Y4NGZAmmo] The host never answered the request for pickup {expired.Value}; " +
                    "a host without this Better Armory version cannot hand out ammo pickups.");
            }
            return true;
        }

        private static void SendRequest(CustomMessagingManager messaging, string message, ulong pickupId)
        {
            var writer = new FastBufferWriter(sizeof(ulong), Allocator.Temp);
            try
            {
                writer.WriteValueSafe(pickupId);
                messaging.SendNamedMessage(message, NetworkManager.ServerClientId, writer, MessageDelivery);
            }
            catch (Exception e)
            {
                Gate.Complete(pickupId);
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] {message} request failed to send: {e.Message}");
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
                if (TryReadAnswer(senderClientId, reader, out ulong pickupId, out AmmoCollectVerdict verdict, out string configId))
                    ApplyAnswer(pickupId, verdict, configId);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Malformed collect answer from {senderClientId}: {e.Message}");
            }
        }

        /// <summary>
        /// Reads a host answer (pickup id, verdict, config id). False for anything but a message from
        /// the host: only the host answers, and it answers itself without a message. Anything else
        /// would let a client bank rounds into another machine's reserve.
        /// </summary>
        private static bool TryReadAnswer(ulong senderClientId, FastBufferReader reader,
            out ulong pickupId, out AmmoCollectVerdict verdict, out string configId)
        {
            pickupId = 0;
            verdict = AmmoCollectVerdict.PickupMissing;
            configId = string.Empty;

            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || manager.IsServer || senderClientId != NetworkManager.ServerClientId)
                return false;

            reader.ReadValueSafe(out pickupId);
            reader.ReadValueSafe(out byte rawVerdict);
            reader.ReadValueSafe(out configId);
            verdict = (AmmoCollectVerdict)rawVerdict;
            return true;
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

            // A vanilla shell is not a catalog row: ById would fall back to the shells box and bank
            // its rounds instead of the per-shell grant (#680).
            if (string.Equals(configId, VanillaShellRules.VanillaShellConfigId, StringComparison.Ordinal))
            {
                BankVanillaShell();
                PlayGrabSound(LocalPlayer(), configId);
                return;
            }

            BankBox(AmmoPickupCatalog.ById(configId), "Collected");
            PlayGrabSound(LocalPlayer(), configId);
        }

        /// <summary>What one full box of <paramref name="config"/> banks for this player: the hover
        /// prompt's number and the grant both banks start from.</summary>
        internal static int GrantFor(AmmoPickupConfig config) =>
            AmmoPickupCollectModel.BoxGrant(
                config.RoundsGranted,
                AmmoPickupCollectModel.ScalesWithUpgrade(config.IsThrowable, config.AmmoType == WeaponAmmoType.Rockets),
                BetterArmory.UpgradesBridge.GetAmmoMultiplier());

        /// <summary>
        /// Banks one accepted box, collected or loaded: what fits of <see cref="GrantFor"/>. The box
        /// is used up whatever fits.
        /// </summary>
        private static void BankBox(AmmoPickupConfig config, string action)
        {
            int rounds = AmmoPickupCollectModel.RoundsThatFit(GrantFor(config), AmmoReserve.RoomFor(config.AmmoType));
            if (AmmoReserve.TryAdd(config.AmmoType, rounds, out int added))
            {
                Plugin.Log?.LogInfo($"[Y4NGZAmmo] {action} {config.DisplayName}: +{added} {config.AmmoType}.");
            }
            else
            {
                // Only reachable when the reserve filled between the request and the answer: the dev
                // equip grant, or a late Accepted landing after a timed-out request's successor
                // already banked. The pre-check refuses a full reserve before sending.
                Plugin.Log?.LogWarning(
                    $"[Y4NGZAmmo] {action} {config.DisplayName} but the {config.AmmoType} reserve filled " +
                    "while the request was in flight; nothing banked.");
            }
        }

        /// <summary>What one vanilla shotgun shell banks for this player: the configured rounds per
        /// shell, scaled by the same ammo-multiplier upgrade a box gets (#680).</summary>
        internal static int VanillaShellGrant() =>
            AmmoPickupCollectModel.RoundsToBank(
                ArmoryContentConfig.RoundsPerVanillaShell, BetterArmory.UpgradesBridge.GetAmmoMultiplier());

        /// <summary>
        /// Banks one vanilla shotgun shell into the ShotgunShells reserve (<see cref="VanillaShellGrant"/>).
        /// The one bank for both ways a shell reaches the reserve, a host-accepted world pickup
        /// (<see cref="ApplyAnswer"/>) and a held-shell conversion (<see cref="VanillaShellConversion"/>).
        /// Returns the rounds actually added.
        /// </summary>
        internal static int BankVanillaShell()
        {
            if (AmmoReserve.TryAdd(WeaponAmmoType.ShotgunShells, VanillaShellGrant(), out int added))
            {
                Plugin.Log?.LogInfo($"[Y4NGZAmmo] Banked a vanilla shotgun shell: +{added} ShotgunShells.");
            }
            else
            {
                // Same window as a box: the reserve filled between the pre-check and this bank.
                Plugin.Log?.LogWarning(
                    "[Y4NGZAmmo] Collected a vanilla shotgun shell but the ShotgunShells reserve was full; " +
                    "nothing banked.");
            }
            return added;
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
                SendAnswer(manager, CollectedMessage, senderClientId, pickupId, verdict, configId);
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

            // A matching vanilla shotgun shell carries no marker (#680). The host accepts it whatever
            // its own config says: each player's config decides only that player's own pickups. A
            // shell vanilla itself would not let anyone grab (not grabbable, or deactivated) is
            // refused as missing; a marked box keeps its own checks.
            var facts = new AmmoCollectFacts
            {
                PickupFound = grabbable != null
                    && VanillaShellRules.HostAcceptsTarget(pickup != null, VanillaShotgunShells.IsMatchingShell(grabbable))
                    && (pickup != null || (grabbable.grabbable && !grabbable.deactivated))
                    && networkObject.IsSpawned,
                SenderFound = picker != null,
                SenderAlive = picker != null && !picker.isPlayerDead,
                SenderControlled = picker != null && picker.isPlayerControlled,
            };
            if (facts.PickupFound)
            {
                facts.Held = grabbable.isHeld || grabbable.isPocketed;
                // A vanilla shell has no ConsumptionStarted; the claim flag and the synchronous
                // despawn below arbitrate it alone.
                facts.ClaimedOnServer = grabbable.heldByPlayerOnServer || (pickup != null && pickup.ConsumptionStarted);
                facts.KeptAsItem = pickup != null && AmmoStorage.UsesInventory(pickup.Config.AmmoType);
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

            // Claim before despawning, with the same flag vanilla's GrabObjectServerRpc tests
            // (PlayerControllerB.cs:2522-2542), so a vanilla grab reaching the host after this collect
            // is refused. Its grabber still sees the object destroyed under its grab coroutine;
            // VanillaShellGrabRacePatch holds that coroutine until this refusal lands, then ends it as
            // vanilla ends an invalidated grab.
            grabbable.heldByPlayerOnServer = true;
            string displayName;
            if (pickup != null)
            {
                pickup.ConsumptionStarted = true;
                configId = pickup.ConfigId ?? string.Empty;
                displayName = pickup.Config.DisplayName;
            }
            else
            {
                configId = VanillaShellRules.VanillaShellConfigId;
                displayName = "vanilla shotgun shell";
            }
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

        /// <summary>The host's answer to a collect (<see cref="CollectedMessage"/>) or a load
        /// (<see cref="LoadedMessage"/>): pickup id, verdict byte, config id.</summary>
        private static void SendAnswer(
            NetworkManager manager, string message, ulong clientId, ulong pickupId,
            AmmoCollectVerdict verdict, string configId)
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
                messaging.SendNamedMessage(message, clientId, writer, MessageDelivery);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] {message} answer to client {clientId} failed: {e.Message}");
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
                    messaging.SendNamedMessage(SoundMessage, clientId, writer, MessageDelivery);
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
            // A vanilla shell has no registered pickup item; it sounds like the shells box it banks
            // as, on the picker, the host and every peer the sound message reaches (#680).
            string soundId = string.Equals(configId, VanillaShellRules.VanillaShellConfigId, StringComparison.Ordinal)
                ? AmmoPickupCatalog.ShotgunShellsBoxId
                : configId;
            Item item = AmmoPickupRegistry.ItemFor(soundId);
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
