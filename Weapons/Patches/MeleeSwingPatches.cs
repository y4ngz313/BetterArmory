namespace Y4NGZUpgrades.Weapons.Patches
{
    /// <summary>
    /// Melee swing lifecycle (#675). Every round boundary drops every pending swing on the server
    /// and starts every peer's own press gate over (<see cref="MeleeSwingDriver.CancelAll"/>). A
    /// disconnect needs nothing here: the message latch is disarmed through
    /// <see cref="Y4NGZWeaponNet.Reset"/>, and the weapons despawn with the session. A late joiner
    /// has nothing to restore either: a swing lives under a second, and the cadence and the
    /// enemy-force carry are the server's alone and reset with the round.
    /// </summary>
    internal static class MeleeSwingPatches
    {
        /// <summary>Round start, dispatched by <c>ArmoryRoundLifecycle</c> on every peer.</summary>
        internal static void OnRoundStarted()
        {
            MeleeSwingDriver.CancelAll(MeleeCancelReason.RoundReset);
        }

        /// <summary>Runs on every client (the ship-leave RPC and the automatic leave).</summary>
        internal static void OnShipLeft()
        {
            MeleeSwingDriver.CancelAll(MeleeCancelReason.ShipLeave);
        }

        internal static void OnEndOfGame()
        {
            MeleeSwingDriver.CancelAll(MeleeCancelReason.RoundReset);
        }
    }
}
