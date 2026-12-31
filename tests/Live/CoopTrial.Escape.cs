using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using Lamb.UI.DeathScreen;
using Lamb.UI;
using UnityEngine;
using MP = GoatOverIP.Plugin.Plugin;

// GOIP_COOP_ONLY=escape: on a crusade the cult goes on, and both read what happens in it. Then the Lamb takes both home before the end.
public sealed partial class CoopTrial
{
    private static bool _homeHeld;
    private static void HoldHome(ref bool __result) => __result |= _homeHeld;

    private static int _endings;
    private static void WhoEnds(StateMachine __instance, StateMachine.State value)
    {
        if (!_homeHeld || Local == null || __instance != Local.state || __instance.CURRENT_STATE != StateMachine.State.Meditate || value == StateMachine.State.Meditate || _endings++ > 3) return;
        MP.Log.Info($"[trial] going home ends in {value}: {string.Join(" < ", new System.Diagnostics.StackTrace().GetFrames().Skip(2).Take(6).Select(frame => $"{frame.GetMethod()?.DeclaringType?.Name}.{frame.GetMethod()?.Name}"))}");
    }

    private static List<string> ToldNotes() => (List<string>)AccessTools.Property(AccessTools.TypeByName("GoatOverIP.Plugin.Runtime.CultNotes"), "Told")
        .GetValue(AccessTools.Property(typeof(MultiplayerRuntime), "Notes").GetValue(MP.Runtime));

    // While still at home.
    private IEnumerator TwoToLose()
    {
        if (_host && !DataManager.Instance.UnlockedUpgrades.Contains(UpgradeSystem.Type.Ability_TeleportHome)) DataManager.Instance.UnlockedUpgrades.Add(UpgradeSystem.Type.Ability_TeleportHome);
        if (_host)
            for (int i = 0; i < 2; i++) FollowerManager.CreateNewFollower(FollowerInfo.NewCharacter(FollowerLocation.Base), Local.transform.position + new Vector3(i * 2f - 1f, -3f));
        yield return Within(20f, () => DataManager.Instance.Followers.Count == 2, "The two are not here");
        yield return new WaitForSecondsRealtime(1f);
        yield return Both("twoHere");
    }

    private static string Notes() => string.Join(" | ", NotificationCentre.Notifications.Where(one => one != null).Select(one => Field<TMPro.TextMeshProUGUI>(one, "_description")?.text));

    private IEnumerator EscapeTogether()
    {
        yield return Both("escapeBegin");
        int[] ids = DataManager.Instance.Followers.Select(one => one.ID).OrderBy(id => id).ToArray();
        string first = FollowerInfo.GetInfoByID(ids[0]).Name;
        if (_host)
        {
            DataManager.Instance.ShowCultFaith = true;
            FollowerBrain.GetOrCreateBrain(FollowerInfo.GetInfoByID(ids[0])).Die(NotificationCentre.NotificationType.DiedFromIllness);
            yield return new WaitForSecondsRealtime(0.5f);
            CultFaithManager.AddThought(Thought.Cult_FailQuest, -1, 1f);
            FollowerBrain other = FollowerBrain.GetOrCreateBrain(FollowerInfo.GetInfoByID(ids[1]));
            NotificationCentre.Instance.PlayFollowerNotification(NotificationCentre.NotificationType.BecomeDissenter, other.Info, NotificationFollower.Animation.Dissenting);
        }
        yield return new WaitForSecondsRealtime(2.5f);
        string notes = Notes();
        Shot("notes");
        MP.Log.Info($"[trial] notes: {notes}; told {string.Join(" ", ToldNotes())}");
        yield return Both("notes", notes);
        if (!_host)
        {
            if (!notes.Contains(first)) throw new Exception($"Nothing about the death of {first}: {notes}");
            foreach (string line in ReadPartner("notes").Split(new[] { " | " }, StringSplitOptions.RemoveEmptyEntries))
                if (!notes.Contains(line)) throw new Exception($"The host reads '{line}', the guest does not: {notes}");
            string[] lines = notes.Split(new[] { " | " }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Distinct().Count() != lines.Length) throw new Exception($"Something is said twice: {notes}");
        }
        yield return Both("notesRead");
        // The guest welcomes somebody, and the host reads it. Then a new inspiration, in large letters.
        if (!_host)
        {
            CultFaithManager.AddThought(Thought.Cult_NewFolllower, ids[1], 1f);
            NotificationCentreScreen.Play(NotificationCentre.NotificationType.NewUpgradePoint);
        }
        yield return new WaitForSecondsRealtime(1.8f);
        string welcome = Notes(), large = NotificationCentreScreen.Instance == null ? "no screen" : NotificationCentreScreen.Instance.Text.text;
        MP.Log.Info($"[trial] welcome: {welcome}; large: {large}; told {string.Join(" ", ToldNotes())}");
        Shot("welcome");
        yield return Both("welcome", large);
        if (_host && !ToldNotes().Any(one => one.Contains("Screen/")) || ReadPartner("welcome") != large || large.Length == 0) throw new Exception($"Large words: '{large}' here, '{ReadPartner("welcome")}' there");
        if (_host && !ToldNotes().Any(one => one.StartsWith("Faith/"))) throw new Exception("The host does not read whom the guest welcomed");
        yield return Both("welcomed");

        // Something to lose.
        if (_host)
        {
            Inventory.AddItem(InventoryItem.ITEM_TYPE.BONE, 20);
            Inventory.AddItem(InventoryItem.ITEM_TYPE.GRASS, 40);
            DataManager.Instance.dungeonRunDuration = Time.time - 500f;
        }
        yield return Within(6f, () => Inventory.GetDungeonItemByType((int)InventoryItem.ITEM_TYPE.GRASS)?.quantity >= 40, "The bag is not here");
        yield return Both("bag");
        float near = GameManager.GetInstance().CamFollowTarget.targetDistance;
        if (_host)
        {
            new Harmony("com.n0uur.goatoverip.trial").Patch(AccessTools.Method(typeof(RewiredGameplayInputSource), nameof(RewiredGameplayInputSource.GetReturnToBaseButtonHeld)),
                postfix: new HarmonyMethod(typeof(CoopTrial), nameof(HoldHome)));
            new Harmony("com.n0uur.goatoverip.trial").Patch(AccessTools.PropertySetter(typeof(StateMachine), nameof(StateMachine.CURRENT_STATE)), new HarmonyMethod(typeof(CoopTrial), nameof(WhoEnds)));
            // The same key also sits the player down, and holds that for as long.
            new Harmony("com.n0uur.goatoverip.trial").Patch(AccessTools.Method(typeof(RewiredGameplayInputSource), nameof(RewiredGameplayInputSource.GetMeditateButtonHeld)),
                postfix: new HarmonyMethod(typeof(CoopTrial), nameof(HoldHome)));
            // A new cult has to be told about it first.
            PlayerReturnToBase.Disabled = false;
            _homeHeld = true;
        }
        // Let go once, and then to the end.
        // The first run of a cult leaves it out.
        PlayerReturnToBase.Disabled = false;
        Field<GameObject>(HUD_Manager.Instance, "returnToBaseContainer").SetActive(true);
        yield return null;
        var ring = FindObjectOfType<PlayerReturnToBase>();
        if (ring == null) throw new Exception("The game shows no ring here");
        yield return Within(6f, () => ring.ProgressRing.fillAmount > 0.2f, () => $"No ring: {ring.ProgressRing.fillAmount:F2}, the Lamb does {(_host ? Local : Remote).state.CURRENT_STATE}");
        float far = GameManager.GetInstance().CamFollowTarget.targetDistance;
        MP.Log.Info($"[trial] going home: ring {ring.ProgressRing.fillAmount:F2}, camera from {near:F1} to {far:F1}");
        if (far <= near + 1f) throw new Exception($"The camera stays at {far:F1}");
        Shot("ring");
        yield return Both("ringSeen");
        _homeHeld = false;
        yield return Within(6f, () => ring.ProgressRing.fillAmount < 0.02f && Mathf.Abs(GameManager.GetInstance().CamFollowTarget.targetDistance - near) < 1f, () => $"The camera does not come back: {GameManager.GetInstance().CamFollowTarget.targetDistance:F1}, ring {ring.ProgressRing.fillAmount:F2}");
        yield return Both("ringGone");
        _homeHeld = _host;
        yield return Within(15f, () => UIDeathScreenOverlayController.Instance != null, "Nobody goes home");
        long opened = DateTime.UtcNow.Ticks;
        _homeHeld = false;
        yield return Both("escaped", opened.ToString());
        double apart = Math.Abs(opened - long.Parse(ReadPartner("escaped"))) / (double)TimeSpan.TicksPerSecond;
        UIDeathScreenOverlayController screen = UIDeathScreenOverlayController.Instance;
        yield return Within(20f, () => screen != null && Field<CanvasGroup>(screen, "_continueCanvasGroup").alpha > 0.9f, "The results never finish");
        yield return new WaitForSecondsRealtime(0.5f);
        Shot("escaped");
        string Bag() => string.Join(",", Field<List<DeathScreenInventoryItem>>(screen, "inventoryItems").Where(one => one != null).Select(one => $"{one.Type}:{one.AmountText.text}").OrderBy(one => one, StringComparer.Ordinal));
        string text = Field<TMPro.TextMeshProUGUI>(screen, "_subTitle").text, time = Field<TMPro.TextMeshProUGUI>(screen, "_timeText").text;
        string result = $"{text} / {Bag()}";
        MP.Log.Info($"[trial] results {apart:F2} s apart: {result} / {time}");
        yield return Both("results", $"{result}~{time}");
        string[] there = ReadPartner("results").Split('~');
        if (apart > 0.5) throw new Exception($"The results open {apart:F2} s apart");
        if (there[0] != result) throw new Exception($"Results: {result} here, {there[0]} there");
        if (Math.Abs(Seconds(time) - Seconds(there[1])) > 3) throw new Exception($"It took {time} here, {there[1]} there");
        yield return Both("resultsRead");
    }

    private static int Seconds(string time) => time.Split(':').Aggregate(0, (sum, part) => sum * 60 + int.Parse(part));
}
