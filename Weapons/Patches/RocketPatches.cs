using GameNetcodeStuff;
using HarmonyLib;

#pragma warning disable Harmony003

namespace Y4NGZUpgrades.Weapons.Patches
{
    /// <summary>
    /// RPG-7 rocket lifecycle and the self-damage switch (#531). Every clear removes the rockets on
    /// this peer without a blast: the server stops simulating, so no Detonate follows.
    /// </summary>
    [HarmonyPatch]
    internal static class RocketPatches
    {
        /// <summary>Round start, dispatched by <c>ArmoryRoundLifecycle</c> on every peer.</summary>
        internal static void OnRoundStarted()
        {
            RocketProjectile.DestroyAllActive();
        }

        /// <summary>Starts decoding the rocket's flight loop and blast clips (#680) once per session,
        /// long before the first launch needs them.</summary>
        [HarmonyPatch(typeof(StartOfRound), "Start")]
        [HarmonyPostfix]
        private static void Start_Postfix()
        {
            RocketPresentation.BeginLoad();
        }

        /// <summary>Runs on every client (the ship-leave RPC and the automatic leave).</summary>
        internal static void OnShipLeft()
        {
            RocketProjectile.DestroyAllActive();
        }

        internal static void OnEndOfGame()
        {
            RocketProjectile.DestroyAllActive();
        }

        /// <summary>The session ends: handler binding, every rocket, and the server's rocket id
        /// counter are all reset.</summary>
        internal static void OnDisconnected()
        {
            RocketNet.Reset();
            RocketProjectile.ResetSession();
        }

        /// <summary>
        /// Self-damage off: inside the rocket's own <c>Landmine.SpawnExplosion</c> on the shooter's
        /// client, the local player takes neither damage nor death. Any other call, and any other
        /// player, is untouched.
        /// </summary>
        [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.DamagePlayer))]
        [HarmonyPrefix]
        private static bool DamagePlayer_Prefix(PlayerControllerB __instance)
        {
            return !SuppressesLocalSelfDamage(__instance);
        }

        [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.KillPlayer))]
        [HarmonyPrefix]
        private static bool KillPlayer_Prefix(PlayerControllerB __instance)
        {
            return !SuppressesLocalSelfDamage(__instance);
        }

        private static bool SuppressesLocalSelfDamage(PlayerControllerB player)
        {
            if (!RocketProjectile.LocalSelfDamageSuppressed || player == null)
                return false;
            GameNetworkManager network = GameNetworkManager.Instance;
            return network != null && player == network.localPlayerController;
        }
    }
}

#pragma warning restore Harmony003
