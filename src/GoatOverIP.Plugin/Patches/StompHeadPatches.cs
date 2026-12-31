using GoatOverIP.Plugin.Runtime;
using HarmonyLib;

namespace GoatOverIP.Plugin.Patches
{
    [HarmonyPatch(typeof(EnemyDropper))]
    internal static class StompHeadPatches
    {
        [HarmonyPostfix, HarmonyPatch("Start")]
        private static void Start(EnemyDropper __instance) => StompHeads.Add(__instance);

        [HarmonyPostfix, HarmonyPatch("FixedUpdate")]
        private static void Update(EnemyDropper __instance) => StompHeads.AfterUpdate(__instance);

        [HarmonyPrefix, HarmonyPatch("UpdateAsleep")]
        private static bool Asleep(EnemyDropper __instance) => StompHeads.BeforeDecision(__instance);

        [HarmonyPrefix, HarmonyPatch("UpdateOnFloor")]
        private static bool OnFloor(EnemyDropper __instance) => StompHeads.BeforeDecision(__instance);

        [HarmonyPrefix, HarmonyPatch("UpdateScanning")]
        private static bool Scanning(EnemyDropper __instance) => StompHeads.BeforeDecision(__instance);
    }
}
