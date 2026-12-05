using System;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The Extinguisher's three weapon messages (#675), shaped like <see cref="ChainsawNet"/> and
    /// <see cref="MeleeSwingNet"/>. No RPCs and no NetworkVariables, for the reason
    /// <see cref="Y4NGZWeaponNet"/> gives: nothing in this assembly is weaved. Names, sizes and field
    /// order are <see cref="ExtinguisherRules"/>' constants; every writer checks its size against
    /// them before sending, and every reader refuses a shorter payload.
    ///
    /// <b>Use</b> (holder client to server, ReliableSequenced): a start or a stop, with the
    /// holder's nozzle and view direction. <b>Aim</b> (holder client to server,
    /// UnreliableSequenced): the current nozzle and view while spraying. The server judges both
    /// (<see cref="ExtinguisherStreamDriver.ServerOnUse"/>, <see cref="ExtinguisherStreamDriver.ServerOnAim"/>);
    /// a host holder never sends either, its input reaches the server path directly.
    /// <b>State</b> (server to everyone, ReliableSequenced): charge, spraying and pose, sent on
    /// every edge and as a heartbeat for every spawned extinguisher, held or not, so it is also how
    /// a late joiner learns both. The slow travels on its own message (<see cref="ExtinguisherSlowNet"/>).
    ///
    /// Clients take State from the server only, and the server ignores its own loopback of every
    /// message: it applied or published it before sending.
    /// </summary>
    internal static class ExtinguisherNet
    {
        private const string LogPrefix = "[Extinguisher] ";
        private const byte SprayingFlag = 1;

        private static readonly WeaponMessageChannel Channel =
            new WeaponMessageChannel("BetterArmory.ExtinguisherNet", LogPrefix, "malformed {0} message");

        /// <summary>Idempotent; chained from <see cref="Y4NGZWeaponNet.RegisterHandlers"/> like
        /// <see cref="MeleeSwingNet.RegisterHandlers"/>, so the extinguisher binds at every hook the
        /// weapon messages do.</summary>
        internal static void RegisterHandlers(CustomMessagingManager messaging)
        {
            Channel.Register(messaging, "weapon message handler registration failed: ", messaging =>
            {
                messaging.RegisterNamedMessageHandler(ExtinguisherRules.UseMessage, OnUseMessage);
                messaging.RegisterNamedMessageHandler(ExtinguisherRules.AimMessage, OnAimMessage);
                messaging.RegisterNamedMessageHandler(ExtinguisherRules.StateMessage, OnStateMessage);
                Plugin.Log?.LogInfo(LogPrefix + "weapon named-message handlers registered.");
            });
        }

        /// <summary>Disconnect: disarm the latch so the next session re-registers.</summary>
        internal static void Reset() => Channel.Reset();

        // -----------------------------------------------------------------------------------------
        // Use
        // -----------------------------------------------------------------------------------------

        /// <summary>Holder client only: a start or a stop, for the server to judge. Nothing is sent
        /// on the server, whose holder calls <see cref="ExtinguisherStreamDriver.ServerOnUse"/>.</summary>
        internal static void SendUse(Y4NGZWeaponBase weapon, bool spraying, Vector3 origin, Vector3 direction)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || manager.IsServer || weapon == null || !weapon.IsSpawned)
                return;

            var writer = new FastBufferWriter(ExtinguisherRules.UsePayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(weapon.NetworkObjectId);
                writer.WriteValueSafe((byte)(spraying ? 1 : 0));
                WriteVector(ref writer, origin);
                WriteVector(ref writer, direction);
                if (!Channel.HasExpectedSize(writer, ExtinguisherRules.UsePayloadBytes, "use"))
                    return;
                messaging.SendNamedMessage(
                    ExtinguisherRules.UseMessage, NetworkManager.ServerClientId, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.ExtinguisherNet.send.use", 30))
                    Plugin.Log?.LogWarning(LogPrefix + "use send failed: " + e.Message);
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnUseMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                // Uses are the server's to judge. The host's own input never travels (the driver
                // applies it directly), so a loopback is not a request either.
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || !manager.IsServer || senderClientId == manager.LocalClientId)
                    return;

                if (!reader.TryBeginRead(ExtinguisherRules.UsePayloadBytes))
                {
                    Channel.LogMalformed("use", senderClientId, "short payload");
                    return;
                }

                reader.ReadValue(out ulong weaponNetworkObjectId);
                reader.ReadValue(out byte spraying);
                Vector3 origin = ReadVector(ref reader);
                Vector3 direction = ReadVector(ref reader);

                bool wantsSpray = spraying != 0;
                if (!IsFinite(origin) || !IsFinite(direction))
                {
                    // A start needs a usable aim; a stop does not read it, so a release is never lost
                    // to a bad pose.
                    if (wantsSpray)
                    {
                        Channel.LogMalformed("use", senderClientId, "non-finite value");
                        return;
                    }

                    origin = Vector3.zero;
                    direction = Vector3.zero;
                }

                // The holder check (not ownership) lives in ServerOnUse: a use from anyone but the
                // current holder is NotHolder and changes nothing.
                ExtinguisherStreamDriver driver = WeaponMessageChannel.ResolveSpawned<ExtinguisherStreamDriver>(weaponNetworkObjectId);
                if (driver != null)
                    driver.ServerOnUse(senderClientId, wantsSpray, origin, direction);
            }
            catch (Exception e)
            {
                Channel.LogMalformed("use", senderClientId, e.Message);
            }
        }

        // -----------------------------------------------------------------------------------------
        // Aim
        // -----------------------------------------------------------------------------------------

        /// <summary>Holder client only: the current nozzle and view while spraying.</summary>
        internal static void SendAim(Y4NGZWeaponBase weapon, Vector3 origin, Vector3 direction)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || manager.IsServer || weapon == null || !weapon.IsSpawned)
                return;

            var writer = new FastBufferWriter(ExtinguisherRules.AimPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(weapon.NetworkObjectId);
                WriteVector(ref writer, origin);
                WriteVector(ref writer, direction);
                if (!Channel.HasExpectedSize(writer, ExtinguisherRules.AimPayloadBytes, "aim"))
                    return;
                messaging.SendNamedMessage(
                    ExtinguisherRules.AimMessage, NetworkManager.ServerClientId, writer, NetworkDelivery.UnreliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.ExtinguisherNet.send.aim", 30))
                    Plugin.Log?.LogWarning(LogPrefix + "aim send failed: " + e.Message);
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnAimMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || !manager.IsServer || senderClientId == manager.LocalClientId)
                    return;

                if (!reader.TryBeginRead(ExtinguisherRules.AimPayloadBytes))
                {
                    Channel.LogMalformed("aim", senderClientId, "short payload");
                    return;
                }

                reader.ReadValue(out ulong weaponNetworkObjectId);
                Vector3 origin = ReadVector(ref reader);
                Vector3 direction = ReadVector(ref reader);

                if (!IsFinite(origin) || !IsFinite(direction))
                {
                    Channel.LogMalformed("aim", senderClientId, "non-finite value");
                    return;
                }

                ExtinguisherStreamDriver driver = WeaponMessageChannel.ResolveSpawned<ExtinguisherStreamDriver>(weaponNetworkObjectId);
                if (driver != null)
                    driver.ServerOnAim(senderClientId, origin, direction);
            }
            catch (Exception e)
            {
                Channel.LogMalformed("aim", senderClientId, e.Message);
            }
        }

        // -----------------------------------------------------------------------------------------
        // State
        // -----------------------------------------------------------------------------------------

        /// <summary>Server only. The driver's authoritative state, to everyone: weapon id, charge
        /// units, flags (bit 0 spraying), origin and direction
        /// (<see cref="ExtinguisherRules.StatePayloadBytes"/>).</summary>
        internal static void PublishState(ExtinguisherStreamDriver driver)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer || driver == null)
                return;

            if (!driver.TryGetPublishedState(out ulong weaponNetworkObjectId, out ExtinguisherSnapshot snapshot))
                return;

            int charge = snapshot.ChargeUnits;
            if (charge < 0)
                charge = 0;
            else if (charge > ExtinguisherRules.ChargeUnits)
                charge = ExtinguisherRules.ChargeUnits;

            var writer = new FastBufferWriter(ExtinguisherRules.StatePayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(weaponNetworkObjectId);
                writer.WriteValueSafe((ushort)charge);
                writer.WriteValueSafe(snapshot.Spraying ? SprayingFlag : (byte)0);
                writer.WriteValueSafe(snapshot.Origin.X);
                writer.WriteValueSafe(snapshot.Origin.Y);
                writer.WriteValueSafe(snapshot.Origin.Z);
                writer.WriteValueSafe(snapshot.Direction.X);
                writer.WriteValueSafe(snapshot.Direction.Y);
                writer.WriteValueSafe(snapshot.Direction.Z);
                if (!Channel.HasExpectedSize(writer, ExtinguisherRules.StatePayloadBytes, "state"))
                    return;
                messaging.SendNamedMessageToAll(ExtinguisherRules.StateMessage, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.ExtinguisherNet.publish.state", 30))
                    Plugin.Log?.LogWarning(LogPrefix + "state publish failed: " + e.Message);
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
                if (Channel.RejectsSender(senderClientId, "state"))
                    return;

                // The server's state is already its own; this is its loopback.
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer)
                    return;

                if (!reader.TryBeginRead(ExtinguisherRules.StatePayloadBytes))
                {
                    Channel.LogMalformed("state", senderClientId, "short payload");
                    return;
                }

                reader.ReadValue(out ulong weaponNetworkObjectId);
                reader.ReadValue(out ushort charge);
                reader.ReadValue(out byte flags);
                reader.ReadValue(out float ox);
                reader.ReadValue(out float oy);
                reader.ReadValue(out float oz);
                reader.ReadValue(out float dx);
                reader.ReadValue(out float dy);
                reader.ReadValue(out float dz);

                var snapshot = new ExtinguisherSnapshot
                {
                    ChargeUnits = charge,
                    Spraying = (flags & SprayingFlag) != 0,
                    Origin = new ExtinguisherVec3(ox, oy, oz),
                    Direction = new ExtinguisherVec3(dx, dy, dz),
                };
                if (!snapshot.Origin.IsFinite || !snapshot.Direction.IsFinite)
                {
                    Channel.LogMalformed("state", senderClientId, "non-finite value");
                    return;
                }

                ExtinguisherStreamDriver driver = WeaponMessageChannel.ResolveSpawned<ExtinguisherStreamDriver>(weaponNetworkObjectId);
                if (driver != null)
                    driver.OnStateReceived(ExtinguisherRules.SanitizeSnapshot(snapshot));
            }
            catch (Exception e)
            {
                Channel.LogMalformed("state", senderClientId, e.Message);
            }
        }

        // -----------------------------------------------------------------------------------------
        // Plumbing
        // -----------------------------------------------------------------------------------------

        private static void WriteVector(ref FastBufferWriter writer, Vector3 value)
        {
            writer.WriteValueSafe(value.x);
            writer.WriteValueSafe(value.y);
            writer.WriteValueSafe(value.z);
        }

        /// <summary>Three floats; the caller has already reserved them with <c>TryBeginRead</c>.</summary>
        private static Vector3 ReadVector(ref FastBufferReader reader)
        {
            reader.ReadValue(out float x);
            reader.ReadValue(out float y);
            reader.ReadValue(out float z);
            return new Vector3(x, y, z);
        }

        private static bool IsFinite(Vector3 v) =>
            ExtinguisherRules.IsFinite(v.x) && ExtinguisherRules.IsFinite(v.y) && ExtinguisherRules.IsFinite(v.z);
    }
}
