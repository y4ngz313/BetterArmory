using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Better Armory's independently shipped fire clips. No assets load during type initialization.</summary>
    internal static class FireAudioAssets
    {
        internal const string BundleFileName = "ba-fire-audio.armorybundle";
        private const float RetrySeconds = 5f;
        private static readonly Dictionary<string, ClipSlot> Clips = new Dictionary<string, ClipSlot>(StringComparer.Ordinal)
        {
            { "molotov_lighter", new ClipSlot() },
            { "molotov_rag_ignite", new ClipSlot() },
            { "molotov_throw", new ClipSlot() },
            { "molotov_shatter", new ClipSlot() },
            { "fire_pool_loop", new ClipSlot() },
            { "fire_pool_dieout", new ClipSlot() },
            { "flamethrower_ignite", new ClipSlot() },
            { "flamethrower_loop", new ClipSlot() },
            { "flamethrower_end", new ClipSlot() },
            { "burn_player_loop", new ClipSlot() },
            { "extinguish_hiss", new ClipSlot() },
        };

        private static AssetBundle _bundle;
        private static float _nextBundleSearchAt;
        private static bool _bundleMissingLogged;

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
            Plugin.Log?.LogWarning("[FireAudio] bundle " + detail + "; fire audio unavailable, retrying.");
        }

        private static void WarnClipOnce(ClipSlot slot, string cue, string detail)
        {
            if (slot.Warned)
                return;
            slot.Warned = true;
            Plugin.Log?.LogWarning("[FireAudio] '" + cue + "' " + detail + "; retrying.");
        }

        private sealed class ClipSlot
        {
            internal AudioClip Clip;
            internal float NextSearchAt;
            internal bool Warned;
        }
    }
}
