namespace Y4NGZUpgrades.Interactive.Feedback
{
    /// <summary>
    /// Geometry families understood by the pooled combat reticle. Weapon and target shapes share
    /// one enum because they share one fixed segment buffer, but classification never treats a
    /// target shape as a weapon (or vice versa).
    /// </summary>
    internal enum ReticleShape
    {
        None,
        Pistol,
        Rifle,
        Marksman,
        Shotgun,
        Stream,
        Projectile,
        Pickup,
        Interactable,
        DisabledInteractable,
    }

    /// <summary>
    /// One rectangle in reticle-local coordinates. This deliberately contains no Unity types so
    /// the geometry contract can be linked into a headless model-check executable.
    /// </summary>
    internal readonly struct ReticleSegment
    {
        internal readonly float X;
        internal readonly float Y;
        internal readonly float Width;
        internal readonly float Height;
        internal readonly float RotationDegrees;
        internal readonly float Opacity;

        internal ReticleSegment(
            float x,
            float y,
            float width,
            float height,
            float rotationDegrees = 0f,
            float opacity = 1f)
        {
            X = x;
            Y = y;
            Width = width;
            Height = height;
            RotationDegrees = rotationDegrees;
            Opacity = opacity;
        }
    }

    /// <summary>
    /// Allocation-free builders for every approved reticle family. Callers supply the reusable
    /// destination and offset; a weapon followed by its target cue is at most 10 segments.
    ///
    /// Target cues are centre pips designed to sit inside the held weapon's inner gap (#384). They
    /// never draw brackets around the weapon geometry: the earlier corner brackets crossed the
    /// weapon ticks at small cone radii and stacked alpha where they overlapped, which read as
    /// edges changing colour. A weapon whose own centre element would share that spot (pistol and
    /// marksman dots, the projectile pip) yields it while a cue is active.
    /// </summary>
    internal static class ReticleGeometry
    {
        internal const int PoolSize = 16;
        internal const int MaximumCombinedSegments = 10;

        /// <summary>Gap kept between a target cue's outer extent and the weapon's inner edge.</summary>
        internal const float TargetClearance = 2f;
        internal const float MinimumTargetHalfSize = 2.5f;
        internal const float MaximumTargetHalfSize = 6f;
        /// <summary>Inner radius to pass when no weapon geometry bounds the cue.</summary>
        internal const float UnboundedInnerRadius = 1000f;

        private const float WeaponThickness = 2f;
        private const float FineThickness = 1.5f;
        private const float DiagonalHalfProjection = 0.3535533906f;
        /// <summary>How far a 45-degree bar's corner overhangs the diamond vertex it ends at.</summary>
        private const float DiamondVertexOverhang = 0.75f;

        /// <summary>
        /// Writes the held weapon's segments. <paramref name="reserveCentreForTarget"/> omits the
        /// weapon's own centre element (pistol/marksman dot, projectile pip sides) so a target cue
        /// can occupy the centre without overlapping it.
        /// </summary>
        internal static int BuildWeapon(
            ReticleShape shape,
            float innerRadius,
            ReticleSegment[] destination,
            int startIndex,
            bool reserveCentreForTarget = false)
        {
            float radius = innerRadius > 0f ? innerRadius : 0f;
            switch (shape)
            {
                case ReticleShape.Pistol:
                    RequireCapacity(destination, startIndex, 5);
                    WriteCardinalTicks(destination, startIndex, radius, 8f, WeaponThickness, includeTop: true);
                    if (reserveCentreForTarget)
                        return 4;
                    destination[startIndex + 4] = new ReticleSegment(0f, 0f, 3f, 3f);
                    return 5;

                case ReticleShape.Rifle:
                    RequireCapacity(destination, startIndex, 4);
                    WriteCardinalTicks(destination, startIndex, radius + 3f, 13f, WeaponThickness, includeTop: true);
                    return 4;

                case ReticleShape.Marksman:
                    RequireCapacity(destination, startIndex, 4);
                    WriteThreeWayTicks(destination, startIndex, radius, 6f, FineThickness);
                    if (reserveCentreForTarget)
                        return 3;
                    destination[startIndex + 3] = new ReticleSegment(0f, 0f, 2.5f, 2.5f);
                    return 4;

                case ReticleShape.Shotgun:
                    RequireCapacity(destination, startIndex, 6);
                    WriteShotgunBrackets(destination, startIndex, radius);
                    return 6;

                case ReticleShape.Stream:
                    RequireCapacity(destination, startIndex, 4);
                    WriteStreamChevrons(destination, startIndex, radius);
                    return 4;

                case ReticleShape.Projectile:
                    RequireCapacity(destination, startIndex, 5);
                    return WriteProjectilePip(destination, startIndex, radius, reserveCentreForTarget);

                default:
                    return 0;
            }
        }

        /// <summary>
        /// Writes the target cue as a centre pip that fits inside <paramref name="innerRadius"/>
        /// with <see cref="TargetClearance"/> to spare. Pass <see cref="UnboundedInnerRadius"/>
        /// when no weapon geometry is drawn.
        /// </summary>
        internal static int BuildTarget(
            ReticleShape shape,
            float scale,
            float innerRadius,
            ReticleSegment[] destination,
            int startIndex)
        {
            float safeScale = scale > 0f ? scale : 1f;
            float fit = Clamp(innerRadius - TargetClearance, MinimumTargetHalfSize, MaximumTargetHalfSize);
            switch (shape)
            {
                case ReticleShape.Pickup:
                    RequireCapacity(destination, startIndex, 4);
                    // The diamond's vertices are bar ends, so the bar thickness overhangs the
                    // nominal half size at each vertex; keep that overhang inside the fit too.
                    WritePickupDiamond(
                        destination,
                        startIndex,
                        Min(4.5f * safeScale, fit - DiamondVertexOverhang));
                    return 4;

                case ReticleShape.Interactable:
                {
                    RequireCapacity(destination, startIndex, 1);
                    float side = Min(2.25f * safeScale, fit) * 2f;
                    destination[startIndex] = new ReticleSegment(0f, 0f, side, side);
                    return 1;
                }

                case ReticleShape.DisabledInteractable:
                {
                    RequireCapacity(destination, startIndex, 1);
                    float side = Min(1.5f, fit) * 2f;
                    destination[startIndex] = new ReticleSegment(0f, 0f, side, side);
                    return 1;
                }

                default:
                    return 0;
            }
        }

        private static void WriteCardinalTicks(
            ReticleSegment[] destination,
            int startIndex,
            float radius,
            float length,
            float thickness,
            bool includeTop)
        {
            float center = radius + length * 0.5f;
            int index = startIndex;
            if (includeTop)
                destination[index++] = new ReticleSegment(0f, center, thickness, length);
            destination[index++] = new ReticleSegment(0f, -center, thickness, length);
            destination[index++] = new ReticleSegment(-center, 0f, length, thickness);
            destination[index] = new ReticleSegment(center, 0f, length, thickness);
        }

        private static void WriteThreeWayTicks(
            ReticleSegment[] destination,
            int startIndex,
            float radius,
            float length,
            float thickness)
        {
            float center = radius + length * 0.5f;
            destination[startIndex] = new ReticleSegment(-center, 0f, length, thickness);
            destination[startIndex + 1] = new ReticleSegment(center, 0f, length, thickness);
            destination[startIndex + 2] = new ReticleSegment(0f, -center, thickness, length);
        }

        /// <summary>
        /// Builds exactly <c>[   ]</c>. The left arms extend right from their outer spine and the
        /// right arms extend left, so both openings face the centre. <paramref name="radius"/> is
        /// the inner edge of those arms. Spine and arm lengths are capped so a wide shotgun cone
        /// still reads as a compact bracket pair rather than a frame around the view (#384).
        /// </summary>
        private static void WriteShotgunBrackets(
            ReticleSegment[] destination,
            int startIndex,
            float radius)
        {
            float armLength = Clamp(radius * 0.2f, 5f, 11f);
            float spineHeight = Clamp(radius * 0.8f, 14f, 44f);
            float outerSpineX = radius + armLength - WeaponThickness * 0.5f;
            float armCenterX = radius + armLength * 0.5f;
            float armY = spineHeight * 0.5f - WeaponThickness * 0.5f;

            destination[startIndex] = new ReticleSegment(
                -outerSpineX, 0f, WeaponThickness, spineHeight);
            destination[startIndex + 1] = new ReticleSegment(
                -armCenterX, armY, armLength, WeaponThickness);
            destination[startIndex + 2] = new ReticleSegment(
                -armCenterX, -armY, armLength, WeaponThickness);

            destination[startIndex + 3] = new ReticleSegment(
                outerSpineX, 0f, WeaponThickness, spineHeight);
            destination[startIndex + 4] = new ReticleSegment(
                armCenterX, armY, armLength, WeaponThickness);
            destination[startIndex + 5] = new ReticleSegment(
                armCenterX, -armY, armLength, WeaponThickness);
        }

        private static void WriteStreamChevrons(
            ReticleSegment[] destination,
            int startIndex,
            float radius)
        {
            float armLength = Clamp(radius * 0.45f, 8f, 22f);
            float offset = armLength * DiagonalHalfProjection;

            // Left is '>' and right is '<': each point faces the aim centre.
            destination[startIndex] = new ReticleSegment(
                -radius - offset, offset, armLength, WeaponThickness, -45f);
            destination[startIndex + 1] = new ReticleSegment(
                -radius - offset, -offset, armLength, WeaponThickness, 45f);
            destination[startIndex + 2] = new ReticleSegment(
                radius + offset, offset, armLength, WeaponThickness, 45f);
            destination[startIndex + 3] = new ReticleSegment(
                radius + offset, -offset, armLength, WeaponThickness, -45f);
        }

        private static int WriteProjectilePip(
            ReticleSegment[] destination,
            int startIndex,
            float radius,
            bool reserveCentreForTarget)
        {
            const float halfSize = 3.5f;
            const float side = halfSize * 2f;

            ReticleSegment lowerTick = new ReticleSegment(
                0f, -(Max(radius, halfSize + 3f) + 2f), 7f, FineThickness);
            if (reserveCentreForTarget)
            {
                destination[startIndex] = lowerTick;
                return 1;
            }

            destination[startIndex] = new ReticleSegment(0f, halfSize, side, FineThickness);
            destination[startIndex + 1] = new ReticleSegment(0f, -halfSize, side, FineThickness);
            destination[startIndex + 2] = new ReticleSegment(-halfSize, 0f, FineThickness, side);
            destination[startIndex + 3] = new ReticleSegment(halfSize, 0f, FineThickness, side);
            destination[startIndex + 4] = lowerTick;
            return 5;
        }

        private static void WritePickupDiamond(
            ReticleSegment[] destination,
            int startIndex,
            float halfSize)
        {
            float sideLength = halfSize * 1.4142135624f;
            float midpoint = halfSize * 0.5f;

            destination[startIndex] = new ReticleSegment(
                -midpoint, midpoint, sideLength, FineThickness, 45f);
            destination[startIndex + 1] = new ReticleSegment(
                midpoint, midpoint, sideLength, FineThickness, -45f);
            destination[startIndex + 2] = new ReticleSegment(
                -midpoint, -midpoint, sideLength, FineThickness, -45f);
            destination[startIndex + 3] = new ReticleSegment(
                midpoint, -midpoint, sideLength, FineThickness, 45f);
        }

        private static void RequireCapacity(
            ReticleSegment[] destination,
            int startIndex,
            int required)
        {
            if (destination == null)
                throw new System.ArgumentNullException(nameof(destination));
            if (startIndex < 0 || startIndex > destination.Length - required)
                throw new System.ArgumentOutOfRangeException(nameof(startIndex));
        }

        private static float Max(float left, float right)
        {
            return left > right ? left : right;
        }

        private static float Min(float left, float right)
        {
            return left < right ? left : right;
        }

        private static float Clamp(float value, float minimum, float maximum)
        {
            if (value < minimum) return minimum;
            return value > maximum ? maximum : value;
        }
    }
}
