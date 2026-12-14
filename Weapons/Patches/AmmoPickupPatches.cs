using System;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Y4NGZUpgrades.Weapons.Patches
{
    /// <summary>
    /// One rule for a Better Armory ammo box. The grab key is vanilla's grab: the box takes a hotbar
    /// slot like any item, under vanilla's hands-full and inventory-full rules. Left click loads a
    /// box into the local reserve while its family has room
    /// (<see cref="AmmoPickupCollectModel.CanLoad"/>), from the ground
    /// (<see cref="AmmoPickupNet.RequestCollect"/>) or from the hand
    /// (<see cref="AmmoPickupNet.RequestLoad"/>); the host judges both. The held item never gets a
    /// left click on a ground box, whether the box loads or the reserve is full. A full reserve
    /// shows no pop-up: the hover and the held tip say so. A box configured to grant nothing is
    /// ordinary scrap, and so is a box whose family is kept as inventory items
    /// (<see cref="AmmoStorage.UsesInventory"/>): vanilla's hover, its held tip says what it holds,
    /// and reloads spend it from the slot. A matching vanilla shotgun shell on this player's shared
    /// shell pool keeps its own route: the grab key banks it.
    /// </summary>
    [HarmonyPatch]
    internal static class AmmoPickupPatches
    {
        // Vanilla's own grab labels (PlayerControllerB.cs:7879,7883). A vanilla shell shows one of
        // them, so the hover check also opens for them while the shared shell pool is on (#680).
        private const string VanillaGrabTip = "Grab : [E]";
        private const string VanillaBeltTip = "Equip to belt : [E]";

        // Vanilla BeginGrabObject's literals: the room-collider mask for the line-of-sight test,
        // the layer it never grabs from, and the sinking depth past which a grab is refused.
        private const int RoomMask = 1073741824;
        private const int UngrabbableLayer = 8;
        private const float MaxSinkingValue = 0.73f;

        private static bool _hoverFailureLogged;
        private static bool _clickFailureLogged;

        // A left-click press a ground box took, from that press until its release or the next press.
        private static bool _usePressTaken;

        // The last hover prompt and what it was built from. The crosshair rests on one box for many
        // frames, so the label is rebuilt only when one of these changes. A null config is the
        // vanilla-shell prompt.
        private static string _prompt;
        private static AmmoPickupConfig _promptConfig;
        private static int _promptAmount;
        private static bool _promptCanLoad;
        private static bool _promptHotbarFull;
        private static bool _promptHandsFull;
        private static string _promptGrabKey;
        private static string _promptLoadKey;

        // The box whose held tip was written last, and that text. A count change rewrites the
        // tip only while that box is in the local player's hands and the text changes.
        private static GrabbableObject _tipBox;
        private static AmmoPickupItem _tipPickup;
        private static string _shownHeldTip;

        static AmmoPickupPatches() => AmmoStorage.Changed += RefreshHeldTip;

        /// <summary>True from a left-click press a ground box took until its release. The chainsaw's
        /// own rev action, on the same default button, reads it, so that press never revs the saw.</summary>
        internal static bool UsePressTaken => _usePressTaken;

        /// <summary>
        /// The grab key on an ammo pickup. A Better Armory box keeps vanilla's grab, refused only for
        /// a box this host already claimed for a collect or a load
        /// (<see cref="AmmoPickupItem.ConsumptionStarted"/>, set only on the host, so clients are
        /// unaffected). A matching vanilla shotgun shell banks into the reserve instead while this
        /// player's shared shell pool is on (<see cref="VanillaShellRules.RoutePickup"/>).
        /// Priority.Low puts this after NativeFistsPatch and FieldOperationsTabletPatch. HarmonyX runs
        /// every prefix even after one has returned false, and <paramref name="__runOriginal"/>
        /// carries the verdict of those that ran first, so a punch in progress or an open tablet
        /// still blocks the shell collect, and a fist pose is interrupted first as it is for any grab.
        /// <c>twoHanded</c> is read and written by other prefixes here and is never touched by this
        /// one.
        /// </summary>
        [HarmonyPatch(typeof(PlayerControllerB), "BeginGrabObject")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        private static bool BeginGrabObject_Prefix(PlayerControllerB __instance, bool __runOriginal)
        {
            if (!__runOriginal)
                return false;

            AmmoPickupItem pickup;
            GrabbableObject grabbable;
            bool collectable;
            AmmoPickupRoute route;
            try
            {
                if (!IsLocalPlayer(__instance))
                    return true;
                pickup = FindAmmoTarget(__instance, out grabbable, out collectable);
                route = VanillaShellRules.RoutePickup(
                    pickup != null, VanillaShotgunShells.IsMatchingShell(grabbable), VanillaShotgunShells.SharedPool);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Ammo target lookup failed; vanilla grab runs: {e.Message}");
                return true;
            }

            if (route == AmmoPickupRoute.VanillaShellToReserve)
                return CollectVanillaShell(grabbable, collectable);

            return route == AmmoPickupRoute.Vanilla || !pickup.ConsumptionStarted;
        }

        /// <summary>
        /// The grab key on a matching vanilla shotgun shell while this player's shared shell pool is
        /// on: the same grab gate and host request as a box collect, and nothing while the shells
        /// reserve is full. The shell never enters a slot, so vanilla's grab is skipped whatever
        /// happens here.
        /// </summary>
        private static bool CollectVanillaShell(GrabbableObject grabbable, bool collectable)
        {
            try
            {
                if (!collectable || AmmoStorage.RoomFor(WeaponAmmoType.ShotgunShells) <= 0)
                    return false;

                AmmoPickupNet.RequestCollect(grabbable);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Vanilla shell collect failed safely; the shell stays in the world: {e}");
            }
            return false;
        }

        /// <summary>
        /// Left click on a Better Armory box on the ground (<see cref="IsLoadableBox"/>) where the
        /// game would accept a left click: not in a special menu (vanilla's own refusal,
        /// PlayerControllerB.cs:1799), not within 0.075 s of a slot switch (PlayerControllerB.cs:1810),
        /// not while a plugin that locks interaction holds <c>disableInteract</c> (vanilla's interact
        /// triggers refuse while it is set, PlayerControllerB.cs:2229, and a left click on a box is that
        /// kind of world interaction) and past the player gates of vanilla's <c>CanUseItem</c>
        /// (PlayerControllerB.cs:1827-1850, mirrored by <see cref="ChainsawInput.CanRevNow"/>). A box
        /// whose family has room loads through the host
        /// (<see cref="AmmoPickupNet.RequestCollect"/>); a full reserve loads nothing, and a held
        /// Better Armory weapon plays its dry click (<see cref="AmmoPickupCollectModel.GroundClick"/>).
        /// Either way the press is taken as the use vanilla would have run: build mode is cancelled
        /// first, as before every use vanilla accepts (PlayerControllerB.cs:1812), vanilla's
        /// <c>UseItemOnClient</c> (PlayerControllerB.cs:1813) never runs for it, and its release is
        /// kept from the held item too (<see cref="ActivateItem_canceled_Prefix"/>).
        ///
        /// <b>Harmony order.</b> HarmonyX runs every prefix in priority order and ANDs each result into
        /// run-original: a later prefix cannot undo a false, but it still runs. Priority.High puts this
        /// after a Priority.First prefix that captures the button (the drone pilot of another
        /// plugin), whose refusal arrives here as <paramref name="__runOriginal"/> false and leaves
        /// the press alone, and before Normal-priority prefixes that act on the press themselves
        /// (another plugin's punch with empty hands). Those read <c>context.performed</c>, not
        /// run-original, so a taken press also sets <paramref name="context"/> to the default
        /// context, whose <c>performed</c> is false. The ref parameter is the original's own
        /// argument, so every later prefix and the original see no press.
        /// </summary>
        [HarmonyPatch(typeof(PlayerControllerB), "ActivateItem_performed")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.High)]
        private static bool ActivateItem_performed_Prefix(
            PlayerControllerB __instance, ref InputAction.CallbackContext context, bool __runOriginal)
        {
            if (!IsLocalPlayer(__instance))
                return true;

            _usePressTaken = false;
            if (!__runOriginal || !context.performed)
                return true;

            try
            {
                AmmoPickupItem pickup = FindAmmoTarget(__instance, out GrabbableObject grabbable, out bool collectable);
                bool hovered = IsLoadableBox(pickup, collectable);
                bool accepted = !__instance.inSpecialMenu && !(__instance.timeSinceSwitchingSlots < 0.075f)
                    && !__instance.disableInteract && ChainsawInput.CanRevNow(__instance);
                GrabbableObject held = __instance.isHoldingObject ? __instance.currentlyHeldObjectServer : null;
                AmmoGroundClick click = AmmoPickupCollectModel.GroundClick(hovered, accepted,
                    hovered ? AmmoStorage.RoomFor(pickup.Config.AmmoType) : 0,
                    WeaponHolderReconciliation.IsArmoryWeapon(held));
                if (click == AmmoGroundClick.PassOn)
                    return true;

                ShipBuildModeManager buildMode = ShipBuildModeManager.Instance;
                if (buildMode != null)
                    buildMode.CancelBuildMode();

                if (click == AmmoGroundClick.Load)
                    AmmoPickupNet.RequestCollect(grabbable);
                else if (click == AmmoGroundClick.SwallowWithSafetyClick)
                    PlaySafetyClick(held);
            }
            catch (Exception e)
            {
                if (!_clickFailureLogged)
                {
                    _clickFailureLogged = true;
                    Plugin.Log?.LogWarning($"[Y4NGZAmmo] Ammo box click failed; the held item gets the press: {e.Message}");
                }
                return true;
            }

            _usePressTaken = true;
            context = default;
            return false;
        }

        /// <summary>
        /// The release of a press a ground box took never reaches the held item either: vanilla
        /// passes it to a hold-to-use item (PlayerControllerB.cs:1818-1825). A press that started
        /// anywhere else is left alone, even when it is released over a box.
        /// </summary>
        [HarmonyPatch(typeof(PlayerControllerB), "ActivateItem_canceled")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.High)]
        private static bool ActivateItem_canceled_Prefix(PlayerControllerB __instance)
        {
            if (!_usePressTaken || !IsLocalPlayer(__instance))
                return true;

            _usePressTaken = false;
            return false;
        }

        /// <summary>
        /// The held Better Armory weapon's own click for a press a full reserve swallowed, on this
        /// machine only: a native weapon's dry-fire click (<see cref="Y4NGZWeaponBase.PlayDryFireClick"/>),
        /// or vanilla's safety click on a cloned shotgun (ShotgunItem.cs:152-155). The Flamethrower
        /// clone and a weapon with no clip stay silent.
        /// </summary>
        private static void PlaySafetyClick(GrabbableObject held)
        {
            if (held is Y4NGZWeaponBase native)
            {
                native.PlayDryFireClick();
            }
            else if (held is ShotgunItem clone && clone.GetComponent<FlamethrowerStreamDriver>() == null
                && clone.gunAudio != null && clone.gunSafetySFX != null)
            {
                clone.gunAudio.PlayOneShot(clone.gunSafetySFX);
            }
        }

        /// <summary>
        /// Left click with an ammo box in hand. A throwable kept as an inventory item
        /// (<see cref="AmmoStorage.UsesInventory"/>) is thrown from the hand
        /// (<see cref="GrenadeThrowPatches.TryBeginItemThrow"/>). Any other box asks the host to load
        /// it into the holder's reserve (<see cref="AmmoPickupNet.RequestLoad"/>) while its family has
        /// room (<see cref="AmmoPickupCollectModel.CanLoad"/>); with none it does nothing, and the held
        /// tip already says so. A firearm box kept as an inventory item has no room
        /// (<see cref="AmmoStorage.RoomFor"/>), so it never loads. The box keeps
        /// <c>syncUseFunction</c> off, so this runs on the holder only.
        /// </summary>
        [HarmonyPatch(typeof(GrabbableObject), nameof(GrabbableObject.ItemActivate))]
        [HarmonyPostfix]
        private static void ItemActivate_Postfix(GrabbableObject __instance, bool buttonDown)
        {
            if (!buttonDown || !(__instance is PhysicsProp))
                return;

            try
            {
                AmmoPickupItem pickup = __instance.GetComponent<AmmoPickupItem>();
                if (pickup == null || !__instance.IsOwner || !IsLocalPlayer(__instance.playerHeldBy))
                    return;

                AmmoPickupConfig config = pickup.Config;
                if (config.IsThrowable && AmmoStorage.UsesInventory(config.AmmoType))
                {
                    GrenadeThrowPatches.TryBeginItemThrow(__instance.playerHeldBy, __instance, pickup);
                    return;
                }

                if (config.RoundsGranted <= 0 || !AmmoPickupCollectModel.CanLoad(AmmoStorage.RoomFor(config.AmmoType)))
                    return;

                AmmoPickupNet.RequestLoad(__instance);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Held ammo box use failed safely; the box stays in hand: {e}");
            }
        }

        /// <summary>
        /// The local player cannot put a box on the Company counter while its load is in flight
        /// (<see cref="AmmoPickupNet.IsLoadInFlight"/>). The host has already claimed it, so it would
        /// both bank and sell. The click does nothing until the load finishes.
        /// </summary>
        [HarmonyPatch(typeof(DepositItemsDesk), nameof(DepositItemsDesk.PlaceItemOnCounter))]
        [HarmonyPrefix]
        private static bool PlaceItemOnCounter_Prefix(PlayerControllerB playerWhoTriggered)
        {
            try
            {
                if (!IsLocalPlayer(playerWhoTriggered))
                    return true;

                GrabbableObject held = playerWhoTriggered.currentlyHeldObjectServer;
                return held == null || held.GetComponent<AmmoPickupItem>() == null || !AmmoPickupNet.IsLoadInFlight(held);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Counter check for a loading box failed; vanilla placement runs: {e.Message}");
                return true;
            }
        }

        /// <summary>
        /// Every peer: a switch that leaves the hands empty clears the player's
        /// <c>twoHandedAnimation</c>. Vanilla's empty-slot branch of <c>SwitchToItemSlot</c> clears
        /// <c>twoHanded</c> but not this flag, and a box, tank or rocket held with both arms keeps
        /// <c>twoHanded</c> false, so the player can scroll from it to an empty slot; the flag left
        /// set would stop vanilla's damage flinch, and any pose that reads it, while empty-handed.
        /// </summary>
        [HarmonyPatch(typeof(PlayerControllerB), "SwitchToItemSlot", new Type[] { typeof(int), typeof(GrabbableObject) })]
        [HarmonyPostfix]
        private static void SwitchToItemSlot_Postfix(PlayerControllerB __instance) =>
            ClearTwoArmFlagWhenEmptyHanded(__instance);

        /// <summary>
        /// Every peer: a death without a body empties the dead player's hands on the other peers
        /// without <c>DropAllHeldItems</c>, and vanilla's revive does not reset
        /// <c>twoHandedAnimation</c>, so it is cleared here once the hands are empty.
        /// </summary>
        [HarmonyPatch(typeof(PlayerControllerB), "KillPlayerClientRpc")]
        [HarmonyPostfix]
        private static void KillPlayerClientRpc_Postfix(int playerId)
        {
            PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
            if (players != null && playerId >= 0 && playerId < players.Length)
                ClearTwoArmFlagWhenEmptyHanded(players[playerId]);
        }

        private static void ClearTwoArmFlagWhenEmptyHanded(PlayerControllerB player)
        {
            if (player != null && player.currentlyHeldObjectServer == null)
                player.twoHandedAnimation = false;
        }

        /// <summary>
        /// The held box's control tip, written into its one-line <c>toolTips</c> before vanilla
        /// shows them (on the owner, at grab and at equip; a box is a plain PhysicsProp, which does
        /// not override this): <see cref="AmmoPickupCollectModel.HeldTip"/> with the player's use
        /// key, <see cref="AmmoPickupCollectModel.InventoryHeldTip"/> for a box kept as an inventory
        /// item, or nothing for a box that grants no rounds.
        /// </summary>
        [HarmonyPatch(typeof(GrabbableObject), nameof(GrabbableObject.SetControlTipsForItem))]
        [HarmonyPrefix]
        private static void SetControlTipsForItem_Prefix(GrabbableObject __instance)
        {
            if (!(__instance is PhysicsProp))
                return;

            try
            {
                AmmoPickupItem pickup = __instance.GetComponent<AmmoPickupItem>();
                string[] tips = __instance.itemProperties != null ? __instance.itemProperties.toolTips : null;
                if (pickup == null || tips == null || tips.Length == 0 || !IsLocalPlayer(__instance.playerHeldBy))
                    return;

                _tipBox = __instance;
                _tipPickup = pickup;
                _shownHeldTip = HeldTip(pickup);
                tips[0] = _shownHeldTip;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Held box tip failed safely; vanilla's tip shows: {e.Message}");
            }
        }

        /// <summary>
        /// <see cref="AmmoStorage.Changed"/>: rewrites the held box's tip on control-tip line 1
        /// (line 0 is vanilla's "Drop ... : [G]") when a fill or a spend changes what it says, and
        /// only while that box is in the local player's hands.
        /// </summary>
        private static void RefreshHeldTip()
        {
            GrabbableObject box = _tipBox;
            if (box == null)
                return;

            try
            {
                PlayerControllerB holder = box.playerHeldBy;
                HUDManager hud = HUDManager.Instance;
                if (!IsLocalPlayer(holder) || holder.currentlyHeldObjectServer != box || box.isPocketed
                    || hud == null || hud.controlTipLines == null || hud.controlTipLines.Length < 2)
                {
                    return;
                }

                string text = HeldTip(_tipPickup);
                if (string.Equals(text, _shownHeldTip, StringComparison.Ordinal))
                    return;

                _shownHeldTip = text;
                hud.ChangeControlTip(1, text);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZAmmo] Held box tip refresh failed safely: {e.Message}");
            }
        }

        private static string HeldTip(AmmoPickupItem pickup)
        {
            AmmoPickupConfig config = pickup.Config;
            if (config.RoundsGranted <= 0)
                return string.Empty;

            string useKey = KeyLabels.Shown(KeyAction.ActivateItem);
            return AmmoStorage.UsesInventory(config.AmmoType)
                ? AmmoPickupCollectModel.InventoryHeldTip(pickup.RoundsLeft, config.IsThrowable, useKey)
                : AmmoPickupCollectModel.HeldTip(AmmoStorage.RoomFor(config.AmmoType), config.IsThrowable, useKey);
        }

        /// <summary>
        /// Vanilla labels an ammo box with its name (its custom tooltip), or "Inventory full!" when
        /// the hotbar is full. On exactly the boxes a left click loads (<see cref="IsLoadableBox"/>)
        /// this turns the label into what each key does (<see cref="AmmoPickupCollectModel.HoverPrompt"/>):
        /// the grab line, vanilla's "Inventory full!" or "[Hands full]" when the grab cannot take the
        /// box, then a load line while the family has room. A vanilla shell on the shared shell pool
        /// gets <see cref="AmmoPickupCollectModel.ShellPrompt"/>. A postfix runs after vanilla's own
        /// key swap at the end of the method (PlayerControllerB.cs:7919-7933), so the key labels
        /// written here, read from the player's bindings (<see cref="KeyLabels"/>), are final. A label that
        /// spells a token that swap rewrites is shielded (<see cref="KeyLabelText.Shield"/>), so a frame
        /// vanilla skips its hover rebuild (mid-grab, a special menu or the quick menu, PlayerControllerB.cs:7792)
        /// but still swaps leaves the prompt as written. The label filter keeps the raycast off every
        /// frame that is not an item hover.
        /// </summary>
        [HarmonyPatch(typeof(PlayerControllerB), "SetHoverTipAndCurrentInteractTrigger")]
        [HarmonyPostfix]
        private static void SetHoverTipAndCurrentInteractTrigger_Postfix(PlayerControllerB __instance)
        {
            try
            {
                if (__instance == null || __instance.cursorTip == null)
                    return;

                string text = __instance.cursorTip.text;
                bool hotbarFull = string.Equals(text, AmmoPickupCollectModel.InventoryFullLine, StringComparison.Ordinal);
                if (!hotbarFull && !AmmoPickupItem.IsPrefabLabel(text) && !IsVanillaShellHoverTip(text))
                    return;

                if (!IsLocalPlayer(__instance))
                    return;

                AmmoPickupItem pickup = FindAmmoTarget(__instance, out GrabbableObject grabbable, out bool collectable);
                if (IsLoadableBox(pickup, collectable))
                {
                    __instance.cursorTip.text = BoxPrompt(pickup.Config, hotbarFull, __instance.twoHanded);
                    return;
                }

                if (collectable && VanillaShellRules.RoutePickup(pickup != null, VanillaShotgunShells.IsMatchingShell(grabbable),
                        VanillaShotgunShells.SharedPool) == AmmoPickupRoute.VanillaShellToReserve)
                {
                    __instance.cursorTip.text = ShellPrompt(
                        AmmoPickupNet.VanillaShellGrant(), AmmoStorage.RoomFor(WeaponAmmoType.ShotgunShells));
                }
            }
            catch (Exception e)
            {
                if (!_hoverFailureLogged)
                {
                    _hoverFailureLogged = true;
                    Plugin.Log?.LogWarning($"[Y4NGZAmmo] Ammo hover tip failed; vanilla tip kept: {e.Message}");
                }
            }
        }

        /// <summary><see cref="AmmoPickupCollectModel.HoverPrompt"/>, rebuilt only when what it shows
        /// changes: another box, the grant, room appearing or running out, a full hotbar or hands, or
        /// a key label.</summary>
        private static string BoxPrompt(AmmoPickupConfig config, bool hotbarFull, bool handsFull)
        {
            int grant = AmmoPickupNet.GrantFor(config);
            int room = AmmoStorage.RoomFor(config.AmmoType);
            bool canLoad = AmmoPickupCollectModel.CanLoad(room);
            string grabKey = KeyLabels.Shown(KeyAction.Interact);
            string loadKey = KeyLabels.Shown(KeyAction.ActivateItem);
            if (_prompt == null || config != _promptConfig || grant != _promptAmount || canLoad != _promptCanLoad
                || hotbarFull != _promptHotbarFull || handsFull != _promptHandsFull
                || !string.Equals(grabKey, _promptGrabKey, StringComparison.Ordinal)
                || !string.Equals(loadKey, _promptLoadKey, StringComparison.Ordinal))
            {
                _prompt = AmmoPickupCollectModel.HoverPrompt(hotbarFull, handsFull, config.DisplayName, grant,
                    AmmoPickupCollectModel.ScalesWithUpgrade(config.IsThrowable, config.AmmoType == WeaponAmmoType.Rockets),
                    room, grabKey, loadKey);
                _promptConfig = config;
                _promptAmount = grant;
                _promptCanLoad = canLoad;
                _promptHotbarFull = hotbarFull;
                _promptHandsFull = handsFull;
                _promptGrabKey = grabKey;
                _promptLoadKey = loadKey;
            }
            return _prompt;
        }

        /// <summary><see cref="AmmoPickupCollectModel.ShellPrompt"/>, cached the same way: the number
        /// on screen is what fits, so a reserve that fills or drains rebuilds it.</summary>
        private static string ShellPrompt(int grant, int room)
        {
            int amount = AmmoPickupCollectModel.RoundsThatFit(grant, room);
            bool canLoad = AmmoPickupCollectModel.CanLoad(room);
            if (_prompt == null || _promptConfig != null || amount != _promptAmount || canLoad != _promptCanLoad)
            {
                _prompt = AmmoPickupCollectModel.ShellPrompt(AmmoPickupCatalog.ShotgunShellsBox.DisplayName, grant, room);
                _promptConfig = null;
                _promptAmount = amount;
                _promptCanLoad = canLoad;
            }
            return _prompt;
        }

        /// <summary>Handlers bind on every machine as its player connects, host included; the same
        /// hook the weapon and flamethrower messages use.</summary>
        [HarmonyPatch(typeof(PlayerControllerB), "ConnectClientToPlayerObject")]
        [HarmonyPostfix]
        private static void ConnectClientToPlayerObject_Postfix()
        {
            AmmoPickupNet.RegisterHandlers();
            AmmoPickupNet.RequestRoundsSnapshot();
        }

        internal static void OnDisconnected()
        {
            AmmoPickupNet.Reset();
            VanillaShellConversion.Reset();
            _usePressTaken = false;
        }

        /// <summary>
        /// For the local player each frame: the host's cleanup of loaded boxes
        /// (<see cref="AmmoPickupNet.TickHost"/>), a load deferred by a grab
        /// (<see cref="AmmoPickupNet.TickHolder"/>), each one comparison while nothing is outstanding,
        /// and <see cref="VanillaShellConversion"/>, so vanilla shotgun shells already in a slot bank
        /// into the reserve while the shared shell pool is on (#680). The conversion throttles
        /// itself; most frames cost one comparison.
        /// </summary>
        internal static void TickLocalPlayer(PlayerControllerB player)
        {
            if (!IsLocalPlayer(player))
                return;

            AmmoPickupNet.TickHost();
            AmmoPickupNet.TickHolder(player);
            VanillaShellConversion.Tick(player);
        }

        /// <summary>
        /// Whether <see cref="FindAmmoTarget"/>'s answer is a Better Armory box a left click loads
        /// from the ground: a box, not a vanilla shell, past vanilla's grab gate, granting rounds,
        /// and of a family kept in the reserve. The hover and the click both ask here, so the
        /// hover's load line shows exactly where a click loads.
        /// </summary>
        private static bool IsLoadableBox(AmmoPickupItem pickup, bool collectable) =>
            pickup != null && collectable && pickup.Config.RoundsGranted > 0
            && !AmmoStorage.UsesInventory(pickup.Config.AmmoType);

        /// <summary>
        /// The ammo pickup under the crosshair, or null when the crosshair is on anything else and
        /// vanilla should handle the press. A matching vanilla shotgun shell also fills
        /// <paramref name="grabbable"/> and <paramref name="collectable"/> while returning null, so
        /// the caller can route it (#680). <paramref name="collectable"/> is vanilla
        /// BeginGrabObject's own target gate with two deliberate omissions: its
        /// <c>twoHanded</c> refusal and its free-slot test, since a collected box never takes a slot.
        /// </summary>
        private static AmmoPickupItem FindAmmoTarget(
            PlayerControllerB player, out GrabbableObject grabbable, out bool collectable)
        {
            grabbable = null;
            collectable = false;

            Camera camera = player.gameplayCamera;
            if (camera == null)
                return null;

            Transform eye = camera.transform;
            if (!ExternalWeapons.InteractRay(new Ray(eye.position, eye.forward), out RaycastHit hit,
                    player.grabDistance, player.interactableObjectsMask))
            {
                return null;
            }

            Collider collider = hit.collider;
            if (collider == null || collider.gameObject.layer == UngrabbableLayer || !collider.CompareTag("PhysicsProp"))
                return null;

            GrabbableObject target = collider.transform.gameObject.GetComponent<GrabbableObject>();
            AmmoPickupItem pickup = target != null ? target.GetComponent<AmmoPickupItem>() : null;
            if (pickup == null && !VanillaShotgunShells.IsMatchingShell(target))
                return null;

            grabbable = target;
            GameNetworkManager network = GameNetworkManager.Instance;
            StartOfRound round = StartOfRound.Instance;
            collectable = player.sinkingValue <= MaxSinkingValue
                && !Physics.Linecast(eye.position, collider.transform.position + player.transform.up * 0.16f,
                    RoomMask, QueryTriggerInteraction.Ignore)
                && ((network != null && network.gameHasStarted)
                    || (target.itemProperties != null && target.itemProperties.canBeGrabbedBeforeGameStart)
                    || (round != null && round.testRoom != null))
                && !player.inSpecialInteractAnimation
                && target.grabbable
                && !target.isHeld
                && !target.isPocketed
                && target.NetworkObject != null
                && target.NetworkObject.IsSpawned;
            return pickup;
        }

        /// <summary>Vanilla's grab labels open the hover check only while the shared shell pool is
        /// on, so with it off no extra raycast runs on ordinary item hovers (#680).</summary>
        private static bool IsVanillaShellHoverTip(string text) =>
            (string.Equals(text, VanillaGrabTip, StringComparison.Ordinal)
                || string.Equals(text, VanillaBeltTip, StringComparison.Ordinal))
            && VanillaShotgunShells.SharedPool;

        private static bool IsLocalPlayer(PlayerControllerB player)
        {
            GameNetworkManager network = GameNetworkManager.Instance;
            return player != null && network != null && player == network.localPlayerController;
        }

        // No patch here adds ammunition to a moon's scrap pool. Each pickup defines scrap info through
        // DawnLib with a weight fixed at registration (AmmoPickupRegistry), and DawnLib keeps one
        // SpawnableItemWithRarity per item on every moon, setting its rarity from that weight on each
        // SpawnScrapInLevel and SetPlanetsWeather; a weight of 0 keeps the entry out of that spawn.
    }
}
