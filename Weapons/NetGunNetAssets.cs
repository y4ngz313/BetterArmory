using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The Net Gun's modelled rope net from <c>ba-netgun-nets.armorybundle</c> beside the plugin: the
    /// flying net <c>BA_NetGun_NetFlight</c>, whose rope material also covers the net woven round a caught
    /// body (<see cref="NetWrapWeave"/>). Both draw their rope <see cref="RopeWidthScale"/> times as thick:
    /// the wrap through its weave, the flying net through thickened copies of its rope and lashing meshes.
    /// Opened once; when anything is missing it warns once and the prefab and the material read null, so
    /// callers keep their code-built nets.
    /// </summary>
    internal static class NetGunNetAssets
    {
        internal const string BundleFileName = "ba-netgun-nets.armorybundle";
        private const string FlightPrefabName = "BA_NetGun_NetFlight";
        private const string FlightRopeName = "NG_FlightRope";
        private const string FlightLashingsName = "NG_FlightLashings";
        /// <summary>Layer of the code-built nets, kept for the modelled ones.</summary>
        private const int NetLayer = 0;

        /// <summary>Flight net Animator float that scrubs its spread clip from folded (0) to open (1).</summary>
        internal static readonly int SpreadParameter = Animator.StringToHash("Spread");

        /// <summary>The woven wrap's vertex layout, as <see cref="NetWrapWeave.Vertices"/> holds it.</summary>
        private static readonly VertexAttributeDescriptor[] WrapLayout =
        {
            new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3),
            new VertexAttributeDescriptor(VertexAttribute.Normal, VertexAttributeFormat.Float32, 3),
            new VertexAttributeDescriptor(VertexAttribute.Tangent, VertexAttributeFormat.Float32, 4),
            new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2),
        };

        private static bool _searched;
        private static bool _ready;
        private static AssetBundle _bundle;
        private static GameObject _flightPrefab;
        private static Material _ropeMaterial;
        /// <summary>Flight rope and lashing meshes thickened per rope scale, never destroyed: flying nets may still hold an older scale's copy.</summary>
        private static readonly Dictionary<float, Mesh[]> ThickenedFlightMeshes = new Dictionary<float, Mesh[]>();
        private static readonly List<SkinnedMeshRenderer> FlightSkins = new List<SkinnedMeshRenderer>();
        private static readonly List<Vector3> ThickenVertices = new List<Vector3>();
        private static readonly List<Vector3> ThickenNormals = new List<Vector3>();

        internal static GameObject FlightPrefab => EnsureLoaded() ? _flightPrefab : null;

        /// <summary>The flying net's rope material, which the woven wrap draws with.</summary>
        internal static Material RopeMaterial => EnsureLoaded() ? _ropeMaterial : null;

        /// <summary>Rope thickness multiplier for both nets, from the dev config, read on each new net.</summary>
        internal static float RopeWidthScale => NetGunRules.ClampRopeWidthScale(
            Plugin.WeaponsNetRopeWidthScale != null ? Plugin.WeaponsNetRopeWidthScale.Value : NetGunRules.DefaultRopeWidthScale);

        /// <summary>
        /// A flying net under <paramref name="parent"/> at local identity, with nothing physical or networked,
        /// on the code-built nets' layer, whose rope and lashing cords are <see cref="RopeWidthScale"/> times
        /// as thick; the corner weights keep theirs.
        /// </summary>
        internal static GameObject InstantiateFlight(Transform parent)
        {
            GameObject instance = UnityEngine.Object.Instantiate(FlightPrefab, parent, false);
            instance.name = FlightPrefabName;
            RocketProjectile.StripPhysicsAndNetwork(instance);
            SetLayer(instance.transform);
            float scale = RopeWidthScale;
            if (Math.Abs(scale - 1f) <= 1e-4f)
                return instance;

            instance.GetComponentsInChildren(true, FlightSkins);
            for (int i = 0; i < FlightSkins.Count; i++)
            {
                SkinnedMeshRenderer skin = FlightSkins[i];
                string name = skin.gameObject.name;
                int slot = name == FlightRopeName ? 0 : name == FlightLashingsName ? 1 : -1;
                if (slot >= 0 && skin.sharedMesh != null)
                    skin.sharedMesh = ThickenedFlightMesh(skin.sharedMesh, slot, scale);
            }
            FlightSkins.Clear();
            return instance;
        }

        /// <summary>
        /// The cached copy of <paramref name="source"/> with every vertex pushed along its own normal by
        /// (scale - 1) x the rope radius. The rope is a smooth four-sided tube whose vertices all sit
        /// <see cref="NetGunRules.FlightRopeRadiusMeters"/> from its centreline with radial normals, so this
        /// scales its cross-section about the centreline and leaves the net's size; the lashing cords grow
        /// by the same amount and stay on the rope's surface. Bind poses, weights, UVs, normals and tangents
        /// are the source's.
        /// </summary>
        private static Mesh ThickenedFlightMesh(Mesh source, int slot, float scale)
        {
            if (!ThickenedFlightMeshes.TryGetValue(scale, out Mesh[] meshes))
            {
                meshes = new Mesh[2];
                ThickenedFlightMeshes[scale] = meshes;
            }
            if (meshes[slot] != null)
                return meshes[slot];

            Mesh copy = UnityEngine.Object.Instantiate(source);
            copy.name = source.name + "_x" + scale.ToString("F2");
            copy.GetVertices(ThickenVertices);
            copy.GetNormals(ThickenNormals);
            float push = (scale - 1f) * NetGunRules.FlightRopeRadiusMeters;
            for (int i = 0; i < ThickenVertices.Count; i++)
                ThickenVertices[i] += ThickenNormals[i] * push;
            copy.SetVertices(ThickenVertices);
            ThickenVertices.Clear();
            ThickenNormals.Clear();
            return meshes[slot] = copy;
        }

        /// <summary>
        /// A new mesh of <paramref name="weave"/>'s net, round the body box's centre, with the net's box as its bounds (a mesh
        /// filled through the vertex buffer has none until asked, and a camera then culls it whenever the centre
        /// is out of view); empty when nothing was woven. The caller owns and destroys it.
        /// </summary>
        internal static Mesh BuildWrapMesh(NetWrapWeave weave)
        {
            var mesh = new Mesh { name = "Y4NGZ_NetWrap_Woven" };
            if (weave.VertexCount == 0)
                return mesh;
            mesh.SetVertexBufferParams(weave.VertexCount, WrapLayout);
            mesh.SetVertexBufferData(weave.Vertices, 0, 0, weave.VertexCount * NetWrapWeave.VertexFloats);
            mesh.SetIndexBufferParams(weave.IndexCount, IndexFormat.UInt32);
            mesh.SetIndexBufferData(weave.Triangles, 0, 0, weave.IndexCount);
            mesh.subMeshCount = 1;
            mesh.SetSubMesh(0, new SubMeshDescriptor(0, weave.IndexCount));
            mesh.bounds = new Bounds(
                new Vector3(weave.NetCentreX, weave.NetCentreY, weave.NetCentreZ), new Vector3(weave.NetX, weave.NetY, weave.NetZ));
            return mesh;
        }

        private static bool EnsureLoaded()
        {
            if (_ready)
                return true;
            if (_searched)
                return false;
            _searched = true;

            string reason;
            try
            {
                reason = Load();
            }
            catch (Exception e)
            {
                reason = "load failed: " + e.Message;
            }

            if (reason == null)
                return _ready = true;

            _flightPrefab = null;
            _ropeMaterial = null;
            Plugin.Log?.LogWarning($"[Y4NGZNetGun] rope nets unavailable ({reason}); using the code-built nets");
            return false;
        }

        /// <summary>The flying net and its rope material; null when ready, else why not.</summary>
        private static string Load()
        {
            string path = Path.Combine(
                Path.GetDirectoryName(typeof(Plugin).Assembly.Location) ?? string.Empty, BundleFileName);
            if (BundleFiles.FindOrLoad(path, out _bundle) == BundleSource.NoFile)
                return "no " + BundleFileName + " beside the plugin";
            if (_bundle == null)
                return BundleFileName + " did not open";

            _flightPrefab = _bundle.LoadAsset<GameObject>(FlightPrefabName);
            if (_flightPrefab == null)
                return "no " + FlightPrefabName;
            Animator flightAnimator = _flightPrefab.GetComponent<Animator>();
            if (flightAnimator == null || flightAnimator.runtimeAnimatorController == null)
                return FlightPrefabName + " has no Animator controller on its root";
            Transform rope = _flightPrefab.transform.Find(FlightRopeName);
            _ropeMaterial = rope != null && rope.TryGetComponent(out Renderer renderer) ? renderer.sharedMaterial : null;
            return _ropeMaterial != null ? null : FlightPrefabName + " has no " + FlightRopeName + " material";
        }

        private static void SetLayer(Transform t)
        {
            t.gameObject.layer = NetLayer;
            for (int i = 0; i < t.childCount; i++)
                SetLayer(t.GetChild(i));
        }
    }
}
