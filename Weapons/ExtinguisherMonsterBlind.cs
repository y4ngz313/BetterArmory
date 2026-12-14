using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Fire Extinguisher monster blind: breaks visual line-of-sight on sprayed creatures for ~3.5 s
    /// (stacking with <see cref="ExtinguisherSlow"/>'s 0.5x slow; sound-based hunters such as
    /// Eyeless Dogs still hear normally) and attaches a brief lingering mist puff around the
    /// blinded monster's head on every peer so players can read the status clearly.
    /// </summary>
    internal static class ExtinguisherMonsterBlind
    {
        private static readonly HostMonsterBlindTable HostTable = new HostMonsterBlindTable();
        private static readonly PeerMonsterBlindTable PeerTable = new PeerMonsterBlindTable();
        private static readonly Dictionary<ulong, GameObject> HeadMists = new Dictionary<ulong, GameObject>();
        private static readonly List<ulong> ScratchIds = new List<ulong>();

        private static ExtinguisherMonsterBlindRunner _runner;

        internal static void HostMark(EnemyAI enemy)
        {
            if (enemy == null || enemy.isEnemyDead || !enemy.IsSpawned)
                return;

            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsServer || !manager.IsListening)
                return;

            ExtinguisherTuning tuning = WeaponCatalog.Extinguisher.Extinguisher;
            if (tuning != null && !tuning.BlindEnabled)
                return;

            float now = manager.ServerTime.TimeAsFloat;
            float duration = ExtinguisherRules.DefaultMonsterBlindSeconds;
            ulong enemyId = enemy.NetworkObjectId;

            if (!HostTable.Mark(enemyId, now, duration, out float expiry))
                return;

            PeerApply(enemyId, expiry);
            ExtinguisherMonsterBlindNet.Broadcast(enemyId, expiry);
        }

        internal static void PeerApply(ulong enemyNetworkObjectId, float expiryServerTime)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening)
                return;

            float now = manager.ServerTime.TimeAsFloat;
            if (!PeerTable.Apply(enemyNetworkObjectId, expiryServerTime, now))
                return;

            EnsureRunner();
            EnsureHeadMist(manager, enemyNetworkObjectId);
        }

        /// <summary>Fast O(1) sight-blind query called by <see cref="Patches.ExtinguisherMonsterBlindPatches"/>.</summary>
        internal static bool IsBlinded(EnemyAI enemy)
        {
            if (PeerTable.Count == 0 || enemy == null || enemy.isEnemyDead || !enemy.IsSpawned)
                return false;
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening)
                return false;
            return PeerTable.IsBlinded(enemy.NetworkObjectId, manager.ServerTime.TimeAsFloat);
        }

        internal static void ResetAll()
        {
            HostTable.Clear();
            PeerTable.Clear();
            foreach (GameObject mist in HeadMists.Values)
            {
                if (mist != null)
                    UnityEngine.Object.Destroy(mist);
            }
            HeadMists.Clear();
            ScratchIds.Clear();
        }

        private static void EnsureRunner()
        {
            if (_runner != null)
                return;
            var host = new GameObject("BetterArmoryExtinguisherMonsterBlindRunner");
            UnityEngine.Object.DontDestroyOnLoad(host);
            host.hideFlags = HideFlags.HideAndDontSave;
            _runner = host.AddComponent<ExtinguisherMonsterBlindRunner>();
        }

        private static void EnsureHeadMist(NetworkManager manager, ulong enemyId)
        {
            if (HeadMists.TryGetValue(enemyId, out GameObject existing) && existing != null)
                return;

            EnemyAI enemy = ExtinguisherSlow.ResolveEnemy(manager, enemyId);
            if (!ExtinguisherSlow.IsAlive(enemy))
                return;

            Transform anchor = enemy.eye != null ? enemy.eye : enemy.transform;
            Vector3 localOffset = enemy.eye != null ? Vector3.zero : Vector3.up * 1.15f;
            GameObject mist = ExtinguisherContentAssets.CreateMonsterBlindMistObject(anchor, localOffset);
            if (mist == null)
                return;

            mist.SetActive(true);
            foreach (ParticleSystem ps in mist.GetComponentsInChildren<ParticleSystem>(true))
                ps.Play(false);
            HeadMists[enemyId] = mist;
        }

        private static void Tick()
        {
            if (HostTable.Count == 0 && PeerTable.Count == 0 && HeadMists.Count == 0)
                return;

            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening)
            {
                ResetAll();
                return;
            }

            float now = manager.ServerTime.TimeAsFloat;
            if (manager.IsServer)
                HostTable.Prune(now);
            else if (HostTable.Count > 0)
                HostTable.Clear();

            PeerTable.CopyIdsTo(ScratchIds);
            for (int i = 0; i < ScratchIds.Count; i++)
            {
                ulong id = ScratchIds[i];
                EnemyAI enemy = ExtinguisherSlow.ResolveEnemy(manager, id);
                if (!ExtinguisherSlow.IsAlive(enemy) || !PeerTable.IsBlinded(id, now))
                {
                    PeerTable.Remove(id);
                    ReleaseHeadMist(id);
                }
            }
            ScratchIds.Clear();

            if (HeadMists.Count > 0)
            {
                foreach (ulong id in HeadMists.Keys)
                {
                    if (!PeerTable.IsBlinded(id, now))
                        ScratchIds.Add(id);
                }
                for (int i = 0; i < ScratchIds.Count; i++)
                    ReleaseHeadMist(ScratchIds[i]);
                ScratchIds.Clear();
            }
        }

        private static void ReleaseHeadMist(ulong enemyId)
        {
            if (!HeadMists.TryGetValue(enemyId, out GameObject mist))
                return;
            HeadMists.Remove(enemyId);
            if (mist == null)
                return;

            mist.transform.SetParent(null, worldPositionStays: true);
            foreach (ParticleSystem ps in mist.GetComponentsInChildren<ParticleSystem>(true))
                ps.Stop(false, ParticleSystemStopBehavior.StopEmitting);
            UnityEngine.Object.Destroy(mist, 1.5f);
        }

        private sealed class ExtinguisherMonsterBlindRunner : MonoBehaviour
        {
            private void Update()
            {
                try { Tick(); }
                catch (Exception e)
                {
                    if (LogGate.Every("BetterArmory.ExtinguisherMonsterBlind.tick", 10))
                        Plugin.Log?.LogWarning("[Extinguisher] monster blind tick failed: " + e.Message);
                }
            }
        }
    }
}
