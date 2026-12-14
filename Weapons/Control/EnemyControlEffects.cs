using System;
using System.Collections;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;

namespace Y4NGZUpgrades.Weapons.Control
{
    /// <summary>
    /// Shared enemy crowd-control runtime used by Cryo Grenade (freeze + ice patch slow) and Net Gun
    /// (pinned in place with a slowed struggling animation).
    /// Enforces NavMeshAgent speed on the AI owner right before <c>PreLateUpdate.AIUpdatePostScript</c>
    /// and restores it in <c>LateUpdate</c> so species speed writes never compound; pins a netted enemy's
    /// root to an anchor on the AI owner; enforces <c>creatureAnimator.speed</c> cleanly across every
    /// peer; fires callbacks when Cryo Freeze or Net Snare begins or ends so visuals attach and detach
    /// cleanly on every peer.
    /// </summary>
    internal static class EnemyControlEffects
    {
        private struct PendingSpeedRestore
        {
            public ulong EnemyId;
            public NavMeshAgent Agent;
        }

        private static readonly MultiChannelControlTable Table = new MultiChannelControlTable();
        private static readonly List<ulong> ScratchIds = new List<ulong>();
        private static readonly List<PendingSpeedRestore> PendingRestores = new List<PendingSpeedRestore>();
        // Brief post-freeze grace timestamp (server time) so a lethal blow that shatters a frozen enemy
        // still sees it as frozen during KillEnemy postfix even if something cleared it on death.
        private static readonly Dictionary<ulong, float> RecentFreezeUntil = new Dictionary<ulong, float>();

        private static EnemyControlRunner _runner;

        /// <summary>Raised on every peer when an enemy's control channel activates or ends.</summary>
        internal static event Action<EnemyAI, ControlEffectKind, bool> ChannelVisualChanged;

        internal static bool HostApply(
            EnemyAI enemy, ControlEffectKind kind, float moveMult, float animMult, float durationSeconds)
        {
            if (enemy == null || enemy.isEnemyDead || !enemy.IsSpawned)
                return false;

            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsServer || !manager.IsListening)
                return false;

            float duration = ControlRules.ClampDuration(durationSeconds);
            if (duration <= 0f)
                return false;

            float expiry = manager.ServerTime.TimeAsFloat + duration;
            ulong enemyId = enemy.NetworkObjectId;
            PeerApply(enemyId, kind, moveMult, animMult, expiry);
            EnemyControlNet.BroadcastState(enemyId, kind, moveMult, animMult, expiry);
            return true;
        }

        internal static bool HostClear(EnemyAI enemy, ControlEffectKind kind)
        {
            if (enemy == null || !enemy.IsSpawned)
                return false;

            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsServer || !manager.IsListening)
                return false;

            ulong enemyId = enemy.NetworkObjectId;
            bool had = Table.HasActive(enemyId, kind, manager.ServerTime.TimeAsFloat);
            PeerClear(enemyId, kind);
            if (had)
                EnemyControlNet.BroadcastClear(enemyId, kind);
            return had;
        }

        internal static void PeerApply(
            ulong enemyId, ControlEffectKind kind, float moveMult, float animMult, float expiryServerTime)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening)
                return;

            float now = manager.ServerTime.TimeAsFloat;
            bool wasActive = Table.HasActive(enemyId, kind, now);
            if (!Table.Apply(enemyId, kind, moveMult, animMult, expiryServerTime, now))
                return;

            if (kind == ControlEffectKind.CryoFreeze)
                RecentFreezeUntil[enemyId] = expiryServerTime + 0.35f;

            EnsureRunner();
            if (!wasActive)
            {
                EnemyAI enemy = ExtinguisherSlow.ResolveEnemy(manager, enemyId);
                if (enemy != null)
                    NotifyVisual(enemy, kind, active: true);
            }
        }

        internal static void PeerClear(ulong enemyId, ControlEffectKind kind)
        {
            NetworkManager manager = NetworkManager.Singleton;
            bool cleared = Table.ClearKind(enemyId, kind);
            if (kind == ControlEffectKind.CryoFreeze)
                RecentFreezeUntil.Remove(enemyId);

            if (!cleared)
                return;

            EnemyAI enemy = ExtinguisherSlow.ResolveEnemy(manager, enemyId);
            if (enemy != null)
            {
                NotifyVisual(enemy, kind, active: false);
                if (kind == ControlEffectKind.CryoFreeze && enemy.IsOwner && enemy.agent != null && enemy.agent.isOnNavMesh)
                {
                    try { enemy.agent.ResetPath(); }
                    catch { }
                }
            }
        }

        internal static bool IsFrozen(EnemyAI enemy)
        {
            if (Table.Count == 0 || enemy == null || !enemy.IsSpawned)
                return false;
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening)
                return false;
            return Table.HasActive(enemy.NetworkObjectId, ControlEffectKind.CryoFreeze, manager.ServerTime.TimeAsFloat);
        }

        /// <summary>True when frozen right now OR died during a freeze within the last 0.35 s (for shatter on death).</summary>
        internal static bool WasFrozenForShatter(EnemyAI enemy)
        {
            if (enemy == null || !enemy.IsSpawned)
                return false;
            if (IsFrozen(enemy))
                return true;
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening)
                return false;
            return RecentFreezeUntil.TryGetValue(enemy.NetworkObjectId, out float until)
                && manager.ServerTime.TimeAsFloat <= until;
        }

        internal static bool IsNetted(EnemyAI enemy)
        {
            if (Table.Count == 0 || enemy == null || !enemy.IsSpawned)
                return false;
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening)
                return false;
            return Table.HasActive(enemy.NetworkObjectId, ControlEffectKind.NetSnare, manager.ServerTime.TimeAsFloat);
        }

        internal static void ResetAll()
        {
            RestorePending();
            NetworkManager manager = NetworkManager.Singleton;
            Table.CopyIdsTo(ScratchIds);
            for (int i = 0; i < ScratchIds.Count; i++)
            {
                ulong id = ScratchIds[i];
                EnemyAI enemy = ExtinguisherSlow.ResolveEnemy(manager, id);
                RestoreAnimator(id, enemy);
                if (enemy != null)
                {
                    NotifyVisual(enemy, ControlEffectKind.CryoFreeze, false);
                    NotifyVisual(enemy, ControlEffectKind.NetSnare, false);
                }
            }
            ScratchIds.Clear();
            Table.Clear();
            RecentFreezeUntil.Clear();
        }

        private static void EnsureRunner()
        {
            if (_runner != null)
                return;
            var host = new GameObject("BetterArmoryEnemyControlRunner");
            UnityEngine.Object.DontDestroyOnLoad(host);
            host.hideFlags = HideFlags.HideAndDontSave;
            _runner = host.AddComponent<EnemyControlRunner>();
        }

        private static void Tick()
        {
            if (Table.Count == 0)
                return;

            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening || manager.SpawnManager == null)
            {
                ResetAll();
                return;
            }

            float now = manager.ServerTime.TimeAsFloat;
            Table.CopyIdsTo(ScratchIds);
            for (int i = 0; i < ScratchIds.Count; i++)
            {
                ulong id = ScratchIds[i];
                try
                {
                    EnemyAI enemy = ExtinguisherSlow.ResolveEnemy(manager, id);
                    bool alive = ExtinguisherSlow.IsAlive(enemy);
                    bool prevFrozen = Table.GetWasFrozen(id);

                    bool any = Table.Evaluate(
                        id, now,
                        out float moveMult, out float animMult,
                        out bool frozen, out bool netted, out _);

                    if (!alive || !any)
                    {
                        if (enemy != null)
                        {
                            RestoreSpeedIfOurs(id, enemy.agent);
                            RestoreAnimator(id, enemy);
                            NotifyVisual(enemy, ControlEffectKind.CryoFreeze, false);
                            NotifyVisual(enemy, ControlEffectKind.NetSnare, false);
                            if (alive && prevFrozen && enemy.IsOwner && enemy.agent != null && enemy.agent.isOnNavMesh)
                                enemy.agent.ResetPath();
                        }
                        Table.Remove(id);
                        continue;
                    }

                    // Detach individual channel visuals whose expiry just elapsed while another channel stayed live.
                    if (prevFrozen && !frozen && enemy != null)
                    {
                        NotifyVisual(enemy, ControlEffectKind.CryoFreeze, false);
                        if (enemy.IsOwner && enemy.agent != null && enemy.agent.isOnNavMesh)
                            enemy.agent.ResetPath();
                    }
                    Table.SetWasFrozen(id, frozen);
                    if (!netted && enemy != null)
                        NotifyVisual(enemy, ControlEffectKind.NetSnare, false);

                    // Every peer enforces animation slow/freeze.
                    EnforceAnimator(id, enemy, animMult);

                    // AI owner enforces NavMeshAgent speed non-compoundingly and pins a netted enemy.
                    if (enemy.IsOwner)
                    {
                        NavMeshAgent agent = enemy.agent;
                        bool agentLive = agent != null && agent.enabled && agent.isOnNavMesh;
                        if (agentLive)
                        {
                            Table.TryGetSpeedMemory(id, out ControlSpeedMemory mem);
                            float write = ControlRules.EnforceSpeed(ref mem, agent.speed, moveMult);
                            if (mem.Applied)
                            {
                                agent.speed = write;
                                PendingRestores.Add(new PendingSpeedRestore { EnemyId = id, Agent = agent });
                            }
                            Table.SetSpeedMemory(id, mem);
                            if (frozen || netted)
                                agent.velocity = Vector3.zero;
                        }
                        // The spider's visible body walks on its own in LateUpdate at the speed its
                        // Update wrote this frame.
                        if ((frozen || netted) && enemy is SandSpiderAI spider)
                            spider.spiderSpeed = 0f;
                        if (netted)
                            HoldInPlace(id, enemy, !agentLive || agent.isOnOffMeshLink);
                        else
                            Table.ClearHold(id);
                    }
                    else
                    {
                        Table.ClearHold(id);
                    }
                }
                catch (Exception e)
                {
                    Table.Remove(id);
                    if (LogGate.Every("BetterArmory.EnemyControl.tick", 10))
                        Plugin.Log?.LogWarning("[Control] enemy control tick failed for " + id + ": " + e.Message);
                }
            }
            ScratchIds.Clear();
        }

        /// <summary>
        /// Pins a netted enemy's root to its anchor on the AI owner; the owner's position sync then
        /// holds every other peer. A vanilla move the agent does not drive carries the anchor with it:
        /// special animations (clings, leaps, kill animations), a frame with the agent off or off the
        /// NavMesh (stuck relocations), an off-mesh link jump and the mineshaft elevator. A one-frame
        /// jump past <see cref="ControlRules.HoldTeleportMeters"/> (entrance, vent, warp) re-anchors, so
        /// the pin never fights a vanilla teleport or desyncs a peer.
        /// </summary>
        private static void HoldInPlace(ulong id, EnemyAI enemy, bool agentNotDriving)
        {
            Transform root = enemy.transform;
            Vector3 position = root.position;
            bool carried = enemy.inSpecialAnimation || agentNotDriving
                || (RoundManager.Instance != null && enemy.IsInsideMineshaftElevator(position));
            if (carried || !Table.TryGetHold(id, out float x, out float y, out float z))
            {
                Table.SetHold(id, position.x, position.y, position.z);
                return;
            }

            var anchor = new Vector3(x, y, z);
            switch (ControlRules.ResolveHold((position - anchor).sqrMagnitude))
            {
                case ControlHoldAction.SnapBack:
                    root.position = anchor;
                    break;
                case ControlHoldAction.Reanchor:
                    Table.SetHold(id, position.x, position.y, position.z);
                    break;
            }
        }

        private static void EnforceAnimator(ulong id, EnemyAI enemy, float animMult)
        {
            Animator anim = enemy != null ? enemy.creatureAnimator : null;
            if (anim == null)
                return;

            Table.TryGetAnimCapture(id, out bool captured, out float original);
            if (animMult < 0.999f)
            {
                if (!captured)
                {
                    original = anim.speed > 0.01f ? anim.speed : 1f;
                    Table.SetAnimCapture(id, true, original);
                }
                anim.speed = original * animMult;
            }
            else if (captured)
            {
                anim.speed = original;
                Table.SetAnimCapture(id, false, 1f);
            }
        }

        private static void RestoreAnimator(ulong id, EnemyAI enemy)
        {
            if (enemy == null || enemy.creatureAnimator == null)
                return;
            if (Table.TryGetAnimCapture(id, out bool captured, out float original) && captured)
            {
                enemy.creatureAnimator.speed = original;
                Table.SetAnimCapture(id, false, 1f);
            }
        }

        private static void RestorePending()
        {
            if (PendingRestores.Count == 0)
                return;
            for (int i = 0; i < PendingRestores.Count; i++)
                RestoreSpeedIfOurs(PendingRestores[i].EnemyId, PendingRestores[i].Agent);
            PendingRestores.Clear();
        }

        private static void RestoreSpeedIfOurs(ulong id, NavMeshAgent agent)
        {
            if (agent == null || !Table.TryGetSpeedMemory(id, out ControlSpeedMemory mem) || !mem.Applied)
                return;
            if (ControlRules.TryRestoreSpeed(ref mem, agent.speed, out float restore))
                agent.speed = restore;
            Table.SetSpeedMemory(id, mem);
        }

        private static void NotifyVisual(EnemyAI enemy, ControlEffectKind kind, bool active)
        {
            try { ChannelVisualChanged?.Invoke(enemy, kind, active); }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.EnemyControl.visual", 10))
                    Plugin.Log?.LogWarning("[Control] enemy visual callback threw: " + e.Message);
            }
        }

        private sealed class EnemyControlRunner : MonoBehaviour
        {
            private Coroutine _loop;

            private void OnEnable() => _loop = StartCoroutine(EnforceLoop());

            private void OnDisable()
            {
                if (_loop != null)
                {
                    StopCoroutine(_loop);
                    _loop = null;
                }
                RestorePending();
            }

            private void LateUpdate() => RestorePending();

            private static IEnumerator EnforceLoop()
            {
                while (true)
                {
                    yield return null;
                    try { Tick(); }
                    catch (Exception e)
                    {
                        if (LogGate.Every("BetterArmory.EnemyControl.loop", 10))
                            Plugin.Log?.LogWarning("[Control] enemy control loop failed: " + e.Message);
                    }
                }
            }
        }
    }
}
