using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The wall mount's three named messages; no RPC and no network prefab, so a peer without them keeps vanilla
    /// floor weapons.
    /// <b>State</b> (host to everyone, or to one late joiner): one mount's weapon, flags, size, pose row, position and
    /// yaw (<see cref="WallMountRules.EncodeState"/>). Clients take it from the server only; the host ignores its own
    /// loopback. A new flag bit keeps the name: an older peer rejects only the states that carry it
    /// (<see cref="WallMountFlags.Removed"/>).
    /// <b>Open</b> (client to host): the weapon id of the case whose hold the sender finished; the host judges it
    /// (<see cref="WallMountRuntime.HostRequestOpen"/>). A host's own request never travels.
    /// <b>Snapshot</b> (joiner to host): named messages are never replayed, so a client asks once, when its handlers
    /// arm, and the host answers it alone with a snapshot State per mount, at most once per client every two seconds.
    /// All are reliable sequenced; every receiver checks the payload length before reading.
    /// </summary>
    internal static class WallMountNet
    {
        // Versioned names: a payload change bumps the name, and a mismatched name resolves no handler.
        private const string StateMessage = "Y4NGZ_Armory_WallMountState_v1";
        private const string OpenMessage = "Y4NGZ_Armory_WallMountOpen_v1";
        private const string SnapshotMessage = "Y4NGZ_Armory_WallMountSnapshot_v1";
        private const string LogPrefix = "[WallMount] ";
        private const float LogIntervalSeconds = 2f;
        private const float SnapshotIntervalSeconds = 2f;

        private static readonly NamedMessageLatch Latch = new NamedMessageLatch();
        private static readonly Dictionary<ulong, float> NextSnapshotAt = new Dictionary<ulong, float>();
        private static byte[] _stateBuffer = new byte[WallMountRules.StatePayloadBytes];
        private static bool _snapshotOwed;
        private static float _nextMalformedLog;
        private static float _nextRejectedLog;
        private static float _nextSnapshotRateLog;

        /// <summary>Idempotent; called from <see cref="Y4NGZWeaponNet.RegisterHandlers"/>. A client that has just armed
        /// asks the host for its mounts once it is connected.</summary>
        internal static void RegisterHandlers(CustomMessagingManager messaging)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (messaging != null && manager != null && Latch.TryArm(messaging, manager.ShutdownInProgress))
            {
                try
                {
                    messaging.RegisterNamedMessageHandler(StateMessage, OnStateMessage);
                    messaging.RegisterNamedMessageHandler(OpenMessage, OnOpenMessage);
                    messaging.RegisterNamedMessageHandler(SnapshotMessage, OnSnapshotMessage);
                    _snapshotOwed = !manager.IsServer;
                }
                catch (Exception e)
                {
                    Latch.Disarm();
                    Plugin.Log?.LogWarning(LogPrefix + "message handler registration failed: " + e.Message);
                }
            }

            TrySendSnapshotRequest(manager, messaging);
        }

        /// <summary>Disconnect: the next session registers again and owes its own snapshot request.</summary>
        internal static void Reset()
        {
            Latch.Disarm();
            _snapshotOwed = false;
            NextSnapshotAt.Clear();
        }

        /// <summary>Host: one mount's state to every peer.</summary>
        internal static void PublishState(in WallMountState state) => Send(null, in state);

        /// <summary>Host: one mount's state to one client; nothing for the host's own client.</summary>
        internal static void SendState(ulong clientId, in WallMountState state) => Send(clientId, in state);

        /// <summary>Client: asks the host to open the case of <paramref name="weaponId"/>.</summary>
        internal static void SendOpen(ulong weaponId)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || manager.IsServer || !manager.IsConnectedClient)
                return;

            var writer = new FastBufferWriter(WallMountRules.OpenPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(weaponId);
                messaging.SendNamedMessage(OpenMessage, NetworkManager.ServerClientId, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning(LogPrefix + "open request send failed: " + e.Message);
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void Send(ulong? clientId, in WallMountState state)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer || clientId == manager.LocalClientId)
                return;

            WallMountRules.EncodeState(in state, _stateBuffer);
            var writer = new FastBufferWriter(WallMountRules.StatePayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteBytesSafe(_stateBuffer, WallMountRules.StatePayloadBytes);
                if (clientId.HasValue)
                    messaging.SendNamedMessage(StateMessage, clientId.Value, writer, NetworkDelivery.ReliableSequenced);
                else
                    messaging.SendNamedMessageToAll(StateMessage, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning(LogPrefix + "state send failed: " + e.Message);
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnStateMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                int remaining = reader.Length - reader.Position;
                if (remaining < WallMountRules.StatePayloadBytes)
                {
                    LogMalformed("state", senderClientId, remaining + " of " + WallMountRules.StatePayloadBytes + " bytes");
                    return;
                }
                if (senderClientId != NetworkManager.ServerClientId)
                {
                    if (Time.unscaledTime >= _nextRejectedLog)
                    {
                        _nextRejectedLog = Time.unscaledTime + LogIntervalSeconds;
                        Plugin.Log?.LogMessage(LogPrefix + "rejected state from non-server sender=" + senderClientId);
                    }
                    return;
                }

                // The host applied the state before sending; this is its loopback.
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer)
                    return;

                reader.ReadBytesSafe(ref _stateBuffer, WallMountRules.StatePayloadBytes);
                if (!WallMountRules.TryDecodeState(_stateBuffer, out WallMountState state))
                {
                    LogMalformed("state", senderClientId, "bad weapon id, flags, size, pose row or pose");
                    return;
                }
                WallMountRuntime.OnStateReceived(in state);
            }
            catch (Exception e)
            {
                LogMalformed("state", senderClientId, e.Message);
            }
        }

        private static void OnOpenMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                int remaining = reader.Length - reader.Position;
                if (remaining < WallMountRules.OpenPayloadBytes)
                {
                    LogMalformed("open", senderClientId, remaining + " of " + WallMountRules.OpenPayloadBytes + " bytes");
                    return;
                }
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || !manager.IsServer || senderClientId == manager.LocalClientId)
                    return;

                reader.ReadValueSafe(out ulong weaponId);
                if (weaponId == 0)
                {
                    LogMalformed("open", senderClientId, "weapon id 0");
                    return;
                }
                WallMountRuntime.HostRequestOpen(weaponId, senderClientId);
            }
            catch (Exception e)
            {
                LogMalformed("open", senderClientId, e.Message);
            }
        }

        /// <summary>Client: asks once per session, as soon as the handlers are armed and the client is connected; until a
        /// request is sent, every later registration call retries, so a send that throws is tried again.</summary>
        private static void TrySendSnapshotRequest(NetworkManager manager, CustomMessagingManager messaging)
        {
            if (!_snapshotOwed || manager == null || messaging == null || manager.IsServer || !manager.IsConnectedClient || !Latch.IsArmed)
                return;

            var writer = new FastBufferWriter(WallMountRules.SnapshotPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe((byte)0);
                messaging.SendNamedMessage(SnapshotMessage, NetworkManager.ServerClientId, writer, NetworkDelivery.ReliableSequenced);
                _snapshotOwed = false;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning(LogPrefix + "snapshot request send failed: " + e.Message);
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
                int remaining = reader.Length - reader.Position;
                if (remaining < WallMountRules.SnapshotPayloadBytes)
                {
                    LogMalformed("snapshot request", senderClientId, remaining + " of " + WallMountRules.SnapshotPayloadBytes + " bytes");
                    return;
                }
                reader.ReadValueSafe(out byte _);
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || !manager.IsServer || senderClientId == manager.LocalClientId)
                    return;

                float now = Time.unscaledTime;
                if (NextSnapshotAt.TryGetValue(senderClientId, out float next) && now < next)
                {
                    if (now >= _nextSnapshotRateLog)
                    {
                        _nextSnapshotRateLog = now + LogIntervalSeconds;
                        Plugin.Log?.LogMessage(LogPrefix + "rate-limited snapshot request from client " + senderClientId);
                    }
                    return;
                }

                NextSnapshotAt[senderClientId] = now + SnapshotIntervalSeconds;
                WallMountRuntime.HostOnSnapshotRequest(senderClientId);
            }
            catch (Exception e)
            {
                LogMalformed("snapshot request", senderClientId, e.Message);
            }
        }

        /// <summary>Rate-limited, so a peer sending garbage cannot flood the log.</summary>
        private static void LogMalformed(string message, ulong senderClientId, string detail)
        {
            if (Time.unscaledTime < _nextMalformedLog)
                return;
            _nextMalformedLog = Time.unscaledTime + LogIntervalSeconds;
            Plugin.Log?.LogWarning(LogPrefix + "malformed " + message + " message from " + senderClientId + ": " + detail);
        }
    }
}
