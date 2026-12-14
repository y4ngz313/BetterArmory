using System;

namespace Y4NGZUpgrades.Weapons
{
    internal static class PistolPoseTiming
    {
        // The stock wrists are 92 mm apart in both holds. Let the authored
        // fingers take over as soon as the hands separate for another action.
        internal static float Stack(float separation) => Smooth((0.12f - separation) / 0.024f);

        // The model clips share the same return at 60 Hz. Use the prop clock,
        // not the longer body clips. The outgoing magazine must fall freely.
        internal static float Return(float normalizedTime, bool empty)
        {
            float frame = normalizedTime * (empty ? 115f : 87f);
            return Smooth(Math.Min((frame - 54f) / 7f, (87f - frame) / 8f));
        }

        private static float Smooth(float value)
        {
            float t = Math.Min(1f, Math.Max(0f, value));
            return t * t * (3f - 2f * t);
        }
    }
}
