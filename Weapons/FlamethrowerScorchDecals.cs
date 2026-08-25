using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;
using BetterArmory.Effects;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Pooled scorch marks left where the flamethrower stream dwells, cloned at runtime from the
    /// vanilla RadMech blast mark. Nothing is bundled and nothing is networked: every client runs the
    /// same dwell test against the same replicated aim, so the marks land in the same places without
    /// spawning network objects.
    ///
    /// Two vanilla behaviours are deliberately NOT copied. RadMech throws away the raycast normal and
    /// spawns marks at a near-identity rotation, and when its pool fills it moves every one of its 64
    /// marks onto the newest hit. Here the mark is aligned to the surface and the pool recycles the
    /// oldest entry only.
    /// </summary>
    internal static class FlamethrowerScorchDecals
    {
        internal const int DefaultMaxMarks = 32;
        internal const float DefaultMinSpacing = 1.2f;

        private const float SearchRetrySeconds = 2f;
        private const float SurfaceOffset = 0.012f;
        private const float SameSurfaceNormalDot = 0.6f;
        private const int MinMarks = 4;
        private const int MaxMarks = 128;

        private static readonly Func<RadMechAI, bool> HasBlastMark = mech => mech.blastMarkPrefab != null;
        private static readonly int SupportDecalsId = Shader.PropertyToID("_SupportDecals");
        private const string DisableDecalsKeyword = "_DISABLE_DECALS";

        private static readonly List<Mark> Marks = new List<Mark>();
        private static readonly HashSet<int> ReceptiveMaterials = new HashSet<int>();

        private static GameObject _markPrefab;
        private static Vector3 _markSurfaceAxis = Vector3.up;
        private static bool _markIsProjector;
        private static float _nextSearchTime;
        private static bool _missingLogged;
        private static Transform _container;
        private static int _recycleIndex;

        /// <summary>
        /// Places one mark against a struck surface. Rejected silently when the pool already holds a
        /// mark covering this patch of wall or floor.
        /// </summary>
        internal static void Spawn(Vector3 point, Vector3 normal, Renderer surface)
        {
            if (Plugin.ScorchMarksEnabled != null && !Plugin.ScorchMarksEnabled.Value)
                return;
            if (normal.sqrMagnitude < 0.0001f)
                return;

            Transform container = ResolveContainer();
            if (container == null)
                return;

            ResolveAssets();
            if (_markPrefab == null)
                return;

            SyncPool(container);

            normal = normal.normalized;
            if (HasMarkNear(point, normal))
                return;

            Quaternion rotation = ResolveRotation(normal);
            Vector3 position = point + normal * SurfaceOffset;

            int cap = ResolveMaxMarks();
            if (Marks.Count >= cap)
            {
                RecycleOldest(position, rotation, normal, cap);
            }
            else
            {
                GameObject instance = UnityEngine.Object.Instantiate(_markPrefab, position, rotation, container);
                Marks.Add(new Mark { Instance = instance, Position = position, Normal = normal });
            }

            if (_markIsProjector)
                EnsureSurfaceReceivesDecals(surface);
        }

        /// <summary>Drops every tracked mark. The objects themselves belong to the map props container.</summary>
        internal static void Clear()
        {
            Marks.Clear();
            _recycleIndex = 0;
            _container = null;
        }

        private static void RecycleOldest(Vector3 position, Quaternion rotation, Vector3 normal, int cap)
        {
            // Round-robin over the live marks so the oldest is reused, rather than vanilla's loop that
            // drags the whole pool onto one spot.
            for (int attempt = 0; attempt < Marks.Count; attempt++)
            {
                _recycleIndex = (_recycleIndex + 1) % Marks.Count;
                Mark mark = Marks[_recycleIndex];
                if (mark.Instance == null)
                    continue;

                mark.Instance.transform.SetPositionAndRotation(position, rotation);
                mark.Position = position;
                mark.Normal = normal;
                Marks[_recycleIndex] = mark;
                return;
            }

            // Every tracked mark had already been destroyed under us.
            Marks.Clear();
            _recycleIndex = 0;
            if (cap > 0)
                Spawn(position, normal, null);
        }

        private static bool HasMarkNear(Vector3 point, Vector3 normal)
        {
            float spacing = Plugin.ScorchMarkSpacing != null
                ? Mathf.Max(0.05f, Plugin.ScorchMarkSpacing.Value)
                : DefaultMinSpacing;
            float spacingSqr = spacing * spacing;

            for (int i = 0; i < Marks.Count; i++)
            {
                Mark mark = Marks[i];
                if (mark.Instance == null)
                    continue;
                if ((mark.Position - point).sqrMagnitude > spacingSqr)
                    continue;
                // A floor mark must not block a mark on the wall right beside it.
                if (Vector3.Dot(mark.Normal, normal) >= SameSurfaceNormalDot)
                    return true;
            }

            return false;
        }

        private static Quaternion ResolveRotation(Vector3 normal)
        {
            float spin = UnityEngine.Random.Range(0f, 360f);
            if (_markIsProjector)
            {
                // An HDRP projector shoots along its own forward axis, so it has to look into the wall.
                return Quaternion.LookRotation(-normal) * Quaternion.Euler(0f, 0f, spin);
            }

            return Quaternion.FromToRotation(_markSurfaceAxis, normal) * Quaternion.AngleAxis(spin, normal);
        }

        private static int ResolveMaxMarks()
        {
            int configured = Plugin.ScorchMarkPoolSize != null
                ? Plugin.ScorchMarkPoolSize.Value
                : DefaultMaxMarks;
            return Mathf.Clamp(configured, MinMarks, MaxMarks);
        }

        /// <summary>
        /// The map props container is rebuilt each round and destroyed with it, which takes the marks
        /// with it. Noticing a new container is all the round-end and rejoin cleanup this needs.
        /// </summary>
        private static Transform ResolveContainer()
        {
            RoundManager round = RoundManager.Instance;
            GameObject props = round != null ? round.mapPropsContainer : null;
            return props != null ? props.transform : null;
        }

        private static void SyncPool(Transform container)
        {
            if (_container != container)
            {
                Marks.Clear();
                _recycleIndex = 0;
                _container = container;
                return;
            }

            for (int i = Marks.Count - 1; i >= 0; i--)
            {
                if (Marks[i].Instance == null)
                    Marks.RemoveAt(i);
            }

            if (_recycleIndex >= Marks.Count)
                _recycleIndex = 0;
        }

        private static void ResolveAssets()
        {
            if (_markPrefab != null)
                return;
            if (Time.unscaledTime < _nextSearchTime)
                return;
            _nextSearchTime = Time.unscaledTime + SearchRetrySeconds;

            RadMechAI mech = VanillaEnemyPrefabs.Find(HasBlastMark);
            if (mech == null)
            {
                if (!_missingLogged)
                {
                    _missingLogged = true;
                    Plugin.Log?.LogWarning(
                        "[Scorch] no RadMech prefab is loaded yet; scorch marks stay off and the search retries.");
                }
                return;
            }

            _markPrefab = mech.blastMarkPrefab;
            _markIsProjector = _markPrefab.GetComponentInChildren<DecalProjector>(true) != null;
            _markSurfaceAxis = ResolveSurfaceAxis(_markPrefab);

            // Logged once on purpose: it is the only way to tell from a play session which alignment
            // path the shipped BlastMark actually took.
            Plugin.Log?.LogInfo(
                "[Scorch] resolved the vanilla BlastMark (projector=" + _markIsProjector +
                ", surfaceAxis=" + _markSurfaceAxis + ").");
        }

        /// <summary>
        /// Which local axis of the mark should end up pointing out of the struck surface. A decal mesh
        /// is flat, so the thinnest axis of its bounds is the one facing the viewer.
        /// </summary>
        private static Vector3 ResolveSurfaceAxis(GameObject prefab)
        {
            MeshFilter filter = prefab.GetComponentInChildren<MeshFilter>(true);
            Mesh mesh = filter != null ? filter.sharedMesh : null;
            if (mesh == null)
                return Vector3.up;

            Vector3 size = mesh.bounds.size;
            Vector3 local;
            if (size.y <= size.x && size.y <= size.z)
                local = Vector3.up;
            else if (size.z <= size.x && size.z <= size.y)
                local = Vector3.forward;
            else
                local = Vector3.right;

            // Expressed in the prefab root's space, since that is what the spawn rotation drives.
            Vector3 inRoot = prefab.transform.InverseTransformDirection(filter.transform.TransformDirection(local));
            return inRoot.sqrMagnitude > 0.0001f ? inRoot.normalized : Vector3.up;
        }

        /// <summary>
        /// Interior surfaces ship with HDRP decal reception off, which is what made Y4NGZCompany's
        /// blood decals invisible indoors. Only reached when the mark is a projector - a plain decal
        /// mesh does not care what the wall material says.
        /// </summary>
        private static void EnsureSurfaceReceivesDecals(Renderer surface)
        {
            if (surface == null)
                return;
            if (Plugin.ScorchMarkForceReceiveDecals != null && !Plugin.ScorchMarkForceReceiveDecals.Value)
                return;

            Material[] materials = surface.sharedMaterials;
            if (materials == null)
                return;

            for (int i = 0; i < materials.Length; i++)
            {
                Material material = materials[i];
                // Materials are shared assets, so marking one covers every surface using it.
                if (material == null || !ReceptiveMaterials.Add(material.GetInstanceID()))
                    continue;

                if (material.HasProperty(SupportDecalsId))
                    material.SetFloat(SupportDecalsId, 1f);
                material.DisableKeyword(DisableDecalsKeyword);

                // HDRP builds its decal pass from the 2225..2500 opaque-decal queue range.
                if (material.renderQueue >= 2000 && material.renderQueue < 2225)
                    material.renderQueue = 2225;
                else if (material.renderQueue >= 2450 && material.renderQueue < 2475)
                    material.renderQueue = 2475;
            }
        }

        private struct Mark
        {
            internal GameObject Instance;
            internal Vector3 Position;
            internal Vector3 Normal;
        }
    }
}
