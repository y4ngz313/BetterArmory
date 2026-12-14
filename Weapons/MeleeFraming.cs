using System;

namespace Y4NGZUpgrades.Weapons
{
    // Camera-space metres, measured on the stock first-person right wrist
    // before the presentation shift. Preserve both hands and the prop as a unit.
    internal static class MeleeFraming
    {
        internal static (float x, float y, float z) Axe(float x, float y)
        {
            // Compress the low arc and the outward backswing. Leave the
            // centre crossing free to travel across the screen.
            float low = Range(-y - 0.33f, 0.30f);
            float outside = Range(x - 0.17f, 0.18f);
            return (-0.035f - outside * 0.44f, 0.055f + low * 0.68f, 0.11f + low * 0.34f);
        }

        internal static (float x, float y, float z) OneHand(float y, float z, bool crowbar)
        {
            // The reverse Machete windup comes especially close to the lens.
            // Push forward with proximity and keep the glove below centre.
            float near = Range((crowbar ? 0.30f : 0.25f) - z, 0.25f);
            float high = Range(y + 0.20f, 0.24f);
            float low = Range(-y - 0.23f, 0.15f);
            return (crowbar ? 0.008f : -0.012f, low * 0.85f - high * 0.38f,
                (crowbar ? 0.105f : 0.075f) + near * 0.85f);
        }

        // Fade the correction near the signed-angle wrap so a reversed
        // bend plane cannot snap the elbow from one limit to the other.
        internal static float SleeveTurn(float angle)
        {
            float amount = Math.Abs(angle);
            float turn = Math.Min(Math.Min(amount * 0.5f, 54f), Range(180f - amount, 30f) * 1.8f);
            return angle < 0f ? -turn : turn;
        }

        // Keep the authored bend as the support hand comes back towards the camera.
        // A partial swivel lowers the stock sleeve without pulling the cuff over the glove.
        internal static float ChainsawSleeveTurn(float angle, float wristDepth)
        {
            float t = Range((wristDepth - 0.28f) / 0.22f, 1f);
            return Math.Max(-30f, Math.Min(30f, SleeveTurn(angle))) * (t * t * (3f - 2f * t));
        }

        private static float Range(float value, float limit) => Math.Max(0f, Math.Min(value, limit));
    }
}
