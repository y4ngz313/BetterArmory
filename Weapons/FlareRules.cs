using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Y4NGZUpgrades.Weapons
{
    internal struct FlareRecord
    {
        public uint Id;
        public ulong ThrowerNetworkObjectId;
        public uint ThrowId;
        public float X, Y, Z;
        public float RotX, RotY, RotZ;
    }

    /// <summary>
    /// Pure rules, wire codecs and registry for the Road Flare throwable.
    /// Flares roll/bounce to rest and burn forever for the duration of the round (clearing on ship
    /// leave / round end / disconnect). Zero Unity or Netcode dependencies.
    /// </summary>
    internal static class FlareRules
    {
        internal const string SettleMessage = "Y4NGZ_Flare_Settle_v1";
        internal const string SnapshotRequestMessage = "Y4NGZ_Flare_SnapshotRequest_v1";
        internal const string SnapshotMessage = "Y4NGZ_Flare_Snapshot_v1";

        internal const int DefaultRoundsPerPickup = 1;
        internal const int DefaultShopPrice = 35;
        internal const int DefaultMaxReserve = 6;
        internal const int DefaultScrapRarity = 16;

        /// <summary>Maximum simultaneous permanent flares per round; oldest evicts cleanly past cap.</summary>
        internal const int MaxActiveFlares = 24;

        /// <summary>Maximum closest flares with active HDRP point lights simultaneously (FPS guard).</summary>
        internal const int LightBudgetMaxLit = 10;

        /// <summary>Flight settle criteria: rolls until speed stays below threshold or max flight expires.</summary>
        internal const float SettleSpeedThreshold = 0.28f;
        internal const float SettleHoldSeconds = 0.45f;
        internal const float MaxFlightSeconds = 6.0f;

        /// <summary>The burn loop is atmosphere: quiet, full volume within 1 m and silent past 11 m
        /// (linear rolloff), so a few flares beside the player do not drown the level.</summary>
        internal const float BurnLoopVolume = 0.25f;
        internal const float BurnLoopMinDistance = 1f;
        internal const float BurnLoopMaxDistance = 11f;

        /// <summary>The striker and throw whoosh on the thrower's item audio: about a third of a
        /// grenade's hand sounds (0.85), as quiet relative to them as the burn loop.</summary>
        internal const float HandSoundVolume = 0.3f;

        /// <summary>uint id (4) + ulong thrower (8) + uint throwId (4) + 6 floats pos/rot (24) = 40 bytes.</summary>
        internal const int RecordPayloadBytes = 40;

        internal static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        internal static bool ShouldSettle(float speed, float slowDuration, float ageSeconds)
        {
            if (!IsFinite(ageSeconds) || ageSeconds >= MaxFlightSeconds)
                return true;
            if (IsFinite(speed) && speed <= SettleSpeedThreshold && IsFinite(slowDuration) && slowDuration >= SettleHoldSeconds)
                return true;
            return false;
        }

        internal static bool EncodeRecord(byte[] dst, int offset, in FlareRecord r)
        {
            if (dst == null || offset < 0 || dst.Length - offset < RecordPayloadBytes || r.Id == 0u)
                return false;
            if (!IsFinite(r.X) || !IsFinite(r.Y) || !IsFinite(r.Z)
                || !IsFinite(r.RotX) || !IsFinite(r.RotY) || !IsFinite(r.RotZ))
                return false;

            Span<byte> b = new Span<byte>(dst, offset, RecordPayloadBytes);
            BinaryPrimitives.WriteUInt32LittleEndian(b, r.Id);
            BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(4), r.ThrowerNetworkObjectId);
            BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(12), r.ThrowId);
            WriteSingle(b.Slice(16), r.X);
            WriteSingle(b.Slice(20), r.Y);
            WriteSingle(b.Slice(24), r.Z);
            WriteSingle(b.Slice(28), r.RotX);
            WriteSingle(b.Slice(32), r.RotY);
            WriteSingle(b.Slice(36), r.RotZ);
            return true;
        }

        internal static bool TryDecodeRecord(byte[] src, int offset, int available, out FlareRecord r)
        {
            r = default;
            if (src == null || offset < 0 || available < RecordPayloadBytes || src.Length - offset < RecordPayloadBytes)
                return false;

            ReadOnlySpan<byte> b = new ReadOnlySpan<byte>(src, offset, RecordPayloadBytes);
            uint id = BinaryPrimitives.ReadUInt32LittleEndian(b);
            ulong thrower = BinaryPrimitives.ReadUInt64LittleEndian(b.Slice(4));
            uint throwId = BinaryPrimitives.ReadUInt32LittleEndian(b.Slice(12));
            float x = ReadSingle(b.Slice(16));
            float y = ReadSingle(b.Slice(20));
            float z = ReadSingle(b.Slice(24));
            float rx = ReadSingle(b.Slice(28));
            float ry = ReadSingle(b.Slice(32));
            float rz = ReadSingle(b.Slice(36));
            if (id == 0u || !IsFinite(x) || !IsFinite(y) || !IsFinite(z)
                || !IsFinite(rx) || !IsFinite(ry) || !IsFinite(rz))
                return false;

            r = new FlareRecord
            {
                Id = id,
                ThrowerNetworkObjectId = thrower,
                ThrowId = throwId,
                X = x,
                Y = y,
                Z = z,
                RotX = rx,
                RotY = ry,
                RotZ = rz,
            };
            return true;
        }

        private static void WriteSingle(Span<byte> dst, float v) =>
            BinaryPrimitives.WriteInt32LittleEndian(dst, BitConverter.SingleToInt32Bits(v));

        private static float ReadSingle(ReadOnlySpan<byte> src) =>
            BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(src));
    }

    /// <summary>Peer flare ledger with oldest-eviction cap and late-join snapshot export (pure BCL).</summary>
    internal sealed class FlareRegistry
    {
        private readonly List<FlareRecord> _active = new List<FlareRecord>();
        private uint _nextId = 1u;

        internal int Count => _active.Count;
        internal IReadOnlyList<FlareRecord> Active => _active;

        internal FlareRecord AddHost(
            ulong throwerId, uint throwId, float x, float y, float z, float rx, float ry, float rz, out uint evictedId)
        {
            evictedId = 0u;
            if (_active.Count >= FlareRules.MaxActiveFlares)
            {
                evictedId = _active[0].Id;
                _active.RemoveAt(0);
            }

            uint id = _nextId++;
            if (_nextId == 0u)
                _nextId = 1u;

            var rec = new FlareRecord
            {
                Id = id,
                ThrowerNetworkObjectId = throwerId,
                ThrowId = throwId,
                X = x,
                Y = y,
                Z = z,
                RotX = rx,
                RotY = ry,
                RotZ = rz,
            };
            _active.Add(rec);
            return rec;
        }

        internal bool AddRemote(in FlareRecord rec, out uint evictedId)
        {
            evictedId = 0u;
            if (rec.Id == 0u || Contains(rec.Id))
                return false;
            if (_active.Count >= FlareRules.MaxActiveFlares)
            {
                evictedId = _active[0].Id;
                _active.RemoveAt(0);
            }
            _active.Add(rec);
            return true;
        }

        internal void CopySnapshotTo(List<FlareRecord> destination)
        {
            destination.Clear();
            for (int i = 0; i < _active.Count; i++)
                destination.Add(_active[i]);
        }

        internal void Clear() => _active.Clear();

        private bool Contains(uint id)
        {
            for (int i = 0; i < _active.Count; i++)
                if (_active[i].Id == id)
                    return true;
            return false;
        }
    }
}
