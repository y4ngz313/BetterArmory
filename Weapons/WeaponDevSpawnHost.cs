using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Dev-only convenience so the P1 vertical slice is testable before loot distribution (P6) exists.
    /// Two triggers (host only): press <see cref="SpawnKey"/>, and/or a one-shot <see cref="AutoSpawn"/>
    /// a couple seconds after you gain control in a hosted game. Gated by config; harmless disabled.
    /// </summary>
    internal sealed class WeaponDevSpawnHost : MonoBehaviour
    {
        internal static Key SpawnKey = Key.Home;
        internal static Key SpawnRevolverKey = Key.End;
        internal static Key SpawnFlamethrowerKey = Key.PageDown;
        // The grenade launcher's Insert key was dropped on 2026-08-22 (#283): the weapon is
        // unregistered, so the key could only ask the runtime registry for a prefab that was never
        // built. It returns with the weapon's `yield return` in WeaponCatalog.All().
        /// <summary>Native generation (#91). One key for the whole generation, spawning every
        /// <see cref="WeaponCatalog.AllNative"/> config, because native weapons spawn through
        /// <see cref="NativeWeaponRegistry"/>, not <see cref="WeaponRegistry"/> — and because a
        /// per-weapon key constant is exactly the M1911-hardcode shape this file just shed.</summary>
        internal static Key SpawnNativeKey = Key.Delete;
        /// <summary>Diagnostic-only, and deliberately nullable so an empty config disables it
        /// outright rather than binding to some arbitrary default key.</summary>
        internal static Key? VfxIsolationKey = Key.F9;
        internal static bool Enabled = true;
        internal static bool AutoSpawn = true;

        /// <summary>Every prefab the weaponvfx bundle ships, in the order the isolation key cycles
        /// them. The 2026-07-30 invisible-bursts incident needed exactly this: the single-prefab
        /// key could only interrogate the flash, so "is the whole bundle dead or just impacts?"
        /// had no in-game answer.</summary>
        private static readonly string[] IsolationPrefabs =
        {
            WeaponVfxRuntimeAssets.MuzzleFlash01,
            WeaponVfxRuntimeAssets.MuzzleFlash02,
            WeaponVfxRuntimeAssets.MuzzleFlash03,
            WeaponVfxRuntimeAssets.HitImpactConcrete01,
            WeaponVfxRuntimeAssets.HitImpactConcrete02,
            // Added with the metal/wood families (#140) for the same reason the impacts were added
            // in the first place: metal spawns, reports three live systems and renders no visible
            // spark in game, which is indistinguishable from "five stretched particles are simply
            // too subtle to notice" until the asset is put 1.5 m in front of the camera on its own.
            WeaponVfxRuntimeAssets.HitImpactMetal01,
            WeaponVfxRuntimeAssets.HitImpactWood01,
            WeaponVfxRuntimeAssets.HitImpactWood02,
        };

        private int _isolationIndex;
        private int _lastFrame = -1;
        private bool _loggedAlive;
        private bool _autoSpawned;
        private float _controlledSince = -1f;

        /// <summary>
        /// Attach to Better Armory's persistent runner — a DontDestroyOnLoad + HideAndDontSave
        /// GameObject that outlives every scene load. It used to attach to the PLUGIN's GameObject,
        /// which was wrong: that is BepInEx's own <c>BepInEx_Manager</c> object, and with
        /// <c>[Chainloader] HideManagerGameObject</c> false (its raw default) BepInEx destroys it on
        /// the first scene transition, so this component was attached, logged, and then never ticked
        /// again for the rest of the session (#277).
        /// Idempotent.
        /// </summary>
        internal static void Ensure()
        {
            GameObject host = Y4NGZPersistentRunner.Host;
            if (host == null || host.GetComponent<WeaponDevSpawnHost>() != null)
                return;

            host.AddComponent<WeaponDevSpawnHost>();
            Plugin.Log?.LogInfo($"[Y4NGZWeapons] Dev spawn host attached (enabled={Enabled}, autoSpawn={AutoSpawn}, shotgun={SpawnKey}, revolver={SpawnRevolverKey}, flamethrower={SpawnFlamethrowerKey}, native={SpawnNativeKey}).");
        }

        private void Update()
        {
            if (!_loggedAlive)
            {
                _loggedAlive = true;
                Plugin.Log?.LogInfo($"[Y4NGZWeapons] Dev spawn host Update is live (enabled={Enabled}, key={SpawnKey}, " +
                    $"keyboard={(Keyboard.current != null ? "ok" : "null")}).");
            }

            // Checked before the dev-spawn gate: the isolation test is a rendering diagnostic, not a
            // spawner. It needs no host, no registration and no NetworkManager, and it is controlled
            // by its own config pair rather than by whether dev spawning happens to be on.
            if (TryVfxIsolationTest())
                return;

            if (!Enabled)
                return;

            TryAutoSpawn();

            Keyboard keyboard = Keyboard.current;
            if (keyboard == null)
                return;

            bool shotgunPressed = keyboard[SpawnKey].wasPressedThisFrame;
            bool revolverPressed = keyboard[SpawnRevolverKey].wasPressedThisFrame;
            bool flamethrowerPressed = keyboard[SpawnFlamethrowerKey].wasPressedThisFrame;
            bool nativePressed = keyboard[SpawnNativeKey].wasPressedThisFrame;
            if (!shotgunPressed && !revolverPressed && !flamethrowerPressed && !nativePressed)
                return;

            if (_lastFrame == Time.frameCount)
                return;
            _lastFrame = Time.frameCount;

            if (nativePressed)
            {
                bool any = false;
                foreach (WeaponConfig native in WeaponCatalog.AllNative())
                {
                    any = true;
                    Plugin.Log?.LogInfo($"[Y4NGZWeapons] Dev spawn key pressed — attempting native {native.DisplayName} spawn.");
                    NativeWeaponRegistry.DebugSpawnAtLocalPlayer(native);
                }

                if (!any)
                    Plugin.Log?.LogInfo("[Y4NGZWeapons] Dev spawn key pressed — no native weapons are registered.");
                return;
            }

            WeaponConfig config = flamethrowerPressed ? WeaponCatalog.FlameThrower
                : revolverPressed ? WeaponCatalog.Revolver
                : WeaponCatalog.HeavyShotgun;
            Plugin.Log?.LogInfo($"[Y4NGZWeapons] Dev spawn key pressed — attempting {config.DisplayName} spawn.");
            WeaponRuntimeRegistry.DebugSpawnAtLocalPlayer(config);
        }

        /// <summary>
        /// Spawn the muzzle flash unparented in front of the camera so it can be judged on its own.
        /// Returns true when it consumed the frame.
        ///
        /// Purely local and purely cosmetic — no network object, no host requirement — so unlike the
        /// weapon spawn keys a client can run this too.
        /// </summary>
        private bool TryVfxIsolationTest()
        {
            if (!VfxIsolationKey.HasValue || !WeaponVfxDiagnostics.Enabled)
                return false;

            Keyboard keyboard = Keyboard.current;
            if (keyboard == null || !keyboard[VfxIsolationKey.Value].wasPressedThisFrame)
                return false;

            if (_lastFrame == Time.frameCount)
                return true;
            _lastFrame = Time.frameCount;

            string prefabName = IsolationPrefabs[_isolationIndex];
            _isolationIndex = (_isolationIndex + 1) % IsolationPrefabs.Length;
            Plugin.Log?.LogInfo($"[Y4NGZWeapons] VFX isolation test key pressed — spawning '{prefabName}' " +
                $"({_isolationIndex}/{IsolationPrefabs.Length} next).");
            WeaponMuzzleFlash.PlayIsolatedInFrontOfCamera(prefabName);
            return true;
        }

        private void TryAutoSpawn()
        {
            if (_autoSpawned || !AutoSpawn)
                return;

            NetworkManager network = NetworkManager.Singleton;
            PlayerControllerB player = StartOfRound.Instance != null ? StartOfRound.Instance.localPlayerController : null;
            if (network == null || !network.IsServer || player == null || !player.isPlayerControlled || player.isPlayerDead)
            {
                _controlledSince = -1f;
                return;
            }

            // Wait a couple seconds after gaining control so the ship/player are settled.
            if (_controlledSince < 0f)
                _controlledSince = Time.time;
            if (Time.time - _controlledSince < 2.5f)
                return;

            _autoSpawned = true;
            Plugin.Log?.LogInfo("[Y4NGZWeapons] Dev auto-spawn firing (host + player controlled).");
            WeaponRuntimeRegistry.DebugSpawnAtLocalPlayer(WeaponCatalog.HeavyShotgun);
        }
    }
}
