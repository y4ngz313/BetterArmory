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
    /// </summary>
    internal sealed class VfxInstanceCache
    {
        /// <summary>One live (or pooled) hierarchy and everything retirement needs to know about it.</summary>
        internal sealed class Entry
        {
            public GameObject Instance;
            public float ExpiresAt;

            /// <summary>Cached at spawn so retirement never re-walks the hierarchy. Null means
            /// backstop-only retirement — the isolation test wants its fixed 6 s regardless of
            /// whether anything is still emitting.</summary>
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
        private readonly List<Entry> _live;
        private readonly Dictionary<string, Stack<Entry>> _pool;
        private int _pooledCount;

        /// <param name="maxLive">Hard ceiling on simultaneous live instances across every weapon and
        /// every player. Reaching it retires the oldest, which is the one already faded to nothing.</param>
        /// <param name="maxPooled">Ceiling on retained inactive instances. Zero disables pooling
        /// entirely, and then every entry is destroyed on retirement.</param>
        internal VfxInstanceCache(int maxLive, int maxPooled = 0)
        {
            _maxLive = maxLive;
            _maxPooled = maxPooled;
            _live = new List<Entry>(maxLive);
            _pool = maxPooled > 0 ? new Dictionary<string, Stack<Entry>>() : null;
        }

        internal int LiveCount => _live.Count;

        /// <summary>Allocation-free indexed access for effect-specific placement rules, such as
        /// finding decals already overlapping the new contact point.</summary>
        internal Entry LiveEntryAt(int index)
        {
            return index >= 0 && index < _live.Count ? _live[index] : null;
        }

        /// <summary>Visit live entries with their remaining lifetime. The callback may update
        /// effect-specific presentation state but must not mutate this cache.</summary>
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
        /// simulated per frame — where the Kar98K's 200 RPM never holds more than 2. Retiring the
        /// oldest same-key instance before a new spawn caps that steady-state pile-up without
        /// touching any weapon whose cadence stays under the cap. The retired hierarchy lands in
        /// the pool, so the incoming <see cref="TryRent"/> immediately reuses it.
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

        /// <summary>Convenience for the non-pooled callers, which have no entry to hand back.</summary>
        internal Entry Track(GameObject instance, ParticleSystem[] systems, float lifetimeSeconds)
        {
            if (instance == null)
                return null;

            var entry = new Entry { Instance = instance, Systems = systems };
            Track(entry, lifetimeSeconds);
            return entry;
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

        /// <summary>Destroy everything this cache owns, live and banked. Round-end and disconnect
        /// teardown.</summary>
        internal void StopAll()
        {
            for (int i = 0; i < _live.Count; i++)
            {
                if (_live[i].Instance != null)
                    Object.Destroy(_live[i].Instance);
            }
            _live.Clear();

            if (_pool == null)
                return;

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
            _pool.Clear();
            _pooledCount = 0;
        }

        /// <summary>
        /// Bank the hierarchy if it can be reused, destroy it otherwise.
        ///
        /// Stopping before hiding matters: an inactive pooled system costs no simulation or render
        /// time and is ready for a zero-allocation replay. An entry with no pool key takes the
        /// destroy path immediately and never sees that work — which is what makes this extraction a
        /// no-op for the non-pooled callers.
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
            if (systems != null)
            {
                for (int i = 0; i < systems.Length; i++)
                {
                    if (systems[i] != null)
                        systems[i].Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                }
            }

            // Unparent BEFORE banking. A pooled instance left parented to level geometry dies with
            // that geometry: the banked entry goes null while _pooledCount still counts it, and once
            // the phantom count reaches _maxPooled every Release destroys — the pool silently
            // degrades back into the Instantiate/Destroy storm it exists to prevent.
            entry.Instance.transform.SetParent(null, false);
            entry.Instance.SetActive(false);
            entry.ExpiresAt = 0f;

            if (!_pool.TryGetValue(entry.PoolKey, out Stack<Entry> available))
            {
                available = new Stack<Entry>();
                _pool.Add(entry.PoolKey, available);
            }

            available.Push(entry);
            _pooledCount++;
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
