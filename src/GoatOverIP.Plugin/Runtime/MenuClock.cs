using System.Collections.Generic;
using Lamb.UI;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // Most native menus stop time, and that alone keeps the clicks and keys meant for them from the player in the world behind.
    // Online the world has to go on for the partner, so time is started again. For the player who has the menu open it stays
    // stopped as far as their own controls are concerned.
    internal static class MenuClock
    {
        private static readonly List<UIMenuBase> Stopping = new List<UIMenuBase>();
        private static readonly System.Predicate<UIMenuBase> Closed = menu => menu == null || !UIMenuBase.ActiveMenus.Contains(menu) && !menu.IsHiding;

        /// <summary>Time was stopped and is about to be started again. The menu on top is the one that did it.</summary>
        public static void OnRestarted()
        {
            int count = UIMenuBase.ActiveMenus.Count;
            if (count == 0) return;
            UIMenuBase menu = UIMenuBase.ActiveMenus[count - 1];
            if (menu == null || Stopping.Contains(menu)) return;
            bool first = !IsHolding;
            Stopping.Add(menu);
            if (first) Halt(Plugin.Runtime?.RemotePlayers?.LocalPlayer);
        }

        // Until it is gone, not just closing: the press that closes a menu must not open the next one.
        public static bool IsHolding
        {
            get
            {
                if (Stopping.Count > 0) Stopping.RemoveAll(Closed);
                return Stopping.Count > 0;
            }
        }

        public static void Clear() => Stopping.Clear();

        /// <summary>Stands in for Time.timeScale in the controls of a player.</summary>
        public static float TimeFor(MonoBehaviour control)
        {
            float time = Time.timeScale;
            if (time == 0f || Stopping.Count == 0 || !IsHolding) return time;
            MultiplayerRuntime runtime = Plugin.Runtime;
            PlayerFarming local = runtime?.RemotePlayers?.LocalPlayer;
            if (local == null || control == null || control.gameObject != local.gameObject || runtime.NativeSequencePlaying) return time;
            // Being hit, falling and walking to a place go on: the world does too.
            return !local.GoToAndStopping && !local.IsKnockedOut && IsCalm(local.state.CURRENT_STATE) ? 0f : time;
        }

        private static bool IsCalm(StateMachine.State state) =>
            state == StateMachine.State.Idle || state == StateMachine.State.Moving || state == StateMachine.State.InActive ||
            state == StateMachine.State.Idle_Winter || state == StateMachine.State.Moving_Winter;

        // With time stopped nobody would keep sliding either.
        private static void Halt(PlayerFarming local)
        {
            if (local == null || local.state == null || local.GoToAndStopping || local.IsKnockedOut) return;
            if (local.state.CURRENT_STATE == StateMachine.State.Moving) local.state.CURRENT_STATE = StateMachine.State.Idle;
            else if (local.state.CURRENT_STATE == StateMachine.State.Moving_Winter) local.state.CURRENT_STATE = StateMachine.State.Idle_Winter;
            else if (!IsCalm(local.state.CURRENT_STATE)) return;
            if (local.playerController != null) local.playerController.speed = 0f;
            UnitObject body = local.unitObject;
            if (body != null) body.vx = body.vy = body.moveVX = body.moveVY = 0f;
        }
    }
}
