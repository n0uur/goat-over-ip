using GoatOverIP.Plugin.UI;
using HarmonyLib;
using Lamb.UI.MainMenu;
using Lamb.UI.PauseMenu;

namespace GoatOverIP.Plugin.Patches
{
    [HarmonyPatch]
    internal static class OnlineMenuPatches
    {
        private static OnlineMenu Menu => Plugin.Runtime?.Menu;

        [HarmonyPostfix, HarmonyPatch(typeof(MainMenu), nameof(MainMenu.Start))]
        private static void MainMenu_Start(MainMenu __instance) => Menu?.AddTo(__instance);

        [HarmonyPrefix, HarmonyPatch(typeof(UIPauseMenuController), "RefreshCoopText")]
        private static void RefreshCoopText_Prefix(UIPauseMenuController __instance) => Menu?.BeforeCoopText(__instance);

        [HarmonyPostfix, HarmonyPatch(typeof(UIPauseMenuController), "RefreshCoopText")]
        private static void RefreshCoopText_Postfix(UIPauseMenuController __instance) => Menu?.AfterCoopText(__instance);

        // Online, native would take the partner for a second local player and remove them.
        [HarmonyPrefix, HarmonyPatch(typeof(UIPauseMenuController), "OnCoopButtonPressed")]
        private static bool OnCoopButtonPressed(UIPauseMenuController __instance) => Menu?.BeforeCoopPressed(__instance) ?? true;
    }
}
