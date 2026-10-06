using GameNetcodeStuff;
using UnityEngine;
using Y4NGZUpgrades.Weapons;

namespace Y4NGZUpgrades.Interactive.Feedback
{
    /// <summary>
    /// Projects the held weapon's cone into rendered-view units for the reticle. One authority for
    /// both renderers: the Y4NGZUI provider path and the retained standalone renderer call the
    /// same method, so the two cannot drift apart. Returns -1 when the renderer should fall back
    /// to its fixed family radius.
    /// </summary>
    internal static class ReticleSizing
    {
        private const float DefaultVerticalFov = 66f;

        /// <summary>
        /// Bracket size for a shotgun with no Y4NGZ config (the vanilla ShotgunItem), as a fraction
        /// of the rendered view height. Chosen to match the Heavy Shotgun's settled bracket so both
        /// shotguns read as the same weapon class (#384).
        /// </summary>
        internal const float ShotgunFixedFraction = 0.05f;

        internal static float ResolveViewRadius(
            PlayerControllerB player,
            WeaponConfig config,
            ReticleShape shape)
        {
            if (HUDManager.Instance == null || HUDManager.Instance.playerScreenTexture == null)
                return -1f;

            RectTransform screenRect = HUDManager.Instance.playerScreenTexture.rectTransform;
            float viewHeight = screenRect != null ? screenRect.rect.height : 0f;
            if (viewHeight <= 0f)
                return -1f;

            if (config == null)
                return shape == ReticleShape.Shotgun ? viewHeight * ShotgunFixedFraction : -1f;

            FamilySizing sizing = SizingFor(config.CrosshairFamily);
            if (Plugin.CrosshairAccuracySizingEnabled?.Value == false)
            {
                // Accuracy sizing off keeps the old fixed per-family gap, except the shotgun
                // bracket, whose fixed size is resolution-relative so it never collapses to a
                // 16 px pair on a large view.
                return config.CrosshairFamily == WeaponCrosshairFamily.ShotgunBracket
                    ? viewHeight * ShotgunFixedFraction
                    : -1f;
            }

            bool honestOnly = Plugin.CrosshairHonestSizingOnly?.Value != false;
            if (config.SpreadIsCosmetic && honestOnly)
                return viewHeight * sizing.CosmeticFraction;

            Camera camera = player != null ? player.gameplayCamera : null;
            float fov = camera != null ? camera.fieldOfView : DefaultVerticalFov;
            float radius = WeaponAccuracy.HalfAngleToViewRadius(
                WeaponAccuracy.Sample(player, config),
                viewHeight,
                fov) * sizing.ConeScale;
            return Mathf.Clamp(
                radius,
                viewHeight * sizing.MinFraction,
                viewHeight * sizing.MaxFraction);
        }

        private readonly struct FamilySizing
        {
            internal readonly float MinFraction;
            internal readonly float MaxFraction;
            internal readonly float CosmeticFraction;
            /// <summary>
            /// Multiplier on the truthful projected cone. 1 draws the cone edge; the shotgun
            /// bracket draws a third of its 11 degree pattern because the full projection spans
            /// a quarter of the view height and stops reading as a reticle (#384).
            /// </summary>
            internal readonly float ConeScale;

            internal FamilySizing(
                float minFraction,
                float maxFraction,
                float cosmeticFraction,
                float coneScale = 1f)
            {
                MinFraction = minFraction;
                MaxFraction = maxFraction;
                CosmeticFraction = cosmeticFraction;
                ConeScale = coneScale;
            }
        }

        private static FamilySizing SizingFor(WeaponCrosshairFamily family)
        {
            switch (family)
            {
                case WeaponCrosshairFamily.Marksman:
                    return new FamilySizing(0.0056f, 0.10f, 0.012f);
                case WeaponCrosshairFamily.Pistol:
                    return new FamilySizing(0.0056f, 0.12f, 0.017f);
                case WeaponCrosshairFamily.ShotgunBracket:
                    return new FamilySizing(0.0150f, 0.10f, ShotgunFixedFraction, 0.33f);
                case WeaponCrosshairFamily.Stream:
                    return new FamilySizing(0.0200f, 0.34f, 0.060f);
                case WeaponCrosshairFamily.Projectile:
                    return new FamilySizing(0.0056f, 0.12f, 0.018f);
                default:
                    return new FamilySizing(0.0056f, 0.14f, 0.027f);
            }
        }
    }
}
