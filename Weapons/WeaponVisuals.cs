using System;
using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Swaps the cloned vanilla shotgun's visible mesh for the real Heavy Shotgun (gun only — the
    /// arms in arms@shotgun.fbx are the player's own). Version-independent: the mesh is rebuilt from a
    /// combined-geometry blob and the material from PNGs at runtime (mirrors the mod's PipeBomb /
    /// UpgradeHUDManager runtime-asset idiom), so no AssetBundle / Unity-version coupling.
    ///
    /// Behaviour stays 100% the vanilla-shotgun clone; only the visible geometry changes. Vanilla
    /// gun body + shell renderers are hidden. Held alignment is config-driven for fast in-game tuning.
    /// </summary>
    internal static class WeaponVisuals
    {
        internal const string VisualChildName = "Y4NGZ_HeavyShotgunVisual";
        internal const string RevolverVisualChildName = "Y4NGZ_RevolverVisual";
        internal const string FlamethrowerVisualChildName = "Y4NGZ_FlamethrowerVisual";
        internal const string GrenadeLauncherVisualChildName = "Y4NGZ_GrenadeLauncherVisual";

        // Config-driven held alignment (set from Plugin; see WeaponsHsVisual* / WeaponsRevolverVisual* config).
        internal static Vector3 HeavyShotgunPos = Vector3.zero;
        internal static Vector3 HeavyShotgunEuler = Vector3.zero;
        internal static float HeavyShotgunScale = 1f;
        internal static Vector3 RevolverPos = Vector3.zero;
        internal static Vector3 RevolverEuler = Vector3.zero;
        internal static float RevolverScale = 1f;

        /// <summary>Per-weapon visual description + cached runtime-loaded assets. The auto-fit
        /// factor makes the gun match the vanilla shotgun body's size (the FBXs are authored
        /// small); computed per weapon on Apply, the config scale multiplies it.</summary>
        private sealed class VisualSpec
        {
            public string ConfigId;
            public string ChildName;
            public string FilePrefix;   // WeaponAssets\<prefix>.mesh / _albedo.png / _normal.png
            public string Label;
            public Func<Vector3> Pos;
            public Func<Vector3> Euler;
            public Func<float> Scale;
            /// <summary>Authored dominant-hand grip: R_wrist expressed in the weapon's own local
            /// space, measured every frame of arms&lt;prefix&gt;.fbx in the Unity project. The hand
            /// never leaves the grip (&lt;5 mm deviation across the whole take), so this is the
            /// weapon's true mount frame rather than a fitted guess. Used to seat the world model
            /// in the palm; the Pos/Euler config values nudge on top of it.</summary>
            public Vector3 GripPos;
            public Vector3 GripEuler;
            /// <summary>Fraction of the vanilla shotgun's world size this gun should occupy —
            /// auto-scale matches longest axes, which would render a revolver shotgun-length.</summary>
            public float WorldSizeFraction = 1f;
            public Mesh Mesh;
            public Material Material;
            public bool LoadAttempted;
            public float AutoScale = 1f;
        }

        private static readonly VisualSpec[] Specs =
        {
            new VisualSpec
            {
                ConfigId = WeaponCatalog.HeavyShotgunId,
                ChildName = VisualChildName,
                FilePrefix = "heavy_shotgun",
                Label = "Heavy Shotgun",
                Pos = () => HeavyShotgunPos,
                Euler = () => HeavyShotgunEuler,
                Scale = () => HeavyShotgunScale,
                // arms@shotgun.fbx, 180 frames: R_wrist rel. to `shotgun` is stable to 4.3 mm.
                GripPos = new Vector3(0.0279f, -0.0221f, -0.0887f),
                GripEuler = new Vector3(7.4f, 169.4f, 301.8f),
            },
            new VisualSpec
            {
                ConfigId = WeaponCatalog.RevolverId,
                ChildName = RevolverVisualChildName,
                FilePrefix = "revolver",
                Label = "Revolver",
                Pos = () => RevolverPos,
                Euler = () => RevolverEuler,
                Scale = () => RevolverScale,
                // arms@revolver.fbx, 320 frames: R_wrist rel. to `revolver` is stable to 4.8 mm.
                GripPos = new Vector3(0.0321f, -0.0113f, -0.0826f),
                GripEuler = new Vector3(0.6f, 169.9f, 303.4f),
                // Pistol-sized: ~40% of the vanilla shotgun's longest axis (playtest 2026-07-09:
                // at 1.0 the revolver rendered shotgun-length in the world).
                WorldSizeFraction = 0.4f,
            },
            // Heavy Pistol spec removed 2026-07-10 (weapon scrapped — workflow doc §5).
        };

        private static VisualSpec SpecFor(string configId)
        {
            foreach (VisualSpec spec in Specs)
            {
                if (spec.ConfigId == configId)
                    return spec;
            }

            return null;
        }

        private static string AssetDir()
        {
            return WeaponAssetLoader.AssetDirectory();
        }

        private static void EnsureLoaded(VisualSpec spec)
        {
            if (spec == null || spec.LoadAttempted)
                return;
            spec.LoadAttempted = true;

            try
            {
                string dir = AssetDir();
                if (dir == null)
                    return;
                spec.Mesh = WeaponAssetLoader.LoadMesh(
                    System.IO.Path.Combine(dir, spec.FilePrefix + ".mesh"), spec.Label);
                spec.Material = WeaponAssetLoader.BuildMaterial(dir, spec.FilePrefix, spec.Label);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"[Y4NGZWeapons] Failed to load {spec.Label} visual assets: {e}");
            }
        }

        /// <summary>Hide the vanilla visuals and mount the real gun mesh under the item root. Call on the
        /// registered prefab template so every spawn uses it.</summary>
        internal static bool Apply(string configId, GameObject root, ShotgunItem shotgun)
        {
            if (configId == WeaponCatalog.FlameThrowerId)
                return ApplyFlamethrower(root, shotgun);
            if (configId == WeaponCatalog.GrenadeLauncherId)
                return ApplyGrenadeLauncher(root, shotgun);

            VisualSpec spec = SpecFor(configId);
            EnsureLoaded(spec);
            if (spec == null || root == null || spec.Mesh == null)
                return false;

            // Size our gun to the vanilla shotgun BEFORE removing its render components.
            Vector3 rootLossyScale;
            float vanWorldLongest;
            float ourMeshLongest;
            string scaleReferenceBranch;
            spec.AutoScale = ComputeAutoScale(spec.Mesh, root, shotgun, out rootLossyScale, out vanWorldLongest, out ourMeshLongest, out scaleReferenceBranch)
                * spec.WorldSizeFraction;
            Plugin.Log?.LogInfo($"[Y4NGZWeapons] {spec.Label} auto-scale = {spec.AutoScale:0.###} (x config scale), rootLossy={FormatVector(rootLossyScale)}, vanWorldLongest={vanWorldLongest:0.###}, ourMeshLongest={ourMeshLongest:0.###}, branch={scaleReferenceBranch}.");

            RemoveVanillaRenderComponents(root, shotgun);

            // Deactivate the vanilla shell renderers so the reload coroutine can't re-show them.
            if (shotgun != null)
            {
                DeactivateRenderer(shotgun.shotgunShellLeft);
                DeactivateRenderer(shotgun.shotgunShellRight);
                DeactivateRenderer(shotgun.shotgunShellInHand);
            }

            Transform existing = root.transform.Find(spec.ChildName);
            if (existing != null)
                UnityEngine.Object.DestroyImmediate(existing.gameObject);

            var visual = new GameObject(spec.ChildName);
            visual.transform.SetParent(root.transform, false);
            visual.layer = root.layer;
            var mf = visual.AddComponent<MeshFilter>();
            mf.sharedMesh = spec.Mesh;
            var mr = visual.AddComponent<MeshRenderer>();
            mr.sharedMaterial = spec.Material;

            ApplyTransform(spec, visual.transform);

            if (shotgun != null)
                shotgun.mainObjectRenderer = mr;

            return true;
        }

        internal static bool ApplyHeavyShotgun(GameObject root, ShotgunItem shotgun)
        {
            return Apply(WeaponCatalog.HeavyShotgunId, root, shotgun);
        }

        /// <summary>
        /// Mount the same loose mesh/material used by a clone under a native weapon's authored
        /// visual root. The child stays at identity: landmarks and the first-person prop both live
        /// in the raw shotgun frame, while the outer visual root owns the accepted inverse-grip
        /// transform and scale.
        /// </summary>
        internal static MeshRenderer TryMountNativeModel(string configId, GameObject visualRoot)
        {
            VisualSpec spec = SpecFor(configId);
            EnsureLoaded(spec);
            if (spec == null || visualRoot == null || spec.Mesh == null)
                return null;

            var model = new GameObject(spec.FilePrefix);
            model.transform.SetParent(visualRoot.transform, false);
            model.transform.localPosition = Vector3.zero;
            model.transform.localRotation = Quaternion.identity;
            model.transform.localScale = Vector3.one;
            model.layer = visualRoot.layer;

            var filter = model.AddComponent<MeshFilter>();
            filter.sharedMesh = spec.Mesh;
            var renderer = model.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = spec.Material;

            Plugin.Log?.LogInfo(
                $"[Y4NGZWeapons] Mounted native {spec.Label} from loose '{spec.FilePrefix}' assets " +
                $"({spec.Mesh.vertexCount} verts; landmark frame preserved).");
            return renderer;
        }

        /// <summary>Re-apply the current config alignment to an already-built visual (fast in-game tuning:
        /// edit config → dev-spawn → see the new offsets without a rebuild).</summary>
        internal static void RetuneInstance(GameObject instance)
        {
            if (instance == null)
                return;

            foreach (VisualSpec spec in Specs)
            {
                Transform visual = instance.transform.Find(spec.ChildName);
                if (visual != null)
                    ApplyTransform(spec, visual);
            }
        }

        /// <summary>Renderers of the weapon's own visible model, so a first-person prop can stand in
        /// for it without both being on screen.
        ///
        /// The native generation is resolved first and separately. Its model is mounted by
        /// <see cref="NativeWeaponRegistry"/> under the child name that weapon's landmarks declare —
        /// not by the <see cref="Specs"/> table below, and not under any of the clone-generation
        /// names this used to search. So this returned an empty array for it and
        /// <c>HideHeldVisuals</c> hid nothing. Proven in game 2026-07-27: the M1911's world model
        /// stayed lit through an entire first-person session, on screen at the same time as the
        /// animated first-person prop.
        ///
        /// The two systems still do not share a mount. They now agree on one name, through the
        /// landmark resolver that already owns it — deliberately the smaller of the two available
        /// fixes.</summary>
        internal static Renderer[] GetVisualRenderers(GameObject instance)
        {
            if (instance == null)
                return Array.Empty<Renderer>();

            Renderer[] native = GetNativeVisualRenderers(instance);
            if (native.Length > 0)
                return native;

            Transform flamethrower = instance.transform.Find(FlamethrowerVisualChildName);
            if (flamethrower != null)
                return flamethrower.GetComponentsInChildren<Renderer>(true);

            Transform grenadeLauncher = instance.transform.Find(GrenadeLauncherVisualChildName);
            if (grenadeLauncher != null)
                return grenadeLauncher.GetComponentsInChildren<Renderer>(true);

            foreach (VisualSpec spec in Specs)
            {
                Transform visual = instance.transform.Find(spec.ChildName);
                if (visual != null)
                    return visual.GetComponentsInChildren<Renderer>(true);
            }

            return Array.Empty<Renderer>();
        }

        /// <summary>Model renderers under a native weapon's visual root.
        ///
        /// Filtered rather than taken wholesale. That root is also where <see cref="WeaponMuzzleFlash"/>
        /// parents its live flash instances, and those are swept only on the *next* shot — nothing
        /// retires them per frame — so a stale flash from earlier in the session is routinely still
        /// hanging under the root when this runs. That is what the M1911's held renderer count going
        /// 1 -> 11 across a session was: one skinned model plus one un-retired 10-renderer flash, not
        /// instances leaking without bound. Hiding it would disable an effect this method does not own
        /// and park its renderers in the caller's restore map after the instance is gone.
        ///
        /// Mesh and skinned both count. The M1911's model is a single SkinnedMeshRenderer bound to
        /// Root/Hammer/Slider/Trigger/Mag/Safety, so a MeshRenderer-only test would hide nothing here
        /// — the same blind spot <c>DestroyObjectInHand</c> has.</summary>
        private static Renderer[] GetNativeVisualRenderers(GameObject instance)
        {
            Y4NGZWeaponBase native = instance.GetComponent<Y4NGZWeaponBase>();
            WeaponLandmarks landmarks = native != null ? native.Landmarks : null;

            // Authoritative only. HostFor falls back to the mesh node's parent and then to the item
            // root when the named visual root is absent, and hiding every renderer on the item is not
            // what this method promises its caller.
            if (landmarks == null
                || !WeaponLandmarkResolver.ResolvedHostIsAuthoritative(instance, landmarks))
            {
                return Array.Empty<Renderer>();
            }

            Transform root = WeaponLandmarkResolver.HostFor(instance, landmarks);
            if (root == null)
                return Array.Empty<Renderer>();

            List<Renderer> model = new List<Renderer>();
            foreach (Renderer renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                if (!(renderer is MeshRenderer) && !(renderer is SkinnedMeshRenderer))
                    continue;
                if (IsUnderParticleEffect(renderer.transform, root))
                    continue;

                model.Add(renderer);
            }

            return model.Count > 0 ? model.ToArray() : Array.Empty<Renderer>();
        }

        /// <summary>True when this renderer belongs to a particle effect parented under the weapon
        /// rather than to the weapon model. The type test alone is not enough: VFX prefabs commonly
        /// carry a mesh quad or cone alongside their particle systems.</summary>
        private static bool IsUnderParticleEffect(Transform renderer, Transform root)
        {
            for (Transform t = renderer; t != null && t != root; t = t.parent)
            {
                if (t.GetComponent<ParticleSystem>() != null)
                    return true;
            }

            return false;
        }

        private static bool ApplyFlamethrower(GameObject root, ShotgunItem shotgun)
        {
            GameObject prefab = FlamethrowerContentAssets.LoadPropPrefab();
            if (prefab == null || root == null)
                return false;

            Renderer vanillaRenderer = shotgun != null ? shotgun.mainObjectRenderer : null;
            if (vanillaRenderer == null)
                vanillaRenderer = FindLargestWorldRenderer(root, shotgun);
            bool hadVanillaRenderer = vanillaRenderer != null;
            Bounds vanillaBounds = hadVanillaRenderer
                ? vanillaRenderer.bounds
                : new Bounds(root.transform.position, Vector3.one);
            Vector3 vanillaLocalPosition = hadVanillaRenderer
                ? root.transform.InverseTransformPoint(vanillaRenderer.transform.position)
                : Vector3.zero;
            Quaternion vanillaLocalRotation = hadVanillaRenderer
                ? Quaternion.Inverse(root.transform.rotation) * vanillaRenderer.transform.rotation
                : Quaternion.identity;

            RemoveVanillaRenderComponents(root, shotgun);

            GameObject visual = UnityEngine.Object.Instantiate(prefab, root.transform, false);
            visual.name = FlamethrowerVisualChildName;
            FlamethrowerContentAssets.ApplyRuntimeWeaponMaterial(visual);
            int worldVisualLayer = hadVanillaRenderer ? vanillaRenderer.gameObject.layer : root.layer;
            SetLayerRecursive(visual.transform, worldVisualLayer);

            if (hadVanillaRenderer)
            {
                visual.transform.localPosition = vanillaLocalPosition;
                visual.transform.localRotation = vanillaLocalRotation;
            }

            Bounds authoredBounds = CombinedBounds(visual);
            float authoredLongest = LongestAxis(authoredBounds.size);
            float vanillaLongest = LongestAxis(vanillaBounds.size);
            float vanillaFitScale = authoredLongest > 0.0001f && vanillaLongest > 0.0001f
                ? vanillaLongest / authoredLongest
                : 1f;

            // THE WORLD SIZE IS DECLARED, NOT MEASURED OFF THE VANILLA RENDERER (#324, second
            // pass). `vanillaRenderer.bounds` is a world-space AABB of an inactive staged prefab,
            // so its longest axis depends on how that renderer happens to be oriented and on
            // which mods touched the vanilla shotgun before us. Three profiles logged three
            // different answers for the same weapon — 1.375, 1.19 and 0.81 m — and the 0.81 m
            // run is the shrunken prop in the 2026-09-02 screenshot. The third-person carrier
            // solves both palm seats at `FixedVisualScale` (1.2326 world/model), so any other
            // world size leaves the support hand off the side handle by construction. Mount at
            // the landmark scale divided by the clone root's inherited scale; the vanilla fit is
            // kept only as a logged cross-check.
            WeaponLandmarks landmarks = WeaponLandmarkCatalog.Flamethrower;
            float inheritedScale = LongestAxis(visual.transform.lossyScale);
            float scale = landmarks != null && landmarks.UsesFixedVisualScale && inheritedScale > 0.0001f
                ? landmarks.FixedVisualScale / inheritedScale
                : vanillaFitScale;
            visual.transform.localScale = Vector3.one * scale;

            Bounds scaledBounds = CombinedBounds(visual);
            visual.transform.position += vanillaBounds.center - scaledBounds.center;

            if (shotgun != null)
            {
                DeactivateRenderer(shotgun.shotgunShellLeft);
                DeactivateRenderer(shotgun.shotgunShellRight);
                DeactivateRenderer(shotgun.shotgunShellInHand);
                shotgun.mainObjectRenderer = visual.GetComponentInChildren<MeshRenderer>(true);
            }

            float worldLongest = LongestAxis(scaledBounds.size);
            Plugin.Log?.LogInfo(
                $"[Flamethrower] world prop mounted (autoScale={scale:0.###}, landmarkScale={landmarks?.FixedVisualScale ?? 0f:0.####}, " +
                $"inherited={inheritedScale:0.####}, worldLongest={worldLongest:0.###}, vanillaFitScale={vanillaFitScale:0.###}, " +
                $"authoredLongest={authoredLongest:0.###}, vanillaLongest={vanillaLongest:0.###}, rootLayer={root.layer}, " +
                $"visualLayer={worldVisualLayer}, localPosition={FormatVector(visual.transform.localPosition)}).");
            if (Mathf.Abs(vanillaFitScale - scale) > scale * 0.05f)
            {
                Plugin.Log?.LogWarning(
                    "[Flamethrower] vanilla renderer bounds disagree with the declared world size " +
                    $"(vanillaFitScale={vanillaFitScale:0.###} vs landmark {scale:0.###}); the declared size ships.");
            }
            return true;
        }

        // ApplyCrossbow removed with the weapon on 2026-08-04 (#150).

        private static bool ApplyGrenadeLauncher(GameObject root, ShotgunItem shotgun)
        {
            GameObject prefab = GrenadeLauncherContentAssets.LoadPropPrefab();
            if (prefab == null || root == null)
                return false;

            Renderer vanillaRenderer = shotgun != null ? shotgun.mainObjectRenderer : null;
            if (vanillaRenderer == null)
                vanillaRenderer = FindLargestWorldRenderer(root, shotgun);
            bool hadVanillaRenderer = vanillaRenderer != null;
            Bounds vanillaBounds = hadVanillaRenderer
                ? vanillaRenderer.bounds
                : new Bounds(root.transform.position, Vector3.one);
            Vector3 vanillaLocalPosition = hadVanillaRenderer
                ? root.transform.InverseTransformPoint(vanillaRenderer.transform.position)
                : Vector3.zero;
            Quaternion vanillaLocalRotation = hadVanillaRenderer
                ? Quaternion.Inverse(root.transform.rotation) * vanillaRenderer.transform.rotation
                : Quaternion.identity;

            RemoveVanillaRenderComponents(root, shotgun);

            GameObject visual = UnityEngine.Object.Instantiate(prefab, root.transform, false);
            visual.name = GrenadeLauncherVisualChildName;
            GrenadeLauncherContentAssets.ApplyRuntimeWeaponMaterial(visual);
            int worldVisualLayer = hadVanillaRenderer ? vanillaRenderer.gameObject.layer : root.layer;
            SetLayerRecursive(visual.transform, worldVisualLayer);

            if (hadVanillaRenderer)
            {
                visual.transform.localPosition = vanillaLocalPosition;
                visual.transform.localRotation = vanillaLocalRotation;
            }

            Bounds authoredBounds = CombinedBounds(visual);
            float authoredLongest = LongestAxis(authoredBounds.size);
            float vanillaLongest = LongestAxis(vanillaBounds.size);
            float scale = authoredLongest > 0.0001f && vanillaLongest > 0.0001f
                ? vanillaLongest / authoredLongest
                : 1f;
            visual.transform.localScale = Vector3.one * scale;

            Bounds scaledBounds = CombinedBounds(visual);
            visual.transform.position += vanillaBounds.center - scaledBounds.center;

            if (shotgun != null)
            {
                DeactivateRenderer(shotgun.shotgunShellLeft);
                DeactivateRenderer(shotgun.shotgunShellRight);
                DeactivateRenderer(shotgun.shotgunShellInHand);
                shotgun.mainObjectRenderer = visual.GetComponentInChildren<MeshRenderer>(true);
            }

            Plugin.Log?.LogInfo(
                $"[GrenadeLauncher] world prop mounted (autoScale={scale:0.###}, authoredLongest={authoredLongest:0.###}, " +
                $"vanillaLongest={vanillaLongest:0.###}, rootLayer={root.layer}, visualLayer={worldVisualLayer}, " +
                $"localPosition={FormatVector(visual.transform.localPosition)}).");
            return true;
        }

        private static Renderer FindLargestWorldRenderer(GameObject root, ShotgunItem shotgun)
        {
            Renderer best = null;
            float bestSize = 0f;
            foreach (Renderer renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                if (renderer == null || IsShotgunShellRenderer(renderer as MeshRenderer, shotgun))
                    continue;

                Mesh mesh = GetRendererMesh(renderer);
                if (mesh == null)
                    continue;

                float size = LongestAxis(Vector3.Scale(mesh.bounds.size, renderer.transform.lossyScale));
                if (size > bestSize)
                {
                    best = renderer;
                    bestSize = size;
                }
            }

            return best;
        }

        private static Bounds CombinedBounds(GameObject root)
        {
            Renderer[] renderers = root.GetComponentsInChildren<Renderer>(true);
            if (renderers.Length == 0)
                return new Bounds(root.transform.position, Vector3.one);
            Bounds bounds = renderers[0].bounds;
            for (int i = 1; i < renderers.Length; i++)
                bounds.Encapsulate(renderers[i].bounds);
            return bounds;
        }

        private static void SetLayerRecursive(Transform root, int layer)
        {
            root.gameObject.layer = layer;
            for (int i = 0; i < root.childCount; i++)
                SetLayerRecursive(root.GetChild(i), layer);
        }

        internal static Renderer[] GetHeavyShotgunVisualRenderers(GameObject instance)
        {
            return GetVisualRenderers(instance);
        }

        internal static Material GetMaterial(string configId)
        {
            VisualSpec spec = SpecFor(configId);
            EnsureLoaded(spec);
            return spec?.Material;
        }

        internal static Material GetHeavyShotgunMaterial()
        {
            return GetMaterial(WeaponCatalog.HeavyShotgunId);
        }

        /// <summary>Seat the world model so its authored grip lands on the item root.
        ///
        /// Before 2026-07-24 this wrote the config Pos/Euler straight onto the transform, and both
        /// defaulted to zero — so the model sat at the root's identity frame. The FBXs author their
        /// guns roughly 180 deg yawed and 300 deg rolled away from that, with the grip ~9 cm behind
        /// the weapon origin, which is exactly the "rolled sideways and floating forward of the
        /// hands" seen in the 2026-07-24 multiplayer recordings. The grip frame now supplies the
        /// mount and the config values are a nudge on top, so live retuning still works.</summary>
        private static void ApplyTransform(VisualSpec spec, Transform t)
        {
            float scale = spec.Scale != null ? spec.Scale() : 1f;
            float cfg = scale <= 0f ? 1f : scale;
            float worldScale = spec.AutoScale * cfg;

            // Inverse of the grip pose puts the weapon where the hand holding it would be.
            // The offset rides the same auto-scale as the mesh, or it drifts as the gun resizes.
            Quaternion gripMount = Quaternion.Inverse(Quaternion.Euler(spec.GripEuler));
            Vector3 gripOffset = gripMount * (-spec.GripPos) * worldScale;

            Vector3 cfgPos = spec.Pos != null ? spec.Pos() : Vector3.zero;
            Vector3 cfgEuler = spec.Euler != null ? spec.Euler() : Vector3.zero;

            // Post-multiply so a config nudge turns the gun about its own axes, not the root's.
            t.localRotation = gripMount * Quaternion.Euler(cfgEuler);
            t.localPosition = gripOffset + cfgPos;
            t.localScale = Vector3.one * worldScale;

            Plugin.Log?.LogInfo(
                $"[Y4NGZWeapons] {spec.Label} visual seated: gripMount={FormatVector(gripMount.eulerAngles)}, " +
                $"gripOffset={FormatVector(gripOffset)}, cfgPos={FormatVector(cfgPos)}, cfgEuler={FormatVector(cfgEuler)}, " +
                $"worldScale={worldScale:0.####} -> localPos={FormatVector(t.localPosition)}, " +
                $"localEuler={FormatVector(t.localEulerAngles)}.");
        }

        /// <summary>Ratio that makes our gun's longest axis equal the vanilla shotgun body's longest axis,
        /// so it fits LC's hand out of the box regardless of the FBX's authored units.</summary>
        private static float ComputeAutoScale(
            Mesh ourMesh,
            GameObject root,
            ShotgunItem shotgun,
            out Vector3 rootLossyScale,
            out float vanWorldLongest,
            out float ourMeshLongest,
            out string referenceBranch)
        {
            rootLossyScale = root != null ? root.transform.lossyScale : Vector3.one;
            vanWorldLongest = 0f;
            ourMeshLongest = LongestAxis(ourMesh.bounds.size);
            referenceBranch = "last-resort";

            if (ourMeshLongest < 1e-5f)
                return 1f;

            float rootLongest = LongestAxis(rootLossyScale);
            if (rootLongest < 1e-5f)
                return 1f;

            Renderer van = shotgun != null ? shotgun.mainObjectRenderer : null;
            Mesh vm = GetRendererMesh(van);
            if (vm != null)
                referenceBranch = "mainObjectRenderer";

            // Fallback: largest mesh renderer on the clone (the gun body).
            if (vm == null && root != null)
            {
                float best = 0f;
                foreach (Renderer r in root.GetComponentsInChildren<Renderer>(true))
                {
                    Mesh m = GetRendererMesh(r);
                    if (m == null)
                        continue;
                    float l = LongestAxis(Vector3.Scale(m.bounds.size, r.transform.lossyScale));
                    if (l > best) { best = l; van = r; vm = m; referenceBranch = "fallback-largest"; }
                }
            }

            if (van == null || vm == null)
            {
                vanWorldLongest = 1.4f; // last-resort: assume a ~1.4-unit shotgun
                return vanWorldLongest / (rootLongest * ourMeshLongest);
            }

            vanWorldLongest = LongestAxis(Vector3.Scale(vm.bounds.size, van.transform.lossyScale));
            if (vanWorldLongest > 1e-5f)
                return vanWorldLongest / (rootLongest * ourMeshLongest);

            referenceBranch = "last-resort";
            vanWorldLongest = 1.4f;
            return vanWorldLongest / (rootLongest * ourMeshLongest);
        }

        private static Mesh GetRendererMesh(Renderer r)
        {
            if (r == null)
                return null;
            var mf = r.GetComponent<MeshFilter>();
            if (mf != null && mf.sharedMesh != null)
                return mf.sharedMesh;
            return r is SkinnedMeshRenderer smr ? smr.sharedMesh : null;
        }

        private static float LongestAxis(Vector3 v)
        {
            return Mathf.Max(v.x, Mathf.Max(v.y, v.z));
        }

        private static string FormatVector(Vector3 v)
        {
            return $"({v.x:0.###}, {v.y:0.###}, {v.z:0.###})";
        }

        private static void RemoveVanillaRenderComponents(GameObject root, ShotgunItem shotgun)
        {
            if (root == null)
                return;

            foreach (MeshRenderer renderer in root.GetComponentsInChildren<MeshRenderer>(true))
            {
                if (renderer == null || IsShotgunShellRenderer(renderer, shotgun))
                    continue;

                MeshFilter filter = renderer.GetComponent<MeshFilter>();
                if (filter != null)
                    UnityEngine.Object.Destroy(filter);

                UnityEngine.Object.Destroy(renderer);
            }

            foreach (SkinnedMeshRenderer renderer in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (renderer != null)
                    renderer.gameObject.SetActive(false);
            }
        }

        private static bool IsShotgunShellRenderer(MeshRenderer renderer, ShotgunItem shotgun)
        {
            return shotgun != null
                && (renderer == shotgun.shotgunShellLeft
                    || renderer == shotgun.shotgunShellRight
                    || renderer == shotgun.shotgunShellInHand);
        }

        private static void DeactivateRenderer(Renderer r)
        {
            if (r != null)
                r.gameObject.SetActive(false);
        }

    }
}
