using System;
using System.Collections.Generic;
using BetterArmory.Ui;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons.Control
{
    /// <summary>
    /// Shared player crowd-control runtime: Cryo Freeze (solid lock + Y4NGZUI visor frost + 2x damage),
    /// Cryo Ice Floor (slow + slippery horizontal momentum), Net Gun snare (very slow movement, hands
    /// free, hold movement to snap free), plus a local-only hook for Riot Shield brace move and look
    /// speed. Never permanently mutates <c>PlayerControllerB.movementSpeed</c>;
    /// <see cref="ControlPatches"/> restores the exact original speed in <c>Update</c>'s Finalizer.
    /// </summary>
    internal static class PlayerControlEffects
    {
        private static readonly MultiChannelControlTable Table = new MultiChannelControlTable();
        private static readonly List<ulong> ScratchIds = new List<ulong>();

        private static float _localNetBreakProgress;
        private static bool _localWasFrozen;
        private static bool _localWasNetted;
        private static Vector3 _localIceCarryVelocity;
        private static float _localWeaponMoveMultiplier = 1f;
        private static bool _localWeaponSuppressSprint;
        private static float _localWeaponLookMultiplier = 1f;
        private static PlayerControlRunner _runner;

        /// <summary>Raised on every peer when a player's control visual (ice shell / draped net) toggles.</summary>
        internal static event Action<PlayerControllerB, ControlEffectKind, bool> PlayerVisualChanged;

        /// <summary>Local-only progress in [0, 1] while trapped in a Net Gun snare (for HUD struggle tip).</summary>
        internal static float LocalNetBreakProgress => _localNetBreakProgress;
        internal static bool LocalIsNetted => _localWasNetted;
        internal static bool LocalIsFrozen => _localWasFrozen;

        /// <summary>Look speed multiplier for the local player: below 1 only while a weapon constraint
        /// (a braced Riot Shield) is set, else exactly 1.</summary>
        internal static float LocalLookMultiplier => _localWeaponLookMultiplier;

        /// <summary>Local-only weapon mobility constraint (used by Riot Shield brace; cleared on unbrace/unequip).</summary>
        internal static void SetLocalWeaponMobility(float speedMultiplier, bool suppressSprint, float lookMultiplier)
        {
            _localWeaponMoveMultiplier = ControlRules.ClampMultiplier(speedMultiplier);
            _localWeaponSuppressSprint = suppressSprint;
            _localWeaponLookMultiplier = ControlRules.ClampMultiplier(lookMultiplier);
        }

        internal static void ClearLocalWeaponMobility()
        {
            _localWeaponMoveMultiplier = 1f;
            _localWeaponSuppressSprint = false;
            _localWeaponLookMultiplier = 1f;
        }

        internal static bool HostApply(
            PlayerControllerB victim, ControlEffectKind kind, float moveMult, float param, float durationSeconds)
        {
            if (victim == null || !victim.isPlayerControlled || victim.isPlayerDead)
                return false;

            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsServer || !manager.IsListening)
                return false;

            float duration = ControlRules.ClampDuration(durationSeconds);
            if (duration <= 0f)
                return false;

            ulong victimClientId = victim.actualClientId;
            float expiry = manager.ServerTime.TimeAsFloat + duration;
            PeerApply(victimClientId, kind, moveMult, param, expiry);
            PlayerControlNet.BroadcastState(victimClientId, kind, moveMult, param, expiry);
            return true;
        }

        internal static bool HostClear(PlayerControllerB victim, ControlEffectKind kind)
        {
            if (victim == null)
                return false;
            return HostClearByClientId(victim.actualClientId, kind);
        }

        internal static bool HostClearByClientId(ulong victimClientId, ControlEffectKind kind)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsServer || !manager.IsListening)
                return false;

            bool had = Table.HasActive(victimClientId, kind, manager.ServerTime.TimeAsFloat);
            PeerClear(victimClientId, kind);
            if (had)
                PlayerControlNet.BroadcastClear(victimClientId, kind);
            return had;
        }

        internal static void PeerApply(
            ulong victimClientId, ControlEffectKind kind, float moveMult, float param, float expiryServerTime)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening)
                return;

            float now = manager.ServerTime.TimeAsFloat;
            bool wasActive = Table.HasActive(victimClientId, kind, now);
            if (!Table.Apply(victimClientId, kind, moveMult, param, expiryServerTime, now))
                return;

            EnsureRunner();
            if (!wasActive)
            {
                PlayerControllerB player = FindPlayerByClientId(victimClientId);
                if (player != null)
                {
                    NotifyVisual(player, kind, true);
                    if (IsLocalPlayer(player) && kind == ControlEffectKind.NetSnare)
                        _localNetBreakProgress = 0f;
                }
            }
        }

        internal static void PeerClear(ulong victimClientId, ControlEffectKind kind)
        {
            bool cleared = Table.ClearKind(victimClientId, kind);
            PlayerControllerB player = FindPlayerByClientId(victimClientId);
            if (cleared && player != null)
                NotifyVisual(player, kind, false);

            if (player != null && IsLocalPlayer(player))
            {
                if (kind == ControlEffectKind.CryoFreeze)
                {
                    _localWasFrozen = false;
                    VisorExternalBridge.ClearFrost();
                }
                else if (kind == ControlEffectKind.NetSnare)
                {
                    _localWasNetted = false;
                    _localNetBreakProgress = 0f;
                }
            }
        }

        internal static bool IsFrozen(PlayerControllerB player)
        {
            if (Table.Count == 0 || player == null || !player.isPlayerControlled || player.isPlayerDead)
                return false;
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening)
                return false;
            return Table.HasActive(player.actualClientId, ControlEffectKind.CryoFreeze, manager.ServerTime.TimeAsFloat);
        }

        internal static bool IsNetted(PlayerControllerB player)
        {
            if (Table.Count == 0 || player == null || !player.isPlayerControlled || player.isPlayerDead)
                return false;
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening)
                return false;
            return Table.HasActive(player.actualClientId, ControlEffectKind.NetSnare, manager.ServerTime.TimeAsFloat);
        }

        /// <summary>
        /// Evaluated by <see cref="ControlPatches"/> inside <c>PlayerControllerB.Update</c> Prefix on the
        /// local controlled player only. Returns whether any movement constraint applies this frame.
        /// </summary>
        internal static bool QueryLocalMovementState(
            PlayerControllerB local,
            out float speedMultiplier,
            out bool freezeSolid,
            out bool suppressSprint,
            out bool onIce,
            out bool netted)
        {
            speedMultiplier = _localWeaponMoveMultiplier;
            freezeSolid = false;
            suppressSprint = _localWeaponSuppressSprint;
            onIce = false;
            netted = false;

            if (local == null || !local.isPlayerControlled || local.isPlayerDead)
            {
                ClearLocalOnlyEffects();
                return false;
            }

            NetworkManager manager = NetworkManager.Singleton;
            if (manager != null && manager.IsListening && Table.Count > 0)
            {
                float now = manager.ServerTime.TimeAsFloat;
                if (Table.Evaluate(
                        local.actualClientId, now,
                        out float controlMove, out _,
                        out bool frozen, out bool isNetted, out bool isIce))
                {
                    if (controlMove < speedMultiplier)
                        speedMultiplier = controlMove;
                    freezeSolid = frozen;
                    netted = isNetted;
                    onIce = isIce && !frozen;
                    if (frozen || isNetted)
                        suppressSprint = true;
                }
            }

            // Drive Y4NGZUI visor frost & status feedback while locally frozen.
            if (freezeSolid)
            {
                _localWasFrozen = true;
                VisorExternalBridge.ReportFrost(1.0f, 0.45f);
                HUDManager hud = HUDManager.Instance;
                if (hud != null)
                    hud.DisplayStatusEffect("FROZEN SOLID!\n\nTaking 2x damage");
            }
            else if (_localWasFrozen)
            {
                _localWasFrozen = false;
                VisorExternalBridge.ClearFrost();
            }

            // Advance Net Gun break-free struggle while netted (hands stay free!).
            if (netted)
            {
                _localWasNetted = true;
                bool holdingMove = local.moveInputVector.sqrMagnitude > 0.04f;
                Table.TryGetParam(local.actualClientId, ControlEffectKind.NetSnare, out float breakParam);
                _localNetBreakProgress = ControlRules.AdvanceNetBreakProgress(
                    _localNetBreakProgress, holdingMove, Time.deltaTime,
                    ControlRules.DecodeNetBreakParam(breakParam));

                HUDManager hud = HUDManager.Instance;
                if (hud != null)
                {
                    int pct = Mathf.Clamp(Mathf.RoundToInt(_localNetBreakProgress * 100f), 0, 100);
                    hud.DisplayStatusEffect($"SNARED IN NET ({pct}%)\n\nHold movement to break free");
                }

                if (_localNetBreakProgress >= 1f)
                {
                    _localNetBreakProgress = 0f;
                    _localWasNetted = false;
                    CompleteLocalNetBreakFree(local);
                    netted = false;
                    speedMultiplier = _localWeaponMoveMultiplier;
                    suppressSprint = _localWeaponSuppressSprint;
                }
            }
            else if (_localWasNetted)
            {
                _localWasNetted = false;
                _localNetBreakProgress = 0f;
            }

            return freezeSolid || suppressSprint || onIce || netted || speedMultiplier < 0.999f;
        }

        /// <summary>Adds gentle low-traction ice momentum slide in <c>PlayerControllerB.Update</c> Postfix.</summary>
        internal static void StepLocalIceSlip(PlayerControllerB local, bool onIce, Vector3 preMovePos)
        {
            if (local == null || !onIce || local.isPlayerDead || !local.isPlayerControlled)
            {
                _localIceCarryVelocity = Vector3.Lerp(_localIceCarryVelocity, Vector3.zero, Mathf.Clamp01(Time.deltaTime * 10f));
                return;
            }

            float dt = Time.deltaTime;
            if (dt <= 0.0001f)
                return;

            Vector3 stepVel = (local.transform.position - preMovePos) / dt;
            stepVel.y = 0f;
            if (stepVel.sqrMagnitude > 0.05f)
            {
                _localIceCarryVelocity = Vector3.Lerp(_localIceCarryVelocity, Vector3.ClampMagnitude(stepVel, 5.5f), Mathf.Clamp01(dt * 3.5f));
            }
            else
            {
                _localIceCarryVelocity = Vector3.Lerp(_localIceCarryVelocity, Vector3.zero, Mathf.Clamp01(dt * 1.4f));
            }

            // Apply a subtle low-traction glide along the carry vector when steering changes or releases.
            if (_localIceCarryVelocity.sqrMagnitude > 0.15f)
            {
                Vector3 glide = _localIceCarryVelocity * 0.35f;
                Vector3 nextForce = local.externalForceAutoFade + glide * dt * 4.5f;
                if (nextForce.sqrMagnitude > 25f)
                    nextForce = nextForce.normalized * 5f;
                local.externalForceAutoFade = new Vector3(nextForce.x, local.externalForceAutoFade.y, nextForce.z);
            }
        }

        internal static void ResetAll()
        {
            StartOfRound round = StartOfRound.Instance;
            PlayerControllerB[] players = round != null ? round.allPlayerScripts : null;
            if (players != null)
            {
                for (int i = 0; i < players.Length; i++)
                {
                    if (players[i] == null)
                        continue;
                    NotifyVisual(players[i], ControlEffectKind.CryoFreeze, false);
                    NotifyVisual(players[i], ControlEffectKind.NetSnare, false);
                }
            }
            Table.Clear();
            ScratchIds.Clear();
            ClearLocalOnlyEffects();
            ClearLocalWeaponMobility();
        }

        private static void ClearLocalOnlyEffects()
        {
            if (_localWasFrozen)
            {
                _localWasFrozen = false;
                VisorExternalBridge.ClearFrost();
            }
            _localWasNetted = false;
            _localNetBreakProgress = 0f;
            _localIceCarryVelocity = Vector3.zero;
        }

        private static void CompleteLocalNetBreakFree(PlayerControllerB local)
        {
            if (local == null)
                return;
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening)
                return;

            AudioClip snap = WeaponSoundRegistry.GetEffectClip("netgun_snap_free");
            if (snap != null && local.movementAudio != null)
                local.movementAudio.PlayOneShot(snap, 0.9f);

            if (manager.IsServer)
                HostClear(local, ControlEffectKind.NetSnare);
            else
            {
                PeerClear(local.actualClientId, ControlEffectKind.NetSnare);
                PlayerControlNet.SendBreakFreeToHost(local.actualClientId, ControlEffectKind.NetSnare);
            }
        }

        private static void TickCleanup()
        {
            if (Table.Count == 0)
                return;
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening)
            {
                ResetAll();
                return;
            }

            float now = manager.ServerTime.TimeAsFloat;
            Table.CopyIdsTo(ScratchIds);
            for (int i = 0; i < ScratchIds.Count; i++)
            {
                ulong id = ScratchIds[i];
                PlayerControllerB player = FindPlayerByClientId(id);
                bool alive = player != null && player.isPlayerControlled && !player.isPlayerDead;
                bool any = Table.Evaluate(id, now, out _, out _, out bool frozen, out bool netted, out _);
                if (!alive || !any)
                {
                    if (player != null)
                    {
                        NotifyVisual(player, ControlEffectKind.CryoFreeze, false);
                        NotifyVisual(player, ControlEffectKind.NetSnare, false);
                    }
                    Table.Remove(id);
                    if (player != null && IsLocalPlayer(player))
                        ClearLocalOnlyEffects();
                }
                else if (player != null)
                {
                    if (!frozen) NotifyVisual(player, ControlEffectKind.CryoFreeze, false);
                    if (!netted) NotifyVisual(player, ControlEffectKind.NetSnare, false);
                }
            }
            ScratchIds.Clear();
        }

        private static PlayerControllerB FindPlayerByClientId(ulong actualClientId)
        {
            StartOfRound round = StartOfRound.Instance;
            PlayerControllerB[] players = round != null ? round.allPlayerScripts : null;
            if (players == null)
                return null;
            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB p = players[i];
                if (p != null && p.actualClientId == actualClientId)
                    return p;
            }
            return null;
        }

        private static bool IsLocalPlayer(PlayerControllerB player)
        {
            PlayerControllerB local = GameNetworkManager.Instance?.localPlayerController;
            return player != null && local != null && player == local;
        }

        private static void NotifyVisual(PlayerControllerB player, ControlEffectKind kind, bool active)
        {
            try { PlayerVisualChanged?.Invoke(player, kind, active); }
            catch (Exception e)
            {
                if (LogGate.Every("BetterArmory.PlayerControl.visual", 10))
                    Plugin.Log?.LogWarning("[Control] player visual callback threw: " + e.Message);
            }
        }

        private static void EnsureRunner()
        {
            if (_runner != null)
                return;
            var host = new GameObject("BetterArmoryPlayerControlRunner");
            UnityEngine.Object.DontDestroyOnLoad(host);
            host.hideFlags = HideFlags.HideAndDontSave;
            _runner = host.AddComponent<PlayerControlRunner>();
        }

        private sealed class PlayerControlRunner : MonoBehaviour
        {
            private void Update() => TickCleanup();
        }
    }
}
