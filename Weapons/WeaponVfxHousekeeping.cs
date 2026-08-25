using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Per-frame retirement driver for the weapon VFX caches.
    ///
    /// PROVEN NEEDED 2026-07-31 (GpuVfx probe run): both <see cref="WeaponMuzzleFlash"/> and
    /// <see cref="WeaponImpactEffects"/> retired instances only from inside their own spawn
    /// calls, so the last volley's instances outlived the ceasefire indefinitely — the probe
    /// recorded 41 dead flash instances still alive minutes after firing stopped. Each stale
    /// instance is 10-15 ParticleSystem components the main thread updates every frame for
    /// nothing. Retirement is a time/IsAlive check over a couple of dozen entries — cheap enough
    /// to run every frame, and the caches already expose exactly the entry point needed.
    ///
    /// The driver spawns lazily on first VFX use, survives scene loads, and self-recreates if
    /// something destroys it. It deliberately does NOT own teardown: round-end/disconnect still
    /// go through the StopAll calls the VFX rules require.
    /// </summary>
    internal static class WeaponVfxHousekeeping
    {
        private static WeaponVfxHousekeepingBehaviour _driver;

        /// <summary>Idempotent; called from the spawn paths so the driver exists whenever there
        /// is anything to retire.</summary>
        internal static void EnsureDriver()
        {
            if (_driver != null)
                return;

            GameObject host = new GameObject("Y4NGZWeaponVfxHousekeeping");
            Object.DontDestroyOnLoad(host);
            host.hideFlags = HideFlags.HideAndDontSave;
            _driver = host.AddComponent<WeaponVfxHousekeepingBehaviour>();
        }

        private sealed class WeaponVfxHousekeepingBehaviour : MonoBehaviour
        {
            private void Update()
            {
                WeaponMuzzleFlash.RetireExpiredExternal();
                WeaponImpactEffects.RetireExpiredExternal();
                WeaponBulletHoleDecals.UpdateExternal();
            }
        }
    }
}
