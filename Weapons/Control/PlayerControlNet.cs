using System;
using Unity.Collections;
using Unity.Netcode;

namespace Y4NGZUpgrades.Weapons.Control
{
    /// <summary>
    /// Replicates player crowd-control state (Cryo Freeze, Ice Patch Slip, Net Snare) from host to all
    /// peers so the victim enforces movement constraints + visor effects and every remote teammate sees
    /// the ice shell or draped net. Also carries the victim owner's net break-free claim back to the host.
    /// </summary>
    internal static class PlayerControlNet
    {
        private const string LogPrefix = "[Control] ";

        private static readonly WeaponMessageChannel Channel =
            new WeaponMessageChannel("BetterArmory.PlayerControlNet", LogPrefix, "malformed {0} message");

        private static readonly byte[] StateSend = new byte[ControlRules.StatePayloadBytes];
        private static readonly byte[] StateRecv = new byte[ControlRules.StatePayloadBytes];
        private static readonly byte[] ClearSend = new byte[ControlRules.ClearPayloadBytes];
        private static readonly byte[] ClearRecv = new byte[ControlRules.ClearPayloadBytes];

        internal static void RegisterHandlers(CustomMessagingManager messaging)
        {
            Channel.Register(messaging, "player-control handler registration failed: ", m =>
            {
                m.RegisterNamedMessageHandler(ControlRules.PlayerStateMessage, OnPlayerStateMessage);
                m.RegisterNamedMessageHandler(ControlRules.PlayerClearMessage, OnPlayerClearMessage);
                m.RegisterNamedMessageHandler(ControlRules.PlayerBreakFreeMessage, OnPlayerBreakFreeMessage);
                Plugin.Log?.LogInfo(LogPrefix + "player-control named-message handlers registered.");
            });
        }

        internal static void Reset() => Channel.Reset();

        internal static void BroadcastState(
            ulong victimClientId, ControlEffectKind kind, float moveMult, float param, float expiryServerTime)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer)
                return;
            if (!ControlRules.EncodeState(StateSend, victimClientId, kind, moveMult, param, expiryServerTime))
                return;

            var writer = new FastBufferWriter(ControlRules.StatePayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteBytesSafe(StateSend, ControlRules.StatePayloadBytes);
                if (!Channel.HasExpectedSize(writer, ControlRules.StatePayloadBytes, "player-control-state"))
                    return;
                messaging.SendNamedMessageToAll(
                    ControlRules.PlayerStateMessage, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.PlayerControlNet.state", 30))
                    Plugin.Log?.LogWarning(LogPrefix + "player control broadcast failed: " + e.Message);
            }
            finally
            {
                writer.Dispose();
            }
        }

        internal static void BroadcastClear(ulong victimClientId, ControlEffectKind kind)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer)
                return;
            if (!ControlRules.EncodeClear(ClearSend, victimClientId, kind))
                return;

            var writer = new FastBufferWriter(ControlRules.ClearPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteBytesSafe(ClearSend, ControlRules.ClearPayloadBytes);
                if (!Channel.HasExpectedSize(writer, ControlRules.ClearPayloadBytes, "player-control-clear"))
                    return;
                messaging.SendNamedMessageToAll(
                    ControlRules.PlayerClearMessage, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.PlayerControlNet.clear", 30))
                    Plugin.Log?.LogWarning(LogPrefix + "player control clear broadcast failed: " + e.Message);
            }
            finally
            {
                writer.Dispose();
            }
        }

        /// <summary>Client victim to host: finished struggling free from a Net Snare.</summary>
        internal static void SendBreakFreeToHost(ulong victimClientId, ControlEffectKind kind)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || manager.IsServer)
                return;
            if (!ControlRules.EncodeClear(ClearSend, victimClientId, kind))
                return;

            var writer = new FastBufferWriter(ControlRules.ClearPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteBytesSafe(ClearSend, ControlRules.ClearPayloadBytes);
                messaging.SendNamedMessage(
                    ControlRules.PlayerBreakFreeMessage,
                    NetworkManager.ServerClientId,
                    writer,
                    NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.PlayerControlNet.break", 30))
                    Plugin.Log?.LogWarning(LogPrefix + "player break-free send failed: " + e.Message);
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnPlayerStateMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                if (Channel.RejectsSender(senderClientId, "player-control-state"))
                    return;
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer)
                    return;

                int remaining = reader.Length - reader.Position;
                if (remaining != ControlRules.StatePayloadBytes)
                {
                    Channel.LogMalformed("player-control-state", senderClientId, "wrong length " + remaining);
                    return;
                }

                byte[] buf = StateRecv;
                reader.ReadBytesSafe(ref buf, remaining);
                if (!ControlRules.TryDecodeState(buf, remaining,
                        out ulong victimId, out ControlEffectKind kind, out float moveMult, out float param, out float expiry))
                {
                    Channel.LogMalformed("player-control-state", senderClientId, "invalid fields");
                    return;
                }

                PlayerControlEffects.PeerApply(victimId, kind, moveMult, param, expiry);
            }
            catch (Exception e)
            {
                Channel.LogMalformed("player-control-state", senderClientId, e.Message);
            }
        }

        private static void OnPlayerClearMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                if (Channel.RejectsSender(senderClientId, "player-control-clear"))
                    return;
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer)
                    return;

                int remaining = reader.Length - reader.Position;
                if (remaining != ControlRules.ClearPayloadBytes)
                {
                    Channel.LogMalformed("player-control-clear", senderClientId, "wrong length " + remaining);
                    return;
                }

                byte[] buf = ClearRecv;
                reader.ReadBytesSafe(ref buf, remaining);
                if (!ControlRules.TryDecodeClear(buf, remaining, out ulong victimId, out ControlEffectKind kind))
                {
                    Channel.LogMalformed("player-control-clear", senderClientId, "invalid fields");
                    return;
                }

                PlayerControlEffects.PeerClear(victimId, kind);
            }
            catch (Exception e)
            {
                Channel.LogMalformed("player-control-clear", senderClientId, e.Message);
            }
        }

        private static void OnPlayerBreakFreeMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || !manager.IsServer)
                    return;

                int remaining = reader.Length - reader.Position;
                if (remaining != ControlRules.ClearPayloadBytes)
                    return;

                byte[] buf = ClearRecv;
                reader.ReadBytesSafe(ref buf, remaining);
                if (!ControlRules.TryDecodeClear(buf, remaining, out ulong victimId, out ControlEffectKind kind))
                    return;

                // Only the trapped player's own client may claim NetSnare break-free.
                if (victimId != senderClientId || kind != ControlEffectKind.NetSnare)
                    return;

                PlayerControlEffects.HostClearByClientId(victimId, kind);
            }
            catch (Exception e)
            {
                Channel.LogMalformed("player-break-free", senderClientId, e.Message);
            }
        }
    }
}
