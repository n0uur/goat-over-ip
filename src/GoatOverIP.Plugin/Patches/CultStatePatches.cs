using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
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

        // The bar counts for itself what the followers have eaten. A guest has nobody to count, and dividing by nobody leaves no number at all,
        // which every bar that is ever set to it keeps.
        [HarmonyPrefix, HarmonyPatch(typeof(HungerBar), "GetCount")]
        private static bool CountHunger(out float __state)
        {
            __state = DataManager.Instance.HungerBarCount;
            return !ClientClock.Active;
        }

        // A host whose followers are still on their way has nobody to count either.
        [HarmonyPostfix, HarmonyPatch(typeof(HungerBar), "GetCount")]
        private static void Counted(float __state)
        {
            if (float.IsNaN(DataManager.Instance.HungerBarCount)) DataManager.Instance.HungerBarCount = float.IsNaN(__state) ? 0f : __state;
        }

        // It counts once more when it is first shown.
        [HarmonyPatch]
        private static class RevealHungerPatch
        {
            private static MethodBase TargetMethod() => AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(HungerBar), "RevealRoutine"));

            private static void Count(float count)
            {
                if (!ClientClock.Active && !float.IsNaN(count)) DataManager.Instance.HungerBarCount = count;
            }

            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                MethodInfo native = AccessTools.PropertySetter(typeof(HungerBar), "Count");
                foreach (CodeInstruction line in code)
                {
                    if (line.Calls(native)) line.operand = AccessTools.Method(typeof(RevealHungerPatch), nameof(Count));
                    yield return line;
                }
            }
        }

        // SimulationManager burns furnace fuel outside of TimeManager.Simulate.
        [HarmonyPrefix, HarmonyPatch(typeof(StructureBrain), nameof(StructureBrain.UpdateFuel))]
        private static bool UpdateFuel(StructureBrain __instance) => !(__instance is Structures_Furnace) || !ClientClock.Active;

        [HarmonyPostfix, HarmonyPatch(typeof(SimulationManager), nameof(SimulationManager.SkipToPhase), typeof(DayPhase), typeof(Action))]
        private static void SkipToPhase(DayPhase phase) => Plugin.Runtime?.CultState?.OnSkipToPhase(phase);
    }
}
