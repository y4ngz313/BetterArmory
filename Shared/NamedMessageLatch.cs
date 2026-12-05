namespace Y4NGZUpgrades
{
    /// <summary>
    /// Registration latch for Netcode named-message handlers.
    ///
    /// Handlers live on <c>NetworkManager.Singleton.CustomMessagingManager</c>. Netcode builds a
    /// new instance on every StartHost/StartClient and drops the old one in ShutdownInternal, which
    /// runs at the end of the frame in which GameNetworkManager.Disconnect returned (up to 5 s later
    /// on a host that still has clients). A bare "registered" bool therefore goes stale across
    /// lobbies: a per-frame caller re-arms it on the dying instance after the Disconnect postfix
    /// cleared it, and the next lobby never registers. Keying on the NetworkManager does not help
    /// either, because that object is a DontDestroyOnLoad singleton that survives the shutdown.
    ///
    /// This latch is keyed on the messaging-manager instance itself and refuses to arm while a
    /// shutdown is pending. One static instance per owning type:
    /// <code>
    /// NetworkManager network = NetworkManager.Singleton;
    /// CustomMessagingManager messages = network?.CustomMessagingManager;
    /// if (messages == null || !Latch.TryArm(messages, network.ShutdownInProgress)) return;
    /// try { messages.RegisterNamedMessageHandler(...); }
    /// catch (Exception ex) { Latch.Disarm(); ... }
    /// </code>
    /// The Disconnect postfix calls <see cref="Disarm"/>. No UnregisterNamedMessageHandler is
    /// needed: the old manager is discarded with its handlers.
    ///
    /// Netcode-free on purpose: verification/NamedMessageLatchChecks compiles this file directly.
    /// Compiled into Y4NGZUpgrades and Better Armory from src/Shared; PortalGun uses Better Armory's.
    /// </summary>
    internal sealed class NamedMessageLatch
    {
        private object _registeredOn;

        /// <summary>True when handlers were registered on the last armed instance and not disarmed since.</summary>
        internal bool IsArmed => _registeredOn != null;

        /// <summary>
        /// Returns true when the caller must register its handlers on <paramref name="messaging"/>
        /// now, and records that it did. False when there is nothing to register on, a shutdown is
        /// pending, or the handlers are already on this instance.
        /// </summary>
        internal bool TryArm(object messaging, bool shutdownInProgress)
        {
            if (messaging == null || shutdownInProgress)
                return false;
            if (ReferenceEquals(_registeredOn, messaging))
                return false;

            _registeredOn = messaging;
            return true;
        }

        /// <summary>Forgets the registered instance; the next <see cref="TryArm"/> registers again.</summary>
        internal void Disarm()
        {
            _registeredOn = null;
        }
    }
}
