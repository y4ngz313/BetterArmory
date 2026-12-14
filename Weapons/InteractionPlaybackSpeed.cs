using System;
using Y4NGZInteractions.InteractionAnimationApi;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Scale only the animation session that owns the reload.</summary>
    internal static class InteractionPlaybackSpeed
    {
        /// <summary>Set the session presenter's playback speed. False when the handle is empty or the API refused it.</summary>
        internal static bool TrySet(InteractionAnimationHandle handle, float speed)
        {
            if (!handle.IsValid)
                return false;

            try
            {
                return LCInteractionAnimationAPI.TrySetInteractionPlaybackSpeed(handle, speed);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("[Y4NGZWeapons] interaction playback speed failed safely: " + e.Message);
                return false;
            }
        }
    }
}
