using System;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Which BloodVFX path a bleeding creature's chainsaw contact takes on this peer
    /// (#765 W9-D2, <see cref="ChainsawWoundRules.ResolveBloodRoute"/>).</summary>
    internal enum ChainsawBloodRoute : byte
    {
        /// <summary>No sustained blood: the creature does not bleed, or BloodVFX has neither the
        /// wound nor the stream API (absent, switched off, or too old).</summary>
        None = 0,
        /// <summary>The BloodVFX 1.1.4 creature stream (<c>_fxSprayTick</c>), the fallback.</summary>
        Stream = 1,
        /// <summary>The BloodVFX 1.1.5 creature wound: a bone-parented gush, a per-cut slash and a
        /// body mark (<c>_fxWoundTick</c>), preferred whenever it is bound.</summary>
        Wound = 2,
    }

    /// <summary>What one bleeding creature's contact event does to the saw's open wound
    /// (#765 W9-D2, <see cref="ChainsawWoundRules.ResolveWoundTick"/>).</summary>
    internal enum ChainsawWoundTick : byte
    {
        /// <summary>No wound is open on this side (none yet, or the last begin was refused): open
        /// one on this creature and place its body mark.</summary>
        Begin,
        /// <summary>The open wound is this creature's under this holder, on the same bone or one
        /// near it: pulse it (keep-alive, gush, per-cut slash).</summary>
        Pulse,
        /// <summary>Same creature and holder, but the cut moved to a bone farther than
        /// <see cref="ChainsawWoundRules.MoveDistanceMetres"/> from the open wound: end it and open
        /// a new one where the bar now is.</summary>
        Move,
        /// <summary>The open wound's creature no longer holds the cut: end it and open this one's.</summary>
        ReplaceEnemy,
        /// <summary>The saw has a new holder: end the old holder's wound and open the new one's.</summary>
        ReplaceHolder,
        /// <summary>Another creature's wound still holds the cut: leave it open; this creature
        /// gets one slash only.</summary>
        Keep,
        /// <summary>The event's creature is dead: draw nothing (the open wound's own end rule
        /// closes a dead creature's wound).</summary>
        Skip,
    }

    /// <summary>Why the saw's open wound ends this frame (#765 W9-D2,
    /// <see cref="ChainsawWoundRules.ResolveWoundEnd"/>), or <see cref="None"/>.</summary>
    internal enum ChainsawWoundEnd : byte
    {
        None,
        /// <summary>Its creature was destroyed or despawned, or the bone it rides is gone.</summary>
        EnemyGone,
        /// <summary>Its creature died.</summary>
        EnemyDead,
        /// <summary>The saw has another holder (or none).</summary>
        HolderChanged,
        /// <summary>The saw is out of hand: pocketed, dropped, or its holder dead.</summary>
        Unequipped,
        /// <summary>No contact event for this wound within <see cref="ChainsawWoundRules.LingerSeconds"/>.</summary>
        Expired,
        /// <summary>The rev this peer saw rise since the wound opened stopped: the holder let go of
        /// the trigger (#765 W11-A).</summary>
        Stopped,
        /// <summary>The host published this creature contact's release: its probe lost the creature
        /// or the trigger was let go (#765 W11-A, <see cref="ChainsawContactRules.ReleaseEnds"/>).</summary>
        Released,
    }

    /// <summary>
    /// What the presentation does with one contact event's tick (#765 W9-D2,
    /// <see cref="ChainsawWoundRules.PlanWoundEvent"/>), executed in this order: end the open wound
    /// first when <see cref="EndReason"/> is set, then pulse it, slash only, or open one (a refused
    /// open slashes instead and leaves the wound closed; a successful one places one body mark).
    /// All false and no reason is nothing at all. A value type with constant reasons, so a plan
    /// costs no allocation per cut.
    /// </summary>
    internal readonly struct ChainsawWoundStep
    {
        /// <summary>End the open wound with this BloodVFX reason before anything else; null keeps it.</summary>
        internal readonly string EndReason;
        /// <summary>Pulse the open wound (keep-alive, gush, per-cut slash) and stamp its event time.</summary>
        internal readonly bool Pulse;
        /// <summary>One slash on this event's creature, leaving the open wound as it is.</summary>
        internal readonly bool SlashOnly;
        /// <summary>Open a wound on this event's creature and bone.</summary>
        internal readonly bool Open;

        internal ChainsawWoundStep(string endReason, bool pulse, bool slashOnly, bool open)
        {
            EndReason = endReason;
            Pulse = pulse;
            SlashOnly = slashOnly;
            Open = open;
        }
    }

    /// <summary>
    /// Unity-free rules for the chainsaw's body blood through the BloodVFX 1.1.5 wound API
    /// (#765 W9-D2). Each saw keeps at most one wound open on this peer, on the creature it is
    /// cutting, parented to the bone the host's contact named: the first contact event opens it
    /// and places one body mark, every later event pulses it (the gush keeps flowing and each cut
    /// fires its slash), and it ends when the host releases the contact (#765 W11-A), when the rev
    /// this peer saw stops, or a short linger after the last event as the backstop, or at once when
    /// its creature dies or goes, the saw changes hands or leaves the hand. Each event's tick becomes
    /// one plan the presentation executes as it stands (<see cref="PlanWoundEvent"/>). The 1.1.4
    /// stream is the fallback when the wound API is not bound, and nothing draws when BloodVFX is
    /// absent. All of it is client-local presentation: every peer runs these rules on the events
    /// it presents and the host's state is never touched.
    /// </summary>
    internal static class ChainsawWoundRules
    {
        /// <summary>Size of the gush, the body mark, the per-cut slash, and the pulse's intensity,
        /// handed to BloodVFX as they are (it clamps scale to [0.25, 4]).</summary>
        internal const float WoundScale = 1f, MarkScale = 1f, SlashScale = 1f, PulseIntensity = 1f;
        /// <summary>The wound ends this long after the last contact event (<see cref="IsWoundExpired"/>),
        /// the backstop behind the host's release and the rev edge (#765 W11-A): the creature contact
        /// hold, max(0.35 s, interval + 0.10 s) (<see cref="ChainsawAudioRules.LoadReleaseSeconds"/>;
        /// 0.85 s at the default 0.75 s), always longer than the cut interval, so a cut that keeps
        /// ticking keeps one wound instead of reopening it.</summary>
        internal static float LingerSeconds(float cutIntervalSeconds) =>
            ChainsawAudioRules.LoadReleaseSeconds(cutIntervalSeconds);
        /// <summary>A contact on another bone of the same creature within this of the open wound
        /// pulses it; farther away moves it (<see cref="ChainsawWoundTick.Move"/>).</summary>
        internal const float MoveDistanceMetres = 0.3f;
        /// <summary>How far the wound direction is lifted off the skin along the surface normal
        /// (<see cref="WoundDirection"/>), so the gush always leaves the body.</summary>
        internal const float OutwardBias = 0.5f;
        /// <summary>The BloodVFX log label of every chainsaw wound, mark and slash.</summary>
        internal const string Label = "chainsaw";

        // The reason strings are constants, so a reason costs no allocation on the per-frame path.
        private const string ReasonMoved = "moved";
        private const string ReasonEnemyChanged = "enemy-changed";
        private const string ReasonHolderChanged = "holder-changed";
        private const string ReasonEnemyGone = "enemy-gone";
        private const string ReasonEnemyDead = "enemy-dead";
        private const string ReasonUnequipped = "unequipped";
        private const string ReasonExpired = "expired";
        private const string ReasonStopped = "stopped";
        private const string ReasonReleased = "released";

        /// <summary>A player slash key is its wound key with these bits flipped, so it can never
        /// equal the wound key of the same saw and the same id (<see cref="PlayerSlashKey"/>).</summary>
        private const int PlayerSlashSalt = 0x5A17C0DE;

        /// <summary>Below this length a vector has no direction (<see cref="WoundDirection"/>).</summary>
        private const float DegenerateLength = 1e-6f;

        /// <summary>
        /// The blood route of one creature contact (#765 W9-D2): nothing for a creature that does
        /// not bleed; otherwise the 1.1.5 wound whenever its API is bound, else the 1.1.4 stream,
        /// else nothing. The wound is preferred because it rides the bone the host cut instead of
        /// the bar this peer sees.
        /// </summary>
        internal static ChainsawBloodRoute ResolveBloodRoute(bool bleeds, bool woundApi, bool streamApi)
        {
            if (!bleeds)
                return ChainsawBloodRoute.None;
            if (woundApi)
                return ChainsawBloodRoute.Wound;
            return streamApi ? ChainsawBloodRoute.Stream : ChainsawBloodRoute.None;
        }

        /// <summary>
        /// One bleeding creature's contact event against the saw's open wound (#765 W9-D2), first
        /// rule first: a dead creature draws nothing; no open wound opens one; a different
        /// creature waits while the open one still holds the cut (<paramref name="openEnemyHeld"/>,
        /// <see cref="ChainsawContactRules.IsContactHeld"/>), so two creatures in one cut never
        /// close and reopen each other's wound, and replaces it once it no longer does; a new
        /// holder replaces it; the same bone pulses it, and so does another bone whose contact is
        /// within <see cref="MoveDistanceMetres"/> of the open wound (<paramref name="moveDistance"/>,
        /// metres); anything farther, or a distance that is not finite, moves it.
        /// </summary>
        internal static ChainsawWoundTick ResolveWoundTick(
            bool open, bool enemyDead, bool sameEnemy, bool sameHolder, bool openEnemyHeld, bool sameAnchor,
            float moveDistance)
        {
            if (enemyDead)
                return ChainsawWoundTick.Skip;
            if (!open)
                return ChainsawWoundTick.Begin;
            if (!sameEnemy)
                return openEnemyHeld ? ChainsawWoundTick.Keep : ChainsawWoundTick.ReplaceEnemy;
            if (!sameHolder)
                return ChainsawWoundTick.ReplaceHolder;
            if (sameAnchor)
                return ChainsawWoundTick.Pulse;
            return ChainsawRules.IsFinite(moveDistance) && moveDistance <= MoveDistanceMetres
                ? ChainsawWoundTick.Pulse
                : ChainsawWoundTick.Move;
        }

        /// <summary>
        /// Whether the saw's open wound ends this frame, and why (#765 W9-D2), first cause first:
        /// its creature or the bone it rides is gone; its creature is dead; the saw has another
        /// holder; the saw is out of hand; the rev this peer saw rise stops
        /// (<paramref name="revStopped"/>, a falling edge, #765 W11-A); no contact event within
        /// <see cref="LingerSeconds"/> of the wound's <paramref name="cutIntervalSeconds"/>
        /// (<see cref="IsWoundExpired"/>). <see cref="ChainsawWoundEnd.None"/> keeps it open. The
        /// host's release (<see cref="ChainsawWoundEnd.Released"/>) is not a per-frame cause: the
        /// presentation ends the wound when the release arrives.
        /// </summary>
        internal static ChainsawWoundEnd ResolveWoundEnd(
            bool enemyPresent, bool anchorPresent, bool enemyDead, bool sameHolder, bool equipped, bool revStopped,
            float now, float lastEventAt, float cutIntervalSeconds)
        {
            if (!enemyPresent || !anchorPresent)
                return ChainsawWoundEnd.EnemyGone;
            if (enemyDead)
                return ChainsawWoundEnd.EnemyDead;
            if (!sameHolder)
                return ChainsawWoundEnd.HolderChanged;
            if (!equipped)
                return ChainsawWoundEnd.Unequipped;
            if (revStopped)
                return ChainsawWoundEnd.Stopped;
            return IsWoundExpired(now, lastEventAt, cutIntervalSeconds) ? ChainsawWoundEnd.Expired : ChainsawWoundEnd.None;
        }

        /// <summary>
        /// The wound has lingered past its last contact event (#765 W9-D2): more than
        /// <see cref="LingerSeconds"/> of <paramref name="cutIntervalSeconds"/> since
        /// <paramref name="lastEventAt"/> (exactly that long is not yet expired). A negative stamp
        /// (the caller's "none") or a non-finite time is expired, so a bad clock can never hold a
        /// wound open; a stamp after <paramref name="now"/> is not.
        /// </summary>
        internal static bool IsWoundExpired(float now, float lastEventAt, float cutIntervalSeconds)
        {
            if (!ChainsawRules.IsFinite(now) || !ChainsawRules.IsFinite(lastEventAt) || lastEventAt < 0f)
                return true;
            return now - lastEventAt > LingerSeconds(cutIntervalSeconds);
        }

        /// <summary>The BloodVFX end reason of a tick that ends the open wound before opening
        /// another (#765 W9-D2): <c>moved</c>, <c>enemy-changed</c> or <c>holder-changed</c>; null
        /// for every tick that ends nothing. Constant strings, never built.</summary>
        internal static string TickReason(ChainsawWoundTick tick)
        {
            switch (tick)
            {
                case ChainsawWoundTick.Move: return ReasonMoved;
                case ChainsawWoundTick.ReplaceEnemy: return ReasonEnemyChanged;
                case ChainsawWoundTick.ReplaceHolder: return ReasonHolderChanged;
                default: return null;
            }
        }

        /// <summary>
        /// The plan of one contact event's tick (#765 W9-D2, <see cref="ChainsawWoundStep"/>), which
        /// the presentation executes without deciding anything itself: <c>Begin</c> opens a wound;
        /// <c>Pulse</c> pulses the open one; <c>Keep</c> slashes this creature only, leaving the
        /// open wound to the creature that holds the cut; <c>Move</c>, <c>ReplaceEnemy</c> and
        /// <c>ReplaceHolder</c> end the open wound with their <see cref="TickReason"/> and then open
        /// a new one; <c>Skip</c> does nothing.
        /// </summary>
        internal static ChainsawWoundStep PlanWoundEvent(ChainsawWoundTick tick)
        {
            switch (tick)
            {
                case ChainsawWoundTick.Begin:
                    return new ChainsawWoundStep(null, pulse: false, slashOnly: false, open: true);
                case ChainsawWoundTick.Pulse:
                    return new ChainsawWoundStep(null, pulse: true, slashOnly: false, open: false);
                case ChainsawWoundTick.Keep:
                    return new ChainsawWoundStep(null, pulse: false, slashOnly: true, open: false);
                case ChainsawWoundTick.Move:
                case ChainsawWoundTick.ReplaceEnemy:
                case ChainsawWoundTick.ReplaceHolder:
                    return new ChainsawWoundStep(TickReason(tick), pulse: false, slashOnly: false, open: true);
                default:
                    return default;
            }
        }

        /// <summary>The BloodVFX end reason of a frame's end cause (#765 W9-D2): <c>enemy-gone</c>,
        /// <c>enemy-dead</c>, <c>holder-changed</c>, <c>unequipped</c>, <c>expired</c>, <c>stopped</c>
        /// or <c>released</c> (#765 W11-A); null for <see cref="ChainsawWoundEnd.None"/>. Constant
        /// strings, never built.</summary>
        internal static string EndReason(ChainsawWoundEnd end)
        {
            switch (end)
            {
                case ChainsawWoundEnd.EnemyGone: return ReasonEnemyGone;
                case ChainsawWoundEnd.EnemyDead: return ReasonEnemyDead;
                case ChainsawWoundEnd.HolderChanged: return ReasonHolderChanged;
                case ChainsawWoundEnd.Unequipped: return ReasonUnequipped;
                case ChainsawWoundEnd.Expired: return ReasonExpired;
                case ChainsawWoundEnd.Stopped: return ReasonStopped;
                case ChainsawWoundEnd.Released: return ReasonReleased;
                default: return null;
            }
        }

        /// <summary>BloodVFX's nonzero wound key for this saw on this creature (#765 W9-D2), from
        /// both network ids: the stream's key (<see cref="ChainsawContactRules.SprayStreamKey"/>),
        /// so every peer derives the same key and a saw's wound and stream on one creature are
        /// named alike in the logs.</summary>
        internal static int WoundKey(ulong weaponId, ulong enemyId) =>
            ChainsawContactRules.SprayStreamKey(weaponId, enemyId);

        /// <summary>
        /// The nonzero slash rate-limit key for this saw cutting the player with
        /// <paramref name="victimClientId"/> (#765 W9-D2): the wound key of the same two ids with
        /// fixed bits flipped. Client ids are small and so can equal a creature's network id, but
        /// a player's slash key can never equal the wound key of the same saw and the same id, so
        /// cutting a player never shares a creature wound's 0.12 s slash limit.
        /// </summary>
        internal static int PlayerSlashKey(ulong weaponId, ulong victimClientId)
        {
            int key = WoundKey(weaponId, victimClientId) ^ PlayerSlashSalt;
            // Zero only when the wound key is the salt itself; its complement is neither.
            return key != 0 ? key : ~PlayerSlashSalt;
        }

        /// <summary>
        /// The world direction a cut's gush and slash leave the body along (#765 W9-D2): the cut
        /// (the visible bar, base to tip) reflected off the skin when it points into the body and
        /// kept when it already points out, then lifted off the skin by <see cref="OutwardBias"/>
        /// along the surface normal and normalised. So the blood flies the way the chain throws it
        /// and never into the creature: the result is unit length and on the normal's side
        /// (dot with the normal above zero). A cut with no direction (no bar, or a non-finite one)
        /// leaves along the normal; a normal with no direction reads as straight up.
        /// </summary>
        internal static void WoundDirection(
            float cutX, float cutY, float cutZ, float normalX, float normalY, float normalZ,
            out float x, out float y, out float z)
        {
            float nx = normalX, ny = normalY, nz = normalZ;
            if (!TryNormalize(ref nx, ref ny, ref nz))
            {
                nx = 0f;
                ny = 1f;
                nz = 0f;
            }

            x = nx;
            y = ny;
            z = nz;
            float cx = cutX, cy = cutY, cz = cutZ;
            if (!TryNormalize(ref cx, ref cy, ref cz))
                return;

            float d = cx * nx + cy * ny + cz * nz;
            if (d < 0f)
            {
                cx -= 2f * d * nx;
                cy -= 2f * d * ny;
                cz -= 2f * d * nz;
            }

            float rx = cx + OutwardBias * nx, ry = cy + OutwardBias * ny, rz = cz + OutwardBias * nz;
            if (!TryNormalize(ref rx, ref ry, ref rz))
                return;
            x = rx;
            y = ry;
            z = rz;
        }

        /// <summary>Normalises in place without overflowing while squaring. False, leaving the
        /// vector as it was, when a component is not finite or the length is below
        /// <see cref="DegenerateLength"/>.</summary>
        private static bool TryNormalize(ref float x, ref float y, ref float z)
        {
            if (!ChainsawRules.IsFinite(x) || !ChainsawRules.IsFinite(y) || !ChainsawRules.IsFinite(z))
                return false;
            float scale = Math.Max(Math.Abs(x), Math.Max(Math.Abs(y), Math.Abs(z)));
            if (scale == 0f)
                return false;
            float sx = x / scale, sy = y / scale, sz = z / scale;
            float length = (float)Math.Sqrt(sx * sx + sy * sy + sz * sz);
            if (scale * length < DegenerateLength)
                return false;
            x = sx / length;
            y = sy / length;
            z = sz / length;
            return true;
        }
    }
}
