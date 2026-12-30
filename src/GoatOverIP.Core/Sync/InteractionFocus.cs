using System;
using GoatOverIP.Core.Net;

namespace GoatOverIP.Core.Sync
{
    public enum FocusKind : byte { None, Follower, Structure, World }

    // Network identity of one native Interaction, not an instance ID or a lock with its own lifetime.
    public readonly struct InteractionFocus : IEquatable<InteractionFocus>
    {
        public readonly int Location, Seed, RoomX, RoomY;
        public readonly string Component;
        public readonly FocusKind Kind;
        public readonly int Id, X, Y;
        public bool Empty => Kind == FocusKind.None;
        public bool IsStructure(int location, int id) => Kind == FocusKind.Structure && Location == location && Id == id;
        public bool IsFollower(int id) => Kind == FocusKind.Follower && Id == id;

        public InteractionFocus(int location, int seed, int roomX, int roomY, string component,
            FocusKind kind, int id, int x = 0, int y = 0)
        {
            Location = location;
            Seed = seed;
            RoomX = roomX;
            RoomY = roomY;
            Component = component;
            Kind = kind;
            Id = id;
            X = x;
            Y = y;
        }

        public bool Equals(InteractionFocus other) => Location == other.Location && Seed == other.Seed &&
            RoomX == other.RoomX && RoomY == other.RoomY && Component == other.Component &&
            Kind == other.Kind && Id == other.Id && X == other.X && Y == other.Y;

        public void Write(NetWriter w)
        {
            w.WriteByte((byte)Kind);
            if (Empty) return;
            w.WriteInt32(Location);
            w.WriteInt32(Seed);
            w.WriteInt32(RoomX);
            w.WriteInt32(RoomY);
            w.WriteString(Component);
            w.WriteInt32(Id);
            w.WriteInt32(X);
            w.WriteInt32(Y);
        }

        public static InteractionFocus Read(NetReader r)
        {
            FocusKind kind = (FocusKind)r.ReadByte();
            return kind == FocusKind.None ? default : new InteractionFocus(r.ReadInt32(), r.ReadInt32(),
                r.ReadInt32(), r.ReadInt32(), r.ReadString(), kind, r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
        }
    }

    // Reliable, ordered channel. The host echoes the client's selection revision, so changing
    // targets while a reply is in flight cannot authorize an interaction with the new object.
    public sealed class InteractionFocusSync
    {
        private uint _revision;
        private bool _approved;
        public InteractionFocus Local { get; private set; }
        public InteractionFocus Remote { get; private set; }
        public bool Holding { get; private set; }
        public bool RemoteHolding { get; private set; }
        public bool CanUse => !Local.Empty && _approved;

        public bool Select(bool host, InteractionFocus candidate, bool holding = false)
        {
            if (!candidate.Empty && candidate.Equals(Remote)) candidate = default;
            holding &= !candidate.Empty;
            if (Local.Equals(candidate) && Holding == holding) return false;
            if (!Local.Equals(candidate))
            {
                if (!host) _revision++;
                _approved = host;
            }
            Local = candidate;
            Holding = holding;
            return true;
        }

        public byte[] Snapshot()
        {
            NetWriter w = new NetWriter(PacketType.InteractionFocus, 96);
            w.WriteUInt32(_revision);
            Local.Write(w);
            w.WriteBool(!Remote.Empty);
            w.WriteBool(Holding);
            return w.ToArray();
        }

        public void Receive(bool host, NetReader r)
        {
            uint revision = r.ReadUInt32();
            InteractionFocus remote = InteractionFocus.Read(r);
            bool acknowledged = r.ReadBool();
            bool holding = r.ReadBool();
            bool conflict = !remote.Empty && remote.Equals(Local);
            if (host)
            {
                _revision = revision;
                if (conflict) remote = default;
            }
            else
            {
                _approved = acknowledged && revision == _revision && !conflict;
            }
            Remote = remote;
            RemoteHolding = !remote.Empty && holding;
        }

        public void Reset()
        {
            Local = Remote = default;
            Holding = RemoteHolding = _approved = false;
            _revision = 0;
        }
    }
}
