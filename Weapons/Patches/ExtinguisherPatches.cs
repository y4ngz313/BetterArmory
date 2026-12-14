namespace Y4NGZUpgrades.Weapons.Patches
{
    /// <summary>
    /// Extinguisher lifecycle (#675). Every boundary runs <see cref="ResetSession"/> on every peer:
    /// round start (dispatched by <c>ArmoryRoundLifecycle</c>), ship leave, end of game and
    /// disconnect. Every spray stops (<see cref="ExtinguisherStreamDriver.CancelAll"/>, charge kept),
    /// the slow puts back any speed it still holds and forgets every slow, the host's douse forgets
    /// everyone, and the blind (#675, W7-X2) forgets every victim on the host, ends this peer's own
    /// blind and destroys its veil; a disconnect also disarms the weapon, Slow and Blind message
    /// latches so the next session re-registers. A late joiner has nothing to restore: it owns no
    /// enemy until vanilla hands it one, and the host then sends that enemy's slow on its next frame;
    /// it starts with no blind, and the host's next sweep that hits it sends one.
    /// </summary>
    internal static class ExtinguisherPatches
    {
        /// <summary>Round start, dispatched by <c>ArmoryRoundLifecycle</c> on every peer.</summary>
        internal static void OnRoundStarted()
        {
            ResetSession(disconnect: false);
        }

        /// <summary>Runs on every client (the ship-leave RPC and the automatic leave).</summary>
        internal static void OnShipLeft()
        {
            ResetSession(disconnect: false);
        }

        internal static void OnEndOfGame()
        {
            ResetSession(disconnect: false);
        }

        internal static void OnDisconnected()
        {
            ResetSession(disconnect: true);
        }

        /// <summary>
        /// The one reset every Extinguisher boundary runs, idempotent so overlapping boundaries
        /// (ship leave, then end of game) are harmless. Every Extinguisher system that holds state
        /// across a boundary resets in this one method, so all four hooks stay in step.
        /// </summary>
        private static void ResetSession(bool disconnect)
        {
            // Every hold and cloud stops at once and the host stops every spray; the charge stays.
            ExtinguisherStreamDriver.CancelAll(disconnect ? ExtinguisherStopReason.Disconnect : ExtinguisherStopReason.RoundReset);
            ExtinguisherSlow.ResetAll();
            ExtinguisherMonsterBlind.ResetAll();
            ExtinguisherDouse.Clear();
            ExtinguisherBlind.ResetAll();
            ExtinguisherLingeringClouds.ClearAll();
            if (disconnect)
            {
                ExtinguisherNet.Reset();
                ExtinguisherSlowNet.Reset();
                ExtinguisherBlindNet.Reset();
                ExtinguisherMonsterBlindNet.Reset();
            }
        }
    }
}
