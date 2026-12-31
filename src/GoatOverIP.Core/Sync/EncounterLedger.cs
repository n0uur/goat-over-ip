using System;
using System.Collections.Generic;
using GoatOverIP.Core.Net;

namespace GoatOverIP.Core.Sync
{
    public enum HitDecision : byte
    {
        Ignore,
        Damage,
        Kill
    }

    // Client: which of the host's enemies exist here and what may still happen to them.
    public sealed class EnemyLedger
    {
        private sealed class Entry
        {
            public uint LastHit;
            public bool Dead;
        }

        private readonly Dictionary<int, Entry> _entries = new Dictionary<int, Entry>();
        // Ids are never reused within a room, so a late spawn or hit cannot bring one back.
        private readonly HashSet<int> _gone = new HashSet<int>();
        private uint _lastMotion;

        public uint Room { get; private set; }
        public bool HasRoster { get; private set; }

        // The local player stands in another room now. Everything known belongs to the old one.
        public bool EnterRoom(uint room)
        {
            if (room == Room) return false;
            Clear();
            Room = room;
            return true;
        }

        public void Clear()
        {
            Room = 0;
            HasRoster = false;
            _lastMotion = 0;
            _entries.Clear();
            _gone.Clear();
        }

        // A full list replaces what was known; dead and removed enemies stay that way.
        public bool BeginRoster(uint room)
        {
            if (room != Room || room == 0) return false;
            HasRoster = true;
            return true;
        }

        public bool Accepts(uint room) => HasRoster && room == Room;

        public bool AcceptsMotion(uint room, uint sequence)
        {
            if (!Accepts(room) || unchecked((int)(sequence - _lastMotion)) < 0) return false;
            _lastMotion = sequence;
            return true;
        }

        // True when the enemy still has to be bound or created.
        public bool Admit(int id)
        {
            if (_gone.Contains(id) || _entries.ContainsKey(id)) return false;
            _entries.Add(id, new Entry());
            return true;
        }

        public bool IsAlive(int id) => _entries.TryGetValue(id, out Entry entry) && !entry.Dead;

        public HitDecision Hit(int id, uint sequence, bool died)
        {
            if (!_entries.TryGetValue(id, out Entry entry) || entry.Dead || sequence <= entry.LastHit) return HitDecision.Ignore;
            entry.LastHit = sequence;
            entry.Dead = died;
            return died ? HitDecision.Kill : HitDecision.Damage;
        }

        // True when a living copy has to be taken away without dying.
        public bool Remove(int id)
        {
            bool alive = IsAlive(id);
            _entries.Remove(id);
            _gone.Add(id);
            return alive;
        }

        // The local object of a known enemy was lost. The next roster may bind it again.
        public void Forget(int id)
        {
            if (IsAlive(id)) _entries.Remove(id);
        }

        public List<int> Known() => new List<int>(_entries.Keys);
    }

    // Client: enemies that died here and whose bodies the native death should clear away. When the host's body is gone
    // and ours still stands after a grace period, the native death got stuck.
    public sealed class CorpseWatch
    {
        private readonly float _grace;
        // Id to the time its body has to be gone by; infinite while the host still shows one.
        private readonly Dictionary<int, float> _deadlines = new Dictionary<int, float>();

        public CorpseWatch(float grace) => _grace = grace;

        public void Died(int id) => _deadlines[id] = float.PositiveInfinity;

        public void HostLost(int id, float now)
        {
            if (_deadlines.TryGetValue(id, out float deadline) && float.IsPositiveInfinity(deadline)) _deadlines[id] = now + _grace;
        }

        // Bodies that are overdue. Each is reported once.
        public List<int> TakeOverdue(float now)
        {
            var overdue = new List<int>();
            foreach (var pair in _deadlines)
                if (now >= pair.Value) overdue.Add(pair.Key);
            foreach (int id in overdue) _deadlines.Remove(id);
            return overdue;
        }

        public void Forget(int id) => _deadlines.Remove(id);
        public void Clear() => _deadlines.Clear();
    }

    public struct LocalEnemy
    {
        public string Name;
        public string Path;
        public float X;
        public float Y;
    }

    public sealed class EnemyBinding
    {
        // Index in the host list to index in the local list.
        public readonly Dictionary<int, int> Matches = new Dictionary<int, int>();
        // Host list indices with no local copy.
        public readonly List<int> Missing = new List<int>();
        // Local indices the host does not have.
        public readonly List<int> Extra = new List<int>();
    }

    public static class EnemyBinder
    {
        public static EnemyBinding Bind(IReadOnlyList<EnemyDescriptor> host, IReadOnlyList<LocalEnemy> local, float maxDistance)
        {
            EnemyBinding result = new EnemyBinding();
            bool[] taken = new bool[local.Count];

            // Both rooms were built from the same seed: the same place and prefab is the same enemy, wherever it walked.
            for (int h = 0; h < host.Count; h++)
            {
                if (string.IsNullOrEmpty(host[h].Path)) continue;
                for (int l = 0; l < local.Count; l++)
                {
                    if (taken[l] || local[l].Path != host[h].Path || local[l].Name != host[h].Name) continue;
                    taken[l] = true;
                    result.Matches.Add(h, l);
                    break;
                }
            }

            // The rest pairs up by prefab, closest pair first, so that neither list order nor a crowd swaps two of them.
            var pairs = new List<(float Distance, int Host, int Local)>();
            for (int h = 0; h < host.Count; h++)
            {
                if (result.Matches.ContainsKey(h)) continue;
                for (int l = 0; l < local.Count; l++)
                {
                    if (taken[l] || local[l].Name != host[h].Name) continue;
                    float dx = local[l].X - host[h].X, dy = local[l].Y - host[h].Y;
                    float distance = (float)Math.Sqrt(dx * dx + dy * dy);
                    if (distance <= maxDistance) pairs.Add((distance, h, l));
                }
            }
            pairs.Sort((a, b) =>
            {
                int order = a.Distance.CompareTo(b.Distance);
                if (order == 0) order = a.Host.CompareTo(b.Host);
                return order != 0 ? order : a.Local.CompareTo(b.Local);
            });
            foreach (var pair in pairs)
            {
                if (taken[pair.Local] || result.Matches.ContainsKey(pair.Host)) continue;
                taken[pair.Local] = true;
                result.Matches.Add(pair.Host, pair.Local);
            }

            for (int h = 0; h < host.Count; h++)
                if (!result.Matches.ContainsKey(h)) result.Missing.Add(h);
            for (int l = 0; l < local.Count; l++)
                if (!taken[l]) result.Extra.Add(l);
            return result;
        }
    }

    // Host: who killed what. The first confirmed kill stands.
    public sealed class KillCredits
    {
        private readonly Dictionary<int, HitSource> _kills = new Dictionary<int, HitSource>();

        public bool Confirm(int id, HitSource killer)
        {
            if (_kills.ContainsKey(id)) return false;
            _kills.Add(id, killer);
            return true;
        }

        public bool IsDead(int id) => _kills.ContainsKey(id);
        public HitSource KillerOf(int id) => _kills.TryGetValue(id, out HitSource killer) ? killer : HitSource.Nobody;
        public void Clear() => _kills.Clear();
    }

    // Wave progress of one room. Rounds only move forward and end once.
    public sealed class RoundProgress
    {
        public int Round { get; private set; } = -1;
        public bool Completed { get; private set; }

        public bool Start(int round)
        {
            if (Completed || round <= Round) return false;
            Round = round;
            return true;
        }

        public bool Complete()
        {
            if (Completed) return false;
            Completed = true;
            return true;
        }
    }

    public enum FallOutcome : byte
    {
        // Already down, or the run is over.
        Ignored,
        Down,
        // The player gets up again by themselves (The Deal).
        SelfRevive,
        // Nobody is left standing.
        RunOver
    }

    // Host: who is on the ground. Decides between a knockout and the end of the run when both fall at once.
    public sealed class KnockoutArbiter
    {
        private readonly bool[] _down = new bool[ProtocolConstants.MaxPlayers];

        public bool RunIsOver { get; private set; }
        public bool IsDown(byte player) => player < _down.Length && _down[player];

        public FallOutcome Fall(byte player, bool canReviveSelf)
        {
            if (player >= _down.Length || RunIsOver || _down[player]) return FallOutcome.Ignored;
            bool alone = true;
            for (int i = 0; i < _down.Length; i++)
                if (i != player && !_down[i]) alone = false;
            if (alone && canReviveSelf) return FallOutcome.SelfRevive;
            _down[player] = true;
            if (!alone) return FallOutcome.Down;
            RunIsOver = true;
            return FallOutcome.RunOver;
        }

        public bool Revive(byte reviver, byte target)
        {
            if (RunIsOver || reviver == target || reviver >= _down.Length || !IsDown(target) || _down[reviver]) return false;
            _down[target] = false;
            return true;
        }

        // Woken by the game itself: the room was cleared or a heart was picked up.
        public void Rise(byte player)
        {
            if (!RunIsOver && player < _down.Length) _down[player] = false;
        }

        public void Clear()
        {
            RunIsOver = false;
            Array.Clear(_down, 0, _down.Length);
        }
    }
}
