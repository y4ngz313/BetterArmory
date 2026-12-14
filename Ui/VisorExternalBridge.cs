using System;
using System.Reflection;
using UnityEngine;
using Y4NGZUpgrades;

namespace BetterArmory.Ui
{
    /// <summary>
    /// Optional reflection bridge to <c>Y4NGZUI.PostFx.VisorExternalEffects</c>.
    /// Lets Fire Extinguisher spray (steam/condensation/directional bloom) and Cryo Grenade
    /// (visor frost) drive Y4NGZUI's HDRP visor shader cleanly without a compile-time dependency.
    /// Safe no-op when Y4NGZUI is absent or an older version without <c>VisorExternalEffects</c>.
    /// </summary>
    internal static class VisorExternalBridge
    {
        private const string AssemblyName = "Y4NGZUI";
        private const string TypeName = "Y4NGZUI.PostFx.VisorExternalEffects";

        private static bool _resolved;
        private static Func<bool> _isVisorFogActive;
        private static Action<Vector3, float, float> _reportSteamSpray;
        private static Action<float, float> _reportFrost;
        private static Action _clearAll;
        private static Action _clearFrost;

        internal static bool IsVisorFogActive
        {
            get
            {
                Resolve();
                Func<bool> active = _isVisorFogActive;
                if (active == null)
                    return false;
                try { return active(); }
                catch (Exception e)
                {
                    LogFault("IsVisorFogActive", e);
                    return false;
                }
            }
        }

        internal static bool ReportSteamSpray(Vector3 worldOrigin, float intensity, float holdSeconds)
        {
            Resolve();
            Action<Vector3, float, float> call = _reportSteamSpray;
            if (call == null)
                return false;
            try
            {
                call(worldOrigin, intensity, holdSeconds);
                return true;
            }
            catch (Exception e)
            {
                LogFault("ReportSteamSpray", e);
                return false;
            }
        }

        internal static bool ReportFrost(float intensity, float holdSeconds)
        {
            Resolve();
            Action<float, float> call = _reportFrost;
            if (call == null)
                return false;
            try
            {
                call(intensity, holdSeconds);
                return true;
            }
            catch (Exception e)
            {
                LogFault("ReportFrost", e);
                return false;
            }
        }

        internal static void ClearAll()
        {
            Resolve();
            Action call = _clearAll;
            if (call == null)
                return;
            try { call(); }
            catch (Exception e) { LogFault("ClearAll", e); }
        }

        internal static void ClearFrost()
        {
            Resolve();
            Action call = _clearFrost;
            if (call == null)
                return;
            try { call(); }
            catch (Exception e) { LogFault("ClearFrost", e); }
        }

        private static void Resolve()
        {
            if (_resolved)
                return;
            _resolved = true;

            Type type = null;
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    if (!string.Equals(assembly.GetName().Name, AssemblyName, StringComparison.Ordinal))
                        continue;
                    type = assembly.GetType(TypeName, throwOnError: false);
                    if (type != null)
                        break;
                }
                catch
                {
                }
            }

            if (type == null)
                return;

            try
            {
                PropertyInfo prop = type.GetProperty("IsVisorFogActive", BindingFlags.Public | BindingFlags.Static);
                MethodInfo getter = prop != null ? prop.GetGetMethod() : null;
                if (getter != null)
                    _isVisorFogActive = Delegate.CreateDelegate(typeof(Func<bool>), getter, false) as Func<bool>;
            }
            catch (Exception e)
            {
                LogFault("bind IsVisorFogActive", e);
            }

            _reportSteamSpray = BindStatic<Action<Vector3, float, float>>(
                type, "ReportSteamSpray", new[] { typeof(Vector3), typeof(float), typeof(float) });
            _reportFrost = BindStatic<Action<float, float>>(
                type, "ReportFrost", new[] { typeof(float), typeof(float) });
            _clearAll = BindStatic<Action>(type, "ClearAll", Type.EmptyTypes);
            _clearFrost = BindStatic<Action>(type, "ClearFrost", Type.EmptyTypes);
        }

        private static T BindStatic<T>(Type type, string name, Type[] args) where T : Delegate
        {
            try
            {
                MethodInfo method = type.GetMethod(name, BindingFlags.Public | BindingFlags.Static, null, args, null);
                return method != null
                    ? Delegate.CreateDelegate(typeof(T), method, throwOnBindFailure: false) as T
                    : null;
            }
            catch (Exception e)
            {
                LogFault("bind " + name, e);
                return null;
            }
        }

        private static void LogFault(string call, Exception e)
        {
            if (!LogGate.Every("BetterArmory.VisorExternalBridge:" + call, 30))
                return;
            Plugin.Log?.LogWarning($"[BetterArmory.Visor] {call} failed: {e.GetBaseException().Message}");
        }
    }
}
