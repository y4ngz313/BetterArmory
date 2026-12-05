using System;
using System.Reflection;
using GameNetcodeStuff;
using Y4NGZUpgrades;
using Y4NGZUpgrades.Interactive.Feedback;

namespace BetterArmory
{
    /// <summary>
    /// Selects the Y4NGZUI renderer when available and the retained BetterArmory renderer when it
    /// is not. All Y4NGZUI calls are name-only, preserving BetterArmory's standalone install path.
    /// </summary>
    internal static class CombatReticleHostBridge
    {
        private const string ProviderTypeName =
            "Y4NGZUI.CombatReticleProvider, Y4NGZUI";
        private const string RendererTypeName =
            "Y4NGZUI.CombatReticleHud, Y4NGZUI";

        private static Type _providerType;
        private static Type _rendererType;
        private static MethodInfo _registerProvider;
        private static MethodInfo _unregisterProvider;
        private static MethodInfo _pulseHit;
        private static MethodInfo _setPresentationVisible;
        private static MethodInfo _destroyInstance;
        private static bool _initialized;
        private const string Y4ngzUiGuid = "com.y4ngz.ui";

        internal static bool HostedByY4NGZUI { get; private set; }

        internal static void Initialize()
        {
            if (_initialized)
                return;
            _initialized = true;

            _providerType = Type.GetType(ProviderTypeName, throwOnError: false);
            _rendererType = Type.GetType(RendererTypeName, throwOnError: false);
            const BindingFlags flags = BindingFlags.Static | BindingFlags.Public;
            _registerProvider = _providerType?.GetMethod("RegisterProvider", flags);
            _unregisterProvider = _providerType?.GetMethod("UnregisterProvider", flags);
            _pulseHit = _rendererType?.GetMethod("PulseHit", flags);
            _setPresentationVisible =
                _rendererType?.GetMethod("SetPresentationVisible", flags);
            _destroyInstance = _rendererType?.GetMethod("DestroyInstance", flags);

            if (_registerProvider != null && _rendererType != null)
            {
                try
                {
                    HostedByY4NGZUI = _registerProvider.Invoke(
                        null,
                        new object[] { ArmoryCombatReticleProvider.Instance }) is bool registered
                        && registered;
                }
                catch (Exception ex)
                {
                    Plugin.Log?.LogWarning(
                        $"[BetterArmory] Y4NGZUI reticle registration failed; using standalone renderer: {ex.Message}");
                    HostedByY4NGZUI = false;
                }
            }

            ReportBinding();
        }

        /// <summary>Y4NGZUI absent is the standalone install: one Info. Y4NGZUI loaded with a type or
        /// member missing is a Warning naming it; a clean bind logs nothing.</summary>
        private static void ReportBinding()
        {
            if (!(BepInEx.Bootstrap.Chainloader.PluginInfos != null
                  && BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(Y4ngzUiGuid)))
            {
                if (LogGate.Once("BetterArmory.CombatReticle.absent", LogScope.Session))
                    Plugin.Log?.LogInfo("[BetterArmory.CombatReticle] Y4NGZUI is not installed; the standalone reticle renderer is used.");
                return;
            }

            string missing = null;
            if (_providerType == null)
                missing = Append(missing, "CombatReticleProvider");
            else
            {
                if (_registerProvider == null)
                    missing = Append(missing, "CombatReticleProvider.RegisterProvider");
                if (_unregisterProvider == null)
                    missing = Append(missing, "CombatReticleProvider.UnregisterProvider");
            }

            if (_rendererType == null)
                missing = Append(missing, "CombatReticleHud");
            else
            {
                if (_pulseHit == null)
                    missing = Append(missing, "CombatReticleHud.PulseHit");
                if (_setPresentationVisible == null)
                    missing = Append(missing, "CombatReticleHud.SetPresentationVisible");
                if (_destroyInstance == null)
                    missing = Append(missing, "CombatReticleHud.DestroyInstance");
            }

            if (missing != null && LogGate.Once("BetterArmory.CombatReticle.binding", LogScope.Session))
            {
                Plugin.Log?.LogWarning(
                    $"[BetterArmory.CombatReticle] Y4NGZUI is loaded but {missing} could not be resolved; " +
                    (HostedByY4NGZUI ? "those reticle calls do nothing" : "the standalone reticle renderer is used") +
                    "; check that Y4NGZUI and Better Armory are compatible releases.");
            }
        }

        private static string Append(string list, string name) => list == null ? name : list + ", " + name;

        internal static void CaptureInteractionState(PlayerControllerB player)
        {
            if (!HostedByY4NGZUI)
                CombatReticleHud.CaptureInteractionState(player);
        }

        internal static void UpdateWeaponState(PlayerControllerB player)
        {
            if (!HostedByY4NGZUI)
                CombatReticleHud.UpdateWeaponState(player);
        }

        internal static void PulseHit()
        {
            if (HostedByY4NGZUI)
            {
                Invoke(_pulseHit);
                return;
            }

            CombatReticleHud.PulseHit();
        }

        internal static void SetPresentationVisible(bool visible)
        {
            if (HostedByY4NGZUI)
            {
                Invoke(_setPresentationVisible, visible);
                return;
            }

            CombatReticleHud.SetPresentationVisible(visible);
        }

        internal static void ResetPresentation()
        {
            ArmoryCombatReticleProvider.Instance.Reset();
            if (HostedByY4NGZUI)
                Invoke(_destroyInstance);
            else
                CombatReticleHud.DestroyInstance();
        }

        internal static void Shutdown()
        {
            ResetPresentation();
            if (HostedByY4NGZUI)
                Invoke(_unregisterProvider, ArmoryCombatReticleProvider.Instance);

            HostedByY4NGZUI = false;
            _providerType = null;
            _rendererType = null;
            _registerProvider = null;
            _unregisterProvider = null;
            _pulseHit = null;
            _setPresentationVisible = null;
            _destroyInstance = null;
            _initialized = false;
        }

        internal static void Invoke(MethodInfo method, params object[] arguments)
        {
            if (method == null)
                return;
            try { method.Invoke(null, arguments); }
            catch (Exception ex)
            {
                if (LogGate.Once("BetterArmory.CombatReticle.call:" + method.Name, LogScope.Round))
                {
                    Plugin.Log?.LogWarning(
                        $"[BetterArmory] Y4NGZUI {method.DeclaringType?.Name}.{method.Name} call failed safely: {ex.GetBaseException().Message}");
                    Plugin.Log?.LogDebug(ex.ToString());
                }
            }
        }
    }
}
