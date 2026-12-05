using System;
using System.Collections;
using System.Reflection;
using Y4NGZUpgrades;
using Y4NGZUpgrades.Weapons;

namespace BetterArmory
{
    /// <summary>Where the ammo reserve's save key comes from this session (#820).</summary>
    internal enum ArmorySaveMode
    {
        /// <summary>Before <see cref="ArmorySaveBridge.Install"/>: no key; the reserve buffers.</summary>
        NotSettled = 0,

        /// <summary>Y4NGZUpgrades' <c>SaveIdentityApi</c> is the only key authority.</summary>
        Api = 1,

        /// <summary>Y4NGZUpgrades is not installed: <see cref="ArmorySaveIdentity"/> resolves keys.</summary>
        Standalone = 2,

        /// <summary>No key source: the reserve buffers and is never written.</summary>
        Unavailable = 3
    }

    /// <summary>
    /// Better Armory's save-lifecycle seam (#266, #820).
    ///
    /// The ammo reserve is a per-save sidecar under <c>BepInEx/config/Y4NGZAmmoReserve</c> — the
    /// folder name is deliberately unchanged across the split so existing saves keep their ammo.
    /// Which save that is gets decided once, in <see cref="Install"/>, as an
    /// <see cref="ArmorySaveMode"/>:
    ///
    /// <list type="bullet">
    /// <item><see cref="ArmorySaveMode.Api"/> — Y4NGZUpgrades is installed. Its public
    /// <c>SaveIdentityApi</c> (bound by name; this assembly never references Y4NGZUpgrades) gives the
    /// key, and its <c>StoresRepointed</c> / <c>SaveKeyDeleted</c> events re-point and prune the
    /// reserve. Better Armory mints nothing, writes no identity and asks the host for nothing.</item>
    /// <item><see cref="ArmorySaveMode.Standalone"/> — Y4NGZUpgrades is absent and ES3 binds.
    /// <see cref="ArmorySaveIdentity"/> keys the reserve exactly as Y4NGZUpgrades would, so adding or
    /// removing it later keeps every file.</item>
    /// <item><see cref="ArmorySaveMode.Unavailable"/> — Y4NGZUpgrades is loaded without a usable API,
    /// or ES3 does not bind. The reserve does not persist this session.</item>
    /// </list>
    /// </summary>
    internal static class ArmorySaveBridge
    {
        private const string TypeName = "Y4NGZUpgrades.SaveIdentityApi";
        private const string UpgradesAssemblyName = "Y4NGZUpgrades";

        private static ArmorySaveMode _mode = ArmorySaveMode.NotSettled;
        private static MethodInfo _getCurrentKey;
        private static bool _installed;
        private static bool _installScheduled;

        // One flag per API event, set by the first attempt to subscribe it, successful or not: an event
        // the API lacks is missing on every later attempt too, so it warns once (SubscribeEvents).
        private static bool _storesRepointedSubscribed;
        private static bool _saveKeyDeletedSubscribed;
        private static readonly object SubscribeGate = new object();

        /// <summary>Latched once by <see cref="Install"/>; <see cref="ArmorySaveMode.NotSettled"/> before.</summary>
        internal static ArmorySaveMode Mode => _mode;

        internal static bool IsStandalone => _mode == ArmorySaveMode.Standalone;

        /// <summary>Write-side key. Creates a save identity when the slot exists without one.</summary>
        internal static bool TryGetCurrentKey(out string key)
        {
            switch (_mode)
            {
                case ArmorySaveMode.Api:
                    key = Invoke(_getCurrentKey);
                    return !string.IsNullOrWhiteSpace(key);
                case ArmorySaveMode.Standalone:
                    return ArmorySaveIdentity.TryGetCurrent(out key);
                default:
                    key = null;
                    return false;
            }
        }

        /// <summary>
        /// Defers <see cref="Install"/> by one frame. This is the entry point plugin Awake calls.
        ///
        /// Y4NGZUpgrades declares the soft dependency in this pair, so BepInEx chainloads Better
        /// Armory FIRST and <c>Y4NGZUpgrades.dll</c> is not yet in the AppDomain during this
        /// plugin's Awake. Declaring the mirror dependency to reorder that is exactly what produced
        /// the cyclic-dependency fatal that stopped every plugin in the profile from loading (#309).
        /// One frame is enough to replace it: every plugin's Awake runs inside Chainloader.Start(),
        /// which returns before any coroutine resumes.
        ///
        /// The wait is hosted on <see cref="ArmoryPersistentRunner"/> rather than on the plugin
        /// itself, because BepInEx destroys its own manager object on the first scene load and takes
        /// the plugin's MonoBehaviour, and any coroutine running on it, down with it (#277).
        ///
        /// The API events cannot wait that frame: Y4NGZUpgrades' own Awake raises
        /// <c>SaveKeyDeleted</c> for every save its startup orphan pass removes, inside that same
        /// chainload. So this also subscribes the reserve's handlers as soon as the Y4NGZUpgrades
        /// assembly loads (<see cref="WatchForUpgradesAssembly"/>), ahead of the mode settling.
        /// </summary>
        internal static void InstallAfterChainload()
        {
            if (_installed || _installScheduled)
                return;
            _installScheduled = true;

            WatchForUpgradesAssembly();

            if (ArmoryPersistentRunner.Run(InstallNextFrame()) == null)
            {
                // No host means no frame will ever arrive. Binding the API against a possibly
                // incomplete AppDomain is still better than never binding it, but "not loaded yet"
                // cannot be told from "not installed" here, so Standalone is ruled out.
                Install(chainloadSettled: false);
            }
        }

        private static IEnumerator InstallNextFrame()
        {
            yield return null;
            Install();
        }

        /// <summary>
        /// Latches the <see cref="ArmorySaveMode"/>, logs it once, and wires the mode's lifecycle:
        /// the API events in Api mode (any the early subscription has not wired yet), the startup
        /// orphan pass in Standalone. Stops watching assembly loads in every mode. Idempotent. Call
        /// through <see cref="InstallAfterChainload"/> rather than directly: only after the
        /// chainloader has finished may "SaveIdentityApi is not in the AppDomain" be read as
        /// "Y4NGZUpgrades is absent".
        /// </summary>
        internal static void Install()
        {
            Install(chainloadSettled: true);
        }

        private static void Install(bool chainloadSettled)
        {
            if (_installed)
                return;
            _installed = true;

            StopWatchingAssemblyLoads();

            _mode = SettleMode(chainloadSettled, out Type apiType, out string reason);
            switch (_mode)
            {
                case ArmorySaveMode.Api:
                    Plugin.Log?.LogInfo(
                        "[BetterArmory] Y4NGZUpgrades found; the ammo reserve is saved under its save identity.");
                    SubscribeEvents(apiType);
                    break;
                case ArmorySaveMode.Standalone:
                    Plugin.Log?.LogInfo(
                        "[BetterArmory] Y4NGZUpgrades is not installed; Better Armory keeps its own save " +
                        "identity, so reserve ammo is saved per save file.");
                    ArmorySaveLifecycle.ReconcileOrphans();
                    break;
                default:
                    Plugin.Log?.LogWarning(
                        $"[BetterArmory] No save identity is available ({reason}); reserve ammo will not " +
                        "be saved this session.");
                    break;
            }
        }

        private static ArmorySaveMode SettleMode(bool chainloadSettled, out Type apiType, out string reason)
        {
            reason = null;
            apiType = ResolveType();
            if (apiType != null)
            {
                _getCurrentKey = apiType.GetMethod(
                    "GetCurrentSaveKey", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
                MethodInfo getCurrentExistingOrSlotKey = apiType.GetMethod(
                    "GetCurrentExistingOrSlotSaveKey", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
                if (_getCurrentKey != null && getCurrentExistingOrSlotKey != null)
                    return ArmorySaveMode.Api;

                _getCurrentKey = null;
                reason = "Y4NGZUpgrades' SaveIdentityApi lacks GetCurrentSaveKey or GetCurrentExistingOrSlotSaveKey";
                return ArmorySaveMode.Unavailable;
            }

            if (IsUpgradesAssemblyLoaded())
            {
                reason = "Y4NGZUpgrades is loaded but exposes no SaveIdentityApi";
                return ArmorySaveMode.Unavailable;
            }

            if (!chainloadSettled)
            {
                reason = "the save bridge could not wait for the plugin load to finish";
                return ArmorySaveMode.Unavailable;
            }

            if (!ArmorySaveIdentity.IsEs3Available())
            {
                reason = "the game's save-file API (ES3) could not be bound";
                return ArmorySaveMode.Unavailable;
            }

            return ArmorySaveMode.Standalone;
        }

        private static void OnStoresRepointed()
        {
            try
            {
                AmmoReserve.Repoint();
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[BetterArmory] ammo-reserve re-point failed: {ex.Message}");
            }
        }

        private static void OnSaveKeyDeleted(string key)
        {
            try
            {
                AmmoReserve.DeleteForKey(key);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[BetterArmory] ammo-reserve delete failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Subscribes the reserve's handlers to <c>SaveIdentityApi</c> the moment the Y4NGZUpgrades
        /// assembly is in the AppDomain: now if it already is, otherwise from the
        /// <see cref="AppDomain.AssemblyLoad"/> that brings it in (#820). Subscribed only in
        /// <see cref="Install"/>, the reserve missed every deletion Y4NGZUpgrades' startup orphan pass
        /// raises from its Awake, and the reserve files of deleted or re-identified saves stayed.
        ///
        /// Safe before the mode settles: SaveIdentityApi has no static constructor or field
        /// initialiser, so adding a handler runs only the event's add accessor; and the handlers
        /// only delete a reserve file or drop reserve state, while no key resolves yet and nothing
        /// is loaded to drop.
        /// </summary>
        private static void WatchForUpgradesAssembly()
        {
            // Watch first, then look: an assembly loading in between is caught either way, and
            // SubscribeEvents makes a second sighting a no-op.
            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (IsUpgradesAssembly(assembly))
                {
                    SubscribeEarly(assembly);
                    return;
                }
            }
        }

        /// <summary>Runs inside every assembly load until <see cref="Install"/>: nothing here may throw
        /// into the loader (<see cref="IsUpgradesAssembly"/> and <see cref="SubscribeEarly"/> catch).</summary>
        private static void OnAssemblyLoad(object sender, AssemblyLoadEventArgs args)
        {
            Assembly assembly = args?.LoadedAssembly;
            if (IsUpgradesAssembly(assembly))
                SubscribeEarly(assembly);
        }

        /// <summary>
        /// Stops watching, then subscribes to the API <paramref name="upgrades"/> carries. One without
        /// it is left to <see cref="Install"/>, which settles Unavailable.
        /// </summary>
        private static void SubscribeEarly(Assembly upgrades)
        {
            try
            {
                StopWatchingAssemblyLoads();
                Type apiType = upgrades.GetType(TypeName, throwOnError: false);
                if (apiType != null)
                    SubscribeEvents(apiType);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning(
                    $"[BetterArmory] Could not subscribe to Y4NGZUpgrades' save identity events as it loaded: {ex.Message}");
            }
        }

        private static void StopWatchingAssemblyLoads()
        {
            AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoad;
        }

        /// <summary>
        /// The one subscribe path, shared by <see cref="SubscribeEarly"/> and <see cref="Install"/>'s
        /// Api branch: each event is subscribed at most once per process, so every raise reaches the
        /// reserve once.
        /// </summary>
        private static void SubscribeEvents(Type apiType)
        {
            lock (SubscribeGate)
            {
                if (!_storesRepointedSubscribed)
                {
                    _storesRepointedSubscribed = true;
                    Subscribe(apiType, "StoresRepointed", typeof(Action), nameof(OnStoresRepointed));
                }

                if (!_saveKeyDeletedSubscribed)
                {
                    _saveKeyDeletedSubscribed = true;
                    Subscribe(apiType, "SaveKeyDeleted", typeof(Action<string>), nameof(OnSaveKeyDeleted));
                }
            }
        }

        private static void Subscribe(Type type, string eventName, Type handlerType, string methodName)
        {
            try
            {
                EventInfo evt = type.GetEvent(eventName, BindingFlags.Public | BindingFlags.Static);
                if (evt == null)
                {
                    Plugin.Log?.LogWarning($"[BetterArmory] SaveIdentityApi.{eventName} is missing.");
                    return;
                }

                MethodInfo handler = typeof(ArmorySaveBridge).GetMethod(
                    methodName,
                    BindingFlags.NonPublic | BindingFlags.Static);
                evt.AddEventHandler(null, Delegate.CreateDelegate(handlerType, handler));
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[BetterArmory] Could not subscribe {eventName}: {ex.Message}");
            }
        }

        private static string Invoke(MethodInfo method)
        {
            if (method == null)
                return null;

            try
            {
                return method.Invoke(null, null) as string;
            }
            catch (Exception ex)
            {
                // The key is asked for on every reserve read: one Warning per session per member.
                if (LogGate.Once("BetterArmory.SaveBridge.invoke:" + method.Name, LogScope.Session))
                {
                    Exception cause = ex is TargetInvocationException invocation && invocation.InnerException != null
                        ? invocation.InnerException
                        : ex;
                    Plugin.Log?.LogWarning(
                        $"[BetterArmory.SaveBridge] SaveIdentityApi.{method.Name} threw: {cause.Message}; " +
                        "the ammo reserve has no save key while it keeps throwing and is not saved; check the Y4NGZUpgrades version.");
                    Plugin.Log?.LogDebug($"[BetterArmory.SaveBridge] SaveIdentityApi.{method.Name} exception: {cause}");
                }

                return null;
            }
        }

        private static Type ResolveType()
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    Type type = assembly.GetType(TypeName, throwOnError: false);
                    if (type != null)
                        return type;
                }
                catch (Exception ex)
                {
                    // Probing an unrelated assembly may throw; only a throw on Y4NGZUpgrades' own
                    // assembly hides the API.
                    if (IsUpgradesAssembly(assembly) && LogGate.Once("BetterArmory.SaveBridge.resolveType", LogScope.Session))
                    {
                        Plugin.Log?.LogWarning(
                            $"[BetterArmory.SaveBridge] Could not look up {TypeName} in the loaded Y4NGZUpgrades assembly: {ex.Message}; " +
                            "the ammo reserve is treated as having no save key source and is not saved; check the Y4NGZUpgrades version.");
                    }
                }
            }

            return null;
        }

        /// <summary>By simple name only, so this assembly never references Y4NGZUpgrades.</summary>
        private static bool IsUpgradesAssembly(Assembly assembly)
        {
            try
            {
                return assembly != null
                    && string.Equals(assembly.GetName().Name, UpgradesAssemblyName, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsUpgradesAssemblyLoaded()
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (IsUpgradesAssembly(assembly))
                    return true;
            }

            return false;
        }
    }
}
