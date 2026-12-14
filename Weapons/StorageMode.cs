namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Where ammunition and throwables are kept: the <c>[Storage] Mode</c> key.
    /// <see cref="Reserve"/> banks every family in the per-player reserve; the others keep firearm
    /// ammunition, throwables or both as ordinary inventory items.</summary>
    internal enum StorageMode
    {
        Reserve,
        Firearms,
        Throwables,
        Both,
    }

    /// <summary>The storage mode's rules, Unity-free so the console checks run them.</summary>
    internal static class StorageModeRules
    {
        /// <summary>Whether a family lives in the inventory under <paramref name="mode"/>: firearm
        /// ammunition under Firearms and Both, throwables under Throwables and Both.</summary>
        internal static bool UsesInventory(StorageMode mode, bool throwable) =>
            throwable
                ? mode == StorageMode.Throwables || mode == StorageMode.Both
                : mode == StorageMode.Firearms || mode == StorageMode.Both;

        /// <summary>
        /// The mode a peer plays. A lobby client plays its host's mode only: before the host's value
        /// arrives, and with a host that sends none, it plays <see cref="StorageMode.Reserve"/>, so a
        /// client never keeps items the host would bank, or the reverse.
        /// </summary>
        internal static StorageMode InUse(StorageMode applied, bool lobbyClient, bool fromHost) =>
            lobbyClient && !fromHost ? StorageMode.Reserve : applied;

        /// <summary>Whether a reload hands the unspent rounds back before it loads. Ejected rounds
        /// cannot become an inventory item, so a dump-all weapon tops up while its family lives in
        /// the inventory.</summary>
        internal static bool ReloadDumpsUnspent(bool ejectsUnspent, bool inventory) => ejectsUnspent && !inventory;
    }
}
