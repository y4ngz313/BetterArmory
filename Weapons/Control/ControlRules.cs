using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Y4NGZUpgrades.Weapons.Control
{
    /// <summary>
    /// Crowd-control channels shared across Better Armory weapons and throwables:
    /// Cryo Grenade freeze &amp; ice floor, Net Gun snare, and Riot Shield brace.
    /// Combined via minimum multiplier per target so stacking effects never compound or fight.
    /// </summary>
    internal enum ControlEffectKind : byte
    {
        IcePatch = 0,
        NetSnare = 1,
        CryoFreeze = 2,
    }

    internal struct ControlSpeedMemory
    {
        public float Raw;
        public float Written;
        public bool Applied;
    }

    internal struct ControlEffectSlot
    {
        public float MoveMultiplier;
        public float AnimMultiplier;
        public float ExpiryServerTime;
    }

    /// <summary>What the owner-side pin does with a netted enemy this frame.</summary>
    internal enum ControlHoldAction : byte
    {
        Keep,
        SnapBack,
        Reanchor,
    }

    /// <summary>
    /// Pure rules, codecs, immunity tables and state tables for enemy &amp; player crowd control.
    /// Zero Unity or Netcode dependencies so console regression checks can link and prove every rule.
    /// </summary>
    internal static class ControlRules
    {
        internal const int KindCount = (int)ControlEffectKind.CryoFreeze + 1;

        internal const string EnemyStateMessage = "Y4NGZ_Control_EnemyState_v1";
        internal const string EnemyClearMessage = "Y4NGZ_Control_EnemyClear_v1";
        internal const string PlayerStateMessage = "Y4NGZ_Control_PlayerState_v1";
        internal const string PlayerClearMessage = "Y4NGZ_Control_PlayerClear_v1";
        internal const string PlayerBreakFreeMessage = "Y4NGZ_Control_PlayerBreakFree_v1";

        /// <summary>ulong id (0..7), byte kind (8), float moveMult (9..12), float animOrParam (13..16), float expiry (17..20).</summary>
        internal const int StatePayloadBytes = 21;
        /// <summary>ulong id (0..7), byte kind (8).</summary>
        internal const int ClearPayloadBytes = 9;

        internal const float MaxDurationSeconds = 30f;
        internal const float ExpiryLeewaySeconds = 1.5f;
        private const float SpeedTolerance = 1e-4f;

        /// <summary>Normal monsters freeze for 7 s; giants/massive machines freeze for 3 s.</summary>
        internal const float DefaultCryoEnemySeconds = 7.0f;
        internal const float GiantCryoEnemySeconds = 3.0f;

        /// <summary>A netted enemy within this distance of its anchor is left alone.</summary>
        internal const float HoldToleranceMeters = 0.02f;
        /// <summary>One frame moving a netted enemy further than this is a teleport (entrance, vent,
        /// warp); the pin re-anchors there instead of pulling it back.</summary>
        internal const float HoldTeleportMeters = 4f;

        /// <summary>The pin's action for an enemy <paramref name="sqrDistanceFromAnchor"/> (squared
        /// metres) from its anchor.</summary>
        internal static ControlHoldAction ResolveHold(float sqrDistanceFromAnchor)
        {
            if (!IsFinite(sqrDistanceFromAnchor) || sqrDistanceFromAnchor > HoldTeleportMeters * HoldTeleportMeters)
                return ControlHoldAction.Reanchor;
            return sqrDistanceFromAnchor > HoldToleranceMeters * HoldToleranceMeters
                ? ControlHoldAction.SnapBack
                : ControlHoldAction.Keep;
        }

        /// <summary>Net Gun player break-free: holding movement snaps free in the active break time
        /// (default 7 s, the host's Player Break Seconds); standing still takes 20/7 as long.</summary>
        internal const float NetPlayerActiveBreakSeconds = 7.0f;
        internal const float NetPlayerIdleBreakSeconds = 20.0f;
        /// <summary>Longest active break time (10.5 s): its standing-still time, 20/7 as long, is the
        /// longest snare (<see cref="MaxDurationSeconds"/>). The player snare's wire param carries the
        /// active break time as a fraction of it.</summary>
        internal const float NetPlayerMaxBreakSeconds =
            MaxDurationSeconds * NetPlayerActiveBreakSeconds / NetPlayerIdleBreakSeconds;

        internal static bool IsKnownKind(byte raw) => raw < KindCount;

        internal static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        internal static float ClampMultiplier(float mult)
        {
            if (!IsFinite(mult))
                return 1f;
            if (mult < 0f)
                return 0f;
            return mult > 1f ? 1f : mult;
        }

        internal static float ClampDuration(float seconds)
        {
            if (!IsFinite(seconds) || seconds <= 0f)
                return 0f;
            return seconds > MaxDurationSeconds ? MaxDurationSeconds : seconds;
        }

        /// <summary>
        /// Massive / ethereal species that are immune to Net Gun capture (net snaps off cleanly):
        /// Forest Giant, Old Bird (RadMechAI), Ghost Girl (DressGirlAI), Earth Leviathan (SandWormAI).
        /// </summary>
        internal static bool IsNetImmuneSpecies(string typeName)
        {
            if (string.IsNullOrEmpty(typeName))
                return false;
            return string.Equals(typeName, "ForestGiantAI", StringComparison.Ordinal)
                || string.Equals(typeName, "RadMechAI", StringComparison.Ordinal)
                || string.Equals(typeName, "DressGirlAI", StringComparison.Ordinal)
                || string.Equals(typeName, "SandWormAI", StringComparison.Ordinal);
        }

        /// <summary>
        /// Cryo freeze duration by species: giants and massive mechs freeze for ~3 s; standard
        /// monsters freeze for <paramref name="baseSeconds"/> (~7 s). Ethereal/burrowing ghosts
        /// (DressGirlAI, SandWormAI) are immune to solid freeze (0 s).
        /// </summary>
        internal static float CryoDurationForSpecies(string typeName, float baseSeconds = DefaultCryoEnemySeconds)
        {
            if (string.IsNullOrEmpty(typeName))
                return ClampDuration(baseSeconds);
            if (string.Equals(typeName, "DressGirlAI", StringComparison.Ordinal)
                || string.Equals(typeName, "SandWormAI", StringComparison.Ordinal))
            {
                return 0f;
            }
            if (string.Equals(typeName, "ForestGiantAI", StringComparison.Ordinal)
                || string.Equals(typeName, "RadMechAI", StringComparison.Ordinal)
                || string.Equals(typeName, "GiantKiwiAI", StringComparison.Ordinal))
            {
                return GiantCryoEnemySeconds;
            }
            return ClampDuration(baseSeconds);
        }

        /// <summary>Seconds a netted player standing still takes to break free (the snare's expiry).</summary>
        internal static float NetIdleBreakSeconds(float activeBreakSeconds) =>
            activeBreakSeconds * (NetPlayerIdleBreakSeconds / NetPlayerActiveBreakSeconds);

        /// <summary>The player snare's wire param in [0, 1] for <paramref name="activeBreakSeconds"/>.</summary>
        internal static float EncodeNetBreakParam(float activeBreakSeconds) =>
            ClampMultiplier(activeBreakSeconds / NetPlayerMaxBreakSeconds);

        /// <summary>Active break seconds from the player snare's wire param; a missing (zero) param
        /// reads as the default.</summary>
        internal static float DecodeNetBreakParam(float param) =>
            IsFinite(param) && param > 0f ? Math.Min(1f, param) * NetPlayerMaxBreakSeconds : NetPlayerActiveBreakSeconds;

        /// <summary>
        /// Advances a netted player's break-free progress in [0, 1]. Holding movement breaks the net
        /// in <paramref name="activeBreakSeconds"/>; standing still decays passively over
        /// <see cref="NetIdleBreakSeconds"/> of it.
        /// </summary>
        internal static float AdvanceNetBreakProgress(
            float progress, bool holdingMove, float dt, float activeBreakSeconds = NetPlayerActiveBreakSeconds)
        {
            if (!IsFinite(progress) || progress < 0f)
                progress = 0f;
            if (!IsFinite(dt) || dt <= 0f)
                return progress > 1f ? 1f : progress;
            if (!IsFinite(activeBreakSeconds) || activeBreakSeconds <= 0f)
                activeBreakSeconds = NetPlayerActiveBreakSeconds;

            float rate = holdingMove
                ? (1f / activeBreakSeconds)
                : (1f / NetIdleBreakSeconds(activeBreakSeconds));
            float next = progress + dt * rate;
            return next >= 1f ? 1f : next;
        }

        /// <summary>Non-compounding speed enforcement (same invariant as ExtinguisherRules.EnforceSpeed).</summary>
        internal static float EnforceSpeed(ref ControlSpeedMemory mem, float observedSpeed, float multiplier)
        {
            if (!(observedSpeed >= 0f) || float.IsInfinity(observedSpeed))
            {
                mem.Applied = false;
                return observedSpeed;
            }

            float raw = mem.Applied && Math.Abs(observedSpeed - mem.Written) <= SpeedTolerance
                ? mem.Raw
                : observedSpeed;
            float written = raw * ClampMultiplier(multiplier);
            if (written > raw)
                written = raw;

            mem.Raw = raw;
            mem.Written = written;
            mem.Applied = true;
            return written;
        }

        /// <summary>Restores the species' own speed if our scaled write is still present.</summary>
        internal static bool TryRestoreSpeed(ref ControlSpeedMemory mem, float observedSpeed, out float restore)
        {
            bool ours = mem.Applied && Math.Abs(observedSpeed - mem.Written) <= SpeedTolerance;
            mem.Applied = false;
            restore = ours ? mem.Raw : observedSpeed;
            return ours;
        }

        internal static bool EncodeState(
            byte[] dst, ulong targetId, ControlEffectKind kind, float moveMult, float animOrParam, float expiryServerTime)
        {
            if (dst == null || dst.Length < StatePayloadBytes)
                return false;
            if (!IsKnownKind((byte)kind) || !IsFinite(moveMult) || !IsFinite(animOrParam) || !IsFinite(expiryServerTime))
                return false;

            Span<byte> b = new Span<byte>(dst, 0, StatePayloadBytes);
            BinaryPrimitives.WriteUInt64LittleEndian(b, targetId);
            b[8] = (byte)kind;
            BinaryPrimitives.WriteInt32LittleEndian(b.Slice(9), BitConverter.SingleToInt32Bits(ClampMultiplier(moveMult)));
            BinaryPrimitives.WriteInt32LittleEndian(b.Slice(13), BitConverter.SingleToInt32Bits(ClampMultiplier(animOrParam)));
            BinaryPrimitives.WriteInt32LittleEndian(b.Slice(17), BitConverter.SingleToInt32Bits(expiryServerTime));
            return true;
        }

        internal static bool TryDecodeState(
            byte[] src, int length,
            out ulong targetId, out ControlEffectKind kind, out float moveMult, out float animOrParam, out float expiryServerTime)
        {
            targetId = 0UL;
            kind = default;
            moveMult = 1f;
            animOrParam = 1f;
            expiryServerTime = 0f;
            if (src == null || length != StatePayloadBytes || src.Length < StatePayloadBytes)
                return false;

            ReadOnlySpan<byte> b = new ReadOnlySpan<byte>(src, 0, StatePayloadBytes);
            ulong id = BinaryPrimitives.ReadUInt64LittleEndian(b);
            byte rawKind = b[8];
            float mm = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(b.Slice(9)));
            float ap = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(b.Slice(13)));
            float exp = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(b.Slice(17)));
            if (!IsKnownKind(rawKind) || !IsFinite(mm) || !IsFinite(ap) || !IsFinite(exp))
                return false;

            targetId = id;
            kind = (ControlEffectKind)rawKind;
            moveMult = ClampMultiplier(mm);
            animOrParam = ClampMultiplier(ap);
            expiryServerTime = exp;
            return true;
        }

        internal static bool EncodeClear(byte[] dst, ulong targetId, ControlEffectKind kind)
        {
            if (dst == null || dst.Length < ClearPayloadBytes || !IsKnownKind((byte)kind))
                return false;
            Span<byte> b = new Span<byte>(dst, 0, ClearPayloadBytes);
            BinaryPrimitives.WriteUInt64LittleEndian(b, targetId);
            b[8] = (byte)kind;
            return true;
        }

        internal static bool TryDecodeClear(byte[] src, int length, out ulong targetId, out ControlEffectKind kind)
        {
            targetId = 0UL;
            kind = default;
            if (src == null || length != ClearPayloadBytes || src.Length < ClearPayloadBytes)
                return false;
            ReadOnlySpan<byte> b = new ReadOnlySpan<byte>(src, 0, ClearPayloadBytes);
            ulong id = BinaryPrimitives.ReadUInt64LittleEndian(b);
            byte rawKind = b[8];
            if (!IsKnownKind(rawKind))
                return false;
            targetId = id;
            kind = (ControlEffectKind)rawKind;
            return true;
        }
    }

    /// <summary>
    /// Multi-channel crowd-control table keyed by target id (enemy NetworkObjectId or player actualClientId).
    /// Combines active non-expired channels via minimum multiplier so overlapping effects compose cleanly.
    /// </summary>
    internal sealed class MultiChannelControlTable
    {
        private sealed class Record
        {
            public readonly ControlEffectSlot[] Slots = new ControlEffectSlot[ControlRules.KindCount];
            public readonly bool[] Active = new bool[ControlRules.KindCount];
            public ControlSpeedMemory Speed;
            public float CapturedAnimSpeed;
            public bool AnimCaptured;
            public bool WasFrozen;
            public bool HasHold;
            public float HoldX, HoldY, HoldZ;
        }

        private readonly Dictionary<ulong, Record> _records = new Dictionary<ulong, Record>();

        internal int Count => _records.Count;

        internal bool Apply(ulong id, ControlEffectKind kind, float moveMult, float animMult, float expiry, float now)
        {
            if (!ControlRules.IsFinite(expiry) || !ControlRules.IsFinite(now) || !(expiry > now))
                return false;

            float clampedExpiry = Math.Min(expiry, now + ControlRules.MaxDurationSeconds + ControlRules.ExpiryLeewaySeconds);
            if (!_records.TryGetValue(id, out Record rec))
            {
                rec = new Record();
                _records[id] = rec;
            }

            int idx = (int)kind;
            if (rec.Active[idx] && clampedExpiry <= rec.Slots[idx].ExpiryServerTime)
            {
                rec.Slots[idx].MoveMultiplier = Math.Min(rec.Slots[idx].MoveMultiplier, ControlRules.ClampMultiplier(moveMult));
                rec.Slots[idx].AnimMultiplier = Math.Min(rec.Slots[idx].AnimMultiplier, ControlRules.ClampMultiplier(animMult));
                return true;
            }

            rec.Active[idx] = true;
            rec.Slots[idx] = new ControlEffectSlot
            {
                MoveMultiplier = ControlRules.ClampMultiplier(moveMult),
                AnimMultiplier = ControlRules.ClampMultiplier(animMult),
                ExpiryServerTime = clampedExpiry,
            };
            return true;
        }

        internal bool ClearKind(ulong id, ControlEffectKind kind)
        {
            if (!_records.TryGetValue(id, out Record rec))
                return false;
            int idx = (int)kind;
            if (!rec.Active[idx])
                return false;
            rec.Active[idx] = false;
            rec.Slots[idx] = default;
            return true;
        }

        internal bool HasActive(ulong id, ControlEffectKind kind, float now)
        {
            if (!_records.TryGetValue(id, out Record rec))
                return false;
            int idx = (int)kind;
            return rec.Active[idx] && now < rec.Slots[idx].ExpiryServerTime;
        }

        /// <summary>The second float of an active <paramref name="kind"/> channel: its anim multiplier,
        /// or for a player's Net Snare the encoded break time.</summary>
        internal bool TryGetParam(ulong id, ControlEffectKind kind, out float param)
        {
            param = 1f;
            if (!_records.TryGetValue(id, out Record rec) || !rec.Active[(int)kind])
                return false;
            param = rec.Slots[(int)kind].AnimMultiplier;
            return true;
        }

        /// <summary>Evaluates combined move &amp; anim multipliers for <paramref name="id"/> at <paramref name="now"/>,
        /// expiring stale channels. Returns true when at least one channel remains active.</summary>
        internal bool Evaluate(
            ulong id, float now,
            out float moveMult, out float animMult,
            out bool frozen, out bool netted, out bool onIce)
        {
            moveMult = 1f;
            animMult = 1f;
            frozen = false;
            netted = false;
            onIce = false;

            if (!_records.TryGetValue(id, out Record rec))
                return false;

            bool any = false;
            for (int i = 0; i < ControlRules.KindCount; i++)
            {
                if (!rec.Active[i])
                    continue;
                if (!(now < rec.Slots[i].ExpiryServerTime))
                {
                    rec.Active[i] = false;
                    rec.Slots[i] = default;
                    continue;
                }

                any = true;
                if (rec.Slots[i].MoveMultiplier < moveMult)
                    moveMult = rec.Slots[i].MoveMultiplier;
                if (rec.Slots[i].AnimMultiplier < animMult)
                    animMult = rec.Slots[i].AnimMultiplier;

                var kind = (ControlEffectKind)i;
                if (kind == ControlEffectKind.CryoFreeze) frozen = true;
                else if (kind == ControlEffectKind.NetSnare) netted = true;
                else if (kind == ControlEffectKind.IcePatch) onIce = true;
            }

            return any;
        }

        internal bool TryGetSpeedMemory(ulong id, out ControlSpeedMemory mem)
        {
            if (_records.TryGetValue(id, out Record rec))
            {
                mem = rec.Speed;
                return true;
            }
            mem = default;
            return false;
        }

        internal void SetSpeedMemory(ulong id, ControlSpeedMemory mem)
        {
            if (_records.TryGetValue(id, out Record rec))
                rec.Speed = mem;
        }

        internal bool TryGetAnimCapture(ulong id, out bool captured, out float originalSpeed)
        {
            if (_records.TryGetValue(id, out Record rec))
            {
                captured = rec.AnimCaptured;
                originalSpeed = rec.CapturedAnimSpeed;
                return true;
            }
            captured = false;
            originalSpeed = 1f;
            return false;
        }

        internal void SetAnimCapture(ulong id, bool captured, float originalSpeed)
        {
            if (_records.TryGetValue(id, out Record rec))
            {
                rec.AnimCaptured = captured;
                rec.CapturedAnimSpeed = originalSpeed;
            }
        }

        internal bool GetWasFrozen(ulong id) => _records.TryGetValue(id, out Record rec) && rec.WasFrozen;

        internal void SetWasFrozen(ulong id, bool value)
        {
            if (_records.TryGetValue(id, out Record rec))
                rec.WasFrozen = value;
        }

        /// <summary>The owner-side pin's anchor for <paramref name="id"/>, if one is set.</summary>
        internal bool TryGetHold(ulong id, out float x, out float y, out float z)
        {
            if (_records.TryGetValue(id, out Record rec) && rec.HasHold)
            {
                x = rec.HoldX;
                y = rec.HoldY;
                z = rec.HoldZ;
                return true;
            }
            x = y = z = 0f;
            return false;
        }

        internal void SetHold(ulong id, float x, float y, float z)
        {
            if (!_records.TryGetValue(id, out Record rec))
                return;
            rec.HasHold = true;
            rec.HoldX = x;
            rec.HoldY = y;
            rec.HoldZ = z;
        }

        internal void ClearHold(ulong id)
        {
            if (_records.TryGetValue(id, out Record rec))
                rec.HasHold = false;
        }

        internal void CopyIdsTo(List<ulong> buffer)
        {
            buffer.Clear();
            foreach (ulong id in _records.Keys)
                buffer.Add(id);
        }

        internal void Remove(ulong id) => _records.Remove(id);

        internal void Clear() => _records.Clear();
    }
}
