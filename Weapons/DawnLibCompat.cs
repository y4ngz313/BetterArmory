using System;
using System.Runtime.CompilerServices;
using Dawn;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Thin isolation shim over DawnLib. DawnLib is a hard dependency because every weapon
    /// registers its network prefab and item through this API.
    /// Calls remain isolated behind NoInlining methods, and all weapon items register under the
    /// shared <c>y4ngz_upgrades</c> namespace.
    ///
    /// <b>This file is the only place that names a DawnLib type.</b> The shop and interior-spawn
    /// surface added in #269 keeps that property: callers hand in plain delegates
    /// (<c>Func&lt;bool&gt;</c>, <c>Func&lt;int&gt;</c>) and a description string, and the
    /// <c>IProvider</c> / <c>IWeighted</c> / <c>ITerminalPurchasePredicate</c> implementations that
    /// wrap them live here as private nested types.
    /// </summary>
    internal static class DawnLibCompat
    {
        internal const string ItemNamespace = "y4ngz_upgrades";

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        internal static void RegisterNetworkPrefab(GameObject prefab)
        {
            DawnLib.RegisterNetworkPrefab(prefab);
        }

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        internal static void FixMixerGroups(GameObject prefab)
        {
            DawnLib.FixMixerGroups(prefab);
        }

        /// <summary>
        /// Define one item, optionally with a terminal-shop entry and an interior spawn weight.
        ///
        /// <b>Both extras are live-configurable and both are decided at definition time.</b> The
        /// info graph DawnLib builds is immutable once the content freeze runs, so the toggles are
        /// baked in as providers rather than as booleans: the price provider is re-evaluated on every
        /// terminal redraw (<c>Terminal.LoadNewNode</c> / <c>TextPostProcess</c>), the purchase
        /// predicate decides on each redraw whether the entry is printed at all, and the spawn weight
        /// is recomputed each round from <c>RoundManager.SpawnScrapInLevel</c>. A weight of zero
        /// removes the item from the level's pool for that round, which is what makes "Spawns In
        /// Interiors = false" the exact pre-#269 behaviour rather than an approximation of it.
        ///
        /// Passing null for <paramref name="shopPrice"/> defines no shop entry at all, and null for
        /// <paramref name="interiorWeight"/> defines no scrap entry — that is the shape every call
        /// site used before this parameter list grew, and the shape a disabled category still wants.
        /// </summary>
        /// <param name="shopEnabled">Read on each terminal redraw. False hides the store entry.</param>
        /// <param name="shopPrice">Read on each terminal redraw. Already multiplied.</param>
        /// <param name="shopDescription">Body of the store's INFO node for this item.</param>
        /// <param name="interiorWeight">Read every round. Zero removes the item from the pool.</param>
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        internal static void RegisterItem(
            string itemKey,
            Item item,
            Func<bool> shopEnabled = null,
            Func<int> shopPrice = null,
            string shopDescription = null,
            Func<int> interiorWeight = null)
        {
            if (item == null || string.IsNullOrWhiteSpace(itemKey))
                return;

            NamespacedKey<DawnItemInfo> key = NamespacedKey<DawnItemInfo>.From(ItemNamespace, itemKey);
            DawnLib.DefineItem(key, item, builder =>
            {
                if (shopPrice != null)
                {
                    string itemName = item.itemName;
                    builder.DefineShop(shop =>
                    {
                        shop.OverrideCost(new FuncProvider<int>(shopPrice));
                        shop.SetPurchasePredicate(new ConfigGatedPurchasePredicate(shopEnabled));
                        TerminalNode info = BuildInfoNode(itemName, shopDescription);
                        if (info != null)
                            shop.OverrideInfoNode(info);
                    });
                }

                if (interiorWeight != null)
                    builder.DefineScrap(scrap => scrap.SetWeights(w => w.SetGlobalWeight(new FuncWeighted(interiorWeight))));
            });
        }

        /// <summary>
        /// The store's INFO node. DawnLib's own <c>TerminalNodeBuilder</c> is internal, so the node
        /// is built directly — it is a plain <c>ScriptableObject</c> and DawnLib only ever reads
        /// <c>displayText</c> off it. Marked hide-and-dont-save so a scene change cannot collect it
        /// out from under the immutable info graph that now holds a reference to it.
        /// </summary>
        private static TerminalNode BuildInfoNode(string itemName, string description)
        {
            if (string.IsNullOrWhiteSpace(description))
                return null;

            try
            {
                var node = ScriptableObject.CreateInstance<TerminalNode>();
                node.name = "Y4NGZ_" + (itemName ?? "item") + "_InfoNode";
                node.displayText = description.TrimEnd() + "\n\n";
                node.clearPreviousText = true;
                node.maxCharactersToType = 35;
                node.hideFlags = HideFlags.HideAndDontSave;
                UnityEngine.Object.DontDestroyOnLoad(node);
                return node;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning(
                    $"[Y4NGZWeapons] Could not build the store info node for '{itemName}'; " +
                    $"DawnLib's placeholder text stands: {e.Message}");
                return null;
            }
        }

        /// <summary>Spawn weight read from a config-backed delegate, once per weight recomputation.</summary>
        private sealed class FuncWeighted : IWeighted
        {
            private readonly Func<int> _weight;

            internal FuncWeighted(Func<int> weight)
            {
                _weight = weight;
            }

            public int GetWeight()
            {
                try
                {
                    return Math.Max(0, _weight != null ? _weight() : 0);
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning($"[Y4NGZWeapons] Spawn weight read failed; treating as 0: {e.Message}");
                    return 0;
                }
            }
        }

        /// <summary>
        /// Hides the store entry while its "Purchasable In Shop" toggle is off.
        /// <c>Hidden()</c> rather than <c>Fail()</c>: a failed purchase still PRINTS the item in the
        /// store list and refuses it at the till, which would advertise weapons a lobby has decided
        /// are not for sale.
        /// </summary>
        private sealed class ConfigGatedPurchasePredicate : ITerminalPurchasePredicate
        {
            private readonly Func<bool> _enabled;

            internal ConfigGatedPurchasePredicate(Func<bool> enabled)
            {
                _enabled = enabled;
            }

            public TerminalPurchaseResult CanPurchase()
            {
                try
                {
                    if (_enabled == null || _enabled())
                        return TerminalPurchaseResult.Success();
                }
                catch (Exception e)
                {
                    Plugin.Log?.LogWarning(
                        $"[Y4NGZWeapons] Shop predicate read failed; hiding the entry: {e.Message}");
                }

                return TerminalPurchaseResult.Hidden();
            }
        }
    }
}
