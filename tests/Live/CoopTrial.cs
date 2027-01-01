using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using BepInEx;
using GoatOverIP.Core.Session;
using GoatOverIP.Plugin.Runtime;
using System.Reflection;
using HarmonyLib;
using Lamb.UI;
using Lamb.UI.DeathScreen;
using MMBiomeGeneration;
using MMTools;
using Rewired;
using UnityEngine;
using MP = GoatOverIP.Plugin.Plugin;

// Installed only for the duration of scripts/test-coop.ps1. The marker files are test
// barriers and observations, not a transport: all game state must arrive through the mod.
[BepInPlugin("com.n0uur.goatoverip.trial", "Goat over IP regression trial", "1.0.0")]
[BepInDependency(MP.PluginGuid)]
public sealed partial class CoopTrial : BaseUnityPlugin
{
    private string _dir, _role, _partner;
    private bool _host;
    private static PlayerFarming Local => MP.Runtime.RemotePlayers.LocalPlayer;
    private static PlayerFarming Remote => MP.Runtime.RemotePlayers.RemotePlayer;
    // GOIP_COOP_GOD=1, also without a trial: nothing hurts either player, to look around by hand.
    private static bool Unhurt(ref bool __result) => __result = false;

    private void Awake()
    {
        // The game clears away whatever it does not know, and the setting of BepInEx against that gets lost when several games start at once.
        gameObject.hideFlags = HideFlags.HideAndDontSave;
        if (Environment.GetEnvironmentVariable("GOIP_COOP_GOD") == "1")
        {
            new Harmony("com.n0uur.goatoverip.trial").Patch(AccessTools.Method(typeof(HealthPlayer), nameof(HealthPlayer.DealDamage)), new HarmonyMethod(typeof(CoopTrial), nameof(Unhurt)));
            MP.Log.Info("[trial] nothing hurts the players");
        }
        _dir = Environment.GetEnvironmentVariable("GOIP_COOP_TRIAL");
        if (string.IsNullOrEmpty(_dir) || MP.Options.AutoRole == SessionRole.None) return;
        _host = MP.Options.AutoRole == SessionRole.Host;
        if (_host && (!MP.Options.QuickStartBase || MP.Options.AutoLoadSaveSlot >= 0)) return;
        _role = _host ? "Host" : "Client";
        _partner = _host ? "Client" : "Host";
        // Plays the same dungeon again.
        if (int.TryParse(Environment.GetEnvironmentVariable("GOIP_COOP_SEED"), out _replay))
            foreach (string method in new[] { "PrepareSeed", "SendStart" })
                new Harmony("com.n0uur.goatoverip.trial").Patch(AccessTools.Method(typeof(CrusadeSyncService), method), new HarmonyMethod(typeof(CoopTrial), nameof(ReplaySeed)));
        AccessTools.Field(FrameWatch, "Diagnose").SetValue(null, true);
        if (WithoutLayout) Vanilla(true);
        MP.Runtime.StartCoroutine(IgnoreInput());
        if (Speed > 1f)
        {
            // Fades run in real time.
            foreach (var play in typeof(MMTransition).GetMethods().Where(m => m.Name == "Show" && m.GetParameters().Any(x => x.Name == "Duration")))
                new Harmony("com.n0uur.goatoverip.trial").Patch(play, new HarmonyMethod(typeof(CoopTrial), nameof(FadeFast)));
        }
        new Harmony("com.n0uur.goatoverip.trial").Patch(AccessTools.Method(typeof(RewiredGameplayInputSource), nameof(RewiredGameplayInputSource.GetAdvanceDialogueButtonDown)),
            postfix: new HarmonyMethod(typeof(CoopTrial), nameof(PressAdvance)));
        new Harmony("com.n0uur.goatoverip.trial").Patch(AccessTools.Method(AccessTools.TypeByName("GoatOverIP.Plugin.Runtime.RoomLayout"), "SeedOf", new[] { typeof(Component) }),
            postfix: new HarmonyMethod(typeof(CoopTrial), nameof(NoteDice)));
        new Harmony("com.n0uur.goatoverip.trial").Patch(AccessTools.Method(typeof(TarotCards), nameof(TarotCards.DrawRandomCard)),
            postfix: new HarmonyMethod(typeof(CoopTrial), nameof(NoteNoCard)));
        // Shows two dozen relics one after the other, which takes half a minute.
        new Harmony("com.n0uur.goatoverip.trial").Patch(AccessTools.Method(typeof(UIRelicMenuController), "DoUnlockAnimationMulti"), postfix: new HarmonyMethod(typeof(CoopTrial), nameof(SkipRelics)));
        new Harmony("com.n0uur.goatoverip.trial").Patch(AccessTools.Method(typeof(MMConversation), nameof(MMConversation.Play)), postfix: new HarmonyMethod(typeof(CoopTrial), nameof(NoteLead)));
        // Turns every new tarot card over, and waits for a press after a single one. The cards are unlocked before that.
        foreach (string reveal in new[] { "ShowCardSingle", "ShowCardsMultiple" })
            new Harmony("com.n0uur.goatoverip.trial").Patch(AccessTools.Method(typeof(UITarotCardsMenuController), reveal), postfix: new HarmonyMethod(typeof(CoopTrial), nameof(SkipCards)));
        new Harmony("com.n0uur.goatoverip.trial").Patch(AccessTools.Method(typeof(SimpleSpineAnimator), nameof(SimpleSpineAnimator.Animate), new[] { typeof(string), typeof(int), typeof(bool) }), new HarmonyMethod(typeof(CoopTrial), nameof(NoteRise)));
        var cards = new Harmony("com.n0uur.goatoverip.trial");
        cards.Patch(AccessTools.Method(typeof(UnityEngine.Object), nameof(UnityEngine.Object.Destroy), new[] { typeof(UnityEngine.Object) }), new HarmonyMethod(typeof(CoopTrial), nameof(NoteCardGone)));
        cards.Patch(AccessTools.Method(typeof(PickUp), nameof(PickUp.PickMeUp)), new HarmonyMethod(typeof(CoopTrial), nameof(NoteCardTaken)));
        if (Only("dlc")) PretendWithoutWoolhaven();
        MP.Runtime.StartCoroutine(Run());
    }

    // Reads through story dialogue met on the way, a press every two seconds, each player in turn.
    private static int _replay;
    // Only the way in. Whoever joins again later gets the floor the host is on by then.
    private static bool _replayed;
    private static void ReplaySeed(ref int seed)
    {
        if (!_replayed && BiomeGenerator.Instance == null) seed = _replay;
    }

    // A card on the ground removes itself when its game finds nothing to draw.
    private static void NoteNoCard(PlayerFarming playerFarming, TarotCards.TarotCard __result)
    {
        if (__result == null)
            MP.Log.Info($"[trial] no card to draw: {PlayerFarming.playersCount} of {PlayerFarming.players.Count} players, for {playerFarming}, found {DataManager.Instance.PlayerFoundTrinkets.Count}, unused {TarotCards.GetUnusedFoundTrinkets(playerFarming, false).Count}");
    }

    private static void SkipRelics(UIRelicMenuController __instance, ref IEnumerator __result)
    {
        Traverse.Create(__instance).Field("_canvasGroup").Property("interactable").SetValue(true);
        __result = Enumerable.Empty<object>().GetEnumerator();
    }

    private static void SkipCards(UITarotCardsMenuController __instance, ref IEnumerator __result)
    {
        Traverse.Create(__instance).Field("_canvasGroup").Property("interactable").SetValue(true);
        __result = Enumerable.Empty<object>().GetEnumerator();
    }

    // The Lamb rises from the circle when a crusade ends, not when a guest joins.
    private static bool _rose;
    private static void NoteRise(string Animation) => _rose |= Animation == "warp-in-up";

    private static void NoteCardGone(object __0, MethodBase __originalMethod) => NoteGone(__0 as GameObject, __originalMethod);
    private static void NoteCardTaken(PickUp __instance, MethodBase __originalMethod) => NoteGone(__instance.gameObject, __originalMethod);
    private static void NoteGone(GameObject card, MethodBase by)
    {
        if (card == null || card.GetComponent<Interaction_TarotCard>() == null) return;
        PickUp body = card.GetComponent<PickUp>();
        MP.Log.Info($"[trial] card {card.name} at {card.transform.position} (local {card.transform.localPosition}) goes by {by.DeclaringType.Name}.{by.Name}, magnet={body?.MagnetToPlayer}/{body?.MagnetDistance} player={body?.Player} " +
            $"dark={MMTransition.IsPlaying}: {string.Join(" < ", new System.Diagnostics.StackTrace().GetFrames().Skip(2).Take(9).Select(f => f.GetMethod()?.DeclaringType?.Name + "." + f.GetMethod()?.Name))}");
    }

    // Which dice each script of a room gets, to tell what differs when a room does.
    private static readonly List<string> Dice = new List<string>();
    private static void NoteDice(Component __0, int __result)
    {
        string path = __0.name;
        for (Transform t = __0.transform.parent; t != null; t = t.parent) path = t.name + "/" + path;
        Dice.Add($"{__0.GetType().Name} {path} @{__0.transform.position:F2} = {__result} (room {BiomeGenerator.Instance.CurrentRoom?.Seed}, floor {BiomeGenerator.Instance.Seed})");
    }

    private static void FadeFast(ref float Duration) => Duration /= Speed;

    private static bool _reading;
    private static float _nextPress;
    private static void PressAdvance(ref bool __result)
    {
        if (!_reading || Time.unscaledTime < _nextPress) return;
        _nextPress = Time.unscaledTime + (MP.Options.AutoRole == SessionRole.Host ? 0.6f : 0.8f) / Speed;
        __result = true;
    }

    // Someone may be working on this computer while the two windows are open.
    private static IEnumerator IgnoreInput()
    {
        while (true)
        {
            if (ReInput.isReady) foreach (Controller controller in ReInput.controllers.Controllers) controller.enabled = false;
            yield return null;
        }
    }

    // GOIP_COOP_SPEED=2 runs animations, transitions and the pauses of this trial twice as fast. Network timing stays real.
    private static readonly float Speed = float.TryParse(Environment.GetEnvironmentVariable("GOIP_COOP_SPEED"),
        NumberStyles.Float, CultureInfo.InvariantCulture, out float speed) ? Mathf.Clamp(speed, 1f, 4f) : 1f;
    // At normal speed, for whoever watches the windows.
    private static bool _watchable;
    // The whole time, for whatever must not happen meanwhile and for native timers.
    private static WaitForSecondsRealtime Hold(float seconds) => new WaitForSecondsRealtime(seconds / Speed);
    // At most that long. A longer one ends once both players stand free and nothing is loading or on screen.
    private static CustomYieldInstruction Pause(float seconds) =>
        seconds < 1.5f ? (CustomYieldInstruction)new WaitForSecondsRealtime(Mathf.Max(0.2f, seconds * 0.5f) / Speed) : new Calm(seconds / Speed);

    private sealed class Calm : CustomYieldInstruction
    {
        private const float Long = 0.6f;
        private readonly float _end;
        private float _since = Time.realtimeSinceStartup;
        public Calm(float seconds) => _end = Time.realtimeSinceStartup + seconds;

        public override bool keepWaiting
        {
            get
            {
                float now = Time.realtimeSinceStartup;
                if (!IsCalm) _since = now;
                return now < _end && now - _since < Long;
            }
        }

        private static bool IsFree(PlayerFarming p) => p != null && p.state != null && !p.GoToAndStopping && !p.state.LockStateChanges &&
            p.state.CURRENT_STATE == StateMachine.State.Idle;
        private static bool IsCalm => !MMTransition.IsPlaying && !MP.Runtime.NativeSequencePlaying && !MP.Runtime.SaveSync.PendingWorldLoad &&
            UIMenuBase.ActiveMenus.Count == 0 && IsFree(Local) && IsFree(Remote);
    }
    // The game keeps setting its normal speed. Slow motion and pauses are left alone.
    private void LateUpdate()
    {
        LookAtTransition();
        LookAtScene();
        CountMarker();
        WatchTrip();
        NotePlayed();
        NoteSwings();
        NoteSlowFrame();
        WatchWalkIn();
        WatchRise();
        WatchHead();
        WatchFacing();
        NameCult();
        if (_watchable && Time.timeScale == Speed) Time.timeScale = 1f;
        if (!_watchable && Speed > 1f && !string.IsNullOrEmpty(_role) && Time.timeScale == 1f) Time.timeScale = Speed;
    }

    // The game walks both into a crusade in a close-up, at distance 6.
    private float _walkInFrom = -1f, _walkInFarthest;
    private int _walkInTargets;
    private string _walkInLead, _walkInLook;

    // The head on the box of every dialogue, copies included.
    private readonly List<string> _heads = new List<string>();
    private ConversationObject _headOf;
    private void WatchHead()
    {
        if (!MMConversation.isPlaying || MMConversation.isBark || MMConversation.mmConversation == null || ReferenceEquals(MMConversation.CURRENT_CONVERSATION, _headOf)) return;
        _headOf = MMConversation.CURRENT_CONVERSATION;
        if (_headOf?.Entries == null || _headOf.Entries.Count == 0) return;
        CoopIndicatorIcon head = MMConversation.mmConversation.CoopIndicator;
        string shown = head.LambIconContainer.activeSelf == head.GoatIconContainer.activeSelf ? "nobody" : head.LambIconContainer.activeSelf ? "Lamb" : "Goat";
        _heads.Add($"{_headOf.Entries[0].TermToSpeak}={shown}");
    }

    // Every dialogue of a run with the main player it started with.
    private static readonly List<string> Leads = new List<string>();
    private static void NoteLead(ConversationObject ConversationObject)
    {
        if (ConversationObject?.Entries == null || ConversationObject.Entries.Count == 0 || PlayerFarming.Instance == null || !MP.Runtime.Session.HasRemotePlayers) return;
        Leads.Add($"{ConversationObject.Entries[0].TermToSpeak}={(PlayerFarming.Instance.isLamb ? "Lamb" : "Goat")}");
    }
    private void WatchWalkIn()
    {
        CameraFollowTarget camera = CameraFollowTarget.Instance;
        if (camera != null && BiomeGenerator.Instance != null && !File.Exists(FileName(_role ?? "none", "room")))
        {
            string look = $"bars {LetterBox.IsPlaying} zoom {camera.targetDistance:F0} talk {camera.IN_CONVERSATION} targets {camera.targets.Count} at {PlayerFarming.Location} dark {MMTransition.IsPlaying}";
            if (look != _walkInLook) MP.Log.Info($"[trial] opening: {_walkInLook = look}");
        }
        if (camera == null || !LetterBox.IsPlaying || camera.targetDistance != 6f || BiomeGenerator.Instance == null || File.Exists(FileName(_role ?? "none", "room"))) return;
        if (_walkInFrom < 0f) _walkInFrom = Time.realtimeSinceStartup;
        _walkInFarthest = Mathf.Max(_walkInFarthest, camera.distance);
        _walkInTargets = Mathf.Max(_walkInTargets, camera.targets.Count);
        PlayerFarming shown = camera.targets.Count == 1 ? camera.targets[0]?.gameObject?.GetComponentInParent<PlayerFarming>() : null;
        if (shown != null) _walkInLead = shown.isLamb ? "Lamb" : "Goat";
    }

    // What is on the screen while a scene changes: a picture and every text with the object that shows it.
    private float _transitionAt;
    private int _pictures;
    private void LookAtTransition()
    {
        if (string.IsNullOrEmpty(_role) || !MMTransition.IsPlaying) { _transitionAt = 0f; return; }
        float was = _transitionAt;
        _transitionAt += Time.unscaledDeltaTime;
        if (_pictures >= 12 || !(was < 0.9f && _transitionAt >= 0.9f)) return;
        string name = FileName(_role, "transition" + _pictures++);
        ScreenCapture.CaptureScreenshot(name + ".png");
        File.WriteAllLines(name + ".txt", UnityEngine.Object.FindObjectsOfType<TMPro.TMP_Text>().Where(t => t.isActiveAndEnabled && t.text.Length > 0)
            .Select(t => $"{t.transform.position} '{t.text}' {string.Join("/", Enumerable.Reverse(t.GetComponentsInParent<Transform>()).Select(p => p.name))}")
            .Concat(UnityEngine.Object.FindObjectsOfType<UnityEngine.UI.Text>().Where(t => t.isActiveAndEnabled && t.text.Length > 0)
            .Select(t => $"{t.transform.position} '{t.text}' {string.Join("/", Enumerable.Reverse(t.GetComponentsInParent<Transform>()).Select(p => p.name))}")));
    }

    // One picture of every scene in the tour, from both sides.
    private string _scene;
    private float _sceneAt;
    private void LookAtScene()
    {
        if (_scene == null) return;
        _sceneAt = MP.Runtime.NativeSequencePlaying && !MMTransition.IsPlaying ? _sceneAt + Time.unscaledDeltaTime : 0f;
        if (_sceneAt < 0.7f) return;
        ScreenCapture.CaptureScreenshot(FileName(_role, _scene + ".png"));
        _scene = null;
    }

    private string FileName(string role, string key) => Path.Combine(_dir, role + "." + key);
    private float _lastStep, _nextTrace;
    private readonly Queue<string> _trace = new Queue<string>();
    private string _lastKey = "start";
    // Waiting forever would only leave two idle windows on the screen.
    // With open doors the game lifts everybody up every five seconds. In a fight it does not.
    private bool _fighting;
    private static readonly AccessTools.FieldRef<CoopManager, float> LastLift = AccessTools.FieldRefAccess<CoopManager, float>("AutoReviveBuffer");
    private void Update()
    {
        if (Local != null && Time.unscaledTime >= _nextTrace)
        {
            _nextTrace = Time.unscaledTime + 0.15f;
            _trace.Enqueue($"{Local.transform.position.x:F1},{Local.transform.position.y:F1}/{Local.state.CURRENT_STATE}/{(Local.GoToAndStopping ? "walk" : "")}{(LetterBox.IsPlaying ? "+box" : "")}{(MP.Runtime.CutsceneSync.IsPlaying ? "+scene" : "")}");
            if (_trace.Count > 45) _trace.Dequeue();
        }
        if (_fighting && CoopManager.Instance != null) LastLift(CoopManager.Instance) = Time.time;
        if (_lastStep <= 0f || _lastKey == "pass" || _lastKey == "error" || Time.realtimeSinceStartup - _lastStep < 75f) return;
        Mark("error", $"Nothing happened for 75 s after '{_lastKey}'. Local: {Describe(Local)}. Partner: {Describe(Remote)}.");
    }
    private float _lastFrameAt;
    // Anything from three missing frames on can be seen.
    private void NoteSlowFrame()
    {
        float now = Time.realtimeSinceStartup, took = now - _lastFrameAt;
        if (_lastFrameAt > 0f && took > 0.05f && _role != null)
            MP.Log.Info($"[trial] slow frame: {took * 1000f:F0} ms after '{_lastKey}'{(MMTransition.IsPlaying ? ", changing scene or room" : "")}, focused={Application.isFocused}");
        _lastFrameAt = now;
    }

    private int _marked, _unmarked;
    // The triangle over the Goat's head must not give away one that is not summoned yet.
    private void CountMarker()
    {
        if (MP.Runtime == null || _role == null) return;
        PlayerFarming goat = _host ? Remote : Local;
        if (goat == null || goat.Spine == null || !goat.Spine.GetComponent<MeshRenderer>().forceRenderingOff) return;
        if (goat.CoopIndicatorGoat.activeInHierarchy) _marked++;
        else _unmarked++;
    }

    private IEnumerator CheckMarker()
    {
        yield return new WaitUntil(() => MP.Runtime.Arrival.Over);
        yield return null;
        yield return null;
        bool shown = (_host ? Remote : Local).CoopIndicatorGoat.activeSelf, wanted = SettingsManager.Settings.Accessibility.CoopVisualIndicators;
        MP.Log.Info($"[trial] the unseen Goat had its triangle for {_marked} frames and not for {_unmarked}; now {shown}, setting {wanted}");
        // The very first frame may belong to the game.
        if (_marked > 1 || _unmarked == 0) throw new Exception("The triangle gave the Goat away");
        if (shown != wanted) throw new Exception("The triangle did not come back");
    }

    // Some wait unseen above the room, or asleep, until a player comes close.
    private static string DescribeAmbush(Health enemy)
    {
        var scuttler = enemy.GetComponent<EnemyScuttleSwiper>();
        if (scuttler == null) return "";
        Traverse t = Traverse.Create(scuttler);
        string all = string.Join(" ", new[] { "StartHidden", "DetectPlayerWhileHidden", "HiddenRadius", "HiddenOffset", "HiddenOffsetIsGlobalPosition", "TargetObject", "isRevealed" }.Select(f => $"{f}={t.Field(f).GetValue()}"));
        return $"[{all} seen={scuttler.Spine.GetComponent<MeshRenderer>().enabled} height={scuttler.Spine.transform.localPosition.z:F1} roomActive={GameManager.RoomActive}]";
    }

    private static string DescribeEnemies() => string.Join("; ", Health.team2.Where(h => h != null && h.GetComponent<UnitObject>() != null).Select(h =>
        $"{h.name} hp={h.HP}/{h.totalHP} at {h.transform.position.x:F1},{h.transform.position.y:F1} enabled={h.enabled} active={h.gameObject.activeInHierarchy} invincible={h.invincible} untouchable={h.untouchable} " +
        $"god={h.GodMode} immune={h.ImmuneToPlayer} state={h.state?.CURRENT_STATE} unit={h.GetComponent<UnitObject>().GetType().Name}/{h.GetComponent<UnitObject>().enabled} {DescribeAmbush(h)}")) +
        $" | me {Local.transform.position.x:F1},{Local.transform.position.y:F1} {Local.state.CURRENT_STATE} time={Time.timeScale} frozen={Health.isGlobalTimeFreeze} doors={RoomLockController.DoorsOpen}";
    private static string Describe(PlayerFarming p) => p == null ? "none" : $"{p.state.CURRENT_STATE} hp={p.health.HP} down={p.IsKnockedOut}";

    private void Mark(string key, string value = "ok")
    {
        string path = FileName(_role, key);
        _lastStep = Time.realtimeSinceStartup;
        _lastKey = key;
        File.WriteAllText(path + ".tmp", value);
        File.Move(path + ".tmp", path);
        MP.Log.Info($"[trial] {key}: {value}");
    }
    private bool Partner(string key) => File.Exists(FileName(_partner, key));
    // The other game may still hold the file it just wrote.
    private static string Read(string path)
    {
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var text = new StreamReader(file)) return text.ReadToEnd();
    }

    private string ReadPartner(string key) => Read(FileName(_partner, key));
    private static string Offers() => string.Join(";", Interaction_WeaponSelectionPodium.Podiums
        .Where(p => p != null && p.isActiveAndEnabled && p.Interactable && p.TypeOfWeapon != EquipmentType.None)
        .Select(p => $"{p.transform.position:F1}:{p.Type}:{p.TypeOfWeapon}:{p.LambOnly}:{p.GoatOnly}").OrderBy(x => x));

    private IEnumerator Run()
    {
        // Nested steps run on this stack, so that a failure anywhere is reported.
        var steps = new Stack<IEnumerator>();
        steps.Push(Steps());
        while (steps.Count > 0)
        {
            object next;
            try
            {
                if (!steps.Peek().MoveNext())
                {
                    steps.Pop();
                    continue;
                }
                next = steps.Peek().Current;
                if (next is IEnumerator nested && !(next is CustomYieldInstruction))
                {
                    steps.Push(nested);
                    continue;
                }
            }
            catch (Exception ex)
            {
                Mark("error", ex.ToString());
                yield break;
            }
            yield return next;
        }
    }

    // Each player opens the two cards once. The other sees them, asks for the second, and is free again afterwards.
    private IEnumerator SharedChoices()
    {
        var sync = MP.Runtime.SharedChoice;
        for (int turn = 0; turn < 2; turn++)
        {
            bool chooser = _host == (turn == 0);
            TarotCards.TarotCard picked = null;
            UITarotChoiceOverlayController overlay = null;
            if (chooser)
            {
                overlay = MonoSingleton<UIManager>.Instance.ShowTarotChoice(
                    new TarotCards.TarotCard(TarotCards.Card.Lovers1, 0), new TarotCards.TarotCard(TarotCards.Card.Hearts1, 0));
                overlay.OnTarotCardSelected += card => picked = card;
                yield return new WaitUntil(() => sync.Highlighted == 0);
            }
            else yield return new WaitUntil(() => sync.IsWatching && sync.Highlighted == 0 && Local.state.CURRENT_STATE == StateMachine.State.InActive);
            Mark("cards" + turn, string.Join("|", UnityEngine.Object.FindObjectOfType<UITarotChoiceOverlayController>()
                .GetComponentsInChildren<UITrinketCards>().Select(c => Field<TarotCards.TarotCard>(c, "_drawnCard").CardType.ToString())));
            yield return new WaitUntil(() => Partner("cards" + turn));
            if (ReadPartner("cards" + turn) != Read(FileName(_role, "cards" + turn))) throw new Exception("Different cards");
            if (!chooser)
            {
                // Only the choosing player may take a card.
                Button("_button1").onClick.Invoke();
                yield return null;
                if (!sync.IsWatching) throw new Exception("The watching player took a card");
                // Where a click on each card would land.
                foreach (int index in new[] { 0, 1 })
                {
                    var button = (RectTransform)Button(index == 0 ? "_button1" : "_button2").transform;
                    Canvas canvas = button.GetComponentInParent<Canvas>().rootCanvas;
                    Vector2 middle = RectTransformUtility.WorldToScreenPoint(canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera, button.TransformPoint(button.rect.center));
                    int found = (int)AccessTools.Method(typeof(SharedChoiceSync), "CardAt").Invoke(sync, new object[] { middle });
                    MP.Log.Info($"[trial] a click at {middle:F0} means card {found}, size {button.rect.size:F0}");
                    if (found != index) throw new Exception($"A click on card {index} means {found}");
                }
                sync.Ask(1);
            }
            yield return new WaitUntil(() => sync.Asked == 1);
            if (chooser) MonoSingleton<src.UINavigator.UINavigatorNew>.Instance.NavigateToNew(Button("_button2"));
            yield return new WaitUntil(() => sync.Highlighted == 1);
            Mark("highlight" + turn);
            yield return new WaitUntil(() => Partner("highlight" + turn));
            if (chooser) Button("_button2").onClick.Invoke();
            yield return new WaitUntil(() => UnityEngine.Object.FindObjectOfType<UITarotChoiceOverlayController>() == null);
            yield return Pause(0.5f);
            if (chooser && picked?.CardType != TarotCards.Card.Hearts1) throw new Exception("Wrong card taken");
            if (sync.IsWatching || UIMenuBase.ActiveMenus.Count > 0 || Local.state.CURRENT_STATE == StateMachine.State.InActive)
                throw new Exception($"Still held after the choice: {Local.state.CURRENT_STATE}");
            Mark("chosen" + turn);
            yield return new WaitUntil(() => Partner("chosen" + turn));
        }

        // The host looks at a weapon. The client sees its prompt, keeps moving freely, and it goes away again.
        var podium = Interaction_WeaponSelectionPodium.Podiums.First(p => p != null && p.isActiveAndEnabled && p.TypeOfWeapon != EquipmentType.None && !p.GoatOnly);
        if (_host) podium.IndicateHighlighted(Local);
        else yield return new WaitUntil(() => sync.IsShowingPartnerLook && Local.state.CURRENT_STATE != StateMachine.State.InActive);
        Mark("look");
        yield return new WaitUntil(() => Partner("look"));
        if (_host) podium.EndIndicateHighlighted(Local);
        yield return new WaitUntil(() => !sync.IsShowingPartnerLook);
        Mark("lookAway");
        yield return new WaitUntil(() => Partner("lookAway"));
    }

    private static MMButton Button(string field) =>
        Field<MMButton>(UnityEngine.Object.FindObjectOfType<UITarotChoiceOverlayController>(), field);

    private static bool Only(string part) => Environment.GetEnvironmentVariable("GOIP_COOP_ONLY") == part;

    private IEnumerator Steps()
    {
        LoadEveryClass();
        if (Only("dlc"))
        {
            yield return WoolhavenRules();
            Mark("pass");
            yield break;
        }
        if (Only("menu"))
        {
            yield return Menus();
            yield break;
        }
        // The tour of the rooms and the crusade (GOIP_COOP_ONLY=crusade) need no cult, only two players standing in one.
        if (!Only("rooms") && !Only("crusade") && !Only("ghost") && !Only("trip") && !Only("decor") && !Only("revive") && !Only("death") && !Only("fall") && !Only("views") && !Only("arms") && !Only("heads") && !Only("work") && !Only("visit") && !Only("rejoin") && !Only("escape") && !Only("body")) yield return Base();
        else yield return Meet();
        MP.Log.Info($"[trial] window really at {Screen.mainWindowPosition}, {Screen.width}x{Screen.height}");
        if (Only("work"))
        {
            yield return WatchWork();
            Mark("pass");
            yield break;
        }
        if (Only("views"))
        {
            yield return WatchViews();
            Mark("pass");
            yield break;
        }
        if (Only("body"))
        {
            yield return CarryBodies();
            Mark("pass");
            yield break;
        }
        if (Only("visit"))
        {
            yield return Visits();
            Mark("pass");
            yield break;
        }
        if (Only("trip"))
        {
            yield return Trip();
            yield break;
        }
        if (Only("away"))
        {
            yield return WorkWithoutHost();
            Mark("pass");
            yield break;
        }
        // GOIP_COOP_ONLY=join ends when the Goat has arrived, =cult when both are back from the Temple.
        if (Only("join") || Only("cult") || Only("ceremony") || Only("ritual") || Rites)
        {
            yield return CheckMarker();
            if (Only("cult")) yield return AnnounceRecruit();
            if (Only("cult")) yield return AnnounceItems();
            Mark("pass");
            yield break;
        }
        if (Only("escape")) yield return TwoToLose();
        if (_host) MP.Runtime.CrusadeSync.HostLaunchAuthorizedCrusade(FollowerLocation.Dungeon1_1, "Dungeon1");
        yield return new WaitUntil(() => MP.Runtime.Session.Phase == ConnectionPhase.InGame && MP.Runtime.Session.HasRemotePlayers &&
            BiomeGenerator.Instance != null && BiomeGenerator.Instance.CurrentRoom != null && !MMTransition.IsPlaying && Local != null && Remote != null);
        yield return Pause(2);
        if (!MP.Runtime.SaveSync.IsTemporaryCult) throw new Exception("Not an isolated test cult");
        var biome = BiomeGenerator.Instance;
        Mark("room", $"{biome.Seed}:{biome.CurrentX}:{biome.CurrentY}");
        MP.Log.Info($"[trial] walk-in: camera at most {_walkInFarthest:F1} away, {_walkInTargets} in view, seen for {Time.realtimeSinceStartup - _walkInFrom:F1} s");
        if (_walkInFrom < 0f || _walkInFarthest > 7f) throw new Exception($"No close-up at the start of the crusade: {_walkInFarthest:F1} away with {_walkInTargets} in view");
        if (_walkInLead != "Lamb") throw new Exception($"The walk-in shows {_walkInLead ?? "nobody"}");
        yield return new WaitUntil(() => Partner("room"));
        Mark("start", $"{Local.state.CURRENT_STATE} scale={Time.timeScale} offers={Offers()} doors={Door.Doors.Count}");
        yield return new WaitUntil(() => MMRoomGeneration.GenerateRoom.Instance.GeneratedDecorations && !MMTransition.IsPlaying);
        yield return Pause(2f);
        yield return CompareLayout("layout");
        yield return Settled();
        int initial = Inventory.GetItemQuantity(InventoryItem.ITEM_TYPE.LOG);
        Mark("initial", initial.ToString());
        yield return new WaitUntil(() => Partner("initial"));
        if (!_host) Inventory.ChangeItemQuantity(InventoryItem.ITEM_TYPE.LOG, 3);
        yield return new WaitUntil(() => Inventory.GetItemQuantity(InventoryItem.ITEM_TYPE.LOG) >= initial + 3);
        yield return Pause(0.4f);
        if (Inventory.GetItemQuantity(InventoryItem.ITEM_TYPE.LOG) != initial + 3) throw new Exception("Duplicated change");
        Mark("quantity", (initial + 3).ToString());
        yield return new WaitUntil(() => Partner("quantity"));
        if (!_host)
        {
            Inventory.items.RemoveAll(item => item.type == (int)InventoryItem.ITEM_TYPE.LOG);
            MP.Runtime.RequestResyncFromHost();
            yield return new WaitUntil(() => Inventory.GetItemQuantity(InventoryItem.ITEM_TYPE.LOG) == initial + 3);
        }
        Mark("resynced", Inventory.GetItemQuantity(InventoryItem.ITEM_TYPE.LOG).ToString());
        yield return new WaitUntil(() => Partner("resynced"));
        yield return new WaitUntil(() => !MP.Runtime.NativeSequencePlaying && Time.timeScale > 0 && Offers().Length > 0);
        yield return Pause(1);
        Mark("offers", Offers());
        yield return new WaitUntil(() => Partner("offers"));
        if (Offers() != ReadPartner("offers")) throw new Exception("Different podiums");
        if (Only("rooms"))
        {
            _reading = true;
            yield return Tour();
            Mark("pass");
            yield break;
        }
        _replayed = true;
        // From here on every dialogue is closed on purpose.
        _reading = false;
        yield return SharedChoices();
        if (Only("choices"))
        {
            Mark("pass");
            yield break;
        }
        if (Only("escape"))
        {
            yield return EscapeTogether();
            Mark("pass");
            yield break;
        }

        if (_host)
        {
            var scene = new SimpleCutscene.CutsceneScene("CoopTrial");
            scene.Scene.Add(new SimpleCutscene.CutsceneObject(SimpleCutscene.CutsceneObject.TypeOfScene.Conversation)
            {
                Entries = new List<ConversationEntry> { new ConversationEntry(Local.gameObject, "Conversation_NPC/FollowerSpawn/Line1", "") }
            });
            var sequence = Local.gameObject.AddComponent<SimpleCutscene>();
            sequence.Cutscene.Add(scene);
            sequence.Play();
        }
        yield return new WaitUntil(() => MMConversation.isPlaying && LetterBox.IsPlaying && Local.state.CURRENT_STATE == StateMachine.State.InActive);
        Mark("dialogue", MMConversation.CURRENT_CONVERSATION.Entries[0].TermToSpeak);
        yield return new WaitUntil(() => Partner("dialogue"));
        yield return Pause(1.2f);
        if (_host) MMConversation.mmConversation.CloseImmediately();
        yield return new WaitUntil(() => !MMConversation.isPlaying && !LetterBox.IsPlaying && Local.state.CURRENT_STATE != StateMachine.State.InActive);
        Mark("released");
        yield return new WaitUntil(() => Partner("released"));

        var door = Door.Doors.Where(d => d != null && d.isActiveAndEnabled && d.RoomLockController != null &&
            d.RoomLockController.isActiveAndEnabled).OrderBy(d => d.direction).First().RoomLockController;
        if (_host) { door.ForcedLocked = true; door.DoorUp(); }
        yield return new WaitUntil(() => !door.Open && door.ForcedLocked && door.BlockingCollider.activeSelf);
        if (_host)
        {
            var closedExit = Door.Doors.First(d => d.RoomLockController == door);
            AccessTools.Method(typeof(Door), "OnTriggerEnter2D").Invoke(closedExit, new object[] { Local.circleCollider2D });
            if (MP.Runtime.CrusadeSync.ActiveRoomWait.Active || MMTransition.IsPlaying)
                throw new Exception("Locked door accepted a traversal");
        }
        Mark("closed");
        yield return new WaitUntil(() => Partner("closed"));
        if (_host) { door.ForcedLocked = false; door.DoorDown(true); }
        yield return new WaitUntil(() => door.Open && !door.ForcedLocked && !door.BlockingCollider.activeSelf);
        Mark("opened");
        yield return new WaitUntil(() => Partner("opened"));
        if (_host) door.DoorUp();
        yield return new WaitUntil(() => !door.Open);
        Mark("relocked");
        yield return new WaitUntil(() => Partner("relocked"));

        foreach (bool curse in new[] { false, true })
        foreach (bool lamb in new[] { true, false })
        {
            string who = (lamb ? "lamb" : "goat") + (curse ? "Curse" : "");
            var kind = curse ? Interaction_WeaponSelectionPodium.Types.Curse : Interaction_WeaponSelectionPodium.Types.Weapon;
            if (lamb == _host)
            {
                var podium = Interaction_WeaponSelectionPodium.Podiums.First(p => p != null && p.isActiveAndEnabled && p.Interactable &&
                    p.Type == kind && p.TypeOfWeapon != EquipmentType.None && !(lamb ? p.GoatOnly : p.LambOnly));
                Vector3 target = podium.transform.position + podium.ActivatorOffset;
                Local.transform.position = target;
                CameraFollowTarget.Instance.SnapTo(target);
                Mark(who + "Target", podium.TypeOfWeapon.ToString());
                yield return new WaitUntil(() => Local.interactor.CurrentInteraction == podium);
                yield return new WaitUntil(() => Partner(who + "Focus"));
                Mark(who + "Dispatch", $"native={podium.GetType().Name} position={Local.transform.position:F1}");
                AccessTools.Method(typeof(Interactor), "Interact").Invoke(Local.interactor, new object[] { podium });
            }
            else
            {
                yield return new WaitUntil(() => Partner(who + "Target"));
                Mark(who + "Focus");
            }
            PlayerFarming wearer = lamb == _host ? Local : Remote;
            yield return new WaitUntil(() => (curse ? wearer.currentCurse : wearer.currentWeapon) != EquipmentType.None && !wearer.GoToAndStopping);
            yield return Pause(1.5f);
            if (lamb == _host) Local.transform.position = new Vector3(lamb ? -2f : 2f, -3f, 0f);
            Mark(who, (curse ? wearer.currentCurse : wearer.currentWeapon).ToString());
            yield return new WaitUntil(() => Partner(who));
        }
        if (!_host) MP.Runtime.RequestResyncFromHost();
        yield return Pause(1);
        if (Local.currentWeapon == EquipmentType.None || Remote.currentWeapon == EquipmentType.None)
            throw new Exception("Resync lost a loadout");
        Mark("loadouts", string.Join(";", PlayerFarming.players.OrderBy(p => p.playerID)
            .Select(p => $"{p.playerID}:{p.currentWeapon}:{p.currentWeaponLevel}:{p.currentCurse}:{p.currentCurseLevel}")));
        yield return new WaitUntil(() => Partner("loadouts") && RoomLockController.DoorsOpen);
        var previous = biome.CurrentRoom;
        var exit = Door.Doors.First(d => d != null && d.isActiveAndEnabled && d.RoomLockController != null &&
            d.RoomLockController.Open && !d.RequiresUnlocking && d.ConnectionType != MMRoomGeneration.GenerateRoom.ConnectionTypes.Entrance);
        Mark("exit", $"{exit.direction}:{exit.ConnectionType}");
        yield return new WaitUntil(() => Partner("exit"));
        if (!_host) AccessTools.Method(typeof(Door), "OnTriggerEnter2D").Invoke(exit, new object[] { Local.circleCollider2D });
        yield return new WaitUntil(() => MP.Runtime.CrusadeSync.ActiveRoomWait.Active);
        Mark("countdown");
        yield return new WaitUntil(() => Partner("countdown"));
        // Waits as long as it takes: nobody is pulled along.
        yield return new WaitForSecondsRealtime(4f);
        if (MMTransition.IsPlaying || biome.CurrentRoom != previous) throw new Exception("Left without the partner");
        // The partner says no.
        if (_host) MP.Runtime.CrusadeSync.DeclineRoom();
        yield return new WaitUntil(() => !MP.Runtime.CrusadeSync.ActiveRoomWait.Active);
        if (MMTransition.IsPlaying || biome.CurrentRoom != previous) throw new Exception("Cancellation left the room");
        Mark("cancelled");
        yield return new WaitUntil(() => Partner("cancelled"));
        if (_host) AccessTools.Method(typeof(Door), "OnTriggerEnter2D").Invoke(exit, new object[] { Local.circleCollider2D });
        else
        {
            yield return new WaitUntil(() => MP.Runtime.CrusadeSync.ActiveRoomWait.Active);
            AccessTools.Method(typeof(Door), "OnTriggerEnter2D").Invoke(exit, new object[] { Local.circleCollider2D });
        }
        yield return new WaitUntil(() => biome.CurrentRoom != null && biome.CurrentRoom != previous && !MMTransition.IsPlaying);
        Mark("next", $"{biome.Seed}:{biome.CurrentX}:{biome.CurrentY}");
        yield return new WaitUntil(() => Partner("next"));
        yield return Arrive(biome, 0);
        if (Only("rejoin"))
        {
            yield return ComeBackTwice();
            Mark("pass");
            yield break;
        }
        _reading = true;
        yield return Clear(biome, 0);
        if (Only("death"))
        {
            yield return DieAlone();
            yield break;
        }
        if (Only("fall"))
        {
            yield return DieTogether();
            yield break;
        }
        if (Only("heads"))
        {
            yield return StompHead(biome);
            Mark("pass");
            yield break;
        }
        if (Only("arms"))
        {
            yield return Arms(biome);
            Mark("pass");
            yield break;
        }
        if (Only("decor"))
        {
            yield return Decor(biome);
            yield break;
        }
        // GOIP_COOP_ONLY=ghost ends after the first fight, in which every death on the client gets stuck.
        if (Only("ghost"))
        {
            if (!_host) yield return StuckBodiesGo();
            if (!_host && Application.platform == RuntimePlatform.OSXPlayer) yield return BrokenFrameTimer();
            Mark("pass");
            yield break;
        }
        // The scene this trial made up runs on the host alone. The copy on the client names its speakers and has no lead.
        Leads.Clear();
        _fighting = true;
        yield return Revive(hostFalls: false);
        yield return Revive(hostFalls: true);
        _fighting = false;
        yield return SlowMotion(hostAims: false);
        yield return SlowMotion(hostAims: true);
        if (Only("revive"))
        {
            Mark("pass");
            yield break;
        }
        yield return WalkTo(biome, room => room.N_Room?.ConnectionType == MMRoomGeneration.GenerateRoom.ConnectionTypes.NextLayer);
        yield return ChooseBossFloor(biome);
        yield return Rejoin();
        biome = BiomeGenerator.Instance;
        yield return WalkTo(biome, room => room.IsBoss);
        yield return Boss(biome);
        _fighting = true;
        yield return Fall();
        Mark("pass");
    }

    private static T Field<T>(object owner, string name) => (T)AccessTools.Field(owner.GetType(), name).GetValue(owner);
    private static List<FollowerRecruit> Newcomers() => UnityEngine.Object.FindObjectsOfType<FollowerRecruit>()
        .Where(r => r.Follower?.Brain?.Info != null).OrderBy(r => r.Follower.Brain.Info.ID).ToList();
    private static string Roster() => string.Join(";", DataManager.Instance.Followers.OrderBy(f => f.ID)
        .Select(f => $"{f.ID}:{f.Name}:{f.SkinName}:{f.SkinColour}:{f.SkinVariation}:{string.Join(",", f.Traits.OrderBy(x => x))}"));

    private IEnumerator Meet()
    {
        _reading = true;
        for (float quiet = 0f; quiet < 1f;)
        {
            yield return null;
            bool ready = MP.Runtime.Session.Phase == ConnectionPhase.InGame && MP.Runtime.Session.HasRemotePlayers && PlayerFarming.Location == FollowerLocation.Base &&
                !MMTransition.IsPlaying && Local != null && Remote != null && !MP.Runtime.NativeSequencePlaying;
            var prompt = UnityEngine.Object.FindObjectOfType<UIDifficultySelectorOverlayController>();
            if (prompt != null && !prompt.IsShowing && !prompt.IsHiding) AccessTools.Method(prompt.GetType(), "SelectDifficulty").Invoke(prompt, new object[] { 2 });
            quiet = ready && UIMenuBase.ActiveMenus.Count == 0 ? quiet + Time.unscaledDeltaTime : 0f;
        }
        ReportDifficulty();
        Mark("met");
        yield return new WaitUntil(() => Partner("met"));
    }

    private static bool _difficultyTold;

    // What the game makes harder or easier for two.
    private static void ReportDifficulty()
    {
        string Numbers(DifficultyData data) => string.Join(" ", typeof(DifficultyData).GetFields().Where(field => field.DeclaringType == typeof(DifficultyData)).Select(field => $"{field.Name}={field.GetValue(data)}"));
        MP.Log.Info($"[trial] difficulty in use, coop {CoopManager.CoopActive}: {Numbers(DifficultyManager.CurrentDifficultyData)}");
        if (_difficultyTold) return;
        _difficultyTold = true;
        foreach (DifficultyData data in Resources.LoadAll<DifficultyData>("Data/Difficulty Data")) MP.Log.Info($"[trial] difficulty {data.name}: {Numbers(data)}");
    }

    // Now and then the game never offers a newcomer to the one next to them. This is everything it looks at.
    private string WhyNoPrompt(Interaction item)
    {
        Interactor hand = Local.interactor;
        var seen = (HashSet<Interaction>)AccessTools.Field(typeof(Interactor), "allVisibleInteractions").GetValue(null);
        string others = string.Join(",", seen.Where(one => one != null && Vector3.Distance(one.transform.position, Local.transform.position) < one.ActivateDistance)
            .Select(one => $"{one.GetType().Name}/{one.PriorityWeight}/'{one.Label}'"));
        return $"No prompt for the newcomer: on={hand.isActiveAndEnabled} onScreen={Local.IsPlayerWithinScreenView()} culling={Interactor.UseInteractionCulling} visible={seen.Contains(item)} active={item.isActiveAndEnabled} " +
            $"interactable={item.Interactable} label='{item.Label}' activating={Traverse.Create(item).Field("Activating").GetValue<bool>()} triggered={Traverse.Create(item).Field("triggered").GetValue<bool>()} " +
            $"distance={Vector3.Distance(item.transform.position + item.ActivatorOffset, Local.transform.position):F2} of {item.ActivateDistance} me={Local.transform.position} it={item.transform.position} " +
            $"mine={hand.CurrentInteraction} partner={Remote.interactor?.CurrentInteraction} ready={AccessTools.Method(typeof(Interactor), "IsInStateToInteract").Invoke(hand, null)} state={Local.state.CURRENT_STATE} " +
            $"walking={PlayerFarming.AnyPlayerGotoAndStopping()} bars={LetterBox.IsPlaying} carries={Local.PickedUpFollower} places={PlacementObject.Instance != null} near={others}";
    }

    // Both players indoctrinate a different newcomer at the same time, and one builds while the other's menu is open.
    private IEnumerator Base()
    {
        yield return new WaitUntil(() => MP.Runtime.Session.Phase == ConnectionPhase.InGame && MP.Runtime.Session.HasRemotePlayers &&
            PlayerFarming.Location == FollowerLocation.Base && !MMTransition.IsPlaying && Local != null && Remote != null);
        yield return Pause(3);
        if (!MP.Runtime.SaveSync.IsTemporaryCult) throw new Exception("Not an isolated test cult");
        Mark("base");
        yield return new WaitUntil(() => Partner("base"));

        // A new cult asks the host, and only the host, how hard it should be.
        if (_host)
        {
            UIDifficultySelectorOverlayController prompt = null;
            yield return new WaitUntil(() => (prompt = UnityEngine.Object.FindObjectOfType<UIDifficultySelectorOverlayController>()) != null);
            yield return Pause(1.5f);
            AccessTools.Method(prompt.GetType(), "SelectDifficulty").Invoke(prompt, new object[] { 2 });
        }
        yield return new WaitUntil(() =>
        {
            if (!_host && UnityEngine.Object.FindObjectOfType<UIDifficultySelectorOverlayController>() != null) throw new Exception("The client was asked too");
            return DataManager.Instance.MetaData.Difficulty == 2 && !LetterBox.IsPlaying;
        });
        if (DifficultyManager.PrimaryDifficulty != DifficultyManager.Difficulty.Hard) throw new Exception("Difficulty is " + DifficultyManager.PrimaryDifficulty);
        Mark("difficulty", DifficultyManager.PrimaryDifficulty.ToString());
        yield return new WaitUntil(() => Partner("difficulty"));

        // The Lamb summons the Goat as soon as that question is answered: once, in full and on both screens. At normal speed, to be seen.
        _watchable = true;
        MeshRenderer goat = (_host ? Remote : Local).Spine.GetComponent<MeshRenderer>();
        bool hidden = goat.forceRenderingOff;
        MP.Runtime.StartCoroutine(FilmArrival(_host ? Remote : Local, _host ? Local : Remote));
        for (float end = Time.realtimeSinceStartup + 40f; !MP.Runtime.Arrival.Over;)
        {
            if (Time.realtimeSinceStartup > end) throw new Exception("The Goat never arrives");
            yield return null;
        }
        if (_cutShort != null) throw new Exception("Stopped before its end: " + _cutShort);
        if (!_host && _rose) throw new Exception("The Lamb rose from the circle on the guest's screen");
        if (MP.Runtime.Arrival.Shown != 1 || !hidden || !goat.enabled || goat.forceRenderingOff)
            throw new Exception($"The Goat's entrance: shown {MP.Runtime.Arrival.Shown} times, hidden before={hidden}, visible after={goat.enabled && !goat.forceRenderingOff}, own state={Local.state.CURRENT_STATE}");
        _watchable = false;
        Mark("arrived");
        yield return new WaitUntil(() => Partner("arrived"));
        if (Only("join"))
        {
            yield return Hud();
            yield break;
        }

        if (_host)
        {
            DataManager.Instance.InTutorial = true;
            for (int i = 0; i < 2; i++)
                FollowerManager.CreateNewRecruit(FollowerInfo.NewCharacter(FollowerLocation.Base), NotificationCentre.NotificationType.NewRecruit);
        }
        Vector3 portal = BiomeBaseManager.Instance.RecruitSpawnLocation.transform.position;
        Local.transform.position = portal + new Vector3(_host ? -3f : 3f, -2f);
        CameraFollowTarget.Instance.SnapTo(Local.transform.position);
        yield return new WaitUntil(() => Newcomers().Count == 2 && Newcomers().All(r => r.Interactable));
        List<FollowerRecruit> waiting = Newcomers();
        Mark("newcomers", string.Join(",", waiting.Select(r => r.Follower.Brain.Info.ID)));
        yield return new WaitUntil(() => Partner("newcomers"));

        // The client reaches for the host's newcomer first and must not get it.
        if (!_host)
        {
            yield return new WaitUntil(() => Partner("menu"));
            Local.transform.position = waiting[0].transform.position;
            yield return Pause(1.5f);
            if (Local.interactor.CurrentInteraction == waiting[0]) throw new Exception("Both players can take the same newcomer");
        }
        FollowerRecruit mine = waiting[_host ? 0 : 1];
        int id = mine.Follower.Brain.Info.ID;
        Local.transform.position = mine.transform.position + new Vector3(0f, -0.5f);
        // Trees and rubble are strewn about anew in every cult, and may offer themselves first.
        foreach (Interaction other in FindObjectsOfType<Interaction>())
            if (!(other is FollowerRecruit) && (other is Interaction_PlayerClearRubble || other is Interaction_WoodcuttingRubble) && Vector3.Distance(other.transform.position, mine.transform.position) < 5f) other.enabled = false;
        CameraFollowTarget.Instance.SnapTo(Local.transform.position);
        yield return Within(20f, () => Local.interactor.CurrentInteraction == mine, () => WhyNoPrompt(mine));
        MP.Log.Info($"[trial] asks for newcomer {id}: focus {MP.Runtime.InteractionSync.LocalFocus.Component}, partner {MP.Runtime.InteractionSync.RemoteFocus.Component}, state {Local.state.CURRENT_STATE}, walking {PlayerFarming.AnyPlayerGotoAndStopping()}, black bars {LetterBox.IsPlaying}, scene {MP.Runtime.NativeSequencePlaying}");
        AccessTools.Method(typeof(Interactor), "Interact").Invoke(Local.interactor, new object[] { mine });
        float started = Time.realtimeSinceStartup;
        UIFollowerIndoctrinationMenuController menu = null;
        while (menu == null)
        {
            if (MMConversation.isPlaying && Time.realtimeSinceStartup - started > 2f) MMConversation.mmConversation.CloseImmediately();
            menu = UnityEngine.Object.FindObjectOfType<UIFollowerIndoctrinationMenuController>();
            yield return Pause(0.2f);
        }
        Mark("menu", id.ToString());
        yield return new WaitUntil(() => Partner("menu"));
        yield return Pause(1.5f);
        if (menu == null) throw new Exception("The partner's menu closed this one");
        if (Time.timeScale == 0f) throw new Exception("A private menu stopped the world");
        Mark("together");
        yield return new WaitUntil(() => Partner("together"));

        var input = Field<MMInputField>(menu, "_nameInputField");
        input.text = _host ? "Hostling" : "Goatling";
        AccessTools.Method(menu.GetType(), "OnNameEndedEditing").Invoke(menu, new object[] { input.text });
        if (!_host)
        {
            Field<MMButton>(menu, "_acceptButton").onClick.Invoke();
            yield return new WaitUntil(() => DataManager.Instance.Followers.Any(f => f.ID == id));
            Mark("goatDone", id.ToString());
        }
        else
        {
            // The host's menu stays open while the client finishes, so nothing may depend on both closing together.
            yield return new WaitUntil(() => Partner("goatDone") && DataManager.Instance.Followers.Any(f => f.Name == "Goatling"));
            if (menu == null) throw new Exception("The client's indoctrination closed the host's menu");
            Field<MMButton>(menu, "_acceptButton").onClick.Invoke();
        }
        yield return new WaitUntil(() => DataManager.Instance.Followers.Count == 2 && DataManager.Instance.Followers_Recruit.Count == 0);
        yield return CloseMenus();
        yield return Hold(3f);
        yield return CloseMenus();
        foreach (FollowerInfo info in DataManager.Instance.Followers)
            if (FollowerManager.FindFollowerByID(info.ID) == null) throw new Exception($"No body for follower {info.Name}");
        if (Newcomers().Count != 0) throw new Exception("A newcomer is still waiting");
        Mark("roster", Roster());
        yield return new WaitUntil(() => Partner("roster"));

        // Client builds; the building must exist once, under the same ID.
        int before = DataManager.Instance.BaseStructures.Count(s => s.Type == StructureBrain.TYPES.DECORATION_TREE);
        if (!_host)
            StructureManager.BuildStructure(FollowerLocation.Base, StructuresData.GetInfoByType(StructureBrain.TYPES.DECORATION_TREE, 0),
                portal + new Vector3(4f, -4f), Vector2Int.one);
        yield return new WaitUntil(() => DataManager.Instance.BaseStructures.Count(s => s.Type == StructureBrain.TYPES.DECORATION_TREE) > before);
        yield return Hold(2f);
        Mark("built", string.Join(",", DataManager.Instance.BaseStructures.Where(s => s.Type == StructureBrain.TYPES.DECORATION_TREE).Select(s => s.ID).OrderBy(x => x)));
        yield return new WaitUntil(() => Partner("built"));

        // Story flags and counters changed on both sides at once.
        DataManager.Instance.STATS_Sacrifices += _host ? 2 : 3;
        if (_host) DataManager.Instance.SozoIntro = true; else DataManager.Instance.MidasIntro = true;
        yield return new WaitUntil(() => DataManager.Instance.STATS_Sacrifices == 5 && DataManager.Instance.SozoIntro && DataManager.Instance.MidasIntro);
        yield return Pause(1.5f);
        yield return Temple();
        Mark("cult", $"{DataManager.Instance.STATS_Sacrifices}:{Roster()}:{DataManager.Instance.CurrentDayIndex}");
        yield return new WaitUntil(() => Partner("cult"));
    }

    // The first one waits at the door. A partner who says no keeps both outside, a partner who comes takes both in.
    private IEnumerator Temple()
    {
        var sync = MP.Runtime.SplitLocationSync;
        // This young cult has not built its Temple yet. Other places have a door to it as well, so only the one that comes with it counts.
        if (_host)
            StructureManager.BuildStructure(FollowerLocation.Base, StructuresData.GetInfoByType(StructureBrain.TYPES.TEMPLE, 0), Local.transform.position + new Vector3(0f, 9f), new Vector2Int(5, 5));
        EnterBuilding door = null;
        for (float end = Time.realtimeSinceStartup + 20f; door == null;)
        {
            if (Time.realtimeSinceStartup > end)
                throw new Exception("The Temple has no door: " + string.Join(", ", UnityEngine.Object.FindObjectsOfType<EnterBuilding>(true).Select(d => $"{d.transform.root.name}/{d.transform.parent?.name}/{d.name} to {d.Destination} active={d.isActiveAndEnabled}")));
            yield return null;
            door = UnityEngine.Object.FindObjectsOfType<EnterBuilding>(false).FirstOrDefault(d => d.Destination == FollowerLocation.Church);
        }
        // This trial cut the newcomers' dialogue short, which leaves its letterbox behind.
        LetGo();
        yield return new WaitUntil(() => !MMTransition.IsPlaying && !MP.Runtime.NativeSequencePlaying && UIMenuBase.ActiveMenus.Count == 0 && Local.state.CURRENT_STATE != StateMachine.State.InActive);
        // The hint under this player names a key.
        MMControlPrompt hint = Local.indicator.primaryControlPrompt;
        string key = string.Concat(hint.GetComponentsInChildren<TMPro.TMP_Text>(false).Select(t => t.text));
        if (key.Length == 0 || key == "\uE902") MP.Log.Info($"[trial] hint: '{key}'");
        if (key.Length == 0) throw new Exception("The hint under this player is empty");
        // Followers look at the same player on both screens.
        yield return Hold(3f);
        string faces = string.Join(" ", FollowerManager.FollowersAtLocation(FollowerLocation.Base).Where(f => f != null && f.Brain != null).OrderBy(f => f.Brain.Info.ID)
            .Select(f => $"{f.Brain.Info.ID}:{f.Brain.CurrentTaskType}:{(f.Spine.Skeleton.ScaleX < 0f ? "right" : "left")}"));
        Mark("faces", faces);
        yield return new WaitUntil(() => Partner("faces"));
        if (faces != ReadPartner("faces")) throw new Exception($"Followers are turned differently: {faces} <> {ReadPartner("faces")}");
        // A door that nobody stands in opens for visits a frame after it appears.
        for (float end = Time.realtimeSinceStartup + 10f; !Traverse.Create(door).Field("_doorInitialized").GetValue<bool>(); )
        {
            if (Time.realtimeSinceStartup > end) throw new Exception("The Temple door does not work");
            yield return null;
        }
        MP.Log.Info($"[trial] door: {door.name} at {door.transform.position} used={Traverse.Create(door).Field("_triggered").GetValue<bool>()} collider={Local.circleCollider2D} state={Local.state.CURRENT_STATE} partner={MP.Runtime.Session.GetPrimaryRemote()?.Location} body={PlayerFarming.IsAnyPlayerCarryingBody()}");
        if (Rites)
        {
            yield return Gather();
            yield return Injuries();
        }
        Mark("templeReady");
        yield return new WaitUntil(() => Partner("templeReady"));
        if (_host) AccessTools.Method(typeof(EnterBuilding), "OnTriggerEnter2D").Invoke(door, new object[] { Local.circleCollider2D });
        yield return new WaitUntil(() => sync.Temple.ActiveProposal != null);
        Mark("templeAsked");
        yield return new WaitUntil(() => Partner("templeAsked"));
        if (!_host) sync.RespondToTempleProposal(false);
        yield return new WaitUntil(() => sync.Temple.ActiveProposal == null);
        yield return new WaitForSecondsRealtime(2f);
        if (PlayerFarming.Location != FollowerLocation.Base || MMTransition.IsPlaying) throw new Exception("Went to the Temple after a no");
        Mark("templeDeclined");
        yield return new WaitUntil(() => Partner("templeDeclined"));
        if (_host) AccessTools.Method(typeof(EnterBuilding), "OnTriggerEnter2D").Invoke(door, new object[] { Local.circleCollider2D });
        yield return new WaitUntil(() => sync.Temple.ActiveProposal != null);
        Mark("templeAgain");
        yield return new WaitUntil(() => Partner("templeAgain"));
        if (!_host) AccessTools.Method(typeof(EnterBuilding), "OnTriggerEnter2D").Invoke(door, new object[] { Local.circleCollider2D });
        yield return new WaitUntil(() => PlayerFarming.Location == FollowerLocation.Church && !MMTransition.IsPlaying);
        Mark("temple");
        yield return new WaitUntil(() => Partner("temple"));
        if (Only("ceremony")) yield return Ceremonies();
        else if (Only("ritual")) yield return Rituals();
        else if (Rites) yield return EveryRite();
        else
        {
            yield return AltarMenu(hostOpens: true);
            yield return AltarMenu(hostOpens: false);
        }
        if (Only("cult")) yield return MenusBehindAltar(hostOpens: true);
        if (Only("cult")) yield return MenusBehindAltar(hostOpens: false);
        yield return Pause(2f);
        EnterBuilding way = UnityEngine.Object.FindObjectsOfType<EnterBuilding>(false).First(d => d.Destination == FollowerLocation.Base);
        AccessTools.Method(typeof(EnterBuilding), "OnTriggerEnter2D").Invoke(way, new object[] { Local.circleCollider2D });
        yield return new WaitUntil(() => PlayerFarming.Location == FollowerLocation.Base && !MMTransition.IsPlaying);
        Mark("templeLeft");
        yield return new WaitUntil(() => Partner("templeLeft"));
    }

    // Pictures of the Goat's entrance, and what both bodies play meanwhile.
    private string _cutShort;
    private IEnumerator FilmArrival(PlayerFarming goat, PlayerFarming lamb)
    {
        float start = Time.realtimeSinceStartup, next = 0f, done = 1f;
        string own = null;
        string last = null;
        foreach (string name in new[] { "spawn-goat", "respawn-fast-goat", "revived-goat", "revived" })
            MP.Log.Info($"[trial] {name} takes {goat.Spine.Skeleton.Data.FindAnimation(name)?.Duration:F2} s");
        Func<PlayerFarming, string> plays = who => $"{who.Spine.AnimationState?.GetCurrent(0)?.Animation?.Name}/{who.state.CURRENT_STATE}/{(who.Spine.GetComponent<MeshRenderer>().enabled ? "on" : "off")}/{(who.Spine.GetComponent<MeshRenderer>().forceRenderingOff ? "hidden" : "seen")}/a={who.Spine.skeleton.A:F1}/x{who.Spine.timeScale:F1}";
        while (Time.realtimeSinceStartup - start < 9f && goat != null && lamb != null)
        {
            float at = Time.realtimeSinceStartup - start;
            string now = $"goat {plays(goat)} lamb {plays(lamb)}";
            Spine.TrackEntry track = (_host ? lamb : goat).Spine.AnimationState?.GetCurrent(0);
            bool ends = own != null && track?.Animation?.Name != own;
            if (ends && done < 0.97f) _cutShort = $"{own} at {done:P0}";
            if (lamb.Spine.AnimationState?.GetCurrent(0)?.Animation?.Name == "spawn-goat" && !lamb.Spine.GetComponent<MeshRenderer>().enabled) _cutShort = "the Lamb, who is not to be seen,";
            own = track?.Animation?.Name == (_host ? "spawn-goat" : "respawn-fast-goat") ? track.Animation.Name : null;
            if (own != null) done = track.TrackTime / track.Animation.Duration;
            if (now != last) MP.Log.Info($"[trial] film {at:F2}: {last = now}");
            if (at >= next)
            {
                ScreenCapture.CaptureScreenshot(FileName(_role, $"film{next:F2}.png"));
                next += 0.25f;
            }
            yield return null;
        }
    }

    private IEnumerator Picture(string name)
    {
        yield return new WaitForSecondsRealtime(0.8f);
        ScreenCapture.CaptureScreenshot(FileName(_role, "hud-" + name + ".png"));
        yield return new WaitForSecondsRealtime(0.4f);
        Mark("pictured-" + name);
        yield return new WaitUntil(() => Partner("pictured-" + name));
    }

    // The arrow, a notification, a question, and one thing that both want at the same moment.
    private IEnumerator Hud()
    {
        _watchable = true;
        yield return new WaitUntil(() => !LetterBox.IsPlaying && !MP.Runtime.NativeSequencePlaying && Local.state.CURRENT_STATE == StateMachine.State.Idle);
        foreach (int action in new[] { 9, 68, 67, 66 })
            MP.Log.Info($"[trial] action {action}: " + string.Join(", ", Local.rewiredPlayer.controllers.maps.ElementMapsWithAction(action, false).Select(m => $"{m.controllerMap.controllerType}/{m.controllerMap.categoryId} '{m.elementIdentifierName}'")));
        if (!MP.Runtime.Hud.Ready) throw new Exception("The game's prompt could not be copied");
        yield return Picture("plain");

        Vector3 home = Local.transform.position;
        if (!_host) Local.transform.position = home + new Vector3(20f, -6f);
        for (float end = Time.realtimeSinceStartup + 6f; ;)
        {
            var pointer = Field<UnityEngine.UI.Image>(HUD_Manager.Instance, PlayerFarming.players[0] == Remote ? "_playerOneWidget" : "_playerTwoWidget");
            if (pointer.gameObject.activeInHierarchy) break;
            if (Time.realtimeSinceStartup > end)
            {
                ScreenCapture.CaptureScreenshot(FileName(_role, "hud-arrow.png"));
                yield return new WaitForSecondsRealtime(0.4f);
                throw new Exception($"Nothing points to the partner: {string.Join("; ", PlayerFarming.players.Select(p => $"{p.name} at {p.transform.position:F1} on screen={p.IsPlayerWithinScreenView(out Vector3 at)} {at:F0}"))} of {Screen.width}x{Screen.height}, " +
                    $"camera {CameraManager.instance.CameraRef.transform.position:F1}, hud={HUD_Manager.Instance.isActiveAndEnabled} hidden={HUD_Manager.Instance.Hidden} paused={MonoSingleton<UIManager>.Instance.IsPaused} box={LetterBox.IsPlaying} over={MP.Runtime.Arrival.Over} here={Remote.gameObject.activeInHierarchy}");
            }
            yield return null;
        }
        yield return Picture("arrow");
        Local.transform.position = home;
        Mark("back");
        yield return new WaitUntil(() => Partner("back"));

        MP.Runtime.ShowToast("Goat joined the Cult!", 4f);
        yield return Picture("note");

        var places = MP.Runtime.SplitLocationSync;
        if (_host)
        {
            Traverse t = Traverse.Create(places);
            t.Field("_templeTouched").SetValue(Local.transform.position);
            t.Method("Propose", new[] { typeof(bool) }).GetValue(true);
        }
        yield return new WaitUntil(() => places.Temple.ActiveProposal != null);
        yield return Picture("question");
        MP.Log.Info($"[trial] question keys: '{MP.Runtime.Hud.QuestionKeys}'");
        if (MP.Runtime.Hud.QuestionKeys != "T") throw new Exception($"The question asks for the wrong key: '{MP.Runtime.Hud.QuestionKeys}'");
        if (!_host) places.RespondToTempleProposal(false);
        yield return new WaitUntil(() => places.Temple.ActiveProposal == null);

        var circle = UnityEngine.Object.FindObjectOfType<Interaction_BaseTeleporter>();
        Local.transform.position = circle.transform.position + circle.ActivatorOffset + new Vector3(_host ? -0.4f : 0.4f, 0f);
        for (float end = Time.realtimeSinceStartup + 8f; Local.interactor.CurrentInteraction != circle;)
        {
            if (Time.realtimeSinceStartup > end) throw new Exception($"No prompt while the partner stands there too: {Local.interactor.CurrentInteraction}");
            yield return null;
        }
        Mark("bothSee", MP.Runtime.Session.LocalPlayerName);
        yield return new WaitUntil(() => Partner("bothSee"));
        yield return Picture("both");
        AccessTools.Method(typeof(Interactor), "Interact").Invoke(Local.interactor, new object[] { circle });
        yield return new WaitForSecondsRealtime(0.5f);
        bool mine = !MP.Runtime.InteractionSync.LocalFocus.Empty;
        string user = MP.Runtime.InteractionSync.UsedByPartner;
        Mark("won", mine.ToString());
        yield return new WaitUntil(() => Partner("won"));
        MP.Log.Info($"[trial] both pressed: mine={mine} used by {user ?? "nobody"} menus={UIMenuBase.ActiveMenus.Count}");
        if (ReadPartner("won") == mine.ToString()) throw new Exception(mine ? "Both use it" : "Nobody may use it");
        if (!mine && (user == null || user != ReadPartner("bothSee"))) throw new Exception($"Wrong busy name: {user}");
        if (!mine && UIMenuBase.ActiveMenus.Count > 0) throw new Exception("The menu opened for the one who was too late");
        yield return Picture("used");
        if (mine)
        {
            // The Lamb sinks into the circle first; then the map opens, and closing it brings them back.
            for (float end = Time.realtimeSinceStartup + 10f; UIMenuBase.ActiveMenus.Count == 0 || UIMenuBase.ActiveMenus[0].IsShowing;)
            {
                if (Time.realtimeSinceStartup > end) throw new Exception("The map does not open");
                yield return null;
            }
            yield return new WaitForSecondsRealtime(1f);
            UIMenuBase.ActiveMenus[UIMenuBase.ActiveMenus.Count - 1].OnCancelButtonInput();
        }
        for (float end = Time.realtimeSinceStartup + 25f; !MP.Runtime.InteractionSync.LocalFocus.Empty || Local.interactor.CurrentInteraction != circle;)
        {
            if (Time.realtimeSinceStartup > end) throw new Exception($"The prompt does not come back: {Local.interactor.CurrentInteraction}, {Local.state.CURRENT_STATE}, menus={UIMenuBase.ActiveMenus.Count}");
            yield return null;
        }
        _watchable = false;
    }

    private static IEnumerator CloseMenus()
    {
        for (float end = Time.realtimeSinceStartup + 6f; UIMenuBase.ActiveMenus.Count > 0 && Time.realtimeSinceStartup < end;)
        {
            UIMenuBase top = UIMenuBase.ActiveMenus[UIMenuBase.ActiveMenus.Count - 1];
            top.Hide(true);
            yield return Pause(0.5f);
        }
    }

    private static List<Health> Enemies() => Health.team2.Where(h => h != null && h.gameObject.activeInHierarchy && h.HP > 0f &&
        h.GetComponent<UnitObject>() != null).ToList();

    // Entry walks and story scenes end by themselves; a client that never gets its own actions back is a bug.
    private static IEnumerator Settled()
    {
        for (float end = Time.realtimeSinceStartup + 20f; MP.Runtime.CutsceneSync.SuppressClientWorldEffects;)
        {
            if (Time.realtimeSinceStartup > end) throw new Exception("Client actions stay suppressed");
            yield return null;
        }
    }

    private static bool Nudged(string a, string b)
    {
        string[] x = a.Split('@', ','), y = b.Split('@', ',');
        return x.Length == 3 && y.Length == 3 && x[0] == y[0] && Vector2.Distance(
            new Vector2(float.Parse(x[1], CultureInfo.InvariantCulture), float.Parse(x[2], CultureInfo.InvariantCulture)),
            new Vector2(float.Parse(y[1], CultureInfo.InvariantCulture), float.Parse(y[2], CultureInfo.InvariantCulture))) < 1f;
    }

    // Floor pieces, encounters, plants, props and breakables, by name and place.
    // What broke here may still be on its way to the partner, so a difference has to last.
    private IEnumerator CompareLayout(string key)
    {
        if (WithoutLayout) yield break;
        string first = null;
        yield return Look(key, p => first = p);
        if (first == null) yield break;
        yield return Pause(1.5f);
        string second = null;
        yield return Look(key + "again", p => second = p);
        if (second != null) throw new Exception(second);
        MP.Log.Info($"[trial] {key} differed for a moment: {first}");
    }

    private IEnumerator Look(string key, Action<string> different)
    {
        var room = MMRoomGeneration.GenerateRoom.Instance;
        // Crumbs of a broken prop fall at random and mean nothing.
        IEnumerable<string> parts = room.GetComponentsInChildren<Transform>(false)
            .Where(t => (!t.name.StartsWith("Rubble") || t.GetComponent<Structure>() != null) && (t.parent == room.SceneryTransform.transform || t.GetComponent<MMRoomGeneration.IslandPiece>() != null ||
                t.CompareTag("BreakableDecoration") || t.GetComponent<LongGrass>() != null || t.GetComponent<Structure>() != null))
            .Select(t => $"{t.name}@{t.position.x:F1},{t.position.y:F1}").OrderBy(x => x, StringComparer.Ordinal);
        File.WriteAllLines(FileName(_role, key + ".parts"), parts);
        File.WriteAllLines(FileName(_role, key + ".dice"), Dice.Where(x => x.Contains(room.name)).OrderBy(x => x, StringComparer.Ordinal));
        Dice.Clear();
        // Another picture of the same thing in the same place. Worth knowing, not a failure.
        File.WriteAllLines(FileName(_role, key + ".looks"), room.GetComponentsInChildren<BreakableDecorationObject>(false)
            .Select(b => $"{b.name}@{b.transform.position.x:F1},{b.transform.position.y:F1} {string.Join("+", b.transform.Cast<Transform>().Where(c => c.gameObject.activeSelf).Select(c => c.name))}")
            .OrderBy(x => x, StringComparer.Ordinal));
        Mark(key, parts.Count().ToString());
        yield return new WaitUntil(() => Partner(key));
        string[] mine = Read(FileName(_role, key + ".parts")).Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries), other = Read(FileName(_partner, key + ".parts")).Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
        // Players brush against props on their way in, which moves them a little.
        var theirs = other.Except(mine).ToList();
        var only = new List<string>();
        foreach (string part in mine.Except(other))
        {
            int near = theirs.FindIndex(p => Nudged(part, p));
            if (near >= 0) theirs.RemoveAt(near);
            else only.Add(part);
        }
        only = only.Take(8).ToList();
        // Both have to come to the same verdict, or only one of them looks again.
        string verdict = only.Count > 0 || mine.Length != other.Length ? $"Different room: {mine.Length} against {other.Length} parts, only here: {string.Join(" | ", only)}" : null;
        Mark(key + "same", (verdict == null).ToString());
        yield return new WaitUntil(() => Partner(key + "same"));
        if (verdict == null && ReadPartner(key + "same") != "True") verdict = "Different room, says the partner";
        different(verdict);
    }

    private IEnumerator Travel(BiomeGenerator biome, int step, Door.Direction side)
    {
        Local.health.HP = Local.health.totalHP;
        // Something may have opened after everything seemed over.
        yield return FinishScenes();
        yield return new WaitUntil(() => Exit(side) != null && !MMTransition.IsPlaying && !MP.Runtime.NativeSequencePlaying);
        yield return Pause(1f);
        var previous = biome.CurrentRoom;
        Door exit = Exit(side);
        // Whoever waits at a door may look anywhere. The walk into the next room has its own direction.
        float into = side == Door.Direction.North ? 90f : side == Door.Direction.South ? 270f : side == Door.Direction.East ? 0f : 180f;
        Local.state.facingAngle = Local.state.LookAngle = Mathf.Repeat(into + 180f, 360f);
        yield return Hold(0.3f);
        _walkingInto = null;
        Mark("ready" + step);
        yield return new WaitUntil(() => Partner("ready" + step));
        _leftRoom = previous;
        _walkedIn = false;
        _walkingInto = into;
        if (_host) AccessTools.Method(typeof(Door), "OnTriggerEnter2D").Invoke(exit, new object[] { Local.circleCollider2D });
        else
        {
            yield return new WaitUntil(() => MP.Runtime.CrusadeSync.ActiveRoomWait.Active);
            AccessTools.Method(typeof(Door), "OnTriggerEnter2D").Invoke(exit, new object[] { Local.circleCollider2D });
        }
        yield return new WaitUntil(() => biome.CurrentRoom != null && biome.CurrentRoom != previous && !MMTransition.IsPlaying);
        yield return Arrive(biome, step);
    }

    private IEnumerator Arrive(BiomeGenerator biome, int step)
    {
        Local.health.HP = Local.health.totalHP;
        Local.health.BlueHearts = 20f;
        yield return Pause(2.5f);
        Mark("room" + step, $"{biome.CurrentX}:{biome.CurrentY}");
        yield return new WaitUntil(() => Partner("room" + step));
        if (ReadPartner("room" + step) != $"{biome.CurrentX}:{biome.CurrentY}") throw new Exception("Players are in different rooms");
        // Both walk in from the same door, inside the room.
        Vector3 entry = Local.transform.position;
        // The game stops just inside the door of a room that was cleared before.
        bool inside = BiomeGenerator.PointWithinIsland(entry, out _, false) ||
            Door.Doors.Any(d => d != null && d.isActiveAndEnabled && Vector3.Distance(d.PlayerPosition.position, entry) < 2.5f);
        if (Vector3.Distance(entry, Remote.transform.position) > 4f || !inside)
            throw new Exception($"Entered at {entry:F1}, partner at {Remote.transform.position:F1}. {string.Join(" ", _trace)}");
        _walkingInto = null;
        if (_facedWrong != null) throw new Exception(_facedWrong);
        // A boss introduces itself first, and some rooms have somebody who starts talking.
        yield return FinishScenes();
        if (!biome.CurrentRoom.IsBoss && (Local.GoToAndStopping || Local.state.CURRENT_STATE == StateMachine.State.InActive))
            throw new Exception($"No control after entering: {Local.state.CURRENT_STATE}");
        yield return CompareLayout("layout" + step);
        yield return Settled();
    }

    // Reads what is said, takes a card when it is this player's choice, and closes what a player would close.
    private IEnumerator FinishScenes()
    {
        bool reading = _reading;
        _reading = true;
        float quiet = 0f;
        for (float end = Time.realtimeSinceStartup + 45f; quiet < 0.5f && !BiomeGenerator.Instance.CurrentRoom.IsBoss;)
        {
            if (Time.realtimeSinceStartup > end)
                throw new Exception($"A scene does not end: menus={string.Join("+", UIMenuBase.ActiveMenus.Select(m => m.GetType().Name))} " +
                    $"talking={MMConversation.isPlaying} letterbox={LetterBox.IsPlaying} state={Local.state.CURRENT_STATE}");
            var cards = UnityEngine.Object.FindObjectOfType<UITarotChoiceOverlayController>();
            if (cards != null)
            {
                if (!cards.IsShowing && !cards.IsHiding && !MP.Runtime.SharedChoice.IsWatching)
                {
                    yield return Pause(1f);
                    Mark("picked" + ++_picked);
                    Field<MMButton>(cards, "_button1").onClick.Invoke();
                    yield return Pause(1f);
                }
            }
            else if (UIMenuBase.ActiveMenus.Count > 0)
            {
                yield return Pause(1f);
                if (UIMenuBase.ActiveMenus.Count > 0) UIMenuBase.ActiveMenus[UIMenuBase.ActiveMenus.Count - 1].OnCancelButtonInput();
                yield return Pause(0.5f);
            }
            bool busy = MP.Runtime.NativeSequencePlaying || UIMenuBase.ActiveMenus.Count > 0 || Local.GoToAndStopping || Local.state.CURRENT_STATE == StateMachine.State.InActive;
            quiet = busy ? 0f : quiet + Time.unscaledDeltaTime;
            yield return null;
        }
        _reading = reading;
    }
    private int _picked;

    // ---------------- EVERY KIND OF ROOM ----------------

    // GOIP_COOP_ONLY=rooms. The host enters every place the adventure map of this dungeon knows, in all its variants, and
    // the rooms a floor can contain. One bad room is written down and the tour goes on.
    private IEnumerator Tour()
    {
        var manager = Map.MapManager.Instance;
        var results = new List<string>();
        List<KeyValuePair<Map.NodeBlueprint, string>> places = _host ? Places(BiomeGenerator.Instance, manager.DungeonConfig) : null;
        if (_host) Mark("places", places.Count.ToString());
        yield return new WaitUntil(() => _host || Partner("places"));
        int count = _host ? places.Count : int.Parse(ReadPartner("places"));
        Application.logMessageReceived += NoteException;
        for (int i = 0; i < count; i++)
        {
            if (_host) Mark("place" + i, places[i].Key.name + "|" + places[i].Value);
            yield return new WaitUntil(() => _host || Partner("place" + i));
            string place = _host ? Read(FileName(_role, "place" + i)) : ReadPartner("place" + i);
            _exceptions.Clear();
            _scene = "scene" + i;
            _sceneAt = 0f;
            string problem = null;
            yield return Guarded(Visit(i, place, _host ? places[i].Key : null), 60f, p => problem = p);
            if (problem == null && _exceptions.Count > 0) problem = "Exception: " + _exceptions[0];
            if (problem != null) LetGo();
            results.Add($"{(problem == null ? "ok  " : "FAIL")} {place} {problem}");
            File.WriteAllLines(FileName(_role, "tour.txt"), results);
            Mark("visited" + i, problem ?? "ok");
            yield return new WaitUntil(() => Partner("visited" + i));
        }
        Application.logMessageReceived -= NoteException;
    }

    private readonly List<string> _exceptions = new List<string>();
    private void NoteException(string message, string trace, LogType type)
    {
        if (type != LogType.Exception || trace.Contains("SkeletonAnimationLODGlobalManager") || trace.Contains("MMInputField.OnEnable") ||
            // The game forgets to check whether the grass still exists.
            trace.Contains("RandomGrassPicker")) return;
        _exceptions.Add(message + " " + trace.Split('\n')[0]);
    }

    private static List<KeyValuePair<Map.NodeBlueprint, string>> Places(BiomeGenerator biome, Map.MapConfig config)
    {
        var floors = new HashSet<Map.NodeType> { Map.NodeType.FirstFloor, Map.NodeType.DungeonFloor, Map.NodeType.MiniBossFloor, Map.NodeType.Boss,
            Map.NodeType.FinalBoss, Map.NodeType.Intro_TeleportHome, Map.NodeType.None };
        var places = new List<KeyValuePair<Map.NodeBlueprint, string>>();
        var seen = new HashSet<string>();
        foreach (Map.NodeBlueprint blueprint in config.nodeBlueprints.Where(b => b != null && b.RoomPrefabs != null && !floors.Contains(b.nodeType)))
            foreach (string path in blueprint.RoomPrefabs)
                if (!string.IsNullOrEmpty(path) && seen.Add(path)) places.Add(new KeyValuePair<Map.NodeBlueprint, string>(blueprint, path));
        // Rooms inside a floor borrow a plain place of the map.
        Map.NodeBlueprint plain = config.nodeBlueprints.First(b => b != null && b.nodeType == Map.NodeType.Stone);
        IEnumerable<string> inside = biome.CustomDynamicRooms.SelectMany(l => (l.RoomPaths ?? new List<string>()).Concat(l.UseStaticRoomList ? BiomeGenerator.ListOfCustomRoomPrefabs.StaticRoomList : new List<string>()))
            .Concat(biome.StoryRooms.SelectMany(l => l.Rooms.Select(r => r.RoomPath)));
        foreach (string path in inside)
            if (!string.IsNullOrEmpty(path) && seen.Add(path)) places.Add(new KeyValuePair<Map.NodeBlueprint, string>(plain, path));
        string only = Environment.GetEnvironmentVariable("GOIP_COOP_PLACES");
        if (!string.IsNullOrEmpty(only)) places = only.Split(',').SelectMany(o => places.Where(p => p.Value.Contains(o))).ToList(); // Named twice, visited twice.
        return places;
    }

    private Map.Point _tourPoint;
    private IEnumerator Visit(int index, string place, Map.NodeBlueprint blueprint)
    {
        string path = place.Substring(place.IndexOf('|') + 1);
        var biome = BiomeGenerator.Instance;
        var manager = Map.MapManager.Instance;
        yield return new WaitUntil(() => !MMTransition.IsPlaying && !MP.Runtime.NativeSequencePlaying);
        BiomeRoom before = biome.CurrentRoom;
        int seed = biome.Seed;
        manager.ShowMap(disableInput: true);
        UIAdventureMapOverlayController map = null;
        yield return new WaitUntil(() => (map = UnityEngine.Object.FindObjectOfType<UIAdventureMapOverlayController>()) != null && map.isActiveAndEnabled && !map.IsShowing);
        yield return Pause(0.5f);
        Mark("open" + index);
        yield return new WaitUntil(() => Partner("open" + index));
        if (_host)
        {
            // Always the same place of the map, which becomes whatever is visited next.
            _tourPoint = _tourPoint ?? manager.CurrentMap.GetBossNode().point;
            Map.Node node = manager.CurrentMap.GetNode(_tourPoint);
            string[] all = blueprint.RoomPrefabs;
            node.blueprint = blueprint;
            node.nodeType = blueprint.nodeType;
            blueprint.RoomPrefabs = new[] { path };
            try { manager.EnterNode(node); }
            finally { blueprint.RoomPrefabs = all; }
        }
        Coroutine watch = MP.Runtime.StartCoroutine(WatchProps(index, before));
        yield return new WaitUntil(() => biome.Seed != seed && biome.CurrentRoom != null && biome.CurrentRoom != before && !MMTransition.IsPlaying && Local != null && Remote != null);
        if (!biome.Rooms.Any(r => r.GameObjectPath == path)) throw new Exception("Another room: " + string.Join(",", biome.Rooms.Select(r => r.GameObjectPath)));
        Local.health.HP = Local.health.totalHP;
        Local.health.BlueHearts = 40f;
        yield return Pause(1f);
        yield return FinishScenes();
        // One scene can lead to the next, a moment later on one side than on the other.
        Mark("quiet" + index);
        yield return new WaitUntil(() => Partner("quiet" + index));
        yield return FinishScenes();
        string layout = null;
        yield return Guarded(CompareLayout("tour" + index), 20f, p => layout = p);
        string content = null, theirs = null;
        // The second look forgives what only arrived later on one side.
        foreach (string look in new[] { "content", "again" })
        {
            content = Content(biome);
            Mark(look + index, content);
            yield return new WaitUntil(() => Partner(look + index));
            theirs = ReadPartner(look + index);
            if (content == theirs) break;
            yield return Hold(3f);
        }
        MP.Runtime.StopCoroutine(watch);
        foreach (Interaction card in biome.CurrentRoom.GameObject.GetComponentsInChildren<Interaction_TarotCard>(true))
                for (Transform t = card.transform; t != null && t != biome.CurrentRoom.GameObject.transform.parent; t = t.parent)
                    MP.Log.Info($"[trial] built from {t.name} active={t.gameObject.activeSelf}: {string.Join(",", t.GetComponents<Component>().Where(c => c != null).Select(c => c.GetType().Name))}");
        if (content != theirs) throw new Exception($"Different content: {content} <> {theirs}");
        if (layout != null) throw new Exception(layout);
        yield return Harvest(index, biome);
    }

    // What a player can see when the room appears, and what of it is gone a moment later without anybody touching it.
    private IEnumerator WatchProps(int index, BiomeRoom before)
    {
        BiomeGenerator biome = BiomeGenerator.Instance;
        yield return new WaitUntil(() => biome.CurrentRoom != null && biome.CurrentRoom != before && biome.CurrentRoom.GameObject != null && biome.CurrentRoom.GameObject.activeInHierarchy);
        GameObject room = biome.CurrentRoom.GameObject;
        MP.Log.Info($"[trial] watching {room.name}, {room.GetComponentsInChildren<SpriteRenderer>(false).Length} pictures");
        var seen = new Dictionary<SpriteRenderer, string>();
        float start = Time.unscaledTime;
        while (room != null)
        {
            foreach (KeyValuePair<SpriteRenderer, string> prop in seen.ToList())
            {
                if (prop.Key != null && prop.Key.enabled && prop.Key.gameObject.activeInHierarchy) continue;
                seen.Remove(prop.Key);
                File.AppendAllText(FileName(_role, "gone" + index), $"{Time.unscaledTime - start:F1}{(MMTransition.IsPlaying ? " dark" : "")} {(prop.Key == null ? "destroyed" : "hidden")} {prop.Value}\n");
            }
            foreach (SpriteRenderer prop in room.GetComponentsInChildren<SpriteRenderer>(false))
            {
                if (!prop.enabled || prop.sprite == null || seen.ContainsKey(prop)) continue;
                string name = prop.name;
                for (Transform t = prop.transform.parent; t != null && t != room.transform; t = t.parent) name = t.name + "/" + name;
                seen[prop] = $"{name} [{prop.sprite.name}] @{prop.transform.position.x:F1},{prop.transform.position.y:F1}";
            }
            yield return new WaitForSecondsRealtime(0.1f);
        }
    }

    // Logs, stones and bushes: the same ones, none of them twice, and what one player takes is gone for the other.
    private IEnumerator Harvest(int index, BiomeGenerator biome)
    {
        Func<List<Structure>> all = () => biome.CurrentRoom.GameObject.GetComponentsInChildren<Structure>(false)
            .Where(x => x.Brain?.Data != null && x.Brain.Data.Type != StructureBrain.TYPES.PLACEMENT_REGION && x.Brain.Data.Type != StructureBrain.TYPES.WEEDS)
            .OrderBy(x => x.Brain.Data.Position.x).ThenBy(x => x.Brain.Data.Position.y).ToList();
        Func<string> list = () => string.Join(" ", all().Select(x => $"{x.Brain.Data.Type}@{x.Brain.Data.Position.x:F1},{x.Brain.Data.Position.y:F1}"));
        Mark("resources" + index, list());
        yield return new WaitUntil(() => Partner("resources" + index));
        string mine = list(), theirs = ReadPartner("resources" + index);
        if (mine != theirs) throw new Exception($"Different resources: {mine} <> {theirs}");
        string twice = all().GroupBy(x => $"{x.Brain.Data.Type}@{x.Brain.Data.Position:F1}").FirstOrDefault(g => g.Count() > 1)?.Key;
        if (twice != null) throw new Exception("Twice in the same place: " + twice);
        if (all().Count == 0) yield break;
        int before = all().Count;
        bool actor = _host == (index % 2 == 0);
        Mark("harvest" + index);
        yield return new WaitUntil(() => Partner("harvest" + index));
        if (actor) all()[0].Brain.Remove();
        for (float end = Time.realtimeSinceStartup + 4f; all().Count != before - 1;)
        {
            if (Time.realtimeSinceStartup > end) throw new Exception($"{(actor ? "Own" : "The partner's")} harvest: {before} before, {all().Count} now");
            yield return null;
        }
        yield return Pause(1f);
        Mark("harvested" + index, list());
        yield return new WaitUntil(() => Partner("harvested" + index));
        if (Read(FileName(_role, "harvested" + index)) != ReadPartner("harvested" + index)) throw new Exception("Different resources after the harvest");
    }

    private static string Content(BiomeGenerator biome)
    {
        GameObject room = biome.CurrentRoom.GameObject;
        IEnumerable<string> things = room.GetComponentsInChildren<Interaction>(false).Where(x => x.enabled).Select(x => x is Interaction_TarotCard ? $"{x.GetType().Name}({x.transform.parent?.name}/{x.name}@{x.transform.position:F1})" : x.GetType().Name);
        IEnumerable<string> captives = room.GetComponentsInChildren<Interaction>(false)
            .Select(x => Traverse.Create(x).Field(x is Interaction_FirstFreeFollower ? "_followerInfo" : "followerInfo"))
            .Where(f => f.FieldExists()).Select(f => f.GetValue() as FollowerInfo).Where(f => f != null)
            .Select(f => $"{f.Name}/{f.SkinName}/{f.SkinColour}/{f.SkinVariation}/{string.Join("+", f.Traits.OrderBy(t => t))}");
        return string.Join("|", new[] { things, captives }.Select(part => string.Join(",", part.OrderBy(x => x, StringComparer.Ordinal)))) + $"|{Offers()}|{Enemies().Count > 0}";
    }

    // Runs steps by itself, so that a failure or a wait without end stays inside.
    private static IEnumerator Guarded(IEnumerator work, float seconds, Action<string> failed)
    {
        var steps = new Stack<IEnumerator>();
        steps.Push(work);
        float end = Time.realtimeSinceStartup + seconds;
        while (steps.Count > 0)
        {
            object next = null;
            bool more = false;
            try
            {
                more = steps.Peek().MoveNext();
                if (more) next = steps.Peek().Current;
            }
            catch (Exception ex)
            {
                failed(ex is NullReferenceException ? ex.ToString().Replace('\n', ' ') : ex.Message);
                yield break;
            }
            if (!more) { steps.Pop(); continue; }
            if (next is IEnumerator nested && !(next is CustomYieldInstruction)) { steps.Push(nested); continue; }
            if (next is CustomYieldInstruction wait)
            {
                while (true)
                {
                    bool waiting;
                    try { waiting = wait.keepWaiting; }
                    catch (Exception ex) { failed(ex.Message); yield break; }
                    if (!waiting) break;
                    if (Time.realtimeSinceStartup > end) { failed("Stuck. " + Describe(Local) + (LetterBox.IsPlaying ? " letterbox" : "") + (MMTransition.IsPlaying ? " transition" : "")); yield break; }
                    yield return null;
                }
            }
            else yield return next;
            if (Time.realtimeSinceStartup > end) { failed("Too slow"); yield break; }
        }
    }

    private static void LetGo()
    {
        if (MMConversation.isPlaying && MMConversation.mmConversation != null) MMConversation.mmConversation.CloseImmediately();
        foreach (UIMenuBase menu in UIMenuBase.ActiveMenus.ToList()) if (menu != null) menu.Hide(immediate: true);
        if (LetterBox.IsPlaying) LetterBox.Hide();
        // The end that the scene did not get to.
        if (CameraFollowTarget.Instance != null && CameraFollowTarget.Instance.IN_CONVERSATION) GameManager.GetInstance().OnConversationEnd();
        PlayerFarming.SetStateForAllPlayers();
    }

    private static Door Exit(Door.Direction side) => Door.Doors.FirstOrDefault(d => d != null && d.isActiveAndEnabled && d.direction == side &&
        d.RoomLockController != null && d.RoomLockController.Open);

    private static IEnumerable<(Door.Direction Side, RoomConnection To)> Ways(BiomeRoom room)
    {
        yield return (Door.Direction.North, room.N_Room);
        yield return (Door.Direction.East, room.E_Room);
        yield return (Door.Direction.South, room.S_Room);
        yield return (Door.Direction.West, room.W_Room);
    }

    // Through every door on the shortest way, fighting whatever is met.
    private int _step;
    private IEnumerator WalkTo(BiomeGenerator biome, Func<BiomeRoom, bool> goal)
    {
        var from = new Dictionary<BiomeRoom, (BiomeRoom Room, Door.Direction Side)>();
        var open = new Queue<BiomeRoom>(new[] { biome.CurrentRoom });
        BiomeRoom end = goal(biome.CurrentRoom) ? biome.CurrentRoom : null;
        while (end == null && open.Count > 0)
        {
            BiomeRoom room = open.Dequeue();
            foreach (var way in Ways(room))
            {
                if (way.To?.Room == null || !way.To.Connected || way.To.Room == biome.CurrentRoom || from.ContainsKey(way.To.Room)) continue;
                from[way.To.Room] = (room, way.Side);
                if (goal(way.To.Room)) end = way.To.Room;
                open.Enqueue(way.To.Room);
            }
        }
        if (end == null) throw new Exception("No way to the wanted room");
        var route = new Stack<Door.Direction>();
        for (BiomeRoom room = end; room != biome.CurrentRoom; room = from[room].Room) route.Push(from[room].Side);
        while (route.Count > 0)
        {
            yield return Travel(biome, ++_step, route.Pop());
            if (!biome.CurrentRoom.IsBoss) yield return Clear(biome, _step);
        }
    }

    private IEnumerator Clear(BiomeGenerator biome, int step)
    {
        yield return Pause(1f);
        Mark("scan" + step, Enemies().Count.ToString());
        yield return new WaitUntil(() => Partner("scan" + step));
        if (int.Parse(Read(FileName("Host", "scan" + step))) > 0) yield return Fight(biome, step);
    }

    private static string RouteMap()
    {
        var map = Map.MapManager.Instance?.CurrentMap;
        // Not drawn before the first floor is over.
        if (map == null) return "none";
        return string.Join(";", map.nodes.Select(n => $"{n.point}{n.nodeType}/{n.blueprint.name}/{n.Hidden}>{string.Join("", n.outgoing)}")) + "|" + string.Join("", map.path);
    }

    private readonly List<Health> _stuck = new List<Health>();

    // Stands in for native death code that fails halfway: the body is never destroyed.
    private void BreakDeaths()
    {
        foreach (Health health in Enemies())
            health.OnDie += (attacker, location, victim, type, flags) =>
            {
                _stuck.Add(victim);
                throw new InvalidOperationException("Broken on purpose by the trial");
            };
    }

    private static readonly Type FrameWatch = AccessTools.TypeByName("GoatOverIP.Plugin.Runtime.MacFrameWatch");

    // Without its timer the game would stand still until somebody clicks another window.
    private static IEnumerator BrokenFrameTimer()
    {
        // First with only the slow fallback, which also shows that the break is real, then as players have it.
        foreach (bool fallback in new[] { true, false })
        {
            AccessTools.Field(FrameWatch, "OnlyThread").SetValue(null, fallback);
            yield return new WaitForSecondsRealtime(1f);
            float before = Time.realtimeSinceStartup;
            AccessTools.Method(FrameWatch, "BreakTimer").Invoke(null, null);
            yield return null;
            yield return null;
            float still = Time.realtimeSinceStartup - before;
            MP.Log.Info($"[trial] broken frame timer, fallback={fallback}: stood still for {still:F3} s, focused={Application.isFocused}");
            if (fallback && still < 1.5f) throw new Exception("The frame timer was not broken");
            if (still > (fallback ? 5f : 0.25f)) throw new Exception("The frame timer came back too late");
        }
    }

    private IEnumerator StuckBodiesGo()
    {
        if (_stuck.Count == 0) throw new Exception("No death was broken");
        List<Health> Standing() => _stuck.Where(h => h != null && h.gameObject.activeInHierarchy).ToList();
        for (float end = Time.realtimeSinceStartup + 10f; Standing().Count > 0;)
        {
            if (Time.realtimeSinceStartup > end) throw new Exception($"Ghosts: {string.Join(", ", Standing().Select(h => h.name))}");
            yield return null;
        }
        MP.Log.Info($"[trial] {_stuck.Count} broken deaths, no ghosts left");
    }

    // The door at the end of a floor opens the adventure map. The host picks, both go.
    private IEnumerator ChooseBossFloor(BiomeGenerator biome)
    {
        yield return new WaitUntil(() => Exit(Door.Direction.North) != null && !MMTransition.IsPlaying && !MP.Runtime.NativeSequencePlaying);
        yield return Pause(1f);
        Door exit = Exit(Door.Direction.North);
        int floor = GameManager.CurrentDungeonFloor;
        Mark("floorEnd");
        yield return new WaitUntil(() => Partner("floorEnd"));
        if (_host) AccessTools.Method(typeof(Door), "OnTriggerEnter2D").Invoke(exit, new object[] { Local.circleCollider2D });
        else
        {
            yield return new WaitUntil(() => MP.Runtime.CrusadeSync.ActiveRoomWait.Active);
            AccessTools.Method(typeof(Door), "OnTriggerEnter2D").Invoke(exit, new object[] { Local.circleCollider2D });
        }
        UIAdventureMapOverlayController overlay = null;
        yield return new WaitUntil(() => (overlay = UnityEngine.Object.FindObjectOfType<UIAdventureMapOverlayController>()) != null &&
            overlay.isActiveAndEnabled && !overlay.IsShowing && Map.MapManager.Instance.CurrentNode != null);
        yield return Hold(0.3f);
        Mark("map", RouteMap());
        yield return new WaitUntil(() => Partner("map"));
        if (ReadPartner("map") != Read(FileName(_role, "map"))) throw new Exception("Different adventure maps");
        // The guest follows what the host highlights.
        Func<string> looking = () => (MonoSingleton<src.UINavigator.UINavigatorNew>.Instance.CurrentSelectable as MMButton)?.GetComponentInParent<AdventureMapNode>()?.MapNode.point.ToString() ?? "";
        foreach (int look in new[] { 0, 1 })
        {
            if (_host)
            {
                List<Map.Point> next = Map.MapManager.Instance.CurrentNode.outgoing;
                MonoSingleton<src.UINavigator.UINavigatorNew>.Instance.NavigateToNew(overlay.NodeFromPoint(next[Math.Min(look, next.Count - 1)]).Button);
                yield return Pause(0.3f);
                Mark("looks" + look, looking());
            }
            else
            {
                yield return new WaitUntil(() => Partner("looks" + look));
                yield return new WaitUntil(() => looking() == ReadPartner("looks" + look));
                Mark("looks" + look, looking());
            }
            yield return new WaitUntil(() => Partner("looks" + look));
        }
        // A shortcut past the floors in between.
        var boss = Map.MapManager.Instance.CurrentMap.GetBossNode();
        // Every other run the client's map lacks it, as after an event that redrew both maps, and the host's has to win.
        bool known = _host || (biome.Seed & 1) == 0;
        if (known)
        {
            Map.MapManager.Instance.CurrentNode.AddOutgoing(boss.point);
            boss.AddIncoming(Map.MapManager.Instance.CurrentNode.point);
        }
        MP.Log.Info($"[trial] shortcut known: {known}");
        Mark("shortcut");
        yield return new WaitUntil(() => Partner("shortcut"));
        if (_host) overlay.OnNodeChosen(overlay.NodeFromPoint(boss.point));
        yield return new WaitUntil(() => GameManager.CurrentDungeonFloor == floor + 1 && biome.CurrentRoom != null && biome.Rooms.Any(r => r.IsBoss) &&
            !MMTransition.IsPlaying && !MP.Runtime.NativeSequencePlaying && Local != null && !Local.GoToAndStopping && Local.state.CURRENT_STATE != StateMachine.State.InActive);
        yield return Arrive(biome, ++_step);
        Mark("floor", $"{GameManager.CurrentDungeonFloor}:{string.Join(",", biome.Rooms.Select(r => $"{r.x}/{r.y}/{r.IsBoss}"))}");
        yield return new WaitUntil(() => Partner("floor"));
        if (ReadPartner("floor") != Read(FileName(_role, "floor"))) throw new Exception("Different boss floors");
    }

    private static string Loot() => string.Join(",", Inventory.items.Concat(Inventory.itemsDungeon).Where(i => i.quantity > 0)
        .GroupBy(i => i.type).OrderBy(g => g.Key).Select(g => $"{(InventoryItem.ITEM_TYPE)g.Key}={g.Sum(i => i.quantity)}"));

    // Intro, fight, the client frees the boss as a follower, chest, and the same result on both sides.
    private IEnumerator Boss(BiomeGenerator biome)
    {
        MiniBossManager manager = null;
        // It wakes when somebody comes close. Here that is the client.
        if (!_host)
            for (float t = 0f; t < 6f && !LetterBox.IsPlaying; t += Time.deltaTime)
            {
                Local.transform.position = Vector3.MoveTowards(Local.transform.position, new Vector3(0f, -0.5f), 2f * Time.deltaTime);
                yield return null;
            }
        Mark("approached");
        yield return new WaitUntil(() => (manager = UnityEngine.Object.FindObjectOfType<MiniBossManager>()) != null &&
            !LetterBox.IsPlaying && !RoomLockController.DoorsOpen && Enemies().Count > 0);
        yield return Pause(1f);
        string name = Field<MiniBossController>(manager, "CurrentMiniBoss").name;
        Mark("boss", $"{name}:{string.Join(",", Enemies().Select(h => $"{h.name}:{h.totalHP:F1}").OrderBy(x => x))}");
        yield return new WaitUntil(() => Partner("boss"));
        if (ReadPartner("boss") != Read(FileName(_role, "boss"))) throw new Exception("Different bosses");
        string before = Loot();
        for (float end = Time.realtimeSinceStartup + 70f; !manager.Completed;)
        {
            if (Time.realtimeSinceStartup > end) throw new Exception("The boss does not die: " + string.Join(",", Enemies().Select(h => $"{h.name}:{h.HP}")));
            Local.health.HP = Local.health.totalHP;
            foreach (Health target in Enemies().Take(3))
            {
                Local.transform.position = target.transform.position + new Vector3(_host ? -1.2f : 1.2f, 0f);
                target.DealDamage(6f, Local.gameObject, target.transform.position);
            }
            yield return Pause(0.3f);
        }
        Mark("bossDown", name);
        yield return new WaitUntil(() => Partner("bossDown"));

        Interaction_FollowerSpawn freed = null;
        yield return new WaitUntil(() => (freed = UnityEngine.Object.FindObjectOfType<Interaction_FollowerSpawn>()) != null && freed.Interactable && !LetterBox.IsPlaying);
        Mark("freed");
        yield return new WaitUntil(() => Partner("freed"));
        // Whoever comes first holds the prompt, as in local co-op, so the one who does not convert makes room.
        if (_host) Local.transform.position = freed.transform.position + new Vector3(-5f, 0f);
        else
        {
            Local.transform.position = freed.transform.position + new Vector3(0f, -0.7f);
            yield return new WaitUntil(() => Local.interactor.CurrentInteraction == freed);
            AccessTools.Method(typeof(Interactor), "Interact").Invoke(Local.interactor, new object[] { freed });
        }
        yield return new WaitUntil(() => freed == null);
        Mark("converted");
        // The chest opens, and the kill counts, once somebody takes one of the rewards on offer. Here that is the client.
        if (manager.SingleChoiceRewardOptions.Count > 0)
        {
            Func<List<SingleChoiceRewardOption>> offered = () => manager.SingleChoiceRewardOptions
                .Where(o => o != null && o.isActiveAndEnabled && o.Option != null).ToList();
            yield return new WaitUntil(() => offered().Count > 0);
            yield return Pause(1f);
            Mark("choices", string.Join(",", offered().Select(o => $"{o.Option.itemToBuy}:{o.Option.quantity}")));
            yield return new WaitUntil(() => Partner("choices"));
            if (ReadPartner("choices") != Read(FileName(_role, "choices"))) throw new Exception("Different rewards on offer");
            if (DataManager.Instance.CheckKilledBosses(name)) throw new Exception("The kill counted before the choice");
            if (!_host)
            {
                var choice = Field<Interaction_PickUpLoot>(offered()[0], "interaction");
                Local.transform.position = choice.transform.position + new Vector3(0f, -0.3f);
                yield return new WaitUntil(() => Local.interactor.CurrentInteraction == choice);
                AccessTools.Method(typeof(Interactor), "Interact").Invoke(Local.interactor, new object[] { choice });
            }
        }
        yield return new WaitUntil(() => DataManager.Instance.CheckKilledBosses(name));
        Mark("counted", name);
        // Coins fly out of the chest and to whoever is close.
        Local.transform.position = manager.Chest.transform.position + new Vector3(_host ? -1f : 1f, -1f);
        string last = null;
        for (float end = Time.realtimeSinceStartup + 10f, still = 0f; Time.realtimeSinceStartup < end && still < 2f;)
        {
            yield return new WaitForSecondsRealtime(0.25f);
            string now = Loot();
            still = now == last && now != before ? still + 0.25f : 0f;
            last = now;
        }
        string after = Loot();
        if (after == before) throw new Exception("The boss gave nothing");
        Func<string> result = () => $"{Loot()}|{string.Join(",", DataManager.Instance.Followers_Recruit.Select(f => $"{f.ID}:{f.Name}:{f.SkinName}"))}|{DataManager.Instance.BeatenFirstMiniBoss}|{DataManager.Instance.KillsInGame}";
        // Something picked up this very moment may still be on its way to the partner.
        for (int look = 0; ; look++)
        {
            Mark("reward" + look, result());
            yield return new WaitUntil(() => Partner("reward" + look));
            string mine = Read(FileName(_role, "reward" + look)), theirs = ReadPartner("reward" + look);
            if (mine == theirs) break;
            if (look == 3) throw new Exception($"Different rewards: {mine} <> {theirs}");
            yield return Hold(3f);
        }
    }

    // Hidden enemies are hidden for both, and one player alone is enough to wake them.
    private IEnumerator Ambush(int step)
    {
        Func<List<EnemyScuttleSwiper>> waiting = () => Enemies().Select(h => h.GetComponent<EnemyScuttleSwiper>())
            .Where(e => e != null && e.health.invincible && e.StartHidden != EnemyScuttleSwiper.StartingStates.Wandering).OrderBy(e => e.name).ToList();
        Mark("ambush" + step, string.Join(",", waiting().Select(e => $"{e.name}:{(e.Spine.GetComponent<MeshRenderer>().enabled ? "seen" : "unseen")}:{e.Spine.transform.localPosition.z:F0}")));
        yield return new WaitUntil(() => Partner("ambush" + step));
        if (ReadPartner("ambush" + step) != Read(FileName(_role, "ambush" + step)))
            throw new Exception($"Hidden enemies differ: {Read(FileName(_role, "ambush" + step))} <> {ReadPartner("ambush" + step)}");
        if (waiting().Count == 0 && Read(FileName(_role, "ambush" + step)).Length == 0) yield break;
        if (_host && waiting().Count > 0)
        {
            EnemyScuttleSwiper first = waiting()[0];
            Local.transform.position = (first.HiddenOffsetIsGlobalPosition ? Vector3.zero : first.transform.position) + first.HiddenOffset;
        }
        for (float end = Time.realtimeSinceStartup + 12f; waiting().Count > 0;)
        {
            if (Time.realtimeSinceStartup > end) throw new Exception("The ambush never starts: " + DescribeEnemies());
            yield return null;
        }
        Mark("awake" + step);
        yield return new WaitUntil(() => Partner("awake" + step));
        yield return Pause(1f);
    }

    private IEnumerator Fight(BiomeGenerator biome, int step)
    {
        yield return Pause(1.5f);
        // One that was brought in later is called a clone here.
        Mark("enemies" + step, string.Join(",", Enemies().Select(h => $"{h.name.Replace("(Clone)", "")}:{h.totalHP:F1}").OrderBy(x => x)));
        yield return new WaitUntil(() => Partner("enemies" + step));
        MP.Log.Info($"[trial] before the fight: {DescribeEnemies()}");
        if (ReadPartner("enemies" + step) != Read(FileName(_role, "enemies" + step))) throw new Exception("Different enemies");

        yield return Ambush(step);
        if (!_host && Only("ghost")) BreakDeaths();
        int kills = DataManager.Instance.KillsInGame, fallen = 0;
        Local.health.enabled = true;
        // Each player strikes through the native damage call until the room is clear.
        float begun = Time.realtimeSinceStartup, tell = begun + 6f;
        for (float end = begun + 25f; !RoomLockController.DoorsOpen;)
        {
            if (Time.realtimeSinceStartup > tell)
            {
                tell += 6f;
                MP.Log.Info($"[trial] a long fight, {fallen} strikes: {DescribeEnemies()}");
            }
            if (Time.realtimeSinceStartup > end) throw new Exception($"Room never cleared after {fallen} strikes: {DescribeEnemies()}");
            List<Health> alive = Enemies();
            if (alive.Count > 0 && !Local.IsKnockedOut)
            {
                Health target = alive[_host ? 0 : alive.Count - 1];
                Local.transform.position = target.transform.position + new Vector3(_host ? -0.8f : 0.8f, 0f);
                Local.health.HP = Local.health.totalHP;
                target.DealDamage(4f, Local.gameObject, target.transform.position);
                fallen++;
            }
            yield return Pause(0.3f);
        }
        if (fallen == 0) throw new Exception("Never struck an enemy");
        yield return Pause(3f);
        if (Enemies().Count != 0) throw new Exception("Enemies outlived the room");
        Mark("cleared" + step, $"{biome.CurrentX}:{biome.CurrentY}:{DataManager.Instance.KillsInGame}");
        yield return new WaitUntil(() => Partner("cleared" + step));
        if (ReadPartner("cleared" + step) != Read(FileName(_role, "cleared" + step))) throw new Exception("Different results");
        if (DataManager.Instance.KillsInGame == kills) throw new Exception("Kills were not counted");
    }

    // What both bodies play on this screen, from the moment help arrives until both have stood for a while.
    private IEnumerator FilmRevive(string turn, PlayerFarming fallen, PlayerFarming helper)
    {
        float start = Time.realtimeSinceStartup, next = 0f;
        var order = new List<string>();
        float lastBusy = 0f;
        string last = null;
        while (Time.realtimeSinceStartup - start < 5f && fallen != null && helper != null)
        {
            string Plays(PlayerFarming who)
            {
                Spine.TrackEntry track = who.Spine.AnimationState?.GetCurrent(0);
                return $"{track?.Animation?.Name} loop={track?.Loop} {who.state.CURRENT_STATE} locked={who.state.LockStateChanges}";
            }
            float at = Time.realtimeSinceStartup - start;
            // Nothing more to see a moment after both stand again.
            bool over = !fallen.state.LockStateChanges && !LetterBox.IsPlaying && order.Any(name => name.StartsWith("revived")) &&
                fallen.state.CURRENT_STATE == StateMachine.State.Idle && helper.state.CURRENT_STATE == StateMachine.State.Idle;
            if (!over) lastBusy = at;
            else if (at - lastBusy > 0.5f) break;
            string plays = fallen.Spine.AnimationState?.GetCurrent(0)?.Animation?.Name;
            if (order.Count == 0 || order[order.Count - 1] != plays) order.Add(plays);
            string now = $"fallen [{Plays(fallen)}] helper [{Plays(helper)}] letterbox={LetterBox.IsPlaying}";
            if (now != last)
                MP.Log.Info($"[trial] revive-{turn} {at:F2}: {last = now} at={fallen.Spine.AnimationState?.GetCurrent(0)?.TrackTime:F2}/{helper.Spine.AnimationState?.GetCurrent(0)?.TrackTime:F2} time={Time.timeScale:F2}");
            if (at >= next)
            {
                ScreenCapture.CaptureScreenshot(FileName(_role, $"revive-{turn}-{next:F1}.png"));
                next += 0.4f;
            }
            yield return null;
        }
        // From the first frame of the revive on: once kneeling, once getting up, and never on the ground again.
        int begins = order.IndexOf("Downed/revive"), rises = order.FindIndex(name => name.StartsWith("revived"));
        if (begins < 0 || begins > 1 || rises != begins + 1 || order.Skip(rises + 1).Any(name => name.StartsWith("Downed") || name.StartsWith("revived")))
            throw new Exception($"The revive looks wrong: {string.Join(" > ", order)}");
        Mark("filmed-" + turn);
        yield return new WaitUntil(() => Partner("filmed-" + turn));
    }

    private IEnumerator Revive(bool hostFalls)
    {
        string turn = hostFalls ? "host" : "guest";
        bool falls = _host == hostFalls;
        // The game wakes everyone twice after a room is cleared, which is over by the second time.
        yield return Hold(hostFalls ? 0.3f : 4.2f);
        if (falls) yield return TakeDeadlyHit();
        PlayerFarming fallen = falls ? Local : Remote, helper = falls ? Remote : Local;
        yield return new WaitUntil(() => fallen.IsKnockedOut);
        Mark("knockedOut-" + turn);
        yield return new WaitUntil(() => Partner("knockedOut-" + turn));
        // Falling takes a second, and only then can anybody help.
        yield return Hold(1.5f);
        if (!fallen.IsKnockedOut) throw new Exception("Stood up without help");
        if (!falls)
        {
            Local.health.HP = Local.health.totalHP;
            Local.transform.position = Remote.transform.position + Vector3.right * 0.5f;
            var help = Remote.GetComponent<Interaction_CoopRevive>();
            // The host has to see the helper next to the fallen one.
            yield return Hold(0.4f);
            help.OnInteract(Local.state);
        }
        yield return new WaitUntil(() => !fallen.IsKnockedOut);
        yield return FilmRevive(turn, fallen, helper);
        if (fallen.health.HP <= 0f) throw new Exception("Revived without health");
        Local.health.HP = Local.health.totalHP;
        Mark("revived-" + turn);
        yield return new WaitUntil(() => Partner("revived-" + turn));
    }

    private IEnumerator TakeDeadlyHit()
    {
        // A first hit only shows how to dodge.
        for (int hit = 0; !Local.IsKnockedOut && Local.health.HP > 0f; hit++)
        {
            if (hit > 20) throw new Exception("Cannot be hurt");
            Local.health.enabled = true;
            Local.health.invincible = Local.health.untouchable = false;
            Local.health.BlueHearts = Local.health.BlackHearts = Local.health.SpiritHearts = 0f;
            Local.health.HP = 1f;
            Local.health.DealDamage(5f, Local.gameObject, Local.transform.position, false, Health.AttackTypes.Melee, true);
            yield return Pause(0.3f);
        }
    }

    // Both go down, see the results of the run together and come home to the same cult.
    private IEnumerator Fall()
    {
        // The game wakes everyone twice after a room becomes active.
        yield return Hold(4.5f);
        foreach (bool host in new[] { false, true })
        {
            PlayerFarming victim = host == _host ? Local : Remote;
            if (host == _host) yield return TakeDeadlyHit();
            if (!host) yield return new WaitUntil(() => victim.IsKnockedOut);
            if (host && !(_host ? Remote : Local).IsKnockedOut) throw new Exception("The first one stood up again");
            Mark(host ? "hostFell" : "clientFell");
            yield return new WaitUntil(() => Partner(host ? "hostFell" : "clientFell"));
            yield return Hold(1.3f);
        }
        yield return FilmDeath("together");
        if (_closest > 5f) throw new Exception($"The camera does not close in on the last death: {_closest:F1} away");
        UIDeathScreenOverlayController results = null;
        yield return new WaitUntil(() => (results = UnityEngine.Object.FindObjectOfType<UIDeathScreenOverlayController>()) != null);
        // Before anything below waits for the partner.
        long openedAt = DateTime.UtcNow.Ticks;
        _fighting = false;
        Vector3 seen = CameraFollowTarget.Instance.transform.position;
        Mark("fallView", string.Format(CultureInfo.InvariantCulture, "{0:F2}/{1:F2}/{2:F2}/{3}", seen.x, seen.y, seen.z, LetterBox.IsPlaying));
        yield return new WaitUntil(() => Partner("fallView"));
        string[] view = ReadPartner("fallView").Split('/');
        float off = Vector3.Distance(seen, new Vector3(float.Parse(view[0], CultureInfo.InvariantCulture), float.Parse(view[1], CultureInfo.InvariantCulture), float.Parse(view[2], CultureInfo.InvariantCulture)));
        MP.Log.Info($"[trial] the last death: camera at {seen:F2}, {off:F2} from the partner's, letterbox {LetterBox.IsPlaying}/{view[3]}");
        if (off > 0.7f || LetterBox.IsPlaying.ToString() != view[3]) throw new Exception($"The last death looks different: cameras {off:F2} apart, letterbox {LetterBox.IsPlaying}/{view[3]}");
        Mark("leads", string.Join("|", Leads));
        yield return new WaitUntil(() => Partner("leads"));
        MP.Log.Info($"[trial] leads: {string.Join(" | ", Leads)}");
        Mark("heads", string.Join("|", _heads));
        yield return new WaitUntil(() => Partner("heads"));
        MP.Log.Info($"[trial] heads: {string.Join(" | ", _heads)}");
        if (ReadPartner("heads") != string.Join("|", _heads)) throw new Exception($"Different heads: {string.Join("|", _heads)} here, {ReadPartner("heads")} there");
        if (Leads.Except(_heads).Any()) throw new Exception($"A head is not the lead's: {string.Join(", ", Leads.Except(_heads))}");
        string seller = Leads.FirstOrDefault(l => l.Contains("Shopkeeper/Tarot/Intro/0="));
        MP.Log.Info($"[trial] the seller spoke with {seller ?? "nobody"}, the cards circled {_readingFor ?? "nobody"}");
        if (seller != null && !seller.EndsWith("=" + _readingFor)) throw new Exception($"The reading is for {_readingFor}, but {seller}");
        string[] others = ReadPartner("leads").Split('|');
        string different = string.Join(", ", Leads.Except(others).Select(l => l + " only here").Concat(others.Except(Leads).Select(l => l + " only there")));
        if (different.Length > 0 || Leads.Count != others.Length) throw new Exception($"Different leads: {different} ({Leads.Count}/{others.Length})");
        if (!Leads.Any(l => l.EndsWith("Goat")) || !Leads.Any(l => l.EndsWith("Lamb"))) throw new Exception("Only one of the two ever led");
        Mark("resultsAt", openedAt.ToString(CultureInfo.InvariantCulture));
        yield return new WaitUntil(() => Partner("resultsAt"));
        double apart = Math.Abs(TimeSpan.FromTicks(long.Parse(ReadPartner("resultsAt"), CultureInfo.InvariantCulture) - long.Parse(Read(FileName(_role, "resultsAt")), CultureInfo.InvariantCulture)).TotalSeconds);
        MP.Log.Info($"[trial] the end screens opened {apart:F2} s apart");
        if (apart > 0.5) throw new Exception($"The end screens opened {apart:F2} s apart");
        Mark("results");
        yield return new WaitUntil(() => Partner("results"));
        if (_host)
        {
            var next = Field<MMButton>(results, "_continueButton");
            yield return new WaitUntil(() => next.interactable && next.enabled);
            yield return Pause(1f);
            next.onClick.Invoke();
        }
        yield return new WaitUntil(() => MP.Runtime.Session.Phase == ConnectionPhase.InGame && PlayerFarming.Location == FollowerLocation.Base &&
            BiomeBaseManager.Instance != null && !MMTransition.IsPlaying && Local != null && Remote != null && !LetterBox.IsPlaying);
        yield return Pause(5f);
        if (Local.IsKnockedOut || Local.health.HP <= 0f || Local.state.CURRENT_STATE == StateMachine.State.InActive)
            throw new Exception($"Came home {Local.state.CURRENT_STATE} with {Local.health.HP} hearts");
        int bodies = FollowerManager.FollowersAtLocation(FollowerLocation.Base).Count;
        Mark("home", $"{Roster()}|{Inventory.GetItemQuantity(InventoryItem.ITEM_TYPE.LOG)}|{DataManager.Instance.KillsInGame}|{DataManager.Instance.playerDeaths}|{bodies}");
        yield return new WaitUntil(() => Partner("home"));
        if (ReadPartner("home") != Read(FileName(_role, "home"))) throw new Exception("Different cults after the run");
    }

    private IEnumerator Rejoin()
    {
        var biome = BiomeGenerator.Instance;
        string place = $"{biome.Seed}:{biome.CurrentX}:{biome.CurrentY}";
        if (!_host)
        {
            MP.Runtime.Disconnect("Trial");
            MP.Runtime.StartClient(MP.Options.AutoIp, MP.Options.AutoPort);
            // Lost again while the world loads, and joined once more behind the same loading screen.
            yield return new WaitUntil(() => MMTransition.IsPlaying && MP.Runtime.SaveSync.PendingWorldLoad);
            yield return new WaitForSecondsRealtime(0.3f);
            if (!MMTransition.IsPlaying) throw new Exception("The loading screen was over before the second join");
            MP.Runtime.StartClient(MP.Options.AutoIp, MP.Options.AutoPort);
        }
        else yield return new WaitUntil(() => !MP.Runtime.Session.HasRemotePlayers);
        yield return new WaitUntil(() => MP.Runtime.Session.Phase == ConnectionPhase.InGame && MP.Runtime.Session.HasRemotePlayers &&
            Local != null && Remote != null && !MMTransition.IsPlaying && BiomeGenerator.Instance?.CurrentRoom != null);
        yield return Pause(4f);
        biome = BiomeGenerator.Instance;
        if (LetterBox.IsPlaying || MP.Runtime.CutsceneSync.IsPlaying || Local.GoToAndStopping || Local.state.CURRENT_STATE == StateMachine.State.InActive)
            throw new Exception($"No control after rejoining: {Local.state.CURRENT_STATE}");
        string map = string.Join(",", biome.Rooms.Where(r => r.Visited || r.Completed).OrderBy(r => r.x).ThenBy(r => r.y).Select(r => $"{r.x}/{r.y}/{r.Completed}"));
        Mark("rejoined", $"{biome.Seed}:{biome.CurrentX}:{biome.CurrentY}:{map}:{RouteMap()}:{Roster()}");
        yield return new WaitUntil(() => Partner("rejoined"));
        if (_host && !Read(FileName(_role, "rejoined")).StartsWith(place)) throw new Exception("The host moved");
    }
}
