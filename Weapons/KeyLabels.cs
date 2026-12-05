using System;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>The actions whose key a prompt can name. Interact, ActivateItem and ItemSecondaryUse
    /// are vanilla's; the rest are <see cref="BetterArmory.ArmoryKeybinds"/>. The names are what a
    /// <see cref="KeyLabels.Resolve(string)"/> template writes inside braces.</summary>
    internal enum KeyAction
    {
        Interact,
        ActivateItem,
        ItemSecondaryUse,
        ReloadWeapon,
        ChainsawRev,
        SwitchThrowable,
        Throw,
        PortalGrab,
    }

    /// <summary>
    /// The one place a prompt learns the key an action is bound to. The binding of the device in use
    /// (0 keyboard and mouse, 1 controller, the first when the action has no other) is read off the
    /// live action: vanilla's from <see cref="InputSystem.actions"/>, the asset vanilla subscribes
    /// its input on (PlayerControllerB.cs:995-1005) and loads rebinds into (IngamePlayerSettings.cs:196,
    /// 794), the rest from <see cref="BetterArmory.Plugin.Keybinds"/>. The text rules are in
    /// <see cref="KeyLabelText"/>.
    ///
    /// Bindings are read at most once a second and at once when the device flips; a label is rebuilt
    /// only when its effective path changed, so a per-frame caller allocates nothing while the
    /// bindings hold. An action that does not exist (InputUtils failed, settings not loaded yet)
    /// shows its default binding.
    /// </summary>
    internal static class KeyLabels
    {
        private const float RereadSeconds = 1f;

        // Indexed by KeyAction.
        private static readonly string[] DefaultPaths =
        {
            "<Keyboard>/e",
            "<Mouse>/leftButton",
            "<Keyboard>/q",
            WeaponReloadInput.DefaultBindingPath,
            ChainsawInput.DefaultBindingPath,
            ThrowableSelector.DefaultSwitchBindingPath,
            ThrowableSelector.DefaultThrowBindingPath,
            BetterArmory.ArmoryKeybinds.DefaultPortalGrabBindingPath,
        };

        private static readonly string[] VanillaNames = { "Interact", "ActivateItem", "ItemSecondaryUse" };
        private static readonly string[] Paths = new string[DefaultPaths.Length];
        private static readonly string[] Labels = new string[DefaultPaths.Length];
        private static readonly string[] TipLabels = new string[DefaultPaths.Length];
        private static readonly Func<string, string> LabelOfName = LabelOf;
        private static readonly Func<string, string> TipLabelOfName = TipLabelOf;

        private static float _rereadAt = float.NegativeInfinity;
        private static bool _controller;

        /// <summary>The action's label ("F", "LMB", "RT"), or "" while it has no binding.</summary>
        internal static string Of(KeyAction action)
        {
            Refresh();
            return Labels[(int)action];
        }

        /// <summary>The label a vanilla-drawn tip or hover line shows: <see cref="KeyLabelText.Shield"/>ed so
        /// vanilla's token rewrite leaves it alone, "Unbound" while the action has no binding.</summary>
        internal static string Shown(KeyAction action)
        {
            Refresh();
            return TipLabels[(int)action];
        }

        /// <summary>Prose with every <c>{Action}</c> replaced by its key, for text vanilla does not rewrite
        /// (a terminal page, an ammo readout); braces that name no action stay as written.</summary>
        internal static string Resolve(string template) => KeyLabelText.Resolve(template, LabelOfName);

        /// <summary>A control tip or hover line with every <c>{Action}</c> replaced by its <see cref="Shown"/>
        /// label; braces that name no action stay as written.</summary>
        internal static string ResolveTip(string template) => KeyLabelText.Resolve(template, TipLabelOfName);

        /// <summary>A new array of <paramref name="templates"/> resolved by <see cref="ResolveTip"/>, or null
        /// for null. The templates stay as authored, so the next resolve follows a rebind.</summary>
        internal static string[] ResolveTips(string[] templates)
        {
            if (templates == null)
                return null;

            var lines = new string[templates.Length];
            for (int i = 0; i < lines.Length; i++)
                lines[i] = ResolveTip(templates[i]);
            return lines;
        }

        private static string LabelOf(string name) =>
            Enum.TryParse(name, out KeyAction action) && Enum.IsDefined(typeof(KeyAction), action) ? Of(action) : null;

        private static string TipLabelOf(string name) =>
            Enum.TryParse(name, out KeyAction action) && Enum.IsDefined(typeof(KeyAction), action) ? Shown(action) : null;

        private static void Refresh()
        {
            StartOfRound round = StartOfRound.Instance;
            bool controller = round != null && round.localPlayerUsingController;
            float now = Time.unscaledTime;
            if (controller == _controller && now < _rereadAt)
                return;

            _controller = controller;
            _rereadAt = now + RereadSeconds;
            for (int i = 0; i < Labels.Length; i++)
                Read(i, controller);
        }

        private static void Read(int index, bool controller)
        {
            string path = null;
            InputAction action = null;
            int bindingIndex = 0;
            try
            {
                action = Find((KeyAction)index);
                if (action != null)
                {
                    var bindings = action.bindings;
                    bindingIndex = controller && bindings.Count > 1 ? 1 : 0;
                    path = bindings.Count == 0 ? string.Empty : bindings[bindingIndex].effectivePath ?? string.Empty;
                }
            }
            catch (Exception)
            {
                path = null;
            }

            if (Labels[index] != null && string.Equals(path, Paths[index], StringComparison.Ordinal))
                return;

            string display = null;
            if (!string.IsNullOrEmpty(path))
            {
                try
                {
                    display = action.GetBindingDisplayString(bindingIndex);
                }
                catch (Exception)
                {
                }
            }

            Paths[index] = path;
            string label = path == null ? KeyLabelText.Label(null, DefaultPaths[index]) : KeyLabelText.Label(display, path);
            Labels[index] = label;
            TipLabels[index] = label.Length == 0 ? KeyLabelText.Unbound : KeyLabelText.Shield(label);
        }

        private static InputAction Find(KeyAction action)
        {
            BetterArmory.ArmoryKeybinds keys = BetterArmory.Plugin.Keybinds;
            switch (action)
            {
                case KeyAction.ReloadWeapon: return keys?.ReloadWeapon;
                case KeyAction.ChainsawRev: return keys?.ChainsawRev;
                case KeyAction.SwitchThrowable: return keys?.SwitchThrowable;
                case KeyAction.Throw: return keys?.Throw;
                case KeyAction.PortalGrab: return keys?.PortalGrab;
                default:
                    InputActionAsset actions = InputSystem.actions;
                    return actions != null ? actions.FindAction(VanillaNames[(int)action]) : null;
            }
        }
    }
}
