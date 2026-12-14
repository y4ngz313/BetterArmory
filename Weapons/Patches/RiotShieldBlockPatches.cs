using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons.Patches
{
    /// <summary>
    /// Harmony interception for the Riot Shield:
    ///   1. <see cref="PlayerControllerB.DamagePlayer"/> Prefix, on the victim's own client only:
    ///      negates frontal blockable melee, turret, gunshot, shotgun and blast damage on a braced
    ///      shield bearer (returns false; never calls DamagePlayer(0)), applying knockback
    ///      pushback, stamina drain, sparks &amp; SFX.
    ///      Flanking, non-physical damage, Ghost Girl, Earth Leviathan and Forest Giant eat bypass.
    ///   2. Blasts: <see cref="Landmine.SpawnExplosion"/>, which damages or kills only the local player,
    ///      calls KillPlayer and DamagePlayer through the shield with the explosion origin. A braced
    ///      bearer whose shield took the blast is neither damaged nor killed, and no patch on those
    ///      methods sees the blast; the bearer gets one block response per explosion.
    ///   3. Frontal lethal-grab interception in FlowermanAI (Bracken) and MouthDogAI (Eyeless Dog)
    ///      <c>OnCollideWithPlayer</c>, on the victim's own client before the creature sets any
    ///      kill-animation state or sends its kill RPC, so a frontal lunge pushes the bearer back.
    ///   4. Round/disconnect lifecycle cleanup.
    /// </summary>
    [HarmonyPatch]
    internal static class RiotShieldBlockPatches
    {
        private static readonly Collider[] NearbyEnemyBuf = new Collider[24];
        private const int EnemyMask = 1 << 19;

        /// <summary>When each creature's grab was last answered with a shield response. A creature
        /// that keeps touching the braced shield stays blocked every frame but gets one response
        /// per <see cref="GrabBlockResponseSeconds"/>.</summary>
        private static readonly Dictionary<EnemyAI, float> LastGrabBlock = new Dictionary<EnemyAI, float>();
        private const float GrabBlockResponseSeconds = 0.75f;

        private static readonly MethodInfo VanillaKillPlayer = AccessTools.Method(
            typeof(PlayerControllerB), nameof(PlayerControllerB.KillPlayer),
            new[] { typeof(Vector3), typeof(bool), typeof(CauseOfDeath), typeof(int), typeof(Vector3), typeof(bool) });
        private static readonly MethodInfo VanillaDamagePlayer = AccessTools.Method(
            typeof(PlayerControllerB), nameof(PlayerControllerB.DamagePlayer),
            new[] { typeof(int), typeof(bool), typeof(bool), typeof(CauseOfDeath), typeof(int), typeof(bool), typeof(Vector3) });

        /// <summary>Set once the explosion being resolved was blocked: the bearer's push right after
        /// the block, which the finalizer puts back over vanilla's blast throw.</summary>
        private static Vector3? _blockedBlastForce;
        /// <summary>True while a blast the shield let through reaches DamagePlayer, so the frontal
        /// damage block does not judge it again.</summary>
        private static bool _passingBlast;

        /// <summary>Routes SpawnExplosion's KillPlayer and DamagePlayer of the local player through
        /// <see cref="ExplosionKillPlayer"/> and <see cref="ExplosionDamagePlayer"/>, appending the
        /// explosion origin (argument 0) to each call.</summary>
        [HarmonyPatch(typeof(Landmine), nameof(Landmine.SpawnExplosion))]
        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> SpawnExplosion_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            MethodInfo killHook = AccessTools.Method(typeof(RiotShieldBlockPatches), nameof(ExplosionKillPlayer));
            MethodInfo damageHook = AccessTools.Method(typeof(RiotShieldBlockPatches), nameof(ExplosionDamagePlayer));
            int routed = 0;
            for (int i = 0; i < code.Count; i++)
            {
                CodeInstruction call = code[i];
                if ((call.opcode != OpCodes.Call && call.opcode != OpCodes.Callvirt) || !(call.operand is MethodInfo method))
                    continue;
                MethodInfo hook = method == VanillaKillPlayer ? killHook : method == VanillaDamagePlayer ? damageHook : null;
                if (hook == null)
                    continue;
                var origin = new CodeInstruction(OpCodes.Ldarg_0);
                origin.labels.AddRange(call.labels);
                call.labels.Clear();
                call.opcode = OpCodes.Call;
                call.operand = hook;
                code.Insert(i, origin);
                i++;
                routed++;
            }

            if (routed != 2)
                Plugin.Log?.LogWarning($"[RiotShield] Landmine.SpawnExplosion: routed {routed} of 2 player blast calls; a braced shield may not stop blasts.");
            return code;
        }

        private static void ExplosionKillPlayer(
            PlayerControllerB player, Vector3 bodyVelocity, bool spawnBody, CauseOfDeath causeOfDeath,
            int deathAnimation, Vector3 positionOffset, bool setOverrideDropItems, Vector3 explosionPosition)
        {
            if (!ShieldTakesBlast(player, explosionPosition))
                player.KillPlayer(bodyVelocity, spawnBody, causeOfDeath, deathAnimation, positionOffset, setOverrideDropItems);
        }

        private static void ExplosionDamagePlayer(
            PlayerControllerB player, int damageNumber, bool hasDamageSFX, bool callRPC, CauseOfDeath causeOfDeath,
            int deathAnimation, bool fallDamage, Vector3 force, Vector3 explosionPosition)
        {
            if (ShieldTakesBlast(player, explosionPosition))
                return;
            _passingBlast = true;
            try
            {
                player.DamagePlayer(damageNumber, hasDamageSFX, callRPC, causeOfDeath, deathAnimation, fallDamage, force);
            }
            finally
            {
                _passingBlast = false;
            }
        }

        /// <summary>
        /// Whether the local bearer's braced shield takes this explosion, on the bearer's own client:
        /// the round the server just stopped on the plate (whose block response already played), or
        /// a blast the plate faces (<see cref="RiotShieldRules.ShieldStopsBlast"/>), answered here
        /// with the block response. Vanilla resolves the local player once per explosion, so one blast
        /// gives one response.
        /// </summary>
        private static bool ShieldTakesBlast(PlayerControllerB player, Vector3 explosionPosition)
        {
            try
            {
                if (player == null || !player.IsOwner || player.isPlayerDead || !player.AllowPlayerDeath())
                    return false;
                RiotShieldDriver shield = RiotShieldDriver.FindBracedForPlayer(player);
                if (shield == null)
                    return false;
                if (!shield.TryTakeBlockedProjectileBlast(explosionPosition))
                {
                    Vector3 toBlast = explosionPosition - player.transform.position;
                    RiotShieldDriver.GetBarrierPose(player, out Vector3 barrierCenter, out _, out _, out Vector3 hFwd);
                    float halfAngle = RiotShieldRules.ClampBlockHalfAngle(shield.Tuning.BlockHalfAngleDegrees);
                    if (!RiotShieldRules.ShieldStopsBlast(true, hFwd.x, hFwd.z, toBlast.x, toBlast.z, halfAngle))
                        return false;
                    shield.ApplyLocalBlockResponse(RiotShieldImpactKind.Heavy, barrierCenter, -toBlast, 100);
                }
                _blockedBlastForce = player.externalForceAutoFade;
                return true;
            }
            catch
            {
                return false;
            }
        }

        [HarmonyPatch(typeof(Landmine), nameof(Landmine.SpawnExplosion))]
        [HarmonyPrefix]
        private static void SpawnExplosion_Prefix(out Vector3? __state)
        {
            __state = _blockedBlastForce;
            _blockedBlastForce = null;
        }

        /// <summary>A blocked bearer is pushed once, by the block: vanilla's blast throw, applied after
        /// the kill check, is taken back. An explosion resolved inside another gets the outer state back.</summary>
        [HarmonyPatch(typeof(Landmine), nameof(Landmine.SpawnExplosion))]
        [HarmonyFinalizer]
        private static Exception SpawnExplosion_Finalizer(Exception __exception, Vector3? __state)
        {
            PlayerControllerB local = GameNetworkManager.Instance?.localPlayerController;
            if (_blockedBlastForce.HasValue && local != null)
                local.externalForceAutoFade = _blockedBlastForce.Value;
            _blockedBlastForce = __state;
            return __exception;
        }

        [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.DamagePlayer))]
        [HarmonyPrefix]
        private static bool DamagePlayer_Prefix(
            PlayerControllerB __instance,
            int damageNumber,
            bool hasDamageSFX,
            bool callRPC,
            CauseOfDeath causeOfDeath,
            int deathAnimation,
            bool fallDamage,
            Vector3 force)
        {
            try
            {
                if (__instance == null || !__instance.IsOwner || __instance.isPlayerDead || damageNumber <= 0
                    || _passingBlast)
                    return true;

                RiotShieldDriver shield = RiotShieldDriver.FindBracedForPlayer(__instance);
                if (shield == null)
                    return true;

                CauseOfDeath localCause = causeOfDeath;
                Vector3 localForce = force;
                string causeName = localCause.ToString();
                if (fallDamage || !RiotShieldRules.IsBlockableCause(causeName))
                    return true;

                Transform view = __instance.gameplayCamera != null ? __instance.gameplayCamera.transform : __instance.transform;
                Vector3 fwd = view.forward;
                fwd.y = 0f;
                if (fwd.sqrMagnitude < 1e-4f) fwd = __instance.transform.forward;

                // Determine threat direction & attacker species (never blindly block flanks!)
                bool hasDir = false;
                Vector3 toThreat = Vector3.zero;
                string attackerSpecies = string.Empty;

                // 1) Nearest hostile enemy within melee lunge range
                EnemyAI nearestEnemy = FindNearestLiveEnemy(__instance.transform.position, 4.5f);
                if (nearestEnemy != null && localCause != CauseOfDeath.Gunshots)
                {
                    attackerSpecies = nearestEnemy.GetType().Name;
                    if (RiotShieldRules.IsBypassSpecies(attackerSpecies))
                        return true;
                    toThreat = nearestEnemy.transform.position - __instance.transform.position;
                    toThreat.y = 0f;
                    hasDir = toThreat.sqrMagnitude > 1e-4f;
                }

                // 2) Projectile / blast / knockback force vector points FROM threat TO player -> negate for toThreat
                if (!hasDir && (localForce.x * localForce.x + localForce.z * localForce.z) > 1e-3f)
                {
                    toThreat = new Vector3(-localForce.x, 0f, -localForce.z);
                    hasDir = true;
                }

                // 3) Turret gunshots pass Vector3.zero force -> locate active firing Turret facing player
                if (!hasDir && localCause == CauseOfDeath.Gunshots)
                {
                    if (TryFindThreateningTurret(__instance.transform.position, out Vector3 turretPos))
                    {
                        toThreat = turretPos - __instance.transform.position;
                        toThreat.y = 0f;
                        hasDir = toThreat.sqrMagnitude > 1e-4f;
                    }
                }

                float halfAngle = RiotShieldRules.ClampBlockHalfAngle(shield.Tuning.BlockHalfAngleDegrees);
                bool frontal = hasDir && RiotShieldRules.IsFrontalDirection(fwd.x, fwd.z, toThreat.x, toThreat.z, halfAngle);

                if (!RiotShieldRules.ShouldBlockDamage(true, fallDamage, causeName, attackerSpecies, hasDir, frontal))
                    return true;

                RiotShieldImpactKind kind = RiotShieldRules.ClassifyImpact(causeName, damageNumber);
                RiotShieldDriver.GetBarrierPose(__instance, out Vector3 barrierCenter, out _, out _, out Vector3 hFwd);
                Vector3 pushDir = hasDir ? (-toThreat.normalized) : (-hFwd);
                shield.ApplyLocalBlockResponse(kind, barrierCenter, pushDir, damageNumber);
                return false; // Negate damage completely — NEVER call DamagePlayer(0)
            }
            catch
            {
                return true;
            }
        }

        [HarmonyPatch(typeof(FlowermanAI), nameof(FlowermanAI.OnCollideWithPlayer))]
        [HarmonyPrefix]
        private static bool Flowerman_OnCollideWithPlayer_Prefix(FlowermanAI __instance, Collider other) =>
            !TryBlockFrontalGrab(__instance, other,
                __instance.inKillAnimation || __instance.startingKillAnimationLocalClient || __instance.carryingPlayerBody);

        /// <summary>Only behaviour state 3 turns a dog's collision into a kill; the chase and lunge
        /// states run vanilla.</summary>
        [HarmonyPatch(typeof(MouthDogAI), nameof(MouthDogAI.OnCollideWithPlayer))]
        [HarmonyPrefix]
        private static bool MouthDog_OnCollideWithPlayer_Prefix(MouthDogAI __instance, Collider other) =>
            __instance.currentBehaviourStateIndex != 3 || !TryBlockFrontalGrab(__instance, other, __instance.inKillAnimation);

        /// <summary>
        /// True when <paramref name="other"/> is the local player, braced, facing the creature and
        /// meeting vanilla's collision conditions: the grab is skipped. Vanilla only starts a grab
        /// from the victim's own client, so this decision is made once, by the victim.
        /// </summary>
        private static bool TryBlockFrontalGrab(EnemyAI enemy, Collider other, bool inKillAnimation)
        {
            try
            {
                if (enemy == null || RiotShieldRules.IsBypassSpecies(enemy.GetType().Name))
                    return false;

                PlayerControllerB victim = other.GetComponent<PlayerControllerB>();
                if (victim == null || victim != GameNetworkManager.Instance.localPlayerController)
                    return false;
                RiotShieldDriver shield = RiotShieldDriver.FindBracedForPlayer(victim);
                if (shield == null || enemy.MeetsStandardPlayerCollisionConditions(other, inKillAnimation) == null)
                    return false;

                Transform view = victim.gameplayCamera != null ? victim.gameplayCamera.transform : victim.transform;
                Vector3 fwd = view.forward;
                Vector3 toEnemy = enemy.transform.position - victim.transform.position;
                float halfAngle = RiotShieldRules.ClampBlockHalfAngle(shield.Tuning.BlockHalfAngleDegrees);
                if (!RiotShieldRules.IsFrontalDirection(fwd.x, fwd.z, toEnemy.x, toEnemy.z, halfAngle))
                    return false;

                float now = Time.time;
                if (LastGrabBlock.TryGetValue(enemy, out float last) && now - last < GrabBlockResponseSeconds)
                    return true;
                LastGrabBlock[enemy] = now;

                RiotShieldDriver.GetBarrierPose(victim, out Vector3 barrierCenter, out _, out _, out Vector3 hFwd);
                shield.ApplyLocalBlockResponse(RiotShieldImpactKind.Heavy, barrierCenter, -hFwd, 100);

                // Push the predator back and stagger it where its AI runs; elsewhere the owner's sync
                // would undo both.
                if (enemy.IsOwner)
                {
                    Vector3 away = toEnemy;
                    away.y = 0f;
                    away = away.sqrMagnitude > 1e-4f ? away.normalized : hFwd;
                    if (enemy.agent != null && enemy.agent.enabled && enemy.agent.isOnNavMesh)
                        enemy.agent.Move(away * 1.4f);
                    enemy.SetEnemyStunned(true, 1.0f, victim);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static EnemyAI FindNearestLiveEnemy(Vector3 pos, float radius)
        {
            int count = Physics.OverlapSphereNonAlloc(pos, radius, NearbyEnemyBuf, EnemyMask, QueryTriggerInteraction.Collide);
            EnemyAI best = null;
            float bestDistSq = float.PositiveInfinity;
            for (int i = 0; i < count; i++)
            {
                Collider col = NearbyEnemyBuf[i];
                if (col == null) continue;
                EnemyAI e = col.GetComponentInParent<EnemyAI>();
                if (e == null || e.isEnemyDead) continue;
                float dSq = (e.transform.position - pos).sqrMagnitude;
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    best = e;
                }
            }
            return best;
        }

        private static bool TryFindThreateningTurret(Vector3 playerPos, out Vector3 turretPos)
        {
            turretPos = Vector3.zero;
            Turret[] turrets = UnityEngine.Object.FindObjectsOfType<Turret>();
            float bestSq = 45f * 45f;
            bool found = false;
            for (int i = 0; i < turrets.Length; i++)
            {
                Turret t = turrets[i];
                if (t == null || !t.turretActive) continue;
                if (t.turretMode != TurretMode.Firing && t.turretMode != TurretMode.Berserk) continue;
                float dSq = (t.transform.position - playerPos).sqrMagnitude;
                if (dSq < bestSq)
                {
                    bestSq = dSq;
                    turretPos = t.transform.position;
                    found = true;
                }
            }
            return found;
        }

        // ---- Round lifecycle cleanup ----

        internal static void OnRoundStarted() => ClearAll();
        internal static void OnShipLeft() => ClearAll();
        internal static void OnEndOfGame() => ClearAll();
        internal static void OnDisconnected()
        {
            RiotShieldNet.Reset();
            ClearAll();
        }

        private static void ClearAll()
        {
            LastGrabBlock.Clear();
            RiotShieldDriver.CancelAll();
        }
    }
}
