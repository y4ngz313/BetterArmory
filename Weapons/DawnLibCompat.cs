using System;
using System.Collections.Generic;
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
    /// <b>This file is the only place that names a DawnLib type.</b> Callers hand in plain
    /// delegates for the shop (<c>Func&lt;bool&gt;</c>, <c>Func&lt;int&gt;</c>), a fixed interior
    /// weight, and for an external weapon with its own moon list a <c>Func&lt;ScrapMoon, int&gt;</c>
    /// over the DawnLib-free <see cref="ScrapMoon"/>; the <c>IProvider</c> /
    /// <c>IContextualProvider</c> / <c>ITerminalPurchasePredicate</c> implementations that wrap them
    /// live here as private nested types.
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
        /// <b>The shop is live; the spawn weight is fixed here.</b> DawnLib re-reads the price
        /// provider on every terminal redraw (<c>Terminal.LoadNewNode</c> / <c>TextPostProcess</c>)
        /// and asks the purchase predicate on each redraw whether the entry is printed at all. The
        /// interior weight is a number handed to DawnLib once, at this call; DawnLib applies it to the
        /// level's pool on every <c>RoundManager.SpawnScrapInLevel</c>, and a weight of 0 keeps the
        /// item out of that spawn. A config change to it therefore applies at the next launch.
        ///
        /// LunarConfig 0.4.3, when installed, replaces each item's whole weight table when DawnLib
        /// freezes its moons, and bakes the weight registered here once per moon as its default (an
        /// item at 0 is left out of its default lists, but can still be listed there). A fixed weight
        /// makes that default the same on every moon.
        ///
        /// Passing null for <paramref name="shopPrice"/> defines no shop entry, and null for
        /// <paramref name="interiorWeight"/> defines no scrap entry.
        /// </summary>
        /// <param name="shopEnabled">Read on each terminal redraw. False hides the store entry.</param>
        /// <param name="shopPrice">Read on each terminal redraw. Already multiplied.</param>
        /// <param name="shopDescription">Body of the store's INFO node for this item.</param>
        /// <param name="interiorWeight">Fixed at this call. Zero still defines the scrap entry.</param>
        /// <param name="interiorMoonWeight">Optional, used only with <paramref name="interiorWeight"/>,
        /// in its place: an external weapon's weight per moon over a moon list fixed when it
        /// registered. DawnLib asks it for the moon being weighted; zero keeps the item out of that
        /// moon's spawn.</param>
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        internal static void RegisterItem(
            string itemKey,
            Item item,
            Func<bool> shopEnabled = null,
            Func<int> shopPrice = null,
            string shopDescription = null,
            int? interiorWeight = null,
            Func<ScrapMoon, int> interiorMoonWeight = null)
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
                {
                    int weight = Math.Max(0, interiorWeight.Value);
                    builder.DefineScrap(scrap => scrap.SetWeights(w =>
                    {
                        if (interiorMoonWeight != null)
                            w.SetGlobalWeight(new MoonWeightProvider(interiorMoonWeight));
                        else
                            w.SetGlobalWeight(weight);
                    }));
                }
            });
        }

        // The text each INFO node was built from, so the page can name the keys bound when it is shown.
        private static readonly Dictionary<TerminalNode, string> InfoDescriptions = new Dictionary<TerminalNode, string>();

        /// <summary>
        /// The store's INFO node. DawnLib's own <c>TerminalNodeBuilder</c> is internal, so the node
        /// is built directly — it is a plain <c>ScriptableObject</c> and DawnLib only ever reads
        /// <c>displayText</c> off it. Marked hide-and-dont-save so a scene change cannot collect it
        /// out from under the immutable info graph that now holds a reference to it. Keys the
        /// description names (<c>{ActivateItem}</c>, see <see cref="KeyLabels"/>) are written into
        /// <c>displayText</c> by <see cref="RefreshInfoText"/> each time the terminal loads the node.
        /// </summary>
        private static TerminalNode BuildInfoNode(string itemName, string description)
        {
            if (string.IsNullOrWhiteSpace(description))
                return null;

            try
            {
                var node = ScriptableObject.CreateInstance<TerminalNode>();
                node.name = "Y4NGZ_" + (itemName ?? "item") + "_InfoNode";
                node.displayText = InfoText(description);
                node.clearPreviousText = true;
                node.maxCharactersToType = 35;
                node.hideFlags = HideFlags.HideAndDontSave;
                UnityEngine.Object.DontDestroyOnLoad(node);
                InfoDescriptions[node] = description;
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

        /// <summary>Rewrites <paramref name="node"/>'s text with the keys bound now when it is one of
        /// this plugin's INFO nodes; any other node is left alone.</summary>
        internal static void RefreshInfoText(TerminalNode node)
        {
            if (node != null && InfoDescriptions.TryGetValue(node, out string description))
                node.displayText = InfoText(description);
        }

        private static string InfoText(string description) => KeyLabels.Resolve(description).TrimEnd() + "\n\n";

        /// <summary>
        /// The only contextual weight: an external weapon's weight per moon, asked by DawnLib for the
        /// moon being weighted. The moon reaches the delegate as a <see cref="ScrapMoon"/>; the
        /// delegate resolves a moon list fixed when the weapon registered. A delegate that throws is
        /// logged once and weighs 0, so it never breaks DawnLib's update for other items.
        /// </summary>
        private sealed class MoonWeightProvider : IContextualProvider<int?, DawnMoonInfo, SpawnWeightContext>
        {
            private readonly Func<ScrapMoon, int> _weight;
            private bool _warned;

            internal MoonWeightProvider(Func<ScrapMoon, int> weight)
            {
                _weight = weight;
            }

            public int? Provide(DawnMoonInfo info, SpawnWeightContext ctx)
            {
                if (info == null || _weight == null)
                    return 0;

                try
                {
                    return Math.Max(0, _weight(ToScrapMoon(info)));
                }
                catch (Exception e)
                {
                    if (!_warned)
                    {
                        _warned = true;
                        Plugin.Log?.LogWarning($"[Y4NGZWeapons] Per-moon spawn weight read failed; treating as 0: {e.Message}");
                    }
                    return 0;
                }
            }

            /// <summary>The moon's names (planet name without its number, DawnLib's numberless planet name,
            /// planet name, key name, full key) and tags (key name, full key each).</summary>
            private static ScrapMoon ToScrapMoon(DawnMoonInfo info)
            {
                string planetName = info.Level != null ? info.Level.PlanetName : null;
                string numberless = planetName != null ? info.GetNumberlessPlanetName() : null;
                string stripped = ScrapMoon.StripLevelNumber(planetName);
                var names = new List<string>(5);
                AddAlias(names, stripped);
                AddAlias(names, numberless);
                AddAlias(names, planetName);
                NamespacedKey key = info.Key;
                if (key != null)
                {
                    AddAlias(names, key.Key);
                    AddAlias(names, key.ToString());
                }

                var tags = new List<string>();
                IEnumerable<NamespacedKey> allTags = info.AllTags();
                if (allTags != null)
                {
                    foreach (NamespacedKey tag in allTags)
                    {
                        if (tag == null)
                            continue;
                        AddAlias(tags, tag.Key);
                        AddAlias(tags, tag.ToString());
                    }
                }

                return new ScrapMoon(!string.IsNullOrWhiteSpace(stripped) ? stripped : numberless ?? key?.Key, names, tags);
            }

            private static void AddAlias(List<string> aliases, string alias)
            {
                if (string.IsNullOrWhiteSpace(alias))
                    return;
                alias = alias.Trim();
                for (int i = 0; i < aliases.Count; i++)
                {
                    if (string.Equals(aliases[i], alias, StringComparison.OrdinalIgnoreCase))
                        return;
                }
                aliases.Add(alias);
            }
        }

        /// <summary>
        /// Hides the store entry while the caller's shop delegate says the item is not for sale.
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
                    if (LogGate.Once("BetterArmory.DawnLib.shopPredicate", LogScope.Round))
                    {
                        Plugin.Log?.LogWarning(
                            $"[Y4NGZWeapons] Shop predicate read failed; hiding the entry: {e.Message}");
                    }
                }

                return TerminalPurchaseResult.Hidden();
            }
        }
    }
}
