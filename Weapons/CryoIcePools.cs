using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using Y4NGZUpgrades.Weapons.Control;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Host-authoritative Cryo Grenade detonation, lingering slippery ice floor patches, and
    /// fire-thaw / ice-melt interaction with Flamethrower, Ground Fire, and Molotov pools.
    /// </summary>
    internal static class CryoIcePools
    {
        private sealed class LivePatchVisual
        {
            internal uint Id;
            internal Vector3 Position;
            internal float StartTime;
            internal float Duration;
            internal GameObject Root;
            internal Material PatchMaterialInstance;
            internal ParticleSystem Mist;
        }

        private const float SnapLift = 0.12f;
        private const float ServerSweepInterval = 0.12f;
        private const int EnemyMask = 1 << 19;

        private static readonly CryoPatchRegistry HostRegistry = new CryoPatchRegistry();
        private static readonly CryoPatchRegistry ClientRegistry = new CryoPatchRegistry();
        private static readonly List<LivePatchVisual> Visuals = new List<LivePatchVisual>();
        private static readonly List<uint> MeltScratch = new List<uint>();
        private static readonly Collider[] EnemyOverlapBuffer = new Collider[128];
        private static readonly HashSet<EnemyAI> CandidateEnemies = new HashSet<EnemyAI>();

        /// <summary>Host: server time each entity's ice slow, as last broadcast, runs until.</summary>
        private static readonly Dictionary<ulong, float> IceLeaseUntil = new Dictionary<ulong, float>();

        private static float _nextServerSweepAt;

        /// <summary>
        /// Host only (and offline). Snaps the burst to the floor, freezes every unoccluded monster
        /// and player inside <see cref="CryoGrenadeRules.BlastRadius"/>, spawns the ice floor patch,
        /// and broadcasts the detonation to all clients.
        /// </summary>
        internal static void HostDetonate(ulong throwerId, uint throwId, Vector3 point, Vector3 normal)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager != null && !manager.IsServer)
                return;
            if (!IsFinite(point) || !IsFinite(normal))
                return;

            Vector3 blastCenter = point + (normal.sqrMagnitude > 0.001f ? normal.normalized * 0.25f : Vector3.up * 0.25f);
            SnapToFloor(ref point, ref normal);

            float now = Time.time;
            int seed = UnityEngine.Random.Range(1, int.MaxValue);
            CryoPatchRecord rec = HostRegistry.AddHost(
                throwerId, throwId, point.x, point.y, point.z,
                normal.x, normal.y, normal.z, seed, now, CryoGrenadeRules.IcePatchDurationSeconds);

            SpawnPatchVisual(in rec, CryoGrenadeRules.IcePatchDurationSeconds, playBurst: true);
            CryoNet.PublishDetonate(in rec, CryoGrenadeRules.IcePatchDurationSeconds);

            FreezeTargetsInBlast(blastCenter);
        }

        internal static void OnRemoteDetonate(in CryoPatchRecord rec, float remaining)
        {
            CryoGrenadeProjectile.BurstSynced(rec.ThrowerNetworkObjectId, rec.ThrowId);
            if (!ClientRegistry.AddRemote(in rec))
                return;
            SpawnPatchVisual(in rec, remaining, playBurst: true);
        }

        internal static void OnSnapshotPatch(in CryoPatchRecord rec, float remaining)
        {
            if (!ClientRegistry.AddRemote(in rec))
                return;
            SpawnPatchVisual(in rec, remaining, playBurst: false);
        }

        internal static void OnRemotePatchMelted(uint patchId)
        {
            ClientRegistry.Remove(patchId);
            DestroyVisual(patchId, spawnMeltSteam: true);
        }

        internal static void CollectSnapshot(List<CryoPatchRecord> into)
        {
            float now = Time.time;
            HostRegistry.Prune(now);
            HostRegistry.Snapshot(now, into);
        }

        /// <summary>
        /// Host only. Melts any Cryo ice patch overlapped by Flamethrower stream, Ground Fire, or
        /// a Molotov fire pool, spawning a steam hiss and replicating the melt to every peer.
        /// </summary>
        internal static void HostTryMeltNear(Vector3 firePoint, float fireRadius)
        {
            if (HostRegistry.Count == 0)
                return;
            NetworkManager manager = NetworkManager.Singleton;
            if (manager != null && !manager.IsServer)
                return;

            HostRegistry.FindOverlappingFire(firePoint.x, firePoint.y, firePoint.z, fireRadius, MeltScratch);
            for (int i = 0; i < MeltScratch.Count; i++)
            {
                uint id = MeltScratch[i];
                if (!HostRegistry.Remove(id))
                    continue;
                DestroyVisual(id, spawnMeltSteam: true);
                CryoNet.PublishPatchMelt(id);
            }
            MeltScratch.Clear();
        }

        /// <summary>Host only. Fire (Flamethrower / Ground Fire / Molotov) immediately thaws a frozen monster.</summary>
        internal static bool HostThawEnemy(EnemyAI enemy)
        {
            if (enemy == null || !EnemyControlEffects.HostClear(enemy, ControlEffectKind.CryoFreeze))
                return false;
            Plugin.Log?.LogInfo($"[Cryo] Thawed frozen enemy '{enemy.GetType().Name}' (netId={enemy.NetworkObjectId}) via fire.");
            CryoContentAssets.SpawnBurstCloud(enemy.transform.position + Vector3.up * 0.9f, 1.5f, "cryo_thaw_hiss", CryoGrenadeRules.ThawSoundVolume);
            return true;
        }

        /// <summary>Host only. Fire (Flamethrower / Molotov) immediately thaws a frozen player.</summary>
        internal static bool HostThawPlayer(PlayerControllerB player)
        {
            if (player == null || !PlayerControlEffects.HostClear(player, ControlEffectKind.CryoFreeze))
                return false;
            CryoContentAssets.SpawnBurstCloud(player.transform.position + Vector3.up * 1.0f, 1.4f, "cryo_thaw_hiss", CryoGrenadeRules.ThawSoundVolume);
            return true;
        }

        /// <summary>Driven every frame by <see cref="BetterArmory.ArmoryPersistentRunner"/>.</summary>
        internal static void Tick()
        {
            TickVisuals();
            TickServer();
        }

        internal static void ClearAll(string reason)
        {
            for (int i = Visuals.Count - 1; i >= 0; i--)
                DestroyVisualRecord(Visuals[i]);
            Visuals.Clear();
            HostRegistry.Clear();
            ClientRegistry.Clear();
            MeltScratch.Clear();
            IceLeaseUntil.Clear();
            CryoGrenadeProjectile.DestroyAllActive();
            CryoShatterEffect.ResetAll();
        }

        private static void FreezeTargetsInBlast(Vector3 center)
        {
            bool anyFrozen = false;

            // Freeze monsters inside BlastRadius — use layer-19 OverlapSphere PLUS SpawnedEnemies
            // so exterior/daytime/modded monsters (not listed in RoundManager.SpawnedEnemies) also freeze.
            CandidateEnemies.Clear();
            int hitCount = Physics.OverlapSphereNonAlloc(
                center,
                CryoGrenadeRules.BlastRadius + 0.85f,
                EnemyOverlapBuffer,
                EnemyMask,
                QueryTriggerInteraction.Collide);
            for (int i = 0; i < hitCount; i++)
            {
                Collider col = EnemyOverlapBuffer[i];
                if (col == null) continue;
                EnemyAI enemy = col.GetComponentInParent<EnemyAI>();
                if (enemy != null)
                    CandidateEnemies.Add(enemy);
            }

            List<EnemyAI> spawned = RoundManager.Instance != null ? RoundManager.Instance.SpawnedEnemies : null;
            if (spawned != null)
            {
                for (int i = 0; i < spawned.Count; i++)
                {
                    if (spawned[i] != null)
                        CandidateEnemies.Add(spawned[i]);
                }
            }

            int candidateCount = CandidateEnemies.Count;
            int frozenEnemyCount = 0;
            foreach (EnemyAI enemy in CandidateEnemies)
            {
                if (TryFreezeEnemy(enemy, center))
                {
                    anyFrozen = true;
                    frozenEnemyCount++;
                }
            }
            CandidateEnemies.Clear();
            Plugin.Log?.LogInfo($"[Cryo] Blast at ({center.x:F1},{center.y:F1},{center.z:F1}): candidateEnemies={candidateCount}, frozenEnemies={frozenEnemyCount}.");

            // Freeze players inside BlastRadius.
            StartOfRound round = StartOfRound.Instance;
            PlayerControllerB[] players = round != null ? round.allPlayerScripts : null;
            if (players != null)
            {
                for (int i = 0; i < players.Length; i++)
                {
                    PlayerControllerB player = players[i];
                    if (player == null || !player.isPlayerControlled || player.isPlayerDead)
                        continue;
                    Vector3 chest = player.transform.position + Vector3.up * 0.95f;
                    Vector3 delta = chest - center;
                    if (!CryoGrenadeRules.IsInsideSphere(delta.x, delta.y, delta.z, CryoGrenadeRules.BlastRadius))
                        continue;
                    if (FlamethrowerStreamDriver.IsWorldOccluded(center, chest, null))
                        continue;
                    if (PlayerControlEffects.HostApply(
                            player, ControlEffectKind.CryoFreeze, 0f, 0f, CryoGrenadeRules.PlayerFreezeSeconds))
                    {
                        anyFrozen = true;
                    }
                }
            }

            if (anyFrozen)
            {
                var crackHost = new GameObject("Y4NGZ_CryoFreezeCrackSFX");
                crackHost.transform.position = center;
                CryoContentAssets.PlayOneShotAt(crackHost, "cryo_freeze_crack", CryoGrenadeRules.SoundVolume);
                UnityEngine.Object.Destroy(crackHost, 2.5f);
            }
        }

        private static bool TryFreezeEnemy(EnemyAI enemy, Vector3 center)
        {
            if (enemy == null || enemy.isEnemyDead || !enemy.IsSpawned)
                return false;

            float duration = ControlRules.CryoDurationForSpecies(
                enemy.GetType().Name, CryoGrenadeRules.NormalEnemyFreezeSeconds);
            if (!(duration > 0f))
                return false;

            Vector3 probe = enemy.transform.position + Vector3.up * 0.85f;
            Vector3 d = probe - center;
            bool inside = CryoGrenadeRules.IsInsideSphere(d.x, d.y, d.z, CryoGrenadeRules.BlastRadius);
            if (!inside)
            {
                Vector3 rootD = enemy.transform.position - center;
                inside = CryoGrenadeRules.IsInsideSphere(rootD.x, rootD.y, rootD.z, CryoGrenadeRules.BlastRadius);
                if (inside)
                    probe = enemy.transform.position + Vector3.up * 0.35f;
            }
            if (!inside || FlamethrowerStreamDriver.IsWorldOccluded(center, probe, enemy))
                return false;

            return EnemyControlEffects.HostApply(enemy, ControlEffectKind.CryoFreeze, 0f, 0f, duration);
        }

        /// <summary>
        /// Host: slows every monster and player standing on ice. Each slow is a lease of
        /// <see cref="CryoGrenadeRules.IcePatchTickLeaseSeconds"/> that is renewed, and so broadcast,
        /// only when it is about to lapse, not on every sweep.
        /// </summary>
        private static void TickServer()
        {
            if (HostRegistry.Count == 0)
            {
                IceLeaseUntil.Clear();
                return;
            }
            if (Time.time < _nextServerSweepAt)
                return;
            _nextServerSweepAt = Time.time + ServerSweepInterval;

            NetworkManager manager = NetworkManager.Singleton;
            if (manager != null && !manager.IsServer)
                return;

            HostRegistry.Prune(Time.time);
            if (HostRegistry.Count == 0 || manager == null)
                return;

            float serverNow = manager.ServerTime.TimeAsFloat;
            IReadOnlyList<CryoPatchRecord> patches = HostRegistry.Active;

            // Slow enemies traversing ice patches (OverlapSphere catches exterior & modded monsters too).
            CandidateEnemies.Clear();
            for (int p = 0; p < patches.Count; p++)
            {
                CryoPatchRecord patch = patches[p];
                Vector3 patchCenter = new Vector3(patch.X, patch.Y + 0.5f, patch.Z);
                int hitCount = Physics.OverlapSphereNonAlloc(
                    patchCenter,
                    CryoGrenadeRules.IcePatchRadius + 0.75f,
                    EnemyOverlapBuffer,
                    EnemyMask,
                    QueryTriggerInteraction.Collide);
                for (int i = 0; i < hitCount; i++)
                {
                    Collider col = EnemyOverlapBuffer[i];
                    if (col == null) continue;
                    EnemyAI enemy = col.GetComponentInParent<EnemyAI>();
                    if (enemy != null)
                        CandidateEnemies.Add(enemy);
                }
            }
            List<EnemyAI> enemies = RoundManager.Instance != null ? RoundManager.Instance.SpawnedEnemies : null;
            if (enemies != null)
            {
                for (int e = 0; e < enemies.Count; e++)
                {
                    if (enemies[e] != null)
                        CandidateEnemies.Add(enemies[e]);
                }
            }
            foreach (EnemyAI enemy in CandidateEnemies)
            {
                if (enemy == null || enemy.isEnemyDead || !enemy.IsSpawned || !IceLeaseDue(enemy.NetworkObjectId, serverNow))
                    continue;
                if (OnAnyPatch(patches, enemy.transform.position)
                    && EnemyControlEffects.HostApply(
                        enemy, ControlEffectKind.IcePatch,
                        CryoGrenadeRules.IcePatchEnemyMoveMult, 0.85f,
                        CryoGrenadeRules.IcePatchTickLeaseSeconds))
                {
                    IceLeaseUntil[enemy.NetworkObjectId] = serverNow + CryoGrenadeRules.IcePatchTickLeaseSeconds;
                }
            }
            CandidateEnemies.Clear();

            // Slow & slip players traversing ice patches.
            StartOfRound round = StartOfRound.Instance;
            PlayerControllerB[] players = round != null ? round.allPlayerScripts : null;
            if (players == null)
                return;
            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB player = players[i];
                if (player == null || !player.isPlayerControlled || player.isPlayerDead || !IceLeaseDue(player.NetworkObjectId, serverNow))
                    continue;
                if (OnAnyPatch(patches, player.transform.position)
                    && PlayerControlEffects.HostApply(
                        player, ControlEffectKind.IcePatch,
                        CryoGrenadeRules.IcePatchPlayerMoveMult, 1f,
                        CryoGrenadeRules.IcePatchTickLeaseSeconds))
                {
                    IceLeaseUntil[player.NetworkObjectId] = serverNow + CryoGrenadeRules.IcePatchTickLeaseSeconds;
                }
            }
        }

        private static bool IceLeaseDue(ulong networkObjectId, float serverNow) =>
            CryoGrenadeRules.ShouldRenewIceLease(
                IceLeaseUntil.TryGetValue(networkObjectId, out float until) ? until : float.NegativeInfinity, serverNow);

        private static bool OnAnyPatch(IReadOnlyList<CryoPatchRecord> patches, Vector3 pos)
        {
            for (int p = 0; p < patches.Count; p++)
            {
                CryoPatchRecord patch = patches[p];
                if (CryoGrenadeRules.IsInsideIcePatch(pos.x - patch.X, pos.y - patch.Y, pos.z - patch.Z))
                    return true;
            }
            return false;
        }

        private static void TickVisuals()
        {
            if (Visuals.Count == 0)
                return;

            float now = Time.time;
            for (int i = Visuals.Count - 1; i >= 0; i--)
            {
                LivePatchVisual v = Visuals[i];
                if (v.Root == null)
                {
                    Visuals.RemoveAt(i);
                    continue;
                }

                float rem = CryoGrenadeRules.Remaining(v.StartTime, v.Duration, now);
                if (rem <= 0f)
                {
                    DestroyVisualRecord(v);
                    Visuals.RemoveAt(i);
                    continue;
                }

                if (rem < CryoGrenadeRules.IcePatchFadeSeconds && v.PatchMaterialInstance != null)
                {
                    Color c = new Color(1f, 1f, 1f, Mathf.Clamp01(rem / CryoGrenadeRules.IcePatchFadeSeconds));
                    if (v.PatchMaterialInstance.HasProperty("_BaseColor"))
                        v.PatchMaterialInstance.SetColor("_BaseColor", c);
                    if (v.PatchMaterialInstance.HasProperty("_Color"))
                        v.PatchMaterialInstance.SetColor("_Color", c);
                }
            }
        }

        private static void SpawnPatchVisual(in CryoPatchRecord rec, float remaining, bool playBurst)
        {
            Vector3 pos = new Vector3(rec.X, rec.Y, rec.Z);
            Vector3 normal = new Vector3(rec.NormalX, rec.NormalY, rec.NormalZ);
            if (normal.sqrMagnitude < 0.01f)
                normal = Vector3.up;
            else
                normal.Normalize();

            var root = new GameObject("Y4NGZ_CryoIcePatch_" + rec.Id);
            root.transform.position = pos + normal * 0.025f;
            Quaternion align = Quaternion.FromToRotation(Vector3.up, normal);
            root.transform.rotation = align * Quaternion.Euler(0f, (rec.Seed & 0x7FFFFFFF) % 360, 0f);

            // Ground ice sheet quad
            GameObject quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
            quad.name = "IceSheet";
            UnityEngine.Object.DestroyImmediate(quad.GetComponent<Collider>());
            quad.transform.SetParent(root.transform, false);
            quad.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            float diameter = CryoGrenadeRules.IcePatchRadius * 2.0f;
            quad.transform.localScale = new Vector3(diameter, diameter, 1f);

            Material baseMat = CryoContentAssets.GetIcePatchMaterial();
            Material instMat = baseMat != null ? new Material(baseMat) { hideFlags = HideFlags.HideAndDontSave } : null;
            MeshRenderer mr = quad.GetComponent<MeshRenderer>();
            if (mr != null && instMat != null)
                mr.sharedMaterial = instMat;

            // Low drifting cold fog over the ice patch
            var mistGo = new GameObject("IcePatchMist");
            mistGo.transform.SetParent(root.transform, false);
            mistGo.transform.localPosition = Vector3.up * 0.15f;
            ParticleSystem ps = mistGo.AddComponent<ParticleSystem>();
            ParticleSystem.MainModule main = ps.main;
            main.loop = true;
            main.playOnAwake = true;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.startLifetime = new ParticleSystem.MinMaxCurve(1.1f, 1.8f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(0.06f, 0.20f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.45f, 0.90f);
            main.startColor = new ParticleSystem.MinMaxGradient(
                new Color(0.72f, 0.93f, 1.0f, 0.22f),
                new Color(0.86f, 0.97f, 1.0f, 0.14f));
            main.gravityModifier = -0.02f;
            main.maxParticles = 28;
            ParticleSystem.EmissionModule em = ps.emission;
            em.rateOverTime = 10f;
            ParticleSystem.ShapeModule shape = ps.shape;
            shape.shapeType = ParticleSystemShapeType.Circle;
            shape.radius = CryoGrenadeRules.IcePatchRadius * 0.85f;
            shape.rotation = new Vector3(90f, 0f, 0f);
            ParticleSystemRenderer pr = mistGo.GetComponent<ParticleSystemRenderer>();
            if (pr != null)
            {
                pr.renderMode = ParticleSystemRenderMode.Billboard;
                Material mMat = CryoContentAssets.GetMistMaterial();
                if (mMat != null)
                    pr.sharedMaterial = mMat;
            }

            Visuals.Add(new LivePatchVisual
            {
                Id = rec.Id,
                Position = pos,
                StartTime = Time.time,
                Duration = remaining,
                Root = root,
                PatchMaterialInstance = instMat,
                Mist = ps,
            });

            if (playBurst)
                CryoContentAssets.SpawnBurstCloud(pos + normal * 0.45f, CryoGrenadeRules.BlastRadius * 0.75f, "cryo_detonate", CryoGrenadeRules.SoundVolume);
        }

        private static void DestroyVisual(uint patchId, bool spawnMeltSteam)
        {
            for (int i = Visuals.Count - 1; i >= 0; i--)
            {
                if (Visuals[i].Id != patchId)
                    continue;
                Vector3 pos = Visuals[i].Position;
                DestroyVisualRecord(Visuals[i]);
                Visuals.RemoveAt(i);
                if (spawnMeltSteam)
                    CryoContentAssets.SpawnBurstCloud(pos + Vector3.up * 0.35f, 2.2f, "cryo_thaw_hiss", CryoGrenadeRules.ThawSoundVolume);
                return;
            }
        }

        private static void DestroyVisualRecord(LivePatchVisual v)
        {
            if (v.Root != null)
                UnityEngine.Object.Destroy(v.Root);
            if (v.PatchMaterialInstance != null)
                UnityEngine.Object.Destroy(v.PatchMaterialInstance);
        }

        private static void SnapToFloor(ref Vector3 point, ref Vector3 normal)
        {
            Vector3 lift = normal.sqrMagnitude > 0.0001f ? normal.normalized * SnapLift : Vector3.up * SnapLift;
            int mask = StartOfRound.Instance != null
                ? StartOfRound.Instance.collidersAndRoomMaskAndDefault
                : Physics.DefaultRaycastLayers;
            if (!Physics.Raycast(point + lift, Vector3.down, out RaycastHit hit,
                    CryoGrenadeRules.FloorSnapDistance + SnapLift, mask, QueryTriggerInteraction.Ignore))
                return;
            point = hit.point;
            normal = hit.normal;
        }

        private static bool IsFinite(Vector3 v) =>
            CryoGrenadeRules.IsFinite(v.x) && CryoGrenadeRules.IsFinite(v.y) && CryoGrenadeRules.IsFinite(v.z);
    }
}
