using System;
using Unity.Collections;
using Unity.Netcode;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The Extinguisher's Slow message (#675): server to one enemy's AI owner,
    /// <see cref="ExtinguisherRules.SlowMessage"/>, ReliableSequenced, payload
    /// <c>ulong enemyNetworkObjectId, float multiplier, float expiryServerTime</c>
    /// (<see cref="ExtinguisherRules.SlowPayloadBytes"/>). No RPCs and no NetworkVariables, for the
    /// reason <see cref="Y4NGZWeaponNet"/> gives: nothing in this assembly is weaved.
    ///
    /// The host never messages itself: when it owns the enemy's AI, <see cref="ExtinguisherSlow"/>
    /// applies the slow directly. A receiver takes the message from the server only and ignores it
    /// on the server; a payload that is short or carries a NaN or infinite float is dropped. The
    /// receiver need not own the enemy any more: its owner table drops the entry on the next frame
    /// when it does not, and the host re-sends to the new owner.
    /// </summary>
    internal static class ExtinguisherSlowNet
    {
        private const string LogPrefix = "[Extinguisher] ";

        private static readonly WeaponMessageChannel Channel =
            new WeaponMessageChannel("BetterArmory.ExtinguisherSlowNet", LogPrefix, "malformed {0} message");

        /// <summary>Idempotent; chained from <see cref="Y4NGZWeaponNet.RegisterHandlers"/> like
        /// <see cref="MeleeSwingNet.RegisterHandlers"/>, so the slow binds at every hook the weapon
        /// messages do.</summary>
        internal static void RegisterHandlers(CustomMessagingManager messaging)
        {
            Channel.Register(messaging, "slow message handler registration failed: ", messaging =>
            {
                messaging.RegisterNamedMessageHandler(ExtinguisherRules.SlowMessage, OnSlowMessage);
                Plugin.Log?.LogInfo(LogPrefix + "slow named-message handler registered.");
            });
        }

        /// <summary>Disconnect: disarm the latch so the next session re-registers.</summary>
        internal static void Reset() => Channel.Reset();

        /// <summary>
        /// Server only. Tell <paramref name="clientId"/>, the enemy's AI owner, to slow it by
        /// <paramref name="multiplier"/> until <paramref name="expiryServerTime"/> (server clock).
        /// Nothing goes to the host itself or to a client that is not connected.
        /// </summary>
        internal static void Send(ulong clientId, ulong enemyId, float multiplier, float expiryServerTime)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer)
                return;
            if (clientId == manager.LocalClientId || !manager.ConnectedClients.ContainsKey(clientId))
                return;

            var writer = new FastBufferWriter(ExtinguisherRules.SlowPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(enemyId);
                writer.WriteValueSafe(multiplier);
                writer.WriteValueSafe(expiryServerTime);
                if (!Channel.HasExpectedSize(writer, ExtinguisherRules.SlowPayloadBytes, "slow"))
                    return;
                messaging.SendNamedMessage(ExtinguisherRules.SlowMessage, clientId, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.ExtinguisherSlowNet.send", 30))
                    Plugin.Log?.LogWarning(LogPrefix + "slow to client " + clientId + " failed: " + e.Message);
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnSlowMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                if (Channel.RejectsSender(senderClientId, "slow"))
                    return;

                // The host applies its own slows directly and never messages itself.
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer)
                    return;

                if (!reader.TryBeginRead(ExtinguisherRules.SlowPayloadBytes))
                {
                    Channel.LogMalformed("slow", senderClientId, "payload shorter than " + ExtinguisherRules.SlowPayloadBytes + " bytes");
                    return;
                }

                reader.ReadValue(out ulong enemyId);
                reader.ReadValue(out float multiplier);
                reader.ReadValue(out float expiryServerTime);

                if (!ExtinguisherRules.IsFinite(multiplier) || !ExtinguisherRules.IsFinite(expiryServerTime))
                {
                    Channel.LogMalformed("slow", senderClientId, "non-finite value");
                    return;
                }

                ExtinguisherSlow.OwnerApply(enemyId, multiplier, expiryServerTime);
            }
            catch (Exception e)
            {
                Channel.LogMalformed("slow", senderClientId, e.Message);
            }
        }
    }
}
