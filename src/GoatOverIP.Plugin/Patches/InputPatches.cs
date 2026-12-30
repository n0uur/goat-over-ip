using HarmonyLib;
using UnityEngine;

namespace GoatOverIP.Plugin.Patches
{
    [HarmonyPatch(typeof(InputSource))]
    public static class InputPatches
    {
        private static bool ShouldBlockInput(PlayerFarming playerFarming)
        {
            if (Plugin.Options == null) return false;

            // Never allow local hardware to control the remote player's avatar.
            if (playerFarming != null && Plugin.Runtime != null && Plugin.Runtime.Session.IsActive)
            {
                if (Plugin.Runtime.RemotePlayers.IsRemotePlayer(playerFarming))
                {
                    return true;
                }
            }

            // Dual-instance focus gating: when unfocused, suppress input unless gamepad-unfocused is enabled.
            if (Plugin.Options.FocusGatedInput.Value && !Application.isFocused)
            {
                if (!Plugin.Options.AllowGamepadUnfocused.Value)
                {
                    return true;
                }
            }

            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(nameof(InputSource.GetButtonDown), typeof(int), typeof(PlayerFarming))]
        private static bool GetButtonDown_Prefix(PlayerFarming playerFarming, ref bool __result)
        {
            if (ShouldBlockInput(playerFarming))
            {
                __result = false;
                return false;
            }
            return true;
        }

        [HarmonyPrefix]
        [HarmonyPatch("GetButtonHeld", typeof(int), typeof(PlayerFarming))]
        private static bool GetButtonHeld_Prefix(PlayerFarming playerFarming, ref bool __result)
        {
            if (ShouldBlockInput(playerFarming))
            {
                __result = false;
                return false;
            }
            return true;
        }

        [HarmonyPrefix]
        [HarmonyPatch("GetButtonUp", typeof(int), typeof(PlayerFarming))]
        private static bool GetButtonUp_Prefix(PlayerFarming playerFarming, ref bool __result)
        {
            if (ShouldBlockInput(playerFarming))
            {
                __result = false;
                return false;
            }
            return true;
        }

        [HarmonyPrefix]
        [HarmonyPatch("GetAxis", typeof(int), typeof(PlayerFarming))]
        private static bool GetAxis_Prefix(PlayerFarming playerFarming, ref float __result)
        {
            if (ShouldBlockInput(playerFarming))
            {
                __result = 0f;
                return false;
            }
            return true;
        }
    }
}
