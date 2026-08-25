using System;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Config-gated, host-only Insert-key spawn of one pickup from each ammo family.</summary>
    internal sealed class AmmoPickupDevSpawnHost : MonoBehaviour
    {
        internal static bool Enabled = true;
        internal static Key SpawnKey = Key.Insert;

        private int _lastSpawnFrame = -1;

        /// <summary>
        /// Attaches to Better Armory's persistent runner, not to the plugin GameObject: BepInEx
        /// destroys its own manager object on the first scene load unless
        /// <c>[Chainloader] HideManagerGameObject</c> is true, which silently stopped this host from
        /// ever ticking (#277). Idempotent.
        /// </summary>
        internal static void Ensure()
        {
            try
            {
                GameObject host = Y4NGZPersistentRunner.Host;
                if (host == null || host.GetComponent<AmmoPickupDevSpawnHost>() != null)
                    return;

                host.AddComponent<AmmoPickupDevSpawnHost>();
                Plugin.Log?.LogInfo($"[Y4NGZAmmo] Dev spawn host attached (enabled={Enabled}, key={SpawnKey}).");
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Could not attach the dev spawn host: {e.Message}");
            }
        }

        private void Update()
        {
            try
            {
                Keyboard keyboard = Keyboard.current;
                if (!Enabled || keyboard == null || !keyboard[SpawnKey].wasPressedThisFrame
                    || _lastSpawnFrame == Time.frameCount)
                    return;

                _lastSpawnFrame = Time.frameCount;
                AmmoPickupRegistry.DebugSpawnAllAtLocalPlayer();
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Dev spawn input failed safely: {e.Message}");
            }
        }
    }
}
