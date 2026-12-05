using System;
using System.Collections.Generic;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// A fractional enemy force owed per creature (#675): the X18's half a shovel blow per round.
    /// The same carry as the melee swing's (<see cref="MeleeSwingRules.ConsumeCarry"/>), but one
    /// fraction per creature instead of one per weapon, so 0.5 deals 0, 1, 0, 1 on one creature and
    /// every other creature starts at 0 and alternates on its own. Unity-free: the host keys it by
    /// the creature's object and prunes dead or destroyed ones itself.
    /// </summary>
    internal sealed class EnemyForceCarry<TKey>
    {
        private readonly Dictionary<TKey, float> carries = new Dictionary<TKey, float>();
        private readonly List<TKey> scratch = new List<TKey>(4);

        internal int Count => carries.Count;

        /// <summary>Whole force this hit deals on <paramref name="key"/>: <paramref name="force"/> joins
        /// the creature's carry, the whole part is dealt and the fraction kept. A non-finite or
        /// non-positive force deals 0 and creates no entry.</summary>
        internal int Consume(TKey key, float force) => Consume(key, force, out _);

        /// <summary>As <see cref="Consume(TKey, float)"/>, also returning the carry the creature held before,
        /// for <see cref="Restore"/> when the hit is rejected.</summary>
        internal int Consume(TKey key, float force, out float previous)
        {
            carries.TryGetValue(key, out previous);
            float carry = previous;
            int whole = MeleeSwingRules.ConsumeCarry(ref carry, force);
            if (carry > 0f)
                carries[key] = carry;
            else
                carries.Remove(key);
            return whole;
        }

        /// <summary>Puts back the carry <see cref="Consume(TKey, float, out float)"/> reported (0 removes the
        /// entry): a rejected hit dealt and alerted nothing, so the creature still owes it.</summary>
        internal void Restore(TKey key, float previous)
        {
            if (previous > 0f)
                carries[key] = previous;
            else
                carries.Remove(key);
        }

        /// <summary>Drops the creature's carry (it died).</summary>
        internal void Forget(TKey key) => carries.Remove(key);

        /// <summary>Drops every creature <paramref name="gone"/> says is gone; returns how many.</summary>
        internal int Prune(Predicate<TKey> gone)
        {
            if (carries.Count == 0)
                return 0;

            scratch.Clear();
            foreach (KeyValuePair<TKey, float> entry in carries)
            {
                if (gone(entry.Key))
                    scratch.Add(entry.Key);
            }

            int removed = scratch.Count;
            for (int i = 0; i < removed; i++)
                carries.Remove(scratch[i]);
            scratch.Clear();
            return removed;
        }

        /// <summary>Drops every carry (round start, disconnect).</summary>
        internal void Clear()
        {
            carries.Clear();
            scratch.Clear();
        }

        /// <summary>Keys the scratch list still references: 0 outside <see cref="Prune"/>, so a destroyed
        /// creature is never retained through it (the checks read this).</summary>
        internal int RetainedScratch => scratch.Count;
    }

    /// <summary>
    /// The per-shot enemy force cap of a pellet gun (#675), after vanilla's shotgun. Unity-free so
    /// <c>verification/MeleeRulesChecks</c> runs it without the game.
    /// </summary>
    internal static class FirearmEnemyForceRules
    {
        // Vanilla ShotgunItem.ShootGun (decompile ShotgunItem.cs:330-331): force 5 under 3.7 m, 3
        // under 6 m, 2 beyond, measured to the pellet's hit point; each creature is hit once a shot.
        internal const float NearBandMeters = 3.7f, MidBandMeters = 6f;

        /// <summary>The cap for a shot whose nearest pellet on a creature hit at
        /// <paramref name="distance"/>: <paramref name="near"/> under 3.7 m, <paramref name="mid"/>
        /// under 6 m, <paramref name="far"/> beyond.</summary>
        internal static int ShotForceCap(float distance, int near, int mid, int far) =>
            distance < NearBandMeters ? near : distance < MidBandMeters ? mid : far;

        /// <summary>One shot's force on one creature: the pellet forces summed, held to the band cap of the
        /// nearest pellet. A cap never raises the sum, and the result is never negative.</summary>
        internal static int CapShotForce(int pelletSum, float nearestDistance, int near, int mid, int far)
        {
            int cap = ShotForceCap(nearestDistance, near, mid, far);
            int capped = pelletSum < cap ? pelletSum : cap;
            return capped > 0 ? capped : 0;
        }
    }
}
