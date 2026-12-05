using System;
using HarmonyLib;

namespace Y4NGZUpgrades.Weapons.Patches
{
    /// <summary>
    /// Shows a store INFO page with the keys the player has bound when the terminal loads it. A
    /// rebind loads after the weapons register, so the page's text cannot be written once, when its
    /// node is built (<see cref="DawnLibCompat"/>).
    /// </summary>
    [HarmonyPatch]
    internal static class TerminalInfoPatches
    {
        [HarmonyPatch(typeof(Terminal), nameof(Terminal.LoadNewNode))]
        [HarmonyPrefix]
        private static void LoadNewNode_Prefix(TerminalNode node)
        {
            try
            {
                DawnLibCompat.RefreshInfoText(node);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"[Y4NGZWeapons] INFO page key refresh failed; the page keeps its last text: {e.Message}");
            }
        }
    }
}
