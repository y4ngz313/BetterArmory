using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.InputSystem;
using Y4NGZUpgrades.Gui;
using Y4NGZUpgrades.UITheme;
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
    // Y4NGZCore 1.0.12+ HUD surface slots, reached by reflection only through the v3 slot bridge
    // (Ui/OptionalHudSurfaces); soft so Core chainloads first and a HUD theme can bind the ammo row.
    [BepInDependency("com.y4ngz.core", BepInDependency.DependencyFlags.SoftDependency)]
    // Late Game Upgrades (#443), reached by reflection only through LguFirearmBridge. Declared so
    // it chainloads first and its plugin instance exists when the terminal-text patches install.
    // LGU depends on nothing that depends on this plugin, so the edge adds no cycle.
    [BepInDependency("com.malco.lethalcompany.moreshipupgrades", BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Guid = "com.y4ngz.betterarmory";
        public const string Name = "BetterArmory";
        public const string Version = "1.2.0";

        internal static Plugin Instance { get; private set; }
        internal static ManualLogSource Log { get; private set; }

        /// <summary>Better Armory's InputUtils action set: weapon reload, the chainsaw's rev, the
        /// throwable switch, the throw and the Portal Gun's grab/drop.</summary>
        internal static ArmoryKeybinds Keybinds { get; private set; }

        /// <summary>File name of the developer config (#820), in the same folder as the player's
        /// config file.</summary>
        internal const string DevConfigFileName = ArmoryConfigMigration.DevConfigFileName;

        /// <summary>
        /// Developer settings: diagnostics, the dev shell grant and the visual-mount nudges, kept out
        /// of the player's config file. Read from <see cref="DevConfigFileName"/> beside the player's
        /// file when that file exists; otherwise every developer key holds its default in memory and
        /// nothing is written, so a player never gets the file. A developer creates it by hand (an
        /// empty file is fine: the binds fill in every key). Created at the top of
        /// <see cref="BindConfig"/>.
        /// </summary>
        internal static ConfigFile DevConfig { get; private set; }

        // ---------------------------------------------------------------------------------------
        // Config. Every section name, key name, default and description below is a VERBATIM copy of
        // what Y4NGZUpgrades bound before the split (#266). Renames, migration and a shop-facing
        // rework are Phase 4 (#269) — a renamed key silently reverts every player who tuned the old
        // one back to the default, so fidelity here is the whole point.
        // ---------------------------------------------------------------------------------------

        public static ConfigEntry<string> WeaponsHsVisualPos;
        public static ConfigEntry<string> WeaponsHsVisualRot;
        public static ConfigEntry<float> WeaponsHsVisualScale;
        public static ConfigEntry<string> WeaponsRevolverVisualPos;
        public static ConfigEntry<string> WeaponsRevolverVisualRot;
        public static ConfigEntry<float> WeaponsRevolverVisualScale;
        public static ConfigEntry<int> WeaponsDevGrantShells;
        public static ConfigEntry<bool> WeaponsCameraResidueJanitor;
        public static ConfigEntry<float> WeaponsRecoilStrength;
        public static ConfigEntry<bool> WeaponsHeavyShotgunFpAnimation;
        public static ConfigEntry<bool> WeaponsFpLeftHandGunAnchor;
        public static ConfigEntry<string> WeaponsFpPropPosDelta;
        public static ConfigEntry<string> WeaponsFpPropRotDelta;
        public static ConfigEntry<float> WeaponsFpPropScaleMult;
        public static ConfigEntry<bool> WeaponsFingerCurlDiagnostics;
        public static ConfigEntry<float> WeaponsNetRopeWidthScale;
        public static ConfigEntry<bool> WeaponsLegacyEnemySpherecast;
        public static ConfigEntry<bool> WeaponsHitResolutionDiagnostics;
        public static ConfigEntry<bool> WeaponsBulletHoleDecalsEnabled;
        public static ConfigEntry<bool> WeaponsMeleeMarksEnabled;
        public static ConfigEntry<bool> WeaponsVanillaShovelMarks;
        public static ConfigEntry<bool> WeaponsNativeSuppressVanillaBodyTriggers;
        public static ConfigEntry<bool> WeaponsCreatureBlood;

        public static ConfigEntry<bool> WeaponSwitchDebugLogging;
        public static ConfigEntry<bool> FlameDamageDebugLogging;

        public static ConfigEntry<bool> ScorchMarksEnabled;

        internal static HostSetting<bool> GroundFireEnabled;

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
        internal static HostSetting<bool> LguApplyFirearmUpgrades;
        internal static HostSetting<bool> LguHollowPoint;
        internal static HostSetting<bool> LguLongBarrel;
        internal static HostSetting<bool> LguSleightOfHand;
        internal static HostSetting<bool> LguSilverBullets;
        public static ConfigEntry<bool> LguRenameTerminalText;

        internal static Vector3 WeaponsFpPropPosDeltaValue { get; private set; } = Vector3.zero;
        internal static Vector3 WeaponsFpPropRotDeltaValue { get; private set; } = Vector3.zero;
        internal static float WeaponsFpPropScaleMultValue { get; private set; } = 1f;

        /// <summary>
        /// Per-native-weapon world-mount tuning entries ("&lt;Name&gt; Visual Pos/Rot/Scale"),
        /// bound once per native weapon into <see cref="DevConfig"/>
        /// (<see cref="BindNativeWeaponVisualEntries"/>: Better Armory's own in
        /// <see cref="BindConfig"/>, an external one when it registers, #595) so a new native weapon
        /// gets its own dial by existing, and can never inherit another weapon's values — the fault
        /// the old M1911-only entries guarded against with an id check.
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

        /// <summary>
        /// The same Harmony instance, for patches applied after Awake on an optional mod's method
        /// resolved on first use (<see cref="ArmVisibilityOwner"/>'s First-Person View steer). Static
        /// for the same reason as <see cref="_applicationQuitting"/>: the plugin object can be
        /// destroyed mid-session (#277). Null before Awake.
        /// </summary>
        internal static Harmony HarmonyInstance { get; private set; }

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

        /// <summary>
        /// Binds <paramref name="native"/>'s "&lt;Name&gt; Visual Pos/Rot/Scale" triple in the
        /// <c>Weapons</c> section of <paramref name="config"/> and records it for
        /// <see cref="TryGetNativeWeaponVisualConfig"/>. Every weapon binds into
        /// <see cref="DevConfig"/> (#820): Better Armory's own from <see cref="BindConfig"/>, an
        /// external one when it registers (#595).
        /// </summary>
        internal static void BindNativeWeaponVisualEntries(ConfigFile config, WeaponConfig native)
        {
            if (config == null || native == null)
                return;

            NativeWeaponVisualEntries[native.Id] = (
                config.Bind("Weapons", native.DisplayName + " Visual Pos", "0,0,0",
                    native.DisplayName + " visual-root local position offset 'x,y,z' under the item root. Moves the model AND every landmark derived from it (muzzle, ejection port, sights). Re-read on each spawn."),
                config.Bind("Weapons", native.DisplayName + " Visual Rot", "0,0,0",
                    native.DisplayName + " visual-root local euler rotation 'x,y,z'. Re-read on each spawn."),
                config.Bind("Weapons", native.DisplayName + " Visual Scale", 1f,
                    native.DisplayName + " visual-root uniform scale, for presenting the dimensionally accurate model at Lethal Company's larger-than-life prop proportions. Landmarks scale with it but the bore direction does not; the grab collider follows on its own. The muzzle flash keeps its own size."));
        }

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            // The only signal that separates "the process is ending" from "BepInEx just destroyed its
            // own manager object during a scene load". OnDestroy tears down on the first and must do
            // nothing on the second (#277).
            Application.quitting += OnApplicationQuitting;

            // Snapshot the config sources BEFORE the first Bind fills defaults into this plugin's
            // entries - after that, "the file already defines this key" can no longer tell a player's
            // value from a default that was just created (#269).
            ArmoryConfigMigration.CaptureSources(Config.ConfigFilePath);

            BindConfig();

            // Y4NGZUI is optional. When present it owns the renderer and reads BetterArmory's live
            // weapon classification/config through this provider; otherwise the local HUD remains.
            CombatReticleHostBridge.Initialize();
            // Feeds Y4NGZUI's Immersive hotbar; the ammo counter hides while that hotbar owns the readout.
            HotbarAmmoHostBridge.Initialize();
            // Publishes the ammo readout to Y4NGZCore's HudAmmoReadout and reads a HUD theme's compact request.
            Y4NGZUpgrades.HUD.AmmoReadoutBridge.Initialize(message => Log?.LogInfo(message), message => Log?.LogWarning(message));
            // Y4NGZCore's HUD surface slots (1.0.12+) are optional and reached by name; without them
            // the weapon HUD keeps its stock look.
            OptionalHudSurfaces.Info = message => Log?.LogInfo(message);
            OptionalHudSurfaces.Warn = message => Log?.LogWarning(message);
            TerminalFontLookup.Info = message => Log?.LogInfo("[AmmoCounterHud] " + message);
            TerminalFontLookup.Warn = message => Log?.LogWarning("[AmmoCounterHud] " + message);
            TerminalFontLookup.MissingFontFallback = "the ammo counter uses the clock font.";

            // Push the configured gameplay numbers onto the shared WeaponConfig instances. This
            // stays above every registration call below: prefabs and Items are built FROM those
            // instances, so this startup pass decides their first values; every later pass, run
            // whenever the values in use change, re-copies into the registered Items and prefabs.
            ArmoryContentConfig.ApplyToCatalogs();

            // Hosts the grenade-throw janitor that must outlive scenes and player objects (#211),
            // and polls gameplay-UI visibility for the weapon HUD.
            ArmoryPersistentRunner.Ensure();

            if (Keybinds == null)
            {
                Keybinds = new ArmoryKeybinds();
                Keybinds.ReloadWeapon.performed += WeaponReloadInput.OnReloadPerformed;
            }

            // After the actions exist, because the Switch Throwable action takes part in the pass.
            ResolveKeybindConflictsAfterChainload();

            // The ammo reserve is per-save. Y4NGZUpgrades' SaveIdentityApi is the key authority when installed;
            // otherwise Better Armory keeps its own save identity (same key format and ES3 key). The mode settles one frame after the chainload.
            // Deferred by a frame rather than called straight through: this plugin no longer
            // declares a soft dependency on Y4NGZUpgrades (#309), so it chainloads FIRST and that
            // assembly is not in the AppDomain yet at this point in Awake.
            ArmorySaveBridge.InstallAfterChainload();

            WeaponCreatureBlood.Enabled = WeaponsCreatureBlood.Value;

            WeaponHitResolutionDiagnostics.Enabled = WeaponsHitResolutionDiagnostics.Value;
            WeaponFirstPersonAnimation.FingerCurlDiagnostics = WeaponsFingerCurlDiagnostics.Value;
            Y4NGZWeaponBallistics.LegacyEnemySpherecast = WeaponsLegacyEnemySpherecast.Value;
            WeaponBulletHoleDecals.Configure(
                WeaponsBulletHoleDecalsEnabled.Value,
                WeaponsMeleeMarksEnabled.Value,
                WeaponBulletHoleDecals.DefaultLifetimeSeconds,
                WeaponBulletHoleDecals.DefaultFadeSeconds,
                WeaponBulletHoleDecals.DefaultMaxLive,
                WeaponBulletHoleDecals.DefaultScale);

            // A warning: this flag silently decides whether damage follows the bullet or a 35 m
            // capsule, and a shot that "should have hit" is the hardest thing to diagnose from a play
            // session.
            if (WeaponsLegacyEnemySpherecast.Value)
            {
                Log.LogWarning(
                    "[Y4NGZWeaponVfx] Legacy Enemy Spherecast is ON: enemy damage ignores the pellet " +
                    "direction and sweeps a 5 m sphere from 10 m behind the shooter (#116). The " +
                    "crosshair does not describe what takes damage while this is on.");
            }

            ApplyWeaponVisualConfig();
            ApplyWeaponFpPropConfig();

            _harmony = new Harmony(Guid);
            HarmonyInstance = _harmony;
            ArmoryRoundLifecycle.Install(_harmony);
            _harmony.PatchAll(typeof(Plugin).Assembly);
            LguFirearmBridge.InstallTerminalTextPatches(_harmony);

            // Best-effort now; the StartOfRound.Awake patch is the reliable registration fallback.
            WeaponRegistry.TryRegisterAll();

            // External weapon plugins (#595) register from their own Awake, which their
            // BepInDependency on this plugin runs after this one; ExternalWeapons.RegisterWeapon then
            // builds each through NativeWeaponRegistry.RegisterLate, after the pass below.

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

            WallMountAssets.Load();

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
            HotbarAmmoHostBridge.Shutdown();
            Y4NGZUpgrades.HUD.AmmoReadoutBridge.Shutdown();
            OptionalHudSurfaces.Shutdown();
            _harmony?.UnpatchSelf();
        }

        private static void OnApplicationQuitting()
        {
            _applicationQuitting = true;
        }

        /// <summary>
        /// Creates <see cref="DevConfig"/> beside the player's config file. An existing file is
        /// read, and saved as keys are bound; a missing one is never created, and its keys keep
        /// their defaults in memory. An existing file that cannot be read is left alone: its keys
        /// keep their defaults in memory for the session.
        /// </summary>
        private ConfigFile CreateDevConfig()
        {
            string directory = Path.GetDirectoryName(Config.ConfigFilePath);
            string path = Path.Combine(string.IsNullOrEmpty(directory) ? Paths.ConfigPath : directory, DevConfigFileName);
            BepInPlugin metadata = MetadataHelper.GetMetadata(this);
            if (File.Exists(path))
            {
                try
                {
                    return new ConfigFile(path, true, metadata);
                }
                catch (Exception e)
                {
                    Log.LogWarning(
                        $"[Y4NGZArmoryConfig] Could not read {DevConfigFileName}; developer settings use " +
                        $"their defaults this session: {e.Message}");
                    // Not a second ConfigFile on `path`: its constructor reloads an existing file and
                    // would throw again, outside this catch, and Better Armory would load nothing. This
                    // path is unique to the launch so it does not exist; with saveOnInit false and
                    // SaveOnConfigSet false it is never read or written, and ReloadWeaponFpPropConfig
                    // finds no file behind it, so the defaults hold all session.
                    string memoryOnly = path + "." + System.Guid.NewGuid().ToString("N") + ".unused";
                    return new ConfigFile(memoryOnly, false, metadata) { SaveOnConfigSet = false };
                }
            }

            return new ConfigFile(path, false, metadata) { SaveOnConfigSet = false };
        }

        /// <summary>
        /// Binds every setting, then runs the config migrations (#820). Nothing reaches the player's
        /// file until the moves into the renamed sections, the prune and the one-time updates are
        /// done: a bind no longer writes a new section at its defaults ahead of the values
        /// <see cref="ArmoryConfigMigration.Apply"/> moves into it, so a launch that dies part-way
        /// cannot leave defaults that the next launch would keep over the player's values. One save
        /// follows, only when the file is new or changed, and the update stamps only after it.
        /// </summary>
        private void BindConfig()
        {
            DevConfig = CreateDevConfig();

            bool autoSave = Config.SaveOnConfigSet;
            Config.SaveOnConfigSet = false;
            try
            {
                BindEntries();

                // Carry pre-split and pre-rename values across, and move the renamed sections (#820).
                int moved = ArmoryConfigMigration.Apply(Config);

                // Then drop the keys and sections that were retired rather than renamed (#286, #820).
                // After Apply, never before: a retired key or old section is read for the last time by
                // that pass, if it is read at all.
                int pruned = ArmoryConfigMigration.PruneRetiredKeys(Config, DevConfig);

                // One-time default updates (#820), in memory; a stamp is due for each that ran.
                ArmoryConfigState state = ArmoryConfigMigration.State;
                var dueStamps = new List<string>();
                int updated = ArmoryConfigMigration.RetuneDefaults(Config, state, dueStamps);

                // The one write of the binds, the moves, the prune and the updates, then the due
                // stamps in BetterArmory.state.txt: a stamp never reaches the disk ahead of its value.
                ArmoryConfigMigration.SaveThenStamp(Config, state, moved + pruned + updated > 0, dueStamps);
            }
            finally
            {
                Config.SaveOnConfigSet = autoSave;
            }
        }

        /// <summary>Every bind into <c>Config</c> and <see cref="DevConfig"/>; <see cref="BindConfig"/>
        /// runs it with the player's file not saving.</summary>
        private void BindEntries()
        {
            WeaponSwitchDebugLogging = DevConfig.Bind("Weapons", "Switch Debug Logging", false,
                "Log item and animator state before and after weapon inventory switches for troubleshooting.");
            FlameDamageDebugLogging = DevConfig.Bind("Flamethrower Stream", "Damage Debug Logging", false,
                "Write one log line for every point of creature damage the flamethrower or its ground fire lands " +
                "(channel, creature, force, remaining HP, time). Host only. Leave off in normal play.");

            ScorchMarksEnabled = Config.Bind("Scorch Marks", "Enabled", true,
                "Leave scorch marks on floors and walls where the flamethrower stream dwells.");

            GroundFireEnabled = Config.BindHostSetting("Ground Fire", "Enabled", true,
                "Leave a burning patch on the floor where the flamethrower stream dwells. In a lobby the host's value applies.");

            WeaponsHsVisualPos = DevConfig.Bind("Weapons", "Heavy Shotgun Visual Pos", "0,0,0",
                "Heavy Shotgun native visual-root position nudge 'x,y,z' on top of its accepted grip mount. Re-read on each spawn.");
            WeaponsHsVisualRot = DevConfig.Bind("Weapons", "Heavy Shotgun Visual Rot", "0,0,0",
                "Heavy Shotgun native visual-root euler nudge 'x,y,z' on top of its accepted grip mount. Re-read on each spawn.");
            WeaponsHsVisualScale = DevConfig.Bind("Weapons", "Heavy Shotgun Visual Scale", 1f,
                "Developer only. Heavy Shotgun size multiplier on its accepted 1.3195 base scale (1.168 m): scales the dropped/world size and the third-person carried size together; 0.887 gives 1.036 m. First person is unaffected. Re-read on each spawn and each equip.");
            WeaponsRevolverVisualPos = DevConfig.Bind("Weapons", "Revolver Visual Pos", "0,0,0",
                "Revolver native visual-root position nudge 'x,y,z' on top of its accepted grip mount. Re-read on each spawn.");
            WeaponsRevolverVisualRot = DevConfig.Bind("Weapons", "Revolver Visual Rot", "0,0,0",
                "Revolver native visual-root euler nudge 'x,y,z' on top of its accepted grip mount. Re-read on each spawn.");
            WeaponsRevolverVisualScale = DevConfig.Bind("Weapons", "Revolver Visual Scale", 1f,
                "Developer only. Revolver size multiplier on its accepted 1.4427 base scale: scales the dropped/world size and the third-person carried size together. First person is unaffected. Re-read on each spawn and each equip.");
            // Zero in shipped builds. Y4NGZWeaponBase.TryDevGrantReserve runs it on every equip, so a
            // non-zero value gives a player who picks up a scrap-spawned weapon with an empty reserve
            // a free magazine.
            WeaponsDevGrantShells = DevConfig.Bind("Weapons", "Dev Grant Shells When Empty", 0,
                "Dev-only: when a gun is equipped and finds its ammo reserve empty, top it up to this amount so reload-from-reserve is testable without looting. 0 = off, which is the shipped value.");
            WeaponsCameraResidueJanitor = DevConfig.Bind("Weapons", "Camera Residue Janitor", true,
                "Heal safe local gameplay-camera yaw/roll residue after recoil and live-body animation sessions. Disable only for camera-writer diagnostics.");
            WeaponsRecoilStrength = Config.Bind("Weapons", "Recoil Strength", 1f,
                new ConfigDescription(
                    "Global multiplier on every Better Armory weapon's camera kick (feel only; spread and bloom do not change). 0 turns the kick off. Read on every shot.",
                    new AcceptableValueRange<float>(0f, 3f)));
            WeaponsHeavyShotgunFpAnimation = DevConfig.Bind("Weapons", "Heavy Shotgun FP Animation", true,
                "Enable the Heavy Shotgun first-person arms and animated prop interaction.");
            WeaponsFpLeftHandGunAnchor = DevConfig.Bind("Weapons", "FP Left Hand Gun Anchor", true,
                "Re-anchor the first-person Heavy Shotgun left-hand IK target to the actual gun prop pose each frame.");
            WeaponsFpPropPosDelta = DevConfig.Bind("Weapons", "FP Prop Pos Delta", "0,0,0",
                "First-person Heavy Shotgun prop local position delta 'x,y,z' in meters. Re-read on each interaction start.");
            WeaponsFpPropRotDelta = DevConfig.Bind("Weapons", "FP Prop Rot Delta", "0,0,0",
                "First-person Heavy Shotgun prop local euler rotation delta 'x,y,z' in degrees. Re-read on each interaction start.");
            WeaponsFpPropScaleMult = DevConfig.Bind("Weapons", "FP Prop Scale Mult", 1f,
                "First-person Heavy Shotgun prop local scale multiplier. Re-read on each interaction start.");
            WeaponsFingerCurlDiagnostics = DevConfig.Bind("Weapons", "Finger Curl Diagnostics", false,
                "Diagnostic-only: log the live first-person finger, fingertip, and thumb curl deltas every two seconds while a weapon is held. Off by default; enable only when tuning the hand pose.");
            WeaponsNetRopeWidthScale = DevConfig.Bind("Weapons", "Net Rope Width Scale", NetGunRules.DefaultRopeWidthScale,
                "Rope thickness multiplier for the Net Gun's flying and wrapped nets; each net keeps its size. Read on each new net.");
            WeaponsHitResolutionDiagnostics = DevConfig.Bind("Weapon Debug", "Hit Resolution", false,
                "Diagnostic-only: log every pellet's enemy hit resolution (cast origin, each enemy-layer candidate and why it was kept or rejected, the chosen one) as [Y4NGZHitRes] lines, for diagnosing missed enemy hits. Very verbose; leave off in play.");
            WeaponsBulletHoleDecalsEnabled = Config.Bind("Weapons", "Bullet Hole Decals", true,
                "Place fading RVFX mesh-quad bullet holes on world surfaces hit by native Y4NGZ weapons (#85). Players, creatures, and held items are excluded by the shared impact-surface guard.");
            WeaponsMeleeMarksEnabled = Config.Bind("Weapons", "Melee Marks Enabled", MeleeMarkRules.DefaultMarksEnabled,
                "Draw the fading marks that melee weapons and the vanilla shovel leave on walls and floors (#722). Marks use the bullet holes' built-in lifetime, fade, cap and size and only stick to static world surfaces; off hides them on this machine only.");
            WeaponsVanillaShovelMarks = Config.Bind("Weapons", "Vanilla Shovel Marks", MeleeMarkRules.DefaultShovelMarksEnabled,
                "Let the vanilla shovel leave a burst and a surface mark where it hits walls and floors (#722). Marks use the bullet holes' built-in lifetime, fade, cap and size and only stick to static world surfaces; off, this machine's shovel adds nothing and ignores other players' shovel marks.");

            // One Visual Pos/Rot/Scale triple per native weapon, named after the weapon, in the
            // developer config (#820). The M1911's entries ("M1911 Visual ...", calibrated rot
            // 272.6,279.1,2.7) were removed 2026-07-29 with the weapon's scrap; ArmoryConfigMigration
            // prunes every "* Visual Pos/Rot/Scale" orphan left in the player's file.
            NativeWeaponVisualEntries.Clear();
            foreach (WeaponConfig native in WeaponCatalog.OwnNative())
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

                BindNativeWeaponVisualEntries(DevConfig, native);
            }

            WeaponsNativeSuppressVanillaBodyTriggers = DevConfig.Bind("Weapons", "Native Suppress Vanilla Body Triggers", true,
                "Stop native Y4NGZ weapons firing vanilla's ShootShotgun/ReloadShotgun/SwitchGunSafety animator parameters into a player body the animation API currently owns. Required by the runtime wiring contract: never fire fallback vanilla triggers into an externally owned custom controller. When no Y4NGZ interaction is active the vanilla triggers still play, because no authored body animation exists to replace them yet (#96).");
            WeaponsLegacyEnemySpherecast = DevConfig.Bind("Weapons", "Legacy Enemy Spherecast", false,
                "Escape hatch (#116): restore the pre-2026-08-02 enemy damage cast — a 5 metre sphere swept from 10 m BEHIND the shooter along the un-spread aim vector, out to 25 m. That shape damaged every enemy in a roughly 10 m wide, 35 m long capsule regardless of where the bullet actually went, which made the crosshair and the whole accuracy model decorative for damage. Native weapons now resolve enemies per pellet, on the pellet's own direction, within 'EnemyCastRadiusMeters' and no further than the pellet actually travelled. Turn this on only to A/B the old feel; it cannot be right, only familiar.");
            WeaponsCreatureBlood = Config.Bind("Weapons", "Creature Blood", true,
                "Make flesh and insectoid creatures bleed where a bullet lands (#120), using the optional Y4NGZBloodFX plugin's blood system — the same bursts, splatter and decal budget that player blood uses, so the '08 - Blood FX' section of com.y4ngz.bloodfx.cfg governs how much of it there is. Robots spark instead and never bleed; ghosts and unclassified creatures draw nothing. Y4NGZBloodFX is NOT a dependency: without it installed, creature hits simply draw no blood. Turning Blood FX off there turns this off with it; this switch exists to judge creature blood separately from player blood.");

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
            LguApplyFirearmUpgrades = Config.BindHostSetting("Late Game Upgrades", "Apply Firearm Upgrades", true,
                "Apply your Late Game Upgrades Hollow Point, Long Barrel, Sleight of Hand and Silver Bullets ranks to Better Armory firearms (the Flamethrower is not a firearm), and your Bullet Resistance to Better Armory and blacksite soldier gunshots that hit you. In a lobby the host's value applies to everyone. Does nothing without Late Game Upgrades.");
            LguHollowPoint = Config.BindHostSetting("Late Game Upgrades", "Hollow Point", true,
                "Hollow Point raises firearm enemy damage in proportion to its bonus on the vanilla shotgun's close-range hit (+1 on 5 is +20%). Pellet damage is rounded fairly so the average matches. The host's value can refuse the extra damage for everyone.");
            LguLongBarrel = Config.BindHostSetting("Late Game Upgrades", "Long Barrel", true,
                "Long Barrel lengthens firearm range and stretches the damage falloff by the same percentage. Friendly-fire range is unchanged, as on the vanilla shotgun. The host's value can refuse the longer damage range for everyone; the shot then still travels further but only damages creatures within the normal range.");
            LguSleightOfHand = Config.BindHostSetting("Late Game Upgrades", "Sleight of Hand", true,
                "Sleight of Hand shortens firearm reloads by Late Game Upgrades' own reload-time scale (12.5% per 25% advertised). Reload sounds for everyone follow the shorter reload.");
            LguSilverBullets = Config.BindHostSetting("Late Game Upgrades", "Silver Bullets", true,
                "Silver Bullets lets your firearm kill a Ghost Girl it hits. The host carries out the kill, so the host's value can refuse it for everyone.");
            LguRenameTerminalText = Config.Bind("Late Game Upgrades", "Rename Terminal Text", true,
                "Reword these four upgrades in the Late Game Upgrades terminal so they say firearm instead of shotgun. Applies when the terminal store is built, so change it before loading a save.");

            // The generated per-weapon and per-ammo-family sections (#269). Bound last so the
            // migrations in BindConfig see a complete entry set in one pass.
            ArmoryContentConfig.Bind(Config);
        }

        /// <summary>
        /// Runs <see cref="ResolveKeybindConflicts"/> one frame after plugin Awake, on the
        /// persistent runner. Y4NGZUpgrades chainloads AFTER this plugin (#309) and publishes its
        /// claimed keys in its own Awake, and <see cref="UpgradesBridge"/> latches the first
        /// answer it gets, so resolving inside this Awake would reserve none of them for the whole
        /// session. Every plugin's Awake runs inside Chainloader.Start(), which returns before any
        /// coroutine resumes; Switch Throwable is first read in a round, long after.
        /// </summary>
        private static void ResolveKeybindConflictsAfterChainload()
        {
            if (ArmoryPersistentRunner.Run(ResolveKeybindConflictsNextFrame()) == null)
            {
                // No host means no frame will ever arrive; resolving now, without Y4NGZUpgrades'
                // keys, still beats never resolving at all.
                Log?.LogWarning(
                    "[BetterArmory] No persistent runner host; resolving throwable keybinds immediately, " +
                    "without Y4NGZUpgrades' claimed keys.");
                ResolveKeybindConflicts();
            }
        }

        private static IEnumerator ResolveKeybindConflictsNextFrame()
        {
            yield return null;
            ResolveKeybindConflicts();
        }

        /// <summary>
        /// Switch Throwable's key-conflict pass. One shared set, in order: this plugin's reload
        /// action, whose authored default R is the collision that made this machinery necessary;
        /// every key Y4NGZUpgrades has claimed, read across <c>KeybindReservationApi</c>; then the
        /// Switch Throwable action, moved when its key is taken. The Throw action takes no part: it
        /// keeps the binding the player gave it.
        /// </summary>
        private static void ResolveKeybindConflicts()
        {
            var used = new HashSet<Key>();
            ReserveActionKeys(used, Keybinds?.ReloadWeapon);
            if (Keybinds == null)
                ReserveKey(used, Key.R);
            ReserveUpgradesKeys(used);

            ResolveActionKey(used, Keybinds?.SwitchThrowable, Key.N, Key.H, "Switch Throwable");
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

        /// <summary>
        /// Moves a conflicting InputUtils action off a taken key. Only the action's
        /// keyboard binding takes part; a mouse or gamepad binding is ignored, as everywhere else in
        /// this pass. A conflicting key is moved with a runtime binding override rather than a
        /// config write, because the action's bind lives in InputUtils' own file; a rebind in the
        /// game's keybind menu replaces the override. The key the action ends up on is reserved.
        /// </summary>
        private static void ResolveActionKey(
            HashSet<Key> used,
            InputAction action,
            Key preferredFallback,
            Key secondaryFallback,
            string label)
        {
            if (action == null)
                return;

            int bindingIndex = -1;
            Key? key = null;
            for (int i = 0; i < action.bindings.Count; i++)
            {
                InputBinding binding = action.bindings[i];
                if (binding.isComposite || binding.isPartOfComposite)
                    continue;

                key = ParseKeyboardBindingPath(binding.effectivePath);
                if (key.HasValue)
                {
                    bindingIndex = i;
                    break;
                }
            }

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
                // An empty override path resolves to no control, which switches the binding off.
                action.ApplyBindingOverride(bindingIndex, string.Empty);
                Log?.LogWarning($"{label} keybind conflicts with another ability key; {label} keybind disabled until it is rebound in the keybind menu.");
                return;
            }

            // Fallbacks are letter keys, whose keyboard control name is the lower-cased Key name.
            string control = fallback.ToString().ToLowerInvariant();
            action.ApplyBindingOverride(bindingIndex, "<Keyboard>/" + control);
            used.Add(fallback);
            Log?.LogWarning($"{label} keybind conflicted with another ability; reassigned to [{control}].");
        }

        internal static void ReloadWeaponFpPropConfig()
        {
            if (Instance == null)
                return;
            if (DevConfig != null && File.Exists(DevConfig.ConfigFilePath))
            {
                try { DevConfig.Reload(); }
                catch (Exception e) { Log?.LogWarning($"[Y4NGZWeapons.FP] {DevConfigFileName} reload failed: {e.Message}"); }
            }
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
    }
}
