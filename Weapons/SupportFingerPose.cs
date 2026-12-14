using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Stock support glove, posed in model space without changing bone lengths.</summary>
    internal sealed class SupportFingerPose
    {
        // Directions from the stock TP knuckles around the fore-end, in model
        // axes. One row per digit, thumb first. Only the directions matter.
        private static readonly Vector3[] RifleBend =
        {
            new Vector3(26, 19, 40), new Vector3(10, 1, 39),
            new Vector3(12, -38, 34), new Vector3(43, 0, 24),
            new Vector3(40, -22, 28), new Vector3(-3, 55, 12),
            new Vector3(23, 37, 18), new Vector3(-19, 38, -20),
            new Vector3(9, 38, -8), new Vector3(-17, 26, -4),
        };

        // Both stock pistol rigs use the same stack, scaled with the model.
        // Curl around the right glove, leaving the right hand on its authored pose.
        private static readonly Vector3[] PistolBend =
        {
            new Vector3(2, 35, 27), new Vector3(10, 24, -26),
            new Vector3(44, 8, -4), new Vector3(19, 14, -38),
            new Vector3(45, 18, -7), new Vector3(18, 20, -43),
            new Vector3(40, 16, -11), new Vector3(13, 21, -37),
            new Vector3(28, 21, -10), new Vector3(10, 16, -22),
        };

        // The short vertical grip sits across the middle two fingers. Wrap the
        // index below the collar and tuck the little finger under the lip.
        private static readonly Vector3[] LauncherBend =
        {
            new Vector3(47, -16, -19), new Vector3(31, -20, -8),
            new Vector3(44, -30, 4), new Vector3(-12, -3, -50),
            new Vector3(51, -9, -12), new Vector3(-37, -2, -46),
            new Vector3(46, 2, -14), new Vector3(-32, 4, -39),
            new Vector3(34, 15, -16), new Vector3(-11, 12, -28),
        };

        internal enum Grip { Rifle, Pistol, Launcher }

        private readonly Vector3[] _bend;
        private readonly Transform[] _bones = new Transform[RifleBend.Length];
        private readonly Transform[] _ends = new Transform[RifleBend.Length];
        private readonly Quaternion[] _original = new Quaternion[RifleBend.Length];
        private readonly Quaternion[] _applied = new Quaternion[RifleBend.Length];
        private bool _posed;

        internal SupportFingerPose(Transform wrist, Grip grip)
        {
            _bend = grip == Grip.Launcher ? LauncherBend :
                grip == Grip.Pistol ? PistolBend : RifleBend;
            for (int i = 0; i < _bend.Length; i += 2)
            {
                string name = $"finger{i / 2 + 1}.L";
                Transform first = wrist.Find(name);
                Transform second = first != null ? first.Find(name + ".001") : null;
                Transform tip = second != null ? second.Find(name + ".001_end") : null;
                if (tip == null)
                    continue;
                _bones[i] = first;
                _ends[i] = _bones[i + 1] = second;
                _ends[i + 1] = tip;
            }
        }

        internal void Apply(Quaternion model, float weight = 1f)
        {
            // Rebase before blending so repeated render ticks cannot compound a partial pose.
            Reset();
            if (weight <= 0f)
                return;

            for (int i = 0; i < _bend.Length; ++i)
            {
                Transform bone = _bones[i];
                if (bone == null || _ends[i] == null)
                    continue;
                _original[i] = bone.localRotation;
                Vector3 direction = _ends[i].position - bone.position;
                Quaternion bend = Quaternion.FromToRotation(direction, model * _bend[i]);
                bone.rotation = (weight >= 1f ? bend : Quaternion.Slerp(Quaternion.identity, bend, weight)) * bone.rotation;
                _applied[i] = bone.localRotation;
            }
            _posed = true;
        }

        internal void Reset()
        {
            if (!_posed)
                return;
            // Never overwrite a newer pose supplied by another animator.
            for (int i = 0; i < _bend.Length; ++i)
                if (_bones[i] != null && _bones[i].localRotation.Equals(_applied[i]))
                    _bones[i].localRotation = _original[i];
            _posed = false;
        }
    }
}
