using System;
using Unity.Collections;
using Unity.Netcode;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Broadcasts Extinguisher monster blind expiries from host to all clients
    /// (<see cref="ExtinguisherRules.MonsterBlindMessage"/>, 12 bytes) so both whichever peer
    /// owns the enemy's AI breaks line-of-sight and every peer displays the mist cloud on its head.
    /// </summary>
    internal static class ExtinguisherMonsterBlindNet
    {
        private const string LogPrefix = "[Extinguisher] ";

        private static readonly WeaponMessageChannel Channel =
            new WeaponMessageChannel("BetterArmory.ExtinguisherMonsterBlindNet", LogPrefix, "malformed {0} message");

        private static readonly byte[] SendBlock = new byte[ExtinguisherRules.MonsterBlindPayloadBytes];
        private static readonly byte[] ReceiveBlock = new byte[ExtinguisherRules.MonsterBlindPayloadBytes];

        internal static void RegisterHandlers(CustomMessagingManager messaging)
        {
            Channel.Register(messaging, "monster-blind handler registration failed: ", m =>
            {
                m.RegisterNamedMessageHandler(ExtinguisherRules.MonsterBlindMessage, OnMonsterBlindMessage);
                Plugin.Log?.LogInfo(LogPrefix + "monster-blind named-message handler registered.");
            });
        }

        internal static void Reset() => Channel.Reset();

        internal static void Broadcast(ulong enemyNetworkObjectId, float expiryServerTime)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer)
                return;
            if (!ExtinguisherRules.EncodeMonsterBlindPayload(SendBlock, enemyNetworkObjectId, expiryServerTime))
                return;

            var writer = new FastBufferWriter(ExtinguisherRules.MonsterBlindPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteBytesSafe(SendBlock, ExtinguisherRules.MonsterBlindPayloadBytes);
                if (!Channel.HasExpectedSize(writer, ExtinguisherRules.MonsterBlindPayloadBytes, "monster-blind"))
                    return;
                messaging.SendNamedMessageToAll(
                    ExtinguisherRules.MonsterBlindMessage, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.ExtinguisherMonsterBlindNet.send", 30))
                    Plugin.Log?.LogWarning(LogPrefix + "monster-blind broadcast failed: " + e.Message);
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnMonsterBlindMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                if (Channel.RejectsSender(senderClientId, "monster-blind"))
                    return;
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer)
                    return;

                int length = reader.Length - reader.Position;
                if (length != ExtinguisherRules.MonsterBlindPayloadBytes)
                {
                    Channel.LogMalformed("monster-blind", senderClientId,
                        "payload is " + length + " bytes, expected " + ExtinguisherRules.MonsterBlindPayloadBytes);
                    return;
                }

                byte[] block = ReceiveBlock;
                reader.ReadBytesSafe(ref block, length);
                if (!ExtinguisherRules.TryDecodeMonsterBlindPayload(block, length, out ulong enemyId, out float expiryServerTime))
                {
                    Channel.LogMalformed("monster-blind", senderClientId, "non-finite expiry or zero enemy id");
                    return;
                }

                ExtinguisherMonsterBlind.PeerApply(enemyId, expiryServerTime);
            }
            catch (Exception e)
            {
                Channel.LogMalformed("monster-blind", senderClientId, e.Message);
            }
        }
    }
}
