using System;
using System.Collections.Generic;
using System.IO;

namespace GoatOverIP.Core.Net
{
    public enum WeaponMessage : byte
    {
        StateRequest = 1,
        State = 2,
        Claim = 3,
        ClaimResult = 4,
        DropCreated = 5,
        Loadout = 6,
        CatchUp = 7
    }

    // Values match Interaction_WeaponSelectionPodium.Types.
    public enum WeaponOfferKind : byte
    {
        Weapon = 1,
        Curse = 2,
        Relic = 3
    }

    public enum WeaponOfferStatus : byte
    {
        Available = 0,
        Busy = 1,
        Spent = 2
    }

    public enum WeaponClaimAction : byte
    {
        TakeOffer = 1,
        RerollOffer = 2,
        TakeDrop = 3,
        RecycleDrop = 4
    }

    public enum WeaponClaimOutcome : byte
    {
        Granted = 0,
        OutOfScope = 1,
        Unknown = 2,
        AlreadyTaken = 3,
        StaleOffer = 4,
        WrongPlayer = 5,
        NotAllowed = 6,
        CannotAfford = 7
    }

    /// <summary>One generated dungeon floor. Loadouts never apply across two of these.</summary>
    public struct WeaponRunScope : IEquatable<WeaponRunScope>
    {
        public int Location;
        public int Seed;
        public int Floor;

        public WeaponRunScope(int location, int seed, int floor)
        {
            Location = location;
            Seed = seed;
            Floor = floor;
        }

        public void WriteTo(NetWriter w)
        {
            w.WriteInt32(Location);
            w.WriteInt32(Seed);
            w.WriteInt32(Floor);
        }

        public static WeaponRunScope ReadFrom(NetReader r) => new WeaponRunScope(r.ReadInt32(), r.ReadInt32(), r.ReadInt32());

        public bool Equals(WeaponRunScope other) => Location == other.Location && Seed == other.Seed && Floor == other.Floor;
        public override bool Equals(object obj) => obj is WeaponRunScope other && Equals(other);
        public override int GetHashCode() => (Location * 397 ^ Seed) * 397 ^ Floor;
        public override string ToString() => $"{Location}/{Seed}/f{Floor}";
    }

    public struct WeaponRoomScope : IEquatable<WeaponRoomScope>
    {
        public WeaponRunScope Run;
        public int RoomX;
        public int RoomY;

        public WeaponRoomScope(WeaponRunScope run, int roomX, int roomY)
        {
            Run = run;
            RoomX = roomX;
            RoomY = roomY;
        }

        public void WriteTo(NetWriter w)
        {
            Run.WriteTo(w);
            w.WriteInt32(RoomX);
            w.WriteInt32(RoomY);
        }

        public static WeaponRoomScope ReadFrom(NetReader r) => new WeaponRoomScope(WeaponRunScope.ReadFrom(r), r.ReadInt32(), r.ReadInt32());

        public bool Equals(WeaponRoomScope other) => Run.Equals(other.Run) && RoomX == other.RoomX && RoomY == other.RoomY;
        public override bool Equals(object obj) => obj is WeaponRoomScope other && Equals(other);
        public override int GetHashCode() => (Run.GetHashCode() * 397 ^ RoomX) * 397 ^ RoomY;
        public override string ToString() => $"{Run}({RoomX},{RoomY})";
    }

    /// <summary>What one podium offers. Item is an EquipmentType, or a RelicType when Kind is Relic.</summary>
    public struct WeaponOffer
    {
        public const byte NotTaken = 255;

        public int Id;
        public string Path;
        public float X;
        public float Y;
        public WeaponOfferKind Kind;
        public int Item;
        public int Level;
        public bool RelicCharged;
        public WeaponOfferStatus Status;
        public byte TakenBy;
        public bool LambOnly;
        public bool GoatOnly;
        public bool CanReroll;

        public bool IsOpen => TakenBy == NotTaken && Status == WeaponOfferStatus.Available;

        /// <summary>Ignores Path and position: podiums slide apart when the Goat joins, which is not a new offer.</summary>
        public bool SameContent(in WeaponOffer other) =>
            Kind == other.Kind && Item == other.Item && Level == other.Level && RelicCharged == other.RelicCharged
            && Status == other.Status && TakenBy == other.TakenBy
            && LambOnly == other.LambOnly && GoatOnly == other.GoatOnly && CanReroll == other.CanReroll;

        public void WriteTo(NetWriter w)
        {
            w.WriteInt32(Id);
            w.WriteString(Path);
            w.WriteSingle(X);
            w.WriteSingle(Y);
            w.WriteByte((byte)Kind);
            w.WriteInt32(Item);
            w.WriteInt32(Level);
            w.WriteBool(RelicCharged);
            w.WriteByte((byte)Status);
            w.WriteByte(TakenBy);
            w.WriteBool(LambOnly);
            w.WriteBool(GoatOnly);
            w.WriteBool(CanReroll);
        }

        public static WeaponOffer ReadFrom(NetReader r) => new WeaponOffer
        {
            Id = r.ReadInt32(),
            Path = r.ReadString(),
            X = r.ReadSingle(),
            Y = r.ReadSingle(),
            Kind = WeaponPackets.ReadKind(r),
            Item = r.ReadInt32(),
            Level = r.ReadInt32(),
            RelicCharged = r.ReadBool(),
            Status = (WeaponOfferStatus)r.ReadByte(),
            TakenBy = r.ReadByte(),
            LambOnly = r.ReadBool(),
            GoatOnly = r.ReadBool(),
            CanReroll = r.ReadBool()
        };
    }

    /// <summary>A swapped-out weapon or curse lying on the floor.</summary>
    public struct WeaponDrop
    {
        public int Id;
        /// <summary>Non-zero when the client created it: lets that client keep its own object.</summary>
        public int ClientToken;
        public WeaponOfferKind Kind;
        public int Item;
        public int Level;
        public float X;
        public float Y;
        public float Speed;
        public float Angle;

        public void WriteTo(NetWriter w)
        {
            w.WriteInt32(Id);
            w.WriteInt32(ClientToken);
            w.WriteByte((byte)Kind);
            w.WriteInt32(Item);
            w.WriteInt32(Level);
            w.WriteSingle(X);
            w.WriteSingle(Y);
            w.WriteSingle(Speed);
            w.WriteSingle(Angle);
        }

        public static WeaponDrop ReadFrom(NetReader r) => new WeaponDrop
        {
            Id = r.ReadInt32(),
            ClientToken = r.ReadInt32(),
            Kind = WeaponPackets.ReadKind(r),
            Item = r.ReadInt32(),
            Level = r.ReadInt32(),
            X = r.ReadSingle(),
            Y = r.ReadSingle(),
            Speed = r.ReadSingle(),
            Angle = r.ReadSingle()
        };
    }

    /// <summary>Everything the host offers in one room. Always complete, so applying it twice is harmless.</summary>
    public sealed class WeaponRoomState
    {
        public WeaponRoomScope Scope;
        public int RunWeaponLevel;
        public int RunCurseLevel;
        public readonly List<WeaponOffer> Offers = new List<WeaponOffer>();
        public readonly List<WeaponDrop> Drops = new List<WeaponDrop>();

        public byte[] Serialize()
        {
            NetWriter w = WeaponPackets.Begin(WeaponMessage.State, 64 + Offers.Count * 96 + Drops.Count * 40);
            Scope.WriteTo(w);
            w.WriteInt32(RunWeaponLevel);
            w.WriteInt32(RunCurseLevel);
            w.WriteInt32(Offers.Count);
            for (int i = 0; i < Offers.Count; i++) Offers[i].WriteTo(w);
            w.WriteInt32(Drops.Count);
            for (int i = 0; i < Drops.Count; i++) Drops[i].WriteTo(w);
            return w.ToArray();
        }

        public static WeaponRoomState ReadFrom(NetReader r)
        {
            WeaponRoomState state = new WeaponRoomState
            {
                Scope = WeaponRoomScope.ReadFrom(r),
                RunWeaponLevel = r.ReadInt32(),
                RunCurseLevel = r.ReadInt32()
            };
            int offers = r.ReadInt32();
            for (int i = 0; i < offers; i++) state.Offers.Add(WeaponOffer.ReadFrom(r));
            int drops = r.ReadInt32();
            for (int i = 0; i < drops; i++) state.Drops.Add(WeaponDrop.ReadFrom(r));
            return state;
        }
    }

    public struct WeaponClaim
    {
        public int ClaimId;
        public WeaponRoomScope Scope;
        public int TargetId;
        public WeaponClaimAction Action;
        /// <summary>What the player saw when pressing the button.</summary>
        public int Item;
        public int Level;

        public byte[] Serialize()
        {
            NetWriter w = WeaponPackets.Begin(WeaponMessage.Claim, 48);
            w.WriteInt32(ClaimId);
            Scope.WriteTo(w);
            w.WriteInt32(TargetId);
            w.WriteByte((byte)Action);
            w.WriteInt32(Item);
            w.WriteInt32(Level);
            return w.ToArray();
        }

        public static WeaponClaim ReadFrom(NetReader r) => new WeaponClaim
        {
            ClaimId = r.ReadInt32(),
            Scope = WeaponRoomScope.ReadFrom(r),
            TargetId = r.ReadInt32(),
            Action = (WeaponClaimAction)r.ReadByte(),
            Item = r.ReadInt32(),
            Level = r.ReadInt32()
        };
    }

    public struct WeaponClaimResult
    {
        public int ClaimId;
        public int TargetId;
        public WeaponClaimAction Action;
        public WeaponClaimOutcome Outcome;
        public WeaponOfferKind Kind;
        public int Item;
        public int Level;

        public byte[] Serialize()
        {
            NetWriter w = WeaponPackets.Begin(WeaponMessage.ClaimResult, 24);
            w.WriteInt32(ClaimId);
            w.WriteInt32(TargetId);
            w.WriteByte((byte)Action);
            w.WriteByte((byte)Outcome);
            w.WriteByte((byte)Kind);
            w.WriteInt32(Item);
            w.WriteInt32(Level);
            return w.ToArray();
        }

        public static WeaponClaimResult ReadFrom(NetReader r) => new WeaponClaimResult
        {
            ClaimId = r.ReadInt32(),
            TargetId = r.ReadInt32(),
            Action = (WeaponClaimAction)r.ReadByte(),
            Outcome = (WeaponClaimOutcome)r.ReadByte(),
            Kind = (WeaponOfferKind)r.ReadByte(),
            Item = r.ReadInt32(),
            Level = r.ReadInt32()
        };
    }

    public struct WeaponLoadout : IEquatable<WeaponLoadout>
    {
        /// <summary>EquipmentType.None.</summary>
        public const int NoEquipment = 9999;

        public int Weapon;
        public int WeaponLevel;
        public int Curse;
        public int CurseLevel;
        public int Relic;
        public bool RelicCharged;

        public void WriteTo(NetWriter w)
        {
            w.WriteInt32(Weapon);
            w.WriteInt32(WeaponLevel);
            w.WriteInt32(Curse);
            w.WriteInt32(CurseLevel);
            w.WriteInt32(Relic);
            w.WriteBool(RelicCharged);
        }

        public static WeaponLoadout ReadFrom(NetReader r) => new WeaponLoadout
        {
            Weapon = r.ReadInt32(),
            WeaponLevel = r.ReadInt32(),
            Curse = r.ReadInt32(),
            CurseLevel = r.ReadInt32(),
            Relic = r.ReadInt32(),
            RelicCharged = r.ReadBool()
        };

        public bool Equals(WeaponLoadout other) =>
            Weapon == other.Weapon && WeaponLevel == other.WeaponLevel && Curse == other.Curse
            && CurseLevel == other.CurseLevel && Relic == other.Relic && RelicCharged == other.RelicCharged;
        public override bool Equals(object obj) => obj is WeaponLoadout other && Equals(other);
        public override int GetHashCode() => ((Weapon * 397 ^ WeaponLevel) * 397 ^ Curse) * 397 ^ Relic;
        public override string ToString() => $"W{Weapon}L{WeaponLevel}/C{Curse}L{CurseLevel}/R{Relic}{(RelicCharged ? "+" : "")}";
    }

    public static class WeaponPackets
    {
        public static NetWriter Begin(WeaponMessage message, int capacity)
        {
            NetWriter w = new NetWriter(PacketType.WeaponSync, capacity);
            w.WriteByte((byte)message);
            return w;
        }

        public static byte[] BuildStateRequest(WeaponRoomScope scope)
        {
            NetWriter w = Begin(WeaponMessage.StateRequest, 24);
            scope.WriteTo(w);
            return w.ToArray();
        }

        public static byte[] BuildDropCreated(WeaponRoomScope scope, WeaponDrop drop)
        {
            NetWriter w = Begin(WeaponMessage.DropCreated, 64);
            scope.WriteTo(w);
            drop.WriteTo(w);
            return w.ToArray();
        }

        public static byte[] BuildLoadout(WeaponRunScope scope, WeaponLoadout loadout, bool wantsReply)
        {
            NetWriter w = Begin(WeaponMessage.Loadout, 40);
            scope.WriteTo(w);
            loadout.WriteTo(w);
            w.WriteBool(wantsReply);
            return w.ToArray();
        }

        public static byte[] BuildCatchUp(WeaponRunScope scope, WeaponLoadout gear)
        {
            NetWriter w = Begin(WeaponMessage.CatchUp, 40);
            scope.WriteTo(w);
            gear.WriteTo(w);
            return w.ToArray();
        }

        /// <summary>Offers and results flow from the host; requests and claims flow to it.</summary>
        public static bool IsForRole(WeaponMessage message, bool receiverIsHost)
        {
            switch (message)
            {
                case WeaponMessage.StateRequest:
                case WeaponMessage.Claim:
                case WeaponMessage.DropCreated:
                    return receiverIsHost;
                case WeaponMessage.State:
                case WeaponMessage.ClaimResult:
                case WeaponMessage.CatchUp:
                    return !receiverIsHost;
                case WeaponMessage.Loadout:
                    return true;
                default:
                    return false;
            }
        }

        internal static WeaponOfferKind ReadKind(NetReader r)
        {
            byte kind = r.ReadByte();
            if (kind < (byte)WeaponOfferKind.Weapon || kind > (byte)WeaponOfferKind.Relic)
            {
                throw new InvalidDataException($"Invalid weapon offer kind: {kind}");
            }
            return (WeaponOfferKind)kind;
        }
    }
}
