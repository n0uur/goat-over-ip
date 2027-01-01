using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using GoatOverIP.Core.Sync;
using Data.Serialization;
using MessagePack;
using HarmonyLib;
using I2.Loc;
using Lamb.UI;
using Lamb.UI.Menus.DoctrineChoicesMenu;
using MMBiomeGeneration;
using MMTools;
using Spine;
using src.UINavigator;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // Extends vanilla's shared-screen story to two screens. Three cooperating parts:
    //  - Triggers: the native entry point one player set off is run on the partner's machine as well.
    //  - Dialogue: the host decides line, answer and skip; both machines apply them through native methods.
    //  - Mirror: when only one machine runs the sequence, the partner sees its camera, letterbox and dialogue.
    public sealed class CutsceneSyncService
    {
        private const double NativeStageGrace = 0.5;
        private const double NativeDialogueGrace = 1.0;
        private const double ViewInterval = 0.08;
        private const double ViewTimeout = 4.0;
        private const double SkipWindow = 5.0;
        private const float MaxObjectDistance = 6f;
        // Two players using the same object at once; both machines already started it.
        private const double SameInteraction = 5.0;
        // Native callbacks often finish a few frames after the visible part.
        private const double SharedLinger = 1.0;
        private const double StuckAfter = 4.0;

        private static readonly Action<MMConversation> NextClicked =
            AccessTools.MethodDelegate<Action<MMConversation>>(AccessTools.Method(typeof(MMConversation), "HandleNextClicked"));
        private static readonly Action<MMConversation, int> GiveAnswer =
            AccessTools.MethodDelegate<Action<MMConversation, int>>(AccessTools.Method(typeof(MMConversation), "OnGiveAnswer"));
        private static readonly Action<CameraFollowTarget, bool> SetCameraMoving =
            AccessTools.MethodDelegate<Action<CameraFollowTarget, bool>>(
                AccessTools.PropertySetter(typeof(CameraFollowTarget), nameof(CameraFollowTarget.IsMoving)));

        // Boss rooms where walking in starts the sequence; "triggered" is their native started flag.
        internal static readonly Type[] WalkInRituals =
        {
            typeof(WormBossIntroRitual), typeof(FrogBossIntroRitual), typeof(JellyBossIntroRitual),
            typeof(SpiderBossIntroRitual), typeof(ExecutionerBossIntroRitual)
        };
        // Story objects whose sequence only starts for the player who uses them, although it ends or changes the
        // run for both.
        internal static readonly Type[] SharedInteractions =
        {
            typeof(Interaction_FinalBossAltar), typeof(Interaction_MonsterHeart), typeof(Interaction_BossPortal),
            typeof(Interaction_TeleportHome), typeof(Interaction_MarkOfYngya), typeof(Interaction_RatooRescue),
            typeof(Interaction_BaalRescue), typeof(Interaction_FirstFreeFollower), typeof(Interaction_FollowerSpawnWarriorTrio),
            typeof(Interaction_DLCMountainShrine), typeof(Interaction_TempleBossDoor)
        };
        private static readonly Dictionary<string, Type> SceneTriggers = BuildSceneTriggers();

        private sealed class PendingTrigger
        {
            public CutsceneTrigger Trigger;
            public double At;
        }

        // A native coroutine both machines run. It keeps the sequence shared through parts without dialogue.
        private sealed class SharedRun : IEnumerator
        {
            private const double LongestWait = 20.0;
            private readonly CutsceneSyncService _sync;
            private readonly MonoBehaviour _owner;
            private readonly IEnumerator _native;
            private double _steppedAt;

            public SharedRun(CutsceneSyncService sync, MonoBehaviour owner, IEnumerator native)
            {
                _sync = sync;
                _owner = owner;
                _native = native;
            }

            // Native code can stop a coroutine without telling it.
            public bool Over => _owner == null || Now - _steppedAt > LongestWait;
            public object Current => _native.Current;

            public bool MoveNext()
            {
                _steppedAt = Now;
                bool shared = _sync.PartnerHere && !AtHome;
                if (shared)
                {
                    if (!_sync._runs.Contains(this)) _sync._runs.Add(this);
                    _sync.BeginShared();
                    _sync._stepping++;
                }
                bool more = false;
                PlayerFarming before = shared ? _sync.TakeLead() : null;
                try
                {
                    more = _native.MoveNext();
                }
                finally
                {
                    if (shared) _sync._stepping--;
                    if (shared) _sync.LeaveLead(before);
                    if (!more) _sync._runs.Remove(this);
                }
                return more;
            }

            public void Reset() => _native.Reset();
        }

        private readonly MultiplayerRuntime _runtime;
        private readonly Action<byte[], DeliveryMode> _send;
        private readonly FileLogger _log;

        private readonly CutsceneArbiter _arbiter = new CutsceneArbiter();
        private readonly CutsceneCursor _cursor = new CutsceneCursor();

        // The dialogue on this machine's screen, native or mirrored.
        private ConversationObject _conversation;
        private string _conversationOwner;
        private bool _conversationShared, _conversationMirrored, _endsInChoice;
        private int _doctrinePick = -1;
        private bool _pressing, _committing;

        // Both machines run the current sequence natively.
        private readonly List<SharedRun> _runs = new List<SharedRun>();
        private bool _shared, _checkControl, _holding;
        private double _sharedUntil, _stuckSince;
        private int _stepping;
        private IDisposable _quiet;

        // A native sequence running here that the partner may have to mirror.
        private bool _stageEligible, _stageLetterbox, _ownStage;
        private uint _stageId, _viewSequence;
        private CutsceneScope _stageScope;
        private double _nextView, _freeSince;

        // The partner's sequence.
        private bool _offered, _mirroring, _applyingMirror, _hasView;
        private uint _offerId, _unwatched;
        private CutsceneScope _offerScope;
        private bool _offerLetterbox;
        private double _offerAt, _viewAt, _scriptAt;
        private CutsceneView _view;
        private CutsceneScript _script;
        private GameManager _mirrorGame;
        private readonly List<GameObject> _standIns = new List<GameObject>();

        private readonly List<PendingTrigger> _triggers = new List<PendingTrigger>();
        private readonly Dictionary<int, double> _started = new Dictionary<int, double>();
        private double _nextTrigger;
        private bool _replaying;

        // Who the current shared sequence is about, on both machines: whoever started it, or the Lamb if nobody did.
        private bool _goatLeads;

        private bool _skipPrompt;
        private double _skipUntil, _skipRequestedAt;

        private string _lastInteraction;
        private int _lastInteractionFrame;
        private bool _speaking;

        // A shared sequence is on screen, whichever machine runs it.
        public bool IsPlaying => _ownStage || _mirroring || _cursor.IsOpen;
        // Only the partner runs the sequence, so their avatar must keep following the network.
        public bool IsMirroring => _mirroring;
        // The host performs everything this client is watching or running along: its results are the real ones.
        // False while the client performs something on its own.
        public bool SuppressClientWorldEffects => _runtime.Session.IsClient && Connected && (_shared || _mirroring);
        // Both machines are in the same native sequence, which normally also ends the same way on both.
        internal bool IsRunningShared => _shared;
        internal bool IsRunningNative => _runs.Count > 0 || _ownStage;

        private bool Host => _runtime.Session.IsHost;
        private bool Connected => _runtime.Session.Phase == ConnectionPhase.InGame && _runtime.Session.HasRemotePlayers;
        internal bool PartnerHere
        {
            get
            {
                if (!Connected) return false;
                RemotePlayerInfo partner = _runtime.Session.GetPrimaryRemote();
                return partner.HasState && partner.Location == (int)PlayerFarming.Location;
            }
        }

        private static double Now => Time.unscaledTime;
        internal static bool AtHome => PlayerFarming.Location == FollowerLocation.Base || PlayerFarming.Location == FollowerLocation.Church;
        private static bool InStage => CameraFollowTarget.Instance != null && CameraFollowTarget.Instance.IN_CONVERSATION;
        private static bool PersonalUiOpen => UIMenuBase.ActiveMenus.Count > 0 || PlacementObject.Instance != null;
        // The partner's altar menu may get here before the scene around it does. It is not this player's own business.
        private bool BusyWithOwnUi => PersonalUiOpen && !_runtime.SplitLocationSync.IsWatchingAltar;

        public CutsceneSyncService(MultiplayerRuntime runtime, Action<byte[], DeliveryMode> send, FileLogger log)
        {
            _runtime = runtime;
            _send = send;
            _log = log;
        }

        // ---------------- LIFECYCLE ----------------

        public void Tick()
        {
            if (!Connected) return;
            TrackDialogue();
            TrackStage();
            ApplyTriggers();
            UpdateMirror();
            ApplyCommittedLine();
            TrackShared();
            RestoreControl();
        }

        // ---------------- SEQUENCES BOTH MACHINES RUN ----------------

        // Called before native code changes anything, so a client never sends the results as its own.
        internal void BeginShared()
        {
            if (!Connected) return;
            _shared = true;
            _sharedUntil = Now + SharedLinger;
            HoldEffects();
        }

        // The shared run is moving between scenes or showing its results.
        internal void KeepShared() => BeginShared();

        private void HoldEffects()
        {
            bool hold = SuppressClientWorldEffects;
            if (hold != _holding) _log.Info(hold ? $"[CUTSCENE] The host's results count now (shared={_shared}, watching={_mirroring})." : "[CUTSCENE] Own actions count again.");
            _holding = hold;
            if (hold && _quiet == null) _quiet = _runtime.CultState.Quiet();
            else if (!hold && _quiet != null)
            {
                _quiet.Dispose();
                _quiet = null;
            }
        }

        internal IEnumerator WatchShared(MonoBehaviour owner, IEnumerator native) => new SharedRun(this, owner, native);

        // Runs a native callback on this machine that the partner's machine runs as well.
        internal void RunShared(Action callback)
        {
            BeginShared();
            _stepping++;
            PlayerFarming before = TakeLead();
            try
            {
                callback();
            }
            finally
            {
                _stepping--;
                LeaveLead(before);
            }
        }

        // ---------------- WHO LEADS ----------------

        // Native co-op has one main player at a time: the one who pressed the button, otherwise the Lamb. Outside of shared
        // sequences each machine takes its own player for that.
        internal bool InSharedCode => PartnerHere && (_stepping > 0 || _replaying || _speaking);

        private void SetLead(PlayerFarming actor)
        {
            if (actor != null) _goatLeads = !actor.isLamb;
        }

        private PlayerFarming TakeLead()
        {
            PlayerFarming before = PlayerFarming.Instance;
            // Once a scene is on screen the native code hands the lead on by itself.
            if (_runtime.NativeSequencePlaying) return before;
            PlayerFarming lead = FindPlayer(!_goatLeads);
            if (lead != null) PlayerFarming.Instance = lead;
            return before;
        }

        private void LeaveLead(PlayerFarming before)
        {
            if (before != null && !_runtime.NativeSequencePlaying) PlayerFarming.Instance = before;
        }

        private void TrackShared()
        {
            _runs.RemoveAll(run => run.Over);
            if (_shared)
            {
                _checkControl = true;
                if (_runs.Count > 0 || IsPlaying) _sharedUntil = Now + SharedLinger;
                else if (Now >= _sharedUntil)
                {
                    _shared = _goatLeads = false;
                    // Whatever both copies of the scene handed out, only this one counted.
                    if (Host) _runtime.WorldSync.HostBroadcastInventorySnapshot();
                }
            }
            else if (IsPlaying) _checkControl = true;
            HoldEffects();
        }

        // Native cleanup sometimes only knows the player who started the sequence and leaves the other one frozen.
        private void RestoreControl()
        {
            if (!_checkControl) return;
            PlayerFarming local = _runtime.RemotePlayers.LocalPlayer;
            StateMachine.State state = local != null && local.state != null ? local.state.CURRENT_STATE : StateMachine.State.InActive;
            bool stuck = local != null && state == StateMachine.State.InActive && !_runtime.Arrival.Holds && !_shared && !IsPlaying && !InStage &&
                !LetterBox.IsPlaying && !MMConversation.isPlaying && !MMTransition.IsPlaying && !PersonalUiOpen &&
                !local.GoToAndStopping && Time.timeScale > 0f;
            if (!stuck)
            {
                _stuckSince = Now;
                if (state == StateMachine.State.Idle || state == StateMachine.State.Moving) _checkControl = _shared || IsPlaying;
                return;
            }
            if (Now - _stuckSince < StuckAfter) return;
            _checkControl = false;
            _log.Warn("[CUTSCENE] Player was still frozen after a sequence, control restored.");
            GameManager.GetInstance()?.OnConversationEnd();
        }

        // Scene loads and disconnects. The host keeps deciding answers its partner is still choosing.
        public void Reset()
        {
            // The partner left before answering; the card this player picked is theirs to take.
            if (!Connected && _doctrinePick >= 0 && !_conversationMirrored) ApplyDoctrine(_doctrinePick);
            if (_ownStage) EndOwnStage();
            if (_mirroring) EndMirror();
            CloseDialogue();
            if (Connected) _arbiter.LeaveScene(ProtocolConstants.HostPlayerId, Now);
            else _arbiter.Clear();
            _cursor.Reset();
            _offered = _stageEligible = _pressing = _committing = _speaking = _checkControl = false;
            _runs.Clear();
            _script = null;
            _triggers.Clear();
            _started.Clear();
            _goatLeads = false;
            _skipPrompt = false;
            _skipUntil = _skipRequestedAt = 0;
        }

        // The session is over.
        internal void Forget()
        {
            Reset();
            _arbiter.Clear();
            _shared = false;
            HoldEffects();
        }

        // Host: the partner (re)joined or asked for state while something may be playing here.
        public void Resync()
        {
            if (!Host || !PartnerHere) return;
            if (_ownStage) SendStageBegin();
            if (_conversation == null || !_conversationShared || _conversationMirrored || !_cursor.IsOpen) return;
            Send(CutsceneMessage.Script, BuildScript(_cursor.Key).Write, 1024);
            if (_arbiter.Join(ProtocolConstants.HostPlayerId, _cursor.Key, Now, out CutsceneLine line)) Publish(line);
        }

        public void Handle(NetReader r)
        {
            CutsceneMessage kind = (CutsceneMessage)r.ReadByte();
            bool hostOnly = kind == CutsceneMessage.Join || kind == CutsceneMessage.Advance ||
                kind == CutsceneMessage.Answer || kind == CutsceneMessage.SkipRequest;
            bool clientOnly = kind == CutsceneMessage.Line || kind == CutsceneMessage.Release || kind == CutsceneMessage.SkipCommit;
            if (Host ? clientOnly : hostOnly) return;

            switch (kind)
            {
                case CutsceneMessage.Trigger:
                    _triggers.Add(new PendingTrigger { Trigger = CutsceneTrigger.Read(r), At = Now });
                    _nextTrigger = 0;
                    break;
                case CutsceneMessage.Script:
                    ReceiveScript(CutsceneScript.Read(r));
                    break;
                case CutsceneMessage.Join:
                {
                    ulong key = ReadKey(r);
                    if (_arbiter.Join(ProtocolConstants.FirstClientPlayerId, key, Now, out CutsceneLine line)) Publish(line);
                    else SendRelease(key, 0);
                    break;
                }
                case CutsceneMessage.Line:
                    ReceiveLine(CutsceneLine.Read(r));
                    break;
                case CutsceneMessage.Advance:
                case CutsceneMessage.Answer:
                {
                    ulong key = ReadKey(r);
                    uint epoch = r.ReadUInt32();
                    int value = r.ReadInt32();
                    CutsceneLine line;
                    bool known = kind == CutsceneMessage.Advance
                        ? _arbiter.Advance(key, epoch, value, Now, out line)
                        : _arbiter.Answer(key, epoch, value, Now, out line);
                    if (known) Publish(line);
                    else SendRelease(key, epoch);
                    break;
                }
                case CutsceneMessage.Close:
                {
                    ulong key = ReadKey(r);
                    uint epoch = r.ReadUInt32();
                    if (Host) _arbiter.Close(ProtocolConstants.FirstClientPlayerId, key, epoch);
                    if (_script != null && _script.Key == key) _script = null;
                    if (_conversationMirrored && _cursor.IsOpen && _cursor.Key == key) CloseMirroredDialogue();
                    break;
                }
                case CutsceneMessage.Release:
                    _cursor.Release(ReadKey(r), r.ReadUInt32());
                    break;
                case CutsceneMessage.SkipRequest:
                    CutsceneScope.Read(r);
                    CommitSkip();
                    break;
                case CutsceneMessage.SkipCommit:
                    if (CutsceneScope.Read(r).Equals(CurrentScope())) _skipUntil = Now + SkipWindow;
                    break;
                case CutsceneMessage.StageBegin:
                    ReceiveStageBegin(r.ReadUInt32(), CutsceneScope.Read(r), r.ReadBool());
                    break;
                case CutsceneMessage.StageView:
                    ReceiveView(CutsceneView.Read(r));
                    break;
                case CutsceneMessage.StageEnd:
                    if (r.ReadUInt32() != _offerId) break;
                    _offered = false;
                    _script = null;
                    if (_mirroring) EndMirror();
                    break;
            }
        }

        // ---------------- TRIGGERS ----------------

        private static Dictionary<string, Type> BuildSceneTriggers()
        {
            var types = new Dictionary<string, Type>
            {
                [nameof(MiniBossManager)] = typeof(MiniBossManager),
                [nameof(OtherMinibossManager)] = typeof(OtherMinibossManager),
                [nameof(DeathCatController)] = typeof(DeathCatController),
                [nameof(Interaction_Follower)] = typeof(Interaction_Follower),
                [nameof(Interaction_FollowerSpawn)] = typeof(Interaction_FollowerSpawn),
                [nameof(DungeonLeaderMechanics)] = typeof(DungeonLeaderMechanics)
            };
            foreach (Type type in WalkInRituals) types.Add(type.Name, type);
            foreach (Type type in SharedInteractions) types.Add(type.Name, type);
            return types;
        }

        internal void OnInteraction(Interaction source)
        {
            _lastInteraction = source.GetType().Name;
            _lastInteractionFrame = Time.frameCount;
        }

        // Dialogue opened while a conversation object is being interacted with belongs to it on both machines,
        // whether a player, another sequence or a replay called it.
        internal void BeginSpeaking() => _speaking = true;
        internal void EndSpeaking() => _speaking = false;

        internal void OnConversationSpoken(Interaction_SimpleConversation source, StateMachine actor)
        {
            if (_stepping > 0 || !CutscenePolicy.IsShared(source.GetType().Name, AtHome)) return;
            if (actor != null) SetLead(actor.GetComponent<PlayerFarming>());
            if (PartnerHere) BeginShared();
            if (!_replaying) SendTrigger(source, actor != null ? actor.GetComponent<PlayerFarming>() : null);
        }

        // Runs before the native interaction, which may finish the run or remove the object.
        internal void OnSharedInteraction(Interaction source, StateMachine actor)
        {
            if (!PartnerHere || AtHome || AlreadyStarted(source, Now)) return;
            _started[source.GetInstanceID()] = Now;
            if (actor != null) SetLead(actor.GetComponent<PlayerFarming>());
            BeginShared();
            if (!_replaying) SendTrigger(source, actor != null ? actor.GetComponent<PlayerFarming>() : null);
        }

        internal static bool RitualStarted(MonoBehaviour ritual) =>
            Traverse.Create(ritual).Field("triggered").GetValue<bool>();

        internal void OnRitualStarted(MonoBehaviour ritual, Collider2D trigger)
        {
            SetLead(trigger.GetComponentInParent<PlayerFarming>());
            if (PartnerHere) BeginShared();
            if (!_replaying) SendTrigger(ritual, trigger.GetComponentInParent<PlayerFarming>());
        }

        // Boss room managers. Both avatars exist on both machines, so the native trigger can also fire
        // here after the partner's: without this the intro would run twice.
        internal bool BeforeBossPlay(MonoBehaviour manager)
        {
            if (!Connected) return true;
            if (_started.ContainsKey(manager.GetInstanceID())) return false;
            _started[manager.GetInstanceID()] = Now;
            if (PartnerHere) BeginShared();
            if (!_replaying) SendTrigger(manager, null);
            return true;
        }

        // The bishops who appear during a run. Light, goop, animations and enemies all belong to one of these coroutines, and what
        // starts it differs between the machines, so the host's start is the start.
        internal static readonly string[] LeaderIntros = { "DrawnOutIntroIE", "InstantSpawnIntroIE", "PodiumIntroIE" };

        internal bool BeforeLeaderIntro(DungeonLeaderMechanics leader, string intro, bool companion)
        {
            if (!PartnerHere || _replaying || companion) return true;
            if (!Host) return false;
            if (_started.ContainsKey(leader.GetInstanceID())) return true;
            _started[leader.GetInstanceID()] = Now;
            BeginShared();
            SendTrigger(leader, null, new[] { (byte)Array.IndexOf(LeaderIntros, intro) });
            return true;
        }

        // MiniBossManager waits on the native rescue object's destruction before showing
        // the reward chest. Run the conversion on both copies, using the host's recruit.
        internal bool BeforeRecruit(Interaction source, StateMachine state, FollowerInfo info)
        {
            if (!Connected || BiomeGenerator.Instance == null) return true;
            // Interaction_FirstFreeFollower is shared as a whole and calls this at its end.
            if (source is Interaction_FirstFreeFollower && _started.ContainsKey(source.GetInstanceID())) return true;
            if (!PartnerHere || info == null || !source.Interactable) return false;
            if (!Host && !_replaying)
            {
                SendTrigger(source, state.GetComponent<PlayerFarming>());
                return false;
            }
            if (_started.ContainsKey(source.GetInstanceID())) return false;
            _started[source.GetInstanceID()] = Now;
            SetLead(state.GetComponent<PlayerFarming>());
            BeginShared();
            if (Host) SendTrigger(source, state.GetComponent<PlayerFarming>());
            return true;
        }

        private void SendTrigger(MonoBehaviour source, PlayerFarming actor, byte[] detail = null)
        {
            if (!PartnerHere) return;
            var trigger = new CutsceneTrigger
            {
                Scope = CurrentScope(),
                Component = source.GetType().Name,
                Target = Describe(source.gameObject),
                ActorIsLamb = actor != null ? actor.isLamb : _runtime.Session.LocalIsLamb,
                Recruit = detail
            };
            if (Host && source is Interaction_FollowerSpawn spawn)
                trigger.Recruit = MessagePackSerializer.Serialize(spawn._followerInfo, MPSerialization.options);
            if (Host && source is Interaction_Follower rescued)
                trigger.Recruit = MessagePackSerializer.Serialize(rescued.followerInfo, MPSerialization.options);
            Send(CutsceneMessage.Trigger, trigger.Write);
            _log.Info($"[CUTSCENE] Triggered {trigger.Component} '{trigger.Target.Path}' in {trigger.Scope}.");
        }

        private void ApplyTriggers()
        {
            if (_triggers.Count == 0 || Now < _nextTrigger) return;
            _nextTrigger = Now + 0.25;
            CutsceneScope here = CurrentScope();
            bool busy = MMTransition.IsPlaying || PersonalUiOpen || (InStage && !_mirroring) ||
                (MMConversation.isPlaying && !MMConversation.isBark && !_conversationMirrored);
            for (int i = 0; i < _triggers.Count; i++)
            {
                PendingTrigger pending = _triggers[i];
                bool reachable = pending.Trigger.Scope.Equals(here) && !MMTransition.IsPlaying;
                MonoBehaviour target = reachable ? FindTrigger(pending.Trigger) : null;
                bool done = target != null && AlreadyStarted(target, pending.At);
                if (target == null && Now - pending.At > CutsceneArbiter.RetainSeconds)
                {
                    _triggers.RemoveAt(i--);
                    _log.Warn($"[CUTSCENE] No native {pending.Trigger.Component} '{pending.Trigger.Target.Path}' to run here.");
                    continue;
                }
                // A player in a menu still gets it afterwards: the host's run is the one that counts.
                if (target == null || (busy && !done)) continue;

                _triggers.RemoveAt(i--);
                if (done) continue;
                Replay(target, pending.Trigger);
                return; // At most one sequence starts per pass.
            }
        }

        private static MonoBehaviour FindTrigger(CutsceneTrigger trigger)
        {
            MonoBehaviour best = null;
            float bestDistance = MaxObjectDistance;
            if (SceneTriggers.TryGetValue(trigger.Component, out Type type))
            {
                foreach (UnityEngine.Object found in UnityEngine.Object.FindObjectsOfType(type)) Consider((MonoBehaviour)found);
            }
            else
            {
                foreach (Interaction item in Interaction.interactions)
                    if (item is Interaction_SimpleConversation && item.GetType().Name == trigger.Component) Consider(item);
            }
            return best;

            void Consider(MonoBehaviour candidate)
            {
                if (candidate == null || !candidate.isActiveAndEnabled) return;
                float distance = Vector3.Distance(candidate.transform.position, PositionOf(trigger.Target));
                if (distance > bestDistance || PathOf(candidate.transform) != trigger.Target.Path) return;
                best = candidate;
                bestDistance = distance;
            }
        }

        private bool AlreadyStarted(MonoBehaviour target, double at)
        {
            if (target is Interaction_SimpleConversation conversation) return conversation.Spoken;
            if (Array.IndexOf(WalkInRituals, target.GetType()) >= 0) return RitualStarted(target);
            if (!_started.TryGetValue(target.GetInstanceID(), out double started)) return false;
            return Array.IndexOf(SharedInteractions, target.GetType()) < 0 || Math.Abs(at - started) < SameInteraction;
        }

        private void Replay(MonoBehaviour target, CutsceneTrigger trigger)
        {
            PlayerFarming actor = FindPlayer(trigger.ActorIsLamb) ?? _runtime.RemotePlayers.LocalPlayer;
            if (actor == null) return;
            _log.Info($"[CUTSCENE] Running partner's {trigger.Component} '{trigger.Target.Path}' here.");
            _replaying = true;
            PlayerFarming before = PlayerFarming.Instance;
            try
            {
                if (Array.IndexOf(SharedInteractions, target.GetType()) >= 0)
                {
                    if (!Host && trigger.Recruit.Length > 0 && target is Interaction_FollowerSpawn free)
                        free._followerInfo = MessagePackSerializer.Deserialize<FollowerInfo>(trigger.Recruit, MPSerialization.options);
                    ((Interaction)target).OnInteract(actor.state);
                    return;
                }
                switch (target)
                {
                    case Interaction_Follower rescued:
                        if (!Host)
                        {
                            if (trigger.Recruit.Length == 0) return;
                            rescued.followerInfo = MessagePackSerializer.Deserialize<FollowerInfo>(trigger.Recruit, MPSerialization.options);
                        }
                        rescued.OnInteract(actor.state);
                        break;
                    case Interaction_FollowerSpawn recruit:
                        if (!Host)
                        {
                            if (trigger.Recruit.Length == 0) return;
                            recruit._followerInfo = MessagePackSerializer.Deserialize<FollowerInfo>(trigger.Recruit, MPSerialization.options);
                        }
                        recruit.OnInteract(actor.state);
                        break;
                    case Interaction_SimpleConversation conversation:
                        conversation.OnInteract(actor.state);
                        break;
                    case DungeonLeaderMechanics leader:
                        if (trigger.Recruit.Length != 1 || trigger.Recruit[0] >= LeaderIntros.Length) return;
                        _started[leader.GetInstanceID()] = Now;
                        BeginShared();
                        leader.StartCoroutine((IEnumerator)AccessTools.Method(typeof(DungeonLeaderMechanics), LeaderIntros[trigger.Recruit[0]]).Invoke(leader, null));
                        break;
                    case MiniBossManager boss:
                        boss.Play();
                        break;
                    case OtherMinibossManager boss:
                        boss.Play();
                        break;
                    case DeathCatController boss:
                        boss.Play();
                        break;
                    default:
                        AccessTools.Method(target.GetType(), "OnTriggerEnter2D").Invoke(target, new object[] { actor.circleCollider2D });
                        break;
                }
            }
            finally
            {
                _replaying = false;
                LeaveLead(before);
            }
        }

        // ---------------- DIALOGUE ----------------

        internal void OnDialoguePlayed(ConversationObject conversation)
        {
            if (_applyingMirror) return;
            if (Connected && PlayerFarming.Instance != null) ShowHead(goat: !PlayerFarming.Instance.isLamb);
            CloseDialogue();
            _conversation = conversation;
            _conversationOwner = CallerName();
            // Vanilla tolerates empty dialogue (Villager plays one after its last warning).
            _conversationShared = conversation?.Entries != null && CutscenePolicy.IsShared(_conversationOwner, AtHome);
            if (_conversationShared && PartnerHere) ShareDialogue();
        }

        // Native draws the player whose buttons count. Online both may press, and each machine has only its own player for that.
        private static void ShowHead(bool goat)
        {
            CoopIndicatorIcon head = MMConversation.mmConversation != null ? MMConversation.mmConversation.CoopIndicator : null;
            if (head != null) head.SetIcon(goat ? CoopIndicatorIcon.CoopIcon.Goat : CoopIndicatorIcon.CoopIcon.Lamb);
        }

        private void ShareDialogue()
        {
            var terms = new List<string>(_conversation.Entries.Count);
            foreach (ConversationEntry entry in _conversation.Entries) terms.Add(KnownTerm(entry.TermToSpeak));
            if (_conversation.Responses != null)
                foreach (MMTools.Response response in _conversation.Responses) terms.Add(KnownTerm(response.Term));
            if (_conversation.DoctrineResponses != null)
                foreach (DoctrineResponse card in _conversation.DoctrineResponses) terms.Add($"{card.SermonCategory}/{card.RewardLevel}");

            CutsceneScript script = BuildScript(CutscenePolicy.Key(_conversationOwner, terms));
            if (script.Entries.Count == 0) return;
            _endsInChoice = script.EndsInChoice;
            _cursor.Open(script.Key, script.Position);
            if (_script != null && _script.Key == script.Key) _script = null;
            Send(CutsceneMessage.Script, script.Write, 1024);
            if (Host) Publish(_arbiter.Open(ProtocolConstants.HostPlayerId, script, Now));
            _log.Info($"[CUTSCENE] Dialogue {script.Key:X16} from {_conversationOwner}, {script.Entries.Count} lines, {(PlayerFarming.Instance?.isLamb == false ? "Goat" : "Lamb")} leads.");
        }

        internal static string KnownTerm(string term) =>
            !string.IsNullOrEmpty(term) && LocalizationManager.GetTermData(term) != null ? term : null;

        private CutsceneScript BuildScript(ulong key)
        {
            var script = new CutsceneScript
            {
                Scope = CurrentScope(),
                Key = key,
                Position = Mathf.Clamp(MMConversation.Position, 0, _conversation.Entries.Count),
                EndsInChoice = _conversation.Responses?.Count > 0 || _conversation.DoctrineResponses?.Count > 0,
                GoatLeads = PlayerFarming.Instance != null && !PlayerFarming.Instance.isLamb
            };
            foreach (ConversationEntry entry in _conversation.Entries)
            {
                GameObject speaker = entry.SpeakerIsPlayer && PlayerFarming.Instance != null ? PlayerFarming.Instance.gameObject : entry.Speaker;
                script.Entries.Add(new CutsceneEntry
                {
                    Term = entry.TermToSpeak,
                    Character = entry.CharacterName,
                    Animation = entry.Animation,
                    DefaultAnimation = entry.DefaultAnimation,
                    Sound = entry.soundPath,
                    Speaker = Describe(speaker),
                    OffsetX = entry.Offset.x,
                    OffsetY = entry.Offset.y,
                    OffsetZ = entry.Offset.z,
                    Zoom = entry.Zoom,
                    Pitch = entry.pitchValue,
                    Vibrato = entry.vibratoValue,
                    Loop = entry.LoopAnimation,
                    SetZoom = entry.SetZoom,
                    FollowerId = entry.followerID
                });
            }
            if (_conversation.Responses != null)
                foreach (MMTools.Response response in _conversation.Responses) script.Responses.Add(response.Term);
            if (_conversation.DoctrineResponses != null)
                foreach (DoctrineResponse card in _conversation.DoctrineResponses)
                    script.Doctrines.Add(new CutsceneDoctrine { Category = (int)card.SermonCategory, Level = card.RewardLevel, First = card.isFirstChoice });
            return script;
        }

        private void ReceiveScript(CutsceneScript script)
        {
            if (Host) Publish(_arbiter.Open(ProtocolConstants.FirstClientPlayerId, script, Now));
            if (_cursor.IsOpen && _cursor.Key == script.Key) return;
            _script = script;
            _scriptAt = Now;
        }

        private void ReceiveLine(CutsceneLine line)
        {
            if (_cursor.Apply(line))
            {
                if (line.HostNative && !_conversationMirrored) BeginShared();
                return;
            }
            // Finished before this machine got to show it.
            if (_script != null && _script.Key == line.Key && (line.Answer >= 0 || line.Position >= _script.Entries.Count)) _script = null;
        }

        private void Publish(CutsceneLine line)
        {
            _cursor.Apply(line);
            Send(CutsceneMessage.Line, line.Write);
        }

        // Native closes a dialogue from many places (last line, answers, skips, scene code), so watch the result.
        private void TrackDialogue()
        {
            if (_conversation == null) return;
            if (!ReferenceEquals(MMConversation.CURRENT_CONVERSATION, _conversation)) CloseDialogue();
            else if (_conversationShared && !_conversationMirrored && !_cursor.IsOpen && PartnerHere) ShareDialogue();
        }

        private void CloseDialogue()
        {
            if (_cursor.IsOpen)
            {
                ulong key = _cursor.Key;
                uint epoch = _cursor.Epoch;
                _cursor.Close(finished: !_conversationMirrored);
                if (Host) _arbiter.Close(ProtocolConstants.HostPlayerId, key, epoch);
                Send(CutsceneMessage.Close, w =>
                {
                    w.WriteInt64(unchecked((long)key));
                    w.WriteUInt32(epoch);
                });
            }
            _conversation = null;
            _doctrinePick = -1;
            _conversationShared = _conversationMirrored = false;
            foreach (GameObject standIn in _standIns) UnityEngine.Object.Destroy(standIn);
            _standIns.Clear();
        }

        internal void BeginPress() => _pressing = !_committing;
        internal void EndPress() => _pressing = false;

        // Vanilla has already completed the typewriter effect when it asks for the next line.
        internal bool BeforeNextLine()
        {
            if (!_pressing || !_cursor.IsOpen) return true;
            int shown = MMConversation.Position;
            if (_endsInChoice && shown >= _conversation.Entries.Count - 1) return false;
            return Press(CutsceneMessage.Advance, shown, shown);
        }

        internal bool BeforeAnswer(int answer) =>
            _committing || !_cursor.IsOpen || Press(CutsceneMessage.Answer, MMConversation.Position, answer);

        // Doctrine cards: the menu closes itself after the choice, ApplyCommittedLine continues once the host decided.
        internal bool BeforeDoctrine(int answer)
        {
            if (_conversation == null || !_cursor.IsOpen) return true;
            if (_cursor.Answer >= 0) return false;
            if (Press(CutsceneMessage.Answer, _conversation.Entries.Count - 1, answer) && !_conversationMirrored) return true;
            _doctrinePick = answer;
            return false;
        }

        private void ApplyDoctrine(int answer)
        {
            UIDoctrineChoicesMenuController menu = UnityEngine.Object.FindObjectOfType<UIDoctrineChoicesMenuController>();
            if (menu != null) menu.Hide(immediate: true);
            if (_conversationMirrored)
            {
                CloseMirroredDialogue();
                return;
            }
            // The rest of UIDoctrineChoicesMenuController.MadeChoice, for the card the host decided on.
            Action callback = _conversation.DoctrineResponses[answer].Callback;
            _doctrinePick = -1;
            CultFaithManager.AddThought(Thought.Cult_NewDoctrine, -1, 1f);
            if (MMConversation.mmConversation != null) MMConversation.mmConversation.Close();
            callback?.Invoke();
        }

        // True lets vanilla act immediately; otherwise ApplyCommittedLine acts once the host decided.
        private bool Press(CutsceneMessage kind, int shown, int value)
        {
            CutscenePress press = _cursor.Press(shown, Now, irreversible: kind == CutsceneMessage.Answer);
            if (press != CutscenePress.Send) return press == CutscenePress.Local;
            if (!Host)
            {
                SendRequest(kind, value);
                return false;
            }
            CutsceneLine line;
            bool known = kind == CutsceneMessage.Advance
                ? _arbiter.Advance(_cursor.Key, _cursor.Epoch, value, Now, out line)
                : _arbiter.Answer(_cursor.Key, _cursor.Epoch, value, Now, out line);
            if (known) Publish(line);
            else _cursor.Release(_cursor.Key, 0);
            return !known;
        }

        private void ApplyCommittedLine()
        {
            MMConversation screen = MMConversation.mmConversation;
            if (_cursor.IsOpen && _conversation?.DoctrineResponses?.Count > 0 && MMConversation.Position >= _conversation.Entries.Count - 1)
            {
                int card = _cursor.Released ? _doctrinePick : _cursor.Answer;
                if (card >= 0 && card < _conversation.DoctrineResponses.Count) ApplyDoctrine(card);
                return;
            }
            if (!_cursor.IsOpen || _cursor.Released || _conversation == null || screen == null ||
                MMConversation.Position < 0 || !screen.SpeechBubble.gameObject.activeSelf) return;
            bool advance = MMConversation.Position < _cursor.Position;
            if (!advance && (_cursor.Answer < 0 || MMConversation.Position < _conversation.Entries.Count - 1)) return;

            _committing = true;
            try
            {
                if (advance)
                {
                    // Completes a still typing line first, then moves on in the next tick.
                    NextClicked(screen);
                }
                else
                {
                    GiveAnswer(screen, _cursor.Answer);
                    MonoSingleton<UINavigatorNew>.Instance.Clear();
                }
            }
            finally
            {
                _committing = false;
            }
        }

        // ---------------- SEQUENCE RUNNING HERE ----------------

        internal void OnStageNew(bool letterbox)
        {
            if (_applyingMirror) return;
            if (_mirroring)
            {
                CloseMirroredDialogue();
                DropMirror();
            }
            string owner = CallerName();
            _stageEligible = !HubArrival.IsWalkIn(owner) &&
                (CutscenePolicy.IsShared(owner, AtHome) || (_ownStage && _stageEligible) || (owner == nameof(PlayerController) && IsLastDeath));
            _stageLetterbox = letterbox;
            _freeSince = Now;
            if (!_stageEligible || _ownStage || !PartnerHere) return;
            _log.Info($"[CUTSCENE] Sequence from {owner}.");
            BeginOwnStage();
        }

        // What a player does alone stays private, but when the last one falls it is over for both. Only the host plays that.
        private bool IsLastDeath => Host && _runtime.RemotePlayers.LocalPlayer?.state?.CURRENT_STATE == StateMachine.State.GameOver;

        internal void OnStageEnd()
        {
            if (_applyingMirror) return;
            _stageEligible = false;
            if (_ownStage) EndOwnStage();
            // Something native released the player while the partner is still performing: mirror again.
            if (!_mirroring) return;
            CloseMirroredDialogue();
            DropMirror();
        }

        private void TrackStage()
        {
            if (_mirroring) return;
            if (!InStage) _stageEligible = false;
            else if (_stageEligible && PlayerRoaming()) _stageEligible = false;

            if (_ownStage)
            {
                if (!_stageEligible || !PartnerHere || !_stageScope.Equals(CurrentScope())) EndOwnStage();
                else if (Now >= _nextView) SendView();
            }
            else if (_stageEligible && PartnerHere)
            {
                BeginOwnStage();
            }
        }

        // Some native sequences only hide the letterbox and never call OnConversationEnd.
        private bool PlayerRoaming()
        {
            PlayerFarming local = _runtime.RemotePlayers.LocalPlayer;
            bool roaming = local != null && local.state != null && !local.GoToAndStopping && !LetterBox.IsPlaying && _conversation == null &&
                (local.state.CURRENT_STATE == StateMachine.State.Idle || local.state.CURRENT_STATE == StateMachine.State.Moving);
            if (!roaming) _freeSince = Now;
            return Now - _freeSince > 1.0;
        }

        private void BeginOwnStage()
        {
            _ownStage = true;
            _stageId++;
            _viewSequence = 0;
            _stageScope = CurrentScope();
            _freeSince = Now;
            SendStageBegin();
            SendView();
        }

        private void SendStageBegin() => Send(CutsceneMessage.StageBegin, w =>
        {
            w.WriteUInt32(_stageId);
            _stageScope.Write(w);
            w.WriteBool(_stageLetterbox);
        });

        private void EndOwnStage()
        {
            _ownStage = false;
            Send(CutsceneMessage.StageEnd, w => w.WriteUInt32(_stageId));
        }

        private void SendView()
        {
            CameraFollowTarget camera = CameraFollowTarget.Instance;
            if (camera == null) return;
            _nextView = Now + ViewInterval;
            // Without the shake, which turns what the camera hangs on. Every machine shakes its own.
            Vector3 position = camera.TargetCamera == null && !float.IsNaN(camera.CurrentPosition.x) ? camera.CurrentPosition : camera.transform.position;
            Vector3 angles = camera.transform.localEulerAngles;
            var view = new CutsceneView
            {
                Stage = _stageId,
                Sequence = ++_viewSequence,
                X = position.x,
                Y = position.y,
                Z = position.z,
                Pitch = angles.x,
                Yaw = angles.y,
                Roll = angles.z,
                Letterbox = LetterBox.IsPlaying,
                SkipPrompt = _skipPrompt
            };
            PlayerFarming partner = _runtime.RemotePlayers.RemotePlayer;
            if (partner != null && partner.gameObject.activeInHierarchy && partner.state != null && partner.Spine != null)
            {
                TrackEntry animation = partner.Spine.AnimationState?.GetCurrent(0);
                view.HasPose = true;
                view.PoseX = partner.transform.position.x;
                view.PoseY = partner.transform.position.y;
                view.PoseZ = partner.transform.position.z;
                view.Facing = partner.state.facingAngle;
                view.ScaleX = partner.Spine.skeleton.ScaleX;
                view.Animation = animation?.Animation?.Name;
                view.PoseLoop = animation != null && animation.Loop;
            }
            Send(CutsceneMessage.StageView, view.Write, 96, DeliveryMode.UnreliableSequenced);
        }

        // ---------------- SEQUENCE RUNNING ON THE PARTNER'S MACHINE ----------------

        private void ReceiveStageBegin(uint id, CutsceneScope scope, bool letterbox)
        {
            if (_offered && id == _offerId) return;
            if (_mirroring) EndMirror();
            _offered = true;
            _offerId = id;
            _offerScope = scope;
            _offerLetterbox = letterbox;
            _offerAt = _viewAt = Now;
            _hasView = false;
        }

        private void ReceiveView(CutsceneView view)
        {
            if (!_offered || view.Stage != _offerId || (_hasView && view.Sequence <= _view.Sequence)) return;
            _view = view;
            _viewAt = Now;
            _hasView = true;
        }

        private void UpdateMirror()
        {
            if (_offered && Now - _viewAt > ViewTimeout)
            {
                _offered = false;
                _script = null;
                if (_mirroring) EndMirror();
            }
            // Running it natively too: the partner's copy finishing later must not pull this player back in.
            if (_ownStage)
            {
                if (_offered && _offerScope.Equals(_stageScope)) BeginShared();
                _offered = false;
            }
            if (!_offered) return;

            bool here = _offerScope.Equals(CurrentScope()) && !MMTransition.IsPlaying;
            if (!_mirroring)
            {
                // Usually the same trigger starts the sequence here too, a moment later.
                if (Now - _offerAt > 1.5 && _unwatched != _offerId)
                {
                    _unwatched = _offerId;
                    _log.Info($"[CUTSCENE] Not watching the partner's sequence {_offerId}: here={here} busy={InStage}/{BusyWithOwnUi} talking={_conversation != null}:{_conversationOwner} local={_runtime.RemotePlayers.LocalPlayer != null}.");
                }
                if (here && (Now - _offerAt >= NativeStageGrace || _runtime.CombatSync.BothFell) && !InStage && !BusyWithOwnUi &&
                    _conversation == null && _runtime.RemotePlayers.LocalPlayer != null) BeginMirror();
                return;
            }
            if (!here)
            {
                EndMirror();
                return;
            }

            if (_hasView && LetterBox.Instance != null)
            {
                if (_view.Letterbox != LetterBox.IsPlaying)
                {
                    if (_view.Letterbox) LetterBox.Show(false);
                    else LetterBox.Hide(false);
                }
                if (_view.SkipPrompt != _skipPrompt)
                {
                    if (_view.SkipPrompt) LetterBox.Instance.ShowSkipPrompt();
                    else LetterBox.Instance.HideSkipPrompt();
                }
            }
            if (_hasView && _view.HasPose) FollowPose();
            // No native code polls for a skip on this machine; the button patches turn the press into a request.
            if (SkipShared) InputManager.Gameplay.GetAttackButtonDown();
            if (_script != null && _conversation == null && Now - _scriptAt >= NativeDialogueGrace) PlayMirroredDialogue();
        }

        // The sequence moves and animates this player too, but only on the partner's machine.
        private void FollowPose()
        {
            PlayerFarming local = _runtime.RemotePlayers.LocalPlayer;
            if (local == null || local.state == null || local.Spine == null || local.GoToAndStopping ||
                (local.state.CURRENT_STATE != StateMachine.State.InActive &&
                local.state.CURRENT_STATE != StateMachine.State.CustomAnimation)) return;
            Vector3 target = new Vector3(_view.PoseX, _view.PoseY, _view.PoseZ);
            float t = 1f - Mathf.Exp(-12f * Mathf.Min(Time.unscaledDeltaTime, 0.1f));
            local.transform.position = Vector3.Distance(local.transform.position, target) > MaxObjectDistance
                ? target
                : Vector3.Lerp(local.transform.position, target, t);
            local.state.facingAngle = local.state.LookAngle = _view.Facing;
            local.Spine.skeleton.ScaleX = _view.ScaleX;
            if (string.IsNullOrEmpty(_view.Animation) || local.Spine.AnimationState == null) return;
            TrackEntry current = local.Spine.AnimationState.GetCurrent(0);
            if (current?.Animation?.Name == _view.Animation || local.Spine.Skeleton.Data.FindAnimation(_view.Animation) == null) return;
            // Whoever is inactive is put back into standing around by the native animator every few frames.
            bool stands = _view.Animation.StartsWith("idle", StringComparison.Ordinal);
            StateMachine.State pose = stands ? StateMachine.State.InActive : StateMachine.State.CustomAnimation;
            if (local.state.CURRENT_STATE != pose) local.state.CURRENT_STATE = pose;
            local.Spine.AnimationState.SetAnimation(0, _view.Animation, _view.PoseLoop);
        }

        private void BeginMirror()
        {
            _mirrorGame = GameManager.GetInstance();
            if (_mirrorGame == null) return;
            _mirroring = true;
            _applyingMirror = true;
            try
            {
                _mirrorGame.OnConversationNew(true, false, _offerLetterbox, null);
            }
            finally
            {
                _applyingMirror = false;
            }
            _log.Info($"[CUTSCENE] Mirroring partner's sequence {_offerId} in {_offerScope}.");
        }

        private void EndMirror()
        {
            CloseMirroredDialogue();
            DropMirror();
            // After a scene load the camera and letterbox that were changed no longer exist.
            if (_mirrorGame == null || _mirrorGame != GameManager.GetInstance() || CameraFollowTarget.Instance == null) return;
            _applyingMirror = true;
            try
            {
                _mirrorGame.OnConversationEnd();
            }
            finally
            {
                _applyingMirror = false;
            }
        }

        // Gives the camera back without ending the conversation mode a native sequence is using.
        private void DropMirror()
        {
            _mirroring = false;
            _offerAt = Now;
            CameraFollowTarget camera = CameraFollowTarget.Instance;
            if (camera != null && camera.TargetCamera == null) camera.transform.rotation = Quaternion.Euler(camera.angle, 0f, 0f);
        }

        // Replaces CameraFollowTarget.LateUpdate while mirroring.
        internal bool DriveCamera(CameraFollowTarget camera)
        {
            if (!_mirroring || !_hasView || camera != CameraFollowTarget.Instance) return true;
            float t = 1f - Mathf.Exp(-12f * Mathf.Min(Time.unscaledDeltaTime, 0.1f));
            Vector3 position = Vector3.Lerp(float.IsNaN(camera.CurrentPosition.x) ? camera.transform.position : camera.CurrentPosition, new Vector3(_view.X, _view.Y, _view.Z), t);
            camera.transform.position = position;
            camera.transform.localRotation = Quaternion.Slerp(camera.transform.localRotation, Quaternion.Euler(_view.Pitch, _view.Yaw, _view.Roll), t);
            camera.CurrentPosition = position;
            // MMConversation waits for this before showing its first line.
            SetCameraMoving(camera, false);
            return false;
        }

        private void PlayMirroredDialogue()
        {
            CutsceneScript script = _script;
            _script = null;
            CutsceneLine line = default;
            if (Host && (!_arbiter.Join(ProtocolConstants.HostPlayerId, script.Key, Now, out line) ||
                line.Answer >= 0 || line.Position >= script.Entries.Count)) return;

            var entries = new List<ConversationEntry>(script.Entries.Count);
            foreach (CutsceneEntry entry in script.Entries)
            {
                entries.Add(new ConversationEntry(FindSpeaker(entry.Speaker), entry.Term, entry.Animation, entry.Sound, null, entry.Character)
                {
                    Offset = new Vector3(entry.OffsetX, entry.OffsetY, entry.OffsetZ),
                    Zoom = entry.Zoom,
                    SetZoom = entry.SetZoom,
                    LoopAnimation = entry.Loop,
                    DefaultAnimation = entry.DefaultAnimation,
                    pitchValue = entry.Pitch,
                    vibratoValue = entry.Vibrato,
                    followerID = entry.FollowerId
                });
            }
            List<MMTools.Response> responses = null;
            if (script.Responses.Count > 0)
            {
                responses = new List<MMTools.Response>(script.Responses.Count);
                foreach (string term in script.Responses) responses.Add(new MMTools.Response(string.Empty, null, term));
            }

            List<DoctrineResponse> doctrines = null;
            if (script.Doctrines.Count > 0)
            {
                doctrines = new List<DoctrineResponse>(script.Doctrines.Count);
                foreach (CutsceneDoctrine card in script.Doctrines)
                    doctrines.Add(new DoctrineResponse((SermonCategory)card.Category, card.Level, card.First, null));
            }

            _conversation = new ConversationObject(entries, responses, null, doctrines);
            _conversationShared = _conversationMirrored = true;
            _endsInChoice = script.EndsInChoice;
            _cursor.Open(script.Key, 0);
            _applyingMirror = true;
            try
            {
                MMConversation.Play(_conversation, CallOnConversationEnd: false, SetPlayerIdleOnComplete: false);
                ShowHead(script.GoatLeads);
            }
            finally
            {
                _applyingMirror = false;
            }
            if (Host) _cursor.Apply(line);
            else Send(CutsceneMessage.Join, w => w.WriteInt64(unchecked((long)script.Key)));
        }

        private void CloseMirroredDialogue()
        {
            if (!_conversationMirrored) return;
            if (_conversation?.DoctrineResponses?.Count > 0)
            {
                UIDoctrineChoicesMenuController menu = UnityEngine.Object.FindObjectOfType<UIDoctrineChoicesMenuController>();
                if (menu != null) menu.Hide(immediate: true);
            }
            if (MMConversation.mmConversation != null && ReferenceEquals(MMConversation.CURRENT_CONVERSATION, _conversation))
                MMConversation.mmConversation.Close();
            CloseDialogue();
        }

        // ---------------- INPUT AND SKIPS ----------------

        // Vanilla hands input to the player who started the sequence. If that is the partner, their
        // buttons are on another machine: either player may answer, and the host takes the first press.
        internal PlayerFarming InputOwner(PlayerFarming requested) =>
            requested != null && Connected && _runtime.RemotePlayers.IsRemotePlayer(requested)
                ? _runtime.RemotePlayers.LocalPlayer
                : requested;

        internal void OnSkipPrompt(bool visible)
        {
            _skipPrompt = visible;
            if (!visible) _skipUntil = 0;
        }

        private bool SkipShared => _skipPrompt && (_ownStage || _mirroring) && Connected;

        // Every native skip polls the attack button, so a confirmed skip is one attack press on both machines.
        internal bool BeforeAttackButton(ref PlayerFarming player, ref bool pressed)
        {
            if (!SkipShared) return true;
            if (Now < _skipUntil)
            {
                pressed = true;
                return false;
            }
            player = InputOwner(player != null ? player : PlayerFarming.Instance);
            return true;
        }

        internal void AfterAttackButton(ref bool pressed)
        {
            if (!pressed || !SkipShared || Now < _skipUntil) return;
            pressed = false;
            if (Host)
            {
                CommitSkip();
            }
            else if (Now - _skipRequestedAt > 0.5)
            {
                _skipRequestedAt = Now;
                Send(CutsceneMessage.SkipRequest, CurrentScope().Write);
            }
        }

        private void CommitSkip()
        {
            if (Now < _skipUntil) return;
            _skipUntil = Now + SkipWindow;
            Send(CutsceneMessage.SkipCommit, CurrentScope().Write);
            _log.Info("[CUTSCENE] Skip confirmed.");
        }

        // ---------------- HELPERS ----------------

        private void Send(CutsceneMessage kind, Action<NetWriter> write, int capacity = 64, DeliveryMode mode = DeliveryMode.ReliableOrdered)
        {
            NetWriter w = new NetWriter(PacketType.CutsceneSync, capacity);
            w.WriteByte((byte)kind);
            write(w);
            _send(w.ToArray(), mode);
        }

        private void SendRequest(CutsceneMessage kind, int value) => Send(kind, w =>
        {
            w.WriteInt64(unchecked((long)_cursor.Key));
            w.WriteUInt32(_cursor.Epoch);
            w.WriteInt32(value);
        });

        private void SendRelease(ulong key, uint epoch) => Send(CutsceneMessage.Release, w =>
        {
            w.WriteInt64(unchecked((long)key));
            w.WriteUInt32(epoch);
        });

        private static ulong ReadKey(NetReader r) => unchecked((ulong)r.ReadInt64());

        internal static CutsceneScope CurrentScope()
        {
            BiomeGenerator biome = BiomeGenerator.Instance;
            return biome == null
                ? new CutsceneScope((int)PlayerFarming.Location, 0, 0)
                : new CutsceneScope((int)PlayerFarming.Location, biome.CurrentX, biome.CurrentY);
        }

        private static PlayerFarming FindPlayer(bool lamb)
        {
            foreach (PlayerFarming player in PlayerFarming.players)
                if (player != null && player.isLamb == lamb) return player;
            return null;
        }

        private static CutsceneObjectRef Describe(GameObject item)
        {
            if (item == null) return default;
            PlayerFarming player = item.GetComponentInParent<PlayerFarming>();
            if (player != null) return new CutsceneObjectRef { Kind = player.isLamb ? CutsceneActor.Lamb : CutsceneActor.Goat };
            Vector3 position = item.transform.position;
            return new CutsceneObjectRef
            {
                Kind = CutsceneActor.Scene,
                Path = PathOf(item.transform),
                X = position.x,
                Y = position.y,
                Z = position.z
            };
        }

        private static string PathOf(Transform item)
        {
            string path = item.name;
            while ((item = item.parent) != null) path = item.name + "/" + path;
            return path;
        }

        private static Vector3 PositionOf(CutsceneObjectRef item) => new Vector3(item.X, item.Y, item.Z);

        private GameObject FindSpeaker(CutsceneObjectRef speaker)
        {
            if (speaker.Kind == CutsceneActor.None) return null;
            if (speaker.Kind != CutsceneActor.Scene) return FindPlayer(speaker.Kind == CutsceneActor.Lamb)?.gameObject;
            GameObject found = GameObject.Find("/" + speaker.Path);
            if (found != null && Vector3.Distance(found.transform.position, PositionOf(speaker)) <= MaxObjectDistance) return found;
            // The speaker only exists on the partner's machine: anchor the speech bubble where they stand.
            GameObject standIn = new GameObject("GoatOverIPSpeaker");
            standIn.transform.position = PositionOf(speaker);
            _standIns.Add(standIn);
            return standIn;
        }

        // The native class that started a sequence decides whether it is shared. It is not passed along
        // anywhere, and sequences start rarely enough to read it from the stack.
        internal string CallerName()
        {
            if (_speaking) return nameof(Interaction_SimpleConversation);
            if (FishingAlone.Active) return nameof(Interaction_Fishing);
            StackTrace trace = new StackTrace(false);
            for (int i = 0; i < trace.FrameCount; i++)
            {
                MethodBase method = trace.GetFrame(i)?.GetMethod();
                if (method == null) continue;
                string name = CutscenePolicy.OwnerFromPatchedName(method.Name);
                if (name == null)
                {
                    Type type = method.DeclaringType;
                    while (type?.DeclaringType != null) type = type.DeclaringType;
                    if (type == null || type.Assembly != typeof(GameManager).Assembly) continue;
                    name = type.Name;
                }
                if (name == nameof(GameManager) || name == nameof(MMConversation) || name == nameof(ChoiceIndicator)) continue;
                if (name == nameof(Interactor) || name == nameof(PlayerFarming)) break;
                return name;
            }
            return _lastInteractionFrame == Time.frameCount ? _lastInteraction : null;
        }
    }
}
