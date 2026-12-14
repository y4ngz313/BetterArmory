using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The molotov's four named messages (#543). No RPCs and no NetworkVariables, for the reason
    /// <see cref="Y4NGZWeaponNet"/> gives: nothing in this assembly is weaved.
    ///
    /// <b>FirePool</b> (host to all) carries one pool the host has just registered and built for
    /// itself, with the seconds it still burns, so every client builds the same pool.
    /// <b>PoolSnapshotRequest</b> (joining client to host) asks for every pool still burning;
    /// <b>PoolSnapshot</b> (host to that client only) answers with them, so a late joiner sees the
    /// pools it walked into. <b>Burn</b> (host to one victim) carries the damage of one player tick;
    /// the victim applies it to itself, because vanilla player damage runs on the owner.
    ///
    /// Clients take FirePool, PoolSnapshot and Burn from the server only; the host ignores its own
    /// loopback, and a received float that is NaN or infinite drops the pool.
    /// </summary>
    internal static class MolotovNet
    {
        // Versioned names, as Y4NGZWeaponNet's: a payload change bumps the name, and a mismatched
        // name resolves no handler, which is a clean failure.
        private const string FirePoolMessage = "Y4NGZ_Molotov_FirePool_v1";
        private const string SnapshotRequestMessage = "Y4NGZ_Molotov_PoolSnapshotRequest_v1";
        private const string SnapshotMessage = "Y4NGZ_Molotov_PoolSnapshot_v1";
        private const string BurnMessage = "Y4NGZ_Molotov_Burn_v1";

        // The pool block's layout lives in MolotovPoolWire.
        private const int PoolPayloadBytes = MolotovPoolWire.PoolBytes;
        // One message stays under a single transport packet: a pool lasts at most
        // MolotovRules.PoolDurationSeconds and the reserve caps how many anyone can throw, so a
        // fuller snapshot is not a case play reaches.
        private const int MaxSnapshotPools = 24;
        private const int BurnPayloadBytes = sizeof(int);
        private const int DeathAnimationBurning = 6;
        private const string LogPrefix = "[Molotov] ";

        // Registration latch: see NamedMessageLatch (#536).
        private static readonly NamedMessageLatch Latch = new NamedMessageLatch();

        private static float _nextSenderRejectionLog;
        // One pool block, reused: every send and every handler runs on the main thread.
        private static readonly byte[] PoolBlock = new byte[MolotovPoolWire.PoolBytes];

        /// <summary>Idempotent; called from GrenadeThrowPatches.RegisterNetworkHandlers, so the
        /// molotov messages bind at every hook the throw messages do.</summary>
        internal static void RegisterHandlers(CustomMessagingManager messaging)
        {
            NetworkManager network = NetworkManager.Singleton;
            bool shutdownInProgress = network == null || network.ShutdownInProgress;
            if (messaging == null || !Latch.TryArm(messaging, shutdownInProgress))
                return;

            try
            {
                messaging.RegisterNamedMessageHandler(FirePoolMessage, OnFirePoolMessage);
                messaging.RegisterNamedMessageHandler(SnapshotRequestMessage, OnSnapshotRequestMessage);
                messaging.RegisterNamedMessageHandler(SnapshotMessage, OnSnapshotMessage);
                messaging.RegisterNamedMessageHandler(BurnMessage, OnBurnMessage);
                Plugin.Log?.LogInfo(LogPrefix + "named-message handlers registered.");
            }
            catch (Exception e)
            {
                Latch.Disarm();
                Plugin.Log?.LogWarning(LogPrefix + "message handler registration failed: " + e.Message);
            }
        }

        /// <summary>Disconnect: disarm the latch so the next session re-registers.</summary>
        internal static void Reset()
        {
            Latch.Disarm();
        }

        // -----------------------------------------------------------------------------------------
        // FirePool
        // -----------------------------------------------------------------------------------------

        /// <summary>Server only. Tell every client about a pool the host has registered and built.</summary>
        internal static void PublishFirePool(in MolotovPoolRecord record, float remaining)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer)
                return;

            var writer = new FastBufferWriter(PoolPayloadBytes, Allocator.Temp);
            try
            {
                WritePool(ref writer, in record, remaining);
                messaging.SendNamedMessageToAll(FirePoolMessage, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning(LogPrefix + "fire pool publish failed: " + e.Message);
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnFirePoolMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                bool valid = TryReadPool(ref reader, out MolotovPoolRecord record, out float remaining);

                if (RejectsSender(senderClientId, "fire pool"))
                    return;
                // The host built its own pool before sending; this is its loopback.
                if (IsServer())
                    return;
                if (!valid)
                    return;

                MolotovFirePools.OnFirePool(in record, remaining);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning(LogPrefix + "malformed fire pool message from " + senderClientId + ": " + e.Message);
            }
        }

        // -----------------------------------------------------------------------------------------
        // PoolSnapshotRequest / PoolSnapshot (late join)
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// Client only (a no-op on the server). Ask the host for every pool still burning. Sent from
        /// GrenadeThrowPatches' ConnectClientToPlayerObject postfix right after the handlers
        /// register, so the answer always finds its handler on this client.
        /// </summary>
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
                    SnapshotRequestMessage, NetworkManager.ServerClientId, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning(LogPrefix + "pool snapshot request failed: " + e.Message);
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnSnapshotRequestMessage(ulong senderClientId, FastBufferReader reader)
        {
            // Only the host answers, and never itself.
            if (!IsServer() || senderClientId == NetworkManager.ServerClientId)
                return;

            MolotovFirePools.ServeSnapshot(senderClientId);
        }

        /// <summary>Server only. Send <paramref name="pools"/> (restarted at the host's now, with their
        /// remaining time as duration) to one client; nothing goes out when there are none.</summary>
        internal static void SendSnapshot(ulong clientId, List<MolotovPoolRecord> pools)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer || pools == null || pools.Count == 0)
                return;

            int count = Math.Min(pools.Count, MaxSnapshotPools);
            var writer = new FastBufferWriter(sizeof(ushort) + PoolPayloadBytes * count, Allocator.Temp);
            try
            {
                writer.WriteValueSafe((ushort)count);
                for (int i = 0; i < count; i++)
                {
                    MolotovPoolRecord pool = pools[i];
                    WritePool(ref writer, in pool, pool.Duration);
                }

                messaging.SendNamedMessage(SnapshotMessage, clientId, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning(LogPrefix + "pool snapshot to client " + clientId + " failed: " + e.Message);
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
                reader.ReadValueSafe(out ushort count);

                if (RejectsSender(senderClientId, "pool snapshot"))
                    return;
                if (IsServer())
                    return;
                if (count > MaxSnapshotPools)
                {
                    Plugin.Log?.LogWarning(LogPrefix + "pool snapshot with " + count + " pools rejected.");
                    return;
                }

                for (int i = 0; i < count; i++)
                {
                    if (TryReadPool(ref reader, out MolotovPoolRecord record, out float remaining))
                        MolotovFirePools.OnSnapshotPool(in record, remaining);
                }
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning(LogPrefix + "malformed pool snapshot from " + senderClientId + ": " + e.Message);
            }
        }

        // -----------------------------------------------------------------------------------------
        // Burn
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// Server only. One player tick of pool damage for <paramref name="victim"/>: the host's own
        /// player takes it at once, anyone else gets it as a message to their client, resolved by
        /// <c>actualClientId</c> (the sender id Netcode uses; <c>playerClientId</c> is the slot, #390).
        /// </summary>
        internal static void SendBurn(PlayerControllerB victim, int damage)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (victim == null || damage <= 0 || (manager != null && !manager.IsServer))
                return;

            GameNetworkManager game = GameNetworkManager.Instance;
            PlayerControllerB local = game != null ? game.localPlayerController : null;
            if (local != null && victim == local)
            {
                ApplyLocalBurn(damage);
                return;
            }

            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null)
                return;

            ulong clientId = victim.actualClientId;
            if (clientId == manager.LocalClientId || !manager.ConnectedClients.ContainsKey(clientId))
                return;

            var writer = new FastBufferWriter(BurnPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(damage);
                messaging.SendNamedMessage(BurnMessage, clientId, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning(LogPrefix + "burn to client " + clientId + " failed: " + e.Message);
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnBurnMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                reader.ReadValueSafe(out int damage);

                if (RejectsSender(senderClientId, "burn"))
                    return;
                // The host applies its own player's burn directly and never messages itself.
                if (IsServer())
                    return;

                ApplyLocalBurn(damage);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning(LogPrefix + "malformed burn message from " + senderClientId + ": " + e.Message);
            }
        }

        /// <summary>The local player burns, the way vanilla's RadMech flames do, only while alive and controlled.</summary>
        private static void ApplyLocalBurn(int damage)
        {
            if (damage <= 0)
                return;

            GameNetworkManager game = GameNetworkManager.Instance;
            PlayerControllerB local = game != null ? game.localPlayerController : null;
            if (local == null || !local.isPlayerControlled || local.isPlayerDead)
                return;

            if (damage >= local.health)
                BetterArmory.Effects.BloodFxBridge.RequestBurntDeath(local, "BetterArmory.Fire");
            local.DamagePlayer(damage, hasDamageSFX: true, callRPC: true, CauseOfDeath.Burning, DeathAnimationBurning);
            // Cosmetic victim-local exposure only; a throwing/failed damage call cannot renew it.
            PlayerBurnAudio.Refresh(local);
        }

        // -----------------------------------------------------------------------------------------
        // Plumbing
        // -----------------------------------------------------------------------------------------

        private static void WritePool(ref FastBufferWriter writer, in MolotovPoolRecord record, float remaining)
        {
            MolotovPoolWire.Write(PoolBlock, 0, in record, remaining);
            writer.WriteBytesSafe(PoolBlock, MolotovPoolWire.PoolBytes);
        }

        /// <summary>Reads one pool block; see <see cref="MolotovPoolWire.TryRead"/>. A valid record
        /// starts at this peer's now.</summary>
        private static bool TryReadPool(ref FastBufferReader reader, out MolotovPoolRecord record, out float remaining)
        {
            byte[] block = PoolBlock;
            reader.ReadBytesSafe(ref block, MolotovPoolWire.PoolBytes);
            return MolotovPoolWire.TryRead(block, 0, Time.time, out record, out remaining);
        }

        /// <summary>Every server-to-client molotov message is the server's alone; anything else is
        /// dropped (rate-limited log).</summary>
        private static bool RejectsSender(ulong senderClientId, string message)
        {
            if (senderClientId == NetworkManager.ServerClientId)
                return false;

            if (Time.unscaledTime >= _nextSenderRejectionLog)
            {
                _nextSenderRejectionLog = Time.unscaledTime + 2f;
                Plugin.Log?.LogMessage(LogPrefix + "rejected " + message + " from non-server sender=" + senderClientId);
            }
            return true;
        }

        private static bool IsServer()
        {
            NetworkManager manager = NetworkManager.Singleton;
            return manager != null && manager.IsServer;
        }
    }
}
