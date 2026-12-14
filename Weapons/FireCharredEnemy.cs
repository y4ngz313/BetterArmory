using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Host-authoritative coordinator for procedural charred monster corpses.
    /// Records fire touches from Flamethrower stream, Ground Fire, Molotov pools, and burn DoT;
    /// when a recently fire-touched monster dies, the host chars it locally, caches the record
    /// for late-join replay, and broadcasts <see cref="FireCharredEnemyRules.CharredMessage"/>.
    /// </summary>
    internal static class FireCharredEnemy
    {
        private static readonly HostCharredEnemyTable HostTable = new HostCharredEnemyTable();
        private static readonly HashSet<ulong> AppliedPeers = new HashSet<ulong>();

        /// <summary>Host only. Records that <paramref name="enemy"/> was touched by fire right now.</summary>
        internal static void HostRecordFireTouch(EnemyAI enemy)
        {
            if (enemy == null || !enemy.IsSpawned || !IsServer())
                return;
            HostTable.RecordFireTouch(enemy.NetworkObjectId, Time.time);
        }

        /// <summary>Host only. Called when an enemy dies; chars and replicates if fire-touched recently.</summary>
        internal static void HostOnEnemyKilled(EnemyAI enemy)
        {
            if (enemy == null || !enemy.IsSpawned || !IsServer())
                return;
            if (CryoShatterEffect.IsShattered(enemy.NetworkObjectId))
                return;
            if (!HostTable.TryMarkCharredOnDeath(enemy.NetworkObjectId, Time.time, out CharredEnemyRecord record))
                return;

            ApplyLocal(enemy, in record);
            FireCharredEnemyNet.BroadcastCharred(in record);
        }

        /// <summary>Client only. Applies a replicated or late-join charred corpse record.</summary>
        internal static void ApplyReplicated(in CharredEnemyRecord record)
        {
            if (record.EnemyNetworkObjectId == 0UL || AppliedPeers.Contains(record.EnemyNetworkObjectId))
                return;

            EnemyAI enemy = ExtinguisherSlow.ResolveEnemy(NetworkManager.Singleton, record.EnemyNetworkObjectId);
            if (enemy == null)
                return;

            ApplyLocal(enemy, in record);
        }

        /// <summary>Host only. Collects all charred corpses from the current round marked as Replay.</summary>
        internal static void CollectForJoin(List<CharredEnemyRecord> destination)
        {
            if (!IsServer())
            {
                destination?.Clear();
                return;
            }
            HostTable.CollectForJoin(destination);
        }

        /// <summary>Round start, ship leave, end of game, disconnect: forget all fire touches and charred ids.</summary>
        internal static void ResetAll()
        {
            HostTable.Clear();
            AppliedPeers.Clear();
        }

        private static void ApplyLocal(EnemyAI enemy, in CharredEnemyRecord record)
        {
            if (enemy == null)
                return;
            if (!AppliedPeers.Add(record.EnemyNetworkObjectId))
                return;
            FireCharredEnemyVisual.Apply(enemy, record.Seed, record.Replay);
        }

        private static bool IsServer()
        {
            NetworkManager manager = NetworkManager.Singleton;
            return manager != null && manager.IsServer;
        }
    }
}
