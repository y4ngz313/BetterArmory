using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Replicates Cryo Grenade detonations, late-join ice patch snapshots, fire-melt removals,
    /// and universal procedural frozen-monster shatters across all peers.
    /// </summary>
    internal static class CryoNet
    {
        private const string LogPrefix = "[Cryo] ";

        private static readonly WeaponMessageChannel Channel =
            new WeaponMessageChannel("BetterArmory.CryoNet", LogPrefix, "malformed {0} message");

        private static readonly byte[] PatchBlock = new byte[CryoGrenadeRules.PatchPayloadBytes];
        private static readonly byte[] ShatterBlock = new byte[CryoGrenadeRules.ShatterPayloadBytes];
        private static readonly byte[] SnapshotBlock =
            new byte[SnapshotWire.BufferBytes(CryoGrenadeRules.MaxSnapshotPatches, CryoGrenadeRules.PatchPayloadBytes)];
        private static readonly List<CryoPatchRecord> SnapshotBuffer = new List<CryoPatchRecord>();
        private static readonly SnapshotRecordEncoder<CryoPatchRecord> EncodeSnapshotPatch = CryoGrenadeRules.EncodeSnapshotPatch;
        private static readonly SnapshotRequestGate SnapshotRequests = new SnapshotRequestGate();

        internal static void RegisterHandlers(CustomMessagingManager messaging)
        {
            Channel.Register(messaging, "cryo handler registration failed: ", m =>
            {
                m.RegisterNamedMessageHandler(CryoGrenadeRules.DetonateMessage, OnDetonateMessage);
                m.RegisterNamedMessageHandler(CryoGrenadeRules.SnapshotRequestMessage, OnSnapshotRequest);
                m.RegisterNamedMessageHandler(CryoGrenadeRules.SnapshotMessage, OnSnapshotMessage);
                m.RegisterNamedMessageHandler(CryoGrenadeRules.PatchMeltMessage, OnPatchMeltMessage);
                m.RegisterNamedMessageHandler(CryoGrenadeRules.ShatterMessage, OnShatterMessage);
                Plugin.Log?.LogInfo(LogPrefix + "cryo named-message handlers registered.");
            });
        }

        internal static void Reset()
        {
            Channel.Reset();
            SnapshotRequests.Clear();
        }

        internal static void PublishDetonate(in CryoPatchRecord record, float remaining)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer)
                return;
            if (!CryoGrenadeRules.EncodePatch(PatchBlock, 0, in record, remaining))
                return;

            var writer = new FastBufferWriter(CryoGrenadeRules.PatchPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteBytesSafe(PatchBlock, CryoGrenadeRules.PatchPayloadBytes);
                messaging.SendNamedMessageToAll(
                    CryoGrenadeRules.DetonateMessage, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.CryoNet.detonate", 30))
                    Plugin.Log?.LogWarning(LogPrefix + "detonate publish failed: " + e.Message);
            }
            finally
            {
                writer.Dispose();
            }
        }

        internal static void PublishPatchMelt(uint patchId)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer || patchId == 0u)
                return;

            var writer = new FastBufferWriter(CryoGrenadeRules.MeltPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(patchId);
                messaging.SendNamedMessageToAll(
                    CryoGrenadeRules.PatchMeltMessage, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.CryoNet.melt", 30))
                    Plugin.Log?.LogWarning(LogPrefix + "patch melt publish failed: " + e.Message);
            }
            finally
            {
                writer.Dispose();
            }
        }

        internal static void PublishShatter(in CryoShatterRecord record)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer)
                return;
            if (!CryoGrenadeRules.EncodeShatter(ShatterBlock, 0, in record))
                return;

            var writer = new FastBufferWriter(CryoGrenadeRules.ShatterPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteBytesSafe(ShatterBlock, CryoGrenadeRules.ShatterPayloadBytes);
                messaging.SendNamedMessageToAll(
                    CryoGrenadeRules.ShatterMessage, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.CryoNet.shatter", 30))
                    Plugin.Log?.LogWarning(LogPrefix + "shatter publish failed: " + e.Message);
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
                    CryoGrenadeRules.SnapshotRequestMessage,
                    NetworkManager.ServerClientId,
                    writer,
                    NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.CryoNet.req", 30))
                    Plugin.Log?.LogWarning(LogPrefix + "snapshot request failed: " + e.Message);
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnDetonateMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                if (Channel.RejectsSender(senderClientId, "cryo-detonate"))
                    return;
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer)
                    return;

                int remaining = reader.Length - reader.Position;
                if (remaining != CryoGrenadeRules.PatchPayloadBytes)
                    return;
                byte[] buf = PatchBlock;
                reader.ReadBytesSafe(ref buf, remaining);
                if (!CryoGrenadeRules.TryDecodePatch(buf, 0, remaining, Time.time, out CryoPatchRecord rec, out float rem))
                    return;

                CryoIcePools.OnRemoteDetonate(in rec, rem);
            }
            catch (Exception e)
            {
                Channel.LogMalformed("cryo-detonate", senderClientId, e.Message);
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

            CryoIcePools.CollectSnapshot(SnapshotBuffer);
            int bytes = SnapshotWire.Pack(
                SnapshotBuffer, CryoGrenadeRules.MaxSnapshotPatches, CryoGrenadeRules.PatchPayloadBytes,
                SnapshotBlock, EncodeSnapshotPatch);
            SnapshotBuffer.Clear();
            if (bytes <= sizeof(ushort))
                return;

            var writer = new FastBufferWriter(bytes, Allocator.Temp);
            try
            {
                writer.WriteBytesSafe(SnapshotBlock, bytes);
                messaging.SendNamedMessage(
                    CryoGrenadeRules.SnapshotMessage, senderClientId, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.CryoNet.snap", 30))
                    Plugin.Log?.LogWarning(LogPrefix + "snapshot send failed: " + e.Message);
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
                if (Channel.RejectsSender(senderClientId, "cryo-snapshot"))
                    return;
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer)
                    return;

                reader.ReadValueSafe(out ushort count);
                if (count > CryoGrenadeRules.MaxSnapshotPatches)
                    return;
                int expected = count * CryoGrenadeRules.PatchPayloadBytes;
                if (reader.Length - reader.Position != expected)
                    return;

                byte[] buf = PatchBlock;
                for (int i = 0; i < count; i++)
                {
                    reader.ReadBytesSafe(ref buf, CryoGrenadeRules.PatchPayloadBytes);
                    if (CryoGrenadeRules.TryDecodePatch(buf, 0, CryoGrenadeRules.PatchPayloadBytes, Time.time, out CryoPatchRecord rec, out float rem))
                        CryoIcePools.OnSnapshotPatch(in rec, rem);
                }
            }
            catch (Exception e)
            {
                Channel.LogMalformed("cryo-snapshot", senderClientId, e.Message);
            }
        }

        private static void OnPatchMeltMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                if (Channel.RejectsSender(senderClientId, "cryo-melt"))
                    return;
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer)
                    return;

                reader.ReadValueSafe(out uint patchId);
                CryoIcePools.OnRemotePatchMelted(patchId);
            }
            catch (Exception e)
            {
                Channel.LogMalformed("cryo-melt", senderClientId, e.Message);
            }
        }

        private static void OnShatterMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                if (Channel.RejectsSender(senderClientId, "cryo-shatter"))
                    return;
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer)
                    return;

                int remaining = reader.Length - reader.Position;
                if (remaining != CryoGrenadeRules.ShatterPayloadBytes)
                    return;
                byte[] buf = ShatterBlock;
                reader.ReadBytesSafe(ref buf, remaining);
                if (!CryoGrenadeRules.TryDecodeShatter(buf, 0, remaining, out CryoShatterRecord rec))
                    return;

                CryoShatterEffect.ApplyReplicated(in rec);
            }
            catch (Exception e)
            {
                Channel.LogMalformed("cryo-shatter", senderClientId, e.Message);
            }
        }
    }
}
