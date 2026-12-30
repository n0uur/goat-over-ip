using System.Collections.Generic;
using GoatOverIP.Core.Net;

namespace GoatOverIP.Core.Sync
{
    /// <summary>
    /// Host-side progress of work both players and followers can do: chopping, mining, picking, building.
    /// Every hit is counted here one after the other, so exactly one hit finishes the work.
    /// </summary>
    public sealed class SharedWork
    {
        // Crops only exist where the base is on screen. Work on them is counted here while the host is elsewhere.
        private readonly Dictionary<int, float> _unseen = new Dictionary<int, float>();

        public static StructureWorkOutcome Hit(ref float progress, float amount, float required)
        {
            if (progress >= required) return StructureWorkOutcome.Gone;
            progress += amount;
            return progress >= required ? StructureWorkOutcome.Finished : StructureWorkOutcome.Progress;
        }

        public StructureWorkOutcome HitUnseen(int id, bool standing, float amount, float required, out float progress)
        {
            progress = 0f;
            if (!standing)
            {
                _unseen.Remove(id);
                return StructureWorkOutcome.Gone;
            }
            _unseen.TryGetValue(id, out progress);
            StructureWorkOutcome outcome = Hit(ref progress, amount, required);
            if (outcome == StructureWorkOutcome.Progress) _unseen[id] = progress;
            else _unseen.Remove(id);
            return outcome;
        }

        public void Clear() => _unseen.Clear();
    }

    /// <summary>
    /// The client's hits that the host has not counted yet. The client never writes progress itself, it only shows
    /// what the host's number will be once these arrive.
    /// </summary>
    public sealed class WorkPrediction<T> where T : class
    {
        private struct Swing
        {
            public T Target;
            public float Amount;
        }

        private readonly Dictionary<int, Swing> _open = new Dictionary<int, Swing>();
        private int _sequence;

        public int Add(T target, float amount)
        {
            _open[++_sequence] = new Swing { Target = target, Amount = amount };
            return _sequence;
        }

        public bool Take(int sequence, out T target)
        {
            bool known = _open.TryGetValue(sequence, out Swing swing);
            _open.Remove(sequence);
            target = swing.Target;
            return known;
        }

        public float Waiting(T target)
        {
            float amount = 0f;
            foreach (Swing swing in _open.Values) if (ReferenceEquals(swing.Target, target)) amount += swing.Amount;
            return amount;
        }

        public void Clear() => _open.Clear();
    }
}
