using System;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Where the authored grips seat the visual root on a posed body: the result of
    /// <see cref="WeaponCarrierSeatSolver"/>. The pose and scale are what
    /// <see cref="WeaponThirdPersonVisualCarrier"/> writes; the rest is what its calibration line
    /// reports.
    /// </summary>
    internal struct CarrierSeat
    {
        /// <summary>The visual root's world position.</summary>
        internal Vector3 Position;
        /// <summary>The visual root's world rotation.</summary>
        internal Quaternion Rotation;
        /// <summary>The visual root's local scale.</summary>
        internal Vector3 LocalScale;
        /// <summary>The grip scale, declared or solved from the hand span.</summary>
        internal float Scale;
        /// <summary>Distance between the two palm seats the solve used, metres. On a custom suit
        /// that is the vanilla reference skeleton's span (<see cref="UsesReferenceGrip"/>).</summary>
        internal float HandSpan;
        /// <summary>Distance between the two authored grips, model units.</summary>
        internal float ModelSpan;
        /// <summary>Span under which the solve refuses, metres.</summary>
        internal float MinimumSpan;
        /// <summary>Support grip to support seat after the per-weapon offset, metres.</summary>
        internal float SupportResidual;
        /// <summary>Dominant grip to dominant seat after the per-weapon offset, metres.</summary>
        internal float DominantResidual;
        /// <summary>Support grip to support seat from the solve alone, metres.</summary>
        internal float SolveSupportResidual;
        /// <summary>The solve-alone support residual in the landmark frame.</summary>
        internal Vector3 SolveResidualLandmark;
        /// <summary>The solved dominant palm seat (the right hand's), world space; the pivot of a
        /// pitch pose (#765 W9-B/E).</summary>
        internal Vector3 DominantSeat;
        /// <summary>True when the grip line came from the vanilla reference skeleton because a
        /// custom suit's hands drive the seat (#2236 W3-S1).</summary>
        internal bool UsesReferenceGrip;
        /// <summary>The custom suit's own palm-to-palm span, metres; 0 without a custom suit.</summary>
        internal float SuitHandSpan;
        /// <summary>Angle between the custom suit's palm line and the reference grip line,
        /// degrees; 0 without a custom suit. Over 90 the suit's palms have crossed.</summary>
        internal float SuitGripAngleDegrees;
    }

    /// <summary>
    /// The third-person grip solve as plain geometry: palm seats in, visual-root pose out. The
    /// carrier calibrates with it and an external weapon's local self view (#543 P12) seats its gun
    /// with it, so both put the weapon in the same place relative to the hands.
    ///
    /// <b>The grip line on a custom suit (#2236 W3-S1).</b> ModelReplacementAPI copies the vanilla
    /// body's bone rotations onto the suit's skeleton, so a suit with narrower shoulders and shorter
    /// arms puts its palms somewhere the third-person clips never authored. On The Mask Suit (30 cm
    /// narrower shoulders, 41 cm shorter arms) the palms cross 10-15 cm past each other, more than
    /// the Revolver's 7.6 cm and the X18's 4.6 cm grip spans, so a grip line read off the suit's
    /// palms points the barrel 115-150 degrees backwards into the torso (Playtest 127: Revolver
    /// yaw 155.9 against vanilla 282.4, X18 hand span 0.035 m). The vanilla metarig keeps animating
    /// under the suit and its palms are exactly where the clips put them, so on a suit the
    /// ORIENTATION, the span check and any solved scale come from the reference skeleton's palm
    /// line, and only the POSITION comes from the suit: the dominant grip is still pinned on the
    /// suit's own right palm seat. A long gun gets the same rule: a narrower suit would otherwise
    /// skew its barrel by the shoulder difference.
    /// </summary>
    internal static class WeaponCarrierSeatSolver
    {
        // The palm proxy is 40 mm from the wrist. In the stock closed glove
        // the curled fingers extend well beyond it. Keep the measured model
        // landmarks intact and move the stock pose into the finger cradle.
        // Both offsets are in model axes, in world metres.
        internal static void StockGloveOffsets(WeaponLandmarks row, CarrierSeat seat,
            out Vector3 model, out Vector3 support)
        {
            model = Vector3.zero;
            support = Vector3.zero;
            if (seat.UsesReferenceGrip)
                return;

            if (row.ConfigId == WeaponLandmarkCatalog.GrenadeLauncherId)
            {
                model = new Vector3(0f, -0.008f, 0.070f);
                support = new Vector3(-0.113f, -0.012f, -0.033f);
            }
            else if (row.ConfigId == WeaponLandmarkCatalog.FlamethrowerId)
            {
                model = new Vector3(-0.012f, 0.008f, 0.039f) * seat.Scale;
                support = new Vector3(0f, -0.039f, -0.036f) * seat.Scale;
            }
        }

        // Some fixed-size hold clips place the support palm beyond
        // the grip. Preserve the scale, right palm and rotation already solved.
        internal static Vector3 SupportShift(WeaponLandmarks row, CarrierSeat seat)
        {
            if (seat.UsesReferenceGrip ||
                (row.ConfigId != WeaponLandmarkCatalog.NetGunId &&
                 row.ConfigId != WeaponLandmarkCatalog.GrenadeLauncherId &&
                 row.ConfigId != WeaponLandmarkCatalog.Rpg7Id &&
                 row.ConfigId != WeaponLandmarkCatalog.HeavyShotgunId))
                return Vector3.zero;

            return -seat.SolveResidualLandmark * seat.Scale;
        }

        // Local travel sampled from the shipped first-person Fire_Prop at 30 Hz.
        // Advancing with the body state keeps blends, interruptions and playback
        // speed changes on the same clock as the visible arm.
        internal static float PumpTravel(float normalizedTime, int shells = 0)
        {
            // Reload1..4 all end with the same stroke, starting 20 frames
            // from the end. Each additional shell adds 26 frames beforehand.
            float frame = shells == 0 ? normalizedTime * 34f :
                38f - (1f - normalizedTime) * (95f + 26f * (shells - 1));
            return 0.10574f * (Mathf.Clamp01((frame - 18f) / 2f) -
                               Mathf.Clamp01((frame - 25f) / 4f));
        }

        // Bring the whole pose back only by the unreachable distance. Cap the
        // correction so a broken pose cannot drag the model through the torso.
        internal static Vector3 ReachCorrection(Vector3 toWrist, float reach)
        {
            float d = toWrist.magnitude;
            if (reach <= 0f || d <= reach)
                return Vector3.zero;
            return toWrist * (-Math.Min(d - reach, 0.06f) / d);
        }

        // Stock helmet half-width 0.165 m plus room for the model. Only ease the
        // shoulder out near head height. Never chase a wildly different rig.
        internal static float ShoulderClearance(float right, float height)
        {
            float vertical = Mathf.Clamp01((0.33f - Math.Abs(height)) / 0.1f);
            return Mathf.Clamp01((0.23f - right) / 0.085f) * 0.085f * vertical;
        }

        // Measured in the carrier frame. Small breathing motion keeps contact,
        // while the hand is free to leave the model during authored actions.
        internal static float SupportWeight(float travel)
        {
            float t = Mathf.Clamp01((travel - 0.025f) / 0.2f);
            return 1f - t * t * (3f - 2f * t);
        }

        /// <summary>Lower clamp of a span-solved scale.</summary>
        internal const float MinimumScale = 0.78f;
        /// <summary>Upper clamp of a span-solved scale.</summary>
        internal const float MaximumScale = 1.22f;

        /// <summary>
        /// A one-handed row (<see cref="WeaponLandmarks.OneHandedCarry"/>, #675): no palm-to-palm
        /// line to align and no span to size from, so the spans and residuals stay 0 and the row's
        /// ThirdPersonOffsetPosition/Euler are not applied. The rotation is the reference hand's
        /// (vanilla metarig hand.R) times the row's anchor rotation, so a custom humanoid bone roll
        /// never flips the weapon.
        /// </summary>
        internal static void SolveOneHand(
            Vector3 dominantSeat,
            Quaternion referenceHandRotation,
            WeaponLandmarks landmarks,
            float fixedScaleMultiplier,
            out CarrierSeat seat)
        {
            seat = default;
            seat.DominantSeat = dominantSeat;
            seat.Rotation = referenceHandRotation * landmarks.OneHandAnchorRotation;
            seat.Scale = landmarks.FixedVisualScale * fixedScaleMultiplier;
            seat.LocalScale = Vector3.one * seat.Scale;
            seat.Position = dominantSeat - seat.Rotation * (landmarks.DominantGripPosition * seat.Scale);
        }

        /// <summary>
        /// The two-hand solve: the dominant palm seat pins the dominant grip, the grip axis follows
        /// the palm-to-palm line, <paramref name="playerUp"/> sets the roll, and the scale is the
        /// declared one or the clamped span ratio.
        /// </summary>
        /// <param name="dominantSeat">The palm seat of the hand that carries the dominant grip,
        /// world space: the suit's on a custom suit.</param>
        /// <param name="supportSeat">The support palm seat of the same hands.</param>
        /// <param name="referenceDominantSeat">The vanilla metarig hand.R palm seat.</param>
        /// <param name="referenceSupportSeat">The vanilla metarig hand.L palm seat.</param>
        /// <param name="useReferenceGrip">True when a custom suit drives the hands: the grip line,
        /// the span check and a solved scale come from the reference seats.</param>
        /// <param name="playerUp">The holder's up, <c>player.transform.up</c>.</param>
        /// <param name="rollFallbackUp">Roll reference when the grip line is parallel to
        /// <paramref name="playerUp"/>: the reference hand.L's up.</param>
        /// <param name="landmarks">The weapon's landmark row.</param>
        /// <param name="fixedScaleMultiplier">Multiplies <see cref="WeaponLandmarks.FixedVisualScale"/>
        /// (1 leaves it as authored); a span-solved scale ignores it.</param>
        /// <param name="originalLocalScale">The visual root's mounted local scale, kept by a weapon
        /// whose mount already compensates its parent's scale.</param>
        /// <param name="seat">The visual root pose and scale, with the values the calibration line
        /// reports; the spans are filled even on failure.</param>
        /// <returns>False when the solve's hand span or the model span is under the minimum grip
        /// separation.</returns>
        internal static bool TrySolveTwoHand(
            Vector3 dominantSeat,
            Vector3 supportSeat,
            Vector3 referenceDominantSeat,
            Vector3 referenceSupportSeat,
            bool useReferenceGrip,
            Vector3 playerUp,
            Vector3 rollFallbackUp,
            WeaponLandmarks landmarks,
            float fixedScaleMultiplier,
            Vector3 originalLocalScale,
            out CarrierSeat seat)
        {
            seat = default;
            seat.DominantSeat = dominantSeat;

            Vector3 handGripVector = supportSeat - dominantSeat;
            Vector3 targetGripVector = useReferenceGrip
                ? referenceSupportSeat - referenceDominantSeat
                : handGripVector;
            // The support seat the solve aims at: the suit's own on vanilla, the reference line
            // carried onto the suit's dominant seat on a custom suit.
            Vector3 solveSupportSeat = useReferenceGrip ? dominantSeat + targetGripVector : supportSeat;
            Vector3 modelGripVector = landmarks.SupportGripPosition - landmarks.DominantGripPosition;
            float modelSeparation = modelGripVector.magnitude;
            float targetSeparation = targetGripVector.magnitude;
            float minimumSeparation = Mathf.Max(landmarks.MinimumGripSeparation, 0.005f);
            seat.HandSpan = targetSeparation;
            seat.ModelSpan = modelSeparation;
            seat.MinimumSpan = minimumSeparation;
            seat.UsesReferenceGrip = useReferenceGrip;
            if (useReferenceGrip)
            {
                seat.SuitHandSpan = handGripVector.magnitude;
                seat.SuitGripAngleDegrees = Vector3.Angle(handGripVector, targetGripVector);
            }

            if (modelSeparation < minimumSeparation || targetSeparation < minimumSeparation)
                return false;

            Vector3 modelForward = modelGripVector / modelSeparation;
            Vector3 targetForward = targetGripVector / targetSeparation;
            Vector3 modelUp = SafeProjectedUp(Vector3.up, modelForward, Vector3.right);
            Vector3 targetUp = SafeProjectedUp(playerUp, targetForward, rollFallbackUp);
            Quaternion modelBasis = Quaternion.LookRotation(modelForward, modelUp);
            Quaternion targetBasis = Quaternion.LookRotation(targetForward, targetUp);
            Quaternion solvedRotation = targetBasis * Quaternion.Inverse(modelBasis);

            // A span-derived scale is only meaningful on a baseline long enough to survive palm-seat
            // error. A stacked pistol grip is not, so those weapons declare their authored size and
            // the span contributes orientation only.
            float scale = landmarks.UsesFixedVisualScale
                ? landmarks.FixedVisualScale * fixedScaleMultiplier
                : Mathf.Clamp(targetSeparation / modelSeparation, MinimumScale, MaximumScale);

            // FixedVisualScale is expressed in the authored model's WORLD frame because the same
            // value drives the world-space grip offsets below. Most visual roots are mounted under
            // a unit-scaled item root, so that value is also their local scale. The Flamethrower is
            // different: ApplyFlamethrower has already divided out the clone item's inherited
            // scale while fitting the prop to the vanilla world bounds. Replacing its mounted
            // local scale (4.379 in the issue #324 capture) with the world value (1.2326) shrinks
            // the model 3.55x. Keep that accepted mounted scale; only the grip math uses 1.2326.
            bool preserveMountedLocalScale = string.Equals(
                landmarks.ConfigId,
                WeaponLandmarkCatalog.FlamethrowerId,
                StringComparison.Ordinal);
            seat.LocalScale = preserveMountedLocalScale ? originalLocalScale : Vector3.one * scale;

            // What the solve alone leaves at the support seat. The grip lines are aligned, so this
            // vector always lies along the model's grip line; in the landmark frame it is exactly
            // the ThirdPersonOffsetPosition that would move it onto the support hand.
            Vector3 solvedSupport = dominantSeat + solvedRotation * (modelGripVector * scale);
            Vector3 solveResidualInLandmarkFrame =
                Quaternion.Inverse(solvedRotation) * (solveSupportSeat - solvedSupport) / scale;

            // The per-weapon post-solve offset (#474): rotate about the dominant grip, then
            // translate in the landmark frame. Applied before the pose is cached, so it rides the
            // carrier hand like the solve itself. Zero on every row that declares none.
            Quaternion visualRotation = solvedRotation * Quaternion.Euler(landmarks.ThirdPersonOffsetEuler);
            Vector3 visualPosition = dominantSeat + visualRotation *
                ((landmarks.ThirdPersonOffsetPosition - landmarks.DominantGripPosition) * scale);

            seat.Position = visualPosition;
            seat.Rotation = visualRotation;
            seat.Scale = scale;
            seat.SupportResidual = Vector3.Distance(
                visualPosition + visualRotation * (landmarks.SupportGripPosition * scale),
                solveSupportSeat);
            seat.DominantResidual = Vector3.Distance(
                visualPosition + visualRotation * (landmarks.DominantGripPosition * scale),
                dominantSeat);
            seat.SolveSupportResidual = Vector3.Distance(solvedSupport, solveSupportSeat);
            seat.SolveResidualLandmark = solveResidualInLandmarkFrame;
            return true;
        }

        private static Vector3 SafeProjectedUp(Vector3 preferred, Vector3 forward, Vector3 fallback)
        {
            Vector3 projected = Vector3.ProjectOnPlane(preferred, forward);
            if (projected.sqrMagnitude < 0.000001f)
                projected = Vector3.ProjectOnPlane(fallback, forward);
            if (projected.sqrMagnitude < 0.000001f)
                projected = Vector3.Cross(forward, Vector3.right);
            return projected.normalized;
        }
    }
}
