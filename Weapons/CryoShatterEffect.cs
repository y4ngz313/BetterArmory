using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using Y4NGZUpgrades.Weapons.Control;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Universal procedural ice-shatter effect for any vanilla or modded <see cref="EnemyAI"/> killed
    /// while frozen by a Cryo Grenade. Hides the corpse renderers and colliders, samples the creature's
    /// live skinned/bounds silhouette, bursts 16–22 faceted ice shards on Layer 12 (<c>PhysicsObject</c>,
    /// collision-matrix audited via #1301 so shards never trip player, enemy, turret, or jetpack queries),
    /// and shrinks them away after 5–7 s.
    /// </summary>
    internal static class CryoShatterEffect
    {
        // Collision-matrix audited safe debris layer (#1301 BloodVFX):
        // Layer 12 (PhysicsObject) collides with world/props, includes floors/terrain/railings/decals
        // (24, 25, 28, 29), and excludes Player/Enemies/PlayerRagdoll/Triggers (9, 19, 20, 30).
        private const int DebrisLayer = 12;
        private const int DebrisIncludeMask = (1 << 24) | (1 << 25) | (1 << 28) | (1 << 29);
        private const int DebrisExcludeMask = (1 << 9) | (1 << 19) | (1 << 20) | (1 << 30);

        private const int MinShards = 16;
        private const int MaxShards = 22;

        private static readonly HashSet<ulong> ShatteredIds = new HashSet<ulong>();
        private static readonly List<GameObject> LiveShards = new List<GameObject>();

        internal static bool IsShattered(ulong enemyNetworkObjectId) =>
            enemyNetworkObjectId != 0UL && ShatteredIds.Contains(enemyNetworkObjectId);

        /// <summary>Host only. Shatters a frozen enemy upon death and replicates to all peers.</summary>
        internal static void HostTriggerShatter(EnemyAI enemy)
        {
            if (enemy == null || !enemy.IsSpawned)
                return;
            NetworkManager manager = NetworkManager.Singleton;
            if (manager != null && !manager.IsServer)
                return;

            ulong id = enemy.NetworkObjectId;
            if (id == 0UL || !ShatteredIds.Add(id))
                return;

            Bounds bounds = MeasureEnemyBounds(enemy);
            uint seed = unchecked((uint)((id * 2654435761UL) ^ (ulong)(Time.frameCount * 40503 + 17)));
            if (seed == 0u) seed = 1u;

            var record = new CryoShatterRecord
            {
                EnemyNetworkObjectId = id,
                Seed = seed,
                CenterX = bounds.center.x,
                CenterY = bounds.center.y,
                CenterZ = bounds.center.z,
                ExtentsX = Mathf.Clamp(bounds.extents.x, 0.25f, 3.5f),
                ExtentsY = Mathf.Clamp(bounds.extents.y, 0.25f, 3.5f),
                ExtentsZ = Mathf.Clamp(bounds.extents.z, 0.25f, 3.5f),
            };

            // Clear the freeze first so its frost and mist come off with the corpse on every peer.
            Plugin.Log?.LogInfo($"[Cryo] Shattering frozen enemy '{enemy.GetType().Name}' (netId={id}) at ({bounds.center.x:F1},{bounds.center.y:F1},{bounds.center.z:F1}).");
            EnemyControlEffects.HostClear(enemy, ControlEffectKind.CryoFreeze);
            ApplyLocal(enemy, in record);
            CryoNet.PublishShatter(in record);
        }

        /// <summary>Client only. Applies a replicated shatter broadcast from the host.</summary>
        internal static void ApplyReplicated(in CryoShatterRecord record)
        {
            if (record.EnemyNetworkObjectId == 0UL || !ShatteredIds.Add(record.EnemyNetworkObjectId))
                return;

            EnemyAI enemy = ExtinguisherSlow.ResolveEnemy(NetworkManager.Singleton, record.EnemyNetworkObjectId);
            if (enemy != null)
                EnemyControlEffects.PeerClear(record.EnemyNetworkObjectId, ControlEffectKind.CryoFreeze);

            ApplyLocal(enemy, in record);
        }

        internal static void ResetAll()
        {
            for (int i = LiveShards.Count - 1; i >= 0; i--)
            {
                if (LiveShards[i] != null)
                    UnityEngine.Object.Destroy(LiveShards[i]);
            }
            LiveShards.Clear();
            ShatteredIds.Clear();
        }

        private static void ApplyLocal(EnemyAI enemy, in CryoShatterRecord record)
        {
            Vector3 center = new Vector3(record.CenterX, record.CenterY, record.CenterZ);
            Vector3 extents = new Vector3(record.ExtentsX, record.ExtentsY, record.ExtentsZ);

            // Sample real vertex positions off the corpse before hiding it so shards burst from its shape.
            List<Vector3> samplePoints = SampleSilhouettePoints(enemy, center, extents, record.Seed, out int shardCount);

            if (enemy != null)
                HideCorpse(enemy);

            SpawnShards(center, extents, samplePoints, shardCount, record.Seed);
            float cloudRadius = Mathf.Clamp(extents.magnitude * 1.4f, 1.4f, 4.5f);
            CryoContentAssets.SpawnBurstCloud(center, cloudRadius, "cryo_shatter", CryoGrenadeRules.SoundVolume);
        }

        private static void HideCorpse(EnemyAI enemy)
        {
            try
            {
                // Ensure any attached CryoFrozenVisual or FireCharredEnemyVisual is removed cleanly.
                CryoFrozenVisual frozen = enemy.GetComponent<CryoFrozenVisual>();
                if (frozen != null)
                    UnityEngine.Object.Destroy(frozen);

                Renderer[] renderers = enemy.GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < renderers.Length; i++)
                {
                    Renderer r = renderers[i];
                    if (r == null)
                        continue;
                    r.enabled = false;
                    r.forceRenderingOff = true;
                }

                Collider[] colliders = enemy.GetComponentsInChildren<Collider>(true);
                for (int i = 0; i < colliders.Length; i++)
                {
                    if (colliders[i] != null)
                        colliders[i].enabled = false;
                }
            }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.CryoShatter.hide", 20))
                    Plugin.Log?.LogWarning("[Cryo] corpse hide failed: " + e.Message);
            }
        }

        private static List<Vector3> SampleSilhouettePoints(
            EnemyAI enemy, Vector3 center, Vector3 extents, uint seed, out int count)
        {
            uint rng = seed;
            float sizeNorm = Mathf.Clamp01((extents.magnitude - 0.5f) / 2.2f);
            count = Mathf.RoundToInt(Mathf.Lerp(MinShards, MaxShards, sizeNorm));
            var points = new List<Vector3>(count);

            // Prefer real baked skinned-mesh vertices so every vanilla and modded species bursts along its pose.
            if (enemy != null)
            {
                SkinnedMeshRenderer best = null;
                int bestVerts = 0;
                SkinnedMeshRenderer[] skinned = enemy.GetComponentsInChildren<SkinnedMeshRenderer>(true);
                for (int i = 0; i < skinned.Length; i++)
                {
                    SkinnedMeshRenderer smr = skinned[i];
                    if (smr == null || smr.sharedMesh == null || smr.name.StartsWith("Y4NGZ_", StringComparison.Ordinal))
                        continue;
                    int vc = smr.sharedMesh.vertexCount;
                    if (vc > bestVerts)
                    {
                        bestVerts = vc;
                        best = smr;
                    }
                }

                if (best != null && bestVerts >= count)
                {
                    Mesh baked = new Mesh();
                    try
                    {
                        best.BakeMesh(baked);
                        Vector3[] verts = baked.vertices;
                        if (verts != null && verts.Length >= count)
                        {
                            Matrix4x4 l2w = best.transform.localToWorldMatrix;
                            for (int i = 0; i < count; i++)
                            {
                                rng = NextRng(rng);
                                int idx = (int)(rng % (uint)verts.Length);
                                points.Add(l2w.MultiplyPoint3x4(verts[idx]));
                            }
                            return points;
                        }
                    }
                    catch
                    {
                        points.Clear();
                    }
                    finally
                    {
                        UnityEngine.Object.DestroyImmediate(baked);
                    }
                }
            }

            // Fallback: deterministic ellipsoid distribution within the measured bounds.
            for (int i = 0; i < count; i++)
            {
                float rx = NextFloat(ref rng) * 2f - 1f;
                float ry = NextFloat(ref rng) * 2f - 1f;
                float rz = NextFloat(ref rng) * 2f - 1f;
                points.Add(center + new Vector3(rx * extents.x * 0.78f, ry * extents.y * 0.85f, rz * extents.z * 0.78f));
            }
            return points;
        }

        private static void SpawnShards(
            Vector3 center, Vector3 extents, List<Vector3> points, int count, uint seed)
        {
            Mesh shardMesh = CryoContentAssets.GetShardMesh();
            Material iceMat = CryoContentAssets.GetIceCrystalMaterial();
            if (shardMesh == null)
                return;

            float baseScale = Mathf.Clamp(extents.magnitude * 0.48f, 0.42f, 1.55f);
            uint rng = seed ^ 0x517CC1B7u;

            PruneDeadShards();

            for (int i = 0; i < count && i < points.Count; i++)
            {
                Vector3 pos = points[i];
                var go = new GameObject("Y4NGZ_CryoIceShard");
                go.layer = DebrisLayer; // Layer 12 PhysicsObject — never tagged as gameplay prop/ragdoll
                go.transform.position = pos;
                go.transform.rotation = Quaternion.Euler(
                    NextFloat(ref rng) * 360f,
                    NextFloat(ref rng) * 360f,
                    NextFloat(ref rng) * 360f);

                float sx = baseScale * (0.65f + NextFloat(ref rng) * 0.85f);
                float sy = baseScale * (0.75f + NextFloat(ref rng) * 1.15f);
                float sz = baseScale * (0.55f + NextFloat(ref rng) * 0.85f);
                go.transform.localScale = new Vector3(sx, sy, sz);

                MeshFilter mf = go.AddComponent<MeshFilter>();
                mf.sharedMesh = shardMesh;
                MeshRenderer mr = go.AddComponent<MeshRenderer>();
                if (iceMat != null)
                    mr.sharedMaterial = iceMat;

                BoxCollider col = go.AddComponent<BoxCollider>();
                col.size = new Vector3(0.24f, 0.34f, 0.24f);
                col.includeLayers = DebrisIncludeMask;
                col.excludeLayers = DebrisExcludeMask;
                col.layerOverridePriority = 1;

                Rigidbody rb = go.AddComponent<Rigidbody>();
                rb.mass = 0.35f;
                rb.drag = 0.25f;
                rb.angularDrag = 0.55f;
                rb.interpolation = RigidbodyInterpolation.Interpolate;

                Vector3 outDir = pos - center;
                if (outDir.sqrMagnitude < 0.001f)
                    outDir = new Vector3(NextFloat(ref rng) - 0.5f, 0.4f, NextFloat(ref rng) - 0.5f);
                outDir.Normalize();
                float impulse = 2.8f + NextFloat(ref rng) * 3.8f;
                rb.velocity = outDir * impulse + Vector3.up * (1.8f + NextFloat(ref rng) * 2.4f);
                rb.angularVelocity = new Vector3(
                    (NextFloat(ref rng) - 0.5f) * 18f,
                    (NextFloat(ref rng) - 0.5f) * 18f,
                    (NextFloat(ref rng) - 0.5f) * 18f);

                float life = 5.0f + NextFloat(ref rng) * 2.0f;
                go.AddComponent<CryoShardLifetime>().Initialize(life);
                LiveShards.Add(go);
            }
        }

        private static Bounds MeasureEnemyBounds(EnemyAI enemy)
        {
            Bounds b = new Bounds(enemy.transform.position + Vector3.up * 0.9f, new Vector3(0.8f, 1.5f, 0.8f));
            bool any = false;
            Renderer[] renderers = enemy.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                if (r == null || r is ParticleSystemRenderer || r is TrailRenderer || r is LineRenderer)
                    continue;
                if (r.name.StartsWith("Y4NGZ_", StringComparison.Ordinal))
                    continue;
                if (!any) { b = r.bounds; any = true; }
                else b.Encapsulate(r.bounds);
            }
            return b;
        }

        private static void PruneDeadShards()
        {
            for (int i = LiveShards.Count - 1; i >= 0; i--)
                if (LiveShards[i] == null)
                    LiveShards.RemoveAt(i);
        }

        private static uint NextRng(uint s) => s * 1664525u + 1013904223u;

        private static float NextFloat(ref uint s)
        {
            s = NextRng(s);
            return (s & 0x00FFFFFFu) / 16777216f;
        }

        private sealed class CryoShardLifetime : MonoBehaviour
        {
            private const float ShrinkSeconds = 0.7f;
            private float _shrinkAt;
            private float _destroyAt;
            private Vector3 _initialScale;

            internal void Initialize(float lifetimeSeconds)
            {
                _initialScale = transform.localScale;
                _shrinkAt = Time.time + Mathf.Max(0.5f, lifetimeSeconds - ShrinkSeconds);
                _destroyAt = Time.time + lifetimeSeconds;
            }

            private void Update()
            {
                float now = Time.time;
                if (now >= _destroyAt)
                {
                    Destroy(gameObject);
                    return;
                }
                if (now >= _shrinkAt)
                {
                    float t = Mathf.Clamp01((_destroyAt - now) / ShrinkSeconds);
                    transform.localScale = _initialScale * t;
                }
            }
        }
    }
}
