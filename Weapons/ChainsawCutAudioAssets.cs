using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Better Armory's independently shipped chainsaw cut loops. No assets load during type initialization.</summary>
    internal static class ChainsawCutAudioAssets
    {
        internal const string BundleFileName = "ba-chainsaw-cut-audio.armorybundle";
        private const float RetrySeconds = 5f;
        private static readonly Dictionary<string, ClipSlot> Clips = new Dictionary<string, ClipSlot>(StringComparer.Ordinal)
        {
            { "Chainsaw_CutWood", new ClipSlot() },
            { "Chainsaw_CutMetal", new ClipSlot() },
            { "Chainsaw_CutConcrete", new ClipSlot() },
            { "Chainsaw_CutFlesh", new ClipSlot() },
        };

        private static AssetBundle _bundle;
        private static float _nextBundleSearchAt;
        private static bool _bundleMissingLogged;

        /// <summary>
        /// Round-start warm-up (from <see cref="WeaponVfxPrewarm"/>): opens the bundle and
        /// loads and caches every cut clip through <see cref="Get"/>, and asks for the audio data of
        /// any clip whose data is not loaded yet, so the first cut's voice start does neither. Returns
        /// how many clips are cached. A failure here is the lazy path's own: the same one-time warnings
        /// and the same 5 s retry, so a voice start after that still loads what is missing.
        /// </summary>
        internal static int Prewarm()
        {
            int loaded = 0;
            foreach (KeyValuePair<string, ClipSlot> entry in Clips)
            {
                AudioClip clip = Get(entry.Key);
                if (clip == null)
                    continue;
                if (clip.loadState != AudioDataLoadState.Loaded)
                    clip.LoadAudioData();
                loaded++;
            }
            return loaded;
        }

        internal static AudioClip Get(string cue)
        {
            if (cue == null || !Clips.TryGetValue(cue, out ClipSlot slot))
                return null;
            if (slot.Clip != null)
                return slot.Clip;
            if (Time.unscaledTime < slot.NextSearchAt)
                return null;
            slot.NextSearchAt = Time.unscaledTime + RetrySeconds;

            AssetBundle bundle = GetOrLoadBundle();
            if (bundle == null)
                return null;
            try
            {
                slot.Clip = bundle.LoadAsset<AudioClip>(cue);
                if (slot.Clip == null)
                    WarnClipOnce(slot, cue, "is missing");
            }
            catch (Exception e)
            {
                WarnClipOnce(slot, cue, "load threw: " + e.Message);
            }
            return slot.Clip;
        }

        private static AssetBundle GetOrLoadBundle()
        {
            if (_bundle != null)
                return _bundle;
            if (Time.unscaledTime < _nextBundleSearchAt)
                return null;
            _nextBundleSearchAt = Time.unscaledTime + RetrySeconds;

            try
            {
                string path = Path.Combine(Path.GetDirectoryName(typeof(Plugin).Assembly.Location) ?? string.Empty,
                    BundleFileName);
                BundleSource source = BundleFiles.FindOrLoad(path, out _bundle);
                if (source == BundleSource.NoFile)
                    WarnBundleOnce("not found: " + path);
                else if (source == BundleSource.OpenFailed)
                    WarnBundleOnce("failed to load: " + path);
            }
            catch (Exception e)
            {
                _bundle = null;
                WarnBundleOnce("load threw: " + e.Message);
            }
            return _bundle;
        }

        private static void WarnBundleOnce(string detail)
        {
            if (_bundleMissingLogged)
                return;
            _bundleMissingLogged = true;
            Plugin.Log?.LogWarning("[ChainsawCutAudio] bundle " + detail + "; cut audio unavailable, retrying.");
        }

        private static void WarnClipOnce(ClipSlot slot, string cue, string detail)
        {
            if (slot.Warned)
                return;
            slot.Warned = true;
            Plugin.Log?.LogWarning("[ChainsawCutAudio] '" + cue + "' " + detail + "; retrying.");
        }

        private sealed class ClipSlot
        {
            internal AudioClip Clip;
            internal float NextSearchAt;
            internal bool Warned;
        }
    }
}
