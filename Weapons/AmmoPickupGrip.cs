using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Close the stock one-handed glove around the visible pickup only.</summary>
    [DefaultExecutionOrder(10000)]
    internal sealed class AmmoPickupGrip : MonoBehaviour
    {
        // Degrees about local -Z, proximal and distal joint pairs from index to little finger.
        // Fitted against HoldOneHandedItem on the two stock rigs. Leave thumb and wrist alone.
        private static readonly int[] CryoArms = { 26, 30, 21, 24, 8, 9, 18, 21 };
        private static readonly int[] CryoBody = { 21, 24, 21, 24, 12, 14, 16, 18 };
        private static readonly int[] FlareArms = { 33, 38, 35, 40, 28, 32, 38, 43 };
        private static readonly int[] FlareBody = { 28, 32, 26, 30, 32, 36, 38, 43 };

        private readonly Transform[] _bones = new Transform[8];
        private readonly Quaternion[] _base = new Quaternion[8];
        private readonly Quaternion[] _applied = new Quaternion[8];
        private PhysicsProp _item;
        private Transform _holder;
        private bool _flare;
        private bool _posed;
        private float _weight;

        private void Awake()
        {
            _item = GetComponent<PhysicsProp>();
            _flare = GetComponent<AmmoPickupItem>().ConfigId == AmmoPickupCatalog.FlareId;
        }

        // Undo our additive rotation before the next animator evaluation, including when
        // animation is culled. Never roll back another owner's replacement pose.
        private void Update() => Restore();

        private void OnDisable()
        {
            Restore();
            _weight = 0f;
            _holder = null;
        }

        private void Restore()
        {
            if (!_posed)
                return;
            for (int i = 0; i < _bones.Length; i++)
                if (_bones[i] != null && _bones[i].localRotation.Equals(_applied[i]))
                    _bones[i].localRotation = _base[i];
            _posed = false;
        }

        private void LateUpdate()
        {
            var player = _item.playerHeldBy;
            Transform holder = _item.parentObject;
            Renderer mesh = _item.mainObjectRenderer;
            if (!ForeignBodyOwnership.IsCurrentItem(player, _item) || holder == null ||
                (holder != player.localItemHolder && holder != player.serverItemHolder) ||
                mesh == null || !mesh.enabled || mesh.forceRenderingOff || !mesh.gameObject.activeInHierarchy ||
                ForeignBodyOwnership.TryGetOwner(player, out _))
            {
                _weight = 0f;
                return;
            }

            if (_holder != holder)
            {
                _holder = holder;
                Transform hand = holder.parent;
                for (int i = 0; i < _bones.Length; i += 2)
                {
                    string name = $"finger{2 + i / 2}.R";
                    Transform joint = hand != null ? hand.Find(name) : null;
                    _bones[i] = joint;
                    _bones[i + 1] = joint != null ? joint.Find(name + ".001") : null;
                }
            }

            bool arms = holder == player.localItemHolder;
            int[] angles = _flare ? (arms ? FlareArms : FlareBody) : (arms ? CryoArms : CryoBody);
            _weight = Mathf.MoveTowards(_weight, 1f, Time.deltaTime / 0.1f);
            for (int i = 0; i < _bones.Length; i++)
            {
                Transform joint = _bones[i];
                if (joint == null)
                    continue;
                _base[i] = joint.localRotation;
                joint.localRotation = _base[i] * Quaternion.Euler(0f, 0f, -angles[i] * _weight);
                _applied[i] = joint.localRotation;
            }
            _posed = true;
        }
    }
}
