using LethalCompanyInputUtils.Api;
using UnityEngine.InputSystem;

namespace BetterArmory
{
    /// <summary>
    /// Better Armory's InputUtils action set (#266). It carries exactly one action, moved out of
    /// <c>Y4NGZUpgrades.Gui.IngameKeybinds</c>: the reload every Y4NGZ weapon uses.
    ///
    /// The action NAME is kept verbatim ("[Y4NGZ] Reload Weapon") along with its default binding, so
    /// a player who rebound reload keeps that bind — InputUtils persists rebinds under the action
    /// name inside its own per-plugin file.
    /// </summary>
    public class ArmoryKeybinds : LcInputActions
    {
        /// <summary>Reload for every Y4NGZ weapon. See
        /// <see cref="Y4NGZUpgrades.Weapons.WeaponReloadInput"/> for why this exists and what it
        /// replaced (vanilla's right-interact / RMB edge).</summary>
        [InputAction(Y4NGZUpgrades.Weapons.WeaponReloadInput.DefaultBindingPath, Name = "[Y4NGZ] Reload Weapon")]
        public InputAction ReloadWeapon { get; set; } = null!;
    }
}
