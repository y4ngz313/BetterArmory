using System;
using GameNetcodeStuff;
using UnityEngine.InputSystem;
using Y4NGZUpgrades.HUD;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The reload key for every Y4NGZ weapon.
    ///
    /// <b>What this replaced.</b> Reload used to ride on vanilla's right-interact edge — the
    /// <c>ItemTertiaryUse</c> action, whose stock binding is E (<c>&lt;Keyboard&gt;/e</c>; Q is
    /// <c>ItemSecondaryUse</c> and RMB is vanilla's <c>PingScan</c>, per the binding table in the
    /// game's own input asset, <c>Lethal Company_Data/globalgamemanagers.assets</c>) — because the
    /// weapons are built on (or modelled after) <c>ShotgunItem</c>, and that is how the vanilla
    /// shotgun reloads. There was no Y4NGZ binding to change: the key was vanilla's, shared with
    /// every other item in the game.
    /// So the binding is introduced here, on <see cref="BetterArmory.ArmoryKeybinds.ReloadWeapon"/>, defaulting
    /// to <c>R</c> and rebindable from the InputUtils controls menu like the mod's other keys.
    ///
    /// <b>Right-interact (E) no longer reloads our weapons.</b> Leaving both live would make the
    /// control tip a lie and quietly reserve vanilla's E on every Y4NGZ weapon. The
    /// suppression is owner-side only (<see cref="AcceptRightInteractReload"/>): the interact-LR RPC
    /// still replicates to remote clients, where the reload branch is a no-op or drives visuals, and
    /// it self-disables if InputUtils never produced the action, so a failed keybind cannot leave a
    /// weapon with no way to reload at all.
    /// </summary>
    internal static class WeaponReloadInput
    {
        internal const string DefaultBindingPath = "<Keyboard>/r";

        /// <summary>True only for the duration of the local dispatch below, so the reload branch can
        /// tell "the player pressed the reload key" from "the player pressed right-interact".</summary>
        private static bool _dispatching;

        private static InputAction Action => Plugin.Keybinds?.ReloadWeapon;

        /// <summary>
        /// Whether a right-interact edge should still be allowed to start a reload on the owner.
        /// False once the dedicated key exists — that key is then the only way to reload.
        /// </summary>
        internal static bool AcceptRightInteractReload => _dispatching || Action == null;

        /// <summary>True only while the reload key itself is being dispatched: what lets the
        /// chainsaw's pull (#531) answer R and never E, which reaches the same right-interact
        /// branch, nor the no-keybind fallback above.</summary>
        internal static bool IsReloadKeyDispatch => _dispatching;

        /// <summary>
        /// Mirrors <c>PlayerControllerB.ItemTertiaryUse_performed</c> gate for gate — that method is
        /// what the right-interact edge used to run through, and reproducing its guards is what keeps
        /// reload from firing mid-grab, mid-emote, in the terminal or while typing in chat. Only Y4NGZ
        /// weapons are dispatched to, so the key stays inert for every other held item.
        /// </summary>
        internal static void OnReloadPerformed(InputAction.CallbackContext context)
        {
            try
            {
                if (!context.performed)
                    return;

                PlayerControllerB player = LocalPlayerLookup.Resolve();
                if (player == null || !player.IsOwner || !player.isPlayerControlled)
                    return;
                if (player.IsServer && !player.isHostPlayerObject)
                    return;
                if (!player.equippedUsableItemQE)
                    return;
                if (player.isGrabbingObjectAnimation || player.isTypingChat || player.inTerminalMenu
                    || player.inSpecialInteractAnimation || player.throwingObject)
                {
                    return;
                }
                if (player.timeSinceSwitchingSlots < 0.2f)
                    return;

                GrabbableObject held = player.currentlyHeldObjectServer;
                if (held == null || held.GetComponent<IY4NGZFpWeapon>() == null)
                    return;
                // A melee swing (#675) has no reload: the key stays inert for it, as for every
                // item that is not a Y4NGZ weapon.
                if (held is Y4NGZWeaponBase native && native.Config != null
                    && native.Config.FireMode == WeaponFireMode.MeleeSwing)
                    return;
                // A weapon that cannot reload (#675, the Extinguisher) leaves the key inert the
                // same way.
                if (held is Y4NGZWeaponBase reloadable && reloadable.Config != null
                    && !WeaponReloadGate.AllowsReloadKey(reloadable.Config.CanReload))
                    return;

                player.timeSinceSwitchingSlots = 0f;
                _dispatching = true;
                try
                {
                    held.ItemInteractLeftRightOnClient(right: true);
                }
                finally
                {
                    _dispatching = false;
                }
            }
            catch (Exception e)
            {
                _dispatching = false;
                Plugin.Log?.LogError($"[Y4NGZWeapons] Reload keybind dispatch threw: {e}");
            }
        }
    }
}
