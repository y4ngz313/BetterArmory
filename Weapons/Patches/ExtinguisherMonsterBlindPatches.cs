using System.Collections.Generic;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons.Patches
{
    /// <summary>
    /// Breaks monster visual line-of-sight while blinded by Fire Extinguisher spray.
    /// Sound-based detection (such as <c>MouthDogAI.DetectNoise</c>) is deliberately left untouched
    /// so Eyeless Dogs still hunt by sound while sight-based monsters lose visual target lock.
    /// </summary>
    [HarmonyPatch]
    internal static class ExtinguisherMonsterBlindPatches
    {
        [HarmonyPatch(typeof(EnemyAI), nameof(EnemyAI.CheckLineOfSightForPlayer))]
        [HarmonyPrefix]
        private static bool CheckLineOfSightForPlayer_Prefix(EnemyAI __instance, ref PlayerControllerB __result)
        {
            if (!ExtinguisherMonsterBlind.IsBlinded(__instance))
                return true;
            __result = null;
            return false;
        }

        [HarmonyPatch(typeof(EnemyAI), nameof(EnemyAI.CheckLineOfSightForClosestPlayer))]
        [HarmonyPrefix]
        private static bool CheckLineOfSightForClosestPlayer_Prefix(EnemyAI __instance, ref PlayerControllerB __result)
        {
            if (!ExtinguisherMonsterBlind.IsBlinded(__instance))
                return true;
            __result = null;
            return false;
        }

        [HarmonyPatch(typeof(EnemyAI), nameof(EnemyAI.CheckLineOfSightForPosition))]
        [HarmonyPrefix]
        private static bool CheckLineOfSightForPosition_Prefix(EnemyAI __instance, ref bool __result)
        {
            if (!ExtinguisherMonsterBlind.IsBlinded(__instance))
                return true;
            __result = false;
            return false;
        }

        [HarmonyPatch(typeof(EnemyAI), nameof(EnemyAI.GetAllPlayersInLineOfSight))]
        [HarmonyPrefix]
        private static bool GetAllPlayersInLineOfSight_Prefix(EnemyAI __instance, ref PlayerControllerB[] __result)
        {
            if (!ExtinguisherMonsterBlind.IsBlinded(__instance))
                return true;
            __result = null;
            return false;
        }

        [HarmonyPatch(typeof(EnemyAI), nameof(EnemyAI.CheckLineOfSight))]
        [HarmonyPrefix]
        private static bool CheckLineOfSight_Prefix(EnemyAI __instance, ref GameObject __result)
        {
            if (!ExtinguisherMonsterBlind.IsBlinded(__instance))
                return true;
            __result = null;
            return false;
        }

        [HarmonyPatch(typeof(EnemyAI), nameof(EnemyAI.TargetClosestPlayer))]
        [HarmonyPrefix]
        private static bool TargetClosestPlayer_Prefix(EnemyAI __instance, bool requireLineOfSight, ref bool __result)
        {
            if (!ExtinguisherMonsterBlind.IsBlinded(__instance))
                return true;

            // Leave non-visual targeting (e.g. sound/proximity creatures) alone unless sight is required
            // or the creature is a purely visual stalker like FlowermanAI (Bracken).
            if (!requireLineOfSight && !(__instance is FlowermanAI))
                return true;

            __instance.targetPlayer = null;
            __result = false;
            return false;
        }

        [HarmonyPatch(typeof(ForestGiantAI), "LookForPlayers")]
        [HarmonyPrefix]
        private static void ForestGiant_LookForPlayers_Prefix(ForestGiantAI __instance)
        {
            if (!ExtinguisherMonsterBlind.IsBlinded(__instance))
                return;

            if (__instance.playerStealthMeters != null)
            {
                for (int i = 0; i < __instance.playerStealthMeters.Length; i++)
                    __instance.playerStealthMeters[i] = 0f;
            }
        }

        [HarmonyPatch(typeof(ForestGiantAI), "LookForPlayers")]
        [HarmonyPostfix]
        private static void ForestGiant_LookForPlayers_Postfix(ForestGiantAI __instance)
        {
            if (!ExtinguisherMonsterBlind.IsBlinded(__instance) || !__instance.IsOwner)
                return;

            __instance.chasingPlayerInLOS = false;
            if (__instance.currentBehaviourStateIndex == 1 && !__instance.lostPlayerInChase)
            {
                __instance.lostPlayerInChase = true;
                __instance.noticePlayerTimer = 0f;
                __instance.movingTowardsTargetPlayer = false;
            }
        }
    }
}
