using System;
using GameNetcodeStuff;
using UnityEngine.InputSystem;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The chainsaw's rev control (#531): <see cref="BetterArmory.ArmoryKeybinds.ChainsawRev"/>,
    /// held to rev, default LMB.
    ///
    /// <b>Why a dedicated action.</b> The rev is level-triggered: the holder's
    /// <see cref="ChainsawDriver"/> polls <see cref="IsRevHeld"/> every frame. Vanilla's use button
    /// cannot give it that: <c>ActivateItem</c>'s release edge reaches an item only when it sets
    /// <c>holdButtonUse</c> (<c>PlayerControllerB.cs:1004-1005, 1818-1825</c>), which the saw keeps
    /// off. Its own InputUtils action on the same default button reads the held state directly and
    /// lets a player rebind the rev apart from the game's use key. Vanilla's LMB press still reaches
    /// <see cref="Y4NGZWeaponBase.ItemActivate"/>, which returns at once for the saw.
    /// </summary>
    internal static class ChainsawInput
    {
        internal const string DefaultBindingPath = "<Mouse>/leftButton";

        private static InputAction Action => Plugin.Keybinds?.ChainsawRev;

        /// <summary>The rev key is down, and its press was not taken by an ammo box on the ground
        /// (<see cref="Patches.AmmoPickupPatches.UsePressTaken"/>). False when InputUtils never
        /// produced the action.</summary>
        internal static bool IsRevHeld()
        {
            try
            {
                InputAction action = Action;
                return action != null && action.IsPressed() && !Patches.AmmoPickupPatches.UsePressTaken;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Whether <paramref name="player"/> may rev right now: the gates vanilla's
        /// <c>CanUseItem</c> applies to the use button (<c>PlayerControllerB.cs:1827-1851</c>) that the
        /// reload key already mirrors (<see cref="WeaponReloadInput.OnReloadPerformed"/>), so the saw
        /// never revs from a menu, the terminal, chat, an emote or a grab.
        /// </summary>
        internal static bool CanRevNow(PlayerControllerB player)
        {
            if (player == null || player.isPlayerDead)
                return false;
            if (player.quickMenuManager != null && player.quickMenuManager.isMenuOpen)
                return false;
            return !player.isTypingChat && !player.inTerminalMenu && !player.inSpecialInteractAnimation
                && !player.isGrabbingObjectAnimation && !player.throwingObject;
        }
    }
}
