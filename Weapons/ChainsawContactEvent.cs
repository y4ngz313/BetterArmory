using System;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>The host-classified contact carried by the one contact event (#765).</summary>
    internal enum ChainsawContactKind : byte { World = 0, Creature = 1, Player = 2, Damageable = 3 }

    /// <summary>A host damage-tick contact; every peer presents the decoded wire values (#765).</summary>
    internal struct ChainsawContactEvent
    {
        public ulong WeaponId;
        public ushort Tick;
        public byte HolderId;
        public ChainsawContactKind Kind;
        public ulong TargetId;
        public float PointX, PointY, PointZ;
        public float NormalX, NormalY, NormalZ;
        public float StrikeX, StrikeY, StrikeZ;
        public short SurfaceIndex;
        public byte Family, Flags, Material;
        public uint TintRgba;
        public byte BoneDepth;
        public ulong BonePathLo, BonePathHi;

        /// <summary>Read a root-first sibling index; levels outside the packed path give zero (#765).</summary>
        internal byte GetBone(int level)
        {
            if ((uint)level >= ChainsawContactWire.MaxBoneDepth)
                return 0;
            return level < 8 ? (byte)(BonePathLo >> (level * 8)) : (byte)(BonePathHi >> ((level - 8) * 8));
        }

        /// <summary>Replace one root-first sibling index without changing the path depth (#765).</summary>
        internal void SetBone(int level, byte index)
        {
            if ((uint)level >= ChainsawContactWire.MaxBoneDepth)
                return;
            int shift = (level & 7) * 8;
            ulong mask = 0xFFUL << shift;
            if (level < 8)
                BonePathLo = (BonePathLo & ~mask) | ((ulong)index << shift);
            else
                BonePathHi = (BonePathHi & ~mask) | ((ulong)index << shift);
        }
    }

    /// <summary>Allocation-free, little-endian contact codec shared by host and clients (#765).</summary>
    internal static class ChainsawContactWire
    {
        internal const string MessageName = "Y4NGZ_Chainsaw_ContactEvent_v1";
        internal const int FixedBytes = 54, MaxBoneDepth = 16, MaxBytes = 70;
        /// <summary><see cref="FlagReleased"/> (#765 W11-A): the host no longer touches the contact this
        /// event names (<see cref="ReleaseEvent"/>); <see cref="KnownFlags"/> is every flag this build reads.</summary>
        internal const byte NoHolder = 255, FlagMark = 1, FlagNewContact = 2, FlagReleased = 4, KnownFlags = 7;

        /// <summary>Write into caller storage, clipping the bone depth to 16; short storage returns
        /// zero without writing anything. Direction components use rounded snorm16 (#765).</summary>
        internal static int Write(byte[] buffer, in ChainsawContactEvent e)
        {
            int depth = Math.Min((int)e.BoneDepth, MaxBoneDepth);
            int length = FixedBytes + depth;
            if (buffer == null || buffer.Length < length)
                return 0;
            Put64(buffer, 0, e.WeaponId);
            Put16(buffer, 8, e.Tick);
            buffer[10] = e.HolderId;
            buffer[11] = (byte)e.Kind;
            Put64(buffer, 12, e.TargetId);
            PutFloat(buffer, 20, e.PointX);
            PutFloat(buffer, 24, e.PointY);
            PutFloat(buffer, 28, e.PointZ);
            PutSnorm(buffer, 32, e.NormalX);
            PutSnorm(buffer, 34, e.NormalY);
            PutSnorm(buffer, 36, e.NormalZ);
            PutSnorm(buffer, 38, e.StrikeX);
            PutSnorm(buffer, 40, e.StrikeY);
            PutSnorm(buffer, 42, e.StrikeZ);
            Put16(buffer, 44, unchecked((ushort)e.SurfaceIndex));
            buffer[46] = e.Family;
            buffer[47] = e.Flags;
            buffer[48] = e.Material;
            Put32(buffer, 49, e.TintRgba);
            buffer[53] = (byte)depth;
            for (int i = 0; i < depth; i++)
                buffer[FixedBytes + i] = e.GetBone(i);
            return length;
        }

        /// <summary>Reject malformed framing, kind or point; normalise directions and sanitize
        /// surface, family and flags before any peer presents the event (#765). A release
        /// (<see cref="IsRelease"/>, #765 W11-A) carries no point: its non-finite one is accepted and,
        /// like any release's, decoded as zero, so no consumer ever reads NaN.</summary>
        internal static bool TryRead(byte[] buffer, int length, int surfaceCount, out ChainsawContactEvent e)
        {
            e = default;
            if (buffer == null || length < FixedBytes || length > buffer.Length)
                return false;
            int depth = buffer[53];
            if (depth > MaxBoneDepth || length != FixedBytes + depth || buffer[11] > (byte)ChainsawContactKind.Damageable)
                return false;
            byte flags = (byte)(buffer[47] & KnownFlags);
            bool release = IsRelease(flags);
            float px = GetFloat(buffer, 20), py = GetFloat(buffer, 24), pz = GetFloat(buffer, 28);
            if (!release && (!ChainsawRules.IsFinite(px) || !ChainsawRules.IsFinite(py) || !ChainsawRules.IsFinite(pz)))
                return false;
            if (release)
                px = py = pz = 0f;

            e.WeaponId = Get64(buffer, 0);
            e.Tick = Get16(buffer, 8);
            e.HolderId = buffer[10];
            e.Kind = (ChainsawContactKind)buffer[11];
            e.TargetId = Get64(buffer, 12);
            e.PointX = px; e.PointY = py; e.PointZ = pz;
            e.NormalX = GetSnorm(buffer, 32);
            e.NormalY = GetSnorm(buffer, 34);
            e.NormalZ = GetSnorm(buffer, 36);
            double normalLength = Math.Sqrt((double)e.NormalX * e.NormalX
                + (double)e.NormalY * e.NormalY + (double)e.NormalZ * e.NormalZ);
            if (normalLength == 0.0)
                e.NormalY = 1f;
            else
            {
                e.NormalX = (float)(e.NormalX / normalLength);
                e.NormalY = (float)(e.NormalY / normalLength);
                e.NormalZ = (float)(e.NormalZ / normalLength);
            }
            e.StrikeX = GetSnorm(buffer, 38);
            e.StrikeY = GetSnorm(buffer, 40);
            e.StrikeZ = GetSnorm(buffer, 42);
            MeleeMarkRules.SanitizeStrike(ref e.StrikeX, ref e.StrikeY, ref e.StrikeZ);
            short surface = unchecked((short)Get16(buffer, 44));
            e.SurfaceIndex = surface >= 0 && surface < surfaceCount ? surface : ChainsawRules.NoWorldSurface;
            e.Family = ChainsawRules.IsWorldFamily(buffer[46]) ? buffer[46] : (byte)WeaponWorldImpactFamily.Default;
            e.Flags = flags;
            e.Material = buffer[48];
            e.TintRgba = Get32(buffer, 49);
            e.BoneDepth = (byte)depth;
            for (int i = 0; i < depth; i++)
                e.SetBone(i, buffer[FixedBytes + i]);
            return true;
        }

        /// <summary>Whether <paramref name="flags"/> mark a host release (#765 W11-A).</summary>
        internal static bool IsRelease(byte flags) => (flags & FlagReleased) != 0;

        /// <summary>
        /// The host's release of one closed contact record (#765 W11-A): only
        /// <see cref="FlagReleased"/>, the record's kind, target and holder slot, a NaN point, zero
        /// normal and strike, no surface, the Default family, no material, tint or bone. A
        /// pre-W11-A peer masks the unknown flag but rejects the non-finite point, so it drops the
        /// release (a rate-limited undecodable-payload log) instead of presenting it as a fresh
        /// contact, and keeps its holds; this build's reader accepts it
        /// (<see cref="TryRead"/>).
        /// </summary>
        internal static ChainsawContactEvent ReleaseEvent(
            ulong weaponId, ushort tick, byte holderId, ChainsawContactKind kind, ulong targetId) =>
            new ChainsawContactEvent
            {
                WeaponId = weaponId,
                Tick = tick,
                HolderId = holderId,
                Kind = kind,
                TargetId = targetId,
                PointX = float.NaN,
                PointY = float.NaN,
                PointZ = float.NaN,
                SurfaceIndex = ChainsawRules.NoWorldSurface,
                Family = (byte)WeaponWorldImpactFamily.Default,
                Flags = FlagReleased,
            };

        /// <summary>Creature classification wins over player, then other hittable; the world
        /// probe alone creates world events (#765).</summary>
        internal static bool ResolveKind(bool enemyResolved, bool playerResolved, bool hittableResolved, out ChainsawContactKind kind)
        {
            kind = enemyResolved ? ChainsawContactKind.Creature
                : playerResolved ? ChainsawContactKind.Player : ChainsawContactKind.Damageable;
            return enemyResolved || playerResolved || hittableResolved;
        }

        /// <summary>A cut-overlap collider is another damageable only through a hittable that is
        /// neither a creature's hitbox nor a player, with no creature or player above the collider,
        /// and not the saw's or the holder's own collider (#765).</summary>
        internal static bool IsDamageableCandidate(bool hasHittable, bool hittableIsEnemyHitbox, bool hittableIsPlayer,
            bool enemyInParents, bool playerInParents, bool ownOrHolderCollider) =>
            hasHittable && !hittableIsEnemyHitbox && !hittableIsPlayer
            && !enemyInParents && !playerInParents && !ownOrHolderCollider;

        /// <summary>Encode the deepest ancestor reachable in at most 16 byte-sized sibling
        /// indices. A wide sibling ends the path, never wraps it to another bone (#765).</summary>
        internal static int EncodeBonePath(int[] siblingIndicesRootFirst, int count, ref ChainsawContactEvent e)
        {
            e.BonePathLo = e.BonePathHi = 0;
            int depth = 0;
            int limit = siblingIndicesRootFirst == null ? 0 : Math.Min(Math.Min(count, siblingIndicesRootFirst.Length), MaxBoneDepth);
            while (depth < limit)
            {
                int index = siblingIndicesRootFirst[depth];
                if ((uint)index > byte.MaxValue)
                    break;
                e.SetBone(depth++, (byte)index);
            }
            e.BoneDepth = (byte)depth;
            return depth;
        }

        /// <summary>RGBA32 is r | g&lt;&lt;8 | b&lt;&lt;16 | a&lt;&lt;24; non-finite channels are zero (#765).</summary>
        internal static uint PackTint(float r, float g, float b, float a) =>
            TintByte(r) | ((uint)TintByte(g) << 8) | ((uint)TintByte(b) << 16) | ((uint)TintByte(a) << 24);

        /// <summary>Recover the four quantised tint channels in [0,1] (#765).</summary>
        internal static void UnpackTint(uint rgba, out float r, out float g, out float b, out float a)
        {
            r = (byte)rgba / 255f;
            g = (byte)(rgba >> 8) / 255f;
            b = (byte)(rgba >> 16) / 255f;
            a = (byte)(rgba >> 24) / 255f;
        }

        /// <summary>The holder's slot as the event carries it: 0..254 as itself, anything larger as
        /// <see cref="NoHolder"/> (#765).</summary>
        internal static byte HolderByte(ulong playerClientId) =>
            playerClientId < NoHolder ? (byte)playerClientId : NoHolder;

        /// <summary>A late event from a former holder or an unrepresentable holder never presents (#765).</summary>
        internal static bool IsCurrentHolder(byte eventHolder, bool weaponHeld, ulong heldByPlayerClientId) =>
            eventHolder != NoHolder && weaponHeld && eventHolder == HolderByte(heldByPlayerClientId);

        /// <summary>Literal contact names avoid allocation on the contact path (#765).</summary>
        internal static string KindLogName(ChainsawContactKind kind)
        {
            switch (kind)
            {
                case ChainsawContactKind.World: return "world";
                case ChainsawContactKind.Creature: return "creature";
                case ChainsawContactKind.Player: return "player";
                case ChainsawContactKind.Damageable: return "damageable";
                default: return "unknown";
            }
        }

        private static byte TintByte(float value) => !ChainsawRules.IsFinite(value) ? (byte)0
            : (byte)Math.Round(Math.Max(0f, Math.Min(1f, value)) * 255.0, MidpointRounding.AwayFromZero);

        private static void PutSnorm(byte[] buffer, int offset, float value)
        {
            short packed = !ChainsawRules.IsFinite(value) ? (short)0
                : (short)Math.Round(Math.Max(-1f, Math.Min(1f, value)) * 32767.0, MidpointRounding.AwayFromZero);
            Put16(buffer, offset, unchecked((ushort)packed));
        }

        private static float GetSnorm(byte[] buffer, int offset) => unchecked((short)Get16(buffer, offset)) / 32767f;
        private static void PutFloat(byte[] buffer, int offset, float value) => Put32(buffer, offset, unchecked((uint)BitConverter.SingleToInt32Bits(value)));
        private static float GetFloat(byte[] buffer, int offset) => BitConverter.Int32BitsToSingle(unchecked((int)Get32(buffer, offset)));
        private static void Put16(byte[] buffer, int offset, ushort value)
        {
            buffer[offset] = (byte)value;
            buffer[offset + 1] = (byte)(value >> 8);
        }
        private static ushort Get16(byte[] buffer, int offset) => (ushort)(buffer[offset] | buffer[offset + 1] << 8);
        private static void Put32(byte[] buffer, int offset, uint value)
        {
            for (int i = 0; i < 4; i++)
                buffer[offset + i] = (byte)(value >> (i * 8));
        }
        private static uint Get32(byte[] buffer, int offset) => (uint)(buffer[offset] | buffer[offset + 1] << 8
            | buffer[offset + 2] << 16 | buffer[offset + 3] << 24);
        private static void Put64(byte[] buffer, int offset, ulong value)
        {
            Put32(buffer, offset, (uint)value);
            Put32(buffer, offset + 4, (uint)(value >> 32));
        }
        private static ulong Get64(byte[] buffer, int offset) => Get32(buffer, offset) | ((ulong)Get32(buffer, offset + 4) << 32);
    }
}
