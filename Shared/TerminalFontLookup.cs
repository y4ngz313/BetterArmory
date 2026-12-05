using System;
using System.Collections.Generic;
using System.Globalization;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Y4NGZUpgrades.Gui
{
    /// <summary>
    /// Finds the vanilla 3270 font asset that has a real distance-field atlas. The bitmap (RASTER)
    /// 3270 assets drop strokes when scaled down at 1080p, so name alone is not enough. Only
    /// distance-field candidates are probed; a Dynamic atlas is asked to add the probe glyphs from
    /// its source font (what it can render), a Static one is only read. Bitmap assets are never touched.
    /// The file is compiled into both plugins, which set <see cref="Info"/>, <see cref="Warn"/> and <see cref="MissingFontFallback"/>.
    /// </summary>
    internal static class TerminalFontLookup
    {
        private static bool _resolved;
        private static int _resolvedSceneHandle;
        private static bool _resolvedHasFont;
        private static TMP_FontAsset _resolvedFont;

        private static bool _hasLoggedFont;
        private static int _loggedFontId;
        private static bool _hasWarnedScene;
        private static int _warnedSceneHandle;

        private const string HudMaterialName = "Y4NGZ HUD 3270 SDF";
        private static Material _hudMaterial;
        private static int _hudFontId;
        private static int _hudShadowId;

        /// <summary>Info and warning sinks; each plugin sets them at startup with its own logger and tag. Unset is silent.</summary>
        internal static Action<string> Info;
        internal static Action<string> Warn;

        /// <summary>What the plugin's text does when no distance-field 3270 is loaded; ends the warning line.</summary>
        internal static string MissingFontFallback;

        /// <summary>The distance-field 3270 font for the active scene, or null when none is loaded.</summary>
        internal static TMP_FontAsset ResolveDistanceField()
        {
            Scene scene = SceneManager.GetActiveScene();
            int handle = scene.handle;

            if (_resolved && handle == _resolvedSceneHandle)
            {
                if (!_resolvedHasFont)
                    return null; // a null result is cached for the scene
                if (_resolvedFont != null)
                    return _resolvedFont;
            }

            TMP_FontAsset font = Resolve(scene);
            _resolved = true;
            _resolvedSceneHandle = handle;
            _resolvedFont = font;
            _resolvedHasFont = font != null;
            return font;
        }

        /// <summary>
        /// The material a HUD text draws the distance-field font with: the font's own material, plus
        /// the vanilla clock font's underlay drop shadow when that font has one. The menu does not use this.
        /// </summary>
        internal static Material HudMaterial(TMP_FontAsset font, TMP_FontAsset shadowFont)
        {
            if (font == null || font.material == null)
                return font == null ? null : font.material;

            Material plain = font.material;
            if (shadowFont == null || shadowFont == font)
                return plain;

            Material shadow = shadowFont.material;
            if (shadow == null || !shadow.IsKeywordEnabled(ShaderUtilities.Keyword_Underlay))
                return plain;

            int fontId = font.GetInstanceID();
            int shadowId = shadow.GetInstanceID();
            if (_hudMaterial != null && _hudFontId == fontId && _hudShadowId == shadowId)
                return _hudMaterial;

            if (_hudMaterial != null)
                UnityEngine.Object.Destroy(_hudMaterial);

            _hudMaterial = BuildHudMaterial(font, shadowFont, plain, shadow);
            _hudFontId = fontId;
            _hudShadowId = shadowId;
            return _hudMaterial;
        }

        // The vanilla clock atlas is raster, so its 1-px shadow draws at full strength; on the distance-field atlas the
        // same offset leaves a faint anti-aliased fringe. This extra dilate restores the solid shadow.
        private const float SdfUnderlayDilate = 0.5f;

        private static Material BuildHudMaterial(TMP_FontAsset font, TMP_FontAsset shadowFont, Material plain, Material shadow)
        {
            ShaderUtilities.GetShaderPropertyIDs();

            var clone = new Material(plain) { name = HudMaterialName };
            string shaderNote = "kept";
            // Several shader objects share the name TextMeshPro/Distance Field and the one behind the SDF font's
            // material has no UNDERLAY_ON variant; the clock material's shader is what the vanilla HUD draws its shadow with.
            if (shadow.shader != null && plain.shader != null && shadow.shader != plain.shader && shadow.shader.name == plain.shader.name)
            {
                clone.shader = shadow.shader;
                shaderNote = "from clock";
            }
            clone.EnableKeyword(ShaderUtilities.Keyword_Underlay);

            if (shadow.HasProperty(ShaderUtilities.ID_UnderlayColor) && clone.HasProperty(ShaderUtilities.ID_UnderlayColor))
                clone.SetColor(ShaderUtilities.ID_UnderlayColor, shadow.GetColor(ShaderUtilities.ID_UnderlayColor));

            float sourceGradient = shadow.HasProperty(ShaderUtilities.ID_GradientScale)
                ? shadow.GetFloat(ShaderUtilities.ID_GradientScale) : 0f;
            float targetGradient = clone.HasProperty(ShaderUtilities.ID_GradientScale)
                ? clone.GetFloat(ShaderUtilities.ID_GradientScale) : 0f;
            float scale = TerminalFontChoice.ShadowScale(
                sourceGradient, shadowFont.faceInfo.pointSize, targetGradient, font.faceInfo.pointSize);

            float ox = CopyScaled(shadow, clone, ShaderUtilities.ID_UnderlayOffsetX, scale, -1f, 1f);
            float oy = CopyScaled(shadow, clone, ShaderUtilities.ID_UnderlayOffsetY, scale, -1f, 1f);
            float dilate = CopyScaled(shadow, clone, ShaderUtilities.ID_UnderlayDilate, scale, -1f, 1f);
            dilate = Mathf.Clamp(dilate + SdfUnderlayDilate, -1f, 1f);
            if (clone.HasProperty(ShaderUtilities.ID_UnderlayDilate))
                clone.SetFloat(ShaderUtilities.ID_UnderlayDilate, dilate);
            float softness = CopyScaled(shadow, clone, ShaderUtilities.ID_UnderlaySoftness, scale, 0f, 1f);

            Info?.Invoke(
                $"HUD material '{HudMaterialName}': underlay from '{shadowFont.name}' "
                + $"x {ox.ToString("F3", CultureInfo.InvariantCulture)} y {oy.ToString("F3", CultureInfo.InvariantCulture)} "
                + $"dilate {dilate.ToString("F3", CultureInfo.InvariantCulture)} "
                + $"softness {softness.ToString("F3", CultureInfo.InvariantCulture)} "
                + $"(scale {scale.ToString("F3", CultureInfo.InvariantCulture)}) shader {shaderNote}");
            return clone;
        }

        private static float CopyScaled(Material from, Material to, int property, float scale, float min, float max)
        {
            if (!from.HasProperty(property) || !to.HasProperty(property))
                return 0f;

            float value = Mathf.Clamp(from.GetFloat(property) * scale, min, max);
            to.SetFloat(property, value);
            return value;
        }

        private static TMP_FontAsset Resolve(Scene scene)
        {
            TMP_FontAsset[] loaded = Resources.FindObjectsOfTypeAll<TMP_FontAsset>();
            var candidates = new List<TerminalFontCandidate>();
            var assets = new List<TMP_FontAsset>();

            for (int i = 0; i < loaded.Length; i++)
            {
                TMP_FontAsset asset = loaded[i];
                if (asset == null)
                    continue;

                try
                {
                    string name = asset.name;
                    if (!TerminalFontChoice.IsFamily(name))
                        continue;

                    string mode = asset.atlasRenderMode.ToString();
                    Texture2D[] atlases = asset.atlasTextures;
                    bool hasAtlas = atlases != null
                        && atlases.Length > 0
                        && atlases[0] != null
                        && asset.glyphTable != null
                        && asset.glyphTable.Count > 0;

                    bool coversProbe = false;
                    if (hasAtlas && TerminalFontChoice.IsDistanceField(mode))
                    {
                        // A Dynamic atlas is filled from its source font on demand, so the probe asks it to add what it can render.
                        bool canAdd = asset.atlasPopulationMode != AtlasPopulationMode.Static
                            && asset.sourceFontFile != null;
                        coversProbe = true;
                        string probe = TerminalFontChoice.ProbeText;
                        for (int c = 0; c < probe.Length; c++)
                        {
                            if (!asset.HasCharacter(probe[c], false, canAdd))
                            {
                                coversProbe = false;
                                break;
                            }
                        }
                    }

                    candidates.Add(new TerminalFontCandidate(name, mode, hasAtlas, coversProbe));
                    assets.Add(asset);
                }
                catch (Exception)
                {
                    // One broken asset must not take the lookup down; it simply is not a candidate.
                }
            }

            int chosen = TerminalFontChoice.Choose(candidates);
            if (chosen < 0)
            {
                WarnMissing(scene);
                return null;
            }

            TMP_FontAsset font = assets[chosen];
            LogChoice(font, candidates[chosen].CoversProbe);
            return font;
        }

        private static void LogChoice(TMP_FontAsset font, bool coversProbe)
        {
            int id = font.GetInstanceID();
            if (_hasLoggedFont && _loggedFontId == id)
                return;

            _hasLoggedFont = true;
            _loggedFontId = id;
            Info?.Invoke(
                $"Terminal font: '{font.name}' id {id}, render {font.atlasRenderMode}, "
                + $"population {font.atlasPopulationMode}, {font.glyphTable.Count} glyphs, "
                + $"probe {(coversProbe ? "covered" : "partial")}");
        }

        private static void WarnMissing(Scene scene)
        {
            if (_hasWarnedScene && _warnedSceneHandle == scene.handle)
                return;

            _hasWarnedScene = true;
            _warnedSceneHandle = scene.handle;
            Warn?.Invoke(
                $"No vanilla 3270 distance-field font is loaded in scene '{scene.name}'; "
                + MissingFontFallback);
        }
    }
}
