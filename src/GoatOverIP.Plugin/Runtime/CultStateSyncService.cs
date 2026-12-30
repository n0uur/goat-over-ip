using System;
using System.Collections.Generic;
using System.Reflection;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using GoatOverIP.Core.Sync;
using MMTools;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    public enum RosterList : byte { Cult, Recruits, Dead }

    // Replicates DataManager. The host's cult is the truth; the client's changes are merged into it.
    //
    // Both machines start from the same snapshot and only exchange what changed since. Followers, structures and
    // objectives are records with an ID: native brains and scene scripts hold on to those objects, so records
    // are updated in place and DataManager's lists of them travel as lists of IDs.
    public sealed class CultStateSyncService
    {
        private enum Op : byte { Field = 1, Follower, Objective, Refresh, SkipToPhase, MetaData }
        private enum Scope : byte { Cult, Follower, Structure }

        private const float CultInterval = 0.1f, FollowerInterval = 0.25f, ObjectiveInterval = 0.5f;
        private const int ObjectScanSteps = 10;
        private const int StructuresPerFrame = 25;
        private const int HostPacketSize = 24 * 1024;
        // IDs handed out by the client start here. The game counts up from 1 and its special followers stay below 1,000,000.
        private const int ClientIdBase = 1000000000;

        private readonly MultiplayerRuntime _runtime;
        private readonly Action<byte[], DeliveryMode> _send;
        private readonly FileLogger _log;
        private readonly QuietScope _quiet;
        private IDisposable _story;

        private RecordReplica<DataManager> _cult;
        private readonly Dictionary<int, RecordReplica<FollowerInfo>> _followers = new Dictionary<int, RecordReplica<FollowerInfo>>();
        private readonly Dictionary<int, RecordReplica<StructuresData>> _structures = new Dictionary<int, RecordReplica<StructuresData>>();
        private readonly Dictionary<int, ObjectivesData> _objectives = new Dictionary<int, ObjectivesData>();
        private readonly Dictionary<int, byte[]> _objectiveBytes = new Dictionary<int, byte[]>();
        private readonly Dictionary<string, HashSet<int>> _announced = new Dictionary<string, HashSet<int>>();

        private bool _live;
        private uint _sequence, _handled;
        private MetaData _meta;
        private NetWriter _out;
        private float _nextCult, _nextFollowers, _nextObjectives;
        private int _objectStep, _structureList, _structureIndex;
        private readonly HashSet<int> _seenStructures = new HashSet<int>();

        private readonly List<(RosterList, FollowerInfo)> _added = new List<(RosterList, FollowerInfo)>();
        private readonly List<(RosterList, FollowerInfo)> _removed = new List<(RosterList, FollowerInfo)>();
        private readonly Dictionary<FollowerInfo, HashSet<string>> _changedFollowers = new Dictionary<FollowerInfo, HashSet<string>>();
        private readonly Dictionary<int, HashSet<string>> _changedStructures = new Dictionary<int, HashSet<string>>();
        private readonly HashSet<string> _changedCult = new HashSet<string>();
        private readonly Dictionary<ObjectivesData, string> _objectiveLists = new Dictionary<ObjectivesData, string>();

        private bool Host => _runtime.Session.IsHost;
        private bool Connected => _runtime.Session.Phase == ConnectionPhase.InGame && _runtime.Session.HasRemotePlayers;
        private bool Ready => _live && Connected && _cult != null && ReferenceEquals(_cult.Owner, DataManager.Instance);

        public CultStateSyncService(MultiplayerRuntime runtime, Action<byte[], DeliveryMode> send, FileLogger log)
        {
            _runtime = runtime;
            _send = send;
            _log = log;
            _quiet = new QuietScope(this);
        }

        // Partner changes are being written into DataManager right now. Patches must not echo them.
        public bool IsApplying { get; private set; }

        // A follower record entered or left a DataManager roster because of the partner, after the data was written.
        // Moving a newcomer into the cult raises FollowerRemoved(Recruits) and then FollowerAdded(Cult) with the same object.
        public event Action<RosterList, FollowerInfo> FollowerAdded;
        public event Action<RosterList, FollowerInfo> FollowerRemoved;

        // The partner changed fields of an existing structure record. The names are StructuresData fields; the data is already written.
        // On the client this also carries every change made by the host's simulation.
        public event Action<StructureBrain, HashSet<string>> StructureChanged;

        // The same for follower records, with FollowerInfo field names.
        public event Action<FollowerInfo, HashSet<string>> FollowerChanged;

        // ---------------- LIFECYCLE ----------------

        // The moment both machines hold identical data: the host takes the join snapshot, the client has unpacked it.
        internal void Baseline(DataManager cult)
        {
            Reset();
            CultSchema.Resolver = this;
            foreach (FollowerInfo info in CultSchema.AllFollowers(cult)) Track(info);
            foreach (List<StructuresData> list in CultSchema.StructureLists(cult))
                foreach (StructuresData data in list)
                    if (data != null) _structures[data.ID] = new RecordReplica<StructuresData>(CultSchema.Structure, data);
            foreach (ObjectivesData objective in CultSchema.AllObjectives(cult)) Track(objective);
            _cult = new RecordReplica<DataManager>(CultSchema.Cult, cult);
            _meta = cult.MetaData;
            CultViews.Remember(cult);
            ClientClock.Remember(cult);
            foreach (string name in CultSchema.Rosters) _announced[name] = new HashSet<int>(CultSchema.RosterIds(cult, name));
            if (Host) return;

            // Seconds since 2025 keep ranges of different sessions apart without storing anything in the host's save.
            int first = ClientIdBase + (int)(DateTime.UtcNow - new DateTime(2025, 1, 1)).TotalSeconds;
            cult.FollowerID = cult.StructureID = cult.AnimalID = cult.ObjectiveGroupID = first;
        }

        // Client: the world has finished loading. Whatever loading changed is not the player's doing.
        internal void EnterWorld()
        {
            if (_cult == null || Host) return;
            _live = true;
            DiscardLocal();
            SendOut();
        }

        // Host only: the partner just joined or asked for a full refresh.
        public void Resync()
        {
            if (_cult == null) return;
            if (!_live)
            {
                // Everything that changed since the join snapshot goes out with the next scan.
                _live = true;
                return;
            }
            _cult.MarkAllDue();
            CollectMeta(true);
            foreach (RecordReplica<FollowerInfo> follower in _followers.Values) follower.MarkAllDue();
            foreach (RecordReplica<StructuresData> structure in _structures.Values) structure.MarkAllDue();
            _objectiveBytes.Clear();
            Flush();
        }

        // Records survive scene loads.
        public void LeaveScene() { }

        public void Reset()
        {
            _live = false;
            _cult = null;
            _followers.Clear();
            _structures.Clear();
            _objectives.Clear();
            _objectiveBytes.Clear();
            _announced.Clear();
            _seenStructures.Clear();
            _retiredFollowers.Clear();
            _story = null;
            _out = null;
            _sequence = _handled = 0;
            _structureList = _structureIndex = _objectStep = 0;
            _quiet.Depth = 0;
        }

        public void Tick()
        {
            if (!Ready) return;
            // Both machines run a shared story scene, and its results count once: the host's.
            bool replay = _runtime.CutsceneSync.SuppressClientWorldEffects;
            if (replay && _story == null) _story = Quiet();
            else if (!replay && _story != null)
            {
                _story.Dispose();
                _story = null;
            }
            if (_quiet.Depth > 0)
            {
                SendOut();
                return;
            }
            float now = Time.unscaledTime;
            if (now >= _nextFollowers)
            {
                _nextFollowers = now + FollowerInterval;
                CollectFollowers();
            }
            if (now >= _nextObjectives)
            {
                _nextObjectives = now + ObjectiveInterval;
                CollectObjectives();
            }
            if (now >= _nextCult)
            {
                _nextCult = now + CultInterval;
                CollectMeta(false);
                CollectCult(0, CultSchema.CultPlainCount);
                // Comparing nested objects means serializing them, so they take turns.
                int rest = CultSchema.Cult.Slots.Length - CultSchema.CultPlainCount;
                int step = (rest + ObjectScanSteps - 1) / ObjectScanSteps;
                CollectCult(CultSchema.CultPlainCount + step * _objectStep, step);
                _objectStep = (_objectStep + 1) % ObjectScanSteps;
            }
            CollectStructures(StructuresPerFrame);
            SendOut();
        }

        // Sends every pending local change now instead of on the next scan. Reliable and ordered with other packets.
        public void Flush()
        {
            if (!Ready || IsApplying) return;
            if (_quiet.Depth == 0) CollectAll(true);
            SendOut();
        }

        private void CollectAll(bool records)
        {
            if (records)
            {
                CollectFollowers();
                CollectAllStructures();
            }
            CollectObjectives();
            CollectCult(0, int.MaxValue);
        }

        // ---------------- SCANNING ----------------

        private uint NextSequence => _sequence + 1;

        private void Collect<T>(RecordReplica<T> replica, Scope scope, int id, int from = 0, int count = int.MaxValue)
        {
            void Write(int slot, byte[] bytes) => WriteField(scope, id, slot, bytes);
            if (Host) replica.CollectValues(Write, from, count);
            else replica.CollectChanges(NextSequence, Write, from, count);
        }

        private void CollectCult(int from, int count) => Collect(_cult, Scope.Cult, 0, from, count);

        // Not part of the cult's saved fields. Everything else in it is derived when the host saves.
        private void CollectMeta(bool always)
        {
            MetaData now = DataManager.Instance.MetaData;
            if (!always && now.Difficulty == _meta.Difficulty && now.Permadeath == _meta.Permadeath &&
                now.ActivatedMajorDLC == _meta.ActivatedMajorDLC) return;
            _meta = now;
            WriteRecord(Op.MetaData, CultSchema.Codec.Encode(now));
        }

        private void ReadMeta(MetaData shared)
        {
            ref MetaData mine = ref DataManager.Instance.MetaData;
            bool harder = mine.Difficulty != shared.Difficulty;
            mine.Difficulty = shared.Difficulty;
            mine.Permadeath = shared.Permadeath;
            mine.ActivatedMajorDLC = shared.ActivatedMajorDLC;
            _meta = mine;
            if (harder && mine.Difficulty >= 0) Guard(() => DifficultyManager.ForceDifficulty(DataManager.Instance.MetaData.Difficulty));
        }

        private void CollectFollowers()
        {
            foreach (KeyValuePair<int, RecordReplica<FollowerInfo>> pair in _followers) Collect(pair.Value, Scope.Follower, pair.Key);
        }

        private void CollectObjectives()
        {
            foreach (KeyValuePair<int, ObjectivesData> pair in _objectives)
            {
                byte[] bytes = CultSchema.Codec.Encode(pair.Value);
                if (_objectiveBytes.TryGetValue(pair.Key, out byte[] old) && old.AsSpan().SequenceEqual(bytes)) continue;
                _objectiveBytes[pair.Key] = bytes;
                WriteRecord(Op.Objective, bytes);
            }
        }

        private void CollectStructures(int budget)
        {
            List<List<StructuresData>> lists = CultSchema.StructureLists(_cult.Owner);
            while (budget > 0)
            {
                if (_structureList >= lists.Count)
                {
                    EndStructurePass();
                    return;
                }
                List<StructuresData> list = lists[_structureList];
                for (; _structureIndex < list.Count && budget > 0; _structureIndex++, budget--) CollectStructure(list[_structureIndex]);
                if (_structureIndex < list.Count) return;
                _structureIndex = 0;
                _structureList++;
            }
        }

        private void CollectAllStructures()
        {
            foreach (List<StructuresData> list in CultSchema.StructureLists(_cult.Owner))
                foreach (StructuresData data in list) CollectStructure(data);
        }

        private void CollectStructure(StructuresData data)
        {
            if (data == null || data.Destroyed) return;
            _seenStructures.Add(data.ID);
            if (_structures.TryGetValue(data.ID, out RecordReplica<StructuresData> replica) && ReferenceEquals(replica.Owner, data))
            {
                Collect(replica, Scope.Structure, data.ID);
                return;
            }
            // Not known to the partner yet: StructureSync shares the whole record first.
        }

        // StructureSync exchanged the complete record. From here on only differences travel.
        internal void OnRecordShared(StructuresData data)
        {
            if (_cult == null || data == null) return;
            _structures[data.ID] = new RecordReplica<StructuresData>(CultSchema.Structure, data);
            _seenStructures.Add(data.ID);
        }

        private void EndStructurePass()
        {
            var gone = new List<int>();
            foreach (int id in _structures.Keys)
                if (!_seenStructures.Contains(id)) gone.Add(id);
            foreach (int id in gone) _structures.Remove(id);
            _seenStructures.Clear();
            _structureList = _structureIndex = 0;
        }

        private void Track(FollowerInfo info)
        {
            if (info != null) _followers[info.ID] = new RecordReplica<FollowerInfo>(CultSchema.Follower, info);
        }

        private void Track(ObjectivesData objective)
        {
            if (objective == null) return;
            _objectives[objective.ID] = objective;
            _objectiveBytes[objective.ID] = CultSchema.Codec.Encode(objective);
        }

        internal FollowerInfo FindFollower(int id) => _followers.TryGetValue(id, out var replica) ? replica.Owner : null;
        internal ObjectivesData FindObjective(int id) => _objectives.TryGetValue(id, out var objective) ? objective : null;

        // ---------------- WRITING ----------------

        private NetWriter Out()
        {
            if (_out != null) return _out;
            _out = new NetWriter(PacketType.CultState, 1024);
            _out.WriteUInt32(CultSchema.Hash);
            _out.WriteUInt32(Host ? _handled : NextSequence);
            return _out;
        }

        private void WriteField(Scope scope, int id, int slot, byte[] bytes)
        {
            if (scope == Scope.Cult) AnnounceRecords(CultSchema.Cult.Slots[slot].Name);
            NetWriter w = Out();
            w.WriteByte((byte)Op.Field);
            w.WriteByte((byte)scope);
            w.WriteInt32(id);
            w.WriteUInt16((ushort)slot);
            w.WriteBytes(bytes);
            // One client packet is one sequence number, so only the host may split.
            if (Host && w.Length > HostPacketSize) SendOut();
        }

        private void WriteRecord(Op op, byte[] bytes)
        {
            NetWriter w = Out();
            w.WriteByte((byte)op);
            w.WriteBytes(bytes);
        }

        // A list of IDs is only useful to a partner who has the records.
        private void AnnounceRecords(string list)
        {
            if (!_announced.TryGetValue(list, out HashSet<int> known)) return;
            var now = new HashSet<int>();
            if (CultSchema.IsFollowerList(list))
            {
                foreach (FollowerInfo info in CultSchema.FollowerList(_cult.Owner, list))
                {
                    if (info == null || !now.Add(info.ID) || known.Contains(info.ID)) continue;
                    if (!_followers.TryGetValue(info.ID, out var replica) || !ReferenceEquals(replica.Owner, info)) Track(info);
                    WriteRecord(Op.Follower, CultSchema.Codec.Encode(info));
                }
            }
            else
            {
                foreach (ObjectivesData objective in CultSchema.ObjectiveList(_cult.Owner, list))
                {
                    if (objective == null || !now.Add(objective.ID) || known.Contains(objective.ID)) continue;
                    Track(objective);
                    WriteRecord(Op.Objective, _objectiveBytes[objective.ID]);
                }
            }
            _announced[list] = now;
            DropUnlisted();
        }

        private void DropUnlisted()
        {
            var listed = new HashSet<int>();
            foreach (FollowerInfo info in CultSchema.AllFollowers(_cult.Owner)) if (info != null) listed.Add(info.ID);
            foreach (int id in _followers.Keys)
                if (!listed.Contains(id) && !_retiredFollowers.ContainsKey(id)) _retiredFollowers[id] = Time.unscaledTime;
            foreach (int id in new List<int>(_retiredFollowers.Keys))
            {
                if (listed.Contains(id)) _retiredFollowers.Remove(id);
                // Natives take a follower out of one list and put them into the next a moment later.
                else if (Time.unscaledTime - _retiredFollowers[id] > 60f)
                {
                    _retiredFollowers.Remove(id);
                    _followers.Remove(id);
                }
            }
            listed.Clear();
            foreach (ObjectivesData objective in CultSchema.AllObjectives(_cult.Owner)) if (objective != null) listed.Add(objective.ID);
            foreach (int id in new List<int>(_objectives.Keys))
            {
                if (listed.Contains(id)) continue;
                _objectives.Remove(id);
                _objectiveBytes.Remove(id);
            }
        }

        private readonly Dictionary<int, float> _retiredFollowers = new Dictionary<int, float>();

        private void SendOut()
        {
            if (_out == null) return;
            byte[] packet = _out.ToArray();
            _out = null;
            if (!Host) _sequence++;
            _send(packet, DeliveryMode.ReliableOrdered);
        }

        // ---------------- READING ----------------

        // Every packet of type PacketType.CultState, from either side.
        public void Handle(NetReader r)
        {
            uint schema = r.ReadUInt32();
            if (schema != CultSchema.Hash)
            {
                _runtime.ShowToast("Both players need the same game version.");
                return;
            }
            if (!Ready) return;
            uint stamp = r.ReadUInt32();
            IsApplying = true;
            try
            {
                while (r.HasMore)
                {
                    try { ReadOp(r, stamp); }
                    catch (FormatException ex) { _log.Warn($"[CULT] Skipped a malformed value: {ex.Message}"); }
                }
                if (_added.Count + _removed.Count + _changedCult.Count + _changedFollowers.Count + _changedStructures.Count + _objectiveLists.Count > 0)
                    using (Quiet()) RaiseEvents();
            }
            finally
            {
                IsApplying = false;
                _added.Clear();
                _removed.Clear();
                _changedCult.Clear();
                _changedFollowers.Clear();
                _changedStructures.Clear();
                _objectiveLists.Clear();
            }
            if (!Host) SendOut();
            else _handled = stamp;
        }

        private void ReadOp(NetReader r, uint stamp)
        {
            switch ((Op)r.ReadByte())
            {
                case Op.Field:
                {
                    var scope = (Scope)r.ReadByte();
                    int id = r.ReadInt32(), slot = r.ReadUInt16();
                    byte[] bytes = r.ReadBytes();
                    if (scope == Scope.Cult) ReadCult(slot, bytes, stamp);
                    else if (scope == Scope.Follower)
                    {
                        if (_followers.TryGetValue(id, out var follower) && Write(follower, scope, id, slot, bytes, stamp))
                            Note(_changedFollowers, follower.Owner, CultSchema.Follower.Slots[slot].Name);
                    }
                    else if (TryGetStructure(id, out var structure) && Write(structure, scope, id, slot, bytes, stamp))
                        Note(_changedStructures, id, CultSchema.Structure.Slots[slot].Name);
                    break;
                }
                case Op.Follower:
                    ReadFollower(CultSchema.Codec.Decode<FollowerInfo>(r.ReadBytes()));
                    break;
                case Op.Objective:
                    ReadObjective(CultSchema.Codec.Decode<ObjectivesData>(r.ReadBytes()));
                    break;
                case Op.Refresh:
                {
                    var scope = (Scope)r.ReadByte();
                    int id = r.ReadInt32(), slot = r.ReadUInt16();
                    if (!Host) break;
                    if (scope == Scope.Cult) _cult.MarkDue(slot);
                    else if (scope == Scope.Follower && _followers.TryGetValue(id, out var follower)) follower.MarkDue(slot);
                    else if (scope == Scope.Structure && _structures.TryGetValue(id, out var structure)) structure.MarkDue(slot);
                    break;
                }
                case Op.MetaData:
                    ReadMeta(CultSchema.Codec.Decode<MetaData>(r.ReadBytes()));
                    break;
                case Op.SkipToPhase:
                {
                    var phase = (DayPhase)r.ReadInt32();
                    if (Host && Enum.IsDefined(typeof(DayPhase), phase) && phase != DayPhase.None) SimulationManager.SkipToPhase(phase, null);
                    break;
                }
                default:
                    throw new System.IO.InvalidDataException("Unknown cult state entry");
            }
        }

        private bool Write<T>(RecordReplica<T> replica, Scope scope, int id, int slot, byte[] bytes, uint stamp)
        {
            if (Host) return replica.Merge(slot, bytes);
            Action<int, byte[]> send = null;
            if (_quiet.Depth == 0) send = (s, change) => WriteField(scope, id, s, change);
            return replica.Apply(slot, bytes, stamp, NextSequence, send);
        }

        private void ReadCult(int slot, byte[] bytes, uint stamp)
        {
            if (slot >= CultSchema.Cult.Slots.Length) return;
            string name = CultSchema.Cult.Slots[slot].Name;
            bool roster = _announced.ContainsKey(name);
            HashSet<int> before = roster ? new HashSet<int>(CultSchema.RosterIds(_cult.Owner, name)) : null;
            if (!Write(_cult, Scope.Cult, 0, slot, bytes, stamp)) return;
            _changedCult.Add(name);
            if (!roster) return;

            var after = new HashSet<int>(CultSchema.RosterIds(_cult.Owner, name));
            // The client knows what it just sent; the host's own additions still have to be announced.
            if (Host) foreach (int id in after) { if (!before.Contains(id)) _announced[name].Add(id); }
            else _announced[name] = after;
            if (!CultSchema.IsFollowerList(name))
            {
                foreach (int id in after)
                    if (!before.Contains(id) && FindObjective(id) is ObjectivesData objective) _objectiveLists[objective] = name;
                return;
            }
            if (!CultSchema.TryGetRoster(name, out RosterList list)) return;
            foreach (int id in after) if (!before.Contains(id) && FindFollower(id) is FollowerInfo info) _added.Add((list, info));
            foreach (int id in before) if (!after.Contains(id) && FindFollower(id) is FollowerInfo info) _removed.Add((list, info));
        }

        private bool TryGetStructure(int id, out RecordReplica<StructuresData> replica)
        {
            StructureBrain.TryFindBrainByID(in id, out StructureBrain brain);
            _seenStructures.Add(id);
            if (_structures.TryGetValue(id, out replica) && (brain == null || ReferenceEquals(replica.Owner, brain.Data))) return true;
            return false;
        }

        private void ReadFollower(FollowerInfo info)
        {
            if (info == null) return;
            if (_followers.TryGetValue(info.ID, out var known))
            {
                RecordCopy.Overwrite(known.Owner, info);
                info = known.Owner;
                Note(_changedFollowers, info, nameof(FollowerInfo._name));
            }
            Track(info);
        }

        private void ReadObjective(ObjectivesData objective)
        {
            if (objective == null) return;
            if (_objectives.TryGetValue(objective.ID, out ObjectivesData known) && known.GetType() == objective.GetType())
            {
                RecordCopy.Overwrite(known, objective);
                if (!_objectiveLists.ContainsKey(known)) _objectiveLists[known] = null;
                objective = known;
            }
            Track(objective);
            if (Host) _objectiveBytes.Remove(objective.ID); // Answer with the host's version.
        }

        private static void Note<K>(Dictionary<K, HashSet<string>> changes, K key, string field)
        {
            if (!changes.TryGetValue(key, out HashSet<string> fields)) changes[key] = fields = new HashSet<string>();
            fields.Add(field);
        }

        private void RaiseEvents()
        {
            foreach ((RosterList list, FollowerInfo info) in _removed.ToArray()) Guard(() => FollowerRemoved?.Invoke(list, info));
            foreach ((RosterList list, FollowerInfo info) in _added.ToArray()) Guard(() => FollowerAdded?.Invoke(list, info));
            foreach (var pair in new List<KeyValuePair<FollowerInfo, HashSet<string>>>(_changedFollowers)) Guard(() => FollowerChanged?.Invoke(pair.Key, pair.Value));
            foreach (var pair in new List<KeyValuePair<int, HashSet<string>>>(_changedStructures))
            {
                int id = pair.Key;
                if (StructureBrain.TryFindBrainByID(in id, out StructureBrain brain)) Guard(() => StructureChanged?.Invoke(brain, pair.Value));
            }
            CultViews.Refresh(_changedCult, _objectiveLists, Guard);
        }

        // One failing listener must not lose the rest of the update.
        private void Guard(Action action)
        {
            try { action(); }
            catch (Exception ex) { _log.Error($"[CULT] {ex}"); }
        }

        // ---------------- CLIENT SIDE EFFECTS ----------------

        // Client: DataManager changes made inside the scope come from a replay of something the host already did,
        // so they are not sent to the host. The host's values overwrite them. No effect on the host.
        public IDisposable Quiet()
        {
            if (Host || !Ready) return null;
            if (_quiet.Depth++ == 0) CollectAll(!InDungeon);
            return _quiet;
        }

        private static bool InDungeon => LocationManager.LocationIsDungeon(PlayerFarming.Location);

        private void DiscardLocal()
        {
            var slots = new List<int>();
            _cult.Discard(slots);
            Request(Scope.Cult, 0, slots);
            if (InDungeon && _quiet.Active) return;
            foreach (var pair in _followers)
            {
                pair.Value.Discard(slots);
                Request(Scope.Follower, pair.Key, slots);
            }
            foreach (var pair in _structures)
            {
                pair.Value.Discard(slots);
                Request(Scope.Structure, pair.Key, slots);
            }
        }

        private void Request(Scope scope, int id, List<int> slots)
        {
            foreach (int slot in slots)
            {
                NetWriter w = Out();
                w.WriteByte((byte)Op.Refresh);
                w.WriteByte((byte)scope);
                w.WriteInt32(id);
                w.WriteUInt16((ushort)slot);
            }
            slots.Clear();
        }

        private sealed class QuietScope : IDisposable
        {
            private readonly CultStateSyncService _owner;
            public int Depth;
            public bool Active;
            public QuietScope(CultStateSyncService owner) => _owner = owner;

            public void Dispose()
            {
                if (Depth == 0 || --Depth > 0 || !_owner.Ready) return;
                Active = true;
                try { _owner.DiscardLocal(); }
                finally { Active = false; }
            }
        }

        // Client: sleeping skips time, and only the host's time is real.
        internal void OnSkipToPhase(DayPhase phase)
        {
            if (Host || !Ready) return;
            NetWriter w = Out();
            w.WriteByte((byte)Op.SkipToPhase);
            w.WriteInt32((int)phase);
            SendOut();
        }
    }
}
