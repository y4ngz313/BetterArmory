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

        /// <summary>The Hold->Rest blend every third-person controller uses (rest-pose spec §2). A
        /// Fire trigger set while it plays waits for it to finish (no interruption source), so the
        /// next trigger must wait that much longer or it could land inside the Fire state, stay
        /// latched and cut a reload.</summary>
        private const float HoldToRestBlendSeconds = 0.45f;

        internal sealed class TpWeaponProfile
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

            /// <summary>Minimum seconds between Fire triggers on one session; 0 = every shot sets
            /// the trigger. A profile whose fire rate outruns its Fire clip sets it so the
            /// AnyState->Fire trigger is never left latched (a latched trigger would cut a reload
            /// that starts mid-burst).</summary>
            public float FireTriggerMinInterval;

            /// <summary>Folder holding <see cref="ManifestFileName"/>. Null = Better Armory's own
            /// folder; an external weapon registers its assembly's folder.</summary>
            public string AssetRoot;

            /// <summary>The local owner's shots and equip feed <see cref="SelfViewClock"/> so the
            /// weapon's self view can replay the remote Hold/Rest/Fire blends (#543 P12).</summary>
            public bool TracksLocalSelfViewClock;

            public bool PackRegistered;
            public bool ManifestMissingPermanent;
            public bool MissingManifestLogged;
            public bool RegistrationFailureLogged;
            public bool PreloadFailureLogged;
            public bool RestPoseMissingLogged;
            public bool RestPoseAcceptedLogged;

            /// <summary>A rejected reload trigger has been logged since this profile's last accepted
            /// one (#531). A pack built before its reload trigger (the RPG-7's until its V1 bundle
            /// ships) rejects every reload and so logs once; a working pack whose session was briefly
            /// not live clears this on its next acceptance and reports its next rejection too.</summary>
            public bool ReloadRejectedLogged;

            /// <summary>Triggers rejected and logged (one debug line each) since the controller last
            /// accepted them (#531): a pack that never carries a trigger logs it once, a working pack
            /// logs each rejection episode. One set per profile, allocated with the profile at type
            /// initialisation; an accepted trigger costs a Count check while the set is empty.</summary>
            public readonly HashSet<string> RejectedTriggersLogged = new HashSet<string>(StringComparer.Ordinal);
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
            public bool ArmsTriggerRejectionLogged;

            /// <summary><c>Time.time</c> before which the Fire trigger is not set again
            /// (<see cref="TpWeaponProfile.FireTriggerMinInterval"/>).</summary>
            public float NextFireTriggerAt;

            /// <summary>Idle clock on <c>Time.time</c>, stamped at session start and on every shot,
            /// reload start and reload end. Every client stamps it from the edges it already
            /// receives.</summary>
            public ThirdPersonRestPose RestPose;

            /// <summary>The chainsaw pose's animator parameters as last written to this session
            /// (#765 W9-B/E, <see cref="WriteChainsawPoseParameters"/>): the lift fraction and the
            /// contact bool. A new session starts from the controller's defaults, 0 and false.</summary>
            public float ChainsawLiftParameter;
            public bool ChainsawContactParameter;

            public Vector3 LastSampledPosition;
            public float LastSampledPositionTime = -1f;
            public bool TpFingerBindingsResolved;
            public (Transform bone, WeaponFirstPersonAnimation.StaticFingerPose pose)[] TpFingerBindings;
            public Quaternion[] TpFingerFinals;
        }

        private sealed class WorldVisualSuppression
        {
            public GrabbableObject Item;
            public Renderer[] Renderers;
            public bool WaitingForCarrierCalibration;
            public float CalibrationDeadlineUnscaledTime = -1f;
        }

        internal const float CalibrationSafetySeconds = 0.35f;

        private sealed class ReplicatedContinuousState
        {
            public Component Weapon;
            public bool Firing;
            public bool Reloading;
        }

        /// <summary>
        /// One player's chainsaw wall lift and contact pose (#765 W9-B/E), as this peer's chainsaw
        /// presentation reports them (<see cref="OnNativeChainsawLift"/>,
        /// <see cref="OnNativeChainsawContact"/>). Kept per player like
        /// <see cref="ContinuousStates"/>, so a session that starts later (an equip, a late join, a
        /// re-acquire) replays it, and stepped once a frame by that player's live session
        /// (<see cref="TickChainsawPose"/>). Allocated on a player's first report and reused while
        /// they hold the same saw.
        /// </summary>
        private sealed class ChainsawPoseState
        {
            public Component Weapon;
            /// <summary>The lift the holder reports and the lift shown, eased toward it
            /// (<see cref="ChainsawRules.StepWallLift"/>, Idle cap), both as fractions of
            /// <see cref="ChainsawRules.WallLiftMaxDegrees"/>.</summary>
            public float LiftTarget;
            public float LiftCurrent;
            /// <summary>The last contact's <c>Time.time</c> (-1 is none), the server's cut interval
            /// that sizes its hold, the merged kind scale
            /// (<see cref="ChainsawContactRules.ContactPoseMergeScale"/>) and the eased envelope
            /// (<see cref="ChainsawContactRules.StepBiteEnvelope"/>).</summary>
            public float ContactAt = -1f;
            public float ContactInterval;
            public float ContactScale;
            public float ContactEnvelope;
            /// <summary>Whether the contact pose was held at the last step.</summary>
            public bool ContactHeld;
            /// <summary>The frame of the last step: a session ticked twice in one frame eases once.</summary>
            public int SteppedFrame = -1;

            /// <summary>Forgets the pose, for a new saw in the same player's hands.</summary>
            public void Reset(Component weapon)
            {
                Weapon = weapon;
                LiftTarget = 0f;
                LiftCurrent = 0f;
                ContactAt = -1f;
                ContactInterval = 0f;
                ContactScale = 0f;
                ContactEnvelope = 0f;
                ContactHeld = false;
                SteppedFrame = -1;
            }
        }

        /// <summary>A lift that eases below this toward a target of 0 is 0 (#765 W9-B): the
        /// exponential approach never lands on it, and the carrier poses only a non-zero pitch.</summary>
        private const float ChainsawLiftSnapDegrees = 0.01f;
        /// <summary>The lift parameter is re-written on a change larger than this, or on reaching 0
        /// or 1 (#765 W9-B).</summary>
        private const float ChainsawLiftParameterStep = 1f / 64f;

        /// <summary>
        /// The local owner's self-view weapon clock for an external weapon's self view (#543 P12). The local player
        /// holds the first-person session and never reaches a third-person one, so nothing else
        /// records what the remote path counts as activity; the weapon's self view replays the
        /// remote Hold/Rest/Fire blends from these timestamps (<c>Time.time</c>).
        /// </summary>
        private sealed class LocalSelfViewClock
        {
            /// <summary>The held self-view weapon the clock belongs to; null when none is held.</summary>
            public GrabbableObject Weapon;
            /// <summary>When that gun was equipped (the remote session start).</summary>
            public float EquippedAt;
            /// <summary>The activity before <see cref="LastActivity"/>; negative infinity when none
            /// since the equip.</summary>
            public float PreviousActivity;
            /// <summary>The equip or the last shot.</summary>
            public float LastActivity;
            /// <summary>The last shot; negative infinity when none since the equip.</summary>
            public float LastFire;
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
        /// PROPERTY RATHER THAN AN OMISSION. It was the only continuous-fire weapon in the set until
        /// the <see cref="ChainsawProfile"/> (#531). The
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
        /// MX16A4 (#177). Its third-person pack ships a Fire state (#520). The first-person suite
        /// still has no character-space fire clip (its recoil lives in the world prop), so the
        /// third-person Fire clip is a short synthesized rigid-pair kick of both hands (about 0.2 s)
        /// that returns to Hold. A reload in flight is not interrupted: shots never start during a
        /// reload, and the Fire trigger is set at most once per 0.35 s (0.035 s blend + 0.20 s clip
        /// + 0.07 s exit + margin), so at 750 RPM it is never still set when a reload starts. In
        /// sustained fire the kick replays about three times a second.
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
            FireTrigger = "Y4NGZ_MX16A4TP_Fire",
            FireTriggerMinInterval = 0.35f,
            ReloadTrigger = "Y4NGZ_MX16A4TP_Reload",
            ReloadEmptyTrigger = "Y4NGZ_MX16A4TP_ReloadEmpty",
        };

        /// <summary>
        /// RPG-7 (#531). The Fire and ReloadEmpty triggers come from the V1 third-person bundle;
        /// until it ships, the pack's controller (<c>RPG7_TP</c>, layer <c>RPG7ThirdPerson</c>)
        /// carries only the Active and Lowered bools and lacks them, so it rejects them and
        /// <see cref="BeginAction"/> logs each rejection once. A shot or reload still counts as
        /// activity and raises the weapon out of the rest pose. There is one authored reload take
        /// (<c>RPG7_TP_ReloadEmpty</c>), so ReloadTrigger names it too: an observer whose stale
        /// Magazine makes <c>wasEmpty</c> false still plays it.
        /// </summary>
        private static readonly TpWeaponProfile Rpg7Profile = new TpWeaponProfile
        {
            ConfigId = WeaponCatalog.Rpg7Id,
            PackId = "y4ngz.upgrades.rpg7.thirdperson",
            InteractionId = "y4ngz.rpg7.thirdperson",
            ManifestFileName = "ba-rpg7-tp.manifest.json",
            PackDisplayName = "Y4NGZ RPG-7 Remote Third Person",
            ActiveBool = "Y4NGZ_RPG7TP_Active",
            LoweredBool = "Y4NGZ_RPG7TP_Lowered",
            FireTrigger = "Y4NGZ_RPG7TP_Fire",
            ReloadTrigger = "Y4NGZ_RPG7TP_ReloadEmpty",
            ReloadEmptyTrigger = "Y4NGZ_RPG7TP_ReloadEmpty",
        };

        /// <summary>
        /// Chainsaw (#531), the second continuous-state profile after the
        /// <see cref="FlamethrowerProfile"/>. Revving is a STATE, driven by
        /// <see cref="TpWeaponProfile.ContinuousFiringBool"/> through
        /// <see cref="OnNativeContinuousState"/>. The starter-cord pull is a discrete edge: each
        /// pull fires <c>Y4NGZ_ChainsawTP_Pull</c> through <see cref="OnNativeReloadStarted"/>.
        /// A pack without that trigger rejects it (the presenter checks the parameter exists
        /// first); the rejection goes through the shared once-per-episode latch
        /// (<see cref="TpWeaponProfile.ReloadRejectedLogged"/>). A pull sent to no session logs
        /// once per game session at Debug (<see cref="LogReloadTriggerMiss"/>). No Fire trigger:
        /// the saw never fires.
        /// </summary>
        private static readonly TpWeaponProfile ChainsawProfile = new TpWeaponProfile
        {
            ConfigId = WeaponCatalog.ChainsawId,
            PackId = "y4ngz.upgrades.chainsaw.tp",
            InteractionId = "y4ngz.chainsaw.thirdperson",
            ManifestFileName = "ba-chainsaw-tp.manifest.json",
            PackDisplayName = "Y4NGZ Chainsaw Remote Third Person",
            ActiveBool = "Y4NGZ_ChainsawTP_Active",
            LoweredBool = "Y4NGZ_ChainsawTP_Lowered",
            ContinuousFiringBool = "Y4NGZ_ChainsawTP_Revving",
            FireTrigger = string.Empty,
            ReloadTrigger = "Y4NGZ_ChainsawTP_Pull",
            ReloadEmptyTrigger = string.Empty,
        };

        /// <summary>
        /// Fire Axe (#675), the first melee swing profile. A swing is a discrete edge: the one-shot
        /// <c>Y4NGZ_FireAxeTP_Swing</c> (AnyState to Swing to Hold, "A" or "B" appended on an
        /// alternating weapon) fires through <see cref="PlayMeleeSwing"/>, unthrottled, because the
        /// server's cadence already spaces swings. No reload and no continuous state.
        /// </summary>
        private static readonly TpWeaponProfile FireAxeProfile = new TpWeaponProfile
        {
            ConfigId = WeaponCatalog.FireAxeId,
            PackId = "y4ngz.upgrades.fireaxe.tp",
            InteractionId = "y4ngz.fireaxe.thirdperson",
            ManifestFileName = "ba-fireaxe-tp.manifest.json",
            PackDisplayName = "Y4NGZ Fire Axe Remote Third Person",
            ActiveBool = "Y4NGZ_FireAxeTP_Active",
            LoweredBool = "Y4NGZ_FireAxeTP_Lowered",
            FireTrigger = "Y4NGZ_FireAxeTP_Swing",
            ReloadTrigger = string.Empty,
            ReloadEmptyTrigger = string.Empty,
            ContinuousFiringBool = string.Empty,
        };

        /// <summary>
        /// Crowbar (#675), the second melee swing profile, on the Fire Axe's terms: the one-shot
        /// <c>Y4NGZ_CrowbarTP_Swing</c> (AnyState to Swing, which may re-enter itself, to Hold)
        /// fires through <see cref="PlayMeleeSwing"/>, unthrottled. The pack has no Rest or Lowered
        /// state (M2 report A1), so <see cref="TpWeaponProfile.LoweredBool"/> stays empty and the
        /// rest pose never lowers it. No reload and no continuous state.
        /// </summary>
        private static readonly TpWeaponProfile CrowbarProfile = new TpWeaponProfile
        {
            ConfigId = WeaponCatalog.CrowbarId,
            PackId = "y4ngz.upgrades.crowbar.tp",
            InteractionId = "y4ngz.crowbar.thirdperson",
            ManifestFileName = "ba-crowbar-tp.manifest.json",
            PackDisplayName = "Y4NGZ Crowbar Remote Third Person",
            ActiveBool = "Y4NGZ_CrowbarTP_Active",
            FireTrigger = "Y4NGZ_CrowbarTP_Swing",
            ReloadTrigger = string.Empty,
            ReloadEmptyTrigger = string.Empty,
            ContinuousFiringBool = string.Empty,
        };

        /// <summary>
        /// Machete (#675), the third melee swing profile and the first alternating one, on the Fire
        /// Axe's terms: the one-shot <c>Y4NGZ_MacheteTP_SwingA</c> / <c>Y4NGZ_MacheteTP_SwingB</c>
        /// (AnyState to Swing, which may re-enter itself, to Hold) fires through
        /// <see cref="PlayMeleeSwing"/>, unthrottled. <c>MeleeSwingRules.ResolveTrigger</c> appends
        /// the A/B to <c>MeleeSwingProfile.TpSwingTrigger</c>, so <see cref="TpWeaponProfile.FireTrigger"/>
        /// stays empty: the controller has no bare-stem <c>Y4NGZ_MacheteTP_Swing</c> parameter, and
        /// a melee swing never reaches <c>OnNativeWeaponFired</c> or <c>BeginAction</c>'s fire
        /// path, the only readers of that field (both skip an empty value). The pack has no Rest or
        /// Lowered state, so <see cref="TpWeaponProfile.LoweredBool"/> stays empty and the rest
        /// pose never lowers it. No reload and no continuous state.
        /// </summary>
        private static readonly TpWeaponProfile MacheteProfile = new TpWeaponProfile
        {
            ConfigId = WeaponCatalog.MacheteId,
            PackId = "y4ngz.upgrades.machete.tp",
            InteractionId = "y4ngz.machete.thirdperson",
            ManifestFileName = "ba-machete-tp.manifest.json",
            PackDisplayName = "Y4NGZ Machete Remote Third Person",
            ActiveBool = "Y4NGZ_MacheteTP_Active",
            FireTrigger = string.Empty,
            ReloadTrigger = string.Empty,
            ReloadEmptyTrigger = string.Empty,
            ContinuousFiringBool = string.Empty,
        };

        /// <summary>
        /// Extinguisher (#675), the first <see cref="WeaponFireMode.ExtinguisherStream"/> weapon, on
        /// the <see cref="FlamethrowerProfile"/>'s continuous shape: spraying is a replicated STATE,
        /// driven by <see cref="TpWeaponProfile.ContinuousFiringBool"/> through
        /// <see cref="OnNativeContinuousState"/>, and the controller's Spray state loops until the
        /// bool clears. The weapon never fires and never reloads, so every trigger stays empty
        /// (the presenter skips an empty value). The pack carries Active and Lowered, so the rest
        /// pose lowers it.
        /// </summary>
        private static readonly TpWeaponProfile ExtinguisherProfile = new TpWeaponProfile
        {
            ConfigId = WeaponCatalog.ExtinguisherId,
            PackId = "y4ngz.upgrades.extinguisher.tp",
            InteractionId = "y4ngz.extinguisher.thirdperson",
            ManifestFileName = "ba-extinguisher-tp.manifest.json",
            PackDisplayName = "Y4NGZ Extinguisher Remote Third Person",
            ActiveBool = "Y4NGZ_ExtinguisherTP_Active",
            LoweredBool = "Y4NGZ_ExtinguisherTP_Lowered",
            FireTrigger = string.Empty,
            ReloadTrigger = string.Empty,
            ReloadEmptyTrigger = string.Empty,
            ContinuousFiringBool = "Y4NGZ_ExtinguisherTP_Spraying",
        };

        private static readonly TpWeaponProfile GrenadeLauncherProfile = new TpWeaponProfile
        {
            ConfigId = WeaponCatalog.GrenadeLauncherId,
            PackId = "y4ngz.upgrades.grenadelauncher.tp",
            InteractionId = "y4ngz.grenadelauncher.thirdperson",
            ManifestFileName = "ba-grenadelauncher-tp.manifest.json",
            PackDisplayName = "Y4NGZ MGL-6 Grenade Launcher Remote Third Person",
            ActiveBool = "Y4NGZ_GrenadeLauncherTP_Active",
            LoweredBool = "Y4NGZ_GrenadeLauncherTP_Lowered",
            FireTrigger = "Y4NGZ_GrenadeLauncherTP_Fire",
            ReloadTrigger = "Y4NGZ_GrenadeLauncherTP_Reload",
            ReloadEmptyTrigger = "Y4NGZ_GrenadeLauncherTP_Reload",
            ContinuousFiringBool = string.Empty,
        };

        private static readonly TpWeaponProfile NetGunProfile = new TpWeaponProfile
        {
            ConfigId = WeaponCatalog.NetGunId,
            PackId = "y4ngz.upgrades.netgun.tp",
            InteractionId = "y4ngz.netgun.thirdperson",
            ManifestFileName = "ba-netgun-tp.manifest.json",
            PackDisplayName = "Y4NGZ Net Gun Remote Third Person",
            ActiveBool = "Y4NGZ_NetGunTP_Active",
            LoweredBool = "Y4NGZ_NetGunTP_Lowered",
            FireTrigger = "Y4NGZ_NetGunTP_Fire",
            ReloadTrigger = "Y4NGZ_NetGunTP_Reload",
            ReloadEmptyTrigger = "Y4NGZ_NetGunTP_Reload",
            ContinuousFiringBool = string.Empty,
        };

        private static readonly TpWeaponProfile RiotShieldProfile = new TpWeaponProfile
        {
            ConfigId = WeaponCatalog.RiotShieldId,
            PackId = "y4ngz.upgrades.riotshield.tp",
            InteractionId = "y4ngz.riotshield.thirdperson",
            ManifestFileName = "ba-riotshield-tp.manifest.json",
            PackDisplayName = "Y4NGZ Riot Shield Remote Third Person",
            ActiveBool = "Y4NGZ_RiotShieldTP_Active",
            LoweredBool = "Y4NGZ_RiotShieldTP_Lowered",
            FireTrigger = "Y4NGZ_RiotShieldTP_Bash",
            ReloadTrigger = string.Empty,
            ReloadEmptyTrigger = string.Empty,
            ContinuousFiringBool = "Y4NGZ_RiotShieldTP_Bracing",
        };

        private static readonly TpWeaponProfile[] Profiles =
        {
            HeavyShotgunProfile,
            RevolverProfile,
            FlamethrowerProfile,
            Kar98KProfile,
            X18Profile,
            MX16A4Profile,
            Rpg7Profile,
            ChainsawProfile,
            FireAxeProfile,
            CrowbarProfile,
            MacheteProfile,
            ExtinguisherProfile,
            GrenadeLauncherProfile,
            NetGunProfile,
            RiotShieldProfile,
        };

        /// <summary>
        /// The hand grenade's third-person pack (#675 W8-T), Empty -> Hold -> Throw. Throwables are
        /// not held items: they leave the reserve on the throw key while anything is held, so this
        /// profile is never resolved from the held object (<see cref="ProfileFor"/> does not search
        /// <see cref="ThrowableProfiles"/>). <see cref="ThrowableThirdPersonPresentation"/> drives it:
        /// Active for the hold, <see cref="TpWeaponProfile.FireTrigger"/> = the Throw at the release.
        /// </summary>
        private static readonly TpWeaponProfile GrenadeThrowProfile = new TpWeaponProfile
        {
            ConfigId = AmmoPickupCatalog.GrenadeId,
            PackId = "y4ngz.upgrades.grenade.tp",
            InteractionId = "y4ngz.grenade.thirdperson",
            ManifestFileName = "ba-grenade-tp.manifest.json",
            PackDisplayName = "Y4NGZ Grenade Remote Third Person",
            ActiveBool = "Y4NGZ_GrenadeTP_Active",
            FireTrigger = "Y4NGZ_GrenadeTP_Throw",
            ReloadTrigger = string.Empty,
            ReloadEmptyTrigger = string.Empty,
            ContinuousFiringBool = string.Empty,
        };

        /// <summary>The molotov's third-person pack (#675 W8-T), as <see cref="GrenadeThrowProfile"/>.</summary>
        private static readonly TpWeaponProfile MolotovThrowProfile = new TpWeaponProfile
        {
            ConfigId = AmmoPickupCatalog.MolotovId,
            PackId = "y4ngz.upgrades.molotov.tp",
            InteractionId = "y4ngz.molotov.thirdperson",
            ManifestFileName = "ba-molotov-tp.manifest.json",
            PackDisplayName = "Y4NGZ Molotov Remote Third Person",
            ActiveBool = "Y4NGZ_MolotovTP_Active",
            FireTrigger = "Y4NGZ_MolotovTP_Throw",
            ReloadTrigger = string.Empty,
            ReloadEmptyTrigger = string.Empty,
            ContinuousFiringBool = string.Empty,
        };

        /// <summary>The throwables' packs: preloaded and logged with <see cref="Profiles"/>, started only
        /// through <see cref="TryStartThrowable"/>.</summary>
        private static readonly TpWeaponProfile[] ThrowableProfiles =
        {
            GrenadeThrowProfile,
            MolotovThrowProfile,
        };

        /// <summary>Profiles registered by external weapons (<see cref="ExternalWeapons"/>), searched after
        /// the built-in ones. Registered once at plugin start, read on the main thread only.</summary>
        private static readonly List<TpWeaponProfile> ExternalProfiles = new List<TpWeaponProfile>();

        /// <summary>Registers an external weapon's third-person profile, replacing any earlier entry
        /// with the same <see cref="TpWeaponProfile.ConfigId"/>.</summary>
        internal static void AddExternalProfile(TpWeaponProfile profile)
        {
            if (profile == null || string.IsNullOrEmpty(profile.ConfigId))
                return;

            for (int i = 0; i < ExternalProfiles.Count; i++)
            {
                if (string.Equals(ExternalProfiles[i].ConfigId, profile.ConfigId, StringComparison.Ordinal))
                {
                    ExternalProfiles[i] = profile;
                    return;
                }
            }

            ExternalProfiles.Add(profile);
        }

        private static bool IsExternalProfile(TpWeaponProfile profile)
        {
            for (int i = 0; i < ExternalProfiles.Count; i++)
            {
                if (ExternalProfiles[i] == profile)
                    return true;
            }

            return false;
        }

        private static bool IsExternalConfigId(string configId)
        {
            for (int i = 0; i < ExternalProfiles.Count; i++)
            {
                if (string.Equals(ExternalProfiles[i].ConfigId, configId, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        private static bool TracksLocalSelfViewClock(TpWeaponProfile profile)
        {
            return profile != null && profile.TracksLocalSelfViewClock;
        }

        // PlayerControllerB is the identity, not playerClientId. Unassigned player slots can
        // temporarily share a default client id and must never stop another slot's session.
        private static readonly Dictionary<PlayerControllerB, RemoteSession> Sessions =
            new Dictionary<PlayerControllerB, RemoteSession>();
        private static readonly Dictionary<PlayerControllerB, float> NextStartAttempt =
            new Dictionary<PlayerControllerB, float>();
        private static readonly Dictionary<PlayerControllerB, ReplicatedContinuousState>
            ContinuousStates =
                new Dictionary<PlayerControllerB, ReplicatedContinuousState>();
        /// <summary>Each presented player's chainsaw pose (#765 W9-B/E). Removed when the player is
        /// no longer eligible or holds another weapon, at a stow and at stop-all; kept through a
        /// foreign-owner yield, as <see cref="ContinuousStates"/> is.</summary>
        private static readonly Dictionary<PlayerControllerB, ChainsawPoseState> ChainsawPoses =
            new Dictionary<PlayerControllerB, ChainsawPoseState>();
        /// <summary>Foreign-owner yields (#660). An entry is allocated on the yield edge only and
        /// removed on the re-acquire, when the player stops being eligible, and at stop-all.</summary>
        private static readonly Dictionary<PlayerControllerB, ForeignYield> ForeignYields =
            new Dictionary<PlayerControllerB, ForeignYield>();
        private static readonly Dictionary<PlayerControllerB, WorldVisualSuppression> SuppressedWorldVisuals =
            new Dictionary<PlayerControllerB, WorldVisualSuppression>();
        private static bool TpOnBeforeRenderHooked;
        private static bool LocalThirdPersonModeKnown;
        private static bool LocalThirdPersonModeActive;
        // A chainsaw pull (#531) sent to no third-person session logs one Debug line per game
        // session instead of one message per pull (a saw pulls several times per start).
        private static bool ChainsawPullMissLogged;
        private static readonly LocalSelfViewClock SelfViewClock = new LocalSelfViewClock();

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
                    HasContinuousState(profile) ||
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
                // The local owner's shot never reaches a third-person session, so an external
                // weapon's self view (#543 P12) records it here: the same activity and Fire edge a
                // remote observer's session counts for this weapon.
                if (TracksLocalSelfViewClock(profile) && IsLocalPlayer(player) &&
                    !ShouldPresentPlayer(player, profile))
                {
                    MarkLocalSelfViewShot(weapon);
                }
                if (!IsNativeThirdPersonProfile(profile) ||
                    !ShouldPresentPlayer(player, profile))
                    return;

                // Every shot is activity and raises the weapon out of the rest pose. The Fire
                // trigger is throttled per session for a profile whose fire rate outruns its Fire
                // clip, so a trigger is never left latched to cut a reload that starts mid-burst;
                // a kick that raises the weapon from Rest also waits out the Hold->Rest blend.
                if (TryGetActiveSession(player, weapon, out RemoteSession session))
                {
                    float now = UnityEngine.Time.time;
                    if (profile.FireTriggerMinInterval > 0f && now < session.NextFireTriggerAt)
                    {
                        MarkActivity(session);
                    }
                    else
                    {
                        bool raisingFromRest = session.RestPose.Lowered;
                        BeginAction(session, profile.FireTrigger);
                        if (profile.FireTriggerMinInterval > 0f)
                        {
                            session.NextFireTriggerAt = now + profile.FireTriggerMinInterval +
                                (raisingFromRest ? HoldToRestBlendSeconds : 0f);
                        }
                    }
                }
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogWarning(
                    "[Y4NGZWeapons.TP] native fire gesture failed safely: " +
                    exception.Message);
            }
        }

        /// <summary>
        /// Melee swing edge (#675), from <c>MeleeSwingDriver</c>: the local holder's own swing (shown
        /// only in the debug third-person view) and every swing the server accepts or relays for a
        /// remote holder. The same gates as <see cref="OnNativeWeaponFired"/>, then the driver's
        /// resolved <paramref name="trigger"/> without the
        /// <see cref="TpWeaponProfile.FireTriggerMinInterval"/> throttle: the server's cadence
        /// already spaces swings, and a dropped swing trigger would leave a hit with no swing.
        /// </summary>
        internal static void PlayMeleeSwing(
            Y4NGZWeaponBase weapon,
            PlayerControllerB holder,
            string trigger)
        {
            try
            {
                TpWeaponProfile profile = ProfileFor(weapon);
                if (!IsNativeThirdPersonProfile(profile) ||
                    !ShouldPresentPlayer(holder, profile))
                    return;

                if (TryGetActiveSession(holder, weapon, out RemoteSession session))
                    BeginAction(session, trigger);
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogWarning(
                    "[Y4NGZWeapons.TP] native melee swing gesture failed safely: " +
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
                // problem. Reloads are rare enough that this never becomes noise. A rejection is the
                // exception: a pack built before its reload trigger (the RPG-7's until its V1 bundle
                // ships) rejects every reload, so a rejection is logged once and then not again
                // until the profile's controller accepts a reload trigger. A chainsaw pull sent to
                // no session logs once per game session (LogReloadTriggerMiss).
                bool hasTrigger = !string.IsNullOrWhiteSpace(trigger);
                if (!TryGetActiveSession(player, weapon, out RemoteSession session))
                {
                    if (hasTrigger)
                        LogReloadTriggerMiss(profile,
                            $"[Y4NGZWeapons.TP] {profile.ConfigId} reload trigger '{trigger}' not sent " +
                            $"for player {player.playerClientId}: no active third-person session.");
                    return 1f;
                }

                session.Reloading = true;
                bool accepted = BeginAction(session, trigger);
                if (hasTrigger && (accepted || !profile.ReloadRejectedLogged))
                {
                    profile.ReloadRejectedLogged = !accepted;
                    Plugin.Log?.LogMessage(
                        $"[Y4NGZWeapons.TP] {profile.ConfigId} reload trigger '{trigger}' " +
                        $"{(accepted ? "accepted" : "rejected")} by the third-person controller for " +
                        $"player {player.playerClientId} ({(IsLocalPlayer(player) ? "local" : "remote")})" +
                        (accepted ? "." : "; further rejections are not logged until one is accepted."));
                }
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

        /// <summary>A reload trigger that was not sent (no active session). Every profile logs it
        /// as a message, except the chainsaw's pull (#531): a saw pulls several times per start,
        /// so it logs once per game session at Debug. Rejections use the shared
        /// <see cref="TpWeaponProfile.ReloadRejectedLogged"/> latch for every profile.</summary>
        private static void LogReloadTriggerMiss(TpWeaponProfile profile, string message)
        {
            if (profile != ChainsawProfile)
            {
                Plugin.Log?.LogMessage(message);
                return;
            }

            if (ChainsawPullMissLogged)
                return;
            ChainsawPullMissLogged = true;
            Plugin.Log?.LogDebug(message + " Further chainsaw pull misses are not logged.");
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

        /// <summary>
        /// Native continuous-state edge (#531): the chainsaw's revving, on every peer, from its
        /// driver's replicated state. The flamethrower's postfix below is the model — the state is
        /// recorded per player so a session that starts later (an equip, a late join, a camera
        /// switch) replays it, and applied to the live session at once so the Revving bool follows
        /// and <see cref="UpdateRestPose"/> never lowers a saw that is running. The chainsaw's pull
        /// is a discrete edge through <see cref="OnNativeReloadStarted"/>, not part of this state,
        /// so the recorded state is never reloading and the session's own reload flag is passed
        /// through unchanged rather than cleared.
        /// </summary>
        internal static void OnNativeContinuousState(
            Y4NGZWeaponBase weapon,
            PlayerControllerB player,
            bool firing)
        {
            try
            {
                if (weapon == null || player == null)
                    return;

                TpWeaponProfile profile = ProfileFor(weapon);
                if (!HasContinuousState(profile) ||
                    !IsNativeThirdPersonProfile(profile) ||
                    !ShouldPresentPlayer(player, profile))
                    return;

                ContinuousStates[player] = new ReplicatedContinuousState
                {
                    Weapon = weapon,
                    Firing = firing,
                    Reloading = false,
                };

                if (TryGetActiveSession(player, weapon, out RemoteSession session))
                    ApplyContinuousState(session, firing, session.Reloading);
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogWarning(
                    "[Y4NGZWeapons.TP] native continuous gesture failed safely: " +
                    exception.Message);
            }
        }

        /// <summary>
        /// The chainsaw holder's wall lift (#765 W9-B), on every peer, from the saw's presentation
        /// on change and as a refresh: <paramref name="fraction"/> of
        /// <see cref="ChainsawRules.WallLiftMaxDegrees"/>, the holder's own first-person lift as
        /// replicated. Recorded per player so a session that starts later replays it; the live
        /// session eases toward it (<see cref="TickChainsawPose"/>). A 0 for a saw this player's
        /// record does not belong to changes nothing, so a pocketed saw's reset never clears the
        /// lift of the saw now in hand. Same gates as <see cref="OnNativeContinuousState"/>; a new
        /// record starts only for a player the tick would keep it for
        /// (<see cref="IsChainsawPoseHolder"/>), so a refresh for anyone else allocates nothing.
        /// </summary>
        internal static void OnNativeChainsawLift(
            Y4NGZWeaponBase weapon,
            PlayerControllerB player,
            float fraction)
        {
            try
            {
                if (weapon == null || player == null ||
                    ProfileFor(weapon) != ChainsawProfile ||
                    !ShouldPresentPlayer(player, ChainsawProfile))
                    return;

                float target = fraction > 0f ? Mathf.Min(fraction, 1f) : 0f;
                if (!ChainsawPoses.TryGetValue(player, out ChainsawPoseState pose) || pose.Weapon != weapon)
                {
                    if (target <= 0f || !IsChainsawPoseHolder(player, weapon))
                        return;
                    pose = ChainsawPoseFor(player, weapon);
                }

                pose.LiftTarget = target;
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogWarning(
                    "[Y4NGZWeapons.TP] native chainsaw lift failed safely: " +
                    exception.Message);
            }
        }

        /// <summary>
        /// One creature, player or damageable contact of the chainsaw holder (#765 W9-E), on every
        /// peer, from the host's contact event: <paramref name="kindScale"/> is the contact kind's
        /// pose scale (<see cref="ChainsawContactRules.ContactPoseKindScale"/>), merged into a held
        /// pose's (<see cref="ChainsawContactRules.ContactPoseMergeScale"/>), and
        /// <paramref name="cutIntervalSeconds"/> the server's interval that sizes the hold
        /// (<see cref="ChainsawContactRules.IsContactPoseHeld"/>). Recorded per player like the
        /// lift; same gates as <see cref="OnNativeContinuousState"/>.
        /// </summary>
        internal static void OnNativeChainsawContact(
            Y4NGZWeaponBase weapon,
            PlayerControllerB player,
            float kindScale,
            float cutIntervalSeconds)
        {
            try
            {
                if (weapon == null || player == null || !(kindScale > 0f) ||
                    ProfileFor(weapon) != ChainsawProfile ||
                    !ShouldPresentPlayer(player, ChainsawProfile))
                    return;

                ChainsawPoseState pose = ChainsawPoseFor(player, weapon);
                float now = UnityEngine.Time.time;
                bool held = ChainsawContactRules.IsContactPoseHeld(now, pose.ContactAt, pose.ContactInterval);
                pose.ContactScale = ChainsawContactRules.ContactPoseMergeScale(pose.ContactScale, held, kindScale);
                pose.ContactAt = now;
                pose.ContactInterval = cutIntervalSeconds;
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogWarning(
                    "[Y4NGZWeapons.TP] native chainsaw contact failed safely: " +
                    exception.Message);
            }
        }

        /// <summary>
        /// The chainsaw holder's contact ends without a last event (#765 W9-E): a round cancel, a
        /// lost holder or a destroyed driver, on every peer, from the saw's presentation. The hold
        /// ends now (<see cref="ChainsawPoseState.ContactAt"/> -1), so the envelope eases out as it
        /// does after a last contact instead of staying pitched for the rest of the hold; the lift
        /// is left alone. Only this player's record for this saw changes, and none is created.
        /// </summary>
        internal static void ReleaseChainsawContact(Component weapon, PlayerControllerB player)
        {
            if (weapon == null || player == null)
                return;

            if (ChainsawPoses.TryGetValue(player, out ChainsawPoseState pose) && pose.Weapon == weapon)
                pose.ContactAt = -1f;
        }

        /// <summary>Whether <paramref name="player"/> holds <paramref name="weapon"/> the way
        /// <see cref="TickThirdPersonPlayer"/> keeps a chainsaw pose record for it (#765 W9-B):
        /// controlled, alive and with the saw as the held item, for a caller that already passed
        /// <see cref="ShouldPresentPlayer"/>. A record started for anyone else is dropped on that
        /// player's next tick.</summary>
        private static bool IsChainsawPoseHolder(PlayerControllerB player, Y4NGZWeaponBase weapon) =>
            player.isPlayerControlled && !player.isPlayerDead && player.currentlyHeldObjectServer == weapon;

        /// <summary>This player's chainsaw pose record, created on first use and started over
        /// for a different saw (#765 W9-B/E).</summary>
        private static ChainsawPoseState ChainsawPoseFor(PlayerControllerB player, Component weapon)
        {
            if (!ChainsawPoses.TryGetValue(player, out ChainsawPoseState pose))
            {
                pose = new ChainsawPoseState();
                ChainsawPoses[player] = pose;
                pose.Reset(weapon);
            }
            else if (pose.Weapon != weapon)
            {
                pose.Reset(weapon);
            }

            return pose;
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

        internal static void OnEndOfGame()
        {
            StopAll(InteractionAnimationStopReason.Requested);
        }

        internal static void OnDisconnected()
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
            string[] knownIds = new string[Profiles.Length + ThrowableProfiles.Length + ExternalProfiles.Count];
            for (int i = 0; i < Profiles.Length; i++)
                knownIds[i] = Profiles[i].ConfigId;
            for (int i = 0; i < ThrowableProfiles.Length; i++)
                knownIds[Profiles.Length + i] = ThrowableProfiles[i].ConfigId;
            for (int i = 0; i < ExternalProfiles.Count; i++)
                knownIds[Profiles.Length + ThrowableProfiles.Length + i] = ExternalProfiles[i].ConfigId;
            Plugin.Log?.LogMessage(
                "[Y4NGZWeapons.TP] build knows " + knownIds.Length + " third-person profiles: " +
                string.Join(", ", knownIds) + ".");

            foreach (TpWeaponProfile profile in Profiles)
                PreloadProfile(profile);
            foreach (TpWeaponProfile profile in ThrowableProfiles)
                PreloadProfile(profile);
            for (int i = 0; i < ExternalProfiles.Count; i++)
                PreloadProfile(ExternalProfiles[i]);
        }

        private static void PreloadProfile(TpWeaponProfile profile)
        {
            if (!EnsurePackRegistered(profile))
                return;

            if (LCInteractionAnimationAPI.TryPreloadInteractionAssets(
                    profile.PackId,
                    profile.InteractionId,
                    out string reason))
            {
                profile.PreloadFailureLogged = false;
                return;
            }

            if (!profile.PreloadFailureLogged)
            {
                profile.PreloadFailureLogged = true;
                Plugin.Log?.LogWarning(
                    $"[Y4NGZWeapons.TP] {profile.ConfigId} preload rejected: {reason}");
            }
        }

        internal static void OnWorldEquip(PlayerControllerB player, GrabbableObject item)
        {
            if (player == null || !player.isPlayerControlled || player.isPlayerDead)
                return;
            TpWeaponProfile profile = ProfileFor(item);
            if (profile != null && ShouldPresentPlayer(player, profile) &&
                WeaponLandmarkCatalog.ById(profile.ConfigId)?.CanSeatThirdPersonCarrier == true)
                ThirdPersonEquip.Begin(item, player);
        }

        private static void TickThirdPersonPlayer(PlayerControllerB player)
        {
            ResolveHeldProfile(
                player,
                out Component heldWeapon,
                out TpWeaponProfile heldProfile);
            // Before the local player's early return below: an external weapon's self view (#543
            // P12) needs the equip edge a remote observer's session start would count.
            if (IsLocalPlayer(player))
            {
                TrackLocalSelfViewEquip(
                    TracksLocalSelfViewClock(heldProfile) ? heldWeapon as GrabbableObject : null);
            }
            ReportLocalThirdPersonMode(player, heldProfile);
            bool eligible =
                player.isPlayerControlled &&
                !player.isPlayerDead &&
                heldWeapon != null &&
                heldProfile != null &&
                ShouldPresentPlayer(player, heldProfile);
            if (eligible && !HasContinuousState(heldProfile))
                ContinuousStates.Remove(player);
            // A chainsaw pose lives only while its player is presented holding that saw (#765 W9-B/E).
            if (ChainsawPoses.Count > 0 &&
                ChainsawPoses.TryGetValue(player, out ChainsawPoseState chainsawPose) &&
                (!eligible || chainsawPose.Weapon != heldWeapon))
                ChainsawPoses.Remove(player);

            if (Sessions.TryGetValue(player, out RemoteSession session))
            {
                bool stillActive =
                    session.Handle.IsValid &&
                    LCInteractionAnimationAPI.IsInteractionActive(session.Handle);
                bool isSuspended =
                    !stillActive && session.Handle.IsValid &&
                    LCInteractionAnimationAPI.TryGetInteractionInfo(session.Handle, out InteractionAnimationSessionInfo tpInfo) &&
                    tpInfo.IsSuspended;
                bool stillMatches =
                    eligible &&
                    session.Player == player &&
                    session.Weapon == heldWeapon &&
                    session.Profile == heldProfile;

                if (stillMatches && isSuspended)
                {
                    GrabbableObject current = player.currentlyHeldObjectServer;
                    if (ForeignBodyOwnership.IsCurrentItem(player, current) && !current.isHeldByEnemy)
                        SuppressWorldVisuals(player, current, waitForCalibration: true);
                    return;
                }

                // A foreign owner took the body (#660): stop now, exactly as the stow does, and
                // re-acquire after it leaves. An Interactions auto-stop (special interact, ladder)
                // that beat this tick lands here as the inactive case.
                if (stillMatches && ForeignBodyOwnership.TryGetOwner(player, out string ownerReason))
                {
                    StopForForeignOwner(player, ownerReason);
                    ForeignBodyOwnership.LogYield(
                        ForeignBodyOwnership.KindThirdPerson,
                        ownerReason,
                        stillActive ? "tick" : "interactions-autostop",
                        player);
                    return;
                }

                if (stillActive && stillMatches)
                {
                    TickSuppressedWorldVisualsForActiveSession(player, session);
                    UpdateRestPose(session);
                    TickChainsawPose(session);
                    EnsureTpOnBeforeRenderHook();
                    return;
                }

                if (stillActive || isSuspended)
                {
                    if (stillActive)
                    {
                        if (!string.IsNullOrWhiteSpace(session.Profile.ContinuousFiringBool))
                        {
                            LCInteractionAnimationAPI.TrySetInteractionBool(
                                session.Handle,
                                session.Profile.ContinuousFiringBool,
                                false);
                        }
                        if (!string.IsNullOrWhiteSpace(session.Profile.LoweredBool))
                        {
                            LCInteractionAnimationAPI.TrySetInteractionBool(
                                session.Handle,
                                session.Profile.LoweredBool,
                                false);
                        }
                        LCInteractionAnimationAPI.TrySetInteractionBool(
                            session.Handle,
                            session.Profile.ActiveBool,
                            false);
                    }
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
                GrabbableObject currentHeld = player.currentlyHeldObjectServer;
                if (player.performingEmote &&
                    currentHeld != null &&
                    !currentHeld.isPocketed &&
                    currentHeld.playerHeldBy == player &&
                    heldProfile != null)
                {
                    SuppressWorldVisuals(player, currentHeld, waitForCalibration: false);
                }
                else if (SuppressedWorldVisuals.ContainsKey(player))
                {
                    ReleaseWorldVisualSuppression(player, restoreMeshes: true);
                }

                // A yield's settle (#660) outlives a hold with no weapon in it, so a weapon brought
                // back inside the owner's exit still waits for it. Dropped once settled, or for a
                // player who died or stopped being controlled.
                if (ForeignYields.ContainsKey(player) &&
                    (player.isPlayerDead ||
                     !player.isPlayerControlled ||
                     ForeignOwnerAllowsStart(player)))
                {
                    ForeignYields.Remove(player);
                }
                return;
            }

            if (!ForeignOwnerAllowsStart(player))
            {
                TickForeignYieldWorldVisualSuppression(player);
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

            if (ForeignBodyOwnership.ExternalBodyClaimProbe == null)
            {
                ForeignBodyOwnership.ExternalBodyClaimProbe = static p =>
                    LCInteractionAnimationAPI.IsPlayerBodyClaimed(p, out string owner)
                        ? "interactions-claim:" + owner
                        : null;
            }

            var request = new InteractionAnimationRequest
            {
                Player = player,
                PackId = heldProfile.PackId,
                InteractionId = heldProfile.InteractionId,
                ConflictPolicy = InteractionAnimationConflictPolicy.PreemptByPriority,
                Priority = InteractionAnimationPriority.HeldItem,
                SuspendWhenPreempted = true,
                ResumeSettleSeconds = 0.35f,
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
            if (!string.IsNullOrWhiteSpace(heldProfile.LoweredBool))
            {
                LCInteractionAnimationAPI.TrySetInteractionBool(
                    handle,
                    heldProfile.LoweredBool,
                    false);
            }
            // An equip is activity: a fresh session starts raised and idles from here. Lowered is
            // written false explicitly rather than trusting the controller's default, so a re-equip
            // can never start lowered and the visual carrier never calibrates against the rest pose.
            // A pack without the bool rejects the set silently.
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
            // solve, and WeaponLandmarks.Revolver now exists, declaring its right palm seat, hand.R
            // as the carrier and the authored world scale.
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
            //
            // The RPG-7 joins from its first build (#531) so its pack is never accepted against the
            // ordinary held-item hierarchy; WeaponLandmarks.Rpg7 carries the grips, muzzle and
            // bounds R1 measured on BA_RPG7_World. The Chainsaw joins on the same terms (#531);
            // WeaponLandmarks.Chainsaw carries the palm seats C1 measured on BA_Chainsaw_World. An
            // externally registered weapon joins from its first build (#543); the landmark row it
            // registers carries its palm seats and true-size scale. The Fire Axe was missing (its
            // remote model was never hand-seated) and the Crowbar rides hand.R through the one-hand
            // seat (`OneHandedCarry`); the Machete and the Revolver ride hand.R the same way.
            if (heldProfile == Kar98KProfile ||
                heldProfile == MX16A4Profile ||
                heldProfile == X18Profile ||
                heldProfile == Rpg7Profile ||
                heldProfile == ChainsawProfile ||
                heldProfile == HeavyShotgunProfile ||
                heldProfile == RevolverProfile ||
                heldProfile == FlamethrowerProfile ||
                heldProfile == FireAxeProfile ||
                heldProfile == CrowbarProfile ||
                heldProfile == MacheteProfile ||
                heldProfile == ExtinguisherProfile ||
                heldProfile == GrenadeLauncherProfile ||
                heldProfile == NetGunProfile ||
                heldProfile == RiotShieldProfile ||
                IsExternalProfile(heldProfile))
            {
                bool fastCalibrate = ForeignYields.ContainsKey(player) ||
                    (SuppressedWorldVisuals.TryGetValue(player, out WorldVisualSuppression pendingSup) &&
                     pendingSup.WaitingForCarrierCalibration);
                PlayerControllerB capturedPlayer = player;
                GrabbableObject capturedItem = player.currentlyHeldObjectServer;
                session.VisualCarrier = WeaponThirdPersonVisualCarrier.Attach(
                    capturedItem,
                    player,
                    WeaponLandmarkCatalog.ById(heldProfile.ConfigId),
                    immediateCalibration: fastCalibrate,
                    onCalibrated: () =>
                    {
                        if (ForeignBodyOwnership.IsCurrentItem(capturedPlayer, capturedItem) &&
                            Sessions.TryGetValue(capturedPlayer, out RemoteSession current) && current == session)
                            ReleaseWorldVisualSuppression(capturedPlayer, restoreMeshes: true);
                    });
                if (session.VisualCarrier == null || session.VisualCarrier.IsCalibrated)
                    ReleaseWorldVisualSuppression(player, restoreMeshes: true);
            }
            else
            {
                ReleaseWorldVisualSuppression(player, restoreMeshes: true);
            }
            Sessions[player] = session;
            EnsureTpOnBeforeRenderHook();
            NextStartAttempt.Remove(player);
            if (ForeignYields.TryGetValue(player, out ForeignYield foreignYield))
            {
                ForeignYields.Remove(player);
                ForeignBodyOwnership.LogReacquire(
                    ForeignBodyOwnership.KindThirdPerson,
                    foreignYield.Reason,
                    player);
            }

            if (HasContinuousState(heldProfile) &&
                ContinuousStates.TryGetValue(
                    player,
                    out ReplicatedContinuousState replicated) &&
                replicated.Weapon == heldWeapon)
            {
                ApplyContinuousState(session, replicated.Firing, replicated.Reloading);
            }

            // A chainsaw pose recorded before this session (#765 W9-B/E): a late join, an equip,
            // a re-acquire after a foreign owner. Its parameters and the carrier's pitch at once.
            TickChainsawPose(session);
        }

        /// <summary>
        /// Starts a throwable's pack (<see cref="ThrowableProfiles"/>) on the player's world body in
        /// its Hold (#675 W8-T). The caller stowed the held item first, which freed the body lease.
        /// False with the reason when no profile matches, the manifest is not shipped, registration
        /// fails or the body is busy; the caller then plays vanilla PullGrenadePin.
        /// </summary>
        internal static bool TryStartThrowable(
            PlayerControllerB player,
            string throwableId,
            out InteractionAnimationHandle handle,
            out string reason)
        {
            handle = InteractionAnimationHandle.Empty;
            TpWeaponProfile profile = ThrowableProfileFor(throwableId);
            if (profile == null || player == null)
            {
                reason = profile == null ? "no third-person profile for '" + throwableId + "'" : "no player";
                return false;
            }
            if (!EnsurePackRegistered(profile))
            {
                reason = profile.ManifestFileName + " is not registered";
                return false;
            }

            var request = new InteractionAnimationRequest
            {
                Player = player,
                PackId = profile.PackId,
                InteractionId = profile.InteractionId,
                ConflictPolicy = InteractionAnimationConflictPolicy.PreemptByPriority,
                Priority = InteractionAnimationPriority.AbilityAction,
            };
            if (!LCInteractionAnimationAPI.TryStartInteraction(request, out handle, out reason))
            {
                handle = InteractionAnimationHandle.Empty;
                return false;
            }

            LCInteractionAnimationAPI.TrySetInteractionBool(handle, profile.ActiveBool, true);
            reason = null;
            return true;
        }

        /// <summary>The release: the throwable pack's Throw trigger.</summary>
        internal static bool FireThrowableRelease(InteractionAnimationHandle handle, string throwableId)
        {
            TpWeaponProfile profile = ThrowableProfileFor(throwableId);
            return profile != null &&
                LCInteractionAnimationAPI.TryFireInteractionTrigger(handle, profile.FireTrigger);
        }

        /// <summary>Ends a throwable pack session; the library ramps its layer out. A dead or empty
        /// handle is a no-op.</summary>
        internal static void StopThrowable(InteractionAnimationHandle handle, string throwableId, bool natural)
        {
            if (!LCInteractionAnimationAPI.IsInteractionActive(handle))
                return;
            TpWeaponProfile profile = ThrowableProfileFor(throwableId);
            if (profile != null)
                LCInteractionAnimationAPI.TrySetInteractionBool(handle, profile.ActiveBool, false);
            LCInteractionAnimationAPI.TryStopInteraction(
                handle,
                natural ? InteractionAnimationStopReason.NaturalEnd : InteractionAnimationStopReason.Interrupted);
        }

        private static TpWeaponProfile ThrowableProfileFor(string throwableId)
        {
            foreach (TpWeaponProfile profile in ThrowableProfiles)
            {
                if (string.Equals(profile.ConfigId, throwableId, StringComparison.Ordinal))
                    return profile;
            }
            return null;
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
            ReleaseWorldVisualSuppression(player, restoreMeshes: false);
            if (!TryStopSessionNow(player))
                return;

            ContinuousStates.Remove(player);
            ChainsawPoses.Remove(player);
        }

        /// <summary>
        /// Ends this player's third-person session at once because a foreign owner
        /// (<see cref="ForeignBodyOwnership"/>, #660) is taking the body, and marks the player for
        /// re-acquire. Same immediate stop as the stow, for the same reason: the owner writes the
        /// body animator in the same frame. The replicated continuous state is kept, because the
        /// weapon is still in the hand and the re-acquired session replays it. Returns false when
        /// the player had no session.
        /// </summary>
        internal static bool StopForForeignOwner(PlayerControllerB player, string reason)
        {
            bool stopped = TryStopSessionNow(player);
            if (player != null)
            {
                GrabbableObject held = player.currentlyHeldObjectServer;
                if (held != null &&
                    !held.isPocketed &&
                    held.playerHeldBy == player)
                {
                    ResolveHeldProfile(player, out _, out TpWeaponProfile heldProfile);
                    if (heldProfile != null)
                    {
                        SuppressWorldVisuals(player, held, ShouldPresentPlayer(player, heldProfile));
                    }
                }
            }

            if (!stopped)
                return false;

            MarkForeignYield(player, reason);
            return true;
        }

        private static bool TryStopSessionNow(PlayerControllerB player)
        {
            if (player == null || !Sessions.TryGetValue(player, out RemoteSession session))
                return false;

            if (session.Handle.IsValid)
            {
                LCInteractionAnimationAPI.TryStopInteraction(
                    session.Handle,
                    InteractionAnimationStopReason.Interrupted);
            }

            session.VisualCarrier?.Release();
            Sessions.Remove(player);
            NextStartAttempt.Remove(player);
            return true;
        }

        /// <summary>A yield is not a failed start: it disarms the retry throttle rather than
        /// arming it, so the re-acquire waits only for the settle.</summary>
        private static void MarkForeignYield(PlayerControllerB player, string reason)
        {
            if (!ForeignYields.TryGetValue(player, out ForeignYield foreignYield))
            {
                foreignYield = new ForeignYield();
                ForeignYields[player] = foreignYield;
            }

            foreignYield.Observe(reason, player.performingEmote);
            NextStartAttempt.Remove(player);
        }

        /// <summary>
        /// The start gate for a foreign body owner (#660). While one holds the body nothing starts,
        /// and the refusal returns before the 0.5 s retry throttle is armed, so it never counts as
        /// a failed start. After a yield the owner must stay gone for
        /// <see cref="ForeignBodyOwnership.ForeignOwnerSettleSeconds"/> and the body's base layer
        /// must be out of transition before the normal start path runs.
        /// </summary>
        private static bool ForeignOwnerAllowsStart(PlayerControllerB player)
        {
            ForeignYields.TryGetValue(player, out ForeignYield foreignYield);
            if (ForeignBodyOwnership.TryGetOwner(player, out string reason))
            {
                if (foreignYield == null)
                {
                    MarkForeignYield(player, reason);
                    ForeignBodyOwnership.LogYield(
                        ForeignBodyOwnership.KindThirdPerson, reason, "start", player);
                }
                else
                {
                    foreignYield.Observe(reason, player.performingEmote);
                }

                return false;
            }

            if (foreignYield == null)
                return true;

            bool settled = foreignYield.Settled(UnityEngine.Time.unscaledTime, out bool clearEmote);
            if (clearEmote)
                OnEmoteEndedForThirdPerson(player);
            if (!settled)
                return false;

            Animator body = player.playerBodyAnimator;
            return body == null || !body.IsInTransition(0);
        }

        private static void OnEmoteEndedForThirdPerson(PlayerControllerB player)
        {
            if (player == null)
                return;

            Animator body = player.playerBodyAnimator;
            if (body != null)
            {
                try
                {
                    if (body.GetInteger("emoteNumber") != 0)
                        body.SetInteger("emoteNumber", 0);
                }
                catch
                {
                }
            }

            // TooManyEmotes resets all ItemSlots' parentObject back to localItemHolder on emote stop
            // even when viewing the local body in DebugThirdPerson (or on remote slots). Restore
            // serverItemHolder when the world body owns presentation.
            GrabbableObject held = player.currentlyHeldObjectServer;
            if (held != null &&
                !held.isPocketed &&
                player.serverItemHolder != null &&
                held.parentObject == player.localItemHolder &&
                (IsRemotePlayer(player) || ArmVisibilityOwner.IsDebugThirdPersonActive()))
            {
                held.parentObject = player.serverItemHolder;
            }
        }

        internal static bool IsSuppressingWorldVisualsFor(PlayerControllerB player, GrabbableObject item)
        {
            if (player == null || item == null || item.isPocketed)
                return false;

            if (!SuppressedWorldVisuals.TryGetValue(player, out WorldVisualSuppression sup))
                return false;

            if (sup.Item != item || !ForeignBodyOwnership.IsCurrentItem(player, item) || item.isHeldByEnemy)
                return false;

            if (ForeignBodyOwnership.TryGetOwner(player, out _))
            {
                return true;
            }

            if (sup.WaitingForCarrierCalibration)
            {
                if (sup.CalibrationDeadlineUnscaledTime > 0f &&
                    UnityEngine.Time.unscaledTime >= sup.CalibrationDeadlineUnscaledTime)
                {
                    return false;
                }
                return true;
            }

            return false;
        }

        private static void SuppressWorldVisuals(
            PlayerControllerB player,
            GrabbableObject item,
            bool waitForCalibration)
        {
            if (player == null || item == null || item.isPocketed)
                return;

            if (!SuppressedWorldVisuals.TryGetValue(player, out WorldVisualSuppression sup))
            {
                sup = new WorldVisualSuppression();
                SuppressedWorldVisuals[player] = sup;
            }

            if (sup.Item != item || sup.Renderers == null || sup.Renderers.Length == 0)
            {
                sup.Item = item;
                sup.Renderers = WeaponVisuals.GetVisualRenderers(item.gameObject);
                sup.WaitingForCarrierCalibration = false;
                sup.CalibrationDeadlineUnscaledTime = -1f;
            }

            if (waitForCalibration)
            {
                sup.WaitingForCarrierCalibration = true;
                sup.CalibrationDeadlineUnscaledTime = -1f;
            }

            ApplyWorldVisualHidden(sup);
        }

        private static void ApplyWorldVisualHidden(WorldVisualSuppression sup)
        {
            if (sup?.Item == null)
                return;

            try
            {
                sup.Item.EnableItemMeshes(false);
            }
            catch
            {
            }

            Renderer[] renderers = sup.Renderers;
            if (renderers == null)
                return;

            for (int i = 0; i < renderers.Length; i++)
            {
                if (renderers[i] != null)
                    renderers[i].enabled = false;
            }
        }

        private static void TickForeignYieldWorldVisualSuppression(PlayerControllerB player)
        {
            if (player == null)
                return;

            GrabbableObject held = player.currentlyHeldObjectServer;
            if (!ForeignBodyOwnership.IsCurrentItem(player, held))
            {
                if (SuppressedWorldVisuals.ContainsKey(player))
                    ReleaseWorldVisualSuppression(player, restoreMeshes: false);
                return;
            }

            // Every full-body owner needs the hands free. A catch can set both enemy
            // and special-interact flags, and an explicit claim outranks both.
            if (ForeignBodyOwnership.TryGetOwner(player, out _))
            {
                // Only called for a player with an eligible third-person profile.
                SuppressWorldVisuals(player, held, waitForCalibration: true);
                return;
            }

            // An item can be replaced during the exit. Follow the live selection without
            // restarting the deadline on each change or showing an uncalibrated model.
            if (!ForeignYields.TryGetValue(player, out ForeignYield pending))
                return;
            float deadline = pending.ReadyAt + CalibrationSafetySeconds;
            if (UnityEngine.Time.unscaledTime >= deadline)
            {
                ReleaseWorldVisualSuppression(player, restoreMeshes: true);
                return;
            }
            SuppressWorldVisuals(player, held, waitForCalibration: true);
            SuppressedWorldVisuals[player].CalibrationDeadlineUnscaledTime = deadline;
        }

        private static void TickSuppressedWorldVisualsForActiveSession(
            PlayerControllerB player,
            RemoteSession session)
        {
            if (!SuppressedWorldVisuals.TryGetValue(player, out WorldVisualSuppression sup))
                return;

            if (!ForeignBodyOwnership.IsCurrentItem(player, sup.Item) || sup.Item.isHeldByEnemy)
            {
                ReleaseWorldVisualSuppression(player, restoreMeshes: true);
                return;
            }
            if (sup.CalibrationDeadlineUnscaledTime < 0f)
                sup.CalibrationDeadlineUnscaledTime = UnityEngine.Time.unscaledTime + CalibrationSafetySeconds;

            if (session.VisualCarrier == null ||
                session.VisualCarrier.IsCalibrated ||
                (sup.CalibrationDeadlineUnscaledTime > 0f &&
                 UnityEngine.Time.unscaledTime >= sup.CalibrationDeadlineUnscaledTime))
            {
                ReleaseWorldVisualSuppression(player, restoreMeshes: true);
                return;
            }

            ApplyWorldVisualHidden(sup);
        }

        private static void ReleaseWorldVisualSuppression(PlayerControllerB player, bool restoreMeshes)
        {
            if (player == null || !SuppressedWorldVisuals.TryGetValue(player, out WorldVisualSuppression sup))
                return;

            SuppressedWorldVisuals.Remove(player);
            if (!restoreMeshes || !ForeignBodyOwnership.CanRestoreWorldVisuals(player, sup.Item))
                return;
            if (WeaponFirstPersonAnimation.IsSuppressingWorldVisualsFor(player, sup.Item))
                return;

            try
            {
                sup.Item.EnableItemMeshes(true);
            }
            catch
            {
            }

            Renderer[] renderers = sup.Renderers;
            if (renderers != null)
            {
                bool hideRocketSeat = sup.Item is Y4NGZWeaponBase wb && wb.Magazine <= 0 && !wb.IsReloading;
                for (int i = 0; i < renderers.Length; i++)
                {
                    Renderer r = renderers[i];
                    if (r == null)
                        continue;
                    if (hideRocketSeat && IsDescendantOfRocketSeat(r.transform, sup.Item.transform))
                        continue;
                    r.enabled = true;
                }
            }
        }

        private static bool IsDescendantOfRocketSeat(Transform node, Transform stopAt)
        {
            Transform current = node;
            while (current != null && current != stopAt)
            {
                if (current.name.IndexOf("RocketSeat", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
                current = current.parent;
            }
            return false;
        }

        /// <summary>
        /// The chainsaw pose on one live session (#765 W9-B/E), every frame from the tick and once
        /// as the session starts: the player's record stepped (<see cref="StepChainsawPose"/>), the
        /// optional animator parameters written on change (<see cref="WriteChainsawPoseParameters"/>),
        /// and the carrier handed the lift and the contact pitch in degrees
        /// (<see cref="WeaponThirdPersonVisualCarrier.SetPitchPose"/>), which poses the world saw
        /// and the left arm in its own LateUpdate. No record for this saw is the zero pose. Any
        /// other profile returns at once.
        /// </summary>
        private static void TickChainsawPose(RemoteSession session)
        {
            if (session.Profile != ChainsawProfile)
                return;

            float liftDegrees = 0f;
            float contactPitchDegrees = 0f;
            bool contactHeld = false;
            if (ChainsawPoses.TryGetValue(session.Player, out ChainsawPoseState pose) &&
                pose.Weapon == session.Weapon)
            {
                StepChainsawPose(pose);
                liftDegrees = pose.LiftCurrent * ChainsawRules.WallLiftMaxDegrees;
                contactHeld = pose.ContactHeld;
                contactPitchDegrees =
                    ChainsawContactRules.ContactPosePitchDegrees * pose.ContactScale * pose.ContactEnvelope;
            }

            WriteChainsawPoseParameters(session, ChainsawRules.WallLiftFraction(liftDegrees), contactHeld);
            session.VisualCarrier?.SetPitchPose(liftDegrees, contactPitchDegrees);
        }

        /// <summary>
        /// One frame of a chainsaw pose record (#765 W9-B/E), at most once per frame: the lift eased
        /// toward its target as the first person's Idle lift is
        /// (<see cref="ChainsawRules.StepWallLift"/>, revving false), landing on 0 once it falls
        /// under <see cref="ChainsawLiftSnapDegrees"/> toward 0; the contact held while the next
        /// expected contact may still arrive (<see cref="ChainsawContactRules.IsContactPoseHeld"/>)
        /// and its envelope stepped on that (<see cref="ChainsawContactRules.StepBiteEnvelope"/>).
        /// </summary>
        private static void StepChainsawPose(ChainsawPoseState pose)
        {
            int frame = UnityEngine.Time.frameCount;
            if (pose.SteppedFrame == frame)
                return;
            pose.SteppedFrame = frame;

            float deltaTime = UnityEngine.Time.deltaTime;
            float maxDegrees = ChainsawRules.WallLiftMaxDegrees;
            float liftDegrees = ChainsawRules.StepWallLift(
                pose.LiftCurrent * maxDegrees, pose.LiftTarget * maxDegrees, deltaTime, revving: false);
            if (pose.LiftTarget <= 0f && liftDegrees < ChainsawLiftSnapDegrees)
                liftDegrees = 0f;
            pose.LiftCurrent = liftDegrees / maxDegrees;

            pose.ContactHeld = ChainsawContactRules.IsContactPoseHeld(
                UnityEngine.Time.time, pose.ContactAt, pose.ContactInterval);
            pose.ContactEnvelope = ChainsawContactRules.StepBiteEnvelope(pose.ContactEnvelope, deltaTime, pose.ContactHeld);
        }

        /// <summary>
        /// The chainsaw pose's optional animator parameters (#765 W9-B/E,
        /// <see cref="ChainsawRules.TpLiftFloat"/>, <see cref="ChainsawRules.TpContactBool"/>):
        /// the lift on a change over <see cref="ChainsawLiftParameterStep"/> or on reaching 0 or 1,
        /// the contact on change. A controller without them rejects the set, which is recorded as
        /// written all the same, so today's Chainsaw_TP costs nothing per frame.
        /// </summary>
        private static void WriteChainsawPoseParameters(RemoteSession session, float liftFraction, bool contactHeld)
        {
            float written = session.ChainsawLiftParameter;
            bool endpoint = liftFraction != written && (liftFraction <= 0f || liftFraction >= 1f);
            if (endpoint || Mathf.Abs(liftFraction - written) > ChainsawLiftParameterStep)
            {
                LCInteractionAnimationAPI.TrySetInteractionFloat(session.Handle, ChainsawRules.TpLiftFloat, liftFraction);
                session.ChainsawLiftParameter = liftFraction;
            }

            if (contactHeld != session.ChainsawContactParameter)
            {
                LCInteractionAnimationAPI.TrySetInteractionBool(session.Handle, ChainsawRules.TpContactBool, contactHeld);
                session.ChainsawContactParameter = contactHeld;
            }
        }

        private static void ApplyContinuousState(
            RemoteSession session,
            bool firing,
            bool reloading)
        {
            if (session == null ||
                !HasContinuousState(session.Profile) ||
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
                bool accepted = LCInteractionAnimationAPI.TrySetInteractionBool(
                    session.Handle,
                    session.Profile.ContinuousFiringBool,
                    firing);
                if (accepted && firing && session.Profile == FlamethrowerProfile)
                    InterruptIdleLower(session, null);
                session.ContinuousFiring = firing;
            }

            if (reloading && !session.Reloading)
            {
                FireArmsTrigger(session, session.Profile.ReloadTrigger, "reload");
            }
            session.Reloading = reloading;
        }

        private static void FireArmsTrigger(RemoteSession session, string triggerName, string action)
        {
            if (LCInteractionAnimationAPI.TryFireInteractionTrigger(session.Handle, triggerName))
            {
                if (session.Profile == FlamethrowerProfile)
                    InterruptIdleLower(session, triggerName);
                return;
            }

            if (session.ArmsTriggerRejectionLogged)
                return;
            session.ArmsTriggerRejectionLogged = true;

            Plugin.Log?.LogWarning(
                $"[Y4NGZWeapons.TP] arms trigger rejected: {session.Profile.ConfigId} {triggerName} " +
                $"({action}); session inactive or trigger missing");
        }

        /// <summary>
        /// True for a profile whose fire is a replicated STATE rather than an edge: the flame
        /// thrower's stream and the chainsaw's revving (#531). Exactly the profiles that name a
        /// <see cref="TpWeaponProfile.ContinuousFiringBool"/>, so the per-player state table, its
        /// replay on session start and <see cref="ApplyContinuousState"/> serve both without a
        /// second list to keep in step.
        /// </summary>
        private static bool HasContinuousState(TpWeaponProfile profile)
        {
            return profile != null && !string.IsNullOrWhiteSpace(profile.ContinuousFiringBool);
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

            // A profile may still carry no trigger for an action (the Flamethrower drives its fire
            // with a Firing bool, not a Fire trigger), and firing an unnamed trigger would be a
            // silent no-op at best. The action above still counted as activity.
            if (string.IsNullOrWhiteSpace(trigger))
                return false;
            TpWeaponProfile profile = session.Profile;
            if (LCInteractionAnimationAPI.TryFireInteractionTrigger(session.Handle, trigger))
            {
                InterruptIdleLower(session, trigger);
                // An acceptance ends a rejection episode, so a working pack whose session was not
                // live yet reports its next rejection too. Guarded on Count: no hashing while empty.
                if (profile != null && profile.RejectedTriggersLogged.Count > 0)
                    profile.RejectedTriggersLogged.Remove(trigger);
                return true;
            }

            // A pack built before this trigger existed (the RPG-7's until its V1 bundle ships,
            // #531) rejects it on every action: one debug line per profile and trigger, then quiet
            // until the controller accepts that trigger.
            if (profile != null && profile.RejectedTriggersLogged.Add(trigger))
                Plugin.Log?.LogDebug(
                    $"[Y4NGZWeapons.TP] {profile.ConfigId} third-person controller rejected trigger " +
                    $"'{trigger}' (its pack lacks it, or the session is not live); further rejections " +
                    "are not logged until it is accepted.");
            return false;
        }

        // Hold -> Rest is a non-interruptible blend on these controllers.
        // An accepted action can wait nearly half a second while the model
        // already moves. Redirect only lowering and fully lowered poses.
        private static void InterruptIdleLower(RemoteSession session, string trigger)
        {
            string id = session.Profile?.ConfigId;
            string layerName = id == WeaponCatalog.Kar98KId ? "Kar98KThirdPerson" :
                id == WeaponCatalog.MX16A4Id ? "MX16A4ThirdPerson" :
                id == WeaponCatalog.X18Id ? "X18ThirdPerson" :
                id == WeaponCatalog.GrenadeLauncherId ? "GrenadeLauncherThirdPerson" :
                id == WeaponCatalog.FlameThrowerId ? "FlamethrowerThirdPerson" : null;
            if (layerName == null || session.Player == null)
                return;

            Animator body = session.Player.playerBodyAnimator;
            int layer = body != null ? body.GetLayerIndex(layerName) : -1;
            if (layer < 0)
                return;

            int current = body.GetCurrentAnimatorStateInfo(layer).shortNameHash;
            int rest = Animator.StringToHash("Rest");
            bool idle = body.IsInTransition(layer)
                ? current == Animator.StringToHash("Hold") && body.GetNextAnimatorStateInfo(layer).shortNameHash == rest
                : current == rest;
            if (!idle)
                return;

            // The stream enters Fire via a persistent bool. Only discrete
            // actions have a trigger to consume on this redirect.
            string action = trigger == null ? "Fire" : trigger.Substring(trigger.LastIndexOf('_') + 1);
            int state = Animator.StringToHash(layerName + "." + action);
            if (!body.HasState(layer, state))
                return;

            if (trigger != null)
                body.ResetTrigger(trigger);
            body.CrossFadeInFixedTime(state, 0.04f, layer, 0f);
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

        /// <summary>The idle time before a third-person weapon lowers to its rest pose (#474). An
        /// external weapon's self view (#543 P12) uses it too.</summary>
        internal static float RestDelaySeconds() => ThirdPersonRestPose.DefaultDelaySeconds;

        /// <summary>
        /// Read the local owner's self-view weapon clock (#543 P12) for <paramref name="weapon"/>: the
        /// activity before the last, the last activity (the equip or the last shot) and the last
        /// shot, on <c>Time.time</c>; negative infinity where there was none since the equip.
        /// </summary>
        /// <returns>False when the clock does not belong to <paramref name="weapon"/> (not the
        /// local player's held self-view weapon, or its equip has not been seen yet).</returns>
        internal static bool TryReadLocalSelfViewClock(
            GrabbableObject weapon,
            out float previousActivity,
            out float lastActivity,
            out float lastFire)
        {
            if (weapon == null || SelfViewClock.Weapon != weapon)
            {
                previousActivity = float.NegativeInfinity;
                lastActivity = float.NegativeInfinity;
                lastFire = float.NegativeInfinity;
                return false;
            }

            previousActivity = SelfViewClock.PreviousActivity;
            lastActivity = SelfViewClock.LastActivity;
            lastFire = SelfViewClock.LastFire;
            return true;
        }

        /// <summary>Restart the self-view clock when the local player equips a different
        /// self-view weapon (the remote session start); forget it when they hold none.</summary>
        private static void TrackLocalSelfViewEquip(GrabbableObject selfViewWeapon)
        {
            if (selfViewWeapon == null)
            {
                SelfViewClock.Weapon = null;
                return;
            }
            if (SelfViewClock.Weapon == selfViewWeapon)
                return;

            float now = UnityEngine.Time.time;
            SelfViewClock.Weapon = selfViewWeapon;
            SelfViewClock.EquippedAt = now;
            SelfViewClock.LastActivity = now;
            SelfViewClock.PreviousActivity = float.NegativeInfinity;
            SelfViewClock.LastFire = float.NegativeInfinity;
        }

        /// <summary>A local shot of a self-view weapon: activity and a Fire edge on the self-view clock, as a
        /// remote session's <see cref="MarkActivity"/> and Fire trigger count it.</summary>
        private static void MarkLocalSelfViewShot(GrabbableObject weapon)
        {
            if (weapon == null || SelfViewClock.Weapon != weapon)
                return;

            float now = UnityEngine.Time.time;
            SelfViewClock.PreviousActivity = SelfViewClock.LastActivity;
            SelfViewClock.LastActivity = now;
            SelfViewClock.LastFire = now;
        }

        private static bool IsPlayerActivelyMoving(RemoteSession session)
        {
            PlayerControllerB player = session?.Player;
            if (player == null)
                return false;

            if (player.isSprinting || player.isWalking)
                return true;

            Animator body = player.playerBodyAnimator;
            if (body != null)
            {
                try
                {
                    if (body.GetBool("Walking"))
                        return true;
                }
                catch
                {
                }
            }

            float now = UnityEngine.Time.time;
            Vector3 currentPos = player.transform.position;
            if (session.LastSampledPositionTime < 0f)
            {
                session.LastSampledPosition = currentPos;
                session.LastSampledPositionTime = now;
                return false;
            }

            float dt = now - session.LastSampledPositionTime;
            if (dt < 0.005f)
                return false;

            float dist = Vector3.Distance(currentPos, session.LastSampledPosition);
            session.LastSampledPosition = currentPos;
            session.LastSampledPositionTime = now;

            if (dt > 0.5f || dist > 2.0f)
                return false;

            return (dist / dt) > 0.35f;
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

            // Suppress Scavenger-tuned chest tuck (-40 deg, 1.75 cm clearance) on custom replacement
            // suits whose broader human/animatronic chests would clip into the lowered rifle.
            if (ExternalPlayerModelSyncBridge.HasActiveBodyReplacement(session.Player))
            {
                if (session.RestPose.Lowered)
                    MarkActivity(session);
                return;
            }

            if (IsPlayerActivelyMoving(session))
                MarkActivity(session);

            float delay = RestDelaySeconds();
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
            for (int i = 0; i < ExternalProfiles.Count; i++)
            {
                if (string.Equals(ExternalProfiles[i].ConfigId, configId, StringComparison.Ordinal))
                    return ExternalProfiles[i];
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
        /// Y4NGZDebugTools' own toggle (<see cref="ArmVisibilityOwner.IsDebugThirdPersonActive"/>) is
        /// the only signal used, because measuring the camera cannot work: its orbit exists only from
        /// the LateUpdate postfix through rendering, and its Update prefix restores vanilla's
        /// first-person pose for game logic, so a camera sample taken during Update always reads
        /// first person. Sampling at end of frame instead is not an option either — an extra
        /// LateUpdate postfix perturbs the Harmony ordering that the debug tool depends on to write
        /// the orbit last, which breaks its middle-mouse rotation (observed 2026-07-31).
        /// </summary>
        internal static bool ShouldUseLocalThirdPerson(
            PlayerControllerB player,
            string configId)
        {
            // THIS LIST IS A DUPLICATE OF <see cref="IsNativeThirdPersonProfile"/> EXPRESSED IN
            // CONFIG IDS, AND THE DUPLICATION HAS NOW COST A LIVE VERDICT (2026-08-07, #68/#69).
            //
            // Adding the Revolver and the Flamethrower to that method alone was not enough: this
            // filter still refused them, and because it returned BEFORE the debug-tools probe ran,
            // it also stopped that probe from ever running. The symptom was diagnostic poison —
            // Lawson's 14:55 log had NO `debug-tools third-person toggle resolved` line at all,
            // which reads like the toggle itself broke, when in fact no held weapon had ever got
            // far enough to look for it.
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
                string.Equals(configId, WeaponCatalog.Rpg7Id, StringComparison.Ordinal) ||
                string.Equals(configId, WeaponCatalog.ChainsawId, StringComparison.Ordinal) ||
                string.Equals(configId, WeaponCatalog.FireAxeId, StringComparison.Ordinal) ||
                string.Equals(configId, WeaponCatalog.CrowbarId, StringComparison.Ordinal) ||
                string.Equals(configId, WeaponCatalog.MacheteId, StringComparison.Ordinal) ||
                string.Equals(configId, WeaponCatalog.ExtinguisherId, StringComparison.Ordinal) ||
                string.Equals(configId, WeaponCatalog.GrenadeLauncherId, StringComparison.Ordinal) ||
                string.Equals(configId, WeaponCatalog.NetGunId, StringComparison.Ordinal) ||
                string.Equals(configId, WeaponCatalog.RiotShieldId, StringComparison.Ordinal) ||
                string.Equals(configId, WeaponCatalog.MX16A4Id, StringComparison.Ordinal) ||
                string.Equals(configId, WeaponCatalog.RevolverId, StringComparison.Ordinal) ||
                string.Equals(configId, WeaponCatalog.FlameThrowerId, StringComparison.Ordinal) ||
                IsExternalConfigId(configId);
            if (!supportedNativeWeapon ||
                !IsLocalPlayer(player) ||
                player.isPlayerDead)
            {
                return false;
            }

            return ArmVisibilityOwner.IsDebugThirdPersonActive();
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
                   profile == Rpg7Profile ||
                   profile == ChainsawProfile ||
                   profile == FireAxeProfile ||
                   profile == CrowbarProfile ||
                   profile == MacheteProfile ||
                   profile == ExtinguisherProfile ||
                   profile == GrenadeLauncherProfile ||
                   profile == NetGunProfile ||
                   profile == RiotShieldProfile ||
                   profile == MX16A4Profile ||
                   profile == RevolverProfile ||
                   profile == FlamethrowerProfile ||
                   IsExternalProfile(profile);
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

        internal static void TickPlayerLateUpdate(PlayerControllerB player)
        {
            if (player == null)
                return;

            if (SuppressedWorldVisuals.TryGetValue(player, out WorldVisualSuppression sup))
            {
                if (IsSuppressingWorldVisualsFor(player, sup.Item))
                {
                    ApplyWorldVisualHidden(sup);
                }
                else
                {
                    ReleaseWorldVisualSuppression(player, restoreMeshes: true);
                }
            }

            if (!Sessions.TryGetValue(player, out RemoteSession session) ||
                session == null ||
                !session.Handle.IsValid ||
                !LCInteractionAnimationAPI.IsInteractionActive(session.Handle))
            {
                return;
            }

            if (!ExternalPlayerModelSyncBridge.HasActiveBodyReplacement(player))
                return;

            ApplyThirdPersonFingerPosesToMetarig(session, computeFinals: true);
            ExternalPlayerModelSyncBridge.SyncExternalAvatarFromVanillaBody(player);
        }

        private static void EnsureTpOnBeforeRenderHook()
        {
            if (TpOnBeforeRenderHooked)
                return;

            TpOnBeforeRenderHooked = true;
            Application.onBeforeRender += OnBeforeRenderEnforceThirdPersonFingers;
        }

        private static void OnBeforeRenderEnforceThirdPersonFingers()
        {
            if (Sessions.Count == 0)
                return;

            foreach (KeyValuePair<PlayerControllerB, RemoteSession> pair in Sessions)
            {
                PlayerControllerB player = pair.Key;
                RemoteSession session = pair.Value;
                if (player == null ||
                    session == null ||
                    !session.Handle.IsValid ||
                    !LCInteractionAnimationAPI.IsInteractionActive(session.Handle) ||
                    !ExternalPlayerModelSyncBridge.HasActiveBodyReplacement(player))
                {
                    continue;
                }

                ApplyThirdPersonFingerPosesToMetarig(session, computeFinals: false);
                ExternalPlayerModelSyncBridge.SyncExternalAvatarFromVanillaBody(player);
            }
        }

        private static void ApplyThirdPersonFingerPosesToMetarig(RemoteSession session, bool computeFinals)
        {
            PlayerControllerB player = session.Player;
            if (player == null || session.Profile == null)
                return;

            WeaponFirstPersonAnimation.FpWeaponProfile fpProfile =
                WeaponFirstPersonAnimation.GetLoadedFingerPoseProfile(session.Profile.ConfigId);
            if (fpProfile?.FingerPoses == null || fpProfile.FingerPoses.Length == 0)
                return;

            if (!session.TpFingerBindingsResolved)
            {
                session.TpFingerBindingsResolved = true;
                Transform bodyRoot = player.playerBodyAnimator != null
                    ? player.playerBodyAnimator.transform
                    : player.transform;
                Transform leftHand = bodyRoot.Find("spine/spine.001/spine.002/spine.003/shoulder.L/arm.L_upper/arm.L_lower/hand.L");
                Transform rightHand = bodyRoot.Find("spine/spine.001/spine.002/spine.003/shoulder.R/arm.R_upper/arm.R_lower/hand.R");
                var bindings = new List<(Transform, WeaponFirstPersonAnimation.StaticFingerPose)>(fpProfile.FingerPoses.Length);
                foreach (WeaponFirstPersonAnimation.StaticFingerPose pose in fpProfile.FingerPoses)
                {
                    if (pose == null || string.IsNullOrEmpty(pose.relativePath))
                        continue;

                    Transform hand = string.Equals(pose.hand, "hand.L", StringComparison.Ordinal) ? leftHand : rightHand;
                    if (hand == null)
                        continue;

                    Transform bone = hand.Find(pose.relativePath);
                    if (bone == null)
                    {
                        int slash = pose.relativePath.LastIndexOf('/');
                        string leaf = slash >= 0 ? pose.relativePath.Substring(slash + 1) : pose.relativePath;
                        bone = FindDescendantByExactName(hand, leaf);
                    }

                    if (bone != null)
                        bindings.Add((bone, pose));
                }

                session.TpFingerBindings = bindings.ToArray();
                session.TpFingerFinals = new Quaternion[session.TpFingerBindings.Length];
            }

            if (session.TpFingerBindings == null || session.TpFingerBindings.Length == 0)
                return;

            for (int i = 0; i < session.TpFingerBindings.Length; i++)
            {
                Transform bone = session.TpFingerBindings[i].bone;
                if (bone == null)
                    continue;

                if (computeFinals)
                {
                    Quaternion rot = WeaponFirstPersonAnimation.ComputeEnforcedFingerRotation(
                        fpProfile,
                        session.TpFingerBindings[i].pose,
                        bone.localRotation);
                    session.TpFingerFinals[i] = rot;
                    bone.localRotation = rot;
                }
                else
                {
                    bone.localRotation = session.TpFingerFinals[i];
                }
            }
        }

        private static Transform FindDescendantByExactName(Transform root, string exactName)
        {
            if (root == null || string.IsNullOrEmpty(exactName))
                return null;

            for (int i = 0; i < root.childCount; i++)
            {
                Transform child = root.GetChild(i);
                if (string.Equals(child.name, exactName, StringComparison.Ordinal))
                    return child;

                Transform match = FindDescendantByExactName(child, exactName);
                if (match != null)
                    return match;
            }
            return null;
        }

        private static void StopAll(InteractionAnimationStopReason reason)
        {
            if (TpOnBeforeRenderHooked)
            {
                Application.onBeforeRender -= OnBeforeRenderEnforceThirdPersonFingers;
                TpOnBeforeRenderHooked = false;
            }
            foreach (RemoteSession session in Sessions.Values)
            {
                if (session?.Handle.IsValid == true)
                    LCInteractionAnimationAPI.TryStopInteraction(session.Handle, reason);
                session?.VisualCarrier?.Release();
            }
            Sessions.Clear();
            NextStartAttempt.Clear();
            ContinuousStates.Clear();
            ChainsawPoses.Clear();
            ForeignYields.Clear();
            SuppressedWorldVisuals.Clear();
            ExternalPlayerModelSyncBridge.ClearCache();
            ForeignBodyOwnership.ClearAll();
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
                profile.AssetRoot ??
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
