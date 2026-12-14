using System;
using Unity.Collections;
using Unity.Netcode;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The Extinguisher's Blind message (#675, W7-X2): server to the victim's client only,
    /// <see cref="ExtinguisherRules.BlindMessage"/>, ReliableSequenced, payload
    /// <c>ulong victimClientId, float expiryServerTime</c> (<see cref="ExtinguisherRules.BlindPayloadBytes"/>,
    /// little-endian through <see cref="ExtinguisherRules.EncodeBlindPayload"/> and
    /// <see cref="ExtinguisherRules.TryDecodeBlindPayload"/>). No RPCs and no NetworkVariables, for the
    /// reason <see cref="Y4NGZWeaponNet"/> gives: nothing in this assembly is weaved.
    ///
    /// The victim id is the player's <c>actualClientId</c> (never <c>playerClientId</c>, #390). The
    /// host never messages itself: when it is the victim, <see cref="ExtinguisherBlind.HostMark"/>
    /// applies the blind directly. A receiver takes the message from the server only and ignores it on
    /// the server; a payload of the wrong length, a non-finite expiry or another client's id is
    /// dropped. There is no stop message: the blind ends on its own expiry, or locally on death, loss
    /// of control and every reset.
    /// </summary>
    internal static class ExtinguisherBlindNet
    {
        private const string LogPrefix = "[Extinguisher] ";

        private static readonly WeaponMessageChannel Channel =
            new WeaponMessageChannel("BetterArmory.ExtinguisherBlindNet", LogPrefix, "malformed {0} message");

        // One block each way, reused, so neither a send nor a receive allocates a payload array.
        private static readonly byte[] SendBlock = new byte[ExtinguisherRules.BlindPayloadBytes];
        private static readonly byte[] ReceiveBlock = new byte[ExtinguisherRules.BlindPayloadBytes];

        /// <summary>Idempotent; chained from <see cref="Y4NGZWeaponNet.RegisterHandlers"/> like
        /// <see cref="ExtinguisherSlowNet.RegisterHandlers"/>, so the blind binds at every hook the
        /// weapon messages do.</summary>
        internal static void RegisterHandlers(CustomMessagingManager messaging)
        {
            Channel.Register(messaging, "blind message handler registration failed: ", messaging =>
            {
                messaging.RegisterNamedMessageHandler(ExtinguisherRules.BlindMessage, OnBlindMessage);
                Plugin.Log?.LogInfo(LogPrefix + "blind named-message handler registered.");
            });
        }

        /// <summary>Disconnect: disarm the latch so the next session re-registers.</summary>
        internal static void Reset() => Channel.Reset();

        /// <summary>
        /// Server only. Tell <paramref name="victimClientId"/> (the victim's <c>actualClientId</c>)
        /// that it is blinded until <paramref name="expiryServerTime"/> (server clock). Nothing goes
        /// to the host itself or to a client that is not connected.
        /// </summary>
        internal static void Send(ulong victimClientId, float expiryServerTime, ExtinguisherVec3 sourceWorld)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer)
                return;
            if (victimClientId == manager.LocalClientId || !manager.ConnectedClients.ContainsKey(victimClientId))
                return;
            if (!ExtinguisherRules.EncodeBlindPayload(SendBlock, victimClientId, expiryServerTime, sourceWorld))
                return;

            var writer = new FastBufferWriter(ExtinguisherRules.BlindPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteBytesSafe(SendBlock, ExtinguisherRules.BlindPayloadBytes);
                if (!Channel.HasExpectedSize(writer, ExtinguisherRules.BlindPayloadBytes, "blind"))
                    return;
                messaging.SendNamedMessage(ExtinguisherRules.BlindMessage, victimClientId, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.ExtinguisherBlindNet.send", 30))
                    Plugin.Log?.LogWarning(LogPrefix + "blind to client " + victimClientId + " failed: " + e.Message);
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnBlindMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                if (Channel.RejectsSender(senderClientId, "blind"))
                    return;

                // The host applies its own blind directly and never messages itself.
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer)
                    return;

                int length = reader.Length - reader.Position;
                if (length != ExtinguisherRules.BlindPayloadBytes)
                {
                    Channel.LogMalformed("blind", senderClientId, "payload is " + length + " bytes, expected " + ExtinguisherRules.BlindPayloadBytes);
                    return;
                }

                byte[] block = ReceiveBlock;
                reader.ReadBytesSafe(ref block, length);
                if (!ExtinguisherRules.TryDecodeBlindPayload(
                        block, length, out ulong victimClientId, out float expiryServerTime, out ExtinguisherVec3 sourceWorld))
                {
                    Channel.LogMalformed("blind", senderClientId, "non-finite expiry or source position");
                    return;
                }

                if (victimClientId != manager.LocalClientId)
                {
                    Channel.LogMalformed("blind", senderClientId, "victim " + victimClientId + " is not this client " + manager.LocalClientId);
                    return;
                }

                ExtinguisherBlind.VictimApply(
                    expiryServerTime, new UnityEngine.Vector3(sourceWorld.X, sourceWorld.Y, sourceWorld.Z));
            }
            catch (Exception e)
            {
                Channel.LogMalformed("blind", senderClientId, e.Message);
            }
        }
    }
}
