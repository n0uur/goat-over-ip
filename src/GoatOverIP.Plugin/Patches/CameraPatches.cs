using HarmonyLib;
using UnityEngine;

namespace GoatOverIP.Plugin.Patches
{
    [HarmonyPatch]
    public static class CameraPatches
    {
        [HarmonyPrefix]
        [HarmonyPatch(typeof(CameraFollowTarget), nameof(CameraFollowTarget.AddTarget))]
        private static bool AddTarget_Prefix(GameObject g)
        {
            if (Plugin.Runtime == null || !Plugin.Runtime.Session.IsActive || g == null || Plugin.Runtime.NativeSequencePlaying)
            {
                return true;
            }

            if (g.CompareTag("Player Camera Bone") || g.GetComponentInParent<PlayerFarming>() != null)
            {
                PlayerFarming pf = g.GetComponentInParent<PlayerFarming>(includeInactive: true);
                if (pf != null && Plugin.Runtime.RemotePlayers.IsRemotePlayer(pf))
                {
                    return false;
                }
            }

            return true;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(GameManager), nameof(GameManager.AddPlayerToCamera))]
        private static void AddPlayerToCamera_Postfix()
        {
            if (Plugin.Runtime == null || !Plugin.Runtime.Session.IsActive || Plugin.Runtime.NativeSequencePlaying)
            {
                return;
            }

            CameraFollowTarget cam = CameraFollowTarget.Instance;
            PlayerFarming remote = Plugin.Runtime.RemotePlayers?.RemotePlayer;
            PlayerFarming local = Plugin.Runtime.RemotePlayers?.LocalPlayer;

            if (cam == null) return;

            if (remote != null && remote.CameraBone != null && cam.Contains(remote.CameraBone))
            {
                cam.RemoveTarget(remote.CameraBone);
            }

            if (local != null && local.CameraBone != null && !cam.Contains(local.CameraBone))
            {
                cam.AddTarget(local.CameraBone, 1f);
            }
        }
    }
}
