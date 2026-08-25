using System.Collections.Generic;
using GameNetcodeStuff;
using UnityEngine;
using Y4NGZUpgrades.Weapons.Patches;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Client-local projectile visual driven from the vanilla ShotgunItem fire broadcast. The server
    /// copy owns collision and publishes one detonation position; every client then runs the vanilla
    /// Landmine explosion locally so player/enemy damage follows Lethal Company's established path.
    /// </summary>
    internal sealed class GrenadeLauncherProjectile : MonoBehaviour
    {
        private const float LaunchSpeed = 20f;
        private const float LaunchLift = 2.5f;
        private const float MaxFlightSeconds = 5f;
        private const float ClientCleanupSeconds = 7f;
        private const float KillRange = 1.35f;
        private const float DamageRange = 4.5f;
        private const int NonLethalDamage = 60;
        private const float PhysicsForce = 75f;

        private static readonly List<GrenadeLauncherProjectile> Active =
            new List<GrenadeLauncherProjectile>();

        private Rigidbody _rigidbody;
        private ulong _weaponNetworkObjectId;
        private uint _shotId;
        private bool _authoritative;
        private bool _detonated;
        private bool _awaitingServerImpact;
        private float _spawnTime;

        internal static GameObject Spawn(
            Vector3 position,
            Vector3 direction,
            ulong weaponNetworkObjectId,
            uint shotId,
            bool authoritative)
        {
            Vector3 forward = direction.sqrMagnitude > 0.0001f ? direction.normalized : Vector3.forward;
            var root = new GameObject("Y4NGZ_GrenadeProjectile_" + shotId);
            root.transform.position = position;
            root.transform.rotation = Quaternion.LookRotation(forward, Vector3.up);

            SphereCollider collider = root.AddComponent<SphereCollider>();
            collider.radius = 0.075f;
            collider.isTrigger = false;

            Rigidbody body = root.AddComponent<Rigidbody>();
            body.useGravity = true;
            body.mass = 0.4f;
            body.drag = 0.035f;
            body.angularDrag = 0.08f;
            body.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
            body.interpolation = RigidbodyInterpolation.Interpolate;

            if (GrenadeLauncherContentAssets.CreateProjectileVisual(root.transform) == null)
                AttachFallbackVisual(root.transform);

            GrenadeLauncherProjectile projectile = root.AddComponent<GrenadeLauncherProjectile>();
            projectile._rigidbody = body;
            projectile._weaponNetworkObjectId = weaponNetworkObjectId;
            projectile._shotId = shotId;
            projectile._authoritative = authoritative;
            projectile._spawnTime = Time.time;

            IgnorePlayerCollisions(collider);
            body.velocity = forward * LaunchSpeed + Vector3.up * LaunchLift;
            body.angularVelocity = new Vector3(4f, 7f, 3f);

            Active.Add(projectile);
            Plugin.Log?.LogDebug(
                $"[GrenadeLauncher] projectile {weaponNetworkObjectId}:{shotId} spawned " +
                $"authoritative={authoritative} at {position} velocity={body.velocity}.");
            return root;
        }

        internal static void DetonateSynced(
            ulong weaponNetworkObjectId,
            uint shotId,
            Vector3 position)
        {
            GrenadeLauncherProjectile fallback = null;
            for (int i = 0; i < Active.Count; i++)
            {
                GrenadeLauncherProjectile candidate = Active[i];
                if (candidate == null || candidate._detonated ||
                    candidate._weaponNetworkObjectId != weaponNetworkObjectId)
                    continue;

                if (fallback == null)
                    fallback = candidate;
                if (candidate._shotId == shotId)
                {
                    candidate.Detonate(position);
                    return;
                }
            }

            // A late-joining client may not share the server's per-weapon shot counter. Its oldest
            // active projectile is still the visual corresponding to this reliable fire broadcast.
            if (fallback != null)
            {
                fallback.Detonate(position);
                return;
            }

            SpawnExplosion(position);
        }

        internal static void DestroyAllActive()
        {
            GrenadeLauncherProjectile[] snapshot = Active.ToArray();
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
            if (_authoritative && age >= MaxFlightSeconds)
            {
                GrenadeLauncherPatches.PublishDetonation(
                    _weaponNetworkObjectId,
                    _shotId,
                    transform.position);
            }
            else if (!_authoritative && age >= ClientCleanupSeconds)
            {
                Cleanup();
            }
        }

        private void OnCollisionEnter(Collision collision)
        {
            if (_detonated || _awaitingServerImpact)
                return;
            if (collision.collider != null &&
                collision.collider.GetComponentInParent<PlayerControllerB>() != null)
                return;

            Vector3 point = collision.contactCount > 0
                ? collision.GetContact(0).point
                : transform.position;
            if (_authoritative)
            {
                GrenadeLauncherPatches.PublishDetonation(
                    _weaponNetworkObjectId,
                    _shotId,
                    point);
                return;
            }

            // Client collision can differ by a frame. Park its visual until the server's exact
            // impact position arrives instead of producing a divergent local explosion.
            _awaitingServerImpact = true;
            transform.position = point;
            if (_rigidbody != null)
            {
                _rigidbody.velocity = Vector3.zero;
                _rigidbody.angularVelocity = Vector3.zero;
                _rigidbody.isKinematic = true;
            }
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
                Plugin.Log?.LogError("[GrenadeLauncher] Landmine.SpawnExplosion threw: " + e);
            }
        }

        private void Cleanup()
        {
            Active.Remove(this);
            if (this != null && gameObject != null)
                Object.Destroy(gameObject);
        }

        private void OnDestroy()
        {
            Active.Remove(this);
        }

        private static void IgnorePlayerCollisions(Collider projectileCollider)
        {
            if (projectileCollider == null || StartOfRound.Instance?.allPlayerScripts == null)
                return;

            PlayerControllerB[] players = StartOfRound.Instance.allPlayerScripts;
            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB player = players[i];
                if (player == null)
                    continue;
                Collider[] colliders = player.GetComponentsInChildren<Collider>(true);
                for (int c = 0; c < colliders.Length; c++)
                    if (colliders[c] != null)
                        Physics.IgnoreCollision(projectileCollider, colliders[c], true);
            }
        }

        private static void AttachFallbackVisual(Transform parent)
        {
            GameObject capsule = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            capsule.name = "Y4NGZ_GrenadeProjectileFallback";
            capsule.transform.SetParent(parent, false);
            capsule.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            capsule.transform.localScale = new Vector3(0.055f, 0.085f, 0.055f);
            Collider collider = capsule.GetComponent<Collider>();
            if (collider != null)
                Object.Destroy(collider);

            Renderer renderer = capsule.GetComponent<Renderer>();
            Material material = GrenadeLauncherContentAssets.LoadRuntimeWeaponMaterial();
            if (renderer != null && material != null)
                renderer.sharedMaterial = material;
        }
    }
}
