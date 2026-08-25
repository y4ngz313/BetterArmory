using System;
using GameNetcodeStuff;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// <b>The public seam for tearing a weapon's presentation down</b> (#267).
    ///
    /// Y4NGZUpgrades' held-item stow hands the player's body back to vanilla before it writes the
    /// pocket animator parameters, and a live weapon presentation must end HARD for that to work:
    /// <c>PocketItem</c> only starts its graceful exit, so the session keeps the interaction API's
    /// body-animator and local-arms leases through the blend and the next ability is rejected as
    /// <c>interaction_resource_busy</c>. Both stops moved here with the animation code, so the stow
    /// asks by name.
    ///
    /// With Better Armory absent there is no weapon presentation to stop and the stow proceeds
    /// straight to its own interaction release, which is exactly what it did before weapons existed.
    /// </summary>
    public static class ArmoryPresentationApi
    {
        /// <summary>See <see cref="WeaponHostingApi.ProtocolVersion"/> for the contract.</summary>
        public const int ProtocolVersion = 1;

        /// <summary>
        /// Ends the first- and third-person weapon presentations for <paramref name="player"/>
        /// immediately. Safe to call for a player holding nothing.
        /// </summary>
        public static void StopPresentationForHeldItemStow(PlayerControllerB player)
        {
            if (player == null)
                return;

            try
            {
                WeaponFirstPersonAnimation.StopForHeldItemStow(player);
                WeaponThirdPersonAnimation.StopForHeldItemStow(player);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning(
                    $"[ArmoryPresentationApi] stow presentation stop failed safely: {ex.Message}");
            }
        }
    }
}
