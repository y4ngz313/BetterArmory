namespace Y4NGZUpgrades.Weapons.Patches
{
    /// <summary>
    /// Chainsaw lifecycle (#531). Every round boundary stops every saw on every peer: an
    /// interrupted pull counts nothing; round boundaries unstart every saw. The server's broadcast
    /// makes it the truth. A client that drops off mid-rev is caught by the server's per-frame
    /// holder check in <see cref="ChainsawDriver"/>, not here.
    /// </summary>
    internal static class ChainsawPatches
    {
        /// <summary>Round start, dispatched by <c>ArmoryRoundLifecycle</c> on every peer.</summary>
        internal static void OnRoundStarted()
        {
            ChainsawDriver.CancelAll(ChainsawCancelReason.RoundReset);
        }

        /// <summary>Runs on every client (the ship-leave RPC and the automatic leave).</summary>
        internal static void OnShipLeft()
        {
            ChainsawDriver.CancelAll(ChainsawCancelReason.ShipLeave);
        }

        internal static void OnEndOfGame()
        {
            ChainsawDriver.CancelAll(ChainsawCancelReason.RoundReset);
        }

        /// <summary>The session ends: disarm the message latch so the next session re-registers (#536).</summary>
        internal static void OnDisconnected()
        {
            ChainsawNet.Reset();
        }
    }
}
