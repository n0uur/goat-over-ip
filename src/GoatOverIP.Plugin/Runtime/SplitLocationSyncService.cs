using System;
using System.Collections.Generic;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using GoatOverIP.Core.Sync;
using HarmonyLib;
using Lamb.UI;
using Lamb.UI.AltarMenu;
using Lamb.UI.FollowerSelect;
using Lamb.UI.SermonWheelOverlay;
using MMTools;
using Spine;
using Spine.Unity;
using src.Extensions;
using src.UINavigator;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GoatOverIP.Plugin.Runtime
{
    public sealed class SplitLocationSyncService
    {
        private readonly FileLogger _log;
        private readonly SessionState _session;
        private readonly Action<byte[], DeliveryMode> _sendToHostOrBroadcast;
        private readonly Action<int, byte[], DeliveryMode> _sendToPeer;
        private readonly Action<string> _showToast;

        public TempleCoordinator Temple { get; } = new TempleCoordinator();

        internal CeremonySync Ceremonies { get; }

        /// <summary>The partner's altar menu is on this screen.</summary>
        public bool IsWatchingAltar => Ceremonies.Altar.IsWatching;
        /// <summary>What this screen shows of the partner's ceremony: the bar, the numbers above followers, orbs so far, and how far a button is held.</summary>
        public (bool Bar, int Heads, int Orbs, float Hold) Shown =>
            (Ceremonies.Sermon.ShowsBar, Ceremonies.Sermon.HeadsShown, Ceremonies.Sermon.OrbsShown, Ceremonies.Altar.ShownHold);

        // If we are warping across scenes (e.g. Pilgrim's Passage -> Base -> Church), remember target location.
        private FollowerLocation? _pendingEnterLocationAfterSceneLoad;
        private bool _pendingWarpToPartnerAfterSceneLoad;

        public SplitLocationSyncService(
            FileLogger log,
            SessionState session,
            Action<byte[], DeliveryMode> sendToHostOrBroadcast,
            Action<int, byte[], DeliveryMode> sendToPeer,
            Action<string> showToast)
        {
            _log = log;
            _session = session;
            _sendToHostOrBroadcast = sendToHostOrBroadcast;
            _sendToPeer = sendToPeer;
            _showToast = showToast;
            Ceremonies = new CeremonySync(log, session, sendToHostOrBroadcast, showToast, this);
        }

        // Followers a ceremony on the client's machine is using: on the client their native code must run,
        // on the host nothing else may give them orders.
        public bool OwnsFollower(int followerId) => Ceremonies.Owns(followerId);

        internal void EndCeremonies()
        {
            Temple.Clear();
            Ceremonies.End();
        }

        public void Reset()
        {
            Ceremonies.End();
            Temple.Clear();
            _pendingEnterLocationAfterSceneLoad = null;
            _pendingWarpToPartnerAfterSceneLoad = false;
        }

        public void Tick()
        {
            if (!_session.IsActive || _session.Phase != ConnectionPhase.InGame) return;

            TickTempleWait();
            Ceremonies.Tick();

            if (_pendingEnterLocationAfterSceneLoad.HasValue && !MMTransition.IsPlaying && PlayerFarming.Instance != null)
            {
                FollowerLocation target = _pendingEnterLocationAfterSceneLoad.Value;
                if (SceneManager.GetActiveScene().name == "Base Biome 1")
                {
                    _pendingEnterLocationAfterSceneLoad = null;
                    MoveLocalPlayerIntoBuilding(target);
                }
            }

            if (_pendingWarpToPartnerAfterSceneLoad && !MMTransition.IsPlaying)
            {
                RemotePlayerInfo partner = _session.GetPrimaryRemote();
                if (partner != null && partner.Location == (int)PlayerFarming.Location)
                {
                    _pendingWarpToPartnerAfterSceneLoad = false;
                    Plugin.Runtime?.RemotePlayers?.TryWarpLocalToPartner();
                }
            }
        }

        // ---------------- GOING TO THE TEMPLE TOGETHER ----------------

        private const float WalkedAway = 3.2f;
        private EnterBuilding _templeDoor;
        private Collider2D _templeVisitor;
        private Vector3 _templeTouched;
        private bool _entering;

        private bool IsMine(PendingTempleProposal proposal) => proposal != null && proposal.ProposerPlayerId == _session.LocalPlayerId;

        private RemotePlayerInfo ActivePartner =>
            _session.IsActive && _session.Phase == ConnectionPhase.InGame && (_session.IsClient || _session.HasRemotePlayers) ? _session.GetPrimaryRemote() : null;

        private static bool IsInTemple(RemotePlayerInfo player) => (FollowerLocation)player.Location == FollowerLocation.Church;

        /// <summary>Runs before the native door. False keeps this player outside.</summary>
        internal bool BeforeTempleDoor(EnterBuilding door, Collider2D visitor)
        {
            RemotePlayerInfo partner = ActivePartner;
            if (_entering || partner == null || IsInTemple(partner)) return true;
            PlayerFarming player = visitor.GetComponent<PlayerFarming>();
            if (player == null) return true;
            PendingTempleProposal waiting = Temple.ActiveProposal;
            if (IsMine(waiting)) return false;
            if (waiting != null && waiting.AtDoor)
            {
                Answer(waiting, accepted: true);
                return true;
            }
            _templeDoor = door;
            _templeVisitor = visitor;
            _templeTouched = player.transform.position;
            Propose(atDoor: true);
            return false;
        }

        private void EnterTemple()
        {
            if (_templeDoor == null || _templeVisitor == null) return;
            _entering = true;
            try { AccessTools.Method(_templeDoor.GetType(), "OnTriggerEnter2D").Invoke(_templeDoor, new object[] { _templeVisitor }); }
            finally { _entering = false; }
        }

        /// <summary>Runs before the altar opens. True when somebody is still missing.</summary>
        public bool CheckTempleAltarRequiresPull()
        {
            RemotePlayerInfo partner = ActivePartner;
            if (partner == null || IsInTemple(partner)) return false;
            if (!IsMine(Temple.ActiveProposal)) Propose(atDoor: false);
            return true;
        }

        private void Propose(bool atDoor)
        {
            PendingTempleProposal proposal = Temple.CreateProposal(_session.LocalPlayerId, _session.LocalPlayerName, atDoor);
            NetWriter w = new NetWriter(PacketType.TempleCeremonyProposal, 32);
            w.WriteInt32(proposal.ProposalId);
            w.WriteByte(proposal.ProposerPlayerId);
            w.WriteString(proposal.ProposerName);
            w.WriteBool(proposal.AtDoor);
            _sendToHostOrBroadcast(w.ToArray(), DeliveryMode.ReliableOrdered);
            _log.Info($"[TEMPLE] Waiting for the partner {(atDoor ? "at the door" : "at the altar")}, proposal {proposal.ProposalId}.");
        }

        private void TickTempleWait()
        {
            PendingTempleProposal waiting = Temple.ActiveProposal;
            if (waiting == null) return;
            RemotePlayerInfo partner = ActivePartner;
            if (!IsMine(waiting))
            {
                // Came by another way, or is there already.
                if (PlayerFarming.Location == FollowerLocation.Church) Temple.Clear();
                return;
            }
            if (partner != null && IsInTemple(partner))
            {
                Temple.Clear();
                if (waiting.AtDoor) EnterTemple();
                else _showToast?.Invoke("Use the altar to begin.");
                return;
            }
            PlayerFarming player = Plugin.Runtime.RemotePlayers.LocalPlayer;
            bool left = waiting.AtDoor
                ? player == null || PlayerFarming.Location != FollowerLocation.Base || (player.transform.position - _templeTouched).sqrMagnitude > WalkedAway * WalkedAway
                : PlayerFarming.Location != FollowerLocation.Church;
            if (left) RespondToTempleProposal(accepted: false);
        }

        public void HandleTempleProposal(NetReader r)
        {
            PendingTempleProposal proposal = new PendingTempleProposal
            {
                ProposalId = r.ReadInt32(),
                ProposerPlayerId = r.ReadByte(),
                ProposerName = r.ReadString(),
                AtDoor = r.ReadBool()
            };
            // Both reached the door at the same moment: the host's counts.
            bool alreadyHere = proposal.AtDoor && IsMine(Temple.ActiveProposal) && Temple.ActiveProposal.AtDoor;
            if (alreadyHere && _session.IsHost) return;
            Temple.SetRemoteProposal(proposal);
            if (!alreadyHere) return;
            Answer(proposal, accepted: true);
            EnterTemple();
        }

        private void Answer(PendingTempleProposal proposal, bool accepted)
        {
            NetWriter w = new NetWriter(PacketType.TempleCeremonyResponse, 16);
            w.WriteInt32(proposal.ProposalId);
            w.WriteByte(proposal.ProposerPlayerId);
            w.WriteBool(accepted);
            _sendToHostOrBroadcast(w.ToArray(), DeliveryMode.ReliableOrdered);
            Temple.Clear();
        }

        public void RespondToTempleProposal(bool accepted)
        {
            PendingTempleProposal proposal = Temple.ActiveProposal;
            if (proposal == null || (accepted && IsMine(proposal))) return;
            Answer(proposal, accepted);
            if (accepted) MoveLocalPlayerToChurch();
        }

        public void HandleTempleResponse(NetReader r)
        {
            int proposalId = r.ReadInt32();
            byte proposer = r.ReadByte();
            bool accepted = r.ReadBool();
            PendingTempleProposal proposal = Temple.ActiveProposal;
            if (proposal == null || proposal.ProposerPlayerId != proposer) return;
            CrusadeProposalOutcome outcome = Temple.HandleResponse(proposalId, accepted);
            if (outcome == CrusadeProposalOutcome.Accepted && proposal.AtDoor) EnterTemple();
            else if (outcome == CrusadeProposalOutcome.Accepted) _showToast?.Invoke("Your partner is on the way.");
            else if (outcome == CrusadeProposalOutcome.Declined)
                _showToast?.Invoke(IsMine(proposal) ? "Your partner does not want to go." : "Your partner stopped waiting.");
        }

        // Every TempleCeremonySync packet, from either side.
        public void HandleCeremony(NetReader r) => Ceremonies.Handle(r);

        private void MoveLocalPlayerToChurch()
        {
            if (PlayerFarming.Location == FollowerLocation.Church) return;

            if (SceneManager.GetActiveScene().name == "Base Biome 1")
            {
                MoveLocalPlayerIntoBuilding(FollowerLocation.Church);
            }
            else
            {
                _pendingEnterLocationAfterSceneLoad = FollowerLocation.Church;
                MMTransition.Play(MMTransition.TransitionType.ChangeRoomWaitToResume, MMTransition.Effect.BlackFade, "Base Biome 1", 1f, string.Empty, null);
            }
        }

        private void MoveLocalPlayerIntoBuilding(FollowerLocation destination)
        {
            try
            {
                EnterBuilding[] doors = UnityEngine.Object.FindObjectsOfType<EnterBuilding>(includeInactive: true);
                for (int i = 0; i < doors.Length; i++)
                {
                    if (doors[i] != null && doors[i].Destination == destination)
                    {
                        PlayerFarming local = Plugin.Runtime?.RemotePlayers?.LocalPlayer ?? PlayerFarming.Instance;
                        if (local != null)
                        {
                            local.transform.position = doors[i].transform.position;
                            _log.Info($"Moved local player to EnterBuilding door for {destination}.");
                            return;
                        }
                    }
                }

                // Fallback: activate LocationManager directly if door object wasn't found.
                if (LocationManager.LocationManagers.TryGetValue(destination, out LocationManager lm) && lm != null)
                {
                    LocationManager.ActivateLocation(destination);
                    PlayerFarming local = Plugin.Runtime?.RemotePlayers?.LocalPlayer ?? PlayerFarming.Instance;
                    if (local != null)
                    {
                        lm.PositionPlayer(local.gameObject);
                    }
                }
            }
            catch (Exception ex)
            {
                _log.Warn($"MoveLocalPlayerIntoBuilding({destination}) warning: {ex.Message}");
            }
        }

        // ---------------- CROSS-LOCATION WARP TO PARTNER (Q16) ----------------

        public bool TryWarpToPartnerCrossLocation()
        {
            if (!_session.IsActive || _session.Phase != ConnectionPhase.InGame) return false;
            if (LocationManager.LocationIsDungeon(PlayerFarming.Location))
            {
                _showToast?.Invoke("Not during a crusade.");
                return false;
            }

            RemotePlayerInfo partner = _session.GetPrimaryRemote();
            if (partner == null) return false;

            FollowerLocation partnerLoc = (FollowerLocation)partner.Location;
            if (LocationManager.LocationIsDungeon(partnerLoc))
            {
                _showToast?.Invoke("Your partner is on a crusade.");
                return false;
            }

            // Same location -> immediate position warp!
            if (partnerLoc == PlayerFarming.Location)
            {
                return Plugin.Runtime?.RemotePlayers?.TryWarpLocalToPartner() == true;
            }

            string targetScene = !string.IsNullOrEmpty(partner.SceneName)
                ? partner.SceneName
                : GuessSceneForLocation(partnerLoc);

            string currentScene = SceneManager.GetActiveScene().name;
            if (currentScene == targetScene && currentScene == "Base Biome 1")
            {
                _pendingWarpToPartnerAfterSceneLoad = true;
                MoveLocalPlayerIntoBuilding(partnerLoc);
                _showToast?.Invoke($"Going to {partner.Name}...");
                return true;
            }

            if (!string.IsNullOrEmpty(targetScene))
            {
                _pendingWarpToPartnerAfterSceneLoad = true;
                if (targetScene == "Base Biome 1" && partnerLoc != FollowerLocation.Base)
                {
                    _pendingEnterLocationAfterSceneLoad = partnerLoc;
                }
                _showToast?.Invoke($"Going to {partner.Name}...");
                MMTransition.Play(MMTransition.TransitionType.ChangeRoomWaitToResume, MMTransition.Effect.BlackFade, targetScene, 1f, string.Empty, null);
                return true;
            }

            return false;
        }

        private static string GuessSceneForLocation(FollowerLocation loc)
        {
            switch (loc)
            {
                case FollowerLocation.Base:
                case FollowerLocation.Church:
                case FollowerLocation.DoorRoom:
                    return "Base Biome 1";
                case FollowerLocation.HubShore:
                case FollowerLocation.HubShore_Lighthouse:
                    return "Hub-Shore";
                case FollowerLocation.Hub1_RatauOutside:
                case FollowerLocation.Hub1_RatauInside:
                    return "Dungeon Ratau Home";
                case FollowerLocation.Hub1_Sozo:
                    return "Hub-Sozo";
                default:
                    return "Base Biome 1";
            }
        }
    }

    // Temple ceremonies with both players in the Temple. The host always runs the native sequence, for whichever
    // player performs it, so costs, deaths, faith and cooldowns happen once. The other machine shows it: camera and
    // dialogue through CutsceneSync, followers, effects and sounds from here. A client performing alone runs it itself.
    internal sealed class CeremonySync
    {
        private const double PropInterval = 0.1;
        private const double ReplyTimeout = 12.0;
        private const double IdleAltar = 1.0;
        private const double LostAltar = 4.0;

        private enum Step : byte { Idle, Menu, Performing }

        private sealed class Prop
        {
            public GameObject Item;
            public Func<Spine.AnimationState> State;
            public Func<SkeletonData> Data;
            // It rises, sinks or grows.
            public bool Moves;
            public ParticleSystem Particles;
            public Animator Animator;
            public PlayerFarming Player;
        }

        private struct PropState
        {
            public bool Active, Loop, Emits;
            public string Animation;
            // Of an animator.
            public int Clip;
            public Color Tint;
            public Vector3 Place, Scale;
            public bool SameAs(PropState other) => Active == other.Active && Loop == other.Loop && Animation == other.Animation && Emits == other.Emits && Clip == other.Clip && Tint == other.Tint &&
                Place == other.Place && Scale == other.Scale;
        }

        private sealed class HostMenu
        {
            public UIMenuBase Menu;
            public CeremonyMenuRequest Request;
            public bool Sent;
        }

        private static readonly Action<Interaction_TempleAltar> DoSermon =
            AccessTools.MethodDelegate<Action<Interaction_TempleAltar>>(AccessTools.Method(typeof(Interaction_TempleAltar), "DoSermon"));
        private static readonly Action<Interaction_TempleAltar> DoCancel =
            AccessTools.MethodDelegate<Action<Interaction_TempleAltar>>(AccessTools.Method(typeof(Interaction_TempleAltar), "DoCancel"));
        private static readonly Func<Interaction_TempleAltar, bool> LevelUpsWaiting =
            AccessTools.MethodDelegate<Func<Interaction_TempleAltar, bool>>(AccessTools.Method(typeof(Interaction_TempleAltar), "FollowersReadyForLevelUp"));
        private static readonly System.Reflection.FieldInfo SermonState = AccessTools.Field(typeof(SermonController), "state");
        private static readonly System.Reflection.FieldInfo TreeNodes = AccessTools.Field(typeof(UIUpgradePlayerTreeMenuController), "_treeNodes");
        private static readonly System.Reflection.MethodInfo UnlockNode = AccessTools.Method(typeof(UIUpgradePlayerTreeMenuController), "PerformUnlock");
        private static readonly System.Reflection.FieldInfo FollowerMenuCancelled = AccessTools.Field(typeof(UIFollowerSelectMenuController), "_didCancel");
        private static readonly System.Reflection.FieldInfo WheelFinalized = AccessTools.Field(typeof(UISermonWheelController), "_finalizedSelection");

        private readonly FileLogger _log;
        private readonly SessionState _session;
        private readonly Action<byte[], DeliveryMode> _send;
        private readonly Action<string> _toast;
        private readonly SplitLocationSyncService _temple;

        // Host: a ceremony the client performs.
        private readonly CeremonyBook _book = new CeremonyBook();
        private readonly FollowerHolds _holds = new FollowerHolds();
        private readonly Dictionary<int, FollowerTask> _heldTasks = new Dictionary<int, FollowerTask>();
        private Step _step;
        private CeremonyKind _kind, _queuedKind;
        private UpgradeSystem.Type _ritual, _queuedRitual;
        private int _queuedId;
        private PlayerFarming _performer;
        private bool _bypass;
        private UIAltarMenuController _altarMenu;
        private HostMenu _menu;
        private double _idleSince;

        // The altar on this machine is in use by this machine's player.
        private bool _altarOpen, _alone;
        private double _altarSeen;

        // Client.
        private int _requests, _waitingFor;
        private UIMenuBase _answering;
        private UIUpgradePlayerTreeMenuController _tree;
        private Action<int> _treeAnswer;
        private double _waitingSince;
        private readonly HashSet<int> _sentHold = new HashSet<int>();

        // The show: sent by the machine running a ceremony, applied by the one watching.
        private ChurchFollowerManager _church;
        private Prop[] _props;
        private PropState[] _sentProps, _baseline;
        private float _baselineLight, _baselineRed;
        private bool _baselineLit;
        private bool _showing, _wasFading;
        private bool? _bookLies;
        private Dictionary<int, PropState> _placed;
        private double _nextShow, _watchedAt;
        private readonly Dictionary<int, KeyValuePair<FollowerManager.SpawnedFollower, int>> _copies =
            new Dictionary<int, KeyValuePair<FollowerManager.SpawnedFollower, int>>();
        private readonly Dictionary<int, CastPose> _sentPoses = new Dictionary<int, CastPose>();
        private readonly Dictionary<int, FollowerManager.SpawnedFollower> _doubles = new Dictionary<int, FollowerManager.SpawnedFollower>();
        private readonly HashSet<int> _outside = new HashSet<int>();
        private readonly List<CastPose> _poses = new List<CastPose>();
        private readonly List<int> _gone = new List<int>();

        private static MultiplayerRuntime Runtime => Plugin.Runtime;
        private static double Now => Time.unscaledTime;
        private static bool InChurch => PlayerFarming.Location == FollowerLocation.Church;
        private static bool InStage => CameraFollowTarget.Instance != null && CameraFollowTarget.Instance.IN_CONVERSATION;
        private bool Connected => _session.Phase == ConnectionPhase.InGame && _session.HasRemotePlayers;
        private bool PartnerInChurch
        {
            get
            {
                RemotePlayerInfo partner = _session.GetPrimaryRemote();
                return partner != null && partner.Location == (int)FollowerLocation.Church;
            }
        }
        // This machine runs a ceremony the partner is watching.
        private bool Running => Connected && InChurch && PartnerInChurch && Runtime.CutsceneSync.IsPlaying && !Runtime.CutsceneSync.IsMirroring;

        internal CeremonySync(FileLogger log, SessionState session, Action<byte[], DeliveryMode> send, Action<string> toast, SplitLocationSyncService temple)
        {
            _log = log;
            _session = session;
            _send = send;
            _toast = toast;
            _temple = temple;
            Altar = new AltarWatch(log, write => Send(CeremonyMessage.Altar, write));
            Effects = new CeremonyEffects(write => Send(CeremonyMessage.Effect, write), () => Running, () => Watching);
            Things = new CeremonyThings(write => Send(CeremonyMessage.Thing, write), () => Running, () => Watching);
            Sermon = new SermonShow(write => Send(CeremonyMessage.Sermon, write), () => Running, () => Watching);
        }

        internal AltarWatch Altar { get; }
        internal SermonShow Sermon { get; }
        internal CeremonyEffects Effects { get; }
        internal CeremonyThings Things { get; }

        internal bool Owns(int followerId)
        {
            if (_session.IsHost) return _holds.Contains(followerId);
            if (!_alone || !_altarOpen || Ritual.FollowerToAttendSermon == null) return false;
            foreach (FollowerBrain brain in Ritual.FollowerToAttendSermon)
                if (brain?.Info != null && brain.Info.ID == followerId) return true;
            return false;
        }

        internal void Handle(NetReader r)
        {
            CeremonyMessage kind = (CeremonyMessage)r.ReadByte();
            bool hostOnly = kind == CeremonyMessage.Perform || kind == CeremonyMessage.Answer || kind == CeremonyMessage.Hold;
            bool clientOnly = kind == CeremonyMessage.Denied || kind == CeremonyMessage.Finished || kind == CeremonyMessage.Menu;
            if (_session.IsHost ? clientOnly : hostOnly) return;
            switch (kind)
            {
                case CeremonyMessage.Perform:
                    ReceivePerform(r.ReadInt32(), (CeremonyKind)r.ReadByte(), (UpgradeSystem.Type)r.ReadInt32());
                    break;
                case CeremonyMessage.Denied:
                    if (r.ReadInt32() != _waitingFor) break;
                    _waitingFor = 0;
                    _toast?.Invoke("Not possible right now.");
                    break;
                case CeremonyMessage.Finished:
                    if (r.ReadInt32() == _waitingFor) _waitingFor = 0;
                    break;
                case CeremonyMessage.Menu:
                    OpenMenu(CeremonyMenuRequest.Read(r));
                    break;
                case CeremonyMessage.Answer:
                    ReceiveAnswer(r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
                    break;
                case CeremonyMessage.Props:
                    ReceiveProps(r);
                    break;
                case CeremonyMessage.Cast:
                {
                    int count = CeremonyLists.Count(r);
                    for (int i = 0; i < count; i++) ApplyPose(CastPose.Read(r));
                    break;
                }
                case CeremonyMessage.CastEnd:
                    foreach (int id in CeremonyLists.ReadIds(r)) RemoveDouble(id);
                    break;
                case CeremonyMessage.Sound:
                {
                    string path = r.ReadString();
                    if (Watching) AudioManager.Instance.PlayOneShot(path);
                    break;
                }
                case CeremonyMessage.Hold:
                    ReceiveHold(CeremonyLists.ReadIds(r));
                    break;
                case CeremonyMessage.Altar:
                    Altar.Receive(r);
                    break;
                case CeremonyMessage.Sermon:
                    Sermon.Receive(r);
                    break;
                case CeremonyMessage.Effect:
                    Effects.Receive(r);
                    break;
                case CeremonyMessage.Thing:
                    Things.Receive(r);
                    break;
                case CeremonyMessage.Faith:
                {
                    float from = r.ReadSingle(), faith = r.ReadSingle();
                    if (!Watching) break;
                    // From the same place to the same place, whether or not the change itself is here already.
                    FaithFrom = from;
                    FaithBarFake.Play(faith - CultFaithManager.CurrentFaith);
                    break;
                }
                case CeremonyMessage.Dress:
                {
                    int id = r.ReadInt32();
                    bool hooded = r.ReadBool();
                    byte[] clothes = r.ReadBytes();
                    if (!InChurch || Running) break;
                    _wanted.TryGetValue(id, out CastPose pose);
                    pose.Id = id;
                    pose.Hooded = hooded;
                    pose.Clothes = clothes;
                    _wanted[id] = pose;
                    _nextDress = 0;
                    break;
                }
                case CeremonyMessage.Lectern:
                    _bookLies = r.ReadBool();
                    ShowBook();
                    break;
            }
        }

        internal void Tick()
        {
            Effects.Tick();
            if (!Connected) return;
            TrackAltar();
            // While the host performs for the client, the client chooses in a menu of their own and the host's follows it.
            Altar.Tick(InChurch && PartnerInChurch, operating: _step == Step.Idle, ceremony: Running || _answering != null,
                performing: Runtime.CutsceneSync.PartnerHere && Runtime.CutsceneSync.IsPlaying && !Runtime.CutsceneSync.IsMirroring, watching: Runtime.CutsceneSync.IsMirroring);
            Sermon.Tick();
            // As soon as it is bought, so that both see the unlock at the same time.
            if (_tree != null && _tree._didUpgraded)
            {
                _tree = null;
                UpgradeSystem.DisciplePoints = 0;
                _treeAnswer((int)DataManager.Instance.MostRecentPlayerTreeUpgrade);
            }
            if (_session.IsHost) TickHost();
            else if (_waitingFor != 0 && Runtime.CutsceneSync.IsMirroring) _waitingSince = Now;
            else if (_waitingFor != 0 && Now - _waitingSince > ReplyTimeout) _waitingFor = 0;
            Show();
            Things.Tick();
            TickBook();
            if (_baseline != null || _doubles.Count > 0 || Effects.IsAway)
            {
                if (Watching)
                {
                    _watchedAt = Now;
                    MoveProps();
                    KeepDressed();
                }
                else if (Now - _watchedAt > 1.0) StopWatching();
            }
            if (Watching) _undressAt = double.MaxValue;
            else if (Now > _undressAt) Undress();
            else if (_undressAt < double.MaxValue) KeepDressed(leaving: true);
        }

        // The partner left. Whoever stays must be able to finish or leave the altar.
        internal void End()
        {
            Altar.End();
            Sermon.End();
            _tree = null;
            if (_menu != null) SetMenuUsable(_menu.Menu, true);
            _menu = null;
            _answering = null;
            if (_performer != null) HandOver();
            _book.Reset();
            _step = Step.Idle;
            ReceiveHold(new HashSet<int>());
            StopWatching();
            Undress();
            _leavingUntil = 0;
            _copies.Clear();
            _sentPoses.Clear();
            _sentHold.Clear();
            _sentProps = null;
            _showing = _altarOpen = _alone = false;
            _requests = _waitingFor = 0;
        }

        // ---------------- THE ALTAR ----------------

        // Every native start and end of a ceremony is an interaction with the altar.
        internal bool BeforeAltar(Interaction_TempleAltar altar, StateMachine state)
        {
            if (_bypass || !Connected || state == null) return true;
            if (_book.IsRunning)
            {
                if (_step != Step.Performing) return false;
                if (LevelUpsWaiting(altar)) return true;
                altar.Activated = true;
                DoCancel(altar);
                Finish();
                return false;
            }
            PlayerFarming player = state.GetComponent<PlayerFarming>();
            if (player != null && Runtime.RemotePlayers.IsRemotePlayer(player)) return false;
            if (_altarOpen) return true;
            // Everything is put back before something new begins, not in the middle of it.
            StopWatching();
            Undress();
            if (_waitingFor != 0 || _temple.CheckTempleAltarRequiresPull()) return false;
            _altarOpen = true;
            _alone = !PartnerInChurch;
            _altarSeen = Now;
            return true;
        }

        private void TrackAltar()
        {
            if (!_altarOpen) return;
            Interaction_TempleAltar altar = Interaction_TempleAltar.Instance;
            if (altar != null && InChurch && (altar.Activated || InStage)) _altarSeen = Now;
            bool closed = Now - _altarSeen > IdleAltar;
            if (closed) _altarOpen = false;
            if (_session.IsHost || !_alone) return;
            SendHold();
            if (closed) _alone = false;
        }

        // Client, before the native ceremony starts. True: the host performs it instead.
        internal bool Request(CeremonyKind kind, UpgradeSystem.Type ritual)
        {
            if (!Connected || !_session.IsClient || _alone || !PartnerInChurch) return false;
            Interaction_TempleAltar altar = Interaction_TempleAltar.Instance;
            _waitingFor = ++_requests;
            _waitingSince = Now;
            Send(CeremonyMessage.Perform, w =>
            {
                w.WriteInt32(_waitingFor);
                w.WriteByte((byte)kind);
                w.WriteInt32((int)ritual);
            });
            Time.timeScale = 1f;
            altar.Activated = true;
            DoCancel(altar);
            return true;
        }

        // ---------------- HOST: PERFORMING FOR THE CLIENT ----------------

        private bool AltarFree
        {
            get
            {
                Interaction_TempleAltar altar = Interaction_TempleAltar.Instance;
                return altar != null && !altar.Activated && !_altarOpen && !MMTransition.IsPlaying && UIMenuBase.ActiveMenus.Count == 0 &&
                    !Runtime.CutsceneSync.IsPlaying && !InStage && !MMConversation.isPlaying;
            }
        }

        private static bool Allowed(CeremonyKind kind, UpgradeSystem.Type ritual)
        {
            switch (kind)
            {
                case CeremonyKind.Sermon:
                    return true; // Vanilla checks and explains this itself.
                case CeremonyKind.Ritual:
                    if (Woolhaven.IsAside && Ritual.MAJOR_DLC_RITUALS.Contains(ritual)) return false;
                    break;
                case CeremonyKind.Doctrine:
                    ritual = UpgradeSystem.PrimaryRitual1;
                    break;
                case CeremonyKind.CrystalDoctrine:
                    ritual = UpgradeSystem.Type.Ritual_CrystalDoctrine;
                    break;
                default:
                    return false;
            }
            return Enum.IsDefined(typeof(UpgradeSystem.Type), ritual) && UpgradeSystem.GetUnlocked(ritual) &&
                (UpgradeSystem.UserCanAffordUpgrade(ritual) || DataManager.Instance.NextRitualFree) &&
                UpgradeSystem.GetCoolDownNormalised(ritual) <= 0f;
        }

        private void ReceivePerform(int id, CeremonyKind kind, UpgradeSystem.Type ritual)
        {
            if (!InChurch || !PartnerInChurch || !Allowed(kind, ritual))
            {
                Reply(CeremonyMessage.Denied, id);
                return;
            }
            CeremonyReply reply = _book.Request(id, AltarFree, Now);
            if (reply == CeremonyReply.Ignored) return;
            _queuedKind = kind;
            _queuedRitual = ritual;
            _queuedId = id;
            if (reply == CeremonyReply.Start) Begin();
        }

        private void Begin()
        {
            _kind = _queuedKind;
            _ritual = _queuedRitual;
            _performer = Runtime.RemotePlayers.RemotePlayer;
            Interaction_TempleAltar altar = Interaction_TempleAltar.Instance;
            if (_performer == null || _performer.state == null || altar == null)
            {
                Reply(CeremonyMessage.Denied, _book.Finish());
                _performer = null;
                return;
            }
            _log.Info($"[TEMPLE] Performing {_kind} {_ritual} for the partner.");
            StopWatching();
            Undress();
            _step = Step.Menu;
            _altarMenu = null;
            _idleSince = Now;
            PlayerFarming.Instance = _performer;
            _bypass = true;
            try { altar.OnInteract(_performer.state); }
            finally { _bypass = false; }
        }

        internal void OnAltarMenu(UIAltarMenuController menu)
        {
            if (_step == Step.Menu) _altarMenu = menu;
        }

        private void TickHost()
        {
            bool? queued = _book.TryStartQueued(AltarFree && InChurch && PartnerInChurch, Now);
            if (queued == true) Begin();
            else if (queued == false) Reply(CeremonyMessage.Denied, _queuedId);
            if (!_book.IsRunning) return;

            Interaction_TempleAltar altar = Interaction_TempleAltar.Instance;
            if (altar == null || _performer == null)
            {
                Finish();
                return;
            }
            if (PlayerFarming.Instance != _performer) PlayerFarming.Instance = _performer;
            if (_step == Step.Menu && _altarMenu != null) StartCeremony(altar);
            TickHostMenu();
            if (altar.Activated || InStage || _menu != null) _idleSince = Now;
            else if (Now - _idleSince > LostAltar) Finish(); // Vanilla refused it or gave the player back by itself.
        }

        // The altar menu is native UI for the performer, who has already chosen on their own screen.
        private void StartCeremony(Interaction_TempleAltar altar)
        {
            UIAltarMenuController menu = _altarMenu;
            _altarMenu = null;
            _step = Step.Performing;
            menu.Hide(immediate: true);
            Time.timeScale = 1f;
            MonoSingleton<UIManager>.Instance.ForceBlockMenus = false;
            if (_kind == CeremonyKind.Sermon)
            {
                DoSermon(altar);
                return;
            }
            altar.Activated = false;
            if (_kind == CeremonyKind.Ritual) altar.PerformRitual(_ritual);
            else if (_kind == CeremonyKind.Doctrine) UIPlayerUpgradesMenuController.OnDoctrineUnlockSelected?.Invoke();
            else UIPlayerUpgradesMenuController.OnCrystalDoctrineUnlockSelected?.Invoke();
        }

        private void Finish()
        {
            Reply(CeremonyMessage.Finished, _book.Finish());
            _step = Step.Idle;
            _performer = null;
            _altarMenu = null;
            _menu = null;
            Altar.Unshare();
        }

        private void HandOver()
        {
            PlayerFarming local = Runtime.RemotePlayers.LocalPlayer;
            Interaction_TempleAltar altar = Interaction_TempleAltar.Instance;
            _performer = null;
            if (local == null || altar == null) return;
            PlayerFarming.Instance = local;
            altar.state = local.state;
            altar.playerFarming = local;
            local.state.LockStateChanges = false;
            SermonController sermon = altar.GetComponent<SermonController>();
            if (sermon != null) SermonState.SetValue(sermon, local.state);
        }

        private void Reply(CeremonyMessage kind, int id) => Send(kind, w => w.WriteInt32(id));

        // ---------------- HOST: MENUS THE CLIENT ANSWERS ----------------

        private void Relay(UIMenuBase menu, CeremonyMenu kind, int type, bool cancellable)
        {
            if (_step != Step.Performing || menu == null) return;
            _menu = new HostMenu { Menu = menu, Request = new CeremonyMenuRequest { Menu = kind, Type = type, Cancellable = cancellable } };
            Altar.Share(menu);
        }

        internal void OnFollowerMenu(UIFollowerSelectMenuController menu, UpgradeSystem.Type type, bool cancellable) =>
            Relay(menu, CeremonyMenu.Follower, (int)type, cancellable);

        internal void OnUpgradeMenu(UIUpgradePlayerTreeMenuController menu) => Relay(menu, CeremonyMenu.PlayerUpgrade, 0, false);

        internal void OnSermonWheel(UISermonWheelController menu, InventoryItem.ITEM_TYPE currency) =>
            Relay(menu, CeremonyMenu.SermonCategory, (int)currency, true);

        private static void SetMenuUsable(UIMenuBase menu, bool usable)
        {
            if (menu != null && menu.CanvasGroup != null) menu.CanvasGroup.blocksRaycasts = usable;
        }

        private void TickHostMenu()
        {
            if (_menu == null) return;
            if (_menu.Menu == null || !_menu.Menu.gameObject.activeInHierarchy)
            {
                _menu = null;
                Altar.Unshare();
                _book.CloseMenu();
                return;
            }
            Altar.Share(_menu.Menu);
            if (_menu.Sent) return;
            _menu.Sent = true;

            var options = new List<KeyValuePair<int, int>>();
            var selectable = new List<int>();
            switch (_menu.Menu)
            {
                case UIFollowerSelectMenuController followers:
                    foreach (FollowerSelectEntry entry in followers.FollowerSelectEntries)
                    {
                        options.Add(new KeyValuePair<int, int>(entry.FollowerInfo.ID, (int)entry.AvailabilityStatus));
                        if (entry.AvailabilityStatus == FollowerSelectEntry.Status.Available) selectable.Add(entry.FollowerInfo.ID);
                    }
                    break;
                case UIUpgradePlayerTreeMenuController tree:
                    foreach (UpgradeTreeNode node in (List<UpgradeTreeNode>)TreeNodes.GetValue(tree))
                        if (!UpgradeSystem.GetUnlocked(node.Upgrade)) selectable.Add((int)node.Upgrade);
                    break;
                default:
                    for (SermonCategory category = SermonCategory.Afterlife; category < SermonCategory.Count; category++) selectable.Add((int)category);
                    break;
            }
            CeremonyMenuRequest request = _menu.Request;
            request.Ceremony = _book.Active;
            request.Sequence = _book.OpenMenu(selectable, request.Cancellable);
            request.Options = options;
            Send(CeremonyMessage.Menu, request.Write);
        }

        private void ReceiveAnswer(int ceremony, int sequence, int value)
        {
            if (_menu == null || _menu.Menu == null || !_book.Answer(ceremony, sequence, value)) return;
            HostMenu open = _menu;
            _menu = null;
            Altar.Unshare();
            switch (open.Menu)
            {
                case UIFollowerSelectMenuController followers:
                    if (value < 0) FollowerMenuCancelled.SetValue(followers, true);
                    else followers.OnFollowerSelected?.Invoke(followers.FollowerSelectEntries.Find(entry => entry.FollowerInfo.ID == value).FollowerInfo);
                    followers.Hide();
                    break;
                case UIUpgradePlayerTreeMenuController tree:
                {
                    UpgradeTreeNode node = ((List<UpgradeTreeNode>)TreeNodes.GetValue(tree)).Find(item => (int)item.Upgrade == value);
                    if (node == null || !node.IsAvailable())
                    {
                        // Ask again rather than unlocking something out of order.
                        open.Sent = false;
                        _menu = open;
                        return;
                    }
                    UnlockNode.Invoke(tree, new object[] { node });
                    break; // Plays the unlock here too, and then closes by itself.
                }
                case UISermonWheelController wheel:
                    if (value >= 0)
                    {
                        WheelFinalized.SetValue(wheel, true);
                        wheel.OnItemChosen?.Invoke((SermonCategory)value);
                    }
                    wheel.Hide();
                    break;
            }
        }

        internal static List<FollowerSelectEntry> Entries(List<KeyValuePair<int, int>> options)
        {
            var entries = new List<FollowerSelectEntry>(options.Count);
            foreach (KeyValuePair<int, int> option in options)
            {
                FollowerInfo info = FollowerInfo.GetInfoByID(option.Key, includeDead: true);
                if (info != null) entries.Add(new FollowerSelectEntry(info, (FollowerSelectEntry.Status)option.Value));
            }
            return entries;
        }

        // ---------------- CLIENT: MENUS ----------------

        private void OpenMenu(CeremonyMenuRequest request)
        {
            bool answered = false;
            void Answer(int value)
            {
                if (answered) return;
                answered = true;
                Send(CeremonyMessage.Answer, w =>
                {
                    w.WriteInt32(request.Ceremony);
                    w.WriteInt32(request.Sequence);
                    w.WriteInt32(value);
                });
            }

            MonoSingleton<UINavigatorNew>.Instance.AllowInputOnlyFromPlayer = Runtime.RemotePlayers.LocalPlayer;
            MonoSingleton<UIManager>.Instance.ForceBlockMenus = false;
            switch (request.Menu)
            {
                case CeremonyMenu.Follower:
                {
                    UIFollowerSelectMenuController menu = MonoSingleton<UIManager>.Instance.FollowerSelectMenuTemplate.Instantiate();
                    _answering = menu;
                    menu.Show(Entries(request.Options), false, (UpgradeSystem.Type)request.Type, true, request.Cancellable, true, false, false);
                    menu.OnFollowerSelected += info => Answer(info.ID);
                    menu.OnCancel += () => Answer(-1);
                    break;
                }
                case CeremonyMenu.PlayerUpgrade:
                {
                    UpgradeSystem.DisciplePoints = 1;
                    UIUpgradePlayerTreeMenuController menu = MonoSingleton<UIManager>.Instance.ShowPlayerUpgradeTree();
                    _answering = _tree = menu;
                    _treeAnswer = Answer;
                    break;
                }
                case CeremonyMenu.SermonCategory:
                {
                    UISermonWheelController menu = MonoSingleton<UIManager>.Instance.SermonWheelTemplate.Instantiate();
                    _answering = menu;
                    menu.Show((InventoryItem.ITEM_TYPE)request.Type);
                    menu.OnItemChosen += category => Answer((int)category);
                    menu.OnHide += () => Answer(-1);
                    break;
                }
            }
        }

        // ---------------- FOLLOWERS OF A CEREMONY THE CLIENT RUNS ALONE ----------------

        private void SendHold()
        {
            var wanted = new HashSet<int>();
            if (_altarOpen && Ritual.FollowerToAttendSermon != null)
                foreach (FollowerBrain brain in Ritual.FollowerToAttendSermon)
                    if (brain?.Info != null) wanted.Add(brain.Info.ID);
            if (wanted.SetEquals(_sentHold)) return;
            _sentHold.Clear();
            _sentHold.UnionWith(wanted);
            Send(CeremonyMessage.Hold, w => CeremonyLists.WriteIds(w, wanted));
        }

        private void ReceiveHold(HashSet<int> wanted)
        {
            var taken = new List<int>();
            var released = new List<int>();
            _holds.Update(wanted, taken, released);
            foreach (int id in taken)
            {
                FollowerBrain brain = FollowerBrain.FindBrainByID(id);
                if (brain == null) continue;
                var hold = new FollowerTask_ManualControl();
                _heldTasks[id] = hold;
                brain.HardSwapToTask(hold);
            }
            foreach (int id in released)
            {
                FollowerBrain brain = FollowerBrain.FindBrainByID(id);
                if (_heldTasks.TryGetValue(id, out FollowerTask hold) && brain != null && ReferenceEquals(brain.CurrentTask, hold)) brain.CompleteCurrentTask();
                _heldTasks.Remove(id);
            }
        }

        // ---------------- THE SHOW: SENDING ----------------

        internal void OnCopySpawned(FollowerManager.SpawnedFollower copy, FollowerInfo source, FollowerLocation location)
        {
            if (copy == null || !Running) return;
            if (location == FollowerLocation.Base) _outside.Add(copy.FollowerFakeInfo.ID);
            if (location == FollowerLocation.Church || location == FollowerLocation.Base) _copies[copy.FollowerFakeInfo.ID] =
                new KeyValuePair<FollowerManager.SpawnedFollower, int>(copy, source.ID);
        }

        internal void OnSound(string path)
        {
            if (!Running || !CeremonyEffects.Belongs(path)) return;
            Send(CeremonyMessage.Sound, w => w.WriteString(path));
        }

        internal void OnFaithBar(float amount)
        {
            if (Running) Send(CeremonyMessage.Faith, w =>
            {
                w.WriteSingle(CultFaithManager.CurrentFaith);
                w.WriteSingle(CultFaithManager.CurrentFaith + amount);
            });
        }

        /// <summary>Where the partner's bar begins, until the one here has appeared.</summary>
        internal static float? FaithFrom { get; set; }

        // The game takes the book off the altar for whoever steps up to it, and puts it back at moments of its own.
        private void TickBook()
        {
            Interaction_TempleAltar altar = Interaction_TempleAltar.Instance;
            if (!InChurch || !PartnerInChurch || altar == null || altar.spriteRenderer == null)
            {
                _bookLies = null;
                return;
            }
            if (Watching && _bookLies != null)
            {
                ShowBook();
                return;
            }
            bool lies = altar.spriteRenderer.sprite != altar.AltarNoBook;
            if (_bookLies == lies) return;
            // Coming together, the host's altar is the one that counts.
            bool tell = _bookLies != null || _session.IsHost;
            _bookLies = lies;
            if (tell) Send(CeremonyMessage.Lectern, w => w.WriteBool(lies));
        }

        private void ShowBook()
        {
            Interaction_TempleAltar altar = Interaction_TempleAltar.Instance;
            if (_bookLies == null || !InChurch || altar == null || altar.spriteRenderer == null) return;
            Sprite wanted = _bookLies.Value ? altar.AltarShowBook : altar.AltarNoBook;
            if (altar.spriteRenderer.sprite != wanted) altar.spriteRenderer.sprite = wanted;
        }

        // Followers put their clothes on anew when the temple is there again. What was said while it was gone did not reach them.
        private double _repeatAt = double.MaxValue, _nextDress;
        internal void OnBackInTemple()
        {
            if (Running) _repeatAt = Now + 0.5;
        }

        private void Show()
        {
            if (!Running)
            {
                if (_showing)
                {
                    SendCastEnd(true);
                    _leavingUntil = Now + Leaving;
                }
                _showing = false;
                SendClothes();
                return;
            }
            if (!_showing)
            {
                _showing = true;
                _sentProps = null;
                _sentPoses.Clear();
            }
            if (Now < _nextShow) return;
            _nextShow = Now + PropInterval;
            if (Now > _repeatAt)
            {
                _repeatAt = double.MaxValue;
                _sentPoses.Clear();
            }
            SendProps();
            SendCast();
        }

        // Each follower takes the hood off in their own time, and most do so when the ceremony itself is already over.
        private const double Leaving = 6.0;
        private double _leavingUntil, _undressAt = double.MaxValue;
        private void SendClothes()
        {
            if (Now > _leavingUntil || Now < _nextShow || !InChurch) return;
            _nextShow = Now + PropInterval;
            foreach (Follower body in FollowerManager.FollowersAtLocation(FollowerLocation.Church))
            {
                if (body == null || body.Brain?.Info == null || body.Spine == null || body.Spine.Skeleton == null || !_sentPoses.TryGetValue(body.Brain.Info.ID, out CastPose sent)) continue;
                byte[] clothes = Costumes.Of(body.Spine.Skeleton);
                bool hooded = body.Outfit != null && body.Outfit.IsHooded;
                if (clothes == null || sent.Hooded == hooded && CeremonyThings.Same(clothes, sent.Clothes)) continue;
                sent.Hooded = hooded;
                sent.Clothes = clothes;
                _sentPoses[body.Brain.Info.ID] = sent;
                Send(CeremonyMessage.Dress, w =>
                {
                    w.WriteInt32(body.Brain.Info.ID);
                    w.WriteBool(hooded);
                    w.WriteBytes(clothes);
                });
            }
        }

        private bool FindProps()
        {
            ChurchFollowerManager church = ChurchFollowerManager.Instance;
            Interaction_TempleAltar altar = Interaction_TempleAltar.Instance;
            if (church == null || altar == null) return false;
            if (_church == church && _props != null && Array.TrueForAll(_props, prop => prop.Player == null || prop.Item != null)) return true;
            _church = church;
            _sentProps = null;
            _baseline = null;
            _placed = null;
            Interaction_FireDancePit pit = church.FirePit;
            _props = new[]
            {
                Plain(church.RedLightingVolume), Plain(church.NormalLightingVolume), Moving(church.FeastTable), Moving(church.DrinkTable),
                Moving(pit), Plain(pit != null ? pit.BonfireOn : null), Plain(pit != null ? pit.BonfireOff : null), Plain(church.RedOverlay), Animated(church.RitualOverlay), Animated(church.SermonOverlay), Animated(church.SacrificeOverlay),
                Plain(church.FireOverlay), Animated(church.RitualEffect), Animated(church.SermonEffect), Animated(church.PortalEffect),
                Animated(church.SacrificeTentacles), Moving(church.Light), Moving(church.GodRays), Moving(church.Mushrooms), Plain(church.Goop),
                Moving(church.Water), Moving(church.FarmMud), Moving(church.Snow), Moving(church.Sparkles), Moving(church.Ring),
                Animated(altar.PortalEffect), Plain(altar.FrontWall), Body(lamb: true), Body(lamb: false)
            };
            return true;
        }

        private static Prop Plain(Component item) => Plain(item != null ? item.gameObject : null);
        private static Prop Plain(GameObject item) => item == null ? new Prop() :
            new Prop { Item = item, Particles = item.GetComponent<ParticleSystem>(), Animator = item.GetComponent<Animator>() };
        // Some rituals hide both players for a while.
        private static Prop Body(bool lamb)
        {
            foreach (PlayerFarming player in PlayerFarming.players)
                if (player != null && player.isLamb == lamb && player.Spine != null) return new Prop { Item = player.Spine.gameObject, Player = player };
            return new Prop();
        }
        private static Prop Moving(Component item) => Moving(item != null ? item.gameObject : null);
        private static Prop Moving(GameObject item)
        {
            Prop prop = Plain(item);
            prop.Moves = item != null;
            return prop;
        }
        // In the temple itself, where a ritual puts them around somebody.
        private static Prop Animated(SkeletonAnimation item) => item == null ? new Prop() :
            new Prop { Item = item.gameObject, Moves = true, State = () => item.AnimationState, Data = () => item.Skeleton?.Data };
        private static Prop Animated(SkeletonGraphic item) => item == null ? new Prop() :
            new Prop { Item = item.gameObject, State = () => item.AnimationState, Data = () => item.Skeleton?.Data };

        private static PropState Read(Prop prop)
        {
            if (prop.Item == null) return default;
            var state = new PropState { Active = prop.Item.activeSelf };
            TrackEntry track = state.Active ? prop.State?.Invoke()?.GetCurrent(0) : null;
            state.Animation = track?.Animation?.Name;
            state.Loop = track != null && track.Loop;
            state.Emits = state.Active && prop.Particles != null && prop.Particles.isEmitting;
            if (state.Active && prop.Animator != null && prop.Animator.runtimeAnimatorController != null)
            {
                state.Clip = prop.Animator.GetCurrentAnimatorStateInfo(0).fullPathHash;
                Material goo = TintOf(prop);
                if (goo != null) state.Tint = goo.GetColor(TintName);
            }
            if (prop.Moves)
            {
                state.Place = prop.Item.transform.position;
                state.Scale = prop.Item.transform.localScale;
            }
            return state;
        }

        // The name the game gives it.
        private const string TintName = "_TintCOlor";

        private static Material TintOf(Prop prop)
        {
            var surface = prop.Animator != null ? prop.Animator.GetComponentInChildren<MeshRenderer>() : null;
            return surface != null && surface.material.HasProperty(TintName) ? surface.material : null;
        }

        private void SendProps()
        {
            if (!FindProps()) return;
            bool all = _sentProps == null;
            if (all) _sentProps = new PropState[_props.Length];
            var changed = new List<int>();
            for (int i = 0; i < _props.Length; i++)
            {
                PropState state = Read(_props[i]);
                if (!all && state.SameAs(_sentProps[i])) continue;
                _sentProps[i] = state;
                changed.Add(i);
            }
            Light light = Interaction_TempleAltar.Instance.RitualLighting;
            float red = _church.RedOverlay != null ? _church.RedOverlay.alpha : 0f;
            // Lights fade continuously, so they are part of every update while one is on.
            bool fading = light != null && light.gameObject.activeSelf || red > 0f;
            if (changed.Count == 0 && !fading && !_wasFading) return;
            _wasFading = fading;
            Send(CeremonyMessage.Props, w =>
            {
                w.WriteBool(light != null && light.gameObject.activeSelf);
                w.WriteSingle(light != null ? light.intensity : 0f);
                w.WriteSingle(red);
                w.WriteByte((byte)changed.Count);
                foreach (int i in changed)
                {
                    w.WriteByte((byte)i);
                    w.WriteBool(_sentProps[i].Active);
                    w.WriteBool(_sentProps[i].Loop);
                    w.WriteString(_sentProps[i].Animation);
                    w.WriteBool(_sentProps[i].Emits);
                    if (_props[i].Animator != null)
                    {
                        w.WriteInt32(_sentProps[i].Clip);
                        Color tint = _sentProps[i].Tint;
                        EncounterValues.Write(w, new Vector3(tint.r, tint.g, tint.b));
                        w.WriteSingle(tint.a);
                    }
                    if (!_props[i].Moves) continue;
                    EncounterValues.Write(w, _sentProps[i].Place);
                    EncounterValues.Write(w, _sentProps[i].Scale);
                }
            });
        }

        private void SendCast()
        {
            _poses.Clear();
            foreach (KeyValuePair<int, KeyValuePair<FollowerManager.SpawnedFollower, int>> copy in _copies)
            {
                Follower body = copy.Value.Key.Follower;
                if (body == null) _gone.Add(copy.Key);
                else Collect(body, copy.Key, copy.Value.Value, true);
            }
            foreach (Follower body in FollowerManager.FollowersAtLocation(FollowerLocation.Church))
                if (body != null && body.Brain?.Info != null) Collect(body, body.Brain.Info.ID, body.Brain.Info.ID, false);
            if (_gone.Count > 0) SendCastEnd(false);
            if (_poses.Count == 0) return;
            Send(CeremonyMessage.Cast, w =>
            {
                w.WriteInt32(_poses.Count);
                foreach (CastPose pose in _poses) pose.Write(w);
            });
        }

        private void Collect(Follower body, int id, int source, bool copy)
        {
            if (body.Spine == null || body.Spine.Skeleton == null || body.State == null) return;
            TrackEntry track = body.Spine.AnimationState?.GetCurrent(1);
            Vector3 position = body.transform.position;
            var pose = new CastPose
            {
                Id = id, Source = source, Copy = copy, Outside = copy && _outside.Contains(id),
                Plain = body.FollowerWarningIcons != null && !body.FollowerWarningIcons.activeSelf,
                Facing = body.State.facingAngle, ScaleX = body.Spine.Skeleton.ScaleX,
                Animation = track?.Animation?.Name, Loop = track != null && track.Loop,
                Face = body.Spine.AnimationState?.GetCurrent(0)?.Animation?.Name, Alpha = body.Spine.Skeleton.A,
                Hooded = body.Outfit != null && body.Outfit.IsHooded, Clothes = Costumes.Of(body.Spine.Skeleton)
            };
            // Cult followers already walk along through the world state; only copies need their position from here.
            if (copy)
            {
                pose.X = position.x;
                pose.Y = position.y;
                pose.Z = position.z;
            }
            bool known = _sentPoses.TryGetValue(id, out CastPose sent);
            if (known && sent.SameAs(pose)) return;
            _sentPoses[id] = pose;
            if (known && CeremonyThings.Same(pose.Clothes, sent.Clothes)) pose.Clothes = null;
            _poses.Add(pose);
        }

        private void SendCastEnd(bool all)
        {
            if (all) _gone.AddRange(_copies.Keys);
            if (_gone.Count > 0) Send(CeremonyMessage.CastEnd, w => CeremonyLists.WriteIds(w, _gone));
            foreach (int id in _gone)
            {
                _copies.Remove(id);
                _sentPoses.Remove(id);
            }
            _gone.Clear();
        }

        // ---------------- THE SHOW: WATCHING ----------------

        private bool Watching => InChurch && Runtime.CutsceneSync.IsMirroring;

        private void ReceiveProps(NetReader r)
        {
            bool lit = r.ReadBool();
            float intensity = r.ReadSingle();
            float red = r.ReadSingle();
            int count = r.ReadByte();
            // Which of them move is the same on both machines, but only once the temple is known here.
            if (!FindProps()) return;
            bool ready = InChurch && !Running;
            Light light = ready ? Interaction_TempleAltar.Instance.RitualLighting : null;
            if (ready)
            {
                _watchedAt = Now;
                if (_baseline == null)
                {
                    _baseline = Array.ConvertAll(_props, Read);
                    _baselineLit = light != null && light.gameObject.activeSelf;
                    _baselineLight = light != null ? light.intensity : 0f;
                    _baselineRed = _church.RedOverlay != null ? _church.RedOverlay.alpha : 0f;
                }
                SetLight(light, lit, intensity, red);
            }
            for (int i = 0; i < count; i++)
            {
                int index = r.ReadByte();
                if (index >= _props.Length) return;
                Prop prop = _props[index];
                var state = new PropState { Active = r.ReadBool(), Loop = r.ReadBool(), Animation = r.ReadString(), Emits = r.ReadBool() };
                if (prop.Animator != null)
                {
                    state.Clip = r.ReadInt32();
                    Vector3 tint = EncounterValues.ReadVector3(r);
                    state.Tint = new Color(tint.x, tint.y, tint.z, r.ReadSingle());
                }
                if (prop.Moves)
                {
                    state.Place = EncounterValues.ReadVector3(r);
                    state.Scale = EncounterValues.ReadVector3(r);
                }
                if (!ready) continue;
                // What was not there appears where it is, and only then moves.
                bool appears = prop.Item != null && !prop.Item.activeSelf;
                Apply(prop, state);
                if (!prop.Moves) continue;
                if (appears) Place(prop, state, 1f);
                if (_placed == null) _placed = new Dictionary<int, PropState>();
                _placed[index] = state;
            }
        }

        private void MoveProps()
        {
            if (_placed == null || _church == null || _church != ChurchFollowerManager.Instance) return;
            float t = 1f - Mathf.Exp(-14f * Mathf.Min(Time.unscaledDeltaTime, 0.1f));
            foreach (KeyValuePair<int, PropState> entry in _placed) Place(_props[entry.Key], entry.Value, t);
        }

        private static void Place(Prop prop, PropState state, float t)
        {
            if (prop.Item == null) return;
            Transform item = prop.Item.transform;
            if (item.position != state.Place) item.position = Vector3.Lerp(item.position, state.Place, t);
            if (item.localScale != state.Scale) item.localScale = Vector3.Lerp(item.localScale, state.Scale, t);
        }

        private void SetLight(Light light, bool lit, float intensity, float red)
        {
            if (light != null)
            {
                light.gameObject.SetActive(lit);
                light.intensity = intensity;
            }
            if (_church.RedOverlay != null) _church.RedOverlay.alpha = red;
        }

        private static void Apply(Prop prop, PropState state)
        {
            if (prop.Item == null) return;
            if (prop.Item.activeSelf != state.Active)
            {
                prop.Item.SetActive(state.Active);
                if (prop.Player != null) prop.Player.SetCoopIndicatorVisibility(state.Active);
            }
            if (state.Active && prop.Particles != null && prop.Particles.isEmitting != state.Emits)
            {
                if (state.Emits) prop.Particles.Play();
                else prop.Particles.Stop();
            }
            if (state.Active && prop.Animator != null && state.Clip != 0)
            {
                if (prop.Animator.GetCurrentAnimatorStateInfo(0).fullPathHash != state.Clip) prop.Animator.Play(state.Clip, 0, 0f);
                Material goo = TintOf(prop);
                if (goo != null) goo.SetColor(TintName, state.Tint);
            }
            if (!state.Active || string.IsNullOrEmpty(state.Animation) || prop.State == null) return;
            Spine.AnimationState animation = prop.State();
            if (animation == null || animation.GetCurrent(0)?.Animation?.Name == state.Animation ||
                prop.Data()?.FindAnimation(state.Animation) == null) return;
            animation.SetAnimation(0, state.Animation, state.Loop);
        }

        private void ApplyPose(CastPose pose)
        {
            if (!InChurch || Running) return;
            _watchedAt = Now;
            if ((pose.Clothes == null || pose.Clothes.Length == 0) && _wanted.TryGetValue(pose.Id, out CastPose before)) pose.Clothes = before.Clothes;
            _wanted[pose.Id] = pose;
            Follower body = pose.Copy ? FindDouble(pose) : FollowerManager.FindFollowerByID(pose.Id);
            if (body == null || body.Spine == null || body.State == null) return;
            if (pose.Copy) body.transform.position = new Vector3(pose.X, pose.Y, pose.Z);
            body.State.facingAngle = body.State.LookAngle = pose.Facing;
            body.Spine.Skeleton.ScaleX = pose.ScaleX;
            Costumes.Dress(body, pose);
            if (pose.Copy && body.Spine.Skeleton.A != pose.Alpha) body.Spine.Skeleton.A = pose.Alpha;
            // It stays like this until the follower goes back to the camp, where they get another body.
            if (body.FollowerWarningIcons != null && body.FollowerWarningIcons.activeSelf == pose.Plain)
            {
                if (pose.Plain) body.HideAllFollowerIcons();
                else body.ShowAllFollowerIcons(excludeLoyaltyBar: true);
            }
            if (!string.IsNullOrEmpty(pose.Face) && body.Spine.AnimationState != null && body.Spine.AnimationState.GetCurrent(0)?.Animation?.Name != pose.Face &&
                body.Spine.Skeleton.Data.FindAnimation(pose.Face) != null) body.Spine.AnimationState.SetAnimation(0, pose.Face, true);
            if (string.IsNullOrEmpty(pose.Animation) || body.Spine.AnimationState == null ||
                body.Spine.AnimationState.GetCurrent(1)?.Animation?.Name == pose.Animation ||
                body.Spine.Skeleton.Data.FindAnimation(pose.Animation) == null) return;
            body.SetBodyAnimation(pose.Animation, pose.Loop);
        }

        // The game here dresses followers as well, whenever it reads something new about them.
        private readonly Dictionary<int, CastPose> _wanted = new Dictionary<int, CastPose>();
        private void KeepDressed(bool leaving = false)
        {
            if (Now < _nextDress || Effects.IsAway) return;
            _nextDress = Now + 0.2;
            foreach (CastPose pose in _wanted.Values)
            {
                Follower body = pose.Copy ? _doubles.TryGetValue(pose.Id, out FollowerManager.SpawnedFollower copy) ? copy.Follower : null : FollowerManager.FindFollowerByID(pose.Id);
                // Back in the camp they wear what the cult says.
                if (leaving && (body == null || !FollowerManager.FollowersAtLocation(FollowerLocation.Church).Contains(body))) continue;
                if (body != null && body.Spine != null && body.Spine.Skeleton != null) Costumes.Dress(body, pose);
            }
        }

        private void Undress()
        {
            foreach (CastPose pose in _wanted.Values)
            {
                Follower body = pose.Copy ? null : FollowerManager.FindFollowerByID(pose.Id);
                if (body != null && body.Outfit != null && body.Spine != null) Costumes.Undress(body);
            }
            _wanted.Clear();
            _undressAt = double.MaxValue;
        }

        private Follower FindDouble(CastPose pose)
        {
            if (_doubles.TryGetValue(pose.Id, out FollowerManager.SpawnedFollower known)) return known.Follower;
            FollowerInfo source = FollowerInfo.GetInfoByID(pose.Source, includeDead: true);
            if (source == null) return null;
            using (Runtime.CultState.Quiet())
                known = FollowerManager.SpawnCopyFollower(source, new Vector3(pose.X, pose.Y, pose.Z), pose.Outside ? null : ChurchFollowerManager.Instance.transform,
                    pose.Outside ? FollowerLocation.Base : FollowerLocation.Church);
            _doubles[pose.Id] = known;
            return known.Follower;
        }

        private void RemoveDouble(int id)
        {
            if (!_doubles.TryGetValue(id, out FollowerManager.SpawnedFollower copy)) return;
            _doubles.Remove(id);
            FollowerManager.CleanUpCopyFollower(copy);
        }

        private void StopWatching()
        {
            foreach (int id in new List<int>(_doubles.Keys)) RemoveDouble(id);
            Sermon.Stop();
            Effects.Stop();
            Things.Stop();
            _placed = null;
            // The partner goes on telling what those wear who are still here.
            if (_wanted.Count > 0 && _undressAt == double.MaxValue) _undressAt = Now + Leaving;
            if (_baseline != null && _church != null && _church == ChurchFollowerManager.Instance && Interaction_TempleAltar.Instance != null)
            {
                for (int i = 0; i < _props.Length; i++)
                {
                    Apply(_props[i], _baseline[i]);
                    if (_props[i].Moves) Place(_props[i], _baseline[i], 1f);
                }
                SetLight(Interaction_TempleAltar.Instance.RitualLighting, _baselineLit, _baselineLight, _baselineRed);
            }
            _baseline = null;
        }

        private void Send(CeremonyMessage kind, Action<NetWriter> write)
        {
            NetWriter w = new NetWriter(PacketType.TempleCeremonySync, 128);
            w.WriteByte((byte)kind);
            write(w);
            _send(w.ToArray(), DeliveryMode.ReliableOrdered);
        }
    }
}
