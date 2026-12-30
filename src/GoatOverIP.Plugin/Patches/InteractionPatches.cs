using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace GoatOverIP.Plugin.Patches
{
    [HarmonyPatch]
    internal static class InteractionPatches
    {
        // Vanilla dispatches secondary/third/fourth actions directly in Update, and primary
        // actions virtually on subclasses. Filtering the native selection covers all of them.
        [HarmonyTranspiler, HarmonyPatch(typeof(Interactor), "Update")]
        private static IEnumerable<CodeInstruction> FilterSelection(IEnumerable<CodeInstruction> instructions)
        {
            var filter = AccessTools.Method(typeof(InteractionPatches), nameof(OnSelection));
            int searches = 0;
            foreach (var instruction in instructions)
            {
                yield return instruction;
                if (instruction.operand is MethodInfo method && method.DeclaringType == typeof(Interactor) &&
                    method.Name == "GetClosestInteraction" && method.IsGenericMethod)
                {
                    searches++;
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Call, filter);
                }
            }
            if (searches == 0) throw new MissingMethodException("Interactor.Update no longer selects an interaction");
        }

        private static void OnSelection(Interactor actor) => Plugin.Runtime?.InteractionSync?.OnSelection(actor);

        // The end-of-frame coroutine can still run after losing focus or leaving a room.
        [HarmonyPrefix, HarmonyPatch(typeof(Interactor), "Interact")]
        private static bool Interact(Interactor __instance, Interaction interaction) =>
            Plugin.Runtime?.InteractionSync?.CanDispatch(__instance, interaction) ?? true;
    }
}
