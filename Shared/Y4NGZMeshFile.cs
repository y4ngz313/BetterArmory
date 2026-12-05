using System.IO;
using UnityEngine;
using UnityEngine.Rendering;

namespace Y4NGZUpgrades
{
    /// <summary>What <see cref="Y4NGZMeshFile.TryRead"/> found at its path.</summary>
    internal enum Y4NGZMeshFileStatus
    {
        Loaded,
        Missing,
        BadMagic,
    }

    /// <summary>
    /// Reads the simple Y4NGZ mesh format: a magic value, a format version, then counted arrays of
    /// vertices, normals, UVs and triangle indices. Compiled into Y4NGZUpgrades and Better Armory
    /// from src/Shared; PortalGun uses Better Armory's copy. No logging and no catch: a truncated or
    /// corrupt file throws, and the caller keeps its warnings and its try/catch.
    /// </summary>
    internal static class Y4NGZMeshFile
    {
        private const int Magic = 0x48534759;
        private const int MaxCount = 10_000_000;

        /// <summary>
        /// Builds a mesh named <paramref name="meshName"/> from the file at <paramref name="path"/>:
        /// 32-bit indices, never saved with a scene. Normals and UVs apply only when their count
        /// matches the vertices; otherwise the normals are recalculated. <paramref name="label"/>
        /// names the mesh in the message of a count the file gets wrong.
        /// </summary>
        internal static Y4NGZMeshFileStatus TryRead(string path, string meshName, string label, out Mesh mesh)
        {
            mesh = null;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return Y4NGZMeshFileStatus.Missing;

            using (var reader = new BinaryReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read)))
            {
                int magic = reader.ReadInt32();
                reader.ReadInt32(); // format version
                if (magic != Magic)
                    return Y4NGZMeshFileStatus.BadMagic;

                int vertexCount = ReadCount(reader, label, "vertices");
                var vertices = new Vector3[vertexCount];
                for (int i = 0; i < vertexCount; i++)
                    vertices[i] = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());

                int normalCount = ReadCount(reader, label, "normals");
                var normals = new Vector3[normalCount];
                for (int i = 0; i < normalCount; i++)
                    normals[i] = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());

                int uvCount = ReadCount(reader, label, "UVs");
                var uvs = new Vector2[uvCount];
                for (int i = 0; i < uvCount; i++)
                    uvs[i] = new Vector2(reader.ReadSingle(), reader.ReadSingle());

                int triangleIndexCount = ReadCount(reader, label, "triangle indices");
                var triangles = new int[triangleIndexCount];
                for (int i = 0; i < triangleIndexCount; i++)
                    triangles[i] = reader.ReadInt32();

                mesh = new Mesh
                {
                    name = meshName,
                    indexFormat = IndexFormat.UInt32,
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
                return Y4NGZMeshFileStatus.Loaded;
            }
        }

        private static int ReadCount(BinaryReader reader, string label, string part)
        {
            int count = reader.ReadInt32();
            if (count < 0 || count > MaxCount)
                throw new InvalidDataException($"{label} mesh has an invalid {part} count ({count}).");
            return count;
        }
    }
}
