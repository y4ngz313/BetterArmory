using System.Collections.Generic;
using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The one place that answers "how wide is this weapon's cone <b>right now</b>" (#113).
    ///
    /// <b>What this replaced.</b> <see cref="WeaponConfig.SpreadDegrees"/> was a per-weapon constant
    /// read straight from config once per shot, and <see cref="Y4NGZWeaponBallistics"/> was its only
    /// consumer in the entire codebase. Nothing modulated it — there was no movement, sprint, stance
    /// or airborne term anywhere under <c>Weapons/</c>, so standing still and sprinting through a
    /// corridor produced byte-identical cones on every weapon. Meanwhile the crosshair read no
    /// weapon data at all: its only dynamic behaviour was a fixed 16 -> 24 px gap lerp.
    ///
    /// <b>Why one class serves both.</b> The reticle and the bullet answer the same question, so
    /// they resolve it from the same call. A crosshair sized from anything else is a lie the moment
    /// the two drift, and a lying crosshair is worse than the static one it replaced.
    ///
    /// <b>Degrees throughout; pixels only at the last step.</b> Everything here is a half-angle in
    /// degrees — the same unit ballistics traces with. <see cref="HalfAngleToViewRadius"/> is the
    /// only projection into screen space, and only the HUD calls it.
    ///
    /// <b>Owner-local.</b> Movement state exists only on the local player's machine, so this tracks
    /// exactly one weapon: the one the local player is holding. The resolved cone travels with the
    /// shot message (<see cref="Y4NGZWeaponNet.PublishShot"/>) rather than being recomputed remotely,
    /// because a remote client sampling its OWN movement would trace a different cone than the
    /// shooter did and the two would disagree about what the shot hit.
    /// </summary>
    internal static class WeaponAccuracy
    {
        /// <summary>
        /// Planar speed treated as "moving flat out" for the movement term. This is LC's default
        /// <c>PlayerControllerB.movementSpeed</c>, so ordinary walking reaches the full
        /// <see cref="WeaponConfig.MoveBloomMaxDegrees"/> and creeping scales in below it. Sprinting
        /// is a separate additive term, not a higher point on this ramp.
        /// </summary>
        private const float WalkSpeedReference = 4.6f;

        /// <summary>How fast the movement term chases its target. Movement bloom is a function of
        /// current state rather than an accumulator, so without this the reticle would snap the
        /// instant a key went down.</summary>
        private const float MoveBloomFollowSpeed = 9f;

        /// <summary>How long the controller must report ungrounded before it counts as airborne.
        /// Walking down a staircase drops <c>isGrounded</c> for a frame at a time; without a dwell
        /// the reticle would strobe on every step.</summary>
        private const float AirborneDwellSeconds = 0.08f;

        /// <summary>Longer than this since the last sample means the weapon was holstered, swapped
        /// or dropped in between. Bloom does not survive that — it would reappear on a gun that has
        /// been sitting in a pocket. Cheaper and more reliable than hooking every equip path.</summary>
        private const float StaleStateSeconds = 1f;

        private static bool _cosmeticListLogged;
        private static string _trackedConfigId = string.Empty;
        private static float _shotBloom;
        private static float _moveBloom;
        private static float _airborneFor;
        private static float _resolvedSpread;
        private static float _lastAdvanceTime = -999f;
        private static int _lastAdvanceFrame = -1;

        /// <summary>
        /// How settled the player's aim is: 1 perfectly still, 0 moving flat out. Currently sourced
        /// only from movement.
        ///
        /// <b>This is the ADS seam.</b> Aiming down sights is explicitly out of scope for now
        /// (Lawson: crouch and stand-still only), but when it lands it raises this scalar rather than
        /// adding a term — which is why the movement bloom below is expressed against it instead of
        /// against speed directly.
        /// </summary>
        internal static float AimSteadiness { get; private set; } = 1f;

        /// <summary>Live movement term, degrees. Exposed for diagnostics.</summary>
        internal static float MoveBloomDegrees => _moveBloom;

        /// <summary>Live accumulated fire term, degrees. Exposed for diagnostics.</summary>
        internal static float ShotBloomDegrees => _shotBloom;

        /// <summary>
        /// The weapon's cone half-angle before any bloom, in degrees.
        ///
        /// Almost always just <see cref="WeaponConfig.SpreadDegrees"/>. The flamethrower is the
        /// exception and the interesting one: <see cref="FlamethrowerStreamDriver"/> resolves damage
        /// as a genuine truncated cone, so its half-angle is <c>atan(EndRadius / MaxRange)</c> READ
        /// FROM those live constants. That makes it the only weapon in the set whose reticle size is
        /// derived from what the damage code actually does rather than authored by feel — and it
        /// stays correct for free if the stream is ever retuned.
        /// </summary>
        internal static float BaseHalfAngleDegrees(WeaponConfig config)
        {
            if (config == null)
                return 0f;

            if (config.FireMode == WeaponFireMode.ContinuousStream)
            {
                return Mathf.Atan2(
                    FlamethrowerStreamDriver.EndRadius,
                    FlamethrowerStreamDriver.MaxRange) * Mathf.Rad2Deg;
            }

            return Mathf.Max(0f, config.SpreadDegrees);
        }

        /// <summary>
        /// The cone this weapon would fire right now, in degrees:
        /// <c>(base + shotBloom + moveBloom + recoilBloom) * stance</c>.
        ///
        /// Safe to call at any cadence and from anywhere — state advances at most once per frame and
        /// integrates against elapsed time, so the HUD's every-frame call and the fire path's
        /// once-per-shot call cannot double-decay or disagree.
        ///
        /// Returns the unmodulated base for anyone who is not the local player, because there is no
        /// movement state to read for them.
        /// </summary>
        internal static float Sample(PlayerControllerB player, WeaponConfig config)
        {
            if (config == null)
                return 0f;

            float baseSpread = BaseHalfAngleDegrees(config);
            if (player == null || player != GameNetworkManager.Instance?.localPlayerController)
                return baseSpread;

            Advance(player, config, baseSpread);
            return _resolvedSpread;
        }

        /// <summary>
        /// Charge the fire term for one shot. Called after the shot resolves, never before: a weapon
        /// must not be punished by the recoil of the round it is currently firing, or the first shot
        /// out of a settled gun would already be inaccurate.
        /// </summary>
        internal static void OnShotFired(WeaponConfig config)
        {
            if (config == null || config.ShotBloomMaxDegrees <= 0f || config.ShotBloomPerShotDegrees <= 0f)
                return;

            if (config.Id != _trackedConfigId)
                ResetFor(config.Id);

            _shotBloom = Mathf.Min(
                _shotBloom + config.ShotBloomPerShotDegrees,
                config.ShotBloomMaxDegrees);

            // Force the next Sample to recompute rather than return this frame's cached value, so
            // the reticle opens on the frame the shot lands instead of the one after it.
            _lastAdvanceFrame = -1;
        }

        /// <summary>
        /// Name every weapon whose authored spread never reaches a bullet, once per session.
        ///
        /// Worth a log line rather than a comment because the condition is invisible from the config:
        /// <see cref="WeaponConfig.SpreadDegrees"/> is authored on all eleven weapons and looks live
        /// on every one of them, but only <see cref="Y4NGZWeaponBase"/> resolves shots through
        /// <see cref="Y4NGZWeaponBallistics"/>. The cloned generation fires through vanilla
        /// <c>ShotgunItem.ShootGun</c>, which applies no spread at all — so its cone is decoration,
        /// and anyone reading the catalog needs telling which half is which.
        /// </summary>
        internal static void LogCosmeticSpreadWeapons()
        {
            if (_cosmeticListLogged)
                return;

            _cosmeticListLogged = true;

            var cosmetic = new List<string>();
            foreach (WeaponConfig config in WeaponCatalog.All())
            {
                if (config.SpreadIsCosmetic)
                    cosmetic.Add($"{config.DisplayName} ({config.SpreadDegrees:0.##} deg)");
            }

            foreach (WeaponConfig config in WeaponCatalog.AllNative())
            {
                if (config.SpreadIsCosmetic)
                    cosmetic.Add($"{config.DisplayName} ({config.SpreadDegrees:0.##} deg)");
            }

            if (cosmetic.Count == 0)
            {
                Plugin.Log?.LogInfo(
                    "[Y4NGZWeapons.accuracy] Every registered weapon consumes its own spread; "
                    + "no reticle is sized from a number nothing reads.");
                return;
            }

            bool honestOnly = Plugin.CrosshairHonestSizingOnly == null
                              || Plugin.CrosshairHonestSizingOnly.Value;

            Plugin.Log?.LogInfo(
                $"[Y4NGZWeapons.accuracy] Spread is COSMETIC on {cosmetic.Count} weapon(s): "
                + $"{string.Join(", ", cosmetic.ToArray())}. These fire through vanilla "
                + "ShotgunItem.ShootGun, which applies no spread at all. "
                + $"'Crosshair / Honest Sizing Only' = {honestOnly}, so their reticles draw "
                + (honestOnly
                    ? "a fixed per-family size instead of their authored cone."
                    : "their authored cone anyway — decorative, by config.")
                + " Each clears as it migrates to the native base (#117).");
        }

        /// <summary>Drop all accumulated state. Called when the tracked weapon changes.</summary>
        private static void ResetFor(string configId)
        {
            _trackedConfigId = configId ?? string.Empty;
            _shotBloom = 0f;
            _moveBloom = 0f;
            _airborneFor = 0f;
            _resolvedSpread = 0f;
            AimSteadiness = 1f;

            // Force the next Advance past its once-per-frame guard. Without this, a reset that
            // happened on a frame already advanced would leave _resolvedSpread at the zero above —
            // and zero does not read as "unknown", it reads as a perfectly accurate weapon.
            _lastAdvanceFrame = -1;
        }

        private static void Advance(PlayerControllerB player, WeaponConfig config, float baseSpread)
        {
            float now = Time.time;

            if (config.Id != _trackedConfigId || now - _lastAdvanceTime > StaleStateSeconds)
                ResetFor(config.Id);

            if (Time.frameCount == _lastAdvanceFrame)
                return;

            // Clamped because a loading hitch must not decay a whole burst's bloom in one step, and
            // must not integrate the airborne dwell past its threshold either.
            float dt = Mathf.Clamp(now - _lastAdvanceTime, 0f, 0.25f);
            _lastAdvanceTime = now;
            _lastAdvanceFrame = Time.frameCount;

            // --- Fire term. Decays at the weapon's OWN recovery speed, so the reticle settles
            // exactly when the gun does. One authored number, two systems, never out of sync. ---
            float recovery = Mathf.Max(0.5f, config.RecoilRecoverySpeed);
            _shotBloom *= Mathf.Exp(-recovery * dt);
            if (_shotBloom < 0.001f)
                _shotBloom = 0f;

            // --- Movement signals. Planar speed comes from thisController.velocity and NOT from
            // averageVelocity, which is a fall-damage accumulator and says nothing about how the
            // player is moving now. ---
            CharacterController controller = player.thisController;
            bool grounded = controller != null && controller.isGrounded;

            Vector3 planar = controller != null ? controller.velocity : Vector3.zero;
            planar.y = 0f;
            AimSteadiness = 1f - Mathf.Clamp01(planar.magnitude / WalkSpeedReference);

            // Cross-check the ungrounded state against what the player is actually doing: a ladder
            // and a slide both report ungrounded while being perfectly stable stances, and a single
            // ungrounded frame on a stair nose is not a jump. isFallingFromJump skips the dwell
            // because a deliberate jump should open the reticle immediately.
            bool ungrounded = !grounded
                              && !player.isClimbingLadder
                              && !player.isPlayerSliding
                              && !player.inSpecialInteractAnimation;
            _airborneFor = ungrounded ? _airborneFor + dt : 0f;
            bool airborne = player.isFallingFromJump
                            || (ungrounded && _airborneFor >= AirborneDwellSeconds);

            float moveTarget = config.MoveBloomMaxDegrees * (1f - AimSteadiness)
                               + (player.isSprinting ? config.SprintBloomDegrees : 0f)
                               + (airborne ? config.AirborneBloomDegrees : 0f);
            _moveBloom = Mathf.Lerp(
                _moveBloom, moveTarget, 1f - Mathf.Exp(-MoveBloomFollowSpeed * dt));

            // --- Recoil term. The driver writes the kick into the player's real look state (over a
            // short ramp since #680), so the shot genuinely goes where the crosshair is; what is left
            // to represent is that the muzzle has not settled yet. PendingKickDegrees is the spring's
            // pending bloom: the authored spring kick, raised in full on the shot and decaying at the
            // weapon's RecoilRecoverySpeed (the same speed as the shot bloom above), with nothing to
            // keep in sync. It ignores Recoil Strength and the camera's own
            // spring-back speed, which are camera feel only (#680). The permanent climb is
            // deliberately excluded: the player pulls it out with the mouse, and a reticle that grew
            // once per shot and never came back would be wrong the moment they did. ---
            float recoilBloom = 0f;
            WeaponRecoilDriver driver = WeaponRecoil.ActiveDriver;
            if (driver != null)
                recoilBloom = Mathf.Max(0f, config.RecoilBloomScale) * driver.PendingKickDegrees;

            // --- Stance. The only term that can make a weapon better than its authored spread. ---
            float stance = grounded && player.isCrouching
                ? Mathf.Clamp(config.CrouchSpreadMultiplier, 0.05f, 1f)
                : 1f;

            _resolvedSpread = Mathf.Max(
                0f, (baseSpread + _shotBloom + _moveBloom + recoilBloom) * stance);
        }

        /// <summary>
        /// Project a cone half-angle onto the rendered view, in the view's own units.
        ///
        /// <paramref name="viewHeightUnits"/> must be the height of the RawImage the gameplay camera
        /// renders into, not <c>Screen.height</c>: the crosshair parents into that same canvas, so
        /// this needs no scale factor and no reference-resolution assumption and stays correct across
        /// a resolution or aspect change.
        ///
        /// <paramref name="verticalFovDeg"/> is read live from the camera every frame on purpose. LC
        /// lerps it — 66 walking, 68 sprinting, 60 terminal, 46 inspecting — so the reticle shrinks
        /// about 3.7% when sprinting. That is geometrically correct rather than a designed effect,
        /// and it is free.
        /// </summary>
        internal static float HalfAngleToViewRadius(
            float halfAngleDeg, float viewHeightUnits, float verticalFovDeg)
        {
            if (halfAngleDeg <= 0f || viewHeightUnits <= 0f)
                return 0f;

            float halfFov = Mathf.Clamp(verticalFovDeg, 1f, 179f) * 0.5f * Mathf.Deg2Rad;
            return 0.5f * viewHeightUnits * Mathf.Tan(halfAngleDeg * Mathf.Deg2Rad) / Mathf.Tan(halfFov);
        }
    }
}
