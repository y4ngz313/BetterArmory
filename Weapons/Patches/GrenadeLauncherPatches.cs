using GameNetcodeStuff;
using HarmonyLib;

#pragma warning disable Harmony003

namespace Y4NGZUpgrades.Weapons.Patches
{
    /// <summary>
    /// 40mm Grenade Launcher lifecycle cleanup and self-damage suppression switch.
    /// Mirrors <see cref="RocketPatches"/>.
    /// </summary>
    [HarmonyPatch]
    internal static class GrenadeLauncherPatches
    {
        internal static void OnRoundStarted()
        {
            GrenadeLauncherProjectile.DestroyAllActive();
        }

        internal static void OnShipLeft()
        {
            GrenadeLauncherProjectile.DestroyAllActive();
        }

        internal static void OnEndOfGame()
        {
            GrenadeLauncherProjectile.DestroyAllActive();
        }

        internal static void OnDisconnected()
        {
            GrenadeLauncherNet.Reset();
            GrenadeLauncherProjectile.ResetSession();
        }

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
            if (!GrenadeLauncherProjectile.LocalSelfDamageSuppressed || player == null)
                return false;
            GameNetworkManager network = GameNetworkManager.Instance;
            return network != null && player == network.localPlayerController;
        }
    }
}

#pragma warning restore Harmony003
