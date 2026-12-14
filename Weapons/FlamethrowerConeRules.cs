using System;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Pure geometric and tuning rules for the Flamethrower stream cone and horde hit-registration
    /// fixes. Zero Unity or Netcode dependencies so <c>verification/FlamethrowerRulesChecks</c>
    /// can link and verify every edge case offline.
    /// </summary>
    internal static class FlamethrowerConeRules
    {
        /// <summary>Stream reach in metres.</summary>
        internal const float MaxRange = 8.5f;

        /// <summary>Hit-cone radius at the nozzle (and behind it within the point-blank zone).</summary>
        internal const float MuzzleRadius = 0.35f;

        /// <summary>Hit-cone radius at <see cref="MaxRange"/>, matched to the visual plume.</summary>
        internal const float EndRadius = 1.30f;

        /// <summary>
        /// How far behind the muzzle the cone still reaches toward the holder's chest, so a creature
        /// that steps past the barrel stays in the flame.
        /// </summary>
        internal const float PointBlankTolerance = 0.45f;

        /// <summary>Extra cone radius behind the muzzle, inside the point-blank zone.</summary>
        internal const float PointBlankRadiusBonus = 0.25f;

        /// <summary>Points no further than this ahead of the muzzle skip the world-occlusion ray.</summary>
        internal const float PointBlankUnoccludedDepth = 0.25f;

        /// <summary>Overlap collider buffer capacity: 256 prevents silent horde truncation when dead
        /// enemies keep layer-19 colliders in a tight corridor.</summary>
        internal const int ConeColliderBufferSize = 256;

        /// <summary>Host cone sweep interval (8 Hz) so rapid sweeps across a horde register immediately;
        /// per-enemy DPS stays governed by <c>TouchEnemy</c>.</summary>
        internal const float DamageScanInterval = 0.125f;

        /// <summary>Holder Aim packet cadence (~15 Hz) for responsive sweeping.</summary>
        internal const float AimSendInterval = 0.067f;

        /// <summary>Server Aim message acceptance floor (below <see cref="AimSendInterval"/> so jitter
        /// never drops legitimate aim updates).</summary>
        internal const float ServerAimMinInterval = 0.03f;

        /// <summary>Direct enemy damage rate per second (1 force every 1.0 s). Combined with the burn
        /// (1 force every 1.5 s, lasting 5 s), sustained DPS is about 1.7 HP/s.</summary>
        internal const float DefaultDamagePerSecond = 1.0f;

        /// <summary>How long the burn lasts after the creature leaves the flame.</summary>
        internal const float BurnDurationSeconds = 5f;

        /// <summary>Burn force per tick.</summary>
        internal const int BurnDamagePerTick = 1;

        /// <summary>Burn tick interval in seconds.</summary>
        internal const float BurnTickIntervalSeconds = 1.5f;

        /// <summary>
        /// Radius of the flamethrower cone at distance <paramref name="along"/> along its axis.
        /// Points behind the muzzle (the point-blank zone) get <see cref="PointBlankRadiusBonus"/>.
        /// </summary>
        internal static float ConeRadiusAt(float along)
        {
            if (along < 0f)
                return MuzzleRadius + PointBlankRadiusBonus;
            float t = along >= MaxRange ? 1f : along / MaxRange;
            return MuzzleRadius + (EndRadius - MuzzleRadius) * t;
        }

        /// <summary>
        /// Pure point-in-cone check accepting the point-blank zone <c>[-PointBlankTolerance, MaxRange]</c>.
        /// <paramref name="dirX"/>/<paramref name="dirY"/>/<paramref name="dirZ"/> must be finite
        /// and non-zero (normalized internally).
        /// </summary>
        internal static bool IsPointInsideCone(
            float originX, float originY, float originZ,
            float dirX, float dirY, float dirZ,
            float pointX, float pointY, float pointZ)
        {
            if (!IsFinite(originX) || !IsFinite(originY) || !IsFinite(originZ)
                || !IsFinite(dirX) || !IsFinite(dirY) || !IsFinite(dirZ)
                || !IsFinite(pointX) || !IsFinite(pointY) || !IsFinite(pointZ))
            {
                return false;
            }

            double lenSq = (double)dirX * dirX + (double)dirY * dirY + (double)dirZ * dirZ;
            if (lenSq < 1e-10)
                return false;
            double invLen = 1.0 / Math.Sqrt(lenSq);
            float ux = (float)(dirX * invLen);
            float uy = (float)(dirY * invLen);
            float uz = (float)(dirZ * invLen);

            float dx = pointX - originX;
            float dy = pointY - originY;
            float dz = pointZ - originZ;
            float along = dx * ux + dy * uy + dz * uz;
            if (along < -PointBlankTolerance || along > MaxRange)
                return false;

            float radius = ConeRadiusAt(along);
            float lx = dx - ux * along;
            float ly = dy - uy * along;
            float lz = dz - uz * along;
            return (lx * lx + ly * ly + lz * lz) <= radius * radius;
        }

        internal static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
