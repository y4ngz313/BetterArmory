using System;
using GameNetcodeStuff;
using HarmonyLib;

namespace Y4NGZUpgrades.Weapons.Patches
{
    /// <summary>
    /// Vanilla's two body-owning interactions, caught before they write (#660). Auto-applied via
    /// the plugin's assembly-wide PatchAll.
    ///
    /// <c>InteractTrigger.Interact</c> hands the local player to one of two coroutines, and each
    /// fires its trigger into <c>playerBodyAnimator</c> on its first step: <c>animationString</c>
    /// for a special interact (lever, cruiser seat), <c>EnterLadder</c> for a ladder. Both are
    /// iterator methods, so a prefix runs when the coroutine object is CREATED — before
    /// <c>inVehicleAnimation</c>, <c>inSpecialInteractAnimation</c>, the item-mesh hide and the
    /// trigger. Stopping the weapon presentation there puts the vanilla controller back before
    /// the trigger lands; the per-frame predicate in <see cref="ForeignBodyOwnership"/> then holds
    /// the presentation off until the interaction ends.
    ///
    /// Each prefix returns void and swallows its own failure: a weapon-presentation fault must
    /// never cost the player the lever or the seat.
    /// </summary>
    [HarmonyPatch]
    internal static class ForeignBodyOwnerPatches
    {
        private static bool _specialInteractFailureLogged;
        private static bool _ladderFailureLogged;
        private static bool _playerDisconnectFailureLogged;
        private static bool _stopKillAnimationFailureLogged;

        [HarmonyPatch(typeof(InteractTrigger), "specialInteractAnimation")]
        [HarmonyPrefix]
        private static void SpecialInteractAnimation_Prefix(
            InteractTrigger __instance,
            PlayerControllerB playerController)
        {
            try
            {
                if (__instance == null || playerController == null)
                    return;

                ForeignBodyOwnership.YieldNow(
                    playerController,
                    __instance.setVehicleAnimation
                        ? ForeignBodyOwnership.ReasonVehicle
                        : ForeignBodyOwnership.ReasonSpecialInteract,
                    "prefix:specialInteractAnimation");
            }
            catch (Exception e)
            {
                if (_specialInteractFailureLogged)
                    return;

                _specialInteractFailureLogged = true;
                Plugin.Log?.LogWarning(
                    "[BA.BodyOwner] special-interact yield failed safely: " + e.Message);
            }
        }

        [HarmonyPatch(typeof(InteractTrigger), "ladderClimbAnimation")]
        [HarmonyPrefix]
        private static void LadderClimbAnimation_Prefix(PlayerControllerB playerController)
        {
            try
            {
                if (playerController == null)
                    return;

                ForeignBodyOwnership.YieldNow(
                    playerController,
                    ForeignBodyOwnership.ReasonLadder,
                    "prefix:ladderClimbAnimation");
            }
            catch (Exception e)
            {
                if (_ladderFailureLogged)
                    return;

                _ladderFailureLogged = true;
                Plugin.Log?.LogWarning(
                    "[BA.BodyOwner] ladder yield failed safely: " + e.Message);
            }
        }

        /// <summary>
        /// Drops a leaving player's claims on every client. Player objects are slots that the next
        /// joiner reuses, so a claim left behind would hold that joiner's presentation back.
        /// </summary>
        [HarmonyPatch(typeof(StartOfRound), nameof(StartOfRound.OnPlayerDC))]
        [HarmonyPostfix]
        private static void OnPlayerDC_Postfix(StartOfRound __instance, int playerObjectNumber)
        {
            try
            {
                PlayerControllerB[] players = __instance != null ? __instance.allPlayerScripts : null;
                if (players == null || playerObjectNumber < 0 || playerObjectNumber >= players.Length)
                    return;

                ForeignBodyOwnership.RemovePlayer(players[playerObjectNumber]);
            }
            catch (Exception e)
            {
                if (_playerDisconnectFailureLogged)
                    return;

                _playerDisconnectFailureLogged = true;
                Plugin.Log?.LogWarning(
                    "[BA.BodyOwner] player-disconnect claim drop failed safely: " + e.Message);
            }
        }

        /// <summary>
        /// Clears a living player's <c>inAnimationWithEnemy</c> when an Eyeless Dog's kill is
        /// interrupted (#746). Vanilla sets the flag on the bitten player's own client when the
        /// lunge connects, before the kill RPC. Normal death, a cancelled kill request, or the kill
        /// coroutine's no-body timeout clears it. StopKillAnimation stops that coroutine without
        /// clearing the flag, so a player who survived the bite (god mode, damage sponge) keeps it
        /// until death or round end. The dog itself never holds the weapon presentation
        /// (<see cref="ForeignBodyOwnership.TryGetOwner"/>, #866), but the flag still marks the
        /// survivor as grabbed for everything else that reads it. Clear that ended interaction, not
        /// a live enemy owner. Runs on every client the dog's stop reaches; the flag is local state.
        /// A dead player's flag is left to vanilla's death path.
        /// </summary>
        [HarmonyPatch(typeof(MouthDogAI), "StopKillAnimation")]
        [HarmonyPostfix]
        private static void MouthDogStopKillAnimation_Postfix(MouthDogAI __instance)
        {
            try
            {
                StartOfRound round = StartOfRound.Instance;
                PlayerControllerB[] players = round != null ? round.allPlayerScripts : null;
                if (__instance == null || players == null)
                    return;

                for (int i = 0; i < players.Length; i++)
                {
                    PlayerControllerB player = players[i];
                    if (player == null || player.isPlayerDead || player.inAnimationWithEnemy != __instance)
                        continue;

                    player.inAnimationWithEnemy = null;
                    ForeignBodyOwnership.LogStaleEnemyFlagCleared(nameof(MouthDogAI), player);
                }
            }
            catch (Exception e)
            {
                if (_stopKillAnimationFailureLogged)
                    return;

                _stopKillAnimationFailureLogged = true;
                Plugin.Log?.LogWarning(
                    "[BA.BodyOwner] dog kill-interrupt flag clear failed safely: " + e.Message);
            }
        }
    }
}
