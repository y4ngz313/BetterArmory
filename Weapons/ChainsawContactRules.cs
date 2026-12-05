using System;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>The owner-only first-person bite, in metres and degrees (#675). Zero envelope
    /// returns an exactly neutral offset, so no shake survives a released contact.</summary>
    internal struct ChainsawBiteOffset
    {
        public float PushMetres;
        public float PitchDegrees;
        public float ShakeRightMetres;
        public float ShakeUpMetres;
        public float ShakeRollDegrees;
    }

    /// <summary>A client's presentation gate over the replicated <c>Bloody</c> (#675 S2). A local
    /// cancel clears <c>Bloody</c> at once, but a server State sent before the server's own cancel
    /// may still be in flight, and <see cref="ChainsawRules.ApplySnapshot"/> rightly adopts it; the
    /// gate keeps that stale blood off the bar until a snapshot without blood arrives (or
    /// <see cref="ChainsawContactRules.BarBloodSuppressSeconds"/> passes). The host's state is the
    /// truth: it never notes a local cancel, so its gate never suppresses.</summary>
    internal struct ChainsawBarBloodGate
    {
        public bool Suppressed;
        /// <summary><c>Time.time</c> of the local cancel that suppressed.</summary>
        public float SuppressedAt;
    }

    /// <summary>What one bleeding creature's contact tick does to the saw's sustained spray (#675 S2).</summary>
    internal enum ChainsawSprayTick : byte
    {
        /// <summary>No stream is open on this side (none yet, or its pose refused and BloodFX
        /// ended it): open one.</summary>
        Begin,
        /// <summary>The open stream is this creature's under this holder: pulse it.</summary>
        Pulse,
        /// <summary>Another creature's stream still holds: leave it; this creature gets none.</summary>
        Keep,
        /// <summary>The open stream's creature no longer holds, or is gone: end it, open this one's.</summary>
        ReplaceEnemy,
        /// <summary>The saw has a new holder: end the old holder's stream, open the new one's.</summary>
        ReplaceHolder,
    }

    /// <summary>Why the saw's open spray ends this frame (#675 W8-C2), or <see cref="None"/>.</summary>
    internal enum ChainsawSprayEnd : byte
    {
        None,
        /// <summary>Its creature was destroyed.</summary>
        EnemyGone,
        /// <summary>The saw has another holder (or none).</summary>
        HolderChanged,
        /// <summary>The saw is out of hand: pocketed or dropped.</summary>
        Unequipped,
        /// <summary>The rev stopped: the holder let go of the trigger.</summary>
        Stopped,
        /// <summary>No creature tick arrived within the contact hold (<see cref="ChainsawContactRules.IsContactHeld"/>).</summary>
        Released,
    }

    /// <summary>Unity-free contact diagnostics, bite and blood rules (#765). Bloody belongs to
    /// the server; bite and tint envelopes are local presentation, not damage-depth gates.</summary>
    internal static class ChainsawContactRules
    {
        /// <summary>The kind of contact the bar's world touch is (#722): a ragged chop, so it draws
        /// the burst, the surface clip and a chop mark, and leaves no bullet hole. #680 took the
        /// mark off because it was parented to whatever the bar touched, and one placed on an enemy
        /// floated in the air after the enemy died. The mark is back because it is now parented only
        /// to a static world collider found by the anchor probe
        /// (<c>WeaponMeleeMarkDecals.TryResolveAnchor</c>), never to whatever the bar touched.</summary>
        internal const WeaponWorldContactKind WorldContactKind = WeaponWorldContactKind.MeleeChop;

        internal const float FpBarTipDepthRevMetres = 1.302f;
        internal const float FpBarTipDepthIdleMetres = 1.366f;

        internal const float BiteAttackSeconds = 0.05f;
        internal const float BiteReleaseSeconds = 0.18f;
        internal const float BitePulseDecaySeconds = 0.08f;
        internal const float BiteSinkMetres = 0.03f;
        internal const float BitePushMaxMetres = 0.08f;
        internal const float BiteTiltDegrees = 4f;
        internal const float BiteShakeMetres = 0.0035f;
        internal const float BiteShakeDegrees = 0.8f;

        // ---- W9-E contact pose (#765): the bite above, held between the host's contact events ----
        /// <summary>The pose is released this long after the next expected contact event fails to
        /// arrive (<see cref="ContactPoseHoldSeconds"/>).</summary>
        internal const float ContactPoseGraceSeconds = 0.35f;
        /// <summary>The contact pose is the W8 bite at this multiple of its amplitude.</summary>
        internal const float ContactPoseAmplitudeScale = 2f;
        /// <summary>The bar pitches DOWN this far at full envelope and kind scale, degrees.</summary>
        internal const float ContactPosePitchDegrees = ContactPoseAmplitudeScale * BiteTiltDegrees;
        /// <summary>The tip sinks this far past the contact, along the bar, metres.</summary>
        internal const float ContactPoseSinkMetres = 0.04f;
        internal const float ContactPosePushMaxMetres = ContactPoseAmplitudeScale * BitePushMaxMetres;
        internal const float ContactPoseShakeMetres = ContactPoseAmplitudeScale * BiteShakeMetres;
        internal const float ContactPoseShakeDegrees = ContactPoseAmplitudeScale * BiteShakeDegrees;
        /// <summary>How hard each contact kind poses the bar (<see cref="ContactPoseKindScale"/>).</summary>
        internal const float ContactPoseCreatureScale = 1f;
        internal const float ContactPosePlayerScale = 0.8f;
        internal const float ContactPoseDamageableScale = 0.8f;

        // ---- Owner-local contact feel (#675 W8-C1): blocking, kick and camera shake ----
        /// <summary>Radius of the owner's bar probe (<c>ChainsawFirstPersonContact</c>): about the
        /// bar's half thickness, so a corner or edge reads as contact where the bar meets it.</summary>
        internal const float BlockProbeRadiusMetres = 0.025f;
        /// <summary>How far the tip may stay past the surface before the arms pull back: the
        /// teeth dig a little into what they cut instead of resting exactly on it.</summary>
        internal const float BlockSinkMetres = 0.015f;
        /// <summary>The most the arms pull back along the bar, so a bar already through a wall
        /// cannot drag the viewmodel out of the player's hands.</summary>
        internal const float BlockMaxMetres = 0.30f;
        /// <summary>Exponential time constant of the block's release; it rises at once.</summary>
        internal const float BlockReleaseSeconds = 0.06f;
        /// <summary>The probe reaches this far past the tip, so a tip just touching a surface
        /// counts as contact for the kick's onset and the cut sound.</summary>
        internal const float BlockContactClearanceMetres = 0.02f;
        /// <summary>The block's release snaps onto its target within this.</summary>
        internal const float BlockSnapMetres = 0.00001f;
        internal const float KickDecaySeconds = 0.07f;
        /// <summary>A contact event within this of the previous kick is skipped, so the onset and
        /// the host's tick for one touch are one kick.</summary>
        internal const float KickMinSpacingSeconds = 0.1f;
        /// <summary>One kick unit: this far back along the bar and this much bar-up pitch.</summary>
        internal const float KickBackMetres = 0.02f;
        internal const float KickPitchDegrees = 2.5f;
        /// <summary>A creature's contact kicks and shakes this much harder than a wall's.</summary>
        internal const float KickCreatureScale = 1.6f;
        /// <summary>The kick state is held to the strongest kick the config allows.</summary>
        internal const float KickMaxUnits = KickCreatureScale * ChainsawContactFeel.MaxKick;
        internal const float KickSnapUnits = 0.001f;
        /// <summary>A contact's camera shake before the scales (#675 W8-C1), in degrees.</summary>
        internal const float ShakePitchDegrees = 0.35f;
        internal const float ShakeYawDegrees = 0.25f;
        /// <summary>The camera spring's recovery speeds for a shake: it is back at rest in about
        /// a tenth of a second, and its accuracy bloom is gone as fast.</summary>
        internal const float ShakeCameraRecoverySpeed = 16f;
        internal const float ShakeBloomRecoverySpeed = 40f;
        /// <summary>At most one block or contact-loop start line per this gap.</summary>
        internal const float FeelLogGapSeconds = 0.5f;
        /// <summary>The probe must have missed this long before a hit is a new contact (the kick's
        /// onset), and a hit holds the contact (the cut sound) this long after the probe misses.</summary>
        internal const float ContactReleaseSeconds = 0.15f;
        internal const float ContactHoldSeconds = 0.10f;
        /// <summary>A block target under this is not logged as a block start: it is a sway at the
        /// surface, not a block.</summary>
        internal const float BlockLogMinMetres = 0.01f;
        /// <summary>The probe must miss this long before a new block start is logged.</summary>
        internal const float BlockLogRearmSeconds = 1.0f;

        internal const float BloodBarMaxGapMetres = 0.5f;
        internal const float BloodSprayUpBias = 0.5f;
        internal const float SprayScale = 0.7f;
        internal const float SprayPulseIntensity = 1.0f;
        /// <summary>Allow the opening frame and contact-before-BloodFX Update ordering before
        /// treating a missing pose poll as an evicted stream.</summary>
        internal const int SprayPoseFrameTolerance = 2;

        internal const float BloodTintFadeInSeconds = 0.2f;
        internal const float BloodTintFadeOutSeconds = 0.6f;
        internal const float BloodTintR = 0.30f;
        internal const float BloodTintG = 0.035f;
        internal const float BloodTintB = 0.03f;
        internal const float BloodTintMaxBlend = 0.85f;

        /// <summary>The bloody-bar decal (#675 S2), in the visual's model-root frame: +Z from the
        /// bar's base to its tip, +Y up, metres; the world model's root and the first-person prop's
        /// root share it. One projector sits beside the bar's +X face looking along -X with its pivot
        /// at half its depth, so its box runs from <see cref="BarDecalLocalX"/> back to
        /// <c>BarDecalLocalX - BarDecalDepthMetres</c> and takes both faces of the guide-bar plate
        /// (x 0.0689-0.0707) and the teeth on its edges. <see cref="BarDecalWidthMetres"/> runs
        /// along the bar and <see cref="BarDecalHeightMetres"/> along +Y, before the random roll.</summary>
        internal const float BarDecalLocalX = 0.0948f, BarDecalLocalY = 0.05f, BarDecalLocalZ = 0.585f;
        internal const float BarDecalWidthMetres = 0.32f;
        internal const float BarDecalHeightMetres = 0.17f;
        internal const float BarDecalDepthMetres = 0.05f;
        /// <summary>Where this HDRP keeps a renderer's eight decal layers in its
        /// <c>renderingLayerMask</c>: bits 8-15, above the eight light layers.</summary>
        internal const int DecalLayerRenderingShift = 8;
        /// <summary>The longest a client's local cancel hides a bloody bar the server has not yet
        /// cleared (<see cref="ChainsawBarBloodGate"/>). A stale State is one trip behind the cancel;
        /// past this the replicated flag shows again, so a suppression no snapshot clears cannot
        /// hide a later cut's blood for the whole hold.</summary>
        internal const float BarBloodSuppressSeconds = 1.0f;

        /// <summary>Diagnostic depth along the normalised view (#765), not a contact gate. A
        /// degenerate view gives distance; non-finite input gives positive infinity.</summary>
        internal static float DepthAlongView(
            float ex, float ey, float ez, float fx, float fy, float fz, float px, float py, float pz)
        {
            if (!FinitePoint(ex, ey, ez) || !FinitePoint(fx, fy, fz) || !FinitePoint(px, py, pz))
                return float.PositiveInfinity;

            float dx = px - ex, dy = py - ey, dz = pz - ez;
            float scale = Math.Max(Math.Abs(fx), Math.Max(Math.Abs(fy), Math.Abs(fz)));
            if (scale == 0f)
                return Distance(dx, dy, dz);
            fx /= scale;
            fy /= scale;
            fz /= scale;
            float length = (float)Math.Sqrt(fx * fx + fy * fy + fz * fz);
            if (scale < 1e-6f / length)
                return Distance(dx, dy, dz);

            float depth = dx * (fx / length) + dy * (fy / length) + dz * (fz / length);
            return ChainsawRules.IsFinite(depth) ? depth : float.PositiveInfinity;
        }


        /// <summary>Keep contact through the audio load's release timeout, including its interval
        /// slack. A negative last-contact time is the caller's "none" sentinel.</summary>
        internal static bool IsContactHeld(float now, float lastContactAt, float cutIntervalSeconds) =>
            ChainsawRules.IsFinite(now) && ChainsawRules.IsFinite(lastContactAt)
            && lastContactAt >= 0f && now >= lastContactAt
            && now - lastContactAt <= ChainsawAudioRules.LoadReleaseSeconds(cutIntervalSeconds);

        /// <summary>Exponential bite attack and linear release, independent of frame rate. Invalid
        /// time steps leave the sanitised envelope unchanged.</summary>
        internal static float StepBiteEnvelope(float current, float deltaTime, bool held)
        {
            float c = Clamp01(current);
            if (!ChainsawRules.IsFinite(deltaTime) || deltaTime <= 0f)
                return c;
            return held
                ? 1f - (1f - c) * (float)Math.Exp(-deltaTime / BiteAttackSeconds)
                : Math.Max(0f, c - deltaTime / BiteReleaseSeconds);
        }

        /// <summary>A new tick kicks the pulse to one; otherwise it decays exponentially. The
        /// kick wins even when this frame's time step is invalid.</summary>
        internal static float StepBitePulse(float pulse, float deltaTime, bool newTick)
        {
            if (newTick)
                return 1f;
            float p = Clamp01(pulse);
            if (!ChainsawRules.IsFinite(deltaTime) || deltaTime <= 0f)
                return p;
            return p * (float)Math.Exp(-deltaTime / BitePulseDecaySeconds);
        }

        /// <summary>Push the visible tip slightly into the contact, bounded so a distant target
        /// cannot drag the owner's arms forward. A bar already through the surface needs no push.</summary>
        internal static float BitePushTargetMetres(float contactDepth, float tipDepth)
        {
            if (!ChainsawRules.IsFinite(contactDepth) || !ChainsawRules.IsFinite(tipDepth))
                return 0f;
            return Math.Max(0f, Math.Min(BitePushMaxMetres, contactDepth - tipDepth + BiteSinkMetres));
        }

        /// <summary>Resolve the bounded forward push, bar-down tilt and deterministic shake.
        /// Invalid time suppresses shake only; every returned component stays finite.</summary>
        internal static ChainsawBiteOffset ResolveBiteOffset(float envelope, float pulse, float pushTargetMetres, float time)
        {
            float e = Clamp01(envelope);
            if (e == 0f)
                return default;
            float p = Clamp01(pulse);
            float push = !(pushTargetMetres > 0f) ? 0f : Math.Min(pushTargetMetres, BitePushMaxMetres);
            var offset = new ChainsawBiteOffset
            {
                PushMetres = e * push * (0.8f + 0.2f * p),
                PitchDegrees = e * BiteTiltDegrees * (0.6f + 0.4f * p),
            };
            if (ChainsawRules.IsFinite(time))
            {
                offset.ShakeRightMetres = e * BiteShakeMetres
                    * (0.6f * (float)Math.Sin(2.0 * Math.PI * 23.0 * time)
                        + 0.4f * (float)Math.Sin(2.0 * Math.PI * 37.0 * time + 1.3));
                offset.ShakeUpMetres = e * BiteShakeMetres
                    * (0.6f * (float)Math.Sin(2.0 * Math.PI * 19.0 * time + 0.4)
                        + 0.4f * (float)Math.Sin(2.0 * Math.PI * 41.0 * time + 2.1));
                offset.ShakeRollDegrees = e * BiteShakeDegrees * (float)Math.Sin(2.0 * Math.PI * 29.0 * time + 0.7);
            }
            return offset;
        }

        // ---- W9-E contact pose (#765) ----

        /// <summary>How hard a contact kind poses the bar (#765 W9-E): World 0 (the wall lift and
        /// block own walls), Creature <see cref="ContactPoseCreatureScale"/>, Player
        /// <see cref="ContactPosePlayerScale"/>, Damageable <see cref="ContactPoseDamageableScale"/>,
        /// any other value 0.</summary>
        internal static float ContactPoseKindScale(ChainsawContactKind kind)
        {
            switch (kind)
            {
                case ChainsawContactKind.Creature:
                    return ContactPoseCreatureScale;
                case ChainsawContactKind.Player:
                    return ContactPosePlayerScale;
                case ChainsawContactKind.Damageable:
                    return ContactPoseDamageableScale;
                default:
                    return 0f;
            }
        }

        /// <summary>How long one contact event holds the pose (#765 W9-E): the cut interval
        /// (non-finite or not positive takes <see cref="ChainsawRules.DefaultDamageTickInterval"/>,
        /// then held to [<see cref="ChainsawRules.MinTickIntervalSeconds"/>,
        /// <see cref="ChainsawRules.MaxTickIntervalSeconds"/>]) plus <see cref="ContactPoseGraceSeconds"/>,
        /// so the next tick's event re-arms it before it lets go.</summary>
        internal static float ContactPoseHoldSeconds(float cutIntervalSeconds)
        {
            float interval = ChainsawRules.IsFinite(cutIntervalSeconds) && cutIntervalSeconds > 0f
                ? cutIntervalSeconds
                : ChainsawRules.DefaultDamageTickInterval;
            if (interval < ChainsawRules.MinTickIntervalSeconds)
                interval = ChainsawRules.MinTickIntervalSeconds;
            else if (interval > ChainsawRules.MaxTickIntervalSeconds)
                interval = ChainsawRules.MaxTickIntervalSeconds;
            return interval + ContactPoseGraceSeconds;
        }

        /// <summary>Whether the contact pose still holds (#765 W9-E): a finite, non-negative
        /// <paramref name="lastEventAt"/> (negative is the caller's "none") at most
        /// <see cref="ContactPoseHoldSeconds"/> before a finite <paramref name="now"/>, and not after it.</summary>
        internal static bool IsContactPoseHeld(float now, float lastEventAt, float cutIntervalSeconds)
        {
            if (!ChainsawRules.IsFinite(now) || !ChainsawRules.IsFinite(lastEventAt) || lastEventAt < 0f)
                return false;
            float age = now - lastEventAt;
            return age >= 0f && age <= ContactPoseHoldSeconds(cutIntervalSeconds);
        }

        /// <summary>The pose's kind scale after one more event (#765 W9-E): while the pose is
        /// <paramref name="held"/> the stronger of the two, so a player graze cannot soften a
        /// creature cut mid-hold; after release the new event's. Both sides are held to [0, 1], NaN 0.</summary>
        internal static float ContactPoseMergeScale(float currentScale, bool held, float eventScale)
        {
            float incoming = Clamp01(eventScale);
            if (!held)
                return incoming;
            float current = Clamp01(currentScale);
            return current > incoming ? current : incoming;
        }

        /// <summary>How far the pose pushes the tip along the bar (#765 W9-E): the contact's depth
        /// past the tip plus <see cref="ContactPoseSinkMetres"/>, held to [0,
        /// <see cref="ContactPosePushMaxMetres"/>], times clamp01(<paramref name="kindScale"/>). A
        /// non-finite depth gives 0.</summary>
        internal static float ContactPosePushTargetMetres(float contactDepth, float tipDepth, float kindScale)
        {
            if (!ChainsawRules.IsFinite(contactDepth) || !ChainsawRules.IsFinite(tipDepth))
                return 0f;
            float push = contactDepth - tipDepth + ContactPoseSinkMetres;
            if (!(push > 0f))
                return 0f;
            if (push > ContactPosePushMaxMetres)
                push = ContactPosePushMaxMetres;
            return push * Clamp01(kindScale);
        }

        /// <summary>
        /// The contact pose's offset (#765 W9-E), the bite's shape at the W9-E amplitudes:
        /// <paramref name="push"/> (from <see cref="ContactPosePushTargetMetres"/>, which already
        /// carries the kind scale; held to [0, <see cref="ContactPosePushMaxMetres"/>]) times the
        /// envelope and the bite's pulse modulation (0.8 + 0.2 pulse); a steady bar-down pitch of
        /// <see cref="ContactPosePitchDegrees"/> x envelope x kind scale, no pulse term, so the first
        /// and third person hold the same pitch; and the bite's deterministic shake at
        /// <see cref="ContactPoseShakeMetres"/> / <see cref="ContactPoseShakeDegrees"/> x envelope x
        /// kind scale (bounded by those amplitudes). A zero envelope or kind scale is exactly neutral;
        /// a non-finite <paramref name="now"/> drops only the shake; every component is finite.
        /// </summary>
        internal static ChainsawBiteOffset ResolveContactPoseOffset(float envelope, float pulse, float push, float now, float kindScale)
        {
            float e = Clamp01(envelope);
            float s = Clamp01(kindScale);
            if (e == 0f || s == 0f)
                return default;
            float p = Clamp01(pulse);
            float bounded = !(push > 0f) ? 0f : Math.Min(push, ContactPosePushMaxMetres);
            float amplitude = e * s;
            var offset = new ChainsawBiteOffset
            {
                PushMetres = e * bounded * (0.8f + 0.2f * p),
                PitchDegrees = amplitude * ContactPosePitchDegrees,
            };
            if (ChainsawRules.IsFinite(now))
            {
                // The bite's waveform at full envelope, rescaled: one shake shape for both poses.
                ChainsawBiteOffset wave = ResolveBiteOffset(1f, 0f, 0f, now);
                float shake = amplitude * ContactPoseAmplitudeScale;
                offset.ShakeRightMetres = wave.ShakeRightMetres * shake;
                offset.ShakeUpMetres = wave.ShakeUpMetres * shake;
                offset.ShakeRollDegrees = wave.ShakeRollDegrees * shake;
            }
            return offset;
        }

        /// <summary>
        /// How far the owner's arms pull back along the bar for a tip <paramref name="penetration"/>
        /// metres past the surface (#675 W8-C1): the penetration less
        /// <see cref="BlockSinkMetres"/>, held to [0, <see cref="BlockMaxMetres"/>]. A NaN, zero or
        /// negative penetration is 0.
        /// </summary>
        internal static float BlockPullBackMetres(float penetration)
        {
            if (!(penetration > BlockSinkMetres))
                return 0f;
            float pull = penetration - BlockSinkMetres;
            return pull > BlockMaxMetres ? BlockMaxMetres : pull;
        }

        /// <summary>
        /// One step of the block toward <paramref name="target"/> (#675 W8-C1): up at once, so the
        /// bar never shows through the surface, and down exponentially over
        /// <see cref="BlockReleaseSeconds"/>, frame-rate independent (two half steps equal one
        /// step). An invalid time step releases nothing; both ends are held to
        /// [0, <see cref="BlockMaxMetres"/>] with NaN as 0.
        /// </summary>
        internal static float StepBlock(float current, float target, float deltaTime)
        {
            float c = ClampBlock(current);
            float t = ClampBlock(target);
            if (t >= c)
                return t;
            if (!ChainsawRules.IsFinite(deltaTime) || deltaTime <= 0f)
                return c;
            float next = t + (c - t) * (float)Math.Exp(-deltaTime / BlockReleaseSeconds);
            return next - t <= BlockSnapMetres ? t : next;
        }

        /// <summary>
        /// One step of the kick (#675 W8-C1), in kick units (<see cref="KickImpulse"/>): exponential
        /// decay over <see cref="KickDecaySeconds"/>, frame-rate independent, never negative and
        /// snapped onto 0 when it is nearly gone. Zero, negative and NaN stay 0; an invalid time
        /// step leaves it unchanged.
        /// </summary>
        internal static float StepKick(float current, float deltaTime)
        {
            if (!(current > 0f))
                return 0f;
            if (current > KickMaxUnits)
                current = KickMaxUnits;
            if (!ChainsawRules.IsFinite(deltaTime) || deltaTime <= 0f)
                return current;
            float next = current * (float)Math.Exp(-deltaTime / KickDecaySeconds);
            return next < KickSnapUnits ? 0f : next;
        }

        /// <summary>
        /// Whether this frame's probe hit is a new contact (#675 W8-C1): a hit with no hit within
        /// <see cref="ContactReleaseSeconds"/> before it, so a sway that leaves and re-enters the
        /// surface is one contact. A never-hit, NaN or future <paramref name="lastHitAt"/> counts as
        /// long ago.
        /// </summary>
        internal static bool IsContactOnset(bool hit, float now, float lastHitAt) =>
            hit && !HitWithin(now, lastHitAt, ContactReleaseSeconds);

        /// <summary>
        /// Whether the probe still holds the surface (#675 W8-C1): it hit this frame, or hit less
        /// than <see cref="ContactHoldSeconds"/> ago, so a brief miss does not drop the cut sound.
        /// Apart from the bite's <see cref="IsContactHeld(float, float, float)"/>, which is the host's
        /// creature tick hold.
        /// </summary>
        internal static bool IsBlockContactHeld(bool hit, float now, float lastHitAt) =>
            hit || HitWithin(now, lastHitAt, ContactHoldSeconds);

        /// <summary>
        /// Whether a hit now begins a new contact episode for the block-start log (#675 W8-C1): the
        /// probe has missed for <see cref="BlockLogRearmSeconds"/> or more. A never-hit, NaN or
        /// future <paramref name="lastHitAt"/> counts as long ago, as in <see cref="IsContactOnset"/>.
        /// </summary>
        internal static bool IsBlockLogRearmed(float now, float lastHitAt) =>
            !HitWithin(now, lastHitAt, BlockLogRearmSeconds);

        /// <summary>
        /// One frame of the block-start log's decision (#675 W8-C1), called before the frame's hit
        /// stamps <paramref name="lastHitAt"/>: a hit that follows a long miss
        /// (<see cref="IsBlockLogRearmed"/>) arms <paramref name="armed"/>, and the first frame it is
        /// armed with a <paramref name="target"/> of at least <see cref="BlockLogMinMetres"/> returns
        /// true and disarms, so one contact episode logs one line however the target sways about the
        /// threshold. A miss never arms.
        /// </summary>
        internal static bool StepBlockLog(ref bool armed, bool hit, float target, float now, float lastHitAt)
        {
            if (hit && IsBlockLogRearmed(now, lastHitAt))
                armed = true;
            if (!armed || !(target >= BlockLogMinMetres))
                return false;
            armed = false;
            return true;
        }

        /// <summary>True when <paramref name="lastHitAt"/> is finite, not after <paramref name="now"/>
        /// and strictly less than <paramref name="seconds"/> before it.</summary>
        private static bool HitWithin(float now, float lastHitAt, float seconds)
        {
            if (!ChainsawRules.IsFinite(now) || !ChainsawRules.IsFinite(lastHitAt))
                return false;
            float age = now - lastHitAt;
            return age >= 0f && age < seconds;
        }

        /// <summary>
        /// The kick one contact event adds, in kick units (#675 W8-C1): one unit is
        /// <see cref="KickBackMetres"/> back along the bar and <see cref="KickPitchDegrees"/> of bar-up
        /// pitch (<see cref="KickBackTravelMetres"/>, <see cref="KickLiftDegrees"/>); a
        /// creature kicks <see cref="KickCreatureScale"/> times a wall. <paramref name="scale"/> is
        /// <see cref="ChainsawContactFeel.Kick"/>, clamped (<see cref="ChainsawContactFeel.ClampKick"/>);
        /// 0 is no kick.
        /// </summary>
        internal static float KickImpulse(bool isCreature, float scale) =>
            ChainsawContactFeel.ClampKick(scale) * (isCreature ? KickCreatureScale : 1f);

        /// <summary>The kick's backward travel along the bar for <paramref name="units"/> of kick.</summary>
        internal static float KickBackTravelMetres(float units) => units > 0f ? units * KickBackMetres : 0f;

        /// <summary>The kick's bar-up pitch for <paramref name="units"/> of kick, in degrees.</summary>
        internal static float KickLiftDegrees(float units) => units > 0f ? units * KickPitchDegrees : 0f;

        /// <summary>
        /// The camera shake one contact event hands the recoil spring (#675 W8-C1), in the spring's
        /// convention (negative pitch is up): <see cref="ShakePitchDegrees"/> and
        /// <see cref="ShakeYawDegrees"/> times <see cref="KickCreatureScale"/> for a creature, times
        /// <paramref name="shakeScale"/> (<see cref="ChainsawContactFeel.Shake"/>) and
        /// <paramref name="strength"/> (the global <c>Recoil Strength</c>), each clamped to 0-3 with
        /// NaN as 1. The yaw goes right when <paramref name="yawPositive"/>. Either scale at 0 is
        /// no shake.
        /// </summary>
        internal static void ShakeKickDegrees(
            bool isCreature, float shakeScale, float strength, bool yawPositive, out float pitchDegrees, out float yawDegrees)
        {
            float k = ChainsawContactFeel.ClampShake(shakeScale)
                * ChainsawContactFeel.ClampRange(strength, 0f, ChainsawContactFeel.MaxShake, 1f)
                * (isCreature ? KickCreatureScale : 1f);
            pitchDegrees = k > 0f ? -ShakePitchDegrees * k : 0f;
            yawDegrees = k > 0f ? (yawPositive ? ShakeYawDegrees : -ShakeYawDegrees) * k : 0f;
        }

        /// <summary>Put blood on the bar point nearest the contact, provided the visible bar is
        /// close enough. A missing, invalid or distant bar falls back to the host's contact point.</summary>
        internal static bool ResolveBloodPoint(
            bool hasBar, float bx, float by, float bz, float tx, float ty, float tz,
            float cx, float cy, float cz, out float ox, out float oy, out float oz)
        {
            ox = cx;
            oy = cy;
            oz = cz;
            if (!hasBar || !FinitePoint(bx, by, bz) || !FinitePoint(tx, ty, tz) || !FinitePoint(cx, cy, cz))
                return false;

            float sx = tx - bx, sy = ty - by, sz = tz - bz;
            float length = Distance(sx, sy, sz);
            float x = tx, y = ty, z = tz;
            if (length >= 1e-6f && ChainsawRules.IsFinite(length))
            {
                sx /= length;
                sy /= length;
                sz /= length;
                float along = (cx - bx) * sx + (cy - by) * sy + (cz - bz) * sz;
                float k = Clamp01(along / length);
                x = bx * (1f - k) + tx * k;
                y = by * (1f - k) + ty * k;
                z = bz * (1f - k) + tz * k;
            }
            else if (!ChainsawRules.IsFinite(length))
            {
                return false;
            }

            if (Distance(x - cx, y - cy, z - cz) > BloodBarMaxGapMetres)
                return false;
            ox = x;
            oy = y;
            oz = z;
            return true;
        }

        /// <summary>Normalise the surface normal with an upward bias. Invalid or degenerate
        /// directions point straight up rather than leaking a NaN into the particle system.</summary>
        internal static void BloodSprayDirection(float nx, float ny, float nz, out float dx, out float dy, out float dz)
        {
            dx = 0f;
            dy = 1f;
            dz = 0f;
            if (!FinitePoint(nx, ny, nz))
                return;
            ny += BloodSprayUpBias;
            float scale = Math.Max(Math.Abs(nx), Math.Max(Math.Abs(ny), Math.Abs(nz)));
            if (scale == 0f)
                return;
            nx /= scale;
            ny /= scale;
            nz /= scale;
            float length = (float)Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (scale < 1e-6f / length)
                return;
            dx = nx / length;
            dy = ny / length;
            dz = nz / length;
        }

        /// <summary>
        /// <see cref="BloodSprayDirection"/>, then never below the horizontal (#675 W8-C2): a
        /// direction that still points down after the up bias keeps its heading level, and one with
        /// no heading points straight up. The owner's stream leaves the cut out and up, toward the
        /// first-person view, instead of running down the creature's body.
        /// </summary>
        internal static void SurfaceSprayDirection(float nx, float ny, float nz, out float dx, out float dy, out float dz)
        {
            BloodSprayDirection(nx, ny, nz, out dx, out dy, out dz);
            if (dy >= 0f)
                return;

            float level = (float)Math.Sqrt(dx * dx + dz * dz);
            if (level < 1e-4f)
            {
                dx = 0f;
                dy = 1f;
                dz = 0f;
                return;
            }

            dx /= level;
            dy = 0f;
            dz /= level;
        }

        /// <summary>
        /// The local holder's stream pose (#675 W8-C2, #765, first person is the intent). With a
        /// surface (the host's contact event point and normal) the stream leaves that point along
        /// its normal; without one it keeps the bar point and the cut's normal. Either
        /// way <see cref="SurfaceSprayDirection"/>, so it never points down. A non-finite surface
        /// reads as none. True when the origin is the surface point.
        /// </summary>
        internal static bool ResolveOwnerSprayPose(
            bool hasSurface, float sx, float sy, float sz, float snx, float sny, float snz,
            float fx, float fy, float fz, float fnx, float fny, float fnz,
            out float ox, out float oy, out float oz, out float dx, out float dy, out float dz)
        {
            if (hasSurface && FinitePoint(sx, sy, sz) && FinitePoint(snx, sny, snz))
            {
                ox = sx;
                oy = sy;
                oz = sz;
                SurfaceSprayDirection(snx, sny, snz, out dx, out dy, out dz);
                return true;
            }

            ox = fx;
            oy = fy;
            oz = fz;
            SurfaceSprayDirection(fnx, fny, fnz, out dx, out dy, out dz);
            return false;
        }

        /// <summary>Server only: remember the first bleeding cut since equip. True means the
        /// caller must broadcast the newly bloody state; later ticks do not dirty it again.</summary>
        internal static bool MarkBloody(ref ChainsawState s, bool bleeds)
        {
            if (!bleeds || s.Bloody)
                return false;
            s.Bloody = true;
            return true;
        }

        /// <summary>Linear tint fade toward the server's Bloody state. Invalid time steps preserve
        /// the sanitised current tint, and endpoint clamps leave no residual stain after release.</summary>
        internal static float StepBloodTint(float current, float deltaTime, bool bloody)
        {
            float c = Clamp01(current);
            if (!ChainsawRules.IsFinite(deltaTime) || deltaTime <= 0f)
                return c;
            return bloody
                ? Math.Min(1f, c + deltaTime / BloodTintFadeInSeconds)
                : Math.Max(0f, c - deltaTime / BloodTintFadeOutSeconds);
        }

        /// <summary>The blood multiplier for the material's own base colour, never a replacement
        /// material. Zero tint leaves that base colour unchanged.</summary>
        internal static void ResolveBloodTint(float k, out float r, out float g, out float b)
        {
            float blend = Clamp01(k) * BloodTintMaxBlend;
            r = 1f + (BloodTintR - 1f) * blend;
            g = 1f + (BloodTintG - 1f) * blend;
            b = 1f + (BloodTintB - 1f) * blend;
        }

        /// <summary>A client's local cancel (#675 S2): from <paramref name="now"/> the bar shows no
        /// blood until a snapshot without it (<see cref="NoteSnapshot"/>). Never on the host.</summary>
        internal static void NoteLocalCancel(ref ChainsawBarBloodGate gate, float now)
        {
            gate.Suppressed = true;
            gate.SuppressedAt = now;
        }

        /// <summary>Every snapshot a client adopts: one without blood is the server's clear (or a
        /// state the cancel cannot predate), so it lifts the suppression; one with blood leaves it.</summary>
        internal static void NoteSnapshot(ref ChainsawBarBloodGate gate, bool snapshotBloody)
        {
            if (!snapshotBloody)
                gate.Suppressed = false;
        }

        /// <summary>Whether the bar shows the replicated <paramref name="stateBloody"/>: always on
        /// the host, and on a client unless a local cancel suppressed it less than
        /// <see cref="BarBloodSuppressSeconds"/> ago. An invalid time shows the replicated flag.</summary>
        internal static bool IsBarBloodVisible(in ChainsawBarBloodGate gate, bool stateBloody, float now)
        {
            if (!stateBloody)
                return false;
            return !gate.Suppressed || !(now - gate.SuppressedAt < BarBloodSuppressSeconds);
        }

        /// <summary>Whether a decal on <paramref name="decalLayerMask"/> (eight decal layers) draws
        /// on a renderer with <paramref name="renderingLayerMask"/>: always while the HDRP asset has
        /// decal layers off; otherwise only when they share a decal layer. The renderer's decal
        /// layers are its bits 8-15 (<see cref="DecalLayerRenderingShift"/>); bits 0-7 are light
        /// layers and never count.</summary>
        internal static bool DecalLayersReach(bool decalLayersOn, uint decalLayerMask, uint renderingLayerMask) =>
            !decalLayersOn
            || (((renderingLayerMask >> DecalLayerRenderingShift) & 0xFFu) & decalLayerMask) != 0u;

        /// <summary><paramref name="renderingLayerMask"/> with the decal's eight layers
        /// (<paramref name="decalLayerMask"/>'s low byte) ORed into its decal byte, bits 8-15
        /// (#675 S2: the first-person prop's renderers carry only light layer 1). Its light layers
        /// and any decal layer it already has stay; a decal on no layer changes nothing.</summary>
        internal static uint WithDecalLayers(uint renderingLayerMask, uint decalLayerMask) =>
            renderingLayerMask | ((decalLayerMask & 0xFFu) << DecalLayerRenderingShift);

        /// <summary>The bloody-bar decal's roll about its own forward, in [0, 360) degrees, for the
        /// <paramref name="serial"/>-th time this saw's blood rises from clean: a fixed mix of both,
        /// so neither two saws nor two stains on one saw need look the same.</summary>
        internal static float BarDecalRollDegrees(ulong weaponId, int serial)
        {
            unchecked
            {
                uint hash = 2166136261u;
                hash = (hash ^ (uint)weaponId) * 16777619u;
                hash = (hash ^ (uint)(weaponId >> 32)) * 16777619u;
                hash = (hash ^ (uint)serial) * 16777619u;
                hash ^= hash >> 15;
                return (hash % 3600u) * 0.1f;
            }
        }

        /// <summary>BloodFX polls every live stream's pose every Update, without distance or
        /// visibility culling. More than <see cref="SprayPoseFrameTolerance"/> frames without a
        /// successful poll means the stream was evicted; a creature tick can end and reopen it.
        /// Negative or future stamps cannot establish liveness. Validate ordering before
        /// subtraction so even extreme invalid stamps cannot overflow into a fresh result.</summary>
        internal static bool IsSprayStreamStale(int frame, int lastPolledFrame) =>
            frame < 0 || lastPolledFrame < 0 || frame < lastPolledFrame
            || frame - lastPolledFrame > SprayPoseFrameTolerance;

        /// <summary>One bleeding creature's contact tick against the saw's spray (#675 S2).
        /// <paramref name="openKey"/> is the stream this side still believes open (0: none; a pose
        /// refusal or stale pose-poll stamp has already closed it here). A different creature waits while the open
        /// creature's contact still holds (<paramref name="openEnemyHeld"/>: alive and within
        /// <see cref="IsContactHeld"/>), so two creatures in one cut never close and reopen it.</summary>
        internal static ChainsawSprayTick ResolveSprayTick(int openKey, bool sameEnemy, bool sameHolder, bool openEnemyHeld)
        {
            if (openKey == 0)
                return ChainsawSprayTick.Begin;
            if (!sameEnemy)
                return openEnemyHeld ? ChainsawSprayTick.Keep : ChainsawSprayTick.ReplaceEnemy;
            return sameHolder ? ChainsawSprayTick.Pulse : ChainsawSprayTick.ReplaceHolder;
        }

        /// <summary>Whether the saw's open spray ends this frame, and why (#675 W8-C2), first cause
        /// first. <paramref name="revStopped"/> is a falling edge of the rev this peer sees while the
        /// stream is open, so the spray stops with the trigger instead of a contact hold later; a
        /// peer whose replicated rev has not yet risen never sees one and falls back to
        /// <paramref name="contactHeld"/> (<see cref="IsContactHeld"/>), at most one cut interval plus
        /// the jitter slack after the last tick.</summary>
        internal static ChainsawSprayEnd ResolveSprayEnd(
            bool enemyPresent, bool sameHolder, bool equipped, bool revStopped, bool contactHeld)
        {
            if (!enemyPresent)
                return ChainsawSprayEnd.EnemyGone;
            if (!sameHolder)
                return ChainsawSprayEnd.HolderChanged;
            if (!equipped)
                return ChainsawSprayEnd.Unequipped;
            if (revStopped)
                return ChainsawSprayEnd.Stopped;
            return contactHeld ? ChainsawSprayEnd.None : ChainsawSprayEnd.Released;
        }

        /// <summary>Whether the host's release of a <paramref name="releaseKind"/> contact on
        /// <paramref name="releaseTargetId"/> ends this peer's open <paramref name="openKind"/> effect
        /// on <paramref name="openTargetId"/> (#765 W11-A): the kinds match, and the targets too
        /// unless it is the world (a saw has one world contact, whatever its collider).</summary>
        internal static bool ReleaseEnds(
            ChainsawContactKind releaseKind, ulong releaseTargetId, ChainsawContactKind openKind, ulong openTargetId) =>
            releaseKind == openKind && (releaseKind == ChainsawContactKind.World || releaseTargetId == openTargetId);

        /// <summary>A stable, ordered mix of both network ids for BloodFX's nonzero stream key.
        /// All four halves participate, including ids above the 32-bit range.</summary>
        internal static int SprayStreamKey(ulong weaponId, ulong enemyId)
        {
            unchecked
            {
                uint hash = 2166136261u;
                hash = (hash ^ (uint)weaponId) * 16777619u;
                hash = (hash ^ (uint)(weaponId >> 32)) * 16777619u;
                hash = (hash ^ (uint)enemyId) * 16777619u;
                hash = (hash ^ (uint)(enemyId >> 32)) * 16777619u;
                return hash == 0u ? 1 : (int)hash;
            }
        }

        private static bool FinitePoint(float x, float y, float z) =>
            ChainsawRules.IsFinite(x) && ChainsawRules.IsFinite(y) && ChainsawRules.IsFinite(z);

        /// <summary>Vector length without overflowing while squaring ordinary finite inputs.</summary>
        private static float Distance(float x, float y, float z)
        {
            float scale = Math.Max(Math.Abs(x), Math.Max(Math.Abs(y), Math.Abs(z)));
            if (scale == 0f || !ChainsawRules.IsFinite(scale))
                return scale;
            x /= scale;
            y /= scale;
            z /= scale;
            return scale * (float)Math.Sqrt(x * x + y * y + z * z);
        }

        /// <summary>Clamp to [0, 1], with NaN taking zero.</summary>
        private static float Clamp01(float value)
        {
            if (!(value > 0f))
                return 0f;
            return value > 1f ? 1f : value;
        }

        /// <summary>Clamp to [0, <see cref="BlockMaxMetres"/>], with NaN taking zero.</summary>
        private static float ClampBlock(float value)
        {
            if (!(value > 0f))
                return 0f;
            return value > BlockMaxMetres ? BlockMaxMetres : value;
        }
    }

    /// <summary>
    /// This player's three chainsaw feel keys (#675 W8-C1), bound in <c>[Weapon: Chainsaw]</c> by
    /// <c>ArmoryContentConfig</c> and read by the owner's first-person contact and every peer's cut sound. They
    /// only shape this player's own game and are never sent, which is why they live here and not
    /// on the host-decided <c>ChainsawTuning</c>. Each setter holds its value to the key's range,
    /// NaN taking the default.
    /// </summary>
    internal static class ChainsawContactFeel
    {
        internal const float DefaultKick = 1f, MaxKick = 3f;
        internal const float DefaultShake = 1f, MaxShake = 3f;
        internal const float DefaultContactVolume = 0.6f, MaxContactVolume = 1f;

        private static float _kick = DefaultKick;
        private static float _shake = DefaultShake;
        private static float _contactVolume = DefaultContactVolume;

        /// <summary>The first-person kick's size, built in at <see cref="DefaultKick"/> (#820); 0 disables it.</summary>
        internal static float Kick
        {
            get => _kick;
            set => _kick = ClampKick(value);
        }

        /// <summary>The camera shake's size, built in at <see cref="DefaultShake"/> (#820); 0 disables it.</summary>
        internal static float Shake
        {
            get => _shake;
            set => _shake = ClampShake(value);
        }

        /// <summary>The volume of the cut sound of every chainsaw this player hears (#675 W8-C3),
        /// built in at <see cref="DefaultContactVolume"/> (#820); 0 disables it.</summary>
        internal static float ContactVolume
        {
            get => _contactVolume;
            set => _contactVolume = ClampContactVolume(value);
        }

        internal static float ClampKick(float value) => ClampRange(value, 0f, MaxKick, DefaultKick);

        internal static float ClampShake(float value) => ClampRange(value, 0f, MaxShake, DefaultShake);

        internal static float ClampContactVolume(float value) =>
            ClampRange(value, 0f, MaxContactVolume, DefaultContactVolume);

        /// <summary><paramref name="value"/> held to [<paramref name="min"/>, <paramref name="max"/>];
        /// NaN takes <paramref name="fallback"/>.</summary>
        internal static float ClampRange(float value, float min, float max, float fallback)
        {
            if (float.IsNaN(value))
                return fallback;
            return value < min ? min : value > max ? max : value;
        }
    }
}
