#nullable enable annotations

using System;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The throwables the reserve-throw key can launch (#543). The member order IS the cycle order
    /// of the Switch Throwable control, and the values are persisted in the reserve file
    /// (<c>AmmoReserveData.activeThrowable</c>), so a member is only ever appended, never
    /// renumbered.
    /// </summary>
    internal enum ThrowableKind
    {
        Grenade = 0,
        Molotov = 1,
        Flare = 2,
        CryoGrenade = 3,
    }

    /// <summary>
    /// The selection rules for the active throwable (#543), kept free of Unity, Netcode and BepInEx
    /// so a console check can link this file on its own. Every reserve read goes through the
    /// caller's <c>reserveOf</c>, which answers the local reserve for one kind.
    /// </summary>
    internal static class ThrowableSelectorModel
    {
        /// <summary>Number of <see cref="ThrowableKind"/> members: the last one plus one.</summary>
        internal const int KindCount = (int)ThrowableKind.CryoGrenade + 1;

        /// <summary>
        /// The kind the throw key should use: <paramref name="current"/> while it has a reserve,
        /// otherwise the next kind after it in cycle order that has one, otherwise
        /// <paramref name="current"/> (nothing to throw, so the choice is kept).
        /// </summary>
        internal static ThrowableKind Normalize(ThrowableKind current, Func<ThrowableKind, int> reserveOf)
        {
            if (reserveOf == null)
                throw new ArgumentNullException(nameof(reserveOf));

            current = Canonical(current);
            if (reserveOf(current) > 0)
                return current;

            return TryFindNextWithReserve(current, reserveOf, out ThrowableKind next) ? next : current;
        }

        /// <summary>
        /// The explicit switch: the next kind after <paramref name="current"/> in cycle order that
        /// has a reserve, skipping <paramref name="current"/> itself; <paramref name="current"/>
        /// when no other kind has one.
        /// </summary>
        internal static ThrowableKind Next(ThrowableKind current, Func<ThrowableKind, int> reserveOf)
        {
            if (reserveOf == null)
                throw new ArgumentNullException(nameof(reserveOf));

            current = Canonical(current);
            return TryFindNextWithReserve(current, reserveOf, out ThrowableKind next) ? next : current;
        }

        /// <summary>
        /// One selector pass: <see cref="Normalize"/> the persisted <paramref name="stored"/> kind,
        /// then, when <paramref name="switchAllowed"/> (the Switch Throwable press passed its input
        /// gates), <see cref="Next"/>. <paramref name="manualChange"/> is true only when that Next
        /// step moved off the normalised kind: the HUD's swap sound and flash fire from it, so an
        /// auto-advance off an empty kind or a press with nothing else to switch to stays silent.
        /// </summary>
        internal static void Resolve(
            ThrowableKind stored,
            bool switchAllowed,
            Func<ThrowableKind, int> reserveOf,
            out ThrowableKind active,
            out bool manualChange)
        {
            ThrowableKind normalized = Normalize(stored, reserveOf);
            active = switchAllowed ? Next(normalized, reserveOf) : normalized;
            manualChange = active != normalized;
        }

        /// <summary>Whether any throwable has a reserve.</summary>
        internal static bool AnyAvailable(Func<ThrowableKind, int> reserveOf)
        {
            if (reserveOf == null)
                throw new ArgumentNullException(nameof(reserveOf));

            for (int i = 0; i < KindCount; i++)
            {
                if (reserveOf((ThrowableKind)i) > 0)
                    return true;
            }

            return false;
        }

        /// <summary>The persisted form of <paramref name="kind"/>. An unknown kind stores as Grenade.</summary>
        internal static int Encode(ThrowableKind kind) => (int)Canonical(kind);

        /// <summary>
        /// The kind a persisted value names. Anything unknown or out of range — a file edited by
        /// hand, or written by a later version with more kinds — reads as Grenade.
        /// </summary>
        internal static ThrowableKind Decode(int stored) =>
            stored >= 0 && stored < KindCount ? (ThrowableKind)stored : ThrowableKind.Grenade;

        /// <summary>The HUD name of a kind: "GRENADE", "MOLOTOV", "FLARE", or "CRYO GRENADE".</summary>
        internal static string HudLabel(ThrowableKind kind)
        {
            switch (Canonical(kind))
            {
                case ThrowableKind.Molotov:
                    return "MOLOTOV";
                case ThrowableKind.Flare:
                    return "FLARE";
                case ThrowableKind.CryoGrenade:
                    return "CRYO GRENADE";
                default:
                    return "GRENADE";
            }
        }

        /// <summary>The bracketed, resolved key. Null or blank means no key is bound,
        /// never a request to substitute a configured or default key.</summary>
        internal static string FormatKeyBadge(string? keyLabel) =>
            "[" + (string.IsNullOrWhiteSpace(keyLabel) ? "Unbound" : keyLabel) + "]";

        /// <summary>
        /// Whether the throwable widget does anything at all this tick. Never while its config
        /// switch is off; otherwise while any throwable has a reserve, or while
        /// <paramref name="fadeVisible"/> says the fade-out after the last one is still running.
        /// </summary>
        internal static bool WidgetShouldRun(bool configEnabled, bool anyReserve, bool fadeVisible) =>
            configEnabled && (anyReserve || fadeVisible);

        /// <summary>
        /// The count the throwable widget shows: while a throwable is in hand, its kind's reserve
        /// plus the one in hand; otherwise the last active kind's reserve.
        /// </summary>
        internal static int WidgetCount(bool held, int heldKindReserve, int lastActiveReserve) =>
            held ? heldKindReserve + 1 : lastActiveReserve;

        private static ThrowableKind Canonical(ThrowableKind kind) =>
            (int)kind >= 0 && (int)kind < KindCount ? kind : ThrowableKind.Grenade;

        private static bool TryFindNextWithReserve(
            ThrowableKind current,
            Func<ThrowableKind, int> reserveOf,
            out ThrowableKind next)
        {
            int start = (int)current;
            for (int step = 1; step < KindCount; step++)
            {
                var candidate = (ThrowableKind)((start + step) % KindCount);
                if (reserveOf(candidate) > 0)
                {
                    next = candidate;
                    return true;
                }
            }

            next = current;
            return false;
        }
    }

    /// <summary>
    /// The throwable widget's fade (#543), free of Unity so the console check covers it. Each frame
    /// <see cref="Step"/> eases <see cref="Alpha"/> toward 1 while a throwable has a reserve and
    /// toward 0 once none has, over <see cref="FadeSeconds"/> either way, starting from wherever it
    /// is (a pickup mid fade-out turns it straight back). Gameplay UI that is not visible (pause or
    /// quick menu, dead player, hidden HUD) drops it to 0 in that one step.
    /// </summary>
    internal sealed class ThrowableWidgetFade
    {
        /// <summary>Seconds a full fade in or out takes.</summary>
        internal const float FadeSeconds = 0.35f;

        // Float steps that should land exactly on 0 or 1 can stop a hair short of it; within this
        // of an end the alpha snaps there, so "faded out" is a plain zero test.
        private const float SnapEpsilon = 0.0001f;

        /// <summary>Opacity from 0 to 1.</summary>
        internal float Alpha { get; private set; }

        /// <summary>Whether anything is drawn: the root is inactive exactly when this is false.</summary>
        internal bool Visible => Alpha > 0f;

        internal void Step(bool hasReserve, bool gameplayVisible, float unscaledDt)
        {
            if (!gameplayVisible)
            {
                Alpha = 0f;
                return;
            }

            float delta = unscaledDt > 0f ? unscaledDt / FadeSeconds : 0f;
            float alpha = hasReserve ? Alpha + delta : Alpha - delta;
            if (alpha >= 1f - SnapEpsilon)
                alpha = 1f;
            else if (alpha <= SnapEpsilon)
                alpha = 0f;
            Alpha = alpha;
        }

        /// <summary>Back to fully hidden, for a widget that is hidden outright.</summary>
        internal void Reset() => Alpha = 0f;
    }
}
