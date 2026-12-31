using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace GoatOverIP.Plugin.Patches
{
    // Holding the button to go home belongs to the first player. For the guest that is the Lamb's avatar, whose button is on another machine:
    // the native code would see it let go at once. Here the ring and the camera follow what the Lamb does.
    [HarmonyPatch(typeof(PlayerReturnToBase), "Update")]
    internal static class ReturnToBasePatches
    {
        private const float Farther = 15f;
        private static bool _away;

        private static bool Prefix(Image ___ProgressRing, float ___Duration, ref float ___Timer)
        {
            var runtime = Plugin.Runtime;
            if (runtime?.Session?.IsClient != true || PlayerFarming.players.Count == 0) return true;
            PlayerFarming lamb = PlayerFarming.players[0];
            if (lamb == null || lamb.state == null || !runtime.RemotePlayers.IsRemotePlayer(lamb)) return true;
            bool goes = lamb.state.CURRENT_STATE == StateMachine.State.Meditate && lamb.gameObject.activeInHierarchy;
            ___Timer = Mathf.Clamp(___Timer + Time.deltaTime * (goes ? 1f : -3f), 0f, ___Duration);
            if (___ProgressRing != null) ___ProgressRing.fillAmount = ___Timer / ___Duration;
            if (goes != _away && GameManager.GetInstance() != null)
            {
                _away = goes;
                if (goes) GameManager.GetInstance().CameraSetTargetZoom(Farther);
                else GameManager.GetInstance().CameraResetTargetZoom();
            }
            return false;
        }
    }
}
