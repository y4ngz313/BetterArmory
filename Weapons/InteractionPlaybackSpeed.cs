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
        private const string MethodName = "TrySetInteractionPlaybackSpeed";

        private static bool _resolved;
        private static Func<InteractionAnimationHandle, float, bool> _setSpeed;

        /// <summary>True when this Interactions build can change a session's playback speed.</summary>
        internal static bool Available
        {
            get
            {
                Resolve();
                return _setSpeed != null;
            }
        }

        /// <summary>Set the session presenter's playback speed. False when the call is absent,
        /// the handle is empty, or the API refused it.</summary>
        internal static bool TrySet(InteractionAnimationHandle handle, float speed)
        {
            Resolve();
            if (_setSpeed == null || !handle.IsValid)
                return false;

            try
            {
                return _setSpeed(handle, speed);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("[Y4NGZWeapons] interaction playback speed failed safely: " + e.Message);
                return false;
            }
        }

        private static void Resolve()
        {
            if (_resolved)
                return;
            _resolved = true;

            try
            {
                MethodInfo method = typeof(LCInteractionAnimationAPI).GetMethod(
                    MethodName,
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    new[] { typeof(InteractionAnimationHandle), typeof(float) },
                    null);
                if (method == null || method.ReturnType != typeof(bool))
                    return;

                _setSpeed = (Func<InteractionAnimationHandle, float, bool>)Delegate.CreateDelegate(
                    typeof(Func<InteractionAnimationHandle, float, bool>), method, throwOnBindFailure: false);
            }
            catch
            {
                _setSpeed = null;
            }
        }
    }
}
