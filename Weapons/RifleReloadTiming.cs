using System;

namespace Y4NGZUpgrades.Weapons
{
    internal static class RifleReloadTiming
    {
        // From the 30 Hz body and first-person prop curves. Both takes share
        // the same transfer. Only the end of the empty take is longer.
        internal static float Frame(float normalizedTime, bool empty) =>
            normalizedTime * (empty ? 95f : 80f);

        // Blend between the two wrist poses during the low part of the reach.
        internal static float ReturnGrip(float frame) => Smooth((frame - 20f) / 9f);

        internal static float ReachWeight(float frame) =>
            Smooth(Math.Min((frame - 3f) / 7f, (61f - frame) / 8f));

        internal static float ContactWeight(float frame)
        {
            if (frame <= 14f || frame >= 49f)
                return 0f;

            return Smooth(Math.Min(frame - 14f, (49f - frame) / 2.5f));
        }

        private static float Smooth(float value)
        {
            float t = Math.Min(1f, Math.Max(0f, value));
            return t * t * (3f - 2f * t);
        }
    }
}
