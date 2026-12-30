using System;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;

namespace GoatOverIP.Plugin.Patches
{
    [HarmonyPatch]
    public static class CultStatePatches
    {
        // Only the host simulates the cult.
        [HarmonyPrefix, HarmonyPatch(typeof(TimeManager), nameof(TimeManager.Simulate))]
        private static bool Simulate(float deltaGameTime)
        {
            if (!ClientClock.Active) return true;
            ClientClock.Advance(deltaGameTime);
            return false;
        }

        // SimulationManager burns furnace fuel outside of TimeManager.Simulate.
        [HarmonyPrefix, HarmonyPatch(typeof(StructureBrain), nameof(StructureBrain.UpdateFuel))]
        private static bool UpdateFuel(StructureBrain __instance) => !(__instance is Structures_Furnace) || !ClientClock.Active;

        [HarmonyPostfix, HarmonyPatch(typeof(SimulationManager), nameof(SimulationManager.SkipToPhase), typeof(DayPhase), typeof(Action))]
        private static void SkipToPhase(DayPhase phase) => Plugin.Runtime?.CultState?.OnSkipToPhase(phase);
    }
}
