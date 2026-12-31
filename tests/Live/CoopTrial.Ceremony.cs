using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Lamb.UI;
using Lamb.UI.AltarMenu;
using Lamb.UI.FollowerSelect;
using Lamb.UI.Rituals;
using Lamb.UI.SermonWheelOverlay;
using src.UINavigator;
using UnityEngine;
using MP = GoatOverIP.Plugin.Plugin;

// What a ceremony asks on the way: one chooses, the other sees the same menu and the same choice. GOIP_COOP_ONLY=ceremony.
public sealed partial class CoopTrial
{
    private static List<UpgradeTreeNode> NodesOf(UIMenuBase tree) => Field<List<UpgradeTreeNode>>(tree, "_treeNodes");

    // What somebody looking at the screen would read.
    private static string Shown(UIMenuBase menu)
    {
        var current = MonoSingleton<UINavigatorNew>.Instance.CurrentSelectable as Component;
        switch (menu)
        {
            case UIFollowerSelectMenuController followers:
                FollowerInformationBox box = followers.FollowerInfoBoxes.Find(b => current != null && b.Button.gameObject == current.gameObject);
                return $"{string.Join(",", followers.FollowerSelectEntries.Select(e => $"{e.FollowerInfo.ID}{e.AvailabilityStatus}"))}:{(box == null ? "nobody" : box.FollowerInfo.Name)}";
            case UIUpgradePlayerTreeMenuController tree:
                UpgradeTreeNode node = NodesOf(tree).Find(n => current != null && n.Button.gameObject == current.gameObject);
                return $"{string.Concat(NodesOf(tree).Select(n => (int)n.State))}:{(node == null ? "nothing" : node.Upgrade.ToString())}";
            case UISermonWheelController wheel:
                Vector3 eye = Field<RectTransform>(wheel, "_eye").localPosition;
                return $"{Field<TMPro.TextMeshProUGUI>(wheel, "_itemName").text}:{(eye.magnitude < 5f ? "middle" : Mathf.RoundToInt(Mathf.Atan2(eye.y, eye.x) * Mathf.Rad2Deg / 10f).ToString())}";
            default:
                return "no menu";
        }
    }

    // Where everybody stands, and where they ought to.
    private static string Congregation() => string.Join(" | ", DataManager.Instance.Followers.Select(info =>
    {
        Follower body = FollowerManager.FindFollowerByID(info.ID);
        FollowerBrain brain = FollowerBrain.FindBrainByID(info.ID);
        string where = body == null ? "no body" : $"{body.transform.position:F1} active={body.gameObject.activeInHierarchy} {body.State.CURRENT_STATE} {body.Spine.AnimationState?.GetCurrent(1)?.Animation?.Name} hood={body.Outfit?.IsHooded} unscaled={body.UseUnscaledTime}";
        return $"{info.Name} in {brain?.Location}>{brain?.DesiredLocation} {brain?.CurrentTaskType}/{brain?.CurrentTask?.State} last={brain?.LastPosition:F1} {where}";
    }));

    private IEnumerator WatchCongregation()
    {
        string last = null;
        while (true)
        {
            string now = Congregation();
            if (now != last) MP.Log.Info($"[trial] congregation x{Time.timeScale:F1}: {now}");
            last = now;
            yield return new WaitForSecondsRealtime(0.5f);
        }
    }

    private IEnumerator Ceremonies()
    {
        MP.Log.Info($"[trial] center={ChurchFollowerManager.Instance.RitualCenterPosition.position:F1} door={ChurchFollowerManager.Instance.DoorPosition.position:F1}");
        StartCoroutine(WatchCongregation());
        StartCoroutine(WatchShow());
        new Harmony("com.n0uur.goatoverip.trial").Patch(AccessTools.Method(typeof(RewiredUIInputSource), nameof(RewiredUIInputSource.GetAcceptButtonHeld)),
            postfix: new HarmonyMethod(typeof(CoopTrial), nameof(PressAccept)));
        foreach (bool host in new[] { true, false })
        {
            yield return Asked(host, typeof(UIFollowerSelectMenuController));
            yield return Asked(host, typeof(UISermonWheelController));
            yield return Asked(host, typeof(UIUpgradePlayerTreeMenuController));
            yield return Crown(host);
        }
    }

    private static bool _pressing;
    private static void PressAccept(ref bool __result) => __result |= _pressing;

    // The client watches every ceremony, also one the host performs for them.
    private bool _sawBar;
    private int _sawHeads;
    private float _sawHold;
    private IEnumerator WatchShow()
    {
        // The bar slides in for half a second, and again when the first orbs arrive.
        float barSince = 0f;
        int bars = 0;
        for (int pictures = 0; ;)
        {
            var bar = FindObjectOfType<UIDoctrineBar>();
            bool up = bar != null && bar.Container.anchoredPosition.y > 100f;
            barSince = up ? barSince + Time.unscaledDeltaTime : 0f;
            if (barSince > 0.3f && barSince - Time.unscaledDeltaTime <= 0.3f && bars < 6)
            {
                MP.Log.Info($"[trial] bar {bars}: {bar.SermonXPText.text} filled {bar.BarInstant.transform.localScale.x:F2} on {bar.GetComponentInParent<Canvas>()?.name}");
                ScreenCapture.CaptureScreenshot(FileName(_role, $"bar{bars++}.png"));
            }
            var shown = MP.Runtime.SplitLocationSync.Shown;
            _sawBar |= shown.Bar;
            _sawHeads = Mathf.Max(_sawHeads, shown.Heads);
            _sawHold = Mathf.Max(_sawHold, shown.Hold);
            if (pictures < 4 && shown.Orbs > pictures) ScreenCapture.CaptureScreenshot(FileName(_role, $"orbs{pictures++}.png"));
            yield return null;
        }
    }

    // Everybody who attends stands inside, with the same hood on both screens.
    private IEnumerator CheckCongregation(string key)
    {
        string Seats() => string.Join(",", DataManager.Instance.Followers.Select(info =>
        {
            Follower body = FollowerManager.FindFollowerByID(info.ID);
            if (body == null || !body.gameObject.activeInHierarchy) return $"{info.Name}:nowhere";
            float away = Vector2.Distance(body.transform.position, ChurchFollowerManager.Instance.RitualCenterPosition.position);
            return $"{info.Name}:{(away < 5f ? "inside" : $"outside at {body.transform.position:F1}")}:{(body.Outfit.IsHooded ? "hood" : "bare")}";
        }));
        yield return new WaitForSecondsRealtime(0.5f);
        string seats = Seats();
        MP.Log.Info($"[trial] {key} seats: {seats}");
        if (seats.Contains("outside") || seats.Contains("nowhere")) throw new System.Exception($"{key}: {seats}");
        Mark("seats-" + key, seats);
        yield return new WaitUntil(() => Partner("seats-" + key));
        if (ReadPartner("seats-" + key) != seats) throw new System.Exception($"{key}: {seats} here, {ReadPartner("seats-" + key)} there");
    }

    // The button is held on one machine, and both see it.
    private IEnumerator HoldAccept(string key, bool opens)
    {
        _sawHold = 0f;
        Mark("hold-" + key);
        yield return new WaitUntil(() => Partner("hold-" + key));
        _pressing = opens;
        yield return new WaitForSecondsRealtime(1.2f);
        ScreenCapture.CaptureScreenshot(FileName(_role, $"hold-{key}.png"));
        yield return new WaitForSecondsRealtime(3.5f);
        _pressing = false;
        MP.Log.Info($"[trial] {key} held: {_sawHold:F2}");
        if (!opens && _sawHold < 1f) throw new System.Exception($"The hold for {key} was only shown up to {_sawHold:F2}");
    }

    private IEnumerator Crown(bool hostOpens)
    {
        string key = $"{(hostOpens ? "host" : "guest")}-crown";
        bool opens = _host == hostOpens;
        yield return Within(20f, () => FreeInTemple, $"Not free before {key}");
        yield return new WaitForSecondsRealtime(1f);
        Mark("ask-" + key);
        yield return new WaitUntil(() => Partner("ask-" + key));
        if (opens)
        {
            Interaction_TempleAltar.Instance.OnInteract(Local.state);
            UIAltarMenuController altar = null;
            yield return Within(20f, () => (altar = FindObjectOfType<UIAltarMenuController>()) != null && !altar.IsShowing && !altar.IsHiding, $"No altar menu before {key}");
            yield return new WaitForSecondsRealtime(0.5f);
            Field<MMButton>(altar, "_playerUpgradesButton").onClick.Invoke();
        }
        UIPlayerUpgradesMenuController menu = null;
        yield return Within(20f, () => (menu = FindObjectOfType<UIPlayerUpgradesMenuController>()) != null && !menu.IsShowing, $"{key} is not on this screen");
        yield return new WaitForSecondsRealtime(0.5f);
        CrownAbilityItemBuyable item = Field<CrownAbilityItemBuyable[]>(menu, "_upgradeShopItems").First(one => !UpgradeSystem.GetUnlocked(one.Type));
        if (opens)
        {
            Inventory.AddItem(item.Cost.CostItem, item.Cost.CostValue);
            MonoSingleton<UINavigatorNew>.Instance.NavigateToNew(item.GetComponentInChildren<MMButton>());
        }
        yield return new WaitForSecondsRealtime(1.5f);
        int upgrades = DataManager.Instance.UnlockedUpgrades.Count;
        if (opens) AccessTools.Method(menu.GetType(), "UpgradeItemSelected").Invoke(menu, new object[] { item });
        yield return new WaitForSecondsRealtime(1.6f);
        yield return HoldAccept(key, opens);
        yield return Leave(key, opens);
        yield return Within(5f, () => DataManager.Instance.UnlockedUpgrades.Count == upgrades + 1, $"{DataManager.Instance.UnlockedUpgrades.Count - upgrades} abilities came out of {key}");
        Mark("done-" + key);
        yield return new WaitUntil(() => Partner("done-" + key));
    }

    // Afterwards the game offers the altar again, to whoever performed.
    private IEnumerator Leave(string key, bool opens)
    {
        for (float end = Time.realtimeSinceStartup + 60f, free = 0f; free < 1.5f; free = FreeInTemple ? free + Time.unscaledDeltaTime : 0f)
        {
            if (Time.realtimeSinceStartup > end) throw new System.Exception($"Not free after {key}: {string.Join(",", UIMenuBase.ActiveMenus.Select(m => m.GetType().Name))} {Local.state.CURRENT_STATE} sequence={MP.Runtime.NativeSequencePlaying} time={Time.timeScale}");
            var altar = opens ? FindObjectOfType<UIAltarMenuController>() : null;
            if (altar != null && !altar.IsShowing && !altar.IsHiding) altar.OnCancelButtonInput();
            yield return null;
        }
    }

    private bool FreeInTemple => UIMenuBase.ActiveMenus.Count == 0 && !MP.Runtime.NativeSequencePlaying && Local.state.CURRENT_STATE == StateMachine.State.Idle && Time.timeScale > 0f;

    private IEnumerator Asked(bool hostOpens, System.Type kind)
    {
        string key = $"{(hostOpens ? "host" : "guest")}-{kind.Name}";
        bool opens = _host == hostOpens;
        yield return Within(20f, () => FreeInTemple, $"Not free before {key}");
        if (_host)
        {
            DataManager.Instance.NextRitualFree = true;
            DataManager.Instance.PreviousSermonDayIndex = -1;
            DoctrineUpgradeSystem.SetXPBySermon(SermonCategory.PlayerUpgrade, DoctrineUpgradeSystem.GetXPTargetBySermon(SermonCategory.PlayerUpgrade));
        }
        yield return new WaitForSecondsRealtime(2f);
        Mark("ask-" + key);
        yield return new WaitUntil(() => Partner("ask-" + key));
        if (opens)
        {
            DataManager.Instance.PreviousSermonDayIndex = -1;
            Interaction_TempleAltar.Instance.OnInteract(Local.state);
            UIAltarMenuController altar = null;
            yield return Within(20f, () => (altar = FindObjectOfType<UIAltarMenuController>()) != null && !altar.IsShowing && !altar.IsHiding, $"No altar menu before {key}");
            yield return new WaitForSecondsRealtime(0.5f);
            if (kind == typeof(UIUpgradePlayerTreeMenuController)) Field<MMButton>(altar, "_sermonButton").onClick.Invoke();
            else
            {
                bool ritual = kind == typeof(UIFollowerSelectMenuController);
                Field<MMButton>(altar, ritual ? "_ritualsButton" : "_playerUpgradesButton").onClick.Invoke();
                System.Type page = ritual ? typeof(UIRitualsMenuController) : typeof(UIPlayerUpgradesMenuController);
                UIMenuBase list = null;
                yield return Within(15f, () => (list = (UIMenuBase)FindObjectOfType(page)) != null && !list.IsShowing, $"{page.Name} did not open");
                yield return new WaitForSecondsRealtime(0.5f);
                AccessTools.Method(page, "RitualItemSelected").Invoke(list, new object[] { ritual ? UpgradeSystem.Type.Ritual_AssignFaithEnforcer : UpgradeSystem.PrimaryRitual1 });
            }
        }
        UIMenuBase menu = null;
        yield return Within(60f, () => (menu = (UIMenuBase)FindObjectOfType(kind)) != null && !menu.IsShowing && !menu.IsHiding, $"{key} is not on this screen");
        yield return new WaitForSecondsRealtime(1f);
        MP.Log.Info($"[trial] {key} is open: {Shown(menu)}, copy={MP.Runtime.SplitLocationSync.IsWatchingAltar}");
        yield return CheckCongregation(key);
        UpgradeTreeNode bought = null;
        if (opens)
        {
            switch (menu)
            {
                case UIFollowerSelectMenuController followers:
                    MonoSingleton<UINavigatorNew>.Instance.NavigateToNew(followers.FollowerInfoBoxes.Last().Button);
                    break;
                case UIUpgradePlayerTreeMenuController tree:
                    bought = NodesOf(tree).Last(n => n.State == UpgradeTreeNode.NodeState.Available);
                    Field<UpgradeMenuCursor>(tree, "_cursor").NavigateTo(bought.Button);
                    MonoSingleton<UINavigatorNew>.Instance.NavigateToNew(bought.Button);
                    break;
                case UISermonWheelController wheel:
                    AccessTools.Field(typeof(UISermonWheelController), "_pointerSelectedOption").SetValue(wheel, Field<List<SermonWheelCategory>>(wheel, "_wheelItems")[2]);
                    break;
            }
            yield return new WaitForSecondsRealtime(1.5f);
            Mark("asked-" + key, Shown(menu));
        }
        else
        {
            yield return new WaitUntil(() => Partner("asked-" + key));
            yield return Within(4f, () => Shown(menu) == ReadPartner("asked-" + key), $"{key} shows {Shown(menu)}, not {ReadPartner("asked-" + key)}");
            Mark("asked-" + key, Shown(menu));
        }
        MP.Log.Info($"[trial] {key}: {Shown(menu)}");
        yield return new WaitForSecondsRealtime(0.5f);
        ScreenCapture.CaptureScreenshot(FileName(_role, $"ask-{key}.png"));
        yield return new WaitForSecondsRealtime(0.5f);
        Mark("looked-" + key);
        yield return new WaitUntil(() => Partner("looked-" + key));
        int upgrades = DataManager.Instance.UnlockedUpgrades.Count;
        _sawBar = false;
        _sawHeads = 0;
        int orbs = MP.Runtime.SplitLocationSync.Shown.Orbs;
        if (opens && bought == null) menu.OnCancelButtonInput();
        if (kind == typeof(UIUpgradePlayerTreeMenuController))
        {
            if (opens) AccessTools.Method(typeof(UIUpgradePlayerTreeMenuController), "OnNodeSelected").Invoke(menu, new object[] { bought });
            yield return new WaitForSecondsRealtime(1.5f);
            yield return HoldAccept(key, opens);
            ScreenCapture.CaptureScreenshot(FileName(_role, $"bought-{key}.png"));
        }
        yield return Within(20f, () => menu == null || !menu.gameObject.activeInHierarchy, $"{key} stays on this screen");
        yield return Leave(key, opens);
        if (kind == typeof(UIUpgradePlayerTreeMenuController) && !_host)
        {
            orbs = MP.Runtime.SplitLocationSync.Shown.Orbs - orbs;
            MP.Log.Info($"[trial] {key}: bar={_sawBar} numbers={_sawHeads} orbs={orbs}");
            if (!_sawBar || _sawHeads != DataManager.Instance.Followers.Count || orbs == 0) throw new System.Exception($"The sermon was not shown: bar={_sawBar} numbers={_sawHeads} orbs={orbs}");
        }
        int more = DataManager.Instance.UnlockedUpgrades.Count - upgrades;
        MP.Log.Info($"[trial] after {key}: {more} more upgrades, input={MonoSingleton<UINavigatorNew>.Instance.AllowInputOnlyFromPlayer}");
        if (MonoSingleton<UINavigatorNew>.Instance.AllowInputOnlyFromPlayer == Remote) throw new System.Exception($"This player's buttons still belong to the partner after {key}");
        if (MonoSingleton<UINavigatorNew>.Instance.LockInput || MonoSingleton<UINavigatorNew>.Instance.LockNavigation) throw new System.Exception($"Menus stay locked after {key}");
        Mark("done-" + key, string.Join(",", DataManager.Instance.UnlockedUpgrades.OrderBy(u => (int)u)));
        yield return new WaitUntil(() => Partner("done-" + key));
        if (ReadPartner("done-" + key) != string.Join(",", DataManager.Instance.UnlockedUpgrades.OrderBy(u => (int)u))) throw new System.Exception($"Different upgrades after {key}");
        if (kind == typeof(UIUpgradePlayerTreeMenuController) && opens && more != 1) throw new System.Exception($"{more} upgrades came out of {key}");
    }
}
