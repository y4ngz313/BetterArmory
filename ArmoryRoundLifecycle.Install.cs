using System;
using System.Reflection;
using HarmonyLib;
using Y4NGZUpgrades;
using Y4NGZUpgrades.Weapons;
using Y4NGZUpgrades.Weapons.Patches;

namespace BetterArmory
{
    internal static partial class ArmoryRoundLifecycle
    {
        /// <summary>
        /// Subscribes every round reaction, then hooks each round moment. A moment's subscribers
        /// run in the order they are subscribed below.
        /// Plugin.Awake calls it before PatchAll.
        /// </summary>
        internal static void Install(Harmony harmony)
        {
            EndOfGame += WeaponFirstPersonAnimation.OnEndOfGame;
            EndOfGame += WeaponThirdPersonAnimation.OnEndOfGame;
            EndOfGame += ChainsawPatches.OnEndOfGame;
            EndOfGame += ExtinguisherPatches.OnEndOfGame;
            EndOfGame += GrenadeThrowPatches.OnEndOfGame;
            EndOfGame += MeleeSwingPatches.OnEndOfGame;
            EndOfGame += RocketPatches.OnEndOfGame;
            EndOfGame += GrenadeLauncherPatches.OnEndOfGame;
            EndOfGame += NetGunPatches.OnEndOfGame;
            EndOfGame += RiotShieldBlockPatches.OnEndOfGame;
            EndOfGame += WallMountPatches.OnEndOfGame;
            EndOfGame += WeaponPatches.OnEndOfGame;
            EndOfGame += ArmoryCombatReticlePatch.OnEndOfGame;

            Disconnected += LogGate.ClearRound;
            Disconnected += WeaponFirstPersonAnimation.OnDisconnected;
            Disconnected += WeaponThirdPersonAnimation.OnDisconnected;
            Disconnected += AmmoPickupPatches.OnDisconnected;
            Disconnected += ChainsawPatches.OnDisconnected;
            Disconnected += ExtinguisherPatches.OnDisconnected;
            Disconnected += GrenadeThrowPatches.OnDisconnected;
            Disconnected += RocketPatches.OnDisconnected;
            Disconnected += GrenadeLauncherPatches.OnDisconnected;
            Disconnected += NetGunPatches.OnDisconnected;
            Disconnected += RiotShieldBlockPatches.OnDisconnected;
            Disconnected += WallMountPatches.OnDisconnected;
            Disconnected += WeaponHolderPatches.OnDisconnected;
            Disconnected += WeaponPatches.OnDisconnected;
            Disconnected += ArmoryHostSaveIdentityPatch.OnDisconnected;

            ShipLeft += ChainsawPatches.OnShipLeft;
            ShipLeft += ExtinguisherPatches.OnShipLeft;
            ShipLeft += GrenadeThrowPatches.OnShipLeft;
            ShipLeft += MeleeSwingPatches.OnShipLeft;
            ShipLeft += RocketPatches.OnShipLeft;
            ShipLeft += GrenadeLauncherPatches.OnShipLeft;
            ShipLeft += NetGunPatches.OnShipLeft;
            ShipLeft += RiotShieldBlockPatches.OnShipLeft;
            ShipLeft += WallMountPatches.OnShipLeft;
            ShipLeft += WeaponPatches.OnShipLeft;

            ShipReadyToLand += LogGate.ClearRound;
            ShipReadyToLand += WeaponPatches.OnShipReadyToLand;

            RunReset += ArmoryHostSaveIdentityPatch.OnRunReset;

            Hook(harmony, "RoundStarted", typeof(StartOfRound), "openingDoorsSequence", PostOpeningDoorsSequence);
            Hook(harmony, nameof(EndOfGame), typeof(StartOfRound), "EndOfGame", PostEndOfGame);
            Hook(harmony, nameof(ShipReadyToLand), typeof(StartOfRound), "SetShipReadyToLand", PostSetShipReadyToLand);
            Hook(harmony, nameof(Disconnected), typeof(GameNetworkManager), "Disconnect", PostDisconnect);
            Hook(harmony, nameof(ShipLeft), typeof(StartOfRound), "ShipLeave", PostShipLeave);
            Hook(harmony, nameof(RunReset), typeof(StartOfRound), "ResetShip", PostResetShip);
        }

        /// <summary>
        /// Postfixes <paramref name="postfix"/> on one vanilla method. A moment that cannot be
        /// hooked logs once and leaves every other moment hooked.
        /// </summary>
        private static void Hook(Harmony harmony, string moment, Type type, string methodName, Action postfix)
        {
            try
            {
                MethodInfo original = AccessTools.Method(type, methodName)
                    ?? throw new MissingMethodException(type.Name, methodName);
                harmony.Patch(original, postfix: new HarmonyMethod(postfix.Method));
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogError(
                    $"[BetterArmory.RoundLifecycle] Could not hook {moment} on {type.Name}.{methodName}; " +
                    $"no {moment} reaction runs this session; check that the game still has that method: {ex}");
            }
        }

        private static partial void StartRound()
        {
            // The runner carries the stow janitor, the grenade throw's janitor and every deferred
            // weapon routine, and a destroyed host takes them all with it silently; Plugin's Awake
            // call is otherwise the only unconditional Ensure.
            ArmoryPersistentRunner.Ensure();

            Dispatch(GrenadeThrowPatches.OnRoundStarted, nameof(GrenadeThrowPatches));
            Dispatch(WeaponPatches.OnRoundStarted, nameof(WeaponPatches));
            // RPG-7 rockets left from the last round; removed without a blast.
            Dispatch(RocketPatches.OnRoundStarted, nameof(RocketPatches));
            Dispatch(GrenadeLauncherPatches.OnRoundStarted, nameof(GrenadeLauncherPatches));
            Dispatch(NetGunPatches.OnRoundStarted, nameof(NetGunPatches));
            Dispatch(RiotShieldBlockPatches.OnRoundStarted, nameof(RiotShieldBlockPatches));
            // Chainsaws left revving or mid-pull from the last round; the pull refills nothing.
            Dispatch(ChainsawPatches.OnRoundStarted, nameof(ChainsawPatches));
            // Melee swings pending from the last round; every press gate starts over.
            Dispatch(MeleeSwingPatches.OnRoundStarted, nameof(MeleeSwingPatches));
            Dispatch(ExtinguisherPatches.OnRoundStarted, nameof(ExtinguisherPatches));
            // External weapon state left from the last round; every peer clears its own.
            var hooks = ExternalWeapons.RoundStartHooks;
            for (int i = 0; i < hooks.Count; i++)
            {
                var hook = hooks[i];
                Dispatch(hook.Value, hook.Key);
            }
            Dispatch(ArmoryCombatReticlePatch.OnRoundStarted, nameof(ArmoryCombatReticlePatch));
        }
    }
}
