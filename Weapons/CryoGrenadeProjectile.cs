using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Client-local Cryo Grenade canister flying the shared thrown-body arc. Bursts on first contact
    /// (same contact-verdict contract as <see cref="MolotovProjectile"/>): the host's authoritative
    /// copy triggers <see cref="CryoIcePools.HostDetonate"/>; client copies freeze and hide until the
    /// host's detonation broadcast arrives.
    /// </summary>
    internal sealed class CryoGrenadeProjectile : MonoBehaviour
    {
        private const float ClientCleanupSeconds = CryoGrenadeRules.MaxFlightSeconds + 2f;

        private static readonly List<CryoGrenadeProjectile> Active = new List<CryoGrenadeProjectile>();

        private ulong _playerNetworkObjectId;
        private uint _throwId;
        private bool _authoritative;
        private bool _contacted;
        private bool _burst;
        private Vector3 _contactPoint;
        private Vector3 _contactNormal;
        private float _spawnTime;
        private Rigidbody _body;
        private SphereCollider _collider;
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
                "Y4NGZ_CryoGrenade_" + throwId,
                position,
                direction,
                out Vector3 forward,
                out Rigidbody body,
                out SphereCollider collider);

            CryoContentAssets.CreateWorldVisual(root.transform);

            CryoGrenadeProjectile proj = root.AddComponent<CryoGrenadeProjectile>();
            proj._playerNetworkObjectId = playerNetworkObjectId;
            proj._throwId = throwId;
            proj._authoritative = authoritative;
            proj._spawnTime = Time.time;
            proj._body = body;
            proj._collider = collider;

            HandGrenadeProjectile.LaunchThrownBody(body, collider, forward);
            Active.Add(proj);
            return root;
        }

        internal static void BurstSynced(ulong playerNetworkObjectId, uint throwId)
        {
            for (int i = 0; i < Active.Count; i++)
            {
                CryoGrenadeProjectile c = Active[i];
                if (c == null)
                    continue;
                if (c._playerNetworkObjectId != playerNetworkObjectId || c._throwId != throwId)
                    continue;
                c.Cleanup();
                return;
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

        private void OnCollisionEnter(Collision collision)
        {
            if (_contacted || _burst)
                return;

            if (collision != null && collision.contactCount > 0)
            {
                ContactPoint contact = collision.GetContact(0);
                if (contact.thisCollider != _collider)
                    return;
                _contacted = true;
                _contactPoint = contact.point;
                _contactNormal = contact.normal;
            }
            else
            {
                _contacted = true;
                _contactPoint = transform.position;
                _contactNormal = Vector3.up;
            }
        }

        private void Update()
        {
            float age = Time.time - _spawnTime;
            if (_burst)
            {
                if (age >= ClientCleanupSeconds)
                    Cleanup();
                return;
            }

            switch (MolotovRules.JudgeFlight(_contacted, _burst, age))
            {
                case MolotovRules.FlightVerdict.Burst:
                    _burst = true;
                    StopPhysics();
                    if (_authoritative)
                    {
                        try
                        {
                            CryoIcePools.HostDetonate(_playerNetworkObjectId, _throwId, _contactPoint, _contactNormal);
                        }
                        finally
                        {
                            Cleanup();
                        }
                    }
                    else
                    {
                        transform.position = _contactPoint;
                        Hide();
                    }
                    break;

                case MolotovRules.FlightVerdict.Despawn:
                    Cleanup();
                    break;
            }
        }

        private void FixedUpdate()
        {
            if (_contacted)
                return;
            if (_thrownPass == null)
            {
                if (_thrownPassEnded)
                    return;
                _thrownPass = ExternalWeapons.TryBeginThrownPass(_body, _collider, _collider.radius, "cryo", _throwId);
                if (_thrownPass == null)
                    return;
            }
            _thrownPass.Step();
        }

        private void StopPhysics()
        {
            EndThrownPass();
            if (_collider != null)
                _collider.enabled = false;
            if (_body != null)
            {
                _body.velocity = Vector3.zero;
                _body.angularVelocity = Vector3.zero;
                _body.isKinematic = true;
                _body.detectCollisions = false;
            }
        }

        private void Hide()
        {
            Renderer[] renderers = GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                if (renderers[i] != null)
                    renderers[i].enabled = false;
            }
        }

        private void Cleanup()
        {
            EndThrownPass();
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
