using System;
using System.IO;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>A case template's frame: the <c>Socket</c> pose and the <c>Body</c> box, relative to the mount root.</summary>
    internal readonly struct WallMountShape
    {
        internal readonly Vector3 SocketPosition;
        internal readonly Quaternion SocketRotation;
        /// <summary>The lowest corner of the <c>Body</c> collider's box (x along the wall, y up, z out of it).</summary>
        internal readonly Vector3 BodyMin;
        /// <summary>The highest corner of the <c>Body</c> collider's box.</summary>
        internal readonly Vector3 BodyMax;

        internal WallMountShape(Vector3 socketPosition, Quaternion socketRotation, Vector3 bodyMin, Vector3 bodyMax)
        {
            SocketPosition = socketPosition;
            SocketRotation = socketRotation;
            BodyMin = bodyMin;
            BodyMax = bodyMax;
        }
    }

    /// <summary>
    /// The wall mount's art, from <see cref="BundleFileName"/> beside the DLL: one prefab per <see cref="WallMountSize"/>
    /// whose root is the centre of the case's back face on the wall (+Z out of it, +Y up), with the children
    /// <c>Body</c> (a non-trigger BoxCollider enclosing the closed cabinet), <c>Door</c> (the hinge pivot),
    /// <c>DoorTrigger</c> (a trigger BoxCollider over the closed front) and <c>Socket</c>. Each loaded size is one
    /// inactive template under an inactive DontDestroyOnLoad holder, carrying a <see cref="WallMountCase"/>; its
    /// renderers keep their authored layer and the <c>Body</c> collider moves to a <c>BodyCollider</c> child on
    /// <c>Colliders</c> (11), so players collide with the case and the pickup ray (layers 6, 8, 9, 30) passes it. The
    /// trigger is resized to enclose the whole <c>Body</c> box, <see cref="TriggerMargin"/> proud of it on every side
    /// but the back, which stays on the wall, so the pickup ray meets the case's own tip from any side of a closed case
    /// and never the weapon inside. A mount has no NetworkObject: every peer builds its own (<see cref="Create"/>), an
    /// unparented scene root, so no tile's renderer culling ever reaches it.
    /// </summary>
    internal static class WallMountAssets
    {
        internal const string BundleFileName = "ba-wall-mount.armorybundle";
        internal const string DoorName = "Door";
        internal const string DoorTriggerName = "DoorTrigger";

        private const string LogPrefix = "[WallMount] ";
        private const string HolderName = "BA_WallMount_InactiveTemplateHolder";
        private const string BodyName = "Body";
        private const string BodyColliderName = "BodyCollider";
        private const string SocketName = "Socket";
        private const string CollidersLayerName = "Colliders";
        private const int CollidersLayerFallback = 11;
        /// <summary>How far the door trigger stands proud of the <c>Body</c> box on every side but the back, in metres.</summary>
        private const float TriggerMargin = 0.03f;

        /// <summary>The template of each size by <c>(int)</c><see cref="WallMountSize"/>, or null without a visual.</summary>
        private static readonly GameObject[] Templates = new GameObject[2];
        private static readonly WallMountShape[] Shapes = new WallMountShape[2];
        private static GameObject _holder;
        private static AssetBundle _bundle;

        /// <summary>Once, from the plugin's Awake: loads the bundle and builds a template per size. A missing
        /// bundle or prefab part logs one warning, and that size has no visual. Never throws.</summary>
        internal static void Load()
        {
            if (_holder != null)
                return;
            try
            {
                string directory = Path.GetDirectoryName(typeof(Plugin).Assembly.Location) ?? string.Empty;
                string path = Path.Combine(directory, BundleFileName);
                if (!File.Exists(path))
                {
                    Plugin.Log?.LogWarning(LogPrefix + "bundle missing at " + path + "; weapons found in the facility stay on the floor.");
                    return;
                }

                _bundle = AssetBundle.LoadFromFile(path);
                if (_bundle == null)
                {
                    Plugin.Log?.LogWarning(LogPrefix + "bundle not loaded from " + path + "; weapons found in the facility stay on the floor.");
                    return;
                }

                _holder = new GameObject(HolderName);
                _holder.hideFlags = HideFlags.HideAndDontSave;
                _holder.SetActive(false);
                UnityEngine.Object.DontDestroyOnLoad(_holder);
                LoadTemplate(WallMountSize.Long, "BA_WallMount_Long");
                LoadTemplate(WallMountSize.Short, "BA_WallMount_Short");
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning(LogPrefix + "bundle load failed; weapons found in the facility stay on the floor: " + e);
            }
        }

        /// <summary>True when the case of <paramref name="size"/> has its visual.</summary>
        internal static bool HasVisual(WallMountSize size) => Templates[(int)size] != null;

        /// <summary>The frame of the case of <paramref name="size"/>; false without its visual.</summary>
        internal static bool TryGetShape(WallMountSize size, out WallMountShape shape)
        {
            shape = Shapes[(int)size];
            return HasVisual(size);
        }

        /// <summary>The smallest box holding the <c>Body</c> box of every size with a visual; false when none has one.</summary>
        internal static bool TryGetFootprint(out Vector3 min, out Vector3 max)
        {
            min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
            bool any = false;
            for (int i = 0; i < Templates.Length; i++)
            {
                if (Templates[i] == null)
                    continue;
                any = true;
                min = Vector3.Min(min, Shapes[i].BodyMin);
                max = Vector3.Max(max, Shapes[i].BodyMax);
            }
            return any;
        }

        /// <summary>A new mount of <paramref name="size"/> at the given root pose, unparented and active; null
        /// without the visual.</summary>
        internal static WallMountCase Create(WallMountSize size, Vector3 position, Quaternion rotation)
        {
            GameObject template = Templates[(int)size];
            if (template == null)
                return null;
            GameObject instance = UnityEngine.Object.Instantiate(template, position, rotation);
            instance.name = template.name;
            instance.SetActive(true);
            return instance.GetComponent<WallMountCase>();
        }

        private static void LoadTemplate(WallMountSize size, string prefabName)
        {
            GameObject authored = _bundle.LoadAsset<GameObject>(prefabName);
            if (authored == null)
            {
                Plugin.Log?.LogWarning(LogPrefix + "prefab '" + prefabName + "' is not in " + BundleFileName + "; " + size + " cases have no visual.");
                return;
            }

            GameObject template = UnityEngine.Object.Instantiate(authored, _holder.transform, false);
            template.name = prefabName;
            template.SetActive(false);
            Transform root = template.transform;
            Transform body = root.Find(BodyName);
            Transform socket = root.Find(SocketName);
            Transform door = root.Find(DoorName);
            Transform doorTrigger = root.Find(DoorTriggerName);
            BoxCollider bodyBox = body != null ? body.GetComponent<BoxCollider>() : null;
            BoxCollider triggerBox = doorTrigger != null ? doorTrigger.GetComponent<BoxCollider>() : null;
            if (socket == null || door == null || bodyBox == null || bodyBox.isTrigger || triggerBox == null || !triggerBox.isTrigger)
            {
                UnityEngine.Object.Destroy(template);
                Plugin.Log?.LogWarning(LogPrefix + "prefab '" + prefabName + "' lacks Body, Door, DoorTrigger or Socket with their colliders; "
                    + size + " cases have no visual.");
                return;
            }

            Quaternion toRoot = Quaternion.Inverse(root.rotation);
            Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            Vector3 max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
            Vector3 half = bodyBox.size * 0.5f;
            for (int corner = 0; corner < 8; corner++)
            {
                var local = new Vector3((corner & 1) == 0 ? -half.x : half.x, (corner & 2) == 0 ? -half.y : half.y,
                    (corner & 4) == 0 ? -half.z : half.z);
                Vector3 inRoot = toRoot * (body.TransformPoint(bodyBox.center + local) - root.position);
                min = Vector3.Min(min, inRoot);
                max = Vector3.Max(max, inRoot);
            }

            var colliderObject = new GameObject(BodyColliderName);
            colliderObject.transform.SetParent(body, false);
            int layer = LayerMask.NameToLayer(CollidersLayerName);
            colliderObject.layer = layer >= 0 ? layer : CollidersLayerFallback;
            BoxCollider collider = colliderObject.AddComponent<BoxCollider>();
            collider.center = bodyBox.center;
            collider.size = bodyBox.size;
            collider.sharedMaterial = bodyBox.sharedMaterial;
            UnityEngine.Object.DestroyImmediate(bodyBox);

            doorTrigger.localPosition = Vector3.zero;
            doorTrigger.localRotation = Quaternion.identity;
            doorTrigger.localScale = Vector3.one;
            Vector3 triggerMin = min - new Vector3(TriggerMargin, TriggerMargin, 0f);
            Vector3 triggerMax = max + Vector3.one * TriggerMargin;
            triggerBox.center = (triggerMin + triggerMax) * 0.5f;
            triggerBox.size = triggerMax - triggerMin;

            template.AddComponent<WallMountCase>();
            Shapes[(int)size] = new WallMountShape(toRoot * (socket.position - root.position), toRoot * socket.rotation, min, max);
            Templates[(int)size] = template;
        }
    }
}
