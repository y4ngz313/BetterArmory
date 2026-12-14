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
    ///
    /// <b>Body claims (#660).</b> <see cref="ClaimPlayerBody"/> and <see cref="ReleasePlayerBody"/>
    /// let another mod that drives a player's body (Contracted's payload cart, owner id
    /// <c>"Contracted.PayloadCart"</c>) take it from the weapon presentation and hand it back.
    /// Callers bind both by reflection (type <c>Y4NGZUpgrades.Weapons.ArmoryPresentationApi</c>,
    /// assembly <c>BetterArmory</c>, parameters <c>(PlayerControllerB, string)</c>); absent Better
    /// Armory is a silent no-op on their side. New members only, so the protocol stays 1.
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

        /// <summary>
        /// Another mod is about to drive this player's body (pose, animator, arms). Better Armory
        /// stops its first- and third-person presentation for the player immediately
        /// (synchronously, before this call returns) and does not start one again while any claim
        /// on the player is held. Per player and per client: a caller posing a REMOTE player on an
        /// observing client claims that remote player on that client. Idempotent per
        /// (player, owner); a null player or empty owner id is a no-op; never throws.
        /// </summary>
        public static void ClaimPlayerBody(PlayerControllerB player, string ownerId)
        {
            if (player == null || string.IsNullOrEmpty(ownerId))
                return;

            try
            {
                ForeignBodyOwnership.Claim(player, ownerId);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning(
                    $"[ArmoryPresentationApi] body claim failed safely: {ex.Message}");
            }
        }

        /// <summary>
        /// The owner has restored the body. When no claim (and no vanilla foreign owner) remains
        /// and the player still holds a Better Armory weapon, Better Armory re-acquires its
        /// presentation by itself (no re-equip needed) after a short settle. Idempotent per
        /// (player, owner); a null player or empty owner id is a no-op; never throws. Better Armory
        /// drops every claim at round end and disconnect as a safety net only.
        /// </summary>
        public static void ReleasePlayerBody(PlayerControllerB player, string ownerId)
        {
            if (player == null || string.IsNullOrEmpty(ownerId))
                return;

            try
            {
                ForeignBodyOwnership.Release(player, ownerId);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning(
                    $"[ArmoryPresentationApi] body release failed safely: {ex.Message}");
            }
        }

        /// <summary>
        /// True while Better Armory is intentionally keeping <paramref name="item"/>'s world mesh
        /// hidden for <paramref name="player"/> during first-person presentation, a full-body
        /// interruption, or the return to a calibrated third-person grip.
        /// </summary>
        public static bool ShouldSuppressHeldItemWorldMesh(PlayerControllerB player, GrabbableObject item)
        {
            if (player == null || item == null)
                return false;

            try
            {
                return WeaponFirstPersonAnimation.IsSuppressingWorldVisualsFor(player, item) ||
                    WeaponThirdPersonAnimation.IsSuppressingWorldVisualsFor(player, item);
            }
            catch
            {
                return false;
            }
        }
    }
}
