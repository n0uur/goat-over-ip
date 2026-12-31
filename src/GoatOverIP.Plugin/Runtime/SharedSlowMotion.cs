using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using HarmonyLib;
using MMTools;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // Aiming a curse slows the world down. The enemies live on the host, so one slow machine alone means nothing to a guest and
    // too much to a host. As on one screen, the aim of either player slows both.
    internal static class SharedSlowMotion
    {
        // Player states arrive 25 times a second. A partner who fell silent must not keep this world slow.
        private const float Silence = 1f;

        private static readonly AccessTools.FieldRef<PlayerSpells, float> AimTimer = AccessTools.FieldRefAccess<PlayerSpells, float>("aimTimer");
        private static float _applied = 1f;

        /// <summary>After all native updates: each of the two players would otherwise reset the speed the other one asked for.</summary>
        internal static void LateTick(MultiplayerRuntime runtime)
        {
            float wanted = Wanted(runtime);
            if (wanted < 1f)
            {
                // A world that stands still stays that way.
                if (Time.timeScale > wanted) Time.timeScale = wanted;
                _applied = wanted;
            }
            else if (_applied < 1f)
            {
                // Something else may have changed the speed meanwhile.
                if (Mathf.Approximately(Time.timeScale, _applied)) Time.timeScale = 1f;
                _applied = 1f;
            }
        }

        private static float Wanted(MultiplayerRuntime runtime)
        {
            SessionState session = runtime.Session;
            if (session == null || !session.IsActive || session.Phase != ConnectionPhase.InGame || MMTransition.IsPlaying ||
                runtime.CutsceneSync.IsPlaying || !GameManager.IsDungeon(PlayerFarming.Location)) return 1f;
            PlayerFarming local = runtime.RemotePlayers.LocalPlayer, partner = runtime.RemotePlayers.RemotePlayer;
            RemotePlayerInfo info = session.GetPrimaryRemote();
            if (local == null || partner == null || info == null) return 1f;

            float speed = 1f;
            if (local.playerSpells != null && !local.IsKnockedOut && local.state.CURRENT_STATE == StateMachine.State.Aiming && AimTimer(local.playerSpells) > 0f)
                speed = local.playerSpells.SlowMotionSpeed;
            if (info.HasState && Time.unscaledTime - info.LastStateReceivedAt < Silence && info.LastState.Location == (int)PlayerFarming.Location &&
                info.LastState.StateMachineState == (int)StateMachine.State.Aiming && partner.playerSpells != null && !partner.IsKnockedOut)
                speed = Mathf.Min(speed, partner.playerSpells.SlowMotionSpeed);
            return speed;
        }
    }
}
