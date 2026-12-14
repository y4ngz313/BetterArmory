using System;
using Y4NGZUpgrades.Weapons.Control;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Outcome of a Net Gun projectile striking a target.</summary>
    internal enum NetHitOutcome
    {
        MissOrWorld,
        SnareEnemy,
        ImmuneEnemySnapOff,
        SnarePlayer,
    }

    /// <summary>
    /// Pure BCL rules and ballistics for the pneumatic Net Gun.
    /// 24 m range, 1 shot per magazine, up to 4 Snare Cartridges in reserve, ~7 s pinned in place
    /// on normal monsters (slowed struggling animation), break-free on players by holding movement
    /// for the host's Player Break Seconds (0.22x speed, hands stay free), clean snap-off on
    /// massive/ethereal immune species (Forest Giant, Old Bird, Ghost Girl, Earth Leviathan).
    /// The wrapped net is woven round the hull of the caught body's bulk at run time (<see cref="NetWrapWeave"/>): a hem
    /// ring cut just above the bulk's underside and dropped to the body's lowest point, a crown ring at its top, knots a fixed distance apart whatever the
    /// body's size, and a rebuild only when the settled body's box changes by more than a twentieth.
    /// </summary>
    internal static class NetGunRules
    {
        internal const int DefaultShopPrice = 220;
        internal const int DefaultCreditsWorth = 110;
        internal const int DefaultMagazineSize = 1;
        internal const float DefaultRoundsPerMinute = 45f;

        internal const int DefaultAmmoShopPrice = 35;
        internal const int DefaultRoundsPerBox = 2;
        internal const int DefaultMaxReserve = 4;
        internal const int DefaultAmmoRarity = 14;

        internal const float DefaultRangeMeters = 24.0f;
        internal const float MaxRangeMeters = 40.0f;
        internal const float DefaultSpeedMetersPerSecond = 30.0f;
        internal const float DefaultGravityMetersPerSecondSquared = 3.0f;
        internal const float DefaultMaxFlightSeconds = 1.15f;

        internal const float StartCaptureRadiusMeters = 0.25f;
        internal const float MaxCaptureRadiusMeters = 0.85f;
        internal const float FullExpandDistanceMeters = 6.0f;

        internal const float DefaultEnemyDurationSeconds = 7.0f;
        /// <summary>Animation speed of a pinned creature while it struggles in the net.</summary>
        internal const float DefaultEnemyAnimMultiplier = 0.25f;

        internal const float DefaultPlayerActiveBreakSeconds = ControlRules.NetPlayerActiveBreakSeconds;
        internal const float DefaultPlayerMoveMultiplier = 0.22f;

        internal const float ShooterGraceSeconds = 0.08f;
        internal const float MinSecondsBetweenLaunches = 0.45f;
        internal const float MaxAimOriginDistanceMeters = 3.0f;
        internal const float PredictedLaunchTimeoutSeconds = 1.0f;
        internal const float ClientCleanupGraceSeconds = 1.5f;
        internal const float SpawnForwardMeters = 0.45f;

        /// <summary>Width of the modelled flight net fully open (Spread 1) at scale 1, in metres.</summary>
        internal const float FlightOpenWidthMeters = 0.9396f;
        /// <summary>How far the flight net's root sits ahead of the muzzle at scale 1, corner weights leading.</summary>
        internal const float FlightRootAheadOfMuzzleMeters = 0.191f;
        /// <summary>Flight distance over which the drawn net slides from the muzzle onto the true path.</summary>
        internal const float VisualConvergeMeters = 1.5f;
        /// <summary>The wrapped net's cell, in metres: the knot spacing along its crown row, which the rows below keep within <see cref="WrapMinCellShare"/> and <see cref="WrapMaxCellShare"/> of.</summary>
        internal const float WrapCellMeters = 0.3f;
        /// <summary>Row spacing along the hull, in metres: half a cell, so the ropes cross near 45 degrees.</summary>
        internal const float WrapRowMeters = 0.15f;
        /// <summary>Two knots of a row closer than this share of the cell are joined into one.</summary>
        internal const float WrapMinCellShare = 0.6f;
        /// <summary>A knot is added between two knots of a row further apart than this share of the cell.</summary>
        internal const float WrapMaxCellShare = 1.3f;
        /// <summary>Radius of the wrapped net's rope at rope width 1, in metres: the flying net's rope at its open size.</summary>
        internal const float WrapRopeRadiusMeters = 0.0138f;
        /// <summary>The rope's centreline stands this share of its radius off the body's hull, so the rope presses half into the body where they touch.</summary>
        internal const float WrapStandOffShare = 0.5f;
        /// <summary>The hem ring takes the hull's outline this far above the bulk's underside, in metres, and lies on the ground under it.</summary>
        internal const float WrapHemMeters = 0.12f;
        /// <summary>The crown ring sits this far down the hull from its top, in metres.</summary>
        internal const float WrapCrownMeters = 0.1f;
        /// <summary>Share of the body's points the wrapped net leaves outside in each direction, so thin tips (antennae, claws, a tail) poke through and the net holds the bulk.</summary>
        internal const float WrapLooseShare = 0.01f;
        /// <summary>Smallest body size per axis the net is woven round, in metres.</summary>
        internal const float WrapMinMeters = 0.35f;
        /// <summary>The netted player's own net keeps its hull this far from their first-person camera, in metres; a rope between two knots dips up to 5 cm inside, so no rope comes nearer than 0.5 m.</summary>
        internal const float WrapEyeClearMeters = 0.55f;
        /// <summary>How far the first-person camera drops when a standing player crouches (and rises when a crouched one stands), in metres: the own net is kept clear over that whole travel.</summary>
        internal const float WrapEyeCrouchMeters = 1f;
        /// <summary>Most rows above the hem; a longer hull spaces its rows and knots further apart.</summary>
        internal const int WrapMaxRows = 64;
        /// <summary>Thinnest rope width multiplier the nets accept.</summary>
        internal const float MinRopeWidthScale = 0.5f;
        /// <summary>Thickest rope width multiplier the nets accept.</summary>
        internal const float MaxRopeWidthScale = 3f;
        /// <summary>Rope thickness multiplier both nets ship with.</summary>
        internal const float DefaultRopeWidthScale = 1.5f;
        /// <summary>Seconds after the catch at which the wrap first re-measures the body (the pinned creature's animator runs at 0.25x, so its pose settles slowly).</summary>
        internal const float WrapFirstSettleSeconds = 1f;
        /// <summary>Seconds after the catch at which the wrap re-measures the body a second and last time.</summary>
        internal const float WrapSecondSettleSeconds = 2.5f;
        /// <summary>Share of the fitted body's size on an axis that the settled body must differ by before the wrap is rewoven.</summary>
        internal const float WrapRefitShare = 0.05f;
        /// <summary>Smallest body size change on an axis that reweaves the wrap, in metres.</summary>
        internal const float WrapRefitMinMeters = 0.05f;
        /// <summary>Circumscribed radius of the flight net's rope (14 mm across, four-sided), in metres.</summary>
        internal const float FlightRopeRadiusMeters = 0.007f;

        internal static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        internal static float ClampRange(float meters) =>
            !IsFinite(meters) ? DefaultRangeMeters : Math.Max(4f, Math.Min(MaxRangeMeters, meters));

        internal static float ClampEnemyDuration(float seconds) =>
            !IsFinite(seconds) ? DefaultEnemyDurationSeconds : Math.Max(1f, Math.Min(20f, seconds));

        internal static float ClampSlowMultiplier(float mult) =>
            !IsFinite(mult) ? DefaultPlayerMoveMultiplier : Math.Max(0.05f, Math.Min(0.95f, mult));

        internal static float ClampPlayerBreakSeconds(float seconds) =>
            !IsFinite(seconds)
                ? DefaultPlayerActiveBreakSeconds
                : Math.Max(1.5f, Math.Min(ControlRules.NetPlayerMaxBreakSeconds, seconds));

        /// <summary>
        /// Expanding capture radius as the weighted net deploys mid-flight: widens smoothly from
        /// 0.25 m at launch to 0.85 m by 6 m.
        /// </summary>
        internal static float CaptureRadiusAtDistance(float distanceTraveledMeters)
        {
            if (!IsFinite(distanceTraveledMeters) || distanceTraveledMeters <= 0f)
                return StartCaptureRadiusMeters;
            float t = Math.Min(1f, distanceTraveledMeters / FullExpandDistanceMeters);
            return StartCaptureRadiusMeters + (MaxCaptureRadiusMeters - StartCaptureRadiusMeters) * t;
        }

        /// <summary>Flight net spread clip time (0 folded, 1 open): fully open as the catch radius stops growing.</summary>
        internal static float SpreadNormalizedTime(float distanceTraveledMeters) =>
            !IsFinite(distanceTraveledMeters) || distanceTraveledMeters <= 0f
                ? 0f
                : Math.Min(1f, distanceTraveledMeters / FullExpandDistanceMeters);

        /// <summary>Uniform flight net scale that draws the open net exactly as wide as the catch diameter.</summary>
        internal static float FlightNetScale(float distanceTraveledMeters) =>
            2f * CaptureRadiusAtDistance(distanceTraveledMeters) / FlightOpenWidthMeters;

        /// <summary>Share of the muzzle-to-path offset still drawn: 1 at launch, easing to 0 by <see cref="VisualConvergeMeters"/>.</summary>
        internal static float VisualOffsetWeight(float distanceTraveledMeters)
        {
            if (!(distanceTraveledMeters > 0f))
                return 1f;
            if (distanceTraveledMeters >= VisualConvergeMeters)
                return 0f;
            float u = distanceTraveledMeters / VisualConvergeMeters;
            return 1f - u * u * (3f - 2f * u);
        }

        /// <summary>Rope thickness multiplier for both nets, clamped to [0.5, 3]; non-finite is <see cref="DefaultRopeWidthScale"/>.</summary>
        internal static float ClampRopeWidthScale(float scale) =>
            !IsFinite(scale) ? DefaultRopeWidthScale : Math.Max(MinRopeWidthScale, Math.Min(MaxRopeWidthScale, scale));

        /// <summary>
        /// Whether a settle reweaves the net: the settled body's box differs from the box the net was woven
        /// round by more than <see cref="WrapRefitShare"/> of that box, and by more than
        /// <see cref="WrapRefitMinMeters"/>, on any axis. A non-finite size counts as unchanged.
        /// </summary>
        internal static bool WrapNeedsRefit(
            float fittedX, float fittedY, float fittedZ, float settledX, float settledY, float settledZ) =>
            WrapAxisChanged(fittedX, settledX) || WrapAxisChanged(fittedY, settledY) || WrapAxisChanged(fittedZ, settledZ);

        private static bool WrapAxisChanged(float fitted, float settled) =>
            IsFinite(fitted) && IsFinite(settled)
            && Math.Abs(settled - fitted) > Math.Max(WrapRefitMinMeters, WrapRefitShare * fitted);

        /// <summary>
        /// Classifies an enemy hit using <see cref="ControlRules.IsNetImmuneSpecies"/>.
        /// Forest Giants, Old Birds, Ghost Girls and Earth Leviathans snap the net off cleanly.
        /// </summary>
        internal static NetHitOutcome ClassifyEnemyHit(string enemyTypeName, bool isDead)
        {
            if (isDead)
                return NetHitOutcome.MissOrWorld;
            return ControlRules.IsNetImmuneSpecies(enemyTypeName)
                ? NetHitOutcome.ImmuneEnemySnapOff
                : NetHitOutcome.SnareEnemy;
        }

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
    }
}
