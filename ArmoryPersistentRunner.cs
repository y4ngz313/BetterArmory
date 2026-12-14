using System.Collections;
using BetterArmory.Ui;
using UnityEngine;
using Y4NGZUpgrades.HUD;
using Y4NGZUpgrades.Interactive.Feedback;
using Y4NGZUpgrades.Weapons;
using Y4NGZUpgrades.Weapons.Patches;

namespace BetterArmory
{
    /// <summary>
    /// Better Armory's own coroutine host and per-frame janitor driver — the local equivalent of
    /// <c>Y4NGZUpgrades.Y4NGZPersistentRunner</c> (#211, moved here by #266).
    ///
    /// The reason it exists: the grenade throw runs a coroutine whose <c>finally</c> performs every
    /// restoration step, and an abandoned coroutine never runs that <c>finally</c>. A host that
    /// survives scene loads and player teardown keeps the routine running, and its Update drives
    /// the janitor that forces cleanup when the routine is gone anyway. It is also the only object
    /// in the plugin guaranteed to keep ticking for a whole session, so anything with the same
    /// lifetime requirement belongs on it.
    ///
    /// It polls the Y4NGZUI-first gameplay visibility bridge (see <see cref="ArmoryUiStyle"/>) so
    /// the ammo counter and whichever reticle renderer is active hide with the rest of the HUD.
    /// Y4NGZUpgrades used to push that through an event subscription this assembly cannot take.
    /// </summary>
    internal static class ArmoryPersistentRunner
    {
        private static ArmoryPersistentRunnerBehaviour _runner;

        /// <summary>
        /// The persistent host GameObject, created on demand. This is the ONLY object in the plugin
        /// that is guaranteed to keep ticking for the whole session: BepInEx destroys its own
        /// <c>BepInEx_Manager</c> object on the first scene load when
        /// <c>[Chainloader] HideManagerGameObject</c> is false (its raw default), taking every
        /// MonoBehaviour attached to the plugin down with it (#277). Anything that must keep
        /// receiving Update belongs here, not on the plugin.
        /// </summary>
        internal static GameObject Host
        {
            get
            {
                Ensure();
                return _runner != null ? _runner.gameObject : null;
            }
        }

        /// <summary>Idempotent; safe to call from any thread-affine Unity context.</summary>
        internal static void Ensure()
        {
            if (_runner != null)
                return;

            GameObject host = new GameObject("BetterArmoryPersistentRunner");
            Object.DontDestroyOnLoad(host);
            host.hideFlags = HideFlags.HideAndDontSave;
            _runner = host.AddComponent<ArmoryPersistentRunnerBehaviour>();
        }

        /// <summary>
        /// Starts <paramref name="routine"/> on the persistent host. Returns null only if the host
        /// could not be created, which callers must treat as "run the cleanup path now".
        /// </summary>
        internal static Coroutine Run(IEnumerator routine)
        {
            if (routine == null)
                return null;

            Ensure();
            return _runner != null ? _runner.StartCoroutine(routine) : null;
        }

        /// <summary>Stops a routine started by <see cref="Run"/>. Null-safe and idempotent.</summary>
        internal static void Stop(Coroutine routine)
        {
            if (routine == null || _runner == null)
                return;

            _runner.StopCoroutine(routine);
        }

        private sealed class ArmoryPersistentRunnerBehaviour : MonoBehaviour
        {
            private const float VisibilitySampleInterval = 0.25f;

            private float _nextVisibilitySampleAt;
            private bool _lastVisible = true;

            private void Update()
            {
                GrenadeThrowPatches.TickLocalThrowJanitor();
                MolotovFirePools.TickServer();
                CryoIcePools.Tick();
                SampleGameplayUiVisibility();
            }

            private void SampleGameplayUiVisibility()
            {
                if (Time.unscaledTime < _nextVisibilitySampleAt)
                    return;
                _nextVisibilitySampleAt = Time.unscaledTime + VisibilitySampleInterval;

                bool visible = ArmoryUiStyle.GameplayUiVisible;
                if (visible == _lastVisible)
                    return;

                _lastVisible = visible;
                AmmoCounterHud.SetPresentationVisible(visible);
                CombatReticleHostBridge.SetPresentationVisible(visible);
            }
        }
    }
}
