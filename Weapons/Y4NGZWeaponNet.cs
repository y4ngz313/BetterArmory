using System;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using Y4NGZUpgrades.Weapons.Control;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Network transport for native weapons, built entirely on <see cref="CustomMessagingManager"/>
    /// named messages.
    ///
    /// <b>Why not RPCs.</b> Unity's Netcode IL post-processor never runs on a BepInEx plugin
    /// assembly, so a <c>[ServerRpc]</c> or <c>[ClientRpc]</c> declared on
    /// <see cref="Y4NGZWeaponBase"/> would compile but never be weaved, and a
    /// <c>NetworkVariable</c> would never sync. Named messages need no weaving.
    ///
    /// <b>Why anything at all.</b> The replication spike PROVED IN GAME (2026-07-26) that plain
    /// fields on an unweaved <see cref="GrabbableObject"/> subclass do not replicate: the host
    /// ticked a counter and the client held the stale value for 23 seconds. Every piece of native
    /// weapon state both sides must agree on has to come through here explicitly. Nothing rides
    /// along for free.
    ///
    /// <b>Routing.</b> Netcode only lets the server broadcast, so a client-owned weapon sends its
    /// message to the server and the server re-broadcasts to everyone. That is the same two-hop
    /// shape as vanilla's <c>ShootGunServerRpc</c> -> <c>ShootGunClientRpc</c>, and it means the
    /// server sees every shot, which is what keeps damage authoritative.
    /// </summary>
    internal static class Y4NGZWeaponNet
    {
        // Versioned names: a payload change must not be silently misread by a client running an
        // older build. A mismatched name simply never resolves a handler, which is a clean failure.
        // v2 carries the shooter's resolved spread (#113). The bump is the whole point of versioning
        // the name: a v1 client reading a v2 payload would take the spread float as part of the
        // direction vector and trace a shot into the floor. A mismatched name resolves no handler,
        // which is a clean failure instead.
        // v3 adds the shooter's Late Game Upgrades modifiers (#443): range and damage multipliers
        // and a flag byte. A v2 client would read them as the next message's bytes, so the name
        // bump is mandatory; mixed Better Armory versions in one lobby drop each other's shots.
        private const string ShotMessage = "Y4NGZ_Weapon_Shot_v3";
        // v2 carries the authoritative flag (see PublishState). A v1 client reading a v2 payload
        // would run off the end of the buffer, so the name bump is mandatory, not cosmetic.
        private const string StateMessage = "Y4NGZ_Weapon_State_v2";
        // v2 adds Sleight of Hand's reload duration scale (#443); same reasoning as the shot.
        // v3 adds the rounds the reload draws and a flag byte (#680 D11), so an observer stops
        // deriving the draw and the empty/tac choice from its own, possibly stale, magazine count —
        // the Revolver's dump-all reload empties a cylinder the observer may still show as loaded.
        // A v3 reader would run off the end of a v2 payload, so the name bump is mandatory; mixed
        // Better Armory versions in one lobby drop each other's reload messages.
        private const string ReloadMessage = "Y4NGZ_Weapon_Reload_v3";

        private const int ShotPayloadBytes = sizeof(ulong) + sizeof(uint) + sizeof(float) * 9 + sizeof(byte);
        private const int StatePayloadBytes = sizeof(ulong) + sizeof(int) + sizeof(byte) * 3;
        private const int ReloadPayloadBytes =
            sizeof(ulong) + sizeof(byte) + sizeof(int) + sizeof(float) + sizeof(byte) + sizeof(byte);

        /// <summary>Reload v3 flag bit 0: the owner's magazine was empty when its reload started.</summary>
        private const byte ReloadFlagWasEmpty = 1;
        /// <summary>Every reload flag this build knows; the host drops the rest before it relays.</summary>
        private const byte ReloadKnownFlags = ReloadFlagWasEmpty;

        // Registration latch: see NamedMessageLatch (#536).
        private static readonly NamedMessageLatch Latch = new NamedMessageLatch();

        private static float _nextSenderRejectionLog;

        /// <summary>Idempotent. Safe to call from any hook; no-ops until a NetworkManager exists.</summary>
        internal static void RegisterHandlers()
        {
            NetworkManager network = NetworkManager.Singleton;
            CustomMessagingManager messaging = network?.CustomMessagingManager;
            // The RPG-7's rocket messages (#531) bind at every hook these do, under their own
            // latch, so they are bound even when the weapon handlers already are.
            RocketNet.RegisterHandlers(messaging);
            GrenadeLauncherNet.RegisterHandlers(messaging);
            NetGunNet.RegisterHandlers(messaging);
            RiotShieldNet.RegisterHandlers(messaging);
            // The chainsaw's messages (#531) bind the same way, under their own latch.
            ChainsawNet.RegisterHandlers(messaging);
            // The melee swing's messages (#675) bind the same way, under their own latch.
            MeleeSwingNet.RegisterHandlers(messaging);
            // The vanilla shovel's mark message (#722) binds the same way, under its own latch.
            ShovelNet.RegisterHandlers(messaging);
            // The extinguisher's weapon, slow and blind messages (#675) bind the same way, each under
            // its own latch.
            ExtinguisherNet.RegisterHandlers(messaging);
            ExtinguisherSlowNet.RegisterHandlers(messaging);
            ExtinguisherBlindNet.RegisterHandlers(messaging);
            ExtinguisherMonsterBlindNet.RegisterHandlers(messaging);
            FireCharredEnemyNet.RegisterHandlers(messaging);
            EnemyControlNet.RegisterHandlers(messaging);
            PlayerControlNet.RegisterHandlers(messaging);
            CryoFrozenVisual.EnsureSubscribed();
            NetWrapVisual.EnsureSubscribed();
            HitConfirmNet.RegisterHandlers(messaging);
            WallMountNet.RegisterHandlers(messaging);
            // External weapon messages (#543) bind the same way, under their own latches.
            ExternalWeapons.InvokeNetHandlers(messaging);
            bool rebound = Latch.IsArmed;
            if (messaging == null || !Latch.TryArm(messaging, network.ShutdownInProgress))
                return;

            try
            {
                messaging.RegisterNamedMessageHandler(ShotMessage, OnShotMessage);
                messaging.RegisterNamedMessageHandler(StateMessage, OnStateMessage);
                messaging.RegisterNamedMessageHandler(ReloadMessage, OnReloadMessage);
                Plugin.Log?.LogInfo(rebound
                    ? "[Y4NGZNative] Weapon named-message handlers re-registered on a new session's messaging manager."
                    : "[Y4NGZNative] Weapon named-message handlers registered.");
            }
            catch (Exception e)
            {
                Latch.Disarm();
                if (LogGate.Once("BetterArmory.WeaponNet.register", LogScope.Round))
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZNative] Weapon named-message handler registration failed: {e.Message}; " +
                        "native weapon shots, magazines and reloads from other players are not received " +
                        "until a later hook registers them; check for a Netcode error before this line.");
            }
        }

        /// <summary>Called on disconnect. Disarms the latch so the next session re-registers
        /// against whatever Netcode builds next.</summary>
        internal static void Reset()
        {
            Latch.Disarm();
            // The melee swing's latch (#675) is disarmed here, the one disconnect choke point.
            MeleeSwingNet.Reset();
            // The vanilla shovel's mark latch and relay intervals (#722), at the same choke point.
            ShovelNet.Reset();
            // The extinguisher's latches (#675), at the same choke point.
            ExtinguisherNet.Reset();
            ExtinguisherSlowNet.Reset();
            ExtinguisherBlindNet.Reset();
            ExtinguisherMonsterBlindNet.Reset();
            FireCharredEnemyNet.Reset();
            EnemyControlNet.Reset();
            PlayerControlNet.Reset();
            HitConfirmNet.Reset();
            WallMountNet.Reset();
        }

        /// <summary>
        /// Server-side sender authority (#475 H3). A client may speak only for a weapon it owns:
        /// every publisher of these three messages is gated on the weapon's Netcode ownership
        /// (<c>IsOwner</c> in <see cref="Y4NGZWeaponBase"/>), and vanilla's grab moves that ownership
        /// to the grabber, so the server holds the same fact the sender acted on. Before this any
        /// client could fire, reload or restate the magazine of any weapon id, and the server both
        /// applied it and relayed it to everyone.
        ///
        /// Ownership, not the holder: it survives the drop, so the last holder's closing publishes
        /// (a reload cancelled by <c>DiscardItem</c>) still land, and it moves only when someone
        /// else grabs, which is exactly when the old owner's word should stop counting.
        ///
        /// Clients hear only the server, and the server's own loopback is its own authority —
        /// that includes its authoritative grab-time state for a weapon a client now owns.
        /// </summary>
        private static bool ServerRejectsSender(
            NetworkManager manager, ulong senderClientId, ulong weaponNetworkObjectId, string message)
        {
            if (manager == null || !manager.IsServer || senderClientId == manager.LocalClientId)
                return false;

            NetworkObject networkObject = null;
            if (manager.SpawnManager != null)
                manager.SpawnManager.SpawnedObjects.TryGetValue(weaponNetworkObjectId, out networkObject);
            if (networkObject != null && networkObject.OwnerClientId == senderClientId)
                return false;

            if (Time.unscaledTime >= _nextSenderRejectionLog)
            {
                _nextSenderRejectionLog = Time.unscaledTime + 2f;
                Plugin.Log?.LogMessage(
                    $"[ArmoryOwnership] rejected {message} sender={senderClientId} weapon={weaponNetworkObjectId} " +
                    $"owner={(networkObject != null ? networkObject.OwnerClientId.ToString() : "none")}");
            }

            return true;
        }

        // -----------------------------------------------------------------------------------------
        // Shot
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// Publish one shot. The owner has already resolved it locally; this tells everyone else.
        ///
        /// The shot id is what makes a multi-pellet weapon agree across machines: every client feeds
        /// it through <see cref="DeriveSeed"/> to rebuild the identical spread pattern rather than
        /// rolling its own, so the ray a remote player sees is the ray that actually resolved.
        ///
        /// <paramref name="spreadDegrees"/> travels for the same reason the seed is derived: both
        /// sides must agree. The seed can be rebuilt from ids, but the cone cannot — it depends on
        /// the shooter's movement, stance and live recoil (#113), none of which a remote client can
        /// observe. So the seed is derived and the cone is carried.
        ///
        /// <paramref name="lgu"/> travels for the same reason as the cone (#443): only the
        /// shooter's client knows its Late Game Upgrades rank, and the host needs it to apply
        /// damage while every client needs the range to trace the same shot.
        /// </summary>
        internal static void PublishShot(
            ulong weaponNetworkObjectId, uint shotId, Vector3 origin, Vector3 forward,
            float spreadDegrees, LguShotModifiers lgu)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager?.CustomMessagingManager;
            if (messaging == null)
                return;

            var writer = new FastBufferWriter(ShotPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(weaponNetworkObjectId);
                writer.WriteValueSafe(shotId);
                writer.WriteValueSafe(origin.x);
                writer.WriteValueSafe(origin.y);
                writer.WriteValueSafe(origin.z);
                writer.WriteValueSafe(forward.x);
                writer.WriteValueSafe(forward.y);
                writer.WriteValueSafe(forward.z);
                writer.WriteValueSafe(spreadDegrees);
                writer.WriteValueSafe(lgu.RangeMultiplier);
                writer.WriteValueSafe(lgu.DamageMultiplier);
                writer.WriteValueSafe(lgu.Flags);
                // Only the server may broadcast; a client owner hands the shot to the server and the
                // server relays it (including back to nobody in particular — the sender filters
                // itself out on receipt by shot id).
                Send(messaging, manager, ShotMessage, writer);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.WeaponNet.publish.shot", 30))
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZNative] Shot publish for weapon {weaponNetworkObjectId} failed: {e.Message}; " +
                        "other players do not see or resolve this shot; check the lobby connection.");
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnShotMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                reader.ReadValueSafe(out ulong weaponNetworkObjectId);
                reader.ReadValueSafe(out uint shotId);
                reader.ReadValueSafe(out float ox);
                reader.ReadValueSafe(out float oy);
                reader.ReadValueSafe(out float oz);
                reader.ReadValueSafe(out float fx);
                reader.ReadValueSafe(out float fy);
                reader.ReadValueSafe(out float fz);
                reader.ReadValueSafe(out float spreadDegrees);
                reader.ReadValueSafe(out float rangeMultiplier);
                reader.ReadValueSafe(out float damageMultiplier);
                reader.ReadValueSafe(out byte lguFlags);

                NetworkManager manager = NetworkManager.Singleton;
                if (ServerRejectsSender(manager, senderClientId, weaponNetworkObjectId, "shot"))
                    return;

                var origin = new Vector3(ox, oy, oz);
                var forward = new Vector3(fx, fy, fz);
                // Clamped on receipt, before relay, so no machine ever acts on an out-of-range
                // value whatever the sender wrote.
                LguShotModifiers lgu = new LguShotModifiers
                {
                    RangeMultiplier = rangeMultiplier,
                    DamageMultiplier = damageMultiplier,
                    Flags = lguFlags,
                }.Sanitized();

                if (manager != null && manager.IsServer && senderClientId != manager.LocalClientId)
                {
                    // A client owner's shot reached the server. Relay it to everyone else, then fall
                    // through so the server resolves it too (server-authoritative enemy damage).
                    Relay(manager, ShotMessage, ShotPayloadBytes, writer =>
                    {
                        writer.WriteValueSafe(weaponNetworkObjectId);
                        writer.WriteValueSafe(shotId);
                        writer.WriteValueSafe(ox);
                        writer.WriteValueSafe(oy);
                        writer.WriteValueSafe(oz);
                        writer.WriteValueSafe(fx);
                        writer.WriteValueSafe(fy);
                        writer.WriteValueSafe(fz);
                        writer.WriteValueSafe(spreadDegrees);
                        writer.WriteValueSafe(lgu.RangeMultiplier);
                        writer.WriteValueSafe(lgu.DamageMultiplier);
                        writer.WriteValueSafe(lgu.Flags);
                    }, excludeClientId: senderClientId);
                }

                Y4NGZWeaponBase weapon = Resolve(weaponNetworkObjectId);
                if (weapon != null)
                    weapon.OnRemoteShot(shotId, origin, forward, spreadDegrees, lgu);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.WeaponNet.receive.shot", 30))
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZNative] Shot message from client {senderClientId} failed: {e.Message}; " +
                        "this machine drops that shot; check that every player runs the same Better Armory version.");
            }
        }

        // -----------------------------------------------------------------------------------------
        // Magazine / safety state
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// Push magazine and safety state for one weapon. Sent on the state transitions that matter
        /// — reload finished, safety toggled, a shot — rather than per frame: this is a correction
        /// channel, not a replication tick.
        ///
        /// <b><paramref name="authoritative"/>.</b> An ordinary publish is a broadcast from the
        /// current owner and is ignored by anyone who owns the weapon themselves (an owner is the
        /// authority on its own gun). An <i>authoritative</i> publish is sent by the <b>server only</b>,
        /// on <c>GrabItem</c>, and is accepted even by the owner.
        ///
        /// That asymmetry is the fix for the drop/pickup magazine reset. Every client initialises a
        /// freshly spawned weapon to a full magazine (see <c>Y4NGZWeaponBase.Start</c>), and a client
        /// that never watched the weapon being fired — a late joiner, or anyone who was simply
        /// elsewhere — keeps that full count locally. The moment such a player picked the weapon up
        /// they became the owner and broadcast their stale "full" value as truth, which is exactly
        /// how a depleted gun came back with a fresh magazine. The server is the one machine that
        /// has observed the weapon continuously since it spawned, so on every grab it re-asserts the
        /// real count and the new owner adopts it.
        /// </summary>
        internal static void PublishState(
            ulong weaponNetworkObjectId, int magazine, bool safetyOn, bool reloading,
            bool authoritative = false)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager?.CustomMessagingManager;
            if (messaging == null)
                return;

            // Only the server may claim authority; a client that did would be able to overwrite
            // every other machine's magazine at will.
            if (authoritative && !manager.IsServer)
                authoritative = false;

            var writer = new FastBufferWriter(StatePayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(weaponNetworkObjectId);
                writer.WriteValueSafe(magazine);
                writer.WriteValueSafe((byte)(safetyOn ? 1 : 0));
                writer.WriteValueSafe((byte)(reloading ? 1 : 0));
                writer.WriteValueSafe((byte)(authoritative ? 1 : 0));
                Send(messaging, manager, StateMessage, writer);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.WeaponNet.publish.state", 30))
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZNative] State publish for weapon {weaponNetworkObjectId} failed: {e.Message}; " +
                        "other players keep their last magazine and safety for it; check the lobby connection.");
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
                reader.ReadValueSafe(out ulong weaponNetworkObjectId);
                reader.ReadValueSafe(out int magazine);
                reader.ReadValueSafe(out byte safety);
                reader.ReadValueSafe(out byte reloading);
                reader.ReadValueSafe(out byte authoritative);

                NetworkManager manager = NetworkManager.Singleton;
                if (ServerRejectsSender(manager, senderClientId, weaponNetworkObjectId, "state"))
                    return;

                Y4NGZWeaponBase weapon = Resolve(weaponNetworkObjectId);
                if (manager != null && manager.IsServer && senderClientId != manager.LocalClientId)
                {
                    // A weapon that cannot reload (#675) never gains rounds from a client's claim:
                    // the host keeps the lower of its own count and the claim, applies that and
                    // relays that, so no peer ever sees a raised value.
                    if (weapon != null && weapon.Config != null)
                        magazine = WeaponReloadGate.AcceptIncomingMagazine(
                            weapon.Config.CanReload, weapon.Magazine, magazine);

                    // A client can never legitimately send an authoritative state; strip the bit on
                    // relay rather than trusting the sender's byte.
                    authoritative = 0;
                    Relay(manager, StateMessage, StatePayloadBytes, writer =>
                    {
                        writer.WriteValueSafe(weaponNetworkObjectId);
                        writer.WriteValueSafe(magazine);
                        writer.WriteValueSafe(safety);
                        writer.WriteValueSafe(reloading);
                        writer.WriteValueSafe((byte)0);
                    }, excludeClientId: senderClientId);
                }

                // The server hears its own broadcast back; re-applying its own value is a no-op, but
                // skipping it keeps the authoritative path strictly one-directional.
                bool ownEcho = manager != null && manager.IsServer && senderClientId == manager.LocalClientId;

                if (weapon != null)
                {
                    if (!ownEcho)
                        weapon.OnRemoteState(magazine, safety != 0, reloading != 0, authoritative != 0);
                    return;
                }

                // Cloned generation (the flamethrower): the vanilla ShotgunItem RPCs already
                // replicate magazine changes as they happen, so only the grab-time authoritative
                // correction has to travel through here.
                if (!ownEcho && authoritative != 0)
                    ResolveLegacy(weaponNetworkObjectId)?.ApplyAuthoritativeMagazine(magazine, safety != 0);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.WeaponNet.receive.state", 30))
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZNative] State message from client {senderClientId} failed: {e.Message}; " +
                        "this machine keeps its last magazine and safety for that weapon; check that every " +
                        "player runs the same Better Armory version.");
            }
        }

        // -----------------------------------------------------------------------------------------
        // Reload
        // -----------------------------------------------------------------------------------------

        /// <summary>Reload start/finish, so remote clients play the animation and audio in step.
        /// <paramref name="magazineAfter"/> is the target count on a start and the final count on a
        /// finish, which is the one remotes apply. <paramref name="durationScale"/> is the owner's
        /// Sleight of Hand scale (#443), fixed for the whole reload, so remote audio and animation
        /// run on the owner's timing. <paramref name="roundsDrawn"/> (clamped to 0-255) and
        /// <paramref name="wasEmpty"/> (flag bit 0) describe a start only (v3, #680 D11); a finish
        /// sends 0 and false.
        ///
        /// v3 layout, 19 bytes: ulong weapon NetworkObjectId, byte starting, int magazineAfter,
        /// float durationScale, byte roundsDrawn, byte flags (bit 0 = magazine empty at reload start).</summary>
        internal static void PublishReload(
            ulong weaponNetworkObjectId, bool starting, int magazineAfter, float durationScale,
            int roundsDrawn, bool wasEmpty)
        {
            NetworkManager manager = NetworkManager.Singleton;
            CustomMessagingManager messaging = manager?.CustomMessagingManager;
            if (messaging == null)
                return;

            var writer = new FastBufferWriter(ReloadPayloadBytes, Allocator.Temp);
            try
            {
                writer.WriteValueSafe(weaponNetworkObjectId);
                writer.WriteValueSafe((byte)(starting ? 1 : 0));
                writer.WriteValueSafe(magazineAfter);
                writer.WriteValueSafe(durationScale);
                writer.WriteValueSafe((byte)Mathf.Clamp(roundsDrawn, 0, byte.MaxValue));
                writer.WriteValueSafe(wasEmpty ? ReloadFlagWasEmpty : (byte)0);
                Send(messaging, manager, ReloadMessage, writer);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.WeaponNet.publish.reload", 30))
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZNative] Reload publish for weapon {weaponNetworkObjectId} failed: {e.Message}; " +
                        "other players do not play this reload; check the lobby connection.");
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnReloadMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                reader.ReadValueSafe(out ulong weaponNetworkObjectId);
                reader.ReadValueSafe(out byte starting);
                reader.ReadValueSafe(out int magazineAfter);
                reader.ReadValueSafe(out float durationScale);
                reader.ReadValueSafe(out byte roundsDrawn);
                reader.ReadValueSafe(out byte flags);
                durationScale = LguFirearmMath.SanitizeDurationScale(durationScale);
                // Unknown bits are dropped, here and so in the relay below.
                flags &= ReloadKnownFlags;

                NetworkManager manager = NetworkManager.Singleton;
                if (ServerRejectsSender(manager, senderClientId, weaponNetworkObjectId, "reload"))
                    return;

                Y4NGZWeaponBase weapon = Resolve(weaponNetworkObjectId);
                if (manager != null && manager.IsServer && senderClientId != manager.LocalClientId)
                {
                    // A weapon that cannot reload (#675) has no reload to replay: a client's
                    // message naming one is stale or forged, so the host neither applies nor
                    // relays it.
                    if (weapon != null && weapon.Config != null
                        && !WeaponReloadGate.HostAcceptsReloadMessage(weapon.Config.CanReload))
                        return;

                    Relay(manager, ReloadMessage, ReloadPayloadBytes, writer =>
                    {
                        writer.WriteValueSafe(weaponNetworkObjectId);
                        writer.WriteValueSafe(starting);
                        writer.WriteValueSafe(magazineAfter);
                        writer.WriteValueSafe(durationScale);
                        writer.WriteValueSafe(roundsDrawn);
                        writer.WriteValueSafe(flags);
                    }, excludeClientId: senderClientId);
                }

                if (weapon != null)
                    weapon.OnRemoteReload(
                        starting != 0, magazineAfter, durationScale, roundsDrawn, (flags & ReloadFlagWasEmpty) != 0);
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.WeaponNet.receive.reload", 30))
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZNative] Reload message from client {senderClientId} failed: {e.Message}; " +
                        "this machine does not play that reload; check that every player runs the same " +
                        "Better Armory version.");
            }
        }

        // -----------------------------------------------------------------------------------------
        // Plumbing
        // -----------------------------------------------------------------------------------------

        /// <summary>Server broadcasts; a client sends to the server, which relays. Netcode has no
        /// client-to-all primitive, so this asymmetry is inherent rather than a choice.</summary>
        private static void Send(
            CustomMessagingManager messaging, NetworkManager manager, string message, FastBufferWriter writer)
        {
            if (manager.IsServer)
                messaging.SendNamedMessageToAll(message, writer);
            else
                messaging.SendNamedMessage(message, NetworkManager.ServerClientId, writer);
        }

        /// <summary>Re-broadcast a client's message to every other client. The original sender is
        /// skipped — it already applied the effect locally, and replaying it would double-count.</summary>
        private static void Relay(
            NetworkManager manager, string message, int payloadBytes,
            Action<FastBufferWriter> write, ulong excludeClientId)
        {
            CustomMessagingManager messaging = manager.CustomMessagingManager;
            if (messaging == null)
                return;

            foreach (ulong clientId in manager.ConnectedClientsIds)
            {
                if (clientId == excludeClientId || clientId == manager.LocalClientId)
                    continue;

                var writer = new FastBufferWriter(payloadBytes, Allocator.Temp);
                try
                {
                    write(writer);
                    messaging.SendNamedMessage(message, clientId, writer);
                }
                catch (Exception e)
                {
                    if (LogGate.Every("BetterArmory.WeaponNet.relay:" + message, 30))
                        Plugin.Log?.LogWarning(
                            $"[Y4NGZNative] Relaying {message} to client {clientId} failed: {e.Message}; " +
                            "that client misses this weapon event; check the lobby connection.");
                }
                finally
                {
                    writer.Dispose();
                }
            }
        }

        /// <summary>Find the live weapon a message refers to. Returns null when the object is not
        /// spawned on this client, which is normal and not an error — an item can be despawned
        /// between a shot being sent and the message arriving.</summary>
        private static Y4NGZWeaponBase Resolve(ulong weaponNetworkObjectId) =>
            WeaponMessageChannel.ResolveSpawned<Y4NGZWeaponBase>(weaponNetworkObjectId);

        /// <summary>Same lookup for the cloned (vanilla <c>ShotgunItem</c>) generation, which carries
        /// a <see cref="Y4NGZWeaponItem"/> companion instead of a <see cref="Y4NGZWeaponBase"/>.</summary>
        private static Y4NGZWeaponItem ResolveLegacy(ulong weaponNetworkObjectId) =>
            WeaponMessageChannel.ResolveSpawned<Y4NGZWeaponItem>(weaponNetworkObjectId);

        /// <summary>
        /// Per-shot spread seed. Derived from the weapon and shot id rather than transmitted, so the
        /// payload stays small and every machine — including one that joins mid-round and only ever
        /// sees the relayed message — computes the identical value.
        /// </summary>
        internal static uint DeriveSeed(ulong weaponNetworkObjectId, uint shotId)
        {
            unchecked
            {
                uint hash = 2166136261u;
                hash = (hash ^ (uint)weaponNetworkObjectId) * 16777619u;
                hash = (hash ^ (uint)(weaponNetworkObjectId >> 32)) * 16777619u;
                hash = (hash ^ shotId) * 16777619u;
                return hash == 0u ? 1u : hash;
            }
        }
    }
}
