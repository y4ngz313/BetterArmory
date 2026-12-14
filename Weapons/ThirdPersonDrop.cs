using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    // Run after the held carrier (10000) has given the visual child back.
    // The grabbable root, colliders and vanilla fall curve remain untouched.
    [DefaultExecutionOrder(11000)]
    internal sealed class ThirdPersonDrop : MonoBehaviour
    {
        private GrabbableObject _item;
        private Transform _visual, _mount, _floor;
        private int _capturedFrame = -1;
        private Vector3 _heldPosition, _heldScale;
        private Quaternion _heldRotation;
        private Vector3 _restPosition, _restScale, _startRoot;
        private Quaternion _restRotation;
        private float _started, _initialFall, _progress;
        private bool _applied;
        private ReleaseArms _arms;

        internal static void Remember(GrabbableObject item, Transform visual, Vector3 position, Quaternion rotation,
            ReleaseArms arms = null)
        {
            if (!item.TryGetComponent(out ThirdPersonDrop drop))
                drop = item.gameObject.AddComponent<ThirdPersonDrop>();
            drop.enabled = false;
            drop._capturedFrame = Time.frameCount;
            drop._item = item;
            drop._visual = visual;
            drop._mount = visual.parent;
            drop._heldPosition = position;
            drop._heldRotation = rotation;
            drop._heldScale = visual.localScale;
            drop._arms = arms;
        }

        internal void Begin()
        {
            if (_capturedFrame != Time.frameCount || _item == null || _item.isHeld || _visual == null)
                return;

            _capturedFrame = -1;
            _floor = transform.parent;
            if (_floor == null)
                return;

            // A ship or moving platform may translate and turn during the drop.
            _heldPosition = _floor.InverseTransformPoint(_heldPosition);
            _heldRotation = Quaternion.Inverse(_floor.rotation) * _heldRotation;
            _progress = 0f;
            enabled = true;
        }

        private void LateUpdate()
        {
            if (_item == null || _item.isHeld || _item.isHeldByEnemy || _item.isPocketed ||
                _item.parentObject != null || _floor == null || transform.parent != _floor ||
                _visual == null || _mount == null || _visual.parent != _mount || _item.fallTime >= 1f)
            {
                enabled = false;
                return;
            }

            if (!_applied)
            {
                _restPosition = _visual.localPosition;
                _restRotation = _visual.localRotation;
                _restScale = _visual.localScale;
                // Input may have arrived on the previous clock tick. Start both
                // clocks here so the first rendered frame cannot lift or turn.
                _startRoot = transform.localPosition;
                _started = Time.time;
                _initialFall = _item.fallTime;
                _applied = true;
            }

            float next = DropVisibility.FloorBlend(Time.time - _started, _item.fallTime - _initialFall);
            if (next >= 1f)
            {
                enabled = false;
                return;
            }

            // Follow real descent from the hand. Approach the moving floor rotation
            // incrementally so it can't flip arcs as the item turns through 180 degrees.
            next = Mathf.Max(next, _progress);
            Quaternion target = Quaternion.Inverse(_floor.rotation) * _mount.rotation * _restRotation;
            _heldRotation = Quaternion.Slerp(_heldRotation, target, (next - _progress) / (1f - _progress));
            _progress = next;
            Vector3 from = _floor.TransformPoint(_heldPosition + (transform.localPosition - _startRoot));
            _visual.SetPositionAndRotation(Vector3.Lerp(from, _mount.TransformPoint(_restPosition), next),
                _floor.rotation * _heldRotation);
            _visual.localScale = Vector3.Lerp(_heldScale, _restScale, next);
            if (_arms != null && !_arms.Blend(next))
                _arms = null;
        }

        private void OnDisable()
        {
            _arms?.Restore();
            _arms = null;
            if (_applied && _visual != null && _visual.parent == _mount)
            {
                _visual.SetLocalPositionAndRotation(_restPosition, _restRotation);
                _visual.localScale = _restScale;
            }
            _applied = false;
        }
    }
}
