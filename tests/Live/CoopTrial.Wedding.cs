using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Lamb.UI;
using Lamb.UI.BuildMenu;
using Lamb.UI.FollowerSelect;
using Lamb.UI.Rituals;
using src.Extensions;
using src.UINavigator;
using UnityEngine;
using MP = GoatOverIP.Plugin.Plugin;

// GOIP_COOP_ONLY=wedding: what the first gifts at the shrine of Woolhaven give. The owner uses it, the guest without it looks on.
public sealed partial class CoopTrial
{
    private const UpgradeSystem.Type Wedding = UpgradeSystem.Type.Ritual_FollowerWedding;

    private static void GiveShrineGifts(DataManager cult)
    {
        cult.YngyaOffering = 3;
        if (!cult.UnlockedUpgrades.Contains(Wedding)) cult.UnlockedUpgrades.Add(Wedding);
        foreach (StructureBrain.TYPES type in Interaction_DLCShrine.Decorations) if (!cult.UnlockedStructures.Contains(type)) cult.UnlockedStructures.Add(type);
    }

    private static bool OffersWedding(UIRitualsMenuController menu) =>
        menu.GetComponentsInChildren<RitualItem>(false).Any(item => item.RitualType == Wedding);

    private static string Couples() => string.Join(",", DataManager.Instance.Followers.OrderBy(info => info.ID).Select(info => $"{info.ID}+{info.SpouseFollowerID}"));

    private IEnumerator OpenRituals(string key, bool opens, Action<UIRitualsMenuController> opened)
    {
        yield return Within(20f, () => FreeInTemple, $"Not free before {key}");
        yield return new WaitForSecondsRealtime(1f);
        yield return Both("ask-" + key);
        if (opens)
        {
            Interaction_TempleAltar.Instance.OnInteract(Local.state);
            Lamb.UI.AltarMenu.UIAltarMenuController altar = null;
            yield return Within(20f, () => (altar = FindObjectOfType<Lamb.UI.AltarMenu.UIAltarMenuController>()) != null && !altar.IsShowing && !altar.IsHiding, $"No altar menu for {key}");
            yield return new WaitForSecondsRealtime(0.5f);
            Field<MMButton>(altar, "_ritualsButton").onClick.Invoke();
        }
        UIRitualsMenuController menu = null;
        yield return Within(20f, () => (menu = FindObjectOfType<UIRitualsMenuController>()) != null && !menu.IsShowing && !menu.IsHiding, $"{key}: no list of rituals here");
        yield return new WaitForSecondsRealtime(0.8f);
        opened(menu);
    }

    private IEnumerator Weddings()
    {
        if (DataManager.Instance.MAJOR_DLC || !Aside) throw new Exception("Woolhaven is not closed");
        if (_host) DataManager.Instance.NextRitualFree = true;
        yield return new WaitForSecondsRealtime(2f);
        string before = Couples();

        // The guest's own list has no wedding, and asking for one anyway is refused.
        UIRitualsMenuController menu = null;
        yield return OpenRituals("guest-list", !_host, found => menu = found);
        MP.Log.Info($"[trial] the guest's list offers a wedding here: {OffersWedding(menu)}");
        Shot("guest-list");
        if (OffersWedding(menu)) throw new Exception("The guest is offered a wedding");
        yield return new WaitForSecondsRealtime(0.5f);
        yield return Both("guest-list-seen");
        if (!_host) AccessTools.Method(menu.GetType(), "RitualItemSelected").Invoke(menu, new object[] { Wedding });
        yield return Leave("guest-list", !_host);
        yield return new WaitForSecondsRealtime(2f);
        if (FindObjectOfType<RitualFollowerWedding>() != null || Couples() != before) throw new Exception("The guest got a wedding");
        yield return Both("refusedWedding");

        // The host's list has it on both screens.
        yield return OpenRituals("host-list", _host, found => menu = found);
        if (_host) MonoSingleton<UINavigatorNew>.Instance.NavigateToNew(menu.GetComponentsInChildren<RitualItem>(false).First(item => item.RitualType == Wedding).Button);
        yield return new WaitForSecondsRealtime(1.5f);
        var current = MonoSingleton<UINavigatorNew>.Instance.CurrentSelectable as Component;
        string chosen = current == null ? "nothing" : current.GetComponentInParent<RitualItem>()?.RitualType.ToString() ?? current.name;
        MP.Log.Info($"[trial] the host's list offers a wedding here: {OffersWedding(menu)}, selected {chosen}");
        Shot("host-list");
        if (!OffersWedding(menu) || chosen != Wedding.ToString()) throw new Exception($"The host's wedding is not shown here, but {chosen}");
        yield return new WaitForSecondsRealtime(0.5f);
        yield return Both("host-list-seen");
        if (_host) AccessTools.Method(menu.GetType(), "RitualItemSelected").Invoke(menu, new object[] { Wedding });

        // Two are chosen, one after the other.
        var couple = new List<int>();
        int firstMenu = 0;
        for (int i = 0; i < 2; i++)
        {
            UIFollowerSelectMenuController pick = null;
            yield return Within(60f, () => (pick = FindObjectOfType<UIFollowerSelectMenuController>()) != null && pick.GetInstanceID() != firstMenu && !pick.IsShowing && !pick.IsHiding, $"No choice {i} for the wedding");
            firstMenu = pick.GetInstanceID();
            yield return new WaitForSecondsRealtime(1f);
            FollowerInformationBox box = null;
            if (_host)
            {
                box = pick.FollowerInfoBoxes.First(one => !couple.Contains(one.FollowerInfo.ID) &&
                    pick.FollowerSelectEntries.Any(entry => entry.FollowerInfo.ID == one.FollowerInfo.ID && entry.AvailabilityStatus == FollowerSelectEntry.Status.Available));
                MonoSingleton<UINavigatorNew>.Instance.NavigateToNew(box.Button);
                couple.Add(box.FollowerInfo.ID);
            }
            yield return new WaitForSecondsRealtime(1.5f);
            string shown = Shown(pick);
            MP.Log.Info($"[trial] choice {i}: {shown}");
            Shot("pick" + i);
            yield return Both("pick" + i, shown);
            if (ReadPartner("pick" + i) != shown) throw new Exception($"Choice {i}: {shown} here, {ReadPartner("pick" + i)} there");
            if (_host) AccessTools.Method(typeof(UIFollowerSelectMenuController), "FollowerSelected").Invoke(pick, new object[] { box.FollowerInfo });
        }
        if (_host) Mark("couple", string.Join(",", couple));
        yield return new WaitUntil(() => _host || Partner("couple"));
        if (!_host) couple = ReadPartner("couple").Split(',').Select(int.Parse).ToList();

        // Every movement of the two, until both are free again.
        var moves = couple.ToDictionary(id => id, id => new List<string>());
        float kissApart = -1f, kissOff = -1f, kissSince = 0f;
        string kissing = "";
        bool pictured = false;
        float started = Time.realtimeSinceStartup;
        for (float free = 0f; free < 1.5f; free = FreeInTemple ? free + Time.unscaledDeltaTime : 0f)
        {
            if (Time.realtimeSinceStartup > started + 90f) throw new Exception($"The wedding does not end: {Local.state.CURRENT_STATE} sequence={MP.Runtime.NativeSequencePlaying} time={Time.timeScale}");
            var bodies = couple.Select(FollowerManager.FindFollowerByID).ToList();
            if (bodies.All(body => body != null && body.gameObject.activeInHierarchy))
            {
                for (int i = 0; i < 2; i++)
                {
                    string move = bodies[i].Spine.AnimationState?.GetCurrent(1)?.Animation?.Name;
                    List<string> seen = moves[couple[i]];
                    if (move != null && (seen.Count == 0 || seen[seen.Count - 1] != move)) seen.Add(move);
                }
                // They may still be walking the last step when it begins.
                bool kiss = moves.Values.All(seen => seen.LastOrDefault() == "kiss");
                if (kiss) kissSince += Time.unscaledDeltaTime;
                if (kiss)
                {
                    kissApart = Vector2.Distance(bodies[0].transform.position, bodies[1].transform.position);
                    kissing += $" {kissSince:F2}s:{kissApart:F2}";
                    kissOff = Vector2.Distance((bodies[0].transform.position + bodies[1].transform.position) / 2f, Interaction_TempleAltar.Instance.PortalEffect.transform.position);
                }
                if (kiss && !pictured && kissSince > 0.4f)
                {
                    pictured = true;
                    Shot("kiss");
                }
            }
            var altar = _host ? FindObjectOfType<Lamb.UI.AltarMenu.UIAltarMenuController>() : null;
            if (altar != null && !altar.IsShowing && !altar.IsHiding) altar.OnCancelButtonInput();
            yield return null;
        }
        MP.Log.Info($"[trial] apart during the kiss:{kissing}");
        MP.Log.Info($"[trial] wedding: {kissApart:F2} apart, {kissOff:F2} from the middle, after {Time.realtimeSinceStartup - started:F1} s; " +
            string.Join(" | ", moves.Select(one => $"{one.Key}: {string.Join(">", one.Value)}")));
        foreach (KeyValuePair<int, List<string>> one in moves)
            foreach (string move in new[] { "Reactions/react-bow", "kiss" })
                if (!one.Value.Contains(move)) throw new Exception($"{one.Key} never does {move} here: {string.Join(">", one.Value)}");
        if (moves.Values.Count(seen => seen.Any(move => move.StartsWith("Egg/mating-pose") || move == "tantrum")) != 2) throw new Exception("They do not react to it here");
        if (!pictured || kissApart > 1.5f || kissOff > 1f) throw new Exception($"They kiss {kissApart:F2} apart, {kissOff:F2} from the middle");
        yield return new WaitForSecondsRealtime(3f);
        string married = Couples();
        yield return Both("married", married);
        MP.Log.Info($"[trial] couples: {married}");
        if (married != ReadPartner("married")) throw new Exception($"Married {married} here, {ReadPartner("married")} there");
        if (!married.Contains($"{couple[0]}+{couple[1]}") || !married.Contains($"{couple[1]}+{couple[0]}")) throw new Exception($"Nobody is married: {married}");
        if (MonoSingleton<UINavigatorNew>.Instance.LockInput || MonoSingleton<UINavigatorNew>.Instance.LockNavigation) throw new Exception("Menus stay locked after the wedding");
    }

    // The owner builds them, the guest sees them but has none in the menu.
    private IEnumerator WoolhavenDecorations()
    {
        List<StructureBrain.TYPES> gifts = Interaction_DLCShrine.Decorations;
        yield return Within(20f, () => UIMenuBase.ActiveMenus.Count == 0 && !MP.Runtime.NativeSequencePlaying && !MMTools.MMTransition.IsPlaying, "Not free before the build menu");
        UIBuildMenuController build = MonoSingleton<UIManager>.Instance.BuildMenuTemplate.Instantiate();
        build.Show();
        yield return new WaitForSecondsRealtime(2f);
        AestheticCategory page = build.GetComponentsInChildren<AestheticCategory>(true).First();
        page.Show(true);
        yield return new WaitForSecondsRealtime(1.5f);
        int offered = page.GetComponentsInChildren<BuildMenuItem>(true).Count(item => gifts.Contains(item.Structure) && !item.Locked);
        bool header = Field<GameObject>(page, "_majorDlcWoolhavenHeader").activeSelf || Field<GameObject>(page, "_majorDlcHeader").activeSelf;
        MP.Log.Info($"[trial] build menu: {offered} of {gifts.Count} decorations of Woolhaven, heading {header}");
        Shot("build");
        yield return new WaitForSecondsRealtime(0.5f);
        build.Hide(true);
        if (offered != (_host ? gifts.Count : 0) || header != _host) throw new Exception($"The build menu offers {offered} of its decorations, heading {header}");
        if (gifts.Any(type => !DataManager.Instance.UnlockedStructures.Contains(type))) throw new Exception("An unlock was lost");
        yield return Both("menusSeen");

        StructureBrain.TYPES lamp = StructureBrain.TYPES.DECORATION_DLC_WOOLHAVEN_STREETLAMP;
        if (_host) StructureManager.BuildStructure(FollowerLocation.Base, StructuresData.GetInfoByType(lamp, 0), Local.transform.position + new Vector3(2f, 0f), new Vector2Int(1, 1));
        yield return Within(20f, () => Structure.Structures.Any(one => one != null && one.Type == lamp && one.GetComponentInChildren<Renderer>() != null), "The host's lamp is not here");
        yield return new WaitForSecondsRealtime(1.5f);
        Shot("lamp");
        yield return new WaitForSecondsRealtime(0.5f);
        yield return Both("lampSeen");
    }
}
