using System;
using Unity.Collections;
using Unity.Netcode;

namespace Y4NGZUpgrades.Weapons.Control
{
    /// <summary>
    /// Host-to-all named messages for enemy crowd control (Cryo Freeze, Net Snare, Ice Floor Slow).
    /// Broadcasting to all peers ensures AI ownership transfers never lose control state and every
    /// client animates frozen/netted creatures in lockstep.
    /// </summary>
    internal static class EnemyControlNet
    {
        private const string LogPrefix = "[Control] ";

        private static readonly WeaponMessageChannel Channel =
            new WeaponMessageChannel("BetterArmory.EnemyControlNet", LogPrefix, "malformed {0} message");

        private static readonly byte[] StateSend = new byte[ControlRules.StatePayloadBytes];
        private static readonly byte[] StateRecv = new byte[ControlRules.StatePayloadBytes];
        private static readonly byte[] ClearSend = new byte[ControlRules.ClearPayloadBytes];
        private static readonly byte[] ClearRecv = new byte[ControlRules.ClearPayloadBytes];

        internal static void RegisterHandlers(CustomMessagingManager messaging)
        {
            Channel.Register(messaging, "enemy-control handler registration failed: ", m =>
            {
                m.RegisterNamedMessageHandler(ControlRules.EnemyStateMessage, OnEnemyStateMessage);
                m.RegisterNamedMessageHandler(ControlRules.EnemyClearMessage, OnEnemyClearMessage);
                Plugin.Log?.LogInfo(LogPrefix + "enemy-control named-message handlers registered.");
            });
        }

        internal static void Reset() => Channel.Reset();

        internal static void BroadcastState(
            ulong enemyId, ControlEffectKind kind, float moveMult, float animMult, float expiryServerTime)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer)
                return;
            if (!ControlRules.EncodeState(StateSend, enemyId, kind, moveMult, animMult, expiryServerTime))
                return;

            var writer = new FastBufferWriter(ControlRules.StatePayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteBytesSafe(StateSend, ControlRules.StatePayloadBytes);
                if (!Channel.HasExpectedSize(writer, ControlRules.StatePayloadBytes, "enemy-control-state"))
                    return;
                messaging.SendNamedMessageToAll(
                    ControlRules.EnemyStateMessage, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.EnemyControlNet.state", 30))
                    Plugin.Log?.LogWarning(LogPrefix + "enemy control broadcast failed: " + e.Message);
            }
            finally
            {
                writer.Dispose();
            }
        }

        internal static void BroadcastClear(ulong enemyId, ControlEffectKind kind)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer)
                return;
            if (!ControlRules.EncodeClear(ClearSend, enemyId, kind))
                return;

            var writer = new FastBufferWriter(ControlRules.ClearPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteBytesSafe(ClearSend, ControlRules.ClearPayloadBytes);
                if (!Channel.HasExpectedSize(writer, ControlRules.ClearPayloadBytes, "enemy-control-clear"))
                    return;
                messaging.SendNamedMessageToAll(
                    ControlRules.EnemyClearMessage, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.EnemyControlNet.clear", 30))
                    Plugin.Log?.LogWarning(LogPrefix + "enemy control clear broadcast failed: " + e.Message);
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnEnemyStateMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                if (Channel.RejectsSender(senderClientId, "enemy-control-state"))
                    return;
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer)
                    return;

                int remaining = reader.Length - reader.Position;
                if (remaining != ControlRules.StatePayloadBytes)
                {
                    Channel.LogMalformed("enemy-control-state", senderClientId, "wrong length " + remaining);
                    return;
                }

                byte[] buf = StateRecv;
                reader.ReadBytesSafe(ref buf, remaining);
                if (!ControlRules.TryDecodeState(buf, remaining,
                        out ulong enemyId, out ControlEffectKind kind, out float moveMult, out float animMult, out float expiry))
                {
                    Channel.LogMalformed("enemy-control-state", senderClientId, "invalid fields");
                    return;
                }

                EnemyControlEffects.PeerApply(enemyId, kind, moveMult, animMult, expiry);
            }
            catch (Exception e)
            {
                Channel.LogMalformed("enemy-control-state", senderClientId, e.Message);
            }
        }

        private static void OnEnemyClearMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                if (Channel.RejectsSender(senderClientId, "enemy-control-clear"))
                    return;
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer)
                    return;

                int remaining = reader.Length - reader.Position;
                if (remaining != ControlRules.ClearPayloadBytes)
                {
                    Channel.LogMalformed("enemy-control-clear", senderClientId, "wrong length " + remaining);
                    return;
                }

                byte[] buf = ClearRecv;
                reader.ReadBytesSafe(ref buf, remaining);
                if (!ControlRules.TryDecodeClear(buf, remaining, out ulong enemyId, out ControlEffectKind kind))
                {
                    Channel.LogMalformed("enemy-control-clear", senderClientId, "invalid fields");
                    return;
                }

                EnemyControlEffects.PeerClear(enemyId, kind);
            }
            catch (Exception e)
            {
                Channel.LogMalformed("enemy-control-clear", senderClientId, e.Message);
            }
        }
    }
}
