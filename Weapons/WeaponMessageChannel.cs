using System;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The plumbing a weapon's named-message class shares, one instance per class: its registration
    /// latch (<see cref="NamedMessageLatch"/>), the written-payload size guard, the server-only
    /// sender gate and the malformed-message line, each with its own limit, never reset. Message
    /// names, handlers, payloads, deliveries and authority tests stay in the class.
    /// </summary>
    internal sealed class WeaponMessageChannel
    {
        private readonly NamedMessageLatch _latch = new NamedMessageLatch();
        private readonly string _logKey;
        private readonly string _logPrefix;
        private readonly string _malformedFormat;

        private float _nextSenderRejectionLog;
        private float _nextMalformedLog;
        private bool _sizeMismatchLogged;

        /// <param name="logKey">The <see cref="LogGate"/> key root of this class's lines.</param>
        /// <param name="logPrefix">Every line's tag, with its trailing space.</param>
        /// <param name="malformedFormat">The malformed line's phrase, the message noun as <c>{0}</c>.</param>
        internal WeaponMessageChannel(string logKey, string logPrefix, string malformedFormat)
        {
            _logKey = logKey;
            _logPrefix = logPrefix;
            _malformedFormat = malformedFormat;
        }

        /// <summary>
        /// Idempotent: arms the latch on <paramref name="messaging"/> once per messaging manager and
        /// runs <paramref name="bind"/>, which registers the handlers and writes the receipt. A throw
        /// disarms the latch, so a later hook registers again, and writes <paramref name="failedLine"/>
        /// with the exception's message once per round.
        /// </summary>
        internal void Register(CustomMessagingManager messaging, string failedLine, Action<CustomMessagingManager> bind)
        {
            if (messaging == null || !_latch.TryArm(messaging, NetworkManager.Singleton?.ShutdownInProgress ?? true))
                return;

            try
            {
                bind(messaging);
            }
            catch (Exception e)
            {
                _latch.Disarm();
                if (LogGate.Once(_logKey + ".register", LogScope.Round))
                    Plugin.Log?.LogWarning(_logPrefix + failedLine + e.Message);
            }
        }

        /// <summary>Disconnect: disarm the latch so the next session re-registers.</summary>
        internal void Reset() => _latch.Disarm();

        /// <summary>
        /// The written payload is <paramref name="expectedBytes"/> long. A mismatch means the writer
        /// and a reader no longer agree on the layout, so the message is not sent at all rather than
        /// read as garbage everywhere; the error is logged once.
        /// </summary>
        internal bool HasExpectedSize(FastBufferWriter writer, int expectedBytes, string message)
        {
            if (writer.Length == expectedBytes)
                return true;

            if (!_sizeMismatchLogged)
            {
                _sizeMismatchLogged = true;
                Plugin.Log?.LogError(
                    _logPrefix + message + " payload is " + writer.Length + " bytes, expected " + expectedBytes + "; not sent.");
            }
            return false;
        }

        /// <summary>A server-only message from anyone but the server: dropped, logged at most every
        /// 2 s.</summary>
        internal bool RejectsSender(ulong senderClientId, string message)
        {
            if (senderClientId == NetworkManager.ServerClientId)
                return false;

            if (Time.unscaledTime >= _nextSenderRejectionLog)
            {
                _nextSenderRejectionLog = Time.unscaledTime + 2f;
                Plugin.Log?.LogMessage(_logPrefix + "rejected " + message + " from non-server sender=" + senderClientId);
            }
            return true;
        }

        /// <summary>Logged at most every 2 s, so a peer sending garbage cannot flood the log.</summary>
        internal void LogMalformed(string message, ulong senderClientId, string detail)
        {
            if (Time.unscaledTime < _nextMalformedLog)
                return;

            _nextMalformedLog = Time.unscaledTime + 2f;
            Plugin.Log?.LogWarning(
                _logPrefix + string.Format(_malformedFormat, message) + " from " + senderClientId + ": " + detail);
        }

        /// <summary>The <typeparamref name="T"/> on the spawned object a message refers to, or null
        /// when it is not spawned here, which is normal: an item can despawn between send and
        /// receipt.</summary>
        internal static T ResolveSpawned<T>(ulong networkObjectId) where T : Component
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || manager.SpawnManager == null)
                return null;

            if (!manager.SpawnManager.SpawnedObjects.TryGetValue(networkObjectId, out NetworkObject networkObject))
                return null;

            return networkObject != null ? networkObject.GetComponent<T>() : null;
        }
    }
}
