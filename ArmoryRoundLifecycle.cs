using System;

namespace BetterArmory
{
    /// <summary>
    /// Better Armory's round moments, the local equivalent of <c>Y4NGZUpgrades.RoundLifecycle</c>
    /// (the plugins share no code). <c>Install</c>, the subscription lists and the round-start
    /// list are in ArmoryRoundLifecycle.Install.cs; verification/RoundHubChecks compiles this file
    /// against stubs.
    /// <list type="bullet">
    /// <item>Round start, once per round: <c>StartOfRound.openingDoorsSequence</c>, which
    /// <c>RoundManager.FinishGeneratingNewLevelClientRpc</c> starts on every peer
    /// (<c>StartOfRound.StartGame</c> never runs on a client). A plain postfix on an iterator
    /// method runs at enumerator creation, i.e. when StartCoroutine is called, with the level
    /// scene loaded.</item>
    /// <item><c>EndOfGame</c>, <c>Disconnected</c>, <c>ShipLeft</c>, <c>ShipReadyToLand</c>,
    /// <c>RunReset</c>, every time the method runs: <c>StartOfRound.EndOfGame</c>,
    /// <c>GameNetworkManager.Disconnect</c>, <c>StartOfRound.ShipLeave</c>,
    /// <c>StartOfRound.SetShipReadyToLand</c>, <c>StartOfRound.ResetShip</c>. Subscribers run in
    /// subscription order, each in its own try/catch.</item>
    /// </list>
    /// </summary>
    internal static partial class ArmoryRoundLifecycle
    {
        private static bool _startedThisRound;

        /// <summary><c>StartOfRound.EndOfGame</c>, every peer, every call.</summary>
        internal static event Action EndOfGame;

        /// <summary><c>GameNetworkManager.Disconnect</c>, every call.</summary>
        internal static event Action Disconnected;

        /// <summary><c>StartOfRound.ShipLeave</c>, every call.</summary>
        internal static event Action ShipLeft;

        /// <summary><c>StartOfRound.SetShipReadyToLand</c>, every call.</summary>
        internal static event Action ShipReadyToLand;

        /// <summary><c>StartOfRound.ResetShip</c>, every call.</summary>
        internal static event Action RunReset;

        /// <summary>The round-start call list, each entry through <see cref="Dispatch"/>.</summary>
        private static partial void StartRound();

        private static void PostOpeningDoorsSequence()
        {
            if (_startedThisRound)
                return;
            _startedThisRound = true;
            StartRound();
        }

        private static void PostEndOfGame()
        {
            _startedThisRound = false;
            Raise(EndOfGame, nameof(EndOfGame));
        }

        private static void PostSetShipReadyToLand()
        {
            _startedThisRound = false;
            Raise(ShipReadyToLand, nameof(ShipReadyToLand));
        }

        private static void PostDisconnect()
        {
            _startedThisRound = false;
            Raise(Disconnected, nameof(Disconnected));
        }

        private static void PostShipLeave()
        {
            Raise(ShipLeft, nameof(ShipLeft));
        }

        private static void PostResetShip()
        {
            Raise(RunReset, nameof(RunReset));
        }

        private static void Dispatch(Action handler, string label)
        {
            try
            {
                handler();
            }
            catch (Exception ex)
            {
                // One misbehaving subscriber must not strand the rest of the round.
                Plugin.Log?.LogError($"[BetterArmory] RoundStarted subscriber {label} threw: {ex}");
            }
        }

        private static void Raise(Action handlers, string moment)
        {
            if (handlers == null)
                return;

            Delegate[] list = handlers.GetInvocationList();
            for (int i = 0; i < list.Length; i++)
            {
                try
                {
                    ((Action)list[i])();
                }
                catch (Exception ex)
                {
                    Plugin.Log?.LogError(
                        $"[BetterArmory] {moment} subscriber {list[i].Method?.DeclaringType?.Name}.{list[i].Method?.Name} threw: {ex}");
                }
            }
        }
    }
}
