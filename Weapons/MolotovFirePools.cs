using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The molotov's fire pools (#543). The host owns them: it decides where a bottle burst (snapped
    /// to the floor), registers the pool, builds it, tells everyone, and alone deals player damage.
    /// Every peer shows the pool through <see cref="FlamethrowerGroundFire.SpawnStandalone"/> (the
    /// vanilla explosion's LingeringFire sustained on the shared fire-light budget), so the flamethrower's ground-fire
    /// switch and patch cap never touch it. On the host that patch's own server sweep burns
    /// creatures through <see cref="FlamethrowerStreamDriver.TouchEnemy"/> with the thrower as source.
    ///
    /// Lifecycle: <see cref="ClearAll"/> at round start, round end and disconnect; a late joiner asks
    /// for <see cref="ServeSnapshot"/> once its handlers are up.
    /// </summary>
    internal static class MolotovFirePools
    {
        // The burst point is lifted this far off the struck surface before the floor ray, so a floor
        // hit finds its own floor and a wall hit is not traced from inside the wall.
        private const float SnapLift = 0.1f;
        private const float ShatterVolume = 0.9f;
        private const float ShatterMinDistance = 2f;
        private const float ShatterMaxDistance = 35f;
        private const string LogPrefix = "[Molotov] ";

        private static readonly MolotovPoolRegistry HostRegistry = new MolotovPoolRegistry();
        private static readonly MolotovPoolRegistry ClientRegistry = new MolotovPoolRegistry();
        private static readonly List<FlamethrowerGroundFirePatch> Visuals = new List<FlamethrowerGroundFirePatch>();
        private static readonly List<MolotovPoolRecord> SnapshotBuffer = new List<MolotovPoolRecord>();
        // A failed visual build may retry, but its burst cue (or silent snapshot receipt) may not.
        private static readonly HashSet<uint> HeardRemotePools = new HashSet<uint>();
        private static bool _localBurnFailureLogged;

        /// <summary>
        /// Host only (and offline). The authoritative bottle struck <paramref name="point"/>: snap
        /// the pool down to the floor within <see cref="MolotovRules.FloorSnapDistance"/>, register
        /// it, build it here with the shatter, then publish it to every client.
        /// </summary>
        internal static void HostBurst(ulong throwerNetworkObjectId, uint throwId, Vector3 point, Vector3 normal)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager != null && !manager.IsServer)
                return;
            if (!IsFinite(point) || !IsFinite(normal))
                return;

            SnapToFloor(ref point, ref normal);

            float now = Time.time;
            int seed = Random.Range(1, int.MaxValue);
            const float duration = MolotovRules.PoolDurationSeconds;
            uint id = HostRegistry.Add(
                throwerNetworkObjectId, throwId, point.x, point.y, point.z,
                normal.x, normal.y, normal.z, seed, now, duration);

            var record = new MolotovPoolRecord
            {
                Id = id,
                ThrowerNetworkObjectId = throwerNetworkObjectId,
                ThrowId = throwId,
                X = point.x,
                Y = point.y,
                Z = point.z,
                NormalX = normal.x,
                NormalY = normal.y,
                NormalZ = normal.z,
                Seed = seed,
                StartTime = now,
                Duration = duration,
            };

            BuildPool(in record, duration, playShatter: true);
            MolotovNet.PublishFirePool(in record, duration);
            CryoIcePools.HostTryMeltNear(point, MolotovRules.PoolRadius);
        }

        /// <summary>Client: the host's FirePool. Removes this throw's local bottle and builds the
        /// pool once, with the shatter, however many times the pool is heard.</summary>
        internal static void OnFirePool(in MolotovPoolRecord record, float remaining)
        {
            MolotovProjectile.BurstSynced(record.ThrowerNetworkObjectId, record.ThrowId);
            AddRemotePool(in record, remaining, playShatter: true);
        }

        /// <summary>Client, late join: one pool of the host's snapshot, already burning, so silent.</summary>
        internal static void OnSnapshotPool(in MolotovPoolRecord record, float remaining)
        {
            AddRemotePool(in record, remaining, playShatter: false);
        }

        /// <summary>Host: answer a joining client with every pool still burning.</summary>
        internal static void ServeSnapshot(ulong clientId)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsServer)
                return;

            float now = Time.time;
            HostRegistry.Prune(now);
            HostRegistry.Snapshot(now, SnapshotBuffer);
            MolotovNet.SendSnapshot(clientId, SnapshotBuffer);
            SnapshotBuffer.Clear();
        }

        /// <summary>
        /// Host, every frame from the persistent runner; returns at once with no pools. Drops expired
        /// pools, then burns every controlled, living player standing in a live pool — the thrower
        /// only after the grace — at most once per tick per player across all pools. No allocation.
        /// </summary>
        internal static void TickServer()
        {
            if (HostRegistry.Count == 0)
                return;

            NetworkManager manager = NetworkManager.Singleton;
            if (manager != null && !manager.IsServer)
                return;

            float now = Time.time;
            HostRegistry.Prune(now);
            if (HostRegistry.Count == 0)
                return;

            StartOfRound round = StartOfRound.Instance;
            PlayerControllerB[] players = round != null ? round.allPlayerScripts : null;
            if (players == null)
                return;

            IReadOnlyList<MolotovPoolRecord> pools = HostRegistry.Active;
            for (int p = 0; p < pools.Count; p++)
            {
                MolotovPoolRecord pool = pools[p];
                float age = now - pool.StartTime;
                for (int i = 0; i < players.Length; i++)
                {
                    PlayerControllerB player = players[i];
                    if (player == null || !player.isPlayerControlled || player.isPlayerDead)
                        continue;

                    Vector3 position = player.transform.position;
                    if (!MolotovRules.IsInsidePool(position.x - pool.X, position.y - pool.Y, position.z - pool.Z))
                        continue;

                    CryoIcePools.HostThawPlayer(player);

                    bool isThrower = player.NetworkObjectId == pool.ThrowerNetworkObjectId;
                    if (!MolotovRules.IsPlayerDamageable(isThrower, age))
                        continue;
                    if (ExtinguisherDouse.IsPlayerDoused(player))
                        continue;
                    if (!HostRegistry.TryConsumePlayerTick(player.NetworkObjectId, now))
                        continue;

                    // Another mod's DamagePlayer patch may throw on the host's own player; that must
                    // not abort the runner's Update (and with it every later system this frame).
                    try
                    {
                        MolotovNet.SendBurn(player, MolotovRules.PlayerDamagePerTick);
                    }
                    catch (System.Exception e)
                    {
                        if (!_localBurnFailureLogged)
                        {
                            _localBurnFailureLogged = true;
                            Plugin.Log?.LogWarning(LogPrefix + "pool burn threw (logged once): " + e);
                        }
                    }
                }
            }
        }

        /// <summary>Round start, round end, disconnect: every pool visual and in-flight bottle goes,
        /// and both registries (pools and player tick state) are emptied. Idempotent.</summary>
        internal static void ClearAll(string reason)
        {
            int pools = HostRegistry.Count + ClientRegistry.Count;
            int visuals = 0;
            for (int i = Visuals.Count - 1; i >= 0; i--)
            {
                FlamethrowerGroundFirePatch patch = Visuals[i];
                if (patch == null)
                    continue;
                visuals++;
                patch.DestroySilently();
            }

            Visuals.Clear();
            HeardRemotePools.Clear();
            HostRegistry.Clear();
            ClientRegistry.Clear();
            SnapshotBuffer.Clear();
            MolotovProjectile.DestroyAllActive();
            PlayerBurnAudio.StopAll();

            if (pools > 0 || visuals > 0)
                Plugin.Log?.LogInfo(LogPrefix + "cleared " + pools + " pool(s), " + visuals + " visual(s) (" + reason + ").");
        }

        private static void AddRemotePool(in MolotovPoolRecord record, float remaining, bool playShatter)
        {
            float now = Time.time;
            ClientRegistry.Prune(now);
            int before = ClientRegistry.Count;
            ClientRegistry.AddWithId(in record);
            if (ClientRegistry.Count == before)
                return; // already built (snapshot and broadcast both carried it)

            // Keep the audio receipt even if the visual must be retried. A snapshot received first
            // also consumes it, so a later broadcast cannot shatter an already-burning pool.
            bool firstReceipt = HeardRemotePools.Add(record.Id);
            if (!BuildPool(in record, remaining, playShatter && firstReceipt))
                ClientRegistry.Remove(record.Id);
        }

        /// <summary>Shatter (when asked) and the ground-fire visual; false when the visual could
        /// not be spawned.</summary>
        private static bool BuildPool(in MolotovPoolRecord record, float remaining, bool playShatter)
        {
            // Host and clients place the visual from the same record field, so every copy sits at
            // the host's burst point.
            (float x, float y, float z) = MolotovRules.PoolVisualOrigin(in record);
            var position = new Vector3(x, y, z);
            if (playShatter)
                PlayShatter(position);

            // The thrower is the creature-damage source; the patch only sweeps on the server.
            FlamethrowerGroundFirePatch patch = FlamethrowerGroundFire.SpawnStandalone(
                position, MolotovRules.PoolRadius, remaining, FindPlayer(record.ThrowerNetworkObjectId));
            if (patch == null)
                return false;

            // The host's seed turns every copy of one pool the same way, so pools side by side differ.
            patch.transform.rotation = Quaternion.Euler(0f, (record.Seed & 0x7fffffff) % 360, 0f);
            PruneVisuals();
            Visuals.Add(patch);
            return true;
        }

        private static void SnapToFloor(ref Vector3 point, ref Vector3 normal)
        {
            Vector3 lift = normal.sqrMagnitude > 0.0001f ? normal.normalized * SnapLift : Vector3.up * SnapLift;
            // Vanilla's room + collider + default layers, the mask the flamethrower traces its stream
            // and ground fire against.
            int mask = StartOfRound.Instance != null
                ? StartOfRound.Instance.collidersAndRoomMaskAndDefault
                : Physics.DefaultRaycastLayers;
            if (!Physics.Raycast(point + lift, Vector3.down, out RaycastHit hit,
                    MolotovRules.FloorSnapDistance + SnapLift, mask, QueryTriggerInteraction.Ignore))
                return;

            point = hit.point;
            normal = hit.normal;
        }

        private static void PlayShatter(Vector3 position)
        {
            AudioClip clip = MolotovContentAssets.LoadShatterSound();
            if (clip == null)
                return;

            var host = new GameObject("Y4NGZ_MolotovShatter");
            host.transform.position = position;
            AudioSource source = host.AddComponent<AudioSource>();
            source.playOnAwake = false;
            source.loop = false;
            source.spatialBlend = 1f;
            source.dopplerLevel = 0f;
            source.rolloffMode = AudioRolloffMode.Linear;
            source.minDistance = ShatterMinDistance;
            source.maxDistance = ShatterMaxDistance;
            WeaponSoundRegistry.ApplyFoleyBusGroup(source);
            source.PlayOneShot(clip, ShatterVolume);
            Object.Destroy(host, clip.length + 0.25f);
        }

        private static void PruneVisuals()
        {
            for (int i = Visuals.Count - 1; i >= 0; i--)
            {
                if (Visuals[i] == null)
                    Visuals.RemoveAt(i);
            }
        }

        private static PlayerControllerB FindPlayer(ulong networkObjectId)
        {
            StartOfRound round = StartOfRound.Instance;
            PlayerControllerB[] players = round != null ? round.allPlayerScripts : null;
            if (players == null)
                return null;
            for (int i = 0; i < players.Length; i++)
            {
                if (players[i] != null && players[i].NetworkObjectId == networkObjectId)
                    return players[i];
            }

            return null;
        }

        private static bool IsFinite(Vector3 value) =>
            RocketRules.IsFinite(value.x) && RocketRules.IsFinite(value.y) && RocketRules.IsFinite(value.z);
    }
}
