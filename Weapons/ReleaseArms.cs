using GameNetcodeStuff;
using UnityEngine;
using Y4NGZInteractions.InteractionAnimationApi;

namespace Y4NGZUpgrades.Weapons
{
    // The stock body can return to empty hands in one tick. Carry the last
    // evaluated arm pose through the start of the Flamethrower drop only.
    internal sealed class ReleaseArms
    {
        private readonly PlayerControllerB _player;
        private readonly Transform[] _bones;
        private readonly Quaternion[] _held = new Quaternion[6];
        private readonly Quaternion[] _base = new Quaternion[6];
        private readonly Quaternion[] _written = new Quaternion[6];
        private bool _posed;

        internal ReleaseArms(PlayerControllerB player, Transform left, Transform right)
        {
            _player = player;
            _bones = new[] { left.parent.parent, left.parent, left, right.parent.parent, right.parent, right };
        }

        internal void Capture()
        {
            for (int i = 0; i < _bones.Length; i++)
                _held[i] = _bones[i].localRotation;
        }

        internal bool Blend(float progress)
        {
            Restore();
            if (_player == null || _player.isPlayerDead || _player.currentlyHeldObjectServer != null ||
                _player.isGrabbingObjectAnimation || ForeignBodyOwnership.TryGetOwner(_player, out _) ||
                LCInteractionAnimationAPI.TryGetActiveInteraction(_player, InteractionAnimationPresentationKind.BodyWorld, out _) ||
                LCInteractionAnimationAPI.TryGetActiveInteraction(_player, InteractionAnimationPresentationKind.PlayableOverlay, out _))
                return false;

            for (int i = 0; i < _bones.Length; i++)
            {
                if (_bones[i] == null)
                    return false;
                _base[i] = _bones[i].localRotation;
            }
            for (int i = 0; i < _bones.Length; i++)
            {
                _bones[i].localRotation = Quaternion.Slerp(_held[i], _base[i], progress);
                _written[i] = _bones[i].localRotation;
            }
            _posed = true;
            return true;
        }

        // Animator culling can leave the last write in place. Preserve any
        // newer rotation from the animator or an incoming body owner.
        internal void Restore()
        {
            if (!_posed)
                return;
            for (int i = 0; i < _bones.Length; i++)
                if (_bones[i] != null && _bones[i].localRotation.Equals(_written[i]))
                    _bones[i].localRotation = _base[i];
            _posed = false;
        }
    }
}
