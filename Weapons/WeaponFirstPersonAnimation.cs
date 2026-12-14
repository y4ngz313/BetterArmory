using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;
using Y4NGZInteractions.InteractionAnimationApi;

namespace Y4NGZUpgrades.Weapons
{
    [HarmonyPatch]
    public static partial class WeaponFirstPersonAnimation
    {
        /// <summary>Everything about one weapon's FP interaction that used to be HeavyShotgun
        /// consts, plus the per-pack runtime state (registration + finger-pose cache) so weapons
        /// don't clobber each other's lazy loads. Only one weapon is held at a time, so the rest
        /// of the class keeps its single-active-state statics and reads them through
        /// <see cref="_activeProfile"/>.</summary>
        internal sealed class FpWeaponProfile
        {
            public string ConfigId;
            public string PackId;
            public string InteractionId;
            public string ManifestFileName;
            public string PackDisplayName;
            public string ArmsFireTrigger;
            public string ArmsReloadTrigger;
            /// <summary>Separate empty-magazine reload, for weapons whose source authors two
            /// distinct takes. Empty = this weapon has one reload animation and
            /// <see cref="ArmsReloadTrigger"/> covers both cases, which is every weapon but the
            /// M1911. Selected from the same <c>wasEmpty</c> the reload audio already switches on.</summary>
            public string ArmsReloadEmptyTrigger = string.Empty;
            public string ArmsReloadRoundsTriggerPrefix = string.Empty;
            public string ArmsDrawTrigger;
            public string ArmsDrawLayer;
            public string ArmsFiringBool = string.Empty;
            public string PropNameSubstring;
            public string PropFireTrigger;
            public string PropFireEmptyTrigger = string.Empty;
            public string PropReloadTrigger;
            public string PropReloadEmptyTrigger = string.Empty;
            public string PropReloadRoundsTriggerPrefix = string.Empty;
            public string PropDrawTrigger;
            public string PropFiringBool = string.Empty;
            /// <summary>Prop child the left hand anchors to (shotgun pump). Null = the left hand
            /// never grips the prop; the runtime left-target re-anchor stays off and the authored
            /// clip owns the left arm entirely.</summary>
            public string LeftHandAnchorChildName;
            public string FingerPosesFileName;
            /// <summary>Folder holding <see cref="ManifestFileName"/> and <see cref="FingerPosesFileName"/>.
            /// Null = Better Armory's own folder; an external weapon registers its assembly's folder.</summary>
            public string AssetRoot;
            /// <summary>World-model material re-applied to the FP prop (keeps FP and held gun
            /// identical). Null = keep the bundle-authored prop material.</summary>
            public Func<Material> PropMaterial;
            /// <summary>Multi-slot variant of <see cref="PropMaterial"/>, for a prop whose renderer
            /// carries more than one material. Collapsing those slots onto a single material would
            /// paint the whole weapon one colour — the M1911 is one mesh with three (finish, chromed,
            /// wood). Takes precedence over <see cref="PropMaterial"/> when both are set; slots are
            /// filled in order and any the source does not cover are left alone.</summary>
            public Func<Material[]> PropMaterials;
            /// <summary>The prop tilts about the right hand, up to <see cref="ChainsawRules.WallLiftCapDegrees"/>,
            /// toward clearing a wall or counter, and the contact block pulls the arms back for the rest
            /// (<see cref="ApplyChainsawWallLift"/>, #531 P4, #765 W9-B/W10-2). Chainsaw only: its bar is
            /// the one prop long enough to pass through a wall the player stands at.</summary>
            public bool WallLift;

            // Per-pack runtime state.
            public bool PackRegistered;
            public bool ManifestMissingPermanent;
            public bool MissingManifestLogged;
            public bool RegistrationFailureLogged;
            public bool FingerPosesLoadAttempted;
            public StaticFingerPose[] FingerPoses;
            public bool FingerPosesAdditive;
        }

        private static readonly FpWeaponProfile HeavyShotgunFpProfile = new FpWeaponProfile
        {
            ConfigId = WeaponCatalog.HeavyShotgunId,
            PackId = "y4ngz.upgrades.heavyshotgun.fp",
            InteractionId = "y4ngz.heavy_shotgun.livebody",
            ManifestFileName = "y4ngz-interactions-heavyshotgun-livebody.manifest.json",
            PackDisplayName = "Y4NGZ Heavy Shotgun First Person",
            ArmsFireTrigger = "Y4NGZ_HeavyShotgun_Fire",
            ArmsReloadTrigger = "Y4NGZ_HeavyShotgun_Reload",
            // Reload1..4 composites (#79, 2026-09-05): the bundle slices the accepted single-shell
            // take at its measured frame 14-40 shell cycle and re-composes one take per shell
            // count, so roundsDrawn now selects the arms AND prop take the same way it does on the
            // Kar98K. The plain trigger above is kept wired to Reload1 in the bundle.
            ArmsReloadRoundsTriggerPrefix = "Y4NGZ_HeavyShotgun_Reload",
            PropNameSubstring = "Y4NGZ_FPSHeavyShotgunProp",
            PropFireTrigger = "Y4NGZ_HeavyShotgunProp_Fire",
            PropReloadTrigger = "Y4NGZ_HeavyShotgunProp_Reload",
            PropReloadRoundsTriggerPrefix = "Y4NGZ_HeavyShotgunProp_Reload",
            LeftHandAnchorChildName = "pump",
            FingerPosesFileName = "y4ngz-heavyshotgun-fp-finger-poses.json",
            PropMaterial = WeaponVisuals.GetHeavyShotgunMaterial,
        };

        private static readonly FpWeaponProfile RevolverFpProfile = new FpWeaponProfile
        {
            ConfigId = WeaponCatalog.RevolverId,
            PackId = "y4ngz.upgrades.revolver.fp",
            InteractionId = "y4ngz.revolver.livebody",
            ManifestFileName = "y4ngz-interactions-revolver-livebody.manifest.json",
            PackDisplayName = "Y4NGZ Revolver First Person",
            ArmsFireTrigger = "Y4NGZ_Revolver_Fire",
            ArmsReloadTrigger = "Y4NGZ_Revolver_Reload",
            ArmsDrawTrigger = "Y4NGZ_Revolver_Draw",
            ArmsDrawLayer = "RevolverFirstPersonArms",
            PropNameSubstring = "Y4NGZ_FPSRevolverProp",
            PropFireTrigger = "Y4NGZ_RevolverProp_Fire",
            PropReloadTrigger = "Y4NGZ_RevolverProp_Reload",
            PropDrawTrigger = "Y4NGZ_RevolverProp_Draw",
            LeftHandAnchorChildName = null, // right hand owns the grip; left hand rides the authored clip
            FingerPosesFileName = "y4ngz-revolver-fp-finger-poses.json",
            PropMaterial = () => WeaponVisuals.GetMaterial(WeaponCatalog.RevolverId),
        };

        private static readonly FpWeaponProfile FlamethrowerFpProfile = new FpWeaponProfile
        {
            ConfigId = "flame_thrower",
            PackId = "y4ngz.upgrades.flamethrower.fp",
            InteractionId = "y4ngz.flamethrower.livebody",
            ManifestFileName = "y4ngz-interactions-flamethrower-livebody.manifest.json",
            PackDisplayName = "Y4NGZ Flamethrower First Person",
            ArmsReloadTrigger = "Y4NGZ_Flamethrower_Reload",
            ArmsFiringBool = "Y4NGZ_Flamethrower_Firing",
            PropNameSubstring = "Y4NGZ_FPSFlamethrowerProp",
            PropReloadTrigger = "Y4NGZ_FlamethrowerProp_Reload",
            PropFiringBool = "Y4NGZ_FlamethrowerProp_Firing",
            LeftHandAnchorChildName = null,
            FingerPosesFileName = "y4ngz-flamethrower-fp-finger-poses.json",
            PropMaterial = FlamethrowerContentAssets.LoadRuntimeWeaponMaterial,
        };

        // CrossbowFpProfile removed with the weapon on 2026-08-04 (#150).

        // Heavy Pistol profile removed 2026-07-10 (weapon scrapped — workflow doc §5).
        // M1911 profile removed 2026-07-29 (weapon scrapped by verdict: LC glove geometry cannot
        // read as holding it; ledger m1911-live-composition-grip.md is resolved). Its pattern —
        // Fire slot pointing at the Hold clip because the pack authors no FP fire take, a separate
        // ReloadEmpty slot selected by the weapon's own wasEmpty — carries forward to the MX16A4.

        /// <summary>
        /// MX16A4 — the native rifle, second FPSAnimationPack weapon through this path and the
        /// M1911's structural successor: two authored reload takes (hence
        /// <see cref="FpWeaponProfile.ArmsReloadEmptyTrigger"/>), no Draw and no first-person Fire
        /// clip — the manifest points the Fire slot at the Hold clip and the shot is carried by
        /// the prop's bolt cycle, the camera kick and the muzzle flash.
        /// <see cref="FpWeaponProfile.ArmsFireTrigger"/> is still set because the prop trigger
        /// rides the same call.
        /// </summary>
        private static readonly FpWeaponProfile MX16A4FpProfile = new FpWeaponProfile
        {
            ConfigId = WeaponCatalog.MX16A4Id,
            PackId = "y4ngz.upgrades.mx16a4.fp",
            InteractionId = "y4ngz.mx16a4.livebody",
            ManifestFileName = "y4ngz-upgrades-mx16a4-livebody.manifest.json",
            PackDisplayName = "Y4NGZ MX16A4 First Person",
            ArmsFireTrigger = "Y4NGZ_MX16A4_Fire",
            ArmsReloadTrigger = "Y4NGZ_MX16A4_Reload",
            ArmsReloadEmptyTrigger = "Y4NGZ_MX16A4_ReloadEmpty",
            PropNameSubstring = "Y4NGZ_FPSMX16A4Prop",
            PropFireTrigger = "Y4NGZ_MX16A4Prop_Fire",
            PropReloadTrigger = "Y4NGZ_MX16A4Prop_Reload",
            PropReloadEmptyTrigger = "Y4NGZ_MX16A4Prop_ReloadEmpty",
            // The support glove uses the prop frame for hold and Mag for the reload.
            LeftHandAnchorChildName = "Mag",
            FingerPosesFileName = "y4ngz-mx16a4-fp-finger-poses.json",
            PropMaterials = () => WeaponModelRuntimeAssets.LoadWeaponMaterials(WeaponCatalog.MX16A4Id),
        };

        private static readonly FpWeaponProfile Kar98KFpProfile = new FpWeaponProfile
        {
            ConfigId = WeaponCatalog.Kar98KId,
            PackId = "y4ngz.upgrades.kar98k.fp",
            InteractionId = "y4ngz.kar98k.livebody",
            ManifestFileName = "y4ngz-upgrades-kar98k-livebody.manifest.json",
            PackDisplayName = "Y4NGZ Kar98K First Person",
            ArmsFireTrigger = "Y4NGZ_Kar98K_Fire",
            ArmsReloadTrigger = "Y4NGZ_Kar98K_Reload1",
            ArmsReloadEmptyTrigger = "Y4NGZ_Kar98K_ReloadEmpty",
            ArmsReloadRoundsTriggerPrefix = "Y4NGZ_Kar98K_Reload",
            PropNameSubstring = "Y4NGZ_FPSKar98KProp",
            PropFireTrigger = "Y4NGZ_Kar98KProp_Fire",
            PropReloadTrigger = "Y4NGZ_Kar98KProp_Reload1",
            PropReloadEmptyTrigger = "Y4NGZ_Kar98KProp_ReloadEmpty",
            PropReloadRoundsTriggerPrefix = "Y4NGZ_Kar98KProp_Reload",
            LeftHandAnchorChildName = null,
            FingerPosesFileName = "y4ngz-kar98k-fp-finger-poses.json",
            PropMaterials = () => WeaponModelRuntimeAssets.LoadWeaponMaterials(WeaponCatalog.Kar98KId),
        };

        private static readonly FpWeaponProfile X18FpProfile = new FpWeaponProfile
        {
            ConfigId = WeaponCatalog.X18Id,
            PackId = "y4ngz.upgrades.x18.fp",
            InteractionId = "y4ngz.x18.livebody",
            ManifestFileName = "y4ngz-upgrades-x18-livebody.manifest.json",
            PackDisplayName = "Y4NGZ X18 First Person",
            ArmsFireTrigger = "Y4NGZ_X18_Fire",
            ArmsReloadTrigger = "Y4NGZ_X18_Reload",
            ArmsReloadEmptyTrigger = "Y4NGZ_X18_ReloadEmpty",
            PropNameSubstring = "Y4NGZ_FPSX18Prop",
            PropFireTrigger = "Y4NGZ_X18Prop_Fire",
            PropFireEmptyTrigger = "Y4NGZ_X18Prop_FireEmpty",
            PropReloadTrigger = "Y4NGZ_X18Prop_Reload",
            PropReloadEmptyTrigger = "Y4NGZ_X18Prop_ReloadEmpty",
            // Stacked support-hand contact is authored into the validated arm clips. It is not a
            // moving pump/fore-end anchor, so the clip remains the sole owner of both hands.
            LeftHandAnchorChildName = null,
            FingerPosesFileName = "y4ngz-x18-fp-finger-poses.json",
            PropMaterials = () => WeaponModelRuntimeAssets.LoadWeaponMaterials(WeaponCatalog.X18Id),
        };

        /// <summary>
        /// RPG-7 (#531), on the MX16A4's pattern: no authored first-person fire take, so the
        /// manifest's Fire slot points at the <c>RPG7_Hold</c> clip and the shot is carried by the
        /// coded camera kick, the muzzle flash and the prop's own <c>FireOut</c>.
        /// <see cref="FpWeaponProfile.ArmsFireTrigger"/> is still set because the prop trigger rides
        /// the same call. The magazine is one rocket, so every reload starts from an empty tube and
        /// the pack authors exactly one reload trigger, <c>Y4NGZ_RPG7_ReloadEmpty</c>
        /// (<c>RPG7_ReloadEmpty</c>). There is no plain reload trigger, so
        /// <see cref="FpWeaponProfile.ArmsReloadTrigger"/> is empty and a non-empty reload, which
        /// a one-round tube cannot produce, fires nothing on the arms.
        /// </summary>
        private static readonly FpWeaponProfile Rpg7FpProfile = new FpWeaponProfile
        {
            ConfigId = WeaponCatalog.Rpg7Id,
            PackId = "y4ngz.upgrades.rpg7.fp",
            InteractionId = "y4ngz.rpg7.livebody",
            ManifestFileName = "ba-rpg7-livebody.manifest.json",
            PackDisplayName = "Y4NGZ RPG-7 First Person",
            ArmsFireTrigger = "Y4NGZ_RPG7_Fire",
            ArmsReloadTrigger = string.Empty,
            ArmsReloadEmptyTrigger = "Y4NGZ_RPG7_ReloadEmpty",
            // The FP prop's Animator carries the same FireOut / Reload triggers as BA_RPG7_World.
            // Every shot empties the tube, so OnWeaponFired always takes the fire-empty branch;
            // naming FireOut there as well keeps the rocket leaving the tube on every shot rather
            // than relying on the empty-string fallback.
            PropNameSubstring = "Y4NGZ_FPSRPG7Prop",
            PropFireTrigger = "FireOut",
            PropFireEmptyTrigger = "FireOut",
            PropReloadTrigger = "Reload",
            PropReloadEmptyTrigger = "Reload",
            LeftHandAnchorChildName = null,
            FingerPosesFileName = "ba-rpg7-fp-finger-poses.json",
            PropMaterials = () => WeaponModelRuntimeAssets.LoadWeaponMaterials(WeaponCatalog.Rpg7Id),
        };

        /// <summary>
        /// Chainsaw (#531), on the flamethrower's pattern: a held continuous action, not a shot.
        /// Revving is the arms bool <c>Y4NGZ_Chainsaw_Revving</c> and the prop's <c>Revving</c>,
        /// both driven through <see cref="SetContinuousFiring"/>; the starter-cord pull rides the
        /// reload seam as <c>Y4NGZ_Chainsaw_Pull</c>, because R starts it exactly as R starts a
        /// reload. The FP prop's <c>Starter</c> layer takes the trigger <c>Pull</c> on the same
        /// call, so the T-handle follows the left hand through the yank; the world prop
        /// (<c>BA_Chainsaw_Prop</c>) has no such layer and never receives it. Nothing ever fires,
        /// so the fire triggers stay empty. No Draw take exists, so the Draw triggers stay empty.
        /// </summary>
        private static readonly FpWeaponProfile ChainsawFpProfile = new FpWeaponProfile
        {
            ConfigId = WeaponCatalog.ChainsawId,
            PackId = "y4ngz.upgrades.chainsaw.fp",
            InteractionId = "y4ngz.chainsaw.livebody",
            ManifestFileName = "ba-chainsaw-livebody.manifest.json",
            PackDisplayName = "Y4NGZ Chainsaw First Person",
            ArmsFireTrigger = string.Empty,
            ArmsReloadTrigger = "Y4NGZ_Chainsaw_Pull",
            ArmsFiringBool = "Y4NGZ_Chainsaw_Revving",
            PropNameSubstring = "Y4NGZ_FPSChainsawProp",
            PropFireTrigger = string.Empty,
            PropReloadTrigger = "Pull",
            PropFiringBool = "Revving",
            LeftHandAnchorChildName = null,
            FingerPosesFileName = "ba-chainsaw-fp-finger-poses.json",
            PropMaterials = () => WeaponModelRuntimeAssets.LoadWeaponMaterials(WeaponCatalog.ChainsawId),
            WallLift = true,
        };

        /// <summary>
        /// Fire Axe (#675), the first melee swing profile. Each swing the local holder starts fires
        /// the arms' one-shot <c>Y4NGZ_FireAxeFP_Swing</c> through <see cref="PlayMeleeSwing"/>
        /// (with "A" or "B" appended on an alternating weapon), never through
        /// <see cref="OnWeaponFired"/>. The prop is rigid and follows the arms, so it takes no
        /// trigger; no reload, firing bool or Draw take exists. Until M1's pack ships, the missing
        /// manifest warns once and no first-person session starts.
        /// </summary>
        private static readonly FpWeaponProfile FireAxeFpProfile = new FpWeaponProfile
        {
            ConfigId = WeaponCatalog.FireAxeId,
            PackId = "y4ngz.upgrades.fireaxe.fp",
            InteractionId = "y4ngz.fireaxe.livebody",
            ManifestFileName = "ba-fireaxe-livebody.manifest.json",
            PackDisplayName = "Y4NGZ Fire Axe First Person",
            ArmsFireTrigger = "Y4NGZ_FireAxeFP_Swing",
            ArmsReloadTrigger = string.Empty,
            ArmsFiringBool = string.Empty,
            PropNameSubstring = "Y4NGZ_FPSFireAxeProp",
            PropFireTrigger = string.Empty,
            PropReloadTrigger = string.Empty,
            PropFiringBool = string.Empty,
            LeftHandAnchorChildName = null,
            FingerPosesFileName = "ba-fireaxe-fp-finger-poses.json",
            PropMaterials = () => WeaponModelRuntimeAssets.LoadWeaponMaterials(WeaponCatalog.FireAxeId),
            WallLift = false,
        };

        /// <summary>
        /// Crowbar (#675), the second melee swing profile, on the Fire Axe's terms: each swing the
        /// local holder starts fires the arms' one-shot <c>Y4NGZ_CrowbarFP_Swing</c> through
        /// <see cref="PlayMeleeSwing"/>, never through <see cref="OnWeaponFired"/>. The prop is
        /// rigid on hand.R and takes no trigger; no reload, firing bool or Draw take exists. The
        /// pack's walk/sprint int <c>Y4NGZ_Crowbar_Move</c> is named by the manifest's
        /// <c>movementParameter</c>; this profile carries no field for it.
        /// </summary>
        private static readonly FpWeaponProfile CrowbarFpProfile = new FpWeaponProfile
        {
            ConfigId = WeaponCatalog.CrowbarId,
            PackId = "y4ngz.upgrades.crowbar.fp",
            InteractionId = "y4ngz.crowbar.livebody",
            ManifestFileName = "ba-crowbar-livebody.manifest.json",
            PackDisplayName = "Y4NGZ Crowbar First Person",
            ArmsFireTrigger = "Y4NGZ_CrowbarFP_Swing",
            ArmsReloadTrigger = string.Empty,
            ArmsFiringBool = string.Empty,
            PropNameSubstring = "Y4NGZ_FPSCrowbarProp",
            PropFireTrigger = string.Empty,
            PropReloadTrigger = string.Empty,
            PropFiringBool = string.Empty,
            LeftHandAnchorChildName = null,
            FingerPosesFileName = "ba-crowbar-fp-finger-poses.json",
            PropMaterials = () => WeaponModelRuntimeAssets.LoadWeaponMaterials(WeaponCatalog.CrowbarId),
            WallLift = false,
        };

        /// <summary>
        /// Machete (#675), the third melee swing profile and the first alternating one, on the Fire
        /// Axe's terms: each swing the local holder starts fires the arms' one-shot
        /// <c>Y4NGZ_MacheteFP_SwingA</c> / <c>Y4NGZ_MacheteFP_SwingB</c> through
        /// <see cref="PlayMeleeSwing"/>, never through <see cref="OnWeaponFired"/>.
        /// <c>MeleeSwingRules.ResolveTrigger</c> appends the A/B to
        /// <c>MeleeSwingProfile.FpSwingTrigger</c>, so <c>ArmsFireTrigger</c> stays empty:
        /// the controller has no bare-stem <c>Y4NGZ_MacheteFP_Swing</c> parameter, and a melee
        /// swing never reaches <see cref="OnWeaponFired"/>, the only reader of that field. The prop
        /// is rigid on hand.R and takes no trigger; no reload, firing bool or Draw take exists. The
        /// pack's walk/sprint int <c>Y4NGZ_Machete_Move</c> is named by the manifest's
        /// <c>movementParameter</c>; this profile carries no field for it.
        /// </summary>
        private static readonly FpWeaponProfile MacheteFpProfile = new FpWeaponProfile
        {
            ConfigId = WeaponCatalog.MacheteId,
            PackId = "y4ngz.upgrades.machete.fp",
            InteractionId = "y4ngz.machete.livebody",
            ManifestFileName = "ba-machete-livebody.manifest.json",
            PackDisplayName = "Y4NGZ Machete First Person",
            ArmsFireTrigger = string.Empty,
            ArmsReloadTrigger = string.Empty,
            ArmsFiringBool = string.Empty,
            PropNameSubstring = "Y4NGZ_FPSMacheteProp",
            PropFireTrigger = string.Empty,
            PropReloadTrigger = string.Empty,
            PropFiringBool = string.Empty,
            LeftHandAnchorChildName = null,
            FingerPosesFileName = "ba-machete-fp-finger-poses.json",
            PropMaterials = () => WeaponModelRuntimeAssets.LoadWeaponMaterials(WeaponCatalog.MacheteId),
            WallLift = false,
        };

        /// <summary>
        /// Extinguisher (#675), the first <see cref="WeaponFireMode.ExtinguisherStream"/> weapon, on
        /// the chainsaw's continuous shape: holding the spray key sets the arms bool
        /// <c>Y4NGZ_ExtinguisherFP_Spraying</c> through <see cref="SetContinuousFiring"/>, which
        /// moves the arms Idle to Spray and back. Nothing ever fires and nothing reloads, so both
        /// arms triggers stay empty. The prop is rigid on hand.R and has no Animator state to
        /// drive, so every prop trigger and the prop bool stay empty. The pack's walk/sprint int
        /// <c>Y4NGZ_ExtinguisherFP_Move</c> is named by the manifest's <c>movementParameter</c>;
        /// this profile carries no field for it. The FP bundle's prop carries a flat placeholder
        /// material, so <see cref="FpWeaponProfile.PropMaterials"/> re-skins it from the world model.
        /// </summary>
        private static readonly FpWeaponProfile ExtinguisherFpProfile = new FpWeaponProfile
        {
            ConfigId = WeaponCatalog.ExtinguisherId,
            PackId = "y4ngz.upgrades.extinguisher.fp",
            InteractionId = "y4ngz.extinguisher.livebody",
            ManifestFileName = "ba-extinguisher-livebody.manifest.json",
            PackDisplayName = "Y4NGZ Extinguisher First Person",
            ArmsFireTrigger = string.Empty,
            ArmsReloadTrigger = string.Empty,
            ArmsFiringBool = "Y4NGZ_ExtinguisherFP_Spraying",
            PropNameSubstring = "Y4NGZ_FPSExtinguisherProp",
            PropFireTrigger = string.Empty,
            PropReloadTrigger = string.Empty,
            PropFiringBool = string.Empty,
            LeftHandAnchorChildName = null,
            FingerPosesFileName = "ba-extinguisher-fp-finger-poses.json",
            PropMaterials = () => WeaponModelRuntimeAssets.LoadWeaponMaterials(WeaponCatalog.ExtinguisherId),
            WallLift = false,
        };

        /// <summary>
        /// MGL-6 grenade launcher. The FP prop's Animator carries the same <c>GrenadeLauncher_Prop</c>
        /// controller as <c>BA_GrenadeLauncher_World</c>: Trigger <c>Fire</c> turns the drum one
        /// chamber, Trigger <c>Reload</c> plays the reload take (loading gate open, three
        /// 120-degree drum beats, gate shut). One reload take serves both cases, so
        /// <see cref="FpWeaponProfile.PropReloadEmptyTrigger"/> stays empty and an empty reload
        /// falls back to <see cref="FpWeaponProfile.PropReloadTrigger"/>. A prop without an
        /// Animator ignores both triggers.
        /// </summary>
        private static readonly FpWeaponProfile GrenadeLauncherFpProfile = new FpWeaponProfile
        {
            ConfigId = WeaponCatalog.GrenadeLauncherId,
            PackId = "y4ngz.upgrades.grenadelauncher.fp",
            InteractionId = "y4ngz.grenadelauncher.livebody",
            ManifestFileName = "ba-grenadelauncher-livebody.manifest.json",
            PackDisplayName = "Y4NGZ MGL-6 Grenade Launcher First Person",
            ArmsFireTrigger = "Y4NGZ_GrenadeLauncher_Fire",
            ArmsReloadTrigger = "Y4NGZ_GrenadeLauncher_Reload",
            ArmsReloadEmptyTrigger = "Y4NGZ_GrenadeLauncher_Reload",
            ArmsDrawTrigger = "Y4NGZ_GrenadeLauncher_Draw",
            ArmsDrawLayer = "GrenadeLauncherFirstPersonArms",
            PropNameSubstring = "Y4NGZ_FPSGrenadeLauncherProp",
            PropFireTrigger = "Fire",
            PropReloadTrigger = "Reload",
            PropFiringBool = string.Empty,
            LeftHandAnchorChildName = null,
            FingerPosesFileName = "ba-grenadelauncher-fp-finger-poses.json",
            PropMaterials = () => WeaponModelRuntimeAssets.LoadWeaponMaterials(WeaponCatalog.GrenadeLauncherId),
            WallLift = false,
        };

        private static readonly FpWeaponProfile NetGunFpProfile = new FpWeaponProfile
        {
            ConfigId = WeaponCatalog.NetGunId,
            PackId = "y4ngz.upgrades.netgun.fp",
            InteractionId = "y4ngz.netgun.livebody",
            ManifestFileName = "ba-netgun-livebody.manifest.json",
            PackDisplayName = "Y4NGZ Net Gun First Person",
            ArmsFireTrigger = "Y4NGZ_NetGun_Fire",
            ArmsReloadTrigger = "Y4NGZ_NetGun_Reload",
            ArmsReloadEmptyTrigger = "Y4NGZ_NetGun_Reload",
            ArmsDrawTrigger = "Y4NGZ_NetGun_Draw",
            ArmsDrawLayer = "NetGunFirstPersonArms",
            PropNameSubstring = "Y4NGZ_FPSNetGunProp",
            PropFireTrigger = string.Empty,
            PropReloadTrigger = string.Empty,
            PropFiringBool = string.Empty,
            LeftHandAnchorChildName = null,
            FingerPosesFileName = "ba-netgun-fp-finger-poses.json",
            PropMaterials = () => WeaponModelRuntimeAssets.LoadWeaponMaterials(WeaponCatalog.NetGunId),
            WallLift = false,
        };

        private static readonly FpWeaponProfile RiotShieldFpProfile = new FpWeaponProfile
        {
            ConfigId = WeaponCatalog.RiotShieldId,
            PackId = "y4ngz.upgrades.riotshield.fp",
            InteractionId = "y4ngz.riotshield.livebody",
            ManifestFileName = "ba-riotshield-livebody.manifest.json",
            PackDisplayName = "Y4NGZ Riot Shield First Person",
            ArmsFireTrigger = "Y4NGZ_RiotShield_Bash",
            ArmsFiringBool = "Y4NGZ_RiotShield_Bracing",
            PropNameSubstring = "Y4NGZ_FPSRiotShieldProp",
            PropFireTrigger = string.Empty,
            PropReloadTrigger = string.Empty,
            LeftHandAnchorChildName = null,
            FingerPosesFileName = "ba-riotshield-fp-finger-poses.json",
            PropMaterials = () => WeaponModelRuntimeAssets.LoadWeaponMaterials(WeaponCatalog.RiotShieldId),
            WallLift = false,
        };

        private static readonly FpWeaponProfile[] FpProfiles =
            {
                HeavyShotgunFpProfile,
                RevolverFpProfile,
                FlamethrowerFpProfile,
                MX16A4FpProfile,
                Kar98KFpProfile,
                X18FpProfile,
                Rpg7FpProfile,
                ChainsawFpProfile,
                FireAxeFpProfile,
                CrowbarFpProfile,
                MacheteFpProfile,
                ExtinguisherFpProfile,
                GrenadeLauncherFpProfile,
                NetGunFpProfile,
                RiotShieldFpProfile,
            };
        private static FpWeaponProfile _activeProfile = HeavyShotgunFpProfile;

        /// <summary>Profiles registered by external weapons (<see cref="ExternalWeapons"/>), searched after
        /// the built-in ones. Registered once at plugin start, read on the main thread only.</summary>
        private static readonly List<FpWeaponProfile> _externalProfiles = new List<FpWeaponProfile>();

        /// <summary>Registers an external weapon's first-person profile, replacing any earlier entry
        /// with the same <see cref="FpWeaponProfile.ConfigId"/>.</summary>
        internal static void AddExternalProfile(FpWeaponProfile profile)
        {
            if (profile == null || string.IsNullOrEmpty(profile.ConfigId))
                return;

            for (int i = 0; i < _externalProfiles.Count; i++)
            {
                if (string.Equals(_externalProfiles[i].ConfigId, profile.ConfigId, StringComparison.Ordinal))
                {
                    _externalProfiles[i] = profile;
                    return;
                }
            }

            _externalProfiles.Add(profile);
        }

        private static bool IsExternalProfile(string configId)
        {
            for (int i = 0; i < _externalProfiles.Count; i++)
            {
                if (string.Equals(_externalProfiles[i].ConfigId, configId, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        private static FpWeaponProfile ProfileFor(IY4NGZFpWeapon weapon)
        {
            string configId = IsAlive(weapon) ? weapon.FpConfigId : null;

            // The M1911's shotgun-borrow scaffold was deleted 2026-07-27 along with its config, now
            // that y4ngz-interactions-m1911-* ships. It existed to isolate "does the native item
            // drive the InteractionsAPI at all" from "are the M1911's own clips any good", and it
            // answered the first: the native item drove the whole path on the borrowed pack.

            foreach (FpWeaponProfile profile in FpProfiles)
            {
                if (string.Equals(profile.ConfigId, configId, StringComparison.Ordinal))
                    return profile;
            }

            for (int i = 0; i < _externalProfiles.Count; i++)
            {
                if (string.Equals(_externalProfiles[i].ConfigId, configId, StringComparison.Ordinal))
                    return _externalProfiles[i];
            }

            return HeavyShotgunFpProfile;
        }

        /// <summary>
        /// True while the animation API owns this player's body — ours or any other consumer's.
        ///
        /// Callers use it to hold back vanilla animator parameters. The runtime wiring contract in
        /// `WORKFLOW_FP_ANIMATION_RETARGET.md` is explicit: never fire fallback vanilla states or
        /// triggers into an externally owned custom controller. A native weapon that keeps setting
        /// <c>ShootShotgun</c> while an interaction is live is doing exactly that.
        /// </summary>
        internal static bool ApiOwnsPlayerBody(PlayerControllerB player)
        {
            return player != null &&
                (LCInteractionAnimationAPI.TryGetActiveInteraction(
                     player,
                     InteractionAnimationPresentationKind.BodyWorld,
                     out _) ||
                 LCInteractionAnimationAPI.TryGetActiveInteraction(
                     player,
                     InteractionAnimationPresentationKind.DedicatedLocalViewmodel,
                     out _));
        }

        /// <summary>
        /// Null check that respects Unity object lifetime. <see cref="IY4NGZFpWeapon"/> is an
        /// interface, so <c>weapon != null</c> on it is plain reference comparison and reports a
        /// DESTROYED weapon as alive. Every liveness test in this file goes through here.
        /// </summary>
        private static bool IsAlive(IY4NGZFpWeapon weapon)
        {
            return weapon != null && weapon.FpGrabbable != null;
        }

        /// <summary>Identity test with the same Unity semantics, for the same reason.</summary>
        private static bool SameWeapon(IY4NGZFpWeapon a, IY4NGZFpWeapon b)
        {
            if (!IsAlive(a) || !IsAlive(b))
                return false;

            return a.FpGrabbable == b.FpGrabbable;
        }

        internal static void PreloadPacks()
        {
            FpWeaponProfile previous = _activeProfile;
            try
            {
                foreach (FpWeaponProfile profile in FpProfiles)
                    PreloadProfile(profile);
                for (int i = 0; i < _externalProfiles.Count; i++)
                    PreloadProfile(_externalProfiles[i]);
            }
            finally
            {
                _activeProfile = previous;
            }
        }

        private static void PreloadProfile(FpWeaponProfile profile)
        {
            _activeProfile = profile;
            if (!EnsurePackRegistered())
                return;

            if (!LCInteractionAnimationAPI.TryPreloadInteractionAssets(
                    profile.PackId, profile.InteractionId, out string reason))
            {
                Plugin.Log?.LogWarning(
                    $"[Y4NGZWeapons.FP] preload failed ({profile.ConfigId}): {reason}");
            }
        }

        private const string LeftArmTargetPath = "metarig/spine.003/RigArms/LeftArm/ArmsLeftArm_target";
        private const string RightArmTargetPath = "metarig/spine.003/RigArms/RightArm/ArmsRightArm_target";
        private const string LeftArmUpperPath = "metarig/spine.003/shoulder.L/arm.L_upper";
        private const string LeftArmLowerPath = "metarig/spine.003/shoulder.L/arm.L_upper/arm.L_lower";
        private const string LeftHandPath = "metarig/spine.003/shoulder.L/arm.L_upper/arm.L_lower/hand.L";
        private const string RightHandPath = "metarig/spine.003/shoulder.R/arm.R_upper/arm.R_lower/hand.R";
        private const float LeftHandGunAnchorDiagIntervalSeconds = 2f;

        /// <summary>
        /// Gates the periodic finger-curl log (#237). Off by default: it fired every two seconds for
        /// every held weapon, which is bench noise in a normal session. Set from the
        /// "Weapons / Finger Curl Diagnostics" config key. Also gates the rest of the hand-pose
        /// diagnostics (#475): the per-equip finger-skinning scan and the two-second left-hand
        /// anchor (<c>lh-diag</c>) line.
        /// </summary>
        internal static bool FingerCurlDiagnostics;
        // 0 since round 11b: arm-span normalization in the baker makes the authored pump
        // contact reachable — the pull was a reach-clamp workaround and now only over-pulls.
        private const float LeftHandPumpPullMeters = 0f;
        /// <summary>Per-axis slack when checking a resolved FP prop against its landmark extents.
        /// Matches the tolerance <c>NativeWeaponRegistry</c> uses for the same question on the world
        /// model, so both generations agree on what "this is the authored model" means.</summary>
        private const float PropLandmarkFrameToleranceMeters = 0.005f;

        private static readonly Dictionary<Renderer, bool> HiddenRendererStates = new Dictionary<Renderer, bool>();

        /// <summary>The held weapon's own renderers, resolved once per session (#475 H1).
        /// <see cref="HideHeldVisuals"/> runs every first-person frame, and resolving the set there
        /// walked the model with GetComponentsInChildren and built a List and an array each time.
        /// Cleared with <see cref="HiddenRendererStates"/> when the session ends.</summary>
        private static GameObject _heldVisualsOwner;
        private static Renderer[] _heldVisualRenderers = Array.Empty<Renderer>();

        public static Vector3 PropPosDeltaLive { get; set; } = Vector3.zero;
        public static Vector3 PropRotDeltaLive { get; set; } = Vector3.zero;
        public static float PropScaleMultLive { get; set; } = 1f;
        public static bool PropTuningLiveOverride { get; set; }

        private static bool _startFailureLogged;
        private static bool _armsTriggerRejectionLogged;
        private static bool _exitRequested;
        private static InteractionAnimationHandle _activeHandle = InteractionAnimationHandle.Empty;

        // ---- Self-heal rate limiting (#378) ----
        // TickLocalPlayer's self-heal restart runs off PlayerControllerB.Update, so an
        // Interactions-side stop that BetterArmory did not ask for used to be restarted 1-2 frames
        // later, unconditionally. When the condition that stopped the session was still true (a
        // guard firing mid crouch transition) that became a per-frame start/stop storm: five full
        // rig rebuilds and 203-transform pose restores in 52 frames, seen in game as a below-floor
        // camera, detached arms and movement jitter. The restart is still wanted — the ladder and
        // special-interact recovery cases depend on it — but it now costs a cooldown, escalates on
        // repeat, and gives up until the weapon is equipped afresh.
        /// <summary>Cooldown applied after the first external stop of a session.</summary>
        private const float SelfHealBaseCooldownSeconds = 1f;
        /// <summary>Ceiling for the doubling backoff (1 -> 2 -> 4 -> 8).</summary>
        private const float SelfHealMaxCooldownSeconds = 8f;
        /// <summary>A session that died externally sooner than this never settled; it counts toward
        /// the escalation. Anything longer-lived is treated as a healthy session that later hit a
        /// legitimate stop, and clears the escalation.</summary>
        private const float SelfHealShortSessionSeconds = 1f;
        /// <summary>Consecutive short-lived external stops after which self-heal gives up for this
        /// weapon hold and waits for a fresh equip.</summary>
        private const int SelfHealMaxConsecutiveShortStops = 3;

        private static bool _interactionEndedHooked;
        /// <summary>True while BetterArmory itself is inside a stop call, so the resulting
        /// <c>InteractionEnded</c> is not mistaken for an external stop.</summary>
        private static bool _internalStopInProgress;
        private static float _sessionStartedUnscaledTime;
        private static float _selfHealBlockedUntilUnscaledTime;
        private static float _selfHealCooldownSeconds = SelfHealBaseCooldownSeconds;
        private static int _selfHealConsecutiveShortStops;
        private static bool _selfHealDisabledUntilReequip;
        /// <summary>Throttles the deferral line to the first frame of each cooldown window.</summary>
        private static bool _selfHealDeferralLoggedThisWindow;
        /// <summary>Handle whose external stop was already accounted for, so the event hook and the
        /// tick-side fallback cannot double-count the same session.</summary>
        private static InteractionAnimationHandle _selfHealNotedStopHandle = InteractionAnimationHandle.Empty;
        /// <summary>The grabbable this self-heal state belongs to. A change (including to none) is
        /// the drop / switch-away signal that clears the escalation.</summary>
        private static GrabbableObject _selfHealTrackedGrabbable;

        // ---- Foreign body owner yield (#660) ----
        /// <summary>The local hold's presentation is held off by a foreign owner
        /// (<see cref="ForeignBodyOwnership"/>), or is inside the settle after one left. The no-handle
        /// tick re-arms it on every frame an owner holds the body while a Better Armory weapon is in
        /// hand, so no hold change can lose it; it is NOT part of the self-heal state, whose resets
        /// (equip, held-item change) would otherwise send the restart down the unsettled self-heal
        /// path. While it is set every start, the equip's included, waits for
        /// <see cref="ForeignSettleHoldsStart"/>. Cleared by a session start (which logs the
        /// re-acquire), a settled hold with no weapon in it, death, and every immediate stop
        /// (discard, stow, disconnect, end of game).</summary>
        private static ForeignYield _foreignYield;
        private static bool _foreignYieldPending => _foreignYield != null;
        /// <summary>How long a pending yield's owner may hold the body, with a weapon in hand,
        /// before the <c>yield held</c> warning is written (#746).</summary>
        private const float ForeignYieldHeldLogSeconds = 10f;
        /// <summary>Unscaled time the pending yield was marked; negative when none is pending.</summary>
        private static float _foreignYieldSinceUnscaledTime = -1f;
        /// <summary>The pending yield's <c>yield held</c> warning is written, so it is written once.</summary>
        private static bool _foreignYieldHeldLogged;

        private static IY4NGZFpWeapon _activeWeapon;
        private static Animator _propAnimator;
        /// <summary>The session's custom-suit body copy of the first-person prop and its Animator, as
        /// <see cref="ResolvePropBodyCopyAnimator"/> last found them; cleared with the prop.</summary>
        private static Transform _propBodyCopy;
        private static Animator _propBodyCopyAnimator;
        private static Transform _propRoot;
        private static Vector3 _propBaseLocalPosition;
        private static Quaternion _propBaseLocalRotation = Quaternion.identity;
        private static Vector3 _propBaseLocalScale = Vector3.one;
        private static Vector3 _propMuzzleLocal;
        private static bool _hasPropMuzzleLocal;
        /// <summary>True when the resolved FP prop's own extents reproduce its landmark entry, which
        /// is what licenses <see cref="TryGetFirstPersonBore"/> to push authored landmark values
        /// through this transform. Measured once per prop resolve, never on the per-shot path.</summary>
        private static bool _propRootIsLandmarkFrame;
        /// <summary>The chainsaw bar's seats in the prop's landmark frame (#531 P4/P5).</summary>
        private static readonly Vector3 ChainsawBarBaseLocal =
            new Vector3(ChainsawRules.BarBaseLocalX, ChainsawRules.BarBaseLocalY, ChainsawRules.BarBaseLocalZ);
        private static readonly Vector3 ChainsawBarTipLocal =
            new Vector3(ChainsawRules.BarTipLocalX, ChainsawRules.BarTipLocalY, ChainsawRules.BarTipLocalZ);
        /// <summary>The chainsaw's current wall lift in degrees, bar up (<see cref="ApplyChainsawWallLift"/>).
        /// Zeroed whenever the prop is resolved or released, so a new session starts level.</summary>
        private static float _chainsawWallLift;
        /// <summary>The wall lift probe's one hit buffer (#765 W9-B): all three of
        /// <see cref="ApplyChainsawWallLift"/>'s NonAlloc queries write into it in turn, so the probe
        /// allocates nothing per frame.</summary>
        private static readonly RaycastHit[] ChainsawWallLiftHits = new RaycastHit[8];
        /// <summary>The bar sphere cast's usable hits (#765 W9-BE), kept across the down ray that
        /// overwrites <see cref="ChainsawWallLiftHits"/>: each hit's collider and the lift it needs.
        /// The down ray reads the colliders (an overhang counts only if the bar enters it) and drops
        /// the ones whose top it solves instead. Nulled after every probe; nothing allocates.</summary>
        private static readonly Collider[] ChainsawWallLiftBarColliders = new Collider[8];
        private static readonly float[] ChainsawWallLiftBarDegrees = new float[8];
        /// <summary>The local chainsaw holder's Rev state for the wall lift's cap (#531 D33), from
        /// <see cref="SetChainsawRevving"/>. Cleared with the lift whenever the prop is resolved or
        /// released, so a stale Rev never caps a later Idle.</summary>
        private static bool _chainsawRevving;
        /// <summary>The left hand's world pose in the chainsaw prop's REST frame (#765 W9-B), recorded
        /// by <see cref="ApplyChainsawWallLift"/> before it lifts the prop, for
        /// <see cref="ReanchorChainsawLeftHand"/> to put the hand back on the front handle once the
        /// lift, contact pose and arms shift are final. Valid only for the frame it was recorded on.</summary>
        private static Vector3 _chainsawLeftHandRestLocal;
        private static Quaternion _chainsawLeftHandRestLocalRotation = Quaternion.identity;
        private static bool _chainsawLeftHandRestValid;
        /// <summary>The local chainsaw holder's last contact pose event (#675 S2, #765 W9-E,
        /// <see cref="ApplyChainsawBite"/>), from <see cref="NoteChainsawContactPose"/>:
        /// the host's contact point, when it arrived (<c>Time.time</c>; -1 is none), the cut interval
        /// that sizes its hold, and whether a tick arrived since the last LateUpdate. Cleared with
        /// the lift (<see cref="ClearChainsawBite"/>), so a new session or prop never inherits a bite.</summary>
        private static Vector3 _chainsawBiteContact;
        private static float _chainsawBiteContactAt = -1f;
        private static float _chainsawBiteInterval;
        private static bool _chainsawBiteNewTick;
        /// <summary>The held contact pose's kind scale (<see cref="ChainsawContactRules.ContactPoseMergeScale"/>)
        /// and the last event's kind, for the hold-start line (#765 W9-E).</summary>
        private static float _chainsawContactScale;
        private static ChainsawContactKind _chainsawContactKind;
        /// <summary>The bite's envelope, tick pulse and push target (<see cref="ChainsawContactRules"/>),
        /// and whether the contact was held on the last LateUpdate, for the bite-start line.</summary>
        private static float _chainsawBiteEnvelope;
        private static float _chainsawBitePulse;
        private static float _chainsawBitePush;
        private static bool _chainsawBiteHeld;
        /// <summary>The bite's pitch on the last LateUpdate (degrees, bar down; 0 when level), which
        /// with the lift decides whether the left hand needs re-anchoring (#765 W9-B).</summary>
        private static float _chainsawContactPitch;
        /// <summary>The optional first-person animator params (#765 W9-B): the last lift fraction and
        /// contact bool sent through <see cref="LCInteractionAnimationAPI"/>, so each is set only on a
        /// change. NaN and false-with-unsent mean nothing was sent this session.</summary>
        private static float _chainsawFpLiftSent = float.NaN;
        private static bool _chainsawFpContactSent;
        private static bool _chainsawFpContactSentValid;
        /// <summary>The first-person arms root the bite's push and shake last moved
        /// (<see cref="ShiftPresentationArms"/>; null while no shift is live), its local position
        /// before that shift and the one the shift left, for <see cref="RestorePresentationArms"/>.</summary>
        private static Transform _presentationArms;
        private static MeleeSleeve _leftSleeve, _rightSleeve;
        private static Vector3 _presentationArmsBaseLocal;
        private static Vector3 _presentationArmsShiftedLocal;
        /// <summary>The chainsaw bar as the local LateUpdate tick left it (#765 W9-BE,
        /// <see cref="CacheChainsawBar"/>): base and tip in the gameplay camera's local space once the
        /// wall lift, the contact pose, the arms shift and the left-hand solve are final, the camera,
        /// the frame it was taken on and the item it belongs to (null is none).
        /// <see cref="TryGetFirstPersonChainsawBar"/> answers from it while it is at most
        /// <see cref="ChainsawBarCacheMaxFrames"/> old, so a caller in Update sees the lifted bar, not
        /// the rest pose <see cref="ApplyPropTuning"/> writes in the Update postfix. Forgotten with the
        /// pose (<see cref="ResetChainsawPose"/>).</summary>
        private static GrabbableObject _chainsawBarCacheItem;
        private static Transform _chainsawBarCacheView;
        private static Vector3 _chainsawBarCacheBaseLocal;
        private static Vector3 _chainsawBarCacheTipLocal;
        private static int _chainsawBarCacheFrame;
        /// <summary>The oldest <see cref="_chainsawBarCacheItem"/> the bar is still read from, in
        /// frames: last frame's tick for a caller in this frame's Update, with one frame of slack.</summary>
        private const int ChainsawBarCacheMaxFrames = 2;
        private static Transform _muzzleParticleTransform;
        private static Vector3 _muzzleParticleOriginalLocalPosition;
        private static Quaternion _muzzleParticleOriginalLocalRotation = Quaternion.identity;
        private static bool _muzzleParticleOriginalCaptured;
        private static Transform _leftHandGunAnchorCachedPropRoot;
        private static Transform _leftArmIkTarget;
        private static Transform _rightArmIkTarget;
        private static Transform _leftArmUpperBone;
        private static Transform _leftArmLowerBone;
        private static Transform _leftHandBone;
        private static Transform _rightHandBone;
        private static Transform _pumpTransform;
        private static bool _leftHandGunAnchorResolveAttempted;
        private static bool _leftHandGunAnchorResolved;
        private static bool _leftHandGunAnchorMissingLogged;
        private static bool _leftHandGunAnchorTickFailureLogged;
        private static float _nextLeftHandGunAnchorDiagTime;

        // SetPropSeatVisible's cache, keyed on the prop instance it was resolved against.
        private static Transform _seatPropRoot;
        private static Renderer[] _seatPropRenderers;
        private static bool _seatPropVisibleKnown;
        private static bool _seatPropVisible;
        /// <summary>While the FP prop is unresolved, <see cref="ResolvePropRootThrottled"/> searches
        /// for it no sooner than this (unscaled time), so a missing prop costs no hierarchy walk per
        /// frame. Cleared with the prop state at every session start and end.</summary>
        private static float _propRetryAt;
        private const float PropRetrySeconds = 0.5f;

        internal static void OnWeaponFired(
            IY4NGZFpWeapon weapon,
            PlayerControllerB firedBy,
            bool magazineNowEmpty = false)
        {
            if (!IsEnabled() || !IsAlive(weapon) || !IsLocalPlayer(firedBy))
                return;

            if (!HasActiveInteractionFor(weapon, firedBy))
                return;

            if (!string.IsNullOrWhiteSpace(_activeProfile.ArmsFireTrigger))
                FireArmsTrigger(_activeProfile.ArmsFireTrigger, "fire");
            string propTrigger = magazineNowEmpty
                && !string.IsNullOrWhiteSpace(_activeProfile.PropFireEmptyTrigger)
                    ? _activeProfile.PropFireEmptyTrigger
                    : _activeProfile.PropFireTrigger;
            FirePropTrigger(firedBy, propTrigger);
        }

        /// <summary>
        /// One melee swing's arms trigger (#675), from <c>MeleeSwingDriver</c> when the local holder
        /// starts a swing. The same gates as <see cref="OnWeaponFired"/>; the trigger is the
        /// driver's resolved one (A or B on an alternating weapon), and an empty one fires nothing.
        /// No prop trigger (the rigid prop follows the arms) and no empty-magazine branch.
        /// </summary>
        internal static void PlayMeleeSwing(
            IY4NGZFpWeapon weapon,
            PlayerControllerB holder,
            string armsTrigger)
        {
            if (!IsEnabled() || !IsAlive(weapon) || !IsLocalPlayer(holder))
                return;

            if (!HasActiveInteractionFor(weapon, holder))
                return;

            if (!string.IsNullOrWhiteSpace(armsTrigger))
                FireArmsTrigger(armsTrigger, "melee");
        }

        /// <summary>
        /// <paramref name="wasEmpty"/> selects the empty-magazine reload on weapons that author one,
        /// and is ignored by every weapon that does not. It is the same flag the reload audio already
        /// switches on one line later in <c>Y4NGZWeaponBase.ReloadRoutine</c>; taking it as a
        /// parameter rather than re-deriving it here keeps one source of truth for "was the slide
        /// locked back", and the two can never disagree about which reload is playing.
        /// <paramref name="playbackSpeed"/> is Sleight of Hand's speed-up for a native weapon's
        /// reload (#443). The prop follows the speed accepted by the arms session so the hands
        /// stay in contact even if the presenter declines the speed change.
        /// </summary>
        internal static void OnWeaponReloadStarted(
            IY4NGZFpWeapon weapon,
            PlayerControllerB reloadedBy,
            bool wasEmpty = false,
            int roundsDrawn = 1,
            float playbackSpeed = 1f)
        {
            if (!IsEnabled() || !IsAlive(weapon) || !IsLocalPlayer(reloadedBy))
                return;

            if (!HasActiveInteractionFor(weapon, reloadedBy))
                return;

            bool empty = wasEmpty && !string.IsNullOrWhiteSpace(_activeProfile.ArmsReloadEmptyTrigger);
            string armsTrigger = empty
                ? _activeProfile.ArmsReloadEmptyTrigger
                : _activeProfile.ArmsReloadTrigger;
            string propTrigger = empty && !string.IsNullOrWhiteSpace(_activeProfile.PropReloadEmptyTrigger)
                ? _activeProfile.PropReloadEmptyTrigger
                : _activeProfile.PropReloadTrigger;
            if (!empty && !string.IsNullOrWhiteSpace(_activeProfile.ArmsReloadRoundsTriggerPrefix))
            {
                int count = Mathf.Clamp(roundsDrawn, 1, 4);
                armsTrigger = _activeProfile.ArmsReloadRoundsTriggerPrefix + count;
            }
            if (!empty && !string.IsNullOrWhiteSpace(_activeProfile.PropReloadRoundsTriggerPrefix))
            {
                int count = Mathf.Clamp(roundsDrawn, 1, 4);
                propTrigger = _activeProfile.PropReloadRoundsTriggerPrefix + count;
            }

            // An empty arms trigger (the RPG-7 has no plain reload trigger) fires nothing; it never
            // falls back to another name the pack does not author.
            if (!string.IsNullOrWhiteSpace(armsTrigger))
                FireArmsTrigger(armsTrigger, "reload");
            FirePropTrigger(reloadedBy, propTrigger);
            if (playbackSpeed != 1f)
            {
                bool armsScaled = InteractionPlaybackSpeed.TrySet(_activeHandle, playbackSpeed);
                if (_propAnimator != null)
                    _propAnimator.speed = armsScaled ? playbackSpeed : 1f;
            }
        }

        /// <summary>
        /// Return the arms and prop to their authored pace when a native reload ends or is
        /// cancelled (#443). Keyed on the weapon's own session, never on the holder, so a drop or
        /// disconnect that already cleared the holder cannot leave the session or prop scaled.
        /// </summary>
        internal static void OnWeaponReloadEnded(IY4NGZFpWeapon weapon)
        {
            if (!_activeHandle.IsValid || !SameWeapon(_activeWeapon, weapon))
                return;

            InteractionPlaybackSpeed.TrySet(_activeHandle, 1f);
            if (_propAnimator != null)
                _propAnimator.speed = 1f;
        }

        /// <summary>
        /// Optional continuous-fire path. Trigger-only profiles leave both bool names empty and
        /// retain their existing behavior. Stream weapons drive the LC arms through the public
        /// interaction API and the consumer prop animator through the matching bool.
        /// </summary>
        internal static void SetContinuousFiring(
            IY4NGZFpWeapon weapon,
            PlayerControllerB firedBy,
            bool firing)
        {
            if (!IsEnabled() || !IsAlive(weapon) || !IsLocalPlayer(firedBy))
                return;

            if (!HasActiveInteractionFor(weapon, firedBy))
                return;

            if (!string.IsNullOrWhiteSpace(_activeProfile.ArmsFiringBool))
            {
                LCInteractionAnimationAPI.TrySetInteractionBool(
                    _activeHandle,
                    _activeProfile.ArmsFiringBool,
                    firing);
            }

            if (!string.IsNullOrWhiteSpace(_activeProfile.PropFiringBool))
            {
                Animator animator = ResolvePropAnimator(firedBy);
                if (animator != null)
                    animator.SetBool(_activeProfile.PropFiringBool, firing);
            }
        }

        /// <summary>
        /// Write a Float of the first-person prop's controller, such as the Riot Shield's
        /// <c>Expansion</c>, on the local <paramref name="holder"/>'s prop and on its custom-suit body
        /// copy (<see cref="ResolvePropBodyCopyAnimator"/>). Safe every frame: like
        /// <see cref="SetPropSeatVisible"/> the gates only read the session, so a suspended
        /// session is left to the tick, and a missing prop is searched for at most every
        /// <see cref="PropRetrySeconds"/>.
        /// </summary>
        internal static void SetPropFloat(IY4NGZFpWeapon weapon, PlayerControllerB holder, int parameterHash, float value)
        {
            if (!_activeHandle.IsValid || _exitRequested || !SameWeapon(_activeWeapon, weapon) || !IsLocalPlayer(holder))
                return;

            if (ResolvePropRootThrottled(holder) == null || _propAnimator == null)
                return;

            _propAnimator.SetFloat(parameterHash, value);
            Animator bodyCopy = ResolvePropBodyCopyAnimator();
            if (bodyCopy != null)
                bodyCopy.SetFloat(parameterHash, value);
        }

        /// <summary>
        /// The local chainsaw holder's Rev state, read by <see cref="ApplyChainsawWallLift"/> to cap
        /// the lift (#531 D33). Written only while this weapon's first-person session is active for
        /// the local <paramref name="holder"/>, beside <see cref="SetContinuousFiring"/>; the session's
        /// start and end clear it.
        /// </summary>
        internal static void SetChainsawRevving(IY4NGZFpWeapon weapon, PlayerControllerB holder, bool revving)
        {
            if (!IsEnabled() || !IsAlive(weapon) || !IsLocalPlayer(holder))
                return;
            if (!HasActiveInteractionFor(weapon, holder))
                return;

            _chainsawRevving = revving;
        }

        /// <summary>
        /// One creature, player or damageable contact of the local holder's own chainsaw (#765 W9-E),
        /// for the first-person contact pose (<see cref="ApplyChainsawBite"/>): the host's contact
        /// point, this peer's <c>Time.time</c>, the cut interval that sizes the pose's hold and the
        /// kind's scale (<see cref="ChainsawContactRules.ContactPoseKindScale"/>), merged with the
        /// held pose's (<see cref="ChainsawContactRules.ContactPoseMergeScale"/>) so a weaker contact
        /// never shrinks a held stronger one. A World contact has no pose and is ignored here. The
        /// same gates as <see cref="SetChainsawRevving"/>; the session's start and end clear it.
        /// </summary>
        internal static void NoteChainsawContactPose(
            Component weapon, PlayerControllerB holder, ChainsawContactKind kind, Vector3 contactPoint, float cutIntervalSeconds)
        {
            IY4NGZFpWeapon fpWeapon = weapon as IY4NGZFpWeapon;
            if (!IsEnabled() || !IsAlive(fpWeapon) || !IsLocalPlayer(holder))
                return;
            if (!HasActiveInteractionFor(fpWeapon, holder))
                return;

            float eventScale = ChainsawContactRules.ContactPoseKindScale(kind);
            if (!(eventScale > 0f))
                return;

            float now = Time.time;
            bool held = ChainsawContactRules.IsContactPoseHeld(now, _chainsawBiteContactAt, _chainsawBiteInterval);
            _chainsawContactScale = ChainsawContactRules.ContactPoseMergeScale(_chainsawContactScale, held, eventScale);
            _chainsawContactKind = kind;
            _chainsawBiteContact = contactPoint;
            _chainsawBiteContactAt = now;
            _chainsawBiteInterval = cutIntervalSeconds;
            _chainsawBiteNewTick = true;
            ChainsawFirstPersonContact.NoteTick(creature: kind == ChainsawContactKind.Creature);
        }

        /// <summary>
        /// The local holder's chainsaw wall lift for replication (#765 W9-B): true only while the
        /// local player holds <paramref name="weapon"/> with a live first-person chainsaw session
        /// (the gates of <see cref="TryGetFirstPersonChainsawProp"/>), with
        /// <paramref name="fraction"/> the lift as a fraction of the idle cap
        /// (<see cref="ChainsawLiftFraction"/>: a lift too small to be applied is 0). Otherwise
        /// false and 0. No allocation.
        /// </summary>
        internal static bool TryGetChainsawLiftFraction(Component weapon, out float fraction)
        {
            fraction = 0f;
            if (!(weapon is GrabbableObject item) || !TryGetFirstPersonChainsawProp(item, out _, out _))
                return false;

            fraction = ChainsawLiftFraction();
            return true;
        }

        /// <summary>
        /// One contact tick of the local holder's own chainsaw, creature or world (#675 W8-C1), for
        /// the owner's contact kick and camera shake (<see cref="ChainsawFirstPersonContact"/>). The
        /// same gates as <see cref="NoteChainsawContactPose"/>, which a creature tick follows in
        /// the same frame and which then wins, so one creature tick is one creature kick.
        /// </summary>
        internal static void NoteChainsawContactTick(IY4NGZFpWeapon weapon, PlayerControllerB holder)
        {
            if (!IsEnabled() || !IsAlive(weapon) || !IsLocalPlayer(holder))
                return;
            if (!HasActiveInteractionFor(weapon, holder))
                return;

            ChainsawFirstPersonContact.NoteTick(creature: false);
        }

        /// <summary>
        /// The local holder's chainsaw bar probe (#675 W8-C3), for the contact loop's owner path:
        /// false when this weapon has no live first-person session (a saw that is not the one in the
        /// local holder's hands never reads another's probe) or when the probe did not run on this
        /// or the last frame (<see cref="ChainsawContactAudioRules.IsProbeLive"/>: no bar seats, a
        /// frame the bite returned from early), so a probe that is not running can neither latch a
        /// stale contact nor make the owner ignore the host's ticks. Otherwise true, with
        /// <paramref name="contact"/> whether the probe holds a surface
        /// (<see cref="ChainsawFirstPersonContact.InContact"/>, with its hysteresis) and
        /// <paramref name="collider"/> the collider it last hit, null while it never has.
        /// Keyed on the weapon's own session, as <see cref="ReleaseChainsawCreatureContact"/> is.
        /// </summary>
        internal static bool TryGetChainsawProbe(IY4NGZFpWeapon weapon, out bool contact, out Collider collider)
        {
            contact = false;
            collider = null;
            if (!_activeHandle.IsValid || _exitRequested || !SameWeapon(_activeWeapon, weapon))
                return false;
            if (!ChainsawContactAudioRules.IsProbeLive(ChainsawFirstPersonContact.LastProbeFrame, Time.frameCount))
                return false;

            contact = ChainsawFirstPersonContact.InContact;
            collider = ChainsawFirstPersonContact.ProbeCollider;
            return true;
        }

        /// <summary>
        /// The saw's contact pose ended while its session may still run (#675 S2: a round
        /// boundary, a lost holder before the session's own end, a despawn): the pose stops holding
        /// at once and releases over <see cref="ChainsawContactRules.BiteReleaseSeconds"/>, at the
        /// held kind scale, which <see cref="ApplyChainsawBite"/> clears once that release ends (so a
        /// later contact starts from its own kind's scale). Keyed on the weapon's own session, never
        /// on the holder, as <see cref="OnWeaponReloadEnded"/> is.
        /// </summary>
        internal static void ReleaseChainsawCreatureContact(IY4NGZFpWeapon weapon)
        {
            if (!_activeHandle.IsValid || !SameWeapon(_activeWeapon, weapon))
                return;

            _chainsawBiteContactAt = -1f;
            _chainsawBiteNewTick = false;
        }

        [HarmonyPatch(typeof(PlayerControllerB), "LateUpdate")]
        [HarmonyPostfix]
        private static void PostPlayerLateUpdate(PlayerControllerB __instance)
        {
            try
            {
                WeaponThirdPersonAnimation.TickPlayerLateUpdate(__instance);
            }
            catch (Exception tpEx)
            {
                Plugin.Log?.LogDebug("[Y4NGZWeapons.TP] LateUpdate tick failed safely: " + tpEx.Message);
            }

            try
            {
                if (!IsLocalPlayer(__instance))
                    return;

                TickLocalPlayerLateUpdate(__instance);
            }
            catch (Exception e)
            {
                if (!_leftHandGunAnchorTickFailureLogged)
                {
                    _leftHandGunAnchorTickFailureLogged = true;
                    Plugin.Log?.LogWarning("[Y4NGZWeapons.FP] left-hand gun anchor tick failed: " + e.Message);
                }
            }
        }

        [HarmonyPatch(typeof(GrabbableObject), nameof(GrabbableObject.EquipItem))]
        [HarmonyPostfix]
        private static void EquipItem_Postfix(GrabbableObject __instance)
        {
            try
            {
                if (!TryGetWeapon(__instance, out IY4NGZFpWeapon weapon))
                    return;

                if (__instance.TryGetComponent(out DropMotionVectors guard))
                    guard.enabled = false;
                if (__instance.TryGetComponent(out ThirdPersonDrop drop))
                    drop.enabled = false;

                PlayerControllerB player = __instance.playerHeldBy;
                WeaponThirdPersonAnimation.OnWorldEquip(player, __instance);
                if (!IsLocalPlayer(player))
                    return;
                // Vanilla assigns currentlyHeldObjectServer only after EquipItem returns, so the
                // owner is asked about the item being equipped.
                if (HandsToLocalThirdPerson(ArmVisibilityOwner.DecideFor(player, __instance)))
                    return;

                // A fresh equip is the signal that re-arms self-heal after it gave up (#378).
                ResetSelfHealState("equip");
                TryStartInteraction(weapon, player);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"[Y4NGZWeapons.FP] EquipItem postfix threw: {e}");
            }
        }

        [HarmonyPatch(typeof(GrabbableObject), nameof(GrabbableObject.PocketItem))]
        [HarmonyPostfix]
        private static void PocketItem_Postfix(GrabbableObject __instance)
        {
            try
            {
                if (!TryGetWeapon(__instance, out IY4NGZFpWeapon weapon))
                    return;

                PlayerControllerB player = __instance.playerHeldBy;
                if (!IsLocalPlayer(player) && !SameWeapon(weapon, _activeWeapon))
                    return;

                BeginInteractionExit(weapon);
                ResetSelfHealState("pocket");
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"[Y4NGZWeapons.FP] PocketItem postfix threw: {e}");
            }
        }

        // The owner releases its carrier when vanilla clears the grab flag.
        // Only a same-frame floor drop below can consume this pose.
        [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.DiscardHeldObject))]
        [HarmonyPrefix]
        private static void RememberLocalDrop(PlayerControllerB __instance, bool placeObject)
        {
            GrabbableObject held = __instance.currentlyHeldObjectServer;
            if (!placeObject && held != null && held.TryGetComponent(out WeaponThirdPersonVisualCarrier carrier))
                carrier.RememberDropPose();
        }

        [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.SetObjectAsNoLongerHeld))]
        [HarmonyPostfix]
        private static void StartWorldDrop(GrabbableObject dropObject)
        {
            if (dropObject == null)
                return;
            // Observers can still have their carrier at the replicated handoff.
            if (dropObject.TryGetComponent(out WeaponThirdPersonVisualCarrier carrier))
                carrier.RememberDropPose();
            if (dropObject.TryGetComponent(out ThirdPersonDrop drop))
                drop.Begin();
        }

        // The grab-flag handoff has already ended the animation here. Vanilla now enables
        // the world meshes at the old hand transform, before FallWithCurve moves them.
        [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.SetObjectAsNoLongerHeld))]
        [HarmonyPrefix]
        private static void BeginLocalDrop(PlayerControllerB __instance, GrabbableObject dropObject)
        {
            if (IsLocalPlayer(__instance) && PresentsHeldWeapon(__instance, dropObject) &&
                !ArmVisibilityOwner.IsDebugThirdPersonActive())
                FirstPersonDrop.Begin(__instance, dropObject, WeaponVisuals.GetVisualRenderers(dropObject.gameObject));
        }

        [HarmonyPatch(typeof(GrabbableObject), nameof(GrabbableObject.DiscardItem))]
        [HarmonyPostfix]
        private static void DiscardItem_Postfix(GrabbableObject __instance)
        {
            try
            {
                if (!TryGetWeapon(__instance, out IY4NGZFpWeapon weapon))
                    return;

                // Both the legacy ShotgunItem clones and native items pass
                // here. Remote viewers also see the parent change.
                DropMotionVectors.Begin(__instance, weapon.FpConfigId);

                PlayerControllerB player = __instance.playerHeldBy;
                if (!IsLocalPlayer(player) && !SameWeapon(weapon, _activeWeapon))
                    return;

                StopForDiscard(weapon);
                ResetSelfHealState("discard");
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"[Y4NGZWeapons.FP] DiscardItem postfix threw: {e}");
            }
        }

        internal static void OnDisconnected()
        {
            FirstPersonDrop.Clear();
            StopInteractionImmediate(InteractionAnimationStopReason.Requested);
            foreach (FpWeaponProfile profile in FpProfiles)
                profile.PackRegistered = false;
            for (int i = 0; i < _externalProfiles.Count; i++)
                _externalProfiles[i].PackRegistered = false;
        }

        internal static void OnEndOfGame()
        {
            FirstPersonDrop.Clear();
            StopInteractionImmediate(InteractionAnimationStopReason.Requested);
        }

        internal static void TickLocalPlayer(PlayerControllerB player)
        {
            if (!IsLocalPlayer(player))
                return;

            IY4NGZFpWeapon heldWeapon = null;
            GrabbableObject heldObject = player != null
                ? player.currentlyHeldObjectServer
                : null;
            if (heldObject != null)
                TryGetWeapon(heldObject, out heldWeapon);

            TrackSelfHealHold(heldObject);

            // The arm-visibility owner's decision for this frame (#675), asked once per tick. Under
            // the DebugTools third-person view it hands every held weapon to third person: one with
            // a local TP profile gets its TP session there, and one without (an external weapon
            // registered without a ThirdPerson profile) shows its world model in the hand instead of
            // an FP prop floating at the orbit camera.
            ArmVisibilityDecision arms = ArmVisibilityOwner.DecideFor(player);
            bool useThirdPerson = IsAlive(heldWeapon) && HandsToLocalThirdPerson(arms);
            if (useThirdPerson)
            {
                YieldToOrbitCamera(player);

                if (player.performingEmote)
                {
                    HideHeldVisuals(heldWeapon);
                }
                else if (HiddenRendererStates.Count > 0)
                {
                    RestoreHeldVisuals();
                }
                return;
            }

            if (!_activeHandle.IsValid)
            {
                // While a foreign owner holds the body, a held weapon is armed for the settled
                // re-acquire (#660) whatever its hold history: one equipped or swapped in under the
                // owner must come back through the settle gate too, never through the self-heal
                // below. Runs after TrackSelfHealHold, so a hold change cannot leave it disarmed.
                if (!_foreignYieldPending &&
                    IsEnabled() &&
                    IsAlive(heldWeapon) &&
                    heldObject != null &&
                    !heldObject.isPocketed &&
                    heldObject.playerHeldBy == player &&
                    !player.isPlayerDead &&
                    ForeignBodyOwnership.TryGetOwner(player, out string heldOwnerReason))
                {
                    MarkForeignYield(player, heldOwnerReason);
                    ForeignBodyOwnership.LogYield(
                        ForeignBodyOwnership.KindFirstPerson, heldOwnerReason, "tick", player);
                }

                // A pending yield comes back through its own settle path, never through the
                // self-heal below and its limiter.
                if (_foreignYieldPending)
                {
                    TickForeignReacquire(player, heldObject, heldWeapon);
                    return;
                }

                // A third-person camera can return to first person without another EquipItem call.
                // Self-heal native weapons whose session was auto-stopped (special interacts, the
                // camera-displacement guard) here; other weapon generations retain their
                // established equip-driven lifecycle. The restart needs the owner's first-person
                // presentation; under the debug third-person view every held weapon already yielded
                // above. The bridge's debug-camera check still defers it under DebugTools' "Freeze
                // Camera Here", whose camera the displacement guard would otherwise stop every tick.
                // ...and never DURING a special interact (#287). A ladder climb whose stow did not
                // take — a declined stow, a weapon picked up mid-climb — leaves a held, unpocketed
                // weapon with no session, which is exactly the shape this self-heal fires on. It
                // then restarts the viewmodel every tick underneath vanilla's ladder camera, which
                // is the one-handed camera glitch. The falling edge restarts it once, cleanly.
                // #660 widened that guard to every foreign body owner: a vehicle seat, an enemy
                // animation and another mod's claim hold the restart back the same way.
                if (IsAlive(heldWeapon) &&
                    arms.BaFirstPersonPresentation &&
                    ShouldSelfHealFirstPersonSession(heldWeapon.FpConfigId) &&
                    heldObject != null &&
                    !heldObject.isPocketed &&
                    !ForeignBodyOwnership.TryGetOwner(player, out _) &&
                    !BetterArmory.UpgradesBridge.IsDebugThirdPersonCamActive() &&
                    IsSelfHealAllowedNow(heldWeapon))
                {
                    TryStartInteraction(heldWeapon, player);
                }
                return;
            }

            // Parked sessions are outside the active table. Avoid a second lookup on
            // every animated frame, without caching across camera or ownership changes.
            bool sessionActive = LCInteractionAnimationAPI.IsInteractionActive(_activeHandle);
            if (!sessionActive && IsSessionSuspended())
            {
                if (!IsEnabled() || player == null || player.isPlayerDead || !IsAlive(_activeWeapon))
                {
                    StopInteractionImmediate(InteractionAnimationStopReason.Requested);
                    return;
                }
                GrabbableObject suspendedGrabbable = _activeWeapon.FpGrabbable;
                if (!ForeignBodyOwnership.IsCurrentItem(player, suspendedGrabbable))
                {
                    StopInteractionImmediate(InteractionAnimationStopReason.Requested);
                }
                else
                {
                    HideHeldVisuals(_activeWeapon);
                }
                return;
            }

            if (!sessionActive)
            {
                OnFirstPersonSessionLost(player);
                return;
            }

            if (!IsEnabled() || player == null || player.isPlayerDead)
            {
                StopInteractionImmediate(InteractionAnimationStopReason.Requested);
                return;
            }

            if (!IsAlive(_activeWeapon))
            {
                StopInteractionImmediate(InteractionAnimationStopReason.Requested);
                return;
            }

            if (!_exitRequested)
            {
                GrabbableObject grabbable = _activeWeapon.FpGrabbable;
                if (grabbable == null
                    || grabbable.playerHeldBy != player
                    || grabbable.isPocketed
                    || player.currentlyHeldObjectServer != grabbable)
                {
                    BeginInteractionExit(_activeWeapon);
                    return;
                }
            }

            // A foreign owner took the body (#660): yield now, before it writes another frame into
            // the weapon's shell controller, and re-acquire once it is gone. An immediate stop is
            // BetterArmory's own stop, so the self-heal limiter is not charged.
            if (ForeignBodyOwnership.TryGetOwner(player, out string ownerReason))
            {
                StopForForeignOwner(player, ownerReason);
                ForeignBodyOwnership.LogYield(
                    ForeignBodyOwnership.KindFirstPerson, ownerReason, "tick", player);
                return;
            }

            Transform propRoot = ResolvePropRoot(player);
            if (propRoot != null)
            {
                ApplyPropTuning(propRoot);
                UpdateMuzzleParticlePose(propRoot);
            }

            // The held world model stays hidden only while the owner gives first person to this
            // presentation.
            if (_exitRequested || !arms.BaFirstPersonPresentation)
                return;

            HideHeldVisuals(_activeWeapon);
        }

        /// <summary>
        /// The arm-visibility owner (#675) hands the local presentation to third person: the
        /// DebugTools third-person view is on and the decision leaves Better Armory's first-person
        /// presentation off. In first person a decision without it (Held = None: a foreign body owner,
        /// an empty hand) is left to the foreign-owner and exit paths, which own those cases.
        /// </summary>
        private static bool HandsToLocalThirdPerson(in ArmVisibilityDecision arms)
        {
            return !arms.BaFirstPersonPresentation && ArmVisibilityOwner.IsDebugThirdPersonActive();
        }

        /// <summary>
        /// Weapons whose FP session is re-acquired by <see cref="TickLocalPlayer"/> after an
        /// auto-stop, instead of waiting for the next EquipItem. Superset of the local
        /// third-person weapons in <see cref="WeaponThirdPersonAnimation.ShouldUseLocalThirdPerson"/>:
        /// MX16A4 has no local TP profile but still needs its session re-seated after
        /// special-interact or camera-displacement stops.
        ///
        /// The clone-generation weapons joined once the held-item stow began stopping this
        /// session outright: the stow's re-equip can land while the ability's own interaction
        /// still owns the body, and an EquipItem rejected as busy is the only thing that would
        /// have restarted them.
        /// </summary>
        private static bool ShouldSelfHealFirstPersonSession(string configId)
        {
            return string.Equals(
                       configId,
                       WeaponCatalog.HeavyShotgunId,
                       StringComparison.Ordinal) ||
                   string.Equals(
                       configId,
                       WeaponCatalog.Kar98KId,
                       StringComparison.Ordinal) ||
                   string.Equals(
                       configId,
                       WeaponCatalog.X18Id,
                       StringComparison.Ordinal) ||
                   string.Equals(
                       configId,
                       WeaponCatalog.Rpg7Id,
                       StringComparison.Ordinal) ||
                   string.Equals(
                       configId,
                       WeaponCatalog.ChainsawId,
                       StringComparison.Ordinal) ||
                   string.Equals(
                       configId,
                       WeaponCatalog.FireAxeId,
                       StringComparison.Ordinal) ||
                   string.Equals(
                       configId,
                       WeaponCatalog.CrowbarId,
                       StringComparison.Ordinal) ||
                   string.Equals(
                       configId,
                       WeaponCatalog.MacheteId,
                       StringComparison.Ordinal) ||
                   string.Equals(
                       configId,
                       WeaponCatalog.ExtinguisherId,
                       StringComparison.Ordinal) ||
                   string.Equals(
                       configId,
                       WeaponCatalog.GrenadeLauncherId,
                       StringComparison.Ordinal) ||
                   string.Equals(
                       configId,
                       WeaponCatalog.NetGunId,
                       StringComparison.Ordinal) ||
                   string.Equals(
                       configId,
                       WeaponCatalog.RiotShieldId,
                       StringComparison.Ordinal) ||
                   IsExternalProfile(configId) ||
                   string.Equals(
                       configId,
                       WeaponCatalog.MX16A4Id,
                       StringComparison.Ordinal) ||
                   string.Equals(
                       configId,
                       WeaponCatalog.RevolverId,
                       StringComparison.Ordinal) ||
                   string.Equals(
                       configId,
                       WeaponCatalog.FlameThrowerId,
                       StringComparison.Ordinal);
        }

        /// <summary>
        /// Subscribes once to the Interactions end-of-session event. Called from the start path, so
        /// the API type is only touched after the soft dependency has already been proven present.
        /// </summary>
        private static void EnsureInteractionEndedHook()
        {
            if (_interactionEndedHooked)
                return;

            _interactionEndedHooked = true;
            try
            {
                LCInteractionAnimationAPI.InteractionEnded += OnInteractionEnded;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning(
                    "[Y4NGZWeapons.FP] interaction-ended hook failed: " + e.Message);
            }
        }

        /// <summary>
        /// The API reports why every session ended, which is what lets the rate limiter tell an
        /// external stop (a guard, a presenter failure, someone else interrupting us) apart from
        /// BetterArmory ending its own session. Stops we asked for are filtered out by
        /// <see cref="_internalStopInProgress"/> (immediate stops) and <see cref="_exitRequested"/>
        /// (the graceful exit's later natural end).
        /// </summary>
        private static void OnInteractionEnded(object sender, InteractionAnimationEndedEventArgs e)
        {
            try
            {
                if (e == null || !_activeHandle.IsValid || !e.Handle.Equals(_activeHandle))
                    return;

                if (_internalStopInProgress || _exitRequested)
                    return;

                // A foreign body owner ending the session (#660) — Interactions' own auto-stop on a
                // special interact or a ladder — is a yield, not churn. The tick's lost-session
                // branch records it; marking the handle keeps that branch's fallback from charging
                // the limiter either.
                if (ForeignBodyOwnership.TryGetOwner(e.Player, out _))
                {
                    _selfHealNotedStopHandle = _activeHandle;
                    return;
                }

                NoteExternalStop(e.StopReason.ToString());
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning(
                    "[Y4NGZWeapons.FP] interaction-ended handler threw: " + ex.Message);
            }
        }

        /// <summary>
        /// Fallback for a session observed inactive without the event having classified it, so the
        /// limiter still engages if the end notification never reached us.
        /// </summary>
        private static void NoteSessionLostIfExternal()
        {
            if (_exitRequested || !_activeHandle.IsValid)
                return;

            if (_activeHandle.Equals(_selfHealNotedStopHandle))
                return;

            NoteExternalStop("unobserved");
        }

        private static void NoteExternalStop(string stopReason)
        {
            _selfHealNotedStopHandle = _activeHandle;

            float now = Time.unscaledTime;
            float sessionSeconds = Mathf.Max(0f, now - _sessionStartedUnscaledTime);
            bool shortLived = sessionSeconds < SelfHealShortSessionSeconds;

            if (shortLived)
            {
                _selfHealConsecutiveShortStops++;
                if (_selfHealConsecutiveShortStops > 1 &&
                    _selfHealCooldownSeconds < SelfHealMaxCooldownSeconds)
                {
                    _selfHealCooldownSeconds = Mathf.Min(
                        _selfHealCooldownSeconds * 2f,
                        SelfHealMaxCooldownSeconds);
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZWeapons.FP] self_heal_backoff_escalated: frame={Time.frameCount} " +
                        $"stop_reason={stopReason} session_seconds={sessionSeconds:0.###} " +
                        $"consecutive_short_stops={_selfHealConsecutiveShortStops} " +
                        $"cooldown_seconds={_selfHealCooldownSeconds:0.###}");
                }
            }
            else
            {
                // A session that lived a while and then stopped is the intended self-heal case
                // (ladder, special interact). Charge the base cooldown only.
                _selfHealConsecutiveShortStops = 0;
                _selfHealCooldownSeconds = SelfHealBaseCooldownSeconds;
            }

            _selfHealBlockedUntilUnscaledTime = now + _selfHealCooldownSeconds;
            _selfHealDeferralLoggedThisWindow = false;

            if (!_selfHealDisabledUntilReequip &&
                _selfHealConsecutiveShortStops >= SelfHealMaxConsecutiveShortStops)
            {
                _selfHealDisabledUntilReequip = true;
                Plugin.Log?.LogWarning(
                    $"[Y4NGZWeapons.FP] self_heal_disabled_pending_reequip: frame={Time.frameCount} " +
                    $"stop_reason={stopReason} consecutive_short_stops={_selfHealConsecutiveShortStops} " +
                    $"session_seconds={sessionSeconds:0.###} " +
                    "detail='external stops keep killing short-lived sessions; waiting for a fresh equip'");
            }
            else
            {
                Plugin.Log?.LogInfo(
                    $"[Y4NGZWeapons.FP] self_heal_external_stop: frame={Time.frameCount} " +
                    $"stop_reason={stopReason} session_seconds={sessionSeconds:0.###} " +
                    $"short_lived={shortLived} consecutive_short_stops={_selfHealConsecutiveShortStops} " +
                    $"cooldown_seconds={_selfHealCooldownSeconds:0.###}");
            }
        }

        private static bool IsSelfHealAllowedNow(IY4NGZFpWeapon weapon)
        {
            if (_selfHealDisabledUntilReequip)
                return false;

            float now = Time.unscaledTime;
            if (now >= _selfHealBlockedUntilUnscaledTime)
                return true;

            if (!_selfHealDeferralLoggedThisWindow)
            {
                _selfHealDeferralLoggedThisWindow = true;
                Plugin.Log?.LogInfo(
                    $"[Y4NGZWeapons.FP] self_heal_deferred: frame={Time.frameCount} " +
                    $"weapon={weapon?.FpConfigId} " +
                    $"remaining_seconds={(_selfHealBlockedUntilUnscaledTime - now):0.###} " +
                    $"cooldown_seconds={_selfHealCooldownSeconds:0.###} " +
                    $"consecutive_short_stops={_selfHealConsecutiveShortStops}");
            }

            return false;
        }

        /// <summary>
        /// Ties the escalation to one weapon hold. Any change of held grabbable — switched away,
        /// dropped, or the hand emptied — is a fresh hold and clears the state.
        /// </summary>
        private static void TrackSelfHealHold(GrabbableObject heldObject)
        {
            if (_selfHealTrackedGrabbable == heldObject)
                return;

            _selfHealTrackedGrabbable = heldObject;
            ResetSelfHealState("held_item_changed");
        }

        private static void ResetSelfHealState(string cause)
        {
            bool wasLimiting = _selfHealDisabledUntilReequip ||
                               _selfHealConsecutiveShortStops > 0 ||
                               Time.unscaledTime < _selfHealBlockedUntilUnscaledTime;

            _selfHealBlockedUntilUnscaledTime = 0f;
            _selfHealCooldownSeconds = SelfHealBaseCooldownSeconds;
            _selfHealConsecutiveShortStops = 0;
            _selfHealDisabledUntilReequip = false;
            _selfHealDeferralLoggedThisWindow = false;
            _selfHealNotedStopHandle = InteractionAnimationHandle.Empty;

            if (wasLimiting)
            {
                Plugin.Log?.LogInfo(
                    $"[Y4NGZWeapons.FP] self_heal_state_reset: frame={Time.frameCount} " +
                    $"cause={cause} cooldown_seconds={SelfHealBaseCooldownSeconds:0.###}");
            }
        }

        private static void MarkForeignYield(PlayerControllerB player, string reason)
        {
            _foreignYield ??= new ForeignYield();
            _foreignYield.Observe(reason, player.performingEmote);
            _foreignYieldSinceUnscaledTime = Time.unscaledTime;
            _foreignYieldHeldLogged = false;
        }

        private static void ClearForeignYield()
        {
            _foreignYield = null;
            _foreignYieldSinceUnscaledTime = -1f;
            _foreignYieldHeldLogged = false;
            if (!_activeHandle.IsValid && HiddenRendererStates.Count > 0)
                RestoreHeldVisuals();
        }

        /// <summary>
        /// True while the local player's held weapon is waiting out a post-foreign-owner settle
        /// window before FP re-acquires. <see cref="ArmVisibilityOwner"/> stays neutral during this
        /// gap so First-Person View does not flash vanilla arms before the FP hold pose returns.
        /// </summary>
        internal static bool IsForeignYieldPendingFor(PlayerControllerB player, GrabbableObject item)
        {
            return _foreignYieldPending &&
                IsLocalPlayer(player) &&
                PresentsHeldWeapon(player, item);
        }

        /// <summary>
        /// The session ended without Better Armory asking. A foreign body owner (#660) ending it is a
        /// yield, re-acquired after the owner leaves and never charged to the self-heal limiter;
        /// anything else is the external stop the limiter exists for. A graceful exit that has
        /// simply finished is neither.
        /// </summary>
        private static void OnFirstPersonSessionLost(PlayerControllerB player)
        {
            if (!_exitRequested &&
                IsLocalPlayer(player) &&
                ForeignBodyOwnership.TryGetOwner(player, out string reason))
            {
                ClearInteractionState();
                MarkForeignYield(player, reason);
                ForeignBodyOwnership.LogYield(
                    ForeignBodyOwnership.KindFirstPerson, reason, "interactions-autostop", player);
                return;
            }

            NoteSessionLostIfExternal();
            ClearInteractionState();
        }

        /// <summary>
        /// True while a pending foreign yield (#660) still holds any start back: the owner left less
        /// than <see cref="ForeignBodyOwnership.ForeignOwnerSettleSeconds"/> ago, or the body's base
        /// layer is still in transition, so vanilla's own exit (seat, lever, ladder dismount, the
        /// cart's release) finishes on the vanilla controller first. Starts the settle clock on the
        /// first owner-free frame it sees; callers have already ruled a current owner out. One gate
        /// for the re-acquire tick and every direct start (equip, hotbar switch), so an equip inside
        /// the owner's exit waits exactly as the re-acquire does. False when no yield is pending.
        /// </summary>
        private static bool ForeignSettleHoldsStart(PlayerControllerB player)
        {
            if (!_foreignYieldPending)
                return false;

            bool settled = _foreignYield.Settled(Time.unscaledTime, out bool clearEmote);
            if (clearEmote)
                ClearResidualEmoteNumber(player);
            if (!settled)
                return true;

            Animator body = player.playerBodyAnimator;
            return body != null && body.IsInTransition(0);
        }

        internal static bool IsSuppressingWorldVisualsFor(PlayerControllerB player, GrabbableObject item)
        {
            if (!IsLocalPlayer(player) || item == null || item.isPocketed || item.playerHeldBy != player)
                return false;
            if (!TryGetWeapon(item, out IY4NGZFpWeapon weapon) || !IsAlive(weapon))
                return false;

            if (_activeHandle.IsValid &&
                !_exitRequested &&
                SameWeapon(_activeWeapon, weapon) &&
                !HandsToLocalThirdPerson(ArmVisibilityOwner.DecideFor(player, item)))
            {
                return true;
            }

            return _foreignYieldPending && ForeignBodyOwnership.IsCurrentItem(player, item) &&
                (!ArmVisibilityOwner.IsDebugThirdPersonActive() || player.performingEmote);
        }

        private static void ClearResidualEmoteNumber(PlayerControllerB player)
        {
            Animator body = player != null ? player.playerBodyAnimator : null;
            if (body == null)
                return;

            try
            {
                if (body.GetInteger("emoteNumber") != 0)
                    body.SetInteger("emoteNumber", 0);
            }
            catch
            {
            }
        }

        /// <summary>
        /// Re-acquires a session yielded to a foreign body owner (#660), with no re-equip, once
        /// <see cref="ForeignSettleHoldsStart"/> lets it. Not a self-heal: it never consults or
        /// charges the limiter. The <c>reacquire</c> line is written by the start itself.
        /// </summary>
        private static void TickForeignReacquire(
            PlayerControllerB player,
            GrabbableObject heldObject,
            IY4NGZFpWeapon heldWeapon)
        {
            bool holdingLiveWeapon = IsAlive(heldWeapon) && ForeignBodyOwnership.IsCurrentItem(player, heldObject);

            // Keep the uncalibrated world weapon mesh hidden while yielded in local first-person
            // so vanilla's terminal/lever exit never flashes a sideways weapon in localItemHolder
            // during the settle window. If the player switched to DebugThirdPerson or stopped
            // holding the weapon, restore it immediately.
            if (holdingLiveWeapon && (!ArmVisibilityOwner.IsDebugThirdPersonActive() || player.performingEmote))
                HideHeldVisuals(heldWeapon);
            else if (HiddenRendererStates.Count > 0)
                RestoreHeldVisuals();

            if (ForeignBodyOwnership.TryGetOwner(player, out string heldReason))
            {
                _foreignYield.Observe(heldReason, player.performingEmote);

                // A yield that never ends is otherwise silent (#746): name its owner once.
                if (!_foreignYieldHeldLogged &&
                    _foreignYieldSinceUnscaledTime >= 0f &&
                    Time.unscaledTime - _foreignYieldSinceUnscaledTime >= ForeignYieldHeldLogSeconds &&
                    IsAlive(heldWeapon) &&
                    heldObject != null &&
                    !heldObject.isPocketed)
                {
                    _foreignYieldHeldLogged = true;
                    ForeignBodyOwnership.LogYieldHeld(
                        heldReason, Time.unscaledTime - _foreignYieldSinceUnscaledTime, player);
                }

                return;
            }

            if (player.isPlayerDead)
            {
                ClearForeignYield();
                return;
            }

            // The settle runs whatever is in hand, so a weapon brought back inside the owner's exit
            // (a hotbar swap through another item, the ladder stow's restore) still waits for it.
            if (ForeignSettleHoldsStart(player))
                return;

            // Settled with no weapon in hand: nothing to re-acquire, and the next equip is ordinary.
            if (!holdingLiveWeapon)
            {
                ClearForeignYield();
                return;
            }

            // Same deferral as the self-heal: under DebugTools' "Freeze Camera Here" the
            // camera-displacement guard would stop the restarted session every tick. (Under its
            // third-person view the tick already handed the held weapon to third person.)
            if (BetterArmory.UpgradesBridge.IsDebugThirdPersonCamActive())
                return;

            ResetSelfHealState("foreign-owner-released");
            TryStartInteraction(heldWeapon, player);
            if (_activeHandle.IsValid)
                return;

            // Rejected (busy, pack missing): the yield stays pending; retry after another settle
            // window, not every frame.
            if (_foreignYieldPending)
                _foreignYield.DelayRetry(Time.unscaledTime);
        }

        private static void TickLocalPlayerLateUpdate(PlayerControllerB player)
        {
            // First, before any early return: last frame's presentation shift comes off the arms, so it never
            // outlives the tick that wrote it and the lift and bite below measure un-pushed arms.
            RestorePresentationArms();

            if (!IsEnabled())
                return;

            if (!_activeHandle.IsValid || !LCInteractionAnimationAPI.IsInteractionActive(_activeHandle))
                return;

            if (player == null || player.isPlayerDead)
                return;

            Transform propRoot = ResolvePropRoot(player);
            if (propRoot == null)
                return;

            // Before anything below reads the prop's pose. The lift rewrites the rest prop pose and
            // the bite runs straight after it on arms the restore above has un-shifted, so neither
            // accumulates; the left hand then follows the final prop, before the finger poses.
            if (_activeProfile.WallLift)
            {
                ApplyChainsawWallLift(player, propRoot);
                ApplyChainsawBite(player, propRoot);
                ReanchorChainsawLeftHand(propRoot);
                SetChainsawFpAnimatorParams();
            }

            // Profiles without a left-hand anchor child (revolver: the left hand never grips
            // the gun) keep the authored left-arm trajectory untouched.
            if (IsLeftHandGunAnchorEnabled() && !string.IsNullOrEmpty(_activeProfile.LeftHandAnchorChildName))
                ApplyLeftHandGunAnchor(player, propRoot);

            bool custom = ExternalPlayerModelSyncBridge.HasActiveCustomViewModel(player);
            ApplyStaticFingerPoses(player, propRoot);
            bool pistol = _activeProfile == X18FpProfile;
            bool launcher = _activeProfile == GrenadeLauncherFpProfile;
            bool flame = _activeProfile == FlamethrowerFpProfile;
            bool saw = _activeProfile == ChainsawFpProfile;
            bool melee = _activeProfile == FireAxeFpProfile || _activeProfile == CrowbarFpProfile ||
                         _activeProfile == MacheteFpProfile;
            if ((pistol || launcher || flame || melee || saw) && !custom && !LCInteractionAnimationAPI.TryGetActiveInteraction(
                    player, InteractionAnimationPresentationKind.PlayableOverlay, out _))
            {
                if (saw)
                {
                    // The authored grip and the bar must stay fixed. Move only the left elbow,
                    // after lift and contact have finished positioning the support wrist.
                    if (player.gameplayCamera != null && _leftHandBone != null)
                    {
                        Transform camera = player.gameplayCamera.transform;
                        float depth = Vector3.Dot(camera.forward, _leftHandBone.position - camera.position);
                        _leftSleeve.Place(_leftHandBone, camera.TransformDirection(-0.8f, -1f, 0.5f),
                            chainsawDepth: depth);
                    }
                }
                else if (melee && player.gameplayCamera != null && _rightHandBone != null)
                {
                    Transform camera = player.gameplayCamera.transform;
                    Vector3 wrist = Quaternion.Inverse(camera.rotation) * (_rightHandBone.position - camera.position);
                    var shift = _activeProfile == FireAxeFpProfile
                        ? MeleeFraming.Axe(wrist.x, wrist.y)
                        : MeleeFraming.OneHand(wrist.y, wrist.z, _activeProfile == CrowbarFpProfile);
                    ShiftPresentationArms(player, propRoot, camera.TransformDirection(shift.x, shift.y, shift.z));
                    if (_presentationArms != null)
                    {
                        bool axe = _activeProfile == FireAxeFpProfile;
                        _rightSleeve.Place(_rightHandBone, axe
                            ? camera.TransformDirection(0.55f, -1f, -0.18f)
                            : camera.TransformDirection(1f, -0.85f, 0.4f), oneHanded: !axe);
                        if (axe)
                            _leftSleeve.Place(_leftHandBone, camera.TransformDirection(-0.55f, -1f, -0.18f));
                    }
                }
                else if (!melee && player.gameplayCamera != null)
                {
                    Vector3 offset = launcher ? new Vector3(0.035f, 0.028f, 0.045f) :
                        flame ? new Vector3(0.028f, 0.012f, 0.035f) : Vector3.up * 0.055f;
                    ShiftPresentationArms(player, propRoot, player.gameplayCamera.transform.TransformDirection(offset));
                }
                if (pistol)
                    ApplyPistolStack(propRoot);
            }
            else
                _pistolFingers?.Reset();

            if (custom)
                ExternalPlayerModelSyncBridge.SyncCustomViewModelFromVanillaArms(player);

            // Last, once nothing above moves the prop again: the bar this frame shows, for the cut
            // and the owner bar pose read in the next Update (TryGetFirstPersonChainsawBar).
            if (_activeProfile == ChainsawFpProfile)
                CacheChainsawBar(player, propRoot);
        }

        // ---- Static finger-grip enforcement (round 8, 2026-07-08) ----
        // The baked clips carry finger curves with paths identical to vanilla clips, the
        // targets/arm FK from the SAME clips demonstrably animate in game, yet the in-game
        // fingers stay in the vanilla open pose (verified across opposite-sign curl bakes).
        // Until that animator mystery is solved, the grip pose is enforced directly here in
        // LateUpdate — the same post-animator glue pattern as PayloadCartController. The pose
        // data is exported by the baker (weapon-fp-finger-poses.json) and deployed alongside
        // the bundles.

        [Serializable]
        internal sealed class StaticFingerPose
        {
            // Populated by JsonUtility from the baker's export.
            public string hand = string.Empty;
            public string relativePath = string.Empty;
            public Quaternion localRotation = Quaternion.identity;
            // Sign-resolved bone-local curl axis (post-multiply convention); zero on old exports.
            public Vector3 curlAxis = Vector3.zero;
        }

        private struct FingerBinding
        {
            public Transform Bone;
            public Quaternion LocalRotation;
            public Vector3 CurlAxis;
            public bool IsLeft;
            public bool IsTip;
            public bool IsThumb;
        }

        [Serializable]
        private sealed class StaticFingerPoseFile
        {
            // "absolute" (default; static grip enforcement) or "additive" (ClosureMatch bakes:
            // the animated clip curves own the fingers, we only add the live slider deltas).
            public string mode = string.Empty;
            public StaticFingerPose[] poses = null;
        }

        private static readonly List<FingerBinding> _fingerPoseBindings = new List<FingerBinding>();
        // Final rotations computed in LateUpdate; onBeforeRender re-writes these (idempotent)
        // so additive deltas are never double-applied within a frame.
        private static readonly List<Quaternion> _fingerPoseFinal = new List<Quaternion>();

        // Live finger tuning (degrees, additive about each bone's exported curl axis; Guns
        // debug tab binds these via reflection like the prop deltas). Positive = more curl.
        public static float FingerCurlDeltaLeftLive { get; set; }
        public static float FingerTipCurlDeltaLeftLive { get; set; }
        public static float ThumbCurlDeltaLeftLive { get; set; }
        public static float FingerCurlDeltaRightLive { get; set; }
        public static float FingerTipCurlDeltaRightLive { get; set; }
        public static float ThumbCurlDeltaRightLive { get; set; }

        private static Quaternion LiveCurlDelta(in FingerBinding binding)
        {
            if (binding.CurlAxis.sqrMagnitude < 0.5f)
                return Quaternion.identity;

            float delta = binding.IsThumb
                ? (binding.IsLeft ? ThumbCurlDeltaLeftLive : ThumbCurlDeltaRightLive)
                : binding.IsTip
                    ? (binding.IsLeft ? FingerTipCurlDeltaLeftLive : FingerTipCurlDeltaRightLive)
                    : (binding.IsLeft ? FingerCurlDeltaLeftLive : FingerCurlDeltaRightLive);

            return delta == 0f ? Quaternion.identity : Quaternion.AngleAxis(delta, binding.CurlAxis);
        }

        private static Quaternion ResolveEnforcedRotation(in FingerBinding binding)
        {
            // Additive (ClosureMatch): the animator's clip curves own the fingers; only the
            // live slider deltas ride on top of whatever the animator wrote this frame.
            return _activeProfile.FingerPosesAdditive
                ? binding.Bone.localRotation * LiveCurlDelta(binding)
                : binding.LocalRotation * LiveCurlDelta(binding);
        }
        private static Transform _fingerPoseCachedLeftHand;
        private static Transform _fingerPoseCachedRightHand;
        private static float _nextFingerDiagTime;
        private static bool _onBeforeRenderHooked;
        private static bool _onBeforeRenderFireLogged;

        /// <summary>Re-applies the grip right before rendering: emote/bone-mapper mods (a
        /// scavEmoteSkeleton bone mapper is present in this profile) copy their own skeleton
        /// onto the player's bones in LateUpdate and can land after our LateUpdate write.
        /// onBeforeRender runs after every script LateUpdate, so this write is final.</summary>
        private static void OnBeforeRenderEnforceFingerPoses()
        {
            // The API may restore vanilla after PlayerControllerB.Update but before this render
            // callback. Never write a cached custom grip after the session has stopped.
            if (!_activeHandle.IsValid ||
                !LCInteractionAnimationAPI.IsInteractionActive(_activeHandle) ||
                _fingerPoseBindings.Count == 0)
                return;

            if (!_onBeforeRenderFireLogged)
            {
                _onBeforeRenderFireLogged = true;
                Plugin.Log?.LogInfo(
                    $"[Y4NGZWeapons.FP] onBeforeRender finger enforcement IS firing (bindings={_fingerPoseBindings.Count}).");
            }

            // Write the LateUpdate-computed finals (idempotent — additive deltas must not be
            // re-applied on top of an already-adjusted rotation).
            for (int i = 0; i < _fingerPoseBindings.Count && i < _fingerPoseFinal.Count; i++)
            {
                FingerBinding binding = _fingerPoseBindings[i];
                if (binding.Bone != null)
                    binding.Bone.localRotation = _fingerPoseFinal[i];
            }

            PlayerControllerB localPlayer =
                GameNetworkManager.Instance?.localPlayerController ??
                StartOfRound.Instance?.localPlayerController;
            if (localPlayer != null && ExternalPlayerModelSyncBridge.HasActiveCustomViewModel(localPlayer))
                ExternalPlayerModelSyncBridge.SyncCustomViewModelFromVanillaArms(localPlayer);
        }

        private static SupportFingerPose _pistolFingers;

        private static void ApplyPistolStack(Transform propRoot)
        {
            if (_leftHandBone == null || _rightHandBone == null)
                return;

            _pistolFingers ??= new SupportFingerPose(_leftHandBone, SupportFingerPose.Grip.Pistol);
            _pistolFingers.Apply(propRoot.rotation,
                PistolPoseTiming.Stack(Vector3.Distance(_leftHandBone.position, _rightHandBone.position)));

            // Before-render enforcement must replay the final blend, including the support pose.
            for (int i = 0; i < _fingerPoseBindings.Count && i < _fingerPoseFinal.Count; i++)
            {
                Transform bone = _fingerPoseBindings[i].Bone;
                if (bone != null)
                    _fingerPoseFinal[i] = bone.localRotation;
            }
        }

        private static void ApplyStaticFingerPoses(PlayerControllerB player, Transform propRoot)
        {
            if (!TryEnsureLeftHandGunAnchorCache(player, propRoot))
                return;

            EnsureFingerPosesLoaded();
            if (_activeProfile.FingerPoses == null || _activeProfile.FingerPoses.Length == 0)
                return;

            if (_fingerPoseCachedLeftHand != _leftHandBone || _fingerPoseCachedRightHand != _rightHandBone)
            {
                RebuildFingerPoseBindings(player);
                // A full SkinnedMeshRenderer scan and five log lines per equip: diagnostics only.
                if (FingerCurlDiagnostics)
                    LogFingerSkinningDiagnostics(player);
            }

            if (!_onBeforeRenderHooked)
            {
                _onBeforeRenderHooked = true;
                Application.onBeforeRender += OnBeforeRenderEnforceFingerPoses;
            }

            bool diag = FingerCurlDiagnostics && Time.time >= _nextFingerDiagTime;
            if (diag)
                _nextFingerDiagTime = Time.time + LeftHandGunAnchorDiagIntervalSeconds;

            if (diag)
                Plugin.Log?.LogInfo(
                    "[Y4NGZWeapons.FP] finger-curl-live: " +
                    $"L curl={FingerCurlDeltaLeftLive:0.#} tip={FingerTipCurlDeltaLeftLive:0.#} thumb={ThumbCurlDeltaLeftLive:0.#} | " +
                    $"R curl={FingerCurlDeltaRightLive:0.#} tip={FingerTipCurlDeltaRightLive:0.#} thumb={ThumbCurlDeltaRightLive:0.#}");

            while (_fingerPoseFinal.Count < _fingerPoseBindings.Count)
                _fingerPoseFinal.Add(Quaternion.identity);

            for (int i = 0; i < _fingerPoseBindings.Count; i++)
            {
                FingerBinding binding = _fingerPoseBindings[i];
                if (binding.Bone == null)
                    continue;

                Quaternion final = ResolveEnforcedRotation(binding);
                _fingerPoseFinal[i] = final;
                binding.Bone.localRotation = final;
            }
        }

        internal static FpWeaponProfile GetLoadedFingerPoseProfile(string configId)
        {
            if (string.IsNullOrEmpty(configId))
                return null;

            FpWeaponProfile matched = null;
            foreach (FpWeaponProfile candidate in FpProfiles)
            {
                if (string.Equals(candidate.ConfigId, configId, StringComparison.Ordinal))
                {
                    matched = candidate;
                    break;
                }
            }

            if (matched == null)
            {
                for (int i = 0; i < _externalProfiles.Count; i++)
                {
                    if (string.Equals(_externalProfiles[i].ConfigId, configId, StringComparison.Ordinal))
                    {
                        matched = _externalProfiles[i];
                        break;
                    }
                }
            }

            if (matched == null)
                return null;

            EnsureFingerPosesLoadedFor(matched);
            return matched;
        }

        internal static Quaternion ComputeEnforcedFingerRotation(
            FpWeaponProfile profile,
            StaticFingerPose pose,
            Quaternion currentBoneLocalRotation)
        {
            if (profile == null || pose == null)
                return currentBoneLocalRotation;

            int slash = pose.relativePath != null ? pose.relativePath.LastIndexOf('/') : -1;
            string leafName = slash >= 0 ? pose.relativePath.Substring(slash + 1) : (pose.relativePath ?? string.Empty);
            var binding = new FingerBinding
            {
                Bone = null,
                LocalRotation = pose.localRotation,
                CurlAxis = pose.curlAxis,
                IsLeft = string.Equals(pose.hand, "hand.L", StringComparison.Ordinal),
                IsTip = leafName.EndsWith(".001", StringComparison.Ordinal),
                IsThumb = pose.relativePath != null && pose.relativePath.StartsWith("finger1", StringComparison.Ordinal),
            };

            return profile.FingerPosesAdditive
                ? currentBoneLocalRotation * LiveCurlDelta(binding)
                : binding.LocalRotation * LiveCurlDelta(binding);
        }

        private static void EnsureFingerPosesLoaded()
        {
            EnsureFingerPosesLoadedFor(_activeProfile);
        }

        private static void EnsureFingerPosesLoadedFor(FpWeaponProfile profile)
        {
            if (profile == null || profile.FingerPosesLoadAttempted)
                return;

            profile.FingerPosesLoadAttempted = true;
            // A profile that names no file has no finger poses (#543): nothing to load, nothing to warn.
            if (string.IsNullOrEmpty(profile.FingerPosesFileName))
                return;

            try
            {
                string path = Path.Combine(profile.AssetRoot ?? GetConsumerAssetRoot(), profile.FingerPosesFileName);
                if (!File.Exists(path))
                {
                    Plugin.Log?.LogWarning("[Y4NGZWeapons.FP] finger poses file not found (grip enforcement disabled): " + path);
                    return;
                }

                StaticFingerPoseFile file = JsonUtility.FromJson<StaticFingerPoseFile>(File.ReadAllText(path));
                profile.FingerPoses = file?.poses;
                profile.FingerPosesAdditive = string.Equals(file?.mode, "additive", StringComparison.OrdinalIgnoreCase);
                Plugin.Log?.LogInfo(
                    $"[Y4NGZWeapons.FP] finger poses loaded ({profile.ConfigId}): {(profile.FingerPoses?.Length ?? 0)} mode={(profile.FingerPosesAdditive ? "additive" : "absolute")}");
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning("[Y4NGZWeapons.FP] finger poses load failed: " + ex.Message);
                profile.FingerPoses = null;
            }
        }

        private static void RebuildFingerPoseBindings(PlayerControllerB player)
        {
            _fingerPoseBindings.Clear();
            _fingerPoseFinal.Clear();
            _fingerPoseCachedLeftHand = _leftHandBone;
            _fingerPoseCachedRightHand = _rightHandBone;

            // Only touch bones used by the local first-person renderer. Matching names across
            // the whole player used to write the grip into the third-person body, humanoid,
            // and emote skeletons (80 bindings for a 20-bone pose), corrupting vanilla poses.
            Transform[] firstPersonBones = player != null && player.thisPlayerModelArms != null
                ? player.thisPlayerModelArms.bones
                : Array.Empty<Transform>();

            foreach (StaticFingerPose pose in _activeProfile.FingerPoses)
            {
                if (pose == null || string.IsNullOrEmpty(pose.relativePath))
                    continue;

                int slash = pose.relativePath.LastIndexOf('/');
                string leafName = slash >= 0 ? pose.relativePath.Substring(slash + 1) : pose.relativePath;

                foreach (Transform candidate in firstPersonBones)
                {
                    if (candidate != null && string.Equals(candidate.name, leafName, StringComparison.Ordinal))
                        _fingerPoseBindings.Add(new FingerBinding
                        {
                            Bone = candidate,
                            LocalRotation = pose.localRotation,
                            CurlAxis = pose.curlAxis,
                            IsLeft = string.Equals(pose.hand, "hand.L", StringComparison.Ordinal),
                            IsTip = leafName.EndsWith(".001", StringComparison.Ordinal),
                            IsThumb = pose.relativePath.StartsWith("finger1", StringComparison.Ordinal),
                        });
                }
            }

            Plugin.Log?.LogInfo(
                $"[Y4NGZWeapons.FP] finger pose bindings resolved: {_fingerPoseBindings.Count} transforms " +
                $"from {_activeProfile.FingerPoses.Length} poses (local FP renderer bones only).");
        }

        /// <summary>One-shot root-cause evidence: which SkinnedMeshRenderers reference a
        /// finger2.R bone, and WHICH instance — tells us what skeleton the visible FP glove
        /// is actually skinned to.</summary>
        private static void LogFingerSkinningDiagnostics(PlayerControllerB player)
        {
            if (player == null)
                return;

            try
            {
                foreach (SkinnedMeshRenderer smr in player.gameObject.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                {
                    Transform[] bones = smr.bones;
                    if (bones == null)
                        continue;
                    for (int i = 0; i < bones.Length; i++)
                    {
                        Transform bone = bones[i];
                        if (bone == null || !string.Equals(bone.name, "finger2.R", StringComparison.Ordinal))
                            continue;
                        Plugin.Log?.LogInfo(
                            "[Y4NGZWeapons.FP] finger-skin-diag: smr=" + BuildPathUnder(player.transform, smr.transform) +
                            " enabled=" + smr.enabled + " boneInstance=" + bone.GetInstanceID() +
                            " bonePath=" + BuildPathUnder(player.transform, bone));
                    }
                }

                foreach (FingerBinding binding in _fingerPoseBindings)
                {
                    if (binding.Bone != null && string.Equals(binding.Bone.name, "finger2.R", StringComparison.Ordinal))
                        Plugin.Log?.LogInfo(
                            "[Y4NGZWeapons.FP] finger-skin-diag: ENFORCING instance=" + binding.Bone.GetInstanceID() +
                            " path=" + BuildPathUnder(player.transform, binding.Bone));
                }
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning("[Y4NGZWeapons.FP] finger-skin-diag failed: " + ex.Message);
            }
        }

        private static string BuildPathUnder(Transform root, Transform node)
        {
            if (node == null)
                return "(null)";
            var segments = new List<string>();
            Transform current = node;
            while (current != null && current != root)
            {
                segments.Add(current.name);
                current = current.parent;
            }
            segments.Reverse();
            return string.Join("/", segments);
        }

        // A parked session is deliberately absent from IsInteractionActive. Keep its
        // handle until resume or explicitly cancel it before the item leaves the hand.
        private static bool IsSessionSuspended() =>
            LCInteractionAnimationAPI.TryGetInteractionInfo(_activeHandle, out InteractionAnimationSessionInfo info) &&
            info.IsSuspended;

        private static bool HasActiveInteractionFor(IY4NGZFpWeapon weapon, PlayerControllerB player)
        {
            if (!_activeHandle.IsValid)
                return false;

            if (!LCInteractionAnimationAPI.IsInteractionActive(_activeHandle))
            {
                if (!IsSessionSuspended())
                    OnFirstPersonSessionLost(player);
                return false;
            }

            return !_exitRequested && SameWeapon(_activeWeapon, weapon) && IsLocalPlayer(player);
        }

        private static void TryStartInteraction(IY4NGZFpWeapon weapon, PlayerControllerB player)
        {
            if (!IsEnabled() || !IsAlive(weapon) || player == null || player.isPlayerDead)
                return;

            // Never take the body from a foreign owner (#660). The yield is recorded once, not on
            // every refused call; the no-handle tick re-acquires after the owner leaves.
            if (ForeignBodyOwnership.TryGetOwner(player, out string ownerReason))
            {
                bool stopped = StopForForeignOwner(player, ownerReason);
                if (stopped || !_foreignYieldPending)
                {
                    MarkForeignYield(player, ownerReason);
                    ForeignBodyOwnership.LogYield(
                        ForeignBodyOwnership.KindFirstPerson, ownerReason, "start", player);
                }
                else
                {
                    _foreignYield.Observe(ownerReason, player.performingEmote);
                }

                if (!ArmVisibilityOwner.IsDebugThirdPersonActive() ||
                    string.Equals(ownerReason, ForeignBodyOwnership.ReasonEmote, StringComparison.Ordinal))
                    HideHeldVisuals(weapon);
                return;
            }

            // Inside a yield's settle (#660) a direct start (an equip or hotbar switch right after
            // the owner left) waits like the re-acquire does. The pending yield stays armed for the
            // weapon now in hand and TickForeignReacquire starts it once settled.
            if (ForeignSettleHoldsStart(player))
            {
                if (!ArmVisibilityOwner.IsDebugThirdPersonActive() || player.performingEmote)
                    HideHeldVisuals(weapon);
                return;
            }

            if (_activeHandle.IsValid)
            {
                if (LCInteractionAnimationAPI.IsInteractionActive(_activeHandle) || IsSessionSuspended())
                {
                    if (!_exitRequested && SameWeapon(_activeWeapon, weapon))
                    {
                        Plugin.Log?.LogDebug(
                            $"[Y4NGZWeapons.FP] equip skipped ({weapon.FpConfigId}): same weapon session already active");
                        HideHeldVisuals(weapon);
                        return;
                    }

                    // Hotbar away/back can re-equip inside the old interaction's 0.3 s
                    // graceful-exit window. Ignoring EquipItem here leaves that old session
                    // free to restore vanilla/open-hand state over the newly equipped gun.
                    // Stop and clear synchronously, then start the requested weapon below;
                    // both operations occur in the same postfix, before another render.
                    StopInteractionImmediate(InteractionAnimationStopReason.Interrupted);
                }
                else
                {
                    ClearInteractionState();
                }
            }

            _activeProfile = ProfileFor(weapon);

            if (!EnsurePackRegistered())
                return;

            EnsureInteractionEndedHook();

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
                PackId = _activeProfile.PackId,
                InteractionId = _activeProfile.InteractionId,
                ConflictPolicy = InteractionAnimationConflictPolicy.PreemptByPriority,
                Priority = InteractionAnimationPriority.HeldItem,
                SuspendWhenPreempted = true,
                ResumeSettleSeconds = 0.35f,
            };

            if (!LCInteractionAnimationAPI.TryStartInteraction(request, out InteractionAnimationHandle handle, out string reason))
            {
                if (!_startFailureLogged)
                {
                    _startFailureLogged = true;
                    Plugin.Log?.LogWarning("[Y4NGZWeapons.FP] start rejected: " + reason);
                }

                return;
            }

            Plugin.ReloadWeaponFpPropConfig();
            _activeHandle = handle;
            // The first start after a yield is its re-acquire (#660), whichever path reached it.
            if (_foreignYieldPending)
            {
                ForeignBodyOwnership.LogReacquire(
                    ForeignBodyOwnership.KindFirstPerson, _foreignYield.Reason, player);
                ClearForeignYield();
            }
            _activeWeapon = weapon;
            _sessionStartedUnscaledTime = Time.unscaledTime;
            RestoreMuzzleParticleTransform();
            ResetPropAttachState();
            ResetLeftHandGunAnchorState();
            _startFailureLogged = false;
            _armsTriggerRejectionLogged = false;
            HideHeldVisuals(weapon);
            TryPlayEquipDraw(player);
        }

        private static void TryPlayEquipDraw(PlayerControllerB player)
        {
            FpWeaponProfile profile = _activeProfile;
            if (profile == null || string.IsNullOrWhiteSpace(profile.ArmsDrawTrigger))
                return;

            Plugin.Log?.LogDebug($"[Y4NGZWeapons.FP] equip draw ({profile.ConfigId})");

            // The session has already evaluated Empty -> Hold. Enter the authored draw
            // now, including on a late equip, before that hold can reach the camera.
            if (!EquipDraw.TryEnter(player.playerBodyAnimator, profile.ArmsDrawLayer))
                FireArmsTrigger(profile.ArmsDrawTrigger, "equip draw", warnOnce: false);
            if (!string.IsNullOrWhiteSpace(profile.PropDrawTrigger))
            {
                Animator prop = ResolvePropAnimator(player);
                if (prop != null && !EquipDraw.TryEnter(prop, "Base Layer"))
                    prop.SetTrigger(profile.PropDrawTrigger);
            }
        }

        private static void FireArmsTrigger(string triggerName, string action, bool warnOnce = true)
        {
            if (LCInteractionAnimationAPI.TryFireInteractionTrigger(_activeHandle, triggerName))
                return;

            if (warnOnce)
            {
                if (_armsTriggerRejectionLogged)
                    return;
                _armsTriggerRejectionLogged = true;
            }

            Plugin.Log?.LogWarning(
                $"[Y4NGZWeapons.FP] arms trigger rejected: {_activeProfile.ConfigId} {triggerName} " +
                $"({action}); session inactive or trigger missing");
        }

        private static void BeginInteractionExit(IY4NGZFpWeapon weapon)
        {
            if (!SameWeapon(weapon, _activeWeapon) || !_activeHandle.IsValid)
            {
                if (IsAlive(weapon) && _heldVisualsOwner != null && _heldVisualsOwner == weapon.FpGrabbable.gameObject)
                    RestoreHeldVisuals(forceVisible: false);
                return;
            }

            if (_exitRequested)
                return;

            if (!LCInteractionAnimationAPI.IsInteractionActive(_activeHandle))
            {
                if (IsSessionSuspended())
                    StopInteractionImmediate(InteractionAnimationStopReason.Interrupted);
                else
                    ClearInteractionState();
                return;
            }

            if (!LCInteractionAnimationAPI.TryBeginInteractionExit(_activeHandle, out string reason))
            {
                Plugin.Log?.LogWarning("[Y4NGZWeapons.FP] graceful exit rejected: " + reason);
                bool previousInternal = _internalStopInProgress;
                _internalStopInProgress = true;
                try
                {
                    LCInteractionAnimationAPI.TryStopInteraction(_activeHandle, InteractionAnimationStopReason.Requested);
                    ClearInteractionState();
                }
                finally
                {
                    _internalStopInProgress = previousInternal;
                }
            }
            else
            {
                _exitRequested = true;
            }

            ResetSelfHealState("betterarmory_exit");
        }

        /// <summary>
        /// Ends the first-person session on the drop frame when the weapon leaves the hand for
        /// the world.
        ///
        /// A discard is not a pocket. Vanilla's <c>DiscardItem</c> re-materialises the real
        /// weapon where it lands, so the graceful 0.3 s exit that <see cref="PocketItem_Postfix"/>
        /// starts would keep the cloned interaction prop parented to hand.R for that whole
        /// window — and frozen, because the movement parameter stops updating once the exit is
        /// requested — leaving the player looking at the gun on the floor and a motionless copy
        /// in the hand until the session's Stop finally destroys the clone. Stopping outright,
        /// the same mechanism <see cref="StopForHeldItemStow"/> uses, retires clone and session
        /// together in the postfix's own frame.
        ///
        /// <see cref="PocketItem_Postfix"/> deliberately keeps the graceful path: a holstered
        /// item's real renderers stay hidden by design, so nothing doubles up there.
        /// </summary>
        private static void StopForDiscard(IY4NGZFpWeapon weapon)
        {
            // Mirrors BeginInteractionExit's guards: only the session's own weapon may end it,
            // and a session that is already gone (or was never started, e.g. the Interactions
            // soft dependency is absent so no handle was ever issued) has nothing to stop.
            // An exit already requested for this weapon still lands here: the immediate stop
            // supersedes the in-flight graceful blend, which is exactly the desired outcome.
            if (!SameWeapon(weapon, _activeWeapon) || !_activeHandle.IsValid)
            {
                if (IsAlive(weapon) && _heldVisualsOwner != null && _heldVisualsOwner == weapon.FpGrabbable.gameObject)
                    RestoreHeldVisuals(forceVisible: true);
                return;
            }

            string configId = weapon.FpConfigId;

            // forceVisible: a discarded item is never pocketed, so RestoreHeldVisuals' keepHidden
            // branch must not fire — the real weapon has to come back on in the world this frame.
            StopInteractionImmediate(InteractionAnimationStopReason.Interrupted, forceVisible: true);

            Plugin.Log?.LogInfo(
                $"[Y4NGZWeapons.FP] discard_exit_stopped: frame={Time.frameCount} " +
                $"weapon={configId} immediate=true");
        }

        /// <summary>
        /// Drops this player's first-person session at once so a held-item stow hands the body
        /// straight back to vanilla.
        ///
        /// <see cref="PocketItem_Postfix"/> alone is not enough: it starts the GRACEFUL exit, so
        /// the session stays active for its blend and keeps holding the API's body-animator and
        /// local-arms leases. An ability that stows and then starts its own interaction in the
        /// same frame is rejected as busy by those leases and falls back to vanilla animator
        /// triggers on the weapon's shell controller.
        /// </summary>
        internal static void StopForHeldItemStow(PlayerControllerB player)
        {
            if (!IsLocalPlayer(player))
                return;
            if (!_activeHandle.IsValid)
            {
                if (HiddenRendererStates.Count > 0)
                    RestoreHeldVisuals();
                return;
            }

            StopInteractionImmediate(InteractionAnimationStopReason.Interrupted);
        }

        /// <summary>
        /// Ends the local player's first-person session at once because a foreign owner
        /// (<see cref="ForeignBodyOwnership"/>, #660) is taking the body, and marks it for
        /// re-acquire. The stop is immediate for the same reason as the stow's: the owner writes
        /// the body animator in the same frame. Returns false when there was no session to stop.
        /// A session already in its graceful exit is stopped but not re-acquired.
        /// </summary>
        internal static bool StopForForeignOwner(PlayerControllerB player, string reason)
        {
            if (!_activeHandle.IsValid || !IsLocalPlayer(player))
                return false;

            bool wasExiting = _exitRequested;
            IY4NGZFpWeapon yieldedWeapon = _activeWeapon;
            StopInteractionImmediate(InteractionAnimationStopReason.Interrupted);
            if (!wasExiting)
            {
                MarkForeignYield(player, reason);
                if (IsAlive(yieldedWeapon) && ForeignBodyOwnership.IsCurrentItem(player, yieldedWeapon.FpGrabbable) &&
                    (!ArmVisibilityOwner.IsDebugThirdPersonActive() ||
                     string.Equals(reason, ForeignBodyOwnership.ReasonEmote, StringComparison.Ordinal)))
                {
                    HideHeldVisuals(yieldedWeapon);
                }
            }
            return true;
        }

        private static void StopInteractionImmediate(
            InteractionAnimationStopReason reason,
            bool forceVisible = false)
        {
            bool previousInternal = _internalStopInProgress;
            _internalStopInProgress = true;
            try
            {
                if (_activeHandle.IsValid)
                    LCInteractionAnimationAPI.TryStopInteraction(_activeHandle, reason);

                ClearInteractionState(forceVisible);
            }
            finally
            {
                _internalStopInProgress = previousInternal;
            }

            // A stop BetterArmory asked for says nothing about external churn: clear the limiter so
            // the next legitimate self-heal is not charged for someone else's history. A pending
            // foreign yield goes with it; StopForForeignOwner re-marks its own afterwards, and the
            // no-handle tick re-arms one for any weapon still in hand under an owner.
            ClearForeignYield();
            ResetSelfHealState("betterarmory_stop");
        }

        private static void ClearInteractionState(bool forceVisible = false)
        {
            // The restore steps read _activeWeapon, so it cannot be released first. Release it in
            // finally instead: a restore that throws on a destroyed weapon (the post-disconnect
            // case, #411) must not leave the stale reference for the per-frame tick to hit again.
            try
            {
                RestoreHeldVisuals(forceVisible);
                RestoreMuzzleParticleTransform();
            }
            finally
            {
                _activeHandle = InteractionAnimationHandle.Empty;
                _activeWeapon = null;
                ResetPropAttachState();
                ResetLeftHandGunAnchorState();
                _exitRequested = false;
            }
        }

        private static bool EnsurePackRegistered()
        {
            FpWeaponProfile profile = _activeProfile;
            if (profile.PackRegistered)
                return true;

            if (profile.ManifestMissingPermanent)
                return false;

            string assetRootPath = profile.AssetRoot ?? GetConsumerAssetRoot();
            string manifestPath = Path.Combine(assetRootPath, profile.ManifestFileName);
            if (!File.Exists(manifestPath))
            {
                profile.ManifestMissingPermanent = true;
                if (!profile.MissingManifestLogged)
                {
                    profile.MissingManifestLogged = true;
                    Plugin.Log?.LogWarning("[Y4NGZWeapons.FP] manifest not found: " + manifestPath);
                }

                return false;
            }

            string manifestJson;
            try
            {
                manifestJson = File.ReadAllText(manifestPath);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning("[Y4NGZWeapons.FP] manifest read failed: " + ex.Message);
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
                        ManifestJson = manifestJson
                    }
                }
            };

            if (!LCInteractionAnimationAPI.TryRegisterInteractionPack(pack, out string reason))
            {
                if (string.Equals(reason, "pack_already_registered", StringComparison.OrdinalIgnoreCase))
                {
                    profile.PackRegistered = true;
                    return true;
                }

                if (!profile.RegistrationFailureLogged)
                {
                    profile.RegistrationFailureLogged = true;
                    Plugin.Log?.LogWarning("[Y4NGZWeapons.FP] pack registration failed: " + reason);
                }

                return false;
            }

            profile.PackRegistered = true;
            profile.RegistrationFailureLogged = false;
            Plugin.Log?.LogInfo($"[Y4NGZWeapons.FP] registered {profile.PackDisplayName} animation pack.");
            return true;
        }

        private static string GetConsumerAssetRoot()
        {
            return Path.GetDirectoryName(typeof(Plugin).Assembly.Location) ?? string.Empty;
        }

        private static void FirePropTrigger(PlayerControllerB player, string triggerName)
        {
            Animator animator = ResolvePropAnimator(player);
            if (animator == null || string.IsNullOrWhiteSpace(triggerName))
                return;

            animator.SetTrigger(triggerName);
        }

        /// <summary>
        /// Show or hide the round seated in the LOCAL player's live first-person prop for
        /// <paramref name="weapon"/>: every renderer under the prop's <paramref name="seatNodes"/>
        /// (<see cref="WeaponPropAnimation.FindSeatRenderers"/>), the same prop
        /// <see cref="FirePropTrigger"/> drives. No-op when the weapon is not this client's active
        /// first-person weapon, the prop is not resolved, or the prop has none of the seat nodes.
        /// Cheap per frame: the seat is looked up once per prop instance, a missing prop is
        /// searched for at most every <see cref="PropRetrySeconds"/>, and renderers are touched
        /// only when the requested state changes.
        /// </summary>
        internal static void SetPropSeatVisible(Y4NGZWeaponBase weapon, string[] seatNodes, bool visible)
        {
            if (!_activeHandle.IsValid || _exitRequested || !SameWeapon(_activeWeapon, weapon))
                return;

            PlayerControllerB player = weapon.playerHeldBy;
            if (!IsLocalPlayer(player))
                return;

            Transform propRoot = ResolvePropRootThrottled(player);
            if (propRoot == null)
                return;

            if (propRoot != _seatPropRoot)
            {
                _seatPropRoot = propRoot;
                _seatPropRenderers = WeaponPropAnimation.FindSeatRenderers(propRoot, seatNodes);
                _seatPropVisibleKnown = false;
            }

            if (_seatPropRenderers == null ||
                (_seatPropVisibleKnown && _seatPropVisible == visible))
                return;

            WeaponPropAnimation.ApplySeatVisible(_seatPropRenderers, visible);
            _seatPropVisible = visible;
            _seatPropVisibleKnown = true;
        }

        private static Animator ResolvePropAnimator(PlayerControllerB player)
        {
            Transform propRoot = ResolvePropRoot(player);
            if (propRoot == null)
                return null;

            if (_propAnimator == null)
                _propAnimator = propRoot.GetComponentInChildren<Animator>(true);

            return _propAnimator;
        }

        public static string GetPropTuningSummary()
        {
            GetEffectivePropTuning(out Vector3 posDelta, out Vector3 rotDelta, out float scaleMult);
            return "pos=" + WeaponFirstPersonAnimationLogFormat.Vector(posDelta)
                + " rot=" + WeaponFirstPersonAnimationLogFormat.Vector(rotDelta)
                + " scale=" + WeaponFirstPersonAnimationLogFormat.Float(scaleMult);
        }

        public static void PersistLiveTuningToConfig()
        {
            if (Plugin.WeaponsFpPropPosDelta != null)
                Plugin.WeaponsFpPropPosDelta.Value = WeaponFirstPersonAnimationLogFormat.VectorCsv(PropPosDeltaLive);
            if (Plugin.WeaponsFpPropRotDelta != null)
                Plugin.WeaponsFpPropRotDelta.Value = WeaponFirstPersonAnimationLogFormat.VectorCsv(PropRotDeltaLive);
            if (Plugin.WeaponsFpPropScaleMult != null)
                Plugin.WeaponsFpPropScaleMult.Value = PropScaleMultLive;

            Plugin.ReloadWeaponFpPropConfig();
            // The entries write through only when BetterArmory.dev.cfg exists (#820); without it they
            // hold the values in memory, and the log must not claim a file write that never happened.
            bool persisted = Plugin.DevConfig != null && File.Exists(Plugin.DevConfig.ConfigFilePath);
            Plugin.Log?.LogInfo(
                (persisted
                    ? "[Y4NGZWeapons.FP] persisted live prop tuning to " + Plugin.DevConfigFileName + ": pos="
                    : "[Y4NGZWeapons.FP] kept live prop tuning in memory for this session (no "
                        + Plugin.DevConfigFileName + " loaded): pos=")
                + WeaponFirstPersonAnimationLogFormat.Vector(PropPosDeltaLive)
                + " rot="
                + WeaponFirstPersonAnimationLogFormat.Vector(PropRotDeltaLive)
                + " scale="
                + WeaponFirstPersonAnimationLogFormat.Float(PropScaleMultLive));
        }

        private static void GetEffectivePropTuning(out Vector3 posDelta, out Vector3 rotDelta, out float scaleMult)
        {
            if (PropTuningLiveOverride)
            {
                posDelta = PropPosDeltaLive;
                rotDelta = PropRotDeltaLive;
                scaleMult = PropScaleMultLive;
                return;
            }

            posDelta = Plugin.WeaponsFpPropPosDeltaValue;
            rotDelta = Plugin.WeaponsFpPropRotDeltaValue;
            scaleMult = Plugin.WeaponsFpPropScaleMultValue;
        }

        private static void ApplyPropTuning(Transform propRoot)
        {
            if (propRoot == null)
                return;

            ComputeTunedPropPose(out Vector3 localPosition, out Quaternion localRotation, out Vector3 localScale);
            propRoot.localPosition = localPosition;
            propRoot.localRotation = localRotation;
            propRoot.localScale = localScale;
        }

        /// <summary>The prop's local pose with the effective tuning applied: what
        /// <see cref="ApplyPropTuning"/> writes, and what the wall lift starts from.</summary>
        private static void ComputeTunedPropPose(
            out Vector3 localPosition, out Quaternion localRotation, out Vector3 localScale)
        {
            GetEffectivePropTuning(out Vector3 posDelta, out Vector3 rotDelta, out float scaleMult);
            localPosition = _propBaseLocalPosition + posDelta;
            localRotation = _propBaseLocalRotation * Quaternion.Euler(rotDelta);
            localScale = _propBaseLocalScale * scaleMult;
        }

        /// <summary>
        /// The chainsaw's first-person wall lift (#531 P4, #765 W9-B/W10-2), vanilla's hands-on-wall
        /// idea for a long bar: as the bar meets a wall, counter or ledge the saw tilts about the right
        /// hand toward clearing what it met, idle or revving, up to the cap (45 degrees Idle, 35 revving,
        /// <see cref="ChainsawRules.WallLiftCapDegrees"/>), so the handle stays in the grip. The contact
        /// block (<see cref="ChainsawFirstPersonContact.Step"/>, later in the same LateUpdate) pulls the
        /// arms back along the lifted bar for the rest; a wall nearer than the documented residual
        /// (docs/weapons/28-chainsaw-poses.md) still clips. From the LateUpdate tick, after the
        /// animator has posed the hands and before anything reads the prop's pose.
        ///
        /// <b>Never accumulates; no feedback.</b> It first writes the unlifted rest pose exactly as
        /// <see cref="ApplyPropTuning"/> does (<see cref="ComputeTunedPropPose"/>), records the left
        /// hand in that rest frame for <see cref="ReanchorChainsawLeftHand"/>, and probes from the
        /// rest pose (<see cref="ProbeChainsawWallLiftTarget"/>) before it rotates, so the target
        /// never measures its own lift and a frame whose Update postfix did not run starts from the
        /// same rest pose as one whose did.
        ///
        /// <see cref="ChainsawRules.StepWallLift"/> eases toward the target, capped lower while the
        /// saw revs (<see cref="_chainsawRevving"/>, <see cref="ChainsawRules.WallLiftCapDegrees"/>)
        /// so a revving bar stays reachable for cutting. The prop turns about the camera's right
        /// axis, pivoting on its parent (the <c>hand.R</c> bone). Unity is left-handed:
        /// AngleAxis(+90, right) turns forward into down, so the angle is negated to lift the bar.
        /// Local player only by construction (the LateUpdate tick is); other players see it through
        /// <see cref="TryGetChainsawLiftFraction"/>. No allocation, no per-frame logging.
        /// </summary>
        private static void ApplyChainsawWallLift(PlayerControllerB player, Transform propRoot)
        {
            ComputeTunedPropPose(out Vector3 localPosition, out Quaternion localRotation, out Vector3 localScale);
            propRoot.localPosition = localPosition;
            propRoot.localRotation = localRotation;
            propRoot.localScale = localScale;
            _chainsawLeftHandRestValid = false;

            Camera camera = player.gameplayCamera;
            Transform parent = propRoot.parent;
            if (camera == null || parent == null)
            {
                _chainsawWallLift = 0f;
                return;
            }

            // The left hand on the rest pose, before the lift or the contact pose moves the prop.
            if (TryEnsureLeftHandGunAnchorCache(player, propRoot))
            {
                Transform leftHand = _leftHandBone;
                _chainsawLeftHandRestLocal = propRoot.InverseTransformPoint(leftHand.position);
                _chainsawLeftHandRestLocalRotation = Quaternion.Inverse(propRoot.rotation) * leftHand.rotation;
                _chainsawLeftHandRestValid = true;
            }

            Transform view = camera.transform;
            bool revving = _chainsawRevving;
            // The bar seats are landmark-frame values; a prop that failed the frame check stays level.
            float target = _propRootIsLandmarkFrame
                ? ProbeChainsawWallLiftTarget(player, propRoot, parent.position, view, revving)
                : 0f;

            _chainsawWallLift = ChainsawRules.StepWallLift(_chainsawWallLift, target, Time.deltaTime, revving);
            if (_chainsawWallLift <= 0.01f)
                return;

            Quaternion parentRotation = parent.rotation;
            Quaternion lift = Quaternion.AngleAxis(-_chainsawWallLift, view.right);
            Quaternion localLift = Quaternion.Inverse(parentRotation) * lift * parentRotation;
            propRoot.localPosition = localLift * localPosition;
            propRoot.localRotation = localLift * localRotation;
        }

        /// <summary>
        /// The wall lift's target in degrees (#765 W9-B), probed from the prop's REST pose: exactly
        /// three queries on the world contact's mask (<see cref="ChainsawDriver.WorldContactLayerMask"/>,
        /// triggers ignored), all NonAlloc into <see cref="ChainsawWallLiftHits"/>:
        /// <list type="number">
        /// <item>a sphere of the bar's half-height (<see cref="ChainsawRules.WallLiftProbeRadiusMetres"/>)
        /// cast along the bar from its base, the start pulled back toward the eye plane
        /// (<see cref="ChainsawRules.PullBackToEyePlane"/>) so it starts in front of a wall the base is
        /// already through;</item>
        /// <item>a ray straight down onto the tip from <see cref="ChainsawRules.WallLiftDownRayMetres"/>
        /// above it, for a counter or ledge top the tip is buried in or hovers just above;</item>
        /// <item>a ray along the camera's forward from the base, pulled back the same way, for a wall
        /// met head-on.</item>
        /// </list>
        /// Every hit not on the holder or the held weapon is solved for the smallest lift whose rest
        /// tip clears its plane (<see cref="ChainsawRules.SolveLiftDegrees"/>, about the camera's left
        /// axis through <paramref name="pivot"/>, the <c>hand.R</c> bone), and the target is the
        /// largest; no hit is 0. The down ray answers to the sphere cast (#765 W9-BE,
        /// <see cref="SolveChainsawWallLiftDownHits"/>): a top above the rest tip counts only on a
        /// collider the bar enters, so a shelf over a tip in open air lifts nothing, and a top that
        /// counts replaces the sphere's hit on the same collider, so a counter lifts the bar just
        /// clear of its top instead of off its front face as a wall would. While already lifted the
        /// probe reaches and clears a little further (<see cref="ChainsawRules.IsWallLifted"/>), so
        /// the bar does not flutter at an edge. A degenerate bar runs no query. No allocation.
        /// </summary>
        private static float ProbeChainsawWallLiftTarget(
            PlayerControllerB player, Transform propRoot, Vector3 pivot, Transform view, bool revving)
        {
            Vector3 barBase = propRoot.TransformPoint(ChainsawBarBaseLocal);
            Vector3 barTip = propRoot.TransformPoint(ChainsawBarTipLocal);
            Vector3 bar = barTip - barBase;
            float barLength = bar.magnitude;
            if (!(barLength > 1e-3f))
                return 0f;

            Vector3 barDirection = bar / barLength;
            Vector3 forward = view.forward;
            Vector3 eye = view.position;
            Vector3 axis = -view.right;
            bool lifted = ChainsawRules.IsWallLifted(_chainsawWallLift);
            float reach = ChainsawRules.WallLiftProbeReachMetres(barLength, lifted);
            float clearance = ChainsawRules.WallLiftClearanceFor(lifted);
            float cap = ChainsawRules.WallLiftCapDegrees(revving);
            int mask = ChainsawDriver.WorldContactLayerMask(StartOfRound.Instance);
            Transform self = player.transform;
            Transform held = IsAlive(_activeWeapon) ? _activeWeapon.FpGrabbable.transform : null;

            float back = ChainsawRules.PullBackToEyePlane(
                barBase.x, barBase.y, barBase.z,
                barDirection.x, barDirection.y, barDirection.z,
                eye.x, eye.y, eye.z,
                ChainsawRules.WorldProbeBackMaxMetres);
            Vector3 origin = barBase - barDirection * back;
            int count = Physics.SphereCastNonAlloc(
                origin, ChainsawRules.WallLiftProbeRadiusMetres, barDirection, ChainsawWallLiftHits,
                back + reach, mask, QueryTriggerInteraction.Ignore);
            int barHits = RecordChainsawWallLiftBarHits(
                count, self, held, pivot, barTip, axis, clearance, cap);

            float downStart = ChainsawRules.WallLiftDownRayMetres;
            origin = barTip + Vector3.up * downStart;
            count = Physics.RaycastNonAlloc(
                origin, Vector3.down, ChainsawWallLiftHits, downStart + clearance, mask, QueryTriggerInteraction.Ignore);
            float target = SolveChainsawWallLiftDownHits(
                count, barHits, self, held, pivot, barTip, axis, clearance, cap);

            float backForward = ChainsawRules.PullBackToEyePlane(
                barBase.x, barBase.y, barBase.z,
                forward.x, forward.y, forward.z,
                eye.x, eye.y, eye.z,
                ChainsawRules.WorldProbeBackMaxMetres);
            origin = barBase - forward * backForward;
            count = Physics.RaycastNonAlloc(
                origin, forward, ChainsawWallLiftHits, backForward + reach, mask, QueryTriggerInteraction.Ignore);
            return SolveChainsawWallLiftHits(
                count, self, held, pivot, barTip, axis, clearance, cap, target);
        }

        /// <summary>The largest of <paramref name="floor"/> and the lift each of the first
        /// <paramref name="count"/> usable <see cref="ChainsawWallLiftHits"/> needs (#765 W9-B,
        /// <see cref="TryUseChainsawWallLiftHit"/>): the head-on ray's.</summary>
        private static float SolveChainsawWallLiftHits(
            int count, Transform self, Transform held,
            Vector3 pivot, Vector3 restTip, Vector3 axis, float clearance, float cap, float floor)
        {
            float target = floor;
            int hits = count < ChainsawWallLiftHits.Length ? count : ChainsawWallLiftHits.Length;
            for (int i = 0; i < hits; i++)
            {
                if (!TryUseChainsawWallLiftHit(i, self, held, out _))
                    continue;

                float degrees = SolveChainsawWallLiftHit(i, pivot, restTip, axis, clearance, cap);
                if (degrees > target)
                    target = degrees;
            }

            return target;
        }

        /// <summary>Records the bar sphere cast's usable hits (#765 W9-BE,
        /// <see cref="TryUseChainsawWallLiftHit"/>) in <see cref="ChainsawWallLiftBarColliders"/>, each
        /// with the lift it needs in <see cref="ChainsawWallLiftBarDegrees"/>, before the down ray
        /// overwrites <see cref="ChainsawWallLiftHits"/>; returns how many.</summary>
        private static int RecordChainsawWallLiftBarHits(
            int count, Transform self, Transform held,
            Vector3 pivot, Vector3 restTip, Vector3 axis, float clearance, float cap)
        {
            int hits = count < ChainsawWallLiftHits.Length ? count : ChainsawWallLiftHits.Length;
            int recorded = 0;
            for (int i = 0; i < hits; i++)
            {
                if (!TryUseChainsawWallLiftHit(i, self, held, out Collider collider))
                    continue;

                ChainsawWallLiftBarColliders[recorded] = collider;
                ChainsawWallLiftBarDegrees[recorded] = SolveChainsawWallLiftHit(i, pivot, restTip, axis, clearance, cap);
                recorded++;
            }

            return recorded;
        }

        /// <summary>
        /// The lift from the down ray's hits in <see cref="ChainsawWallLiftHits"/> and the first
        /// <paramref name="barHits"/> sphere-cast hits <see cref="RecordChainsawWallLiftBarHits"/> kept
        /// (#765 W9-BE). A usable down-ray hit at or below the rest tip's height (a top just under the
        /// tip) counts; one above it counts only when the sphere cast along the bar hit the same
        /// collider (the bar really enters it), so a shelf or overhang above a tip in open air lifts
        /// nothing. A down-ray hit that counts drops the sphere hits on its collider: its top-surface
        /// solve stands for that collider instead of the front face, so a counter lifts the bar just
        /// clear of its top rather than as a wall. The result is the largest of the counted down-ray
        /// lifts and the remaining sphere lifts, 0 with none; the recorded colliders are released.
        /// </summary>
        private static float SolveChainsawWallLiftDownHits(
            int count, int barHits, Transform self, Transform held,
            Vector3 pivot, Vector3 restTip, Vector3 axis, float clearance, float cap)
        {
            // Copied into a LOCAL first: member access on a struct parameter trips the Harmony
            // analyzer's Harmony003 on this [HarmonyPatch] class, and this repo builds at zero warnings.
            Vector3 tip = restTip;
            float tipHeight = tip.y;
            float target = 0f;
            int hits = count < ChainsawWallLiftHits.Length ? count : ChainsawWallLiftHits.Length;
            for (int i = 0; i < hits; i++)
            {
                if (!TryUseChainsawWallLiftHit(i, self, held, out Collider collider))
                    continue;

                bool counts = !(ChainsawWallLiftHits[i].point.y > tipHeight);
                for (int j = 0; j < barHits && !counts; j++)
                    counts = ChainsawWallLiftBarColliders[j] == collider;
                if (!counts)
                    continue;

                for (int j = 0; j < barHits; j++)
                {
                    if (ChainsawWallLiftBarColliders[j] == collider)
                        ChainsawWallLiftBarColliders[j] = null;
                }

                float degrees = SolveChainsawWallLiftHit(i, pivot, tip, axis, clearance, cap);
                if (degrees > target)
                    target = degrees;
            }

            for (int j = 0; j < barHits; j++)
            {
                if (ChainsawWallLiftBarColliders[j] == null)
                    continue;

                if (ChainsawWallLiftBarDegrees[j] > target)
                    target = ChainsawWallLiftBarDegrees[j];
                ChainsawWallLiftBarColliders[j] = null;
            }

            return target;
        }

        /// <summary>Whether the lift may use the <paramref name="index"/>th
        /// <see cref="ChainsawWallLiftHits"/> entry (#765 W9-B), and its collider: not one on the
        /// holder (<paramref name="self"/>) or the held weapon, and not a hit at distance 0, since a
        /// query that started inside the collider reports no point or normal, so a side wall touching
        /// the query origin cannot snap the bar to the cap (the other probes still see the walls and
        /// counters ahead).</summary>
        private static bool TryUseChainsawWallLiftHit(int index, Transform self, Transform held, out Collider collider)
        {
            RaycastHit hit = ChainsawWallLiftHits[index];
            collider = hit.collider;
            if (collider == null || !(hit.distance > 0f))
                return false;

            Transform hitTransform = collider.transform;
            return !(self != null && hitTransform.IsChildOf(self)) && !(held != null && hitTransform.IsChildOf(held));
        }

        /// <summary>The smallest lift that puts <paramref name="restTip"/> <paramref name="clearance"/>
        /// clear of the <paramref name="index"/>th <see cref="ChainsawWallLiftHits"/> entry's plane
        /// (<see cref="ChainsawRules.SolveLiftDegrees"/>).</summary>
        private static float SolveChainsawWallLiftHit(
            int index, Vector3 pivot, Vector3 restTip, Vector3 axis, float clearance, float cap)
        {
            // Copied into LOCALS first: member access on a struct parameter, or a write to any
            // parameter, trips the Harmony analyzer's Harmony003 on this [HarmonyPatch] class, and
            // this repo builds at zero warnings.
            Vector3 p = pivot;
            Vector3 tip = restTip;
            Vector3 a = axis;
            RaycastHit hit = ChainsawWallLiftHits[index];
            Vector3 point = hit.point;
            Vector3 normal = hit.normal;
            return ChainsawRules.SolveLiftDegrees(
                p.x, p.y, p.z,
                tip.x, tip.y, tip.z,
                a.x, a.y, a.z,
                point.x, point.y, point.z,
                normal.x, normal.y, normal.z,
                clearance, cap);
        }

        /// <summary>
        /// The chainsaw's first-person contact pose (#675 S2, #765 W9-E): while creature, player or
        /// damageable contact events keep coming (<see cref="ChainsawContactRules.IsContactPoseHeld"/>
        /// on the last <see cref="NoteChainsawContactPose"/>) the bar drives along itself into what
        /// it cuts, dips and shakes, so it bites instead of floating in front of it. Called only
        /// straight after <see cref="ApplyChainsawWallLift"/>, which has just written the rest pose
        /// and its lift, on arms <see cref="RestorePresentationArms"/> has just un-shifted, so
        /// nothing accumulates across frames.
        ///
        /// One envelope eases in and releases (<see cref="ChainsawContactRules.StepBiteEnvelope"/>;
        /// a graceful exit releases it) and every event re-arms it, each event kicks a pulse
        /// (<see cref="ChainsawContactRules.StepBitePulse"/>), and each event re-aims the push: the
        /// contact's depth along the bar less the bar tip's
        /// (<see cref="ChainsawContactRules.ContactPosePushTargetMetres"/>; none on a prop that failed
        /// the landmark-frame check, whose bar seats mean nothing). The tip is measured before this
        /// frame's offset and with last frame's arms shift already taken off, so the push never
        /// measures its own push. The offset (<see cref="ChainsawContactRules.ResolveContactPoseOffset"/>,
        /// at the held kind's scale) turns the prop bar-down about the camera's right axis and rolls
        /// it about the camera's forward, both pivoting on its parent (the <c>hand.R</c> bone) as the
        /// wall lift does but with the opposite sign. The push along the bar and the shake along the
        /// camera's right and up move the first-person arms (<see cref="ShiftPresentationArms"/>),
        /// not the prop, so the saw stays in the right hand's grip and the left hand comes along. The
        /// contact going from not held to held writes one Info line, the in-game check of the
        /// measured tip depth, the kind and its scale.
        ///
        /// <b>Contact feel (#675 W8-C1).</b> It ends with <see cref="ChainsawFirstPersonContact.Step"/>
        /// on the pose it has just written: the bar's block against the world and the kick, whose
        /// arms shift joins the bite's so the arms still shift once per frame, and so a frame with
        /// only a block still shifts.
        /// Local player only by construction; other players see the pose from the same host event.
        /// </summary>
        private static void ApplyChainsawBite(PlayerControllerB player, Transform propRoot)
        {
            float now = Time.time;
            float deltaTime = Time.deltaTime;
            bool held = !_exitRequested
                && ChainsawContactRules.IsContactPoseHeld(now, _chainsawBiteContactAt, _chainsawBiteInterval);
            bool newTick = _chainsawBiteNewTick;
            _chainsawBiteNewTick = false;
            bool started = held && !_chainsawBiteHeld;
            _chainsawBiteHeld = held;
            _chainsawBiteEnvelope = ChainsawContactRules.StepBiteEnvelope(_chainsawBiteEnvelope, deltaTime, held);
            _chainsawBitePulse = ChainsawContactRules.StepBitePulse(_chainsawBitePulse, deltaTime, newTick);
            // A released pose keeps its scale through the release, then forgets it, so the next
            // contact starts from its own kind's scale.
            if (!held && !(_chainsawBiteEnvelope > 0f))
                _chainsawContactScale = 0f;
            _chainsawContactPitch = 0f;

            Camera camera = player.gameplayCamera;
            Transform parent = propRoot.parent;
            if (camera == null || parent == null)
                return;

            Transform view = camera.transform;
            Vector3 eye = view.position;
            Vector3 forward = view.forward;
            // The bar as the lift left it: the push drives along it, into what the tip cuts.
            bool hasBar = _propRootIsLandmarkFrame;
            Vector3 barDirection = forward;
            Vector3 barTip = Vector3.zero;
            if (hasBar)
            {
                barTip = propRoot.TransformPoint(ChainsawBarTipLocal);
                Vector3 bar = barTip - propRoot.TransformPoint(ChainsawBarBaseLocal);
                float barLength = bar.magnitude;
                if (barLength > 1e-3f)
                    barDirection = bar / barLength;
            }

            if (held && (newTick || started))
            {
                Vector3 contact = _chainsawBiteContact;
                float contactDepth = ChainsawContactRules.DepthAlongView(
                    eye.x, eye.y, eye.z, barDirection.x, barDirection.y, barDirection.z, contact.x, contact.y, contact.z);
                float tipDepth = hasBar
                    ? ChainsawContactRules.DepthAlongView(
                        eye.x, eye.y, eye.z, barDirection.x, barDirection.y, barDirection.z, barTip.x, barTip.y, barTip.z)
                    : float.NaN;

                _chainsawBitePush = ChainsawContactRules.ContactPosePushTargetMetres(
                    contactDepth, tipDepth, _chainsawContactScale);
                if (started)
                {
                    System.Globalization.CultureInfo invariant = System.Globalization.CultureInfo.InvariantCulture;
                    Plugin.Log?.LogInfo(
                        $"[Y4NGZChainsaw] fp bite start: tip depth={tipDepth.ToString("F3", invariant)} " +
                        $"contact depth={contactDepth.ToString("F3", invariant)} " +
                        $"push={_chainsawBitePush.ToString("F3", invariant)} " +
                        $"revving={(_chainsawRevving ? "true" : "false")} " +
                        $"wall lift={_chainsawWallLift.ToString("F1", invariant)} " +
                        $"kind={ChainsawContactPoseKindName(_chainsawContactKind)} " +
                        $"scale={_chainsawContactScale.ToString("F2", invariant)}");
                }
            }

            ChainsawBiteOffset offset = ChainsawContactRules.ResolveContactPoseOffset(
                _chainsawBiteEnvelope, _chainsawBitePulse, _chainsawBitePush, now, _chainsawContactScale);
            _chainsawContactPitch = offset.PitchDegrees;
            Vector3 right = view.right;
            Vector3 biteShift = Vector3.zero;
            if (offset.PushMetres != 0f || offset.PitchDegrees != 0f || offset.ShakeRightMetres != 0f
                || offset.ShakeUpMetres != 0f || offset.ShakeRollDegrees != 0f)
            {
                Quaternion parentRotation = parent.rotation;
                // AngleAxis(+deg, right) turns forward into down: positive dips the bar, the wall
                // lift with the opposite sign. The roll turns about the view on the same pivot.
                Quaternion bite = Quaternion.AngleAxis(offset.ShakeRollDegrees, forward)
                    * Quaternion.AngleAxis(offset.PitchDegrees, right);
                Quaternion localBite = Quaternion.Inverse(parentRotation) * bite * parentRotation;
                propRoot.localPosition = localBite * propRoot.localPosition;
                propRoot.localRotation = localBite * propRoot.localRotation;
                biteShift = barDirection * offset.PushMetres + right * offset.ShakeRightMetres + view.up * offset.ShakeUpMetres;
            }

            // The owner's contact feel (#675 W8-C1) measures the bar as posed above, adds its block
            // and kick to the bite's shift, and the one combined shift is applied.
            Vector3 posedBase = hasBar ? propRoot.TransformPoint(ChainsawBarBaseLocal) : Vector3.zero;
            Vector3 posedTip = hasBar ? propRoot.TransformPoint(ChainsawBarTipLocal) : Vector3.zero;
            Vector3 shift = biteShift + ChainsawFirstPersonContact.Step(
                player, propRoot, view, hasBar, posedBase, posedTip, biteShift, _chainsawRevving, now, deltaTime);
            if (shift.sqrMagnitude > 0f)
                ShiftPresentationArms(player, propRoot, shift);
        }

        /// <summary>The contact pose kind's name for the hold-start line (#765 W9-E); literals, so
        /// nothing is built.</summary>
        private static string ChainsawContactPoseKindName(ChainsawContactKind kind)
        {
            switch (kind)
            {
                case ChainsawContactKind.Creature: return "creature";
                case ChainsawContactKind.Player: return "player";
                case ChainsawContactKind.Damageable: return "damageable";
                default: return "world";
            }
        }

        /// <summary>
        /// Puts the left hand back on the chainsaw's front handle (#765 W9-B) once the wall lift,
        /// the contact pose and the arms shift are final this frame: the hand's rest pose in the
        /// prop's frame (recorded by <see cref="ApplyChainsawWallLift"/> before it lifted) is carried
        /// to where the moved prop now puts it, the left arm is turned to reach it
        /// (<see cref="ArmTwoBoneSolver.Solve"/> on <c>arm.L_upper</c>, <c>arm.L_lower</c>,
        /// <c>hand.L</c>, the bones <see cref="TryEnsureLeftHandGunAnchorCache"/> resolved), and the
        /// hand takes its rest rotation relative to the prop back. Only while the prop is actually
        /// off its rest pose (a lift above 0.01 degrees or a contact pitch); a level saw keeps the
        /// animated arm untouched. Before <see cref="ApplyStaticFingerPoses"/>, which poses the
        /// fingers under the hand. No allocation.
        /// </summary>
        private static void ReanchorChainsawLeftHand(Transform propRoot)
        {
            if (!_chainsawLeftHandRestValid)
                return;
            _chainsawLeftHandRestValid = false;
            if (!(_chainsawWallLift > 0.01f) && _chainsawContactPitch == 0f)
                return;

            Transform upper = _leftArmUpperBone;
            Transform lower = _leftArmLowerBone;
            Transform leftHand = _leftHandBone;
            if (upper == null || lower == null || leftHand == null)
                return;

            Vector3 target = propRoot.TransformPoint(_chainsawLeftHandRestLocal);
            if (ArmTwoBoneSolver.Solve(upper, lower, leftHand, target, 1f))
                leftHand.rotation = propRoot.rotation * _chainsawLeftHandRestLocalRotation;
        }

        /// <summary>
        /// The optional first-person animator params (#765 W9-B): the lift as a fraction of the
        /// idle cap (<see cref="ChainsawRules.FpLiftFloat"/>) and whether the contact pose holds
        /// (<see cref="ChainsawRules.FpContactBool"/>), set through the session's handle only on a
        /// change (the float by more than 1/64, or onto 0 or 1), so a controller without them costs
        /// one cached lookup per change. The cache is forgotten wherever the pose is
        /// (<see cref="ResetChainsawPose"/>), so a new session or prop sends both afresh.
        /// </summary>
        private static void SetChainsawFpAnimatorParams()
        {
            float fraction = ChainsawLiftFraction();
            float sent = _chainsawFpLiftSent;
            if (float.IsNaN(sent)
                || Mathf.Abs(fraction - sent) > 1f / 64f
                || (fraction != sent && (fraction == 0f || fraction == 1f)))
            {
                LCInteractionAnimationAPI.TrySetInteractionFloat(_activeHandle, ChainsawRules.FpLiftFloat, fraction);
                _chainsawFpLiftSent = fraction;
            }

            bool contact = _chainsawBiteHeld;
            if (!_chainsawFpContactSentValid || contact != _chainsawFpContactSent)
            {
                LCInteractionAnimationAPI.TrySetInteractionBool(_activeHandle, ChainsawRules.FpContactBool, contact);
                _chainsawFpContactSent = contact;
                _chainsawFpContactSentValid = true;
            }
        }

        /// <summary>The current wall lift as a fraction of the idle cap
        /// (<see cref="ChainsawRules.WallLiftFraction"/>); a lift too small to be applied
        /// (<see cref="ApplyChainsawWallLift"/>'s 0.01 degrees) is level, 0.</summary>
        private static float ChainsawLiftFraction() =>
            _chainsawWallLift > 0.01f ? ChainsawRules.WallLiftFraction(_chainsawWallLift) : 0f;

        /// <summary>
        /// Moves the local player's first-person arms by the bite's push and shake (#675 S2,
        /// <see cref="ApplyChainsawBite"/>), so the saw keeps its grip. The root moved is
        /// <c>player.localArmsTransform</c>, the arms rig's <c>spine.003</c>: the ancestor of both
        /// shoulders, both IK targets, both hands and so of the prop under <c>hand.R</c>, which all
        /// move together and keep their poses relative to each other. A prop not under it (a
        /// fallback resolve) is left where it is rather than pulled out of the hand.
        ///
        /// <b>Rebased explicitly; never accumulates.</b> The root is not a bone the arms Animator is
        /// known to rewrite every frame. Vanilla writes its world position each frame (half a metre
        /// below the camera container in <c>PlayerControllerB.LateUpdate</c>, which runs before this
        /// postfix, or from the arms metarig in <c>Update</c>), but skips both during a special
        /// interact animation. So the shift caches the root's local position before it and the one
        /// it left, and <see cref="RestorePresentationArms"/> (first in every local LateUpdate tick,
        /// and in <see cref="ClearChainsawBite"/>) puts the cached base back unless something has
        /// rewritten the root since. The base is read after that restore, so it never carries an
        /// earlier shift. Not the arms metarig above the root: vanilla pins the camera's height to it
        /// when head bobbing is off, so the shake would reach the camera. No allocation.
        /// </summary>
        private static void ShiftPresentationArms(PlayerControllerB player, Transform propRoot, Vector3 shift)
        {
            Transform arms = player.localArmsTransform;
            if (arms == null || !propRoot.IsChildOf(arms))
                return;

            _presentationArms = arms;
            _presentationArmsBaseLocal = arms.localPosition;
            arms.position += shift;
            _presentationArmsShiftedLocal = arms.localPosition;
        }

        /// <summary>Takes the bite's last shift off the first-person arms root
        /// (<see cref="ShiftPresentationArms"/>). When the root still holds exactly the local
        /// position the shift left (a stored local position reads back bit for bit), the cached base
        /// goes back; when anything has rewritten it since (vanilla's arms placement, the arms
        /// Animator, another re-anchor), that fresh pose is already un-shifted and is left alone.
        /// Either way no shift is live afterwards, so a second call does nothing.</summary>
        private static void RestorePresentationArms()
        {
            _leftSleeve.Restore();
            _rightSleeve.Restore();
            Transform arms = _presentationArms;
            _presentationArms = null;
            if (arms != null && arms.localPosition.Equals(_presentationArmsShiftedLocal))
                arms.localPosition = _presentationArmsBaseLocal;
        }

        /// <summary>Forgets the chainsaw's contact pose (#675 S2, #765 W9-E): no contact, kind
        /// scale, envelope, pulse, push or pitch, and no shift left on the first-person arms
        /// (<see cref="RestorePresentationArms"/>). Part of <see cref="ResetChainsawPose"/>.</summary>
        private static void ClearChainsawBite()
        {
            RestorePresentationArms();
            _chainsawBiteContact = Vector3.zero;
            _chainsawBiteContactAt = -1f;
            _chainsawBiteInterval = 0f;
            _chainsawBiteNewTick = false;
            _chainsawContactScale = 0f;
            _chainsawContactKind = ChainsawContactKind.World;
            _chainsawBiteEnvelope = 0f;
            _chainsawBitePulse = 0f;
            _chainsawBitePush = 0f;
            _chainsawBiteHeld = false;
            _chainsawContactPitch = 0f;
            ChainsawFirstPersonContact.Clear();
        }

        /// <summary>Levels the chainsaw's first-person pose (#531 P4, #765 W9-B): no wall lift, no
        /// Rev cap, no recorded left hand, no contact pose (<see cref="ClearChainsawBite"/>), no
        /// animator param counted as sent (<see cref="SetChainsawFpAnimatorParams"/>) and no cached
        /// bar (<see cref="CacheChainsawBar"/>), so a new prop or session starts level, sends its
        /// params afresh and is never read from an old session's bar. Wherever the prop is resolved
        /// or released.</summary>
        private static void ResetChainsawPose()
        {
            _chainsawWallLift = 0f;
            _chainsawRevving = false;
            _chainsawLeftHandRestValid = false;
            _chainsawFpLiftSent = float.NaN;
            _chainsawFpContactSent = false;
            _chainsawFpContactSentValid = false;
            _chainsawBarCacheItem = null;
            _chainsawBarCacheView = null;
            ClearChainsawBite();
        }

        /// <summary>
        /// Records the chainsaw bar as this frame's local tick left it (#765 W9-BE), in the gameplay
        /// camera's local space, with the frame and the held item
        /// (<see cref="_chainsawBarCacheItem"/>). Last in <see cref="TickLocalPlayerLateUpdate"/>,
        /// after the wall lift, the contact pose, the arms shift and the left-hand solve, so it holds
        /// the bar the player sees. The lift and the contact pose turn the prop rigidly, so the bar
        /// keeps its 0.516 m world length. A prop outside the landmark frame, no camera or no live
        /// weapon leaves the cache empty. No allocation.
        /// </summary>
        private static void CacheChainsawBar(PlayerControllerB player, Transform propRoot)
        {
            _chainsawBarCacheItem = null;
            Camera camera = player.gameplayCamera;
            if (!_propRootIsLandmarkFrame || camera == null || !IsAlive(_activeWeapon))
                return;

            Transform view = camera.transform;
            _chainsawBarCacheBaseLocal = view.InverseTransformPoint(propRoot.TransformPoint(ChainsawBarBaseLocal));
            _chainsawBarCacheTipLocal = view.InverseTransformPoint(propRoot.TransformPoint(ChainsawBarTipLocal));
            _chainsawBarCacheView = view;
            _chainsawBarCacheFrame = Time.frameCount;
            _chainsawBarCacheItem = _activeWeapon.FpGrabbable;
        }

        private static Transform ResolvePropRoot(PlayerControllerB player)
        {
            if (_propRoot != null)
                return _propRoot;

            Transform arms = player != null ? player.localArmsTransform : null;
            Transform propRoot = FindChildByNameSubstring(arms, _activeProfile.PropNameSubstring);
            if (propRoot == null && player != null)
                propRoot = FindChildByNameSubstring(player.transform, _activeProfile.PropNameSubstring);

            if (propRoot == null)
                return null;

            _propRoot = propRoot;
            _propAnimator = propRoot.GetComponentInChildren<Animator>(true);
            InitializeResolvedProp(propRoot);
            return _propRoot;
        }

        /// <summary><see cref="ResolvePropRoot"/> for per-frame callers: while the prop is missing it
        /// is searched for at most every <see cref="PropRetrySeconds"/>.</summary>
        private static Transform ResolvePropRootThrottled(PlayerControllerB player)
        {
            if (_propRoot != null)
                return _propRoot;

            float now = Time.unscaledTime;
            if (now < _propRetryAt)
                return null;

            Transform propRoot = ResolvePropRoot(player);
            if (propRoot == null)
                _propRetryAt = now + PropRetrySeconds;
            return propRoot;
        }

        /// <summary>
        /// The Animator of the session's custom-suit body copy of the prop. Interactions instantiates
        /// the copy from the same prefab, strips its behaviours but keeps its Animator, and may create
        /// it after the prop or again later; null while the session has none.
        /// </summary>
        private static Animator ResolvePropBodyCopyAnimator()
        {
            if (!LCInteractionAnimationAPI.TryGetSpawnedProp(_activeHandle, out _, out Transform copy) || copy == null)
                return null;

            if (copy != _propBodyCopy)
            {
                _propBodyCopy = copy;
                _propBodyCopyAnimator = copy.GetComponentInChildren<Animator>(true);
            }
            return _propBodyCopyAnimator;
        }

        private static void InitializeResolvedProp(Transform propRoot)
        {
            if (propRoot == null)
                return;

            _propBaseLocalPosition = propRoot.localPosition;
            _propBaseLocalRotation = propRoot.localRotation;
            _propBaseLocalScale = propRoot.localScale;
            ResetChainsawPose();

            _hasPropMuzzleLocal = TryComputeMuzzleLocal(propRoot, out _propMuzzleLocal);
            if (!_hasPropMuzzleLocal)
                _propMuzzleLocal = Vector3.zero;

            _propRootIsLandmarkFrame = PropRootMatchesLandmarkFrame(
                propRoot, out Vector3 measuredSize, out Vector3 expectedSize);

            ApplyPropTuning(propRoot);
            GetEffectivePropTuning(out Vector3 posDelta, out Vector3 rotDelta, out float scaleMult);

            if (!WeaponModelRuntimeAssets.TryApplyWorldMaterialsByRendererName(_activeProfile.ConfigId, propRoot))
            {
                Material[] materials = _activeProfile.PropMaterials != null ? _activeProfile.PropMaterials() : null;
                if (materials != null && materials.Length > 0)
                {
                    ApplyMaterialsToPropRenderers(propRoot, materials);
                }
                else
                {
                    Material material = _activeProfile.PropMaterial != null ? _activeProfile.PropMaterial() : null;
                    if (material != null)
                        ApplyMaterialToPropRenderers(propRoot, material);
                }
            }

            Plugin.Log?.LogInfo(
                $"[Y4NGZWeapons.FP] prop tuned: posDelta={WeaponFirstPersonAnimationLogFormat.Vector(posDelta)} " +
                $"rotDelta={WeaponFirstPersonAnimationLogFormat.Vector(rotDelta)} " +
                $"scaleMult={WeaponFirstPersonAnimationLogFormat.Float(scaleMult)} " +
                $"muzzleLocal={WeaponFirstPersonAnimationLogFormat.Vector(_propMuzzleLocal)} " +
                $"landmarkFrame={_propRootIsLandmarkFrame} " +
                $"measuredSize={WeaponFirstPersonAnimationLogFormat.Vector(measuredSize)} " +
                // The number measuredSize was compared AGAINST. Without it a landmarkFrame=False
                // line names the symptom and withholds the input: reading the expected size out of
                // WeaponLandmarks by hand needs the source, and the per-axis residual — the thing
                // that says whether a row is 0.2 mm stale or describes a different node entirely —
                // could not be computed from the log at all. Emitted on the pass too, so an
                // accepted weapon's line records the margin its row actually clears.
                $"expectedSize={WeaponFirstPersonAnimationLogFormat.Vector(expectedSize)} " +
                // In MILLIMETRES, and deliberately not through the shared Vector formatter: that one
                // rounds to 0.001 m, which is the same order as the residual it would be reporting.
                // A landmark row is judged at 5 mm, so a residual printed at 1 mm granularity cannot
                // distinguish "0.2 mm of rounding" from "0.9 mm and drifting".
                $"sizeResidualMm={FormatMillimetres(measuredSize - expectedSize)} " +
                $"frameToleranceMm={(PropLandmarkFrameToleranceMeters * 1000f).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}");
        }

        /// <summary>A metre-valued per-axis residual rendered in millimetres to two decimals, for the
        /// landmark-frame diagnostic only. Nothing on a per-frame or per-shot path calls this.</summary>
        private static string FormatMillimetres(Vector3 metres)
        {
            // Scaled into a LOCAL first. Reading `metres.x * 1000f` inline trips the Harmony
            // analyzer's Harmony003 on this [HarmonyPatch] class — it reads member access on a
            // parameter of a struct type as a write to a non-ref patch parameter — and this repo
            // builds at zero warnings.
            Vector3 millimetres = metres * 1000f;
            return "("
                + millimetres.x.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + ","
                + millimetres.y.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + ","
                + millimetres.z.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + ")";
        }

        /// <summary>
        /// Does this prop root's own geometry reproduce the weapon's landmark entry?
        ///
        /// The first-person muzzle flash pushes authored landmark values through this transform, and
        /// that is only meaningful if the transform is the frame those values were measured in. For
        /// the M1911 it is — verified 2026-07-27 against the shipped <c>Y4NGZ_FPSM1911Prop</c>, whose
        /// prop-root-local extents reproduce <c>WeaponLandmarks.M1911.ModelBounds</c> to 1e-5 — but
        /// that is a property of how the bundle builder nests the prop, not a law. A future prop that
        /// nests one node differently would put every landmark somewhere plausible and wrong, so this
        /// is checked rather than assumed, and the flash falls back to the world model when it fails.
        ///
        /// Measured in prop-LOCAL units, so the shipped 1.2373 prop scale divides out and this keeps
        /// passing at any <c>FP Prop Scale Mult</c>.
        /// </summary>
        private static bool PropRootMatchesLandmarkFrame(
            Transform propRoot, out Vector3 measuredSize, out Vector3 expectedSize)
        {
            measuredSize = Vector3.zero;
            expectedSize = Vector3.zero;

            WeaponLandmarks landmarks = ActiveLandmarks();
            if (landmarks == null || propRoot == null)
                return false;

            expectedSize = landmarks.ModelBounds.size;

            if (!TryComputePropLocalBounds(propRoot, out Bounds bounds))
                return false;

            measuredSize = bounds.size;
            return Mathf.Abs(measuredSize.x - expectedSize.x) <= PropLandmarkFrameToleranceMeters
                && Mathf.Abs(measuredSize.y - expectedSize.y) <= PropLandmarkFrameToleranceMeters
                && Mathf.Abs(measuredSize.z - expectedSize.z) <= PropLandmarkFrameToleranceMeters;
        }

        private static WeaponLandmarks ActiveLandmarks()
        {
            return IsAlive(_activeWeapon) ? WeaponLandmarkCatalog.ById(_activeWeapon.FpConfigId) : null;
        }

        /// <summary>
        /// World-space bore of the model the LOCAL PLAYER IS ACTUALLY LOOKING AT, when that is the
        /// first-person prop rather than the world-model item.
        ///
        /// <b>The fault this closes.</b> <see cref="WeaponMuzzleFlash.Play"/> resolved its origin off
        /// the networked item, which in first person sits at the third-person held-item transform —
        /// down and to the left of the viewmodel. REJECTED IN GAME 2026-07-27: the burst appeared
        /// below-left of the fist. The flash went exactly where it was told; it was told the wrong
        /// place. The existing authoritative-host guard could not catch it, because it asks whether
        /// the landmarks resolve against the right object, not whether the right object is on screen.
        ///
        /// <b>Muzzle from the landmark, not from bounds.</b> <see cref="_propMuzzleLocal"/> derives a
        /// muzzle from <c>bounds.max.z</c> for the vanilla shotgun's particle. Measured on the shipped
        /// M1911 prop that lands 5.29 cm off <c>MuzzlePosition</c> — the bounds centroid is not the
        /// bore axis — which at viewmodel distance is a flash visibly off the barrel. This path takes
        /// the authored value instead.
        ///
        /// Returns false for every remote client, for the local player without an active interaction,
        /// and for any prop whose frame did not verify — all of which correctly keep the world model.
        /// Nothing here allocates, so it is safe on the per-shot path.
        /// </summary>
        internal static bool TryGetFirstPersonBore(
            IY4NGZFpWeapon weapon,
            PlayerControllerB heldBy,
            WeaponLandmarks landmarks,
            out Vector3 origin,
            out Vector3 direction,
            out Transform host)
        {
            origin = Vector3.zero;
            direction = Vector3.forward;
            host = null;

            if (landmarks == null || !IsEnabled() || !IsAlive(weapon) || !IsLocalPlayer(heldBy))
                return false;

            if (!HasActiveInteractionFor(weapon, heldBy))
                return false;

            Transform propRoot = _propRoot;
            if (propRoot == null || !_propRootIsLandmarkFrame)
                return false;

            origin = propRoot.TransformPoint(landmarks.MuzzlePosition);

            Vector3 forward = landmarks.MuzzleForward;
            Vector3 world = forward.sqrMagnitude < 1e-8f
                ? propRoot.forward
                : propRoot.TransformDirection(forward.normalized);
            direction = world.sqrMagnitude < 1e-8f ? propRoot.forward : world.normalized;

            host = propRoot;
            return true;
        }

        /// <summary>
        /// The chainsaw bar the LOCAL PLAYER IS LOOKING AT, in world space (#531 P5): the
        /// first-person prop's <c>BarBase</c> and <c>BarTip</c> seats
        /// (<see cref="ChainsawRules.BarBaseLocalX"/> and its siblings). The host's world contact
        /// probes this bar for its own saw, because the world model sits at vanilla's first-person
        /// item holder, down and to the left of the viewmodel — the fault
        /// <see cref="TryGetFirstPersonBore"/> closed for the muzzle flash.
        ///
        /// True only while the active session is the chainsaw profile's, for exactly
        /// <paramref name="item"/>, held by the local player and not exiting, with the prop
        /// resolved, active in the hierarchy and verified as the landmark frame. Unlike
        /// <see cref="TryGetFirstPersonBore"/> it never clears a lost session (the FP tick does),
        /// so a caller outside the FP patches changes nothing. Nothing here allocates.
        ///
        /// <b>The bar as shown, lift included (#765 W9-BE).</b> The Update postfix writes the
        /// unlifted rest pose (<see cref="ApplyPropTuning"/>) and only the LateUpdate tick lifts and
        /// dips it, so a caller in Update (the owner bar pose, the host-local cut, the contact
        /// presentation) would read the rest bar or the lifted one depending on script order. So the
        /// answer is the bar the last LateUpdate tick left (<see cref="CacheChainsawBar"/>), carried
        /// with the gameplay camera, while that cache belongs to <paramref name="item"/> and is at
        /// most <see cref="ChainsawBarCacheMaxFrames"/> old; otherwise the prop's live pose.
        /// </summary>
        internal static bool TryGetFirstPersonChainsawBar(GrabbableObject item, out Vector3 barBase, out Vector3 barTip)
        {
            barBase = Vector3.zero;
            barTip = Vector3.zero;
            if (!TryGetFirstPersonChainsawProp(item, out Transform propRoot, out bool landmarkFrame) || !landmarkFrame)
                return false;

            Transform view = _chainsawBarCacheView;
            int age = Time.frameCount - _chainsawBarCacheFrame;
            if (_chainsawBarCacheItem == item && view != null && age >= 0 && age <= ChainsawBarCacheMaxFrames)
            {
                barBase = view.TransformPoint(_chainsawBarCacheBaseLocal);
                barTip = view.TransformPoint(_chainsawBarCacheTipLocal);
                return true;
            }

            barBase = propRoot.TransformPoint(ChainsawBarBaseLocal);
            barTip = propRoot.TransformPoint(ChainsawBarTipLocal);
            return true;
        }

        /// <summary>
        /// The local player's first-person chainsaw prop root (#675 S2: the bloody bar binds its
        /// decal or its <c>Blades</c> tint there), under exactly the session checks of
        /// <see cref="TryGetFirstPersonChainsawBar"/> minus the landmark-frame check, which
        /// <paramref name="landmarkFrame"/> reports instead: only placing something at the bar's
        /// model-frame coordinates needs it. Changes nothing and allocates nothing.
        /// </summary>
        internal static bool TryGetFirstPersonChainsawProp(GrabbableObject item, out Transform propRoot, out bool landmarkFrame)
        {
            propRoot = null;
            landmarkFrame = false;
            if (item == null || !IsEnabled() || _exitRequested || _activeProfile != ChainsawFpProfile)
                return false;
            if (!_activeHandle.IsValid || !LCInteractionAnimationAPI.IsInteractionActive(_activeHandle))
                return false;
            if (!IsAlive(_activeWeapon) || _activeWeapon.FpGrabbable != item || !IsLocalPlayer(item.playerHeldBy))
                return false;

            Transform root = _propRoot;
            if (root == null || !root.gameObject.activeInHierarchy)
                return false;

            propRoot = root;
            landmarkFrame = _propRootIsLandmarkFrame;
            return true;
        }

        private static void ApplyMaterialToPropRenderers(Transform propRoot, Material material)
        {
            if (propRoot == null || material == null)
                return;

            foreach (MeshRenderer renderer in propRoot.GetComponentsInChildren<MeshRenderer>(true))
                AssignSharedMaterial(renderer, material);

            foreach (SkinnedMeshRenderer renderer in propRoot.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                AssignSharedMaterial(renderer, material);
        }

        /// <summary>
        /// Slot-preserving variant. Every renderer under the prop takes the source array positionally,
        /// so a mesh authored with distinct materials keeps them: the M1911 is one SkinnedMeshRenderer
        /// with finish/chromed/wood, and the world model this array comes from was built from the same
        /// FBX with the same name-matched remap, so slot i means the same thing on both.
        ///
        /// A renderer with more slots than the source provides keeps its own material in the extra
        /// slots rather than repeating the last one, which would silently recolour geometry the source
        /// says nothing about.
        /// </summary>
        private static void ApplyMaterialsToPropRenderers(Transform propRoot, Material[] materials)
        {
            if (propRoot == null || materials == null || materials.Length == 0)
                return;

            foreach (Renderer renderer in propRoot.GetComponentsInChildren<Renderer>(true))
            {
                if (renderer == null || (!(renderer is MeshRenderer) && !(renderer is SkinnedMeshRenderer)))
                    continue;

                Material[] slots = renderer.sharedMaterials;
                if (slots == null || slots.Length == 0)
                {
                    renderer.sharedMaterial = materials[0];
                    continue;
                }

                int assigned = Mathf.Min(slots.Length, materials.Length);
                for (int i = 0; i < assigned; i++)
                {
                    if (materials[i] != null)
                        slots[i] = materials[i];
                }
                renderer.sharedMaterials = slots;
            }
        }

        private static void AssignSharedMaterial(Renderer renderer, Material material)
        {
            if (renderer == null || material == null)
                return;

            Material[] slots = renderer.sharedMaterials;
            if (slots != null && slots.Length > 0)
            {
                for (int i = 0; i < slots.Length; i++)
                    slots[i] = material;
                renderer.sharedMaterials = slots;
            }
            else
            {
                renderer.sharedMaterial = material;
            }
        }

        private static bool TryComputeMuzzleLocal(Transform propRoot, out Vector3 muzzleLocal)
        {
            muzzleLocal = Vector3.zero;

            if (!TryComputePropLocalBounds(propRoot, out Bounds bounds))
                return false;

            muzzleLocal = new Vector3(bounds.center.x, bounds.center.y, bounds.max.z);
            return true;
        }

        private static bool TryComputePropLocalBounds(Transform propRoot, out Bounds bounds)
        {
            bounds = default(Bounds);
            if (propRoot == null)
                return false;

            bool hasBounds = false;

            foreach (MeshRenderer renderer in propRoot.GetComponentsInChildren<MeshRenderer>(true))
                EncapsulateRendererBounds(propRoot, renderer, ref bounds, ref hasBounds);

            foreach (SkinnedMeshRenderer renderer in propRoot.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                EncapsulateRendererBounds(propRoot, renderer, ref bounds, ref hasBounds);

            return hasBounds;
        }

        private static void EncapsulateRendererBounds(Transform propRoot, Renderer renderer, ref Bounds bounds, ref bool hasBounds)
        {
            if (propRoot == null || renderer == null)
                return;

            if (!TryGetRendererLocalBounds(renderer, out Bounds localBounds))
                return;

            Vector3 min = localBounds.min;
            Vector3 max = localBounds.max;
            for (int x = 0; x < 2; x++)
            {
                for (int y = 0; y < 2; y++)
                {
                    for (int z = 0; z < 2; z++)
                    {
                        Vector3 rendererLocal = new Vector3(
                            x == 0 ? min.x : max.x,
                            y == 0 ? min.y : max.y,
                            z == 0 ? min.z : max.z);
                        Vector3 propLocal = propRoot.InverseTransformPoint(renderer.transform.TransformPoint(rendererLocal));
                        if (!hasBounds)
                        {
                            bounds = new Bounds(propLocal, Vector3.zero);
                            hasBounds = true;
                        }
                        else
                        {
                            bounds.Encapsulate(propLocal);
                        }
                    }
                }
            }
        }

        private static bool TryGetRendererLocalBounds(Renderer renderer, out Bounds bounds)
        {
            bounds = default(Bounds);
            if (renderer == null)
                return false;

            SkinnedMeshRenderer skinned = renderer as SkinnedMeshRenderer;
            if (skinned != null && skinned.sharedMesh != null)
            {
                bounds = skinned.sharedMesh.bounds;
                return true;
            }

            MeshFilter filter = renderer.GetComponent<MeshFilter>();
            if (filter != null && filter.sharedMesh != null)
            {
                bounds = filter.sharedMesh.bounds;
                return true;
            }

            return false;
        }

        private static void UpdateMuzzleParticlePose(Transform propRoot)
        {
            if (propRoot == null || !_hasPropMuzzleLocal || !IsAlive(_activeWeapon))
                return;

            // Null for a native weapon: it has no vanilla gunShootParticle to re-pose, and
            // WeaponMuzzleFlash owns its flash instead.
            ShotgunItem shotgun = _activeWeapon.FpLegacyShotgun;
            ParticleSystem particle = shotgun != null ? shotgun.gunShootParticle : null;
            Transform particleTransform = particle != null ? particle.transform : null;
            if (particleTransform == null)
                return;

            if (!_muzzleParticleOriginalCaptured || _muzzleParticleTransform != particleTransform)
            {
                if (_muzzleParticleOriginalCaptured)
                    RestoreMuzzleParticleTransform();

                _muzzleParticleTransform = particleTransform;
                _muzzleParticleOriginalLocalPosition = particleTransform.localPosition;
                _muzzleParticleOriginalLocalRotation = particleTransform.localRotation;
                _muzzleParticleOriginalCaptured = true;
            }

            particleTransform.position = propRoot.TransformPoint(_propMuzzleLocal);
            particleTransform.rotation = propRoot.rotation;
        }

        private static void RestoreMuzzleParticleTransform()
        {
            if (_muzzleParticleOriginalCaptured && _muzzleParticleTransform != null)
            {
                _muzzleParticleTransform.localPosition = _muzzleParticleOriginalLocalPosition;
                _muzzleParticleTransform.localRotation = _muzzleParticleOriginalLocalRotation;
            }

            _muzzleParticleTransform = null;
            _muzzleParticleOriginalLocalPosition = Vector3.zero;
            _muzzleParticleOriginalLocalRotation = Quaternion.identity;
            _muzzleParticleOriginalCaptured = false;
        }

        private static void ResetPropAttachState()
        {
            _propAnimator = null;
            _propBodyCopy = null;
            _propBodyCopyAnimator = null;
            _propRoot = null;
            _propBaseLocalPosition = Vector3.zero;
            _propBaseLocalRotation = Quaternion.identity;
            _propBaseLocalScale = Vector3.one;
            _propMuzzleLocal = Vector3.zero;
            _hasPropMuzzleLocal = false;
            _propRootIsLandmarkFrame = false;
            ResetChainsawPose();
            _seatPropRoot = null;
            _seatPropRenderers = null;
            _seatPropVisibleKnown = false;
            _propRetryAt = 0f;
        }

        private static void ApplyLeftHandGunAnchor(PlayerControllerB player, Transform propRoot)
        {
            if (player == null || propRoot == null)
                return;

            // Let a concurrent PlayableOverlay (e.g., Foreman Ping's left-arm point) drive the
            // left arm freely without pinning the hand back onto the weapon foregrip.
            if (LCInteractionAnimationAPI.TryGetActiveInteraction(
                    player,
                    InteractionAnimationPresentationKind.PlayableOverlay,
                    out _))
            {
                return;
            }

            if (!TryEnsureLeftHandGunAnchorCache(player, propRoot))
                return;

            if (_activeProfile == MX16A4FpProfile)
            {
                if (_propAnimator != null && !ExternalPlayerModelSyncBridge.HasActiveCustomViewModel(player))
                    RifleMagazinePose.ApplyFirstPerson(_propAnimator, propRoot, _pumpTransform,
                        _leftArmUpperBone, _leftArmLowerBone, _leftHandBone, player.gameplayCamera);
                return;
            }

            Vector3 animatedLeftTargetPosition = _leftArmIkTarget.position;
            Quaternion animatedLeftTargetRotation = _leftArmIkTarget.rotation;

            Vector3 impliedGunPosition = _rightArmIkTarget.position + (_rightArmIkTarget.rotation * _propBaseLocalPosition);
            Quaternion impliedGunRotation = _rightArmIkTarget.rotation * _propBaseLocalRotation;
            Quaternion inverseImpliedGunRotation = Quaternion.Inverse(impliedGunRotation);

            Vector3 leftTargetInGunPosition = inverseImpliedGunRotation * (animatedLeftTargetPosition - impliedGunPosition);
            Quaternion leftTargetInGunRotation = inverseImpliedGunRotation * animatedLeftTargetRotation;

            Vector3 correctedPosition = propRoot.position + (propRoot.rotation * leftTargetInGunPosition);
            Quaternion correctedRotation = propRoot.rotation * leftTargetInGunRotation;

            // Pump pull (rounds 6-7, 2026-07-08): at the authored wrist-to-pump offset (0.107 m)
            // the LC glove's palm floats off the forend — the source hand's proportions reach
            // it, LC's do not. Pull the corrected target toward the pump node; 0.09 m
            // (= 0.08 preview units x 1.122 arms scale) tuned against the in-editor grip sweep
            // (debug_grip_sweep.png); the 97% reach clamp below bounds the effective travel.
            if (_pumpTransform != null)
            {
                Vector3 towardPump = _pumpTransform.position - correctedPosition;
                float towardPumpDistance = towardPump.magnitude;
                if (towardPumpDistance > 1e-4f)
                    correctedPosition += towardPump / towardPumpDistance *
                                         Mathf.Min(LeftHandPumpPullMeters, towardPumpDistance);
            }

            // Reach clamp: a target beyond the arm chain's length makes FABRIK clamp at full
            // extension and the hand stops visibly short of the gun (measured 2026-07-08:
            // targetDist 0.871 vs chainLen 0.778). Pull the target toward the shoulder to
            // 97% of chain length so the solver always lands on it; a 1-3 cm slide along the
            // shoulder line is invisible next to a reach-clamp gap.
            Vector3 shoulderPos = _leftArmUpperBone.position;
            float chainLength = Vector3.Distance(_leftArmUpperBone.position, _leftArmLowerBone.position)
                + Vector3.Distance(_leftArmLowerBone.position, _leftHandBone.position);
            float maxReach = chainLength * 0.97f;
            Vector3 shoulderToTarget = correctedPosition - shoulderPos;
            if (maxReach > 1e-4f && shoulderToTarget.magnitude > maxReach)
                correctedPosition = shoulderPos + shoulderToTarget.normalized * maxReach;

            float correctionMagnitude = (correctedPosition - animatedLeftTargetPosition).magnitude;

            _leftArmIkTarget.position = correctedPosition;
            _leftArmIkTarget.rotation = correctedRotation;

            LogLeftHandGunAnchorDiagnostics(player, correctedPosition, correctionMagnitude);
        }

        private static bool TryEnsureLeftHandGunAnchorCache(PlayerControllerB player, Transform propRoot)
        {
            if (_leftHandGunAnchorCachedPropRoot == propRoot && _leftHandGunAnchorResolveAttempted)
                return _leftHandGunAnchorResolved;

            ResetLeftHandGunAnchorState();
            _leftHandGunAnchorCachedPropRoot = propRoot;
            _leftHandGunAnchorResolveAttempted = true;
            _nextLeftHandGunAnchorDiagTime = Time.time;

            Transform searchRoot = ResolveArmsRigSearchRoot(player);
            _leftArmIkTarget = FindRigTransform(searchRoot, LeftArmTargetPath, "ArmsLeftArm_target");
            _rightArmIkTarget = FindRigTransform(searchRoot, RightArmTargetPath, "ArmsRightArm_target");
            _leftArmUpperBone = FindRigTransform(searchRoot, LeftArmUpperPath, "arm.L_upper");
            _leftArmLowerBone = FindRigTransform(searchRoot, LeftArmLowerPath, "arm.L_lower");
            _leftHandBone = FindRigTransform(searchRoot, LeftHandPath, "hand.L");
            _rightHandBone = FindRigTransform(searchRoot, RightHandPath, "hand.R");
            bool anchorChildRequired = !string.IsNullOrEmpty(_activeProfile.LeftHandAnchorChildName);
            _pumpTransform = anchorChildRequired
                ? FindChildByExactName(propRoot, _activeProfile.LeftHandAnchorChildName)
                : null;

            _leftHandGunAnchorResolved =
                searchRoot != null &&
                _leftArmIkTarget != null &&
                _rightArmIkTarget != null &&
                _leftArmUpperBone != null &&
                _leftArmLowerBone != null &&
                _leftHandBone != null &&
                _rightHandBone != null &&
                (!anchorChildRequired || _pumpTransform != null);

            if (!_leftHandGunAnchorResolved && !_leftHandGunAnchorMissingLogged)
            {
                _leftHandGunAnchorMissingLogged = true;
                Plugin.Log?.LogWarning(
                    "[Y4NGZWeapons.FP] left-hand gun anchor disabled for this attach; missing rig piece(s): " +
                    $"armsRoot={(searchRoot != null)} " +
                    $"leftTarget={(_leftArmIkTarget != null)} rightTarget={(_rightArmIkTarget != null)} " +
                    $"leftUpper={(_leftArmUpperBone != null)} leftLower={(_leftArmLowerBone != null)} " +
                    $"leftHand={(_leftHandBone != null)} rightHand={(_rightHandBone != null)} " +
                    $"pump={(_pumpTransform != null)}.");
            }

            return _leftHandGunAnchorResolved;
        }

        private static Transform ResolveArmsRigSearchRoot(PlayerControllerB player)
        {
            if (player == null)
                return null;

            if (player.localArmsTransform != null)
                return player.localArmsTransform;
            if (player.playerModelArmsMetarig != null)
                return player.playerModelArmsMetarig;

            return null;
        }

        private static Transform FindRigTransform(Transform root, string relativePath, string fallbackName)
        {
            Transform found = FindChildByRelativePath(root, relativePath);
            if (found != null)
                return found;

            const string metarigPrefix = "metarig/";
            if (!string.IsNullOrEmpty(relativePath) && relativePath.StartsWith(metarigPrefix, StringComparison.Ordinal))
            {
                found = FindChildByRelativePath(root, relativePath.Substring(metarigPrefix.Length));
                if (found != null)
                    return found;
            }

            const string spinePrefix = "metarig/spine.003/";
            if (!string.IsNullOrEmpty(relativePath) && relativePath.StartsWith(spinePrefix, StringComparison.Ordinal))
            {
                found = FindChildByRelativePath(root, relativePath.Substring(spinePrefix.Length));
                if (found != null)
                    return found;
            }

            return FindChildByExactName(root, fallbackName);
        }

        private static Transform FindChildByRelativePath(Transform root, string relativePath)
        {
            if (root == null || string.IsNullOrWhiteSpace(relativePath))
                return null;

            string[] segments = relativePath.Split('/');
            Transform current = root;
            int segmentIndex = segments.Length > 0 && string.Equals(current.name, segments[0], StringComparison.Ordinal)
                ? 1
                : 0;

            for (int i = segmentIndex; i < segments.Length; i++)
            {
                string segment = segments[i];
                if (string.IsNullOrEmpty(segment))
                    return null;

                current = FindDirectChildByExactName(current, segment);
                if (current == null)
                    return null;
            }

            return current;
        }

        private static Transform FindDirectChildByExactName(Transform root, string childName)
        {
            if (root == null || string.IsNullOrEmpty(childName))
                return null;

            for (int i = 0; i < root.childCount; i++)
            {
                Transform child = root.GetChild(i);
                if (child != null && string.Equals(child.name, childName, StringComparison.Ordinal))
                    return child;
            }

            return null;
        }

        private static Transform FindChildByExactName(Transform root, string childName)
        {
            if (root == null || string.IsNullOrEmpty(childName))
                return null;

            if (string.Equals(root.name, childName, StringComparison.Ordinal))
                return root;

            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindChildByExactName(root.GetChild(i), childName);
                if (found != null)
                    return found;
            }

            return null;
        }

        private static void LogLeftHandGunAnchorDiagnostics(PlayerControllerB player, Vector3 targetWorldPosition, float correctionMagnitude)
        {
            if (!FingerCurlDiagnostics || Time.time < _nextLeftHandGunAnchorDiagTime)
                return;

            _nextLeftHandGunAnchorDiagTime = Time.time + LeftHandGunAnchorDiagIntervalSeconds;

            Camera camera = player != null ? player.gameplayCamera : null;
            Transform cameraTransform = camera != null ? camera.transform : null;
            if (cameraTransform == null || _leftArmUpperBone == null || _leftArmLowerBone == null || _leftHandBone == null || _pumpTransform == null)
                return;

            Vector3 targetCameraLocal = cameraTransform.InverseTransformPoint(targetWorldPosition);
            Vector3 solvedWristCameraLocal = cameraTransform.InverseTransformPoint(_leftHandBone.position);
            Vector3 pumpCameraLocal = cameraTransform.InverseTransformPoint(_pumpTransform.position);
            float targetDist = Vector3.Distance(_leftArmUpperBone.position, targetWorldPosition);
            float chainLen = Vector3.Distance(_leftArmUpperBone.position, _leftArmLowerBone.position)
                + Vector3.Distance(_leftArmLowerBone.position, _leftHandBone.position);

            Plugin.Log?.LogInfo(
                "[Y4NGZWeapons.FP] lh-diag: " +
                $"target={WeaponFirstPersonAnimationLogFormat.Vector(targetCameraLocal)} " +
                $"solvedWrist={WeaponFirstPersonAnimationLogFormat.Vector(solvedWristCameraLocal)} " +
                $"pump={WeaponFirstPersonAnimationLogFormat.Vector(pumpCameraLocal)} " +
                $"targetDist={WeaponFirstPersonAnimationLogFormat.Float(targetDist)} " +
                $"chainLen={WeaponFirstPersonAnimationLogFormat.Float(chainLen)} " +
                $"corr={WeaponFirstPersonAnimationLogFormat.Float(correctionMagnitude)}");
        }

        private static void ResetLeftHandGunAnchorState()
        {
            _pistolFingers?.Reset();
            _pistolFingers = null;
            _fingerPoseBindings.Clear();
            _fingerPoseFinal.Clear();
            _fingerPoseCachedLeftHand = null;
            _fingerPoseCachedRightHand = null;
            _leftHandGunAnchorCachedPropRoot = null;
            _leftArmIkTarget = null;
            _rightArmIkTarget = null;
            _leftArmUpperBone = null;
            _leftArmLowerBone = null;
            _leftHandBone = null;
            _rightHandBone = null;
            _pumpTransform = null;
            _leftHandGunAnchorResolveAttempted = false;
            _leftHandGunAnchorResolved = false;
            _leftHandGunAnchorMissingLogged = false;
            _leftHandGunAnchorTickFailureLogged = false;
            _nextLeftHandGunAnchorDiagTime = 0f;
        }

        private static Transform FindChildByNameSubstring(Transform root, string substring)
        {
            if (root == null || string.IsNullOrEmpty(substring))
                return null;

            if (root.name != null && root.name.IndexOf(substring, StringComparison.OrdinalIgnoreCase) >= 0)
                return root;

            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindChildByNameSubstring(root.GetChild(i), substring);
                if (found != null)
                    return found;
            }

            return null;
        }

        private static void HideHeldVisuals(IY4NGZFpWeapon weapon)
        {
            if (!IsAlive(weapon))
                return;

            // Vanilla re-enables item meshes on its own schedule, so the hide is re-asserted every
            // frame; only the resolve is cached. An empty set re-resolves (a model mounted after the
            // session started), and so does a set holding a destroyed renderer.
            GameObject owner = weapon.FpGrabbable.gameObject;
            // An inventory mod may change selection while the presentation is parked.
            // Finish the old renderer snapshot before recording the new item's meshes.
            if (_heldVisualsOwner != null && _heldVisualsOwner != owner)
                RestoreHeldVisuals();
            if (owner != _heldVisualsOwner || _heldVisualRenderers.Length == 0)
            {
                _heldVisualsOwner = owner;
                _heldVisualRenderers = WeaponVisuals.GetVisualRenderers(owner);
            }

            Renderer[] renderers = _heldVisualRenderers;
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer renderer = renderers[i];
                if (renderer == null)
                {
                    _heldVisualsOwner = null;
                    continue;
                }

                if (!HiddenRendererStates.ContainsKey(renderer))
                {
                    bool initialEnabled = renderer.enabled;
                    if (!initialEnabled &&
                        (_foreignYieldPending ||
                         (weapon.FpGrabbable.playerHeldBy != null && weapon.FpGrabbable.playerHeldBy.performingEmote)) &&
                        !IsUnderRocketSeat(renderer.transform, owner.transform))
                    {
                        initialEnabled = true;
                    }
                    HiddenRendererStates[renderer] = initialEnabled;
                }

                renderer.enabled = false;
            }
        }

        private static bool IsUnderRocketSeat(Transform node, Transform stopAt)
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

        /// <summary>Makes the next <see cref="HideHeldVisuals"/> resolve the held model's renderers
        /// again. For a caller that parents renderers under the world model mid-session (the Flame
        /// Thrower's stream on its world muzzle), which the per-session cache would not see.</summary>
        internal static void InvalidateHeldVisuals()
        {
            _heldVisualsOwner = null;
        }

        /// <param name="forceVisible">Restores the recorded renderer states even for an item that
        /// still reports itself pocketed. Set by the discard path, where the item is leaving the
        /// hand for the world and must be visible regardless of what <c>isPocketed</c> says.</param>
        private static void RestoreHeldVisuals(bool forceVisible = false)
        {
            GrabbableObject grabbable = _heldVisualsOwner != null
                ? _heldVisualsOwner.GetComponent<GrabbableObject>()
                : (IsAlive(_activeWeapon) ? _activeWeapon.FpGrabbable : null);
            bool keepHidden = !forceVisible && grabbable != null && grabbable.isPocketed;
            // A handoff can beat the end of the local exit blend. Retire the snapshot
            // without overwriting the new holder's emote or equip visibility.
            bool transferred = grabbable != null && (grabbable.isHeldByEnemy ||
                (grabbable.playerHeldBy != null && !IsLocalPlayer(grabbable.playerHeldBy)));

            foreach (KeyValuePair<Renderer, bool> pair in HiddenRendererStates)
            {
                if (!transferred && pair.Key != null)
                    pair.Key.enabled = keepHidden ? false : pair.Value;
            }

            HiddenRendererStates.Clear();
            _heldVisualsOwner = null;
            _heldVisualRenderers = Array.Empty<Renderer>();
        }

        /// <summary>
        /// Resolves either weapon generation off the held item: the cloned generation's
        /// <see cref="Y4NGZWeaponItem"/> marker rides alongside a vanilla <c>ShotgunItem</c>, and the
        /// native generation IS the <c>GrabbableObject</c>. Both are components on the same
        /// GameObject, so one <c>GetComponent</c> against the interface covers them.
        /// </summary>
        private static bool TryGetWeapon(GrabbableObject grabbable, out IY4NGZFpWeapon weapon)
        {
            weapon = grabbable != null ? grabbable.GetComponent<IY4NGZFpWeapon>() : null;
            return IsAlive(weapon);
        }

        /// <summary>
        /// True when <paramref name="item"/> is in <paramref name="player"/>'s hand and is a weapon
        /// this presenter animates in first person: the presentation is enabled and the item carries an
        /// <see cref="IY4NGZFpWeapon"/>, every one of which <see cref="ProfileFor"/> resolves (the Heavy
        /// Shotgun profile is its fallback). <see cref="ArmVisibilityOwner"/>'s Held = Weapon (#675).
        /// </summary>
        internal static bool PresentsHeldWeapon(PlayerControllerB player, GrabbableObject item)
        {
            return IsEnabled() &&
                player != null &&
                item != null &&
                !item.isPocketed &&
                item.playerHeldBy == player &&
                TryGetWeapon(item, out _);
        }

        private static bool IsEnabled()
        {
            return Plugin.WeaponsHeavyShotgunFpAnimation == null || Plugin.WeaponsHeavyShotgunFpAnimation.Value;
        }

        private static bool IsLeftHandGunAnchorEnabled()
        {
            return Plugin.WeaponsFpLeftHandGunAnchor == null || Plugin.WeaponsFpLeftHandGunAnchor.Value;
        }

        private static bool IsLocalPlayer(PlayerControllerB player)
        {
            if (player == null)
                return false;

            PlayerControllerB local = LocalPlayerLookup.Resolve();
            return player == local || (local == null && player.IsOwner && player.isPlayerControlled);
        }
    }

    internal static class WeaponFirstPersonAnimationLogFormat
    {
        internal static string Vector(Vector3 vector)
        {
            return "(" + Float(vector.x) + "," + Float(vector.y) + "," + Float(vector.z) + ")";
        }

        internal static string VectorCsv(Vector3 vector)
        {
            return Float(vector.x) + "," + Float(vector.y) + "," + Float(vector.z);
        }

        internal static string Float(float number)
        {
            return number.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}
