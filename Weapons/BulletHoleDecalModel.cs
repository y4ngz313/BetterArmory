namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Pure lifetime and placement math for bullet-hole decals. Kept free of Unity types so the
    /// fade curve and RVFX stacked-offset contract can be checked outside the game.
    /// </summary>
    internal static class BulletHoleDecalModel
    {
        // RVFX DecalSpawn_Demo defaults. Each overlapping mark advances one millimetre until the
        // two-centimetre ceiling, then wraps. The runtime only advances within a local overlap
        // cluster, rather than making unrelated shots elsewhere in the level consume the stack.
        internal const float StackedMinOffset = 0.002f;
        internal const float StackedMaxOffset = 0.020f;
        internal const float StackedStepDistance = 0.001f;
        internal const int StackedSlotCount = 19;

        internal static float OffsetForStackSlot(int slot)
        {
            int wrapped = slot % StackedSlotCount;
            if (wrapped < 0)
                wrapped += StackedSlotCount;

            float offset = StackedMinOffset + wrapped * StackedStepDistance;
            return offset <= StackedMaxOffset ? offset : StackedMaxOffset;
        }

        /// <summary>Full opacity before the fade window, then a linear fade to zero at expiry.</summary>
        internal static float OpacityForRemaining(float remainingSeconds, float fadeSeconds)
        {
            if (remainingSeconds <= 0f)
                return 0f;
            if (fadeSeconds <= 0f || remainingSeconds >= fadeSeconds)
                return 1f;

            return remainingSeconds / fadeSeconds;
        }

        /// <summary>
        /// A mark placed on a collider lives only while that collider holds it (#680). A destroyed
        /// parent normally destroys the child mark with it; a mark detached from its parent would
        /// float at its last world position; a mark under a deactivated hierarchy is invisible but
        /// would hold a live slot until expiry. Any of those retires the mark now. An unparented
        /// mark (the hit carried no collider) has no surface to outlive and keeps its full life,
        /// unless it was itself deactivated.
        /// </summary>
        internal static bool OutlivedSurface(
            bool parented, bool surfaceAlive, bool attached, bool activeInHierarchy)
        {
            return !activeInHierarchy || (parented && (!surfaceAlive || !attached));
        }
    }
}
