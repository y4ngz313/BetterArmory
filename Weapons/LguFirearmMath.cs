using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The Late Game Upgrades modifiers one shot carries (#443). Resolved once by the shooter at
    /// <c>FireOnce</c>, because only the shooter's own client knows its LGU rank, and carried on
    /// the shot message the same way the resolved spread is. Every machine that replays the shot
    /// sanitises it on receipt, so a malformed or hostile payload can never scale a shot past the
    /// clamps in <see cref="LguFirearmMath"/>.
    /// </summary>
    internal struct LguShotModifiers
    {
        internal const byte SilverBulletsFlag = 1;

        public float RangeMultiplier;
        public float DamageMultiplier;
        public byte Flags;

        internal static LguShotModifiers Neutral => new LguShotModifiers
        {
            RangeMultiplier = 1f,
            DamageMultiplier = 1f,
            Flags = 0,
        };

        internal bool SilverBullets => (Flags & SilverBulletsFlag) != 0;

        /// <summary>This value with every field inside its clamp and every unknown flag bit
        /// dropped.</summary>
        internal LguShotModifiers Sanitized() => new LguShotModifiers
        {
            RangeMultiplier = LguFirearmMath.SanitizeMultiplier(RangeMultiplier),
            DamageMultiplier = LguFirearmMath.SanitizeMultiplier(DamageMultiplier),
            Flags = (byte)(Flags & SilverBulletsFlag),
        };
    }

    /// <summary>
    /// Pure arithmetic for the LGU firearm upgrades on Better Armory's native weapons (#443). No
    /// Unity types, so <c>verification/ArmoryLguFirearmChecks</c> links this file and proves the
    /// neutral values reproduce today's numbers exactly.
    ///
    /// <b>Neutral is exact, not approximate.</b> Every scale here multiplies by 1 when no upgrade
    /// is owned, and IEEE multiplication by 1 is the identity, so an install without LGU (or a
    /// player without the upgrade) resolves every force, range and reload beat bit-for-bit as
    /// before.
    /// </summary>
    internal static class LguFirearmMath
    {
        /// <summary>Clamp for a carried range or damage multiplier. Neither upgrade can reduce
        /// anything, and x4 is far above LGU's defaults (x1.3 range, x1.4 damage).</summary>
        internal const float MinimumMultiplier = 1f;
        internal const float MaximumMultiplier = 4f;

        /// <summary>Clamp for a carried reload duration scale. Sleight of Hand only shortens a
        /// reload, and LGU's own clamp at 0 would make a reload instant under a large config, so
        /// the floor keeps every reload at least a fifth of its authored length.</summary>
        internal const float MinimumDurationScale = 0.2f;
        internal const float MaximumDurationScale = 1f;

        /// <summary>
        /// The vanilla shotgun's close-range enemy force. LGU's Hollow Point adds a flat bonus to
        /// that literal, so <c>GetHollowPointDamageBoost(5) / 5</c> is the proportional multiplier
        /// the upgrade gives the vanilla shotgun at point blank (x1.2, then x1.4, at LGU
        /// defaults). A flat +bonus per pellet would triple the Heavy Shotgun's damage instead.
        /// </summary>
        internal const int HollowPointReferenceForce = 5;

        /// <summary>Salt that keeps the damage dither independent of the spread pattern, which
        /// hashes the same (seed, pellet) pair.</summary>
        private const uint DitherSalt = 0xA511E9B3u;

        /// <summary>NaN and infinities are neutral; everything else is clamped to
        /// [<see cref="MinimumMultiplier"/>, <see cref="MaximumMultiplier"/>].</summary>
        internal static float SanitizeMultiplier(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
                return 1f;
            if (value < MinimumMultiplier)
                return MinimumMultiplier;
            return value > MaximumMultiplier ? MaximumMultiplier : value;
        }

        /// <summary>NaN and infinities are neutral; everything else is clamped to
        /// [<see cref="MinimumDurationScale"/>, <see cref="MaximumDurationScale"/>].</summary>
        internal static float SanitizeDurationScale(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
                return 1f;
            if (value < MinimumDurationScale)
                return MinimumDurationScale;
            return value > MaximumDurationScale ? MaximumDurationScale : value;
        }

        /// <summary>Hollow Point multiplier from LGU's boosted reference force.</summary>
        internal static float HollowPointMultiplier(int boostedReferenceForce) =>
            SanitizeMultiplier(boostedReferenceForce / (float)HollowPointReferenceForce);

        /// <summary>Long Barrel: the authored range times the carried multiplier.</summary>
        internal static float ScaleRange(float baseRange, float multiplier) =>
            baseRange * SanitizeMultiplier(multiplier);

        /// <summary>
        /// Integer enemy force for one pellet under a damage multiplier. The scaled force is split
        /// into its whole part and a remainder, and the remainder becomes one extra point of force
        /// when a deterministic hash of (<paramref name="seed"/>, <paramref name="pellet"/>) falls
        /// below it. The expected force is therefore exactly <c>force x multiplier</c>, a force of
        /// 0 (authored "does not damage creatures") stays 0, and a neutral multiplier returns the
        /// input unchanged without consulting the hash.
        /// </summary>
        internal static int DitherForce(int force, float multiplier, uint seed, int pellet)
        {
            if (force <= 0)
                return 0;

            // Rounded to five places so a float multiplier's representation error cannot turn an
            // exact product into a tiny remainder: 1.2f is 1.2000000477, and 5 x 1.2f must be 6,
            // never occasionally 7.
            double scaled = Math.Round(force * (double)SanitizeMultiplier(multiplier), 5);
            double whole = Math.Floor(scaled);
            double remainder = scaled - whole;
            int result = (int)whole;
            if (remainder > 0d && Unit(seed ^ DitherSalt, (uint)pellet) < remainder)
                result++;
            return result;
        }

        /// <summary>Sleight of Hand: one reload beat scaled by the carried duration scale.</summary>
        internal static float ScaleReloadBeat(float seconds, float durationScale) =>
            seconds * SanitizeDurationScale(durationScale);

        /// <summary>Animator playback speed that plays an authored reload in the scaled
        /// duration.</summary>
        internal static float ReloadPlaybackSpeed(float durationScale) =>
            1f / SanitizeDurationScale(durationScale);

        /// <summary>
        /// Bullet Resistance on one firearm hit the local player takes (#435): LGU's reduced
        /// damage, held to [0, <paramref name="raw"/>]. LGU subtracts a rounded percentage, so a
        /// custom config above 100% comes back negative, which <c>DamagePlayer</c> would treat as
        /// healing; and resistance never adds damage. A non-positive raw value is returned as it
        /// came, because there is nothing for resistance to reduce.
        /// </summary>
        internal static int BoundIncomingDamage(int raw, int resolved)
        {
            if (raw <= 0)
                return raw;
            if (resolved < 0)
                return 0;
            return resolved > raw ? raw : resolved;
        }

        /// <summary>Uniform value in [0, 1) from the same integer mix the ballistics spread
        /// uses.</summary>
        private static double Unit(uint a, uint b)
        {
            unchecked
            {
                uint h = a ^ (b * 0x9E3779B9u);
                h ^= h >> 15;
                h *= 0x2C1B3C6Du;
                h ^= h >> 12;
                h *= 0x297A2D39u;
                h ^= h >> 15;
                return h / 4294967296d;
            }
        }
    }

    /// <summary>
    /// Rewrites LGU 3.14.1's terminal lines for the four firearm upgrades so they say firearm
    /// rather than shotgun (#443). Each rewrite is a case-sensitive match on LGU's own format
    /// string, so a different LGU version whose wording moved simply keeps its own text.
    /// </summary>
    internal static class LguFirearmTerminalText
    {
        private const string HollowPointPhrase = "Damage dealt by the shotgun is increased by";
        private const string LongBarrelPhrase = "Shotgun's range and its effective damage ranges are increased by";
        private const string SleightOfHandPhrase = "The reload speed of weaponry is increased by";
        private const string SilverBulletsPhrase = "The pellets in the shotgun are replaced with silver";

        private static readonly Regex HollowPointLine = new Regex(
            Regex.Escape(HollowPointPhrase) + @" (\d+(?:[.,]\d+)?)",
            RegexOptions.CultureInvariant);

        /// <summary>"+N" per vanilla shotgun hit becomes the proportional firearm bonus Better
        /// Armory applies (N / <see cref="LguFirearmMath.HollowPointReferenceForce"/>), keeping the
        /// flat number for the vanilla shotgun LGU still patches itself.</summary>
        internal static string RewriteHollowPoint(string text)
        {
            if (string.IsNullOrEmpty(text) || !text.Contains(HollowPointPhrase))
                return text;

            string rewritten = HollowPointLine.Replace(text, match =>
            {
                string number = match.Groups[1].Value;
                if (!double.TryParse(number.Replace(',', '.'), NumberStyles.Float,
                        CultureInfo.InvariantCulture, out double bonus))
                {
                    return "Firearm damage is increased by " + number;
                }

                double percent = bonus * 100d / LguFirearmMath.HollowPointReferenceForce;
                return "Firearm damage is increased by "
                    + percent.ToString("0.#", CultureInfo.InvariantCulture)
                    + "% (+" + number + " per vanilla shotgun hit)";
            });

            return rewritten.Replace(HollowPointPhrase, "Firearm damage is increased by");
        }

        internal static string RewriteLongBarrel(string text) =>
            ReplacePhrase(text, LongBarrelPhrase, "Firearm range and effective damage ranges are increased by");

        internal static string RewriteSleightOfHand(string text) =>
            ReplacePhrase(text, SleightOfHandPhrase, "Firearm reload speed is increased by");

        internal static string RewriteSilverBullets(string text) =>
            ReplacePhrase(text, SilverBulletsPhrase, "Rounds from your firearms are replaced with silver");

        private static string ReplacePhrase(string text, string phrase, string replacement) =>
            string.IsNullOrEmpty(text) ? text : text.Replace(phrase, replacement);
    }
}
