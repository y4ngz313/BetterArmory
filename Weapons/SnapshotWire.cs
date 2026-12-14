using System.Buffers.Binary;
using System.Collections.Generic;

namespace Y4NGZUpgrades.Weapons
{
    internal delegate bool SnapshotRecordEncoder<T>(byte[] destination, int offset, in T record);

    /// <summary>
    /// The late-join snapshot payload of the Road Flare, Cryo Grenade and charred-corpse channels: a
    /// little-endian <c>ushort</c> count, then that many fixed-size records. Pure BCL, so the rules
    /// checks run it offline.
    /// </summary>
    internal static class SnapshotWire
    {
        /// <summary>The host answers one snapshot request per client per this many seconds.</summary>
        internal const float RequestIntervalSeconds = 2f;

        internal static int BufferBytes(int maxRecords, int recordBytes) => sizeof(ushort) + maxRecords * recordBytes;

        /// <summary>
        /// Encodes up to <paramref name="maxRecords"/> of <paramref name="records"/> into
        /// <paramref name="destination"/> and writes the count of those that encoded, so a record that
        /// fails to encode is left out instead of voiding the whole snapshot. Returns the payload
        /// length; <c>sizeof(ushort)</c> means nothing encoded.
        /// </summary>
        internal static int Pack<T>(
            IReadOnlyList<T> records, int maxRecords, int recordBytes, byte[] destination, SnapshotRecordEncoder<T> encode)
        {
            int count = 0;
            int offset = sizeof(ushort);
            for (int i = 0; i < records.Count && count < maxRecords && offset + recordBytes <= destination.Length; i++)
            {
                T record = records[i];
                if (!encode(destination, offset, in record))
                    continue;
                count++;
                offset += recordBytes;
            }

            BinaryPrimitives.WriteUInt16LittleEndian(destination, (ushort)count);
            return offset;
        }
    }

    /// <summary>
    /// Host side: one snapshot answer per client per <see cref="SnapshotWire.RequestIntervalSeconds"/>,
    /// so a client cannot make the host encode and send its whole snapshot every frame.
    /// </summary>
    internal sealed class SnapshotRequestGate
    {
        private readonly Dictionary<ulong, float> _nextAllowedAt = new Dictionary<ulong, float>();

        internal bool TryAccept(ulong clientId, float now)
        {
            if (_nextAllowedAt.TryGetValue(clientId, out float next) && now < next)
                return false;
            _nextAllowedAt[clientId] = now + SnapshotWire.RequestIntervalSeconds;
            return true;
        }

        internal void Clear() => _nextAllowedAt.Clear();
    }
}
