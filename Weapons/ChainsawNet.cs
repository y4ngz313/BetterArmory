using System;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The chainsaw's six named messages (#531, #765): five sent, and State v2 decoded only (an
    /// old host). No RPCs and no NetworkVariables, for the reason <see cref="Y4NGZWeaponNet"/>
    /// gives: nothing in this assembly is weaved.
    ///
    /// <b>Request</b> (holder client to server) carries one input: a rev on/off or a pull start,
    /// with the holder's sequence number. The server judges it (<see cref="ChainsawRules"/>) and
    /// answers with a State whose ack carries that number. A host holder never sends one: its
    /// input reaches the server path directly.
    /// <b>BarPose</b> (holder client to server, #765) is the bar the holder sees in first person,
    /// in world space, with the holder's camera position and forward (v2, W10-4), sent on the same
    /// reliable sequenced pipeline as Request (so one sent right before a rev-on request arrives
    /// first). The server keeps the current holder's last one and cuts along it while it is fresh
    /// and plausible (<see cref="ChainsawCutAxisRules.JudgeBarPose"/>), from that camera while it
    /// passes <see cref="ChainsawCutAxisRules.JudgeBarPoseEye"/>.
    /// A host holder never sends one: the server reads its own first-person bar.
    /// <b>State</b> (server to everyone) is the whole <see cref="ChainsawState"/>, sent on every
    /// transition and as a heartbeat; named messages are not replayed, so the heartbeat (every
    /// <see cref="ChainsawRules.HeartbeatIdleSeconds"/> even for a saw nobody holds) is also how a
    /// late joiner learns the meter and the start pulls (n of N). v3 (#675 W8-C3) appends the
    /// server's own <c>Cut Interval Seconds</c>: the key is per peer and the server's decides the
    /// ticks, so every client sizes the contact holds by it, never by its own. A new host
    /// sends only v3; v2 is still decoded for an old host, with the interval left unknown
    /// (<see cref="ChainsawRules.UnknownHostCutIntervalSeconds"/>).
    /// <b>ContactEvent</b> (server to everyone, #765) is one contact of one damage tick: a
    /// creature, a player, another damageable or the world surface, encoded by
    /// <see cref="ChainsawContactWire"/>. The server presents exactly the bytes it sends, decoded
    /// by the same reader, so every peer draws bit-identical values (the world mark's anchor probe
    /// included); no collider travels. Damage itself travels through vanilla's own hit RPCs. It
    /// replaces Contact v1 and WorldContact v1/v2, so an old host's contacts are not drawn by a
    /// new client.
    /// <b>Lift</b> (#765 W9-B) is the holder's first-person wall lift as one byte
    /// (<see cref="ChainsawRules.QuantizeLift"/>), with the weapon id and the holder's slot
    /// (<see cref="ChainsawContactWire.HolderByte"/>), <see cref="ChainsawRules.LiftPayloadBytes"/>
    /// in all: holder client to server, then the server's relay to everyone, both under
    /// <see cref="ChainsawRules.ShouldSendLift"/>, and the server re-sends a non-zero lift every
    /// <see cref="ChainsawRules.LiftHeartbeatSeconds"/> for a late joiner. A host holder never
    /// sends one: the server samples its own first-person lift. It only poses the holder's
    /// third-person body; nothing judges a cut by it.
    ///
    /// Clients take State, ContactEvent and the Lift relay from the server only, and the server
    /// ignores its own loopback of all three: it applied or presented them before sending.
    /// </summary>
    internal static class ChainsawNet
    {
        // Versioned names, as RocketNet's: a payload change bumps the name, and a mismatched name
        // resolves no handler, which is a clean failure.
        private const string RequestMessage = "Y4NGZ_Chainsaw_Request_v1";
        private const string StateMessage = "Y4NGZ_Chainsaw_State_v3";
        // Decoded only, for an old host; never sent (#675 W8-C3).
        private const string StateMessageV2 = "Y4NGZ_Chainsaw_State_v2";

        /// <summary>A ContactEvent's bytes as received, decoded in place (#765); the handlers run on
        /// the main thread one at a time, so one buffer serves every message.</summary>
        private static readonly byte[] ContactReceiveBuffer = new byte[ChainsawContactWire.MaxBytes];

        private static readonly WeaponMessageChannel Channel =
            new WeaponMessageChannel("BetterArmory.ChainsawNet", "[Y4NGZChainsaw] ", "Malformed {0} message");

        /// <summary>Idempotent; called from <see cref="Y4NGZWeaponNet.RegisterHandlers"/>, so the
        /// chainsaw messages bind at every hook the weapon messages do.</summary>
        internal static void RegisterHandlers(CustomMessagingManager messaging)
        {
            Channel.Register(messaging, "Chainsaw message handler registration failed: ", messaging =>
            {
                messaging.RegisterNamedMessageHandler(RequestMessage, OnRequestMessage);
                messaging.RegisterNamedMessageHandler(ChainsawCutAxisRules.BarPoseMessage, OnBarPoseMessage);
                messaging.RegisterNamedMessageHandler(StateMessage, OnStateMessage);
                messaging.RegisterNamedMessageHandler(ChainsawContactWire.MessageName, OnContactEventMessage);
                messaging.RegisterNamedMessageHandler(ChainsawRules.LiftMessage, OnLiftMessage);
                messaging.RegisterNamedMessageHandler(StateMessageV2, OnStateMessageV2);
                Plugin.Log?.LogInfo("[Y4NGZChainsaw] Chainsaw named-message handlers registered.");
                LogCreatureBloodStatus();
            });
        }

        /// <summary>Disconnect: disarm the latch so the next session re-registers.</summary>
        internal static void Reset() => Channel.Reset();

        /// <summary>
        /// One ungated line per session, at registration (BepInEx's plugin table is complete by
        /// then): whether a chainsaw cut on a creature can bleed at all. The blood path itself
        /// (<see cref="WeaponCreatureBlood"/>) logs only once-per-session lines about BloodFX (absent,
        /// its blood unavailable, or an API missing).
        /// </summary>
        private static void LogCreatureBloodStatus()
        {
            bool present = WeaponCreatureBlood.BloodFxPluginPresent();
            bool enabled = Plugin.WeaponsCreatureBlood != null
                ? Plugin.WeaponsCreatureBlood.Value
                : WeaponCreatureBlood.Enabled;
            Plugin.Log?.LogInfo(
                $"[Y4NGZChainsaw] Creature blood: BloodFX present={(present ? "yes" : "no")}, " +
                $"Creature Blood enabled={(enabled ? "yes" : "no")}");
        }

        // -----------------------------------------------------------------------------------------
        // Request
        // -----------------------------------------------------------------------------------------

        /// <summary>Holder client only: one predicted input, for the server to judge.</summary>
        internal static void SendRequest(ulong weaponNetworkObjectId, byte kind, bool on, ushort seq)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || manager.IsServer)
                return;

            var writer = new FastBufferWriter(ChainsawRules.RequestPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(weaponNetworkObjectId);
                writer.WriteValueSafe(kind);
                writer.WriteValueSafe((byte)(on ? 1 : 0));
                writer.WriteValueSafe(seq);
                messaging.SendNamedMessage(
                    RequestMessage, NetworkManager.ServerClientId, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.ChainsawNet.send.request", 30))
                    Plugin.Log?.LogWarning($"[Y4NGZChainsaw] Request send failed: {e.Message}");
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnRequestMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                reader.ReadValueSafe(out ulong weaponNetworkObjectId);
                reader.ReadValueSafe(out byte kind);
                reader.ReadValueSafe(out byte on);
                reader.ReadValueSafe(out ushort seq);

                // Requests are the server's to judge. The host's own input never travels (the
                // driver applies it directly), so a loopback is not a request either.
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || !manager.IsServer || senderClientId == manager.LocalClientId)
                    return;

                if (kind != ChainsawRules.RequestRev && kind != ChainsawRules.RequestPull)
                {
                    Channel.LogMalformed("request", senderClientId, "unknown kind " + kind);
                    return;
                }

                // The holder check (not ownership) lives in ServerOnRequest: a request from anyone
                // but the current holder is NotHolder and changes nothing.
                ChainsawDriver driver = WeaponMessageChannel.ResolveSpawned<ChainsawDriver>(weaponNetworkObjectId);
                if (driver != null)
                    driver.ServerOnRequest(senderClientId, kind, on != 0, seq);
            }
            catch (Exception e)
            {
                Channel.LogMalformed("request", senderClientId, e.Message);
            }
        }

        // -----------------------------------------------------------------------------------------
        // Bar pose
        // -----------------------------------------------------------------------------------------

        /// <summary>Holder client only (#765): the first-person bar it sees and its own camera, world
        /// space, as <see cref="ChainsawCutAxisRules.BarPosePayloadBytes"/>: weapon id, base xyz,
        /// tip xyz, eye xyz, forward xyz (W10-4 v2). On Request's reliable sequenced pipeline, so a
        /// pose sent right before a rev-on request reaches the server first.</summary>
        internal static void SendBarPose(ulong weaponNetworkObjectId, Vector3 barBase, Vector3 barTip, Vector3 eye, Vector3 forward)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || manager.IsServer)
                return;

            var writer = new FastBufferWriter(ChainsawCutAxisRules.BarPosePayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(weaponNetworkObjectId);
                writer.WriteValueSafe(barBase.x);
                writer.WriteValueSafe(barBase.y);
                writer.WriteValueSafe(barBase.z);
                writer.WriteValueSafe(barTip.x);
                writer.WriteValueSafe(barTip.y);
                writer.WriteValueSafe(barTip.z);
                writer.WriteValueSafe(eye.x);
                writer.WriteValueSafe(eye.y);
                writer.WriteValueSafe(eye.z);
                writer.WriteValueSafe(forward.x);
                writer.WriteValueSafe(forward.y);
                writer.WriteValueSafe(forward.z);
                if (!Channel.HasExpectedSize(writer, ChainsawCutAxisRules.BarPosePayloadBytes, "bar pose"))
                    return;
                messaging.SendNamedMessage(
                    ChainsawCutAxisRules.BarPoseMessage, NetworkManager.ServerClientId, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.ChainsawNet.send.barPose", 30))
                    Plugin.Log?.LogWarning($"[Y4NGZChainsaw] Bar pose send failed: {e.Message}");
            }
            finally
            {
                writer.Dispose();
            }
        }

        /// <summary>Server only; the host's own holder never sends one, so a loopback is ignored.
        /// A pose with any non-finite value (bar, eye or forward) is dropped here; the holder check
        /// lives in <see cref="ChainsawDriver.ServerOnBarPose"/>.</summary>
        private static void OnBarPoseMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || !manager.IsServer || senderClientId == manager.LocalClientId)
                    return;

                reader.ReadValueSafe(out ulong weaponNetworkObjectId);
                reader.ReadValueSafe(out float bx);
                reader.ReadValueSafe(out float by);
                reader.ReadValueSafe(out float bz);
                reader.ReadValueSafe(out float tx);
                reader.ReadValueSafe(out float ty);
                reader.ReadValueSafe(out float tz);
                reader.ReadValueSafe(out float ex);
                reader.ReadValueSafe(out float ey);
                reader.ReadValueSafe(out float ez);
                reader.ReadValueSafe(out float fx);
                reader.ReadValueSafe(out float fy);
                reader.ReadValueSafe(out float fz);

                var barBase = new Vector3(bx, by, bz);
                var barTip = new Vector3(tx, ty, tz);
                var eye = new Vector3(ex, ey, ez);
                var forward = new Vector3(fx, fy, fz);
                if (!IsFinite(barBase) || !IsFinite(barTip) || !IsFinite(eye) || !IsFinite(forward))
                {
                    Channel.LogMalformed("bar pose", senderClientId, "non-finite value");
                    return;
                }

                ChainsawDriver driver = WeaponMessageChannel.ResolveSpawned<ChainsawDriver>(weaponNetworkObjectId);
                if (driver != null)
                    driver.ServerOnBarPose(senderClientId, barBase, barTip, eye, forward);
            }
            catch (Exception e)
            {
                Channel.LogMalformed("bar pose", senderClientId, e.Message);
            }
        }

        /// <summary>No coordinate is NaN or infinite.</summary>
        private static bool IsFinite(Vector3 v) =>
            ChainsawRules.IsFinite(v.x) && ChainsawRules.IsFinite(v.y) && ChainsawRules.IsFinite(v.z);

        // -----------------------------------------------------------------------------------------
        // Lift
        // -----------------------------------------------------------------------------------------

        /// <summary>Holder client only (#765 W9-B): its first-person wall lift, as
        /// <see cref="ChainsawRules.LiftPayloadBytes"/>: weapon id, holder slot, lift byte. On
        /// Request's reliable sequenced pipeline.</summary>
        internal static void SendLift(ulong weaponNetworkObjectId, byte holderSlot, byte lift)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || manager.IsServer)
                return;

            var writer = new FastBufferWriter(ChainsawRules.LiftPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(weaponNetworkObjectId);
                writer.WriteValueSafe(holderSlot);
                writer.WriteValueSafe(lift);
                if (!Channel.HasExpectedSize(writer, ChainsawRules.LiftPayloadBytes, "lift"))
                    return;
                messaging.SendNamedMessage(
                    ChainsawRules.LiftMessage, NetworkManager.ServerClientId, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.ChainsawNet.send.lift", 30))
                    Plugin.Log?.LogWarning($"[Y4NGZChainsaw] Lift send failed: {e.Message}");
            }
            finally
            {
                writer.Dispose();
            }
        }

        /// <summary>Server only (#765 W9-B): the holder's lift, relayed to everyone in the layout
        /// <see cref="SendLift"/> writes.</summary>
        internal static void PublishLift(ulong weaponNetworkObjectId, byte holderSlot, byte lift)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer)
                return;

            var writer = new FastBufferWriter(ChainsawRules.LiftPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(weaponNetworkObjectId);
                writer.WriteValueSafe(holderSlot);
                writer.WriteValueSafe(lift);
                if (!Channel.HasExpectedSize(writer, ChainsawRules.LiftPayloadBytes, "lift"))
                    return;
                messaging.SendNamedMessageToAll(ChainsawRules.LiftMessage, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.ChainsawNet.publish.lift", 30))
                    Plugin.Log?.LogWarning($"[Y4NGZChainsaw] Lift publish failed: {e.Message}");
            }
            finally
            {
                writer.Dispose();
            }
        }

        /// <summary>
        /// Both directions' one handler (#765 W9-B), its role by <c>IsServer</c>. A payload that is
        /// not exactly <see cref="ChainsawRules.LiftPayloadBytes"/> is malformed. The server drops
        /// its own loopback and keeps a holder's lift only from that holder's own client
        /// (<see cref="ChainsawDriver.ServerOnLift"/>); a client takes the server's relay only
        /// (<see cref="ChainsawDriver.OnLiftReceived"/>, which drops another holder's and the local
        /// holder's own).
        /// </summary>
        private static void OnLiftMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null)
                    return;

                bool server = manager.IsServer;
                if (server ? senderClientId == manager.LocalClientId : Channel.RejectsSender(senderClientId, "lift"))
                    return;

                int length = reader.Length - reader.Position;
                if (length != ChainsawRules.LiftPayloadBytes)
                {
                    Channel.LogMalformed("lift", senderClientId, "payload is " + length + " bytes");
                    return;
                }

                reader.ReadValueSafe(out ulong weaponNetworkObjectId);
                reader.ReadValueSafe(out byte holderSlot);
                reader.ReadValueSafe(out byte lift);

                ChainsawDriver driver = WeaponMessageChannel.ResolveSpawned<ChainsawDriver>(weaponNetworkObjectId);
                if (driver == null)
                    return;
                if (server)
                    driver.ServerOnLift(senderClientId, holderSlot, lift);
                else
                    driver.OnLiftReceived(holderSlot, lift);
            }
            catch (Exception e)
            {
                Channel.LogMalformed("lift", senderClientId, e.Message);
            }
        }

        // -----------------------------------------------------------------------------------------
        // State
        // -----------------------------------------------------------------------------------------

        /// <summary>Server only. The whole authoritative state, to everyone, as State v3: weapon
        /// id, meter, budget, pull elapsed, pull duration, flags, pull serial, ack, start pulls,
        /// pulls to start, then the server's own <paramref name="cutIntervalSeconds"/> (#675 W8-C3,
        /// <see cref="ChainsawRules.StatePayloadBytes"/>).</summary>
        internal static void PublishState(ulong weaponNetworkObjectId, in ChainsawState state, float cutIntervalSeconds)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer)
                return;

            var writer = new FastBufferWriter(ChainsawRules.StatePayloadBytes, Allocator.Temp);
            try
            {
                // The v2 fields in the v2 order, then the cut interval.
                writer.WriteValueSafe(weaponNetworkObjectId);
                writer.WriteValueSafe(state.MeterSeconds);
                writer.WriteValueSafe(state.BudgetSeconds);
                writer.WriteValueSafe(state.PullElapsed);
                writer.WriteValueSafe(state.PullDuration);
                writer.WriteValueSafe((byte)ChainsawRules.PackFlags(state));
                writer.WriteValueSafe(state.PullSerial);
                writer.WriteValueSafe(state.AckSeq);
                writer.WriteValueSafe(state.StartPulls);
                writer.WriteValueSafe(state.PullsToStart);
                writer.WriteValueSafe(cutIntervalSeconds);
                if (!Channel.HasExpectedSize(writer, ChainsawRules.StatePayloadBytes, "state"))
                    return;
                messaging.SendNamedMessageToAll(StateMessage, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.ChainsawNet.publish.state", 30))
                    Plugin.Log?.LogWarning($"[Y4NGZChainsaw] State publish failed: {e.Message}");
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnStateMessage(ulong senderClientId, FastBufferReader reader) =>
            ReceiveState(senderClientId, reader, true);

        /// <summary>An old host's v2 State: the v3 fields without the server's cut interval, which
        /// stays unknown (<see cref="ChainsawRules.UnknownHostCutIntervalSeconds"/>), as the old
        /// host never said it.</summary>
        private static void OnStateMessageV2(ulong senderClientId, FastBufferReader reader) =>
            ReceiveState(senderClientId, reader, false);

        /// <summary>Both State versions' one reader: the v2 fields in order, then the server's cut
        /// interval for v3 only, then the sender gate, the loopback skip and the finite check (a
        /// non-finite meter or pull drops the message); the interval goes through
        /// <see cref="ChainsawRules.SanitizeHostCutInterval"/> and is unknown for v2.</summary>
        private static void ReceiveState(ulong senderClientId, FastBufferReader reader, bool isV3)
        {
            string message = isV3 ? "state" : "state v2";
            try
            {
                reader.ReadValueSafe(out ulong weaponNetworkObjectId);
                reader.ReadValueSafe(out float meter);
                reader.ReadValueSafe(out float budget);
                reader.ReadValueSafe(out float pullElapsed);
                reader.ReadValueSafe(out float pullDuration);
                reader.ReadValueSafe(out byte flags);
                reader.ReadValueSafe(out ushort pullSerial);
                reader.ReadValueSafe(out ushort ackSeq);
                reader.ReadValueSafe(out byte startPulls);
                reader.ReadValueSafe(out byte pullsToStart);
                float cutInterval = ChainsawRules.UnknownHostCutIntervalSeconds;
                if (isV3)
                    reader.ReadValueSafe(out cutInterval);

                if (Channel.RejectsSender(senderClientId, message))
                    return;

                // The server's state is already its own; this is its loopback.
                NetworkManager manager = NetworkManager.Singleton;
                if (manager != null && manager.IsServer)
                    return;

                if (!ChainsawRules.IsFinite(meter) || !ChainsawRules.IsFinite(budget)
                    || !ChainsawRules.IsFinite(pullElapsed) || !ChainsawRules.IsFinite(pullDuration))
                {
                    Channel.LogMalformed(message, senderClientId, "non-finite value");
                    return;
                }

                var snapshot = new ChainsawState
                {
                    MeterSeconds = meter,
                    BudgetSeconds = budget,
                    PullElapsed = pullElapsed,
                    PullDuration = pullDuration,
                    PullSerial = pullSerial,
                    AckSeq = ackSeq,
                };
                ChainsawRules.UnpackFlags((ChainsawStateFlags)flags, ref snapshot);
                ChainsawRules.UnpackStart(startPulls, pullsToStart, ref snapshot);

                ChainsawDriver driver = WeaponMessageChannel.ResolveSpawned<ChainsawDriver>(weaponNetworkObjectId);
                if (driver != null)
                    driver.OnStateReceived(snapshot, ChainsawRules.SanitizeHostCutInterval(cutInterval));
            }
            catch (Exception e)
            {
                Channel.LogMalformed(message, senderClientId, e.Message);
            }
        }

        // -----------------------------------------------------------------------------------------
        // Contact event
        // -----------------------------------------------------------------------------------------

        /// <summary>Server only (#765): one contact event's exact bytes, as
        /// <see cref="ChainsawContactWire.Write"/> wrote them and the server itself already decoded,
        /// to everyone; the server presents its decoded copy after this send. A length outside the
        /// codec's framing is never sent.</summary>
        internal static void PublishContactEvent(byte[] buffer, int length)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer || buffer == null
                || length < ChainsawContactWire.FixedBytes || length > ChainsawContactWire.MaxBytes
                || length > buffer.Length)
                return;

            var writer = new FastBufferWriter(length, Allocator.Temp);
            try
            {
                writer.WriteBytesSafe(buffer, length);
                if (!Channel.HasExpectedSize(writer, length, "contact event"))
                    return;
                messaging.SendNamedMessageToAll(ChainsawContactWire.MessageName, writer, NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.ChainsawNet.publish.contactEvent", 30))
                    Plugin.Log?.LogWarning($"[Y4NGZChainsaw] Contact event publish failed: {e.Message}");
            }
            finally
            {
                writer.Dispose();
            }
        }

        /// <summary>Client: one contact event from the server (#765), decoded by the same reader
        /// the server used on its own bytes (<see cref="ChainsawContactWire.TryRead"/>, against this
        /// peer's surface table), then presented by its saw
        /// (<see cref="ChainsawDriver.PresentContactEvent"/>). The creature is found through its
        /// spawned <c>NetworkObject</c> there, with no <c>EnemyAICollisionDetect</c> required. A
        /// saw not spawned here still draws today's standalone impact for a creature (at the
        /// bone-local point rebuilt from this peer's bone, <see cref="ChainsawDriver.TryResolveCreatureTarget"/>)
        /// or a world surface; a release (<see cref="ChainsawContactWire.IsRelease"/>, #765 W11-A)
        /// for such a saw has nothing to end and draws nothing.</summary>
        private static void OnContactEventMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                if (Channel.RejectsSender(senderClientId, "contact event"))
                    return;

                // The server presented its own event before sending; this is its loopback.
                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || manager.IsServer)
                    return;

                int length = reader.Length - reader.Position;
                if (length < ChainsawContactWire.FixedBytes || length > ChainsawContactWire.MaxBytes)
                {
                    Channel.LogMalformed("contact event", senderClientId, "payload is " + length + " bytes");
                    return;
                }

                byte[] buffer = ContactReceiveBuffer;
                reader.ReadBytesSafe(ref buffer, length);
                StartOfRound round = StartOfRound.Instance;
                int surfaceCount = round != null && round.footstepSurfaces != null ? round.footstepSurfaces.Length : 0;
                if (!ChainsawContactWire.TryRead(buffer, length, surfaceCount, out ChainsawContactEvent contact))
                {
                    Channel.LogMalformed("contact event", senderClientId, "undecodable payload");
                    return;
                }

                ChainsawDriver driver = WeaponMessageChannel.ResolveSpawned<ChainsawDriver>(contact.WeaponId);
                if (driver != null)
                {
                    driver.PresentContactEvent(in contact, fromHost: false);
                    return;
                }

                // A release carries no contact to draw (#765 W11-A).
                if (ChainsawContactWire.IsRelease(contact.Flags))
                    return;

                if (contact.Kind == ChainsawContactKind.Creature)
                {
                    if (ChainsawDriver.TryResolveCreatureTarget(
                            in contact, out _, out _, out Collider collider, out Vector3 point, out Vector3 normal))
                        WeaponHostingApi.PlayCreatureImpact(point, normal, collider, WeaponCatalog.ChainsawId);
                }
                else if (contact.Kind == ChainsawContactKind.World)
                {
                    // No collider: a flagged mark is parented only to the static surface the anchor
                    // probe finds at this (point, normal), as on every other peer (#722).
                    WeaponHostingApi.PlayWorldImpact(
                        new Vector3(contact.PointX, contact.PointY, contact.PointZ),
                        new Vector3(contact.NormalX, contact.NormalY, contact.NormalZ),
                        null,
                        contact.SurfaceIndex,
                        (WeaponWorldImpactFamily)contact.Family,
                        ChainsawRules.WorldContactDrawKind(contact.Flags),
                        new Vector3(contact.StrikeX, contact.StrikeY, contact.StrikeZ),
                        WeaponCatalog.ChainsawId,
                        playSurfaceAudio: false);
                }
            }
            catch (Exception e)
            {
                Channel.LogMalformed("contact event", senderClientId, e.Message);
            }
        }
    }
}
