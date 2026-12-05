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
        /// Which prefab family a resolved surface draws from — classified by #118, routed by #140:
        /// the surface's authored tag through <see cref="WeaponWorldImpactFamilies.ForSurfaceTag"/>,
        /// which holds the live tag table and the substring net. An unknown surface is Default
        /// (concrete), the pre-#140 behaviour.
        /// </summary>
        private static WeaponWorldImpactFamily FamilyKeyFor(int surfaceIndex)
        {
            if (surfaceIndex == WeaponSurfaceClassifier.UnknownSurface)
                return WeaponWorldImpactFamily.Default;

            return WeaponWorldImpactFamilies.ForSurfaceTag(WeaponSurfaceClassifier.SurfaceTag(surfaceIndex));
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
        /// Checked only when the tag did not already say metal, so the common case pays nothing,
        /// and cached per collider beside <see cref="IsImpactSurface"/>'s answer (#680 K): a
        /// collider's parents do not change, and full-auto fire asks about the same wall 12.5 times
        /// a second. The chainsaw's world contact (#531) resolves its family with its own precedence
        /// (<see cref="ChainsawRules.ResolveWorldFamily"/>: a Wood tag beats the hazard override
        /// there, and an untagged ship collider is Metal), so this stays the gun path's.
        /// </summary>
        internal static WeaponWorldImpactFamily WorldFamilyFor(int surfaceIndex, Collider collider)
        {
            WeaponWorldImpactFamily family = FamilyKeyFor(surfaceIndex);
            if (family != WeaponWorldImpactFamily.Metal && IsMetalHazardCached(collider))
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

                PlayWorldSurface(
                    hit,
                    scale,
                    WorldFamilyFor(hit.SurfaceIndex, hit.Collider),
                    WeaponWorldContactKind.Shot,
                    Vector3.zero,
                    playSurfaceAudio: true);
            }
        }

        /// <summary>
        /// A world impact already resolved to a surface (#531): the shovel's and the melee swings'
        /// world contact, and the chainsaw's only on a client whose saw driver is not spawned
        /// (<c>ChainsawNet</c>'s fallback); a presented saw event draws
        /// <see cref="PlayChainsawWorldContact"/> instead (#765 W9-C).
        /// <paramref name="surfaceIndex"/> and <paramref name="family"/> are what the host's collider
        /// resolved to (<see cref="WeaponSurfaceClassifier.ResolveSurfaceIndex"/>,
        /// <see cref="ChainsawRules.ResolveWorldFamily"/>), so this draws the burst, the surface clip
        /// (when <paramref name="playSurfaceAudio"/>) and, only when <paramref name="kind"/> leaves
        /// one, the bullet hole (<see cref="WeaponWorldImpactFamilies.LeavesBulletHole"/>) or the
        /// melee mark (<see cref="WeaponWorldImpactFamilies.LeavesMark"/>, #722) a collider hit of
        /// that family would, through the same caps and pools, without resolving either again.
        /// <paramref name="collider"/> is what a bullet hole parents to; a mark finds its own static
        /// anchor from <paramref name="point"/> and <paramref name="normal"/>; null is fine.
        /// <paramref name="strikeDirection"/> is the world direction the weapon travelled, already
        /// sanitised (<see cref="MeleeMarkRules.SanitizeStrike"/>); zero means none, and a mark then
        /// takes a random roll.
        /// </summary>
        internal static void PlayResolvedWorldImpact(
            Vector3 point, Vector3 normal, Collider collider, int surfaceIndex, WeaponWorldImpactFamily family,
            WeaponWorldContactKind kind, float scale, Vector3 strikeDirection, bool playSurfaceAudio)
        {
            Cache.RetireExpired();
            PlayWorldSurface(
                new WeaponHit { Point = point, Normal = normal, Collider = collider, SurfaceIndex = surfaceIndex },
                scale,
                family,
                kind,
                strikeDirection,
                playSurfaceAudio);
        }

        /// <summary>
        /// A melee swing's world hit (#675), already resolved to a surface: the burst
        /// <see cref="PlayResolvedWorldImpact"/> draws with <paramref name="kind"/>, through the same
        /// caps and pools, plus the directional mark a shaped melee kind leaves (#722), never a
        /// bullet hole. No surface clip: the melee driver plays its weapon's own one (#722 W7-S,
        /// <see cref="WeaponImpactAudio.PlayMeleeWorldHit"/>). At the authored impact scale (1), as
        /// <c>WeaponHostingApi.PlayWorldImpact</c> passes it. No melee kind leaves a bullet hole, so
        /// nothing reads <paramref name="surfaceCollider"/>; null is fine.
        /// </summary>
        internal static void PlayMeleeWorldImpact(
            Vector3 point, Vector3 normal, Collider surfaceCollider, int surfaceIndex, WeaponWorldImpactFamily family,
            WeaponWorldContactKind kind, Vector3 strikeDirection)
        {
            PlayResolvedWorldImpact(
                point,
                normal,
                surfaceCollider,
                surfaceIndex,
                family,
                kind,
                1f,
                strikeDirection,
                playSurfaceAudio: false);
        }

        /// <summary>
        /// The chainsaw's world contact (#765 W9-C), on every peer from the presented event: only the
        /// ragged-chop mark a flagged tick leaves (<see cref="WeaponWorldImpactFamilies.LeavesMark"/>,
        /// #722), through the same mark cache as every melee mark. No burst and no surface clip: the
        /// saw's own looping contact effect (<see cref="ChainsawContactVfx"/>) and cut loop replace the
        /// firearm <c>Y4NGZ_HitImpact_*</c> burst and one-shot it used to draw per tick.
        /// <paramref name="strikeDirection"/> as in <see cref="PlayResolvedWorldImpact"/>.
        /// </summary>
        internal static void PlayChainsawWorldContact(
            Vector3 point, Vector3 normal, WeaponWorldImpactFamily family, WeaponWorldContactKind kind,
            Vector3 strikeDirection)
        {
            if (WeaponWorldImpactFamilies.LeavesMark(kind))
                WeaponMeleeMarkDecals.PlayWorldHit(point, normal, family, kind, strikeDirection);
        }

        /// <summary>
        /// Everything a world hit draws, shared by the collider path (<see cref="PlayShotImpacts"/>)
        /// and the resolved path (<see cref="PlayResolvedWorldImpact"/>, which the melee path goes
        /// through): the burst, the bullet hole for a shot only
        /// (<see cref="WeaponWorldImpactFamilies.LeavesBulletHole"/>, #680), the melee mark for a
        /// shaped melee kind (<see cref="WeaponWorldImpactFamilies.LeavesMark"/>, #722), and the
        /// surface clip unless <paramref name="playSurfaceAudio"/> is off: a melee swing weapon's
        /// driver plays its weapon's own surface clip (#722 W7-S), and the vanilla shovel keeps
        /// vanilla's.
        /// </summary>
        private static void PlayWorldSurface(
            WeaponHit hit, float scale, WeaponWorldImpactFamily family, WeaponWorldContactKind kind,
            Vector3 strikeDirection, bool playSurfaceAudio)
        {
            SpawnBurst(hit, scale, BurstFamilyFor(family));
            if (WeaponWorldImpactFamilies.LeavesBulletHole(kind))
                WeaponBulletHoleDecals.PlayWorldHit(hit, family);
            else if (WeaponWorldImpactFamilies.LeavesMark(kind))
                WeaponMeleeMarkDecals.PlayWorldHit(hit.Point, hit.Normal, family, kind, strikeDirection);

            // One authored-first material clip where the round landed (#118), with vanilla and
            // General fallbacks owned inside WeaponImpactAudio. Its fixed voice pool is separate
            // from the burst cap so a saturated dust pool cannot suppress audible hit feedback.
            if (playSurfaceAudio)
                WeaponImpactAudio.PlaySurfaceHit(hit.SurfaceIndex, hit.Point);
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
        /// Bracken because its hitbox happened to arrive down the world path. The chainsaw's world
        /// contact filters its candidates through the same guard (#531).
        /// </summary>
        internal static bool IsImpactSurface(Collider collider)
        {
            if (collider == null)
                return false;

            // A collider's classification is stable for its lifetime, and sustained automatic fire
            // hits the SAME wall collider 12.5 times a second — three GetComponentInParent walks
            // per hit re-derived an answer that never changes (#180). Cached per collider; the cap
            // flush and the round-end clear in StopAll bound staleness and destroyed-collider keys.
            bool known = SurfaceColliderCache.TryGetValue(collider, out ColliderTraits traits);
            if ((traits & ColliderTraits.SurfaceResolved) != 0)
                return (traits & ColliderTraits.Surface) != 0;

            bool isSurface = collider.GetComponentInParent<PlayerControllerB>() == null
                && collider.GetComponentInParent<EnemyAICollisionDetect>() == null
                && collider.GetComponentInParent<GrabbableObject>() == null;

            traits |= ColliderTraits.SurfaceResolved | (isSurface ? ColliderTraits.Surface : ColliderTraits.None);
            StoreTraits(collider, traits, known);
            return isSurface;
        }

        /// <summary><see cref="ImpactMaterialCatalog.IsMetalHazard"/> (two parent walks) through the
        /// same per-collider cache as <see cref="IsImpactSurface"/> (#680 K).</summary>
        private static bool IsMetalHazardCached(Collider collider)
        {
            if (collider == null)
                return false;

            bool known = SurfaceColliderCache.TryGetValue(collider, out ColliderTraits traits);
            if ((traits & ColliderTraits.MetalHazardResolved) != 0)
                return (traits & ColliderTraits.MetalHazard) != 0;

            bool metalHazard = ImpactMaterialCatalog.IsMetalHazard(collider);
            traits |= ColliderTraits.MetalHazardResolved | (metalHazard ? ColliderTraits.MetalHazard : ColliderTraits.None);
            StoreTraits(collider, traits, known);
            return metalHazard;
        }

        /// <summary>The cached "is this collider a static world anchor" answer for a melee mark
        /// (#722), through the same per-collider cache as <see cref="IsImpactSurface"/>. False when
        /// the collider has not been asked yet.</summary>
        internal static bool TryGetCachedAnchor(Collider collider, out bool isStaticAnchor)
        {
            isStaticAnchor = false;
            if (collider == null || !SurfaceColliderCache.TryGetValue(collider, out ColliderTraits traits)
                || (traits & ColliderTraits.AnchorResolved) == 0)
                return false;

            isStaticAnchor = (traits & ColliderTraits.StaticAnchor) != 0;
            return true;
        }

        /// <summary>Remember <see cref="TryGetCachedAnchor"/>'s answer for a collider.</summary>
        internal static void StoreAnchor(Collider collider, bool isStaticAnchor)
        {
            if (collider == null)
                return;

            bool known = SurfaceColliderCache.TryGetValue(collider, out ColliderTraits traits);
            traits |= ColliderTraits.AnchorResolved | (isStaticAnchor ? ColliderTraits.StaticAnchor : ColliderTraits.None);
            StoreTraits(collider, traits, known);
        }

        private static void StoreTraits(Collider collider, ColliderTraits traits, bool known)
        {
            if (!known && SurfaceColliderCache.Count >= SurfaceColliderCacheCap)
                SurfaceColliderCache.Clear();
            SurfaceColliderCache[collider] = traits;
        }

        /// <summary>What the per-collider cache knows about one collider. Each answer has its own
        /// "resolved" bit, so a collider asked only one question never reads as a "no" to the other.</summary>
        [System.Flags]
        private enum ColliderTraits : byte
        {
            None = 0,
            SurfaceResolved = 1 << 0,
            Surface = 1 << 1,
            MetalHazardResolved = 1 << 2,
            MetalHazard = 1 << 3,
            AnchorResolved = 1 << 4,
            StaticAnchor = 1 << 5,
        }

        /// <summary>Per-collider result cache for <see cref="IsImpactSurface"/> and the metal-hazard
        /// override in <see cref="WorldFamilyFor"/>. Keyed on the collider reference; cleared
        /// wholesale at the cap and on round/disconnect teardown.</summary>
        private static readonly Dictionary<Collider, ColliderTraits> SurfaceColliderCache =
            new Dictionary<Collider, ColliderTraits>(64);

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
                return;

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
            Quaternion orientation)
        {
            if (Cache.TryRent(prefabName, out VfxInstanceCache.Entry burst))
            {
                burst.Instance.transform.SetPositionAndRotation(origin, orientation);
                return burst;
            }

            return CreateBurst(prefabName, prefab, origin, orientation, stagingParent: null);
        }

        /// <summary>Clone one burst hierarchy and tame its collision. The fire path never passes a
        /// parent, so its clone stays byte-identical; only the round-start prewarm stages the clone
        /// under an inactive root (#385).</summary>
        private static VfxInstanceCache.Entry CreateBurst(
            string prefabName,
            GameObject prefab,
            Vector3 origin,
            Quaternion orientation,
            Transform stagingParent)
        {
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

        /// <summary>Round-start banked copies of each concrete variant (#680 K): concrete is the
        /// Default family, so it takes most hits.</summary>
        private const int PrewarmPerDefaultVariant = 6;

        /// <summary>Round-start banked copies of each metal and wood variant (#680 K).</summary>
        private const int PrewarmPerOtherVariant = 3;

        /// <summary>The burst cache's <see cref="VfxInstanceCache.Epoch"/>: moves on every
        /// <see cref="StopAll"/>, which ends a prewarm that is still spreading over frames.</summary>
        internal static int PrewarmEpoch => Cache.Epoch;

        /// <summary>
        /// Clone and bank ONE more burst toward the round-start working set (#385, #680 K), or
        /// return false when the set is complete or the pool is full: the concrete, metal and wood
        /// families, which between them cover every world surface and the creature route (a robot
        /// draws the metal burst). <see cref="PrewarmPerDefaultVariant"/> of each concrete variant
        /// and <see cref="PrewarmPerOtherVariant"/> of each metal and wood one: 2x6 + 3 + 2x3 = 21
        /// under the pooled cap of <see cref="MaxPooledInstances"/>, which
        /// <see cref="VfxInstanceCache.PoolHasRoom"/> enforces regardless. Clones are created under
        /// the inactive <paramref name="stagingParent"/> and deactivated before the cache banks
        /// them, so nothing plays, draws or runs a collision query. Already-banked instances count,
        /// so a second run in one round only tops up. <see cref="WeaponVfxPrewarm"/> paces the calls
        /// over frames.
        /// </summary>
        internal static bool PrewarmNext(Transform stagingParent)
        {
            if (!Cache.PoolHasRoom)
                return false;

            return PrewarmFamilyNext(DefaultFamily, PrewarmPerDefaultVariant, stagingParent)
                || PrewarmFamilyNext(MetalFamily, PrewarmPerOtherVariant, stagingParent)
                || PrewarmFamilyNext(WoodFamily, PrewarmPerOtherVariant, stagingParent);
        }

        private static bool PrewarmFamilyNext(string[] family, int perVariant, Transform stagingParent)
        {
            for (int i = 0; i < family.Length; i++)
            {
                string prefabName = family[i];
                if (Cache.PooledCount(prefabName) >= perVariant)
                    continue;

                GameObject prefab = WeaponVfxRuntimeAssets.LoadPrefab(prefabName);
                if (prefab == null)
                    continue;

                VfxInstanceCache.Entry burst =
                    CreateBurst(prefabName, prefab, Vector3.zero, Quaternion.identity, stagingParent);
                // Inactive before the cache unparents it from the inactive staging root.
                burst.Instance.SetActive(false);
                Cache.Bank(burst);
                return true;
            }

            return false;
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
