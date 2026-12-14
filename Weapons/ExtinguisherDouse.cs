using System;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Who the Extinguisher has put out lately (#675), on the host only: enemies by
    /// <c>NetworkObjectId</c>, players by <c>actualClientId</c> (never <c>playerClientId</c>, #390),
    /// each doused for <see cref="ExtinguisherRules.DouseSeconds"/> after the latest spray hit.
    ///
    /// Better Armory's two fire sources ask before they burn: <c>FlamethrowerStreamDriver.TouchEnemy</c>
    /// skips its burn refresh for a doused enemy (its damage is unchanged), and
    /// <c>MolotovFirePools.TickServer</c> skips a doused player's burn tick. So a sprayed player
    /// stops burning at once (their victim-local <c>PlayerBurnAudio</c> lease lapses with its hiss),
    /// and a sprayed enemy's Y4NGZUpgrades burn visual is not cut short but runs out within its
    /// last refresh's few seconds, because nothing renews it.
    ///
    /// Clock: <c>Time.time</c>; the state never leaves the host. Pruned from the slow runner's host
    /// step; cleared at every boundary the slow resets at (<see cref="Patches.ExtinguisherPatches"/>).
    /// </summary>
    internal static class ExtinguisherDouse
    {
        private static readonly DouseTable Enemies = new DouseTable();
        private static readonly DouseTable Players = new DouseTable();
        // Cached once, so a prune allocates no delegate.
        private static readonly Func<ulong, bool> EnemyAlive = IsEnemyAlive;

        /// <summary>Anything doused at all; the slow runner skips its prune while false.</summary>
        internal static bool HasEntries => Enemies.Count > 0 || Players.Count > 0;

        /// <summary>Host only: a spray hit on <paramref name="enemy"/>. Ignores null, dead and
        /// unspawned enemies, and every call on a client.</summary>
        internal static void HostMarkEnemy(EnemyAI enemy)
        {
            if (enemy == null || enemy.isEnemyDead || !enemy.IsSpawned || !IsServer())
                return;

            Enemies.Mark(enemy.NetworkObjectId, Time.time, ExtinguisherRules.DouseSeconds);
            BetterArmory.Effects.StandaloneBurnNet.HostStopBurning(enemy);
            ExtinguisherSlow.EnsureRunner();
        }

        /// <summary>Host only: a spray hit on <paramref name="player"/>. Ignores null and every call
        /// on a client.</summary>
        internal static void HostMarkPlayer(PlayerControllerB player)
        {
            if (player == null || !IsServer())
                return;

            Players.Mark(player.actualClientId, Time.time, ExtinguisherRules.DouseSeconds);
            ExtinguisherSlow.EnsureRunner();
        }

        /// <summary>True while the host's douse on <paramref name="enemy"/> lasts; false on a client,
        /// for null or unspawned, or when not doused.</summary>
        internal static bool IsEnemyDoused(EnemyAI enemy)
        {
            if (Enemies.Count == 0 || enemy == null || !enemy.IsSpawned || !IsServer())
                return false;

            return Enemies.IsDoused(enemy.NetworkObjectId, Time.time);
        }

        /// <summary>True while the host's douse on <paramref name="player"/> lasts; false on a
        /// client, for null, or when not doused.</summary>
        internal static bool IsPlayerDoused(PlayerControllerB player)
        {
            if (Players.Count == 0 || player == null || !IsServer())
                return false;

            return Players.IsDoused(player.actualClientId, Time.time);
        }

        /// <summary>Drops expired entries and enemies that died or despawned. Allocation-free.</summary>
        internal static void Prune()
        {
            if (!HasEntries)
                return;

            float now = Time.time;
            Enemies.Prune(now, EnemyAlive);
            Players.Prune(now, null);
        }

        /// <summary>A round boundary or a disconnect: nobody is doused any more.</summary>
        internal static void Clear()
        {
            Enemies.Clear();
            Players.Clear();
        }

        private static bool IsEnemyAlive(ulong networkObjectId) =>
            ExtinguisherSlow.IsAlive(ExtinguisherSlow.ResolveEnemy(NetworkManager.Singleton, networkObjectId));

        private static bool IsServer()
        {
            NetworkManager manager = NetworkManager.Singleton;
            return manager != null && manager.IsServer;
        }
    }
}
