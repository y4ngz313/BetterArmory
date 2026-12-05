using UnityEngine;
using Y4NGZUpgrades.Weapons;

namespace Y4NGZUpgrades.HUD
{
    /// <summary>
    /// The one resolve of a held item's ammo, shared by the ammo counter and the hotbar feed. It
    /// reads local state only and allocates nothing, so the feed can call it for every hotbar slot
    /// item every frame.
    /// </summary>
    internal static class AmmoReadout
    {
        private const int TableSize = 8;

        private static readonly ComponentTable<ShotgunItem, Y4NGZWeaponItem> Clones =
            new ComponentTable<ShotgunItem, Y4NGZWeaponItem>();
        private static readonly ComponentTable<Y4NGZWeaponBase, IChainsawHudSource> MeterSources =
            new ComponentTable<Y4NGZWeaponBase, IChainsawHudSource>();

        /// <summary>
        /// The readout kind of <paramref name="item"/> with its loaded count, capacity and ammo
        /// family; every out is zero (the family default) when the kind has no count to give. The
        /// chainsaw's rev meter and the stock shotgun's capacity give none (<paramref name="size"/>
        /// is zero for the stock shotgun); the extinguisher's charge meter gives its charge units.
        /// </summary>
        internal static AmmoReadoutKind Read(GrabbableObject item, out int loaded, out int size, out WeaponAmmoType ammoType)
        {
            loaded = 0;
            size = 0;
            ammoType = default;

            if (item == null)
                return AmmoReadoutKind.None;

            if (item is Y4NGZWeaponBase native)
            {
                WeaponConfig config = native.Config;
                AmmoReadoutKind kind = AmmoReadoutRules.OfNative(config);
                if (kind == AmmoReadoutKind.Magazine || kind == AmmoReadoutKind.ChargeMeter)
                {
                    loaded = native.Magazine;
                    size = config.MagazineSize;
                    ammoType = config.AmmoType;
                }

                return kind;
            }

            if (item is ShotgunItem shotgun)
            {
                Y4NGZWeaponItem clone = Clones.Of(shotgun);
                // The clone's ShotgunItem is `shotgun` itself (one GameObject; Y4NGZWeaponItem.Shotgun
                // is a GetComponent of it), so its tank is read from `shotgun` without a second lookup.
                if (clone != null && clone.Config != null)
                {
                    loaded = shotgun.shellsLoaded;
                    size = clone.Config.MagazineSize;
                    ammoType = clone.Config.AmmoType;
                    return AmmoReadoutKind.FuelTank;
                }

                loaded = shotgun.shellsLoaded;
                ammoType = WeaponAmmoType.ShotgunShells;
                return AmmoReadoutKind.StockShotgun;
            }

            return AmmoReadoutKind.None;
        }

        /// <summary>
        /// Whether the counter and the hotbar show <paramref name="shotgun"/>'s reserve: a stock
        /// shotgun (no <see cref="Y4NGZWeaponItem"/> beside it) on this player's shared shell pool
        /// whose ammo matches it. Vanilla owns its loaded count (ShotgunItem.cs:521) and its next
        /// shell comes only from the reserve.
        /// </summary>
        internal static bool StockShotgunShown(ShotgunItem shotgun) =>
            VanillaShellRules.StockShotgunHudVisible(
                VanillaShotgunShells.SharedPool, Clones.Of(shotgun) != null, VanillaShotgunShells.AmmoMatches(shotgun));

        /// <summary>
        /// The readout of <paramref name="weapon"/>'s chainsaw or extinguisher meter; false when it has
        /// no meter source or the source answers nothing (the local player does not hold it in hand).
        /// </summary>
        internal static bool TryReadMeter(Y4NGZWeaponBase weapon, out ChainsawHudReadout readout)
        {
            IChainsawHudSource source = MeterSources.Of(weapon);
            if (source != null && source.TryGetHudReadout(out readout))
                return true;

            readout = default;
            return false;
        }

        /// <summary>
        /// The <typeparamref name="TValue"/> component beside a key, or null. A fixed round-robin table
        /// keyed by reference (never Unity's <c>==</c>) answers a repeat read without a component
        /// lookup; <c>GetComponent</c> runs only on a miss and its result, null included, is stored. A
        /// null stays right because both components read here (the shotgun clone's
        /// <see cref="Y4NGZWeaponItem"/>, a native's meter driver) are added to the prefab at
        /// registration before any instance spawns (<c>WeaponRegistry</c>, <c>NativeWeaponRegistry</c>),
        /// so an item never gains one later. A destroyed key never matches a new item, which is a
        /// different managed object, and a destroyed item is rejected by the caller before this runs.
        /// A hit allocates nothing.
        /// </summary>
        private sealed class ComponentTable<TKey, TValue> where TKey : Component
        {
            private readonly TKey[] _keys = new TKey[TableSize];
            private readonly TValue[] _values = new TValue[TableSize];
            private int _next;

            internal TValue Of(TKey key)
            {
                for (int i = 0; i < TableSize; i++)
                {
                    if (ReferenceEquals(_keys[i], key))
                        return _values[i];
                }

                TValue value = key.GetComponent<TValue>();
                int slot = _next;
                _next = (slot + 1) % TableSize;
                _keys[slot] = key;
                _values[slot] = value;
                return value;
            }
        }
    }
}
