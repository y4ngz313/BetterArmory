using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The molotov's rules (#543), kept free of Unity, Netcode and BepInEx so a console check can
    /// link this file on its own. The bottle bursts on its first contact (never on a fuse) into a
    /// host-owned fire pool that burns creatures and players for <see cref="PoolDurationSeconds"/>;
    /// the thrower is spared for the first <see cref="ThrowerGraceSeconds"/>.
    /// </summary>
    internal static class MolotovRules
    {
        internal const float PoolRadius = 3f;
        internal const float PoolDurationSeconds = 14f;
        /// <summary>After damage ends, emission ramps down and the last particles expire naturally.</summary>
        internal const float PoolFadeSeconds = 2f;
        internal const float ThrowerGraceSeconds = 1f;
        internal const float PlayerTickSeconds = 0.5f;
        internal const int PlayerDamagePerTick = 8;
        /// <summary>Height above the pool origin that still burns; same as the flamethrower's ground fire.</summary>
        internal const float VerticalReach = 2.5f;
        internal const float MaxFlightSeconds = 8f;
        internal const float DefaultReleaseSeconds = 1.325f;
        internal const float MinReleaseSeconds = 0.2f;
        /// <summary>Bounds the release so stow + release + one renewal interval stay inside the host's
        /// throw ticket (<c>ThrowHoldRules.TicketLifetimeSeconds</c>, which is built from it).</summary>
        internal const float MaxReleaseSeconds = 3.2f;
        /// <summary>A burst point is snapped down to the floor within this distance (wall hits).</summary>
        internal const float FloorSnapDistance = 3f;
        internal const int DefaultRoundsPerPickup = 1;
        internal const int DefaultShopPrice = 60;
        internal const int DefaultMaxReserve = 4;
        /// <summary>The bundle controller's Trigger that takes the first-person arms from Draw or
        /// Hold into Throw (#543 W8-M3); the Unity builder writes the same name.</summary>
        internal const string ThrowTrigger = "Y4NGZ_Molotov_Throw";
        /// <summary>The rag lights this long into the throw clip: the beat of the bottle prop's own
        /// ignite clip (<c>Y4NGZ_Molotov_PropIgnite</c>, built by <c>BuildY4NGZMolotovBundle</c> from
        /// the take's <c>igniteSeconds</c>), counted from the prop's spawn at the Draw's start. The
        /// ignite sound plays on it.</summary>
        internal const float IgniteSeconds = 0.7f;

        /// <summary>How far below the pool origin a player still stands in it (a step or a slope).</summary>
        private const float BelowReach = 0.5f;

        internal enum FlightVerdict
        {
            /// <summary>Nothing new: still in the air, or the burst has already happened.</summary>
            Fly,
            /// <summary>The first contact: burst into a pool, exactly once.</summary>
            Burst,
            /// <summary>No contact within <see cref="MaxFlightSeconds"/>: remove the bottle, no pool.</summary>
            Despawn,
        }

        /// <summary>
        /// Contact, never a fuse: <see cref="FlightVerdict.Burst"/> on the first contact and never
        /// again once <paramref name="alreadyBurst"/>; <see cref="FlightVerdict.Despawn"/> at
        /// <see cref="MaxFlightSeconds"/> without contact (a NaN age counts as expired); otherwise
        /// <see cref="FlightVerdict.Fly"/>. A contact in the same frame as the timeout still bursts.
        /// </summary>
        internal static FlightVerdict JudgeFlight(bool contacted, bool alreadyBurst, float ageSeconds)
        {
            if (alreadyBurst)
                return FlightVerdict.Fly;
            if (contacted)
                return FlightVerdict.Burst;
            if (!(ageSeconds < MaxFlightSeconds))
                return FlightVerdict.Despawn;
            return FlightVerdict.Fly;
        }

        /// <summary>The manifest's release time, NaN or non-positive mapped to the default, then
        /// clamped to [<see cref="MinReleaseSeconds"/>, <see cref="MaxReleaseSeconds"/>].</summary>
        internal static float ClampReleaseSeconds(float manifestSeconds)
        {
            if (float.IsNaN(manifestSeconds) || manifestSeconds <= 0f)
                return DefaultReleaseSeconds;
            if (manifestSeconds < MinReleaseSeconds)
                return MinReleaseSeconds;
            if (manifestSeconds > MaxReleaseSeconds)
                return MaxReleaseSeconds;
            return manifestSeconds;
        }

        /// <summary>
        /// Offsets from the pool origin: flat XZ distance within <see cref="PoolRadius"/> and height
        /// from 0.5 m below to <see cref="VerticalReach"/> above. Any NaN offset is outside.
        /// </summary>
        internal static bool IsInsidePool(float dx, float dy, float dz)
        {
            if (!(dx * dx + dz * dz <= PoolRadius * PoolRadius))
                return false;
            return dy >= -BelowReach && dy <= VerticalReach;
        }

        /// <summary>Everyone but the thrower always; the thrower only once the pool is
        /// <see cref="ThrowerGraceSeconds"/> old.</summary>
        internal static bool IsPlayerDamageable(bool isThrower, float poolAgeSeconds)
        {
            return !isThrower || poolAgeSeconds >= ThrowerGraceSeconds;
        }

        /// <summary>Seconds a pool still burns, clamped to [0, <paramref name="duration"/>]; 0 for a
        /// non-positive or NaN duration or a NaN result.</summary>
        internal static float Remaining(float startTime, float duration, float now)
        {
            if (!(duration > 0f))
                return 0f;
            float remaining = startTime + duration - now;
            if (!(remaining > 0f))
                return 0f;
            return remaining > duration ? duration : remaining;
        }

        /// <summary>Where every peer places a pool's visual: the record's position, which is the
        /// host's floor-snapped burst point exactly as the wire carried it.</summary>
        internal static (float X, float Y, float Z) PoolVisualOrigin(in MolotovPoolRecord record)
        {
            return (record.X, record.Y, record.Z);
        }

        /// <summary>
        /// UnityPy measurement of vanilla ExplosionEffect/Particles/LingeringFire and
        /// LargeExplosionEffect/LingeringFire: one constant burst (5 or 15 respectively),
        /// duration 0.3 s, lifetime 4 s, size 3 m, speed 3 m/s, gravity 0.5, sphere radius
        /// 1.6 m, local scale 1, shape scale (1,1,0.51), random position 1.28, no light.
        /// The clone's actual burst count is scaled, not replaced with a guessed range.
        /// </summary>
        internal static class SustainedFire
        {
            internal const float VanillaEmitterRadius = 1.6f;
            internal const float VanillaDurationSeconds = 0.3f;
            internal const float VanillaLifetimeSeconds = 4f;
            internal const float VanillaStartSize = 3f;
            internal const float VanillaStartSpeed = 3f;
            internal const float VanillaGravityModifier = 0.5f;
            // Spread the area-scaled vanilla burst budget over a prewarmed one-second lifetime
            // to retain its live-particle density without synchronized shrink-to-zero gaps.
            // Keep vanilla materials, size and lifetime curves; change timing, travel and emitter.
            internal const float LoopSeconds = 1f;
            internal const float StartLifetimeSeconds = LoopSeconds;
            internal const float StartSpeed = 0.5f;
            internal const float GravityModifier = -0.1f;
            internal const float ShapeRotationX = 90f;

            internal static float AreaScale(float radius) =>
                radius * radius / (VanillaEmitterRadius * VanillaEmitterRadius);

            internal static int ScaleBurstCount(int count, float radius) =>
                (int)Math.Round(count * AreaScale(radius), MidpointRounding.AwayFromZero);

            /// <summary>Full strength until expiry (including late join), then a two-second ramp.</summary>
            internal static float Fade(float secondsSinceExpiry) =>
                Math.Clamp(1f - secondsSinceExpiry / PoolFadeSeconds, 0f, 1f);

            /// <summary>New particles must finish their vanilla lifetime curves before removal.</summary>
            internal static float TailLifetime(float secondsSinceExpiry) =>
                Math.Clamp(PoolFadeSeconds - secondsSinceExpiry, 0f, StartLifetimeSeconds);
        }
    }

    /// <summary>One fire pool as the host decided it (#543). Times are the local peer's
    /// <c>Time.time</c>; the wire carries the remaining seconds instead.</summary>
    internal struct MolotovPoolRecord
    {
        internal uint Id;
        internal ulong ThrowerNetworkObjectId;
        internal uint ThrowId;
        internal float X, Y, Z, NormalX, NormalY, NormalZ;
        internal int Seed;
        internal float StartTime;
        internal float Duration;
    }

    /// <summary>
    /// The pool block FirePool and PoolSnapshot carry (#543): 48 bytes, little-endian, the layout
    /// Netcode's raw per-field <c>WriteValueSafe</c> produced. Offsets: 0 uint pool id, 4 ulong
    /// thrower NetworkObjectId, 12 uint throw id, 16/20/24 float position x/y/z, 28/32/36 float
    /// normal x/y/z, 40 int seed, 44 float remaining seconds. Pure, so a console check proves a
    /// client builds the pool at the host's point bit for bit.
    /// </summary>
    internal static class MolotovPoolWire
    {
        internal const int PoolBytes =
            sizeof(uint) + sizeof(ulong) + sizeof(uint) + sizeof(float) * 6 + sizeof(int) + sizeof(float);

        /// <summary>Writes one pool block at <paramref name="offset"/>, carrying
        /// <paramref name="remaining"/> instead of the record's local times.</summary>
        internal static void Write(byte[] buffer, int offset, in MolotovPoolRecord record, float remaining)
        {
            Span<byte> block = new Span<byte>(buffer, offset, PoolBytes);
            BinaryPrimitives.WriteUInt32LittleEndian(block, record.Id);
            BinaryPrimitives.WriteUInt64LittleEndian(block.Slice(4), record.ThrowerNetworkObjectId);
            BinaryPrimitives.WriteUInt32LittleEndian(block.Slice(12), record.ThrowId);
            WriteSingle(block.Slice(16), record.X);
            WriteSingle(block.Slice(20), record.Y);
            WriteSingle(block.Slice(24), record.Z);
            WriteSingle(block.Slice(28), record.NormalX);
            WriteSingle(block.Slice(32), record.NormalY);
            WriteSingle(block.Slice(36), record.NormalZ);
            BinaryPrimitives.WriteInt32LittleEndian(block.Slice(40), record.Seed);
            WriteSingle(block.Slice(44), remaining);
        }

        /// <summary>
        /// Reads one pool block. False when any float is NaN or infinite, the id is 0 or nothing
        /// remains; the record then must not be used. A valid record starts at
        /// <paramref name="now"/> and lasts the remaining time, capped at
        /// <see cref="MolotovRules.PoolDurationSeconds"/>.
        /// </summary>
        internal static bool TryRead(
            byte[] buffer, int offset, float now, out MolotovPoolRecord record, out float remaining)
        {
            ReadOnlySpan<byte> block = new ReadOnlySpan<byte>(buffer, offset, PoolBytes);
            uint poolId = BinaryPrimitives.ReadUInt32LittleEndian(block);
            ulong throwerNetworkObjectId = BinaryPrimitives.ReadUInt64LittleEndian(block.Slice(4));
            uint throwId = BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(12));
            float px = ReadSingle(block.Slice(16));
            float py = ReadSingle(block.Slice(20));
            float pz = ReadSingle(block.Slice(24));
            float nx = ReadSingle(block.Slice(28));
            float ny = ReadSingle(block.Slice(32));
            float nz = ReadSingle(block.Slice(36));
            int seed = BinaryPrimitives.ReadInt32LittleEndian(block.Slice(40));
            remaining = ReadSingle(block.Slice(44));

            bool valid = poolId != 0u
                && IsFinite(px) && IsFinite(py) && IsFinite(pz)
                && IsFinite(nx) && IsFinite(ny) && IsFinite(nz)
                && IsFinite(remaining) && remaining > 0f;
            remaining = Math.Min(remaining, MolotovRules.PoolDurationSeconds);
            record = new MolotovPoolRecord
            {
                Id = poolId,
                ThrowerNetworkObjectId = throwerNetworkObjectId,
                ThrowId = throwId,
                X = px,
                Y = py,
                Z = pz,
                NormalX = nx,
                NormalY = ny,
                NormalZ = nz,
                Seed = seed,
                StartTime = now,
                Duration = remaining,
            };

            return valid;
        }

        // Bit patterns, not values, so a NaN payload or -0 crosses unchanged.
        private static void WriteSingle(Span<byte> destination, float value) =>
            BinaryPrimitives.WriteInt32LittleEndian(destination, BitConverter.SingleToInt32Bits(value));

        private static float ReadSingle(ReadOnlySpan<byte> source) =>
            BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(source));

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }

    /// <summary>
    /// The live fire pools of one peer (#543). The host keeps one as the authority (ids, player
    /// damage limiter, late-join snapshot); clients keep one so a pool heard twice (snapshot and
    /// broadcast) is built once. Allocation-free after warm-up except the first tick of a new player.
    /// </summary>
    internal sealed class MolotovPoolRegistry
    {
        private readonly List<MolotovPoolRecord> _active = new List<MolotovPoolRecord>();
        private readonly Dictionary<ulong, float> _nextPlayerTickAt = new Dictionary<ulong, float>();
        // Never reset, not even by Clear, so an id is never reused within a session.
        private uint _nextId = 1u;

        internal int Count => _active.Count;

        internal IReadOnlyList<MolotovPoolRecord> Active => _active;

        /// <summary>Host side. Registers a pool and returns its new id: never 0, increasing.</summary>
        internal uint Add(
            ulong throwerNetworkObjectId, uint throwId, float x, float y, float z,
            float nx, float ny, float nz, int seed, float startTime, float duration)
        {
            uint id = _nextId++;
            if (_nextId == 0u)
                _nextId = 1u;

            _active.Add(new MolotovPoolRecord
            {
                Id = id,
                ThrowerNetworkObjectId = throwerNetworkObjectId,
                ThrowId = throwId,
                X = x,
                Y = y,
                Z = z,
                NormalX = nx,
                NormalY = ny,
                NormalZ = nz,
                Seed = seed,
                StartTime = startTime,
                Duration = duration,
            });
            return id;
        }

        /// <summary>Client side: the id is the host's. Id 0 and an id already present are ignored.</summary>
        internal void AddWithId(in MolotovPoolRecord record)
        {
            if (record.Id == 0u || IndexOf(record.Id) >= 0)
                return;
            _active.Add(record);
        }

        internal bool Remove(uint id)
        {
            int index = IndexOf(id);
            if (index < 0)
                return false;
            _active.RemoveAt(index);
            return true;
        }

        /// <summary>Drops every pool whose <see cref="MolotovRules.Remaining"/> is 0 at
        /// <paramref name="now"/>; returns how many went.</summary>
        internal int Prune(float now)
        {
            int removed = 0;
            for (int i = _active.Count - 1; i >= 0; i--)
            {
                MolotovPoolRecord pool = _active[i];
                if (MolotovRules.Remaining(pool.StartTime, pool.Duration, now) > 0f)
                    continue;
                _active.RemoveAt(i);
                removed++;
            }

            return removed;
        }

        /// <summary>
        /// Clears <paramref name="into"/> and fills it with what a late joiner should build: every
        /// pool still burning at <paramref name="now"/>, restarted at <paramref name="now"/> with its
        /// remaining time (never above <see cref="MolotovRules.PoolDurationSeconds"/>) as duration.
        /// </summary>
        internal void Snapshot(float now, List<MolotovPoolRecord> into)
        {
            if (into == null)
                throw new ArgumentNullException(nameof(into));

            into.Clear();
            for (int i = 0; i < _active.Count; i++)
            {
                MolotovPoolRecord pool = _active[i];
                float remaining = MolotovRules.Remaining(pool.StartTime, pool.Duration, now);
                if (!(remaining > 0f))
                    continue;
                if (remaining > MolotovRules.PoolDurationSeconds)
                    remaining = MolotovRules.PoolDurationSeconds;

                pool.StartTime = now;
                pool.Duration = remaining;
                into.Add(pool);
            }
        }

        /// <summary>
        /// The per-player limiter every pool shares: true at most once per
        /// <see cref="MolotovRules.PlayerTickSeconds"/> for one <paramref name="playerKey"/>, so
        /// standing in two overlapping pools burns no faster than standing in one.
        /// </summary>
        internal bool TryConsumePlayerTick(ulong playerKey, float now)
        {
            if (_nextPlayerTickAt.TryGetValue(playerKey, out float nextAt) && now < nextAt)
                return false;
            _nextPlayerTickAt[playerKey] = now + MolotovRules.PlayerTickSeconds;
            return true;
        }

        /// <summary>Round reset and disconnect: every pool and every player's tick state.</summary>
        internal void Clear()
        {
            _active.Clear();
            _nextPlayerTickAt.Clear();
        }

        private int IndexOf(uint id)
        {
            for (int i = 0; i < _active.Count; i++)
            {
                if (_active[i].Id == id)
                    return i;
            }

            return -1;
        }
    }
}
