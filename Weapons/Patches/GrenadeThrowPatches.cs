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
    /// Throwable input from the persistent reserve or from a held throwable item, temporary
    /// held-item stow/restore, retargeted throw presentation, and server-authoritative projectile
    /// synchronization for every throwable.
    ///
    /// The throw control ("[Y4NGZ] Throw Throwable" in Change Keybinds, default F) throws one of the ACTIVE throwable while
    /// holding anything; <see cref="ThrowableSelector"/> picks that kind and the Switch Throwable
    /// control cycles it (#543). While '[Storage] Mode' keeps throwables as inventory items
    /// (<see cref="AmmoStorage.ThrowablesInInventory"/>) both controls rest, and the item use (left
    /// click) throws the held throwable item itself (<see cref="TryBeginItemThrow"/>). Every throw
    /// message carries the kind. The host's ticket keeps the
    /// kind of the start request and accepts only a matching release for a
    /// <see cref="HandGrenadeProjectile"/> (fuse, then the grenade-only detonation broadcast) or a
    /// <see cref="MolotovProjectile"/> (bursts on contact into a host-owned
    /// <see cref="MolotovFirePools"/> pool). Each kind has its own retargeted throw pack, arm sound
    /// (pin or ignite), throw sound and clip timing, resolved by <see cref="ThrowHoldRules"/>: the
    /// grenade's from its manifest, the molotov's from its Draw, Hold and Throw clips. Holding the
    /// key keeps the throw at its ready pose until the key is let go: the grenade pins its arms
    /// there, the molotov's controller loops its Hold clip and plays its Throw on
    /// <see cref="MolotovRules.ThrowTrigger"/>. Both fall back to vanilla PullGrenadePin. A throw
    /// cancelled before its release tells the host, which ends every peer's presentation of it.
    /// </summary>
    [HarmonyPatch]
    internal static class GrenadeThrowPatches
    {
        // The throw messages carry the throwable kind right after the throw id (#543); _v2 keeps a
        // peer without the kind from parsing them. Detonation is grenade-only and stays v1.
        private const string StartRequestMessage = "Y4NGZ_HandGrenade_StartRequest_v2";
        private const string StartMessage = "Y4NGZ_HandGrenade_Start_v2";
        private const string ReleaseRequestMessage = "Y4NGZ_HandGrenade_ReleaseRequest_v2";
        private const string ReleaseMessage = "Y4NGZ_HandGrenade_Release_v2";
        private const string CancelRequestMessage = "Y4NGZ_HandGrenade_CancelRequest_v2";
        private const string CancelMessage = "Y4NGZ_HandGrenade_Cancel_v2";
        private const string DetonationMessage = "Y4NGZ_HandGrenade_Detonate_v1";

        // Exact payload sizes. Start and cancel: ulong player, uint throwId, byte kind (13 bytes).
        // Release: the same, then float position x/y/z and float direction x/y/z (37 bytes).
        private const int StartPayloadSize = sizeof(ulong) + sizeof(uint) + sizeof(byte);
        private const int ReleasePayloadSize = StartPayloadSize + sizeof(float) * 6;

        private const string StowReason = "grenade-throw";
        // Vanilla's item use (left click): an item throw's hold reads its bound controls.
        private const string ItemUseActionName = "ActivateItem";
        private const float MaxReleasePositionError = 3f;

        private const string VanillaThrowState = "PullGrenadePin";
        private const string VanillaThrowFullPath = "UpperBodyEmotes.PullGrenadePin";
        private const int UpperBodyEmotesLayer = 3;

        private static readonly int VanillaThrowHash = Animator.StringToHash(VanillaThrowState);
        private static readonly int VanillaThrowFullPathHash = Animator.StringToHash(VanillaThrowFullPath);
        private static readonly Dictionary<ulong, ServerThrowTicket> ServerTickets =
            new Dictionary<ulong, ServerThrowTicket>();
        private static readonly Dictionary<ulong, RemotePresentation> RemotePresentations =
            new Dictionary<ulong, RemotePresentation>();

        private static readonly string[] SuppressedActionNames =
        {
            "ActivateItem",
            "ItemSecondaryUse",
            "ItemTertiaryUse",
            "SwitchItem",
            "UseUtilitySlot",
            "DiscardHeldObject",
        };

        private static readonly ThrowReleaseReceipts OwnerReceipts = new ThrowReleaseReceipts();
        private static LocalThrow _activeThrow;

        private static bool _keyWasDown;
        private static bool _localThrowActive;
        // One Warning per lighter miss kind for the session (MountLighter).
        private static bool _lighterSpecWarned;
        private static bool _lighterPrefabWarned;
        private static bool _lighterBoneWarned;
        private static bool _lighterMountWarned;
        private static readonly NamedMessageLatch Latch = new NamedMessageLatch();
        private static readonly ThrowPack GrenadePack = new ThrowPack(
            ThrowableKind.Grenade,
            "y4ngz.upgrades.grenade.fp",
            "y4ngz.grenade.throw",
            "y4ngz-upgrades-grenade-livebody.manifest.json",
            "[Grenade]",
            "grenade");
        private static readonly ThrowPack MolotovPack = new ThrowPack(
            ThrowableKind.Molotov,
            "y4ngz.armory.molotov.fp",
            MolotovContentAssets.InteractionId,
            MolotovContentAssets.ManifestFileName,
            "[Molotov]",
            "molotov");
        private static uint _nextThrowId = 1u;

        [HarmonyPatch(typeof(PlayerControllerB), "ConnectClientToPlayerObject")]
        [HarmonyPostfix]
        private static void ConnectClientToPlayerObject_Postfix()
        {
            Y4NGZPersistentRunner.Ensure();
            RegisterNetworkHandlers();
            EnsurePacksRegistered();
            // Late join (#543): the throwable handlers registered just above, so the host's answer
            // always lands. A no-op on the host.
            MolotovNet.RequestSnapshotFromHost();
            FlareNet.RequestSnapshotFromHost();
            CryoNet.RequestSnapshotFromHost();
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
            OwnerReceipts.Clear();
            ClearRemotePresentations();
            HandGrenadeProjectile.DestroyAllActive();
            MolotovFirePools.ClearAll("round-start");
            FlareWorldManager.ClearAll("round-start");
            CryoIcePools.ClearAll("round-start");
            RegisterNetworkHandlers();
            EnsurePacksRegistered();
        }

        internal static void OnEndOfGame()
        {
            ForceCleanup("round-end", janitorForced: true);
            ServerTickets.Clear();
            OwnerReceipts.Clear();
            ClearRemotePresentations();
            HandGrenadeProjectile.DestroyAllActive();
            MolotovFirePools.ClearAll("round-end");
            FlareWorldManager.ClearAll("round-end");
            CryoIcePools.ClearAll("round-end");
        }

        internal static void OnShipLeft()
        {
            ForceCleanup("ship-left", janitorForced: true);
            ServerTickets.Clear();
            OwnerReceipts.Clear();
            ClearRemotePresentations();
            HandGrenadeProjectile.DestroyAllActive();
            MolotovFirePools.ClearAll("ship-left");
            FlareWorldManager.ClearAll("ship-left");
            CryoIcePools.ClearAll("ship-left");
        }

        internal static void OnDisconnected()
        {
            ForceCleanup("disconnect", janitorForced: true);
            Latch.Disarm();
            MolotovNet.Reset();
            FlareNet.Reset();
            CryoNet.Reset();
            GrenadePack.Reset();
            MolotovPack.Reset();
            _localThrowActive = false;
            ServerTickets.Clear();
            OwnerReceipts.Clear();
            ClearRemotePresentations();
            HandGrenadeProjectile.DestroyAllActive();
            MolotovFirePools.ClearAll("disconnect");
            FlareWorldManager.ClearAll("disconnect");
            CryoIcePools.ClearAll("disconnect");
            ThrowableSelector.ForgetLastPass();
        }

        internal static void TickLocalPlayer(PlayerControllerB player)
        {
            if (player == null ||
                !player.IsOwner ||
                !player.isPlayerControlled ||
                player != GameNetworkManager.Instance?.localPlayerController)
            {
                return;
            }

            // Throwables kept as inventory items are thrown from the hand with the item use
            // (TryBeginItemThrow): the selector, the switch key and the throw key rest, and the
            // persisted kind, which is the reserve's, is never read.
            if (AmmoStorage.ThrowablesInInventory)
                return;

            // Before the throw edge: a kind emptied by the last throw has already advanced, and a
            // switch pressed in the same frame as the throw key throws the newly chosen kind.
            ThrowableSelector.TickLocal(player);

            bool keyDown = ReadThrowKeyDown();
            bool rising = keyDown && !_keyWasDown;
            _keyWasDown = keyDown;
            if (!rising || _localThrowActive)
                return;

            TryBeginLocalThrow(player);
        }

        /// <summary>
        /// The reserve throw's start edge. The running throw tracks the initiating control.
        /// </summary>
        private static bool ReadThrowKeyDown()
        {
            try
            {
                InputAction action = Plugin.Keybinds?.Throw;
                return action != null && action.IsPressed();
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// An item throw's hold: whether a control bound to vanilla's item use is down, rebinds
        /// included. The throw disables that action from its start to its end, and a disabled action
        /// never reads as pressed, so the bound controls are read straight off their devices. Nothing
        /// is enabled for the read, so no end path (cleanup, janitor, round or disconnect reset) has
        /// anything to give back. False while the action is missing or cannot be read.
        /// </summary>
        private static bool ReadItemUseDown(InputAction action)
        {
            if (action == null)
                return false;
            try
            {
                var controls = action.controls;
                for (int i = 0; i < controls.Count; i++)
                {
                    if (controls[i].IsPressed())
                        return true;
                }
                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>Vanilla's item use on the asset its input runs on (PlayerControllerB.OnEnable
        /// subscribes ActivateItem there), resolved once per item throw; null while it is missing.</summary>
        private static InputAction FindItemUseAction()
        {
            InputActionAsset actions = InputSystem.actions;
            return actions != null ? actions.FindAction(ItemUseActionName, false) : null;
        }

        /// <summary>
        /// True from the local throw's start until its release. The throw stows the held item, so
        /// both reticle paths read this instead of classifying an empty hand.
        /// </summary>
        internal static bool LocalThrowReticleActive
        {
            get
            {
                LocalThrow state = _activeThrow;
                return state != null && !state.Cleaned && ThrowHoldRules.ShowsReticle(state.Machine.Phase);
            }
        }

        /// <summary>The actual in-hand kind, including the last reserved throwable until release.
        /// Read-only HUD seam: selection may already have advanced after wind-up consumed it.</summary>
        internal static bool TryGetLocalHeldThrowable(out ThrowableKind kind)
        {
            LocalThrow state = _activeThrow;
            kind = state != null ? state.Kind : default;
            return state != null && !state.Cleaned && ThrowHoldRules.ShowsReticle(state.Machine.Phase);
        }

        private static void TryBeginLocalThrow(PlayerControllerB player)
        {
            if (!ThrowableSelector.CanUseThrowableInput(player))
                return;

            // Active is normalised, so its reserve is empty only when every throwable's is.
            ThrowableKind kind = ThrowableSelector.Active;
            if (!ThrowableSelector.TryGetAmmoType(kind, out WeaponAmmoType ammo) ||
                !AmmoStorage.TryConsume(ammo, 1))
                return;

            AmmoReserveData source = AmmoReserve.Resolved;
            BeginLocalThrow(player, kind, WeaponHolderReconciliation.SelectedItem(player), sourceBox: null,
                refund: () => AmmoReserve.ReturnUnspentTo(source, ammo, 1));
        }

        /// <summary>
        /// The item use on a held throwable item while throwables are inventory items
        /// (<see cref="AmmoStorage.ThrowablesInInventory"/>): throws that item. Nothing is taken at the
        /// start. Only the host takes the charge as it accepts the
        /// release (<see cref="AcceptRelease"/>), removing the item with its last one; a throw
        /// cancelled before its release leaves the item whole. The hold follows the item use
        /// (<see cref="ReadItemUseDown"/>), and the item leaving the selected slot before the release
        /// cancels the throw (<see cref="ReasonToCancelBeforeRelease"/>), so a throw never leaves from
        /// an item the player no longer has.
        /// </summary>
        internal static void TryBeginItemThrow(PlayerControllerB player, GrabbableObject item, AmmoPickupItem box)
        {
            // One local throw at a time. Every throw turns the item use off, but finishing a key
            // rebind in the game's settings turns every action back on, and without the stow the
            // item stays in hand.
            if (_localThrowActive ||
                box.RoundsLeft <= 0 ||
                !ThrowableSelector.TryGetKind(box.Config.AmmoType, out ThrowableKind kind) ||
                !ThrowableSelector.CanUseThrowableInput(player))
            {
                return;
            }

            BeginLocalThrow(player, kind, item, box);
        }

        /// <param name="sourceBox">The throwable item's box for an item throw; null for a reserve throw.</param>
        private static void BeginLocalThrow(
            PlayerControllerB player,
            ThrowableKind kind,
            GrabbableObject slotItem,
            AmmoPickupItem sourceBox,
            Action refund = null)
        {
            bool fromItem = sourceBox != null;
            // Capture the initiating control before stow disables the action. Disabled actions
            // can lose their activeControl, and another binding must not prolong this hold.
            InputAction useAction = fromItem ? FindItemUseAction() : Plugin.Keybinds?.Throw;
            // Registered before the routine starts: StartCoroutine runs the body up to the first
            // yield synchronously, and the janitor must already own the state by then. The timing is
            // resolved once here, so the routine and the deadline agree on it.
            ThrowTiming timing = TimingFor(kind);
            var state = new LocalThrow
            {
                Player = player,
                PlayerNetworkObjectId = player.NetworkObjectId,
                Kind = kind,
                ThrowId = NextThrowId(),
                Timing = timing,
                Machine = ThrowHoldMachine.Start(),
                ItemSlot = player.currentItemSlot,
                SlotItem = slotItem,
                FromItem = fromItem,
                SourceBox = sourceBox,
                Refund = refund,
                UseAction = useAction,
                HeldControl = useAction?.activeControl,
                DeadlineAt = Time.time + ThrowHoldRules.LocalDeadlineSeconds(timing),
            };
            _activeThrow = state;
            _localThrowActive = true;
            // Before the routine starts: its first synchronous slice begins the held-item stow, and
            // the owner must already read Held = Throw by then.
            NotifyArmOwner(player, active: true);

            Plugin.Log?.LogInfo(
                $"[Grenade] throw {state.ThrowId} begin ({kind}{(fromItem ? ", from the held item" : string.Empty)}, " +
                $"ready {timing.Ready:F3} s, release {timing.Release:F3} s) for {DescribePlayer(player)}; " +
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

            // A hotbar throw starts in the existing grip. Pocketing the pickup here
            // would lower the glove and leave a gap before the animation acquires it.
            // Reserve throws still put away whatever unrelated item is selected.
            if (!state.FromItem)
            {
                state.Stow = HeldItemStowService.Begin(
                    player,
                    StowReason,
                    ThrowHoldRules.StowTimeoutSeconds,
                    disableItemActions: true,
                    force: true,
                    silent: true);
            }
            bool stowed = state.Stow.IsActive;
            state.DisabledActions = stowed ? null : DisableItemActions();
            Plugin.Log?.LogInfo(
                $"[Grenade] throw {state.ThrowId} input suppression: " +
                (state.DisabledActions == null
                    ? (HeldItemStowService.SilentStowSupported
                        ? "silent held-item stow."
                        : "held-item stow (pocket sound: Y4NGZUpgrades predates #608).")
                    : $"local action disable ({state.DisabledActions.Count} actions)" +
                      (stowed ? " under the held-item stow." : ".")));

            // The finally is the fast path only. Every restoration it performs is idempotent and
            // is also performed by the janitor, because an abandoned iterator never reaches here
            // (#211).
            try
            {
                SendStartRequest(state.PlayerNetworkObjectId, state.ThrowId, state.Kind);
                state.StartSent = true;

                // One hold-machine tick per frame: the clip starts after the stow, a held key keeps
                // the ready pose until key-up. A missing device cancels instead of faking key-up.
                while (true)
                {
                    yield return null;
                    if (!TryContinueThrow(state))
                        yield break;

                    if (!state.Machine.KeyReleased && state.HeldControl != null && !state.HeldControl.device.added)
                    {
                        state.EndReason = "input device disconnected";
                        yield break;
                    }
                    bool down = !state.Machine.KeyReleased && (state.HeldControl != null
                        ? state.HeldControl.IsPressed()
                        : ReadItemUseDown(state.UseAction));
                    ThrowHoldEvents events = state.Machine.Tick(Time.deltaTime, down, state.Timing);
                    if (!HandleThrowEvents(state, events))
                        yield break;
                    if (!ThrowableBodyThrowRules.UsesLighter(state.Kind) && state.Machine.Phase == ThrowHoldPhase.Holding)
                        PinArms(state);
                }
            }
            finally
            {
                Cleanup(
                    state,
                    state.EndReason ?? (state.Released ? "completed" : "aborted"),
                    janitorForced: false);
            }
        }

        /// <summary>One frame's hold events, in order, with the molotov's Throw trigger as the throw
        /// leaves its hold decision. False once the throw is over.</summary>
        private static bool HandleThrowEvents(LocalThrow state, ThrowHoldEvents events)
        {
            PlayerControllerB player = state.Player;
            if (state.BodyPresentation != null && !state.BodyPresentation.Tick())
            {
                state.BodyPresentation = null;
                if (state.FromItem && !state.ReleaseRequested)
                    RestorePickup(ref state.HiddenPickup);
            }
            state.Draw?.Tick();
            if ((events & ThrowHoldEvents.ClipStart) != 0)
            {
                if (state.FromItem)
                    state.Draw = HeldThrowableDraw.Capture(state.SlotItem);
                else if (!state.Stow.IsActive)
                    state.HiddenPickup = HideSelectedPickup(player);
                StartThrowClip(state);
            }
            if ((events & ThrowHoldEvents.Lighter) != 0)
                PlayThrowableSound(player, MolotovContentAssets.LoadLighterSound());
            if ((events & ThrowHoldEvents.Ignite) != 0)
            {
                PlayArmSound(player, state.Kind);
                state.BodyPresentation?.Ignite();
                if (state.HandFlare != null)
                    FlareContentAssets.IgniteInHand(state.HandFlare);
            }
            if ((events & ThrowHoldEvents.EnterHold) != 0)
            {
                Plugin.Log?.LogInfo($"[Grenade] throw {state.ThrowId} holding at the ready pose.");
                if (!ThrowableBodyThrowRules.UsesLighter(state.Kind))
                    CaptureArmsPin(state);
            }
            if ((events & ThrowHoldEvents.Renew) != 0)
            {
                // Only a host echo extends the owner's deadline, never the send itself.
                SendStartRequest(state.PlayerNetworkObjectId, state.ThrowId, state.Kind);
            }
            if ((events & ThrowHoldEvents.ExitHold) != 0)
            {
                state.PinLayer = -1;
                Plugin.Log?.LogInfo(
                    $"[Grenade] throw {state.ThrowId} hold ended after {state.Machine.HoldElapsed:F2} s.");
            }
            if (ThrowableBodyThrowRules.UsesLighter(state.Kind) &&
                !state.ThrowTriggerSent &&
                ThrowHoldRules.LeavesHoldDecision(events, state.Machine))
            {
                SendThrowTrigger(state);
            }
            // The body throw's release frame lands on the release, so the projectile leaves from
            // where the body's hand lets go (#675 W8-T).
            if (state.BodyPresentation != null &&
                !state.BodyPresentation.Released &&
                ThrowableBodyThrowRules.FiresThrowAhead(state.Machine.Phase, state.Machine.ClipTime, state.Timing.Release))
            {
                state.BodyPresentation.Release();
            }
            if ((events & ThrowHoldEvents.Release) != 0)
            {
                if (!state.StartConfirmed)
                {
                    state.EndReason = "no host confirmation for throw start";
                    return false;
                }
                if (state.FromItem && (state.SlotItem == null || state.SourceBox == null || state.SourceBox.RoundsLeft < 1))
                {
                    state.EndReason = "the throwable item has no charge left";
                    return false;
                }
                ResolveReleasePose(player, out Vector3 position, out Vector3 direction);
                state.ReleaseRequested = true;
                OwnerReceipts.Request(state.ThrowId, state.PlayerNetworkObjectId, (byte)state.Kind, state.Refund);
                ReleaseLocalThrow(player.NetworkObjectId, state.ThrowId, state.Kind, position, direction);
                if (state.Rejected)
                    return false;
                if (state.FromItem && state.HiddenPickup == null)
                    state.HiddenPickup = HideSelectedPickup(player);
                HideHandProp(state);
                Plugin.Log?.LogInfo(
                    $"[Grenade] throw {state.ThrowId} release requested at {position.ToString("F2")}.");
                state.BodyPresentation?.LetGo(position);
                if (state.BodyGesture)
                {
                    state.BodyPresentation = PlayBodyRelease(player, state.BodyPresentation);
                    state.GestureStartedAt = Time.time;
                }
            }
            if ((events & ThrowHoldEvents.BeginExit) != 0)
                BeginClipExit(state);
            if ((events & ThrowHoldEvents.Finish) != 0)
                state.FinishPending = true;
            if (state.FinishPending)
            {
                // Keep ownership until host confirmation. The last acknowledged Start's
                // deadline still bounds a lost response even when the clip has finished.
                if (!state.Released)
                    return true;

                // A body-gesture throw keeps the stow and the throw's ownership until its body throw
                // has played out, as a remote observer's does: the third-person pack's Throw
                // (ThrowClipSeconds) or vanilla PullGrenadePin (RemoteRestoreSeconds), measured from
                // the release that started it: the FP pack's finish can land before the body throw
                // ends and would re-equip the weapon mid-throw. Cancel, death, ForceCleanup and the
                // janitor do not come through here.
                if (state.BodyGesture &&
                    Time.time - state.GestureStartedAt < BodyThrowSeconds(state.BodyPresentation))
                {
                    return true;
                }
                state.EndReason = "completed";
                return false;
            }
            return true;
        }

        private static void StartThrowClip(LocalThrow state)
        {
            PlayerControllerB player = state.Player;
            // Y4NGZDebugTools' third person puts the gameplay camera at the orbit, so Interactions'
            // camera-displacement guard would stop the retargeted first-person pack in the same
            // frame and cancel the throw (#675). The body plays what remote observers see: the
            // throwable's third-person pack (#675 W8-T), else vanilla PullGrenadePin at the release;
            // with no first-person handle the hold machine alone drives the throw: no trigger,
            // first-person lighter, arms pin or exit fade is attempted (each is handle-gated).
            bool useBody = ArmVisibilityOwner.DecideFor(player).ThrowUsesBodyGesture;
            if (!useBody && state.Draw != null)
                state.Draw.CaptureArm(FindChildRecursive(player.playerModelArmsMetarig, "hand.R",
                    StringComparison.OrdinalIgnoreCase), player.gameplayCamera?.transform);
            if (useBody)
            {
                state.BodyGesture = true;
                StartBodyPresentation(state, "DebugTools third person");
            }
            else if (TryPlayRetargetedThrow(player, state.Kind, state.FromItem, out InteractionAnimationHandle handle))
            {
                state.InteractionHandle = handle;
                Transform anchor = FindHandProp(state);
                Transform visual = anchor;
                if (ThrowableBodyThrowRules.UsesLighter(state.Kind))
                {
                    if (state.Kind == ThrowableKind.Flare)
                    {
                        visual = ThrowableThirdPersonPresentation.ReplaceBottleWithFlare(anchor);
                        state.HandFlare = visual;
                    }
                    else
                        ThrowableThirdPersonPresentation.MatchBottleSize(anchor);
                    state.LighterProp = MountLighter(player);
                }
                else if (state.Kind == ThrowableKind.CryoGrenade)
                    visual = ThrowableThirdPersonPresentation.ReplaceGrenadeWithCryo(anchor);
                if (state.FromItem && visual != null)
                {
                    state.Draw?.Begin(anchor, visual);
                    state.Draw?.BlendArm(handle);
                    state.HiddenPickup = HideSelectedPickup(player);
                }
                Plugin.Log?.LogInfo(
                    $"[Grenade] throw {state.ThrowId} animation path: retargeted.");
            }
            else
            {
                PlayVanillaThrow(player);
                Plugin.Log?.LogInfo(
                    $"[Grenade] throw {state.ThrowId} animation path: vanilla PullGrenadePin.");
            }

            // A grenade without an authored ignite beat sounds its pin as the clip starts.
            if (state.Timing.Ignite <= 0f)
                PlayArmSound(player, state.Kind);
        }

        /// <summary>
        /// The local thrower's body throw in DebugTools third person (#675 W8-T): the throwable's
        /// third-person pack in its Hold, as remote observers see it. On a failed start the release
        /// plays vanilla PullGrenadePin (<see cref="PlayBodyRelease"/>).
        /// </summary>
        private static void StartBodyPresentation(LocalThrow state, string why)
        {
            state.BodyPresentation = ThrowableThirdPersonPresentation.TryStart(state.Player, state.Kind, out string reason);
            if (state.Kind == ThrowableKind.Flare && state.Machine.IgniteFired)
                state.BodyPresentation?.Ignite();
            if (state.FromItem)
            {
                Transform prop = state.BodyPresentation?.HandProp;
                if (prop != null)
                {
                    state.Draw?.Begin(prop, prop);
                    state.HiddenPickup ??= HideSelectedPickup(state.Player);
                }
                else
                    RestorePickup(ref state.HiddenPickup);
            }
            Plugin.Log?.LogInfo(state.BodyPresentation != null
                ? $"[Grenade] throw {state.ThrowId} animation path: third-person pack ({why})."
                : $"[Grenade] throw {state.ThrowId} animation path: vanilla PullGrenadePin ({why}; third-person pack: {reason}).");
        }

        /// <summary>The body throw at the release: the pack's Throw while its session lives, else
        /// vanilla PullGrenadePin. Returns the presentation still running, null after the fallback.</summary>
        private static ThrowableThirdPersonPresentation PlayBodyRelease(
            PlayerControllerB player,
            ThrowableThirdPersonPresentation body)
        {
            if (ThrowableBodyThrowRules.ReleasePath(body != null && body.IsLive) == ThrowableBodyRelease.Pack)
            {
                body.Release();
                return body;
            }
            body?.Stop(natural: false);
            PlayVanillaThrow(player);
            return null;
        }

        /// <summary>How long a released body throw plays before the item may come back.</summary>
        private static float BodyThrowSeconds(ThrowableThirdPersonPresentation body) =>
            ThrowableBodyThrowRules.RestoreSeconds(
                body != null ? ThrowableBodyRelease.Pack : ThrowableBodyRelease.Vanilla,
                ThrowHoldRules.RemoteRestoreSeconds);

        private static void NotifyArmOwner(PlayerControllerB player, bool active)
        {
            try
            {
                ArmVisibilityOwner.NotifyLocalThrow(player, active);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("[Grenade] arm visibility owner notify failed: " + e.Message);
            }
        }

        /// <summary>
        /// Hands a running first-person pack throw to the body (the view went to DebugTools third
        /// person before the release). Stops only the pack session: the held-item stow is the
        /// throw's own token and stays until Cleanup, so the weapon does not pop back early. The
        /// library's restore ends its animator layers and mounted props, never the held item.
        /// Before the release the body takes the throwable's third-person pack (#675 W8-T).
        /// </summary>
        private static void HandThrowToBodyGesture(LocalThrow state)
        {
            HideHandProp(state);
            RemoveLighter(state);

            LCInteractionAnimationAPI.TryStopInteraction(
                state.InteractionHandle,
                InteractionAnimationStopReason.Interrupted);
            state.InteractionHandle = InteractionAnimationHandle.Empty;
            state.PinLayer = -1;
            state.BodyGesture = true;
            if (state.ReleaseRequested)
            {
                Plugin.Log?.LogInfo(
                    $"[Grenade] throw {state.ThrowId} animation path: first-person pack handed to the body after the release (DebugTools third person).");
                return;
            }
            state.Draw = null;
            StartBodyPresentation(state, "first-person pack handed over, DebugTools third person");
        }

        /// <summary>
        /// The molotov's Throw, once per throw. The bundle controller plays it on its own
        /// transitions: from Hold at once, from Draw at the Draw's end (a tap). The release stays on
        /// the hold machine's clock, Release - Ready = the Throw's release second. The vanilla
        /// stand-in and an ended session send nothing; a rejected trigger warns once per session.
        /// </summary>
        private static void SendThrowTrigger(LocalThrow state)
        {
            state.ThrowTriggerSent = true;
            InteractionAnimationHandle handle = state.InteractionHandle;
            if (!handle.IsValid || !LCInteractionAnimationAPI.IsInteractionActive(handle))
                return;

            if (LCInteractionAnimationAPI.TryFireInteractionTrigger(handle, MolotovRules.ThrowTrigger))
            {
                Plugin.Log?.LogInfo(
                    $"[Grenade] throw {state.ThrowId} Throw trigger sent at clip {state.Machine.ClipTime:F3} s.");
                return;
            }

            ThrowPack pack = PackFor(state.Kind);
            if (pack.ThrowTriggerWarned)
                return;
            pack.ThrowTriggerWarned = true;
            Plugin.Log?.LogWarning(
                pack.LogPrefix + " throw controller rejected trigger '" + MolotovRules.ThrowTrigger +
                "'; the arms stay in Draw/Hold until the throw ends, the release is unchanged.");
        }

        /// <summary>
        /// Grenade only: captures the arms layer's state at the ready pose, which
        /// <see cref="PinArms"/> replays every held frame. A per-layer pin rather than
        /// <c>Animator.speed</c>, which would freeze the whole body. The vanilla fallback and a
        /// missing layer hold logically without a pin. The molotov never pins: its controller loops
        /// its Hold clip.
        /// </summary>
        private static void CaptureArmsPin(LocalThrow state)
        {
            state.PinLayer = -1;
            if (!state.InteractionHandle.IsValid)
                return;

            ThrowPack pack = PackFor(state.Kind);
            Animator animator = state.Player.playerBodyAnimator;
            int layer = animator != null && !string.IsNullOrEmpty(pack.ArmsLayerName)
                ? animator.GetLayerIndex(pack.ArmsLayerName)
                : -1;
            if (layer < 0)
            {
                if (!pack.ArmsLayerWarned)
                {
                    pack.ArmsLayerWarned = true;
                    Plugin.Log?.LogWarning(
                        pack.LogPrefix + " arms layer '" + pack.ArmsLayerName + "' not found; the throw " +
                        "holds without pinning its pose.");
                }
                return;
            }

            // Mid-transition the current state is the one fading out; the pin must hold the clip
            // the layer is moving into.
            AnimatorStateInfo info = animator.IsInTransition(layer)
                ? animator.GetNextAnimatorStateInfo(layer)
                : animator.GetCurrentAnimatorStateInfo(layer);
            state.PinLayer = layer;
            state.PinStateHash = info.fullPathHash;
            state.PinNormalizedTime = info.normalizedTime;
        }

        private static void PinArms(LocalThrow state)
        {
            if (state.PinLayer < 0)
                return;
            Animator animator = state.Player != null ? state.Player.playerBodyAnimator : null;
            if (animator != null && state.PinLayer < animator.layerCount)
                animator.Play(state.PinStateHash, state.PinLayer, state.PinNormalizedTime);
        }

        // The pack's manifest is registered with no prop release, so the library keeps the hand
        // prop until the session stops; the throw hides it as the throwable leaves the hand.
        private static Transform FindHandProp(LocalThrow state)
        {
            string name = PackFor(state.Kind).PropInstanceName;
            if (!state.InteractionHandle.IsValid || string.IsNullOrEmpty(name) || state.Player == null)
                return null;
            return FindChildRecursive(state.Player.playerModelArmsMetarig, name, StringComparison.Ordinal);
        }

        private static void HideHandProp(LocalThrow state)
        {
            HideHandFlare(state);
            Transform prop = FindHandProp(state);
            if (prop != null)
                prop.gameObject.SetActive(false);
        }

        // The actual pickup remains selected while its mounted copy takes over.
        // Do not pocket it, touch the slot, or write enabled:
        // vanilla can still switch, drop, or hide the item while a throw is in flight.
        private static MeshRenderer[] HideSelectedPickup(PlayerControllerB player)
        {
            GrabbableObject item = WeaponHolderReconciliation.SelectedItem(player);
            if (item == null || item.GetComponent<AmmoPickupItem>() == null)
                return null;

            MeshRenderer[] renderers = item.GetComponentsInChildren<MeshRenderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                if (renderers[i].forceRenderingOff)
                    renderers[i] = null;
                else
                    renderers[i].forceRenderingOff = true;
            }
            return renderers;
        }

        private static void RestorePickup(ref MeshRenderer[] renderers)
        {
            if (renderers == null)
                return;
            foreach (MeshRenderer renderer in renderers)
                if (renderer != null)
                    renderer.forceRenderingOff = false;
            renderers = null;
        }

        // An explicit session has no wall-clock end. Start the exit fade here and stop in Cleanup.
        private static void BeginClipExit(LocalThrow state)
        {
            InteractionAnimationHandle handle = state.InteractionHandle;
            if (!handle.IsValid || !LCInteractionAnimationAPI.IsInteractionActive(handle))
                return;
            if (!LCInteractionAnimationAPI.TryBeginInteractionExit(handle, out string reason))
            {
                Plugin.Log?.LogInfo(
                    $"[Grenade] throw {state.ThrowId} exit fade not started ({reason}); the throw's " +
                    "cleanup stops the clip.");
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
            HideHandFlare(state);
            RestorePickup(ref state.HiddenPickup);
            // Idempotent on the owner's side; every end path (routine finally, janitor, round and
            // disconnect hooks) lands here, so the owner never keeps a Throw held after it.
            NotifyArmOwner(state.Player, active: false);

            // Outside the handle guard: every end path (natural, aborted, janitor, round/disconnect)
            // takes the lighter off the hand, and ends the body's third-person pack with its props.
            RemoveLighter(state);
            state.BodyPresentation?.Stop(natural: state.Released);
            state.BodyPresentation = null;

            if (state.InteractionHandle.IsValid)
            {
                LCInteractionAnimationAPI.TryStopInteraction(
                    state.InteractionHandle,
                    state.Released
                        ? InteractionAnimationStopReason.NaturalEnd
                        : InteractionAnimationStopReason.Interrupted);
                state.InteractionHandle = InteractionAnimationHandle.Empty;
            }

            // A cancelled reserve throw gives its throwable back whole, even above the cap: the throw
            // took it from the reserve, which the cap does not shrink, so it goes back there whatever
            // the storage mode is now. An item throw took nothing at its start.
            // Once requested, only the receipt can refund the original reservation.
            if (!state.ReleaseRequested)
                state.Refund?.Invoke();
            // The start stowed the thrower's item on every peer; the cancel ends that now instead of
            // at the remote timeout (#543).
            if (state.StartSent && !state.ReleaseRequested && !state.Rejected)
                SendCancelRequest(state.PlayerNetworkObjectId, state.ThrowId, state.Kind);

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
        /// Per-frame gate, run before the hold machine ticks. Returns false (cancelling the machine
        /// and logging the abort) once the throw may no longer go on; the routine's finally then
        /// runs the restoration, which refunds a reserve throw that never left the hand.
        /// </summary>
        private static bool TryContinueThrow(LocalThrow state)
        {
            if (state.Cleaned)
                return false;

            PlayerControllerB player = state.Player;
            string reason = null;
            if (player == null || player.isPlayerDead || !player.isPlayerControlled)
                reason = "player dead or gone";
            else if (StartOfRound.Instance == null || StartOfRound.Instance.inShipPhase)
                reason = "ship phase";
            else if (state.Rejected)
                reason = "host declined throw";
            else if (!state.ReleaseRequested)
                reason = ReasonToCancelBeforeRelease(state, player);

            if (reason == null)
                return true;

            ThrowHoldPhase phase = state.Machine.Phase;
            state.Machine.Cancel();
            state.EndReason = reason;
            Plugin.Log?.LogInfo(
                $"[Grenade] throw {state.ThrowId} aborted in {phase}: {reason}.");
            return false;
        }

        // The stow keeps the selected slot and its item, and item switch/drop input is suppressed,
        // so a changed slot means something else moved the item. An item throw's slot item is the
        // throwable itself, so the same check ends it before it could leave from an item the player
        // no longer carries (a death drop, the host removing it). The library ends its own session
        // on death, a ladder, a special interact or a controller swap; the throw goes with it.
        private static string ReasonToCancelBeforeRelease(LocalThrow state, PlayerControllerB player)
        {
            if (player.currentItemSlot != state.ItemSlot ||
                WeaponHolderReconciliation.SelectedItem(player) != state.SlotItem)
            {
                return "held item switched or dropped";
            }

            // The view went to DebugTools third person under a running first-person pack, or the
            // camera-displacement guard already stopped it this frame: the body gesture takes the
            // throw on the hold machine's clock. Third person back to first person never promotes
            // a body-gesture throw: the pack's Draw/Hold/Throw clock starts at its own Ready, so a
            // mid-hold start would release out of sync.
            if (state.InteractionHandle.IsValid &&
                ArmVisibilityOwner.DecideFor(player).ThrowUsesBodyGesture)
            {
                HandThrowToBodyGesture(state);
            }
            ThrowHoldPhase phase = state.Machine.Phase;
            bool clipRunning = phase == ThrowHoldPhase.WindUp ||
                phase == ThrowHoldPhase.Holding ||
                phase == ThrowHoldPhase.Releasing;
            if (clipRunning &&
                state.InteractionHandle.IsValid &&
                !LCInteractionAnimationAPI.IsInteractionActive(state.InteractionHandle))
            {
                return "throw animation ended before the release";
            }

            // No pack session to end itself on a ladder, a special interact, an enemy or a vehicle:
            // the body-gesture path, a demoted throw and the vanilla fallback watch the owner here.
            if (!state.InteractionHandle.IsValid &&
                ForeignBodyOwnership.TryGetOwner(player, out string owner))
            {
                return "another owner took the body (" + owner + ")";
            }
            return null;
        }

        // A nested token extends the service's existing deadline without another pocket or
        // equip. Release just the nested token immediately, keeping the original owner.
        private static void RenewStow(PlayerControllerB player, HeldItemStowHandle stow)
        {
            if (stow.IsActive)
                HeldItemStowService.Begin(player, StowReason, ThrowHoldRules.StowTimeoutSeconds,
                    force: true, silent: true).Dispose();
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
            // The visible rig's hand: the body's while the first-person arms are hidden (DebugTools
            // third person; #675 W8-T), the arms' otherwise. The pose goes on the wire unchanged.
            Transform hand =
                ThrowableBodyThrowRules.ReleaseHandFor(ArmVisibilityOwner.DecideFor(player)) == ThrowReleaseHand.Body
                    ? ThrowableThirdPersonPresentation.FindBodyThrowingHand(player)
                    : null;
            if (hand == null)
                hand = FindChildRecursive(
                    player?.playerModelArmsMetarig, "hand.R", StringComparison.OrdinalIgnoreCase);
            position = hand != null
                ? hand.position + direction.normalized * 0.12f
                : (camera != null
                    ? camera.position + direction.normalized * 0.35f
                    : player.transform.position + Vector3.up * 1.2f + direction.normalized * 0.25f);
        }

        private static Transform FindChildRecursive(Transform root, string name, StringComparison comparison)
        {
            if (root == null)
                return null;
            if (string.Equals(root.name, name, comparison))
                return root;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindChildRecursive(root.GetChild(i), name, comparison);
                if (found != null)
                    return found;
            }
            return null;
        }

        /// <summary>
        /// Mounts the molotov's off-hand lighter on the local thrower for a retargeted throw, the way
        /// the Interactions library mounts a body prop: search root the arms metarig (else the body
        /// animator), exact-name bone, instantiate under it, local pose and uniform scale from the
        /// manifest's <c>lighterProp</c>, bone layer on every child. Null on any miss, with one
        /// Warning per miss for the session; the throw goes on without it.
        /// </summary>
        private static GameObject MountLighter(PlayerControllerB player)
        {
            if (!MolotovContentAssets.TryGetLighterSpec(out MolotovContentAssets.LighterSpec spec))
            {
                WarnLighterOnce(ref _lighterSpecWarned, "the throw manifest has no enabled lighterProp");
                return null;
            }

            GameObject prefab = MolotovContentAssets.LoadLighterPrefab();
            if (prefab == null)
            {
                WarnLighterOnce(ref _lighterPrefabWarned, $"prefab '{spec.PrefabName}' is unavailable");
                return null;
            }

            Transform searchRoot = player.playerModelArmsMetarig != null
                ? player.playerModelArmsMetarig
                : (player.playerBodyAnimator != null ? player.playerBodyAnimator.transform : null);
            Transform bone = FindChildRecursive(searchRoot, spec.AttachBone, StringComparison.Ordinal);
            if (bone == null)
            {
                WarnLighterOnce(ref _lighterBoneWarned, $"bone '{spec.AttachBone}' was not found");
                return null;
            }

            GameObject instance = null;
            try
            {
                instance = UnityEngine.Object.Instantiate(prefab, bone, false);
                instance.name = "Y4NGZ_" + spec.PrefabName + "_Instance";
                Transform mounted = instance.transform;
                mounted.localPosition = spec.LocalPosition;
                mounted.localEulerAngles = spec.LocalEulerAngles;
                mounted.localScale = Vector3.one * (spec.LocalScale > 0f ? spec.LocalScale : 1f);
                SetLayerRecursive(mounted, bone.gameObject.layer);
                return instance;
            }
            catch (Exception e)
            {
                if (instance != null)
                    UnityEngine.Object.Destroy(instance);
                WarnLighterOnce(ref _lighterMountWarned, "mounting threw: " + e.Message);
                return null;
            }
        }

        private static void WarnLighterOnce(ref bool warned, string detail)
        {
            if (warned)
                return;
            warned = true;
            Plugin.Log?.LogWarning("[Molotov] lighter not mounted: " + detail + "; the throw goes on without it.");
        }

        private static void SetLayerRecursive(Transform root, int layer)
        {
            root.gameObject.layer = layer;
            for (int i = 0; i < root.childCount; i++)
                SetLayerRecursive(root.GetChild(i), layer);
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
            NetworkManager network = NetworkManager.Singleton;
            CustomMessagingManager messages = network?.CustomMessagingManager;
            // Own latches, so they re-arm even when the grenade handlers are already on this instance.
            MolotovNet.RegisterHandlers(messages);
            FlareNet.RegisterHandlers(messages);
            CryoNet.RegisterHandlers(messages);
            if (messages == null || !Latch.TryArm(messages, network.ShutdownInProgress))
                return;

            try
            {
                messages.RegisterNamedMessageHandler(StartRequestMessage, OnStartRequest);
                messages.RegisterNamedMessageHandler(StartMessage, OnStartBroadcast);
                messages.RegisterNamedMessageHandler(ReleaseRequestMessage, OnReleaseRequest);
                messages.RegisterNamedMessageHandler(ReleaseMessage, OnReleaseBroadcast);
                messages.RegisterNamedMessageHandler(CancelRequestMessage, OnCancelRequest);
                messages.RegisterNamedMessageHandler(CancelMessage, OnCancelBroadcast);
                messages.RegisterNamedMessageHandler(DetonationMessage, OnDetonationBroadcast);
            }
            catch (Exception e)
            {
                Latch.Disarm();
                Plugin.Log?.LogWarning("[Grenade] network handler registration failed: " + e.Message);
            }
        }

        private static void SendStartRequest(ulong playerNetworkObjectId, uint throwId, ThrowableKind kind)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening || manager.CustomMessagingManager == null)
                return;

            if (manager.IsServer)
            {
                AcceptStart(manager.LocalClientId, playerNetworkObjectId, throwId, kind);
                return;
            }

            var writer = new FastBufferWriter(StartPayloadSize, Allocator.Temp);
            try
            {
                WriteStart(writer, playerNetworkObjectId, throwId, kind);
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
                ReadStart(reader, out ulong playerNetworkObjectId, out uint throwId, out ThrowableKind kind);
                AcceptStart(senderClientId, playerNetworkObjectId, throwId, kind);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("[Grenade] malformed start request: " + e.Message);
            }
        }

        private static void AcceptStart(
            ulong senderClientId,
            ulong playerNetworkObjectId,
            uint throwId,
            ThrowableKind kind)
        {
            // The ticket's kind is the only kind its release may spawn, so a kind this build cannot
            // throw never gets a ticket.
            if (!IsKnownKind(kind))
            {
                Plugin.Log?.LogWarning(
                    $"[Grenade] start request {throwId} from client {senderClientId} names unknown " +
                    $"throwable kind {(byte)kind}; ignored.");
                return;
            }

            if (!TryResolveOwnedPlayer(playerNetworkObjectId, senderClientId, out PlayerControllerB player))
                return;

            // A renewal must match an unexpired ticket. Close a declined new ID too:
            // a later renewal cannot turn an initially refused request into a fresh throw.
            bool fromItem = AmmoStorage.ThrowablesInInventory;
            bool known = ServerTickets.TryGetValue(playerNetworkObjectId, out ServerThrowTicket existing)
                && existing.Owner == senderClientId;
            uint previous = known ? existing.ThrowId : 0u;
            bool sameLiveThrow = known && existing.ExpiresAt > Time.time && existing.Kind == kind
                && existing.FromItem == fromItem;
            bool valid = ThrowHoldRules.AcceptStartId(throwId, previous, sameLiveThrow)
                && IsPresentable(player)
                && (!fromItem || (ThrowableSelector.TryGetAmmoType(kind, out WeaponAmmoType ammo)
                    && InventoryAmmo.Carries(player, ammo)));
            var ticket = new ServerThrowTicket(senderClientId, throwId, kind,
                fromItem, Time.time + ThrowHoldRules.TicketLifetimeSeconds);
            if (!valid)
            {
                // Leave newer IDs and completed decisions alone.
                if (ThrowHoldRules.AcceptStartId(throwId, previous, known && existing.ExpiresAt >= 0f))
                {
                    ServerTickets[playerNetworkObjectId] = ticket.Closed();
                    EndThrowOnPeers(playerNetworkObjectId, throwId, kind);
                }
                return;
            }

            ServerTickets[playerNetworkObjectId] = ticket;
            if (player == GameNetworkManager.Instance?.localPlayerController)
                ConfirmLocalStart(playerNetworkObjectId, throwId, kind);
            else
                BeginRemotePresentation(playerNetworkObjectId, throwId, kind);
            BroadcastStart(playerNetworkObjectId, throwId, kind);
        }

        private static LocalThrow MatchingLocalThrow(ulong playerId, uint id, ThrowableKind kind)
        {
            LocalThrow state = _activeThrow;
            return state != null && !state.Cleaned && state.PlayerNetworkObjectId == playerId &&
                state.ThrowId == id && state.Kind == kind ? state : null;
        }

        private static void ConfirmLocalStart(ulong playerId, uint id, ThrowableKind kind)
        {
            LocalThrow state = MatchingLocalThrow(playerId, id, kind);
            if (state == null || state.Rejected || state.ReleaseRequested)
                return;
            state.StartConfirmed = true;
            state.DeadlineAt = Time.time + ThrowHoldRules.LocalDeadlineSeconds(state.Timing);
            if (state.StartSent)
                RenewStow(state.Player, state.Stow);
        }

        private static void RejectLocalThrow(ulong playerId, uint id, ThrowableKind kind)
        {
            LocalThrow state = MatchingLocalThrow(playerId, id, kind);
            OwnerReceipts.Resolve(id, playerId, (byte)kind, accepted: false);
            if (state != null && !state.Released)
                state.Rejected = true;
        }

        private static bool ConfirmLocalRelease(ulong playerId, uint id, ThrowableKind kind)
        {
            LocalThrow state = MatchingLocalThrow(playerId, id, kind);
            if (!OwnerReceipts.Resolve(id, playerId, (byte)kind, accepted: true))
                return false;
            if (state != null)
                state.Released = true;
            return true;
        }

        private static void BroadcastStart(ulong playerNetworkObjectId, uint throwId, ThrowableKind kind)
        {
            CustomMessagingManager messages = NetworkManager.Singleton?.CustomMessagingManager;
            if (messages == null)
                return;

            var writer = new FastBufferWriter(StartPayloadSize, Allocator.Temp);
            try
            {
                WriteStart(writer, playerNetworkObjectId, throwId, kind);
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
            if (senderClientId != NetworkManager.ServerClientId || NetworkManager.Singleton == null || NetworkManager.Singleton.IsServer)
                return;
            try
            {
                ReadStart(reader, out ulong playerNetworkObjectId, out uint throwId, out ThrowableKind kind);
                if (!IsKnownKind(kind))
                {
                    Plugin.Log?.LogWarning(
                        $"[Grenade] start broadcast {throwId} names unknown throwable kind {(byte)kind}; ignored.");
                    return;
                }

                PlayerControllerB local = GameNetworkManager.Instance?.localPlayerController;
                if (local != null && local.NetworkObjectId == playerNetworkObjectId)
                    ConfirmLocalStart(playerNetworkObjectId, throwId, kind);
                else
                    BeginRemotePresentation(playerNetworkObjectId, throwId, kind);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("[Grenade] malformed start broadcast: " + e.Message);
            }
        }

        /// <summary>
        /// A local throw cancelled before its release (any abort: slot change, death, ladder,
        /// special interact, janitor, round end). A client asks the host; the host accepts it
        /// directly. Never during a shutdown, and never throws: it runs inside the throw's cleanup.
        /// </summary>
        private static void SendCancelRequest(ulong playerNetworkObjectId, uint throwId, ThrowableKind kind)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null ||
                !manager.IsListening ||
                manager.ShutdownInProgress ||
                manager.CustomMessagingManager == null)
            {
                return;
            }

            try
            {
                if (manager.IsServer)
                {
                    AcceptCancel(manager.LocalClientId, playerNetworkObjectId, throwId, kind);
                    return;
                }

                var writer = new FastBufferWriter(StartPayloadSize, Allocator.Temp);
                try
                {
                    WriteStart(writer, playerNetworkObjectId, throwId, kind);
                    manager.CustomMessagingManager.SendNamedMessage(
                        CancelRequestMessage,
                        NetworkManager.ServerClientId,
                        writer,
                        NetworkDelivery.ReliableSequenced);
                }
                finally
                {
                    writer.Dispose();
                }
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Grenade] throw {throwId} cancel not sent: {e.Message}");
            }
        }

        private static void OnCancelRequest(ulong senderClientId, FastBufferReader reader)
        {
            if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer)
                return;
            try
            {
                ReadStart(reader, out ulong playerNetworkObjectId, out uint throwId, out ThrowableKind kind);
                AcceptCancel(senderClientId, playerNetworkObjectId, throwId, kind);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("[Grenade] malformed cancel request: " + e.Message);
            }
        }

        /// <summary>
        /// Host: a cancel from the player's owner for its live ticket (same throw id and kind)
        /// spends the ticket, so a late release of that throw spawns nothing, ends the host's own
        /// presentation of it and tells every client. Anything else (a stale or unknown throw, a
        /// released one, another sender) is ignored.
        /// </summary>
        private static void AcceptCancel(
            ulong senderClientId,
            ulong playerNetworkObjectId,
            uint throwId,
            ThrowableKind kind)
        {
            if (!TryResolveOwnedPlayer(playerNetworkObjectId, senderClientId, out PlayerControllerB player) ||
                !ServerTickets.TryGetValue(playerNetworkObjectId, out ServerThrowTicket ticket) ||
                ticket.Owner != senderClientId || ticket.ThrowId != throwId ||
                ticket.ExpiresAt < Time.time || ticket.Kind != kind)
            {
                return;
            }

            ServerTickets[playerNetworkObjectId] = ticket.Closed();
            EndThrowOnPeers(playerNetworkObjectId, throwId, kind);
            Plugin.Log?.LogInfo(
                $"[Grenade] throw {throwId} ({kind}) for {DescribePlayer(player)} cancelled before its release.");
        }

        /// <summary>End the presentation on every peer and reject any pending owner request.</summary>
        private static void EndThrowOnPeers(ulong playerNetworkObjectId, uint throwId, ThrowableKind kind)
        {
            if (GameNetworkManager.Instance?.localPlayerController?.NetworkObjectId == playerNetworkObjectId)
                RejectLocalThrow(playerNetworkObjectId, throwId, kind);
            else
                CancelRemotePresentation(playerNetworkObjectId, throwId);
            BroadcastCancel(playerNetworkObjectId, throwId, kind);
        }

        private static void BroadcastCancel(ulong playerNetworkObjectId, uint throwId, ThrowableKind kind)
        {
            CustomMessagingManager messages = NetworkManager.Singleton?.CustomMessagingManager;
            if (messages == null)
                return;

            var writer = new FastBufferWriter(StartPayloadSize, Allocator.Temp);
            try
            {
                WriteStart(writer, playerNetworkObjectId, throwId, kind);
                messages.SendNamedMessageToAll(
                    CancelMessage,
                    writer,
                    NetworkDelivery.ReliableSequenced);
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void OnCancelBroadcast(ulong senderClientId, FastBufferReader reader)
        {
            if (senderClientId != NetworkManager.ServerClientId || NetworkManager.Singleton == null || NetworkManager.Singleton.IsServer)
                return;
            try
            {
                ReadStart(reader, out ulong playerNetworkObjectId, out uint throwId, out ThrowableKind kind);
                if (!IsKnownKind(kind))
                {
                    Plugin.Log?.LogWarning(
                        $"[Grenade] cancel broadcast {throwId} names unknown throwable kind {(byte)kind}; ignored.");
                    return;
                }

                PlayerControllerB local = GameNetworkManager.Instance?.localPlayerController;
                if (local != null && local.NetworkObjectId == playerNetworkObjectId)
                    RejectLocalThrow(playerNetworkObjectId, throwId, kind);
                else
                    CancelRemotePresentation(playerNetworkObjectId, throwId);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("[Grenade] malformed cancel broadcast: " + e.Message);
            }
        }

        private static void ReleaseLocalThrow(
            ulong playerNetworkObjectId,
            uint throwId,
            ThrowableKind kind,
            Vector3 position,
            Vector3 direction)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening || manager.CustomMessagingManager == null)
            {
                RejectLocalThrow(playerNetworkObjectId, throwId, kind);
                return;
            }

            if (manager.IsServer)
            {
                AcceptRelease(
                    manager.LocalClientId,
                    playerNetworkObjectId,
                    throwId,
                    kind,
                    position,
                    direction);
                return;
            }

            try
            {
                using var writer = new FastBufferWriter(ReleasePayloadSize, Allocator.Temp);
                WriteRelease(writer, playerNetworkObjectId, throwId, kind, position, direction);
                manager.CustomMessagingManager.SendNamedMessage(
                    ReleaseRequestMessage,
                    NetworkManager.ServerClientId,
                    writer,
                    NetworkDelivery.ReliableSequenced);
            }
            catch (Exception e)
            {
                RejectLocalThrow(playerNetworkObjectId, throwId, kind);
                Plugin.Log?.LogWarning("[Grenade] release request failed: " + e.Message);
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
                    out ThrowableKind kind,
                    out Vector3 position,
                    out Vector3 direction);
                AcceptRelease(
                    senderClientId,
                    playerNetworkObjectId,
                    throwId,
                    kind,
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
            ThrowableKind claimedKind,
            Vector3 position,
            Vector3 direction)
        {
            if (!TryResolveOwnedPlayer(playerNetworkObjectId, senderClientId, out PlayerControllerB player))
                return;
            if (!ServerTickets.TryGetValue(playerNetworkObjectId, out ServerThrowTicket ticket) ||
                ticket.Owner != senderClientId || ticket.ThrowId != throwId)
            {
                // No valid Start. Reject only this ID, never a newer active throw.
                if (IsKnownKind(claimedKind))
                    EndThrowOnPeers(playerNetworkObjectId, throwId, claimedKind);
                return;
            }
            if (ticket.ExpiresAt < 0f)
                return; // A reliable Release or Cancel already settled this ID.

            ServerTickets[playerNetworkObjectId] = ticket.Closed();
            ThrowableKind kind = ticket.Kind;
            if (ticket.ExpiresAt <= Time.time || !IsPresentable(player) || claimedKind != kind ||
                ticket.FromItem != AmmoStorage.ThrowablesInInventory)
            {
                EndThrowOnPeers(playerNetworkObjectId, throwId, kind);
                return;
            }

            // The host alone spends the selected item's charge and sends the actual count.
            if (ticket.FromItem &&
                ThrowableSelector.TryGetAmmoType(kind, out WeaponAmmoType ammo) &&
                !AmmoPickupNet.TrySpendThrowOnHost(senderClientId, player, ammo))
            {
                EndThrowOnPeers(playerNetworkObjectId, throwId, kind);
                Plugin.Log?.LogInfo(
                    $"[Grenade] throw {throwId} ({kind}) for {DescribePlayer(player)} has no charge to take from " +
                    "its item; nothing spawned.");
                return;
            }

            SanitizeReleasePose(player, ref position, ref direction);
            bool remoteThrower = player != GameNetworkManager.Instance?.localPlayerController;
            if (!remoteThrower)
                ConfirmLocalRelease(playerNetworkObjectId, throwId, kind);
            PlayThrowSound(player, kind);
            SpawnProjectile(kind, position, direction, playerNetworkObjectId, throwId, authoritative: true);
            BroadcastRelease(playerNetworkObjectId, throwId, kind, position, direction);
            if (remoteThrower)
                OnRemoteRelease(player, playerNetworkObjectId, throwId);
        }

        private static void BroadcastRelease(
            ulong playerNetworkObjectId,
            uint throwId,
            ThrowableKind kind,
            Vector3 position,
            Vector3 direction)
        {
            CustomMessagingManager messages = NetworkManager.Singleton?.CustomMessagingManager;
            if (messages == null)
                return;

            var writer = new FastBufferWriter(ReleasePayloadSize, Allocator.Temp);
            try
            {
                WriteRelease(writer, playerNetworkObjectId, throwId, kind, position, direction);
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
            if (senderClientId != NetworkManager.ServerClientId || NetworkManager.Singleton == null || NetworkManager.Singleton.IsServer)
                return;
            try
            {
                ReadRelease(
                    reader,
                    out ulong playerNetworkObjectId,
                    out uint throwId,
                    out ThrowableKind kind,
                    out Vector3 position,
                    out Vector3 direction);
                if (!IsKnownKind(kind))
                {
                    Plugin.Log?.LogWarning(
                        $"[Grenade] release broadcast {throwId} names unknown throwable kind {(byte)kind}; ignored.");
                    return;
                }

                PlayerControllerB local = GameNetworkManager.Instance?.localPlayerController;
                bool own = local != null && local.NetworkObjectId == playerNetworkObjectId;
                if (own && !ConfirmLocalRelease(playerNetworkObjectId, throwId, kind))
                    return;

                PlayerControllerB thrower = FindPlayer(playerNetworkObjectId);
                PlayThrowSound(thrower, kind);
                SpawnProjectile(kind, position, direction, playerNetworkObjectId, throwId, authoritative: false);
                if (!own)
                    OnRemoteRelease(thrower, playerNetworkObjectId, throwId);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("[Grenade] malformed release broadcast: " + e.Message);
            }
        }

        /// <summary>
        /// One copy of a released throwable. The host's (and offline) copy is the authoritative
        /// one: the grenade's detonation, the molotov's fire pool.
        /// </summary>
        private static void SpawnProjectile(
            ThrowableKind kind,
            Vector3 position,
            Vector3 direction,
            ulong playerNetworkObjectId,
            uint throwId,
            bool authoritative)
        {
            if (kind == ThrowableKind.Molotov)
                MolotovProjectile.Spawn(position, direction, playerNetworkObjectId, throwId, authoritative);
            else if (kind == ThrowableKind.Flare)
                FlareProjectile.Spawn(position, direction, playerNetworkObjectId, throwId, authoritative);
            else if (kind == ThrowableKind.CryoGrenade)
                CryoGrenadeProjectile.Spawn(position, direction, playerNetworkObjectId, throwId, authoritative);
            else
                HandGrenadeProjectile.Spawn(position, direction, playerNetworkObjectId, throwId, authoritative);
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

        private static void WriteStart(
            FastBufferWriter writer,
            ulong playerNetworkObjectId,
            uint throwId,
            ThrowableKind kind)
        {
            writer.WriteValueSafe(playerNetworkObjectId);
            writer.WriteValueSafe(throwId);
            writer.WriteValueSafe((byte)kind);
        }

        // The kind is returned as sent; every receiver checks it with IsKnownKind.
        private static void ReadStart(
            FastBufferReader reader,
            out ulong playerNetworkObjectId,
            out uint throwId,
            out ThrowableKind kind)
        {
            reader.ReadValueSafe(out playerNetworkObjectId);
            reader.ReadValueSafe(out throwId);
            reader.ReadValueSafe(out byte rawKind);
            kind = (ThrowableKind)rawKind;
        }

        private static void WriteRelease(
            FastBufferWriter writer,
            ulong playerNetworkObjectId,
            uint throwId,
            ThrowableKind kind,
            Vector3 position,
            Vector3 direction)
        {
            WriteStart(writer, playerNetworkObjectId, throwId, kind);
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
            out ThrowableKind kind,
            out Vector3 position,
            out Vector3 direction)
        {
            ReadStart(reader, out playerNetworkObjectId, out throwId, out kind);
            reader.ReadValueSafe(out float px);
            reader.ReadValueSafe(out float py);
            reader.ReadValueSafe(out float pz);
            reader.ReadValueSafe(out float dx);
            reader.ReadValueSafe(out float dy);
            reader.ReadValueSafe(out float dz);
            position = new Vector3(px, py, pz);
            direction = new Vector3(dx, dy, dz);
        }

        private static bool IsKnownKind(ThrowableKind kind) =>
            kind == ThrowableKind.Grenade
            || kind == ThrowableKind.Molotov
            || kind == ThrowableKind.Flare
            || kind == ThrowableKind.CryoGrenade;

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

        /// <summary>
        /// Remote observers see the throw on the thrower's body (D39). A reserve throw stows the
        /// selected item. A hotbar throw blends from its grip into Hold with the prop in the right
        /// hand (and the molotov's lighter in the left; #675 W8-T) and plays the arm sound on the
        /// thrower's schedule; the presentation then waits for this throw's release, its cancel
        /// (<see cref="CancelRemotePresentation"/>), the thrower's death, a sign the throw was
        /// cancelled, a newer start or <see cref="ThrowHoldRules.RemotePresentationTimeoutSeconds"/>.
        /// The release plays the pack's Throw, or vanilla PullGrenadePin when the pack is missing or
        /// its session did not start or died. One per player: a newer start supersedes the running
        /// one and opens its own. The stow is refcounted per token, so the item stays put across the
        /// one frame both hold it, and the old routine removes the entry only while it is still the
        /// current one.
        /// </summary>
        private static void BeginRemotePresentation(
            ulong playerNetworkObjectId,
            uint throwId,
            ThrowableKind kind)
        {
            if (RemotePresentations.TryGetValue(playerNetworkObjectId, out RemotePresentation running))
            {
                if (running.ThrowId == throwId)
                {
                    // Do not restart the body clip, props or cues for a renewal. A peer
                    // joining mid-hold takes the normal first Start path below.
                    if (!running.Released)
                    {
                        running.DeadlineAt = Time.time + ThrowHoldRules.RemotePresentationTimeoutSeconds;
                        RenewStow(FindPlayer(playerNetworkObjectId), running.Stow);
                    }
                    return;
                }
                // One throw at a time over ReliableSequenced messages: a newer start means the
                // running throw was cancelled before its release.
                running.Superseded = true;
                RestorePickup(ref running.HiddenPickup);
                RemotePresentations.Remove(playerNetworkObjectId);
            }

            PlayerControllerB player = FindPlayer(playerNetworkObjectId);
            if (player == null)
                return;

            var presentation = new RemotePresentation(throwId);
            RemotePresentations[playerNetworkObjectId] = presentation;
            // Hosted on the persistent runner for the same reason as the local throw (#211): a
            // scene load or a HUD teardown must not strand a remote player's stow. The stow's own
            // expiry janitor is the second layer.
            if (Y4NGZPersistentRunner.Run(RemotePresentationRoutine(player, presentation, kind)) == null)
                RemotePresentations.Remove(playerNetworkObjectId);
        }

        private static IEnumerator RemotePresentationRoutine(
            PlayerControllerB player,
            RemotePresentation presentation,
            ThrowableKind kind)
        {
            ulong playerNetworkObjectId = player.NetworkObjectId;
            // Both draw cues follow the thrower's clip clock after the stow.
            ThrowTiming timing = TimingFor(kind);
            float lighterSoundAt = ThrowHoldRules.StowSeconds + timing.Lighter;
            float armSoundAt = ThrowHoldRules.StowSeconds + timing.Ignite;
            // No source flag on the wire. Only a matching selected throwable in the
            // synchronized inventory mode should bypass the normal reserve stow.
            int itemSlot = player.currentItemSlot;
            GrabbableObject item = WeaponHolderReconciliation.SelectedItem(player);
            AmmoPickupItem pickup = item != null ? item.GetComponent<AmmoPickupItem>() : null;
            bool fromItem = AmmoStorage.ThrowablesInInventory && pickup != null &&
                ThrowableSelector.TryGetKind(pickup.Config.AmmoType, out ThrowableKind held) && held == kind;
            HeldItemStowHandle stow = fromItem ? default : HeldItemStowService.Begin(
                player,
                StowReason,
                ThrowHoldRules.StowTimeoutSeconds,
                force: true,
                silent: true);
            // The cancel hands the item back at once; the routine's own Dispose is then a no-op.
            presentation.Stow = stow;
            ThrowableThirdPersonPresentation body = null;
            try
            {
                if (!fromItem && !stow.IsActive)
                    presentation.HiddenPickup = HideSelectedPickup(player);
                HeldThrowableDraw draw = null;
                float elapsed = 0f;
                bool lighterSoundPlayed = false;
                bool armSoundPlayed = false;
                bool bodyGivenUp = false;
                string bodyReason = null;
                while (!presentation.Released)
                {
                    if (presentation.Superseded ||
                        !IsPresentable(player) ||
                        LooksCancelled(player, itemSlot) ||
                        Time.time >= presentation.DeadlineAt)
                    {
                        yield break;
                    }
                    // The stow frees the body lease, usually in its own frame; a busy body is
                    // retried until ThrowableBodyThrowRules.RemoteStartWindowSeconds, then the release
                    // plays vanilla.
                    if (body == null && !bodyGivenUp && (!fromItem || elapsed >= ThrowHoldRules.StowSeconds))
                    {
                        // The host may remove a spent pickup before its Release reaches
                        // this observer. Once mounted, keep the body waiting for that
                        // message. Only require the same item when taking over its grip.
                        if (fromItem && (item == null || WeaponHolderReconciliation.SelectedItem(player) != item))
                            yield break;
                        if (fromItem)
                            draw = HeldThrowableDraw.Capture(item);
                        body = ThrowableThirdPersonPresentation.TryStart(player, kind, out bodyReason);
                        if (fromItem && body?.HandProp != null)
                        {
                            draw?.Begin(body.HandProp, body.HandProp);
                            presentation.HiddenPickup = HideSelectedPickup(player);
                        }
                        if (body != null && armSoundPlayed)
                            body.Ignite();
                        if (body == null && ThrowableBodyThrowRules.GivesUpStart(elapsed))
                        {
                            bodyGivenUp = true;
                            Plugin.Log?.LogInfo(
                                $"[Grenade] remote throw {presentation.ThrowId} of player {player.playerClientId}: " +
                                $"vanilla PullGrenadePin (third-person pack: {bodyReason}).");
                        }
                    }
                    else if (body != null && !body.Tick())
                    {
                        body = null;
                        bodyGivenUp = true;
                        if (fromItem)
                            RestorePickup(ref presentation.HiddenPickup);
                    }
                    draw?.Tick();
                    if (!lighterSoundPlayed && timing.Lighter > 0f && elapsed >= lighterSoundAt)
                    {
                        lighterSoundPlayed = true;
                        PlayThrowableSound(player, MolotovContentAssets.LoadLighterSound());
                    }
                    if (!armSoundPlayed && elapsed >= armSoundAt)
                    {
                        armSoundPlayed = true;
                        PlayArmSound(player, kind);
                        body?.Ignite();
                    }
                    presentation.Body = body;
                    yield return null;
                    elapsed += Time.deltaTime;
                }

                // The item comes back after the body throw, not during its last frames.
                if (fromItem && presentation.HiddenPickup == null && item != null &&
                    WeaponHolderReconciliation.SelectedItem(player) == item)
                    presentation.HiddenPickup = HideSelectedPickup(player);
                body = PlayBodyRelease(player, body);
                for (float restore = 0f;
                     restore < BodyThrowSeconds(body);
                     restore += Time.deltaTime)
                {
                    if (presentation.Superseded || !IsPresentable(player))
                        yield break;
                    if (body != null && !body.Tick())
                        body = null;
                    presentation.Body = body;
                    yield return null;
                }
            }
            finally
            {
                // The pack goes before the stow, so the restored weapon's own presentation finds
                // the body free.
                body?.Stop(natural: presentation.Released && !presentation.Superseded);
                RestorePickup(ref presentation.HiddenPickup);
                stow.Dispose();
                if (RemotePresentations.TryGetValue(playerNetworkObjectId, out RemotePresentation current) &&
                    current == presentation)
                {
                    RemotePresentations.Remove(playerNetworkObjectId);
                }
            }
        }

        /// <summary>
        /// A remote thrower's release: ends the wait of this throw's presentation, which then plays
        /// the vanilla throw. Without one (late join, or a start that timed out or looked cancelled)
        /// the vanilla throw plays here directly.
        /// </summary>
        private static void OnRemoteRelease(PlayerControllerB player, ulong playerNetworkObjectId, uint throwId)
        {
            if (RemotePresentations.TryGetValue(playerNetworkObjectId, out RemotePresentation presentation) &&
                presentation.ThrowId == throwId)
            {
                presentation.Released = true;
                return;
            }

            if (IsPresentable(player))
                PlayVanillaThrow(player);
        }

        /// <summary>
        /// A remote thrower's cancel: ends this throw's presentation now, with the item handed back
        /// and no throw played. A stale or unknown throw id, or a throw already released, is ignored.
        /// </summary>
        private static void CancelRemotePresentation(ulong playerNetworkObjectId, uint throwId)
        {
            if (!RemotePresentations.TryGetValue(playerNetworkObjectId, out RemotePresentation presentation) ||
                presentation.ThrowId != throwId ||
                presentation.Released)
            {
                return;
            }

            RemotePresentations.Remove(playerNetworkObjectId);
            presentation.Superseded = true;
            // The pack goes before the stow, as in the routine's finally (#675 W8-T).
            presentation.Body?.Stop(natural: false);
            RestorePickup(ref presentation.HiddenPickup);
            presentation.Stow.Dispose();
        }

        // Round and session resets end every running presentation on its next frame.
        private static void ClearRemotePresentations()
        {
            foreach (RemotePresentation presentation in RemotePresentations.Values)
            {
                presentation.Superseded = true;
                RestorePickup(ref presentation.HiddenPickup);
            }
            RemotePresentations.Clear();
        }

        private static bool IsPresentable(PlayerControllerB player) =>
            player != null && !player.isPlayerDead && player.isPlayerControlled;

        // The cancel message ends a cancelled throw's presentation; this ends it as soon as the
        // cancel shows, on what the thrower's own throw cancels on: the library stops the throw clip
        // on a ladder or a special interact, and a slot change ends the throw.
        private static bool LooksCancelled(PlayerControllerB player, int itemSlot) =>
            player.isClimbingLadder ||
            player.inSpecialInteractAnimation ||
            player.currentItemSlot != itemSlot;

        /// <summary>
        /// One kind's clip timing from its manifest (<see cref="TryLoadManifest"/>), also on a peer
        /// that never registers the pack; the defaults while the manifest is missing.
        /// </summary>
        private static ThrowTiming TimingFor(ThrowableKind kind)
        {
            ThrowPack pack = PackFor(kind);
            TryLoadManifest(pack);
            return pack.Timing;
        }

        /// <summary>The sound as the throwable is readied: pin, ignite, or the quieter flare striker.</summary>
        private static void PlayArmSound(PlayerControllerB player, ThrowableKind kind)
        {
            if (kind == ThrowableKind.Molotov)
                PlayThrowableSound(player, MolotovContentAssets.LoadIgniteSound());
            else if (kind == ThrowableKind.Flare)
                PlayThrowableSound(
                    player,
                    WeaponSoundRegistry.GetEffectClip("flare_strike_ignite") ?? GrenadeContentAssets.LoadPinSound(),
                    FlareRules.HandSoundVolume);
            else
                PlayThrowableSound(player, GrenadeContentAssets.LoadPinSound());
        }

        private static void PlayThrowSound(PlayerControllerB player, ThrowableKind kind)
        {
            if (kind == ThrowableKind.Molotov)
                PlayThrowableSound(player, MolotovContentAssets.LoadThrowSound());
            else if (kind == ThrowableKind.Flare)
                PlayThrowableSound(
                    player,
                    WeaponSoundRegistry.GetEffectClip("flare_throw_whoosh") ?? GrenadeContentAssets.LoadThrowSound(),
                    FlareRules.HandSoundVolume);
            else
                PlayThrowableSound(player, GrenadeContentAssets.LoadThrowSound());
        }

        private static ThrowPack PackFor(ThrowableKind kind) =>
            ThrowableBodyThrowRules.UsesLighter(kind) ? MolotovPack : GrenadePack;

        private static void HideHandFlare(LocalThrow state)
        {
            if (state.HandFlare != null)
                state.HandFlare.gameObject.SetActive(false);
            state.HandFlare = null;
        }

        private static void RemoveLighter(LocalThrow state)
        {
            if (state.LighterProp != null)
            {
                state.LighterProp.SetActive(false);
                UnityEngine.Object.Destroy(state.LighterProp);
            }
            state.LighterProp = null;
        }

        private static bool TryPlayRetargetedThrow(
            PlayerControllerB player,
            ThrowableKind kind,
            bool fromItem,
            out InteractionAnimationHandle handle)
        {
            handle = InteractionAnimationHandle.Empty;
            ThrowPack pack = PackFor(kind);
            if (!EnsurePackRegistered(pack))
                return false;

            var request = new InteractionAnimationRequest
            {
                Player = player,
                PackId = pack.PackId,
                InteractionId = fromItem ? ThrowHoldRules.HeldInteractionId(pack.InteractionId) : pack.InteractionId,
            };
            if (LCInteractionAnimationAPI.TryStartInteraction(request, out handle, out string reason))
                return true;

            Plugin.Log?.LogWarning(pack.LogPrefix + " retargeted throw could not start: " + reason);
            return false;
        }

        private static void EnsurePacksRegistered()
        {
            EnsurePackRegistered(GrenadePack);
            EnsurePackRegistered(MolotovPack);
        }

        private static bool EnsurePackRegistered(ThrowPack pack)
        {
            if (pack.Registered)
                return true;
            if (Time.realtimeSinceStartup < pack.NextRegistrationAttemptAt)
                return false;

            pack.NextRegistrationAttemptAt = Time.realtimeSinceStartup + 2f;
            if (!TryLoadManifest(pack) || pack.ClipsUnavailable)
                return false;

            string hold = ThrowHoldRules.RewriteManifestForHold(pack.ManifestJson);
            var definition = new InteractionAnimationPackDefinition
            {
                PackId = pack.PackId,
                Version = Plugin.Version,
                AssetRootPath = PluginDirectory(),
                Interactions = new[]
                {
                    new InteractionAnimationDefinition
                    {
                        InteractionId = pack.InteractionId,
                        PresentationKind = InteractionAnimationPresentationKind.BodyWorld,
                        // The library's wall clock would end the session and drop the prop on the
                        // unheld schedule; the rewrite leaves both to the throw.
                        ManifestJson = hold,
                    },
                    new InteractionAnimationDefinition
                    {
                        InteractionId = ThrowHoldRules.HeldInteractionId(pack.InteractionId),
                        PresentationKind = InteractionAnimationPresentationKind.BodyWorld,
                        ManifestJson = ThrowHoldRules.RewriteHeldDraw(hold, pack.InteractionId),
                    },
                },
            };

            if (!LCInteractionAnimationAPI.TryRegisterInteractionPack(definition, out string reason))
            {
                if (string.Equals(
                    reason,
                    "pack_already_registered",
                    StringComparison.OrdinalIgnoreCase))
                {
                    pack.Registered = true;
                    return true;
                }

                Plugin.Log?.LogWarning(
                    pack.LogPrefix + " retargeted throw pack registration failed: " + reason);
                return false;
            }

            pack.Registered = true;
            Plugin.Log?.LogInfo(pack.LogPrefix + " registered retargeted " + pack.Noun + " throw pack.");
            return true;
        }

        /// <summary>
        /// Reads the pack's manifest text once per session and resolves its timing, arms layer and
        /// hand-prop name from it. False while the manifest is missing (warned once) or unreadable;
        /// the pack keeps the default timing and the next caller looks again. The molotov's timing
        /// comes from its clips (<see cref="TryResolveMolotovClipTiming"/>); without them the load
        /// logs one error and the pack stays on the vanilla stand-in and the default timing.
        /// </summary>
        private static bool TryLoadManifest(ThrowPack pack)
        {
            if (pack.ManifestJson != null)
                return true;

            string manifestPath = Path.Combine(PluginDirectory(), pack.ManifestFileName);
            if (!File.Exists(manifestPath))
            {
                if (!pack.MissingManifestLogged)
                {
                    pack.MissingManifestLogged = true;
                    Plugin.Log?.LogWarning(
                        pack.LogPrefix + " retargeted throw manifest not found: " + manifestPath +
                        "; the vanilla throw stands in.");
                }
                return false;
            }

            string json;
            try
            {
                json = File.ReadAllText(manifestPath);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning(
                    pack.LogPrefix + " retargeted throw manifest read failed: " + e.Message);
                return false;
            }

            pack.ManifestJson = json;
            pack.MissingManifestLogged = false;
            ThrowTiming timing;
            if (pack.Kind == ThrowableKind.Molotov)
            {
                pack.ClipsUnavailable = !TryResolveMolotovClipTiming(json, out timing, out string failure);
                if (pack.ClipsUnavailable)
                {
                    timing = ThrowHoldRules.MolotovFallbackTiming();
                    Plugin.Log?.LogError(
                        pack.LogPrefix + " first-person throw unavailable: " + failure +
                        "; the vanilla throw stands in.");
                }
            }
            else
            {
                timing = ThrowHoldRules.ResolveManifestTiming(json);
            }
            pack.Timing = timing;
            pack.ArmsLayerName = ThrowHoldRules.TryReadString(json, "firstPersonArmsLayer", out string layer)
                ? layer
                : null;
            pack.PropInstanceName =
                ThrowHoldRules.TryReadObjectString(json, "prop", "prefabName", out string prop) && prop.Length > 0
                    ? "Y4NGZ_" + prop + "_Instance"
                    : null;
            Plugin.Log?.LogInfo(
                $"{pack.LogPrefix} throw timing: ready {timing.Ready:F3} s, release {timing.Release:F3} s, " +
                $"ignite {timing.Ignite:F3} s, clip end {timing.ClipEnd:F3} s.");
            return true;
        }

        /// <summary>
        /// The molotov's timing from the manifest's <c>firstPersonClips</c> and the bundle's Draw and
        /// Throw lengths, with the Hold clip required too. False with the first missing key or clip,
        /// or the lengths that do not fit, for the one error line.
        /// </summary>
        private static bool TryResolveMolotovClipTiming(string json, out ThrowTiming timing, out string failure)
        {
            timing = default;
            if (!ThrowHoldRules.TryReadFirstPersonClips(json, out FirstPersonClipSet clips, out string missingKey))
            {
                failure = "manifest key '" + missingKey + "' is missing or invalid";
                return false;
            }

            AnimationClip draw = MolotovContentAssets.LoadAnimationClip(clips.Draw);
            if (draw == null)
            {
                failure = "clip '" + clips.Draw + "' (firstPersonClips.draw) is not in the bundle";
                return false;
            }
            if (MolotovContentAssets.LoadAnimationClip(clips.Hold) == null)
            {
                failure = "clip '" + clips.Hold + "' (firstPersonClips.hold) is not in the bundle";
                return false;
            }
            AnimationClip throwClip = MolotovContentAssets.LoadAnimationClip(clips.Throw);
            if (throwClip == null)
            {
                failure = "clip '" + clips.Throw + "' (firstPersonClips.throw) is not in the bundle";
                return false;
            }

            if (!ThrowHoldRules.TryResolveClipTiming(
                    draw.length,
                    throwClip.length,
                    clips.ThrowReleaseSeconds,
                    MolotovRules.IgniteSeconds,
                    out timing))
            {
                failure =
                    $"clip lengths do not fit (draw {draw.length:F3} s, throw {throwClip.length:F3} s, " +
                    $"firstPersonClips.throwReleaseSeconds {clips.ThrowReleaseSeconds:F3} s)";
                return false;
            }

            failure = null;
            return true;
        }

        private static string PluginDirectory()
        {
            return Path.GetDirectoryName(typeof(Plugin).Assembly.Location) ?? string.Empty;
        }

        private static void PlayVanillaThrow(PlayerControllerB player)
        {
            Animator animator = player?.playerBodyAnimator;
            if (animator == null)
                return;

            try
            {
                player.doingUpperBodyEmote =
                    Mathf.Max(player.doingUpperBodyEmote, ThrowHoldRules.VanillaThrowSeconds);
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

        private static void PlayThrowableSound(PlayerControllerB player, AudioClip clip, float volume = 0.85f)
        {
            if (player == null || clip == null)
                return;
            AudioSource source = player.itemAudio;
            if (source != null)
                source.PlayOneShot(clip, volume);
        }

        /// <summary>
        /// Everything one local throw must give back, held outside the iterator so the janitor can
        /// give it back on the iterator's behalf. Class, not struct: the janitor and the routine
        /// must observe the same <see cref="Cleaned"/> flag.
        /// </summary>
        private sealed class LocalThrow
        {
            internal PlayerControllerB Player;
            // Read once at begin, so the cancel can name the player after it is gone.
            internal ulong PlayerNetworkObjectId;
            // The kind this throw took, so an aborted reserve throw refunds that kind's reserve. Also
            // the kind every message of this throw names and the local copy spawns.
            internal ThrowableKind Kind;
            internal uint ThrowId;
            // The kind's clip timing, resolved once at begin (TimingFor).
            internal ThrowTiming Timing;
            // Ticked in place once per frame by the routine; read by LocalThrowReticleActive.
            internal ThrowHoldMachine Machine;
            // The selected slot and its item at begin (an item throw's own throwable). The stow keeps
            // both, so a change cancels.
            internal int ItemSlot;
            internal GrabbableObject SlotItem;
            // Thrown from SlotItem, a throwable item, not from the reserve: nothing was taken at the
            // start, the release takes one charge and a cancel refunds nothing.
            internal bool FromItem;
            // An item throw's box, read at the release (a charge left?) and at cleanup (was it the
            // last?); null for a reserve throw.
            internal AmmoPickupItem SourceBox;
            internal Action Refund;
            internal HeldThrowableDraw Draw;
            // The initiating control survives action suppression. The action supplies a
            // fallback for bindings that expose no active control on the starting frame.
            internal InputAction UseAction;
            internal InputControl HeldControl;
            // Grenade only: the arms layer state replayed while the key holds the ready pose; -1 = no
            // visual pin.
            internal int PinLayer = -1;
            internal int PinStateHash;
            internal float PinNormalizedTime;
            internal float DeadlineAt;
            internal Coroutine Routine;
            internal HeldItemStowHandle Stow;
            internal MeshRenderer[] HiddenPickup;
            internal List<InputAction> DisabledActions;
            internal InteractionAnimationHandle InteractionHandle;
            // The molotov's off-hand lighter on the local thrower's retargeted throw; Cleanup removes it.
            internal GameObject LighterProp;
            internal Transform HandFlare;
            // Why the routine ended (an abort reason or "completed"), for its cleanup line.
            internal string EndReason;
            // The start request went out, so the peers stowed the item: a cancel must follow.
            internal bool StartSent;
            internal bool StartConfirmed;
            // The molotov's Throw trigger went (SendThrowTrigger); once per throw.
            internal bool ThrowTriggerSent;
            // DebugTools third person: the body plays the throw remote observers see, the
            // throwable's third-person pack (BodyPresentation) or vanilla PullGrenadePin at the
            // release. Set at the clip start or by a mid-throw hand-over (HandThrowToBodyGesture).
            internal bool BodyGesture;
            // The body's third-person pack while it runs; null on its fallback. Cleanup stops it.
            internal ThrowableThirdPersonPresentation BodyPresentation;
            // Time.time at the release event that played the body throw; the throw's finish waits
            // BodyThrowSeconds past it.
            internal float GestureStartedAt;
            // The hold machine emitted Finish; a body-gesture throw may still be waiting out its tail.
            internal bool FinishPending;
            internal bool ReleaseRequested;
            internal bool Rejected;
            internal bool Released;
            internal bool Cleaned;
        }

        private readonly struct ServerThrowTicket
        {
            internal readonly uint ThrowId;
            // From the start request, checked by IsKnownKind; the release spawns this kind.
            internal readonly ThrowableKind Kind;
            // Started while throwables were inventory items: the release takes its charge from the
            // thrower's item (AmmoPickupNet.TrySpendThrowOnHost); a reserve throw's never does.
            internal readonly bool FromItem;
            internal readonly float ExpiresAt;

            internal readonly ulong Owner;

            // Remember the last ID through the round, so a delayed Start cannot revive a
            // consumed or cancelled throw. One entry per player, cleared at every round reset.
            internal ServerThrowTicket Closed() => new ServerThrowTicket(Owner, ThrowId, Kind, FromItem, -1f);

            internal ServerThrowTicket(ulong owner, uint throwId, ThrowableKind kind, bool fromItem, float expiresAt)
            {
                Owner = owner;
                ThrowId = throwId;
                Kind = kind;
                FromItem = fromItem;
                ExpiresAt = expiresAt;
            }
        }

        /// <summary>A remote player's running throw presentation, shared with its routine.</summary>
        private sealed class RemotePresentation
        {
            internal readonly uint ThrowId;
            // Set by this throw's release: the host's AcceptRelease or a client's release broadcast.
            internal bool Released;
            // Set by a newer start for the same player, this throw's cancel or a reset; the routine
            // ends on its next frame.
            internal bool Superseded;
            // The routine's stow, so a cancel can hand the item back without waiting for that frame.
            internal HeldItemStowHandle Stow;
            internal MeshRenderer[] HiddenPickup;
            // The routine's third-person pack as of its last frame (null on the vanilla path), so a
            // cancel ends it before handing the item back.
            internal ThrowableThirdPersonPresentation Body;

            internal float DeadlineAt;

            internal RemotePresentation(uint throwId)
            {
                DeadlineAt = Time.time + ThrowHoldRules.RemotePresentationTimeoutSeconds;
                ThrowId = throwId;
            }
        }

        /// <summary>
        /// One kind's retargeted throw pack and its registration state: registered once per
        /// session (forgotten at disconnect), a missing manifest warned once, a failed attempt
        /// retried at most every two seconds.
        /// </summary>
        private sealed class ThrowPack
        {
            internal readonly ThrowableKind Kind;
            internal readonly string PackId;
            internal readonly string InteractionId;
            internal readonly string ManifestFileName;
            internal readonly string LogPrefix;
            internal readonly string Noun;
            internal bool Registered;
            internal bool MissingManifestLogged;
            internal float NextRegistrationAttemptAt;
            // The manifest text, read once per session (TryLoadManifest), and what was resolved from it.
            internal string ManifestJson;
            internal ThrowTiming Timing;
            internal string ArmsLayerName;
            // The library's name for the hand prop instance: "Y4NGZ_" + body.prop.prefabName + "_Instance".
            internal string PropInstanceName;
            internal bool ArmsLayerWarned;
            // Molotov: the manifest's first-person clips are missing or do not fit, so the pack never
            // registers and every throw is the vanilla stand-in (logged once at the load).
            internal bool ClipsUnavailable;
            internal bool ThrowTriggerWarned;

            internal ThrowPack(
                ThrowableKind kind,
                string packId,
                string interactionId,
                string manifestFileName,
                string logPrefix,
                string noun)
            {
                Kind = kind;
                Timing = kind == ThrowableKind.Molotov
                    ? ThrowHoldRules.MolotovFallbackTiming()
                    : ThrowHoldRules.DefaultTiming();
                PackId = packId;
                InteractionId = interactionId;
                ManifestFileName = manifestFileName;
                LogPrefix = logPrefix;
                Noun = noun;
            }

            internal void Reset()
            {
                Registered = false;
                MissingManifestLogged = false;
                NextRegistrationAttemptAt = 0f;
            }
        }
    }
}

#pragma warning restore Harmony003
