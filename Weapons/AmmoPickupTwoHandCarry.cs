using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// HoldForward's two gloves move relative to the item holder, with a different spread on
    /// the arms-only rig and body. Run after vanilla places the pickup and leave its network
    /// root, collider and scan node alone. Only the fuel and rocket prefabs have this component.
    /// </summary>
    [DefaultExecutionOrder(10000)]
    internal sealed class AmmoPickupTwoHandCarry : MonoBehaviour
    {
        private PhysicsProp _item;
        private Transform _visual;
        private Vector3 _localPosition;
        private Quaternion _localRotation;
        private Vector3 _centre;
        private bool _tank;
        private Transform _holder;
        private Transform _right;
        private Transform _left;
        private bool _posed;

        private void Awake()
        {
            _item = GetComponent<PhysicsProp>();
            _visual = _item.mainObjectRenderer != null ? _item.mainObjectRenderer.transform : null;
            while (_visual != null && _visual.parent != transform)
                _visual = _visual.parent;
            if (_visual == null)
            {
                enabled = false;
                return;
            }
            _localPosition = _visual.localPosition;
            _localRotation = _visual.localRotation;
            _centre = GetComponent<BoxCollider>().center;
            _tank = GetComponent<AmmoPickupItem>().ConfigId == AmmoPickupCatalog.FuelTankId;
        }

        private void LateUpdate()
        {
            var player = _item.playerHeldBy;
            Transform holder = _item.parentObject;
            if (!_item.isHeld || _item.isPocketed || player == null || player.isPlayerDead ||
                holder == null || (holder != player.localItemHolder && holder != player.serverItemHolder))
            {
                Restore();
                return;
            }

            if (holder != _holder)
            {
                _holder = holder;
                _right = holder.parent;
                Transform spine = _right;
                while (spine != null && spine.name != "spine.003")
                    spine = spine.parent;
                _left = spine != null ? spine.Find("shoulder.L/arm.L_upper/arm.L_lower/hand.L") : null;
            }
            if (_right == null || _left == null || _visual == null)
            {
                Restore();
                return;
            }

            // Both wrists use +Y towards the fingers and -Z towards the palm. The thicker
            // cylinder rests farther out in the curl of the gloves.
            Vector3 contact = new Vector3(0f, 0.12f, _tank ? -0.085f : -0.06f);
            Vector3 left = _left.TransformPoint(contact);
            Vector3 right = _right.TransformPoint(contact);
            if (!AmmoPickupPose.BetweenHands(left, right, player.transform.up, _tank,
                out Vector3 centre, out Quaternion rotation))
            {
                Restore();
                return;
            }
            _visual.SetPositionAndRotation(
                centre + rotation * Vector3.Scale(_localPosition - _centre, transform.lossyScale),
                rotation * _localRotation);
            _posed = true;
        }

        private void OnDisable() => Restore();

        private void Restore()
        {
            if (!_posed || _visual == null)
                return;
            _visual.localPosition = _localPosition;
            _visual.localRotation = _localRotation;
            _posed = false;
        }
    }
}
