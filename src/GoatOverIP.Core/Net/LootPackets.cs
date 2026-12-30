using System;
using System.Collections.Generic;
using System.IO;

namespace GoatOverIP.Core.Net
{
    public enum LootMessage : byte
    {
        Enter = 1,
        Spawn = 2,
        Claim = 3,
        ClaimResult = 4,
        Taken = 5,
        Gone = 6,
        Magnet = 7,
        Settled = 8,
        PlaceClaim = 9,
        PlaceResult = 10,
        PlaceTaken = 11,
        ChestOpened = 12,
        ShopSlot = 13,
        Gamble = 14,
        Trinkets = 15,
        TrinketGift = 16,
        RelicUsed = 17,
        RelicEnemy = 18
    }

    public enum LootOutcome : byte
    {
        Granted = 0,
        AlreadyTaken = 1,
        Unknown = 2,
        TooFar = 3,
        CannotAfford = 4
    }

    [Flags]
    public enum LootFlags : ushort
    {
        None = 0,
        Soul = 1,
        GiveXp = 2,
        Simulated = 4,
        MagnetToPlayer = 8,
        CanStopFollowing = 16,
        AddToInventory = 32,
        DisableSeparation = 64,
        AutoInteract = 128,
        BodyDisabled = 256,
        /// <summary>The native MagnetToPlayer() of the item's own class was called on it.</summary>
        FliesToPlayer = 512,
        /// <summary>Pays through its own interaction, not through the pickup.</summary>
        HasInteraction = 1024
    }

    /// <summary>One item or fervour orb lying in the world, with everything needed to spawn the same one.</summary>
    public struct LootItem
    {
        public const int MaxExtras = 12;

        /// <summary>Positive when the host spawned it, negative when the client did.</summary>
        public int Id;
        public LootFlags Flags;
        public string Prefab;
        /// <summary>InventoryItem.ITEM_TYPE; unused for a fervour orb.</summary>
        public int Type;
        /// <summary>Stack size, or the Delta of a fervour orb.</summary>
        public int Quantity;
        public float X;
        public float Y;
        public float Z;
        public float Speed;
        public float Angle;
        public float MagnetDistance;
        /// <summary>What the item turns into (relic, card, decoration...), in the order the runtime writes it. May be null.</summary>
        public int[] Extras;
        public string Text;

        public bool IsSoul => (Flags & LootFlags.Soul) != 0;
        public bool Has(LootFlags flag) => (Flags & flag) != 0;

        public void WriteTo(NetWriter w)
        {
            w.WriteInt32(Id);
            w.WriteUInt16((ushort)Flags);
            w.WriteString(Prefab);
            w.WriteInt32(Type);
            w.WriteInt32(Quantity);
            w.WriteSingle(X);
            w.WriteSingle(Y);
            w.WriteSingle(Z);
            w.WriteSingle(Speed);
            w.WriteSingle(Angle);
            w.WriteSingle(MagnetDistance);
            int extras = Extras?.Length ?? 0;
            w.WriteByte((byte)extras);
            for (int i = 0; i < extras; i++) w.WriteInt32(Extras[i]);
            w.WriteString(Text);
        }

        public static LootItem ReadFrom(NetReader r)
        {
            LootItem item = new LootItem
            {
                Id = r.ReadInt32(),
                Flags = (LootFlags)r.ReadUInt16(),
                Prefab = r.ReadString(),
                Type = r.ReadInt32(),
                Quantity = r.ReadInt32(),
                X = r.ReadSingle(),
                Y = r.ReadSingle(),
                Z = r.ReadSingle(),
                Speed = r.ReadSingle(),
                Angle = r.ReadSingle(),
                MagnetDistance = r.ReadSingle()
            };
            int extras = r.ReadByte();
            if (extras > LootItem.MaxExtras) throw new InvalidDataException($"Loot item carries {extras} extras.");
            if (extras > 0)
            {
                item.Extras = new int[extras];
                for (int i = 0; i < extras; i++) item.Extras[i] = r.ReadInt32();
            }
            item.Text = r.ReadString();
            if (item.Id == 0) throw new InvalidDataException("Loot item without an id.");
            return item;
        }
    }

    /// <summary>A scene object both games built themselves: found again by class, hierarchy names and position.</summary>
    public struct LootPlace
    {
        public string Type;
        public string Path;
        public float X;
        public float Y;

        public void WriteTo(NetWriter w)
        {
            w.WriteString(Type);
            w.WriteString(Path);
            w.WriteSingle(X);
            w.WriteSingle(Y);
        }

        public static LootPlace ReadFrom(NetReader r) => new LootPlace
        {
            Type = r.ReadString(),
            Path = r.ReadString(),
            X = r.ReadSingle(),
            Y = r.ReadSingle()
        };

        public override string ToString() => $"{Type}:{Path}@{X:F1},{Y:F1}";
    }

    public struct LootPlaceClaim
    {
        public int ClaimId;
        public WeaponRoomScope Scope;
        /// <summary>The object itself, or the shop it is sold in.</summary>
        public LootPlace Place;
        /// <summary>Which of the shop's goods, or -1 when this is not a shop.</summary>
        public int Slot;
        /// <summary>What the player has to pay, so the host can refuse a sale the shared purse no longer covers.</summary>
        public int CostType;
        public int Cost;

        public byte[] Serialize()
        {
            NetWriter w = LootPackets.Begin(LootMessage.PlaceClaim, 128);
            w.WriteInt32(ClaimId);
            Scope.WriteTo(w);
            Place.WriteTo(w);
            w.WriteInt32(Slot);
            w.WriteInt32(CostType);
            w.WriteInt32(Cost);
            return w.ToArray();
        }

        public static LootPlaceClaim ReadFrom(NetReader r) => new LootPlaceClaim
        {
            ClaimId = r.ReadInt32(),
            Scope = WeaponRoomScope.ReadFrom(r),
            Place = LootPlace.ReadFrom(r),
            Slot = r.ReadInt32(),
            CostType = r.ReadInt32(),
            Cost = r.ReadInt32()
        };
    }

    public enum ChestContent : byte
    {
        Reward = 1,
        Weapons = 2,
        Relic = 3
    }

    public struct ChestOpening
    {
        public WeaponRoomScope Scope;
        public LootPlace Place;
        public ChestContent Content;
        /// <summary>RewardsItem.ChestRewards the host picked.</summary>
        public int Reward;
        /// <summary>It was opened before the receiver arrived: show it open, play nothing.</summary>
        public bool Past;

        public byte[] Serialize()
        {
            NetWriter w = LootPackets.Begin(LootMessage.ChestOpened, 128);
            Scope.WriteTo(w);
            Place.WriteTo(w);
            w.WriteByte((byte)Content);
            w.WriteInt32(Reward);
            w.WriteBool(Past);
            return w.ToArray();
        }

        public static ChestOpening ReadFrom(NetReader r)
        {
            ChestOpening opening = new ChestOpening
            {
                Scope = WeaponRoomScope.ReadFrom(r),
                Place = LootPlace.ReadFrom(r),
                Content = (ChestContent)r.ReadByte(),
                Reward = r.ReadInt32(),
                Past = r.ReadBool()
            };
            if (opening.Content < ChestContent.Reward || opening.Content > ChestContent.Relic)
            {
                throw new InvalidDataException($"Invalid chest content: {opening.Content}");
            }
            return opening;
        }
    }

    /// <summary>What one shop slot offers right now, or that it is empty.</summary>
    public struct ShopSlotState : IEquatable<ShopSlotState>
    {
        public bool ForSale;
        public bool Decoration;
        public bool TarotCard;
        public int Card;
        public int DecorationType;
        public int Item;
        public int CostType;
        public int Cost;
        public int Quantity;
        public bool OnSale;
        /// <summary>Tenths off the price.</summary>
        public int SaleTenths;
        public bool DoublePrice;

        public void WriteTo(NetWriter w)
        {
            w.WriteBool(ForSale);
            w.WriteBool(Decoration);
            w.WriteBool(TarotCard);
            w.WriteInt32(Card);
            w.WriteInt32(DecorationType);
            w.WriteInt32(Item);
            w.WriteInt32(CostType);
            w.WriteInt32(Cost);
            w.WriteInt32(Quantity);
            w.WriteBool(OnSale);
            w.WriteInt32(SaleTenths);
            w.WriteBool(DoublePrice);
        }

        public static ShopSlotState ReadFrom(NetReader r) => new ShopSlotState
        {
            ForSale = r.ReadBool(),
            Decoration = r.ReadBool(),
            TarotCard = r.ReadBool(),
            Card = r.ReadInt32(),
            DecorationType = r.ReadInt32(),
            Item = r.ReadInt32(),
            CostType = r.ReadInt32(),
            Cost = r.ReadInt32(),
            Quantity = r.ReadInt32(),
            OnSale = r.ReadBool(),
            SaleTenths = r.ReadInt32(),
            DoublePrice = r.ReadBool()
        };

        /// <summary>An empty slot equals any other empty slot, whatever it used to hold.</summary>
        public bool Equals(ShopSlotState other) =>
            ForSale == other.ForSale
            && (!ForSale || (Decoration == other.Decoration && TarotCard == other.TarotCard && Card == other.Card
                && DecorationType == other.DecorationType && Item == other.Item && CostType == other.CostType
                && Cost == other.Cost && Quantity == other.Quantity && OnSale == other.OnSale
                && SaleTenths == other.SaleTenths && DoublePrice == other.DoublePrice));

        public override bool Equals(object obj) => obj is ShopSlotState other && Equals(other);
        public override int GetHashCode() => ForSale ? ((Item * 397 ^ DecorationType) * 397 ^ Card) * 397 ^ Cost : 0;
    }

    /// <summary>State of a statue that can be paid several times.</summary>
    public struct GambleState : IEquatable<GambleState>
    {
        public int Count;
        public float Multiplier;
        public bool Flag;

        public bool Equals(GambleState other) => Count == other.Count && Multiplier == other.Multiplier && Flag == other.Flag;
        public override bool Equals(object obj) => obj is GambleState other && Equals(other);
        public override int GetHashCode() => (Count * 397 ^ Multiplier.GetHashCode()) * 397 ^ (Flag ? 1 : 0);
    }

    public struct LootCard : IEquatable<LootCard>
    {
        public int Card;
        public int Upgrade;

        public LootCard(int card, int upgrade)
        {
            Card = card;
            Upgrade = upgrade;
        }

        public bool Equals(LootCard other) => Card == other.Card && Upgrade == other.Upgrade;
        public override bool Equals(object obj) => obj is LootCard other && Equals(other);
        public override int GetHashCode() => Card * 397 ^ Upgrade;
    }

    public struct RelicUse
    {
        public int Sequence;
        public WeaponRoomScope Scope;
        public int Relic;
        public int Seed;
        /// <summary>Weapon and curse the user held when pressing the button, for the relic that swaps them.</summary>
        public int Weapon;
        public int Curse;

        public byte[] Serialize()
        {
            NetWriter w = LootPackets.Begin(LootMessage.RelicUsed, 48);
            w.WriteInt32(Sequence);
            Scope.WriteTo(w);
            w.WriteInt32(Relic);
            w.WriteInt32(Seed);
            w.WriteInt32(Weapon);
            w.WriteInt32(Curse);
            return w.ToArray();
        }

        public static RelicUse ReadFrom(NetReader r) => new RelicUse
        {
            Sequence = r.ReadInt32(),
            Scope = WeaponRoomScope.ReadFrom(r),
            Relic = r.ReadInt32(),
            Seed = r.ReadInt32(),
            Weapon = r.ReadInt32(),
            Curse = r.ReadInt32()
        };
    }

    public static class LootPackets
    {
        /// <summary>Spawns are sent in chunks of this size; a longer list is corrupt.</summary>
        public const int MaxBatch = 64;
        /// <summary>More cards than the game has.</summary>
        public const int MaxCards = 512;

        public static NetWriter Begin(LootMessage message, int capacity)
        {
            NetWriter w = new NetWriter(PacketType.LootSync, capacity);
            w.WriteByte((byte)message);
            return w;
        }

        public static byte[] BuildEnter(WeaponRoomScope scope)
        {
            NetWriter w = Begin(LootMessage.Enter, 24);
            scope.WriteTo(w);
            return w.ToArray();
        }

        public static byte[] BuildSpawn(WeaponRoomScope scope, IReadOnlyList<LootItem> items, int start, int count)
        {
            NetWriter w = Begin(LootMessage.Spawn, 32 + count * 96);
            scope.WriteTo(w);
            w.WriteByte((byte)count);
            for (int i = 0; i < count; i++) items[start + i].WriteTo(w);
            return w.ToArray();
        }

        public static LootItem[] ReadItems(NetReader r)
        {
            int count = r.ReadByte();
            if (count > MaxBatch) throw new InvalidDataException($"Loot batch of {count} items.");
            LootItem[] items = new LootItem[count];
            for (int i = 0; i < count; i++) items[i] = LootItem.ReadFrom(r);
            return items;
        }

        /// <summary>Claim, Taken, Gone, Magnet and Settled all name one item.</summary>
        public static byte[] BuildItem(LootMessage message, int id)
        {
            NetWriter w = Begin(message, 8);
            w.WriteInt32(id);
            return w.ToArray();
        }

        /// <summary>ClaimResult and PlaceResult: the item or claim id and what the host decided.</summary>
        public static byte[] BuildResult(LootMessage message, int id, LootOutcome outcome)
        {
            NetWriter w = Begin(message, 8);
            w.WriteInt32(id);
            w.WriteByte((byte)outcome);
            return w.ToArray();
        }

        public static byte[] BuildPlaceTaken(WeaponRoomScope scope, LootPlace place)
        {
            NetWriter w = Begin(LootMessage.PlaceTaken, 96);
            scope.WriteTo(w);
            place.WriteTo(w);
            return w.ToArray();
        }

        public static byte[] BuildShopSlot(WeaponRoomScope scope, LootPlace shop, int slot, ShopSlotState state)
        {
            NetWriter w = Begin(LootMessage.ShopSlot, 160);
            scope.WriteTo(w);
            shop.WriteTo(w);
            w.WriteInt32(slot);
            state.WriteTo(w);
            return w.ToArray();
        }

        public static byte[] BuildGamble(WeaponRoomScope scope, LootPlace place, GambleState state)
        {
            NetWriter w = Begin(LootMessage.Gamble, 96);
            scope.WriteTo(w);
            place.WriteTo(w);
            w.WriteInt32(state.Count);
            w.WriteSingle(state.Multiplier);
            w.WriteBool(state.Flag);
            return w.ToArray();
        }

        public static GambleState ReadGambleState(NetReader r) => new GambleState
        {
            Count = r.ReadInt32(),
            Multiplier = r.ReadSingle(),
            Flag = r.ReadBool()
        };

        public static byte[] BuildTrinkets(IReadOnlyList<LootCard> held, IReadOnlyList<LootCard> found)
        {
            NetWriter w = Begin(LootMessage.Trinkets, 16 + (held.Count + found.Count) * 8);
            WriteCards(w, held);
            WriteCards(w, found);
            return w.ToArray();
        }

        public static byte[] BuildTrinketGift(LootCard card)
        {
            NetWriter w = Begin(LootMessage.TrinketGift, 16);
            w.WriteInt32(card.Card);
            w.WriteInt32(card.Upgrade);
            return w.ToArray();
        }

        public static byte[] BuildRelicEnemy(WeaponRoomScope scope, bool friendly)
        {
            NetWriter w = Begin(LootMessage.RelicEnemy, 32);
            scope.WriteTo(w);
            w.WriteBool(friendly);
            return w.ToArray();
        }

        private static void WriteCards(NetWriter w, IReadOnlyList<LootCard> cards)
        {
            w.WriteUInt16((ushort)cards.Count);
            for (int i = 0; i < cards.Count; i++)
            {
                w.WriteInt32(cards[i].Card);
                w.WriteInt32(cards[i].Upgrade);
            }
        }

        public static List<LootCard> ReadCards(NetReader r)
        {
            int count = r.ReadUInt16();
            if (count > MaxCards) throw new InvalidDataException($"Tarot list of {count} cards.");
            List<LootCard> cards = new List<LootCard>(count);
            for (int i = 0; i < count; i++) cards.Add(new LootCard(r.ReadInt32(), r.ReadInt32()));
            return cards;
        }

        /// <summary>Claims flow to the host and decisions flow back; everything else goes both ways.</summary>
        public static bool IsForRole(LootMessage message, bool receiverIsHost)
        {
            switch (message)
            {
                case LootMessage.Claim:
                case LootMessage.Settled:
                case LootMessage.PlaceClaim:
                    return receiverIsHost;
                case LootMessage.ClaimResult:
                case LootMessage.Taken:
                case LootMessage.PlaceResult:
                case LootMessage.PlaceTaken:
                case LootMessage.ChestOpened:
                    return !receiverIsHost;
                case LootMessage.Enter:
                case LootMessage.Spawn:
                case LootMessage.Gone:
                case LootMessage.Magnet:
                case LootMessage.ShopSlot:
                case LootMessage.Gamble:
                case LootMessage.Trinkets:
                case LootMessage.TrinketGift:
                case LootMessage.RelicUsed:
                case LootMessage.RelicEnemy:
                    return true;
                default:
                    return false;
            }
        }
    }
}
