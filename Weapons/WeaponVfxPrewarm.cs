using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Round-start warm-up for the weapon VFX fire path (#385).
    ///
    /// <b>Why.</b> The first shot of a round hitched for about half a second. Everything the fire
    /// path needs was lazy: the first muzzle flash opened the 7.8 MB VFX bundle synchronously
    /// (<see cref="WeaponVfxRuntimeAssets.LoadPrefab"/>), and the first flash, burst and decal each
    /// paid an <c>Object.Instantiate</c> of a 10-15 system hierarchy on a rendered gameplay frame
    /// before their pools held anything. The impact-audio bundle and the animation packs were
    /// already preloaded at the same moment; this closes the gap for the visuals.
    ///
    /// <b>What it does.</b> Opens the bundle and resolves every prefab the fire path can request,
    /// then rents one instance of each pooled prefab through the effect classes' own rent paths
    /// and immediately banks it. Clones are staged under an inactive root and deactivated before
    /// banking, so nothing plays, draws or emits a sound; the expensive part — deserialization and
    /// the clone plus hierarchy walk — is what moves off the first shot. Shader compilation is NOT
    /// warmed: that needs a real draw, and there is no variant collection to feed
    /// <c>ShaderVariantCollection.WarmUp</c>.
    ///
    /// <b>Cost and safety.</b> Runs once per <c>WeaponPatches.OnRoundStarted</c>,
    /// after the round-start <c>StopAll</c> has emptied the pools it refills. Every step is
    /// idempotent and guarded; a missing bundle logs through the loader's rate-limited warning and
    /// skips instance warm-up rather than throwing. The summary line is logged once per session.
    /// </summary>
    internal static class WeaponVfxPrewarm
    {
        private const string StagingRootName = "Y4NGZWeaponVfxPrewarm";

        private static bool _summaryLogged;

        internal static void Run()
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();

            int prefabs = WeaponVfxRuntimeAssets.Prewarm();
            if (prefabs == 0)
            {
                LogSummaryOnce(
                    "VFX prewarm skipped instance warm-up: no prefab resolved " +
                    $"(missing {WeaponVfxRuntimeAssets.BundleName}?).");
                return;
            }

            int flashes = 0;
            int bursts = 0;
            int decals = 0;

            // Inactive before anything is parented under it, so a clone's Awake/OnEnable — and any
            // play-on-awake particle system — never runs while it is staged.
            var staging = new GameObject(StagingRootName);
            staging.SetActive(false);
            staging.hideFlags = HideFlags.HideAndDontSave;

            try
            {
                flashes = WeaponMuzzleFlash.Prewarm(staging.transform);
            }
            catch (System.Exception e)
            {
                Plugin.Log?.LogWarning($"{WeaponVfxDiagnostics.LogPrefix} Muzzle flash prewarm threw safely: {e}");
            }

            try
            {
                bursts = WeaponImpactEffects.Prewarm(staging.transform);
            }
            catch (System.Exception e)
            {
                Plugin.Log?.LogWarning($"{WeaponVfxDiagnostics.LogPrefix} Impact burst prewarm threw safely: {e}");
            }

            try
            {
                decals = WeaponBulletHoleDecals.Prewarm(staging.transform);
            }
            catch (System.Exception e)
            {
                Plugin.Log?.LogWarning($"{WeaponVfxDiagnostics.LogPrefix} Bullet hole prewarm threw safely: {e}");
            }

            // Banked instances were unparented by the cache; anything still under the root is a
            // clone a rent path rejected, and goes with it.
            Object.Destroy(staging);

            long ticks = System.Diagnostics.Stopwatch.GetTimestamp() - started;
            double elapsedMs = ticks * 1000d / System.Diagnostics.Stopwatch.Frequency;
            LogSummaryOnce(
                $"VFX prewarm banked {flashes} muzzle flash, {bursts} impact burst and {decals} bullet hole " +
                $"instances from {prefabs} prefabs in {elapsedMs:F1} ms (round start; later rounds are silent).");
        }

        private static void LogSummaryOnce(string message)
        {
            if (_summaryLogged)
                return;

            _summaryLogged = true;
            Plugin.Log?.LogInfo($"{WeaponVfxDiagnostics.LogPrefix} {message}");
        }
    }
}
