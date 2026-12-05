using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Pooled, fading mesh-quad bullet holes for issue #85.
    ///
    /// This consumes the same <see cref="WeaponHit"/> that already drives impact bursts and audio;
    /// it never traces the shot again. Each mark is parented to the collider it struck (a hit
    /// with no collider is placed unparented); a mark whose parent is destroyed, detached or
    /// deactivated is released early (#680). It uses a <see cref="MaterialPropertyBlock"/> for
    /// per-instance fade (no material clones), and lives in an Upgrades-owned FIFO cache so
    /// bullet holes never evict Y4NGZCompany's blood decals.
    ///
    /// The same cache, cap, lifetime, fade and scale also carry the melee marks of
    /// <see cref="WeaponMeleeMarkDecals"/> (#722): both paths place through <c>PlaceDecal</c>, and
    /// each decal carries a class so a mark never replaces a bullet hole in place, or the reverse.
    /// </summary>
    internal static class WeaponBulletHoleDecals
    {
        // 45 s x 96 was the #85 approval range, and the MX16A4 broke it: at 12.5 hits/s a single
        // shooter saturates 96 overlapping alpha-blended quads in under ten seconds of point-blank
        // fire (#180). 15 s x 32 keeps a burst of fire readable while bounding the overdraw the
        // Kar98K's 200 RPM never came near.
        internal const float DefaultLifetimeSeconds = 15f;
        // 2 s, not 10: a decal mid-fade carries a MaterialPropertyBlock, and a renderer with an
        // MPB colour override is SRP-Batcher-incompatible under HDRP — with a 10 s fade on a 15 s
        // life, two thirds of every decal's life was an un-batchable alpha-blended draw call, up
        // to 32 of them overlapping under point-blank MX16A4 fire (#180). While fully opaque the
        // block is cleared entirely (see DecalState.SetOpacity) so steady-state decals batch.
        internal const float DefaultFadeSeconds = 2f;
        internal const int DefaultMaxLive = 32;
        internal const float DefaultScale = 1f;

        private const float MinimumLifetimeSeconds = 5f;
        private const float MaximumLifetimeSeconds = 120f;
        private const int MinimumMaxLive = 8;
        private const int MaximumMaxLive = 256;
        private const float OverlapRadiusMeters = 0.08f;
        private const float SameSurfaceNormalDot = 0.94f;

        // The tint of the lit transparent Shader Graph Y4NGZ/WeaponVFX/ParticleLit that the decal
        // materials ship on (#680); its alpha is the opacity the fade scales.
        private static readonly int BaseColorProperty = Shader.PropertyToID("_BaseColor");
        private static readonly System.Action<VfxInstanceCache.Entry, float> FadeVisitor = UpdateFade;

        private static readonly string[] DefaultFamily =
        {
            WeaponVfxRuntimeAssets.BulletHoleDefault01,
            WeaponVfxRuntimeAssets.BulletHoleDefault02,
            WeaponVfxRuntimeAssets.BulletHoleDefault03,
            WeaponVfxRuntimeAssets.BulletHoleDefault04,
            WeaponVfxRuntimeAssets.BulletHoleDefault05,
        };

        private static readonly string[] MetalFamily =
        {
            WeaponVfxRuntimeAssets.BulletHoleMetal01,
            WeaponVfxRuntimeAssets.BulletHoleMetal02,
            WeaponVfxRuntimeAssets.BulletHoleMetal03,
            WeaponVfxRuntimeAssets.BulletHoleMetal04,
        };

        private static readonly string[] WoodFamily =
        {
            WeaponVfxRuntimeAssets.BulletHoleWood01,
            WeaponVfxRuntimeAssets.BulletHoleWood02,
            WeaponVfxRuntimeAssets.BulletHoleWood03,
            WeaponVfxRuntimeAssets.BulletHoleWood04,
            WeaponVfxRuntimeAssets.BulletHoleWood05,
        };

        private static VfxInstanceCache _cache;
        private static bool _enabled = true;
        private static bool _marksEnabled = MeleeMarkRules.DefaultMarksEnabled;
        private static float _lifetimeSeconds = DefaultLifetimeSeconds;
        private static float _fadeSeconds = DefaultFadeSeconds;
        private static float _scale = DefaultScale;
        private static int _maxLive = DefaultMaxLive;

        /// <summary>Whether melee marks (#722) are drawn on this peer. Bullet holes do not read it.</summary>
        internal static bool MarksEnabled => _marksEnabled;

        /// <param name="enabled">Draws bullet holes.</param>
        /// <param name="marksEnabled">Draws melee marks (#722). The cache is shared and exists while
        /// either is on; the lifetime, fade, cap and scale are shared too.</param>
        internal static void Configure(
            bool enabled,
            bool marksEnabled,
            float lifetimeSeconds,
            float fadeSeconds,
            int maxLive,
            float scale)
        {
            int clampedMaxLive = Mathf.Clamp(maxLive, MinimumMaxLive, MaximumMaxLive);
            bool rebuildCache = _cache == null || clampedMaxLive != _maxLive;

            _enabled = enabled;
            _marksEnabled = marksEnabled;
            _lifetimeSeconds = Mathf.Clamp(
                lifetimeSeconds,
                MinimumLifetimeSeconds,
                MaximumLifetimeSeconds);
            _fadeSeconds = Mathf.Clamp(fadeSeconds, 0f, _lifetimeSeconds);
            _scale = Mathf.Clamp(scale, 0.1f, 5f);
            _maxLive = clampedMaxLive;

            if (rebuildCache)
            {
                _cache?.StopAll();
                _cache = new VfxInstanceCache(_maxLive, _maxLive);
            }
            else if (!_enabled && !_marksEnabled)
            {
                _cache.StopAll();
            }
        }

        /// <summary>Place one mark for a world hit already accepted by the shared impact guard. A
        /// hit with a collider is parented to it, so the mark rides moving geometry; a hit without
        /// one is placed unparented.</summary>
        internal static void PlayWorldHit(WeaponHit hit, WeaponWorldImpactFamily family)
        {
            if (!_enabled)
                return;

            EnsureCache();
            _cache.RetireExpired();

            Vector3 normal = NormalOrUp(hit.Normal);
            Quaternion orientation = RandomRollOrientation(normal);

            PlaceDecal(
                hit.Collider,
                hit.Point,
                normal,
                orientation,
                (int)WeaponWorldContactKind.Shot,
                PrefabsFor(family));
        }

        /// <summary>
        /// Place one melee mark through the same cache, cap, lifetime, fade, scale jitter
        /// and stacking offsets as a bullet hole. <paramref name="anchor"/> is the static world
        /// collider the caller resolved (<see cref="WeaponMeleeMarkDecals.TryResolveAnchor"/>);
        /// <paramref name="normal"/> is unit; <paramref name="orientation"/> has +Z along the
        /// normal. <paramref name="prefabNames"/> are the loadable prefabs of this shape and family.
        /// </summary>
        internal static void PlaceMark(
            Collider anchor,
            Vector3 point,
            Vector3 normal,
            Quaternion orientation,
            WeaponWorldContactKind kind,
            string[] prefabNames)
        {
            if (!_marksEnabled)
                return;

            EnsureCache();
            _cache.RetireExpired();

            PlaceDecal(anchor, point, normal, orientation, (int)kind, prefabNames);
        }

        /// <summary>The unit normal of a hit, or world up for a zero one.</summary>
        internal static Vector3 NormalOrUp(Vector3 normal)
        {
            return normal.sqrMagnitude > 1e-6f ? normal.normalized : Vector3.up;
        }

        /// <summary>+Z along <paramref name="normal"/> with a full random roll about it: how a bullet
        /// hole is turned, and how a mark is turned when it has no strike direction.</summary>
        internal static Quaternion RandomRollOrientation(Vector3 normal)
        {
            Vector3 upReference = Mathf.Abs(Vector3.Dot(normal, Vector3.up)) > 0.95f
                ? Vector3.forward
                : Vector3.up;
            return Quaternion.AngleAxis(Random.Range(0f, 360f), normal)
                * Quaternion.LookRotation(normal, upReference);
        }

        /// <summary>
        /// The placement core both decal paths share: stack slot, overlap replace-in-place, capacity,
        /// rent or clone, parent, opacity and tracking. A decal of one class (<paramref name="decalClass"/>
        /// is the <see cref="WeaponWorldContactKind"/> value: 0 a bullet hole, 2-4 a chop, slash or
        /// blunt mark) only ever replaces a decal of the same class in place, so a mark never takes
        /// over a bullet hole's quad or a different shape's, and quads of different classes on the
        /// same spot still take distinct stack slots.
        /// </summary>
        private static void PlaceDecal(
            Collider collider,
            Vector3 point,
            Vector3 normal,
            Quaternion orientation,
            int decalClass,
            string[] prefabs)
        {
            int stackSlot = FindStackSlot(
                collider, point, normal, decalClass, out VfxInstanceCache.Entry overlapped);

            // Sustained automatic fire into one spot must not stack quads without bound: every
            // overlapping alpha-blended quad is drawn every frame. When the new hole lands on
            // an existing one, REPLACE the oldest co-located mark in place — reposition it and restart
            // its clock — so a hosed-down wall spot costs a bounded handful of quads, not the cap.
            if (overlapped != null)
            {
                ReplaceInPlace(overlapped, collider, point, normal, orientation);
                return;
            }

            _cache.EnforceCapacityForNewInstance();

            string prefabName = prefabs[Random.Range(0, prefabs.Length)];
            GameObject prefab = WeaponVfxRuntimeAssets.LoadPrefab(prefabName);
            if (prefab == null)
                return;

            float normalOffset = BulletHoleDecalModel.OffsetForStackSlot(stackSlot);
            Vector3 origin = point + normal * normalOffset;

            VfxInstanceCache.Entry decal = RentDecal(prefabName, prefab);
            if (decal == null)
                return;

            GameObject instance = decal.Instance;
            instance.transform.SetParent(null, true);
            instance.transform.SetPositionAndRotation(origin, orientation);
            instance.transform.localScale = decal.BaseScale * (_scale * Random.Range(0.9f, 1.1f));
            if (collider != null)
                instance.transform.SetParent(collider.transform, true);
            instance.SetActive(true);

            DecalState state = (DecalState)decal.State;
            state.Collider = collider;
            state.Normal = normal;
            state.StackSlot = stackSlot;
            state.Class = decalClass;
            state.SetOpacity(1f, force: true);

            _cache.Track(decal, _lifetimeSeconds);
            WeaponVfxHousekeeping.EnsureDriver();
        }

        /// <summary>
        /// Reuse a live decal already sitting on this contact spot: reposition it under the new hit
        /// and restart its lifetime, instead of drawing yet another quad on top of it. The mark keeps
        /// its prefab, its stack slot and its class — visually it reads as the newest hole on that
        /// spot, which is exactly what a fresh spawn there would have read as.
        /// </summary>
        private static void ReplaceInPlace(
            VfxInstanceCache.Entry decal, Collider collider, Vector3 point, Vector3 normal, Quaternion orientation)
        {
            DecalState state = (DecalState)decal.State;
            Vector3 origin = point
                + normal * BulletHoleDecalModel.OffsetForStackSlot(state.StackSlot);

            GameObject instance = decal.Instance;
            instance.transform.SetParent(null, true);
            instance.transform.SetPositionAndRotation(origin, orientation);
            instance.transform.localScale = decal.BaseScale * (_scale * Random.Range(0.9f, 1.1f));
            if (collider != null)
                instance.transform.SetParent(collider.transform, true);

            state.Collider = collider;
            state.Normal = normal;
            state.SetOpacity(1f, force: true);

            _cache.Refresh(decal, _lifetimeSeconds);
        }

        internal static string[] PrefabsFor(WeaponWorldImpactFamily family)
        {
            switch (family)
            {
                case WeaponWorldImpactFamily.Metal:
                    return MetalFamily;
                case WeaponWorldImpactFamily.Wood:
                    return WoodFamily;
                default:
                    return DefaultFamily;
            }
        }

        /// <summary>
        /// Bank one inactive quad of every bullet-hole prefab before the first shot (#385), so the
        /// first hit of a round rents from the pool instead of cloning on a rendered frame. Clones
        /// are created under an inactive <paramref name="stagingParent"/> and deactivated before
        /// the cache banks them. Skipped entirely while both bullet holes and melee marks are
        /// disabled; the melee-mark prefabs are banked only when they exist in the bundle (#722).
        /// Idempotent: an already-banked prefab is rented and re-banked. Returns how many prefabs
        /// were cycled through the pool.
        /// </summary>
        internal static int Prewarm(Transform stagingParent)
        {
            if (!_enabled && !_marksEnabled)
                return 0;

            EnsureCache();
            int warmed = 0;
            warmed += PrewarmFamily(DefaultFamily, stagingParent);
            warmed += PrewarmFamily(MetalFamily, stagingParent);
            warmed += PrewarmFamily(WoodFamily, stagingParent);
            if (_marksEnabled)
                warmed += WeaponMeleeMarkDecals.PrewarmExisting(stagingParent);

            // A zero lifetime expires immediately, and Release unparents and banks the instance.
            _cache.RetireExpired();
            return warmed;
        }

        internal static int PrewarmFamily(string[] family, Transform stagingParent)
        {
            int warmed = 0;
            for (int i = 0; i < family.Length; i++)
            {
                string prefabName = family[i];
                GameObject prefab = WeaponVfxRuntimeAssets.LoadPrefab(prefabName);
                if (prefab == null)
                    continue;

                VfxInstanceCache.Entry decal = RentDecal(prefabName, prefab, stagingParent);
                if (decal == null)
                    continue;

                decal.Instance.SetActive(false);
                _cache.Track(decal, 0f);
                warmed++;
            }

            return warmed;
        }

        private static VfxInstanceCache.Entry RentDecal(
            string prefabName,
            GameObject prefab,
            Transform stagingParent = null)
        {
            if (_cache.TryRent(prefabName, out VfxInstanceCache.Entry decal))
                return decal;

            // The fire path never passes a parent, so its clone stays byte-identical; only the
            // round-start prewarm stages the clone under an inactive root.
            GameObject instance = stagingParent != null
                ? Object.Instantiate(prefab, stagingParent)
                : Object.Instantiate(prefab);
            MeshRenderer[] renderers = instance.GetComponentsInChildren<MeshRenderer>(true);
            if (renderers.Length == 0)
            {
                Object.Destroy(instance);
                return null;
            }

            return new VfxInstanceCache.Entry
            {
                Instance = instance,
                Systems = null,
                PoolKey = prefabName,
                BaseScale = instance.transform.localScale,
                State = new DecalState(renderers),
            };
        }

        /// <summary>
        /// Scan live decals for marks already on this contact spot. <paramref name="overlapped"/>
        /// comes back as the OLDEST co-located decal OF THE SAME CLASS when one exists — the live
        /// list is oldest-first, so the first match is the oldest — which is the one
        /// <see cref="ReplaceInPlace"/> recycles instead of stacking another quad on the spot (#180).
        /// A co-located decal of another class (a bullet hole under a mark, a chop under a slash)
        /// is never recycled, but it still counts toward the stack slot, so the two quads sit at
        /// different heights off the surface and do not z-fight. The stack-slot return is only
        /// consumed when no overlap was found and a genuinely new decal spawns.
        /// </summary>
        private static int FindStackSlot(
            Collider collider, Vector3 point, Vector3 normal, int decalClass,
            out VfxInstanceCache.Entry overlapped)
        {
            overlapped = null;
            int nextSlot = 0;
            float radiusSquared = OverlapRadiusMeters * OverlapRadiusMeters;
            for (int i = 0; i < _cache.LiveCount; i++)
            {
                VfxInstanceCache.Entry entry = _cache.LiveEntryAt(i);
                if (entry == null || entry.Instance == null || !(entry.State is DecalState state))
                    continue;
                // A mark from a hit with no collider only ever matches another one without a
                // collider; a collider hit keeps the plain comparison it always had.
                bool otherSurface = collider != null
                    ? state.Collider != collider
                    : !ReferenceEquals(state.Collider, null);
                if (otherSurface || Vector3.Dot(state.Normal, normal) < SameSurfaceNormalDot)
                    continue;
                if ((entry.Instance.transform.position - point).sqrMagnitude > radiusSquared)
                    continue;

                if (overlapped == null && state.Class == decalClass)
                    overlapped = entry;
                nextSlot = Mathf.Max(nextSlot, state.StackSlot + 1);
            }

            return nextSlot % BulletHoleDecalModel.StackedSlotCount;
        }

        private static void EnsureCache()
        {
            if (_cache == null)
                _cache = new VfxInstanceCache(_maxLive, _maxLive);
        }

        /// <summary>Fade one live mark, or expire it now when its surface went away (#680). A
        /// collider recorded at placement means the mark was parented to it; a mark whose parent
        /// was destroyed, detached, or deactivated gets <c>ExpiresAt = 0</c>, and the
        /// <see cref="VfxInstanceCache.RetireExpired"/> that <see cref="UpdateExternal"/> runs
        /// right after this visit releases it to the pool in the same pass, so it never floats or
        /// idles out its lifetime. <see cref="VfxInstanceCache.VisitLive"/> only passes entries
        /// whose instance is still alive.</summary>
        private static void UpdateFade(VfxInstanceCache.Entry entry, float remainingSeconds)
        {
            if (!(entry.State is DecalState state))
                return;

            GameObject instance = entry.Instance;
            if (BulletHoleDecalModel.OutlivedSurface(
                    parented: !ReferenceEquals(state.Collider, null),
                    surfaceAlive: state.Collider != null,
                    attached: instance.transform.parent != null,
                    activeInHierarchy: instance.activeInHierarchy))
            {
                entry.ExpiresAt = 0f;
                return;
            }

            state.SetOpacity(
                BulletHoleDecalModel.OpacityForRemaining(remainingSeconds, _fadeSeconds),
                force: false);
        }

        /// <summary>Per-frame fade and expiry entry point for <see cref="WeaponVfxHousekeeping"/>.</summary>
        internal static void UpdateExternal()
        {
            if (_cache == null || _cache.LiveCount == 0)
                return;

            _cache.VisitLive(FadeVisitor);
            _cache.RetireExpired();
        }

        /// <summary>Round-end/disconnect teardown; destroys live and pooled quads.</summary>
        internal static void StopAll()
        {
            _cache?.StopAll();
        }

        private sealed class DecalState
        {
            private readonly MeshRenderer[] _renderers;
            private readonly Color[] _baseColors;
            private readonly MaterialPropertyBlock[] _blocks;
            private float _opacity = -1f;

            internal Collider Collider;
            internal Vector3 Normal;
            internal int StackSlot;
            /// <summary>The <see cref="WeaponWorldContactKind"/> value of what placed this decal: 0 a
            /// bullet hole, 2-4 a chop, slash or blunt melee mark (#722).</summary>
            internal int Class;

            internal DecalState(MeshRenderer[] renderers)
            {
                _renderers = renderers;
                _baseColors = new Color[renderers.Length];
                _blocks = new MaterialPropertyBlock[renderers.Length];

                for (int i = 0; i < renderers.Length; i++)
                {
                    MeshRenderer renderer = renderers[i];
                    Material material = renderer != null ? renderer.sharedMaterial : null;
                    _baseColors[i] = material != null && material.HasProperty(BaseColorProperty)
                        ? material.GetColor(BaseColorProperty)
                        : Color.white;
                    _blocks[i] = new MaterialPropertyBlock();
                }
            }

            /// <summary>Fade alpha is quantized to this many steps so a fading decal touches its
            /// renderers a handful of times over the fade window instead of every frame.</summary>
            private const float FadeSteps = 8f;

            internal void SetOpacity(float opacity, bool force)
            {
                opacity = Mathf.Clamp01(opacity);
                // Quantize (rounding up, so a mark never dims early) — identical consecutive steps
                // then skip the renderer loop entirely.
                if (opacity < 1f)
                    opacity = Mathf.Ceil(opacity * FadeSteps) / FadeSteps;
                if (!force && Mathf.Abs(opacity - _opacity) < 0.001f)
                    return;

                _opacity = opacity;
                for (int i = 0; i < _renderers.Length; i++)
                {
                    MeshRenderer renderer = _renderers[i];
                    if (renderer == null)
                        continue;

                    // Fully opaque is the steady state, and it must stay SRP-batchable: a renderer
                    // holding any MaterialPropertyBlock is excluded from the SRP Batcher under
                    // HDRP, which is what made 32 overlapping quads 32 separate draw calls (#180).
                    // Clear the block entirely while opaque; only a decal inside its final fade
                    // window pays the un-batched cost.
                    if (opacity >= 1f)
                    {
                        renderer.SetPropertyBlock(null);
                        continue;
                    }

                    Color color = _baseColors[i];
                    color.a *= opacity;
                    MaterialPropertyBlock block = _blocks[i];
                    block.SetColor(BaseColorProperty, color);
                    renderer.SetPropertyBlock(block);
                }
            }
        }
    }
}
