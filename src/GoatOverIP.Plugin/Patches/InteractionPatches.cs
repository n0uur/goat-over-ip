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
        // Vanilla runs the second, third and fourth action of a prompt right in Update, on the interaction itself.
        [HarmonyTranspiler, HarmonyPatch(typeof(Interactor), "Update")]
        private static IEnumerable<CodeInstruction> GateActions(IEnumerable<CodeInstruction> instructions)
        {
            var gates = new Dictionary<string, string>
            {
                [nameof(Interaction.OnSecondaryInteract)] = nameof(Second),
                [nameof(Interaction.OnThirdInteract)] = nameof(Third),
                [nameof(Interaction.OnFourthInteract)] = nameof(Fourth)
            };
            int found = 0;
            foreach (var instruction in instructions)
            {
                if (instruction.operand is MethodInfo method && method.DeclaringType == typeof(Interaction) && gates.TryGetValue(method.Name, out string gate))
                {
                    found++;
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(instruction);
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = AccessTools.Method(typeof(InteractionPatches), gate);
                }
                yield return instruction;
            }
            if (found != 3) throw new MissingMethodException("Interactor.Update no longer runs the other actions of a prompt");
        }

        private static bool May(Interactor actor, Interaction item, int action) => Plugin.Runtime?.InteractionSync?.CanDispatch(actor, item, action) ?? true;

        private static void Second(Interaction item, StateMachine state, Interactor actor)
        {
            if (May(actor, item, 2)) item.OnSecondaryInteract(state);
        }

        private static void Third(Interaction item, StateMachine state, Interactor actor)
        {
            if (May(actor, item, 3)) item.OnThirdInteract(state);
        }

        private static void Fourth(Interaction item, StateMachine state, Interactor actor)
        {
            if (May(actor, item, 4)) item.OnFourthInteract(state);
        }

        [HarmonyPrefix, HarmonyPatch(typeof(Interactor), "Interact")]
        private static bool Interact(Interactor __instance, Interaction interaction) => May(__instance, interaction, 1);
    }
}
