using System;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Server-authoritative named messages for 40mm Grenade Launcher projectiles:
    /// Launch, sub-arming Bounce, and Detonate. Mirrors <see cref="RocketNet"/>: no RPCs or
    /// NetworkVariables, server-only authority, finite payload checks, loopback guarded.
    /// </summary>
    internal static class GrenadeLauncherNet
    {
        private const string LaunchMessage = "Y4NGZ_GL_Launch_v1";
        private const string BounceMessage = "Y4NGZ_GL_Bounce_v1";
        private const string DetonateMessage = "Y4NGZ_GL_Detonate_v1";

        private const int LaunchPayloadBytes =
            sizeof(ulong) + sizeof(uint) * 2 + sizeof(float) * 11 + sizeof(ulong);
        private const int BouncePayloadBytes =
            sizeof(uint) + sizeof(float) * 7 + sizeof(byte);
        private const int DetonatePayloadBytes =
            sizeof(ulong) + sizeof(uint) + sizeof(float) * 6 + sizeof(byte) + sizeof(ulong) + sizeof(ulong)
            + sizeof(float) * 2 + sizeof(int) * 2 + sizeof(byte);

        private static readonly NamedMessageLatch Latch = new NamedMessageLatch();
        private static float _nextSenderRejectionLog;

        internal static void RegisterHandlers(CustomMessagingManager messaging)
        {
            if (messaging == null || !Latch.TryArm(messaging, NetworkManager.Singleton?.ShutdownInProgress ?? true))
                return;

            try
            {
                messaging.RegisterNamedMessageHandler(LaunchMessage, OnLaunchMessage);
                messaging.RegisterNamedMessageHandler(BounceMessage, OnBounceMessage);
                messaging.RegisterNamedMessageHandler(DetonateMessage, OnDetonateMessage);
                Plugin.Log?.LogInfo("[Y4NGZGL] Grenade launcher named-message handlers registered.");
            }
            catch (Exception e)
            {
                Latch.Disarm();
                Plugin.Log?.LogWarning($"[Y4NGZGL] Handler registration failed: {e.Message}");
            }
        }

        internal static void Reset()
        {
            Latch.Disarm();
        }

        internal static void PublishLaunch(
            ulong weaponNetworkObjectId, uint shotId, uint grenadeId, Vector3 spawn, Vector3 direction,
            float speed, float gravity, float armingDistance, float fallbackFuse, float maxFlight,
            ulong shooterClientId)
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
                writer.WriteValueSafe(grenadeId);
                writer.WriteValueSafe(spawn.x);
                writer.WriteValueSafe(spawn.y);
                writer.WriteValueSafe(spawn.z);
                writer.WriteValueSafe(direction.x);
                writer.WriteValueSafe(direction.y);
                writer.WriteValueSafe(direction.z);
                writer.WriteValueSafe(speed);
                writer.WriteValueSafe(gravity);
                writer.WriteValueSafe(armingDistance);
                writer.WriteValueSafe(fallbackFuse);
                writer.WriteValueSafe(maxFlight);
                writer.WriteValueSafe(shooterClientId);
                messaging.SendNamedMessageToAll(LaunchMessage, writer);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZGL] Launch publish failed: {e.Message}");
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
                reader.ReadValueSafe(out uint grenadeId);
                reader.ReadValueSafe(out float sx);
                reader.ReadValueSafe(out float sy);
                reader.ReadValueSafe(out float sz);
                reader.ReadValueSafe(out float dx);
                reader.ReadValueSafe(out float dy);
                reader.ReadValueSafe(out float dz);
                reader.ReadValueSafe(out float speed);
                reader.ReadValueSafe(out float gravity);
                reader.ReadValueSafe(out float armingDistance);
                reader.ReadValueSafe(out float fallbackFuse);
                reader.ReadValueSafe(out float maxFlight);
                reader.ReadValueSafe(out ulong shooterClientId);

                if (RejectsSender(senderClientId, "launch"))
                    return;

                var direction = new Vector3(dx, dy, dz);
                if (!AllFinite(sx, sy, sz, dx, dy, dz)
                    || !GrenadeLauncherRules.IsFinite(speed)
                    || !GrenadeLauncherRules.IsFinite(gravity)
                    || !GrenadeLauncherRules.IsFinite(armingDistance)
                    || !GrenadeLauncherRules.IsFinite(fallbackFuse)
                    || !GrenadeLauncherRules.IsFinite(maxFlight)
                    || direction.sqrMagnitude < 1e-6f)
                {
                    return;
                }

                GrenadeLauncherProjectile.OnLaunchReceived(
                    weaponNetworkObjectId, shotId, grenadeId, new Vector3(sx, sy, sz), direction.normalized,
                    speed, gravity, armingDistance, fallbackFuse, maxFlight, shooterClientId);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZGL] Malformed launch message from {senderClientId}: {e.Message}");
            }
        }

        internal static void PublishBounce(
            uint grenadeId, Vector3 position, Vector3 newVelocity, float fallbackFuseRemaining, int bounceCount)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null || !manager.IsServer)
                return;

            var writer = new FastBufferWriter(BouncePayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(grenadeId);
                writer.WriteValueSafe(position.x);
                writer.WriteValueSafe(position.y);
                writer.WriteValueSafe(position.z);
                writer.WriteValueSafe(newVelocity.x);
                writer.WriteValueSafe(newVelocity.y);
                writer.WriteValueSafe(newVelocity.z);
                writer.WriteValueSafe(fallbackFuseRemaining);
                writer.WriteValueSafe((byte)Mathf.Clamp(bounceCount, 0, 255));
                messaging.SendNamedMessageToAll(BounceMessage, writer);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZGL] Bounce publish failed: {e.Message}");
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnBounceMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                reader.ReadValueSafe(out uint grenadeId);
                reader.ReadValueSafe(out float px);
                reader.ReadValueSafe(out float py);
                reader.ReadValueSafe(out float pz);
                reader.ReadValueSafe(out float vx);
                reader.ReadValueSafe(out float vy);
                reader.ReadValueSafe(out float vz);
                reader.ReadValueSafe(out float fallbackFuseRemaining);
                reader.ReadValueSafe(out byte bounceCount);

                if (RejectsSender(senderClientId, "bounce"))
                    return;

                NetworkManager manager = NetworkManager.Singleton;
                if (manager != null && manager.IsServer)
                    return;

                if (!AllFinite(px, py, pz, vx, vy, vz) || !GrenadeLauncherRules.IsFinite(fallbackFuseRemaining))
                    return;

                GrenadeLauncherProjectile.OnBounceReceived(
                    grenadeId, new Vector3(px, py, pz), new Vector3(vx, vy, vz), fallbackFuseRemaining, bounceCount);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZGL] Malformed bounce message from {senderClientId}: {e.Message}");
            }
        }

        internal static void PublishDetonation(
            ulong weaponNetworkObjectId, uint grenadeId, Vector3 position, Vector3 direction,
            bool hasDirectHitEnemy, ulong enemyNetworkObjectId, ulong shooterClientId,
            float killRange, float damageRange, int playerDamage, int directHitDamage, bool selfDamage)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager != null && !manager.IsServer)
                return;

            GrenadeLauncherProjectile.ApplyDetonation(
                weaponNetworkObjectId, grenadeId, position, direction, hasDirectHitEnemy, enemyNetworkObjectId,
                shooterClientId, killRange, damageRange, playerDamage, directHitDamage, selfDamage);

            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null)
                return;

            var writer = new FastBufferWriter(DetonatePayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(weaponNetworkObjectId);
                writer.WriteValueSafe(grenadeId);
                writer.WriteValueSafe(position.x);
                writer.WriteValueSafe(position.y);
                writer.WriteValueSafe(position.z);
                writer.WriteValueSafe(direction.x);
                writer.WriteValueSafe(direction.y);
                writer.WriteValueSafe(direction.z);
                writer.WriteValueSafe((byte)(hasDirectHitEnemy ? 1 : 0));
                writer.WriteValueSafe(enemyNetworkObjectId);
                writer.WriteValueSafe(shooterClientId);
                writer.WriteValueSafe(killRange);
                writer.WriteValueSafe(damageRange);
                writer.WriteValueSafe(playerDamage);
                writer.WriteValueSafe(directHitDamage);
                writer.WriteValueSafe((byte)(selfDamage ? 1 : 0));
                messaging.SendNamedMessageToAll(DetonateMessage, writer);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZGL] Detonate publish failed: {e.Message}");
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
                reader.ReadValueSafe(out ulong weaponNetworkObjectId);
                reader.ReadValueSafe(out uint grenadeId);
                reader.ReadValueSafe(out float px);
                reader.ReadValueSafe(out float py);
                reader.ReadValueSafe(out float pz);
                reader.ReadValueSafe(out float dx);
                reader.ReadValueSafe(out float dy);
                reader.ReadValueSafe(out float dz);
                reader.ReadValueSafe(out byte hasEnemy);
                reader.ReadValueSafe(out ulong enemyNetworkObjectId);
                reader.ReadValueSafe(out ulong shooterClientId);
                reader.ReadValueSafe(out float killRange);
                reader.ReadValueSafe(out float damageRange);
                reader.ReadValueSafe(out int playerDamage);
                reader.ReadValueSafe(out int directHitDamage);
                reader.ReadValueSafe(out byte selfDamage);

                if (RejectsSender(senderClientId, "detonate"))
                    return;

                NetworkManager manager = NetworkManager.Singleton;
                if (manager != null && manager.IsServer)
                    return;

                if (!AllFinite(px, py, pz, dx, dy, dz)
                    || !GrenadeLauncherRules.IsFinite(killRange)
                    || !GrenadeLauncherRules.IsFinite(damageRange))
                {
                    return;
                }

                GrenadeLauncherProjectile.ApplyDetonation(
                    weaponNetworkObjectId, grenadeId, new Vector3(px, py, pz), new Vector3(dx, dy, dz),
                    hasEnemy != 0, enemyNetworkObjectId, shooterClientId,
                    killRange, damageRange, playerDamage, directHitDamage, selfDamage != 0);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZGL] Malformed detonate message from {senderClientId}: {e.Message}");
            }
        }

        private static bool RejectsSender(ulong senderClientId, string message)
        {
            if (senderClientId == NetworkManager.ServerClientId)
                return false;

            if (Time.unscaledTime >= _nextSenderRejectionLog)
            {
                _nextSenderRejectionLog = Time.unscaledTime + 2f;
                Plugin.Log?.LogMessage($"[Y4NGZGL] rejected {message} from non-server sender={senderClientId}");
            }
            return true;
        }

        private static bool AllFinite(float a, float b, float c) =>
            GrenadeLauncherRules.IsFinite(a) && GrenadeLauncherRules.IsFinite(b) && GrenadeLauncherRules.IsFinite(c);

        private static bool AllFinite(float a, float b, float c, float d, float e, float f) =>
            AllFinite(a, b, c) && AllFinite(d, e, f);
    }
}
