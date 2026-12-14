using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Named-message replication for charred monster corpses: live broadcast from host to all clients
    /// plus late-join snapshot request/response. No RPCs or NetworkVariables (unweaved plugin assembly).
    /// </summary>
    internal static class FireCharredEnemyNet
    {
        private const string LogPrefix = "[FireChar] ";

        private static readonly WeaponMessageChannel Channel =
            new WeaponMessageChannel("BetterArmory.FireCharredEnemyNet", LogPrefix, "malformed {0} message");

        private static readonly byte[] SingleSendBlock = new byte[FireCharredEnemyRules.RecordPayloadBytes];
        private static readonly byte[] SingleReceiveBlock = new byte[FireCharredEnemyRules.RecordPayloadBytes];
        private static readonly byte[] SnapshotBlock = new byte[SnapshotWire.BufferBytes(
            FireCharredEnemyRules.MaxSnapshotRecords, FireCharredEnemyRules.RecordPayloadBytes)];
        private static readonly List<CharredEnemyRecord> SnapshotBuffer = new List<CharredEnemyRecord>();
        private static readonly SnapshotRecordEncoder<CharredEnemyRecord> EncodeRecord = FireCharredEnemyRules.EncodeRecord;
        private static readonly SnapshotRequestGate SnapshotRequests = new SnapshotRequestGate();

        internal static void RegisterHandlers(CustomMessagingManager messaging)
        {
            Channel.Register(messaging, "charred-enemy handler registration failed: ", m =>
            {
                m.RegisterNamedMessageHandler(FireCharredEnemyRules.CharredMessage, OnCharredMessage);
                m.RegisterNamedMessageHandler(FireCharredEnemyRules.SnapshotRequestMessage, OnSnapshotRequestMessage);
                m.RegisterNamedMessageHandler(FireCharredEnemyRules.SnapshotMessage, OnSnapshotMessage);
                Plugin.Log?.LogInfo(LogPrefix + "charred-enemy named-message handlers registered.");
            });
        }

        internal static void Reset()
        {
            Channel.Reset();
            SnapshotRequests.Clear();
        }

        internal static void BroadcastCharred(in CharredEnemyRecord record)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer)
                return;
            if (!FireCharredEnemyRules.EncodeRecord(SingleSendBlock, 0, in record))
                return;

            var writer = new FastBufferWriter(FireCharredEnemyRules.RecordPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteBytesSafe(SingleSendBlock, FireCharredEnemyRules.RecordPayloadBytes);
                if (!Channel.HasExpectedSize(writer, FireCharredEnemyRules.RecordPayloadBytes, "charred-enemy"))
                    return;
                messaging.SendNamedMessageToAll(
                    FireCharredEnemyRules.CharredMessage, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.FireCharredEnemyNet.broadcast", 30))
                    Plugin.Log?.LogWarning(LogPrefix + "charred-enemy broadcast failed: " + e.Message);
            }
            finally
            {
                writer.Dispose();
            }
        }

        internal static void RequestSnapshotFromHost()
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || manager.IsServer || !manager.IsListening || manager.CustomMessagingManager == null)
                return;

            var writer = new FastBufferWriter(sizeof(byte), Allocator.Temp);
            try
            {
                writer.WriteValueSafe((byte)0);
                manager.CustomMessagingManager.SendNamedMessage(
                    FireCharredEnemyRules.SnapshotRequestMessage,
                    NetworkManager.ServerClientId,
                    writer,
                    NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.FireCharredEnemyNet.req", 30))
                    Plugin.Log?.LogWarning(LogPrefix + "charred-enemy snapshot request failed: " + e.Message);
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnCharredMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                if (Channel.RejectsSender(senderClientId, "charred-enemy"))
                    return;
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer)
                    return;

                int remaining = reader.Length - reader.Position;
                if (remaining != FireCharredEnemyRules.RecordPayloadBytes)
                {
                    Channel.LogMalformed("charred-enemy", senderClientId,
                        "payload is " + remaining + " bytes, expected " + FireCharredEnemyRules.RecordPayloadBytes);
                    return;
                }

                byte[] block = SingleReceiveBlock;
                reader.ReadBytesSafe(ref block, remaining);
                if (!FireCharredEnemyRules.TryDecodeRecord(block, 0, remaining, out CharredEnemyRecord record))
                {
                    Channel.LogMalformed("charred-enemy", senderClientId, "invalid record fields");
                    return;
                }

                FireCharredEnemy.ApplyReplicated(in record);
            }
            catch (Exception e)
            {
                Channel.LogMalformed("charred-enemy", senderClientId, e.Message);
            }
        }

        private static void OnSnapshotRequestMessage(ulong senderClientId, FastBufferReader reader)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer || senderClientId == NetworkManager.ServerClientId)
                return;
            if (!manager.ConnectedClients.ContainsKey(senderClientId)
                || !SnapshotRequests.TryAccept(senderClientId, Time.unscaledTime))
                return;

            FireCharredEnemy.CollectForJoin(SnapshotBuffer);
            int bytes = SnapshotWire.Pack(
                SnapshotBuffer, FireCharredEnemyRules.MaxSnapshotRecords, FireCharredEnemyRules.RecordPayloadBytes,
                SnapshotBlock, EncodeRecord);
            SnapshotBuffer.Clear();
            if (bytes <= sizeof(ushort))
                return;

            var writer = new FastBufferWriter(bytes, Allocator.Temp);
            try
            {
                writer.WriteBytesSafe(SnapshotBlock, bytes);
                messaging.SendNamedMessage(
                    FireCharredEnemyRules.SnapshotMessage, senderClientId, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.FireCharredEnemyNet.snapshot", 30))
                    Plugin.Log?.LogWarning(LogPrefix + "snapshot to client " + senderClientId + " failed: " + e.Message);
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnSnapshotMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                if (Channel.RejectsSender(senderClientId, "charred-snapshot"))
                    return;
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer)
                    return;

                reader.ReadValueSafe(out ushort count);
                if (count > FireCharredEnemyRules.MaxSnapshotRecords)
                {
                    Channel.LogMalformed("charred-snapshot", senderClientId, "count " + count + " exceeds max");
                    return;
                }

                int expectedBytes = count * FireCharredEnemyRules.RecordPayloadBytes;
                int remaining = reader.Length - reader.Position;
                if (remaining != expectedBytes)
                {
                    Channel.LogMalformed("charred-snapshot", senderClientId,
                        "payload is " + remaining + " bytes, expected " + expectedBytes);
                    return;
                }

                byte[] block = SingleReceiveBlock;
                for (int i = 0; i < count; i++)
                {
                    reader.ReadBytesSafe(ref block, FireCharredEnemyRules.RecordPayloadBytes);
                    if (FireCharredEnemyRules.TryDecodeRecord(block, 0, FireCharredEnemyRules.RecordPayloadBytes, out CharredEnemyRecord record))
                        FireCharredEnemy.ApplyReplicated(in record);
                }
            }
            catch (Exception e)
            {
                Channel.LogMalformed("charred-snapshot", senderClientId, e.Message);
            }
        }
    }
}
