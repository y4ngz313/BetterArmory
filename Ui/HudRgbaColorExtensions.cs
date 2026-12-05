using UnityEngine;

namespace BetterArmory.Ui
{
    internal static class HudRgbaColorExtensions
    {
        internal static Color ToColor(this HudRgba c)
        {
            return new Color(c.R, c.G, c.B, c.A);
        }

        internal static HudRgba ToRgba(this Color c)
        {
            return new HudRgba(c.r, c.g, c.b, c.a);
        }
    }
}
