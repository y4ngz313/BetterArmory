using System.Collections.Generic;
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
    /// (Lawson, live, 2026-07-30: "doesn't actually raise the crosshair/viewpoint up, it just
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
        /// One bit per kick-receipt outcome. The first of each, per weapon id per session, reaches
        /// the disk log at Message level; repeats log nothing. An applied kick under the debug
        /// camera has its own bit, so a first shot fired in that view cannot use up the line that
        /// proves a plain first-person kick.
        /// </summary>
        [System.Flags]
        private enum KickOutcome
        {
            None = 0,
            Applied = 1 << 0,
            AppliedUnderDebugCamera = 1 << 1,
            NoCamera = 1 << 2,
            CameraMismatch = 1 << 3,
        }

        private static readonly Dictionary<string, KickOutcome> KickOutcomesLogged =
            new Dictionary<string, KickOutcome>(System.StringComparer.Ordinal);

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

            // Only the local owner sees a first-person camera kick. Silent on purpose, like the
            // null check above (a null player is never the local owner): the ShootGun postfix runs
            // on every client, so a receipt here would build a string, ask the bridge and log "not
            // applied" for every remote shot an observer hears.
            if (player != GameNetworkManager.Instance?.localPlayerController)
                return;

            float pitch = -Mathf.Abs(config.RecoilPitchDegrees);           // up = negative pitch
            float feel = FeelMultiplier(config);
            WeaponRecoilDriver driver = EnsureDriver(player);
            if (driver == null)
            {
                LogKick(config, pitch, 0f, feel, KickOutcome.NoCamera);
                return;
            }

            float yaw = Random.Range(-1f, 1f) * config.RecoilYawDegrees;
            // The authored pitch and yaw go in unscaled with the feel multiplier beside them: the
            // spring scales only what reaches the camera, and blooms the cone from the authored
            // kick, so Recoil Strength never changes accuracy (#680). A multiplier of 0 still
            // queues the kick for the same reason: the cone must still open.
            bool applied = driver.AddKick(
                pitch,
                yaw,
                config.RecoilCameraRecoverySpeed,
                config.RecoilRecoverySpeed,
                Mathf.Clamp01(config.RecoilPermanentClimbFraction),
                feel);
            // The player and its camera are already resolved above, so the one way left for the
            // driver to write nothing is that it sits on a camera that is no longer this player's.
            LogKick(config, pitch, yaw, feel, applied ? KickOutcome.Applied : KickOutcome.CameraMismatch);
        }

        /// <summary>
        /// The camera-feel multiplier for one shot (#680): <c>[Weapons] Recoil Strength</c>, held to
        /// its key's 0-3 range. Every weapon kicks at its authored size under it, so
        /// <paramref name="config"/> does not change the result. Read per shot, so the key takes
        /// effect on the next shot.
        /// </summary>
        internal static float FeelMultiplier(WeaponConfig config) =>
            Mathf.Clamp(Plugin.WeaponsRecoilStrength?.Value ?? 1f, 0f, 3f);

        /// <summary>
        /// The kick receipt: tells "I saw no recoil" apart from a kick the debug camera's own pose
        /// overwrote. One line per shot at most, never per frame; see <see cref="KickOutcome"/> for
        /// which shots log. <c>pitch</c> and <c>yaw</c> are the authored kick, so receipts compare
        /// across builds; <c>mult</c> is the camera-feel multiplier and <c>ramp</c> how long the
        /// kick takes to land.
        ///
        /// <b>Free on a repeat.</b> This runs on every owner shot, 12.5 times a second under full
        /// auto, so a repeat of the plain outcome returns before the debug camera bridge call and
        /// before any string exists. An applied kick under the debug camera still gets its own first
        /// receipt while no plain applied receipt has been logged.
        /// </summary>
        private static void LogKick(WeaponConfig config, float pitch, float yaw, float feel, KickOutcome outcome)
        {
            if (Plugin.Log == null)
                return;

            string weaponId = config.Id ?? "unknown";
            KickOutcomesLogged.TryGetValue(weaponId, out KickOutcome logged);
            if ((logged & outcome) != KickOutcome.None)
                return;

            bool debugCam = BetterArmory.UpgradesBridge.IsDebugThirdPersonCamActive();
            KickOutcome firstKey = outcome == KickOutcome.Applied && debugCam
                ? KickOutcome.AppliedUnderDebugCamera
                : outcome;
            if ((logged & firstKey) != KickOutcome.None)
                return;

            KickOutcomesLogged[weaponId] = logged | firstKey;
            bool applied = outcome == KickOutcome.Applied;
            Plugin.Log.LogMessage(
                $"[Y4NGZWeapons.recoil] kick weapon={weaponId} pitch={pitch:F2} yaw={yaw:F2} " +
                $"applied={(applied ? "true" : "false")} debugCam={(debugCam ? "true" : "false")}" +
                $" mult={feel:F2} ramp={WeaponRecoilSpring.RampSeconds * 1000f:F0}ms" +
                (applied ? string.Empty : " reason=" + KickFailureReason(outcome)));
        }

        private static string KickFailureReason(KickOutcome outcome)
        {
            switch (outcome)
            {
                case KickOutcome.NoCamera: return "no_camera";
                case KickOutcome.CameraMismatch: return "camera_mismatch";
                default: return "unknown";
            }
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
    /// Creates the residue janitor when the local client connects, so it runs before the first
    /// weapon shot and can also clean camera contamination inherited from an earlier session or
    /// another mod writer. <see cref="WeaponRecoil.ApplyKick"/> re-binds it if the camera changes.
    /// </summary>
    [HarmonyPatch(typeof(PlayerControllerB), "ConnectClientToPlayerObject")]
    internal static class WeaponRecoilDriverBootstrap
    {
        [HarmonyPostfix]
        private static void PostConnectClientToPlayerObject(PlayerControllerB __instance)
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
    /// Sits on the local player's gameplay camera. Each kick is queued on a
    /// <see cref="WeaponRecoilSpring"/>; every LateUpdate decays its bloom, and (when the look state
    /// can be written) steps it and writes that frame's whole
    /// look delta (the ramp delivering the kick over <see cref="WeaponRecoilSpring.RampSeconds"/>,
    /// plus recovery paying the spring portion back) to the player's authoritative look state in
    /// one call (see <see cref="WeaponRecoil"/>). The residue janitor below is unchanged: it heals
    /// camera local Y/Z contamination from other writers — this driver never writes those axes.
    /// </summary>
    internal sealed class WeaponRecoilDriver : MonoBehaviour
    {
        private const float ResidueEpsilonDegrees = 0.05f;
        // 1.0, not 0.1: sustained MX16A4 fire leaves 0.1-0.4 deg of residue after nearly every
        // burst, and at the old threshold each one wrote a "healing started/complete" pair —
        // 236 janitor lines in one session's log (#180), disk I/O and string composition on the
        // firing path. Only a genuinely anomalous residue (a stuck writer, a fight with another
        // camera mod) logs; ordinary burst residue is healed silently (#475 H4).
        private const float ResidueIndividualLogThresholdDegrees = 1.0f;
        private const float ResidueSafetyCapDegrees = 10f;
        // Every third-person-to-first-person hand-back passes through a large camera local yaw for
        // a frame or two (-57 to 121 deg, five times in the 2026-09-28 round). Only a residue the
        // janitor declines that outlasts this is a stuck camera worth a log line.
        private const float BeyondSafetyCapLogAfterSeconds = 1f;
        private const float ResidueHealingSpeed = 8f;
        private const float ParkourCooldownSeconds = 0.75f;
        // Ladders and other special interacts drive the camera themselves — the ladder coroutine
        // slerps gameplayCamera toward its parent and then hard-writes localEulerAngles = zero at
        // dismount (#287). The janitor lerping local Y/Z toward 0 underneath that is a second
        // writer on the same transform, which is the camera glitch. It also has to stay out of the
        // way AFTER the climb: vanilla's final write lands a frame or two after
        // inSpecialInteractAnimation clears, so the same cooldown shape parkour uses covers it.
        private const float SpecialInteractCooldownSeconds = 0.75f;
        // The debug camera's own cooldown, apart from parkour's, so the parkour-cooldown return
        // never short-circuits the debug-camera gate and the hand-back always gets the full window.
        private const float DebugCameraCooldownSeconds = 0.75f;

        private enum JanitorState
        {
            Unknown,
            ConfigDisabled,
            CameraUnavailable,
            KickActive,
            SessionActive,
            ParkourActive,
            DebugCameraActive,
            DebugCameraCooldown,
            ParkourCooldown,
            SpecialInteractActive,
            SpecialInteractCooldown,
            WithinEpsilon,
            BeyondSafetyCap,
            Healing,
        }

        /// <summary>The kick ramp, the spring still owed back, the bloom and the burst's climb
        /// (#680). The driver only decides when to step or settle it and writes what it returns.</summary>
        private readonly WeaponRecoilSpring _spring = new WeaponRecoilSpring();
        private JanitorState _janitorState;
        private bool _currentHealLogged;
        private float _parkourCooldownUntil;
        private float _debugCameraCooldownUntil;
        private float _specialInteractCooldownUntil;
        private float _beyondSafetyCapSince;
        private bool _beyondSafetyCapLogged;

        /// <summary>
        /// How far the muzzle is currently off the aim the player will recover to, degrees. This is
        /// the spring's pending bloom: the authored spring kick, unscaled by Recoil Strength,
        /// raised in full the moment a shot fires and decaying on the weapon's
        /// own <see cref="WeaponConfig.RecoilRecoverySpeed"/> — exactly the shape
        /// <see cref="WeaponAccuracy"/> wants for its recoil bloom term, with no second decay to
        /// keep in step. Not the camera's own debt (#680): the camera now lands over a ramp and
        /// springs back at <see cref="WeaponConfig.RecoilCameraRecoverySpeed"/>, and neither the
        /// feel multipliers nor that slower spring may move the cone.
        /// </summary>
        internal float PendingKickDegrees => _spring.PendingBloomDegrees;

        /// <summary>
        /// True muzzle climb accumulated over the current burst, degrees — the sum of the permanent
        /// fraction of every kick the ramp has delivered since the view was last settled. Resets
        /// when the camera spring settles, so it measures one burst rather than growing without
        /// bound for a whole session.
        ///
        /// Deliberately NOT fed into cone bloom: this is climb the player pulls back out with the
        /// mouse, and a reticle that grew once per shot and never came back would be wrong the moment
        /// they did. It is the honest measure of "how much did this burst walk", for diagnostics and
        /// for whatever a future steadiness or ADS model wants to do with it.
        /// </summary>
        internal float AccumulatedClimbDegrees => _spring.AccumulatedClimbDegrees;

        /// <summary>
        /// Queues one kick (see <see cref="WeaponRecoilSpring.Kick"/>). Returns false, and the spring
        /// records nothing, when this driver could not write the look state (no local player, no
        /// camera, or this driver sits on a camera that is not theirs) — the same three conditions
        /// <see cref="ApplyLookDelta"/> needs, checked here without writing.
        /// </summary>
        internal bool AddKick(
            float pitchDegrees,
            float yawDegrees,
            float cameraRecoverySpeed,
            float bloomRecoverySpeed,
            float permanentFraction,
            float feelMultiplier)
        {
            // Nothing lands on the look state yet: the spring delivers it from this frame's
            // LateUpdate over its ramp (#680). Until #680 the whole kick was written here in one
            // frame, a snap the eye never registered. The permanent fraction (pitch only: horizontal
            // drift the player never asked for is annoyance, not feel) is excluded from the spring,
            // so recovery gives back the rest and leaves a real climb the player pulls down against.
            // Yaw is pure spring.
            if (LookOwner() == null)
                return false;

            _spring.Kick(
                pitchDegrees,
                yawDegrees,
                cameraRecoverySpeed,
                bloomRecoverySpeed,
                permanentFraction,
                feelMultiplier);
            return true;
        }

        private void LateUpdate()
        {
            // Before the spring, not after: a climb that starts mid-burst must not have the
            // recovery delta written into the look state on the same frame the ladder takes the
            // camera, and must not have the rest of it waiting to fire on dismount (#287).
            bool inSpecialInteract = UpdateSpecialInteractSettle();

            // The bloom ledger is not look state, so it decays on every frame, including those with
            // no look owner. Gated with the camera spring it froze whenever the look state could not
            // be written, leaving PendingKickDegrees raised and the cone wide until a player returned.
            _spring.StepBloom(Time.deltaTime);

            if (!inSpecialInteract && _spring.Active)
            {
                // The camera spring only advances on a frame its delta can be written. With the
                // ramp, a step whose write failed would book delivered kick as debt the look state
                // never carried, and recovery would later pull the view below the aim it started from.
                PlayerControllerB player = LookOwner();
                if (player != null)
                {
                    // Ramp delivery and recovery, frame-rate independent, summed into ONE per-frame
                    // DELTA on the look state — there is no per-frame re-write of an offset for
                    // another camera writer to stomp, which is what made v1 vibrate.
                    _spring.Step(Time.deltaTime, out float pitchDelta, out float yawDelta);
                    ApplyLookDelta(player, pitchDelta, yawDelta);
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
        /// It DISCARDED that give-back until #288, which was wrong in both directions. The spring
        /// writes each kick into persistent look state — <c>cameraUp</c> and the body's yaw — and
        /// its debt is the record of how much of that is owed back. Drop the record and the debt is
        /// simply never paid: a terminal, a lever or any other <c>inSpecialInteractAnimation</c>
        /// prop entered mid-burst keeps the muzzle climb forever, and it accumulates over a session.
        /// The one-step payment is not the "recoil resumes after you get off the ladder" symptom
        /// that discarding was meant to fix — that was the spring paying out ACROSS the climb, frame
        /// by frame, which this still prevents by settling to zero on entry. A kick still on its
        /// ramp (#680) is dropped, not paid: it was never written, so nothing is owed. Also arms the
        /// janitor cooldown, so the gate outlives vanilla's own post-climb
        /// <c>localEulerAngles = Vector3.zero</c> write.
        /// </summary>
        private bool UpdateSpecialInteractSettle()
        {
            PlayerControllerB player = LookOwner();
            if (player == null)
                return false;

            if (!player.isClimbingLadder && !player.inSpecialInteractAnimation)
                return false;

            _specialInteractCooldownUntil =
                Time.unscaledTime + SpecialInteractCooldownSeconds;
            // Same shape as OnDisable's settle, and for the same reason: never strand the view above
            // the aim the player would have recovered to.
            if (_spring.Active)
            {
                _spring.Settle(out float pitchDelta, out float yawDelta);
                ApplyLookDelta(player, pitchDelta, yawDelta);
            }

            return true;
        }

        /// <summary>The local player when this driver sits on their gameplay camera, i.e. when
        /// their look state may be written; null otherwise.</summary>
        private PlayerControllerB LookOwner()
        {
            PlayerControllerB player = GameNetworkManager.Instance?.localPlayerController;
            if (player == null
                || player.gameplayCamera == null
                || player.gameplayCamera.transform != transform)
            {
                return null;
            }

            return player;
        }

        /// <summary>
        /// Applies a look-angle change through the same state LC itself renders from:
        /// <c>cameraUp</c> plus the camera's local X for pitch (both, so the change shows this
        /// frame AND survives LC's next Update), and the player body's yaw for the horizontal.
        /// <paramref name="player"/> comes from <see cref="LookOwner"/>. A zero change writes
        /// nothing (a kick under Recoil Strength 0, a frame where only the bloom is decaying), so the
        /// camera is left entirely to LC.
        /// </summary>
        private void ApplyLookDelta(PlayerControllerB player, float pitchDelta, float yawDelta)
        {
            if (pitchDelta == 0f && yawDelta == 0f)
                return;

            // Direct field access through the publicized game assembly (#475 M2); the reflection
            // read and write it replaced boxed a float twice per recoil frame.
            // Same clamp band PanicSlidePatch uses for this field; LC re-clamps on its own next
            // input tick anyway.
            float newUp = Mathf.Clamp(player.cameraUp + pitchDelta, -80f, 80f);
            player.cameraUp = newUp;

            // The orbit/frozen view has already been placed by the player's
            // LateUpdate. Keep the underlying look state current, but leave
            // that render transform to its owner until first person returns.
            if (!BetterArmory.UpgradesBridge.IsDebugThirdPersonCamActive())
            {
                Vector3 e = transform.localEulerAngles;
                e.x = newUp;
                transform.localEulerAngles = e;
            }

            if (!Mathf.Approximately(yawDelta, 0f))
            {
                Transform body = player.thisPlayerBody != null ? player.thisPlayerBody : player.transform;
                body.Rotate(0f, yawDelta, 0f, Space.World);
            }
        }

        /// <summary>
        /// Heals camera local Y/Z contamination left by other writers. Runs every LateUpdate, so the
        /// common frame — nothing to heal and no heal to close out — returns before the interaction
        /// session queries (#475 H4). The gates keep their order: each one that owns the camera or
        /// arms a cooldown is checked before residue is read against them.
        /// </summary>
        private void TickResidueJanitor()
        {
            if (!(Plugin.WeaponsCameraResidueJanitor?.Value ?? true))
            {
                EnterJanitorState(JanitorState.ConfigDisabled);
                return;
            }

            PlayerControllerB localPlayer = GameNetworkManager.Instance?.localPlayerController;
            if (localPlayer == null
                || localPlayer.gameplayCamera == null
                || localPlayer.gameplayCamera.transform != transform)
            {
                EnterJanitorState(JanitorState.CameraUnavailable);
                return;
            }

            // Ahead of the parkour gate: a ladder climb writes the camera's local rotation every
            // frame from vanilla's own coroutine, so the residue the janitor would "heal" here is
            // not residue at all — it is the live climb pose (#287).
            if (localPlayer.isClimbingLadder || localPlayer.inSpecialInteractAnimation)
            {
                _specialInteractCooldownUntil =
                    Time.unscaledTime + SpecialInteractCooldownSeconds;
                EnterJanitorState(JanitorState.SpecialInteractActive);
                return;
            }

            if (Time.unscaledTime < _specialInteractCooldownUntil)
            {
                EnterJanitorState(JanitorState.SpecialInteractCooldown);
                return;
            }

            if (SlideAnimationBridge.IsActive(localPlayer))
            {
                _parkourCooldownUntil = Time.unscaledTime + ParkourCooldownSeconds;
                EnterJanitorState(JanitorState.ParkourActive);
                return;
            }

            if (Time.unscaledTime < _parkourCooldownUntil)
            {
                EnterJanitorState(JanitorState.ParkourCooldown);
                return;
            }

            if (_spring.Active)
            {
                EnterJanitorState(JanitorState.KickActive);
                return;
            }

            Vector3 e = transform.localEulerAngles;
            float yaw = SignedAngle(e.y);
            float roll = SignedAngle(e.z);
            float maxResidue = Mathf.Max(Mathf.Abs(yaw), Mathf.Abs(roll));
            if (maxResidue <= ResidueEpsilonDegrees && _janitorState != JanitorState.Healing)
            {
                EnterJanitorState(JanitorState.WithinEpsilon);
                return;
            }

            // The Y4NGZDebugTools camera (third-person orbit, or "Freeze Camera Here") poses the
            // gameplay camera itself every frame, so its local yaw is that mod's live pose, not
            // residue. Without this gate the janitor read that pose as residue: the "beyond the
            // safety cap" warnings around debug-camera toggles in the #531 playtest, one after a
            // Chainsaw (zero recoil) session; under the cap it lerped a camera another mod owns
            // toward zero. It sits after the epsilon read so the cross-assembly call (Y4NGZUpgrades'
            // LedgeMantlePatch.IsDebugThirdPersonCamActive boxes a bool through FieldInfo.GetValue
            // while DebugTools is installed) never runs on a clean frame, the common frame of normal
            // play. Each residue frame seen under the debug camera re-arms its own cooldown,
            // so the hand-back after the toggle gets the full window. Every write to local Y/Z is
            // below these two gates.
            if (BetterArmory.UpgradesBridge.IsDebugThirdPersonCamActive())
            {
                _debugCameraCooldownUntil = Time.unscaledTime + DebugCameraCooldownSeconds;
                EnterJanitorState(JanitorState.DebugCameraActive);
                return;
            }

            if (Time.unscaledTime < _debugCameraCooldownUntil)
            {
                EnterJanitorState(JanitorState.DebugCameraCooldown);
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
                EnterJanitorState(JanitorState.SessionActive);
                return;
            }

            if (maxResidue <= ResidueEpsilonDegrees)
            {
                // Only reached mid-heal: close it out on an exact zero.
                transform.localEulerAngles = new Vector3(e.x, 0f, 0f);
                LogCurrentHealComplete(yaw, roll);
                _janitorState = JanitorState.WithinEpsilon;
                return;
            }

            if (maxResidue >= ResidueSafetyCapDegrees)
            {
                EnterJanitorState(JanitorState.BeyondSafetyCap);
                if (!_beyondSafetyCapLogged
                    && Time.unscaledTime - _beyondSafetyCapSince >= BeyondSafetyCapLogAfterSeconds)
                {
                    _beyondSafetyCapLogged = true;
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZWeapons.recoil] camera residue janitor declining a residue beyond " +
                        $"the {ResidueSafetyCapDegrees:0} deg safety cap for over " +
                        $"{BeyondSafetyCapLogAfterSeconds:0.#} s: localY={yaw:0.0000} localZ={roll:0.0000}");
                }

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

        /// <summary>A state the janitor passes through without healing. Silent: every one of them
        /// is routine, and the per-flip Info line they used to write was ~100 lines a round.
        /// Leaving <see cref="JanitorState.Healing"/> this way abandons the heal, so its
        /// completion line is not owed.</summary>
        private void EnterJanitorState(JanitorState state)
        {
            if (_janitorState == state)
                return;

            if (state == JanitorState.BeyondSafetyCap)
            {
                _beyondSafetyCapSince = Time.unscaledTime;
                _beyondSafetyCapLogged = false;
            }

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
            // view above the aim the player would have recovered to; a kick still on its ramp was
            // never written, so it is dropped rather than paid.
            if (_spring.Active)
            {
                _spring.Settle(out float pitchDelta, out float yawDelta);
                PlayerControllerB player = LookOwner();
                if (player != null)
                    ApplyLookDelta(player, pitchDelta, yawDelta);
            }

            _janitorState = JanitorState.Unknown;
            _currentHealLogged = false;
            _parkourCooldownUntil = 0f;
            _debugCameraCooldownUntil = 0f;
            _specialInteractCooldownUntil = 0f;
            _beyondSafetyCapSince = 0f;
            _beyondSafetyCapLogged = false;
        }
    }
}
