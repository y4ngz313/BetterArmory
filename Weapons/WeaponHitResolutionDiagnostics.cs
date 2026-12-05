using System.Collections.Generic;
using System.Globalization;
using System.Text;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Per-pellet enemy hit-resolution log for <c>[Weapon Debug] Hit Resolution</c> (#660, BetterArmory#7).
    ///
    /// <b>Why this exists.</b> The Thumper (<c>CrawlerAI</c>) is hard to hit at close range with the
    /// native hitscan weapons, and the cause is not knowable from the outside: the sweep can return
    /// nothing, return a collider with no <c>EnemyAICollisionDetect</c>, start inside a collider
    /// (distance 0, which the pass-1 loop accepts only when the collider is also in the forward tube),
    /// be blocked by world geometry or reach only a hitbox that cannot take damage. This reports every
    /// one of those, per pellet, so a reproduction carries its own answer.
    ///
    /// <b>Read-only.</b> Nothing here feeds back into which collider the ballistics chooses, which enemy
    /// is damaged or what is returned. It owns its own physics buffers and never touches the ballistics
    /// <c>EnemyHits</c> array. Every caller tests <see cref="Enabled"/> first, so a disabled build does no
    /// work and allocates nothing. Output is Message level, not Info: a profile whose disk log keeps
    /// only Fatal, Error, Warning and Message writes no Info line to any file.
    /// </summary>
    internal static class WeaponHitResolutionDiagnostics
    {
        internal const string LogPrefix = "[Y4NGZHitRes]";

        /// <summary>Config-gated (<c>[Weapon Debug] Hit Resolution</c>), default off. Callers MUST test it
        /// before composing anything.</summary>
        internal static bool Enabled;

        private static readonly StringBuilder Builder = new StringBuilder(1024);
        private static readonly Collider[] OverlapBuffer = new Collider[32];
        private static readonly List<Collider> ColliderScratch = new List<Collider>(32);
        private static readonly HashSet<int> InventoriedEnemies = new HashSet<int>();
        private static readonly List<EnemyAI> PendingInventories = new List<EnemyAI>(4);

        // Identity of the pellet segment being resolved, set by Segment and stamped on every line that
        // follows it, so candidate lines can be matched to their pellet without widening the
        // ballistics signatures.
        private static string _weaponId = "?";
        private static uint _seed;
        private static int _pellet;
        private static int _segment;

        /// <summary>
        /// Line 3a: one line per pellet per segment, after the world raycast and before the enemy cast.
        /// </summary>
        internal static void Segment(
            string weaponId,
            uint seed,
            int pellet,
            int segment,
            bool applyEnemyDamage,
            PlayerControllerB firedBy,
            Vector3 origin,
            Vector3 direction,
            bool rayHit,
            bool hitWorld,
            RaycastHit hit,
            float segmentEnd,
            float reach)
        {
            _weaponId = weaponId ?? "?";
            _seed = seed;
            _pellet = pellet;
            _segment = segment;

            Begin("SEG");
            Builder.Append(" server=").Append(applyEnemyDamage);
            Builder.Append(" firedBy=");
            if (firedBy != null)
            {
                PlayerControllerB local = GameNetworkManager.Instance != null
                    ? GameNetworkManager.Instance.localPlayerController
                    : null;
                Builder.Append(firedBy.playerUsername).Append('#').Append(firedBy.actualClientId)
                       .Append(" local=").Append(firedBy == local);
            }
            else
            {
                Builder.Append("<null> local=False");
            }

            Builder.Append(" origin=").Append(origin.ToString("F3"));
            Builder.Append(" dir=").Append(direction.ToString("F3"));
            Builder.Append(" world=").Append(!rayHit ? "none" : hitWorld ? "hit" : "passthrough");

            Collider worldCollider = rayHit ? hit.collider : null;
            Builder.Append(" worldCollider=");
            if (worldCollider != null)
            {
                AppendPath(worldCollider.transform);
                Builder.Append(" layer=").Append(worldCollider.gameObject.layer)
                       .Append(" worldDist=").Append(F3(hit.distance));
            }
            else
            {
                Builder.Append("- layer=- worldDist=-");
            }

            Builder.Append(" worldEnemy=");
            EnemyAI worldEnemy = worldCollider != null ? worldCollider.GetComponentInParent<EnemyAI>(true) : null;
            AppendEnemy(worldEnemy);
            RegisterOwner(worldEnemy);

            Builder.Append(" segEnd=").Append(F3(segmentEnd));
            Builder.Append(" reach=").Append(F3(reach));
            End();
        }

        /// <summary>Line 3b header: where the sweep actually started and what it returned.</summary>
        internal static void CastHeader(Vector3 castStart, Vector3 direction, float radius, float castLength, int count, int bufferLength)
        {
            Begin("CAST");
            Builder.Append(" start=").Append(castStart.ToString("F3"));
            Builder.Append(" dir=").Append(direction.ToString("F3"));
            Builder.Append(" radius=").Append(F3(radius));
            Builder.Append(" length=").Append(F3(castLength));
            Builder.Append(" count=").Append(count).Append('/').Append(bufferLength);
            if (count == bufferLength)
                Builder.Append(" TRUNCATED");
            End();
        }

        /// <summary>
        /// Line 3b: one candidate, logged at the exact point the pass-1 loop rejected or kept it.
        /// <paramref name="verdict"/> is supplied by that control flow, never re-derived here:
        /// <c>skip:noTransform</c>, <c>skip:noDetect</c>, <c>skip:holder</c>,
        /// <c>skip:startInsideUnsupported</c>, <c>skip:startInsideBehind</c>, <c>skip:blocked</c> or
        /// <c>valid</c>. <paramref name="startInside"/> is the loop's own answer for a distance-0 hit:
        /// <c>no</c>, <c>front</c> or <c>behind</c>, <c>front(saturated)</c> / <c>behind(saturated)</c>
        /// when the tube overlap filled its buffer and the near-sphere fallback decided, or
        /// <c>unsupported</c> for a collider with no exact closest point; null when the loop
        /// rejected the hit before asking. <paramref name="point"/> is where it would strike the
        /// candidate, null for the sweep's point; <paramref name="cosmetic"/> is its damage class, set
        /// only on a <c>valid</c> line.
        /// The detect (parent/child), hittable kind and blocker lookups are diagnostic extras that the
        /// real loop does not perform.
        /// </summary>
        internal static void Candidate(
            int index,
            RaycastHit hit,
            Vector3 origin,
            int worldMask,
            string verdict,
            string startInside = null,
            Vector3? point = null,
            EnemyHitCosmeticReason? cosmetic = null)
        {
            Transform t = hit.transform;
            Collider collider = hit.collider;
            Vector3 struck = point ?? hit.point;

            Begin("CAND");
            Builder.Append(" i=").Append(index);
            Builder.Append(" path=");
            if (t != null)
                AppendPath(t);
            else
                Builder.Append("<noTransform>");

            if (collider != null)
            {
                if (collider.transform != t)
                {
                    // RaycastHit.transform is the Rigidbody's when the collider has one; the loop keys
                    // every lookup on it, so a mismatch is worth seeing.
                    Builder.Append(" colliderAt=");
                    AppendPath(collider.transform);
                }

                Builder.Append(' ');
                AppendDescribe(collider);
            }
            else
            {
                Builder.Append(" collider=<null>");
            }

            bool sweptInside = hit.distance == 0f;
            Builder.Append(" dist=").Append(F3(hit.distance));
            Builder.Append(" startInside=").Append(startInside ?? (sweptInside ? "untested" : "no"));
            Builder.Append(" point=").Append(struck.ToString("F3"));
            Builder.Append(" originDist=").Append(F3(Vector3.Distance(origin, struck)));

            if (t != null)
            {
                AppendDetect(t);
                Builder.Append(" ihittable=").Append(HittableKind(t));
            }

            Builder.Append(" blocked=");
            if (t == null)
            {
                Builder.Append("n/a");
            }
            else if (sweptInside && point == null)
            {
                // The loop never resolved a point for this one, and the hit point of an overlapping
                // sweep is the world origin, so a linecast to it would be meaningless.
                Builder.Append("n/a(startInside)");
            }
            else if (Physics.Linecast(origin, struck, out RaycastHit blocker, worldMask, QueryTriggerInteraction.Ignore))
            {
                AppendPath(blocker.collider.transform);
                Builder.Append(" layer=").Append(blocker.collider.gameObject.layer);
            }
            else
            {
                Builder.Append("none");
            }

            if (sweptInside && collider != null)
            {
                Builder.Append(" closest=");
                if (TryClosestPoint(collider, origin, out Vector3 closest))
                {
                    Builder.Append(closest.ToString("F3"))
                           .Append(" closestDist=").Append(F3(Vector3.Distance(origin, closest)));
                }
                else
                {
                    Builder.Append("n/a");
                }
            }

            if (cosmetic.HasValue)
            {
                EnemyHitCosmeticReason reason = cosmetic.Value;
                Builder.Append(" damageable=").Append(reason == EnemyHitCosmeticReason.None);
                Builder.Append(" cosmetic=").Append(CosmeticName(reason));
            }

            Builder.Append(" verdict=").Append(verdict);
            RegisterOwner(collider != null ? collider.GetComponentInParent<EnemyAI>(true) : null);
            End();
        }

        private static string CosmeticName(EnemyHitCosmeticReason reason)
        {
            switch (reason)
            {
                case EnemyHitCosmeticReason.None: return "-";
                case EnemyHitCosmeticReason.NoHittable: return "noHittable";
                case EnemyHitCosmeticReason.GroundedOnly: return "groundedOnly";
                case EnemyHitCosmeticReason.NoMainScript: return "noMainScript";
                default: return "?";
            }
        }

        /// <summary>
        /// Line 3c: what the camera is already standing in. Run at the cast start and at the muzzle
        /// origin with the sweep's radius and mask, into this class's own buffer, so a camera inside an
        /// enemy collider shows even when the sweep reports nothing.
        /// </summary>
        internal static void Overlaps(Vector3 castStart, Vector3 origin, float radius, int enemyMask)
        {
            LogOverlap("castStart", castStart, radius, enemyMask);
            LogOverlap("origin", origin, radius, enemyMask);
        }

        private static void LogOverlap(string label, Vector3 at, float radius, int enemyMask)
        {
            int count = Physics.OverlapSphereNonAlloc(
                at, radius, OverlapBuffer, enemyMask, QueryTriggerInteraction.Collide);

            Begin("OVERLAP");
            Builder.Append(" at=").Append(label).Append(' ').Append(at.ToString("F3"));
            Builder.Append(" count=").Append(count).Append('/').Append(OverlapBuffer.Length);
            if (count == OverlapBuffer.Length)
                Builder.Append(" TRUNCATED");

            for (int i = 0; i < count; i++)
            {
                Collider c = OverlapBuffer[i];
                Builder.Append(" | ");
                if (c == null)
                {
                    Builder.Append("<null>");
                    continue;
                }

                AppendPath(c.transform);
                Builder.Append(' ');
                AppendDescribe(c);
                RegisterOwner(c.GetComponentInParent<EnemyAI>(true));
                OverlapBuffer[i] = null;
            }

            End();
        }

        /// <summary>Line 3d: the pellet's outcome. <paramref name="chosenIndex"/> -1 is "none";
        /// <c>rank</c> says whether the pellet stopped in a damageable or a cosmetic-only candidate.</summary>
        internal static void Result(
            int chosenIndex,
            RaycastHit chosen,
            bool damageable,
            float distanceFromOrigin,
            float totalDistance,
            int force,
            string outcome)
        {
            Begin("RESULT");
            if (chosenIndex < 0)
            {
                Builder.Append(" chosen=none rank=none");
                End();
                return;
            }

            Builder.Append(" chosen=").Append(chosenIndex);
            Builder.Append(" rank=").Append(damageable ? "damageable" : "cosmetic");
            Builder.Append(" path=");
            AppendPath(chosen.transform);
            Builder.Append(" dist=").Append(F3(distanceFromOrigin));
            Builder.Append(" totalDist=").Append(F3(totalDistance));
            Builder.Append(" ihittable=").Append(HittableKind(chosen.transform) != "none");
            Builder.Append(" force=").Append(force);
            Builder.Append(" hit=").Append(outcome);
            End();
        }

        internal static bool HasHittable(Transform t)
        {
            return t != null && t.TryGetComponent(out IHittable _);
        }

        /// <summary>
        /// Line 3e: the inventory block for every enemy met since the last flush, once per enemy
        /// instance per session.
        /// </summary>
        internal static void FlushInventories()
        {
            for (int i = 0; i < PendingInventories.Count; i++)
            {
                EnemyAI enemy = PendingInventories[i];
                if (enemy == null || !InventoriedEnemies.Add(enemy.GetInstanceID()))
                    continue;

                LogInventory(enemy);
            }

            PendingInventories.Clear();
        }

        private static void LogInventory(EnemyAI enemy)
        {
            Transform root = enemy.transform;
            Begin("ENEMY");
            Builder.Append(' ');
            AppendEnemy(enemy);
            Builder.Append(" name='").Append(enemy.gameObject.name).Append('\'');
            Builder.Append(" pos=").Append(root.position.ToString("F2"));
            Builder.Append(" yaw=").Append(root.eulerAngles.y.ToString("F1", CultureInfo.InvariantCulture));
            Builder.Append(" dead=").Append(enemy.isEnemyDead);
            Builder.Append(" hp=").Append(enemy.enemyHP);
            End();

            enemy.GetComponentsInChildren(true, ColliderScratch);
            for (int i = 0; i < ColliderScratch.Count; i++)
            {
                Collider c = ColliderScratch[i];
                Begin("ENEMYCOL");
                Builder.Append(' ');
                AppendEnemy(enemy);
                Builder.Append(" i=").Append(i);
                Builder.Append(" path=");
                AppendPath(c.transform);
                Builder.Append(' ');
                AppendDescribe(c);
                Bounds b = c.bounds;
                Builder.Append(" center=").Append(b.center.ToString("F2"));
                Builder.Append(" extents=").Append(b.extents.ToString("F2"));

                EnemyAICollisionDetect detect = c.transform.GetComponent<EnemyAICollisionDetect>();
                if (detect != null)
                {
                    Builder.Append(" detect=self");
                    AppendDetectFlags(detect);
                }
                else
                {
                    Builder.Append(" detect=none");
                }

                Builder.Append(" ihittable=").Append(HasHittable(c.transform));
                End();
            }

            ColliderScratch.Clear();
        }

        /// <summary>
        /// Names from the owning <c>EnemyAI</c> root (or the scene root when there is none) down to
        /// <paramref name="t"/>, joined by '/'. Appends to the shared builder: no per-call string.
        /// </summary>
        internal static void AppendPath(Transform t)
        {
            if (t == null)
            {
                Builder.Append("<null>");
                return;
            }

            EnemyAI owner = t.GetComponentInParent<EnemyAI>(true);
            AppendPathFrom(t, owner != null ? owner.transform : null);
        }

        private static void AppendPathFrom(Transform t, Transform stop)
        {
            if (t != stop && t.parent != null)
            {
                AppendPathFrom(t.parent, stop);
                Builder.Append('/');
            }

            Builder.Append(t.name);
        }

        /// <summary>Collider type, isTrigger, layer, enabled.</summary>
        internal static void AppendDescribe(Collider c)
        {
            if (c == null)
            {
                Builder.Append("collider=<null>");
                return;
            }

            Builder.Append(c.GetType().Name)
                   .Append("(trigger=").Append(c.isTrigger)
                   .Append(" layer=").Append(c.gameObject.layer)
                   .Append(" enabled=").Append(c.enabled).Append(')');
        }

        private static void AppendDetect(Transform t)
        {
            EnemyAICollisionDetect detect = t.GetComponent<EnemyAICollisionDetect>();
            string kind = "self";
            if (detect == null)
            {
                detect = t.parent != null ? t.parent.GetComponentInParent<EnemyAICollisionDetect>(true) : null;
                kind = "parent";
            }

            if (detect == null)
            {
                detect = t.GetComponentInChildren<EnemyAICollisionDetect>(true);
                kind = "child";
            }

            if (detect == null)
            {
                Builder.Append(" detect=none");
                return;
            }

            Builder.Append(" detect=").Append(kind);
            AppendDetectFlags(detect);
        }

        private static void AppendDetectFlags(EnemyAICollisionDetect detect)
        {
            Builder.Append(" mainScript=");
            AppendEnemy(detect.mainScript);
            Builder.Append(" dead=").Append(detect.mainScript != null && detect.mainScript.isEnemyDead);
            Builder.Append(" onlyGrounded=").Append(detect.onlyCollideWhenGrounded);
            Builder.Append(" alwaysAllow=").Append(detect.alwaysAllowHitting);
            Builder.Append(" canCollideEnemies=").Append(detect.canCollideWithEnemies);
        }

        private static string HittableKind(Transform t)
        {
            if (t == null)
                return "none";
            if (t.TryGetComponent(out IHittable _))
                return "self";
            if (t.parent != null && t.parent.GetComponentInParent<IHittable>(true) != null)
                return "parent";
            return "none";
        }

        private static bool TryClosestPoint(Collider c, Vector3 point, out Vector3 closest)
        {
            closest = default;
            if (!c.enabled || !c.gameObject.activeInHierarchy)
                return false;

            // ClosestPoint logs an error on collider types it does not support, so gate by type.
            bool supported = c is BoxCollider || c is SphereCollider || c is CapsuleCollider
                || (c is MeshCollider mesh && mesh.convex);
            if (!supported)
                return false;

            closest = c.ClosestPoint(point);
            return true;
        }

        private static void AppendEnemy(EnemyAI enemy)
        {
            if (enemy == null)
            {
                Builder.Append('-');
                return;
            }

            Builder.Append(enemy.GetType().Name).Append('#').Append(enemy.NetworkObjectId);
        }

        private static void RegisterOwner(EnemyAI enemy)
        {
            if (enemy == null || InventoriedEnemies.Contains(enemy.GetInstanceID()) || PendingInventories.Contains(enemy))
                return;

            PendingInventories.Add(enemy);
        }

        private static void Begin(string kind)
        {
            Builder.Length = 0;
            Builder.Append(LogPrefix).Append(' ').Append(kind)
                   .Append(" id=").Append(_weaponId)
                   .Append(" seed=").Append(_seed)
                   .Append(" p=").Append(_pellet)
                   .Append(" n=").Append(_segment);
        }

        private static void End()
        {
            Plugin.Log?.LogMessage(Builder.ToString());
        }

        private static string F3(float value)
        {
            return value.ToString("F3", CultureInfo.InvariantCulture);
        }
    }
}
