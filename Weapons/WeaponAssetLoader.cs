using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Shared runtime loader for the simple Y4NGZ mesh format and its PNG materials.
    /// Weapon and ammo-prefab builders use the same parsing and fallback behavior.
    /// </summary>
    internal static class WeaponAssetLoader
    {
        // Icon lookups are cached by catalog id, misses included — see LoadIconSprite.
        private static readonly Dictionary<string, Sprite> IconCache = new Dictionary<string, Sprite>();

        internal static string AssetDirectory()
        {
            try
            {
                string assemblyDirectory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                return string.IsNullOrEmpty(assemblyDirectory)
                    ? null
                    : Path.Combine(assemblyDirectory, "WeaponAssets");
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] Could not resolve WeaponAssets directory: {e.Message}");
                return null;
            }
        }

        internal static Mesh LoadMesh(string path, string label)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    Plugin.Log?.LogWarning($"[Y4NGZWeapons] {label} mesh missing: {path ?? "<null>"}");
                    return null;
                }

                using (var br = new BinaryReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read)))
                {
                    int magic = br.ReadInt32();
                    br.ReadInt32(); // format version
                    if (magic != 0x48534759)
                    {
                        Plugin.Log?.LogWarning($"[Y4NGZWeapons] {label} mesh has an invalid magic value.");
                        return null;
                    }

                    int vertexCount = ReadCount(br, label, "vertices");
                    var vertices = new Vector3[vertexCount];
                    for (int i = 0; i < vertexCount; i++)
                        vertices[i] = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());

                    int normalCount = ReadCount(br, label, "normals");
                    var normals = new Vector3[normalCount];
                    for (int i = 0; i < normalCount; i++)
                        normals[i] = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());

                    int uvCount = ReadCount(br, label, "UVs");
                    var uvs = new Vector2[uvCount];
                    for (int i = 0; i < uvCount; i++)
                        uvs[i] = new Vector2(br.ReadSingle(), br.ReadSingle());

                    int triangleIndexCount = ReadCount(br, label, "triangle indices");
                    var triangles = new int[triangleIndexCount];
                    for (int i = 0; i < triangleIndexCount; i++)
                        triangles[i] = br.ReadInt32();

                    var mesh = new Mesh
                    {
                        name = "Y4NGZ_" + SafeAssetName(label),
                        indexFormat = UnityEngine.Rendering.IndexFormat.UInt32,
                        hideFlags = HideFlags.HideAndDontSave,
                    };
                    mesh.vertices = vertices;
                    if (normalCount == vertexCount)
                        mesh.normals = normals;
                    if (uvCount == vertexCount)
                        mesh.uv = uvs;
                    mesh.triangles = triangles;
                    if (normalCount != vertexCount)
                        mesh.RecalculateNormals();
                    mesh.RecalculateBounds();
                    Plugin.Log?.LogInfo($"[Y4NGZWeapons] {label} mesh loaded: {vertexCount} verts, {triangleIndexCount / 3} tris.");
                    return mesh;
                }
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] {label} mesh failed to load: {e.Message}");
                return null;
            }
        }

        internal static Material BuildMaterial(string directory, string filePrefix, string label)
        {
            try
            {
                Shader shader = Shader.Find("HDRP/Lit")
                    ?? Shader.Find("Universal Render Pipeline/Lit")
                    ?? Shader.Find("Standard");
                if (shader == null)
                {
                    Plugin.Log?.LogWarning($"[Y4NGZWeapons] No usable shader for {label} material.");
                    return null;
                }

                var material = new Material(shader)
                {
                    name = "Y4NGZ_" + SafeAssetName(label) + "_Mat",
                    hideFlags = HideFlags.HideAndDontSave,
                };

                if (!string.IsNullOrWhiteSpace(directory) && !string.IsNullOrWhiteSpace(filePrefix))
                {
                    Texture2D albedo = LoadPng(Path.Combine(directory, filePrefix + "_albedo.png"), linear: false);
                    Texture2D normal = LoadPng(Path.Combine(directory, filePrefix + "_normal.png"), linear: true);

                    if (albedo != null)
                    {
                        if (material.HasProperty("_BaseColorMap")) material.SetTexture("_BaseColorMap", albedo);
                        if (material.HasProperty("_MainTex")) material.SetTexture("_MainTex", albedo);
                    }
                    if (normal != null)
                    {
                        if (material.HasProperty("_NormalMap"))
                        {
                            material.SetTexture("_NormalMap", normal);
                            material.EnableKeyword("_NORMALMAP");
                        }
                        if (material.HasProperty("_BumpMap")) material.SetTexture("_BumpMap", normal);
                    }
                }

                if (material.HasProperty("_Smoothness")) material.SetFloat("_Smoothness", 0.35f);
                if (material.HasProperty("_Metallic")) material.SetFloat("_Metallic", 0.2f);
                return material;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] {label} material failed to build: {e.Message}");
                return null;
            }
        }

        internal static Texture2D LoadPng(string path, bool linear)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path)) return null;
                Texture2D bundled = WeaponTextureAssets.Load(Path.GetFileName(path));
                if (bundled != null) return bundled;

                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    Plugin.Log?.LogWarning($"[Y4NGZWeapons] texture missing: {path ?? "<null>"}");
                    return null;
                }

                byte[] bytes = File.ReadAllBytes(path);
                var texture = new Texture2D(2, 2, TextureFormat.RGBA32, true, linear)
                {
                    hideFlags = HideFlags.HideAndDontSave,
                };
                if (!texture.LoadImage(bytes, markNonReadable: true))
                {
                    UnityEngine.Object.Destroy(texture);
                    return null;
                }
                return texture;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] texture failed to load ({path ?? "<null>"}): {e.Message}");
                return null;
            }
        }

        /// <summary>
        /// The authored inventory (hotbar) icon for a catalog id, read from
        /// <c>WeaponAssets/Icons/&lt;id&gt;.png</c> (#279).
        ///
        /// Returns <c>null</c> when no PNG is present, and that is the normal state until the art
        /// lands: every caller is written so a null result leaves the pre-icon behavior exactly as
        /// it was. Results — including the misses — are cached, so a missing file costs one disk
        /// probe for the whole session rather than one per registration pass.
        /// </summary>
        internal static Sprite LoadIconSprite(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return null;

            if (IconCache.TryGetValue(id, out Sprite cached))
                return cached;

            Sprite sprite = null;
            try
            {
                string directory = AssetDirectory();
                string path = string.IsNullOrWhiteSpace(directory)
                    ? null
                    : Path.Combine(directory, "Icons", id + ".png");

                // Deliberately silent on a miss: LoadPng warns, and a warning per weapon per run
                // would be noise for the expected state (no icon art shipped yet).
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    byte[] bytes = File.ReadAllBytes(path);
                    var texture = new Texture2D(2, 2, TextureFormat.RGBA32, true, false)
                    {
                        name = "Y4NGZ_" + SafeAssetName(id) + "_Icon",
                        wrapMode = TextureWrapMode.Clamp,
                        filterMode = FilterMode.Bilinear,
                        hideFlags = HideFlags.HideAndDontSave,
                    };

                    if (texture.LoadImage(bytes, markNonReadable: true))
                    {
                        sprite = Sprite.Create(
                            texture,
                            new Rect(0f, 0f, texture.width, texture.height),
                            new Vector2(0.5f, 0.5f),
                            100f);
                        if (sprite != null)
                        {
                            sprite.name = "Y4NGZ_" + SafeAssetName(id) + "_IconSprite";
                            sprite.hideFlags = HideFlags.HideAndDontSave;
                            Plugin.Log?.LogInfo(
                                $"[Y4NGZWeapons] Inventory icon loaded for '{id}' " +
                                $"({texture.width}x{texture.height}).");
                        }
                    }
                    else
                    {
                        UnityEngine.Object.Destroy(texture);
                        Plugin.Log?.LogWarning($"[Y4NGZWeapons] Inventory icon failed to decode: {path}");
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] Inventory icon failed to load for '{id}': {e.Message}");
                sprite = null;
            }

            IconCache[id] = sprite;
            return sprite;
        }

        internal static float LongestAxis(Vector3 size)
        {
            return Mathf.Max(Mathf.Abs(size.x), Mathf.Max(Mathf.Abs(size.y), Mathf.Abs(size.z)));
        }

        private static int ReadCount(BinaryReader reader, string label, string part)
        {
            int count = reader.ReadInt32();
            if (count < 0 || count > 10_000_000)
                throw new InvalidDataException($"{label} mesh has an invalid {part} count ({count}).");
            return count;
        }

        private static string SafeAssetName(string label)
        {
            return string.IsNullOrWhiteSpace(label) ? "RuntimeAsset" : label.Replace(" ", string.Empty);
        }
    }
}
