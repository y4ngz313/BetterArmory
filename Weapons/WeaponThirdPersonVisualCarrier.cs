using System;
using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Keeps the visible world model in the authored two-hand frame while a third-person
    /// presentation owns the player body. The networked item root remains parented to
    /// <c>ServerItemHolder</c>; only the consumer-owned visual child is moved.
    ///
    /// Kar98K needs this because its action animation releases the dominant/right hand to work the
    /// bolt while the support/left hand carries the rifle. Letting the ordinary item hierarchy
    /// follow hand.R would drag the complete rifle through the bolt motion. A one-handed row
    /// (<see cref="WeaponLandmarks.OneHandedCarry"/>, the crowbar and the machete) is seated on hand.R alone.
    /// </summary>
    [DefaultExecutionOrder(10000)]
    internal sealed class WeaponThirdPersonVisualCarrier : MonoBehaviour
    {
        private const float CalibrationDelaySeconds = 0.14f;
        private const float CalibrationWarningSeconds = 2f;
        private const float PalmSeatAlongFingers = 0.04f;
        private const float PalmSeatIntoPalm = -0.01f;
        private const float MinimumScale = 0.78f;
        private const float MaximumScale = 1.22f;
        private const string LeftBodyHandPath =
            "spine/spine.001/spine.002/spine.003/shoulder.L/arm.L_upper/arm.L_lower/hand.L";
        private const string RightBodyHandPath =
            "spine/spine.001/spine.002/spine.003/shoulder.R/arm.R_upper/arm.R_lower/hand.R";

        /// <summary>The held item the visual root hangs under.
        ///
        /// WIDENED from <c>Y4NGZWeaponBase</c> to <c>GrabbableObject</c> on 2026-08-07 (#68), and
        /// the widening is behaviour-preserving BY INSPECTION: the only members read off it here are
        /// <c>isHeld</c> and <c>playerHeldBy</c>, both declared on <c>GrabbableObject</c>, plus
        /// <c>Component</c>'s own <c>transform</c> / <c>gameObject</c> / <c>GetComponent</c>.
        /// <c>Y4NGZWeaponBase : GrabbableObject</c>, so the four weapons already using this carrier
        /// resolve the same members on the same instances.
        ///
        /// The narrower type was not a safety property, it was an accident of which generation
        /// needed the carrier first — and it silently excluded the whole CLONE generation. The
        /// Revolver's held component is a <c>Y4NGZWeaponItem</c>, a plain <c>MonoBehaviour</c>
        /// riding alongside the vanilla <c>ShotgunItem</c> on the item root, so the old signature
        /// could not have been satisfied by it at any point: the Revolver could not have had a
        /// carrier even once its landmark row existed.</summary>
        private GrabbableObject _weapon;
        private PlayerControllerB _player;
        private WeaponLandmarks _landmarks;
        private Transform _visualRoot;
        private Transform _leftHand;
        private Transform _rightHand;
        private Transform[] _hiddenDescendants = Array.Empty<Transform>();
        private Vector3[] _hiddenOriginalScales = Array.Empty<Vector3>();

        private Vector3 _originalLocalPosition;
        private Quaternion _originalLocalRotation;
        private Vector3 _originalLocalScale;

        private Transform _carrierHand;
        private Vector3 _carrierAnchorPosition;
        private Quaternion _carrierAnchorRotation;
        private Vector3 _carrierLocalScale;
        private float _calibrateAt;
        private float _calibrationDeadline;
        private bool _calibrationWarned;
        private bool _bound;
        private bool _calibrated;
        private bool _released;

        /// <summary>The full-body left arm above <see cref="_leftHand"/> (<c>arm.L_lower</c>, then
        /// <c>arm.L_upper</c>), the parents of the bone <see cref="LeftBodyHandPath"/> names,
        /// resolved once per bind; and whether this seat re-anchors that arm under a pitch pose
        /// (two hands on the weapon, carried by hand.R, so hand.L is free to follow it).</summary>
        private Transform _leftLowerArm;
        private Transform _leftUpperArm;
        private bool _reanchorsLeftArm;
        /// <summary>The right palm seat the calibrated solve pinned, in the visual root's rotation
        /// frame, world units: the pivot a pitch pose turns the weapon about.</summary>
        private Vector3 _palmSeatInRoot;
        /// <summary>The pitch pose the third-person animation hands over every frame
        /// (<see cref="SetPitchPose"/>, #765 W9-B/E), degrees.</summary>
        private float _poseLiftDegrees;
        private float _poseContactPitchDegrees;
        /// <summary>The left arm was re-anchored last frame, and the local rotations that solve left
        /// on <c>arm.L_upper</c> and <c>arm.L_lower</c>: an arm still holding exactly those was not
        /// re-posed by the animator since (a culled or skipped frame), so it is not re-anchored again
        /// on top of itself.</summary>
        private bool _armPosed;
        private Quaternion _armPosedUpperLocal;
        private Quaternion _armPosedLowerLocal;

        /// <summary>True once the model-to-hand pose has been cached from the Hold frame. The rest
        /// pose (#474) waits on this: lowering the body before calibration would cache the lowered
        /// frame as the grip.</summary>
        internal bool IsCalibrated => _bound && !_released && _calibrated;

        internal static WeaponThirdPersonVisualCarrier Attach(
            GrabbableObject weapon,
            PlayerControllerB player,
            WeaponLandmarks landmarks)
        {
            // Say why, out loud. This early return was silent from the day it was written, and
            // between 2026-07-30 and 2026-08-01 that silence let "the carrier is placing the
            // model" stand as a belief while WeaponLandmarks.Kar98K carried HasSupportGrip=false
            // and the carrier had in fact never run once. A declining Attach is the only evidence
            // that exists for a component that never reaches LateUpdate, so it logs at a level
            // that reaches disk.
            if (weapon == null || player == null || landmarks == null ||
                !landmarks.CanSeatThirdPersonCarrier)
            {
                Plugin.Log?.LogWarning(
                    "[Y4NGZWeapons.TP] visual carrier declined: " +
                    $"weapon={(weapon != null)} player={(player != null)} " +
                    $"landmarks={(landmarks != null)} " +
                    $"hasSupportGrip={(landmarks != null && landmarks.HasSupportGrip)} " +
                    $"oneHandedCarry={(landmarks != null && landmarks.OneHandedCarry)} " +
                    $"visualRoot='{(landmarks != null ? landmarks.VisualRootName : null)}'. " +
                    "The world model will be left on the ordinary held-item hierarchy.");
                return null;
            }

            WeaponThirdPersonVisualCarrier carrier =
                weapon.GetComponent<WeaponThirdPersonVisualCarrier>();
            if (carrier == null)
                carrier = weapon.gameObject.AddComponent<WeaponThirdPersonVisualCarrier>();
            carrier.Bind(weapon, player, landmarks);
            return carrier;
        }

        /// <summary>
        /// The chainsaw's wall lift and contact pitch for this frame (#765 W9-B/E), degrees:
        /// LateUpdate turns the seated weapon about the right palm seat by lift minus contact pitch
        /// (positive lifts the bar), around the holder's left (<c>-player.transform.right</c>), and
        /// re-anchors hand.L where it sat on the weapon. Both 0 is the plain seat. A non-finite value
        /// is 0.
        /// </summary>
        internal void SetPitchPose(float liftDegrees, float contactPitchDegrees)
        {
            _poseLiftDegrees = ChainsawRules.IsFinite(liftDegrees) ? liftDegrees : 0f;
            _poseContactPitchDegrees = ChainsawRules.IsFinite(contactPitchDegrees) ? contactPitchDegrees : 0f;
        }

        internal void Release()
        {
            if (_released)
                return;

            _released = true;
            RestoreVisualRoot();
            Destroy(this);
        }

        private void Bind(
            GrabbableObject weapon,
            PlayerControllerB player,
            WeaponLandmarks landmarks)
        {
            if (_bound)
                RestoreVisualRoot();

            _weapon = weapon;
            _player = player;
            _landmarks = landmarks;
            _visualRoot = FindDeep(weapon.transform, landmarks.VisualRootName);
            Transform bodyRoot = player.playerBodyAnimator != null
                ? player.playerBodyAnimator.transform
                : player.transform;
            // The player hierarchy also contains ScavengerModelArmsOnly/metarig/hand.*. A deep
            // name search can therefore bind the camera-space FP hands and put the world rifle at
            // the camera. The carrier must use the full-body hands addressed by the TP clips.
            _leftHand = bodyRoot.Find(LeftBodyHandPath);
            _rightHand = bodyRoot.Find(RightBodyHandPath);

            if (_visualRoot == null || _leftHand == null || _rightHand == null)
            {
                Plugin.Log?.LogWarning(
                    "[Y4NGZWeapons.TP] Kar98K visual carrier could not resolve " +
                    $"visual={(_visualRoot != null)} left={(_leftHand != null)} " +
                    $"right={(_rightHand != null)}.");
                _bound = false;
                _released = true;
                Destroy(this);
                return;
            }

            // The hand the model is cached against must be the one the weapon never leaves. On the
            // Kar98K that is hand.L (the right hand works the bolt); on a magazine-fed weapon it is
            // hand.R, because the LEFT hand is the one that goes to the magazine pouch and back.
            _carrierHand = landmarks.DominantHandCarries ? _rightHand : _leftHand;
            // The left arm's bones are hand.L's parents by the path above; no second search.
            _leftLowerArm = _leftHand.parent;
            _leftUpperArm = _leftLowerArm != null ? _leftLowerArm.parent : null;
            _reanchorsLeftArm = landmarks.DominantHandCarries && landmarks.HasSupportGrip && !landmarks.OneHandedCarry;
            _poseLiftDegrees = 0f;
            _poseContactPitchDegrees = 0f;
            _armPosed = false;

            BindHiddenDescendants();

            _originalLocalPosition = _visualRoot.localPosition;
            _originalLocalRotation = _visualRoot.localRotation;
            _originalLocalScale = _visualRoot.localScale;
            _calibrateAt = Time.unscaledTime + CalibrationDelaySeconds;
            _calibrationDeadline = _calibrateAt + CalibrationWarningSeconds;
            _calibrationWarned = false;
            _calibrated = false;
            _released = false;
            _bound = true;
        }

        private void LateUpdate()
        {
            if (!_bound || _released)
                return;

            if (_weapon == null || _player == null || _visualRoot == null ||
                !_weapon.isHeld || _weapon.playerHeldBy != _player)
            {
                Release();
                return;
            }

            // Before the calibration gate on purpose: the charger has to stay hidden for the whole
            // session, including the settling frames before the solve lands.
            SuppressHiddenDescendants();

            if (!_calibrated)
            {
                if (Time.unscaledTime < _calibrateAt)
                    return;
                if (!TryCalibrate())
                {
                    // A carrier that binds but never calibrates leaves the model on the ordinary
                    // held-item hierarchy and looks, in a log, exactly like a carrier that was
                    // never attached. Say so once rather than retry in silence.
                    if (!_calibrationWarned && Time.unscaledTime >= _calibrationDeadline)
                    {
                        _calibrationWarned = true;
                        Plugin.Log?.LogWarning(
                            "[Y4NGZWeapons.TP] visual carrier bound but has not calibrated after " +
                            $"{CalibrationWarningSeconds:F1}s — grip separations are still under " +
                            $"{_landmarks.MinimumGripSeparation:F3}m. The world model is unplaced.");
                    }
                    return;
                }
            }

            // Once the approved Hold frame has established the model-to-hand transform, never let
            // the WORKING hand's motion pull the networked weapon root around — bolt work on the
            // Kar98K, a magazine trip on the X18 and MX16A4.
            _visualRoot.localScale = _carrierLocalScale;
            _visualRoot.SetPositionAndRotation(
                _carrierHand.TransformPoint(_carrierAnchorPosition),
                _carrierHand.rotation * _carrierAnchorRotation);

            // The chainsaw's wall lift and contact pitch (#765 W9-B/E) on top of the seat; a zero
            // pose leaves exactly the seat above.
            float pitchDegrees = _poseLiftDegrees - _poseContactPitchDegrees;
            if (pitchDegrees != 0f)
                ApplyPitchPose(pitchDegrees);
            else
                _armPosed = false;
        }

        /// <summary>
        /// Turns the seated visual root by <paramref name="pitchDegrees"/> about the right palm seat
        /// (<see cref="_palmSeatInRoot"/>), around <c>-player.transform.right</c>, so a positive
        /// pitch lifts the bar (#765 W9-B/E). hand.L is recorded on the weapon before the turn (its
        /// position and rotation relative to the visual root, which the turn carries rigidly), the
        /// full-body left arm is solved to that point after it
        /// (<see cref="ArmTwoBoneSolver.Solve"/>), and hand.L takes its recorded relation back, so
        /// the left hand stays on the front handle. An arm whose <c>arm.L_upper</c> and
        /// <c>arm.L_lower</c> still hold exactly the local rotations the last solve left was not
        /// written by the animator this frame (culled or skipped), so it keeps that result rather
        /// than being recorded, turned and solved again: a body that moved meanwhile carries the
        /// solved arm along, and hand.L's rotation never gathers a second turn. A stored local
        /// rotation reads back bit for bit, hence the exact compare. No allocation.
        /// </summary>
        private void ApplyPitchPose(float pitchDegrees)
        {
            Vector3 pivot = _visualRoot.position + _visualRoot.rotation * _palmSeatInRoot;
            Quaternion turn = Quaternion.AngleAxis(pitchDegrees, -_player.transform.right);
            bool reanchor = _reanchorsLeftArm && _leftUpperArm != null && _leftLowerArm != null
                && !(_armPosed
                    && _leftUpperArm.localRotation.Equals(_armPosedUpperLocal)
                    && _leftLowerArm.localRotation.Equals(_armPosedLowerLocal));
            Vector3 handPosition = reanchor ? _leftHand.position : Vector3.zero;
            Quaternion handRotation = reanchor ? _leftHand.rotation : Quaternion.identity;

            _visualRoot.SetPositionAndRotation(
                pivot + turn * (_visualRoot.position - pivot),
                turn * _visualRoot.rotation);

            if (!reanchor)
                return;

            if (!ArmTwoBoneSolver.Solve(_leftUpperArm, _leftLowerArm, _leftHand, pivot + turn * (handPosition - pivot), 1f))
            {
                _armPosed = false;
                return;
            }

            _leftHand.rotation = turn * handRotation;
            _armPosedUpperLocal = _leftUpperArm.localRotation;
            _armPosedLowerLocal = _leftLowerArm.localRotation;
            _armPosed = true;
        }

        /// <summary>
        /// Resolve the prop children this weapon declares unfit for a third-person presentation.
        /// Failing to find one is worth a line but not worth abandoning the carrier: the rifle
        /// being placed correctly matters more than the charger being hidden.
        /// </summary>
        private void BindHiddenDescendants()
        {
            _hiddenDescendants = Array.Empty<Transform>();
            _hiddenOriginalScales = Array.Empty<Vector3>();

            string[] names = _landmarks?.ThirdPersonHiddenDescendants;
            if (names == null || names.Length == 0)
                return;

            Transform propRoot = string.IsNullOrEmpty(_landmarks.PropAnimationRoot)
                ? _visualRoot
                : FindDeep(_visualRoot, _landmarks.PropAnimationRoot);
            if (propRoot == null)
            {
                Plugin.Log?.LogWarning(
                    "[Y4NGZWeapons.TP] visual carrier could not resolve prop root " +
                    $"'{_landmarks.PropAnimationRoot}'; third-person part suppression is off.");
                return;
            }

            var found = new System.Collections.Generic.List<Transform>(names.Length);
            var scales = new System.Collections.Generic.List<Vector3>(names.Length);
            foreach (string name in names)
            {
                Transform child = FindDeep(propRoot, name);
                if (child == null)
                {
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZWeapons.TP] visual carrier could not resolve '{name}' under " +
                        $"'{propRoot.name}'; it will stay visible in third person.");
                    continue;
                }
                found.Add(child);
                scales.Add(child.localScale);
            }

            _hiddenDescendants = found.ToArray();
            _hiddenOriginalScales = scales.ToArray();
        }

        /// <summary>
        /// Re-hide the declared parts every frame. The prop Animator rewrites their
        /// <c>m_LocalScale</c> whenever a reload state is playing, so a one-shot at Bind would be
        /// undone on the first reload — which is the only time they are visible at all.
        /// [DefaultExecutionOrder(10000)] is what puts this after the Animator.
        /// </summary>
        private void SuppressHiddenDescendants()
        {
            for (int i = 0; i < _hiddenDescendants.Length; i++)
            {
                Transform child = _hiddenDescendants[i];
                if (child != null)
                    child.localScale = Vector3.zero;
            }
        }

        private void RestoreHiddenDescendants()
        {
            for (int i = 0; i < _hiddenDescendants.Length && i < _hiddenOriginalScales.Length; i++)
            {
                Transform child = _hiddenDescendants[i];
                if (child != null)
                    child.localScale = _hiddenOriginalScales[i];
            }

            _hiddenDescendants = Array.Empty<Transform>();
            _hiddenOriginalScales = Array.Empty<Vector3>();
        }

        /// <summary>
        /// Where the authored grips seat the visual root on a posed body: the result of
        /// <see cref="TrySolveSeat"/>. The pose and scale are what the carrier writes; the rest is
        /// what its calibration line reports.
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
            /// <summary>Distance between the two palm seats, metres.</summary>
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
        }

        private bool TryCalibrate()
        {
            if (!TrySolveSeat(_rightHand, _leftHand, _player.transform.up, _landmarks,
                    _originalLocalScale, out CarrierSeat seat))
            {
                _calibrateAt = Time.unscaledTime + 0.1f;
                return false;
            }

            _visualRoot.localScale = seat.LocalScale;
            _visualRoot.SetPositionAndRotation(seat.Position, seat.Rotation);

            _carrierAnchorPosition = _carrierHand.InverseTransformPoint(_visualRoot.position);
            _carrierAnchorRotation =
                Quaternion.Inverse(_carrierHand.rotation) * _visualRoot.rotation;
            _carrierLocalScale = _visualRoot.localScale;
            _palmSeatInRoot = Quaternion.Inverse(seat.Rotation) * (seat.DominantSeat - seat.Position);
            _calibrated = true;

            // supportResidual is the number worth watching. The solve pins the dominant seat
            // exactly and aligns the grip axis, so the support seat is reached for free — UNLESS
            // the scale clamp bites or a fixed scale disagrees with the hand span, and then the
            // weapon is quietly the wrong length with both hands no longer on it. A residual that
            // is not ~0 is the scale talking. solveSupportResidual is the same number before the
            // per-weapon offset; dominantResidual is what the offset moved onto the dominant seat
            // (0 when no offset is declared). A rigid offset trades one for the other and cannot
            // make their sum smaller than solveSupportResidual. A one-hand seat has no spans and no
            // residuals: all of them log 0, and rawScale 0 rather than 0/0.
            //
            // Nothing here measures whether the ROLL is right: targetUp comes from
            // player.transform.up, which is not authored data, and the rifle's own up is aligned
            // to it by construction, so no self-consistency check can catch a wrong roll. That
            // one is settled by looking at the weapon in game, not by this line.
            //
            // The holder's identity leads the line so a two-player log proves which peer's carrier
            // ran: a remote holder's (local=False) is the one observers see (#543 P12).
            //
            // Message, not Debug: [Logging.Disk] LogLevels excludes Info and Debug, so a Debug
            // line here is invisible to exactly the person trying to find out whether the solve
            // ran and what it chose.
            GameNetworkManager network = GameNetworkManager.Instance;
            PlayerControllerB localPlayer = network != null ? network.localPlayerController : null;
            Plugin.Log?.LogMessage(
                $"[Y4NGZWeapons.TP] player={_player.playerUsername}#{_player.playerClientId} " +
                $"local={_player == localPlayer} " +
                $"{_landmarks.ConfigId} world visual calibrated to authored " +
                $"grips: handSpan={seat.HandSpan:F3}m modelSpan={seat.ModelSpan:F3}m " +
                $"minSpan={seat.MinimumSpan:F3}m " +
                $"scale={seat.Scale:F3} " +
                $"rawScale={(seat.ModelSpan > 0f ? seat.HandSpan / seat.ModelSpan : 0f):F3} " +
                $"oneHandedCarry={_landmarks.OneHandedCarry} " +
                $"fixedScale={_landmarks.UsesFixedVisualScale} " +
                $"supportResidual={seat.SupportResidual:F4}m " +
                $"dominantResidual={seat.DominantResidual:F4}m " +
                $"solveSupportResidual={seat.SolveSupportResidual:F4}m " +
                $"solveResidualLandmark={seat.SolveResidualLandmark.ToString("F6")} " +
                $"offset={_landmarks.ThirdPersonOffsetPosition.ToString("F6")} " +
                $"offsetEuler={_landmarks.ThirdPersonOffsetEuler.ToString("F1")} " +
                $"rot={seat.Rotation.eulerAngles.ToString("F1")} " +
                $"carrier={(_landmarks.DominantHandCarries ? "hand.R" : "hand.L")}.");
            return true;
        }

        /// <summary>
        /// The grip solve on the full-body hands as they are posed now, writing nothing: the
        /// dominant palm seat pins the dominant grip, the grip axis follows the palm-to-palm line,
        /// <paramref name="playerUp"/> sets the roll, and the scale is the declared one or the
        /// clamped span ratio. The carrier calibrates with it, and an external weapon's local self view
        /// (#543 P12) seats the gun with it on its own Hold pose, so both put the weapon in the same
        /// place relative to the hands. A one-handed row (<see cref="WeaponLandmarks.OneHandedCarry"/>,
        /// #675) skips the solve: hand.R's rotation times the row's anchor rotation, the row's
        /// dominant palm seat on hand.R's palm seat, at <see cref="WeaponLandmarks.FixedVisualScale"/>.
        /// </summary>
        /// <param name="rightHand">The full-body hand.R (dominant seat).</param>
        /// <param name="leftHand">The full-body hand.L (support seat; its up is the roll
        /// fallback).</param>
        /// <param name="playerUp">The holder's up, <c>player.transform.up</c>.</param>
        /// <param name="landmarks">The weapon's landmark row.</param>
        /// <param name="originalLocalScale">The visual root's mounted local scale, kept by a weapon
        /// whose mount already compensates its parent's scale.</param>
        /// <param name="seat">The visual root pose and scale, with the values the calibration line
        /// reports; the spans are filled even on failure.</param>
        /// <returns>False when the hand span or the model span is under the minimum grip
        /// separation; always true for a one-handed row.</returns>
        internal static bool TrySolveSeat(Transform rightHand, Transform leftHand, Vector3 playerUp,
            WeaponLandmarks landmarks, Vector3 originalLocalScale, out CarrierSeat seat)
        {
            seat = default;
            Vector3 dominantSeat = ComputePalmSeat(rightHand, leftHand: false);
            seat.DominantSeat = dominantSeat;
            if (landmarks.OneHandedCarry)
            {
                // No palm-to-palm line to align and no span to size from, so the spans and
                // residuals stay 0, and the row's ThirdPersonOffsetPosition/Euler are not applied.
                // The same arithmetic Y4NGZCrowbarThirdPersonContactProbe draws the crowbar with.
                seat.Rotation = rightHand.rotation * landmarks.OneHandAnchorRotation;
                seat.Scale = landmarks.FixedVisualScale;
                seat.LocalScale = Vector3.one * seat.Scale;
                seat.Position = dominantSeat -
                    seat.Rotation * (landmarks.DominantGripPosition * seat.Scale);
                return true;
            }

            Vector3 supportSeat = ComputePalmSeat(leftHand, leftHand: true);
            Vector3 modelGripVector =
                landmarks.SupportGripPosition - landmarks.DominantGripPosition;
            Vector3 targetGripVector = supportSeat - dominantSeat;
            float modelSeparation = modelGripVector.magnitude;
            float targetSeparation = targetGripVector.magnitude;
            float minimumSeparation = Mathf.Max(landmarks.MinimumGripSeparation, 0.005f);
            seat.HandSpan = targetSeparation;
            seat.ModelSpan = modelSeparation;
            seat.MinimumSpan = minimumSeparation;
            if (modelSeparation < minimumSeparation ||
                targetSeparation < minimumSeparation)
            {
                return false;
            }

            Vector3 modelForward = modelGripVector / modelSeparation;
            Vector3 targetForward = targetGripVector / targetSeparation;
            Vector3 modelUp = SafeProjectedUp(Vector3.up, modelForward, Vector3.right);
            Vector3 targetUp = SafeProjectedUp(playerUp, targetForward, leftHand.up);
            Quaternion modelBasis = Quaternion.LookRotation(modelForward, modelUp);
            Quaternion targetBasis = Quaternion.LookRotation(targetForward, targetUp);
            Quaternion solvedRotation = targetBasis * Quaternion.Inverse(modelBasis);

            // A span-derived scale is only meaningful on a baseline long enough to survive palm-seat
            // error. A stacked pistol grip is not, so those weapons declare their authored size and
            // the span contributes orientation only.
            float scale = landmarks.UsesFixedVisualScale
                ? landmarks.FixedVisualScale
                : Mathf.Clamp(
                    targetSeparation / modelSeparation,
                    MinimumScale,
                    MaximumScale);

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
            seat.LocalScale = preserveMountedLocalScale
                ? originalLocalScale
                : Vector3.one * scale;

            // What the solve alone leaves at the support seat. The grip lines are aligned, so this
            // vector always lies along the model's grip line; in the landmark frame it is exactly
            // the ThirdPersonOffsetPosition that would move it onto the support hand.
            Vector3 solvedSupport = dominantSeat + solvedRotation *
                ((landmarks.SupportGripPosition - landmarks.DominantGripPosition) * scale);
            Vector3 solveResidualInLandmarkFrame =
                Quaternion.Inverse(solvedRotation) * (supportSeat - solvedSupport) / scale;

            // The per-weapon post-solve offset (#474): rotate about the dominant grip, then
            // translate in the landmark frame. Applied before the pose is cached, so it rides the
            // carrier hand like the solve itself. Zero on every row that declares none.
            Quaternion visualRotation =
                solvedRotation * Quaternion.Euler(landmarks.ThirdPersonOffsetEuler);
            Vector3 visualPosition = dominantSeat + visualRotation *
                ((landmarks.ThirdPersonOffsetPosition - landmarks.DominantGripPosition) * scale);

            seat.Position = visualPosition;
            seat.Rotation = visualRotation;
            seat.Scale = scale;
            seat.SupportResidual = Vector3.Distance(
                visualPosition + visualRotation * (landmarks.SupportGripPosition * scale),
                supportSeat);
            seat.DominantResidual = Vector3.Distance(
                visualPosition + visualRotation * (landmarks.DominantGripPosition * scale),
                dominantSeat);
            seat.SolveSupportResidual = Vector3.Distance(solvedSupport, supportSeat);
            seat.SolveResidualLandmark = solveResidualInLandmarkFrame;
            return true;
        }

        private static Vector3 ComputePalmSeat(Transform hand, bool leftHand)
        {
            if (hand == null)
                return Vector3.zero;

            string suffix = leftHand ? ".L" : ".R";
            Transform index = FindDeep(hand, "finger1" + suffix);
            Transform pinky = FindDeep(hand, "finger5" + suffix);
            if (index == null || pinky == null)
                return hand.position;

            Vector3 alongFingers =
                SafeDirection(((index.position + pinky.position) * 0.5f) - hand.position,
                    hand.forward);
            Vector3 knuckleSpan = SafeDirection(pinky.position - index.position, hand.right);
            Vector3 palmNormal = leftHand
                ? Vector3.Cross(knuckleSpan, alongFingers).normalized
                : Vector3.Cross(alongFingers, knuckleSpan).normalized;
            if (palmNormal.sqrMagnitude < 0.5f)
                palmNormal = hand.up;

            return hand.position +
                alongFingers * PalmSeatAlongFingers +
                palmNormal * PalmSeatIntoPalm;
        }

        private void RestoreVisualRoot()
        {
            if (!_bound)
                return;

            // Restore the charger even if the visual root has gone: the two are resolved
            // separately, and leaving parts scaled to zero would follow the item out of the
            // session and hide them in first person too.
            RestoreHiddenDescendants();

            if (_visualRoot == null)
            {
                _bound = false;
                _calibrated = false;
                return;
            }

            _visualRoot.localPosition = _originalLocalPosition;
            _visualRoot.localRotation = _originalLocalRotation;
            _visualRoot.localScale = _originalLocalScale;
            _bound = false;
            _calibrated = false;
        }

        private void OnDestroy()
        {
            if (!_released)
                RestoreVisualRoot();
        }

        private static Transform FindDeep(Transform root, string name)
        {
            if (root == null || string.IsNullOrEmpty(name))
                return null;
            if (string.Equals(root.name, name, StringComparison.Ordinal))
                return root;

            foreach (Transform child in root)
            {
                Transform match = FindDeep(child, name);
                if (match != null)
                    return match;
            }
            return null;
        }

        private static Vector3 SafeProjectedUp(
            Vector3 preferred,
            Vector3 forward,
            Vector3 fallback)
        {
            Vector3 projected = Vector3.ProjectOnPlane(preferred, forward);
            if (projected.sqrMagnitude < 0.000001f)
                projected = Vector3.ProjectOnPlane(fallback, forward);
            if (projected.sqrMagnitude < 0.000001f)
                projected = Vector3.Cross(forward, Vector3.right);
            return projected.normalized;
        }

        private static Vector3 SafeDirection(Vector3 preferred, Vector3 fallback)
        {
            if (preferred.sqrMagnitude > 0.000001f)
                return preferred.normalized;
            if (fallback.sqrMagnitude > 0.000001f)
                return fallback.normalized;
            return Vector3.forward;
        }
    }
}
