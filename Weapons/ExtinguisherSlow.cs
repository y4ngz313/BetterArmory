using System;
using System.Collections;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The Extinguisher's enemy slow (#675, D6). Better Armory owns it end to end; nothing crosses
    /// the Y4NGZUpgrades seam. Players are never slowed: only <see cref="HostMark"/> starts a slow,
    /// and it takes an <see cref="EnemyAI"/>.
    ///
    /// <b>Host.</b> A spray hit marks the enemy's <c>NetworkObjectId</c> in a
    /// <see cref="HostSlowTable"/>. Every frame the host resolves each id, drops the dead, missing
    /// and expired, and tells the enemy's AI owner (<c>OwnerClientId</c>) whenever the table says
    /// so: itself directly through <see cref="OwnerApply"/>, anyone else through
    /// <see cref="ExtinguisherSlowNet.Send"/>. The send is remembered per owner, so an ownership
    /// change mid-chase reaches the new owner on the next host frame.
    ///
    /// <b>AI owner.</b> The <see cref="OwnerSlowTable"/> holds what this peer was told. Each frame,
    /// after every species' own speed write and before the NavMesh agent moves, the agent's speed is
    /// scaled; after the move the species' own value is put back, so a species that reads its speed
    /// back next frame never compounds the slow. An entry drops on death, on ownership loss
    /// (<c>!IsOwner</c>; the new owner gets its own message), on agent loss and on expiry.
    ///
    /// Both clocks are <c>NetworkManager.ServerTime.TimeAsFloat</c>, on every peer. Round start,
    /// ship leave, end of game and disconnect call <see cref="ResetAll"/>
    /// (<see cref="Patches.ExtinguisherPatches"/>). Dropping or pocketing the weapon touches nothing
    /// here: a slow outlives the spray that set it by its own few seconds.
    /// </summary>
    internal static class ExtinguisherSlow
    {
        private const string LogPrefix = "[Extinguisher] ";
        /// <summary>The host prunes the douse tables no more often than this.</summary>
        private const float DousePruneIntervalSeconds = 0.25f;
        private const float ErrorLogIntervalSeconds = 2f;

        private struct PendingRestore
        {
            public ulong EnemyId;
            public NavMeshAgent Agent;
        }

        private static readonly HostSlowTable HostTable = new HostSlowTable();
        private static readonly OwnerSlowTable OwnerTable = new OwnerSlowTable();
        // Reused id copies, so either table can lose entries while it is walked; no per-frame allocation.
        private static readonly List<ulong> HostIds = new List<ulong>();
        private static readonly List<ulong> OwnerIds = new List<ulong>();
        // The agents scaled this frame, restored after the NavMesh move.
        private static readonly List<PendingRestore> PendingRestores = new List<PendingRestore>();

        private static ExtinguisherSlowRunner _runner;
        private static float _nextDousePruneAt;
        private static float _nextErrorLogAt;

        /// <summary>
        /// Host only. A spray hit on <paramref name="enemy"/>: its slow lasts the configured
        /// <see cref="ExtinguisherTuning.SlowSeconds"/> from now (server clock), or longer if it
        /// already does. Ignores null, dead and unspawned enemies, and every call on a client.
        /// </summary>
        internal static void HostMark(EnemyAI enemy)
        {
            if (enemy == null || enemy.isEnemyDead || !enemy.IsSpawned)
                return;

            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsServer || !manager.IsListening)
                return;

            ExtinguisherTuning tuning = WeaponCatalog.Extinguisher.Extinguisher;
            float seconds = ExtinguisherRules.ClampSlowSeconds(tuning != null ? tuning.SlowSeconds : float.NaN);
            HostTable.Mark(enemy.NetworkObjectId, manager.ServerTime.TimeAsFloat, seconds);
            EnsureRunner();
        }

        /// <summary>
        /// This peer, as the enemy's AI owner, slows the enemy until <paramref name="expiryServerTime"/>
        /// (server clock). Reached from a received Slow message and from the host's own direct path.
        /// A late message whose expiry has already passed starts nothing.
        /// </summary>
        internal static void OwnerApply(ulong enemyNetworkObjectId, float multiplier, float expiryServerTime)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening)
                return;

            if (OwnerTable.Apply(enemyNetworkObjectId, multiplier, expiryServerTime, manager.ServerTime.TimeAsFloat))
                EnsureRunner();
        }

        /// <summary>
        /// Every boundary: puts back any slowed speed still on an agent that exists and still carries
        /// our write, then forgets every slow on both sides. Safe on every peer, at any time, with or
        /// without a NetworkManager.
        /// </summary>
        internal static void ResetAll()
        {
            RestorePending();
            OwnerTable.Clear();
            HostTable.Clear();
            OwnerIds.Clear();
            HostIds.Clear();
        }

        /// <summary>Creates the hidden, persistent runner on first use. Idempotent.</summary>
        internal static void EnsureRunner()
        {
            if (_runner != null)
                return;

            GameObject host = new GameObject("BetterArmoryExtinguisherSlowRunner");
            UnityEngine.Object.DontDestroyOnLoad(host);
            host.hideFlags = HideFlags.HideAndDontSave;
            _runner = host.AddComponent<ExtinguisherSlowRunner>();
        }

        /// <summary>The spawned enemy behind <paramref name="networkObjectId"/>, or null. The
        /// component may sit on the NetworkObject, a child or a parent.</summary>
        internal static EnemyAI ResolveEnemy(NetworkManager manager, ulong networkObjectId)
        {
            NetworkSpawnManager spawns = manager != null ? manager.SpawnManager : null;
            if (spawns == null
                || !spawns.SpawnedObjects.TryGetValue(networkObjectId, out NetworkObject networkObject)
                || networkObject == null)
            {
                return null;
            }

            EnemyAI enemy = networkObject.GetComponent<EnemyAI>();
            if (enemy != null)
                return enemy;
            enemy = networkObject.GetComponentInChildren<EnemyAI>();
            if (enemy != null)
                return enemy;
            return networkObject.GetComponentInParent<EnemyAI>();
        }

        /// <summary>Exists, is spawned and is not dead.</summary>
        internal static bool IsAlive(EnemyAI enemy) =>
            enemy != null && !enemy.isEnemyDead && enemy.IsSpawned;

        /// <summary>
        /// One pass, run by <see cref="ExtinguisherSlowRunner.EnforceLoop"/> after every Update:
        /// host evaluation and the douse prune first, then this peer's owner enforcement, so a slow
        /// the host applies to itself is enforced the same frame. Nothing runs while every table is
        /// empty.
        /// </summary>
        private static void Tick()
        {
            bool douse = ExtinguisherDouse.HasEntries;
            if (HostTable.Count == 0 && OwnerTable.Count == 0 && !douse)
                return;

            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening || manager.SpawnManager == null)
                return;

            if (manager.IsServer)
            {
                if (douse && Time.time >= _nextDousePruneAt)
                {
                    _nextDousePruneAt = Time.time + DousePruneIntervalSeconds;
                    ExtinguisherDouse.Prune();
                }

                if (HostTable.Count > 0)
                    HostStep(manager);
            }
            else if (HostTable.Count > 0)
            {
                // Only a server marks; a peer that is no longer one has nobody to tell.
                HostTable.Clear();
            }

            if (OwnerTable.Count > 0)
                OwnerStep(manager);
        }

        /// <summary>Host: per slowed enemy, drop the dead and expired, and tell the AI owner when
        /// the table asks for a send (never told, owner changed, expiry moved).</summary>
        private static void HostStep(NetworkManager manager)
        {
            float now = manager.ServerTime.TimeAsFloat;
            ulong localClientId = manager.LocalClientId;
            ExtinguisherTuning tuning = WeaponCatalog.Extinguisher.Extinguisher;
            float multiplier = ExtinguisherRules.ClampSlowMultiplier(tuning != null ? tuning.SlowMultiplier : float.NaN);

            HostTable.CopyIdsTo(HostIds);
            for (int i = 0; i < HostIds.Count; i++)
            {
                ulong id = HostIds[i];
                try
                {
                    EnemyAI enemy = ResolveEnemy(manager, id);
                    bool alive = IsAlive(enemy);
                    ulong owner = alive ? enemy.OwnerClientId : 0UL;
                    switch (HostTable.Evaluate(id, alive, owner, now))
                    {
                        case HostSlowVerdict.RemoveDead:
                        case HostSlowVerdict.RemoveExpired:
                            HostTable.Remove(id);
                            break;
                        case HostSlowVerdict.Send:
                            float expiry = HostTable.ExpiryOf(id);
                            if (owner == localClientId)
                                OwnerApply(id, multiplier, expiry);
                            else if (manager.ConnectedClients.ContainsKey(owner))
                                ExtinguisherSlowNet.Send(owner, id, multiplier, expiry);
                            HostTable.MarkSent(id, owner);
                            break;
                    }
                }
                catch (Exception e)
                {
                    // A failing entry is dropped so it cannot fail every frame.
                    HostTable.Remove(id);
                    LogError("host evaluation", id, e);
                }
            }

            HostIds.Clear();
        }

        /// <summary>AI owner: per entry, drop it (putting our speed back if the agent still carries
        /// it) or scale this frame's species speed and queue the restore.</summary>
        private static void OwnerStep(NetworkManager manager)
        {
            float now = manager.ServerTime.TimeAsFloat;

            OwnerTable.CopyIdsTo(OwnerIds);
            for (int i = 0; i < OwnerIds.Count; i++)
            {
                ulong id = OwnerIds[i];
                try
                {
                    EnemyAI enemy = ResolveEnemy(manager, id);
                    bool alive = IsAlive(enemy);
                    NavMeshAgent agent = enemy != null ? enemy.agent : null;
                    bool agentUsable = agent != null && agent.enabled && agent.isOnNavMesh;
                    OwnerSlowVerdict verdict = OwnerTable.Evaluate(id, alive, alive && enemy.IsOwner, agentUsable, now);
                    if (verdict != OwnerSlowVerdict.Enforce)
                    {
                        RestoreIfOurs(id, agent);
                        OwnerTable.Remove(id);
                        continue;
                    }

                    OwnerTable.TryGet(id, out float multiplier, out _, out SlowSpeedState speed);
                    float write = ExtinguisherRules.EnforceSpeed(ref speed, agent.speed, multiplier);
                    if (speed.Applied)
                    {
                        agent.speed = write;
                        PendingRestores.Add(new PendingRestore { EnemyId = id, Agent = agent });
                    }
                    OwnerTable.SetSpeed(id, speed);
                }
                catch (Exception e)
                {
                    OwnerTable.Remove(id);
                    LogError("enforcement", id, e);
                }
            }

            OwnerIds.Clear();
        }

        /// <summary>After the NavMesh move (and on reset or a disabled runner): every agent scaled
        /// this frame gets the species' own value back if it still carries ours.</summary>
        private static void RestorePending()
        {
            if (PendingRestores.Count == 0)
                return;

            for (int i = 0; i < PendingRestores.Count; i++)
            {
                PendingRestore pending = PendingRestores[i];
                try
                {
                    RestoreIfOurs(pending.EnemyId, pending.Agent);
                }
                catch (Exception e)
                {
                    LogError("restore", pending.EnemyId, e);
                }
            }

            PendingRestores.Clear();
        }

        /// <summary>Writes the species' own speed back when our scaled value is still on the agent;
        /// another writer's value stands. Clears the applied flag either way.</summary>
        private static void RestoreIfOurs(ulong id, NavMeshAgent agent)
        {
            if (agent == null || !OwnerTable.TryGet(id, out _, out _, out SlowSpeedState speed) || !speed.Applied)
                return;

            if (ExtinguisherRules.TryRestoreSpeed(ref speed, agent.speed, out float restore))
                agent.speed = restore;
            OwnerTable.SetSpeed(id, speed);
        }

        /// <summary>Rate-limited, so one broken enemy cannot flood the log.</summary>
        private static void LogError(string step, ulong enemyId, Exception e)
        {
            if (Time.unscaledTime < _nextErrorLogAt)
                return;

            _nextErrorLogAt = Time.unscaledTime + ErrorLogIntervalSeconds;
            Plugin.Log?.LogWarning(LogPrefix + "slow " + step + " failed for enemy " + enemyId + ": " + e.Message);
        }

        /// <summary>
        /// The slow's own persistent host (hidden, <c>DontDestroyOnLoad</c>). Its coroutine is the
        /// enforce point, its <c>LateUpdate</c> the restore point. Re-enabling it restarts the loop;
        /// disabling it puts back every speed it scaled this frame.
        /// </summary>
        private sealed class ExtinguisherSlowRunner : MonoBehaviour
        {
            private Coroutine _loop;

            private void OnEnable()
            {
                _loop = StartCoroutine(EnforceLoop());
            }

            private void OnDisable()
            {
                if (_loop != null)
                {
                    StopCoroutine(_loop);
                    _loop = null;
                }

                RestorePending();
            }

            /// <summary>Runs after the NavMesh agents moved (PlayerLoop <c>PreLateUpdate.AIUpdatePostScript</c>
            /// precedes <c>LateUpdate</c>), so the species reads its own value next frame.</summary>
            private void LateUpdate()
            {
                RestorePending();
            }

            /// <summary>
            /// The enforce point. A <c>yield return null</c> loop resumes after every
            /// <c>MonoBehaviour.Update</c> of the frame and before the NavMesh agents move
            /// (<c>PreLateUpdate.AIUpdatePostScript</c>), the point Y4NGZUpgrades'
            /// <c>BurnReaction.TickLoop</c> uses (BurnReaction.cs:706). By then each species has
            /// written its own <c>agent.speed</c> for the frame: <c>EnemyAI.Update</c> runs
            /// <c>DoAIInterval</c> inside it (EnemyAI.cs:1777), whose writes are absolute (JesterAI.cs:73-77,
            /// SpringManAI.cs:141/168, FlowermanAI.cs:190), and the species' <c>Update</c> writes,
            /// several read-modify-write, follow: FlowermanAI.cs:435/439/515, SpringManAI.cs:375/473,
            /// JesterAI.cs:263 (its <c>base.Update()</c> runs last, :291), ForestGiantAI.cs:453/477.
            /// Scaling here and restoring in <see cref="LateUpdate"/> keeps those writes from compounding.
            /// </summary>
            private static IEnumerator EnforceLoop()
            {
                while (true)
                {
                    yield return null;
                    try
                    {
                        Tick();
                    }
                    catch (Exception e)
                    {
                        LogError("tick", 0UL, e);
                    }
                }
            }
        }
    }
}
