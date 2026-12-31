using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using GoatOverIP.Core.Net;
using HarmonyLib;
using Lamb.UI;
using Lamb.UI.AltarMenu;
using Lamb.UI.FollowerSelect;
using Lamb.UI.Rituals;
using Lamb.UI.SermonWheelOverlay;
using MMTools;
using src.Extensions;
using src.UINavigator;
using UnityEngine;
using UnityEngine.UI;

namespace GoatOverIP.Plugin.Runtime
{
    // In native co-op both see the menus of the altar, and only whoever opened it controls them. The scene around it, with the partner
    // next to the altar, already comes with the shared sequence. These are the menus: the same prefab, filled by the game itself from
    // the shared cult, with the entry the other one is looking at. Nothing can be pressed in a copy.
    // The same goes for what a ceremony asks on the way: a follower, an upgrade, the topic of a sermon. While the host performs for the
    // client, the host's game has that menu open itself, and it follows the client's instead of a copy.
    internal sealed class AltarWatch
    {
        private const double Repeat = 0.5, Silence = 2.0;

        private enum Page : byte { None, Altar, Rituals, Doctrines, Crown, CultUpgrades, Follower, UpgradeTree, SermonWheel }

        private static readonly AccessTools.FieldRef<UINavigatorNew, PlayerFarming> InputOwner =
            AccessTools.FieldRefAccess<UINavigatorNew, PlayerFarming>("_allowInputOnlyFromPlayer");
        private static readonly AccessTools.FieldRef<UIDoctrineMenuController, DoctrineTabNavigatorBase> Book =
            AccessTools.FieldRefAccess<UIDoctrineMenuController, DoctrineTabNavigatorBase>("tabNavigatorBase");
        private static readonly FieldInfo FollowerReason = AccessTools.Field(typeof(UIFollowerSelectMenuController), "_followerSelectionType");
        private static readonly FieldInfo TreeNodes = AccessTools.Field(typeof(UIUpgradePlayerTreeMenuController), "_treeNodes");
        private static readonly FieldInfo TreeCursor = AccessTools.Field(typeof(UIUpgradePlayerTreeMenuController), "_cursor");
        private static readonly FieldInfo TreeVoices = AccessTools.Field(typeof(UIUpgradePlayerTreeMenuController), "cachedVoBusVolume");
        private static readonly MethodInfo TreePan = AccessTools.Method(typeof(UIUpgradePlayerTreeMenuController), "DoFocusPosition");
        private static readonly MethodInfo TreeUnlock = AccessTools.Method(typeof(UIUpgradePlayerTreeMenuController), "DoUnlockAnimation");
        private static readonly FieldInfo WheelItems = AccessTools.Field(typeof(UISermonWheelController), "_wheelItems");
        private static readonly FieldInfo WheelAim = AccessTools.Field(typeof(UISermonWheelController), "_targetVector");
        private static readonly FieldInfo WheelPointed = AccessTools.Field(typeof(UISermonWheelController), "_pointerSelectedOption");
        private static readonly FieldInfo WheelCurrency = AccessTools.Field(typeof(UISermonWheelController), "_currency");

        private struct View
        {
            public Page Page;
            // Which menu it is: a ritual can ask for two followers one after the other.
            public int Id;
            // What a follower is chosen for, what a sermon topic is paid with, or the upgrade just bought.
            public int Detail;
            // Followers on offer and whether they can be chosen. Set once per menu.
            public List<KeyValuePair<int, int>> Options;
            // Only the altar itself offers more to one cult than to another without saying so in the shared data.
            public int Shown;
            // Hold to confirm: which window or card (0: none), what it is about, and how far it is.
            public int Confirm, Subject, Held;
            // Entries of the menu and the selected one among them. In a ceremony: the follower, upgrade or topic itself.
            public int Count, Focus;
            // The open page of the book.
            public int Tab;

            public bool Equals(View other) => Page == other.Page && Id == other.Id && Detail == other.Detail && Confirm == other.Confirm && Subject == other.Subject && Held == other.Held && Shown == other.Shown && Count == other.Count && Focus == other.Focus && Tab == other.Tab;
        }

        private readonly FileLogger _log;
        private readonly Action<Action<NetWriter>> _send;

        private View _sent;
        private double _nextSend;

        private View _view;
        private double _viewAt;
        private UIMenuBase _copy;
        private Page _copyPage;
        private int _copyId, _bought, _doneId;
        private UIMenuBase _shared;
        private PlayerFarming _inputBefore;
        private int _focused;

        internal AltarWatch(FileLogger log, Action<Action<NetWriter>> send)
        {
            _log = log;
            _send = send;
        }

        private static double Now => Time.unscaledTime;
        internal bool IsWatching => _copy != null;

        /// <summary>
        /// together: both are in the temple. operating: a menu here is really this player's. ceremony: and so is what a ceremony asks.
        /// </summary>
        internal void Tick(bool together, bool operating, bool ceremony)
        {
            TickOwn(together && operating, ceremony);
            // While the host performs for the client, the host's own menu is the one to look at.
            TickCopy(together && operating);
        }

        internal void End()
        {
            _sent = _view = default;
            _doneId = 0;
            _ownOverlay = null;
            _ownCard = null;
            Close(immediate: true);
            Unshare();
        }

        private static bool InCeremony(Page page) => page >= Page.Follower;

        private static Page PageOf(UIMenuBase menu)
        {
            switch (menu)
            {
                case UIAltarMenuController _: return Page.Altar;
                case UIRitualsMenuController _: return Page.Rituals;
                case UIDoctrineMenuController _: return Page.Doctrines;
                case UIPlayerUpgradesMenuController _: return Page.Crown;
                case UICultUpgradesMenuController _: return Page.CultUpgrades;
                case UIFollowerSelectMenuController _: return Page.Follower;
                case UIUpgradePlayerTreeMenuController _: return Page.UpgradeTree;
                case UISermonWheelController _: return Page.SermonWheel;
                default: return Page.None;
            }
        }

        // The same prefab filled from the same data on both machines, so the same order.
        private static Selectable[] Entries(UIMenuBase menu) => menu.GetComponentsInChildren<Selectable>(true);

        // ---------------- AT THE ALTAR ----------------

        private void TickOwn(bool operating, bool ceremony)
        {
            var now = new View { Focus = -1, Tab = -1 };
            if (operating)
                foreach (UIMenuBase menu in UIMenuBase.ActiveMenus)
                {
                    if (menu == null || menu == _copy || !menu.gameObject.activeInHierarchy || menu.IsHiding) continue;
                    Page page = PageOf(menu);
                    if (page != Page.None && (ceremony || !InCeremony(page))) now = Look(menu);
                }
            LookAtConfirm(ref now);
            if (now.Equals(_sent) && (now.Page == Page.None || Now < _nextSend)) return;
            _sent = now;
            _nextSend = Now + Repeat;
            _send(w =>
            {
                w.WriteByte((byte)now.Page);
                w.WriteInt32(now.Id);
                w.WriteInt32(now.Detail);
                w.WriteInt32(now.Confirm);
                w.WriteInt32(now.Subject);
                w.WriteInt32(now.Held);
                w.WriteInt32(now.Shown);
                w.WriteInt32(now.Count);
                w.WriteInt32(now.Focus);
                w.WriteInt32(now.Tab);
                CeremonyMenuRequest.WriteOptions(w, now.Options);
            });
        }

        private static View Look(UIMenuBase menu)
        {
            var current = MonoSingleton<UINavigatorNew>.Instance.CurrentSelectable as Component;
            var view = new View { Page = PageOf(menu), Id = menu.GetInstanceID(), Focus = -1, Tab = -1 };
            switch (menu)
            {
                case UIFollowerSelectMenuController followers:
                    view.Detail = (int)(UpgradeSystem.Type)FollowerReason.GetValue(followers);
                    view.Options = new List<KeyValuePair<int, int>>();
                    if (followers.FollowerSelectEntries != null)
                        foreach (FollowerSelectEntry entry in followers.FollowerSelectEntries)
                            view.Options.Add(new KeyValuePair<int, int>(entry.FollowerInfo.ID, (int)entry.AvailabilityStatus));
                    foreach (FollowerInformationBox box in followers.FollowerInfoBoxes)
                        if (current != null && box.Button.gameObject == current.gameObject) view.Focus = box.FollowerInfo.ID;
                    return view;
                case UIUpgradePlayerTreeMenuController tree:
                    view.Detail = tree._didUpgraded ? (int)DataManager.Instance.MostRecentPlayerTreeUpgrade : -1;
                    foreach (UpgradeTreeNode node in Nodes(tree))
                        if (current != null && node.Button.gameObject == current.gameObject) view.Focus = (int)node.Upgrade;
                    return view;
                case UISermonWheelController wheel:
                    view.Detail = (int)(InventoryItem.ITEM_TYPE)WheelCurrency.GetValue(wheel);
                    view.Focus = PointedAt(wheel);
                    return view;
            }
            Selectable[] entries = Entries(menu);
            view.Count = entries.Length;
            for (int i = 0; i < entries.Length; i++)
            {
                if (view.Page == Page.Altar && i < 31 && entries[i].gameObject.activeSelf) view.Shown |= 1 << i;
                if (current != null && entries[i].gameObject == current.gameObject) view.Focus = i;
            }
            if (menu is UIDoctrineMenuController book && !book.IsShowing) view.Tab = Book(book).CurrentMenuIndex;
            return view;
        }

        private static List<UpgradeTreeNode> Nodes(UIUpgradePlayerTreeMenuController tree) => (List<UpgradeTreeNode>)TreeNodes.GetValue(tree);

        // The wheel keeps no selection. This is how it finds the topic it lights up.
        private static int PointedAt(UISermonWheelController wheel)
        {
            var aim = (Vector2)WheelAim.GetValue(wheel);
            int topic = -1;
            float best = 0.75f;
            foreach (SermonWheelCategory item in (List<SermonWheelCategory>)WheelItems.GetValue(wheel))
            {
                float match = Vector2.Dot(item.Vector, aim);
                if (!item.Button.interactable || !item.Visible() || match <= best) continue;
                best = match;
                topic = (int)item.SermonCategory;
            }
            return topic;
        }

        // ---------------- WATCHING ----------------

        internal void Receive(NetReader r)
        {
            _view = new View
            {
                Page = (Page)r.ReadByte(), Id = r.ReadInt32(), Detail = r.ReadInt32(), Confirm = r.ReadInt32(), Subject = r.ReadInt32(), Held = r.ReadInt32(), Shown = r.ReadInt32(), Count = r.ReadInt32(), Focus = r.ReadInt32(),
                Tab = r.ReadInt32(), Options = CeremonyMenuRequest.ReadOptions(r)
            };
            _viewAt = Now;
        }

        private void TickCopy(bool together)
        {
            // A copy that was confirmed closes by itself, like the menu it shows.
            if (!ReferenceEquals(_copy, null) && (_copy == null || !_copy.gameObject.activeInHierarchy)) Close(immediate: true);
            bool wanted = together && _view.Page != Page.None && _view.Id != _doneId && Now - _viewAt < Silence && !MMTransition.IsPlaying;
            if (_copy == null)
            {
                if (wanted && !AnyMenu && IsSettled(_view.Page)) Open(_view.Page);
                return;
            }
            if (!wanted || _view.Page != _copyPage || _view.Id != _copyId)
            {
                Close(immediate: wanted);
                return;
            }
            UINavigatorNew navigator = MonoSingleton<UINavigatorNew>.Instance;
            PlayerFarming partner = Plugin.Runtime.RemotePlayers.RemotePlayer;
            // Buttons pressed here do not reach the menu: they are not this player's.
            if (InputOwner(navigator) != partner) InputOwner(navigator) = partner;
            if (_copy.IsShowing) return;
            if (FollowCard(_copy)) return;
            if (InCeremony(_copyPage))
            {
                Follow(_copy);
                return;
            }

            if (_copy is UIDoctrineMenuController book)
            {
                DoctrineTabNavigatorBase tabs = Book(book);
                if (_view.Tab >= 0 && _view.Tab < tabs.NumTabs && _view.Tab != tabs.CurrentMenuIndex)
                {
                    tabs.TransitionTo(tabs._tabs[_view.Tab]);
                    _focused = -1;
                    return;
                }
            }
            Selectable[] entries = Entries(_copy);
            if (_copyPage == Page.Altar)
                for (int i = 0; i < entries.Length && i < 31; i++)
                {
                    bool shown = (_view.Shown & (1 << i)) != 0;
                    if (entries[i].gameObject.activeSelf != shown) entries[i].gameObject.SetActive(shown);
                }
            // Something the partner bought or unlocked is still on its way.
            if (entries.Length != _view.Count || _view.Focus < 0 || _view.Focus >= entries.Length || _view.Focus == _focused) return;
            if (!(entries[_view.Focus] is IMMSelectable target) || !entries[_view.Focus].gameObject.activeInHierarchy) return;
            _focused = _view.Focus;
            navigator.NavigateToNew(target);
        }

        // Puts a menu of a ceremony where the partner's is.
        private void Follow(UIMenuBase menu)
        {
            UINavigatorNew navigator = MonoSingleton<UINavigatorNew>.Instance;
            switch (menu)
            {
                case UISermonWheelController wheel:
                    // Moves the eye, lights the topic up and names it, as if a mouse were over it.
                    WheelPointed.SetValue(wheel, ((List<SermonWheelCategory>)WheelItems.GetValue(wheel)).Find(item => (int)item.SermonCategory == _view.Focus));
                    break;
                case UIFollowerSelectMenuController followers:
                {
                    if (_view.Focus == _focused) return;
                    FollowerInformationBox box = followers.FollowerInfoBoxes.Find(item => item.FollowerInfo.ID == _view.Focus);
                    if (box == null) return;
                    _focused = _view.Focus;
                    navigator.NavigateToNew(box.Button);
                    break;
                }
                case UIUpgradePlayerTreeMenuController tree:
                {
                    if (FollowWindow(tree)) return;
                    if (menu == _copy && _view.Detail >= 0 && _view.Detail != _bought)
                    {
                        UpgradeTreeNode bought = Nodes(tree).Find(item => (int)item.Upgrade == _view.Detail);
                        if (bought == null || !UpgradeSystem.GetUnlocked(bought.Upgrade)) return; // Still on its way.
                        _bought = _view.Detail;
                        tree.StartCoroutine((IEnumerator)TreeUnlock.Invoke(tree, new object[] { bought }));
                    }
                    if (_bought >= 0 || _view.Focus == _focused) return;
                    UpgradeTreeNode node = Nodes(tree).Find(item => (int)item.Upgrade == _view.Focus);
                    if (node == null) return;
                    _focused = _view.Focus;
                    ((UpgradeMenuCursor)TreeCursor.GetValue(tree)).NavigateTo(node.Button);
                    navigator.NavigateToNew(node.Button);
                    tree.StartCoroutine((IEnumerator)TreePan.Invoke(tree, new object[] { -node.RectTransform.anchoredPosition, 0.25f, 1f }));
                    break;
                }
            }
        }

        // The numbers above the followers are a menu to the game.
        private static bool AnyMenu
        {
            get
            {
                foreach (UIMenuBase menu in UIMenuBase.ActiveMenus) if (!(menu is src.UI.Overlays.SermonXPOverlay.UISermonXPOverlayController)) return true;
                return false;
            }
        }

        // ---------------- HOLD TO CONFIRM ----------------

        private const int HeldSteps = 50, Accepted = HeldSteps + 1, Cancelled = HeldSteps + 2;
        private static readonly FieldInfo HoldRing = AccessTools.Field(typeof(UIHoldInteraction), "_radialProgress");
        private static readonly FieldInfo WindowTemplate = AccessTools.Field(typeof(UIUpgradePlayerTreeMenuController), "_unlockOverlayTemplate");

        /// <summary>The partner is pressing the button this machine's menu asks about.</summary>
        internal static bool PartnerHolds { get; private set; }

        // At the altar.
        private UIUpgradeUnlockOverlayControllerBase _ownOverlay;
        private UpgradeTreeNode _ownNode;
        private UIMenuBase _ownCard;
        private int _ownCardKind, _ownHeld;

        // Watching.
        private UIUpgradeUnlockOverlayControllerBase _window;
        private int _windowOf;
        private bool _focusing;

        /// <summary>For the trial.</summary>
        internal float ShownHold { get; private set; }

        private static RectTransform CardOf(UIMenuBase menu, int kind, out GameObject outline)
        {
            string controller = menu is UICultUpgradesMenuController ? "_cultUpgradeInfoCardController" : kind == 2 ? "_fleeceInfoCardController" : "_crownAbilityInfoCardController";
            Traverse card = Traverse.Create(menu).Field(controller).Property("CurrentCard");
            outline = null;
            if (!(card.GetValue() is Component found) || found == null) return null;
            outline = card.Field("_redOutline").GetValue() is GameObject red ? red : null;
            return outline == null ? null : card.Property("RectTransform").GetValue<RectTransform>();
        }

        internal void OnConfirm(UIUpgradeUnlockOverlayControllerBase window, UpgradeTreeNode node)
        {
            if (window == _window) return;
            _ownOverlay = window;
            _ownNode = node;
            _ownHeld = 0;
        }

        internal void OnFocusCard(UIMenuBase menu, RectTransform card)
        {
            if (menu == _copy) return;
            _ownCard = menu;
            _ownCardKind = menu is UIPlayerUpgradesMenuController && CardOf(menu, 2, out _) == card ? 2 : 1;
            _ownHeld = 0;
        }

        private void LookAtConfirm(ref View now)
        {
            if (now.Page == Page.UpgradeTree && _ownOverlay != null && _ownOverlay.gameObject.activeInHierarchy && !_ownOverlay.IsHiding)
            {
                now.Confirm = _ownOverlay.GetInstanceID();
                now.Subject = (int)_ownNode.Upgrade;
                now.Held = _ownHeld;
            }
            else if ((now.Page == Page.Crown || now.Page == Page.CultUpgrades) && _ownCard != null && _ownCard.GetInstanceID() == now.Id &&
                _ownCard.CanvasGroup != null && !_ownCard.CanvasGroup.interactable)
            {
                now.Confirm = _ownCardKind;
                now.Held = _ownHeld;
            }
        }

        private bool Follows(UIHoldInteraction hold)
        {
            UIMenuBase menu = hold.GetComponentInParent<UIMenuBase>();
            return menu != null && (menu == _copy || menu == _window);
        }

        /// <summary>False when the partner is the one who holds.</summary>
        internal bool BeforeHold(UIHoldInteraction hold, ref Action<float> update, ref Action cancel, ref IEnumerator result)
        {
            if (Follows(hold))
            {
                result = FollowHold(hold, update, cancel);
                return false;
            }
            _ownHeld = 0;
            Action<float> nativeUpdate = update;
            Action nativeCancel = cancel;
            update = progress =>
            {
                _ownHeld = Mathf.Clamp(Mathf.RoundToInt(progress * HeldSteps), 0, HeldSteps);
                nativeUpdate?.Invoke(progress);
            };
            cancel = () =>
            {
                _ownHeld = Cancelled;
                nativeCancel?.Invoke();
            };
            return true;
        }

        internal void AfterHold(UIHoldInteraction hold, ref IEnumerator result)
        {
            if (!Follows(hold)) result = NoteEnd(result);
        }

        private IEnumerator NoteEnd(IEnumerator native)
        {
            while (native.MoveNext()) yield return native.Current;
            if (_ownHeld != Cancelled) _ownHeld = Accepted;
        }

        // Stands in for the button. Everything around it, the shaking card, the red frame and the flash, is the menu's own.
        private IEnumerator FollowHold(UIHoldInteraction hold, Action<float> update, Action cancel)
        {
            float shown = 0f;
            var ring = HoldRing.GetValue(hold) as RadialProgress;
            int confirm = _view.Confirm;
            while (true)
            {
                if (_view.Held == Accepted && _view.Confirm == confirm)
                {
                    if (_window == null) _doneId = _copyId;
                    ShownHold = 1f;
                    yield break;
                }
                if (_view.Held == Cancelled || _view.Confirm != confirm)
                {
                    cancel?.Invoke();
                    yield break;
                }
                float wanted = _view.Held / (float)HeldSteps;
                PartnerHolds = wanted > 0f && wanted >= shown - 0.02f;
                shown = Mathf.MoveTowards(shown, wanted, Time.unscaledDeltaTime * 5f);
                ShownHold = shown;
                try { update?.Invoke(shown); }
                finally { PartnerHolds = false; }
                if (ring != null) ring.Progress = shown;
                yield return null;
            }
        }

        /// <summary>A card of the crown or cult menu that moved to the middle. True while it is there.</summary>
        private bool FollowCard(UIMenuBase menu)
        {
            if (!(menu is UIPlayerUpgradesMenuController) && !(menu is UICultUpgradesMenuController)) return false;
            if (_focusing)
            {
                if (_view.Confirm != 0 || menu.CanvasGroup == null || !menu.CanvasGroup.interactable) return true;
                _focusing = false;
                _focused = -1;
                return false;
            }
            if (_view.Confirm == 0 || _view.Held >= Accepted || MonoSingleton<UINavigatorNew>.Instance.CurrentSelectable == null) return false;
            RectTransform card = CardOf(menu, _view.Confirm, out GameObject outline);
            if (card == null) return false;
            _focusing = true;
            // Without what follows a purchase: that has happened on the other machine.
            menu.StartCoroutine((IEnumerator)AccessTools.Method(menu.GetType(), "FocusCard").Invoke(menu, new object[] { card, outline, null }));
            return true;
        }

        /// <summary>The window in front of the upgrade tree. True while it is there.</summary>
        private bool FollowWindow(UIUpgradePlayerTreeMenuController tree)
        {
            if (_window != null)
            {
                if (_view.Confirm != _windowOf && ShownHold < 1f && !_window.IsHiding) CloseWindow(immediate: false);
                return true;
            }
            if (_view.Confirm == 0 || _view.Confirm == _windowOf) return false;
            UpgradeTreeNode node = Nodes(tree).Find(item => (int)item.Upgrade == _view.Subject);
            if (node == null) return false;
            var cursor = (UpgradeMenuCursor)TreeCursor.GetValue(tree);
            cursor.LockPosition = true;
            _windowOf = _view.Confirm;
            ShownHold = 0f;
            _window = ((UIUpgradeUnlockOverlayControllerBase)WindowTemplate.GetValue(tree)).Instantiate();
            HideHints(_window);
            tree.PushInstance(_window);
            _window.OnHidden += () => { if (cursor != null) cursor.LockPosition = false; };
            _window.Show(node);
            if (_window.CanvasGroup != null) _window.CanvasGroup.blocksRaycasts = false;
            return true;
        }

        private void CloseWindow(bool immediate)
        {
            if (_window != null && _window.gameObject.activeInHierarchy && (immediate || !_window.IsHiding)) _window.Hide(immediate);
            if (!immediate) return;
            _window = null;
            ShownHold = 0f;
        }

        // The menu the host's game has open while it performs for the client.
        internal void Share(UIMenuBase menu)
        {
            UINavigatorNew navigator = MonoSingleton<UINavigatorNew>.Instance;
            PlayerFarming partner = Plugin.Runtime.RemotePlayers.RemotePlayer;
            if (_shared != menu)
            {
                Unshare();
                _shared = menu;
                _inputBefore = InputOwner(navigator) == partner ? null : InputOwner(navigator);
                _focused = _bought = -1;
                HideHints(menu);
                _log.Info($"[TEMPLE] The partner chooses: {PageOf(menu)}.");
            }
            if (InputOwner(navigator) != partner) InputOwner(navigator) = partner;
            if (menu.CanvasGroup != null) menu.CanvasGroup.blocksRaycasts = false;
            if (!menu.IsShowing && _view.Page == PageOf(menu) && Now - _viewAt < Silence) Follow(menu);
        }

        internal void Unshare()
        {
            if (ReferenceEquals(_shared, null)) return;
            CloseWindow(immediate: true);
            _shared = null;
            ReleaseInput();
        }

        // Hints for keys that do nothing here. They would also look for the partner's keyboard, which is on another machine.
        private static void HideHints(UIMenuBase menu)
        {
            foreach (UIMenuControlPrompts bar in menu.GetComponentsInChildren<UIMenuControlPrompts>(true)) bar.gameObject.SetActive(false);
            foreach (MMControlPrompt hint in menu.GetComponentsInChildren<MMControlPrompt>(true)) hint.gameObject.SetActive(false);
        }

        // Opening this one turns three doctrine fragments into a stone. The partner's has done that, and the result has to get here first.
        private static bool IsSettled(Page page) => page != Page.Crown || DataManager.Instance.DoctrineCurrentCount < 3;

        private static UIMenuBase Create(Page page)
        {
            UIManager manager = MonoSingleton<UIManager>.Instance;
            // Not through the UI manager's own methods, which stop time here and may begin an introduction.
            switch (page)
            {
                case Page.Altar: return manager.AltarMenuTemplate.Instantiate();
                case Page.Rituals: return manager.RitualsMenuTemplate.Instantiate();
                case Page.Doctrines: return manager.DoctrineMenuTemplate.Instantiate();
                case Page.Crown: return manager.PlayerUpgradesMenuTemplate.Instantiate();
                case Page.CultUpgrades: return manager.CultUpgradesMenuTemplate.Instantiate();
                case Page.Follower: return manager.FollowerSelectMenuTemplate.Instantiate();
                case Page.UpgradeTree: return manager.UpgradePlayerTreeMenuTemplate.Instantiate();
                case Page.SermonWheel: return manager.SermonWheelTemplate.Instantiate();
                default: return null;
            }
        }

        private void Open(Page page)
        {
            UINavigatorNew navigator = MonoSingleton<UINavigatorNew>.Instance;
            PlayerFarming before = InputOwner(navigator), partner = Plugin.Runtime.RemotePlayers.RemotePlayer;
            if (partner == null) return;
            _copy = Create(page);
            if (_copy == null) return;
            _copyPage = page;
            _copyId = _view.Id;
            _inputBefore = before == partner ? null : before;
            _focused = _bought = -1;
            // Some of these show the Lamb more than the Goat, and look here to find out whose they are.
            InputOwner(navigator) = partner;
            HideHints(_copy);
            switch (_copy)
            {
                case UIRitualsMenuController rituals:
                    rituals.Show(UpgradeSystem.Type.Count);
                    break;
                case UIFollowerSelectMenuController followers:
                    followers.Show(CeremonySync.Entries(_view.Options), false, (UpgradeSystem.Type)_view.Detail, true, false, true, false, false);
                    break;
                case UISermonWheelController wheel:
                    wheel.Show((InventoryItem.ITEM_TYPE)_view.Detail);
                    break;
                default:
                    _copy.Show();
                    break;
            }
            if (_copy.CanvasGroup != null) _copy.CanvasGroup.blocksRaycasts = false;
            _log.Info($"[TEMPLE] Watching the partner: {page}.");
        }

        private void Close(bool immediate)
        {
            UIMenuBase copy = _copy;
            if (ReferenceEquals(copy, null)) return;
            CloseWindow(immediate: true);
            _focusing = false;
            _copy = null;
            _copyPage = Page.None;
            // It mutes voices once it is open, and sets them back to what it remembers even if it never got that far.
            if (copy is UIUpgradePlayerTreeMenuController && copy.IsShowing) TreeVoices.SetValue(copy, AudioManager.Instance.GetVOBusVolume());
            // Introducing a new topic locks every menu until it is over.
            if (copy is UISermonWheelController && MonoSingleton<UINavigatorNew>.Instance != null)
                MonoSingleton<UINavigatorNew>.Instance.LockInput = MonoSingleton<UINavigatorNew>.Instance.LockNavigation = false;
            if (copy != null && copy.gameObject.activeInHierarchy && !copy.IsHiding) copy.Hide(immediate);
            ReleaseInput();
        }

        private void ReleaseInput()
        {
            UINavigatorNew navigator = MonoSingleton<UINavigatorNew>.Instance;
            if (navigator != null && InputOwner(navigator) == Plugin.Runtime?.RemotePlayers?.RemotePlayer) InputOwner(navigator) = _inputBefore;
            _inputBefore = null;
        }
    }
}
