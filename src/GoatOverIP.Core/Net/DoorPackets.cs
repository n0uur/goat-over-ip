namespace GoatOverIP.Core.Net
{
    public readonly struct RoomPosition
    {
        public readonly int Location;
        public readonly int Seed;
        public readonly int Layer;
        public readonly int Floor;
        public readonly int X;
        public readonly int Y;

        public RoomPosition(int location, int seed, int layer, int floor, int x, int y)
        {
            Location = location;
            Seed = seed;
            Layer = layer;
            Floor = floor;
            X = x;
            Y = y;
        }

        public bool Matches(RoomPosition other) => Location == other.Location && Seed == other.Seed &&
            Layer == other.Layer && Floor == other.Floor && X == other.X && Y == other.Y;

        public void WriteTo(NetWriter writer)
        {
            writer.WriteInt32(Location);
            writer.WriteInt32(Seed);
            writer.WriteInt32(Layer);
            writer.WriteInt32(Floor);
            writer.WriteInt32(X);
            writer.WriteInt32(Y);
        }

        public static RoomPosition ReadFrom(NetReader reader) => new RoomPosition(reader.ReadInt32(),
            reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
    }

    public readonly struct RoomVisit
    {
        public readonly long Sequence;
        public readonly RoomPosition Position;

        public RoomVisit(long sequence, RoomPosition position)
        {
            Sequence = sequence;
            Position = position;
        }

        public bool Matches(RoomVisit other) => Sequence > 0 && Sequence == other.Sequence && Position.Matches(other.Position);

        public void WriteTo(NetWriter writer)
        {
            writer.WriteInt64(Sequence);
            Position.WriteTo(writer);
        }

        public static RoomVisit ReadFrom(NetReader reader) => new RoomVisit(reader.ReadInt64(), RoomPosition.ReadFrom(reader));
    }

    public enum DoorSyncKind : byte
    {
        RequestSnapshot = 1,
        GateState = 2,
        RoomState = 3,
        RoomAttached = 4
    }

    public struct RoomDoorState
    {
        public RoomVisit Visit;
        public byte Active;
        public byte Open;
        public byte Forced;
        public byte Completed;
        public bool DoorsOpen;
        public bool RoomCompleted;
        public bool PreventWeaponSpawn;
        public bool HasCompletionEvent;
        public bool WasCombatRoom;
        public bool DoorsDown;

        public bool StateEquals(RoomDoorState other) => Visit.Matches(other.Visit) && Active == other.Active &&
            Open == other.Open && Forced == other.Forced && Completed == other.Completed &&
            DoorsOpen == other.DoorsOpen && RoomCompleted == other.RoomCompleted && PreventWeaponSpawn == other.PreventWeaponSpawn;

        // A baseline/catch-up snapshot never awards the live completion effects, even if the room is already complete.
        public bool ShouldReplayCompletion(RoomVisit attached, RoomDoorState previous) => HasCompletionEvent && RoomCompleted &&
            Visit.Matches(attached) && !(previous.Visit.Matches(Visit) && previous.RoomCompleted);

        public byte[] Serialize()
        {
            NetWriter writer = new NetWriter(PacketType.DoorSync, 48);
            writer.WriteByte((byte)DoorSyncKind.RoomState);
            Visit.WriteTo(writer);
            writer.WriteByte(Active);
            writer.WriteByte(Open);
            writer.WriteByte(Forced);
            writer.WriteByte(Completed);
            writer.WriteBool(DoorsOpen);
            writer.WriteBool(RoomCompleted);
            writer.WriteBool(PreventWeaponSpawn);
            writer.WriteBool(HasCompletionEvent);
            writer.WriteBool(WasCombatRoom);
            writer.WriteBool(DoorsDown);
            return writer.ToArray();
        }

        public static RoomDoorState ReadFrom(NetReader reader) => new RoomDoorState
        {
            Visit = RoomVisit.ReadFrom(reader),
            Active = reader.ReadByte(),
            Open = reader.ReadByte(),
            Forced = reader.ReadByte(),
            Completed = reader.ReadByte(),
            DoorsOpen = reader.ReadBool(),
            RoomCompleted = reader.ReadBool(),
            PreventWeaponSpawn = reader.ReadBool(),
            HasCompletionEvent = reader.ReadBool(),
            WasCombatRoom = reader.ReadBool(),
            DoorsDown = reader.ReadBool()
        };
    }

    public readonly struct RoomExit
    {
        public readonly byte Direction;
        public readonly int Connection;
        public readonly int TargetX;
        public readonly int TargetY;

        public RoomExit(byte direction, int connection, int targetX, int targetY)
        {
            Direction = direction;
            Connection = connection;
            TargetX = targetX;
            TargetY = targetY;
        }

        public bool Matches(RoomExit other) => Direction == other.Direction && Connection == other.Connection &&
            TargetX == other.TargetX && TargetY == other.TargetY;

        public void WriteTo(NetWriter writer)
        {
            writer.WriteByte(Direction);
            writer.WriteInt32(Connection);
            writer.WriteInt32(TargetX);
            writer.WriteInt32(TargetY);
        }

        public static RoomExit ReadFrom(NetReader reader) => new RoomExit(reader.ReadByte(), reader.ReadInt32(),
            reader.ReadInt32(), reader.ReadInt32());
    }

    public static class RoomExitPolicy
    {
        // Any DoorDown sets the global DoorsOpen, even if the exit being requested stays locked.
        public static bool LocksPermitTraversal(bool requiresUnlocking, bool forcedLocked, bool lockActive, bool open) =>
            !requiresUnlocking && !forcedLocked && (!lockActive || open);
    }
}
