using HarmonyLib;
using UnityEngine;

namespace GoatOverIP.Plugin.Patches
{
    [HarmonyPatch]
    public static class WorldSyncPatches
    {
        // ---------------- INVENTORY ----------------

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Inventory), nameof(Inventory.AddItem), typeof(int), typeof(int), typeof(bool))]
        private static void Inventory_AddItem_Postfix(int type, int quantity, bool ForceNormalInventory)
        {
            if (quantity > 0)
            {
                Plugin.Runtime?.WorldSync?.OnLocalInventoryChanged(type, quantity, ForceNormalInventory);
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Inventory), nameof(Inventory.ChangeItemQuantity), typeof(int), typeof(int), typeof(int))]
        private static void Inventory_ChangeItemQuantity_Postfix(int type, int quantity, int reserved)
        {
            // Positive changes already went through the patched AddItem overload.
            if (quantity < 0 || (quantity == 0 && reserved != 0))
                Plugin.Runtime?.WorldSync?.OnLocalInventoryChanged(type, quantity, false, reserved);
        }

        [HarmonyPostfix, HarmonyPatch(typeof(Inventory), nameof(Inventory.ClearDungeonItems))]
        private static void ClearDungeonItems() => Plugin.Runtime?.WorldSync?.HostBroadcastInventorySnapshot();

        [HarmonyPostfix, HarmonyPatch(typeof(Inventory), nameof(Inventory.RemoveDungeonItemsFromInventory))]
        private static void RemoveDungeonItems() => Plugin.Runtime?.WorldSync?.HostBroadcastInventorySnapshot();

        [HarmonyPostfix, HarmonyPatch(typeof(Inventory), nameof(Inventory.RemoveAll))]
        private static void RemoveAll() => Plugin.Runtime?.WorldSync?.HostBroadcastInventorySnapshot();
    }
}
