using System;
using System.Collections.Generic;

namespace GoatOverIP.Core.Sync
{
    // Tracks one replicated object on one machine.
    //
    // The host broadcasts values that changed and always answers a client change with the resulting value.
    // The client numbers its changes; the host reports the last number it has handled. While a client
    // change is on its way, older host values for that field are ignored, because the answer will follow.
    // Both machines therefore end on the host's value without undoing the player's action in between.
    public sealed class RecordReplica<T>
    {
        private readonly RecordSchema<T> _schema;
        private readonly object[] _shadow;
        private readonly bool[] _due;
        private readonly uint[] _sentAt;

        public T Owner { get; }

        public RecordReplica(RecordSchema<T> schema, T owner)
        {
            _schema = schema;
            Owner = owner;
            _shadow = new object[schema.Slots.Length];
            _due = new bool[_shadow.Length];
            _sentAt = new uint[_shadow.Length];
            for (int i = 0; i < _shadow.Length; i++) _shadow[i] = schema.Slots[i].Capture(owner);
        }

        public int SlotCount => _shadow.Length;

        // ---------------- HOST ----------------

        public void MarkAllDue()
        {
            for (int i = 0; i < _due.Length; i++) _due[i] = true;
        }

        public void MarkDue(int slot)
        {
            if (slot >= 0 && slot < _due.Length) _due[slot] = true;
        }

        public void CollectValues(Action<int, byte[]> send, int from = 0, int count = int.MaxValue)
        {
            int end = (int)Math.Min(_shadow.Length, (long)from + count);
            for (int i = from; i < end; i++)
            {
                StateSlot<T> slot = _schema.Slots[i];
                if (!_due[i] && !slot.Changed(Owner, _shadow[i])) continue;
                _due[i] = false;
                _shadow[i] = slot.Capture(Owner);
                send(i, slot.WriteValue(Owner));
            }
        }

        public bool Merge(int slot, byte[] change)
        {
            if (slot < 0 || slot >= _shadow.Length) return false;
            // Answer even when the change was refused, or the client would keep its own value.
            _due[slot] = true;
            _schema.Slots[slot].MergeChange(Owner, change);
            return true;
        }

        // ---------------- CLIENT ----------------

        public void CollectChanges(uint sequence, Action<int, byte[]> send, int from = 0, int count = int.MaxValue)
        {
            int end = (int)Math.Min(_shadow.Length, (long)from + count);
            for (int i = from; i < end; i++) CollectChange(i, sequence, send);
        }

        private bool CollectChange(int i, uint sequence, Action<int, byte[]> send)
        {
            StateSlot<T> slot = _schema.Slots[i];
            if (!slot.Changed(Owner, _shadow[i])) return false;
            byte[] change = slot.WriteChange(Owner, _shadow[i]);
            _shadow[i] = slot.Capture(Owner);
            _sentAt[i] = sequence;
            send(i, change);
            return true;
        }

        // Returns whether the value was written. A local change nobody has collected yet is sent first.
        // With no sender, local changes are a replay and give way to the host's value.
        public bool Apply(int slot, byte[] value, uint handled, uint nextSequence, Action<int, byte[]> send)
        {
            if (slot < 0 || slot >= _shadow.Length) return false;
            if ((send != null && CollectChange(slot, nextSequence, send)) || (_sentAt[slot] != 0 && unchecked((int)(_sentAt[slot] - handled)) > 0)) return false;
            _sentAt[slot] = 0;
            _schema.Slots[slot].ReadValue(Owner, value);
            _shadow[slot] = _schema.Slots[slot].Capture(Owner);
            return true;
        }

        // Local values that did not come from the player are not reported; the host's values are requested instead.
        public void Discard(List<int> refresh, int from = 0, int count = int.MaxValue)
        {
            int end = (int)Math.Min(_shadow.Length, (long)from + count);
            for (int i = from; i < end; i++)
            {
                if (!_schema.Slots[i].Changed(Owner, _shadow[i])) continue;
                _shadow[i] = _schema.Slots[i].Capture(Owner);
                refresh.Add(i);
            }
        }
    }
}
