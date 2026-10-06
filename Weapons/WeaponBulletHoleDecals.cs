using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Pooled, fading mesh-quad bullet holes for issue #85.
    ///
    /// This consumes the same <see cref="WeaponHit"/> that already drives impact bursts and audio;
    /// it never traces the shot again. Each mark is parented to the collider it struck, uses a
    /// <see cref="MaterialPropertyBlock"/> for per-instance fade (no material clones), and lives in
    /// an Upgrades-owned FIFO cache so bullet holes never evict Y4NGZCompany's blood decals.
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

        private static readonly int ColorProperty = Shader.PropertyToID("_Color");
        private static readonly System.Action<VfxInstanceCache.Entry, float> FadeVisitor = UpdateFade;

        /// <summary>Diagnostic keys hoisted per family: <c>Once</c> callers must not compose strings
        /// on the per-shot path (the <see cref="WeaponVfxDiagnostics"/> discipline), and
        /// <c>"decal.instance." + family.ToString().ToLowerInvariant()</c> allocated per decal even
        /// with diagnostics off. Indexed by <see cref="WeaponWorldImpactFamily"/>.</summary>
        private static readonly string[] InstanceDiagnosticKeys =
        {
            "decal.instance.default",
            "decal.instance.metal",
            "decal.instance.wood",
        };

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
        private static float _lifetimeSeconds = DefaultLifetimeSeconds;
        private static float _fadeSeconds = DefaultFadeSeconds;
        private static float _scale = DefaultScale;
        private static int _maxLive = DefaultMaxLive;

        internal static void Configure(
            bool enabled,
            float lifetimeSeconds,
            float fadeSeconds,
            int maxLive,
            float scale)
        {
            int clampedMaxLive = Mathf.Clamp(maxLive, MinimumMaxLive, MaximumMaxLive);
            bool rebuildCache = _cache == null || clampedMaxLive != _maxLive;

            _enabled = enabled;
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
            else if (!_enabled)
            {
                _cache.StopAll();
            }
        }

        /// <summary>Place one mark for a world hit already accepted by the shared impact guard.</summary>
        internal static void PlayWorldHit(WeaponHit hit, WeaponWorldImpactFamily family)
        {
            if (!_enabled || hit.Collider == null)
                return;

            EnsureCache();
            _cache.RetireExpired();

            Vector3 normal = hit.Normal.sqrMagnitude > 1e-6f ? hit.Normal.normalized : Vector3.up;
            Vector3 upReference = Mathf.Abs(Vector3.Dot(normal, Vector3.up)) > 0.95f
                ? Vector3.forward
                : Vector3.up;
            Quaternion orientation =
                Quaternion.AngleAxis(Random.Range(0f, 360f), normal)
                * Quaternion.LookRotation(normal, upReference);

            int stackSlot = FindStackSlot(
                hit.Collider, hit.Point, normal, out VfxInstanceCache.Entry overlapped);

            // Sustained automatic fire into one spot must not stack quads without bound: the MX16A4
            // saturated the whole 96-decal cap on an 8 cm circle in seconds (#180), and every one of
            // those overlapping alpha-blended quads was drawn every frame. When the new hole lands on
            // an existing one, REPLACE the oldest co-located mark in place — reposition it and restart
            // its clock — so a hosed-down wall spot costs a bounded handful of quads, not the cap.
            if (overlapped != null)
            {
                ReplaceInPlace(overlapped, hit, normal, orientation);
                return;
            }

            _cache.EnforceCapacityForNewInstance();

            string[] prefabs = PrefabsFor(family);
            string prefabName = prefabs[Random.Range(0, prefabs.Length)];
            GameObject prefab = WeaponVfxRuntimeAssets.LoadPrefab(prefabName);
            if (prefab == null)
            {
                if (WeaponVfxDiagnostics.Once("decal.noprefab." + family))
                {
                    WeaponVfxDiagnostics.Emit(
                        $"Bullet hole aborted: prefab '{prefabName}' did not resolve.");
                }
                return;
            }

            float normalOffset = BulletHoleDecalModel.OffsetForStackSlot(stackSlot);
            Vector3 origin = hit.Point + normal * normalOffset;

            VfxInstanceCache.Entry decal = RentDecal(prefabName, prefab);
            if (decal == null)
                return;

            GameObject instance = decal.Instance;
            instance.transform.SetParent(null, true);
            instance.transform.SetPositionAndRotation(origin, orientation);
            instance.transform.localScale = decal.BaseScale * (_scale * Random.Range(0.9f, 1.1f));
            instance.transform.SetParent(hit.Collider.transform, true);
            instance.SetActive(true);

            DecalState state = (DecalState)decal.State;
            state.Collider = hit.Collider;
            state.Normal = normal;
            state.StackSlot = stackSlot;
            state.SetOpacity(1f, force: true);

            _cache.Track(decal, _lifetimeSeconds);
            WeaponVfxHousekeeping.EnsureDriver();

            if (WeaponVfxDiagnostics.Once(DiagnosticKeyFor(family)))
            {
                WeaponVfxDiagnostics.Emit(
                    $"Bullet hole fired. family={family} prefab='{prefabName}' " +
                    $"source={WeaponVfxRuntimeAssets.SourceFor(prefabName) ?? "<unknown>"} " +
                    $"origin={origin.ToString("F3")} normal={normal.ToString("F3")} " +
                    $"offset={normalOffset:F4} stack={stackSlot} scale={instance.transform.lossyScale.ToString("F3")} " +
                    $"parent='{hit.Collider.name}' renderers={state.RendererCount} " +
                    $"lifetime={_lifetimeSeconds:F1}s fade={_fadeSeconds:F1}s cap={_maxLive}");
            }
        }

        /// <summary>
        /// Reuse a live decal already sitting on this contact spot: reposition it under the new hit
        /// and restart its lifetime, instead of drawing yet another quad on top of it. The mark keeps
        /// its prefab and stack slot — visually it reads as the newest hole on that spot, which is
        /// exactly what a fresh spawn there would have read as.
        /// </summary>
        private static void ReplaceInPlace(
            VfxInstanceCache.Entry decal, WeaponHit hit, Vector3 normal, Quaternion orientation)
        {
            DecalState state = (DecalState)decal.State;
            Vector3 origin = hit.Point
                + normal * BulletHoleDecalModel.OffsetForStackSlot(state.StackSlot);

            GameObject instance = decal.Instance;
            instance.transform.SetParent(null, true);
            instance.transform.SetPositionAndRotation(origin, orientation);
            instance.transform.localScale = decal.BaseScale * (_scale * Random.Range(0.9f, 1.1f));
            instance.transform.SetParent(hit.Collider.transform, true);

            state.Collider = hit.Collider;
            state.Normal = normal;
            state.SetOpacity(1f, force: true);

            _cache.Refresh(decal, _lifetimeSeconds);
        }

        /// <summary>Allocation-free per-shot lookup; see <see cref="InstanceDiagnosticKeys"/>.</summary>
        private static string DiagnosticKeyFor(WeaponWorldImpactFamily family)
        {
            int index = (int)family;
            return index >= 0 && index < InstanceDiagnosticKeys.Length
                ? InstanceDiagnosticKeys[index]
                : InstanceDiagnosticKeys[0];
        }

        private static string[] PrefabsFor(WeaponWorldImpactFamily family)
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
        /// the cache banks them. Skipped entirely while decals are disabled. Idempotent: an
        /// already-banked prefab is rented and re-banked. Returns how many prefabs were cycled
        /// through the pool.
        /// </summary>
        internal static int Prewarm(Transform stagingParent)
        {
            if (!_enabled)
                return 0;

            EnsureCache();
            int warmed = 0;
            warmed += PrewarmFamily(DefaultFamily, stagingParent);
            warmed += PrewarmFamily(MetalFamily, stagingParent);
            warmed += PrewarmFamily(WoodFamily, stagingParent);

            // A zero lifetime expires immediately, and Release unparents and banks the instance.
            _cache.RetireExpired();
            return warmed;
        }

        private static int PrewarmFamily(string[] family, Transform stagingParent)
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
            // round-start prewarm stages the clone under an inactive root (#385).
            GameObject instance = stagingParent != null
                ? Object.Instantiate(prefab, stagingParent)
                : Object.Instantiate(prefab);
            MeshRenderer[] renderers = instance.GetComponentsInChildren<MeshRenderer>(true);
            if (renderers.Length == 0)
            {
                Object.Destroy(instance);
                if (WeaponVfxDiagnostics.Once("decal.norenderer." + prefabName))
                {
                    WeaponVfxDiagnostics.Emit(
                        $"Bullet hole aborted: '{prefabName}' contains no MeshRenderer.");
                }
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
        /// comes back as the OLDEST co-located mark when one exists — the live list is oldest-first,
        /// so the first match is the oldest — which is the one <see cref="ReplaceInPlace"/> recycles
        /// instead of stacking another quad on the spot (#180). The stack-slot return is only
        /// consumed when no overlap was found and a genuinely new mark spawns.
        /// </summary>
        private static int FindStackSlot(
            Collider collider, Vector3 point, Vector3 normal, out VfxInstanceCache.Entry overlapped)
        {
            overlapped = null;
            int nextSlot = 0;
            float radiusSquared = OverlapRadiusMeters * OverlapRadiusMeters;
            for (int i = 0; i < _cache.LiveCount; i++)
            {
                VfxInstanceCache.Entry entry = _cache.LiveEntryAt(i);
                if (entry == null || entry.Instance == null || !(entry.State is DecalState state))
                    continue;
                if (state.Collider != collider || Vector3.Dot(state.Normal, normal) < SameSurfaceNormalDot)
                    continue;
                if ((entry.Instance.transform.position - point).sqrMagnitude > radiusSquared)
                    continue;

                if (overlapped == null)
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

        private static void UpdateFade(VfxInstanceCache.Entry entry, float remainingSeconds)
        {
            if (entry.State is DecalState state)
            {
                state.SetOpacity(
                    BulletHoleDecalModel.OpacityForRemaining(remainingSeconds, _fadeSeconds),
                    force: false);
            }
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
            internal int RendererCount => _renderers.Length;

            internal DecalState(MeshRenderer[] renderers)
            {
                _renderers = renderers;
                _baseColors = new Color[renderers.Length];
                _blocks = new MaterialPropertyBlock[renderers.Length];

                for (int i = 0; i < renderers.Length; i++)
                {
                    MeshRenderer renderer = renderers[i];
                    Material material = renderer != null ? renderer.sharedMaterial : null;
                    _baseColors[i] = material != null && material.HasProperty(ColorProperty)
                        ? material.GetColor(ColorProperty)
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
                    block.SetColor(ColorProperty, color);
                    renderer.SetPropertyBlock(block);
                }
            }
        }
    }
}
