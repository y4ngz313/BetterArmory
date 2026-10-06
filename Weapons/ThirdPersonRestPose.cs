namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// One third-person session's rest-pose clock (#474, Lawson's 2026-09-28 decision 2: third
    /// person only, 4 s, config-exposed). Kept free of Unity so the rule can be checked outside the
    /// game (<c>verification/ArmoryPresentationChecks</c>); <c>WeaponThirdPersonAnimation</c>
    /// supplies the clock (<c>Time.time</c>), the session facts and the animator writes.
    /// </summary>
    internal sealed class ThirdPersonRestPose
    {
        internal const float DefaultDelaySeconds = 4f;

        internal ThirdPersonRestPose(float now)
        {
            LastActivity = now;
        }

        /// <summary>Session start, or the last shot, reload start or reload end.</summary>
        internal float LastActivity { get; private set; }

        /// <summary>The rest pose has been requested for this idle spell.</summary>
        internal bool Lowered { get; private set; }

        /// <summary>Restart the idle clock.</summary>
        /// <returns>True when the weapon was lowered and the caller must now raise it — before it
        /// sets any action trigger, so the action's return to Hold cannot drop back into Rest.</returns>
        internal bool MarkActivity(float now)
        {
            LastActivity = now;
            if (!Lowered)
                return false;
            Lowered = false;
            return true;
        }

        /// <summary>True exactly once per idle spell, when the weapon should be lowered now.</summary>
        internal bool TryLower(
            float now,
            float delaySeconds,
            bool calibrated,
            bool reloading,
            bool continuousFiring)
        {
            if (Lowered ||
                !ShouldLower(now, LastActivity, delaySeconds, calibrated, reloading, continuousFiring))
            {
                return false;
            }

            Lowered = true;
            return true;
        }

        /// <param name="delaySeconds">Idle time before lowering; zero or less disables the rest pose.</param>
        /// <param name="calibrated">The visual carrier has cached its grip from the Hold frame.
        /// Lowering first would cache the lowered frame as the grip.</param>
        /// <param name="reloading">A reload is in progress; its clip may outlast the idle delay.</param>
        /// <param name="continuousFiring">A stream weapon is firing; a held trigger is activity even
        /// though no new edge arrives.</param>
        internal static bool ShouldLower(
            float now,
            float lastActivity,
            float delaySeconds,
            bool calibrated,
            bool reloading,
            bool continuousFiring)
        {
            if (delaySeconds <= 0f || !calibrated || reloading || continuousFiring)
                return false;
            return now - lastActivity >= delaySeconds;
        }
    }
}
