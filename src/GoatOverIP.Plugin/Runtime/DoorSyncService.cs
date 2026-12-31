using System;
using System.Collections.Generic;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using HarmonyLib;
using MMBiomeGeneration;
using MMTools;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GoatOverIP.Plugin.Runtime
{
    public sealed class DoorSyncService
    {
        private readonly MultiplayerRuntime _runtime;
        private readonly Action<byte[], DeliveryMode> _send;
        private readonly FileLogger _log;
        private SessionState Session => _runtime.Session;
        internal bool IsCoordinating => Session.IsActive && Session.Phase == ConnectionPhase.InGame && (Session.IsClient || Session.HasRemotePlayers);

        private readonly List<NativeGate> _gates = new List<NativeGate>();
        private readonly Dictionary<(byte Kind, int Location, string Target), (bool Unlocked, bool Blocking, bool Open)> _remoteGates =
            new Dictionary<(byte, int, string), (bool, bool, bool)>();
        private bool _refreshGates = true;
        private bool _sendGates = true;
        private bool _requestSnapshot = true;
        private int _gateSceneHandle = -1;

        private long _nextVisit;
        private long _lastAttachedVisit;
        private RoomVisit _visit;
        private RoomVisit _partnerVisit;
        private long _acknowledgedVisit;
        private RoomDoorState? _received;
        private RoomDoorState _state;
        private bool _roomLoading;
        private bool _resendRoom;
        private bool _applyingCompletion;
        private Door _authorizedExit;
        private Door _committedDoor;

        public DoorSyncService(MultiplayerRuntime runtime, Action<byte[], DeliveryMode> send, FileLogger log)
        {
            _runtime = runtime;
            _send = send;
            _log = log;
        }

        public void Reset()
        {
            _gates.Clear();
            _remoteGates.Clear();
            _gateSceneHandle = -1;
            _refreshGates = _sendGates = _requestSnapshot = true;
            _received = null;
            _roomLoading = false;
            _resendRoom = false;
            _lastAttachedVisit = 0;
            _acknowledgedVisit = 0;
            ClearRoom();
        }

        private void ClearRoom()
        {
            _visit = _partnerVisit = default;
            _committedDoor = null;
            _state = default;
        }

        internal void BeginRoomLoad()
        {
            _roomLoading = true;
            ClearRoom();
        }

        internal void EndRoomLoad() => _roomLoading = false;

        public void Resync()
        {
            if (!Session.IsHost) return;
            _sendGates = _resendRoom = true;
        }

        internal void GateChanged()
        {
            _sendGates = _refreshGates = true;
        }

        private void RefreshGates()
        {
            int scene = SceneManager.GetActiveScene().handle;
            if (!_refreshGates && scene == _gateSceneHandle) return;
            _refreshGates = false;
            _gateSceneHandle = scene;
            _gates.Clear();
            foreach (Interaction_BaseDungeonDoor gate in UnityEngine.Object.FindObjectsOfType<Interaction_BaseDungeonDoor>())
                if (gate.gameObject.scene.handle == scene && gate.isActiveAndEnabled) _gates.Add(new NativeGate(gate));
            foreach (Inteaction_DoorRoomDoor gate in UnityEngine.Object.FindObjectsOfType<Inteaction_DoorRoomDoor>())
                if (gate.gameObject.scene.handle == scene && gate.isActiveAndEnabled) _gates.Add(new NativeGate(gate));
        }

        internal bool TryFindGate(byte kind, int location, string scene, out NativeGate gate)
        {
            RefreshGates();
            foreach (NativeGate candidate in _gates)
            {
                if (candidate.Instance != null && candidate.Instance.isActiveAndEnabled && candidate.Kind == kind &&
                    (int)candidate.Location == location && candidate.TargetScene == scene)
                {
                    gate = candidate;
                    return true;
                }
            }
            gate = default;
            return false;
        }

        private void SendGates()
        {
            RefreshGates();
            if (DataManager.Instance == null) return;
            _sendGates = false;
            foreach (NativeGate gate in _gates)
            {
                if (gate.Instance == null || !gate.Instance.isActiveAndEnabled) continue;
                NetWriter writer = new NetWriter(PacketType.DoorSync, 72);
                writer.WriteByte((byte)DoorSyncKind.GateState);
                writer.WriteString(SceneManager.GetActiveScene().name);
                writer.WriteInt32((int)PlayerFarming.Location);
                writer.WriteByte(gate.Kind);
                writer.WriteInt32((int)gate.Location);
                writer.WriteString(gate.TargetScene);
                writer.WriteBool(DataManager.Instance.UnlockedDungeonDoor.Contains(gate.Location));
                writer.WriteBool(gate.Blocking);
                writer.WriteBool(gate.Open);
                _send(writer.ToArray(), DeliveryMode.ReliableOrdered);
            }
        }

        private void HandleGate(NetReader reader)
        {
            string sourceScene = reader.ReadString();
            int sourceLocation = reader.ReadInt32();
            byte kind = reader.ReadByte();
            int location = reader.ReadInt32();
            string targetScene = reader.ReadString();
            bool unlocked = reader.ReadBool();
            bool blocking = reader.ReadBool();
            bool open = reader.ReadBool();
            if (DataManager.Instance == null || SceneManager.GetActiveScene().name != sourceScene || (int)PlayerFarming.Location != sourceLocation) return;

            _remoteGates[(kind, location, targetScene)] = (unlocked, blocking, open);
            if (TryFindGate(kind, location, targetScene, out NativeGate gate)) gate.Apply(unlocked, blocking, open);
            _log.Info($"[Doors] Gate {targetScene}/{location}: unlocked={unlocked} blocked={blocking} trigger={open}.");
        }

        private bool TryGetRoom(out BiomeGenerator biome, out RoomPosition position)
        {
            biome = BiomeGenerator.Instance;
            position = default;
            if (_roomLoading || biome == null || biome.CurrentRoom == null || biome.CurrentRoom.generateRoom == null ||
                !biome.CurrentRoom.generateRoom.GeneratedDecorations || biome.gameObject.scene != SceneManager.GetActiveScene()) return false;
            BiomeRoom room = biome.CurrentRoom;
            if (room.x != biome.CurrentX || room.y != biome.CurrentY) return false;
            position = new RoomPosition((int)biome.DungeonLocation, biome.Seed, GameManager.CurrentDungeonLayer,
                GameManager.CurrentDungeonFloor, room.x, room.y);
            return true;
        }

        internal bool TryGetVisit(out RoomVisit visit)
        {
            visit = _visit;
            return visit.Sequence > 0 && !NativeRoomExit.IsUsed(_committedDoor) && TryGetRoom(out _, out RoomPosition position) && visit.Position.Matches(position);
        }

        /// <summary>Guest: standing in the room the host is in, and not only on the way there.</summary>
        internal bool IsSettled => TryGetVisit(out RoomVisit visit) && _acknowledgedVisit == visit.Sequence;

        internal bool PartnerAttached(RoomVisit visit) => _partnerVisit.Matches(visit);

        internal bool TryDescribeExit(Door door, out RoomExit exit)
        {
            exit = default;
            return TryGetRoom(out BiomeGenerator biome, out _) && NativeRoomExit.TryDescribe(door, biome, requireOpen: true, out exit);
        }

        internal bool TryFindExit(RoomExit requested, bool requireOpen, out Door door)
        {
            door = null;
            if (requested.Direction > 3 || !TryGetRoom(out BiomeGenerator biome, out _)) return false;
            foreach (Door candidate in Door.Doors)
            {
                if (candidate != null && (byte)candidate.direction == requested.Direction &&
                    NativeRoomExit.TryDescribe(candidate, biome, requireOpen, out RoomExit actual) && requested.Matches(actual))
                {
                    door = candidate;
                    return true;
                }
            }
            return false;
        }

        internal bool IsAuthorizedExit(Door door) => _authorizedExit == door;

        internal bool ActivateExit(RoomVisit visit, RoomExit exit)
        {
            if (!TryGetVisit(out RoomVisit current) || !visit.Matches(current) ||
                !TryFindExit(exit, requireOpen: Session.IsHost, out Door door)) return false;
            PlayerFarming player = _runtime.RemotePlayers.LocalPlayer ?? PlayerFarming.Instance;
            _authorizedExit = door;
            try
            {
                if (!NativeRoomExit.Activate(door, player)) return false;
            }
            finally
            {
                _authorizedExit = null;
            }
            if (_visit.Matches(visit)) _committedDoor = door;
            _log.Info($"[Doors] Native exit activated: visit={visit.Sequence} ({visit.Position.X},{visit.Position.Y}) -> ({exit.TargetX},{exit.TargetY}), direction={exit.Direction}, connection={exit.Connection}.");
            return true;
        }

        internal bool ShouldRunNativeCompletion(BiomeRoom room) => !IsCoordinating || Session.IsHost || room == null || _applyingCompletion;

        internal void HostCompleted(BiomeRoom completedRoom, bool wasCombatRoom, bool doorsDown)
        {
            if (!IsCoordinating || !Session.IsHost || completedRoom == null || !completedRoom.Completed ||
                !TryGetRoom(out BiomeGenerator biome, out RoomPosition position) || biome.CurrentRoom != completedRoom ||
                !_visit.Position.Matches(position) || _visit.Sequence <= 0 || _state.RoomCompleted) return;

            RoomDoorState state = CaptureRoom(completedRoom);
            // A completion during entry is carried by the baseline; no effects are invented for a late joiner.
            state.HasCompletionEvent = PartnerAttached(_visit);
            state.WasCombatRoom = wasCombatRoom;
            state.DoorsDown = doorsDown;
            SendRoomState(state);
            _log.Info($"[Doors] Native completion visit={_visit.Sequence}, combat={wasCombatRoom}, doorsDown={doorsDown}, replay={state.HasCompletionEvent}.");
        }

        private RoomDoorState CaptureRoom(BiomeRoom room)
        {
            RoomDoorState state = new RoomDoorState
            {
                Visit = _visit,
                DoorsOpen = RoomLockController.DoorsOpen,
                RoomCompleted = room.Completed,
                PreventWeaponSpawn = CoopManager.PreventWeaponSpawn
            };
            foreach (Door door in Door.Doors)
            {
                if (door == null || !door.isActiveAndEnabled || door.gameObject.scene != SceneManager.GetActiveScene()) continue;
                RoomLockController locked = door.RoomLockController;
                if (locked == null) continue;
                byte bit = (byte)(1 << (int)door.direction);
                if (locked.isActiveAndEnabled) state.Active |= bit;
                if (locked.Open) state.Open |= bit;
                if (locked.ForcedLocked) state.Forced |= bit;
                if (locked.Completed) state.Completed |= bit;
            }
            return state;
        }

        private void SendRoomState(RoomDoorState state)
        {
            if (!_state.Visit.Matches(state.Visit) || _state.Active != state.Active || _state.Open != state.Open || _state.Forced != state.Forced)
                _log.Info($"[Doors] Native locks visit={state.Visit.Sequence}: active=0x{state.Active:X}, open=0x{state.Open:X}, forced=0x{state.Forced:X}.");
            _state = state;
            _send(state.Serialize(), DeliveryMode.ReliableOrdered);
        }

        private void ApplyRoomState(BiomeRoom room, RoomDoorState state)
        {
            bool attach = !_visit.Matches(state.Visit);
            if (attach)
            {
                _lastAttachedVisit = state.Visit.Sequence;
                _visit = state.Visit;
                _log.Info($"[Doors] Attached host visit={_visit.Sequence} ({room.x},{room.y}) floor={_visit.Position.Floor} seed={_visit.Position.Seed}.");
            }
            if (!attach && state.ShouldReplayCompletion(_visit, _state))
            {
                _applyingCompletion = true;
                try { RoomLockController.RoomCompleted(state.WasCombatRoom, state.DoorsDown); }
                finally { _applyingCompletion = false; }
                _clearedHere.Add(room);
                _log.Info($"[Doors] Replayed native completion visit={_visit.Sequence}, combat={state.WasCombatRoom}, doorsDown={state.DoorsDown}.");
            }
            else if (state.RoomCompleted && _clearedHere.Add(room)) QuietRoom();
            _state = state;
            room.Completed = state.RoomCompleted;
            foreach (Door door in Door.Doors)
            {
                if (door == null || !door.isActiveAndEnabled || door.gameObject.scene != SceneManager.GetActiveScene()) continue;
                RoomLockController locked = door.RoomLockController;
                if (locked == null) continue;
                int bit = 1 << (int)door.direction;
                bool active = (state.Active & bit) != 0;
                bool open = (state.Open & bit) != 0;
                bool forced = (state.Forced & bit) != 0;
                locked.Completed = (state.Completed & bit) != 0;
                if (locked.gameObject.activeSelf != active) locked.gameObject.SetActive(active);
                if (active && (locked.Open != open || locked.BlockingCollider.activeSelf == open))
                {
                    if (open)
                    {
                        locked.ForcedLocked = false;
                        locked.DoorDown(forced: true);
                    }
                    else locked.DoorUp();
                }
                locked.Open = open;
                locked.ForcedLocked = forced;
            }
            RoomLockController.DoorsOpen = state.DoorsOpen;
            CoopManager.PreventWeaponSpawn = state.PreventWeaponSpawn;
        }

        // Rooms whose end this machine has seen or caught up with.
        private readonly HashSet<BiomeRoom> _clearedHere = new HashSet<BiomeRoom>();

        // Traps switch themselves off when their room is announced as cleared, and the golden head that drops on players leaves when the
        // chest appears. Somebody who joins later has missed both. Only they are told: objectives, relics and rewards belong to the
        // players who were there.
        private void QuietRoom()
        {
            int told = Tell(typeof(RoomLockController), nameof(RoomLockController.OnRoomCleared)) +
                Tell(typeof(Interaction_Chest), nameof(Interaction_Chest.OnChestRevealed));
            _log.Info($"[Doors] The room was cleared before this player came; {told} traps switched off.");
        }

        private static bool IsTrap(string kind) => kind.StartsWith("Trap", StringComparison.Ordinal) || kind.StartsWith("Hazard", StringComparison.Ordinal) ||
            kind == nameof(FleshRockChild) || kind == nameof(EnemyDropper);

        private int Tell(Type owner, string news)
        {
            int told = 0;
            if (!(AccessTools.Field(owner, news).GetValue(null) is Delegate listeners)) return 0;
            foreach (Delegate listener in listeners.GetInvocationList())
            {
                if (!(listener.Target is MonoBehaviour item) || item == null || !item.isActiveAndEnabled || !IsTrap(item.GetType().Name)) continue;
                try { listener.DynamicInvoke(); }
                catch (Exception e) { _log.Warn($"[Doors] {item.GetType().Name} did not switch off: {e.InnerException?.Message ?? e.Message}"); }
                told++;
            }
            return told;
        }

        private void AcknowledgeRoom()
        {
            if (MMTransition.IsPlaying || !TryGetVisit(out RoomVisit visit) || _acknowledgedVisit == visit.Sequence) return;
            _acknowledgedVisit = visit.Sequence;
            NetWriter writer = new NetWriter(PacketType.DoorSync, 40);
            writer.WriteByte((byte)DoorSyncKind.RoomAttached);
            visit.WriteTo(writer);
            _send(writer.ToArray(), DeliveryMode.ReliableOrdered);
        }

        public void Tick()
        {
            if (!IsCoordinating) return;
            if (Session.IsHost && _sendGates && !MMTransition.IsPlaying) SendGates();
            if (Session.IsClient && _sendGates)
            {
                _sendGates = false;
                if (DataManager.Instance != null)
                {
                    foreach (var gateState in _remoteGates)
                    {
                        var key = gateState.Key;
                        var state = gateState.Value;
                        if (TryFindGate(key.Kind, key.Location, key.Target, out NativeGate gate))
                            gate.Apply(state.Unlocked, state.Blocking, state.Open);
                    }
                }
            }
            if (Session.IsClient && _requestSnapshot && !MMTransition.IsPlaying && PlayerFarming.Instance != null)
            {
                _requestSnapshot = false;
                NetWriter writer = new NetWriter(PacketType.DoorSync, 2);
                writer.WriteByte((byte)DoorSyncKind.RequestSnapshot);
                _send(writer.ToArray(), DeliveryMode.ReliableOrdered);
            }
            if (Session.IsClient) FollowHost();
            if (!TryGetRoom(out BiomeGenerator biome, out RoomPosition position)) return;
            if (Session.IsHost)
            {
                if (!_visit.Position.Matches(position) || _visit.Sequence <= 0)
                {
                    if (MMTransition.IsPlaying) return;
                    ClearRoom();
                    _visit = new RoomVisit(++_nextVisit, position);
                    _log.Info($"[Doors] Host visit={_visit.Sequence} ({position.X},{position.Y}) floor={position.Floor} seed={position.Seed}.");
                }
                RoomDoorState state = CaptureRoom(biome.CurrentRoom);
                if (_resendRoom || !state.StateEquals(_state))
                {
                    _resendRoom = false;
                    SendRoomState(state);
                }
            }
            else if (_received is RoomDoorState received && received.Visit.Position.Matches(position) &&
                (_visit.Matches(received.Visit) || received.Visit.Sequence > _lastAttachedVisit))
            {
                ApplyRoomState(biome.CurrentRoom, received);
                AcknowledgeRoom();
            }
            CheckArrival(biome);
        }

        // Both normally leave through the same door at the same time. Whatever went wrong with that, nobody is left behind.
        private const float FollowAfter = 3f;
        private float _behindSince = -1f;

        private void FollowHost()
        {
            BiomeGenerator biome = BiomeGenerator.Instance;
            RoomPosition host = _received?.Visit.Position ?? default;
            bool behind = _received?.Visit.Sequence > _lastAttachedVisit && !MMTransition.IsPlaying && biome != null && biome.CurrentRoom != null &&
                (int)biome.DungeonLocation == host.Location && GameManager.CurrentDungeonFloor == host.Floor && biome.Seed == host.Seed &&
                (biome.CurrentX != host.X || biome.CurrentY != host.Y) && BiomeRoom.GetRoom(host.X, host.Y) != null;
            if (!behind)
            {
                _behindSince = -1f;
                return;
            }
            if (_behindSince < 0f) _behindSince = Time.unscaledTime;
            if (Time.unscaledTime - _behindSince < FollowAfter) return;
            _behindSince = -1f;
            _log.Warn($"[Doors] Following the host from ({biome.CurrentX},{biome.CurrentY}) to ({host.X},{host.Y}). {Describe()}");
            BiomeGenerator.ChangeRoom(host.X, host.Y);
        }

        // Walking in is native and depends on paths. Whoever ends it behind a wall is set down beside the other player.
        private BiomeRoom _arrived;
        private float _arrivedAt;

        private void CheckArrival(BiomeGenerator biome)
        {
            PlayerFarming local = _runtime.RemotePlayers.LocalPlayer, partner = _runtime.RemotePlayers.RemotePlayer;
            if (MMTransition.IsPlaying || local == null || partner == null) return;
            if (_arrived != biome.CurrentRoom)
            {
                _arrived = biome.CurrentRoom;
                _arrivedAt = Time.unscaledTime;
            }
            if (_arrivedAt < 0f || local.GoToAndStopping || partner.GoToAndStopping || _runtime.NativeSequencePlaying) return;
            // The native walk of the second player starts a moment later than the first one's.
            if (Time.unscaledTime - _arrivedAt < 1f) return;
            _arrivedAt = -1f;
            Vector3 at = local.transform.position;
            if (IsInside(at) || !IsInside(partner.transform.position) || !partner.gameObject.activeInHierarchy) return;
            local.transform.position = partner.transform.position;
            _log.Warn($"[Doors] Arrived behind a wall at {at:F1}; moved to the partner at {partner.transform.position:F1}.");
        }

        private static bool IsInside(Vector3 at)
        {
            if (BiomeGenerator.PointWithinIsland(at, out _, checkForObstacles: false)) return true;
            // Doorways lie outside of the floor itself.
            foreach (Door door in Door.Doors)
                if (door != null && door.isActiveAndEnabled && Vector3.Distance(door.PlayerPosition.position, at) < 2.5f) return true;
            return false;
        }

        // Why an exit could not be used, for the log.
        internal string Describe()
        {
            bool room = TryGetRoom(out BiomeGenerator biome, out RoomPosition at);
            string doors = string.Empty;
            foreach (Door door in Door.Doors)
                if (door != null) doors += $" {door.direction}/{door.ConnectionType}/active={door.isActiveAndEnabled}/used={NativeRoomExit.IsUsed(door)}/open={door.RoomLockController?.Open}";
            return $"loading={_roomLoading} ready={room} attached={_visit.Sequence}:({_visit.Position.X},{_visit.Position.Y})/s{_visit.Position.Seed}/l{_visit.Position.Layer}/f{_visit.Position.Floor} " +
                $"here=({at.X},{at.Y})/s{at.Seed}/l{at.Layer}/f{at.Floor} committed={(_committedDoor != null ? _committedDoor.direction.ToString() : "none")} doors:{doors}";
        }

        public void Handle(NetReader reader)
        {
            if (!IsCoordinating) return;
            switch ((DoorSyncKind)reader.ReadByte())
            {
                case DoorSyncKind.RequestSnapshot when Session.IsHost:
                    Resync();
                    break;
                case DoorSyncKind.RoomAttached when Session.IsHost:
                    RoomVisit attached = RoomVisit.ReadFrom(reader);
                    if (TryGetVisit(out RoomVisit current) && attached.Matches(current))
                    {
                        _partnerVisit = attached;
                        _log.Info($"[Doors] Partner ready in room visit={attached.Sequence}.");
                    }
                    break;
                case DoorSyncKind.GateState when Session.IsClient:
                    HandleGate(reader);
                    break;
                case DoorSyncKind.RoomState when Session.IsClient:
                    RoomDoorState state = RoomDoorState.ReadFrom(reader);
                    if (state.Visit.Sequence <= 0 || state.Visit.Sequence < _lastAttachedVisit ||
                        (_received.HasValue && state.Visit.Sequence < _received.Value.Visit.Sequence)) return;
                    _received = state;
                    // Process live completion before a following lock snapshot/commit from the same ordered delivery batch.
                    if (TryGetRoom(out BiomeGenerator biome, out RoomPosition position) && state.Visit.Position.Matches(position) &&
                        (_visit.Matches(state.Visit) || state.Visit.Sequence > _lastAttachedVisit)) ApplyRoomState(biome.CurrentRoom, state);
                    break;
            }
        }
    }
}
