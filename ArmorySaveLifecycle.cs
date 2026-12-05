using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;
using Y4NGZUpgrades;
using Y4NGZUpgrades.Weapons;

namespace BetterArmory
{
    /// <summary>
    /// What happens to reserve files when a save goes away, in
    /// <see cref="ArmorySaveMode.Standalone"/>. With Y4NGZUpgrades installed its own
    /// lifecycle raises <c>SaveIdentityApi.SaveKeyDeleted</c> for the same moments and nothing here
    /// deletes anything.
    ///
    /// Mirrors Y4NGZUpgrades' <c>SaveDeletionPatches</c>, its <c>ResetSavePatch</c> and
    /// <c>SaveDataLifecycle</c>: a vanilla save deletion and a crew wipe delete the reserve for the
    /// save's key and for its bare slot name, and startup prunes reserve files whose save is gone.
    /// Every deletion goes through <see cref="AmmoReserve.DeleteForKey"/>, and only managed keys
    /// (<c>LCSaveFileN#&lt;guid&gt;</c> or a bare <c>LCSaveFileN</c>) are ever deleted, so a
    /// <c>HOST#</c> reserve never is.
    ///
    /// Plain static decisions only; the Harmony hooks that call them are in
    /// <see cref="ArmorySaveLifecyclePatches"/> and <see cref="ArmoryHostSaveIdentityPatch"/>.
    /// </summary>
    internal static class ArmorySaveLifecycle
    {
        private const string ReserveDirectoryName = "Y4NGZAmmoReserve";

        /// <summary>The vanilla save file a <c>DeleteFileButton.fileToDelete</c> index names.</summary>
        internal static string SaveFileNameForDeleteIndex(int fileToDelete)
        {
            switch (fileToDelete)
            {
                case 0: return "LCSaveFile1";
                case 1: return "LCSaveFile2";
                case 2: return "LCSaveFile3";
                default: return null;
            }
        }

        /// <summary>
        /// Before a vanilla save deletion: the slot's file name and, when the file still carries an
        /// identity, its key. False for an index that names no managed slot.
        /// </summary>
        internal static bool TryCaptureDeletedSave(int fileToDelete, out string saveFileName, out string key)
        {
            key = null;
            saveFileName = SaveFileNameForDeleteIndex(fileToDelete);
            if (saveFileName == null)
                return false;

            if (!ArmorySaveIdentity.TryGetExistingForSaveFile(saveFileName, out key))
                key = null;
            return true;
        }

        /// <summary>
        /// After a vanilla save deletion: forget cached identities, then delete the reserve for the
        /// captured key and its bare slot name, but only when the file is provably gone. Returns the
        /// number of reserve files removed.
        /// </summary>
        internal static int AfterSaveFileDeleted(string saveFileName, string key)
        {
            ArmorySaveIdentity.InvalidateCache();

            if (string.IsNullOrWhiteSpace(saveFileName)
                || string.IsNullOrWhiteSpace(key)
                || !ArmorySaveIdentity.TrySaveFileExists(saveFileName, out bool exists)
                || exists)
            {
                return 0;
            }

            return DeleteSaves(new[] { key }, "manual vanilla save deletion");
        }

        /// <summary>
        /// Before <c>GameNetworkManager.ResetSavedGameValues</c>: the live key, read without minting
        /// an identity, and only on the host.
        /// </summary>
        internal static string CaptureSavedValuesReset(bool isHostingGame)
        {
            return isHostingGame && ArmorySaveIdentity.TryGetCurrentExistingOrSlot(out string key)
                ? key
                : null;
        }

        /// <summary>
        /// After <c>ResetSavedGameValues</c> (a crew wipe): forget cached identities and delete the
        /// reserve for the captured key and its bare slot name. Returns the files removed.
        /// </summary>
        internal static int AfterSavedValuesReset(string key)
        {
            ArmorySaveIdentity.InvalidateCache();

            if (string.IsNullOrWhiteSpace(key))
                return 0;

            return DeleteSaves(new[] { key }, "vanilla save-value reset");
        }

        /// <summary>
        /// Startup: delete every reserve file whose vanilla save no longer exists or now carries a
        /// different identity, as <see cref="SaveIdentityCleanupPolicy"/> decides (it keeps
        /// anything it cannot prove orphaned). Never throws. Returns the files removed.
        /// </summary>
        internal static int ReconcileOrphans()
        {
            try
            {
                List<string> candidates = CollectReserveKeys();
                if (candidates.Count == 0)
                    return 0;

                SaveSlotSnapshot[] snapshots = ArmorySaveIdentity.ReadManagedSlotSnapshots();
                IReadOnlyList<string> orphans =
                    SaveIdentityCleanupPolicy.FindOrphans(candidates, snapshots);
                if (orphans.Count == 0)
                    return 0;

                return DeleteSaves(orphans, "startup orphan reconciliation");
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning(
                    $"[BetterArmory] Reserve orphan reconciliation skipped safely: {ex.Message}");
                return 0;
            }
        }

        /// <summary>
        /// Deletes the reserve for each managed key and, for an identity key, its bare slot name too
        /// (a never-loaded save still carries its pre-identity file under that name). Anything that
        /// is not a managed key, <c>HOST#</c> keys included, is skipped. Logs one summary line and
        /// returns the files removed.
        /// </summary>
        internal static int DeleteSaves(IEnumerable<string> keys, string reason)
        {
            string[] validKeys = (keys ?? Enumerable.Empty<string>())
                .Where(key => SaveIdentityCleanupPolicy.TryGetManagedSlotName(key, out _))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (validKeys.Length == 0)
                return 0;

            int removed = 0;
            for (int i = 0; i < validKeys.Length; i++)
            {
                string key = validKeys[i];
                if (AmmoReserve.DeleteForKey(key))
                    removed++;

                if (!SaveIdentityCleanupPolicy.IsLegacyBareSlotKey(key)
                    && SaveIdentityCleanupPolicy.TryGetManagedSlotName(key, out string slot)
                    && AmmoReserve.DeleteForKey(slot))
                {
                    removed++;
                }
            }

            Plugin.Log?.LogInfo(
                $"[BetterArmory] Cleaned {validKeys.Length} save identity(s) after {reason}; " +
                $"removed {removed} reserve file(s).");
            return removed;
        }

        /// <summary>
        /// Session start (<c>StartOfRound.Awake</c>): no host key and fresh timers, and in
        /// Standalone no cached identity.
        /// </summary>
        internal static void OnSessionStart(bool standalone)
        {
            ArmoryHostSaveIdentity.Clear("session start");
            if (standalone)
                ArmorySaveIdentity.InvalidateCache();
        }

        /// <summary>
        /// Leaving a lobby (<c>GameNetworkManager.Disconnect</c>), in every mode. Clears the host
        /// scope; in Standalone promotes a pending identity into the file vanilla Disconnect has
        /// just saved before the reservation is dropped (otherwise the next boot mints a new GUID
        /// and the session's reserve becomes an orphan), then drops pending identities and the
        /// cache; finally ends the reserve session so nothing crosses into the next one.
        /// </summary>
        internal static void AfterDisconnect(bool standalone)
        {
            try
            {
                ArmoryHostSaveIdentity.Clear("disconnected");
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"[BetterArmory] Save identity AfterDisconnect: {e}");
            }
            finally
            {
                if (standalone)
                {
                    // Vanilla Disconnect has just saved: drop this frame's "file missing" so the
                    // promote below sees the file, whether or not the SaveGame postfix ran.
                    ArmorySaveIdentity.InvalidateCache();
                    try
                    {
                        ArmorySaveIdentity.TryGetCurrent(out _);
                    }
                    catch (Exception e)
                    {
                        Plugin.Log?.LogWarning(
                            $"[BetterArmory] Pending save identity could not be promoted: {e.Message}");
                    }

                    ArmorySaveIdentity.ClearPendingIdentities();
                    ArmorySaveIdentity.InvalidateCache();
                }

                try
                {
                    AmmoReserve.ResetSession();
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning($"[BetterArmory] ammo-reserve session reset failed: {e.Message}");
                }
            }
        }

        private static List<string> CollectReserveKeys()
        {
            var candidates = new List<string>();
            string directory = Path.Combine(Paths.ConfigPath, ReserveDirectoryName);
            if (!Directory.Exists(directory))
                return candidates;

            foreach (string path in Directory.GetFiles(directory, "*.json", SearchOption.TopDirectoryOnly))
            {
                string key = Path.GetFileNameWithoutExtension(path);
                if (!string.IsNullOrWhiteSpace(key))
                    candidates.Add(key);
            }

            return candidates;
        }
    }
}
