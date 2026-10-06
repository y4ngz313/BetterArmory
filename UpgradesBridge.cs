using System;
using System.Reflection;
using UnityEngine;

namespace BetterArmory
{
    /// <summary>
    /// The small, read-mostly seams from weapon code into systems that stayed in Y4NGZUpgrades
    /// (#266). Each is resolved once by full type name and degrades to the value that means "that
    /// system is not here", so a standalone Better Armory install behaves like one with the feature
    /// switched off rather than throwing.
    ///
    /// This is the declared cross-plugin bridge surface for reads in this direction (#267); the
    /// mirror image, Y4NGZUpgrades' reads into this plugin, lives in <c>ArmoryBridge</c>.
    /// </summary>
    internal static class UpgradesBridge
    {
        private const string UpgradesPluginGuid = "com.y4ngz.upgrades";

        private static bool _presenceResolved;
        private static bool _present;

        /// <summary>
        /// Whether Y4NGZUpgrades is loaded at all. Answered by the Chainloader rather than by
        /// whether a type resolved, so a signature drift inside an installed Y4NGZUpgrades reads as
        /// a failure to warn about rather than as an absent plugin.
        /// </summary>
        internal static bool IsUpgradesPresent
        {
            get
            {
                if (_presenceResolved)
                    return _present;
                _presenceResolved = true;

                try
                {
                    _present = BepInEx.Bootstrap.Chainloader.PluginInfos != null
                        && BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(UpgradesPluginGuid);
                }
                catch
                {
                    _present = false;
                }

                return _present;
            }
        }

        // -- Keybind reservation ------------------------------------------------------------------

        private static bool _reservedKeysResolved;
        private static MethodInfo _getReservedKeyNames;

        /// <summary>
        /// <c>Key</c> names Y4NGZUpgrades has already claimed, or an empty array when it is absent
        /// or has not bound its config yet.
        /// </summary>
        internal static string[] GetReservedKeyNames()
        {
            if (!_reservedKeysResolved)
            {
                _reservedKeysResolved = true;
                _getReservedKeyNames = ResolveMethod(
                    "Y4NGZUpgrades.KeybindReservationApi", "GetReservedKeyNames", Type.EmptyTypes);

                if (_getReservedKeyNames == null && IsUpgradesPresent)
                {
                    Plugin.Log?.LogWarning(
                        "[BetterArmory] Y4NGZUpgrades' KeybindReservationApi was not found. The " +
                        "grenade key will not be resolved against its ability keys this session.");
                }
            }

            if (_getReservedKeyNames == null)
                return new string[0];

            try { return _getReservedKeyNames.Invoke(null, null) as string[] ?? new string[0]; }
            catch { return new string[0]; }
        }

        // -- Scavenger upgrade: ammo pickup multiplier ------------------------------------------

        private static bool _scavengerResolved;
        private static MethodInfo _getAmmoMultiplier;

        /// <summary>
        /// The Scavenger upgrade's ammo multiplier, or 1 when Y4NGZUpgrades is absent — which is the
        /// same value an unpurchased Scavenger returns. Read from the declared
        /// <c>ProgressionApi</c> surface rather than from the internal upgrade accessor (#267).
        /// </summary>
        internal static float GetAmmoMultiplier()
        {
            if (!_scavengerResolved)
            {
                _scavengerResolved = true;
                _getAmmoMultiplier = ResolveMethod(
                    "Y4NGZUpgrades.ProgressionApi", "GetScavengerAmmoMultiplier", Type.EmptyTypes);
            }

            if (_getAmmoMultiplier == null)
                return 1f;

            try { return (float)_getAmmoMultiplier.Invoke(null, null); }
            catch { return 1f; }
        }

        // -- Ledge mantle: debug third-person camera --------------------------------------------

        private static bool _mantleResolved;
        private static MethodInfo _isDebugThirdPersonCamActive;

        /// <summary>
        /// Whether the mantle debug third-person camera is up. False without Y4NGZUpgrades, because
        /// without it there is no such camera.
        /// </summary>
        internal static bool IsDebugThirdPersonCamActive()
        {
            if (!_mantleResolved)
            {
                _mantleResolved = true;
                _isDebugThirdPersonCamActive = ResolveMethod(
                    "Y4NGZUpgrades.Patches.LedgeMantlePatch", "IsDebugThirdPersonCamActive", Type.EmptyTypes);
            }

            if (_isDebugThirdPersonCamActive == null)
                return false;

            try { return (bool)_isDebugThirdPersonCamActive.Invoke(null, null); }
            catch { return false; }
        }

        // -- Burning fire light budget ----------------------------------------------------------
        //
        // Bridged rather than copied on purpose: this is ONE shared cap on realtime fire lights,
        // and burning enemies (Y4NGZUpgrades) plus ground-fire patches (here) are meant to compete
        // for the same budget. Two independent copies would silently double the cap the user
        // configured, which is the opposite of what a budget is for.

        //
        // Bound into delegates once (#475 M4): every live ground-fire patch ticks the budget from
        // its own Update, and a MethodInfo.Invoke per patch per frame was reflection on the frame
        // path. The tick is also taken once per frame however many patches ask; the budget's own
        // 0.25 s throttle made every call after the first a no-op anyway.

        private static bool _budgetResolved;
        private static Action<Light> _budgetRegister;
        private static Action<Light> _budgetUnregister;
        private static Action _budgetTick;
        private static int _budgetTickFrame = -1;

        internal static void RegisterFireLight(Light light)
        {
            ResolveBudget();
            Invoke(_budgetRegister, light);
        }

        internal static void UnregisterFireLight(Light light)
        {
            ResolveBudget();
            Invoke(_budgetUnregister, light);
        }

        internal static void TickFireLightBudget()
        {
            if (_budgetTickFrame == Time.frameCount)
                return;
            _budgetTickFrame = Time.frameCount;

            ResolveBudget();
            if (_budgetTick == null)
                return;

            try { _budgetTick(); }
            catch { }
        }

        private static void ResolveBudget()
        {
            if (_budgetResolved)
                return;
            _budgetResolved = true;

            const string typeName = "Y4NGZUpgrades.Effects.BurningFireLightBudget";
            _budgetRegister = BindAction<Action<Light>>(
                ResolveMethod(typeName, "Register", new[] { typeof(Light) }));
            _budgetUnregister = BindAction<Action<Light>>(
                ResolveMethod(typeName, "Unregister", new[] { typeof(Light) }));
            _budgetTick = BindAction<Action>(ResolveMethod(typeName, "Tick", Type.EmptyTypes));
        }

        /// <summary>Null when the method is missing or its shape drifted from the delegate's, which
        /// is the same "feature not here" answer a missing method has always given.</summary>
        private static TDelegate BindAction<TDelegate>(MethodInfo method) where TDelegate : Delegate
        {
            if (method == null || method.ReturnType != typeof(void))
                return null;

            try { return (TDelegate)Delegate.CreateDelegate(typeof(TDelegate), method); }
            catch { return null; }
        }

        private static void Invoke(Action<Light> method, Light light)
        {
            if (method == null || light == null)
                return;

            try { method(light); }
            catch { }
        }

        private static MethodInfo ResolveMethod(string typeName, string methodName, Type[] parameters)
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    Type type = assembly.GetType(typeName, throwOnError: false);
                    if (type == null)
                        continue;

                    return type.GetMethod(
                        methodName,
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                        null,
                        parameters,
                        null);
                }
                catch
                {
                }
            }

            return null;
        }
    }
}
