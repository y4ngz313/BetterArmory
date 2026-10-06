using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.InputSystem;
using Y4NGZUpgrades.Weapons;

namespace BetterArmory
{
    /// <summary>
    /// How the vanilla centre interaction icon coexists with the weapon crosshair. Moved verbatim
    /// from <c>Y4NGZUpgrades.Interactive</c> with the crosshair (#266); the config key and its
    /// values are unchanged so an existing setting still reads.
    /// </summary>
    public enum VanillaCursorIconMode
    {
        Hide,
        Fade,
        Show,
    }

    [BepInPlugin(Guid, Name, Version)]
    [BepInDependency("com.rune580.LethalCompanyInputUtils", BepInDependency.DependencyFlags.HardDependency)]
    [BepInDependency("com.y4ngz.interactions", BepInDependency.DependencyFlags.HardDependency)]
    [BepInDependency("com.github.teamxiaolan.dawnlib", BepInDependency.DependencyFlags.HardDependency)]
    // Soft, and deliberately not compile-time referenced: Better Armory reaches Contracted and
    // Y4NGZBloodFX (creature blood) by reflection only, and declaring them makes BepInEx chainload
    // them BEFORE this plugin so their bridges can resolve types during Awake.
    //
    // com.y4ngz.upgrades is deliberately NOT declared here. Y4NGZUpgrades already declares a soft
    // dependency on this plugin, because its upgrade catalog gates armory-owned rows during its own
    // Awake. Declaring the mirror edge made the two plugins mutually ordered, which is not a request
    // BepInEx can satisfy: it sorts every plugin over all declared dependencies, soft included, and
    // threw "Cyclic Dependency: com.y4ngz.upgrades / com.y4ngz.betterarmory" out of
    // Chainloader.Start() before instantiating a single plugin, so NOTHING loaded at all (#309).
    // Better Armory therefore loads FIRST and defers its one Awake-time read of Y4NGZUpgrades by a
    // frame -- see ArmorySaveBridge.InstallAfterChainload().
    [BepInDependency("com.y4ngz.company", BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency("com.y4ngz.ui", BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency("com.y4ngz.bloodfx", BepInDependency.DependencyFlags.SoftDependency)]
    // Late Game Upgrades (#443), reached by reflection only through LguFirearmBridge. Declared so
    // it chainloads first and its plugin instance exists when the terminal-text patches install.
    // LGU depends on nothing that depends on this plugin, so the edge adds no cycle.
    [BepInDependency("com.malco.lethalcompany.moreshipupgrades", BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Guid = "com.y4ngz.betterarmory";
        public const string Name = "BetterArmory";
        public const string Version = "1.0.8";

        internal static Plugin Instance { get; private set; }
        internal static ManualLogSource Log { get; private set; }

        /// <summary>Better Armory's InputUtils action set. Currently just weapon reload.</summary>
        internal static ArmoryKeybinds Keybinds { get; private set; }

        // ---------------------------------------------------------------------------------------
        // Config. Every section name, key name, default and description below is a VERBATIM copy of
        // what Y4NGZUpgrades bound before the split (#266). Renames, migration and a shop-facing
        // rework are Phase 4 (#269) — a renamed key silently reverts every player who tuned the old
        // one back to the default, so fidelity here is the whole point.
        // ---------------------------------------------------------------------------------------

        // "Keybinds / Grenade Key" was unbound on 2026-08-22 (#283) with the hand-throw ability it
        // drove. It was this plugin's only ability key, so the conflict-resolution pass that
        // resolved it against Y4NGZUpgrades' claimed keys went with it; the reservation helpers
        // below are kept intact for the ability's return.

        public static ConfigEntry<bool> WeaponsDevSpawnEnabled;
        public static ConfigEntry<bool> WeaponsDevAutoSpawn;
        public static ConfigEntry<string> WeaponsDevSpawnKey;
        public static ConfigEntry<string> WeaponsHsVisualPos;
        public static ConfigEntry<string> WeaponsHsVisualRot;
        public static ConfigEntry<float> WeaponsHsVisualScale;
        public static ConfigEntry<string> WeaponsRevolverVisualPos;
        public static ConfigEntry<string> WeaponsRevolverVisualRot;
        public static ConfigEntry<float> WeaponsRevolverVisualScale;
        public static ConfigEntry<int> WeaponsDevGrantShells;
        public static ConfigEntry<bool> WeaponsDisableConflictingItems;
        public static ConfigEntry<bool> WeaponsCameraResidueJanitor;
        public static ConfigEntry<bool> WeaponsHeavyShotgunFpAnimation;
        public static ConfigEntry<bool> WeaponsFpLeftHandGunAnchor;
        public static ConfigEntry<string> WeaponsFpPropPosDelta;
        public static ConfigEntry<string> WeaponsFpPropRotDelta;
        public static ConfigEntry<float> WeaponsFpPropScaleMult;
        public static ConfigEntry<bool> WeaponsVfxDiagnostics;
        public static ConfigEntry<bool> WeaponsFingerCurlDiagnostics;
        public static ConfigEntry<string> WeaponsVfxIsolationKey;
        public static ConfigEntry<bool> WeaponsAimProbeZeroSpread;
        public static ConfigEntry<bool> WeaponsLegacyEnemySpherecast;
        public static ConfigEntry<bool> WeaponsImpactAudioEnabled;
        public static ConfigEntry<float> WeaponsImpactAudioVolume;
        public static ConfigEntry<float> WeaponsMuzzleFlashScale;
        public static ConfigEntry<float> WeaponsImpactScale;
        public static ConfigEntry<bool> WeaponsBulletHoleDecalsEnabled;
        public static ConfigEntry<float> WeaponsBulletHoleDecalScale;
        public static ConfigEntry<float> WeaponsBulletHoleDecalLifetime;
        public static ConfigEntry<float> WeaponsBulletHoleDecalFadeSeconds;
        public static ConfigEntry<int> WeaponsBulletHoleDecalMaxLive;
        public static ConfigEntry<float> WeaponsAuthoredAudioGain;
        public static ConfigEntry<bool> WeaponsNativeSuppressVanillaBodyTriggers;
        public static ConfigEntry<float> WeaponsThirdPersonRestDelaySeconds;
        public static ConfigEntry<bool> WeaponsCreatureBlood;
        public static ConfigEntry<float> WeaponsCreatureBloodBurstScale;
        public static ConfigEntry<string> WeaponsCreatureBloodFleshTint;
        public static ConfigEntry<string> WeaponsCreatureBloodInsectTint;

        // The per-family ammunition settings ("Rounds Per .357 Box", "Scrap Pool Rarity ...") left
        // this file in #269. They live in per-family sections bound by ArmoryContentConfig, and
        // ArmoryConfigMigration carries every old value across; nothing here reads them any more.
        public static ConfigEntry<bool> AmmoDevSpawnKeyEnabled;

        public static ConfigEntry<float> FlameStreamAttackSeconds;
        public static ConfigEntry<float> FlameStreamReleaseSeconds;
        public static ConfigEntry<float> FlameStreamLightLumens;
        public static ConfigEntry<float> FlameStreamBrightness;
        public static ConfigEntry<bool> WeaponSwitchDebugLogging;
        public static ConfigEntry<bool> FlameStreamLightEnabled;
        public static ConfigEntry<bool> FlameDamageDebugLogging;

        public static ConfigEntry<bool> ScorchMarksEnabled;
        public static ConfigEntry<float> ScorchMarkDwellSeconds;
        public static ConfigEntry<float> ScorchMarkSpacing;
        public static ConfigEntry<int> ScorchMarkPoolSize;
        public static ConfigEntry<bool> ScorchMarkForceReceiveDecals;

        public static ConfigEntry<bool> GroundFireEnabled;
        public static ConfigEntry<float> GroundFireDwellSeconds;
        public static ConfigEntry<float> GroundFireRadius;
        public static ConfigEntry<float> GroundFireDurationSeconds;
        public static ConfigEntry<int> GroundFireMaxPatches;

        // The weapon crosshair moved here whole (#266), so the entries it reads moved with it.
        // Y4NGZUpgrades no longer exposes global combat/world feedback settings. These entries
        // belong only to Better Armory's crosshair and interaction-reticle presentation.
        public static ConfigEntry<bool> CombatFeedbackEnabled;
        public static ConfigEntry<bool> CombatFeedbackHitMarkerEnabled;
        public static ConfigEntry<bool> CombatFeedbackHitSoundEnabled;
        public static ConfigEntry<bool> CombatFeedbackWeaponCrosshairEnabled;
        public static ConfigEntry<bool> CombatFeedbackWeaponFirePulseEnabled;

        public static ConfigEntry<bool> CrosshairAccuracySizingEnabled;
        public static ConfigEntry<bool> CrosshairHonestSizingOnly;
        public static ConfigEntry<VanillaCursorIconMode> CrosshairVanillaCursorIcon;

        public static ConfigEntry<bool> WorldFeedbackEnabled;
        public static ConfigEntry<bool> WorldFeedbackInteractionReticleEnabled;

        // Late Game Upgrades firearm upgrades (#443). See LguFirearmBridge.
        public static ConfigEntry<bool> LguApplyFirearmUpgrades;
        public static ConfigEntry<bool> LguHollowPoint;
        public static ConfigEntry<bool> LguLongBarrel;
        public static ConfigEntry<bool> LguSleightOfHand;
        public static ConfigEntry<bool> LguSilverBullets;
        public static ConfigEntry<bool> LguRenameTerminalText;

        internal static Vector3 WeaponsFpPropPosDeltaValue { get; private set; } = Vector3.zero;
        internal static Vector3 WeaponsFpPropRotDeltaValue { get; private set; } = Vector3.zero;
        internal static float WeaponsFpPropScaleMultValue { get; private set; } = 1f;

        /// <summary>
        /// Per-native-weapon world-mount tuning entries ("&lt;Name&gt; Visual Pos/Rot/Scale"),
        /// bound once per <see cref="WeaponCatalog.AllNative"/> config so a new native weapon gets
        /// its own dial by existing, and can never inherit another weapon's values — the fault the
        /// old M1911-only entries guarded against with an id check.
        /// </summary>
        private static readonly Dictionary<
            string, (ConfigEntry<string> Pos, ConfigEntry<string> Rot, ConfigEntry<float> Scale)>
            NativeWeaponVisualEntries =
                new Dictionary<string, (ConfigEntry<string>, ConfigEntry<string>, ConfigEntry<float>)>();

        /// <summary>
        /// Set from <see cref="Application.quitting"/>, and the ONLY thing that authorises teardown in
        /// <see cref="OnDestroy"/>. Static because the flag has to outlive the component: the plugin
        /// object can be destroyed long before the process ends (#277).
        /// </summary>
        private static bool _applicationQuitting;

        private Harmony _harmony;

        internal static bool TryGetNativeWeaponVisualConfig(
            string configId,
            out ConfigEntry<string> pos,
            out ConfigEntry<string> rot,
            out ConfigEntry<float> scale)
        {
            if (configId != null && NativeWeaponVisualEntries.TryGetValue(configId, out var entries))
            {
                pos = entries.Pos;
                rot = entries.Rot;
                scale = entries.Scale;
                return true;
            }

            pos = null;
            rot = null;
            scale = null;
            return false;
        }

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            // The only signal that separates "the process is ending" from "BepInEx just destroyed its
            // own manager object during a scene load". OnDestroy tears down on the first and must do
            // nothing on the second (#277).
            Application.quitting += OnApplicationQuitting;

            // Snapshot the config sources BEFORE the first Bind writes defaults into this plugin's
            // file - after that, "the file already defines this key" can no longer tell a player's
            // value from a default that was just created (#269).
            ArmoryConfigMigration.CaptureSources(Config.ConfigFilePath);

            BindConfig();

            // Y4NGZUI is optional. When present it owns the renderer and reads BetterArmory's live
            // weapon classification/config through this provider; otherwise the local HUD remains.
            CombatReticleHostBridge.Initialize();

            // Push the configured gameplay numbers onto the shared WeaponConfig instances. This
            // MUST stay above every registration call below: prefabs and Items are built FROM those
            // instances, so applying afterwards would leave the whole catalog on its authored values
            // for the session and make every gameplay knob look inert.
            ArmoryContentConfig.ApplyToCatalogs();

            // The session-lifetime coroutine host (#211). It hosted the grenade-throw janitor until
            // that ability was unregistered (#283); it still polls gameplay-UI visibility for the
            // weapon HUD and must outlive scenes and player objects.
            ArmoryPersistentRunner.Ensure();

            if (Keybinds == null)
            {
                Keybinds = new ArmoryKeybinds();
                Keybinds.ReloadWeapon.performed += WeaponReloadInput.OnReloadPerformed;
            }

            // The ammo reserve is per-save. Y4NGZUpgrades owns save identity; this subscribes to it.
            // Deferred by a frame rather than called straight through: this plugin no longer
            // declares a soft dependency on Y4NGZUpgrades (#309), so it chainloads FIRST and that
            // assembly is not in the AppDomain yet at this point in Awake.
            ArmorySaveBridge.InstallAfterChainload();

            WeaponDevSpawnHost.Enabled = WeaponsDevSpawnEnabled.Value;
            WeaponDevSpawnHost.AutoSpawn = WeaponsDevAutoSpawn.Value;
            Key? weaponSpawnKey = ParseKey(WeaponsDevSpawnKey.Value);
            if (weaponSpawnKey.HasValue)
                WeaponDevSpawnHost.SpawnKey = weaponSpawnKey.Value;

            WeaponCreatureBlood.Enabled = WeaponsCreatureBlood.Value;
            WeaponCreatureBlood.BurstScale = WeaponsCreatureBloodBurstScale.Value;
            // Color.clear is the blood system's "draw the authored asset colour" sentinel, which is
            // exactly what an empty config value should mean — hence Vector3.zero as the fallback,
            // whose alpha is zero. See ImpactMaterialCatalog.FleshTint.
            ImpactMaterialCatalog.FleshTint = ToTint(WeaponsCreatureBloodFleshTint.Value, Color.clear);
            ImpactMaterialCatalog.InsectTint =
                ToTint(WeaponsCreatureBloodInsectTint.Value, ImpactMaterialCatalog.DefaultInsectTint);

            WeaponVfxDiagnostics.Enabled = WeaponsVfxDiagnostics.Value;
            WeaponFirstPersonAnimation.FingerCurlDiagnostics = WeaponsFingerCurlDiagnostics.Value;
            WeaponVfxDiagnostics.AimProbeZeroSpread = WeaponsAimProbeZeroSpread.Value;
            WeaponDevSpawnHost.VfxIsolationKey = ParseKey(WeaponsVfxIsolationKey.Value);
            Y4NGZWeaponBallistics.LegacyEnemySpherecast = WeaponsLegacyEnemySpherecast.Value;
            WeaponBulletHoleDecals.Configure(
                WeaponsBulletHoleDecalsEnabled.Value,
                WeaponsBulletHoleDecalLifetime.Value,
                WeaponsBulletHoleDecalFadeSeconds.Value,
                WeaponsBulletHoleDecalMaxLive.Value,
                WeaponsBulletHoleDecalScale.Value);

            // Same reasoning as the zero-spread warning below: this flag silently decides whether
            // damage follows the bullet or a 35 m capsule, and a shot that "should have hit" is the
            // hardest thing to diagnose from a play session.
            if (WeaponsLegacyEnemySpherecast.Value)
            {
                Log.LogWarning(
                    "[Y4NGZWeaponVfx] Legacy Enemy Spherecast is ON: enemy damage ignores the pellet " +
                    "direction and sweeps a 5 m sphere from 10 m behind the shooter (#116). The " +
                    "crosshair does not describe what takes damage while this is on.");
            }

            // Unconditional, and a warning rather than info: this one config value silently changes
            // where bullets go. A dev flag left on after a probe run must never be something the
            // next session has to deduce from the ballistics feeling wrong.
            if (WeaponsAimProbeZeroSpread.Value)
            {
                Log.LogWarning(
                    "[Y4NGZWeaponVfx] Aim Probe Zero Spread is ON: every native weapon fires with a " +
                    "zero-degree cone. Diagnostic only — turn it off for normal play.");
            }
            if (WeaponsAimProbeZeroSpread.Value && !WeaponsVfxDiagnostics.Value)
            {
                Log.LogWarning(
                    "[Y4NGZWeaponVfx] Aim Probe Zero Spread is on but VFX Diagnostics is off, so the " +
                    "probe will not report anything. Enable 'Weapons / VFX Diagnostics' to read the run.");
            }

            ApplyWeaponVisualConfig();
            ApplyWeaponFpPropConfig();

            _harmony = new Harmony(Guid);
            _harmony.PatchAll(typeof(Plugin).Assembly);
            LguFirearmBridge.InstallTerminalTextPatches(_harmony);

            // Best-effort now; the StartOfRound.Awake patch is the reliable registration fallback.
            WeaponRegistry.TryRegisterAll();

            // Native weapons and ammo pickups depend on no vanilla asset, and DawnLib's item
            // registries do not freeze until the StartOfRound.Start PREFIX — its allItemsList
            // injection happens in its own StartOfRound.Awake detour, so a DefineItem issued here at
            // plugin Awake precedes both. Registering now means the catalog exists even if a later
            // hook never fires, which is exactly the failure #277 was: patches silently removed, no
            // hook ever ran, and nothing said so. The hook call sites stay as idempotent fallbacks.
            try
            {
                NativeWeaponRegistry.TryRegisterAll();
            }
            catch (Exception e)
            {
                Log.LogError($"[Y4NGZNative] Registration during plugin Awake threw safely: {e}");
            }

            try
            {
                AmmoPickupRegistry.TryRegisterAll();
            }
            catch (Exception e)
            {
                Log.LogError($"[Y4NGZAmmo] Registration during plugin Awake threw safely: {e}");
            }

            WeaponDevSpawnHost.Ensure();
            AmmoPickupDevSpawnHost.Enabled = AmmoDevSpawnKeyEnabled.Value;
            AmmoPickupDevSpawnHost.Ensure();

            // One-line summary receipt. Zero on every counter is a real, reportable outcome — before
            // #277 it was indistinguishable from the registration code never having run at all.
            Log.LogInfo(
                $"[Y4NGZWeapons] registration pass: native={NativeWeaponRegistry.RegisteredCount} " +
                $"ammo={AmmoPickupRegistry.RegisteredCount} clones={WeaponRegistry.RegisteredCount}");

            Log.LogMessage($"{Name} {Version} loaded");
        }

        /// <summary>
        /// Torn down ONLY at application quit.
        ///
        /// This object is BepInEx's own <c>BepInEx_Manager</c> GameObject, and with
        /// <c>[Chainloader] HideManagerGameObject</c> false — its raw default, which Gale writes into
        /// a fresh profile — BepInEx destroys it on the first scene transition. OnDestroy therefore
        /// fires MID-SESSION, one line after chainloading finishes. Unpatching there removed every
        /// Harmony patch in this plugin before a single one had run, with no error anywhere: no
        /// weapons, no ammo, no crosshair, and a clean log (#277). Nothing may be torn down here
        /// unless the application is actually quitting.
        /// </summary>
        private void OnDestroy()
        {
            if (!_applicationQuitting)
            {
                Log?.LogWarning(
                    "[Y4NGZWeapons] The plugin host GameObject was destroyed mid-session (BepInEx " +
                    "[Chainloader] HideManagerGameObject is false). Harmony patches remain ACTIVE and " +
                    "nothing was torn down; gameplay continues normally.");
                return;
            }

            if (Keybinds != null && Keybinds.ReloadWeapon != null)
                Keybinds.ReloadWeapon.performed -= WeaponReloadInput.OnReloadPerformed;
            Keybinds = null;
            ArmoryCombatReticlePatch.Shutdown();
            _harmony?.UnpatchSelf();
        }

        private static void OnApplicationQuitting()
        {
            _applicationQuitting = true;
        }

        private void BindConfig()
        {
            WeaponSwitchDebugLogging = Config.Bind("Weapons", "Switch Debug Logging", false,
                "Log item and animator state before and after weapon inventory switches for troubleshooting.");
            FlameStreamAttackSeconds = Config.Bind("Flamethrower Stream", "Attack Seconds", FlamethrowerStreamEnvelope.DefaultAttackSeconds,
                "Seconds the flamethrower stream takes to ramp from idle to full intensity.");
            FlameStreamReleaseSeconds = Config.Bind("Flamethrower Stream", "Release Seconds", FlamethrowerStreamEnvelope.DefaultReleaseSeconds,
                "Seconds for the visible flame, light and sound to taper out after release. Stream damage and fuel use stop immediately.");
            // Lumens, not the legacy 'Light Intensity' key (#397). The game renders through HDRP,
            // where a bare Light.intensity of 4.5 is 4.5 candela and vanishes next to the additive
            // flame; the old key is left orphaned so a saved 4.5 is never read as 4.5 lumens.
            FlameStreamLightLumens = Config.Bind("Flamethrower Stream", "Light Lumens", FlamethrowerStreamEnvelope.DefaultLightLumens,
                "Brightness in lumens of the point light that rides inside the flamethrower stream at full intensity. " +
                "Zero removes the cast light. Flame Brightness controls the visible plume separately.");
            FlameStreamBrightness = Config.Bind("Flamethrower Stream", "Flame Brightness", FlamethrowerStreamEnvelope.DefaultFlameBrightness,
                "Emissive brightness of the flame particles relative to the vanilla Old Bird effect (1). Does not change damage.");
            FlameStreamLightEnabled = Config.Bind("Flamethrower Stream", "Light Enabled", true,
                "Spawn a flickering fire light inside the flamethrower stream.");
            FlameDamageDebugLogging = Config.Bind("Flamethrower Stream", "Damage Debug Logging", false,
                "Write one log line for every point of creature damage the flame thrower or its ground fire lands " +
                "(channel, creature, force, remaining HP, time). Host only. Leave off in normal play.");

            ScorchMarksEnabled = Config.Bind("Scorch Marks", "Enabled", true,
                "Leave scorch marks on floors and walls where the flamethrower stream dwells.");
            ScorchMarkDwellSeconds = Config.Bind("Scorch Marks", "Dwell Seconds", 0.6f,
                "Seconds the stream must stay on one patch of surface before it leaves a mark.");
            ScorchMarkSpacing = Config.Bind("Scorch Marks", "Minimum Spacing", 1.2f,
                "Metres between scorch marks on the same surface. Also the size of the patch the dwell timer charges.");
            ScorchMarkPoolSize = Config.Bind("Scorch Marks", "Pool Size", 32,
                "Hard cap on live scorch marks. Past the cap the oldest mark is moved to the newest hit.");
            ScorchMarkForceReceiveDecals = Config.Bind("Scorch Marks", "Force Surface Decal Reception", true,
                "Turn HDRP decal reception on for struck surfaces. Only used when the vanilla mark is a decal projector; interior materials ship with reception off.");

            GroundFireEnabled = Config.Bind("Ground Fire", "Enabled", true,
                "Leave a burning patch on the floor where the flamethrower stream dwells.");
            GroundFireDwellSeconds = Config.Bind("Ground Fire", "Dwell Seconds", 1.0f,
                "Seconds the stream must stay on one patch of floor before it catches light.");
            GroundFireRadius = Config.Bind("Ground Fire", "Patch Radius", 1.6f,
                "Radius in metres of a ground-fire patch. Also the spacing that stops patches stacking.");
            GroundFireDurationSeconds = Config.Bind("Ground Fire", "Burn Seconds", 5.0f,
                "Seconds a ground-fire patch burns before it fades out.");
            GroundFireMaxPatches = Config.Bind("Ground Fire", "Max Patches", 6,
                "Hard cap on live ground-fire patches. Spawning past the cap extinguishes the oldest.");

            // Dev spawning ships OFF (#353). These three keys hand a hosting player free weapons and
            // free ammunition out of thin air, which is not a diagnostic — it is the loot economy
            // switched off. ArmoryConfigMigration.ResetRetiredDevDefaults resets an existing config
            // file that still carries the old shipped-on values, because a default flip alone reaches
            // exactly zero already-deployed profiles.
            WeaponsDevSpawnEnabled = Config.Bind("Weapons", "Dev Spawn Enabled", false,
                "Dev-only: allow spawning a Heavy Shotgun with a hotkey (host only). Off in shipped builds; turn on only to test.");
            WeaponsDevAutoSpawn = Config.Bind("Weapons", "Dev Auto Spawn", false,
                "Dev-only: auto-spawn one Heavy Shotgun a few seconds after you gain control while hosting. Off in shipped builds; requires 'Dev Spawn Enabled'.");
            WeaponsDevSpawnKey = Config.Bind("Weapons", "Dev Spawn Key", "Home",
                "Key to dev-spawn a Heavy Shotgun in front of the local player. Use Unity InputSystem Key names.");
            WeaponsHsVisualPos = Config.Bind("Weapons", "Heavy Shotgun Visual Pos", "0,0,0",
                "Heavy Shotgun native visual-root position nudge 'x,y,z' on top of its accepted grip mount. Re-read on each spawn.");
            WeaponsHsVisualRot = Config.Bind("Weapons", "Heavy Shotgun Visual Rot", "0,0,0",
                "Heavy Shotgun native visual-root euler nudge 'x,y,z' on top of its accepted grip mount. Re-read on each spawn.");
            WeaponsHsVisualScale = Config.Bind("Weapons", "Heavy Shotgun Visual Scale", 1f,
                "Heavy Shotgun native visual-root scale multiplier on top of its accepted 1.5523 base scale. Re-read on each spawn.");
            WeaponsRevolverVisualPos = Config.Bind("Weapons", "Revolver Visual Pos", "0,0,0",
                "Revolver native visual-root position nudge 'x,y,z' on top of its accepted grip mount. Re-read on each spawn.");
            WeaponsRevolverVisualRot = Config.Bind("Weapons", "Revolver Visual Rot", "0,0,0",
                "Revolver native visual-root euler nudge 'x,y,z' on top of its accepted grip mount. Re-read on each spawn.");
            WeaponsRevolverVisualScale = Config.Bind("Weapons", "Revolver Visual Scale", 1f,
                "Revolver native visual-root scale multiplier on top of its accepted 1.4427 base scale. Re-read on each spawn.");
            // Zero in shipped builds (#353). Despite the name this is NOT limited to dev-spawned guns:
            // Y4NGZWeaponBase.TryDevGrantReserve runs it on every equip, so a non-zero value gives a
            // player who picks up a scrap-spawned weapon with an empty reserve a free magazine.
            WeaponsDevGrantShells = Config.Bind("Weapons", "Dev Grant Shells When Empty", 0,
                "Dev-only: when a gun is equipped and finds its ammo reserve empty, top it up to this amount so reload-from-reserve is testable without looting. 0 = off, which is the shipped value.");
            WeaponsDisableConflictingItems = Config.Bind("Weapons", "Disable Conflicting Weapon Items", true,
                "When another mod registers an item with the same name as one of our weapons (e.g. a second 'Heavy Shotgun'), rename it with a [disabled by Y4NGZ] tag and remove it from moon scrap pools so the right gun is unambiguous.");
            WeaponsCameraResidueJanitor = Config.Bind("Weapons", "Camera Residue Janitor", true,
                "Heal safe local gameplay-camera yaw/roll residue after recoil and live-body animation sessions. Disable only for camera-writer diagnostics.");
            WeaponsHeavyShotgunFpAnimation = Config.Bind("Weapons", "Heavy Shotgun FP Animation", true,
                "Enable the Heavy Shotgun first-person arms and animated prop interaction.");
            WeaponsFpLeftHandGunAnchor = Config.Bind("Weapons", "FP Left Hand Gun Anchor", true,
                "Re-anchor the first-person Heavy Shotgun left-hand IK target to the actual gun prop pose each frame.");
            WeaponsFpPropPosDelta = Config.Bind("Weapons", "FP Prop Pos Delta", "0,0,0",
                "First-person Heavy Shotgun prop local position delta 'x,y,z' in meters. Re-read on each interaction start.");
            WeaponsFpPropRotDelta = Config.Bind("Weapons", "FP Prop Rot Delta", "0,0,0",
                "First-person Heavy Shotgun prop local euler rotation delta 'x,y,z' in degrees. Re-read on each interaction start.");
            WeaponsFpPropScaleMult = Config.Bind("Weapons", "FP Prop Scale Mult", 1f,
                "First-person Heavy Shotgun prop local scale multiplier. Re-read on each interaction start.");
            WeaponsVfxDiagnostics = Config.Bind("Weapons", "VFX Diagnostics", false,
                "Diagnostic-only: report what the weapon fire path DID — which ItemActivate branch ran, the resolved muzzle position, which bundle the flash prefab came from, and each particle renderer's mesh/material/shader. One line per event per session, never per shot. Off by default; enable only when chasing a missing effect.");
            WeaponsFingerCurlDiagnostics = Config.Bind("Weapons", "Finger Curl Diagnostics", false,
                "Diagnostic-only: log the live first-person finger, fingertip, and thumb curl deltas every two seconds while a weapon is held. Off by default; enable only when tuning the hand pose.");
            WeaponsMuzzleFlashScale = Config.Bind("Weapons", "Muzzle Flash Scale", 1f,
                "Uniform scale on the muzzle flash effect. The RVFX effects are authored at rifle proportions (5-30 cm particles); raise this if a pistol flash reads too small. Look tuning, no in-game verdict yet.");
            WeaponsImpactScale = Config.Bind("Weapons", "Impact Burst Scale", 1f,
                "Uniform scale on the surface impact burst (dust and debris) spawned where a native weapon's shot lands. Authored at rifle proportions in the same RVFX pack as the muzzle flash. Look tuning, no in-game verdict yet.");
            WeaponsBulletHoleDecalsEnabled = Config.Bind("Weapons", "Bullet Hole Decals", true,
                "Place fading RVFX mesh-quad bullet holes on world surfaces hit by native Y4NGZ weapons (#85). Players, creatures, and held items are excluded by the shared impact-surface guard.");
            WeaponsBulletHoleDecalScale = Config.Bind("Weapons", "Bullet Hole Decal Scale", 1f,
                "Uniform size multiplier on bullet-hole mesh quads. Clamped to 0.1-5.0; 1.0 is the RVFX authored size and remains unverified in game.");
            WeaponsBulletHoleDecalLifetime = Config.Bind("Weapons", "Bullet Hole Decal Lifetime",
                WeaponBulletHoleDecals.DefaultLifetimeSeconds,
                "Seconds a bullet hole remains alive, including its fade. Clamped to 5-120 seconds; lowered from 45 to 15 (#180) because sustained automatic fire saturated the cap with overlapping quads.");
            WeaponsBulletHoleDecalFadeSeconds = Config.Bind("Weapons", "Bullet Hole Decal Fade Seconds",
                WeaponBulletHoleDecals.DefaultFadeSeconds,
                "Seconds at the end of each bullet hole's lifetime spent fading through a MaterialPropertyBlock. Clamped between zero and the configured lifetime; creates no material instances. Lowered from 10 to 2 (#180): a fading decal is excluded from the SRP Batcher, so long fades made every live decal its own draw call.");
            WeaponsBulletHoleDecalMaxLive = Config.Bind("Weapons", "Bullet Hole Decal Max Live",
                WeaponBulletHoleDecals.DefaultMaxLive,
                "Global Upgrades-owned bullet-hole cap across every player. Oldest marks retire first; clamped to 8-256 and deliberately separate from the Y4NGZBloodFX blood-decal budget.");

            // One Visual Pos/Rot/Scale triple per native weapon, named after the weapon. The M1911's
            // entries ("M1911 Visual ...", calibrated rot 272.6,279.1,2.7) were removed 2026-07-29
            // with the weapon's scrap; orphaned keys in an existing config file are harmless —
            // BepInEx leaves unbound keys alone and nothing reads them.
            NativeWeaponVisualEntries.Clear();
            foreach (WeaponConfig native in WeaponCatalog.AllNative())
            {
                if (native.Id == WeaponCatalog.HeavyShotgunId)
                {
                    // Reuse the long-shipped Heavy keys. Binding them a second time would create
                    // two owners for one BepInEx definition and would also discard their delta semantics.
                    NativeWeaponVisualEntries[native.Id] =
                        (WeaponsHsVisualPos, WeaponsHsVisualRot, WeaponsHsVisualScale);
                    continue;
                }

                if (native.Id == WeaponCatalog.RevolverId)
                {
                    // Same reuse, same reason (#117). The loop below would name these keys
                    // "Revolver Visual Pos"/"Rot"/"Scale" — the exact keys already bound above for
                    // the clone generation — so falling through would bind one definition twice.
                    NativeWeaponVisualEntries[native.Id] =
                        (WeaponsRevolverVisualPos, WeaponsRevolverVisualRot, WeaponsRevolverVisualScale);
                    continue;
                }

                NativeWeaponVisualEntries[native.Id] = (
                    Config.Bind("Weapons", native.DisplayName + " Visual Pos", "0,0,0",
                        native.DisplayName + " visual-root local position offset 'x,y,z' under the item root. Moves the model AND every landmark derived from it (muzzle, ejection port, sights). Re-read on each spawn."),
                    Config.Bind("Weapons", native.DisplayName + " Visual Rot", "0,0,0",
                        native.DisplayName + " visual-root local euler rotation 'x,y,z'. To calibrate after a mount change, enable VFX Diagnostics, fire once, and paste the logged 'suggestedVisualLocalEuler' here. Re-read on each spawn."),
                    Config.Bind("Weapons", native.DisplayName + " Visual Scale", 1f,
                        native.DisplayName + " visual-root uniform scale, for presenting the dimensionally accurate model at Lethal Company's larger-than-life prop proportions. Landmarks scale with it but the bore direction does not; the grab collider follows on its own. The muzzle flash does NOT: raise 'Muzzle Flash Scale' alongside this one."));
            }

            WeaponsAuthoredAudioGain = Config.Bind("Weapons", "Authored Audio Gain", 1.6f,
                "Volume multiplier on AUTHORED weapon clips only — the bundled fire and reload takes. The vanilla shotgun clips that still fill the unauthored slots (dry fire, safety) are already mixed against the game and are deliberately left alone, so raising this does not drift them out of balance. The pack's samples sit quieter than Lethal Company's, which is what this corrects. Above ~2 the louder transients start to clip.");
            WeaponsNativeSuppressVanillaBodyTriggers = Config.Bind("Weapons", "Native Suppress Vanilla Body Triggers", true,
                "Stop native Y4NGZ weapons firing vanilla's ShootShotgun/ReloadShotgun/SwitchGunSafety animator parameters into a player body the animation API currently owns. Required by the runtime wiring contract: never fire fallback vanilla triggers into an externally owned custom controller. When no Y4NGZ interaction is active the vanilla triggers still play, because no authored body animation exists to replace them yet (#96).");
            WeaponsThirdPersonRestDelaySeconds = Config.Bind("Weapons", "Third Person Rest Delay Seconds", ThirdPersonRestPose.DefaultDelaySeconds,
                "Seconds without a shot or reload before a third-person holder lowers the weapon to its rest pose; the next shot, reload or re-equip raises it. Third person only (other players, and your own body under a third-person camera); first-person arms never lower. Every client decides this from the shots and reloads it already sees, so nothing extra is sent. 0 turns the rest pose off. Weapons whose third-person pack has no rest state yet simply stay raised.");
            WeaponsAimProbeZeroSpread = Config.Bind("Weapons", "Aim Probe Zero Spread", false,
                "Diagnostic-only (#111): collapse every native weapon's spread cone to zero so the aim probe measures the shot RAY instead of the pattern drawn around it, making its pass criteria geometric identities rather than statistics. This CHANGES BALLISTICS while it is on — in multiplayer, leave it to the host or expect the shooter and everyone else to disagree about where a shot went. Read the 'AIM VERDICT' line in the log. Off by default.");
            WeaponsImpactAudioEnabled = Config.Bind("Weapons", "Impact Audio Enabled", true,
                "Play authored-first per-material bullet-impact audio where a round lands, with Lethal Company's footstepSurfaces[i].hitSurfaceSFX as the safe material fallback (#118). Unknown or clipless surfaces use the authored General pool when available. Creature hits are NOT played here: EnemyType.hitBodySFX already fires inside IHittable.Hit.");
            WeaponsImpactAudioVolume = Config.Bind("Weapons", "Impact Audio Volume", 0.75f,
                "Volume of authored-first per-surface bullet impacts and their vanilla fallback. Default 0.75; live mix verdict still pending (#118).");
            WeaponsLegacyEnemySpherecast = Config.Bind("Weapons", "Legacy Enemy Spherecast", false,
                "Escape hatch (#116): restore the pre-2026-08-02 enemy damage cast — a 5 metre sphere swept from 10 m BEHIND the shooter along the un-spread aim vector, out to 25 m. That shape damaged every enemy in a roughly 10 m wide, 35 m long capsule regardless of where the bullet actually went, which made the crosshair and the whole accuracy model decorative for damage. Native weapons now resolve enemies per pellet, on the pellet's own direction, within 'EnemyCastRadiusMeters' and no further than the pellet actually travelled. Turn this on only to A/B the old feel; it cannot be right, only familiar.");
            WeaponsCreatureBlood = Config.Bind("Weapons", "Creature Blood", true,
                "Make flesh and insectoid creatures bleed where a bullet lands (#120), using the optional Y4NGZBloodFX plugin's blood system — the same bursts, splatter and decal budget that player blood uses, so the '08 - Blood FX' section of com.y4ngz.bloodfx.cfg governs how much of it there is. Robots spark instead and never bleed; ghosts and unclassified creatures draw nothing. Y4NGZBloodFX is NOT a dependency: without it installed, creature hits simply draw no blood. Turning Blood FX off there turns this off with it; this switch exists to judge creature blood separately from player blood.");
            WeaponsCreatureBloodBurstScale = Config.Bind("Weapons", "Creature Blood Burst Scale", 1f,
                "How big a creature blood burst is, as a multiplier on the authored size (#147). 1.0 is the size every blood burst has been since the system shipped — and that size was authored for a PLAYER wound seen at melee range, never judged on a creature at shooting distance. Raise this if wounds read too small. Per-weapon spread is applied on top: small caliber 1.0, rifle rounds 1.45, shotgun 1.7, grenades 2.2. This scales the burst's SIZE; '[08 - Blood FX] Intensity' in com.y4ngz.bloodfx.cfg scales its particle COUNT, which is a different question.");
            WeaponsCreatureBloodFleshTint = Config.Bind("Weapons", "Flesh Blood Tint", string.Empty,
                "Colour that flesh creatures bleed, as 'r,g,b' from 0 to 1. LEAVE EMPTY for the authored red — the blood assets are already red and their textures are greyscale masks, so an empty value draws the shipped look untouched rather than tinting red over red. Set a value only to push human/animal blood somewhere else deliberately.");
            WeaponsCreatureBloodInsectTint = Config.Bind("Weapons", "Insect Blood Tint", "0.32,0.44,0.06",
                "Colour that insectoid creatures bleed (spiders, centipedes, bees, hoarding bugs), as 'r,g,b' from 0 to 1. Empty falls back to this same green. The decal masks are authored for red, so a strongly shifted hue can read muddy — if one does, the fix is a dedicated asset rather than a further push on this number.");
            WeaponsVfxIsolationKey = Config.Bind("Weapons", "VFX Isolation Test Key", "F9",
                "Diagnostic-only: spawns the muzzle flash unparented 1.5 m in front of the camera and reports it, separating 'the effect does not render' from 'the effect is mounted where you cannot see it'. Requires VFX Diagnostics. Use Unity InputSystem Key names; empty disables.");

            AmmoDevSpawnKeyEnabled = Config.Bind("Ammo", "Dev Spawn Key Enabled", false,
                "Dev-only: while hosting, press Insert to spawn one of each ammo pickup near the local player. Off in shipped builds; turn on only to test.");

            CombatFeedbackEnabled = Config.Bind("Combat Feedback", "Enabled", true, "Enable global combat feel improvements such as hit markers and enemy hit flashes.");
            CombatFeedbackHitMarkerEnabled = Config.Bind("Combat Feedback", "Hit Marker Enabled", true, "Show a brief center-screen hit marker when the local player hits an enemy.");
            CombatFeedbackHitSoundEnabled = Config.Bind("Combat Feedback", "Hit Sound Enabled", true, "Play a small UI tick when the local player hits an enemy.");
            CombatFeedbackWeaponCrosshairEnabled = Config.Bind("Combat Feedback", "Weapon Crosshair Enabled", true, "Show a subtle center crosshair while holding a Better Armory weapon or a vanilla shotgun. Other mods' guns, melee weapons, and tools draw nothing.");
            CombatFeedbackWeaponFirePulseEnabled = Config.Bind("Combat Feedback", "Weapon Fire Pulse Enabled", true, "Pulse the weapon crosshair when firing an aimed/projectile weapon.");

            CrosshairAccuracySizingEnabled = Config.Bind("Crosshair", "Accuracy Sizing", true,
                "Size the weapon crosshair from the cone the weapon would actually fire right now — its spread plus movement, stance, fire and recoil bloom — projected through the live camera FOV. Shotgun brackets draw at a third of their pattern so they stay a compact reticle rather than a frame around the view. Off falls back to the old fixed 16-24 px gap for every weapon except the shotgun bracket, which keeps its resolution-relative fixed size.");
            CrosshairHonestSizingOnly = Config.Bind("Crosshair", "Honest Sizing Only", true,
                "Only size the crosshair from spread when that spread reaches a bullet. The cloned first-generation weapons fire through vanilla ShootGun, which applies NO spread at all, so their authored cone is decoration — with this on they draw a fixed per-family size instead of a number nothing consumes. Each weapon stops being cosmetic as it migrates to the native base (#117). Turn off to let those weapons bloom cosmetically anyway.");
            CrosshairVanillaCursorIcon = Config.Bind("Crosshair", "Vanilla Cursor Icon", VanillaCursorIconMode.Hide,
                "How the vanilla centre interaction icon coexists with Better Armory's target cue while a Better Armory weapon or vanilla shotgun is held. Hide replaces it only while that cue is active, Fade keeps it enabled at zero alpha for compatibility, and Show leaves both visible. With no such weapon held, or with the Interaction Reticle disabled, the vanilla icon is never touched.");

            WorldFeedbackEnabled = Config.Bind("World Feedback", "Enabled", true,
                "Enable Better Armory's global client-side interaction, scrap, near miss, and scan feedback. This affects ordinary gameplay even when no weapon is held and the Y4NGZ Upgrades menu is closed.");
            WorldFeedbackInteractionReticleEnabled = Config.Bind("World Feedback", "Interaction Reticle Enabled", true,
                "Replace the vanilla interaction icon with a small centre cue inside the weapon crosshair while a Better Armory weapon or vanilla shotgun is held and a pickup or interactable is targeted. With anything else in hand the vanilla icon shows as normal. Turn this off to keep the vanilla icon while holding weapons too.");

            // #443, #435. Every switch is read live, per shot, hit or reload, so a change applies
            // without a restart (terminal text excepted: LGU builds it when its store loads).
            LguApplyFirearmUpgrades = Config.Bind("Late Game Upgrades", "Apply Firearm Upgrades", true,
                "Apply your Late Game Upgrades Hollow Point, Long Barrel, Sleight of Hand and Silver Bullets ranks to Better Armory firearms (the Flame Thrower is not a firearm), and your Bullet Resistance to Better Armory and blacksite soldier gunshots that hit you. Your own value gates your range, reload speed, resistance and terminal text. The host's value also decides whether anyone's extra damage, longer damage range and Ghost Girl kills are applied. Does nothing without Late Game Upgrades.");
            LguHollowPoint = Config.Bind("Late Game Upgrades", "Hollow Point", true,
                "Hollow Point raises firearm enemy damage in proportion to its bonus on the vanilla shotgun's close-range hit (+1 on 5 is +20%). Pellet damage is rounded fairly so the average matches. The host's value can refuse the extra damage for everyone.");
            LguLongBarrel = Config.Bind("Late Game Upgrades", "Long Barrel", true,
                "Long Barrel lengthens firearm range and stretches the damage falloff by the same percentage. Friendly-fire range is unchanged, as on the vanilla shotgun. The host's value can refuse the longer damage range for everyone; the shot then still travels further but only damages creatures within the normal range.");
            LguSleightOfHand = Config.Bind("Late Game Upgrades", "Sleight of Hand", true,
                "Sleight of Hand shortens firearm reloads by Late Game Upgrades' own reload-time scale (12.5% per 25% advertised). Reload sounds for everyone follow the shorter reload.");
            LguSilverBullets = Config.Bind("Late Game Upgrades", "Silver Bullets", true,
                "Silver Bullets lets your firearm kill a Ghost Girl it hits. The host carries out the kill, so the host's value can refuse it for everyone.");
            LguRenameTerminalText = Config.Bind("Late Game Upgrades", "Rename Terminal Text", true,
                "Reword these four upgrades in the Late Game Upgrades terminal so they say firearm instead of shotgun. Applies when the terminal store is built, so change it before loading a save.");

            // The generated per-weapon and per-ammo-family sections (#269). Bound last so the
            // migration below sees a complete entry set in one pass.
            ArmoryContentConfig.Bind(Config);

            // Carry pre-split and pre-rename values across.
            ArmoryConfigMigration.Apply(Config);

            // Then drop the keys that were retired rather than renamed (#286). After Apply, never
            // before: a retired key is read for the last time by that pass, if it is read at all.
            ArmoryConfigMigration.PruneRetiredKeys(Config);

            // Finally, turn off the dev/debug spawn settings that shipped enabled (#353). Last of the
            // three, because Apply above may be the pass that carries an old dev-spawn value into
            // this file, and this must see the value the entry actually ends up holding.
            ArmoryConfigMigration.ResetRetiredDevDefaults(Config);
            ArmoryConfigMigration.RetuneFlamethrowerDefaults(Config);

            // ResolveKeybindConflicts() ran here until 2026-08-22 (#283). The grenade key was the
            // only ability key this plugin owned, so with it unbound there was nothing left to
            // resolve; the helpers below are retained unchanged for the ability's return, when the
            // call and its one-line body come back together.
        }

        /// <summary>
        /// Reserves Y4NGZUpgrades' resolved ability keys (Ping, Field Mechanic, Field Operations,
        /// Command Net, Worklight Beacon, Shadow Step) and the menu/hotbar binds it already
        /// folded into its own set. Nothing is reserved when that plugin is absent, which is
        /// correct — none of those keys are claimed by anything then.
        /// </summary>
        private static void ReserveUpgradesKeys(HashSet<Key> used)
        {
            foreach (string name in UpgradesBridge.GetReservedKeyNames())
            {
                if (Enum.TryParse(name, ignoreCase: true, out Key parsed))
                    used.Add(parsed);
            }
        }

        private static void ReserveActionKeys(HashSet<Key> used, InputAction action)
        {
            if (action == null)
                return;

            foreach (InputBinding binding in action.bindings)
                ReserveKey(used, ParseKeyboardBindingPath(binding.effectivePath));
        }

        /// <summary>Maps a keyboard control path such as "&lt;Keyboard&gt;/r" to its <see cref="Key"/>.</summary>
        private static Key? ParseKeyboardBindingPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;

            const string prefix = "<Keyboard>/";
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return null;

            string control = path.Substring(prefix.Length).Trim();
            if (control.Length == 1 && control[0] >= '1' && control[0] <= '9')
                return Key.Digit1 + (control[0] - '1');
            if (control == "0")
                return Key.Digit0;

            return Enum.TryParse(control, ignoreCase: true, out Key parsed) ? parsed : (Key?)null;
        }

        private static void ReserveKey(HashSet<Key> used, Key? key)
        {
            if (key.HasValue)
                used.Add(key.Value);
        }

        private static void ResolveAbilityKey(
            HashSet<Key> used,
            ref Key? key,
            ConfigEntry<string> entry,
            Key preferredFallback,
            Key secondaryFallback,
            string label)
        {
            if (!key.HasValue)
                return;

            if (!used.Contains(key.Value))
            {
                used.Add(key.Value);
                return;
            }

            Key fallback = !used.Contains(preferredFallback) ? preferredFallback : secondaryFallback;
            if (used.Contains(fallback))
            {
                Log?.LogWarning($"{label} keybind conflicts with another ability key; {label} keybind disabled until config is changed.");
                key = null;
                return;
            }

            entry.Value = fallback.ToString().ToLowerInvariant();
            key = fallback;
            used.Add(fallback);
            Log?.LogWarning($"{label} keybind conflicted with another ability; reassigned to [{entry.Value}].");
        }

        public static string FormatKeyLabel(Key? key, string fallback)
        {
            string label = key.HasValue ? key.Value.ToString() : fallback;
            if (string.IsNullOrWhiteSpace(label))
                return "";

            if (label.StartsWith("Digit", StringComparison.OrdinalIgnoreCase))
                label = label.Substring("Digit".Length);
            else if (label.StartsWith("Numpad", StringComparison.OrdinalIgnoreCase))
                label = "NUM" + label.Substring("Numpad".Length);
            else if (label.StartsWith("Alpha", StringComparison.OrdinalIgnoreCase))
                label = label.Substring("Alpha".Length);

            return label.ToUpperInvariant();
        }

        /// <summary>Re-read the weapon-visual config from disk and push it into the visual system. Called
        /// on each dev spawn so held-gun alignment can be tuned live (edit config → spawn) without a rebuild.</summary>
        internal static void ReloadWeaponVisualConfig()
        {
            if (Instance == null)
                return;
            try { Instance.Config.Reload(); }
            catch (Exception e) { Log?.LogWarning($"[Y4NGZWeapons] config reload failed: {e.Message}"); }
            ApplyWeaponVisualConfig();
        }

        internal static void ReloadWeaponFpPropConfig()
        {
            if (Instance == null)
                return;
            try { Instance.Config.Reload(); }
            catch (Exception e) { Log?.LogWarning($"[Y4NGZWeapons.FP] config reload failed: {e.Message}"); }
            ApplyWeaponFpPropConfig();
        }

        private static void ApplyWeaponVisualConfig()
        {
            WeaponVisuals.HeavyShotgunPos = ParseVec(WeaponsHsVisualPos?.Value, Vector3.zero);
            WeaponVisuals.HeavyShotgunEuler = ParseVec(WeaponsHsVisualRot?.Value, Vector3.zero);
            WeaponVisuals.HeavyShotgunScale = WeaponsHsVisualScale != null ? WeaponsHsVisualScale.Value : 1f;
            WeaponVisuals.RevolverPos = ParseVec(WeaponsRevolverVisualPos?.Value, Vector3.zero);
            WeaponVisuals.RevolverEuler = ParseVec(WeaponsRevolverVisualRot?.Value, Vector3.zero);
            WeaponVisuals.RevolverScale = WeaponsRevolverVisualScale != null ? WeaponsRevolverVisualScale.Value : 1f;
        }

        private static void ApplyWeaponFpPropConfig()
        {
            WeaponsFpPropPosDeltaValue = ParseVec(WeaponsFpPropPosDelta?.Value, Vector3.zero);
            WeaponsFpPropRotDeltaValue = ParseVec(WeaponsFpPropRotDelta?.Value, Vector3.zero);
            WeaponsFpPropScaleMultValue = WeaponsFpPropScaleMult != null ? WeaponsFpPropScaleMult.Value : 1f;
        }

        /// <summary>Parse an 'x,y,z' config string, falling back when it is blank or malformed.
        /// Exposed so the weapon registries can read their own mount overrides at build time rather
        /// than having every value pushed to them.</summary>
        internal static Vector3 ParseVectorOrDefault(string s, Vector3 fallback) => ParseVec(s, fallback);

        /// <summary>
        /// An 'r,g,b' config string as an opaque colour, or <paramref name="fallback"/> when it is
        /// blank or malformed (#120).
        ///
        /// Alpha is forced to 1 on every parsed value and is never configurable, because alpha is
        /// not opacity here — the blood system reads a non-positive alpha as "use the authored asset
        /// colour", so a user who typed a colour and got no tint would have no way to tell that from
        /// the tint failing.
        /// </summary>
        private static Color ToTint(string configured, Color fallback)
        {
            if (string.IsNullOrWhiteSpace(configured))
                return fallback;

            Vector3 rgb = ParseVec(configured, new Vector3(float.NaN, 0f, 0f));
            if (float.IsNaN(rgb.x))
                return fallback;

            return new Color(
                Mathf.Clamp01(rgb.x), Mathf.Clamp01(rgb.y), Mathf.Clamp01(rgb.z), 1f);
        }

        private static Vector3 ParseVec(string s, Vector3 fallback)
        {
            if (string.IsNullOrWhiteSpace(s))
                return fallback;
            string[] p = s.Split(',');
            if (p.Length != 3)
                return fallback;

            var ci = System.Globalization.CultureInfo.InvariantCulture;
            const System.Globalization.NumberStyles ns = System.Globalization.NumberStyles.Float;
            if (float.TryParse(p[0].Trim(), ns, ci, out float x)
                && float.TryParse(p[1].Trim(), ns, ci, out float y)
                && float.TryParse(p[2].Trim(), ns, ci, out float z))
                return new Vector3(x, y, z);
            return fallback;
        }

        private static Key? ParseKey(string keyName)
        {
            if (string.IsNullOrWhiteSpace(keyName))
                return null;

            if (Enum.TryParse(keyName, ignoreCase: true, out Key parsed))
                return parsed;

            switch (keyName.ToLowerInvariant().Trim())
            {
                case "a": return Key.A;
                case "b": return Key.B;
                case "c": return Key.C;
                case "d": return Key.D;
                case "e": return Key.E;
                case "f": return Key.F;
                case "g": return Key.G;
                case "h": return Key.H;
                case "i": return Key.I;
                case "j": return Key.J;
                case "k": return Key.K;
                case "l": return Key.L;
                case "m": return Key.M;
                case "n": return Key.N;
                case "o": return Key.O;
                case "p": return Key.P;
                case "q": return Key.Q;
                case "r": return Key.R;
                case "s": return Key.S;
                case "t": return Key.T;
                case "u": return Key.U;
                case "v": return Key.V;
                case "w": return Key.W;
                case "x": return Key.X;
                case "y": return Key.Y;
                case "z": return Key.Z;
                case "capslock":
                case "caps": return Key.CapsLock;
                case "tab": return Key.Tab;
                case "space": return Key.Space;
                case "f1": return Key.F1;
                case "f2": return Key.F2;
                case "f3": return Key.F3;
                case "f4": return Key.F4;
                case "f5": return Key.F5;
                case "f6": return Key.F6;
                case "f7": return Key.F7;
                case "f8": return Key.F8;
                default:
                    Log?.LogWarning($"ParseKey: unrecognised key name '{keyName}'. Ability will use its default key.");
                    return null;
            }
        }
    }
}
