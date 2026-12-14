using System;
using System.Collections.Generic;
using System.Reflection;
using GameNetcodeStuff;

namespace Y4NGZUpgrades.Weapons
{
    // Passenger 2.0.2 configures this component on every peer, but its
    // local stop request looks for an API name absent from Interactions 1.1.1.
    // Read the actual lock. A component can survive release or refused setup.
    internal static class PassengerPossession
    {
        private static readonly Dictionary<PlayerControllerB, Func<bool>> Locks =
            new Dictionary<PlayerControllerB, Func<bool>>();
        private static MethodInfo _holds;

        internal static MethodInfo FindConfigure(Type type)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            if (type == null || !typeof(UnityEngine.Object).IsAssignableFrom(type))
                return null;
            MethodInfo getter = type.GetProperty("Holds", flags)?.GetGetMethod(true);
            MethodInfo configure = type.GetMethod("Configure", flags);
            if (getter?.ReturnType != typeof(bool) || getter.GetParameters().Length != 0 ||
                configure?.ReturnType != typeof(void) || configure.GetParameters().Length != 2 ||
                configure.GetParameters()[0].ParameterType != typeof(PlayerControllerB))
                return null;
            _holds = getter;
            return configure;
        }

        // Bind only on a possession edge. No component searches, reflection or
        // boxing on the per-player animation tick.
        internal static void AfterConfigure(UnityEngine.Object __instance, PlayerControllerB __0)
        {
            if (__instance == null || __0 == null || _holds == null)
                return;
            try
            {
                var holds = (Func<bool>)_holds.CreateDelegate(typeof(Func<bool>), __instance);
                if (!holds())
                    return;
                Locks[__0] = holds;
                ForeignBodyOwnership.YieldNow(__0, ForeignBodyOwnership.ReasonPossession, "passenger");
            }
            catch (Exception error)
            {
                Plugin.Log?.LogWarning("[BA.BodyOwner] Passenger handoff failed: " + error.Message);
            }
        }

        internal static bool Holds(PlayerControllerB player)
        {
            if (Locks.Count == 0 || !Locks.TryGetValue(player, out Func<bool> holds))
                return false;
            try
            {
                if ((UnityEngine.Object)holds.Target != null && holds())
                    return true;
            }
            catch (Exception error)
            {
                Plugin.Log?.LogWarning("[BA.BodyOwner] Passenger lock read failed: " + error.Message);
            }
            Locks.Remove(player);
            return false;
        }

        internal static void Remove(PlayerControllerB player) => Locks.Remove(player);
        internal static void Clear() => Locks.Clear();
    }
}
