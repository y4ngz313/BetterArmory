using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The Assault Rifle world animator has only Rest and Fire. Drive its existing
    /// skinned Mag bone from the third-person reload layer, without changing the
    /// item hierarchy or advancing another animator.
    /// </summary>
    internal sealed class RifleMagazinePose
    {
        private static readonly int Reload = Animator.StringToHash("MX16A4ThirdPerson.Reload");
        private static readonly int ReloadEmpty = Animator.StringToHash("MX16A4ThirdPerson.ReloadEmpty");
        private readonly Transform _mag;
        private readonly Vector3 _home;
        private readonly Quaternion _rotation;
        private readonly Transform _hand;
        private readonly Transform _root;
        private bool _moved;

        // Stock rig samples in wrist axes, divided by visual scale. At frames
        // 10-14 and 49-53 the part is seated but the two grips differ. The
        // hand correction brings the curled fingers around the visible mesh.
        private static readonly Vector3 OutPivot = new Vector3(-0.1233f, 0.0555f, -0.0790f);
        private static readonly Vector3 InPivot = new Vector3(-0.0340f, 0.0481f, -0.1787f);
        private static readonly Quaternion OutTurn = new Quaternion(-0.5445f, -0.2855f, -0.7523f, 0.2366f).normalized;
        private static readonly Quaternion InTurn = new Quaternion(-0.0085f, -0.3870f, -0.9219f, 0.0131f).normalized;
        private static readonly Vector3 OutReach = new Vector3(-0.0611f, -0.1339f, -0.0252f);
        private static readonly Vector3 InReach = new Vector3(-0.0297f, -0.1371f, -0.0828f);

        internal RifleMagazinePose(Transform mag, Transform hand, Transform root)
        {
            _mag = mag;
            _hand = hand;
            _root = root;
            _home = mag.localPosition;
            _rotation = mag.localRotation;
        }

        // Sample the unmodified wrist before the carrier solves the left arm.
        // An observer entering partway through a take needs no earlier frames.
        internal Vector3 Update(Animator body)
        {
            int layer = body != null ? body.GetLayerIndex("MX16A4ThirdPerson") : -1;
            AnimatorStateInfo state = layer >= 0 ? body.GetCurrentAnimatorStateInfo(layer) : default;
            bool empty = state.fullPathHash == ReloadEmpty;
            if (_mag == null || _hand == null || (!empty && state.fullPathHash != Reload))
            {
                Reset();
                return Vector3.zero;
            }

            float frame = RifleReloadTiming.Frame(state.normalizedTime, empty);
            float blend = RifleReloadTiming.ReturnGrip(frame);
            float weight = RifleReloadTiming.ContactWeight(frame);
            float scale = _root.lossyScale.x;
            if (weight > 0f)
            {
                Vector3 pivot = Vector3.Lerp(OutPivot, InPivot, blend);
                Quaternion turn = Quaternion.Slerp(OutTurn, InTurn, blend);
                _mag.SetPositionAndRotation(
                    Vector3.Lerp(_mag.parent.TransformPoint(_home), _hand.position + _hand.rotation * (pivot * scale), weight),
                    Quaternion.Slerp(_mag.parent.rotation * _rotation, _hand.rotation * turn, weight));
                _moved = true;
            }
            else
                Reset();

            return _hand.rotation * Vector3.Lerp(OutReach, InReach, blend)
                * (scale * RifleReloadTiming.ReachWeight(frame));
        }

        private static readonly int Hold = Animator.StringToHash("Hold");
        private static readonly int Fire = Animator.StringToHash("Fire");
        private static readonly int PropReload = Animator.StringToHash("Reload");
        private static readonly int PropEmpty = Animator.StringToHash("ReloadEmpty");

        // The FP clip already animates Mag. Follow that bone with the glove,
        // leaving the authored arm free during sprint and the rest of the take.
        internal static void ApplyFirstPerson(Animator prop, Transform root, Transform mag,
            Transform upper, Transform lower, Transform hand, Camera camera)
        {
            AnimatorStateInfo state = prop.GetCurrentAnimatorStateInfo(0);
            int id = state.shortNameHash;
            Vector3 target;
            Quaternion turn = hand.rotation;
            Vector3 bend = Vector3.zero;
            float weight;
            if (id == Hold || id == Fire)
            {
                target = root.TransformPoint(-0.040f, -0.056f, 0.128f);
                weight = 1f;
            }
            else if (id == PropReload || id == PropEmpty)
            {
                float frame = RifleReloadTiming.Frame(state.normalizedTime, id == PropEmpty);
                weight = RifleReloadTiming.ReachWeight(frame);
                if (weight <= 0f)
                    return;

                // Near full extension the authored elbow can switch sides on
                // successive frames. Keep it below and outside the wrist in
                // camera space while the magazine owns the hand.
                if (camera != null)
                    bend = camera.transform.TransformDirection(new Vector3(-0.65f, -1f, -0.4f));

                float blend = RifleReloadTiming.ReturnGrip(frame);
                Vector3 wrist = Vector3.Lerp(new Vector3(0.061f, 0.173f, -0.004f),
                    new Vector3(-0.016f, 0.184f, 0.014f), blend);
                target = mag.position + mag.rotation * (wrist * root.lossyScale.x);
                turn = Quaternion.Slerp(turn, mag.rotation * Quaternion.Slerp(
                    new Quaternion(-0.5831f, -0.0930f, -0.7663f, -0.2534f),
                    new Quaternion(0.1937f, -0.2752f, -0.9371f, 0.0925f), blend), weight);
            }
            else
                return;

            if (ArmTwoBoneSolver.Solve(upper, lower, hand, target, weight, bend))
                hand.rotation = turn;
        }

        internal void Reset()
        {
            if (_moved && _mag != null)
            {
                _mag.localPosition = _home;
                _mag.localRotation = _rotation;
            }
            _moved = false;
        }
    }
}
