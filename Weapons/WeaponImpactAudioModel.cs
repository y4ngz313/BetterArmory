using System;

namespace Y4NGZUpgrades.Weapons
{
    internal enum WeaponImpactSoundFamily
    {
        Concrete,
        Ground,
        Tinplate,
        Metal,
        Water,
        Pottery,
        Snow,
        Soft,
        General,
        Wood,
    }

    /// <summary>Pure surface routing and non-repeating variant selection for impact audio.</summary>
    internal static class WeaponImpactAudioModel
    {
        internal static readonly WeaponImpactSoundFamily[] Families =
        {
            WeaponImpactSoundFamily.Concrete,
            WeaponImpactSoundFamily.Ground,
            WeaponImpactSoundFamily.Tinplate,
            WeaponImpactSoundFamily.Metal,
            WeaponImpactSoundFamily.Water,
            WeaponImpactSoundFamily.Pottery,
            WeaponImpactSoundFamily.Snow,
            WeaponImpactSoundFamily.Soft,
            WeaponImpactSoundFamily.General,
            WeaponImpactSoundFamily.Wood,
        };

        internal static WeaponImpactSoundFamily FamilyForSurfaceTag(string surfaceTag)
        {
            string tag = surfaceTag == null ? string.Empty : surfaceTag.Trim();
            if (tag.Length == 0 || tag.Equals("Untagged", StringComparison.OrdinalIgnoreCase))
                return WeaponImpactSoundFamily.General;

            // Exact vanilla tags, taken from the live StartOfRound table dumped 2026-08-02.
            if (tag.Equals("Concrete", StringComparison.OrdinalIgnoreCase)) return WeaponImpactSoundFamily.Concrete;
            if (tag.Equals("Gravel", StringComparison.OrdinalIgnoreCase)) return WeaponImpactSoundFamily.Ground;
            if (tag.Equals("Catwalk", StringComparison.OrdinalIgnoreCase)) return WeaponImpactSoundFamily.Tinplate;
            if (tag.Equals("Aluminum", StringComparison.OrdinalIgnoreCase)) return WeaponImpactSoundFamily.Metal;
            if (tag.Equals("Grass", StringComparison.OrdinalIgnoreCase)) return WeaponImpactSoundFamily.Ground;
            if (tag.Equals("Rock", StringComparison.OrdinalIgnoreCase)) return WeaponImpactSoundFamily.Concrete;
            if (tag.Equals("Puddle", StringComparison.OrdinalIgnoreCase)) return WeaponImpactSoundFamily.Water;
            if (tag.Equals("Tiles", StringComparison.OrdinalIgnoreCase)) return WeaponImpactSoundFamily.Pottery;
            if (tag.Equals("Snow", StringComparison.OrdinalIgnoreCase)) return WeaponImpactSoundFamily.Snow;
            if (tag.Equals("Carpet", StringComparison.OrdinalIgnoreCase)) return WeaponImpactSoundFamily.Soft;
            if (tag.Equals("Wood", StringComparison.OrdinalIgnoreCase)) return WeaponImpactSoundFamily.Wood;
            if (tag.Equals("Slime", StringComparison.OrdinalIgnoreCase)) return WeaponImpactSoundFamily.Water;
            if (tag.Equals("Tree", StringComparison.OrdinalIgnoreCase)) return WeaponImpactSoundFamily.Wood;
            if (tag.Equals("AnomalyObject", StringComparison.OrdinalIgnoreCase)) return WeaponImpactSoundFamily.General;

            string lower = tag.ToLowerInvariant();

            // Specific compound materials precede their generic base. Thus MetalCatwalk is
            // tinplate and ConcreteTile is pottery, never generic metal/concrete.
            if (lower.Contains("catwalk")
                || lower.Contains("tinplate")
                || lower.Contains("tin plate")
                || lower.StartsWith("tin_", StringComparison.Ordinal)
                || lower.StartsWith("tin-", StringComparison.Ordinal)
                || lower == "tin")
            {
                return WeaponImpactSoundFamily.Tinplate;
            }

            if (lower.Contains("pottery")
                || lower.Contains("tile")
                || lower.Contains("ceramic")
                || lower.Contains("porcelain"))
            {
                return WeaponImpactSoundFamily.Pottery;
            }

            if (lower.Contains("gravel")
                || lower.Contains("ground")
                || lower.Contains("grass")
                || lower.Contains("dirt")
                || lower.Contains("soil")
                || lower.Contains("sand")
                || lower.Contains("mud"))
            {
                return WeaponImpactSoundFamily.Ground;
            }

            if (lower.Contains("puddle")
                || lower.Contains("slime")
                || lower.Contains("water")
                || lower.Contains("liquid"))
            {
                return WeaponImpactSoundFamily.Water;
            }

            if (lower.Contains("snow") || lower.Contains("ice"))
                return WeaponImpactSoundFamily.Snow;

            if (lower.Contains("carpet")
                || lower.Contains("soft")
                || lower.Contains("fabric")
                || lower.Contains("cloth"))
            {
                return WeaponImpactSoundFamily.Soft;
            }

            if (lower.Contains("wood") || lower.Contains("tree") || lower.Contains("timber"))
                return WeaponImpactSoundFamily.Wood;

            if (lower.Contains("metal")
                || lower.Contains("alumin")
                || lower.Contains("steel")
                || lower.Contains("iron")
                || lower.Contains("grate"))
            {
                return WeaponImpactSoundFamily.Metal;
            }

            if (lower.Contains("concrete")
                || lower.Contains("rock")
                || lower.Contains("stone")
                || lower.Contains("brick"))
            {
                return WeaponImpactSoundFamily.Concrete;
            }

            return WeaponImpactSoundFamily.General;
        }

        internal static int VariantCount(WeaponImpactSoundFamily family)
        {
            switch (family)
            {
                case WeaponImpactSoundFamily.Pottery:
                case WeaponImpactSoundFamily.Soft:
                case WeaponImpactSoundFamily.Wood:
                    return 4;
                default:
                    return 5;
            }
        }

        internal static string AddressFor(WeaponImpactSoundFamily family, int zeroBasedVariant)
        {
            int count = VariantCount(family);
            if (zeroBasedVariant < 0 || zeroBasedVariant >= count)
                throw new ArgumentOutOfRangeException(nameof(zeroBasedVariant));

            return $"Y4NGZ_ImpactAudio_{family}_{zeroBasedVariant + 1:00}";
        }

        internal static int ChooseNonRepeatingIndex(int variantCount, int previousIndex, int entropy)
        {
            if (variantCount <= 0)
                return -1;
            if (variantCount == 1)
                return 0;

            if (previousIndex < 0 || previousIndex >= variantCount)
                return PositiveModulo(entropy, variantCount);

            int candidate = PositiveModulo(entropy, variantCount - 1);
            return candidate >= previousIndex ? candidate + 1 : candidate;
        }

        private static int PositiveModulo(int value, int divisor)
        {
            int result = value % divisor;
            return result < 0 ? result + divisor : result;
        }
    }
}
