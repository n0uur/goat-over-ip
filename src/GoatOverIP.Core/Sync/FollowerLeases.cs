using System;
using System.Collections.Generic;

namespace GoatOverIP.Core.Sync
{
    [Flags]
    public enum FollowerLease : byte { None = 0, Talk = 1, Hold = 2 }

    // Host only. A follower one player deals with stands still in the host's cult and ignores the other player's orders.
    public sealed class FollowerLeases
    {
        private readonly struct Entry
        {
            public readonly byte Player;
            public readonly FollowerLease Kinds;
            public Entry(byte player, FollowerLease kinds)
            {
                Player = player;
                Kinds = kinds;
            }
        }

        private readonly Dictionary<int, Entry> _entries = new Dictionary<int, Entry>();

        public bool Any => _entries.Count > 0;
        public bool Contains(int id) => _entries.ContainsKey(id);

        public bool Blocks(int id, byte player) => _entries.TryGetValue(id, out Entry entry) && entry.Player != player;

        public bool Has(int id, byte player, FollowerLease kind) =>
            _entries.TryGetValue(id, out Entry entry) && entry.Player == player && (entry.Kinds & kind) != 0;

        public bool Acquire(int id, byte player, FollowerLease kind)
        {
            if (Blocks(id, player)) return false;
            _entries.TryGetValue(id, out Entry entry);
            _entries[id] = new Entry(player, entry.Kinds | kind);
            return true;
        }

        // True when nothing keeps the follower any more.
        public bool Release(int id, byte player, FollowerLease kind)
        {
            if (!_entries.TryGetValue(id, out Entry entry) || entry.Player != player) return false;
            FollowerLease left = entry.Kinds & ~kind;
            if (left != FollowerLease.None)
            {
                _entries[id] = new Entry(player, left);
                return false;
            }
            _entries.Remove(id);
            return true;
        }

        public List<int> ReleaseAll(byte player)
        {
            var released = new List<int>();
            foreach (KeyValuePair<int, Entry> pair in _entries)
                if (pair.Value.Player == player) released.Add(pair.Key);
            foreach (int id in released) _entries.Remove(id);
            return released;
        }

        public void Forget(int id) => _entries.Remove(id);
        public void Clear() => _entries.Clear();
    }
}
