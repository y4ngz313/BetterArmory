using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Flying Road Flare body: ignites pure red light + sparks + smoke immediately upon throw,
    /// bounces and rolls naturally on the floor, and hands off to <see cref="FlareWorldManager"/>
    /// once settled so the host pins one authoritative permanent resting flare for the whole round.
    /// </summary>
    internal sealed class FlareProjectile : MonoBehaviour
    {
        private const float ClientFallbackCleanupSeconds = FlareRules.MaxFlightSeconds + 3f;

        private static readonly List<FlareProjectile> Active = new List<FlareProjectile>();

        private ulong _playerNetworkObjectId;
        private uint _throwId;
        private bool _authoritative;
        private bool _settled;
        private float _spawnTime;
        private float _slowDuration;
        private Rigidbody _body;
        private SphereCollider _collider;
        private AudioSource _burnAudio;
        private IThrownPass _thrownPass;
        private bool _thrownPassEnded;

        internal static GameObject Spawn(
            Vector3 position,
            Vector3 direction,
            ulong playerNetworkObjectId,
            uint throwId,
            bool authoritative)
        {
            GameObject root = HandGrenadeProjectile.CreateThrownBody(
                "Y4NGZ_Flare_" + throwId,
                position,
                direction,
                out Vector3 forward,
                out Rigidbody body,
                out SphereCollider collider);

            // Road flare rolls smoothly on concrete/metal without bouncing wildly.
            collider.radius = 0.055f;
            collider.material = new PhysicMaterial("Y4NGZ_FlarePhysics")
            {
                dynamicFriction = 0.65f,
                staticFriction = 0.7f,
                bounciness = 0.22f,
                frictionCombine = PhysicMaterialCombine.Average,
                bounceCombine = PhysicMaterialCombine.Minimum,
                hideFlags = HideFlags.HideAndDontSave,
            };
            body.drag = 0.35f;
            body.angularDrag = 1.6f;

            FlareContentAssets.MountBurningVisual(root.transform);
            FlareContentAssets.AttachBurningRig(root.transform, out AudioSource burnAudio);

            FlareProjectile proj = root.AddComponent<FlareProjectile>();
            proj._playerNetworkObjectId = playerNetworkObjectId;
            proj._throwId = throwId;
            proj._authoritative = authoritative;
            proj._spawnTime = Time.time;
            proj._body = body;
            proj._collider = collider;
            proj._burnAudio = burnAudio;

            HandGrenadeProjectile.LaunchThrownBody(body, collider, forward);
            Active.Add(proj);
            return root;
        }

        internal static void RemoveSynced(ulong playerNetworkObjectId, uint throwId)
        {
            for (int i = 0; i < Active.Count; i++)
            {
                FlareProjectile p = Active[i];
                if (p == null)
                    continue;
                if (p._playerNetworkObjectId == playerNetworkObjectId && p._throwId == throwId)
                {
                    p.Cleanup();
                    return;
                }
            }
        }

        internal static void DestroyAllActive()
        {
            for (int i = Active.Count - 1; i >= 0; i--)
            {
                if (Active[i] != null)
                    Object.Destroy(Active[i].gameObject);
            }
            Active.Clear();
        }

        private void Update()
        {
            float age = Time.time - _spawnTime;
            if (!_authoritative)
            {
                if (age >= ClientFallbackCleanupSeconds)
                    Cleanup();
                return;
            }

            if (_settled)
                return;

            float speed = _body != null ? _body.velocity.magnitude : 0f;
            if (speed <= FlareRules.SettleSpeedThreshold)
                _slowDuration += Time.deltaTime;
            else
                _slowDuration = 0f;

            if (FlareRules.ShouldSettle(speed, _slowDuration, age))
            {
                _settled = true;
                Vector3 pos = transform.position;
                Vector3 euler = transform.rotation.eulerAngles;
                try
                {
                    FlareWorldManager.HostSettle(_playerNetworkObjectId, _throwId, pos, euler);
                }
                finally
                {
                    Cleanup();
                }
            }
        }

        private void FixedUpdate()
        {
            if (_settled)
                return;
            if (_thrownPass == null)
            {
                if (_thrownPassEnded)
                    return;
                _thrownPass = ExternalWeapons.TryBeginThrownPass(_body, _collider, _collider.radius, "flare", _throwId);
                if (_thrownPass == null)
                    return;
            }
            _thrownPass.Step();
        }

        private void Cleanup()
        {
            EndThrownPass();
            if (_burnAudio != null)
                _burnAudio.Stop();
            Active.Remove(this);
            if (this != null && gameObject != null)
                Object.Destroy(gameObject);
        }

        private void OnDestroy()
        {
            EndThrownPass();
            Active.Remove(this);
        }

        private void EndThrownPass()
        {
            _thrownPassEnded = true;
            if (_thrownPass == null)
                return;
            _thrownPass.RestoreAll();
            _thrownPass = null;
        }
    }
}
