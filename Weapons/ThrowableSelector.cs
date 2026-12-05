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
        /// current reserves. It has a reserve exactly when any throwable does.</summary>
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

        /// <summary>The local reserve for one kind; 0 for a kind with no reserve family.</summary>
        internal static int ReserveOf(ThrowableKind kind) =>
            TryGetAmmoType(kind, out WeaponAmmoType ammo) ? AmmoReserve.Get(ammo) : 0;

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
                default:
                    ammo = default;
                    return false;
            }
        }

        /// <summary>
        /// The input gates every throwable control shares: the throw and the switch are both
        /// refused while dead, typing in chat, at the terminal, in the quick menu, mid special
        /// interaction, grab, item use, throw or ladder climb, and in orbit.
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
        /// Per-frame selector tick for the local owner. Runs before the throw-key edge, so a throw
        /// in the same frame already uses the kind chosen here. Advances off an empty kind (or onto
        /// the first kind with a reserve) and applies a Switch Throwable press, persisting and
        /// stamping <see cref="LastChangedAt"/> only when the kind actually changes, and
        /// <see cref="LastManualSwapAt"/> only when the press itself changed it.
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
