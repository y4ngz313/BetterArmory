using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using GameNetcodeStuff;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Banks vanilla shotgun shells already in the local player's slots into the shared
    /// ShotgunShells reserve while this player's shared shell pool is on (#680): shells grabbed
    /// before the pool was switched on, or by a route that bypassed BeginGrabObject. World shells
    /// take the collect path instead (<see cref="AmmoPickupNet"/>), and a save brings hotbar shells
    /// back as world items, so this only ever sees a live session's slots.
    ///
    /// <b>Authority.</b> Owner-local, like the reserve. The shell leaves through vanilla's own
    /// owner -> DestroyItemInSlotServerRpc -> DestroyItemInSlotClientRpc chain
    /// (PlayerControllerB.cs:7072-7139), the call vanilla's reload makes for a hotbar shell
    /// (ShotgunItem.cs:519), and the host despawns it for everyone (PlayerControllerB.cs:7191-7194).
    /// The owner clears its own slot synchronously (PlayerControllerB.cs:7081,7183-7190), so the
    /// rounds bank only once that slot reads empty: a destroy that did not happen never mints rounds.
    /// The shell in hand and a belt shell while anything is held wait for a slot switch, so the
    /// destroy never takes vanilla's held-item branch (PlayerControllerB.cs:7153-7182).
    /// </summary>
    internal static class VanillaShellConversion
    {
        private const float IntervalSeconds = 0.5f;

        // Vanilla's slot index for ItemOnlySlot (PlayerControllerB.cs:7076,7152).
        private const int ItemOnlySlotIndex = 50;

        private static readonly ConvertedShellLedger Ledger = new ConvertedShellLedger();
        private static float _nextTickAt = float.NegativeInfinity;
        private static bool _failureLogged;

        /// <summary>
        /// Converts at most one held shell per call, and runs at most every half second of unscaled
        /// time. Called for the local player only.
        /// </summary>
        internal static void Tick(PlayerControllerB local)
        {
            float now = Time.unscaledTime;
            if (now < _nextTickAt)
                return;
            _nextTickAt = now + IntervalSeconds;

            try
            {
                // Pool off: no conversion and no reserve read.
                if (!VanillaShotgunShells.SharedPool)
                    return;

                if (local == null || !local.IsOwner)
                    return;

                NetworkManager manager = NetworkManager.Singleton;
                if (manager == null || !manager.IsListening || manager.ShutdownInProgress)
                    return;

                int room = AmmoReserve.RoomFor(WeaponAmmoType.ShotgunShells);
                bool stockReloadInProgress = local.currentlyHeldObjectServer is ShotgunItem held && held.isReloading;
                bool playerBusy = local.isGrabbingObjectAnimation || local.inSpecialInteractAnimation
                    || local.activatingItem || local.throwingObject || local.isPlayerDead || !local.isPlayerControlled;

                GrabbableObject[] slots = local.ItemSlots;
                if (slots != null)
                {
                    for (int i = 0; i < slots.Length; i++)
                    {
                        if (TryConvert(local, i, slots[i], room, stockReloadInProgress, playerBusy))
                            return;
                    }
                }

                TryConvert(local, ItemOnlySlotIndex, local.ItemOnlySlot, room, stockReloadInProgress, playerBusy);
            }
            catch (Exception e)
            {
                if (!_failureLogged)
                {
                    _failureLogged = true;
                    Plugin.Log?.LogWarning($"[Y4NGZAmmo] Held vanilla shell conversion failed safely: {e}");
                }
            }
        }

        /// <summary>Called on disconnect beside <see cref="AmmoPickupNet.Reset"/>: network ids are
        /// only unique within one session.</summary>
        internal static void Reset()
        {
            Ledger.Clear();
            _nextTickAt = float.NegativeInfinity;
        }

        /// <summary>True when this slot's shell was handed to vanilla's destroy, which ends the tick.</summary>
        private static bool TryConvert(PlayerControllerB local, int slot, GrabbableObject item,
            int room, bool stockReloadInProgress, bool playerBusy)
        {
            if (item == null || !VanillaShotgunShells.IsMatchingShell(item))
                return false;

            NetworkObject networkObject = item.NetworkObject;
            if (networkObject == null || !networkObject.IsSpawned)
                return false;

            // Vanilla's destroy takes its held-item branch for the slot in hand (throw animation,
            // DiscardItemOnClient; PlayerControllerB.cs:7155-7181), and while anything is held it
            // indexes the hotbar icons with the slot (:7169-7172), which throws for the belt's 50.
            // Leave both, unclaimed, until a slot switch.
            if (local.isHoldingObject && (slot == local.currentItemSlot || slot == ItemOnlySlotIndex))
                return false;

            ulong id = networkObject.NetworkObjectId;
            if (!VanillaShellRules.ShouldConvertHeldShell(Ledger.Contains(id), room, stockReloadInProgress, playerBusy)
                || !Ledger.TryClaim(id))
            {
                return false;
            }

            // Destroy first, bank second. A destroy that left the slot full keeps its claim, so that
            // shell stays a plain vanilla shell instead of minting rounds every tick; a confirmed one
            // releases it, since Netcode recycles NetworkObjectIds within a session.
            local.DestroyItemInSlotAndSync(slot);
            if (SlotItem(local, slot) != null)
            {
                Plugin.Log?.LogWarning(
                    $"[Y4NGZAmmo] The vanilla shotgun shell in slot {slot} was not destroyed; nothing banked.");
                return true;
            }

            Ledger.Release(id);
            ClearSlotIcon(slot);
            Plugin.Log?.LogInfo($"[Y4NGZAmmo] Converted the vanilla shotgun shell in slot {slot} into reserve.");
            AmmoPickupNet.BankVanillaShell();
            return true;
        }

        /// <summary>
        /// Vanilla's destroy blanks the slot's hotbar icon only while something is held
        /// (PlayerControllerB.cs:7153-7172); with empty hands the destroyed item's icon would stay on
        /// an empty slot. Called after <c>DestroyItemInSlotAndSync</c> here and for a loaded ammo box
        /// (<see cref="AmmoPickupNet"/>). Idempotent when vanilla already blanked it.
        /// </summary>
        internal static void ClearSlotIcon(int slot)
        {
            HUDManager hud = HUDManager.Instance;
            if (hud == null)
                return;

            if (slot == ItemOnlySlotIndex)
            {
                if (hud.itemOnlySlotIcon != null)
                    hud.itemOnlySlotIcon.enabled = false;
            }
            else if (hud.itemSlotIcons != null && slot < hud.itemSlotIcons.Length && hud.itemSlotIcons[slot] != null)
            {
                hud.itemSlotIcons[slot].enabled = false;
            }
        }

        private static GrabbableObject SlotItem(PlayerControllerB local, int slot) =>
            slot == ItemOnlySlotIndex ? local.ItemOnlySlot : local.ItemSlots[slot];
    }

    /// <summary>
    /// Keeps vanilla's grab coroutine safe when the object it is grabbing is destroyed under it
    /// (#680). A player grabs through vanilla (PlayerControllerB.cs:2347-2400) while another
    /// player's collect reaches the host first: a vanilla shell grabbed by a player whose shared
    /// shell pool is off, or an ammo box one player grabs while another player's left click loads
    /// it from the ground. The host claims and despawns the object (<see cref="AmmoPickupNet"/>), and the late
    /// GrabObjectServerRpc finds no object and answers <c>GrabObjectClientRpc(false)</c>
    /// (PlayerControllerB.cs:2529-2545), which sets <c>grabInvalidated</c> on the grabber without
    /// looking at the object (:2632-2637). Until that refusal lands, vanilla's wait loop
    /// (:2413-2416) throws on the destroyed object: with empty hands at :2413 (it compares equal to
    /// the null <c>currentlyHeldObjectServer</c>, whose <c>wasOwnerLastFrame</c> is then read),
    /// holding something at :2420 (<c>currentlyGrabbingObject.name</c>, after the loop exits at
    /// :2417-2419). The coroutine would die before :2447, leaving <c>isGrabbingObjectAnimation</c>
    /// true, which blocks every later interact (:2333), and the carry weight raised (:2381).
    ///
    /// So the prefix does vanilla's waiting without vanilla's reads: each frame before the refusal
    /// it yields null, as the loop does, and leaves <c>isGrabbingObjectAnimation</c> set, so no new
    /// grab can start (:2333) and reset the flag (:2359) for the refusal to land on. Once the
    /// refusal has set <c>grabInvalidated</c> it runs vanilla's invalidated-grab branch, which
    /// consumes the flag (:2419), and ends. A refusal that never comes (host gone, network shut
    /// down) ends the grab the same way after <see cref="RefusalWaitSeconds"/>. The prefix acts only
    /// before the grab is validated (:2453) and only on a destroyed object, where vanilla would throw;
    /// every other step runs vanilla untouched and allocates nothing.
    /// </summary>
    [HarmonyPatch]
    internal static class VanillaShellGrabRacePatch
    {
        private const float RefusalWaitSeconds = 3f;

        // Unscaled time each stalled iterator first waited; an entry dies with its iterator.
        private static readonly ConditionalWeakTable<object, StrongBox<float>> WaitStarts =
            new ConditionalWeakTable<object, StrongBox<float>>();

        private static MethodBase _moveNext;
        private static FieldInfo _player;
        private static FieldInfo _current;
        private static bool _failureLogged;

        private static bool Prepare() => Resolve();

        private static MethodBase TargetMethod() => _moveNext;

        /// <summary>Resolves the iterator's MoveNext and its <c>&lt;&gt;4__this</c> and
        /// <c>&lt;&gt;2__current</c> fields once; a game update that renames any of them skips this
        /// patch instead of aborting PatchAll.</summary>
        private static bool Resolve()
        {
            if (_moveNext != null && _player != null && _current != null)
                return true;

            MethodInfo grab = AccessTools.Method(typeof(PlayerControllerB), "GrabObject");
            MethodInfo moveNext = grab != null ? AccessTools.EnumeratorMoveNext(grab) : null;
            FieldInfo player = moveNext != null ? AccessTools.Field(moveNext.DeclaringType, "<>4__this") : null;
            FieldInfo current = moveNext != null ? AccessTools.Field(moveNext.DeclaringType, "<>2__current") : null;
            if (player == null || current == null)
            {
                Plugin.Log?.LogWarning(
                    "[Y4NGZAmmo] PlayerControllerB.GrabObject's iterator was not found; a grab that loses " +
                    "its item to a collect is left to vanilla.");
                return false;
            }

            _moveNext = moveNext;
            _player = player;
            _current = current;
            return true;
        }

        [HarmonyPrefix]
        private static bool MoveNext_Prefix(object __instance, ref bool __result)
        {
            string ending;
            try
            {
                PlayerControllerB player = _player.GetValue(__instance) as PlayerControllerB;
                if (player == null || player.grabbedObjectValidated)
                    return true;

                // Destroyed, not merely unset: vanilla's own null would already have thrown at :2408.
                GrabbableObject grabbing = player.currentlyGrabbingObject;
                if (ReferenceEquals(grabbing, null) || grabbing != null)
                    return true;

                float now = Time.unscaledTime;
                if (!WaitStarts.TryGetValue(__instance, out StrongBox<float> since))
                {
                    since = new StrongBox<float>(now);
                    WaitStarts.Add(__instance, since);
                }

                NetworkManager manager = NetworkManager.Singleton;
                bool networkDown = manager == null || !manager.IsListening || manager.ShutdownInProgress;
                bool timedOut = now - since.Value >= RefusalWaitSeconds;
                if (!player.grabInvalidated && !networkDown && !timedOut)
                {
                    // Vanilla's wait loop (:2413-2416) without its reads: resume next frame.
                    _current.SetValue(__instance, null);
                    __result = true;
                    return false;
                }

                ending = player.grabInvalidated ? "after the host refused it"
                    : networkDown ? "because the network stopped"
                    : $"after {RefusalWaitSeconds:0} s without the host's refusal";
                WaitStarts.Remove(__instance);
                FinishInvalidatedGrab(player, grabbing);
            }
            catch (Exception e)
            {
                if (!_failureLogged)
                {
                    _failureLogged = true;
                    Plugin.Log?.LogWarning($"[Y4NGZAmmo] Ending a grab whose item was despawned failed; vanilla runs: {e}");
                }
                return true;
            }

            Plugin.Log?.LogInfo($"[Y4NGZAmmo] A grab lost its item to a despawn; ended it {ending}, as vanilla ends an invalidated grab.");
            __result = false;
            return false;
        }

        /// <summary>
        /// Vanilla's invalidated-grab branch (PlayerControllerB.cs:2419,2438-2449) without its reads
        /// of the destroyed object's native side (:2420-2437). <c>itemProperties</c> is a managed
        /// field the destroyed wrapper keeps.
        /// </summary>
        private static void FinishInvalidatedGrab(PlayerControllerB player, GrabbableObject grabbing)
        {
            Item properties = grabbing.itemProperties;
            player.grabInvalidated = false;
            player.twoHanded = false;
            // Given no item, SetSpecialGrabAnimationBool falls back to currentlyGrabbingObject and reads
            // only its itemProperties (PlayerControllerB.cs:2468-2491); without them only its Grab write
            // is safe.
            if (properties != null)
                player.SetSpecialGrabAnimationBool(setTrue: false);
            else if (player.IsOwner)
                player.playerBodyAnimator.SetBool("Grab", false);
            if (player.currentlyHeldObjectServer != null)
                player.playerBodyAnimator.SetBool("Grab", true);
            player.playerBodyAnimator.SetBool("GrabInvalidated", true);
            float weight = properties != null ? properties.weight : 1f;
            player.carryWeight = Mathf.Clamp(player.carryWeight - (weight - 1f), 1f, 10f);
            StartOfRound round = StartOfRound.Instance;
            if (round != null)
                round.SendChangedWeightEvent();
            player.isGrabbingObjectAnimation = false;
            player.currentlyGrabbingObject = null;
            player.queueDiscardObject = false;
        }
    }
}
