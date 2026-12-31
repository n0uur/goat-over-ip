using System;
using System.Collections.Generic;
using Lamb.UI;
using Lamb.UI.MainMenu;
using MMTools;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GoatOverIP.Plugin.Runtime
{
    // A guest stands in the host's cult, which is never saved on this machine. Without the host there is nothing to do in it,
    // so the way out leads to the main menu, the same way the game's own button goes.
    public sealed class GuestExit
    {
        private const float LongestWait = 15f;

        private readonly MultiplayerRuntime _runtime;
        private readonly FileLogger _log;
        private bool _leaving;
        private float _since;

        /// <summary>Why the guest is back in the main menu, for it to tell. Null after a disconnect of their own.</summary>
        internal string Farewell { get; set; }

        public GuestExit(MultiplayerRuntime runtime, FileLogger log)
        {
            _runtime = runtime;
            _log = log;
        }

        /// <summary>Ask before the session ends. A guest whose own cult is still loaded only failed to join, and stays.</summary>
        internal bool InHostsCult => _runtime.Session.IsClient && _runtime.SaveSync.IsTemporaryCult && SceneManager.GetActiveScene().name != "Main Menu";

        internal void Begin(string farewell)
        {
            Farewell = farewell;
            if (_leaving) return;
            _leaving = true;
            _since = Time.unscaledTime;
            _log.Info("[EXIT] The guest goes back to the main menu.");
        }

        internal void Tick()
        {
            if (!_leaving) return;
            // Joined again meanwhile, or got there another way.
            if (_runtime.Session.IsActive || SceneManager.GetActiveScene().name == "Main Menu")
            {
                _leaving = false;
                return;
            }
            // One scene change at a time. One that waits for the host would wait for ever.
            if (MMTransition.IsPlaying)
            {
                if (Time.unscaledTime - _since < LongestWait) return;
                MMTransition.StopCurrentTransition();
            }
            _leaving = false;
            GoToMainMenu();
        }

        // UIPauseMenuController.LoadMainMenu, without a pause menu.
        private void GoToMainMenu()
        {
            CloseMenus();
            Time.timeScale = 1f;
            Try(() => { if (LetterBox.IsPlaying) LetterBox.Hide(false); });
            Try(() => { if (CoopManager.CoopActive) CoopManager.RemovePlayerFromMenu(); });
            Try(SimulationManager.Pause);
            Try(FollowerManager.Reset);
            Try(StructureManager.Reset);
            Try(UIDynamicNotificationCenter.Reset);
            Try(() => MonoSingleton<UIManager>.Instance.ResetPreviousCursor());
            Try(TwitchManager.Abort);
            PlayerFarming.AutoRespawn = false;
            MMTransition.ForceShowIcon = true;
            MMTransition.Play(MMTransition.TransitionType.ChangeSceneAutoResume, MMTransition.Effect.BlackFade, "Main Menu", 1f, "", CloseMenus);
        }

        private void CloseMenus()
        {
            foreach (UIMenuBase menu in new List<UIMenuBase>(UIMenuBase.ActiveMenus))
                Try(() => { if (menu != null && !(menu is UIMainMenuController)) menu.Hide(immediate: true); });
            UIMenuBase.ActiveMenus.RemoveAll(menu => menu == null);
        }

        // Whatever state the lost cult is in, one step that fails must not keep the player there.
        private void Try(Action step)
        {
            try { step(); }
            catch (Exception e) { _log.Warn($"[EXIT] {e.GetType().Name} on the way to the main menu: {e.Message}"); }
        }
    }
}
