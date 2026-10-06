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
    /// hierarchies are pooled per prefab (see the Cache field for the measurement that forced it).
    /// </summary>
    internal static class WeaponMuzzleFlash
    {
        /// <summary>Hard ceiling on simultaneous live flashes across every weapon and every player.
        /// A flash lasts a fraction of a second, so this is only ever reached under sustained
        /// automatic fire from several shooters at once — which is exactly when it must not grow
        /// without bound.</summary>
        private const int MaxLiveInstances = 24;

        /// <summary>Seconds before an instance is retired. Longer than the particle systems actually
        /// run, so the visual ends naturally and this is only a backstop against a system that never
        /// reports itself finished.</summary>
        private const float InstanceLifetime = 1.5f;

        /// <summary>Pooled since 2026-08-06: the ExtremeStep profiler measured the per-shot
        /// <c>Object.Instantiate</c> of a 10-15 system flash hierarchy hitching every full-auto
        /// frame (Y4NGZWeaponBase.Update, 35-115 ms spikes) — the same Instantiate-storm mechanism
        /// the 2026-08-02 X18 comparison proved for impacts. The pool mirrors
        /// <see cref="WeaponImpactEffects"/>: clone/walk/capture once, then move-and-replay per shot.</summary>
        private static readonly VfxInstanceCache Cache =
            new VfxInstanceCache(MaxLiveInstances, MaxLiveInstances);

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
        internal static void Play(
            GameObject weaponInstance,
            WeaponLandmarks landmarks,
            string prefabName,
            Vector3 shotDirection = default,
            float scale = 1f,
            IY4NGZFpWeapon fpWeapon = null,
            PlayerControllerB fpHeldBy = null)
        {
            if (weaponInstance == null || landmarks == null)
            {
                if (WeaponVfxDiagnostics.Once("play.nullargs"))
                    WeaponVfxDiagnostics.Emit(
                        $"Play aborted: weaponInstance={(weaponInstance != null ? weaponInstance.name : "<null>")} " +
                        $"landmarks={(landmarks != null ? landmarks.ConfigId : "<null>")}.");
                return;
            }

            Cache.RetireExpired();

            // WHICH MODEL IS ON SCREEN. A held weapon exists twice: the networked world-model item at
            // the third-person held-item transform, and — for the local player with first-person
            // animation running — the FP prop under hand.R. They are metres apart. Resolving the
            // muzzle off the world model put the burst down and to the left of the viewmodel fist
            // (REJECTED IN GAME 2026-07-27); the flash went exactly where it was told.
            //
            // That routing now lives in WeaponVisualBore, which is the single answer to "where is
            // the gun on this viewer's screen" for every cosmetic consumer. Moved there 2026-08-01
            // unchanged — this path has an in-game verdict and the extraction is a no-op for it; the
            // failure cases below are the same two branches, reported in the same words.
            if (!WeaponVisualBore.TryResolve(
                    weaponInstance, landmarks, fpWeapon, fpHeldBy,
                    out Vector3 origin, out Vector3 direction, out Transform host,
                    out bool firstPerson, out WeaponVisualBoreFailure failure))
            {
                if (failure == WeaponVisualBoreFailure.NonAuthoritativeHost)
                {
                    if (!_hostWarningLogged)
                    {
                        _hostWarningLogged = true;
                        Plugin.Log?.LogWarning(
                            $"[Y4NGZWeaponVfx] Muzzle flash suppressed: '{weaponInstance.name}' has no child " +
                            $"named '{landmarks.VisualRootName}', so the muzzle landmark would resolve to the " +
                            "wrong place. Logged once.");
                    }
                }
                else if (WeaponVfxDiagnostics.Once("play.nobore"))
                {
                    WeaponVfxDiagnostics.Emit($"Play aborted: TryGetBore failed on '{weaponInstance.name}'.");
                }

                return;
            }

            Spawn(prefabName, origin, direction, shotDirection, host, firstPerson, scale);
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
            {
                if (WeaponVfxDiagnostics.Once("playhosted.nullargs"))
                    WeaponVfxDiagnostics.Emit(
                        $"PlayHosted aborted: modelRoot={(modelRoot != null ? modelRoot.name : "<null>")} " +
                        $"landmarks={(landmarks != null ? landmarks.ConfigId : "<null>")}.");
                return;
            }

            Cache.RetireExpired();

            Transform host = modelRoot.transform;
            Vector3 origin = host.TransformPoint(landmarks.MuzzlePosition);
            Vector3 bore = landmarks.MuzzleForward.sqrMagnitude > 1e-6f
                ? host.TransformDirection(landmarks.MuzzleForward).normalized
                : host.forward;

            Spawn(prefabName, origin, bore, shotDirection, host, firstPerson: false, scale: scale);
        }

        /// <summary>
        /// Everything from "the origin is decided" onwards, shared by the held-weapon and hosted
        /// paths. Extracted unchanged from <see cref="Play"/> — this path has an in-game verdict and
        /// the extraction is deliberately a no-op for it.
        /// </summary>
        private static void Spawn(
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
            {
                if (WeaponVfxDiagnostics.Once("play.noprefab"))
                    WeaponVfxDiagnostics.Emit($"Play aborted: prefab '{prefabName}' did not resolve.");
                return;
            }

            Cache.EnforceCapacityForNewInstance();

            // Orient by the shot, not the bore. See the shotDirection parameter note.
            Vector3 facing = shotDirection.sqrMagnitude > 1e-6f ? shotDirection.normalized : direction;

            // Per-shot variation. LookRotation alone spawns every flash with an identical roll and
            // size, and at 750 RPM those overlapping identical petals strobe into what reads as one
            // static image (Lawson, live, 2026-07-30: "just one static image rather than something
            // that is reactive towards the actual firing"). A random roll about the bore plus a
            // small size jitter makes each shot's flash its own event — the same trick the RVFX
            // demo scenes get from their (stripped) helper scripts' start-rotation randomisation.
            Quaternion orientation = Quaternion.LookRotation(facing)
                * Quaternion.Euler(0f, 0f, Random.Range(0f, 360f));
            float shotJitter = Random.Range(0.85f, 1.15f);
            VfxInstanceCache.Entry flash = RentFlash(prefabName, prefab);
            GameObject instance = flash.Instance;

            // A pooled hierarchy comes back parented to whatever weapon last fired it. Detach and
            // restore the authored scale FIRST, so the placement math below runs against the same
            // starting state a fresh Instantiate had — worldPositionStays would otherwise bake the
            // previous host's scale into localScale and compound per reuse.
            instance.transform.SetParent(null, worldPositionStays: false);
            instance.transform.localScale = flash.BaseScale;
            instance.transform.SetPositionAndRotation(origin, orientation);

            // Parent to the host so the flash rides the weapon for its brief life. A flash is a few
            // frames at the muzzle, unlike barrel smoke, which wants world-space simulation so it
            // trails behind instead of rigidly following. In first person the host is the FP prop, so
            // the burst tracks the viewmodel through recoil and the reload rather than the item.
            if (host != null)
                instance.transform.SetParent(host, worldPositionStays: true);

            // Render wherever the FP prop renders. The prefab carries the layer it was authored on,
            // which suits the world model — that path is proven in game and is deliberately left
            // byte-identical here — but an FP prop drawn by a different camera would show the gun and
            // cull the flash. Adopting the host's layer says "this effect is part of that model"
            // without hardcoding a layer number, and only where the layer might differ. A pooled
            // instance may still carry a previous FP layer, so the world path restores the authored
            // layers instead of assuming the prefab's are still in place.
            FlashState flashState = (FlashState)flash.State;
            if (firstPerson && host != null)
            {
                SetLayerRecursively(instance, host.gameObject.layer);
                flashState.LayersDirty = true;
            }
            else if (flashState.LayersDirty)
            {
                int cursor = 0;
                RestoreLayersRecursively(instance, flashState.AuthoredLayers, ref cursor);
                flashState.LayersDirty = false;
            }

            // After reparenting, so it is not undone by worldPositionStays recomputing localScale.
            // The particle systems use Hierarchy scaling mode, so this scales the effect itself.
            // shotJitter rides on top of the configured scale so the dial still means what it says.
            float effectiveScale = (scale > 0f ? scale : 1f) * shotJitter;
            if (!Mathf.Approximately(effectiveScale, 1f))
                instance.transform.localScale *= effectiveScale;

            instance.SetActive(true);
            ParticleSystem[] systems = flash.Systems;
            for (int i = 0; i < systems.Length; i++)
            {
                if (systems[i] == null)
                    continue;
                systems[i].Clear(true);
                systems[i].Play(true);
            }

            // The single most valuable line in the whole run: it says the effect existed, where it
            // was, and what it was made of. Composed once, only when diagnostics are on.
            if (WeaponVfxDiagnostics.Once("play.instance"))
            {
                WeaponVfxDiagnostics.Emit(
                    $"Muzzle flash fired. prefab='{prefabName}' " +
                    $"source={WeaponVfxRuntimeAssets.SourceFor(prefabName) ?? "<unknown>"} " +
                    $"model={(firstPerson ? "fp-prop" : "world")} origin={origin.ToString("F3")} " +
                    $"boreDir={direction.ToString("F3")} facing={facing.ToString("F3")} scale={scale:F2} " +
                    $"host='{(host != null ? host.name : "<none>")}'" +
                    WeaponVfxDiagnostics.DescribeBoreAlignment(host, direction) + " " +
                    WeaponVfxDiagnostics.DescribeInstance(instance, origin));
                WeaponVfxDiagnostics.SampleAliveOverTime(instance, "play.instance");
            }

            if (WeaponVfxDiagnostics.Once("play.renderstate"))
                WeaponVfxDiagnostics.Emit(WeaponVfxDiagnostics.DescribeCameraRenderState());

            Cache.Track(flash, InstanceLifetime);
            WeaponVfxHousekeeping.EnsureDriver();
        }

        /// <summary>Effect-owned pooled state: the prefab's authored per-child layers (preorder,
        /// same walk as <see cref="SetLayerRecursively"/>) so a flash that rendered on the FP layer
        /// can be put back before it draws on a world model.</summary>
        private sealed class FlashState
        {
            public int[] AuthoredLayers;
            public bool LayersDirty;
        }

        /// <summary>
        /// Reuse a retired hierarchy when one is banked. The expensive, invariant work — cloning the
        /// prefab, walking its particle hierarchy, capturing authored layers — happens only on a
        /// pool miss; per shot we only move, relayer, clear and replay the cached systems.
        /// </summary>
        private static VfxInstanceCache.Entry RentFlash(
            string prefabName,
            GameObject prefab,
            Transform stagingParent = null)
        {
            if (Cache.TryRent(prefabName, out VfxInstanceCache.Entry flash))
                return flash;

            // The fire path never passes a parent, so its clone stays byte-identical; only the
            // round-start prewarm stages the clone under an inactive root (#385).
            GameObject instance = stagingParent != null
                ? Object.Instantiate(prefab, stagingParent)
                : Object.Instantiate(prefab);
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

        /// <summary>
        /// Bank one inactive instance of every flash prefab before the first shot (#385), so the
        /// first <c>Play</c> of a round rents from the pool instead of paying the clone and
        /// hierarchy walk on a rendered frame. Clones are created under an inactive
        /// <paramref name="stagingParent"/> and deactivated before the cache banks them, so nothing
        /// ever plays or draws. Idempotent: an already-banked prefab is rented and re-banked.
        /// Returns how many prefabs were cycled through the pool.
        /// </summary>
        internal static int Prewarm(Transform stagingParent)
        {
            int warmed = 0;
            for (int i = 0; i < PrewarmPrefabNames.Length; i++)
            {
                string prefabName = PrewarmPrefabNames[i];
                GameObject prefab = WeaponVfxRuntimeAssets.LoadPrefab(prefabName);
                if (prefab == null)
                    continue;

                VfxInstanceCache.Entry flash = RentFlash(prefabName, prefab, stagingParent);
                flash.Instance.SetActive(false);
                Cache.Track(flash, 0f);
                warmed++;
            }

            // A zero lifetime expires immediately, and Release unparents and banks the instance.
            Cache.RetireExpired();
            return warmed;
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

        /// <summary>
        /// Diagnostic isolation test: spawn the flash unparented, a fixed distance straight in front
        /// of the camera, and report it.
        ///
        /// This separates two questions the in-weapon path cannot: <b>does the effect render at
        /// all</b>, and <b>is it placed where you can see it</b>. These are RVFX effects authored for
        /// a rifle and mounted on a pistol with no scaling pass, so "renders correctly, 13 cm from
        /// the camera, at rifle scale" is a live possibility that looks exactly like "renders
        /// nothing". Ignores the live cap and the landmark contract on purpose — it is testing the
        /// asset, not the mounting.
        /// </summary>
        internal static void PlayIsolatedInFrontOfCamera(string prefabName, float distance = 1.5f)
        {
            Camera camera = WeaponVfxDiagnostics.ResolveViewCamera();
            if (camera == null)
            {
                Plugin.Log?.LogWarning("[Y4NGZWeaponVfx] Isolation test skipped: no camera resolved.");
                return;
            }

            GameObject prefab = WeaponVfxRuntimeAssets.LoadPrefab(prefabName);
            if (prefab == null)
            {
                Plugin.Log?.LogWarning(
                    $"[Y4NGZWeaponVfx] Isolation test skipped: prefab '{prefabName}' did not resolve.");
                return;
            }

            Vector3 origin = camera.transform.position + camera.transform.forward * distance;
            GameObject instance = Object.Instantiate(prefab, origin, camera.transform.rotation);
            instance.SetActive(true);
            PlayAllSystems(instance);

            // Unconditional: this only runs from a deliberate key press, so it always reports. At
            // Message level for the same reason WeaponVfxDiagnostics.Emit is — Info reaches no file
            // on the profile this is actually run on.
            Plugin.Log?.LogMessage(
                $"[Y4NGZWeaponVfx] ISOLATION TEST prefab='{prefabName}' " +
                $"source={WeaponVfxRuntimeAssets.SourceFor(prefabName) ?? "<unknown>"} " +
                $"distance={distance:F2}m unparented " +
                WeaponVfxDiagnostics.DescribeInstance(instance, origin));
            Plugin.Log?.LogMessage($"[Y4NGZWeaponVfx] {WeaponVfxDiagnostics.DescribeCameraRenderState()}");
            WeaponVfxDiagnostics.SampleAliveOverTime(instance, "isolation:" + prefabName);

            // Systems deliberately not tracked: this is backstop-only retirement, so the instance
            // holds for the full 6 s — longer than a real flash — whether or not it is still
            // emitting, because the point is to have time to actually look at it.
            Cache.Track(instance, null, 6f);
        }

        private static void SetLayerRecursively(GameObject root, int layer)
        {
            if (root == null)
                return;

            root.layer = layer;
            for (int i = 0; i < root.transform.childCount; i++)
                SetLayerRecursively(root.transform.GetChild(i).gameObject, layer);
        }

        private static ParticleSystem[] PlayAllSystems(GameObject instance)
        {
            ParticleSystem[] systems = instance.GetComponentsInChildren<ParticleSystem>(true);
            for (int i = 0; i < systems.Length; i++)
            {
                if (systems[i] == null)
                    continue;
                systems[i].Clear(true);
                systems[i].Play(true);
            }
            return systems;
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
