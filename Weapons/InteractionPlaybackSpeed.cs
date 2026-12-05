using System;
using System.Reflection;
using Y4NGZInteractions.InteractionAnimationApi;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Presence-checked lookup for an interaction playback-speed call that the Interactions API
    /// does not ship yet (#443; requested in y4ngz313/Y4NGZInteractions#46).
    ///
    /// Sleight of Hand shortens a reload's gameplay and audio beats, and the arms and third-person
    /// body clips have to play faster to keep up. <see cref="LCInteractionAnimationAPI"/> exposes
    /// triggers and parameters but no playback speed, so this looks for a public static
    /// <c>TrySetInteractionPlaybackSpeed(InteractionAnimationHandle, float)</c> returning
    /// <c>bool</c> and calls it when an Interactions build provides one. With the current build it
    /// is absent and every call is a silent no-op: gameplay and audio follow the scaled reload
    /// while the arms keep their authored pace.
    /// </summary>
    internal static class InteractionPlaybackSpeed
    {
        /// <summary>True when this Interactions build can change a session's playback speed.</summary>
        internal static bool Available => true;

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
