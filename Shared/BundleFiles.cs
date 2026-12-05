using System;
using System.IO;
using UnityEngine;

namespace Y4NGZUpgrades
{
    /// <summary>Where <see cref="BundleFiles.FindOrLoad"/> got its bundle, or why it has none.</summary>
    internal enum BundleSource
    {
        AlreadyLoaded,
        LoadedFromFile,
        NoFile,
        OpenFailed,
    }

    /// <summary>
    /// Opens a plugin's own asset bundle once per file name. Compiled into Y4NGZUpgrades and
    /// Better Armory from src/Shared; PortalGun uses Better Armory's copy.
    /// </summary>
    internal static class BundleFiles
    {
        /// <summary>
        /// Returns the loaded non-scene bundle whose name is the file name of <paramref name="path"/>
        /// (Unity refuses a second open of a bundle name; foreign scene bundles are skipped), else
        /// opens <paramref name="path"/>. No logging and no catch: the caller keeps its retry, its
        /// warnings and its try/catch.
        /// </summary>
        internal static BundleSource FindOrLoad(string path, out AssetBundle bundle)
        {
            string name = Path.GetFileName(path);
            foreach (AssetBundle loaded in AssetBundle.GetAllLoadedAssetBundles())
            {
                if (loaded != null && !loaded.isStreamedSceneAssetBundle
                    && string.Equals(loaded.name, name, StringComparison.OrdinalIgnoreCase))
                {
                    bundle = loaded;
                    return BundleSource.AlreadyLoaded;
                }
            }

            if (!File.Exists(path))
            {
                bundle = null;
                return BundleSource.NoFile;
            }

            bundle = AssetBundle.LoadFromFile(path);
            return bundle != null ? BundleSource.LoadedFromFile : BundleSource.OpenFailed;
        }
    }
}
