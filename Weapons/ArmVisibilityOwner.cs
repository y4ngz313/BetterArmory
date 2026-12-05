using System;
using System.Reflection;
using GameNetcodeStuff;
using HarmonyLib;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Better Armory's one owner of vanilla-arm visibility while one of its weapons or throwables is
    /// held. It reads the view (Y4NGZDebugTools' third person or first person), whether
    /// seechela's First-Person View shows the local body, and what the local player holds, and asks
    /// <see cref="ArmVisibilityRules.Decide"/> for the frame's decision. Every Better Armory
    /// presentation choice that depends on the view reads that decision.
    ///
    /// It writes no renderer. Without First-Person View, vanilla (first person) and DebugTools
    /// (third person) already produce the decision's arm state. First-Person View re-decides vanilla
    /// FP arms every LateUpdate from its own inputs (an actively held item, movement), which hides the
    /// arms a Better Armory throw animates and shows them over DebugTools' orbit view; the owner
    /// steers those two inputs with Harmony prefixes and First-Person View stays the only writer of its
    /// renderers.
    ///
    /// Local-player presentation only: nothing here is networked, and a remote player always gets the
    /// Held = None decision.
    /// </summary>
    internal static class ArmVisibilityOwner
    {
        private const string LogPrefix = "[Y4NGZWeapons.Arms] ";
        private const string BridgeLogPrefix = "[BetterArmory.Arms] ";

        // Y4NGZDebugTools' third-person orbit is deliberately confined to
        // LateUpdate-through-rendering: its Update prefix (Priority.First) puts the camera back
        // on vanilla's first-person pose so the head rig, arms rig, interact ray and look-sync
        // RPCs all keep reading first person. Camera geometry sampled during Update therefore
        // reads first person every single frame while the orbit is on, which is why a geometry
        // probe could never see it. Read the toggle itself when the debug plugin is loaded.
        private const string DebugToolsAssemblyName = "Y4NGZDebugTools";
        private const string DebugToolsGuiTypeName = "Y4NGZDebugTools.DebugGUI";
        private const string DebugToolsThirdPersonFieldName = "ThirdPersonCam";
        private const string DebugToolsThirdPersonMember = DebugToolsGuiTypeName + "." + DebugToolsThirdPersonFieldName;

        private const string FirstPersonViewAssemblyName = "FirstPersonView";
        private const string FirstPersonViewAssemblySuffix = ", " + FirstPersonViewAssemblyName;
        private const string FirstPersonViewControllerTypeName = "FirstPersonView.LocalBodyViewController";
        private const string FirstPersonViewBodyShownFieldName = "LocalBodyShown";
        private const string FirstPersonViewBodyShownMember =
            FirstPersonViewControllerTypeName + "." + FirstPersonViewBodyShownFieldName;
        private const string FirstPersonViewBodyTypeName = "FirstPersonView.FirstPersonBody";
        private const string ApplyBodyRenderingName = "ApplyBodyRendering";
        private const string ApplyBodyRenderingArmsParameter = "useVanillaArms";
        private const string HideHeadName = "HideHead";
        private const string HideHeadArmsParameter = "hideArms";

        private static readonly ArmVisibilityInputs NoneInputs =
            new ArmVisibilityInputs(ArmViewMode.FirstPerson, false, ArmHeldState.None);

        private static readonly ArmVisibilityDecision NoneDecision = ArmVisibilityRules.Decide(NoneInputs);

        private static bool _debugToolsProbed;
        private static AccessTools.FieldRef<bool> _debugThirdPersonCam;

        private static bool _firstPersonViewProbed;
        private static AccessTools.FieldRef<bool> _firstPersonViewBodyShown;

        private static bool _steerProbed;
        private static bool _steerActive;

        // The local throw between its begin and its cleanup. The player is kept with the flag so a
        // throw left behind by a dead, destroyed or replaced local player is dropped, not inherited.
        private static bool _throwActive;
        private static PlayerControllerB _throwPlayer;

        private static bool _decisionLogged;
        private static ArmVisibilityDecision _loggedDecision;

        /// <summary>
        /// Y4NGZDebugTools' <c>DebugGUI.ThirdPersonCam</c>, strictly: false when the debug plugin is
        /// absent (it is a local development plugin) and after a failed read. Probed once; the read
        /// is a field reference, so it allocates nothing.
        /// </summary>
        internal static bool IsDebugThirdPersonActive()
        {
            if (!_debugToolsProbed)
                ProbeDebugTools();

            AccessTools.FieldRef<bool> read = _debugThirdPersonCam;
            if (read == null)
                return false;

            try
            {
                return read();
            }
            catch (Exception exception)
            {
                _debugThirdPersonCam = null;
                WarnBridge(
                    DebugToolsThirdPersonMember,
                    $"Y4NGZDebugTools {DebugToolsThirdPersonMember} read failed; local third-person " +
                    $"presentation stays disabled. error='{exception.Message}'; check the Y4NGZDebugTools version.");
                return false;
            }
        }

        /// <summary>
        /// First-Person View's <c>LocalBodyViewController.LocalBodyShown</c>: true while it shows the
        /// local body. False when First-Person View is absent or its signal cannot be read.
        /// </summary>
        internal static bool IsFirstPersonViewBodyShown()
        {
            if (!_firstPersonViewProbed)
                ProbeFirstPersonView();

            AccessTools.FieldRef<bool> read = _firstPersonViewBodyShown;
            if (read == null)
                return false;

            try
            {
                return read();
            }
            catch (Exception exception)
            {
                _firstPersonViewBodyShown = null;
                WarnBridge(
                    FirstPersonViewBodyShownMember,
                    $"First-Person View {FirstPersonViewBodyShownMember} read failed; it is treated as off. " +
                    $"error='{exception.Message}'; check the First-Person View version.");
                return false;
            }
        }

        /// <summary>
        /// A local Better Armory throw began (<paramref name="active"/> true) or was cleaned up (false).
        /// Held reads Throw for that player until the cleanup, whatever is in hand. Idempotent; a
        /// cleanup for another player than the one recorded leaves the record alone.
        /// </summary>
        internal static void NotifyLocalThrow(PlayerControllerB player, bool active)
        {
            if (active)
            {
                if (!IsLocalPlayer(player) || player.isPlayerDead)
                    return;

                _throwActive = true;
                _throwPlayer = player;
                return;
            }

            if (!_throwActive)
                return;

            // ReferenceEquals, so the cleanup of a player destroyed mid-throw still matches.
            if (player == null || ReferenceEquals(player, _throwPlayer) || _throwPlayer == null)
                ClearThrow();
        }

        /// <summary>The decision for <paramref name="player"/> holding what is in hand now.</summary>
        internal static ArmVisibilityDecision DecideFor(PlayerControllerB player)
        {
            return DecideFor(player, player != null ? player.currentlyHeldObjectServer : null);
        }

        /// <summary>
        /// The decision for <paramref name="player"/> holding <paramref name="heldItem"/>. For the
        /// equip path: vanilla assigns <c>currentlyHeldObjectServer</c> only after
        /// <c>GrabbableObject.EquipItem</c> returns (<c>PlayerControllerB.SwitchToItemSlot</c>), so an
        /// EquipItem postfix passes the item being equipped. Local player only; a remote or missing
        /// player gets the Held = None decision. The first call for the local player installs the
        /// First-Person View steer when First-Person View is loaded.
        /// </summary>
        internal static ArmVisibilityDecision DecideFor(PlayerControllerB player, GrabbableObject heldItem)
        {
            if (!IsLocalPlayer(player))
                return NoneDecision;

            if (!_steerProbed)
                InstallFirstPersonViewSteer();

            var inputs = new ArmVisibilityInputs(
                IsDebugThirdPersonActive() ? ArmViewMode.DebugThirdPerson : ArmViewMode.FirstPerson,
                IsFirstPersonViewBodyShown(),
                HeldStateFor(player, heldItem));
            ArmVisibilityDecision decision = ArmVisibilityRules.Decide(inputs);
            if (!_decisionLogged || decision != _loggedDecision)
            {
                _decisionLogged = true;
                _loggedDecision = decision;
                Plugin.Log?.LogInfo(LogPrefix + ArmVisibilityRules.Describe(inputs, decision));
            }

            return decision;
        }

        /// <summary>
        /// Held state, in precedence order: a dead player and a foreign body owner
        /// (<see cref="ForeignBodyOwnership"/>: an enemy animation, an explicit claim, a ladder,
        /// a vehicle, a special interact) hold nothing, so the owner never overrides another owner;
        /// then a local throw; then a weapon the first-person presenter animates.
        /// </summary>
        private static ArmHeldState HeldStateFor(PlayerControllerB player, GrabbableObject heldItem)
        {
            if (_throwActive && (_throwPlayer == null || _throwPlayer != player || player.isPlayerDead))
                ClearThrow();

            if (player.isPlayerDead ||
                ForeignBodyOwnership.TryGetOwner(player, out _) ||
                WeaponFirstPersonAnimation.IsForeignYieldPendingFor(player, heldItem))
                return ArmHeldState.None;

            if (_throwActive)
                return ArmHeldState.Throw;

            return WeaponFirstPersonAnimation.PresentsHeldWeapon(player, heldItem)
                ? ArmHeldState.Weapon
                : ArmHeldState.None;
        }

        private static void ClearThrow()
        {
            _throwActive = false;
            _throwPlayer = null;
        }

        /// <summary>Same local test as <see cref="WeaponFirstPersonAnimation"/>'s, so the owner
        /// answers for exactly the player whose tick asks.</summary>
        private static bool IsLocalPlayer(PlayerControllerB player)
        {
            if (player == null)
                return false;

            PlayerControllerB local = LocalPlayerLookup.Resolve();
            return player == local || (local == null && player.IsOwner && player.isPlayerControlled);
        }

        private static void ProbeDebugTools()
        {
            _debugToolsProbed = true;
            bool pluginLoaded = false;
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

                    pluginLoaded = true;
                    Type guiType = assembly.GetType(DebugToolsGuiTypeName, false);
                    FieldInfo field = guiType?.GetField(
                        DebugToolsThirdPersonFieldName,
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    if (field != null)
                        _debugThirdPersonCam = AccessTools.StaticFieldRefAccess<bool>(field);
                    break;
                }
            }
            catch (Exception exception)
            {
                _debugThirdPersonCam = null;
                WarnBridge(
                    DebugToolsThirdPersonMember,
                    $"Y4NGZDebugTools {DebugToolsThirdPersonMember} could not be bound; local third-person " +
                    $"presentation stays disabled. error='{exception.Message}'; check the Y4NGZDebugTools version.");
            }

            if (_debugThirdPersonCam != null)
            {
                // LogMessage, not LogInfo: the profile's [Logging.Disk] LogLevels stop at Message, so
                // Info-level handoff telemetry never reaches LogOutput.log.
                Plugin.Log?.LogMessage(
                    LogPrefix + "debug-tools third-person toggle resolved; it is authoritative for local third person.");
            }
            else if (!pluginLoaded)
            {
                Plugin.Log?.LogInfo(
                    LogPrefix + "debug-tools third-person toggle not present; local third-person presentation stays disabled.");
            }
            else
            {
                WarnBridge(
                    DebugToolsThirdPersonMember,
                    $"Y4NGZDebugTools is loaded but {DebugToolsThirdPersonMember} was not found; local " +
                    "third-person presentation stays disabled; check the Y4NGZDebugTools version.");
            }
        }

        private static void ProbeFirstPersonView()
        {
            _firstPersonViewProbed = true;
            try
            {
                Type controllerType = ResolveFirstPersonViewType(FirstPersonViewControllerTypeName);
                if (controllerType == null)
                {
                    ReportFirstPersonViewTypeMissing(
                        FirstPersonViewControllerTypeName,
                        "the arm decision treats its body as hidden");
                    return;
                }

                FieldInfo field = controllerType.GetField(
                    FirstPersonViewBodyShownFieldName,
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (field != null && field.FieldType == typeof(bool))
                {
                    _firstPersonViewBodyShown = AccessTools.StaticFieldRefAccess<bool>(field);
                    return;
                }

                WarnBridge(
                    FirstPersonViewBodyShownMember,
                    $"First-Person View is loaded but {FirstPersonViewBodyShownMember} is missing or not a bool; " +
                    "the arm decision treats its body as hidden and never steers it; check the First-Person View version.");
            }
            catch (Exception exception)
            {
                _firstPersonViewBodyShown = null;
                WarnBridge(
                    FirstPersonViewBodyShownMember,
                    $"First-Person View {FirstPersonViewBodyShownMember} could not be bound; the arm decision " +
                    $"treats its body as hidden. error='{exception.Message}'; check the First-Person View version.");
            }
        }

        /// <summary>
        /// Prefixes First-Person View's two arm inputs once, on the local player's first decision (every
        /// plugin has loaded by then, so it does not matter that First-Person View may load after this
        /// one). Absent First-Person View, nothing happens; a changed signature or a failed patch warns
        /// once and leaves the steer off.
        /// </summary>
        private static void InstallFirstPersonViewSteer()
        {
            _steerProbed = true;
            try
            {
                Type bodyType = ResolveFirstPersonViewType(FirstPersonViewBodyTypeName);
                if (bodyType == null)
                {
                    ReportFirstPersonViewTypeMissing(FirstPersonViewBodyTypeName, "the arm steer is not installed");
                    return;
                }

                MethodInfo applyBodyRendering = FindSteerTarget(
                    bodyType, ApplyBodyRenderingName, 3, ApplyBodyRenderingArmsParameter);
                MethodInfo hideHead = FindSteerTarget(bodyType, HideHeadName, 2, HideHeadArmsParameter);
                if (applyBodyRendering == null || hideHead == null)
                {
                    string member = FirstPersonViewBodyTypeName + "." +
                        (applyBodyRendering == null ? ApplyBodyRenderingName : HideHeadName);
                    WarnSteerDisabled(
                        member,
                        member + " has no matching signature (expected ApplyBodyRendering(state, showBody, " +
                        "useVanillaArms) and HideHead(state, hideArms)); check the First-Person View version");
                    return;
                }

                HarmonyLib.Harmony harmony = Plugin.HarmonyInstance;
                if (harmony == null)
                {
                    WarnSteerDisabled("steer.harmony", "Better Armory's Harmony instance is not available");
                    return;
                }

                harmony.Patch(
                    applyBodyRendering,
                    prefix: new HarmonyMethod(typeof(ArmVisibilityOwner), nameof(ApplyBodyRenderingPrefix)));
                harmony.Patch(
                    hideHead,
                    prefix: new HarmonyMethod(typeof(ArmVisibilityOwner), nameof(HideHeadPrefix)));
                _steerActive = true;
                Plugin.Log?.LogInfo(
                    LogPrefix + "First-Person View arm steer installed (FirstPersonBody.ApplyBodyRendering, HideHead).");
            }
            catch (Exception exception)
            {
                // A first patch that took stays inert: both prefixes read _steerActive.
                _steerActive = false;
                WarnSteerDisabled("steer.patch", "patching failed: " + exception.Message);
            }
        }

        /// <summary>The static method <paramref name="name"/> with <paramref name="parameterCount"/>
        /// parameters whose last is <c>bool <paramref name="armsParameter"/></c>: the prefix binds it by
        /// that name.</summary>
        private static MethodInfo FindSteerTarget(Type type, string name, int parameterCount, string armsParameter)
        {
            MethodInfo[] methods = type.GetMethods(
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo method = methods[i];
                if (!string.Equals(method.Name, name, StringComparison.Ordinal))
                    continue;

                ParameterInfo[] parameters = method.GetParameters();
                if (parameters.Length != parameterCount)
                    continue;

                ParameterInfo arms = parameters[parameterCount - 1];
                if (arms.ParameterType == typeof(bool) &&
                    string.Equals(arms.Name, armsParameter, StringComparison.Ordinal))
                {
                    return method;
                }
            }

            return null;
        }

        /// <summary>First-Person View's <paramref name="fullName"/> type, by its assembly-qualified
        /// name and then by an assembly scan (a renamed assembly file); null when it is not loaded.</summary>
        private static Type ResolveFirstPersonViewType(string fullName)
        {
            Type type = Type.GetType(fullName + FirstPersonViewAssemblySuffix, throwOnError: false);
            if (type != null)
                return type;

            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                try
                {
                    type = assemblies[i].GetType(fullName, throwOnError: false);
                }
                catch
                {
                    // An assembly that cannot be inspected is not First-Person View.
                    type = null;
                }

                if (type != null)
                    return type;
            }

            return null;
        }

        private static void WarnSteerDisabled(string member, string why)
        {
            WarnOnce(
                member,
                LogPrefix + "First-Person View arm steer disabled: " + why + ". First-Person View keeps " +
                "deciding vanilla first-person arms on its own.");
        }

        /// <summary>One Warning per session for <paramref name="member"/>, the bridge member that
        /// changed or failed.</summary>
        private static void WarnBridge(string member, string message) => WarnOnce(member, BridgeLogPrefix + message);

        private static void WarnOnce(string member, string line)
        {
            if (LogGate.Once("BetterArmory.Arms." + member, LogScope.Session))
                Plugin.Log?.LogWarning(line);
        }

        /// <summary>First-Person View's <paramref name="typeName"/> did not resolve: an Info when the
        /// plugin is not loaded, a Warning naming the type when it is.</summary>
        private static void ReportFirstPersonViewTypeMissing(string typeName, string effect)
        {
            if (IsFirstPersonViewLoaded())
            {
                WarnBridge(
                    typeName,
                    $"First-Person View is loaded but {typeName} was not found; {effect}; " +
                    "check the First-Person View version.");
            }
            else if (LogGate.Once("BetterArmory.Arms.FirstPersonView.absent", LogScope.Session))
            {
                Plugin.Log?.LogInfo(
                    BridgeLogPrefix + "First-Person View is not present; the arm decision treats its body as " +
                    "hidden and installs no arm steer.");
            }
        }

        private static bool IsFirstPersonViewLoaded()
        {
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                if (string.Equals(assemblies[i].GetName().Name, FirstPersonViewAssemblyName, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        // First-Person View's LocalBodyViewController.Tick (LateUpdate) and TickEmote pass the local
        // player's state; its other path re-applies with the arms it last intended.
        private static void ApplyBodyRenderingPrefix(ref bool useVanillaArms)
        {
            if (TryGetSteeredVanillaArms(out bool showVanillaArms))
                useVanillaArms = showVanillaArms;
        }

        // hideArms swaps the body to its armless mesh for the gameplay camera, so the vanilla arms are
        // the only set; false keeps the body's own arms.
        private static void HideHeadPrefix(ref bool hideArms)
        {
            if (TryGetSteeredVanillaArms(out bool showVanillaArms))
                hideArms = showVanillaArms;
        }

        private static bool TryGetSteeredVanillaArms(out bool showVanillaArms)
        {
            showVanillaArms = false;
            if (!_steerActive)
                return false;

            try
            {
                ArmVisibilityDecision decision = DecideFor(LocalPlayerLookup.Resolve());
                if (!decision.SteerFirstPersonView || decision.VanillaFirstPersonArms == ArmOverride.Leave)
                    return false;

                showVanillaArms = decision.VanillaFirstPersonArms == ArmOverride.Show;
                return true;
            }
            catch (Exception exception)
            {
                _steerActive = false;
                WarnSteerDisabled("steer.decision", "the decision threw: " + exception.Message);
                return false;
            }
        }
    }
}
