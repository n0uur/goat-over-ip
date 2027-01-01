using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Lamb.UI;
using Lamb.UI.AltarMenu;
using Lamb.UI.FollowerSelect;
using Lamb.UI.Rituals;
using src.UI.InfoCards;
using UnityEngine;
using MP = GoatOverIP.Plugin.Plugin;
using Rite = UpgradeSystem.Type;

// GOIP_COOP_ONLY=rites1 and =rites2: every ritual there is, performed by each in turn, and everything that appears in the temple on both screens.
public partial class CoopTrial
{
    private static readonly Rite[] AllRites =
    {
        Rite.Ritual_Brainwashing, Rite.Ritual_Feast, Rite.Ritual_WorkThroughNight, Rite.Ritual_Holiday, Rite.Ritual_FasterBuilding, Rite.Ritual_AlmsToPoor, Rite.Ritual_DonationRitual, Rite.Ritual_Fast,
        Rite.Ritual_AssignFaithEnforcer, Rite.Ritual_AssignTaxCollector, Rite.Ritual_BecomeDisciple, Rite.Ritual_Nudism, Rite.Ritual_Purge, Rite.Ritual_AtoneSin, Rite.Ritual_Midwinter,
        Rite.Ritual_Sacrifice, Rite.Ritual_Ressurect, Rite.Ritual_Funeral, Rite.Ritual_Fightpit, Rite.Ritual_Cannibal, Rite.Ritual_ConsumeFollower, Rite.Ritual_Ascend, Rite.Ritual_Wedding, Rite.Ritual_Divorce,
        Rite.Ritual_FollowerWedding, Rite.Ritual_Snowman, Rite.Ritual_Warmth, Rite.Ritual_ConvertToRot, Rite.Ritual_RanchHarvest, Rite.Ritual_RanchMeat
    };

    private static bool Rites => Only("rites1") || Only("rites2");
    private readonly List<string> _riteFaults = new List<string>();
    private readonly HashSet<int> _chosen = new HashSet<int>();

    private IEnumerator Gather()
    {
        if (_host)
            for (int i = 0; i < 10; i++)
            {
                FollowerInfo info = FollowerInfo.NewCharacter(FollowerLocation.Base);
                info.XPLevel = 10;
                FollowerManager.CreateNewFollower(info, Local.transform.position + new Vector3(i % 5 - 2f, -2f - i / 5));
            }
        // Some rituals show the shrine of the camp.
        if (_host) StructureManager.BuildStructure(FollowerLocation.Base, StructuresData.GetInfoByType(StructureBrain.TYPES.SHRINE, 0), Local.transform.position + new Vector3(6f, -5f), new Vector2Int(2, 2));
        yield return Within(20f, () => DataManager.Instance.Followers.Count >= 10, "The congregation does not get here");
        yield return new WaitForSecondsRealtime(4f);
    }

    private IEnumerator EveryRite()
    {
        var harmony = new Harmony("com.n0uur.goatoverip.trial");
        harmony.Patch(AccessTools.Method(typeof(FaithBarFake), nameof(FaithBarFake.Play)), new HarmonyMethod(typeof(CoopTrial), nameof(NoteFaith)));
        harmony.Patch(AccessTools.Method(typeof(RewiredGameplayInputSource), nameof(RewiredGameplayInputSource.GetInteractButtonHeld)), postfix: new HarmonyMethod(typeof(CoopTrial), nameof(PressAccept)));
        Rite[] mine = AllRites.Where((rite, index) => index % 2 == (Only("rites1") ? 0 : 1)).ToArray();
        string only = System.Environment.GetEnvironmentVariable("GOIP_RITES");
        if (!string.IsNullOrEmpty(only)) mine = AllRites.Where(rite => only.Split(',').Any(name => rite.ToString() == "Ritual_" + name)).ToArray();
        for (int i = 0; i < mine.Length; i++)
        {
            yield return OneRite(mine[i], hostPerforms: i % 2 == 0);
            if (_riteStuck) break;
        }
        foreach (string fault in _riteFaults) MP.Log.Info($"[trial] FAULT {fault}");
        yield return new WaitForSecondsRealtime(1f);
        if (_riteFaults.Count > 0) throw new System.Exception(string.Join(" | ", _riteFaults));
    }

    private bool _riteStuck, _nobody;
    private int _graves;

    private static string Ailing()
    {
        var hurt = (DynamicNotificationData)AccessTools.Field(typeof(UIDynamicNotificationCenter), "InjuredFollowerData").GetValue(null);
        return $"{(hurt == null ? 0 : hurt.TotalCount):F0} hurt, {UIDynamicNotificationCenter.NotificationsDynamic.Count(icon => icon != null && icon.gameObject.activeSelf)} icons";
    }

    // Followers in the camp with the bubble of the hurt or the ill over them.
    private static string Marked() => string.Join(",", Follower.Followers.Where(body => body != null && body.Brain?.Info != null && body.gameObject.activeInHierarchy)
        .Select(body => new { body.Brain.Info.ID, Hurt = body.GetComponentInChildren<FollowerInjuredWarning>(true), Ill = body.GetComponentInChildren<FollowerIllnessWarning>(true) })
        .Where(one => one.Hurt != null && one.Hurt.Container.activeInHierarchy || one.Ill != null && one.Ill.Container.activeInHierarchy)
        .Select(one => $"{one.ID}:{(one.Hurt != null && one.Hurt.Container.activeInHierarchy ? "hurt" : "")}{(one.Ill != null && one.Ill.Container.activeInHierarchy ? "ill" : "")}").OrderBy(one => one));

    // Whether everybody is whole: bones that an outfit forgets are switched off, and a face may hang on them.
    private static IEnumerable<KeyValuePair<string, string>> Bodies() => Follower.Followers.Where(body => body != null && body.Brain?.Info != null && body.gameObject.activeInHierarchy && body.Spine?.Skeleton?.Skin != null)
        .Select(body => new KeyValuePair<string, string>(body.Brain.Info.Name, $"{body.Spine.Skeleton.Bones.Count(bone => bone.Active)}/{body.Spine.Skeleton.Skin.Attachments.Count}"));

    // Seen in full light, whichever black picture a machine uses.
    private static bool Bright()
    {
        if ((float)AccessTools.Method(AccessTools.TypeByName("GoatOverIP.Plugin.Runtime.CeremonyEffects"), "Darkness").Invoke(null, null) > 0.5f) return false;
        GameObject curtain = GameObject.Find("Ceremony curtain");
        return curtain == null || curtain.GetComponent<CanvasGroup>().alpha < 0.5f;
    }

    private static readonly string[] Placed = { "RitualEffect", "SermonEffect", "PortalEffect", "SacrificeTentacles" };

    private static IEnumerable<KeyValuePair<string, Vector3>> Effects()
    {
        foreach (string name in Placed)
            if (AccessTools.Field(typeof(ChurchFollowerManager), name).GetValue(ChurchFollowerManager.Instance) is Component effect && effect != null && effect.gameObject.activeInHierarchy)
                yield return new KeyValuePair<string, Vector3>(name, effect.transform.position);
    }

    // Somebody who walks one way and looks the other for longer than a turn takes.
    private IEnumerator WatchWalkers()
    {
        var since = new Dictionary<Follower, float>();
        var told = new HashSet<Follower>();
        while (true)
        {
            foreach (Follower body in Follower.Followers)
            {
                if (body == null || body.Brain?.Info == null || body.State == null || body.Spine?.Skeleton == null || body.SimpleAnimator == null) continue;
                float angle = body.State.facingAngle;
                bool sideways = angle < 60f || angle > 300f || angle > 120f && angle < 240f;
                float way = angle > 90f && angle < 270f ? 1f : -1f;
                bool back = body.isActiveAndEnabled && body.State.CURRENT_STATE == StateMachine.State.Moving && body.SimpleAnimator.AutomaticallySetFacing && !MP.Runtime.CutsceneSync.IsPlaying &&
                    sideways && way * (body.SimpleAnimator.ReverseFacing ? -1f : 1f) * body.Spine.Skeleton.ScaleX < 0f;
                if (!back) since.Remove(body);
                else if (!since.TryGetValue(body, out float began)) since[body] = Time.realtimeSinceStartup;
                else if (Time.realtimeSinceStartup - began > 0.3f && told.Add(body)) _riteFaults.Add($"{body.Brain.Info.Name} walks backwards ({body.Brain.CurrentTaskType})");
            }
            yield return null;
        }
    }

    private static FollowerBrain[] Hurting() => FollowerBrain.AllBrains.Where(one => one.Info.ID > 0).OrderBy(one => one.Info.ID).Take(3).ToArray();

    private IEnumerator Injuries()
    {
        StartCoroutine(WatchWalkers());
        yield return CompareMarks("before");
        if (_host) foreach (FollowerBrain brain in Hurting()) brain.MakeInjured(true);
        yield return CompareMarks("hurt", 1);
        if (_host)
        {
            FollowerBrain healed = Hurting()[0];
            healed.RemoveCurseState(Thought.Injured);
            healed.Stats.Injured = 0f;
        }
        yield return CompareMarks("healed", 1);
    }

    private IEnumerator CompareMarks(string when, int least = 0)
    {
        yield return Both("marking-" + when);
        yield return new WaitForSecondsRealtime(5f);
        string marked = Marked();
        Shot("marks-" + when);
        yield return Both("marks-" + when, marked);
        string there = ReadPartner("marks-" + when);
        MP.Log.Info($"[trial] marks {when}: [{marked}] here, [{there}] there; {Ailing()}");
        if (marked != there) _riteFaults.Add($"marks {when}: [{marked}] here, [{there}] there");
        else if (marked.Split(',').Count(one => one.Length > 0) < least) _riteFaults.Add($"marks {when}: nobody is marked on either screen");
    }

    // Followers in the temple whose bubbles can be seen.
    private static int Bubbles() => Follower.Followers.Count(body => body != null && body.gameObject.activeInHierarchy && body.FollowerWarningIcons != null && body.FollowerWarningIcons.activeInHierarchy);

    // Everything drawn near the middle of the temple that was not there before the ritual.
    private static HashSet<string> Drawn()
    {
        var names = new HashSet<string>();
        ChurchFollowerManager church = ChurchFollowerManager.Instance;
        if (church == null || !church.gameObject.activeInHierarchy) return names;
        Vector3 middle = church.RitualCenterPosition.position;
        foreach (Renderer drawn in FindObjectsOfType<Renderer>())
        {
            if (!drawn.enabled || !drawn.gameObject.activeInHierarchy || Vector2.Distance(drawn.transform.position, middle) > 9f) continue;
            if (drawn.GetComponentInParent<Follower>() != null || drawn.GetComponentInParent<PlayerFarming>() != null || drawn.GetComponentInParent<Canvas>() != null) continue;
            string name = drawn.name;
            // A helper of the ranch animals. The copy of an animal looks the same without it.
            if (name.StartsWith("Spine <-", System.StringComparison.Ordinal)) continue;
            int clone = name.IndexOf("(Clone)", System.StringComparison.Ordinal);
            names.Add(clone > 0 ? name.Substring(0, clone) : name);
        }
        return names;
    }

    private IEnumerator OneRite(Rite rite, bool hostPerforms)
    {
        string key = (hostPerforms ? "host-" : "guest-") + rite.ToString().Replace("Ritual_", "");
        bool performs = _host == hostPerforms;
        float limit = Time.realtimeSinceStartup + 40f;
        while (!FreeInTemple && Time.realtimeSinceStartup < limit) yield return null;
        if (!FreeInTemple)
        {
            _riteFaults.Add($"{key}: not free before it ({string.Join(",", UIMenuBase.ActiveMenus.Select(menu => menu.GetType().Name))} {Local.state.CURRENT_STATE})");
            _riteStuck = true;
        }
        else if (_host)
        {
            DataManager cult = DataManager.Instance;
            cult.StaticFaith = 40f;
            cult.NextRitualFree = true;
            // Faith does not change while this lasts, and nothing is shown.
            if (rite != Rite.Ritual_Brainwashing) cult.LastBrainwashed = -10000f;
            UpgradeSystem.ClearCooldown(rite);
            if (!cult.UnlockedUpgrades.Contains(rite)) cult.UnlockedUpgrades.Add(rite);
            // Two are always hurt: their icon, and the bubbles that a ceremony hides.
            foreach (FollowerBrain brain in FollowerBrain.AllBrains.Where(one => one.Info.ID > 0).OrderBy(one => one.Info.ID).Take(2)) brain.MakeInjured(true);
            if (rite == Rite.Ritual_Divorce) FollowerBrain.AllBrains.First(one => one.Info.ID > 0)._directInfoAccess.MarriedToLeader = true;
            if (rite == Rite.Ritual_Funeral || rite == Rite.Ritual_Ressurect || rite == Rite.Ritual_ConvertToRot)
            {
                FollowerInfo info = FollowerInfo.NewCharacter(FollowerLocation.Base);
                cult.Followers_Dead.Add(info);
                cult.Followers_Dead_IDs.Add(info.ID);
                info.HasBeenBuried = true;
                StructuresData grave = StructuresData.GetInfoByType(StructureBrain.TYPES.GRAVE, 0);
                grave.FollowerID = info.ID;
                StructureManager.BuildStructure(FollowerLocation.Base, grave, BiomeBaseManager.Instance.RecruitSpawnLocation.transform.position + new Vector3(3f + _graves++ * 2f, -4f), Vector2Int.one);
            }
        }
        yield return new WaitForSecondsRealtime(1.5f);
        Mark("ask-" + key, _riteStuck ? "stuck" : "ok");
        yield return new WaitUntil(() => Partner("ask-" + key));
        if (_riteStuck || ReadPartner("ask-" + key) == "stuck")
        {
            _riteStuck = true;
            yield break;
        }
        Faiths.Clear();
        _chosen.Clear();
        _nobody = false;
        int mostBubbles = 0;
        var played = (List<string>)AccessTools.Property(AccessTools.TypeByName("GoatOverIP.Plugin.Runtime.CeremonyEffects"), "Played").GetValue(null);
        played.Clear();
        yield return OpenFromAltar("_ritualsButton", hostPerforms);
        UIRitualsMenuController menu = null;
        for (limit = Time.realtimeSinceStartup + 20f; Time.realtimeSinceStartup < limit && ((menu = FindObjectOfType<UIRitualsMenuController>()) == null || menu.IsShowing);) yield return null;
        if (menu == null)
        {
            _riteFaults.Add($"{key}: no rituals on this screen");
            _riteStuck = true;
            yield break;
        }
        yield return new WaitForSecondsRealtime(0.8f);
        HashSet<string> before = Drawn();
        Mark("before-" + key);
        yield return new WaitUntil(() => Partner("before-" + key));
        if (performs) AccessTools.Method(typeof(UIRitualsMenuController), "RitualItemSelected").Invoke(menu, new object[] { rite });
        yield return new WaitForSecondsRealtime(1f);
        var seen = new Dictionary<string, float>();
        _inTemple.Clear();
        float started = Time.realtimeSinceStartup, look = 0f, shot = 0f, answered = 0f, done = 0f, went = 0f;
        int shots = 0;
        float outside = 0f;
        var marked = new HashSet<string>();
        var bodies = new Dictionary<string, SortedSet<string>>();
        var places = new Dictionary<string, Vector3>();
        while (true)
        {
            float now = Time.realtimeSinceStartup;
            foreach (string piece in InTemple()) _inTemple[piece] = (_inTemple.TryGetValue(piece, out float shown) ? shown : 0f) + Time.unscaledDeltaTime;
            if (!ChurchFollowerManager.Instance.gameObject.activeInHierarchy && Bright()) outside += Time.unscaledDeltaTime;
            foreach (KeyValuePair<string, Vector3> effect in Effects()) places[effect.Key] = effect.Value;
            if (went > 2f && ChurchFollowerManager.Instance.gameObject.activeInHierarchy) foreach (KeyValuePair<string, string> body in Bodies())
            {
                // All they wore, as the two screens do not end it in the same frame.
                if (!bodies.TryGetValue(body.Key, out SortedSet<string> worn)) bodies[body.Key] = worn = new SortedSet<string>();
                worn.Add(body.Value);
            }
            if (now > look)
            {
                if (went > 2f && !MP.Runtime.CutsceneSync.IsPlaying) foreach (string one in Marked().Split(',')) if (one.Length > 0) marked.Add(one);
                look = now + 0.25f;
                foreach (string name in Drawn()) if (!before.Contains(name)) seen[name] = (seen.TryGetValue(name, out float was) ? was : 0f) + 0.25f;
            }
            if (now > shot && shots < 30)
            {
                shot = now + 0.8f;
                ScreenCapture.CaptureScreenshot(FileName(_role, $"rite-{key}{shots++:00}.png"));
            }
            if (now > answered && Answer(performs)) answered = now + 1.5f;
            // At the end the altar is offered again, and whoever performed leaves it.
            var altar = FindObjectOfType<UIAltarMenuController>();
            if (MP.Runtime.CutsceneSync.IsPlaying && InTemple().Contains("RitualOverlay")) mostBubbles = Mathf.Max(mostBubbles, Bubbles());
            if (MP.Runtime.CutsceneSync.IsPlaying) went += Time.unscaledDeltaTime;
            if (performs && now - started > 6f && altar != null && !altar.IsShowing && !altar.IsHiding) altar.OnCancelButtonInput();
            done = went > 2f && now - started > 6f && FreeInTemple ? done + Time.unscaledDeltaTime : 0f;
            if (done > 3f) break;
            if (now - started > 90f)
            {
                _riteFaults.Add($"{key}: not over after 90 s, faith bars {Faiths.Count}, menus {string.Join(",", UIMenuBase.ActiveMenus.Select(one => one.GetType().Name))}, {Local.state.CURRENT_STATE}, sequence {MP.Runtime.NativeSequencePlaying}, mirroring {MP.Runtime.CutsceneSync.IsMirroring}");
                _riteStuck = true;
                break;
            }
            yield return null;
        }
        string pieces = string.Join(",", _inTemple.Where(entry => entry.Value > 0.4f).Select(entry => entry.Key).OrderBy(name => name));
        string things = string.Join(",", seen.Where(entry => entry.Value >= 0.75f).Select(entry => entry.Key).OrderBy(name => name));
        string cultNow = $"{DataManager.Instance.Followers.Count} living {DataManager.Instance.Followers_Dead.Count} dead, {Faiths.Count} bars, icons {Icons()}, {Ailing()}";
        if (_nobody) _riteFaults.Add($"{key}: nobody could be chosen");
        MP.Log.Info($"[trial] {key} bubbles during it: {mostBubbles}");
        MP.Log.Info($"[trial] {key} took {Time.realtimeSinceStartup - started:F0}s, pieces: {pieces}");
        MP.Log.Info($"[trial] {key} things: {things}");
        MP.Log.Info($"[trial] {key} cult: {cultNow}");
        MP.Log.Info($"[trial] {key} effects from the partner: {string.Join(", ", played.GroupBy(name => name).Select(group => $"{group.Count()} {group.Key}"))}");
        string leaving = string.Join(",", marked.OrderBy(one => one));
        string where = string.Join(",", places.OrderBy(one => one.Key).Select(one => $"{one.Key}@{one.Value.x:F1}/{one.Value.y:F1}"));
        MP.Log.Info($"[trial] {key} outside for {outside:F1} s, marked while leaving: {leaving}, effects at {where}");
        Mark("outside-" + key, outside.ToString("F1", System.Globalization.CultureInfo.InvariantCulture));
        string whole = string.Join(",", bodies.OrderBy(one => one.Key).Select(one => $"{one.Key}:{string.Join("+", one.Value)}"));
        MP.Log.Info($"[trial] {key} bodies: {whole}");
        Mark("bodies-" + key, whole);
        Mark("leaving-" + key, leaving);
        Mark("where-" + key, where);
        Mark("pieces-" + key, pieces);
        Mark("glimpsed-" + key, string.Join(",", seen.Keys));
        Mark("things-" + key, things);
        Mark("cult-" + key, cultNow);
        yield return new WaitUntil(() => Partner("cult-" + key));
        Compare(key, "pieces", pieces);
        Compare(key, "things", things);
        Compare(key, "leaving", leaving);
        Compare(key, "bodies", whole);
        Compare(key, "where", where);
        float outsideThere = float.Parse(ReadPartner("outside-" + key), System.Globalization.CultureInfo.InvariantCulture);
        if (Mathf.Abs(outsideThere - outside) > 1f) _riteFaults.Add($"{key}: outside the temple for {outside:F1} s here, {outsideThere:F1} s there");
        if (ReadPartner("cult-" + key) != cultNow) _riteFaults.Add($"{key} cult: {cultNow} here, {ReadPartner("cult-" + key)} there");
    }

    private void Compare(string key, string what, string here)
    {
        string there = ReadPartner(what + "-" + key);
        string[] mine = here.Split(','), theirs = there.Split(',');
        // Something short may fall between two looks, so it counts as missing only when nobody ever saw it.
        string[] glimpsed = what == "things" ? ReadPartner("glimpsed-" + key).Split(',') : theirs;
        string only = string.Join(",", mine.Except(glimpsed)), missing = what == "things" ? "" : string.Join(",", theirs.Except(mine));
        if (only.Length + missing.Length > 0) _riteFaults.Add($"{key} {what}: only here [{only}], only there [{missing}]");
    }

    // What a ritual asks of whoever performs it. True when something was answered.
    private bool Answer(bool performs)
    {
        foreach (UIMenuBase menu in UIMenuBase.ActiveMenus.ToArray())
        {
            if (menu == null || menu.IsShowing || menu.IsHiding || !menu.gameObject.activeInHierarchy) continue;
            switch (menu)
            {
                case UIFollowerSelectMenuController followers when performs:
                    FollowerSelectEntry entry = followers.FollowerSelectEntries.FirstOrDefault(one => one.AvailabilityStatus == FollowerSelectEntry.Status.Available && !_chosen.Contains(one.FollowerInfo.ID));
                    var box = entry == null ? null : followers.FollowerInfoBoxes.FirstOrDefault(one => one.FollowerInfo.ID == entry.FollowerInfo.ID);
                    MP.Log.Info($"[trial] chooses {(box == null ? $"nobody of {followers.FollowerSelectEntries.Count}: {string.Join(",", followers.FollowerSelectEntries.Select(one => one.AvailabilityStatus).Distinct())}" : box.FollowerInfo.Name)}");
                    if (box == null)
                    {
                        _nobody = true;
                        followers.OnCancelButtonInput();
                        return true;
                    }
                    _chosen.Add(box.FollowerInfo.ID);
                    box.Button.onClick.Invoke();
                    return true;
                case UIAltarMenuController _:
                case UIRitualsMenuController _:
                case UIFollowerSelectMenuController _:
                    break;
                default:
                    MP.Log.Info($"[trial] a menu asks: {menu.GetType().Name}, performs {performs}");
                    if (performs || menu.GetType().Name.Contains("Tutorial")) menu.OnCancelButtonInput();
                    return true;
            }
        }
        ChoiceIndicator choice = performs ? FindObjectOfType<ChoiceIndicator>() : null;
        if (choice != null)
        {
            MP.Log.Info("[trial] a choice of two");
            AccessTools.Method(typeof(ChoiceIndicator), "OnOptionClicked").Invoke(choice, new[] { AccessTools.Field(typeof(ChoiceIndicator), "_choice1").GetValue(choice) });
            return true;
        }
        if (MMTools.MMConversation.isPlaying && MMTools.MMConversation.mmConversation != null)
        {
            StartCoroutine(PressOnce());
            return true;
        }
        return false;
    }

    private IEnumerator PressOnce()
    {
        _pressing = true;
        yield return new WaitForSecondsRealtime(0.2f);
        _pressing = false;
    }
}
