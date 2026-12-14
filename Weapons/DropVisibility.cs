namespace Y4NGZUpgrades.Weapons
{
    internal static class DropVisibility
    {
        // Blend faster on short falls so the visual can settle with the item. Bound the duration
        // separately for long falls and trajectories owned by another mod.
        internal static float FloorBlend(float elapsed, float fallAdvance)
        {
            float t = System.Math.Max(elapsed / 0.105f, fallAdvance / 0.40f);
            if (t <= 0f) return 0f;
            if (t >= 1f) return 1f;
            return t * t * (3f - 2f * t);
        }

        // FallWithCurve advances its clock even on the first render with zero travel.
        // Use actual descent in the drop parent's space. End early on short falls and
        // cap the window in real time in case another mod takes over the trajectory.
        internal static bool InHandoff(bool reclaimed, float fallTime, float descent, float elapsed)
        {
            return !reclaimed && fallTime < 1f && descent < 0.85f && elapsed < 0.25f;
        }
    }
}
