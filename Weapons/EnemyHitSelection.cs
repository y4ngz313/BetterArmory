namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Why an enemy candidate that passed every pass-1 filter still cannot take a pellet's force
    /// (#660). <see cref="None"/> is the damageable case.
    /// </summary>
    internal enum EnemyHitCosmeticReason
    {
        /// <summary>Damageable: <c>IHittable.Hit</c> reaches the enemy.</summary>
        None,

        /// <summary>No <c>IHittable</c> where the hitbox was resolved.</summary>
        NoHittable,

        /// <summary>An <c>EnemyAICollisionDetect</c> with <c>onlyCollideWhenGrounded</c> and without
        /// <c>alwaysAllowHitting</c>: vanilla's <c>IHittable.Hit</c> returns false there without
        /// touching the enemy.</summary>
        GroundedOnly,

        /// <summary>An <c>EnemyAICollisionDetect</c> whose <c>mainScript</c> is unset.</summary>
        NoMainScript,
    }

    /// <summary>
    /// Which enemy candidate one pellet stops in (#660, BetterArmory#7). Unity-free, so
    /// <c>verification/EnemyHitSelectionChecks</c> runs it without the game; the physics and
    /// component lookups that fill the candidates stay in <c>Y4NGZWeaponBallistics</c>.
    /// </summary>
    internal static class EnemyHitSelection
    {
        /// <summary>One sweep hit after pass 1. <see cref="Distance"/> is from the segment origin,
        /// and only meaningful when <see cref="Valid"/>.</summary>
        internal struct Candidate
        {
            public bool Valid;
            public bool Damageable;
            public float Distance;
        }

        /// <summary>
        /// Damageable or cosmetic-only, in vanilla's own order: <c>EnemyAICollisionDetect</c>'s
        /// <c>IHittable.Hit</c> refuses a grounded-only hitbox before it ever reads
        /// <c>mainScript</c>. The <c>mainScript</c> test applies only when the <c>IHittable</c> IS
        /// that detect; any other <c>IHittable</c> is damageable as found.
        ///
        /// <b>Death is deliberately not an input.</b> On the host an earlier pellet of the same shot
        /// can kill the front creature, while a non-host shooter, which never applies damage, still
        /// sees it alive; ranking on death would send the host's later pellets into the creature
        /// behind while every other peer draws them on the front one. Every input here is fixed for
        /// the length of a shot, so all peers rank alike. A dead creature's hitbox stops the pellet
        /// and takes the <c>Hit</c> call exactly as it did before #660.
        /// </summary>
        internal static EnemyHitCosmeticReason Classify(
            bool hasHittable,
            bool hittableIsDetect,
            bool onlyCollideWhenGrounded,
            bool alwaysAllowHitting,
            bool hasMainScript)
        {
            if (!hasHittable)
                return EnemyHitCosmeticReason.NoHittable;
            if (!hittableIsDetect)
                return EnemyHitCosmeticReason.None;
            if (onlyCollideWhenGrounded && !alwaysAllowHitting)
                return EnemyHitCosmeticReason.GroundedOnly;
            return hasMainScript ? EnemyHitCosmeticReason.None : EnemyHitCosmeticReason.NoMainScript;
        }

        /// <summary>
        /// Whether a collider the sweep STARTED inside (distance 0) is a point-blank hit (#660).
        ///
        /// <paramref name="exactPoint"/> says the resolved point is the collider's true closest point
        /// (<c>Collider.ClosestPoint</c> on a box, sphere, capsule or convex mesh). Anything else is
        /// refused before every other test: an approximate point, such as one on the collider's
        /// axis-aligned bounds, can lie ahead of the camera for a rotated collider wholly behind it,
        /// and the world linecast would then test the path to a point that is not on the collider.
        /// Unity triggers cannot be concave meshes and vanilla enemy hitboxes are box, capsule and
        /// sphere triggers, so this refuses nothing real.
        ///
        /// <paramref name="forwardProjection"/> is how far its resolved point lies ahead of the
        /// segment origin along the pellet. A point behind the camera is always refused: when the
        /// pellet's reach is shorter than the cast radius the tube's near cap reaches back past the
        /// camera, and a collider wholly behind it would otherwise pass the tube test and, with the
        /// world linecast running away from the wall ahead, take the hit.
        ///
        /// A forward point counts when its collider is in the forward tube
        /// (<paramref name="inTube"/>). When the tube overlap filled its buffer
        /// (<paramref name="tubeSaturated"/>) a missing collider may simply have been truncated, so
        /// only then does a forward point also count when it lies within the tube's near sphere:
        /// <paramref name="pointToProbeSqr"/> &lt;= <paramref name="radiusSqr"/>.
        /// </summary>
        internal static bool AcceptStartInside(
            bool exactPoint,
            float forwardProjection,
            bool inTube,
            bool tubeSaturated,
            float pointToProbeSqr,
            float radiusSqr)
        {
            if (!exactPoint)
                return false;
            // Written so a NaN projection is refused rather than passed.
            if (!(forwardProjection >= 0f))
                return false;
            if (inTube)
                return true;
            return tubeSaturated && pointToProbeSqr <= radiusSqr;
        }

        /// <summary>
        /// The index of the nearest valid DAMAGEABLE candidate among the first
        /// <paramref name="count"/>; when there is none, the nearest valid cosmetic-only one; -1 when
        /// nothing is valid. An exact distance tie keeps the lower index, so every peer picks the
        /// same candidate from the same sweep.
        /// </summary>
        internal static int Choose(Candidate[] items, int count)
        {
            int best = -1;
            bool bestDamageable = false;
            float bestDistance = 0f;
            for (int i = 0; i < count; i++)
            {
                if (!items[i].Valid)
                    continue;

                bool damageable = items[i].Damageable;
                float distance = items[i].Distance;
                if (best >= 0)
                {
                    if (bestDamageable && !damageable)
                        continue;
                    if (bestDamageable == damageable && !(distance < bestDistance))
                        continue;
                }

                best = i;
                bestDamageable = damageable;
                bestDistance = distance;
            }

            return best;
        }
    }
}
