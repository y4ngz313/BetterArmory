using UnityEngine;
using Y4NGZUpgrades.HUD;
using Y4NGZUpgrades.Weapons;

namespace BetterArmory
{
    /// <summary>
    /// Duck-typed Y4NGZUI provider: Y4NGZUI binds each public member by name and exact signature
    /// without entering BetterArmory in its assembly reference table, and calls them for every hotbar
    /// slot item every frame. <c>TryGetHotbarAmmo</c> answers a slot's loaded rounds out of its size
    /// (the chainsaw in hand: its meter out of 100 while it runs, kept through a top-up pull);
    /// <c>TryGetHotbarSpare</c> its spare rounds: the reserve, or the rounds in the family's boxes in
    /// the slots while <c>[Storage] Mode</c> keeps the family as inventory items;
    /// <c>TryGetHotbarPull</c> the chainsaw in hand's start pulls before it starts;
    /// <c>TryGetHotbarThrowable</c> the ammo counter's throwable widget (none while throwables are
    /// inventory items); <c>TryGetHotbarKeys</c> the reload and throw key labels, empty while unbound
    /// and the throw key empty while throwables are inventory items (a held one is thrown with left
    /// click). Every answer is the local player's own state (no RPC), and a call allocates nothing in
    /// steady state: a reserve spare re-resolves the save key at most every 0.1 s (a reflection call
    /// under Y4NGZUpgrades, <c>ArmorySaveIdentity.TryGetCurrent</c> without it), an inventory spare
    /// never resolves it, and a key label is rebuilt only when its binding changes.
    /// </summary>
    internal sealed class ArmoryHotbarAmmoProvider
    {
        // AmmoReserve.Local resolves the save key, so the spare re-resolves it at most every 0.1 s and
        // reads AmmoReserve.Resolved between, whose counts change in place. ResetSession (round start,
        // disconnect) clears that; Repoint (a save change) clears it except a touched unkeyed buffer it
        // keeps to fold into the new save; Load replaces it on a key change.
        private const float SaveKeyCheckSeconds = 0.1f;

        internal static ArmoryHotbarAmmoProvider Instance { get; } = new ArmoryHotbarAmmoProvider();

        private float _nextSaveKeyCheckAt;

        public bool TryGetHotbarAmmo(GrabbableObject item, out int rounds, out int capacity)
        {
            AmmoReadoutKind kind = AmmoReadout.Read(item, out int loaded, out int size, out _);
            return TryReadHeldMeter(kind, item, out ChainsawHudReadout saw)
                ? ChainsawRules.TryHotbarMeter(saw, out rounds, out capacity)
                : AmmoReadoutRules.TryHotbarAmmo(kind, loaded, size, out rounds, out capacity);
        }

        public bool TryGetHotbarSpare(GrabbableObject item, out int spare)
        {
            AmmoReadoutKind kind = AmmoReadout.Read(item, out _, out _, out WeaponAmmoType ammoType);
            // Only a kind that answers reads a store, so a slot without one never resolves the save key;
            // an inventory family counts its boxes and never resolves it either.
            bool answers = AmmoReadoutRules.TryHotbarSpareFamily(
                kind, kind == AmmoReadoutKind.StockShotgun && AmmoReadout.StockShotgunShown((ShotgunItem)item),
                ammoType, out WeaponAmmoType family);
            if (!answers)
            {
                spare = 0;
                return false;
            }

            int rounds = AmmoStorage.UsesInventory(family) ? AmmoStorage.Get(family) : Reserve().Get(family);
            spare = AmmoReadoutRules.HotbarSpareCount(rounds);
            return true;
        }

        public bool TryGetHotbarPull(GrabbableObject item, out int landed, out int needed)
        {
            if (TryReadHeldMeter(AmmoReadout.Read(item, out _, out _, out _), item, out ChainsawHudReadout saw))
                return ChainsawRules.TryHotbarPull(saw, out landed, out needed);

            landed = 0;
            needed = 0;
            return false;
        }

        public bool TryGetHotbarThrowable(out Sprite icon, out int count, out bool held) =>
            AmmoCounterHud.TryGetThrowable(out icon, out count, out held);

        public bool TryGetHotbarKeys(out string reload, out string throwKey)
        {
            reload = KeyLabels.Of(KeyAction.ReloadWeapon);
            throwKey = AmmoStorage.ThrowablesInInventory ? string.Empty : KeyLabels.Of(KeyAction.Throw);
            return true;
        }

        /// <summary>The chainsaw's readout when <paramref name="item"/> is one in hand; a pocketed saw
        /// answers false before the meter table is touched.</summary>
        private static bool TryReadHeldMeter(AmmoReadoutKind kind, GrabbableObject item, out ChainsawHudReadout readout)
        {
            readout = default;
            return kind == AmmoReadoutKind.RevMeter && !item.isPocketed
                && AmmoReadout.TryReadMeter((Y4NGZWeaponBase)item, out readout);
        }

        private AmmoReserveData Reserve()
        {
            AmmoReserveData data = AmmoReserve.Resolved;
            float now = Time.unscaledTime;
            if (data == null || now >= _nextSaveKeyCheckAt)
            {
                data = AmmoReserve.Local;
                _nextSaveKeyCheckAt = now + SaveKeyCheckSeconds;
            }

            return data;
        }
    }
}
