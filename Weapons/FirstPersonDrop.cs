using System.Collections.Generic;
using GameNetcodeStuff;
using UnityEngine;
using UnityEngine.Rendering;

namespace Y4NGZUpgrades.Weapons
{
    // Scope the handoff to the dropping player's view. Ship monitors and other cameras
    // should see the normal fall, and other systems retain control of Renderer.enabled.
    internal static class FirstPersonDrop
    {
        private static PlayerControllerB _player;
        private static GrabbableObject _item;
        private static Renderer[] _meshes;
        private static float _started;
        private static readonly List<Renderer> Hidden = new List<Renderer>();

        internal static void Begin(PlayerControllerB player, GrabbableObject item, Renderer[] meshes)
        {
            Clear();
            if (meshes.Length == 0 || player.gameplayCamera == null)
                return;

            _player = player;
            _item = item;
            _meshes = meshes;
            _started = Time.unscaledTime;
            RenderPipelineManager.beginCameraRendering += BeforeCamera;
            RenderPipelineManager.endCameraRendering += AfterCamera;
        }

        private static void BeforeCamera(ScriptableRenderContext context, Camera camera)
        {
            Restore(); // Also recover if the previous camera missed its end callback.
            if (_player == null || _player.isPlayerDead || _item == null ||
                !DropVisibility.InHandoff(_item.isHeld || _item.isPocketed || _item.parentObject != null,
                    _item.fallTime, _item.startFallingPosition.y - _item.transform.localPosition.y,
                    Time.unscaledTime - _started))
            {
                Clear();
                return;
            }

            if (camera != _player.gameplayCamera || ArmVisibilityOwner.IsDebugThirdPersonActive())
                return;

            foreach (Renderer mesh in _meshes)
            {
                if (mesh == null || mesh.forceRenderingOff)
                    continue;
                mesh.forceRenderingOff = true;
                Hidden.Add(mesh);
            }
        }

        private static void AfterCamera(ScriptableRenderContext context, Camera camera) => Restore();

        private static void Restore()
        {
            foreach (Renderer mesh in Hidden)
                if (mesh != null)
                    mesh.forceRenderingOff = false;
            Hidden.Clear();
        }

        internal static void Clear()
        {
            Restore();
            RenderPipelineManager.beginCameraRendering -= BeforeCamera;
            RenderPipelineManager.endCameraRendering -= AfterCamera;
            _player = null;
            _item = null;
            _meshes = null;
        }
    }
}
