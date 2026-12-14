using System;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Where the local player's rounds of a family come from and go back to: the reserve
    /// (<see cref="AmmoReserve"/>), or, while <c>[Storage] Mode</c> keeps the family as inventory
    /// items (<see cref="UsesInventory"/>), the ammunition items in the player's slots
    /// (<see cref="InventoryAmmo"/>). Every reload, HUD and API read goes through here, so a family
    /// kept as items never reads or writes the reserve file, which waits unchanged for the mode to
    /// return to Reserve. Free of Unity itself, so the console checks link it.
    /// </summary>
    internal static class AmmoStorage
    {
        static AmmoStorage() => AmmoReserve.Changed += RaiseChanged;

        /// <summary>Raised after a count changes in either store, so a label that shows it refreshes
        /// without polling.</summary>
        internal static event Action Changed;

        /// <summary>Whether the family lives in the inventory under the mode in use
        /// (<see cref="ArmoryContentConfig.Storage"/>).</summary>
        internal static bool UsesInventory(WeaponAmmoType type) =>
            StorageModeRules.UsesInventory(ArmoryContentConfig.Storage, AmmoPickupConfig.IsThrowableFamily(type));

        /// <summary>Whether the four throwables live in the inventory: a held one is thrown with left
        /// click, and the throw and switch keys, the selector and the throwable widget rest.</summary>
        internal static bool ThrowablesInInventory =>
            StorageModeRules.UsesInventory(ArmoryContentConfig.Storage, throwable: true);

        internal static int Get(WeaponAmmoType type) =>
            UsesInventory(type) ? InventoryAmmo.Count(type) : AmmoReserve.Get(type);

        /// <summary>Removes <paramref name="amount"/> rounds if that many are there; false, with
        /// nothing removed, when short.</summary>
        internal static bool TryConsume(WeaponAmmoType type, int amount) =>
            UsesInventory(type) ? InventoryAmmo.TryConsume(type, amount) : AmmoReserve.TryConsume(type, amount);

        /// <summary>Gives back rounds a dump-all reload ejected or a cancelled throw took. Only the
        /// reserve takes them: a family kept as items tops up instead of dumping
        /// (<see cref="StorageModeRules.ReloadDumpsUnspent"/>) and spends a throwable at its release,
        /// so it never has rounds to give back.</summary>
        internal static void ReturnUnspent(WeaponAmmoType type, int amount)
        {
            if (!UsesInventory(type))
                AmmoReserve.ReturnUnspent(type, amount);
        }

        /// <summary>Rounds a box of the family can still load: the reserve's room, or 0 for a family
        /// kept as items, whose boxes are never loaded.</summary>
        internal static int RoomFor(WeaponAmmoType type) => UsesInventory(type) ? 0 : AmmoReserve.RoomFor(type);

        /// <summary>The dev equip grant (<see cref="AmmoReserve.TryDevGrantOnce"/>), for reserve
        /// families only.</summary>
        internal static bool TryDevGrantOnce(WeaponAmmoType type, int amount) =>
            !UsesInventory(type) && AmmoReserve.TryDevGrantOnce(type, amount);

        internal static void RaiseChanged() => Changed?.Invoke();
    }
}
