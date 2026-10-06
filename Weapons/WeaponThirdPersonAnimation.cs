using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;
using Y4NGZInteractions.InteractionAnimationApi;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Third-person animation bridge for weapon body poses.
    ///
    /// Equip state comes from the replicated held object. Shotgun fire/reload methods provide
    /// Heavy Shotgun and Revolver actions, FlamethrowerStreamDriver's replicated state provides
    /// continuous firing/reload edges, and the native Kar98K/X18 weapons forward their
    /// already-replicated shot and reload edges directly. No additional weapon networking is
    /// added. Remote observers use this bridge normally; the local native weapons also use it
    /// while a camera mod presents the world body from third person. Another Interaction
    /// Animation API body owner takes priority until it restores the player's vanilla controller.
    /// </summary>
    [HarmonyPatch]
    internal static class WeaponThirdPersonAnimation
    {
        private const float StartRetrySeconds = 0.5f;

        // Y4NGZDebugTools' third-person orbit is deliberately confined to
        // LateUpdate-through-rendering: its Update prefix (Priority.First) puts the camera back
        // on vanilla's first-person pose so the head rig, arms rig, interact ray and look-sync
        // RPCs all keep reading first person. Camera geometry sampled during Update therefore
        // reads first person every single frame while the orbit is on, which is why the geometry
        // probe alone could never see it. Read the toggle itself when the debug plugin is loaded.
        private const string DebugToolsAssemblyName = "Y4NGZDebugTools";
        private const string DebugToolsGuiTypeName = "Y4NGZDebugTools.DebugGUI";
        private const string DebugToolsThirdPersonFieldName = "ThirdPersonCam";

        private sealed class TpWeaponProfile
        {
            public string ConfigId;
            public string PackId;
            public string InteractionId;
            public string ManifestFileName;
            public string PackDisplayName;
            public string ActiveBool;
            public string FireTrigger = string.Empty;
            public string ReloadTrigger;
            public string ReloadEmptyTrigger = string.Empty;
            public string ReloadRoundsTriggerPrefix = string.Empty;
            public string ContinuousFiringBool = string.Empty;

            /// <summary>The rest-pose bool (#474). Every profile names one; a pack whose controller
            /// does not carry it yet (#476) rejects the set, which leaves the weapon raised.</summary>
            public string LoweredBool = string.Empty;

            public bool PackRegistered;
            public bool ManifestMissingPermanent;
            public bool MissingManifestLogged;
            public bool RegistrationFailureLogged;
            public bool PreloadFailureLogged;
            public bool RestPoseMissingLogged;
            public bool RestPoseAcceptedLogged;
        }

        private sealed class RemoteSession
        {
            public PlayerControllerB Player;
            public Component Weapon;
            public TpWeaponProfile Profile;
            public InteractionAnimationHandle Handle;
            public WeaponThirdPersonVisualCarrier VisualCarrier;
            public bool ContinuousFiring;
            public bool Reloading;

            /// <summary>Idle clock on <c>Time.time</c>, stamped at session start and on every shot,
            /// reload start and reload end. Every client stamps it from the edges it already
            /// receives.</summary>
            public ThirdPersonRestPose RestPose;
        }

        private sealed class ReplicatedContinuousState
        {
            public Component Weapon;
            public bool Firing;
            public bool Reloading;
        }

        private static readonly TpWeaponProfile HeavyShotgunProfile = new TpWeaponProfile
        {
            ConfigId = WeaponCatalog.HeavyShotgunId,
            PackId = "y4ngz.upgrades.heavyshotgun.thirdperson",
            InteractionId = "y4ngz.heavy_shotgun.thirdperson",
            ManifestFileName = "y4ngz-interactions-heavyshotgun-thirdperson.manifest.json",
            PackDisplayName = "Y4NGZ Heavy Shotgun Remote Third Person",
            ActiveBool = "Y4NGZ_HeavyShotgunTP_Active",
            LoweredBool = "Y4NGZ_HeavyShotgunTP_Lowered",
            FireTrigger = "Y4NGZ_HeavyShotgunTP_Fire",
            ReloadTrigger = "Y4NGZ_HeavyShotgunTP_Reload",
            // Reload1..4 (#79, 2026-09-05): the third-person bundle transfers the first-person
            // composites, so remote observers see N shell cycles and one rack, in step with the
            // owner's staged reload. Selected from the same roundsDrawn the owner published.
            ReloadRoundsTriggerPrefix = "Y4NGZ_HeavyShotgunTP_Reload",
        };

        /// <summary>
        /// Revolver. IDENTITY UNCHANGED across the 2026-08-07 pack rebuild (#68) — same pack id,
        /// interaction id, animator parameters and layer — because the corrected builder emits
        /// exactly these names. Only the BYTES behind them changed: the pilot's Hold, Fire and
        /// Reload were Lethal Company's `HoldOneHandedItem`, `ShotgunShoot` and
        /// `ShotgunReloadOneShell`, and every spatial value now comes from this weapon's own
        /// accepted first-person IK-target clips instead (pipeline §4.6.1).
        /// </summary>
        private static readonly TpWeaponProfile RevolverProfile = new TpWeaponProfile
        {
            ConfigId = WeaponCatalog.RevolverId,
            PackId = "y4ngz.upgrades.revolver.thirdperson",
            InteractionId = "y4ngz.revolver.thirdperson",
            ManifestFileName = "y4ngz-interactions-revolver-thirdperson.manifest.json",
            PackDisplayName = "Y4NGZ Revolver Remote Third Person",
            ActiveBool = "Y4NGZ_RevolverTP_Active",
            LoweredBool = "Y4NGZ_RevolverTP_Lowered",
            FireTrigger = "Y4NGZ_RevolverTP_Fire",
            ReloadTrigger = "Y4NGZ_RevolverTP_Reload",
        };

        /// <summary>
        /// Flamethrower. IDENTITY UNCHANGED across the 2026-08-07 pack rebuild (#69) — same pack id,
        /// interaction id, animator parameters and layer — because the corrected builder emits
        /// exactly these names. Only the BYTES behind them changed: the pilot's Hold, Fire and
        /// Reload were Lethal Company's `HoldItemBothHandsForward`, `ShotgunShoot` and
        /// `ShotgunReloadOneShell`, and every spatial value now comes from this weapon's own
        /// accepted first-person IK-target clips instead (pipeline §4.6.1).
        ///
        /// CARRIES NO <see cref="TpWeaponProfile.FireTrigger"/>, AND THAT IS THE WEAPON'S DEFINING
        /// PROPERTY RATHER THAN AN OMISSION. This is the only continuous-fire weapon in the set. The
        /// stream is a replicated STATE, not an edge: <see cref="FlamethrowerReplicatedState_Postfix"/>
        /// reads <c>FlamethrowerStreamDriver.ApplyReplicatedState(firing, reloading, fuel)</c> on
        /// every observing client, folds it to <c>firing &amp;&amp; fuel &gt; 0 &amp;&amp; !reloading</c>, and drives
        /// <see cref="TpWeaponProfile.ContinuousFiringBool"/>. The third-person controller mirrors
        /// the first person's own structure — Fire is a LOOPING state entered from Hold on
        /// `Firing If` and left on `Firing IfNot` — so running dry and starting a reload both stop
        /// the stream through the same edge, with no extra networking and no latched trigger to
        /// ghost-fire.
        /// </summary>
        private static readonly TpWeaponProfile FlamethrowerProfile = new TpWeaponProfile
        {
            ConfigId = WeaponCatalog.FlameThrowerId,
            PackId = "y4ngz.upgrades.flamethrower.thirdperson",
            InteractionId = "y4ngz.flamethrower.thirdperson",
            ManifestFileName = "y4ngz-interactions-flamethrower-thirdperson.manifest.json",
            PackDisplayName = "Y4NGZ Flamethrower Remote Third Person",
            ActiveBool = "Y4NGZ_FlamethrowerTP_Active",
            LoweredBool = "Y4NGZ_FlamethrowerTP_Lowered",
            ReloadTrigger = "Y4NGZ_FlamethrowerTP_Reload",
            ContinuousFiringBool = "Y4NGZ_FlamethrowerTP_Firing",
        };

        private static readonly TpWeaponProfile Kar98KProfile = new TpWeaponProfile
        {
            ConfigId = WeaponCatalog.Kar98KId,
            PackId = "y4ngz.upgrades.kar98k.thirdperson",
            InteractionId = "y4ngz.kar98k.thirdperson",
            ManifestFileName = "y4ngz-upgrades-kar98k-thirdperson.manifest.json",
            PackDisplayName = "Y4NGZ Kar98K Remote Third Person",
            ActiveBool = "Y4NGZ_Kar98KTP_Active",
            LoweredBool = "Y4NGZ_Kar98KTP_Lowered",
            FireTrigger = "Y4NGZ_Kar98KTP_Fire",
            ReloadEmptyTrigger = "Y4NGZ_Kar98KTP_ReloadEmpty",
            ReloadRoundsTriggerPrefix = "Y4NGZ_Kar98KTP_Reload",
        };

        private static readonly TpWeaponProfile X18Profile = new TpWeaponProfile
        {
            ConfigId = WeaponCatalog.X18Id,
            PackId = "y4ngz.upgrades.x18.thirdperson",
            InteractionId = "y4ngz.x18.thirdperson",
            ManifestFileName = "y4ngz-upgrades-x18-thirdperson.manifest.json",
            PackDisplayName = "Y4NGZ X18 Remote Third Person",
            ActiveBool = "Y4NGZ_X18TP_Active",
            LoweredBool = "Y4NGZ_X18TP_Lowered",
            FireTrigger = "Y4NGZ_X18TP_Fire",
            ReloadTrigger = "Y4NGZ_X18TP_Reload",
            ReloadEmptyTrigger = "Y4NGZ_X18TP_ReloadEmpty",
        };

        /// <summary>
        /// MX16A4 (#177). Carries no <see cref="TpWeaponProfile.FireTrigger"/> on purpose: the
        /// rifle's authored first-person suite has no character-space fire clip — the shipped
        /// livebody manifest maps its FP Fire slot to the HOLD clip because the recoil is authored
        /// in the PROP — so a third-person Fire state could only be a copy of Hold that interrupts a
        /// reload. The world prop keeps its own fire animation, and <see cref="BeginAction"/> sets no
        /// trigger for a profile without one; the shot still raises the rifle from its rest pose.
        /// </summary>
        private static readonly TpWeaponProfile MX16A4Profile = new TpWeaponProfile
        {
            ConfigId = WeaponCatalog.MX16A4Id,
            PackId = "y4ngz.upgrades.mx16a4.thirdperson",
            InteractionId = "y4ngz.mx16a4.thirdperson",
            ManifestFileName = "y4ngz-upgrades-mx16a4-thirdperson.manifest.json",
            PackDisplayName = "Y4NGZ MX16A4 Remote Third Person",
            ActiveBool = "Y4NGZ_MX16A4TP_Active",
            LoweredBool = "Y4NGZ_MX16A4TP_Lowered",
            ReloadTrigger = "Y4NGZ_MX16A4TP_Reload",
            ReloadEmptyTrigger = "Y4NGZ_MX16A4TP_ReloadEmpty",
        };

        private static readonly TpWeaponProfile[] Profiles =
        {
            HeavyShotgunProfile,
            RevolverProfile,
            FlamethrowerProfile,
            Kar98KProfile,
            X18Profile,
            MX16A4Profile,
        };

        // PlayerControllerB is the identity, not playerClientId. Unassigned player slots can
        // temporarily share a default client id and must never stop another slot's session.
        private static readonly Dictionary<PlayerControllerB, RemoteSession> Sessions =
            new Dictionary<PlayerControllerB, RemoteSession>();
        private static readonly Dictionary<PlayerControllerB, float> NextStartAttempt =
            new Dictionary<PlayerControllerB, float>();
        private static readonly Dictionary<PlayerControllerB, ReplicatedContinuousState>
            ContinuousStates =
                new Dictionary<PlayerControllerB, ReplicatedContinuousState>();
        private static bool LocalThirdPersonModeKnown;
        private static bool LocalThirdPersonModeActive;
        private static bool DebugToolsProbed;
        private static FieldInfo DebugToolsThirdPersonField;

        [HarmonyPatch(typeof(StartOfRound), nameof(StartOfRound.Awake))]
        [HarmonyPostfix]
        private static void StartOfRoundAwake_Postfix()
        {
            try
            {
                PreloadPacks();
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogWarning(
                    "[Y4NGZWeapons.TP] weapon pack preload failed safely: " +
                    exception.Message);
            }
        }

        [HarmonyPatch(typeof(PlayerControllerB), "Update")]
        [HarmonyPostfix]
        private static void PlayerUpdate_Postfix(PlayerControllerB __instance)
        {
            try
            {
                if (IsRemotePlayer(__instance) || IsLocalPlayer(__instance))
                    TickThirdPersonPlayer(__instance);
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogWarning(
                    "[Y4NGZWeapons.TP] third-person player update failed safely: " +
                    exception.Message);
            }
        }

        [HarmonyPatch(typeof(ShotgunItem), nameof(ShotgunItem.ShootGun))]
        [HarmonyPostfix]
        private static void ShootGun_Postfix(ShotgunItem __instance)
        {
            try
            {
                Y4NGZWeaponItem weapon =
                    __instance != null ? __instance.GetComponent<Y4NGZWeaponItem>() : null;
                PlayerControllerB player = __instance != null ? __instance.playerHeldBy : null;
                TpWeaponProfile profile = ProfileFor(weapon);
                if (profile == null || !ShouldPresentPlayer(player, profile))
                    return;

                if (TryGetActiveSession(player, weapon, out RemoteSession session))
                    BeginAction(session, profile.FireTrigger);
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogWarning(
                    "[Y4NGZWeapons.TP] remote fire gesture failed safely: " +
                    exception.Message);
            }
        }

        [HarmonyPatch(typeof(ShotgunItem), nameof(ShotgunItem.ReloadGunEffectsClientRpc))]
        [HarmonyPostfix]
        private static void ReloadGunEffectsClientRpc_Postfix(
            ShotgunItem __instance,
            bool start)
        {
            try
            {
                if (!start)
                    return;

                Y4NGZWeaponItem weapon =
                    __instance != null ? __instance.GetComponent<Y4NGZWeaponItem>() : null;
                PlayerControllerB player = __instance != null ? __instance.playerHeldBy : null;
                TpWeaponProfile profile = ProfileFor(weapon);
                if (profile == null ||
                    profile == FlamethrowerProfile ||
                    !ShouldPresentPlayer(player, profile))
                {
                    return;
                }

                if (TryGetActiveSession(player, weapon, out RemoteSession session))
                    BeginAction(session, profile.ReloadTrigger);
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogWarning(
                    "[Y4NGZWeapons.TP] remote reload gesture failed safely: " +
                    exception.Message);
            }
        }

        /// <summary>
        /// Native-weapon action edge. <see cref="Y4NGZWeaponBase.ApplyShot"/> runs on every client,
        /// so remote observers receive this without another message or a ShotgunItem patch.
        /// </summary>
        internal static void OnNativeWeaponFired(
            Y4NGZWeaponBase weapon,
            PlayerControllerB player)
        {
            try
            {
                TpWeaponProfile profile = ProfileFor(weapon);
                if (!IsNativeThirdPersonProfile(profile) ||
                    !ShouldPresentPlayer(player, profile))
                    return;

                // A profile with no fire trigger (MX16A4) still gets here: its shot is activity and
                // must raise the rifle out of the rest pose. BeginAction skips the unnamed trigger.
                if (TryGetActiveSession(player, weapon, out RemoteSession session))
                    BeginAction(session, profile.FireTrigger);
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogWarning(
                    "[Y4NGZWeapons.TP] native fire gesture failed safely: " +
                    exception.Message);
            }
        }

        /// <summary>
        /// Native reload edge. The existing reload message already carries the post-reload
        /// magazine count, so both owner and observers can select the same authored action
        /// without expanding the wire format. Kar98K selects empty or one-through-four-round
        /// sequences; X18 selects its tactical or empty reload sequence. <paramref name="playbackSpeed"/>
        /// is the reload's Sleight of Hand speed-up (#443), carried on the same message; it takes
        /// effect only when the Interactions build can set a session's playback speed.
        /// </summary>
        /// <returns>The playback speed the body is actually running this reload at: the requested
        /// speed when a session accepted it, otherwise 1. The world prop follows this, because the
        /// body's hands work its moving parts.</returns>
        internal static float OnNativeReloadStarted(
            Y4NGZWeaponBase weapon,
            PlayerControllerB player,
            bool wasEmpty,
            int roundsDrawn,
            float playbackSpeed = 1f)
        {
            try
            {
                TpWeaponProfile profile = ProfileFor(weapon);
                if (!IsNativeThirdPersonProfile(profile) ||
                    !ShouldPresentPlayer(player, profile))
                    return 1f;

                string trigger;
                if (wasEmpty && !string.IsNullOrWhiteSpace(profile.ReloadEmptyTrigger))
                {
                    trigger = profile.ReloadEmptyTrigger;
                }
                else if (!string.IsNullOrWhiteSpace(profile.ReloadRoundsTriggerPrefix))
                {
                    trigger = profile.ReloadRoundsTriggerPrefix +
                        Mathf.Clamp(roundsDrawn, 1, 4);
                }
                else
                {
                    trigger = profile.ReloadTrigger;
                }

                // One line per presented reload, because the 2026-09-28 revolver verdict ("the
                // third-person reload did not play") could not tell from the log whether the
                // trigger was never sent, sent to no session, or accepted and the clip was the
                // problem. Reloads are rare enough that this never becomes noise.
                if (!TryGetActiveSession(player, weapon, out RemoteSession session))
                {
                    Plugin.Log?.LogMessage(
                        $"[Y4NGZWeapons.TP] {profile.ConfigId} reload trigger '{trigger}' not sent " +
                        $"for player {player.playerClientId}: no active third-person session.");
                    return 1f;
                }

                session.Reloading = true;
                bool accepted = BeginAction(session, trigger);
                Plugin.Log?.LogMessage(
                    $"[Y4NGZWeapons.TP] {profile.ConfigId} reload trigger '{trigger}' " +
                    $"{(accepted ? "accepted" : "rejected")} by the third-person controller for " +
                    $"player {player.playerClientId} ({(IsLocalPlayer(player) ? "local" : "remote")}).");
                if (playbackSpeed != 1f && InteractionPlaybackSpeed.TrySet(session.Handle, playbackSpeed))
                    return playbackSpeed;
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogWarning(
                    "[Y4NGZWeapons.TP] native reload gesture failed safely: " +
                    exception.Message);
            }

            return 1f;
        }

        /// <summary>Return a native weapon's body animation to its authored pace when its reload
        /// ends or is cancelled (#443), and start the rest-pose idle clock from here rather than
        /// from the reload's start (#474). Found by weapon, not by holder, so a drop or disconnect
        /// that has already cleared the holder still restores the session; reads the session table
        /// directly, so ending a reload never starts or refreshes a session.</summary>
        internal static void OnNativeReloadEnded(Y4NGZWeaponBase weapon)
        {
            if (weapon == null)
                return;

            try
            {
                foreach (RemoteSession session in Sessions.Values)
                {
                    if (session == null || session.Weapon != weapon)
                        continue;

                    session.Reloading = false;
                    MarkActivity(session);
                    if (InteractionPlaybackSpeed.Available)
                        InteractionPlaybackSpeed.TrySet(session.Handle, 1f);
                }
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogWarning(
                    "[Y4NGZWeapons.TP] native reload speed restore failed safely: " +
                    exception.Message);
            }
        }

        [HarmonyPatch(typeof(FlamethrowerStreamDriver), "ApplyReplicatedState")]
        [HarmonyPostfix]
        private static void FlamethrowerReplicatedState_Postfix(
            FlamethrowerStreamDriver __instance,
            bool firing,
            bool reloading,
            int fuel)
        {
            try
            {
                ShotgunItem shotgun =
                    __instance != null ? __instance.GetComponent<ShotgunItem>() : null;
                Y4NGZWeaponItem weapon =
                    __instance != null ? __instance.GetComponent<Y4NGZWeaponItem>() : null;
                PlayerControllerB player = shotgun != null ? shotgun.playerHeldBy : null;
                if (ProfileFor(weapon) != FlamethrowerProfile ||
                    !ShouldPresentPlayer(player, FlamethrowerProfile))
                    return;

                bool effectiveFiring = firing && fuel > 0 && !reloading;
                ContinuousStates[player] = new ReplicatedContinuousState
                {
                    Weapon = weapon,
                    Firing = effectiveFiring,
                    Reloading = reloading,
                };

                if (TryGetActiveSession(player, weapon, out RemoteSession session))
                    ApplyContinuousState(session, effectiveFiring, reloading);
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogWarning(
                    "[Y4NGZWeapons.TP] Flamethrower replicated gesture failed safely: " +
                    exception.Message);
            }
        }

        [HarmonyPatch(typeof(StartOfRound), "EndOfGame")]
        [HarmonyPostfix]
        private static void EndOfGame_Postfix()
        {
            StopAll(InteractionAnimationStopReason.Requested);
        }

        [HarmonyPatch(typeof(GameNetworkManager), "Disconnect")]
        [HarmonyPostfix]
        private static void Disconnect_Postfix()
        {
            StopAll(InteractionAnimationStopReason.Interrupted);
        }

        internal static void PreloadPacks()
        {
            // Name the profile set this BUILD knows about, before trying to register any of it.
            //
            // This exists because a third-person verdict was taken on 2026-08-06 against a build
            // whose Profiles array ended at the X18: the MX16A4 pack was simply absent, and absence
            // logged NOTHING — no registration line, and no "manifest not found" warning either,
            // because a profile that is not in the array is never asked about. The log was
            // indistinguishable from a build that had the weapon and failed to load it, which cost a
            // verdict round to tell apart. One line at Message level (the profile's disk log stops
            // at Message, so LogInfo would not survive) makes the question answerable from the log
            // Lawson already sends.
            Plugin.Log?.LogMessage(
                "[Y4NGZWeapons.TP] build knows " + Profiles.Length + " third-person profiles: " +
                string.Join(", ", Array.ConvertAll(Profiles, p => p.ConfigId)) + ".");

            foreach (TpWeaponProfile profile in Profiles)
            {
                if (!EnsurePackRegistered(profile))
                    continue;

                if (LCInteractionAnimationAPI.TryPreloadInteractionAssets(
                        profile.PackId,
                        profile.InteractionId,
                        out string reason))
                {
                    profile.PreloadFailureLogged = false;
                    continue;
                }

                if (!profile.PreloadFailureLogged)
                {
                    profile.PreloadFailureLogged = true;
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZWeapons.TP] {profile.ConfigId} preload rejected: {reason}");
                }
            }
        }

        private static void TickThirdPersonPlayer(PlayerControllerB player)
        {
            ResolveHeldProfile(
                player,
                out Component heldWeapon,
                out TpWeaponProfile heldProfile);
            ReportLocalThirdPersonMode(player, heldProfile);
            bool eligible =
                player.isPlayerControlled &&
                !player.isPlayerDead &&
                heldWeapon != null &&
                heldProfile != null &&
                ShouldPresentPlayer(player, heldProfile);
            if (eligible && heldProfile != FlamethrowerProfile)
                ContinuousStates.Remove(player);

            if (Sessions.TryGetValue(player, out RemoteSession session))
            {
                bool stillActive =
                    session.Handle.IsValid &&
                    LCInteractionAnimationAPI.IsInteractionActive(session.Handle);
                bool stillMatches =
                    eligible &&
                    session.Player == player &&
                    session.Weapon == heldWeapon &&
                    session.Profile == heldProfile;

                if (stillActive && stillMatches)
                {
                    UpdateRestPose(session);
                    return;
                }

                if (stillActive)
                {
                    if (!string.IsNullOrWhiteSpace(session.Profile.ContinuousFiringBool))
                    {
                        LCInteractionAnimationAPI.TrySetInteractionBool(
                            session.Handle,
                            session.Profile.ContinuousFiringBool,
                            false);
                    }
                    LCInteractionAnimationAPI.TrySetInteractionBool(
                        session.Handle,
                        session.Profile.ActiveBool,
                        false);
                    LCInteractionAnimationAPI.TryStopInteraction(
                        session.Handle,
                        InteractionAnimationStopReason.Interrupted);
                }

                session.VisualCarrier?.Release();
                Sessions.Remove(player);
            }

            if (!eligible)
            {
                NextStartAttempt.Remove(player);
                ContinuousStates.Remove(player);
                return;
            }

            if (LCInteractionAnimationAPI.TryGetActiveInteraction(
                    player,
                    InteractionAnimationPresentationKind.BodyWorld,
                    out _))
                return;

            if (NextStartAttempt.TryGetValue(player, out float retryAt) &&
                UnityEngine.Time.unscaledTime < retryAt)
            {
                return;
            }
            NextStartAttempt[player] = UnityEngine.Time.unscaledTime + StartRetrySeconds;

            if (!EnsurePackRegistered(heldProfile))
                return;

            var request = new InteractionAnimationRequest
            {
                Player = player,
                PackId = heldProfile.PackId,
                InteractionId = heldProfile.InteractionId,
            };
            if (!LCInteractionAnimationAPI.TryStartInteraction(
                    request,
                    out InteractionAnimationHandle handle,
                    out string reason))
            {
                Plugin.Log?.LogDebug(
                    $"[Y4NGZWeapons.TP] {heldProfile.ConfigId} presentation deferred for " +
                    $"player {player.playerClientId}: {reason}");
                return;
            }

            LCInteractionAnimationAPI.TrySetInteractionBool(
                handle,
                heldProfile.ActiveBool,
                true);
            // An equip is activity: a fresh session starts raised (the controller's Lowered default
            // is false) and idles from here.
            session = new RemoteSession
            {
                Player = player,
                Weapon = heldWeapon,
                Profile = heldProfile,
                Handle = handle,
                RestPose = new ThirdPersonRestPose(UnityEngine.Time.time),
            };
            // Weapons whose third-person Hold was derived THROUGH the carrier's own solve
            // (pipeline §4.6.1) must be placed by that carrier: the aim, scale and contact gates
            // those poses were accepted against are all measured on this arithmetic, so without it
            // the weapon rides the ordinary held-item hierarchy and none of the measurements
            // describe what is on screen.
            //
            // The X18 joined on 2026-08-06 (#135) and its absence had been the measured cause of
            // that weapon's live third-person failure: the pistol was never placed by a grip solve
            // at all while the body played third-person arms. It was excluded because its builder
            // derived the Hold from Lethal Company's vanilla HoldItemBothHandsForward rather than
            // through this solve; that builder has been rebuilt to the corrected template, and
            // WeaponLandmarks.X18 now declares the pistol grip separation and fixed visual scale
            // that let the long-gun carrier accept a 4.6 cm stacked grip without weakening the
            // rifle guard.
            //
            // The Heavy Shotgun joined on 2026-08-07 (#67) on the same terms. Its pack until then
            // was the 2026-07 pilot, whose Hold was Lethal Company's own `ShotgunHold` and whose
            // landmarks carried `HasSupportGrip = false` — so `Attach` declined every session and
            // the world shotgun rode the ordinary held-item hierarchy while the body played
            // third-person arms. Both halves are fixed together: the pack is rebuilt from this
            // weapon's own accepted first-person clips through this solve, and
            // WeaponLandmarks.HeavyShotgun now declares a palm-seat dominant grip, a support seat
            // on the pump, hand.R as the carrier, and the authored world scale.
            //
            // The Revolver joined on 2026-08-07 (#68) on the same terms, and its exclusion had the
            // same effect by a different mechanism: WeaponLandmarkCatalog had never carried a
            // Revolver row at all, so Y4NGZWeaponBase.Landmarks was null and the carrier had
            // nothing to solve with even if it had been asked. Both halves are fixed together — the
            // pack is rebuilt from this weapon's own accepted first-person clips through this
            // solve, and WeaponLandmarks.Revolver now exists, declaring palm-seat grips, hand.R as
            // the carrier, the 3.5 cm stacked-grip separation and the authored world scale.
            // The carrier is attached to the HELD ITEM rather than to the weapon component, and the
            // landmarks come from the profile's own config id. For the four native weapons this is
            // the identical object and the identical row — `Y4NGZWeaponBase.Landmarks` IS
            // `WeaponLandmarkCatalog.ById(ConfigId)`, and `currentlyHeldObjectServer` is the object
            // `ResolveHeldProfile` just did `GetComponent` on. It is written this way because the
            // clone generation's held component (`Y4NGZWeaponItem`) is a plain MonoBehaviour that
            // is NOT a GrabbableObject and carries no Landmarks property, so a weapon-component
            // route cannot express the Revolver at all.
            //
            // The Flamethrower joined on 2026-08-07 (#69) on the Revolver's exact terms and by the
            // same two mechanisms: no `WeaponLandmarkCatalog` row had ever existed, and underneath
            // that, `Attach`'s old `Y4NGZWeaponBase` parameter could not accept this
            // clone-generation weapon's held component either. Both are fixed —
            // `WeaponLandmarks.Flamethrower` now declares palm-seat grips (the support seat
            // re-seated along the seat line so the accepted world size is reachable), hand.R as the
            // carrier, the 0.12 m long-gun separation UNCHANGED, and the authored world scale.
            if (heldProfile == Kar98KProfile ||
                heldProfile == MX16A4Profile ||
                heldProfile == X18Profile ||
                heldProfile == HeavyShotgunProfile ||
                heldProfile == RevolverProfile ||
                heldProfile == FlamethrowerProfile)
            {
                session.VisualCarrier = WeaponThirdPersonVisualCarrier.Attach(
                    player.currentlyHeldObjectServer,
                    player,
                    WeaponLandmarkCatalog.ById(heldProfile.ConfigId));
            }
            Sessions[player] = session;
            NextStartAttempt.Remove(player);

            if (heldProfile == FlamethrowerProfile &&
                ContinuousStates.TryGetValue(
                    player,
                    out ReplicatedContinuousState replicated) &&
                replicated.Weapon == heldWeapon)
            {
                ApplyContinuousState(session, replicated.Firing, replicated.Reloading);
            }
        }

        /// <summary>
        /// Ends this player's third-person session at once for a held-item stow, and releases the
        /// visual carrier with it. Waiting for the next <see cref="TickThirdPersonPlayer"/> to
        /// notice the held object is gone is a frame too late: the ability that stows starts its
        /// own body interaction in the same frame, and a session still holding the body lease
        /// makes that request fail as busy.
        /// </summary>
        internal static void StopForHeldItemStow(PlayerControllerB player)
        {
            if (player == null || !Sessions.TryGetValue(player, out RemoteSession session))
                return;

            if (session.Handle.IsValid)
            {
                LCInteractionAnimationAPI.TryStopInteraction(
                    session.Handle,
                    InteractionAnimationStopReason.Interrupted);
            }

            session.VisualCarrier?.Release();
            Sessions.Remove(player);
            NextStartAttempt.Remove(player);
            ContinuousStates.Remove(player);
        }

        private static void ApplyContinuousState(
            RemoteSession session,
            bool firing,
            bool reloading)
        {
            if (session == null ||
                session.Profile != FlamethrowerProfile ||
                !session.Handle.IsValid ||
                !LCInteractionAnimationAPI.IsInteractionActive(session.Handle))
            {
                return;
            }

            // Stamped on a live stream or reload and on either edge, NOT on every message: the host
            // re-broadcasts this state once a second while idle, and stamping those would keep the
            // weapon up forever.
            if (firing || reloading ||
                session.ContinuousFiring != firing || session.Reloading != reloading)
            {
                MarkActivity(session);
            }

            if (session.ContinuousFiring != firing)
            {
                LCInteractionAnimationAPI.TrySetInteractionBool(
                    session.Handle,
                    session.Profile.ContinuousFiringBool,
                    firing);
                session.ContinuousFiring = firing;
            }

            if (reloading && !session.Reloading)
            {
                LCInteractionAnimationAPI.TryFireInteractionTrigger(
                    session.Handle,
                    session.Profile.ReloadTrigger);
            }
            session.Reloading = reloading;
        }

        /// <summary>
        /// Every discrete body action goes through here. The action is activity, so the weapon is
        /// raised out of the rest pose BEFORE the trigger is set; otherwise the action's completion
        /// back to Hold would drop straight into Rest again.
        /// </summary>
        /// <returns>True when the controller accepted the trigger.</returns>
        private static bool BeginAction(RemoteSession session, string trigger)
        {
            MarkActivity(session);

            // A profile may legitimately carry no trigger for this action — the MX16A4 authors its
            // recoil in the world prop, not in the arms — and firing an unnamed trigger would be a
            // silent no-op at best. The shot above still counted as activity.
            if (string.IsNullOrWhiteSpace(trigger))
                return false;
            return LCInteractionAnimationAPI.TryFireInteractionTrigger(session.Handle, trigger);
        }

        /// <summary>Restart the idle clock and raise the weapon if it was lowered.</summary>
        private static void MarkActivity(RemoteSession session)
        {
            if (!session.RestPose.MarkActivity(UnityEngine.Time.time))
                return;

            LCInteractionAnimationAPI.TrySetInteractionBool(
                session.Handle,
                session.Profile.LoweredBool,
                false);
        }

        /// <summary>
        /// Lower the weapon once the holder has been idle for the configured delay (#474). Third
        /// person only: this runs for sessions this bridge owns, and the first-person arms are a
        /// separate pack. No message is sent — every client derives it from the shot and reload
        /// edges it already receives, so observers agree to within their own message latency.
        /// </summary>
        private static void UpdateRestPose(RemoteSession session)
        {
            TpWeaponProfile profile = session.Profile;
            if (string.IsNullOrWhiteSpace(profile.LoweredBool))
                return;

            float delay = Plugin.WeaponsThirdPersonRestDelaySeconds != null
                ? Plugin.WeaponsThirdPersonRestDelaySeconds.Value
                : ThirdPersonRestPose.DefaultDelaySeconds;
            if (session.RestPose.Lowered)
            {
                // Turning the rest pose off mid-game raises a weapon it had already lowered.
                if (delay <= 0f)
                    MarkActivity(session);
                return;
            }

            // The weapon's own flag as well as the edge-tracked one: a session that starts during a
            // reload never saw its start edge.
            bool reloading = session.Reloading ||
                (session.Weapon is Y4NGZWeaponBase native && native.IsReloading);

            // Requested once per idle spell whether or not the controller takes it, so a pack with
            // no rest state yet (#476) costs one rejected set per idle spell, not one per frame.
            if (!session.RestPose.TryLower(
                    UnityEngine.Time.time,
                    delay,
                    session.VisualCarrier != null && session.VisualCarrier.IsCalibrated,
                    reloading,
                    session.ContinuousFiring))
            {
                return;
            }

            bool accepted = LCInteractionAnimationAPI.TrySetInteractionBool(
                session.Handle,
                profile.LoweredBool,
                true);
            if (accepted ? profile.RestPoseAcceptedLogged : profile.RestPoseMissingLogged)
                return;

            if (accepted)
            {
                profile.RestPoseAcceptedLogged = true;
                Plugin.Log?.LogMessage(
                    $"[Y4NGZWeapons.TP] {profile.ConfigId} lowered to its rest pose after " +
                    $"{UnityEngine.Time.time - session.RestPose.LastActivity:F1}s idle " +
                    $"(first time this game; later lowerings are not logged).");
            }
            else
            {
                profile.RestPoseMissingLogged = true;
                Plugin.Log?.LogMessage(
                    $"[Y4NGZWeapons.TP] {profile.ConfigId} rest pose requested but the " +
                    $"third-person controller has no '{profile.LoweredBool}' bool; the weapon stays " +
                    "raised until the pack ships a rest state.");
            }
        }

        private static bool TryGetActiveSession(
            PlayerControllerB player,
            Component weapon,
            out RemoteSession session)
        {
            session = null;
            if (player == null || weapon == null)
                return false;

            TickThirdPersonPlayer(player);
            if (!Sessions.TryGetValue(player, out RemoteSession candidate))
                return false;
            if (candidate.Player != player || candidate.Weapon != weapon)
                return false;
            if (!candidate.Handle.IsValid ||
                !LCInteractionAnimationAPI.IsInteractionActive(candidate.Handle))
            {
                candidate.VisualCarrier?.Release();
                Sessions.Remove(player);
                return false;
            }

            session = candidate;
            return true;
        }

        private static void ResolveHeldProfile(
            PlayerControllerB player,
            out Component weapon,
            out TpWeaponProfile profile)
        {
            weapon = null;
            profile = null;
            if (player?.currentlyHeldObjectServer == null)
                return;

            weapon = player.currentlyHeldObjectServer.GetComponent<Y4NGZWeaponItem>();
            profile = ProfileFor(weapon);
            if (profile != null)
                return;

            weapon = player.currentlyHeldObjectServer.GetComponent<Y4NGZWeaponBase>();
            profile = ProfileFor(weapon);
            if (profile == null)
                weapon = null;
        }

        private static TpWeaponProfile ProfileFor(Component weapon)
        {
            string configId = null;
            if (weapon is Y4NGZWeaponItem legacyWeapon)
                configId = legacyWeapon.ConfigId;
            else if (weapon is Y4NGZWeaponBase nativeWeapon)
                configId = nativeWeapon.ConfigId;
            foreach (TpWeaponProfile profile in Profiles)
            {
                if (string.Equals(profile.ConfigId, configId, StringComparison.Ordinal))
                    return profile;
            }
            return null;
        }

        private static bool IsRemotePlayer(PlayerControllerB player)
        {
            if (player == null)
                return false;

            PlayerControllerB local =
                GameNetworkManager.Instance?.localPlayerController ??
                StartOfRound.Instance?.localPlayerController;
            if (player == local)
                return false;
            return local != null || !player.IsOwner || !player.isPlayerControlled;
        }

        private static bool IsLocalPlayer(PlayerControllerB player)
        {
            if (player == null)
                return false;

            PlayerControllerB local =
                GameNetworkManager.Instance?.localPlayerController ??
                StartOfRound.Instance?.localPlayerController;
            return player == local;
        }

        /// <summary>
        /// True when the world body, rather than the first-person arms, is the presentation the
        /// user is actually looking at. Native weapons use this to hand one API body owner cleanly
        /// from FP to TP.
        ///
        /// Y4NGZDebugTools' own toggle is the only signal used, because measuring the camera
        /// cannot work: its orbit exists only from the LateUpdate postfix through rendering, and
        /// its Update prefix restores vanilla's first-person pose for game logic, so a camera
        /// sample taken during Update always reads first person. Sampling at end of frame
        /// instead is not an option either — an extra LateUpdate postfix perturbs the Harmony
        /// ordering that the debug tool depends on to write the orbit last, which breaks its
        /// middle-mouse rotation (observed 2026-07-31).
        /// </summary>
        internal static bool ShouldUseLocalThirdPerson(
            PlayerControllerB player,
            string configId)
        {
            // THIS LIST IS A DUPLICATE OF <see cref="IsNativeThirdPersonProfile"/> EXPRESSED IN
            // CONFIG IDS, AND THE DUPLICATION HAS NOW COST A LIVE VERDICT (2026-08-07, #68/#69).
            //
            // Adding the Revolver and the Flamethrower to that method alone was not enough: this
            // filter still refused them, and because it returns BEFORE
            // TryReadDebugToolsThirdPerson, it also stopped the debug-tools probe from ever
            // running. The symptom was diagnostic poison — Lawson's 14:55 log had NO
            // `debug-tools third-person toggle resolved` line at all, which reads like the toggle
            // itself broke, when in fact no held weapon had ever got far enough to look for it.
            //
            // The two lists must name the same weapons. `test-weapon-thirdperson-static-
            // regressions.ps1` now asserts that they do, per weapon, so this cannot silently
            // diverge a third time. The named constants are kept rather than collapsed into a
            // profile lookup because the Heavy Shotgun migration suite pins
            // `WeaponCatalog.HeavyShotgunId` inside this method by regex.
            bool supportedNativeWeapon =
                string.Equals(configId, WeaponCatalog.HeavyShotgunId, StringComparison.Ordinal) ||
                string.Equals(configId, WeaponCatalog.Kar98KId, StringComparison.Ordinal) ||
                string.Equals(configId, WeaponCatalog.X18Id, StringComparison.Ordinal) ||
                string.Equals(configId, WeaponCatalog.MX16A4Id, StringComparison.Ordinal) ||
                string.Equals(configId, WeaponCatalog.RevolverId, StringComparison.Ordinal) ||
                string.Equals(configId, WeaponCatalog.FlameThrowerId, StringComparison.Ordinal);
            if (!supportedNativeWeapon ||
                !IsLocalPlayer(player) ||
                player.isPlayerDead)
            {
                return false;
            }

            return TryReadDebugToolsThirdPerson(out bool debugToolsThirdPerson) &&
                debugToolsThirdPerson;
        }

        /// <summary>
        /// Reads Y4NGZDebugTools' third-person toggle. Returns false when the debug plugin is
        /// absent — it is a local-only development plugin, so a release install falls through to
        /// the geometry fallback and remote observers are unaffected either way.
        /// </summary>
        private static bool TryReadDebugToolsThirdPerson(out bool active)
        {
            active = false;
            if (!DebugToolsProbed)
            {
                DebugToolsProbed = true;
                try
                {
                    foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        if (!string.Equals(
                                assembly.GetName().Name,
                                DebugToolsAssemblyName,
                                StringComparison.Ordinal))
                        {
                            continue;
                        }

                        Type guiType = assembly.GetType(DebugToolsGuiTypeName, false);
                        DebugToolsThirdPersonField = guiType?.GetField(
                            DebugToolsThirdPersonFieldName,
                            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                        break;
                    }
                }
                catch (Exception exception)
                {
                    Plugin.Log?.LogWarning(
                        "[Y4NGZWeapons.TP] debug-tools third-person probe failed safely: " +
                        exception.Message);
                }

                // LogMessage, not LogInfo: the profile's [Logging.Disk] LogLevels stop at
                // Message, so Info-level handoff telemetry never reaches LogOutput.log.
                Plugin.Log?.LogMessage(
                    "[Y4NGZWeapons.TP] debug-tools third-person toggle " +
                    (DebugToolsThirdPersonField != null
                        ? "resolved; it is authoritative for local third person."
                        : "not present; local third-person presentation stays disabled."));
            }

            if (DebugToolsThirdPersonField == null)
                return false;

            try
            {
                active = DebugToolsThirdPersonField.GetValue(null) is bool value && value;
                return true;
            }
            catch
            {
                DebugToolsThirdPersonField = null;
                return false;
            }
        }

        private static bool ShouldPresentPlayer(
            PlayerControllerB player,
            TpWeaponProfile profile)
        {
            return IsRemotePlayer(player) ||
                (IsNativeThirdPersonProfile(profile) &&
                 ShouldUseLocalThirdPerson(player, profile.ConfigId));
        }

        /// <summary>
        /// Which weapons may be presented in third person for the LOCAL player, i.e. under the
        /// debug-tools third-person toggle or a third-person camera mod. Remote observers are
        /// unconditional and do not consult this (see <see cref="ShouldPresentPlayer"/>).
        ///
        /// THE NAME IS HISTORICAL. It meant "native weapon generation" when only that generation had
        /// a corrected pack; it now means "has a pack derived through the §4.6.1 template", which is
        /// the property that actually matters. It is kept because two static suites match on the
        /// identifier.
        ///
        /// THE REVOLVER'S ABSENCE HERE WAS THE MEASURED CAUSE OF ITS 2026-08-07 LIVE REJECTION
        /// (#68), and it was mine: the pack was rebuilt correctly and then scoped "remote-only", so
        /// when Lawson tested the way he actually tests — one client, debug-tools third-person
        /// toggle — `ShouldPresentPlayer` returned false, no session started, no carrier ran, and
        /// what he saw was Lethal Company's own `HoldOneHandedItem` with the world revolver on the
        /// ordinary held-item hierarchy at the legacy `WeaponVisuals` mount. That is the "revolver
        /// lying flat across an open palm" in the screenshot. His own log proves it: the session
        /// carries `heavy_shotgun world visual calibrated` and NO revolver line of EITHER kind — not
        /// a calibration and not a decline — which only happens if `Attach` was never reached.
        ///
        /// THE FLAMETHROWER JOINS ON THE SAME EVIDENCE (#69). Its rebuild landed independently on
        /// 2026-08-07 — corrected §4.6.1 pack, `WeaponLandmarks.Flamethrower`, carrier guard entry,
        /// all deployed — and it was scoped "remote observers" in the same breath and for the same
        /// reason as the Revolver. Lawson's log shows the consequence twice over: the run that
        /// carried BOTH rebuilds produced a `heavy_shotgun world visual calibrated` line and
        /// nothing at all for either of these two, so both were judged as Lethal Company's own
        /// held-item presentation. His flamethrower verdict — "still floating, only one hand on the
        /// weapon" — is that vanilla state, not their packs.
        ///
        /// This list is the ONLY thing that was holding either back. Both packs place their weapon
        /// through the carrier's own solve and both were measured before they shipped.
        /// </summary>
        private static bool IsNativeThirdPersonProfile(TpWeaponProfile profile)
        {
            return profile == HeavyShotgunProfile ||
                   profile == Kar98KProfile ||
                   profile == X18Profile ||
                   profile == MX16A4Profile ||
                   profile == RevolverProfile ||
                   profile == FlamethrowerProfile;
        }

        private static void ReportLocalThirdPersonMode(
            PlayerControllerB player,
            TpWeaponProfile profile)
        {
            if (!IsLocalPlayer(player))
                return;

            bool active = IsNativeThirdPersonProfile(profile) &&
                ShouldUseLocalThirdPerson(player, profile.ConfigId);
            if (!IsNativeThirdPersonProfile(profile) && !LocalThirdPersonModeActive)
                return;
            if (LocalThirdPersonModeKnown && LocalThirdPersonModeActive == active)
                return;

            LocalThirdPersonModeKnown = true;
            LocalThirdPersonModeActive = active;
            Vector3 cameraLocal = Vector3.zero;
            try
            {
                if (player.gameplayCamera != null)
                {
                    cameraLocal = player.transform.InverseTransformPoint(
                        player.gameplayCamera.transform.position);
                }
            }
            catch { }

            Plugin.Log?.LogMessage(
                $"[Y4NGZWeapons.TP] local {profile?.ConfigId ?? "native weapon"} " +
                "camera presentation changed: " +
                $"mode={(active ? "thirdperson" : "firstperson")} " +
                $"cameraLocal={cameraLocal} owner={(active ? "TP body/world" : "FP arms")}.");
        }

        private static void StopAll(InteractionAnimationStopReason reason)
        {
            foreach (RemoteSession session in Sessions.Values)
            {
                if (session?.Handle.IsValid == true)
                    LCInteractionAnimationAPI.TryStopInteraction(session.Handle, reason);
                session?.VisualCarrier?.Release();
            }
            Sessions.Clear();
            NextStartAttempt.Clear();
            ContinuousStates.Clear();
            LocalThirdPersonModeKnown = false;
            LocalThirdPersonModeActive = false;
        }

        private static bool EnsurePackRegistered(TpWeaponProfile profile)
        {
            if (profile == null)
                return false;
            if (profile.PackRegistered)
                return true;
            if (profile.ManifestMissingPermanent)
                return false;

            string assetRootPath =
                Path.GetDirectoryName(typeof(Plugin).Assembly.Location) ?? string.Empty;
            string manifestPath = Path.Combine(assetRootPath, profile.ManifestFileName);
            if (!File.Exists(manifestPath))
            {
                profile.ManifestMissingPermanent = true;
                if (!profile.MissingManifestLogged)
                {
                    profile.MissingManifestLogged = true;
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZWeapons.TP] {profile.ConfigId} manifest not found: " +
                        manifestPath);
                }
                return false;
            }

            string manifestJson;
            try
            {
                manifestJson = File.ReadAllText(manifestPath);
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogWarning(
                    $"[Y4NGZWeapons.TP] {profile.ConfigId} manifest read failed: " +
                    exception.Message);
                return false;
            }

            var pack = new InteractionAnimationPackDefinition
            {
                PackId = profile.PackId,
                Version = Plugin.Version,
                AssetRootPath = assetRootPath,
                Interactions = new[]
                {
                    new InteractionAnimationDefinition
                    {
                        InteractionId = profile.InteractionId,
                        PresentationKind = InteractionAnimationPresentationKind.BodyWorld,
                        ManifestJson = manifestJson,
                    },
                },
            };

            if (!LCInteractionAnimationAPI.TryRegisterInteractionPack(pack, out string reason))
            {
                if (string.Equals(
                        reason,
                        "pack_already_registered",
                        StringComparison.OrdinalIgnoreCase))
                {
                    profile.PackRegistered = true;
                    return true;
                }

                if (!profile.RegistrationFailureLogged)
                {
                    profile.RegistrationFailureLogged = true;
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZWeapons.TP] {profile.ConfigId} pack registration failed: " +
                        reason);
                }
                return false;
            }

            profile.PackRegistered = true;
            profile.RegistrationFailureLogged = false;
            Plugin.Log?.LogInfo(
                $"[Y4NGZWeapons.TP] registered {profile.PackDisplayName} pack.");
            return true;
        }
    }
}
