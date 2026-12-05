using System.Collections.Generic;
using GameNetcodeStuff;
using UnityEngine;
using Y4NGZUpgrades.Weapons.Patches;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Client-local hand-grenade body. The server copy owns the fuse and publishes one detonation
    /// position; every client then executes the vanilla explosion path at that shared position.
    /// </summary>
    internal sealed class HandGrenadeProjectile : MonoBehaviour
    {
        internal const float FuseSeconds = 3f;
        internal const float ThrowSpeed = 17f;

        private const float ThrowLift = 1.25f;
        private const float ClientCleanupSeconds = 6f;
        private const float KillRange = 1.35f;
        private const float DamageRange = 4.5f;
        private const int NonLethalDamage = 60;
        private const float PhysicsForce = 75f;

        private static readonly List<HandGrenadeProjectile> Active =
            new List<HandGrenadeProjectile>();

        private ulong _playerNetworkObjectId;
        private uint _throwId;
        private bool _authoritative;
        private bool _detonated;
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
            GameObject root = CreateThrownBody(
                "Y4NGZ_HandGrenade_" + throwId,
                position,
                direction,
                out Vector3 forward,
                out Rigidbody body,
                out SphereCollider collider);

            if (GrenadeContentAssets.CreateVisual(root.transform) == null)
                AttachFallbackVisual(root.transform);

            HandGrenadeProjectile projectile = root.AddComponent<HandGrenadeProjectile>();
            projectile._playerNetworkObjectId = playerNetworkObjectId;
            projectile._throwId = throwId;
            projectile._authoritative = authoritative;
            projectile._spawnTime = Time.time;
            projectile._body = body;
            projectile._collider = collider;

            LaunchThrownBody(body, collider, forward);
            Active.Add(projectile);
            return root;
        }

        /// <summary>
        /// The thrown-body flight every hand-thrown projectile shares (the grenade, the molotov,
        /// #543): a root at <paramref name="position"/> facing <paramref name="direction"/>, a small
        /// bouncy sphere collider and a continuous-collision rigidbody. No visual and no velocity
        /// yet; add the visual and the behaviour, then call <see cref="LaunchThrownBody"/>.
        /// </summary>
        internal static GameObject CreateThrownBody(
            string name,
            Vector3 position,
            Vector3 direction,
            out Vector3 forward,
            out Rigidbody body,
            out SphereCollider collider)
        {
            forward = direction.sqrMagnitude > 0.0001f
                ? direction.normalized
                : Vector3.forward;
            var root = new GameObject(name);
            root.transform.position = position;
            root.transform.rotation = Quaternion.LookRotation(forward, Vector3.up);

            collider = root.AddComponent<SphereCollider>();
            collider.radius = 0.075f;
            collider.isTrigger = false;
            collider.material = BuildPhysicsMaterial();

            body = root.AddComponent<Rigidbody>();
            body.useGravity = true;
            body.mass = 0.55f;
            body.drag = 0.05f;
            body.angularDrag = 0.08f;
            body.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
            body.interpolation = RigidbodyInterpolation.Interpolate;
            return root;
        }

        /// <summary>Ignores every player's colliders, then throws the body along
        /// <paramref name="forward"/> at <see cref="ThrowSpeed"/> plus the shared lift and spin.</summary>
        internal static void LaunchThrownBody(Rigidbody body, Collider collider, Vector3 forward)
        {
            IgnorePlayerCollisions(collider);
            body.velocity = forward * ThrowSpeed + Vector3.up * ThrowLift;
            body.angularVelocity = new Vector3(8f, 11f, 6f);
        }

        internal static void DetonateSynced(
            ulong playerNetworkObjectId,
            uint throwId,
            Vector3 position)
        {
            for (int i = 0; i < Active.Count; i++)
            {
                HandGrenadeProjectile candidate = Active[i];
                if (candidate == null || candidate._detonated)
                    continue;
                if (candidate._playerNetworkObjectId != playerNetworkObjectId ||
                    candidate._throwId != throwId)
                    continue;

                candidate.Detonate(position);
                return;
            }

            SpawnExplosion(position);
        }

        internal static void DestroyAllActive()
        {
            HandGrenadeProjectile[] snapshot = Active.ToArray();
            Active.Clear();
            for (int i = 0; i < snapshot.Length; i++)
                if (snapshot[i] != null)
                    Object.Destroy(snapshot[i].gameObject);
        }

        private void Update()
        {
            if (_detonated)
                return;

            float age = Time.time - _spawnTime;
            if (_authoritative && age >= FuseSeconds)
            {
                GrenadeThrowPatches.PublishDetonation(
                    _playerNetworkObjectId,
                    _throwId,
                    transform.position);
            }
            else if (!_authoritative && age >= ClientCleanupSeconds)
            {
                Cleanup();
            }
        }

        // Every copy, authoritative or not, flies through redirects from its own provider, so the host's
        // fuse publishes the exit-side position like any other. Until this peer has a live redirect
        // the step is one provider check.
        private void FixedUpdate()
        {
            if (_thrownPass == null)
            {
                if (_thrownPassEnded)
                    return;
                _thrownPass = ExternalWeapons.TryBeginThrownPass(_body, _collider, _collider.radius, "grenade", _throwId);
                if (_thrownPass == null)
                    return;
            }

            _thrownPass.Step();
        }

        private void Detonate(Vector3 position)
        {
            if (_detonated)
                return;

            _detonated = true;
            transform.position = position;
            SpawnExplosion(position);
            Cleanup();
        }

        private static void SpawnExplosion(Vector3 position)
        {
            try
            {
                Landmine.SpawnExplosion(
                    position,
                    spawnExplosionEffect: true,
                    killRange: KillRange,
                    damageRange: DamageRange,
                    nonLethalDamage: NonLethalDamage,
                    physicsForce: PhysicsForce);
            }
            catch (System.Exception e)
            {
                Plugin.Log?.LogError("[Grenade] Landmine.SpawnExplosion threw: " + e);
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

        /// <summary>The grenade stops flying: every wall it was passing through collides again, and
        /// no later step builds a new pass.</summary>
        private void EndThrownPass()
        {
            _thrownPassEnded = true;
            if (_thrownPass == null)
                return;
            _thrownPass.RestoreAll();
            _thrownPass = null;
        }

        internal static void AttachFallbackVisual(Transform parent)
        {
            GameObject sphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            sphere.name = "Y4NGZ_HandGrenadeFallback";
            sphere.transform.SetParent(parent, false);
            sphere.transform.localScale = Vector3.one * 0.15f;
            Collider collider = sphere.GetComponent<Collider>();
            if (collider != null)
                Object.Destroy(collider);
        }

        private static PhysicMaterial BuildPhysicsMaterial()
        {
            return new PhysicMaterial("Y4NGZ_HandGrenadePhysics")
            {
                dynamicFriction = 0.55f,
                staticFriction = 0.6f,
                bounciness = 0.3f,
                frictionCombine = PhysicMaterialCombine.Average,
                bounceCombine = PhysicMaterialCombine.Maximum,
                hideFlags = HideFlags.HideAndDontSave,
            };
        }

        private static void IgnorePlayerCollisions(Collider projectileCollider)
        {
            PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
            if (projectileCollider == null || players == null)
                return;

            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB player = players[i];
                if (player == null)
                    continue;
                foreach (Collider playerCollider in player.GetComponentsInChildren<Collider>(true))
                    if (playerCollider != null)
                        Physics.IgnoreCollision(projectileCollider, playerCollider, true);
            }
        }
    }
}
