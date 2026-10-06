using System.Collections;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Drives the weapon's own moving parts — the slide, hammer, trigger, magazine and safety of the
    /// bundled M1911 — as distinct from the player's arms (gate 6) and from the third-person body
    /// animation the cloned generation retargets.
    ///
    /// <b>This is the cheap half of weapon animation, and deliberately so.</b> The prop clips drive
    /// named children of a model we build and ship ourselves. There is no Lethal Company rig
    /// involved, nothing to retarget, and no bone-path rewriting: the authored curve paths
    /// (<c>Root</c>, <c>Root/Slider</c>, ...) already resolve verbatim against the bundled hierarchy.
    /// The arms retarget shares none of that and is a separate, much larger job.
    ///
    /// <b>Everything structural is decided at build time.</b> <c>BuildY4NGZM1911Bundle</c> places the
    /// <see cref="Animator"/> on the node the clip paths are relative to, proves every curve binds to
    /// a real transform, and proves the slide travels 4 cm by sampling it. So this class does not
    /// search, guess or repair: it looks for the Animator the bundle promised, and reports it once if
    /// it is not there. A weapon whose model fell back to the placeholder box has no Animator at all,
    /// which is not an error — the box has no moving parts.
    ///
    /// <b>Cosmetic, therefore local.</b> Driven from <c>ApplyShot</c>, which already runs on every
    /// client, exactly like the muzzle flash. Nothing here is networked and nothing here is
    /// authoritative; a client that somehow missed a shot shows a still slide, not a desync.
    /// </summary>
    internal sealed class WeaponPropAnimation : MonoBehaviour
    {
        private const string LogPrefix = "[Y4NGZPropAnim]";

        // Mirrors the state names BuildY4NGZM1911Bundle authors into the controller. Renaming one
        // side silently stops the prop moving, so HasState is checked at attach time rather than
        // trusting the pair to stay in step.
        private const string RestState = "Rest";
        private const string FireState = "Fire";
        private const string LockedState = "FireLocked";
        private const string ReloadEmptyState = "ReloadEmpty";

        private static readonly int RestHash = Animator.StringToHash(RestState);
        private static readonly int FireHash = Animator.StringToHash(FireState);
        private static readonly int LockedHash = Animator.StringToHash(LockedState);
        private static readonly int ReloadEmptyHash = Animator.StringToHash(ReloadEmptyState);
        private static readonly int[] ReloadRoundHashes =
        {
            0,
            Animator.StringToHash("Reload1"),
            Animator.StringToHash("Reload2"),
            Animator.StringToHash("Reload3"),
            Animator.StringToHash("Reload4"),
        };

        private Animator _animator;
        private float _fireLength = 0.05f;
        private bool _hasLocked;
        private bool _hasReloadEmpty;
        private readonly bool[] _hasReloadRounds = new bool[5];
        private Coroutine _lockRoutine;
        /// <summary>The reload state <see cref="PlayReload"/> started when it is the take for exactly
        /// the transaction being reloaded, else 0. The clock <see cref="TryGetReloadClipSeconds"/>
        /// publishes is only meaningful for that state.</summary>
        private int _reloadClockState;
        private float _reloadPlaybackSpeed = 1f;
        /// <summary>The frame <see cref="PlayReload"/> ran on. Until the Animator's own update that
        /// frame, it still reports the state it was in before, which after a back-to-back reload can
        /// be the same take far into its playhead.</summary>
        private int _reloadClockFrame = -1;

        /// <summary>
        /// Attach to a live weapon, or return null when this weapon has no animated prop. Null is a
        /// supported, silent outcome: it is what the placeholder-box fallback produces, and every
        /// call site null-conditions rather than branching on the model.
        /// </summary>
        internal static WeaponPropAnimation Attach(Y4NGZWeaponBase weapon)
        {
            if (weapon == null)
                return null;

            Animator animator = weapon.GetComponentInChildren<Animator>(true);
            if (animator == null)
            {
                if (WeaponVfxDiagnostics.Once("propanim.none." + weapon.ConfigId))
                    WeaponVfxDiagnostics.Emit(
                        $"{LogPrefix} '{weapon.ConfigId}' mounted no Animator. Expected when the model " +
                        "bundle is missing and the placeholder box is showing; a bug otherwise.");
                return null;
            }

            var prop = weapon.gameObject.AddComponent<WeaponPropAnimation>();
            prop._animator = animator;
            // AlwaysAnimate is authored into the bundle, but a held prop that freezes mid-cycle
            // because it drifted off-screen is a miserable thing to diagnose from a play session, so
            // it is re-asserted here where it costs nothing.
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;

            RuntimeAnimatorController controller = animator.runtimeAnimatorController;
            if (controller != null)
            {
                foreach (AnimationClip clip in controller.animationClips)
                {
                    if (clip != null && clip.name.EndsWith("_Fire", System.StringComparison.Ordinal))
                    {
                        prop._fireLength = Mathf.Max(0.01f, clip.length);
                        break;
                    }
                }
            }

            prop._hasLocked = animator.HasState(0, LockedHash);
            prop._hasReloadEmpty = animator.HasState(0, ReloadEmptyHash);
            for (int rounds = 1; rounds <= 4; rounds++)
                prop._hasReloadRounds[rounds] = animator.HasState(0, ReloadRoundHashes[rounds]);

            if (WeaponVfxDiagnostics.Once("propanim.attach." + weapon.ConfigId))
                WeaponVfxDiagnostics.Emit(
                    $"{LogPrefix} '{weapon.ConfigId}' animator on '{animator.gameObject.name}' " +
                    $"controller='{(controller != null ? controller.name : "NULL")}' " +
                    $"clips={(controller != null ? controller.animationClips.Length : 0)} " +
                    $"hasRest={animator.HasState(0, RestHash)} hasFire={animator.HasState(0, FireHash)} " +
                    $"hasLocked={prop._hasLocked} hasReloadEmpty={prop._hasReloadEmpty} " +
                    $"reloadRounds={prop.CountReloadRoundStates()}/4 " +
                    $"fireLength={prop._fireLength:F3}s.");

            return prop;
        }

        /// <summary>
        /// Cycle the slide. <paramref name="lockSlideBack"/> leaves it held open afterwards, which is
        /// what an M1911 does on its last round — the authored <c>Fire_Out</c> pose exists for exactly
        /// that and would otherwise go unused.
        ///
        /// The fire clip both starts and ends at the rest pose, so an ordinary shot needs no return
        /// state and no transition: when the clip runs out the weapon is already sitting where it
        /// began.
        /// </summary>
        internal void PlayFire(bool lockSlideBack)
        {
            if (_animator == null)
                return;

            CancelPendingLock();
            _reloadClockState = 0;
            _animator.speed = 1f;
            _animator.Play(FireHash, 0, 0f);

            if (lockSlideBack && _hasLocked)
                _lockRoutine = StartCoroutine(LockAfterFire());
        }

        /// <summary>
        /// Play the weapon-side reload that matches the gameplay transaction. Kar98K publishes an
        /// authored empty sequence and one-through-four-round composites; older prop controllers
        /// simply report no matching state and continue using their existing Rest/Fire behavior.
        /// <paramref name="playbackSpeed"/> is the speed the third-person body is actually running
        /// this reload at (#443 Sleight of Hand; 1 unless the Interactions session accepted a
        /// faster one), so the moving parts stay with the hands that work them;
        /// <see cref="PlayRest"/> and <see cref="PlayFire"/> put it back to 1.
        /// </summary>
        internal void PlayReload(bool wasEmpty, int roundsDrawn, float playbackSpeed)
        {
            if (_animator == null)
                return;

            CancelPendingLock();
            _reloadClockState = 0;
            _reloadPlaybackSpeed = playbackSpeed;
            _reloadClockFrame = Time.frameCount;
            _animator.speed = playbackSpeed;
            if (wasEmpty && _hasReloadEmpty)
            {
                _animator.Play(ReloadEmptyHash, 0, 0f);
                _reloadClockState = ReloadEmptyHash;
                return;
            }

            int rounds = Mathf.Clamp(roundsDrawn, 1, 4);
            if (_hasReloadRounds[rounds])
            {
                _animator.Play(ReloadRoundHashes[rounds], 0, 0f);
                // A clamped count shows the four-round take for a longer transaction; its playhead
                // would run out a whole beat early, so it is shown but never used as the clock.
                if (rounds == roundsDrawn)
                    _reloadClockState = ReloadRoundHashes[rounds];
            }
        }

        /// <summary>
        /// Seconds into the reload take the prop is showing, in the take's own authored time (#473).
        /// <see cref="Y4NGZWeaponBase"/> schedules its staged reload cues and round commits on this
        /// instead of a parallel timer. False — the caller keeps its timer — when no reload take is
        /// playing for this exact transaction, before the Animator has applied the state
        /// <see cref="PlayReload"/> asked for (the frame of the call itself), after anything else
        /// replaced it, or when the take runs at a different pace than
        /// <paramref name="expectedPlaybackSpeed"/>, the pace the reload's gameplay timeline is on.
        /// </summary>
        internal bool TryGetReloadClipSeconds(float expectedPlaybackSpeed, out float seconds)
        {
            seconds = 0f;
            if (_reloadClockState == 0 || _animator == null || !_animator.isActiveAndEnabled
                || Time.frameCount == _reloadClockFrame)
                return false;
            if (Mathf.Abs(_reloadPlaybackSpeed - expectedPlaybackSpeed) > 0.01f)
                return false;

            AnimatorStateInfo state = _animator.GetCurrentAnimatorStateInfo(0);
            if (state.shortNameHash != _reloadClockState)
                return false;

            seconds = state.normalizedTime * state.length;
            return true;
        }

        /// <summary>Return to the carry pose, releasing a locked-back slide. Called when a reload
        /// completes, on the owner and on every remote client alike.</summary>
        internal void PlayRest()
        {
            if (_animator == null)
                return;

            CancelPendingLock();
            _reloadClockState = 0;
            _animator.speed = 1f;
            _animator.Play(RestHash, 0, 0f);
        }

        private IEnumerator LockAfterFire()
        {
            yield return new WaitForSeconds(_fireLength);
            _lockRoutine = null;
            if (_animator != null)
                _animator.Play(LockedHash, 0, 0f);
        }

        private void CancelPendingLock()
        {
            if (_lockRoutine == null)
                return;
            StopCoroutine(_lockRoutine);
            _lockRoutine = null;
        }

        private int CountReloadRoundStates()
        {
            int count = 0;
            for (int rounds = 1; rounds <= 4; rounds++)
            {
                if (_hasReloadRounds[rounds])
                    count++;
            }
            return count;
        }
    }
}
