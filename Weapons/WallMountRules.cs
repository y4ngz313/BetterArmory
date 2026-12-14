using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>The two case sizes; a weapon longer than <see cref="WallMountRules.LongThreshold"/> goes in Long.</summary>
    internal enum WallMountSize
    {
        Short,
        Long,
    }

    /// <summary>The bits of a wall mount's state message.</summary>
    [Flags]
    internal enum WallMountFlags : byte
    {
        None = 0,
        /// <summary>The case is open; it never closes again.</summary>
        Opened = 1,
        /// <summary>The answer to a snapshot request: an open case is shown open at once.</summary>
        Snapshot = 2,
        /// <summary>The weapon was taken or is gone: nothing is parked in the case.</summary>
        Empty = 4,
        /// <summary>The case is gone: a peer retires its record and builds none.</summary>
        Removed = 8,
    }

    /// <summary>The host's answer to one request to open a case.</summary>
    internal enum WallMountOpenVerdict
    {
        Open,
        UnknownMount,
        AlreadyOpen,
        RequesterDead,
        TooFar,
    }

    /// <summary>What a peer does with a received state.</summary>
    internal enum WallMountApply
    {
        /// <summary>Nothing: the case is already open.</summary>
        None,
        /// <summary>Closed: park the weapon at its pose and keep it locked.</summary>
        Park,
        /// <summary>Open with the door animation and unlock the weapon.</summary>
        OpenLive,
        /// <summary>Open with the door already down and unlock the weapon.</summary>
        OpenInstant,
        /// <summary>Open with the door already down; there is no weapon to park or unlock.</summary>
        OpenEmpty,
        /// <summary>Closed with no weapon to park.</summary>
        ClosedEmpty,
    }

    /// <summary>
    /// One weapon's display on the ledge, in the socket's frame (+X along the wall, +Y up, +Z out of the wall): the
    /// weapon's long axis lies along -X with its muzzle, head or blade tip at the -X end (to the right of a player
    /// facing the case), its up axis along +Y and its right side toward +Z. The Extinguisher stands upright with its
    /// front toward +Z and its hose toward -X.
    /// </summary>
    internal readonly struct WallMountPoseRow
    {
        /// <summary>The catalog id of the weapon.</summary>
        internal readonly string WeaponId;
        /// <summary>The item root's rotation relative to the socket.</summary>
        internal readonly Quaternion Turn;
        /// <summary>The weapon's box in the socket's frame: length along X, height along Y, thickness along Z, in metres.</summary>
        internal readonly Vector3 Box;
        /// <summary>The item root's origin minus the box centre, in the socket's frame, in metres.</summary>
        internal readonly Vector3 OriginOffset;

        internal WallMountPoseRow(string weaponId, Quaternion turn, Vector3 box, Vector3 originOffset)
        {
            WeaponId = weaponId;
            Turn = turn;
            Box = box;
            OriginOffset = originOffset;
        }
    }

    /// <summary>A wall spot that passed every probe.</summary>
    internal readonly struct WallMountSpot
    {
        /// <summary>The spot on the wall, in world space.</summary>
        internal readonly Vector3 Position;
        /// <summary>The wall's normal, pointing into the room.</summary>
        internal readonly Vector3 Normal;
        /// <summary>The probe order: the last tie-break among equal spots.</summary>
        internal readonly int Order;

        internal WallMountSpot(Vector3 position, Vector3 normal, int order)
        {
            Position = position;
            Normal = normal;
            Order = order;
        }
    }

    /// <summary>The content of one state message.</summary>
    internal readonly struct WallMountState
    {
        /// <summary>The weapon's NetworkObjectId, which keys the mount's record on every peer.</summary>
        internal readonly ulong WeaponNetworkId;
        internal readonly WallMountFlags Flags;
        internal readonly WallMountSize Size;
        /// <summary>The weapon's row in <see cref="WallMountRules.Poses"/>.</summary>
        internal readonly byte PoseIndex;
        /// <summary>The mount root (the centre of the case's back face on the wall), in world space.</summary>
        internal readonly Vector3 Position;
        /// <summary>The mount root's world yaw in degrees; its +Z points out of the wall.</summary>
        internal readonly float YawDegrees;

        internal WallMountState(ulong weaponNetworkId, WallMountFlags flags, WallMountSize size, byte poseIndex,
            Vector3 position, float yawDegrees)
        {
            WeaponNetworkId = weaponNetworkId;
            Flags = flags;
            Size = size;
            PoseIndex = poseIndex;
            Position = position;
            YawDegrees = yawDegrees;
        }
    }

    /// <summary>The words a refused placement logs.</summary>
    internal static class WallMountReason
    {
        internal const string SpawnWithParent = "spawn-with-parent";
        internal const string NoPose = "no-pose";
        internal const string NoBundle = "no-bundle";
        internal const string NoDungeon = "no-dungeon";
        internal const string NoDeadEnd = "no-dead-end";
        internal const string TooClose = "too-close";
        internal const string Unreachable = "unreachable";
        internal const string NoWallSpot = "no-wall-spot";
        internal const string RoomsUsedUp = "rooms-used-up";
        internal const string MountFailed = "mount-failed";
        internal const string Error = "error";
    }

    /// <summary>
    /// Unity-free rules for the wall mounts that hold weapons found in the facility: case sizes and each weapon's
    /// pose on the ledge, the wall-spot rules, the open and apply decisions, and the state message's encoding.
    /// Vectors and rotations are <c>System.Numerics</c> with Unity's axes and Unity's quaternion order.
    /// </summary>
    internal static class WallMountRules
    {
        /// <summary>A weapon whose box is longer than this, in metres, goes in a Long case.</summary>
        internal const float LongThreshold = 0.72f;
        /// <summary>Height of the case's centre above the floor, in metres.</summary>
        internal const float CaseCentreHeight = 1.70f;
        /// <summary>Seconds the open interaction is held.</summary>
        internal const float HoldSeconds = 2f;
        /// <summary>Seconds the door takes to swing down.</summary>
        internal const float DoorOpenSeconds = 0.5f;
        /// <summary>The door's swing about its hinge (the Door pivot's local +X), in degrees.</summary>
        internal const float DoorOpenDegrees = 180f;
        /// <summary>Gap between the back plate's front face and the back of the weapon's box, in metres.</summary>
        internal const float BackGap = 0.015f;
        /// <summary>Largest distance from which a player may open a case, in metres.</summary>
        internal const float OpenReach = 6f;
        /// <summary>Clearance added to half a doorway's width and half the case's width, in metres.</summary>
        internal const float DoorwayMargin = 0.75f;
        /// <summary>Smallest horizontal distance from a spot to a vent, in metres.</summary>
        internal const float VentClearance = 1.5f;
        /// <summary>Samples in a flat-patch test: a 3 x 3 grid.</summary>
        internal const int PatchSamples = 9;
        /// <summary>Largest distance of a patch sample from the patch's mean plane, in metres.</summary>
        internal const float PatchDepthTolerance = 0.03f;
        /// <summary>Largest angle between a patch sample's normal and the patch's mean normal, in degrees.</summary>
        internal const float PatchNormalDegrees = 8f;

        /// <summary>Weapon NetworkObjectId, flags, size, pose index, mount position and mount yaw.</summary>
        internal const int StatePayloadBytes = sizeof(ulong) + 3 * sizeof(byte) + 4 * sizeof(float);
        /// <summary>The weapon NetworkObjectId of the case to open.</summary>
        internal const int OpenPayloadBytes = sizeof(ulong);
        /// <summary>One byte with no meaning.</summary>
        internal const int SnapshotPayloadBytes = 1;
        /// <summary>Every bit a state may carry; any other bit is malformed.</summary>
        internal const WallMountFlags KnownFlags = WallMountFlags.Opened | WallMountFlags.Snapshot | WallMountFlags.Empty
            | WallMountFlags.Removed;

        private const float DegreesToRadians = (float)(Math.PI / 180.0);
        private static readonly float PatchNormalMinDot = (float)Math.Cos(PatchNormalDegrees * Math.PI / 180.0);

        /// <summary>An item root whose long axis is +Z and up axis +Y, turned to lie along -X.</summary>
        private static readonly Quaternion SideOn = UnityEuler(0f, -90f, 0f);

        /// <summary>
        /// One row per Better Armory weapon, measured from the shipped world models at their in-game size. The
        /// Heavy Shotgun and Revolver item roots hold their models rolled; their turns undo the visual root's rotation
        /// first. The Bolt-Action Rifle's box includes its stripper clip. Rows are only ever appended: a row's index is
        /// the weapon's id in the state message.
        /// </summary>
        internal static readonly IReadOnlyList<WallMountPoseRow> Poses = Array.AsReadOnly(new[]
        {
            new WallMountPoseRow(WeaponCatalog.HeavyShotgunId,
                SideOn * Quaternion.Inverse(UnityEuler(12.888f, 179.373f, 302.417f)),
                new Vector3(1.1679f, 0.2984f, 0.0834f), new Vector3(0.6457f, -0.0732f, 0.0425f)),
            new WallMountPoseRow(WeaponCatalog.RevolverId,
                SideOn * Quaternion.Inverse(UnityEuler(8.747f, 185.104f, 303.844f)),
                new Vector3(0.5496f, 0.3030f, 0.0724f), new Vector3(0.3186f, -0.0510f, 0.0463f)),
            new WallMountPoseRow(WeaponCatalog.MX16A4Id, SideOn,
                new Vector3(1.0230f, 0.2562f, 0.0632f), new Vector3(0.0848f, 0.0716f, -0.0008f)),
            new WallMountPoseRow(WeaponCatalog.Kar98KId, SideOn,
                new Vector3(1.1263f, 0.3487f, 0.0613f), new Vector3(0.1495f, -0.0010f, -0.0078f)),
            new WallMountPoseRow(WeaponCatalog.X18Id, SideOn,
                new Vector3(0.2042f, 0.1434f, 0.0359f), new Vector3(0.0134f, 0.0568f, 0.0000f)),
            new WallMountPoseRow(WeaponCatalog.Rpg7Id, SideOn,
                new Vector3(1.6443f, 0.3332f, 0.1644f), new Vector3(0.0337f, 0.0486f, -0.0001f)),
            new WallMountPoseRow(WeaponCatalog.ChainsawId, SideOn,
                new Vector3(0.8422f, 0.3499f, 0.2433f), new Vector3(0.3344f, -0.1102f, 0.0236f)),
            new WallMountPoseRow(WeaponCatalog.FireAxeId, SideOn,
                new Vector3(0.8912f, 0.2858f, 0.0239f), new Vector3(0.4456f, -0.0125f, 0.0000f)),
            new WallMountPoseRow(WeaponCatalog.ExtinguisherId, Quaternion.Identity,
                new Vector3(0.3754f, 0.5378f, 0.2324f), new Vector3(0.1122f, -0.2689f, 0.0078f)),
            new WallMountPoseRow(WeaponCatalog.CrowbarId, SideOn,
                new Vector3(0.6900f, 0.1568f, 0.0457f), new Vector3(0.3450f, -0.0429f, 0.0000f)),
            new WallMountPoseRow(WeaponCatalog.MacheteId, SideOn,
                new Vector3(0.5792f, 0.0642f, 0.0165f), new Vector3(0.2896f, -0.0147f, 0.0000f)),
            new WallMountPoseRow(WeaponCatalog.FlameThrowerId, SideOn,
                new Vector3(1.3739f, 0.3178f, 0.2318f), new Vector3(0.2784f, -0.0572f, -0.0507f)),
            new WallMountPoseRow(WeaponCatalog.GrenadeLauncherId, SideOn,
                new Vector3(0.6234f, 0.2703f, 0.1767f), new Vector3(0.2737f, -0.0841f, 0.0000f)),
            new WallMountPoseRow(WeaponCatalog.NetGunId, SideOn,
                new Vector3(0.6360f, 0.2967f, 0.2298f), new Vector3(0.2330f, -0.0524f, 0.0191f)),
        });

        /// <summary>Unity's <c>Quaternion.Euler</c>: Z, then X, then Y, in degrees.</summary>
        private static Quaternion UnityEuler(float x, float y, float z) =>
            Quaternion.CreateFromYawPitchRoll(y * DegreesToRadians, x * DegreesToRadians, z * DegreesToRadians);

        /// <summary>The index of <paramref name="weaponId"/>'s row in <see cref="Poses"/>, or -1.</summary>
        internal static int PoseIndexOf(string weaponId)
        {
            for (int i = 0; i < Poses.Count; i++)
            {
                if (string.Equals(Poses[i].WeaponId, weaponId, StringComparison.Ordinal))
                    return i;
            }
            return -1;
        }

        /// <summary>Long when the box is longer than <see cref="LongThreshold"/>, else Short.</summary>
        internal static WallMountSize SizeFor(in WallMountPoseRow row) =>
            row.Box.X > LongThreshold ? WallMountSize.Long : WallMountSize.Short;

        /// <summary>
        /// The item root's world position and rotation for a socket at the centre of the ledge top on the back plate's
        /// front face (+Z out of the wall, +Y up): the box is centred along X on the socket, its bottom is on the
        /// ledge plane and its back is <see cref="BackGap"/> in front of the back plate.
        /// </summary>
        internal static void ItemPose(Vector3 socketPosition, Quaternion socketRotation, in WallMountPoseRow row,
            out Vector3 position, out Quaternion rotation)
        {
            var boxCentre = new Vector3(0f, row.Box.Y * 0.5f, BackGap + row.Box.Z * 0.5f);
            position = socketPosition + Vector3.Transform(boxCentre + row.OriginOffset, socketRotation);
            rotation = socketRotation * row.Turn;
        }

        /// <summary>A wall-fan hit is drawn wall when the hit object carries a renderer that is on, or one the
        /// dungeon's room culler has on its list for the probed tile: the culler lists only renderers that were on when
        /// it took the dungeon, and switches them off away from the local player before the scrap pass. A renderer that
        /// is off and unlisted is off by design, a collision-only box; no renderer is a collision-only object.</summary>
        internal static bool WallRendered(bool hasRenderer, bool enabled, bool onCullerList) =>
            hasRenderer && (enabled || onCullerList);

        /// <summary>A spot clears a doorway, used or not, when its horizontal distance to the doorway is at least half
        /// the doorway's width plus half the case's width plus <see cref="DoorwayMargin"/>.</summary>
        internal static bool DoorwayClear(Vector3 spot, Vector3 doorway, float doorwayWidth, float caseWidth)
        {
            float limit = doorwayWidth * 0.5f + caseWidth * 0.5f + DoorwayMargin;
            return HorizontalDistanceSquared(spot, doorway) >= limit * limit;
        }

        /// <summary>A spot clears a vent when its horizontal distance to it is at least <see cref="VentClearance"/>,
        /// so a vent below or above the case counts.</summary>
        internal static bool VentClear(Vector3 spot, Vector3 vent) =>
            HorizontalDistanceSquared(spot, vent) >= VentClearance * VentClearance;

        /// <summary>
        /// The flat-patch test over the <see cref="PatchSamples"/> hit points and normals of the rays fired at the wall
        /// over the case's footprint: every normal within <see cref="PatchNormalDegrees"/> of the mean normal and every
        /// point within <see cref="PatchDepthTolerance"/> of the plane through the mean point with that normal. Any
        /// other sample count, a zero normal or a non-finite value fails.
        /// </summary>
        internal static bool FlatPatch(ReadOnlySpan<Vector3> points, ReadOnlySpan<Vector3> normals)
        {
            if (points.Length != PatchSamples || normals.Length != PatchSamples)
                return false;

            Vector3 centroid = Vector3.Zero;
            Vector3 normalSum = Vector3.Zero;
            for (int i = 0; i < PatchSamples; i++)
            {
                float length = normals[i].Length();
                if (!(length > 0f) || float.IsInfinity(length))
                    return false;
                centroid += points[i];
                normalSum += normals[i] / length;
            }

            float sumLength = normalSum.Length();
            if (!(sumLength > 0f))
                return false;
            Vector3 mean = normalSum / sumLength;
            centroid /= PatchSamples;
            for (int i = 0; i < PatchSamples; i++)
            {
                if (!(Vector3.Dot(normals[i], mean) / normals[i].Length() >= PatchNormalMinDot))
                    return false;
                if (!(Math.Abs(Vector3.Dot(points[i] - centroid, mean)) <= PatchDepthTolerance))
                    return false;
            }
            return true;
        }

        /// <summary>Negative when <paramref name="a"/> is the better spot: the one whose normal faces the room's
        /// doorway most, then the one farther from it, then the lower <see cref="WallMountSpot.Order"/>.</summary>
        internal static int CompareSpots(in WallMountSpot a, in WallMountSpot b, Vector3 doorway)
        {
            int comparison = Facing(in b, doorway).CompareTo(Facing(in a, doorway));
            if (comparison != 0) return comparison;
            comparison = HorizontalDistanceSquared(b.Position, doorway).CompareTo(HorizontalDistanceSquared(a.Position, doorway));
            return comparison != 0 ? comparison : a.Order.CompareTo(b.Order);
        }

        /// <summary>The index of the best spot (<see cref="CompareSpots"/>), or -1 when there is none.</summary>
        internal static int BestSpot(IReadOnlyList<WallMountSpot> spots, Vector3 doorway)
        {
            if (spots == null) throw new ArgumentNullException(nameof(spots));
            int best = -1;
            for (int i = 0; i < spots.Count; i++)
            {
                if (best < 0 || CompareSpots(spots[i], spots[best], doorway) < 0)
                    best = i;
            }
            return best;
        }

        /// <summary>Cosine between the spot's horizontal normal and the horizontal direction to the doorway; -1 when
        /// either is zero.</summary>
        private static float Facing(in WallMountSpot spot, Vector3 doorway)
        {
            float dx = doorway.X - spot.Position.X;
            float dz = doorway.Z - spot.Position.Z;
            float lengths = (float)Math.Sqrt((dx * dx + dz * dz) * (spot.Normal.X * spot.Normal.X + spot.Normal.Z * spot.Normal.Z));
            return lengths > 0f ? (spot.Normal.X * dx + spot.Normal.Z * dz) / lengths : -1f;
        }

        private static float HorizontalDistanceSquared(Vector3 a, Vector3 b)
        {
            float dx = a.X - b.X;
            float dz = a.Z - b.Z;
            return dx * dx + dz * dz;
        }

        /// <summary>The host opens a case only when its mount is known, it is closed, and the requester is alive and
        /// within <see cref="OpenReach"/>; a request for an open case does nothing.</summary>
        internal static WallMountOpenVerdict DecideOpen(bool known, bool opened, bool requesterAlive, float distance)
        {
            if (!known) return WallMountOpenVerdict.UnknownMount;
            if (opened) return WallMountOpenVerdict.AlreadyOpen;
            if (!requesterAlive) return WallMountOpenVerdict.RequesterDead;
            return distance <= OpenReach ? WallMountOpenVerdict.Open : WallMountOpenVerdict.TooFar;
        }

        /// <summary>
        /// How a peer applies a state to its record: an open case never closes or replays; a closed state parks the
        /// weapon unless it is gone; an open state opens live, or at once when it is a snapshot or was
        /// <paramref name="deferred"/> while the peer waited for the weapon.
        /// </summary>
        internal static WallMountApply DecideApply(bool alreadyOpened, WallMountFlags incoming, bool deferred)
        {
            if (alreadyOpened) return WallMountApply.None;
            bool empty = (incoming & WallMountFlags.Empty) != 0;
            if ((incoming & WallMountFlags.Opened) == 0) return empty ? WallMountApply.ClosedEmpty : WallMountApply.Park;
            if (empty) return WallMountApply.OpenEmpty;
            return deferred || (incoming & WallMountFlags.Snapshot) != 0 ? WallMountApply.OpenInstant : WallMountApply.OpenLive;
        }

        /// <summary>Writes <paramref name="state"/> little-endian into the first <see cref="StatePayloadBytes"/> bytes of
        /// <paramref name="destination"/>.</summary>
        internal static void EncodeState(in WallMountState state, Span<byte> destination)
        {
            if (destination.Length < StatePayloadBytes)
                throw new ArgumentException("A state needs " + StatePayloadBytes + " bytes.", nameof(destination));
            BinaryPrimitives.WriteUInt64LittleEndian(destination, state.WeaponNetworkId);
            destination[8] = (byte)state.Flags;
            destination[9] = (byte)state.Size;
            destination[10] = state.PoseIndex;
            WriteSingle(destination.Slice(11), state.Position.X);
            WriteSingle(destination.Slice(15), state.Position.Y);
            WriteSingle(destination.Slice(19), state.Position.Z);
            WriteSingle(destination.Slice(23), state.YawDegrees);
        }

        /// <summary>Reads a state written by <see cref="EncodeState"/>. False for a short payload, a zero weapon id,
        /// an unknown flag bit, an unknown size or pose index, or a non-finite position or yaw.</summary>
        internal static bool TryDecodeState(ReadOnlySpan<byte> source, out WallMountState state)
        {
            state = default;
            if (source.Length < StatePayloadBytes)
                return false;

            ulong weaponNetworkId = BinaryPrimitives.ReadUInt64LittleEndian(source);
            var flags = (WallMountFlags)source[8];
            byte size = source[9];
            byte poseIndex = source[10];
            var position = new Vector3(ReadSingle(source.Slice(11)), ReadSingle(source.Slice(15)), ReadSingle(source.Slice(19)));
            float yaw = ReadSingle(source.Slice(23));
            if (weaponNetworkId == 0 || (flags & ~KnownFlags) != 0 || size > (byte)WallMountSize.Long || poseIndex >= Poses.Count
                || !float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z) || !float.IsFinite(yaw))
                return false;

            state = new WallMountState(weaponNetworkId, flags, (WallMountSize)size, poseIndex, position, yaw);
            return true;
        }

        private static void WriteSingle(Span<byte> destination, float value) =>
            BinaryPrimitives.WriteInt32LittleEndian(destination, BitConverter.SingleToInt32Bits(value));

        private static float ReadSingle(ReadOnlySpan<byte> source) =>
            BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(source));
    }

    /// <summary>
    /// One scrap pass's rooms for wall mounts, over <see cref="FacilityRoomRules"/>: dead-end tiles only, never the
    /// start or entrance tile, ranked once; each weapon takes the best-ranked room that is neither taken this pass nor
    /// reserved by another feature, passes the entrance gate and has a wall spot. Entrance walks and wall spots are
    /// asked lazily through the caller's delegates, each at most once per tile (and anchor) per pass.
    /// </summary>
    internal sealed class WallMountRoomPass
    {
        private readonly List<RoomCandidateScore> _ranked = new List<RoomCandidateScore>();
        private readonly List<RoomCandidateScore> _open = new List<RoomCandidateScore>();
        private readonly HashSet<int> _taken = new HashSet<int>();
        private readonly HashSet<int> _reserved = new HashSet<int>();
        private readonly HashSet<int> _noWallSpot = new HashSet<int>();
        private readonly Dictionary<int, float> _entranceWalks = new Dictionary<int, float>();
        private readonly Dictionary<int, float> _elevatorWalks = new Dictionary<int, float>();
        private readonly Func<RoomCandidateScore, float> _entranceWalk;
        private readonly Func<RoomCandidateScore, float> _elevatorWalk;
        private Func<RoomCandidateScore, float> _entranceMeasure;
        private Func<RoomCandidateScore, float> _elevatorMeasure;
        private bool _sorted;

        internal WallMountRoomPass()
        {
            _entranceWalk = score => Walk(_entranceWalks, _entranceMeasure, score);
            _elevatorWalk = score => Walk(_elevatorWalks, _elevatorMeasure, score);
        }

        /// <summary>The dead-end rooms added this pass.</summary>
        internal int Candidates => _ranked.Count;

        /// <summary>Forgets every room, reservation, taken room and remembered walk and wall-spot answer.</summary>
        internal void Clear()
        {
            _ranked.Clear();
            _open.Clear();
            _taken.Clear();
            _reserved.Clear();
            _noWallSpot.Clear();
            _entranceWalks.Clear();
            _elevatorWalks.Clear();
            _entranceMeasure = null;
            _elevatorMeasure = null;
            _sorted = false;
        }

        /// <summary>
        /// Adds the dungeon tile at <paramref name="order"/> (its <c>AllTiles</c> index) when it is a dead end
        /// (<see cref="FacilityRoomRules.Classify"/>) and neither the start tile nor the entrance tile
        /// (<see cref="FacilityRoomRules.EntryVerdict"/>); true when added.
        /// </summary>
        internal bool AddTile(int order, int usedDoorways, string tileName, float sizeX, float sizeZ, bool isOnMainPath,
            int pathDepth, bool containsEntrance, int levelSeed)
        {
            if (FacilityRoomRules.EntryVerdict(isOnMainPath, pathDepth, containsEntrance) != RoomTileVerdict.Candidate)
                return false;
            RoomTileClass tileClass = FacilityRoomRules.Classify(usedDoorways, tileName, sizeX, sizeZ);
            if (!tileClass.DeadEnd)
                return false;
            _ranked.Add(new RoomCandidateScore(0f, pathDepth, FacilityRoomRules.StableHash(tileName, levelSeed), order,
                tileClass.Preferred));
            _sorted = false;
            return true;
        }

        /// <summary>Keeps the tile at <paramref name="order"/> for another feature this pass.</summary>
        internal void Reserve(int order) => _reserved.Add(order);

        /// <summary>
        /// Picks the next weapon's room and marks it taken; null when <paramref name="room"/> was chosen, else the
        /// reason: <see cref="WallMountReason.NoDeadEnd"/> without candidates, <see cref="WallMountReason.RoomsUsedUp"/>
        /// when every candidate is taken or reserved, <see cref="WallMountReason.TooClose"/> or
        /// <see cref="WallMountReason.Unreachable"/> when the entrance gate
        /// (<see cref="FacilityRoomRules.ChooseAnchored"/> at <see cref="FacilityRoomRules.DefaultMinimumEntranceDistance"/>)
        /// rejects every room left, and <see cref="WallMountReason.NoWallSpot"/> when every room it lets through has no
        /// wall spot. A room without a wall spot is passed over and the gate walks the rooms left again.
        /// </summary>
        internal string Next(bool entranceGate, bool elevatorGate, Func<RoomCandidateScore, float> entranceDistance,
            Func<RoomCandidateScore, float> elevatorDistance, Func<RoomCandidateScore, bool> hasWallSpot,
            out RoomCandidateScore room, out RoomAnchor anchor, out float distance)
        {
            if (hasWallSpot == null) throw new ArgumentNullException(nameof(hasWallSpot));
            room = default;
            anchor = RoomAnchor.None;
            distance = float.NaN;
            if (_ranked.Count == 0)
                return WallMountReason.NoDeadEnd;
            if (!_sorted)
            {
                FacilityRoomRules.Rank(_ranked);
                _sorted = true;
            }

            _open.Clear();
            bool free = false;
            for (int i = 0; i < _ranked.Count; i++)
            {
                RoomCandidateScore candidate = _ranked[i];
                if (_taken.Contains(candidate.Order) || _reserved.Contains(candidate.Order))
                    continue;
                free = true;
                if (!_noWallSpot.Contains(candidate.Order))
                    _open.Add(candidate);
            }
            if (!free)
                return WallMountReason.RoomsUsedUp;

            _entranceMeasure = entranceDistance;
            _elevatorMeasure = elevatorDistance;
            while (_open.Count > 0)
            {
                var counts = default(RoomGateCounts);
                int chosen = FacilityRoomRules.ChooseAnchored(_open, entranceGate, elevatorGate,
                    FacilityRoomRules.DefaultMinimumEntranceDistance, entranceDistance != null ? _entranceWalk : null,
                    elevatorDistance != null ? _elevatorWalk : null, ref counts, out distance, out anchor);
                if (chosen < 0)
                    return counts.TooClose > 0 ? WallMountReason.TooClose : WallMountReason.Unreachable;

                RoomCandidateScore candidate = _open[chosen];
                if (hasWallSpot(candidate))
                {
                    _taken.Add(candidate.Order);
                    room = candidate;
                    return null;
                }
                _noWallSpot.Add(candidate.Order);
                _open.RemoveAt(chosen);
            }
            distance = float.NaN;
            return WallMountReason.NoWallSpot;
        }

        private static float Walk(Dictionary<int, float> walks, Func<RoomCandidateScore, float> measure, RoomCandidateScore score)
        {
            if (!walks.TryGetValue(score.Order, out float walk))
            {
                walk = measure(score);
                walks[score.Order] = walk;
            }
            return walk;
        }
    }
}
