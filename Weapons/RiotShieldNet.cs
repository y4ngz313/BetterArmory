using System;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Named-message replication for the Riot Shield. The server ignores its own loopback of all
    /// three: it applied or presented each one before sending.
    ///   - <c>Y4NGZ_Shield_State_v1</c>: braced/unbraced state (owner request -> server -> all peers;
    ///     the owner keeps its own state)
    ///   - <c>Y4NGZ_Shield_Impact_v1</c>: spark + SFX feedback when the shield blocks a strike/shot
    ///     (bearer report -> server -> all peers, or a server-decided projectile block -> all peers
    ///     with the owner-response flag for the bearer's own client)
    ///   - <c>Y4NGZ_Shield_Bash_v1</c>: Q shove bash (owner request -> server -> all peers; each peer
    ///     shoves the enemies it owns, and every peer but the owner plays animation/SFX)
    /// </summary>
    internal static class RiotShieldNet
    {
        private const string StateMessage = "Y4NGZ_Shield_State_v1";
        private const string ImpactMessage = "Y4NGZ_Shield_Impact_v1";
        private const string BashMessage = "Y4NGZ_Shield_Bash_v1";

        private const int StatePayloadBytes = sizeof(ulong) + sizeof(byte);
        private const int ImpactPayloadBytes = sizeof(ulong) + sizeof(byte) * 2 + sizeof(float) * 3;
        private const int BashPayloadBytes = sizeof(ulong) + sizeof(float) * 3;

        private static readonly NamedMessageLatch Latch = new NamedMessageLatch();

        internal static void RegisterHandlers(CustomMessagingManager messaging)
        {
            if (messaging == null || !Latch.TryArm(messaging, NetworkManager.Singleton?.ShutdownInProgress ?? true))
                return;

            try
            {
                messaging.RegisterNamedMessageHandler(StateMessage, OnStateMessage);
                messaging.RegisterNamedMessageHandler(ImpactMessage, OnImpactMessage);
                messaging.RegisterNamedMessageHandler(BashMessage, OnBashMessage);
                Plugin.Log?.LogInfo("[Y4NGZShield] Riot Shield named-message handlers registered.");
            }
            catch (Exception e)
            {
                Latch.Disarm();
                Plugin.Log?.LogWarning($"[Y4NGZShield] Handler registration failed: {e.Message}");
            }
        }

        internal static void Reset() => Latch.Disarm();

        internal static void SendStateToServer(ulong weaponNetId, bool bracing)
        {
            NetworkManager nm = NetworkManager.Singleton;
            CustomMessagingManager msg = nm?.CustomMessagingManager;
            if (msg == null) return;

            if (nm.IsServer)
            {
                RiotShieldDriver.OnServerStateRequest(weaponNetId, nm.LocalClientId, bracing);
                return;
            }

            var writer = new FastBufferWriter(StatePayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(weaponNetId);
                writer.WriteValueSafe((byte)(bracing ? 1 : 0));
                msg.SendNamedMessage(StateMessage, NetworkManager.ServerClientId, writer);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZShield] SendStateToServer failed: {e.Message}");
            }
            finally { writer.Dispose(); }
        }

        internal static void BroadcastState(ulong weaponNetId, bool bracing)
        {
            NetworkManager nm = NetworkManager.Singleton;
            CustomMessagingManager msg = nm?.CustomMessagingManager;
            if (msg == null || !nm.IsServer) return;

            var writer = new FastBufferWriter(StatePayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(weaponNetId);
                writer.WriteValueSafe((byte)(bracing ? 1 : 0));
                msg.SendNamedMessageToAll(StateMessage, writer);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZShield] BroadcastState failed: {e.Message}");
            }
            finally { writer.Dispose(); }
        }

        internal static void SendImpact(ulong weaponNetId, RiotShieldImpactKind kind, Vector3 point)
        {
            NetworkManager nm = NetworkManager.Singleton;
            CustomMessagingManager msg = nm?.CustomMessagingManager;
            if (msg == null) return;

            if (nm.IsServer)
            {
                BroadcastImpact(weaponNetId, kind, point, ownerResponse: false);
                return;
            }

            var writer = new FastBufferWriter(ImpactPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(weaponNetId);
                writer.WriteValueSafe((byte)kind);
                writer.WriteValueSafe((byte)0);
                writer.WriteValueSafe(point.x);
                writer.WriteValueSafe(point.y);
                writer.WriteValueSafe(point.z);
                msg.SendNamedMessage(ImpactMessage, NetworkManager.ServerClientId, writer);
            }
            catch { }
            finally { writer.Dispose(); }
        }

        internal static void BroadcastImpact(ulong weaponNetId, RiotShieldImpactKind kind, Vector3 point, bool ownerResponse)
        {
            NetworkManager nm = NetworkManager.Singleton;
            CustomMessagingManager msg = nm?.CustomMessagingManager;
            if (msg == null || !nm.IsServer) return;

            var writer = new FastBufferWriter(ImpactPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(weaponNetId);
                writer.WriteValueSafe((byte)kind);
                writer.WriteValueSafe((byte)(ownerResponse ? 1 : 0));
                writer.WriteValueSafe(point.x);
                writer.WriteValueSafe(point.y);
                writer.WriteValueSafe(point.z);
                msg.SendNamedMessageToAll(ImpactMessage, writer);
            }
            catch { }
            finally { writer.Dispose(); }
        }

        internal static void SendBashToServer(ulong weaponNetId, Vector3 direction)
        {
            NetworkManager nm = NetworkManager.Singleton;
            CustomMessagingManager msg = nm?.CustomMessagingManager;
            if (msg == null) return;

            if (nm.IsServer)
            {
                RiotShieldDriver.OnServerBashRequest(weaponNetId, nm.LocalClientId, direction);
                return;
            }

            var writer = new FastBufferWriter(BashPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(weaponNetId);
                writer.WriteValueSafe(direction.x);
                writer.WriteValueSafe(direction.y);
                writer.WriteValueSafe(direction.z);
                msg.SendNamedMessage(BashMessage, NetworkManager.ServerClientId, writer);
            }
            catch { }
            finally { writer.Dispose(); }
        }

        internal static void BroadcastBash(ulong weaponNetId, Vector3 direction)
        {
            NetworkManager nm = NetworkManager.Singleton;
            CustomMessagingManager msg = nm?.CustomMessagingManager;
            if (msg == null || !nm.IsServer) return;

            var writer = new FastBufferWriter(BashPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(weaponNetId);
                writer.WriteValueSafe(direction.x);
                writer.WriteValueSafe(direction.y);
                writer.WriteValueSafe(direction.z);
                msg.SendNamedMessageToAll(BashMessage, writer);
            }
            catch { }
            finally { writer.Dispose(); }
        }

        private static void OnStateMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                reader.ReadValueSafe(out ulong weaponNetId);
                reader.ReadValueSafe(out byte flag);
                bool bracing = flag != 0;

                NetworkManager nm = NetworkManager.Singleton;
                if (nm == null) return;

                if (nm.IsServer)
                {
                    // The server applied its own state before sending; this is its loopback.
                    if (senderClientId != NetworkManager.ServerClientId)
                        RiotShieldDriver.OnServerStateRequest(weaponNetId, senderClientId, bracing);
                    return;
                }

                if (senderClientId != NetworkManager.ServerClientId)
                    return;

                RiotShieldDriver.OnReplicatedState(weaponNetId, bracing);
            }
            catch { }
        }

        private static void OnImpactMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                reader.ReadValueSafe(out ulong weaponNetId);
                reader.ReadValueSafe(out byte rawKind);
                reader.ReadValueSafe(out byte ownerResponse);
                reader.ReadValueSafe(out float x);
                reader.ReadValueSafe(out float y);
                reader.ReadValueSafe(out float z);
                if (!RiotShieldRules.IsFinite(x) || !RiotShieldRules.IsFinite(y) || !RiotShieldRules.IsFinite(z))
                    return;

                var kind = (RiotShieldImpactKind)rawKind;
                var point = new Vector3(x, y, z);

                NetworkManager nm = NetworkManager.Singleton;
                if (nm == null) return;

                if (nm.IsServer)
                {
                    // The server showed its own impact before sending; this is its loopback.
                    if (senderClientId != NetworkManager.ServerClientId)
                        RiotShieldDriver.OnServerImpactReport(weaponNetId, senderClientId, kind, point);
                    return;
                }

                if (senderClientId != NetworkManager.ServerClientId)
                    return;

                RiotShieldDriver.OnReplicatedImpact(weaponNetId, kind, point, ownerResponse != 0);
            }
            catch { }
        }

        private static void OnBashMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                reader.ReadValueSafe(out ulong weaponNetId);
                reader.ReadValueSafe(out float dx);
                reader.ReadValueSafe(out float dy);
                reader.ReadValueSafe(out float dz);
                if (!RiotShieldRules.IsFinite(dx) || !RiotShieldRules.IsFinite(dy) || !RiotShieldRules.IsFinite(dz))
                    return;

                var dir = new Vector3(dx, dy, dz);
                if (dir.sqrMagnitude < 1e-6f) return;

                NetworkManager nm = NetworkManager.Singleton;
                if (nm == null) return;

                if (nm.IsServer)
                {
                    // The server shoved and presented the bash before sending; this is its loopback.
                    if (senderClientId != NetworkManager.ServerClientId)
                        RiotShieldDriver.OnServerBashRequest(weaponNetId, senderClientId, dir.normalized);
                    return;
                }

                if (senderClientId != NetworkManager.ServerClientId)
                    return;

                RiotShieldDriver.OnReplicatedBash(weaponNetId, dir.normalized);
            }
            catch { }
        }
    }
}
