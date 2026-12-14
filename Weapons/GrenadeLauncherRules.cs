using System;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Outcome of a 40mm grenade round contacting a surface or target.</summary>
    internal enum GrenadeImpactOutcome
    {
        /// <summary>Distance traveled met or exceeded the arming distance: detonate on impact.</summary>
        ArmedDetonate,

        /// <summary>Point-blank impact inside the arming safety distance: bounce off and start the
        /// short fallback fuse instead of detonating immediately in the shooter's face.</summary>
        BounceWithFallbackFuse,
    }

    /// <summary>Why the server's 40mm grenade round detonated.</summary>
    internal enum GrenadeDetonateReason
    {
        Enemy,
        Player,
        World,
        FallbackFuse,
        Timeout,
    }

    /// <summary>
    /// Pure BCL rules and ballistics for the rotary 40mm Grenade Launcher.
    /// Zero Unity dependencies so every arming, bounce, arc and authority decision is verified
    /// offline in <c>verification/GrenadeLauncherRulesChecks</c>.
    /// </summary>
    internal static class GrenadeLauncherRules
    {
        internal const int DefaultShopPrice = 380;
        internal const int DefaultCreditsWorth = 220;
        internal const int DefaultMagazineSize = 6;
        internal const float DefaultRoundsPerMinute = 75f;

        internal const int DefaultAmmoShopPrice = 55;
        internal const int DefaultRoundsPerBox = 6;
        internal const int DefaultMaxReserve = 12;
        internal const int DefaultAmmoRarity = 12;

        internal const float DefaultSpeedMetersPerSecond = 24f;
        internal const float DefaultGravityMetersPerSecondSquared = 14f;
        internal const float DefaultArmingDistanceMeters = 2.5f;
        internal const float DefaultFallbackFuseSeconds = 1.25f;
        internal const float DefaultMaxFlightSeconds = 6.0f;
        internal const int DefaultMaxBounces = 4;
        internal const float BounceRestitution = 0.42f;
        internal const float BounceFriction = 0.72f;
        internal const float MinBounceSpeedMetersPerSecond = 1.1f;

        internal const float DefaultKillRangeMeters = 3.2f;
        internal const float DefaultDamageRangeMeters = 5.5f;
        internal const int DefaultPlayerDamage = 45;
        internal const int DefaultDirectHitEnemyDamage = 5;
        internal const bool DefaultSelfDamage = true;

        internal const float ShooterGraceSeconds = 0.08f;
        internal const float MinSecondsBetweenLaunches = 0.35f;
        internal const float EnemyContactRadiusMeters = 0.35f;
        internal const float SurfaceStandoffMeters = 0.08f;
        internal const float MaxAimOriginDistanceMeters = 3.0f;
        internal const float PredictedLaunchTimeoutSeconds = 1.0f;
        internal const float ClientCleanupGraceSeconds = 2.0f;
        internal const float FallbackSpawnForwardMeters = 0.45f;
        internal const float MaxSpawnAnchorDistanceFromAimMeters = 2.0f;
        internal const float AimProbeRangeMeters = 120f;
        internal const float MaxAimCorrectionDegrees = 10f;

        internal static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        internal static float ClampArmingDistance(float meters) =>
            !IsFinite(meters) ? DefaultArmingDistanceMeters : Math.Max(0f, Math.Min(15f, meters));

        internal static float ClampFallbackFuse(float seconds) =>
            !IsFinite(seconds) ? DefaultFallbackFuseSeconds : Math.Max(0.25f, Math.Min(5f, seconds));

        internal static float ClampSpeed(float speed) =>
            !IsFinite(speed) ? DefaultSpeedMetersPerSecond : Math.Max(6f, Math.Min(80f, speed));

        internal static float ClampGravity(float gravity) =>
            !IsFinite(gravity) ? DefaultGravityMetersPerSecondSquared : Math.Max(0f, Math.Min(40f, gravity));

        /// <summary>
        /// Decides whether an impact detonates immediately or bounces onto the short safety fuse.
        /// Once a round has traveled at least <paramref name="armingDistance"/> metres (and has not
        /// already entered dud/bounce fallback mode), any impact detonates immediately.
        /// </summary>
        internal static GrenadeImpactOutcome EvaluateImpact(
            float distanceTraveledMeters,
            float armingDistanceMeters,
            bool fallbackFuseActive)
        {
            if (fallbackFuseActive)
                return GrenadeImpactOutcome.BounceWithFallbackFuse;

            float safeArm = ClampArmingDistance(armingDistanceMeters);
            if (!IsFinite(distanceTraveledMeters))
                return GrenadeImpactOutcome.BounceWithFallbackFuse;

            return distanceTraveledMeters >= safeArm
                ? GrenadeImpactOutcome.ArmedDetonate
                : GrenadeImpactOutcome.BounceWithFallbackFuse;
        }

        /// <summary>
        /// Reflects an incoming velocity off a surface normal with restitution on the normal axis
        /// and friction on the tangential axis. Returns false if the round has come to rest.
        /// </summary>
        internal static bool ReflectVelocity(
            float vx, float vy, float vz,
            float nx, float ny, float nz,
            float restitution, float friction,
            out float rx, out float ry, out float rz)
        {
            float nLenSq = nx * nx + ny * ny + nz * nz;
            if (nLenSq < 1e-6f || !IsFinite(vx) || !IsFinite(vy) || !IsFinite(vz))
            {
                rx = ry = rz = 0f;
                return false;
            }

            float invN = 1f / (float)Math.Sqrt(nLenSq);
            nx *= invN;
            ny *= invN;
            nz *= invN;

            float vn = vx * nx + vy * ny + vz * nz;
            // Normal component (if moving into surface, vn < 0)
            float vnx = vn * nx;
            float vny = vn * ny;
            float vnz = vn * nz;
            // Tangential component
            float vtx = vx - vnx;
            float vty = vy - vny;
            float vtz = vz - vnz;

            float e = Math.Max(0f, Math.Min(1f, restitution));
            float f = Math.Max(0f, Math.Min(1f, friction));

            rx = vtx * f - vnx * e;
            ry = vty * f - vny * e;
            rz = vtz * f - vnz * e;

            float speedSq = rx * rx + ry * ry + rz * rz;
            if (speedSq < MinBounceSpeedMetersPerSecond * MinBounceSpeedMetersPerSecond)
            {
                rx = ry = rz = 0f;
                return false;
            }

            return true;
        }

        /// <summary>
        /// Steps one ballistic arc segment by <paramref name="dt"/> under gravity along -Y.
        /// </summary>
        internal static void StepBallistic(
            float px, float py, float pz,
            float vx, float vy, float vz,
            float gravity, float dt,
            out float nx, out float ny, out float nz,
            out float nvx, out float nvy, out float nvz)
        {
            if (dt < 0f || !IsFinite(dt))
                dt = 0f;
            float g = ClampGravity(gravity);
            nx = px + vx * dt;
            ny = py + vy * dt - 0.5f * g * dt * dt;
            nz = pz + vz * dt;
            nvx = vx;
            nvy = vy - g * dt;
            nvz = vz;
        }

        /// <summary>Server launch validation matching <see cref="RocketRules.ValidateLaunch"/>.</summary>
        internal static RocketLaunchVerdict ValidateLaunch(
            bool holderPresent, bool isHeld, bool isPocketed, bool holderDead,
            bool holderHoldsWeapon, bool holderIsWeaponOwner,
            float ox, float oy, float oz,
            float dx, float dy, float dz,
            float originToCameraDistance,
            float secondsSinceLastLaunch)
        {
            if (!holderPresent || !isHeld || isPocketed || holderDead || !holderHoldsWeapon || !holderIsWeaponOwner)
                return RocketLaunchVerdict.HolderInvalid;
            if (!IsFinite(ox) || !IsFinite(oy) || !IsFinite(oz) || !IsFinite(dx) || !IsFinite(dy) || !IsFinite(dz))
                return RocketLaunchVerdict.AimInvalid;
            float dirSq = dx * dx + dy * dy + dz * dz;
            if (dirSq < RocketRules.MinLaunchDirectionSqrMagnitude || dirSq > RocketRules.MaxLaunchDirectionSqrMagnitude)
                return RocketLaunchVerdict.AimInvalid;
            if (!IsFinite(originToCameraDistance) || originToCameraDistance > MaxAimOriginDistanceMeters)
                return RocketLaunchVerdict.OriginTooFar;
            if (IsFinite(secondsSinceLastLaunch) && secondsSinceLastLaunch < MinSecondsBetweenLaunches)
                return RocketLaunchVerdict.TooSoon;
            return RocketLaunchVerdict.Accept;
        }

        internal static bool UsesSpawnAnchor(bool exists, float distanceFromAim) =>
            exists && IsFinite(distanceFromAim) && distanceFromAim <= MaxSpawnAnchorDistanceFromAimMeters;

        internal static bool AcceptsAimCorrection(float angleDegrees) =>
            IsFinite(angleDegrees) && angleDegrees <= MaxAimCorrectionDegrees;

        internal static RocketDetonationPlan ResolveDetonation(
            bool isServer, bool alreadyDetonated, bool localIsShooter, bool shooterConnected,
            bool shooterDead, bool hasDirectHitEnemy, bool selfDamage)
        {
            return RocketRules.ResolveDetonation(
                isServer, alreadyDetonated, localIsShooter, shooterConnected,
                shooterDead, hasDirectHitEnemy, selfDamage);
        }
    }
}
