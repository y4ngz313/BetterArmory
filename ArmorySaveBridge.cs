using System;
using System.Collections;
using System.Reflection;
using Y4NGZUpgrades.Weapons;

namespace BetterArmory
{
    /// <summary>
    /// Better Armory's save-lifecycle seam (#266).
    ///
    /// The ammo reserve is a per-save sidecar under <c>BepInEx/config/Y4NGZAmmoReserve</c> — the
    /// folder name is deliberately unchanged across the split so existing saves keep their ammo.
    /// Resolving WHICH save that is, however, is a networked negotiation owned by Y4NGZUpgrades'
    /// <c>HostSaveIdentity</c>: a client joined to a remote host persists under the host's identity.
    /// Re-deriving that here would mean registering the same named messages from two assemblies.
    ///
    /// So this binds Y4NGZUpgrades' public <c>SaveIdentityApi</c> by name and takes three things
    /// from it: the read key, the write key, and the two lifecycle moments the reserve must react
    /// to (identity re-pointed, save deleted). With Y4NGZUpgrades absent every call declines and the
    /// reserve simply does not persist, which is the correct degraded behaviour.
    /// </summary>
    internal static class ArmorySaveBridge
    {
        private const string TypeName = "Y4NGZUpgrades.SaveIdentityApi";

        private static bool _resolved;
        private static MethodInfo _getCurrentKey;
        private static MethodInfo _getCurrentExistingOrSlotKey;
        private static bool _installed;
        private static bool _installScheduled;

        /// <summary>
        /// Whether the chainloader has finished, so "SaveIdentityApi is not in the AppDomain" can be
        /// read as "Y4NGZUpgrades is absent" rather than "it has not loaded yet". Set by
        /// <see cref="Install"/>, which only ever runs after that point.
        /// </summary>
        private static bool _chainloadSettled;

        /// <summary>Write-side key. Creates a save identity when the slot exists without one.</summary>
        internal static bool TryGetCurrentKey(out string key)
        {
            key = Invoke(ResolveGetCurrentKey());
            return !string.IsNullOrWhiteSpace(key);
        }

        /// <summary>Read-side key. Never mints a save identity.</summary>
        internal static bool TryGetCurrentExistingOrSlotKey(out string key)
        {
            key = Invoke(ResolveGetCurrentExistingOrSlotKey());
            return !string.IsNullOrWhiteSpace(key);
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
        /// </summary>
        internal static void InstallAfterChainload()
        {
            if (_installed || _installScheduled)
                return;
            _installScheduled = true;

            if (ArmoryPersistentRunner.Run(InstallNextFrame()) == null)
            {
                // No host means no frame will ever arrive. Resolving against a possibly incomplete
                // AppDomain is still strictly better than never resolving at all.
                Plugin.Log?.LogWarning(
                    "[BetterArmory] No persistent runner host; resolving the save bridge immediately. " +
                    "The ammo reserve may not follow save re-points this session.");
                Install();
            }
        }

        private static IEnumerator InstallNextFrame()
        {
            yield return null;
            Install();
        }

        /// <summary>
        /// Subscribes the reserve to save re-points and deletions. Idempotent; a missing
        /// Y4NGZUpgrades leaves the reserve unsubscribed rather than failing the load. Call through
        /// <see cref="InstallAfterChainload"/> rather than directly: this must not run until the
        /// chainloader has finished.
        /// </summary>
        internal static void Install()
        {
            // Everything downstream may now treat an unresolved SaveIdentityApi as "absent".
            _chainloadSettled = true;

            if (_installed)
                return;
            _installed = true;

            Type type = ResolveType();
            if (type == null)
            {
                Plugin.Log?.LogWarning(
                    "[BetterArmory] Y4NGZUpgrades' SaveIdentityApi was not found. The ammo reserve " +
                    "will not follow save re-points or deletions this session.");
                return;
            }

            Subscribe(type, "StoresRepointed", typeof(Action), nameof(OnStoresRepointed));
            Subscribe(type, "SaveKeyDeleted", typeof(Action<string>), nameof(OnSaveKeyDeleted));
        }

        private static void OnStoresRepointed()
        {
            try
            {
                AmmoReserve.Reload();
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
            catch
            {
                return null;
            }
        }

        private static MethodInfo ResolveGetCurrentKey()
        {
            Resolve();
            return _getCurrentKey;
        }

        private static MethodInfo ResolveGetCurrentExistingOrSlotKey()
        {
            Resolve();
            return _getCurrentExistingOrSlotKey;
        }

        private static void Resolve()
        {
            if (_resolved)
                return;

            Type type = ResolveType();
            if (type == null)
            {
                // Before the chainloader has finished, "not found" only means "not loaded yet".
                // Latching that answer would leave the reserve unable to persist for the whole
                // session, silently and with no second attempt.
                _resolved = _chainloadSettled;
                return;
            }

            _resolved = true;

            _getCurrentKey = type.GetMethod(
                "GetCurrentSaveKey", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
            _getCurrentExistingOrSlotKey = type.GetMethod(
                "GetCurrentExistingOrSlotSaveKey", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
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
                catch
                {
                }
            }

            return null;
        }
    }
}
