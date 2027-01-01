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

    // How every menu leaves the screen, on both machines.
    private static readonly List<string> Closings = new List<string>();
    private static void NoteClosing(UIMenuBase __instance, bool immediate)
    {
        string closing = $"{__instance.GetType().Name} {(immediate ? "at once" : "fades")}";
        Closings.Add(closing);
        MP.Log.Info($"[trial] closes: {closing}");
    }

    // After a purchase the menu goes once, in the same way for both.
    private IEnumerator LeavesOnce(string key, System.Type menu)
    {
        yield return new WaitForSecondsRealtime(1.5f);
        string way = Closings.LastOrDefault(one => one.StartsWith(menu.Name + " ")) ?? "never";
        MP.Log.Info($"[trial] after {key}: {way}");
        Mark("leaves-" + key, way);
        yield return new WaitUntil(() => Partner("leaves-" + key));
        if (way != ReadPartner("leaves-" + key) || !way.EndsWith("at once")) throw new System.Exception($"After {key}: {way} here, {ReadPartner("leaves-" + key)} there");
        Closings.Clear();
    }

    // Where each faith bar that popped up on this screen ends.
    private static readonly List<float> Faiths = new List<float>();
    private static void NoteFaith(float faithAmount)
    {
        Faiths.Add(CultFaithManager.CurrentFaith + faithAmount);
        MP.Log.Info($"[trial] faith bar: {CultFaithManager.CurrentFaith:F1}, {faithAmount:F1} to {Faiths[Faiths.Count - 1]:F1}");
    }

    private IEnumerator SameFaith(string key)
    {
        yield return new WaitForSecondsRealtime(1f);
        Mark("faith-" + key, $"{Faiths.Count} {(Faiths.Count == 0 ? 0f : Faiths[Faiths.Count - 1]).ToString("F1", System.Globalization.CultureInfo.InvariantCulture)}");
        yield return new WaitUntil(() => Partner("faith-" + key));
        string[] there = ReadPartner("faith-" + key).Split(' ');
        float last = float.Parse(there[1], System.Globalization.CultureInfo.InvariantCulture);
        MP.Log.Info($"[trial] {key}: {Faiths.Count} faith bars here, {there[0]} there");
        if (Faiths.Count == 0 || there[0] != Faiths.Count.ToString() || Mathf.Abs(last - Faiths[Faiths.Count - 1]) > 0.2f)
            throw new System.Exception($"Faith bars after {key}: {Faiths.Count} here to {Faiths.LastOrDefault():F1}, {there[0]} there to {last:F1}");
        Faiths.Clear();
    }

    private IEnumerator ShootFaith(string key)
    {
        yield return new WaitUntil(() => Faiths.Count > 0);
        yield return new WaitForSecondsRealtime(0.45f);
        ScreenCapture.CaptureScreenshot(FileName(_role, $"faith-{key}.png"));
    }

    private static bool BookLies => Interaction_TempleAltar.Instance.spriteRenderer.sprite != Interaction_TempleAltar.Instance.AltarNoBook;

    private IEnumerator SameBook(string key, bool lies)
    {
        MP.Log.Info($"[trial] {key}: the book {(lies ? "lies there" : "is gone")}");
        Mark("book-" + key, lies.ToString());
        yield return new WaitUntil(() => Partner("book-" + key));
        if (ReadPartner("book-" + key) != lies.ToString()) throw new System.Exception($"{key}: the book lies there: {lies} here, {ReadPartner("book-" + key)} there");
    }

    private IEnumerator Ceremonies()
    {
        new Harmony("com.n0uur.goatoverip.trial").Patch(AccessTools.Method(typeof(FaithBarFake), nameof(FaithBarFake.Play)), new HarmonyMethod(typeof(CoopTrial), nameof(NoteFaith)));
        new Harmony("com.n0uur.goatoverip.trial").Patch(AccessTools.Method(typeof(UIMenuBase), nameof(UIMenuBase.Hide)), new HarmonyMethod(typeof(CoopTrial), nameof(NoteClosing)));
        MP.Log.Info($"[trial] center={ChurchFollowerManager.Instance.RitualCenterPosition.position:F1} door={ChurchFollowerManager.Instance.DoorPosition.position:F1}");
        StartCoroutine(WatchCongregation());
        StartCoroutine(WatchShow());
        new Harmony("com.n0uur.goatoverip.trial").Patch(AccessTools.Method(typeof(RewiredGameplayInputSource), nameof(RewiredGameplayInputSource.GetInteractButtonHeld)),
            postfix: new HarmonyMethod(typeof(CoopTrial), nameof(PressAccept)));
        new Harmony("com.n0uur.goatoverip.trial").Patch(AccessTools.Method(typeof(RewiredUIInputSource), nameof(RewiredUIInputSource.GetCancelButtonDown)),
            postfix: new HarmonyMethod(typeof(CoopTrial), nameof(PressCancel)));
        // GOIP_COOP_SHORT=1 leaves the ceremonies out.
        if (System.Environment.GetEnvironmentVariable("GOIP_COOP_SHORT") != "1") foreach (bool host in new[] { true, false })
        {
            yield return Asked(host, typeof(UIFollowerSelectMenuController));
            yield return Asked(host, typeof(UISermonWheelController));
            yield return Asked(host, typeof(UIUpgradePlayerTreeMenuController));
            yield return Crown(host);
        }
        yield return Customise();
        yield return BuyFleece();
        yield return TempleBorders();
        yield return UpgradeTemple(hostBuys: true);
        yield return UpgradeTemple(hostBuys: false);
        yield return TwoTrees();
    }

    // Worn alone it is called after the fleece, and put together with a weapon it is not. What counts is whose parts it has.
    private static string Fleece(PlayerFarming lamb)
    {
        Spine.Skin worn = lamb.Spine.Skeleton.Skin;
        if (worn == null) return "nothing";
        var parts = new HashSet<Spine.Attachment>(worn.Attachments.Select(entry => entry.Attachment));
        return lamb.Spine.Skeleton.Data.Skins.Where(skin => System.Text.RegularExpressions.Regex.IsMatch(skin.Name, "^Lamb_[0-9]+$"))
            .OrderByDescending(skin => skin.Attachments.Count(entry => parts.Contains(entry.Attachment))).First().Name;
    }

    private IEnumerator OpenFromAltar(string button, bool hostOpens = true)
    {
        if (_host != hostOpens) yield break;
        Interaction_TempleAltar.Instance.OnInteract(Local.state);
        UIAltarMenuController altar = null;
        yield return Within(20f, () => (altar = FindObjectOfType<UIAltarMenuController>()) != null && !altar.IsShowing && !altar.IsHiding, $"No altar menu for {button}");
        yield return new WaitForSecondsRealtime(0.5f);
        Field<MMButton>(altar, button).onClick.Invoke();
    }

    // Both look at the same thing, and it is not what it was.
    private string _sameBefore;
    private IEnumerator Same(string key, System.Func<string> what)
    {
        yield return new WaitForSecondsRealtime(1.5f);
        string now = what();
        MP.Log.Info($"[trial] {key}: {now}");
        Mark("same-" + key, now);
        yield return new WaitUntil(() => Partner("same-" + key));
        if (ReadPartner("same-" + key) != now) throw new System.Exception($"{key}: {now} here, {ReadPartner("same-" + key)} there");
        if (now == _sameBefore) throw new System.Exception($"{key} changed nothing: {now}");
        _sameBefore = now;
        ScreenCapture.CaptureScreenshot(FileName(_role, $"same-{key}.png"));
        yield return new WaitForSecondsRealtime(0.4f);
    }

    // With the button held, and then the Lamb puts it on in a scene of its own.
    private IEnumerator BuyFleece()
    {
        const int blue = 5;
        yield return Within(20f, () => FreeInTemple, "Not free before the new fleece");
        if (_host) Inventory.AddItem(InventoryItem.ITEM_TYPE.TALISMAN, 1);
        yield return new WaitForSecondsRealtime(1f);
        Mark("ask-buy");
        yield return new WaitUntil(() => Partner("ask-buy"));
        yield return OpenFromAltar("_playerUpgradesButton");
        UIPlayerUpgradesMenuController menu = null;
        yield return Within(20f, () => (menu = FindObjectOfType<UIPlayerUpgradesMenuController>()) != null && !menu.IsShowing, "The crown menu is not on this screen");
        if (_host)
        {
            MonoSingleton<UINavigatorNew>.Instance.NavigateToNew(Field<FleeceItemBuyable[]>(menu, "_fleeceItems").First(one => one.Fleece == blue).GetComponentInChildren<MMButton>());
            yield return new WaitForSecondsRealtime(1.5f);
            AccessTools.Method(menu.GetType(), "FleeceItemSelected").Invoke(menu, new object[] { blue });
        }
        yield return Within(6f, () => menu.CanvasGroup != null && !menu.CanvasGroup.interactable, "The new fleece does not move to the middle");
        yield return new WaitForSecondsRealtime(1.6f);
        yield return HoldAccept("buy", _host);
        yield return LeavesOnce("buy", typeof(UIPlayerUpgradesMenuController));
        yield return Leave("the new fleece", _host);
        _sameBefore = null;
        yield return Same("bought", () => $"{DataManager.Instance.UnlockedFleeces.Contains(blue)}:{DataManager.Instance.PlayerFleece}:{Fleece(_host ? Local : Remote)}");
        if (!_sameBefore.StartsWith("True:5:Lamb_5")) throw new System.Exception($"The new fleece: {_sameBefore}");
    }

    // The bar of sins as it fills up: which icons are lit, each time that changes.
    private readonly List<string> _bar = new List<string>();
    private IEnumerator WatchBar(System.Func<bool> until)
    {
        _bar.Clear();
        while (!until())
        {
            UICultUpgradeProgress bar = FindObjectOfType<UICultUpgradeProgress>();
            if (bar != null)
            {
                string lit = string.Concat(Field<List<UICultUpgradeProgressNode>>(bar, "nodes").Select(node => node.locked ? "-" : "o"));
                if (_bar.Count == 0 || _bar[_bar.Count - 1] != lit) _bar.Add(lit);
            }
            yield return null;
        }
    }

    // How many of the new decorations stand, each time one is added, and how long it takes from the first to the last.
    private readonly List<string> _decorated = new List<string>();
    private float _decorating, _shaken;
    private bool _bookDuring;
    private IEnumerator WatchDecorations(System.Func<bool> until)
    {
        _decorated.Clear();
        _shaken = 0f;
        Transform eye = CameraManager.instance.CameraRef.transform;
        MP.Log.Info($"[trial] camera: {string.Join(" < ", eye.GetComponentsInParent<Transform>(true).Select(part => $"{part.name}[{string.Join("+", part.GetComponents<MonoBehaviour>().Where(one => one != null).Select(one => one.GetType().Name))}]"))}");
        float first = 0f;
        while (!until())
        {
            // Once it stands still otherwise: how far the shake turns it.
            if (_decorated.Count > 3) _shaken = Mathf.Max(_shaken, Mathf.Abs(Mathf.DeltaAngle(eye.eulerAngles.z, 0f)), Mathf.Abs(Mathf.DeltaAngle(eye.eulerAngles.y, 0f)));
            TempleDecorationsManager temple = TempleDecorationsManager.Instance;
            var parts = temple == null ? null : Field<List<GameObject>>(temple, "individualDecorationsToAnimate");
            if (parts != null && parts.Count > 0)
            {
                string standing = $"{parts.Count(part => part != null && part.activeSelf)}/{parts.Count}";
                if (_decorated.Count == 0 ? standing.StartsWith("0/") : _decorated[_decorated.Count - 1] != standing)
                {
                    if (_decorated.Count == 1) first = Time.realtimeSinceStartup;
                    _decorated.Add(standing);
                    _decorating = Time.realtimeSinceStartup - first;
                    MP.Log.Info($"[trial] decorations: {standing}");
                    if (_decorated.Count == 6) _bookDuring = BookLies;
                    if (_decorated.Count == 3) ScreenCapture.CaptureScreenshot(FileName(_role, $"decorations-{parts.Count}.png"));
                }
            }
            yield return null;
        }
    }

    private IEnumerator UpgradeTemple(bool hostBuys)
    {
        bool buys = _host == hostBuys;
        string key = hostBuys ? "temple" : "guest-temple";
        yield return Within(20f, () => FreeInTemple, "Not free before the temple");
        CultUpgradeData.TYPE next = (CultUpgradeData.TYPE)(DataManager.Instance.TempleLevel + 1);
        if (_host) foreach (StructuresData.ItemCost cost in CultUpgradeData.GetCost(next)) Inventory.AddItem(cost.CostItem, cost.CostValue);
        yield return new WaitForSecondsRealtime(1f);
        Mark("ask-" + key);
        yield return new WaitUntil(() => Partner("ask-" + key));
        yield return OpenFromAltar("_cultUpgradeButton", hostBuys);
        UICultUpgradesMenuController menu = null;
        yield return Within(20f, () => (menu = FindObjectOfType<UICultUpgradesMenuController>()) != null && !menu.IsShowing, "The temple menu is not on this screen");
        yield return new WaitForSecondsRealtime(1f);
        if (buys) AccessTools.Method(menu.GetType(), "CultUpgradeMainPurchaseSelected").Invoke(menu, new object[] { next });
        yield return Within(6f, () => menu.CanvasGroup != null && !menu.CanvasGroup.interactable, "The upgrade does not move to the middle");
        yield return new WaitForSecondsRealtime(1.6f);
        yield return HoldAccept(key, buys);
        Faiths.Clear();
        StartCoroutine(ShootFaith(key));
        Coroutine decorations = StartCoroutine(WatchDecorations(() => false));
        yield return LeavesOnce(key, typeof(UICultUpgradesMenuController));
        // The scene, and then the altar opens this menu by itself.
        UICultUpgradesMenuController again = null;
        yield return Within(40f, () => (again = FindObjectOfType<UICultUpgradesMenuController>()) != null && again != menu, "The temple menu does not come back");
        StopCoroutine(decorations);
        string decorated = string.Join(">", _decorated);
        MP.Log.Info($"[trial] {key} decorated in {_decorating:F1}s: {decorated}");
        Mark("decorated-" + key, decorated);
        yield return new WaitUntil(() => Partner("decorated-" + key));
        if (_decorated.Count < 2 || ReadPartner("decorated-" + key) != decorated) throw new System.Exception($"New decorations: {decorated} here, {ReadPartner("decorated-" + key)} there");
        Mark("shaken-" + key, _shaken.ToString("F3", System.Globalization.CultureInfo.InvariantCulture));
        yield return new WaitUntil(() => Partner("shaken-" + key));
        float shakenThere = float.Parse(ReadPartner("shaken-" + key), System.Globalization.CultureInfo.InvariantCulture);
        MP.Log.Info($"[trial] {key} shakes the picture by {_shaken:F3} here and {shakenThere:F3} there");
        float seen = Time.realtimeSinceStartup;
        yield return WatchBar(() => Time.realtimeSinceStartup - seen > 7f);
        string lights = string.Join(">", _bar);
        MP.Log.Info($"[trial] sins: {lights}");
        ScreenCapture.CaptureScreenshot(FileName(_role, key + "-sins.png"));
        Mark("sins-" + key, lights);
        yield return new WaitUntil(() => Partner("sins-" + key));
        if (ReadPartner("sins-" + key) != lights) throw new System.Exception($"The bar of sins: {lights} here, {ReadPartner("sins-" + key)} there");
        if (_bar.Count < 2) throw new System.Exception($"No icon lights up: {lights}");
        yield return SameBook(key + "-during", _bookDuring);
        yield return SameFaith(key);
        if (buys) again.OnCancelButtonInput();
        yield return Leave("the temple", buys);
        yield return SameBook(key + "-after", BookLies);
    }

    private static bool Lit(object item, string name) => AccessTools.Field(item.GetType(), name).GetValue(item) is Component part && part != null && part.gameObject.activeSelf && (!(part is Behaviour one) || one.enabled);

    // The look that is highlighted, not the one the temple has.
    private int OnLook(UICultUpgradesMenuController menu)
    {
        var current = MonoSingleton<UINavigatorNew>.Instance.CurrentSelectable as Component;
        return System.Array.FindIndex(Field<Lamb.UI.Rituals.CultUpgradeItem[]>(menu, "_upgradeShopItems"), item => current != null && item.Button.gameObject == current.gameObject);
    }

    private IEnumerator TempleBorders()
    {
        yield return Within(20f, () => FreeInTemple, "Not free before the borders");
        if (_host) DataManager.Instance.TempleLevel = 3;
        yield return Within(6f, () => DataManager.Instance.TempleLevel == 3, "The temple level does not get here");
        // Nobody has bought this level, and the game would play the scene of it as soon as a look is chosen.
        AccessTools.Field(typeof(TempleDecorationsManager), "LAST_DECORATION_LEVEL").SetValue(TempleDecorationsManager.Instance, 3);
        Mark("ask-borders");
        yield return new WaitUntil(() => Partner("ask-borders"));
        yield return OpenFromAltar("_cultUpgradeButton");
        UICultUpgradesMenuController menu = null;
        yield return Within(20f, () => (menu = FindObjectOfType<UICultUpgradesMenuController>()) != null && !menu.IsShowing, "The temple menu is not on this screen");
        string Borders() => string.Join(",", Field<Lamb.UI.Rituals.CultUpgradeItem[]>(menu, "_upgradeShopItems").Select(item => $"{(item.Locked ? "locked" : "open")}{(Lit(item, "_currentBorder") ? "*" : "")}")) +
            $":{Field<TMPro.TextMeshProUGUI>(menu, "_cultUpgradeItemLevel").text}:on {OnLook(menu)}";
        _sameBefore = null;
        yield return Same("borders", Borders);
        foreach (CultUpgradeData.TYPE border in new[] { (CultUpgradeData.TYPE)101, (CultUpgradeData.TYPE)100 })
        {
            MMButton look = Field<Lamb.UI.Rituals.CultUpgradeItem[]>(menu, "_upgradeShopItems")[(int)border - 100].Button;
            if (_host) MonoSingleton<UINavigatorNew>.Instance.NavigateToNew(look);
            yield return Same("on-" + (int)border, Borders);
            if (OnLook(menu) != (int)border - 100) throw new System.Exception($"Not on {border} but on {OnLook(menu)}");
            Mark("choose-" + (int)border);
            yield return new WaitUntil(() => Partner("choose-" + (int)border));
            if (_host) look.onClick.Invoke();
            float white = 0f;
            UnityEngine.UI.Image flash = Field<UnityEngine.UI.Image>(Field<Lamb.UI.Rituals.CultUpgradeItem>(menu, "_cultUpgradeItem"), "_flashIcon");
            for (float end = Time.realtimeSinceStartup + 1.5f; Time.realtimeSinceStartup < end;)
            {
                if (flash.gameObject.activeInHierarchy) white = Mathf.Max(white, flash.color.a);
                yield return null;
            }
            MP.Log.Info($"[trial] border-{(int)border} lights the icon up: {white:F2}");
            if (white < 0.9f) throw new System.Exception($"The icon does not light up for {border}: {white:F2}");
            yield return Same("border-" + (int)border, Borders);
        }
        if (_host) menu.OnCancelButtonInput();
        yield return Leave("borders", _host);
    }

    // The tree at the shrine belongs to nobody. Both have it open, and one unlocks something the other is about to pay for.
    private IEnumerator TwoTrees()
    {
        yield return Within(20f, () => FreeInTemple, "Not free before the trees");
        if (_host) UpgradeSystem.AbilityPoints = 5;
        yield return Within(6f, () => UpgradeSystem.AbilityPoints == 5, "The points do not get here");
        Mark("ask-trees");
        yield return new WaitUntil(() => Partner("ask-trees"));
        UIUpgradeTreeMenuController tree = MonoSingleton<UIManager>.Instance.ShowUpgradeTree();
        yield return Within(20f, () => !tree.IsShowing, "The tree does not open");
        string Tree() => $"{string.Concat(NodesOf(tree).Select(node => (int)node.State))}:{Field<TMPro.TextMeshProUGUI>(tree, "_pointsText").text}";
        _sameBefore = null;
        yield return Same("trees", Tree);
        UpgradeTreeNode bought = NodesOf(tree).First(node => node.State == UpgradeTreeNode.NodeState.Available);
        if (!_host) AccessTools.Method(typeof(UIUpgradeTreeMenuController), "OnNodeSelected").Invoke(tree, new object[] { bought });
        yield return new WaitForSecondsRealtime(1.5f);
        if (_host) AccessTools.Method(typeof(UIUpgradeTreeMenuController), "PerformUnlock").Invoke(tree, new object[] { bought });
        yield return new WaitForSecondsRealtime(4f);
        yield return Same("trees-" + bought.Upgrade, Tree);
        if (FindObjectOfType<UIUpgradeUnlockOverlayController>() != null) throw new System.Exception("Still asks to pay for what the partner has unlocked");
        if (UpgradeSystem.AbilityPoints != 4) throw new System.Exception($"{UpgradeSystem.AbilityPoints} points are left of 5");
        tree.OnCancelButtonInput();
        yield return Leave("trees", false);
    }

    private static bool _cancelling;
    private static void PressCancel(ref bool __result) => __result |= _cancelling;

    // Only the Lamb has fleeces. The Goat sees the card, each look, and the Lamb wearing it.
    private IEnumerator Customise()
    {
        yield return Within(20f, () => FreeInTemple, "Not free before the fleece");
        yield return new WaitForSecondsRealtime(1f);
        Mark("ask-fleece");
        yield return new WaitUntil(() => Partner("ask-fleece"));
        if (_host)
        {
            Interaction_TempleAltar.Instance.OnInteract(Local.state);
            UIAltarMenuController altar = null;
            yield return Within(20f, () => (altar = FindObjectOfType<UIAltarMenuController>()) != null && !altar.IsShowing && !altar.IsHiding, "No altar menu before the fleece");
            yield return new WaitForSecondsRealtime(0.5f);
            Field<MMButton>(altar, "_playerUpgradesButton").onClick.Invoke();
        }
        UIPlayerUpgradesMenuController menu = null;
        yield return Within(20f, () => (menu = FindObjectOfType<UIPlayerUpgradesMenuController>()) != null, "The crown menu is not on this screen");
        // The first time, the game has a new fleece to show.
        string news = Field<bool>(menu, "_showingFleeces") ? string.Join(",", Field<PlayerFleeceManager.FleeceType[]>(menu, "_showFleeces")) : "nothing";
        yield return new WaitForSecondsRealtime(2.2f);
        ScreenCapture.CaptureScreenshot(FileName(_role, "news.png"));
        MP.Log.Info($"[trial] new in the crown menu: {news}");
        Mark("news", news);
        yield return new WaitUntil(() => Partner("news"));
        if (ReadPartner("news") != news) throw new System.Exception($"New in the crown menu: {news} here, {ReadPartner("news")} there");
        yield return Within(20f, () => !menu.IsShowing, "The crown menu does not finish opening");
        yield return new WaitForSecondsRealtime(0.5f);
        string Shelf() => string.Join(",", Field<FleeceItemBuyable[]>(menu, "_fleeceItems").Select(item => $"{(item.Unlocked ? "own" : "no")}{(Lit(item, "_outline") ? "*" : "")}")) + ":" +
            string.Join(",", Field<CrownAbilityItemBuyable[]>(menu, "_upgradeShopItems").Select(item => Field<bool>(item, "_unlocked") ? "own" : "no")) + $":{Field<TMPro.TextMeshProUGUI>(menu, "_fleeceCount").text}";
        _sameBefore = null;
        yield return Same("shelf", Shelf);
        foreach (int put in new[] { 2, 0 })
        {
            if (_host)
            {
                MonoSingleton<UINavigatorNew>.Instance.NavigateToNew(Field<FleeceItemBuyable[]>(menu, "_fleeceItems").First(one => one.Fleece == put).GetComponentInChildren<MMButton>());
                yield return new WaitForSecondsRealtime(0.5f);
                AccessTools.Method(menu.GetType(), "FleeceItemSelected").Invoke(menu, new object[] { put });
            }
            yield return Same("shelf-" + put, () => $"{Shelf()}:{Fleece(_host ? Local : Remote)}");
        }
        if (_host) DataManager.Instance.UnlockedFleeces.Add(4);
        yield return Same("shelf-new", Shelf);
        // The wheel of the mouse moves the page and leaves the selection where it is.
        float Scrolled() => Field<MMScrollRect>(menu, "_scrollRect").verticalNormalizedPosition;
        foreach (float to in new[] { 0f, 1f, 0.5f })
        {
            if (_host) Field<MMScrollRect>(menu, "_scrollRect").verticalNormalizedPosition = to;
            yield return new WaitForSecondsRealtime(1.5f);
            MP.Log.Info($"[trial] scrolled to {Scrolled():F2} of {to:F2}");
            if (Mathf.Abs(Scrolled() - to) > 0.02f) throw new System.Exception($"The page is at {Scrolled():F2} and not at {to:F2}");
            Mark("scrolled" + to);
            yield return new WaitUntil(() => Partner("scrolled" + to));
        }
        src.UI.InfoCards.FleeceInfoCard Card() => Field<src.UI.InfoCards.FleeceInfoCardController>(menu, "_fleeceInfoCardController").CurrentCard;
        string Look() => $"{Card()?.originalFleeceCache}:{Card()?.fleeceCache}:{Fleece(_host ? Local : Remote)}";
        if (_host)
        {
            MonoSingleton<UINavigatorNew>.Instance.NavigateToNew(Field<FleeceItemBuyable[]>(menu, "_fleeceItems").First(one => one.Fleece == DataManager.Instance.PlayerFleece).GetComponentInChildren<MMButton>());
            yield return new WaitForSecondsRealtime(1.5f);
            menu.StartCoroutine((IEnumerator)AccessTools.Method(menu.GetType(), "FocusCardFleece").Invoke(menu, new object[] { Card().RectTransform, Card()._redOutline, null }));
        }
        yield return Within(6f, () => menu.CanvasGroup != null && !menu.CanvasGroup.interactable, "The fleece does not move to the middle");
        yield return new WaitForSecondsRealtime(1.8f);
        string before = Look();
        Mark("lookBegin");
        yield return new WaitUntil(() => Partner("lookBegin"));
        for (int step = 0; step < 2; step++)
        {
            if (_host) Card().NextFleece();
            yield return new WaitForSecondsRealtime(1f);
            MP.Log.Info($"[trial] fleece look {step}: {Look()}, before {before}");
            Mark("look" + step, Look());
            yield return new WaitUntil(() => Partner("look" + step));
            if (ReadPartner("look" + step) != Look()) throw new System.Exception($"Fleece look {step}: {Look()} here, {ReadPartner("look" + step)} there");
            if (Look() == before) throw new System.Exception($"The fleece did not change: {before}");
            before = Look();
            Mark("looked" + step);
            yield return new WaitUntil(() => Partner("looked" + step));
        }
        ScreenCapture.CaptureScreenshot(FileName(_role, "fleece.png"));
        yield return new WaitForSecondsRealtime(0.5f);
        Mark("fleeceSeen");
        yield return new WaitUntil(() => Partner("fleeceSeen"));
        if (_host)
        {
            MonoSingleton<UINavigatorNew>.Instance.LockInput = _cancelling = true;
            yield return new WaitForEndOfFrame();
            yield return null;
            MonoSingleton<UINavigatorNew>.Instance.LockInput = _cancelling = false;
        }
        yield return Within(5f, () => menu != null && menu.CanvasGroup.interactable, "The fleece does not go back");
        yield return new WaitForSecondsRealtime(0.5f);
        if (menu == null || menu.IsHiding) throw new System.Exception("Putting the fleece back closed the menu");
        if (MonoSingleton<UINavigatorNew>.Instance.LockInput) throw new System.Exception("Menus stay locked after the fleece");
        Mark("fleeceBack");
        yield return new WaitUntil(() => Partner("fleeceBack"));
        if (_host) menu.OnCancelButtonInput();
        yield return Leave("fleece", _host);
        Mark("fleeceDone", $"{DataManager.Instance.PlayerFleece}:{DataManager.Instance.PlayerVisualFleece}:{Fleece(_host ? Local : Remote)}");
        yield return new WaitUntil(() => Partner("fleeceDone"));
        if (ReadPartner("fleeceDone") != $"{DataManager.Instance.PlayerFleece}:{DataManager.Instance.PlayerVisualFleece}:{Fleece(_host ? Local : Remote)}")
            throw new System.Exception("The Lamb wears something else on the other screen");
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
    // With the action button, as somebody with a mouse does. The lines that rush in belong to it for both.
    private IEnumerator HoldAccept(string key, bool opens)
    {
        _sawHold = 0f;
        ParticleSystem lines = null;
        bool window = false;
        int most = 0;
        Mark("hold-" + key);
        yield return new WaitUntil(() => Partner("hold-" + key));
        _pressing = opens;
        yield return new WaitForSecondsRealtime(1.2f);
        ScreenCapture.CaptureScreenshot(FileName(_role, $"hold-{key}.png"));
        for (float end = Time.realtimeSinceStartup + 3.5f; Time.realtimeSinceStartup < end;)
        {
            var overlay = lines == null ? FindObjectOfType<UIUpgradeUnlockOverlayControllerBase>() : null;
            if (overlay != null)
            {
                window = true;
                lines = (ParticleSystem)AccessTools.Field(typeof(UIUpgradeUnlockOverlayControllerBase), "_particleSystem").GetValue(overlay);
            }
            if (lines != null) most = Mathf.Max(most, lines.particleCount);
            yield return null;
        }
        _pressing = false;
        MP.Log.Info($"[trial] {key} held: {_sawHold:F2}, {(window ? $"at most {most} lines" : "no window")}, opens {opens}");
        if (key.EndsWith(nameof(UIUpgradePlayerTreeMenuController)) && !window) throw new System.Exception($"No window for {key}");
        if (window && most == 0) throw new System.Exception($"No lines rush in while {key} is held, opens {opens}");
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
        yield return LeavesOnce(key, typeof(UIPlayerUpgradesMenuController));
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
        Closings.Clear();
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
        yield return SameBook(key, BookLies);
        if (kind == typeof(UIUpgradePlayerTreeMenuController)) yield return SameFaith(key);
        Faiths.Clear();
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
        // The host has a menu of its own open for a moment while it performs for the guest, which nobody gets to see.
        string fading = string.Join(",", Closings.Where(one => one.EndsWith("fades")).Select(one => one.Split(' ')[0]).Where(one => one != nameof(UIAltarMenuController)).Distinct().OrderBy(one => one));
        Mark("closings-" + key, fading);
        yield return new WaitUntil(() => Partner("closings-" + key));
        MP.Log.Info($"[trial] {key} fading here: {fading}; there: {ReadPartner("closings-" + key)}");
        if (ReadPartner("closings-" + key) != fading) throw new System.Exception($"{key}: {fading} fade here, {ReadPartner("closings-" + key)} there");
        Mark("done-" + key, string.Join(",", DataManager.Instance.UnlockedUpgrades.OrderBy(u => (int)u)));
        yield return new WaitUntil(() => Partner("done-" + key));
        if (ReadPartner("done-" + key) != string.Join(",", DataManager.Instance.UnlockedUpgrades.OrderBy(u => (int)u))) throw new System.Exception($"Different upgrades after {key}");
        if (kind == typeof(UIUpgradePlayerTreeMenuController) && opens && more != 1) throw new System.Exception($"{more} upgrades came out of {key}");
    }
}
