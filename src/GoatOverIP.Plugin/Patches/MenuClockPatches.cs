using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using UnityEngine;

namespace GoatOverIP.Plugin.Patches
{
    // Every place where a player's own controls wait for time to go on.
    [HarmonyPatch]
    internal static class MenuClockPatches
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (Type type in new[] { typeof(Interactor), typeof(PlayerController), typeof(PlayerFarming), typeof(PlayerWeapon), typeof(PlayerSpells) })
                yield return AccessTools.Method(type, "Update");
        }

        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> AskMenuClock(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            MethodInfo native = AccessTools.PropertyGetter(typeof(Time), nameof(Time.timeScale));
            int found = 0;
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction.Calls(native))
                {
                    found++;
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(instruction);
                    instruction.operand = AccessTools.Method(typeof(MenuClock), nameof(MenuClock.TimeFor));
                }
                yield return instruction;
            }
            if (found == 0) throw new MissingMethodException($"{original.DeclaringType?.Name}.Update no longer waits for time");
        }
    }
}
