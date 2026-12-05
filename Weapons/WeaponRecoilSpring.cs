using System;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The camera-kick spring behind <see cref="WeaponRecoilDriver"/>, kept free of Unity so the
    /// console checks can integrate it at any frame rate (#680). Degrees throughout; pitch
    /// negative = up, the look-state convention <see cref="WeaponRecoil"/> uses.
    ///
    /// <b>Why a ramp.</b> Until #680 the whole kick landed on the look state in one frame and the
    /// spring paid it back from there. The kick receipts proved every shot was applied, yet Lawson's
    /// 2026-10-26 playtest read it as "right now it feels like there is none": a one-frame snap is
    /// over before the eye registers any motion. Each kick now reaches the camera over
    /// <see cref="RampSeconds"/> on an ease-out (fast start, soft stop) and then springs back at the
    /// weapon's own camera recovery speed, so the view visibly climbs and settles.
    ///
    /// <b>Three camera ledgers.</b> The <i>ramp</i> is kick not yet written to the look state. The
    /// <i>debt</i> is spring kick already written that recovery still owes back. The <i>climb</i> is
    /// the permanent share: written, never repaid. Recovery only ever pays back the debt, so a
    /// settle (<see cref="Settle"/>) returns exactly the debt and drops the undelivered ramp, which
    /// was never written and so is owed by nobody. What a settle leaves on the look state is the
    /// climb already delivered, the same as before the ramp existed.
    ///
    /// <b>Bloom is a fourth ledger on purpose.</b> <see cref="PendingBloomDegrees"/> is what
    /// <see cref="WeaponAccuracy"/> blooms the cone with. It takes the UNMULTIPLIED spring kick the
    /// moment the shot fires (no ramp), decays at the weapon's muzzle-settle speed through
    /// <see cref="StepBloom"/> and closes out on its own, never with the camera (so it keeps
    /// decaying on frames where <see cref="Step"/> cannot run because the look state is not
    /// writable). The feel multiplier ([Weapons] Recoil Strength times the weapon's Recoil
    /// Multiplier) and the slower camera spring-back are therefore camera feel only: the bloom a
    /// shot leaves is the shape it was when the camera spring and the bloom were one number, at
    /// every multiplier including 0.
    /// </summary>
    internal sealed class WeaponRecoilSpring
    {
        /// <summary>How long a kick takes to reach the look state, seconds: long enough to read as
        /// motion, short enough that the climb still lands before a 750 RPM rifle's next round
        /// (0.08 s).</summary>
        public const float RampSeconds = 0.05f;

        /// <summary>Below this the camera debt (and, on its own in <see cref="StepBloom"/>, the
        /// bloom) is closed out on an exact zero, so a burst always nets exactly its permanent
        /// climb.</summary>
        internal const float CompleteEpsilonDegrees = 0.01f;

        /// <summary>Floor on both recovery speeds, the floor the driver always applied.</summary>
        internal const float MinRecoverySpeed = 0.5f;

        // A ramp with less than this left after a step finishes on that step, so float rounding in
        // the countdown cannot leave a frame that delivers nothing but keeps the ramp alive.
        private const float RampEndToleranceSeconds = 1e-5f;

        private float _rampPitch;
        private float _rampYaw;
        private float _rampClimb;
        private float _rampSecondsLeft;
        private float _debtPitch;
        private float _debtYaw;
        private float _bloomPitch;
        private float _bloomYaw;
        private float _accumulatedClimb;
        private float _cameraRecoverySpeed = 8f;
        private float _bloomRecoverySpeed = 8f;

        /// <summary>True while any kick still has to reach the look state.</summary>
        internal bool RampActive => _rampSecondsLeft > 0f;

        /// <summary>True while anything is left to deliver, to pay back or to decay.</summary>
        internal bool Active =>
            RampActive
            || _debtPitch != 0f || _debtYaw != 0f
            || _bloomPitch != 0f || _bloomYaw != 0f;

        /// <summary>How far the muzzle is off the aim it will settle to, degrees: the unmultiplied
        /// spring kick, decaying at the bloom recovery speed.</summary>
        internal float PendingBloomDegrees =>
            MathF.Sqrt(_bloomPitch * _bloomPitch + _bloomYaw * _bloomYaw);

        /// <summary>Permanent climb written to the look state since the camera last settled,
        /// degrees (positive). Includes the feel multiplier: it is what the player saw.</summary>
        internal float AccumulatedClimbDegrees => _accumulatedClimb;

        /// <summary>
        /// Queues one kick. The camera share, scaled by <paramref name="feelMultiplier"/>, joins the
        /// ramp and restarts its window, so an overlapping kick delivers the combined remainder over
        /// a fresh <see cref="RampSeconds"/>. The bloom takes the unscaled spring kick at once, which
        /// is why a multiplier of 0 still queues: the cone must still open. A kick that adds nothing
        /// anywhere (a zero-recoil weapon) changes nothing, the recovery speeds included.
        /// </summary>
        internal void Kick(
            float pitchDegrees,
            float yawDegrees,
            float cameraRecoverySpeed,
            float bloomRecoverySpeed,
            float permanentFraction,
            float feelMultiplier)
        {
            float permanent = Clamp01(permanentFraction);
            float feel = feelMultiplier > 0f ? feelMultiplier : 0f;
            float springPitch = pitchDegrees * (1f - permanent);
            float rampPitch = springPitch * feel;
            float rampYaw = yawDegrees * feel;
            float rampClimb = pitchDegrees * permanent * feel;

            bool camera = rampPitch != 0f || rampYaw != 0f || rampClimb != 0f;
            bool bloom = springPitch != 0f || yawDegrees != 0f;
            if (!camera && !bloom)
                return;

            if (camera)
            {
                _rampPitch += rampPitch;
                _rampYaw += rampYaw;
                _rampClimb += rampClimb;
                _rampSecondsLeft = RampSeconds;
            }

            _bloomPitch += springPitch;
            _bloomYaw += yawDegrees;
            _cameraRecoverySpeed = AtLeast(cameraRecoverySpeed, MinRecoverySpeed);
            _bloomRecoverySpeed = AtLeast(bloomRecoverySpeed, MinRecoverySpeed);
        }

        /// <summary>
        /// Advances the camera ramp and the debt recovery by <paramref name="deltaSeconds"/> and
        /// returns this step's whole look delta (ramp delivery plus recovery), for the driver to
        /// write in one call. Does not touch the bloom: that decays through <see cref="StepBloom"/>,
        /// which runs whether or not the look state can be written.
        /// </summary>
        internal void Step(float deltaSeconds, out float pitchDelta, out float yawDelta)
        {
            float dt = deltaSeconds > 0f ? deltaSeconds : 0f;
            pitchDelta = 0f;
            yawDelta = 0f;

            // Ease-out-quad delivery over the time left: with T seconds to go, this step leaves
            // ((T - dt) / T)^2 of the remainder, which is exactly where the continuous curve
            // 1 - (1 - t/R)^2 would be. So it is frame-rate independent and lands the exact total
            // on the deadline. The spring share moves into the debt, the climb share never does.
            if (_rampSecondsLeft > 0f)
            {
                float left = _rampSecondsLeft - dt;
                float keep = left > RampEndToleranceSeconds ? left / _rampSecondsLeft : 0f;
                float share = 1f - keep * keep;
                float springPitch = keep > 0f ? _rampPitch * share : _rampPitch;
                float springYaw = keep > 0f ? _rampYaw * share : _rampYaw;
                float climb = keep > 0f ? _rampClimb * share : _rampClimb;

                _rampPitch -= springPitch;
                _rampYaw -= springYaw;
                _rampClimb -= climb;
                _rampSecondsLeft = keep > 0f ? left : 0f;
                if (_rampSecondsLeft == 0f)
                {
                    _rampPitch = 0f;
                    _rampYaw = 0f;
                    _rampClimb = 0f;
                }

                _debtPitch += springPitch;
                _debtYaw += springYaw;
                _accumulatedClimb += Math.Abs(climb);
                pitchDelta += springPitch + climb;
                yawDelta += springYaw;
            }

            // Exponential recovery of what has been delivered, as a per-step DELTA on the look
            // state: there is no offset re-written every frame for another camera writer to stomp.
            if (_debtPitch != 0f || _debtYaw != 0f)
            {
                float settle = MathF.Exp(-_cameraRecoverySpeed * dt);
                float nextPitch = _debtPitch * settle;
                float nextYaw = _debtYaw * settle;
                pitchDelta += nextPitch - _debtPitch;
                yawDelta += nextYaw - _debtYaw;
                _debtPitch = nextPitch;
                _debtYaw = nextYaw;

                // Close out the sub-epsilon remainder so a burst nets exactly its permanent climb.
                // Starting the next burst's climb from zero keeps AccumulatedClimbDegrees meaning
                // "this burst" rather than "this session".
                if (_rampSecondsLeft <= 0f
                    && _debtPitch * _debtPitch + _debtYaw * _debtYaw
                        < CompleteEpsilonDegrees * CompleteEpsilonDegrees)
                {
                    pitchDelta -= _debtPitch;
                    yawDelta -= _debtYaw;
                    _debtPitch = 0f;
                    _debtYaw = 0f;
                    _accumulatedClimb = 0f;
                }
            }
        }

        /// <summary>
        /// Decays the bloom ledger by <paramref name="deltaSeconds"/> and closes it out on its own
        /// sub-epsilon remainder. Split from <see cref="Step"/> because the bloom never touches the
        /// look state: the driver cannot write the camera while no look owner exists (a special
        /// interact, an unspawned player), but the cone must still close, or
        /// <see cref="PendingBloomDegrees"/> would stay raised and the weapon would stay inaccurate
        /// for as long as the look state is unwritable.
        /// </summary>
        internal void StepBloom(float deltaSeconds)
        {
            if (_bloomPitch == 0f && _bloomYaw == 0f)
                return;

            float dt = deltaSeconds > 0f ? deltaSeconds : 0f;
            float settle = MathF.Exp(-_bloomRecoverySpeed * dt);
            _bloomPitch *= settle;
            _bloomYaw *= settle;
            if (_bloomPitch * _bloomPitch + _bloomYaw * _bloomYaw
                < CompleteEpsilonDegrees * CompleteEpsilonDegrees)
            {
                _bloomPitch = 0f;
                _bloomYaw = 0f;
            }
        }

        /// <summary>
        /// Settles in one step: returns the delivered spring still owed back, drops the undelivered
        /// ramp (never written, so nothing is owed), and clears bloom and climb. Applying the delta
        /// leaves the look state at the recovered aim plus the climb already delivered.
        /// </summary>
        internal void Settle(out float pitchDelta, out float yawDelta)
        {
            pitchDelta = -_debtPitch;
            yawDelta = -_debtYaw;
            _rampPitch = 0f;
            _rampYaw = 0f;
            _rampClimb = 0f;
            _rampSecondsLeft = 0f;
            _debtPitch = 0f;
            _debtYaw = 0f;
            _bloomPitch = 0f;
            _bloomYaw = 0f;
            _accumulatedClimb = 0f;
        }

        private static float Clamp01(float value) => value > 0f ? (value < 1f ? value : 1f) : 0f;

        private static float AtLeast(float value, float floor) => value > floor ? value : floor;
    }
}
