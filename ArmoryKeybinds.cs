using System;
using LethalCompanyInputUtils.Api;
using UnityEngine.InputSystem;

namespace BetterArmory
{
    /// <summary>
    /// Better Armory's InputUtils action set (#266). The reload every Y4NGZ weapon uses, moved out
    /// of <c>Y4NGZUpgrades.Gui.IngameKeybinds</c>, the chainsaw's rev (#531), the throwable
    /// switch (#543), the throw and the Portal Gun's grab/drop (#622).
    ///
    /// The action NAMES are persisted: InputUtils stores rebinds under the action name inside its
    /// own per-plugin file. "[Y4NGZ] Reload Weapon" is kept verbatim along with its default binding
    /// so a player who rebound reload keeps that bind; "[Y4NGZ] Chainsaw Rev", "[Y4NGZ] Switch
    /// Throwable", "[Y4NGZ] Throw Throwable" and "[Y4NGZ] Portal Gun: grab / drop" must stay stable
    /// for the same reason.
    /// </summary>
    public class ArmoryKeybinds : LcInputActions
    {
        /// <summary>Reload for every Y4NGZ weapon. See
        /// <see cref="Y4NGZUpgrades.Weapons.WeaponReloadInput"/> for why this exists and what it
        /// replaced (vanilla's right-interact edge, stock E).</summary>
        [InputAction(Y4NGZUpgrades.Weapons.WeaponReloadInput.DefaultBindingPath, Name = "[Y4NGZ] Reload Weapon")]
        public InputAction ReloadWeapon { get; set; } = null!;

        /// <summary>Held to rev the chainsaw (#531), polled every frame by its driver. See
        /// <see cref="Y4NGZUpgrades.Weapons.ChainsawInput"/> for why the rev has its own action.</summary>
        [InputAction(Y4NGZUpgrades.Weapons.ChainsawInput.DefaultBindingPath, Name = "[Y4NGZ] Chainsaw Rev")]
        public InputAction ChainsawRev { get; set; } = null!;

        /// <summary>Cycles the active throwable that <see cref="Throw"/> launches (#543). No effect
        /// while 'Storage / Mode' keeps throwables as inventory items: a held throwable is thrown with
        /// left click. See <see cref="Y4NGZUpgrades.Weapons.ThrowableSelector"/>.</summary>
        [InputAction(Y4NGZUpgrades.Weapons.ThrowableSelector.DefaultSwitchBindingPath, Name = "[Y4NGZ] Switch Throwable")]
        public InputAction SwitchThrowable { get; set; } = null!;

        /// <summary>Held to throw one of the active throwable from the persistent reserve while holding
        /// anything. No effect while 'Storage / Mode' keeps throwables as inventory items: a held
        /// throwable is thrown with left click. See <see cref="Y4NGZUpgrades.Weapons.ThrowableSelector"/>.</summary>
        [InputAction(Y4NGZUpgrades.Weapons.ThrowableSelector.DefaultThrowBindingPath, Name = "[Y4NGZ] Throw Throwable")]
        public InputAction Throw { get; set; } = null!;

        /// <summary>Default binding of the Portal Gun's grab/drop action: right mouse.</summary>
        internal const string DefaultPortalGrabBindingPath = "<Mouse>/rightButton";

        /// <summary>Grabs or drops the Portal Gun's held scrap (#622), polled only while equipped.</summary>
        [InputAction(DefaultPortalGrabBindingPath, Name = "[Y4NGZ] Portal Gun: grab / drop")]
        public InputAction PortalGrab { get; set; } = null!;

        /// <summary>Whether this control belongs to the live grab/drop action (#622). Missing
        /// keybinds, an unbound action or a failed input read never reserve vanilla's scan.</summary>
        internal static bool IsPortalGrabControl(InputControl control)
        {
            if (control == null)
                return false;

            try
            {
                InputAction action = BetterArmory.Plugin.Keybinds?.PortalGrab;
                if (action == null)
                    return false;

                var controls = action.controls;
                for (int i = 0; i < controls.Count; i++)
                    if (controls[i] == control)
                        return true;
                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
