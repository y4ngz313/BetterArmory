using GameNetcodeStuff;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The local player, resolved with Unity's null semantics (#475 L5). <c>?.</c> and <c>??</c>
    /// test the C# reference only, so a destroyed singleton or player object passed straight through
    /// them instead of falling back to the other source.
    /// </summary>
    internal static class LocalPlayerLookup
    {
        internal static PlayerControllerB Resolve()
        {
            GameNetworkManager network = GameNetworkManager.Instance;
            PlayerControllerB local = network != null ? network.localPlayerController : null;
            if (local != null)
                return local;

            StartOfRound round = StartOfRound.Instance;
            return round != null ? round.localPlayerController : null;
        }
    }
}
