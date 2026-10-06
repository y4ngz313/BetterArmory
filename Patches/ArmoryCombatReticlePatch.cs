using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;
using Y4NGZUpgrades.Interactive.Feedback;

namespace BetterArmory
{
    /// <summary>
    /// The weapon-crosshair half of <c>Y4NGZUpgrades.Interactive.Patches.CombatFeedbackPatch</c>
    /// (#266).
    ///
    /// That patch drove two unrelated presentations from the same hooks: the reticle (crosshair,
    /// hit marker, interaction cue) and the player-danger feedback (enemy hit flash, directional
    /// damage, low-health vignette). The reticle is weapon-typed all the way down — its shape and
    /// size come from <see cref="CombatItemClassifier"/> and <c>WeaponConfig</c> — so it moved here
    /// whole and this class re-establishes only the hooks it needs. Y4NGZUpgrades keeps the
    /// danger-feedback half on identical hooks; both are postfixes, so they compose.
    /// #660 keeps the weapon knowledge and hooks here but host-selects the renderer:
    /// <see cref="CombatReticleHostBridge"/> feeds Y4NGZUI when available and the retained local
    /// <c>CombatReticleHud</c> otherwise.
    ///
    ///
    /// The 0.05 s sample throttle is duplicated rather than shared, which reproduces the original
    /// cadence on each side exactly.
    /// </summary>
    [HarmonyPatch]
    internal static class ArmoryCombatReticlePatch
    {
        private const float FeedbackSampleInterval = 0.05f;

        private static float _nextFeedbackSampleTime;

        [HarmonyPatch(typeof(EnemyAI), "HitEnemyOnLocalClient")]
        [HarmonyPostfix]
        private static void PostHitEnemyOnLocalClient(EnemyAI __instance, int force, PlayerControllerB playerWhoHit)
        {
            if (__instance == null || force == 0) return;
            if (!Plugin.CombatFeedbackEnabled.Value) return;

            PlayerControllerB localPlayer = GameNetworkManager.Instance?.localPlayerController;
            if (localPlayer == null) return;
            if (!CombatItemClassifier.IsLikelyLocalAimedWeaponHit(playerWhoHit) && playerWhoHit != localPlayer) return;

            CombatReticleHostBridge.PulseHit();
        }

        [HarmonyPatch(typeof(PlayerControllerB), "LateUpdate")]
        [HarmonyPostfix]
        private static void PostPlayerLateUpdate(PlayerControllerB __instance)
        {
            if (__instance == null) return;
            if (__instance != GameNetworkManager.Instance?.localPlayerController) return;

            CombatReticleHostBridge.CaptureInteractionState(__instance);

            if (Time.unscaledTime < _nextFeedbackSampleTime) return;
            _nextFeedbackSampleTime = Time.unscaledTime + FeedbackSampleInterval;

            CombatReticleHostBridge.UpdateWeaponState(__instance);
        }

        /// <summary>Per-round reset, dispatched by <see cref="ArmoryRoundLifecycle"/>.</summary>
        internal static void OnRoundStarted()
        {
            Reset();
        }

        [HarmonyPatch(typeof(StartOfRound), "EndOfGame")]
        [HarmonyPostfix]
        private static void PostEndOfGame()
        {
            Reset();
        }

        private static void Reset()
        {
            _nextFeedbackSampleTime = 0f;
            CombatItemClassifier.ClearCache();
            CrosshairSignals.Reset();
            CombatReticleHostBridge.ResetPresentation();
        }

        internal static void Shutdown()
        {
            CombatReticleHostBridge.Shutdown();
            CombatItemClassifier.ClearCache();
            CrosshairSignals.Reset();
        }
    }
}
