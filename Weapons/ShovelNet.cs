using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The vanilla shovel's surface mark (#722 W7-D): one named message, shaped like
    /// <see cref="MeleeSwingNet"/>. Vanilla's shovel is owner-authoritative (the owner casts and
    /// hits, <c>Shovel.HitShovel</c>), so the mark is too: the swinger's postfix
    /// (<c>Patches/ShovelImpactPatch</c>) draws it, then sends it to the server, or, when the
    /// swinger is the server, straight to every client. The server takes it only from the shovel's
    /// Netcode owner (the authority vanilla's ownership-required <c>HitShovelServerRpc</c> uses),
    /// within reach of that player's camera and at most once per
    /// <see cref="ShovelMarkRules.MinRelayIntervalSeconds"/>, draws it, and relays it to every
    /// other client. Clients take it from the server only. Every peer sanitises with
    /// <see cref="ShovelMarkRules.Sanitize"/>, the swinger before it draws, so every peer probes the
    /// anchor from the same floats. Cosmetic: nothing is replayed to a late joiner.
    /// </summary>
    internal static class ShovelNet
    {
        // Registration latch: see NamedMessageLatch (#536).
        private static readonly NamedMessageLatch Latch = new NamedMessageLatch();

        // Server: when each sender's last mark was accepted, for the relay interval.
        private static readonly Dictionary<ulong, float> LastAcceptedAt = new Dictionary<ulong, float>();

        // Reused target list for the server's sends; never allocated per message.
        private static readonly List<ulong> Targets = new List<ulong>(8);

        private static float _nextRejectionLog;
        private static float _nextMalformedLog;
        private static bool _sizeMismatchLogged;

        /// <summary>Idempotent; called from <see cref="Y4NGZWeaponNet.RegisterHandlers"/>, so the
        /// shovel message binds at every hook the weapon messages do.</summary>
        internal static void RegisterHandlers(CustomMessagingManager messaging)
        {
            if (messaging == null || !Latch.TryArm(messaging, NetworkManager.Singleton?.ShutdownInProgress ?? true))
                return;

            try
            {
                messaging.RegisterNamedMessageHandler(ShovelMarkRules.HitMessage, OnHitMessage);
                Plugin.Log?.LogInfo("[Y4NGZMelee] Shovel mark named-message handler registered.");
            }
            catch (Exception e)
            {
                Latch.Disarm();
                Plugin.Log?.LogWarning($"[Y4NGZMelee] Shovel mark message handler registration failed: {e.Message}");
            }
        }

        /// <summary>Disconnect (through <see cref="Y4NGZWeaponNet.Reset"/>): disarm the latch so the
        /// next session re-registers, and forget every sender's relay interval.</summary>
        internal static void Reset()
        {
            Latch.Disarm();
            LastAcceptedAt.Clear();
        }

        /// <summary>
        /// Every peer's draw: the burst and the Blunt mark, never the surface clip (vanilla's
        /// <c>hitSurfaceSFX</c> stays the shovel's only surface sound; coordinator decision
        /// 2026-10-29). <paramref name="collider"/> is the swinger's own hit collider, null on a
        /// receiver; it only names the burst's diagnostic surface.
        /// </summary>
        internal static void Draw(
            Vector3 point, Vector3 normal, Vector3 strike, short surfaceIndex, byte family, Collider collider)
        {
            WeaponImpactEffects.PlayResolvedWorldImpact(
                point,
                normal,
                collider,
                surfaceIndex,
                (WeaponWorldImpactFamily)family,
                ShovelMarkRules.Kind,
                1f,
                strike,
                playSurfaceAudio: false);
        }

        /// <summary>
        /// The swinger, after it drew the already-sanitised mark: a server sends it to every
        /// connected client but itself; a client sends it to the server, which relays it.
        /// </summary>
        internal static void Publish(
            ulong shovelNetworkObjectId, Vector3 point, Vector3 normal, Vector3 strike, short surfaceIndex, byte family)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsListening)
                return;

            var writer = new FastBufferWriter(ShovelMarkRules.HitPayloadBytes, Allocator.Temp);
            try
            {
                Write(writer, shovelNetworkObjectId, point.x, point.y, point.z, normal.x, normal.y, normal.z,
                    strike.x, strike.y, strike.z, surfaceIndex, family);
                if (!HasExpectedSize(writer))
                    return;

                if (manager.IsServer)
                    SendToClients(manager, messaging, writer, manager.LocalClientId);
                else
                    messaging.SendNamedMessage(
                        ShovelMarkRules.HitMessage, NetworkManager.ServerClientId, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZMelee] Shovel mark publish failed: {e.Message}");
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnHitMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                reader.ReadValueSafe(out ulong shovelNetworkObjectId);
                reader.ReadValueSafe(out float px);
                reader.ReadValueSafe(out float py);
                reader.ReadValueSafe(out float pz);
                reader.ReadValueSafe(out float nx);
                reader.ReadValueSafe(out float ny);
                reader.ReadValueSafe(out float nz);
                reader.ReadValueSafe(out float sx);
                reader.ReadValueSafe(out float sy);
                reader.ReadValueSafe(out float sz);
                reader.ReadValueSafe(out short surfaceIndex);
                reader.ReadValueSafe(out byte family);

                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null)
                    return;

                StartOfRound round = StartOfRound.Instance;
                int surfaceCount = round != null && round.footstepSurfaces != null ? round.footstepSurfaces.Length : 0;

                if (manager.IsServer)
                {
                    // The server's own swing drew and sent directly; this is its loopback.
                    if (senderClientId == manager.LocalClientId)
                        return;

                    ServerReceive(manager, senderClientId, shovelNetworkObjectId, px, py, pz, nx, ny, nz, sx, sy, sz,
                        surfaceIndex, family, surfaceCount);
                    return;
                }

                if (senderClientId != NetworkManager.ServerClientId)
                {
                    LogRejected(senderClientId, "not from the server");
                    return;
                }

                if (!ShovelMarksEnabled())
                    return;

                if (!ShovelMarkRules.Sanitize(
                        ref px, ref py, ref pz, ref nx, ref ny, ref nz, ref sx, ref sy, ref sz,
                        ref surfaceIndex, ref family, surfaceCount))
                {
                    LogMalformed(senderClientId, "non-finite point");
                    return;
                }

                Draw(new Vector3(px, py, pz), new Vector3(nx, ny, nz), new Vector3(sx, sy, sz), surfaceIndex, family, null);
            }
            catch (Exception e)
            {
                LogMalformed(senderClientId, e.Message);
            }
        }

        /// <summary>
        /// Server: the swinger's mark. Taken only from the shovel's owner, within
        /// <see cref="ShovelMarkRules.MaxReachFromCameraMetres"/> of that player's camera and once
        /// per <see cref="ShovelMarkRules.MinRelayIntervalSeconds"/>; drawn here when this peer's
        /// <c>Vanilla Shovel Marks</c> is on, and relayed to every other client regardless, since
        /// each of them decides for itself.
        /// </summary>
        private static void ServerReceive(
            NetworkManager manager, ulong senderClientId, ulong shovelNetworkObjectId,
            float px, float py, float pz, float nx, float ny, float nz, float sx, float sy, float sz,
            short surfaceIndex, byte family, int surfaceCount)
        {
            Shovel shovel = ResolveShovel(manager, shovelNetworkObjectId);
            if (shovel == null)
                return;

            if (shovel.OwnerClientId != senderClientId)
            {
                LogRejected(senderClientId, "not the shovel's owner");
                return;
            }

            if (!ShovelMarkRules.Sanitize(
                    ref px, ref py, ref pz, ref nx, ref ny, ref nz, ref sx, ref sy, ref sz,
                    ref surfaceIndex, ref family, surfaceCount))
            {
                LogMalformed(senderClientId, "non-finite point");
                return;
            }

            PlayerControllerB swinger = ResolveSwinger(shovel, senderClientId);
            Camera camera = swinger != null ? swinger.gameplayCamera : null;
            if (camera == null)
                return;

            Vector3 eye = camera.transform.position;
            if (!ShovelMarkRules.IsWithinReach(px, py, pz, eye.x, eye.y, eye.z))
            {
                LogRejected(senderClientId, "point out of reach");
                return;
            }

            float now = Time.unscaledTime;
            bool hasPrevious = LastAcceptedAt.TryGetValue(senderClientId, out float previous);
            if (!ShovelMarkRules.IsIntervalElapsed(hasPrevious, previous, now))
            {
                LogRejected(senderClientId, "inside the relay interval");
                return;
            }

            // Bounded: departed clients cannot grow the table over a long host session.
            if (ShovelMarkRules.ShouldClearSenderTable(hasPrevious, LastAcceptedAt.Count))
                LastAcceptedAt.Clear();
            LastAcceptedAt[senderClientId] = now;

            if (ShovelMarksEnabled())
                Draw(new Vector3(px, py, pz), new Vector3(nx, ny, nz), new Vector3(sx, sy, sz), surfaceIndex, family, null);

            CustomMessagingManager messaging = manager.CustomMessagingManager;
            if (messaging == null)
                return;

            var writer = new FastBufferWriter(ShovelMarkRules.HitPayloadBytes, Allocator.Temp);
            try
            {
                Write(writer, shovelNetworkObjectId, px, py, pz, nx, ny, nz, sx, sy, sz, surfaceIndex, family);
                if (HasExpectedSize(writer))
                    SendToClients(manager, messaging, writer, senderClientId);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZMelee] Shovel mark relay failed: {e.Message}");
            }
            finally
            {
                writer.Dispose();
            }
        }

        // -----------------------------------------------------------------------------------------
        // Plumbing
        // -----------------------------------------------------------------------------------------

        private static bool ShovelMarksEnabled() =>
            Plugin.WeaponsVanillaShovelMarks != null && Plugin.WeaponsVanillaShovelMarks.Value;

        private static void Write(
            FastBufferWriter writer, ulong shovelNetworkObjectId,
            float px, float py, float pz, float nx, float ny, float nz, float sx, float sy, float sz,
            short surfaceIndex, byte family)
        {
            writer.WriteValueSafe(shovelNetworkObjectId);
            writer.WriteValueSafe(px);
            writer.WriteValueSafe(py);
            writer.WriteValueSafe(pz);
            writer.WriteValueSafe(nx);
            writer.WriteValueSafe(ny);
            writer.WriteValueSafe(nz);
            writer.WriteValueSafe(sx);
            writer.WriteValueSafe(sy);
            writer.WriteValueSafe(sz);
            writer.WriteValueSafe(surfaceIndex);
            writer.WriteValueSafe(family);
        }

        /// <summary>Server only: one send to every connected client that
        /// <see cref="ShovelMarkRules.ShouldRelayTo"/> admits, through the reused
        /// <see cref="Targets"/> list.</summary>
        private static void SendToClients(
            NetworkManager manager, CustomMessagingManager messaging, FastBufferWriter writer, ulong senderClientId)
        {
            Targets.Clear();
            IReadOnlyList<ulong> connected = manager.ConnectedClientsIds;
            for (int i = 0; i < connected.Count; i++)
            {
                ulong clientId = connected[i];
                if (ShovelMarkRules.ShouldRelayTo(clientId, senderClientId, NetworkManager.ServerClientId))
                    Targets.Add(clientId);
            }

            if (Targets.Count > 0)
                messaging.SendNamedMessage(ShovelMarkRules.HitMessage, Targets, writer, NetworkDelivery.ReliableSequenced);
        }

        /// <summary>The live shovel a message names, or null when it is not spawned here, which is
        /// normal: an item can despawn between send and receipt.</summary>
        private static Shovel ResolveShovel(NetworkManager manager, ulong shovelNetworkObjectId)
        {
            if (manager.SpawnManager == null)
                return null;

            if (!manager.SpawnManager.SpawnedObjects.TryGetValue(shovelNetworkObjectId, out NetworkObject networkObject))
                return null;

            return networkObject != null ? networkObject.GetComponent<Shovel>() : null;
        }

        /// <summary>The player who swung: the shovel's holder when that is the sender, else the
        /// sender's own player (the drop RPC can overtake the mark, and a dropped shovel keeps its
        /// owner).</summary>
        private static PlayerControllerB ResolveSwinger(Shovel shovel, ulong senderClientId)
        {
            PlayerControllerB holder = shovel.playerHeldBy;
            if (holder != null && holder.actualClientId == senderClientId)
                return holder;

            StartOfRound round = StartOfRound.Instance;
            PlayerControllerB[] players = round != null ? round.allPlayerScripts : null;
            if (players == null)
                return null;

            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB player = players[i];
                if (player != null && player.isPlayerControlled && player.actualClientId == senderClientId)
                    return player;
            }

            return null;
        }

        /// <summary>
        /// The written payload matches <see cref="ShovelMarkRules.HitPayloadBytes"/>. A mismatch
        /// means the writer and a reader no longer agree on the layout, so the message is not sent
        /// at all rather than read as garbage everywhere; the error is logged once.
        /// </summary>
        private static bool HasExpectedSize(FastBufferWriter writer)
        {
            if (writer.Length == ShovelMarkRules.HitPayloadBytes)
                return true;

            if (!_sizeMismatchLogged)
            {
                _sizeMismatchLogged = true;
                Plugin.Log?.LogError(
                    $"[Y4NGZMelee] Shovel mark payload is {writer.Length} bytes, expected {ShovelMarkRules.HitPayloadBytes}; not sent.");
            }
            return false;
        }

        /// <summary>Rate-limited, so a misbehaving peer cannot flood the log.</summary>
        private static void LogRejected(ulong senderClientId, string reason)
        {
            if (Time.unscaledTime < _nextRejectionLog)
                return;

            _nextRejectionLog = Time.unscaledTime + 2f;
            Plugin.Log?.LogMessage($"[Y4NGZMelee] Rejected shovel mark from sender={senderClientId}: {reason}");
        }

        /// <summary>Rate-limited, so a peer sending garbage cannot flood the log.</summary>
        private static void LogMalformed(ulong senderClientId, string detail)
        {
            if (Time.unscaledTime < _nextMalformedLog)
                return;

            _nextMalformedLog = Time.unscaledTime + 2f;
            Plugin.Log?.LogWarning($"[Y4NGZMelee] Malformed shovel mark message from {senderClientId}: {detail}");
        }
    }
}
