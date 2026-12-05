using System;
using System.Globalization;
using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The local chainsaw holder's contact feel on the first-person viewmodel (#675 W8-C1): the
    /// bar is blocked at what it touches, the viewmodel kicks when the running chain meets a wall,
    /// crate or creature, and the camera shakes with it. Owner only, from the LateUpdate tick
    /// (<c>WeaponFirstPersonAnimation.ApplyChainsawBite</c> calls <see cref="Step"/> last), and
    /// nothing here is networked: damage and the world contact verdict stay the host's.
    ///
    /// <b>Block.</b> Every frame, idle or revving, one sphere cast runs from the bar's base (pulled
    /// back to the eye plane, <see cref="ChainsawRules.PullBackToEyePlane"/>) toward the tip on the
    /// world contact's mask. The tip's penetration past the hit
    /// (<see cref="ChainsawContactRules.BlockPullBackMetres"/>) pulls the arms back along the bar,
    /// up at once and released exponentially (<see cref="ChainsawContactRules.StepBlock"/>). The
    /// probe measures the bar as this frame's bite left it and <i>before</i> this frame's own
    /// shift, and the arms are restored before every frame, so the block never measures itself.
    ///
    /// <b>Kick.</b> Only while revving. An event is the probe going from no hit to a hit, or a
    /// contact tick of the host's for this holder (<see cref="NoteTick"/>); a creature tick in the
    /// same frame as a plain one counts once, as the creature's, and an event within
    /// <see cref="ChainsawContactRules.KickMinSpacingSeconds"/> of the last is skipped. It adds a
    /// kick (<see cref="ChainsawContactRules.KickImpulse"/>) that decays
    /// (<see cref="ChainsawContactRules.StepKick"/>), moves the arms back along the bar and lifts
    /// the bar about the right hand, and hands the camera one short shake
    /// (<see cref="ChainsawContactRules.ShakeKickDegrees"/>).
    /// </summary>
    internal static class ChainsawFirstPersonContact
    {
        private static float _block;
        private static float _kick;
        private static bool _inContact;
        private static bool _tickPending;
        private static bool _creatureTickPending;
        private static float _lastKickAt = float.NegativeInfinity;
        private static bool _yawPositive;
        /// <summary>The last frame the probe hit, for the contact's hysteresis
        /// (<see cref="ChainsawContactRules.IsContactOnset"/>), and whether the next block large
        /// enough to log is a new contact episode's start line
        /// (<see cref="ChainsawContactRules.IsBlockLogRearmed"/>): one line per episode, however
        /// the idle sway carries the target about the logging threshold.</summary>
        private static float _lastHitAt = float.NegativeInfinity;
        private static bool _blockLogArmed = true;
        private static Collider _probeCollider;
        /// <summary>Scratch for the embedded-origin overlap, one slot read per frame.</summary>
        private static readonly Collider[] OriginOverlap = new Collider[4];

        /// <summary>Whether the bar's probe holds the world (<see cref="ChainsawContactRules.IsBlockContactHeld"/>):
        /// the tip is at or past a surface within <see cref="ChainsawContactRules.BlockContactClearanceMetres"/>,
        /// or was a moment ago, so a sway around the surface does not stutter the cut sound.</summary>
        internal static bool InContact => _inContact;

        /// <summary>The collider the probe last hit (#675 W8-C3), kept through the contact's hold so
        /// the contact loop can classify it; null until the probe hits something and after
        /// <see cref="Clear"/>. Unity-null once its object is destroyed.</summary>
        internal static Collider ProbeCollider => _probeCollider;

        /// <summary>The frame the probe last ran with a bar (<c>Time.frameCount</c>); int.MinValue
        /// when it never has or was cleared. A frame <see cref="Step"/> returns from early, or runs
        /// without bar seats, never stamps, so <see cref="ChainsawContactAudioRules.IsProbeLive"/>
        /// tells a probe that is not running from one that sees no wall.</summary>
        internal static int LastProbeFrame { get; private set; } = int.MinValue;

        /// <summary>A host contact tick for this local holder arrived (<paramref name="creature"/>:
        /// a creature's). Consumed by the next <see cref="Step"/>, so the plain and the creature
        /// notification of one creature tick are one event, the creature's.</summary>
        internal static void NoteTick(bool creature)
        {
            _tickPending = true;
            if (creature)
                _creatureTickPending = true;
        }

        /// <summary>Forgets the block, the kick and the contact, wherever the bite is cleared.</summary>
        internal static void Clear()
        {
            _block = 0f;
            _kick = 0f;
            _inContact = false;
            _tickPending = false;
            _creatureTickPending = false;
            _lastKickAt = float.NegativeInfinity;
            _lastHitAt = float.NegativeInfinity;
            _blockLogArmed = true;
            _probeCollider = null;
            LastProbeFrame = int.MinValue;
        }

        /// <summary>
        /// One frame (#675 W8-C1), after the bite has posed the prop. <paramref name="barBase"/>
        /// and <paramref name="barTip"/> are the bar's world seats on that pose and
        /// <paramref name="biteShift"/> is the arms shift the bite is about to apply, so the tip is
        /// measured where it will be; <paramref name="hasBar"/> is false on a prop whose bar seats
        /// mean nothing, which has no probe and so no block or onset. Rotates the prop for the
        /// kick's bar-up pitch and returns the arms shift the block and the kick add to the bite's
        /// (along the bar, backward); the caller applies the one combined shift.
        /// </summary>
        internal static Vector3 Step(
            PlayerControllerB player, Transform propRoot, Transform view, bool hasBar, Vector3 barBase, Vector3 barTip,
            Vector3 biteShift, bool revving, float now, float deltaTime)
        {
            bool creatureTick = _creatureTickPending;
            bool tick = _tickPending || creatureTick;
            _tickPending = false;
            _creatureTickPending = false;

            Vector3 forward = view.forward;
            Vector3 barDirection = forward;
            bool hit = false, originInside = false;
            Collider probeCollider = null;
            float penetration = 0f;
            if (hasBar)
            {
                Vector3 baseShifted = barBase + biteShift;
                Vector3 tipShifted = barTip + biteShift;
                Vector3 axis = tipShifted - baseShifted;
                float length = axis.magnitude;
                if (length > 1e-3f)
                {
                    LastProbeFrame = Time.frameCount;
                    barDirection = axis / length;
                    Vector3 eye = view.position;
                    // Pulled back along the bar, as the host's world probe is, so the cast stays on
                    // the bar's line and the penetration is measured on the axis the block moves.
                    float back = ChainsawRules.PullBackToEyePlane(
                        baseShifted.x, baseShifted.y, baseShifted.z,
                        barDirection.x, barDirection.y, barDirection.z,
                        eye.x, eye.y, eye.z,
                        ChainsawRules.WorldProbeBackMaxMetres);
                    Vector3 origin = baseShifted - barDirection * back;
                    float reach = length + back;
                    int mask = ChainsawDriver.WorldContactLayerMask(StartOfRound.Instance);
                    // A sphere cast misses a collider that already overlaps its start, so an
                    // embedded origin is contact over the whole cast; its overlap names the
                    // collider the contact is on.
                    int embedded = Physics.OverlapSphereNonAlloc(
                        origin, ChainsawContactRules.BlockProbeRadiusMetres, OriginOverlap, mask,
                        QueryTriggerInteraction.Ignore);
                    if (embedded > 0)
                    {
                        hit = true;
                        originInside = true;
                        penetration = reach;
                        probeCollider = OriginOverlap[0];
                        Array.Clear(OriginOverlap, 0, embedded < OriginOverlap.Length ? embedded : OriginOverlap.Length);
                    }
                    else
                    {
                        hit = Physics.SphereCast(
                            origin,
                            ChainsawContactRules.BlockProbeRadiusMetres,
                            barDirection,
                            out RaycastHit info,
                            reach + ChainsawContactRules.BlockContactClearanceMetres,
                            mask,
                            QueryTriggerInteraction.Ignore);
                        if (hit)
                        {
                            penetration = reach - info.distance;
                            probeCollider = info.collider;
                        }
                    }
                }
            }

            // Hysteresis (#675 W8-C1): an idle sway of a centimetre around the surface flaps the
            // raw probe, which must neither re-fire the kick onset nor stutter the contact sound.
            bool onset = ChainsawContactRules.IsContactOnset(hit, now, _lastHitAt);
            _inContact = ChainsawContactRules.IsBlockContactHeld(hit, now, _lastHitAt);
            float target = hit ? ChainsawContactRules.BlockPullBackMetres(penetration) : 0f;
            // Before the hit stamp below: a hit after a long miss starts a new episode, and its first
            // block large enough to log is the one start line (#675 W8-C1).
            bool logBlockStart = ChainsawContactRules.StepBlockLog(ref _blockLogArmed, hit, target, now, _lastHitAt);
            if (hit)
            {
                _lastHitAt = now;
                _probeCollider = probeCollider;
            }

            _block = ChainsawContactRules.StepBlock(_block, target, deltaTime);
            if (logBlockStart)
            {
                CultureInfo invariant = CultureInfo.InvariantCulture;
                Plugin.Log?.LogInfo(
                    $"[Chainsaw] block start penetration={penetration.ToString("F3", invariant)} " +
                    $"pull={target.ToString("F3", invariant)} revving={(revving ? "true" : "false")}" +
                    (originInside ? " origin=inside" : string.Empty));
            }

            _kick = ChainsawContactRules.StepKick(_kick, deltaTime);
            if (revving && (onset || tick) && now - _lastKickAt >= ChainsawContactRules.KickMinSpacingSeconds)
            {
                _lastKickAt = now;
                float impulse = ChainsawContactRules.KickImpulse(creatureTick, ChainsawContactFeel.Kick);
                if (impulse > _kick)
                    _kick = impulse;
                AddCameraShake(player, creatureTick);
            }

            Vector3 shift = -barDirection * _block;
            if (_kick > 0f)
            {
                shift -= barDirection * ChainsawContactRules.KickBackTravelMetres(_kick);
                Transform parent = propRoot.parent;
                if (parent != null)
                {
                    // The wall lift's turn: AngleAxis(-deg, right) raises the bar, about the right hand.
                    Quaternion parentRotation = parent.rotation;
                    Quaternion lift = Quaternion.AngleAxis(-ChainsawContactRules.KickLiftDegrees(_kick), view.right);
                    Quaternion localLift = Quaternion.Inverse(parentRotation) * lift * parentRotation;
                    propRoot.localPosition = localLift * propRoot.localPosition;
                    propRoot.localRotation = localLift * propRoot.localRotation;
                }
            }

            return shift;
        }

        /// <summary>One short camera shake: the recoil spring's kick with no permanent climb, a
        /// quick recovery and no feel multiplier (the global <c>Recoil Strength</c> is already in the
        /// kick), alternating its yaw side. Nothing is queued when either scale is 0.</summary>
        private static void AddCameraShake(PlayerControllerB player, bool creature)
        {
            ChainsawContactRules.ShakeKickDegrees(
                creature,
                ChainsawContactFeel.Shake,
                WeaponRecoil.FeelMultiplier(null),
                _yawPositive,
                out float pitch,
                out float yaw);
            _yawPositive = !_yawPositive;
            if (pitch == 0f && yaw == 0f)
                return;

            WeaponRecoil.EnsureDriver(player)?.AddKick(
                pitch,
                yaw,
                ChainsawContactRules.ShakeCameraRecoverySpeed,
                ChainsawContactRules.ShakeBloomRecoverySpeed,
                0f,
                1f);
        }
    }
}
