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
    /// destination and offset; a weapon followed by its target overlay is at most 15 segments.
    /// </summary>
    internal static class ReticleGeometry
    {
        internal const int PoolSize = 16;
        internal const int MaximumCombinedSegments = 15;

        private const float WeaponThickness = 2f;
        private const float FineThickness = 1.5f;
        private const float DiagonalHalfProjection = 0.3535533906f;

        internal static int BuildWeapon(
            ReticleShape shape,
            float innerRadius,
            ReticleSegment[] destination,
            int startIndex)
        {
            float radius = innerRadius > 0f ? innerRadius : 0f;
            switch (shape)
            {
                case ReticleShape.Pistol:
                    RequireCapacity(destination, startIndex, 5);
                    WriteCardinalTicks(destination, startIndex, radius, 8f, WeaponThickness, includeTop: true);
                    destination[startIndex + 4] = new ReticleSegment(0f, 0f, 3f, 3f);
                    return 5;

                case ReticleShape.Rifle:
                    RequireCapacity(destination, startIndex, 4);
                    WriteCardinalTicks(destination, startIndex, radius + 3f, 13f, WeaponThickness, includeTop: true);
                    return 4;

                case ReticleShape.Marksman:
                    RequireCapacity(destination, startIndex, 4);
                    WriteThreeWayTicks(destination, startIndex, radius, 6f, FineThickness);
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
                    WriteProjectilePip(destination, startIndex, radius);
                    return 5;

                default:
                    return 0;
            }
        }

        internal static int BuildTarget(
            ReticleShape shape,
            float scale,
            ReticleSegment[] destination,
            int startIndex)
        {
            float safeScale = scale > 0f ? scale : 1f;
            switch (shape)
            {
                case ReticleShape.Pickup:
                    RequireCapacity(destination, startIndex, 5);
                    WritePickupDiamond(destination, startIndex, safeScale);
                    return 5;

                case ReticleShape.Interactable:
                    RequireCapacity(destination, startIndex, 9);
                    WriteCornerBrackets(destination, startIndex, safeScale, 0.82f);
                    destination[startIndex + 8] = new ReticleSegment(
                        0f, 0f, 3f * safeScale, 3f * safeScale, opacity: 1f);
                    return 9;

                case ReticleShape.DisabledInteractable:
                    RequireCapacity(destination, startIndex, 8);
                    WriteCornerBrackets(destination, startIndex, safeScale, 1f);
                    return 8;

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
        /// the inner edge of those arms and therefore remains the truthful projected cone radius.
        /// </summary>
        private static void WriteShotgunBrackets(
            ReticleSegment[] destination,
            int startIndex,
            float radius)
        {
            float armLength = Max(6f, radius * 0.22f);
            float spineHeight = Max(14f, radius * 0.55f);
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

        private static void WriteProjectilePip(
            ReticleSegment[] destination,
            int startIndex,
            float radius)
        {
            const float halfSize = 3.5f;
            const float side = halfSize * 2f;

            destination[startIndex] = new ReticleSegment(0f, halfSize, side, FineThickness);
            destination[startIndex + 1] = new ReticleSegment(0f, -halfSize, side, FineThickness);
            destination[startIndex + 2] = new ReticleSegment(-halfSize, 0f, FineThickness, side);
            destination[startIndex + 3] = new ReticleSegment(halfSize, 0f, FineThickness, side);
            destination[startIndex + 4] = new ReticleSegment(
                0f, -(Max(radius, halfSize + 3f) + 2f), 7f, FineThickness);
        }

        private static void WritePickupDiamond(
            ReticleSegment[] destination,
            int startIndex,
            float scale)
        {
            float halfSize = 4f * scale;
            float sideLength = halfSize * 1.4142135624f;
            float midpoint = halfSize * 0.5f;
            float thickness = FineThickness * scale;

            destination[startIndex] = new ReticleSegment(
                -midpoint, midpoint, sideLength, thickness, 45f, 0.82f);
            destination[startIndex + 1] = new ReticleSegment(
                midpoint, midpoint, sideLength, thickness, -45f, 0.82f);
            destination[startIndex + 2] = new ReticleSegment(
                -midpoint, -midpoint, sideLength, thickness, -45f, 0.82f);
            destination[startIndex + 3] = new ReticleSegment(
                midpoint, -midpoint, sideLength, thickness, 45f, 0.82f);
            destination[startIndex + 4] = new ReticleSegment(
                0f, 0f, 2.5f * scale, 2.5f * scale);
        }

        private static void WriteCornerBrackets(
            ReticleSegment[] destination,
            int startIndex,
            float scale,
            float opacity)
        {
            float halfSize = 7f * scale;
            float armLength = 4f * scale;
            float halfArm = armLength * 0.5f;
            float thickness = FineThickness * scale;

            destination[startIndex] = new ReticleSegment(
                -halfSize + halfArm, halfSize, armLength, thickness, opacity: opacity);
            destination[startIndex + 1] = new ReticleSegment(
                -halfSize, halfSize - halfArm, thickness, armLength, opacity: opacity);
            destination[startIndex + 2] = new ReticleSegment(
                halfSize - halfArm, halfSize, armLength, thickness, opacity: opacity);
            destination[startIndex + 3] = new ReticleSegment(
                halfSize, halfSize - halfArm, thickness, armLength, opacity: opacity);
            destination[startIndex + 4] = new ReticleSegment(
                -halfSize + halfArm, -halfSize, armLength, thickness, opacity: opacity);
            destination[startIndex + 5] = new ReticleSegment(
                -halfSize, -halfSize + halfArm, thickness, armLength, opacity: opacity);
            destination[startIndex + 6] = new ReticleSegment(
                halfSize - halfArm, -halfSize, armLength, thickness, opacity: opacity);
            destination[startIndex + 7] = new ReticleSegment(
                halfSize, -halfSize + halfArm, thickness, armLength, opacity: opacity);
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

        private static float Clamp(float value, float minimum, float maximum)
        {
            if (value < minimum) return minimum;
            return value > maximum ? maximum : value;
        }
    }
}
