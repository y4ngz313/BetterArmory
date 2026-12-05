using System;
using System.Collections.Generic;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Reload decisions around vanilla's owner gate (ShotgunItem.cs:407-424) (#680).</summary>
    internal enum VanillaShellReload
    {
        /// <summary>Keep vanilla's hotbar search (ShotgunItem.cs:538-572).</summary>
        RunVanilla,

        /// <summary>Load one reserve round at vanilla's consume step (ShotgunItem.cs:519-521).</summary>
        LoadFromReserve,

        /// <summary>Let vanilla play its no-ammo sound (ShotgunItem.cs:420-423).</summary>
        Dry,

        /// <summary>Leave the coroutine to the owner without a remote dry click (ShotgunItem.cs:409-423).</summary>
        RemoteSkip,
    }

    /// <summary>Routes before vanilla's grab path (PlayerControllerB.cs:2347-2393) (#680).</summary>
    internal enum AmmoPickupRoute
    {
        /// <summary>Leave the item on vanilla's grab path (PlayerControllerB.cs:2347-2393).</summary>
        Vanilla,

        /// <summary>Preserve marked Armory collection instead of vanilla's grab (PlayerControllerB.cs:2347).</summary>
        ArmoryPickup,

        /// <summary>Bank the shell identified by vanilla's ammo match (ShotgunItem.cs:557-558).</summary>
        VanillaShellToReserve,
    }

    /// <summary>Unity-free shared-shell rules replacing vanilla's hotbar lookup (ShotgunItem.cs:551-572) (#680).</summary>
    internal static class VanillaShellRules
    {
        /// <summary>
        /// Last-resort fallback for the stock shotgun's compatible-ammo id, used only before the item
        /// list loads. The stock prefab's serialized <c>gunCompatibleAmmoID</c> is authoritative:
        /// 1410 is only the field initializer (ShotgunItem.cs:9), and other mods identify shotguns by
        /// ammo id 211 (WeaponRegistry.cs:160-162), so the prefab may not hold 1410.
        /// </summary>
        internal const int VanillaShotgunAmmoId = 1410;

        /// <summary>Vanilla's loaded-shell clamp (ShotgunItem.cs:521).</summary>
        internal const int VanillaShotgunCapacity = 2;

        /// <summary>Ack identity, not a catalog row, for vanilla's matching shell (ShotgunItem.cs:557-558).</summary>
        internal const string VanillaShellConfigId = "vanilla_shotgun_shell";

        /// <summary>Reserve sentinel spent only at vanilla's item-destroy step (ShotgunItem.cs:519).</summary>
        internal const int ReserveShellSlot = -2;

        /// <summary>Conversion floor; vanilla consumes one item for one round (ShotgunItem.cs:519-521).</summary>
        internal const int MinRoundsPerShell = 1;

        /// <summary>Configurable conversion ceiling, above vanilla's one round per item (ShotgunItem.cs:519-521).</summary>
        internal const int MaxRoundsPerShell = 10;

        /// <summary>Preserve vanilla's one round per consumed item by default (ShotgunItem.cs:519-521).</summary>
        internal const int DefaultRoundsPerShell = 1;

        /// <summary>Both local opt-ins must allow replacing vanilla's hotbar lookup (ShotgunItem.cs:551-572).</summary>
        internal static bool SharedPoolEnabled(bool sharesReserve, bool shellsBecomeReserve) =>
            sharesReserve && shellsBecomeReserve;

        /// <summary>Bound the configurable grant derived from vanilla's one-item load (ShotgunItem.cs:519-521).</summary>
        internal static int ClampRoundsPerShell(int configured) =>
            Math.Max(MinRoundsPerShell, Math.Min(MaxRoundsPerShell, configured));

        /// <summary>Markers win; only opted-in matching shells replace vanilla's grab (PlayerControllerB.cs:2347).</summary>
        internal static AmmoPickupRoute RoutePickup(bool hasArmoryMarker, bool isMatchingVanillaShell, bool sharedPool)
        {
            if (hasArmoryMarker)
                return AmmoPickupRoute.ArmoryPickup;
            return isMatchingVanillaShell && sharedPool
                ? AmmoPickupRoute.VanillaShellToReserve
                : AmmoPickupRoute.Vanilla;
        }

        /// <summary>Accept markers or vanilla's ammo match, regardless of host config (ShotgunItem.cs:557-558).</summary>
        internal static bool HostAcceptsTarget(bool hasArmoryMarker, bool isMatchingVanillaShell) =>
            hasArmoryMarker || isMatchingVanillaShell;

        /// <summary>Preserve vanilla's owner-only coroutine and two-shell capacity (ShotgunItem.cs:411,521).
        /// Armory-marked guns never ask: their reload branch runs first.</summary>
        internal static VanillaShellReload DecideReload(bool sharedPool, bool ammoMatches,
            bool isOwner, int shellsLoaded, int reserve)
        {
            if (!sharedPool || !ammoMatches)
                return VanillaShellReload.RunVanilla;
            if (!isOwner)
                return VanillaShellReload.RemoteSkip;
            return shellsLoaded >= VanillaShotgunCapacity || reserve <= 0
                ? VanillaShellReload.Dry
                : VanillaShellReload.LoadFromReserve;
        }

        /// <summary>Do not compete with vanilla's reload or busy-item path (ShotgunItem.cs:497-519; PlayerControllerB.cs:2333-2335).
        /// The caller asks only for a matching shell while the shared pool is on.</summary>
        internal static bool ShouldConvertHeldShell(bool alreadyConverted, int reserveRoom,
            bool stockReloadInProgress, bool playerBusy) =>
            !alreadyConverted && reserveRoom > 0 && !stockReloadInProgress && !playerBusy;

        /// <summary>Show stock compatible guns only; loaded count stays vanilla-owned (ShotgunItem.cs:13,521).</summary>
        internal static bool StockShotgunHudVisible(bool sharedPool, bool armoryMarked, bool ammoMatches) =>
            sharedPool && !armoryMarked && ammoMatches;
    }

    /// <summary>
    /// Remembers shells whose synced destroy (PlayerControllerB.cs:7072) left the slot full, so a
    /// failed destroy is never retried into minted rounds (#680). A confirmed destroy releases its
    /// id: Netcode recycles NetworkObjectIds within a session.
    /// </summary>
    internal sealed class ConvertedShellLedger
    {
        /// <summary>Shell identities handed to vanilla's destroy path and not yet confirmed gone (PlayerControllerB.cs:7072).</summary>
        private readonly HashSet<ulong> _converted = new HashSet<ulong>();

        /// <summary>Claim once before calling vanilla's synced destruction (PlayerControllerB.cs:7072).</summary>
        internal bool TryClaim(ulong networkObjectId) => _converted.Add(networkObjectId);

        /// <summary>Reject a shell whose destroy failed (PlayerControllerB.cs:7072).</summary>
        internal bool Contains(ulong id) => _converted.Contains(id);

        /// <summary>Forget a shell whose destroy emptied its slot; a recycled id may convert again.</summary>
        internal void Release(ulong id) => _converted.Remove(id);

        /// <summary>Forget session claims on disconnect so reused destroy targets are valid (PlayerControllerB.cs:7072).</summary>
        internal void Clear() => _converted.Clear();
    }
}
