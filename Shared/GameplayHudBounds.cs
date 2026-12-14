using UnityEngine;
using UnityEngine.UI;

namespace Y4NGZUpgrades.HUD
{
    /// <summary>
    /// Both plugins place a centered, stretched host beside IngamePlayerHUD for pause-menu
    /// ordering. Match its fitted rectangle in canvas units without inheriting its animation,
    /// scale or visibility. Read on each placement tick since a fitter can change after Start.
    /// </summary>
    internal static class GameplayHudBounds
    {
        internal static void Sync(RectTransform host)
        {
            var hud = HUDManager.Instance;
            var container = hud != null ? hud.HUDContainer : null;
            var stock = container != null ? container.transform as RectTransform : null;
            Vector2 delta = Vector2.zero;
            if (stock != null && host.parent is RectTransform canvas && stock.parent == canvas
                && stock.TryGetComponent<AspectRatioFitter>(out var fitter)
                && fitter.enabled && fitter.aspectMode != AspectRatioFitter.AspectMode.None)
            {
                // A missing, disabled or not-yet-laid-out fitter restores the full canvas.
                // Clamp overscan so a larger fitted rect cannot move a corner off screen.
                Vector2 box = stock.rect.size;
                Vector2 full = canvas.rect.size;
                if (box.x > 0f && box.y > 0f && full.x > 0f && full.y > 0f)
                    delta = Vector2.Min(box, full) - full;
            }
            if (host.sizeDelta != delta)
                host.sizeDelta = delta;
        }
    }
}
