using System;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using GoatOverIP.Core.Sync;
using HarmonyLib;
using MMBiomeGeneration;
using MMTools;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GoatOverIP.Plugin.Runtime
{
    public sealed class CrusadeSyncService
    {
        private readonly FileLogger _log;
        private readonly SessionState _session;
        private readonly Action<byte[], DeliveryMode> _send;
        private readonly Action<string> _showToast;
        private DoorSyncService Doors => Plugin.Runtime.DoorSync;
        private PlayerFarming LocalPlayer => Plugin.Runtime.RemotePlayers.LocalPlayer ?? PlayerFarming.Instance;
        private bool Coordinating => Doors.IsCoordinating;

        public CrusadeCoordinator Coordinator { get; } = new CrusadeCoordinator();
        public RoomWaitPacket ActiveRoomWait { get; private set; }
        internal Interaction AuthorizedGate { get; private set; }

        private int? _pendingSeed;
        private FollowerLocation _seedLocation;
        private int _seedFloor;
        // The partner's last wait that is over, whoever ended it. What was sent before that may still arrive.
        private int _endedRemoteProposal;
        private PendingCrusadeProposal _expectedStart;
        private (CrusadeStartPacket Packet, float Expires)? _queuedStart;
        private CrusadeStartPacket? _applyingStart;
        private RoomPosition? _dropInRoom;
        // Looking at the adventure map draws a new seed while the floor stays as it is.
        internal int FloorSeed { get; private set; }
        private int _dropInSeed;
        private RunMap.Snapshot _dropInMap;
        private RoomVisit _exitVisit;
        private RoomExit _localExit;
        private Vector3? _localExitPosition;
        private RoomExit _pendingExit;
        private float _lastWaitBroadcast;
        private (RoomVisit Visit, RoomExit Exit, float Expires)? _clientCommit;

        public CrusadeSyncService(FileLogger log, SessionState session, Action<byte[], DeliveryMode> sendToHostOrBroadcast,
            Action<int, byte[], DeliveryMode> sendToPeer, Action<string> showToast)
        {
            _log = log;
            _session = session;
            _send = sendToHostOrBroadcast;
            _showToast = showToast;
        }

        public void Reset()
        {
            Coordinator.ResetAll();
            _pendingSeed = null;
            _dropInRoom = null;
            _dropInMap = null;
            _expectedStart = null;
            _queuedStart = null;
            _endedRemoteProposal = 0;
            _clientCommit = null;
            ClearRoomWait();
        }

        public void Tick()
        {
            if (!_session.IsActive || _session.Phase != ConnectionPhase.InGame) return;
            UpdateDropIn();
            if (_queuedStart is { } queued)
            {
                if (Time.unscaledTime >= queued.Expires || !AtOrigin(queued.Packet.SourceScene, queued.Packet.SourceLocation))
                {
                    _queuedStart = null;
                    _log.Info($"[Doors] Discarded queued gate start after leaving {queued.Packet.SourceScene}.");
                }
                else if (!MMTransition.IsPlaying)
                {
                    _queuedStart = null;
                    ExecuteStart(queued.Packet);
                }
            }
            double now = Time.unscaledTime;
            PendingCrusadeProposal proposal = Coordinator.ActiveProposal;
            if (IsMine(proposal))
            {
                if (!AtOrigin(proposal.SourceScene, proposal.SourceLocation)) RespondToActiveProposal(accepted: false);
            }
            // This player may be anywhere meanwhile. Only the one at the gate has to stay there.
            else if (proposal != null && !PartnerAtOrigin(proposal.SourceScene, proposal.SourceLocation)) Coordinator.ClearProposal();
            TickGateWait();
            if (_expectedStart != null && (now >= _expectedStart.ExpiresAtSeconds ||
                !AtOrigin(_expectedStart.SourceScene, _expectedStart.SourceLocation))) _expectedStart = null;

            if (!Doors.TryGetVisit(out RoomVisit visit))
            {
                _clientCommit = null;
                ClearRoomWait();
                return;
            }
            if (_clientCommit is { } commit)
            {
                if (now >= commit.Expires || !commit.Visit.Matches(visit))
                {
                    _clientCommit = null;
                    _log.Warn($"[Doors] Discarded unapplied native exit commit for visit {commit.Visit.Sequence}.");
                }
                else if (ActivateExit(commit.Visit, commit.Exit))
                {
                    _clientCommit = null;
                    return;
                }
            }
            DropStaleReadiness(visit);
            CancelIfWalkedAway();

            if (!_session.IsHost || !Coordinator.RoomWaitActive) return;
            if (!Doors.PartnerAttached(visit) || MMTransition.IsPlaying || !Doors.TryFindExit(_pendingExit, requireOpen: true, out _))
            {
                _log.Info($"[Doors] Nobody waits any more: door no longer available in visit {visit.Sequence}.");
                StopWait(visit, _pendingExit, _session.LocalPlayerId);
                return;
            }
            if (now - _lastWaitBroadcast >= 1f) BroadcastWait(visit, _pendingExit, true, Coordinator.RoomInitiatorId, Coordinator.RoomInitiatorName);
        }

        // ---------------- CRUSADE GATES ----------------

        private const float WalkedAway = 3.2f;
        private Vector3 _gateTouched;
        private const float ProposalInterval = 2f;
        private float _nextProposal;

        private bool IsMine(PendingCrusadeProposal proposal) => proposal != null && proposal.ProposerPlayerId == _session.LocalPlayerId;

        // Whoever comes first waits at the gate, also for a partner who still has to come to this place.
        private void TickGateWait()
        {
            PendingCrusadeProposal proposal = Coordinator.ActiveProposal;
            if (!IsMine(proposal)) return;
            PlayerFarming player = LocalPlayer;
            if (player != null && (player.transform.position - _gateTouched).sqrMagnitude > WalkedAway * WalkedAway)
            {
                RespondToActiveProposal(accepted: false);
                return;
            }
            // Again and again: the partner may be loading, or have only just joined.
            if (Time.unscaledTime < _nextProposal) return;
            bool first = _nextProposal == 0f;
            _nextProposal = Time.unscaledTime + ProposalInterval;
            _send(new CrusadeProposalPacket
            {
                ProposalId = proposal.ProposalId,
                ProposerPlayerId = proposal.ProposerPlayerId,
                ProposerName = proposal.ProposerName,
                Location = proposal.Location,
                SceneName = proposal.SceneName,
                SourceScene = proposal.SourceScene,
                SourceLocation = proposal.SourceLocation,
                GateKind = proposal.GateKind
            }.Serialize(), DeliveryMode.ReliableOrdered);
            if (first) _log.Info($"[Doors] Waiting at native gate {proposal.SceneName}/{(FollowerLocation)proposal.Location}, proposal {proposal.ProposalId}.");
        }

        private static bool AtOrigin(string scene, int location) => SceneManager.GetActiveScene().name == scene && (int)PlayerFarming.Location == location;

        private bool PartnerAtOrigin(string scene, int location)
        {
            RemotePlayerInfo partner = _session.GetPrimaryRemote();
            return partner != null && partner.SceneName == scene && partner.Location == location;
        }

        internal bool InterceptGate(NativeGate gate, Collider2D collision)
        {
            if (!collision || gate.Instance == AuthorizedGate) return true;
            PlayerFarming player = collision.GetComponentInParent<PlayerFarming>();
            if (player == null || !collision.CompareTag("Player")) return true;
            if (Plugin.Runtime.RemotePlayers.IsRemotePlayer(player)) return false;
            if (!Coordinating) return true;
            if (!gate.CanEnter || MMTransition.IsPlaying || _expectedStart != null) return false;
            string sourceScene = SceneManager.GetActiveScene().name;
            int sourceLocation = (int)PlayerFarming.Location;
            if (Coordinator.ActiveProposal is PendingCrusadeProposal waiting)
            {
                if (IsMine(waiting)) return false;
                if (waiting.GateKind == gate.Kind && waiting.Location == (int)gate.Location && waiting.SceneName == gate.TargetScene) RespondToActiveProposal(accepted: true);
                else _showToast?.Invoke($"{waiting.ProposerName} is waiting at another gate.");
                return false;
            }
            PendingCrusadeProposal proposal = Coordinator.CreateProposal(_session.LocalPlayerId, _session.LocalPlayerName,
                (int)gate.Location, gate.TargetScene);
            proposal.SourceScene = sourceScene;
            proposal.SourceLocation = sourceLocation;
            proposal.GateKind = gate.Kind;
            _gateTouched = player.transform.position;
            _nextProposal = 0f;
            TickGateWait();
            return false;
        }

        public void HandleCrusadeProposal(int peerId, NetReader reader)
        {
            CrusadeProposalPacket packet = CrusadeProposalPacket.Deserialize(reader);
            RemotePlayerInfo partner = _session.GetPrimaryRemote();
            if (!Coordinating || partner == null || partner.PeerId != peerId || packet.ProposerPlayerId != partner.PlayerId ||
                packet.ProposalId <= _endedRemoteProposal || !PartnerAtOrigin(packet.SourceScene, packet.SourceLocation)) return;
            // Known already.
            if (Coordinator.ActiveProposal is PendingCrusadeProposal known && !IsMine(known) && known.ProposalId == packet.ProposalId) return;
            // Both arrived at the same moment: the host's counts, and this player is already there.
            bool alreadyHere = Coordinator.ActiveProposal is PendingCrusadeProposal own && IsMine(own) && own.GateKind == packet.GateKind &&
                own.Location == packet.Location && own.SceneName == packet.SceneName;
            if ((_session.IsHost && IsMine(Coordinator.ActiveProposal)) || _expectedStart != null) return;
            // Somewhere else there is no gate to look at. It is checked again when somebody walks into it.
            if (AtOrigin(packet.SourceScene, packet.SourceLocation) && !MMTransition.IsPlaying &&
                (!Doors.TryFindGate(packet.GateKind, packet.Location, packet.SceneName, out NativeGate gate) || (_session.IsHost && !gate.CanEnter))) return;

            Coordinator.SetRemoteProposal(new PendingCrusadeProposal
            {
                ProposalId = packet.ProposalId,
                ProposerPlayerId = partner.PlayerId,
                ProposerName = partner.Name,
                Location = packet.Location,
                SceneName = packet.SceneName,
                SourceScene = packet.SourceScene,
                SourceLocation = packet.SourceLocation,
                GateKind = packet.GateKind,
                ExpiresAtSeconds = double.PositiveInfinity
            });
            if (alreadyHere) RespondToActiveProposal(accepted: true);
        }

        public void RespondToActiveProposal(bool accepted)
        {
            PendingCrusadeProposal proposal = Coordinator.ActiveProposal;
            if (proposal == null || (accepted && proposal.ProposerPlayerId == _session.LocalPlayerId)) return;
            Coordinator.ClearProposal();
            if (!IsMine(proposal)) _endedRemoteProposal = Mathf.Max(_endedRemoteProposal, proposal.ProposalId);
            if (accepted && (Time.unscaledTime >= proposal.ExpiresAtSeconds || !AtOrigin(proposal.SourceScene, proposal.SourceLocation))) return;
            SendProposalResponse(proposal, accepted);
            if (!accepted) return;
            if (_session.IsHost) LaunchGate(proposal);
            else ExpectStart(proposal);
        }

        private void SendProposalResponse(PendingCrusadeProposal proposal, bool accepted) =>
            _send(CombatPacketBuilder.BuildCrusadeProposalResponse(proposal.ProposalId, proposal.ProposerPlayerId,
                _session.LocalPlayerId, accepted), DeliveryMode.ReliableOrdered);

        public void HandleCrusadeProposalResponse(int peerId, NetReader reader)
        {
            int id = reader.ReadInt32();
            byte proposer = reader.ReadByte();
            byte responder = reader.ReadByte();
            bool accepted = reader.ReadBool();
            PendingCrusadeProposal proposal = Coordinator.ActiveProposal;
            RemotePlayerInfo partner = _session.GetPrimaryRemote();
            if (!Coordinating || partner == null || partner.PeerId != peerId || partner.PlayerId != responder) return;
            if (!accepted && _expectedStart is PendingCrusadeProposal expected && expected.ProposerPlayerId == proposer && expected.ProposalId == id)
            {
                _expectedStart = null;
                _showToast?.Invoke("The gate has closed.");
                return;
            }
            if (proposal == null || proposal.ProposerPlayerId != proposer || Time.unscaledTime >= proposal.ExpiresAtSeconds ||
                (accepted && (proposer != _session.LocalPlayerId || !AtOrigin(proposal.SourceScene, proposal.SourceLocation)))) return;
            if (!IsMine(proposal)) _endedRemoteProposal = Mathf.Max(_endedRemoteProposal, proposal.ProposalId);
            CrusadeProposalOutcome outcome = Coordinator.HandleProposalResponse(id, accepted);
            if (outcome == CrusadeProposalOutcome.Declined)
                _showToast?.Invoke(proposer == partner.PlayerId ? "Your partner left the gate." : "Your partner does not want to go.");
            else if (outcome == CrusadeProposalOutcome.Accepted)
            {
                if (_session.IsHost) LaunchGate(proposal);
                else ExpectStart(proposal);
            }
        }

        private void ExpectStart(PendingCrusadeProposal proposal)
        {
            proposal.ExpiresAtSeconds = Time.unscaledTime + CrusadeCoordinator.StartTimeoutSeconds;
            _expectedStart = proposal;
        }

        private void LaunchGate(PendingCrusadeProposal proposal)
        {
            if (!_session.IsHost || MMTransition.IsPlaying || !AtOrigin(proposal.SourceScene, proposal.SourceLocation) ||
                !PartnerAtOrigin(proposal.SourceScene, proposal.SourceLocation) ||
                !Doors.TryFindGate(proposal.GateKind, proposal.Location, proposal.SceneName, out NativeGate gate) || !gate.CanEnter)
            {
                SendProposalResponse(proposal, false);
                _showToast?.Invoke("The gate has closed.");
                _log.Info($"[Doors] Rejected gate start for stale or locked proposal {proposal.ProposalId}.");
                return;
            }
            int seed = UnityEngine.Random.Range(int.MinValue + 1, int.MaxValue);
            PrepareSeed(gate.Location, 1, seed);
            if (!ReplayGate(gate))
            {
                _pendingSeed = null;
                SendProposalResponse(proposal, false);
                _log.Warn($"[Doors] Host could not replay native gate {gate.TargetScene}/{gate.Location}.");
                return;
            }
            SendStart(proposal, seed);
        }

        private bool ReplayGate(NativeGate gate)
        {
            Collider2D collider = LocalPlayer?.circleCollider2D;
            if (collider == null || gate.Used || !collider.CompareTag("Player")) return false;
            AuthorizedGate = gate.Instance;
            try { gate.Activate(collider); }
            finally { AuthorizedGate = null; }
            return gate.Used;
        }

        private void SendStart(PendingCrusadeProposal proposal, int seed)
        {
            CrusadeStartPacket packet = new CrusadeStartPacket
            {
                Location = proposal.Location,
                SceneName = proposal.SceneName,
                Seed = seed,
                DungeonLayer = GameManager.CurrentDungeonLayer,
                UseAllLayers = GameManager.DungeonUseAllLayers,
                BossFight = DataManager.Instance.DungeonBossFight,
                ProposalId = proposal.ProposalId,
                ProposerPlayerId = proposal.ProposerPlayerId,
                SourceScene = proposal.SourceScene,
                SourceLocation = proposal.SourceLocation,
                GateKind = proposal.GateKind,
                DungeonFloor = GameManager.CurrentDungeonFloor
            };
            _send(packet.Serialize(), DeliveryMode.ReliableOrdered);
            _log.Info($"[Doors] Host started gate {packet.SceneName}/{packet.Location}, proposal={packet.ProposalId}, seed={seed}, layer={packet.DungeonLayer}, floor={packet.DungeonFloor}.");
        }

        // Explicit --mp-test-crusade automation, not used for live gate entry.
        public void HostLaunchAuthorizedCrusade(FollowerLocation location, string sceneName)
        {
            if (!_session.IsHost || MMTransition.IsPlaying || location != FollowerLocation.Dungeon1_1 || sceneName != "Dungeon1") return;
            int seed = UnityEngine.Random.Range(int.MinValue + 1, int.MaxValue);
            PrepareSeed(location, 1, seed);
            Interaction_BaseDungeonDoor.GetFloor(location);
            SendStart(new PendingCrusadeProposal
            {
                Location = (int)location,
                SceneName = sceneName,
                SourceScene = SceneManager.GetActiveScene().name,
                SourceLocation = (int)PlayerFarming.Location
            }, seed);
            StartTestTransition(sceneName);
        }

        // Both machines start this transition themselves.
        internal bool IsStartingTest { get; private set; }

        private void StartTestTransition(string sceneName)
        {
            IsStartingTest = true;
            try
            {
                MMTransition.Play(MMTransition.TransitionType.ChangeRoomWaitToResume, MMTransition.Effect.BlackFade,
                    sceneName, 1f, string.Empty, _session.IsHost ? (Action)(() => SaveAndLoad.Save()) : null);
            }
            finally { IsStartingTest = false; }
        }

        public void HandleCrusadeStart(NetReader reader)
        {
            CrusadeStartPacket packet = CrusadeStartPacket.Deserialize(reader);
            if (!_session.IsClient || packet.DungeonFloor != 1) return;
            if (!AtOrigin(packet.SourceScene, packet.SourceLocation))
            {
                _log.Warn($"[Doors] Gate origin mismatch: expected {packet.SourceScene}/{packet.SourceLocation}, here {SceneManager.GetActiveScene().name}/{PlayerFarming.Location}.");
                return;
            }
            if (MMTransition.IsPlaying)
            {
                _queuedStart = (packet, Time.unscaledTime + 8f);
                return;
            }
            ExecuteStart(packet);
        }

        private void ExecuteStart(CrusadeStartPacket packet)
        {
            if (packet.ProposalId == 0 && packet.GateKind == 0)
            {
                if (packet.Location != (int)FollowerLocation.Dungeon1_1 || packet.SceneName != "Dungeon1") return;
                PrepareSeed((FollowerLocation)packet.Location, packet.DungeonFloor, packet.Seed);
                ApplyHostRun(packet);
                StartTestTransition(packet.SceneName);
                return;
            }
            PendingCrusadeProposal proposal = _expectedStart;
            if (proposal == null || proposal.ProposalId != packet.ProposalId || proposal.ProposerPlayerId != packet.ProposerPlayerId ||
                proposal.Location != packet.Location || proposal.SceneName != packet.SceneName || proposal.GateKind != packet.GateKind ||
                proposal.SourceLocation != packet.SourceLocation || proposal.SourceScene != packet.SourceScene || Time.unscaledTime >= proposal.ExpiresAtSeconds ||
                !Doors.TryFindGate(packet.GateKind, packet.Location, packet.SceneName, out NativeGate gate)) return;
            _expectedStart = null;
            PrepareSeed((FollowerLocation)packet.Location, packet.DungeonFloor, packet.Seed);
            _applyingStart = packet;
            try
            {
                if (!ReplayGate(gate))
                {
                    _pendingSeed = null;
                    _log.Warn($"[Doors] Client could not replay native gate {packet.SceneName}/{packet.Location}.");
                }
            }
            finally { _applyingStart = null; }
        }

        internal bool ReplaceClientGateFloor(FollowerLocation location)
        {
            if (!_applyingStart.HasValue || (int)location != _applyingStart.Value.Location) return false;
            ApplyHostRun(_applyingStart.Value);
            return true;
        }

        private static void ApplyHostRun(CrusadeStartPacket packet)
        {
            GameManager.NewRun(string.Empty, InDungeon: false, (FollowerLocation)packet.Location);
            GameManager.CurrentDungeonFloor = packet.DungeonFloor;
            GameManager.CurrentDungeonLayer = packet.DungeonLayer;
            GameManager.DungeonUseAllLayers = packet.UseAllLayers;
            DataManager.Instance.DungeonBossFight = packet.BossFight;
        }

        public void ClientHandleCrusadeDropInInfo(NetReader reader)
        {
            if (!_session.IsClient) return;
            FollowerLocation location = (FollowerLocation)reader.ReadInt32();
            string sceneName = reader.ReadString();
            int seed = reader.ReadInt32();
            int layer = reader.ReadInt32();
            bool useAllLayers = reader.ReadBool();
            bool bossFight = reader.ReadBool();
            int x = reader.ReadInt32();
            int y = reader.ReadInt32();
            int floor = reader.ReadInt32();
            RoomLayout.ReadHistory(reader);
            _dropInMap = RunMap.Read(reader);
            _dropInSeed = reader.ReadInt32();
            FloorPlan.Clear();
            FloorPlan.Receive(reader.ReadBytes());
            _dropInRoom = new RoomPosition((int)location, seed, layer, floor, x, y);
            PrepareSeed(location, floor, seed);
            GameManager.CurrentDungeonFloor = floor;
            GameManager.InitialDungeonEnter = floor <= 1;
            GameManager.CurrentDungeonLayer = layer;
            GameManager.DungeonUseAllLayers = useAllLayers;
            if (DataManager.Instance != null) DataManager.Instance.DungeonBossFight = bossFight;
            _log.Info($"[Doors] Drop-in configured: {sceneName}, seed={seed}, layer={layer}, floor={floor}, room=({x},{y}).");
        }

        private void UpdateDropIn()
        {
            BiomeGenerator biome = BiomeGenerator.Instance;
            if (!(_dropInRoom is RoomPosition target) || MMTransition.IsPlaying || biome == null || biome.CurrentRoom == null ||
                (int)biome.DungeonLocation != target.Location || biome.Seed != target.Seed || GameManager.CurrentDungeonFloor != target.Floor ||
                GameManager.CurrentDungeonLayer != target.Layer || PlayerFarming.AnyPlayerGotoAndStopping()) return;
            _dropInRoom = null;
            biome.Seed = _dropInSeed;
            if ((biome.CurrentX != target.X || biome.CurrentY != target.Y) && BiomeRoom.GetRoom(target.X, target.Y) != null)
            {
                _log.Info($"[Doors] Drop-in moving to host room ({target.X},{target.Y}).");
                BiomeGenerator.ChangeRoom(target.X, target.Y);
            }
        }

        private static readonly AccessTools.FieldRef<BiomeGenerator, int> PreviousX = AccessTools.FieldRefAccess<BiomeGenerator, int>("PrevCurrentX");
        private static readonly AccessTools.FieldRef<BiomeGenerator, int> PreviousY = AccessTools.FieldRefAccess<BiomeGenerator, int>("PrevCurrentY");

        // The run began long ago for someone who joins it now. The native arrival scene would wait for the host's avatar
        // to walk in, which leaves this room before it gets there. Stand at the entrance instead, as from a neighbouring room.
        internal bool BeforeArrival(BiomeGenerator biome)
        {
            if (!_dropInRoom.HasValue || !biome.FirstArrival) return false;
            RoomLayout.MarkExplored();
            biome.FirstArrival = false;
            Door entrance = Door.GetEntranceDoor();
            if (entrance == null) return true;
            Door.Direction side = entrance.direction;
            PreviousX(biome) = biome.CurrentX + (side == Door.Direction.East ? 1 : side == Door.Direction.West ? -1 : 0);
            PreviousY(biome) = biome.CurrentY + (side == Door.Direction.North ? 1 : side == Door.Direction.South ? -1 : 0);
            return true;
        }

        // What else the native arrival does.
        internal void AfterArrival(BiomeGenerator biome)
        {
            biome.DoSpawnDemons();
            // The arrival ends with hearts, weapons and map sliding in. Without it they stay outside of the screen.
            HUD_Manager.Instance.Show(0, Force: true);
            Door entrance = Door.GetEntranceDoor();
            if (entrance == null) return;
            MMRoomGeneration.GenerateRoom.Instance.LockEntranceBehindPlayer = true;
            entrance.RoomLockController.gameObject.SetActive(true);
            entrance.RoomLockController.DoorUp();
            entrance.VisitedIcon.SetActive(false);
            entrance.PlayerFinishedEnteringDoor();
        }

        private void PrepareSeed(FollowerLocation location, int floor, int seed)
        {
            _seedLocation = location;
            _seedFloor = floor;
            _pendingSeed = seed;
        }

        private static int NextSeed(int seed) => unchecked(seed * 1664525 + 1013904223);

        internal void PrepareRegenerationSeed(BiomeGenerator biome)
        {
            if (Coordinating && biome.CurrentRoom != null)
                PrepareSeed(biome.DungeonLocation, GameManager.CurrentDungeonFloor, NextSeed(biome.Seed));
        }

        internal void BeforeGeneration(BiomeGenerator biome)
        {
            ApplyPendingSeed(biome, consume: true);
            FloorSeed = biome.Seed;
            if (_dropInMap == null || Map.MapManager.Instance == null) return;
            RunMap.Install(_dropInMap, biome, floor: true);
            _dropInMap = null;
        }

        internal bool ApplyPendingSeed(BiomeGenerator biome, bool consume)
        {
            if (_pendingSeed.HasValue && biome.DungeonLocation == _seedLocation)
            {
                if (_dropInRoom.HasValue)
                {
                    GameManager.CurrentDungeonFloor = _seedFloor;
                    GameManager.InitialDungeonEnter = _seedFloor <= 1;
                }
                if (GameManager.CurrentDungeonFloor == _seedFloor)
                {
                    biome.Seed = _pendingSeed.Value;
                    if (consume)
                    {
                        _pendingSeed = null;
                        _log.Info($"[Doors] Generating {biome.DungeonLocation} floor {_seedFloor} from synchronized seed {biome.Seed}.");
                    }
                    DataManager.Instance.AddNewDungeonSeed(biome.Seed);
                    return true;
                }
            }
            // The adventure map can ask for a new random seed while the current biome is still active.
            if (consume || !Coordinating || biome.CurrentRoom == null) return false;
            biome.Seed = NextSeed(biome.Seed);
            DataManager.Instance.AddNewDungeonSeed(biome.Seed);
            return true;
        }

        internal bool InterceptRoomExit(Door door, Collider2D collision)
        {
            if (!collision || Doors.IsAuthorizedExit(door)) return true;
            PlayerFarming player = collision.GetComponent<PlayerFarming>();
            if (player == null) return true;
            if (Plugin.Runtime.RemotePlayers.IsRemotePlayer(player)) return false;
            if (!Coordinating || BiomeGenerator.Instance == null) return true;
            if (NativeRoomExit.IsAvailable(door, player) && Doors.TryGetVisit(out RoomVisit visit) && Doors.TryDescribeExit(door, out RoomExit exit))
                SetLocalReady(visit, exit, player.transform.position);
            return false;
        }

        /// <summary>This player does not want to go where the partner is waiting. Nobody goes.</summary>
        public void DeclineRoom()
        {
            RoomWaitPacket wait = ActiveRoomWait;
            if (wait.Active && Doors.TryGetVisit(out RoomVisit visit) && wait.Visit.Matches(visit)) SendRoomReady(visit, wait.Exit, false);
        }

        private void SetLocalReady(RoomVisit visit, RoomExit exit, Vector3 touch)
        {
            if (MMTransition.IsPlaying || (_session.IsHost && !Doors.PartnerAttached(visit))) return;
            _exitVisit = visit;
            _localExit = exit;
            _localExitPosition = touch;
            SendRoomReady(visit, exit, true);
        }

        public void CancelLocalRoomReady()
        {
            if (_exitVisit.Sequence <= 0) return;
            RoomVisit visit = _exitVisit;
            RoomExit exit = _localExit;
            _exitVisit = default;
            _localExitPosition = null;
            SendRoomReady(visit, exit, false);
        }

        private void CancelIfWalkedAway()
        {
            if (!(_localExitPosition is Vector3 touched)) return;
            PlayerFarming player = LocalPlayer;
            if (player == null || (player.transform.position - touched).sqrMagnitude > WalkedAway * WalkedAway) CancelLocalRoomReady();
        }

        private void SendRoomReady(RoomVisit visit, RoomExit exit, bool ready)
        {
            if (_session.IsHost) HostProcessReady(_session.LocalPlayerId, _session.LocalPlayerName, visit, exit, ready);
            else _send(CombatPacketBuilder.BuildRoomTransitionReady(visit, exit, ready), DeliveryMode.ReliableOrdered);
        }

        public void HostHandleRoomReady(NetReader reader)
        {
            if (!_session.IsHost) return;
            CancelIfWalkedAway();
            RoomVisit visit = RoomVisit.ReadFrom(reader);
            RoomExit exit = RoomExit.ReadFrom(reader);
            bool ready = reader.ReadBool();
            RemotePlayerInfo partner = _session.GetPrimaryRemote();
            if (partner != null) HostProcessReady(partner.PlayerId, partner.Name, visit, exit, ready);
        }

        private void HostProcessReady(byte player, string name, RoomVisit visit, RoomExit exit, bool ready)
        {
            if (!Doors.TryGetVisit(out RoomVisit current) || !visit.Matches(current) || !Doors.PartnerAttached(visit) || MMTransition.IsPlaying ||
                (ready && !Doors.TryFindExit(exit, requireOpen: true, out _)))
            {
                _log.Info($"[Doors] Ignored unavailable or stale exit request: visit={visit.Sequence}, direction={exit.Direction}, ready={ready}.");
                return;
            }
            DropStaleReadiness(visit);
            if (Coordinator.RoomWaitActive && !_pendingExit.Matches(exit))
            {
                if (!ready) return;
                Coordinator.ClearRoomTransition();
            }
            _pendingExit = exit;
            RoomTransitionOutcome outcome = Coordinator.SetPlayerReadyForRoom(player, name, exit.TargetX, exit.TargetY, ready, 2);
            if (outcome == RoomTransitionOutcome.CommitNow) HostCommit(visit, exit);
            else if (outcome == RoomTransitionOutcome.Cancelled) StopWait(visit, exit, player);
            else if (outcome == RoomTransitionOutcome.Waiting)
                BroadcastWait(visit, exit, true, Coordinator.RoomInitiatorId, Coordinator.RoomInitiatorName);
        }

        private void DropStaleReadiness(RoomVisit visit)
        {
            if (ActiveRoomWait.Active && !ActiveRoomWait.Visit.Matches(visit))
            {
                Coordinator.ClearRoomTransition();
                ActiveRoomWait = default;
            }
            if (_exitVisit.Sequence > 0 && !_exitVisit.Matches(visit))
            {
                _exitVisit = default;
                _localExitPosition = null;
            }
        }

        private void ClearRoomWait()
        {
            Coordinator.ClearRoomTransition();
            ActiveRoomWait = default;
            _exitVisit = default;
            _localExitPosition = null;
        }

        private void StopWait(RoomVisit visit, RoomExit exit, byte by)
        {
            ExplainStop(by);
            ClearRoomWait();
            BroadcastWait(visit, exit, false, by, string.Empty);
        }

        // Runs before the wait is forgotten.
        private void ExplainStop(byte by)
        {
            if (!ActiveRoomWait.Active || by == _session.LocalPlayerId) return;
            _showToast?.Invoke(by == ActiveRoomWait.PlayerId ? "Your partner left the door." : "Your partner does not want to go.");
        }

        private void BroadcastWait(RoomVisit visit, RoomExit exit, bool active, byte player, string initiator)
        {
            _lastWaitBroadcast = Time.unscaledTime;
            RoomWaitPacket packet = new RoomWaitPacket
            {
                Visit = visit, Exit = exit, Active = active, PlayerId = player, InitiatorName = initiator
            };
            ActiveRoomWait = packet;
            _send(packet.Serialize(), DeliveryMode.ReliableOrdered);
        }

        private bool ActivateExit(RoomVisit visit, RoomExit exit)
        {
            if (!Doors.ActivateExit(visit, exit)) return false;
            ClearRoomWait();
            return true;
        }

        private void HostCommit(RoomVisit visit, RoomExit exit)
        {
            if (!ActivateExit(visit, exit))
            {
                StopWait(visit, exit, _session.LocalPlayerId);
                return;
            }
            _send(CombatPacketBuilder.BuildRoomTransitionCommit(visit, exit), DeliveryMode.ReliableOrdered);
        }

        public void ClientHandleRoomWait(NetReader reader)
        {
            RoomWaitPacket wait = RoomWaitPacket.Deserialize(reader);
            if (!_session.IsClient) return;
            if (!Doors.TryGetVisit(out RoomVisit visit) || !visit.Matches(wait.Visit))
            {
                if (wait.Active && _lastWaitBroadcast + 5f < Time.unscaledTime)
                {
                    _lastWaitBroadcast = Time.unscaledTime;
                    _log.Warn($"[Doors] The partner is leaving visit {wait.Visit.Sequence}, not known here. {Doors.Describe()}");
                }
                return;
            }
            if (!wait.Active) ExplainStop(wait.PlayerId);
            ActiveRoomWait = wait;
            if (!wait.Active && _exitVisit.Matches(visit) && _localExit.Matches(wait.Exit))
            {
                _exitVisit = default;
                _localExitPosition = null;
            }
        }

        public void ClientHandleRoomCommit(NetReader reader)
        {
            RoomVisit scope = RoomVisit.ReadFrom(reader);
            RoomExit exit = RoomExit.ReadFrom(reader);
            if (!_session.IsClient) return;
            if (!Doors.TryGetVisit(out RoomVisit visit) || !scope.Matches(visit) || !Doors.TryFindExit(exit, requireOpen: false, out _))
            {
                _log.Warn($"[Doors] Cannot follow through door {exit.Direction} of visit {scope.Sequence} yet. {Doors.Describe()}");
                return;
            }
            if (!ActivateExit(scope, exit)) _clientCommit = (scope, exit, Time.unscaledTime + 4f);
        }
    }
}
