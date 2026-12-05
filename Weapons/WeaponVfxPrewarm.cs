using System.Collections;
using BetterArmory.Effects;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Round-start warm-up for the weapon VFX fire path (#385) and the chainsaw's first cut (#765 W10-1).
    ///
    /// <b>Why.</b> The first shot of a round hitched for about half a second. Everything the fire
    /// path needs was lazy: the first muzzle flash opened the 7.8 MB VFX bundle synchronously
    /// (<see cref="WeaponVfxRuntimeAssets.LoadPrefab"/>), and the first flash, burst and decal each
    /// paid an <c>Object.Instantiate</c> of a 10-15 system hierarchy on a rendered gameplay frame
    /// before their pools held anything. The impact-audio bundle and the animation packs were
    /// already preloaded at the same moment; this closes the gap for the visuals.
    ///
    /// <b>The chainsaw's first cut (#765 W10-1).</b> The first creature cut hitched the same way: its
    /// contact effect was cloned and first activated at the contact, its cut loop opened the
    /// cut-audio bundle and loaded the clip at the voice start, and BloodVFX built its creature
    /// blood on the first wound. The cut-audio bundle and its four clips
    /// (<see cref="ChainsawCutAudioAssets.Prewarm"/>) and the BloodVFX creature-blood request
    /// (<see cref="BloodFxBridge.PrewarmCreatureBlood"/>, behind creature blood's own presence gate;
    /// nothing is called before BloodVFX 1.1.6) run first, on the call frame, and need nothing from
    /// the VFX bundle, so they run even when it is missing. One clone of each saw contact effect
    /// (<see cref="ChainsawContactVfx.PrewarmSlot"/>) is activated once off-screen after the bursts
    /// and banked for the first contact of its family. The order is
    /// <see cref="WeaponVfxPrewarmPlan"/>.
    ///
    /// <b>What it does.</b> Opens the bundle and resolves every prefab the fire path can request,
    /// then banks a working set of clones through the effect classes' own clone paths: one of each
    /// bullet hole, and (#680 K) what a sustained burst would otherwise clone on rendered frames — a
    /// full-auto weapon's flash prefab up to its per-prefab live cap, two of each other flash, three
    /// vanilla flares, six of each concrete burst and three of each metal and wood burst (see
    /// <see cref="WeaponMuzzleFlash.PrewarmNext"/> and <see cref="WeaponImpactEffects.PrewarmNext"/>).
    /// Bursts and bullet holes are staged under an inactive root and deactivated before banking.
    /// Flashes and flares are cloned under the flash cache's active parking root instead, so each
    /// pays its one activation here, and are parked active with their systems stopped and cleared:
    /// a rented flash's <c>SetActive(true)</c> measured 90-150 ms a shot, and the parked pool never
    /// pays it again. Nothing plays, draws or emits a sound either way; the expensive part —
    /// deserialization, the clone plus hierarchy walk, and for flashes the activation — is what
    /// moves off the first shots. Shader compilation is NOT warmed: that needs a real draw, and
    /// there is no variant collection to feed <c>ShaderVariantCollection.WarmUp</c>.
    ///
    /// <b>Spread over frames (#680 K).</b> Cloning 36 flash and burst hierarchies of 3-15 particle
    /// systems at once would itself be the round-start hitch, so the bundle open, the prefab
    /// lookups and the bullet holes stay synchronous while the flash, burst and saw contact clones
    /// run in a coroutine: none on the round-start frame, then at most
    /// <see cref="WeaponVfxPrewarmPlan.MaxClonesPerFrame"/> a frame across all three. Each flash and
    /// burst clone is banked in the step that made it, so nothing is ever held outside a cache
    /// across a frame: a round-end or disconnect <c>StopAll</c> mid-prewarm destroys every clone
    /// made so far and moves that cache's epoch, and the coroutine stops at its next step without
    /// cloning again. A saw contact clone stays active for exactly one frame, under its own hidden
    /// parking root at y = -10000; the next frame stops, clears, deactivates and banks it
    /// (<see cref="ChainsawContactVfx.RetireWarm"/>) before it clones anything, the run waits one
    /// more frame to retire its last one, and a cancel or an abort retires any still active. Banked
    /// saw clones are inactive, at most three, and outlive the round until a saw adopts one; a
    /// later run warms only the families a saw took. A new <see cref="Run"/> cancels a prewarm
    /// still in flight.
    ///
    /// <b>Cost and safety.</b> Runs on <c>StartOfRound.Awake</c> and once per
    /// <c>WeaponPatches.OnRoundStarted</c>, after the round-start <c>StopAll</c> has emptied the
    /// pools it refills, on the host and every client. Every step is idempotent and guarded; a
    /// missing bundle logs through the loader's rate-limited warning and skips instance warm-up
    /// rather than throwing, and a clone path that throws is logged and skipped for the rest of
    /// that run. The summary line is logged once per session, when a run completes.
    /// </summary>
    internal static class WeaponVfxPrewarm
    {
        private const string StagingRootName = "Y4NGZWeaponVfxPrewarm";
        private const string LogPrefix = "[Y4NGZWeaponVfx]";

        /// <summary>What came of the BloodVFX creature-blood request, for the summary line (#765 W10-1).</summary>
        private enum CreatureBloodPrewarm : byte
        {
            /// <summary>Not asked: this mod's Creature Blood switch is off or BloodVFX is not installed.</summary>
            Off,
            /// <summary>Not asked: this BloodVFX predates the prewarm pair (before 1.1.6).</summary>
            Unbound,
            /// <summary>Asked; BloodVFX scheduled, is running or finished its prewarm.</summary>
            Requested,
            /// <summary>Asked; BloodVFX declined (its blood is off or its assets are unavailable).</summary>
            Declined,
            /// <summary>The step threw (logged).</summary>
            Faulted,
        }

        private static bool _summaryLogged;
        private static PrewarmRunner _runner;
        private static Coroutine _running;
        private static GameObject _staging;

        internal static void Run()
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            Cancel();

            int cutClips = 0;
            CreatureBloodPrewarm blood = CreatureBloodPrewarm.Off;
            int prefabs = 0;
            int decals = 0;
            GameObject staging = null;

            // The steps in plan order: the call-frame ones here, then the coroutine for the clone
            // phases. Cut audio and creature blood need nothing from the VFX bundle and run either
            // way; every later step needs its prefabs.
            for (int i = 0; i < WeaponVfxPrewarmPlan.StepCount; i++)
            {
                WeaponVfxPrewarmStep step = WeaponVfxPrewarmPlan.StepAt(i);
                if (!WeaponVfxPrewarmPlan.Runs(step, prefabs > 0))
                    continue;

                if (WeaponVfxPrewarmPlan.OverFrames(step))
                {
                    _staging = staging;
                    _running = EnsureRunner().StartCoroutine(
                        CloneOverFrames(staging, prefabs, decals, cutClips, blood, started));
                    return;
                }

                switch (step)
                {
                    case WeaponVfxPrewarmStep.CutAudio:
                        cutClips = WarmCutAudio();
                        break;
                    case WeaponVfxPrewarmStep.CreatureBlood:
                        blood = WarmCreatureBlood();
                        break;
                    case WeaponVfxPrewarmStep.VfxPrefabs:
                        prefabs = WeaponVfxRuntimeAssets.Prewarm();
                        break;
                    case WeaponVfxPrewarmStep.BulletHoles:
                        staging = NewStaging();
                        decals = WarmBulletHoles(staging);
                        break;
                }
            }

            if (!_summaryLogged)
            {
                LogSummaryOnce(
                    "VFX prewarm skipped instance warm-up: no prefab resolved " +
                    $"(missing {WeaponVfxRuntimeAssets.BundleName}?); {cutClips} chainsaw cut clips loaded; " +
                    $"{BloodSummary(blood)}.");
            }
        }

        /// <summary>
        /// The flash, burst and saw contact phases (<see cref="WeaponVfxPrewarmPlan.Next"/>), at most
        /// <see cref="WeaponVfxPrewarmPlan.MaxClonesPerFrame"/> clones a frame: flashes, then bursts,
        /// then one clone of each saw contact family not yet banked. Each frame first retires the saw
        /// clones the previous frame activated. Stops early, without logging, when either cache's
        /// epoch moved (a <c>StopAll</c>) or the staging root went away, retiring any saw clone still
        /// active.
        /// </summary>
        private static IEnumerator CloneOverFrames(
            GameObject staging, int prefabs, int decals, int cutClips, CreatureBloodPrewarm blood, long started)
        {
            int flashEpoch = WeaponMuzzleFlash.PrewarmEpoch;
            int burstEpoch = WeaponImpactEffects.PrewarmEpoch;
            WeaponVfxPrewarmCursor cursor = WeaponVfxPrewarmPlan.Begin();
            bool stopped = false;

            while (true)
            {
                // Nothing on the round-start frame itself, then one batch per frame.
                yield return null;

                // Last frame's saw contact clones are stopped, cleared and banked before anything else.
                if (WeaponVfxPrewarmPlan.BeginFrame(ref cursor) != 0)
                    RetireSawClones();

                if (staging == null
                    || WeaponMuzzleFlash.PrewarmEpoch != flashEpoch
                    || WeaponImpactEffects.PrewarmEpoch != burstEpoch)
                {
                    RetireSawClones();
                    stopped = true;
                    break;
                }

                WeaponVfxPrewarmAction action =
                    WeaponVfxPrewarmPlan.Next(ref cursor, ChainsawContactVfx.WarmNeedMask(), out int sawSlot);
                while (action != WeaponVfxPrewarmAction.EndFrame && action != WeaponVfxPrewarmAction.Finish)
                {
                    WeaponVfxPrewarmPlan.Report(ref cursor, action, CloneNext(action, sawSlot, staging.transform));
                    action = WeaponVfxPrewarmPlan.Next(ref cursor, ChainsawContactVfx.WarmNeedMask(), out sawSlot);
                }

                if (action == WeaponVfxPrewarmAction.Finish)
                    break;
            }

            // Banked bursts were unparented by their cache and flashes never touch this root;
            // anything still under it is a clone a cache refused, and goes with it.
            if (staging != null)
                Object.Destroy(staging);
            if (_staging == staging)
            {
                _staging = null;
                _running = null;
            }

            if (stopped)
                yield break;

            long ticks = System.Diagnostics.Stopwatch.GetTimestamp() - started;
            double elapsedMs = ticks * 1000d / System.Diagnostics.Stopwatch.Frequency;
            if (!_summaryLogged)
            {
                LogSummaryOnce(
                    $"VFX prewarm banked {cursor.Flashes} muzzle flash, {cursor.Bursts} impact burst, {decals} bullet hole " +
                    $"and {cursor.SawContacts} saw contact instances from {prefabs} prefabs over {cursor.Frames} frames, " +
                    $"{elapsedMs:F1} ms; {cutClips} chainsaw cut clips loaded; {BloodSummary(blood)} " +
                    "(round start; later rounds are silent).");
            }
        }

        private static bool CloneNext(WeaponVfxPrewarmAction action, int sawSlot, Transform staging)
        {
            switch (action)
            {
                case WeaponVfxPrewarmAction.CloneFlash:
                    return CloneNextFlash();
                case WeaponVfxPrewarmAction.CloneBurst:
                    return CloneNextBurst(staging);
                default:
                    return WarmSawContact(sawSlot);
            }
        }

        private static bool CloneNextFlash()
        {
            try
            {
                return WeaponMuzzleFlash.PrewarmNext();
            }
            catch (System.Exception e)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Muzzle flash prewarm threw safely: {e}");
                return false;
            }
        }

        private static bool CloneNextBurst(Transform staging)
        {
            try
            {
                return WeaponImpactEffects.PrewarmNext(staging);
            }
            catch (System.Exception e)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Impact burst prewarm threw safely: {e}");
                return false;
            }
        }

        private static bool WarmSawContact(int slot)
        {
            try
            {
                return ChainsawContactVfx.PrewarmSlot(slot);
            }
            catch (System.Exception e)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Chainsaw contact prewarm threw safely: {e}");
                // The clone it activated before throwing is destroyed, not banked: a saw could adopt it.
                DiscardSawClone(slot);
                return false;
            }
        }

        /// <summary>Stop, clear, deactivate and bank every saw contact clone still active (#765 W10-1).</summary>
        private static void RetireSawClones()
        {
            try
            {
                ChainsawContactVfx.RetireWarm();
            }
            catch (System.Exception e)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Chainsaw contact prewarm retire threw safely: {e}");
            }
        }

        /// <summary>Destroy the saw contact clone a faulted warm of <paramref name="slot"/> left active (#765 W10-1).</summary>
        private static void DiscardSawClone(int slot)
        {
            try
            {
                ChainsawContactVfx.DiscardWarm(slot);
            }
            catch (System.Exception e)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Chainsaw contact prewarm discard threw safely: {e}");
            }
        }

        private static int WarmCutAudio()
        {
            try
            {
                return ChainsawCutAudioAssets.Prewarm();
            }
            catch (System.Exception e)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Chainsaw cut audio prewarm threw safely: {e}");
                return 0;
            }
        }

        /// <summary>
        /// Ask BloodVFX to warm its creature blood (#765 W10-1), behind creature blood's own presence
        /// gate (<see cref="WeaponCreatureBlood.Enabled"/> and the plugin installed). BloodVFX makes
        /// the call idempotent, so the Awake and round-start runs may both ask; before BloodVFX 1.1.6
        /// the pair is unbound and nothing is called.
        /// </summary>
        private static CreatureBloodPrewarm WarmCreatureBlood()
        {
            try
            {
                if (!WeaponCreatureBlood.Enabled || !WeaponCreatureBlood.BloodFxPluginPresent())
                    return CreatureBloodPrewarm.Off;
                if (!BloodFxBridge.HasCreatureBloodPrewarm)
                    return CreatureBloodPrewarm.Unbound;
                return BloodFxBridge.PrewarmCreatureBlood() ? CreatureBloodPrewarm.Requested : CreatureBloodPrewarm.Declined;
            }
            catch (System.Exception e)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Creature blood prewarm threw safely: {e}");
                return CreatureBloodPrewarm.Faulted;
            }
        }

        private static string BloodSummary(CreatureBloodPrewarm blood)
        {
            switch (blood)
            {
                case CreatureBloodPrewarm.Off:
                    return "BloodVFX creature-blood prewarm not requested (Creature Blood off or BloodVFX absent)";
                case CreatureBloodPrewarm.Unbound:
                    return "BloodVFX creature-blood prewarm not bound (BloodVFX before 1.1.6)";
                case CreatureBloodPrewarm.Requested:
                    return BloodFxBridge.IsCreatureBloodPrewarmed()
                        ? "BloodVFX creature-blood prewarm requested and bound, warm"
                        : "BloodVFX creature-blood prewarm requested and bound, still warming";
                case CreatureBloodPrewarm.Declined:
                    return "BloodVFX creature-blood prewarm requested and bound, declined (its blood is off or its assets are unavailable)";
                default:
                    return "BloodVFX creature-blood prewarm threw";
            }
        }

        /// <summary>Inactive before anything is parented under it, so a clone's Awake/OnEnable — and
        /// any play-on-awake particle system — never runs while it is staged.</summary>
        private static GameObject NewStaging()
        {
            var staging = new GameObject(StagingRootName);
            staging.SetActive(false);
            staging.hideFlags = HideFlags.HideAndDontSave;
            return staging;
        }

        private static int WarmBulletHoles(GameObject staging)
        {
            try
            {
                return WeaponBulletHoleDecals.Prewarm(staging.transform);
            }
            catch (System.Exception e)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Bullet hole prewarm threw safely: {e}");
                return 0;
            }
        }

        /// <summary>Stop a prewarm still in flight, retire any saw contact clone it left active and
        /// drop its staging root. Whatever it banked stays banked: the pools own it now.</summary>
        private static void Cancel()
        {
            if (_runner != null && _running != null)
                _runner.StopCoroutine(_running);
            _running = null;
            RetireSawClones();

            if (_staging != null)
                Object.Destroy(_staging);
            _staging = null;
        }

        /// <summary>The coroutine host: lazily built, survives scene loads, hidden, the
        /// <see cref="WeaponVfxHousekeeping"/> pattern.</summary>
        private static PrewarmRunner EnsureRunner()
        {
            if (_runner != null)
                return _runner;

            GameObject host = new GameObject("Y4NGZWeaponVfxPrewarmRunner");
            Object.DontDestroyOnLoad(host);
            host.hideFlags = HideFlags.HideAndDontSave;
            _runner = host.AddComponent<PrewarmRunner>();
            return _runner;
        }

        private sealed class PrewarmRunner : MonoBehaviour
        {
        }

        private static void LogSummaryOnce(string message)
        {
            if (_summaryLogged)
                return;

            _summaryLogged = true;
            Plugin.Log?.LogInfo($"{LogPrefix} {message}");
        }
    }
}
