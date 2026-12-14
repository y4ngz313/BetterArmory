using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>A position or direction without Unity (#675), for the Extinguisher's aim check, its
    /// cone and its replicated pose.</summary>
    internal struct ExtinguisherVec3
    {
        public float X, Y, Z;

        public ExtinguisherVec3(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        /// <summary>No component is NaN or infinite.</summary>
        public bool IsFinite =>
            ExtinguisherRules.IsFinite(X) && ExtinguisherRules.IsFinite(Y) && ExtinguisherRules.IsFinite(Z);

        /// <summary>Squared length: every bound here is compared squared, so no square root.</summary>
        public float SqrMagnitude => X * X + Y * Y + Z * Z;

        public static float Dot(ExtinguisherVec3 a, ExtinguisherVec3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

        public static ExtinguisherVec3 Sub(ExtinguisherVec3 a, ExtinguisherVec3 b) =>
            new ExtinguisherVec3(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

        public static ExtinguisherVec3 Add(ExtinguisherVec3 a, ExtinguisherVec3 b) =>
            new ExtinguisherVec3(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

        public static ExtinguisherVec3 Scale(ExtinguisherVec3 v, float s) =>
            new ExtinguisherVec3(v.X * s, v.Y * s, v.Z * s);
    }

    /// <summary>A colour without Unity (#675), for the spray cloud's look spec.</summary>
    internal struct ExtinguisherRgba
    {
        public float R, G, B, A;

        public ExtinguisherRgba(float r, float g, float b, float a)
        {
            R = r;
            G = g;
            B = b;
            A = a;
        }
    }

    /// <summary>One key of a look curve or gradient (#675): a value at a 0..1 time along a particle's life.</summary>
    internal struct ExtinguisherCurveKey
    {
        public float Time, Value;

        public ExtinguisherCurveKey(float time, float value)
        {
            Time = time;
            Value = value;
        }
    }

    /// <summary>The server's answer to one Use message (#675); the first failing check names it.
    /// A stop from a valid holder is always <see cref="Accepted"/>, so releasing the button can
    /// never be refused.</summary>
    internal enum ExtinguisherUseVerdict
    {
        Accepted,
        /// <summary>The sender's <c>actualClientId</c> is not the weapon's holder.</summary>
        NotHolder,
        /// <summary>The holder is dead, not controlled, or no longer holds the weapon in hand.</summary>
        HolderInvalid,
        /// <summary>A start whose origin or direction fails <see cref="ExtinguisherRules.ValidateAim"/>.</summary>
        BadAim,
        /// <summary>A start with no charge left.</summary>
        Empty,
        /// <summary>A start sooner than <see cref="ExtinguisherRules.MinUseMessageSeconds"/> after the
        /// last accepted Use message.</summary>
        RateLimited,
    }

    /// <summary>Why the server stops a spray (#675). <see cref="None"/> keeps it going.</summary>
    internal enum ExtinguisherStopReason
    {
        None,
        /// <summary>The holder let go of the button.</summary>
        Release,
        /// <summary>The charge reached zero.</summary>
        Empty,
        /// <summary>No Aim message for <see cref="ExtinguisherRules.AimTimeoutSeconds"/>: the holder's
        /// client stalled or left without a release.</summary>
        AimTimeout,
        Drop,
        Pocket,
        Death,
        Disconnect,
        /// <summary>The holder fails the server's holder check without a named loss.</summary>
        HolderInvalid,
        RoundReset,
        Despawn,
    }

    /// <summary>One extinguisher's replicated state (#675), the State message's payload. Also the
    /// late-join path: the server heartbeats it for every spawned extinguisher, held or not.</summary>
    internal struct ExtinguisherSnapshot
    {
        public int ChargeUnits;
        public bool Spraying;
        public ExtinguisherVec3 Origin, Direction;
    }

    /// <summary>What the host does with one slowed enemy this frame (#675).</summary>
    internal enum HostSlowVerdict
    {
        /// <summary>The AI owner already knows an expiry close enough to the current one.</summary>
        Keep,
        /// <summary>Tell the AI owner: never told, the owner changed, or the expiry moved by at least
        /// <see cref="ExtinguisherRules.MinSlowResendSeconds"/> since the last send.</summary>
        Send,
        RemoveExpired,
        RemoveDead,
    }

    /// <summary>What the enemy's AI owner does with one slow entry this frame (#675).</summary>
    internal enum OwnerSlowVerdict
    {
        Enforce,
        RemoveExpired,
        RemoveDead,
        /// <summary>This peer no longer owns the enemy's AI; the new owner gets its own Slow message.</summary>
        RemoveNotOwner,
        /// <summary>No usable NavMesh agent, so there is no speed to fight over.</summary>
        RemoveNoAgent,
    }

    /// <summary>The per-frame speed fight's memory for one slowed enemy (#675): the species' own
    /// speed this frame (<see cref="Raw"/>) and the slowed value written over it
    /// (<see cref="Written"/>), so the restore after the NavMesh move can hand the species its own
    /// value back.</summary>
    internal struct SlowSpeedState
    {
        public float Raw;
        public float Written;
        /// <summary>A slowed value was written and not yet restored.</summary>
        public bool Applied;
    }

    /// <summary>
    /// The host's slowed enemies (#675), keyed by the enemy's <c>NetworkObjectId</c>. The host owns
    /// every slow: a spray hit marks or extends one here, and <see cref="Evaluate"/> decides when the
    /// enemy's AI owner must hear about it. The send is remembered per owner, so an ownership change
    /// reaches the new owner on the next host frame.
    /// </summary>
    internal sealed class HostSlowTable
    {
        private struct Entry
        {
            public float Expiry;
            public bool Sent;
            public ulong SentOwner;
            public float SentExpiry;
        }

        private readonly Dictionary<ulong, Entry> _entries = new Dictionary<ulong, Entry>();

        internal int Count => _entries.Count;

        /// <summary>A copy of the slowed ids, so the caller may remove entries while it iterates.
        /// Allocates when not empty; a per-frame caller uses <see cref="CopyIdsTo"/>.</summary>
        internal IEnumerable<ulong> Ids
        {
            get
            {
                if (_entries.Count == 0)
                    return Array.Empty<ulong>();
                var ids = new ulong[_entries.Count];
                _entries.Keys.CopyTo(ids, 0);
                return ids;
            }
        }

        /// <summary>Replaces <paramref name="buffer"/>'s contents with the slowed ids, without
        /// allocating once the buffer has grown.</summary>
        internal void CopyIdsTo(List<ulong> buffer)
        {
            buffer.Clear();
            foreach (ulong id in _entries.Keys)
                buffer.Add(id);
        }

        /// <summary>
        /// A spray hit: the slow lasts until at least <paramref name="now"/> plus the clamped
        /// <paramref name="slowSeconds"/>; an existing later expiry is kept. True when the enemy was
        /// new or its expiry moved later. A non-finite <paramref name="now"/> marks nothing.
        /// </summary>
        internal bool Mark(ulong enemyId, float now, float slowSeconds)
        {
            if (!ExtinguisherRules.IsFinite(now))
                return false;

            float expiry = now + ExtinguisherRules.ClampSlowSeconds(slowSeconds);
            if (_entries.TryGetValue(enemyId, out Entry entry))
            {
                if (!(expiry > entry.Expiry))
                    return false;
                entry.Expiry = expiry;
                _entries[enemyId] = entry;
                return true;
            }

            _entries[enemyId] = new Entry { Expiry = expiry };
            return true;
        }

        /// <summary>
        /// This frame's verdict, first match wins: a dead or missing enemy is
        /// <see cref="HostSlowVerdict.RemoveDead"/>; an unknown id or one at or past its expiry is
        /// <see cref="HostSlowVerdict.RemoveExpired"/>; then <see cref="HostSlowVerdict.Send"/> when
        /// the owner was never told, the owner changed, or the expiry has moved at least
        /// <see cref="ExtinguisherRules.MinSlowResendSeconds"/> past the one last sent (so a
        /// continuous spray resends once per sweep, not once per frame); else
        /// <see cref="HostSlowVerdict.Keep"/>.
        /// </summary>
        internal HostSlowVerdict Evaluate(ulong enemyId, bool alive, ulong ownerClientId, float now)
        {
            if (!alive)
                return HostSlowVerdict.RemoveDead;
            if (!_entries.TryGetValue(enemyId, out Entry entry) || !(now < entry.Expiry))
                return HostSlowVerdict.RemoveExpired;
            if (!entry.Sent
                || entry.SentOwner != ownerClientId
                || entry.Expiry - entry.SentExpiry >= ExtinguisherRules.MinSlowResendSeconds)
            {
                return HostSlowVerdict.Send;
            }

            return HostSlowVerdict.Keep;
        }

        /// <summary>Records that <paramref name="ownerClientId"/> now knows the current expiry.</summary>
        internal void MarkSent(ulong enemyId, ulong ownerClientId)
        {
            if (!_entries.TryGetValue(enemyId, out Entry entry))
                return;
            entry.Sent = true;
            entry.SentOwner = ownerClientId;
            entry.SentExpiry = entry.Expiry;
            _entries[enemyId] = entry;
        }

        /// <summary>The enemy's slow expiry on the server clock; 0 when it is not slowed.</summary>
        internal float ExpiryOf(ulong id) =>
            _entries.TryGetValue(id, out Entry entry) ? entry.Expiry : 0f;

        internal void Remove(ulong id) => _entries.Remove(id);

        /// <summary>A round boundary or a disconnect: nothing is slowed any more.</summary>
        internal void Clear() => _entries.Clear();
    }

    /// <summary>
    /// The slows this peer enforces as the enemies' AI owner (#675), keyed by the enemy's
    /// <c>NetworkObjectId</c> and filled only by the host's Slow messages (or the host's own direct
    /// call). It also keeps each enemy's <see cref="SlowSpeedState"/> between the enforce and the
    /// restore of one frame.
    /// </summary>
    internal sealed class OwnerSlowTable
    {
        private struct Entry
        {
            public float Multiplier;
            public float Expiry;
            public SlowSpeedState Speed;
        }

        private readonly Dictionary<ulong, Entry> _entries = new Dictionary<ulong, Entry>();

        internal int Count => _entries.Count;

        /// <summary>A copy of the slowed ids, so the caller may remove entries while it iterates.
        /// Allocates when not empty; a per-frame caller uses <see cref="CopyIdsTo"/>.</summary>
        internal IEnumerable<ulong> Ids
        {
            get
            {
                if (_entries.Count == 0)
                    return Array.Empty<ulong>();
                var ids = new ulong[_entries.Count];
                _entries.Keys.CopyTo(ids, 0);
                return ids;
            }
        }

        /// <summary>Replaces <paramref name="buffer"/>'s contents with the slowed ids, without
        /// allocating once the buffer has grown.</summary>
        internal void CopyIdsTo(List<ulong> buffer)
        {
            buffer.Clear();
            foreach (ulong id in _entries.Keys)
                buffer.Add(id);
        }

        /// <summary>
        /// One Slow message. Ignored (false) when <paramref name="expiry"/> or
        /// <paramref name="now"/> is not finite or the expiry is not after <paramref name="now"/>:
        /// a message that arrives late must not start a slow that already ended. Otherwise the
        /// expiry only moves later, the clamped multiplier replaces the old one (the host's config
        /// decides), and the speed fight's state is kept.
        /// </summary>
        internal bool Apply(ulong enemyId, float multiplier, float expiry, float now)
        {
            if (!ExtinguisherRules.IsFinite(expiry) || !ExtinguisherRules.IsFinite(now) || !(expiry > now))
                return false;

            float clamped = ExtinguisherRules.ClampSlowMultiplier(multiplier);
            if (_entries.TryGetValue(enemyId, out Entry entry))
            {
                if (expiry > entry.Expiry)
                    entry.Expiry = expiry;
                entry.Multiplier = clamped;
                _entries[enemyId] = entry;
                return true;
            }

            _entries[enemyId] = new Entry { Multiplier = clamped, Expiry = expiry };
            return true;
        }

        /// <summary>
        /// This frame's verdict, first match wins: dead, no longer the AI owner, no usable agent,
        /// then unknown or at or past its expiry; else <see cref="OwnerSlowVerdict.Enforce"/>.
        /// Death and ownership come first so a stale entry is dropped for the reason that matters.
        /// </summary>
        internal OwnerSlowVerdict Evaluate(ulong enemyId, bool alive, bool isOwner, bool agentUsable, float now)
        {
            if (!alive)
                return OwnerSlowVerdict.RemoveDead;
            if (!isOwner)
                return OwnerSlowVerdict.RemoveNotOwner;
            if (!agentUsable)
                return OwnerSlowVerdict.RemoveNoAgent;
            if (!_entries.TryGetValue(enemyId, out Entry entry) || !(now < entry.Expiry))
                return OwnerSlowVerdict.RemoveExpired;
            return OwnerSlowVerdict.Enforce;
        }

        /// <summary>The entry's multiplier, expiry and speed state; false, all zero, when absent.</summary>
        internal bool TryGet(ulong id, out float multiplier, out float expiry, out SlowSpeedState speed)
        {
            if (_entries.TryGetValue(id, out Entry entry))
            {
                multiplier = entry.Multiplier;
                expiry = entry.Expiry;
                speed = entry.Speed;
                return true;
            }

            multiplier = 0f;
            expiry = 0f;
            speed = default;
            return false;
        }

        /// <summary>Stores the speed state after an enforce or a restore; ignored when absent.</summary>
        internal void SetSpeed(ulong id, SlowSpeedState s)
        {
            if (!_entries.TryGetValue(id, out Entry entry))
                return;
            entry.Speed = s;
            _entries[id] = entry;
        }

        internal void Remove(ulong id) => _entries.Remove(id);

        /// <summary>A round boundary or a disconnect. The caller restores any applied speed first.</summary>
        internal void Clear() => _entries.Clear();
    }

    /// <summary>
    /// Who the spray has doused lately (#675), on the host only: enemies by <c>NetworkObjectId</c>,
    /// players by <c>actualClientId</c>, each in its own table. A doused target is not set alight
    /// again until its expiry, which every spray hit pushes out.
    /// </summary>
    internal sealed class DouseTable
    {
        private readonly Dictionary<ulong, float> _expiry = new Dictionary<ulong, float>();
        private readonly List<ulong> _pruned = new List<ulong>();

        internal int Count => _expiry.Count;

        /// <summary>Doused until at least <paramref name="now"/> + <paramref name="seconds"/>; a later
        /// existing expiry is kept. Non-finite or non-positive input marks nothing.</summary>
        internal void Mark(ulong id, float now, float seconds)
        {
            if (!ExtinguisherRules.IsFinite(now) || !ExtinguisherRules.IsFinite(seconds) || !(seconds > 0f))
                return;

            float expiry = now + seconds;
            if (_expiry.TryGetValue(id, out float existing) && !(expiry > existing))
                return;
            _expiry[id] = expiry;
        }

        /// <summary>True while <paramref name="now"/> is before the expiry (exclusive).</summary>
        internal bool IsDoused(ulong id, float now) =>
            _expiry.TryGetValue(id, out float expiry) && now < expiry;

        /// <summary>Drops every expired entry and, when <paramref name="alive"/> is given, every id it
        /// reports dead or gone. Allocates nothing once its buffer has grown.</summary>
        internal void Prune(float now, Func<ulong, bool> alive)
        {
            if (_expiry.Count == 0)
                return;

            _pruned.Clear();
            foreach (KeyValuePair<ulong, float> pair in _expiry)
            {
                if (!(now < pair.Value) || (alive != null && !alive(pair.Key)))
                    _pruned.Add(pair.Key);
            }

            for (int i = 0; i < _pruned.Count; i++)
                _expiry.Remove(_pruned[i]);
            _pruned.Clear();
        }

        internal void Remove(ulong id) => _expiry.Remove(id);

        /// <summary>A round boundary or a disconnect.</summary>
        internal void Clear() => _expiry.Clear();
    }

    /// <summary>Whether a spray hit may blind a player (#675, W7-X2); see
    /// <see cref="ExtinguisherRules.EvaluateBlindTarget"/>, first match wins.</summary>
    internal enum BlindTargetVerdict
    {
        Accept,
        /// <summary>The host's <c>Blind Enabled</c> is off.</summary>
        Disabled,
        /// <summary>The player holds the spraying extinguisher: nobody blinds themselves.</summary>
        Holder,
        /// <summary>Not a controlled player: an empty slot, one still connecting or one who left.</summary>
        NotControlled,
        Dead,
    }

    /// <summary>What one Blind message, or the host's own direct call, did on the victim (#675, W7-X2).</summary>
    internal enum BlindApplyResult
    {
        /// <summary>Nothing was blinding this peer; the blind starts.</summary>
        Started,
        /// <summary>A blind already holds; the later of the two expiries is kept.</summary>
        Refreshed,
        /// <summary>The expiry is at or before now: a late message starts nothing.</summary>
        IgnoredPast,
        /// <summary>A NaN or infinite expiry or clock.</summary>
        IgnoredNonFinite,
    }

    /// <summary>
    /// The host's blinded players (#675, W7-X2), keyed by <c>actualClientId</c> (never
    /// <c>playerClientId</c>, #390), on the server clock. A spray hit marks or extends one, and
    /// <see cref="Mark"/> says when the victim's client must hear the new expiry, so a continuous
    /// spray resends once per sweep, not once per frame. The table never leaves the host.
    /// </summary>
    internal sealed class HostBlindTable
    {
        private struct Entry
        {
            public float Expiry;
            public bool Sent;
            public float SentExpiry;
        }

        private readonly Dictionary<ulong, Entry> _entries = new Dictionary<ulong, Entry>();
        private readonly List<ulong> _pruned = new List<ulong>();

        internal int Count => _entries.Count;

        /// <summary>
        /// A spray hit on <paramref name="clientId"/>: blinded until at least <paramref name="now"/>
        /// plus the clamped <paramref name="seconds"/>; an existing later expiry is kept, and
        /// <paramref name="expiry"/> is the entry's expiry afterwards. True, and recorded as sent, when
        /// the victim was never told or the expiry has moved at least
        /// <see cref="ExtinguisherRules.MinBlindResendSeconds"/> past the one last sent. A non-finite
        /// <paramref name="now"/> marks nothing.
        /// </summary>
        internal bool Mark(ulong clientId, float now, float seconds, out float expiry)
        {
            if (!ExtinguisherRules.IsFinite(now))
            {
                expiry = 0f;
                return false;
            }

            float marked = now + ExtinguisherRules.ClampBlindSeconds(seconds);
            bool known = _entries.TryGetValue(clientId, out Entry entry);
            if (!known || marked > entry.Expiry)
                entry.Expiry = marked;
            expiry = entry.Expiry;

            bool due = !entry.Sent || entry.Expiry - entry.SentExpiry >= ExtinguisherRules.MinBlindResendSeconds;
            if (due)
            {
                entry.Sent = true;
                entry.SentExpiry = entry.Expiry;
            }

            _entries[clientId] = entry;
            return due;
        }

        /// <summary>The client's blind expiry on the server clock; 0 when it is not blinded.</summary>
        internal float ExpiryOf(ulong clientId) =>
            _entries.TryGetValue(clientId, out Entry entry) ? entry.Expiry : 0f;

        /// <summary>Drops every entry at or past its expiry, including a client that has left.
        /// Allocates nothing once its buffer has grown.</summary>
        internal void Prune(float now)
        {
            if (_entries.Count == 0)
                return;

            _pruned.Clear();
            foreach (KeyValuePair<ulong, Entry> pair in _entries)
            {
                if (!(now < pair.Value.Expiry))
                    _pruned.Add(pair.Key);
            }

            for (int i = 0; i < _pruned.Count; i++)
                _entries.Remove(_pruned[i]);
            _pruned.Clear();
        }

        /// <summary>A round boundary or a disconnect: nobody is blinded any more.</summary>
        internal void Clear() => _entries.Clear();
    }

    /// <summary>
    /// The blind this peer shows as the victim (#675, W7-X2), on the server clock. Only the host's
    /// Blind message, or the host's own direct call when it is the victim, starts or extends it. One
    /// expiry, for the one local player. <see cref="Tick"/> reports the end once, so the presentation
    /// releases once.
    /// </summary>
    internal sealed class VictimBlindState
    {
        private float _expiry;
        private bool _engaged;

        /// <summary>True from a start until <see cref="Tick"/> reports the end or <see cref="Stop"/> runs.</summary>
        internal bool Engaged => _engaged;

        /// <summary>The expiry on the server clock; 0 when not engaged.</summary>
        internal float Expiry => _engaged ? _expiry : 0f;

        /// <summary>
        /// One blind until <paramref name="expiry"/>. A NaN or infinite value, or an expiry at or
        /// before <paramref name="now"/>, starts nothing. An expiry further ahead than
        /// <see cref="ExtinguisherRules.ClampBlindExpiry"/> allows is clamped. While a blind holds,
        /// the later expiry wins.
        /// </summary>
        internal BlindApplyResult Apply(float expiry, float now)
        {
            if (!ExtinguisherRules.IsFinite(expiry) || !ExtinguisherRules.IsFinite(now))
                return BlindApplyResult.IgnoredNonFinite;
            if (!(expiry > now))
                return BlindApplyResult.IgnoredPast;

            float clamped = ExtinguisherRules.ClampBlindExpiry(expiry, now);
            if (IsActive(now))
            {
                if (clamped > _expiry)
                    _expiry = clamped;
                return BlindApplyResult.Refreshed;
            }

            _engaged = true;
            _expiry = clamped;
            return BlindApplyResult.Started;
        }

        /// <summary>True while engaged and <paramref name="now"/> is before the expiry (exclusive).</summary>
        internal bool IsActive(float now) => _engaged && now < _expiry;

        /// <summary>True exactly once, on the first call at or past the expiry of an engaged blind,
        /// which then disengages.</summary>
        internal bool Tick(float now)
        {
            if (!_engaged || now < _expiry)
                return false;

            _engaged = false;
            _expiry = 0f;
            return true;
        }

        /// <summary>Ends the blind now (local player dead or not controlled, a round boundary, a
        /// disconnect). True when one was engaged.</summary>
        internal bool Stop()
        {
            bool wasEngaged = _engaged;
            _engaged = false;
            _expiry = 0f;
            return wasEngaged;
        }
    }

    /// <summary>
    /// The Extinguisher's rules (#675): config clamps, the finite charge, the flame thrower's cone,
    /// the server's request and stop verdicts, the replicated snapshot, and the enemy slow's speed
    /// fight. Pure C# (no Unity, Netcode or game types), so a console project can link and exercise
    /// it. The host is the authority: it validates every request, drains the charge, sweeps the cone
    /// and owns every slow and douse; a client only presents the state it is sent.
    /// </summary>
    internal static class ExtinguisherRules
    {
        /// <summary>Charge units in a full extinguisher. The magazine IS the charge, so this equals
        /// the catalog entry's <c>MagazineSize</c> and is what saves persist.</summary>
        internal const int ChargeUnits = 1000;

        // Config ranges and defaults, applied when the config is read and again where used.
        internal const float MinChargeSeconds = 1f, MaxChargeSeconds = 120f, DefaultChargeSeconds = 12f;
        internal const float MinRangeMetres = 2f, MaxRangeMetres = 12f, DefaultRangeMetres = 8.5f;
        internal const float MinSlowMultiplier = 0.1f, MaxSlowMultiplier = 1f, DefaultSlowMultiplier = 0.5f;
        internal const float MinSlowSeconds = 0.5f, MaxSlowSeconds = 15f, DefaultSlowSeconds = 3f;

        /// <summary>Seconds a spray hit keeps a target from being set alight again. Not a config key.</summary>
        internal const float DouseSeconds = 3f;

        /// <summary>Wider billowing extinguisher cone: starts at 0.25 m and opens to 1.45 m at the
        /// 8 m reference range, scaling proportionally with configured range (<see cref="EndRadiusFor"/>),
        /// plus a 0.35 m point-blank tolerance behind the muzzle so lunging enemies cannot slip past it.</summary>
        internal const float MuzzleRadius = 0.25f, EndRadius = 1.45f;
        internal const float PointBlankTolerance = 0.35f;

        /// <summary>The flame thrower's tank-swap take (<c>flamethrower_reload_tank_swap.ogg</c>): its
        /// last sound ends this far into the clip (#680; doc 26).</summary>
        internal const float TankSwapLastSoundSeconds = 3.688f;

        /// <summary>Silence kept between that last sound and the reload's falling edge, so the edge
        /// never trims it.</summary>
        internal const float TankSwapTailGuardSeconds = 0.05f;

        /// <summary>
        /// The tank-swap cue's start delay (<c>WeaponConfig.ReloadStartCueDelaySeconds</c> of the
        /// Flame Thrower row, #680), clamped to <c>[0, reload - last sound - guard]</c>: with the
        /// 4.2 s reload that is [0, 0.462] s. The clamp is what keeps the take's last sound ahead of
        /// the falling edge whatever the config holds.
        /// </summary>
        internal static float ClampTankSwapCueDelay(float delaySeconds, float reloadSeconds)
        {
            float latest = Math.Max(0f, reloadSeconds - TankSwapLastSoundSeconds - TankSwapTailGuardSeconds);
            return Math.Min(Math.Max(delaySeconds, 0f), latest);
        }

        /// <summary>Seconds between host sweeps of the cone (fast sweep for wide billowing coverage).</summary>
        internal const float SweepIntervalSeconds = 0.15f;

        /// <summary>The holder sends Aim this often while spraying; the server stops a spray that has
        /// heard none for <see cref="AimTimeoutSeconds"/>, and refuses a start sooner than
        /// <see cref="MinUseMessageSeconds"/> after the previous accepted Use.</summary>
        internal const float AimSendIntervalSeconds = 0.1f, AimTimeoutSeconds = 0.25f, MinUseMessageSeconds = 0.05f;

        /// <summary>State heartbeat: fast while spraying so remote presentation follows the aim, slow
        /// while idle so a late joiner still learns the charge.</summary>
        internal const float StateHeartbeatSprayingSeconds = 0.1f, StateHeartbeatIdleSeconds = 1f;

        /// <summary>A request's origin must lie within this of the server's view of the holder's eye.</summary>
        internal const float MaxAimOriginDistance = 2.5f;

        /// <summary>The host resends a slow only once its expiry has moved this far past the one the
        /// AI owner already has.</summary>
        internal const float MinSlowResendSeconds = 0.2f;

        /// <summary>Holder to server: start or stop.</summary>
        internal const string UseMessage = "Y4NGZ_Extinguisher_Use_v1";
        /// <summary>Holder to server: the current aim while spraying.</summary>
        internal const string AimMessage = "Y4NGZ_Extinguisher_Aim_v1";
        /// <summary>Server to all: charge, spraying and pose.</summary>
        internal const string StateMessage = "Y4NGZ_Extinguisher_State_v1";
        /// <summary>Server to the enemy's AI owner only: one slow.</summary>
        internal const string SlowMessage = "Y4NGZ_Extinguisher_Slow_v1";

        /// <summary>Use: ulong weaponId, byte spraying, float origin.xyz, float direction.xyz.</summary>
        internal const int UsePayloadBytes = 33;
        /// <summary>Aim: ulong weaponId, float origin.xyz, float direction.xyz.</summary>
        internal const int AimPayloadBytes = 32;
        /// <summary>State: ulong weaponId, ushort chargeUnits, byte flags (bit 0 spraying),
        /// float origin.xyz, float direction.xyz.</summary>
        internal const int StatePayloadBytes = 35;
        /// <summary>Slow: ulong enemyNetworkObjectId, float multiplier, float expiryServerTime.</summary>
        internal const int SlowPayloadBytes = 16;

        // Blind (#675, W7-X2): a teammate caught in the spray is blinded like vanilla steam
        // (SteamValveHazard.Update sets HUDManager.increaseHelmetCondensation and calls
        // DisplayStatusEffect every frame). The host decides who and until when; only the victim's
        // client presents it.

        /// <summary>Server to the victim's client only: one blind with spray source world position
        /// for Y4NGZUI directional visor bloom.</summary>
        internal const string BlindMessage = "Y4NGZ_Extinguisher_Blind_v2";
        /// <summary>Blind v2: ulong victimClientId (0), float expiryServerTime (8), float source.xyz (12..23),
        /// all little-endian; see <see cref="EncodeBlindPayload"/>.</summary>
        internal const int BlindPayloadBytes = 24;

        /// <summary>Server to all clients: one monster blinded by spray (breaks visual LOS).</summary>
        internal const string MonsterBlindMessage = "Y4NGZ_Extinguisher_MonsterBlind_v1";
        /// <summary>Monster blind: ulong enemyNetworkObjectId (0), float expiryServerTime (8).</summary>
        internal const int MonsterBlindPayloadBytes = 12;
        internal const float MinMonsterBlindSeconds = 0.5f, MaxMonsterBlindSeconds = 12f, DefaultMonsterBlindSeconds = 3.5f;
        internal const float MinMonsterBlindResendSeconds = 0.2f;

        internal static float ClampMonsterBlindSeconds(float v) =>
            IsFinite(v) ? Clamp(v, MinMonsterBlindSeconds, MaxMonsterBlindSeconds, DefaultMonsterBlindSeconds) : DefaultMonsterBlindSeconds;

        internal static bool EncodeMonsterBlindPayload(byte[] destination, ulong enemyNetworkObjectId, float expiryServerTime)
        {
            if (destination == null || destination.Length < MonsterBlindPayloadBytes || enemyNetworkObjectId == 0UL || !IsFinite(expiryServerTime))
                return false;

            Span<byte> block = new Span<byte>(destination, 0, MonsterBlindPayloadBytes);
            BinaryPrimitives.WriteUInt64LittleEndian(block, enemyNetworkObjectId);
            BinaryPrimitives.WriteInt32LittleEndian(block.Slice(8), BitConverter.SingleToInt32Bits(expiryServerTime));
            return true;
        }

        internal static bool TryDecodeMonsterBlindPayload(
            byte[] source, int length, out ulong enemyNetworkObjectId, out float expiryServerTime)
        {
            enemyNetworkObjectId = 0UL;
            expiryServerTime = 0f;
            if (source == null || length != MonsterBlindPayloadBytes || source.Length < MonsterBlindPayloadBytes)
                return false;

            ReadOnlySpan<byte> block = new ReadOnlySpan<byte>(source, 0, MonsterBlindPayloadBytes);
            ulong id = BinaryPrimitives.ReadUInt64LittleEndian(block);
            float expiry = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(block.Slice(8)));
            if (id == 0UL || !IsFinite(expiry))
                return false;

            enemyNetworkObjectId = id;
            expiryServerTime = expiry;
            return true;
        }

        /// <summary>Range and default of the <c>Blind Seconds</c> key.</summary>
        internal const float BlindSecondsMin = 0.5f, BlindSecondsMax = 10f, DefaultBlindSeconds = 1f;

        /// <summary>The host resends a blind only once its expiry has moved this far past the one the
        /// victim already has.</summary>
        internal const float MinBlindResendSeconds = 0.2f;

        /// <summary>A received expiry may lie at most <see cref="BlindSecondsMax"/> plus this ahead of
        /// the victim's estimate of the server clock; further is clamped.</summary>
        internal const float BlindExpiryLeewaySeconds = 1f;

        /// <summary>The victim's status line, worded like the vanilla steam valve's
        /// ("VISIBILITY LOW!\n\nSteam leak detected in area").</summary>
        internal const string BlindStatusText = "VISIBILITY LOW!\n\nExtinguisher spray";

        /// <summary>[0.5, 10] seconds; NaN or infinite takes the 1 s default.</summary>
        internal static float ClampBlindSeconds(float v) =>
            IsFinite(v) ? Clamp(v, BlindSecondsMin, BlindSecondsMax, DefaultBlindSeconds) : DefaultBlindSeconds;

        /// <summary><paramref name="expiry"/>, at most <see cref="BlindSecondsMax"/> +
        /// <see cref="BlindExpiryLeewaySeconds"/> after <paramref name="now"/>.</summary>
        internal static float ClampBlindExpiry(float expiry, float now) =>
            Math.Min(expiry, now + BlindSecondsMax + BlindExpiryLeewaySeconds);

        /// <summary>
        /// Whether a spray hit blinds this player, first match wins: the host's key off, the holder,
        /// not controlled, dead; else <see cref="BlindTargetVerdict.Accept"/>. The host asks this even
        /// though its sweep already skips the holder, the dead and the uncontrolled.
        /// </summary>
        internal static BlindTargetVerdict EvaluateBlindTarget(bool enabled, bool isHolder, bool isControlled, bool isDead)
        {
            if (!enabled)
                return BlindTargetVerdict.Disabled;
            if (isHolder)
                return BlindTargetVerdict.Holder;
            if (!isControlled)
                return BlindTargetVerdict.NotControlled;
            if (isDead)
                return BlindTargetVerdict.Dead;
            return BlindTargetVerdict.Accept;
        }

        /// <summary>Writes one Blind v2 payload into the first <see cref="BlindPayloadBytes"/> of
        /// <paramref name="destination"/>; false, writing nothing, when it is null, shorter, or non-finite.</summary>
        internal static bool EncodeBlindPayload(
            byte[] destination, ulong victimClientId, float expiryServerTime, ExtinguisherVec3 sourceWorld = default)
        {
            if (destination == null || destination.Length < BlindPayloadBytes
                || !IsFinite(expiryServerTime) || !sourceWorld.IsFinite)
                return false;

            Span<byte> block = new Span<byte>(destination, 0, BlindPayloadBytes);
            BinaryPrimitives.WriteUInt64LittleEndian(block, victimClientId);
            BinaryPrimitives.WriteInt32LittleEndian(block.Slice(8), BitConverter.SingleToInt32Bits(expiryServerTime));
            BinaryPrimitives.WriteInt32LittleEndian(block.Slice(12), BitConverter.SingleToInt32Bits(sourceWorld.X));
            BinaryPrimitives.WriteInt32LittleEndian(block.Slice(16), BitConverter.SingleToInt32Bits(sourceWorld.Y));
            BinaryPrimitives.WriteInt32LittleEndian(block.Slice(20), BitConverter.SingleToInt32Bits(sourceWorld.Z));
            return true;
        }

        /// <summary>Reads one Blind v2 payload of <paramref name="length"/> bytes.</summary>
        internal static bool TryDecodeBlindPayload(
            byte[] source, int length, out ulong victimClientId, out float expiryServerTime, out ExtinguisherVec3 sourceWorld)
        {
            victimClientId = 0UL;
            expiryServerTime = 0f;
            sourceWorld = default;
            if (source == null || length != BlindPayloadBytes || source.Length < BlindPayloadBytes)
                return false;

            ReadOnlySpan<byte> block = new ReadOnlySpan<byte>(source, 0, BlindPayloadBytes);
            ulong victim = BinaryPrimitives.ReadUInt64LittleEndian(block);
            float expiry = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(block.Slice(8)));
            float sx = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(block.Slice(12)));
            float sy = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(block.Slice(16)));
            float sz = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(block.Slice(20)));
            var pos = new ExtinguisherVec3(sx, sy, sz);
            if (!IsFinite(expiry) || !pos.IsFinite)
                return false;

            victimClientId = victim;
            expiryServerTime = expiry;
            sourceWorld = pos;
            return true;
        }

        /// <summary>Convenience overload ignoring the source world position.</summary>
        internal static bool TryDecodeBlindPayload(
            byte[] source, int length, out ulong victimClientId, out float expiryServerTime)
        {
            return TryDecodeBlindPayload(source, length, out victimClientId, out expiryServerTime, out _);
        }

        /// <summary>The range <see cref="EndRadius"/> was measured at: the flame thrower's.</summary>
        private const float ConeReferenceRangeMetres = 8f;
        /// <summary>A request's direction counts as a unit view direction within 0.8 to 1.2 long.</summary>
        private const float MinDirectionSqrMagnitude = 0.64f, MaxDirectionSqrMagnitude = 1.44f;
        /// <summary>An agent speed within this of our own write is still our write.</summary>
        private const float SpeedMatchTolerance = 1e-4f;
        private const double MinNormalizableLength = 1e-6;

        /// <summary>[1, 120] seconds; NaN takes the 12 s default.</summary>
        internal static float ClampChargeSeconds(float v) =>
            Clamp(v, MinChargeSeconds, MaxChargeSeconds, DefaultChargeSeconds);

        /// <summary>[2, 12] metres; NaN takes the 8 m default.</summary>
        internal static float ClampRangeMetres(float v) =>
            Clamp(v, MinRangeMetres, MaxRangeMetres, DefaultRangeMetres);

        /// <summary>[0.1, 1]; NaN takes the 0.5 default. Never above 1, so a slow cannot speed up.</summary>
        internal static float ClampSlowMultiplier(float v) =>
            Clamp(v, MinSlowMultiplier, MaxSlowMultiplier, DefaultSlowMultiplier);

        /// <summary>[0.5, 15] seconds; NaN takes the 3 s default.</summary>
        internal static float ClampSlowSeconds(float v) =>
            Clamp(v, MinSlowSeconds, MaxSlowSeconds, DefaultSlowSeconds);

        // Spray look (#675, W7-X2). Presentation only: the host's cone (EndRadiusFor) never reads these.
        // The Unity side (ExtinguisherContentAssets) sets every one of them explicitly, so the cloud no
        // longer inherits the steam valve's own size, colour or alpha.

        /// <summary>Per-player thickness of the spray cloud: multiplies the particle rate and count.</summary>
        internal const float SprayDensityMin = 0.25f, SprayDensityMax = 3f, DefaultSprayDensity = 1f;

        /// <summary>Per-player aim blend: 0 = the cloud follows the camera aim, 1 = the nozzle model.</summary>
        internal const float SprayFollowsNozzleMin = 0f, SprayFollowsNozzleMax = 1f, DefaultSprayFollowsNozzle = 0.25f;

        /// <summary>The cloud's start size range in metres, at density 1.</summary>
        internal const float CloudStartSizeMin = 0.45f, CloudStartSizeMax = 0.85f;

        // Cool grey for the visible spray and residual puffs. Shaders reading vertex colour
        // also get the lifetime fade. HDRP/Unlit reads a single tint from the material.
        internal static readonly ExtinguisherRgba CloudStartColorA = new ExtinguisherRgba(0.38f, 0.41f, 0.45f, 0.14f);
        internal static readonly ExtinguisherRgba CloudStartColorB = new ExtinguisherRgba(0.29f, 0.32f, 0.36f, 0.09f);
        internal const float CloudMaterialAlpha = 0.085f;

        // The status marker and local blindness veil keep their original additive look.
        internal static readonly ExtinguisherRgba MistStartColorA = new ExtinguisherRgba(0.94f, 0.95f, 0.97f, 0.78f);
        internal static readonly ExtinguisherRgba MistStartColorB = new ExtinguisherRgba(0.80f, 0.82f, 0.86f, 0.62f);
        internal const float MistMaterialAlpha = 0.19f, VeilMaterialAlpha = 0.05f;

        /// <summary>The cloud's colour over lifetime is white; its alpha keys fade the cloud only on shaders that read
        /// vertex colour (the fallback built-in shaders). On the HDRP/Unlit clone the size curve's shrink to 0 does it.</summary>
        internal static readonly ExtinguisherCurveKey[] CloudAlphaOverLifetime =
        {
            new ExtinguisherCurveKey(0f, 0f), new ExtinguisherCurveKey(0.1f, 1f),
            new ExtinguisherCurveKey(0.6f, 0.85f), new ExtinguisherCurveKey(1f, 0f)
        };

        /// <summary>Particles per second and the particle cap at density 1.</summary>
        internal const float CloudBaseRate = 260f;
        internal const int CloudBaseMaxParticles = 750;

        /// <summary>The drawn cone is this much wider than the hit cone, so the cloud reads as a wide billowing plume.</summary>
        internal const float CloudConeWidening = 1.65f;

        /// <summary>Lingering vanilla-steam puff banks spawned along the spray / against surfaces.</summary>
        internal const float LingeringCloudSpawnIntervalSeconds = 0.22f;
        internal const float LingeringCloudEmitSeconds = 0.55f;
        internal const float LingeringCloudLifetimeMin = 2.2f;
        internal const float LingeringCloudLifetimeMax = 3.0f;
        internal const float LingeringCloudRadius = 1.2f;
        internal const int LingeringCloudMaxLive = 20;
        internal const float LingeringCloudBaseRate = 24f;
        internal const int LingeringCloudMaxParticles = 36;

        /// <summary>The size-over-lifetime multiplier at birth; it grows to <see cref="CloudSizeGrowth"/> (see <see cref="CloudSizeOverLifetime"/>).</summary>
        internal const float CloudSizeBirthScale = 0.5f;

        /// <summary>Bounds of <see cref="CloudSizeGrowth"/>.</summary>
        internal const float CloudSizeGrowthMin = 1.5f, CloudSizeGrowthMax = 8f;

        /// <summary>The mean of the cloud's start size range.</summary>
        internal const float CloudMeanStartSize = (CloudStartSizeMin + CloudStartSizeMax) * 0.5f;

        /// <summary>[0.25, 3]; NaN or infinite takes the default 1.</summary>
        internal static float ClampSprayDensity(float v) =>
            IsFinite(v) ? Clamp(v, SprayDensityMin, SprayDensityMax, DefaultSprayDensity) : DefaultSprayDensity;

        /// <summary>[0, 1]; NaN or infinite takes the default 0.25.</summary>
        internal static float ClampSprayFollowsNozzle(float v) =>
            IsFinite(v) ? Clamp(v, SprayFollowsNozzleMin, SprayFollowsNozzleMax, DefaultSprayFollowsNozzle)
                : DefaultSprayFollowsNozzle;

        /// <summary>Cloud particles per second at <paramref name="density"/> (clamped).</summary>
        internal static float CloudEmissionRate(float density) => CloudBaseRate * ClampSprayDensity(density);

        /// <summary>Cloud particle cap at <paramref name="density"/> (clamped), rounded up.</summary>
        internal static int CloudMaxParticles(float density) =>
            (int)Math.Ceiling(CloudBaseMaxParticles * (double)ClampSprayDensity(density));

        /// <summary>The drawn cone's end radius for a hit cone ending at <paramref name="endRadius"/>.</summary>
        internal static float CloudVisualEndRadius(float endRadius) => endRadius * CloudConeWidening;

        /// <summary>The peak size multiplier, reached at <see cref="CloudSizeShrinkStart"/>, so the far end of the
        /// cloud fills the drawn cone: 1.5 x the visual end radius over the mean start size, in [1.5, 8].</summary>
        internal static float CloudSizeGrowth(float visualEndRadius) =>
            Clamp(visualEndRadius * 1.5f / CloudMeanStartSize, CloudSizeGrowthMin, CloudSizeGrowthMax, CloudSizeGrowthMin);

        /// <summary>Where on a cloud particle's life the size starts shrinking to 0.</summary>
        internal const float CloudSizeShrinkStart = 0.8f;

        /// <summary>The cloud's size multiplier over a particle's life: grows from <see cref="CloudSizeBirthScale"/>
        /// to <see cref="CloudSizeGrowth"/> at <see cref="CloudSizeShrinkStart"/>, then shrinks to 0 at death.
        /// HDRP/Unlit ignores particle colour, so size is the only fade a clone of the vanilla steam has.</summary>
        internal static ExtinguisherCurveKey[] CloudSizeOverLifetime(float visualEndRadius) =>
            new[]
            {
                new ExtinguisherCurveKey(0f, CloudSizeBirthScale),
                new ExtinguisherCurveKey(CloudSizeShrinkStart, CloudSizeGrowth(visualEndRadius)),
                new ExtinguisherCurveKey(1f, 0f)
            };

        // The veil: the victim-local cloud around the camera (same look family as the spray cloud).

        /// <summary>How far ahead of the camera the veil's emitter sits, and its sphere's radius.</summary>
        internal const float VeilDistanceMetres = 0.8f, VeilSphereRadius = 0.5f;
        internal const float VeilStartSizeMin = 1.4f, VeilStartSizeMax = 2.4f;
        internal const float VeilLifetimeMin = 0.9f, VeilLifetimeMax = 1.4f;
        internal const float VeilSpeedMin = 0.05f, VeilSpeedMax = 0.3f;

        /// <summary>Veil particles per second and cap at density 1.</summary>
        internal const float VeilBaseRate = 70f;
        internal const int VeilBaseMaxParticles = 160;

        /// <summary>The veil's size multiplier over a particle's life: grows in and shrinks to 0 at death.
        /// HDRP/Unlit ignores particle colour, so size is the only fade a clone of the vanilla steam has.</summary>
        internal static readonly ExtinguisherCurveKey[] VeilSizeOverLifetime =
        {
            new ExtinguisherCurveKey(0f, 0.3f), new ExtinguisherCurveKey(0.3f, 1f),
            new ExtinguisherCurveKey(0.8f, 1.1f), new ExtinguisherCurveKey(1f, 0f)
        };

        /// <summary>The veil renderer's max particle size, as a screen fraction: particles this close to the
        /// camera must not be capped at the vanilla half screen.</summary>
        internal const float VeilMaxParticleSize = 1f;

        internal static readonly ExtinguisherRgba VeilStartColorA = new ExtinguisherRgba(0.94f, 0.95f, 0.97f, 0.85f);
        internal static readonly ExtinguisherRgba VeilStartColorB = new ExtinguisherRgba(0.80f, 0.82f, 0.86f, 0.70f);

        internal static readonly ExtinguisherCurveKey[] VeilAlphaOverLifetime =
        {
            new ExtinguisherCurveKey(0f, 0f), new ExtinguisherCurveKey(0.2f, 1f),
            new ExtinguisherCurveKey(0.7f, 0.9f), new ExtinguisherCurveKey(1f, 0f)
        };

        /// <summary>Veil particles per second at <paramref name="density"/> (clamped).</summary>
        internal static float VeilEmissionRate(float density) => VeilBaseRate * ClampSprayDensity(density);

        /// <summary>Veil particle cap at <paramref name="density"/> (clamped), rounded up.</summary>
        internal static int VeilMaxParticles(float density) =>
            (int)Math.Ceiling(VeilBaseMaxParticles * (double)ClampSprayDensity(density));

        /// <summary>A blend whose length is below this has cancelled out (near-opposite vectors).</summary>
        private const float MinBlendLength = 0.01f;

        /// <summary>
        /// The direction the spray cloud is drawn along: the unit <paramref name="aim"/> blended toward the
        /// unit <paramref name="nozzleForward"/> by the clamped <paramref name="followsNozzle"/> weight, then
        /// normalised. A zero or non-finite nozzle forward, or a blend that cancels out, gives the unit aim; a
        /// zero or non-finite aim gives zero (the caller then places the cloud without turning it).
        /// </summary>
        internal static ExtinguisherVec3 BlendSprayDirection(ExtinguisherVec3 aim, ExtinguisherVec3 nozzleForward, float followsNozzle)
        {
            if (!TryNormalize(aim, out ExtinguisherVec3 aimUnit))
                return default;

            float weight = ClampSprayFollowsNozzle(followsNozzle);
            if (weight <= 0f || !TryNormalize(nozzleForward, out ExtinguisherVec3 nozzleUnit))
                return aimUnit;

            ExtinguisherVec3 blend = ExtinguisherVec3.Add(
                ExtinguisherVec3.Scale(aimUnit, 1f - weight), ExtinguisherVec3.Scale(nozzleUnit, weight));
            if (blend.SqrMagnitude < MinBlendLength * MinBlendLength || !TryNormalize(blend, out ExtinguisherVec3 unit))
                return aimUnit;
            return unit;
        }

        /// <summary>
        /// The server's exact charge after <paramref name="deltaSeconds"/> of spraying: a full
        /// <see cref="ChargeUnits"/> lasts the clamped <paramref name="chargeSeconds"/>. It never
        /// increases, because nothing may refill an extinguisher: a non-positive or NaN delta leaves
        /// it unchanged, and the result is floored at 0 (a NaN charge reads empty).
        /// </summary>
        internal static float Drain(float exactUnits, float deltaSeconds, float chargeSeconds)
        {
            if (!(deltaSeconds > 0f))
                return exactUnits;
            if (!(exactUnits > 0f))
                return 0f;

            double perSecond = ChargeUnits / (double)ClampChargeSeconds(chargeSeconds);
            double next = exactUnits - perSecond * deltaSeconds;
            return next > 0.0 ? (float)next : 0f;
        }

        /// <summary>The exact charge as the persisted magazine: rounded up, so any charge left can
        /// still spray, and clamped to [0, <see cref="ChargeUnits"/>]; NaN is 0.</summary>
        internal static int ToMagazine(float exactUnits)
        {
            if (!(exactUnits > 0f))
                return 0;
            if (exactUnits >= ChargeUnits)
                return ChargeUnits;
            return (int)Math.Ceiling(exactUnits);
        }

        /// <summary>The meter's fill, units over <see cref="ChargeUnits"/>, clamped to [0, 1].</summary>
        internal static float Fill01(int units)
        {
            if (units <= 0)
                return 0f;
            if (units >= ChargeUnits)
                return 1f;
            return units / (float)ChargeUnits;
        }

        /// <summary>The meter's percentage: 0 only when empty, otherwise rounded up into [1, 100], so
        /// the last drops never read 0 % while the extinguisher can still spray.</summary>
        internal static int Percent(int units)
        {
            if (units <= 0)
                return 0;
            if (units >= ChargeUnits)
                return 100;
            int percent = (units * 100 + ChargeUnits - 1) / ChargeUnits;
            return percent < 1 ? 1 : percent;
        }

        /// <summary>The cone's end radius at <paramref name="range"/> (clamped): the flame thrower's
        /// <see cref="EndRadius"/> scaled from its 8 m, so a longer cone keeps the same angle.</summary>
        internal static float EndRadiusFor(float range) =>
            EndRadius * ClampRangeMetres(range) / ConeReferenceRangeMetres;

        /// <summary>
        /// The flame thrower's truncated cone test (<c>FlamethrowerStreamDriver.IsPointInsideCone</c>):
        /// the point's distance along the axis lies in [0, range], and its distance off the axis is
        /// within the radius there, from <see cref="MuzzleRadius"/> at the nozzle to
        /// <see cref="EndRadiusFor"/> at the range. The direction is normalised here too, so a
        /// near-unit aim the server accepted cannot stretch the cone; a zero or non-finite input is
        /// outside.
        /// </summary>
        internal static bool IsInsideCone(ExtinguisherVec3 origin, ExtinguisherVec3 unitDir, ExtinguisherVec3 point, float range)
        {
            if (!origin.IsFinite || !point.IsFinite || !TryNormalize(unitDir, out ExtinguisherVec3 dir))
                return false;

            float reach = ClampRangeMetres(range);
            ExtinguisherVec3 delta = ExtinguisherVec3.Sub(point, origin);
            float along = ExtinguisherVec3.Dot(delta, dir);
            if (!(along >= -PointBlankTolerance) || along > reach)
                return false;

            float alongClamped = along < 0f ? 0f : along;
            float radius = MuzzleRadius + (EndRadiusFor(reach) - MuzzleRadius) * (alongClamped / reach);
            ExtinguisherVec3 lateral = ExtinguisherVec3.Sub(delta, ExtinguisherVec3.Scale(dir, along));
            return lateral.SqrMagnitude <= radius * radius;
        }

        /// <summary>A sweep candidate counts only when it is inside the cone, nothing solid stands
        /// between the nozzle and it (the spray does not pass through walls), and it is alive.</summary>
        internal static bool AcceptsTarget(bool insideCone, bool occluded, bool alive) =>
            insideCone && !occluded && alive;

        /// <summary>
        /// A request's aim is usable: every component finite, <paramref name="dir"/> of squared length
        /// 0.64 to 1.44, and <paramref name="origin"/> within <see cref="MaxAimOriginDistance"/> of
        /// <paramref name="serverEye"/>, where the server sees the holder's eye, so a client cannot
        /// spray from somewhere it is not.
        /// </summary>
        internal static bool ValidateAim(ExtinguisherVec3 origin, ExtinguisherVec3 dir, ExtinguisherVec3 serverEye)
        {
            if (!origin.IsFinite || !dir.IsFinite || !serverEye.IsFinite)
                return false;

            float lengthSquared = dir.SqrMagnitude;
            if (!(lengthSquared >= MinDirectionSqrMagnitude) || !(lengthSquared <= MaxDirectionSqrMagnitude))
                return false;

            float offsetSquared = ExtinguisherVec3.Sub(origin, serverEye).SqrMagnitude;
            return offsetSquared <= MaxAimOriginDistance * MaxAimOriginDistance;
        }

        /// <summary>
        /// The server's verdict on one Use message; the first failing check names it: not the holder,
        /// holder invalid, then for a start only: bad aim, empty, rate limited. A stop from the valid
        /// holder is always accepted (empty, bad aim and the rate limit do not apply), so a release
        /// can never leave a spray running. The caller records <paramref name="now"/> as
        /// <paramref name="lastUseMessageTime"/> for every accepted Use; a NaN time never locks the
        /// weapon.
        /// </summary>
        internal static ExtinguisherUseVerdict EvaluateUse(
            bool senderIsHolder, bool holderValid, bool aimValid, bool wantsSpray, int chargeUnits,
            float now, float lastUseMessageTime)
        {
            if (!senderIsHolder)
                return ExtinguisherUseVerdict.NotHolder;
            if (!holderValid)
                return ExtinguisherUseVerdict.HolderInvalid;
            if (!wantsSpray)
                return ExtinguisherUseVerdict.Accepted;
            if (!aimValid)
                return ExtinguisherUseVerdict.BadAim;
            if (chargeUnits <= 0)
                return ExtinguisherUseVerdict.Empty;
            if (now - lastUseMessageTime < MinUseMessageSeconds)
                return ExtinguisherUseVerdict.RateLimited;
            return ExtinguisherUseVerdict.Accepted;
        }

        /// <summary>
        /// The server's per-frame stop check for a spraying weapon; first match wins: the holder's
        /// named loss (<paramref name="holderLostReason"/>, passed through), an invalid holder, an
        /// empty charge, then no Aim for more than <see cref="AimTimeoutSeconds"/> (a NaN gap times
        /// out, since stopping is the safe answer). <see cref="ExtinguisherStopReason.None"/> while
        /// not spraying or while everything holds.
        /// </summary>
        internal static ExtinguisherStopReason ServerTickStop(
            bool spraying, int chargeUnits, bool holderValid, ExtinguisherStopReason holderLostReason,
            float now, float lastAimTime)
        {
            if (!spraying)
                return ExtinguisherStopReason.None;
            if (holderLostReason != ExtinguisherStopReason.None)
                return holderLostReason;
            if (!holderValid)
                return ExtinguisherStopReason.HolderInvalid;
            if (chargeUnits <= 0)
                return ExtinguisherStopReason.Empty;
            if (!(now - lastAimTime <= AimTimeoutSeconds))
                return ExtinguisherStopReason.AimTimeout;
            return ExtinguisherStopReason.None;
        }

        /// <summary>
        /// The State reader's sanitiser: the charge clamped to [0, <see cref="ChargeUnits"/>], no
        /// spray at zero charge, a non-finite origin zeroed and the spray off, and the direction
        /// renormalised (one that cannot be becomes zero and the spray off). A peer therefore never
        /// presents a spray it could not draw.
        /// </summary>
        internal static ExtinguisherSnapshot SanitizeSnapshot(ExtinguisherSnapshot s)
        {
            if (s.ChargeUnits < 0)
                s.ChargeUnits = 0;
            else if (s.ChargeUnits > ChargeUnits)
                s.ChargeUnits = ChargeUnits;
            if (s.ChargeUnits == 0)
                s.Spraying = false;

            if (!s.Origin.IsFinite)
            {
                s.Origin = default;
                s.Spraying = false;
            }

            if (TryNormalize(s.Direction, out ExtinguisherVec3 unit))
            {
                s.Direction = unit;
            }
            else
            {
                s.Direction = default;
                s.Spraying = false;
            }

            return s;
        }

        /// <summary>When the next State heartbeat is due.</summary>
        internal static float NextHeartbeat(bool spraying, float now) =>
            now + (spraying ? StateHeartbeatSprayingSeconds : StateHeartbeatIdleSeconds);

        /// <summary>
        /// The slow's write, run after the species' own <c>Update</c> has set the agent's speed and
        /// before the NavMesh agent moves. Records the species' value in <see cref="SlowSpeedState.Raw"/>
        /// and returns it times the clamped <paramref name="multiplier"/>, which never raises it (0
        /// stays 0). A negative or non-finite speed is left alone and nothing is applied. When the
        /// previous write was never restored and the agent still carries it, the stored
        /// <see cref="SlowSpeedState.Raw"/> stays the species' value, so a missed restore cannot slow
        /// the slowed speed again.
        /// </summary>
        internal static float EnforceSpeed(ref SlowSpeedState s, float observedSpeed, float multiplier)
        {
            if (!(observedSpeed >= 0f) || float.IsInfinity(observedSpeed))
            {
                s.Applied = false;
                return observedSpeed;
            }

            float raw = s.Applied && Math.Abs(observedSpeed - s.Written) <= SpeedMatchTolerance
                ? s.Raw
                : observedSpeed;
            float written = raw * ClampSlowMultiplier(multiplier);
            if (written > raw)
                written = raw;

            s.Raw = raw;
            s.Written = written;
            s.Applied = true;
            return written;
        }

        /// <summary>
        /// The restore after the NavMesh move: true only when a slowed value was applied and the agent
        /// still carries it, and then <paramref name="restore"/> is the species' own value, so a
        /// species that reads its speed back next frame (<c>ForestGiantAI</c>, <c>SpringManAI</c>,
        /// <c>JesterAI</c>) never compounds the slow. When another writer changed the speed since,
        /// false and <paramref name="restore"/> is the observed value: theirs stands. The applied flag
        /// clears either way.
        /// </summary>
        internal static bool TryRestoreSpeed(ref SlowSpeedState s, float observedSpeed, out float restore)
        {
            bool ours = s.Applied && Math.Abs(observedSpeed - s.Written) <= SpeedMatchTolerance;
            s.Applied = false;
            restore = ours ? s.Raw : observedSpeed;
            return ours;
        }

        /// <summary>The unit vector along <paramref name="v"/>; false, and zero, when it is not finite
        /// or too short to have a direction.</summary>
        internal static bool TryNormalize(ExtinguisherVec3 v, out ExtinguisherVec3 unit)
        {
            if (v.IsFinite)
            {
                // In double: a finite float squared cannot overflow it.
                double length = Math.Sqrt((double)v.X * v.X + (double)v.Y * v.Y + (double)v.Z * v.Z);
                if (length > MinNormalizableLength)
                {
                    unit = new ExtinguisherVec3((float)(v.X / length), (float)(v.Y / length), (float)(v.Z / length));
                    return true;
                }
            }

            unit = default;
            return false;
        }

        /// <summary>Neither NaN nor infinite.</summary>
        internal static bool IsFinite(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value);

        /// <summary>[min, max], with NaN taking <paramref name="fallback"/>.</summary>
        private static float Clamp(float value, float min, float max, float fallback)
        {
            if (float.IsNaN(value))
                return fallback;
            if (value < min)
                return min;
            return value > max ? max : value;
        }
    }

    /// <summary>Host-only table of monsters blinded by Fire Extinguisher spray (pure BCL).</summary>
    internal sealed class HostMonsterBlindTable
    {
        private struct Entry
        {
            public float Expiry;
            public bool Sent;
            public float SentExpiry;
        }

        private readonly Dictionary<ulong, Entry> _entries = new Dictionary<ulong, Entry>();
        private readonly List<ulong> _pruned = new List<ulong>();

        internal int Count => _entries.Count;

        internal bool Mark(ulong enemyId, float now, float seconds, out float expiry)
        {
            if (enemyId == 0UL || !ExtinguisherRules.IsFinite(now))
            {
                expiry = 0f;
                return false;
            }

            float marked = now + ExtinguisherRules.ClampMonsterBlindSeconds(seconds);
            bool known = _entries.TryGetValue(enemyId, out Entry entry);
            if (!known || marked > entry.Expiry)
                entry.Expiry = marked;
            expiry = entry.Expiry;

            bool due = !entry.Sent || entry.Expiry - entry.SentExpiry >= ExtinguisherRules.MinMonsterBlindResendSeconds;
            if (due)
            {
                entry.Sent = true;
                entry.SentExpiry = entry.Expiry;
            }

            _entries[enemyId] = entry;
            return due;
        }

        internal void Prune(float now)
        {
            if (_entries.Count == 0)
                return;
            _pruned.Clear();
            foreach (KeyValuePair<ulong, Entry> pair in _entries)
            {
                if (!(now < pair.Value.Expiry))
                    _pruned.Add(pair.Key);
            }
            for (int i = 0; i < _pruned.Count; i++)
                _entries.Remove(_pruned[i]);
            _pruned.Clear();
        }

        internal void Clear() => _entries.Clear();
    }

    /// <summary>Peer-side table of currently blinded monsters (every peer receives broadcasts).</summary>
    internal sealed class PeerMonsterBlindTable
    {
        private readonly Dictionary<ulong, float> _expiries = new Dictionary<ulong, float>();

        internal int Count => _expiries.Count;

        internal bool Apply(ulong enemyId, float expiry, float now)
        {
            if (enemyId == 0UL || !ExtinguisherRules.IsFinite(expiry) || !ExtinguisherRules.IsFinite(now) || !(expiry > now))
                return false;
            float clamped = Math.Min(expiry, now + ExtinguisherRules.MaxMonsterBlindSeconds + 1f);
            if (_expiries.TryGetValue(enemyId, out float existing) && !(clamped > existing))
                return true;
            _expiries[enemyId] = clamped;
            return true;
        }

        internal bool IsBlinded(ulong enemyId, float now) =>
            enemyId != 0UL && _expiries.TryGetValue(enemyId, out float expiry) && now < expiry;

        internal void CopyIdsTo(List<ulong> destination)
        {
            destination.Clear();
            foreach (ulong id in _expiries.Keys)
                destination.Add(id);
        }

        internal void Remove(ulong enemyId) => _expiries.Remove(enemyId);

        internal void Clear() => _expiries.Clear();
    }
}
