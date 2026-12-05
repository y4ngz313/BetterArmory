using System;
using System.Collections.Generic;
using System.Reflection;
using Unity.Netcode;
using UnityEngine;
using Y4NGZUpgrades;

namespace BetterArmory
{
    /// <summary>
    /// Better Armory's own save identity, used only in <see cref="ArmorySaveMode.Standalone"/>
    /// (Y4NGZUpgrades not installed). With Y4NGZUpgrades installed its <c>SaveIdentityApi</c>
    /// is the only key authority and nothing here runs.
    ///
    /// Mirrors Y4NGZUpgrades' <c>SaveKey</c> exactly, so the two produce the same key for the same
    /// save and a player can add or remove Y4NGZUpgrades without losing reserve files: the identity
    /// is a <see cref="Guid"/> "N" string stored under the ES3 key
    /// <see cref="SaveIdentityNames.Es3IdentityKey"/> in the vanilla save file
    /// (<c>LCSaveFile1/2/3</c>), and the key is
    /// <c>saveFileName + "#" + identity</c>. A freshly hosted slot whose file vanilla has not written
    /// yet gets a pending identity in memory, persisted with the same GUID once the file exists.
    /// A client joined to a remote host uses <c>HOST#&lt;hostGuid&gt;</c> from
    /// <see cref="ArmoryHostSaveIdentity"/> and never touches its own identity.
    ///
    /// ES3 is bound by reflection, as in Y4NGZUpgrades.
    ///
    /// <b>Identity cache.</b> <c>AmmoReserve</c> resolves a key on every read, and the
    /// HUD reads several times per frame, so an uncached resolve would read and parse the vanilla
    /// save file several times per frame. The finished key is cached per save-file name, but only
    /// after a <see cref="IdentityReadStatus.PresentWithIdentity"/> read or a successful persist;
    /// a pending identity is never cached as persisted. A slot without a persisted key keeps what
    /// its last read learned in <see cref="SlotChecks"/>: a missing file is checked again at most
    /// once per frame (<c>Time.frameCount</c>) and its pending key is built once; a slot whose read
    /// or identity write threw is tried again only after <see cref="FailedRetrySeconds"/>.
    /// <see cref="InvalidateCache"/> forgets all of it, and which warnings were logged, at session
    /// start, at disconnect, after a save-file deletion and after a vanilla save-value reset. After
    /// every vanilla <c>SaveGame</c>, <see cref="ForgetSlotChecks"/> forgets only the slot checks,
    /// so a fresh slot's pending identity is still written at the first read after vanilla saves
    /// its file and a failed slot is retried at once, warning once per session. Persisted keys stay
    /// cached across a save: vanilla's <c>SaveGame</c> writes only its own keys, never the identity
    /// key, and re-reading the file it just wrote could find it locked.
    /// </summary>
    internal static class ArmorySaveIdentity
    {
        /// <summary>How long a slot whose read or identity write threw is left alone, in
        /// <c>Time.unscaledTime</c> seconds, unless an invalidation comes first.</summary>
        internal const float FailedRetrySeconds = 5f;

        private static readonly string[] ManagedSaveFiles =
        {
            "LCSaveFile1",
            "LCSaveFile2",
            "LCSaveFile3"
        };

        private static readonly PendingSaveIdentityStore PendingIdentities =
            new PendingSaveIdentityStore();

        /// <summary>Save-file name to its finished, persisted key.</summary>
        private static readonly Dictionary<string, string> CachedKeys =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Save-file name to what the last read learned about a slot that has no
        /// persisted key yet. A slot in <see cref="CachedKeys"/> is never here.</summary>
        private static readonly Dictionary<string, SlotCheck> SlotChecks =
            new Dictionary<string, SlotCheck>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Warnings already logged since the last <see cref="InvalidateCache"/>; a vanilla
        /// <c>SaveGame</c> keeps them.</summary>
        private static readonly HashSet<string> WarnedOnce = new HashSet<string>(StringComparer.Ordinal);

        private static Type _es3Type;

        /// <summary><c>ES3.FileExists(string)</c>, bound once: the per-frame file check passes no
        /// argument array and boxes no result.</summary>
        private static Func<string, bool> _es3FileExists;

        private static MethodInfo _es3KeyExists;
        private static MethodInfo _es3LoadWithDefault;
        private static MethodInfo _es3SaveObject;

        internal enum IdentityReadStatus
        {
            Unknown,
            MissingFile,
            PresentWithoutIdentity,
            PresentWithIdentity
        }

        /// <summary>Write-side key: creates a save identity when the slot exists without one.</summary>
        internal static bool TryGetCurrent(out string key)
        {
            return TryGetCurrentInternal(out key, allowSlotFallback: false, createIdentity: true);
        }

        /// <summary>Write-side key with the selected slot as the save name when no name is set.</summary>
        internal static bool TryGetCurrentOrSlot(out string key)
        {
            return TryGetCurrentInternal(out key, allowSlotFallback: true, createIdentity: true);
        }

        /// <summary>Read-side key: never mints a save identity.</summary>
        internal static bool TryGetCurrentExistingOrSlot(out string key)
        {
            return TryGetCurrentInternal(out key, allowSlotFallback: true, createIdentity: false);
        }

        internal static void ClearPendingIdentities()
        {
            PendingIdentities.Clear();
            // Their pending keys name identities that are gone now.
            SlotChecks.Clear();
        }

        /// <summary>Forget every cached key and slot check, and which warnings were logged; the next
        /// resolve reads the save files again, including a slot whose read failed.</summary>
        internal static void InvalidateCache()
        {
            CachedKeys.Clear();
            SlotChecks.Clear();
            WarnedOnce.Clear();
        }

        /// <summary>
        /// For after a vanilla <c>SaveGame</c>: forgets only the slot checks (a fresh slot's "file
        /// missing" and a failed slot), keeping persisted keys and the warnings already logged.
        /// </summary>
        internal static void ForgetSlotChecks()
        {
            SlotChecks.Clear();
        }

        /// <summary>Whether ES3's four static methods bound. Standalone mode requires it.</summary>
        internal static bool IsEs3Available()
        {
            return ResolveEs3();
        }

        internal static bool TryGetExistingForSaveFile(string saveFileName, out string key)
        {
            key = null;
            if (ReadSaveIdentity(saveFileName, out string identity) != IdentityReadStatus.PresentWithIdentity)
                return false;

            key = BuildKey(saveFileName, identity);
            return true;
        }

        internal static bool TrySaveFileExists(string saveFileName, out bool exists)
        {
            exists = false;
            if (string.IsNullOrWhiteSpace(saveFileName) || !ResolveEs3())
                return false;

            try
            {
                exists = _es3FileExists(saveFileName.Trim());
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning(
                    $"[BetterArmory] Could not test save file '{saveFileName}': {UnwrapMessage(ex)}");
                return false;
            }
        }

        internal static SaveSlotSnapshot[] ReadManagedSlotSnapshots()
        {
            var snapshots = new SaveSlotSnapshot[ManagedSaveFiles.Length];
            for (int i = 0; i < ManagedSaveFiles.Length; i++)
            {
                string saveFileName = ManagedSaveFiles[i];
                IdentityReadStatus status = ReadSaveIdentity(saveFileName, out string identity);
                switch (status)
                {
                    case IdentityReadStatus.MissingFile:
                        snapshots[i] = new SaveSlotSnapshot(
                            saveFileName,
                            statusKnown: true,
                            fileExists: false,
                            liveKey: null);
                        break;
                    case IdentityReadStatus.PresentWithoutIdentity:
                        snapshots[i] = new SaveSlotSnapshot(
                            saveFileName,
                            statusKnown: true,
                            fileExists: true,
                            liveKey: null);
                        break;
                    case IdentityReadStatus.PresentWithIdentity:
                        snapshots[i] = new SaveSlotSnapshot(
                            saveFileName,
                            statusKnown: true,
                            fileExists: true,
                            liveKey: BuildKey(saveFileName, identity));
                        break;
                    default:
                        snapshots[i] = new SaveSlotSnapshot(
                            saveFileName,
                            statusKnown: false,
                            fileExists: false,
                            liveKey: null);
                        break;
                }
            }
            return snapshots;
        }

        private static bool TryGetCurrentInternal(
            out string key,
            bool allowSlotFallback,
            bool createIdentity)
        {
            key = null;

            // Joined to a remote host: persist under the HOST's identity, never the local one.
            // Pending means the host identity has not arrived yet - report "no save" so nothing is
            // read from or written to this client's own identity-keyed state in the meantime.
            switch (ArmoryHostSaveIdentity.Resolve(out string hostKey))
            {
                case ArmoryHostSaveScope.UseHostKey:
                    key = hostKey;
                    return true;
                case ArmoryHostSaveScope.Pending:
                    return false;
            }

            if (!TryGetBaseSaveFileName(out string baseName, allowSlotFallback))
                return false;

            if (CachedKeys.TryGetValue(baseName, out string cached))
            {
                key = cached;
                return true;
            }

            SlotChecks.TryGetValue(baseName, out SlotCheck check);
            if (check != null && Time.unscaledTime < check.FailedUntil)
                return false;

            // Found missing earlier this frame: answer from that, so a fresh slot's many reads per
            // frame cost one ES3 file check per frame.
            string identity = null;
            IdentityReadStatus status;
            int frame = Time.frameCount;
            if (check != null && check.MissingFrame == frame)
            {
                status = IdentityReadStatus.MissingFile;
            }
            else
            {
                status = ReadSaveIdentity(baseName, out identity);
                switch (status)
                {
                    case IdentityReadStatus.PresentWithIdentity:
                        PendingIdentities.MarkPersisted(baseName);
                        SlotChecks.Remove(baseName);
                        key = CacheKey(baseName, identity);
                        return true;
                    case IdentityReadStatus.MissingFile:
                        check = check ?? GetOrAddSlotCheck(baseName);
                        check.MissingFrame = frame;
                        break;
                    case IdentityReadStatus.PresentWithoutIdentity:
                        if (check != null)
                            check.MissingFrame = SlotCheck.NotMissing;
                        break;
                    default:
                        // The save cannot be read (warned once). Tried again after
                        // FailedRetrySeconds or an invalidation, not on every reserve read.
                        MarkFailed(baseName);
                        return false;
                }
            }

            if (!createIdentity)
                return false;

            // A newly hosted slot has an authoritative runtime session before vanilla writes its
            // ES3 file. Reserve a stable identity for that narrow window without forcing the broad
            // vanilla SaveGame path or allowing stale menu state to resurrect a deleted slot.
            // Never cached as persisted: the file does not exist yet, so nothing is persisted.
            if (status == IdentityReadStatus.MissingFile && IsActiveAuthoritativeSession())
            {
                if (check.PendingKey == null)
                {
                    if (!PendingIdentities.TryGet(baseName, out identity))
                    {
                        if (!PendingIdentities.TryGetOrCreate(baseName, out identity))
                            return false;

                        Plugin.Log?.LogInfo(
                            $"[BetterArmory] Reserved pending save identity for active fresh save '{baseName}': {identity}");
                    }

                    check.PendingKey = BuildKey(baseName, identity);
                }

                key = check.PendingKey;
                return true;
            }

            // Never create a vanilla save merely because stale runtime state still names its slot.
            if (status != IdentityReadStatus.PresentWithoutIdentity)
                return false;

            // Vanilla has now materialized a file that was pending earlier in this host session.
            // Persist the exact reserved identity so the reserve already written under it stays
            // attached to the save after disconnect/reload.
            if (PendingIdentities.TryGet(baseName, out string pendingIdentity))
            {
                if (!TryPersistSaveIdentity(baseName, pendingIdentity, out identity))
                    return false;

                PendingIdentities.MarkPersisted(baseName);
                Plugin.Log?.LogInfo(
                    $"[BetterArmory] Persisted pending save identity for '{baseName}': {identity}");
            }
            else if (!TryCreateSaveIdentity(baseName, out identity))
            {
                return false;
            }

            SlotChecks.Remove(baseName);
            key = CacheKey(baseName, identity);
            return true;
        }

        private static SlotCheck GetOrAddSlotCheck(string saveFileName)
        {
            if (!SlotChecks.TryGetValue(saveFileName, out SlotCheck check))
            {
                check = new SlotCheck();
                SlotChecks[saveFileName] = check;
            }
            return check;
        }

        private static string CacheKey(string saveFileName, string identity)
        {
            string key = BuildKey(saveFileName, identity);
            CachedKeys[saveFileName.Trim()] = key;
            return key;
        }

        private static bool TryGetBaseSaveFileName(out string saveName, bool allowSlotFallback)
        {
            saveName = GameNetworkManager.Instance?.currentSaveFileName;
            if (!string.IsNullOrWhiteSpace(saveName))
            {
                saveName = saveName.Trim();
                return saveName.Length > 0;
            }

            if (!allowSlotFallback)
            {
                saveName = null;
                return false;
            }

            GameNetworkManager manager = GameNetworkManager.Instance;
            if (manager == null || manager.saveFileNum < 0 || manager.saveFileNum >= ManagedSaveFiles.Length)
            {
                saveName = null;
                return false;
            }

            saveName = ManagedSaveFiles[manager.saveFileNum];
            return true;
        }

        private static bool IsActiveAuthoritativeSession()
        {
            NetworkManager network = NetworkManager.Singleton;
            return network != null
                   && network.IsListening
                   && network.IsServer;
        }

        private static IdentityReadStatus ReadSaveIdentity(string saveFileName, out string identity)
        {
            identity = null;
            if (string.IsNullOrWhiteSpace(saveFileName) || !ResolveEs3())
                return IdentityReadStatus.Unknown;

            saveFileName = saveFileName.Trim();
            try
            {
                bool fileExists = _es3FileExists(saveFileName);
                if (!fileExists)
                    return IdentityReadStatus.MissingFile;

                bool keyExists = (bool)_es3KeyExists.Invoke(
                    null,
                    new object[] { SaveIdentityNames.Es3IdentityKey, saveFileName });
                if (!keyExists)
                    return IdentityReadStatus.PresentWithoutIdentity;

                object loaded = _es3LoadWithDefault.Invoke(
                    null,
                    new object[] { SaveIdentityNames.Es3IdentityKey, saveFileName, "" });
                identity = loaded as string ?? loaded?.ToString();
                if (string.IsNullOrWhiteSpace(identity))
                {
                    identity = null;
                    return IdentityReadStatus.PresentWithoutIdentity;
                }

                identity = identity.Trim();
                if (!Guid.TryParseExact(identity, "N", out _))
                {
                    if (LogGate.Once("BetterArmory.SaveIdentity.invalidIdentity:" + saveFileName, LogScope.Session))
                    {
                        Plugin.Log?.LogWarning(
                            $"[BetterArmory.SaveIdentity] Save '{saveFileName}' holds identity '{Shorten(identity)}', which is not a valid id; " +
                            "it is treated as missing and a new identity replaces it when this save's key is next resolved for writing, " +
                            "so its reserve ammo is keyed under the new id; check the save file for edits or another mod writing the same ES3 key.");
                    }

                    identity = null;
                    return IdentityReadStatus.PresentWithoutIdentity;
                }
                return IdentityReadStatus.PresentWithIdentity;
            }
            catch (Exception ex)
            {
                WarnOnce(
                    "read:" + saveFileName,
                    $"[BetterArmory] Save identity unavailable for '{saveFileName}': {UnwrapMessage(ex)}");
                identity = null;
                return IdentityReadStatus.Unknown;
            }
        }

        private static bool TryCreateSaveIdentity(string saveFileName, out string identity)
        {
            string candidate = Guid.NewGuid().ToString("N");
            if (!TryPersistSaveIdentity(saveFileName, candidate, out identity))
                return false;

            Plugin.Log?.LogInfo(
                $"[BetterArmory] Created save identity for '{saveFileName}': {identity}");
            return true;
        }

        private static bool TryPersistSaveIdentity(
            string saveFileName,
            string requestedIdentity,
            out string identity)
        {
            identity = requestedIdentity?.Trim();
            if (string.IsNullOrWhiteSpace(saveFileName)
                || !Guid.TryParseExact(identity, "N", out _))
            {
                identity = null;
                return false;
            }

            try
            {
                if (!ResolveEs3())
                {
                    identity = null;
                    return false;
                }

                // The caller only reaches this after confirming the file exists. Check once more
                // immediately before writing so a concurrent menu deletion cannot resurrect it.
                bool fileExists = _es3FileExists(saveFileName);
                if (!fileExists)
                {
                    identity = null;
                    return false;
                }

                _es3SaveObject.Invoke(
                    null,
                    new object[] { SaveIdentityNames.Es3IdentityKey, identity, saveFileName });
                return true;
            }
            catch (Exception ex)
            {
                WarnOnce(
                    "persist:" + saveFileName,
                    $"[BetterArmory] Could not persist save identity for '{saveFileName}': {UnwrapMessage(ex)}");
                // Like a failed read: no further ES3 write for this slot for a while.
                MarkFailed(saveFileName);
                identity = null;
                return false;
            }
        }

        private static void MarkFailed(string saveFileName)
        {
            SlotCheck check = GetOrAddSlotCheck(saveFileName);
            check.MissingFrame = SlotCheck.NotMissing;
            check.FailedUntil = Time.unscaledTime + FailedRetrySeconds;
        }

        private static string BuildKey(string saveFileName, string identity)
        {
            return saveFileName.Trim() + "#" + identity.Trim();
        }

        private static void WarnOnce(string key, string message)
        {
            if (WarnedOnce.Add(key))
                Plugin.Log?.LogWarning(message);
        }

        private static bool ResolveEs3()
        {
            if (_es3Type != null)
            {
                return _es3FileExists != null
                       && _es3KeyExists != null
                       && _es3LoadWithDefault != null
                       && _es3SaveObject != null;
            }

            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    _es3Type = assembly.GetType("ES3");
                    if (_es3Type != null)
                        break;
                }
                catch
                {
                    // Probing an unrelated assembly may throw; the scan moves on to the next one.
                }
            }

            // The game's copy of Easy Save 3 lives in Assembly-CSharp-firstpass. Naming it loads it
            // if nothing has yet, so the Standalone decision at startup cannot miss it.
            if (_es3Type == null)
            {
                try
                {
                    _es3Type = Type.GetType("ES3, Assembly-CSharp-firstpass", throwOnError: false);
                }
                catch (Exception ex)
                {
                    if (LogGate.Once("BetterArmory.SaveIdentity.es3Load", LogScope.Session))
                    {
                        Plugin.Log?.LogWarning(
                            $"[BetterArmory.SaveIdentity] Could not load the game's ES3 (Assembly-CSharp-firstpass): {ex.Message}; " +
                            "no save identity can be read or written, so reserve ammo will not be saved this session; check the game install.");
                    }
                }
            }

            if (_es3Type == null)
                return false;

            MethodInfo fileExists = _es3Type.GetMethod(
                "FileExists",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(string) },
                null);
            _es3FileExists = fileExists == null
                ? null
                : (Func<string, bool>)Delegate.CreateDelegate(
                    typeof(Func<string, bool>), fileExists, throwOnBindFailure: false);
            _es3KeyExists = _es3Type.GetMethod(
                "KeyExists",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(string), typeof(string) },
                null);
            _es3LoadWithDefault = _es3Type.GetMethod(
                "Load",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(string), typeof(string), typeof(object) },
                null);
            _es3SaveObject = _es3Type.GetMethod(
                "Save",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(string), typeof(object), typeof(string) },
                null);

            bool bound = _es3FileExists != null
                         && _es3KeyExists != null
                         && _es3LoadWithDefault != null
                         && _es3SaveObject != null;
            if (!bound && LogGate.Once("BetterArmory.SaveIdentity.es3Shape", LogScope.Session))
            {
                Plugin.Log?.LogWarning(
                    $"[BetterArmory.SaveIdentity] The game's ES3 type lacks {MissingEs3Members()}; no save identity can be read or written, " +
                    "so reserve ammo will not be saved this session; check the game version.");
            }

            return bound;
        }

        private static string UnwrapMessage(Exception exception)
        {
            return exception is TargetInvocationException invocation && invocation.InnerException != null
                ? invocation.InnerException.Message
                : exception.Message;
        }

        private static string MissingEs3Members()
        {
            var missing = new List<string>();
            if (_es3FileExists == null)
                missing.Add("FileExists(string)");
            if (_es3KeyExists == null)
                missing.Add("KeyExists(string,string)");
            if (_es3LoadWithDefault == null)
                missing.Add("Load(string,string,object)");
            if (_es3SaveObject == null)
                missing.Add("Save(string,object,string)");
            return string.Join(", ", missing);
        }

        private static string Shorten(string value)
        {
            return value.Length <= 40 ? value : value.Substring(0, 40) + "...";
        }

        /// <summary>One slot's last read, kept until <see cref="InvalidateCache"/>.</summary>
        private sealed class SlotCheck
        {
            internal const int NotMissing = int.MinValue;

            /// <summary><c>Time.frameCount</c> of the read that found the file missing, or
            /// <see cref="NotMissing"/>; a later frame checks the file again.</summary>
            internal int MissingFrame = NotMissing;

            /// <summary>While <c>Time.unscaledTime</c> is below this, the slot's read or identity
            /// write threw and no ES3 call is made; 0 when it has not failed.</summary>
            internal float FailedUntil;

            /// <summary>The key of this slot's pending identity, built once.</summary>
            internal string PendingKey;
        }
    }
}
