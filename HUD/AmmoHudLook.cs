using System;
using BetterArmory.Ui;

namespace Y4NGZUpgrades.HUD
{
    /// <summary>
    /// The ammo / throwable row's stock colours, derived from the palette accent (the row ink) and,
    /// for the Vanilla theme's digits, the palette white. Under the Vanilla colour preset the accent is
    /// the authored Vanilla table's, the stock stamina meter's ink. Unity-free so checks can pin the
    /// stock output. The row always draws this look; a HUD theme restyles it through its
    /// <c>HudSurface.AmmoRow</c> slot instead (#1523). The rules keep the size they are built with, the
    /// plates stay disabled and the headings are the literal "AMMO" / "REV".
    /// </summary>
    internal readonly struct AmmoHudLook : IEquatable<AmmoHudLook>
    {
        internal const float StockRuleAlpha = 0.72f;
        internal const float StockRevBackAlpha = 0.3f;

        // Effective 1080p px of the shared vanilla text recipe (Small / Digits); Y4NGZCompany's Core
        // VanillaHudText holds the same numbers. BetterArmory keeps its own copy so it takes no dependency.
        internal const float HeadingFontSize = 16f;
        internal const float NumbersFontSize = 31f;

        internal readonly HudRgba Heading, Numbers, Badge, Glyph, RevFill, RevBack, Rule;

        private AmmoHudLook(
            HudRgba heading,
            HudRgba numbers,
            HudRgba badge,
            HudRgba glyph,
            HudRgba revFill,
            HudRgba revBack,
            HudRgba rule)
        {
            Heading = heading;
            Numbers = numbers;
            Badge = badge;
            Glyph = glyph;
            RevFill = revFill;
            RevBack = revBack;
            Rule = rule;
        }

        /// <summary>
        /// The stock look for <paramref name="paletteAccent"/>, the row ink. Under the Vanilla HUD theme the
        /// digits are <paramref name="paletteWhite"/> at the ink's alpha, like the vanilla clock and the Minimal
        /// control tips, and the <c>AMMO</c> heading keeps the ink (#1523 W8-A). Hairline recolours the digits
        /// through its AmmoRow slot, so there the digits keep the ink as they always did.
        /// </summary>
        internal static AmmoHudLook Stock(HudRgba paletteAccent, HudRgba paletteWhite, bool vanillaTheme)
        {
            HudRgba numbers = vanillaTheme ? paletteWhite.WithAlpha(paletteAccent.A) : paletteAccent;
            return new AmmoHudLook(
                paletteAccent,
                numbers,
                paletteAccent,
                paletteAccent,
                paletteAccent,
                paletteAccent.WithAlpha(StockRevBackAlpha),
                paletteAccent.WithAlpha(StockRuleAlpha));
        }

        public bool Equals(AmmoHudLook other)
        {
            return Heading.Equals(other.Heading)
                   && Numbers.Equals(other.Numbers)
                   && Badge.Equals(other.Badge)
                   && Glyph.Equals(other.Glyph)
                   && RevFill.Equals(other.RevFill)
                   && RevBack.Equals(other.RevBack)
                   && Rule.Equals(other.Rule);
        }

        public override bool Equals(object obj)
        {
            return obj is AmmoHudLook other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = hash * 31 + Heading.GetHashCode();
                hash = hash * 31 + Numbers.GetHashCode();
                hash = hash * 31 + Badge.GetHashCode();
                hash = hash * 31 + Glyph.GetHashCode();
                hash = hash * 31 + RevFill.GetHashCode();
                hash = hash * 31 + RevBack.GetHashCode();
                hash = hash * 31 + Rule.GetHashCode();
                return hash;
            }
        }

        public static bool operator ==(AmmoHudLook left, AmmoHudLook right) => left.Equals(right);

        public static bool operator !=(AmmoHudLook left, AmmoHudLook right) => !left.Equals(right);
    }
}
