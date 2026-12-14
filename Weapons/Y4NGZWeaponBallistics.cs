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
        ///
        /// An enemy close enough that the sweep STARTS inside it is reported at distance 0 with no
        /// usable point, and is resolved against <see cref="EnemyTubeHits"/> instead (#660).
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

        /// <summary>Pass-1 verdicts, one per <see cref="EnemyHits"/> slot, for
        /// <see cref="EnemyHitSelection.Choose"/> (#660).</summary>
        private static readonly EnemyHitSelection.Candidate[] EnemyCandidates =
            new EnemyHitSelection.Candidate[EnemyHits.Length];

        /// <summary>Where each valid candidate is struck and what takes its force, parallel to
        /// <see cref="EnemyCandidates"/>; read only at the index <c>Choose</c> returns.</summary>
        private static readonly EnemyCandidateTarget[] EnemyCandidateTargets =
            new EnemyCandidateTarget[EnemyHits.Length];

        /// <summary>
        /// The forward tube a start-inside collider must lie in to count (#660): the enemy colliders
        /// overlapping a capsule of the cast radius from the muzzle to the pellet's reach. Filled
        /// at most once per pellet segment, and only when the sweep reported a start-inside hit.
        /// </summary>
        private static readonly Collider[] EnemyTubeHits = new Collider[16];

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
        /// Fractional enemy force owed per creature (#675), shared by every weapon that sets
        /// <see cref="WeaponConfig.EnemyForce"/>: the X18's half a shovel blow per round alternates
        /// 0, 1 on each creature on its own. Host only (clients never apply enemy damage). Pruned of
        /// dead and destroyed creatures before each use, forgotten when a hit kills, cleared at round
        /// start and on disconnect (<see cref="ResetEnemyForceCarry"/>).
        /// </summary>
        private static readonly EnemyForceCarry<UnityEngine.Object> FractionalForceCarry =
            new EnemyForceCarry<UnityEngine.Object>();

        private static readonly System.Predicate<UnityEngine.Object> EnemyGoneCheck = IsEnemyGone;

        /// <summary>One creature's pellets in the shot being resolved on a capped weapon (#675).</summary>
        private struct ShotForceEntry
        {
            public UnityEngine.Object Key;
            public EnemyAICollisionDetect Detect;
            public IHittable Hittable;
            public Vector3 Direction;
            public int Sum;
            public float Nearest;
        }

        /// <summary>Per-creature pellet force of the shot in flight, reused so a shot allocates nothing;
        /// filled by <see cref="RecordShotForce"/>, drained by <see cref="FlushShotForce"/>.</summary>
        private static readonly List<ShotForceEntry> ShotForceThisShot = new List<ShotForceEntry>(8);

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
        ///
        /// <b>Shot redirects (#543).</b> A redirect has no collider, so a pellet whose world ray
        /// reaches a live entry is carried out of its linked exit with the range it has left, at
        /// most <see cref="IShotRedirectProvider.MaxRedirects"/> times. Every peer follows its own
        /// provider's chain, so the authority split above is untouched: enemies before and after a
        /// redirect take host damage, a player beyond one takes victim-local damage.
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
            ShotForceThisShot.Clear();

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

            float spreadDegrees = Mathf.Max(0f, effectiveSpreadDegrees);

            // One lookup per shot: with no live redirect anywhere every pellet below takes the
            // plain casts.
            IShotRedirectProvider redirects = ExternalWeapons.LiveShotRedirect;
            ShotRedirect first = default;
            bool hasFirstRedirect = false;
            int shotSegments = 1;

            for (int i = 0; i < pellets; i++)
            {
                Vector3 direction = ApplySpread(forward, spreadDegrees, seed, i);

                // A pellet that enters a redirect carries on out of its linked exit, so it is
                // traced in segments: segment 0 from the muzzle, one more per redirect. Only where it
                // finally stops is reported, so the wall an entry sits on takes no impact.
                Vector3 segOrigin = origin;
                Vector3 segDir = direction;
                float travelled = 0f;
                float remaining = range;
                int n = 0;

                while (true)
                {
                    bool rayHit = Physics.Raycast(segOrigin, segDir, out RaycastHit hit, remaining, worldMask,
                        QueryTriggerInteraction.Ignore);

                    // Pass-through guard, required by the camera-authoritative origin. The ray starts
                    // AT the camera, so whenever the player's head is clipping geometry — a doorframe,
                    // a railing, a stair nose — the origin is inside that collider and physics answers
                    // with a hit at ~0 m. That would put every impact burst on the inside of the
                    // player's own face, closer than the 0.05 m near clip can even draw; treat it as
                    // the pellet passing through instead. Segment 0 only: a later segment starts just
                    // off the redirect's exit, so a close hit there is real, such as a blocked exit.
                    bool hitWorld = rayHit && (n > 0 || hit.distance >= MinimumImpactDistance);

                    // The pellet enters a redirect ahead of it unless something in front of the
                    // entry stops it first; the wall the entry sits on never does.
                    ShotRedirect redirect = default;
                    bool throughRedirect = redirects != null
                        && n < redirects.MaxRedirects
                        && redirects.TryRedirect(segOrigin, segDir, remaining, rayHit, hit.point, hit.distance, out redirect);

                    // How far this segment actually got. Enemy resolution is bounded by it, so nothing
                    // takes damage through the wall the round stopped at (#116) or behind the redirect
                    // it went into. Never beyond enemyRange in total, which is the full range unless
                    // the host refused Long Barrel.
                    float segmentEnd = throughRedirect ? redirect.Consumed : (hitWorld ? hit.distance : remaining);
                    float reach = Mathf.Min(segmentEnd, enemyRange - travelled);

                    if (WeaponHitResolutionDiagnostics.Enabled)
                    {
                        WeaponHitResolutionDiagnostics.Segment(
                            config.Id, seed, i, n, applyEnemyDamage, firedBy, segOrigin, segDir,
                            rayHit, hitWorld, hit, segmentEnd, reach);
                    }

                    EnemyPelletHit enemy = !LegacyEnemySpherecast && reach > 0f
                        ? ResolvePelletEnemies(
                            weapon, config, segOrigin, segDir, reach, travelled, applyEnemyDamage, firedBy,
                            enemyRange, damageMultiplier, silverBullets, seed, i)
                        : default(EnemyPelletHit);

                    if (WeaponHitResolutionDiagnostics.Enabled)
                        WeaponHitResolutionDiagnostics.FlushInventories();

                    // An enemy nearer than the wall or the redirect means the pellet stopped in the
                    // enemy, so the surface impact never happens: WeaponImpactEffects suppresses its
                    // concrete burst on HitEnemy, and the creature blood/spark work (#120, #121) reads
                    // this point and normal instead of re-tracing the shot.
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
                        break;
                    }

                    if (throughRedirect)
                    {
                        if (!hasFirstRedirect)
                        {
                            first = redirect;
                            hasFirstRedirect = true;
                        }
                        travelled += redirect.Consumed;
                        remaining -= redirect.Consumed;
                        segOrigin = redirect.ExitOrigin;
                        segDir = redirect.ExitDirection;
                        n++;
                        continue;
                    }

                    if (hitWorld)
                    {
                        HitsThisShot.Add(new WeaponHit
                        {
                            Point = hit.point,
                            Normal = hit.normal,
                            Collider = hit.collider,
                            Distance = travelled + hit.distance,
                            HitEnemy = false,
                            SurfaceIndex = WeaponSurfaceClassifier.ResolveSurfaceIndex(hit.collider),
                        });
                    }

                    break;
                }

                if (n + 1 > shotSegments)
                    shotSegments = n + 1;
            }

            // Capped weapons (#675): each creature the pellets reached takes ONE hit, the summed force
            // held to its vanilla distance band. Host only: the list is only ever filled where damage
            // applies.
            if (ShotForceThisShot.Count > 0)
                FlushShotForce(config, firedBy, damageMultiplier, silverBullets, seed);

            if (shotSegments > 1)
                redirects.ReportShotThrough(first, config.Id, shotSegments);

            ResolveLocalPlayerDamage(config, origin, forward, firedBy, redirects, range);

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
        ///
        /// <b>Through redirects (#543).</b> When the muzzle check misses and the shot's un-spread axis
        /// enters a redirect (the pellet rule, over <paramref name="range"/>), the same check runs
        /// again from each exit, at most <see cref="IShotRedirectProvider.MaxRedirects"/> times, with the
        /// distance already travelled counted towards range and falloff. The first segment that
        /// reaches the player damages them, so a shot never damages them twice. Nothing is traced
        /// unless this client has a victim candidate and a redirect is live.
        /// </summary>
        private static void ResolveLocalPlayerDamage(
            WeaponConfig config,
            Vector3 origin,
            Vector3 forward,
            PlayerControllerB firedBy,
            IShotRedirectProvider redirects,
            float range)
        {
            PlayerControllerB localPlayer = GameNetworkManager.Instance?.localPlayerController;
            if (localPlayer == null || localPlayer.isPlayerDead || localPlayer.playerCollider == null)
                return;

            // The shooter does not shoot itself.
            if (firedBy != null && firedBy == localPlayer)
                return;

            if (TryDamageLocalPlayer(config, localPlayer, origin, forward, 0f) || redirects == null)
                return;

            int worldMask = WorldMask;
            Vector3 segOrigin = origin;
            Vector3 segDir = forward;
            float travelled = 0f;
            float remaining = range;
            for (int n = 0; n < redirects.MaxRedirects; n++)
            {
                bool rayHit = Physics.Raycast(segOrigin, segDir, out RaycastHit hit, remaining, worldMask,
                    QueryTriggerInteraction.Ignore);
                if (!redirects.TryRedirect(segOrigin, segDir, remaining, rayHit, hit.point, hit.distance,
                        out ShotRedirect redirect))
                    return;

                travelled += redirect.Consumed;
                remaining -= redirect.Consumed;
                segOrigin = redirect.ExitOrigin;
                segDir = redirect.ExitDirection;
                if (TryDamageLocalPlayer(config, localPlayer, segOrigin, segDir, travelled))
                    return;
            }
        }

        /// <summary>
        /// One friendly-fire check from <paramref name="origin"/> along <paramref name="direction"/>,
        /// <paramref name="travelled"/> metres into the shot. True when the shot reached the local
        /// player, which ends the search: a shot damages its victim at most once.
        /// </summary>
        private static bool TryDamageLocalPlayer(
            WeaponConfig config, PlayerControllerB localPlayer, Vector3 origin, Vector3 direction, float travelled)
        {
            Vector3 closest = localPlayer.playerCollider.ClosestPoint(origin);
            Vector3 toPlayer = closest - origin;
            float distance = travelled + toPlayer.magnitude;
            if (distance > config.MaxRangeMeters)
                return false;

            if (Vector3.Angle(direction, toPlayer) > 30f)
                return false;

            if (Physics.Linecast(origin, closest, WorldMask, QueryTriggerInteraction.Ignore))
                return false;

            // Braced Riot Shield blocks frontal Better Armory gunfire cleanly with ricochet & knockback.
            if (RiotShieldDriver.TryIntersectBracedBarrier(
                origin, direction, toPlayer.magnitude + 0.5f, null,
                out Vector3 shieldHitPt, out _, out _, out RiotShieldDriver shieldDriver)
                && shieldDriver != null && shieldDriver.Weapon?.playerHeldBy == localPlayer)
            {
                shieldDriver.ApplyLocalBlockResponse(RiotShieldImpactKind.Projectile, shieldHitPt, direction, DamageAtDistance(config, distance));
                return true;
            }

            int damage = DamageAtDistance(config, distance);
            if (damage <= 0)
                return false;

            // Late Game Upgrades Bullet Resistance (#435), once for this shot, on the victim's own
            // client, which is the only one that knows its rank. This is the ballistics hit path, so
            // the flamethrower never reaches it; vanilla shotguns and turrets keep LGU's own
            // reduction, since nothing here patches DamagePlayer.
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
                    direction * 30f);
            }

            ApplyShotFeedback(distance);
            return true;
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

        /// <summary>The enemy collider a single pellet stopped in: the nearest damageable one it
        /// reached, else the nearest cosmetic-only one (#660). Since #288 that is also the ONLY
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

        /// <summary>What pass 1 resolved for one valid enemy candidate (#660): where it is struck —
        /// for a start-inside one the resolved point, not the sweep's — and the components pass 2
        /// reuses without a second lookup.</summary>
        private struct EnemyCandidateTarget
        {
            public Vector3 Point;
            public Vector3 Normal;
            public EnemyAICollisionDetect Detect;
            public IHittable Hittable;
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
        /// <b>Damageable first (#660).</b> The pellet stops in the nearest candidate that can take
        /// the hit, and only when none can does it stop in the nearest one that cannot. A candidate
        /// is cosmetic-only when it has no <c>IHittable</c>, or its <c>EnemyAICollisionDetect</c> is
        /// grounded-only (vanilla's <c>IHittable.Hit</c> refuses there without touching the enemy) or
        /// has no <c>mainScript</c>. Ranking by distance alone let such a collider in front of a live
        /// hitbox take the pellet: the burst drew and <c>Hit</c> did nothing. A cosmetic-only
        /// candidate still stops the pellet for the blood/spark burst when nothing damageable was
        /// reached, and never takes <c>Hit</c>. Death is deliberately not a ranking input: on the
        /// host an earlier pellet can kill the front creature mid-shot while a non-host shooter still
        /// ranks it alive, so their bursts and the host's damage would part ways. It is still one
        /// creature per pellet, because the ranking returns one index:
        /// <see cref="EnemyHitSelection.Choose"/>, kept Unity-free so
        /// <c>verification/EnemyHitSelectionChecks</c> can hold it.
        ///
        /// <b>A sweep that starts inside a collider (#660).</b> Physics reports that collider at
        /// distance 0 with its point at the world origin. Vanilla treats it as a non-hit, and so did
        /// this method, which dropped exactly the creature pressed against the muzzle — the one the
        /// back-off sphere starts inside. It now counts only when its resolved point lies ahead of
        /// the camera and the collider lies in the forward tube (<see cref="EnemyTubeHits"/>), a
        /// capsule of the cast radius from the muzzle out to <paramref name="reach"/>; one that only
        /// overlaps the back-off behind the camera still skips. The point is the collider's exact
        /// closest to a probe one radius ahead of the muzzle, facing back along the pellet; a
        /// collider with no exact closest point (anything but a box, sphere, capsule or convex mesh)
        /// never counts, because an approximate point need not lie on the collider at all. The
        /// forward test is separate from the tube because a reach shorter than the radius pulls the
        /// tube's near cap back past the camera. When the tube overlap fills its buffer, a collider
        /// missing from it counts if its point is ahead and within the tube's near sphere. An
        /// accepted one faces the same holder and occlusion tests as any other candidate;
        /// <see cref="EnemyHitSelection.AcceptStartInside"/> holds the decision.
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
        ///
        /// <b>Redirected segments (#543).</b> A pellet that went through a redirect resolves each segment
        /// from that segment's own <paramref name="origin"/> and <paramref name="direction"/>, so
        /// the back-off and the occlusion linecast are relative to where the segment starts; a
        /// back-off sphere reaching behind the exit wall is refused by that linecast.
        /// <paramref name="travelled"/> is how far the pellet came before this segment: it is added
        /// to the reported distance and to the falloff, so a shot through a redirect does not land
        /// as if fresh from the muzzle.
        /// </summary>
        private static EnemyPelletHit ResolvePelletEnemies(
            Y4NGZWeaponBase weapon,
            WeaponConfig config,
            Vector3 origin,
            Vector3 direction,
            float reach,
            float travelled,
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

            // Diagnostic-only (#660): read once so a pellet cannot flip mid-resolution. Nothing below
            // that is gated on it feeds back into selection or damage.
            bool diag = WeaponHitResolutionDiagnostics.Enabled;
            if (diag)
                WeaponHitResolutionDiagnostics.CastHeader(
                    ray.origin, direction, radius, reach + EnemyCastBackoffMeters, count, EnemyHits.Length);

            int worldMask = WorldMask;

            // Where a start-inside collider is struck from, and the near end of the forward tube: one
            // radius ahead of the muzzle, so the tube's near cap stops at the muzzle (#660). A reach
            // shorter than the radius pulls it back past the camera, which is why an accepted point
            // must also lie ahead of the origin. The tube itself is overlapped lazily, at most once,
            // by the first start-inside hit that needs it.
            Vector3 probe = origin + direction * Mathf.Min(radius, reach);
            int tubeCount = -1;

            // Pass 1: judge every hit; EnemyHitSelection.Choose picks the one the pellet stops in.
            // Nothing is damaged in here, because the sweep's results arrive in physics order and the
            // first creature the pellet reached can be at any index.
            for (int i = 0; i < count; i++)
            {
                EnemyCandidates[i] = default;

                Transform hitTransform = EnemyHits[i].transform;
                if (hitTransform == null)
                {
                    if (diag)
                        WeaponHitResolutionDiagnostics.Candidate(i, EnemyHits[i], origin, worldMask, "skip:noTransform");
                    continue;
                }

                EnemyAICollisionDetect detect = ResolveEnemyHitbox(hitTransform, out IHittable hittable);
                if (detect == null)
                {
                    if (diag)
                        WeaponHitResolutionDiagnostics.Candidate(i, EnemyHits[i], origin, worldMask, "skip:noDetect");
                    continue;
                }

                if (weapon != null && weapon.HeldByEnemy != null && weapon.HeldByEnemy == detect.mainScript)
                {
                    if (diag)
                        WeaponHitResolutionDiagnostics.Candidate(i, EnemyHits[i], origin, worldMask, "skip:holder");
                    continue; // an enemy holding the gun does not shoot itself
                }

                // distance 0 means the cast started inside the collider, with the point at the world
                // origin. Vanilla treats that as a non-hit; here it is a point-blank hit only when its
                // exact closest point is ahead of the camera and the collider is in the forward tube,
                // so a creature at the muzzle registers and one only overlapping the back-off behind
                // the camera does not (#660). EnemyHitSelection.AcceptStartInside makes the decision.
                Vector3 point = EnemyHits[i].point;
                Vector3 normal = EnemyHits[i].normal;
                bool startInside = EnemyHits[i].distance == 0f;
                string diagStartInside = "no";
                if (startInside)
                {
                    Collider collider = EnemyHits[i].collider;
                    if (tubeCount < 0)
                    {
                        tubeCount = Physics.OverlapCapsuleNonAlloc(
                            probe,
                            origin + direction * reach,
                            radius,
                            EnemyTubeHits,
                            EnemyMask,
                            QueryTriggerInteraction.Collide);
                    }

                    bool exactPoint = TryClosestPointOn(collider, probe, out point);
                    normal = -direction;
                    float forward = Vector3.Dot(point - origin, direction);
                    bool inTube = InEnemyTube(collider, tubeCount);
                    bool tubeSaturated = tubeCount == EnemyTubeHits.Length;
                    bool accepted = EnemyHitSelection.AcceptStartInside(
                        exactPoint, forward, inTube, tubeSaturated, (point - probe).sqrMagnitude, radius * radius);
                    if (diag)
                    {
                        // "(saturated)" marks the verdicts the near-sphere fallback decided.
                        bool fallback = tubeSaturated && !inTube;
                        diagStartInside = !exactPoint
                            ? "unsupported"
                            : accepted
                                ? (fallback ? "front(saturated)" : "front")
                                : (fallback ? "behind(saturated)" : "behind");
                    }

                    if (!accepted)
                    {
                        if (diag)
                        {
                            // An unsupported collider has no point to report, so the line falls back
                            // to the sweep's own.
                            WeaponHitResolutionDiagnostics.Candidate(
                                i, EnemyHits[i], origin, worldMask,
                                exactPoint ? "skip:startInsideBehind" : "skip:startInsideUnsupported",
                                diagStartInside, exactPoint ? point : (Vector3?)null);
                        }
                        continue;
                    }
                }

                // Kept from the old cast: the sphere's edge can clear a corner its centre-line
                // cannot, and the sweep is now bounded by the pellet's reach rather than a flat
                // 25 m, so this is the second of two guards against damage through geometry. A
                // start-inside candidate is tested at its resolved point like any other.
                if (Physics.Linecast(origin, point, worldMask, QueryTriggerInteraction.Ignore))
                {
                    if (diag)
                    {
                        WeaponHitResolutionDiagnostics.Candidate(
                            i, EnemyHits[i], origin, worldMask, "skip:blocked", diagStartInside, point);
                    }
                    continue;
                }

                EnemyHitCosmeticReason cosmetic = ClassifyHittable(hittable);
                EnemyCandidates[i] = new EnemyHitSelection.Candidate
                {
                    Valid = true,
                    Damageable = cosmetic == EnemyHitCosmeticReason.None,
                    Distance = Vector3.Distance(origin, point),
                };
                EnemyCandidateTargets[i] = new EnemyCandidateTarget
                {
                    Point = point,
                    Normal = normal,
                    Detect = detect,
                    Hittable = hittable,
                };
                if (diag)
                {
                    WeaponHitResolutionDiagnostics.Candidate(
                        i, EnemyHits[i], origin, worldMask, "valid", diagStartInside, point, cosmetic);
                }
            }

            if (diag)
                WeaponHitResolutionDiagnostics.Overlaps(ray.origin, origin, radius, EnemyMask);

            int chosen = EnemyHitSelection.Choose(EnemyCandidates, count);
            if (chosen < 0)
            {
                if (diag)
                    WeaponHitResolutionDiagnostics.Result(-1, default, false, 0f, 0f, 0, null);
                return result;
            }

            bool damageable = EnemyCandidates[chosen].Damageable;
            float nearest = EnemyCandidates[chosen].Distance;
            EnemyCandidateTarget target = EnemyCandidateTargets[chosen];
            EnemyAICollisionDetect chosenDetect = target.Detect;
            result.Hit = true;
            result.Point = target.Point;
            result.Normal = target.Normal;
            result.Collider = EnemyHits[chosen].collider;
            result.Distance = travelled + nearest;

            // Pass 2: the pellet stops in that collider. The cosmetic burst above and the damage
            // below are the same collider by construction (#288); a cosmetic-only one takes no Hit.
            string diagOutcome = null;
            int diagForce = 0;
            if (applyDamage
                && damageable
                && !(chosenDetect.mainScript != null
                    && HitEnemiesThisPellet.Contains(chosenDetect.mainScript)))
            {
                bool fractional = config.EnemyForce.HasValue;
                if (!fractional && IsShotCapped(config))
                {
                    // Capped weapon (#675): this pellet only adds its base force to its creature's
                    // shot total; FlushShotForce lands one capped hit after the pellet loop.
                    int pelletForce = ForceAtDistance(config, result.Distance, falloffRange);
                    RecordShotForce(chosenDetect, target.Hittable, direction, pelletForce, result.Distance);
                    if (chosenDetect.mainScript != null)
                        HitEnemiesThisPellet.Add(chosenDetect.mainScript);
                    if (diag)
                    {
                        diagForce = pelletForce;
                        diagOutcome = "deferred(cap)";
                    }
                }
                else
                {
                    float previousCarry = 0f;
                    int force = fractional
                        ? ConsumeFractionalForce(config.EnemyForce.Value, damageMultiplier, chosenDetect, out previousCarry)
                        : LguFirearmMath.DitherForce(
                            ForceAtDistance(config, result.Distance, falloffRange), damageMultiplier, seed, pelletIndex);
                    // Called exactly once; the return value is captured so the diagnostic can report it.
                    // A fractional weapon calls Hit even for a zero blow: the creature is still alerted
                    // and hears the shot, like a zero melee blow (#675).
                    bool registered = (force > 0 || fractional) // authored "does not damage creatures", not a floor (#286)
                        && target.Hittable.Hit(force, direction, firedBy, playHitSFX: true);
                    if (fractional)
                    {
                        // A rejected hit dealt nothing and alerted nothing: the creature still owes it.
                        if (!registered)
                            FractionalForceCarry.Restore(EnemyForceKey(chosenDetect), previousCarry);
                        ForgetIfDead(chosenDetect);
                    }
                    if (diag)
                    {
                        diagForce = force;
                        diagOutcome = force <= 0 && !fractional ? "force0" : registered ? "Hit=true" : "Hit=false";
                    }

                    if (registered)
                    {
                        HitConfirmNet.ServerConfirmRemoteShooter(firedBy, HitConfirmKind.Gun, force);
                        if (chosenDetect.mainScript != null)
                            HitEnemiesThisPellet.Add(chosenDetect.mainScript);
                        // Only a pellet that registered a hit may kill, as with LGU's own postfix.
                        if (silverBullets)
                            KillWithSilverBullets(chosenDetect.mainScript);
                    }
                }
            }
            else if (diag)
            {
                diagOutcome = !applyDamage
                    ? "notCalled(client)"
                    : !damageable
                        ? "notCalled(cosmetic)"
                        : "notCalled(dedupe)";
            }

            if (diag)
            {
                WeaponHitResolutionDiagnostics.Result(
                    chosen, EnemyHits[chosen], damageable, nearest, result.Distance, diagForce, diagOutcome);
            }

            return result;
        }

        /// <summary>
        /// The hitbox behind one sweep hit: the <c>EnemyAICollisionDetect</c> that names the creature,
        /// and the <c>IHittable</c> that takes the force (null when there is none). Both are looked up
        /// on the hit transform itself, as vanilla's shotgun does. This is the only place that lookup
        /// lives, so a parent/child fallback is a change here and nowhere else.
        /// </summary>
        private static EnemyAICollisionDetect ResolveEnemyHitbox(Transform hitTransform, out IHittable hittable)
        {
            hittable = null;
            EnemyAICollisionDetect detect = hitTransform.GetComponent<EnemyAICollisionDetect>();
            if (detect != null)
                hitTransform.TryGetComponent(out hittable);
            return detect;
        }

        /// <summary>Damageable or cosmetic-only (#660), from what <see cref="ResolveEnemyHitbox"/>
        /// found. The rule itself is <see cref="EnemyHitSelection.Classify"/>, which deliberately
        /// takes nothing the shot itself can change, so the enemy's death is not read here.</summary>
        private static EnemyHitCosmeticReason ClassifyHittable(IHittable hittable)
        {
            if (!(hittable is EnemyAICollisionDetect detect))
            {
                return EnemyHitSelection.Classify(
                    hasHittable: hittable != null,
                    hittableIsDetect: false,
                    onlyCollideWhenGrounded: false,
                    alwaysAllowHitting: false,
                    hasMainScript: false);
            }

            return EnemyHitSelection.Classify(
                hasHittable: true,
                hittableIsDetect: true,
                onlyCollideWhenGrounded: detect.onlyCollideWhenGrounded,
                alwaysAllowHitting: detect.alwaysAllowHitting,
                hasMainScript: detect.mainScript != null);
        }

        /// <summary>Whether <paramref name="collider"/> is among the first <paramref name="tubeCount"/>
        /// entries of <see cref="EnemyTubeHits"/>, by reference.</summary>
        private static bool InEnemyTube(Collider collider, int tubeCount)
        {
            for (int k = 0; k < tubeCount; k++)
            {
                if (ReferenceEquals(EnemyTubeHits[k], collider))
                    return true;
            }

            return false;
        }

        /// <summary>The exact point on <paramref name="collider"/> nearest <paramref name="probe"/>.
        /// <see cref="Collider.ClosestPoint"/> supports only box, sphere, capsule and convex mesh
        /// colliders and logs an error on any other; those return false with no point at all
        /// (<paramref name="point"/> is then meaningless), never an approximation such as the
        /// collider's bounds, which a start-inside hit must not be struck at (#660).</summary>
        private static bool TryClosestPointOn(Collider collider, Vector3 probe, out Vector3 point)
        {
            bool supported = collider is BoxCollider || collider is SphereCollider || collider is CapsuleCollider
                || (collider is MeshCollider mesh && mesh.convex);
            point = supported ? collider.ClosestPoint(probe) : default;
            return supported;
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

        /// <summary>Whether <paramref name="config"/> caps the force one shot lands on one creature (#675).</summary>
        private static bool IsShotCapped(WeaponConfig config) =>
            config.EnemyShotForceCapNear > 0 || config.EnemyShotForceCapMid > 0 || config.EnemyShotForceCapFar > 0;

        /// <summary>A band cap of 0 is "uncapped" in that band.</summary>
        private static int CapOrUncapped(int cap) => cap > 0 ? cap : int.MaxValue;

        /// <summary>What a creature's carry is keyed by: its <c>EnemyAI</c>, else the hitbox itself, so a
        /// creature's several colliders share one fraction.</summary>
        private static UnityEngine.Object EnemyForceKey(EnemyAICollisionDetect detect) =>
            detect.mainScript != null ? (UnityEngine.Object)detect.mainScript : detect;

        /// <summary>A destroyed creature, or one that is dead: its carry has nothing left to owe.</summary>
        private static bool IsEnemyGone(UnityEngine.Object key) =>
            key == null || (key is EnemyAI enemy && enemy.isEnemyDead);

        /// <summary>
        /// Whole force a fractional weapon (<see cref="WeaponConfig.EnemyForce"/>) deals this hit
        /// (#675): the flat force times the host's Hollow Point multiplier joins the creature's carry.
        /// Dead and destroyed creatures are pruned first, so the carry never outlives its creature.
        /// </summary>
        private static int ConsumeFractionalForce(
            float enemyForce, float damageMultiplier, EnemyAICollisionDetect detect, out float previous)
        {
            FractionalForceCarry.Prune(EnemyGoneCheck);
            return FractionalForceCarry.Consume(EnemyForceKey(detect), enemyForce * damageMultiplier, out previous);
        }

        /// <summary>A creature the hit just killed owes nothing more (#675).</summary>
        private static void ForgetIfDead(EnemyAICollisionDetect detect)
        {
            EnemyAI enemy = detect.mainScript;
            if (enemy != null && enemy.isEnemyDead)
                FractionalForceCarry.Forget(enemy);
        }

        /// <summary>Clears every creature's fractional carry (#675). Round start and disconnect, beside
        /// <c>FlamethrowerStreamDriver.ResetEnemyTouches</c>.</summary>
        internal static void ResetEnemyForceCarry() => FractionalForceCarry.Clear();

        /// <summary>Adds one pellet's base force to its creature's entry for this shot (#675).</summary>
        private static void RecordShotForce(
            EnemyAICollisionDetect detect, IHittable hittable, Vector3 direction, int pelletForce, float distance)
        {
            UnityEngine.Object key = EnemyForceKey(detect);
            for (int i = 0; i < ShotForceThisShot.Count; i++)
            {
                ShotForceEntry entry = ShotForceThisShot[i];
                if (entry.Key != key)
                    continue;

                entry.Sum += pelletForce;
                if (distance < entry.Nearest)
                    entry.Nearest = distance;
                ShotForceThisShot[i] = entry;
                return;
            }

            ShotForceThisShot.Add(new ShotForceEntry
            {
                Key = key,
                Detect = detect,
                Hittable = hittable,
                Direction = direction,
                Sum = pelletForce,
                Nearest = distance,
            });
        }

        /// <summary>
        /// Lands each creature's capped force once (#675), host only, after the pellet loop: the pellet
        /// forces summed, held to the vanilla distance band of the nearest pellet, then the Hollow
        /// Point dither. Silver Bullets run on a registered hit, as on the per-pellet path.
        /// </summary>
        private static void FlushShotForce(
            WeaponConfig config, PlayerControllerB firedBy, float damageMultiplier, bool silverBullets, uint seed)
        {
            int near = CapOrUncapped(config.EnemyShotForceCapNear);
            int mid = CapOrUncapped(config.EnemyShotForceCapMid);
            int far = CapOrUncapped(config.EnemyShotForceCapFar);
            bool diag = WeaponHitResolutionDiagnostics.Enabled;
            for (int i = 0; i < ShotForceThisShot.Count; i++)
            {
                ShotForceEntry entry = ShotForceThisShot[i];
                int capped = FirearmEnemyForceRules.CapShotForce(entry.Sum, entry.Nearest, near, mid, far);
                int force = LguFirearmMath.DitherForce(capped, damageMultiplier, seed, i);
                bool registered = force > 0 && entry.Hittable.Hit(force, entry.Direction, firedBy, playHitSFX: true);
                if (diag)
                {
                    Plugin.Log?.LogMessage(
                        $"{WeaponHitResolutionDiagnostics.LogPrefix} FLUSH weapon={config.Id} seed={seed} creature={i} " +
                        $"pelletSum={entry.Sum} nearest={entry.Nearest:F3} cap={capped} force={force} " +
                        $"hit={(force <= 0 ? "force0" : registered ? "Hit=true" : "Hit=false")}");
                }
                if (registered) HitConfirmNet.ServerConfirmRemoteShooter(firedBy, HitConfirmKind.Gun, force);

                if (registered && silverBullets)
                    KillWithSilverBullets(entry.Detect.mainScript);
            }

            ShotForceThisShot.Clear();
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
                // A fractional weapon takes the same per-creature carry as the shot path, and its zero
                // blow still calls Hit (#675); a legacy shot already hits each creature once.
                bool fractional = config.EnemyForce.HasValue;
                // The pellet path never reaches a cosmetic-only hitbox, and vanilla's Hit refuses one
                // without notifying the creature, so a fractional weapon must not spend its carry on it.
                if (fractional && ClassifyHittable(hittable) != EnemyHitCosmeticReason.None)
                    continue;
                float previousCarry = 0f;
                int force = fractional
                    ? ConsumeFractionalForce(config.EnemyForce.Value, damageMultiplier, detect, out previousCarry)
                    : LguFirearmMath.DitherForce(
                        ForceAtDistance(config, distance, range), damageMultiplier, seed, i);
                bool registered = (force > 0 || fractional)
                    && hittable.Hit(force, forward, firedBy, playHitSFX: true);
                if (fractional)
                {
                    // A rejected hit dealt nothing and alerted nothing: the creature still owes it.
                    if (!registered)
                        FractionalForceCarry.Restore(EnemyForceKey(detect), previousCarry);
                    ForgetIfDead(detect);
                }
                if (!registered)
                    continue;
                HitConfirmNet.ServerConfirmRemoteShooter(firedBy, HitConfirmKind.Gun, force);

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
