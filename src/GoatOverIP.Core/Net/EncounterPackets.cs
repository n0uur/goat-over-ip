using System;
using System.Collections.Generic;
using System.IO;

namespace GoatOverIP.Core.Net
{
    public enum EncounterMessage : byte
    {
        // Host to client.
        Roster = 1,
        Spawn = 2,
        Despawn = 3,
        Vitals = 4,
        Animation = 5,
        Parts = 6,
        RoundStarted = 7,
        RoundsCompleted = 8,
        BossChosen = 9,
        DirectHit = 10,
        RunOver = 11,
        RunRecovered = 12,
        ReviveRefused = 13,
        FleeceBonus = 14,
        DeathMusic = 15,
        StompHead = 16,
        BrokenProps = 17,

        // Client to host.
        RoomReady = 30,
        StatusClaim = 31,
        FleeceLost = 32,

        // Either way.
        HazardStruck = 50,
        BreakableBroken = 51,
        CurseCast = 52,
        GunShot = 53
    }

    public static class EncounterPackets
    {
        public static bool IsForRole(EncounterMessage message, bool isHost)
        {
            if (message >= EncounterMessage.HazardStruck) return true;
            return message >= EncounterMessage.RoomReady == isHost;
        }

        // Reads a list length. A count that cannot fit in the rest of the packet is rejected before anything is allocated.
        public static int ReadCount(NetReader r, int minimumEntryBytes)
        {
            int count = r.ReadUInt16();
            if ((long)count * minimumEntryBytes > r.Remaining) throw new InvalidDataException($"Implausible entry count {count}.");
            return count;
        }
    }

    // One room of one dungeon run.
    public struct EncounterScope : IEquatable<EncounterScope>
    {
        public int Location;
        public int Seed;
        public int Floor;
        public int X;
        public int Y;

        public void Write(NetWriter w)
        {
            w.WriteInt32(Location);
            w.WriteInt32(Seed);
            w.WriteInt32(Floor);
            w.WriteInt32(X);
            w.WriteInt32(Y);
        }

        public static EncounterScope Read(NetReader r) => new EncounterScope
        {
            Location = r.ReadInt32(),
            Seed = r.ReadInt32(),
            Floor = r.ReadInt32(),
            X = r.ReadInt32(),
            Y = r.ReadInt32()
        };

        public bool Equals(EncounterScope other) => Location == other.Location && Seed == other.Seed &&
            Floor == other.Floor && X == other.X && Y == other.Y;
        public override bool Equals(object obj) => obj is EncounterScope other && Equals(other);
        public override int GetHashCode() => (int)Key;

        // Compact form carried by every later message of the room.
        public uint Key
        {
            get
            {
                uint hash = 2166136261;
                Mix(ref hash, Location);
                Mix(ref hash, Seed);
                Mix(ref hash, Floor);
                Mix(ref hash, X);
                Mix(ref hash, Y);
                return hash;
            }
        }

        private static void Mix(ref uint hash, int value)
        {
            for (int shift = 0; shift < 32; shift += 8) hash = (hash ^ (byte)(value >> shift)) * 16777619;
        }

        public override string ToString() => $"loc={Location} floor={Floor} room=({X},{Y})";
    }

    [Flags]
    public enum EnemyFlags : byte
    {
        Active = 1,
        HealthEnabled = 2,
        Invincible = 4,
        Untouchable = 8,
        BrainEnabled = 16,
        Shielded = 32,
        Deflecting = 64
    }

    [Flags]
    public enum EnemyAilments : byte
    {
        None = 0,
        Poison = 1,
        Burn = 2,
        Ice = 4,
        Charm = 8,
        Electrified = 16,
        Frozen = 32
    }

    public struct EnemyVitals : IEquatable<EnemyVitals>
    {
        public float Hp;
        public float TotalHp;
        public EnemyFlags Flags;
        public EnemyAilments Ailments;

        public bool Has(EnemyFlags flag) => (Flags & flag) != 0;

        public void Write(NetWriter w)
        {
            w.WriteSingle(Hp);
            w.WriteSingle(TotalHp);
            w.WriteByte((byte)Flags);
            w.WriteByte((byte)Ailments);
        }

        public static EnemyVitals Read(NetReader r) => new EnemyVitals
        {
            Hp = r.ReadSingle(),
            TotalHp = r.ReadSingle(),
            Flags = (EnemyFlags)r.ReadByte(),
            Ailments = (EnemyAilments)r.ReadByte()
        };

        public bool Equals(EnemyVitals other) => Hp.Equals(other.Hp) && TotalHp.Equals(other.TotalHp) &&
            Flags == other.Flags && Ailments == other.Ailments;
        public override bool Equals(object obj) => obj is EnemyVitals other && Equals(other);
        public override int GetHashCode() => Hp.GetHashCode() ^ TotalHp.GetHashCode() ^ ((int)Flags << 8) ^ (int)Ailments;
    }

    // How the client finds or creates its copy of a host enemy.
    public struct EnemyDescriptor
    {
        public const byte NoModifier = 255;

        public int Id;
        // The prefab name, without Unity's "(Clone)".
        public string Name;
        // Place in the room hierarchy, for enemies the room itself contains.
        public string Path;
        public float X;
        public float Y;
        public float Z;
        public float Scale;
        public byte Modifier;
        // The native spawn portal is playing and the enemy appears when it ends.
        public bool FromSpawner;
        public EnemyVitals Vitals;

        public void Write(NetWriter w)
        {
            w.WriteInt32(Id);
            w.WriteString(Name);
            w.WriteString(Path);
            w.WriteSingle(X);
            w.WriteSingle(Y);
            w.WriteSingle(Z);
            w.WriteSingle(Scale);
            w.WriteByte(Modifier);
            w.WriteBool(FromSpawner);
            Vitals.Write(w);
        }

        public const int MinimumBytes = 40;

        public static EnemyDescriptor Read(NetReader r) => new EnemyDescriptor
        {
            Id = r.ReadInt32(),
            Name = r.ReadString(),
            Path = r.ReadString(),
            X = r.ReadSingle(),
            Y = r.ReadSingle(),
            Z = r.ReadSingle(),
            Scale = r.ReadSingle(),
            Modifier = r.ReadByte(),
            FromSpawner = r.ReadBool(),
            Vitals = EnemyVitals.Read(r)
        };
    }

    // Unreliable and resent all the time: where the enemy stands and looks.
    public struct EnemyMotion
    {
        public const int Bytes = 24;
        // Stays below the size at which an unreliable packet has to be sent reliably.
        public const int MaxPerPacket = 38;

        public int Id;
        public float X;
        public float Y;
        public float Z;
        public float Facing;
        public float Look;

        public static byte[] Serialize(uint room, uint sequence, List<EnemyMotion> all, int start, int count)
        {
            NetWriter w = new NetWriter(PacketType.EnemyBatchSync, 12 + count * Bytes);
            w.WriteUInt32(room);
            w.WriteUInt32(sequence);
            w.WriteUInt16((ushort)count);
            for (int i = start; i < start + count; i++)
            {
                EnemyMotion m = all[i];
                w.WriteInt32(m.Id);
                w.WriteSingle(m.X);
                w.WriteSingle(m.Y);
                w.WriteSingle(m.Z);
                w.WriteSingle(m.Facing);
                w.WriteSingle(m.Look);
            }
            return w.ToArray();
        }

        public static EnemyMotion Read(NetReader r) => new EnemyMotion
        {
            Id = r.ReadInt32(),
            X = r.ReadSingle(),
            Y = r.ReadSingle(),
            Z = r.ReadSingle(),
            Facing = r.ReadSingle(),
            Look = r.ReadSingle()
        };
    }

    public enum HitSource : byte
    {
        World = 0,
        Host = 1,
        Client = 2,
        // The native call had no attacker at all.
        Nobody = 3
    }

    // A hit the host's Health.DealDamage accepted. The client repeats it on its copy.
    public struct EnemyHitEvent
    {
        public uint Room;
        public int Id;
        public uint Sequence;
        public HitSource Source;
        public float Damage;
        public float HpAfter;
        public float TotalHp;
        public bool Died;
        public float X;
        public float Y;
        public float Z;
        public int AttackType;
        public int AttackFlags;
        // Living enemies in the host's room at that moment; native boss code branches on it.
        public ushort EnemiesLeft;
        // UnityEngine.Random before the hit, so both machines roll the same drops and effects.
        public int Random0;
        public int Random1;
        public int Random2;
        public int Random3;

        public byte[] Serialize()
        {
            NetWriter w = new NetWriter(PacketType.EnemyHealthEvent, 72);
            w.WriteUInt32(Room);
            w.WriteInt32(Id);
            w.WriteUInt32(Sequence);
            w.WriteByte((byte)Source);
            w.WriteSingle(Damage);
            w.WriteSingle(HpAfter);
            w.WriteSingle(TotalHp);
            w.WriteBool(Died);
            w.WriteSingle(X);
            w.WriteSingle(Y);
            w.WriteSingle(Z);
            w.WriteInt32(AttackType);
            w.WriteInt32(AttackFlags);
            w.WriteUInt16(EnemiesLeft);
            w.WriteInt32(Random0);
            w.WriteInt32(Random1);
            w.WriteInt32(Random2);
            w.WriteInt32(Random3);
            return w.ToArray();
        }

        public static EnemyHitEvent Deserialize(NetReader r) => new EnemyHitEvent
        {
            Room = r.ReadUInt32(),
            Id = r.ReadInt32(),
            Sequence = r.ReadUInt32(),
            Source = (HitSource)r.ReadByte(),
            Damage = r.ReadSingle(),
            HpAfter = r.ReadSingle(),
            TotalHp = r.ReadSingle(),
            Died = r.ReadBool(),
            X = r.ReadSingle(),
            Y = r.ReadSingle(),
            Z = r.ReadSingle(),
            AttackType = r.ReadInt32(),
            AttackFlags = r.ReadInt32(),
            EnemiesLeft = r.ReadUInt16(),
            Random0 = r.ReadInt32(),
            Random1 = r.ReadInt32(),
            Random2 = r.ReadInt32(),
            Random3 = r.ReadInt32()
        };
    }
}
