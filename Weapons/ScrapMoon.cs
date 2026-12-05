using System;
using System.Collections.Generic;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// One moon as an external weapon's per-moon interior scrap weight sees it (#712,
    /// <see cref="ExternalWeapon.InteriorMoonWeight"/>). It names no DawnLib type, so the weapon's own
    /// matching stays free of DawnLib; <see cref="DawnLibCompat"/> builds it from the moon DawnLib is
    /// weighting, each time it asks.
    /// </summary>
    internal sealed class ScrapMoon
    {
        internal ScrapMoon(string displayName, IReadOnlyList<string> names, IReadOnlyList<string> tags)
        {
            DisplayName = displayName ?? string.Empty;
            Names = names ?? Array.Empty<string>();
            Tags = tags ?? Array.Empty<string>();
        }

        /// <summary>The planet name without its number (<c>Titan</c>, <c>New Moon</c>), for log lines.</summary>
        internal string DisplayName { get; }

        /// <summary>Every name a moon entry may match, none blank, none repeated, in this order: the planet
        /// name with its level number stripped (<c>Titan</c>, <c>New Moon</c>; <see cref="StripLevelNumber"/>),
        /// DawnLib's letters-only numberless name (<c>NewMoon</c>), the full planet name (<c>8 Titan</c>),
        /// DawnLib's key name (<c>titan</c>) and its full key (<c>lethal_company:titan</c>).</summary>
        internal IReadOnlyList<string> Names { get; }

        /// <summary>Every tag a tag entry may match, none blank, none repeated: each of the moon's
        /// DawnLib tags as its key name (<c>wasteland</c>) and as its full key
        /// (<c>lethal_company:wasteland</c>).</summary>
        internal IReadOnlyList<string> Tags { get; }

        /// <summary>Strips the vanilla level number from a planet name: after trimming, a leading run of ASCII
        /// digits followed by whitespace goes (<c>8 Titan</c> becomes <c>Titan</c>, <c>123 New Moon</c> becomes
        /// <c>New Moon</c>), while <c>Asteroid-13</c>, <c>13Moon</c> and a bare <c>123</c> stay as they are.</summary>
        internal static string StripLevelNumber(string planetName)
        {
            if (planetName == null)
                return null;

            string trimmed = planetName.Trim();
            int digits = 0;
            while (digits < trimmed.Length && trimmed[digits] >= '0' && trimmed[digits] <= '9')
                digits++;
            if (digits == 0 || digits == trimmed.Length || !char.IsWhiteSpace(trimmed[digits]))
                return trimmed;

            return trimmed.Substring(digits).TrimStart();
        }
    }
}
