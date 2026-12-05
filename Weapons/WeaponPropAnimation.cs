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
    /// search, guess or repair: it looks for the Animator the bundle promised, and attaches nothing
    /// without one. A weapon whose model fell back to the placeholder box has no Animator at all,
    /// which is not an error — the box has no moving parts.
    ///
    /// <b>Cosmetic, therefore local.</b> Driven from <c>ApplyShot</c>, which already runs on every
    /// client, exactly like the muzzle flash. Nothing here is networked and nothing here is
    /// authoritative; a client that somehow missed a shot shows a still slide, not a desync.
    /// </summary>
    internal sealed class WeaponPropAnimation : MonoBehaviour
    {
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

        // Trigger parameters authored by opted-in world-prop controllers instead of direct state
        // playback. FireOut keeps priority for launcher controllers (BA_RPG7_World, #531);
        // other trigger controllers may use Fire. Weapons that do not opt in keep the state path.
        private const string FireOutTrigger = "FireOut";
        private const string FireTrigger = "Fire";
        private const string ReloadTrigger = "Reload";
        private static readonly int FireOutTriggerHash = Animator.StringToHash(FireOutTrigger);
        private static readonly int FireTriggerHash = Animator.StringToHash(FireTrigger);
        private static readonly int ReloadTriggerHash = Animator.StringToHash(ReloadTrigger);

        /// <summary>Descendant whose renderers show the rocket seated in the tube (#531).</summary>
        internal const string RocketSeatName = "RocketSeat";
        /// <summary>While the seat's renderers are unresolved, <see cref="SetRocketSeatVisible"/>
        /// searches for them no sooner than this (unscaled time) after the last miss.</summary>
        private const float RocketSeatRetrySeconds = 0.5f;

        // Layer-0 states of a launcher world prop (BA_RPG7_Prop, #531). Only FireOut parks the
        // rocket out of the tube; Hold and Reload keep it on the seat. Checked with HasState on
        // first use (EnsureLauncherRocketSeated) rather than trusted.
        private const string LauncherHoldState = "Hold";
        private const string LauncherReloadState = "Reload";
        private const string LauncherFireOutState = "FireOut";
        private static readonly int LauncherHoldHash = Animator.StringToHash(LauncherHoldState);
        private static readonly int LauncherReloadHash = Animator.StringToHash(LauncherReloadState);
        private static readonly int LauncherFireOutHash = Animator.StringToHash(LauncherFireOutState);

        private Animator _animator;
        private float _fireLength = 0.05f;
        private bool _hasLocked;
        private bool _hasReloadEmpty;
        private bool _hasRest;
        private bool _hasFireOutTrigger;
        private bool _hasReloadTrigger;
        /// <summary>The fire dispatch selected once from the asset opt-in and Trigger parameters.</summary>
        private WeaponPropFireMode _fireMode;
        private readonly bool[] _hasReloadRounds = new bool[5];
        private Renderer[] _rocketSeatRenderers;
        /// <summary>The <c>Time.unscaledTime</c> before which a missing seat is not searched for again.</summary>
        private float _rocketSeatRetryAt;
        /// <summary>The seat state <see cref="SetRocketSeatVisible"/> last wrote in full, valid once
        /// the seat's renderers are resolved.</summary>
        private bool _rocketSeatWantedVisible;
        /// <summary>The <c>RocketSeat</c> transform, resolved only for <see cref="DescribeRocketSeat"/>.</summary>
        private Transform _rocketSeatTransform;
        private bool _launcherStatesResolved;
        /// <summary>The controller has the <c>Hold</c>, <c>Reload</c> and <c>FireOut</c> states.</summary>
        private bool _hasLauncherStates;
        /// <summary>Length of the controller's <c>*_Reload</c> clip in seconds; 0 when it has none.</summary>
        private float _launcherReloadClipLength;
        /// <summary><see cref="EnsureLauncherRocketSeated"/> has corrected the current <c>FireOut</c>
        /// entry; cleared once layer 0 is in any other state, and by each new <c>FireOut</c> trigger.</summary>
        private bool _launcherSeatCorrected;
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
        /// <summary>Bool parameters <see cref="SetBool"/> has looked up, by name: the parameter's
        /// hash, or <see cref="MissingParameter"/> when the controller has no Bool of that name
        /// (#531 chainsaw <c>Revving</c>).</summary>
        private System.Collections.Generic.Dictionary<string, int> _boolParameters;
        /// <summary>Trigger parameters <see cref="SetTrigger"/> has looked up, the same way
        /// (#531 chainsaw <c>Pull</c>).</summary>
        private System.Collections.Generic.Dictionary<string, int> _triggerParameters;
        private const int MissingParameter = 0;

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
                return null;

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

            prop._hasRest = animator.HasState(0, RestHash);
            prop._hasLocked = animator.HasState(0, LockedHash);
            prop._hasReloadEmpty = animator.HasState(0, ReloadEmptyHash);
            for (int rounds = 1; rounds <= 4; rounds++)
                prop._hasReloadRounds[rounds] = animator.HasState(0, ReloadRoundHashes[rounds]);

            // Opt-in: a controller that merely happens to have a trigger of the same name never
            // leaves the state-name path.
            WeaponModelAssetSet assets = WeaponModelRuntimeAssets.ById(weapon.ConfigId);
            bool worldPropUsesTriggers = assets != null && assets.WorldPropUsesTriggers;
            bool hasFireTrigger = false;
            if (worldPropUsesTriggers)
            {
                foreach (AnimatorControllerParameter parameter in animator.parameters)
                {
                    if (parameter.type != AnimatorControllerParameterType.Trigger)
                        continue;
                    if (parameter.nameHash == FireOutTriggerHash)
                        prop._hasFireOutTrigger = true;
                    else if (parameter.nameHash == ReloadTriggerHash)
                        prop._hasReloadTrigger = true;
                    else if (parameter.nameHash == FireTriggerHash)
                        hasFireTrigger = true;
                }
            }
            prop._fireMode = WeaponPropFireModeRules.Choose(
                worldPropUsesTriggers, prop._hasFireOutTrigger, hasFireTrigger);

            return prop;
        }

        /// <summary>
        /// Show or hide the rocket seated in the tube: every renderer under the descendant named
        /// exactly <c>RocketSeat</c> (#531). Uses <see cref="Renderer.forceRenderingOff"/>, not
        /// <c>enabled</c>, so it composes with vanilla's pocketing and the first-person hide of
        /// the held model, which both write <c>enabled</c> and restore it later. The full state is
        /// written only when <paramref name="visible"/> flips or the renderers were just resolved.
        /// On any other frame only the hide direction is repaired: while hidden, a renderer some
        /// other writer turned back on is forced off again. Showing is never re-applied, because
        /// Y4NGZUpgrades' Camo Shell cloak hides a cloaked holder's item renderers through the same
        /// flag on observers and must win. While the seat is not found (the model can mount after
        /// this component) it is searched for again at most every
        /// <see cref="RocketSeatRetrySeconds"/>; a model without a <c>RocketSeat</c> therefore
        /// costs one hierarchy walk per interval and is otherwise ignored.
        /// </summary>
        internal void SetRocketSeatVisible(bool visible)
        {
            bool resolved = false;
            if (_rocketSeatRenderers == null)
            {
                float now = Time.unscaledTime;
                if (now < _rocketSeatRetryAt)
                    return;
                _rocketSeatRenderers = FindRocketSeatRenderers(transform);
                if (_rocketSeatRenderers == null)
                {
                    _rocketSeatRetryAt = now + RocketSeatRetrySeconds;
                    return;
                }
                resolved = true;
            }

            if (resolved || visible != _rocketSeatWantedVisible)
            {
                _rocketSeatWantedVisible = visible;
                ApplyRocketSeatVisible(_rocketSeatRenderers, visible);
            }
            else if (!visible)
            {
                ApplyRocketSeatVisible(_rocketSeatRenderers, false);
            }
        }

        /// <summary>Renderers under the first descendant of <paramref name="root"/> named exactly
        /// <see cref="RocketSeatName"/>, or null when there is no such descendant or it carries no
        /// renderer. Shared with the first-person prop.</summary>
        internal static Renderer[] FindRocketSeatRenderers(Transform root)
        {
            Transform seat = FindDescendantByExactName(root, RocketSeatName);
            if (seat == null)
                return null;

            Renderer[] renderers = seat.GetComponentsInChildren<Renderer>(true);
            return renderers.Length > 0 ? renderers : null;
        }

        /// <summary>Sets <see cref="Renderer.forceRenderingOff"/> to <c>!visible</c> on every live
        /// renderer whose flag differs. Shared with the first-person prop.</summary>
        internal static void ApplyRocketSeatVisible(Renderer[] renderers, bool visible)
        {
            bool forcedOff = !visible;
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer renderer = renderers[i];
                if (renderer != null && renderer.forceRenderingOff != forcedOff)
                    renderer.forceRenderingOff = forcedOff;
            }
        }

        /// <summary>
        /// Launcher world props only (both the <c>FireOut</c> and <c>Reload</c> triggers, and the
        /// <c>Hold</c>, <c>Reload</c> and <c>FireOut</c> states on layer 0): when the seat shows
        /// (<paramref name="seatVisible"/>) but the prop still rests in <c>FireOut</c>, the only take
        /// that parks the rocket out of the tube, because its <c>Reload</c> trigger was lost, jump it
        /// back onto a seated pose. While <paramref name="reloading"/> that is the reload take at
        /// <paramref name="reloadClipSeconds"/> of clip time, else <c>Hold</c>; see
        /// <see cref="RocketRules.ResolveSeatPoseCorrection"/>. A latched <c>Reload</c> trigger is
        /// cleared first so it cannot replay the take afterwards. At most once per <c>FireOut</c>
        /// entry: the correction latches until layer 0 is seen in another state or
        /// <see cref="PlayFire"/> sets a new <c>FireOut</c> trigger, so something else holding the
        /// prop in <c>FireOut</c> costs one <c>Play</c> and one receipt, not one per frame. True when
        /// the prop was corrected. Cosmetic and local, like everything else here.
        /// </summary>
        internal bool EnsureLauncherRocketSeated(bool seatVisible, bool reloading, float reloadClipSeconds)
        {
            if (!_hasFireOutTrigger || !_hasReloadTrigger || _animator == null
                || !_animator.isActiveAndEnabled || !_animator.isInitialized || !ResolveLauncherStates())
            {
                _launcherSeatCorrected = false;
                return false;
            }

            // Read even while the seat is hidden, so the latch clears on the first frame the prop
            // is out of FireOut, whatever the seat shows then.
            bool rocketOut = _animator.GetCurrentAnimatorStateInfo(0).shortNameHash == LauncherFireOutHash;
            if (!rocketOut)
                _launcherSeatCorrected = false;
            if (_launcherSeatCorrected)
                return false;

            switch (RocketRules.ResolveSeatPoseCorrection(seatVisible, rocketOut, _animator.IsInTransition(0), reloading))
            {
                case RocketSeatPoseCorrection.Reload:
                    _animator.ResetTrigger(ReloadTriggerHash);
                    _animator.Play(
                        LauncherReloadHash, 0,
                        RocketRules.ReloadPoseNormalizedTime(reloadClipSeconds, _launcherReloadClipLength));
                    _launcherSeatCorrected = true;
                    return true;

                case RocketSeatPoseCorrection.Hold:
                    _animator.ResetTrigger(ReloadTriggerHash);
                    _animator.Play(LauncherHoldHash, 0, 0f);
                    _launcherSeatCorrected = true;
                    return true;

                default:
                    return false;
            }
        }

        /// <summary>Whether the controller has the three launcher states, and the length of its
        /// <c>*_Reload</c> clip, both looked up once on an initialised Animator and cached.</summary>
        private bool ResolveLauncherStates()
        {
            if (_launcherStatesResolved)
                return _hasLauncherStates;

            _launcherStatesResolved = true;
            _hasLauncherStates = _animator.HasState(0, LauncherHoldHash)
                && _animator.HasState(0, LauncherReloadHash)
                && _animator.HasState(0, LauncherFireOutHash);
            _launcherReloadClipLength = 0f;
            RuntimeAnimatorController controller = _animator.runtimeAnimatorController;
            if (controller != null)
            {
                foreach (AnimationClip clip in controller.animationClips)
                {
                    if (clip != null && clip.name.EndsWith("_Reload", System.StringComparison.Ordinal))
                    {
                        _launcherReloadClipLength = clip.length;
                        break;
                    }
                }
            }

            return _hasLauncherStates;
        }

        /// <summary>
        /// One line describing the world seat for the RPG-7's seat receipt: the prop's layer-0
        /// state, the seat's first renderer's flags, and the local position of the seat's parent
        /// (the <c>Rocket</c> bone the takes move). Allocates; call only when something changed.
        /// </summary>
        internal string DescribeRocketSeat()
        {
            string state = "other";
            bool inTransition = false;
            if (_animator != null && _animator.isActiveAndEnabled && _animator.isInitialized)
            {
                int hash = _animator.GetCurrentAnimatorStateInfo(0).shortNameHash;
                if (hash == LauncherHoldHash)
                    state = LauncherHoldState;
                else if (hash == LauncherReloadHash)
                    state = LauncherReloadState;
                else if (hash == LauncherFireOutHash)
                    state = LauncherFireOutState;
                inTransition = _animator.IsInTransition(0);
            }

            Renderer first = _rocketSeatRenderers != null ? _rocketSeatRenderers[0] : null;
            string renderers = _rocketSeatRenderers != null ? _rocketSeatRenderers.Length.ToString() : "none";
            string forcedOff = first != null ? first.forceRenderingOff.ToString() : "-";
            string enabled = first != null ? first.enabled.ToString() : "-";

            if (_rocketSeatTransform == null)
                _rocketSeatTransform = FindDescendantByExactName(transform, RocketSeatName);
            Transform rocket = _rocketSeatTransform != null ? _rocketSeatTransform.parent : null;
            string rocketLocal = rocket != null ? rocket.localPosition.ToString("F3") : "none";

            return $"state={state} inTransition={inTransition} renderers={renderers} " +
                $"forcedOff={forcedOff} enabled={enabled} rocketLocal={rocketLocal}";
        }

        /// <summary>First descendant of <paramref name="root"/> named exactly <paramref name="name"/>
        /// (ordinal, depth-first), or null. Shared with <see cref="Y4NGZWeaponBase"/>'s rocket anchors.</summary>
        internal static Transform FindDescendantByExactName(Transform root, string name)
        {
            if (root == null)
                return null;

            for (int i = 0; i < root.childCount; i++)
            {
                Transform child = root.GetChild(i);
                if (string.Equals(child.name, name, System.StringComparison.Ordinal))
                    return child;

                Transform found = FindDescendantByExactName(child, name);
                if (found != null)
                    return found;
            }

            return null;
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
            if (_fireMode == WeaponPropFireMode.FireOutTrigger)
            {
                // Launcher controllers: the FireOut trigger owns the whole shot. A stale reload
                // trigger left latched would otherwise replay the reload after the launch. Each
                // new FireOut entry re-arms the seat guard (EnsureLauncherRocketSeated), even one
                // the Animator takes in the same update as the last correction.
                if (_hasReloadTrigger)
                    _animator.ResetTrigger(ReloadTriggerHash);
                _animator.SetTrigger(FireOutTriggerHash);
                _launcherSeatCorrected = false;
                return;
            }
            if (_fireMode == WeaponPropFireMode.FireTrigger)
            {
                _animator.SetTrigger(FireTriggerHash);
                return;
            }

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
            if (_hasReloadTrigger)
            {
                // One authored reload for both cases. No state is tracked as the reload clock, so
                // TryGetReloadClipSeconds reports false and the caller keeps its own timer.
                if (_hasFireOutTrigger)
                    _animator.ResetTrigger(FireOutTriggerHash);
                _animator.SetTrigger(ReloadTriggerHash);
                return;
            }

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
            // A trigger-driven controller returns to its idle state on its own; it may have no
            // Rest state, and playing a missing state only logs an Animator warning.
            if (_hasReloadTrigger && !_hasRest)
                return;
            _animator.Play(RestHash, 0, 0f);
        }

        /// <summary>
        /// Set an authored Animator bool, such as the chainsaw's <c>Revving</c> (#531). Only a
        /// controller that declares a Bool parameter of exactly that name is touched: setting an
        /// undeclared parameter makes the Animator log a warning every call, and the caller drives
        /// this every time its state changes. The parameter scan is done once per name, the same
        /// way <see cref="Attach"/> detects the launcher triggers; a controller that is not
        /// initialised yet (its parameters read empty) is scanned again on the next call rather
        /// than cached as missing. Returns true only when the value was written, so a caller that
        /// skips repeats can retry until the controller is ready.
        /// </summary>
        internal bool SetBool(string name, bool value)
        {
            if (!TryResolveParameter(ref _boolParameters, name, AnimatorControllerParameterType.Bool, out int hash))
                return false;

            _animator.SetBool(hash, value);
            return true;
        }

        /// <summary>
        /// Fire an authored Animator trigger, such as the chainsaw world prop's <c>Pull</c> (#531),
        /// under the same rules as <see cref="SetBool"/>: only a controller that declares a Trigger
        /// parameter of exactly that name is touched, the lookup is done once per name and cached
        /// (present or missing), and false means nothing was set.
        /// </summary>
        internal bool SetTrigger(string name)
        {
            if (!TryResolveParameter(ref _triggerParameters, name, AnimatorControllerParameterType.Trigger, out int hash))
                return false;

            _animator.SetTrigger(hash);
            return true;
        }

        /// <summary>The hash of the <paramref name="type"/> parameter named
        /// <paramref name="name"/>, scanned once and cached in <paramref name="cache"/>; a
        /// controller that is not initialised yet is scanned again on the next call.</summary>
        private bool TryResolveParameter(
            ref System.Collections.Generic.Dictionary<string, int> cache,
            string name,
            AnimatorControllerParameterType type,
            out int hash)
        {
            hash = MissingParameter;
            if (_animator == null || string.IsNullOrEmpty(name))
                return false;

            cache ??= new System.Collections.Generic.Dictionary<string, int>(System.StringComparer.Ordinal);
            if (!cache.TryGetValue(name, out hash))
            {
                if (!_animator.isInitialized)
                    return false;

                hash = MissingParameter;
                int wanted = Animator.StringToHash(name);
                foreach (AnimatorControllerParameter parameter in _animator.parameters)
                {
                    if (parameter.type == type && parameter.nameHash == wanted)
                    {
                        hash = wanted;
                        break;
                    }
                }
                cache[name] = hash;
            }

            return hash != MissingParameter;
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
    }
}
