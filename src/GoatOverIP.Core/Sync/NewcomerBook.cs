using System.Collections.Generic;
using GoatOverIP.Core.Net;

namespace GoatOverIP.Core.Sync
{
    // Host only. Decides who welcomes which waiting newcomer, so nobody can join the cult twice or get lost.
    public sealed class NewcomerBook
    {
        private sealed class Entry
        {
            public byte Owner = NewcomerState.Free;
            public bool Finishing;
            // In the cult already; the waiting list may still name them until the change has travelled.
            public bool Joined;
        }

        private readonly Dictionary<int, Entry> _entries = new Dictionary<int, Entry>();
        private readonly List<int> _order = new List<int>();
        private readonly List<int> _gone = new List<int>();

        // The current waiting list, oldest first. True when what players see changed.
        public bool Observe(IReadOnlyList<int> waiting)
        {
            bool changed = false;
            foreach (int id in _entries.Keys)
                if (!Contains(waiting, id)) _gone.Add(id);
            foreach (int id in _gone)
            {
                changed |= !_entries[id].Joined;
                _entries.Remove(id);
            }
            _gone.Clear();

            for (int i = 0; i < waiting.Count; i++)
            {
                if (_entries.ContainsKey(waiting[i])) continue;
                _entries[waiting[i]] = new Entry();
                changed = true;
            }
            if (!changed) return false;
            _order.Clear();
            for (int i = 0; i < waiting.Count; i++)
                if (!_order.Contains(waiting[i])) _order.Add(waiting[i]);
            return true;
        }

        public NewcomerOutcome Claim(int id, byte player)
        {
            if (!_entries.TryGetValue(id, out Entry entry) || entry.Joined) return NewcomerOutcome.Gone;
            if (entry.Owner != NewcomerState.Free && entry.Owner != player) return NewcomerOutcome.Busy;
            entry.Owner = player;
            return NewcomerOutcome.Granted;
        }

        // The player confirmed name and looks; the welcome animation is playing.
        public bool Finish(int id, byte player)
        {
            if (!Owns(id, player, out Entry entry) || entry.Finishing) return false;
            entry.Finishing = true;
            return true;
        }

        // True exactly once per newcomer, and only for the player who holds the claim.
        public bool Commit(int id, byte player)
        {
            if (!Owns(id, player, out Entry entry)) return false;
            entry.Joined = true;
            entry.Owner = NewcomerState.Free;
            entry.Finishing = false;
            return true;
        }

        public bool Release(int id, byte player)
        {
            if (!Owns(id, player, out Entry entry)) return false;
            entry.Owner = NewcomerState.Free;
            entry.Finishing = false;
            return true;
        }

        // The player left. Returns the newcomers who wait for somebody else again.
        public List<int> ReleaseAll(byte player)
        {
            var released = new List<int>();
            foreach (int id in _order)
                if (Release(id, player)) released.Add(id);
            return released;
        }

        public List<NewcomerState> Snapshot()
        {
            var states = new List<NewcomerState>(_order.Count);
            foreach (int id in _order)
            {
                if (!_entries.TryGetValue(id, out Entry entry) || entry.Joined) continue;
                states.Add(new NewcomerState { Id = id, Owner = entry.Owner, Finishing = entry.Finishing });
            }
            return states;
        }

        public void Clear()
        {
            _entries.Clear();
            _order.Clear();
        }

        private bool Owns(int id, byte player, out Entry entry) =>
            _entries.TryGetValue(id, out entry) && !entry.Joined && entry.Owner == player;

        private static bool Contains(IReadOnlyList<int> list, int id)
        {
            for (int i = 0; i < list.Count; i++)
                if (list[i] == id) return true;
            return false;
        }
    }
}
