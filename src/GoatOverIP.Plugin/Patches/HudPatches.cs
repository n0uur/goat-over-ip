using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using GoatOverIP.Plugin.Runtime;
using GoatOverIP.Plugin.UI;
using HarmonyLib;
using TMPro;

namespace GoatOverIP.Plugin.Patches
{
    [HarmonyPatch]
    internal static class HudPatches
    {
        private const float NativeDistance = 15f;

        // The game points to a partner who is off the screen, but only from 15 paces on: nearer than that its shared camera
        // always shows both. Here everybody has a camera of their own.
        [HarmonyTranspiler, HarmonyPatch(typeof(HUD_Manager), "Update")]
        private static IEnumerable<CodeInstruction> PointToPartner(IEnumerable<CodeInstruction> instructions)
        {
            int found = 0;
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction.opcode == OpCodes.Ldc_R4 && instruction.operand is float distance && distance == NativeDistance)
                {
                    found++;
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = AccessTools.Method(typeof(HudPatches), nameof(PointFrom));
                }
                yield return instruction;
            }
            if (found != 1) throw new MissingMethodException("HUD_Manager.Update no longer points to players");
        }

        private static float PointFrom()
        {
            MultiplayerRuntime runtime = Plugin.Runtime;
            if (runtime?.Session?.IsActive != true) return NativeDistance;
            PlayerFarming partner = runtime.RemotePlayers.RemotePlayer;
            // Somewhere else, or not summoned yet.
            return partner != null && partner.gameObject.activeInHierarchy && runtime.Arrival.Over ? -1f : float.PositiveInfinity;
        }

        private static readonly AccessTools.FieldRef<NotificationGeneric, string> Key = AccessTools.FieldRefAccess<NotificationGeneric, string>("_locKey");
        private static readonly AccessTools.FieldRef<NotificationGeneric, string[]> Words = AccessTools.FieldRefAccess<NotificationGeneric, string[]>("_nonLocalizedParameters");
        private static readonly AccessTools.FieldRef<NotificationBase, TextMeshProUGUI> Description = AccessTools.FieldRefAccess<NotificationBase, TextMeshProUGUI>("_description");

        // The mod's own words are not in the game's dictionary.
        [HarmonyPrefix, HarmonyPatch(typeof(NotificationGeneric), "Localize")]
        private static bool OwnWords(NotificationGeneric __instance)
        {
            if (Key(__instance) != NativeHud.TextKey) return true;
            string[] words = Words(__instance);
            if (words != null && words.Length > 0) Description(__instance).text = words[0];
            return false;
        }
    }
}
