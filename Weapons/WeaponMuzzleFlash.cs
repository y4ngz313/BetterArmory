using System.Collections.Generic;
using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Muzzle flash — gate 3's end-to-end proof, and the first gameplay consumer of the weapon
    /// landmark contract.
    ///
    /// The flash spawns at the weapon's muzzle landmark, which for the M1911 is a measured point
    /// 13.15 cm ahead of the model origin on the bore axis. It refuses to place anything when the
    /// landmark host is not authoritative: a wrong host resolves every landmark to somewhere
    /// plausible and wrong, so a flash hanging in mid-air beside the gun would look like a VFX bug
    /// when it is really a mounting bug. Reporting is better than guessing.
    ///
    /// <b>Which model.</b> A held weapon exists twice — the networked world-model item, and the local
    /// player's first-person prop — and the same landmark resolves to two places metres apart. The
    /// origin follows whichever one the viewer is actually looking at; see <see cref="Play"/>. The
    /// guard above cannot make that call, and did not: it asks whether the landmarks resolve against
    /// the right object, not whether the right object is the one on screen.
    ///
    /// Lifetime rules follow the weapon VFX section of <c>docs/weapons/README.md</c>:
    /// every instance gets a lifetime and there is a global live cap that retires oldest first,
    /// because sustained automatic fire is the stress case this pack is built for. Nothing here
    /// allocates or logs on the per-shot path. That bookkeeping now lives in
    /// <see cref="VfxInstanceCache"/>, shared with <see cref="WeaponImpactEffects"/>; retired
    /// hierarchies are pooled per prefab and parked active (see the Cache field for the
    /// measurements that forced both).
    /// </summary>
    internal static class WeaponMuzzleFlash
    {
        /// <summary>Hard ceiling on simultaneous live flashes across every weapon and every player.
        /// A flash lasts a fraction of a second, so this is only ever reached under sustained
        /// automatic fire from several shooters at once — which is exactly when it must not grow
        /// without bound.</summary>
        private const int MaxLiveInstances = 24;

        /// <summary>Live ceiling per prefab, and for the vanilla flare overlay's pool key (#680). A
        /// 750 RPM MX16A4 on flash02 (~1.12 s of life per shot) would otherwise keep ~14 live
        /// hierarchies and fill the global cap of 24 on its own; 8 keeps ~0.64 s of history, and at
        /// the cap the oldest is replayed in place for the new shot
        /// (<see cref="VfxInstanceCache.TryRecycleOldest"/>, #680 K).</summary>
        private const int MaxLiveFlashesPerPrefab = 8;

        /// <summary>Seconds before an instance is retired. Longer than the particle systems actually
        /// run, so the visual ends naturally and this is only a backstop against a system that never
        /// reports itself finished.</summary>
        private const float InstanceLifetime = 1.5f;

        /// <summary>Pooled since 2026-08-06: the ExtremeStep profiler measured the per-shot
        /// <c>Object.Instantiate</c> of a 10-15 system flash hierarchy hitching every full-auto
        /// frame (Y4NGZWeaponBase.Update, 35-115 ms spikes) — the same Instantiate-storm mechanism
        /// the 2026-08-02 X18 comparison proved for impacts. The pool mirrors
        /// <see cref="WeaponImpactEffects"/>: clone/walk/capture once, then move-and-replay per shot.
        ///
        /// Parked active since #680 K: the shot-cost probe then measured <c>SetActive(true)</c> on
        /// a rented flash02 (14 particle systems, 11 in Mesh render mode with GPU instancing) at
        /// 90-150 ms a shot, also for instances that had been active before, while replaying a flash
        /// recycled in place cost 0.05 ms. Retired flashes and flares are now parked, stopped and
        /// cleared under an active root far below the world, and come back without an activation;
        /// the impact cache still deactivates.</summary>
        private static readonly VfxInstanceCache Cache =
            new VfxInstanceCache(MaxLiveInstances, MaxLiveInstances, keepPooledActive: true);

        private static bool _hostWarningLogged;

        /// <summary>
        /// Play the flash for one shot. Safe to call on every client — this is cosmetic and resolves
        /// locally, which is the property the whole VFX design depends on.
        /// </summary>
        /// <param name="shotDirection">Where the bullet actually goes. PROVEN IN GAME 2026-07-27 to
        /// matter: with the M1911 held on an uncalibrated mount the model's bore pointed 89.5 deg
        /// away from the aim axis, so a flash oriented by the bore fired sideways across the screen
        /// while the shot went forward. <see cref="Y4NGZWeaponBase.TryGetShotRay"/> already made this
        /// call for the shot itself — muzzle POSITION from the landmark, DIRECTION from the camera —
        /// and the flash has to make the same one or the two disagree on screen. Pass
        /// <c>Vector3.zero</c> to fall back to the bore direction.</param>
        /// <param name="scale">Uniform scale on the effect. These are RVFX effects authored at
        /// rifle proportions with 5-30 cm particles; a pistol may want them smaller or larger, and
        /// that is a look decision with no in-game verdict yet, so it is a dial rather than a
        /// constant.</param>
        /// <param name="fpWeapon">The weapon as the first-person system knows it, or null. Together
        /// with <paramref name="fpHeldBy"/> this is what lets the flash spawn on the model the viewer
        /// is actually looking at — see the origin selection below. Both null means "world model", so
        /// every existing caller keeps its current behaviour.</param>
        /// <param name="fpHeldBy">Who is holding it. Only the LOCAL player can be looking at a
        /// first-person prop; for everyone else this resolves to the world model, which is correct.</param>
        /// <param name="vanillaFlareScale">Size of the vanilla shotgun flare overlay (#680) on top of
        /// the RVFX flash: the weapon's <see cref="WeaponConfig.VanillaFlareScale"/>, passed by the
        /// caller. A first-person correction is applied inside. Zero or less plays no
        /// overlay.</param>
        internal static void Play(
            GameObject weaponInstance,
            WeaponLandmarks landmarks,
            string prefabName,
            Vector3 shotDirection = default,
            float scale = 1f,
            IY4NGZFpWeapon fpWeapon = null,
            PlayerControllerB fpHeldBy = null,
            float vanillaFlareScale = 0f)
        {
            if (weaponInstance == null || landmarks == null)
                return;

            Cache.RetireExpired();

            // WHICH MODEL IS ON SCREEN. A held weapon exists twice: the networked world-model item at
            // the third-person held-item transform, and — for the local player with first-person
            // animation running — the FP prop under hand.R. They are metres apart. WeaponVisualBore
            // is the single answer to "where is the gun on this viewer's screen" for every cosmetic
            // consumer.
            if (!WeaponVisualBore.TryResolve(
                    weaponInstance, landmarks, fpWeapon, fpHeldBy,
                    out Vector3 origin, out Vector3 direction, out Transform host,
                    out bool firstPerson, out WeaponVisualBoreFailure failure))
            {
                if (failure == WeaponVisualBoreFailure.NonAuthoritativeHost && !_hostWarningLogged)
                {
                    _hostWarningLogged = true;
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZWeaponVfx] Muzzle flash suppressed: '{weaponInstance.name}' has no child " +
                        $"named '{landmarks.VisualRootName}', so the muzzle landmark would resolve to the " +
                        "wrong place. Logged once.");
                }

                return;
            }

            // The body animator and the carrier can both move the world model
            // between this event and rendering. Bind the particles to the final
            // pose so their first frame does not inherit the idle-to-action swing.
            if (!firstPerson && weaponInstance.TryGetComponent(out WeaponThirdPersonVisualCarrier carrier)
                && carrier.TryQueueFlash(host, new HeldFlash
                {
                    Prefab = prefabName, Direction = shotDirection, Scale = scale, Flare = vanillaFlareScale,
                }))
                return;

            PlayHeld(prefabName, origin, direction, shotDirection, host, firstPerson, scale, vanillaFlareScale);
        }

        internal struct HeldFlash
        {
            internal string Prefab;
            internal Vector3 Direction;
            internal float Scale;
            internal float Flare;

            internal void Show(GameObject item, Transform host, WeaponLandmarks row)
            {
                if (WeaponLandmarkResolver.TryGetBore(item, row, out Vector3 origin, out Vector3 forward))
                    PlayHeld(Prefab, origin, forward, Direction, host, false, Scale, Flare);
            }
        }

        private static void PlayHeld(string prefabName, Vector3 origin, Vector3 direction,
            Vector3 shotDirection, Transform host, bool firstPerson, float scale, float vanillaFlareScale)
        {
            Spawn(prefabName, origin, direction, shotDirection, host, firstPerson, scale);

            // The vanilla shotgun's flame flare and muzzle light, at the same bore. Held weapons
            // only: PlayHosted never plays it.
            if (vanillaFlareScale > 0f)
                SpawnVanillaFlare(origin, direction, shotDirection, host, firstPerson, vanillaFlareScale);
        }

        /// <summary>
        /// Play the flash on a model that is NOT a <see cref="Y4NGZWeaponBase"/> item — a cosmetic
        /// weapon hosted on some other actor by <see cref="WeaponHostingApi"/> (#168).
        ///
        /// <see cref="Play"/> cannot serve that case and must not be bent to: its bore resolution
        /// asks <see cref="WeaponVisualBore"/> which of a HELD weapon's two models the viewer is
        /// looking at, and its authoritative-host guard requires a child named
        /// <see cref="WeaponLandmarks.VisualRootName"/> — neither of which a bare hosted visual has.
        /// A hosted visual has exactly one model and its root IS the landmark frame, so the muzzle
        /// resolves directly off <paramref name="modelRoot"/> and nothing about the held-weapon path
        /// changes. Everything after the origin is decided is the same code, shared below.
        /// </summary>
        /// <param name="modelRoot">The hosted visual's root, whose local frame the landmark values
        /// are expressed in. The flash parents here, so it rides the model.</param>
        /// <param name="shotDirection">Where the round goes, or <c>Vector3.zero</c> to orient by the
        /// model's own bore — same contract as <see cref="Play"/>'s parameter of the same name.</param>
        internal static void PlayHosted(
            GameObject modelRoot,
            WeaponLandmarks landmarks,
            string prefabName,
            Vector3 shotDirection = default,
            float scale = 1f)
        {
            if (modelRoot == null || landmarks == null)
                return;

            Cache.RetireExpired();

            Transform host = modelRoot.transform;
            Vector3 origin = host.TransformPoint(landmarks.MuzzlePosition);
            Vector3 bore = landmarks.MuzzleForward.sqrMagnitude > 1e-6f
                ? host.TransformDirection(landmarks.MuzzleForward).normalized
                : host.forward;

            Spawn(prefabName, origin, bore, shotDirection, host, firstPerson: false, scale: scale);
        }

        /// <summary>
        /// Play the flash at a muzzle the caller placed, on no weapon model at all, behind
        /// <see cref="WeaponHostingApi.PlayMuzzleFlashAt"/>: no landmarks, no bore resolution and no
        /// vanilla flare overlay. <paramref name="worldPosition"/> and <paramref name="worldForward"/>
        /// are already world space; <paramref name="parent"/> only carries the flash, and
        /// <see cref="Spawn"/>'s host compensation keeps its drawn size independent of the parent's
        /// scale (Hierarchy scaling), as on a hosted model.
        /// </summary>
        /// <returns>False when the prefab did not resolve, so nothing was drawn.</returns>
        internal static bool PlayAt(
            Transform parent,
            Vector3 worldPosition,
            Vector3 worldForward,
            string prefabName,
            float scale)
        {
            Cache.RetireExpired();
            return Spawn(prefabName, worldPosition, worldForward, Vector3.zero, parent, firstPerson: false, scale: scale);
        }

        /// <summary>
        /// Everything from "the origin is decided" onwards, shared by the held-weapon, hosted and
        /// caller-placed paths. Returns false when the prefab did not resolve, so nothing was drawn.
        /// </summary>
        private static bool Spawn(
            string prefabName,
            Vector3 origin,
            Vector3 direction,
            Vector3 shotDirection,
            Transform host,
            bool firstPerson,
            float scale)
        {
            GameObject prefab = WeaponVfxRuntimeAssets.LoadPrefab(prefabName);
            if (prefab == null)
                return false;

            // At the per-prefab cap the oldest live flash of this prefab is replayed in place instead
            // of being retired into the pool and rented straight back; under it, room is made against
            // the global cap and a flash is rented. Both caps hold either way.
            bool recycled = Cache.TryRecycleOldest(
                prefabName, MaxLiveFlashesPerPrefab, InstanceLifetime, out VfxInstanceCache.Entry flash);
            if (!recycled)
                Cache.EnforceCapacityForNewInstance();

            // Orient by the shot, not the bore. See the shotDirection parameter note.
            Vector3 facing = shotDirection.sqrMagnitude > 1e-6f ? shotDirection.normalized : direction;

            // Per-shot variation. LookRotation alone spawns every flash with an identical roll and
            // size, and at 750 RPM those overlapping identical petals strobe into one static image.
            // A random roll about the bore plus a small size jitter makes each shot's flash its own
            // event — the same trick the RVFX demo scenes get from their (stripped) helper scripts'
            // start-rotation randomisation.
            Quaternion orientation = Quaternion.LookRotation(facing)
                * Quaternion.Euler(0f, 0f, Random.Range(0f, 360f));
            float shotJitter = Random.Range(0.85f, 1.15f);
            if (!recycled)
                flash = RentFlash(prefabName, prefab);
            GameObject instance = flash.Instance;
            Transform placed = instance.transform;

            // A pooled hierarchy comes back parented to the cache's parking root, a recycled one to
            // whatever weapon last fired it. Detach and restore the authored scale FIRST, so the
            // placement math below runs against the same starting state a fresh Instantiate had —
            // worldPositionStays would otherwise bake the previous host's scale into localScale and
            // compound per reuse.
            //
            // Parent to the host so the flash rides the weapon for its brief life. A flash is a few
            // frames at the muzzle, unlike barrel smoke, which wants world-space simulation so it
            // trails behind instead of rigidly following. In first person the host is the FP prop, so
            // the burst tracks the viewmodel through recoil and the reload rather than the item.
            //
            // A flash already under this host — recycled on the same gun at full auto, or a
            // recycled root played with no host — is only re-placed: detaching and
            // reparenting a 10-15 system hierarchy twice per shot was most of the per-shot cost. A
            // parked flash sits under the cache's parking root and always takes the full path. The
            // localScale that reparent would have produced is computed from the host's uniform world
            // scale; a non-uniform host takes the full path, so the result never differs from it.
            Vector3 hostedScale;
            if (placed.parent == host && TryHostCompensatedScale(host, flash.BaseScale, out hostedScale))
            {
                placed.SetPositionAndRotation(origin, orientation);
            }
            else
            {
                placed.SetParent(null, worldPositionStays: false);
                placed.localScale = flash.BaseScale;
                placed.SetPositionAndRotation(origin, orientation);
                if (host != null)
                    placed.SetParent(host, worldPositionStays: true);
                hostedScale = placed.localScale;
            }

            // Render wherever the FP prop renders. The prefab carries the layer it was authored on,
            // which suits the world model — that path is proven in game and is deliberately left
            // byte-identical here — but an FP prop drawn by a different camera would show the gun and
            // cull the flash. Adopting the host's layer says "this effect is part of that model"
            // without hardcoding a layer number, and only where the layer might differ. A pooled
            // instance may still carry a previous FP layer, so the world path restores the authored
            // layers instead of assuming the prefab's are still in place.
            ApplyViewLayers(instance, (FlashState)flash.State, firstPerson, host);

            // After reparenting, so it is not undone by worldPositionStays recomputing localScale.
            // The particle systems use Hierarchy scaling mode, so this scales the effect itself.
            // shotJitter rides on top of the configured scale so the dial still means what it says.
            // Always assigned: a recycled flash still carries the previous shot's jittered scale.
            float effectiveScale = (scale > 0f ? scale : 1f) * shotJitter;
            placed.localScale = Mathf.Approximately(effectiveScale, 1f) ? hostedScale : hostedScale * effectiveScale;

            // Only an inactive instance is activated: a recycled flash is live and a rented one was
            // parked active, and a fresh RVFX clone is active from its Instantiate, so on the fire
            // path this is a fresh clone of an inactive template (the vanilla flare's) alone.
            if (!instance.activeSelf)
                instance.SetActive(true);
            ReplaySystems(flash.Systems);

            if (!recycled)
                Cache.Track(flash, InstanceLifetime);
            WeaponVfxHousekeeping.EnsureDriver();
            return true;
        }

        /// <summary>Relative spread under which a host's world scale counts as uniform for
        /// <see cref="TryHostCompensatedScale"/>.</summary>
        private const float UniformHostScaleTolerance = 1e-4f;

        /// <summary>
        /// The localScale <c>SetParent(host, worldPositionStays: true)</c> gives a root of
        /// <paramref name="baseScale"/>, without reparenting (#680 K): <paramref name="baseScale"/>
        /// over the host's uniform world scale, or <paramref name="baseScale"/> itself with no host.
        /// False for a degenerate or non-uniform host scale, where that compensation depends on the
        /// relative rotation; the caller then takes the full detach and reparent.
        /// </summary>
        private static bool TryHostCompensatedScale(Transform host, Vector3 baseScale, out Vector3 localScale)
        {
            localScale = baseScale;
            if (host == null)
                return true;

            Vector3 lossy = host.lossyScale;
            float uniform = lossy.x;
            float tolerance = uniform * UniformHostScaleTolerance;
            if (uniform <= 1e-6f
                || Mathf.Abs(lossy.y - uniform) > tolerance
                || Mathf.Abs(lossy.z - uniform) > tolerance)
                return false;

            localScale = baseScale / uniform;
            return true;
        }

        /// <summary>
        /// First-person size factor for the vanilla flare. In first person the camera sits tens of
        /// centimetres behind the muzzle, so a flare authored for a shotgun seen from across a room
        /// (~0.3 m of billboard at the vanilla scale) fills the viewmodel and hides the gun and hand
        /// (Lawson, 2026-10-26, X18: "an orange unlit blob covering the whole pistol and hand for
        /// ~130 ms"). In third person the same billboard can outrun the model during
        /// a quick raise. Keep it compact and close to the primary flash. Both factors
        /// multiply the weapon-specific <see cref="WeaponConfig.VanillaFlareScale"/>.
        /// </summary>
        private const float FirstPersonFlareScale = 0.35f;
        private const float ThirdPersonFlareScale = 0.30f;

        /// <summary>
        /// The vanilla shotgun flare overlay (#680): a pooled clone of vanilla's
        /// <c>BulletParticleFlare</c> (the flame flipbook, plus the inactive <c>FlareLight</c> its
        /// Lights module copies per particle) played at the RVFX flash's bore and facing.
        ///
        /// <b>Placement.</b> The flare is a billboard centred on its transform, so spawning it AT the
        /// bore put half of it behind the muzzle, over the gun. It is pushed forward along the shot
        /// by half its world-space start size so the sprite's rear edge sits at the muzzle and the
        /// flame leaves the barrel. It is then parented to the bore host (the FP prop in first
        /// person), the same detach/reset/place/parent/scale order <see cref="Spawn"/> uses, so it
        /// rides the viewmodel through the camera kick instead of hanging in world space where the
        /// shot left. With no host it stays a world-space root. The particle systems simulate and
        /// scale in Local space, so the flame is carried along with that transform either way.
        ///
        /// It shares the flash cache, so the per-key cap, the global cap, death retirement, the
        /// in-place recycle at the cap (#680 K), parking and the round-reset <see cref="StopAll"/>
        /// all cover it; <see cref="VfxInstanceCache"/> reparents to its parking root before
        /// banking, so a parented flare never dies with its weapon while pooled.
        /// </summary>
        private static void SpawnVanillaFlare(
            Vector3 origin,
            Vector3 direction,
            Vector3 shotDirection,
            Transform host,
            bool firstPerson,
            float scale)
        {
            GameObject template = WeaponVfxRuntimeAssets.LoadVanillaFlareTemplate();
            if (template == null)
                return;

            bool recycled = Cache.TryRecycleOldest(
                WeaponVfxRuntimeAssets.VanillaShotgunFlare, MaxLiveFlashesPerPrefab, InstanceLifetime,
                out VfxInstanceCache.Entry flare);
            if (!recycled)
                Cache.EnforceCapacityForNewInstance();

            // Same facing and per-shot variation as the RVFX flash; the cone emits along local +Z.
            Vector3 facing = shotDirection.sqrMagnitude > 1e-6f ? shotDirection.normalized : direction;
            Quaternion orientation = Quaternion.LookRotation(facing)
                * Quaternion.Euler(0f, 0f, Random.Range(0f, 360f));
            float shotJitter = Random.Range(0.85f, 1.15f);
            float viewFactor = firstPerson ? FirstPersonFlareScale : ThirdPersonFlareScale;
            float effectiveScale = scale * viewFactor * shotJitter;
            if (!recycled)
                flare = RentVanillaFlare(template);
            GameObject instance = flare.Instance;
            FlashState flareState = (FlashState)flare.State;

            // Reapply the authored speed on every first-person rent, even when
            // the same pooled instance just played on another player's model.
            if (flareState.FlareRoot != null)
            {
                var main = flareState.FlareRoot.main;
                main.startSpeedMultiplier = firstPerson ? flareState.FlareSpeed : 0f;
            }

            // Keep the first-person rear edge clear of the viewmodel. From the
            // side the billboard needs to overlap the smaller primary flash.
            float worldStartSize = flare.BaseScale.x * effectiveScale * WeaponVfxRuntimeAssets.VanillaFlareStartSizeMax;
            float forwardOffset = (firstPerson ? 0.5f : 0.15f) * worldStartSize;
            Vector3 offsetOrigin = origin + facing * forwardOffset;

            // Same order as Spawn: a pooled flare comes back parented to the parking root and a
            // recycled one to whatever weapon last fired it, so detach and restore the authored
            // scale FIRST (worldPositionStays would bake the previous host's scale into localScale
            // and compound per reuse), place in world space, parent, and only then apply the size.
            // A flare already under this host (recycled on the same gun) is only re-placed;
            // its size is assigned below either way.
            Transform placed = instance.transform;
            bool parented = host != null;
            if (placed.parent == host)
            {
                placed.SetPositionAndRotation(offsetOrigin, orientation);
            }
            else
            {
                placed.SetParent(null, worldPositionStays: false);
                placed.localScale = flare.BaseScale;
                placed.SetPositionAndRotation(offsetOrigin, orientation);
                if (parented)
                    placed.SetParent(host, worldPositionStays: true);
            }

            // ASSIGN, never multiply. worldPositionStays just divided localScale by the host's
            // lossy scale so the flare keeps its world size, and that compensation is right for the
            // RVFX flash in Spawn, whose systems use Hierarchy scaling (parent scale reaches the
            // particles, so the compensated localScale is what keeps the world size). This flare's
            // systems use Local scaling: Unity sizes the particles from the flare's OWN localScale
            // and ignores every parent, so the compensated value would draw it at
            // BaseScale * scale / hostLossyScale (tiny on a small FP prop). Assigning the authored
            // size times the configured scale makes the drawn size independent of the host's scale;
            // with no host the transform has no parent and the result is the same as before.
            placed.localScale = flare.BaseScale * effectiveScale;

            ApplyViewLayers(instance, flareState, firstPerson, host);
            ApplyFlareLight(flareState);

            // A parked or recycled flare is active; only a fresh clone of the inactive template is
            // not.
            if (!instance.activeSelf)
                instance.SetActive(true);
            ReplaySystems(flare.Systems);

            if (!recycled)
                Cache.Track(flare, InstanceLifetime);
            WeaponVfxHousekeeping.EnsureDriver();
        }

        /// <summary>
        /// Global budget on lit vanilla flares (#680 K): a flare's Lights module is switched on only
        /// when at least this long has passed since the last lit flare from any weapon or shooter.
        /// Each lit flare spawns ~1.7 real-time HDRP point lights (7 m range, volumetric) for up to
        /// 0.18 s; at the MX16A4's 12.5 shots/s that kept ~4 alive on average and up to ~15. A
        /// semi-auto cadence (0.7 s and slower) is never held back; full auto lights about every
        /// other shot. The flame sprite plays on every shot either way.
        /// </summary>
        private const float MinLitFlareIntervalSeconds = 0.15f;

        private static float _lastLitFlareTime = float.NegativeInfinity;

        /// <summary>
        /// Light the flare's own Lights module at vanilla's own intensity. The intensity is always
        /// set from the base captured at template build, never from the pooled module's current
        /// value, so repeated rents of one instance cannot compound; a flare inside the
        /// <see cref="MinLitFlareIntervalSeconds"/> budget switches the module off (the flame sprite
        /// stays), and the next lit rent switches it back on. The module is the one cached at clone
        /// time, not a <c>GetComponent</c> per shot.
        /// </summary>
        private static void ApplyFlareLight(FlashState flareState)
        {
            if (!flareState.FlareHasLight)
                return;

            ParticleSystem.LightsModule lights = flareState.FlareLights;
            float now = Time.time;
            if (now - _lastLitFlareTime < MinLitFlareIntervalSeconds)
            {
                lights.enabled = false;
                return;
            }

            _lastLitFlareTime = now;
            lights.enabled = true;
            lights.intensityMultiplier = WeaponVfxRuntimeAssets.VanillaFlareBaseLightIntensity;
        }

        /// <summary>Render wherever the FP prop renders, or put the authored layers back. See the
        /// layer note in <see cref="Spawn"/>. A flash re-fired on the same FP prop already carries
        /// that layer (#680 K), so the recursive walk is skipped unless the host, its layer or the
        /// instance's own layer moved.</summary>
        private static void ApplyViewLayers(GameObject instance, FlashState flashState, bool firstPerson, Transform host)
        {
            if (firstPerson && host != null)
            {
                int layer = host.gameObject.layer;
                if (flashState.LayersDirty
                    && flashState.AppliedLayer == layer
                    && flashState.AppliedLayerHost == host
                    && instance.layer == layer)
                    return;

                SetLayerRecursively(instance, layer);
                flashState.LayersDirty = true;
                flashState.AppliedLayer = layer;
                flashState.AppliedLayerHost = host;
            }
            else if (flashState.LayersDirty)
            {
                int cursor = 0;
                RestoreLayersRecursively(instance, flashState.AuthoredLayers, ref cursor);
                flashState.LayersDirty = false;
                flashState.AppliedLayerHost = null;
            }
        }

        /// <summary>
        /// Restart every cached system from its first frame. <see cref="VfxInstanceCache.Entry.Systems"/>
        /// is <c>GetComponentsInChildren(true)</c> on the clone — the root and every descendant
        /// system — so each is visited once, non-recursively, the impact bursts' pattern (#680 K);
        /// the recursive form restarted every descendant once per ancestor. Stop-and-clear rather
        /// than a bare Clear: a recycled flash is still playing, and Play on a playing system does
        /// not rewind it, so its time-zero bursts would never fire again. A banked system is
        /// already stopped.
        /// </summary>
        private static void ReplaySystems(ParticleSystem[] systems)
        {
            for (int i = 0; i < systems.Length; i++)
            {
                if (systems[i] == null)
                    continue;
                systems[i].Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                systems[i].Play(false);
            }
        }

        /// <summary>Effect-owned pooled state: the prefab's authored per-child layers (preorder,
        /// same walk as <see cref="SetLayerRecursively"/>) so a flash that rendered on the FP layer
        /// can be put back before it draws on a world model.</summary>
        private sealed class FlashState
        {
            public int[] AuthoredLayers;
            public bool LayersDirty;

            /// <summary>The FP layer last applied and the host it came from, while
            /// <see cref="LayersDirty"/> (#680 K).</summary>
            public int AppliedLayer;
            public Transform AppliedLayerHost;

            /// <summary>Vanilla flare only: its root system's Lights module, resolved once at clone
            /// time (#680 K), and whether that module has a light template to drive at all.</summary>
            public ParticleSystem.LightsModule FlareLights;
            public ParticleSystem FlareRoot;
            public float FlareSpeed;
            public bool FlareHasLight;
        }

        /// <summary>
        /// Reuse a retired hierarchy when one is banked. The expensive, invariant work — cloning the
        /// prefab, walking its particle hierarchy, capturing authored layers — happens only on a
        /// pool miss; per shot we only move, relayer, clear and replay the cached systems.
        /// </summary>
        private static VfxInstanceCache.Entry RentFlash(string prefabName, GameObject prefab)
        {
            if (Cache.TryRent(prefabName, out VfxInstanceCache.Entry flash))
                return flash;

            return CreateFlash(prefabName, prefab, parkingRoot: null);
        }

        /// <summary>Clone one flash hierarchy and capture what every later replay needs. The fire
        /// path passes no parent, so its clone stays byte-identical and <see cref="Spawn"/> places
        /// it and activates it if its template was inactive. The round-start prewarm passes the
        /// cache's <see cref="VfxInstanceCache.ParkingRoot"/> (#680 K): the clone is activated
        /// there, once, now, and the <see cref="VfxInstanceCache.Bank"/> that follows in the same
        /// call stops and clears whatever its play-on-awake systems started, so the first
        /// activation lands on a prewarm frame and nothing plays at the parking spot.</summary>
        private static VfxInstanceCache.Entry CreateFlash(string prefabName, GameObject prefab, Transform parkingRoot)
        {
            GameObject instance = parkingRoot != null
                ? Object.Instantiate(prefab, parkingRoot)
                : Object.Instantiate(prefab);
            if (parkingRoot != null && !instance.activeSelf)
                instance.SetActive(true);
            var layers = new List<int>();
            CaptureLayersRecursively(instance, layers);

            return new VfxInstanceCache.Entry
            {
                Instance = instance,
                Systems = instance.GetComponentsInChildren<ParticleSystem>(true),
                PoolKey = prefabName,
                BaseScale = instance.transform.localScale,
                State = new FlashState { AuthoredLayers = layers.ToArray() },
            };
        }

        /// <summary><see cref="RentFlash"/> for the vanilla flare overlay.</summary>
        private static VfxInstanceCache.Entry RentVanillaFlare(GameObject template)
        {
            if (Cache.TryRent(WeaponVfxRuntimeAssets.VanillaShotgunFlare, out VfxInstanceCache.Entry flare))
                return flare;

            return CreateVanillaFlare(template, parkingRoot: null);
        }

        /// <summary>
        /// <see cref="CreateFlash"/> for the vanilla flare overlay. The template is hidden
        /// (HideAndDontSave) and <c>Object.Instantiate</c> copies hideFlags, so every clone is reset
        /// to an ordinary scene object: DontSave would let a live flare outlive a scene load the way
        /// no other live flash does (parked ones outlive it under the DontDestroyOnLoad parking
        /// root, and <see cref="StopAll"/> ends them). The template is also inactive, so a
        /// fire-path clone is the one instance <see cref="Spawn"/>'s activation rule still
        /// activates. Its root system's Lights module is cached here for
        /// <see cref="ApplyFlareLight"/> (#680 K).
        /// </summary>
        private static VfxInstanceCache.Entry CreateVanillaFlare(GameObject template, Transform parkingRoot)
        {
            VfxInstanceCache.Entry flare = CreateFlash(WeaponVfxRuntimeAssets.VanillaShotgunFlare, template, parkingRoot);
            flare.Instance.hideFlags = HideFlags.None;

            ParticleSystem root = flare.Instance.GetComponent<ParticleSystem>();
            if (root != null)
            {
                var state = (FlashState)flare.State;
                state.FlareRoot = root;
                state.FlareSpeed = root.main.startSpeedMultiplier;
                state.FlareLights = root.lights;
                state.FlareHasLight = state.FlareLights.light != null;
            }

            return flare;
        }

        /// <summary>Round-start banked copies (#680 K) of a flash prefab no full-auto weapon fires.</summary>
        private const int PrewarmPerOtherFlashPrefab = 2;

        /// <summary>Round-start banked vanilla flares (#680 K). A flare is dead within ~0.2 s, so
        /// even 750 RPM keeps about three alive.</summary>
        private const int PrewarmVanillaFlares = 3;

        /// <summary>The flash cache's <see cref="VfxInstanceCache.Epoch"/>: moves on every
        /// <see cref="StopAll"/>, which ends a prewarm that is still spreading over frames.</summary>
        internal static int PrewarmEpoch => Cache.Epoch;

        /// <summary>
        /// Clone and park ONE more instance toward the round-start working set (#385, #680 K), or
        /// return false when the set is complete or the pool is full. The set is what a sustained
        /// burst would otherwise clone on rendered frames: <see cref="MaxLiveFlashesPerPrefab"/> of
        /// each flash prefab a full-auto weapon fires (the MX16A4's flash02), so the cap is reached
        /// from the pool and then recycles in place; <see cref="PrewarmPerOtherFlashPrefab"/> of
        /// every other flash prefab; and <see cref="PrewarmVanillaFlares"/> flares when the template
        /// resolved. 8 + 2 + 2 + 3 = 15 sits under the pooled cap of 24, which
        /// <see cref="VfxInstanceCache.PoolHasRoom"/> enforces regardless. Each clone is made under
        /// the cache's active parking root, so it pays its one activation here, on a prewarm frame,
        /// and is banked in the same call, which parks it with its systems stopped and cleared: it
        /// never plays or draws, and the first shots rent it active. Already-banked instances
        /// count, so a second run in one round only tops up. <see cref="WeaponVfxPrewarm"/> paces
        /// the calls over frames.
        /// </summary>
        internal static bool PrewarmNext()
        {
            if (!Cache.PoolHasRoom)
                return false;

            for (int i = 0; i < PrewarmPrefabNames.Length; i++)
            {
                string prefabName = PrewarmPrefabNames[i];
                if (Cache.PooledCount(prefabName) >= PrewarmTargetFor(prefabName))
                    continue;

                GameObject prefab = WeaponVfxRuntimeAssets.LoadPrefab(prefabName);
                if (prefab == null)
                    continue;

                Cache.Bank(CreateFlash(prefabName, prefab, Cache.ParkingRoot));
                return true;
            }

            if (Cache.PooledCount(WeaponVfxRuntimeAssets.VanillaShotgunFlare) < PrewarmVanillaFlares)
            {
                GameObject flareTemplate = WeaponVfxRuntimeAssets.LoadVanillaFlareTemplate();
                if (flareTemplate != null)
                {
                    Cache.Bank(CreateVanillaFlare(flareTemplate, Cache.ParkingRoot));
                    return true;
                }
            }

            return false;
        }

        /// <summary>The working-set size for one flash prefab: the per-prefab live cap when any
        /// registered full-auto weapon fires it, otherwise <see cref="PrewarmPerOtherFlashPrefab"/>.
        /// Round start only.</summary>
        private static int PrewarmTargetFor(string prefabName)
        {
            foreach (WeaponConfig config in WeaponCatalog.AllRegistered())
            {
                if (config == null || config.FireMode != WeaponFireMode.FullAutoHitscan)
                    continue;

                string fired = string.IsNullOrWhiteSpace(config.MuzzleFlashPrefabName)
                    ? WeaponVfxRuntimeAssets.MuzzleFlash01
                    : config.MuzzleFlashPrefabName;
                if (fired == prefabName)
                    return MaxLiveFlashesPerPrefab;
            }

            return PrewarmPerOtherFlashPrefab;
        }

        private static readonly string[] PrewarmPrefabNames =
        {
            WeaponVfxRuntimeAssets.MuzzleFlash01,
            WeaponVfxRuntimeAssets.MuzzleFlash02,
            WeaponVfxRuntimeAssets.MuzzleFlash03,
        };

        private static void CaptureLayersRecursively(GameObject root, List<int> layers)
        {
            if (root == null)
                return;

            layers.Add(root.layer);
            for (int i = 0; i < root.transform.childCount; i++)
                CaptureLayersRecursively(root.transform.GetChild(i).gameObject, layers);
        }

        private static void RestoreLayersRecursively(GameObject root, int[] layers, ref int cursor)
        {
            if (root == null || layers == null || cursor >= layers.Length)
                return;

            root.layer = layers[cursor++];
            for (int i = 0; i < root.transform.childCount; i++)
                RestoreLayersRecursively(root.transform.GetChild(i).gameObject, layers, ref cursor);
        }

        private static void SetLayerRecursively(GameObject root, int layer)
        {
            if (root == null)
                return;

            root.layer = layer;
            for (int i = 0; i < root.transform.childCount; i++)
                SetLayerRecursively(root.transform.GetChild(i).gameObject, layer);
        }

        /// <summary>
        /// Per-frame entry point for <see cref="WeaponVfxHousekeeping"/>. Retirement used to run
        /// only inside <see cref="Play"/>, which left the final volley's instances alive until the
        /// NEXT shot — the GpuVfx probe recorded 41 dead flashes idling minutes after ceasefire
        /// (2026-07-31).
        ///
        /// Why the cache retires on death and not only on the backstop, in this effect's own
        /// numbers: a flash is 10-15 particle systems and mostly reports dead well before the 1.5 s
        /// backstop (flash 01 is empty by ~0.5 s), yet each one still costs a main-thread update per
        /// frame — under the MX16A4's 12.5 shots/s that idle tail was roughly half the live-flash
        /// simulation load, the second act of the 2026-07-30 FPS incident.
        /// </summary>
        internal static void RetireExpiredExternal()
        {
            if (Cache.LiveCount > 0)
                Cache.RetireExpired();
        }

        /// <summary>
        /// Kill every live flash immediately. Called on drop, swap, death, disconnect and round end —
        /// the full teardown list the VFX rules require, with <c>FlamethrowerStreamDriver</c> as the
        /// reference for what that list is.
        /// </summary>
        internal static void StopAll()
        {
            Cache.StopAll();
        }
    }
}
