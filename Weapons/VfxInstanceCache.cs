using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Live-instance bookkeeping shared by the weapon VFX spawners: a capped list of live
    /// hierarchies, oldest-first eviction, retirement on death or on a backstop lifetime, optional
    /// reuse through a per-prefab pool, and a teardown that leaves nothing behind.
    ///
    /// <b>Why this is one class instead of two copies.</b> <see cref="WeaponMuzzleFlash"/> and
    /// <see cref="WeaponImpactEffects"/> each grew the same list/cap/lifetime/IsAlive/StopAll
    /// machinery, differing only in constants — and every rule in it was paid for by an in-game
    /// incident (the 2026-07-30 FPS collapse, the 2026-07-31 probe finding 41 dead flashes idling
    /// after ceasefire). Two copies already meant fixing each lesson twice; the impact-material work
    /// adds spark and decal caches on top. Extracted before the third copy, deliberately.
    ///
    /// <b>What stays with the callers.</b> Only lifetime bookkeeping lives here. Placement,
    /// orientation, parenting, layer, scale and which systems to replay are all effect-specific and
    /// stay where they are — this class never looks inside a hierarchy except to ask whether any
    /// system is still alive.
    ///
    /// <b>Pooling is per-entry, not per-cache.</b> An entry with no <see cref="Entry.PoolKey"/> is
    /// destroyed on retirement, on exactly the path it took before this extraction. That is what
    /// keeps the muzzle flash — which carries an in-game verdict — byte-for-byte unchanged in
    /// behaviour while the impact cache reuses hierarchies.
    ///
    /// <b>Parking instead of deactivating (#680 K), opt-in per cache.</b> A cache built with
    /// <c>keepPooledActive</c> never deactivates what it banks: the hierarchy is parked, its systems
    /// stopped and cleared, under an active hidden root far below the world, and a rent hands it
    /// back still active. <c>SetActive(true)</c> on a rented muzzle flash measured 90-150 ms a shot
    /// while every other part of the reuse cost under 0.2 ms, so the muzzle cache parks; the impact
    /// and bullet-hole caches keep deactivating.
    /// </summary>
    internal sealed class VfxInstanceCache
    {
        /// <summary>One live (or pooled) hierarchy and everything retirement needs to know about it.</summary>
        internal sealed class Entry
        {
            public GameObject Instance;
            public float ExpiresAt;

            /// <summary>Cached at spawn so retirement never re-walks the hierarchy. Null means
            /// backstop-only retirement: the entry lives until <see cref="ExpiresAt"/> whether or
            /// not anything is still emitting (the bullet-hole decals, which have no particles).</summary>
            public ParticleSystem[] Systems;

            /// <summary>Prefab this was cloned from, and the pool bucket it returns to. Null means
            /// "never pool this" — it is destroyed on retirement instead.</summary>
            public string PoolKey;

            /// <summary>The prefab's authored scale, captured before any per-shot scaling, so a
            /// reused instance starts from the authored size rather than compounding.</summary>
            public Vector3 BaseScale;

            /// <summary>Optional effect-owned state. The cache never reads it; callers can keep
            /// renderer/property-block data beside a pooled hierarchy without a parallel map.</summary>
            public object State;
        }

        private readonly int _maxLive;
        private readonly int _maxPooled;
        private readonly bool _keepPooledActive;
        private readonly List<Entry> _live;
        private readonly Dictionary<string, Stack<Entry>> _pool;
        private int _pooledCount;

        /// <summary>Where a keep-active cache parks (#680 K): the root's world position, far below
        /// any playable space and any camera's far plane.</summary>
        private static readonly Vector3 ParkingPosition = new Vector3(0f, -10000f, 0f);

        private const string ParkingRootName = "Y4NGZWeaponVfxParking";

        /// <summary>Built on first use, see <see cref="EnsureParkingRoot"/>.</summary>
        private Transform _parkingRoot;

        /// <summary>Advanced by every <see cref="StopAll"/>. The round-start prewarm spreads its
        /// clones over several frames (#680 K) and stops the moment this moves: a round end or a
        /// disconnect emptied the pool it was filling, and the next round start warms again.</summary>
        internal int Epoch { get; private set; }

        /// <param name="maxLive">Hard ceiling on simultaneous live instances across every weapon and
        /// every player. Reaching it retires the oldest, which is the one already faded to nothing.</param>
        /// <param name="maxPooled">Ceiling on retained instances. Zero disables pooling entirely,
        /// and then every entry is destroyed on retirement.</param>
        /// <param name="keepPooledActive">Park banked hierarchies active instead of deactivating
        /// them (#680 K), so a rent never pays a <c>SetActive(true)</c>; see <see cref="Release"/>.
        /// Ignored without pooling.</param>
        internal VfxInstanceCache(int maxLive, int maxPooled = 0, bool keepPooledActive = false)
        {
            _maxLive = maxLive;
            _maxPooled = maxPooled;
            _keepPooledActive = keepPooledActive && maxPooled > 0;
            _live = new List<Entry>(maxLive);
            _pool = maxPooled > 0 ? new Dictionary<string, Stack<Entry>>() : null;
        }

        /// <summary>The active hidden root a keep-active cache parks under, built on first use and
        /// again if something destroyed it; null for a cache that deactivates. A clone instantiated
        /// under it is active from its <c>Instantiate</c>, which is where the round-start prewarm
        /// wants a flash's one activation to land.</summary>
        internal Transform ParkingRoot => _keepPooledActive ? EnsureParkingRoot() : null;

        internal int LiveCount => _live.Count;

        /// <summary>Whether <see cref="Bank"/> would keep one more hierarchy instead of destroying
        /// it. Counts banked entries a scene load may since have destroyed, so it errs towards no.</summary>
        internal bool PoolHasRoom => _pool != null && _pooledCount < _maxPooled;

        /// <summary>Banked hierarchies of one prefab that still exist. Allocation-free: a
        /// <see cref="Stack{T}"/> enumerates through its struct enumerator.</summary>
        internal int PooledCount(string poolKey)
        {
            if (_pool == null || string.IsNullOrEmpty(poolKey) || !_pool.TryGetValue(poolKey, out Stack<Entry> available))
                return 0;

            int count = 0;
            foreach (Entry entry in available)
            {
                if (entry != null && entry.Instance != null)
                    count++;
            }
            return count;
        }

        /// <summary>Allocation-free indexed access for effect-specific placement rules, such as
        /// finding decals already overlapping the new contact point.</summary>
        internal Entry LiveEntryAt(int index)
        {
            return index >= 0 && index < _live.Count ? _live[index] : null;
        }

        /// <summary>Visit live entries with their remaining lifetime. The callback may update
        /// effect-specific presentation state or expire its own entry early by setting
        /// <see cref="Entry.ExpiresAt"/> (the next <see cref="RetireExpired"/> then releases it,
        /// #680), but must not add or remove entries.</summary>
        internal void VisitLive(System.Action<Entry, float> visitor)
        {
            if (visitor == null)
                return;

            float now = Time.time;
            for (int i = 0; i < _live.Count; i++)
            {
                Entry entry = _live[i];
                if (entry != null && entry.Instance != null)
                    visitor(entry, Mathf.Max(0f, entry.ExpiresAt - now));
            }
        }

        /// <summary>
        /// Make room before a caller spawns. Deliberately a separate call rather than folded into
        /// <see cref="Track"/>: evicting first means a pooled cache can hand the evicted hierarchy
        /// straight back out of <see cref="TryRent"/>, instead of cloning a new one and only then
        /// discovering it was over the cap.
        /// </summary>
        internal void EnforceCapacityForNewInstance()
        {
            while (_live.Count >= _maxLive)
            {
                Release(_live[0]);
                _live.RemoveAt(0);
            }
        }

        /// <summary>
        /// Bound how many live instances share one pool key, retiring oldest first (#180).
        ///
        /// The global cap bounds the whole cache, but a single high-RPM weapon concentrates its
        /// instances on ONE prefab: the MX16A4 at 750 RPM keeps ~6 muzzle-flash hierarchies of
        /// 10-15 particle systems each alive at once — all overlapping at the muzzle, all
        /// simulated per frame — where the Kar98K's ~62 RPM (one shot per 0.967 s bolt cycle) never
        /// holds more than 2. Retiring the oldest same-key instance before a new spawn caps that
        /// steady-state pile-up without touching any weapon whose cadence stays under the cap. The
        /// retired hierarchy lands in the pool, so the incoming <see cref="TryRent"/> immediately
        /// reuses it. The muzzle flash and its flare overlay take <see cref="TryRecycleOldest"/>
        /// instead (#680 K), which skips that round trip; the impact bursts still come through here.
        /// </summary>
        internal void EnforcePerKeyCapacityForNewInstance(string poolKey, int maxLivePerKey)
        {
            if (string.IsNullOrEmpty(poolKey) || maxLivePerKey <= 0)
                return;

            int liveForKey = 0;
            for (int i = 0; i < _live.Count; i++)
            {
                if (_live[i].PoolKey == poolKey)
                    liveForKey++;
            }

            for (int i = 0; liveForKey >= maxLivePerKey && i < _live.Count;)
            {
                if (_live[i].PoolKey != poolKey)
                {
                    i++;
                    continue;
                }

                Release(_live[i]);
                _live.RemoveAt(i);
                liveForKey--;
            }
        }

        /// <summary>
        /// Reuse the oldest live hierarchy of <paramref name="poolKey"/> IN PLACE when that key is
        /// at its live cap (#680 K), instead of retiring it and renting it straight back.
        ///
        /// At 750 RPM the MX16A4 holds its muzzle flash at the per-key cap, so EVERY shot took the
        /// <see cref="EnforcePerKeyCapacityForNewInstance"/> route: stop 10-15 systems, unparent,
        /// deactivate, bank, then pop the same hierarchy, unparent again, reparent, relayer and
        /// reactivate it. Here the entry never leaves the live list: it moves to the back of the
        /// oldest-first order with a fresh expiry, and the caller only re-places and replays it.
        /// Neither cap moves: the key's live count and the global live count are the same before
        /// and after, and an over-cap key (never expected) first retires its extras oldest-first
        /// exactly as the per-key enforcement does. Entries whose hierarchy died with its host are
        /// dropped on the way, as <see cref="RetireExpired"/> would.
        ///
        /// False (nothing changed beyond dropping dead entries) when the key is under its cap: the
        /// caller then makes room with <see cref="EnforceCapacityForNewInstance"/>, rents, and
        /// <see cref="Track"/>s as before. A recycled entry is already tracked and must not be
        /// tracked again.
        /// </summary>
        internal bool TryRecycleOldest(string poolKey, int maxLivePerKey, float lifetimeSeconds, out Entry entry)
        {
            entry = null;
            if (string.IsNullOrEmpty(poolKey) || maxLivePerKey <= 0)
                return false;

            int liveForKey = 0;
            for (int i = _live.Count - 1; i >= 0; i--)
            {
                Entry candidate = _live[i];
                if (candidate.PoolKey != poolKey)
                    continue;

                if (candidate.Instance == null)
                {
                    _live.RemoveAt(i);
                    continue;
                }

                liveForKey++;
            }

            if (liveForKey < maxLivePerKey)
                return false;

            for (int i = 0; i < _live.Count; i++)
            {
                Entry candidate = _live[i];
                if (candidate.PoolKey != poolKey)
                    continue;

                if (liveForKey > maxLivePerKey)
                {
                    Release(candidate);
                    _live.RemoveAt(i);
                    liveForKey--;
                    i--;
                    continue;
                }

                _live.RemoveAt(i);
                entry = candidate;
                entry.ExpiresAt = Time.time + lifetimeSeconds;
                _live.Add(entry);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Take a retired hierarchy for this prefab if one is banked. The expensive, invariant work —
        /// cloning, walking the particle hierarchy, taming collision — is the caller's, and only
        /// happens when this returns false.
        /// </summary>
        internal bool TryRent(string poolKey, out Entry entry)
        {
            entry = null;
            if (_pool == null || string.IsNullOrEmpty(poolKey))
                return false;

            if (!_pool.TryGetValue(poolKey, out Stack<Entry> available))
                return false;

            // Instances can be destroyed underneath us by a scene load, so a banked entry is a
            // candidate rather than a guarantee — keep popping until one survives or the bucket empties.
            while (available.Count > 0 && entry == null)
            {
                Entry candidate = available.Pop();
                _pooledCount--;
                if (candidate != null && candidate.Instance != null)
                    entry = candidate;
            }

            return entry != null;
        }

        /// <summary>Start the clock on an entry and put it on the live list.</summary>
        internal void Track(Entry entry, float lifetimeSeconds)
        {
            if (entry == null || entry.Instance == null)
                return;

            entry.ExpiresAt = Time.time + lifetimeSeconds;
            _live.Add(entry);
        }

        /// <summary>
        /// Restart the clock on an entry that is ALREADY live, and move it to the back of the
        /// oldest-first eviction order. This is what lets a caller reuse a live hierarchy in place —
        /// the bullet-hole spot-replacement path — without the entry ever leaving the live list.
        /// </summary>
        internal void Refresh(Entry entry, float lifetimeSeconds)
        {
            if (entry == null || entry.Instance == null)
                return;

            int index = _live.IndexOf(entry);
            if (index < 0)
                return;

            _live.RemoveAt(index);
            entry.ExpiresAt = Time.time + lifetimeSeconds;
            _live.Add(entry);
        }

        /// <summary>
        /// Retire on death, not just on the backstop. Every live instance is several particle systems
        /// the main thread updates per frame whether or not anything is still alive inside them —
        /// the second act of the 2026-07-30 FPS incident. Asking <c>IsAlive</c> retires an instance
        /// the moment its last system finishes, with zero visual change; the backstop stays for a
        /// system that never reports itself finished.
        /// </summary>
        internal void RetireExpired()
        {
            float now = Time.time;
            for (int i = _live.Count - 1; i >= 0; i--)
            {
                Entry entry = _live[i];
                if (entry.Instance == null)
                {
                    _live.RemoveAt(i);
                    continue;
                }

                if (now >= entry.ExpiresAt || !AnySystemAlive(entry.Systems))
                {
                    Release(entry);
                    _live.RemoveAt(i);
                }
            }
        }

        /// <summary>
        /// Bank a hierarchy that never went live (the round-start prewarm, #680 K) under exactly
        /// the retirement rules: parked or deactivated as <see cref="Release"/> does, and destroyed
        /// instead when the pool is full, so the pooled cap holds. A deactivating cache's caller
        /// deactivates it first, so unparenting it from an inactive staging root never lets it run;
        /// a keep-active cache's caller clones it under <see cref="ParkingRoot"/>, and parking stops
        /// and clears whatever its play-on-awake systems just started.
        /// </summary>
        internal void Bank(Entry entry)
        {
            Release(entry);
        }

        /// <summary>Destroy everything this cache owns, live and banked. Round-end and disconnect
        /// teardown.</summary>
        internal void StopAll()
        {
            Epoch++;
            for (int i = 0; i < _live.Count; i++)
            {
                if (_live[i].Instance != null)
                    Object.Destroy(_live[i].Instance);
            }
            _live.Clear();

            if (_pool == null)
                return;

            DestroyPooled();
            _pool.Clear();
        }

        /// <summary>Destroy every banked hierarchy and empty the buckets.</summary>
        private void DestroyPooled()
        {
            foreach (KeyValuePair<string, Stack<Entry>> bucket in _pool)
            {
                Stack<Entry> available = bucket.Value;
                while (available.Count > 0)
                {
                    Entry entry = available.Pop();
                    if (entry != null && entry.Instance != null)
                        Object.Destroy(entry.Instance);
                }
            }
            _pooledCount = 0;
        }

        /// <summary>
        /// Bank the hierarchy if it can be reused, destroy it otherwise.
        ///
        /// Stopping before hiding matters: an inactive pooled system costs no simulation or render
        /// time and is ready for a zero-allocation replay. An entry with no pool key takes the
        /// destroy path immediately and never sees that work — which is what makes this extraction a
        /// no-op for the non-pooled callers.
        ///
        /// A keep-active cache parks instead (#680 K): the hierarchy is reparented to the parking
        /// root with its authored scale at the root's origin, stays <c>activeSelf</c> and
        /// <c>activeInHierarchy</c>, and its systems are stopped and cleared AFTER the reparent. A
        /// hierarchy whose host was deactivated while it was live is re-enabled by that reparent,
        /// which restarts any play-on-awake system; stopping last means nothing ever plays at the
        /// parking spot. A stopped, cleared system holds no particles, so it has nothing to draw.
        /// </summary>
        private void Release(Entry entry)
        {
            if (entry == null || entry.Instance == null)
                return;

            if (_pool == null || string.IsNullOrEmpty(entry.PoolKey) || _pooledCount >= _maxPooled)
            {
                Object.Destroy(entry.Instance);
                return;
            }

            ParticleSystem[] systems = entry.Systems;
            if (_keepPooledActive)
            {
                // The parking root is not level geometry and survives scene loads, so this also
                // satisfies the unparent rule below.
                Transform placed = entry.Instance.transform;
                placed.SetParent(EnsureParkingRoot(), worldPositionStays: false);
                placed.localPosition = Vector3.zero;
                placed.localScale = entry.BaseScale;
                StopAndClear(systems);
            }
            else
            {
                StopAndClear(systems);

                // Unparent BEFORE banking. A pooled instance left parented to level geometry dies
                // with that geometry: the banked entry goes null while _pooledCount still counts
                // it, and once the phantom count reaches _maxPooled every Release destroys — the
                // pool silently degrades back into the Instantiate/Destroy storm it exists to
                // prevent.
                entry.Instance.transform.SetParent(null, false);
                entry.Instance.SetActive(false);
            }
            entry.ExpiresAt = 0f;

            if (!_pool.TryGetValue(entry.PoolKey, out Stack<Entry> available))
            {
                available = new Stack<Entry>();
                _pool.Add(entry.PoolKey, available);
            }

            available.Push(entry);
            _pooledCount++;
        }

        private static void StopAndClear(ParticleSystem[] systems)
        {
            if (systems == null)
                return;

            for (int i = 0; i < systems.Length; i++)
            {
                if (systems[i] != null)
                    systems[i].Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
            }
        }

        /// <summary>
        /// The parking root (#680 K): active, hidden, DontDestroyOnLoad, at
        /// <see cref="ParkingPosition"/>. It outlives scene loads, so parked hierarchies do too and
        /// only <see cref="StopAll"/> ends them; <see cref="StopAll"/> leaves the root itself in
        /// place. Only an explicit Destroy can take it, and every parked hierarchy is its child and
        /// went with it, so their banked entries are dropped before a new root is built — otherwise
        /// they would count against the pooled cap until the next <see cref="StopAll"/>.
        /// </summary>
        private Transform EnsureParkingRoot()
        {
            if (_parkingRoot != null)
                return _parkingRoot;

            if (!ReferenceEquals(_parkingRoot, null))
                DestroyPooled();

            var root = new GameObject(ParkingRootName);
            root.transform.position = ParkingPosition;
            Object.DontDestroyOnLoad(root);
            root.hideFlags = HideFlags.HideAndDontSave;
            _parkingRoot = root.transform;
            return _parkingRoot;
        }

        /// <summary>Null systems means "no death signal available" — hold the instance to its
        /// backstop rather than retiring it on the first frame.</summary>
        private static bool AnySystemAlive(ParticleSystem[] systems)
        {
            if (systems == null)
                return true;

            for (int i = 0; i < systems.Length; i++)
            {
                if (systems[i] != null && systems[i].IsAlive(false))
                    return true;
            }
            return false;
        }
    }
}
