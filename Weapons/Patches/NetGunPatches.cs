namespace Y4NGZUpgrades.Weapons.Patches
{
    /// <summary>Net Gun round and disconnect lifecycle cleanup.</summary>
    internal static class NetGunPatches
    {
        internal static void OnRoundStarted()
        {
            NetProjectile.DestroyAllActive();
            NetWrapVisual.ClearAll();
        }

        internal static void OnShipLeft()
        {
            NetProjectile.DestroyAllActive();
            NetWrapVisual.ClearAll();
        }

        internal static void OnEndOfGame()
        {
            NetProjectile.DestroyAllActive();
            NetWrapVisual.ClearAll();
        }

        internal static void OnDisconnected()
        {
            NetGunNet.Reset();
            NetProjectile.ResetSession();
            NetWrapVisual.ClearAll();
        }
    }
}
