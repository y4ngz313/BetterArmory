using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// An analytic two-bone arm solve (#765 W9-B/E): turns <c>upper</c> then <c>lower</c> so the hand
    /// reaches a target, keeping the arm's current bend plane. The first-person and third-person
    /// chainsaw poses use it to keep the left hand on the lifted or pitched bar. It writes world
    /// rotations only, never a position and never the hand's own rotation (the caller restores the
    /// hand's world rotation afterwards), and allocates nothing.
    /// </summary>
    internal static class ArmTwoBoneSolver
    {
        /// <summary>The target is held within this fraction of the chain's full length, so the
        /// elbow never locks straight and the bend plane survives the next frame's solve.</summary>
        internal const float ReachFraction = 0.995f;
        /// <summary>A bone or direction shorter than this is degenerate.</summary>
        private const float MinLength = 1e-5f;

        /// <summary>
        /// Rotates <paramref name="upper"/> then <paramref name="lower"/> (world rotations) so
        /// <paramref name="hand"/> reaches <paramref name="target"/>. An optional world-space
        /// <paramref name="bendHint"/> sets the preferred elbow direction. The default preserves
        /// the current bend (the elbow's offset from the root-to-hand line; a straight arm falls back to
        /// <paramref name="upper"/>'s current up, then its forward). The target is clamped to
        /// <see cref="ReachFraction"/> of upper+lower length; the elbow angle comes from the law of
        /// cosines. The result is blended from the current rotations by clamp01(<paramref name="weight"/>)
        /// (0 changes nothing). Returns false, changing nothing, on a null bone, a non-finite target or
        /// weight, or a degenerate chain (a zero-length bone, a target on the shoulder, no bend plane).
        /// </summary>
        internal static bool Solve(Transform upper, Transform lower, Transform hand, Vector3 target, float weight,
            Vector3 bendHint = default)
        {
            if (upper == null || lower == null || hand == null)
                return false;
            if (!IsFinite(target) || float.IsNaN(weight) || float.IsInfinity(weight))
                return false;

            Vector3 root = upper.position;
            Vector3 elbow = lower.position;
            Vector3 wrist = hand.position;
            if (!IsFinite(root) || !IsFinite(elbow) || !IsFinite(wrist))
                return false;

            Vector3 upperBone = elbow - root;
            Vector3 lowerBone = wrist - elbow;
            float upperLength = upperBone.magnitude;
            float lowerLength = lowerBone.magnitude;
            Vector3 toTarget = target - root;
            float targetDistance = toTarget.magnitude;
            if (upperLength < MinLength || lowerLength < MinLength || targetDistance < MinLength)
                return false;
            Vector3 targetDir = toTarget / targetDistance;

            // The bend plane: the elbow's offset from the current root-to-hand line, made
            // perpendicular to the new root-to-target line.
            Vector3 reach = wrist - root;
            float reachLength = reach.magnitude;
            Vector3 pole = reachLength >= MinLength
                ? upperBone - reach * (Vector3.Dot(upperBone, reach) / (reachLength * reachLength))
                : Vector3.zero;
            if (!TryPerpendicular(bendHint, targetDir, out Vector3 bendDir)
                && !TryPerpendicular(pole, targetDir, out bendDir)
                && !TryPerpendicular(upper.up, targetDir, out bendDir)
                && !TryPerpendicular(upper.forward, targetDir, out bendDir))
                return false;

            float chain = upperLength + lowerLength;
            float distance = Mathf.Clamp(targetDistance, Mathf.Max(Mathf.Abs(upperLength - lowerLength), MinLength), chain * ReachFraction);

            // Law of cosines: the angle at the root between the target line and the upper bone.
            float cosRoot = (upperLength * upperLength + distance * distance - lowerLength * lowerLength)
                / (2f * upperLength * distance);
            cosRoot = Mathf.Clamp(cosRoot, -1f, 1f);
            float sinRoot = Mathf.Sqrt(Mathf.Max(0f, 1f - cosRoot * cosRoot));
            Vector3 newElbow = root + targetDir * (cosRoot * upperLength) + bendDir * (sinRoot * upperLength);
            Vector3 reachedTarget = root + targetDir * distance;

            Quaternion upperNow = upper.rotation;
            Quaternion lowerNow = lower.rotation;
            Quaternion upperTurn = Quaternion.FromToRotation(upperBone, newElbow - root);
            Vector3 turnedLower = upperTurn * lowerBone;
            Quaternion lowerTurn = Quaternion.FromToRotation(turnedLower, reachedTarget - newElbow);
            Quaternion upperSolved = upperTurn * upperNow;
            Quaternion lowerSolved = lowerTurn * (upperTurn * lowerNow);
            if (!IsFinite(upperSolved) || !IsFinite(lowerSolved))
                return false;

            float w = Mathf.Clamp01(weight);
            if (w <= 0f)
                return true;
            upper.rotation = w >= 1f ? upperSolved : Quaternion.Slerp(upperNow, upperSolved, w);
            lower.rotation = w >= 1f ? lowerSolved : Quaternion.Slerp(lowerNow, lowerSolved, w);
            return true;
        }

        /// <summary><paramref name="v"/> less its part along the unit <paramref name="axis"/>,
        /// normalised; false when nothing is left.</summary>
        private static bool TryPerpendicular(Vector3 v, Vector3 axis, out Vector3 perpendicular)
        {
            perpendicular = v - axis * Vector3.Dot(v, axis);
            float length = perpendicular.magnitude;
            if (!(length >= MinLength) || float.IsInfinity(length))
            {
                perpendicular = Vector3.zero;
                return false;
            }
            perpendicular /= length;
            return true;
        }

        private static bool IsFinite(Vector3 v) =>
            ChainsawRules.IsFinite(v.x) && ChainsawRules.IsFinite(v.y) && ChainsawRules.IsFinite(v.z);

        private static bool IsFinite(Quaternion q) =>
            ChainsawRules.IsFinite(q.x) && ChainsawRules.IsFinite(q.y) && ChainsawRules.IsFinite(q.z)
            && ChainsawRules.IsFinite(q.w);
    }
}
