using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using DunGen;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;
using NQuaternion = System.Numerics.Quaternion;
using NVector3 = System.Numerics.Vector3;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Wall mounts for Better Armory weapons found in the facility.
    ///
    /// <b>Host, inside vanilla's scrap pass</b> (<c>WallMountPatches</c>): <see cref="BeginPass"/> reads
    /// <see cref="ArmoryContentConfig.WallMounts"/> once. Each unspawned Better Armory weapon reaches
    /// <see cref="HostBeforeScrapSpawn"/> from the <c>NetworkObject.Spawn</c> prefix; the first one ranks the dungeon's
    /// dead ends (<see cref="WallMountRoomPass"/>) and asks every room reserver once. A weapon that gets a room and
    /// a wall spot (<see cref="WallMountProbe"/>) is moved to its pose on the case's ledge and locked before Netcode
    /// serialises its spawn, so every peer's copy starts there. <see cref="HostAfterPass"/> builds the host's mounts
    /// and sends each state; <see cref="EndPass"/> releases any placement that got no mount. A refusal leaves the
    /// weapon as vanilla spawned it and logs one line.
    ///
    /// <b>Host, on demand</b> (<see cref="WallMountDebugApi"/>): <see cref="DebugBuild"/> puts one chosen weapon's case on
    /// the rule-passing wall spot nearest an asked point, with the same pose before spawn, record and state as a mount
    /// of the pass; <see cref="DebugRemove"/> takes those cases away on every peer with a state marked
    /// <see cref="WallMountFlags.Removed"/>.
    ///
    /// <b>Every peer</b>: a record per weapon NetworkObjectId holds the mount pose, the local mount
    /// (<see cref="WallMountCase"/>, no NetworkObject) and the weapon. The driver's <c>LateUpdate</c> runs only while
    /// records exist: it latches a weapon taken or gone, keeps a closed case's weapon locked (not grabbable, not
    /// grabbable by enemies, out of the Hoarding Bug's list) and re-parks every untaken weapon at its pose. The host
    /// alone decides opening (<see cref="HostRequestOpen"/>) and opens a closed case whose weapon it finds held.
    /// </summary>
    internal sealed class WallMountRuntime : MonoBehaviour
    {
        private const string LogPrefix = "[WallMount] ";
        /// <summary>Seconds a peer waits for the weapon object a state names before it stops looking.</summary>
        private const float ResolveSeconds = 30f;
        private const int InitialCornerCapacity = 64;

        /// <summary>A weapon the host moved to a wall pose this pass, waiting for its mount.</summary>
        private sealed class Placement
        {
            internal GrabbableObject Item;
            internal string WeaponId;
            internal byte PoseIndex;
            internal WallMountSize Size;
            internal Vector3 MountPosition;
            internal float YawDegrees;
            internal int TileOrder;
            internal string Room;
            internal RoomAnchor Anchor;
            internal float Walk;
            /// <summary>The item's flags as vanilla spawned it, given back on a release.</summary>
            internal bool Grabbable;
            internal bool GrabbableToEnemies;
            internal bool Done;
        }

        private sealed class Record
        {
            internal ulong WeaponId;
            internal WallMountSize Size;
            internal byte PoseIndex;
            internal Vector3 MountPosition;
            internal float YawDegrees;
            internal Vector3 ItemPosition;
            internal Quaternion ItemRotation;
            /// <summary>The park's fall start and floor target, in the weapon's parent space.</summary>
            internal Vector3 ParkLocal;
            internal WallMountCase Mount;
            internal GrabbableObject Weapon;
            internal bool Resolved;
            /// <summary>While the weapon is not resolved: the time to stop looking for it, or 0 when not looking.</summary>
            internal float ResolveUntil;
            internal bool Opened;
            internal bool Taken;
            /// <summary>The weapon's flags and Hoarding Bug entry are held off by this record.</summary>
            internal bool Locked;
            /// <summary>Host: built by <see cref="DebugBuild"/>, not the scrap pass.</summary>
            internal bool Debug;
        }

        private static readonly List<Record> Records = new List<Record>();
        private static readonly Dictionary<ulong, Record> RecordsById = new Dictionary<ulong, Record>();
        private static readonly List<Placement> Placements = new List<Placement>();
        private static readonly WallMountRoomPass Rooms = new WallMountRoomPass();
        private static readonly List<(string Label, Func<int> ReservedTileOrder)> Reservers = new List<(string, Func<int>)>();
        /// <summary>The room pass's lazy measures, made once so a pass allocates no delegate.</summary>
        private static readonly Func<RoomCandidateScore, float> EntranceWalkOf = score => Walk(_entranceNav, score);
        private static readonly Func<RoomCandidateScore, float> ElevatorWalkOf = score => Walk(_elevatorNav, score);
        private static readonly Func<RoomCandidateScore, bool> HasWallSpotOf = score => WallMountProbe.TryGetSpot(score.Order, out _);

        private static WallMountRuntime _driver;
        private static NavMeshPath _path;
        private static Vector3[] _corners = new Vector3[InitialCornerCapacity];
        private static bool _inPass;
        private static bool _passEnabled;
        private static bool _roomsBuilt;
        private static IReadOnlyList<Tile> _tiles;
        private static bool _entranceGate;
        private static bool _elevatorGate;
        private static Vector3 _entranceNav;
        private static Vector3 _elevatorNav;
        private static float _nextUpdateFailureLog;

        /// <summary>Host: the scrap pass is open; the <c>Spawn</c> prefix's only check outside it.</summary>
        internal static bool InPass => _inPass;

        /// <summary>Another feature keeps a dungeon tile for itself each pass: <paramref name="reservedTileOrder"/>
        /// returns its <c>AllTiles</c> index or -1. Asked once per pass, on the pass's first weapon, inside try/catch.
        /// A second registration under the same label replaces the first.</summary>
        internal static void RegisterRoomReserver(string label, Func<int> reservedTileOrder)
        {
            if (string.IsNullOrEmpty(label) || reservedTileOrder == null)
                return;
            for (int i = 0; i < Reservers.Count; i++)
            {
                if (Reservers[i].Label == label)
                {
                    Reservers[i] = (label, reservedTileOrder);
                    return;
                }
            }
            Reservers.Add((label, reservedTileOrder));
        }

        // -----------------------------------------------------------------------------------------
        // Host: the scrap pass
        // -----------------------------------------------------------------------------------------

        /// <summary>Host, before the scrap pass: opens it with the host's setting.</summary>
        internal static void BeginPass()
        {
            ClearPass();
            _inPass = true;
            _passEnabled = ArmoryContentConfig.WallMounts;
        }

        /// <summary>
        /// Host, from the <c>NetworkObject.Spawn</c> prefix inside the pass: an unspawned Better Armory weapon of its
        /// own catalog goes to its room's wall pose, locked, or stays as vanilla spawned it with one line naming the
        /// reason. A step that throws puts the item's pose, fall fields and flags back.
        /// </summary>
        internal static void HostBeforeScrapSpawn(NetworkObject networkObject)
        {
            if (!_passEnabled || networkObject == null || networkObject.IsSpawned)
                return;
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsServer || !TryGetOwnWeapon(networkObject, out GrabbableObject item, out string weaponId))
                return;

            Transform itemTransform = item.transform;
            Vector3 position = itemTransform.position;
            Quaternion rotation = itemTransform.rotation;
            Vector3 startFalling = item.startFallingPosition;
            Vector3 targetFloor = item.targetFloorPosition;
            bool grabbable = item.grabbable;
            bool grabbableToEnemies = item.grabbableToEnemies;
            try
            {
                string reason = Place(item, weaponId, grabbable, grabbableToEnemies);
                if (reason != null)
                    Plugin.Log?.LogInfo(LogPrefix + "floor weapon=" + weaponId + " reason=" + reason);
            }
            catch (Exception e)
            {
                itemTransform.SetPositionAndRotation(position, rotation);
                item.startFallingPosition = startFalling;
                item.targetFloorPosition = targetFloor;
                item.grabbable = grabbable;
                item.grabbableToEnemies = grabbableToEnemies;
                Plugin.Log?.LogWarning(LogPrefix + "floor weapon=" + weaponId + " reason=" + WallMountReason.Error + " " + e);
            }
        }

        /// <summary>
        /// Host, from the scrap pass's postfix: each placed weapon that spawned gets its mount and record, and its
        /// state goes to every peer. A placement whose mount fails is released and logged; the rest go on.
        /// </summary>
        internal static void HostAfterPass()
        {
            for (int i = 0; i < Placements.Count; i++)
            {
                Placement placement = Placements[i];
                GrabbableObject item = placement.Item;
                if (placement.Done || item == null || !item.IsSpawned)
                    continue;

                placement.Done = true;
                ulong weaponId = item.NetworkObjectId;
                try
                {
                    Record record = AddRecord(weaponId, placement.Size, placement.PoseIndex, placement.MountPosition, placement.YawDegrees);
                    if (record == null)
                    {
                        Release(placement, "the mount was not built");
                        continue;
                    }

                    record.Weapon = item;
                    record.Resolved = true;
                    record.Locked = true;
                    WallMountNet.PublishState(StateOf(record, WallMountFlags.None));
                    Plugin.Log?.LogInfo(string.Format(CultureInfo.InvariantCulture,
                        "{0}mounted weapon={1} id={2} case={3} tile={4} room='{5}' anchor={6} walk={7} at=({8:F2}, {9:F2}, {10:F2}) yaw={11:F0}",
                        LogPrefix, placement.WeaponId, weaponId, placement.Size, placement.TileOrder, placement.Room,
                        FacilityRoomRules.AnchorLabel(placement.Anchor),
                        float.IsNaN(placement.Walk) ? "n/a" : placement.Walk.ToString("F1", CultureInfo.InvariantCulture),
                        placement.MountPosition.x, placement.MountPosition.y, placement.MountPosition.z, placement.YawDegrees));
                }
                catch (Exception e)
                {
                    if (RecordsById.TryGetValue(weaponId, out Record failed))
                        Retire(failed);
                    Release(placement, e.ToString());
                }
            }
        }

        /// <summary>Host, from the scrap pass's finalizer on every path: closes the pass and releases each placement
        /// that never got a mount.</summary>
        internal static void EndPass()
        {
            if (!_inPass)
                return;
            for (int i = 0; i < Placements.Count; i++)
            {
                Placement placement = Placements[i];
                if (placement.Done)
                    continue;
                placement.Done = true;
                Release(placement, "the scrap pass ended before its mount was built");
            }
            ClearPass();
        }

        private static string Place(GrabbableObject item, string weaponId, bool grabbable, bool grabbableToEnemies)
        {
            if (item.transform.parent != null)
                return WallMountReason.SpawnWithParent;
            int poseIndex = WallMountRules.PoseIndexOf(weaponId);
            if (poseIndex < 0)
                return WallMountReason.NoPose;
            WallMountSize size = WallMountRules.SizeFor(WallMountRules.Poses[poseIndex]);
            if (!WallMountAssets.TryGetShape(size, out WallMountShape shape))
                return WallMountReason.NoBundle;
            if (!_roomsBuilt)
                BuildRooms();
            if (_tiles == null)
                return WallMountReason.NoDungeon;

            string reason = Rooms.Next(_entranceGate, _elevatorGate, EntranceWalkOf, ElevatorWalkOf, HasWallSpotOf,
                out RoomCandidateScore room, out RoomAnchor anchor, out float walk);
            if (reason != null)
                return reason;

            WallMountProbe.TryGetSpot(room.Order, out WallMountSpot spot);
            Vector3 mountPosition = ToUnity(spot.Position);
            float yaw = Mathf.Atan2(spot.Normal.X, spot.Normal.Z) * Mathf.Rad2Deg;
            ItemPose(in shape, poseIndex, mountPosition, yaw, out Vector3 itemPosition, out Quaternion itemRotation);
            item.transform.SetPositionAndRotation(itemPosition, itemRotation);
            item.startFallingPosition = itemPosition;
            item.targetFloorPosition = itemPosition;
            item.grabbable = false;
            item.grabbableToEnemies = false;
            Placements.Add(new Placement
            {
                Item = item,
                WeaponId = weaponId,
                PoseIndex = (byte)poseIndex,
                Size = size,
                MountPosition = mountPosition,
                YawDegrees = yaw,
                TileOrder = room.Order,
                Room = _tiles[room.Order].name,
                Anchor = anchor,
                Walk = walk,
                Grabbable = grabbable,
                GrabbableToEnemies = grabbableToEnemies,
            });
            return null;
        }

        /// <summary>
        /// The pass's first weapon: the dungeon's tiles go into <see cref="Rooms"/> (start and entrance tiles and
        /// non-dead-ends are dropped there), the entrance gate takes the Portal Gun's anchors
        /// (<see cref="FacilityRoomScene.TrySampleAnchors"/>), and every room reserver is asked once. No dungeon leaves
        /// <see cref="_tiles"/> null.
        /// </summary>
        private static void BuildRooms()
        {
            _roomsBuilt = true;
            RoundManager roundManager = RoundManager.Instance;
            IReadOnlyList<Tile> tiles = FacilityRoomScene.CurrentTiles(roundManager);
            StartOfRound round = StartOfRound.Instance;
            if (tiles == null || round == null || !WallMountAssets.TryGetFootprint(out Vector3 footprintMin, out Vector3 footprintMax))
                return;

            _tiles = tiles;
            WallMountProbe.Begin(tiles, round.collidersAndRoomMaskAndDefault, footprintMin, footprintMax);
            int seed = round.randomMapSeed;
            Vector3 entrance = RoundManager.FindMainEntrancePosition(getTeleportPosition: true, getOutsideEntrance: false);
            bool entranceKnown = entrance != Vector3.zero;
            for (int i = 0; i < tiles.Count; i++)
            {
                Tile tile = tiles[i];
                if (tile == null)
                    continue;
                TilePlacementData placement = tile.Placement;
                if (placement == null || !tile.HasValidBounds)
                    continue;
                Bounds bounds = tile.Bounds;
                Rooms.AddTile(i, tile.UsedDoorways != null ? tile.UsedDoorways.Count : 0, tile.name, bounds.size.x, bounds.size.z,
                    placement.IsOnMainPath, placement.PathDepth, entranceKnown && bounds.Contains(entrance), seed);
            }

            _entranceGate = FacilityRoomScene.TrySampleAnchors(roundManager, entrance, entranceKnown, out _entranceNav,
                out _elevatorGate, out _elevatorNav);

            string reserved = string.Empty;
            for (int i = 0; i < Reservers.Count; i++)
            {
                (string label, Func<int> reservedTileOrder) = Reservers[i];
                try
                {
                    int order = reservedTileOrder();
                    if (order < 0)
                        continue;
                    Rooms.Reserve(order);
                    reserved += " " + label + "=" + order.ToString(CultureInfo.InvariantCulture);
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning(LogPrefix + "room reserver '" + label + "' failed; its room is not kept: " + e);
                }
            }

            Plugin.Log?.LogInfo(string.Format(CultureInfo.InvariantCulture, "{0}rooms tiles={1} deadends={2} gate={3} cullers={4}{5}",
                LogPrefix, tiles.Count, Rooms.Candidates,
                !_entranceGate ? "off" : _elevatorGate ? "entrance+elevator" : "entrance", WallMountProbe.CullerCount,
                reserved.Length > 0 ? " reserved" + reserved : string.Empty));
        }

        /// <summary>The NavMesh walk in metres from <paramref name="origin"/> to the room's first standing point, or NaN
        /// without a complete path. The corner buffer is reused and doubled while a path fills it.</summary>
        private static float Walk(Vector3 origin, RoomCandidateScore score)
        {
            if (!WallMountProbe.TryGetNavPoint(score.Order, out Vector3 target))
                return float.NaN;
            if (_path == null)
                _path = new NavMeshPath();
            if (!NavMesh.CalculatePath(origin, target, NavMesh.AllAreas, _path) || _path.status != NavMeshPathStatus.PathComplete)
                return float.NaN;

            int count;
            while ((count = _path.GetCornersNonAlloc(_corners)) >= _corners.Length)
                _corners = new Vector3[_corners.Length * 2];
            float length = 0f;
            for (int i = 1; i < count; i++)
                length += Vector3.Distance(_corners[i - 1], _corners[i]);
            return length;
        }

        /// <summary>Gives a placed weapon its vanilla flags back and drops it from its pose with vanilla's fall.</summary>
        private static void Release(Placement placement, string detail)
        {
            try
            {
                GrabbableObject item = placement.Item;
                if (item != null)
                {
                    item.grabbable = placement.Grabbable;
                    item.grabbableToEnemies = placement.GrabbableToEnemies;
                    item.FallToGround();
                }
            }
            catch (Exception e)
            {
                detail += "; release failed: " + e.Message;
            }
            Plugin.Log?.LogWarning(LogPrefix + "floor weapon=" + placement.WeaponId + " reason=" + WallMountReason.MountFailed + " " + detail);
        }

        private static void ClearPass()
        {
            _inPass = false;
            _passEnabled = false;
            _roomsBuilt = false;
            _tiles = null;
            _entranceGate = false;
            _elevatorGate = false;
            _entranceNav = default;
            _elevatorNav = default;
            Placements.Clear();
            Rooms.Clear();
            WallMountProbe.Clear();
        }

        /// <summary>A <see cref="Y4NGZWeaponBase"/>, or a <see cref="Y4NGZWeaponItem"/> clone, whose config id is one of
        /// Better Armory's own weapons (not an external one; an unknown id resolves to another weapon's config).</summary>
        private static bool TryGetOwnWeapon(NetworkObject networkObject, out GrabbableObject item, out string weaponId)
        {
            if (networkObject.TryGetComponent(out Y4NGZWeaponBase native))
            {
                item = native;
                weaponId = native.ConfigId;
            }
            else if (networkObject.TryGetComponent(out Y4NGZWeaponItem clone) && networkObject.TryGetComponent(out item))
            {
                weaponId = clone.ConfigId;
            }
            else
            {
                item = null;
                weaponId = null;
                return false;
            }
            return !string.IsNullOrEmpty(weaponId) && WeaponCatalog.ById(weaponId).Id == weaponId && !WeaponCatalog.IsExternal(weaponId);
        }

        // -----------------------------------------------------------------------------------------
        // Host: opening and snapshots
        // -----------------------------------------------------------------------------------------

        /// <summary>The local player finished the hold on a closed case: the host decides at once, a client asks it.</summary>
        internal static void RequestOpen(ulong weaponId)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening)
                return;
            if (manager.IsServer)
                HostRequestOpen(weaponId, manager.LocalClientId);
            else
                WallMountNet.SendOpen(weaponId);
        }

        /// <summary>Host: opens the case when <see cref="WallMountRules.DecideOpen"/> allows it for the sender's player, and
        /// tells every peer.</summary>
        internal static void HostRequestOpen(ulong weaponId, ulong senderClientId)
        {
            bool known = RecordsById.TryGetValue(weaponId, out Record record);
            PlayerControllerB player = PlayerOf(senderClientId);
            bool alive = player != null && !player.isPlayerDead;
            float distance = known && alive ? Vector3.Distance(player.transform.position, record.MountPosition) : float.PositiveInfinity;
            WallMountOpenVerdict verdict = WallMountRules.DecideOpen(known, known && record.Opened, alive, distance);
            if (verdict != WallMountOpenVerdict.Open)
            {
                Plugin.Log?.LogDebug(LogPrefix + "open refused id=" + weaponId + " client=" + senderClientId + " verdict=" + verdict);
                return;
            }

            Open(record, live: true);
            WallMountNet.PublishState(StateOf(record, WallMountFlags.Opened | (record.Taken ? WallMountFlags.Empty : WallMountFlags.None)));
            Plugin.Log?.LogInfo(LogPrefix + "opened id=" + weaponId + " client=" + senderClientId);
        }

        /// <summary>Host: every record's state to a joining client, marked as a snapshot.</summary>
        internal static void HostOnSnapshotRequest(ulong clientId)
        {
            for (int i = 0; i < Records.Count; i++)
            {
                Record record = Records[i];
                WallMountFlags flags = WallMountFlags.Snapshot;
                if (record.Opened)
                    flags |= WallMountFlags.Opened;
                if (record.Taken || record.Weapon == null)
                    flags |= WallMountFlags.Empty;
                WallMountNet.SendState(clientId, StateOf(record, flags));
            }
        }

        private static PlayerControllerB PlayerOf(ulong clientId)
        {
            StartOfRound round = StartOfRound.Instance;
            PlayerControllerB[] players = round != null ? round.allPlayerScripts : null;
            if (players == null)
                return null;
            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB player = players[i];
                if (player != null && player.isPlayerControlled && player.actualClientId == clientId)
                    return player;
            }
            return null;
        }

        // -----------------------------------------------------------------------------------------
        // Host: debug cases (WallMountDebugApi)
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// Host, outside the scrap pass, once the level has finished generating for every player (before that, the pass
        /// still to come would clear the host's records alone), and whatever the Wall Mounts setting: one case holding the weapon
        /// <paramref name="query"/> names (<see cref="WallMountDebugRules.MatchWeapon"/>) on the rule-passing wall spot
        /// nearest <paramref name="point"/> (<see cref="TryFindDebugSpot"/>). The weapon is posed, locked and spawned as
        /// the pass's spawn prefix leaves it, then gets the record and state of <see cref="HostAfterPass"/>, marked as a
        /// debug case. A mount that fails despawns the weapon. True and one line describing the case, or false and the
        /// refusal.
        /// </summary>
        internal static bool DebugBuild(string query, Vector3 point, out string result)
        {
            NetworkManager manager = NetworkManager.Singleton;
            StartOfRound round = StartOfRound.Instance;
            RoundManager roundManager = RoundManager.Instance;
            IReadOnlyList<Tile> tiles = round != null && roundManager != null ? FacilityRoomScene.CurrentTiles(roundManager) : null;
            bool bundle = WallMountAssets.TryGetFootprint(out Vector3 footprintMin, out Vector3 footprintMax);
            result = WallMountDebugRules.BuildRefusal(manager != null && manager.IsServer,
                tiles != null && tiles.Count > 0 && roundManager.dungeonFinishedGeneratingForAllPlayers,
                round != null && round.shipIsLeaving, _inPass, bundle, ToNumerics(point));
            if (result != null)
                return false;

            List<(string Id, string Name)> weapons = WallMountDebugRules.PoseWeapons();
            result = WallMountDebugRules.MatchWeapon(query, weapons, out int poseIndex);
            if (result != null)
                return false;
            (string weaponId, string name) = weapons[poseIndex];
            WallMountSize size = WallMountRules.SizeFor(WallMountRules.Poses[poseIndex]);
            if (!WallMountAssets.TryGetShape(size, out WallMountShape shape))
            {
                result = "the wall mount bundle has no " + size + " case";
                return false;
            }
            GameObject prefab = WeaponRuntimeRegistry.PrefabFor(weaponId);
            if (prefab == null)
            {
                result = "weapon '" + name + "' is not registered on this host";
                return false;
            }
            if (!TryFindDebugSpot(tiles, round.collidersAndRoomMaskAndDefault, footprintMin, footprintMax, point,
                out WallMountSpot spot, out int tileOrder, out int tried))
            {
                result = WallMountDebugRules.NoWallSpot;
                return false;
            }

            Vector3 mountPosition = ToUnity(spot.Position);
            float yaw = Mathf.Atan2(spot.Normal.X, spot.Normal.Z) * Mathf.Rad2Deg;
            ItemPose(in shape, poseIndex, mountPosition, yaw, out Vector3 itemPosition, out Quaternion itemRotation);
            GameObject instance = Instantiate(prefab, itemPosition, itemRotation);
            instance.SetActive(true);
            NetworkObject networkObject = instance.GetComponent<NetworkObject>();
            GrabbableObject item = instance.GetComponent<GrabbableObject>();
            if (networkObject == null || item == null)
            {
                Destroy(instance);
                result = "weapon '" + name + "' has no NetworkObject or GrabbableObject";
                return false;
            }
            item.startFallingPosition = itemPosition;
            item.targetFloorPosition = itemPosition;
            item.grabbable = false;
            item.grabbableToEnemies = false;
            try
            {
                networkObject.Spawn();
            }
            catch (Exception e)
            {
                Destroy(instance);
                result = "weapon '" + name + "' did not spawn: " + e.Message;
                return false;
            }

            ulong weaponNetworkId = networkObject.NetworkObjectId;
            Record record;
            try
            {
                record = AddRecord(weaponNetworkId, size, (byte)poseIndex, mountPosition, yaw);
            }
            catch (Exception e)
            {
                if (RecordsById.TryGetValue(weaponNetworkId, out Record failed))
                    Retire(failed);
                networkObject.Despawn();
                result = "the mount was not built: " + e.Message;
                return false;
            }
            if (record == null)
            {
                networkObject.Despawn();
                result = "the mount was not built";
                return false;
            }

            record.Weapon = item;
            record.Resolved = true;
            record.Locked = true;
            record.Debug = true;
            WallMountNet.PublishState(StateOf(record, WallMountFlags.None));
            string room = tiles[tileOrder].name;
            float distance = Vector3.Distance(point, mountPosition);
            Plugin.Log?.LogInfo(string.Format(CultureInfo.InvariantCulture,
                "{0}debug mounted weapon={1} id={2} case={3} tile={4} room='{5}' at=({6:F2}, {7:F2}, {8:F2}) yaw={9:F0} distance={10:F1}",
                LogPrefix, weaponId, weaponNetworkId, size, tileOrder, room, mountPosition.x, mountPosition.y, mountPosition.z, yaw,
                distance));
            result = string.Format(CultureInfo.InvariantCulture,
                "built weapon='{0}' id={1} case={2} room='{3}' at=({4:F2}, {5:F2}, {6:F2}) yaw={7:F0} distance={8:F1} tried={9}",
                name, weaponNetworkId, size, room, mountPosition.x, mountPosition.y, mountPosition.z, yaw, distance, tried);
            return true;
        }

        /// <summary>
        /// The debug case's wall spot: the valid tiles nearest <paramref name="point"/> first
        /// (<see cref="WallMountDebugRules.TileOrder"/>), each probed as the pass probes it, until one's spot keeps
        /// <see cref="WallMountDebugRules.DebugCaseSpacing"/> from every case. <paramref name="tried"/> counts the tiles
        /// probed. The probe is cleared on every path.
        /// </summary>
        private static bool TryFindDebugSpot(IReadOnlyList<Tile> tiles, int mask, Vector3 footprintMin, Vector3 footprintMax,
            Vector3 point, out WallMountSpot spot, out int tileOrder, out int tried)
        {
            spot = default;
            tileOrder = -1;
            tried = 0;
            var candidates = new List<WallMountDebugTile>(tiles.Count);
            for (int i = 0; i < tiles.Count; i++)
            {
                Tile tile = tiles[i];
                bool valid = tile != null && tile.Placement != null && tile.HasValidBounds;
                Bounds bounds = valid ? tile.Bounds : default;
                candidates.Add(new WallMountDebugTile(i, valid, ToNumerics(bounds.min), ToNumerics(bounds.max)));
            }
            var mounts = new List<NVector3>(Records.Count);
            for (int i = 0; i < Records.Count; i++)
                mounts.Add(ToNumerics(Records[i].MountPosition));
            List<int> orders = WallMountDebugRules.TileOrder(candidates, ToNumerics(point));

            WallMountProbe.Begin(tiles, mask, footprintMin, footprintMax);
            try
            {
                for (int i = 0; i < orders.Count; i++)
                {
                    tried++;
                    if (WallMountProbe.TryGetSpot(orders[i], out spot) && WallMountDebugRules.Spaced(spot.Position, mounts))
                    {
                        tileOrder = orders[i];
                        return true;
                    }
                }
                return false;
            }
            finally
            {
                WallMountProbe.Clear();
            }
        }

        /// <summary>Host: every debug case is sent to every peer marked <see cref="WallMountFlags.Removed"/> and retired
        /// here. Its weapon is despawned while it is still untaken; a taken one stays with its holder. True and one
        /// summary line, or false and the refusal.</summary>
        internal static bool DebugRemove(out string result)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsServer)
            {
                result = WallMountDebugRules.HostOnly;
                return false;
            }

            int removed = 0;
            int despawned = 0;
            for (int i = Records.Count - 1; i >= 0; i--)
            {
                Record record = Records[i];
                if (!record.Debug)
                    continue;
                WallMountNet.PublishState(StateOf(record, WallMountFlags.Removed));
                GrabbableObject weapon = record.Weapon;
                bool untaken = !record.Taken && weapon != null && weapon.IsSpawned && !weapon.isHeld && !weapon.isHeldByEnemy
                    && weapon.parentObject == null && !weapon.heldByPlayerOnServer && !weapon.isPocketed;
                Retire(record);
                removed++;
                if (!untaken)
                    continue;
                HoarderBugAI.grabbableObjectsInMap.Remove(weapon.gameObject);
                weapon.NetworkObject.Despawn();
                despawned++;
            }

            result = string.Format(CultureInfo.InvariantCulture, "removed {0} debug case(s), despawned {1} weapon(s)", removed, despawned);
            Plugin.Log?.LogInfo(LogPrefix + "debug " + result);
            return true;
        }

        /// <summary>Any peer: one line per case this peer shows; whether a debug build made it is known on the host
        /// alone, so a client prints <c>made=?</c>.</summary>
        internal static string DebugList()
        {
            if (Records.Count == 0)
                return "no wall cases on this peer";
            NetworkManager manager = NetworkManager.Singleton;
            bool host = manager != null && manager.IsServer;
            var text = new StringBuilder();
            for (int i = 0; i < Records.Count; i++)
            {
                Record record = Records[i];
                if (i > 0)
                    text.Append('\n');
                text.AppendFormat(CultureInfo.InvariantCulture,
                    "id={0} weapon='{1}' case={2} at=({3:F2}, {4:F2}, {5:F2}) yaw={6:F0} state={7} made={8}",
                    record.WeaponId, WeaponCatalog.ById(WallMountRules.Poses[record.PoseIndex].WeaponId).DisplayName, record.Size,
                    record.MountPosition.x, record.MountPosition.y, record.MountPosition.z, record.YawDegrees,
                    record.Taken ? "taken" : record.Opened ? "open" : "closed", !host ? "?" : record.Debug ? "debug" : "natural");
            }
            return text.ToString();
        }

        // -----------------------------------------------------------------------------------------
        // Every peer: records
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// Client: the host's state for one weapon. A state marked <see cref="WallMountFlags.Removed"/> retires the
        /// record, if any, and builds none. A state with another pose replaces the record; a new record builds
        /// its mount at once. <see cref="WallMountRules.DecideApply"/> then parks, opens or empties it; a peer that sees
        /// a case for the first time already open shows it open without the swing. The same state twice changes nothing.
        /// </summary>
        internal static void OnStateReceived(in WallMountState state)
        {
            if ((state.Flags & WallMountFlags.Removed) != 0)
            {
                if (RecordsById.TryGetValue(state.WeaponNetworkId, out Record removed))
                    Retire(removed);
                return;
            }
            Vector3 mountPosition = ToUnity(state.Position);
            bool created = false;
            if (!RecordsById.TryGetValue(state.WeaponNetworkId, out Record record) || record.Size != state.Size
                || record.PoseIndex != state.PoseIndex || record.MountPosition != mountPosition || record.YawDegrees != state.YawDegrees)
            {
                if (record != null)
                    Retire(record);
                record = AddRecord(state.WeaponNetworkId, state.Size, state.PoseIndex, mountPosition, state.YawDegrees);
                if (record == null)
                    return;
                created = true;
            }

            WallMountApply apply = WallMountRules.DecideApply(record.Opened, state.Flags, created);
            switch (apply)
            {
                case WallMountApply.Park:
                    Watch(record);
                    break;
                case WallMountApply.ClosedEmpty:
                    record.Taken = true;
                    Unlock(record);
                    break;
                case WallMountApply.OpenLive:
                case WallMountApply.OpenInstant:
                    Open(record, apply == WallMountApply.OpenLive);
                    Watch(record);
                    break;
                case WallMountApply.OpenEmpty:
                    Open(record, live: false);
                    record.Taken = true;
                    break;
                default:
                    if ((state.Flags & WallMountFlags.Empty) != 0 && !record.Taken)
                    {
                        record.Taken = true;
                        Unlock(record);
                    }
                    break;
            }
        }

        /// <summary>True when <paramref name="item"/> is the weapon of a case this peer shows closed, whose weapon it
        /// has found (and so locks) and not seen taken: a way of taking items that never reads <c>grabbable</c> must
        /// leave it alone. A record still looking for its weapon refuses nothing.</summary>
        internal static bool IsClosedMountWeapon(GrabbableObject item) =>
            Records.Count > 0 && item != null && RecordsById.TryGetValue(item.NetworkObjectId, out Record record)
            && record.Resolved && !record.Opened && !record.Taken;

        /// <summary>A <see cref="WallMountCase"/> is being destroyed: its record, if it still owns it, is retired and
        /// its weapon unlocked.</summary>
        internal static void OnMountDestroyed(WallMountCase mount)
        {
            if (!RecordsById.TryGetValue(mount.WeaponId, out Record record) || !ReferenceEquals(record.Mount, mount))
                return;
            record.Mount = null;
            Retire(record);
        }

        /// <summary>Every peer: destroys every local mount, drops every record and the pass, and gives every weapon
        /// still locked its flags back. Idempotent.</summary>
        internal static void ClearRound(string reason)
        {
            int count = Records.Count;
            for (int i = 0; i < count; i++)
            {
                Unlock(Records[i]);
                DestroyMount(Records[i]);
            }
            Records.Clear();
            RecordsById.Clear();
            ClearPass();
            if (count > 0)
                Plugin.Log?.LogInfo(LogPrefix + "cleared " + count + " mounts (" + reason + ")");
        }

        private static Record AddRecord(ulong weaponId, WallMountSize size, byte poseIndex, Vector3 mountPosition, float yawDegrees)
        {
            if (!WallMountAssets.TryGetShape(size, out WallMountShape shape))
                return null;
            WallMountCase mount = WallMountAssets.Create(size, mountPosition, Quaternion.Euler(0f, yawDegrees, 0f));
            if (mount == null)
                return null;

            ItemPose(in shape, poseIndex, mountPosition, yawDegrees, out Vector3 itemPosition, out Quaternion itemRotation);
            var record = new Record
            {
                WeaponId = weaponId,
                Size = size,
                PoseIndex = poseIndex,
                MountPosition = mountPosition,
                YawDegrees = yawDegrees,
                ItemPosition = itemPosition,
                ItemRotation = itemRotation,
                Mount = mount,
            };
            Records.Add(record);
            RecordsById[weaponId] = record;
            mount.Bind(weaponId, WeaponCatalog.ById(WallMountRules.Poses[poseIndex].WeaponId).DisplayName);
            EnsureDriver();
            return record;
        }

        private static void Retire(Record record)
        {
            Unlock(record);
            DestroyMount(record);
            Records.Remove(record);
            RecordsById.Remove(record.WeaponId);
        }

        private static void DestroyMount(Record record)
        {
            WallMountCase mount = record.Mount;
            record.Mount = null;
            if (mount != null)
                Destroy(mount.gameObject);
        }

        /// <summary>Starts looking for the record's weapon object, unless it is found or already looked for.</summary>
        private static void Watch(Record record)
        {
            if (!record.Resolved && record.ResolveUntil <= 0f)
                record.ResolveUntil = Time.unscaledTime + ResolveSeconds;
        }

        private static void Open(Record record, bool live)
        {
            record.Opened = true;
            Unlock(record);
            if (record.Mount != null)
                record.Mount.SetOpen(live);
        }

        private static void Lock(Record record)
        {
            GrabbableObject weapon = record.Weapon;
            weapon.grabbable = false;
            weapon.grabbableToEnemies = false;
            HoarderBugAI.grabbableObjectsInMap.Remove(weapon.gameObject);
            record.Locked = true;
        }

        private static void Unlock(Record record)
        {
            if (!record.Locked)
                return;
            record.Locked = false;
            GrabbableObject weapon = record.Weapon;
            if (weapon == null)
                return;
            weapon.grabbable = true;
            weapon.grabbableToEnemies = true;
            if (!HoarderBugAI.grabbableObjectsInMap.Contains(weapon.gameObject))
                HoarderBugAI.grabbableObjectsInMap.Add(weapon.gameObject);
        }

        private static WallMountState StateOf(Record record, WallMountFlags flags) =>
            new WallMountState(record.WeaponId, flags, record.Size, record.PoseIndex, ToNumerics(record.MountPosition), record.YawDegrees);

        /// <summary>The item root's pose for a mount at <paramref name="mountPosition"/> turned by <paramref name="yawDegrees"/>:
        /// the template's socket carried to the mount, then <see cref="WallMountRules.ItemPose"/>.</summary>
        private static void ItemPose(in WallMountShape shape, int poseIndex, Vector3 mountPosition, float yawDegrees,
            out Vector3 position, out Quaternion rotation)
        {
            Quaternion mountRotation = Quaternion.Euler(0f, yawDegrees, 0f);
            WallMountRules.ItemPose(ToNumerics(mountPosition + mountRotation * shape.SocketPosition),
                ToNumerics(mountRotation * shape.SocketRotation), WallMountRules.Poses[poseIndex], out NVector3 itemPosition,
                out NQuaternion itemRotation);
            position = ToUnity(itemPosition);
            rotation = ToUnity(itemRotation);
        }

        internal static NVector3 ToNumerics(Vector3 value) => new NVector3(value.x, value.y, value.z);

        private static NQuaternion ToNumerics(Quaternion value) => new NQuaternion(value.x, value.y, value.z, value.w);

        private static Vector3 ToUnity(NVector3 value) => new Vector3(value.X, value.Y, value.Z);

        private static Quaternion ToUnity(NQuaternion value) => new Quaternion(value.X, value.Y, value.Z, value.W);

        // -----------------------------------------------------------------------------------------
        // Every peer: the per-frame lock and park
        // -----------------------------------------------------------------------------------------

        private static void EnsureDriver()
        {
            if (_driver != null)
                return;
            var host = new GameObject("BA_WallMountRuntime");
            DontDestroyOnLoad(host);
            host.hideFlags = HideFlags.HideAndDontSave;
            _driver = host.AddComponent<WallMountRuntime>();
        }

        /// <summary>After vanilla's item update and its deferred <c>FallToGround</c>, so a restarted fall is undone
        /// before the frame renders.</summary>
        private void LateUpdate()
        {
            if (Records.Count == 0)
                return;
            try
            {
                Tick();
            }
            catch (Exception e)
            {
                if (Time.unscaledTime >= _nextUpdateFailureLog)
                {
                    _nextUpdateFailureLog = Time.unscaledTime + 2f;
                    Plugin.Log?.LogWarning(LogPrefix + "update failed safely: " + e);
                }
            }
        }

        /// <summary>
        /// Each untaken record: an unresolved weapon is looked up until found or its time runs out. A weapon that is
        /// gone or held (by a player, an enemy, a parent, the server's grab or a pocket) latches <c>Taken</c> and is
        /// unlocked. The host tells every peer of a held one, opening its case first when it is still closed: a take
        /// only the host sees (the server's grab flag) would otherwise leave every client parking it on the wall.
        /// Any other weapon is locked while its case is closed and parked at its pose whenever vanilla moved it or
        /// restarted its fall.
        /// </summary>
        private static void Tick()
        {
            NetworkManager manager = NetworkManager.Singleton;
            bool server = manager != null && manager.IsServer;
            for (int i = 0; i < Records.Count; i++)
            {
                Record record = Records[i];
                if (!record.Opened && record.Mount != null)
                    record.Mount.RefreshHoverTip();
                if (record.Taken)
                    continue;
                if (!record.Resolved && !TryResolve(record, manager))
                    continue;

                GrabbableObject weapon = record.Weapon;
                bool gone = weapon == null || !weapon.IsSpawned;
                if (gone || weapon.isHeld || weapon.isHeldByEnemy || weapon.parentObject != null || weapon.heldByPlayerOnServer
                    || weapon.isPocketed)
                {
                    record.Taken = true;
                    Unlock(record);
                    if (!gone && server)
                    {
                        if (!record.Opened)
                        {
                            Open(record, live: true);
                            Plugin.Log?.LogInfo(LogPrefix + "opened id=" + record.WeaponId + " reason=taken-while-closed");
                        }
                        WallMountNet.PublishState(StateOf(record, WallMountFlags.Opened | WallMountFlags.Empty));
                    }
                    continue;
                }

                if (!record.Opened)
                    Lock(record);
                Transform itemTransform = weapon.transform;
                if (weapon.fallTime < 1f || !weapon.reachedFloorTarget || weapon.targetFloorPosition != record.ParkLocal
                    || itemTransform.position != record.ItemPosition || itemTransform.rotation != record.ItemRotation)
                    Park(record, weapon, itemTransform);
            }
        }

        /// <summary>While the record looks for its weapon: true once this peer's copy is spawned. Past
        /// <see cref="ResolveSeconds"/> it stops looking; the mount stays.</summary>
        private static bool TryResolve(Record record, NetworkManager manager)
        {
            if (record.ResolveUntil <= 0f)
                return false;
            NetworkSpawnManager spawns = manager != null ? manager.SpawnManager : null;
            if (spawns != null && spawns.SpawnedObjects.TryGetValue(record.WeaponId, out NetworkObject networkObject)
                && networkObject != null && networkObject.TryGetComponent(out GrabbableObject weapon))
            {
                record.Weapon = weapon;
                record.Resolved = true;
                record.ResolveUntil = 0f;
                return true;
            }
            if (Time.unscaledTime >= record.ResolveUntil)
            {
                record.ResolveUntil = 0f;
                Plugin.Log?.LogDebug(LogPrefix + "weapon id=" + record.WeaponId + " never spawned on this peer; its case stays.");
            }
            return false;
        }

        /// <summary>Puts the weapon at its pose without reparenting it, with vanilla's fall marked finished there, as
        /// the Portal Gun stand parks its gun: <c>GrabbableObject.Update</c> then keeps writing the same position and
        /// never touches the rotation.</summary>
        private static void Park(Record record, GrabbableObject weapon, Transform itemTransform)
        {
            Transform parent = itemTransform.parent;
            Vector3 local = parent != null ? parent.InverseTransformPoint(record.ItemPosition) : record.ItemPosition;
            weapon.fallTime = 1f;
            weapon.hasHitGround = true;
            weapon.reachedFloorTarget = true;
            weapon.startFallingPosition = local;
            weapon.targetFloorPosition = local;
            itemTransform.SetPositionAndRotation(record.ItemPosition, record.ItemRotation);
            record.ParkLocal = local;
        }
    }
}
