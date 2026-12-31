using HarmonyLib;
using GoatOverIP.Plugin.Runtime;
using UnityEngine;

namespace GoatOverIP.Plugin.Patches
{
    [HarmonyPatch]
    public static class CameraPatches
    {
        private const float LongestWalkIn = 15f;
        private static float _walkInSince = -1f;
        private static bool _walkInSeen;

        // Native moves the camera's goal from 12 to 4 when the last one falls, and freezes time, on which the camera itself depends.
        // It then stops after the first step. The client copies this camera.
        private static void CloseIn(MultiplayerRuntime runtime)
        {
            CameraFollowTarget cam = CameraFollowTarget.Instance;
            if (cam == null || Time.timeScale > 0f || !runtime.Session.IsHost || !runtime.CombatSync.BothFell ||
                runtime.RemotePlayers.LocalPlayer?.state?.CURRENT_STATE != StateMachine.State.GameOver) return;
            cam.distance = Mathf.Lerp(cam.distance, cam.targetDistance, 1f - Mathf.Exp(-12f * Mathf.Min(Time.unscaledDeltaTime, 0.1f)));
        }

        internal static void BeginWalkIn()
        {
            _walkInSince = Time.unscaledTime;
            _walkInSeen = false;
        }

        // A crusade begins with a close-up of the first player. Each body that is created meanwhile puts itself into view as well,
        // and with two in view the native camera forgets the close-up and steps back to show both.
        internal static void LateTick(MultiplayerRuntime runtime)
        {
            CloseIn(runtime);
            if (_walkInSince < 0f) return;
            bool playing = LetterBox.IsPlaying;
            _walkInSeen |= playing;
            if (!runtime.Session.IsActive || (_walkInSeen && !playing) || Time.unscaledTime - _walkInSince > LongestWalkIn)
            {
                _walkInSince = -1f;
                return;
            }
            CameraFollowTarget cam = CameraFollowTarget.Instance;
            if (!playing || cam == null) return;
            // Nobody started this scene, so it is the Lamb's on both screens.
            PlayerFarming lamb = PlayerFarming.players.Find(p => p != null && p.isLamb);
            PlayerFarming goat = PlayerFarming.players.Find(p => p != null && !p.isLamb);
            if (lamb == null || goat == null || lamb.CameraBone == null || !cam.Contains(goat.CameraBone)) return;
            cam.RemoveTarget(goat.CameraBone);
            if (!cam.Contains(lamb.CameraBone)) cam.targets.Add(new CameraFollowTarget.Target(lamb.CameraBone, 1f));
        }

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
