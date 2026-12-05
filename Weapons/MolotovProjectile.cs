using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Client-local molotov bottle (#543), flying the hand grenade's thrown-body flight. It bursts on
    /// its first contact, never on a fuse (<see cref="MolotovRules.JudgeFlight"/>). Only the host's
    /// authoritative copy turns a burst into a pool (<see cref="MolotovFirePools.HostBurst"/>); every
    /// other copy freezes and hides where it struck and waits for the host's FirePool, which removes
    /// it through <see cref="BurstSynced"/>. A bottle that touches nothing for
    /// <see cref="MolotovRules.MaxFlightSeconds"/> despawns with no pool.
    /// </summary>
    internal sealed class MolotovProjectile : MonoBehaviour
    {
        // A burst copy the host never answered for (its own copy flew on) goes away on its own.
        private const float ClientCleanupSeconds = MolotovRules.MaxFlightSeconds + 2f;
        private const string RagFlameName = "RagFlame";

        private static readonly List<MolotovProjectile> Active = new List<MolotovProjectile>();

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
        /// <summary>Built on the first physics step this peer has live redirects; null before that and
        /// once the flight ends.</summary>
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
                "Y4NGZ_Molotov_" + throwId,
                position,
                direction,
                out Vector3 forward,
                out Rigidbody body,
                out SphereCollider collider);

            GameObject visual = MolotovContentAssets.CreateWorldVisual(root.transform);
            if (visual != null)
                LightRag(visual.transform);
            else
                HandGrenadeProjectile.AttachFallbackVisual(root.transform);

            MolotovProjectile projectile = root.AddComponent<MolotovProjectile>();
            projectile._playerNetworkObjectId = playerNetworkObjectId;
            projectile._throwId = throwId;
            projectile._authoritative = authoritative;
            projectile._spawnTime = Time.time;
            projectile._body = body;
            projectile._collider = collider;

            HandGrenadeProjectile.LaunchThrownBody(body, collider, forward);
            Active.Add(projectile);
            return root;
        }

        /// <summary>The host's pool for this throw has arrived: the local copy, in flight or
        /// frozen at its own burst, is no longer needed.</summary>
        internal static void BurstSynced(ulong playerNetworkObjectId, uint throwId)
        {
            for (int i = 0; i < Active.Count; i++)
            {
                MolotovProjectile candidate = Active[i];
                if (candidate == null)
                    continue;
                if (candidate._playerNetworkObjectId != playerNetworkObjectId || candidate._throwId != throwId)
                    continue;

                candidate.Cleanup();
                return;
            }
        }

        internal static void DestroyAllActive()
        {
            for (int i = Active.Count - 1; i >= 0; i--)
            {
                MolotovProjectile projectile = Active[i];
                if (projectile != null)
                    Object.Destroy(projectile.gameObject);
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
                // Only the root sphere bursts the bottle: a visual's collider that physics still
                // counts in the compound body (the fallback's deferred Destroy) is not a contact.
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

        /// <summary>The thrown bottle burns: its world copy's <c>RagFlame</c> child (authored off,
        /// so the pickup stays unlit) is switched on and its particles started.</summary>
        internal static void LightRag(Transform visual)
        {
            Transform rag = FindChildExact(visual, RagFlameName);
            if (rag == null)
                return;

            rag.gameObject.SetActive(true);
            ParticleSystem flame = rag.GetComponent<ParticleSystem>();
            if (flame != null && !flame.isPlaying)
                flame.Play(true);
        }

        private static Transform FindChildExact(Transform root, string name)
        {
            if (string.Equals(root.name, name, System.StringComparison.Ordinal))
                return root;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindChildExact(root.GetChild(i), name);
                if (found != null)
                    return found;
            }

            return null;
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
                    // Off before the host's floor snap, whose mask includes this collider's layer.
                    StopPhysics();
                    if (_authoritative)
                    {
                        try
                        {
                            MolotovFirePools.HostBurst(_playerNetworkObjectId, _throwId, _contactPoint, _contactNormal);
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

        // Every copy flies through redirects from its own provider until its first contact, which already
        // decided where it bursts; the host's copy, the one that pools, follows the same chain. Until
        // this peer has a live redirect the step is one provider check.
        private void FixedUpdate()
        {
            if (_contacted)
                return;
            if (_thrownPass == null)
            {
                if (_thrownPassEnded)
                    return;
                _thrownPass = ExternalWeapons.TryBeginThrownPass(_body, _collider, _collider.radius, "molotov", _throwId);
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

        /// <summary>The bottle stops flying: every wall it was passing through collides again,
        /// restored while its collider is still enabled, and no later step builds a new pass.</summary>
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
