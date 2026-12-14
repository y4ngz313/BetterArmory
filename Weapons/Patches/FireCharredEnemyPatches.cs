using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Unity.Netcode;

namespace Y4NGZUpgrades.Weapons.Patches
{
    /// <summary>
    /// Tracks burn-DoT hits (<see cref="FireCharredEnemyRules.BurnStatusHitId"/> from Y4NGZUpgrades'
    /// burn, <see cref="BetterArmory.Effects.StandaloneBurnEffect.BurnHitId"/> from Better Armory's own)
    /// and detects fire kills on any <see cref="EnemyAI"/> subclass (vanilla or modded) to apply procedural charring.
    /// Enumerates base + every subclass override of <c>KillEnemy</c> so species that override
    /// <c>KillEnemy</c> without calling <c>base.KillEnemy</c> are still covered.
    /// </summary>
    [HarmonyPatch]
    internal static class FireCharredEnemyPatches
    {
        [HarmonyPatch(typeof(EnemyAI), nameof(EnemyAI.HitEnemy))]
        [HarmonyPostfix]
        private static void HitEnemy_Postfix(EnemyAI __instance, int hitID)
        {
            if (__instance == null)
                return;
            if (hitID == FireCharredEnemyRules.BurnStatusHitId || hitID == BetterArmory.Effects.StandaloneBurnEffect.BurnHitId)
                FireCharredEnemy.HostRecordFireTouch(__instance);
            if (__instance.isEnemyDead)
                FireCharredEnemy.HostOnEnemyKilled(__instance);
        }
    }

    [HarmonyPatch]
    internal static class FireCharredEnemyKillOverridePatch
    {
        [HarmonyTargetMethods]
        private static IEnumerable<MethodBase> TargetMethods()
        {
            var targets = new List<MethodBase>();
            Type[] signature = { typeof(bool) };

            MethodInfo baseKill = AccessTools.Method(typeof(EnemyAI), nameof(EnemyAI.KillEnemy), signature);
            if (baseKill != null)
                targets.Add(baseKill);

            foreach (Type type in AccessTools.GetTypesFromAssembly(typeof(EnemyAI).Assembly))
            {
                if (type == null || type == typeof(EnemyAI) || !typeof(EnemyAI).IsAssignableFrom(type))
                    continue;
                MethodInfo declared = type.GetMethod(
                    nameof(EnemyAI.KillEnemy),
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    null, signature, null);
                if (declared != null && !declared.IsAbstract)
                    targets.Add(declared);
            }

            return targets;
        }

        [HarmonyPostfix]
        private static void KillEnemy_Postfix(EnemyAI __instance, bool destroy)
        {
            if (__instance == null || destroy)
                return;
            FireCharredEnemy.HostOnEnemyKilled(__instance);
        }
    }
}
