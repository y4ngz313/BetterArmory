using System;

namespace BetterArmory.Ui
{
    /// <summary>
    /// Unity-free colour for stock-look mappings such as the ammo row's, so they compile and are
    /// checked without Unity. Equality is exact per component.
    /// </summary>
    internal readonly struct HudRgba : IEquatable<HudRgba>
    {
        internal readonly float R, G, B, A;

        internal HudRgba(float r, float g, float b, float a)
        {
            R = r;
            G = g;
            B = b;
            A = a;
        }

        internal HudRgba WithAlpha(float a)
        {
            return new HudRgba(R, G, B, a);
        }

        public bool Equals(HudRgba other)
        {
            return R.Equals(other.R) && G.Equals(other.G) && B.Equals(other.B) && A.Equals(other.A);
        }

        public override bool Equals(object obj)
        {
            return obj is HudRgba other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = hash * 31 + HashOf(R);
                hash = hash * 31 + HashOf(G);
                hash = hash * 31 + HashOf(B);
                hash = hash * 31 + HashOf(A);
                return hash;
            }
        }

        public static bool operator ==(HudRgba left, HudRgba right) => left.Equals(right);

        public static bool operator !=(HudRgba left, HudRgba right) => !left.Equals(right);

        // float.Equals treats 0 and -0, and every NaN, as equal; hash them alike on every runtime.
        private static int HashOf(float value)
        {
            return value == 0f || float.IsNaN(value) ? 0 : value.GetHashCode();
        }
    }
}
