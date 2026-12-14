using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Hold-to-throw rules for both throwables (#543), kept free of Unity, Netcode and BepInEx so a
    /// console check can link this file (with <see cref="MolotovRules"/>) on its own. The throw key
    /// winds the throw up to the clip's ready pose, which stays pinned until key-up.
    /// The grenade's timing comes
    /// from its manifest's top-level keys (<see cref="ResolveManifestTiming"/>); the molotov's from
    /// its three first-person clips (<see cref="TryReadFirstPersonClips"/>,
    /// <see cref="TryResolveClipTiming"/>). The manifest helpers read and rewrite the throw
    /// manifests' text by exact quoted key, leaving every other byte as is.
    /// </summary>
    internal static class ThrowHoldRules
    {
        /// <summary>The held item is put away for this long before the throw clip starts.</summary>
        internal const float StowSeconds = 0.28f;
        /// <summary>Release to the end of the throw for a clip that ends sooner.</summary>
        internal const float RestoreAfterReleaseSeconds = 0.80f;
        /// <summary>While pinned, renew the same throw before its bounded leases expire.</summary>
        internal const float RenewalSeconds = 4f;
        /// <summary>A manifest without a usable <c>readyTime</c> holds this far before its release.</summary>
        internal const float ReadyFallbackLeadSeconds = 0.05f;
        /// <summary>The clip end is kept within this of the release, so a long clip cannot stretch the throw.</summary>
        internal const float MaxFollowThroughSeconds = 1.5f;
        /// <summary>The library's exit fade gets this long past the clip end before the throw ends.</summary>
        internal const float ExitGraceSeconds = 0.1f;
        /// <summary>Janitor slack over the longest throw, for a hitching frame.</summary>
        internal const float ThrowDeadlineMarginSeconds = 1.5f;
        /// <summary>Host ticket slack over the latest release, for latency.</summary>
        internal const float TicketSlackSeconds = 1.5f;
        /// <summary>The vanilla PullGrenadePin upper-body emote a remote observer sees at the release.</summary>
        internal const float VanillaThrowSeconds = 1.16f;
        /// <summary>The molotov Draw's authored lid flick and lighter flame, before rag ignition.</summary>
        internal const float MolotovLighterSeconds = 0.4f;

        // These budgets apply from the start or most recent renewal. A dead routine can no
        // longer renew, so losing an owner leaves a bounded ticket and a bounded stow.
        internal const float TicketLifetimeSeconds =
            StowSeconds + MolotovRules.MaxReleaseSeconds + RenewalSeconds + TicketSlackSeconds;
        internal const float MaxLocalThrowSeconds =
            StowSeconds + (MolotovRules.MaxReleaseSeconds + MaxFollowThroughSeconds + ExitGraceSeconds) +
            RenewalSeconds + ThrowDeadlineMarginSeconds;

        // One monotonically increasing throw ID per owner each round. A repeated Start can
        // extend the live throw only. A completed, expired or superseded ID stays spent.
        internal static bool AcceptStartId(uint incoming, uint previous, bool sameLiveThrow) =>
            incoming != 0 && (previous == 0 || (incoming == previous
                ? sameLiveThrow
                : unchecked((int)(incoming - previous)) > 0));

        /// <summary>A remote observer stops waiting for a release once the host's ticket could no
        /// longer accept one and the release message has had time to arrive.</summary>
        internal const float RemotePresentationTimeoutSeconds =
            TicketLifetimeSeconds + RestoreAfterReleaseSeconds;

        /// <summary>A remote observer keeps the item stowed this long after the release, so it does
        /// not reappear during the vanilla emote.</summary>
        internal const float RemoteRestoreSeconds =
            VanillaThrowSeconds > RestoreAfterReleaseSeconds ? VanillaThrowSeconds : RestoreAfterReleaseSeconds;

        /// <summary>The stow's own backstop. It must outlast both the local throw
        /// (<see cref="MaxLocalThrowSeconds"/>) and the remote presentation (its release wait plus
        /// <see cref="RemoteRestoreSeconds"/>) with about a second to spare for hitching frames, or
        /// it hands the item back while a throw still owns the hands.</summary>
        internal const float StowTimeoutSeconds = 14f;

        private const string NumberPattern = @"-?[0-9]+(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?";
        private const string FirstPersonClipsKey = "firstPersonClips";

        private static readonly Regex DurationValue = new Regex(
            "(\"durationSeconds\"\\s*:\\s*)" + NumberPattern,
            RegexOptions.CultureInvariant);

        private static readonly Regex PropReleaseValue = new Regex(
            "(\"releaseSeconds\"\\s*:\\s*)" + NumberPattern,
            RegexOptions.CultureInvariant);

        /// <summary>The timing without a manifest, which the vanilla stand-in throw runs on.</summary>
        internal static ThrowTiming DefaultTiming()
        {
            return ResolveTiming(float.NaN, float.NaN, float.NaN, float.NaN);
        }

        /// <summary>Vanilla stand-in motion keeps its timing; only the molotov draw audio has
        /// separate lighter and rag beats when the authored clips are unavailable.</summary>
        internal static ThrowTiming MolotovFallbackTiming()
        {
            ThrowTiming motion = DefaultTiming();
            float ignite = Math.Min(MolotovRules.IgniteSeconds, motion.Ready);
            return new ThrowTiming(motion.Release, motion.Ready, ignite, motion.ClipEnd,
                Math.Min(MolotovLighterSeconds, ignite));
        }

        /// <summary>
        /// One clip's timing from raw manifest values (NaN = absent). The release is clamped by
        /// <see cref="MolotovRules.ClampReleaseSeconds"/>; the ready pose must lie before it (else
        /// <see cref="ReadyFallbackLeadSeconds"/> ahead of it); the ignite is pulled back to the
        /// ready pose; the clip end lies between the release and
        /// <see cref="MaxFollowThroughSeconds"/> past it.
        /// </summary>
        internal static ThrowTiming ResolveTiming(float rawRelease, float rawReady, float rawIgnite, float rawDuration)
        {
            float release = MolotovRules.ClampReleaseSeconds(rawRelease);
            float ready = IsFinite(rawReady) && rawReady > 0f && rawReady < release
                ? rawReady
                : Math.Max(0f, release - ReadyFallbackLeadSeconds);
            float ignite = IsFinite(rawIgnite) && rawIgnite > 0f ? Math.Min(rawIgnite, ready) : 0f;
            float clipEnd = IsFinite(rawDuration) && rawDuration >= release
                ? rawDuration
                : release + RestoreAfterReleaseSeconds;
            clipEnd = Math.Min(clipEnd, release + MaxFollowThroughSeconds);
            return new ThrowTiming(release, ready, ignite, clipEnd, 0f);
        }

        /// <summary>
        /// The grenade manifest's timing from its top-level keys: <c>release</c> when positive, else
        /// the first <c>releaseSeconds</c> (the prop's); <c>readyTime</c>, <c>ignite</c> and
        /// <c>durationSeconds</c> by first occurrence. A null text gives the defaults.
        /// </summary>
        internal static ThrowTiming ResolveManifestTiming(string json)
        {
            float release = TryReadNumber(json, "release", out float topLevel) && topLevel > 0f
                ? topLevel
                : (TryReadNumber(json, "releaseSeconds", out float prop) ? prop : float.NaN);
            return ResolveTiming(
                release,
                TryReadNumber(json, "readyTime", out float ready) ? ready : float.NaN,
                TryReadNumber(json, "ignite", out float ignite) ? ignite : float.NaN,
                TryReadNumber(json, "durationSeconds", out float duration) ? duration : float.NaN);
        }

        /// <summary>
        /// The molotov manifest's <c>firstPersonClips</c> block: the <c>draw</c>, <c>hold</c> and
        /// <c>throw</c> clip names (non-empty strings) and <c>throwReleaseSeconds</c> (finite,
        /// positive), the release second inside the Throw clip. False with the first missing or
        /// invalid key, dotted from the block (<c>firstPersonClips</c> when the block is absent).
        /// </summary>
        internal static bool TryReadFirstPersonClips(string json, out FirstPersonClipSet clips, out string missingKey)
        {
            clips = default;
            if (!TryGetObjectText(json, FirstPersonClipsKey, out string block))
            {
                missingKey = FirstPersonClipsKey;
                return false;
            }

            if (!TryReadClipName(block, "draw", out string draw, out missingKey) ||
                !TryReadClipName(block, "hold", out string hold, out missingKey) ||
                !TryReadClipName(block, "throw", out string throwClip, out missingKey))
            {
                return false;
            }

            if (!TryReadNumber(block, "throwReleaseSeconds", out float release) || !IsPositiveFinite(release))
            {
                missingKey = FirstPersonClipsKey + ".throwReleaseSeconds";
                return false;
            }

            missingKey = null;
            clips = new FirstPersonClipSet(draw, hold, throwClip, release);
            return true;
        }

        /// <summary>
        /// The molotov's timing from its clips: the ready pose at the Draw's end, the release
        /// <paramref name="throwReleaseSeconds"/> into the Throw, the clip end at the Throw's end and
        /// the ignite no later than the ready pose. Every input must be finite and positive, the
        /// release must lie inside the Throw and no later than <see cref="MolotovRules.MaxReleaseSeconds"/>
        /// (the host ticket is built on that bound); otherwise false. The clip end is kept within
        /// <see cref="MaxFollowThroughSeconds"/> of the release, as in <see cref="ResolveTiming"/>.
        /// </summary>
        internal static bool TryResolveClipTiming(
            float drawSeconds,
            float throwSeconds,
            float throwReleaseSeconds,
            float igniteSeconds,
            out ThrowTiming timing)
        {
            timing = default;
            if (!IsPositiveFinite(drawSeconds) ||
                !IsPositiveFinite(throwSeconds) ||
                !IsPositiveFinite(throwReleaseSeconds) ||
                !IsPositiveFinite(igniteSeconds) ||
                !(throwReleaseSeconds < throwSeconds))
            {
                return false;
            }

            float release = drawSeconds + throwReleaseSeconds;
            if (!(release <= MolotovRules.MaxReleaseSeconds))
                return false;

            float clipEnd = Math.Min(drawSeconds + throwSeconds, release + MaxFollowThroughSeconds);
            float ignite = Math.Min(igniteSeconds, drawSeconds);
            timing = new ThrowTiming(release, drawSeconds, ignite, clipEnd, Math.Min(MolotovLighterSeconds, ignite));
            return true;
        }

        /// <summary>
        /// True on the tick a throw leaves its hold decision, the moment the molotov's Throw trigger
        /// goes: the tick of <see cref="ThrowHoldEvents.ExitHold"/> (key up), or for a tap
        /// any tick after the clip has started with the key let go (the Draw then runs to its end
        /// before the Throw plays). The caller sends the trigger on the first such tick only.
        /// </summary>
        internal static bool LeavesHoldDecision(ThrowHoldEvents events, in ThrowHoldMachine machine)
        {
            if ((events & ThrowHoldEvents.ExitHold) != 0)
                return true;
            ThrowHoldPhase phase = machine.Phase;
            return machine.KeyReleased &&
                phase != ThrowHoldPhase.Stowing &&
                phase != ThrowHoldPhase.Holding &&
                phase != ThrowHoldPhase.Cancelled;
        }

        /// <summary>Clip time at which a released throw is over: the restore after the release or
        /// the exit fade after the clip end, whichever is later.</summary>
        internal static float FinishSeconds(in ThrowTiming t)
        {
            return Math.Max(t.Release + RestoreAfterReleaseSeconds, t.ClipEnd + ExitGraceSeconds);
        }

        /// <summary>The janitor's budget for one local throw: the stow, the clip to its finish, a
        /// renewal interval and slack.</summary>
        internal static float LocalDeadlineSeconds(in ThrowTiming t)
        {
            return StowSeconds + FinishSeconds(t) + RenewalSeconds + ThrowDeadlineMarginSeconds;
        }

        /// <summary>The reticle shows from the throw's start until the release.</summary>
        internal static bool ShowsReticle(ThrowHoldPhase phase)
        {
            return phase == ThrowHoldPhase.Stowing ||
                phase == ThrowHoldPhase.WindUp ||
                phase == ThrowHoldPhase.Holding ||
                phase == ThrowHoldPhase.Releasing;
        }

        /// <summary>The first <paramref name="key"/>'s numeric value (invariant culture). False when
        /// the key is absent or its first occurrence is not a number.</summary>
        internal static bool TryReadNumber(string json, string key, out float value)
        {
            value = 0f;
            if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(key))
                return false;

            Match match = Regex.Match(
                json,
                KeyPattern(key) + "(?<v>" + NumberPattern + ")?",
                RegexOptions.CultureInvariant);
            return match.Success &&
                match.Groups["v"].Success &&
                float.TryParse(match.Groups["v"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        /// <summary>The first <paramref name="key"/>'s string value. False when the key is absent or
        /// its first occurrence is not a plain string (escape sequences are not decoded).</summary>
        internal static bool TryReadString(string json, string key, out string value)
        {
            value = null;
            if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(key))
                return false;

            Match match = Regex.Match(
                json,
                KeyPattern(key) + "(?:\"(?<v>[^\"\\\\]*)\")?",
                RegexOptions.CultureInvariant);
            if (!match.Success || !match.Groups["v"].Success)
                return false;
            value = match.Groups["v"].Value;
            return true;
        }

        /// <summary>
        /// <see cref="TryReadString"/> inside the first <paramref name="objectKey"/> object only. The
        /// molotov manifest names its lighter's <c>prefabName</c> before the hand prop's, so the
        /// prop's name must be read inside <c>"prop"</c>.
        /// </summary>
        internal static bool TryReadObjectString(string json, string objectKey, string key, out string value)
        {
            value = null;
            return TryGetObjectText(json, objectKey, out string block) && TryReadString(block, key, out value);
        }

        // A zero duration is an explicitly stopped interaction. Both the clip and the hand
        // prop follow the throw clock, including interruptions, irrespective of time held.
        internal static string RewriteManifestForHold(string json)
        {
            if (string.IsNullOrEmpty(json))
                return json;

            string rewritten = DurationValue.IsMatch(json)
                ? DurationValue.Replace(json, match => match.Groups[1].Value + "0", 1)
                : InsertFirstKey(json, "\"durationSeconds\": 0");
            return PropReleaseValue.Replace(rewritten, match => match.Groups[1].Value + "0");
        }

        // For a hotbar throw the incoming arm layer starts below the viewport. Crossfade
        // from the equipped hands through those frames. End before the lighter cue.
        internal const float HeldDrawSeconds = 0.36f;
        // On an FP controller swap the live rig's wrist sweeps up and out during
        // the first three 30 Hz frames. Start easing after those poses have passed.
        private const float WristSettleSeconds = 0.10f;

        internal static float HeldDrawWeight(float elapsed, bool firstPerson)
        {
            float start = firstPerson ? WristSettleSeconds : 0f;
            float t = Math.Max(0f, Math.Min(1f, (elapsed - start) / (HeldDrawSeconds - start)));
            return t * t * (3f - 2f * t);
        }

        internal static string HeldInteractionId(string id) => id + ".held";

        internal static string RewriteHeldDraw(string holdJson, string id)
        {
            string held = holdJson.Replace("\"" + id + "\"", "\"" + HeldInteractionId(id) + "\"");
            return Regex.Replace(held, "(" + KeyPattern("enterLayerFadeSeconds") + ")" + NumberPattern,
                match => match.Groups[1].Value + HeldDrawSeconds.ToString(CultureInfo.InvariantCulture),
                RegexOptions.CultureInvariant);
        }

        // `member` right after the root object's opening brace, with a comma unless the object is
        // empty; the text unchanged when it is not an object.
        private static string InsertFirstKey(string json, string member)
        {
            int open = 0;
            while (open < json.Length && char.IsWhiteSpace(json[open]))
                open++;
            if (open >= json.Length || json[open] != '{')
                return json;

            int next = open + 1;
            while (next < json.Length && char.IsWhiteSpace(json[next]))
                next++;
            bool empty = next < json.Length && json[next] == '}';
            return json.Insert(open + 1, empty ? member : member + ", ");
        }

        private static bool TryReadClipName(string block, string key, out string name, out string missingKey)
        {
            if (TryReadString(block, key, out name) && name.Length > 0)
            {
                missingKey = null;
                return true;
            }
            missingKey = FirstPersonClipsKey + "." + key;
            return false;
        }

        // The first `objectKey` object's text, braces included.
        private static bool TryGetObjectText(string json, string objectKey, out string block)
        {
            block = null;
            if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(objectKey))
                return false;

            Match match = Regex.Match(json, KeyPattern(objectKey) + "\\{", RegexOptions.CultureInvariant);
            if (!match.Success)
                return false;
            int open = match.Index + match.Length - 1;
            int close = FindObjectEnd(json, open);
            if (close <= open)
                return false;
            block = json.Substring(open, close - open + 1);
            return true;
        }

        private static string KeyPattern(string key)
        {
            return "\"" + Regex.Escape(key) + "\"\\s*:\\s*";
        }

        // Index of the brace closing the object opened at `open`, skipping string contents; -1 if unclosed.
        private static int FindObjectEnd(string json, int open)
        {
            int depth = 0;
            bool inString = false;
            for (int i = open; i < json.Length; i++)
            {
                char c = json[i];
                if (inString)
                {
                    if (c == '\\')
                        i++;
                    else if (c == '"')
                        inString = false;
                    continue;
                }

                if (c == '"')
                    inString = true;
                else if (c == '{')
                    depth++;
                else if (c == '}' && --depth == 0)
                    return i;
            }

            return -1;
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        private static bool IsPositiveFinite(float value)
        {
            return IsFinite(value) && value > 0f;
        }
    }

    /// <summary>One throw clip's timing in seconds from the clip start.</summary>
    internal readonly struct ThrowTiming
    {
        /// <summary>The throwable leaves the hand.</summary>
        internal readonly float Release;
        /// <summary>The ready pose a held key stays at (the grenade pins its arms there, the molotov
        /// loops its Hold clip); always before <see cref="Release"/>.</summary>
        internal readonly float Ready;
        /// <summary>The arm sound (the molotov's rag lights); 0 = at the clip start.</summary>
        internal readonly float Ignite;
        /// <summary>The clip's end, where the library's exit fade begins.</summary>
        internal readonly float ClipEnd;
        /// <summary>The molotov lighter flick; 0 = no separate lighter cue.</summary>
        internal readonly float Lighter;

        internal ThrowTiming(float release, float ready, float ignite, float clipEnd, float lighter)
        {
            Release = release;
            Ready = ready;
            Ignite = ignite;
            ClipEnd = clipEnd;
            Lighter = lighter;
        }
    }

    /// <summary>The molotov's three first-person clips and the release second inside the Throw,
    /// from the manifest's <c>firstPersonClips</c> (#543).</summary>
    internal readonly struct FirstPersonClipSet
    {
        internal readonly string Draw;
        internal readonly string Hold;
        internal readonly string Throw;
        internal readonly float ThrowReleaseSeconds;

        internal FirstPersonClipSet(string draw, string hold, string throwClip, float throwReleaseSeconds)
        {
            Draw = draw;
            Hold = hold;
            Throw = throwClip;
            ThrowReleaseSeconds = throwReleaseSeconds;
        }
    }

    /// <summary>
    /// Owner-side requests awaiting a host Release or Cancel. An uncertain request survives
    /// animation cleanup without retaining a player, item or coroutine. Round reset clears it.
    /// </summary>
    internal sealed class ThrowReleaseReceipts
    {
        private readonly Dictionary<uint, (ulong player, byte kind, Action refund)> _pending =
            new Dictionary<uint, (ulong, byte, Action)>();

        internal void Request(uint id, ulong player, byte kind, Action refund) =>
            _pending.Add(id, (player, kind, refund));

        internal bool Resolve(uint id, ulong player, byte kind, bool accepted)
        {
            if (!_pending.TryGetValue(id, out var request) || request.player != player || request.kind != kind)
                return false;

            _pending.Remove(id);
            // The original debit stays reserved across animation cleanup. Only a definite
            // refusal or failed send gives it back. Hotbar requests have no refund.
            if (!accepted)
                request.refund?.Invoke();
            return true;
        }

        // An unanswered release may already have spawned on the host. Neither a round
        // boundary nor a disconnect is proof of rejection.
        internal void Clear() => _pending.Clear();
    }

    internal enum ThrowHoldPhase
    {
        Stowing,
        WindUp,
        Holding,
        Releasing,
        Released,
        Finished,
        Cancelled,
    }

    [Flags]
    internal enum ThrowHoldEvents
    {
        None = 0,
        ClipStart = 1 << 0,
        Ignite = 1 << 1,
        EnterHold = 1 << 2,
        ExitHold = 1 << 3,
        Release = 1 << 4,
        BeginExit = 1 << 5,
        Finish = 1 << 6,
        Lighter = 1 << 7,
        Renew = 1 << 8,
    }

    /// <summary>
    /// One throw's hold state, ticked once per frame. The clip clock runs while winding up and
    /// after the hold, and stands still while the ready pose is pinned. A key let go at any point
    /// is latched, so a tap during the stow throws without a hold. One large tick may cross several
    /// phases; it reports every event it crosses, in order.
    /// </summary>
    internal struct ThrowHoldMachine
    {
        internal ThrowHoldPhase Phase;
        internal float StowElapsed;
        internal float ClipTime;
        internal float HoldElapsed;
        internal bool KeyReleased;
        internal bool IgniteFired;
        internal bool LighterFired;
        internal bool ExitBegun;
        private float _sinceRenewal;

        internal static ThrowHoldMachine Start()
        {
            return new ThrowHoldMachine { Phase = ThrowHoldPhase.Stowing };
        }

        internal ThrowHoldEvents Tick(float dt, bool keyDown, in ThrowTiming t)
        {
            if (Phase == ThrowHoldPhase.Finished || Phase == ThrowHoldPhase.Cancelled)
                return ThrowHoldEvents.None;
            if (!(dt > 0f))
                dt = 0f;
            if (!keyDown)
                KeyReleased = true;

            ThrowHoldEvents events = ThrowHoldEvents.None;
            // The clip clock moves at most once per tick: not on the tick the clip starts (no carry
            // from the stow) and not on the tick a hold ends (the pinned pose resumes next frame).
            bool clipTicked = false;

            if (Phase == ThrowHoldPhase.Stowing)
            {
                StowElapsed += dt;
                if (StowElapsed < ThrowHoldRules.StowSeconds)
                    return events;
                Phase = ThrowHoldPhase.WindUp;
                ClipTime = 0f;
                clipTicked = true;
                events |= ThrowHoldEvents.ClipStart;
            }

            if (Phase == ThrowHoldPhase.WindUp)
            {
                if (!clipTicked)
                {
                    ClipTime += dt;
                    clipTicked = true;
                }
                if (!LighterFired && t.Lighter > 0f && ClipTime >= t.Lighter)
                {
                    LighterFired = true;
                    events |= ThrowHoldEvents.Lighter;
                }
                if (!IgniteFired && t.Ignite > 0f && ClipTime >= t.Ignite)
                {
                    IgniteFired = true;
                    events |= ThrowHoldEvents.Ignite;
                }
                if (ClipTime < t.Ready)
                    return events;
                if (!KeyReleased)
                {
                    Phase = ThrowHoldPhase.Holding;
                    return events | ThrowHoldEvents.EnterHold;
                }
                Phase = ThrowHoldPhase.Releasing;
            }
            else if (Phase == ThrowHoldPhase.Holding)
            {
                HoldElapsed += dt;
                if (!KeyReleased)
                {
                    _sinceRenewal += dt;
                    if (_sinceRenewal < ThrowHoldRules.RenewalSeconds)
                        return events;
                    _sinceRenewal = 0f;
                    return events | ThrowHoldEvents.Renew;
                }
                Phase = ThrowHoldPhase.Releasing;
                clipTicked = true;
                events |= ThrowHoldEvents.ExitHold;
            }

            if (Phase == ThrowHoldPhase.Releasing)
            {
                if (!clipTicked)
                {
                    ClipTime += dt;
                    clipTicked = true;
                }
                if (ClipTime < t.Release)
                    return events;
                Phase = ThrowHoldPhase.Released;
                events |= ThrowHoldEvents.Release;
            }

            if (Phase == ThrowHoldPhase.Released)
            {
                if (!clipTicked)
                    ClipTime += dt;
                if (!ExitBegun && ClipTime >= t.ClipEnd)
                {
                    ExitBegun = true;
                    events |= ThrowHoldEvents.BeginExit;
                }
                if (ClipTime >= ThrowHoldRules.FinishSeconds(t))
                {
                    Phase = ThrowHoldPhase.Finished;
                    events |= ThrowHoldEvents.Finish;
                }
            }

            return events;
        }

        /// <summary>Ends the throw before its release. False, and the phase kept, once the
        /// throwable is out of the hand (or the throw is already over).</summary>
        internal bool Cancel()
        {
            switch (Phase)
            {
                case ThrowHoldPhase.Stowing:
                case ThrowHoldPhase.WindUp:
                case ThrowHoldPhase.Holding:
                case ThrowHoldPhase.Releasing:
                    Phase = ThrowHoldPhase.Cancelled;
                    return true;
                default:
                    return false;
            }
        }
    }
}
