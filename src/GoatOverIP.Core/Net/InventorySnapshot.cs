using System;
using System.IO;

namespace GoatOverIP.Core.Net
{
    // Keep the crusade loot ledger separate from the cult bag, even for identical item types.
    public readonly struct InventoryRow
    {
        public readonly int Type, Quantity, Reserved;
        public readonly bool Dungeon;
        // What the host's player just gained or spent, to tell the other one. The quantity includes it already.
        public readonly int Change;

        public InventoryRow(int type, int quantity, int reserved, bool dungeon, int change = 0)
        {
            Change = change;
            Type = type;
            Quantity = quantity;
            Reserved = reserved;
            Dungeon = dungeon;
        }

        public void Write(NetWriter writer)
        {
            writer.WriteInt32(Type);
            writer.WriteInt32(Quantity);
            writer.WriteInt32(Reserved);
            writer.WriteBool(Dungeon);
            writer.WriteInt32(Change);
        }
    }

    public static class InventorySnapshot
    {
        private const int RowSize = 17;

        public static bool CanApply(int quantity, int reserved, int delta, int reserveDelta)
        {
            long next = (long)quantity + delta;
            long held = (long)reserved + reserveDelta;
            return next >= 0 && next <= int.MaxValue && held >= 0 && held <= next;
        }

        public static NetWriter Begin(bool full, int count, int souls, int stones, int points)
        {
            var w = new NetWriter(PacketType.InventorySync, 18 + count * RowSize);
            w.WriteBool(full);
            w.WriteInt32(souls);
            w.WriteInt32(stones);
            w.WriteInt32(points);
            w.WriteInt32(count);
            return w;
        }

        public static void Apply(NetReader r, Action<bool, int, int, int> begin, Action<InventoryRow> apply)
        {
            bool full = r.ReadBool();
            int souls = r.ReadInt32(), stones = r.ReadInt32(), points = r.ReadInt32();
            int count = r.ReadInt32();
            // A short snapshot must not clear the live inventory.
            if (count < 0 || (long)count * RowSize != r.Remaining) throw new InvalidDataException("Incomplete inventory snapshot");
            begin(full, souls, stones, points);
            for (int i = 0; i < count; ++i)
                apply(new InventoryRow(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadBool(), r.ReadInt32()));
        }
    }
}
