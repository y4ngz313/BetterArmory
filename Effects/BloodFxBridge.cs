using System;
using System.Reflection;
using UnityEngine;

namespace BetterArmory.Effects
{
    /// <summary>
    /// Reflection bridge to Y4NGZBloodFX's creature-blood entry point (#266).
    ///
    /// <c>WeaponCreatureBlood</c> used to call <c>BloodFXCreatureBlood.PlayCreatureBleed</c>
    /// directly, which is a compile-time link to a Y4NGZ plugin this assembly deliberately does not
    /// reference. That call was ALREADY behind a Chainloader presence gate, because Y4NGZBloodFX is
    /// separately installable (Y4NGZCompany#393) — so this changes how the call is made, not when.
    /// The division of labour is unchanged: this side decides which creatures bleed, in what colour,
    /// from which point and how many pellets make one wound; the blood plugin decides how blood
    /// looks and how much of it the world holds.
    ///
    /// This is the declared cross-plugin bridge surface for this read (#267).
    /// </summary>
    internal static class BloodFxBridge
    {
        private const string TypeName = "Y4NGZCompany.Experience.BloodFX.BloodFXCreatureBlood";

        private static bool _resolved;
        private static PropertyInfo _isAvailable;
        private static MethodInfo _playCreatureBleed;

        /// <summary>True when the blood plugin is installed, enabled, and its bundle loaded.</summary>
        internal static bool IsAvailable
        {
            get
            {
                Resolve();
                if (_isAvailable == null || _playCreatureBleed == null)
                    return false;

                try { return (bool)_isAvailable.GetValue(null); }
                catch { return false; }
            }
        }

        /// <summary>Mirrors <c>BloodFXCreatureBlood.PlayCreatureBleed</c>.</summary>
        internal static bool PlayCreatureBleed(
            int victimInstanceId,
            Vector3 point,
            Vector3 travel,
            Color tint,
            int contacts,
            float scale)
        {
            Resolve();
            if (_playCreatureBleed == null)
                return false;

            try
            {
                object result = _playCreatureBleed.Invoke(
                    null,
                    new object[] { victimInstanceId, point, travel, tint, contacts, scale });
                return result is bool drew && drew;
            }
            catch (Exception exception)
            {
                Plugin.Log?.LogWarning($"[BetterArmory] creature-blood bridge threw: {exception.Message}");
                return false;
            }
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

            _isAvailable = type.GetProperty("IsAvailable", BindingFlags.Public | BindingFlags.Static);
            _playCreatureBleed = type.GetMethod(
                "PlayCreatureBleed",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[]
                {
                    typeof(int),
                    typeof(Vector3),
                    typeof(Vector3),
                    typeof(Color),
                    typeof(int),
                    typeof(float)
                },
                null);
        }
    }
}
