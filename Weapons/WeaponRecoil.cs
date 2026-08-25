using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;
using BetterArmory.Effects;
using Y4NGZInteractions.InteractionAnimationApi;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Owner-local camera-kick recoil, driven through the player's authoritative look state
    /// (<c>PlayerControllerB.cameraUp</c> for pitch, the player body's yaw for the horizontal
    /// component) rather than a transform offset. The first implementation offset the camera's
    /// localEulerAngles in LateUpdate; LC rewrites camera pitch from <c>cameraUp</c> every frame,
    /// so the offset was stomped and re-applied on alternating writers and READ AS VIBRATION
    /// (the maintainer, live, 2026-07-30: "doesn't actually raise the crosshair/viewpoint up, it just
    /// vibrates"). Writing <c>cameraUp</c> itself — the PanicSlidePatch precedent — means LC
    /// renders the kicked pitch as the real look angle: the crosshair genuinely climbs, mouse
    /// input composes with it, and nothing fights the write.
    ///
    /// The shot direction is still computed before the kick lands each shot, and the kick only
    /// ever runs on the local owner, so nothing desyncs; but unlike the old cosmetic offset the
    /// spring-back is now a real aim disturbance the player rides — which is the point.
    /// </summary>
    internal static class WeaponRecoil
    {
        private static Camera _driverCamera;
        private static WeaponRecoilDriver _driver;

        /// <summary>
        /// The local player's live recoil driver, or null before the first one is built.
        ///
        /// Exists so <see cref="WeaponAccuracy"/> can read how unsettled the muzzle currently is
        /// (#113) without the two systems keeping their own copies of the same decay. Read-only by
        /// contract: <b>recoil must never offset the crosshair</b>. The driver writes
        /// <c>PlayerControllerB.cameraUp</c> — real look state — so bullets already go to screen
        /// centre, and a reticle nudged off centre on top of that would be describing an aim error
        /// that does not exist. Recoil drives bloom, nothing else.
        /// </summary>
        internal static WeaponRecoilDriver ActiveDriver => _driver != null ? _driver : null;

        internal static void ApplyKick(PlayerControllerB player, WeaponConfig config)
        {
            if (player == null || config == null)
                return;

            // Only the local owner sees a first-person camera kick.
            if (player != GameNetworkManager.Instance?.localPlayerController)
                return;

            WeaponRecoilDriver driver = EnsureDriver(player);
            if (driver == null)
                return;

            float pitch = -Mathf.Abs(config.RecoilPitchDegrees);           // up = negative pitch
            float yaw = Random.Range(-1f, 1f) * config.RecoilYawDegrees;
            driver.AddKick(
                pitch,
                yaw,
                config.RecoilRecoverySpeed,
                Mathf.Clamp01(config.RecoilPermanentClimbFraction));
        }

        internal static WeaponRecoilDriver EnsureDriver(PlayerControllerB player)
        {
            Camera cam = player?.gameplayCamera;
            if (cam == null)
                return null;

            if (_driver != null && _driverCamera == cam)
                return _driver;

            _driverCamera = cam;
            _driver = cam.GetComponent<WeaponRecoilDriver>();
            if (_driver == null)
                _driver = cam.gameObject.AddComponent<WeaponRecoilDriver>();

            return _driver;
        }
    }

    /// <summary>
    /// Ensures the residue janitor exists before the first weapon shot, so it can also clean
    /// camera contamination inherited from an earlier session or another mod writer.
    /// </summary>
    [HarmonyPatch(typeof(PlayerControllerB), "Update")]
    internal static class WeaponRecoilDriverBootstrap
    {
        [HarmonyPostfix]
        private static void PostPlayerUpdate(PlayerControllerB __instance)
        {
            if (__instance == null
                || __instance != GameNetworkManager.Instance?.localPlayerController)
            {
                return;
            }

            WeaponRecoil.EnsureDriver(__instance);
        }
    }

    /// <summary>
    /// Sits on the local player's gameplay camera. Kicks land on the player's authoritative look
    /// state immediately (see <see cref="WeaponRecoil"/>); each LateUpdate then pays the spring
    /// portion back toward the baseline as per-frame deltas on that same state. The residue
    /// janitor below is unchanged: it heals camera local Y/Z contamination from other writers —
    /// this driver no longer writes those axes at all.
    /// </summary>
    internal sealed class WeaponRecoilDriver : MonoBehaviour
    {
        private const float KickCompleteEpsilonDegrees = 0.01f;
        private const float ResidueEpsilonDegrees = 0.05f;
        // 1.0, not 0.1: sustained MX16A4 fire leaves 0.1-0.4 deg of residue after nearly every
        // burst, and at the old threshold each one wrote a "healing started/complete" pair —
        // 236 janitor lines in one session's log (#180), disk I/O and string composition on the
        // firing path. Ordinary burst residue now folds into the 60 s suppressed-heal summary;
        // only a genuinely anomalous residue (a stuck writer, a fight with another camera mod)
        // still logs individually.
        private const float ResidueIndividualLogThresholdDegrees = 1.0f;
        private const float ResidueSafetyCapDegrees = 10f;
        private const float ResidueHealingSpeed = 8f;
        private const float ParkourCooldownSeconds = 0.75f;
        // Ladders and other special interacts drive the camera themselves — the ladder coroutine
        // slerps gameplayCamera toward its parent and then hard-writes localEulerAngles = zero at
        // dismount (#287). The janitor lerping local Y/Z toward 0 underneath that is a second
        // writer on the same transform, which is the camera glitch. It also has to stay out of the
        // way AFTER the climb: vanilla's final write lands a frame or two after
        // inSpecialInteractAnimation clears, so the same cooldown shape parkour uses covers it.
        private const float SpecialInteractCooldownSeconds = 0.75f;
        private const float SuppressedHealSummaryIntervalSeconds = 60f;

        private enum JanitorState
        {
            Unknown,
            ConfigDisabled,
            CameraUnavailable,
            KickActive,
            SessionActive,
            ParkourActive,
            ParkourCooldown,
            SpecialInteractActive,
            SpecialInteractCooldown,
            WithinEpsilon,
            BeyondSafetyCap,
            Healing,
        }

        private static bool _cameraUpFieldResolved;
        private static System.Reflection.FieldInfo _cameraUpField;

        /// <summary>Spring portion of the kick still owed back to the baseline, degrees
        /// (x = pitch, negative = up; y = yaw). The full kick is applied to the look state the
        /// moment it lands; this tracks how much of it recovery will pull back out.</summary>
        private Vector2 _kick;
        private float _recoverySpeed = 8f;
        private bool _kickActive;
        private float _accumulatedClimb;
        private JanitorState _janitorState;
        private bool _currentHealLogged;
        private float _parkourCooldownUntil;
        private float _specialInteractCooldownUntil;
        private int _suppressedMicroHealCount;
        private float _suppressedMicroHealMaxResidue;
        private float _nextSuppressedHealSummaryAt;

        /// <summary>
        /// How far the muzzle is currently off the aim the player will recover to, degrees. This is
        /// the spring portion still owed back, so it rises with each shot and decays on the weapon's
        /// own <see cref="WeaponConfig.RecoilRecoverySpeed"/> — which is exactly the shape
        /// <see cref="WeaponAccuracy"/> wants for its recoil bloom term, with no second decay to
        /// keep in step.
        /// </summary>
        internal float PendingKickDegrees => _kick.magnitude;

        /// <summary>
        /// True muzzle climb accumulated over the current burst, degrees — the sum of the permanent
        /// fraction of every kick since the view was last settled. Resets when the spring goes idle,
        /// so it measures one burst rather than growing without bound for a whole session.
        ///
        /// Deliberately NOT fed into cone bloom: this is climb the player pulls back out with the
        /// mouse, and a reticle that grew once per shot and never came back would be wrong the moment
        /// they did. It is the honest measure of "how much did this burst walk", for diagnostics and
        /// for whatever a future steadiness or ADS model wants to do with it.
        /// </summary>
        internal float AccumulatedClimbDegrees => _accumulatedClimb;

        internal void AddKick(
            float pitchDegrees, float yawDegrees, float recoverySpeed, float permanentFraction)
        {
            // The whole kick lands on the look state NOW — the view visibly snaps up this frame.
            // The permanent fraction (pitch only: horizontal drift the player never asked for is
            // annoyance, not feel) is excluded from the spring, so recovery gives back the rest
            // and leaves a real climb the player pulls down against. Yaw is pure spring.
            if (!ApplyLookDelta(pitchDegrees, yawDegrees))
                return;

            _kick.x += pitchDegrees * (1f - permanentFraction);
            _kick.y += yawDegrees;
            _accumulatedClimb += Mathf.Abs(pitchDegrees) * permanentFraction;
            _recoverySpeed = Mathf.Max(0.5f, recoverySpeed);
            _kickActive = true;
        }

        private void LateUpdate()
        {
            // Before the spring, not after: a climb that starts mid-burst must not have the
            // recovery delta written into the look state on the same frame the ladder takes the
            // camera, and must not have the rest of it waiting to fire on dismount (#287).
            bool inSpecialInteract = UpdateSpecialInteractSettle();

            if (!inSpecialInteract && _kickActive)
            {
                if (_kick.sqrMagnitude
                    < KickCompleteEpsilonDegrees * KickCompleteEpsilonDegrees)
                {
                    // Close out the sub-epsilon remainder so bursts always net exactly the
                    // permanent climb, then go idle.
                    ApplyLookDelta(-_kick.x, -_kick.y);
                    _kick = Vector2.zero;
                    _kickActive = false;
                    // The spring is settled, so whatever climb this burst left is now just where the
                    // player is looking. Starting the next burst's measurement from zero is what
                    // keeps AccumulatedClimbDegrees meaning "this burst" rather than "this session".
                    _accumulatedClimb = 0f;
                }
                else
                {
                    // Exponential recovery, frame-rate independent. The look state already
                    // carries the full kick, so recovery applies only the per-frame DELTA back
                    // toward the baseline — there is no per-frame re-write of an offset for
                    // another camera writer to stomp, which is what made v1 vibrate.
                    Vector2 next = Vector2.Lerp(
                        _kick,
                        Vector2.zero,
                        1f - Mathf.Exp(-_recoverySpeed * Time.deltaTime));
                    ApplyLookDelta(next.x - _kick.x, next.y - _kick.y);
                    _kick = next;
                }
            }

            TickResidueJanitor();
        }

        /// <summary>
        /// True while the local player is on a ladder or in any other special interact animation.
        /// On the way in it SETTLES the spring in one step: the whole give-back the recovery would
        /// have paid out over the next second is applied immediately, through the same
        /// <see cref="ApplyLookDelta"/> path, and only then is the state zeroed.
        ///
        /// It DISCARDED that give-back until #288, which was wrong in both directions.
        /// <see cref="AddKick"/> writes the FULL kick into persistent look state — <c>cameraUp</c>
        /// and the body's yaw — and the spring is the record of how much of that is owed back. Drop
        /// the record and the debt is simply never paid: a terminal, a lever or any other
        /// <c>inSpecialInteractAnimation</c> prop entered mid-burst keeps the muzzle climb forever,
        /// and it accumulates over a session. The one-step payment is not the "recoil resumes after
        /// you get off the ladder" symptom that discarding was meant to fix — that was the spring
        /// paying out ACROSS the climb, frame by frame, which this still prevents by settling to
        /// zero on entry. Also arms the janitor cooldown, so the gate outlives vanilla's own
        /// post-climb <c>localEulerAngles = Vector3.zero</c> write.
        /// </summary>
        private bool UpdateSpecialInteractSettle()
        {
            PlayerControllerB player = GameNetworkManager.Instance?.localPlayerController;
            if (player == null
                || player.gameplayCamera == null
                || player.gameplayCamera.transform != transform)
            {
                return false;
            }

            if (!player.isClimbingLadder && !player.inSpecialInteractAnimation)
                return false;

            _specialInteractCooldownUntil =
                Time.unscaledTime + SpecialInteractCooldownSeconds;
            // Same shape as OnDisable's settle, and for the same reason: never strand the view above
            // the aim the player would have recovered to.
            if (_kickActive)
                ApplyLookDelta(-_kick.x, -_kick.y);
            _kick = Vector2.zero;
            _kickActive = false;
            _accumulatedClimb = 0f;
            return true;
        }

        /// <summary>
        /// Applies a look-angle change through the same state LC itself renders from:
        /// <c>cameraUp</c> plus the camera's local X for pitch (both, so the change shows this
        /// frame AND survives LC's next Update), and the player body's yaw for the horizontal.
        /// Returns false when the local player or camera cannot be resolved (nothing written).
        /// </summary>
        private bool ApplyLookDelta(float pitchDelta, float yawDelta)
        {
            PlayerControllerB player = GameNetworkManager.Instance?.localPlayerController;
            if (player == null
                || player.gameplayCamera == null
                || player.gameplayCamera.transform != transform)
            {
                return false;
            }

            ResolveCameraUpField();
            if (_cameraUpField == null)
                return false;

            float cameraUp;
            try { cameraUp = (float)_cameraUpField.GetValue(player); }
            catch { return false; }

            // Same clamp band PanicSlidePatch uses for this field; LC re-clamps on its own next
            // input tick anyway.
            float newUp = Mathf.Clamp(cameraUp + pitchDelta, -80f, 80f);
            try { _cameraUpField.SetValue(player, newUp); } catch { return false; }

            Vector3 e = transform.localEulerAngles;
            e.x = newUp;
            transform.localEulerAngles = e;

            if (!Mathf.Approximately(yawDelta, 0f))
            {
                Transform body = player.thisPlayerBody != null ? player.thisPlayerBody : player.transform;
                body.Rotate(0f, yawDelta, 0f, Space.World);
            }

            return true;
        }

        private static void ResolveCameraUpField()
        {
            if (_cameraUpFieldResolved)
                return;

            _cameraUpFieldResolved = true;
            _cameraUpField = typeof(PlayerControllerB).GetField(
                "cameraUp",
                System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.Public
                | System.Reflection.BindingFlags.NonPublic);
            if (_cameraUpField == null)
            {
                Plugin.Log?.LogWarning(
                    "[Y4NGZWeapons.recoil] PlayerControllerB.cameraUp not found; recoil kicks disabled.");
            }
        }

        private void TickResidueJanitor()
        {
            Vector3 e = transform.localEulerAngles;
            float yaw = SignedAngle(e.y);
            float roll = SignedAngle(e.z);
            FlushSuppressedMicroHealSummaryIfDue();

            if (!(Plugin.WeaponsCameraResidueJanitor?.Value ?? true))
            {
                LogJanitorSkip(JanitorState.ConfigDisabled, "config_disabled", yaw, roll);
                return;
            }

            PlayerControllerB localPlayer = GameNetworkManager.Instance?.localPlayerController;
            if (localPlayer == null
                || localPlayer.gameplayCamera == null
                || localPlayer.gameplayCamera.transform != transform)
            {
                LogJanitorSkip(
                    JanitorState.CameraUnavailable,
                    "camera_unavailable",
                    yaw,
                    roll);
                return;
            }

            // Ahead of the parkour gate: a ladder climb writes the camera's local rotation every
            // frame from vanilla's own coroutine, so the residue the janitor would "heal" here is
            // not residue at all — it is the live climb pose (#287).
            if (localPlayer.isClimbingLadder || localPlayer.inSpecialInteractAnimation)
            {
                _specialInteractCooldownUntil =
                    Time.unscaledTime + SpecialInteractCooldownSeconds;
                LogJanitorSkip(
                    JanitorState.SpecialInteractActive,
                    "special_interact_active",
                    yaw,
                    roll);
                return;
            }

            if (Time.unscaledTime < _specialInteractCooldownUntil)
            {
                LogJanitorSkip(
                    JanitorState.SpecialInteractCooldown,
                    "special_interact_cooldown",
                    yaw,
                    roll);
                return;
            }

            if (SlideAnimationBridge.IsActive(localPlayer))
            {
                _parkourCooldownUntil = Time.unscaledTime + ParkourCooldownSeconds;
                LogJanitorSkip(JanitorState.ParkourActive, "parkour_active", yaw, roll);
                return;
            }

            if (Time.unscaledTime < _parkourCooldownUntil)
            {
                LogJanitorSkip(JanitorState.ParkourCooldown, "parkour_cooldown", yaw, roll);
                return;
            }

            if (_kickActive)
            {
                LogJanitorSkip(JanitorState.KickActive, "kick_active", yaw, roll);
                return;
            }

            if (LCInteractionAnimationAPI.TryGetActiveInteraction(
                    localPlayer,
                    InteractionAnimationPresentationKind.BodyWorld,
                    out _) ||
                LCInteractionAnimationAPI.TryGetActiveInteraction(
                    localPlayer,
                    InteractionAnimationPresentationKind.DedicatedLocalViewmodel,
                    out _))
            {
                LogJanitorSkip(JanitorState.SessionActive, "session_active", yaw, roll);
                return;
            }

            float maxResidue = Mathf.Max(Mathf.Abs(yaw), Mathf.Abs(roll));
            if (maxResidue <= ResidueEpsilonDegrees)
            {
                if (_janitorState == JanitorState.Healing)
                {
                    transform.localEulerAngles = new Vector3(e.x, 0f, 0f);
                    LogCurrentHealComplete(yaw, roll);
                    _janitorState = JanitorState.WithinEpsilon;
                }
                else
                {
                    LogJanitorSkip(JanitorState.WithinEpsilon, "within_epsilon", yaw, roll);
                }

                return;
            }

            if (maxResidue >= ResidueSafetyCapDegrees)
            {
                LogJanitorSkip(
                    JanitorState.BeyondSafetyCap,
                    "beyond_safety_cap",
                    yaw,
                    roll);
                return;
            }

            if (_janitorState != JanitorState.Healing)
            {
                _currentHealLogged =
                    maxResidue > ResidueIndividualLogThresholdDegrees;
                if (_currentHealLogged)
                {
                    Plugin.Log?.LogInfo(
                        $"[Y4NGZWeapons.recoil] camera residue janitor healing started " +
                        $"localY={yaw:0.0000} localZ={roll:0.0000}");
                }
                else
                {
                    RecordSuppressedMicroHeal(maxResidue);
                }

                _janitorState = JanitorState.Healing;
            }

            float blend = 1f - Mathf.Exp(-ResidueHealingSpeed * Time.deltaTime);
            float healedYaw = Mathf.Lerp(yaw, 0f, blend);
            float healedRoll = Mathf.Lerp(roll, 0f, blend);
            if (Mathf.Max(Mathf.Abs(healedYaw), Mathf.Abs(healedRoll))
                <= ResidueEpsilonDegrees)
            {
                transform.localEulerAngles = new Vector3(e.x, 0f, 0f);
                LogCurrentHealComplete(healedYaw, healedRoll);
                _janitorState = JanitorState.WithinEpsilon;
                return;
            }

            transform.localEulerAngles = new Vector3(e.x, healedYaw, healedRoll);
        }

        private void LogCurrentHealComplete(float yaw, float roll)
        {
            if (_currentHealLogged)
            {
                Plugin.Log?.LogInfo(
                    $"[Y4NGZWeapons.recoil] camera residue janitor healing complete " +
                    $"gate=within_epsilon localY={yaw:0.0000} localZ={roll:0.0000}");
            }

            _currentHealLogged = false;
        }

        private void RecordSuppressedMicroHeal(float startingResidue)
        {
            if (_suppressedMicroHealCount == 0)
                _nextSuppressedHealSummaryAt =
                    Time.unscaledTime + SuppressedHealSummaryIntervalSeconds;

            _suppressedMicroHealCount++;
            _suppressedMicroHealMaxResidue =
                Mathf.Max(_suppressedMicroHealMaxResidue, startingResidue);
        }

        private void FlushSuppressedMicroHealSummaryIfDue()
        {
            if (_suppressedMicroHealCount == 0
                || Time.unscaledTime < _nextSuppressedHealSummaryAt)
            {
                return;
            }

            Plugin.Log?.LogInfo(
                $"[Y4NGZWeapons.recoil] camera residue janitor suppressed micro-heal summary " +
                $"count={_suppressedMicroHealCount} " +
                $"maxResidue={_suppressedMicroHealMaxResidue:0.0000}");
            _suppressedMicroHealCount = 0;
            _suppressedMicroHealMaxResidue = 0f;
            _nextSuppressedHealSummaryAt = 0f;
        }

        private void LogJanitorSkip(
            JanitorState state,
            string reason,
            float yaw,
            float roll)
        {
            if (_janitorState == state)
                return;

            Plugin.Log?.LogInfo(
                $"[Y4NGZWeapons.recoil] camera residue janitor skip={reason} " +
                $"localY={yaw:0.0000} localZ={roll:0.0000}");
            _currentHealLogged = false;
            _janitorState = state;
        }

        private static float SignedAngle(float degrees)
        {
            return Mathf.DeltaAngle(0f, degrees);
        }

        private void OnDisable()
        {
            // Give back whatever the spring still owed so a disable mid-burst never strands the
            // view above the aim the player would have recovered to.
            if (_kickActive)
                ApplyLookDelta(-_kick.x, -_kick.y);

            _kick = Vector2.zero;
            _kickActive = false;
            _accumulatedClimb = 0f;
            _janitorState = JanitorState.Unknown;
            _currentHealLogged = false;
            _parkourCooldownUntil = 0f;
            _specialInteractCooldownUntil = 0f;
            _suppressedMicroHealCount = 0;
            _suppressedMicroHealMaxResidue = 0f;
            _nextSuppressedHealSummaryAt = 0f;
        }
    }
}
