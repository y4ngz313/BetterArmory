using System;
using System.Collections;
using System.IO;
using UnityEngine;
using UnityEngine.Networking;
using Y4NGZUpgrades.Weapons;

namespace Y4NGZUpgrades.HUD
{
    /// <summary>
    /// Loose UI sound clips shipped under <c>WeaponAssets/UI/</c> (#543). Each is decoded once, on
    /// the persistent runner like the ammo pickup's grab sound, and stays null until it lands; a
    /// missing or broken file costs one warning and the HUD simply plays nothing.
    /// </summary>
    internal static class UiClipLoader
    {
        private const string SwapClipFileName = "Minimalist4.mp3";

        private static bool _swapLoadAttempted;

        /// <summary>The throwable widget's manual-swap sound; null until decoded or after a failure.</summary>
        internal static AudioClip SwapClip { get; private set; }

        /// <summary>Starts the one decode of <see cref="SwapClip"/>. Idempotent.</summary>
        internal static void EnsureSwapClipLoading()
        {
            if (_swapLoadAttempted || SwapClip != null)
                return;
            _swapLoadAttempted = true;

            try
            {
                string directory = WeaponAssetLoader.AssetDirectory();
                string path = string.IsNullOrWhiteSpace(directory)
                    ? null
                    : Path.Combine(directory, "UI", SwapClipFileName);
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    BetterArmory.Plugin.Log?.LogWarning(
                        $"[AmmoCounterHud] UI/{SwapClipFileName} is missing; throwable swaps are silent.");
                    return;
                }

                // The persistent runner, not the plugin: the plugin's GameObject may already be
                // destroyed, which would abandon the load silently (#277).
                if (Y4NGZPersistentRunner.Run(LoadSwapClip(path)) == null)
                    BetterArmory.Plugin.Log?.LogWarning("[AmmoCounterHud] Could not start the swap sound load; throwable swaps are silent.");
            }
            catch (Exception e)
            {
                BetterArmory.Plugin.Log?.LogWarning($"[AmmoCounterHud] Swap sound load could not start; throwable swaps are silent: {e.Message}");
            }
        }

        private static IEnumerator LoadSwapClip(string path)
        {
            UnityWebRequest request = null;
            UnityWebRequestAsyncOperation operation = null;
            try
            {
                request = UnityWebRequestMultimedia.GetAudioClip(new Uri(path).AbsoluteUri, AudioType.MPEG);
                operation = request.SendWebRequest();
            }
            catch (Exception e)
            {
                request?.Dispose();
                BetterArmory.Plugin.Log?.LogWarning($"[AmmoCounterHud] Swap sound request failed to start; throwable swaps are silent: {e.Message}");
                yield break;
            }

            yield return operation;

            try
            {
                if (request.result != UnityWebRequest.Result.Success)
                {
                    BetterArmory.Plugin.Log?.LogWarning($"[AmmoCounterHud] Swap sound failed to load; throwable swaps are silent: {request.error}");
                    yield break;
                }

                AudioClip clip = DownloadHandlerAudioClip.GetContent(request);
                if (clip == null)
                {
                    BetterArmory.Plugin.Log?.LogWarning("[AmmoCounterHud] Swap sound decoded as null; throwable swaps are silent.");
                    yield break;
                }

                clip.name = "Y4NGZ_ThrowableSwap";
                clip.hideFlags = HideFlags.HideAndDontSave;
                SwapClip = clip;
            }
            catch (Exception e)
            {
                BetterArmory.Plugin.Log?.LogWarning($"[AmmoCounterHud] Swap sound processing failed; throwable swaps are silent: {e.Message}");
            }
            finally
            {
                request?.Dispose();
            }
        }
    }
}
