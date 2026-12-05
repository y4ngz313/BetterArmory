using UnityEngine;
using UnityEngine.SceneManagement;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// One chainsaw's world-contact emitters on one peer (#765 W9-C): the authored looping
    /// <c>Y4NGZ_SawContact_{Metal,Concrete,Wood}</c> effect at the bar's contact point while the
    /// host's world-contact ticks keep arriving, in place of the firearm <c>Y4NGZ_HitImpact_*</c>
    /// burst the saw used to draw per tick. Every peer (the host included) drives it from the same
    /// presented event (<c>ChainsawDriver.PresentationWorldContact</c>), so each draws the same
    /// family at the same point; the rules are <see cref="ChainsawContactVfxRules"/>.
    ///
    /// <b>Pool.</b> At most one instance per family per saw, made on that family's first contact
    /// and reused after: no allocation per event or per frame. That first instance is the
    /// round-start warm clone when one is banked (#765 W10-1, <see cref="PrewarmSlot"/>), else a
    /// fresh clone. The instance is
    /// world-positioned and never parented (the saw moves; the cut does not), simulates in world
    /// space, and is posed at the contact 1 cm off the surface with its spray axis along
    /// <c>reflect(bar, normal)</c> (<see cref="ChainsawContactVfxRules.EmitDirection"/>).
    ///
    /// <b>Life.</b> A start ramps every system's emission rate up from 0 over 0.1 s; a later event
    /// of the same family glides the emitter to the new point over 0.1 s; another family stops the
    /// live one (its particles finish) and starts its own. The host's world release
    /// (<see cref="Release"/>, #765 W11-A) or the rev edge this peer sees stops it at once; with no
    /// event for the hold (<see cref="ChainsawContactVfxRules.HoldSeconds"/>) it stops as the
    /// backstop. Every stop rushes the leftover particles (#765 W11-A,
    /// <see cref="ChainsawContactVfxRules.SimulationSpeed"/>), and an instance whose particles have
    /// all died is deactivated. Unequip and a lost holder stop it and destroy the pool once the
    /// particles have died; a round reset, a despawn and a destroyed driver destroy the pool at
    /// once (<see cref="ChainsawContactVfxRules.Teardown"/>).
    ///
    /// A family whose prefab is missing from the bundle (an older bundle) draws nothing: it is
    /// logged once per session and never looked up again, so a miss costs no bundle walk per tick.
    /// </summary>
    internal sealed class ChainsawContactVfx
    {
        /// <summary>A family whose prefab did not load this session (indexed by slot).</summary>
        private static readonly bool[] PrefabMissing = new bool[ChainsawContactVfxRules.SlotCount];

        /// <summary>
        /// The round-start warm bank (#765 W10-1), one per family: a clone that
        /// <see cref="PrewarmSlot"/> instantiated and activated once off-screen and
        /// <see cref="RetireWarm"/> stopped, cleared and deactivated, kept under the parking root until
        /// a saw's first <see cref="Rent"/> of that family adopts it. A destroyed one is dropped.
        /// </summary>
        private static readonly GameObject[] WarmBank = new GameObject[ChainsawContactVfxRules.SlotCount];

        /// <summary>Warm clones activated on the current prewarm frame, retired on the next (#765 W10-1).</summary>
        private static readonly GameObject[] WarmActive = new GameObject[ChainsawContactVfxRules.SlotCount];

        /// <summary>The warm parking root's world position (#765 W10-1): the flash cache's parking
        /// spot, far below any playable space and any camera's far plane; never the origin.</summary>
        private static readonly Vector3 WarmParkingPosition = new Vector3(0f, -10000f, 0f);

        private const string WarmParkingName = "Y4NGZSawContactWarmParking";

        /// <summary>Built on first use, see <see cref="EnsureWarmParking"/>.</summary>
        private static Transform _warmParking;

        private sealed class Emitter
        {
            public GameObject Root;
            public Transform Transform;
            public ParticleSystem System;
            public ParticleSystem[] Systems;
            public float[] BaseRates;
            /// <summary>The longest start lifetime over <see cref="Systems"/>, read once in
            /// <see cref="Rent"/>: the tail a stop rushes (#765 W11-A).</summary>
            public float TailSeconds;
            public bool Emitting;
        }

        private readonly Emitter[] _emitters = new Emitter[ChainsawContactVfxRules.SlotCount];
        private ChainsawContactVfxState _state = ChainsawContactVfxState.Idle;
        private bool _ramping;
        private bool _moving;
        private float _movedAt;
        private Vector3 _fromPosition;
        private Quaternion _fromRotation;
        private Vector3 _toPosition;
        private Quaternion _toRotation;

        /// <summary>One presented world-contact event: start, glide or swap the emitter
        /// (<see cref="ChainsawContactVfxRules.OnEvent"/>). <paramref name="strike"/> is the bar's
        /// world direction the host sent; zero falls back to the normal.</summary>
        internal void OnWorldContact(float now, WeaponWorldImpactFamily family, Vector3 point, Vector3 normal, Vector3 strike)
        {
            int slot = ChainsawContactVfxRules.SlotFor((byte)family);
            ChainsawContactVfxCommand command = ChainsawContactVfxRules.OnEvent(ref _state, now, slot, out int stoppedSlot);
            Pose(point, normal, strike, out Vector3 position, out Quaternion rotation);

            if (command == ChainsawContactVfxCommand.Move)
            {
                Emitter live = Live(slot);
                if (live == null)
                    return;
                if (!live.Emitting)
                {
                    // Its instance was lost (a scene change) and recreated, or it never started.
                    Start(slot, live, position, rotation);
                    return;
                }
                _fromPosition = live.Transform.position;
                _fromRotation = live.Transform.rotation;
                _toPosition = position;
                _toRotation = rotation;
                _movedAt = now;
                _moving = true;
                return;
            }

            if (command == ChainsawContactVfxCommand.Swap)
                StopEmitting(stoppedSlot);

            Emitter emitter = Rent(slot);
            if (emitter != null)
                Start(slot, emitter, position, rotation);
        }

        /// <summary>The host released this saw's world contact (#765 W11-A): the live emitter stops
        /// emitting and its leftover particles rush (<see cref="ChainsawContactVfxRules.Release"/>);
        /// nothing when none is live. The wire orders a release after the events it closes, so it is
        /// not timed: <paramref name="now"/> (the presentation clock, as for <see cref="Tick"/>)
        /// decides nothing.</summary>
        internal void Release(float now)
        {
            int slot = ChainsawContactVfxRules.Release(ref _state);
            if (slot < 0)
                return;
            StopEmitting(slot);
            _ramping = false;
            _moving = false;
        }

        /// <summary>Every frame on every peer that has the saw: the ramp, the glide, the stop on the
        /// rev edge this peer sees (<paramref name="revving"/>, #765 W11-A) or the hold's expiry
        /// (<see cref="ChainsawContactVfxRules.ResolveStop"/>), unequip, and retiring instances whose
        /// particles have died.</summary>
        internal void Tick(float now, bool equipped, bool revving, float cutIntervalSeconds)
        {
            if (!equipped && (_state.LiveSlot >= 0 || _state.PooledMask != 0 && !_state.ReleasePending))
                Teardown(ChainsawContactVfxLifecycle.Unequipped);

            if (ChainsawContactVfxRules.ResolveStop(
                    ref _state, now, ChainsawContactVfxRules.HoldSeconds(cutIntervalSeconds), revving)
                != ChainsawContactVfxStop.None)
            {
                StopEmitting(_state.LiveSlot);
                ChainsawContactVfxRules.Expire(ref _state);
            }

            if (_state.LiveSlot >= 0)
            {
                Emitter live = Live(_state.LiveSlot);
                if (live != null && live.Emitting)
                {
                    if (_ramping)
                    {
                        float weight = ChainsawContactVfxRules.RampWeight(now, _state.StartedAt);
                        SetRate(live, weight);
                        _ramping = weight < 1f;
                    }
                    if (_moving)
                    {
                        float weight = ChainsawContactVfxRules.MoveWeight(now, _movedAt);
                        live.Transform.SetPositionAndRotation(
                            Vector3.Lerp(_fromPosition, _toPosition, weight),
                            Quaternion.Slerp(_fromRotation, _toRotation, weight));
                        _moving = weight < 1f;
                    }
                }
            }

            if (_state.PooledMask != 0)
                RetireDead();
        }

        /// <summary>A lifecycle event (<see cref="ChainsawContactVfxRules.Teardown"/>).</summary>
        internal void Teardown(ChainsawContactVfxLifecycle lifecycle)
        {
            ChainsawContactVfxTeardown teardown = ChainsawContactVfxRules.Teardown(ref _state, lifecycle);
            _ramping = false;
            _moving = false;
            for (int slot = 0; slot < _emitters.Length; slot++)
            {
                if (teardown == ChainsawContactVfxTeardown.ReleaseNow)
                    Destroy(slot);
                else
                    StopEmitting(slot);
            }
        }

        private Emitter Live(int slot)
        {
            Emitter emitter = _emitters[slot];
            if (emitter == null)
                return null;
            if (emitter.Root == null)
            {
                // Destroyed under us (a scene unload): forget it; the next start makes a new one.
                _emitters[slot] = null;
                return Rent(slot);
            }
            return emitter;
        }

        private Emitter Rent(int slot)
        {
            Emitter emitter = _emitters[slot];
            if (emitter != null && emitter.Root != null)
                return emitter;
            _emitters[slot] = null;
            if (PrefabMissing[slot])
                return null;

            string name = ChainsawContactVfxRules.PrefabName(slot);
            // #765 W10-1: the round-start warm clone of this family, already instantiated and
            // activated once off-screen, before a fresh clone.
            GameObject root = AdoptWarm(slot);
            if (root == null)
            {
                GameObject prefab = WeaponVfxRuntimeAssets.TryLoadPrefabQuiet(name);
                if (prefab == null)
                {
                    PrefabMissing[slot] = true;
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZWeaponVfx] Chainsaw contact effect '{name}' is not in {WeaponVfxRuntimeAssets.BundleName}; " +
                        "the saw draws no contact effect on that surface family this session. Logged once.");
                    return null;
                }

                root = Object.Instantiate(prefab);
            }
            root.SetActive(false);
            ParticleSystem[] systems = root.GetComponentsInChildren<ParticleSystem>(true);
            var rates = new float[systems.Length];
            float tail = 0f;
            for (int i = 0; i < systems.Length; i++)
            {
                rates[i] = systems[i].emission.rateOverTimeMultiplier;
                tail = Mathf.Max(tail, MaxStartLifetime(systems[i]));
            }

            emitter = new Emitter
            {
                Root = root,
                Transform = root.transform,
                System = root.GetComponent<ParticleSystem>(),
                Systems = systems,
                BaseRates = rates,
                TailSeconds = tail,
            };
            if (emitter.System == null)
            {
                Object.Destroy(root);
                PrefabMissing[slot] = true;
                Plugin.Log?.LogWarning(
                    $"[Y4NGZWeaponVfx] Chainsaw contact effect '{name}' has no ParticleSystem on its root; not drawn this session. Logged once.");
                return null;
            }
            _emitters[slot] = emitter;
            return emitter;
        }

        /// <summary>
        /// One warm clone of <paramref name="slot"/>'s family (#765 W10-1), paced by
        /// <see cref="WeaponVfxPrewarm"/>: cloned under the active, hidden parking root at y = -10000
        /// and played there, so its instantiation and first activation land on a prewarm frame rather
        /// than on the saw's first contact. <see cref="RetireWarm"/> stops, clears, deactivates and
        /// banks it at the start of the next frame. False, with nothing cloned, for a family already
        /// banked or warming, a family marked missing, or a prefab that is absent or has no root
        /// ParticleSystem (the first <see cref="Rent"/> of that family logs which).
        /// </summary>
        internal static bool PrewarmSlot(int slot)
        {
            if (slot < 0 || slot >= ChainsawContactVfxRules.SlotCount || !NeedsWarm(slot))
                return false;

            GameObject prefab = WeaponVfxRuntimeAssets.TryLoadPrefabQuiet(ChainsawContactVfxRules.PrefabName(slot));
            if (prefab == null || prefab.GetComponent<ParticleSystem>() == null)
                return false;

            GameObject root = Object.Instantiate(prefab, EnsureWarmParking());
            // Held before the activation, so a retire finds it even if a later call here throws.
            WarmActive[slot] = root;
            root.SetActive(true);
            root.GetComponent<ParticleSystem>().Play(true);
            return true;
        }

        /// <summary>Bit <c>slot</c> set for each family that still needs a warm clone
        /// (<see cref="WeaponVfxPrewarmPlan.SawSlotNeedsWarm"/>, #765 W10-1). No allocation.</summary>
        internal static int WarmNeedMask()
        {
            int mask = 0;
            for (int slot = 0; slot < ChainsawContactVfxRules.SlotCount; slot++)
            {
                if (NeedsWarm(slot))
                    mask |= 1 << slot;
            }
            return mask;
        }

        /// <summary>
        /// Retire every warm clone still active (#765 W10-1): its systems stopped and cleared, the
        /// clone deactivated, then banked for its family, or destroyed when that family is already
        /// banked. The prewarm calls it at the start of the frame after an activation, and on cancel
        /// and abort, so no warm clone stays active. A clone destroyed with its parking root is dropped.
        /// </summary>
        internal static void RetireWarm()
        {
            for (int slot = 0; slot < WarmActive.Length; slot++)
            {
                GameObject root = WarmActive[slot];
                WarmActive[slot] = null;
                if (root == null)
                    continue;

                ParticleSystem system = root.GetComponent<ParticleSystem>();
                if (system != null)
                    system.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                root.SetActive(false);
                if (WarmBank[slot] == null)
                    WarmBank[slot] = root;
                else
                    Object.Destroy(root);
            }
        }

        /// <summary>
        /// Destroy <paramref name="slot"/>'s active warm clone without banking it (#765 W10-1): the
        /// prewarm's throw path, where an activation or play that faulted midway must never reach the
        /// bank a saw adopts from. The normal next-frame retire (<see cref="RetireWarm"/>) is unchanged.
        /// </summary>
        internal static void DiscardWarm(int slot)
        {
            if (slot < 0 || slot >= WarmActive.Length)
                return;

            GameObject root = WarmActive[slot];
            WarmActive[slot] = null;
            if (root != null)
                Object.Destroy(root);
        }

        private static bool NeedsWarm(int slot)
        {
            // A banked or warming clone destroyed with its parking root reads as none.
            if (WarmBank[slot] == null)
                WarmBank[slot] = null;
            if (WarmActive[slot] == null)
                WarmActive[slot] = null;
            return WeaponVfxPrewarmPlan.SawSlotNeedsWarm(PrefabMissing[slot], WarmBank[slot] != null, WarmActive[slot] != null);
        }

        /// <summary>
        /// The banked warm clone of <paramref name="slot"/> (#765 W10-1), taken out of the bank,
        /// unparented and moved to the active scene, so it stands where a fresh
        /// <c>Object.Instantiate</c> would (inactive, and destroyed with that scene); null when none is
        /// banked, it was destroyed, or the move failed (the clone is then destroyed).
        /// </summary>
        private static GameObject AdoptWarm(int slot)
        {
            GameObject root = WarmBank[slot];
            WarmBank[slot] = null;
            if (root == null)
                return null;

            try
            {
                root.transform.SetParent(null, worldPositionStays: true);
                Scene scene = SceneManager.GetActiveScene();
                if (scene.IsValid() && scene.isLoaded)
                    SceneManager.MoveGameObjectToScene(root, scene);
                return root;
            }
            catch (System.Exception e)
            {
                Object.Destroy(root);
                Plugin.Log?.LogWarning($"[Y4NGZWeaponVfx] Chainsaw contact warm clone adoption threw safely: {e.Message}");
                return null;
            }
        }

        /// <summary>The warm parking root (#765 W10-1): active, hidden, DontDestroyOnLoad, at
        /// <see cref="WarmParkingPosition"/>, the flash cache's parking pattern. One something else
        /// destroyed took its banked clones with it (<see cref="NeedsWarm"/> drops them) and is rebuilt
        /// on next use.</summary>
        private static Transform EnsureWarmParking()
        {
            if (_warmParking != null)
                return _warmParking;

            var root = new GameObject(WarmParkingName);
            root.transform.position = WarmParkingPosition;
            Object.DontDestroyOnLoad(root);
            root.hideFlags = HideFlags.HideAndDontSave;
            _warmParking = root.transform;
            return _warmParking;
        }

        /// <summary>Starts <paramref name="slot"/>'s instance at the pose, its emission ramping from
        /// 0; its systems simulate at the slot's speed first (1.0, since the event that started it
        /// cleared its rush, #765 W11-A), so a reused instance never plays rushed.</summary>
        private void Start(int slot, Emitter emitter, Vector3 position, Quaternion rotation)
        {
            emitter.Transform.SetPositionAndRotation(position, rotation);
            SetRate(emitter, 0f);
            SetSimulationSpeed(emitter, ChainsawContactVfxRules.SimulationSpeed(in _state, slot, emitter.TailSeconds));
            if (!emitter.Root.activeSelf)
                emitter.Root.SetActive(true);
            emitter.System.Play(true);
            emitter.Emitting = true;
            _ramping = true;
            _moving = false;
        }

        /// <summary>Every stop of an emitting instance (#765 W11-A: a release, the rev edge, the
        /// hold's expiry, a family swap and the <see cref="ChainsawContactVfxTeardown.StopThenRelease"/>
        /// teardown): it stops emitting, its particles finish where they are, and it is marked rushed
        /// so its systems simulate at <see cref="ChainsawContactVfxRules.RushSpeed"/> of its tail.
        /// Nothing is cleared.</summary>
        private void StopEmitting(int slot)
        {
            if (slot < 0 || slot >= _emitters.Length)
                return;
            Emitter emitter = _emitters[slot];
            if (emitter == null || emitter.Root == null || !emitter.Emitting)
                return;
            emitter.System.Stop(true, ParticleSystemStopBehavior.StopEmitting);
            emitter.Emitting = false;
            ChainsawContactVfxRules.MarkRushed(ref _state, slot);
            SetSimulationSpeed(emitter, ChainsawContactVfxRules.SimulationSpeed(in _state, slot, emitter.TailSeconds));
        }

        /// <summary>A stopped instance whose particles have all died is deactivated, or destroyed
        /// when a release is pending; the pending release completes once none is left.</summary>
        private void RetireDead()
        {
            bool anyLeft = false;
            for (int slot = 0; slot < _emitters.Length; slot++)
            {
                Emitter emitter = _emitters[slot];
                if (emitter == null)
                    continue;
                if (emitter.Root == null)
                {
                    _emitters[slot] = null;
                    continue;
                }
                if (emitter.Emitting || (emitter.Root.activeSelf && emitter.System.IsAlive(true)))
                {
                    anyLeft = true;
                    continue;
                }
                if (_state.ReleasePending)
                    Destroy(slot);
                else if (emitter.Root.activeSelf)
                    emitter.Root.SetActive(false);
            }

            if (_state.ReleasePending && !anyLeft)
                ChainsawContactVfxRules.Released(ref _state);
        }

        private void Destroy(int slot)
        {
            Emitter emitter = _emitters[slot];
            _emitters[slot] = null;
            if (emitter != null && emitter.Root != null)
                Object.Destroy(emitter.Root);
        }

        private static void SetRate(Emitter emitter, float weight)
        {
            for (int i = 0; i < emitter.Systems.Length; i++)
            {
                ParticleSystem.EmissionModule emission = emitter.Systems[i].emission;
                emission.rateOverTimeMultiplier = emitter.BaseRates[i] * weight;
            }
        }

        /// <summary>Every system's simulation speed (#765 W11-A,
        /// <see cref="ChainsawContactVfxRules.SimulationSpeed"/>).</summary>
        private static void SetSimulationSpeed(Emitter emitter, float speed)
        {
            for (int i = 0; i < emitter.Systems.Length; i++)
            {
                ParticleSystem.MainModule main = emitter.Systems[i].main;
                main.simulationSpeed = speed;
            }
        }

        /// <summary>A system's longest start lifetime, the tail it leaves after a stop (#765 W11-A):
        /// a constant's value, two constants' max, a curve's multiplier.</summary>
        private static float MaxStartLifetime(ParticleSystem system)
        {
            ParticleSystem.MinMaxCurve lifetime = system.main.startLifetime;
            switch (lifetime.mode)
            {
                case ParticleSystemCurveMode.Constant:
                    return lifetime.constant;
                case ParticleSystemCurveMode.TwoConstants:
                    return lifetime.constantMax;
                default:
                    return lifetime.curveMultiplier;
            }
        }

        private static void Pose(Vector3 point, Vector3 normal, Vector3 strike, out Vector3 position, out Quaternion rotation)
        {
            ChainsawContactVfxRules.EmitDirection(
                strike.x, strike.y, strike.z, normal.x, normal.y, normal.z, out float x, out float y, out float z);
            Vector3 forward = new Vector3(x, y, z);
            Vector3 up = Mathf.Abs(forward.y) > 0.98f ? Vector3.forward : Vector3.up;
            float normalLength = normal.magnitude;
            Vector3 offset = normalLength > 1e-6f
                ? normal * (ChainsawContactVfxRules.NormalOffsetMetres / normalLength)
                : Vector3.zero;
            position = point + offset;
            rotation = Quaternion.LookRotation(forward, up);
        }
    }
}
