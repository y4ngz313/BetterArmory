using System;
using HarmonyLib;

namespace BetterArmory
{
    /// <summary>
    /// Harmony hooks for <see cref="ArmorySaveLifecycle"/>; Standalone mode only (#820). With
    /// Y4NGZUpgrades installed it owns these moments and raises <c>SaveKeyDeleted</c> instead.
    /// </summary>
    internal static class ArmorySaveLifecyclePatches
    {
        /// <summary>A vanilla save file deleted from the main menu.</summary>
        [HarmonyPatch(typeof(DeleteFileButton), nameof(DeleteFileButton.DeleteFile))]
        internal static class SaveDeletionPatch
        {
            private sealed class DeleteState
            {
                internal string SaveFileName { get; }
                internal string SaveKey { get; }

                internal DeleteState(string saveFileName, string saveKey)
                {
                    SaveFileName = saveFileName;
                    SaveKey = saveKey;
                }
            }

            [HarmonyPrefix]
            private static void Prefix(DeleteFileButton __instance, out DeleteState __state)
            {
                __state = null;
                if (!ArmorySaveBridge.IsStandalone || __instance == null)
                    return;

                try
                {
                    if (ArmorySaveLifecycle.TryCaptureDeletedSave(
                            __instance.fileToDelete, out string saveFileName, out string key))
                    {
                        __state = new DeleteState(saveFileName, key);
                    }
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning($"[BetterArmory] Save deletion capture failed: {e.Message}");
                }
            }

            /// <summary>
            /// No <c>__runOriginal</c> check: the reserve goes only when the save file is provably
            /// gone, so a skipped delete keeps it and a mod that deletes the file itself still
            /// cleans up.
            /// </summary>
            [HarmonyPostfix]
            private static void Postfix(DeleteState __state)
            {
                if (!ArmorySaveBridge.IsStandalone || __state == null)
                    return;

                try
                {
                    ArmorySaveLifecycle.AfterSaveFileDeleted(__state.SaveFileName, __state.SaveKey);
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning($"[BetterArmory] Reserve cleanup after save deletion failed: {e.Message}");
                }
            }
        }

        /// <summary>A crew wipe: vanilla resets the hosted save's values.</summary>
        [HarmonyPatch(typeof(GameNetworkManager), nameof(GameNetworkManager.ResetSavedGameValues))]
        internal static class SavedValuesResetPatch
        {
            [HarmonyPrefix]
            private static void Prefix(GameNetworkManager __instance, out string __state)
            {
                __state = null;
                if (!ArmorySaveBridge.IsStandalone || __instance == null)
                    return;

                try
                {
                    __state = ArmorySaveLifecycle.CaptureSavedValuesReset(__instance.isHostingGame);
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning($"[BetterArmory] Save reset capture failed: {e.Message}");
                }
            }

            /// <summary>
            /// <paramref name="__runOriginal"/> is false when another mod's prefix skipped the reset:
            /// the crew keeps its progress, so its reserve stays too.
            /// </summary>
            [HarmonyPostfix]
            private static void Postfix(string __state, bool __runOriginal)
            {
                if (!ArmorySaveBridge.IsStandalone || !__runOriginal)
                    return;

                try
                {
                    ArmorySaveLifecycle.AfterSavedValuesReset(__state);
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning($"[BetterArmory] Reserve cleanup after save reset failed: {e.Message}");
                }
            }
        }

        /// <summary>
        /// Vanilla saved the game, which is what writes a freshly hosted slot's file. Forgetting the
        /// slot checks here lets the next read write the slot's pending identity into that file at
        /// once instead of up to a frame later, and retries a slot whose read failed; its warning is
        /// not repeated. Persisted keys stay cached: the save writes only vanilla's own keys. The
        /// original being skipped needs no check: an extra slot check is harmless.
        /// </summary>
        [HarmonyPatch(typeof(GameNetworkManager), nameof(GameNetworkManager.SaveGame))]
        internal static class SaveGamePatch
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                if (ArmorySaveBridge.IsStandalone)
                    ArmorySaveIdentity.ForgetSlotChecks();
            }
        }
    }
}
