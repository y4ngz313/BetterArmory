using System;
using HarmonyLib;
using Y4NGZUpgrades.Weapons.Patches;

namespace BetterArmory
{
    /// <summary>
    /// Better Armory's own round-start dispatch — the local equivalent of the weapon entries in
    /// <c>Y4NGZUpgrades.RoundLifecycle</c> (#266).
    ///
    /// The hook choice is inherited verbatim and matters (#214): <c>StartOfRound.StartGame</c> never
    /// runs on a client, so every per-round reset hangs off <c>openingDoorsSequence</c>, which
    /// <c>RoundManager.FinishGeneratingNewLevelClientRpc</c> starts on every peer. A plain postfix on
    /// an iterator method runs at enumerator creation, i.e. when StartCoroutine is called, with the
    /// level scene loaded.
    /// </summary>
    [HarmonyPatch]
    internal static class ArmoryRoundLifecycle
    {
        private static bool _startedThisRound;

        [HarmonyPatch(typeof(StartOfRound), "openingDoorsSequence")]
        [HarmonyPostfix]
        private static void PostOpeningDoorsSequence()
        {
            if (_startedThisRound)
                return;
            _startedThisRound = true;

            // Self-heal for the DDOL host (#288). The runner carries the stow janitor and every
            // deferred weapon routine, and a destroyed host takes them all with it silently. This
            // was covered by the grenade throw's own per-round Ensure() until #283 removed that
            // dispatch, leaving Plugin's one-shot Awake call as the only Ensure in the plugin.
            ArmoryPersistentRunner.Ensure();

            Dispatch(GrenadeLauncherPatches.OnRoundStarted, nameof(GrenadeLauncherPatches));
            // The grenade throw's per-round reset was dispatched here until 2026-08-22 (#283). Its
            // patches are no longer applied and the ability cannot start, so the per-round reset
            // had nothing to reset and its network-handler and animation-pack registrations were
            // work for a feature that never runs.
            Dispatch(WeaponPatches.OnRoundStarted, nameof(WeaponPatches));
            Dispatch(ArmoryCombatReticlePatch.OnRoundStarted, nameof(ArmoryCombatReticlePatch));
        }

        [HarmonyPatch(typeof(StartOfRound), "EndOfGame")]
        [HarmonyPostfix]
        private static void PostEndOfGame()
        {
            _startedThisRound = false;
        }

        [HarmonyPatch(typeof(StartOfRound), "SetShipReadyToLand")]
        [HarmonyPostfix]
        private static void PostSetShipReadyToLand()
        {
            _startedThisRound = false;
        }

        [HarmonyPatch(typeof(GameNetworkManager), "Disconnect")]
        [HarmonyPostfix]
        private static void PostDisconnect()
        {
            _startedThisRound = false;
        }

        private static void Dispatch(Action handler, string label)
        {
            try
            {
                handler();
            }
            catch (Exception ex)
            {
                // One misbehaving subscriber must not strand the rest of the round.
                Plugin.Log?.LogError($"[BetterArmory] RoundStarted subscriber {label} threw: {ex}");
            }
        }
    }
}
