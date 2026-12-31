using System;
using System.Reflection;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using GoatOverIP.Core.Sync;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using Lamb.UI;
using MMTools;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace GoatOverIP.Plugin.UI
{
    /// <summary>
    /// What the mod has to say during play, in the game's own clothes: notifications in the game's list, questions and
    /// hints on copies of the game's prompt. The debug panel (MultiplayerOverlay) speaks where the game has no HUD.
    /// </summary>
    public sealed class NativeHud : MonoBehaviour
    {
        internal const string TextKey = "GoatOverIP/Text";
        private const int SlowPing = 300;
        private const float SamePause = 1f, LoadingTime = 6f;

        private static readonly AccessTools.FieldRef<HUD_Manager, Indicator> PromptTemplate = AccessTools.FieldRefAccess<HUD_Manager, Indicator>("indicator");
        private static readonly AccessTools.FieldRef<NotificationCentre, NotificationGeneric> NoteTemplate =
            AccessTools.FieldRefAccess<NotificationCentre, NotificationGeneric>("_genericNotificationTemplate");
        private static readonly AccessTools.FieldRef<NotificationCentre, RectTransform> NoteContainer =
            AccessTools.FieldRefAccess<NotificationCentre, RectTransform>("_notificationContainer");
        private static readonly AccessTools.FieldRef<NotificationCentre, bool> NotesShown = AccessTools.FieldRefAccess<NotificationCentre, bool>("isNotificationsShown");

        private MultiplayerRuntime _runtime;
        private Canvas _canvas;
        private Strip _question, _message, _hint;
        private bool _failed;
        private string _text = string.Empty, _lastNote = string.Empty;
        private float _textUntil, _lastNoteAt;
        private Action _onYes, _onNo;

        /// <summary>The game's prompt is there to be copied. Until then the debug panel shows everything.</summary>
        public bool Ready => _question != null && _question.Alive;
        /// <summary>The game's prompt could not be used, so somebody else has to show things.</summary>
        internal bool Failed => _failed;

        public void Initialize(MultiplayerRuntime runtime) => _runtime = runtime;

        /// <summary>The keys of the question on screen, for the trial.</summary>
        public string QuestionKeys => _question?.Keys ?? string.Empty;

        // ---------------- NOTIFICATIONS ----------------

        /// <summary>False when the game has nothing to show it with.</summary>
        public bool Notify(string text, float seconds)
        {
            if (_failed || string.IsNullOrEmpty(text)) return false;
            if (!Ready)
            {
                // Still loading. It is shown as soon as there is something to show it with.
                _text = text;
                _textUntil = Time.unscaledTime + Mathf.Max(seconds, LoadingTime);
                return true;
            }
            if (text == _lastNote && Time.unscaledTime - _lastNoteAt < SamePause) return true;
            _lastNote = text;
            _lastNoteAt = Time.unscaledTime;
            NotificationCentre centre = NotificationCentre.Instance;
            bool listVisible = centre != null && centre.isActiveAndEnabled && NotesShown(centre) && HUD_Manager.Instance != null && !HUD_Manager.Instance.Hidden &&
                !LetterBox.IsPlaying && UIMenuBase.ActiveMenus.Count == 0;
            if (listVisible)
            {
                try
                {
                    // Not through PlayGenericNotification, which also writes it into the cult's saved history.
                    NotificationGeneric note = NoteTemplate(centre).SpawnUI(NoteContainer(centre), worldPostionStays: false);
                    note.ConfigureNonLocalizedParams(TextKey, text);
                    note.SetOverrideShowDuration(Mathf.Max(seconds, 3f));
                    NotificationCentre.Notifications.Add(note);
                    return true;
                }
                catch (Exception e)
                {
                    Plugin.Log?.Warn($"[HUD] No notification: {e.Message}");
                }
            }
            // Scenes and menus hide the list.
            _text = text;
            _textUntil = Time.unscaledTime + seconds;
            return true;
        }

        // ---------------- EVERY FRAME ----------------

        private void Update()
        {
            if (_runtime?.Session == null) return;
            if (!Ready && !Build()) return;
            _canvas.enabled = !MMTransition.IsPlaying;
            Ask();
            _message.Show(Time.unscaledTime < _textUntil ? _text : null);
            string user = _runtime.InteractionSync.UsedByPartner;
            _hint.Show(user == null || UIMenuBase.ActiveMenus.Count > 0 || LetterBox.IsPlaying ? null : $"{user} is using this");
            Answer();
        }

        private void Ask()
        {
            _onYes = _onNo = null;
            SessionState session = _runtime.Session;
            if (!session.IsActive || session.Phase != ConnectionPhase.InGame)
            {
                _question.Show(null);
                return;
            }
            byte me = session.LocalPlayerId;
            string partner = session.GetPrimaryRemote()?.Name ?? "your partner";

            SplitLocationSyncService places = _runtime.SplitLocationSync;
            PendingTempleProposal temple = places?.Temple?.ActiveProposal;
            if (temple != null)
            {
                _onNo = () => places.RespondToTempleProposal(accepted: false);
                if (temple.ProposerPlayerId == me)
                    _question.Show(temple.AtDoor ? $"Waiting for {partner} at the Temple door" : $"Waiting for {partner} to come to the Temple", "Stop waiting");
                else if (temple.AtDoor) _question.Show($"{temple.ProposerName} is waiting at the Temple door", "Decline");
                else
                {
                    _onYes = () => places.RespondToTempleProposal(accepted: true);
                    _question.Show($"{temple.ProposerName} wants to hold a ceremony", "Decline", "Go to the Temple");
                }
                return;
            }

            CrusadeSyncService crusade = _runtime.CrusadeSync;
            PendingCrusadeProposal gate = crusade?.Coordinator.ActiveProposal;
            if (gate != null)
            {
                bool mine = gate.ProposerPlayerId == me;
                _onNo = () => crusade.RespondToActiveProposal(accepted: false);
                _question.Show(mine ? $"Waiting for {partner} at the crusade gate" : $"{gate.ProposerName} is waiting at the crusade gate", mine ? "Stop waiting" : "Decline");
                return;
            }

            if (crusade != null && crusade.ActiveRoomWait.Active)
            {
                RoomWaitPacket door = crusade.ActiveRoomWait;
                bool mine = door.PlayerId == me;
                string side = ((Door.Direction)door.Exit.Direction).ToString().ToLowerInvariant();
                _onNo = crusade.DeclineRoom;
                _question.Show(mine ? $"Waiting for {partner} at the {side} door" : $"{door.InitiatorName} is waiting at the {side} door", mine ? "Stop waiting" : "Decline");
                return;
            }

            if (session.PausedMask != 0 && !session.WorldFrozenByPause) _question.Show("The world stops when you both pause");
            else if (_runtime.CurrentPingMs > SlowPing) _question.Show($"The connection to {partner} is slow ({_runtime.CurrentPingMs} ms)");
            else _question.Show(null);
        }

        // The third and fourth action of a prompt, which nearly nothing in the game uses, and only while nothing here does.
        private void Answer()
        {
            PlayerFarming local = _runtime.RemotePlayers.LocalPlayer;
            if (_onNo == null || local == null || UIMenuBase.ActiveMenus.Count > 0 || MMConversation.isPlaying && !MMConversation.isBark) return;
            Interaction near = local.interactor != null ? local.interactor.CurrentInteraction : null;
            if (near != null && (near.HasThirdInteraction || near.HasFourthInteraction)) return;
            if (InputManager.Gameplay.GetInteract3ButtonDown(local)) _onNo();
            else if (_onYes != null && InputManager.Gameplay.GetInteract4ButtonDown(local)) _onYes();
        }

        // ---------------- COPIES OF THE GAME'S PROMPT ----------------

        private bool Build()
        {
            if (_failed || HUD_Manager.Instance == null || PlayerFarming.Instance == null) return false;
            try
            {
                Indicator template = PromptTemplate(HUD_Manager.Instance);
                if (template == null) return false;
                if (_canvas == null)
                {
                    var holder = new GameObject("Goat over IP");
                    DontDestroyOnLoad(holder);
                    _canvas = holder.AddComponent<Canvas>();
                    _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                    _canvas.sortingOrder = 900;
                    CanvasScaler scaler = holder.AddComponent<CanvasScaler>();
                    scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                    scaler.referenceResolution = new Vector2(1920f, 1080f);
                    scaler.matchWidthOrHeight = 0.5f;
                }
                _question = new Strip(template, _canvas.transform, new Vector2(0.5f, 1f), new Vector2(0f, -170f));
                _message = new Strip(template, _canvas.transform, new Vector2(0.5f, 1f), new Vector2(0f, -260f));
                _hint = new Strip(template, _canvas.transform, new Vector2(0.5f, 0f), new Vector2(0f, 230f));
                return true;
            }
            catch (Exception e)
            {
                _failed = true;
                _question = _message = _hint = null;
                Plugin.Log?.Error($"[HUD] The game's prompt cannot be used; the debug panel speaks instead: {e}");
                return false;
            }
        }

        private sealed class Strip
        {
            private readonly GameObject _root;
            private readonly CanvasGroup _group;
            private readonly TextMeshProUGUI _text, _no, _yes;
            private readonly RectTransform _noKey, _yesKey;
            private readonly Image _back;
            private readonly MMControlPrompt[] _keys;
            private string _shown;

            public bool Alive => _root != null;

            public Strip(Indicator template, Transform parent, Vector2 anchor, Vector2 place)
            {
                bool active = template.gameObject.activeSelf;
                // An active copy without a player would remove itself.
                template.gameObject.SetActive(false);
                Indicator copy;
                try { copy = Instantiate(template, parent); }
                finally { template.gameObject.SetActive(active); }
                _root = copy.gameObject;
                _root.name = "Prompt";
                _group = copy.canvasGroup;
                _text = copy.text;
                _no = copy.Thirdtext;
                _yes = copy.Fourthtext;
                _noKey = copy.ThirdControlPrompt;
                _yesKey = copy.FourthControlPrompt;
                _back = copy.ContainerImage;
                _keys = new[] { copy.thirdControlPrompt, copy.fourthControlPrompt };
                if (_keys[0] != null) _keys[0].Action = RewiredConsts.Action.Interact_3;
                if (_keys[1] != null) _keys[1].Action = RewiredConsts.Action.Interact_4;
                // The face beside a prompt says who may press it. Here it would come and go with whatever key was used last.
                foreach (CoopIndicatorIcon face in copy.GetComponentsInChildren<CoopIndicatorIcon>(true)) DestroyImmediate(face.gameObject);
                Traverse fields = Traverse.Create(copy);
                CanvasGroup key = fields.Field("_controlPromptContainerCanvasGroup").GetValue<CanvasGroup>();
                LayoutElement room = fields.Field("_controlPromptLayoutElement").GetValue<LayoutElement>();
                if (key != null) key.alpha = 0f;
                if (room != null) room.minWidth = room.preferredWidth = 0f;
                if (copy.SecondaryControlPrompt != null) copy.SecondaryControlPrompt.gameObject.SetActive(false);
                if (copy.SecondaryText != null) copy.SecondaryText.text = string.Empty;
                if (copy.TopInfoContainer != null) copy.TopInfoContainer.SetActive(false);
                if (copy.BG != null) copy.BG.enabled = false;
                RectTransform rect = copy.RectTransform;
                DestroyImmediate(copy);
                rect.anchorMin = rect.anchorMax = anchor;
                rect.anchoredPosition = place;
                rect.localScale = Vector3.one * 0.85f;
                _text.text = string.Empty;
                _root.SetActive(true);
                _group.alpha = 0f;
                _group.interactable = _group.blocksRaycasts = false;
            }

            /// <summary>Null hides it.</summary>
            public void Show(string text, string no = null, string yes = null)
            {
                if (!Alive) return;
                _group.alpha = Mathf.MoveTowards(_group.alpha, text == null ? 0f : 1f, Time.unscaledDeltaTime * 6f);
                if (text == null) return;
                string all = $"{text}|{no}|{yes}";
                if (all == _shown) return;
                _shown = all;
                _text.text = text;
                Line(_no, _noKey, no);
                Line(_yes, _yesKey, yes);
                _back.enabled = true;
                PlayerFarming local = Plugin.Runtime.RemotePlayers.LocalPlayer;
                foreach (MMControlPrompt key in _keys)
                {
                    if (key == null || local == null) continue;
                    key.playerFarming = local;
                    if (key.isActiveAndEnabled) DrawKey(key, local);
                }
                LayoutRebuilder.ForceRebuildLayoutImmediate((RectTransform)_root.transform);
            }

            // The game draws the mouse when it was used last, also for actions the mouse does not have. These two are keys.
            private static void DrawKey(MMControlPrompt key, PlayerFarming local)
            {
                key.ForceUpdate();
                Rewired.Controller last = InputManager.General.GetLastActiveController(local);
                if (last != null && last.type == Rewired.ControllerType.Joystick) return;
                Rewired.Controller keyboard = InputManager.General.GetController(Rewired.ControllerType.Keyboard, local);
                if (keyboard != null) key.AssignPrompt(key.GetActionElementMap(keyboard), keyboard);
            }

            /// <summary>What the keys show, for the trial.</summary>
            public string Keys => string.Join(",", Array.ConvertAll(Array.FindAll(_keys, k => k != null && k.isActiveAndEnabled),
                k => string.Concat(Array.ConvertAll(k.GetComponentsInChildren<TMP_Text>(false), t => t.text))));

            private static void Line(TMP_Text label, Component key, string text)
            {
                if (label != null) label.text = text ?? string.Empty;
                if (key != null) key.gameObject.SetActive(text != null);
            }
        }
    }
}
