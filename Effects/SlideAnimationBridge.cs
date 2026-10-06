using System;
using System.Reflection;
using GameNetcodeStuff;

namespace BetterArmory.Effects
{
    /// <summary>
    /// Read-only bridge to Y4NGZUpgrades' panic-slide / mantle session state (#266).
    ///
    /// <see cref="Y4NGZUpgrades.Weapons.WeaponRecoil"/>'s camera-residue janitor must stand down
    /// while movement owns the camera. Movement stays in Y4NGZUpgrades, so this asks it by name.
    /// When Y4NGZUpgrades is absent no parkour system exists, and "no session is active" is the
    /// correct answer.
    ///
    /// The janitor asks every frame, so the resolved method is bound once into a delegate
    /// (#475): <c>MethodInfo.Invoke</c> allocated an argument array and boxed the result per call.
    ///
    /// This is the declared cross-plugin bridge surface for this read (#267).
    /// </summary>
    internal static class SlideAnimationBridge
    {
        private const string TypeName = "Y4NGZUpgrades.Effects.SlideAnimationBridge";

        private static bool _resolved;
        private static Func<PlayerControllerB, bool> _isActive;

        internal static bool IsActive(PlayerControllerB player)
        {
            if (player == null)
                return false;

            Resolve();
            if (_isActive == null)
                return false;

            try
            {
                return _isActive(player);
            }
            catch
            {
                return false;
            }
        }

        private static void Resolve()
        {
            if (_resolved)
                return;
            _resolved = true;

            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    Type type = assembly.GetType(TypeName, throwOnError: false);
                    if (type == null)
                        continue;

                    MethodInfo isActive = type.GetMethod(
                        "IsActive",
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                        null,
                        new[] { typeof(PlayerControllerB) },
                        null);
                    if (isActive != null && isActive.ReturnType == typeof(bool))
                    {
                        _isActive = (Func<PlayerControllerB, bool>)Delegate.CreateDelegate(
                            typeof(Func<PlayerControllerB, bool>), isActive);
                    }
                    return;
                }
                catch
                {
                }
            }
        }
    }
}
