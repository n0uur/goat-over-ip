using System;
using System.Collections.Generic;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using GoatOverIP.Core.Sync;
using HarmonyLib;
using I2.Loc;
using Lamb.UI;
using Lamb.UI.DeathScreen;
using MMTools;
using src.UINavigator;
using UnityEngine;
using UnityEngine.SceneManagement;
using Results = Lamb.UI.DeathScreen.UIDeathScreenOverlayController.Results;

namespace GoatOverIP.Plugin.Runtime
{
    // Scene-level story: endings, quote screens, credits, the end of a run and the native two-way choices that
    // decide them. Both machines run the native code; this keeps them on one answer and in one scene.
    public sealed class StorySyncService
    {
        private const string Quote = "QuoteScreen", CreditsScene = "Credits", Home = "Base Biome 1", Intro = "Game Biome Intro";
        // The partner's own native code normally shows the same thing a moment later.
        private const double NativeGrace = 2.0;
        private const double ChoiceGrace = 1.0;
        private const double SameRoom = 20.0;
        private const double RepeatWindow = 30.0;
        private const double RunWindow = 10.0;
        private const double QuoteFallback = 20.0;

        private static readonly Action<Credits> LeaveCredits =
            AccessTools.MethodDelegate<Action<Credits>>(AccessTools.Method(typeof(Credits), "LoadOverworld"));
        private static readonly System.Reflection.MethodInfo Clicked = AccessTools.Method(typeof(ChoiceIndicator), "OnOptionClicked");
        private static readonly System.Reflection.FieldInfo Option1 = AccessTools.Field(typeof(ChoiceIndicator), "_choice1");
        private static readonly System.Reflection.FieldInfo Option2 = AccessTools.Field(typeof(ChoiceIndicator), "_choice2");
        private static readonly System.Reflection.FieldInfo PromptBox = AccessTools.Field(typeof(ChoiceIndicator), "_promptBox");
        private static readonly System.Reflection.FieldInfo Prompt = AccessTools.Field(typeof(ChoiceIndicator), "_prompt");
        private static readonly System.Reflection.FieldInfo QuoteTypes = AccessTools.Field(typeof(QuoteScreenController), "QuoteType");
        private static readonly System.Reflection.FieldInfo QuoteSkip = AccessTools.Field(typeof(QuoteScreenController), "SkipCallback");

        private readonly MultiplayerRuntime _runtime;
        private readonly Action<byte[], DeliveryMode> _send;
        private readonly FileLogger _log;

        // ---- choices ----
        private readonly CutsceneArbiter _arbiter = new CutsceneArbiter();
        private readonly CutsceneCursor _cursor = new CutsceneCursor();
        private readonly Dictionary<ulong, KeyValuePair<int, double>> _repeats = new Dictionary<ulong, KeyValuePair<int, double>>();
        private ChoiceIndicator _choice;
        private StoryChoice _choiceData;
        private bool _choiceMirrored, _choiceUnsent, _openingMirror, _committing;
        private int _pick = -1;
        private StoryChoice? _offer;
        private double _offerAt;

        // ---- travel ----
        private readonly TravelBook _travel = new TravelBook();
        private readonly SceneBarrier _barrier = new SceneBarrier();
        private string _destination;
        private bool _following, _toShip, _foreignQuote, _ownRun;
        private double _quoteAt;
        private Action _held;
        private string _runName;
        private int _runLocation;
        private double _runAt = double.NegativeInfinity;

        // ---- end of a run ----
        private StoryRoom _room, _roomOffer;
        private double _roomAt = double.NegativeInfinity, _roomOfferAt;
        private bool _hasRoomOffer, _roomFromPartner;
        private int _roomResult, _resultsOffer = -1, _resultsLevels;
        private double _resultsAt;
        private bool _closeResults, _closedResults;
        private float _resultsRun;
        private bool _prologueShown;

        private bool Host => _runtime.Session.IsHost;
        private bool Connected => _runtime.Session.Phase == ConnectionPhase.InGame && _runtime.Session.HasRemotePlayers;
        private CutsceneSyncService Cutscene => _runtime.CutsceneSync;
        private static double Now => Time.unscaledTime;

        public StorySyncService(MultiplayerRuntime runtime, Action<byte[], DeliveryMode> send, FileLogger log)
        {
            _runtime = runtime;
            _send = send;
            _log = log;
        }

        // Every frame while both players are in game.
        public void Tick()
        {
            TickPrologue();
            TickResults();
            TickRoom();
            TickTravel();
            TickChoice();
        }

        // Every packet of type PacketType.StorySync, from either side.
        public void Handle(NetReader r)
        {
            StoryMessage kind = (StoryMessage)r.ReadByte();
            bool hostOnly = kind == StoryMessage.ChoiceJoin || kind == StoryMessage.ChoicePick;
            bool clientOnly = kind == StoryMessage.ChoiceLine || kind == StoryMessage.ChoiceRelease;
            if (Host ? clientOnly : hostOnly) return;
            switch (kind)
            {
                case StoryMessage.Travel:
                    ReceiveTravel(StoryTravel.Read(r));
                    break;
                case StoryMessage.ChoiceOpen:
                    ReceiveChoice(StoryChoice.Read(r));
                    break;
                case StoryMessage.ChoiceJoin:
                {
                    ulong key = ReadKey(r);
                    if (_arbiter.Join(ProtocolConstants.FirstClientPlayerId, key, Now, out CutsceneLine line)) Publish(line);
                    else SendRelease(key, 0);
                    break;
                }
                case StoryMessage.ChoicePick:
                {
                    ulong key = ReadKey(r);
                    uint epoch = r.ReadUInt32();
                    if (_arbiter.Answer(key, epoch, r.ReadInt32(), Now, out CutsceneLine line)) Publish(line);
                    else SendRelease(key, epoch);
                    break;
                }
                case StoryMessage.ChoiceLine:
                    ApplyLine(CutsceneLine.Read(r));
                    break;
                case StoryMessage.ChoiceClose:
                {
                    ulong key = ReadKey(r);
                    uint epoch = r.ReadUInt32();
                    if (Host) _arbiter.Close(ProtocolConstants.FirstClientPlayerId, key, epoch);
                    if (_offer.HasValue && _offer.Value.Script.Key == key) _offer = null;
                    if (_choiceMirrored && _cursor.IsOpen && _cursor.Key == key) DropChoice(destroy: true);
                    break;
                }
                case StoryMessage.ChoiceRelease:
                    _cursor.Release(ReadKey(r), r.ReadUInt32());
                    break;
                case StoryMessage.Room:
                    _roomOffer = (StoryRoom)r.ReadByte();
                    _roomResult = r.ReadInt32();
                    _hasRoomOffer = Cutscene.PartnerHere && _roomOffer >= StoryRoom.DeathCat && _roomOffer <= StoryRoom.Yngya;
                    _roomOfferAt = Now;
                    break;
                case StoryMessage.ResultsOpen:
                    _resultsOffer = r.ReadInt32();
                    _resultsLevels = r.ReadInt32();
                    _resultsRun = r.ReadSingle();
                    _resultsAt = Now;
                    if (!Cutscene.PartnerHere || !Enum.IsDefined(typeof(Results), _resultsOffer) || _resultsLevels < 0 || _resultsLevels > 100) _resultsOffer = -1;
                    break;
                case StoryMessage.ResultsClose:
                    _closeResults = true;
                    break;
            }
        }

        // Host only: the partner just joined or asked for a full refresh.
        public void Resync()
        {
            string scene = SceneManager.GetActiveScene().name;
            RemotePlayerInfo partner = _runtime.Session.GetPrimaryRemote();
            if (!Host || partner == null || partner.SceneName == scene || !StoryTravelRule.IsStory(scene) || scene == Intro) return;
            Announce(partner.SceneName ?? string.Empty, scene, MMTransition.TransitionType.ChangeSceneAutoResume, MMTransition.Effect.BlackFade, 1f, string.Empty);
        }

        // A single-mode scene load replaced every scene object.
        public void LeaveScene()
        {
            string scene = SceneManager.GetActiveScene().name;
            DropChoice(destroy: false);
            _offer = null;
            _repeats.Clear();
            if (Connected) _arbiter.LeaveScene(ProtocolConstants.HostPlayerId, Now);
            _hasRoomOffer = _closeResults = _closedResults = _prologueShown = false;
            _resultsOffer = -1;
            _roomAt = double.NegativeInfinity;
            if (scene == "BufferScene") return;
            _travel.SceneLoaded();
            _barrier.Enter(Now);
            _held = null;
            if (scene == Quote) _quoteAt = Now;
            else _foreignQuote = false;
        }

        // Disconnected.
        public void Reset()
        {
            // The answer this player already gave is now simply their own.
            if (_pick >= 0 && _choice != null && !_choiceMirrored) Commit(_pick);
            DropChoice(destroy: _choiceMirrored);
            _offer = null;
            _arbiter.Clear();
            _cursor.Reset();
            _repeats.Clear();
            _travel.Reset();
            _destination = null;
            _hasRoomOffer = _closeResults = false;
            _resultsOffer = -1;
            Cutscene.Forget();
            _runtime.SplitLocationSync.EndCeremonies();

            Action held = _held;
            _held = null;
            if (_foreignQuote && SceneManager.GetActiveScene().name == Quote)
            {
                _foreignQuote = false;
                GoHome();
            }
            else held?.Invoke();
        }

        // ---------------- CHOICES ----------------

        internal void OnChoiceShown(ChoiceIndicator indicator, string term1, string subtitle1, string term2, string subtitle2, Vector3 position)
        {
            if (_openingMirror || !Cutscene.PartnerHere) return;
            string owner = Cutscene.CallerName();
            if (!CutscenePolicy.IsShared(owner, CutsceneSyncService.AtHome)) return;

            string[] terms = { CutsceneSyncService.KnownTerm(term1), CutsceneSyncService.KnownTerm(term2) };
            ulong plain = CutscenePolicy.Key(owner, terms);
            // The same question can be asked several times in a row. A slow partner must not get the answer to the next one.
            int repeat = _repeats.TryGetValue(plain, out KeyValuePair<int, double> last) && Now - last.Value < RepeatWindow ? last.Key + 1 : 0;
            _repeats[plain] = new KeyValuePair<int, double>(repeat, Now);

            CutsceneScript script = new CutsceneScript
            {
                Scope = CutsceneSyncService.CurrentScope(),
                Key = CutscenePolicy.Key(owner, new[] { terms[0], terms[1], repeat.ToString() }),
                EndsInChoice = true
            };
            script.Entries.Add(new CutsceneEntry());
            script.Responses.Add(term1);
            script.Responses.Add(term2);

            DropChoice(destroy: true);
            if (_offer.HasValue && _offer.Value.Script.Key == script.Key) _offer = null;
            _choice = indicator;
            _choiceMirrored = false;
            _choiceUnsent = true;
            _choiceData = new StoryChoice
            {
                Script = script, Subtitle1 = subtitle1, Subtitle2 = subtitle2,
                X = position.x, Y = position.y, Z = position.z
            };
            _cursor.Open(script.Key, 0);
            if (Host) Publish(_arbiter.Open(ProtocolConstants.HostPlayerId, script, Now));
            _log.Info($"[STORY] Choice {script.Key:X16} from {owner}.");
        }

        // False: the host decides first, TickChoice then clicks the confirmed option natively.
        internal bool BeforeChoice(ChoiceIndicator indicator, ChoiceIndicator.ChoiceOption option)
        {
            if (_committing || _choice != indicator || !_cursor.IsOpen) return true;
            int answer = option.Button == ((ChoiceIndicator.ChoiceOption)Option1.GetValue(indicator)).Button ? 0 : 1;
            CutscenePress press = _cursor.Press(0, Now, irreversible: true);
            if (press == CutscenePress.Local) return true;
            if (press == CutscenePress.Wait) return false;
            _pick = answer;
            if (!Host) SendChoice(StoryMessage.ChoicePick, w => w.WriteInt32(answer));
            else if (_arbiter.Answer(_cursor.Key, _cursor.Epoch, answer, Now, out CutsceneLine line)) Publish(line);
            else return true;
            return false;
        }

        private void ReceiveChoice(StoryChoice choice)
        {
            if (Host) Publish(_arbiter.Open(ProtocolConstants.FirstClientPlayerId, choice.Script, Now));
            if (_cursor.IsOpen && _cursor.Key == choice.Script.Key) return;
            _offer = choice;
            _offerAt = Now;
        }

        private void ApplyLine(CutsceneLine line)
        {
            if (!_cursor.Apply(line) && line.Answer >= 0 && _offer.HasValue && _offer.Value.Script.Key == line.Key) _offer = null;
        }

        private void Publish(CutsceneLine line)
        {
            ApplyLine(line);
            Send(StoryMessage.ChoiceLine, line.Write);
        }

        private void TickChoice()
        {
            if (_choiceUnsent && _choice != null)
            {
                // The prompt and offset are set right after native Show.
                _choiceUnsent = false;
                _choiceData.OffsetX = _choice.Offset.x;
                _choiceData.OffsetY = _choice.Offset.y;
                if (((GameObject)PromptBox.GetValue(_choice)).activeSelf) _choiceData.Prompt = ((Localize)Prompt.GetValue(_choice)).Term;
                Send(StoryMessage.ChoiceOpen, _choiceData.Write);
            }
            if (_cursor.IsOpen)
            {
                if (_choice == null) DropChoice(destroy: false);
                else
                {
                    int answer = _cursor.Released ? _pick : _cursor.Answer;
                    if (answer >= 0) Commit(answer);
                }
            }
            if (!_offer.HasValue || _cursor.IsOpen || Now - _offerAt < ChoiceGrace || !Cutscene.IsMirroring) return;
            StoryChoice offer = _offer.Value;
            _offer = null;
            if (offer.Script.Scope.Equals(CutsceneSyncService.CurrentScope())) OpenMirroredChoice(offer);
        }

        private void Commit(int answer)
        {
            ChoiceIndicator indicator = _choice;
            bool mirrored = _choiceMirrored;
            object option = (answer == 0 ? Option1 : Option2).GetValue(indicator);
            bool both = !mirrored && Cutscene.IsRunningShared;
            DropChoice(destroy: false);
            _committing = true;
            try
            {
                if (both) Cutscene.RunShared(() => Clicked.Invoke(indicator, new[] { option }));
                else Clicked.Invoke(indicator, new[] { option });
            }
            finally
            {
                _committing = false;
            }
        }

        private void OpenMirroredChoice(StoryChoice choice)
        {
            GameObject canvas = GameObject.FindWithTag("Canvas");
            UnityEngine.Object prefab = Resources.Load("Prefabs/UI/Choice Indicator");
            if (canvas == null || prefab == null) return;
            ulong key = choice.Script.Key;
            CutsceneLine line = default;
            if (Host && (!_arbiter.Join(ProtocolConstants.HostPlayerId, key, Now, out line) || line.Answer >= 0)) return;

            GameObject item = (GameObject)UnityEngine.Object.Instantiate(prefab, canvas.transform);
            item.SetActive(true);
            _choice = item.GetComponent<ChoiceIndicator>();
            _choice.Offset = new Vector3(choice.OffsetX, choice.OffsetY);
            _choiceMirrored = true;
            _choiceData = choice;
            _cursor.Open(key, 0);
            _openingMirror = true;
            try
            {
                _choice.Show(choice.Script.Responses[0], choice.Subtitle1, choice.Script.Responses[1], choice.Subtitle2, null, null,
                    new Vector3(choice.X, choice.Y, choice.Z), forceUpdate: true);
            }
            finally
            {
                _openingMirror = false;
            }
            if (!string.IsNullOrEmpty(choice.Prompt)) _choice.ShowPrompt(choice.Prompt);
            if (Host) _cursor.Apply(line);
            else Send(StoryMessage.ChoiceJoin, w => w.WriteInt64(unchecked((long)key)));
        }

        private void DropChoice(bool destroy)
        {
            if (_cursor.IsOpen)
            {
                if (Host) _arbiter.Close(ProtocolConstants.HostPlayerId, _cursor.Key, _cursor.Epoch);
                if (Connected) SendChoice(StoryMessage.ChoiceClose, w => { });
                _cursor.Close();
            }
            if (destroy && _choiceMirrored && _choice != null) UnityEngine.Object.Destroy(_choice.gameObject);
            _choice = null;
            _choiceMirrored = _choiceUnsent = false;
            _pick = -1;
        }

        // ---------------- TRAVEL ----------------

        internal void OnNewRun(string name, FollowerLocation location)
        {
            _runName = name ?? string.Empty;
            _runLocation = (int)location;
            _runAt = Now;
        }

        internal void BeginToShip() => _toShip = true;
        internal void EndToShip() => _toShip = false;

        // Before every native transition. False holds it until the slower player has seen this ending scene.
        internal bool BeforeTransition(MMTransition.TransitionType type, MMTransition.Effect effect, string scene, float duration,
            string title, Action callback, Action loaded)
        {
            if (!Connected || _following || MMTransition.IsPlaying || _runtime.SaveSync.IsApplyingSnapshot ||
                _runtime.CrusadeSync.AuthorizedGate != null || _runtime.CrusadeSync.IsStartingTest) return true;
            string from = SceneManager.GetActiveScene().name;
            if (!StoryTravelRule.TakesBoth(from, scene)) return true;

            RemotePlayerInfo partner = _runtime.Session.GetPrimaryRemote();
            if ((from == Quote || from == CreditsScene) && !_travel.HasPending && !_barrier.MayLeave(from, partner?.SceneName, Now))
            {
                bool toShip = _toShip;
                _held = () =>
                {
                    _toShip = toShip;
                    try { MMTransition.Play(type, effect, scene, duration, title, callback, loaded); }
                    finally { _toShip = false; }
                };
                _runtime.ShowToast("Waiting for your partner...");
                return false;
            }
            Announce(from, scene, type, effect, duration, title);
            return true;
        }

        private void Announce(string from, string scene, MMTransition.TransitionType type, MMTransition.Effect effect, float duration, string title)
        {
            StoryTravel travel = new StoryTravel
            {
                FromScene = from, Scene = scene, Title = title ?? string.Empty,
                Transition = (byte)type, Effect = (byte)effect, Duration = Mathf.Clamp(duration, 0.1f, 60f),
                EndsRun = _toShip,
                StartsRun = StoryTravelRule.IsDungeon(scene) && Now - _runAt < RunWindow,
                Quotes = new List<int>()
            };
            _ownRun = travel.StartsRun && !Host;
            if (!_ownRun) Cutscene.KeepShared();
            if (travel.StartsRun)
            {
                travel.RunName = _runName;
                travel.RunLocation = _runLocation;
                // BiomeGenerator draws its seed from here when the scene has loaded.
                travel.Seed = UnityEngine.Random.Range(int.MinValue, int.MaxValue);
                DataManager.RandomSeed = new System.Random(travel.Seed);
                travel.Layer = GameManager.CurrentDungeonLayer;
                travel.PreviousLayer = GameManager.PreviousDungeonLayer;
                travel.UseAllLayers = GameManager.DungeonUseAllLayers;
                travel.EndlessLevel = GameManager.DungeonEndlessLevel;
                ScenarioData scenario = scene == "Dungeon Sandbox" ? DungeonSandboxManager.CurrentScenario : null;
                travel.ScenarioType = scenario != null ? (int)scenario.ScenarioType : -1;
                travel.ScenarioIndex = scenario != null ? scenario.ScenarioIndex : -1;
                travel.ScenarioFleece = DungeonSandboxManager.CurrentFleece;
            }
            if (scene == Quote && QuoteTypes.GetValue(null) is List<QuoteScreenController.QuoteTypes> quotes)
                foreach (QuoteScreenController.QuoteTypes quote in quotes) travel.Quotes.Add((int)quote);

            travel = _travel.Announce(travel);
            _destination = scene;
            _runtime.CultState.Flush();
            Send(StoryMessage.Travel, travel.Write);
            _log.Info($"[STORY] Travel {travel.Id}: {from} -> {scene} (ends run {travel.EndsRun}, starts run {travel.StartsRun}).");
        }

        private void ReceiveTravel(StoryTravel travel)
        {
            string scene = SceneManager.GetActiveScene().name;
            if (!StoryTravelRule.TakesBoth(travel.FromScene, travel.Scene)) return;
            // A client on its own trip cannot end a run the host is still playing.
            if (Host && travel.FromScene != scene && StoryTravelRule.IsDungeon(scene)) return;
            if (!_travel.Receive(travel, fromHost: !Host, Now)) return;
            _held = null;
            _ownRun = false;
        }

        private void TickTravel()
        {
            string scene = SceneManager.GetActiveScene().name;
            if (_destination != null)
            {
                if (scene == _destination && !MMTransition.IsPlaying) _destination = null;
                else if (!_ownRun) Cutscene.KeepShared();
            }
            switch (_travel.Step(scene, MMTransition.IsPlaying, Cutscene.IsRunningNative || OpenResults != null, Now))
            {
                case TravelStep.Follow:
                    Follow(_travel.Pending);
                    return;
                case TravelStep.Wait:
                    Cutscene.KeepShared();
                    return;
            }
            RemotePlayerInfo partner = _runtime.Session.GetPrimaryRemote();
            if (_held != null && _barrier.MayLeave(scene, partner?.SceneName, Now))
            {
                Action held = _held;
                _held = null;
                held();
            }
            else if (_foreignQuote && scene == Quote && Now - _quoteAt > QuoteFallback)
            {
                _foreignQuote = false;
                GoHome();
            }
        }

        private void Follow(StoryTravel travel)
        {
            string scene = SceneManager.GetActiveScene().name;
            _log.Info($"[STORY] Following partner to {travel.Scene}.");
            _following = true;
            try
            {
                Cutscene.KeepShared();
                DropChoice(destroy: true);
                if (UIDeathScreenOverlayController.Instance != null) UIDeathScreenOverlayController.Instance.Hide(immediate: true);
                UIMenuBase.ActiveMenus.Clear();
                MonoSingleton<UINavigatorNew>.Instance.Clear();
                Time.timeScale = 1f;
                _destination = travel.Scene;

                // This machine runs the same ending: its own native continuation does everything the scene change needs.
                if (scene == Quote && !_foreignQuote && QuoteSkip.GetValue(null) is Action skip)
                {
                    skip();
                    return;
                }
                if (scene == CreditsScene)
                {
                    Credits credits = UnityEngine.Object.FindObjectOfType<Credits>();
                    if (credits != null)
                    {
                        LeaveCredits(credits);
                        return;
                    }
                }
                if (travel.StartsRun) StartRun(travel);
                if (travel.Scene == Quote)
                {
                    var quotes = new List<QuoteScreenController.QuoteTypes>();
                    foreach (int quote in travel.Quotes)
                        if (Enum.IsDefined(typeof(QuoteScreenController.QuoteTypes), quote)) quotes.Add((QuoteScreenController.QuoteTypes)quote);
                    if (quotes.Count == 0) quotes.Add(QuoteScreenController.QuoteTypes.QuoteBoss5);
                    // Only the partner's machine knows what comes next; its next travel message brings it.
                    QuoteScreenController.Init(quotes, () => { }, () => { });
                    _foreignQuote = true;
                }

                float duration = Mathf.Min(travel.Duration, 1f);
                MMTransition.Effect effect = Enum.IsDefined(typeof(MMTransition.Effect), (int)travel.Effect)
                    ? (MMTransition.Effect)travel.Effect : MMTransition.Effect.BlackFade;
                if (travel.EndsRun)
                {
                    GameManager.ToShip(travel.Scene, duration, effect);
                    return;
                }
                MMTransition.TransitionType type = travel.Transition == (byte)MMTransition.TransitionType.ChangeSceneAutoResume
                    ? MMTransition.TransitionType.ChangeSceneAutoResume : MMTransition.TransitionType.ChangeRoomWaitToResume;
                bool ending = travel.Scene == CreditsScene;
                MMTransition.Play(type, effect, travel.Scene, duration, travel.Title, () =>
                {
                    Time.timeScale = 1f;
                    if (ending) DataManager.ResetRunData();
                    SaveAndLoad.Save();
                });
            }
            finally
            {
                _following = false;
            }
        }

        private void StartRun(StoryTravel travel)
        {
            DataManager cult = DataManager.Instance;
            // The partner's own start already counted this run, and those numbers arrived with it.
            int run = cult.dungeonRun, sinceFirst = cult.DungeonRunsSinceBeatingFirstDungeon;
            GameManager.CurrentDungeonLayer = travel.Layer;
            GameManager.PreviousDungeonLayer = travel.PreviousLayer;
            GameManager.DungeonUseAllLayers = travel.UseAllLayers;
            if (travel.ScenarioType >= 0)
            {
                foreach (ScenarioData scenario in DungeonSandboxManager.ScenarioData)
                {
                    if ((int)scenario.ScenarioType != travel.ScenarioType || scenario.ScenarioIndex != travel.ScenarioIndex) continue;
                    scenario.FleeceType = travel.ScenarioFleece;
                    DungeonSandboxManager.CurrentScenario = scenario;
                    DungeonSandboxManager.CurrentFleece = travel.ScenarioFleece;
                    break;
                }
            }
            GameManager.NewRun(travel.RunName, InDungeon: false, (FollowerLocation)travel.RunLocation);
            GameManager.DungeonEndlessLevel = travel.EndlessLevel;
            DataManager.RandomSeed = new System.Random(travel.Seed);
            cult.dungeonRun = run;
            cult.DungeonRunsSinceBeatingFirstDungeon = sinceFirst;
        }

        private void GoHome()
        {
            _following = true;
            try
            {
                Time.timeScale = 1f;
                _destination = Home;
                GameManager.ToShip(Home, 1f);
            }
            finally
            {
                _following = false;
            }
        }

        // ---------------- END OF A RUN ----------------

        internal void OnResultsShown(Results result, int levels)
        {
            _closedResults = false;
            if (_resultsOffer >= 0)
            {
                _resultsOffer = -1;
                return;
            }
            if (!Connected || !StoryTravelRule.IsDungeon(SceneManager.GetActiveScene().name)) return;
            Cutscene.KeepShared();
            Send(StoryMessage.ResultsOpen, w =>
            {
                w.WriteInt32((int)result);
                w.WriteInt32(levels);
                w.WriteSingle(Time.time - DataManager.Instance.dungeonRunDuration);
            });
        }

        internal void OnResultsClosing()
        {
            if (!Connected || _closedResults || !StoryTravelRule.IsDungeon(SceneManager.GetActiveScene().name)) return;
            _closedResults = true;
            Send(StoryMessage.ResultsClose, w => { });
        }

        private void TickResults()
        {
            UIDeathScreenOverlayController screen = UIDeathScreenOverlayController.Instance;
            bool open = screen != null && screen.gameObject.activeInHierarchy;
            if (open)
            {
                _resultsOffer = -1;
                if (StoryTravelRule.IsDungeon(SceneManager.GetActiveScene().name)) Cutscene.KeepShared();
                if (_closeResults && !screen.IsShowing && !screen.IsHiding)
                {
                    _closeResults = false;
                    _closedResults = true;
                    screen.Hide();
                }
                return;
            }
            if (_resultsOffer < 0)
            {
                _closeResults = false;
                return;
            }
            // This machine may be about to open the same screen by itself. Not when both have fallen or the Lamb took them home: only the
            // host plays that.
            bool escaped = _resultsOffer == (int)Results.Escaped;
            if (_resultsOffer != (int)Results.Killed && !escaped && Now - _resultsAt < NativeGrace || MMTransition.IsPlaying) return;
            // Somebody who joined on the way has no idea when it began.
            if (_resultsRun >= 0f)
                using (_runtime.CultState.Quiet()) DataManager.Instance.dungeonRunDuration = Time.time - _resultsRun;
            MonoSingleton<UIManager>.Instance.ShowDeathScreenOverlay((Results)_resultsOffer, _resultsLevels);
            if (!escaped) return;
            AudioManager.Instance.PlayOneShot("event:/pentagram_platform/pentagram_platform_curse");
            AudioManager.Instance.PlayOneShot("event:/ui/heretics_defeated");
            AudioManager.Instance.PlayMusic("event:/music/game_over/game_over");
        }

        /// <summary>The guest's screen counts what the crusade brought, and what of it is lost. The host has counted already.</summary>
        internal bool CountsBag => _runtime.Session.IsClient && (_resultsOffer >= 0 || OpenResults != null);

        // A second native caller gets the screen that is already open.
        internal static UIDeathScreenOverlayController OpenResults
        {
            get
            {
                UIDeathScreenOverlayController screen = UIDeathScreenOverlayController.Instance;
                return screen != null && screen.gameObject.activeInHierarchy ? screen : null;
            }
        }

        internal void OnRoomPlayed(StoryRoom room)
        {
            _room = room;
            _roomAt = Now;
            if (!Connected) return;
            Cutscene.KeepShared();
            if (_roomFromPartner) return;
            Send(StoryMessage.Room, w =>
            {
                w.WriteByte((byte)room);
                w.WriteInt32((int)UIDeathScreenOverlayController.Result);
            });
        }

        private void TickRoom()
        {
            if (!_hasRoomOffer) return;
            if (_room == _roomOffer && Now - _roomAt < SameRoom)
            {
                _hasRoomOffer = false;
                return;
            }
            Cutscene.KeepShared();
            // Results screen first: closing it natively leads into the same room.
            if (OpenResults != null) _closeResults = true;
            if (MMTransition.IsPlaying || Now - _roomOfferAt < NativeGrace) return;
            _hasRoomOffer = false;
            if (OpenResults != null) OpenResults.Hide(immediate: true);
            UIMenuBase.ActiveMenus.Clear();
            Time.timeScale = 1f;
            UIDeathScreenOverlayController.Result = (Results)_roomResult;
            if (RespawnRoomManager.Instance != null) RespawnRoomManager.Instance.gameObject.SetActive(false);
            _roomFromPartner = true;
            try
            {
                switch (_roomOffer)
                {
                    case StoryRoom.DeathCat:
                        DeathCatRoomManager.Play();
                        break;
                    case StoryRoom.MysticSeller:
                        MysticShopKeeperManager.Play();
                        MysticShopKeeperManager.Instance.transform.parent = null;
                        break;
                    case StoryRoom.Yngya:
                        YngyaRoomManager.Play();
                        break;
                }
            }
            finally
            {
                _roomFromPartner = false;
            }
        }

        // Both keep playing after the credits. Vanilla's main menu would end the session.
        internal void BeforeLeavingCredits()
        {
            if (Connected) Credits.GoToMainMenu = false;
        }

        // ---------------- PROLOGUE ----------------

        // The prologue shows the execution first and creates the playable lamb on demand. A partner who joins skips
        // to the playable part, where the native co-op goat can exist.
        private void TickPrologue()
        {
            if (Host || _prologueShown || SceneManager.GetActiveScene().name != Intro || MMTransition.IsPlaying ||
                PlayerFarming.players.Count > 0 || GameObject.FindWithTag("Player") == null) return;
            IntroManager intro = UnityEngine.Object.FindObjectOfType<IntroManager>();
            if (intro == null || intro.BiomeGenerator == null || intro.BiomeGenerator.CurrentRoom?.generateRoom == null) return;
            _prologueShown = true;
            intro.ToggleGameScene();
        }

        // ---------------- HELPERS ----------------

        private void Send(StoryMessage kind, Action<NetWriter> write)
        {
            NetWriter w = new NetWriter(PacketType.StorySync, 128);
            w.WriteByte((byte)kind);
            write(w);
            _send(w.ToArray(), DeliveryMode.ReliableOrdered);
        }

        private void SendChoice(StoryMessage kind, Action<NetWriter> write)
        {
            ulong key = _cursor.Key;
            uint epoch = _cursor.Epoch;
            Send(kind, w =>
            {
                w.WriteInt64(unchecked((long)key));
                w.WriteUInt32(epoch);
                write(w);
            });
        }

        private void SendRelease(ulong key, uint epoch) => Send(StoryMessage.ChoiceRelease, w =>
        {
            w.WriteInt64(unchecked((long)key));
            w.WriteUInt32(epoch);
        });

        private static ulong ReadKey(NetReader r) => unchecked((ulong)r.ReadInt64());
    }
}
