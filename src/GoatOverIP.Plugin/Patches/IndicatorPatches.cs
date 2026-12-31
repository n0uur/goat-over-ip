using HarmonyLib;
using TMPro;

namespace GoatOverIP.Plugin.Patches
{
    // The prompt prefab still contains the developers' keyboard mashing ("asdasdasd..."). With two players it can be seen
    // for a moment at the bottom of the screen after a scene change, before the first real prompt replaces it.
    [HarmonyPatch(typeof(Indicator), "OnEnable")]
    internal static class IndicatorPatches
    {
        private const string Placeholder = "asdasd";

        private static void Prefix(Indicator __instance)
        {
            Clear(__instance.text);
            Clear(__instance.SecondaryText);
            Clear(__instance.Thirdtext);
            Clear(__instance.Fourthtext);
            Clear(__instance.TopInfoText);
        }

        private static void Clear(TMP_Text text)
        {
            if (text != null && text.text != null && text.text.Contains(Placeholder)) text.text = string.Empty;
        }
    }
}
