using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    // The held renderers switch back to object motion just as the item
    // changes parent. Exclude the discontinuity and first bounce from HDRP
    // velocity history. No player renderers, particles or camera settings.
    [DefaultExecutionOrder(11000)]
    internal sealed class DropMotionVectors : MonoBehaviour
    {
        private readonly List<Renderer> _meshes = new List<Renderer>();
        private GrabbableObject _item;
        private float _until;

        internal static void Begin(GrabbableObject item, string configId)
        {
            var row = WeaponLandmarkCatalog.ById(configId);
            if (row == null || !WeaponLandmarkResolver.ResolvedHostIsAuthoritative(item.gameObject, row))
                return;

            Transform host = WeaponLandmarkResolver.HostFor(item.gameObject, row);
            if (host == null || host == item.transform)
                return;

            if (!item.TryGetComponent(out DropMotionVectors guard))
                guard = item.gameObject.AddComponent<DropMotionVectors>();
            guard.Restore();
            guard._item = item;
            guard._until = Time.time + 0.12f;
            host.GetComponentsInChildren(true, guard._meshes);
            guard._meshes.RemoveAll(r => !(r is MeshRenderer || r is SkinnedMeshRenderer));
            guard.enabled = true;
        }

        private readonly List<Renderer> _changed = new List<Renderer>();

        private void LateUpdate()
        {
            if (_item == null || _item.isHeld || _item.isHeldByEnemy || Time.time >= _until)
            {
                enabled = false;
                return;
            }

            foreach (Renderer mesh in _meshes)
            {
                if (mesh == null || mesh.motionVectorGenerationMode != MotionVectorGenerationMode.Object)
                    continue;
                mesh.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
                if (!_changed.Contains(mesh))
                    _changed.Add(mesh);
            }
        }

        private void OnDisable() => Restore();

        private void Restore()
        {
            foreach (Renderer mesh in _changed)
                if (mesh != null && mesh.motionVectorGenerationMode == MotionVectorGenerationMode.ForceNoMotion)
                    mesh.motionVectorGenerationMode = MotionVectorGenerationMode.Object;
            _changed.Clear();
            _meshes.Clear();
        }
    }
}
