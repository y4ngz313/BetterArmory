using UnityEngine;
using Y4NGZInteractions.InteractionAnimationApi;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Blend the grip of a mounted throw prop from the last equipped frame.
    /// The pickup stays on its vanilla holder. Only the disposable prop moves.</summary>
    internal sealed class HeldThrowableDraw
    {
        private Vector3 _centre;
        private Quaternion _rotation;
        private float _span;
        private bool _alongX;
        private Transform _prop;
        private Vector3 _pivot;
        private Vector3 _targetCentre;
        private Quaternion _targetRotation;
        private Vector3 _targetScale;
        private float _start;
        private Transform _camera;
        private Transform _hand;
        private Vector3 _wristPosition;
        private Quaternion _wristRotation;
        private Quaternion _upperRotation;
        private Quaternion _lowerRotation;

        // Capture before a controller swap can move the hand. Both vanilla holders
        // are children of hand.R, even when the visible rig changes in third person.
        internal static HeldThrowableDraw Capture(GrabbableObject item)
        {
            if (item == null || item.parentObject == null || item.mainObjectRenderer == null)
                return null;
            Transform hand = item.parentObject.parent;
            MeshFilter mesh = item.mainObjectRenderer.GetComponent<MeshFilter>();
            if (hand == null || mesh == null || mesh.sharedMesh == null)
                return null;
            Bounds bounds = mesh.sharedMesh.bounds;
            return new HeldThrowableDraw
            {
                _centre = hand.InverseTransformPoint(mesh.transform.TransformPoint(bounds.center)),
                _rotation = Quaternion.Inverse(hand.rotation) * mesh.transform.rotation,
                _span = WeaponAssetLoader.LongestAxis(bounds.size) * mesh.transform.lossyScale.x,
                _alongX = bounds.size.x > bounds.size.y && bounds.size.x > bounds.size.z,
            };
        }

        // The live IK rig can move the whole glove several hand widths during a
        // controller swap, even at zero arm layer weight. Save its last visible pose.
        internal void CaptureArm(Transform hand, Transform camera)
        {
            if (hand == null || camera == null || hand.parent == null || hand.parent.parent == null)
                return;
            _camera = camera;
            _hand = hand;
            _wristPosition = camera.InverseTransformPoint(hand.position);
            Quaternion inverse = Quaternion.Inverse(camera.rotation);
            _wristRotation = inverse * hand.rotation;
            _lowerRotation = inverse * hand.parent.rotation;
            _upperRotation = inverse * hand.parent.parent.rotation;
        }

        internal void BlendArm(InteractionAnimationHandle handle)
        {
            if (_hand != null && _prop != null && _prop.parent == _hand)
                LCInteractionAnimationAPI.TrySetInteractionPostAnimationCallback(handle, PoseArm);
        }

        // Run after vanilla IK. Aim the elbow from the original bend plane and let
        // the normal solver preserve bone lengths. The prop follows the same wrist.
        private void PoseArm(InteractionAnimationFrame frame)
        {
            float t = ThrowHoldRules.HeldDrawWeight(Time.time - _start, firstPerson: true);
            if (t >= 1f || _prop == null || _camera == null || _hand == null)
            {
                LCInteractionAnimationAPI.TrySetInteractionPostAnimationCallback(frame.Handle, null);
                return;
            }
            Transform lower = _hand.parent;
            Transform upper = lower.parent;
            Quaternion cameraRotation = _camera.rotation;
            Vector3 wrist = Vector3.Lerp(_camera.TransformPoint(_wristPosition), _hand.position, t);
            Quaternion rotation = Quaternion.Slerp(cameraRotation * _wristRotation, _hand.rotation, t);
            Quaternion lowerRotation = Quaternion.Slerp(cameraRotation * _lowerRotation, lower.rotation, t);
            upper.rotation = Quaternion.Slerp(cameraRotation * _upperRotation, upper.rotation, t);
            lower.rotation = lowerRotation;
            ArmTwoBoneSolver.Solve(upper, lower, _hand, wrist, 1f);
            _hand.rotation = rotation;
        }

        // The flare and Cryo use the lighter and grenade anchors respectively. Measure the actual
        // mesh relative to the hand, then drive the anchor, leaving the child seat intact.
        internal void Begin(Transform anchor, Transform visual)
        {
            if (anchor == null || visual == null || anchor.parent == null)
                return;
            MeshFilter mesh = visual.GetComponentInChildren<MeshFilter>(true);
            if (mesh == null || mesh.sharedMesh == null)
                return;
            Bounds bounds = mesh.sharedMesh.bounds;
            float targetSpan = WeaponAssetLoader.LongestAxis(bounds.size) * mesh.transform.lossyScale.x;
            if (targetSpan < 0.0001f || _span < 0.0001f)
                return;

            // The grenade's body mesh points along +Y, its pickup and FP mesh along -X.
            if (_alongX && bounds.size.y > bounds.size.x && bounds.size.y > bounds.size.z)
                _rotation *= Quaternion.Euler(0f, 0f, 90f);
            _rotation *= Quaternion.Inverse(mesh.transform.rotation) * anchor.rotation;
            _span /= targetSpan;
            _prop = anchor;
            _start = Time.time;
            Vector3 centre = mesh.transform.TransformPoint(bounds.center);
            _pivot = anchor.InverseTransformPoint(centre);
            _targetCentre = anchor.parent.InverseTransformPoint(centre);
            _targetRotation = anchor.localRotation;
            _targetScale = anchor.localScale;
            Tick();
        }

        internal void Tick()
        {
            if (_prop == null)
                return;
            float t = ThrowHoldRules.HeldDrawWeight(Time.time - _start, _hand != null);
            _prop.localScale = _targetScale * Mathf.Lerp(_span, 1f, t);
            _prop.localRotation = Quaternion.Slerp(_rotation, _targetRotation, t);
            _prop.localPosition = Vector3.Lerp(_centre, _targetCentre, t)
                - _prop.localRotation * Vector3.Scale(_prop.localScale, _pivot);
            if (t >= 1f)
                _prop = null;
        }
    }
}
