using System;
using System.Collections.Generic;
using System.IO;

namespace GoatOverIP.Core.Net
{
    public enum FollowerMessage : byte
    {
        // Host to client.
        Newcomers = 1,
        ClaimResult = 2,
        Views = 3,
        Bubble = 4,

        // Client to host.
        Claim = 20,
        Finishing = 21,
        Commit = 22,
        Release = 23,
        ReleaseAll = 24,
        Orders = 25,
        Poses = 26
    }

    public enum NewcomerOutcome : byte { Granted, Busy, Gone }

    // One waiting newcomer and who is welcoming them.
    public struct NewcomerState : IEquatable<NewcomerState>
    {
        public const byte Free = 255;

        public int Id;
        public byte Owner;
        public bool Finishing;

        public bool Equals(NewcomerState other) => Id == other.Id && Owner == other.Owner && Finishing == other.Finishing;

        public void Write(NetWriter w)
        {
            w.WriteInt32(Id);
            w.WriteByte(Owner);
            w.WriteBool(Finishing);
        }

        public static NewcomerState ReadFrom(NetReader r) =>
            new NewcomerState { Id = r.ReadInt32(), Owner = r.ReadByte(), Finishing = r.ReadBool() };
    }

    public enum FollowerOrderKind : byte
    {
        Hold,
        Complete,
        Assign,
        Arrive,
        Override,
        TalkBegin,
        TalkEnd,
        LightningStopped
    }

    // A change to a follower's task made by the client's player. Only the host's followers live, so the host carries it out.
    public struct FollowerOrder
    {
        public FollowerOrderKind Kind;
        public int FollowerId;
        // Complete: the client ends its own hold, so there is nothing to do when the host never granted it.
        public bool EndsHold;

        public string Task;
        public int TaskType;
        public int StructureId;
        public int OtherId;
        public int Number;
        public string Text;
        public bool FlagA;
        public bool FlagB;

        public bool HasPosition;
        public float X, Y, Z;

        public void Write(NetWriter w)
        {
            w.WriteByte((byte)Kind);
            w.WriteInt32(FollowerId);
            w.WriteByte((byte)((EndsHold ? 1 : 0) | (FlagA ? 2 : 0) | (FlagB ? 4 : 0) | (HasPosition ? 8 : 0)));
            if (HasPosition)
            {
                w.WriteSingle(X);
                w.WriteSingle(Y);
                w.WriteSingle(Z);
            }
            if (Kind != FollowerOrderKind.Assign && Kind != FollowerOrderKind.Override) return;
            w.WriteString(Task);
            w.WriteInt32(TaskType);
            w.WriteInt32(StructureId);
            w.WriteInt32(OtherId);
            w.WriteInt32(Number);
            w.WriteString(Text);
        }

        public static FollowerOrder ReadFrom(NetReader r)
        {
            var order = new FollowerOrder { Kind = (FollowerOrderKind)r.ReadByte(), FollowerId = r.ReadInt32() };
            if (order.Kind > FollowerOrderKind.LightningStopped) throw new InvalidDataException($"Unknown follower order {order.Kind}");
            byte flags = r.ReadByte();
            order.EndsHold = (flags & 1) != 0;
            order.FlagA = (flags & 2) != 0;
            order.FlagB = (flags & 4) != 0;
            order.HasPosition = (flags & 8) != 0;
            if (order.HasPosition)
            {
                order.X = r.ReadSingle();
                order.Y = r.ReadSingle();
                order.Z = r.ReadSingle();
            }
            if (order.Kind != FollowerOrderKind.Assign && order.Kind != FollowerOrderKind.Override) return order;
            order.Task = r.ReadString();
            order.TaskType = r.ReadInt32();
            order.StructureId = r.ReadInt32();
            order.OtherId = r.ReadInt32();
            order.Number = r.ReadInt32();
            order.Text = r.ReadString();
            return order;
        }
    }

    [Flags]
    public enum FollowerViewFlags : ushort
    {
        None = 0,
        InteractionEnabled = 1,
        Interactable = 2,
        MissionaryComplete = 4,
        AutoInteract = 8,
        LightningIncoming = 16,
        Fighting = 32,
        // Which way a follower who stands still is turned. Neither while no body is there to tell.
        FacesLeft = 64,
        FacesRight = 128,
        // The bubbles over them. Neither while no body is there to tell.
        IconsShown = 256,
        IconsHidden = 512
    }

    // What a host follower is doing, as far as a player who walks up to them can tell.
    public struct FollowerView : IEquatable<FollowerView>
    {
        public int FollowerId;
        // Native task class. Empty while the follower has none.
        public string Task;
        public byte State;
        public int StructureId;
        public int OtherId;
        public int Number;
        public string Text;
        public FollowerViewFlags Flags;

        public bool SameTask(in FollowerView other) => State == other.State && StructureId == other.StructureId &&
            OtherId == other.OtherId && Number == other.Number && Task == other.Task && Text == other.Text;

        public bool Equals(FollowerView other) => FollowerId == other.FollowerId && Flags == other.Flags && SameTask(other);

        public void Write(NetWriter w)
        {
            w.WriteInt32(FollowerId);
            w.WriteString(Task);
            w.WriteByte(State);
            w.WriteInt32(StructureId);
            w.WriteInt32(OtherId);
            w.WriteInt32(Number);
            w.WriteString(Text);
            w.WriteUInt16((ushort)Flags);
        }

        public static FollowerView ReadFrom(NetReader r) => new FollowerView
        {
            FollowerId = r.ReadInt32(),
            Task = r.ReadString(),
            State = r.ReadByte(),
            StructureId = r.ReadInt32(),
            OtherId = r.ReadInt32(),
            Number = r.ReadInt32(),
            Text = r.ReadString(),
            Flags = (FollowerViewFlags)r.ReadUInt16()
        };
    }

    // Body of a follower the client's player is dealing with. Unreliable, repeated while it lasts.
    public struct FollowerPose
    {
        public int FollowerId;
        public float X, Y, Z;
        public bool FacesRight;
        public string Animation;
        public bool Loop;

        public void Write(NetWriter w)
        {
            w.WriteInt32(FollowerId);
            w.WriteSingle(X);
            w.WriteSingle(Y);
            w.WriteSingle(Z);
            w.WriteBool(FacesRight);
            w.WriteString(Animation);
            w.WriteBool(Loop);
        }

        public static FollowerPose ReadFrom(NetReader r) => new FollowerPose
        {
            FollowerId = r.ReadInt32(),
            X = r.ReadSingle(),
            Y = r.ReadSingle(),
            Z = r.ReadSingle(),
            FacesRight = r.ReadBool(),
            Animation = r.ReadString(),
            Loop = r.ReadBool()
        };
    }

    public static class FollowerPackets
    {
        // Far above any real cult, small enough that a broken count cannot exhaust memory.
        public const int MaxItems = 4096;

        public static bool IsForRole(FollowerMessage message, bool isHost) => (message >= FollowerMessage.Claim) == isHost;

        public static NetWriter Begin(FollowerMessage message, int capacity = 32)
        {
            var w = new NetWriter(PacketType.FollowerSync, capacity);
            w.WriteByte((byte)message);
            return w;
        }

        public static byte[] ForFollower(FollowerMessage message, int followerId)
        {
            NetWriter w = Begin(message, 8);
            w.WriteInt32(followerId);
            return w.ToArray();
        }

        public static byte[] ClaimResult(int followerId, NewcomerOutcome outcome)
        {
            NetWriter w = Begin(FollowerMessage.ClaimResult, 8);
            w.WriteInt32(followerId);
            w.WriteByte((byte)outcome);
            return w.ToArray();
        }

        public static byte[] List<T>(FollowerMessage message, IReadOnlyList<T> items, Action<T, NetWriter> write)
        {
            NetWriter w = Begin(message, 8 + items.Count * 32);
            w.WriteInt32(items.Count);
            for (int i = 0; i < items.Count; i++) write(items[i], w);
            return w.ToArray();
        }

        public static List<T> ReadList<T>(NetReader r, Func<NetReader, T> read)
        {
            int count = r.ReadInt32();
            // Every item takes at least one byte.
            if (count < 0 || count > MaxItems || count > r.Remaining) throw new InvalidDataException($"Invalid follower item count {count}");
            var items = new List<T>(count);
            for (int i = 0; i < count; i++) items.Add(read(r));
            return items;
        }
    }
}
