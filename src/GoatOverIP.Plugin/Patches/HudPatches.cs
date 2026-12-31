using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using GoatOverIP.Core.Sync;
using GoatOverIP.Plugin.Runtime;
using GoatOverIP.Plugin.UI;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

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

        // Whoever is far below stands behind the slanted camera, and what is behind a camera comes out mirrored: up instead of down, or even
        // in the middle of the screen. Native corrects this for its other markers. On one shared camera no player ever gets there.
        [HarmonyPostfix, HarmonyPatch(typeof(PlayerFarming), nameof(PlayerFarming.IsPlayerWithinScreenView), new[] { typeof(Vector3) }, new[] { ArgumentType.Out })]
        private static void BehindIsNotOnScreen(ref Vector3 screenPos, ref bool __result)
        {
            if (screenPos.z < 0f) __result = false;
        }

        private static readonly AccessTools.FieldRef<HUD_Manager, Image> WidgetOne = AccessTools.FieldRefAccess<HUD_Manager, Image>("_playerOneWidget");
        private static readonly AccessTools.FieldRef<HUD_Manager, Image> WidgetTwo = AccessTools.FieldRefAccess<HUD_Manager, Image>("_playerTwoWidget");
        private static readonly AccessTools.FieldRef<HUD_Manager, RectTransform> ArrowOne = AccessTools.FieldRefAccess<HUD_Manager, RectTransform>("_playerOneArrow");
        private static readonly AccessTools.FieldRef<HUD_Manager, RectTransform> ArrowTwo = AccessTools.FieldRefAccess<HUD_Manager, RectTransform>("_playerTwoArrow");

        // Points the way this player would have to walk, clear of the bar at the top and what is listed on the right.
        [HarmonyPostfix, HarmonyPatch(typeof(HUD_Manager), "Update")]
        private static void PlaceMarker(HUD_Manager __instance)
        {
            MultiplayerRuntime runtime = Plugin.Runtime;
            if (runtime?.Session?.IsActive != true || PlayerFarming.players.Count < 2) return;
            PlayerFarming local = runtime.RemotePlayers.LocalPlayer, partner = runtime.RemotePlayers.RemotePlayer;
            if (local == null || partner == null) return;
            bool first = PlayerFarming.players[0] == partner;
            Image widget = first ? WidgetOne(__instance) : WidgetTwo(__instance);
            if (widget == null || !widget.gameObject.activeSelf) return;
            Camera camera = CameraManager.instance.CameraRef;
            Vector3 way = partner.transform.position - local.transform.position;
            way.z = 0f;
            if (camera == null || way.sqrMagnitude < 0.01f) return;

            // A single step is always in front of the camera.
            Vector3 from = camera.WorldToScreenPoint(local.transform.position);
            Vector3 step = camera.WorldToScreenPoint(local.transform.position + way.normalized) - from;
            var direction = new Vector2(step.x, step.y).normalized;
            Rect size = widget.rectTransform.rect;
            float halfWidth = size.width * 0.5f, halfHeight = size.height * 0.5f;
            (float x, float y) = EdgePointer.Reach(from.x, from.y, direction.x, direction.y,
                Screen.width * (5f / 192f) + halfWidth, Screen.height * (5f / 108f) + halfHeight,
                Screen.width * (155f / 192f) - halfWidth, Screen.height * 0.9f - halfHeight);
            widget.rectTransform.position = new Vector2(x, y);
            RectTransform arrow = first ? ArrowOne(__instance) : ArrowTwo(__instance);
            if (arrow != null) arrow.up = -direction;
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
