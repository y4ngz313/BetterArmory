using System;
using System.Numerics;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Category of a blocked strike or shove on a Riot Shield (wire byte).</summary>
    internal enum RiotShieldImpactKind : byte
    {
        Melee = 1,
        Projectile = 2,
        Heavy = 3,
        Bash = 4,
    }

    /// <summary>
    /// Pure BCL rules for the Riot Shield: frontal block cone, Rainbow Six Siege doorway barrier
    /// geometry, knockback &amp; stamina drain by strike tier, bypass species (Ghost Girl, Earth
    /// Leviathan, Forest Giant eat), non-physical damage bypasses, and Q shove bash rules.
    /// </summary>
    internal static class RiotShieldRules
    {
        internal const int DefaultShopPrice = 260;
        internal const int DefaultCreditsWorth = 140;
        internal const float DefaultWeight = 1.22f;

        /// <summary>Frontal protection half-angle (67.5 deg = 135 deg frontal arc). Flanking beyond this bypasses.</summary>
        internal const float DefaultBlockHalfAngleDegrees = 67.5f;

        /// <summary>Walk speed multiplier while braced with LMB held (sprint suppressed).</summary>
        internal const float DefaultBracedMoveMultiplier = 0.55f;

        /// <summary>Look speed multiplier (turn and pitch) for the local bearer while braced.</summary>
        internal const float DefaultBracedTurnMultiplier = 0.40f;

        /// <summary>Knockback force applied to player's externalForceAutoFade on blocked strikes.</summary>
        internal const float DefaultKnockbackMelee = 14.0f;
        internal const float DefaultKnockbackProjectile = 8.5f;
        internal const float DefaultKnockbackHeavy = 22.0f;

        /// <summary>Stamina (0..1) drained from sprintMeter per blocked strike.</summary>
        internal const float DefaultStaminaDrainMelee = 0.16f;
        internal const float DefaultStaminaDrainProjectile = 0.08f;
        internal const float DefaultStaminaDrainHeavy = 0.28f;

        /// <summary>Optional Q shove bash timing, reach and cost.</summary>
        internal const float DefaultBashCooldownSeconds = 1.6f;
        internal const float DefaultBashRangeMeters = 2.4f;
        internal const float DefaultBashHalfAngleDegrees = 45.0f;
        internal const float DefaultBashStaminaCost = 0.15f;
        internal const float DefaultBashStunSeconds = 0.85f;
        internal const float DefaultBashPushMeters = 1.6f;

        /// <summary>The shield model's world scale; <c>WeaponLandmarks.RiotShield</c> mounts and
        /// carries the world model at the same value.</summary>
        internal const float ModelWorldScale = 1.3878f;

        /// <summary>Blocking box while braced: the expanded plate (0.92 x 1.19 m in the model) at
        /// <see cref="ModelWorldScale"/>, placed where the braced shield shows on the vanilla body:
        /// 0.59 m ahead, its centre 1.59 m up standing and 0.84 m crouched (the crouched shield
        /// stands on the floor). <see cref="ResolveBarrierSpan"/> cuts the box at the floor.</summary>
        internal const float BarrierWidthMeters = 0.92f * ModelWorldScale;
        internal const float BarrierHeightMeters = 1.19f * ModelWorldScale;
        internal const float BarrierThicknessMeters = 0.22f;
        internal const float BarrierForwardOffsetMeters = 0.59f;
        internal const float ShieldCenterHeightStandingMeters = 1.59f;
        internal const float ShieldCenterHeightCrouchingMeters = 0.84f;

        internal const float MinStateIntervalSeconds = 0.05f;
        internal const float MaxImpactDistanceMeters = 4.0f;

        internal static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        /// <summary>The blocking box's centre height and height above the feet for a braced shield
        /// centred <paramref name="shieldCenterHeight"/> up: the plate's vertical span, cut at the
        /// floor.</summary>
        internal static void ResolveBarrierSpan(float shieldCenterHeight, out float centerHeight, out float height)
        {
            float top = shieldCenterHeight + BarrierHeightMeters * 0.5f;
            float bottom = Math.Max(0f, shieldCenterHeight - BarrierHeightMeters * 0.5f);
            centerHeight = (top + bottom) * 0.5f;
            height = top - bottom;
        }

        /// <summary>Weight of vanilla's LookHead constraint (<c>cameraLookRig1</c>), an Animation
        /// Rigging MultiRotation that turns spine.003 this fraction of the way to the gameplay camera.
        /// <c>PlayerControllerB.Update</c> sets it to 0.45 every frame outside special interacts and
        /// vehicles (the prefab's 0.452 never shows). The shield clips ride spine.003, so without a
        /// correction the shield tilts about 0.45 degrees per degree of look.</summary>
        internal const float LookSpineWeight = 0.45f;

        /// <summary>The most look pitch, degrees, the third-person correction cancels; past it the
        /// shield follows the look again rather than bend the wrist further against the handle.</summary>
        internal const float LookCancelMaxPitchDegrees = 30f;

        /// <summary>The look pitch to cancel, degrees (+ looking down), from the gameplay camera's
        /// local X Euler angle: wrapped to (-180, 180] and clamped to
        /// <see cref="LookCancelMaxPitchDegrees"/>. A non-finite angle cancels nothing.</summary>
        internal static float LookCancelPitchDegrees(float cameraLocalPitchDegrees)
        {
            if (!IsFinite(cameraLocalPitchDegrees))
                return 0f;
            float pitch = cameraLocalPitchDegrees % 360f;
            if (pitch > 180f)
                pitch -= 360f;
            else if (pitch <= -180f)
                pitch += 360f;
            return Math.Max(-LookCancelMaxPitchDegrees, Math.Min(LookCancelMaxPitchDegrees, pitch));
        }

        /// <summary>
        /// The world rotation, about spine.003's position, that moves spine.003 from where LookHead
        /// put it (<paramref name="spine"/>, blended toward <paramref name="camera"/>) to where it
        /// would be with the camera at <paramref name="targetCamera"/>. LookHead sets the spine to
        /// <c>Quaternion.Lerp(animated, camera, weight)</c> (normalised, shortest arc); this recovers
        /// the animated rotation from that blend and blends it toward the target instead. Identity
        /// for a weight outside (0, 1) or inputs that admit no blend.
        /// </summary>
        internal static Quaternion SpineLookCorrection(Quaternion spine, Quaternion camera, Quaternion targetCamera, float weight)
        {
            if (!(weight > 0f && weight < 1f))
                return Quaternion.Identity;
            spine = Quaternion.Normalize(spine);
            camera = Quaternion.Normalize(camera);
            targetCamera = Quaternion.Normalize(targetCamera);
            if (Quaternion.Dot(spine, camera) < 0f)
                camera = Quaternion.Negate(camera);

            // spine = ((1-w) animated + w camera) / m with |animated| = 1: solve for m, then animated.
            float wd = weight * Quaternion.Dot(spine, camera);
            float rest = 1f - weight;
            float discriminant = wd * wd - weight * weight + rest * rest;
            if (!(discriminant >= 0f))
                return Quaternion.Identity;
            float m = wd + (float)Math.Sqrt(discriminant);
            Quaternion animated = Quaternion.Normalize((spine * m - camera * weight) * (1f / rest));

            if (Quaternion.Dot(animated, targetCamera) < 0f)
                targetCamera = Quaternion.Negate(targetCamera);
            Quaternion target = Quaternion.Normalize(animated * rest + targetCamera * weight);
            return target * Quaternion.Inverse(spine);
        }

        internal static float ClampBlockHalfAngle(float degrees) =>
            !IsFinite(degrees) ? DefaultBlockHalfAngleDegrees : Math.Max(30f, Math.Min(90f, degrees));

        internal static float ClampMoveMultiplier(float mult) =>
            !IsFinite(mult) ? DefaultBracedMoveMultiplier : Math.Max(0.20f, Math.Min(1.0f, mult));

        internal static float ClampTurnMultiplier(float mult) =>
            !IsFinite(mult) ? DefaultBracedTurnMultiplier : Math.Max(0.10f, Math.Min(1.0f, mult));

        internal static float ClampKnockbackScale(float scale) =>
            !IsFinite(scale) ? 1f : Math.Max(0f, Math.Min(3f, scale));

        internal static float ClampStaminaDrainScale(float scale) =>
            !IsFinite(scale) ? 1f : Math.Max(0f, Math.Min(3f, scale));

        internal static float ClampBashCooldown(float seconds) =>
            !IsFinite(seconds) ? DefaultBashCooldownSeconds : Math.Max(0.4f, Math.Min(6f, seconds));

        /// <summary>
        /// Species whose attacks/grabs intentionally bypass the Riot Shield (locked design):
        /// Ghost Girl (ethereal), Earth Leviathan (burrowing), and Forest Giant (eat/swallow).
        /// </summary>
        internal static bool IsBypassSpecies(string enemyTypeName)
        {
            if (string.IsNullOrEmpty(enemyTypeName))
                return false;
            return string.Equals(enemyTypeName, "DressGirlAI", StringComparison.Ordinal)
                || string.Equals(enemyTypeName, "SandWormAI", StringComparison.Ordinal)
                || string.Equals(enemyTypeName, "ForestGiantAI", StringComparison.Ordinal);
        }

        /// <summary>
        /// Physical / projectile / blast / monster causes blockable from the front. Non-physical
        /// causes (fall gravity, drowning, suffocation, fire/burning, electrocution, strangulation)
        /// bypass the shield.
        /// </summary>
        internal static bool IsBlockableCause(string causeOfDeathName)
        {
            if (string.IsNullOrEmpty(causeOfDeathName))
                return true;
            switch (causeOfDeathName)
            {
                case "Gravity":
                case "Drowning":
                case "Suffocation":
                case "Inertia":
                case "Electrocution":
                case "Burning":
                case "Strangulation":
                case "Abandoned":
                    return false;
                default:
                    return true;
            }
        }

        /// <summary>
        /// Horizontal cone check: true when the direction from shield bearer toward the threat
        /// lies within <paramref name="halfAngleDegrees"/> of the bearer's horizontal forward.
        /// </summary>
        internal static bool IsFrontalDirection(
            float forwardX, float forwardZ,
            float toThreatX, float toThreatZ,
            float halfAngleDegrees = DefaultBlockHalfAngleDegrees)
        {
            if (!IsFinite(forwardX) || !IsFinite(forwardZ) || !IsFinite(toThreatX) || !IsFinite(toThreatZ))
                return false;

            float fLenSq = forwardX * forwardX + forwardZ * forwardZ;
            float tLenSq = toThreatX * toThreatX + toThreatZ * toThreatZ;
            if (fLenSq < 1e-6f || tLenSq < 1e-6f)
                return false;

            float dot = (forwardX * toThreatX + forwardZ * toThreatZ) / (float)Math.Sqrt(fLenSq * tLenSq);
            float minDot = (float)Math.Cos(ClampBlockHalfAngle(halfAngleDegrees) * Math.PI / 180.0);
            return dot >= minDot;
        }

        /// <summary>Single decision gate for whether an incoming damage event is blocked by the shield.</summary>
        internal static bool ShouldBlockDamage(
            bool isBraced,
            bool fallDamage,
            string causeOfDeathName,
            string attackerSpecies,
            bool hasThreatDirection,
            bool threatIsFrontal)
        {
            if (!isBraced || fallDamage)
                return false;
            if (!IsBlockableCause(causeOfDeathName))
                return false;
            if (IsBypassSpecies(attackerSpecies))
                return false;
            return hasThreatDirection && threatIsFrontal;
        }

        /// <summary>
        /// Whether a braced shield takes a blast centred (<paramref name="toBlastX"/>,
        /// <paramref name="toBlastZ"/>) from the bearer's feet: the blast lies in the frontal block arc
        /// (<see cref="IsFrontalDirection"/>) and no nearer than the plate's back face, so a blast
        /// beside, behind or under the bearer still lands.
        /// </summary>
        internal static bool ShieldStopsBlast(
            bool isBraced,
            float forwardX, float forwardZ,
            float toBlastX, float toBlastZ,
            float halfAngleDegrees = DefaultBlockHalfAngleDegrees)
        {
            if (!isBraced || !IsFrontalDirection(forwardX, forwardZ, toBlastX, toBlastZ, halfAngleDegrees))
                return false;
            float along = (forwardX * toBlastX + forwardZ * toBlastZ)
                / (float)Math.Sqrt(forwardX * forwardX + forwardZ * forwardZ);
            return along >= BarrierForwardOffsetMeters - BarrierThicknessMeters * 0.5f;
        }

        /// <summary>How near, and how soon after, the server stopped a round on the plate its blast
        /// counts as that same block. Rockets and armed 40mm rounds explode within 0.1 m of the stop,
        /// in the server frame that stops them, and their impact and blast messages arrive in order.</summary>
        internal const float BlockedProjectileBlastMeters = 0.3f;
        internal const float BlockedProjectileBlastSeconds = 0.5f;

        /// <summary>Whether a blast <paramref name="metersFromBlock"/> from, and
        /// <paramref name="secondsSinceBlock"/> after, a server-decided projectile block is that
        /// round's own blast.</summary>
        internal static bool IsBlastOfBlockedProjectile(float metersFromBlock, float secondsSinceBlock) =>
            IsFinite(metersFromBlock) && IsFinite(secondsSinceBlock)
            && metersFromBlock <= BlockedProjectileBlastMeters
            && secondsSinceBlock >= 0f && secondsSinceBlock <= BlockedProjectileBlastSeconds;

        internal static RiotShieldImpactKind ClassifyImpact(string causeOfDeathName, int rawDamage)
        {
            if (string.Equals(causeOfDeathName, "Gunshots", StringComparison.Ordinal)
                || string.Equals(causeOfDeathName, "Sniping", StringComparison.Ordinal))
            {
                return RiotShieldImpactKind.Projectile;
            }
            if (string.Equals(causeOfDeathName, "Blast", StringComparison.Ordinal)
                || string.Equals(causeOfDeathName, "Crushing", StringComparison.Ordinal)
                || rawDamage >= 55)
            {
                return RiotShieldImpactKind.Heavy;
            }
            return RiotShieldImpactKind.Melee;
        }

        internal static float ResolveKnockback(RiotShieldImpactKind kind, float scale = 1f)
        {
            float baseForce;
            switch (kind)
            {
                case RiotShieldImpactKind.Projectile: baseForce = DefaultKnockbackProjectile; break;
                case RiotShieldImpactKind.Heavy: baseForce = DefaultKnockbackHeavy; break;
                default: baseForce = DefaultKnockbackMelee; break;
            }
            return baseForce * ClampKnockbackScale(scale);
        }

        internal static float ResolveStaminaDrain(RiotShieldImpactKind kind, float scale = 1f)
        {
            float baseDrain;
            switch (kind)
            {
                case RiotShieldImpactKind.Projectile: baseDrain = DefaultStaminaDrainProjectile; break;
                case RiotShieldImpactKind.Heavy: baseDrain = DefaultStaminaDrainHeavy; break;
                default: baseDrain = DefaultStaminaDrainMelee; break;
            }
            return Math.Min(0.60f, baseDrain * ClampStaminaDrainScale(scale));
        }

        internal static bool CanBash(float now, float nextBashAt, float stamina, bool isDead)
        {
            if (isDead || !IsFinite(now))
                return false;
            if (IsFinite(nextBashAt) && now < nextBashAt)
                return false;
            return !IsFinite(stamina) || stamina >= 0.05f;
        }

        /// <summary>Animator Float on every copy of the shield model: 0 folded, 1 expanded, and any
        /// value between that normalised time of the expand take.</summary>
        internal const string ExpansionParameter = "Expansion";

        internal enum PanelSound { None, Opening, Closing, OpenStop, ClosedStop }

        // Travel is reversible. A latch is audible only on reaching the corresponding
        // end of the track, even if a long frame consumes the entire motion.
        internal static PanelSound NextPanelSound(float previous, float current, ref PanelSound travel)
        {
            if (current == previous)
                return PanelSound.None;
            if (current == 0f || current == 1f)
            {
                travel = PanelSound.None;
                return current == 1f ? PanelSound.OpenStop : PanelSound.ClosedStop;
            }
            PanelSound direction = current > previous ? PanelSound.Opening : PanelSound.Closing;
            if (travel == direction)
                return PanelSound.None;
            travel = direction;
            return direction;
        }

        /// <summary>Length of the expand take <c>RiotShield_Expand</c> (13 frames at 30 fps).</summary>
        internal const float ExpandSeconds = 13f / 30f;

        /// <summary>Length of the retract take <c>RiotShield_Retract</c> (10 frames at 30 fps), which
        /// the model plays as the expand take reversed.</summary>
        internal const float RetractSeconds = 10f / 30f;

        /// <summary>
        /// One frame of the shield's expansion: toward 1 at <c>1/ExpandSeconds</c> per second while
        /// <paramref name="braced"/>, else toward 0 at <c>1/RetractSeconds</c>, always from the current
        /// value, so a release or re-brace mid-motion turns around without a jump. A non-finite
        /// expansion counts as 0; a non-positive or non-finite delta returns it clamped to [0, 1].
        /// </summary>
        internal static float StepExpansion(float expansion, bool braced, float deltaSeconds)
        {
            float value = IsFinite(expansion) ? Math.Max(0f, Math.Min(1f, expansion)) : 0f;
            if (!IsFinite(deltaSeconds) || deltaSeconds <= 0f)
                return value;
            return braced
                ? Math.Min(1f, value + deltaSeconds / ExpandSeconds)
                : Math.Max(0f, value - deltaSeconds / RetractSeconds);
        }
    }
}
