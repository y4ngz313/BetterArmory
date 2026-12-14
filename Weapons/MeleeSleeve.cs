using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    // Move only the elbow around the existing shoulder-to-wrist line. The
    // wrist position, hand rotation and prop-to-hand transform stay intact.
    internal struct MeleeSleeve
    {
        private Transform _shoulder, _hand;
        private Quaternion _baseShoulder, _baseHand, _posedShoulder, _posedHand;

        internal void Place(Transform hand, Vector3 outward, bool oneHanded = false, float? chainsawDepth = null)
        {
            Transform elbow = hand != null ? hand.parent : null;
            Transform shoulder = elbow != null ? elbow.parent : null;
            if (shoulder == null)
                return;

            Vector3 axis = (hand.position - shoulder.position).normalized;
            Vector3 bend = Vector3.ProjectOnPlane(elbow.position - shoulder.position, axis);
            Vector3 target = Vector3.ProjectOnPlane(outward, axis);
            if (axis.sqrMagnitude < 0.5f || bend.sqrMagnitude < 0.0001f || target.sqrMagnitude < 0.01f)
                return;

            _hand = hand;
            _shoulder = shoulder;
            _baseShoulder = shoulder.localRotation;
            _baseHand = hand.localRotation;
            Quaternion wrist = hand.rotation;
            float angle = Vector3.SignedAngle(bend, target, axis);
            // A full turn on either one-handed clip can fold the wrist back
            // through the open cuff. Retain the authored bend at the hand.
            if (oneHanded)
                angle = MeleeFraming.SleeveTurn(angle);
            else if (chainsawDepth.HasValue)
                angle = MeleeFraming.ChainsawSleeveTurn(angle, chainsawDepth.Value);
            shoulder.rotation = Quaternion.AngleAxis(angle, axis) * shoulder.rotation;
            hand.rotation = wrist;
            _posedShoulder = shoulder.localRotation;
            _posedHand = hand.localRotation;
        }

        internal void Restore()
        {
            if (_shoulder != null && _shoulder.localRotation.Equals(_posedShoulder))
                _shoulder.localRotation = _baseShoulder;
            if (_hand != null && _hand.localRotation.Equals(_posedHand))
                _hand.localRotation = _baseHand;
            this = default;
        }
    }
}
