using System.IO;

namespace GoatOverIP.Core.Net
{
    public enum SharedChoiceKind : byte
    {
        /// <summary>One player opened a choice of two cards.</summary>
        Open = 1,
        /// <summary>The choosing player highlights another card.</summary>
        Highlight = 2,
        /// <summary>The watching player asks for a card.</summary>
        Ask = 3,
        /// <summary>The choice is over: a card was taken, or the screen was closed without one.</summary>
        Close = 4,
        /// <summary>One player looks at a weapon, curse or relic on offer.</summary>
        Look = 5,
        LookAway = 6,
        /// <summary>One player closed a menu that a shared scene opened for both. Id says which.</summary>
        MenuClosed = 7
    }

    /// <summary>A weapon, curse or relic as its native prompt shows it.</summary>
    public struct GearLook
    {
        public bool Relic;
        /// <summary>An EquipmentType, or a RelicType when Relic is set.</summary>
        public int Item;
        public int Level;
        public float Damage;
        public float Speed;
    }

    /// <summary>Screens that both players should see while one of them decides.</summary>
    public struct SharedChoiceMessage
    {
        public const int NoCard = -1;

        public SharedChoiceKind Kind;
        /// <summary>Counted by the choosing player, so that late messages cannot touch the next choice.</summary>
        public int Id;
        /// <summary>0, 1 or NoCard.</summary>
        public int Index;
        public WeaponRoomScope Scope;
        public LootCard First;
        public LootCard Second;
        public GearLook Gear;

        public byte[] Serialize()
        {
            NetWriter w = new NetWriter(PacketType.SharedChoice, 64);
            w.WriteByte((byte)Kind);
            switch (Kind)
            {
                case SharedChoiceKind.Open:
                    w.WriteInt32(Id);
                    WriteIndex(w, Index);
                    Scope.WriteTo(w);
                    w.WriteInt32(First.Card);
                    w.WriteInt32(First.Upgrade);
                    w.WriteInt32(Second.Card);
                    w.WriteInt32(Second.Upgrade);
                    break;
                case SharedChoiceKind.Highlight:
                case SharedChoiceKind.Ask:
                case SharedChoiceKind.Close:
                    w.WriteInt32(Id);
                    WriteIndex(w, Index);
                    break;
                case SharedChoiceKind.MenuClosed:
                    w.WriteInt32(Id);
                    break;
                case SharedChoiceKind.Look:
                    Scope.WriteTo(w);
                    w.WriteBool(Gear.Relic);
                    w.WriteInt32(Gear.Item);
                    w.WriteInt32(Gear.Level);
                    w.WriteSingle(Gear.Damage);
                    w.WriteSingle(Gear.Speed);
                    break;
            }
            return w.ToArray();
        }

        /// <summary>Reads everything after the packet type.</summary>
        public static SharedChoiceMessage ReadFrom(NetReader r)
        {
            SharedChoiceMessage message = new SharedChoiceMessage { Kind = (SharedChoiceKind)r.ReadByte(), Index = NoCard };
            switch (message.Kind)
            {
                case SharedChoiceKind.Open:
                    message.Id = r.ReadInt32();
                    message.Index = ReadIndex(r);
                    message.Scope = WeaponRoomScope.ReadFrom(r);
                    message.First = new LootCard(r.ReadInt32(), r.ReadInt32());
                    message.Second = new LootCard(r.ReadInt32(), r.ReadInt32());
                    break;
                case SharedChoiceKind.Highlight:
                case SharedChoiceKind.Ask:
                case SharedChoiceKind.Close:
                    message.Id = r.ReadInt32();
                    message.Index = ReadIndex(r);
                    break;
                case SharedChoiceKind.Look:
                    message.Scope = WeaponRoomScope.ReadFrom(r);
                    message.Gear = new GearLook
                    {
                        Relic = r.ReadBool(),
                        Item = r.ReadInt32(),
                        Level = r.ReadInt32(),
                        Damage = r.ReadSingle(),
                        Speed = r.ReadSingle()
                    };
                    break;
                case SharedChoiceKind.LookAway:
                    break;
                case SharedChoiceKind.MenuClosed:
                    message.Id = r.ReadInt32();
                    break;
                default:
                    throw new InvalidDataException($"Invalid shared choice message: {message.Kind}");
            }
            return message;
        }

        private static void WriteIndex(NetWriter w, int index) => w.WriteByte((byte)(index + 1));

        private static int ReadIndex(NetReader r)
        {
            int index = r.ReadByte() - 1;
            if (index > 1) throw new InvalidDataException($"Invalid card index: {index}");
            return index;
        }
    }
}
