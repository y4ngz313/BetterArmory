namespace Y4NGZUpgrades
{
    /// <summary>
    /// Names Y4NGZUpgrades and Better Armory both spell the same way. Released builds and existing
    /// saves already use every one of them, so none of them ever changes.
    /// </summary>
    internal static class SaveIdentityNames
    {
        /// <summary>
        /// The request of Y4NGZUpgrades' unversioned host-save channel: a client asks the host for its
        /// save identity. Better Armory answers and asks on this channel only while Y4NGZUpgrades is
        /// absent.
        /// </summary>
        internal const string HostSaveRequestMessage = "Y4NGZHostSave.RequestServerRpc";

        /// <summary>The host's reply on the same channel: its save identity, or empty when it has none yet.</summary>
        internal const string HostSaveIdentityMessage = "Y4NGZHostSave.IdentityClientRpc";

        /// <summary>The ES3 key that holds a save's identity GUID inside the vanilla save file.</summary>
        internal const string Es3IdentityKey = "Y4NGZUpgrades_SaveIdentity";

        /// <summary>A client's key for a host's save is <c>HOST#&lt;identity&gt;</c>.</summary>
        internal const string HostKeyPrefix = "HOST#";
    }
}
