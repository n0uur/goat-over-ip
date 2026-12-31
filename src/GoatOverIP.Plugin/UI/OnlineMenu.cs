using System;
using System.Collections;
using System.Collections.Generic;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using GoatOverIP.Plugin.Config;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using I2.Loc;
using Lamb.UI;
using Lamb.UI.MainMenu;
using Lamb.UI.PauseMenu;
using src.Extensions;
using src.UI;
using src.UINavigator;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace GoatOverIP.Plugin.UI
{
    /// <summary>
    /// The online page, reached from the pause menu's co-op button and from a button of its own in the main menu. It is the game's
    /// confirmation window with a list of buttons, so look, sound, mouse, keyboard and controller are the game's.
    /// The debug panel (MultiplayerOverlay) stays behind its key, and takes over when the game's menus cannot be used.
    /// </summary>
    public sealed class OnlineMenu : MonoBehaviour
    {
        private const float ButtonWidth = 440f, ButtonHeight = 54f, SmokePerButton = 70f;
        private const int LongestAddress = 64;

        private sealed class Option
        {
            public string Label;
            public Action Do;
            public bool Denied;
        }

        private static readonly AccessTools.FieldRef<UIMenuConfirmationWindow, MMButton> CancelOf = AccessTools.FieldRefAccess<UIMenuConfirmationWindow, MMButton>("_cancelButton");
        private static readonly AccessTools.FieldRef<UIMenuConfirmationWindow, MMButton> ConfirmOf = AccessTools.FieldRefAccess<UIMenuConfirmationWindow, MMButton>("_confirmButton");
        private static readonly AccessTools.FieldRef<UIMenuConfirmationWindow, TextMeshProUGUI> BodyOf = AccessTools.FieldRefAccess<UIMenuConfirmationWindow, TextMeshProUGUI>("_bodyText");
        private static readonly AccessTools.FieldRef<UIMenuBase, Selectable> DefaultOf = AccessTools.FieldRefAccess<UIMenuBase, Selectable>("_defaultSelectable");
        private static readonly AccessTools.FieldRef<UIMenuBase, CanvasGroup> GroupOf = AccessTools.FieldRefAccess<UIMenuBase, CanvasGroup>("_canvasGroup");
        private static readonly AccessTools.FieldRef<UICultNameMenuController, MMInputField> InputOf = AccessTools.FieldRefAccess<UICultNameMenuController, MMInputField>("_nameInputField");
        private static readonly AccessTools.FieldRef<MainMenu, Button> SettingsOf = AccessTools.FieldRefAccess<MainMenu, Button>("_settingsButton");
        private static readonly AccessTools.FieldRef<UIPauseMenuController, MMButton> CoopOf = AccessTools.FieldRefAccess<UIPauseMenuController, MMButton>("_coopButton");
        private static readonly AccessTools.FieldRef<UIPauseMenuController, TextMeshProUGUI> CoopTextOf = AccessTools.FieldRefAccess<UIPauseMenuController, TextMeshProUGUI>("_coopButtonText");
        private static readonly AccessTools.FieldRef<UIPauseMenuController, bool> CoopDenied = AccessTools.FieldRefAccess<UIPauseMenuController, bool>("DenyCoop");
        private static readonly AccessTools.FieldRef<UIPauseMenuController, bool> CoopSelected = AccessTools.FieldRefAccess<UIPauseMenuController, bool>("CoopButtonSelected");
        private static readonly System.Reflection.MethodInfo PressCoop = AccessTools.Method(typeof(UIPauseMenuController), "OnCoopButtonPressed");

        private MultiplayerRuntime _runtime;
        private LaunchOptions _options;
        private UIMenuBase _parent;
        private UIMenuConfirmationWindow _page;
        private UICultNameMenuController _typing;
        private RectTransform[] _smoke;
        private float[] _smokeHeight;
        private readonly List<MMButton> _buttons = new List<MMButton>();
        private float _nextDraw;
        private string _shown, _localLabel;
        private bool _localDenied, _localPressed, _loading;

        /// <summary>The game's menus lead here, so the debug panel need not be in the way. False once that has failed.</summary>
        public bool Available { get; private set; } = true;
        public bool IsOpen => _page != null;

        /// <summary>The labels on screen from top to bottom, for the trial.</summary>
        public string Labels => string.Join("|", _buttons.ConvertAll(button => button.GetComponentInChildren<TMP_Text>().text));

        public void Initialize(MultiplayerRuntime runtime, LaunchOptions options)
        {
            _runtime = runtime;
            _options = options;
        }

        // ---------------- MESSAGES ----------------

        private string _said;
        private float _saidUntil;

        /// <summary>Shows a message on the page. False when the page is not the place for it.</summary>
        internal bool Say(string text, float seconds)
        {
            if (!Available || _runtime?.Session == null) return false;
            UIMainMenuController title = UIMainMenuController.Instance;
            // An accepted invite starts joining from the title screen without anybody having opened the page.
            if (!IsOpen && title != null && _runtime.Session.IsActive && title.MainMenu != null && title.MainMenu.isActiveAndEnabled &&
                title.MainMenu.PlayButton.IsInteractable()) Open(title.MainMenu);
            if (!IsOpen) return title != null;
            _said = text;
            _saidUntil = Time.unscaledTime + seconds;
            _nextDraw = 0f;
            return true;
        }

        // ---------------- WAYS IN ----------------

        internal void AddTo(MainMenu menu)
        {
            try
            {
                Button settings = SettingsOf(menu);
                Button online = Instantiate(settings, settings.transform.parent);
                online.name = "Play Online";
                online.transform.SetSiblingIndex(menu.PlayButton.transform.GetSiblingIndex() + 1);
                Rename(online, "Play Online");
                // The copy still has what the prefab does on a click.
                online.onClick = new Button.ButtonClickedEvent();
                online.onClick.AddListener(() => Open(menu));
            }
            catch (Exception e)
            {
                Available = false;
                Plugin.Log?.Error($"[MENU] No button in the main menu; use the panel instead: {e}");
            }
        }

        // The native text says why a second local player cannot be added. That belongs to one entry of the page now.
        internal void BeforeCoopText(UIPauseMenuController menu) => CoopSelected(menu) = false;

        internal void AfterCoopText(UIPauseMenuController menu)
        {
            _localLabel = CoopTextOf(menu).text;
            _localDenied = CoopDenied(menu);
            CoopTextOf(menu).text = "Online Co-Op";
            CoopOf(menu).Interactable = GroupOf(menu).interactable;
        }

        /// <summary>False when the page opens instead of adding or removing a second local player.</summary>
        internal bool BeforeCoopPressed(UIPauseMenuController menu)
        {
            if (_localPressed) return true;
            Open(menu);
            return !IsOpen;
        }

        private void Open(UIMenuBase parent)
        {
            if (IsOpen) return;
            UIMenuConfirmationWindow page = null;
            try
            {
                page = parent.Push(MonoSingleton<UIManager>.Instance.ConfirmationWindowTemplate);
                page.Configure("Online Co-Op", string.Empty);
                page.BodyAlignment = TextAlignmentOptions.Top;
                Stretch(page);
                _parent = parent;
                _page = page;
                _shown = null;
                page.OnHidden += () => { if (_page == page) Forget(); };
                Draw();
            }
            catch (Exception e)
            {
                Plugin.Log?.Error($"[MENU] The online page cannot be shown; use the panel instead: {e}");
                Forget();
                Available = false;
                if (page != null) page.Hide(immediate: true);
            }
        }

        private void Forget()
        {
            _page = null;
            _parent = null;
            _said = null;
            _buttons.Clear();
        }

        // Two buttons side by side become a column; the smoke behind them grows with it.
        private void Stretch(UIMenuConfirmationWindow page)
        {
            MMButton back = CancelOf(page);
            Transform holder = back.transform.parent;
            DestroyImmediate(holder.GetComponent<HorizontalLayoutGroup>());
            VerticalLayoutGroup column = holder.gameObject.AddComponent<VerticalLayoutGroup>();
            column.childAlignment = TextAnchor.UpperCenter;
            column.childControlWidth = column.childControlHeight = true;
            column.childForceExpandWidth = column.childForceExpandHeight = false;
            column.spacing = 4f;
            column.padding = new RectOffset(0, 0, 14, 0);
            LayoutElement room = holder.GetComponent<LayoutElement>();
            if (room != null) room.minHeight = room.preferredHeight = -1f;
            Shape(back);
            HorizontalLayoutGroup title = holder.parent.GetComponentInChildren<HorizontalLayoutGroup>();
            if (title != null) title.childAlignment = TextAnchor.MiddleCenter;
            ConfirmOf(page).gameObject.SetActive(false);

            var smoke = new List<RectTransform>();
            foreach (Image image in page.GetComponentsInChildren<Image>(true))
                if (image.name == "SmokeBG") smoke.Add(image.rectTransform);
            _smoke = smoke.ToArray();
            _smokeHeight = Array.ConvertAll(_smoke, rect => rect.sizeDelta.y);
        }

        private static void Shape(MMButton button)
        {
            LayoutElement size = button.GetComponent<LayoutElement>() ?? button.gameObject.AddComponent<LayoutElement>();
            size.minWidth = size.preferredWidth = ButtonWidth;
            size.minHeight = size.preferredHeight = ButtonHeight;
            Navigation navigation = button.navigation;
            navigation.mode = Navigation.Mode.Vertical;
            button.navigation = navigation;
        }

        private static void Rename(Component button, string label)
        {
            foreach (Localize translated in button.GetComponentsInChildren<Localize>(true)) DestroyImmediate(translated);
            button.GetComponentInChildren<TMP_Text>(true).text = label;
        }

        // ---------------- EVERY FRAME ----------------

        private void Update()
        {
            if (_runtime?.Session == null) return;
            bool loading = _runtime.SaveSync?.PendingWorldLoad == true;
            // The host's world replaces the scene. A menu that goes down with it would still count as open.
            if (loading && !_loading) CloseEverything();
            _loading = loading;
            SayFarewell();
            if (!IsOpen || _page.IsHiding || !GroupOf(_page).interactable || Time.unscaledTime < _nextDraw) return;
            Draw();
        }

        // Nobody should wonder why they are in the main menu.
        private void SayFarewell()
        {
            string text = _runtime.Exit?.Farewell;
            MainMenu menu = text != null && UIMainMenuController.Instance != null ? UIMainMenuController.Instance.MainMenu : null;
            if (menu == null || IsOpen || !menu.isActiveAndEnabled || !menu.PlayButton.IsInteractable() || MMTools.MMTransition.IsPlaying) return;
            _runtime.Exit.Farewell = null;
            _runtime.Session.StatusMessage = "Offline";
            menu.Push(MonoSingleton<UIManager>.Instance.ConfirmationWindowTemplate).Configure("Disconnected", text, acceptOnly: true);
        }

        private void CloseEverything()
        {
            if (_typing != null) _typing.Hide(immediate: true);
            _typing = null;
            if (_page != null) _page.Hide(immediate: true);
            UIPauseMenuController pause = UIManager.GetActiveMenu<UIPauseMenuController>();
            if (pause != null) pause.Hide(immediate: true);
        }

        private void Draw()
        {
            // Looks at the clipboard too, which is not free.
            _nextDraw = Time.unscaledTime + 0.25f;
            List<Option> options = Options(out string body);
            BodyOf(_page).text = Time.unscaledTime < _saidUntil && !string.IsNullOrEmpty(_said) ? _said : body;
            // The window switches all of its buttons on whenever it comes to the front.
            foreach (MMButton button in _buttons)
                if (!button.Confirmable && button.Interactable) button.Interactable = false;
            string all = string.Join("|", options.ConvertAll(option => option.Label + (option.Denied ? "-" : "+")));
            if (all == _shown) return;
            bool first = _shown == null;
            _shown = all;

            MMButton back = CancelOf(_page), template = ConfirmOf(_page);
            foreach (MMButton old in _buttons)
            {
                old.gameObject.SetActive(false);
                Destroy(old.gameObject);
            }
            _buttons.Clear();
            foreach (Option option in options)
            {
                MMButton button = Instantiate(template, template.transform.parent);
                button.name = option.Label;
                Rename(button, option.Label);
                Shape(button);
                button.onClick = new Button.ButtonClickedEvent();
                button.onClick.AddListener(() => option.Do());
                button.Confirmable = !option.Denied;
                button.gameObject.SetActive(true);
                button.Interactable = !option.Denied && (first || GroupOf(_page).interactable);
                _buttons.Add(button);
            }
            back.transform.SetAsLastSibling();
            for (int i = 0; i < _smoke.Length; i++)
                _smoke[i].sizeDelta = new Vector2(_smoke[i].sizeDelta.x, _smokeHeight[i] + options.Count * SmokePerButton);

            LayoutRebuilder.ForceRebuildLayoutImmediate((RectTransform)_page.transform);
            MMButton start = _buttons.Find(button => button.Confirmable) ?? back;
            DefaultOf(_page) = start;
            // The page selects it by itself when it opens.
            if (!first) MonoSingleton<UINavigatorNew>.Instance.NavigateToNew(start);
        }

        // ---------------- WHAT CAN BE DONE NOW ----------------

        private List<Option> Options(out string body)
        {
            var options = new List<Option>();
            void Add(string label, Action act) => options.Add(new Option { Label = label, Do = act });
            SessionState session = _runtime.Session;
            bool pausedGame = _parent is UIPauseMenuController;

            if (session.IsActive)
            {
                RemotePlayerInfo partner = session.GetPrimaryRemote();
                bool together = partner != null && session.Phase == ConnectionPhase.InGame;
                int ping = _runtime.CurrentPingMs;
                body = together ? $"Playing with {partner.Name}{(ping >= 0 ? $" ({ping} ms)" : string.Empty)}" : session.StatusMessage;
                string code = _runtime.SteamLobbyCode;
                if (session.IsHost && partner == null && !string.IsNullOrEmpty(code))
                {
                    body = "Invite a friend, or send them the code.";
                    Add("Invite a Friend", _runtime.OpenSteamInviteOverlay);
                    Add("Copy Lobby Code", () =>
                    {
                        GUIUtility.systemCopyBuffer = code;
                        _runtime.ShowToast("Lobby code copied.");
                    });
                }
                else if (session.IsHost && partner == null && _runtime.ActiveSteamTransport == null)
                    body = $"Waiting for a friend on port {_options.AutoPort}";
                if (together && pausedGame && !LocationManager.LocationIsDungeon(PlayerFarming.Location))
                    Add($"Go to {partner.Name}", () => LeaveThen(() => _runtime.SplitLocationSync.TryWarpToPartnerCrossLocation()));
                if (together && session.IsClient) Add("Resync", () => LeaveThen(_runtime.RequestResyncFromHost));
                if (together) Add("Disconnect", () => AskToDisconnect(partner.Name, session.IsHost));
                else Add(session.IsHost ? "Stop Hosting" : "Cancel", _runtime.Leave);
                return options;
            }

            // A second local player already has the place of the online one.
            if (pausedGame && CoopManager.CoopActive)
            {
                body = "Remove the second player on this computer to play online.";
                options.Add(new Option { Label = _localLabel, Do = PressLocal, Denied = _localDenied });
                return options;
            }

            string status = session.StatusMessage;
            bool steam = _runtime.IsSteamAvailable;
            body = string.IsNullOrEmpty(status) || status == "Offline"
                ? pausedGame ? "Host your cult, or join a friend's." : "To host, load your save and open the pause menu."
                : status;
            if (pausedGame && steam) Add("Host with Steam", () => _runtime.StartHostSteam());
            if (pausedGame) Add("Host by IP", () => _runtime.StartHost(_options.AutoPort));
            if (steam)
            {
                if (JoinTarget.TryParseLobbyCode(GUIUtility.systemCopyBuffer, out string copied)) Add("Join Copied Code", () => _runtime.StartClientSteam(copied));
                Add("Join with a Code", () => Type("Lobby Code", string.Empty, typed => _runtime.StartClientSteam(typed)));
            }
            Add("Join by IP", () => Type("IP Address", _options.LastJoinIp.Value, JoinAddress));
            if (pausedGame) options.Add(new Option { Label = _localLabel, Do = PressLocal, Denied = _localDenied });
            return options;
        }

        private void JoinAddress(string typed)
        {
            if (JoinTarget.TryParseAddress(typed, _options.AutoPort, out string host, out int port)) _runtime.StartClient(host, port);
            else _runtime.Session.StatusMessage = $"\"{typed}\" is not an address. Try 192.168.1.5:{_options.AutoPort}";
        }

        private void AskToDisconnect(string partner, bool host)
        {
            UIMenuConfirmationWindow ask = _page.Push(MonoSingleton<UIManager>.Instance.ConfirmationWindowTemplate);
            ask.Configure("Disconnect", host ? $"{partner} will leave {MultiplayerRuntime.CultName("your cult")}." : "You will return to the main menu.");
            ask.OnConfirm += _runtime.Leave;
        }

        // Both the page and the pause menu close, then it happens.
        private void LeaveThen(Action act)
        {
            CloseEverything();
            act();
        }

        private void PressLocal()
        {
            var menu = (UIPauseMenuController)_parent;
            _page.Hide(immediate: true);
            _localPressed = true;
            try { PressCoop.Invoke(menu, null); }
            finally { _localPressed = false; }
        }

        // ---------------- TYPING ----------------

        private void Type(string title, string before, Action<string> done) => StartCoroutine(TypeRoutine(title, before, done));

        // The screen that names a cult. It releases its assets by itself when it closes.
        private IEnumerator TypeRoutine(string title, string before, Action<string> done)
        {
            if (_typing != null) yield break;
            UIManager manager = MonoSingleton<UIManager>.Instance;
            System.Threading.Tasks.Task load = manager.LoadCultNameAssets();
            yield return new WaitUntil(() => load.IsCompleted);
            if (_page == null || _page.IsHiding || manager.CultNameMenuTemplate == null) yield break;
            float time = Time.timeScale;
            UICultNameMenuController typing = _typing = manager.CultNameMenuTemplate.Instantiate();
            typing.SetTitle(title);
            InputOf(typing).characterLimit = LongestAddress;
            typing.OnNameConfirmed += text => done(text.Trim());
            typing.OnHidden += () =>
            {
                // It stops time while it is open and lets it run afterwards.
                if (!(_parent is UIPauseMenuController)) Time.timeScale = time;
                _typing = null;
            };
            typing.Show(before, cancellable: true, showDisclaimer: false);
            _page.PushInstance(typing);
        }
    }
}
