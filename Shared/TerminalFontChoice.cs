using System;
using System.Collections.Generic;

namespace Y4NGZUpgrades.Gui
{
    /// <summary>One loaded TMP font asset, reduced to the facts the chooser needs.</summary>
    internal readonly struct TerminalFontCandidate
    {
        public TerminalFontCandidate(string name, string renderMode, bool hasAtlas, bool coversProbe)
        {
            Name = name;
            RenderMode = renderMode;
            HasAtlas = hasAtlas;
            CoversProbe = coversProbe;
        }

        /// <summary>The asset's <c>TMP_FontAsset.name</c>.</summary>
        public string Name { get; }

        /// <summary><c>TMP_FontAsset.atlasRenderMode.ToString()</c>, e.g. "SDFAA" or "RASTER".</summary>
        public string RenderMode { get; }

        /// <summary>The atlas texture is present and the glyph table is not empty.</summary>
        public bool HasAtlas { get; }

        /// <summary>Every <see cref="TerminalFontChoice.ProbeText"/> character is in the character table.</summary>
        public bool CoversProbe { get; }
    }

    /// <summary>Picks the vanilla 3270 font asset with a real distance-field atlas, never by name alone.</summary>
    internal static class TerminalFontChoice
    {
        /// <summary>Name fragment every vanilla 3270 terminal font asset carries.</summary>
        public const string FamilyToken = "3270";

        /// <summary>Characters the player menu draws; a candidate covering them all is preferred.</summary>
        public const string ProbeText = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789 $/%+-:()";

        /// <summary>True when the asset name belongs to the 3270 family (ordinal match).</summary>
        public static bool IsFamily(string name)
        {
            return name != null && name.IndexOf(FamilyToken, StringComparison.Ordinal) >= 0;
        }

        /// <summary>True only for distance-field render modes; bitmap atlases drop strokes when scaled.</summary>
        public static bool IsDistanceField(string renderMode)
        {
            switch (renderMode)
            {
                case "SDF":
                case "SDF8":
                case "SDF16":
                case "SDF32":
                case "SDFAA":
                case "SDFAA_HINTED":
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Index of the chosen candidate, or -1 when none qualifies (caller falls back).</summary>
        public static int Choose(IReadOnlyList<TerminalFontCandidate> candidates)
        {
            if (candidates == null)
                return -1;

            int firstQualifying = -1;
            for (int i = 0; i < candidates.Count; i++)
            {
                TerminalFontCandidate candidate = candidates[i];
                if (!IsFamily(candidate.Name) || !IsDistanceField(candidate.RenderMode) || !candidate.HasAtlas)
                    continue;
                if (candidate.CoversProbe)
                    return i;
                if (firstQualifying < 0)
                    firstQualifying = i;
            }

            return firstQualifying;
        }

        /// <summary>Converts SDF-unit effect values (underlay offset/dilate/softness) so the shadow keeps its on-screen size when moved from one atlas to another.</summary>
        public static float ShadowScale(float sourceGradientScale, float sourcePointSize, float targetGradientScale, float targetPointSize)
        {
            if (!IsPositiveFinite(sourceGradientScale) || !IsPositiveFinite(sourcePointSize)
                || !IsPositiveFinite(targetGradientScale) || !IsPositiveFinite(targetPointSize))
                return 1f;

            return (sourceGradientScale / targetGradientScale) * (targetPointSize / sourcePointSize);
        }

        private static bool IsPositiveFinite(float value)
        {
            return value > 0f && !float.IsInfinity(value);
        }
    }
}
