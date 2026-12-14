using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Y4NGZUpgrades.Weapons
{
    internal struct CryoPatchRecord
    {
        public uint Id;
        public ulong ThrowerNetworkObjectId;
        public uint ThrowId;
        public float X, Y, Z;
        public float NormalX, NormalY, NormalZ;
        public int Seed;
        public float StartTime;
        public float Duration;
    }

    internal struct CryoShatterRecord
    {
        public ulong EnemyNetworkObjectId;
        public uint Seed;
        public float CenterX, CenterY, CenterZ;
        public float ExtentsX, ExtentsY, ExtentsZ;
    }

    /// <summary>
    /// Pure rules, wire codecs and patch ledger for the Cryo Grenade throwable.
    /// Zero Unity or Netcode dependencies so <c>verification/CryoGrenadeRulesChecks</c> verifies every rule offline.
    /// </summary>
    internal static class CryoGrenadeRules
    {
        internal const string DetonateMessage = "Y4NGZ_Cryo_Detonate_v1";
        internal const string SnapshotRequestMessage = "Y4NGZ_Cryo_SnapshotRequest_v1";
        internal const string SnapshotMessage = "Y4NGZ_Cryo_Snapshot_v1";
        internal const string PatchMeltMessage = "Y4NGZ_Cryo_PatchMelt_v1";
        internal const string ShatterMessage = "Y4NGZ_Cryo_Shatter_v1";

        internal const float BlastRadius = 4.2f;
        internal const float IcePatchRadius = 3.8f;
        internal const float IcePatchDurationSeconds = 12.0f;
        internal const float IcePatchFadeSeconds = 2.0f;
        internal const float VerticalReach = 2.5f;
        internal const float BelowReach = 0.6f;
        internal const float FloorSnapDistance = 3.0f;
        internal const float MaxFlightSeconds = 8.0f;

        internal const float NormalEnemyFreezeSeconds = 7.0f;
        internal const float GiantEnemyFreezeSeconds = 3.0f;
        internal const float PlayerFreezeSeconds = 6.5f;
        internal const int FrozenDamageMultiplier = 2;

        internal const float IcePatchPlayerMoveMult = 0.65f;
        internal const float IcePatchEnemyMoveMult = 0.55f;

        /// <summary>How long one ice-patch slow lasts after the host last renewed it.</summary>
        internal const float IcePatchTickLeaseSeconds = 0.8f;

        /// <summary>The host renews (and so broadcasts) an entity's ice slow only once the lease it
        /// last sent has this little left: about two messages a second per entity on the ice, each
        /// still sent with about a third of a second to spare for a slow network.</summary>
        internal const float IcePatchLeaseRenewSeconds = 0.4f;

        /// <summary>Detonation, freeze crack and shatter volume; the thaw hiss is a little softer.
        /// Every Cryo sound is full volume within 2 m and silent past 18 m (linear rolloff).</summary>
        internal const float SoundVolume = 0.45f;
        internal const float ThawSoundVolume = 0.4f;
        internal const float SoundMinDistance = 2f;
        internal const float SoundMaxDistance = 18f;

        internal const int DefaultRoundsPerPickup = 1;
        internal const int DefaultShopPrice = 65;
        internal const int DefaultMaxReserve = 2;
        internal const int DefaultScrapRarity = 10;

        internal const int MaxSnapshotPatches = 24;
        internal const int PatchPayloadBytes = 48;
        internal const int MeltPayloadBytes = 4;
        internal const int ShatterPayloadBytes = 36;

        internal static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        internal static bool IsInsideSphere(float dx, float dy, float dz, float radius)
        {
            if (!IsFinite(dx) || !IsFinite(dy) || !IsFinite(dz) || !IsFinite(radius) || radius <= 0f)
                return false;
            return (dx * dx + dy * dy + dz * dz) <= radius * radius;
        }

        internal static bool IsInsideIcePatch(float dx, float dy, float dz)
        {
            if (!IsFinite(dx) || !IsFinite(dy) || !IsFinite(dz))
                return false;
            if (!(dx * dx + dz * dz <= IcePatchRadius * IcePatchRadius))
                return false;
            return dy >= -BelowReach && dy <= VerticalReach;
        }

        internal static float Remaining(float startTime, float duration, float now)
        {
            if (!(duration > 0f))
                return 0f;
            float rem = startTime + duration - now;
            if (!(rem > 0f))
                return 0f;
            return rem > duration ? duration : rem;
        }

        /// <summary>True when the ice lease that runs until <paramref name="leaseUntil"/> is due for
        /// renewal at <paramref name="now"/>: missing, lapsed, or within
        /// <see cref="IcePatchLeaseRenewSeconds"/> of lapsing.</summary>
        internal static bool ShouldRenewIceLease(float leaseUntil, float now) =>
            !(leaseUntil - now > IcePatchLeaseRenewSeconds);

        internal static int ScaleFrozenDamage(int rawDamage, bool isFrozen)
        {
            if (rawDamage <= 0 || !isFrozen)
                return rawDamage;
            long scaled = (long)rawDamage * FrozenDamageMultiplier;
            return scaled > 1000 ? 1000 : (int)scaled;
        }

        internal static bool EncodePatch(byte[] dst, int offset, in CryoPatchRecord r, float remaining)
        {
            if (dst == null || offset < 0 || dst.Length - offset < PatchPayloadBytes || r.Id == 0u)
                return false;
            if (!IsFinite(r.X) || !IsFinite(r.Y) || !IsFinite(r.Z)
                || !IsFinite(r.NormalX) || !IsFinite(r.NormalY) || !IsFinite(r.NormalZ)
                || !IsFinite(remaining) || !(remaining > 0f))
                return false;

            Span<byte> b = new Span<byte>(dst, offset, PatchPayloadBytes);
            BinaryPrimitives.WriteUInt32LittleEndian(b, r.Id);
            BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(4), r.ThrowerNetworkObjectId);
            BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(12), r.ThrowId);
            WriteSingle(b.Slice(16), r.X);
            WriteSingle(b.Slice(20), r.Y);
            WriteSingle(b.Slice(24), r.Z);
            WriteSingle(b.Slice(28), r.NormalX);
            WriteSingle(b.Slice(32), r.NormalY);
            WriteSingle(b.Slice(36), r.NormalZ);
            BinaryPrimitives.WriteInt32LittleEndian(b.Slice(40), r.Seed);
            WriteSingle(b.Slice(44), Math.Min(remaining, IcePatchDurationSeconds));
            return true;
        }

        /// <summary>A snapshot record carries its remaining time in <see cref="CryoPatchRecord.Duration"/>
        /// (<see cref="CryoPatchRegistry.Snapshot"/>).</summary>
        internal static bool EncodeSnapshotPatch(byte[] dst, int offset, in CryoPatchRecord r) =>
            EncodePatch(dst, offset, in r, r.Duration);

        internal static bool TryDecodePatch(
            byte[] src, int offset, int available, float now, out CryoPatchRecord r, out float remaining)
        {
            r = default;
            remaining = 0f;
            if (src == null || offset < 0 || available < PatchPayloadBytes || src.Length - offset < PatchPayloadBytes)
                return false;

            ReadOnlySpan<byte> b = new ReadOnlySpan<byte>(src, offset, PatchPayloadBytes);
            uint id = BinaryPrimitives.ReadUInt32LittleEndian(b);
            ulong thrower = BinaryPrimitives.ReadUInt64LittleEndian(b.Slice(4));
            uint throwId = BinaryPrimitives.ReadUInt32LittleEndian(b.Slice(12));
            float x = ReadSingle(b.Slice(16));
            float y = ReadSingle(b.Slice(20));
            float z = ReadSingle(b.Slice(24));
            float nx = ReadSingle(b.Slice(28));
            float ny = ReadSingle(b.Slice(32));
            float nz = ReadSingle(b.Slice(36));
            int seed = BinaryPrimitives.ReadInt32LittleEndian(b.Slice(40));
            float rem = ReadSingle(b.Slice(44));

            if (id == 0u || !IsFinite(x) || !IsFinite(y) || !IsFinite(z)
                || !IsFinite(nx) || !IsFinite(ny) || !IsFinite(nz)
                || !IsFinite(rem) || !(rem > 0f))
                return false;

            remaining = Math.Min(rem, IcePatchDurationSeconds);
            r = new CryoPatchRecord
            {
                Id = id,
                ThrowerNetworkObjectId = thrower,
                ThrowId = throwId,
                X = x,
                Y = y,
                Z = z,
                NormalX = nx,
                NormalY = ny,
                NormalZ = nz,
                Seed = seed,
                StartTime = now,
                Duration = remaining,
            };
            return true;
        }

        internal static bool EncodeShatter(byte[] dst, int offset, in CryoShatterRecord r)
        {
            if (dst == null || offset < 0 || dst.Length - offset < ShatterPayloadBytes || r.EnemyNetworkObjectId == 0UL)
                return false;
            if (!IsFinite(r.CenterX) || !IsFinite(r.CenterY) || !IsFinite(r.CenterZ)
                || !IsFinite(r.ExtentsX) || !IsFinite(r.ExtentsY) || !IsFinite(r.ExtentsZ))
                return false;

            Span<byte> b = new Span<byte>(dst, offset, ShatterPayloadBytes);
            BinaryPrimitives.WriteUInt64LittleEndian(b, r.EnemyNetworkObjectId);
            BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(8), r.Seed == 0u ? 1u : r.Seed);
            WriteSingle(b.Slice(12), r.CenterX);
            WriteSingle(b.Slice(16), r.CenterY);
            WriteSingle(b.Slice(20), r.CenterZ);
            WriteSingle(b.Slice(24), Math.Max(0.15f, Math.Min(4.0f, r.ExtentsX)));
            WriteSingle(b.Slice(28), Math.Max(0.15f, Math.Min(4.0f, r.ExtentsY)));
            WriteSingle(b.Slice(32), Math.Max(0.15f, Math.Min(4.0f, r.ExtentsZ)));
            return true;
        }

        internal static bool TryDecodeShatter(byte[] src, int offset, int available, out CryoShatterRecord r)
        {
            r = default;
            if (src == null || offset < 0 || available < ShatterPayloadBytes || src.Length - offset < ShatterPayloadBytes)
                return false;

            ReadOnlySpan<byte> b = new ReadOnlySpan<byte>(src, offset, ShatterPayloadBytes);
            ulong id = BinaryPrimitives.ReadUInt64LittleEndian(b);
            uint seed = BinaryPrimitives.ReadUInt32LittleEndian(b.Slice(8));
            float cx = ReadSingle(b.Slice(12));
            float cy = ReadSingle(b.Slice(16));
            float cz = ReadSingle(b.Slice(20));
            float ex = ReadSingle(b.Slice(24));
            float ey = ReadSingle(b.Slice(28));
            float ez = ReadSingle(b.Slice(32));
            if (id == 0UL || !IsFinite(cx) || !IsFinite(cy) || !IsFinite(cz)
                || !IsFinite(ex) || !IsFinite(ey) || !IsFinite(ez))
                return false;

            r = new CryoShatterRecord
            {
                EnemyNetworkObjectId = id,
                Seed = seed == 0u ? 1u : seed,
                CenterX = cx,
                CenterY = cy,
                CenterZ = cz,
                ExtentsX = Math.Max(0.15f, Math.Min(4.0f, ex)),
                ExtentsY = Math.Max(0.15f, Math.Min(4.0f, ey)),
                ExtentsZ = Math.Max(0.15f, Math.Min(4.0f, ez)),
            };
            return true;
        }

        private static void WriteSingle(Span<byte> dst, float v) =>
            BinaryPrimitives.WriteInt32LittleEndian(dst, BitConverter.SingleToInt32Bits(v));

        private static float ReadSingle(ReadOnlySpan<byte> src) =>
            BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(src));
    }

    internal sealed class CryoPatchRegistry
    {
        private readonly List<CryoPatchRecord> _active = new List<CryoPatchRecord>();
        private uint _nextId = 1u;

        internal int Count => _active.Count;
        internal IReadOnlyList<CryoPatchRecord> Active => _active;

        internal CryoPatchRecord AddHost(
            ulong throwerId, uint throwId, float x, float y, float z,
            float nx, float ny, float nz, int seed, float now, float duration)
        {
            uint id = _nextId++;
            if (_nextId == 0u) _nextId = 1u;
            var rec = new CryoPatchRecord
            {
                Id = id,
                ThrowerNetworkObjectId = throwerId,
                ThrowId = throwId,
                X = x,
                Y = y,
                Z = z,
                NormalX = nx,
                NormalY = ny,
                NormalZ = nz,
                Seed = seed,
                StartTime = now,
                Duration = duration,
            };
            _active.Add(rec);
            return rec;
        }

        internal bool AddRemote(in CryoPatchRecord rec)
        {
            if (rec.Id == 0u || IndexOf(rec.Id) >= 0)
                return false;
            _active.Add(rec);
            return true;
        }

        internal bool Remove(uint id)
        {
            int idx = IndexOf(id);
            if (idx < 0) return false;
            _active.RemoveAt(idx);
            return true;
        }

        internal int Prune(float now)
        {
            int removed = 0;
            for (int i = _active.Count - 1; i >= 0; i--)
            {
                if (CryoGrenadeRules.Remaining(_active[i].StartTime, _active[i].Duration, now) > 0f)
                    continue;
                _active.RemoveAt(i);
                removed++;
            }
            return removed;
        }

        /// <summary>Finds all active patches overlapping a fire source at (x,y,z) within fireRadius + IcePatchRadius.</summary>
        internal void FindOverlappingFire(float x, float y, float z, float fireRadius, List<uint> meltedIds)
        {
            meltedIds.Clear();
            float reach = CryoGrenadeRules.IcePatchRadius + Math.Max(0.25f, fireRadius);
            float reachSq = reach * reach;
            for (int i = 0; i < _active.Count; i++)
            {
                CryoPatchRecord p = _active[i];
                float dx = x - p.X;
                float dz = z - p.Z;
                float dy = Math.Abs(y - p.Y);
                if (dx * dx + dz * dz <= reachSq && dy <= CryoGrenadeRules.VerticalReach)
                    meltedIds.Add(p.Id);
            }
        }

        internal void Snapshot(float now, List<CryoPatchRecord> into)
        {
            into.Clear();
            for (int i = 0; i < _active.Count; i++)
            {
                CryoPatchRecord p = _active[i];
                float rem = CryoGrenadeRules.Remaining(p.StartTime, p.Duration, now);
                if (!(rem > 0f)) continue;
                p.StartTime = now;
                p.Duration = Math.Min(rem, CryoGrenadeRules.IcePatchDurationSeconds);
                into.Add(p);
            }
        }

        internal void Clear() => _active.Clear();

        private int IndexOf(uint id)
        {
            for (int i = 0; i < _active.Count; i++)
                if (_active[i].Id == id)
                    return i;
            return -1;
        }
    }
}
