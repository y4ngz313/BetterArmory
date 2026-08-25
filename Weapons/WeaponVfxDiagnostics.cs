using System.Collections.Generic;
using System.Text;
using GameNetcodeStuff;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// One-shot diagnostics for the weapon VFX fire path.
    ///
    /// <b>Why this exists.</b> The M1911's first in-game run (2026-07-27) produced no muzzle flash
    /// and <i>no log line explaining why</i>, because every VFX path logged only on failure. Silence
    /// was equally consistent with "worked correctly" and "never ran at all", so the run could not be
    /// diagnosed from its own log. That is the hole this closes: when enabled, the fire path reports
    /// what it DID, not only what it failed to do.
    ///
    /// <b>Cost.</b> Everything is one-shot per key and gated behind <see cref="Enabled"/>. Callers
    /// must test <see cref="Once"/> BEFORE composing a message, so a disabled build — and every shot
    /// after the first in an enabled one — allocates nothing. That ordering is the whole discipline
    /// here: a muzzle flash is a per-shot path.
    /// </summary>
    internal static class WeaponVfxDiagnostics
    {
        internal const string LogPrefix = "[Y4NGZWeaponVfx]";

        /// <summary>Config-gated, default off. Callers MUST test <see cref="Once"/> before building
        /// any string.</summary>
        internal static bool Enabled;

        private static readonly HashSet<string> Reported = new HashSet<string>();
        private static readonly StringBuilder Builder = new StringBuilder(1024);

        /// <summary>True the first time a key is seen while diagnostics are on. Guard every call
        /// site with this so message construction happens at most once per key, ever.</summary>
        internal static bool Once(string key)
        {
            return Enabled && Reported.Add(key);
        }

        /// <summary>
        /// <b>Message level, not Info — deliberately.</b> The `terrible` profile's
        /// <c>BepInEx.cfg</c> carries <c>[Logging.Disk] LogLevels = Fatal, Error, Warning,
        /// Message</c>, so <c>LogInfo</c> writes to no file at all: the 2026-07-31 aim-probe run
        /// fired a full magazine, resolved every shot, and produced zero lines on disk. That is the
        /// exact failure this class exists to prevent — silence that is equally consistent with
        /// "worked" and "never ran" — and a diagnostic that only survives when a global setting
        /// happens to be right is not a diagnostic. Everything here is already one-shot per key and
        /// config-gated, so the louder level costs nothing.
        /// </summary>
        internal static void Emit(string message)
        {
            Plugin.Log?.LogMessage($"{LogPrefix} {message}");
        }

        /// <summary>Lets a fresh round report again without a game restart. The aim buckets clear
        /// with the keys that report them, so each landing is one self-contained measurement rather
        /// than a running total across a session's worth of shooting.</summary>
        internal static void Reset()
        {
            Reported.Clear();
            for (int i = 0; i < AimBuckets.Length; i++)
                AimBuckets[i] = default;
        }

        /// <summary>
        /// Structural report on one instantiated effect: where it landed, whether the camera can see
        /// it, and what each renderer is actually made of.
        ///
        /// The per-renderer fields are chosen to separate failure modes that all look identical from
        /// the player's seat — nothing appears, no error, no magenta:
        /// <list type="bullet">
        /// <item>a Mesh-mode renderer whose mesh did not survive bundling draws nothing;</item>
        /// <item>a null material, or a shader that failed to compile for this pipeline, draws
        /// nothing or draws magenta;</item>
        /// <item>an effect placed behind the camera or outside the frustum draws correctly and is
        /// still invisible, which is why the viewport point is reported alongside.</item>
        /// </list>
        /// These prefabs use <c>renderMode = Mesh</c> on most of their systems, so the mesh column is
        /// not incidental — it is the field most likely to be the answer.
        /// </summary>
        internal static string DescribeInstance(GameObject instance, Vector3 requestedOrigin)
        {
            if (instance == null)
                return "instance=<null>";

            Builder.Length = 0;
            Builder.Append("instance='").Append(instance.name).Append('\'')
                   .Append(" activeInHierarchy=").Append(instance.activeInHierarchy)
                   .Append(" layer=").Append(instance.layer)
                   .Append(" requestedOrigin=").Append(requestedOrigin.ToString("F3"))
                   .Append(" actualPos=").Append(instance.transform.position.ToString("F3"))
                   .Append(" lossyScale=").Append(instance.transform.lossyScale.ToString("F3"));

            Transform parent = instance.transform.parent;
            Builder.Append(" parent=").Append(parent != null ? parent.name : "<none>");

            AppendFraming(instance);
            AppendRenderers(instance);
            return Builder.ToString();
        }

        /// <summary>
        /// Camera framing. An effect that renders perfectly but sits behind the camera, outside the
        /// frustum, inside the near clip, or on a layer the camera does not draw is indistinguishable
        /// from one that never rendered — and the fix for each is completely different.
        /// </summary>
        private static void AppendFraming(GameObject instance)
        {
            Camera camera = ResolveViewCamera();
            if (camera == null)
            {
                Builder.Append(" camera=<none>");
                return;
            }

            Vector3 position = instance.transform.position;
            Vector3 viewport = camera.WorldToViewportPoint(position);
            bool inFrustum = viewport.z > 0f
                && viewport.x >= 0f && viewport.x <= 1f
                && viewport.y >= 0f && viewport.y <= 1f;

            Builder.Append(" camera='").Append(camera.name).Append('\'')
                   .Append(" viewport=").Append(viewport.ToString("F3"))
                   .Append(" inFrustum=").Append(inFrustum)
                   .Append(" distance=").Append(Vector3.Distance(camera.transform.position, position).ToString("F3"))
                   .Append(" nearClip=").Append(camera.nearClipPlane.ToString("F3"))
                   .Append(" behindNearClip=").Append(viewport.z < camera.nearClipPlane)
                   .Append(" cameraDrawsLayer=").Append((camera.cullingMask & (1 << instance.layer)) != 0);
        }

        private static void AppendRenderers(GameObject instance)
        {
            ParticleSystem[] systems = instance.GetComponentsInChildren<ParticleSystem>(true);
            ParticleSystemRenderer[] renderers = instance.GetComponentsInChildren<ParticleSystemRenderer>(true);
            Builder.Append(" particleSystems=").Append(systems.Length)
                   .Append(" renderers=").Append(renderers.Length);

            int meshModeWithNullMesh = 0;
            int nullMaterial = 0;
            int badShader = 0;

            for (int i = 0; i < renderers.Length; i++)
            {
                ParticleSystemRenderer renderer = renderers[i];
                if (renderer == null)
                    continue;

                Material material = renderer.sharedMaterial;
                Shader shader = material != null ? material.shader : null;
                bool meshMode = renderer.renderMode == ParticleSystemRenderMode.Mesh;
                Mesh mesh = meshMode ? renderer.mesh : null;
                bool shaderOk = shader != null && shader.isSupported;

                if (meshMode && mesh == null)
                    meshModeWithNullMesh++;
                if (material == null)
                    nullMaterial++;
                if (!shaderOk)
                    badShader++;

                Builder.Append("\n    [").Append(i).Append("] '").Append(renderer.name).Append('\'')
                       .Append(" enabled=").Append(renderer.enabled)
                       .Append(" mode=").Append(renderer.renderMode)
                       .Append(" mesh=").Append(meshMode ? (mesh != null ? mesh.name : "<NULL>") : "n/a")
                       .Append(" material=").Append(material != null ? material.name : "<NULL>")
                       .Append(" shader=").Append(shader != null ? shader.name : "<NULL>")
                       .Append(" shaderSupported=").Append(shaderOk)
                       .Append(" renderQueue=").Append(material != null ? material.renderQueue : -1)
                       .Append(" vertexStreams=").Append(renderer.activeVertexStreamsCount);
            }

            // The summary line is what a future reader greps for. Any non-zero value here names the
            // failure outright; all zeros means the effect is genuinely being drawn and the fault is
            // placement, scale or timing instead.
            Builder.Append("\n    SUMMARY meshModeWithNullMesh=").Append(meshModeWithNullMesh)
                   .Append(" nullMaterial=").Append(nullMaterial)
                   .Append(" unsupportedOrNullShader=").Append(badShader);
        }

        /// <summary>
        /// How far the weapon's bore is from the direction the player is actually aiming, and the
        /// visual-root rotation that would close the gap.
        ///
        /// <b>Why the suggestion is computed rather than authored.</b> The correction needed is a
        /// rotation in the item root's local frame, and the item root's frame is whatever Lethal
        /// Company's hand hierarchy hands us — it is not knowable from the FBX, the landmark table,
        /// or a log line printed in world space. Guessing a sign and asking for another play session
        /// to find out is a waste of a run, so this solves for it directly on the live transform and
        /// prints a value that can be pasted straight into the config.
        ///
        /// Assumes <see cref="WeaponLandmarks.MuzzleForward"/> is +Z, which the contract requires of
        /// every entry; a weapon that broke that convention would need the bore baked into the
        /// LookRotation below.
        /// </summary>
        internal static string DescribeBoreAlignment(Transform host, Vector3 boreWorldDirection)
        {
            Camera camera = ResolveViewCamera();
            if (camera == null || host == null)
                return string.Empty;

            Transform view = camera.transform;
            Vector3 bore = boreWorldDirection.normalized;
            float angle = Vector3.Angle(bore, view.forward);

            Transform parent = host.parent;
            Quaternion parentRotation = parent != null ? parent.rotation : Quaternion.identity;
            Quaternion inverse = Quaternion.Inverse(parentRotation);
            Vector3 suggested = Quaternion.LookRotation(inverse * view.forward, inverse * view.up).eulerAngles;

            return $" boreVsAim={angle:F1}deg" +
                   $" boreInCameraSpace=(right {Vector3.Dot(bore, view.right):F3}," +
                   $" up {Vector3.Dot(bore, view.up):F3}," +
                   $" fwd {Vector3.Dot(bore, view.forward):F3})" +
                   $" suggestedVisualLocalEuler=({suggested.x:F1},{suggested.y:F1},{suggested.z:F1})";
        }

        // ------------------------------------------------------------------------------------
        // Aim probe (#111)
        //
        // Everything below measures ONE question: does the shot land where the crosshair is? It is
        // a measuring instrument, not a fix, and it is deliberately landed before any fix so the
        // broken state is on record as numbers instead of as a prediction from geometry.
        //
        // The probe adjudicates its own pass criteria. That is not decoration: the defect's angular
        // error goes as 1/distance, so a human reading raw per-shot lines at one range cannot tell
        // "aimed right" from "aimed wrong but far away" — at 40 m a 45 cm offset is 0.64 deg and
        // looks like nothing. The verdict compares buckets, which is the only reading that
        // separates a converging ray from a parallel-offset one.
        // ------------------------------------------------------------------------------------

        /// <summary>
        /// Forces every pellet onto the aim axis, so the probe measures the shot RAY rather than
        /// the spread pattern drawn around it. Diagnostic-only; bound from
        /// <c>Weapons / Aim Probe Zero Spread</c>.
        /// </summary>
        internal static bool AimProbeZeroSpread;

        /// <summary>Criterion A's tolerance from issue #111: 0.002 viewport units, ~2 px at 1080p.
        /// With spread off, an impact on the aim ray is a geometric identity, so anything past this
        /// is a real offset and not measurement noise.</summary>
        private const float ViewportTolerance = 0.002f;

        /// <summary>Criterion B. A ray that converges on the crosshair has the same angular error at
        /// every range (ratio ~1); a parallel-offset one is ~19.7x worse up close. This is the test
        /// that separates "fixed" from "less wrong" — a blended or partially-corrected origin still
        /// leaves the 1/d curve and fails here while passing A at long range.</summary>
        private const float NearFarRatioLimit = 1.5f;

        // CRITERION C WAS REWRITTEN AGAINST MEASURED DATA, 2026-08-01. Issue #111 stated it as
        // "viewport.y is currently <0.5 at every range; post-fix must straddle 0.5", because the
        // predicted offset — vanilla's `camera.position - up * 0.45` — is straight down. The first
        // baseline run refuted that shape: on the Kar98K the origin is the WORLD MODEL's muzzle, and
        // its 0.774 m perpendicular offset is almost entirely LATERAL (meanDx +0.018, meanDy +0.001
        // at 19 m). A vertical-only criterion PASSES that run — it would have certified the broken
        // build. C now tests whether the pattern is centred on BOTH axes, which catches an offset in
        // any direction and cannot be fooled by a mount that happens to sit beside the camera rather
        // than below it.

        private const float NearMaxMeters = 4f;
        private const float MidMaxMeters = 20f;

        private static readonly string[] AimBucketNames = { "near", "mid", "far" };
        private static readonly AimBucket[] AimBuckets = new AimBucket[3];

        /// <summary>Running totals for one range bucket. Doubles because these accumulate across a
        /// run and the differences under test are in the fourth decimal place.</summary>
        private struct AimBucket
        {
            public int Samples;
            public double SumRange;
            public double SumAngle;
            /// <summary>Radial distance from screen centre, for the spread-on criterion.</summary>
            public double SumRadial;
            /// <summary>SIGNED per-axis offsets, and signed is the whole point: random scatter
            /// cancels toward zero while a systematic offset does not. This is what criterion C
            /// tests, and it is the only accumulator that can tell those two apart.</summary>
            public double SumDx;
            public double SumDy;
            public float MaxAngle;
            /// <summary>Worst single-axis offset seen, which is what criterion A is stated on.</summary>
            public float MaxAxisOffset;
        }

        /// <summary>Zero spread makes A/B/C geometric identities, so three samples is enough to show
        /// the bucket was not a fluke. With spread on the mean is a statistic and issue #111 asks
        /// for eight.</summary>
        private static int RequiredSamplesPerBucket => AimProbeZeroSpread ? 3 : 8;

        /// <summary>
        /// Where pellet 0 actually landed, relative to the crosshair.
        ///
        /// <b>Owner-only, pellet 0.</b> The measurement is against the shooter's own camera, so it
        /// is meaningless on a client watching someone else's shot; and one pellet IS the shot's
        /// axis, while the rest are the pattern drawn around it.
        ///
        /// <b>What is reported.</b> <c>angleOffAxis</c> is primary because it is FOV-independent —
        /// a viewport offset silently changes meaning when the player's FOV does. The viewport
        /// figures come along because the pass criteria are stated on them and because "187 px low"
        /// is the number a human can check against what they saw.
        /// </summary>
        internal static void SampleShotAim(
            Vector3 origin,
            Vector3 direction,
            bool hitSomething,
            Vector3 impactPoint,
            float traceDistance,
            Collider impactCollider,
            string weaponId,
            float spreadDegrees,
            PlayerControllerB firedBy)
        {
            if (!Enabled)
                return;

            PlayerControllerB local = GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.localPlayerController
                : null;
            if (local == null || firedBy == null || firedBy != local)
                return;

            Camera camera = local.gameplayCamera;
            if (camera == null)
                return;

            Transform view = camera.transform;
            Vector3 cameraPosition = view.position;

            // A miss is not a measurement, but silence about it is worse than useless: a run spent
            // shooting open sky would otherwise look identical to a run where the probe never ran.
            if (!hitSomething)
            {
                if (Once("aim.miss"))
                    Emit($"AIM no impact — pellet 0 of weapon '{weaponId}' hit nothing within range. " +
                         "Fire at a wall to take a sample. Logged once.");
                return;
            }

            Vector3 toImpact = impactPoint - cameraPosition;
            float range = toImpact.magnitude;
            if (range < 1e-4f)
                return;

            Vector3 viewport = camera.WorldToViewportPoint(impactPoint);
            if (viewport.z <= 0f)
                return; // behind the camera; WorldToViewportPoint's x/y are meaningless there

            float angleOffAxis = Vector3.Angle(view.forward, toImpact);
            float dx = viewport.x - 0.5f;
            float dy = viewport.y - 0.5f;
            float radial = Mathf.Sqrt(dx * dx + dy * dy);
            float axisOffset = Mathf.Max(Mathf.Abs(dx), Mathf.Abs(dy));

            int index = range < NearMaxMeters ? 0 : (range <= MidMaxMeters ? 1 : 2);
            AimBuckets[index].Samples++;
            AimBuckets[index].SumRange += range;
            AimBuckets[index].SumAngle += angleOffAxis;
            AimBuckets[index].SumRadial += radial;
            AimBuckets[index].SumDx += dx;
            AimBuckets[index].SumDy += dy;
            if (angleOffAxis > AimBuckets[index].MaxAngle)
                AimBuckets[index].MaxAngle = angleOffAxis;
            if (axisOffset > AimBuckets[index].MaxAxisOffset)
                AimBuckets[index].MaxAxisOffset = axisOffset;

            string bucket = AimBucketNames[index];

            // One full-detail sample per bucket. The origin offset is included because it is the
            // defect itself rather than a symptom of it: a ray that starts anywhere other than the
            // camera carries a perpendicular component that no amount of aiming can remove.
            if (Once("aim." + bucket))
            {
                Vector3 offset = origin - cameraPosition;
                Vector3 perpendicular = offset - view.forward * Vector3.Dot(offset, view.forward);
                // The two authorities, reported separately. `rayVsCamera` is the DIRECTION's error
                // and `perpendicular` is the ORIGIN's; a defect in one reads nothing like the other,
                // and a single "it shoots wrong" number cannot tell them apart.
                float rayVsCamera = Vector3.Angle(view.forward, direction);
                Emit($"AIM sample bucket={bucket} weapon='{weaponId}' " +
                     $"spread={spreadDegrees:F2}deg zeroSpreadProbe={AimProbeZeroSpread} " +
                     $"range={range:F2}m traceDistance={traceDistance:F2}m " +
                     $"angleOffAxis={angleOffAxis:F3}deg rayVsCamera={rayVsCamera:F3}deg " +
                     $"viewport=({viewport.x:F4},{viewport.y:F4}) " +
                     $"dViewport=({dx:F4},{dy:F4}) px@1080p=({dx * 1920f:F1},{dy * 1080f:F1}) " +
                     $"originOffsetFromCamera={offset.ToString("F3")} " +
                     $"perpendicular={perpendicular.magnitude:F3}m " +
                     $"fov={camera.fieldOfView:F1} hit='{(impactCollider != null ? impactCollider.name : "<none>")}'");
            }

            int required = RequiredSamplesPerBucket;
            if (AimBuckets[index].Samples == required && Once("aim.summary." + bucket))
                Emit(SummariseAimBucket(index) + PendingBucketNote(required));

            // Readiness FIRST: Once() consumes its key on the call, so testing it before the
            // buckets are comparable would burn the verdict on the first shot of the run. The
            // short-circuit is load-bearing. Reset() re-arms it at the next landing.
            if (AimVerdictReady(required) && Once("aim.verdict"))
                Emit(ComposeAimVerdict(camera, spreadDegrees, required));
        }

        private static string SummariseAimBucket(int index)
        {
            AimBucket b = AimBuckets[index];
            if (b.Samples <= 0)
                return $"AIM SUMMARY bucket={AimBucketNames[index]} samples=0";

            return $"AIM SUMMARY bucket={AimBucketNames[index]} samples={b.Samples} " +
                   $"meanRange={b.SumRange / b.Samples:F2}m " +
                   $"meanAngleOffAxis={b.SumAngle / b.Samples:F3}deg maxAngle={b.MaxAngle:F3}deg " +
                   $"meanRadialViewport={b.SumRadial / b.Samples:F5} " +
                   $"worstAxisOffset={b.MaxAxisOffset:F5} " +
                   $"meanDx={(b.SumDx / b.Samples).ToString("+0.00000;-0.00000")} " +
                   $"meanDy={(b.SumDy / b.Samples).ToString("+0.00000;-0.00000")}";
        }

        /// <summary>Names the buckets still short of samples, so a run that stalls one range from a
        /// verdict says so instead of going quiet.</summary>
        private static string PendingBucketNote(int required)
        {
            string pending = string.Empty;
            for (int i = 0; i < AimBuckets.Length; i++)
            {
                if (AimBuckets[i].Samples >= required)
                    continue;
                pending += (pending.Length > 0 ? ", " : string.Empty)
                    + $"{AimBucketNames[i]} {AimBuckets[i].Samples}/{required}";
            }

            return pending.Length == 0
                ? " — all buckets ready, verdict follows."
                : $" — verdict pending: {pending}. (near <{NearMaxMeters:F0}m, mid {NearMaxMeters:F0}-{MidMaxMeters:F0}m, far >{MidMaxMeters:F0}m)";
        }

        /// <summary>True exactly once, and only when every bucket has enough samples to be compared
        /// against the others.</summary>
        private static bool AimVerdictReady(int required)
        {
            for (int i = 0; i < AimBuckets.Length; i++)
            {
                if (AimBuckets[i].Samples < required)
                    return false;
            }

            return true;
        }

        /// <summary>
        /// The whole point of the probe: a single line that says whether impacts land on the
        /// crosshair, in terms that are true before and after a fix.
        ///
        /// Criteria are issue #111's, verbatim in intent. The viewport denominator is computed from
        /// the live camera rather than the issue's 1.299 constant, which assumed FOV 66 — the
        /// criterion is about geometry, not about one player's settings.
        /// </summary>
        private static string ComposeAimVerdict(Camera camera, float spreadDegrees, int required)
        {
            bool zeroSpread = AimProbeZeroSpread;
            float halfFovTan = Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad);
            // Viewport offset produced by a deflection of one full cone angle.
            float coneViewport = halfFovTan > 1e-6f
                ? Mathf.Tan(Mathf.Max(0f, spreadDegrees) * Mathf.Deg2Rad) / (2f * halfFovTan)
                : 0f;

            Builder.Length = 0;
            Builder.Append("AIM VERDICT mode=").Append(zeroSpread ? "ZERO-SPREAD" : "SPREAD-ON")
                   .Append(" spread=").Append(spreadDegrees.ToString("F2")).Append("deg")
                   .Append(" fov=").Append(camera.fieldOfView.ToString("F1"))
                   .Append(" samplesPerBucket>=").Append(required);

            for (int i = 0; i < AimBuckets.Length; i++)
                Builder.Append("\n    ").Append(SummariseAimBucket(i));

            double nearAngle = MeanAngle(0);
            double farAngle = MeanAngle(2);
            double ratio = farAngle > 1e-6 ? nearAngle / farAngle : double.PositiveInfinity;

            float worstAxis = 0f;
            int worstAxisBucket = 0;
            double worstRadial = 0d;
            int worstRadialBucket = 0;
            double worstCentre = 0d;
            int worstCentreBucket = 0;
            string worstCentreAxis = "x";
            bool passC = true;
            for (int i = 0; i < AimBuckets.Length; i++)
            {
                int samples = Mathf.Max(1, AimBuckets[i].Samples);

                if (AimBuckets[i].MaxAxisOffset > worstAxis)
                {
                    worstAxis = AimBuckets[i].MaxAxisOffset;
                    worstAxisBucket = i;
                }

                double meanRadial = AimBuckets[i].SumRadial / samples;
                if (meanRadial > worstRadial)
                {
                    worstRadial = meanRadial;
                    worstRadialBucket = i;
                }

                // Criterion C: is the PATTERN centred on the crosshair? With spread on, individual
                // shots are supposed to miss centre — only the mean is supposed to sit there — so
                // the allowance carries a standard-error term. With spread off there is no scatter
                // to average out and the bare tolerance applies.
                double centreTolerance = ViewportTolerance
                    + (zeroSpread ? 0d : coneViewport / Mathf.Sqrt(samples));
                double meanDx = AimBuckets[i].SumDx / samples;
                double meanDy = AimBuckets[i].SumDy / samples;
                if (System.Math.Abs(meanDx) > centreTolerance || System.Math.Abs(meanDy) > centreTolerance)
                    passC = false;
                if (System.Math.Abs(meanDx) > worstCentre)
                {
                    worstCentre = System.Math.Abs(meanDx);
                    worstCentreBucket = i;
                    worstCentreAxis = "x";
                }
                if (System.Math.Abs(meanDy) > worstCentre)
                {
                    worstCentre = System.Math.Abs(meanDy);
                    worstCentreBucket = i;
                    worstCentreAxis = "y";
                }
            }

            bool passB = ratio <= NearFarRatioLimit;

            bool passPrimary;
            if (zeroSpread)
            {
                passPrimary = worstAxis <= ViewportTolerance;
                Builder.Append("\n    (A) impact on the crosshair, worst |dViewport| axis <= ")
                       .Append(ViewportTolerance.ToString("F4")).Append(" : ")
                       .Append(passPrimary ? "PASS" : "FAIL")
                       .Append("  worst=").Append(worstAxis.ToString("F5"))
                       .Append(" (").Append(AimBucketNames[worstAxisBucket]).Append(", ")
                       .Append((worstAxis * 1080f).ToString("F1")).Append(" px @1080p)");
            }
            else
            {
                float limit = 0.75f * coneViewport;
                passPrimary = worstRadial <= limit;
                Builder.Append("\n    (A') spread-on, worst mean radial <= 0.75 x cone (")
                       .Append(limit.ToString("F5")).Append(") : ")
                       .Append(passPrimary ? "PASS" : "FAIL")
                       .Append("  worst=").Append(worstRadial.ToString("F5"))
                       .Append(" (").Append(AimBucketNames[worstRadialBucket]).Append(')');
            }

            Builder.Append("\n    (B) near angle <= ").Append(NearFarRatioLimit.ToString("F2"))
                   .Append("x far angle : ").Append(passB ? "PASS" : "FAIL")
                   .Append("  near=").Append(nearAngle.ToString("F3")).Append("deg far=")
                   .Append(farAngle.ToString("F3")).Append("deg ratio=")
                   .Append(double.IsInfinity(ratio) ? "inf" : ratio.ToString("F2")).Append('x');

            Builder.Append("\n    (C) pattern centred on the crosshair, |mean d| per axis : ")
                   .Append(passC ? "PASS" : "FAIL")
                   .Append("  worst=").Append(worstCentre.ToString("F5"))
                   .Append(" on ").Append(worstCentreAxis)
                   .Append(" (").Append(AimBucketNames[worstCentreBucket]).Append(')');

            bool pass = passPrimary && passB && passC;
            Builder.Append("\n    RESULT: ").Append(pass ? "PASS" : "FAIL").Append(" — ")
                   .Append(pass
                       ? "the shot ray converges on the crosshair at every range."
                       : (passB
                           ? "impacts are displaced from the crosshair; the error does NOT grow as range closes."
                           : "parallel-offset ray: the impact is displaced by a fixed world-space offset, so the angular error grows as range closes."));

            return Builder.ToString();
        }

        private static double MeanAngle(int index)
        {
            return AimBuckets[index].Samples > 0
                ? AimBuckets[index].SumAngle / AimBuckets[index].Samples
                : 0d;
        }

        /// <summary>
        /// Sample the instance's live particle count a beat after spawn, then again later.
        ///
        /// <b>Why this exists.</b> The 2026-07-30 incident: impact bursts spawned with the
        /// structural report all green — every renderer healthy, in frustum, on a drawn layer —
        /// and nothing appeared. The structural report is composed at instantiate time, before a
        /// single simulation step, so it cannot distinguish "genuinely drawn" from "spawned with
        /// zero live particles". This closes that hole: a system whose regenerated emission is
        /// dead reports <c>alive=0</c> at every sample, which no other failure mode produces.
        ///
        /// Costs one tiny component on ONE instance per one-shot key; the component logs twice
        /// and destroys itself.
        /// </summary>
        internal static void SampleAliveOverTime(GameObject instance, string key)
        {
            if (instance == null)
                return;

            AliveSampler sampler = instance.AddComponent<AliveSampler>();
            sampler.Key = key;
        }

        private sealed class AliveSampler : MonoBehaviour
        {
            /// <summary>First sample sits a few frames in — after burst emission has fired but
            /// inside even the shortest flash's life, so zero THERE really means dead emission.
            /// The second catches slow-ramp systems; zero there is normal decay for a flash.</summary>
            private static readonly float[] SampleTimes = { 0.08f, 0.5f };

            internal string Key;
            private float _spawnedAt;
            private int _next;

            private void Awake()
            {
                _spawnedAt = Time.time;
            }

            private void Update()
            {
                float age = Time.time - _spawnedAt;
                if (age < SampleTimes[_next])
                    return;

                ParticleSystem[] systems = GetComponentsInChildren<ParticleSystem>(true);
                int alive = 0;
                var detail = new StringBuilder();
                for (int i = 0; i < systems.Length; i++)
                {
                    if (systems[i] == null)
                        continue;
                    int count = systems[i].particleCount;
                    alive += count;
                    if (count > 0)
                        detail.Append(detail.Length > 0 ? ", " : "").Append(systems[i].name).Append('=').Append(count);
                }

                string zeroNote = _next == 0
                    ? " — ZERO live particles this early means the emission is dead, not the rendering."
                    : string.Empty;
                Emit($"ALIVE key='{Key}' age={age:F2}s total={alive}" +
                     (detail.Length > 0 ? $" [{detail}]" : zeroNote));

                _next++;
                if (_next >= SampleTimes.Length)
                    Destroy(this);
            }
        }

        /// <summary>
        /// What the game's rendering stack is doing to the view camera — the discriminator for
        /// "the effect simulates and draws, but the draw never reaches the screen".
        ///
        /// <b>Why this exists.</b> 2026-07-30: the offline bundle loadback proved the rebuilt
        /// bundle behaviorally identical to the bundle with an in-game visual proof (emission,
        /// geometry, shader all healthy), which leaves a game-side rendering change as the prime
        /// suspect — a concurrent workstream redeployed Y4NGZCompany.dll between "visible" and
        /// "invisible". A custom pass, a frame-settings override that kills transparent objects,
        /// or an exposure/fog volume can each hide every transparent-queue effect while the
        /// structural report stays all green. This names them all in one line.
        /// </summary>
        internal static string DescribeCameraRenderState()
        {
            Camera camera = ResolveViewCamera();
            if (camera == null)
                return "RENDERSTATE camera=<none>";

            Builder.Length = 0;
            Builder.Append("RENDERSTATE camera='").Append(camera.name).Append('\'')
                   .Append(" enabled=").Append(camera.enabled)
                   .Append(" cullingMask=0x").Append(camera.cullingMask.ToString("X"));

            HDAdditionalCameraData hdData = camera.GetComponent<HDAdditionalCameraData>();
            if (hdData == null)
            {
                Builder.Append(" hdData=<none>");
            }
            else
            {
                Builder.Append(" customFrameSettings=").Append(hdData.customRenderingSettings);
                if (hdData.customRenderingSettings)
                {
                    FrameSettings fs = hdData.renderingPathCustomFrameSettings;
                    Builder.Append(" transparentObjects=").Append(fs.IsEnabled(FrameSettingsField.TransparentObjects))
                           .Append(" transparentPrepass=").Append(fs.IsEnabled(FrameSettingsField.TransparentPrepass))
                           .Append(" transparentPostpass=").Append(fs.IsEnabled(FrameSettingsField.TransparentPostpass));
                }
            }

            CustomPassVolume[] customPasses = Object.FindObjectsOfType<CustomPassVolume>();
            Builder.Append(" customPassVolumes=").Append(customPasses.Length);
            for (int i = 0; i < customPasses.Length; i++)
            {
                CustomPassVolume volume = customPasses[i];
                if (volume == null)
                    continue;
                Builder.Append("\n    customPass '").Append(volume.name).Append('\'')
                       .Append(" enabled=").Append(volume.enabled && volume.gameObject.activeInHierarchy)
                       .Append(" global=").Append(volume.isGlobal)
                       .Append(" injectionPoint=").Append(volume.injectionPoint)
                       .Append(" passes=[");
                for (int p = 0; p < volume.customPasses.Count; p++)
                {
                    if (p > 0)
                        Builder.Append(", ");
                    CustomPass pass = volume.customPasses[p];
                    Builder.Append(pass != null ? $"{pass.name}({(pass.enabled ? "on" : "off")})" : "<null>");
                }
                Builder.Append(']');
            }

            Volume[] volumes = Object.FindObjectsOfType<Volume>();
            Builder.Append("\n    volumes=").Append(volumes.Length);
            for (int i = 0; i < volumes.Length; i++)
            {
                Volume volume = volumes[i];
                if (volume == null || volume.profile == null)
                    continue;
                Builder.Append("\n    volume '").Append(volume.name).Append('\'')
                       .Append(" enabled=").Append(volume.enabled && volume.gameObject.activeInHierarchy)
                       .Append(" global=").Append(volume.isGlobal)
                       .Append(" weight=").Append(volume.weight.ToString("F2"))
                       .Append(" priority=").Append(volume.priority.ToString("F1"))
                       .Append(" components=[");
                bool first = true;
                foreach (VolumeComponent component in volume.profile.components)
                {
                    if (component == null || !component.active)
                        continue;
                    if (!first)
                        Builder.Append(", ");
                    first = false;
                    Builder.Append(component.GetType().Name);
                }
                Builder.Append(']');
            }

            return Builder.ToString();
        }

        /// <summary>The camera the player actually looks through. Prefers the holder's gameplay
        /// camera over <c>Camera.main</c>, which in Lethal Company can resolve to a menu or map
        /// camera depending on when it is asked.</summary>
        internal static Camera ResolveViewCamera()
        {
            PlayerControllerB player = StartOfRound.Instance != null
                ? StartOfRound.Instance.localPlayerController
                : null;
            if (player != null && player.gameplayCamera != null)
                return player.gameplayCamera;
            return Camera.main;
        }
    }
}
