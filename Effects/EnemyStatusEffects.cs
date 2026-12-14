using System;
using System.Reflection;
using GameNetcodeStuff;
using Y4NGZUpgrades;

namespace BetterArmory.Effects
{
    /// <summary>
    /// Bridge to Y4NGZUpgrades' burning status effect (#266).
    ///
    /// <b>Why this is a bridge and not a copy.</b> The other two flamethrower Effects dependencies
    /// (<see cref="VanillaCloneStaging"/>, <see cref="VanillaEnemyPrefabs"/>) are stateless
    /// utilities, so they were copied. Burning is not: it registers the named network message
    /// <c>Y4NGZ_Status_BurnStart</c>, keeps a live per-enemy effect registry, and drags in
    /// BurningEnemyEffect / VanillaBurnRigAssets / BurningFireLightBudget. The old Upgrades-side
    /// burning config surface is no longer bound; Better Armory passes its authored burn values
    /// explicitly. Copying it would register the
    /// SAME named message from two assemblies — Netcode keys handlers by name, so the second
    /// registration silently displaces the first — and would let one enemy carry two independent
    /// burn effects at once, double-ticking damage and stacking two fire rigs.
    ///
    /// Y4NGZUpgrades temporarily keeps the shared network handler for third-party flamethrower
    /// compatibility. This calls into it by name; when Y4NGZUpgrades is absent
    /// the flamethrower simply does not apply burning, which is the correct degraded behaviour for
    /// a standalone Better Armory install.
    ///
    /// This is the declared cross-plugin bridge surface for this call (#267).
    /// </summary>
    internal static class EnemyStatusEffects
    {
        private const string TypeName = "Y4NGZUpgrades.Effects.EnemyStatusEffects";

        private static bool _resolved;
        private static MethodInfo _applyBurning;

        internal static void ApplyBurning(
            EnemyAI enemy,
            PlayerControllerB sourcePlayer,
            float duration,
            int damagePerTick,
            float tickInterval)
        {
            if (enemy == null)
                return;

            Resolve();
            if (_applyBurning == null)
            {
                if (LogGate.Once("BetterArmory.EnemyStatusEffects.standalone", LogScope.Session))
                {
                    if (UpgradesBridge.IsUpgradesPresent)
                    {
                        Plugin.Log?.LogWarning(
                            "[BetterArmory] Y4NGZUpgrades' EnemyStatusEffects.ApplyBurning could not be " +
                            "resolved; falling back to Better Armory's standalone enemy burn.");
                    }
                    else
                    {
                        Plugin.Log?.LogInfo(
                            "[BetterArmory.EnemyStatusEffects] Y4NGZUpgrades is not installed; using " +
                            "Better Armory's standalone enemy burn visual and burn-over-time damage.");
                    }
                }

                StandaloneBurnNet.HostApplyBurning(enemy, sourcePlayer, duration, damagePerTick, tickInterval);
                return;
            }

            try
            {
                _applyBurning.Invoke(
                    null,
                    new object[] { enemy, sourcePlayer, duration, damagePerTick, tickInterval });
            }
            catch (Exception exception)
            {
                if (LogGate.Once("BetterArmory.EnemyStatusEffects.call", LogScope.Round))
                {
                    Plugin.Log?.LogWarning(
                        $"[BetterArmory] ApplyBurning bridge threw: {exception.GetBaseException().Message}");
                    Plugin.Log?.LogDebug(exception.ToString());
                }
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

            _applyBurning = type.GetMethod(
                "ApplyBurning",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[]
                {
                    typeof(EnemyAI),
                    typeof(PlayerControllerB),
                    typeof(float),
                    typeof(int),
                    typeof(float)
                },
                null);
        }
    }
}
