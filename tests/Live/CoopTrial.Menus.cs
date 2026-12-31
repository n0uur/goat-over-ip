using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using GoatOverIP.Core.Session;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using Lamb.UI;
using Lamb.UI.MainMenu;
using Lamb.UI.PauseMenu;
using MMTools;
using src.UI;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using MP = GoatOverIP.Plugin.Plugin;

// GOIP_COOP_ONLY=menu: hosts, joins and leaves through the game's menus, by pressing their buttons.
public sealed partial class CoopTrial
{
    private static string Tree(Transform root, int depth = 0)
    {
        var text = new StringBuilder();
        text.Append(' ', depth * 2).Append(root.name).Append(root.gameObject.activeSelf ? "" : " [off]").Append(" {")
            .Append(string.Join(",", root.GetComponents<Component>().Where(c => c != null).Select(c => c.GetType().Name))).Append('}');
        if (root is RectTransform rect) text.Append($" at {rect.anchoredPosition.x:F0},{rect.anchoredPosition.y:F0} size {rect.rect.width:F0}x{rect.rect.height:F0}");
        TMP_Text label = root.GetComponent<TMP_Text>();
        if (label != null) text.Append($" '{label.text}' {label.fontSize}");
        Selectable select = root.GetComponent<Selectable>();
        if (select != null) text.Append($" nav={select.navigation.mode}");
        text.AppendLine();
        if (depth < 9) foreach (Transform child in root) text.Append(Tree(child, depth + 1));
        return text.ToString();
    }

    private IEnumerator MenuPicture(string name)
    {
        yield return new WaitForSecondsRealtime(1.2f);
        MP.Log.Info($"[trial] {name}: open={MP.Runtime.Menu.IsOpen} [{MP.Runtime.Menu.Labels}] active menus: {string.Join(", ", UIMenuBase.ActiveMenus.Select(m => m == null ? "DEAD" : m.name))}");
        ScreenCapture.CaptureScreenshot(FileName(_role, "menu-" + name + ".png"));
        yield return new WaitForSecondsRealtime(0.4f);
        if (UIMenuBase.ActiveMenus.Any(m => m == null)) throw new Exception("A menu that is gone still counts as open");
    }

    private static void Press(string label)
    {
        MMButton button = UnityEngine.Object.FindObjectsOfType<MMButton>().FirstOrDefault(b => b.IsInteractable() && b.GetComponentInChildren<TMP_Text>()?.text == label);
        if (button == null) throw new Exception($"No button '{label}'");
        button.TryPerformConfirmAction();
    }

    // Keyboard and controller go through the list one by one.
    private static void WalkList()
    {
        Selectable at = MonoSingleton<src.UINavigator.UINavigatorNew>.Instance.CurrentSelectable?.Selectable;
        var way = new List<string>();
        for (; at != null && way.Count < 12; at = at.FindSelectableOnDown()) way.Add(at.GetComponentInChildren<TMP_Text>()?.text);
        MP.Log.Info($"[trial] down the list: {string.Join(" > ", way)}");
        // What cannot be used is skipped.
        string wanted = string.Join("|", MP.Runtime.Menu.Labels.Split('|').Where(label => !label.Contains("Gamepad"))) + "|Back";
        if (string.Join("|", way) != wanted) throw new Exception($"Expected {wanted}");
    }

    private IEnumerator OpenFromPause()
    {
        MonoSingleton<UIManager>.Instance.ShowPauseMenu(Local);
        yield return new WaitForSecondsRealtime(1.2f);
        Press("Online Co-Op");
        yield return new WaitUntil(() => MP.Runtime.Menu.IsOpen);
    }

    private static bool _mashing;
    private static void MashInteract(PlayerFarming playerFarming, ref bool __result)
    {
        if (_mashing && playerFarming == Local) __result = true;
    }

    private static void MashWalk(PlayerFarming playerFarming, ref float __result)
    {
        if (_mashing && playerFarming == Local) __result = 1f;
    }

    // Clicks and keys meant for a menu must not reach the world behind it, and the world must go on for the partner.
    private IEnumerator MashInMenu()
    {
        var harmony = new Harmony("com.n0uur.goatoverip.trial.mash");
        foreach (string name in new[] { "GetInteractButtonDown", "GetHorizontalAxis" })
            harmony.Patch(AccessTools.Method(typeof(RewiredGameplayInputSource), name), postfix: new HarmonyMethod(typeof(CoopTrial), name == "GetHorizontalAxis" ? nameof(MashWalk) : nameof(MashInteract)));
        // The player stands on the circle everybody arrives on, which opens the travel map.
        yield return new WaitUntil(() => Local.interactor.CurrentInteraction != null);
        MonoSingleton<UIManager>.Instance.ShowPlayerUpgradeTree();
        yield return new WaitForSecondsRealtime(1.5f);
        Vector3 place = Local.transform.position;
        string before = string.Join(", ", UIMenuBase.ActiveMenus.Select(m => m.name));
        _mashing = true;
        yield return new WaitForSecondsRealtime(1.5f);
        _mashing = false;
        string after = string.Join(", ", UIMenuBase.ActiveMenus.Select(m => m.name));
        float moved = Vector3.Distance(place, Local.transform.position);
        MP.Log.Info($"[trial] mashed in a menu: before [{before}] after [{after}] moved {moved:F2}, time {Time.timeScale}, near {Local.interactor.CurrentInteraction?.GetType().Name}, state {Local.state.CURRENT_STATE}");
        yield return MenuPicture("mashed");
        if (before != after) throw new Exception("A press in a menu opened another one");
        if (moved > 0.05f) throw new Exception("The player walked behind the menu");
        if (Time.timeScale == 0f) throw new Exception("The world stopped for the partner");
        foreach (UIMenuBase menu in UIMenuBase.ActiveMenus.ToList()) menu.Hide(true);
        yield return new WaitForSecondsRealtime(1f);
        // Afterwards everything works again.
        place = Local.transform.position;
        Local.state.CURRENT_STATE = StateMachine.State.Idle;
        _mashing = true;
        yield return new WaitForSecondsRealtime(0.6f);
        _mashing = false;
        moved = Vector3.Distance(place, Local.transform.position);
        MP.Log.Info($"[trial] mashed without a menu: moved {moved:F2}, menus {UIMenuBase.ActiveMenus.Count}, state {Local.state.CURRENT_STATE}");
        if (moved < 0.05f && UIMenuBase.ActiveMenus.Count == 0 && Local.state.CURRENT_STATE == StateMachine.State.Idle) throw new Exception("The controls stayed off");
        harmony.UnpatchSelf();
    }

    private IEnumerator Menus()
    {
        SessionState session = MP.Runtime.Session;
        AccessTools.Field(typeof(MultiplayerRuntime), "_autoActionDone").SetValue(MP.Runtime, true);
        AccessTools.Field(typeof(MultiplayerRuntime), "_lastClientRetryTime").SetValue(MP.Runtime, float.MaxValue);
        if (_host)
        {
            yield return new WaitUntil(() => PlayerFarming.Location == FollowerLocation.Base && PlayerFarming.Instance != null && !MMTransition.IsPlaying);
            UIDifficultySelectorOverlayController ask = null;
            yield return new WaitUntil(() => (ask = FindObjectOfType<UIDifficultySelectorOverlayController>()) != null);
            yield return new WaitForSecondsRealtime(1.5f);
            AccessTools.Method(ask.GetType(), "SelectDifficulty").Invoke(ask, new object[] { 1 });
            yield return new WaitUntil(() => FindObjectOfType<UIDifficultySelectorOverlayController>() == null && !LetterBox.IsPlaying);
            yield return new WaitForSecondsRealtime(2f);
            yield return OpenFromPause();
            yield return MenuPicture("offline");
            WalkList();
            Press("Host by IP");
            yield return new WaitUntil(() => session.IsHost);
            yield return MenuPicture("hosting");
            Mark("hosting");
            yield return new WaitUntil(() => session.HasRemotePlayers && session.Phase == ConnectionPhase.InGame);
            yield return MenuPicture("together");
            if (!MP.Runtime.Menu.Labels.Contains("Disconnect")) throw new Exception("The page did not notice the partner");
            UIManager.GetActiveMenu<UIMenuConfirmationWindow>().Hide(true);
            UIManager.GetActiveMenu<UIPauseMenuController>().Hide(true);
            yield return new WaitUntil(() => MP.Runtime.Arrival.Over && Local.state.CURRENT_STATE == StateMachine.State.Idle);
            yield return MashInMenu();
            Mark("closed");
            yield return new WaitUntil(() => Partner("left"));
            yield return new WaitUntil(() => !session.HasRemotePlayers);
            if (!session.IsHost) throw new Exception("The host stopped hosting");
            Mark("pass");
            yield break;
        }

        // The trial has no reference to the library this is in.
        Traverse sessions = Traverse.Create(AccessTools.TypeByName("Unify.SessionManager") ?? AccessTools.TypeByName("SessionManager"));
        yield return new WaitUntil(() => UIMainMenuController.Instance != null && !MMTransition.IsPlaying && sessions.Field("instance").GetValue() != null);
        yield return new WaitForSecondsRealtime(1f);
        src.Managers.PersistenceManager.PersistentData.PlayedTrailerIndex = 1;
        // Stands in for "press any button".
        Traverse.Create(sessions.Field("instance").GetValue()).Property("HasStarted").SetValue(true);
        MainMenu main = UIMainMenuController.Instance.MainMenu;
        for (float end = Time.realtimeSinceStartup + 25f; !(main.gameObject.activeInHierarchy && main.PlayButton.IsInteractable());)
        {
            if (Time.realtimeSinceStartup > end) throw new Exception("The main menu never opened\n" + Tree(UIMainMenuController.Instance.transform));
            yield return null;
        }
        yield return new WaitForSecondsRealtime(3f);
        MP.Log.Info("[trial] main menu\n" + Tree(main.transform));
        yield return MenuPicture("main");
        main.GetComponentsInChildren<Button>().First(b => b.name == "Play Online").onClick.Invoke();
        yield return new WaitUntil(() => MP.Runtime.Menu.IsOpen);
        yield return MenuPicture("play-online");
        WalkList();
        yield return new WaitUntil(() => Partner("hosting"));
        Press("Join by IP");
        UICultNameMenuController typing = null;
        yield return new WaitUntil(() => (typing = FindObjectOfType<UICultNameMenuController>()) != null);
        var input = (MMInputField)AccessTools.Field(typeof(UICultNameMenuController), "_nameInputField").GetValue(typing);
        input.text = "not an address";
        yield return MenuPicture("typing");
        Press("Accept");
        yield return new WaitUntil(() => typing == null);
        yield return MenuPicture("refused");
        if (session.IsActive) throw new Exception("Joined nonsense");
        Press("Join by IP");
        yield return new WaitUntil(() => (typing = FindObjectOfType<UICultNameMenuController>()) != null);
        yield return new WaitForSecondsRealtime(1.2f);
        ((MMInputField)AccessTools.Field(typeof(UICultNameMenuController), "_nameInputField").GetValue(typing)).text = $"127.0.0.1:{MP.Options.AutoPort}";
        Press("Accept");
        yield return new WaitForEndOfFrame();
        yield return new WaitForEndOfFrame();
        ScreenCapture.CaptureScreenshot(FileName(_role, "menu-connecting.png"));
        yield return new WaitUntil(() => session.Phase == ConnectionPhase.InGame && session.HasRemotePlayers && Local != null && Remote != null && !MMTransition.IsPlaying);
        yield return new WaitUntil(() => Partner("closed") && MP.Runtime.Arrival.Over);
        yield return new WaitForSecondsRealtime(1f);
        yield return MenuPicture("joined");
        if (MP.Runtime.Menu.IsOpen || UIMenuBase.ActiveMenus.Count > 0) throw new Exception("A menu stayed open");
        yield return OpenFromPause();
        yield return MenuPicture("guest");
        WalkList();
        if (Remote == null || !session.HasRemotePlayers) throw new Exception("The button removed the partner");
        Press("Disconnect");
        yield return MenuPicture("sure");
        string Saves() => string.Join(", ", new System.IO.DirectoryInfo(System.IO.Path.Combine(Application.persistentDataPath, "saves")).GetFiles()
            .Where(f => !f.Name.StartsWith("settings") && !f.Name.StartsWith("persistence")).OrderBy(f => f.Name).Select(f => $"{f.Name}:{f.Length}:{f.LastWriteTimeUtc.Ticks}"));
        string saves = Saves();
        Press("Accept");
        yield return new WaitUntil(() => !session.IsActive);
        for (float end = Time.realtimeSinceStartup + 30f; UnityEngine.SceneManagement.SceneManager.GetActiveScene().name != "Main Menu" || UIMainMenuController.Instance == null || !UIMainMenuController.Instance.MainMenu.PlayButton.IsInteractable();)
        {
            if (Time.realtimeSinceStartup > end) throw new Exception("The guest never got back to the main menu");
            yield return null;
        }
        yield return MenuPicture("left");
        MP.Log.Info($"[trial] saves after leaving: [{Saves()}]");
        if (Saves() != saves) throw new Exception($"Something was saved: {saves} became {Saves()}");
        if (UIMenuBase.ActiveMenus.Count != 1) throw new Exception("A menu of the cult stayed open");
        Mark("left");
        Mark("pass");
    }
}
