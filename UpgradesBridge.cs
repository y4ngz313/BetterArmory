using System;
using System.Reflection;
using UnityEngine;
using Y4NGZUpgrades;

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

                _present = BepInEx.Bootstrap.Chainloader.PluginInfos != null
                    && BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(UpgradesPluginGuid);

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
            catch (Exception e)
            {
                WarnFailed(
                    "Y4NGZUpgrades.KeybindReservationApi.GetReservedKeyNames", "threw",
                    "the grenade key is not resolved against Y4NGZUpgrades' ability keys", e);
                return new string[0];
            }
        }

        // -- Scavenger upgrade: ammo pickup multiplier ------------------------------------------

        private const string AmmoMember = "Y4NGZUpgrades.ProgressionApi.GetScavengerAmmoMultiplier";
        private const string AmmoEffect = "Scavenger ammo pickups use the base amount";

        private static bool _scavengerResolved;
        private static Func<float> _getAmmoMultiplier;

        /// <summary>
        /// The Scavenger upgrade's ammo multiplier, or 1 when Y4NGZUpgrades is absent — which is the
        /// same value an unpurchased Scavenger returns. Read from the declared
        /// <c>ProgressionApi</c> surface rather than from the internal upgrade accessor (#267).
        /// The ammo hover prompt asks every frame, so the resolved method is bound once into a
        /// delegate, like <see cref="IsDebugThirdPersonCamActive"/>.
        /// </summary>
        internal static float GetAmmoMultiplier()
        {
            if (!_scavengerResolved)
            {
                _scavengerResolved = true;
                MethodInfo method = ResolveMethod(
                    "Y4NGZUpgrades.ProgressionApi", "GetScavengerAmmoMultiplier", Type.EmptyTypes);
                if (method != null && method.ReturnType == typeof(float))
                {
                    try
                    {
                        _getAmmoMultiplier = (Func<float>)Delegate.CreateDelegate(typeof(Func<float>), method);
                    }
                    catch (Exception e)
                    {
                        WarnFailed(AmmoMember, "could not be bound", AmmoEffect, e);
                    }
                }
                else
                {
                    WarnMissing("Y4NGZUpgrades.ProgressionApi", "GetScavengerAmmoMultiplier", AmmoEffect);
                }
            }

            if (_getAmmoMultiplier == null)
                return 1f;

            try { return _getAmmoMultiplier(); }
            catch (Exception e)
            {
                WarnFailed(AmmoMember, "threw", AmmoEffect, e);
                return 1f;
            }
        }

        // -- Ledge mantle: debug third-person camera --------------------------------------------

        private const string MantleMember = "Y4NGZUpgrades.Patches.LedgeMantlePatch.IsDebugThirdPersonCamActive";
        private const string MantleEffect = "weapon code reads the Y4NGZDebugTools camera as not active";

        private static bool _mantleResolved;
        private static Func<bool> _isDebugThirdPersonCamActive;

        /// <summary>
        /// Whether the Y4NGZDebugTools camera owns the gameplay camera: its third-person view or
        /// "Freeze Camera Here" (LedgeMantlePatch reads both). False without Y4NGZUpgrades, because
        /// without it there is no such camera.
        ///
        /// The recoil residue janitor asks every frame (#531), so the resolved method is bound once
        /// into a delegate, the <c>SlideAnimationBridge</c> pattern (#475): <c>MethodInfo.Invoke</c>
        /// allocated an argument array and boxed the result per call.
        /// </summary>
        internal static bool IsDebugThirdPersonCamActive()
        {
            if (!_mantleResolved)
            {
                _mantleResolved = true;
                MethodInfo method = ResolveMethod(
                    "Y4NGZUpgrades.Patches.LedgeMantlePatch", "IsDebugThirdPersonCamActive", Type.EmptyTypes);
                if (method != null && method.ReturnType == typeof(bool))
                {
                    try
                    {
                        _isDebugThirdPersonCamActive =
                            (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), method);
                    }
                    catch (Exception e)
                    {
                        WarnFailed(MantleMember, "could not be bound", MantleEffect, e);
                    }
                }
                else
                {
                    WarnMissing("Y4NGZUpgrades.Patches.LedgeMantlePatch", "IsDebugThirdPersonCamActive", MantleEffect);
                }
            }

            if (_isDebugThirdPersonCamActive == null)
                return false;

            try { return _isDebugThirdPersonCamActive(); }
            catch (Exception e)
            {
                WarnFailed(MantleMember, "threw", MantleEffect, e);
                return false;
            }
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

        private const string BudgetType = "Y4NGZUpgrades.Effects.BurningFireLightBudget";
        private const string BudgetEffect =
            "burning enemies and ground fire no longer share one realtime fire-light budget";

        private static bool _budgetResolved;
        private static Action<Light> _budgetRegister;
        private static Action<Light> _budgetUnregister;
        private static Action _budgetTick;
        private static int _budgetTickFrame = -1;

        internal static void RegisterFireLight(Light light)
        {
            ResolveBudget();
            Invoke(_budgetRegister, "Register", light);
        }

        internal static void UnregisterFireLight(Light light)
        {
            ResolveBudget();
            Invoke(_budgetUnregister, "Unregister", light);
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
            catch (Exception e) { WarnFailed(BudgetType + ".Tick", "threw", BudgetEffect, e); }
        }

        private static void ResolveBudget()
        {
            if (_budgetResolved)
                return;
            _budgetResolved = true;

            _budgetRegister = BindAction<Action<Light>>(BudgetType, "Register", new[] { typeof(Light) }, BudgetEffect);
            _budgetUnregister = BindAction<Action<Light>>(BudgetType, "Unregister", new[] { typeof(Light) }, BudgetEffect);
            _budgetTick = BindAction<Action>(BudgetType, "Tick", Type.EmptyTypes, BudgetEffect);
        }

        /// <summary>Null when the method is missing or its shape drifted from the delegate's, which
        /// is the same "feature not here" answer a missing method has always given.</summary>
        private static TDelegate BindAction<TDelegate>(
            string typeName, string methodName, Type[] parameters, string effect) where TDelegate : Delegate
        {
            MethodInfo method = ResolveMethod(typeName, methodName, parameters);
            if (method == null || method.ReturnType != typeof(void))
            {
                WarnMissing(typeName, methodName, effect);
                return null;
            }

            try { return (TDelegate)Delegate.CreateDelegate(typeof(TDelegate), method); }
            catch (Exception e)
            {
                WarnFailed(typeName + "." + methodName, "could not be bound", effect, e);
                return null;
            }
        }

        private static void Invoke(Action<Light> method, string name, Light light)
        {
            if (method == null || light == null)
                return;

            try { method(light); }
            catch (Exception e) { WarnFailed(BudgetType + "." + name, "threw", BudgetEffect, e); }
        }

        private static bool FirstTime(string key) =>
            LogGate.Once("BetterArmory.Upgrades." + key, LogScope.Session);

        /// <summary>A member Y4NGZUpgrades should have is missing or has another signature. Silent
        /// when Y4NGZUpgrades is absent, which is the supported standalone install.</summary>
        private static void WarnMissing(string typeName, string methodName, string effect)
        {
            if (!IsUpgradesPresent || !FirstTime("missing:" + typeName + "." + methodName))
                return;

            Plugin.Log?.LogWarning(
                "[BetterArmory.UpgradesBridge] " + typeName + "." + methodName + " was not found or has another " +
                "signature in the installed Y4NGZUpgrades; " + effect +
                "; check that Y4NGZUpgrades and Better Armory are the same release.");
        }

        /// <summary>One line per session per member and kind; the stack goes to Debug. A member that
        /// throws every frame costs only the key lookup once its line is written.</summary>
        private static void WarnFailed(string member, string what, string effect, Exception exception)
        {
            if (!FirstTime(what + ":" + member))
                return;

            Plugin.Log?.LogWarning(
                "[BetterArmory.UpgradesBridge] " + member + " " + what + ": " + exception.GetBaseException().Message +
                "; " + effect + "; the stack is in the Debug log.");
            Plugin.Log?.LogDebug(exception.ToString());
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
