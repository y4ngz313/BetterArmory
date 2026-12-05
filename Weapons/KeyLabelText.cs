using System;
using System.Text;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Engine-free text rules behind <see cref="KeyLabels"/>: how a binding reads as a label, and how
    /// a control tip or a line of prose names the keys it refers to. A template names an action as
    /// <c>{ActivateItem}</c>; "Fire : [{ActivateItem}]" reads "Fire : [LMB]" with the default binding.
    /// </summary>
    internal static class KeyLabelText
    {
        /// <summary>What a template shows for an action with no binding.</summary>
        internal const string Unbound = "Unbound";

        /// <summary>
        /// A binding's label, upper-cased: mouse buttons read LMB, RMB or MMB, otherwise the display
        /// string the game's input layer gives (<paramref name="displayString"/>, layout-aware),
        /// otherwise the path's leaf ("&lt;Keyboard&gt;/f" reads F). "" for an empty
        /// <paramref name="path"/>: nothing is bound.
        /// </summary>
        internal static string Label(string displayString, string path)
        {
            if (string.IsNullOrEmpty(path))
                return string.Empty;

            int slash = path.LastIndexOf('/');
            string leaf = slash >= 0 && slash < path.Length - 1 ? path.Substring(slash + 1) : path;
            if (path.StartsWith("<Mouse>/", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(leaf, "leftButton", StringComparison.OrdinalIgnoreCase))
                    return "LMB";
                if (string.Equals(leaf, "rightButton", StringComparison.OrdinalIgnoreCase))
                    return "RMB";
                if (string.Equals(leaf, "middleButton", StringComparison.OrdinalIgnoreCase))
                    return "MMB";
            }

            return (string.IsNullOrWhiteSpace(displayString) ? leaf : displayString.Trim()).ToUpperInvariant();
        }

        /// <summary>
        /// <paramref name="template"/> with each <c>{Name}</c> replaced by <paramref name="labelOf"/>'s
        /// answer for Name: "" reads <see cref="Unbound"/>, null leaves the braces as written.
        /// </summary>
        internal static string Resolve(string template, Func<string, string> labelOf)
        {
            if (string.IsNullOrEmpty(template) || template.IndexOf('{') < 0)
                return template;

            var text = new StringBuilder(template.Length + 8);
            int copied = 0;
            int open = template.IndexOf('{');
            while (open >= 0)
            {
                int close = template.IndexOf('}', open + 1);
                if (close < 0)
                    break;

                string label = labelOf(template.Substring(open + 1, close - open - 1));
                if (label != null)
                {
                    text.Append(template, copied, open - copied).Append(label.Length == 0 ? Unbound : label);
                    copied = close + 1;
                }

                open = template.IndexOf('{', close + 1);
            }

            return text.Append(template, copied, template.Length - copied).ToString();
        }

        /// <summary>
        /// A label as vanilla's control-tip and hover code leaves it. That code rewrites the exact
        /// tokens [E] [Q] [G] [F] [Z] [LMB] [RMB] (HUDManager.ChangeControlTip and ChangeControlTipMultiple,
        /// PlayerControllerB.SetHoverTipAndCurrentInteractTrigger): [RMB] reads [LMB] on a keyboard, the others
        /// become a pad glyph. A label that spells one gets an empty rich-text tag in front, which the
        /// text draws as nothing and the exact-match rewrite no longer finds.
        /// </summary>
        internal static string Shield(string label)
        {
            switch (label)
            {
                case "E":
                case "Q":
                case "G":
                case "F":
                case "Z":
                case "LMB":
                case "RMB":
                    return "<b></b>" + label;
                default:
                    return label;
            }
        }
    }
}
