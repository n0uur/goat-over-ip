using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Lamb.UI;
using Lamb.UI.BuildMenu;
using Lamb.UI.Rituals;
using src.Extensions;
using UnityEngine;
using MP = GoatOverIP.Plugin.Plugin;

// What the first gifts at the shrine of Woolhaven gave: nobody can use it together with somebody who does not own it, but what came of it stays.
public sealed partial class CoopTrial
{
    private const UpgradeSystem.Type Wedding = UpgradeSystem.Type.Ritual_FollowerWedding;
    private const StructureBrain.TYPES Lamp = StructureBrain.TYPES.DECORATION_DLC_WOOLHAVEN_STREETLAMP;

    // Before the guest comes: all but the last gift, a married couple and a lamp.
    private IEnumerator UseShrineGifts()
    {
        DataManager cult = DataManager.Instance;
        cult.YngyaOffering = 3;
        if (!cult.UnlockedUpgrades.Contains(Wedding)) cult.UnlockedUpgrades.Add(Wedding);
        foreach (StructureBrain.TYPES type in Interaction_DLCShrine.Decorations) if (!cult.UnlockedStructures.Contains(type)) cult.UnlockedStructures.Add(type);
        Vector3 place = PlayerFarming.Instance.transform.position;
        for (int i = 0; i < 2; i++) FollowerManager.CreateNewFollower(FollowerInfo.NewCharacter(FollowerLocation.Base), place + new Vector3(i * 2f - 1f, -3f));
        yield return new WaitForSecondsRealtime(1f);
        FollowerInfo one = cult.Followers[cult.Followers.Count - 2], other = cult.Followers[cult.Followers.Count - 1];
        one.SpouseFollowerID = other.ID;
        other.SpouseFollowerID = one.ID;
        StructureManager.BuildStructure(FollowerLocation.Base, StructuresData.GetInfoByType(Lamp, 0), place + new Vector3(3f, -2f), new Vector2Int(1, 1));
        yield return new WaitForSecondsRealtime(2f);
    }

    private static string Kept() => string.Join(",", DataManager.Instance.Followers.OrderBy(info => info.ID).Select(info => $"{info.ID}+{info.SpouseFollowerID}")) +
        $" lamps {Structure.Structures.Count(one => one != null && one.Type == Lamp && one.GetComponentInChildren<Renderer>() != null)}" +
        $" gifts {DataManager.Instance.YngyaOffering}" +
        $" unlocks {Interaction_DLCShrine.Decorations.Count(DataManager.Instance.UnlockedStructures.Contains)}+{(DataManager.Instance.UnlockedUpgrades.Contains(Wedding) ? 1 : 0)}";

    // What the two menus have of Woolhaven.
    private string _offered;
    private IEnumerator LookAtMenus(string key)
    {
        List<StructureBrain.TYPES> gifts = Interaction_DLCShrine.Decorations;
        yield return Within(30f, () => UIMenuBase.ActiveMenus.Count == 0, "Not free before the menus");
        UIBuildMenuController build = MonoSingleton<UIManager>.Instance.BuildMenuTemplate.Instantiate();
        build.Show();
        yield return new WaitForSecondsRealtime(2f);
        AestheticCategory page = build.GetComponentsInChildren<AestheticCategory>(true).First();
        page.Show(true);
        yield return new WaitForSecondsRealtime(1.5f);
        int decorations = page.GetComponentsInChildren<BuildMenuItem>(true).Count(item => gifts.Contains(item.Structure) && !item.Locked);
        bool heading = Field<GameObject>(page, "_majorDlcWoolhavenHeader").activeSelf || Field<GameObject>(page, "_majorDlcHeader").activeSelf;
        Shot("build-" + key);
        yield return new WaitForSecondsRealtime(0.5f);
        build.Hide(true);
        yield return new WaitForSecondsRealtime(1f);
        UIRitualsMenuController rituals = MonoSingleton<UIManager>.Instance.RitualsMenuTemplate.Instantiate();
        rituals.Show(UpgradeSystem.Type.Count);
        yield return new WaitForSecondsRealtime(2f);
        bool wedding = rituals.GetComponentsInChildren<RitualItem>(false).Any(item => item.RitualType == Wedding);
        Shot("rituals-" + key);
        yield return new WaitForSecondsRealtime(0.5f);
        rituals.Hide(true);
        yield return new WaitForSecondsRealtime(1f);
        _offered = $"decorations {decorations}, heading {heading}, wedding {wedding}";
        MP.Log.Info($"[trial] {key}: {_offered}; {Kept()}");
    }

    private const string Nothing = "decorations 0, heading False, wedding False", Everything = "decorations 4, heading True, wedding True";
}
