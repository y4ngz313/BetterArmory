using System;
using System.Reflection;

namespace BetterArmory.Interactive
{
    /// <summary>
    /// The plugins ship separately: prefer silent stow, but keep throwing with an older
    /// Y4NGZUpgrades that exposes only the five-argument token API (#608).
    /// </summary>
    internal static class HeldItemStowSeam
    {
        internal const string BeginStowTokenName = "BeginStowToken";

        // Reuse the bool boxes so the silent option adds no per-throw allocation (#608).
        private static readonly object True = true;
        private static readonly object False = false;

        internal static MethodInfo FindBeginStowToken(Type api, Type playerType, out bool acceptsSilent)
        {
            acceptsSilent = false;
            if (api == null || playerType == null)
                return null;

            MethodInfo method = api.GetMethod(
                BeginStowTokenName,
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { playerType, typeof(string), typeof(float), typeof(bool), typeof(bool), typeof(bool) },
                null);
            if (method != null)
            {
                acceptsSilent = true;
                return method;
            }

            return api.GetMethod(
                BeginStowTokenName,
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { playerType, typeof(string), typeof(float), typeof(bool), typeof(bool) },
                null);
        }

        internal static object[] BeginStowTokenArguments(
            bool acceptsSilent,
            object player,
            string reason,
            float safetyTimeoutSeconds,
            bool disableItemActions,
            bool force,
            bool silent)
        {
            object[] arguments = new object[acceptsSilent ? 6 : 5];
            arguments[0] = player;
            arguments[1] = reason;
            arguments[2] = safetyTimeoutSeconds;
            arguments[3] = disableItemActions ? True : False;
            arguments[4] = force ? True : False;
            if (acceptsSilent)
                arguments[5] = silent ? True : False;
            return arguments;
        }
    }
}
