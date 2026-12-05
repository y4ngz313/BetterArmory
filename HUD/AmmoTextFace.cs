using TMPro;
using UnityEngine;

namespace Y4NGZUpgrades.HUD
{
    /// <summary>Where <see cref="AmmoTextFace.TryResolveStock"/> took the stock face from.</summary>
    internal enum AmmoTextFaceSource
    {
        /// <summary>No stock face: another HUD theme, or neither source is available yet.</summary>
        None,

        /// <summary>The true distance-field 3270 with its own plain material.</summary>
        DistanceField,

        /// <summary>The vanilla weight counter's font and shared material (the SDF lookup failed).</summary>
        WeightCounter,
    }

    /// <summary>
    /// The ammo row's text face (#1523 W8-A). Under the Vanilla HUD theme the row draws the true SDF 3270 with that
    /// font's own plain material (no underlay, no outline), shared as it is: the same face and plain look as the
    /// vanilla weight counter, and nothing writes the material, so it is never cloned. When the SDF lookup fails the
    /// weight counter's own font and shared material stand in. Other themes keep the caller's own face. Kept to
    /// TMP's font and material properties so checks can run it against stubs.
    /// </summary>
    internal static class AmmoTextFace
    {
        /// <summary>
        /// The stock face to draw with. <see cref="AmmoTextFaceSource.None"/> (nothing resolved) outside the Vanilla
        /// theme or when neither the distance-field font nor the counter's font exists.
        /// </summary>
        internal static AmmoTextFaceSource TryResolveStock(
            bool vanillaTheme,
            TMP_FontAsset distanceFieldFont,
            TMP_Text weightCounter,
            out TMP_FontAsset font,
            out Material material)
        {
            font = null;
            material = null;
            if (!vanillaTheme)
                return AmmoTextFaceSource.None;

            if (distanceFieldFont != null)
            {
                font = distanceFieldFont;
                material = distanceFieldFont.material;
                return AmmoTextFaceSource.DistanceField;
            }

            if (weightCounter != null && weightCounter.font != null)
            {
                font = weightCounter.font;
                material = weightCounter.fontSharedMaterial;
                return AmmoTextFaceSource.WeightCounter;
            }

            return AmmoTextFaceSource.None;
        }

        /// <summary>Font first: TMP swaps in the font's own material, which the given one then replaces.</summary>
        internal static void Apply(TMP_Text target, TMP_FontAsset font, Material material)
        {
            if (target == null || font == null)
                return;

            target.font = font;
            if (material != null && !ReferenceEquals(target.fontSharedMaterial, material))
                target.fontSharedMaterial = material;
        }
    }
}
