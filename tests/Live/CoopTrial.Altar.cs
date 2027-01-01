using System.Collections;
using System.Linq;
using HarmonyLib;
using Lamb.UI;
using Lamb.UI.AltarMenu;
using src.UINavigator;
using UnityEngine;
using MP = GoatOverIP.Plugin.Plugin;

// One opens the altar. The other sees the same menu and the same choice, cannot use it, and is free again afterwards.
public sealed partial class CoopTrial
{
    private static string AltarView(UIAltarMenuController menu)
    {
        MMButton[] buttons = menu.GetComponentsInChildren<MMButton>(true);
        var current = MonoSingleton<UINavigatorNew>.Instance.CurrentSelectable as Component;
        return string.Join("", buttons.Select(b => b.gameObject.activeSelf ? "1" : "0")) + ":" + System.Array.FindIndex(buttons, b => current != null && b.gameObject == current.gameObject);
    }

    private static int _recruitNotes;
    private static void NoteRecruit(NotificationCentre.NotificationType __0) { if (__0 == NotificationCentre.NotificationType.NewRecruit) _recruitNotes++; }

    // Before anybody joins, like a cult that has existed for a while.
    private static void NameCult()
    {
        if (MP.Options.AutoRole == GoatOverIP.Core.Session.SessionRole.Host && MP.Runtime?.Session?.IsActive != true && DataManager.Instance != null &&
            string.IsNullOrEmpty(DataManager.Instance.CultName))
        {
            DataManager cult = DataManager.Instance;
            cult.CultName = "The Trial";
            if (!Only("cult") && !Only("ceremony") && !Only("ritual") && !Rites) return;
            // Everything the altar can offer.
            cult.FirstDoctrineStone = cult.HasOnboardedCultLevel = true;
            cult.Doctrine_WorkWorship_Level = cult.Doctrine_Food_Level = 1;
            if (!DoctrineUpgradeSystem.UnlockedUpgrades.Contains(DoctrineUpgradeSystem.DoctrineType.WorkWorship_Inspire))
                DoctrineUpgradeSystem.UnlockedUpgrades.Add(DoctrineUpgradeSystem.DoctrineType.WorkWorship_Inspire);
            if (!cult.UnlockedUpgrades.Contains(UpgradeSystem.Type.Ritual_FirePit)) cult.UnlockedUpgrades.Add(UpgradeSystem.Type.Ritual_FirePit);
            if (!Only("ceremony")) return;
            foreach (UpgradeSystem.Type known in new[] { UpgradeSystem.PrimaryRitual1, UpgradeSystem.Type.Ritual_AssignFaithEnforcer })
                if (!cult.UnlockedUpgrades.Contains(known)) cult.UnlockedUpgrades.Add(known);
            if (!DoctrineUpgradeSystem.UnlockedUpgrades.Contains(DoctrineUpgradeSystem.DoctrineType.Special_Bonfire))
                DoctrineUpgradeSystem.UnlockedUpgrades.Add(DoctrineUpgradeSystem.DoctrineType.Special_Bonfire);
            cult.TryRevealTutorialTopic(TutorialTopic.PlayerLevelUp);
            foreach (int fleece in new[] { 0, 1, 2, 3 }) if (!cult.UnlockedFleeces.Contains(fleece)) cult.UnlockedFleeces.Add(fleece);
        }
    }

    private static string FocusIn(UIMenuBase menu)
    {
        var entries = menu.GetComponentsInChildren<UnityEngine.UI.Selectable>(true);
        var current = MonoSingleton<UINavigatorNew>.Instance.CurrentSelectable as Component;
        int at = System.Array.FindIndex(entries, e => current != null && e.gameObject == current.gameObject);
        string tab = menu is UIDoctrineMenuController ? "/" + Traverse.Create(menu).Field("tabNavigatorBase").Property("CurrentMenuIndex").GetValue<int>() : "";
        return $"{menu.GetType().Name}{tab}:{entries.Length}:{at}:{(at < 0 ? "nothing" : current.name)}";
    }

    // Every menu one gets to from the altar, opened by one and seen by both.
    private IEnumerator MenusBehindAltar(bool hostOpens)
    {
        string turn = hostOpens ? "host" : "guest";
        bool opens = _host == hostOpens;
        yield return Within(15f, () => !MP.Runtime.NativeSequencePlaying && UIMenuBase.ActiveMenus.Count == 0 && Local.state.CURRENT_STATE == StateMachine.State.Idle, "Not free before the menus");
        Mark("behind-" + turn);
        yield return new WaitUntil(() => Partner("behind-" + turn));
        if (opens) Interaction_TempleAltar.Instance.OnInteract(Local.state);
        UIAltarMenuController altar = null;
        foreach (var page in new (string Button, System.Type Menu)[] { ("_playerUpgradesButton", typeof(UIPlayerUpgradesMenuController)), ("_ritualsButton", typeof(Lamb.UI.Rituals.UIRitualsMenuController)),
            ("_doctrineButton", typeof(UIDoctrineMenuController)), ("_cultUpgradeButton", typeof(UICultUpgradesMenuController)) })
        {
            string key = $"{turn}{page.Button}";
            yield return Within(20f, () => (altar = FindObjectOfType<UIAltarMenuController>()) != null && !altar.IsShowing && !altar.IsHiding, $"No altar menu before {key}");
            // Coming back to the altar takes a step, and then they stand there again, on both screens.
            string poses = "";
            yield return Within(3f, () => (poses = $"{Playing(opens ? Local : Remote)}|{Playing(opens ? Remote : Local)}") == "build|sermons/second-player-loop", $"At the altar they play {poses} before {key}");
            yield return new WaitForSecondsRealtime(0.5f);
            poses = $"{Playing(opens ? Local : Remote)}|{Playing(opens ? Remote : Local)}";
            if (poses != "build|sermons/second-player-loop") throw new System.Exception($"At the altar they play {poses} before {key}");
            Mark("altarFor-" + key);
            yield return new WaitUntil(() => Partner("altarFor-" + key));
            if (opens)
            {
                var button = Field<MMButton>(altar, page.Button);
                if (!button.gameObject.activeSelf) throw new System.Exception($"The altar does not offer {page.Button}");
                button.onClick.Invoke();
            }
            UIMenuBase menu = null;
            yield return Within(15f, () => (menu = (UIMenuBase)FindObjectOfType(page.Menu)) != null && !menu.IsShowing, $"{page.Menu.Name} of the {turn} is not here");
            yield return new WaitForSecondsRealtime(0.8f);
            if (menu is UIPlayerUpgradesMenuController)
            {
                object shelf = AccessTools.Field(typeof(UIPlayerUpgradesMenuController), "_fleeceContainer").GetValue(menu);
                bool fleeces = (shelf as GameObject ?? ((Component)shelf).gameObject).activeSelf;
                if (fleeces != hostOpens) throw new System.Exception(fleeces ? "The Goat is offered fleeces" : "The Lamb is offered no fleeces");
            }
            if (opens)
            {
                var choices = menu.GetComponentsInChildren<MMButton>(false).Where(b => b.isActiveAndEnabled && b.interactable).ToArray();
                if (choices.Length > 1) MonoSingleton<UINavigatorNew>.Instance.NavigateToNew(choices[1]);
                yield return new WaitForSecondsRealtime(0.3f);
                Mark("menu-" + key, FocusIn(menu));
            }
            else
            {
                yield return new WaitUntil(() => Partner("menu-" + key));
                yield return Within(4f, () => FocusIn(menu) == ReadPartner("menu-" + key), $"{key} shows {FocusIn(menu)}, not {ReadPartner("menu-" + key)}");
                Mark("menu-" + key, FocusIn(menu));
            }
            MP.Log.Info($"[trial] {key}: {FocusIn(menu)}, watching={MP.Runtime.SplitLocationSync.IsWatchingAltar}");
            ScreenCapture.CaptureScreenshot(FileName(_role, $"menu-{key}.png"));
            yield return new WaitForSecondsRealtime(0.4f);
            Mark("seen-" + key);
            yield return new WaitUntil(() => Partner("seen-" + key));
            if (opens) menu.OnCancelButtonInput();
        }
        yield return Within(20f, () => (altar = FindObjectOfType<UIAltarMenuController>()) != null && !altar.IsShowing && !altar.IsHiding, "No altar menu after the others");
        Mark("altarLast-" + turn);
        yield return new WaitUntil(() => Partner("altarLast-" + turn));
        if (opens) altar.OnCancelButtonInput();
        yield return Within(12f, () => UIMenuBase.ActiveMenus.Count == 0 && !MP.Runtime.NativeSequencePlaying && Local.state.CURRENT_STATE == StateMachine.State.Idle && Time.timeScale > 0f, "Not free after the menus");
        string cult = $"{DataManager.Instance.CompletedDoctrineStones}:{DataManager.Instance.DoctrineCurrentCount}:{DataManager.Instance.TempleLevel}:{DataManager.Instance.PlayerFleece}:{DataManager.Instance.UnlockedUpgrades.Count}";
        Mark("after-" + turn, cult);
        yield return new WaitUntil(() => Partner("after-" + turn));
        MP.Log.Info($"[trial] cult after the menus of the {turn}: {cult} / {ReadPartner("after-" + turn)}");
        if (ReadPartner("after-" + turn) != cult) throw new System.Exception($"Looking changed the cult: {cult} here, {ReadPartner("after-" + turn)} there");
    }

    // Whoever gains or spends something, both see one popup about it, and it says the same.
    private static readonly System.Collections.Generic.List<string> _itemNotes = new System.Collections.Generic.List<string>();
    private static void NoteItem(InventoryItem.ITEM_TYPE __0, int __1) => _itemNotes.Add($"{__0}{__1:+0;-0}");

    private IEnumerator AnnounceItems()
    {
        new Harmony("com.n0uur.goatoverip.trial").Patch(AccessTools.Method(typeof(NotificationCentre), nameof(NotificationCentre.PlayItemNotification)),
            postfix: new HarmonyMethod(typeof(CoopTrial), nameof(NoteItem)));
        foreach (bool host in new[] { true, false })
        {
            string turn = host ? "host" : "guest";
            _itemNotes.Clear();
            Mark("itemsReady-" + turn);
            yield return new WaitUntil(() => Partner("itemsReady-" + turn));
            if (host == _host)
            {
                Inventory.AddItem(InventoryItem.ITEM_TYPE.LOG, 5);
                yield return new WaitForSecondsRealtime(1f);
                Inventory.ChangeItemQuantity(InventoryItem.ITEM_TYPE.LOG, -2);
            }
            yield return new WaitForSecondsRealtime(3f);
            // Somebody may be picking berries meanwhile.
            string notes = string.Join(",", _itemNotes.Where(note => note.StartsWith("LOG")));
            MP.Log.Info($"[trial] the {turn}'s items were announced as: {string.Join(",", _itemNotes)}; {Inventory.GetItemQuantity(InventoryItem.ITEM_TYPE.LOG)} logs");
            if (notes != "LOG+5,LOG-2") throw new System.Exception($"The {turn}'s items were announced as '{notes}'");
            Mark("itemsTold-" + turn, Inventory.GetItemQuantity(InventoryItem.ITEM_TYPE.LOG).ToString());
            yield return new WaitUntil(() => Partner("itemsTold-" + turn));
            if (ReadPartner("itemsTold-" + turn) != Inventory.GetItemQuantity(InventoryItem.ITEM_TYPE.LOG).ToString()) throw new System.Exception("Different numbers of logs");
        }
    }

    // Each finds somebody once, and both are told once.
    private IEnumerator AnnounceRecruit()
    {
        if (DataManager.Instance.CultName != "The Trial") throw new System.Exception($"The cult is called '{DataManager.Instance.CultName}' here");
        foreach (System.Reflection.MethodInfo play in AccessTools.GetDeclaredMethods(typeof(NotificationCentreScreen)).Where(m => m.Name == "Play" && m.GetParameters().Length > 0 &&
            m.GetParameters()[0].ParameterType == typeof(NotificationCentre.NotificationType)))
            new Harmony("com.n0uur.goatoverip.trial").Patch(play, postfix: new HarmonyMethod(typeof(CoopTrial), nameof(NoteRecruit)));
        foreach (bool host in new[] { true, false })
        {
            string turn = host ? "host" : "guest";
            _recruitNotes = 0;
            Mark("recruitReady-" + turn);
            yield return new WaitUntil(() => Partner("recruitReady-" + turn));
            if (host == _host) FollowerManager.CreateNewRecruit(FollowerInfo.NewCharacter(FollowerLocation.Base), NotificationCentre.NotificationType.NewRecruit);
            yield return Within(8f, () => _recruitNotes > 0, $"Nobody told this player about the {turn}'s recruit");
            yield return new WaitForSecondsRealtime(2f);
            MP.Log.Info($"[trial] the {turn}'s recruit was announced {_recruitNotes} times");
            if (_recruitNotes != 1) throw new System.Exception($"The {turn}'s recruit was announced {_recruitNotes} times");
            Mark("recruitTold-" + turn);
            yield return new WaitUntil(() => Partner("recruitTold-" + turn));
        }
    }

    // How often the pose of whoever watches changes. It settles once.
    private int _poseChanges;
    private IEnumerator CountPoses()
    {
        string last = Playing(Local);
        for (float end = Time.realtimeSinceStartup + 1f; Time.realtimeSinceStartup < end;)
        {
            yield return null;
            if (Playing(Local) == last) continue;
            last = Playing(Local);
            _poseChanges++;
        }
    }

    private IEnumerator AltarMenu(bool hostOpens)
    {
        string turn = hostOpens ? "host" : "guest";
        bool opens = _host == hostOpens;
        yield return Within(15f, () => !MP.Runtime.NativeSequencePlaying && UIMenuBase.ActiveMenus.Count == 0 && Local.state.CURRENT_STATE == StateMachine.State.Idle &&
            MP.Runtime.Session.GetPrimaryRemote()?.Location == (int)FollowerLocation.Church && PlayerFarming.Location == FollowerLocation.Church, "Not free before the altar");
        Mark("altarReady-" + turn);
        yield return new WaitUntil(() => Partner("altarReady-" + turn));
        if (opens) Interaction_TempleAltar.Instance.OnInteract(Local.state);
        UIAltarMenuController menu = null;
        yield return Within(20f, () => (menu = FindObjectOfType<UIAltarMenuController>()) != null && !menu.IsShowing, $"No altar menu while the {turn} is at the altar");
        yield return new WaitForSecondsRealtime(1f);
        foreach (int step in new[] { 0, 1 })
        {
            if (opens)
            {
                MMButton[] shown = menu.GetComponentsInChildren<MMButton>(true).Where(b => b.gameObject.activeSelf).ToArray();
                MonoSingleton<UINavigatorNew>.Instance.NavigateToNew(shown[step % shown.Length]);
                yield return null;
                Mark($"altar-{turn}{step}", AltarView(menu));
                yield return new WaitUntil(() => Partner($"altar-{turn}{step}"));
            }
            else
            {
                yield return new WaitUntil(() => Partner($"altar-{turn}{step}"));
                yield return Within(3f, () => AltarView(menu) == ReadPartner($"altar-{turn}{step}"), $"The copy shows {AltarView(menu)}, not {ReadPartner($"altar-{turn}{step}")}");
                Mark($"altar-{turn}{step}", AltarView(menu));
            }
        }
        MP.Log.Info($"[trial] altar of the {turn}: {AltarView(menu)}, Local {Playing(Local)} {Local.state.CURRENT_STATE} at {Local.transform.position:F1}, partner {Playing(Remote)} at {Remote.transform.position:F1}, watching={MP.Runtime.SplitLocationSync.IsWatchingAltar}");
        ScreenCapture.CaptureScreenshot(FileName(_role, $"altar-{turn}.png"));
        _poseChanges = 0;
        yield return CountPoses();
        MP.Log.Info($"[trial] pose changes at the altar of the {turn}: {_poseChanges}");
        if (_poseChanges > 1) throw new System.Exception($"The pose at the altar changed {_poseChanges} times in a second");
        if (!opens && Playing(Local)?.StartsWith("sermons/second-player") != true) throw new System.Exception($"Whoever watches only plays {Playing(Local)}");
        Mark("altarSeen-" + turn);
        yield return new WaitUntil(() => Partner("altarSeen-" + turn));
        if (opens) menu.OnCancelButtonInput();
        yield return Within(12f, () => UIMenuBase.ActiveMenus.Count == 0 && !MP.Runtime.NativeSequencePlaying &&
            Local.state.CURRENT_STATE == StateMachine.State.Idle && Time.timeScale > 0f, "Not free after the altar");
        Mark("altarLeft-" + turn);
        yield return new WaitUntil(() => Partner("altarLeft-" + turn));
    }
}
