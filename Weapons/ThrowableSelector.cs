using System;
using GameNetcodeStuff;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// The local player's active throwable (#543): the kind <see cref="BetterArmory.ArmoryKeybinds.Throw"/>
    /// launches, cycled by <see cref="BetterArmory.ArmoryKeybinds.SwitchThrowable"/>
    /// and shown on the ammo HUD's throwable widget.
    ///
    /// Local state only, like the reserve it reads: the choice is persisted beside the rounds in
    /// the per-save reserve file (<see cref="AmmoReserveData.activeThrowable"/>), so death, round
    /// reset and disconnect never clear it. The rules live in <see cref="ThrowableSelectorModel"/>.
    ///
    /// The persisted kind belongs to the reserve: while throwables are inventory items
    /// (<see cref="AmmoStorage.ThrowablesInInventory"/>) a held one is thrown with the item use, and
    /// neither <see cref="Active"/> nor <see cref="TickLocal"/> runs (their one caller,
    /// <c>GrenadeThrowPatches.TickLocalPlayer</c>, rests), so the reserve file is never read for them.
    /// </summary>
    internal static class ThrowableSelector
    {
        /// <summary>Default binding of the Switch Throwable action. N, not V: V is Y4NGZUpgrades'
        /// "[Y4NGZ] Worklight Beacon".</summary>
        internal const string DefaultSwitchBindingPath = "<Keyboard>/n";

        /// <summary>Default binding of the Throw action.</summary>
        internal const string DefaultThrowBindingPath = "<Keyboard>/f";

        /// <summary>
        /// Cadence of the normalising pass when the switch is not pressed. Loading the reserve
        /// resolves the save key through Y4NGZUpgrades and the vanilla save file, which is too much
        /// for every frame; the throw never waits on this, because <see cref="Active"/> normalises
        /// when it is read.
        /// </summary>
        private const float NormalizeInterval = 0.1f;

        // The reserve one pass reads, so a pass loads the save once however many kinds the model
        // asks about. The delegate is cached: a method-group conversion allocates every time.
        private static AmmoReserveData _passReserve;
        private static readonly Func<ThrowableKind, int> ReserveOfPass = ReadPassReserve;

        private static float _nextNormalizeAt;

        /// <summary>
        /// <see cref="Time.unscaledTime"/> of the last change of the persisted kind, by the switch
        /// or by the auto-advance off an empty kind. The HUD redraws early on it.
        /// </summary>
        internal static float LastChangedAt { get; private set; } = float.NegativeInfinity;

        /// <summary>
        /// <see cref="Time.unscaledTime"/> of the last Switch Throwable press that actually moved to
        /// another kind. Never stamped by an auto-advance, a normalisation or a press its input gates
        /// refused. The HUD widget's swap sound and flash fire from it.
        /// </summary>
        internal static float LastManualSwapAt { get; private set; } = float.NegativeInfinity;

        /// <summary>The active kind as of the last <see cref="TickLocal"/> pass (at most
        /// <see cref="NormalizeInterval"/> old): what the HUD widget draws without loading the
        /// reserve itself.</summary>
        internal static ThrowableKind LastActive { get; private set; }

        /// <summary>The reserve of <see cref="LastActive"/> as of the same pass. Above zero exactly
        /// when any throwable had a reserve then.</summary>
        internal static int LastActiveReserve { get; private set; }

        /// <summary>The kind the throw key uses now: the persisted kind, normalised against the
        /// current reserves. It has a reserve exactly when any throwable does. Reserve storage only.</summary>
        internal static ThrowableKind Active
        {
            get
            {
                AmmoReserveData reserve = AmmoReserve.Local;
                _passReserve = reserve;
                ThrowableKind active = ThrowableSelectorModel.Normalize(
                    ThrowableSelectorModel.Decode(reserve.activeThrowable), ReserveOfPass);
                _passReserve = null;
                return active;
            }
        }

        /// <summary>The local player's count of one kind, from wherever throwables are kept
        /// (<see cref="AmmoStorage.Get"/>); 0 for a kind with no family.</summary>
        internal static int ReserveOf(ThrowableKind kind) =>
            TryGetAmmoType(kind, out WeaponAmmoType ammo) ? AmmoStorage.Get(ammo) : 0;

        /// <summary>The reserve family a kind draws from: Grenades for the grenade, Molotovs for the
        /// molotov (#543). False only for a value outside <see cref="ThrowableKind"/>.</summary>
        internal static bool TryGetAmmoType(ThrowableKind kind, out WeaponAmmoType ammo)
        {
            switch (kind)
            {
                case ThrowableKind.Grenade:
                    ammo = WeaponAmmoType.Grenades;
                    return true;
                case ThrowableKind.Molotov:
                    ammo = WeaponAmmoType.Molotovs;
                    return true;
                case ThrowableKind.Flare:
                    ammo = WeaponAmmoType.Flares;
                    return true;
                case ThrowableKind.CryoGrenade:
                    ammo = WeaponAmmoType.CryoGrenades;
                    return true;
                default:
                    ammo = default;
                    return false;
            }
        }

        /// <summary>The kind a throwable family's item throws: the inverse of
        /// <see cref="TryGetAmmoType"/>. False for a family that is not a throwable.</summary>
        internal static bool TryGetKind(WeaponAmmoType ammo, out ThrowableKind kind)
        {
            switch (ammo)
            {
                case WeaponAmmoType.Grenades:
                    kind = ThrowableKind.Grenade;
                    return true;
                case WeaponAmmoType.Molotovs:
                    kind = ThrowableKind.Molotov;
                    return true;
                case WeaponAmmoType.Flares:
                    kind = ThrowableKind.Flare;
                    return true;
                case WeaponAmmoType.CryoGrenades:
                    kind = ThrowableKind.CryoGrenade;
                    return true;
                default:
                    kind = default;
                    return false;
            }
        }

        /// <summary>
        /// The input gates every throwable control shares: the throw, the switch and the item use on
        /// a held throwable item are refused while dead, typing in chat, at the terminal, in the
        /// quick menu, mid special interaction, grab, item use, throw or ladder climb, and in orbit.
        /// The item use passes them as the game sends it: a plain held item's use never sets
        /// <c>activatingItem</c>.
        /// </summary>
        internal static bool CanUseThrowableInput(PlayerControllerB player)
        {
            return player != null &&
                !player.isPlayerDead &&
                !player.isTypingChat &&
                !player.inTerminalMenu &&
                !player.inSpecialInteractAnimation &&
                !player.isGrabbingObjectAnimation &&
                !player.activatingItem &&
                !player.throwingObject &&
                !player.isClimbingLadder &&
                !(player.quickMenuManager != null && player.quickMenuManager.isMenuOpen) &&
                StartOfRound.Instance != null &&
                !StartOfRound.Instance.inShipPhase;
        }

        /// <summary>
        /// Per-frame selector tick for the local owner, reserve storage only. Runs before the
        /// throw-key edge, so a throw in the same frame already uses the kind chosen here. Advances
        /// off an empty kind (or onto the first kind with a reserve) and applies a Switch Throwable
        /// press, persisting and stamping <see cref="LastChangedAt"/> only when the kind actually
        /// changes, and <see cref="LastManualSwapAt"/> only when the press itself changed it.
        /// </summary>
        internal static void TickLocal(PlayerControllerB local)
        {
            bool switchPressed = WasSwitchPressedThisFrame();
            float now = Time.unscaledTime;
            if (!switchPressed && now < _nextNormalizeAt)
                return;
            _nextNormalizeAt = now + NormalizeInterval;

            AmmoReserveData reserve = AmmoReserve.Local;
            _passReserve = reserve;
            ThrowableKind stored = ThrowableSelectorModel.Decode(reserve.activeThrowable);
            ThrowableSelectorModel.Resolve(
                stored,
                switchPressed && CanUseThrowableInput(local),
                ReserveOfPass,
                out ThrowableKind active,
                out bool manualChange);
            LastActive = active;
            LastActiveReserve = ReserveOfPass(active);
            _passReserve = null;

            if (manualChange)
                LastManualSwapAt = now;
            if (active == stored)
                return;

            AmmoReserve.SetActiveThrowable(active);
            LastChangedAt = now;
        }

        /// <summary>
        /// Drops the last pass at disconnect, so the next lobby's HUD never draws the previous
        /// lobby's reserve before its own first pass. The persisted kind is untouched.
        /// </summary>
        internal static void ForgetLastPass()
        {
            LastActive = ThrowableKind.Grenade;
            LastActiveReserve = 0;
            _nextNormalizeAt = 0f;
        }

        private static int ReadPassReserve(ThrowableKind kind) =>
            _passReserve != null && TryGetAmmoType(kind, out WeaponAmmoType ammo) ? _passReserve.Get(ammo) : 0;

        private static bool WasSwitchPressedThisFrame()
        {
            try
            {
                InputAction action = Plugin.Keybinds?.SwitchThrowable;
                return action != null && action.WasPressedThisFrame();
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
