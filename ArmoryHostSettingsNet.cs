using System;
using BepInEx.Configuration;
using GameNetcodeStuff;
using HarmonyLib;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using Y4NGZUpgrades;
using Y4NGZUpgrades.Weapons;

namespace BetterArmory
{
    /// <summary>
    /// Carries the host's Better Armory gameplay settings to every client in a lobby, so every
    /// player plays with the host's values. Values reach memory only through
    /// <see cref="ArmoryHostSettings"/>; no ConfigEntry is written. The client's wait and its timing
    /// are decided by <see cref="ArmoryHostSettingsClient"/>, the host's watch for clients that never
    /// ask by <see cref="ArmoryHostSettingsAudit"/>; this class owns the messages, the handler
    /// registration and the logging.
    ///
    /// <b>Client.</b> Registers the snapshot handler, holds the shop and the save's reserve
    /// (<see cref="ArmoryContentConfig.WaitingForHostSettings"/>) and asks the host, again every
    /// 1.5 s until a snapshot arrives. A host that has not answered after 12 s runs an older Better
    /// Armory, so the client plays on its own settings; a snapshot that arrives later still wins.
    ///
    /// <b>Host.</b> Answers a client's request with the values it plays with, at most once a second
    /// per client, and never waits. A client that has not asked 60 s after it connected is logged once.
    ///
    /// <b>Leaving and session start.</b> <see cref="Reset"/> runs first in the Disconnect and the
    /// StartOfRound.Awake postfixes (<see cref="ArmoryHostSaveIdentityPatch"/>), so a new lobby
    /// starts on this player's own settings with no wait even when the last Disconnect was missed.
    ///
    /// Netcode drops a named message that has no handler, so an older peer ignores both messages.
    /// Wire: <c>int length</c>, then the bytes of <see cref="ArmoryHostSettings.Encode"/>.
    /// </summary>
    internal static class ArmoryHostSettingsNet
    {
        internal const string RequestMessage = "BetterArmory_HostSettings_Request_v1";
        internal const string SnapshotMessage = "BetterArmory_HostSettings_Snapshot_v1";

        private static readonly NamedMessageLatch Latch = new NamedMessageLatch();

        private static readonly ArmoryHostSettingsClient Client =
            new ArmoryHostSettingsClient(() => Time.unscaledTime, SendRequest, FallBack);

        private static readonly ArmoryHostSettingsAudit Audit =
            new ArmoryHostSettingsAudit(() => Time.unscaledTime, NetworkManager.ServerClientId, ReportSilentClient);

        // The connect callbacks live on the NetworkManager, which outlives the messaging manager the
        // latch tracks.
        private static NetworkManager _callbackManager;
        // Host live-config sync (BetterArmory#11): when the host edits Better Armory settings in-game
        // (e.g. LethalConfig) mid-lobby, re-apply catalogs and push the updated snapshot to clients
        // after a short debounce so slider drags do not spam the wire.
        private static ConfigFile _watchedHostConfig;
        private static bool _hostConfigDirty;
        private static float _hostConfigApplyAt;
        private const float HostConfigDebounceSeconds = 0.15f;

        /// <summary>
        /// Registers this peer's handler once per messaging manager, that is once per lobby. Every
        /// lobby starts on this player's own settings; a client then waits for the host's. Cheap
        /// once registered, because the per-frame tick calls it.
        /// </summary>
        internal static void RegisterHandlers()
        {
            NetworkManager network = NetworkManager.Singleton;
            if (network == null)
                return;

            CustomMessagingManager messages = network.CustomMessagingManager;
            if (messages == null || !Latch.TryArm(messages, network.ShutdownInProgress))
                return;

            bool server = network.IsServer;
            try
            {
                if (server)
                    messages.RegisterNamedMessageHandler(RequestMessage, OnRequest);
                else
                    messages.RegisterNamedMessageHandler(SnapshotMessage, OnSnapshot);
            }
            catch (Exception e)
            {
                Latch.Disarm();
                Plugin.Log?.LogWarning($"[BetterArmory] Host settings handler registration failed: {e.Message}");
                return;
            }

            Plugin.Log?.LogInfo(server
                ? "[BetterArmory] Hosting: this lobby plays with this player's Better Armory settings."
                : "[BetterArmory] Joined a lobby: waiting for the host's Better Armory settings.");

            try
            {
                // A missed Disconnect must not carry one lobby's host values, wait or watch into the next.
                ArmoryHostSettings.LobbyClient = !server;
                Audit.Clear();
                ArmoryHostSettings.UseOwnSettings();
                Client.StartLobby(server);
                if (server)
                    WatchClients(network);
                else
                    UnwatchClients();
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[BetterArmory] Starting the lobby's Better Armory settings failed: {e.Message}");
            }
            PublishWait();
        }

        /// <summary>
        /// Per frame: registers on a new lobby, resends the request while waiting, ends a wait the
        /// host never answered, and reports clients that never asked. Nothing else once settled.
        /// </summary>
        internal static void Tick()
        {
            RegisterHandlers();
            if (Client.Waiting)
            {
                try
                {
                    Client.Tick();
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning($"[BetterArmory] Host settings wait failed: {e.Message}");
                }
                PublishWait();
            }

            if (_hostConfigDirty && Time.unscaledTime >= _hostConfigApplyAt)
                FlushHostConfigChange();

            if (Audit.PendingCount == 0)
                return;

            try
            {
                Audit.Tick();
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[BetterArmory] Host settings audit failed: {e.Message}");
            }
        }

        /// <summary>
        /// The lobby was left, or a new session's StartOfRound woke: forget the registration, the
        /// wait and the watch, back to this player's own settings. The next registration arms once
        /// and, on a host, watches its clients again. Called first by the Disconnect and
        /// StartOfRound.Awake postfixes, so it never throws.
        /// </summary>
        internal static void Reset()
        {
            Latch.Disarm();
            ArmoryHostSettings.LobbyClient = false;
            Client.Leave();
            PublishWait();
            Audit.Clear();
            try
            {
                ArmoryHostSettings.UseOwnSettings();
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[BetterArmory] Returning to this player's Better Armory settings failed: {e.Message}");
            }

            try
            {
                UnwatchClients();
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[BetterArmory] Host settings audit unsubscribe failed: {e.Message}");
            }
        }

        private static void PublishWait()
        {
            ArmoryContentConfig.WaitingForHostSettings = Client.Waiting;
        }

        // ArmoryHostSettingsClient decides when; this only checks the network and sends.
        private static void SendRequest()
        {
            NetworkManager network = NetworkManager.Singleton;
            if (network == null || network.IsServer || !network.IsConnectedClient)
                return;

            CustomMessagingManager messages = network.CustomMessagingManager;
            if (messages == null)
                return;

            try
            {
                using var writer = new FastBufferWriter(0, Allocator.Temp);
                messages.SendNamedMessage(
                    RequestMessage, NetworkManager.ServerClientId, writer,
                    NetworkDelivery.ReliableFragmentedSequenced);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[BetterArmory] Host settings request failed: {e.Message}");
            }
        }

        private static void OnRequest(ulong senderId, FastBufferReader reader)
        {
            NetworkManager network = NetworkManager.Singleton;
            if (network == null || !network.IsServer || network.ShutdownInProgress)
                return;

            CustomMessagingManager messages = network.CustomMessagingManager;
            if (messages == null)
                return;

            try
            {
                if (!Audit.TryAnswer(senderId))
                    return;

                byte[] bytes = ArmoryHostSettings.Encode();
                if (bytes.Length > ArmoryHostSettings.MaxSnapshotBytes)
                {
                    Plugin.Log?.LogWarning(
                        $"[BetterArmory] This host's Better Armory settings encode to {bytes.Length} bytes, over the "
                        + $"{ArmoryHostSettings.MaxSnapshotBytes}-byte limit; client {senderId} plays with its own settings.");
                    return;
                }

                using var writer = new FastBufferWriter(sizeof(int) + bytes.Length, Allocator.Temp);
                writer.WriteValueSafe(bytes.Length);
                writer.WriteBytesSafe(bytes, bytes.Length);
                messages.SendNamedMessage(
                    SnapshotMessage, senderId, writer, NetworkDelivery.ReliableFragmentedSequenced);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[BetterArmory] Sending the host's Better Armory settings failed: {e.Message}");
            }
        }

        private static void OnSnapshot(ulong senderId, FastBufferReader reader)
        {
            NetworkManager network = NetworkManager.Singleton;
            if (network == null || network.IsServer || network.ShutdownInProgress
                || senderId != NetworkManager.ServerClientId)
            {
                return;
            }

            try
            {
                int revision = ArmoryHostSettings.Revision;
                if (!TryReadPayload(reader, out byte[] data, out string problem)
                    || !ArmoryHostSettings.TryApplySnapshot(data, out problem))
                {
                    Client.SnapshotUnreadable($"the host's Better Armory settings could not be read ({problem})");
                }
                else
                {
                    Client.SnapshotArrived();
                    // A resent request brings the same settings again; only a real change is logged.
                    if (ArmoryHostSettings.Revision != revision)
                    {
                        Plugin.Log?.LogInfo(
                            "[BetterArmory] Using the host's Better Armory settings in this lobby "
                            + $"({ArmoryHostSettings.SnapshotKeyCount} keys, {ArmoryHostSettings.SnapshotSkippedCount} skipped).");
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[BetterArmory] Applying the host's Better Armory settings failed: {e.Message}");
            }
            PublishWait();
        }

        private static bool TryReadPayload(FastBufferReader reader, out byte[] data, out string problem)
        {
            data = null;
            problem = null;
            try
            {
                reader.ReadValueSafe(out int length);
                if (length <= 0 || length > ArmoryHostSettings.MaxSnapshotBytes
                    || length > reader.Length - reader.Position)
                {
                    problem = $"the message declares {length} bytes";
                    return false;
                }

                data = new byte[length];
                reader.ReadBytesSafe(ref data, length);
                return true;
            }
            catch (Exception e)
            {
                problem = e.Message;
                return false;
            }
        }

        private static void FallBack(string reason)
        {
            Plugin.Log?.LogWarning($"[BetterArmory] This lobby plays with this player's own Better Armory settings: {reason}.");
            HUDManager hud = HUDManager.Instance;
            if (hud != null)
                hud.DisplayTip("BETTER ARMORY", "The host's settings did not arrive; yours apply in this lobby.", isWarning: true);
        }

        private static void ReportSilentClient(ulong clientId)
        {
            Plugin.Log?.LogWarning(
                $"[BetterArmory] {PlayerName(clientId)} (client {clientId}) has not asked for this host's Better Armory "
                + $"settings {ArmoryHostSettingsAudit.NoRequestGraceSeconds:0} s after joining; it probably runs an older "
                + "Better Armory and plays with its own settings.");
        }

        private static string PlayerName(ulong clientId)
        {
            StartOfRound round = StartOfRound.Instance;
            PlayerControllerB[] players = round != null ? round.allPlayerScripts : null;
            if (players == null)
                return "A player";

            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB player = players[i];
                if (player != null && player.actualClientId == clientId && !string.IsNullOrEmpty(player.playerUsername))
                    return player.playerUsername;
            }
            return "A player";
        }

        private static void WatchClients(NetworkManager network)
        {
            UnwatchClients();
            network.OnClientConnectedCallback += OnClientConnected;
            network.OnClientDisconnectCallback += OnClientDisconnected;
            _callbackManager = network;

            ConfigFile hostConfig = Plugin.Instance != null ? Plugin.Instance.Config : null;
            if (hostConfig != null)
            {
                hostConfig.SettingChanged += OnHostConfigChanged;
                _watchedHostConfig = hostConfig;
            }
        }

        private static void UnwatchClients()
        {
            if (_watchedHostConfig != null)
            {
                _watchedHostConfig.SettingChanged -= OnHostConfigChanged;
                _watchedHostConfig = null;
            }
            _hostConfigDirty = false;
            _hostConfigApplyAt = 0f;

            if (_callbackManager == null)
                return;

            _callbackManager.OnClientConnectedCallback -= OnClientConnected;
            _callbackManager.OnClientDisconnectCallback -= OnClientDisconnected;
            _callbackManager = null;
        }

        private static void OnHostConfigChanged(object sender, SettingChangedEventArgs e)
        {
            NetworkManager network = NetworkManager.Singleton;
            if (network == null || !network.IsServer || network.ShutdownInProgress)
                return;

            _hostConfigDirty = true;
            _hostConfigApplyAt = Time.unscaledTime + HostConfigDebounceSeconds;
        }

        private static void FlushHostConfigChange()
        {
            _hostConfigDirty = false;
            NetworkManager network = NetworkManager.Singleton;
            if (network == null || !network.IsServer || network.ShutdownInProgress)
                return;

            try
            {
                ArmoryHostSettings.UseOwnSettings();
                byte[] bytes = ArmoryHostSettings.Encode();
                if (bytes.Length > ArmoryHostSettings.MaxSnapshotBytes)
                    return;

                CustomMessagingManager messages = network.CustomMessagingManager;
                if (messages != null)
                {
                    foreach (ulong clientId in network.ConnectedClientsIds)
                    {
                        if (clientId == network.LocalClientId)
                            continue;
                        using var writer = new FastBufferWriter(sizeof(int) + bytes.Length, Allocator.Temp);
                        writer.WriteValueSafe(bytes.Length);
                        writer.WriteBytesSafe(bytes, bytes.Length);
                        messages.SendNamedMessage(
                            SnapshotMessage, clientId, writer, NetworkDelivery.ReliableFragmentedSequenced);
                    }
                }
                Plugin.Log?.LogInfo("[BetterArmory] Re-applied host settings after in-game config edit and synced connected clients.");
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[BetterArmory] Live host settings refresh failed: {ex.Message}");
            }
        }

        private static void OnClientConnected(ulong clientId)
        {
            try
            {
                NetworkManager network = NetworkManager.Singleton;
                if (network != null && network.IsServer && !network.ShutdownInProgress)
                    Audit.ClientConnected(clientId);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[BetterArmory] Host settings audit (connect) failed: {e.Message}");
            }
        }

        private static void OnClientDisconnected(ulong clientId)
        {
            try
            {
                Audit.ClientDisconnected(clientId);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[BetterArmory] Host settings audit (disconnect) failed: {e.Message}");
            }
        }
    }

    [HarmonyPatch]
    internal static class ArmoryHostSettingsPatch
    {
        /// <summary>
        /// Runs on every peer: the host registers its responder before any client can join, and a
        /// client registers, starts waiting and sends its first request.
        /// </summary>
        [HarmonyPatch(typeof(PlayerControllerB), "ConnectClientToPlayerObject")]
        [HarmonyPostfix]
        private static void AfterConnectClientToPlayerObject()
        {
            try
            {
                ArmoryHostSettingsNet.RegisterHandlers();
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"[BetterArmory] Host settings AfterConnectClientToPlayerObject: {e}");
            }
        }

        [HarmonyPatch(typeof(StartOfRound), "Update")]
        [HarmonyPostfix]
        private static void AfterStartOfRoundUpdate()
        {
            ArmoryHostSettingsNet.Tick();
        }
    }
}
