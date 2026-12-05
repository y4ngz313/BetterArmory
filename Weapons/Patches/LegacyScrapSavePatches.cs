using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons.Patches
{
    /// <summary>
    /// Loads a ship save written before #660 without shifting scrap values. See
    /// <see cref="LegacyScrapSaveCompat"/> for the save layout and the decision.
    ///
    /// Host only: vanilla calls <c>LoadShipGrabbableItems</c> solely from <c>StartOfRound.Start</c>
    /// under <c>IsServer</c>. Inert under DawnLib's own item saving: DawnLib's prefix on this method
    /// returns false unless its <c>[Dawn Save System] Item Saving</c> is true, and when the vanilla
    /// body does not run the packed list is never read. The prefix runs last so
    /// <c>__runOriginal</c> already holds every other prefix's verdict.
    /// </summary>
    [HarmonyPatch]
    internal static class LegacyScrapSavePatches
    {
        private const string LogPrefix = "[Y4NGZLegacyScrapSave]";

        // The keys and file vanilla LoadShipGrabbableItems reads.
        private const string ItemIdsKey = "shipGrabbableItemIDs";
        private const string ItemPositionsKey = "shipGrabbableItemPos";
        private const string ScrapValuesKey = "shipScrapValues";

        [HarmonyPatch(typeof(StartOfRound), "LoadShipGrabbableItems")]
        [HarmonyPrefix, HarmonyPriority(Priority.Last)]
        private static void LoadShipGrabbableItems_Prefix(
            StartOfRound __instance, bool __runOriginal, out List<Item> __state)
        {
            __state = null;
            if (!__runOriginal || __instance == null || !__instance.IsServer)
                return;

            try
            {
                string saveFile = GameNetworkManager.Instance?.currentSaveFileName;
                List<Item> items = __instance.allItemsList?.itemsList;
                if (string.IsNullOrEmpty(saveFile) || items == null
                    || !ES3.KeyExists(ItemIdsKey, saveFile)
                    || !ES3.KeyExists(ItemPositionsKey, saveFile)
                    || !ES3.KeyExists(ScrapValuesKey, saveFile))
                {
                    return;
                }

                int[] savedIds = ES3.Load<int[]>(ItemIdsKey, saveFile);
                Vector3[] savedPositions = ES3.Load<Vector3[]>(ItemPositionsKey, saveFile);
                int[] savedScrapValues = ES3.Load<int[]>(ScrapValuesKey, saveFile);
                if (savedIds == null || savedPositions == null || savedScrapValues == null)
                    return;

                List<Item> legacyWeapons = NonScrapLegacyWeapons();
                LegacyScrapSaveCompat.CountEntries(
                    savedIds,
                    savedPositions.Length,
                    items.Count,
                    id => Classify(items[id], legacyWeapons),
                    out int currentScrapEntries,
                    out int legacyWeaponEntries);

                switch (LegacyScrapSaveCompat.Decide(
                    savedScrapValues.Length, currentScrapEntries, legacyWeaponEntries))
                {
                    case LegacyScrapSaveDecision.None:
                        return;
                    case LegacyScrapSaveDecision.Mismatch:
                        Plugin.Log?.LogWarning(
                            $"{LogPrefix} Ship save scrap values do not line up: {savedScrapValues.Length} saved " +
                            $"scrap values, {currentScrapEntries} current scrap entries, {legacyWeaponEntries} " +
                            "legacy scrap weapon entries. Loading the save unchanged.");
                        return;
                }

                // Assigned before the flip so the finalizer restores exactly what was flipped.
                __state = legacyWeapons;
                foreach (Item weapon in legacyWeapons)
                    weapon.isScrap = true;

                Plugin.Log?.LogInfo(
                    $"{LogPrefix} Ship save predates #660: {savedScrapValues.Length} saved scrap values = " +
                    $"{currentScrapEntries} current scrap entries + {legacyWeaponEntries} legacy scrap weapon " +
                    "entries saved as scrap. Treating those weapons as scrap for this load only.");
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"{LogPrefix} Could not read the ship save; loading it unchanged: {e.Message}");
            }
        }

        /// <summary>Runs whether or not the original threw. Restores only what the prefix flipped,
        /// back to the config value (<see cref="WeaponConfig.IsScrap"/>, false), then undoes the
        /// value label vanilla wrote on those weapons while they counted as scrap.</summary>
        [HarmonyPatch(typeof(StartOfRound), "LoadShipGrabbableItems")]
        [HarmonyFinalizer]
        private static void LoadShipGrabbableItems_Finalizer(List<Item> __state)
        {
            if (__state == null)
                return;

            foreach (Item weapon in __state)
                weapon.isScrap = false;

            RestoreAuthoredScrapValues(__state);
        }

        /// <summary>
        /// Vanilla called <c>GrabbableObject.SetScrapValue</c> on each loaded legacy scrap
        /// weapon, which sets <c>scrapValue</c> and the scan node's <c>scrapValue</c> and
        /// <c>subText</c> ("Value: $n"). A late joiner never sees that label (vanilla syncs values
        /// only for scrap), so the host puts back what the item's own spawn prefab authors.
        /// Every live instance of a flipped item at <c>StartOfRound.Start</c> came from this load.
        /// </summary>
        private static void RestoreAuthoredScrapValues(List<Item> weapons)
        {
            try
            {
                GrabbableObject[] loaded = UnityEngine.Object.FindObjectsByType<GrabbableObject>(
                    FindObjectsInactive.Exclude, FindObjectsSortMode.None);
                foreach (GrabbableObject instance in loaded)
                {
                    if (instance == null || !weapons.Contains(instance.itemProperties))
                        continue;

                    GameObject prefab = instance.itemProperties.spawnPrefab;
                    GrabbableObject authored = prefab.GetComponent<GrabbableObject>();
                    instance.scrapValue = authored != null ? authored.scrapValue : 0;

                    // The same node SetScrapValue wrote; the template sits under an inactive
                    // holder, so its node is found with includeInactive.
                    ScanNodeProperties scanNode = instance.GetComponentInChildren<ScanNodeProperties>();
                    ScanNodeProperties authoredScanNode = prefab.GetComponentInChildren<ScanNodeProperties>(true);
                    if (scanNode == null || authoredScanNode == null)
                        continue;

                    scanNode.subText = authoredScanNode.subText;
                    scanNode.scrapValue = authoredScanNode.scrapValue;
                }
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning(
                    $"{LogPrefix} Could not restore the legacy scrap weapon scan labels after loading: {e.Message}");
            }
        }

        /// <summary>The registered legacy scrap weapons that are not scrap now. Only
        /// these can account for extra saved values, and only these are flipped.</summary>
        private static List<Item> NonScrapLegacyWeapons()
        {
            var weapons = new List<Item>(LegacyScrapSaveCompat.LegacyScrapWeaponIds.Length);
            foreach (string id in LegacyScrapSaveCompat.LegacyScrapWeaponIds)
                AddIfNotScrap(weapons, NativeWeaponRegistry.ItemFor(id) ?? WeaponRegistry.ItemFor(id));
            return weapons;
        }

        private static void AddIfNotScrap(List<Item> weapons, Item item)
        {
            if (item != null && !item.isScrap)
                weapons.Add(item);
        }

        /// <summary>Mirrors the vanilla loop body up to <c>if (flag &amp;&amp;
        /// allItemsList.itemsList[array[i]].isScrap)</c>.</summary>
        private static LegacyScrapSaveEntry Classify(Item item, List<Item> legacyWeapons)
        {
            // Vanilla reads item.itemName, instantiates item.spawnPrefab and writes
            // component.fallTime before the scrap read; each of these throws on a null.
            if (item == null || item.spawnPrefab == null
                || item.spawnPrefab.GetComponent<GrabbableObject>() == null)
            {
                return LegacyScrapSaveEntry.Aborts;
            }

            if (item.isScrap)
                return LegacyScrapSaveEntry.Scrap;

            return legacyWeapons.Contains(item) ? LegacyScrapSaveEntry.LegacyWeapon : LegacyScrapSaveEntry.Plain;
        }
    }
}
