using System;
using HarmonyLib;
using Unity.Netcode;

#pragma warning disable Harmony003

namespace Y4NGZUpgrades.Weapons.Patches
{
    /// <summary>
    /// Wall mount hooks (<see cref="WallMountRuntime"/>). Server: vanilla's interior scrap pass
    /// (<c>RoundManager.SpawnScrapInLevel</c>) is bracketed: before it the previous round's mounts are cleared and the
    /// pass opens; inside it the <c>NetworkObject.Spawn</c> prefix may move each Better Armory weapon to a wall pose
    /// before Netcode serialises its spawn; after it the mounts are built and sent; the finalizer closes the pass on
    /// every path. Every peer clears its mounts at ship leave, end of game and disconnect, and keeps a Belt Bag from
    /// taking a weapon out of a closed case. A failure is logged and never reaches vanilla.
    /// </summary>
    [HarmonyPatch]
    internal static class WallMountPatches
    {
        /// <summary>
        /// Server, inside the scrap pass only; every other spawn pays one bool check. Declared before the
        /// <c>SpawnScrapInLevel</c> patches so those are applied after it, and the pass's patched body is compiled
        /// with <c>Spawn</c> detoured and its <c>component2.Spawn()</c> reaches this hook.
        /// </summary>
        [HarmonyPatch(typeof(NetworkObject), nameof(NetworkObject.Spawn))]
        [HarmonyPrefix]
        private static void NetworkObjectSpawn_Prefix(NetworkObject __instance)
        {
            if (!WallMountRuntime.InPass)
                return;
            try
            {
                WallMountRuntime.HostBeforeScrapSpawn(__instance);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("[WallMount] pre-spawn failed safely: " + e);
            }
        }

        /// <summary>Server, before the scrap pass: clear the previous round's mounts, then open the pass.</summary>
        [HarmonyPatch(typeof(RoundManager), nameof(RoundManager.SpawnScrapInLevel))]
        [HarmonyPrefix]
        private static void SpawnScrapInLevel_Prefix(RoundManager __instance)
        {
            try
            {
                if (__instance == null || !__instance.IsServer)
                    return;
                WallMountRuntime.ClearRound("scrap-pass");
                WallMountRuntime.BeginPass();
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("[WallMount] scrap pass open failed safely: " + e);
            }
        }

        /// <summary>Server, after the scrap pass: build and send the mounts of the weapons placed in it.</summary>
        [HarmonyPatch(typeof(RoundManager), nameof(RoundManager.SpawnScrapInLevel))]
        [HarmonyPostfix]
        private static void SpawnScrapInLevel_Postfix(RoundManager __instance)
        {
            try
            {
                if (__instance == null || !__instance.IsServer)
                    return;
                WallMountRuntime.HostAfterPass();
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("[WallMount] scrap pass mounts failed safely: " + e);
            }
        }

        /// <summary>Every peer, after the scrap pass whether or not it threw: the pass closes and any weapon left
        /// without a mount falls. Returns void: vanilla's exception, if any, is rethrown unchanged.</summary>
        [HarmonyPatch(typeof(RoundManager), nameof(RoundManager.SpawnScrapInLevel))]
        [HarmonyFinalizer]
        private static void SpawnScrapInLevel_Finalizer()
        {
            try
            {
                WallMountRuntime.EndPass();
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("[WallMount] scrap pass close failed safely: " + e);
            }
        }

        /// <summary>
        /// The peer whose player bags an item: vanilla's Belt Bag aims its own ray past the case and never reads
        /// <c>grabbable</c>, so a weapon behind a closed door is not sent to the server. A peer without this hook
        /// still reaches the server, whose grab flag then opens the case for everyone.
        /// </summary>
        [HarmonyPatch(typeof(BeltBagItem), nameof(BeltBagItem.TryAddObjectToBag))]
        [HarmonyPrefix]
        private static bool BeltBagTryAddObjectToBag_Prefix(GrabbableObject gObject)
        {
            try
            {
                return !WallMountRuntime.IsClosedMountWeapon(gObject);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("[WallMount] belt bag check failed safely: " + e);
                return true;
            }
        }

        /// <summary>Runs on every client (the ship-leave RPC and the automatic leave).</summary>
        internal static void OnShipLeft() => ClearRound("ship-leave");

        internal static void OnEndOfGame() => ClearRound("end-of-game");

        internal static void OnDisconnected() => ClearRound("disconnect");

        private static void ClearRound(string reason)
        {
            try
            {
                WallMountRuntime.ClearRound(reason);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("[WallMount] " + reason + " clear failed safely: " + e);
            }
        }
    }
}

#pragma warning restore Harmony003
