using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using GameNetcodeStuff;
using HarmonyLib;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;
using Y4NGZInteractions.InteractionAnimationApi;
using BetterArmory.Interactive;

#pragma warning disable Harmony003

namespace Y4NGZUpgrades.Weapons.Patches
{
    /// <summary>
    /// Persistent-reserve grenade input, temporary held-item stow/restore, retargeted throw
    /// presentation, and server-authoritative projectile synchronization.
    ///
    /// <b>UNREGISTERED since 2026-08-22 (#283).</b> The hand grenade left the release surface with
    /// the grenade launcher, so the class-level <c>[HarmonyPatch]</c> attribute is commented out
    /// below. Harmony's <c>PatchAll</c> only processes a type that carries a Harmony attribute on
    /// the TYPE, so without it every method-level annotation in this file is inert and no patch is
    /// applied — the file still compiles and none of the mechanism is lost. Re-enabling the ability
    /// means restoring that one attribute, the "Keybinds / Grenade Key" bind and its conflict
    /// resolution in <c>Plugin</c>, the janitor tick in <c>ArmoryPersistentRunner</c>, the
    /// round-start dispatch in <c>ArmoryRoundLifecycle</c>, and the grenade pickup's
    /// <c>yield return</c> in <c>AmmoPickupCatalog.All()</c>.
    /// </summary>
    // [HarmonyPatch]
    internal static class GrenadeThrowPatches
    {
        private const string StartRequestMessage = "Y4NGZ_HandGrenade_StartRequest_v1";
        private const string StartMessage = "Y4NGZ_HandGrenade_Start_v1";
        private const string ReleaseRequestMessage = "Y4NGZ_HandGrenade_ReleaseRequest_v1";
        private const string ReleaseMessage = "Y4NGZ_HandGrenade_Release_v1";
        private const string DetonationMessage = "Y4NGZ_HandGrenade_Detonate_v1";

        private const string PackId = "y4ngz.upgrades.grenade.fp";
        private const string InteractionId = "y4ngz.grenade.throw";
        private const string ManifestFileName = "y4ngz-upgrades-grenade-livebody.manifest.json";
        private const float StowSeconds = 0.28f;
        private const string StowReason = "grenade-throw";
        // Backstop only: the throw routines release the stow in their own finally blocks.
        private const float StowTimeoutSeconds = 6f;
        private const float ReleaseAfterAnimationStart = 1.325f;
        private const float RestoreAfterRelease = 0.80f;
        // Wall-clock budget for one throw plus slack for a hitching frame. The janitor reaps the
        // throw once this expires, so it must sit above the sum of the three waits and below the
        // stow's own safety timeout — a stow reaped before its owner is reaped restores the item
        // while the throw still believes it owns the hands.
        private const float ThrowDeadlineMargin = 1.5f;
        private const float TicketLifetimeSeconds = 4f;
        private const float MaxReleasePositionError = 3f;

        private const string VanillaThrowState = "PullGrenadePin";
        private const string VanillaThrowFullPath = "UpperBodyEmotes.PullGrenadePin";
        private const int UpperBodyEmotesLayer = 3;
        private const float VanillaThrowSeconds = 1.16f;

        private static readonly int VanillaThrowHash = Animator.StringToHash(VanillaThrowState);
        private static readonly int VanillaThrowFullPathHash = Animator.StringToHash(VanillaThrowFullPath);
        private static readonly Dictionary<ulong, ServerThrowTicket> ServerTickets =
            new Dictionary<ulong, ServerThrowTicket>();
        private static readonly Dictionary<ulong, uint> RemotePresentations =
            new Dictionary<ulong, uint>();

        private static readonly string[] SuppressedActionNames =
        {
            "ActivateItem",
            "ItemSecondaryUse",
            "ItemTertiaryUse",
            "SwitchItem",
            "UseUtilitySlot",
            "DiscardHeldObject",
        };

        private static LocalThrow _activeThrow;

        private static bool _keyWasDown;
        private static bool _localThrowActive;
        private static bool _handlersRegistered;
        private static bool _packRegistered;
        private static bool _missingManifestLogged;
        private static float _nextRegistrationAttemptAt;
        private static uint _nextThrowId = 1u;

        [HarmonyPatch(typeof(PlayerControllerB), "ConnectClientToPlayerObject")]
        [HarmonyPostfix]
        private static void ConnectClientToPlayerObject_Postfix()
        {
            Y4NGZPersistentRunner.Ensure();
            RegisterNetworkHandlers();
            EnsurePackRegistered();
        }

        // Per-round reset, dispatched by RoundLifecycle.RoundStarted. It used to postfix
        // StartOfRound.StartGame, which never runs on a client (#214).
        internal static void OnRoundStarted()
        {
            Y4NGZPersistentRunner.Ensure();
            ForceCleanup("round-start", janitorForced: true);
            _keyWasDown = false;
            _localThrowActive = false;
            _nextThrowId = 1u;
            ServerTickets.Clear();
            RemotePresentations.Clear();
            HandGrenadeProjectile.DestroyAllActive();
            RegisterNetworkHandlers();
            EnsurePackRegistered();
        }

        [HarmonyPatch(typeof(StartOfRound), "EndOfGame")]
        [HarmonyPostfix]
        private static void EndOfGame_Postfix()
        {
            ForceCleanup("round-end", janitorForced: true);
            ServerTickets.Clear();
            RemotePresentations.Clear();
            HandGrenadeProjectile.DestroyAllActive();
        }

        [HarmonyPatch(typeof(GameNetworkManager), "Disconnect")]
        [HarmonyPostfix]
        private static void Disconnect_Postfix()
        {
            ForceCleanup("disconnect", janitorForced: true);
            _handlersRegistered = false;
            _packRegistered = false;
            _missingManifestLogged = false;
            _nextRegistrationAttemptAt = 0f;
            _localThrowActive = false;
            ServerTickets.Clear();
            RemotePresentations.Clear();
            HandGrenadeProjectile.DestroyAllActive();
        }

        [HarmonyPatch(typeof(PlayerControllerB), "Update")]
        [HarmonyPostfix]
        private static void PlayerUpdate_Postfix(PlayerControllerB __instance)
        {
            if (__instance == null ||
                !__instance.IsOwner ||
                !__instance.isPlayerControlled ||
                __instance != GameNetworkManager.Instance?.localPlayerController)
            {
                return;
            }

            Keyboard keyboard = Keyboard.current;
            if (keyboard == null)
                return;

            // Plugin.GetGrenadeKey() until 2026-08-22 (#283): the "Keybinds / Grenade Key" bind was
            // removed with the ability, so there is no configured key to read while this postfix is
            // unapplied. Restoring the bind restores this call.
            Key? configured = null;
            bool keyDown = configured.HasValue
                ? keyboard[configured.Value].isPressed
                : keyboard.bKey.isPressed;
            bool rising = keyDown && !_keyWasDown;
            _keyWasDown = keyDown;
            if (!rising || _localThrowActive)
                return;

            TryBeginLocalThrow(__instance);
        }

        private static void TryBeginLocalThrow(PlayerControllerB player)
        {
            if (player == null ||
                player.isPlayerDead ||
                player.isTypingChat ||
                player.inTerminalMenu ||
                player.inSpecialInteractAnimation ||
                player.isGrabbingObjectAnimation ||
                player.activatingItem ||
                player.throwingObject ||
                player.isClimbingLadder ||
                (player.quickMenuManager != null && player.quickMenuManager.isMenuOpen) ||
                StartOfRound.Instance == null ||
                StartOfRound.Instance.inShipPhase)
            {
                return;
            }

            if (!AmmoReserve.TryConsume(WeaponAmmoType.Grenades, 1))
            {
                HUDManager.Instance?.DisplayTip(
                    "GRENADE INVENTORY",
                    "No grenades available.",
                    isWarning: true);
                return;
            }

            // Registered before the routine starts: StartCoroutine runs the body up to the first
            // yield synchronously, and the janitor must already own the state by then.
            var state = new LocalThrow
            {
                Player = player,
                ThrowId = NextThrowId(),
                DeadlineAt = Time.time +
                    StowSeconds +
                    ReleaseAfterAnimationStart +
                    RestoreAfterRelease +
                    ThrowDeadlineMargin,
            };
            _activeThrow = state;
            _localThrowActive = true;

            Plugin.Log?.LogInfo(
                $"[Grenade] throw {state.ThrowId} begin for {DescribePlayer(player)}; " +
                $"held item '{DescribeHeldItem(player)}'.");

            state.Routine = Y4NGZPersistentRunner.Run(LocalThrowRoutine(state));
            if (state.Routine == null && !state.Cleaned)
            {
                // No persistent host means no janitor coverage either, so nothing may stay open.
                Cleanup(state, "runner-unavailable", janitorForced: true);
            }
        }

        private static IEnumerator LocalThrowRoutine(LocalThrow state)
        {
            PlayerControllerB player = state.Player;

            // The stow owns the item-input suppression. Empty hands decline a stow, so the
            // local fallback still covers scroll-to-equip during the throw.
            state.Stow = HeldItemStowService.Begin(
                player,
                StowReason,
                StowTimeoutSeconds,
                disableItemActions: true,
                force: true);
            bool stowed = state.Stow.IsActive;
            state.DisabledActions = stowed ? null : DisableItemActions();
            Plugin.Log?.LogInfo(
                $"[Grenade] throw {state.ThrowId} input suppression: " +
                (stowed
                    ? "held-item stow."
                    : $"local action disable ({state.DisabledActions.Count} actions)."));

            // The finally is the fast path only. Every restoration it performs is idempotent and
            // is also performed by the janitor, because an abandoned iterator never reaches here
            // (#211).
            try
            {
                SendStartRequest(player.NetworkObjectId, state.ThrowId);

                yield return new WaitForSeconds(StowSeconds);
                if (!TryContinueThrow(state, "pre-animation"))
                    yield break;

                if (TryPlayRetargetedThrow(player, out InteractionAnimationHandle handle))
                {
                    state.InteractionHandle = handle;
                    Plugin.Log?.LogInfo(
                        $"[Grenade] throw {state.ThrowId} animation path: retargeted.");
                }
                else
                {
                    PlayVanillaThrow(player);
                    Plugin.Log?.LogInfo(
                        $"[Grenade] throw {state.ThrowId} animation path: vanilla PullGrenadePin.");
                }
                PlayGrenadeSound(player, GrenadeContentAssets.LoadPinSound());

                yield return new WaitForSeconds(ReleaseAfterAnimationStart);
                if (!TryContinueThrow(state, "pre-release"))
                    yield break;

                ResolveReleasePose(player, out Vector3 position, out Vector3 direction);
                ReleaseLocalGrenade(player.NetworkObjectId, state.ThrowId, position, direction);
                state.Released = true;
                Plugin.Log?.LogInfo(
                    $"[Grenade] throw {state.ThrowId} released at {position.ToString("F2")}.");

                yield return new WaitForSeconds(RestoreAfterRelease);
            }
            finally
            {
                Cleanup(state, state.Released ? "completed" : "aborted", janitorForced: false);
            }
        }

        /// <summary>
        /// Per-frame backstop driven by <see cref="Y4NGZPersistentRunner"/>. Forces cleanup for a
        /// throw whose routine can no longer be trusted to reach its own finally — the routine may
        /// still be alive (deadline, ship phase) or already gone (abandoned iterator).
        /// </summary>
        internal static void TickLocalThrowJanitor()
        {
            LocalThrow state = _activeThrow;
            if (state == null)
                return;

            if (state.Cleaned)
            {
                if (_activeThrow == state)
                    _activeThrow = null;
                return;
            }

            string reason = null;
            PlayerControllerB player = state.Player;
            if (player == null || player.isPlayerDead || !player.isPlayerControlled)
                reason = "player dead or gone";
            else if (player != GameNetworkManager.Instance?.localPlayerController)
                reason = "local player replaced";
            else if (StartOfRound.Instance == null || StartOfRound.Instance.inShipPhase)
                reason = "ship phase";
            else if (Time.time >= state.DeadlineAt)
                reason = "deadline expired";

            if (reason != null)
                Cleanup(state, reason, janitorForced: true);
        }

        private static void ForceCleanup(string reason, bool janitorForced)
        {
            LocalThrow state = _activeThrow;
            if (state != null && !state.Cleaned)
                Cleanup(state, reason, janitorForced);
            _activeThrow = null;
        }

        /// <summary>
        /// Exactly-once restoration for one throw. Safe to call from the routine's finally, from
        /// the janitor, and from the round/disconnect hooks in any order.
        /// </summary>
        private static void Cleanup(LocalThrow state, string reason, bool janitorForced)
        {
            if (state == null || state.Cleaned)
                return;
            state.Cleaned = true;

            if (state.InteractionHandle.IsValid)
            {
                LCInteractionAnimationAPI.TryStopInteraction(
                    state.InteractionHandle,
                    state.Released
                        ? InteractionAnimationStopReason.NaturalEnd
                        : InteractionAnimationStopReason.Interrupted);
                state.InteractionHandle = InteractionAnimationHandle.Empty;
            }

            if (!state.Released)
                AmmoReserve.TryAdd(WeaponAmmoType.Grenades, 1, out _);

            state.Stow.Dispose();
            EnableActions(state.DisabledActions);
            state.DisabledActions = null;

            if (janitorForced)
            {
                // The recorded list only covers what this throw disabled itself, and a leaked stow
                // token can hold the stow's own list open. A forced reap must leave the shared
                // asset usable no matter which of the two owned the suppression.
                ForceEnableSuppressedActions();
            }

            _localThrowActive = false;
            if (_activeThrow == state)
                _activeThrow = null;

            if (janitorForced)
            {
                Y4NGZPersistentRunner.Stop(state.Routine);
                Plugin.Log?.LogWarning(
                    $"[Grenade] throw {state.ThrowId} force-cleaned by janitor ({reason}); " +
                    "item input re-enabled.");
            }
            else
            {
                Plugin.Log?.LogInfo($"[Grenade] throw {state.ThrowId} cleanup ({reason}).");
            }

            state.Routine = null;
        }

        /// <summary>
        /// Post-yield gate. Returns false — and logs the abort — once the throw may no longer
        /// touch the world; the routine's finally still runs the restoration.
        /// </summary>
        private static bool TryContinueThrow(LocalThrow state, string stage)
        {
            if (state.Cleaned)
                return false;

            PlayerControllerB player = state.Player;
            string reason = null;
            if (player == null || player.isPlayerDead || !player.isPlayerControlled)
                reason = "player dead or gone";
            else if (StartOfRound.Instance == null || StartOfRound.Instance.inShipPhase)
                reason = "ship phase";

            if (reason == null)
                return true;

            Plugin.Log?.LogInfo(
                $"[Grenade] throw {state.ThrowId} aborted at {stage}: {reason}.");
            return false;
        }

        private static List<InputAction> DisableItemActions()
        {
            var disabled = new List<InputAction>(SuppressedActionNames.Length);
            InputActionAsset actions = IngamePlayerSettings.Instance?.playerInput?.actions;
            if (actions == null)
                return disabled;

            for (int i = 0; i < SuppressedActionNames.Length; i++)
            {
                InputAction action = actions.FindAction(SuppressedActionNames[i], false);
                if (action == null || !action.enabled)
                    continue;
                action.Disable();
                disabled.Add(action);
            }
            return disabled;
        }

        // InputAction.Enable is a level set, not a refcount, so re-enabling an action another
        // system also toggled cannot leave this side of the pair unbalanced.
        private static void EnableActions(List<InputAction> actions)
        {
            if (actions == null)
                return;
            for (int i = 0; i < actions.Count; i++)
                actions[i]?.Enable();
        }

        private static void ForceEnableSuppressedActions()
        {
            InputActionAsset actions = IngamePlayerSettings.Instance?.playerInput?.actions;
            if (actions == null)
                return;

            for (int i = 0; i < SuppressedActionNames.Length; i++)
                actions.FindAction(SuppressedActionNames[i], false)?.Enable();
        }

        private static string DescribePlayer(PlayerControllerB player)
        {
            if (player == null)
                return "<null>";
            string name = string.IsNullOrWhiteSpace(player.playerUsername)
                ? "player"
                : player.playerUsername;
            return $"{name}#{player.NetworkObjectId}";
        }

        private static string DescribeHeldItem(PlayerControllerB player)
        {
            GrabbableObject item = player?.currentlyHeldObjectServer;
            if (item == null)
                return "none";
            return item.itemProperties != null && !string.IsNullOrWhiteSpace(item.itemProperties.itemName)
                ? item.itemProperties.itemName
                : item.name;
        }

        private static void ResolveReleasePose(
            PlayerControllerB player,
            out Vector3 position,
            out Vector3 direction)
        {
            Transform camera = player?.gameplayCamera?.transform;
            direction = camera != null ? camera.forward : player.transform.forward;
            Transform hand = FindChildRecursive(player?.playerModelArmsMetarig, "hand.R");
            position = hand != null
                ? hand.position + direction.normalized * 0.12f
                : (camera != null
                    ? camera.position + direction.normalized * 0.35f
                    : player.transform.position + Vector3.up * 1.2f + direction.normalized * 0.25f);
        }

        private static Transform FindChildRecursive(Transform root, string name)
        {
            if (root == null)
                return null;
            if (string.Equals(root.name, name, StringComparison.OrdinalIgnoreCase))
                return root;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindChildRecursive(root.GetChild(i), name);
                if (found != null)
                    return found;
            }
            return null;
        }

        private static uint NextThrowId()
        {
            uint value = _nextThrowId++;
            if (_nextThrowId == 0u)
                _nextThrowId = 1u;
            return value;
        }

        private static void RegisterNetworkHandlers()
        {
            CustomMessagingManager messages = NetworkManager.Singleton?.CustomMessagingManager;
            if (_handlersRegistered || messages == null)
                return;

            try
            {
                messages.RegisterNamedMessageHandler(StartRequestMessage, OnStartRequest);
                messages.RegisterNamedMessageHandler(StartMessage, OnStartBroadcast);
                messages.RegisterNamedMessageHandler(ReleaseRequestMessage, OnReleaseRequest);
                messages.RegisterNamedMessageHandler(ReleaseMessage, OnReleaseBroadcast);
                messages.RegisterNamedMessageHandler(DetonationMessage, OnDetonationBroadcast);
                _handlersRegistered = true;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("[Grenade] network handler registration failed: " + e.Message);
            }
        }

        private static void SendStartRequest(ulong playerNetworkObjectId, uint throwId)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening || manager.CustomMessagingManager == null)
                return;

            if (manager.IsServer)
            {
                AcceptStart(manager.LocalClientId, playerNetworkObjectId, throwId);
                return;
            }

            var writer = new FastBufferWriter(sizeof(ulong) + sizeof(uint), Allocator.Temp);
            try
            {
                writer.WriteValueSafe(playerNetworkObjectId);
                writer.WriteValueSafe(throwId);
                manager.CustomMessagingManager.SendNamedMessage(
                    StartRequestMessage,
                    NetworkManager.ServerClientId,
                    writer,
                    NetworkDelivery.ReliableSequenced);
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnStartRequest(ulong senderClientId, FastBufferReader reader)
        {
            if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer)
                return;
            try
            {
                reader.ReadValueSafe(out ulong playerNetworkObjectId);
                reader.ReadValueSafe(out uint throwId);
                AcceptStart(senderClientId, playerNetworkObjectId, throwId);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("[Grenade] malformed start request: " + e.Message);
            }
        }

        private static void AcceptStart(
            ulong senderClientId,
            ulong playerNetworkObjectId,
            uint throwId)
        {
            if (!TryResolveOwnedPlayer(playerNetworkObjectId, senderClientId, out PlayerControllerB player))
                return;

            if (ServerTickets.TryGetValue(playerNetworkObjectId, out ServerThrowTicket existing) &&
                existing.ExpiresAt > Time.time)
            {
                return;
            }

            ServerTickets[playerNetworkObjectId] =
                new ServerThrowTicket(throwId, Time.time + TicketLifetimeSeconds);

            if (player != GameNetworkManager.Instance?.localPlayerController)
                BeginRemotePresentation(playerNetworkObjectId, throwId);
            BroadcastStart(playerNetworkObjectId, throwId);
        }

        private static void BroadcastStart(ulong playerNetworkObjectId, uint throwId)
        {
            CustomMessagingManager messages = NetworkManager.Singleton?.CustomMessagingManager;
            if (messages == null)
                return;

            var writer = new FastBufferWriter(sizeof(ulong) + sizeof(uint), Allocator.Temp);
            try
            {
                writer.WriteValueSafe(playerNetworkObjectId);
                writer.WriteValueSafe(throwId);
                messages.SendNamedMessageToAll(
                    StartMessage,
                    writer,
                    NetworkDelivery.ReliableSequenced);
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnStartBroadcast(ulong senderClientId, FastBufferReader reader)
        {
            if (NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer)
                return;
            try
            {
                reader.ReadValueSafe(out ulong playerNetworkObjectId);
                reader.ReadValueSafe(out uint throwId);
                PlayerControllerB local = GameNetworkManager.Instance?.localPlayerController;
                if (local == null || local.NetworkObjectId != playerNetworkObjectId)
                    BeginRemotePresentation(playerNetworkObjectId, throwId);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("[Grenade] malformed start broadcast: " + e.Message);
            }
        }

        private static void ReleaseLocalGrenade(
            ulong playerNetworkObjectId,
            uint throwId,
            Vector3 position,
            Vector3 direction)
        {
            PlayGrenadeSound(
                GameNetworkManager.Instance?.localPlayerController,
                GrenadeContentAssets.LoadThrowSound());
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening || manager.CustomMessagingManager == null)
            {
                HandGrenadeProjectile.Spawn(
                    position,
                    direction,
                    playerNetworkObjectId,
                    throwId,
                    authoritative: true);
                return;
            }

            if (manager.IsServer)
            {
                AcceptRelease(
                    manager.LocalClientId,
                    playerNetworkObjectId,
                    throwId,
                    position,
                    direction);
                return;
            }

            HandGrenadeProjectile.Spawn(
                position,
                direction,
                playerNetworkObjectId,
                throwId,
                authoritative: false);

            var writer = new FastBufferWriter(
                sizeof(ulong) + sizeof(uint) + sizeof(float) * 6,
                Allocator.Temp);
            try
            {
                WriteRelease(writer, playerNetworkObjectId, throwId, position, direction);
                manager.CustomMessagingManager.SendNamedMessage(
                    ReleaseRequestMessage,
                    NetworkManager.ServerClientId,
                    writer,
                    NetworkDelivery.ReliableSequenced);
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnReleaseRequest(ulong senderClientId, FastBufferReader reader)
        {
            if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer)
                return;
            try
            {
                ReadRelease(
                    reader,
                    out ulong playerNetworkObjectId,
                    out uint throwId,
                    out Vector3 position,
                    out Vector3 direction);
                AcceptRelease(
                    senderClientId,
                    playerNetworkObjectId,
                    throwId,
                    position,
                    direction);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("[Grenade] malformed release request: " + e.Message);
            }
        }

        private static void AcceptRelease(
            ulong senderClientId,
            ulong playerNetworkObjectId,
            uint throwId,
            Vector3 position,
            Vector3 direction)
        {
            if (!TryResolveOwnedPlayer(playerNetworkObjectId, senderClientId, out PlayerControllerB player) ||
                !ServerTickets.TryGetValue(playerNetworkObjectId, out ServerThrowTicket ticket) ||
                ticket.ThrowId != throwId ||
                ticket.ExpiresAt < Time.time)
            {
                return;
            }

            ServerTickets.Remove(playerNetworkObjectId);
            SanitizeReleasePose(player, ref position, ref direction);
            if (player != GameNetworkManager.Instance?.localPlayerController)
                PlayGrenadeSound(player, GrenadeContentAssets.LoadThrowSound());
            HandGrenadeProjectile.Spawn(
                position,
                direction,
                playerNetworkObjectId,
                throwId,
                authoritative: true);
            BroadcastRelease(playerNetworkObjectId, throwId, position, direction);
        }

        private static void BroadcastRelease(
            ulong playerNetworkObjectId,
            uint throwId,
            Vector3 position,
            Vector3 direction)
        {
            CustomMessagingManager messages = NetworkManager.Singleton?.CustomMessagingManager;
            if (messages == null)
                return;

            var writer = new FastBufferWriter(
                sizeof(ulong) + sizeof(uint) + sizeof(float) * 6,
                Allocator.Temp);
            try
            {
                WriteRelease(writer, playerNetworkObjectId, throwId, position, direction);
                messages.SendNamedMessageToAll(
                    ReleaseMessage,
                    writer,
                    NetworkDelivery.ReliableSequenced);
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnReleaseBroadcast(ulong senderClientId, FastBufferReader reader)
        {
            if (NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer)
                return;
            try
            {
                ReadRelease(
                    reader,
                    out ulong playerNetworkObjectId,
                    out uint throwId,
                    out Vector3 position,
                    out Vector3 direction);
                PlayerControllerB local = GameNetworkManager.Instance?.localPlayerController;
                if (local != null && local.NetworkObjectId == playerNetworkObjectId)
                    return;

                PlayGrenadeSound(
                    FindPlayer(playerNetworkObjectId),
                    GrenadeContentAssets.LoadThrowSound());
                HandGrenadeProjectile.Spawn(
                    position,
                    direction,
                    playerNetworkObjectId,
                    throwId,
                    authoritative: false);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("[Grenade] malformed release broadcast: " + e.Message);
            }
        }

        internal static void PublishDetonation(
            ulong playerNetworkObjectId,
            uint throwId,
            Vector3 position)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager != null && !manager.IsServer)
                return;

            HandGrenadeProjectile.DetonateSynced(playerNetworkObjectId, throwId, position);
            CustomMessagingManager messages = manager?.CustomMessagingManager;
            if (messages == null)
                return;

            var writer = new FastBufferWriter(
                sizeof(ulong) + sizeof(uint) + sizeof(float) * 3,
                Allocator.Temp);
            try
            {
                writer.WriteValueSafe(playerNetworkObjectId);
                writer.WriteValueSafe(throwId);
                writer.WriteValueSafe(position.x);
                writer.WriteValueSafe(position.y);
                writer.WriteValueSafe(position.z);
                messages.SendNamedMessageToAll(
                    DetonationMessage,
                    writer,
                    NetworkDelivery.ReliableSequenced);
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnDetonationBroadcast(ulong senderClientId, FastBufferReader reader)
        {
            if (NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer)
                return;
            try
            {
                reader.ReadValueSafe(out ulong playerNetworkObjectId);
                reader.ReadValueSafe(out uint throwId);
                reader.ReadValueSafe(out float x);
                reader.ReadValueSafe(out float y);
                reader.ReadValueSafe(out float z);
                HandGrenadeProjectile.DetonateSynced(
                    playerNetworkObjectId,
                    throwId,
                    new Vector3(x, y, z));
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("[Grenade] malformed detonation broadcast: " + e.Message);
            }
        }

        private static void WriteRelease(
            FastBufferWriter writer,
            ulong playerNetworkObjectId,
            uint throwId,
            Vector3 position,
            Vector3 direction)
        {
            writer.WriteValueSafe(playerNetworkObjectId);
            writer.WriteValueSafe(throwId);
            writer.WriteValueSafe(position.x);
            writer.WriteValueSafe(position.y);
            writer.WriteValueSafe(position.z);
            writer.WriteValueSafe(direction.x);
            writer.WriteValueSafe(direction.y);
            writer.WriteValueSafe(direction.z);
        }

        private static void ReadRelease(
            FastBufferReader reader,
            out ulong playerNetworkObjectId,
            out uint throwId,
            out Vector3 position,
            out Vector3 direction)
        {
            reader.ReadValueSafe(out playerNetworkObjectId);
            reader.ReadValueSafe(out throwId);
            reader.ReadValueSafe(out float px);
            reader.ReadValueSafe(out float py);
            reader.ReadValueSafe(out float pz);
            reader.ReadValueSafe(out float dx);
            reader.ReadValueSafe(out float dy);
            reader.ReadValueSafe(out float dz);
            position = new Vector3(px, py, pz);
            direction = new Vector3(dx, dy, dz);
        }

        private static bool TryResolveOwnedPlayer(
            ulong playerNetworkObjectId,
            ulong senderClientId,
            out PlayerControllerB player)
        {
            player = FindPlayer(playerNetworkObjectId);
            return player != null && player.OwnerClientId == senderClientId;
        }

        private static PlayerControllerB FindPlayer(ulong playerNetworkObjectId)
        {
            PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
            if (players == null)
                return null;
            for (int i = 0; i < players.Length; i++)
                if (players[i] != null && players[i].NetworkObjectId == playerNetworkObjectId)
                    return players[i];
            return null;
        }

        private static void SanitizeReleasePose(
            PlayerControllerB player,
            ref Vector3 position,
            ref Vector3 direction)
        {
            Vector3 fallbackDirection = player != null ? player.transform.forward : Vector3.forward;
            if (direction.sqrMagnitude < 0.25f ||
                float.IsNaN(direction.x) ||
                float.IsNaN(direction.y) ||
                float.IsNaN(direction.z))
            {
                direction = fallbackDirection;
            }
            direction.Normalize();

            Vector3 expected = player != null
                ? player.transform.position + Vector3.up * 1.2f + direction * 0.35f
                : position;
            if ((position - expected).sqrMagnitude >
                MaxReleasePositionError * MaxReleasePositionError)
            {
                position = expected;
            }
        }

        private static void BeginRemotePresentation(
            ulong playerNetworkObjectId,
            uint throwId)
        {
            if (RemotePresentations.ContainsKey(playerNetworkObjectId))
                return;

            PlayerControllerB player = FindPlayer(playerNetworkObjectId);
            if (player == null)
                return;

            RemotePresentations[playerNetworkObjectId] = throwId;
            // Hosted on the persistent runner for the same reason as the local throw (#211): a
            // scene load or a HUD teardown must not strand a remote player's stow. The stow's own
            // expiry janitor is the second layer.
            if (Y4NGZPersistentRunner.Run(RemotePresentationRoutine(player, throwId)) == null)
                RemotePresentations.Remove(playerNetworkObjectId);
        }

        private static IEnumerator RemotePresentationRoutine(
            PlayerControllerB player,
            uint throwId)
        {
            ulong playerNetworkObjectId = player.NetworkObjectId;
            HeldItemStowHandle stow = HeldItemStowService.Begin(
                player,
                StowReason,
                StowTimeoutSeconds,
                force: true);
            try
            {
                yield return new WaitForSeconds(StowSeconds);
                if (player != null && !player.isPlayerDead)
                {
                    PlayVanillaThrow(player);
                    PlayGrenadeSound(player, GrenadeContentAssets.LoadPinSound());
                }
                yield return new WaitForSeconds(
                    ReleaseAfterAnimationStart + RestoreAfterRelease);
            }
            finally
            {
                stow.Dispose();
                if (RemotePresentations.TryGetValue(playerNetworkObjectId, out uint active) &&
                    active == throwId)
                {
                    RemotePresentations.Remove(playerNetworkObjectId);
                }
            }
        }

        private static bool TryPlayRetargetedThrow(
            PlayerControllerB player,
            out InteractionAnimationHandle handle)
        {
            handle = InteractionAnimationHandle.Empty;
            if (!EnsurePackRegistered())
                return false;

            var request = new InteractionAnimationRequest
            {
                Player = player,
                PackId = PackId,
                InteractionId = InteractionId,
            };
            if (LCInteractionAnimationAPI.TryStartInteraction(request, out handle, out string reason))
                return true;

            Plugin.Log?.LogWarning("[Grenade] retargeted throw could not start: " + reason);
            return false;
        }

        private static bool EnsurePackRegistered()
        {
            if (_packRegistered)
                return true;
            if (Time.realtimeSinceStartup < _nextRegistrationAttemptAt)
                return false;

            _nextRegistrationAttemptAt = Time.realtimeSinceStartup + 2f;
            string pluginDirectory = Path.GetDirectoryName(typeof(Plugin).Assembly.Location);
            string manifestPath = Path.Combine(
                pluginDirectory ?? string.Empty,
                ManifestFileName);
            if (!File.Exists(manifestPath))
            {
                if (!_missingManifestLogged)
                {
                    _missingManifestLogged = true;
                    Plugin.Log?.LogWarning(
                        "[Grenade] retargeted throw manifest not found: " + manifestPath);
                }
                return false;
            }

            string manifestJson;
            try
            {
                manifestJson = File.ReadAllText(manifestPath);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning(
                    "[Grenade] retargeted throw manifest read failed: " + e.Message);
                return false;
            }

            var pack = new InteractionAnimationPackDefinition
            {
                PackId = PackId,
                Version = Plugin.Version,
                AssetRootPath = pluginDirectory ?? string.Empty,
                Interactions = new[]
                {
                    new InteractionAnimationDefinition
                    {
                        InteractionId = InteractionId,
                        PresentationKind = InteractionAnimationPresentationKind.BodyWorld,
                        ManifestJson = manifestJson,
                    },
                },
            };

            if (!LCInteractionAnimationAPI.TryRegisterInteractionPack(pack, out string reason))
            {
                if (string.Equals(
                    reason,
                    "pack_already_registered",
                    StringComparison.OrdinalIgnoreCase))
                {
                    _packRegistered = true;
                    return true;
                }

                Plugin.Log?.LogWarning(
                    "[Grenade] retargeted throw pack registration failed: " + reason);
                return false;
            }

            _packRegistered = true;
            _missingManifestLogged = false;
            Plugin.Log?.LogInfo("[Grenade] registered retargeted grenade throw pack.");
            return true;
        }

        private static void PlayVanillaThrow(PlayerControllerB player)
        {
            Animator animator = player?.playerBodyAnimator;
            if (animator == null)
                return;

            try
            {
                player.doingUpperBodyEmote =
                    Mathf.Max(player.doingUpperBodyEmote, VanillaThrowSeconds);
                animator.SetTrigger(VanillaThrowState);
                if (animator.layerCount <= UpperBodyEmotesLayer)
                    return;
                if (animator.HasState(UpperBodyEmotesLayer, VanillaThrowFullPathHash))
                    animator.Play(VanillaThrowFullPathHash, UpperBodyEmotesLayer, 0f);
                else if (animator.HasState(UpperBodyEmotesLayer, VanillaThrowHash))
                    animator.Play(VanillaThrowHash, UpperBodyEmotesLayer, 0f);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("[Grenade] vanilla throw fallback failed: " + e.Message);
            }
        }

        private static void PlayGrenadeSound(PlayerControllerB player, AudioClip clip)
        {
            if (player == null || clip == null)
                return;
            AudioSource source = player.itemAudio;
            if (source != null)
                source.PlayOneShot(clip, 0.85f);
        }

        /// <summary>
        /// Everything one local throw must give back, held outside the iterator so the janitor can
        /// give it back on the iterator's behalf. Class, not struct: the janitor and the routine
        /// must observe the same <see cref="Cleaned"/> flag.
        /// </summary>
        private sealed class LocalThrow
        {
            internal PlayerControllerB Player;
            internal uint ThrowId;
            internal float DeadlineAt;
            internal Coroutine Routine;
            internal HeldItemStowHandle Stow;
            internal List<InputAction> DisabledActions;
            internal InteractionAnimationHandle InteractionHandle;
            internal bool Released;
            internal bool Cleaned;
        }

        private readonly struct ServerThrowTicket
        {
            internal readonly uint ThrowId;
            internal readonly float ExpiresAt;

            internal ServerThrowTicket(uint throwId, float expiresAt)
            {
                ThrowId = throwId;
                ExpiresAt = expiresAt;
            }
        }
    }
}

#pragma warning restore Harmony003
