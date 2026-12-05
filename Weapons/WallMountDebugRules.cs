using System;
using System.Collections.Generic;
using System.Numerics;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>One dungeon tile as the debug case's tile order sees it.</summary>
    internal readonly struct WallMountDebugTile
    {
        /// <summary>The tile's <c>AllTiles</c> index.</summary>
        internal readonly int Order;
        /// <summary>The tile has valid bounds and a placement; any other tile is never probed.</summary>
        internal readonly bool Valid;
        internal readonly Vector3 BoundsMin;
        internal readonly Vector3 BoundsMax;

        internal WallMountDebugTile(int order, bool valid, Vector3 boundsMin, Vector3 boundsMax)
        {
            Order = order;
            Valid = valid;
            BoundsMin = boundsMin;
            BoundsMax = boundsMax;
        }
    }

    /// <summary>
    /// Unity-free rules for a wall case built on demand outside the scrap pass (<c>WallMountDebugApi</c>): when
    /// the host refuses, which weapon a name means, which tiles are probed first and how far a new case keeps from the
    /// others. Room gates and reservers do not apply.
    /// </summary>
    internal static class WallMountDebugRules
    {
        /// <summary>Smallest distance from a debug case's mount position to every other case's, in metres.</summary>
        internal const float DebugCaseSpacing = 2f;

        internal const string HostOnly = "host only";
        internal const string NoFacility = "no facility is generated; land first";
        internal const string ShipLeaving = "the ship is leaving";
        internal const string PassRunning = "the scrap pass is running";
        internal const string NoBundle = "the wall mount bundle is not loaded";
        internal const string PointNotFinite = "the asked point is not finite";
        internal const string NoWallSpot = "no room has a free wall spot that passes the rules";

        /// <summary>The first refusal of a debug build, in this order: not the host, no facility finished generating for
        /// every player, the ship leaving, the scrap pass running, no wall mount bundle, a non-finite point; null when none
        /// applies.</summary>
        internal static string BuildRefusal(bool host, bool facility, bool shipLeaving, bool inPass, bool bundleLoaded, Vector3 point)
        {
            if (!host) return HostOnly;
            if (!facility) return NoFacility;
            if (shipLeaving) return ShipLeaving;
            if (inPass) return PassRunning;
            if (!bundleLoaded) return NoBundle;
            if (!float.IsFinite(point.X) || !float.IsFinite(point.Y) || !float.IsFinite(point.Z)) return PointNotFinite;
            return null;
        }

        /// <summary>Each <see cref="WallMountRules.Poses"/> row's weapon id and display name, at the row's index.</summary>
        internal static List<(string Id, string Name)> PoseWeapons()
        {
            var weapons = new List<(string Id, string Name)>(WallMountRules.Poses.Count);
            for (int i = 0; i < WallMountRules.Poses.Count; i++)
            {
                string id = WallMountRules.Poses[i].WeaponId;
                weapons.Add((id, WeaponCatalog.ById(id).DisplayName));
            }
            return weapons;
        }

        /// <summary>
        /// The weapon <paramref name="query"/> names, trimmed and ignoring case: the first whose id or display name it
        /// equals, else the one display name that contains it. Null with its index, or the refusal (nothing named,
        /// several names contain it, none does) with -1.
        /// </summary>
        internal static string MatchWeapon(string query, IReadOnlyList<(string Id, string Name)> weapons, out int index)
        {
            index = -1;
            string wanted = query != null ? query.Trim() : string.Empty;
            if (wanted.Length == 0)
                return "no weapon was named (known: " + Names(weapons) + ")";

            for (int i = 0; i < weapons.Count; i++)
            {
                if (string.Equals(weapons[i].Id, wanted, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(weapons[i].Name, wanted, StringComparison.OrdinalIgnoreCase))
                {
                    index = i;
                    return null;
                }
            }

            var matches = new List<string>();
            int first = -1;
            for (int i = 0; i < weapons.Count; i++)
            {
                string name = weapons[i].Name;
                if (name == null || name.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                if (first < 0)
                    first = i;
                matches.Add(name);
            }

            if (matches.Count == 1)
            {
                index = first;
                return null;
            }
            return matches.Count == 0
                ? "no weapon matches '" + wanted + "' (known: " + Names(weapons) + ")"
                : "weapon name '" + wanted + "' is ambiguous, it matches " + matches.Count + ": " + string.Join(", ", matches);
        }

        private static string Names(IReadOnlyList<(string Id, string Name)> weapons)
        {
            var names = new string[weapons.Count];
            for (int i = 0; i < weapons.Count; i++)
                names[i] = weapons[i].Name;
            return string.Join(", ", names);
        }

        /// <summary>The distance from <paramref name="point"/> to the box, 0 when the box contains it.</summary>
        internal static float BoundsDistance(Vector3 boundsMin, Vector3 boundsMax, Vector3 point) =>
            Vector3.Distance(point, Vector3.Clamp(point, boundsMin, boundsMax));

        /// <summary>The orders of the valid tiles, nearest <paramref name="point"/> first
        /// (<see cref="BoundsDistance"/>), ties by order.</summary>
        internal static List<int> TileOrder(IReadOnlyList<WallMountDebugTile> tiles, Vector3 point)
        {
            var ranked = new List<(float Distance, int Order)>(tiles.Count);
            for (int i = 0; i < tiles.Count; i++)
            {
                WallMountDebugTile tile = tiles[i];
                if (tile.Valid)
                    ranked.Add((BoundsDistance(tile.BoundsMin, tile.BoundsMax, point), tile.Order));
            }
            ranked.Sort();

            var orders = new List<int>(ranked.Count);
            for (int i = 0; i < ranked.Count; i++)
                orders.Add(ranked[i].Order);
            return orders;
        }

        /// <summary>True when <paramref name="spot"/> is at least <see cref="DebugCaseSpacing"/> from every one of
        /// <paramref name="mounts"/>.</summary>
        internal static bool Spaced(Vector3 spot, IReadOnlyList<Vector3> mounts)
        {
            for (int i = 0; i < mounts.Count; i++)
            {
                if (Vector3.DistanceSquared(spot, mounts[i]) < DebugCaseSpacing * DebugCaseSpacing)
                    return false;
            }
            return true;
        }
    }
}
