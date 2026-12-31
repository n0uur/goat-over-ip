using System;
using System.Collections.Generic;
using System.Reflection;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using GoatOverIP.Core.Sync;
using Data.Serialization;
using HarmonyLib;
using Lamb.UI;
using MessagePack;
using MMTools;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // Which structures exist and where they stand. The host decides; CultStateSyncService replicates what is inside
    // the records of structures both machines know.
    //
    // Every native way of creating or removing a structure ends in StructureManager.AddStructure or RemoveStructure.
    // Callers fill in the record after adding it, so changes are noted there and sent at the end of the frame.
    // The other machine repeats them through the same native methods, with or without the location on screen.
    public sealed partial class StructureSyncService
    {
        // The game counts IDs up from 1. CultStateSyncService lets the client count from here.
        private const int ClientIdBase = 1000000000;
        private const float SlowInterval = 0.5f;

        // Locations whose records are part of the save. All others get a new empty list from the game on every call, except for the
        // resource rooms of a crusade (Dungeon_Logs1 and so on): those have a list, but both games fill it from the same dice and
        // empty it when leaving. Their trees, stones and bushes have different IDs on each machine and are found by their place.
        private static readonly HashSet<FollowerLocation> SavedLocations = new HashSet<FollowerLocation>
        {
            FollowerLocation.Base, FollowerLocation.Hub1, FollowerLocation.HubShore, FollowerLocation.Hub1_Main,
            FollowerLocation.Hub1_Berries, FollowerLocation.Hub1_Forest, FollowerLocation.Hub1_RatauInside,
            FollowerLocation.Hub1_RatauOutside, FollowerLocation.Hub1_Sozo, FollowerLocation.DLC_ShrineRoom, FollowerLocation.Hub1_Swamp
        };

        private static readonly HashSet<StructureBrain.TYPES> LooseTypes = FindLooseTypes();

        private static readonly AccessTools.FieldRef<StructuresData, List<PlacementRegion.TileGridTile>> GridOf =
            AccessTools.FieldRefAccess<StructuresData, List<PlacementRegion.TileGridTile>>("grid");
        private static readonly AccessTools.FieldRef<PlacementRegion, Structure> Moving =
            AccessTools.FieldRefAccess<PlacementRegion, Structure>("CurrentStructureToMove");
        private static readonly AccessTools.FieldRef<PlacementRegion, Structure> Upgrading =
            AccessTools.FieldRefAccess<PlacementRegion, Structure>("CurrentStructureToUpgrade");
        private static readonly AccessTools.FieldRef<PlacementRegion, int> Facing = AccessTools.FieldRefAccess<PlacementRegion, int>("direction");
        private static readonly MethodInfo MoveBuilding = AccessTools.Method(typeof(PlacementRegion), "MoveBuilding");

        private enum ChangeKind : byte { Add, Move, Remove }

        private sealed class Change
        {
            public ChangeKind Kind;
            public StructuresData Data;
            public StructureRecordFlags Flags;
            public StructureRemoval Removal;
        }

        private readonly MultiplayerRuntime _runtime;
        private readonly Action<byte[], DeliveryMode> _send;
        private readonly Action<int, byte[], DeliveryMode> _sendToPeer;
        private readonly FileLogger _log;

        private readonly List<Change> _changes = new List<Change>();
        private readonly StructureBook _book = new StructureBook();
        private readonly StructureClaims _claims = new StructureClaims();
        private readonly HeldChanges<Action> _held = new HeldChanges<Action>();
        private readonly Queue<Action> _backlog = new Queue<Action>();
        private readonly List<StructureBrain.TYPES> _refunds = new List<StructureBrain.TYPES>();
        private readonly HashSet<int> _placedLocations = new HashSet<int>();
        // Records of objects that are part of a scene, created by this machine.
        private readonly HashSet<int> _sceneRecords = new HashSet<int>();
        // Client: made by a story scene the host is running as well. The host's structures replace them.
        private readonly HashSet<int> _replayed = new HashSet<int>();
        // Client: built with materials that come back if the host refuses.
        private readonly HashSet<int> _paid = new HashSet<int>();
        // Host: upgrades begun by the client, whose build site must keep the old building's ID on the grid.
        private readonly HashSet<int> _upgrades = new HashSet<int>();
        // Host: buildings whose upgrade was refused. The client already took them down and says so in its next message.
        private readonly HashSet<int> _kept = new HashSet<int>();
        private readonly Dictionary<int, Vector3> _bodies = new Dictionary<int, Vector3>();

        private bool _ready;
        private int _applying, _placing;
        private StructuresData _adopting;
        private int _adoptId;
        private Vector3 _adoptOffset;
        private float _nextSlow;
        private int? _land;
        private FollowerLocation _loading = FollowerLocation.None;
        private int _reserved;
        private Action _unreserve;

        // Set by patches around native code.
        internal bool CreatingSceneRecord, PayingForBuilding, Demolishing;

        public StructureSyncService(MultiplayerRuntime runtime, Action<byte[], DeliveryMode> send,
            Action<int, byte[], DeliveryMode> sendToPeer, FileLogger log)
        {
            _runtime = runtime;
            _send = send;
            _sendToPeer = sendToPeer;
            _log = log;
            _runtime.CultState.StructureChanged += OnStructureChanged;
            PlacementRegion.OnBuildingPlaced += OnBuildingPlaced;
            Interaction_FarmCropGrower.OnRotate += grower => NoteMove(grower.GetComponentInChildren<Structure>()?.Structure_Info);
            StructureManager.OnStructuresPlaced += OnLocationPlaced;
        }

        /// <summary>Both machines now hold the same complete record.</summary>
        public event Action<StructuresData> RecordShared;

        // Changes made while this is true repeat something the partner did.
        internal bool IsApplyingStructureFromNet => _applying > 0;

        // This machine is playing in the host's cult, connected or still loading.
        internal bool Guest => _runtime.Session.IsClient && _runtime.SaveSync.IsTemporaryCult;

        private bool Host => _runtime.Session.IsHost;
        private bool Connected => _runtime.Session.Phase == ConnectionPhase.InGame && _runtime.Session.HasRemotePlayers;
        // The host's first manifest marks the moment from which both sides hear each other.
        private bool Live => Connected && _ready;
        private bool Replaying => _runtime.CutsceneSync.SuppressClientWorldEffects;

        internal bool PartnerAtSameLocation => Connected && _runtime.Session.GetPrimaryRemote()?.Location == (int)PlayerFarming.Location;
        internal bool PartnerAtBase => Connected && _runtime.Session.GetPrimaryRemote()?.Location == (int)FollowerLocation.Base;

        private static HashSet<StructureBrain.TYPES> FindLooseTypes()
        {
            var types = new HashSet<StructureBrain.TYPES>
            {
                StructureBrain.TYPES.DEAD_WORSHIPPER, StructureBrain.TYPES.EGG_FOLLOWER, StructureBrain.TYPES.VOMIT, StructureBrain.TYPES.PLACEMENT_REGION
            };
            foreach (StructureBrain.TYPES type in Enum.GetValues(typeof(StructureBrain.TYPES)))
            {
                string name = type.ToString();
                if (name.StartsWith("POOP", StringComparison.Ordinal) || name.StartsWith("MEAL", StringComparison.Ordinal)) types.Add(type);
            }
            types.Remove(StructureBrain.TYPES.POOP_BUCKET);
            return types;
        }

        // ---------------- LIFECYCLE ----------------

        // The moment both machines hold identical data. Whatever the host changes until the client is in the world
        // shows up as a difference in the manifests of Resync.
        internal void Baseline(DataManager cult) => Reset();

        /// <summary>Host only: the partner just finished loading, or asked for a full refresh.</summary>
        public void Resync()
        {
            if (!Host || DataManager.Instance == null) return;
            _changes.Clear();
            _ready = true;
            foreach (FollowerLocation location in SavedLocations) SendManifest(location);
        }

        // Records outlive the scene, so changes that waited for the player's hands are applied to them now.
        public void LeaveScene()
        {
            List<Action> waiting = _held.Release(id => false);
            if (waiting.Count > 0) Apply(waiting);
            _swings.Clear();
            _prompts.Clear();
            _alone.Clear();
            _land = null;
            CreatingSceneRecord = PayingForBuilding = Demolishing = false;
            _placing = 0;
        }

        public void Reset()
        {
            _unreserve?.Invoke();
            _unreserve = null;
            _reserved = 0;
            _ready = false;
            _changes.Clear();
            _book.Clear();
            _claims.Clear();
            _held.Clear();
            _backlog.Clear();
            _refunds.Clear();
            _sceneRecords.Clear();
            _replayed.Clear();
            _paid.Clear();
            _upgrades.Clear();
            _kept.Clear();
            _bodies.Clear();
            _work.Clear();
            _swings.Clear();
            _prompts.Clear();
            _alone.Clear();
            _recentSwings.Clear();
            _land = null;
            StructureViews.Clear();
        }

        public void Tick()
        {
            if (!Live)
            {
                _changes.Clear();
                return;
            }
            if (!Host && !Replaying && (_backlog.Count > 0 || _replayed.Count > 0)) EndReplay();
            if (_held.Count > 0)
            {
                List<Action> ready = _held.Release(IsHeld);
                if (ready.Count > 0) Apply(ready);
            }
            if (Time.unscaledTime >= _nextSlow)
            {
                _nextSlow = Time.unscaledTime + SlowInterval;
                FollowLand();
                if (Host)
                {
                    FollowBodies();
                    ReserveForPartner();
                }
            }
            Flush();
        }

        // ---------------- LOCAL CHANGES ----------------

        // After StructureManager.AddStructure, whoever called it.
        internal void OnAdded(StructuresData data, bool particles)
        {
            if (data == null || !IsSaved(data)) return;
            if (Host) _book.Added(data.ID);
            if (CreatingSceneRecord) _sceneRecords.Add(data.ID);
            if (IsApplyingStructureFromNet) return;
            if (!Host && Replaying)
            {
                _replayed.Add(data.ID);
                return;
            }
            if (!Live) return;
            StructureRecordFlags flags = StructureRecordFlags.Animate;
            if (particles) flags |= StructureRecordFlags.Particles;
            if (CreatingSceneRecord) flags |= StructureRecordFlags.SceneObject;
            if (PayingForBuilding)
            {
                flags |= StructureRecordFlags.Paid;
                if (!Host) _paid.Add(data.ID);
            }
            if (!Host) _claims.Built(data.ID);
            _changes.Add(new Change { Kind = ChangeKind.Add, Data = data, Flags = flags });
        }

        // Before StructureManager.RemoveStructure, whoever called it.
        internal void OnRemoving(StructureBrain brain)
        {
            StructuresData data = brain?.Data;
            if (data == null || data.Destroyed) return;
            bool saved = IsSaved(data);
            if (saved)
            {
                StructureViews.Forget(data.ID);
                _upgrades.Remove(data.ID);
                if (Host) _book.Removed(data.ID);
            }
            if (IsApplyingStructureFromNet || !Live || (!Host && Replaying)) return;

            // The partner never heard of it.
            if (_changes.Exists(c => c.Kind == ChangeKind.Add && ReferenceEquals(c.Data, data)))
            {
                _changes.RemoveAll(c => ReferenceEquals(c.Data, data));
                _claims.SettleBuild(data.ID);
                _paid.Remove(data.ID);
                return;
            }
            // Leaving a dungeon room takes its objects down on both machines. Crops belong to their plot.
            if (!saved && (brain.ForceRemoved || MMTransition.IsPlaying || data.Type == StructureBrain.TYPES.WEEDS ||
                brain is Structures_BerryBush { IsCrop: true })) return;
            // A scene object that deletes its record while loading does so on both machines.
            if (!Host && _placing > 0) return;

            _changes.RemoveAll(c => ReferenceEquals(c.Data, data));
            _changes.Add(new Change
            {
                Kind = ChangeKind.Remove,
                Data = data,
                Removal = new StructureRemoval { Target = RefOf(brain), Flags = Demolishing ? StructureRemovalFlags.Demolished : StructureRemovalFlags.None }
            });
            if (!Host && saved) _claims.Removed(data.ID);
        }

        // Raised when a player puts a building down, also when they cancel after turning it around.
        private void OnBuildingPlaced(int id)
        {
            if (StructureBrain.TryFindBrainByID(in id, out StructureBrain brain)) NoteMove(brain.Data);
        }

        private void NoteMove(StructuresData data)
        {
            if (data == null || IsApplyingStructureFromNet || !Live || !IsSaved(data) || _changes.Exists(c => ReferenceEquals(c.Data, data))) return;
            _changes.Add(new Change { Kind = ChangeKind.Move, Data = data });
        }

        // Followers carry the dead to their grave.
        private void FollowBodies()
        {
            foreach (Structures_DeadWorshipper body in StructureManager.GetAllStructuresOfType<Structures_DeadWorshipper>())
            {
                StructuresData data = body.Data;
                if (_bodies.TryGetValue(data.ID, out Vector3 known) && (known - data.Position).sqrMagnitude > 0.01f) NoteMove(data);
                _bodies[data.ID] = data.Position;
            }
        }

        // Loading a location can drop or replace records without telling anyone.
        private void OnLocationPlaced()
        {
            if (Host && Live && SavedLocations.Contains(_loading)) SendManifest(_loading);
        }

        internal void OnPlaceStructures(LocationManager manager)
        {
            _loading = manager.Location;
            _placedLocations.Add(manager.GetInstanceID());
        }

        internal void BeginPlaceStructure() => _placing++;
        internal void EndPlaceStructure() => _placing = Math.Max(0, _placing - 1);

        // CreateStructure always numbers the record and rolls a new offset. An adopted one keeps the partner's.
        internal void OnCreated(StructuresData data)
        {
            if (!ReferenceEquals(data, _adopting)) return;
            DataManager.Instance.StructureID--;
            data.ID = _adoptId;
            data.Offset = _adoptOffset;
        }

        // The build site of an upgrade reserves the old building's ID for the finished one.
        internal bool IsUpgradeSite(StructuresData data) => data != null && _upgrades.Contains(data.ID);

        // ---------------- SENDING ----------------

        private void Flush()
        {
            if (_changes.Count == 0) return;
            // The partner must know the dead or unborn follower before the body or egg that belongs to them.
            if (_changes.Exists(c => c.Kind == ChangeKind.Add && (c.Data.FollowerID > 0 || c.Data.MultipleFollowerIDs?.Count > 0)))
                _runtime.CultState.Flush();
            Change[] changes = _changes.ToArray();
            _changes.Clear();
            for (int from = 0; from < changes.Length;)
            {
                int to = from + 1;
                while (to < changes.Length && to - from < StructurePacket.MaxEntries && changes[to].Kind == changes[from].Kind) to++;
                var run = new ArraySegment<Change>(changes, from, to - from);
                switch (changes[from].Kind)
                {
                    case ChangeKind.Add: SendRecords(run, changes); break;
                    case ChangeKind.Move: SendMoves(run); break;
                    default: SendRemovals(run); break;
                }
                from = to;
            }
        }

        private void SendRecords(IEnumerable<Change> added, Change[] frame)
        {
            var records = new List<StructureRecord>();
            var shared = new List<StructuresData>();
            foreach (Change change in added)
            {
                records.Add(new StructureRecord { Flags = change.Flags, ReplacesId = ReplacedBy(change.Data, frame), Data = Pack(change.Data) });
                shared.Add(change.Data);
            }
            NetWriter w = StructurePacket.Begin(Host, StructureMessage.Records);
            StructurePacket.WriteRecords(w, records);
            Send(w);
            foreach (StructuresData data in shared) RecordShared?.Invoke(data);
        }

        // The same question the game asks the grid when this site is finished. Upgrading takes down the old building in the same frame.
        private static int ReplacedBy(StructuresData data, Change[] frame)
        {
            if (data.Type != StructureBrain.TYPES.BUILD_SITE || !HasTile(data)) return StructureRecord.None;
            int old = StructureBrain.FindPlacementRegion(data)?.GetPreviousUpgradeID(data) ?? StructureRecord.None;
            return Array.Exists(frame, c => c.Kind == ChangeKind.Remove && c.Data.ID == old) ? old : StructureRecord.None;
        }

        private void SendMoves(IEnumerable<Change> moved)
        {
            var moves = new List<StructureMove>();
            foreach (Change change in moved) moves.Add(MoveOf(change.Data));
            SendMoves(moves);
        }

        private void SendMoves(List<StructureMove> moves)
        {
            NetWriter w = StructurePacket.Begin(Host, StructureMessage.Moves);
            StructurePacket.WriteMoves(w, moves);
            Send(w);
        }

        private void SendRemovals(IEnumerable<Change> removed)
        {
            var removals = new List<StructureRemoval>();
            foreach (Change change in removed) removals.Add(change.Removal);
            _send(StructurePacket.BuildRemovals(Host, removals), DeliveryMode.ReliableOrdered);
        }

        private void SendRecord(StructuresData data)
        {
            StructureRecordFlags flags = _sceneRecords.Contains(data.ID) ? StructureRecordFlags.SceneObject : StructureRecordFlags.None;
            SendRecords(new[] { new Change { Data = data, Flags = flags } }, Array.Empty<Change>());
        }

        private void SendManifest(FollowerLocation location)
        {
            NetWriter w = StructurePacket.Begin(true, StructureMessage.Manifest);
            StructurePacket.WriteManifest(w, (int)location, ManifestOf(location));
            Send(w);
        }

        private void Send(NetWriter w) => _send(w.ToArray(), DeliveryMode.ReliableOrdered);

        private static byte[] Pack(StructuresData data) => MessagePackSerializer.Serialize(data, MPSerialization.options);
        private static StructuresData Unpack(byte[] bytes) => MessagePackSerializer.Deserialize<StructuresData>(bytes, MPSerialization.options);

        // ---------------- HOST: CLAIMS ----------------

        public void HostHandleStructureBuildRequest(int peerId, NetReader r)
        {
            StructureMessage message = StructurePacket.ReadMessage(r, true);
            if (!Live || DataManager.Instance == null) return;
            Flush();
            switch (message)
            {
                case StructureMessage.Records:
                    foreach (StructureRecord record in StructurePacket.ReadRecords(r)) Guard(() => HostJudgeRecord(peerId, record));
                    break;
                case StructureMessage.Moves:
                    foreach (StructureMove move in StructurePacket.ReadMoves(r)) Guard(() => HostJudgeMove(move));
                    break;
                case StructureMessage.Work:
                    HostWork(peerId, StructureWork.ReadFrom(r));
                    break;
                case StructureMessage.RecordRequest:
                    int[] ids = StructurePacket.ReadRequest(r, out int location);
                    if (!SavedLocations.Contains((FollowerLocation)location)) break;
                    _runtime.CultState.Flush();
                    var wanted = new HashSet<int>(ids);
                    foreach (StructuresData data in StructureManager.StructuresDataAtLocation((FollowerLocation)location).ToArray())
                        if (data != null && wanted.Contains(data.ID)) SendRecord(data);
                    break;
            }
        }

        private void HostJudgeRecord(int peerId, StructureRecord record)
        {
            StructuresData data = Unpack(record.Data);
            var judgement = new StructureJudgement { Id = data.ID, Verdict = StructureVerdict.Invalid };
            if (SavedLocations.Contains(data.Location) && data.ID >= ClientIdBase && data.Type != StructureBrain.TYPES.NONE)
            {
                judgement.Verdict = _book.Judge(SiteOf(data, record.Has(StructureRecordFlags.SceneObject)), record.ReplacesId,
                    SitesAt(data.Location), out judgement.HostId);
                StructuresData replaced = record.ReplacesId == StructureRecord.None ? null : FindSaved(data.Location, record.ReplacesId);
                if (judgement.Verdict == StructureVerdict.Accepted && replaced != null && LocalPlayerUses(replaced))
                    judgement.Verdict = StructureVerdict.Blocked;
                if (judgement.Verdict == StructureVerdict.Blocked && replaced != null) _kept.Add(replaced.ID);
            }

            StructuresData shared = null;
            if (judgement.Verdict == StructureVerdict.Accepted)
            {
                if (record.ReplacesId != StructureRecord.None) _upgrades.Add(data.ID);
                Repeat(() => Place(data, record));
                shared = data;
            }
            else if (judgement.Verdict == StructureVerdict.Twin)
            {
                shared = FindSaved(data.Location, judgement.HostId);
                judgement.HostData = Pack(shared);
            }
            NetWriter w = StructurePacket.Begin(true, StructureMessage.Verdict);
            judgement.WriteTo(w);
            _sendToPeer(peerId, w.ToArray(), DeliveryMode.ReliableOrdered);
            if (shared != null) RecordShared?.Invoke(shared);
            if (judgement.Verdict >= StructureVerdict.Blocked && judgement.Verdict != StructureVerdict.Twin)
                _log.Info($"[STRUCTURE] Refused the partner's {data.Type} #{data.ID} at {data.Location}: {judgement.Verdict}");
        }

        private void HostJudgeMove(StructureMove move)
        {
            StructuresData data = FindSaved(move.Id);
            if (data == null)
            {
                var target = new StructureRef { Id = move.Id, Saved = true, Location = (int)FollowerLocation.Base };
                _send(StructurePacket.BuildRemovals(true, new[] { new StructureRemoval { Target = target } }), DeliveryMode.ReliableOrdered);
                return;
            }
            StructureSite site = SiteOf(data, false);
            site.GridX = move.GridX;
            site.GridY = move.GridY;
            if (LocalPlayerUses(data) || !StructureBook.CanMove(site, SitesAt(data.Location)))
                SendMoves(new List<StructureMove> { MoveOf(data) });
            else Repeat(() => ApplyMove(data, move));
        }

        public void HostHandleStructureRemoveRequest(int peerId, NetReader r)
        {
            StructureRemoval[] removals = StructurePacket.ReadRemovals(r);
            if (!Live || DataManager.Instance == null) return;
            Flush();
            foreach (StructureRemoval removal in removals)
            {
                if (!removal.Target.Saved)
                {
                    StructureBrain found = Resolve(removal.Target);
                    if (found != null) Repeat(() => RemoveLocal(found, removal.Flags));
                    continue;
                }
                StructuresData data = FindSaved(removal.Target.Id);
                if (data != null && (_kept.Remove(data.ID) || LocalPlayerUses(data)))
                {
                    NetWriter w = StructurePacket.Begin(true, StructureMessage.Verdict);
                    new StructureJudgement { Id = data.ID, Verdict = StructureVerdict.Blocked }.WriteTo(w);
                    _sendToPeer(peerId, w.ToArray(), DeliveryMode.ReliableOrdered);
                    SendRecord(data);
                    continue;
                }
                if (data != null) Repeat(() => RemoveLocal(BrainOf(data), removal.Flags));
                _sendToPeer(peerId, StructurePacket.BuildRemovals(true, new[] { removal }), DeliveryMode.ReliableOrdered);
            }
        }

        // ---------------- CLIENT: THE HOST'S CHANGES ----------------

        public void ClientApplyStructureBuilt(NetReader r)
        {
            StructureMessage message = StructurePacket.ReadMessage(r, false);
            if (!Connected || DataManager.Instance == null || (!_ready && message != StructureMessage.Manifest)) return;
            switch (message)
            {
                case StructureMessage.Records:
                {
                    var actions = new List<Action>();
                    foreach (StructureRecord record in StructurePacket.ReadRecords(r))
                        actions.Add(() =>
                        {
                            StructuresData data = Unpack(record.Data);
                            InOrder(data.ID, () => ClientReceive(data, record));
                        });
                    Receive(actions);
                    break;
                }
                case StructureMessage.Moves:
                {
                    var actions = new List<Action>();
                    foreach (StructureMove move in StructurePacket.ReadMoves(r))
                        actions.Add(() => InOrder(move.Id, () =>
                        {
                            StructuresData data = FindSaved(move.Id);
                            if (data != null) ApplyMove(data, move);
                        }));
                    Receive(actions);
                    break;
                }
                case StructureMessage.Verdict:
                {
                    StructureJudgement judgement = StructureJudgement.ReadFrom(r);
                    Receive(new List<Action> { () => ClientObey(judgement) });
                    break;
                }
                case StructureMessage.WorkResult:
                    OnWorkResult(StructureWorkResult.ReadFrom(r));
                    break;
                case StructureMessage.Progress:
                    OnPartnerProgress(StructureProgress.ReadFrom(r));
                    break;
                case StructureMessage.Manifest:
                {
                    StructureManifestEntry[] entries = StructurePacket.ReadManifest(r, out int location);
                    _ready = true;
                    if (SavedLocations.Contains((FollowerLocation)location))
                        Receive(new List<Action> { () => ClientReconcile((FollowerLocation)location, entries) });
                    break;
                }
            }
        }

        public void ClientApplyStructureRemoved(NetReader r)
        {
            StructureRemoval[] removals = StructurePacket.ReadRemovals(r);
            if (!Live || DataManager.Instance == null) return;
            var actions = new List<Action>();
            foreach (StructureRemoval removal in removals)
            {
                if (removal.Target.Saved) actions.Add(() =>
                {
                    _claims.SettleRemoval(removal.Target.Id);
                    InOrder(removal.Target.Id, () => ClientRemove(removal));
                });
                else actions.Add(() =>
                {
                    StructureBrain brain = Resolve(removal.Target);
                    if (brain != null) RemoveLocal(brain, removal.Flags);
                });
            }
            Receive(actions);
        }

        // A story scene that runs on both machines builds and removes the same things. It must not lose them half way.
        private void Receive(List<Action> actions)
        {
            Flush();
            if (!Replaying && _backlog.Count == 0) Apply(actions);
            else foreach (Action action in actions) _backlog.Enqueue(action);
        }

        private void EndReplay()
        {
            var actions = new List<Action>(_backlog);
            _backlog.Clear();
            // Whatever the host did not build as well was only part of the show.
            actions.Add(() =>
            {
                foreach (int id in _replayed)
                {
                    StructuresData data = FindSaved(id);
                    if (data != null) RemoveLocal(BrainOf(data), StructureRemovalFlags.None);
                }
                _replayed.Clear();
            });
            Apply(actions);
        }

        // On the client nothing the native methods do on the side may count: the host has already done it.
        private void Apply(List<Action> actions)
        {
            using (_runtime.CultState.Quiet()) foreach (Action action in actions) Repeat(action);
            if (_refunds.Count == 0) return;
            foreach (StructureBrain.TYPES type in _refunds)
                foreach (StructuresData.ItemCost cost in StructuresData.GetCost(type)) Inventory.AddItem(cost.CostItem, cost.CostValue);
            _refunds.Clear();
        }

        private void Repeat(Action action)
        {
            _applying++;
            try { Guard(action); }
            finally { _applying--; }
        }

        // One broken record must not cost the rest of the packet.
        private void Guard(Action action)
        {
            try { action(); }
            catch (Exception ex) { _log.Error($"[STRUCTURE] {(ex is TargetInvocationException ? ex.InnerException : ex)}"); }
        }

        private void InOrder(int id, Action change)
        {
            if (!_held.Hold(id, IsHeld(id), change)) change();
        }

        private void ClientReceive(StructuresData data, StructureRecord record)
        {
            if (_claims.IsRemoved(data.ID) || !SavedLocations.Contains(data.Location)) return;
            StructuresData known = FindSaved(data.Location, data.ID);
            if (known != null && (known.Type != data.Type || known.ToBuildType != data.ToBuildType))
            {
                RemoveLocal(BrainOf(known), StructureRemovalFlags.None);
                known = null;
            }
            if (known == null && (known = FindTwin(data)) != null) Rekey(known, data.ID);
            if (known != null)
            {
                Overwrite(known, data);
                RecordShared?.Invoke(known);
                return;
            }
            Place(data, record);
            RecordShared?.Invoke(data);
        }

        private void ClientRemove(StructureRemoval removal)
        {
            StructuresData data = FindSaved(removal.Target.Id);
            if (data == null) return;
            StructureBrain brain = BrainOf(data);
            if (removal.Has(StructureRemovalFlags.KeepRecord))
            {
                data.Destroyed = true;
                HideBroken(brain);
            }
            else RemoveLocal(brain, removal.Flags);
        }

        private void ClientObey(StructureJudgement judgement)
        {
            if (judgement.Verdict == StructureVerdict.Blocked && _claims.IsRemoved(judgement.Id))
            {
                // The host kept what this player removed and sends it back next.
                _claims.SettleRemoval(judgement.Id);
                return;
            }
            _claims.SettleBuild(judgement.Id);
            bool paid = _paid.Remove(judgement.Id);
            StructuresData data = FindSaved(judgement.Id);
            if (data == null || judgement.Verdict <= StructureVerdict.Duplicate) return;
            if (judgement.Verdict == StructureVerdict.Twin && FindSaved(judgement.HostId) == null)
            {
                Rekey(data, judgement.HostId);
                Overwrite(data, Unpack(judgement.HostData));
                RecordShared?.Invoke(data);
                return;
            }
            StructureBrain.TYPES type = data.ToBuildType != StructureBrain.TYPES.NONE ? data.ToBuildType : data.Type;
            RemoveLocal(BrainOf(data), StructureRemovalFlags.None);
            if (judgement.Verdict != StructureVerdict.Blocked) return;
            if (paid) _refunds.Add(type);
            if (paid) _runtime.ShowToast($"{_runtime.Session.GetPrimaryRemote()?.Name} was faster. Materials returned.");
        }

        private void ClientReconcile(FollowerLocation location, StructureManifestEntry[] entries)
        {
            var surplus = new List<int>();
            var wanted = new List<int>();
            _claims.Reconcile(entries, ManifestOf(location), surplus, wanted);
            foreach (int id in surplus)
            {
                StructuresData data = FindSaved(location, id);
                StructureManifestEntry own = EntryOf(data);
                // The host's record for the same scene object is on its way and will take this one over.
                if (_sceneRecords.Contains(id) && Array.Exists(entries, e => e.Type == own.Type && wanted.Contains(e.Id) &&
                    Math.Abs(e.X - own.X) < 0.05f && Math.Abs(e.Y - own.Y) < 0.05f)) continue;
                if (id < ClientIdBase)
                {
                    RemoveLocal(BrainOf(data), StructureRemovalFlags.None);
                    continue;
                }
                _claims.Built(id);
                _changes.Add(new Change
                {
                    Kind = ChangeKind.Add, Data = data,
                    Flags = _sceneRecords.Contains(id) ? StructureRecordFlags.SceneObject : StructureRecordFlags.None
                });
            }
            if (wanted.Count == 0) return;
            _log.Info($"[STRUCTURE] {location}: {wanted.Count} records differ from the host's");
            NetWriter w = StructurePacket.Begin(false, StructureMessage.RecordRequest);
            StructurePacket.WriteRequest(w, (int)location, wanted);
            Send(w);
        }

        // ---------------- REPEATING CHANGES ON THIS MACHINE ----------------

        private void Place(StructuresData data, StructureRecord record)
        {
            if (record.ReplacesId != StructureRecord.None)
            {
                // First, so that the grid remembers its ID for the finished upgrade.
                StructuresData replaced = FindSaved(data.Location, record.ReplacesId);
                if (replaced != null) RemoveLocal(BrainOf(replaced), StructureRemovalFlags.None);
            }
            if (record.Has(StructureRecordFlags.SceneObject)) _sceneRecords.Add(data.ID);
            _adopting = data;
            _adoptId = data.ID;
            _adoptOffset = data.Offset;
            try
            {
                if (IsShown(data.Location) && !record.Has(StructureRecordFlags.SceneObject) && !data.Destroyed)
                {
                    StructureManager.BuildStructure(data.Location, data, data.Position, data.Bounds, record.Has(StructureRecordFlags.Animate),
                        built => OnBuilt(built, data), null, record.Has(StructureRecordFlags.Particles));
                    return;
                }
                data.CreateStructure(data.Location, data.Position, data.Bounds);
                StructureBrain brain = StructureManager.AddStructure(data.Location, data, false);
                if (!DataManager.Instance.HistoryOfStructures.Contains(data.Type)) DataManager.Instance.HistoryOfStructures.Add(data.Type);
                if (HasTile(data)) brain.AddToGrid();
            }
            finally { _adopting = null; }
        }

        private static void OnBuilt(GameObject built, StructuresData data)
        {
            Structure structure = built.GetComponentInChildren<Structure>();
            if (structure != null) structure.UpdateGraphBounds(true);
            if (HasTile(data) && !data.IsObstruction && !LooseTypes.Contains(data.Type) && PlacementRegion.Instance != null)
                PlacementRegion.Instance.MarkObstructionsForClearing(data.GridTilePosition, data.Bounds, data);
        }

        private void RemoveLocal(StructureBrain brain, StructureRemovalFlags flags)
        {
            Structure view = StructureViews.Find(brain);
            // Lets go of a player in the middle of a swing, with the same effects as if they had finished it.
            if (brain is Structures_Tree { TreeChopped: false } tree) tree.OnTreeComplete?.Invoke(false);
            else if (brain is Structures_BerryBush { BerryPicked: false } bush) bush.OnTreeComplete?.Invoke(false);
            if (brain.Data.Destroyed) return;

            // The loot belongs to whoever removed it.
            brain.ForceRemoved = true;
            if (LooseTypes.Contains(brain.Data.Type) || brain is Structures_Waste) brain.Data.LootCountToDrop = -1;
            PlacementRegion region = PlacementRegion.Instance;
            if ((flags & StructureRemovalFlags.Demolished) != 0 && view != null && region != null && region.structureBrain != null)
            {
                Structure upgrading = Upgrading(region);
                region.DestroyBuilding(view);
                Upgrading(region) = upgrading == view ? null : upgrading;
                return;
            }
            if (view != null && !brain.Data.IsObstruction && HasTile(brain.Data)) view.UpdateGraphBounds(false);
            brain.Remove();
            if (view == null) StructureViews.DropUnseen(brain.Data);
        }

        private void ApplyMove(StructuresData data, StructureMove move)
        {
            StructureBrain brain = BrainOf(data);
            Structure view = StructureViews.Find(brain);
            var position = new Vector3(move.X, move.Y, move.Z);
            var grid = new Vector2Int(move.GridX, move.GridY);
            bool sameTile = grid == data.GridTilePosition;
            _bodies[data.ID] = position;
            if (!sameTile) brain.RemoveFromGrid();

            PlacementRegion region = PlacementRegion.Instance;
            if (!sameTile && view != null && region != null && region.structureBrain != null && IsShown(data.Location))
            {
                // MoveBuilding works on what the local player has in hand, so lend it this building for a moment.
                Structure inHand = Moving(region);
                int facing = Facing(region), rotation = region.Rotation;
                Moving(region) = view;
                Facing(region) = move.Direction;
                region.Rotation = move.Rotation;
                try { MoveBuilding.Invoke(region, new object[] { position, grid }); }
                finally
                {
                    Moving(region) = inHand;
                    Facing(region) = facing;
                    region.Rotation = rotation;
                }
                return;
            }
            data.Position = position;
            data.GridTilePosition = grid;
            data.Direction = move.Direction;
            data.Rotation = move.Rotation;
            if (!sameTile && HasTile(data)) brain.AddToGrid();
            ShowPlace(view, data);
            Interaction_FarmCropGrower grower = view != null ? view.GetComponentInParent<Interaction_FarmCropGrower>() : null;
            if (grower != null) Interaction_FarmCropGrower.OnRotate?.Invoke(grower);
            StructureManager.OnStructureMoved?.Invoke(data);
        }

        private static void ShowPlace(Structure view, StructuresData data)
        {
            if (view == null) return;
            view.transform.position = data.Position + data.Offset;
            Vector3 scale = view.transform.localScale;
            view.transform.localScale = new Vector3(data.Direction, scale.y, scale.z);
        }

        // Scene scripts keep the record and brain they were given, so both stay the same objects.
        private void Overwrite(StructuresData known, StructuresData data)
        {
            StructureBrain brain = BrainOf(known);
            bool moved = !EntryOf(known).Matches(EntryOf(data)) || known.GridTilePosition != data.GridTilePosition;
            if (moved && HasTile(known)) brain.RemoveFromGrid();
            // The grid is not part of a saved record.
            GridOf(data) = GridOf(known);
            data.GridTileLookup = known.GridTileLookup;
            RecordCopy.Overwrite(known, data);
            if (moved)
            {
                if (HasTile(known)) brain.AddToGrid();
                ShowPlace(StructureViews.Find(brain), known);
                StructureManager.OnStructureMoved?.Invoke(known);
            }
            if (known.Destroyed) HideBroken(brain);
            else StructureViews.Refresh(brain, null, Host);
        }

        private void Rekey(StructuresData data, int id)
        {
            int old = data.ID;
            StructureBrain brain = BrainOf(data);
            StructureBrain.RemoveBrain(in brain);
            data.ID = id;
            if (StructureBrain.TryAddBrain(in id, in brain)) brain.OnAdded();
            Structures_PlacementRegion region = brain.FindPlacementRegion() ?? PlacementRegion.Instance?.structureBrain;
            if (region != null)
                foreach (PlacementRegion.TileGridTile tile in region.Data.Grid)
                {
                    if (tile.ObjectID == old) tile.ObjectID = id;
                    if (tile.OldObjectID == old) tile.OldObjectID = id;
                }
            if (_sceneRecords.Remove(old)) _sceneRecords.Add(id);
            _replayed.Remove(old);
            _paid.Remove(old);
            _claims.SettleBuild(old);
            _changes.RemoveAll(c => ReferenceEquals(c.Data, data));
        }

        // Both machines created the same thing before hearing of each other: a scene's own objects, a dead follower's
        // body, or what a shared story scene builds.
        private StructuresData FindTwin(StructuresData data)
        {
            StructureSite claim = SiteOf(data, true);
            foreach (StructuresData own in StructureManager.StructuresDataAtLocation(data.Location))
            {
                if (own == null || own.ID < ClientIdBase || !SiteOf(own, false).IsTwinOf(claim)) continue;
                if (claim.Corpse != 0 || _sceneRecords.Contains(own.ID) || _replayed.Contains(own.ID)) return own;
            }
            return null;
        }

        private void OnStructureChanged(StructureBrain brain, HashSet<string> fields)
        {
            if (!Live || brain?.Data == null || brain.Data.Destroyed) return;
            if (fields.Contains("Progress") && !Host && ShowOwnSwing(brain)) fields.Remove("Progress");
            Repeat(() => StructureViews.Refresh(brain, fields, Host));
        }

        // ---------------- LOOKUP ----------------

        private static bool IsSaved(StructuresData data)
        {
            if (!SavedLocations.Contains(data.Location) || DataManager.Instance == null) return false;
            List<StructuresData> list = StructureManager.StructuresDataAtLocation(data.Location);
            return (list.Count > 0 && ReferenceEquals(list[list.Count - 1], data)) || list.Contains(data);
        }

        private static StructuresData FindSaved(FollowerLocation location, int id)
        {
            foreach (StructuresData data in StructureManager.StructuresDataAtLocation(location)) if (data != null && data.ID == id) return data;
            return null;
        }

        private static StructuresData FindSaved(int id)
        {
            if (StructureBrain.TryFindBrainByID(in id, out StructureBrain brain) && IsSaved(brain.Data)) return brain.Data;
            foreach (FollowerLocation location in SavedLocations)
            {
                StructuresData data = FindSaved(location, id);
                if (data != null) return data;
            }
            return null;
        }

        private static StructureBrain BrainOf(StructuresData data) => StructureBrain.GetOrCreateBrain(data);

        private static bool HasTile(StructuresData data) => data.GridTilePosition != StructuresData.NullPosition;

        // The location is on screen and its own loading will no longer pick up new records.
        private bool IsShown(FollowerLocation location) => LocationManager.LocationManagers.TryGetValue(location, out LocationManager manager) &&
            manager != null && _placedLocations.Contains(manager.GetInstanceID());

        private static StructureSite SiteOf(StructuresData data, bool sceneObject) => new StructureSite
        {
            Id = data.ID,
            Type = (int)data.Type,
            Layer = !HasTile(data) || data.IgnoreGrid || data.DoesNotOccupyGrid || LooseTypes.Contains(data.Type) ? StructureLayer.Loose :
                data.IsObstruction ? StructureLayer.Obstruction : StructureLayer.Building,
            RegionX = data.PlacementRegionPosition.x,
            RegionY = data.PlacementRegionPosition.y,
            GridX = data.GridTilePosition.x,
            GridY = data.GridTilePosition.y,
            Width = data.Bounds.x,
            Height = data.Bounds.y,
            X = data.Position.x,
            Y = data.Position.y,
            SceneObject = sceneObject,
            Corpse = data.Type == StructureBrain.TYPES.DEAD_WORSHIPPER && data.FollowerID > 0 ? data.FollowerID : 0
        };

        private static IEnumerable<StructureSite> SitesAt(FollowerLocation location)
        {
            foreach (StructuresData data in StructureManager.StructuresDataAtLocation(location))
                if (data != null && !data.Destroyed) yield return SiteOf(data, false);
        }

        private static StructureManifestEntry EntryOf(StructuresData data) => new StructureManifestEntry
        {
            Id = data.ID, Type = (int)data.Type, X = data.Position.x, Y = data.Position.y,
            Rotation = data.Rotation, Direction = data.Direction, Broken = data.Destroyed
        };

        private static List<StructureManifestEntry> ManifestOf(FollowerLocation location)
        {
            var entries = new List<StructureManifestEntry>();
            foreach (StructuresData data in StructureManager.StructuresDataAtLocation(location)) if (data != null) entries.Add(EntryOf(data));
            return entries;
        }

        private static StructureMove MoveOf(StructuresData data) => new StructureMove
        {
            Id = data.ID, X = data.Position.x, Y = data.Position.y, Z = data.Position.z,
            GridX = data.GridTilePosition.x, GridY = data.GridTilePosition.y, Direction = data.Direction, Rotation = data.Rotation
        };

        private static StructureRef RefOf(StructureBrain brain) => new StructureRef
        {
            Location = (int)brain.Data.Location, Id = brain.Data.ID, Type = (int)brain.Data.Type, Saved = IsSaved(brain.Data),
            X = brain.Data.Position.x, Y = brain.Data.Position.y
        };

        private static StructureBrain Resolve(in StructureRef target)
        {
            if (target.Saved)
            {
                StructuresData data = FindSaved(target.Id);
                return data != null ? BrainOf(data) : null;
            }
            // A resource room has a location of its own, while the players in it are still at that of the crusade.
            bool here = (int)PlayerFarming.Location == target.Location;
            StructureBrain best = null;
            float closest = 0.25f;
            foreach (Structure structure in Structure.Structures)
            {
                StructuresData data = structure != null && structure.gameObject.activeInHierarchy ? structure.Structure_Info : null;
                if (data == null || data.Destroyed || (int)data.Type != target.Type || (!here && (int)data.Location != target.Location)) continue;
                float distance = ((Vector2)data.Position - new Vector2(target.X, target.Y)).sqrMagnitude;
                if (distance >= closest) continue;
                closest = distance;
                best = structure.Brain;
            }
            return best;
        }

        // ---------------- PLAYERS AT WORK ----------------

        // The local player carries it around the building grid, is about to upgrade it, or has it on their fork.
        private static bool IsHeld(int id)
        {
            PlacementRegion region = PlacementRegion.Instance;
            if (region != null)
            {
                Structure inHand = region.CurrentMode == PlacementRegion.Mode.Moving ? Moving(region) :
                    region.CurrentMode == PlacementRegion.Mode.Upgrading ? Upgrading(region) : null;
                if (inHand != null && inHand.Structure_Info?.ID == id) return true;
            }
            return Meal.Meals.Exists(m => m != null && m.TakenByPlayer && m.structure != null && m.StructureInfo?.ID == id);
        }

        private bool LocalPlayerUses(StructuresData data) => IsHeld(data.ID) ||
            (_runtime.InteractionSync.LocalFocus.IsStructure((int)data.Location, data.ID) &&
            (UIMenuBase.ActiveMenus.Count > 0 || IsBusy(_runtime.RemotePlayers.LocalPlayer?.state?.CURRENT_STATE)));

        private bool PartnerUses(StructuresData data)
        {
            if (!Connected || data == null || !_runtime.InteractionSync.RemoteFocus.IsStructure((int)data.Location, data.ID)) return false;
            RemotePlayerInfo partner = _runtime.Session.GetPrimaryRemote();
            return partner != null && (partner.IsInLocalMenu || (partner.HasState && IsBusy((StateMachine.State)partner.LastState.StateMachineState)));
        }

        private static bool IsBusy(StateMachine.State? state) =>
            state.HasValue && state != StateMachine.State.Idle && state != StateMachine.State.Moving;

        // The building grid offers nothing the partner has open.
        internal bool IsTakenByPartner(Structure structure) => structure != null && PartnerUses(structure.Structure_Info);

        internal bool AllowUpgrade()
        {
            PlacementRegion region = PlacementRegion.Instance;
            if (region == null || !IsTakenByPartner(Upgrading(region))) return true;
            _runtime.ShowToast($"In use by {_runtime.Session.GetPrimaryRemote()?.Name}");
            return false;
        }

        // Host: a follower working through a queue would change it under the player who is editing it.
        internal bool IsQueueOpen(FollowerTask task)
        {
            if (!Host || !Connected) return false;
            int id = task.UsingStructureID != 0 ? task.UsingStructureID : task.SubTaskCode;
            if (!StructureBrain.TryFindBrainByID(in id, out StructureBrain brain)) return false;
            if (PartnerUses(brain.Data) || LocalPlayerUses(brain.Data))
            {
                _queueOpenId = id;
                _queueOpenUntil = Time.unscaledTime + 1.5f;
            }
            // The partner's last edit is still on its way when their menu closes.
            return id == _queueOpenId && Time.unscaledTime < _queueOpenUntil;
        }

        private int _queueOpenId;
        private float _queueOpenUntil;

        // Host: vanilla followers leave alone what a player is working on. The partner's work is only visible here.
        private void ReserveForPartner()
        {
            InteractionFocus focus = _runtime.InteractionSync.RemoteFocus;
            int id = focus.Kind == FocusKind.Structure ? focus.Id : 0;
            StructureBrain brain = null;
            if (id != 0) StructureBrain.TryFindBrainByID(in id, out brain);
            if (brain is Structures_Meal && PartnerUses(brain.Data)) TakeMealFromFollowers(id);
            if (id == _reserved) return;
            _unreserve?.Invoke();
            _unreserve = null;
            _reserved = id;
            if (brain is Structures_FarmerPlot plot)
            {
                if (plot.ReservedForWatering || plot.ReservedForSeeding || plot.ReservedForFertilizing) return;
                plot.ReservedForWatering = plot.ReservedForSeeding = plot.ReservedForFertilizing = true;
                _unreserve = () => plot.ReservedForWatering = plot.ReservedForSeeding = plot.ReservedForFertilizing = false;
            }
            else if (brain != null && !brain.ReservedForTask && (brain is Structures_Waste || LooseTypes.Contains(brain.Data.Type)))
            {
                brain.ReservedForTask = true;
                _unreserve = () => brain.ReservedForTask = false;
            }
        }

        // What Meal does when a player snatches one from a follower on the same machine.
        private static void TakeMealFromFollowers(int id)
        {
            foreach (FollowerBrain follower in FollowerBrain.AllBrains.ToArray())
            {
                if (!(follower.CurrentTask is FollowerTask_EatMeal eating) || eating.TargetMeal != id || eating._mealEatenByPlayer) continue;
                eating._mealEatenByPlayer = true;
                follower.CompleteCurrentTask();
            }
        }

        // ---------------- LAND ----------------

        private void FollowLand()
        {
            DataManager cult = DataManager.Instance;
            if (cult == null || !cult.MAJOR_DLC || DLCLandController.Instance == null || PlacementRegion.Instance == null ||
                PlacementRegion.Instance.structureBrain == null || !IsShown(FollowerLocation.Base))
            {
                _land = null;
                return;
            }
            // The buyer's own purchase scene changes the number before it shows the land.
            if (_land == cult.LandPurchased || LetterBox.IsPlaying) return;
            bool changed = _land.HasValue && cult.LandPurchased >= 0;
            _land = cult.LandPurchased;
            if (changed) Repeat(() => StructureViews.ShowLand(cult.LandPurchased));
        }

        internal void OnLandShown() => _land = DataManager.Instance.LandPurchased;
    }
}
