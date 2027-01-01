using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Lamb.UI;
using Lamb.UI.AltarMenu;
using Lamb.UI.Rituals;
using src.UINavigator;
using UnityEngine;
using MP = GoatOverIP.Plugin.Plugin;

// GOIP_COOP_ONLY=ritual: what a ritual would do for the faith is on both screens before it is chosen, and what it did afterwards.
public partial class CoopTrial
{
    private static readonly List<string> FaithNotes = new List<string>();
    private static void NoteFaithNote(string locKey, float faithDelta)
    {
        FaithNotes.Add($"{locKey} {faithDelta:0.#}");
        MP.Log.Info($"[trial] faith note: {locKey} {faithDelta:0.#}");
    }

    private static void NotePreview(BarController __instance, float WhiteSize, float RedBarSize) =>
        MP.Log.Info($"[trial] preview: {__instance.transform.parent?.parent?.name} white {__instance.WhiteBar.fillAmount} to {WhiteSize}, red {RedBarSize}, active {__instance.isActiveAndEnabled}, step {Time.unscaledDeltaTime}");

    private IEnumerator WatchPreview(UIRitualsMenuController menu)
    {
        var last = new Dictionary<BarController, float>();
        while (menu != null)
        {
            foreach (BarController bar in menu.GetComponentsInChildren<BarController>(true))
            {
                float now = bar.WhiteBar.fillAmount;
                if (last.TryGetValue(bar, out float before) && before.Equals(now)) continue;
                last[bar] = now;
                MP.Log.Info($"[trial] white of {bar.transform.parent?.parent?.name}/{bar.name}: {now}");
            }
            yield return null;
        }
    }

    // The fire comes up out of the floor in pieces. What stands in the temple, and every part of it that is on.
    private static readonly string[] Pieces = { "FeastTable", "DrinkTable", "FirePit", "RitualOverlay", "SermonOverlay", "SacrificeOverlay", "FireOverlay", "RitualEffect", "SermonEffect", "PortalEffect", "SacrificeTentacles",
        "Light", "GodRays", "Mushrooms", "Goop", "Water", "FarmMud", "Snow", "Sparkles", "Ring" };
    private static IEnumerable<string> InTemple()
    {
        ChurchFollowerManager church = ChurchFollowerManager.Instance;
        foreach (string name in Pieces)
        {
            object value = AccessTools.Field(typeof(ChurchFollowerManager), name).GetValue(church);
            GameObject item = value as GameObject ?? (value as Component)?.gameObject;
            if (item != null && item.activeInHierarchy) yield return name;
        }
        if (BiomeBaseManager.Instance.Room.gameObject.activeInHierarchy) yield return "camp";
        if (BiomeBaseManager.Instance.DoorRoom.gameObject.activeInHierarchy) yield return "door room";
        if (church.FirePit.BonfireOn.activeInHierarchy) yield return "flames";
        if (church.RedOverlay.gameObject.activeInHierarchy && church.RedOverlay.alpha > 0.9f) yield return "red";
        if (church.Sparkles.gameObject.activeInHierarchy && church.Sparkles.isEmitting) yield return "sparkling";
        if (church.FirePit.gameObject.activeInHierarchy && church.FirePit.transform.position.z > 0.5f) yield return "pit below";
        if (church.FirePit.gameObject.activeInHierarchy && church.FirePit.transform.position.z < 0.1f) yield return "pit up";
        if (Interaction_TempleAltar.Instance.RitualLighting != null && Interaction_TempleAltar.Instance.RitualLighting.gameObject.activeInHierarchy) yield return "ritual light";
    }
    private readonly Dictionary<string, float> _inTemple = new Dictionary<string, float>();

    private IEnumerator FilmRitual(string key)
    {
        _inTemple.Clear();
        float next = 0f;
        string lights = null, hoods = null;
        for (int shot = 0; ;)
        {
            LightingManager light = LightingManager.Instance;
            string lit = $"cult {(light.inGlobalOverride ? light.globalOverrideSettings?.name : "-")}, room {(light.inOverride ? light.overrideSettings?.name : "-")}, shown {Field<BiomeLightingSettings>(light, "targetSettings")?.name}, moving {light.lerpActive}, blood {FollowerBrainStats.IsBloodMoon}";
            if (lit != lights) MP.Log.Info($"[trial] {key} light: {lights = lit}");
            string worn = string.Join(", ", Follower.Followers.Where(body => body != null && body.Outfit != null && body.gameObject.activeInHierarchy).OrderBy(body => body.Brain.Info.ID)
                .Select(body => $"{body.Brain.Info.Name} hood {body.Outfit.IsHooded} seen {body.Spine.Skeleton.Skin?.Attachments.Any(entry => entry.Attachment != null && entry.Attachment.Name.ToLowerInvariant().Contains("hood"))} {body.Outfit.CurrentOutfit} over {body.OverridingOutfit}"));
            _bareHoods = Follower.Followers.Any(body => body != null && body.Outfit != null && body.gameObject.activeInHierarchy && body.Outfit.IsHooded &&
                body.Spine.Skeleton.Skin?.Attachments.Any(entry => entry.Attachment != null && entry.Attachment.Name.ToLowerInvariant().Contains("hood")) != true) ? _bareHoods + Time.unscaledDeltaTime : 0f;
            if (_bareHoods > 1f) _wrongCard = $"{key}: a hood is worn but not seen.";
            if (worn != hoods) MP.Log.Info($"[trial] {key} hoods: {hoods = worn}");
            foreach (string piece in InTemple())
            {
                if (!_inTemple.ContainsKey(piece)) MP.Log.Info($"[trial] {key} shows {piece}");
                _inTemple[piece] = (_inTemple.TryGetValue(piece, out float shown) ? shown : 0f) + Time.unscaledDeltaTime;
            }
            if (Time.realtimeSinceStartup > next && shot < 24)
            {
                next = Time.realtimeSinceStartup + 0.6f;
                ScreenCapture.CaptureScreenshot(FileName(_role, $"film-{key}{shot++:00}.png"));
            }
            yield return null;
        }
    }

    private static string Crops() => string.Join(",", StructureManager.GetAllStructuresOfType<Structures_FarmerPlot>(FollowerLocation.Base).Select(plot => plot.IsFullyGrown ? "grown" : plot.HasPlantedSeed() ? "sown" : "empty").OrderBy(state => state));
    private static string Icons() => string.Join(",", UIDynamicNotificationCenter.NotificationsDynamic.OfType<NotificationDynamicRitual>().Where(icon => icon != null && icon.gameObject.activeSelf).Select(icon => icon.Ritual.ToString()).OrderBy(name => name));

    private string _wrongCard;
    private float _bareHoods;
    private static void NoteBlood(LocationManager __instance) => MP.Log.Info($"[trial] red light by {__instance.GetType().Name}: {string.Join(" < ", new System.Diagnostics.StackTrace().GetFrames().Skip(2).Take(4).Select(frame => frame.GetMethod()?.DeclaringType?.Name + "." + frame.GetMethod()?.Name))}");

    private IEnumerator Rituals()
    {
        var harmony = new Harmony("com.n0uur.goatoverip.trial");
        harmony.Patch(AccessTools.Method(typeof(FaithBarFake), nameof(FaithBarFake.Play)), new HarmonyMethod(typeof(CoopTrial), nameof(NoteFaith)));
        harmony.Patch(AccessTools.Method(typeof(NotificationFaith), "Configure", new[] { typeof(string), typeof(float), typeof(FollowerInfo), typeof(bool), typeof(NotificationBase.Flair), typeof(bool), typeof(string[]) }),
            new HarmonyMethod(typeof(CoopTrial), nameof(NoteFaithNote)));
        harmony.Patch(AccessTools.Method(typeof(BarController), "SetBarSizeForInfo"), new HarmonyMethod(typeof(CoopTrial), nameof(NotePreview)));
        // GOIP_COOP_SHORT=1: only the moon.
        if (System.Environment.GetEnvironmentVariable("GOIP_COOP_SHORT") == "1")
        {
            foreach (LocationManager place in new LocationManager[] { BaseLocationManager.Instance, ChurchLocationManager.Instance, DoorRoomLocationManager.Instance })
                MP.Log.Info($"[trial] {place.GetType().Name} has its own red light: {(AccessTools.Field(typeof(LocationManager), "bloodMoonLUT").GetValue(place) as BiomeLightingSettings)?.name ?? "none"}");
            new Harmony("com.n0uur.goatoverip.trial").Patch(AccessTools.Method(typeof(LocationManager), nameof(LocationManager.EnableBloodMoon)), new HarmonyMethod(typeof(CoopTrial), nameof(NoteBlood)));
            yield return RitualCard(true, UpgradeSystem.Type.Ritual_HarvestRitual);
            yield return RitualCard(false, UpgradeSystem.Type.Ritual_Halloween);
            if (_host) DataManager.Instance.LastHalloween = -10000f;
            yield return new WaitForSecondsRealtime(6f);
            yield return RitualCard(true, UpgradeSystem.Type.Ritual_Halloween);
            if (_wrongCard != null) throw new System.Exception(_wrongCard);
            yield break;
        }
        yield return RitualCard(true, UpgradeSystem.Type.Ritual_FirePit);
        yield return RitualCard(false, UpgradeSystem.Type.Ritual_FirePit);
        yield return RitualCard(true, UpgradeSystem.Type.Ritual_Enlightenment);
        yield return RitualCard(false, UpgradeSystem.Type.Ritual_FishingRitual);
        if (_host)
            for (int i = 0; i < 3; i++)
                StructureManager.BuildStructure(FollowerLocation.Base, StructuresData.GetInfoByType(StructureBrain.TYPES.FARM_PLOT, 0), BiomeBaseManager.Instance.RecruitSpawnLocation.transform.position + new Vector3(2f + i * 2f, -3f), Vector2Int.one);
        yield return new WaitForSecondsRealtime(3f);
        if (_host) foreach (Structures_FarmerPlot plot in StructureManager.GetAllStructuresOfType<Structures_FarmerPlot>(FollowerLocation.Base)) plot.PlantSeed(InventoryItem.ITEM_TYPE.SEED);
        yield return new WaitForSecondsRealtime(3f);
        MP.Log.Info($"[trial] crops before: {Crops()}");
        yield return RitualCard(true, UpgradeSystem.Type.Ritual_HarvestRitual);
        yield return new WaitForSecondsRealtime(2f);
        string crops = Crops();
        MP.Log.Info($"[trial] crops after: {crops}");
        Mark("crops", crops);
        yield return new WaitUntil(() => Partner("crops"));
        if (ReadPartner("crops") != crops || !crops.Contains("grown")) _wrongCard += $" crops: {crops} here, {ReadPartner("crops")} there.";
        yield return RitualCard(false, UpgradeSystem.Type.Ritual_Halloween);
        yield return new WaitForSecondsRealtime(1f);
        if (_wrongCard != null) throw new System.Exception(_wrongCard);
    }

    private static string CardOf(UIRitualsMenuController menu)
    {
        var card = Traverse.Create(menu).Field("_infoCardController").Property("CurrentCard").GetValue() as Component;
        if (card == null) return "no card";
        CanvasGroup group = card.GetComponent<CanvasGroup>();
        string texts = string.Join(" / ", card.GetComponentsInChildren<TMPro.TMP_Text>(false).Where(text => text.isActiveAndEnabled).Select(text => text.text));
        var bar = Traverse.Create(card).Field("_faithBar").GetValue() as BarController;
        string fill = bar == null ? "no bar" : $"{(bar.isActiveAndEnabled ? "bar" : "bar is off")} {(bar.WhiteBar.fillAmount > bar.RedBar.fillAmount + 0.05f ? "with a white band" : "without a band")}";
        return $"{(group == null || group.alpha > 0.9f ? "shown" : "faded")}: {texts} | {fill}";
    }

    private IEnumerator RitualCard(bool hostOpens, UpgradeSystem.Type dance)
    {
        string key = (hostOpens ? "host" : "guest") + "-" + dance;
        bool opens = _host == hostOpens;
        yield return Within(30f, () => FreeInTemple, $"Not free before {key}");
        if (_host)
        {
            // So that there is something to gain.
            DataManager.Instance.StaticFaith = 20f;
            DataManager.Instance.NextRitualFree = true;
            UpgradeSystem.ClearCooldown(dance);
            if (!DataManager.Instance.UnlockedUpgrades.Contains(dance)) DataManager.Instance.UnlockedUpgrades.Add(dance);
        }
        yield return new WaitForSecondsRealtime(2f);
        Mark("ask-" + key);
        yield return new WaitUntil(() => Partner("ask-" + key));
        yield return OpenFromAltar("_ritualsButton", hostOpens);
        UIRitualsMenuController menu = null;
        yield return Within(20f, () => (menu = FindObjectOfType<UIRitualsMenuController>()) != null && !menu.IsShowing, $"{key}: no rituals on this screen");
        StartCoroutine(WatchPreview(menu));
        yield return new WaitForSecondsRealtime(0.5f);
        if (opens) MonoSingleton<UINavigatorNew>.Instance.NavigateToNew(Field<List<RitualItem>>(menu, "_ritualItems").First(item => item.RitualType == dance).Button);
        yield return new WaitForSecondsRealtime(1.5f);
        string card = CardOf(menu);
        MP.Log.Info($"[trial] {key} card: {card}");
        ScreenCapture.CaptureScreenshot(FileName(_role, $"card-{key}.png"));
        Mark("card-" + key, card);
        yield return new WaitUntil(() => Partner("card-" + key));
        bool same = ReadPartner("card-" + key) == card;
        MP.Log.Info($"[trial] {key} card is {(same ? "the same" : "different: " + ReadPartner("card-" + key))}");
        yield return new WaitForSecondsRealtime(0.5f);
        Faiths.Clear();
        FaithNotes.Clear();
        StartCoroutine(ShootFaith(key));
        Mark("perform-" + key);
        yield return new WaitUntil(() => Partner("perform-" + key));
        if (opens) AccessTools.Method(typeof(UIRitualsMenuController), "RitualItemSelected").Invoke(menu, new object[] { dance });
        Coroutine film = StartCoroutine(FilmRitual(key));
        yield return Within(120f, () => Faiths.Count > 0, $"No faith bar after {key}");
        StopCoroutine(film);
        yield return Leave(key, opens);
        for (float end = Time.realtimeSinceStartup + 10f; Time.realtimeSinceStartup < end;)
        {
            if (FaithNotes.Count == 1)
            {
                yield return new WaitForSecondsRealtime(0.6f);
                ScreenCapture.CaptureScreenshot(FileName(_role, $"note-{key}.png"));
                yield return new WaitForSecondsRealtime(3f);
                break;
            }
            yield return null;
        }
        yield return SameFaith(key);
        string notes = string.Join(", ", FaithNotes.OrderBy(note => note));
        MP.Log.Info($"[trial] {key} notes: {notes}");
        Mark("notes-" + key, notes);
        yield return new WaitUntil(() => Partner("notes-" + key));
        string pieces = string.Join(",", _inTemple.Where(entry => entry.Value > 0.3f).Select(entry => entry.Key).OrderBy(piece => piece));
        MP.Log.Info($"[trial] {key} pieces: {string.Join(", ", _inTemple.OrderBy(entry => entry.Key).Select(entry => $"{entry.Key} {entry.Value:F1}s"))}");
        var played = (List<string>)AccessTools.Property(AccessTools.TypeByName("GoatOverIP.Plugin.Runtime.CeremonyEffects"), "Played").GetValue(null);
        MP.Log.Info($"[trial] {key} effects from the partner: {string.Join(", ", played.GroupBy(name => name).Select(group => $"{group.Count()} {group.Key}"))}");
        played.Clear();
        Mark("pieces-" + key, pieces);
        yield return new WaitUntil(() => Partner("pieces-" + key));
        if (ReadPartner("pieces-" + key) != pieces) _wrongCard = $"{_wrongCard} {key} pieces: {pieces} here, {ReadPartner("pieces-" + key)} there.";
        // The light the ritual leaves behind, and the hoods.
        yield return new WaitForSecondsRealtime(1f);
        ScreenCapture.CaptureScreenshot(FileName(_role, $"after-{key}.png"));
        string light = $"{(LightingManager.Instance.inGlobalOverride ? LightingManager.Instance.globalOverrideSettings?.name : "own light")}";
        MP.Log.Info($"[trial] {key} light: {light}");
        Mark("light-" + key, light);
        yield return new WaitUntil(() => Partner("light-" + key));
        if (ReadPartner("light-" + key) != light) _wrongCard += $" {key} light: {light} here, {ReadPartner("light-" + key)} there.";
        string icons = Icons();
        MP.Log.Info($"[trial] {key} icons: {icons}");
        Mark("icons-" + key, icons);
        yield return new WaitUntil(() => Partner("icons-" + key));
        if (ReadPartner("icons-" + key) != icons) _wrongCard += $" {key} icons: {icons} here, {ReadPartner("icons-" + key)} there.";
        ScreenCapture.CaptureScreenshot(FileName(_role, $"icons-{key}.png"));
        MP.Log.Info($"[trial] illness {IllnessBar.Count}/{IllnessBar.DynamicMax} = {IllnessBar.IllnessNormalized}, hunger {HungerBar.Count}, faith {CultFaithManager.CurrentFaith}");
        if (!same) _wrongCard = _wrongCard + ($"{key} card: {card} here, {ReadPartner("card-" + key)} there");
        if (ReadPartner("notes-" + key) != notes) throw new System.Exception($"{key} notes: {notes} here, {ReadPartner("notes-" + key)} there");
    }
}
