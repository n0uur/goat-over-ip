using System;
using System.Collections;
using System.Text.RegularExpressions;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using HarmonyLib;
using Lamb.UI;
using MMBiomeGeneration;
using MMTools;
using src.Extensions;
using src.UI.Prompts;
using src.UINavigator;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    /// <summary>
    /// Vanilla co-op shows these to both players because they share a screen: the choice between two tarot cards,
    /// which stops both of them, and the prompt of a weapon, curse or relic someone looks at, which stops nobody.
    /// The player who opened the cards chooses. The other sees the same cards and can ask for one.
    /// </summary>
    [HarmonyPatch]
    public sealed class SharedChoiceSync
    {
        private const int NoCard = SharedChoiceMessage.NoCard;
        private const float AskThreshold = 0.5f;
        private const float ToastSeconds = 6f;
        private const float FirstReadingSeconds = 10f;
        private const float SceneLinger = 3f;
        private const float SlowerPartner = 15f;

        private static readonly AccessTools.FieldRef<UITarotChoiceOverlayController, MMButton> Button1 =
            AccessTools.FieldRefAccess<UITarotChoiceOverlayController, MMButton>("_button1");
        private static readonly AccessTools.FieldRef<UITarotChoiceOverlayController, MMButton> Button2 =
            AccessTools.FieldRefAccess<UITarotChoiceOverlayController, MMButton>("_button2");
        private static readonly AccessTools.FieldRef<UITarotChoiceOverlayController, UITrinketCards> Card1 =
            AccessTools.FieldRefAccess<UITarotChoiceOverlayController, UITrinketCards>("_uiCard1");
        private static readonly AccessTools.FieldRef<UITarotChoiceOverlayController, UITrinketCards> Card2 =
            AccessTools.FieldRefAccess<UITarotChoiceOverlayController, UITrinketCards>("_uiCard2");
        private static readonly AccessTools.FieldRef<UITarotChoiceOverlayController, UITrinketCards> Chosen =
            AccessTools.FieldRefAccess<UITarotChoiceOverlayController, UITrinketCards>("_chosenUICard");

        private static readonly AccessTools.FieldRef<Interaction_Tarot, CameraFollowTarget> TableCamera =
            AccessTools.FieldRefAccess<Interaction_Tarot, CameraFollowTarget>("c");
        // CutsceneSyncService turns the partner into the local player in the property's setter. Here the partner is meant.
        private static readonly AccessTools.FieldRef<UINavigatorNew, PlayerFarming> InputOwner =
            AccessTools.FieldRefAccess<UINavigatorNew, PlayerFarming>("_allowInputOnlyFromPlayer");

        private readonly MultiplayerRuntime _runtime;
        private readonly Action<byte[], DeliveryMode> _send;
        private readonly FileLogger _log;

        // The choice this player makes.
        private UITarotChoiceOverlayController _own;
        private SharedChoiceMessage _ownState;
        private bool _ownSent;
        private int _nextId = UnityEngine.Random.Range(1, int.MaxValue / 2);

        // The choice the partner makes, and its copy on this screen.
        private SharedChoiceMessage? _partner;
        private UITarotChoiceOverlayController _mirror;
        private PlayerFarming _inputBefore;
        private PlayerFarming _frozen;
        private bool _opening;
        private int _asked = NoCard;

        private UIWeaponPickupPromptController _ownPrompt;
        private SharedChoiceMessage _ownLook;
        private bool _lookSent;
        private SharedChoiceMessage? _partnerLook;
        private UIWeaponPickupPromptController _partnerPrompt;

        private static SharedChoiceSync Active => Plugin.Runtime?.SharedChoice;
        private bool Connected => _runtime.Session.Phase == ConnectionPhase.InGame && _runtime.Session.HasRemotePlayers;
        private PlayerFarming Local => _runtime.RemotePlayers.LocalPlayer;
        private PlayerFarming Partner => _runtime.RemotePlayers.RemotePlayer;
        private string PartnerName => _runtime.Session.GetPrimaryRemote()?.Name ?? "Your partner";

        /// <summary>True while the partner's cards are on this screen.</summary>
        public bool IsWatching => _mirror != null;
        /// <summary>The card the choosing player highlights, on either screen.</summary>
        public int Highlighted => _mirror != null ? Selected(_mirror) : _own != null ? _ownState.Index : NoCard;
        /// <summary>The card the watching player last asked for, on either screen.</summary>
        public int Asked => _asked;
        /// <summary>True while the item the partner looks at is on this screen.</summary>
        public bool IsShowingPartnerLook => _partnerPrompt != null;

        internal SharedChoiceSync(MultiplayerRuntime runtime, Action<byte[], DeliveryMode> send, FileLogger log)
        {
            _runtime = runtime;
            _send = send;
            _log = log;
        }

        private static WeaponRoomScope Here()
        {
            if (WeaponSyncService.TryGetScope(out WeaponRoomScope scope)) return scope;
            return new WeaponRoomScope(new WeaponRunScope((int)PlayerFarming.Location, 0, 0), 0, 0);
        }

        // ---------------- LIFECYCLE ----------------

        public void Tick()
        {
            TickOwn();
            TickMirror();
            TickOwnLook();
            TickPartnerLook();
            TickMenus();
            Patches.CrusadeScenePatches.RememberPlaces();
        }

        /// <summary>The partner may have lost everything; whatever is still open is sent again.</summary>
        public void Resync()
        {
            _ownSent = false;
            _lookSent = false;
        }

        public void LeaveScene()
        {
            _partner = null;
            CloseMirror(NoCard);
            _partnerLook = null;
            HidePartnerLook();
        }

        public void Reset()
        {
            LeaveScene();
            Resync();
        }

        public void Handle(NetReader reader)
        {
            SharedChoiceMessage message = SharedChoiceMessage.ReadFrom(reader);
            switch (message.Kind)
            {
                case SharedChoiceKind.Open:
                    if (!IsCard(message.First) || !IsCard(message.Second))
                    {
                        _log.Warn("[CHOICE] The partner's cards are unknown here.");
                        return;
                    }
                    if (_mirror != null && _partner?.Id != message.Id) CloseMirror(NoCard);
                    _partner = message;
                    break;
                case SharedChoiceKind.Highlight:
                    if (_partner?.Id != message.Id) return;
                    SharedChoiceMessage state = _partner.Value;
                    state.Index = message.Index;
                    _partner = state;
                    break;
                case SharedChoiceKind.Close:
                    if (_partner?.Id != message.Id) return;
                    _partner = null;
                    CloseMirror(message.Index);
                    break;
                case SharedChoiceKind.Ask:
                    if (_own == null || _own.IsHiding || _ownState.Id != message.Id || message.Index == NoCard) return;
                    ShowAsk(_own, message.Index, PartnerName);
                    break;
                case SharedChoiceKind.Look:
                    HidePartnerLook();
                    _partnerLook = message;
                    break;
                case SharedChoiceKind.MenuClosed:
                    if (message.Id >= 0 && message.Id < SharedMenus.Length) _menuClosed[message.Id] = Time.unscaledTime;
                    break;
                case SharedChoiceKind.LookAway:
                    _partnerLook = null;
                    HidePartnerLook();
                    break;
            }
        }

        private static bool IsCard(LootCard card) => Enum.IsDefined(typeof(TarotCards.Card), card.Card);

        // ---------------- OWN CHOICE ----------------

        [HarmonyPostfix]
        [HarmonyPatch(typeof(UITarotChoiceOverlayController), nameof(UITarotChoiceOverlayController.Show),
            typeof(TarotCards.TarotCard), typeof(TarotCards.TarotCard), typeof(bool))]
        private static void Opened(UITarotChoiceOverlayController __instance, TarotCards.TarotCard card1, TarotCards.TarotCard card2)
        {
            SharedChoiceSync sync = Active;
            if (sync == null || sync._opening || card1 == null || card2 == null) return;
            sync._own = __instance;
            sync._ownSent = false;
            sync._asked = NoCard;
            sync._ownState = new SharedChoiceMessage
            {
                Kind = SharedChoiceKind.Open,
                Id = sync._nextId++,
                Index = NoCard,
                Scope = Here(),
                First = new LootCard((int)card1.CardType, card1.UpgradeIndex),
                Second = new LootCard((int)card2.CardType, card2.UpgradeIndex)
            };
        }

        // Clicks reach the copied screen as well, but only the choosing player decides.
        [HarmonyPrefix, HarmonyPatch(typeof(UITarotChoiceOverlayController), "FinalizeSelection")]
        private static bool Finalize(UITarotChoiceOverlayController __instance)
        {
            SharedChoiceSync sync = Active;
            return sync == null || sync._mirror == null || sync._mirror != __instance;
        }

        private void TickOwn()
        {
            if (_own == null || _own.IsHiding)
            {
                if (_ownSent) Send(SharedChoiceKind.Close, _own == null ? NoCard : ChosenIndex(_own));
                _ownSent = false;
                _own = null;
                return;
            }
            int index = Selected(_own);
            if (!_ownSent)
            {
                _ownSent = true;
                _ownState.Index = index;
                _send(_ownState.Serialize(), DeliveryMode.ReliableOrdered);
            }
            else if (index != _ownState.Index && index != NoCard)
            {
                _ownState.Index = index;
                Send(SharedChoiceKind.Highlight, index);
            }
        }

        private void Send(SharedChoiceKind kind, int index) =>
            _send(new SharedChoiceMessage { Kind = kind, Id = _ownState.Id, Index = index }.Serialize(), DeliveryMode.ReliableOrdered);

        private static int ChosenIndex(UITarotChoiceOverlayController overlay)
        {
            UITrinketCards chosen = Chosen(overlay);
            return chosen == null ? NoCard : chosen == Card1(overlay) ? 0 : 1;
        }

        private static int Selected(UITarotChoiceOverlayController overlay)
        {
            IMMSelectable current = MonoSingleton<UINavigatorNew>.Instance.CurrentSelectable;
            if (!(current is MMButton button) || button == null) return NoCard;
            return button == Button1(overlay) ? 0 : button == Button2(overlay) ? 1 : NoCard;
        }

        // ---------------- PARTNER'S CHOICE ----------------

        private void TickMirror()
        {
            if (_mirror == null)
            {
                // Something else may have destroyed the copy.
                ReleaseLocal();
                if (_partner.HasValue && CanOpen(_partner.Value)) OpenMirror(_partner.Value);
                return;
            }
            if (!_partner.HasValue || !_partner.Value.Scope.Equals(Here()) || MMTransition.IsPlaying)
            {
                CloseMirror(NoCard);
                return;
            }
            FreezeLocal();
            if (_mirror.IsShowing || _mirror.IsHiding) return;

            UINavigatorNew navigator = MonoSingleton<UINavigatorNew>.Instance;
            InputOwner(navigator) = Partner;
            int index = _partner.Value.Index;
            if (index != NoCard && index != Selected(_mirror))
                navigator.NavigateToNew(index == 0 ? Button1(_mirror) : Button2(_mirror));

            // The buttons themselves belong to the partner here, so a click never reaches them.
            if (Application.isFocused && Input.GetMouseButtonDown(0))
            {
                int clicked = CardAt(Input.mousePosition);
                if (clicked != NoCard) Ask(clicked);
                return;
            }
            float axis = InputManager.UI.GetHorizontalAxis(Local);
            if (Mathf.Abs(axis) < AskThreshold) return;
            bool firstIsLeft = Card1(_mirror).transform.position.x <= Card2(_mirror).transform.position.x;
            Ask(axis < 0f == firstIsLeft ? 0 : 1);
        }

        /// <summary>Which card lies at a point of the screen.</summary>
        internal int CardAt(Vector2 point)
        {
            if (_mirror == null) return NoCard;
            Canvas canvas = _mirror.GetComponentInParent<Canvas>();
            Camera camera = canvas == null || canvas.rootCanvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.rootCanvas.worldCamera;
            for (int index = 0; index < 2; index++)
            {
                Component card = index == 0 ? (Component)Card1(_mirror) : Card2(_mirror), button = index == 0 ? Button1(_mirror) : Button2(_mirror);
                foreach (Component area in new[] { button, card })
                    if (area != null && area.transform is RectTransform rect && RectTransformUtility.RectangleContainsScreenPoint(rect, point, camera)) return index;
            }
            return NoCard;
        }

        /// <summary>Tells the choosing player which card this player would like.</summary>
        public void Ask(int index)
        {
            if (_mirror == null || _mirror.IsHiding || !_partner.HasValue || index == _asked) return;
            _send(new SharedChoiceMessage { Kind = SharedChoiceKind.Ask, Id = _partner.Value.Id, Index = index }.Serialize(),
                DeliveryMode.ReliableOrdered);
            ShowAsk(_mirror, index, "You");
        }

        private void ShowAsk(UITarotChoiceOverlayController overlay, int index, string who)
        {
            _asked = index;
            LootCard card = overlay == _mirror
                ? index == 0 ? _partner.Value.First : _partner.Value.Second
                : index == 0 ? _ownState.First : _ownState.Second;
            // The native name can carry half of a colour tag.
            string name = Regex.Replace(TarotCards.LocalisedName((TarotCards.Card)card.Card), "<[^>]*>", string.Empty).Trim();
            _runtime.ShowToast($"{who} asked for {name}.", ToastSeconds);
        }

        // A player who is still busy sees the cards as soon as they are free again.
        private bool CanOpen(SharedChoiceMessage choice) =>
            choice.Scope.Equals(Here()) && Local != null && Partner != null && _own == null && !MMTransition.IsPlaying
            && (!MMConversation.isPlaying || MMConversation.isBark) && UIMenuBase.ActiveMenus.Count == 0;

        private void OpenMirror(SharedChoiceMessage choice)
        {
            UINavigatorNew navigator = MonoSingleton<UINavigatorNew>.Instance;
            _inputBefore = InputOwner(navigator);
            // The icons above the cards follow this player, and local buttons no longer reach the menu.
            InputOwner(navigator) = Partner;
            _asked = NoCard;
            _opening = true;
            try
            {
                _mirror = MonoSingleton<UIManager>.Instance.ShowTarotChoice(Native(choice.First), Native(choice.Second));
            }
            finally
            {
                _opening = false;
            }
            FreezeLocal();
            _log.Info($"[CHOICE] Watching the partner choose between {choice.First.Card} and {choice.Second.Card}.");
            _runtime.ShowToast($"{PartnerName} is choosing. Pick a card to ask for it.", ToastSeconds);
        }

        private static TarotCards.TarotCard Native(LootCard card) =>
            new TarotCards.TarotCard((TarotCards.Card)card.Card, card.Upgrade);

        private void CloseMirror(int index)
        {
            UITarotChoiceOverlayController mirror = _mirror;
            _mirror = null;
            if (mirror != null && !mirror.IsHiding)
            {
                if (index == NoCard || !mirror.isActiveAndEnabled) mirror.Hide(immediate: true);
                else
                {
                    Chosen(mirror) = index == 0 ? Card1(mirror) : Card2(mirror);
                    mirror.Hide();
                }
            }
            ReleaseLocal(mirror != null);
        }

        private void FreezeLocal()
        {
            PlayerFarming local = Local;
            if (_frozen != null || local == null || !IsFree(local)) return;
            local.state.CURRENT_STATE = StateMachine.State.InActive;
            _frozen = local;
        }

        private static bool IsFree(PlayerFarming player) =>
            player.state.CURRENT_STATE == StateMachine.State.Idle || player.state.CURRENT_STATE == StateMachine.State.Moving;

        private void ReleaseLocal(bool wasOpen = false)
        {
            if (wasOpen || _frozen != null)
            {
                UINavigatorNew navigator = MonoSingleton<UINavigatorNew>.Instance;
                if (navigator != null && InputOwner(navigator) == Partner) InputOwner(navigator) = _inputBefore;
                _inputBefore = null;
            }
            if (_frozen != null && _frozen.state != null && _frozen.state.CURRENT_STATE == StateMachine.State.InActive)
            {
                // Tried again every frame until the sequence around the choice is over.
                if (_runtime.NativeSequencePlaying || MMTransition.IsPlaying) return;
                _frozen.state.CURRENT_STATE = StateMachine.State.Idle;
            }
            _frozen = null;
        }

        // ---------------- THE SELLER'S FIRST READING ----------------

        // His introduction plays in both games and ends in a choice. Vanilla has one choice for two players, and gives it to whoever
        // spoke to him. The other watches like at any other table.
        [HarmonyPrefix, HarmonyPatch(typeof(Interaction_Tarot), nameof(Interaction_Tarot.FinishedConversation))]
        private static bool FirstReading(Interaction_Tarot __instance)
        {
            SharedChoiceSync sync = Active;
            if (sync == null || !sync.Connected || !sync._runtime.CutsceneSync.PartnerHere || sync.Local == null) return true;
            PlayerFarming speaker = __instance.conversation != null ? __instance.conversation.playerFarming : null;
            if (speaker != null ? speaker == sync.Local : sync._runtime.Session.IsHost)
            {
                __instance.playerFarming = sync.Local;
                sync._runtime.StartCoroutine(sync.GiveDeck(__instance));
                return true;
            }
            sync._runtime.StartCoroutine(sync.WatchFirstReading(__instance));
            return false;
        }

        private bool Idle => !_runtime.NativeSequencePlaying && !MMTransition.IsPlaying && UIMenuBase.ActiveMenus.Count == 0;

        // He then hands over the deck. Vanilla waits for a player to come close, which only one of the two games may notice.
        private IEnumerator GiveDeck(Interaction_Tarot table)
        {
            // Runs on the mod's own object: the reading stops all coroutines of the table when it ends.
            while (table != null && (!table.introGiveDeck.enabled || !Idle)) yield return null;
            if (table == null) yield break;
            yield return new WaitForSeconds(0.5f);
            if (!table.introGiveDeck.Spoken && Idle && Local != null) table.introGiveDeck.OnInteract(Local.state);
        }

        private IEnumerator WatchFirstReading(Interaction_Tarot table)
        {
            // The other game marks him as met while this one is still busy.
            bool deckFollows = !DataManager.Instance.HasEncounteredTarot;
            for (float end = Time.unscaledTime + FirstReadingSeconds; !IsWatching && Time.unscaledTime < end;) yield return null;
            while (IsWatching) yield return null;
            if (table == null) yield break;
            if (table.tarotcards != null) table.tarotcards.SetActive(false);
            table.simpleBarkAfterCard.enabled = true;
            // What the reading leaves behind for the deck.
            TableCamera(table) = CameraFollowTarget.Instance;
            table.playerFarming = Partner;
            if (deckFollows)
            {
                table.introGiveDeck.AutomaticallyInteract = false;
                table.introGiveDeck.enabled = true;
            }
            // The native reading frees everybody at its end. This game only watched, and is still held by the conversation.
            while (!Idle) yield return null;
            PlayerFarming local = Local;
            if (local != null && local.state.CURRENT_STATE == StateMachine.State.InActive) local.state.CURRENT_STATE = StateMachine.State.Idle;
        }

        // ---------------- MENUS OF A SHARED SCENE ----------------

        // New cards, new relics, a new place on the map: a scene both take part in ends in a menu. Vanilla has one for two players,
        // so whoever closes it closes it for both, also when the other game is slower to open it.
        private static readonly Type[] SharedMenus = { typeof(UITarotCardsMenuController), typeof(UIRelicMenuController), typeof(UIWorldMapMenuController) };
        private readonly UIMenuBase[] _menus = new UIMenuBase[SharedMenus.Length];
        private readonly float[] _menuClosed = { float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity };
        private float _sceneAt = float.NegativeInfinity;

        private void TickMenus()
        {
            float now = Time.unscaledTime;
            if (_runtime.CutsceneSync.IsPlaying) _sceneAt = now;
            for (int i = 0; i < SharedMenus.Length; i++)
            {
                if (_menus[i] is null)
                {
                    // One that a player opens alone stays private.
                    if (now - _sceneAt > SceneLinger || !WeaponSyncService.TryGetScope(out _)) continue;
                    foreach (UIMenuBase menu in UIMenuBase.ActiveMenus)
                        if (menu != null && !menu.IsHiding && SharedMenus[i].IsInstanceOfType(menu)) _menus[i] = menu;
                    continue;
                }
                bool byPartner = now - _menuClosed[i] < SlowerPartner;
                if (_menus[i] == null || _menus[i].IsHiding || !_menus[i].isActiveAndEnabled)
                {
                    _menus[i] = null;
                    _menuClosed[i] = float.NegativeInfinity;
                    if (!byPartner)
                        _send(new SharedChoiceMessage { Kind = SharedChoiceKind.MenuClosed, Id = i }.Serialize(), DeliveryMode.ReliableOrdered);
                }
                else if (byPartner && !_menus[i].IsShowing) _menus[i].Hide();
            }
        }

        // ---------------- WEAPONS, CURSES AND RELICS ----------------

        [HarmonyPostfix]
        [HarmonyPatch(typeof(UIWeaponPickupPromptController), nameof(UIWeaponPickupPromptController.Show),
            typeof(PlayerFarming), typeof(EquipmentType), typeof(float), typeof(float), typeof(int), typeof(bool))]
        private static void GearShown(UIWeaponPickupPromptController __instance, PlayerFarming playerFarming,
            EquipmentType weaponType, float damage, float speed, int weaponLevel) =>
            Active?.OnLook(__instance, playerFarming,
                new GearLook { Item = (int)weaponType, Level = weaponLevel, Damage = damage, Speed = speed });

        [HarmonyPostfix]
        [HarmonyPatch(typeof(UIWeaponPickupPromptController), nameof(UIWeaponPickupPromptController.Show),
            typeof(PlayerFarming), typeof(RelicType), typeof(bool))]
        private static void RelicShown(UIWeaponPickupPromptController __instance, PlayerFarming playerFarming, RelicType relicType) =>
            Active?.OnLook(__instance, playerFarming, new GearLook { Relic = true, Item = (int)relicType });

        private void OnLook(UIWeaponPickupPromptController prompt, PlayerFarming player, GearLook gear)
        {
            if (player == null || player != Local) return;
            _ownPrompt = prompt;
            _ownLook = new SharedChoiceMessage { Kind = SharedChoiceKind.Look, Scope = Here(), Gear = gear };
            _lookSent = false;
        }

        private void TickOwnLook()
        {
            if (_ownPrompt == null || _ownPrompt.IsHiding || !_ownPrompt.isActiveAndEnabled)
            {
                if (_lookSent)
                    _send(new SharedChoiceMessage { Kind = SharedChoiceKind.LookAway }.Serialize(), DeliveryMode.ReliableOrdered);
                _lookSent = false;
                _ownPrompt = null;
                return;
            }
            if (_lookSent) return;
            _lookSent = true;
            _send(_ownLook.Serialize(), DeliveryMode.ReliableOrdered);
        }

        private void TickPartnerLook()
        {
            bool visible = _partnerLook.HasValue && _partnerLook.Value.Scope.Equals(Here()) && Partner != null
                && !MMTransition.IsPlaying && !_runtime.NativeSequencePlaying && UIMenuBase.ActiveMenus.Count == 0;
            if (!visible)
            {
                HidePartnerLook();
                return;
            }
            if (_partnerPrompt != null) return;

            GearLook gear = _partnerLook.Value.Gear;
            bool known = gear.Relic
                ? EquipmentManager.GetRelicData((RelicType)gear.Item) != null
                : EquipmentManager.GetEquipmentData((EquipmentType)gear.Item) != null;
            if (!known)
            {
                _partnerLook = null;
                return;
            }
            // Vanilla places a prompt on the side of the player it belongs to.
            _partnerPrompt = MonoSingleton<UIManager>.Instance.WeaponPickPromptControllerTemplate.Instantiate();
            _partnerPrompt.Init(Partner);
            if (gear.Relic) _partnerPrompt.Show(Partner, (RelicType)gear.Item);
            else _partnerPrompt.Show(Partner, (EquipmentType)gear.Item, gear.Damage, gear.Speed, gear.Level);
        }

        private void HidePartnerLook()
        {
            UIWeaponPickupPromptController prompt = _partnerPrompt;
            _partnerPrompt = null;
            if (prompt == null) return;
            if (prompt.isActiveAndEnabled) prompt.Hide();
            else UnityEngine.Object.Destroy(prompt.gameObject);
        }
    }
}
