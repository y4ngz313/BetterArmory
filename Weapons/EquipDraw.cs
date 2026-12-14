using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    internal static class EquipDraw
    {
        // The shipped shells retain their source controller's full state paths even
        // after the layer is renamed. Resolve the exact layer, then its short state.
        private static readonly int Draw = Animator.StringToHash("Draw");

        internal static bool TryEnter(Animator animator, string layerName)
        {
            if (animator == null || !animator.isActiveAndEnabled ||
                animator.runtimeAnimatorController == null || string.IsNullOrEmpty(layerName))
                return false;

            int layer = animator.GetLayerIndex(layerName);
            if (layer < 0 || !animator.HasState(layer, Draw))
                return false;

            // Never leave a trigger queued for the next Hold. Sample at time zero so
            // a start after Unity's animation pass has the same pose as an early start.
            animator.Play(Draw, layer, 0f);
            animator.Update(0f);
            return true;
        }
    }
}
