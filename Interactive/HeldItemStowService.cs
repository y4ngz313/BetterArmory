using System;
using System.Reflection;
using GameNetcodeStuff;
using Y4NGZUpgrades;

namespace BetterArmory.Interactive
{
    /// <summary>
    /// Better Armory's consumer side of the held-item stow (#267).
    ///
    /// Stowing itself stays in Y4NGZUpgrades (<c>Y4NGZUpgrades.Interactive.HeldItemStowService</c>,
    /// behind the public <c>Y4NGZUpgrades.HeldItemStowApi</c>) because it also serves the Company
    /// payload cart and the worklight beacon, and because it is refcounted per player — two copies
    /// would each restore the item out from under the other. This binds that API by name and passes
    /// the token through, so the grenade throw behaves exactly as it did before the split.
    /// Silent throws opt in when the installed API supports #608; older versions still stow audibly.
    ///
    /// Without Y4NGZUpgrades every <see cref="Begin"/> declines, which the only consumer already
    /// handles completely: the grenade throw disables the item input actions itself and re-enables
    /// them in its own cleanup. What a standalone install loses is the item being visually put away
    /// for the ~0.28 s of the throw animation.
    /// </summary>
    internal readonly struct HeldItemStowHandle : IDisposable
    {
        private readonly PlayerControllerB _player;
        private readonly long _token;

        internal HeldItemStowHandle(PlayerControllerB player, long token)
        {
            _player = player;
            _token = token;
        }

        internal bool IsActive => _token != 0L && HeldItemStowService.IsTokenLive(_player, _token);

        public void Dispose()
        {
            if (_token != 0L)
                HeldItemStowService.Release(_player, _token);
        }
    }

    /// <summary>See <see cref="HeldItemStowHandle"/>.</summary>
    internal static class HeldItemStowService
    {
        private const string TypeName = "Y4NGZUpgrades.HeldItemStowApi";

        private static bool _resolved;
        private static MethodInfo _beginToken;
        private static bool _beginAcceptsSilent;
        private static MethodInfo _isTokenLive;
        private static MethodInfo _releaseToken;
        private static MethodInfo _endStow;
        private static MethodInfo _isStowed;

        internal static bool SilentStowSupported
        {
            get
            {
                Resolve();
                return _beginToken != null && _beginAcceptsSilent;
            }
        }

        internal static HeldItemStowHandle Begin(
            PlayerControllerB player,
            string reason,
            float timeoutSeconds,
            bool disableItemActions = false,
            bool force = false,
            bool silent = false)
        {
            if (player == null)
                return default;

            Resolve();
            if (_beginToken == null)
                return default;

            if (silent && !_beginAcceptsSilent
                && LogGate.Once("BetterArmory.HeldItemStow.silentUnsupported", LogScope.Session))
            {
                Plugin.Log?.LogInfo(
                    "[BetterArmory] The installed Y4NGZUpgrades predates the silent held-item stow (#608); " +
                    "throws still put the held item away, with its pocket sound.");
            }

            try
            {
                object token = _beginToken.Invoke(
                    null,
                    HeldItemStowSeam.BeginStowTokenArguments(
                        _beginAcceptsSilent, player, reason, timeoutSeconds, disableItemActions, force, silent));
                return token is long value && value != 0L
                    ? new HeldItemStowHandle(player, value)
                    : default;
            }
            catch (Exception ex)
            {
                Warn("BeginStowToken", ex);
                return default;
            }
        }

        internal static bool IsTokenLive(PlayerControllerB player, long token)
        {
            Resolve();
            if (_isTokenLive == null || player == null)
                return false;

            try { return (bool)_isTokenLive.Invoke(null, new object[] { player, token }); }
            catch (Exception ex)
            {
                Warn("IsStowTokenLive", ex);
                return false;
            }
        }

        internal static void Release(PlayerControllerB player, long token)
        {
            Resolve();
            if (_releaseToken == null || player == null)
                return;

            try { _releaseToken.Invoke(null, new object[] { player, token }); }
            catch (Exception ex) { Warn("ReleaseStowToken", ex); }
        }

        internal static void End(PlayerControllerB player, string reason)
        {
            Resolve();
            if (_endStow == null || player == null)
                return;

            try { _endStow.Invoke(null, new object[] { player, reason }); }
            catch (Exception ex) { Warn("EndStow", ex); }
        }

        internal static bool IsStowed(PlayerControllerB player)
        {
            Resolve();
            if (_isStowed == null || player == null)
                return false;

            try { return (bool)_isStowed.Invoke(null, new object[] { player }); }
            catch (Exception ex)
            {
                Warn("IsStowed", ex);
                return false;
            }
        }

        private static void Resolve()
        {
            if (_resolved)
                return;
            _resolved = true;

            Type type = FindType(TypeName);
            if (type == null)
            {
                if (UpgradesBridge.IsUpgradesPresent)
                {
                    Plugin.Log?.LogWarning(
                        "[BetterArmory] Y4NGZUpgrades is loaded but its HeldItemStowApi was not found. Grenade throws " +
                        "will suppress item input locally instead of stowing the held item; check that Y4NGZUpgrades " +
                        "and Better Armory are the same release.");
                }
                else
                {
                    Plugin.Log?.LogInfo(
                        "[BetterArmory] Y4NGZUpgrades' HeldItemStowApi is not present. Grenade throws " +
                        "will suppress item input locally instead of stowing the held item.");
                }

                return;
            }

            _beginToken = HeldItemStowSeam.FindBeginStowToken(
                type, typeof(PlayerControllerB), out _beginAcceptsSilent);
            _isTokenLive = type.GetMethod(
                "IsStowTokenLive",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(PlayerControllerB), typeof(long) },
                null);
            _releaseToken = type.GetMethod(
                "ReleaseStowToken",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(PlayerControllerB), typeof(long) },
                null);
            _endStow = type.GetMethod(
                "EndStow",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(PlayerControllerB), typeof(string) },
                null);
            _isStowed = type.GetMethod(
                "IsStowed",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(PlayerControllerB) },
                null);

            string missing = null;
            if (_beginToken == null)
                missing = "BeginStowToken";
            if (_isTokenLive == null)
                missing = missing == null ? "IsStowTokenLive" : missing + ", IsStowTokenLive";
            if (_releaseToken == null)
                missing = missing == null ? "ReleaseStowToken" : missing + ", ReleaseStowToken";
            if (_endStow == null)
                missing = missing == null ? "EndStow" : missing + ", EndStow";
            if (_isStowed == null)
                missing = missing == null ? "IsStowed" : missing + ", IsStowed";

            if (missing != null)
            {
                Plugin.Log?.LogWarning(
                    "[BetterArmory] HeldItemStowApi is present but these members did not resolve: " + missing +
                    ". Grenade throws fall back to local item-input suppression where the stow token is unavailable.");
            }
        }

        /// <summary>One line per session. Begin/Release run on every throw.</summary>
        private static void Warn(string member, Exception ex)
        {
            if (!LogGate.Once("BetterArmory.HeldItemStow.call", LogScope.Session))
                return;
            Plugin.Log?.LogWarning($"[BetterArmory] HeldItemStowApi.{member} failed safely: {ex.Message}");
        }

        private static Type FindType(string fullName)
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    Type type = assembly.GetType(fullName, throwOnError: false);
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
