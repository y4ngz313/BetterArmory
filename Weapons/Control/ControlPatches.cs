using System;
using System.Collections.Generic;
using System.Reflection;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons.Control
{
    /// <summary>
    /// Harmony enforcement for the shared control engine:
    /// <list type="bullet">
    /// <item>Defers <c>EnemyAI.DoAIInterval</c> and suppresses <c>EnemyAI.OnCollideWithPlayer</c> while an
    /// enemy is solid-frozen by a Cryo Grenade.</item>
    /// <item>Non-mutating <c>PlayerControllerB.Update</c> Prefix/Postfix/Finalizer: temporarily scales
    /// <c>movementSpeed</c> (and zeroes input when frozen / adds low-traction glide on ice) and restores the
    /// exact original <c>movementSpeed</c> in Finalizer so <c>Y4NGZUpgrades</c> speed upgrades never compound.</item>
    /// <item>Doubles player damage taken while frozen solid (<c>PlayerControllerB.DamagePlayer</c>).</item>
    /// <item>Scales the local player's look input by <see cref="PlayerControlEffects.LocalLookMultiplier"/>
    /// (a braced Riot Shield turns slowly) in both vanilla look paths.</item>
    /// </list>
    /// </summary>
    [HarmonyPatch]
    internal static class ControlPatches
    {
        private struct PlayerUpdateState
        {
            public bool Applied;
            public float SavedMovementSpeed;
            public bool OnIce;
            public Vector3 PrePosition;
        }

        [HarmonyPatch(typeof(PlayerControllerB), "Update")]
        [HarmonyPrefix]
        private static void PlayerUpdate_Prefix(PlayerControllerB __instance, out PlayerUpdateState __state)
        {
            __state = default;
            if (__instance == null || !__instance.IsOwner || !__instance.isPlayerControlled || __instance.isPlayerDead)
                return;
            if (__instance != GameNetworkManager.Instance?.localPlayerController)
                return;

            if (!PlayerControlEffects.QueryLocalMovementState(
                    __instance,
                    out float speedMultiplier,
                    out bool freezeSolid,
                    out bool suppressSprint,
                    out bool onIce,
                    out _))
            {
                return;
            }

            __state.Applied = true;
            __state.SavedMovementSpeed = __instance.movementSpeed;
            __state.OnIce = onIce;
            __state.PrePosition = __instance.transform.position;

            if (freezeSolid)
            {
                __instance.movementSpeed = 0f;
                __instance.moveInputVector = Vector2.zero;
                __instance.isSprinting = false;
            }
            else
            {
                __instance.movementSpeed = __state.SavedMovementSpeed * speedMultiplier;
                if (suppressSprint)
                    __instance.isSprinting = false;
            }
        }

        [HarmonyPatch(typeof(PlayerControllerB), "Update")]
        [HarmonyPostfix]
        private static void PlayerUpdate_Postfix(PlayerControllerB __instance, ref PlayerUpdateState __state)
        {
            if (!__state.Applied || __instance == null)
                return;
            if (__state.OnIce)
                PlayerControlEffects.StepLocalIceSlip(__instance, true, __state.PrePosition);
        }

        [HarmonyPatch(typeof(PlayerControllerB), "Update")]
        [HarmonyFinalizer]
        private static Exception PlayerUpdate_Finalizer(
            PlayerControllerB __instance, ref PlayerUpdateState __state, Exception __exception)
        {
            if (__state.Applied && __instance != null)
                __instance.movementSpeed = __state.SavedMovementSpeed;
            return __exception;
        }

        [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.DamagePlayer))]
        [HarmonyPrefix]
        private static void PlayerDamage_Prefix(PlayerControllerB __instance, ref int damageNumber)
        {
            if (__instance == null || damageNumber <= 0)
                return;
            if (!__instance.IsOwner || !PlayerControlEffects.IsFrozen(__instance))
                return;
            damageNumber = Mathf.Min(1000, damageNumber * 2);
        }

        [HarmonyPatch(typeof(PlayerControllerB), "CalculateNormalLookingInput")]
        [HarmonyPrefix]
        private static void NormalLook_Prefix(PlayerControllerB __instance, ref Vector2 inputVector) =>
            ScaleLocalLook(__instance, ref inputVector);

        [HarmonyPatch(typeof(PlayerControllerB), "CalculateSmoothLookingInput")]
        [HarmonyPrefix]
        private static void SmoothLook_Prefix(PlayerControllerB __instance, ref Vector2 inputVector) =>
            ScaleLocalLook(__instance, ref inputVector);

        private static void ScaleLocalLook(PlayerControllerB player, ref Vector2 inputVector)
        {
            float multiplier = PlayerControlEffects.LocalLookMultiplier;
            if (multiplier < 1f && !player.isPlayerDead && player == GameNetworkManager.Instance?.localPlayerController)
                inputVector *= multiplier;
        }
    }

    /// <summary>Multi-subclass <c>DoAIInterval</c> freeze defer so overrides that skip <c>base.DoAIInterval()</c> stay frozen.</summary>
    [HarmonyPatch]
    internal static class EnemyControlDoAiIntervalPatch
    {
        [HarmonyTargetMethods]
        private static IEnumerable<MethodBase> TargetMethods()
        {
            var targets = new List<MethodBase>();
            MethodInfo baseMethod = AccessTools.Method(typeof(EnemyAI), nameof(EnemyAI.DoAIInterval), Type.EmptyTypes);
            if (baseMethod != null)
                targets.Add(baseMethod);

            foreach (Type type in AccessTools.GetTypesFromAssembly(typeof(EnemyAI).Assembly))
            {
                if (type == null || type == typeof(EnemyAI) || !typeof(EnemyAI).IsAssignableFrom(type))
                    continue;
                MethodInfo declared = type.GetMethod(
                    nameof(EnemyAI.DoAIInterval),
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    null, Type.EmptyTypes, null);
                if (declared != null && !declared.IsAbstract)
                    targets.Add(declared);
            }
            return targets;
        }

        [HarmonyPrefix]
        private static bool Prefix(EnemyAI __instance)
        {
            return !EnemyControlEffects.IsFrozen(__instance);
        }
    }

    /// <summary>Multi-subclass <c>OnCollideWithPlayer</c> suppression while an enemy is frozen solid.</summary>
    [HarmonyPatch]
    internal static class EnemyControlCollidePatch
    {
        [HarmonyTargetMethods]
        private static IEnumerable<MethodBase> TargetMethods()
        {
            var targets = new List<MethodBase>();
            Type[] sig = { typeof(Collider) };
            MethodInfo baseMethod = AccessTools.Method(typeof(EnemyAI), nameof(EnemyAI.OnCollideWithPlayer), sig);
            if (baseMethod != null)
                targets.Add(baseMethod);

            foreach (Type type in AccessTools.GetTypesFromAssembly(typeof(EnemyAI).Assembly))
            {
                if (type == null || type == typeof(EnemyAI) || !typeof(EnemyAI).IsAssignableFrom(type))
                    continue;
                MethodInfo declared = type.GetMethod(
                    nameof(EnemyAI.OnCollideWithPlayer),
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    null, sig, null);
                if (declared != null && !declared.IsAbstract)
                    targets.Add(declared);
            }
            return targets;
        }

        [HarmonyPrefix]
        private static bool Prefix(EnemyAI __instance)
        {
            return !EnemyControlEffects.IsFrozen(__instance);
        }
    }

    /// <summary>
    /// AI-owner decisions that would carry a netted enemy out of its pin through a vanilla move that
    /// every peer runs on its own (so the pin cannot hold it): skipped while netted, at the owner,
    /// before any peer is told. Each skipped call is one vanilla already treats as "not now".
    /// </summary>
    [HarmonyPatch]
    internal static class EnemyNetRestraintPatches
    {
        private static bool HeldByNet(EnemyAI enemy) => enemy.IsOwner && EnemyControlEffects.IsNetted(enemy);

        /// <summary>Manticoil landing warps the bird down (<c>agent.Warp</c>); false is vanilla's "no spot".</summary>
        [HarmonyPatch(typeof(DoublewingAI), nameof(DoublewingAI.TryLanding))]
        [HarmonyPrefix]
        private static bool DoublewingTryLanding_Prefix(DoublewingAI __instance, ref bool __result)
        {
            if (!HeldByNet(__instance))
                return true;
            __result = false;
            return false;
        }

        /// <summary>Snare Flea climbing to the ceiling (agent off, transform driven on every peer).</summary>
        [HarmonyPatch(typeof(CentipedeAI), "RaycastToCeiling")]
        [HarmonyPrefix]
        private static bool CentipedeRaycastToCeiling_Prefix(CentipedeAI __instance) => !HeldByNet(__instance);

        /// <summary>Tulip Snake leap: the owner starts it locally and tells the clients by RPC.</summary>
        [HarmonyPatch(typeof(FlowerSnakeEnemy), nameof(FlowerSnakeEnemy.StartLeapOnLocalClient))]
        [HarmonyPrefix]
        private static bool FlowerSnakeLeapLocal_Prefix(FlowerSnakeEnemy __instance) => !HeldByNet(__instance);

        [HarmonyPatch(typeof(FlowerSnakeEnemy), nameof(FlowerSnakeEnemy.StartLeapClientRpc))]
        [HarmonyPrefix]
        private static bool FlowerSnakeLeapRpc_Prefix(FlowerSnakeEnemy __instance) => !HeldByNet(__instance);

        /// <summary>Puma leap into a tree (tree mode); false is vanilla's "no tree".</summary>
        [HarmonyPatch(typeof(PumaAI), "StartLeapToTree")]
        [HarmonyPrefix]
        private static bool PumaStartLeapToTree_Prefix(PumaAI __instance, ref bool __result)
        {
            if (!HeldByNet(__instance))
                return true;
            __result = false;
            return false;
        }
    }
}
