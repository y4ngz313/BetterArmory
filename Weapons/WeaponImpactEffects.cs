using System.Collections.Generic;
using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Surface impact bursts — gate 4's first consumer (issue #86). Dust and mesh debris where a
    /// shot lands, spawned from the <see cref="WeaponHit"/> list that
    /// <see cref="Y4NGZWeaponBallistics.ResolveShot"/> already produced, so this system never
    /// re-traces a shot ("one shared hit-resolution pass" in <c>docs/weapons/README.md</c>).
    ///
    /// <b>Placement follows the pack's own spawner.</b> RVFX's <c>DecalSpawn_Demo</c> is the
    /// authored reference for how these prefabs expect to be placed: +Z out along the hit normal
    /// with world-up as the roll reference, a random roll of ±15°, and a 2 mm normal offset. The
    /// up reference matters because the effect is gravity-shaped — dust rises and debris falls —
    /// so a full random roll would point the plume sideways out of a wall.
    ///
    /// <b>World-positioned, never parented.</b> Unlike the muzzle flash, which rides the weapon for
    /// its brief life, an impact belongs to the surface it hit. Parenting is the decal rule (they
    /// must ride moving geometry for seconds); a sub-second burst on the rare moving surface drifts
    /// imperceptibly and in exchange can never be orphaned by its parent being destroyed.
    ///
    /// Lifetime and cap rules live in <see cref="VfxInstanceCache"/>, shared with
    /// <see cref="WeaponMuzzleFlash"/> and sized here for this effect: sustained automatic fire is
    /// the stress case — the MX16A4 alone lands 12.5 hits a second.
    /// Retired hierarchies are pooled by prefab so that cadence does not turn cosmetic impacts into
    /// an Instantiate/Destroy storm. The 2026-08-02 X18 comparison proved this distinction: live
    /// impact-only frames stayed near baseline while its 900-RPM spawn frames hitched; Kar98K's
    /// 200-RPM path did not.
    ///
    /// <b>Two routes in, one spawner.</b> A world hit picks its prefab from the surface it struck
    /// (#118/#140); a creature hit picks it from what the creature is made of
    /// (<see cref="ImpactMaterialCatalog"/>, #119). Both land in the same
    /// <see cref="SpawnBurst"/>, so the cap, the pool, the placement rule and the collision taming
    /// are shared rather than reimplemented per route.
    /// </summary>
    internal static class WeaponImpactEffects
    {
        /// <summary>Hard ceiling on simultaneous live bursts across every weapon and every player.
        /// One MX16A4 firing sustained produces ~12.5 hits/s against a 3 s retirement, so a single
        /// shooter can hold ~38 live instances alone; the cap deliberately sits below that and
        /// retires oldest first, because the oldest burst is the one already faded to nothing.</summary>
        private const int MaxLiveInstances = 32;

        /// <summary>
        /// Inactive pool ceiling across every surface variant. It deliberately matches the live
        /// ceiling: sustained fire cannot make us retain more hierarchies than the old code already
        /// allowed at once, and round/disconnect teardown still destroys the pool in full.
        /// </summary>
        private const int MaxPooledInstances = MaxLiveInstances;

        /// <summary>Seconds before an instance is retired. The pack's own demo retires impacts at
        /// 2 s; a margin on top so the visual always ends naturally and this is only a backstop
        /// against a particle system that never reports itself finished.</summary>
        private const float InstanceLifetime = 3f;

        /// <summary>RVFX's authored placement values, read from <c>DecalSpawn_Demo</c>: the normal
        /// offset that keeps the effect off the surface, and the roll band that varies each burst
        /// without tipping the gravity-shaped plume over.</summary>
        private const float NormalOffsetMeters = 0.002f;
        private const float RollRangeDegrees = 15f;

        /// <summary>The Default surface family: concrete, and the fallback for every surface the
        /// classifier cannot name.</summary>
        private static readonly string[] DefaultFamily =
        {
            WeaponVfxRuntimeAssets.HitImpactConcrete01,
            WeaponVfxRuntimeAssets.HitImpactConcrete02,
        };

        /// <summary>Metal: one authored variant, and the only family that throws sparks. It carries
        /// no mesh debris — a round off a catwalk should spit light, not rock chips.</summary>
        private static readonly string[] MetalFamily =
        {
            WeaponVfxRuntimeAssets.HitImpactMetal01,
        };

        /// <summary>
        /// Metal is authored far smaller than concrete and needs bringing up to the same footprint.
        ///
        /// Measured off the source prefabs, not guessed at: metal's systems are sized 0.12 m (glow),
        /// **0.003 m** (spark) and 0.35 m (dust), against concrete's 0.5 / 0.6 / 1.0 m. A 3 mm spark
        /// at the range you actually shoot from is a sub-pixel dot, which is exactly how it read in
        /// game on 2026-08-03 — the effect spawned, reported three live systems, and was invisible.
        ///
        /// The multiplier is uniform because the particle systems use Hierarchy scaling, so this
        /// scales the whole burst: dust 0.35 → ~1.05 m lands on concrete's 1.0 m, which is the
        /// footprint already accepted in game. That parity is where the number comes from.
        ///
        /// UNVERIFIED, and it cannot fix everything: the glow system's authored lifetime is 0.03 s,
        /// about two frames at 60 fps, and no amount of scale makes a two-frame flash readable.
        /// </summary>
        private const float MetalFamilyScale = 3f;

        /// <summary>Wood: two variants, both throwing splinter debris in place of concrete's rock.</summary>
        private static readonly string[] WoodFamily =
        {
            WeaponVfxRuntimeAssets.HitImpactWood01,
            WeaponVfxRuntimeAssets.HitImpactWood02,
        };

        /// <summary>
        /// Which prefab family a resolved surface draws from — classified by #118, routed by #140,
        /// and keyed on the REAL tag strings since 2026-08-02.
        ///
        /// <b>The table is no longer a guess.</b> <see cref="WeaponSurfaceClassifier.LogSurfaceTable"/>
        /// dumped the live 15-entry table on the first landing that ever loaded this code:
        ///
        /// <code>
        ///  0 Concrete[HitDirt]    1 Gravel[HitDirt]    2 Catwalk[HitMetal]   3 Aluminum[HitMetal]
        ///  4 Grass[HitDirt]       5 Rock[HitDirt]      6 Puddle[HitWater]    7 Tiles[HitDirt]
        ///  8 Snow[HitDirt]        9 Carpet[HitCarpet] 10 Untagged[HitDirt]  11 Wood[HitWood]
        /// 12 Slime[HitWater]     13 Tree[HitWood]     14 AnomalyObject[NO CLIP]
        /// </code>
        ///
        /// <b>The first routing shipped matched the wrong substrings.</b> It looked for
        /// <c>metal</c>/<c>catwalk</c>/<c>grate</c> and <c>wood</c>, which misses BOTH names the game
        /// actually authors for metal — the ship hull is <c>Aluminum</c> — and misses <c>Tree</c>.
        /// The live log recorded the result: <c>surface=3('Aluminum')</c> drawing concrete dust on a
        /// metal hull. Vanilla settles the grouping itself, and this now agrees with it: Catwalk and
        /// Aluminum share <c>HitMetal</c>, Wood and Tree share <c>HitWood</c>.
        ///
        /// Exact matches first, then a substring net for tags no vanilla moon authors — a modded
        /// interior naming a surface <c>MetalGrate</c> should spark rather than fall back to rock
        /// dust. Concrete remains the floor for everything else, which is the pre-#140 behaviour.
        /// </summary>
        private static WeaponWorldImpactFamily FamilyKeyFor(int surfaceIndex)
        {
            if (surfaceIndex == WeaponSurfaceClassifier.UnknownSurface)
                return WeaponWorldImpactFamily.Default;

            string tag = WeaponSurfaceClassifier.SurfaceTag(surfaceIndex);
            if (string.IsNullOrEmpty(tag))
                return WeaponWorldImpactFamily.Default;

            // Vanilla's authored tags, exact — read off a live table, not guessed.
            if (tag == "Catwalk" || tag == "Aluminum")
                return WeaponWorldImpactFamily.Metal;
            if (tag == "Wood" || tag == "Tree")
                return WeaponWorldImpactFamily.Wood;

            // Net for tags outside the vanilla table: modded interiors and moons author their own.
            // Case-insensitive in place rather than through a lowered copy: this runs per hit (#475 L1).
            if (TagContains(tag, "metal") || TagContains(tag, "steel") || TagContains(tag, "alumin")
                || TagContains(tag, "catwalk") || TagContains(tag, "grate"))
                return WeaponWorldImpactFamily.Metal;
            if (TagContains(tag, "wood") || TagContains(tag, "plank") || TagContains(tag, "tree"))
                return WeaponWorldImpactFamily.Wood;

            return WeaponWorldImpactFamily.Default;
        }

        private static bool TagContains(string tag, string fragment)
        {
            return tag.IndexOf(fragment, System.StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string[] BurstFamilyFor(WeaponWorldImpactFamily family)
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
        /// The family a WORLD hit draws — the surface routing above, with one override.
        ///
        /// Turrets and landmines are steel, and they arrive here rather than through the creature
        /// path: the enemy cast filters on <c>EnemyAICollisionDetect</c> and neither carries one, so
        /// a round striking a turret is an ordinary world hit routed by its collider's tag. Nobody
        /// has read that tag off a live turret, and an untagged one falls to concrete — rock dust off
        /// a steel casing. The override makes the answer not depend on an unverified tag (#121).
        ///
        /// Checked only when the tag did not already say metal, so the common case pays nothing.
        /// </summary>
        private static WeaponWorldImpactFamily WorldFamilyFor(WeaponHit hit)
        {
            WeaponWorldImpactFamily family = FamilyKeyFor(hit.SurfaceIndex);
            if (family != WeaponWorldImpactFamily.Metal && ImpactMaterialCatalog.IsMetalHazard(hit.Collider))
                return WeaponWorldImpactFamily.Metal;

            return family;
        }

        /// <summary>
        /// Ceiling on live bursts sharing one prefab (#180). A burst's systems all report dead by
        /// ~2 s, so sustained MX16A4 fire into one surface family holds ~25 live hierarchies of 3-4
        /// particle systems each — most of them the already-faded tail. Ten bounds that steady
        /// state; the Kar98K's 200 RPM worst case is ~7 live on a single-variant family (metal), so
        /// it never reaches the cap. Retiring oldest-first drops the burst that has faded to
        /// nothing, and the retired hierarchy is what the next rent reuses.
        /// </summary>
        private const int MaxLivePerPrefab = 10;

        private static readonly VfxInstanceCache Cache =
            new VfxInstanceCache(MaxLiveInstances, MaxPooledInstances);

        /// <summary>
        /// Spawn one burst per surface hit of a resolved shot. Safe to call on every client — the
        /// hits were traced deterministically on each of them, and cosmetics resolving locally is
        /// the property the whole VFX design depends on.
        /// </summary>
        /// <param name="ammo">The firing weapon's ammo family, used only to size a creature blood
        /// burst (#147). Handed in alongside the hits rather than carried ON each WeaponHit: it is
        /// constant across every pellet of a shot, and WeaponHit is a per-pellet struct that a
        /// shotgun blast allocates ten of. Defaulted so the world-impact path and any caller that
        /// does not bleed anything need not name it.</param>
        internal static void PlayShotImpacts(
            List<WeaponHit> hits,
            float scale = 1f,
            WeaponAmmoType ammo = WeaponAmmoType.SmallCaliberRounds)
        {
            if (hits == null || hits.Count == 0)
                return;

            Cache.RetireExpired();

            for (int i = 0; i < hits.Count; i++)
            {
                WeaponHit hit = hits[i];

                // A creature carries no surface, so it takes the material route instead (#119).
                if (hit.HitEnemy)
                {
                    PlayCreatureImpact(hits, i, scale, ammo);
                    continue;
                }

                if (!IsImpactSurface(hit.Collider))
                    continue;

                WeaponWorldImpactFamily family = WorldFamilyFor(hit);
                SpawnBurst(hit, scale, BurstFamilyFor(family));
                WeaponBulletHoleDecals.PlayWorldHit(hit, family);

                // One authored-first material clip where the round landed (#118), with vanilla and
                // General fallbacks owned inside WeaponImpactAudio. Its fixed voice pool is separate
                // from the burst cap so a saturated dust pool cannot suppress audible hit feedback.
                WeaponImpactAudio.PlaySurfaceHit(hit.SurfaceIndex, hit.Point);
            }
        }

        /// <summary>
        /// "No SURFACE effect appears on players, enemies, or held items" — the VFX rule, enforced
        /// rather than assumed. The world-mask trace should already exclude all three, but the mask
        /// is vanilla's and its layer contents are not this mod's to guarantee; a dust plume stuck
        /// to a player's chest is the kind of wrong that is worth three cheap parent lookups per
        /// shot.
        ///
        /// The rule narrowed when #119 landed: a creature now DOES draw an effect, chosen from what
        /// it is made of (see <see cref="PlayCreatureImpact"/>). What is still forbidden — and what
        /// this guard exists for — is a creature drawing a *surface* burst, i.e. rock chips off a
        /// Bracken because its hitbox happened to arrive down the world path.
        /// </summary>
        private static bool IsImpactSurface(Collider collider)
        {
            if (collider == null)
                return false;

            // A collider's classification is stable for its lifetime, and sustained automatic fire
            // hits the SAME wall collider 12.5 times a second — three GetComponentInParent walks
            // per hit re-derived an answer that never changes (#180). Cached per collider; the cap
            // flush and the round-end clear in StopAll bound staleness and destroyed-collider keys.
            if (SurfaceColliderCache.TryGetValue(collider, out bool isSurface))
                return isSurface;

            isSurface = collider.GetComponentInParent<PlayerControllerB>() == null
                && collider.GetComponentInParent<EnemyAICollisionDetect>() == null
                && collider.GetComponentInParent<GrabbableObject>() == null;

            if (SurfaceColliderCache.Count >= SurfaceColliderCacheCap)
                SurfaceColliderCache.Clear();
            SurfaceColliderCache[collider] = isSurface;
            return isSurface;
        }

        /// <summary>Per-collider result cache for <see cref="IsImpactSurface"/>. Keyed on the
        /// collider reference; cleared wholesale at the cap and on round/disconnect teardown.</summary>
        private static readonly Dictionary<Collider, bool> SurfaceColliderCache =
            new Dictionary<Collider, bool>(64);

        private const int SurfaceColliderCacheCap = 256;

        /// <summary>
        /// Draw a hit that landed on a creature (#121), using the exact contact point and normal the
        /// per-pellet enemy cast already resolved (#116) rather than re-tracing anything.
        ///
        /// <b>This fills a hole that opened when #116 shipped.</b> Setting <c>HitEnemy</c> true made
        /// <see cref="PlayShotImpacts"/> suppress the surface burst on creature hits — correctly, a
        /// round in a Bracken should not throw concrete dust — but nothing drew in its place, so a
        /// hit on a creature produced no impact VFX at all.
        ///
        /// <b>Two of the five materials draw, and by two completely different mechanisms.</b> Metal
        /// sparks from this file's own prefab families; Flesh and Insect bleed through
        /// <see cref="WeaponCreatureBlood"/>, which hands off to Y4NGZCompany's blood system rather
        /// than growing a second one here (#120). Ethereal draws nothing by design, permanently.
        /// Neutral is the interesting one: the plan calls for a plain dust puff, and the VFX bundle
        /// currently ships no dust-only prefab — concrete's variants carry rock debris, which is
        /// exactly the wrong thing to knock off a creature. So Neutral draws nothing until that asset
        /// decision is made, rather than drawing something defensible-looking and wrong.
        ///
        /// <b>Blood is coalesced per creature; sparks are not.</b> A shotgun blast is one wound, not
        /// eight, and eight blood events would place up to fifty-six decals against a forty-eight
        /// decal round-long cap — one trigger pull would evict every other splatter in the level.
        /// Sparks have no such budget: they are pooled, capped at 32 live instances and gone in
        /// three seconds, and eight of them off a Coilhead is what a shotgun blast should look like.
        ///
        /// <b>No audio call here, deliberately.</b> Vanilla already plays the creature's own
        /// <c>hitBodySFX</c> and <c>hitEnemyVoiceSFX</c> from inside <c>IHittable.Hit</c>, which the
        /// ballistics invokes with <c>playHitSFX: true</c>. Playing anything here would double it.
        ///
        /// Silent under <c>Weapons / Legacy Enemy Spherecast</c>: that path resolves damage without
        /// producing a <see cref="WeaponHit"/> at all, so no creature hit ever reaches this.
        /// </summary>
        private static void PlayCreatureImpact(
            List<WeaponHit> hits, int index, float scale, WeaponAmmoType ammo)
        {
            WeaponHit hit = hits[index];
            ImpactMaterial material = ImpactMaterialCatalog.ResolveFromCollider(hit.Collider);

            if (material == ImpactMaterial.Metal)
            {
                // The same prefab and the same family scale a metal wall draws. A robot and a
                // catwalk are the same material, and one unjudged number is easier to correct
                // than two.
                SpawnBurst(hit, scale, MetalFamily);
                return;
            }

            if (!ImpactMaterialCatalog.Bleeds(material))
                return;

            EnemyAI enemy = ImpactMaterialCatalog.EnemyFor(hit.Collider);
            if (!IsFirstContactOnCreature(hits, index, enemy, out int contacts))
                return;

            WeaponCreatureBlood.Play(hit, enemy, material, contacts, ammo);
        }

        /// <summary>
        /// Whether this hit is the first of its shot to land on <paramref name="enemy"/>, and how
        /// many landed in total.
        ///
        /// One blood event per creature per shot — see the budget argument in
        /// <see cref="PlayCreatureImpact"/>. First-wins rather than a separate grouping pass so the
        /// contact point stays a REAL pellet's rather than an average of several, which on a spread
        /// weapon would place the wound between the holes instead of in one of them.
        ///
        /// The scan is quadratic in the pellet count, which is at most ten and only for creature
        /// hits on a bleeding creature. The alternative — a dictionary keyed per shot — allocates on
        /// a path that runs every time any player pulls a trigger.
        /// </summary>
        private static bool IsFirstContactOnCreature(
            List<WeaponHit> hits, int index, EnemyAI enemy, out int contacts)
        {
            contacts = 0;
            if (enemy == null)
                return false;

            for (int i = 0; i < hits.Count; i++)
            {
                if (!hits[i].HitEnemy || ImpactMaterialCatalog.EnemyFor(hits[i].Collider) != enemy)
                    continue;

                if (i < index)
                {
                    contacts = 0;
                    return false;
                }

                contacts++;
            }

            return true;
        }

        private static void SpawnBurst(WeaponHit hit, float scale, string[] family)
        {
            string prefabName = family[Random.Range(0, family.Length)];
            GameObject prefab = WeaponVfxRuntimeAssets.LoadPrefab(prefabName);
            if (prefab == null)
            {
                if (WeaponVfxDiagnostics.Once("impact.noprefab"))
                    WeaponVfxDiagnostics.Emit($"Impact burst aborted: prefab '{prefabName}' did not resolve.");
                return;
            }

            // Oldest same-prefab burst first — it lands in the pool and the rent below reuses it —
            // then the global cap across every shooter.
            Cache.EnforcePerKeyCapacityForNewInstance(prefabName, MaxLivePerPrefab);
            Cache.EnforceCapacityForNewInstance();

            // +Z out of the surface, world-up as the roll reference. A near-vertical normal (floor,
            // ceiling) is parallel to that reference, where LookRotation degenerates — fall back to
            // +Z the way the ballistics' spread code guards its own axis build.
            Vector3 normal = hit.Normal.sqrMagnitude > 1e-6f ? hit.Normal.normalized : Vector3.up;
            Vector3 upReference = Mathf.Abs(Vector3.Dot(normal, Vector3.up)) > 0.95f
                ? Vector3.forward
                : Vector3.up;
            Quaternion orientation =
                Quaternion.AngleAxis(Random.Range(-RollRangeDegrees, RollRangeDegrees), normal)
                * Quaternion.LookRotation(normal, upReference);

            Vector3 origin = hit.Point + normal * NormalOffsetMeters;
            VfxInstanceCache.Entry burst = RentBurst(prefabName, prefab, origin, orientation);
            GameObject instance = burst.Instance;
            // The configured dial, times whatever this family needs to sit at the same visual
            // footprint as the others. Both multiply the prefab's own authored scale, so the dial
            // still means what it says on every family.
            float resolvedScale = (scale > 0f ? scale : 1f)
                * (ReferenceEquals(family, MetalFamily) ? MetalFamilyScale : 1f);
            instance.transform.localScale = burst.BaseScale * resolvedScale;
            instance.SetActive(true);

            ParticleSystem[] systems = burst.Systems;
            for (int i = 0; i < systems.Length; i++)
            {
                if (systems[i] == null)
                    continue;
                // Every system is cached and visited explicitly, so recursive Clear/Play would
                // redundantly restart descendants on a nested authoring hierarchy.
                systems[i].Clear(false);
                systems[i].Play(false);
            }

            // Reports the effect existed, where, and what it was made of — once per session, so a
            // missing burst is diagnosable from a log without a debugger. Creature bursts report
            // under their own key: they draw the same prefab as a metal wall but through a different
            // route, and one shared key would let whichever fired first hide the other entirely.
            string diagnosticKey = hit.HitEnemy ? "impact.instance.creature" : "impact.instance";
            if (WeaponVfxDiagnostics.Once(diagnosticKey))
            {
                WeaponVfxDiagnostics.Emit(
                    $"Impact burst fired. prefab='{prefabName}' " +
                    $"source={WeaponVfxRuntimeAssets.SourceFor(prefabName) ?? "<unknown>"} " +
                    $"origin={origin.ToString("F3")} normal={normal.ToString("F3")} " +
                    $"scale={scale:F2} resolvedScale={resolvedScale:F2} " +
                    $"collider='{(hit.Collider != null ? hit.Collider.name : "<null>")}' " +
                    $"surface={hit.SurfaceIndex}" +
                    $"('{WeaponSurfaceClassifier.SurfaceTag(hit.SurfaceIndex)}') " +
                    $"hitEnemy={hit.HitEnemy} " +
                    WeaponVfxDiagnostics.DescribeInstance(instance, origin));
                WeaponVfxDiagnostics.SampleAliveOverTime(instance, diagnosticKey);
            }

            Cache.Track(burst, InstanceLifetime);
            WeaponVfxHousekeeping.EnsureDriver();
        }

        /// <summary>
        /// Reuse an inactive hierarchy when possible. The expensive, invariant work — cloning the
        /// prefab, walking its particle hierarchy, and taming collision modules — happens only on
        /// a pool miss. Per shot we only move, clear and replay the cached systems.
        /// </summary>
        private static VfxInstanceCache.Entry RentBurst(
            string prefabName,
            GameObject prefab,
            Vector3 origin,
            Quaternion orientation,
            Transform stagingParent = null)
        {
            if (Cache.TryRent(prefabName, out VfxInstanceCache.Entry burst))
            {
                burst.Instance.transform.SetPositionAndRotation(origin, orientation);
                return burst;
            }

            // The fire path never passes a parent, so its clone stays byte-identical; only the
            // round-start prewarm stages the clone under an inactive root (#385).
            GameObject instance = stagingParent != null
                ? Object.Instantiate(prefab, origin, orientation, stagingParent)
                : Object.Instantiate(prefab, origin, orientation);
            ParticleSystem[] systems = instance.GetComponentsInChildren<ParticleSystem>(true);
            for (int i = 0; i < systems.Length; i++)
            {
                if (systems[i] != null)
                    ClampCollisionCost(systems[i]);
            }

            return new VfxInstanceCache.Entry
            {
                Instance = instance,
                Systems = systems,
                PoolKey = prefabName,
                BaseScale = instance.transform.localScale,
            };
        }

        /// <summary>
        /// Bank one inactive instance of every burst prefab before the first shot (#385) — the
        /// concrete, metal and wood families, which between them cover every world surface and the
        /// creature route (a robot draws the metal burst). Clones are created under an inactive
        /// <paramref name="stagingParent"/> and deactivated before the cache banks them, so nothing
        /// plays, draws or runs a collision query. Idempotent: an already-banked prefab is rented
        /// and re-banked. Returns how many prefabs were cycled through the pool.
        /// </summary>
        internal static int Prewarm(Transform stagingParent)
        {
            int warmed = 0;
            warmed += PrewarmFamily(DefaultFamily, stagingParent);
            warmed += PrewarmFamily(MetalFamily, stagingParent);
            warmed += PrewarmFamily(WoodFamily, stagingParent);

            // A zero lifetime expires immediately, and Release unparents and banks the instance.
            Cache.RetireExpired();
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

                VfxInstanceCache.Entry burst =
                    RentBurst(prefabName, prefab, Vector3.zero, Quaternion.identity, stagingParent);
                burst.Instance.SetActive(false);
                Cache.Track(burst, 0f);
                warmed++;
            }

            return warmed;
        }

        /// <summary>
        /// The debris system ships with World collision at raycast quality: every live debris
        /// particle then runs main-thread physics queries against the scene each frame. THE
        /// 2026-07-31 GpuVfx probe run measured the result — sustained MX16A4 fire into moon
        /// terrain tripled frame time (11.7 -> 29.4 ms, ~30 FPS) with GPU time flat at 5-7 ms,
        /// and recovery the moment the particles died. Approximate quality keeps the debris
        /// landing on the surface it visually belongs to at a fraction of the cost: Low resolves
        /// against a small set of cached collision planes instead of per-particle raycasts.
        /// </summary>
        private static void ClampCollisionCost(ParticleSystem system)
        {
            ParticleSystem.CollisionModule collision = system.collision;
            if (!collision.enabled)
                return;

            collision.quality = ParticleSystemCollisionQuality.Low;
            collision.maxCollisionShapes = 32;
        }

        /// <summary>
        /// Per-frame entry point for <see cref="WeaponVfxHousekeeping"/> — same reason as
        /// <see cref="WeaponMuzzleFlash.RetireExpiredExternal"/>: retirement only ran inside the
        /// spawn call, so the last volley's bursts idled until the next shot.
        ///
        /// Why the cache retires on death and not only on the backstop, in this effect's own
        /// numbers: every live instance is 3-4 particle systems the main thread updates per frame
        /// whether or not anything is still alive in them (the 2026-07-30 FPS incident's second
        /// act), and a burst's systems all report dead by ~2 s — debris outlives dust — while the
        /// backstop holds to 3 s. Asking <c>IsAlive</c> therefore retires about a third of the
        /// steady-state load with no visual change at all.
        /// </summary>
        internal static void RetireExpiredExternal()
        {
            if (Cache.LiveCount > 0)
                Cache.RetireExpired();
        }

        /// <summary>
        /// Kill every live burst immediately, and drop the pool with it. Round-end and disconnect
        /// teardown, alongside <see cref="WeaponMuzzleFlash.StopAll"/> — and deliberately NOT on
        /// drop/swap/death, which rely on the per-instance lifetime: these are world effects, and
        /// one player dropping a gun must not erase the dust everyone else is looking at.
        /// </summary>
        internal static void StopAll()
        {
            Cache.StopAll();
            SurfaceColliderCache.Clear();
        }
    }
}
