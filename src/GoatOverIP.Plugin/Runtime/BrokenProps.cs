using System.Collections.Generic;
using GoatOverIP.Core.Net;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // Grass, pots and crates broken in the rooms of this run. The game of somebody who joins later builds its rooms anew, with all of them
    // standing. The host keeps the list and sends it once for each room a guest gets to; there they break unheard and leave nothing.
    internal sealed class BrokenProps
    {
        private struct Entry
        {
            public string Name;
            public Vector3 Place;
        }

        // Props appear while a room is already being shown.
        private const float Patience = 12f, Interval = 0.25f, SamePlace = 0.05f, Nearby = 0.3f;

        private readonly MultiplayerRuntime _runtime;
        private readonly Dictionary<EncounterScope, List<Entry>> _rooms = new Dictionary<EncounterScope, List<Entry>>();
        private readonly HashSet<EncounterScope> _told = new HashSet<EncounterScope>();
        private readonly List<Entry> _pending = new List<Entry>();
        // Broken by the partner a moment before they appeared here.
        private readonly List<Entry> _early = new List<Entry>();
        private uint _earlyRoom;
        private float _earlyUntil, _nextEarly;
        private uint _pendingRoom;
        private float _until, _next;
        private int _cleared;

        /// <summary>Whatever breaks now makes no sound.</summary>
        internal static bool IsSilent { get; private set; }

        internal BrokenProps(MultiplayerRuntime runtime)
        {
            _runtime = runtime;
            Health.OnDieAny += OnBroken;
        }

        private void OnBroken(Health prop)
        {
            if (!_runtime.Session.IsHost || !EncounterSyncService.InDungeon || prop.team != Health.Team.Neutral || prop.isPlayer || _runtime.EncounterSync.IsWeapon(prop) ||
                !EncounterSyncService.TryGetScope(out EncounterScope room)) return;
            foreach (EncounterScope known in _rooms.Keys)
            {
                if (known.Seed == room.Seed && known.Location == room.Location && known.Floor == room.Floor) break;
                // Another floor or run.
                _rooms.Clear();
                _told.Clear();
                break;
            }
            if (!_rooms.TryGetValue(room, out List<Entry> broken)) _rooms[room] = broken = new List<Entry>();
            broken.Add(new Entry { Name = EncounterValues.PlainName(prop.name), Place = prop.transform.position });
        }

        /// <summary>Host: a guest was let in, and knows nothing yet.</summary>
        internal void Forget() => _told.Clear();

        /// <summary>Host: the guest stands in this room now.</summary>
        internal void Tell(EncounterScope room)
        {
            if (!_told.Add(room) || !_rooms.TryGetValue(room, out List<Entry> broken)) return;
            NetWriter w = _runtime.EncounterSync.Begin(EncounterMessage.BrokenProps, 8 + broken.Count * 40);
            int count = Mathf.Min(broken.Count, ushort.MaxValue);
            w.WriteUInt16((ushort)count);
            for (int i = 0; i < count; i++)
            {
                w.WriteString(broken[i].Name);
                EncounterValues.Write(w, broken[i].Place);
            }
            _runtime.EncounterSync.Send(w);
        }

        internal void Receive(NetReader r)
        {
            _pending.Clear();
            int count = EncounterPackets.ReadCount(r, 13);
            for (int i = 0; i < count; i++) _pending.Add(new Entry { Name = r.ReadString(), Place = EncounterValues.ReadVector3(r) });
            _pendingRoom = _runtime.EncounterSync.Room;
            _until = Time.unscaledTime + Patience;
            _next = _cleared = 0;
        }

        /// <summary>The partner broke something that is not here, or not yet.</summary>
        internal void NotHere(string name, Vector3 place)
        {
            uint room = _runtime.EncounterSync.Room;
            if (room != _earlyRoom) _early.Clear();
            _earlyRoom = room;
            _earlyUntil = Time.unscaledTime + Patience;
            _early.Add(new Entry { Name = name, Place = place });
        }

        private void TickEarly()
        {
            if (_early.Count == 0 || Time.unscaledTime < _nextEarly) return;
            _nextEarly = Time.unscaledTime + Interval;
            if (_runtime.EncounterSync.Room != _earlyRoom || Time.unscaledTime > _earlyUntil)
            {
                _early.Clear();
                return;
            }
            for (int i = _early.Count - 1; i >= 0; i--)
            {
                Health prop = Find(_early[i], SamePlace);
                if (prop == null) continue;
                _early.RemoveAt(i);
                Break(prop);
                _runtime.Log.Info($"[ENCOUNTER] {prop.name} had been broken before it appeared here.");
            }
        }

        internal void Tick()
        {
            TickEarly();
            if (_pending.Count == 0 || Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + Interval;
            uint room = _runtime.EncounterSync.Room;
            // A neighbour of the same kind may be there earlier than the one that is meant.
            float reach = Time.unscaledTime < _until ? SamePlace : Nearby;
            if (room == _pendingRoom)
                for (int i = _pending.Count - 1; i >= 0; i--)
                {
                    Health prop = Find(_pending[i], reach);
                    if (prop == null) continue;
                    _pending.RemoveAt(i);
                    _cleared++;
                    Break(prop);
                }
            if (_pending.Count > 0 && room == _pendingRoom && Time.unscaledTime < _until) return;
            _runtime.Log.Info($"[ENCOUNTER] {_cleared} props had been broken before this player came, {_pending.Count} of them are not here.");
            _pending.Clear();
        }

        private static Health Find(in Entry entry, float best)
        {
            Health found = null;
            foreach (Health prop in Health.neutralTeam)
            {
                if (prop == null || prop.HP <= 0f || !prop.gameObject.activeInHierarchy) continue;
                float distance = Vector2.Distance(prop.transform.position, entry.Place);
                if (distance >= best || EncounterValues.PlainName(prop.name) != entry.Name) continue;
                best = distance;
                found = prop;
            }
            return found;
        }

        private void Break(Health prop)
        {
            // Bombs and the like would go off again.
            foreach (MonoBehaviour part in prop.GetComponentsInParent<MonoBehaviour>())
                if (part != null && part.GetType().Name.StartsWith("Trap", System.StringComparison.Ordinal))
                {
                    prop.gameObject.SetActive(false);
                    return;
                }
            IsSilent = true;
            try { _runtime.CombatSync.BreakForPartner(prop); }
            finally { IsSilent = false; }
        }
    }
}
