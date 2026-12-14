using System;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Server-authoritative named messages for Net Gun shots: Launch and Impact/SnapOff.
    /// Snare state itself replicates through <see cref="Control.EnemyControlNet"/> and
    /// <see cref="Control.PlayerControlNet"/>.
    /// </summary>
    internal static class NetGunNet
    {
        private const string LaunchMessage = "Y4NGZ_NetGun_Launch_v1";
        private const string ImpactMessage = "Y4NGZ_NetGun_Impact_v1";

        private const int LaunchPayloadBytes =
            sizeof(ulong) + sizeof(uint) * 2 + sizeof(float) * 9 + sizeof(ulong);
        private const int ImpactPayloadBytes =
            sizeof(uint) + sizeof(byte) + sizeof(float) * 3;

        private static readonly NamedMessageLatch Latch = new NamedMessageLatch();
        private static float _nextSenderRejectionLog;

        internal static void RegisterHandlers(CustomMessagingManager messaging)
        {
            if (messaging == null || !Latch.TryArm(messaging, NetworkManager.Singleton?.ShutdownInProgress ?? true))
                return;

            try
            {
                messaging.RegisterNamedMessageHandler(LaunchMessage, OnLaunchMessage);
                messaging.RegisterNamedMessageHandler(ImpactMessage, OnImpactMessage);
                Plugin.Log?.LogInfo("[Y4NGZNetGun] Net Gun named-message handlers registered.");
            }
            catch (Exception e)
            {
                Latch.Disarm();
                Plugin.Log?.LogWarning($"[Y4NGZNetGun] Handler registration failed: {e.Message}");
            }
        }

        internal static void Reset()
        {
            Latch.Disarm();
        }

        internal static void PublishLaunch(
            ulong weaponNetworkObjectId, uint shotId, uint netId, Vector3 spawn, Vector3 direction,
            float speed, float gravity, float maxRange, ulong shooterClientId)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer)
                return;

            var writer = new FastBufferWriter(LaunchPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(weaponNetworkObjectId);
                writer.WriteValueSafe(shotId);
                writer.WriteValueSafe(netId);
                writer.WriteValueSafe(spawn.x);
                writer.WriteValueSafe(spawn.y);
                writer.WriteValueSafe(spawn.z);
                writer.WriteValueSafe(direction.x);
                writer.WriteValueSafe(direction.y);
                writer.WriteValueSafe(direction.z);
                writer.WriteValueSafe(speed);
                writer.WriteValueSafe(gravity);
                writer.WriteValueSafe(maxRange);
                writer.WriteValueSafe(shooterClientId);
                messaging.SendNamedMessageToAll(LaunchMessage, writer);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZNetGun] Launch publish failed: {e.Message}");
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnLaunchMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                reader.ReadValueSafe(out ulong weaponNetworkObjectId);
                reader.ReadValueSafe(out uint shotId);
                reader.ReadValueSafe(out uint netId);
                reader.ReadValueSafe(out float sx);
                reader.ReadValueSafe(out float sy);
                reader.ReadValueSafe(out float sz);
                reader.ReadValueSafe(out float dx);
                reader.ReadValueSafe(out float dy);
                reader.ReadValueSafe(out float dz);
                reader.ReadValueSafe(out float speed);
                reader.ReadValueSafe(out float gravity);
                reader.ReadValueSafe(out float maxRange);
                reader.ReadValueSafe(out ulong shooterClientId);

                if (RejectsSender(senderClientId, "launch"))
                    return;

                var dir = new Vector3(dx, dy, dz);
                if (!AllFinite(sx, sy, sz, dx, dy, dz)
                    || !NetGunRules.IsFinite(speed)
                    || !NetGunRules.IsFinite(gravity)
                    || !NetGunRules.IsFinite(maxRange)
                    || dir.sqrMagnitude < 1e-6f)
                {
                    return;
                }

                NetProjectile.OnLaunchReceived(
                    weaponNetworkObjectId, shotId, netId, new Vector3(sx, sy, sz), dir.normalized,
                    speed, gravity, maxRange, shooterClientId);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZNetGun] Malformed launch from {senderClientId}: {e.Message}");
            }
        }

        internal static void PublishImpact(uint netId, NetHitOutcome outcome, Vector3 position)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager != null && !manager.IsServer)
                return;

            NetProjectile.ApplyImpactVisual(netId, outcome, position);

            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null)
                return;

            var writer = new FastBufferWriter(ImpactPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(netId);
                writer.WriteValueSafe((byte)outcome);
                writer.WriteValueSafe(position.x);
                writer.WriteValueSafe(position.y);
                writer.WriteValueSafe(position.z);
                messaging.SendNamedMessageToAll(ImpactMessage, writer);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZNetGun] Impact publish failed: {e.Message}");
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnImpactMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                reader.ReadValueSafe(out uint netId);
                reader.ReadValueSafe(out byte outcomeByte);
                reader.ReadValueSafe(out float px);
                reader.ReadValueSafe(out float py);
                reader.ReadValueSafe(out float pz);

                if (RejectsSender(senderClientId, "impact"))
                    return;

                NetworkManager manager = NetworkManager.Singleton;
                if (manager != null && manager.IsServer)
                    return;

                if (!NetGunRules.IsFinite(px) || !NetGunRules.IsFinite(py) || !NetGunRules.IsFinite(pz))
                    return;

                NetHitOutcome outcome = outcomeByte <= (byte)NetHitOutcome.SnarePlayer
                    ? (NetHitOutcome)outcomeByte
                    : NetHitOutcome.MissOrWorld;

                NetProjectile.ApplyImpactVisual(netId, outcome, new Vector3(px, py, pz));
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZNetGun] Malformed impact from {senderClientId}: {e.Message}");
            }
        }

        private static bool RejectsSender(ulong senderClientId, string message)
        {
            if (senderClientId == NetworkManager.ServerClientId)
                return false;
            if (Time.unscaledTime >= _nextSenderRejectionLog)
            {
                _nextSenderRejectionLog = Time.unscaledTime + 2f;
                Plugin.Log?.LogMessage($"[Y4NGZNetGun] rejected {message} from non-server sender={senderClientId}");
            }
            return true;
        }

        private static bool AllFinite(float a, float b, float c, float d, float e, float f) =>
            NetGunRules.IsFinite(a) && NetGunRules.IsFinite(b) && NetGunRules.IsFinite(c)
            && NetGunRules.IsFinite(d) && NetGunRules.IsFinite(e) && NetGunRules.IsFinite(f);
    }
}
