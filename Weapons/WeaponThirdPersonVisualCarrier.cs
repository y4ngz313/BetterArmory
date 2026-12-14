using System;
using GameNetcodeStuff;
using UnityEngine;
using UnityEngine.Rendering;
using Y4NGZInteractions.InteractionAnimationApi;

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
    /// (<see cref="WeaponLandmarks.OneHandedCarry"/>, the crowbar, the machete and the Revolver) is seated on hand.R alone.
    /// </summary>
    [DefaultExecutionOrder(10000)]
    internal sealed class WeaponThirdPersonVisualCarrier : MonoBehaviour
    {
        private const float CalibrationDelaySeconds = 0.14f;
        private const float CalibrationWarningSeconds = 2f;
        private const float PalmSeatAlongFingers = 0.04f;
        private const float PalmSeatIntoPalm = -0.01f;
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
        private Transform _activeLeftHand;
        private Transform _activeRightHand;
        private GameObject _activeReplacementRoot;
        private GameObject _calibratedReplacementRoot;
        private bool _usingCustomSuitHands;
        private Transform[] _hiddenDescendants = Array.Empty<Transform>();
        private Vector3[] _hiddenOriginalScales = Array.Empty<Vector3>();

        private Vector3 _originalLocalPosition;
        private Quaternion _originalLocalRotation;
        private Vector3 _originalLocalScale;

        private Transform _carrierHand;
        private Vector3 _carrierAnchorPosition;
        private Vector3 _carrierAnchorOffsetUnscaled;
        private Quaternion _carrierAnchorRotation;
        private Vector3 _carrierLocalScale;
        private Vector3 _lastFinalWorldPosition;
        private Quaternion _lastFinalWorldRotation = Quaternion.identity;
        private bool _hasLastFinalWorldPose;
        private float _bindUnscaledTime;
        private float _calibrateAt;
        private float _calibrationDeadline;
        private bool _immediateCalibration;
        private Action _onCalibrated;
        private bool _beginCameraHooked;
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
        /// <summary>The look-pitch correction a <see cref="WeaponLandmarks.CancelsSpineLook"/> row
        /// runs on the body's arms before this carrier seats the weapon on them.</summary>
        private WeaponThirdPersonLookCorrection _lookCorrection;
        /// <summary>The right palm seat the calibrated solve pinned, in the visual root's rotation
        /// frame, world units: the pivot a pitch pose turns the weapon about.</summary>
        private Vector3 _palmSeatInRoot;
        private Vector3 _supportShift;
        private Vector3 _supportWristAtHold;
        private Transform _head;
        private bool _shoulderPosed;
        private Quaternion _shoulderUpperLocal;
        private Quaternion _shoulderLowerLocal;
        private Transform _pump;
        private RifleMagazinePose _magazine;
        private Quaternion _beforeReachUpper, _beforeReachLower, _beforeReachWrist, _posedWrist;
        private SupportFingerPose _supportFingers;
        private float _supportWeight;
        private Transform _pistolMagazine;
        private Animator _pistolAnimator;
        private static readonly int PumpState = Animator.StringToHash("HeavyShotgunThirdPerson.Fire");
        private static readonly int[] PumpReloadStates = {
            Animator.StringToHash("HeavyShotgunThirdPerson.Reload"),
            Animator.StringToHash("HeavyShotgunThirdPerson.Reload1"),
            Animator.StringToHash("HeavyShotgunThirdPerson.Reload2"),
            Animator.StringToHash("HeavyShotgunThirdPerson.Reload3"),
            Animator.StringToHash("HeavyShotgunThirdPerson.Reload4")
        };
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
        internal bool HasPlacedThisFrame => IsCalibrated && _placedFrame == Time.frameCount;

        internal static WeaponThirdPersonVisualCarrier Attach(
            GrabbableObject weapon,
            PlayerControllerB player,
            WeaponLandmarks landmarks,
            bool immediateCalibration = false,
            Action onCalibrated = null)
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
            carrier.Bind(weapon, player, landmarks, immediateCalibration, onCalibrated);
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

        internal void RememberDropPose()
        {
            if (IsCalibrated && _hasLastFinalWorldPose && Time.frameCount - _placedFrame <= 1 &&
                _visualRoot != null && _weapon != null && _visualRoot != _weapon.transform)
                ThirdPersonDrop.Remember(_weapon, _visualRoot, _lastFinalWorldPosition, _lastFinalWorldRotation, _releaseArms);
        }

        internal void Release()
        {
            if (_released)
                return;

            _released = true;
            RestoreVisualRoot();
            if (_lookCorrection != null)
                Destroy(_lookCorrection);
            Destroy(this);
        }

        private void Bind(
            GrabbableObject weapon,
            PlayerControllerB player,
            WeaponLandmarks landmarks,
            bool immediateCalibration,
            Action onCalibrated)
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

            _activeLeftHand = _leftHand;
            _activeRightHand = _rightHand;
            _activeReplacementRoot = null;
            _calibratedReplacementRoot = null;
            _usingCustomSuitHands = false;
            RefreshActiveHandTargets();

            // The left arm's bones are hand.L's parents by the path above; no second search.
            bool pistol = landmarks.ConfigId == WeaponLandmarkCatalog.X18Id;
            _supportWeight = 0f;
            _supportFingers = pistol ? new SupportFingerPose(_leftHand, SupportFingerPose.Grip.Pistol) :
                landmarks.ConfigId == WeaponLandmarkCatalog.Kar98KId ? new SupportFingerPose(_leftHand, SupportFingerPose.Grip.Rifle) :
                landmarks.ConfigId == WeaponLandmarkCatalog.GrenadeLauncherId ? new SupportFingerPose(_leftHand, SupportFingerPose.Grip.Launcher) : null;
            _pistolMagazine = pistol ? FindDeep(_visualRoot, "Mag") : null;
            _pistolAnimator = _pistolMagazine != null ? _visualRoot.GetComponentInChildren<Animator>(true) : null;
            var magazine = landmarks.ConfigId == WeaponLandmarkCatalog.MX16A4Id
                ? FindDeep(_visualRoot, "Mag") : null;
            _magazine = magazine != null ? new RifleMagazinePose(magazine, _leftHand, _visualRoot) : null;
            _pump = landmarks.ConfigId == WeaponLandmarkCatalog.HeavyShotgunId
                ? _visualRoot.Find("heavy_shotgun/pump") : null;
            _head = landmarks.ConfigId == WeaponLandmarkCatalog.Rpg7Id
                ? bodyRoot.Find("spine/spine.001/spine.002/spine.003/spine.004") : null;
            _shoulderPosed = false;
            _leftLowerArm = _leftHand.parent;
            _leftUpperArm = _leftLowerArm != null ? _leftLowerArm.parent : null;
            _reanchorsLeftArm = landmarks.DominantHandCarries && landmarks.HasSupportGrip && !landmarks.OneHandedCarry;
            _poseLiftDegrees = 0f;
            _poseContactPitchDegrees = 0f;
            _armPosed = false;
            _hasLastFinalWorldPose = false;
            if (landmarks.CancelsSpineLook)
            {
                if (_lookCorrection == null)
                    _lookCorrection = gameObject.AddComponent<WeaponThirdPersonLookCorrection>();
                _lookCorrection.Bind(this, player, _rightHand, _leftHand);
            }

            BindHiddenDescendants();

            _originalLocalPosition = _visualRoot.localPosition;
            _originalLocalRotation = _visualRoot.localRotation;
            _originalLocalScale = _visualRoot.localScale;
            _bindUnscaledTime = Time.unscaledTime;
            _immediateCalibration = immediateCalibration;
            _onCalibrated = onCalibrated;
            _calibrateAt = immediateCalibration ? _bindUnscaledTime : _bindUnscaledTime + CalibrationDelaySeconds;
            _calibrationDeadline = _bindUnscaledTime + CalibrationDelaySeconds + CalibrationWarningSeconds;
            _calibrationWarned = false;
            _calibrated = false;
            _released = false;
            _bound = true;
            // A switch from first person or an interrupted body animation can
            // start a new carrier without a new EquipItem call.
            ThirdPersonEquip.Begin(weapon, player, this);
            EnsureBeginCameraHook(true);
        }

        private void RefreshActiveHandTargets()
        {
            if (ExternalPlayerModelSyncBridge.TryGetReplacementHands(
                    _player,
                    out GameObject repRoot,
                    out Transform avatarRight,
                    out Transform avatarLeft))
            {
                _activeReplacementRoot = repRoot;
                _activeRightHand = avatarRight;
                _activeLeftHand = avatarLeft;
                _usingCustomSuitHands = true;
                if (_calibrated && !ReferenceEquals(_calibratedReplacementRoot, repRoot))
                {
                    _calibrated = false;
                    _calibrateAt = Time.unscaledTime;
                }
            }
            else
            {
                _activeReplacementRoot = null;
                _activeRightHand = _rightHand;
                _activeLeftHand = _leftHand;
                _usingCustomSuitHands = false;
                // ReferenceEquals, not Unity's null: a suit removed by destroying its replacement
                // root compares equal to null and would keep the suit calibration on vanilla hands.
                if (_calibrated && !ReferenceEquals(_calibratedReplacementRoot, null))
                {
                    _calibrated = false;
                    _calibrateAt = Time.unscaledTime;
                }
            }

            _carrierHand = _landmarks.DominantHandCarries ? _activeRightHand : _activeLeftHand;
        }

        private bool IsAnimatorReadyForImmediateCalibration()
        {
            if (!_immediateCalibration || _player == null)
                return true;

            // Never wait longer than CalibrationDelaySeconds even if an animator layer keeps blending.
            if (Time.unscaledTime >= _bindUnscaledTime + CalibrationDelaySeconds)
                return true;

            Animator body = _player.playerBodyAnimator;
            if (body == null)
                return true;

            try
            {
                int layers = body.layerCount;
                for (int i = 1; i < layers; i++)
                {
                    if (body.GetLayerWeight(i) > 0.01f && body.IsInTransition(i))
                        return false;
                }
            }
            catch
            {
            }

            return true;
        }

        private void EnsureBeginCameraHook(bool subscribe)
        {
            if (subscribe && !_beginCameraHooked)
            {
                try
                {
                    RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
                    _beginCameraHooked = true;
                }
                catch
                {
                }
            }
            else if (!subscribe && _beginCameraHooked)
            {
                try
                {
                    RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
                }
                catch
                {
                }
                _beginCameraHooked = false;
            }
        }

        private void OnBeginCameraRendering(ScriptableRenderContext context, Camera camera)
        {
            if (!_bound || _released || !_calibrated || !_usingCustomSuitHands || !_hasLastFinalWorldPose)
                return;
            if (_visualRoot == null)
                return;

            // ModelReplacementAPI's BodyReplacementBase.ReallyLateUpdate runs on beginContextRendering
            // (after every script LateUpdate) and translates heldItem.transform by ItemOffsetRight,
            // which would drag _visualRoot off the solved custom-suit grip unless re-pinned here.
            _visualRoot.SetPositionAndRotation(_lastFinalWorldPosition, _lastFinalWorldRotation);
        }

        private System.Collections.Generic.List<WeaponMuzzleFlash.HeldFlash> _flashes;
        private int _flashFrame = -1;
        private int _placedFrame = -1;
        private ReleaseArms _releaseArms;

        internal bool TryQueueFlash(Transform host, WeaponMuzzleFlash.HeldFlash flash)
        {
            if (!IsCalibrated || !isActiveAndEnabled || host != _visualRoot || _placedFrame == Time.frameCount)
                return false;

            _flashes ??= new System.Collections.Generic.List<WeaponMuzzleFlash.HeldFlash>(2);
            if (_flashFrame != Time.frameCount)
                _flashes.Clear();
            _flashFrame = Time.frameCount;
            // The local orbit camera can face back at the player. It is a
            // spectator view, so use the model axis for this cosmetic only.
            // Remote observers keep the direction supplied by the action.
            if (WeaponThirdPersonAnimation.ShouldUseLocalThirdPerson(_player, _landmarks.ConfigId))
                flash.Direction = Vector3.zero;
            _flashes.Add(flash);
            return true;
        }

        private void ShowHeldFlashes()
        {
            _placedFrame = Time.frameCount;
            if (_flashes == null || _flashes.Count == 0)
                return;

            try
            {
                if (_flashFrame == _placedFrame)
                    foreach (var flash in _flashes)
                        flash.Show(_weapon.gameObject, _visualRoot, _landmarks);
            }
            catch (Exception error)
            {
                if (LogGate.Once("BetterArmory.WeaponVfx.muzzleFlash:" + _landmarks.ConfigId))
                    Plugin.Log?.LogWarning($"[BetterArmory.WeaponVfx] Held flash failed: {error}");
            }
            finally
            {
                _flashes.Clear();
            }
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
            RestoreMagazineReach();
            RefreshActiveHandTargets();
            if (_usingCustomSuitHands)
            {
                _supportFingers?.Reset();
                _magazine?.Reset();
            }

            if (!_calibrated)
            {
                if (Time.unscaledTime < _calibrateAt || !IsAnimatorReadyForImmediateCalibration())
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
            float contact = _pump != null ? UpdatePump() : 0f;
            if ((_head != null || _pump != null) && !_usingCustomSuitHands)
                AdjustCarry(contact);

            Vector3 seatedPos = _usingCustomSuitHands
                ? _carrierHand.position + (_carrierHand.rotation * _carrierAnchorOffsetUnscaled)
                : _carrierHand.TransformPoint(_carrierAnchorPosition);
            Quaternion seatedRot = _carrierHand.rotation * _carrierAnchorRotation;
            _visualRoot.localScale = _carrierLocalScale;
            _visualRoot.SetPositionAndRotation(seatedPos, seatedRot);

            // The chainsaw's wall lift and contact pitch (#765 W9-B/E) on top of the seat; a zero
            // pose leaves exactly the seat above.
            float pitchDegrees = _poseLiftDegrees - _poseContactPitchDegrees;
            if (pitchDegrees != 0f)
                ApplyPitchPose(pitchDegrees);
            else if ((_supportShift.sqrMagnitude > 1e-8f || _pump != null) && !_usingCustomSuitHands &&
                !LCInteractionAnimationAPI.TryGetActiveInteraction(
                    _player, InteractionAnimationPresentationKind.PlayableOverlay, out _))
                ApplySupportShift(contact);
            else
                _armPosed = false;

            if (!_usingCustomSuitHands)
            {
                bool pistol = _landmarks.ConfigId == WeaponLandmarkCatalog.X18Id;
                bool launcher = _landmarks.ConfigId == WeaponLandmarkCatalog.GrenadeLauncherId;
                bool overlay = (pistol || launcher) && LCInteractionAnimationAPI.TryGetActiveInteraction(
                    _player, InteractionAnimationPresentationKind.PlayableOverlay, out _);
                if (overlay)
                    _supportFingers?.Reset();
                else
                    _supportFingers?.Apply(_visualRoot.rotation, pistol
                        ? PistolPoseTiming.Stack(Vector3.Distance(_leftHand.position, _rightHand.position))
                        : launcher ? _supportWeight : 1f);

                if (!overlay && (_magazine != null || _pistolMagazine != null))
                {
                    Vector3 reach = _magazine != null
                        ? _magazine.Update(_player.playerBodyAnimator) : PistolMagazineReach();
                    if (reach.sqrMagnitude > 1e-8f && _leftUpperArm != null && _leftLowerArm != null)
                    {
                        _beforeReachUpper = _leftUpperArm.localRotation;
                        _beforeReachLower = _leftLowerArm.localRotation;
                        _beforeReachWrist = _leftHand.localRotation;
                        SolveSupportWrist(_leftHand.position + reach);
                        _posedWrist = _leftHand.localRotation;
                    }
                }
            }

            ShowHeldFlashes();
            _lastFinalWorldPosition = _visualRoot.position;
            _lastFinalWorldRotation = _visualRoot.rotation;
            _hasLastFinalWorldPose = true;
            if (_landmarks.ConfigId == WeaponLandmarkCatalog.FlamethrowerId)
            {
                if (_usingCustomSuitHands)
                    _releaseArms = null;
                else
                {
                    _releaseArms ??= new ReleaseArms(_player, _leftHand, _rightHand);
                    _releaseArms.Capture();
                }
            }
        }

        // Move the carrying wrist before seating the visual, so the right grip
        // follows it exactly. The support solve then follows the new placement.
        private void AdjustCarry(float contact)
        {
            Transform lower = _rightHand.parent;
            Transform upper = lower != null ? lower.parent : null;
            if (upper == null || (_shoulderPosed &&
                upper.localRotation.Equals(_shoulderUpperLocal) &&
                lower.localRotation.Equals(_shoulderLowerLocal)))
                return;

            _shoulderPosed = false;
            Quaternion rotation = _rightHand.rotation * _carrierAnchorRotation;
            Vector3 offset;
            if (_pump != null)
            {
                // At the authored reach the left elbow is already straight.
                // Leave room for the glove to follow the forward stroke.
                offset = new Vector3(-0.018f, 0f, -0.065f);
            }
            else
            {
                Vector3 origin = _rightHand.TransformPoint(_carrierAnchorPosition);
                Vector3 helmet = _head.TransformPoint(0f, 0.16f, 0f);
                Vector3 delta = Quaternion.Inverse(rotation) * (origin - helmet);
                float amount = WeaponCarrierSeatSolver.ShoulderClearance(delta.x, delta.y);
                if (amount <= 0.0001f)
                    return;
                offset = Vector3.right * amount;
            }

            Quaternion wrist = _rightHand.rotation;
            Vector3 target = _rightHand.position + rotation * offset;
            if (_pump != null && contact > 0f && _leftUpperArm != null && _leftLowerArm != null)
            {
                // Predict the support target before solving either arm. Moving
                // the right wrist by the excess keeps both hands on the model
                // without stretching the support arm at the ends of the stroke.
                Vector3 shoulder = _leftUpperArm.position;
                Vector3 elbow = _leftLowerArm.position;
                float reach = (Vector3.Distance(shoulder, elbow) +
                    Vector3.Distance(elbow, _leftHand.position)) * ArmTwoBoneSolver.ReachFraction;
                Vector3 support = _rightHand.TransformPoint(_carrierAnchorPosition) +
                    rotation * (offset + _supportWristAtHold + SupportOffset());
                target += WeaponCarrierSeatSolver.ReachCorrection(support - shoulder, reach) * contact;
            }
            if (!ArmTwoBoneSolver.Solve(upper, lower, _rightHand, target, 1f))
                return;

            _rightHand.rotation = wrist;
            _shoulderUpperLocal = upper.localRotation;
            _shoulderLowerLocal = lower.localRotation;
            _shoulderPosed = true;
        }

        private float UpdatePump()
        {
            Animator animator = _player.playerBodyAnimator;
            int layer = animator != null ? animator.GetLayerIndex("HeavyShotgunThirdPerson") : -1;
            if (layer >= 0)
            {
                AnimatorStateInfo state = animator.GetCurrentAnimatorStateInfo(layer);
                int reload = Array.IndexOf(PumpReloadStates, state.fullPathHash);
                if (state.fullPathHash == PumpState || reload >= 0)
                {
                    int shells = reload < 0 ? 0 : Math.Max(1, reload);
                    float travel = WeaponCarrierSeatSolver.PumpTravel(state.normalizedTime, shells);
                    _pump.localPosition = Vector3.back * travel;
                    // Ease the wrist back onto the moving part. During the
                    // earlier shell animation the working hand must be free.
                    return shells == 0 ? 1f : Mathf.SmoothStep(0f, 1f, travel / 0.04f);
                }
            }
            _pump.localPosition = Vector3.zero;
            return 0f;
        }

        private Vector3 SupportOffset()
        {
            // Move the stock palm onto the wide part of the fore-end.
            return _pump == null ? _supportShift : _supportShift +
                (Vector3.forward * 0.037f + _pump.localPosition) * _landmarks.FixedVisualScale;
        }

        // Only change the arm. Translating the model would unseat the right
        // palm, and changing scale would change its size on equip. Use the
        // same local-rotation guard as the pitch solve when animation is culled.
        private void ApplySupportShift(float contact)
        {
            if (_leftHand == null || _leftLowerArm == null || _leftUpperArm == null ||
                (_armPosed && _leftUpperArm.localRotation.Equals(_armPosedUpperLocal)
                    && _leftLowerArm.localRotation.Equals(_armPosedLowerLocal)))
                return;

            _armPosed = false;
            Quaternion rotation = _visualRoot.rotation;
            Vector3 wrist = _leftHand.position;
            Vector3 hold = _visualRoot.position + rotation * _supportWristAtHold;
            float weight = Mathf.Max(contact,
                WeaponCarrierSeatSolver.SupportWeight(Vector3.Distance(wrist, hold)));
            // Keep the curl and wrist on the same blend, including culled ticks.
            _supportWeight = weight;
            if (weight <= 0f)
                return;

            Vector3 target = hold + rotation * SupportOffset();
            if (_landmarks.ConfigId == WeaponLandmarkCatalog.GrenadeLauncherId)
            {
                // The authored arm is almost straight. Its bend plane can flip
                // between frames when the palm slides inside the closed glove.
                // Blend the whole solve out as the hand leaves for the reload.
                Vector3 bend = -_player.transform.up - _player.transform.right * 0.45f;
                SolveSupportWrist(target, weight, bend);
            }
            else
                SolveSupportWrist(Vector3.Lerp(wrist, target, weight));
        }

        private Vector3 PistolMagazineReach()
        {
            if (_pistolAnimator == null || !_pistolAnimator.isActiveAndEnabled ||
                !_pistolAnimator.isInitialized || _pistolAnimator.layerCount == 0)
                return Vector3.zero;

            var state = _pistolAnimator.GetCurrentAnimatorStateInfo(0);
            bool empty = state.shortNameHash == WeaponPropAnimation.ReloadEmptyHash;
            if (!empty && state.shortNameHash != WeaponPropAnimation.ReloadStateHash)
                return Vector3.zero;

            // Stock hand.L wrist in the moving part's space, measured on the return.
            Vector3 target = _pistolMagazine.TransformPoint(new Vector3(0.05f, -0.065f, 0.064f));
            return Vector3.ClampMagnitude(target - _leftHand.position, 0.08f) *
                PistolPoseTiming.Return(state.normalizedTime, empty);
        }

        // An animator can skip a frame. Undo only our own rotations so a
        // repeated LateUpdate never adds the same reach to the wrist twice.
        private void RestoreMagazineReach()
        {
            if ((_magazine == null && _pistolMagazine == null) || !_armPosed)
                return;

            if (_leftUpperArm != null && _leftUpperArm.localRotation.Equals(_armPosedUpperLocal))
                _leftUpperArm.localRotation = _beforeReachUpper;
            if (_leftLowerArm != null && _leftLowerArm.localRotation.Equals(_armPosedLowerLocal))
                _leftLowerArm.localRotation = _beforeReachLower;
            if (_leftHand != null && _leftHand.localRotation.Equals(_posedWrist))
                _leftHand.localRotation = _beforeReachWrist;
            _armPosed = false;
        }

        private void SolveSupportWrist(Vector3 target, float weight = 1f, Vector3 bend = default)
        {
            Quaternion handRotation = _leftHand.rotation;
            if (!ArmTwoBoneSolver.Solve(_leftUpperArm, _leftLowerArm, _leftHand, target, weight, bend))
                return;

            _leftHand.rotation = handRotation;
            _armPosedUpperLocal = _leftUpperArm.localRotation;
            _armPosedLowerLocal = _leftLowerArm.localRotation;
            _armPosed = true;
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

        private bool TryCalibrate()
        {
            if (!TrySolveSeat(
                    _activeRightHand,
                    _activeLeftHand,
                    _rightHand,
                    _leftHand,
                    _player.transform.up,
                    _landmarks,
                    _originalLocalScale,
                    out CarrierSeat seat))
            {
                _calibrateAt = Time.unscaledTime + 0.05f;
                return false;
            }

            _visualRoot.localScale = seat.LocalScale;
            WeaponCarrierSeatSolver.StockGloveOffsets(_landmarks, seat, out Vector3 model, out Vector3 support);
            Vector3 seatedPosition = seat.Position + seat.Rotation * model;
            _visualRoot.SetPositionAndRotation(seatedPosition, seat.Rotation);

            _carrierAnchorPosition = _carrierHand.InverseTransformPoint(_visualRoot.position);
            _carrierAnchorOffsetUnscaled =
                Quaternion.Inverse(_carrierHand.rotation) * (_visualRoot.position - _carrierHand.position);
            _carrierAnchorRotation =
                Quaternion.Inverse(_carrierHand.rotation) * _visualRoot.rotation;
            _carrierLocalScale = _visualRoot.localScale;
            _palmSeatInRoot = Quaternion.Inverse(seat.Rotation) * (seat.DominantSeat - seatedPosition);
            _supportShift = _usingCustomSuitHands
                ? Vector3.zero
                : WeaponCarrierSeatSolver.SupportShift(_landmarks, seat) + model + support;
            _supportWristAtHold = Quaternion.Inverse(seat.Rotation) * (_leftHand.position - seatedPosition);
            _armPosed = false;
            _calibratedReplacementRoot = _activeReplacementRoot;
            _calibrated = true;
            Action calibratedCallback = _onCalibrated;
            _onCalibrated = null;
            calibratedCallback?.Invoke();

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
                $"referenceGrip={seat.UsesReferenceGrip} " +
                $"suitHandSpan={seat.SuitHandSpan:F3}m " +
                $"suitGripAngle={seat.SuitGripAngleDegrees:F1} " +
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
        /// The grip solve on the full-body hands as they are posed now, writing nothing: palm seats
        /// from the hand bones, then <see cref="WeaponCarrierSeatSolver"/>. The carrier calibrates
        /// with it, and an external weapon's local self view (#543 P12) seats the gun with it on its
        /// own Hold pose, so both put the weapon in the same place relative to the hands.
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
            return TrySolveSeat(
                rightHand,
                leftHand,
                rightHand,
                leftHand,
                playerUp,
                landmarks,
                originalLocalScale,
                out seat);
        }

        /// <summary>
        /// The grip solve with separate palm references: <paramref name="rightHand"/> and
        /// <paramref name="leftHand"/> are the hands the weapon is seated on (a custom suit's
        /// avatar hands under ModelReplacementAPI), <paramref name="palmReferenceRight"/> and
        /// <paramref name="palmReferenceLeft"/> the vanilla metarig hands the third-person clips
        /// pose. Different hands mean a custom suit: the seat position rides the suit's right hand
        /// and the grip line comes from the vanilla palms (#2236 W3-S1, see
        /// <see cref="WeaponCarrierSeatSolver"/>).
        /// </summary>
        internal static bool TrySolveSeat(
            Transform rightHand,
            Transform leftHand,
            Transform palmReferenceRight,
            Transform palmReferenceLeft,
            Vector3 playerUp,
            WeaponLandmarks landmarks,
            Vector3 originalLocalScale,
            out CarrierSeat seat)
        {
            // The dev "Visual Scale" dial of a delta-configured native sizes the carried weapon with
            // its world visual; the grip offsets below scale with it.
            float fixedScaleMultiplier = NativeWeaponRegistry.DeltaVisualScaleMultiplier(landmarks.ConfigId);
            Transform refRight = palmReferenceRight != null ? palmReferenceRight : rightHand;
            Transform refLeft = palmReferenceLeft != null ? palmReferenceLeft : leftHand;
            bool suitRight = !ReferenceEquals(rightHand, refRight);

            // A suit hand has no palm landmarks of its own; it takes the vanilla palm offset.
            Vector3 referenceDominantSeat = ComputePalmSeat(refRight, leftHand: false);
            Vector3 dominantSeat = suitRight
                ? rightHand.position + (referenceDominantSeat - refRight.position)
                : referenceDominantSeat;
            if (landmarks.OneHandedCarry)
            {
                WeaponCarrierSeatSolver.SolveOneHand(
                    dominantSeat, refRight.rotation, landmarks, fixedScaleMultiplier, out seat);
                return true;
            }

            bool suitLeft = !ReferenceEquals(leftHand, refLeft);
            Vector3 referenceSupportSeat = ComputePalmSeat(refLeft, leftHand: true);
            Vector3 supportSeat = suitLeft
                ? leftHand.position + (referenceSupportSeat - refLeft.position)
                : referenceSupportSeat;
            return WeaponCarrierSeatSolver.TrySolveTwoHand(
                dominantSeat,
                supportSeat,
                referenceDominantSeat,
                referenceSupportSeat,
                suitRight || suitLeft,
                playerUp,
                refLeft.up,
                landmarks,
                fixedScaleMultiplier,
                originalLocalScale,
                out seat);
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
            EnsureBeginCameraHook(false);
            _onCalibrated = null;
            _flashes?.Clear();
            _hasLastFinalWorldPose = false;
            if (_lookCorrection != null)
                _lookCorrection.enabled = false;
            if (!_bound)
                return;

            // Restore the charger even if the visual root has gone: the two are resolved
            // separately, and leaving parts scaled to zero would follow the item out of the
            // session and hide them in first person too.
            if (_pump != null)
                _pump.localPosition = Vector3.zero;
            RestoreMagazineReach();
            _magazine?.Reset();
            _magazine = null;
            _pistolMagazine = null;
            _pistolAnimator = null;
            _supportFingers?.Reset();
            _supportFingers = null;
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
            if (_lookCorrection != null)
                Destroy(_lookCorrection);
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
