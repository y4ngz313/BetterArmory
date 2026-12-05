using System;
using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// <b>The public seam for hosting a Y4NGZ weapon on something that is not a player</b> (#168).
    ///
    /// Y4NGZCompany's blacksite soldiers carry and drop the MX16A4. That mod loads BEFORE this one
    /// and reaches this class by reflection, so everything here is a soft dependency in both
    /// directions: a member that cannot do its job returns a safe default rather than throwing into
    /// a caller that has no reference to our types to catch with.
    ///
    /// <b>Two halves, and the split is deliberate.</b> A hosted weapon is COSMETIC — a mesh on an
    /// NPC's hands, plus the effects that make it read as a firing gun. It is not a
    /// <see cref="Y4NGZWeaponBase"/>, has no <c>NetworkObject</c>, and resolves no shots; the host
    /// owns its own AI, damage and networking. Only when the actor dies does a REAL item enter the
    /// world, spawned by the host from <see cref="GetItemPrefab"/> and handed its carried magazine
    /// through <see cref="InitializeDroppedWeapon"/>.
    ///
    /// <b>What is deliberately absent.</b> The third-person presentation
    /// (<see cref="WeaponThirdPersonVisualCarrier"/>) is hard-wired to the player metarig and
    /// <c>PlayerControllerB</c>, and is NOT part of this API — a host rig has its own bones and must
    /// place the visual itself from <see cref="TryGetMuzzle"/> and <see cref="TryGetModelBounds"/>.
    ///
    /// <b>Incoming firearm damage.</b> A host that damages a player with a gun hands the victim's
    /// own client that damage through <see cref="ResolveIncomingFirearmDamage"/> first, so the
    /// player's Late Game Upgrades Bullet Resistance applies to the host's rounds exactly as it does
    /// to this pack's. Both members are optional additions to protocol 1: a consumer binds them
    /// separately and treats their absence (an older pack) as no resistance.
    ///
    /// House style, following <see cref="ProgressionApi"/> and <see cref="ExternalTokenGrantApi"/>:
    /// a versioned protocol constant, Try-pattern bools, delegation-only bodies, and Unity/BCL types
    /// only across the boundary — no <c>WeaponConfig</c>, <c>WeaponLandmarks</c> or
    /// <c>Y4NGZWeaponBase</c> ever appears in a signature here, because a reflecting consumer cannot
    /// name them and an internal rename must never break it.
    /// </summary>
    public static class WeaponHostingApi
    {
        /// <summary>
        /// Bump when an existing member's meaning or signature changes; new members alone do not
        /// require it. A consumer reads this first and refuses to bind against a protocol it does
        /// not understand, which is the whole reason it exists on a reflected seam.
        /// </summary>
        public const int ProtocolVersion = 1;

        private const string LogPrefix = "[Y4NGZWeaponHosting]";

        /// <summary>Suffix on every instance <see cref="InstantiateWorldModel"/> produces, so a
        /// cosmetic model is distinguishable from a real item root in a hierarchy dump or a log —
        /// the two look identical otherwise and only one of them can be picked up.</summary>
        private const string HostedVisualSuffix = " (HostedVisual)";

        /// <summary>
        /// One line per distinct failure, for the whole session. A hosted weapon's effects run on
        /// per-shot and per-hit paths, so an unthrottled warning on a missing bundle would be a log
        /// flood rather than a diagnosis.
        /// </summary>
        private static readonly HashSet<string> Reported = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>Reused by <see cref="DrawImpact"/>, which serves both <see cref="PlayImpact"/> and
        /// <see cref="PlayCreatureImpact"/>: it resolves exactly one hit and hands it
        /// to a list-taking effects entry point. Nothing downstream retains the list.</summary>
        private static readonly List<WeaponHit> SingleHit = new List<WeaponHit>(1);

        // ---------------------------------------------------------------------------------------
        // Availability and assets
        // ---------------------------------------------------------------------------------------

        /// <summary>
        /// Whether <paramref name="configId"/> names a weapon this build knows AND whose world-model
        /// assets are actually reachable. Never loads the bundle: a host asks this while deciding
        /// whether to build an armed actor at all, which is long before it wants to pay for a mesh.
        /// </summary>
        public static bool IsWeaponAvailable(string configId)
        {
            try
            {
                if (string.IsNullOrEmpty(configId))
                    return false;

                // WeaponCatalog.ById falls back to the Heavy Shotgun rather than returning null, so
                // "the catalog knows this id" has to be asked by comparing what came back.
                WeaponConfig config = WeaponCatalog.ById(configId);
                if (config == null || !string.Equals(config.Id, configId, StringComparison.Ordinal))
                    return false;

                return WeaponModelRuntimeAssets.AssetsAvailable(configId);
            }
            catch (Exception e)
            {
                ReportOnce("available:" + configId, e);
                return false;
            }
        }

        /// <summary>
        /// The registered network item prefab for this weapon — the real, pickable
        /// <see cref="GrabbableObject"/>, for a host that wants to <c>Spawn</c> one (a death drop).
        /// Null until <c>NativeWeaponRegistry</c> has run its pre-host registration, and null for
        /// any id that is not a native weapon.
        /// </summary>
        public static GameObject GetItemPrefab(string configId)
        {
            try
            {
                return NativeWeaponRegistry.PrefabFor(configId);
            }
            catch (Exception e)
            {
                ReportOnce("prefab:" + configId, e);
                return null;
            }
        }

        /// <summary>
        /// Instantiate a <b>cosmetic-only</b> world model under <paramref name="parent"/>, at
        /// identity local position, rotation and scale.
        ///
        /// <b>What comes back is a mesh and nothing else.</b> Every <see cref="Y4NGZWeaponBase"/>,
        /// <c>NetworkObject</c>, <see cref="Rigidbody"/> and <see cref="Collider"/> is stripped,
        /// immediately rather than deferred — a <c>Destroy</c> leaves a collider live for the rest
        /// of the frame, which is long enough for a physics query to hit a gun that is supposed to
        /// be decoration. The instance is inert: it does not replicate, cannot be picked up, cannot
        /// be shot, and does not push its holder around.
        ///
        /// Identity local TRS is the contract, not a convenience. The landmark table
        /// (<see cref="TryGetMuzzle"/>, <see cref="TryGetModelBounds"/>) is expressed in the model
        /// root's own frame, so a host that wants the muzzle in the right place must place
        /// <paramref name="parent"/> and read the landmarks through it — exactly what the held-weapon
        /// path does with its visual root.
        ///
        /// Forces the bundle load, through the loader's existing already-loaded guard: the normal
        /// case is that LethalLevelLoader loaded the bundle before any of our code ran, and the
        /// <c>LoadFromFile</c> route is insurance behind a one-shot attempt latch, so calling this
        /// before or after the weapon's own assets resolved costs the same either way.
        /// </summary>
        /// <returns>The instance, or null when the weapon has no model, the bundle is missing, or
        /// <paramref name="parent"/> is null or a prefab asset rather than a scene object.</returns>
        public static GameObject InstantiateWorldModel(string configId, Transform parent)
        {
            try
            {
                if (parent == null)
                    return null;

                // A parent in no scene is a prefab asset. Unity refuses to parent under one and
                // creates the instance loose in the active scene instead (#475 M12: Contracted's
                // Blacksite soldier build, log "Cannot instantiate objects with a parent which is
                // persistent"), which handed the host an orphaned model it never placed. Null is
                // the contract's "no model"; the host retries against its scene instance.
                if (!parent.gameObject.scene.IsValid())
                {
                    ReportOnce("model:persistent-parent:" + configId,
                        $"parent '{parent.name}' is a prefab asset, not a scene object; no model was " +
                        "instantiated. Pass a parent from a spawned instance.");
                    return null;
                }

                WeaponModelAssetSet set = WeaponModelRuntimeAssets.ById(configId);
                if (set == null)
                {
                    ReportOnce("model:noset:" + configId,
                        $"'{configId}' has no bundled world model in this build.");
                    return null;
                }

                GameObject prefab = WeaponModelRuntimeAssets.LoadPrefab(set);
                if (prefab == null)
                {
                    // LoadPrefab already logged which addressable and which bundle failed.
                    return null;
                }

                GameObject instance = UnityEngine.Object.Instantiate(prefab, parent, false);
                instance.name = prefab.name + HostedVisualSuffix;
                instance.transform.localPosition = Vector3.zero;
                instance.transform.localRotation = Quaternion.identity;
                instance.transform.localScale = Vector3.one;

                StripGameplayComponents(instance);
                ApplyMaterials(instance, configId);
                SetLayerRecursively(instance, parent.gameObject.layer);

                return instance;
            }
            catch (Exception e)
            {
                ReportOnce("model:" + configId, e);
                return null;
            }
        }

        // ---------------------------------------------------------------------------------------
        // Landmarks
        // ---------------------------------------------------------------------------------------

        /// <summary>
        /// The muzzle, in the model root's LOCAL space — the same frame
        /// <see cref="InstantiateWorldModel"/> mounts at identity, so a host transforms these through
        /// the instance's transform to get world values and picks up its own mount and scale for
        /// free.
        /// </summary>
        /// <param name="localPosition">Metres from the model root, +Z forward / +Y up / +X right.</param>
        /// <param name="localForward">Unit vector out of the bore.</param>
        public static bool TryGetMuzzle(string configId, out Vector3 localPosition, out Vector3 localForward)
        {
            localPosition = Vector3.zero;
            localForward = Vector3.forward;

            try
            {
                WeaponLandmarks landmarks = WeaponLandmarkCatalog.ById(configId);
                if (landmarks == null)
                    return false;

                localPosition = landmarks.MuzzlePosition;
                localForward = landmarks.MuzzleForward.sqrMagnitude > 1e-6f
                    ? landmarks.MuzzleForward.normalized
                    : Vector3.forward;
                return true;
            }
            catch (Exception e)
            {
                ReportOnce("muzzle:" + configId, e);
                return false;
            }
        }

        /// <summary>
        /// The model's authored local-space extents — measured against the real geometry, not fitted
        /// from renderer bounds at runtime. A host uses this to size or seat the weapon on a rig
        /// without having to instantiate it first.
        /// </summary>
        public static bool TryGetModelBounds(string configId, out Bounds bounds)
        {
            bounds = default;

            try
            {
                WeaponLandmarks landmarks = WeaponLandmarkCatalog.ById(configId);
                if (landmarks == null)
                    return false;

                bounds = landmarks.ModelBounds;
                return true;
            }
            catch (Exception e)
            {
                ReportOnce("bounds:" + configId, e);
                return false;
            }
        }

        // ---------------------------------------------------------------------------------------
        // Effects
        // ---------------------------------------------------------------------------------------

        /// <summary>
        /// Muzzle flash at <paramref name="modelRoot"/>'s muzzle landmark. Cosmetic and entirely
        /// local, like every effect in this pack: a host calls this on each client that should see
        /// the shot rather than replicating anything.
        /// </summary>
        /// <param name="worldForward">Where the round actually goes. The flash orients by the SHOT,
        /// not by the bore, because a model seated slightly off-axis on a rig would otherwise throw
        /// its burst visibly sideways. Pass <see cref="Vector3.zero"/> to fall back to the model's
        /// own bore direction.</param>
        /// <param name="scale">Uniform multiplier on the effect's authored rifle size. Pass 1 for
        /// the same size a player's weapon draws.</param>
        public static void PlayMuzzleFlash(GameObject modelRoot, string configId, Vector3 worldForward, float scale)
        {
            try
            {
                if (modelRoot == null)
                    return;

                WeaponLandmarks landmarks = WeaponLandmarkCatalog.ById(configId);
                if (landmarks == null)
                {
                    ReportOnce("flash:nolandmarks:" + configId,
                        $"'{configId}' has no landmark entry, so a muzzle flash has nowhere to go.");
                    return;
                }

                WeaponConfig config = WeaponCatalog.ById(configId);
                string prefabName = config != null && !string.IsNullOrWhiteSpace(config.MuzzleFlashPrefabName)
                    ? config.MuzzleFlashPrefabName
                    : WeaponVfxRuntimeAssets.MuzzleFlash01;

                WeaponMuzzleFlash.PlayHosted(
                    modelRoot,
                    landmarks,
                    prefabName,
                    worldForward,
                    Mathf.Max(0.01f, scale));
            }
            catch (Exception e)
            {
                ReportOnce("flash:" + configId, e);
            }
        }

        /// <summary>The flash <see cref="PlayMuzzleFlashAt"/> draws. Flash 02: 01 reads only from
        /// the side, and 03 is the rifle burst with a 2.4 m side jet, while 02's core glow and short
        /// forward jet still read from any side when scaled down to a small barrel.</summary>
        private const string ExternalMuzzleFlashPrefab = WeaponVfxRuntimeAssets.MuzzleFlash02;

        /// <summary>
        /// External seam, bound by name with exactly these parameter types: this pack's own muzzle
        /// flash at a muzzle the caller places, for a gun that is not one of this pack's weapons.
        /// The flash only, no vanilla flare or light. Cosmetic and local: call it on each client
        /// that should see the shot. A new member, so <see cref="ProtocolVersion"/> stays 1. Never
        /// throws.
        /// </summary>
        /// <param name="parent">Carries the flash for its brief life, or null. Its scale never
        /// reaches the drawn size.</param>
        /// <param name="worldPosition">The muzzle, in world space.</param>
        /// <param name="worldForward">Out of the bore, in world space; any length but zero.</param>
        /// <param name="scale">Multiplier on the flash's authored rifle size.</param>
        /// <returns>True when a flash was drawn; false when <paramref name="scale"/> is 0 or less
        /// or not finite, <paramref name="worldPosition"/> or
        /// <paramref name="worldForward"/> is not finite, <paramref name="worldForward"/> is zero,
        /// the flash asset did not load, or anything failed.</returns>
        public static bool PlayMuzzleFlashAt(Transform parent, Vector3 worldPosition, Vector3 worldForward, float scale)
        {
            try
            {
                if (!IsFinite(worldPosition) || !IsFinite(worldForward))
                    return false;

                // Zero, or so long its square overflowed: normalising left no direction.
                Vector3 forward = worldForward.normalized;
                if (!(forward.sqrMagnitude > 0.5f))
                    return false;

                // A scale of 0 or less, NaN or infinity draws nothing.
                if (!(scale > 0f) || float.IsInfinity(scale))
                    return false;

                return WeaponMuzzleFlash.PlayAt(
                    parent,
                    worldPosition,
                    forward,
                    ExternalMuzzleFlashPrefab,
                    scale);
            }
            catch (Exception e)
            {
                ReportOnce("flashat", e);
                return false;
            }
        }

        /// <summary>
        /// The weapon's authored fire variations, in cycle order, with unresolved slots dropped. A
        /// host plays these itself through its own <see cref="AudioSource"/> — this pack cannot play
        /// a shot for an actor it does not own.
        /// </summary>
        /// <returns>Never null; an empty array when the weapon has no authored fire audio or its
        /// bundle is missing, which the caller should treat as "use your own fallback".</returns>
        public static AudioClip[] GetFireClips(string configId)
        {
            try
            {
                WeaponModelAssetSet set = WeaponModelRuntimeAssets.ById(configId);
                if (set == null || set.FireClipNames == null || set.FireClipNames.Length == 0)
                    return Array.Empty<AudioClip>();

                var clips = new List<AudioClip>(set.FireClipNames.Length);
                foreach (string name in set.FireClipNames)
                {
                    AudioClip clip = WeaponModelRuntimeAssets.LoadClip(set, name);
                    if (clip != null)
                        clips.Add(clip);
                }

                return clips.Count > 0 ? clips.ToArray() : Array.Empty<AudioClip>();
            }
            catch (Exception e)
            {
                ReportOnce("fireclips:" + configId, e);
                return Array.Empty<AudioClip>();
            }
        }

        /// <summary>
        /// The weapon's two full reload takes: <paramref name="tactical"/> for a reload with a round
        /// still chambered, <paramref name="empty"/> for one from slide-lock. Either may be null on
        /// its own — a weapon can ship one and not the other — so a host checks each before playing.
        /// </summary>
        /// <returns>True when at least one take resolved.</returns>
        public static bool TryGetReloadClips(string configId, out AudioClip tactical, out AudioClip empty)
        {
            tactical = null;
            empty = null;

            try
            {
                WeaponModelAssetSet set = WeaponModelRuntimeAssets.ById(configId);
                if (set == null)
                    return false;

                tactical = WeaponModelRuntimeAssets.LoadClip(set, set.ReloadTacClipName);
                empty = WeaponModelRuntimeAssets.LoadClip(set, set.ReloadEmptyClipName);
                return tactical != null || empty != null;
            }
            catch (Exception e)
            {
                ReportOnce("reloadclips:" + configId, e);
                return false;
            }
        }

        /// <summary>
        /// Everything this pack draws and plays where a round lands: the surface or creature burst,
        /// the bullet hole, the material impact clip, and creature blood — the same set, through the
        /// same entry point and the same caps and pools, that
        /// <c>Y4NGZWeaponBase.ApplyShot</c> triggers per hit for a player's shot.
        ///
        /// A host resolves its own hit however it likes (its AI already traced the shot) and hands
        /// the contact over; nothing here re-traces anything. Cosmetic and local — call it on each
        /// client that should see the impact.
        /// </summary>
        /// <param name="hitCollider">What the round struck. Load-bearing rather than optional: the
        /// surface family, the creature material, and whether this is a creature hit at all are all
        /// read off it, and a null collider draws nothing.</param>
        public static void PlayImpact(Vector3 point, Vector3 normal, Collider hitCollider, string configId)
        {
            try
            {
                if (hitCollider == null)
                    return;

                bool hitEnemy = hitCollider.GetComponentInParent<EnemyAICollisionDetect>() != null;
                DrawImpact(point, normal, hitCollider, configId, hitEnemy);
            }
            catch (Exception e)
            {
                ReportOnce("impact:" + configId, e);
            }
        }

        /// <summary>
        /// A creature impact the caller has already judged to be a creature (#680): the chainsaw's
        /// creature contact. <see cref="PlayImpact"/> decides "creature or world" by looking for
        /// <c>EnemyAICollisionDetect</c> above the collider, and on the host the chainsaw can
        /// accept an Enemies-layer collider that has none; that hit was then drawn as a world hit,
        /// with a bullet hole parented to the creature that floated in the air after it died. This
        /// entry point is told it is a creature, so the hit is always drawn as a creature impact
        /// and can never reach the world path's burst, surface clip or bullet hole. Internal, so it
        /// is not part of the hosting seam and <see cref="ProtocolVersion"/> does not move.
        /// </summary>
        internal static void PlayCreatureImpact(Vector3 point, Vector3 normal, Collider creatureCollider, string configId)
        {
            try
            {
                if (creatureCollider == null)
                    return;

                DrawImpact(point, normal, creatureCollider, configId, hitEnemy: true);
            }
            catch (Exception e)
            {
                ReportOnce("creatureimpact:" + configId, e);
            }
        }

        /// <summary>
        /// The shared body of <see cref="PlayImpact"/> and <see cref="PlayCreatureImpact"/>: build
        /// the one hit and hand it to the effects entry point. Throws; each caller reports under
        /// its own key. <paramref name="hitEnemy"/> is decided by the caller.
        /// </summary>
        private static void DrawImpact(
            Vector3 point, Vector3 normal, Collider hitCollider, string configId, bool hitEnemy)
        {
            var hit = new WeaponHit
            {
                Point = point,
                Normal = normal,
                Collider = hitCollider,
                Distance = 0f,
                HitEnemy = hitEnemy,
                // A creature carries no surface; the world path reads one off the collider the
                // same way the ballistics pass does.
                SurfaceIndex = hitEnemy
                    ? WeaponSurfaceClassifier.UnknownSurface
                    : WeaponSurfaceClassifier.ResolveSurfaceIndex(hitCollider),
            };

            WeaponConfig config = WeaponCatalog.ById(configId);

            SingleHit.Clear();
            SingleHit.Add(hit);
            WeaponImpactEffects.PlayShotImpacts(
                SingleHit,
                1f,
                config != null ? config.AmmoType : WeaponAmmoType.HeavyCaliberRounds);
            SingleHit.Clear();
        }

        /// <summary>
        /// A world impact already resolved to a surface (#531): the chainsaw's world contact, on the
        /// host from the collider it touched and on a client from the WorldContact message. Draws
        /// what <see cref="PlayImpact"/> draws for a world collider (burst, the surface clip when
        /// <paramref name="playSurfaceAudio"/>, the same
        /// caps and pools) from the given surface index and family, without resolving either again,
        /// and a bullet hole only when <paramref name="kind"/> leaves one
        /// (<see cref="WeaponWorldImpactFamilies.LeavesBulletHole"/>), or a melee mark when it leaves
        /// that (<see cref="WeaponWorldImpactFamilies.LeavesMark"/>, #722; the chainsaw's ragged chop).
        /// <paramref name="surfaceCollider"/> is only named in the burst's diagnostic (a mark finds its
        /// own static anchor from the point and normal); null is fine.
        /// <paramref name="strikeDirection"/> is the sanitised world direction the weapon travelled,
        /// zero for none. The caller has already judged it a
        /// surface (<see cref="WeaponImpactEffects.IsImpactSurface"/>). Internal, so it is not part
        /// of the hosting seam and <see cref="ProtocolVersion"/> does not move.
        /// </summary>
        internal static void PlayWorldImpact(
            Vector3 point, Vector3 normal, Collider surfaceCollider, int surfaceIndex, WeaponWorldImpactFamily family,
            WeaponWorldContactKind kind, Vector3 strikeDirection, string configId, bool playSurfaceAudio = true)
        {
            try
            {
                WeaponImpactEffects.PlayResolvedWorldImpact(
                    point,
                    normal,
                    surfaceCollider,
                    surfaceIndex,
                    family,
                    kind,
                    1f,
                    strikeDirection,
                    playSurfaceAudio);
            }
            catch (Exception e)
            {
                ReportOnce("worldimpact:" + configId, e);
            }
        }

        // ---------------------------------------------------------------------------------------
        // Death drop
        // ---------------------------------------------------------------------------------------

        /// <summary>
        /// Author a server-spawned instance of <see cref="GetItemPrefab"/> with the magazine and
        /// safety the dead actor was carrying, instead of the free full magazine every weapon
        /// otherwise starts with.
        ///
        /// <b>Call it on the server, and in either order relative to <c>NetworkObject.Spawn</c>.</b>
        /// Initialise-then-spawn and spawn-then-initialise both land correctly: the values survive
        /// the item's own <c>Start</c> either way, and they reach clients either through the
        /// spawn-time state publish or through a correcting publish issued here. Late joiners are
        /// covered by the spawn-time publish in both orders.
        /// </summary>
        /// <param name="magazine">Rounds loaded. Clamped into 0..the weapon's magazine size, so a
        /// host cannot hand out a 200-round rifle by passing a number it liked.</param>
        /// <returns>False when the instance is not a Y4NGZ weapon at all, which is the one case a
        /// host should notice — it means it spawned the wrong prefab.</returns>
        public static bool InitializeDroppedWeapon(GameObject spawnedInstance, int magazine, bool safetyOn)
        {
            try
            {
                if (spawnedInstance == null)
                    return false;

                Y4NGZWeaponBase weapon = spawnedInstance.GetComponent<Y4NGZWeaponBase>();
                if (weapon == null)
                {
                    ReportOnce("drop:noweapon",
                        $"'{spawnedInstance.name}' carries no Y4NGZ weapon component; nothing was initialised.");
                    return false;
                }

                weapon.InitializeExternally(magazine, safetyOn);
                return true;
            }
            catch (Exception e)
            {
                ReportOnce("drop", e);
                return false;
            }
        }

        // ---------------------------------------------------------------------------------------
        // Incoming firearm damage
        // ---------------------------------------------------------------------------------------

        /// <summary>
        /// <paramref name="damage"/> after the LOCAL player's Late Game Upgrades Bullet Resistance,
        /// never below 0 and never above <paramref name="damage"/>.
        ///
        /// <b>Call it on the victim's own client, once per hit, immediately before that client's
        /// <c>DamagePlayer</c>.</b> The rank read is the local player's, so the host must not call
        /// this for someone else, and a hit applied twice would be resisted twice. Pass bullet
        /// damage only: fire, blades, blunt hits and explosions are not what the upgrade resists.
        /// </summary>
        /// <returns><paramref name="damage"/> unchanged when resistance is unavailable, the local
        /// player owns no rank, or anything fails.</returns>
        public static int ResolveIncomingFirearmDamage(int damage)
        {
            try
            {
                return BetterArmory.LguFirearmBridge.ResolveIncomingFirearmDamage(damage);
            }
            catch (Exception e)
            {
                ReportOnce("incomingfirearm", e);
                return damage;
            }
        }

        /// <summary>
        /// Whether <see cref="ResolveIncomingFirearmDamage"/> can reduce anything on this client:
        /// the <c>Apply Firearm Upgrades</c> switch is on and Late Game Upgrades is loaded, ready and
        /// exposes Bullet Resistance. Says nothing about whether the local player owns a rank.
        /// </summary>
        public static bool IsIncomingFirearmResistanceAvailable()
        {
            try
            {
                return BetterArmory.LguFirearmBridge.IncomingFirearmResistanceAvailable;
            }
            catch (Exception e)
            {
                ReportOnce("incomingfirearm:available", e);
                return false;
            }
        }

        // ---------------------------------------------------------------------------------------
        // Helpers
        // ---------------------------------------------------------------------------------------

        /// <summary>
        /// Make the instance decoration. The shipped model prefabs carry none of these today, so on
        /// the happy path this walk finds nothing — it exists because a re-authored bundle that
        /// quietly gains a collider would otherwise turn every soldier's rifle into world geometry,
        /// and that is a bug nobody would think to look for here.
        /// </summary>
        private static void StripGameplayComponents(GameObject instance)
        {
            foreach (Y4NGZWeaponBase weapon in instance.GetComponentsInChildren<Y4NGZWeaponBase>(true))
                UnityEngine.Object.DestroyImmediate(weapon);

            foreach (Unity.Netcode.NetworkObject networkObject
                     in instance.GetComponentsInChildren<Unity.Netcode.NetworkObject>(true))
                UnityEngine.Object.DestroyImmediate(networkObject);

            // Colliders before rigidbodies: a Rigidbody removed first leaves its colliders briefly
            // reparented onto whatever body is above them in the host's hierarchy.
            foreach (Collider collider in instance.GetComponentsInChildren<Collider>(true))
                UnityEngine.Object.DestroyImmediate(collider);

            foreach (Rigidbody body in instance.GetComponentsInChildren<Rigidbody>(true))
                UnityEngine.Object.DestroyImmediate(body);
        }

        /// <summary>
        /// Fill empty material slots from the weapon's own loaded set.
        ///
        /// The bundled prefab normally arrives fully dressed — its materials were ported to HDRP/Lit
        /// by the authoring builder precisely so they render here — so this is a repair, not a
        /// re-skin: only a slot that is null or an array that is empty gets written, and a model
        /// that came in correct is left byte-identical to what a player's rifle uses.
        /// </summary>
        private static void ApplyMaterials(GameObject instance, string configId)
        {
            Material[] materials = WeaponModelRuntimeAssets.LoadWeaponMaterials(configId);
            if (materials == null || materials.Length == 0)
                return;

            foreach (Renderer renderer in instance.GetComponentsInChildren<Renderer>(true))
            {
                Material[] current = renderer.sharedMaterials;
                if (current == null || current.Length == 0)
                {
                    renderer.sharedMaterials = materials;
                    continue;
                }

                bool anyMissing = false;
                for (int i = 0; i < current.Length; i++)
                {
                    if (current[i] != null)
                        continue;

                    anyMissing = true;
                    current[i] = materials[Mathf.Min(i, materials.Length - 1)];
                }

                if (anyMissing)
                    renderer.sharedMaterials = current;
            }
        }

        private static void SetLayerRecursively(GameObject root, int layer)
        {
            if (root == null)
                return;

            root.layer = layer;
            for (int i = 0; i < root.transform.childCount; i++)
                SetLayerRecursively(root.transform.GetChild(i).gameObject, layer);
        }

        /// <summary>No component is NaN or infinite.</summary>
        private static bool IsFinite(Vector3 v)
        {
            return !float.IsNaN(v.x) && !float.IsInfinity(v.x)
                && !float.IsNaN(v.y) && !float.IsInfinity(v.y)
                && !float.IsNaN(v.z) && !float.IsInfinity(v.z);
        }

        private static void ReportOnce(string key, Exception e)
        {
            ReportOnce(key, e != null ? e.ToString() : "<no detail>");
        }

        private static void ReportOnce(string key, string detail)
        {
            if (!Reported.Add(key ?? string.Empty))
                return;

            Plugin.Log?.LogWarning($"{LogPrefix} {key}: {detail} Logged once.");
        }
    }
}
