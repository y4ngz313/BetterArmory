using System;
using System.Collections.Generic;
using System.Reflection;
using GameNetcodeStuff;
using HarmonyLib;
using Unity.Netcode;
using Y4NGZUpgrades.Weapons.Control;

namespace Y4NGZUpgrades.Weapons.Patches
{
    /// <summary>
    /// Cryo damage multiplier and universal shatter hooks across <see cref="EnemyAI"/> and all
    /// vanilla subclasses:
    /// <list type="bullet">
    /// <item>Multiplies incoming <c>HitEnemy</c> force by <see cref="CryoGrenadeRules.FrozenDamageMultiplier"/> (2x)
    /// while the creature is frozen, on every peer: each peer runs <c>HitEnemy</c> with the unscaled
    /// force, and the copy on the creature's owner, host or client, decides the kill. A thread-static
    /// depth guard keeps subclass <c>base.HitEnemy</c> calls from doubling twice.</item>
    /// <item>The host triggers <see cref="CryoShatterEffect.HostTriggerShatter"/> whenever a frozen
    /// creature dies (via <c>HitEnemy</c> or <c>KillEnemy</c>).</item>
    /// </list>
    /// </summary>
    [HarmonyPatch]
    internal static class CryoEnemyHitPatch
    {
        [ThreadStatic]
        private static int _hitDepth;

        [HarmonyTargetMethods]
        private static IEnumerable<MethodBase> TargetMethods()
        {
            var targets = new List<MethodBase>();
            Type[] sig = { typeof(int), typeof(PlayerControllerB), typeof(bool), typeof(int) };
            MethodInfo baseMethod = AccessTools.Method(typeof(EnemyAI), nameof(EnemyAI.HitEnemy), sig);
            if (baseMethod != null)
                targets.Add(baseMethod);

            foreach (Type type in AccessTools.GetTypesFromAssembly(typeof(EnemyAI).Assembly))
            {
                if (type == null || type == typeof(EnemyAI) || !typeof(EnemyAI).IsAssignableFrom(type))
                    continue;
                MethodInfo declared = type.GetMethod(
                    nameof(EnemyAI.HitEnemy),
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    null, sig, null);
                if (declared != null && !declared.IsAbstract)
                    targets.Add(declared);
            }
            return targets;
        }

        [HarmonyPrefix]
        private static void Prefix(EnemyAI __instance, ref int force)
        {
            _hitDepth++;
            if (_hitDepth != 1 || __instance == null || force <= 0)
                return;
            if (EnemyControlEffects.IsFrozen(__instance))
                force = CryoGrenadeRules.ScaleFrozenDamage(force, true);
        }

        [HarmonyFinalizer]
        private static Exception Finalizer(EnemyAI __instance, Exception __exception)
        {
            bool outermost = _hitDepth == 1;
            if (_hitDepth > 0)
                _hitDepth--;

            if (outermost && __instance != null && __instance.isEnemyDead)
            {
                NetworkManager manager = NetworkManager.Singleton;
                if (manager != null && manager.IsServer && EnemyControlEffects.WasFrozenForShatter(__instance))
                    CryoShatterEffect.HostTriggerShatter(__instance);
            }
            return __exception;
        }
    }

    [HarmonyPatch]
    internal static class CryoEnemyKillPatch
    {
        [HarmonyTargetMethods]
        private static IEnumerable<MethodBase> TargetMethods()
        {
            var targets = new List<MethodBase>();
            Type[] sig = { typeof(bool) };
            MethodInfo baseMethod = AccessTools.Method(typeof(EnemyAI), nameof(EnemyAI.KillEnemy), sig);
            if (baseMethod != null)
                targets.Add(baseMethod);

            foreach (Type type in AccessTools.GetTypesFromAssembly(typeof(EnemyAI).Assembly))
            {
                if (type == null || type == typeof(EnemyAI) || !typeof(EnemyAI).IsAssignableFrom(type))
                    continue;
                MethodInfo declared = type.GetMethod(
                    nameof(EnemyAI.KillEnemy),
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    null, sig, null);
                if (declared != null && !declared.IsAbstract)
                    targets.Add(declared);
            }
            return targets;
        }

        /// <summary>First among <c>KillEnemy</c> postfixes, so a frozen creature has shattered
        /// before the charring postfix asks <see cref="CryoShatterEffect.IsShattered"/>.</summary>
        [HarmonyPostfix]
        [HarmonyPriority(Priority.First)]
        private static void Postfix(EnemyAI __instance)
        {
            if (__instance == null)
                return;
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsServer)
                return;
            if (EnemyControlEffects.WasFrozenForShatter(__instance))
                CryoShatterEffect.HostTriggerShatter(__instance);
        }
    }
}
