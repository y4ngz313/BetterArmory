using GameNetcodeStuff;
using UnityEngine;
using Y4NGZInteractions.InteractionAnimationApi;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The body-level view of one hand throw (#675 W8-T): the throwable's third-person pack
    /// (<c>ba-grenade-tp</c> / <c>ba-molotov-tp</c>, Empty -> Hold -> Throw) on the thrower's
    /// world body, with the throwable in the right hand and, for the molotov, the lighter in the
    /// left. Remote observers run it from the start broadcast to the release; the local thrower runs
    /// it in DebugTools third person. The release fires the Throw trigger and the throwable leaves
    /// the hand on the Throw's release frame. Every caller keeps vanilla PullGrenadePin as its
    /// fallback when <see cref="TryStart"/> returns null (pack missing or body busy) or the session
    /// dies before the release.
    ///
    /// Owners: GrenadeThrowPatches' remote presentation and local body-gesture throw. Start after
    /// the held-item stow (it frees the body lease); stop before the stow is released, so the held
    /// weapon's own presentation finds the body free when it comes back.
    /// </summary>
    internal sealed class ThrowableThirdPersonPresentation
    {
        private const string RightHandPath =
            "spine/spine.001/spine.002/spine.003/shoulder.R/arm.R_upper/arm.R_lower/hand.R";
        private const string LeftHandPath =
            "spine/spine.001/spine.002/spine.003/shoulder.L/arm.L_upper/arm.L_lower/hand.L";

        // Hand-local seats from the builders' [seat] lines (tools/unity-thirdperson,
        // Y4NGZThrowableThirdPerson.ReportSeats): world metres, divided by the hand's lossy scale at
        // mount, so the props keep their world size on any body scale.
        private static readonly Vector3 GrenadeSeatPosition = new Vector3(-0.00677f, 0.08473f, -0.05f);
        private static readonly Quaternion GrenadeSeatRotation = Quaternion.Euler(0f, 180f, 85.43219f);
        private static readonly Vector3 BottleSeatPosition = new Vector3(-0.08652f, 0.07836f, -0.045f);
        private static readonly Quaternion BottleSeatRotation = Quaternion.Euler(0f, 180f, 85.43215f);
        private static readonly Vector3 LighterSeatPosition = new Vector3(0.02542f, 0.06904f, -0.02806f);
        private static readonly Quaternion LighterSeatRotation = Quaternion.Euler(359.8019f, 176.0098f, 272.8078f);

        private readonly ThrowableKind _kind;
        private InteractionAnimationHandle _handle;
        private GameObject _throwable;
        private GameObject _lighter;
        private float _releasedAt = -1f;

        private ThrowableThirdPersonPresentation(ThrowableKind kind, InteractionAnimationHandle handle)
        {
            _kind = kind;
            _handle = handle;
        }

        /// <summary>True while the pack session runs (the library can end it for another body owner).</summary>
        internal bool IsLive => _handle.IsValid && LCInteractionAnimationAPI.IsInteractionActive(_handle);

        internal bool Released => _releasedAt >= 0f;

        /// <summary>
        /// Starts the pack in its Hold and mounts the props; null with the reason when the pack is
        /// not shipped, fails to register or the body is busy (the caller falls back to vanilla).
        /// </summary>
        internal static ThrowableThirdPersonPresentation TryStart(
            PlayerControllerB player,
            ThrowableKind kind,
            out string reason)
        {
            if (!WeaponThirdPersonAnimation.TryStartThrowable(
                    player,
                    ThrowableIdFor(kind),
                    out InteractionAnimationHandle handle,
                    out reason))
            {
                return null;
            }

            var presentation = new ThrowableThirdPersonPresentation(kind, handle);
            presentation.MountProps(player);
            return presentation;
        }

        /// <summary>The molotov's rag catches at the thrower's ignite beat.</summary>
        internal void Ignite()
        {
            if (_kind == ThrowableKind.Molotov && _throwable != null)
                MolotovProjectile.LightRag(_throwable.transform);
        }

        /// <summary>The thrower released: plays the Throw; <see cref="Tick"/> hides the throwable on
        /// the release frame. Once per presentation.</summary>
        internal void Release()
        {
            if (Released)
                return;
            _releasedAt = Time.time;
            WeaponThirdPersonAnimation.FireThrowableRelease(_handle, ThrowableIdFor(_kind));
            if (_throwable != null)
            {
                Plugin.Log?.LogInfo(
                    $"[Grenade] third-person {_kind} Throw fired; prop in hand at {_throwable.transform.position.ToString("F3")}.");
            }
        }

        /// <summary>The local thrower's release: with the Throw already fired ahead
        /// (<see cref="ThrowableBodyThrowRules.FiresThrowAhead"/>) the throwable leaves the hand on
        /// the frame the projectile spawns, and the log measures the gap between them.</summary>
        internal void LetGo(Vector3 projectileSpawn)
        {
            if (!Released || _throwable == null || !_throwable.activeSelf)
                return;
            Vector3 prop = _throwable.transform.position;
            Plugin.Log?.LogInfo(
                $"[Grenade] third-person {_kind} let go at {prop.ToString("F3")} on the release " +
                $"({Time.time - _releasedAt:F3} s after the Throw); projectile spawn {projectileSpawn.ToString("F3")}, " +
                $"gap {Vector3.Distance(prop, projectileSpawn):F3} m.");
            _throwable.SetActive(false);
        }

        /// <summary>Per frame while the presentation runs: the throwable leaves the hand on the
        /// Throw's release frame. False once the session died (the library gave the body to another
        /// owner): the props are then off the hands and the caller drops this presentation.</summary>
        internal bool Tick()
        {
            if (!IsLive)
            {
                Stop(natural: false);
                return false;
            }
            if (_throwable != null &&
                _throwable.activeSelf &&
                !ThrowableBodyThrowRules.ShowsThrowable(Released, Time.time - _releasedAt))
            {
                // The hand-off to the projectile: compare with the "released at" spawn point.
                Plugin.Log?.LogInfo(
                    $"[Grenade] third-person {_kind} left the hand at {_throwable.transform.position.ToString("F3")} " +
                    $"({Time.time - _releasedAt:F3} s after the Throw).");
                _throwable.SetActive(false);
            }
            return true;
        }

        /// <summary>Ends the pack session and takes the props off the hands. Idempotent.</summary>
        internal void Stop(bool natural)
        {
            WeaponThirdPersonAnimation.StopThrowable(_handle, ThrowableIdFor(_kind), natural);
            _handle = InteractionAnimationHandle.Empty;
            if (_throwable != null)
                Object.Destroy(_throwable);
            _throwable = null;
            if (_lighter != null)
                Object.Destroy(_lighter);
            _lighter = null;
        }

        private static string ThrowableIdFor(ThrowableKind kind) =>
            kind == ThrowableKind.Molotov ? AmmoPickupCatalog.MolotovId : AmmoPickupCatalog.GrenadeId;

        /// <summary>The body's throwing hand (hand.R), the bone the thrown prop is mounted on; the
        /// local release reads it while the first-person arms are hidden. Null without a body.</summary>
        internal static Transform FindBodyThrowingHand(PlayerControllerB player) =>
            FindHand(player?.playerBodyAnimator != null ? player.playerBodyAnimator.transform : null, RightHandPath, "hand.R");

        private void MountProps(PlayerControllerB player)
        {
            Transform body = player.playerBodyAnimator != null ? player.playerBodyAnimator.transform : null;
            Transform rightHand = FindBodyThrowingHand(player);
            if (rightHand == null)
            {
                Plugin.Log?.LogWarning("[Grenade] third-person pack: the body's hand.R was not found; no hand props.");
                return;
            }

            int layer = player.thisPlayerModel != null ? player.thisPlayerModel.gameObject.layer : rightHand.gameObject.layer;
            if (_kind == ThrowableKind.Molotov)
            {
                _throwable = Seat(MolotovContentAssets.CreateWorldVisual(rightHand), BottleSeatPosition, BottleSeatRotation, layer);
                Transform leftHand = FindHand(body, LeftHandPath, "hand.L");
                GameObject lighterPrefab = MolotovContentAssets.LoadLighterPrefab();
                if (leftHand != null && lighterPrefab != null)
                {
                    GameObject lighter = Object.Instantiate(lighterPrefab, leftHand, false);
                    lighter.name = "Y4NGZ_MolotovTP_Lighter";
                    _lighter = Seat(lighter, LighterSeatPosition, LighterSeatRotation, layer);
                }
            }
            else
            {
                _throwable = Seat(GrenadeContentAssets.CreateWorldVisual(rightHand), GrenadeSeatPosition, GrenadeSeatRotation, layer);
            }
        }

        /// <summary>Seats an instantiated prop (already parented to its hand) at its world-size
        /// hand-local pose.</summary>
        private static GameObject Seat(GameObject prop, Vector3 position, Quaternion rotation, int layer)
        {
            if (prop == null)
                return null;
            Transform t = prop.transform;
            Vector3 prefabScale = t.localScale;
            float handScale = Mathf.Max(t.parent.lossyScale.x, 1e-4f);
            t.localPosition = position / handScale;
            t.localRotation = rotation;
            t.localScale = prefabScale / handScale;
            foreach (Transform child in prop.GetComponentsInChildren<Transform>(true))
                child.gameObject.layer = layer;
            return prop;
        }

        private static Transform FindHand(Transform body, string path, string name)
        {
            if (body == null)
                return null;
            Transform hand = body.Find(path);
            return hand != null ? hand : FindDeep(body, name);
        }

        private static Transform FindDeep(Transform root, string name)
        {
            if (root.name == name)
                return root;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindDeep(root.GetChild(i), name);
                if (found != null)
                    return found;
            }
            return null;
        }
    }
}
