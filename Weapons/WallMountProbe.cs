using System.Collections.Generic;
using DunGen;
using UnityEngine;
using UnityEngine.AI;
using NVector3 = System.Numerics.Vector3;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Host only, inside the scrap pass: the wall spot of one dungeon tile for a wall mount. Standing points are up
    /// to five floor rays down from the tile bounds' centre and four points a quarter of the way out (slope under
    /// 20 degrees, the NavMesh within 1 m). From each, 16 level rays at <see cref="WallMountRules.CaseCentreHeight"/>
    /// find wall candidates: a normal within 6 degrees of level, inside the tile bounds, on drawn wall
    /// (<see cref="WallMountRules.WallRendered"/>): the hit collider's object carries a <see cref="Renderer"/> that is
    /// on, or that a room culler lists for the probed tile. Every <c>AdjacentRoomCullingModified</c> vanilla hands the
    /// dungeon is looked up once per pass; each lists only the renderers that were on when it took the dungeon and has
    /// switched off those of every tile away from the local player before the scrap pass, so a culled wall passes and a
    /// collision box whose renderer is off by design does not. A candidate is a spot when it clears every doorway
    /// of the tile and every vent
    /// (<see cref="WallMountRules.DoorwayClear"/>, <see cref="WallMountRules.VentClear"/>), a 3 x 3 grid of rays over the
    /// case footprint plus 0.10 m passes <see cref="WallMountRules.FlatPatch"/>, a box the case's width wide, 0.3 m to
    /// 2.1 m above the floor and 1.2 m deep in front of it is empty, and the floor 0.8 m in front is on the NavMesh
    /// within 0.3 m of the room's floor with a clear line from eye height to the case centre. The tile's spot is the
    /// best (<see cref="WallMountRules.BestSpot"/>) against its used doorway. The footprint is the largest case's
    /// (<see cref="WallMountAssets.TryGetFootprint"/>), so a tile's answer holds for either size. Every query uses
    /// <c>collidersAndRoomMaskAndDefault</c> and ignores triggers; each tile is probed at most once per pass and the
    /// buffers are reused.
    /// </summary>
    internal static class WallMountProbe
    {
        private const float FloorRayMargin = 0.5f;
        private const float FloorProbeOffset = 0.25f;
        private const int FanRays = 16;
        private const float BoundsSlack = 0.1f;
        private const float PatchMargin = 0.10f;
        private const float PatchStandOff = 0.6f;
        /// <summary>How far behind the candidate's plane a patch ray may still hit, in metres.</summary>
        private const float PatchReach = 0.3f;
        private const float ClearBottom = 0.3f;
        private const float ClearTop = 2.1f;
        private const float ClearDepth = 1.2f;
        /// <summary>Gap between the wall and the clear box, above the flat-patch tolerance, in metres.</summary>
        private const float ClearWallGap = 0.05f;
        private const float ReachDistance = 0.8f;
        private const float ReachFloorTolerance = 0.3f;
        private const float EyeHeight = 2.36f;
        /// <summary>A facility doorway's width, for a doorway without a socket.</summary>
        private const float DefaultDoorwayWidth = 4.25f;

        private static readonly float FloorMinNormalY = Mathf.Cos(20f * Mathf.Deg2Rad);
        private static readonly float WallMaxNormalY = Mathf.Sin(6f * Mathf.Deg2Rad);

        private struct TileProbe
        {
            public int StandingStart;
            public int StandingCount;
            public Vector3 NavPoint;
            public bool SpotProbed;
            public bool HasSpot;
            public WallMountSpot Spot;
        }

        private static readonly Dictionary<int, TileProbe> Probes = new Dictionary<int, TileProbe>();
        private static readonly List<Vector3> Standing = new List<Vector3>();
        private static readonly List<WallMountSpot> Spots = new List<WallMountSpot>();
        private static readonly List<Vector3> Vents = new List<Vector3>();
        private static readonly NVector3[] PatchPoints = new NVector3[WallMountRules.PatchSamples];
        private static readonly NVector3[] PatchNormals = new NVector3[WallMountRules.PatchSamples];
        private static IReadOnlyList<Tile> _tiles;
        private static int _mask;
        private static Vector3 _footprintMin;
        private static Vector3 _footprintMax;
        private static bool _ventsFound;
        private static AdjacentRoomCullingModified[] _cullers;

        /// <summary>Starts a pass over <paramref name="tiles"/> with the case footprint from the mount root, and finds
        /// the room cullers the way <c>RoundManager.FinishGeneratingLevel</c> does.</summary>
        internal static void Begin(IReadOnlyList<Tile> tiles, int mask, Vector3 footprintMin, Vector3 footprintMax)
        {
            Clear();
            _tiles = tiles;
            _mask = mask;
            _footprintMin = footprintMin;
            _footprintMax = footprintMax;
            _cullers = Object.FindObjectsByType<AdjacentRoomCullingModified>(FindObjectsInactive.Include, FindObjectsSortMode.None);
        }

        /// <summary>The room cullers this pass found.</summary>
        internal static int CullerCount => _cullers != null ? _cullers.Length : 0;

        /// <summary>Forgets the pass's tiles and answers.</summary>
        internal static void Clear()
        {
            Probes.Clear();
            Standing.Clear();
            Spots.Clear();
            Vents.Clear();
            _tiles = null;
            _cullers = null;
            _ventsFound = false;
        }

        /// <summary>The NavMesh point of the tile's first standing point, the end of its entrance walk; false without one.</summary>
        internal static bool TryGetNavPoint(int order, out Vector3 navPoint)
        {
            TileProbe probe = FloorOf(order);
            navPoint = probe.NavPoint;
            return probe.StandingCount > 0;
        }

        /// <summary>The tile's best wall spot, probed once per pass; false when it has none.</summary>
        internal static bool TryGetSpot(int order, out WallMountSpot spot)
        {
            TileProbe probe = FloorOf(order);
            if (!probe.SpotProbed)
            {
                probe.SpotProbed = true;
                probe.HasSpot = FindSpot(_tiles[order], probe, out probe.Spot);
                Probes[order] = probe;
            }
            spot = probe.Spot;
            return probe.HasSpot;
        }

        private static TileProbe FloorOf(int order)
        {
            if (Probes.TryGetValue(order, out TileProbe probe))
                return probe;

            probe.StandingStart = Standing.Count;
            Tile tile = _tiles[order];
            Bounds bounds = tile.Bounds;
            Vector3 centre = bounds.center;
            Vector3 extents = bounds.extents;
            float rayLength = extents.y + FloorRayMargin;
            for (int p = 0; p < 5; p++)
            {
                Vector3 origin = centre;
                if (p == 1) origin.x += extents.x * FloorProbeOffset;
                else if (p == 2) origin.x -= extents.x * FloorProbeOffset;
                else if (p == 3) origin.z += extents.z * FloorProbeOffset;
                else if (p == 4) origin.z -= extents.z * FloorProbeOffset;
                if (!Physics.Raycast(origin, Vector3.down, out RaycastHit hit, rayLength, _mask, QueryTriggerInteraction.Ignore)
                    || hit.normal.y < FloorMinNormalY
                    || !NavMesh.SamplePosition(hit.point, out NavMeshHit nav, FacilityRoomRules.NavMeshSampleRadius, NavMesh.AllAreas))
                    continue;
                if (probe.StandingCount == 0)
                    probe.NavPoint = nav.position;
                Standing.Add(hit.point);
                probe.StandingCount++;
            }
            Probes[order] = probe;
            return probe;
        }

        private static bool FindSpot(Tile tile, TileProbe probe, out WallMountSpot best)
        {
            best = default;
            if (probe.StandingCount == 0)
                return false;
            if (!_ventsFound)
            {
                // RoundManager.allEnemyVents is refreshed only after the scrap pass, so the pass finds its own.
                _ventsFound = true;
                EnemyVent[] vents = Object.FindObjectsOfType<EnemyVent>();
                for (int i = 0; i < vents.Length; i++)
                    Vents.Add(vents[i].transform.position);
            }

            Bounds bounds = tile.Bounds;
            bounds.Expand(BoundsSlack * 2f);
            Vector3 size = bounds.size;
            float fanLength = Mathf.Sqrt(size.x * size.x + size.z * size.z);
            Spots.Clear();
            int order = 0;
            for (int s = 0; s < probe.StandingCount; s++)
            {
                Vector3 floor = Standing[probe.StandingStart + s];
                Vector3 origin = floor + Vector3.up * WallMountRules.CaseCentreHeight;
                for (int k = 0; k < FanRays; k++, order++)
                {
                    float angle = k * (2f * Mathf.PI / FanRays);
                    var direction = new Vector3(Mathf.Sin(angle), 0f, Mathf.Cos(angle));
                    if (!Physics.Raycast(origin, direction, out RaycastHit hit, fanLength, _mask, QueryTriggerInteraction.Ignore)
                        || Mathf.Abs(hit.normal.y) > WallMaxNormalY || !bounds.Contains(hit.point) || !Drawn(tile, hit.collider))
                        continue;

                    Vector3 point = hit.point;
                    Vector3 normal = new Vector3(hit.normal.x, 0f, hit.normal.z).normalized;
                    if (DoorwaysClear(tile, point) && VentsClear(point) && FlatPatch(point, normal) && SpaceClear(point, normal, floor.y)
                        && Reachable(point, normal, floor.y))
                        Spots.Add(new WallMountSpot(WallMountRuntime.ToNumerics(point), WallMountRuntime.ToNumerics(normal), order));
                }
            }

            List<Doorway> used = tile.UsedDoorways;
            Doorway entry = used != null && used.Count > 0 ? used[0] : null;
            Vector3 doorway = entry != null ? entry.transform.position : tile.Bounds.center;
            int chosen = WallMountRules.BestSpot(Spots, WallMountRuntime.ToNumerics(doorway));
            if (chosen < 0)
                return false;
            best = Spots[chosen];
            return true;
        }

        /// <summary><see cref="WallMountRules.WallRendered"/> for the hit collider's object; the culler lists are read
        /// only for a renderer that is off.</summary>
        private static bool Drawn(Tile tile, Collider collider)
        {
            bool hasRenderer = collider.TryGetComponent(out Renderer renderer);
            bool enabled = hasRenderer && renderer.enabled;
            return WallMountRules.WallRendered(hasRenderer, enabled, hasRenderer && !enabled && OnCullerList(tile, renderer));
        }

        /// <summary>True when a room culler of this pass lists <paramref name="renderer"/> under <paramref name="tile"/>,
        /// keyed by the same tile objects as <c>Dungeon.AllTiles</c>.</summary>
        private static bool OnCullerList(Tile tile, Renderer renderer)
        {
            for (int i = 0; i < _cullers.Length; i++)
            {
                AdjacentRoomCullingModified culler = _cullers[i];
                if (culler != null && culler.tileRenderers.TryGetValue(tile, out List<Renderer> listed) && listed.Contains(renderer))
                    return true;
            }
            return false;
        }

        private static bool DoorwaysClear(Tile tile, Vector3 point)
        {
            List<Doorway> doorways = tile.AllDoorways;
            if (doorways == null)
                return true;
            NVector3 spot = WallMountRuntime.ToNumerics(point);
            float caseWidth = _footprintMax.x - _footprintMin.x;
            for (int i = 0; i < doorways.Count; i++)
            {
                Doorway doorway = doorways[i];
                if (doorway == null)
                    continue;
                DoorwaySocket socket = doorway.Socket;
                float width = socket != null ? socket.Size.x : DefaultDoorwayWidth;
                if (!WallMountRules.DoorwayClear(spot, WallMountRuntime.ToNumerics(doorway.transform.position), width, caseWidth))
                    return false;
            }
            return true;
        }

        private static bool VentsClear(Vector3 point)
        {
            NVector3 spot = WallMountRuntime.ToNumerics(point);
            for (int i = 0; i < Vents.Count; i++)
            {
                if (!WallMountRules.VentClear(spot, WallMountRuntime.ToNumerics(Vents[i])))
                    return false;
            }
            return true;
        }

        private static bool FlatPatch(Vector3 point, Vector3 normal)
        {
            Vector3 along = Vector3.Cross(Vector3.up, normal);
            float rayLength = PatchStandOff + PatchReach;
            int sample = 0;
            for (int row = 0; row < 3; row++)
            {
                float v = row == 0 ? _footprintMin.y - PatchMargin
                    : row == 1 ? (_footprintMin.y + _footprintMax.y) * 0.5f : _footprintMax.y + PatchMargin;
                for (int column = 0; column < 3; column++, sample++)
                {
                    float u = column == 0 ? _footprintMin.x - PatchMargin
                        : column == 1 ? (_footprintMin.x + _footprintMax.x) * 0.5f : _footprintMax.x + PatchMargin;
                    Vector3 origin = point + along * u + Vector3.up * v + normal * PatchStandOff;
                    if (!Physics.Raycast(origin, -normal, out RaycastHit hit, rayLength, _mask, QueryTriggerInteraction.Ignore))
                        return false;
                    PatchPoints[sample] = WallMountRuntime.ToNumerics(hit.point);
                    PatchNormals[sample] = WallMountRuntime.ToNumerics(hit.normal);
                }
            }
            return WallMountRules.FlatPatch(PatchPoints, PatchNormals);
        }

        private static bool SpaceClear(Vector3 point, Vector3 normal, float floorY)
        {
            Vector3 along = Vector3.Cross(Vector3.up, normal);
            float depth = ClearDepth - ClearWallGap;
            Vector3 centre = new Vector3(point.x, floorY + (ClearBottom + ClearTop) * 0.5f, point.z)
                + along * ((_footprintMin.x + _footprintMax.x) * 0.5f) + normal * (ClearWallGap + depth * 0.5f);
            var halfExtents = new Vector3((_footprintMax.x - _footprintMin.x) * 0.5f, (ClearTop - ClearBottom) * 0.5f, depth * 0.5f);
            return !Physics.CheckBox(centre, halfExtents, Quaternion.LookRotation(normal, Vector3.up), _mask, QueryTriggerInteraction.Ignore);
        }

        private static bool Reachable(Vector3 point, Vector3 normal, float floorY)
        {
            Vector3 stand = new Vector3(point.x, floorY, point.z) + normal * ReachDistance;
            if (!NavMesh.SamplePosition(stand, out NavMeshHit _, ReachFloorTolerance, NavMesh.AllAreas))
                return false;
            Vector3 eye = new Vector3(stand.x, floorY + EyeHeight, stand.z);
            Vector3 caseCentre = point + normal * ((_footprintMin.z + _footprintMax.z) * 0.5f)
                + Vector3.up * ((_footprintMin.y + _footprintMax.y) * 0.5f);
            return !Physics.Linecast(eye, caseCentre, _mask, QueryTriggerInteraction.Ignore);
        }
    }
}
