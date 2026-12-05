using System;
using System.Collections.Generic;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>The first failed room placement gate, or a tile eligible for floor probes.</summary>
    internal enum RoomTileVerdict
    {
        /// <summary>The tile can proceed to the floor and clearance probes.</summary>
        Candidate,
        /// <summary>The tile is the start of the dungeon's main path.</summary>
        StartTile,
        /// <summary>The tile bounds cannot contain the room footprint.</summary>
        TooSmall,
        /// <summary>No floor probe point found a supporting floor on the NavMesh.</summary>
        NoFloor,
        /// <summary>The surrounding floor is too uneven or steep.</summary>
        NotFlat,
        /// <summary>The room footprint or yawed podium box contains an obstruction.</summary>
        Blocked,
        /// <summary>The floor has no complete NavMesh path from the gate's anchor (main entrance or Mineshaft elevator).</summary>
        NoPath,
        /// <summary>The tile's bounds contain the main entrance.</summary>
        EntranceTile,
        /// <summary>The floor's NavMesh walk from the gate's anchor is shorter than the minimum.</summary>
        TooClose,
    }

    /// <summary>Where the entrance gate measured the chosen room's walk from.</summary>
    internal enum RoomAnchor
    {
        /// <summary>The gate was off: no walk was measured.</summary>
        None,
        /// <summary>The main entrance's NavMesh point.</summary>
        Entrance,
        /// <summary>The Mineshaft elevator's bottom stop, after the main entrance reached no candidate.</summary>
        Elevator,
    }

    /// <summary>A tile's used doorway count and its dead-end and hall classification.</summary>
    internal readonly struct RoomTileClass
    {
        /// <summary>The tile's used (tile-to-tile) doorways.</summary>
        internal readonly int Doors;
        /// <summary>Exactly one used doorway.</summary>
        internal readonly bool DeadEnd;
        /// <summary>Not a room name, and a hall name fragment or a horizontal bounds aspect over <see cref="FacilityRoomRules.HallAspectLimit"/>.</summary>
        internal readonly bool HallLike;
        /// <summary>A dead end that is not hall-like: ranked before every other candidate.</summary>
        internal readonly bool Preferred;

        /// <summary>A classification with its doorway count, dead-end and hall flags and preference.</summary>
        internal RoomTileClass(int doors, bool deadEnd, bool hallLike, bool preferred)
        {
            Doors = doors;
            DeadEnd = deadEnd;
            HallLike = hallLike;
            Preferred = preferred;
        }
    }

    /// <summary>Entrance-gate rejects counted while <see cref="FacilityRoomRules.ChooseRanked"/> walks the ranking.</summary>
    internal struct RoomGateCounts
    {
        /// <summary>Candidates whose walk from the gate's anchor is shorter than the minimum.</summary>
        internal int TooClose;
        /// <summary>Candidates with no complete path from the gate's anchor.</summary>
        internal int NoPath;
    }

    /// <summary>A room candidate's preference, depth, clearance and deterministic tie breakers.</summary>
    internal readonly struct RoomCandidateScore
    {
        /// <summary>Largest clear radius found around the tile's chosen floor point, in metres.</summary>
        internal readonly float ClearRadius;
        /// <summary>The tile's depth along its dungeon path.</summary>
        internal readonly int PathDepth;
        /// <summary>Stable hash of the tile name and level seed.</summary>
        internal readonly uint Hash;
        /// <summary>The tile's original enumeration order.</summary>
        internal readonly int Order;
        /// <summary>A dead-end, non-hall room (<see cref="RoomTileClass.Preferred"/>).</summary>
        internal readonly bool Preferred;

        /// <summary>A candidate score with its clearance, depth, hash, enumeration order and preference.</summary>
        internal RoomCandidateScore(float clearRadius, int pathDepth, uint hash, int order, bool preferred)
        {
            ClearRadius = clearRadius;
            PathDepth = pathDepth;
            Hash = hash;
            Order = order;
            Preferred = preferred;
        }
    }

    /// <summary>
    /// Unity-free facility room rules shared by every interior placement: start and entrance tile exclusion, hall and
    /// dead-end classification, candidate ranking and the anchored entrance gate. The runtime owns authority and probes.
    /// </summary>
    internal static class FacilityRoomRules
    {
        /// <summary>Maximum NavMesh sample distance from the centre floor, in metres.</summary>
        internal const float NavMeshSampleRadius = 1.0f;
        /// <summary>Maximum NavMesh sample distance from the main entrance, in metres.</summary>
        internal const float EntranceSampleRadius = 2.0f;
        /// <summary>Maximum NavMesh sample distance from the Mineshaft elevator's bottom stop, in metres.</summary>
        internal const float ElevatorSampleRadius = 2.0f;
        /// <summary>Default <c>Minimum Entrance Distance</c>: shortest NavMesh walk from the main entrance, in metres.</summary>
        internal const float DefaultMinimumEntranceDistance = 30f;
        /// <summary>Largest horizontal bounds aspect (long side over short side) of a room; a longer tile is a hall.</summary>
        internal const float HallAspectLimit = 2.0f;

        /// <summary>Tile name fragments, matched case-insensitively anywhere in the name, that mark a hall.</summary>
        internal static readonly IReadOnlyList<string> HallNameFragments = Array.AsReadOnly(new[]
        {
            // From the offline vanilla tile inventory; table in docs/weapons/portal-gun/16-portal-gun-room.md (Offline tile evidence).
            "Hall", "Corridor", "Tunnel", "Passage", "Stair", "Catwalk", "Clover",
        });
        /// <summary>Tile name fragments matched case-sensitively, so only a PascalCase word start counts: a lower-case
        /// <c>ramp</c> is inside <c>CaveCrampedIntersectTile</c>.</summary>
        internal static readonly IReadOnlyList<string> HallNameWordFragments = Array.AsReadOnly(new[]
        {
            // From the offline vanilla tile inventory; table in docs/weapons/portal-gun/16-portal-gun-room.md (Offline tile evidence).
            "Ramp",
        });

        /// <summary>Excludes the main-path start tile, then a tile holding the main entrance.</summary>
        internal static RoomTileVerdict EntryVerdict(bool isOnMainPath, int pathDepth, bool containsEntrance)
        {
            if (isOnMainPath && pathDepth == 0) return RoomTileVerdict.StartTile;
            if (containsEntrance) return RoomTileVerdict.EntranceTile;
            return RoomTileVerdict.Candidate;
        }

        /// <summary>True when <paramref name="tileName"/> contains <c>Room</c>, ignoring case: such a tile is never a hall,
        /// by name or by aspect (vanilla <c>MediumRoomHallway1B</c> and the Mansion's <c>BedroomTile</c> are rooms);
        /// null or empty is false.</summary>
        internal static bool IsRoomName(string tileName) =>
            !string.IsNullOrEmpty(tileName) && tileName.IndexOf("Room", StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>True when <paramref name="tileName"/> is not a room name (<see cref="IsRoomName"/>) and holds any
        /// <see cref="HallNameFragments"/> entry ignoring case or any <see cref="HallNameWordFragments"/> entry exactly;
        /// null or empty is false.</summary>
        internal static bool IsHallName(string tileName)
        {
            if (string.IsNullOrEmpty(tileName) || IsRoomName(tileName)) return false;
            for (int i = 0; i < HallNameFragments.Count; i++)
            {
                if (tileName.IndexOf(HallNameFragments[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            for (int i = 0; i < HallNameWordFragments.Count; i++)
            {
                if (tileName.IndexOf(HallNameWordFragments[i], StringComparison.Ordinal) >= 0)
                    return true;
            }
            return false;
        }

        /// <summary>Long horizontal side over short horizontal side of the bounds (<paramref name="sizeX"/>,
        /// <paramref name="sizeZ"/>); a non-finite side or a short side at or below zero is positive infinity.</summary>
        internal static float BoundsAspect(float sizeX, float sizeZ)
        {
            float x = Math.Abs(sizeX);
            float z = Math.Abs(sizeZ);
            if (float.IsNaN(x) || float.IsInfinity(x) || float.IsNaN(z) || float.IsInfinity(z)) return float.PositiveInfinity;
            float shortSide = Math.Min(x, z);
            if (shortSide <= 0f) return float.PositiveInfinity;
            return Math.Max(x, z) / shortSide;
        }

        /// <summary>A dead end has exactly one used doorway; a tile that is not a room name (<see cref="IsRoomName"/>) is a
        /// hall when it has a hall name or a bounds aspect (<see cref="BoundsAspect"/>) over <see cref="HallAspectLimit"/>;
        /// a dead end that is not a hall is preferred.</summary>
        internal static RoomTileClass Classify(int usedDoorways, string tileName, float sizeX, float sizeZ)
        {
            bool deadEnd = usedDoorways == 1;
            bool hallLike = !IsRoomName(tileName) && (IsHallName(tileName) || BoundsAspect(sizeX, sizeZ) > HallAspectLimit);
            return new RoomTileClass(usedDoorways, deadEnd, hallLike, deadEnd && !hallLike);
        }

        /// <summary>The entrance gate for one candidate's walk from the main entrance: a non-finite or negative length
        /// has no path, one shorter than <paramref name="minimumDistance"/> is too close.</summary>
        internal static RoomTileVerdict EntranceVerdict(float pathLength, float minimumDistance)
        {
            if (float.IsNaN(pathLength) || float.IsInfinity(pathLength) || pathLength < 0f) return RoomTileVerdict.NoPath;
            if (pathLength < minimumDistance) return RoomTileVerdict.TooClose;
            return RoomTileVerdict.Candidate;
        }

        /// <summary>
        /// Index into <paramref name="ranked"/> (best first) of the chosen room. With the gate off, the best-ranked
        /// candidate (-1 when there is none) and a NaN distance. With it on, the first candidate whose
        /// <see cref="EntranceVerdict"/> passes, measured lazily in rank order through
        /// <paramref name="entranceDistance"/>, each one passed over counted in <paramref name="counts"/>; -1 and a NaN
        /// distance when every candidate is rejected.
        /// </summary>
        internal static int ChooseRanked(IReadOnlyList<RoomCandidateScore> ranked, bool entranceGate, float minimumDistance,
            Func<RoomCandidateScore, float> entranceDistance, ref RoomGateCounts counts, out float chosenDistance)
        {
            if (ranked == null) throw new ArgumentNullException(nameof(ranked));
            chosenDistance = float.NaN;
            if (!entranceGate)
                return ranked.Count > 0 ? 0 : -1;
            if (entranceDistance == null) throw new ArgumentNullException(nameof(entranceDistance));

            for (int r = 0; r < ranked.Count; r++)
            {
                float distance = entranceDistance(ranked[r]);
                switch (EntranceVerdict(distance, minimumDistance))
                {
                    case RoomTileVerdict.Candidate:
                        chosenDistance = distance;
                        return r;
                    case RoomTileVerdict.TooClose:
                        counts.TooClose++;
                        break;
                    default:
                        counts.NoPath++;
                        break;
                }
            }
            return -1;
        }

        /// <summary>True when the main entrance reached no candidate at all: nothing was chosen, nothing was too close and
        /// every one of the <paramref name="rankedCount"/> candidates had no path.</summary>
        internal static bool ElevatorRetryDue(int chosen, in RoomGateCounts counts, int rankedCount) =>
            chosen < 0 && rankedCount > 0 && counts.TooClose == 0 && counts.NoPath == rankedCount;

        /// <summary>
        /// <see cref="ChooseRanked"/> with a second anchor. With <paramref name="entranceGate"/> off, anchor
        /// <see cref="RoomAnchor.None"/> and the gate-off choice. Otherwise anchor <see cref="RoomAnchor.Entrance"/>
        /// and the walk from the main entrance through <paramref name="entranceDistance"/>; when that reaches no
        /// candidate (<see cref="ElevatorRetryDue"/>) and <paramref name="elevatorGate"/> is on, the counts restart and
        /// the whole ranking is walked again from the Mineshaft elevator's bottom stop through
        /// <paramref name="elevatorDistance"/>, with the same minimum (anchor <see cref="RoomAnchor.Elevator"/>). -1 when
        /// the last walk rejects every candidate: the gate never fails open. <paramref name="counts"/> starts at default.
        /// </summary>
        internal static int ChooseAnchored(IReadOnlyList<RoomCandidateScore> ranked, bool entranceGate, bool elevatorGate,
            float minimumDistance, Func<RoomCandidateScore, float> entranceDistance, Func<RoomCandidateScore, float> elevatorDistance,
            ref RoomGateCounts counts, out float chosenDistance, out RoomAnchor anchor)
        {
            if (ranked == null) throw new ArgumentNullException(nameof(ranked));
            if (!entranceGate)
            {
                anchor = RoomAnchor.None;
                return ChooseRanked(ranked, false, minimumDistance, entranceDistance, ref counts, out chosenDistance);
            }
            if (elevatorGate && elevatorDistance == null) throw new ArgumentNullException(nameof(elevatorDistance));

            anchor = RoomAnchor.Entrance;
            int chosen = ChooseRanked(ranked, true, minimumDistance, entranceDistance, ref counts, out chosenDistance);
            if (!elevatorGate || !ElevatorRetryDue(chosen, in counts, ranked.Count))
                return chosen;

            counts = default;
            anchor = RoomAnchor.Elevator;
            return ChooseRanked(ranked, true, minimumDistance, elevatorDistance, ref counts, out chosenDistance);
        }

        /// <summary>The <c>room</c> line's anchor word: <c>none</c>, <c>entrance</c> or <c>elevator</c>.</summary>
        internal static string AnchorLabel(RoomAnchor anchor)
        {
            switch (anchor)
            {
                case RoomAnchor.Entrance: return "entrance";
                case RoomAnchor.Elevator: return "elevator";
                default: return "none";
            }
        }

        /// <summary>FNV-1a over little-endian UTF-16 code units, then the level seed's four little-endian bytes.</summary>
        internal static uint StableHash(string tileName, int levelSeed)
        {
            unchecked
            {
                uint hash = 2166136261U;
                const uint prime = 16777619U;
                if (tileName != null)
                {
                    for (int i = 0; i < tileName.Length; i++)
                    {
                        char codeUnit = tileName[i];
                        hash = (hash ^ (byte)codeUnit) * prime;
                        hash = (hash ^ (byte)(codeUnit >> 8)) * prime;
                    }
                }
                for (int shift = 0; shift < 32; shift += 8)
                    hash = (hash ^ (byte)(levelSeed >> shift)) * prime;
                return hash;
            }
        }

        /// <summary>Ranks preferred (dead-end, non-hall) rooms first, then deeper paths, larger clearance (NaN last),
        /// smaller hashes and smaller original orders.</summary>
        internal static int CompareScores(in RoomCandidateScore a, in RoomCandidateScore b)
        {
            int comparison = b.Preferred.CompareTo(a.Preferred);
            if (comparison != 0) return comparison;
            comparison = b.PathDepth.CompareTo(a.PathDepth);
            if (comparison != 0) return comparison;
            comparison = b.ClearRadius.CompareTo(a.ClearRadius);
            if (comparison != 0) return comparison;
            comparison = a.Hash.CompareTo(b.Hash);
            return comparison != 0 ? comparison : a.Order.CompareTo(b.Order);
        }

        /// <summary>Sorts the caller's room scores in place, best first; a null list throws.</summary>
        internal static void Rank(List<RoomCandidateScore> scores)
        {
            if (scores == null) throw new ArgumentNullException(nameof(scores));
            scores.Sort((a, b) => CompareScores(in a, in b));
        }
    }
}
