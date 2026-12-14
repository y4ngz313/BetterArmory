using System.Collections.Generic;
using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    // EquipItem can run after the player's Update. Vanilla enables the model
    // at its generic item-holder angle before the body pose has been sampled.
    // Leave Renderer.enabled to vanilla, pocketing and interruption handling.
    [DefaultExecutionOrder(11000)]
    internal sealed class ThirdPersonEquip : MonoBehaviour
    {
        private readonly List<Renderer> _hidden = new List<Renderer>();
        private PlayerControllerB _player;
        private GrabbableObject _item;
        private WeaponThirdPersonVisualCarrier _carrier;
        private float _started;

        internal static void Begin(GrabbableObject item, PlayerControllerB player,
            WeaponThirdPersonVisualCarrier carrier = null)
        {
            if (!item.TryGetComponent(out ThirdPersonEquip guard))
                guard = item.gameObject.AddComponent<ThirdPersonEquip>();

            // The same equip can be observed at slot selection and carrier
            // binding. Preserve both the original deadline and flag ownership.
            if (guard.enabled && guard._player == player && guard._item == item)
            {
                if (carrier != null)
                    guard._carrier = carrier;
                return;
            }

            guard.enabled = false;
            guard._player = player;
            guard._item = item;
            guard._carrier = carrier;
            guard._started = Time.unscaledTime;
            foreach (Renderer mesh in WeaponVisuals.GetVisualRenderers(item.gameObject))
            {
                if (mesh == null || mesh.forceRenderingOff)
                    continue;
                mesh.forceRenderingOff = true;
                guard._hidden.Add(mesh);
            }
            guard.enabled = true;
        }

        private void LateUpdate()
        {
            if (_player == null || _player.isPlayerDead || _item == null || _item.isPocketed ||
                _item.playerHeldBy != _player || _player.currentlyHeldObjectServer != _item ||
                (_carrier != null && _carrier.HasPlacedThisFrame) ||
                Time.unscaledTime - _started >= WeaponThirdPersonAnimation.CalibrationSafetySeconds)
                enabled = false;
        }

        private void OnDisable()
        {
            foreach (Renderer mesh in _hidden)
                if (mesh != null)
                    mesh.forceRenderingOff = false;
            _hidden.Clear();
            _player = null;
            _item = null;
            _carrier = null;
        }
    }
}
