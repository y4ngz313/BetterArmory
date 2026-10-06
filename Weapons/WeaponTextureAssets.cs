using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    // Production surface textures are imported once by Unity with mipmaps,
    // GPU compression and no CPU pixel copy. Loose master PNGs remain a dev fallback.
    internal static class WeaponTextureAssets
    {
        internal const string BundleFileName = "y4ngz-upgrades-textures.armorybundle";
        private static readonly Dictionary<string, Texture2D> Cache =
            new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);
        private static AssetBundle _bundle;
        private static bool _attempted;

        internal static Texture2D Load(string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return null;
            if (Cache.TryGetValue(fileName, out var cached)) return cached;
            if (!_attempted)
            {
                _attempted = true;
                try
                {
                    string directory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                    string path = Path.Combine(directory, BundleFileName);
                    if (File.Exists(path)) _bundle = AssetBundle.LoadFromFile(path);
                    if (_bundle == null)
                        Plugin.Log?.LogWarning("[Y4NGZWeapons] Compressed texture bundle unavailable; using loose PNG fallback.");
                }
                catch (Exception ex)
                {
                    Plugin.Log?.LogWarning("[Y4NGZWeapons] Texture bundle could not load: " + ex.Message);
                }
            }
            Texture2D texture = null;
            if (_bundle != null)
            {
                try
                {
                    texture = _bundle.LoadAsset<Texture2D>(fileName);
                    if (texture == null)
                        Plugin.Log?.LogWarning("[Y4NGZWeapons] Bundled texture missing: " + fileName);
                }
                catch (Exception ex)
                {
                    Plugin.Log?.LogWarning("[Y4NGZWeapons] Bundled texture failed: " + fileName + ": " + ex.Message);
                }
            }
            Cache[fileName] = texture;
            return texture;
        }
    }
}
