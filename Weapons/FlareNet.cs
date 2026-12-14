using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Replicates settled permanent Road Flares across all peers and provides a late-join snapshot.
    /// </summary>
    internal static class FlareNet
    {
        private const string LogPrefix = "[Flare] ";

        private static readonly WeaponMessageChannel Channel =
            new WeaponMessageChannel("BetterArmory.FlareNet", LogPrefix, "malformed {0} message");

        private static readonly byte[] SendBlock = new byte[FlareRules.RecordPayloadBytes];
        private static readonly byte[] RecvBlock = new byte[FlareRules.RecordPayloadBytes];
        private static readonly byte[] SnapshotBlock =
            new byte[SnapshotWire.BufferBytes(FlareRules.MaxActiveFlares, FlareRules.RecordPayloadBytes)];
        private static readonly List<FlareRecord> SnapshotBuffer = new List<FlareRecord>();
        private static readonly SnapshotRecordEncoder<FlareRecord> EncodeRecord = FlareRules.EncodeRecord;
        private static readonly SnapshotRequestGate SnapshotRequests = new SnapshotRequestGate();

        internal static void RegisterHandlers(CustomMessagingManager messaging)
        {
            Channel.Register(messaging, "flare handler registration failed: ", m =>
            {
                m.RegisterNamedMessageHandler(FlareRules.SettleMessage, OnSettleMessage);
                m.RegisterNamedMessageHandler(FlareRules.SnapshotRequestMessage, OnSnapshotRequest);
                m.RegisterNamedMessageHandler(FlareRules.SnapshotMessage, OnSnapshotMessage);
                Plugin.Log?.LogInfo(LogPrefix + "flare named-message handlers registered.");
            });
        }

        internal static void Reset()
        {
            Channel.Reset();
            SnapshotRequests.Clear();
        }

        internal static void PublishSettled(in FlareRecord record)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer)
                return;
            if (!FlareRules.EncodeRecord(SendBlock, 0, in record))
                return;

            var writer = new FastBufferWriter(FlareRules.RecordPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteBytesSafe(SendBlock, FlareRules.RecordPayloadBytes);
                if (!Channel.HasExpectedSize(writer, FlareRules.RecordPayloadBytes, "flare-settle"))
                    return;
                messaging.SendNamedMessageToAll(
                    FlareRules.SettleMessage, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.FlareNet.settle", 30))
                    Plugin.Log?.LogWarning(LogPrefix + "flare settle broadcast failed: " + e.Message);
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
                    FlareRules.SnapshotRequestMessage,
                    NetworkManager.ServerClientId,
                    writer,
                    NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.FlareNet.req", 30))
                    Plugin.Log?.LogWarning(LogPrefix + "flare snapshot request failed: " + e.Message);
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnSettleMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                if (Channel.RejectsSender(senderClientId, "flare-settle"))
                    return;
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer)
                    return;

                int remaining = reader.Length - reader.Position;
                if (remaining != FlareRules.RecordPayloadBytes)
                {
                    Channel.LogMalformed("flare-settle", senderClientId, "wrong length " + remaining);
                    return;
                }

                byte[] buf = RecvBlock;
                reader.ReadBytesSafe(ref buf, remaining);
                if (!FlareRules.TryDecodeRecord(buf, 0, remaining, out FlareRecord record))
                {
                    Channel.LogMalformed("flare-settle", senderClientId, "invalid record");
                    return;
                }

                FlareWorldManager.OnRemoteSettled(in record);
            }
            catch (Exception e)
            {
                Channel.LogMalformed("flare-settle", senderClientId, e.Message);
            }
        }

        private static void OnSnapshotRequest(ulong senderClientId, FastBufferReader reader)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer || senderClientId == NetworkManager.ServerClientId)
                return;
            if (!manager.ConnectedClients.ContainsKey(senderClientId)
                || !SnapshotRequests.TryAccept(senderClientId, Time.unscaledTime))
                return;

            FlareWorldManager.CollectSnapshot(SnapshotBuffer);
            int bytes = SnapshotWire.Pack(
                SnapshotBuffer, FlareRules.MaxActiveFlares, FlareRules.RecordPayloadBytes, SnapshotBlock, EncodeRecord);
            SnapshotBuffer.Clear();
            if (bytes <= sizeof(ushort))
                return;

            var writer = new FastBufferWriter(bytes, Allocator.Temp);
            try
            {
                writer.WriteBytesSafe(SnapshotBlock, bytes);
                messaging.SendNamedMessage(
                    FlareRules.SnapshotMessage, senderClientId, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.FlareNet.snap", 30))
                    Plugin.Log?.LogWarning(LogPrefix + "flare snapshot send failed: " + e.Message);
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
                if (Channel.RejectsSender(senderClientId, "flare-snapshot"))
                    return;
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer)
                    return;

                reader.ReadValueSafe(out ushort count);
                if (count > FlareRules.MaxActiveFlares)
                    return;
                int expected = count * FlareRules.RecordPayloadBytes;
                if (reader.Length - reader.Position != expected)
                    return;

                byte[] buf = RecvBlock;
                for (int i = 0; i < count; i++)
                {
                    reader.ReadBytesSafe(ref buf, FlareRules.RecordPayloadBytes);
                    if (FlareRules.TryDecodeRecord(buf, 0, FlareRules.RecordPayloadBytes, out FlareRecord record))
                        FlareWorldManager.OnRemoteSettled(in record);
                }
            }
            catch (Exception e)
            {
                Channel.LogMalformed("flare-snapshot", senderClientId, e.Message);
            }
        }
    }
}
