using System.Collections.Generic;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// How rounds leave inventory ammunition items (<see cref="InventoryAmmo"/>): which items a draw
    /// takes from, and what the host does with a spend. Unity-free, so the console checks run it.
    /// </summary>
    internal static class InventoryAmmoRules
    {
        /// <summary>
        /// Plans a draw of <paramref name="requested"/> rounds. <paramref name="rounds"/> holds each
        /// slot item's rounds left, 0 for an item of another family. All or nothing: when the items
        /// hold fewer rounds than requested this returns false and every take is 0. Otherwise
        /// <paramref name="takes"/>[i] is what item i gives. The item with the fewest rounds goes
        /// first, ties in slot order, so a partial box empties before a full one is opened.
        /// </summary>
        internal static bool TryPlanDraw(IReadOnlyList<int> rounds, int requested, int[] takes)
        {
            for (int i = 0; i < rounds.Count; i++)
                takes[i] = 0;
            if (requested <= 0)
                return true;

            long total = 0;
            for (int i = 0; i < rounds.Count; i++)
            {
                if (rounds[i] > 0)
                    total += rounds[i];
            }
            if (total < requested)
                return false;

            int left = requested;
            while (left > 0)
            {
                int pick = -1;
                for (int i = 0; i < rounds.Count; i++)
                {
                    if (rounds[i] > 0 && takes[i] == 0 && (pick < 0 || rounds[i] < rounds[pick]))
                        pick = i;
                }

                int take = rounds[pick] < left ? rounds[pick] : left;
                takes[pick] = take;
                left -= take;
            }
            return true;
        }

        /// <summary>
        /// Host: the rounds an item holds after one spend request. It takes at most what the item
        /// holds and never adds, so a request for more than is left (a stale or lying client) takes
        /// only the rest, and a request for none or fewer takes nothing.
        /// </summary>
        internal static int AfterSpend(int current, int requested, out int taken)
        {
            int held = current > 0 ? current : 0;
            taken = requested <= 0 ? 0 : (requested < held ? requested : held);
            return held - taken;
        }

        /// <summary>True only for the spend that takes an item from some rounds to none: the one
        /// spend that removes it.</summary>
        internal static bool Empties(int before, int after) => before > 0 && after <= 0;
    }
}
