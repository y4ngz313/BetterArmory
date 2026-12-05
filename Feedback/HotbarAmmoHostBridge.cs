using System;
using System.Reflection;

namespace BetterArmory
{
    /// <summary>
    /// Registers Better Armory's hotbar ammo provider with Y4NGZUI's Immersive hotbar when it is
    /// installed, and binds Y4NGZUI's <c>HotbarAmmoProvider.OwnsAmmoReadout</c> once, which the ammo
    /// counter reads to stand aside. All Y4NGZUI calls are name-only, preserving BetterArmory's
    /// standalone install path.
    /// </summary>
    internal static class HotbarAmmoHostBridge
    {
        private const string ProviderTypeName = "Y4NGZUI.HotbarAmmoProvider, Y4NGZUI";

        private static readonly AmmoReadoutOwnership Ownership = new AmmoReadoutOwnership(message => Plugin.Log?.LogWarning(
            $"[BetterArmory] Y4NGZUI's OwnsAmmoReadout failed; the ammo counter stays drawn: {message}"));

        private static MethodInfo _unregisterProvider;
        private static bool _initialized;

        internal static void Initialize()
        {
            if (_initialized)
                return;
            _initialized = true;

            try
            {
                Type providerType = Type.GetType(ProviderTypeName, throwOnError: false);
                const BindingFlags flags = BindingFlags.Static | BindingFlags.Public;
                MethodInfo register = providerType?.GetMethod("RegisterProvider", flags);
                if (register == null)
                {
                    Plugin.Log?.LogInfo(
                        "[BetterArmory] Y4NGZUI's hotbar ammo feed is not loaded; the hotbar draws no Better Armory ammo bars.");
                    return;
                }

                if (register.Invoke(null, new object[] { ArmoryHotbarAmmoProvider.Instance }) is bool registered
                    && registered)
                {
                    _unregisterProvider = providerType.GetMethod("UnregisterProvider", flags);
                    Ownership.Bind(providerType, "OwnsAmmoReadout");
                    return;
                }

                Plugin.Log?.LogWarning(
                    "[BetterArmory] Y4NGZUI refused the hotbar ammo provider; the hotbar draws no Better Armory ammo bars.");
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning(
                    $"[BetterArmory] Y4NGZUI hotbar ammo registration failed: {ex.GetBaseException().Message}");
            }
        }

        /// <summary>
        /// Whether Y4NGZUI's Immersive hotbar draws the ammo readout in place of the counter. False
        /// without the bound member; a throw answers false and logs one warning per bind.
        /// </summary>
        internal static bool OwnsAmmoReadout() => Ownership.Read();

        internal static void Shutdown()
        {
            CombatReticleHostBridge.Invoke(_unregisterProvider, ArmoryHotbarAmmoProvider.Instance);
            _unregisterProvider = null;
            Ownership.Clear();
            _initialized = false;
        }
    }
}
