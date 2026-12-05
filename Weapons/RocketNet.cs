using System;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The RPG-7's two named messages (#531), both server to everyone. No RPCs and no
    /// NetworkVariables, for the reason <see cref="Y4NGZWeaponNet"/> gives: nothing in this assembly
    /// is weaved.
    ///
    /// <b>Launch</b> tells every client where the server's rocket left from, in which direction,
    /// and with the server's flight tuning, so every copy traces the server's curve. It carries the
    /// server's <i>rocket id</i>, which keys the rocket everywhere from then on, and the owner's shot
    /// id, which only pairs the owner's predicted copy with it.
    /// <b>Detonate</b> is keyed by the rocket id and carries where it went off and everything the
    /// blast needs — the server's ranges, damages and self-damage switch, and the directly struck
    /// enemy — so no client's own config ever shapes damage.
    ///
    /// Clients take these from the server only. The server applies its own detonation locally and
    /// ignores its loopback. Neither message is buffered, so a late joiner never hears an old
    /// Launch; a Detonate it does hear still explodes once (<see cref="RocketProjectile.ApplyDetonation"/>).
    /// </summary>
    internal static class RocketNet
    {
        // Versioned names, as Y4NGZWeaponNet's: a payload change bumps the name, and a mismatched
        // name resolves no handler, which is a clean failure.
        private const string LaunchMessage = "Y4NGZ_Rocket_Launch_v1";
        private const string DetonateMessage = "Y4NGZ_Rocket_Detonate_v1";

        private const int LaunchPayloadBytes =
            sizeof(ulong) + sizeof(uint) * 2 + sizeof(float) * 9 + sizeof(ulong);
        private const int DetonatePayloadBytes =
            sizeof(ulong) + sizeof(uint) + sizeof(float) * 6 + sizeof(byte) + sizeof(ulong) + sizeof(ulong)
            + sizeof(float) * 2 + sizeof(int) * 2 + sizeof(byte);

        // Registration latch: see NamedMessageLatch (#536).
        private static readonly NamedMessageLatch Latch = new NamedMessageLatch();

        private static float _nextSenderRejectionLog;

        /// <summary>Idempotent; called from <see cref="Y4NGZWeaponNet.RegisterHandlers"/>, so the
        /// rocket messages bind at every hook the weapon messages do.</summary>
        internal static void RegisterHandlers(CustomMessagingManager messaging)
        {
            if (messaging == null || !Latch.TryArm(messaging, NetworkManager.Singleton?.ShutdownInProgress ?? true))
                return;

            try
            {
                messaging.RegisterNamedMessageHandler(LaunchMessage, OnLaunchMessage);
                messaging.RegisterNamedMessageHandler(DetonateMessage, OnDetonateMessage);
                Plugin.Log?.LogInfo("[Y4NGZRocket] Rocket named-message handlers registered.");
            }
            catch (Exception e)
            {
                Latch.Disarm();
                Plugin.Log?.LogWarning($"[Y4NGZRocket] Rocket message handler registration failed: {e.Message}");
            }
        }

        /// <summary>Disconnect: disarm the latch so the next session re-registers.</summary>
        internal static void Reset()
        {
            Latch.Disarm();
        }

        // -----------------------------------------------------------------------------------------
        // Launch
        // -----------------------------------------------------------------------------------------

        /// <summary>Server only. Broadcast a rocket the server has just spawned.
        /// <paramref name="shotId"/> is the owner's, for its predicted copy only;
        /// <paramref name="rocketId"/> is the rocket's identity.</summary>
        internal static void PublishLaunch(
            ulong weaponNetworkObjectId, uint shotId, uint rocketId, Vector3 spawn, Vector3 direction,
            float speed, float gravity, float maxFlight, ulong shooterClientId)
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
                writer.WriteValueSafe(rocketId);
                writer.WriteValueSafe(spawn.x);
                writer.WriteValueSafe(spawn.y);
                writer.WriteValueSafe(spawn.z);
                writer.WriteValueSafe(direction.x);
                writer.WriteValueSafe(direction.y);
                writer.WriteValueSafe(direction.z);
                writer.WriteValueSafe(speed);
                writer.WriteValueSafe(gravity);
                writer.WriteValueSafe(maxFlight);
                writer.WriteValueSafe(shooterClientId);
                messaging.SendNamedMessageToAll(LaunchMessage, writer);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZRocket] Launch publish failed: {e.Message}");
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
                reader.ReadValueSafe(out uint rocketId);
                reader.ReadValueSafe(out float sx);
                reader.ReadValueSafe(out float sy);
                reader.ReadValueSafe(out float sz);
                reader.ReadValueSafe(out float dx);
                reader.ReadValueSafe(out float dy);
                reader.ReadValueSafe(out float dz);
                reader.ReadValueSafe(out float speed);
                reader.ReadValueSafe(out float gravity);
                reader.ReadValueSafe(out float maxFlight);
                reader.ReadValueSafe(out ulong shooterClientId);

                if (RejectsSender(senderClientId, "launch"))
                    return;

                var direction = new Vector3(dx, dy, dz);
                if (!AllFinite(sx, sy, sz, dx, dy, dz) || !AllFinite(speed, gravity, maxFlight)
                    || direction.sqrMagnitude < 1e-6f)
                    return;

                RocketProjectile.OnLaunchReceived(
                    weaponNetworkObjectId, shotId, rocketId, new Vector3(sx, sy, sz), direction.normalized,
                    speed, gravity, maxFlight, shooterClientId);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZRocket] Malformed launch message from {senderClientId}: {e.Message}");
            }
        }

        // -----------------------------------------------------------------------------------------
        // Detonate
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// Server only. Apply the blast on the server first, then tell everyone. The tuning is the
        /// server's, fixed at launch, so every peer resolves the same blast. Keyed by
        /// <paramref name="rocketId"/>; <paramref name="weaponNetworkObjectId"/> rides along for logs.
        /// </summary>
        internal static void PublishDetonation(
            ulong weaponNetworkObjectId, uint rocketId, Vector3 position, Vector3 direction,
            bool hasDirectHitEnemy, ulong enemyNetworkObjectId, ulong shooterClientId,
            float killRange, float damageRange, int playerDamage, int directHitDamage, bool selfDamage)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager != null && !manager.IsServer)
                return;

            RocketProjectile.ApplyDetonation(
                weaponNetworkObjectId, rocketId, position, direction, hasDirectHitEnemy, enemyNetworkObjectId,
                shooterClientId, killRange, damageRange, playerDamage, directHitDamage, selfDamage);

            CustomMessagingManager messaging = manager != null ? manager.CustomMessagingManager : null;
            if (messaging == null)
                return;

            var writer = new FastBufferWriter(DetonatePayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(weaponNetworkObjectId);
                writer.WriteValueSafe(rocketId);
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
                Plugin.Log?.LogWarning($"[Y4NGZRocket] Detonate publish failed: {e.Message}");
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
                reader.ReadValueSafe(out uint rocketId);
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

                // The server applied its own detonation before sending; this is its loopback.
                NetworkManager manager = NetworkManager.Singleton;
                if (manager != null && manager.IsServer)
                    return;

                if (!AllFinite(px, py, pz, dx, dy, dz)
                    || !RocketRules.IsFinite(killRange) || !RocketRules.IsFinite(damageRange))
                    return;

                RocketProjectile.ApplyDetonation(
                    weaponNetworkObjectId, rocketId, new Vector3(px, py, pz), new Vector3(dx, dy, dz),
                    hasEnemy != 0, enemyNetworkObjectId, shooterClientId,
                    killRange, damageRange, playerDamage, directHitDamage, selfDamage != 0);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZRocket] Malformed detonate message from {senderClientId}: {e.Message}");
            }
        }

        // -----------------------------------------------------------------------------------------
        // Plumbing
        // -----------------------------------------------------------------------------------------

        /// <summary>Both messages are the server's alone; anything else is dropped (rate-limited log).</summary>
        private static bool RejectsSender(ulong senderClientId, string message)
        {
            if (senderClientId == NetworkManager.ServerClientId)
                return false;

            if (Time.unscaledTime >= _nextSenderRejectionLog)
            {
                _nextSenderRejectionLog = Time.unscaledTime + 2f;
                Plugin.Log?.LogMessage($"[Y4NGZRocket] rejected {message} from non-server sender={senderClientId}");
            }
            return true;
        }

        private static bool AllFinite(float a, float b, float c) =>
            RocketRules.IsFinite(a) && RocketRules.IsFinite(b) && RocketRules.IsFinite(c);

        private static bool AllFinite(float a, float b, float c, float d, float e, float f) =>
            AllFinite(a, b, c) && AllFinite(d, e, f);
    }
}
