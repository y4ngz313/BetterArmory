using System.Collections.Generic;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The flamethrower stream's player burn (#675 D7), kept free of Unity, Netcode and BepInEx so
    /// a console check can link it with <see cref="MolotovRules"/>. A player in the cone burns like
    /// a player standing in a molotov pool: the same damage on the same tick, through the same
    /// burn route. Ground-fire patches still never hurt players.
    /// </summary>
    internal static class FlamethrowerPlayerBurnRules
    {
        internal const int DefaultPlayerDamage = MolotovRules.PlayerDamagePerTick;
        internal const float DefaultIntervalSeconds = MolotovRules.PlayerTickSeconds;

        /// <summary>The stream's cone sweep cadence (<c>FlamethrowerStreamDriver.DamageScanInterval</c>):
        /// a shorter interval could never be honoured, because the cone is only tested this often.</summary>
        internal const float MinIntervalSeconds = 0.25f;
        internal const float MaxIntervalSeconds = 5f;
        internal const int MaxPlayerDamage = 100;

        /// <summary>
        /// Everyone the stream reaches burns except the one holding it. This is the molotov's
        /// friendly-fire rule (no toggle: every player burns) without its thrower grace, because
        /// the holder never burns from their own stream at all. Uncontrolled, dead and doused
        /// players, and a damage of 0 or less, never burn.
        /// </summary>
        internal static bool IsBurnable(bool isHolder, bool isControlled, bool isDead, bool isDoused, int damage)
        {
            return !isHolder && isControlled && !isDead && !isDoused && damage > 0;
        }

        /// <summary>Clamped to [<see cref="MinIntervalSeconds"/>, <see cref="MaxIntervalSeconds"/>];
        /// NaN maps to <see cref="DefaultIntervalSeconds"/>.</summary>
        internal static float ClampInterval(float seconds)
        {
            if (float.IsNaN(seconds))
                return DefaultIntervalSeconds;
            if (seconds < MinIntervalSeconds)
                return MinIntervalSeconds;
            if (seconds > MaxIntervalSeconds)
                return MaxIntervalSeconds;
            return seconds;
        }

        /// <summary>
        /// The per-player limiter every stream shares, keyed by the player's NetworkObjectId; the
        /// molotov pool clock's shape. A player's first exposure burns at once, then not again until
        /// the interval has passed since that burn, so stepping out and back in cannot burn early and
        /// two streams on one player burn no faster than one. Allocation-free after a player's first
        /// burn.
        /// </summary>
        internal sealed class PlayerBurnClock
        {
            private readonly Dictionary<ulong, float> _lastBurnAt = new Dictionary<ulong, float>();

            internal int Count => _lastBurnAt.Count;

            internal bool TryConsume(ulong playerKey, float now, float intervalSeconds)
            {
                if (_lastBurnAt.TryGetValue(playerKey, out float last) && now < last + intervalSeconds)
                    return false;
                _lastBurnAt[playerKey] = now;
                return true;
            }

            /// <summary>Round start and disconnect: every player burns at once on the next exposure.</summary>
            internal void Clear()
            {
                _lastBurnAt.Clear();
            }
        }
    }
}
