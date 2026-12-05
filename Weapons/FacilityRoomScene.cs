using System.Collections.Generic;
using DunGen;
using UnityEngine;
using UnityEngine.AI;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The live scene's side of <see cref="FacilityRoomRules"/>, shared by the Portal Gun's room search and the wall
    /// mounts' room pass: the current dungeon's tiles and the room gate's NavMesh anchors.
    /// </summary>
    internal static class FacilityRoomScene
    {
        /// <summary>The current dungeon's tiles in <c>AllTiles</c> order (a tile's index is its room order), or null
        /// without a dungeon.</summary>
        internal static IReadOnlyList<Tile> CurrentTiles(RoundManager roundManager)
        {
            RuntimeDungeon runtime = roundManager != null ? roundManager.dungeonGenerator : null;
            DungeonGenerator generator = runtime != null ? runtime.Generator : null;
            Dungeon dungeon = generator != null ? generator.CurrentDungeon : null;
            return dungeon != null ? dungeon.AllTiles : null;
        }

        /// <summary>
        /// The room gate's walk anchors on <paramref name="roundManager"/>'s level: the main entrance on the NavMesh
        /// within <see cref="FacilityRoomRules.EntranceSampleRadius"/>, then the Mineshaft elevator's bottom stop within
        /// <see cref="FacilityRoomRules.ElevatorSampleRadius"/> (the elevator spawns after the NavMesh bake, so its point
        /// is sampled). False, with neither anchor, when the entrance is unknown or off the NavMesh.
        /// </summary>
        internal static bool TrySampleAnchors(RoundManager roundManager, Vector3 entrance, bool entranceKnown, out Vector3 entranceNav,
            out bool elevatorKnown, out Vector3 elevatorNav)
        {
            entranceNav = default;
            elevatorKnown = false;
            elevatorNav = default;
            if (!entranceKnown
                || !NavMesh.SamplePosition(entrance, out NavMeshHit entranceHit, FacilityRoomRules.EntranceSampleRadius, NavMesh.AllAreas))
                return false;

            entranceNav = entranceHit.position;
            MineshaftElevatorController elevator = roundManager.currentMineshaftElevator;
            Transform bottom = elevator != null ? elevator.elevatorBottomPoint : null;
            if (bottom != null
                && NavMesh.SamplePosition(bottom.position, out NavMeshHit elevatorHit, FacilityRoomRules.ElevatorSampleRadius, NavMesh.AllAreas))
            {
                elevatorKnown = true;
                elevatorNav = elevatorHit.position;
            }
            return true;
        }
    }
}
