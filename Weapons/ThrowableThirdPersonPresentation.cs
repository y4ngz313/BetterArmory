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

        internal Transform HandProp => _throwable != null ? _throwable.transform : null;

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

        /// <summary>Light the mounted prop at the thrower's ignite beat.</summary>
        internal void Ignite()
        {
            if (_kind == ThrowableKind.Molotov && _throwable != null)
                MolotovProjectile.LightRag(_throwable.transform);
            else if (_kind == ThrowableKind.Flare && _throwable != null)
                FlareContentAssets.IgniteInHand(_throwable.transform);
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
            {
                _throwable.SetActive(false);
                Object.Destroy(_throwable);
            }
            _throwable = null;
            if (_lighter != null)
            {
                _lighter.SetActive(false);
                Object.Destroy(_lighter);
            }
            _lighter = null;
        }

        private static string ThrowableIdFor(ThrowableKind kind) =>
            ThrowableBodyThrowRules.UsesLighter(kind) ? AmmoPickupCatalog.MolotovId : AmmoPickupCatalog.GrenadeId;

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
            if (ThrowableBodyThrowRules.UsesLighter(_kind))
            {
                if (_kind == ThrowableKind.Flare)
                    _throwable = SeatFlare(rightHand, BottleSeatPosition + BottleSeatRotation * BottleGrip,
                        BottleSeatRotation, layer);
                else
                {
                    _throwable = Seat(MolotovContentAssets.CreateWorldVisual(rightHand), BottleSeatPosition, BottleSeatRotation, layer);
                    if (_throwable != null)
                        MatchBottleSize(_throwable.transform);
                }
                Transform leftHand = FindHand(body, LeftHandPath, "hand.L");
                GameObject lighterPrefab = MolotovContentAssets.LoadLighterPrefab();
                if (leftHand != null && lighterPrefab != null)
                {
                    GameObject lighter = Object.Instantiate(lighterPrefab, leftHand, false);
                    lighter.name = "Y4NGZ_MolotovTP_Lighter";
                    _lighter = Seat(lighter, LighterSeatPosition, LighterSeatRotation, layer);
                }
            }
            else if (_kind == ThrowableKind.CryoGrenade)
            {
                _throwable = SeatCryo(rightHand, GrenadeSeatPosition, GrenadeSeatRotation, layer);
            }
            else
            {
                _throwable = Seat(GrenadeContentAssets.CreateWorldVisual(rightHand), GrenadeSeatPosition, GrenadeSeatRotation, layer);
            }
        }

        // Both bottle prefabs use the same 23 cm +Y mesh, but the FP manifest and the
        // body seat supply different scales. Match the pickup's height in world space,
        // keeping the grip at the lower body of the bottle instead of moving its base.
        internal static void MatchBottleSize(Transform prop)
        {
            MeshFilter bottle = prop != null ? prop.GetComponentInChildren<MeshFilter>(true) : null;
            if (bottle == null || bottle.sharedMesh == null)
                return;
            Bounds bounds = bottle.sharedMesh.bounds;
            Transform model = bottle.transform;
            float height = model.TransformVector(Vector3.up * bounds.size.y).magnitude;
            if (height < 1e-4f)
                return;
            Vector3 contact = Vector3.up * (bounds.min.y + bounds.size.y * 0.37f);
            Vector3 grip = model.TransformPoint(contact);
            prop.localScale *= AmmoPickupCatalog.Molotov.TargetWorldSize / height;
            prop.position += grip - model.TransformPoint(contact);
        }

        // The baked lighter touches RagFlame at the ignition beat. Aim the tube
        // from the grip at that contact, preserving the wrist and lighter curves.
        private static readonly Vector3 BottleGrip = Vector3.up * (0.23f * 0.37f);
        private static readonly Vector3 RagContact = new Vector3(0.0004f, 0.1928f, -0.0262f);

        private static GameObject SeatFlare(Transform parent, Vector3 grip, Quaternion rotation, int layer)
        {
            GameObject tube = FlareContentAssets.CreateWorldVisual(parent, out bool alongZ);
            Vector3 reach = (RagContact - BottleGrip) * (AmmoPickupCatalog.Molotov.TargetWorldSize / 0.23f);
            Vector3 axis = alongZ ? Vector3.forward : Vector3.up;
            Quaternion seat = rotation * Quaternion.FromToRotation(axis, reach);
            Vector3 position = grip + rotation * reach - seat * axis * FlareContentAssets.TipOffset;
            return Seat(tube, position, seat, layer);
        }

        internal static Transform ReplaceBottleWithFlare(Transform anchor)
        {
            if (anchor == null)
                return null;
            MatchBottleSize(anchor);
            Renderer[] originals = anchor.GetComponentsInChildren<Renderer>(true);
            GameObject tube = SeatFlare(anchor, BottleGrip * anchor.lossyScale.x,
                Quaternion.identity, anchor.gameObject.layer);
            foreach (Renderer original in originals)
                original.forceRenderingOff = true;
            return tube != null ? tube.transform : null;
        }

        internal static Transform ReplaceGrenadeWithCryo(Transform anchor)
        {
            if (anchor == null)
                return null;
            Renderer[] originals = anchor.GetComponentsInChildren<Renderer>(true);
            GameObject replacement = SeatCryo(anchor, Vector3.zero,
                Quaternion.Euler(0f, 0f, 90f), anchor.gameObject.layer);
            if (replacement != null)
                foreach (Renderer original in originals)
                    original.forceRenderingOff = true;
            return replacement != null ? replacement.transform : anchor;
        }

        private static GameObject SeatCryo(Transform parent, Vector3 position, Quaternion rotation, int layer)
        {
            GameObject visual = CryoContentAssets.CreateWorldVisual(parent, out bool alongZ);
            if (alongZ)
                rotation *= Quaternion.Euler(-90f, 0f, 0f);
            return Seat(visual, position, rotation, layer);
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
