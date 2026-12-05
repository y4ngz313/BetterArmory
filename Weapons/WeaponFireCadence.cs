using System;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Owner-local fire windows and the every-peer refire fade of the mechanical cues
    /// (#680 D15), independent of Unity for cadence checks.</summary>
    internal static class WeaponFireCadence
    {
        /// <summary>Y4NGZ_Kar98K_Fire locks the bolt at frame 29 of 30 fps;
        /// the remaining 0.967-1.5 s tail is idle.</summary>
        internal const float Kar98KBoltCycleSeconds = 29f / 30f;

        internal static float ResolveWindowSeconds(
            float fireIntervalSeconds, float fireCycleSeconds, float[] mechanicalDelaySeconds)
        {
            float window = Math.Max(fireIntervalSeconds, Math.Max(0f, fireCycleSeconds));
            if (mechanicalDelaySeconds != null)
                for (int i = 0; i < mechanicalDelaySeconds.Length; i++)
                    window = Math.Max(window, mechanicalDelaySeconds[i]);
            return window;
        }

        internal static float NextFireTime(float nextFireTime, float now, float windowSeconds)
        {
            return Math.Max(nextFireTime, now + Math.Max(0f, windowSeconds));
        }

        internal static bool CanFire(float now, float nextFireTime) => now >= nextFireTime;

        /// <summary>Seconds a refire fades an earlier shot's still-playing mechanical or
        /// follow-through voice over (#680 D15): short enough that the next shot's cycle is never
        /// heard over the previous one, long enough not to click.</summary>
        internal const float RefireFadeSeconds = 0.08f;

        /// <summary>A slot's refire hold (#680 D15): the seconds after its own shot before a refire
        /// may start fading that voice. Zero for a missing, negative or out-of-range entry.</summary>
        internal static float RefireHoldSeconds(float[] holdSeconds, int slot) =>
            holdSeconds != null && slot >= 0 && slot < holdSeconds.Length ? Math.Max(0f, holdSeconds[slot]) : 0f;

        /// <summary>Seconds from the refire until an earlier shot's voice starts fading: zero once
        /// its hold has passed, else the rest of the hold. <paramref name="sinceShotSeconds"/> is the
        /// time from that voice's own shot to the refire.</summary>
        internal static float RefireFadeDelaySeconds(float holdSeconds, float sinceShotSeconds) =>
            Math.Max(0f, holdSeconds - sinceShotSeconds);

        /// <summary>Whether a refire cancels an earlier shot's cue still waiting for its delay: one
        /// that is not due yet never plays. A cue already due plays and then fades like any voice.</summary>
        internal static bool RefireCancelsPendingCue(float sinceShotSeconds, float cueDelaySeconds) =>
            sinceShotSeconds < cueDelaySeconds;

        /// <summary>The fading voice's gain, <paramref name="sinceFadeStartSeconds"/> into its fade:
        /// 1 before it starts, a linear ramp to 0 over <see cref="RefireFadeSeconds"/>, then 0.</summary>
        internal static float RefireFadeGain(float sinceFadeStartSeconds) =>
            sinceFadeStartSeconds <= 0f ? 1f
            : sinceFadeStartSeconds >= RefireFadeSeconds ? 0f
            : 1f - sinceFadeStartSeconds / RefireFadeSeconds;
    }
}
