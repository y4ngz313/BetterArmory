using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>One charred enemy corpse record replicated across peers and replayed on late join.</summary>
    internal struct CharredEnemyRecord
    {
        public ulong EnemyNetworkObjectId;
        public uint Seed;
        public bool Replay;
    }

    /// <summary>
    /// Pure rules and wire codecs for Better Armory's universal procedural charred monster corpse effect.
    /// Applies whenever any vanilla or modded monster dies from Flamethrower, Ground Fire, Molotov, or
    /// lingering burn DoT. Zero Unity/Netcode dependencies so console verification can link it directly.
    /// </summary>
    internal static class FireCharredEnemyRules
    {
        /// <summary>Host to all peers: one enemy corpse just charred.</summary>
        internal const string CharredMessage = "Y4NGZ_Fire_CharredEnemy_v1";

        /// <summary>Joining client to host: ask for every charred corpse from the current round.</summary>
        internal const string SnapshotRequestMessage = "Y4NGZ_Fire_CharredSnapshotRequest_v1";

        /// <summary>Host to joining client: current round's charred corpses (with Replay set).</summary>
        internal const string SnapshotMessage = "Y4NGZ_Fire_CharredSnapshot_v1";

        /// <summary>Single charred record payload: ulong enemyId (0..7), uint seed (8..11), byte flags (12).</summary>
        internal const int RecordPayloadBytes = 13;

        /// <summary>Cap per snapshot message so it always stays comfortably within one reliable packet.</summary>
        internal const int MaxSnapshotRecords = 48;

        /// <summary>Flag bit 0: late-join replay (apply matte soot immediately, skip hot glow &amp; smoke).</summary>
        internal const byte FlagReplay = 1;

        /// <summary>Known flag bits; unknown bits are rejected on decode.</summary>
        internal const byte KnownFlags = FlagReplay;

        /// <summary>
        /// Seconds after the last fire touch during which the enemy's death counts as a fire kill
        /// (covers lingering burn DoT finishing off a creature shortly after it exits the stream/pool).
        /// </summary>
        internal const float FireTouchMemorySeconds = 5.5f;

        /// <summary>Vanilla/Y4NGZUpgrades <c>BurningEnemyEffect.BurnHitId</c> so burn DoT kills refresh fire touch.</summary>
        internal const int BurnStatusHitId = -9401;

        /// <summary>Seconds glowing ember veins take to cool from molten orange to dark charcoal.</summary>
        internal const float EmberCoolSeconds = 8.0f;

        /// <summary>Seconds rising char smoke/embers emit from a freshly charred corpse.</summary>
        internal const float SmokeDurationSeconds = 12.0f;

        /// <summary>Matte soot smoothness written onto cloned corpse materials.</summary>
        internal const float SootSmoothness = 0.05f;

        /// <summary>Ember glow intensity in [0, 1] at <paramref name="ageSeconds"/>; always 0 on replay.</summary>
        internal static float EmberIntensity(float ageSeconds, bool replay)
        {
            if (replay || float.IsNaN(ageSeconds) || float.IsInfinity(ageSeconds) || ageSeconds >= EmberCoolSeconds)
                return 0f;
            if (ageSeconds <= 0f)
                return 1f;
            float t = 1f - (ageSeconds / EmberCoolSeconds);
            return t * t;
        }

        /// <summary>Smoke emission multiplier in [0, 1] at <paramref name="ageSeconds"/>; always 0 on replay.</summary>
        internal static float SmokeRate(float ageSeconds, bool replay)
        {
            if (replay || float.IsNaN(ageSeconds) || float.IsInfinity(ageSeconds) || ageSeconds >= SmokeDurationSeconds)
                return 0f;
            if (ageSeconds <= 0f)
                return 1f;
            return 1f - (ageSeconds / SmokeDurationSeconds);
        }

        /// <summary>Darkens an original albedo channel into matte charred soot while preserving faint tonal silhouette.</summary>
        internal static float CharAlbedoChannel(float originalChannel)
        {
            float clamped = float.IsNaN(originalChannel) ? 0.5f : Math.Max(0f, Math.Min(1f, originalChannel));
            return 0.045f + clamped * 0.055f;
        }

        /// <summary>True when a fire touch recorded at <paramref name="lastTouchTime"/> is still fresh at <paramref name="now"/>.</summary>
        internal static bool IsFireTouchRecent(float lastTouchTime, float now)
        {
            if (float.IsNaN(lastTouchTime) || float.IsNaN(now) || float.IsInfinity(lastTouchTime) || float.IsInfinity(now))
                return false;
            float elapsed = now - lastTouchTime;
            return elapsed >= -0.05f && elapsed <= FireTouchMemorySeconds;
        }

        /// <summary>Encodes one <see cref="CharredEnemyRecord"/> at <paramref name="offset"/> in <paramref name="destination"/>.</summary>
        internal static bool EncodeRecord(byte[] destination, int offset, in CharredEnemyRecord record)
        {
            if (destination == null || offset < 0 || destination.Length - offset < RecordPayloadBytes)
                return false;
            if (record.EnemyNetworkObjectId == 0UL)
                return false;

            Span<byte> block = new Span<byte>(destination, offset, RecordPayloadBytes);
            BinaryPrimitives.WriteUInt64LittleEndian(block, record.EnemyNetworkObjectId);
            BinaryPrimitives.WriteUInt32LittleEndian(block.Slice(8), record.Seed == 0u ? 1u : record.Seed);
            block[12] = record.Replay ? FlagReplay : (byte)0;
            return true;
        }

        /// <summary>Decodes one <see cref="CharredEnemyRecord"/> from <paramref name="source"/> at <paramref name="offset"/>.</summary>
        internal static bool TryDecodeRecord(byte[] source, int offset, int availableBytes, out CharredEnemyRecord record)
        {
            record = default;
            if (source == null || offset < 0 || availableBytes < RecordPayloadBytes || source.Length - offset < RecordPayloadBytes)
                return false;

            ReadOnlySpan<byte> block = new ReadOnlySpan<byte>(source, offset, RecordPayloadBytes);
            ulong id = BinaryPrimitives.ReadUInt64LittleEndian(block);
            uint seed = BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(8));
            byte flags = block[12];
            if (id == 0UL || (flags & ~KnownFlags) != 0)
                return false;

            record = new CharredEnemyRecord
            {
                EnemyNetworkObjectId = id,
                Seed = seed == 0u ? 1u : seed,
                Replay = (flags & FlagReplay) != 0,
            };
            return true;
        }

        /// <summary>Derives a deterministic non-zero visual seed from an enemy NetworkObjectId.</summary>
        internal static uint DeriveSeed(ulong enemyNetworkObjectId)
        {
            unchecked
            {
                uint hash = 2166136261u;
                hash = (hash ^ (uint)enemyNetworkObjectId) * 16777619u;
                hash = (hash ^ (uint)(enemyNetworkObjectId >> 32)) * 16777619u;
                return hash == 0u ? 1u : hash;
            }
        }
    }

    /// <summary>
    /// Host-only table tracking recent fire touches and round-long charred corpses for late-join replay.
    /// Pure BCL so it is covered directly by console regression tests.
    /// </summary>
    internal sealed class HostCharredEnemyTable
    {
        private readonly Dictionary<ulong, float> _recentFireTouch = new Dictionary<ulong, float>();
        private readonly Dictionary<ulong, CharredEnemyRecord> _charred = new Dictionary<ulong, CharredEnemyRecord>();

        internal int TouchCount => _recentFireTouch.Count;
        internal int CharredCount => _charred.Count;

        internal void RecordFireTouch(ulong enemyId, float now)
        {
            if (enemyId == 0UL || float.IsNaN(now) || float.IsInfinity(now))
                return;
            _recentFireTouch[enemyId] = now;
        }

        internal bool WasRecentlyTouched(ulong enemyId, float now)
        {
            return enemyId != 0UL
                && _recentFireTouch.TryGetValue(enemyId, out float last)
                && FireCharredEnemyRules.IsFireTouchRecent(last, now);
        }

        /// <summary>
        /// Marks an enemy dead and charred if it was touched by fire recently and has not already been charred.
        /// Returns true once per enemy with the new live record.
        /// </summary>
        internal bool TryMarkCharredOnDeath(ulong enemyId, float now, out CharredEnemyRecord record)
        {
            record = default;
            if (enemyId == 0UL || _charred.ContainsKey(enemyId))
                return false;
            if (!WasRecentlyTouched(enemyId, now))
                return false;

            _recentFireTouch.Remove(enemyId);
            record = new CharredEnemyRecord
            {
                EnemyNetworkObjectId = enemyId,
                Seed = FireCharredEnemyRules.DeriveSeed(enemyId),
                Replay = false,
            };
            _charred[enemyId] = record;
            return true;
        }

        internal void CollectForJoin(List<CharredEnemyRecord> destination)
        {
            if (destination == null)
                return;
            destination.Clear();
            foreach (CharredEnemyRecord entry in _charred.Values)
            {
                if (destination.Count >= FireCharredEnemyRules.MaxSnapshotRecords)
                    break;
                var replay = entry;
                replay.Replay = true;
                destination.Add(replay);
            }
        }

        internal void Clear()
        {
            _recentFireTouch.Clear();
            _charred.Clear();
        }
    }
}
