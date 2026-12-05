using System;
using GameNetcodeStuff;
using HarmonyLib;
using Unity.Collections;
using Unity.Netcode;
using Y4NGZUpgrades;
using Y4NGZUpgrades.Weapons;

namespace BetterArmory
{
    /// <summary>
    /// Better Armory's host save identity exchange, the transport for
    /// <see cref="ArmoryHostSaveIdentity"/>. Named messages, not an RPC: an RPC on a plugin type is
    /// never weaved.
    ///
    /// <b>Two pairs.</b> Better Armory's own <see cref="RequestMessage"/>/<see cref="ReplyMessage"/>,
    /// and, in <see cref="ArmorySaveMode.Standalone"/> only, Y4NGZUpgrades' own
    /// <see cref="SaveIdentityNames.HostSaveRequestMessage"/>/<see cref="SaveIdentityNames.HostSaveIdentityMessage"/>
    /// with the same payloads as Y4NGZUpgrades' <c>HostSaveIdentity</c> (an empty request, a
    /// <c>FixedString64Bytes</c> reply, <c>ReliableFragmentedSequenced</c>), so a peer that runs
    /// Y4NGZUpgrades and one that runs Better Armory alone still exchange the host's identity.
    /// Standalone means no assembly named Y4NGZUpgrades is loaded, so nothing else owns those
    /// names; in Api and Unavailable they are never registered or sent. No assembly or manifest
    /// reference: only the same names on the wire.
    ///
    /// <b>Server.</b> Answers <see cref="RequestMessage"/> in every settled mode, so a host running
    /// both plugins still answers a client that runs Better Armory only, and, Standalone only,
    /// <see cref="SaveIdentityNames.HostSaveRequestMessage"/> with the same identity. The identity is the text
    /// after the last '#' of the host's own key: <c>SaveIdentityApi.GetCurrentSaveKey()</c> in
    /// <see cref="ArmorySaveMode.Api"/>, <see cref="ArmorySaveIdentity.TryGetCurrentOrSlot"/> in
    /// <see cref="ArmorySaveMode.Standalone"/>. Anything that is not a valid "N" GUID, and every
    /// answer in <see cref="ArmorySaveMode.Unavailable"/>, is sent as an empty identity.
    ///
    /// <b>Client.</b> Standalone only, and only on a joined remote client. Asks on both pairs on
    /// <c>ConnectClientToPlayerObject</c> and again on <c>ResetShip</c> (a crew wipe can recreate
    /// the host's file with a new identity), and from the <c>StartOfRound.Update</c> tick while it
    /// has no key, at the backoff <see cref="ArmoryHostSaveIdentity.MarkRequestSent"/> sets.
    /// </summary>
    internal static class ArmoryHostSaveIdentityNet
    {
        // Versioned names: a payload change bumps the suffix so an older build resolves no handler
        // instead of misreading bytes.
        internal const string RequestMessage = "BetterArmory_SaveIdentity_Request_v1";
        internal const string ReplyMessage = "BetterArmory_SaveIdentity_Reply_v1";

        // Registration latch for both pairs: see NamedMessageLatch.
        private static readonly NamedMessageLatch Latch = new NamedMessageLatch();

        internal static void RegisterHandlers()
        {
            ArmorySaveMode mode = ArmorySaveBridge.Mode;
            if (mode == ArmorySaveMode.NotSettled)
                return;

            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null)
                return;

            // A client only listens for the reply when it keeps its own identity; with Y4NGZUpgrades
            // installed, SaveIdentityApi negotiates the host key instead. So a client registers only
            // in Standalone, and a server registers Y4NGZUpgrades' request name only in Standalone:
            // in Api and Unavailable a Y4NGZUpgrades assembly may own it.
            bool server = manager.IsServer;
            bool standalone = mode == ArmorySaveMode.Standalone;
            if (!server && !standalone)
                return;

            if (!Latch.TryArm(messaging, manager.ShutdownInProgress))
                return;

            try
            {
                if (server)
                {
                    messaging.RegisterNamedMessageHandler(RequestMessage, OnRequestMessage);
                    if (standalone)
                        messaging.RegisterNamedMessageHandler(SaveIdentityNames.HostSaveRequestMessage, OnHostSaveRequestMessage);
                }
                else
                {
                    messaging.RegisterNamedMessageHandler(ReplyMessage, OnReplyMessage);
                    messaging.RegisterNamedMessageHandler(SaveIdentityNames.HostSaveIdentityMessage, OnHostSaveIdentityMessage);
                }

                Plugin.Log?.LogInfo("[BetterArmory] Save identity named-message handlers registered.");
            }
            catch (Exception e)
            {
                Latch.Disarm();
                Plugin.Log?.LogWarning($"[BetterArmory] Save identity handler registration failed: {e.Message}");
            }
        }

        /// <summary>Ask the host now, whether or not a key is already known.</summary>
        internal static void RequestIdentityFromHost()
        {
            if (!ArmorySaveBridge.IsStandalone || !ArmoryHostSaveIdentity.IsJoinedRemoteClient())
                return;

            SendRequest();
        }

        /// <summary>Per-frame retry while a joined Standalone client still has no host key.</summary>
        internal static void Tick()
        {
            if (!ArmorySaveBridge.IsStandalone
                || ArmoryHostSaveIdentity.Resolve(out _) != ArmoryHostSaveScope.Pending
                || !ArmoryHostSaveIdentity.IsRequestDue())
            {
                return;
            }

            SendRequest();
        }

        internal static void DisarmLatch()
        {
            Latch.Disarm();
        }

        /// <summary>Both requests, Better Armory's first. Its callers run in Standalone only, the
        /// one mode that may send Y4NGZUpgrades' name.</summary>
        private static void SendRequest()
        {
            ArmoryHostSaveIdentity.MarkRequestSent();
            RegisterHandlers();

            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || manager.IsServer || !manager.IsConnectedClient || manager.ShutdownInProgress)
                return;

            // A host with both plugins answers both, from the same save; a host running
            // Y4NGZUpgrades with an older Better Armory answers only the second.
            SendEmptyRequest(messaging, RequestMessage);
            SendEmptyRequest(messaging, SaveIdentityNames.HostSaveRequestMessage);
        }

        /// <summary>An empty request to the server, as Y4NGZUpgrades sends its own: a 1-byte
        /// writer with nothing written, <c>ReliableFragmentedSequenced</c>.</summary>
        private static void SendEmptyRequest(CustomMessagingManager messaging, string messageName)
        {
            try
            {
                using var writer = new FastBufferWriter(1, Allocator.Temp);
                messaging.SendNamedMessage(
                    messageName, NetworkManager.ServerClientId, writer,
                    NetworkDelivery.ReliableFragmentedSequenced);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[BetterArmory] Save identity request failed ({messageName}): {e.Message}");
            }
        }

        private static void OnRequestMessage(ulong senderId, FastBufferReader reader)
        {
            AnswerRequest(senderId, ReplyMessage);
        }

        /// <summary>Y4NGZUpgrades' request (registered in Standalone only): the same answer, on
        /// Y4NGZUpgrades' reply name.</summary>
        private static void OnHostSaveRequestMessage(ulong senderId, FastBufferReader reader)
        {
            AnswerRequest(senderId, SaveIdentityNames.HostSaveIdentityMessage);
        }

        /// <summary>The request carries no payload, so nothing is read from it.</summary>
        private static void AnswerRequest(ulong senderId, string replyMessage)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsServer || manager.ShutdownInProgress)
                return;

            try
            {
                // Always answer, even with an empty identity; the client keeps waiting on empty.
                string identity = TryGetReplyIdentity(out string resolved) ? resolved : string.Empty;

                using var writer = new FastBufferWriter(128, Allocator.Temp);
                writer.WriteValueSafe(new FixedString64Bytes(identity));
                manager.CustomMessagingManager.SendNamedMessage(
                    replyMessage, senderId, writer,
                    NetworkDelivery.ReliableFragmentedSequenced);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"[BetterArmory] Save identity request handler failed ({replyMessage}): {e}");
            }
        }

        private static void OnReplyMessage(ulong senderId, FastBufferReader reader)
        {
            HandleReply(senderId, reader, ArmoryHostIdentityChannel.BetterArmory);
        }

        /// <summary>Y4NGZUpgrades' reply (registered in Standalone only), checked like Better
        /// Armory's own.</summary>
        private static void OnHostSaveIdentityMessage(ulong senderId, FastBufferReader reader)
        {
            HandleReply(senderId, reader, ArmoryHostIdentityChannel.Upgrades);
        }

        private static void HandleReply(ulong senderId, FastBufferReader reader, ArmoryHostIdentityChannel channel)
        {
            NetworkManager manager = NetworkManager.Singleton;
            // A reply landing after Disconnect (shutdown still pending) must not re-apply a host key
            // the Disconnect postfix has just cleared.
            if (manager == null || manager.IsServer || manager.ShutdownInProgress
                || senderId != NetworkManager.ServerClientId)
            {
                return;
            }

            try
            {
                reader.ReadValueSafe(out FixedString64Bytes payload);
                string identity = payload.ToString()?.Trim();

                // The host has no identity to give (yet). Keep asking; ArmoryHostSaveIdentity.Resolve
                // warns once if none arrives.
                if (string.IsNullOrEmpty(identity))
                {
                    Plugin.Log?.LogDebug(
                        $"[BetterArmory.SaveIdentity] Host (client {senderId}) answered with an empty save identity on {channel}; asking again.");
                    return;
                }

                if (!ArmoryHostSaveIdentity.IsValidIdentity(identity))
                {
                    if (LogGate.Once($"BetterArmory.SaveIdentity.malformed:{channel}:{senderId}", LogScope.Round))
                    {
                        Plugin.Log?.LogWarning(
                            $"[BetterArmory] Ignoring malformed host save identity '{identity}'" +
                            (channel == ArmoryHostIdentityChannel.Upgrades ? $" on {SaveIdentityNames.HostSaveIdentityMessage}." : "."));
                    }

                    return;
                }

                ArmoryHostSaveIdentity.ApplyIdentity(identity, channel);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"[BetterArmory] Save identity reply handler failed: {e}");
            }
        }

        private static bool TryGetReplyIdentity(out string identity)
        {
            identity = null;
            string key;
            switch (ArmorySaveBridge.Mode)
            {
                case ArmorySaveMode.Api:
                    if (!ArmorySaveBridge.TryGetCurrentKey(out key))
                        return false;
                    break;
                case ArmorySaveMode.Standalone:
                    if (!ArmorySaveIdentity.TryGetCurrentOrSlot(out key))
                        return false;
                    break;
                default:
                    return false;
            }

            return ArmoryHostSaveIdentity.TryExtractIdentity(key, out identity);
        }
    }

    [HarmonyPatch]
    internal static class ArmoryHostSaveIdentityPatch
    {
        /// <summary>
        /// Runs on every peer. The host registers its responder here, before any client can join,
        /// and a Standalone client sends its first request.
        /// </summary>
        [HarmonyPatch(typeof(PlayerControllerB), "ConnectClientToPlayerObject")]
        [HarmonyPostfix]
        private static void AfterConnectClientToPlayerObject()
        {
            try
            {
                ArmoryHostSaveIdentityNet.RegisterHandlers();
                ArmoryHostSaveIdentityNet.RequestIdentityFromHost();
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"[BetterArmory] Save identity AfterConnectClientToPlayerObject: {e}");
            }
        }

        /// <summary>
        /// A crew wipe can delete and recreate the host's save file under a new identity. Ask again
        /// at once; the current key stays until a different valid identity arrives.
        /// </summary>
        internal static void OnRunReset()
        {
            try
            {
                ArmoryHostSaveIdentityNet.RegisterHandlers();
                ArmoryHostSaveIdentityNet.RequestIdentityFromHost();
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"[BetterArmory] Save identity AfterResetShip: {e}");
            }
        }

        [HarmonyPatch(typeof(StartOfRound), "Update")]
        [HarmonyPostfix]
        private static void AfterStartOfRoundUpdate()
        {
            ArmoryHostSaveIdentityNet.Tick();
        }

        /// <summary>Session start: a new lobby begins on this player's own Better Armory settings with
        /// no wait, even when the last Disconnect was missed, and with no host key, no cached identity
        /// and fresh retry and warning timers. The settings go first, as on Disconnect.</summary>
        [HarmonyPatch(typeof(StartOfRound), nameof(StartOfRound.Awake))]
        [HarmonyPostfix]
        private static void AfterStartOfRoundAwake()
        {
            ArmoryHostSettingsNet.Reset();
            try
            {
                ArmorySaveLifecycle.OnSessionStart(ArmorySaveBridge.IsStandalone);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"[BetterArmory] Save identity AfterStartOfRoundAwake: {e}");
            }
        }

        /// <summary>
        /// Leaving a lobby. One method runs every step, so their order never depends on the order of
        /// the Disconnected subscribers: the host's settings go first (back to this player's own, while
        /// the lobby save is still live), then the host scope and the latch, then (Standalone) the
        /// pending identity is promoted into the file vanilla Disconnect has just saved, then the
        /// reserve session is dropped.
        /// </summary>
        internal static void OnDisconnected()
        {
            ArmoryHostSettingsNet.Reset();
            ArmoryHostSaveIdentityNet.DisarmLatch();
            ArmorySaveLifecycle.AfterDisconnect(ArmorySaveBridge.IsStandalone);
        }
    }
}
