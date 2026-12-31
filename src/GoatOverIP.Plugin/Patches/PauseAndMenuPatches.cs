using HarmonyLib;
using Lamb.UI.PauseMenu;
using UnityEngine;

namespace GoatOverIP.Plugin.Patches
{
    [HarmonyPatch]
    public static class PauseAndMenuPatches
    {
        // UIPauseMenuController.Update unconditionally sets Time.timeScale = 0f every frame.
        // Restore Time.timeScale = 1f immediately unless BOTH players are paused!
        [HarmonyPostfix]
        [HarmonyPatch(typeof(UIPauseMenuController), "Update")]
        private static void UIPauseMenuController_Update_Postfix()
        {
            if (Plugin.Runtime != null && !Plugin.Runtime.IsWorldFreezeAllowed && Time.timeScale == 0f)
            {
                Runtime.MenuClock.OnRestarted();
                Time.timeScale = 1f;
            }
        }
    }
}
