using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using UnityEngine;
using Y4NGZUpgrades.Weapons.Control;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Capture net drawn round any snared monster or player. Subscribes to
    /// <see cref="EnemyControlEffects.ChannelVisualChanged"/> and
    /// <see cref="PlayerControlEffects.PlayerVisualChanged"/> for <see cref="ControlEffectKind.NetSnare"/>:
    /// a rope net woven tight round the hull of the target's drawn body (<see cref="NetWrapWeave"/>), following
    /// its root bone with the target's rotation and re-measured twice as the pinned pose settles (rewoven when
    /// the settled body's box has changed, <see cref="NetGunRules.WrapNeedsRefit"/>), or without the nets bundle a
    /// wobbling sphere shell; creaks while active and bursts into snapping rope fragments +
    /// <c>netgun_snap_free</c> SFX when the target breaks free. The local player's own net is the same net
    /// pushed out round their first-person camera (<see cref="EyeZone"/>), so they look out through it.
    /// </summary>
    internal sealed class NetWrapVisual : MonoBehaviour
    {
        private static bool _subscribed;
        private static Material _wrapMat;
        private static readonly Dictionary<EnemyAI, NetWrapVisual> EnemyWraps = new Dictionary<EnemyAI, NetWrapVisual>();
        private static readonly Dictionary<PlayerControllerB, NetWrapVisual> PlayerWraps = new Dictionary<PlayerControllerB, NetWrapVisual>();
        private static readonly List<Renderer> RendererBuffer = new List<Renderer>();
        private static readonly List<Vector3> VertexBuffer = new List<Vector3>();
        private static Mesh _bakeMesh;
        private static readonly NetWrapWeave Weave = new NetWrapWeave();
        /// <summary>Root-local points of the last <see cref="MeasureBody"/>, <see cref="BodyPointCount"/> of them.</summary>
        private static float[] BodyX = Array.Empty<float>();
        private static float[] BodyY = Array.Empty<float>();
        private static float[] BodyZ = Array.Empty<float>();
        private static int BodyPointCount;

        private Transform _shell;
        private Vector3 _baseScale;
        private float _phase;
        private float _nextCreakAt;
        private bool _isLocalPlayer;
        private Transform _target;
        private EnemyAI _enemy;
        private PlayerControllerB _player;
        private Transform _anchor;
        private Vector3 _anchorOffset;
        private Vector3 _fittedBody;
        private MeshFilter _filter;
        private Mesh _fittedMesh;
        private float _ropeScale;
        private float _caughtAt;
        private int _settleSteps;
        private Vector3 _caughtBoxCentre;
        private Vector3 _caughtAnchorLocal;

        internal static void EnsureSubscribed()
        {
            if (_subscribed)
                return;
            _subscribed = true;
            EnemyControlEffects.ChannelVisualChanged += OnEnemyChannelChanged;
            PlayerControlEffects.PlayerVisualChanged += OnPlayerChannelChanged;
            _ = NetGunNetAssets.RopeMaterial;
        }

        private static void OnEnemyChannelChanged(EnemyAI enemy, ControlEffectKind kind, bool active)
        {
            if (kind != ControlEffectKind.NetSnare || enemy == null)
                return;

            if (active)
            {
                if (!EnemyWraps.TryGetValue(enemy, out NetWrapVisual wrap) || wrap == null)
                {
                    wrap = Attach(enemy.transform, enemy, null, isLocalPlayer: false);
                    EnemyWraps[enemy] = wrap;
                }
            }
            else if (EnemyWraps.TryGetValue(enemy, out NetWrapVisual wrap))
            {
                EnemyWraps.Remove(enemy);
                if (wrap != null)
                    wrap.BreakFree();
            }
        }

        private static void OnPlayerChannelChanged(PlayerControllerB player, ControlEffectKind kind, bool active)
        {
            if (kind != ControlEffectKind.NetSnare || player == null)
                return;

            bool isLocal = player == GameNetworkManager.Instance?.localPlayerController;
            if (active)
            {
                if (!PlayerWraps.TryGetValue(player, out NetWrapVisual wrap) || wrap == null)
                {
                    wrap = Attach(player.transform, null, player, isLocalPlayer: isLocal);
                    PlayerWraps[player] = wrap;
                }
            }
            else if (PlayerWraps.TryGetValue(player, out NetWrapVisual wrap))
            {
                PlayerWraps.Remove(player);
                if (wrap != null)
                    wrap.BreakFree();
            }
        }

        private static NetWrapVisual Attach(Transform target, EnemyAI enemy, PlayerControllerB player, bool isLocalPlayer)
        {
            if (NetGunNetAssets.RopeMaterial != null)
                return AttachFitted(target, enemy, player, isLocalPlayer);

            // The sphere shell would cover the local player's own camera, so only the others get one.
            Bounds measured = default;
            if (!isLocalPlayer)
                measured = MeasureBody(target, enemy, player).Box;

            var host = new GameObject("Y4NGZ_NetWrapVisual");
            host.transform.SetParent(target, false);
            NetWrapVisual vis = host.AddComponent<NetWrapVisual>();
            vis._isLocalPlayer = isLocalPlayer;
            vis._phase = UnityEngine.Random.Range(0f, 6.28f);
            vis._nextCreakAt = Time.time + UnityEngine.Random.Range(1.2f, 2.2f);

            if (!isLocalPlayer)
            {
                GameObject shell = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                shell.name = "NetShell";
                shell.transform.SetParent(host.transform, false);
                shell.transform.localPosition = measured.center;
                Vector3 sz = measured.size;
                Vector3 scale = new Vector3(
                    Mathf.Clamp(sz.x * 1.12f, 0.55f, 3.2f),
                    Mathf.Clamp(sz.y * 1.06f, 0.70f, 3.8f),
                    Mathf.Clamp(sz.z * 1.12f, 0.55f, 3.2f));
                shell.transform.localScale = scale;
                Destroy(shell.GetComponent<Collider>());

                MeshRenderer mr = shell.GetComponent<MeshRenderer>();
                if (mr != null)
                {
                    mr.sharedMaterial = GetOrBuildWrapMaterial();
                    mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    mr.receiveShadows = false;
                }
                vis._shell = shell.transform;
                vis._baseScale = scale;
            }
            return vis;
        }

        /// <summary>
        /// The rope net woven round <paramref name="target"/>'s drawn body at world scale 1
        /// (<see cref="NetWrapWeave"/>). From <see cref="LateUpdate"/> it follows the drawn body's root bone with
        /// the target's rotation and re-measures the body twice as the pinned pose settles.
        /// </summary>
        private static NetWrapVisual AttachFitted(Transform target, EnemyAI enemy, PlayerControllerB player, bool isLocalPlayer)
        {
            long measureStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            BodyMeasure measure = MeasureBody(target, enemy, player);
            double measureMs = MillisecondsSince(measureStarted);
            Vector3 scale = AbsScale(target);
            Vector3 size = Vector3.Scale(measure.Box.size, scale);

            var net = new GameObject("Y4NGZ_NetWrap");
            NetWrapVisual vis = net.AddComponent<NetWrapVisual>();
            vis._filter = net.AddComponent<MeshFilter>();
            net.AddComponent<MeshRenderer>().sharedMaterial = NetGunNetAssets.RopeMaterial;
            vis._isLocalPlayer = isLocalPlayer;
            vis._target = target;
            vis._enemy = enemy;
            vis._player = player;
            vis._anchor = measure.Anchor != null ? measure.Anchor : target;
            vis._ropeScale = NetGunNetAssets.RopeWidthScale;

            long weaveStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            Vector3 centre = vis.Reweave(measure, scale);
            double weaveMs = MillisecondsSince(weaveStarted);

            vis._caughtAt = Time.time;
            vis._caughtBoxCentre = measure.Box.center;
            vis._caughtAnchorLocal = target.InverseTransformPoint(vis.AnchorPosition);
            vis._nextCreakAt = Time.time + UnityEngine.Random.Range(1.2f, 2.2f);
            vis.Follow();

            Plugin.Log?.LogInfo(
                $"[Y4NGZNetGun] net wrap on {target.name} at catch: body {Xyz(size)} m from " +
                (measure.Renderers > 0
                    ? $"{measure.Renderers} renderers ({measure.Skinned} skinned, {measure.Points} points)"
                    : "default box") +
                $", {Woven()}, rope x{vis._ropeScale:F2}; {vis.Placement(centre)}; " +
                $"measure {measureMs:F2} ms, weave {weaveMs:F2} ms");
            return vis;
        }

        /// <summary>
        /// Weaves a net round <paramref name="measure"/>'s body points (its box corners when it has none) at
        /// this world scale, swaps its mesh in for the current one and re-anchors on the body box's centre,
        /// which it returns in world space.
        /// </summary>
        private Vector3 Reweave(in BodyMeasure measure, Vector3 scale)
        {
            if (measure.Points == 0)
                WriteBoxCorners(measure.Box);
            Weave.Weave(BodyX, BodyY, BodyZ, BodyPointCount, scale.x, scale.y, scale.z,
                NetGunRules.WrapRopeRadiusMeters * _ropeScale, EyeZone(scale));
            Mesh mesh = NetGunNetAssets.BuildWrapMesh(Weave);
            _filter.sharedMesh = mesh;
            if (_fittedMesh != null)
                Destroy(_fittedMesh);
            _fittedMesh = mesh;
            _baseScale = new Vector3(Weave.NetX, Weave.NetY, Weave.NetZ);
            _fittedBody = new Vector3(Weave.BodyX, Weave.BodyY, Weave.BodyZ);
            return Recentre(new Vector3(Weave.BodyCentreX, Weave.BodyCentreY, Weave.BodyCentreZ), scale);
        }

        /// <summary>
        /// What the local player's own net keeps clear, in the target's frame: their first-person camera and
        /// the way it travels when they crouch or stand up, <see cref="NetGunRules.WrapEyeClearMeters"/> round.
        /// Nothing for anyone else's net.
        /// </summary>
        private NetWrapWeave.ClearZone EyeZone(Vector3 scale)
        {
            if (!_isLocalPlayer || _player == null || _player.gameplayCamera == null)
                return default;
            Vector3 eye = _target.InverseTransformPoint(_player.gameplayCamera.transform.position);
            float travel = Unscale(NetGunRules.WrapEyeCrouchMeters, scale.y);
            return new NetWrapWeave.ClearZone(
                eye.x, eye.y, eye.y + (_player.isCrouching ? travel : -travel), eye.z, NetGunRules.WrapEyeClearMeters);
        }

        /// <summary>
        /// Re-anchors the follow offset on a body box centre given in metres in the target's frame at this world
        /// scale and returns that centre in world space.
        /// </summary>
        private Vector3 Recentre(Vector3 centreMetres, Vector3 scale)
        {
            var centre = new Vector3(
                Unscale(centreMetres.x, scale.x), Unscale(centreMetres.y, scale.y), Unscale(centreMetres.z, scale.z));
            Vector3 centreWorld = _target.TransformPoint(centre);
            _anchorOffset = Quaternion.Inverse(_target.rotation) * (centreWorld - AnchorPosition);
            return centreWorld;
        }

        /// <summary>Metres along a target axis in its local units; 0 on an axis scaled to nothing.</summary>
        private static float Unscale(float metres, float scale) => scale > 1e-6f ? metres / scale : 0f;

        /// <summary>
        /// Re-measures the body once the pinned pose has settled. Weaves a new net when
        /// <see cref="NetGunRules.WrapNeedsRefit"/> says the settled body's box has changed from the one the net
        /// was woven round, else moves the net onto the settled box's centre. Without anything drawn it keeps
        /// the net as it is.
        /// </summary>
        private void Resettle()
        {
            Vector3 netWas = FollowPosition;
            long measureStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            BodyMeasure measure = MeasureBody(_target, _enemy, _player);
            double measureMs = MillisecondsSince(measureStarted);
            float since = Time.time - _caughtAt;
            if (measure.Renderers == 0)
            {
                Plugin.Log?.LogInfo(
                    $"[Y4NGZNetGun] net wrap on {_target.name} settled at {since:F1} s: nothing drawn, kept the net; measure {measureMs:F2} ms");
                return;
            }

            Vector3 scale = AbsScale(_target);
            Vector3 size = Vector3.Scale(measure.Box.size, scale);
            Vector3 wovenRound = _fittedBody;
            bool reweave = NetGunRules.WrapNeedsRefit(wovenRound.x, wovenRound.y, wovenRound.z, size.x, size.y, size.z);
            long weaveStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            Vector3 centre = reweave ? Reweave(measure, scale) : Recentre(Vector3.Scale(measure.Box.center, scale), scale);
            double weaveMs = MillisecondsSince(weaveStarted);

            float bodyMoved = Vector3.Scale(measure.Box.center - _caughtBoxCentre, scale).magnitude;
            float anchorMoved = Vector3.Scale(_target.InverseTransformPoint(AnchorPosition) - _caughtAnchorLocal, scale).magnitude;
            int sharePercent = Mathf.RoundToInt(NetGunRules.WrapRefitShare * 100f);
            string decision = reweave
                ? $"rewoven, the body changed by more than {sharePercent}% from {Xyz(wovenRound)} m: {Woven()}"
                : $"kept, the body is within {sharePercent}% of {Xyz(wovenRound)} m";
            Plugin.Log?.LogInfo(
                $"[Y4NGZNetGun] net wrap on {_target.name} settled at {since:F1} s: body {Xyz(size)} m; {Placement(centre)}; " +
                $"in the root's frame since the catch the body centre moved {bodyMoved:F2} m and the anchor {anchorMoved:F2} m; " +
                $"the net was {(netWas - centre).magnitude:F2} m off the body; " +
                $"{decision}; measure {measureMs:F2} ms, weave {weaveMs:F2} ms");
        }

        private Vector3 AnchorPosition => _anchor != null ? _anchor.position : _target.position;

        private Vector3 FollowPosition => AnchorPosition + _target.rotation * _anchorOffset;

        private void Follow() => transform.SetPositionAndRotation(FollowPosition, _target.rotation);

        private string Placement(Vector3 bodyCentre) =>
            $"root {Xyz(_target.position)} yaw {_target.eulerAngles.y:F0}, " +
            $"anchor {(_anchor != null ? _anchor.name : "none")} {Xyz(AnchorPosition)}, body centre {Xyz(bodyCentre)}";

        /// <summary>The last woven net, as the log prints it: its size, its ratio to the body per axis and its mesh.</summary>
        private static string Woven() =>
            $"net ({Weave.NetX:F2},{Weave.NetY:F2},{Weave.NetZ:F2}) m, " +
            $"x{Weave.NetX / Mathf.Max(Weave.BodyX, 1e-6f):F2} wide, x{Weave.NetY / Mathf.Max(Weave.BodyY, 1e-6f):F2} high, " +
            $"x{Weave.NetZ / Mathf.Max(Weave.BodyZ, 1e-6f):F2} long, {Weave.Rows} rows {Weave.RowStep:F2} m apart, " +
            $"{Weave.Knots} knots {Weave.NarrowestCell:F2}-{Weave.WidestCell:F2} m apart, ridge {Weave.RidgeHalfLength * 2f:F2} m, " +
            $"{Weave.VertexCount} vertices" +
            (float.IsPositiveInfinity(Weave.ClearDistance) ? "" : $", no rope within {Weave.ClearDistance:F2} m of the own camera's travel");

        private static string Xyz(Vector3 v) => $"({v.x:F2},{v.y:F2},{v.z:F2})";

        private static Vector3 AbsScale(Transform t)
        {
            Vector3 s = t.lossyScale;
            return new Vector3(Mathf.Abs(s.x), Mathf.Abs(s.y), Mathf.Abs(s.z));
        }

        private static double MillisecondsSince(long started) =>
            (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        private void Update()
        {
            if (_shell != null)
            {
                _phase += Time.deltaTime * 7.5f;
                float wob = 1f + 0.035f * Mathf.Sin(_phase);
                _shell.localScale = new Vector3(_baseScale.x * wob, _baseScale.y * (2f - wob), _baseScale.z * wob);
            }

            if (Time.time >= _nextCreakAt)
            {
                _nextCreakAt = Time.time + UnityEngine.Random.Range(1.8f, 2.8f);
                AudioClip creak = WeaponSoundRegistry.GetEffectClip("netgun_struggle_creak");
                if (creak != null)
                    AudioSource.PlayClipAtPoint(creak, transform.position, _isLocalPlayer ? 0.55f : 0.45f);
            }
        }

        private void LateUpdate()
        {
            if (_fittedMesh == null)
                return;
            if (_target == null)
            {
                Destroy(gameObject);
                return;
            }
            if (_settleSteps < 2 && Time.time >= _caughtAt
                + (_settleSteps == 0 ? NetGunRules.WrapFirstSettleSeconds : NetGunRules.WrapSecondSettleSeconds))
            {
                _settleSteps++;
                Resettle();
            }
            Follow();
        }

        private void OnDestroy()
        {
            if (_fittedMesh != null)
                Destroy(_fittedMesh);
        }

        private void BreakFree()
        {
            bool drawn = _shell != null || _fittedMesh != null;
            Vector3 pos = _shell != null ? _shell.position
                : _fittedMesh != null ? transform.position
                : transform.position + Vector3.up * 0.9f;
            AudioClip snap = WeaponSoundRegistry.GetEffectClip("netgun_snap_free");
            if (snap != null)
                AudioSource.PlayClipAtPoint(snap, pos, 0.90f);
            SpawnSnapBurst(pos, drawn ? Mathf.Clamp(_baseScale.magnitude * 0.5f, 0.7f, 1.8f) : 0.9f);
            Destroy(gameObject);
        }

        internal static void SpawnSnapBurst(Vector3 origin, float scale)
        {
            try
            {
                Material mat = GetOrBuildWrapMaterial();
                for (int i = 0; i < 6; i++)
                {
                    var frag = GameObject.CreatePrimitive(PrimitiveType.Quad);
                    frag.name = "Y4NGZ_NetSnapFrag";
                    frag.transform.position = origin + UnityEngine.Random.insideUnitSphere * (0.25f * scale);
                    frag.transform.rotation = UnityEngine.Random.rotation;
                    frag.transform.localScale = Vector3.one * (0.26f * scale);
                    Destroy(frag.GetComponent<Collider>());
                    MeshRenderer mr = frag.GetComponent<MeshRenderer>();
                    if (mr != null && mat != null) mr.sharedMaterial = mat;

                    SnapFragment sf = frag.AddComponent<SnapFragment>();
                    sf.Velocity = (UnityEngine.Random.onUnitSphere + Vector3.up * 0.5f).normalized * UnityEngine.Random.Range(1.8f, 3.6f);
                    sf.Spin = UnityEngine.Random.insideUnitSphere * 360f;
                    sf.Life = UnityEngine.Random.Range(0.55f, 0.85f);
                }
            }
            catch { }
        }

        private sealed class SnapFragment : MonoBehaviour
        {
            public Vector3 Velocity;
            public Vector3 Spin;
            public float Life;

            private void Update()
            {
                float dt = Time.deltaTime;
                Life -= dt;
                if (Life <= 0f) { Destroy(gameObject); return; }
                Velocity.y -= 9.8f * dt;
                transform.position += Velocity * dt;
                transform.Rotate(Spin * dt);
                transform.localScale *= Mathf.Clamp01(1f - dt * 1.4f);
            }
        }

        /// <summary>What <see cref="MeasureBody"/> found: the root-local body box, the drawn body's root bone (null without a skinned renderer) and counts.</summary>
        private struct BodyMeasure
        {
            internal Bounds Box;
            internal Transform Anchor;
            internal int Renderers;
            internal int Skinned;
            internal int Points;
        }

        /// <summary>
        /// Body box in <paramref name="root"/>'s local space from the caught target's drawn body: an enemy's
        /// renderers on layers the local gameplay camera draws, a player's third-person body and its LODs on
        /// any layer (the local player's own body sits on a layer their camera skips). Skinned
        /// renderers count their current posed vertices, mesh renderers their mesh box corners; every point
        /// lands in <see cref="BodyX"/>/<see cref="BodyY"/>/<see cref="BodyZ"/>. The anchor is the root bone
        /// of the skinned renderer with the most vertices. Without any renderer, a default standing body box.
        /// </summary>
        private static BodyMeasure MeasureBody(Transform root, EnemyAI enemy, PlayerControllerB player)
        {
            var measure = new BodyMeasure();
            BodyPointCount = 0;
            int anchorVertices = 0;
            PlayerControllerB local = GameNetworkManager.Instance != null ? GameNetworkManager.Instance.localPlayerController : null;
            int cameraMask = local != null && local.gameplayCamera != null ? local.gameplayCamera.cullingMask : ~0;
            Matrix4x4 toRoot = root.worldToLocalMatrix;
            var min = new Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            Vector3 max = -min;
            if (enemy != null)
            {
                enemy.GetComponentsInChildren(false, RendererBuffer);
                for (int i = 0; i < RendererBuffer.Count; i++)
                    EncapsulateRenderer(toRoot, RendererBuffer[i], cameraMask, ref min, ref max, ref measure, ref anchorVertices);
                RendererBuffer.Clear();
            }
            else if (player != null)
            {
                EncapsulateRenderer(toRoot, player.thisPlayerModel, ~0, ref min, ref max, ref measure, ref anchorVertices);
                EncapsulateRenderer(toRoot, player.thisPlayerModelLOD1, ~0, ref min, ref max, ref measure, ref anchorVertices);
                EncapsulateRenderer(toRoot, player.thisPlayerModelLOD2, ~0, ref min, ref max, ref measure, ref anchorVertices);
            }
            measure.Points = BodyPointCount;
            if (measure.Renderers == 0)
                measure.Box = new Bounds(new Vector3(0f, 0.9f, 0f), new Vector3(0.8f, 1.6f, 0.8f));
            else
                measure.Box.SetMinMax(min, max);
            return measure;
        }

        /// <summary>
        /// Grows <paramref name="min"/>/<paramref name="max"/> in root space by one drawn renderer and adds its
        /// points. A skinned renderer is baked with useScale true, so its vertices sit in the renderer's unscaled
        /// local space and the full localToWorldMatrix applies; a mesh renderer adds the eight corners of its mesh
        /// box through its full transform. Disabled, hidden, inactive or camera-culled renderers and
        /// every other renderer kind add nothing.
        /// </summary>
        private static void EncapsulateRenderer(Matrix4x4 toRoot, Renderer r, int cameraMask,
            ref Vector3 min, ref Vector3 max, ref BodyMeasure measure, ref int anchorVertices)
        {
            if (r == null || !r.enabled || r.forceRenderingOff || !r.gameObject.activeInHierarchy
                || (cameraMask & (1 << r.gameObject.layer)) == 0)
                return;

            Transform t = r.transform;
            if (r is SkinnedMeshRenderer smr)
            {
                if (smr.sharedMesh == null)
                    return;
                if (_bakeMesh == null)
                    _bakeMesh = new Mesh { name = "Y4NGZ_NetWrapBodyBake", hideFlags = HideFlags.HideAndDontSave };
                _bakeMesh.Clear();
                smr.BakeMesh(_bakeMesh, true);
                _bakeMesh.GetVertices(VertexBuffer);
                Matrix4x4 m = toRoot * t.localToWorldMatrix;
                int vertices = VertexBuffer.Count;
                if (vertices == 0)
                    return;
                ReserveBodyPoints(vertices);
                for (int i = 0; i < vertices; i++)
                    AddBodyPoint(m.MultiplyPoint3x4(VertexBuffer[i]), ref min, ref max);
                VertexBuffer.Clear();
                measure.Skinned++;
                if (vertices > anchorVertices)
                {
                    anchorVertices = vertices;
                    measure.Anchor = smr.rootBone != null ? smr.rootBone : t;
                }
            }
            else if (r is MeshRenderer && r.TryGetComponent(out MeshFilter filter) && filter.sharedMesh != null)
            {
                AddBoxCorners(toRoot * t.localToWorldMatrix, filter.sharedMesh.bounds, ref min, ref max);
            }
            else
            {
                return;
            }
            measure.Renderers++;
        }

        private static void ReserveBodyPoints(int more)
        {
            int needed = BodyPointCount + more;
            if (needed <= BodyX.Length)
                return;
            int length = Math.Max(needed, BodyX.Length * 2);
            Array.Resize(ref BodyX, length);
            Array.Resize(ref BodyY, length);
            Array.Resize(ref BodyZ, length);
        }

        /// <summary>Adds the eight corners of <paramref name="box"/> through <paramref name="m"/> as body points.</summary>
        private static void AddBoxCorners(Matrix4x4 m, Bounds box, ref Vector3 min, ref Vector3 max)
        {
            Vector3 c = box.center, e = box.extents;
            ReserveBodyPoints(8);
            for (int corner = 0; corner < 8; corner++)
            {
                AddBodyPoint(m.MultiplyPoint3x4(new Vector3(
                    (corner & 1) == 0 ? c.x - e.x : c.x + e.x,
                    (corner & 2) == 0 ? c.y - e.y : c.y + e.y,
                    (corner & 4) == 0 ? c.z - e.z : c.z + e.z)), ref min, ref max);
            }
        }

        /// <summary>Replaces the body points with the eight corners of the root-local <paramref name="box"/>.</summary>
        private static void WriteBoxCorners(Bounds box)
        {
            BodyPointCount = 0;
            Vector3 min = box.min, max = box.max;
            AddBoxCorners(Matrix4x4.identity, box, ref min, ref max);
        }

        private static void AddBodyPoint(Vector3 q, ref Vector3 min, ref Vector3 max)
        {
            min = Vector3.Min(min, q);
            max = Vector3.Max(max, q);
            int n = BodyPointCount++;
            BodyX[n] = q.x;
            BodyY[n] = q.y;
            BodyZ[n] = q.z;
        }

        private static Material GetOrBuildWrapMaterial()
        {
            if (_wrapMat != null)
                return _wrapMat;

            Shader s = Shader.Find("HDRP/Lit") ?? Shader.Find("Standard");
            if (s == null) return null;
            _wrapMat = new Material(s) { name = "Y4NGZ_NetWrap_ShellMat" };
            Texture2D tex = NetProjectile.GetOrBuildWebTexture();
            _wrapMat.SetTexture("_BaseColorMap", tex);
            _wrapMat.SetTexture("_MainTex", tex);
            _wrapMat.SetTextureScale("_BaseColorMap", new Vector2(5f, 4f));
            _wrapMat.SetTextureScale("_MainTex", new Vector2(5f, 4f));
            _wrapMat.SetColor("_BaseColor", Color.white);
            _wrapMat.SetColor("_Color", Color.white);
            _wrapMat.SetFloat("_AlphaCutoffEnable", 1f);
            _wrapMat.SetFloat("_AlphaCutoff", 0.35f);
            _wrapMat.SetFloat("_DoubleSidedEnable", 1f);
            _wrapMat.EnableKeyword("_ALPHATEST_ON");
            return _wrapMat;
        }

        internal static void ClearAll()
        {
            foreach (var w in EnemyWraps.Values) if (w != null) Destroy(w.gameObject);
            foreach (var w in PlayerWraps.Values) if (w != null) Destroy(w.gameObject);
            EnemyWraps.Clear();
            PlayerWraps.Clear();
        }
    }
}
