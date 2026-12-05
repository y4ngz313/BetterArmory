using System;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The melee swing's four named messages (#675, #722): Swing, SwingState, Hit v2 and the
    /// decode-only Hit v1, shaped like <see cref="ChainsawNet"/>. No RPCs
    /// and no NetworkVariables, for the reason <see cref="Y4NGZWeaponNet"/> gives: nothing in this
    /// assembly is weaved. Names, sizes and field order are <see cref="MeleeSwingRules"/>'
    /// constants; every writer checks its size against them before sending.
    ///
    /// <b>Swing</b> (holder client to server): one press, with the owner's serial, clip variant,
    /// eye and view direction captured at the press. The server judges it
    /// (<see cref="MeleeSwingDriver.ServerOnRequest"/>); a host holder never sends one, its press
    /// reaches the server path directly.
    /// <b>SwingState</b> (server to everyone): an accepted swing, so every other peer plays the
    /// holder's third-person swing and its sound. Stamped with the server clock, so a late one is
    /// dropped as stale.
    /// <b>Hit</b> (server to everyone): what the swing's one sweep hit, already resolved (kind,
    /// target, point, normal, surface, family and, since v2, the strike direction, #722), so every
    /// peer draws the same impact and mark. The server runs its own hit through the receivers'
    /// sanitisers (<see cref="SanitizeHit"/>) before it draws and publishes, so every peer probes a
    /// mark's anchor from bit-identical floats. A new host sends only v2; v1 is still decoded for an
    /// old host, with no strike and no mark (<see cref="MeleeSwingRules.HitDrawKind"/>). Damage
    /// itself travels through vanilla's own hit RPCs.
    ///
    /// Clients take SwingState and Hit from the server only, and the server ignores its own
    /// loopback of both: it presented and drew them before sending. Nothing here is replayed to a
    /// late joiner, and nothing needs to be: a swing lasts under a second and leaves no state.
    /// </summary>
    internal static class MeleeSwingNet
    {
        /// <summary>The world-impact families a Hit may carry (<see cref="WeaponWorldImpactFamily"/>:
        /// Default, Metal, Wood).</summary>
        private const int WorldFamilyCount = 3;

        private static readonly WeaponMessageChannel Channel =
            new WeaponMessageChannel("BetterArmory.MeleeSwingNet", "[Y4NGZMelee] ", "Malformed {0} message");

        /// <summary>Idempotent; called from <see cref="Y4NGZWeaponNet.RegisterHandlers"/>, so the
        /// swing messages bind at every hook the weapon messages do.</summary>
        internal static void RegisterHandlers(CustomMessagingManager messaging)
        {
            Channel.Register(messaging, "Melee swing message handler registration failed: ", messaging =>
            {
                messaging.RegisterNamedMessageHandler(MeleeSwingRules.SwingMessage, OnSwingMessage);
                messaging.RegisterNamedMessageHandler(MeleeSwingRules.SwingStateMessage, OnSwingStateMessage);
                messaging.RegisterNamedMessageHandler(MeleeSwingRules.HitMessage, OnHitMessage);
                messaging.RegisterNamedMessageHandler(MeleeSwingRules.HitMessageV1, OnHitMessageV1);
                Plugin.Log?.LogInfo("[Y4NGZMelee] Melee swing named-message handlers registered.");
            });
        }

        /// <summary>Disconnect (through <see cref="Y4NGZWeaponNet.Reset"/>): disarm the latch so the
        /// next session re-registers.</summary>
        internal static void Reset() => Channel.Reset();

        // -----------------------------------------------------------------------------------------
        // Swing
        // -----------------------------------------------------------------------------------------

        /// <summary>Holder client only: one swing press, for the server to judge.</summary>
        internal static void SendSwing(
            ulong weaponNetworkObjectId, ushort serial, byte variant, Vector3 eye, Vector3 forward)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || manager.IsServer)
                return;

            var writer = new FastBufferWriter(MeleeSwingRules.SwingPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(weaponNetworkObjectId);
                writer.WriteValueSafe(serial);
                writer.WriteValueSafe(variant);
                writer.WriteValueSafe(eye.x);
                writer.WriteValueSafe(eye.y);
                writer.WriteValueSafe(eye.z);
                writer.WriteValueSafe(forward.x);
                writer.WriteValueSafe(forward.y);
                writer.WriteValueSafe(forward.z);
                if (!Channel.HasExpectedSize(writer, MeleeSwingRules.SwingPayloadBytes, "swing"))
                    return;
                messaging.SendNamedMessage(
                    MeleeSwingRules.SwingMessage, NetworkManager.ServerClientId, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.MeleeSwingNet.send.swing", 30))
                    Plugin.Log?.LogWarning($"[Y4NGZMelee] Swing send failed: {e.Message}");
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnSwingMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                reader.ReadValueSafe(out ulong weaponNetworkObjectId);
                reader.ReadValueSafe(out ushort serial);
                reader.ReadValueSafe(out byte variant);
                reader.ReadValueSafe(out float ex);
                reader.ReadValueSafe(out float ey);
                reader.ReadValueSafe(out float ez);
                reader.ReadValueSafe(out float fx);
                reader.ReadValueSafe(out float fy);
                reader.ReadValueSafe(out float fz);

                // Swings are the server's to judge. The host's own press never travels (the driver
                // applies it directly), so a loopback is not a request either.
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || !manager.IsServer || senderClientId == manager.LocalClientId)
                    return;

                if (!MeleeSwingRules.IsFinite(ex) || !MeleeSwingRules.IsFinite(ey) || !MeleeSwingRules.IsFinite(ez)
                    || !MeleeSwingRules.IsFinite(fx) || !MeleeSwingRules.IsFinite(fy) || !MeleeSwingRules.IsFinite(fz))
                {
                    Channel.LogMalformed("swing", senderClientId, "non-finite value");
                    return;
                }

                // The holder check (not ownership) lives in ServerOnRequest: a swing from anyone
                // but the current holder is NotHolder and changes nothing.
                MeleeSwingDriver driver = WeaponMessageChannel.ResolveSpawned<MeleeSwingDriver>(weaponNetworkObjectId);
                if (driver != null)
                    driver.ServerOnRequest(senderClientId, serial, variant, new Vector3(ex, ey, ez), new Vector3(fx, fy, fz));
            }
            catch (Exception e)
            {
                Channel.LogMalformed("swing", senderClientId, e.Message);
            }
        }

        // -----------------------------------------------------------------------------------------
        // SwingState
        // -----------------------------------------------------------------------------------------

        /// <summary>Server only. One accepted swing, to everyone: weapon id, the holder's
        /// <c>actualClientId</c>, serial, the sanitised clip variant and the server time it was
        /// accepted at (<see cref="MeleeSwingRules.SwingStatePayloadBytes"/>).</summary>
        internal static void PublishSwingState(
            ulong weaponNetworkObjectId, ulong holderClientId, ushort serial, byte variant, float acceptedServerTime)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer)
                return;

            var writer = new FastBufferWriter(MeleeSwingRules.SwingStatePayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(weaponNetworkObjectId);
                writer.WriteValueSafe(holderClientId);
                writer.WriteValueSafe(serial);
                writer.WriteValueSafe(variant);
                writer.WriteValueSafe(acceptedServerTime);
                if (!Channel.HasExpectedSize(writer, MeleeSwingRules.SwingStatePayloadBytes, "swing state"))
                    return;
                messaging.SendNamedMessageToAll(
                    MeleeSwingRules.SwingStateMessage, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.MeleeSwingNet.publish.swingState", 30))
                    Plugin.Log?.LogWarning($"[Y4NGZMelee] Swing state publish failed: {e.Message}");
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnSwingStateMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                reader.ReadValueSafe(out ulong weaponNetworkObjectId);
                reader.ReadValueSafe(out ulong holderClientId);
                reader.ReadValueSafe(out ushort serial);
                reader.ReadValueSafe(out byte variant);
                reader.ReadValueSafe(out float acceptedServerTime);

                if (Channel.RejectsSender(senderClientId, "swing state"))
                    return;

                // The server presented the swing before sending; this is its loopback.
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer)
                    return;

                if (!MeleeSwingRules.IsFinite(acceptedServerTime))
                {
                    Channel.LogMalformed("swing state", senderClientId, "non-finite value");
                    return;
                }

                MeleeSwingDriver driver = WeaponMessageChannel.ResolveSpawned<MeleeSwingDriver>(weaponNetworkObjectId);
                if (driver != null)
                    driver.OnSwingStateReceived(holderClientId, serial, variant, acceptedServerTime);
            }
            catch (Exception e)
            {
                Channel.LogMalformed("swing state", senderClientId, e.Message);
            }
        }

        // -----------------------------------------------------------------------------------------
        // Hit
        // -----------------------------------------------------------------------------------------

        /// <summary>Server only. What one swing hit, as Hit v2
        /// (<see cref="MeleeSwingRules.HitPayloadBytes"/>): the target is the enemy's
        /// NetworkObjectId, the player's <c>actualClientId</c>, or 0 for a world surface; the strike
        /// is the world direction the weapon travelled, zero for none (#722). A world hit's values
        /// have already been through <see cref="SanitizeHit"/>. The server draws its own impact;
        /// this tells everyone else.</summary>
        internal static void PublishHit(
            ulong weaponNetworkObjectId, ushort serial, MeleeHitKind kind, ulong targetId, Vector3 point, Vector3 normal,
            int surfaceIndex, WeaponWorldImpactFamily family, Vector3 strike)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer)
                return;

            short wireSurface = WireSurface(surfaceIndex);
            var writer = new FastBufferWriter(MeleeSwingRules.HitPayloadBytes, Allocator.Temp);
            try
            {
                // The v1 fields in the v1 order, then the strike.
                writer.WriteValueSafe(weaponNetworkObjectId);
                writer.WriteValueSafe(serial);
                writer.WriteValueSafe((byte)kind);
                writer.WriteValueSafe(targetId);
                writer.WriteValueSafe(point.x);
                writer.WriteValueSafe(point.y);
                writer.WriteValueSafe(point.z);
                writer.WriteValueSafe(normal.x);
                writer.WriteValueSafe(normal.y);
                writer.WriteValueSafe(normal.z);
                writer.WriteValueSafe(wireSurface);
                writer.WriteValueSafe((byte)family);
                writer.WriteValueSafe(strike.x);
                writer.WriteValueSafe(strike.y);
                writer.WriteValueSafe(strike.z);
                if (!Channel.HasExpectedSize(writer, MeleeSwingRules.HitPayloadBytes, "hit"))
                    return;
                messaging.SendNamedMessageToAll(MeleeSwingRules.HitMessage, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.MeleeSwingNet.publish.hit", 30))
                    Plugin.Log?.LogWarning($"[Y4NGZMelee] Hit publish failed: {e.Message}");
            }
            finally
            {
                writer.Dispose();
            }
        }

        /// <summary>A surface index as the Hit carries it: a short, the classifier's unknown when it
        /// does not fit.</summary>
        internal static short WireSurface(int surfaceIndex) =>
            surfaceIndex >= 0 && surfaceIndex <= short.MaxValue
                ? (short)surfaceIndex
                : (short)WeaponSurfaceClassifier.UnknownSurface;

        /// <summary>
        /// The Hit fields as every receiver sanitises them (#722): <see cref="MeleeSwingRules.SanitizeHit"/>
        /// against this peer's footstep surfaces and the world families, then
        /// <see cref="MeleeMarkRules.SanitizeStrike"/>. The server runs its world hit through this
        /// before it draws and publishes, so the floats it probes a mark's anchor from are the ones
        /// every receiver decodes; both sanitisers are idempotent, so a receiver's pass changes no
        /// bit. False: drop the hit (a bad kind or a non-finite point).
        /// </summary>
        internal static bool SanitizeHit(
            ref MeleeHitKind kind, ref float px, ref float py, ref float pz, ref float nx, ref float ny, ref float nz,
            ref short surfaceIndex, ref byte family, ref float sx, ref float sy, ref float sz)
        {
            StartOfRound round = StartOfRound.Instance;
            int surfaceCount = round != null && round.footstepSurfaces != null ? round.footstepSurfaces.Length : 0;
            if (!MeleeSwingRules.SanitizeHit(
                    ref kind, ref px, ref py, ref pz, ref nx, ref ny, ref nz, ref surfaceIndex, ref family,
                    surfaceCount, WorldFamilyCount))
                return false;

            MeleeMarkRules.SanitizeStrike(ref sx, ref sy, ref sz);
            return true;
        }

        private static void OnHitMessage(ulong senderClientId, FastBufferReader reader) =>
            ReceiveHit(senderClientId, reader, true);

        /// <summary>An old host's v1 Hit: the v2 fields without the strike, so a world hit draws
        /// its burst and clip with no mark (<see cref="MeleeSwingRules.HitDrawKind"/>).</summary>
        private static void OnHitMessageV1(ulong senderClientId, FastBufferReader reader) =>
            ReceiveHit(senderClientId, reader, false);

        /// <summary>Both Hit versions' one reader: the v1 fields in order, then the strike for v2
        /// only (zero for v1), then the sender gate, the loopback skip and
        /// <see cref="SanitizeHit"/>; the driver draws by <paramref name="isV2"/>.</summary>
        private static void ReceiveHit(ulong senderClientId, FastBufferReader reader, bool isV2)
        {
            string message = isV2 ? "hit" : "hit v1";
            try
            {
                reader.ReadValueSafe(out ulong weaponNetworkObjectId);
                reader.ReadValueSafe(out ushort serial);
                reader.ReadValueSafe(out byte kindByte);
                reader.ReadValueSafe(out ulong targetId);
                reader.ReadValueSafe(out float px);
                reader.ReadValueSafe(out float py);
                reader.ReadValueSafe(out float pz);
                reader.ReadValueSafe(out float nx);
                reader.ReadValueSafe(out float ny);
                reader.ReadValueSafe(out float nz);
                reader.ReadValueSafe(out short surfaceIndex);
                reader.ReadValueSafe(out byte family);
                float sx = 0f, sy = 0f, sz = 0f;
                if (isV2)
                {
                    reader.ReadValueSafe(out sx);
                    reader.ReadValueSafe(out sy);
                    reader.ReadValueSafe(out sz);
                }

                if (Channel.RejectsSender(senderClientId, message))
                    return;

                // The server drew its own impact before sending; this is its loopback.
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer)
                    return;

                var kind = (MeleeHitKind)kindByte;
                if (!SanitizeHit(
                        ref kind, ref px, ref py, ref pz, ref nx, ref ny, ref nz, ref surfaceIndex, ref family,
                        ref sx, ref sy, ref sz))
                {
                    Channel.LogMalformed(message, senderClientId, "bad kind " + kindByte + " or non-finite point (serial " + serial + ")");
                    return;
                }

                MeleeSwingDriver driver = WeaponMessageChannel.ResolveSpawned<MeleeSwingDriver>(weaponNetworkObjectId);
                if (driver != null)
                {
                    driver.OnHitReceived(
                        kind, targetId, new Vector3(px, py, pz), new Vector3(nx, ny, nz), surfaceIndex,
                        (WeaponWorldImpactFamily)family, new Vector3(sx, sy, sz), isV2, serial);
                }
            }
            catch (Exception e)
            {
                Channel.LogMalformed(message, senderClientId, e.Message);
            }
        }
    }
}
