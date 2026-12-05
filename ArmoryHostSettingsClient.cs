using System;
using System.Collections.Generic;

namespace BetterArmory
{
    /// <summary>
    /// A lobby client's wait for the host's Better Armory settings. Unity-free so the checks drive the
    /// same timing the plugin runs: ask at once and again every 1.5 s, and when 12 s pass with no
    /// answer, or the answer cannot be read, report the fallback once and play on this player's own
    /// settings; a snapshot that arrives after that still wins. A host never waits.
    ///
    /// <c>ArmoryHostSettingsNet</c> passes in the clock, the network send and the fallback report,
    /// and calls these members from its lobby registration, its per-frame tick, its snapshot handler
    /// and its <c>Reset</c>, which calls <see cref="Leave"/> and runs from the Disconnect and the
    /// StartOfRound.Awake postfixes. Every member runs on the main thread.
    /// </summary>
    internal sealed class ArmoryHostSettingsClient
    {
        internal const float RequestRetrySeconds = 1.5f;
        internal const float NoSnapshotGraceSeconds = 12f;

        internal const string NoSnapshotReason =
            "the host sent no Better Armory settings within 12 s (it probably runs an older Better Armory)";

        private readonly Func<float> _clock;
        private readonly Action _sendRequest;
        private readonly Action<string> _fallBack;
        private float _nextRequestAt;
        private float _fallbackAt;
        private bool _settled;

        /// <param name="clock">Seconds, unscaled by the game's time scale.</param>
        /// <param name="sendRequest">Asks the host for its settings once.</param>
        /// <param name="fallBack">Reports, with the reason, that this lobby plays on this player's own settings.</param>
        internal ArmoryHostSettingsClient(Func<float> clock, Action sendRequest, Action<string> fallBack)
        {
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            _sendRequest = sendRequest ?? throw new ArgumentNullException(nameof(sendRequest));
            _fallBack = fallBack ?? throw new ArgumentNullException(nameof(fallBack));
        }

        /// <summary>True while a client waits for the host's first answer.</summary>
        internal bool Waiting { get; private set; }

        /// <summary>A lobby starts: a client waits for the host's settings and asks at once.</summary>
        internal void StartLobby(bool host)
        {
            Waiting = false;
            _settled = host;
            if (host)
                return;

            Waiting = true;
            _fallbackAt = _clock() + NoSnapshotGraceSeconds;
            _nextRequestAt = 0f;
            RequestIfDue();
        }

        /// <summary>Per frame: resends the request while waiting, and ends a wait the host never answered.</summary>
        internal void Tick()
        {
            if (!Waiting)
                return;

            if (_clock() < _fallbackAt)
            {
                RequestIfDue();
                return;
            }

            FallBack(NoSnapshotReason);
        }

        /// <summary>The host's settings arrived and applied: the wait ends.</summary>
        internal void SnapshotArrived()
        {
            Waiting = false;
            _settled = true;
        }

        /// <summary>The host sent settings that could not be read: the wait ends on this player's own settings.</summary>
        internal void SnapshotUnreadable(string reason)
        {
            FallBack(reason);
        }

        /// <summary>The lobby was left: no wait.</summary>
        internal void Leave()
        {
            Waiting = false;
            _settled = false;
            _nextRequestAt = 0f;
            _fallbackAt = 0f;
        }

        /// <summary>Reports once per lobby, and never after the host's settings applied.</summary>
        private void FallBack(string reason)
        {
            Waiting = false;
            if (_settled)
                return;

            _settled = true;
            _fallBack(reason);
        }

        private void RequestIfDue()
        {
            float now = _clock();
            if (now < _nextRequestAt)
                return;

            _nextRequestAt = now + RequestRetrySeconds;
            _sendRequest();
        }
    }

    /// <summary>
    /// The host's side of the requests: at most one answer per client every
    /// <see cref="MinAnswerIntervalSeconds"/>, shorter than the client's
    /// <see cref="ArmoryHostSettingsClient.RequestRetrySeconds"/>, so every retry is answered and a
    /// flood costs one encode a second. Also the watch for clients that never ask: a client running
    /// an older Better Armory does not ask and plays with its own. A client still silent
    /// <see cref="NoRequestGraceSeconds"/> after it connected is reported once. Unity-free like
    /// <see cref="ArmoryHostSettingsClient"/>; every member runs on the main thread.
    /// </summary>
    internal sealed class ArmoryHostSettingsAudit
    {
        internal const float NoRequestGraceSeconds = 60f;
        internal const float MinAnswerIntervalSeconds = 1f;

        private readonly Func<float> _clock;
        private readonly ulong _hostClientId;
        private readonly Action<ulong> _reportSilent;
        private readonly List<ulong> _pendingIds = new List<ulong>();
        private readonly List<float> _pendingDueAt = new List<float>();
        private readonly List<ulong> _answeredIds = new List<ulong>();
        private readonly List<float> _answeredAt = new List<float>();

        /// <param name="clock">Seconds, unscaled by the game's time scale.</param>
        /// <param name="hostClientId">The host's own client id, which is never watched.</param>
        /// <param name="reportSilent">Reports a client that has not asked within the grace.</param>
        internal ArmoryHostSettingsAudit(Func<float> clock, ulong hostClientId, Action<ulong> reportSilent)
        {
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            _hostClientId = hostClientId;
            _reportSilent = reportSilent ?? throw new ArgumentNullException(nameof(reportSilent));
        }

        /// <summary>Clients connected and not yet asked or reported.</summary>
        internal int PendingCount => _pendingIds.Count;

        internal void ClientConnected(ulong clientId)
        {
            if (clientId == _hostClientId || _pendingIds.Contains(clientId))
                return;

            _pendingIds.Add(clientId);
            _pendingDueAt.Add(_clock() + NoRequestGraceSeconds);
        }

        /// <summary>A request from <paramref name="clientId"/> arrived, so it is no longer watched.
        /// True when it is to be answered: its first request, or one at least
        /// <see cref="MinAnswerIntervalSeconds"/> after its last answer.</summary>
        internal bool TryAnswer(ulong clientId)
        {
            Forget(clientId);
            float now = _clock();
            int index = _answeredIds.IndexOf(clientId);
            if (index < 0)
            {
                _answeredIds.Add(clientId);
                _answeredAt.Add(now);
                return true;
            }

            if (now - _answeredAt[index] < MinAnswerIntervalSeconds)
                return false;

            _answeredAt[index] = now;
            return true;
        }

        internal void ClientDisconnected(ulong clientId)
        {
            Forget(clientId);
            int index = _answeredIds.IndexOf(clientId);
            if (index < 0)
                return;

            _answeredIds.RemoveAt(index);
            _answeredAt.RemoveAt(index);
        }

        /// <summary>Per frame: reports each client whose grace ran out, once.</summary>
        internal void Tick()
        {
            if (_pendingIds.Count == 0)
                return;

            float now = _clock();
            for (int i = _pendingIds.Count - 1; i >= 0; i--)
            {
                if (now < _pendingDueAt[i])
                    continue;

                ulong clientId = _pendingIds[i];
                _pendingIds.RemoveAt(i);
                _pendingDueAt.RemoveAt(i);
                _reportSilent(clientId);
            }
        }

        /// <summary>A lobby starts or ends: nobody is watched or remembered.</summary>
        internal void Clear()
        {
            _pendingIds.Clear();
            _pendingDueAt.Clear();
            _answeredIds.Clear();
            _answeredAt.Clear();
        }

        private void Forget(ulong clientId)
        {
            int index = _pendingIds.IndexOf(clientId);
            if (index < 0)
                return;

            _pendingIds.RemoveAt(index);
            _pendingDueAt.RemoveAt(index);
        }
    }
}
