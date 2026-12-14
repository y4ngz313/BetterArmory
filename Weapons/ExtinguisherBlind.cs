using System;
using BetterArmory.Ui;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The Extinguisher's teammate blind (#675, W7-X2), copied from vanilla steam: a burst
    /// <c>SteamValveHazard</c> sets <c>HUDManager.increaseHelmetCondensation</c> and calls
    /// <c>DisplayStatusEffect("VISIBILITY LOW!...")</c> every frame on the client whose own player
    /// stands in it (SteamValveHazard.cs:83-87). <c>HUDManager.HelmetCondensationDrops</c> raises the
    /// condensation while the flag is set, clears the flag each frame and lets it decay once nobody
    /// sets it (HUDManager.cs:1524-1548), so the blind sets it every frame and simply stops to fade.
    ///
    /// <b>Host.</b> The cone sweep (<see cref="ExtinguisherStreamDriver"/>, server only) calls
    /// <see cref="HostMark"/> for every player it hits. <see cref="ExtinguisherRules.EvaluateBlindTarget"/>
    /// refuses the holder, the uncontrolled and the dead, and everyone while the host's
    /// <c>Blind Enabled</c> is off. A <see cref="HostBlindTable"/> keyed by <c>actualClientId</c>
    /// (never <c>playerClientId</c>, #390) holds each expiry and says when to tell the victim: the
    /// victim's client through <see cref="ExtinguisherBlindNet.Send"/>, or the host itself directly
    /// through <see cref="VictimApply"/>. The table is pruned every frame.
    ///
    /// <b>Victim.</b> A <see cref="VictimBlindState"/> holds what this peer was told. While it is
    /// active, every frame sets the HUD flag, shows <see cref="ExtinguisherRules.BlindStatusText"/>
    /// and keeps a veil (<see cref="ExtinguisherContentAssets.CreateVeilObject"/>) under the local
    /// player's gameplay camera. At the expiry the veil stops emitting and its particles die out; it
    /// stays cached, hidden, for the next blind. The local player's death or loss of control ends the
    /// blind at once and clears the veil.
    ///
    /// Both clocks are <c>NetworkManager.ServerTime.TimeAsFloat</c>. There is no stop message. Round
    /// start, ship leave, end of game and disconnect call <see cref="ResetAll"/>
    /// (<see cref="Patches.ExtinguisherPatches"/>). A late joiner has nothing to restore: it starts
    /// with no blind, and the host's next sweep that hits it sends one.
    /// </summary>
    internal static class ExtinguisherBlind
    {
        private const string LogPrefix = "[Extinguisher] ";
        private const float ErrorLogIntervalSeconds = 2f;
        /// <summary>A veil that failed to build is not tried again sooner than this.</summary>
        private const float VeilRetrySeconds = 2f;
        /// <summary>A released veil is hidden this long after its longest particle life.</summary>
        private const float VeilHideMarginSeconds = 0.1f;
        /// <summary>Upper bound on the wait before a released veil is hidden.</summary>
        private const float VeilTailCapSeconds = 3f;

        private static readonly HostBlindTable HostTable = new HostBlindTable();
        private static readonly VictimBlindState Victim = new VictimBlindState();
        private static Vector3 _spraySourceWorld;

        private static ExtinguisherBlindRunner _runner;
        private static GameObject _veil;
        private static ParticleSystem[] _veilSystems = Array.Empty<ParticleSystem>();
        private static float _veilTailSeconds;
        private static bool _veilEmitting;
        // The veil is active (emitting, or released and still fading); false once hidden.
        private static bool _veilVisible;
        private static float _veilHideAt;
        private static float _nextVeilBuildAt;
        private static float _nextErrorLogAt;

        /// <summary>
        /// Host only. A spray hit on <paramref name="victim"/> by the extinguisher
        /// <paramref name="holder"/> holds: blinded for the host's <c>Blind Seconds</c> from now
        /// (server clock), or longer if it already is. Ignores null, every call on a client and every
        /// player <see cref="ExtinguisherRules.EvaluateBlindTarget"/> refuses.
        /// </summary>
        internal static void HostMark(PlayerControllerB victim, PlayerControllerB holder, Vector3 sourceWorld)
        {
            if (victim == null)
                return;

            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsServer || !manager.IsListening)
                return;

            ExtinguisherTuning tuning = WeaponCatalog.Extinguisher.Extinguisher;
            bool enabled = tuning == null || tuning.BlindEnabled;
            bool isHolder = holder != null && victim == holder;
            BlindTargetVerdict verdict = ExtinguisherRules.EvaluateBlindTarget(
                enabled, isHolder, victim.isPlayerControlled, victim.isPlayerDead);
            if (verdict != BlindTargetVerdict.Accept)
                return;

            float seconds = ExtinguisherRules.ClampBlindSeconds(tuning != null ? tuning.BlindSeconds : float.NaN);
            ulong victimClientId = victim.actualClientId;
            EnsureRunner();
            if (!HostTable.Mark(victimClientId, manager.ServerTime.TimeAsFloat, seconds, out float expiry))
                return;

            // The host never messages itself: when it is the victim it applies the blind here.
            if (victimClientId == manager.LocalClientId)
                VictimApply(expiry, sourceWorld);
            else
                ExtinguisherBlindNet.Send(
                    victimClientId, expiry, new ExtinguisherVec3(sourceWorld.x, sourceWorld.y, sourceWorld.z));
        }

        /// <summary>
        /// This peer, as the victim, is blinded until <paramref name="expiryServerTime"/> (server
        /// clock). Reached from a received Blind message and from the host's own direct path. A late
        /// message whose expiry has passed starts nothing, and nothing starts while the local player
        /// is dead or not controlled.
        /// </summary>
        internal static void VictimApply(float expiryServerTime, Vector3 sourceWorld)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening)
                return;

            PlayerControllerB local = LocalPlayer();
            if (!CanBeBlinded(local))
                return;

            BlindApplyResult result = Victim.Apply(expiryServerTime, manager.ServerTime.TimeAsFloat);
            if (result != BlindApplyResult.Started && result != BlindApplyResult.Refreshed)
                return;

            _spraySourceWorld = sourceWorld;
            EnsureRunner();
            if (VisorExternalBridge.IsVisorFogActive)
            {
                VisorExternalBridge.ReportSteamSpray(sourceWorld, 1f, 0.45f);
                ReleaseVeil();
            }
            else
            {
                ShowVeil(local);
            }
        }

        /// <summary>
        /// Every boundary: the host forgets every blind, this peer's blind ends and the veil is
        /// destroyed. Safe on every peer, at any time, with or without a NetworkManager.
        /// </summary>
        internal static void ResetAll()
        {
            bool wasEngaged = Victim.Stop();
            HostTable.Clear();
            DestroyVeil();
            if (wasEngaged)
                VisorExternalBridge.ClearAll();
        }

        /// <summary>Creates the hidden, persistent runner on first use. Idempotent.</summary>
        private static void EnsureRunner()
        {
            if (_runner != null)
                return;

            GameObject host = new GameObject("BetterArmoryExtinguisherBlindRunner");
            UnityEngine.Object.DontDestroyOnLoad(host);
            host.hideFlags = HideFlags.HideAndDontSave;
            _runner = host.AddComponent<ExtinguisherBlindRunner>();
        }

        /// <summary>
        /// One pass per frame: the host's prune, then this peer's blind, then hiding a released veil
        /// whose particles have died. Nothing runs while there is no blind on either side and no
        /// veil showing.
        /// </summary>
        private static void Tick()
        {
            if (HostTable.Count == 0 && !Victim.Engaged && !_veilVisible)
                return;

            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening)
            {
                // No session: nobody to tell and nothing to show.
                HostTable.Clear();
                if (Victim.Stop())
                    ClearVeil();
                HideReleasedVeil();
                return;
            }

            float now = manager.ServerTime.TimeAsFloat;
            if (HostTable.Count > 0)
            {
                // Only a server marks; a peer that is no longer one has nobody to tell.
                if (manager.IsServer)
                    HostTable.Prune(now);
                else
                    HostTable.Clear();
            }

            if (Victim.Engaged)
                VictimStep(now);

            HideReleasedVeil();
        }

        /// <summary>Victim: at the expiry release the veil; on death or loss of control end the
        /// blind and clear the veil; else this frame's HUD flag, status line and veil.</summary>
        private static void VictimStep(float now)
        {
            if (Victim.Tick(now))
            {
                ReleaseVeil();
                return;
            }

            PlayerControllerB local = LocalPlayer();
            if (!CanBeBlinded(local))
            {
                Victim.Stop();
                ClearVeil();
                VisorExternalBridge.ClearAll();
                return;
            }

            // Drive Y4NGZUI's HDRP visor fog/condensation/beads/directional bloom when active;
            // keep vanilla helmet condensation + camera veil fallback when standalone or visor fog is off.
            if (VisorExternalBridge.IsVisorFogActive)
            {
                VisorExternalBridge.ReportSteamSpray(_spraySourceWorld, 1f, 0.45f);
                ReleaseVeil();
            }
            else
            {
                ShowVeil(local);
            }

            HUDManager hud = HUDManager.Instance;
            if (hud != null)
            {
                // Vanilla clears the flag after each use, so it is set again every frame.
                hud.increaseHelmetCondensation = true;
                hud.DisplayStatusEffect(ExtinguisherRules.BlindStatusText);
            }
        }

        private static PlayerControllerB LocalPlayer()
        {
            StartOfRound round = StartOfRound.Instance;
            return round != null ? round.localPlayerController : null;
        }

        private static bool CanBeBlinded(PlayerControllerB local) =>
            local != null && local.isPlayerControlled && !local.isPlayerDead;

        /// <summary>The veil exists under the local player's gameplay camera and emits: built on
        /// first use, rebuilt when it or the camera was destroyed, moved when the camera changed.</summary>
        private static void ShowVeil(PlayerControllerB local)
        {
            Camera camera = local.gameplayCamera;
            if (camera == null)
                return;

            Transform parent = camera.transform;
            if (_veil == null)
            {
                ForgetVeil();
                if (Time.unscaledTime < _nextVeilBuildAt)
                    return;
                BuildVeil(parent);
                if (_veil == null)
                    return;
            }
            else if (_veil.transform.parent != parent)
            {
                Transform veil = _veil.transform;
                veil.SetParent(parent, false);
                veil.localPosition = Vector3.zero;
                veil.localRotation = Quaternion.identity;
            }

            if (_veilEmitting)
                return;

            if (!_veil.activeSelf)
                _veil.SetActive(true);
            for (int i = 0; i < _veilSystems.Length; i++)
            {
                if (_veilSystems[i] != null)
                    _veilSystems[i].Play(false);
            }

            _veilEmitting = true;
            _veilVisible = true;
        }

        private static void BuildVeil(Transform parent)
        {
            ExtinguisherTuning tuning = WeaponCatalog.Extinguisher.Extinguisher;
            float density = ExtinguisherRules.ClampSprayDensity(tuning != null ? tuning.SprayDensity : float.NaN);
            _veil = ExtinguisherContentAssets.CreateVeilObject(parent, density);
            if (_veil == null)
            {
                _nextVeilBuildAt = Time.unscaledTime + VeilRetrySeconds;
                return;
            }

            _veilSystems = _veil.GetComponentsInChildren<ParticleSystem>(true);
            _veilTailSeconds = 0f;
            for (int i = 0; i < _veilSystems.Length; i++)
                _veilTailSeconds = Mathf.Max(_veilTailSeconds, _veilSystems[i].main.startLifetime.constantMax);
            _veilTailSeconds = Mathf.Min(_veilTailSeconds, VeilTailCapSeconds);
        }

        /// <summary>The blind's end: the veil stops emitting and its particles die out (vanilla's
        /// condensation decays the same way once the flag stops).</summary>
        private static void ReleaseVeil()
        {
            if (!_veilEmitting)
                return;

            for (int i = 0; i < _veilSystems.Length; i++)
            {
                if (_veilSystems[i] != null)
                    _veilSystems[i].Stop(false, ParticleSystemStopBehavior.StopEmitting);
            }

            _veilEmitting = false;
            _veilHideAt = Time.time + _veilTailSeconds + VeilHideMarginSeconds;
        }

        /// <summary>Death, loss of control or a lost session: the veil goes at once, kept cached.</summary>
        private static void ClearVeil()
        {
            _veilEmitting = false;
            _veilVisible = false;
            if (_veil == null)
                return;

            for (int i = 0; i < _veilSystems.Length; i++)
            {
                if (_veilSystems[i] != null)
                    _veilSystems[i].Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
            }

            _veil.SetActive(false);
        }

        /// <summary>A released veil is hidden once its last particle has died.</summary>
        private static void HideReleasedVeil()
        {
            if (!_veilVisible || _veilEmitting || Time.time < _veilHideAt)
                return;

            _veilVisible = false;
            if (_veil != null && _veil.activeSelf)
                _veil.SetActive(false);
        }

        private static void DestroyVeil()
        {
            if (_veil != null)
                UnityEngine.Object.Destroy(_veil);
            ForgetVeil();
        }

        private static void ForgetVeil()
        {
            _veil = null;
            _veilSystems = Array.Empty<ParticleSystem>();
            _veilEmitting = false;
            _veilVisible = false;
        }

        /// <summary>Rate-limited, so a broken frame cannot flood the log.</summary>
        private static void LogError(Exception e)
        {
            if (Time.unscaledTime < _nextErrorLogAt)
                return;

            _nextErrorLogAt = Time.unscaledTime + ErrorLogIntervalSeconds;
            Plugin.Log?.LogWarning(LogPrefix + "blind tick failed: " + e.Message);
        }

        /// <summary>The blind's own persistent host (hidden, <c>DontDestroyOnLoad</c>).</summary>
        private sealed class ExtinguisherBlindRunner : MonoBehaviour
        {
            private void Update()
            {
                try
                {
                    Tick();
                }
                catch (Exception e)
                {
                    // A failing frame ends this peer's blind, so it cannot fail every frame.
                    LogError(e);
                    Victim.Stop();
                    DestroyVeil();
                }
            }
        }
    }
}
