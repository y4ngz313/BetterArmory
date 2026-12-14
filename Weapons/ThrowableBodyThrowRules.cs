namespace Y4NGZUpgrades.Weapons
{
    /// <summary>The body throw a release plays (#675 W8-T).</summary>
    internal enum ThrowableBodyRelease
    {
        /// <summary>The throwable's third-person pack fires its Throw trigger.</summary>
        Pack,
        /// <summary>Vanilla PullGrenadePin with no prop: the pack is missing, or its session did
        /// not start or died before the release.</summary>
        Vanilla,
    }

    /// <summary>Which hand the local thrower's projectile leaves from (#675 W8-T).</summary>
    internal enum ThrowReleaseHand
    {
        /// <summary>The first-person arms' hand.R: the arms are the visible rig.</summary>
        FirstPersonArms,
        /// <summary>The body's hand.R, the one the third-person pack's prop is mounted on: the
        /// first-person arms are hidden (DebugTools third person).</summary>
        Body,
    }

    /// <summary>
    /// The pure timing and fallback decisions of the body-level hand throw (#675 W8-T): what the
    /// remote observers see, and the thrower in DebugTools third person. Unity-free, so
    /// verification/ThrowableSelectorChecks runs it. Frame numbers are the builders'
    /// (tools/unity-thirdperson/&lt;throwable&gt;/&lt;throwable&gt;-tp-keys.json, 30 fps) and the
    /// TP static suite pins the release frame.
    /// </summary>
    internal static class ThrowableBodyThrowRules
    {
        // The road flare borrows the lighter hand and the looping ready pose.
        // Only motion is shared. The original kind still owns cost, sound and release.
        internal static bool UsesLighter(ThrowableKind kind) =>
            kind == ThrowableKind.Molotov || kind == ThrowableKind.Flare;

        internal const float FrameRate = 30f;

        /// <summary>The Throw frame the throwable leaves the hand, counted from the trigger.</summary>
        internal const int ReleaseFrame = 2;

        /// <summary>The Throw clip's last frame (21 frames, both packs).</summary>
        internal const int ThrowLastFrame = 20;

        internal const float ReleaseHideSeconds = ReleaseFrame / FrameRate;
        internal const float ThrowClipSeconds = ThrowLastFrame / FrameRate;

        /// <summary>A remote thrower's pack start is retried this long after the stow while the body
        /// is busy; past it the release plays vanilla.</summary>
        internal const float RemoteStartWindowSeconds = 0.8f;

        internal static ThrowableBodyRelease ReleasePath(bool packLive) =>
            packLive ? ThrowableBodyRelease.Pack : ThrowableBodyRelease.Vanilla;

        /// <summary>How long a released body throw plays before the stowed item comes back: the
        /// pack's Throw, or the vanilla emote's own <paramref name="vanillaRestoreSeconds"/>.</summary>
        internal static float RestoreSeconds(ThrowableBodyRelease path, float vanillaRestoreSeconds) =>
            path == ThrowableBodyRelease.Pack ? ThrowClipSeconds : vanillaRestoreSeconds;

        /// <summary>The thrown prop is in the hand until the Throw's release frame.</summary>
        internal static bool ShowsThrowable(bool released, float secondsSinceRelease) =>
            !released || secondsSinceRelease < ReleaseHideSeconds;

        /// <summary>Stop retrying a busy body: the release will play vanilla.</summary>
        internal static bool GivesUpStart(float secondsSinceStow) =>
            secondsSinceStow >= RemoteStartWindowSeconds;

        /// <summary>The release reads the visible rig's hand: the body's while
        /// <c>ArmVisibilityOwner</c> hides the vanilla first-person arms, else the arms'.</summary>
        internal static ThrowReleaseHand ReleaseHandFor(in ArmVisibilityDecision decision) =>
            decision.VanillaFirstPersonArms == ArmOverride.Hide
                ? ThrowReleaseHand.Body
                : ThrowReleaseHand.FirstPersonArms;

        /// <summary>The local thrower's body fires its Throw <see cref="ReleaseHideSeconds"/> before
        /// the hold machine's release, so the Throw's release frame (the prop leaving the hand)
        /// lands on the release and the projectile leaves from where the hand is.</summary>
        internal static bool FiresThrowAhead(ThrowHoldPhase phase, float clipTime, float releaseTime) =>
            phase == ThrowHoldPhase.Releasing && releaseTime - clipTime <= ReleaseHideSeconds;
    }
}
