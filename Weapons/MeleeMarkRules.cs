using System;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// What a collider is, as far as a melee mark's anchor is concerned (#722). Built from the
    /// Unity side (<c>WeaponMeleeMarkDecals.IsStaticWorldAnchor</c>) and judged by
    /// <see cref="MeleeMarkRules.IsStaticWorldAnchor"/>.
    /// </summary>
    [Flags]
    internal enum MarkAnchorTraits : byte
    {
        None = 0,
        /// <summary>Passes the shared impact-surface guard: not under a player, creature or item.</summary>
        ImpactSurface = 1,
        Rigidbody = 2,
        Grabbable = 4,
        Enemy = 8,
        Player = 16,
        /// <summary>A turret, landmine or spike roof trap: a hazard that can be destroyed or move.</summary>
        Hazard = 32,
    }

    /// <summary>
    /// The pure rules of the melee surface marks (#722), Unity-free so the verification projects
    /// compile them as they are. A melee weapon's world contact leaves a directional mark the way a
    /// shot leaves a bullet hole, with three differences: the mark's shape comes from the weapon
    /// (<see cref="WeaponWorldContactKind"/>), its long axis follows the strike direction, and it
    /// is only ever parented to a static world collider (the #680 lesson: a mark parented to a
    /// creature that dies floats where the creature was).
    /// </summary>
    internal static class MeleeMarkRules
    {
        /// <summary>How many prefab variants each (shape, family) pair has.</summary>
        internal const int VariantCount = 2;

        /// <summary>The shortest the strike may be once projected onto the surface before the mark
        /// falls back to a random roll: a strike nearly along the normal has no surface direction.</summary>
        internal const float MinProjectedStrike = 0.2f;

        /// <summary>The anchor probe starts this far out along the normal...</summary>
        internal const float AnchorProbeOffsetMetres = 0.05f;

        /// <summary>...and reaches this far back in, so it finds the surface the contact point lies on.</summary>
        internal const float AnchorProbeLengthMetres = 0.15f;

        /// <summary>A direction shorter than this is "no direction" on the wire.</summary>
        internal const float MinStrikeLength = 1e-4f;

        /// <summary>A vector whose length is within this of 1 is already unit and is left alone, so
        /// sanitising twice gives the bits sanitising once did.</summary>
        internal const float UnitTolerance = 1e-6f;

        /// <summary>Config default of <c>Melee Marks Enabled</c>.</summary>
        internal const bool DefaultMarksEnabled = true;

        /// <summary>Config default of <c>Vanilla Shovel Marks</c>.</summary>
        internal const bool DefaultShovelMarksEnabled = true;

        private static readonly string[] NoNames = new string[0];

        // Indexed [shape: Chop, Slash, Blunt][family: Default, Metal, Wood]. Literal names, so the
        // table is the one place a W7-A prefab name is spelt.
        private static readonly string[][][] Names =
        {
            new[]
            {
                new[] { "Y4NGZ_MeleeMark_Chop_Default_01", "Y4NGZ_MeleeMark_Chop_Default_02" },
                new[] { "Y4NGZ_MeleeMark_Chop_Metal_01", "Y4NGZ_MeleeMark_Chop_Metal_02" },
                new[] { "Y4NGZ_MeleeMark_Chop_Wood_01", "Y4NGZ_MeleeMark_Chop_Wood_02" },
            },
            new[]
            {
                new[] { "Y4NGZ_MeleeMark_Slash_Default_01", "Y4NGZ_MeleeMark_Slash_Default_02" },
                new[] { "Y4NGZ_MeleeMark_Slash_Metal_01", "Y4NGZ_MeleeMark_Slash_Metal_02" },
                new[] { "Y4NGZ_MeleeMark_Slash_Wood_01", "Y4NGZ_MeleeMark_Slash_Wood_02" },
            },
            new[]
            {
                new[] { "Y4NGZ_MeleeMark_Blunt_Default_01", "Y4NGZ_MeleeMark_Blunt_Default_02" },
                new[] { "Y4NGZ_MeleeMark_Blunt_Metal_01", "Y4NGZ_MeleeMark_Blunt_Metal_02" },
                new[] { "Y4NGZ_MeleeMark_Blunt_Wood_01", "Y4NGZ_MeleeMark_Blunt_Wood_02" },
            },
        };

        /// <summary>"Chop", "Slash" or "Blunt" for a mark kind; null for a kind that leaves no mark.</summary>
        internal static string ShapeName(WeaponWorldContactKind kind)
        {
            switch (kind)
            {
                case WeaponWorldContactKind.MeleeChop:
                    return "Chop";
                case WeaponWorldContactKind.MeleeSlash:
                    return "Slash";
                case WeaponWorldContactKind.MeleeBlunt:
                    return "Blunt";
                default:
                    return null;
            }
        }

        /// <summary>
        /// The <see cref="VariantCount"/> prefab names of one (shape, family) pair, from a static
        /// table: no allocation per hit. An empty array for a kind that leaves no mark.
        /// </summary>
        internal static string[] PrefabNames(WeaponWorldContactKind kind, WeaponWorldImpactFamily family)
        {
            int shape;
            switch (kind)
            {
                case WeaponWorldContactKind.MeleeChop:
                    shape = 0;
                    break;
                case WeaponWorldContactKind.MeleeSlash:
                    shape = 1;
                    break;
                case WeaponWorldContactKind.MeleeBlunt:
                    shape = 2;
                    break;
                default:
                    return NoNames;
            }

            int familyIndex = (int)family;
            return familyIndex >= 0 && familyIndex < Names[shape].Length ? Names[shape][familyIndex] : NoNames;
        }

        /// <summary>
        /// Until W7-A ships the mark art, a (shape, family) whose mark prefabs are not in the bundle
        /// draws the bullet-hole prefabs of the same family.
        /// </summary>
        internal static WeaponWorldImpactFamily FallbackBulletHoleFamily(
            WeaponWorldContactKind kind, WeaponWorldImpactFamily family) => family;

        /// <summary>
        /// The strike direction in VIEW space (x right, y up, z forward) for a mark kind: a chop
        /// and a blunt hit come straight down the view, a slash comes diagonally from upper right to
        /// lower left. The world direction is the hitting peer's camera rotation times this.
        /// (0, 0, 0) for a kind with no mark.
        /// </summary>
        internal static void StrikeLocal(WeaponWorldContactKind kind, out float x, out float y, out float z)
        {
            switch (kind)
            {
                case WeaponWorldContactKind.MeleeChop:
                case WeaponWorldContactKind.MeleeBlunt:
                    x = 0f;
                    y = -1f;
                    z = 0f;
                    break;
                case WeaponWorldContactKind.MeleeSlash:
                    x = -0.70710678f;
                    y = -0.70710678f;
                    z = 0f;
                    break;
                default:
                    x = 0f;
                    y = 0f;
                    z = 0f;
                    break;
            }
        }

        /// <summary>
        /// The strike projected onto the surface: the mark's long axis (local +Y). The strike is
        /// normalised, projected onto the plane perpendicular to the normal, and normalised again.
        /// False (the mark takes the bullet hole's random roll) for a zero or non-finite normal or
        /// strike, and for a strike that lies nearly along the normal, where the projection is
        /// shorter than <see cref="MinProjectedStrike"/>.
        /// </summary>
        internal static bool TryProjectStrike(
            float nx, float ny, float nz, float sx, float sy, float sz,
            out float ux, out float uy, out float uz)
        {
            ux = 0f;
            uy = 0f;
            uz = 0f;
            if (!IsFinite(nx, ny, nz) || !IsFinite(sx, sy, sz))
                return false;

            double normalLength = Math.Sqrt((double)nx * nx + (double)ny * ny + (double)nz * nz);
            double strikeLength = Math.Sqrt((double)sx * sx + (double)sy * sy + (double)sz * sz);
            if (normalLength < MinStrikeLength || strikeLength < MinStrikeLength)
                return false;

            double ax = nx / normalLength;
            double ay = ny / normalLength;
            double az = nz / normalLength;
            double bx = sx / strikeLength;
            double by = sy / strikeLength;
            double bz = sz / strikeLength;

            double along = bx * ax + by * ay + bz * az;
            double px = bx - ax * along;
            double py = by - ay * along;
            double pz = bz - az * along;
            double projectedLength = Math.Sqrt(px * px + py * py + pz * pz);
            if (projectedLength < MinProjectedStrike)
                return false;

            ux = (float)(px / projectedLength);
            uy = (float)(py / projectedLength);
            uz = (float)(pz / projectedLength);
            return true;
        }

        /// <summary>
        /// A mark sticks only to a static world surface: a collider that passes the impact-surface
        /// guard and is not a rigidbody, an item, a creature, a player or a hazard. Anything else can
        /// die, be picked up or move, and a mark parented to it would float (#680).
        /// </summary>
        internal static bool IsStaticWorldAnchor(MarkAnchorTraits traits)
        {
            const MarkAnchorTraits movable =
                MarkAnchorTraits.Rigidbody | MarkAnchorTraits.Grabbable | MarkAnchorTraits.Enemy
                | MarkAnchorTraits.Player | MarkAnchorTraits.Hazard;
            return (traits & MarkAnchorTraits.ImpactSurface) != 0 && (traits & movable) == 0;
        }

        /// <summary>
        /// The anchor probe every peer casts from the same wire floats: from
        /// <see cref="AnchorProbeOffsetMetres"/> out along the normal, along minus the normal, for
        /// <see cref="AnchorProbeLengthMetres"/>. The normal is normalised first; a zero or
        /// non-finite normal probes straight down onto an up normal, as the decal runtime treats it.
        /// </summary>
        internal static void AnchorProbe(
            float px, float py, float pz, float nx, float ny, float nz,
            out float ox, out float oy, out float oz, out float dx, out float dy, out float dz)
        {
            double length = Math.Sqrt((double)nx * nx + (double)ny * ny + (double)nz * nz);
            double ax;
            double ay;
            double az;
            if (IsFinite(nx, ny, nz) && length >= MinStrikeLength)
            {
                ax = nx / length;
                ay = ny / length;
                az = nz / length;
            }
            else
            {
                ax = 0.0;
                ay = 1.0;
                az = 0.0;
            }

            ox = (float)(px + ax * AnchorProbeOffsetMetres);
            oy = (float)(py + ay * AnchorProbeOffsetMetres);
            oz = (float)(pz + az * AnchorProbeOffsetMetres);
            dx = (float)-ax;
            dy = (float)-ay;
            dz = (float)-az;
        }

        /// <summary>
        /// The one sanitiser every wire decoder, and the hitting peer before it publishes, runs a
        /// strike direction through, so every peer probes and orients from bit-identical floats. A
        /// non-finite component or a length under <see cref="MinStrikeLength"/> is "no direction"
        /// (0, 0, 0); anything else is normalised. A vector already unit within
        /// <see cref="UnitTolerance"/> is left as it is, which makes the call idempotent.
        /// </summary>
        internal static void SanitizeStrike(ref float x, ref float y, ref float z)
        {
            if (!IsFinite(x, y, z))
            {
                x = 0f;
                y = 0f;
                z = 0f;
                return;
            }

            double length = Math.Sqrt((double)x * x + (double)y * y + (double)z * z);
            if (length < MinStrikeLength)
            {
                x = 0f;
                y = 0f;
                z = 0f;
                return;
            }

            if (Math.Abs(length - 1.0) <= UnitTolerance)
                return;

            x = (float)(x / length);
            y = (float)(y / length);
            z = (float)(z / length);
        }

        private static bool IsFinite(float x, float y, float z)
        {
            return !(float.IsNaN(x) || float.IsInfinity(x)
                || float.IsNaN(y) || float.IsInfinity(y)
                || float.IsNaN(z) || float.IsInfinity(z));
        }
    }
}
