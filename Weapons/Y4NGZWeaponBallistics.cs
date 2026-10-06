using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// One resolved impact. Carried out of the hit pass so that decals, impact bursts and debris
    /// (gate 4) can be driven from a single trace instead of each system re-tracing the same shot —
    /// the "one shared hit-resolution pass" rule in <c>docs/weapons/README.md</c>.
    /// </summary>
    internal struct WeaponHit
    {
        public Vector3 Point;
        public Vector3 Normal;
        public Collider Collider;
        public float Distance;
        public bool HitEnemy;

        /// <summary>
        /// Index into <c>StartOfRound.footstepSurfaces</c>, or
        /// <see cref="WeaponSurfaceClassifier.UnknownSurface"/> (#118). Resolved here because the
        /// trace already has the collider in hand and the "one shared hit-resolution pass" rule says
        /// no downstream system re-derives what this pass could hand it. Meaningless on an enemy
        /// hit, which carries no surface.
        /// </summary>
        public int SurfaceIndex;
    }

    /// <summary>
    /// Hit resolution for native weapons. Replaces the vanilla <c>ShotgunItem.ShootGun</c> body with
    /// a config-driven equivalent, activating the <see cref="WeaponConfig"/> ballistics fields that
    /// the cloned generation declared and never used.
    ///
    /// <b>Determinism.</b> Every client traces the same rays. The spread pattern comes from a seed
    /// derived from (weapon id, shot id), not from <c>Random</c>, because two clients rolling their
    /// own patterns would disagree about what a shot hit — and with server-authoritative damage that
    /// disagreement shows up as a hit marker with no damage.
    ///
    /// <b>Authority.</b> Enemy damage APPLIES on the server only, but the enemy cast RUNS
    /// everywhere — <see cref="WeaponHit.HitEnemy"/> decides whether a pellet draws a concrete
    /// burst or a blood burst, and that belongs on every machine (#116). Player damage resolves on
    /// the victim's own client, which is how vanilla does it (<c>DamagePlayer(callRPC: true)</c> is
    /// what tells everyone else). Cosmetics resolve everywhere.
    /// </summary>
    internal static class Y4NGZWeaponBallistics
    {
        /// <summary>LC's own mask for "solid world" — the one vanilla's shotgun raycasts against.</summary>
        private static int WorldMask =>
            StartOfRound.Instance != null ? StartOfRound.Instance.collidersAndRoomMaskAndDefault : ~0;

        /// <summary>Enemy layer, as used by vanilla's shotgun spherecast (1 &lt;&lt; 19).</summary>
        private const int EnemyMask = 524288;

        /// <summary>Impacts nearer than this are pass-throughs, not hits. Set to the gameplay
        /// camera's near clip plane (0.05 m, confirmed live), because an effect closer than that
        /// literally cannot be drawn — anything reported inside it is the camera sitting in a
        /// collider, never a real point-blank shot.</summary>
        private const float MinimumImpactDistance = 0.05f;

        /// <summary>
        /// How far behind the muzzle the enemy sweep starts, metres (#116).
        ///
        /// Exists only so an enemy already inside the player's face still registers — at 1 m the
        /// sweep covers the grapple range and nothing else. The value it replaced was <b>10 m</b>,
        /// which gave every shot a ten-metre lever arm that let enemies standing beside and behind
        /// the shooter enter the tube.
        /// </summary>
        private const float EnemyCastBackoffMeters = 1f;

        /// <summary>
        /// Escape hatch for #116, bound to <c>Weapons / Legacy Enemy Spherecast</c>. True restores
        /// the pre-2026-08-02 cast verbatim so a bad verdict costs a config flip rather than a
        /// rebuild and redeploy. Default false.
        /// </summary>
        internal static bool LegacyEnemySpherecast;

        /// <summary>Reused so a sustained-fire weapon does not allocate per shot.</summary>
        private static readonly RaycastHit[] EnemyHits = new RaycastHit[16];
        private static readonly List<WeaponHit> HitsThisShot = new List<WeaponHit>(16);

        /// <summary>
        /// One force application per enemy PER PELLET (#286). This list was <c>HitEnemiesThisShot</c>
        /// and was cleared once per SHOT, which let an enemy take force from only the first pellet of
        /// a pattern to reach it.
        ///
        /// <b>Why that had to go.</b> Under the old <c>Clamp(damage / 20, 1, 5)</c> force conversion
        /// the per-shot dedupe was load-bearing — ten pellets at a clamped force 5 would have been 50
        /// against a 5 HP creature. With enemy damage now authored directly, and the Heavy Shotgun
        /// authored at 1 per pellet, the dedupe was instead what made a shotgun strictly WORSE than a
        /// pistol at point-blank range: both delivered exactly one force application per trigger
        /// pull. Ten pellets in someone's face is now 10 force, which overkills a Bracken on purpose.
        ///
        /// <b>Why it did not go away entirely.</b> The scope moved from the shot to the pellet rather
        /// than being deleted, because a creature is several colliders and the sweep returns one hit
        /// per collider — a Bracken caught side-on answers the same pellet through two or three
        /// <c>EnemyAICollisionDetect</c> children. Without this a pellet's force would be multiplied
        /// by how much of a hitbox happened to be in the sphere, which is not a tuning dial anyone
        /// authored. One pellet, one application, at that pellet's own distance.
        ///
        /// Nothing outside this file ever read the old list. The cosmetic consumers
        /// (<see cref="WeaponImpactEffects"/>, creature blood, the hit marker) are driven by the
        /// returned <see cref="WeaponHit"/> list, which has always carried one entry per pellet.
        /// </summary>
        private static readonly List<EnemyAI> HitEnemiesThisPellet = new List<EnemyAI>(8);

        /// <summary>Ghost Girls this shot has already put down with Silver Bullets (#443). Shot-scoped:
        /// a Heavy Shotgun's ten pellets reach the same girl in the same frame, before her
        /// colliders are gone, and she must be killed once, not once per pellet.</summary>
        private static readonly List<EnemyAI> SilverKillsThisShot = new List<EnemyAI>(2);

        /// <summary>
        /// Resolve one shot on this client. Returns one impact per pellet for cosmetic consumers —
        /// a surface hit, or an enemy hit flagged with <see cref="WeaponHit.HitEnemy"/> when the
        /// pellet reached a creature first (#116), never both. The returned list is reused between
        /// calls and must be consumed before the next shot.
        ///
        /// <paramref name="effectiveSpreadDegrees"/> is the cone the SHOOTER resolved
        /// (<see cref="WeaponAccuracy"/>), handed down rather than recomputed here. This method runs
        /// on every client, and a remote client sampling its own movement state would build a
        /// different pattern than the shooter's — which with server-authoritative damage shows up as
        /// a hit marker with no damage. Same reasoning as the shot seed: agreement comes from
        /// carrying the value, never from re-deriving it.
        ///
        /// <paramref name="lgu"/> is the shooter's Late Game Upgrades modifiers (#443), carried
        /// for the same reason. Long Barrel scales the world ray, the enemy reach and the damage
        /// falloff on every client so cosmetics and host damage agree; friendly fire keeps the
        /// authored range, as LGU leaves the vanilla shotgun's player damage alone. Every
        /// damage-side effect — Hollow Point, Silver Bullets, and Long Barrel's reach and falloff —
        /// also needs the host's own switches; a host that refuses Long Barrel resolves enemy damage
        /// over the authored range while the shot still looks longer.
        /// </summary>
        internal static List<WeaponHit> ResolveShot(
            Y4NGZWeaponBase weapon,
            WeaponConfig config,
            Vector3 origin,
            Vector3 forward,
            uint seed,
            float effectiveSpreadDegrees,
            PlayerControllerB firedBy,
            LguShotModifiers lgu)
        {
            HitsThisShot.Clear();
            SilverKillsThisShot.Clear();

            if (config == null)
                return HitsThisShot;

            int pellets = Mathf.Max(1, config.PelletCount);
            float authoredRange = Mathf.Max(1f, config.MaxRangeMeters);
            float range = LguFirearmMath.ScaleRange(authoredRange, lgu.RangeMultiplier);
            int worldMask = WorldMask;

            // Enemy damage is server business — a client that applied it locally would either
            // double-apply or be ignored. The CAST still runs on every client, because HitEnemy
            // drives cosmetics that belong everywhere; only hittable.Hit is gated (#116).
            bool applyEnemyDamage =
                NetworkManager.Singleton == null || NetworkManager.Singleton.IsServer;

            // The host's veto (#443): its own switches decide whether any shooter's extra damage,
            // extra damage range and Ghost Girl kills land. Read once per shot, and only where damage
            // applies. enemyRange bounds the enemy reach and the falloff; the world ray keeps the
            // carried range so every client draws the same shot.
            float damageMultiplier = 1f;
            bool silverBullets = false;
            float enemyRange = range;
            if (applyEnemyDamage)
            {
                if (lgu.DamageMultiplier != 1f && BetterArmory.LguFirearmBridge.HostAppliesHollowPoint)
                    damageMultiplier = lgu.DamageMultiplier;
                if (lgu.RangeMultiplier != 1f && !BetterArmory.LguFirearmBridge.HostAppliesLongBarrel)
                    enemyRange = authoredRange;
                silverBullets = lgu.SilverBullets && BetterArmory.LguFirearmBridge.HostAppliesSilverBullets();
            }

            // Diagnostic-only (#111). Collapsing the cone puts every pellet on the aim axis, which
            // turns the probe's pass criteria into geometric identities instead of statistics — the
            // shot ray can then be measured directly rather than inferred from a pattern. Read once
            // per shot, so a pellet cannot disagree with its own siblings mid-pattern. It overrides
            // the resolved cone rather than the authored one, so the probe still zeroes a bloomed
            // shot fired on the move.
            float spreadDegrees = WeaponVfxDiagnostics.AimProbeZeroSpread
                ? 0f
                : Mathf.Max(0f, effectiveSpreadDegrees);

            for (int i = 0; i < pellets; i++)
            {
                Vector3 direction = ApplySpread(forward, spreadDegrees, seed, i);

                bool rayHit = Physics.Raycast(origin, direction, out RaycastHit hit, range, worldMask,
                    QueryTriggerInteraction.Ignore);

                // Pass-through guard, required by the camera-authoritative origin (#111). The ray
                // now starts AT the camera instead of 45 cm below it, so whenever the player's head
                // is clipping geometry — a doorframe, a railing, a stair nose — the origin is inside
                // that collider and physics answers with a hit at ~0 m. That would put every impact
                // burst on the inside of the player's own face, closer than the 0.05 m near clip can
                // even draw. The old offset hid this by starting the ray somewhere else; treat it as
                // the pellet passing through instead.
                bool hitWorld = rayHit && hit.distance >= MinimumImpactDistance;
                if (rayHit && !hitWorld && WeaponVfxDiagnostics.Once("fire.passthrough"))
                {
                    WeaponVfxDiagnostics.Emit(
                        $"Pellet passed through '{(hit.collider != null ? hit.collider.name : "<none>")}' at " +
                        $"{hit.distance:F3} m — inside the pass-through guard ({MinimumImpactDistance:F2} m), " +
                        "so no impact was registered. Expected when the camera is clipping geometry.");
                }

                // How far this pellet actually got. Enemy resolution is bounded by it, so nothing
                // takes damage through the wall the round stopped at (#116). Never beyond
                // enemyRange, which is the full range unless the host refused Long Barrel.
                float reach = Mathf.Min(hitWorld ? hit.distance : range, enemyRange);

                EnemyPelletHit enemy = LegacyEnemySpherecast
                    ? default(EnemyPelletHit)
                    : ResolvePelletEnemies(
                        weapon, config, origin, direction, reach, applyEnemyDamage, firedBy,
                        enemyRange, damageMultiplier, silverBullets, seed, i);

                // An enemy nearer than the wall means the pellet stopped in the enemy, so the
                // surface impact never happens: WeaponImpactEffects suppresses its concrete burst
                // on HitEnemy, and the creature blood/spark work (#120, #121) reads this point and
                // normal instead of re-tracing the shot.
                if (enemy.Hit)
                {
                    HitsThisShot.Add(new WeaponHit
                    {
                        Point = enemy.Point,
                        Normal = enemy.Normal,
                        Collider = enemy.Collider,
                        Distance = enemy.Distance,
                        HitEnemy = true,
                        SurfaceIndex = WeaponSurfaceClassifier.UnknownSurface,
                    });
                }
                else if (hitWorld)
                {
                    HitsThisShot.Add(new WeaponHit
                    {
                        Point = hit.point,
                        Normal = hit.normal,
                        Collider = hit.collider,
                        Distance = hit.distance,
                        HitEnemy = false,
                        SurfaceIndex = WeaponSurfaceClassifier.ResolveSurfaceIndex(hit.collider),
                    });
                }

                // Pellet 0 carries the aim measurement: it is the shot's own axis, and the rest of
                // the pattern is drawn around it. One bool test per shot when diagnostics are off.
                if (i == 0 && WeaponVfxDiagnostics.Enabled)
                {
                    WeaponVfxDiagnostics.SampleShotAim(
                        origin,
                        direction,
                        hitWorld,
                        hit.point,
                        hit.distance,
                        hitWorld ? hit.collider : null,
                        config.Id,
                        spreadDegrees,
                        firedBy);
                }
            }

            ResolveLocalPlayerDamage(config, origin, forward, firedBy);

            if (LegacyEnemySpherecast && applyEnemyDamage)
                ResolveEnemyDamageLegacy(
                    weapon, config, origin, forward, enemyRange, firedBy, damageMultiplier, silverBullets, seed);

            return HitsThisShot;
        }

        /// <summary>
        /// Deterministic cone spread. Uses a cheap integer hash of (seed, pellet index) rather than
        /// <c>Random</c> so the pattern is reproducible on every machine without transmitting it,
        /// and identical for a client that receives the shot late.
        /// </summary>
        private static Vector3 ApplySpread(Vector3 forward, float spreadDegrees, uint seed, int pelletIndex)
        {
            if (spreadDegrees <= 0f)
                return forward.normalized;

            uint h = Hash(seed, (uint)pelletIndex);
            // Two independent unit values out of one hash.
            float angle01 = (h & 0xFFFFu) / 65535f;
            float radius01 = ((h >> 16) & 0xFFFFu) / 65535f;

            float theta = angle01 * Mathf.PI * 2f;
            // sqrt keeps the pattern area-uniform rather than clustered at the centre.
            float spread = Mathf.Sqrt(radius01) * spreadDegrees;

            Vector3 axis = forward.normalized;
            Vector3 reference = Mathf.Abs(Vector3.Dot(axis, Vector3.up)) > 0.95f ? Vector3.right : Vector3.up;
            Vector3 right = Vector3.Normalize(Vector3.Cross(reference, axis));
            Vector3 up = Vector3.Cross(axis, right);

            Vector3 offsetAxis = right * Mathf.Cos(theta) + up * Mathf.Sin(theta);
            return Quaternion.AngleAxis(spread, offsetAxis) * axis;
        }

        private static uint Hash(uint a, uint b)
        {
            unchecked
            {
                uint h = a ^ (b * 0x9E3779B9u);
                h ^= h >> 15;
                h *= 0x2C1B3C6Du;
                h ^= h >> 12;
                h *= 0x297A2D39u;
                h ^= h >> 15;
                return h;
            }
        }

        /// <summary>
        /// Friendly fire on the local player, mirroring vanilla's geometry: in front of the muzzle,
        /// within a 30 degree cone, with line of sight. Damage falls off with distance instead of
        /// vanilla's hardcoded 100/40/20 steps.
        ///
        /// This runs on every client, and each client only ever damages itself — which is exactly
        /// how vanilla's shotgun does it, and why no extra networking is needed here.
        /// </summary>
        private static void ResolveLocalPlayerDamage(
            WeaponConfig config, Vector3 origin, Vector3 forward, PlayerControllerB firedBy)
        {
            PlayerControllerB localPlayer = GameNetworkManager.Instance?.localPlayerController;
            if (localPlayer == null || localPlayer.isPlayerDead || localPlayer.playerCollider == null)
                return;

            // The shooter does not shoot itself.
            if (firedBy != null && firedBy == localPlayer)
                return;

            Vector3 closest = localPlayer.playerCollider.ClosestPoint(origin);
            Vector3 toPlayer = closest - origin;
            float distance = toPlayer.magnitude;
            if (distance > config.MaxRangeMeters)
                return;

            if (Vector3.Angle(forward, toPlayer) > 30f)
                return;

            if (Physics.Linecast(origin, closest, WorldMask, QueryTriggerInteraction.Ignore))
                return;

            int damage = DamageAtDistance(config, distance);
            if (damage <= 0)
                return;

            // Late Game Upgrades Bullet Resistance (#435), once for this shot, on the victim's own
            // client, which is the only one that knows its rank. This is the ballistics hit path, so
            // the flame thrower and the grenade launcher never reach it; vanilla shotguns and turrets
            // keep LGU's own reduction, since nothing here patches DamagePlayer.
            int resisted = BetterArmory.LguFirearmBridge.ResolveIncomingFirearmDamage(damage);
            if (resisted > 0)
            {
                localPlayer.DamagePlayer(
                    resisted,
                    hasDamageSFX: true,
                    callRPC: true,
                    CauseOfDeath.Gunshots,
                    0,
                    fallDamage: false,
                    forward * 30f);
            }

            ApplyShotFeedback(distance);
        }

        /// <summary>Camera shake and ears ringing scale with how close the muzzle was, as vanilla's
        /// do. Purely local feedback for whoever is near the shot.</summary>
        private static void ApplyShotFeedback(float distance)
        {
            if (HUDManager.Instance != null)
                HUDManager.Instance.ShakeCamera(distance < 15f ? ScreenShakeType.Big : ScreenShakeType.Small);

            if (distance < 5f && SoundManager.Instance != null
                && SoundManager.Instance.timeSinceEarsStartedRinging > 16f)
            {
                SoundManager.Instance.earsRingingTimer = 0.8f;
            }
        }

        /// <summary>The nearest enemy a single pellet reached. Since #288 that is also the ONLY
        /// enemy the pellet damages, so this carries both the damage target and the point the
        /// blood/spark burst belongs on — they can no longer disagree.</summary>
        private struct EnemyPelletHit
        {
            public bool Hit;
            public Vector3 Point;
            public Vector3 Normal;
            public Collider Collider;
            public float Distance;
        }

        /// <summary>
        /// Enemy resolution for ONE pellet, along that pellet's own direction (#116).
        ///
        /// <b>What this replaced and why it mattered.</b> Enemy damage used to run once per shot
        /// against the raw aim vector, sweeping a 5 m sphere from 10 m behind the shooter out to
        /// 25 m — a capsule roughly 10 m across and 35 m long, with no angular test anywhere in it.
        /// Every enemy inside took a hit regardless of where the bullet went, so spread reached the
        /// cosmetic raycast and never the damage, and the entire accuracy model (#113) was
        /// decoration as far as anything took damage from it. Aiming did not matter; standing near
        /// things did.
        ///
        /// Three numbers changed: radius 5.0 to <see cref="WeaponConfig.EnemyCastRadiusMeters"/>
        /// (0.30 default), back-off 10.0 to <see cref="EnemyCastBackoffMeters"/>, and the length
        /// from a flat 25 m to how far the pellet actually travelled. <b>This cannot increase any
        /// weapon's damage.</b> Every enemy it resolves was inside the old volume too; it can only
        /// drop hits that were never aimed at, which is the safest shape a change like this has.
        ///
        /// <b>The radius is forgiveness, not a cone.</b> Enemy hitboxes are triggers of varying
        /// generosity and a bare ray down the pellet axis reads in play as "shots pass through the
        /// model". 0.30 m is a margin on an exact ray, and it is per-weapon so a future shotgun
        /// pellet can be granted more slack without touching this file.
        ///
        /// <b>One pellet stops in ONE creature (#288).</b> The sweep is a spherecast, so it returns
        /// everything along the pellet's whole path, and applying force to all of them meant a
        /// point-blank shell into a cluster of four dealt the ENTIRE pattern to each of the four —
        /// pelletCount x force per creature, from one trigger pull. Each pellet now damages only the
        /// nearest creature it reached and stops there. Stacking within the pattern is untouched:
        /// ten pellets on one Bracken are still ten force, because each pellet resolves its own
        /// nearest independently. A cluster now SHARES the pattern instead of each member eating all
        /// of it.
        ///
        /// The same rule applies to a 1-pellet weapon, which is every rifle and pistol here: a round
        /// damages the nearest creature in its path and does not continue through it. That removes
        /// multi-enemy penetration, which was never authored — it was a side effect of the sweep
        /// shape — and it is an accepted behavior change, documented in
        /// <c>docs/weapons/README.md</c>.
        ///
        /// <see cref="Physics.SphereCastNonAlloc"/> does NOT sort its results, so "nearest" is a
        /// min over the valid hits rather than index 0.
        ///
        /// Runs on every client. Only <c>hittable.Hit</c> is server-gated, because
        /// <see cref="WeaponHit.HitEnemy"/> drives cosmetics that belong on every machine.
        ///
        /// <paramref name="falloffRange"/> is the shot's Long Barrel range, which is also what the
        /// damage falloff stretches over. <paramref name="damageMultiplier"/> and
        /// <paramref name="silverBullets"/> are already vetted by the host (#443).
        /// </summary>
        private static EnemyPelletHit ResolvePelletEnemies(
            Y4NGZWeaponBase weapon,
            WeaponConfig config,
            Vector3 origin,
            Vector3 direction,
            float reach,
            bool applyDamage,
            PlayerControllerB firedBy,
            float falloffRange,
            float damageMultiplier,
            bool silverBullets,
            uint seed,
            int pelletIndex)
        {
            var result = default(EnemyPelletHit);

            // Cleared per PELLET, not per shot (#286): the next pellet in the pattern gets to damage
            // the same creature again, but this pellet may not damage it twice through two colliders.
            // Since #288 the nearest-only selection below already guarantees one application per
            // pellet; the list stays cleared here so the invariant survives a future change that
            // reintroduces a second application site, and so the legacy path keeps its own scope.
            HitEnemiesThisPellet.Clear();

            float radius = Mathf.Max(0.01f, config.EnemyCastRadiusMeters);
            var ray = new Ray(origin - direction * EnemyCastBackoffMeters, direction);
            int count = Physics.SphereCastNonAlloc(
                ray,
                radius,
                EnemyHits,
                reach + EnemyCastBackoffMeters,
                EnemyMask,
                QueryTriggerInteraction.Collide);

            int worldMask = WorldMask;
            float nearest = float.MaxValue;
            int nearestIndex = -1;
            EnemyAICollisionDetect nearestDetect = null;

            // Pass 1: pick the nearest VALID enemy hit. Nothing is damaged in here, because the
            // sweep's results arrive in physics order and the first creature the pellet reached can
            // be at any index.
            for (int i = 0; i < count; i++)
            {
                Transform hitTransform = EnemyHits[i].transform;
                if (hitTransform == null)
                    continue;

                EnemyAICollisionDetect detect = hitTransform.GetComponent<EnemyAICollisionDetect>();
                if (detect == null)
                    continue;

                if (weapon != null && weapon.HeldByEnemy != null && weapon.HeldByEnemy == detect.mainScript)
                    continue; // an enemy holding the gun does not shoot itself

                // distance 0 means the cast started inside the collider — vanilla treats that as a
                // non-hit rather than a point-blank hit, and so do we.
                if (EnemyHits[i].distance == 0f)
                    continue;

                // Kept from the old cast: the sphere's edge can clear a corner its centre-line
                // cannot, and the sweep is now bounded by the pellet's reach rather than a flat
                // 25 m, so this is the second of two guards against damage through geometry.
                if (Physics.Linecast(origin, EnemyHits[i].point, worldMask, QueryTriggerInteraction.Ignore))
                    continue;

                float distance = Vector3.Distance(origin, EnemyHits[i].point);
                if (distance >= nearest)
                    continue;

                nearest = distance;
                nearestIndex = i;
                nearestDetect = detect;
            }

            if (nearestIndex < 0)
                return result;

            result.Hit = true;
            result.Point = EnemyHits[nearestIndex].point;
            result.Normal = EnemyHits[nearestIndex].normal;
            result.Collider = EnemyHits[nearestIndex].collider;
            result.Distance = nearest;

            // Pass 2: the pellet stops in that creature. The cosmetic burst above and the damage
            // below are the same collider by construction (#288).
            if (applyDamage
                && EnemyHits[nearestIndex].transform.TryGetComponent(out IHittable hittable)
                && !(nearestDetect.mainScript != null
                    && HitEnemiesThisPellet.Contains(nearestDetect.mainScript)))
            {
                int force = LguFirearmMath.DitherForce(
                    ForceAtDistance(config, nearest, falloffRange), damageMultiplier, seed, pelletIndex);
                if (force > 0 // authored "does not damage creatures", not a floor (#286)
                    && hittable.Hit(force, direction, firedBy, playHitSFX: true))
                {
                    if (nearestDetect.mainScript != null)
                        HitEnemiesThisPellet.Add(nearestDetect.mainScript);
                    // Only a pellet that registered a hit may kill, as with LGU's own postfix.
                    if (silverBullets)
                        KillWithSilverBullets(nearestDetect.mainScript);
                }
            }

            if (result.Hit && WeaponVfxDiagnostics.Once("fire.enemycast"))
            {
                WeaponVfxDiagnostics.Emit(
                    $"Enemy cast (#116) radius={radius:F2}m backoff={EnemyCastBackoffMeters:F2}m " +
                    $"reach={reach:F2}m candidates={count} nearest={result.Distance:F2}m " +
                    $"force={ForceAtDistance(config, result.Distance, falloffRange)} applyDamage={applyDamage} " +
                    $"collider='{(result.Collider != null ? result.Collider.name : "<none>")}'.");
            }

            return result;
        }

        /// <summary>
        /// Silver Bullets (#443), host only: a Ghost Girl hit by a round from a Silver Bullets
        /// owner is put down. This is exactly what LGU's own <c>EnemyAI.HitEnemy</c> postfix does
        /// for the vanilla shotgun, but that postfix checks the HOST's ownership, so a client's
        /// upgrade never worked there; the shooter's flag carried on the shot supplies the missing
        /// case.
        ///
        /// Once per girl per shot (<see cref="SilverKillsThisShot"/>), and never on one that is
        /// dead or already despawned — which is also what LGU's postfix leaves behind when the host
        /// owns Silver Bullets and it killed her inside the same hit.
        /// </summary>
        private static void KillWithSilverBullets(EnemyAI enemy)
        {
            if (!(enemy is DressGirlAI) || enemy.isEnemyDead || enemy.enemyType == null)
                return;
            if (enemy.NetworkObject == null || !enemy.NetworkObject.IsSpawned)
                return;
            if (SilverKillsThisShot.Contains(enemy))
                return;

            SilverKillsThisShot.Add(enemy);
            // Flips the shared EnemyType for the session, exactly as LGU's own postfix does.
            if (!enemy.enemyType.canBeDestroyed)
                enemy.enemyType.canBeDestroyed = true;
            enemy.KillEnemy(destroy: true);
        }

        /// <summary>
        /// The pre-2026-08-02 enemy cast, kept verbatim behind
        /// <c>Weapons / Legacy Enemy Spherecast</c> so a bad verdict on #116 costs a config flip
        /// rather than a rebuild. Its docstring used to claim it "keeps vanilla's spherecast shape";
        /// it does not — vanilla caps the sweep at 15 m and this runs to <c>min(range, 25)</c>,
        /// roughly twice vanilla's forward reach. That claim is recorded here as the mistake it was.
        /// </summary>
        private static void ResolveEnemyDamageLegacy(
            Y4NGZWeaponBase weapon,
            WeaponConfig config,
            Vector3 origin,
            Vector3 forward,
            float range,
            PlayerControllerB firedBy,
            float damageMultiplier,
            bool silverBullets,
            uint seed)
        {
            // The legacy path is ONE cast for the whole shot, so its dedupe scope is the shot — which
            // is what this list's per-pellet clear amounts to when there is only one pass (#286). It
            // picks up the new direct force curve automatically through ForceAtDistance.
            HitEnemiesThisPellet.Clear();

            var ray = new Ray(origin - forward * 10f, forward);
            int count = Physics.SphereCastNonAlloc(
                ray, 5f, EnemyHits, Mathf.Min(range, 25f), EnemyMask, QueryTriggerInteraction.Collide);

            int worldMask = WorldMask;
            for (int i = 0; i < count; i++)
            {
                Transform hitTransform = EnemyHits[i].transform;
                if (hitTransform == null)
                    continue;

                EnemyAICollisionDetect detect = hitTransform.GetComponent<EnemyAICollisionDetect>();
                if (detect == null)
                    continue;

                if (weapon != null && weapon.HeldByEnemy != null && weapon.HeldByEnemy == detect.mainScript)
                    continue; // an enemy holding the gun does not shoot itself

                // distance 0 means the cast started inside the collider — vanilla treats that as a
                // non-hit rather than a point-blank hit, and so do we.
                if (EnemyHits[i].distance == 0f)
                    continue;

                if (Physics.Linecast(origin, EnemyHits[i].point, worldMask, QueryTriggerInteraction.Ignore))
                    continue;

                if (!hitTransform.TryGetComponent(out IHittable hittable))
                    continue;

                if (detect.mainScript != null && HitEnemiesThisPellet.Contains(detect.mainScript))
                    continue; // one hit per enemy per shot

                float distance = Vector3.Distance(origin, EnemyHits[i].point);
                int force = LguFirearmMath.DitherForce(
                    ForceAtDistance(config, distance, range), damageMultiplier, seed, i);
                if (force <= 0 || !hittable.Hit(force, forward, firedBy, playHitSFX: true))
                    continue;

                if (detect.mainScript != null)
                    HitEnemiesThisPellet.Add(detect.mainScript);
                if (silverBullets)
                    KillWithSilverBullets(detect.mainScript);
            }
        }

        /// <summary>
        /// Friendly-fire damage in player HP: linear falloff from
        /// <see cref="WeaponConfig.PlayerDamageClose"/> at the muzzle to
        /// <see cref="WeaponConfig.PlayerDamageFar"/> at max range. PLAYERS ONLY — enemies are
        /// resolved by <see cref="ForceAtDistance"/> against a completely separate curve (#286).
        /// </summary>
        private static int DamageAtDistance(WeaponConfig config, float distance)
        {
            float t = Mathf.Clamp01(distance / Mathf.Max(1f, config.MaxRangeMeters));
            return Mathf.RoundToInt(Mathf.Lerp(config.PlayerDamageClose, config.PlayerDamageFar, t));
        }

        /// <summary>
        /// Enemy damage in vanilla force units: linear falloff from
        /// <see cref="WeaponConfig.EnemyDamageClose"/> at the muzzle to
        /// <see cref="WeaponConfig.EnemyDamageFar"/> at <paramref name="falloffRange"/>, applied
        /// VERBATIM. The falloff range is the authored max range, stretched by Long Barrel
        /// (#443).
        ///
        /// <b>What this replaced (#286).</b> This used to be
        /// <c>Clamp(RoundToInt(playerDamage / 20f), 1, 5)</c> — a conversion off the player curve
        /// that collapsed every weapon in the catalogue onto three distinct values, and whose clamp
        /// meant no config edit could ever move an enemy number outside [1, 5]. There is no
        /// conversion left: the config authors force directly, in the unit
        /// <c>IHittable.Hit</c> already speaks.
        ///
        /// <b>Only a floor of zero.</b> No upper clamp — a weapon may legitimately be authored above
        /// 5 — and a resolved zero is honoured rather than raised to 1: the caller skips the hit,
        /// which is the explicit config choice "this does not damage creatures" and no longer an
        /// accidental floor.
        /// </summary>
        private static int ForceAtDistance(WeaponConfig config, float distance, float falloffRange)
        {
            float t = Mathf.Clamp01(distance / Mathf.Max(1f, falloffRange));
            return Mathf.Max(0,
                Mathf.RoundToInt(Mathf.Lerp(config.EnemyDamageClose, config.EnemyDamageFar, t)));
        }
    }
}
