using System;
using GameNetcodeStuff;
using UnityEngine.InputSystem;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The reload key for every Y4NGZ weapon.
    ///
    /// <b>What this replaced.</b> Reload used to ride on vanilla's right-interact edge — the
    /// <c>ItemTertiaryUse</c> action, whose stock binding is RMB — because the weapons are built on
    /// (or modelled after) <c>ShotgunItem</c>, and that is how the vanilla shotgun reloads. There was
    /// no Y4NGZ binding to change: the key was vanilla's, shared with every other item in the game.
    /// So the binding is introduced here, on <see cref="BetterArmory.ArmoryKeybinds.ReloadWeapon"/>, defaulting
    /// to <c>R</c> and rebindable from the InputUtils controls menu like the mod's other keys.
    ///
    /// <b>RMB no longer reloads our weapons.</b> Leaving both live would make the control tip a lie
    /// and quietly reserve the right mouse button, which a later aim-down-sights pass wants. The
    /// suppression is owner-side only (<see cref="AcceptRightInteractReload"/>): the interact-LR RPC
    /// still replicates to remote clients, where the reload branch is a no-op or drives visuals, and
    /// it self-disables if InputUtils never produced the action, so a failed keybind cannot leave a
    /// weapon with no way to reload at all.
    /// </summary>
    internal static class WeaponReloadInput
    {
        internal const string DefaultBindingPath = "<Keyboard>/r";
        private const string FallbackKeyLabel = "R";

        /// <summary>True only for the duration of the local dispatch below, so the reload branch can
        /// tell "the player pressed the reload key" from "the player pressed right-interact".</summary>
        private static bool _dispatching;

        private static InputAction Action => Plugin.Keybinds?.ReloadWeapon;

        /// <summary>
        /// Whether a right-interact edge should still be allowed to start a reload on the owner.
        /// False once the dedicated key exists — that key is then the only way to reload.
        /// </summary>
        internal static bool AcceptRightInteractReload => _dispatching || Action == null;

        /// <summary>Live label for the bound key, for control tips ("R", "MMB", "NUM5", ...).</summary>
        internal static string KeyLabel
        {
            get
            {
                try
                {
                    InputAction action = Action;
                    if (action == null || action.bindings.Count == 0)
                        return FallbackKeyLabel;

                    string path = action.bindings[0].effectivePath;
                    if (string.IsNullOrEmpty(path))
                        return FallbackKeyLabel;

                    int slash = path.LastIndexOf('/');
                    string leaf = slash >= 0 && slash < path.Length - 1 ? path.Substring(slash + 1) : path;
                    return string.IsNullOrEmpty(leaf) ? FallbackKeyLabel : leaf.ToUpperInvariant();
                }
                catch (Exception)
                {
                    return FallbackKeyLabel;
                }
            }
        }

        /// <summary>"Reload" -> "Reload : [R]". Used both when the Item's tooltip array is authored
        /// and whenever it is refreshed, so a rebind shows up without a restart.</summary>
        internal static string Tooltip(string verb) => verb + " : [" + KeyLabel + "]";

        /// <summary>
        /// Rewrite every reload line in an <c>Item.toolTips</c> array in place. Matches on the verb
        /// rather than the whole string because the three cloned weapons word theirs differently
        /// ("Reload", "Reload fuel", "Reload grenades").
        /// </summary>
        internal static void ApplyReloadTooltips(string[] tips)
        {
            if (tips == null)
                return;

            for (int i = 0; i < tips.Length; i++)
            {
                string tip = tips[i];
                if (string.IsNullOrEmpty(tip) || !tip.StartsWith("Reload", StringComparison.Ordinal))
                    continue;

                int separator = tip.IndexOf(" : ", StringComparison.Ordinal);
                if (separator <= 0)
                    continue;

                tips[i] = Tooltip(tip.Substring(0, separator));
            }
        }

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

                PlayerControllerB player = StartOfRound.Instance?.localPlayerController
                    ?? GameNetworkManager.Instance?.localPlayerController;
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
