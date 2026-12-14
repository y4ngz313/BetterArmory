using GameNetcodeStuff;
using UnityEngine;
using Num = System.Numerics;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Cancels what vanilla head tracking adds to a third-person body's arms while a weapon whose
    /// landmark row sets <see cref="WeaponLandmarks.CancelsSpineLook"/> is carried. Vanilla's LookHead
    /// turns spine.003 toward the gameplay camera, and the weapon clips' arm targets ride spine.003,
    /// so a look pitch tilts and sinks the whole carry. After animation this turns both hands back
    /// about spine.003 by the rotation the look added (<see cref="RiotShieldRules.SpineLookCorrection"/>),
    /// re-solves each arm onto its hand and keeps the hand's turned rotation; the carrier then seats
    /// the weapon on the corrected hand.
    ///
    /// It runs before ModelReplacementAPI's LateUpdate copies the vanilla skeleton onto a custom
    /// suit, so a suit's arms and the carrier's suit seat get the corrected pose too. Every peer uses
    /// the camera pitch it already has for that player; nothing is sent. Allocation-free per frame.
    /// </summary>
    [DefaultExecutionOrder(-100)]
    internal sealed class WeaponThirdPersonLookCorrection : MonoBehaviour
    {
        private const string SpinePath = "spine/spine.001/spine.002/spine.003";

        private WeaponThirdPersonVisualCarrier _carrier;
        private PlayerControllerB _player;
        private Transform _spine;
        private Transform _rightUpper;
        private Transform _rightLower;
        private Transform _rightHand;
        private Transform _leftUpper;
        private Transform _leftLower;
        private Transform _leftHand;

        /// <summary>The arms were corrected last frame, and the local rotations that left on the
        /// upper arms: an arm still holding exactly those was not re-posed by the animator since (a
        /// culled frame), so it is not turned again on top of itself.</summary>
        private bool _posed;
        private Quaternion _rightUpperPosed;
        private Quaternion _leftUpperPosed;

        internal void Bind(WeaponThirdPersonVisualCarrier carrier, PlayerControllerB player, Transform rightHand, Transform leftHand)
        {
            _carrier = carrier;
            _player = player;
            _rightHand = rightHand;
            _leftHand = leftHand;
            _rightLower = rightHand != null ? rightHand.parent : null;
            _rightUpper = _rightLower != null ? _rightLower.parent : null;
            _leftLower = leftHand != null ? leftHand.parent : null;
            _leftUpper = _leftLower != null ? _leftLower.parent : null;
            Transform bodyRoot = player != null && player.playerBodyAnimator != null ? player.playerBodyAnimator.transform : null;
            _spine = bodyRoot != null ? bodyRoot.Find(SpinePath) : null;
            _posed = false;
            enabled = _spine != null && _rightUpper != null && _leftUpper != null;
        }

        private void LateUpdate()
        {
            if (_carrier == null || !_carrier.IsCalibrated || _player == null || _player.gameplayCamera == null)
                return;
            // Ladders, special interacts and vehicles pose the arms (and roll the camera) themselves.
            if (_player.inSpecialInteractAnimation || _player.isClimbingLadder || _player.inVehicleAnimation)
                return;
            if (_posed && _rightUpper.localRotation.Equals(_rightUpperPosed) && _leftUpper.localRotation.Equals(_leftUpperPosed))
                return;

            Transform camera = _player.gameplayCamera.transform;
            float pitch = RiotShieldRules.LookCancelPitchDegrees(camera.localEulerAngles.x);
            if (Mathf.Abs(pitch) < 0.05f)
            {
                _posed = false;
                return;
            }

            Quaternion cameraRotation = camera.rotation;
            Quaternion levelCamera = cameraRotation * Quaternion.AngleAxis(-pitch, Vector3.right);
            Quaternion turn = ToUnity(RiotShieldRules.SpineLookCorrection(
                ToNumerics(_spine.rotation), ToNumerics(cameraRotation), ToNumerics(levelCamera), RiotShieldRules.LookSpineWeight));
            Vector3 pivot = _spine.position;
            Correct(_rightUpper, _rightLower, _rightHand, turn, pivot);
            Correct(_leftUpper, _leftLower, _leftHand, turn, pivot);
            _rightUpperPosed = _rightUpper.localRotation;
            _leftUpperPosed = _leftUpper.localRotation;
            _posed = true;
        }

        private static void Correct(Transform upper, Transform lower, Transform hand, Quaternion turn, Vector3 pivot)
        {
            Quaternion handRotation = turn * hand.rotation;
            if (ArmTwoBoneSolver.Solve(upper, lower, hand, pivot + turn * (hand.position - pivot), 1f))
                hand.rotation = handRotation;
        }

        private static Num.Quaternion ToNumerics(Quaternion q) => new Num.Quaternion(q.x, q.y, q.z, q.w);
        private static Quaternion ToUnity(Num.Quaternion q) => new Quaternion(q.X, q.Y, q.Z, q.W);
    }
}
