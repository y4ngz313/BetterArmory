using System;
using Unity.Netcode;
using UnityEngine;
using Y4NGZUpgrades;
using Y4NGZUpgrades.Weapons;

namespace BetterArmory
{
    internal enum ArmoryHostSaveScope
    {
        /// <summary>Hosting or solo: the local save identity is authoritative.</summary>
        UseLocalSave = 0,

        /// <summary>Joined a remote host whose save identity is known.</summary>
        UseHostKey = 1,

        /// <summary>Joined a remote host, identity not yet delivered: persist nothing.</summary>
        Pending = 2
    }

    /// <summary>The named-message pair a host save identity arrived on.</summary>
    internal enum ArmoryHostIdentityChannel
    {
        /// <summary><see cref="ArmoryHostSaveIdentityNet.ReplyMessage"/>.</summary>
        BetterArmory = 0,

        /// <summary><see cref="SaveIdentityNames.HostSaveIdentityMessage"/>, Y4NGZUpgrades'
        /// own reply name, listened to in Standalone only.</summary>
        Upgrades = 1
    }

    /// <summary>
    /// The joined-host save scope for <see cref="ArmorySaveIdentity"/> in
    /// <see cref="ArmorySaveMode.Standalone"/>: a client joined to a remote host keeps its
    /// reserve under <c>HOST#&lt;hostGuid&gt;</c>, never under its own save. Mirrors Y4NGZUpgrades'
    /// <c>HostSaveIdentity</c>, with the same key, so a client's reserve file is the same with and
    /// without Y4NGZUpgrades.
    ///
    /// <b>No local fallback.</b> Unlike Y4NGZUpgrades, a host that never answers leaves the client
    /// Pending for the whole session: an older Better Armory host cannot answer, and falling back to
    /// the client's own save would write a remote session's ammo into it. One warning says so after
    /// <see cref="NoReplyWarningSeconds"/>; a late reply still applies. The request is retried
    /// first after <see cref="RequestRetrySeconds"/>, then at doubling intervals up to
    /// <see cref="RequestRetryMaxSeconds"/>, so a host that never answers is not asked every 1.5 s.
    ///
    /// <b>Two channels.</b> A Standalone client asks on Better Armory's pair and on Y4NGZUpgrades'
    /// pair. The same identity from both is applied once. The channel that set the key also
    /// carries the host's later identity changes (a crew wipe), so a different identity from the
    /// other channel is ignored with one warning.
    ///
    /// This type holds only the state and its decisions, so a console check can drive it through
    /// <see cref="ApplyIdentity"/>, <see cref="Clear"/> and <see cref="Resolve"/> without Netcode
    /// messaging. The named messages, the retry tick and the Harmony hooks are in
    /// <see cref="ArmoryHostSaveIdentityNet"/>.
    /// </summary>
    internal static class ArmoryHostSaveIdentity
    {
        internal const float RequestRetrySeconds = 1.5f;
        internal const float RequestRetryMaxSeconds = 30f;
        internal const float NoReplyWarningSeconds = 12f;

        private static string _hostIdentity;
        private static string _hostSaveKey;
        private static ArmoryHostIdentityChannel _hostIdentityChannel;
        private static bool _conflictLogged;
        private static float _nextRequestAt;

        /// <summary>The interval <see cref="MarkRequestSent"/> starts next; 0 before the first request.</summary>
        private static float _requestInterval;

        /// <summary>When the no-reply warning is due; 0 until the first Pending resolve.</summary>
        private static float _warningAt;
        private static bool _warningLogged;

        internal static string CurrentHostSaveKey => _hostSaveKey;

        /// <summary>
        /// Decides which save scope the local machine persists under right now. Called on every key
        /// resolve and every frame by the retry tick, so it stays cheap and allocation-free.
        /// </summary>
        internal static ArmoryHostSaveScope Resolve(out string key)
        {
            key = null;

            if (!IsJoinedRemoteClient())
            {
                // Self-heal for a missed Disconnect: the scope switches back to the local save and
                // the no-reply timer starts over for the next lobby.
                if (_hostSaveKey != null || _hostIdentity != null || _warningAt > 0f || _warningLogged)
                {
                    Clear("no longer joined to a remote host");
                    // An unkeyed buffer collected on a remote host must never fold into this client's own save.
                    AmmoReserve.ResetSession();
                }
                return ArmoryHostSaveScope.UseLocalSave;
            }

            if (_hostSaveKey != null)
            {
                key = _hostSaveKey;
                return ArmoryHostSaveScope.UseHostKey;
            }

            float now = Time.unscaledTime;
            if (_warningAt <= 0f)
                _warningAt = now + NoReplyWarningSeconds;

            if (!_warningLogged && now >= _warningAt)
            {
                _warningLogged = true;
                Plugin.Log?.LogWarning(
                    "[BetterArmory] The host has not sent its save identity; reserve ammo collected in " +
                    "this session will not be saved (the host may run an older Better Armory).");
            }

            return ArmoryHostSaveScope.Pending;
        }

        /// <summary>
        /// Applies the host's save identity (a bare "N" GUID) delivered on
        /// <paramref name="channel"/>. Returns false, changing nothing, for a malformed identity,
        /// the one already applied, or a different identity from the channel that did not set the
        /// key. A new key re-points the reserve, which folds anything collected while Pending into it.
        /// </summary>
        internal static bool ApplyIdentity(string identity, ArmoryHostIdentityChannel channel)
        {
            identity = identity?.Trim();
            if (!IsValidIdentity(identity)
                || string.Equals(_hostIdentity, identity, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (_hostIdentity != null && channel != _hostIdentityChannel)
            {
                if (!_conflictLogged)
                {
                    _conflictLogged = true;
                    Plugin.Log?.LogWarning(
                        $"[BetterArmory] Ignoring host save identity {identity} on {ChannelName(channel)}: " +
                        $"it conflicts with {_hostIdentity} from {ChannelName(_hostIdentityChannel)}.");
                }
                return false;
            }

            if (_hostIdentity != null)
            {
                // The host wiped and recreated its file mid-lobby. Every reserve write is immediate,
                // so nothing needs flushing; the old host reserve stays on disk for a later rejoin.
                Plugin.Log?.LogInfo(
                    $"[BetterArmory] Joined-host save identity changed {_hostIdentity} -> {identity}; " +
                    "re-pointing the reserve (the previous host reserve stays on disk).");
            }

            _hostIdentity = identity;
            _hostSaveKey = SaveIdentityNames.HostKeyPrefix + identity;
            _hostIdentityChannel = channel;
            Plugin.Log?.LogInfo(
                $"[BetterArmory] Joined-host save identity={identity}, reserve key={_hostSaveKey}");
            RepointReserve();
            return true;
        }

        /// <summary>
        /// Forgets the host identity and the retry and warning timers. Re-points the reserve when a
        /// host key was in use, so the next read leaves the host's reserve.
        /// </summary>
        internal static void Clear(string reason = "disconnected")
        {
            bool hadKey = _hostSaveKey != null;
            if (hadKey)
            {
                Plugin.Log?.LogInfo(
                    $"[BetterArmory] Releasing joined-host reserve key {_hostSaveKey} ({reason}).");
            }

            _hostIdentity = null;
            _hostSaveKey = null;
            _hostIdentityChannel = ArmoryHostIdentityChannel.BetterArmory;
            _conflictLogged = false;
            _nextRequestAt = 0f;
            _requestInterval = 0f;
            _warningAt = 0f;
            _warningLogged = false;

            if (hadKey)
                RepointReserve();
        }

        /// <summary>Whether the retry interval since the last request has passed.</summary>
        internal static bool IsRequestDue()
        {
            return Time.unscaledTime >= _nextRequestAt;
        }

        /// <summary>
        /// Starts the next retry interval; call after each request sent. The first is
        /// <see cref="RequestRetrySeconds"/>, each next one doubles, capped at
        /// <see cref="RequestRetryMaxSeconds"/>; <see cref="Clear"/> starts over.
        /// </summary>
        internal static void MarkRequestSent()
        {
            float interval = _requestInterval > 0f ? _requestInterval : RequestRetrySeconds;
            _nextRequestAt = Time.unscaledTime + interval;
            _requestInterval = Math.Min(interval * 2f, RequestRetryMaxSeconds);
        }

        internal static bool IsJoinedRemoteClient()
        {
            NetworkManager network = NetworkManager.Singleton;
            return network != null
                   && network.IsListening
                   && network.IsClient
                   && !network.IsServer;
        }

        internal static bool IsValidIdentity(string identity)
        {
            return !string.IsNullOrEmpty(identity) && Guid.TryParseExact(identity, "N", out _);
        }

        /// <summary>The identity after the last '#' of a save key, when it is a valid "N" GUID.</summary>
        internal static bool TryExtractIdentity(string key, out string identity)
        {
            identity = null;
            if (string.IsNullOrWhiteSpace(key))
                return false;

            int separator = key.LastIndexOf('#');
            if (separator <= 0 || separator + 1 >= key.Length)
                return false;

            string candidate = key.Substring(separator + 1);
            if (!IsValidIdentity(candidate))
                return false;

            identity = candidate;
            return true;
        }

        private static string ChannelName(ArmoryHostIdentityChannel channel)
        {
            return channel == ArmoryHostIdentityChannel.Upgrades
                ? SaveIdentityNames.HostSaveIdentityMessage
                : ArmoryHostSaveIdentityNet.ReplyMessage;
        }

        private static void RepointReserve()
        {
            try
            {
                AmmoReserve.Repoint();
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[BetterArmory] ammo-reserve re-point failed: {e.Message}");
            }
        }
    }
}
